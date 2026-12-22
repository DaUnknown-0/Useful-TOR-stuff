// Useful TOR Stuff - Copyright (C) 2026 DaUnknown-0
// Licensed under GPL-3.0-or-later. See LICENSE for details.

using System;
using System.Text;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace UsefulTORStuff {

    /// <summary>
    /// A player who kept dropping at the step from the Role Draft into the round (2026-10-16) had the
    /// game's own HudManager.Update throw a NullReferenceException in EVERY frame: the trace only says
    /// "at HudManager.Update ()", inside the game's native code, so it does not name what is null.
    /// Each throw crosses the native/managed trampoline and writes ~10 log lines, so a frame-rate
    /// exception costs a lot of time on a weak PC and leaves the HUD half updated.
    ///
    /// This finalizer catches the exception (the frame continues as if Update had returned), writes
    /// ONE diagnostic line per round naming which HUD parts and which local-player parts are null or
    /// destroyed, and afterwards only counts. Logging and containment only; it changes nothing the
    /// game would otherwise have done, because the rest of that Update was already being skipped.
    ///
    /// PHANTOM (22.12.2026, found in a two-client run after a ping timeout, and in the menu and on every end screen
    /// before that): HudManager.Instance BUILDS an empty HudManager when the scene has none. Its Start throws once, its
    /// Update every frame, and the game's ModManager.LateUpdate throws every frame as well because it looks for a
    /// camera inside it; the private memory of the 32-bit process grew from 1.2 to 2.0 GB in the menu. Such an object
    /// is removed here (see Phantom).
    /// </summary>
    [HarmonyPatch(typeof(HudManager), nameof(HudManager.Update))]
    internal static class HudUpdateGuard {
        private static int count;
        private static bool reported;
        private static float nextSummary;

        [HarmonyFinalizer]
        public static Exception Finalizer(HudManager __instance, Exception __exception) {
            if (__exception == null) return null;
            try {
                if (Phantom.Is(__instance)) { Phantom.Retire(__instance, __exception); return null; }
                count++;
                if (!reported) {
                    reported = true;
                    UsefulTORStuffPlugin.Logger?.LogWarning("[HudUpdateGuard] HudManager.Update threw (" + __exception.GetType().Name
                        + "), contained from now on. Null parts: " + Describe(__instance) + " | " + First(__exception));
                    // The finalizer also catches what a mod's Update postfix throws (every later postfix then stops
                    // running each frame): the full trace once per round names the culprit.
                    UsefulTORStuffPlugin.Logger?.LogWarning("[HudUpdateGuard] full exception: " + __exception);
                } else if (Time.realtimeSinceStartup >= nextSummary) {
                    nextSummary = Time.realtimeSinceStartup + 30f;
                    UsefulTORStuffPlugin.Logger?.LogWarning($"[HudUpdateGuard] still throwing: {count} time(s) so far. Null parts now: {Describe(__instance)}");
                }
            } catch { }
            return null;   // swallowed: no per-frame trampoline error and log spam
        }

        /// <summary>
        /// The empty HudManager the singleton getter builds outside a lobby or round. A real HUD can never match, not even
        /// while its scene is still loading: its parts are serialized references, filled before any of its code runs, and
        /// a part that was destroyed later still leaves a reference behind. The phantom has never had one, and no child
        /// object either.
        /// </summary>
        private static class Phantom {
            private static int scene, inScene, logged, retiredAt;

            internal static bool Is(HudManager h) {
                if (!Fast.Alive(h) || Fast.LobbyUp || Fast.ShipUp) return false;
                var t = h.transform;
                return t.childCount == 0 && t.parent == null
                    && h.UseButton is null && h.PetButton is null && h.KillButton is null && h.ReportButton is null
                    && h.SabotageButton is null && h.ImpostorVentButton is null && h.AbilityButton is null
                    && h.Chat is null && h.TaskPanel is null && h.MapButton is null && h.FullScreen is null;
            }

            /// The first one of a scene is destroyed. If another one follows, some mod asks for the HUD again and again
            /// and would get a new one every time: that one stays, switched off, so the getter has something to return.
            internal static void Retire(HudManager h, Exception e) {
                var here = SceneManager.GetActiveScene();
                if (here.handle != scene) { scene = here.handle; inScene = 0; }
                bool keep = ++inScene > 1;
                if (keep) {
                    h.enabled = false;
                    // ModManager takes its camera from the HUD if there is one and only looks while it has none
                    var stamp = ModManager.InstanceExists ? ModManager._instance : null;
                    if (stamp != null && stamp.localCamera == null) stamp.localCamera = Camera.main;
                } else UnityEngine.Object.Destroy(h.gameObject);
                if (++logged > 8) return;
                string what = keep
                    ? $"an empty HudManager is back {Time.frameCount - retiredAt} frame(s) later in scene '{here.name}': switched off and left there"
                    : $"removed an empty HudManager in scene '{here.name}'";
                retiredAt = Time.frameCount;
                UsefulTORStuffPlugin.Logger?.LogWarning("[HudUpdateGuard] " + what + (logged > 1 ? "." :
                    ". No lobby or round is running, so a mod has read HudManager.Instance (or FastDestroyableSingleton<HudManager>.Instance) "
                    + "out here: that getter builds a blank HUD instead of answering null. The mod to fix must ask "
                    + "HudManager.InstanceExists or read HudManager._instance. It was built before this frame, so the trace "
                    + "shows only where the blank HUD broke: " + e));
            }
        }

        private static string First(Exception e) {
            string s = e.Message ?? "";
            int i = s.IndexOf('\n');
            return i > 0 ? s.Substring(0, Math.Min(i, 160)) : (s.Length > 160 ? s.Substring(0, 160) : s);
        }

        private static string Describe(HudManager h) {
            var sb = new StringBuilder();
            void Check(string name, Func<UnityEngine.Object> get) {
                try { if (get() == null) sb.Append(name).Append(' '); }
                catch { sb.Append(name).Append("(throws) "); }
            }
            if (h == null) return "HudManager itself";
            Check("UseButton", () => h.UseButton);
            Check("PetButton", () => h.PetButton);
            Check("KillButton", () => h.KillButton);
            Check("ReportButton", () => h.ReportButton);
            Check("SabotageButton", () => h.SabotageButton);
            Check("ImpostorVentButton", () => h.ImpostorVentButton);
            Check("AbilityButton", () => h.AbilityButton);
            Check("Chat", () => h.Chat);
            Check("TaskPanel", () => h.TaskPanel);
            Check("MapButton", () => h.MapButton);
            Check("FullScreen", () => h.FullScreen);
            Check("LocalPlayer", () => PlayerControl.LocalPlayer);
            try {
                var lp = PlayerControl.LocalPlayer;
                if (lp != null) {
                    if (lp.Data == null) sb.Append("LocalPlayer.Data ");
                    else if (lp.Data.Role == null) sb.Append("LocalPlayer.Data.Role ");
                    if (lp.myTasks == null) sb.Append("myTasks ");
                    else {
                        int dead = 0, total = 0;
                        foreach (var t in lp.myTasks) { total++; if (t == null) dead++; }
                        if (dead > 0) sb.Append($"myTasks({dead} of {total} destroyed) ");
                    }
                }
            } catch { sb.Append("LocalPlayer(throws) "); }
            string phase = "?";
            try {
                var c = AmongUsClient.Instance;
                phase = c == null ? "menu" : c.GameState != InnerNet.InnerNetClient.GameStates.Started ? c.GameState.ToString()
                      : DraftMusic.DraftRunning() ? "role draft" : IntroScreen.Exists ? "intro" : MeetingHud.Instance != null ? "meeting" : "round";
            } catch { }
            return (sb.Length > 0 ? sb.ToString().TrimEnd() : "none of the checked") + $" (phase {phase})";
        }

        // One full report per round: the next round may break differently.
        [HarmonyPatch(typeof(ShipStatus), nameof(ShipStatus.Start))]
        static class RoundReset {
            public static void Postfix() { reported = false; count = 0; }
        }
    }
}
