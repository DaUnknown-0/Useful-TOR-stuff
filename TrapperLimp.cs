// Useful TOR Stuff - Copyright (C) 2026 DaUnknown-0
// Licensed under GPL-3.0-or-later. See LICENSE for details.
// Based on The Other Roles (https://github.com/TheOtherRolesAU/TheOtherRoles), GPL-3.0.

/*
 * TrapperLimp - new Trapper options "Trapped Players Limp" and "Trapper Can Self-Limp".
 *
 * TOR traps fully FREEZE a triggering player for Trapper.trapDuration (moveable=false + Halt,
 * Trap.triggerTrap). This adds a limp (movement slow) ON TOP of that freeze — it has no effect while
 * frozen (we gate on CanMove) and kicks in for a configurable duration AFTER the player is released.
 * The trapper can also toggle a self-limp on himself.
 *
 * The slow is applied the same way PropHunt does its speed effects: a velocity multiply in the
 * PlayerPhysics.FixedUpdate (AmOwner) and CustomNetworkTransform.FixedUpdate (!AmOwner) postfixes,
 * so it looks consistent locally and for remote viewers.
 *
 * Sync: Trap.triggerTrap already runs on every client, so the trapped-limp schedule (limpUntil) is
 * naturally consistent everywhere. The self-limp toggle is broadcast via a small custom RPC (248) so
 * remote clients slow the trapper's NetTransform too.
 */

using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Hazel;
using UnityEngine;
using TheOtherRoles;
using TheOtherRoles.Objects;
using static TheOtherRoles.TheOtherRoles;
using Types = TheOtherRoles.CustomOption.CustomOptionType;

namespace UsefulTORStuff {
    public static class TrapperLimp {
        public const byte SelfLimpRpcId = 248;

        public static CustomOption TrappedOption;   // Off/On: trapped players limp after the freeze
        public static CustomOption SelfOption;       // Off/On: trapper gets a self-limp toggle
        public static CustomOption StrengthOption;   // speed multiplier while limping
        public static CustomOption DurationOption;   // limp seconds after the freeze

        // PlayerId → realtime (Time.time) until which that player limps (trapped path). Synced because
        // Trap.triggerTrap runs on every client.
        private static readonly Dictionary<byte, float> limpUntil = new Dictionary<byte, float>();
        // Trapper self-limp toggle, broadcast to all clients via SelfLimpRpc.
        private static bool selfLimping;

        private static CustomButton selfLimpButton;

        // Float selections built in double and rounded to 2 decimals; the half-step tolerance keeps
        // the max value in the list. See StrengthOption below.
        private static object[] FloatRange(float min, float max, float step) {
            var sels = new List<object>();
            for (double s = min; s <= max + step * 0.5; s += step) sels.Add((float)Math.Round(s, 2));
            return sels.ToArray();
        }

