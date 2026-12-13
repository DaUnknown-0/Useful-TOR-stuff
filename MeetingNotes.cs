// Useful TOR Stuff - Copyright (C) 2026 DaUnknown-0
// Licensed under GPL-3.0-or-later. See LICENSE for details.
// Based on The Other Roles (https://github.com/TheOtherRolesAU/TheOtherRoles), GPL-3.0.

/*
 * MeetingNotes - your own notes on the meeting plates.
 *
 * Right-click a player's plate in a meeting to cycle a note: "?" (unsure, yellow) -> "SUS" (red) ->
 * "SAFE" (green) -> nothing. The note stays on that plate for the rest of the round, so in the third
 * meeting you still know whom you cleared in the first. Your own plate takes no note.
 *
 * Purely local memory aid: nothing is sent, nobody else sees your notes, no host authority, so it is a
 * BepInEx config section ([MeetingNotes] Enabled) and the settings gate does not apply. The note only
 * says what YOU typed; it reveals nothing about anybody's role.
 *
 * Input: the right mouse button is not used by the meeting screen (a left click selects the vote), so
 * the plate under the cursor is found by hand from the plate's background bounds. Notes are keyed by
 * PlayerId and cleared at round start and on lobby join.
 *
 * Diagnostics: UTS_PROTO_DIAG=notes (freeplay, two meetings, screenshots in BepInEx/UTSProtoShots).
 */

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BepInEx.Configuration;
using BepInEx.Unity.IL2CPP.Utils.Collections;
using HarmonyLib;
using TMPro;
using UnityEngine;

namespace UsefulTORStuff {
    public static class MeetingNotes {
        internal static ConfigEntry<bool> Enabled;

        // 0 none, 1 unsure, 2 sus, 3 safe
        private static readonly string[] Labels = { "", "?", "SUS", "SAFE" };
        private static readonly Color[] Colors = {
            Color.white,
            new Color(1f, 0.85f, 0.25f, 1f),
            new Color(1f, 0.30f, 0.27f, 1f),
            new Color(0.35f, 0.92f, 0.45f, 1f),
        };

        internal static readonly Dictionary<byte, int> notes = new();
        private static readonly Dictionary<byte, TextMeshPro> chips = new();
        private static TextMeshPro hint;
        private static IntPtr hudSeen;

        public static void Bind(ConfigFile cfg) {
            Enabled = cfg.Bind("MeetingNotes", "Enabled", true,
                "Right-click a player's plate in a meeting to note '?', 'SUS' or 'SAFE'. The note stays for the round. Only you see it.");
            Enabled.SettingChanged += (_, _) => Refresh();
        }

        internal static int Get(byte id) => notes.TryGetValue(id, out var n) ? n : 0;

        /// <summary>Next note for this player (none -> ? -> SUS -> SAFE -> none). Returns the new note.</summary>
        internal static int Cycle(byte id) {
            var lp = PlayerControl.LocalPlayer;
            if (lp != null && lp.PlayerId == id) return 0;
            int n = (Get(id) + 1) % Labels.Length;
            if (n == 0) notes.Remove(id); else notes[id] = n;
            Refresh();
            return n;
        }

        internal static void Clear() { notes.Clear(); Refresh(); }

        // ---- plate under a world point ------------------------------------------------------------
        internal static PlayerVoteArea PlateAt(Vector2 world) {
            var hud = MeetingHud.Instance;
            if (hud == null || hud.playerStates == null) return null;
            foreach (var a in hud.playerStates) {
                if (a == null || !a.gameObject.activeInHierarchy || a.Background == null) continue;
                var b = a.Background.bounds;
                if (world.x >= b.min.x && world.x <= b.max.x && world.y >= b.min.y && world.y <= b.max.y) return a;
            }
            return null;
        }

