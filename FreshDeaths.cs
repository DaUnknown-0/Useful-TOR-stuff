// Useful TOR Stuff - Copyright (C) 2026 DaUnknown-0
// Licensed under GPL-3.0-or-later. See LICENSE for details.
// Based on The Other Roles (https://github.com/TheOtherRolesAU/TheOtherRoles), GPL-3.0.

/*
 * FreshDeaths - who is new on the dead list.
 *
 * In a meeting every dead plate looks the same, whether the player died a minute ago or three meetings
 * back, and in a big lobby people lose track. This marks the plates of everyone who died since the last
 * meeting ended (or since the round started) with an orange "NEW", the reported body with "BODY", and
 * puts one line under the meeting title: "2 died since the last meeting".
 *
 * Nothing new is revealed: the plates already show who is dead, the report shows whose body it was;
 * this only remembers the previous meeting for you. Deaths inside a meeting (a guess, an exile) and
 * during the exile screen are seen by everybody and do not count as new at the next meeting.
 *
 * Bookkeeping, every client for itself (nothing is sent): the living players are written down when the
 * round starts (none written = first meeting, every dead player is new) and again once the meeting AND
 * the exile screen are over. PlayerControl.StartMeeting (runs on every client for every meeting) takes
 * the reported body and fixes the new deaths at that moment.
 *
 * Switch: BepInEx config [FreshDeaths] Enabled (on). Local display only, no host gate.
 * Diagnostics: UTS_PROTO_DIAG=fresh (freeplay, two meetings, screenshots in BepInEx/UTSProtoShots).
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
    public static class FreshDeaths {
        internal static ConfigEntry<bool> Enabled;

        private static readonly Color NewColor = new Color(1f, 0.62f, 0.2f, 1f);
        private static readonly Color BodyColor = new Color(1f, 0.33f, 0.3f, 1f);

        private static HashSet<byte> aliveAfterLast;          // null: nothing written down yet this round
        internal static readonly HashSet<byte> fresh = new(); // dead since the last meeting, fixed at meeting start
        internal static byte bodyId = 255;                     // 255: emergency button
        private static bool firstMeeting = true;
        private static bool inMeetingPhase;

        private static readonly Dictionary<byte, TextMeshPro> tags = new();
        private static TextMeshPro line;
        private static IntPtr hudSeen;

        public static void Bind(ConfigFile cfg) {
            Enabled = cfg.Bind("FreshDeaths", "Enabled", true,
                "In meetings, mark players who died since the last meeting with 'NEW' and the reported body with 'BODY'. Local only.");
        }

        private static void ResetRound() {
            aliveAfterLast = null; fresh.Clear(); bodyId = 255; firstMeeting = true; inMeetingPhase = false;
        }

        private static HashSet<byte> AliveNow() {
            var set = new HashSet<byte>();
            try {
                foreach (var p in Fast.Players)
                    if (p != null && p.Data != null && !p.Data.IsDead && !p.Data.Disconnected) set.Add(p.PlayerId);
            } catch { }
            return set;
        }

        // The meeting starts: fix the reported body and the deaths since the last snapshot.
        internal static void OnMeetingStart(NetworkedPlayerInfo target) {
            fresh.Clear();
            bodyId = target != null ? target.PlayerId : (byte)255;
            firstMeeting = aliveAfterLast == null;
            try {
                foreach (var p in PlayerControl.AllPlayerControls) {
                    if (p == null || p.Data == null || !p.Data.IsDead) continue;
                    if (aliveAfterLast == null || aliveAfterLast.Contains(p.PlayerId)) fresh.Add(p.PlayerId);
                }
            } catch { }
            if (bodyId != 255) fresh.Add(bodyId);
            inMeetingPhase = true;
            UsefulTORStuffPlugin.Logger?.LogInfo($"[FreshDeaths] meeting: {fresh.Count} new death(s), body {(bodyId == 255 ? "none" : bodyId.ToString())}");
        }

        [HarmonyPatch(typeof(PlayerControl), nameof(PlayerControl.StartMeeting))]
        private static class StartMeetingPatch {
            public static void Prefix([HarmonyArgument(0)] NetworkedPlayerInfo target) {
                try { OnMeetingStart(target); } catch (Exception e) { UsefulTORStuffPlugin.Logger?.LogWarning($"[FreshDeaths] start: {e.Message}"); }
            }
        }

        [HarmonyPatch(typeof(IntroCutscene), nameof(IntroCutscene.OnDestroy))]
        private static class RoundStartPatch { public static void Postfix() { ResetRound(); aliveAfterLast = AliveNow(); } }

        [HarmonyPatch(typeof(AmongUsClient), nameof(AmongUsClient.OnGameJoined))]
        private static class LobbyResetPatch { public static void Postfix() => ResetRound(); }

        internal static void Tick() {
            var hud = MeetingHud.Instance;
            if (hud == null) {
                tags.Clear(); line = null; hudSeen = IntPtr.Zero;
                // meeting and exile screen over: write down who is still alive
                bool exile = false;
                try { exile = Fast.ExileUp; } catch { }
                if (inMeetingPhase && !exile) {
                    inMeetingPhase = false;
                    aliveAfterLast = AliveNow();
                    UsefulTORStuffPlugin.Logger?.LogInfo($"[FreshDeaths] after the meeting: {aliveAfterLast.Count} alive");
                }
                return;
            }
            if (hud.Pointer != hudSeen) { hudSeen = hud.Pointer; tags.Clear(); line = null; }
            Draw(hud);
        }

        private static void Draw(MeetingHud hud) {
            bool on = Enabled != null && Enabled.Value;
            if (hud.playerStates == null) return;
            foreach (var a in hud.playerStates) {
                if (a == null) continue;
                byte id = a.TargetPlayerId;
                bool isBody = on && id == bodyId;
                bool isNew = on && fresh.Contains(id);
                tags.TryGetValue(id, out var tag);
                if (tag == null && !isNew && !isBody) continue;
                if (tag == null) tag = MakeTag(a);
                if (tag == null) continue;
                Fast.SetActive(tag.gameObject, isNew || isBody);
                // written on change only: every assignment to .text makes TextMeshPro build its mesh again
                if (isBody) { Fast.SetText(tag, UTSLocalization.Tr("uts.freshdeaths.body")); Fast.SetColor(tag, BodyColor); }
                else if (isNew) { Fast.SetText(tag, UTSLocalization.Tr("uts.freshdeaths.new")); Fast.SetColor(tag, NewColor); }
            }
            DrawLine(hud, on);
        }

        private static TextMeshPro MakeTag(PlayerVoteArea a) {
            try {
                if (a.NameText == null) return null;
                var t = UnityEngine.Object.Instantiate(a.NameText, a.transform);
                t.name = "UTSFreshDeath";
                t.transform.localPosition = new Vector3(1.3f, -0.21f, -1.6f);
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
                tags[a.TargetPlayerId] = t;
                return t;
            } catch (Exception e) {
                UsefulTORStuffPlugin.Logger?.LogWarning($"[FreshDeaths] tag failed: {e.Message}");
                return null;
            }
        }

        internal static string LineText() {
            int n = fresh.Count;
            string key = firstMeeting ? "uts.freshdeaths.first" : "uts.freshdeaths.since";
            return n == 0 ? UTSLocalization.Tr(key + "_none") : UTSLocalization.Tr(key, $"<color=#FF9E33>{n}</color>");
        }

        internal static bool LineShown => Enabled != null && Enabled.Value;

        private static (int, bool, string) lineSaid;
        private static string lineText;
        private static void DrawLine(MeetingHud hud, bool on) {
            try {
                if (line == null) {
                    if (!on || hud.TitleText == null) return;
                    line = UnityEngine.Object.Instantiate(hud.TitleText, hud.TitleText.transform.parent);
                    line.name = "UTSFreshDeathLine";
                    var tr = line.GetComponent<TextTranslatorTMP>();   // would put the title back on the copy
                    if (tr != null) UnityEngine.Object.DestroyImmediate(tr);
                    line.transform.localPosition = hud.TitleText.transform.localPosition + new Vector3(0f, -0.36f, 0f);
                    line.enableAutoSizing = false;
                    line.fontSize = 1.4f;
                    line.fontStyle = FontStyles.Normal;
                    line.color = new Color(0.86f, 0.89f, 0.93f, 0.95f);
                    var rt = line.GetComponent<RectTransform>();
                    if (rt != null) rt.sizeDelta = new Vector2(8f, 0.4f);
                    line.enableWordWrapping = false;   // a second line would cover the top row of plates
                }
                Fast.SetActive(line.gameObject, on);
                if (!on) return;
                var said = (fresh.Count, firstMeeting, MeetingNotes.HintSuffix());
                if (lineText == null || said != lineSaid) { lineSaid = said; lineText = LineText() + said.Item3; }
                Fast.SetText(line, lineText);
            } catch { }
        }

        // ------------------------------------------------------------------ diagnostics

        private static readonly string DiagMode = Environment.GetEnvironmentVariable("UTS_PROTO_DIAG") ?? "";
        private static void Log(string s) => UsefulTORStuffPlugin.Logger?.LogInfo("[FreshDeaths] " + s);

        [HarmonyPatch(typeof(MainMenuManager), nameof(MainMenuManager.Start))]
        private static class DiagMenuPatch {
            private static bool fired;
            public static bool Prepare() => DiagMode == "fresh";
            public static void Postfix() {
                if (fired) return;
                fired = true;
                FreshDeathsDriver.Instance.StartCoroutine(Diag().WrapToIl2Cpp());
            }
        }

        private static string TagText(byte id) => tags.TryGetValue(id, out var t) && t != null && Fast.ActiveInHierarchy(t.gameObject) ? t.text : "";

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
                for (var t = popover.transform; t != null; t = t.parent) if (!Fast.ActiveSelf(t.gameObject)) t.gameObject.SetActive(true);
                popover.Show();
                popover.PlayMap(MapNames.Skeld);
                Log("diag: freeplay started");
            } catch (Exception e) { Log($"diag: FAIL freeplay {e.Message}"); Log("diag: all done"); yield break; }

            t0 = Time.time;
            while (!Fast.ShipUp || !Fast.MeUp || Fast.Hud == null) {
                if (Time.time - t0 > 60f) { Log("diag: FAIL no ship"); Log("diag: all done"); yield break; }
                yield return null;
            }
            yield return new WaitForSeconds(6f);
            string dir = Path.Combine(BepInEx.Paths.BepInExRootPath, "UTSProtoShots");
            Directory.CreateDirectory(dir);
            var lp = PlayerControl.LocalPlayer;
            var d = PlayerControl.AllPlayerControls.ToArray().Where(p => p != null && p != lp && p.Data != null).ToList();
            Log($"diag: dummies {d.Count}");
            if (d.Count < 4) { Log("diag: FAIL need four dummies"); Log("diag: all done"); yield break; }
            ResetRound();   // freeplay has no intro: first meeting, every dead player counts as new

            try { d[0].Die(DeathReason.Kill, false); d[1].Die(DeathReason.Kill, false); } catch (Exception e) { Log($"diag: FAIL die {e.Message}"); }
            yield return new WaitForSeconds(0.5f);
            try { lp.CmdReportDeadBody(d[1].Data); Log("diag: body of dummy 2 reported"); } catch (Exception e) { Log($"diag: FAIL report {e.Message}"); }
            t0 = Time.time;
            while (!Fast.MeetingUp && Time.time - t0 < 15f) yield return null;
            yield return new WaitForSeconds(12f);
            if (!Fast.MeetingUp) { Log("diag: FAIL no meeting"); Log("diag: all done"); yield break; }
            string t1 = TagText(d[0].PlayerId), t2 = TagText(d[1].PlayerId), t3 = TagText(d[2].PlayerId), tm = TagText(lp.PlayerId);
            Log(t1 == UTSLocalization.Tr("uts.freshdeaths.new") && t2 == UTSLocalization.Tr("uts.freshdeaths.body") && t3 == "" && tm == ""
                ? "diag: OK meeting 1: NEW on the other dead, BODY on the reported one, nothing on the living"
                : $"diag: FAIL meeting 1 tags '{t1}' '{t2}' '{t3}' '{tm}'");
            string l1 = line != null && Fast.ActiveInHierarchy(line.gameObject) ? line.text : "";
            Log(l1.StartsWith("First meeting") && l1.Contains(">2<") ? "diag: OK line: " + l1 : "diag: FAIL line '" + l1 + "'");
            ScreenCapture.CaptureScreenshot(Path.Combine(dir, "fresh_meeting1.png"));
            yield return new WaitForSeconds(1f);

            try { MeetingHud.Instance.RpcClose(); Log("diag: meeting 1 closed"); } catch (Exception e) { Log($"diag: close {e.Message}"); }
            t0 = Time.time;
            while ((Fast.MeetingUp || Fast.ExileUp) && Time.time - t0 < 25f) yield return null;
            yield return new WaitForSeconds(3f);
            Log(aliveAfterLast != null && !aliveAfterLast.Contains(d[0].PlayerId) && aliveAfterLast.Contains(d[2].PlayerId)
                ? "diag: OK living written down after the meeting" : "diag: FAIL no snapshot after the meeting");

            try { d[2].Die(DeathReason.Kill, false); } catch (Exception e) { Log($"diag: FAIL die 3 {e.Message}"); }
            yield return new WaitForSeconds(0.5f);
            try { lp.CmdReportDeadBody(null); Log("diag: emergency meeting called"); } catch (Exception e) { Log($"diag: FAIL meeting 2 {e.Message}"); }
            t0 = Time.time;
            while (!Fast.MeetingUp && Time.time - t0 < 15f) yield return null;
            yield return new WaitForSeconds(12f);
            if (!Fast.MeetingUp) { Log("diag: FAIL no second meeting"); Log("diag: all done"); yield break; }
            t1 = TagText(d[0].PlayerId); t2 = TagText(d[1].PlayerId); t3 = TagText(d[2].PlayerId);
            Log(t1 == "" && t2 == "" && t3 == "NEW"
                ? "diag: OK meeting 2: only the new death marked, no BODY on an emergency"
                : $"diag: FAIL meeting 2 tags '{t1}' '{t2}' '{t3}'");
            string l2 = line != null && Fast.ActiveInHierarchy(line.gameObject) ? line.text : "";
            Log(l2.StartsWith("Since the last meeting") && l2.Contains(">1<") ? "diag: OK line: " + l2 : "diag: FAIL line '" + l2 + "'");
            ScreenCapture.CaptureScreenshot(Path.Combine(dir, "fresh_meeting2.png"));
            yield return new WaitForSeconds(1f);

            Enabled.Value = false;
            yield return new WaitForSeconds(0.3f);
            Log(TagText(d[2].PlayerId) == "" && (line == null || !Fast.ActiveInHierarchy(line.gameObject)) ? "diag: OK switch off hides everything" : "diag: FAIL visible while off");
            Enabled.Value = true;
            Log("diag: all done");
        }
    }

    /// <summary>Per-frame bookkeeping for FreshDeaths and the host of its self-test coroutine.</summary>
    public class FreshDeathsDriver : MonoBehaviour {
        public FreshDeathsDriver(IntPtr ptr) : base(ptr) { }
        internal static FreshDeathsDriver Instance;
        private void Awake() { Instance = this; }
        private void Update() { try { FreshDeaths.Tick(); } catch { } }
    }
}