        public static void CreateOptions() {
            // Receiver registration for the consolidated RPC channel (UTSRpc.CallId = 240).
            // CreateOptions is this feature's only load-time entry point, so it doubles as init.
            UTSRpc.Register(SelfLimpRpcId, HandleModuleRpc);

            try {
                TrappedOption = CustomOption.Create(
                    1270, Types.Crewmate, "Trapped Players Limp", false, CustomOptionHolder.trapperSpawnRate);
                UTSLocalization.BindOptionTitle(TrappedOption, "uts.trapperlimp.trapped_option");
                SelfOption = CustomOption.Create(
                    1271, Types.Crewmate, "Trapper Can Self-Limp", false, CustomOptionHolder.trapperSpawnRate);
                UTSLocalization.BindOptionTitle(SelfOption, "uts.trapperlimp.self_option");
                // CustomOption.Create(float) builds the selections by accumulating `+= 0.05f`, which
                // drifts (0.5 becomes 0.5000000596). The constructor's exact Array.IndexOf then missed
                // the 0.5 default and fell back to index 0 (0.25), and the overshoot dropped 0.9 from
                // the list. Rounding the entries afterwards came too late for the default. So the
                // selections are built in double and rounded BEFORE the constructor sees them (the
                // FloatRange pattern of Unknown's Collection); indices stay the same, 0.9 is appended.
                StrengthOption = new CustomOption(
                    1272, Types.Crewmate, "Limp Speed Multiplier", FloatRange(0.25f, 0.9f, 0.05f), 0.5f,
                    CustomOptionHolder.trapperSpawnRate, false);
                UTSLocalization.BindOptionTitle(StrengthOption, "uts.trapperlimp.strength_option");
                DurationOption = CustomOption.Create(
                    1273, Types.Crewmate, "Limp Duration After Freeze", 5f, 1f, 20f, 1f, CustomOptionHolder.trapperSpawnRate);
                UTSLocalization.BindOptionTitle(DurationOption, "uts.trapperlimp.duration_option");

                var opts = CustomOption.options;
                foreach (var o in new[] { TrappedOption, SelfOption, StrengthOption, DurationOption }) opts.Remove(o);
                int idx = opts.IndexOf(CustomOptionHolder.trapperTrapDuration);
                if (idx < 0) idx = opts.Count - 1;
                opts.Insert(idx + 1, TrappedOption);
                opts.Insert(idx + 2, SelfOption);
                opts.Insert(idx + 3, StrengthOption);
                opts.Insert(idx + 4, DurationOption);

                UsefulTORStuffPlugin.Logger?.LogInfo("[TrapperLimp] Options created under Trapper.");
            } catch (Exception e) {
                UsefulTORStuffPlugin.Logger?.LogError($"[TrapperLimp] CreateOptions failed: {e}");
            }
        }

        private static float Ratio() => StrengthOption != null ? UTSGate.Num(StrengthOption) : 0.5f;

        // Dead players (ghosts) still have CanMove == true, so the limp would otherwise follow them
        // into death — permanently for the time-unbounded self-limp. Only the living limp.
        private static bool IsAlive(PlayerControl p) =>
            p != null && p.Data != null && !p.Data.IsDead;

        // Everyone needs the mod (a victim without it walks at full speed, audit 04.10.), and with
        // TOR's "Anonymous Map" on the trapped limp is off: a slow walker after the freeze named the
        // trapped player the option hides (User 04.10.). Latched at the intro.
        private static bool everyoneHasMod = true;

        [HarmonyPatch(typeof(IntroCutscene), nameof(IntroCutscene.OnDestroy))]
        static class IntroEndGatePatch {
            public static void Postfix() { try { everyoneHasMod = UsefulVersionHandshake.EveryoneHasMod(); } catch { everyoneHasMod = true; } }
        }

        internal static void ResetSelfLimp() {
            selfLimping = false;
            lastLabelOn = null;
        }

        // Paused during meetings (audit 04.10.): the meeting's length is added back to every limp
        // that was still running when it started.
        private static float meetingStartedAt = -1f;

        [HarmonyPatch(typeof(MeetingHud), nameof(MeetingHud.Start))]
        static class MeetingStartPatch {
            public static void Postfix() { meetingStartedAt = Time.time; }
        }

        [HarmonyPatch(typeof(MeetingHud), nameof(MeetingHud.Close))]
        static class MeetingClosePatch {
            public static void Postfix() {
                try {
                    if (meetingStartedAt < 0f) return;
                    float paused = Time.time - meetingStartedAt;
                    foreach (var id in limpUntil.Keys.ToList())
                        if (limpUntil[id] > meetingStartedAt) limpUntil[id] += paused;
                } catch { }
                meetingStartedAt = -1f;
            }
        }

        private static bool AnyLimp => everyoneHasMod && (selfLimping || limpUntil.Count > 0);

        private static bool? lastLabelOn;