        internal static void Tick() {
            var hud = MeetingHud.Instance;
            if (hud == null) { chips.Clear(); hint = null; hudSeen = IntPtr.Zero; return; }
            if (hud.Pointer != hudSeen) { hudSeen = hud.Pointer; chips.Clear(); hint = null; }
            if (Enabled == null || !Enabled.Value) { Refresh(); return; }
            try {
                if (Input.GetMouseButtonDown(1) && Camera.main != null) {
                    bool chatOpen = false;
                    try { chatOpen = HudManager.Instance != null && HudManager.Instance.Chat != null && HudManager.Instance.Chat.IsOpenOrOpening; } catch { }
                    if (!chatOpen) {
                        Vector3 w = Camera.main.ScreenToWorldPoint(Input.mousePosition);
                        var a = PlateAt(w);
                        if (a != null) Cycle(a.TargetPlayerId);
                    }
                }
            } catch { }
            Refresh();
        }

        // ---- drawing ---------------------------------------------------------------------------------
        internal static void Refresh() {
            var hud = MeetingHud.Instance;
            if (hud == null || hud.playerStates == null) return;
            bool on = Enabled != null && Enabled.Value;
            foreach (var a in hud.playerStates) {
                if (a == null) continue;
                int n = on ? Get(a.TargetPlayerId) : 0;
                chips.TryGetValue(a.TargetPlayerId, out var chip);
                if (chip == null && n == 0) continue;
                if (chip == null) chip = MakeChip(a);
                if (chip == null) continue;
                chip.gameObject.SetActive(n != 0);
                if (n != 0) { chip.text = Labels[n]; chip.color = Colors[n]; }
            }
            UpdateHint(hud, on);
        }

        private static TextMeshPro MakeChip(PlayerVoteArea a) {
            try {
                if (a.NameText == null) return null;
                var t = UnityEngine.Object.Instantiate(a.NameText, a.transform);
                t.name = "UTSMeetingNote";
                t.transform.localPosition = new Vector3(1.3f, 0.21f, -1.6f);
                t.transform.localScale = Vector3.one;
                t.alignment = TextAlignmentOptions.Right;
                t.enableAutoSizing = false;
                t.fontSize = 1.6f;
                t.fontStyle = FontStyles.Bold;
                t.enableWordWrapping = false;
                t.outlineWidth = 0.25f;
                t.outlineColor = new Color32(0, 0, 0, 255);
                var rt = t.GetComponent<RectTransform>();
                if (rt != null) { rt.sizeDelta = new Vector2(1.2f, 0.4f); rt.pivot = new Vector2(1f, 0.5f); }
                chips[a.TargetPlayerId] = t;
                return t;
            } catch (Exception e) {
                UsefulTORStuffPlugin.Logger?.LogWarning($"[MeetingNotes] chip failed: {e.Message}");
                return null;
            }
        }

        // A one-line reminder under the title until the first note of the round exists. There is room for one
        // line only: while the FreshDeaths line sits there, the reminder is appended to it instead.
        private const string HintText = "Right-click a player: <color=#FFD940>?</color> / <color=#FF4D45>SUS</color> / <color=#59EB73>SAFE</color> (only you see it)";

        private static bool HintWanted => Enabled != null && Enabled.Value && notes.Count == 0;
        internal static string HintSuffix() => HintWanted ? "   |   " + HintText : "";

        private static void UpdateHint(MeetingHud hud, bool on) {
            try {
                bool show = on && HintWanted && !FreshDeaths.LineShown;
                if (hint == null) {
                    if (!show || hud.TitleText == null) return;
                    hint = UnityEngine.Object.Instantiate(hud.TitleText, hud.TitleText.transform.parent);
                    hint.name = "UTSMeetingNoteHint";
                    var tr = hint.GetComponent<TextTranslatorTMP>();   // would put the title back on the copy
                    if (tr != null) UnityEngine.Object.DestroyImmediate(tr);
                    hint.transform.localPosition = hud.TitleText.transform.localPosition + new Vector3(0f, -0.36f, 0f);
                    hint.enableAutoSizing = false;
                    hint.fontSize = 1.35f;
                    hint.fontStyle = FontStyles.Normal;
                    hint.color = new Color(0.86f, 0.89f, 0.93f, 0.9f);
                    hint.text = HintText;
                    var rt = hint.GetComponent<RectTransform>();
                    if (rt != null) rt.sizeDelta = new Vector2(8f, 0.4f);
                }
                hint.gameObject.SetActive(show);
            } catch { }
        }

