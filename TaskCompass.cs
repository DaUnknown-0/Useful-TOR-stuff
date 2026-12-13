// Useful TOR Stuff - Copyright (C) 2026 DaUnknown-0
// Licensed under GPL-3.0-or-later. See LICENSE for details.
// Based on The Other Roles (https://github.com/TheOtherRolesAU/TheOtherRoles), GPL-3.0.

/*
 * TaskCompass - press a key (default X) and yellow arrows point to your unfinished tasks for a few seconds.
 *
 * Meant for maps you do not know yet (custom maps, Submerged, a new Atlas map): the minimap already shows
 * where your tasks are, this only saves opening it. One arrow per unfinished task, aimed at the nearest
 * console that is valid for the task's CURRENT step (multi-step tasks move on to their next station).
 *
 * Host option 2352 "Task Compass" (General, default Off). Read through UTSGate like every rule option of
 * this mod; it is local display only, the option just lets a host who wants "no help" switch it off.
 * The key is a local BepInEx config entry ([TaskCompass] Key).
 *
 * Not shown in meetings, in the lobby, with the map or a minigame open, or while the chat is open.
 *
 * Diagnostics: UTS_PROTO_DIAG=compass (freeplay, press, screenshots in BepInEx/UTSProtoShots).
 */

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BepInEx.Configuration;
using BepInEx.Unity.IL2CPP.Utils.Collections;
using HarmonyLib;
using TheOtherRoles;
using TheOtherRoles.Objects;
using Types = TheOtherRoles.CustomOption.CustomOptionType;
using UnityEngine;

namespace UsefulTORStuff {
    public static class TaskCompass {
        public const int OptionId = 2352;
        public static CustomOption Option;
        internal static ConfigEntry<KeyCode> Key;
        internal static ConfigEntry<float> Seconds;

        private static readonly Color ArrowColor = new Color(1f, 0.9f, 0.15f, 1f);
        // TOR's arrow sprite (points right), but not TOR's screen-edge ArrowBehaviour: at the screen edge the arrows sat
        // right behind the HUD buttons (first test run). Ours circle the player instead.
        internal class Pointer {
            public GameObject arrow;
            public SpriteRenderer image;
            public Vector3 target;
            public float nextAim;
        }
        private static readonly List<(Pointer arrow, PlayerTask task)> arrows = new List<(Pointer, PlayerTask)>();
        private static float hideAt;
        private const float Ring = 1.25f;       // distance from the player's centre
        private const float Near = 1.9f;        // closer than this the arrow hangs over the console instead

        public static void Bind(ConfigFile cfg) {
            Key = cfg.Bind("TaskCompass", "Key", KeyCode.X, "Key that shows arrows to your unfinished tasks for a few seconds (if the host allows the Task Compass).");
            Seconds = cfg.Bind("TaskCompass", "Seconds", 4f, "How long the arrows stay (1-15).");
        }

        public static void CreateOptions() {
            try {
                Option = CustomOption.Create(OptionId, Types.General, "Task Compass", false, null, true);
                UTSLocalization.BindOptionTitle(Option, "uts.taskcompass.option_name");
            } catch (Exception e) {
                UsefulTORStuffPlugin.Logger?.LogError($"[TaskCompass] CreateOptions failed: {e}");
            }
        }

        internal static bool Allowed => Option == null || UTSGate.Bool(Option);
        internal static int ActiveArrows => arrows.Count(a => a.arrow?.arrow != null && a.arrow.arrow.activeSelf);

        private static bool CanShow(out string why) {
            why = null;
            var lp = PlayerControl.LocalPlayer;
            if (lp == null || ShipStatus.Instance == null) { why = "no round"; return false; }
            if (MeetingHud.Instance != null || ExileController.Instance != null) { why = "meeting"; return false; }
            if (LobbyBehaviour.Instance != null) { why = "lobby"; return false; }
            if (Minigame.Instance != null) { why = "minigame"; return false; }
            if (MapBehaviour.Instance != null && MapBehaviour.Instance.IsOpen) { why = "map open"; return false; }
            var hud = HudManager.Instance;
            if (hud != null && hud.Chat != null && hud.Chat.IsOpenOrOpening) { why = "chat open"; return false; }
            if (!Allowed) { why = "switched off by the host"; return false; }
            return true;
        }