        private static bool ShouldLimp(byte id) {
            if (!everyoneHasMod) return false;
            if (TrappedOption != null && UTSGate.Bool(TrappedOption) && !Trapper.anonymousMap
                && limpUntil.TryGetValue(id, out float until) && Time.time < until) return true;
            if (SelfOption != null && UTSGate.Bool(SelfOption) && selfLimping
                && Trapper.trapper != null && Trapper.trapper.PlayerId == id) return true;
            return false;
        }

        // ---- Trapped-limp scheduling (runs on every client) -------------------------------------
        // Patch RPCProcedure.triggerTrap (public) rather than the internal Objects.Trap.triggerTrap;
        // it simply forwards to it with the same (playerId, trapId) args and runs on every client.
        [HarmonyPatch(typeof(RPCProcedure), nameof(RPCProcedure.triggerTrap))]
        static class TriggerTrapPatch {
            public static void Postfix(byte playerId, byte trapId) {
                try {
                    if (TrappedOption == null || !UTSGate.Bool(TrappedOption)) return;
                    float dur = DurationOption != null ? UTSGate.Num(DurationOption) : 5f;
                    // Limp window starts now and lasts through the freeze plus the configured tail, so
                    // the player keeps limping after being released.
                    limpUntil[playerId] = Time.time + Trapper.trapDuration + dur;
                } catch (Exception e) {
                    UsefulTORStuffPlugin.Logger?.LogError($"[TrapperLimp] triggerTrap postfix failed: {e}");
                }
            }
        }

        // Clear state each round (same reset hook the rest of this mod uses).
        [HarmonyPatch(typeof(RPCProcedure), nameof(RPCProcedure.resetVariables))]
        static class ResetPatch {
            public static void Postfix() => ClearState();
        }

        // Same lobby-leak rule as the roles (AUDIT M-12): the byte-keyed state above is keyed by
        // PlayerId, which is handed out per LOBBY, and resetVariables only arrives from a host
        // that has this mod. Clearing on OnGameJoined too keeps a previous lobby's ids from
        // acting on whoever inherits them here.
        [HarmonyPatch(typeof(AmongUsClient), nameof(AmongUsClient.OnGameJoined))]
        static class GameJoinPatch {
            public static void Postfix() => ClearState();
        }

        private static void ClearState() {
            limpUntil.Clear();
            selfLimping = false;
        }

        // ---- Velocity slow (mirrors PropHunt's speed effect) ------------------------------------
        [HarmonyPatch(typeof(PlayerPhysics), nameof(PlayerPhysics.FixedUpdate))]
        static class PlayerPhysicsPatch {
            public static void Postfix(PlayerPhysics __instance) {
                try {
                    if (!AnyLimp) return;   // nobody limps: no Unity reads at all (PERF_UTS.md no. 3)
                    if (!__instance.AmOwner || __instance.myPlayer == null) return;
                    if (GameData.Instance != null && IsAlive(__instance.myPlayer) && __instance.myPlayer.CanMove && ShouldLimp(__instance.myPlayer.PlayerId))
                        __instance.body.velocity *= Ratio();
                } catch { }
            }
        }
        [HarmonyPatch(typeof(CustomNetworkTransform), nameof(CustomNetworkTransform.FixedUpdate))]
        static class NetTransformPatch {
            public static void Postfix(CustomNetworkTransform __instance) {
                try {
                    if (!AnyLimp) return;   // nobody limps: no Unity reads at all (PERF_UTS.md no. 3)
                    if (__instance.AmOwner || __instance.myPlayer == null) return;
                    if (GameData.Instance != null && IsAlive(__instance.myPlayer) && __instance.myPlayer.CanMove && ShouldLimp(__instance.myPlayer.PlayerId))
                        __instance.body.velocity *= Ratio();
                } catch { }
            }
        }