        [HarmonyPatch(typeof(IntroCutscene), nameof(IntroCutscene.OnDestroy))]
        private static class RoundStartResetPatch { public static void Postfix() => notes.Clear(); }

        [HarmonyPatch(typeof(AmongUsClient), nameof(AmongUsClient.OnGameJoined))]
        private static class LobbyResetPatch { public static void Postfix() => notes.Clear(); }

        // ------------------------------------------------------------------ diagnostics

        private static readonly string DiagMode = Environment.GetEnvironmentVariable("UTS_PROTO_DIAG") ?? "";
        private static void Log(string s) => UsefulTORStuffPlugin.Logger?.LogInfo("[MeetingNotes] " + s);

        [HarmonyPatch(typeof(MainMenuManager), nameof(MainMenuManager.Start))]
        private static class DiagMenuPatch {
            private static bool fired;
            public static bool Prepare() => DiagMode == "notes";
            public static void Postfix() {
                if (fired) return;
                fired = true;
                MeetingNotesDriver.Instance.StartCoroutine(Diag().WrapToIl2Cpp());
            }
        }

        private static List<PlayerControl> Dummies() {
            var lp = PlayerControl.LocalPlayer;
            return PlayerControl.AllPlayerControls.ToArray().Where(p => p != null && p != lp && p.Data != null).ToList();
        }

        private static string ChipText(byte id) {
            return chips.TryGetValue(id, out var c) && c != null && c.gameObject.activeInHierarchy ? c.text : "";
        }

        // the hint as a player sees it: its own line, or the tail of the FreshDeaths line
        private static bool HintVisible() {
            var hud = MeetingHud.Instance;
            if (hud == null || hud.TitleText == null) return false;
            return hud.TitleText.transform.parent.GetComponentsInChildren<TextMeshPro>().Any(t => t.text.Contains("Right-click a player"));
        }

        private static IEnumerator Meeting(string what) {
            try { PlayerControl.LocalPlayer.CmdReportDeadBody(null); Log($"diag: {what} called"); }
            catch (Exception e) { Log($"diag: FAIL {what} {e.Message}"); }
            float t0 = Time.time;
            while (MeetingHud.Instance == null && Time.time - t0 < 15f) yield return null;
            yield return new WaitForSeconds(12f);   // intro over
        }