        // Unfinished tasks that have a place on the map (sabotage tasks and the impostor's fake-task note excluded).
        private static IEnumerable<PlayerTask> OpenTasks(PlayerControl lp) {
            if (lp.myTasks == null) yield break;
            foreach (var t in lp.myTasks) {
                if (t == null || t.IsComplete) continue;
                if (t.TryCast<SabotageTask>() != null || t.TryCast<ImportantTextTask>() != null) continue;
                yield return t;
            }
        }

        private static bool Target(PlayerTask task, Vector2 from, out Vector3 pos) {
            pos = Vector3.zero;
            float best = float.MaxValue;
            bool found = false;
            try {
                var consoles = task.FindConsoles();
                if (consoles != null)
                    foreach (var c in consoles) {
                        if (c == null) continue;
                        Vector2 p = c.transform.position;
                        float d = (p - from).sqrMagnitude;
                        if (d < best) { best = d; pos = c.transform.position; found = true; }
                    }
            } catch { }
            if (found) return true;
            try {
                var locs = task.Locations;
                if (locs != null)
                    foreach (var p in locs) {
                        float d = (p - from).sqrMagnitude;
                        if (d < best) { best = d; pos = p; found = true; }
                    }
            } catch { }
            return found;
        }

        public static int Show() {
            Hide();
            if (!CanShow(out string why)) {
                UsefulTORStuffPlugin.Logger?.LogInfo($"[TaskCompass] not shown: {why}");
                return 0;
            }
            var lp = PlayerControl.LocalPlayer;
            Vector2 me = lp.GetTruePosition();
            foreach (var task in OpenTasks(lp)) {
                if (!Target(task, me, out var pos)) continue;
                var go = new GameObject("UTS_CompassArrow") { layer = 5 };
                var sr = go.AddComponent<SpriteRenderer>();
                sr.sprite = Arrow.getSprite();
                sr.color = ArrowColor;
                go.transform.localScale = Vector3.one * 0.6f;
                var a = new Pointer { arrow = go, image = sr, target = pos, nextAim = Time.time + 0.25f };
                arrows.Add((a, task));
                Place(a, lp, 1f);
            }
            hideAt = Time.time + Mathf.Clamp(Seconds.Value, 1f, 15f);
            UsefulTORStuffPlugin.Logger?.LogInfo($"[TaskCompass] {arrows.Count} arrow(s)");
            return arrows.Count;
        }

        private static void Place(Pointer a, PlayerControl lp, float alpha, int stack = 0) {
            Vector3 c = lp.transform.position;
            Vector2 d = (Vector2)a.target - (Vector2)c;
            float bob = Mathf.Sin(Time.time * 6f) * 0.06f;
            Vector2 at;
            float angle;
            if (d.magnitude < Near) {
                at = (Vector2)a.target + new Vector2(0f, 0.75f + bob);   // hanging over the console, pointing down
                angle = -90f;
            } else {
                Vector2 dir = d.normalized;
                at = (Vector2)c + dir * (Ring + 0.5f * stack + bob);   // arrows in nearly the same direction line up outwards
                angle = Mathf.Atan2(dir.y, dir.x) * Mathf.Rad2Deg;
            }
            a.arrow.transform.position = new Vector3(at.x, at.y, c.z - 1f);
            a.arrow.transform.rotation = Quaternion.Euler(0f, 0f, angle);
            var col = ArrowColor;
            col.a = alpha;
            a.image.color = col;
        }

        public static void Hide() {
            foreach (var (a, _) in arrows)
                try { if (a?.arrow != null) UnityEngine.Object.Destroy(a.arrow); } catch { }
            arrows.Clear();
        }

