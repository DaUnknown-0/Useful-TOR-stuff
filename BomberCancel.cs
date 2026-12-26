// Useful TOR Stuff - Copyright (C) 2026 DaUnknown-0
// Licensed under GPL-3.0-or-later. See LICENSE for details.
// Based on The Other Roles (https://github.com/TheOtherRolesAU/TheOtherRoles), GPL-3.0.

/*
 * BomberCancel - new Bomber option "Bomber Can Cancel Bomb".
 *
 * TOR only lets OTHER players defuse a planted bomb, and only once it is active and they are
 * in range (Buttons.cs defuseButton). The Bomber himself has no way to abort his own bomb. This
 * adds a Bomber-only cancel button that destroys the live bomb at ANY time — whether it is still
 * in the pre-arm phase (only the bomber sees it) or already active/visible to everyone.
 *
 * The bomb GameObjects live on every client (TOR's Bomb ctor runs via the PlaceBomb RPC on all
 * clients), so the cancel must run everywhere: we broadcast a small custom RPC (id 252) that calls
 * the existing, state-independent Bomber.clearBomb() on each client, and apply it locally too.
 *
 * The button is a regular TOR CustomButton (it self-registers into CustomButton.buttons and is
 * driven by TOR's HudUpdate loop). It is created in a HudManager.Start postfix, mirroring how TOR
 * builds its own buttons.
 */

using System;
using HarmonyLib;
using Hazel;
using UnityEngine;
using TheOtherRoles;
using TheOtherRoles.Objects;
using static TheOtherRoles.TheOtherRoles;
using Types = TheOtherRoles.CustomOption.CustomOptionType;

namespace UsefulTORStuff {
    public static class BomberCancel {
        // Custom RPC id for the cross-client bomb cancel. Free range: TOR 100–~180, Chance
        // 200/201/250/251, Useful handshake 253. Useful feature RPCs use 240–252.
        public const byte CancelBombRpcId = 252;

        public static CustomOption Option;        // Off/On toggle
        private static CustomButton cancelButton;  // recreated each HudManager.Start

        // Create the option under Bomber. Called from UsefulTORStuffPlugin.Load() after TOR's
        // CustomOptionHolder.Load() (guaranteed by the hard dependency).
        public static void CreateOptions() {
            // Receiver registration for the consolidated RPC channel (UTSRpc.CallId = 240).
            // CreateOptions is this feature's only load-time entry point, so it doubles as init.
            UTSRpc.Register(CancelBombRpcId, HandleModuleRpc);

            try {
                // ID 1217: must be unique. 1210 collided with MeetingDurationOverride (1210-1216),
                // which shares the config slot and scrambles both options' selections.
                Option = CustomOption.Create(
                    1217, Types.Impostor, "Bomber Can Cancel Bomb",
                    false, CustomOptionHolder.bomberSpawnRate);
                UTSLocalization.BindOptionTitle(Option, "uts.bombercancel.option_name");

                // Move directly under the Bomber core options (late-created options otherwise land
                // at the bottom of the Impostor tab). Same approach as SheriffParityWin.
                var opts = CustomOption.options;
                opts.Remove(Option);
                int idx = opts.IndexOf(CustomOptionHolder.bomberBombActiveAfter);
                if (idx < 0) idx = opts.Count - 1;
                opts.Insert(idx + 1, Option);

                UsefulTORStuffPlugin.Logger?.LogInfo("[BomberCancel] Option created under Bomber.");
            } catch (Exception e) {
                UsefulTORStuffPlugin.Logger?.LogError($"[BomberCancel] CreateOptions failed: {e}");
            }
        }

        // Broadcast the cancel to all clients and apply it locally (the sender never receives its
        // own RPC). Bomber.clearBomb() is state-independent: it only checks Bomber.bomb != null.
        // LEGACY DUAL-SEND (see UTSRpc.cs): legacy callId 252 + consolidated channel 240. Classified
        // IDEMPOTENT: Bomber.clearBomb() is state-independent (it only acts if Bomber.bomb != null and
        // then nulls it), so a second call is a no-op. The legacy half can go in a breaking release.
        private static void SendCancel() {
            UTSRpc.SendDual(CancelBombRpcId, CancelBombRpcId, null); // no payload
            try { Bomber.clearBomb(); } catch { }
            EndPlantEffect();
        }