        private static IEnumerator Diag() {
            float t0 = Time.time;
            while (true) {
                bool ok = false;
                try { ok = EOSManager.Instance != null && EOSManager.Instance.HasFinishedLoginFlow(); } catch { }
                if (ok) break;
                if (Time.time - t0 > 60f) { Log("diag: FAIL login timeout"); Log("diag: all done"); yield break; }
                yield return null;
            }
            try {
                var popover = UnityEngine.Object.FindObjectOfType<FreeplayPopover>(true);
                for (var t = popover.transform; t != null; t = t.parent) if (!t.gameObject.activeSelf) t.gameObject.SetActive(true);
                popover.Show();
                popover.PlayMap(MapNames.Skeld);
                Log("diag: freeplay started");
            } catch (Exception e) { Log($"diag: FAIL freeplay {e.Message}"); Log("diag: all done"); yield break; }

            t0 = Time.time;
            while (ShipStatus.Instance == null || PlayerControl.LocalPlayer == null || HudManager.Instance == null) {
                if (Time.time - t0 > 60f) { Log("diag: FAIL no ship"); Log("diag: all done"); yield break; }
                yield return null;
            }
            yield return new WaitForSeconds(6f);
            string dir = Path.Combine(BepInEx.Paths.BepInExRootPath, "UTSProtoShots");
            Directory.CreateDirectory(dir);
            var d = Dummies();
            Log($"diag: dummies {d.Count}");
            if (d.Count < 3) { Log("diag: FAIL need three dummies"); Log("diag: all done"); yield break; }
            byte a = d[0].PlayerId, b = d[1].PlayerId, c = d[2].PlayerId, me = PlayerControl.LocalPlayer.PlayerId;

            yield return Meeting("meeting 1");
            yield return new WaitForSeconds(3f);
            var hud = MeetingHud.Instance;
            if (hud == null) { Log("diag: FAIL no meeting"); Log("diag: all done"); yield break; }
            Log(HintVisible() ? "diag: OK hint shown while no note exists" : "diag: FAIL no hint");
            ScreenCapture.CaptureScreenshot(Path.Combine(dir, "notes_hint.png"));
            yield return new WaitForSeconds(1f);

            // hit test: the centre of a plate finds that plate, a point far outside finds none
            var pa = hud.playerStates.FirstOrDefault(x => x != null && x.TargetPlayerId == b);
            bool hit = pa != null && PlateAt(pa.Background.bounds.center)?.TargetPlayerId == b && PlateAt(new Vector2(-50f, -50f)) == null;
            Log(hit ? "diag: OK right-click hit test finds the plate" : "diag: FAIL hit test");

            Cycle(a);                    // ?
            Cycle(b); Cycle(b);          // SUS
            Cycle(c); Cycle(c); Cycle(c); // SAFE
            int own = Cycle(me);
            yield return new WaitForSeconds(0.5f);
            string sa = ChipText(a), sb = ChipText(b), sc = ChipText(c), sm = ChipText(me);
            Log(sa == "?" && sb == "SUS" && sc == "SAFE" && sm == "" && own == 0
                ? "diag: OK three notes on three plates, none on your own"
                : $"diag: FAIL notes '{sa}' '{sb}' '{sc}' own '{sm}' {own}");
            Log(!HintVisible() ? "diag: OK hint gone after the first note" : "diag: FAIL hint still there");
            ScreenCapture.CaptureScreenshot(Path.Combine(dir, "notes_meeting1.png"));
            yield return new WaitForSeconds(1f);

            // close the meeting and call a second one: notes must still be there
            try { hud.RpcClose(); Log("diag: meeting 1 closed"); } catch (Exception e) { Log($"diag: close {e.Message}"); }
            t0 = Time.time;
            while (MeetingHud.Instance != null && Time.time - t0 < 20f) yield return null;
            yield return new WaitForSeconds(4f);
            yield return new WaitForSeconds(2f);
            yield return Meeting("meeting 2");
            if (MeetingHud.Instance == null) { Log("diag: FAIL no second meeting"); Log("diag: all done"); yield break; }
            yield return new WaitForSeconds(0.5f);
            sa = ChipText(a); sb = ChipText(b); sc = ChipText(c);
            Log(sa == "?" && sb == "SUS" && sc == "SAFE" ? "diag: OK notes kept into the next meeting" : $"diag: FAIL after meeting 2 '{sa}' '{sb}' '{sc}'");
            Cycle(c);                    // SAFE -> none
            yield return new WaitForSeconds(0.3f);
            Log(ChipText(c) == "" ? "diag: OK cycling past SAFE removes the note" : "diag: FAIL note not removed");
            ScreenCapture.CaptureScreenshot(Path.Combine(dir, "notes_meeting2.png"));
            yield return new WaitForSeconds(1f);

            Enabled.Value = false;
            yield return new WaitForSeconds(0.3f);
            Log(ChipText(a) == "" && ChipText(b) == "" ? "diag: OK switch off hides every note" : "diag: FAIL notes visible while off");
            ScreenCapture.CaptureScreenshot(Path.Combine(dir, "notes_off.png"));
            yield return new WaitForSeconds(1f);
            Enabled.Value = true;
            Log("diag: all done");
        }
    }

    /// <summary>Per-frame input for MeetingNotes and the host of its self-test coroutine.</summary>
    public class MeetingNotesDriver : MonoBehaviour {
        public MeetingNotesDriver(IntPtr ptr) : base(ptr) { }
        internal static MeetingNotesDriver Instance;
        private void Awake() { Instance = this; }
        private void Update() { try { MeetingNotes.Tick(); } catch { } }
    }
}