        // ---- Self-limp toggle (button + synced RPC) ---------------------------------------------
        private static void ToggleSelfLimp() {
            selfLimping = !selfLimping;
            // The button says whether the limp is on (audit 04.10.: a fixed label, no state shown).
            try {
                if (selfLimpButton != null && lastLabelOn != selfLimping) {
                    lastLabelOn = selfLimping;
                    selfLimpButton.buttonText = UTSLocalization.Tr(selfLimping ? "uts.trapperlimp.button_label_on" : "uts.trapperlimp.button_label");
                }
            } catch { }
            // LEGACY DUAL-SEND (see UTSRpc.cs): legacy callId 248 + consolidated channel 240.
            // Classified IDEMPOTENT: the TOGGLE happens locally on the sender, the wire carries the
            // resulting ABSOLUTE state (0/1) and the receiver just assigns it - so applying the same
            // payload twice yields the same flag. The legacy half can go in a breaking release.
            byte state = selfLimping ? (byte)1 : (byte)0;
            UTSRpc.SendDual(SelfLimpRpcId, SelfLimpRpcId, w => w.Write(state));
        }

        // Receiver on the consolidated channel (module byte 248). Registered from CreateOptions.
        // Owner-authored: only the Trapper (or the host) may toggle the self-limp - without this
        // guard any client could make the real Trapper visibly limp (AUDIT-2026-08-15). The payload
        // is read unconditionally first (see the reader-cursor rule), the guard only gates applying it.
        private static void HandleModuleRpc(MessageReader reader) {
            try {
                bool state = reader.ReadByte() != 0;
                if (UTSRpc.RequireOwnerOrHost(Trapper.trapper, "TrapperLimp.SelfLimp")) selfLimping = state;
            } catch { }
        }

        // LEGACY DUAL-SEND receiver: still accepts the old standalone callId 248 from pre-240 builds.
        [HarmonyPatch(typeof(PlayerControl), nameof(PlayerControl.HandleRpc))]
        static class HandleRpcPatch {
            [HarmonyPriority(Priority.High)]
            public static bool Prefix(byte callId, MessageReader reader, PlayerControl __instance) {
                if (callId == SelfLimpRpcId) {
                    // Same owner-or-host guard on the LEGACY path: __instance is the sender here,
                    // UTSRpc.Sender is only set for the consolidated-channel dispatch (AUDIT-2026-08-15).
                    try {
                        bool state = reader.ReadByte() != 0;
                        if (UTSRpc.RequireOwnerOrHost(__instance, Trapper.trapper, "TrapperLimp.SelfLimp(legacy)"))
                            selfLimping = state;
                    } catch { }
                    return false;
                }
                return true;
            }
        }

        [HarmonyPatch(typeof(HudManager), nameof(HudManager.Start))]
        static class HudStartPatch {
            [HarmonyPriority(Priority.Low)]
            public static void Postfix(HudManager __instance) {
                try {
                    selfLimpButton = new CustomButton(
                        () => { ToggleSelfLimp(); UTSAssets.PlayLimpToggle(); },
                        () => SelfOption != null && UTSGate.Bool(SelfOption) && everyoneHasMod
                              && Trapper.trapper != null && Trapper.trapper == PlayerControl.LocalPlayer
                              && PlayerControl.LocalPlayer.Data != null && !PlayerControl.LocalPlayer.Data.IsDead,
                        () => PlayerControl.LocalPlayer.CanMove,
                        () => { },
                        UTSAssets.SelfLimpIcon ?? Trapper.getButtonSprite(),
                        CustomButton.ButtonPositions.lowerRowCenter,
                        __instance,
                        KeyCode.H,
                        false,
                        UTSLocalization.Tr("uts.trapperlimp.button_label")
                    );
                    selfLimpButton.MaxTimer = 0f;
                    selfLimpButton.Timer = -1f;
                    StreamPrivate.Hide(selfLimpButton.actionButtonGameObject);
                } catch (Exception e) {
                    UsefulTORStuffPlugin.Logger?.LogError($"[TrapperLimp] Button creation failed: {e}");
                }
            }
        }
    }
}