        // clearBomb resets TOR's bomb state but not the plant button, a TOR effect button: it kept
        // counting down its effect as if the bomb still lay (audit 04.10.). The effect ends here and
        // the normal plant cooldown starts, on the Bomber's own client (the only one with the button).
        private static System.Reflection.FieldInfo bomberButtonField;
        private static void EndPlantEffect() {
            try {
                bomberButtonField ??= typeof(CustomOption).Assembly.GetType("TheOtherRoles.HudManagerStartPatch")
                    ?.GetField("bomberButton", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                if (bomberButtonField?.GetValue(null) is not TheOtherRoles.Objects.CustomButton b) return;
                b.isEffectActive = false;
                b.Timer = b.MaxTimer;
                try { b.actionButton.cooldownTimerText.color = Palette.EnabledColor; } catch { }
            } catch (Exception e) {
                UsefulTORStuffPlugin.Logger?.LogWarning($"[BomberCancel] plant button reset failed: {e.Message}");
            }
        }

        // Receiver on the consolidated channel (module byte 252). Registered from CreateOptions.
        // Owner-authored: only the Bomber (or the host) may cancel the bomb - without this guard any
        // client could defuse the Bomber's own bomb for him (AUDIT-2026-08-15).
        private static void HandleModuleRpc(MessageReader reader) {
            try {
                if (UTSRpc.RequireOwnerOrHost(Bomber.bomber, "BomberCancel.Cancel")) Bomber.clearBomb();
            } catch { }
        }

        // LEGACY DUAL-SEND receiver: still accepts the old standalone callId 252 from pre-240 builds
        // (Prefix with high priority → before TOR's HandleRpc switch). Returns false only for our id;
        // everything else falls through to TOR untouched.
        [HarmonyPatch(typeof(PlayerControl), nameof(PlayerControl.HandleRpc))]
        static class HandleRpcPatch {
            [HarmonyPriority(Priority.High)]
            public static bool Prefix(byte callId, MessageReader reader, PlayerControl __instance) {
                if (callId == CancelBombRpcId) {
                    // Same owner-or-host guard on the LEGACY path: __instance is the sender here,
                    // UTSRpc.Sender is only set for the consolidated-channel dispatch (AUDIT-2026-08-15).
                    try {
                        if (UTSRpc.RequireOwnerOrHost(__instance, Bomber.bomber, "BomberCancel.Cancel(legacy)"))
                            Bomber.clearBomb();
                    } catch { }
                    return false;
                }
                return true;
            }
        }

        // Build the cancel button after the HUD (and TOR's own buttons) are set up. TOR recreates
        // all CustomButtons on every HudManager.Start; the old button's actionButton is destroyed
        // with the old HUD and pruned by CustomButton.HudUpdate, so we simply create a fresh one.
        // A cancel only reaches clients that run this mod; a plain-TOR client keeps its own fuse and its
        // bomb still explodes and kills (TOR's explode() kills through an RPC from the victim's own
        // client). So the button only exists when everyone has the mod (Opus audit 2026-10-02),
        // latched once per round at intro end - the check builds strings and must not run per frame.
        private static bool everyoneHasMod;

        [HarmonyPatch(typeof(IntroCutscene), nameof(IntroCutscene.OnDestroy))]
        static class IntroEndPatch {
            public static void Postfix() {
                everyoneHasMod = UsefulVersionHandshake.EveryoneHasMod();
                if (!everyoneHasMod && Option != null && UTSGate.Bool(Option))
                    UsefulTORStuffPlugin.Logger?.LogInfo("[BomberCancel] not every player has the mod - no cancel button this round.");
            }
        }

        [HarmonyPatch(typeof(HudManager), nameof(HudManager.Start))]
        static class HudStartPatch {
            [HarmonyPriority(Priority.Low)]
            public static void Postfix(HudManager __instance) {
                try {
                    cancelButton = new CustomButton(
                        () => { SendCancel(); UTSAssets.PlayBombCancel(); },
                        // HasButton: only the Bomber, only while alive, only when the option is on.
                        () => Option != null && UTSGate.Bool(Option) && everyoneHasMod
                              && Bomber.bomber != null && Bomber.bomber == PlayerControl.LocalPlayer
                              && PlayerControl.LocalPlayer.Data != null && !PlayerControl.LocalPlayer.Data.IsDead,
                        // CouldUse: whenever a live bomb exists, regardless of arm state / visibility.
                        () => Bomber.bomb != null && PlayerControl.LocalPlayer.CanMove,
                        () => { },
                        UTSAssets.BombCancelIcon ?? Bomb.getDefuseSprite(),
                        // Bomber is an Impostor: the right-side slots (lowerRowRight/upperRowRight/
                        // upperRowCenter) overlap the kill button. The plant button uses upperRowLeft,
                        // so place cancel on lowerRowLeft to avoid overlapping either.
                        CustomButton.ButtonPositions.lowerRowLeft,
                        __instance,
                        KeyCode.G,
                        false,
                        ""
                    );
                    // No cooldown: usable the instant a bomb exists. Timer < 0 keeps onClickEvent
                    // enabled and Update() won't decrement it.
                    cancelButton.MaxTimer = 0f;
                    cancelButton.Timer = -1f;
                    StreamPrivate.Hide(cancelButton.actionButtonGameObject);
                } catch (Exception e) {
                    UsefulTORStuffPlugin.Logger?.LogError($"[BomberCancel] Button creation failed: {e}");
                }
            }
        }
    }
}