        internal static void Tick() {
            try {
                bool pressed = false;
                try { pressed = Key != null && Key.Value != KeyCode.None && Input.GetKeyDown(Key.Value); } catch { }
                if (pressed) {
                    var hud = HudManager.Instance;
                    bool typing = hud != null && hud.Chat != null && hud.Chat.IsOpenOrOpening;
                    if (!typing) Show();
                }
                if (arrows.Count == 0) return;
                if (Time.time > hideAt || !CanShow(out _)) { Hide(); return; }
                var lp = PlayerControl.LocalPlayer;
                Vector2 me = lp.GetTruePosition();
                // re-aim every frame: a finished step moves the task to its next console, a finished task drops out
                for (int i = arrows.Count - 1; i >= 0; i--) {
                    var (a, task) = arrows[i];
                    bool aim = Time.time >= a.nextAim;   // FindConsoles scans the scene: four times a second is plenty
                    Vector3 pos = a.target;
                    if (aim) a.nextAim = Time.time + 0.25f;
                    if (a?.arrow == null || task == null || task.IsComplete || (aim && !Target(task, me, out pos))) {
                        try { if (a?.arrow != null) UnityEngine.Object.Destroy(a.arrow); } catch { }
                        arrows.RemoveAt(i);
                        continue;
                    }
                    a.target = pos;
                }
                float alpha = Mathf.Clamp01((hideAt - Time.time) / 0.6f);   // fade out over the last 0.6 s
                Vector2 cen = lp.transform.position;
                for (int i = 0; i < arrows.Count; i++) {
                    var a = arrows[i].arrow;
                    Vector2 di = (Vector2)a.target - cen;
                    int stack = 0;
                    if (di.magnitude >= Near)
                        for (int j = 0; j < i; j++) {
                            Vector2 dj = (Vector2)arrows[j].arrow.target - cen;
                            if (dj.magnitude >= Near && Vector2.Angle(di, dj) < 14f) stack++;
                        }
                    Place(a, lp, alpha, stack);
                }
            } catch (Exception e) {
                UsefulTORStuffPlugin.Logger?.LogWarning($"[TaskCompass] {e.Message}");
                Hide();
            }
        }

        // ------------------------------------------------------------------ diagnostics

        private static readonly string DiagMode = Environment.GetEnvironmentVariable("UTS_PROTO_DIAG") ?? "";
        private static float diagWalk;
        private static void Log(string s) => UsefulTORStuffPlugin.Logger?.LogInfo("[TaskCompass] " + s);

        [HarmonyPatch(typeof(MainMenuManager), nameof(MainMenuManager.Start))]
        private static class DiagMenuPatch {
            private static bool fired;
            public static bool Prepare() => DiagMode == "compass";
            public static void Postfix(MainMenuManager __instance) {
                if (fired) return;
                fired = true;
                TaskCompassDriver.Instance.StartCoroutine(Diag().WrapToIl2Cpp());   // the menu object dies with the scene change
            }
        }

        [HarmonyPatch(typeof(PlayerPhysics), nameof(PlayerPhysics.FixedUpdate))]
        private static class DiagWalkPatch {
            public static bool Prepare() => DiagMode == "compass";
            public static void Postfix(PlayerPhysics __instance) {
                try {
                    if (diagWalk == 0f || __instance == null || !__instance.AmOwner || __instance.body == null) return;
                    __instance.body.velocity = new Vector2(diagWalk * 2.5f, 0f);
                } catch { }
            }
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
            var lp = PlayerControl.LocalPlayer;
            int open = OpenTasks(lp).Count();
            Log($"diag: option {(Option != null ? Option.id : -1)} allowed {Allowed}, open tasks {open}");

            ScreenCapture.CaptureScreenshot(Path.Combine(dir, "compass_before.png"));
            yield return new WaitForSeconds(0.4f);
            int n = Show();
            yield return new WaitForSeconds(0.5f);
            int act = ActiveArrows;
            try {
                var cam = Camera.main;
                foreach (var (a, task) in arrows) {
                    var sp = cam != null ? cam.WorldToScreenPoint(a.arrow.transform.position) : Vector3.zero;
                    Log($"diag: arrow {task.TaskType} world {a.arrow.transform.position} screen {sp} visible {a.image.enabled && a.arrow.activeInHierarchy} alpha {a.image.color.a}");
                }
            } catch (Exception e) { Log($"diag: arrow dump {e.Message}"); }
            Log(n > 0 && act == n ? $"diag: OK {n} arrows for {open} open tasks" : $"diag: FAIL arrows {n}/{act} for {open} tasks");
            ScreenCapture.CaptureScreenshot(Path.Combine(dir, "compass_spawn.png"));
            yield return new WaitForSeconds(0.6f);

            diagWalk = 1f;
            yield return new WaitForSeconds(1.4f);
            diagWalk = 0f;
            yield return new WaitForSeconds(0.3f);
            Log(ActiveArrows == n ? "diag: OK arrows follow while walking" : $"diag: FAIL arrows after walking {ActiveArrows}");
            ScreenCapture.CaptureScreenshot(Path.Combine(dir, "compass_walked.png"));

            yield return new WaitForSeconds(Seconds.Value + 0.5f);
            Log(arrows.Count == 0 ? "diag: OK arrows gone after the time" : $"diag: FAIL arrows still there {arrows.Count}");
            try {
                int left = 0;
                foreach (var sr in UnityEngine.Object.FindObjectsOfType<SpriteRenderer>())
                    if (sr != null && sr.gameObject.name == "UTS_CompassArrow" && sr.gameObject.activeInHierarchy) left++;
                Log(left == 0 ? "diag: OK no compass arrow left in the scene" : $"diag: FAIL {left} compass arrows left in the scene");
            } catch (Exception e) { Log($"diag: scan {e.Message}"); }
            ScreenCapture.CaptureScreenshot(Path.Combine(dir, "compass_gone.png"));
            yield return new WaitForSeconds(0.3f);   // the shot is written at the end of the frame: no new arrows before that

            // finishing a task removes its arrow
            Show();
            int before = arrows.Count;
            try {
                var first = arrows.Count > 0 ? arrows[0].task : null;
                var nt = first?.TryCast<NormalPlayerTask>();
                if (nt != null) {
                    Log($"diag: completing '{nt.TaskType}' step {nt.taskStep}/{nt.MaxStep}");
                    while (!nt.IsComplete) nt.NextStep();
                }
            } catch (Exception e) { Log($"diag: complete failed {e.Message}"); }
            yield return new WaitForSeconds(0.5f);
            Log(arrows.Count == before - 1 ? "diag: OK finished task drops its arrow" : $"diag: FAIL arrows {before} -> {arrows.Count}");

            // the host option switches it off
            Hide();
            Option.updateSelection(0);
            int off = Show();
            Log(off == 0 ? "diag: OK option off shows nothing" : $"diag: FAIL option off still {off}");
            Option.updateSelection(1);

            // and nothing in a meeting
            try { lp.CmdReportDeadBody(null); } catch { }
            t0 = Time.time;
            while (MeetingHud.Instance == null && Time.time - t0 < 15f) yield return null;
            yield return new WaitForSeconds(1f);
            int inMeeting = Show();
            Log(inMeeting == 0 ? "diag: OK nothing in a meeting" : $"diag: FAIL {inMeeting} arrows in a meeting");
            yield return new WaitForSeconds(1f);
            Log("diag: all done");
        }
    }

    /// <summary>Key polling and arrow re-aiming for TaskCompass (own MonoBehaviour: no foreign patch can skip it).</summary>
    public class TaskCompassDriver : MonoBehaviour {
        public TaskCompassDriver(IntPtr ptr) : base(ptr) { }
        internal static TaskCompassDriver Instance;
        private void Awake() { Instance = this; }
        private void Update() { TaskCompass.Tick(); }
    }
}
