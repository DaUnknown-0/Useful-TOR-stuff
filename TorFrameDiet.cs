// Useful TOR Stuff - Copyright (C) 2026 DaUnknown-0
// Licensed under GPL-3.0-or-later. See LICENSE for details.
// Based on The Other Roles (https://github.com/TheOtherRolesAU/TheOtherRoles), GPL-3.0.

/*
 * TorFrameDiet - TOR's per-frame code without the il2cpp heap garbage (User 2026-11-13: "fix the memory issue,
 * don't modify TOR's code").
 *
 * THE PROBLEM
 * Two TOR postfixes run all the time: HudManager.Update (Patches/UpdatePatch.cs: name tags and colours, the
 * kill/report/vent buttons, CustomButton.HudUpdate -> CustomButton.Update for every one of the ~110 TOR and UC
 * buttons) and PlayerControl.FixedUpdate (Patches/PlayerControlPatch.cs: targets, outlines, role ticks, for
 * every player at the physics rate). Through Il2CppInterop every call that returns a value type from the game
 * boxes it on the il2cpp heap: Unity's == / != / implicit bool, Time.deltaTime, isActiveAndEnabled,
 * localPosition, and every string handed to the game becomes a new il2cpp string even when it did not change.
 * Measured in the multi-client test: ~65 MB of garbage per lobby-to-lobby cycle from these two alone, which the
 * Boehm GC answers by growing the heap (memory project-il2cpp-gc-pitfalls).
 *
 * WHY NOT A TRANSPILER
 * A Harmony patch on a hot managed TOR method is lost when .NET's tiered compilation recompiles that method
 * from its original IL (memory project-tiering-detour-loss): fine in the test harness (tiering off), gone
 * within seconds on a normal player start. TOR's own file is not touched either.
 *
 * WHAT THIS DOES
 *  1. At the first lobby join it copies, from TOR's loaded assembly, the IL of both postfixes with the helpers
 *     of their classes, CustomButton.HudUpdate and CustomButton.Update into DynamicMethods (MonoMod's
 *     DynamicMethodDefinition). DynamicMethods are never re-tiered, so what is in them stays in them.
 *  2. In the copies, calls are rewritten:
 *       - calls between the copied methods go to the copies (through a dispatcher, see 3);
 *       - Unity's ==, != and implicit bool become a managed reference check plus the native pointer, the same
 *         test Unity makes, without the boxed result;
 *       - TMP_Text.text = s, ActionButton.OverrideText(s) and ActionButton.SetCoolDown(t, max) are skipped when
 *         nothing changed (TextMeshPro itself ignores an identical text, but the il2cpp string was already made);
 *       - HUD copies only (they run once per frame): Time.deltaTime, Behaviour.isActiveAndEnabled and
 *         Transform.localPosition are read once per frame per object, and HudUpdate's
 *         RemoveAll(item => item.actionButton == null) uses the cheap test. The FixedUpdate copies keep those
 *         calls: there deltaTime is the physics step and several physics steps can fall into one frame.
 *  3. Patches other mods put on the copied TOR methods (Forgotten Fixes' own audit guards, Unknown's Collection's
 *     ButtonLabelGuard, the Medic charges, MultiModifiers' mini age...) are run around the copy in Harmony's
 *     order: prefixes (a false one skips the body), body, postfixes, finalizers. Only patches whose parameters
 *     are __instance and/or __exception can be run this way; a method with any other patch (setTarget's
 *     __result patches) keeps calling TOR's original, so no patch is ever skipped. Changed
 *     patch lists are picked up at the next lobby join.
 *  4. TOR's two postfixes are swapped for ones of this file that call the copies, one priority step above
 *     TOR's so they keep their place in front of every postfix that used to run after them. If a copy throws
 *     repeatedly, TOR's own postfix is put back and that part of the diet stays off for the session.
 * Switch: [Performance] TOR Frame Diet (default on). Behaviour stays TOR's: the copies are TOR's IL.
 *
 * SECOND PASS (2026-12-22), on top of UnityFast.cs (engine functions by address):
 *  - more calls inside the copies are cheap ones: LocalPlayer / MeetingHud / ExileController (no new wrapper per
 *    read), PlayerControl.Data and RoleBehaviour.IsImpostor (once per frame), SetActive / enabled / sprite / colour /
 *    material writes that would change nothing, GetKeyDown, and `foreach` over AllPlayerControls (il2cpp's
 *    enumerator boxes itself and every MoveNext).
 *  - CustomButton.HudUpdate is a loop of our own (TorButtonLoop): a button the local player cannot have costs a few
 *    field reads instead of an Update.
 *  - Name tags (text and colour) are written once per frame with the final result, see Draft.
 *  - TOR's role line in the task list asks RoleInfo.getRoleInfoForPlayer every physics tick and the name colour every
 *    frame, each with some 50 postfixes of the role mods behind it: 10 times a second, and at once when the task list
 *    itself changes. The info texts under the names (updatePlayerInfo) run at the same pace, and at once when a
 *    meeting opens or closes, the local player dies or the player list changes.
 */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.ExceptionServices;
using BepInEx.Configuration;
using HarmonyLib;
using MonoMod.Utils;
using TheOtherRoles.Objects;
using UnityEngine;
using OpCodes = Mono.Cecil.Cil.OpCodes;

namespace UsefulTORStuff {

    public static class TorFrameDiet {
        internal static ConfigEntry<bool> Enabled;

        private static bool installed;
        private static Harmony harmony;
        private static string patchSignature = "";

        internal static void Bind(ConfigFile config) {
            Enabled = config.Bind("Performance", "TOR Frame Diet", true,
                "Run TOR's per-frame code (HUD, buttons, player FixedUpdate) from copies that do not litter the il2cpp heap. Off = TOR's original.");
        }

        // ================================================================================================
        // Cheap replacements (only the copies call these)
        // ================================================================================================
        private static float deltaTime;
        private static readonly Dictionary<IntPtr, (float t, float max)> coolCache = new();

        private static bool Gone(UnityEngine.Object o) => Fast.Dead(o);

        // Unity: two missing objects are equal, a missing one equals null, else identity (the native object).
        public static bool Exists(UnityEngine.Object o) => Fast.Alive(o);
        public static bool Eq(UnityEngine.Object a, UnityEngine.Object b) => ReferenceEquals(a, b) || Fast.Same(a, b);
        public static bool Neq(UnityEngine.Object a, UnityEngine.Object b) => !Eq(a, b);
        public static float DeltaTime() => deltaTime;

        public static bool IsActiveAndEnabled(Behaviour b) => Fast.ActiveAndEnabled(b);
        public static Vector3 GetLocalPosition(Transform t) => Fast.LocalPosition(t);
        public static void SetLocalPosition(Transform t, Vector3 v) {
            var c = Fast.LocalPosition(t);
            if (c.x == v.x && c.y == v.y && c.z == v.z) return;
            t.localPosition = v;
        }

        public static PlayerControl LocalPlayer() => Fast.Me;
        public static MeetingHud MeetingInstance() => Fast.Meeting.Value;
        public static ExileController ExileInstance() => Fast.Exile.Value;
        public static bool KeyDown(KeyCode k) => FastInput.GetKeyDown(k);

        // The same answer all frame long, but a method call each time.
        private static readonly Dictionary<IntPtr, (int f, NetworkedPlayerInfo d)> dataCache = new();
        private static readonly Dictionary<IntPtr, (int f, bool v)> impostorCache = new();

        public static NetworkedPlayerInfo Data(PlayerControl p) {
            var ptr = Fast.Ptr(p);
            if (ptr == IntPtr.Zero) return p.Data;
            int f = FastTime.frameCount;
            if (dataCache.TryGetValue(ptr, out var c) && c.f == f) return c.d;
            var d = p.Data;
            if (Fast.Alive(d)) dataCache[ptr] = (f, d);
            return d;
        }

        public static bool IsImpostor(RoleBehaviour r) {
            var ptr = Fast.Ptr(r);
            if (ptr == IntPtr.Zero) return r.IsImpostor;
            int f = FastTime.frameCount;
            if (impostorCache.TryGetValue(ptr, out var c) && c.f == f) return c.v;
            bool v = r.IsImpostor;
            if (impostorCache.Count > 256) impostorCache.Clear();
            impostorCache[ptr] = (f, v);
            return v;
        }

        // ---- name tags are written once per frame ----------------------------------------------------------
        // TOR resets every name to plain white text and then colours and suffixes it again (role colour, lovers' heart,
        // mini age...). The end result rarely changes, but TextMeshPro saw two writes per frame and rebuilt the text's
        // mesh every frame, for the own name always. From the end of the button loop to the end of the HUD copy the
        // writes go into drafts; what differs from the label then is written once.
        private sealed class Draft {
            internal TMPro.TMP_Text Label;
            internal string Text;
            internal Color Color;
            internal bool HasText, HasColor;
        }
        private static readonly Dictionary<IntPtr, Draft> drafts = new();
        private static readonly List<Draft> drafted = new();
        private static bool drafting, draftsOk;

        private static Draft DraftOf(TMPro.TMP_Text t, bool create) {
            var p = Fast.Ptr(t);
            if (p == IntPtr.Zero) return null;
            if (!drafts.TryGetValue(p, out var d)) {
                if (!create) return null;
                drafts[p] = d = new Draft { Label = t };
            }
            if (create && !d.HasText && !d.HasColor) drafted.Add(d);
            return d;
        }
        private static void WriteDrafts() {
            if (!drafting) return;
            drafting = false;
            foreach (var d in drafted) {
                try {
                    if (Fast.Alive(d.Label)) {
                        if (d.HasText) SetText(d.Label, d.Text);
                        if (d.HasColor) SetGraphicColor(d.Label, d.Color);
                    }
                } finally { d.HasText = d.HasColor = false; d.Text = null; }
            }
            drafted.Clear();
            if (drafts.Count > 64) drafts.Clear();       // labels of meetings and rounds gone by
        }

        public static string GetText(TMPro.TMP_Text t) => drafting && DraftOf(t, false) is { HasText: true } d ? d.Text : t.text;
        // `GameOptionsManager.Instance.currentGameOptions.GameMode`, asked by every tick and several HUD helpers
        private static IntPtr modeOf;
        private static int modeAt = -1;
        private static AmongUs.GameOptions.GameModes mode;
        public static AmongUs.GameOptions.GameModes GameMode(AmongUs.GameOptions.IGameOptions o) {
            int f = FastTime.frameCount;
            if (modeAt != f || modeOf != o.Pointer) { mode = o.GameMode; modeOf = o.Pointer; modeAt = f; }
            return mode;
        }
        private static GameOptionsManager optionsManager;
        private static int optionsAt = -1;
        public static GameOptionsManager OptionsManager() {
            int f = FastTime.frameCount;
            if (optionsAt != f) { optionsManager = GameOptionsManager.Instance; optionsAt = f; }
            return optionsManager;
        }

        public static Color GetGraphicColor(UnityEngine.UI.Graphic g) =>
            g is not TMPro.TMP_Text t ? g.color : drafting && DraftOf(t, false) is { HasColor: true } d ? d.Color : t.m_fontColor;
        public static void SetGraphicColor(UnityEngine.UI.Graphic g, Color c) {
            if (g is TMPro.TMP_Text t) {
                if (drafting && DraftOf(t, true) is { } d) { d.Color = c; d.HasColor = true; return; }
                var have = t.m_fontColor;
                if (have.r == c.r && have.g == c.g && have.b == c.b && have.a == c.a) return;
            }
            g.color = c;
        }

        public static void MatFloat(Material m, string name, float v) => Fast.SetFloat(m, Fast.ShaderId(name), v);
        public static void MatColor(Material m, string name, Color v) => Fast.SetColor(m, Fast.ShaderId(name), v);
        public static bool MushroomActive() => TorPerfFixes.MushroomActive();

        // foreach over an il2cpp List<PlayerControl>: reads the list's own array (the layout TOR's GetFastEnumerator uses)
        public sealed unsafe class Players {
            private readonly Il2CppSystem.Collections.Generic.List<PlayerControl> list;   // keeps the list alive
            private readonly IntPtr ptr;
            private int next;
            internal PlayerControl Item;
            internal Players(Il2CppSystem.Collections.Generic.List<PlayerControl> l) { list = l; ptr = l.Pointer; }
            internal bool Next() {
                var items = *(IntPtr*)(ptr + 2 * IntPtr.Size);
                int size = *(int*)(ptr + 3 * IntPtr.Size);
                if (items == IntPtr.Zero || next >= size) { Item = null; return false; }
                var p = *(IntPtr*)(items + 4 * IntPtr.Size + next++ * IntPtr.Size);
                Item = p == IntPtr.Zero ? null : Il2CppInterop.Runtime.Runtime.Il2CppObjectPool.Get<PlayerControl>(p);
                return true;
            }
        }
        public static Players PlayersOf(Il2CppSystem.Collections.Generic.List<PlayerControl> l) => new(l);
        public static bool PlayersNext(Players e) => e.Next();
        public static PlayerControl PlayersCurrent(Players e) => e.Item;

        // ---- the slow questions behind the per-tick texts ---------------------------------------------------
        private const float TextInterval = 0.1f;
        private static readonly Dictionary<(IntPtr, bool), (float at, PlayerControl p, List<TheOtherRoles.RoleInfo> infos)> infoCache = new();

        public static List<TheOtherRoles.RoleInfo> RoleInfos(PlayerControl p, bool showModifier) {
            var ptr = Fast.Ptr(p);
            if (ptr == IntPtr.Zero) return TheOtherRoles.RoleInfo.getRoleInfoForPlayer(p, showModifier);
            float now = FastTime.realtimeSinceStartup;
            if (infoCache.TryGetValue((ptr, showModifier), out var c) && now - c.at < TextInterval) return c.infos;
            var infos = TheOtherRoles.RoleInfo.getRoleInfoForPlayer(p, showModifier);
            infoCache[(ptr, showModifier)] = (now, p, infos);
            return infos;
        }

        private static float descriptionAt = float.NegativeInfinity;
        private static long descriptionTasks;
        private static unsafe long TaskListMark(PlayerControl p) {
            var l = p.myTasks;
            if (l == null) return 0;
            var ptr = l.Pointer;
            var items = *(IntPtr*)(ptr + 2 * IntPtr.Size);
            int size = *(int*)(ptr + 3 * IntPtr.Size);
            long h = (long)ptr * 31 + size;
            for (int i = 0; i < size; i++) h = h * 1000003 + (long)*(IntPtr*)(items + 4 * IntPtr.Size + i * IntPtr.Size);
            return h;
        }
        public static void RefreshRoleDescription(PlayerControl p) {
            float now = FastTime.realtimeSinceStartup;
            if (now - descriptionAt < TextInterval && TaskListMark(p) == descriptionTasks) return;
            descriptionAt = now;
            TheOtherRoles.Helpers.refreshRoleDescription(p);
            descriptionTasks = TaskListMark(p);
        }

        private static float infoTextAt = float.NegativeInfinity;
        private static (IntPtr meeting, IntPtr me, bool dead, int players) infoTextFor;
        private static bool InfoTextDue() {
            var me = Fast.Me;
            var state = (Fast.Meeting.Raw, Fast.Ptr(me), Fast.Alive(me) && Data(me)?.IsDead == true, PlayerCount());
            float now = FastTime.realtimeSinceStartup;
            if (state == infoTextFor && now - infoTextAt < TextInterval) return false;
            infoTextFor = state;
            infoTextAt = now;
            return true;
        }
        private static unsafe int PlayerCount() {
            var l = PlayerControl.AllPlayerControls;
            return l == null ? 0 : *(int*)(l.Pointer + 3 * IntPtr.Size);
        }

        /// Role data of a finished round must not colour the first tenth of a second of the next one.
        internal static void ForgetTexts() {
            infoCache.Clear();
            descriptionAt = infoTextAt = float.NegativeInfinity;
        }

        public static void SetText(TMPro.TMP_Text t, string s) {
            if (drafting && DraftOf(t, true) is { } d) { d.Text = s; d.HasText = true; return; }
            if (s != null && Fast.SaysText(t, s)) return;
            t.text = s;
        }

        public static void OverrideText(ActionButton b, string s) {
            var l = b.buttonLabelText;
            if (!Gone(l) && s != null && Fast.SaysText(l, s)) return;
            b.OverrideText(s);
        }

        public static void SetCoolDown(ActionButton b, float timer, float max) {
            var p = b.Pointer;
            if (coolCache.TryGetValue(p, out var c) && c.t == timer && c.max == max) return;
            b.SetCoolDown(timer, max);
            coolCache[p] = (timer, max);
        }

        private static Il2CppSystem.Collections.Generic.List<PlayerControl> noPlayers;
        public static Il2CppSystem.Collections.Generic.List<PlayerControl> NoPlayers() {
            // never added to: only enumerated (reading Count every tick would box it)
            return noPlayers ??= new Il2CppSystem.Collections.Generic.List<PlayerControl>();
        }

        private static void ClearCaches() {
            drafts.Clear(); drafted.Clear(); drafting = false;
            coolCache.Clear(); dataCache.Clear(); impostorCache.Clear(); TorButtonLoop.Forget();
            ForgetTexts();
        }

        // ================================================================================================
        // Copies and their dispatchers
        // ================================================================================================
        private sealed class Copy {
            public MethodBase Orig;
            public bool Hud;                       // runs in the HUD frame: the per-frame caches apply
            public Delegate Body;                  // the rewritten copy; null = call the original
            // every patch gets (instance, its patch class' __state slots, exception)
            public Func<object, object[], bool>[] Pre = Array.Empty<Func<object, object[], bool>>();
            public Action<object, object[]>[] Post = Array.Empty<Action<object, object[]>>();
            public Func<object, Exception, object[], Exception>[] Fin = Array.Empty<Func<object, Exception, object[], Exception>>();
            public int StateSlots;                 // one per patch class that uses __state (Harmony shares it per class)
            public Action<object> Run;             // Body for one boxed argument (Around makes no closure per call)
            public object[] State;                 // the slots of the call that is running; null while they are in use
            public bool InfoText;                  // updatePlayerInfo: paced by InfoTextDue
            public bool IdleSkip;                  // CustomButton.Update with only patches known to ignore hidden buttons
            public Action<CustomButton> Update;    // CustomButton.Update as the button loop calls it
            public bool Plain => Pre.Length == 0 && Post.Length == 0 && Fin.Length == 0;
        }

        private static readonly List<Copy> copies = new();
        private static readonly Dictionary<(Module, int), int> idOf = new();

        // Harmony's order around the body; `run` calls the copy (or nothing when a prefix said no).
        private static void Around(Copy c, object inst, object arg, Action<object> run) {
            Exception ex = null;
            object[] st = null;
            if (c.StateSlots > 0) {
                st = c.State ?? new object[c.StateSlots];
                c.State = null;                    // a button's click may run the same method again underneath
                Array.Clear(st, 0, st.Length);
            }
            try {
                bool go = true;
                for (int i = 0; i < c.Pre.Length; i++) if (!c.Pre[i](inst, st)) go = false;
                if (go) run(arg);
                for (int i = 0; i < c.Post.Length; i++) c.Post[i](inst, st);
            } catch (Exception e) { ex = e; }
            for (int i = 0; i < c.Fin.Length; i++) ex = c.Fin[i](inst, ex, st);
            if (st != null) c.State = st;
            if (ex != null) ExceptionDispatchInfo.Capture(ex).Throw();
        }

        // static void M()
        public static void D0(int id) {
            var c = copies[id];
            if (c.Body == null) { Invoke(c, null, null); return; }
            if (c.InfoText && !InfoTextDue()) return;
            var body = (Action)c.Body;
            if (c.Plain) body(); else Around(c, null, null, c.Run);
        }

        // static void M(HudManager)
        public static void DHud(HudManager h, int id) {
            var c = copies[id];
            if (c.Body == null) { Invoke(c, null, new object[] { h }); return; }
            var body = (Action<HudManager>)c.Body;
            if (c.Plain) body(h); else Around(c, null, h, c.Run);
        }

        // static void M(PlayerControl)
        public static void DPlayer(PlayerControl p, int id) {
            var c = copies[id];
            if (c.Body == null) { Invoke(c, null, new object[] { p }); return; }
            var body = (Action<PlayerControl>)c.Body;
            if (c.Plain) body(p); else Around(c, null, p, c.Run);
        }

        // static void M(PlayerControl, Color)
        public static void DPlayerColor(PlayerControl p, Color col, int id) {
            var c = copies[id];
            if (c.Body == null) { Invoke(c, null, new object[] { p, col }); return; }
            var body = (Action<PlayerControl, Color>)c.Body;
            if (c.Plain) body(p, col); else Around(c, null, null, _ => body(p, col));
        }

        // CustomButton.Update()
        public static void DButton(CustomButton b, int id) {
            var c = copies[id];
            if (c.Body == null) { b.Update(); return; }
            var body = (Action<CustomButton>)c.Body;
            if (c.Plain) body(b); else Around(c, b, b, c.Run);
        }

        // TOR's own question at the top of CustomButton.Update
        private static readonly Func<bool> hideAll = () => {
            var me = Fast.Me;
            return Fast.Dead(me) || Fast.Dead(Data(me)) || Fast.MeetingUp || Fast.ExileUp;
        };
        private static HudManager hudNow;
        private static int buttonId = -1;
        // CustomButton.HudUpdate
        private static void ButtonLoop() {
            var c = copies[buttonId];
            TorButtonLoop.Run(hudNow, c.Update, hideAll, c.IdleSkip && c.Body != null);
            drafting = draftsOk;
        }

        // A method whose patches cannot be run around a copy: TOR's original through reflection, so Harmony's
        // detour (and every patch on it) applies. Exceptions come out unwrapped, like a direct call.
        private static void Invoke(Copy c, object inst, object[] args) {
            try { c.Orig.Invoke(inst, args); }
            catch (TargetInvocationException e) when (e.InnerException != null) { ExceptionDispatchInfo.Capture(e.InnerException).Throw(); }
        }

        private static MethodInfo DispatcherFor(MethodBase m) {
            var ps = m.GetParameters();
            if (!m.IsStatic) return m.DeclaringType == typeof(CustomButton) && ps.Length == 0 ? AccessTools.Method(typeof(TorFrameDiet), nameof(DButton)) : null;
            if (((MethodInfo)m).ReturnType != typeof(void)) return null;
            if (ps.Length == 0) return AccessTools.Method(typeof(TorFrameDiet), nameof(D0));
            if (ps.Length == 1 && ps[0].ParameterType == typeof(HudManager)) return AccessTools.Method(typeof(TorFrameDiet), nameof(DHud));
            if (ps.Length == 1 && ps[0].ParameterType == typeof(PlayerControl)) return AccessTools.Method(typeof(TorFrameDiet), nameof(DPlayer));
            if (ps.Length == 2 && ps[0].ParameterType == typeof(PlayerControl) && ps[1].ParameterType == typeof(Color))
                return AccessTools.Method(typeof(TorFrameDiet), nameof(DPlayerColor));
            return null;
        }

        private static Type DelegateFor(MethodBase m) {
            var ps = m.GetParameters();
            if (!m.IsStatic) return typeof(Action<CustomButton>);
            if (ps.Length == 0) return typeof(Action);
            if (ps.Length == 1) return ps[0].ParameterType == typeof(HudManager) ? typeof(Action<HudManager>) : typeof(Action<PlayerControl>);
            return typeof(Action<PlayerControl, Color>);
        }

        // ---- the calls replaced inside the copies --------------------------------------------------------
        private static Dictionary<(Module, int), MethodInfo> fastAll, fastHud, fastTexts;

        private static void AddFast(Dictionary<(Module, int), MethodInfo> map, MethodBase target, string ours) {
            if (target == null) { UsefulTORStuffPlugin.Logger?.LogWarning($"[TorFrameDiet] no target for {ours}"); return; }
            map[(target.Module, target.MetadataToken)] = AccessTools.Method(typeof(TorFrameDiet), ours);
        }

        private static void AddFast(Dictionary<(Module, int), MethodInfo> map, MethodBase target, Type owner, string ours, params Type[] args) {
            var m = args.Length > 0 ? AccessTools.Method(owner, ours, args) : AccessTools.Method(owner, ours);
            if (target == null || m == null) { UsefulTORStuffPlugin.Logger?.LogWarning($"[TorFrameDiet] no target for {ours}"); return; }
            map[(target.Module, target.MetadataToken)] = m;
        }

        private static void BuildFast() {
            fastAll = new Dictionary<(Module, int), MethodInfo>();
            var uo = typeof(UnityEngine.Object);
            AddFast(fastAll, uo.GetMethod("op_Implicit", new[] { uo }), nameof(Exists));
            AddFast(fastAll, uo.GetMethod("op_Equality", new[] { uo, uo }), nameof(Eq));
            AddFast(fastAll, uo.GetMethod("op_Inequality", new[] { uo, uo }), nameof(Neq));
            AddFast(fastAll, AccessTools.PropertySetter(typeof(TMPro.TMP_Text), nameof(TMPro.TMP_Text.text)), nameof(SetText));
            AddFast(fastAll, AccessTools.Method(typeof(ActionButton), nameof(ActionButton.OverrideText), new[] { typeof(string) }), nameof(OverrideText));
            AddFast(fastAll, AccessTools.Method(typeof(ActionButton), nameof(ActionButton.SetCoolDown), new[] { typeof(float), typeof(float) }), nameof(SetCoolDown));
            AddFast(fastAll, AccessTools.PropertyGetter(typeof(PlayerControl), nameof(PlayerControl.LocalPlayer)), nameof(LocalPlayer));
            AddFast(fastAll, AccessTools.PropertyGetter(typeof(PlayerControl), nameof(PlayerControl.Data)), nameof(Data));
            AddFast(fastAll, AccessTools.PropertyGetter(typeof(MeetingHud), nameof(MeetingHud.Instance)), nameof(MeetingInstance));
            AddFast(fastAll, AccessTools.PropertyGetter(typeof(ExileController), nameof(ExileController.Instance)), nameof(ExileInstance));
            AddFast(fastAll, AccessTools.PropertyGetter(typeof(RoleBehaviour), nameof(RoleBehaviour.IsImpostor)), nameof(IsImpostor));
            AddFast(fastAll, AccessTools.Method(typeof(UnityEngine.Input), nameof(UnityEngine.Input.GetKeyDown), new[] { typeof(KeyCode) }), nameof(KeyDown));
            AddFast(fastAll, AccessTools.PropertyGetter(typeof(UnityEngine.UI.Graphic), nameof(UnityEngine.UI.Graphic.color)), nameof(GetGraphicColor));
            AddFast(fastAll, AccessTools.PropertySetter(typeof(UnityEngine.UI.Graphic), nameof(UnityEngine.UI.Graphic.color)), nameof(SetGraphicColor));
            AddFast(fastAll, AccessTools.Method(typeof(Material), nameof(Material.SetFloat), new[] { typeof(string), typeof(float) }), nameof(MatFloat));
            AddFast(fastAll, AccessTools.Method(typeof(Material), nameof(Material.SetColor), new[] { typeof(string), typeof(Color) }), nameof(MatColor));
            AddFast(fastAll, AccessTools.Method(typeof(TheOtherRoles.Helpers), nameof(TheOtherRoles.Helpers.MushroomSabotageActive)), nameof(MushroomActive));
            AddFast(fastAll, AccessTools.PropertyGetter(typeof(GameOptionsManager), nameof(GameOptionsManager.Instance)), nameof(OptionsManager));
            AddFast(fastAll, AccessTools.PropertyGetter(typeof(AmongUs.GameOptions.IGameOptions), nameof(AmongUs.GameOptions.IGameOptions.GameMode)), nameof(GameMode));
            var f = typeof(Fast);
            AddFast(fastAll, AccessTools.Method(typeof(GameObject), nameof(GameObject.SetActive)), f, nameof(Fast.SetActive));
            AddFast(fastAll, AccessTools.PropertySetter(typeof(Renderer), nameof(Renderer.enabled)), f, nameof(Fast.SetEnabled), typeof(Renderer), typeof(bool));
            AddFast(fastAll, AccessTools.PropertySetter(typeof(Behaviour), nameof(Behaviour.enabled)), f, nameof(Fast.SetEnabled), typeof(Behaviour), typeof(bool));
            AddFast(fastAll, AccessTools.PropertySetter(typeof(SpriteRenderer), nameof(SpriteRenderer.sprite)), f, nameof(Fast.SetSprite));
            AddFast(fastAll, AccessTools.PropertyGetter(typeof(SpriteRenderer), nameof(SpriteRenderer.color)), f, nameof(Fast.GetColor));
            AddFast(fastAll, AccessTools.PropertySetter(typeof(SpriteRenderer), nameof(SpriteRenderer.color)), f, nameof(Fast.SetColor), typeof(SpriteRenderer), typeof(Color));
            AddFast(fastAll, AccessTools.Method(typeof(Material), nameof(Material.SetFloat), new[] { typeof(int), typeof(float) }), f, nameof(Fast.SetFloat));
            AddFast(fastAll, AccessTools.Method(typeof(Material), nameof(Material.SetColor), new[] { typeof(int), typeof(Color) }), f, nameof(Fast.SetColor), typeof(Material), typeof(int), typeof(Color));
            // only in the per-tick copies, not in the buttons' lambdas (those may act on the answer)
            fastTexts = new Dictionary<(Module, int), MethodInfo>();
            AddFast(fastTexts, AccessTools.Method(typeof(TheOtherRoles.RoleInfo), nameof(TheOtherRoles.RoleInfo.getRoleInfoForPlayer)), nameof(RoleInfos));
            AddFast(fastTexts, AccessTools.Method(typeof(TheOtherRoles.Helpers), nameof(TheOtherRoles.Helpers.refreshRoleDescription)), nameof(RefreshRoleDescription));
            fastHud = new Dictionary<(Module, int), MethodInfo>(fastAll);
            AddFast(fastHud, AccessTools.PropertyGetter(typeof(UnityEngine.Time), nameof(UnityEngine.Time.deltaTime)), nameof(DeltaTime));
            AddFast(fastHud, AccessTools.PropertyGetter(typeof(Behaviour), nameof(Behaviour.isActiveAndEnabled)), nameof(IsActiveAndEnabled));
            AddFast(fastHud, AccessTools.PropertyGetter(typeof(Transform), nameof(Transform.localPosition)), nameof(GetLocalPosition));
            AddFast(fastHud, AccessTools.PropertyGetter(typeof(TMPro.TMP_Text), nameof(TMPro.TMP_Text.text)), nameof(GetText));
            AddFast(fastHud, AccessTools.PropertySetter(typeof(Transform), nameof(Transform.localPosition)), nameof(SetLocalPosition));
        }

        // `foreach (PlayerControl p in AllPlayerControls)`: the enumerator is a class to .NET (interop wraps the il2cpp
        // struct), so the local, GetEnumerator, MoveNext and Current can be handed to Players one for one. All or nothing:
        // when a body does anything else with such an enumerator, its loops stay as they are.
        private static int SwapPlayerLoops(Mono.Cecil.Cil.MethodBody body, Mono.Cecil.ModuleDefinition module) {
            var enumType = typeof(Il2CppSystem.Collections.Generic.List<PlayerControl>.Enumerator);
            var swaps = new List<(Mono.Cecil.Cil.Instruction ins, string ours)>();
            foreach (var ins in body.Instructions) {
                if (ins.Operand is not Mono.Cecil.MethodReference mr) continue;
                MethodBase t;
                try { t = mr.ResolveReflection(); } catch { continue; }
                if (t == null) continue;
                if (t.DeclaringType == typeof(Il2CppSystem.Collections.Generic.List<PlayerControl>) && t.Name == "GetEnumerator") swaps.Add((ins, nameof(PlayersOf)));
                else if (t.DeclaringType == enumType) {
                    if (t.Name == "MoveNext") swaps.Add((ins, nameof(PlayersNext)));
                    else if (t.Name == "get_Current") swaps.Add((ins, nameof(PlayersCurrent)));
                    else return 0;
                }
            }
            if (swaps.Count == 0) return 0;
            var locals = new List<Mono.Cecil.Cil.VariableDefinition>();
            foreach (var v in body.Variables) {
                Type vt = null;
                try { vt = v.VariableType.ResolveReflection(); } catch { }
                if (vt == enumType) locals.Add(v);
            }
            if (locals.Count == 0) return 0;
            foreach (var v in locals) v.VariableType = module.ImportReference(typeof(Players));
            foreach (var (ins, ours) in swaps) {
                ins.OpCode = OpCodes.Call;
                ins.Operand = module.ImportReference(AccessTools.Method(typeof(TorFrameDiet), ours));
            }
            return swaps.Count;
        }

        private static Action<object> RunFor(Copy c) {
            switch (c.Body) {
                case Action a: return _ => a();
                case Action<HudManager> h: return x => h((HudManager)x);
                case Action<PlayerControl> p: return x => p((PlayerControl)x);
                case Action<CustomButton> b: return x => b((CustomButton)x);
                default: return null;
            }
        }

        // The mods whose patches on CustomButton.Update were checked: none of them does anything for a hidden button.
        private static bool KnownIdle(MethodBase m) {
            var info = Harmony.GetPatchInfo(m);
            return info == null || info.Prefixes.Concat(info.Postfixes).Concat(info.Finalizers)
                .All(p => p.PatchMethod.DeclaringType?.Assembly.GetName().Name is "UsefulTORStuff" or "UnknownsCollection");
        }

        private static bool OnlyOurs(MethodBase m) {
            var info = Harmony.GetPatchInfo(m);
            return info == null || info.Prefixes.Concat(info.Postfixes).Concat(info.Finalizers).All(p => p.PatchMethod.DeclaringType?.Assembly == typeof(TorFrameDiet).Assembly);
        }

        private static Delegate BuildCopy(Copy c, List<string> notes) {
            var m = c.Orig;
            using var dmd = new DynamicMethodDefinition(m);
            var body = dmd.Definition.Body;
            var il = body.GetILProcessor();
            var module = dmd.Definition.Module;
            var fast = c.Hud ? fastHud : fastAll;
            int calls = 0, fasts = SwapPlayerLoops(body, module);
            // TOR's FixedUpdate postfix walks AllPlayerControls with an empty loop body (a commented-out colorblind
            // line) for every player each physics tick: n^2 enumerator steps through the il2cpp bridge (PERF_TOR.md
            // no. 2). It is the only AllPlayerControls read in that method; the copy reads an empty list there. When a
            // TOR version uses the list more than once in it, nothing is replaced.
            var allPcs = AccessTools.PropertyGetter(typeof(PlayerControl), nameof(PlayerControl.AllPlayerControls));
            bool isFixedRoot = m.DeclaringType?.FullName == "TheOtherRoles.Patches.PlayerControlFixedUpdatePatch" && m.Name == "Postfix"
                               && allPcs != null && body.Instructions.Count(i => (i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt)
                                   && i.Operand is Mono.Cecil.MethodReference r && r.Name == allPcs.Name && r.DeclaringType.Name == nameof(PlayerControl)) == 1;
            foreach (var ins in body.Instructions.ToList()) {
                if (ins.OpCode != OpCodes.Call && ins.OpCode != OpCodes.Callvirt) continue;
                if (ins.Operand is not Mono.Cecil.MethodReference mr) continue;
                MethodBase target;
                try { target = mr.ResolveReflection(); } catch { continue; }
                if (target == null) continue;
                var key = (target.Module, target.MetadataToken);
                if (idOf.TryGetValue(key, out int id)) {
                    // the call becomes "ldc.i4 id; call dispatcher": the arguments are already on the stack.
                    // Rewriting in place keeps branches that target this instruction pointing at its start.
                    var call = il.Create(OpCodes.Call, module.ImportReference(DispatcherFor(target)));
                    ins.OpCode = OpCodes.Ldc_I4;
                    ins.Operand = id;
                    il.InsertAfter(ins, call);
                    calls++;
                } else if (fast.TryGetValue(key, out var rep) || fastTexts.TryGetValue(key, out rep)) {
                    ins.OpCode = OpCodes.Call;
                    ins.Operand = module.ImportReference(rep);
                    fasts++;
                } else if (isFixedRoot && target.MetadataToken == allPcs.MetadataToken && target.Module == allPcs.Module) {
                    ins.OpCode = OpCodes.Call;
                    ins.Operand = module.ImportReference(AccessTools.Method(typeof(TorFrameDiet), nameof(NoPlayers)));
                    fasts++;
                }
            }
            var gen = dmd.Generate();
            if (calls + fasts > 0) notes.Add($"{m.DeclaringType?.Name}.{m.Name}: {calls}/{fasts}");
            return gen.CreateDelegate(DelegateFor(m));
        }

        // ---- patches of other mods on the copied methods -------------------------------------------------
        // Parameters a patch may have here: __instance, __state (out/ref in a prefix, by value or ref after it),
        // __exception in a finalizer. Anything else (__result, __args, original arguments) keeps the original.
        private static bool Runnable(MethodInfo patch, bool finalizer) {
            foreach (var p in patch.GetParameters()) {
                if (p.Name == "__instance" && !p.ParameterType.IsByRef) continue;
                if (p.Name == "__state") continue;
                if (finalizer && p.Name == "__exception" && !p.ParameterType.IsByRef) continue;
                return false;
            }
            var r = patch.ReturnType;
            return finalizer ? r == typeof(void) || r == typeof(Exception) : r == typeof(void) || r == typeof(bool);
        }

        // Builds the call of one patch. __state lives in st[slot] (boxed); a by-ref __state works on a local that is
        // read from the slot before (default when empty, like Harmony's fresh local) and written back after the call.
        private static Expression CallPatch(MethodInfo patch, ParameterExpression inst, ParameterExpression ex,
                                            ParameterExpression st, int slot, Func<Expression, Expression> finish) {
            var args = new List<Expression>();
            var vars = new List<ParameterExpression>();
            var before = new List<Expression>();
            var after = new List<Expression>();
            foreach (var p in patch.GetParameters()) {
                if (p.Name == "__instance") { args.Add(Expression.Convert(inst, p.ParameterType)); continue; }
                if (p.Name == "__exception") { args.Add(Expression.Convert(ex, p.ParameterType)); continue; }
                // __state
                var t = p.ParameterType.IsByRef ? p.ParameterType.GetElementType() : p.ParameterType;
                var cell = Expression.ArrayAccess(st, Expression.Constant(slot));
                Expression read = Expression.Condition(Expression.Equal(cell, Expression.Constant(null)),
                    Expression.Default(t), Expression.Convert(cell, t));
                if (p.ParameterType.IsByRef) {
                    var v = Expression.Variable(t, "state");
                    vars.Add(v);
                    before.Add(Expression.Assign(v, read));
                    after.Add(Expression.Assign(cell, Expression.Convert(v, typeof(object))));
                    args.Add(v);
                } else {
                    args.Add(read);
                }
            }
            Expression call = Expression.Call(patch, args);
            var tmp = patch.ReturnType == typeof(void) ? null : Expression.Variable(patch.ReturnType, "ret");
            var body = new List<Expression>(before);
            if (tmp != null) { vars.Add(tmp); body.Add(Expression.Assign(tmp, call)); } else body.Add(call);
            body.AddRange(after);
            body.Add(finish(tmp));
            return Expression.Block(vars, body);
        }

        private static bool AttachPatches(Copy c, List<string> notes) {
            var info = Harmony.GetPatchInfo(c.Orig);
            if (info == null) return true;
            string name = $"{c.Orig.DeclaringType?.Name}.{c.Orig.Name}";
            if (info.Transpilers.Count > 0 || info.ILManipulators.Count > 0) { notes.Add($"{name}: transpiler, original kept"); return false; }
            var pre = info.Prefixes.OrderByDescending(p => p.priority).ThenBy(p => p.index).ToList();
            var post = info.Postfixes.OrderByDescending(p => p.priority).ThenBy(p => p.index).ToList();
            var fin = info.Finalizers.OrderByDescending(p => p.priority).ThenBy(p => p.index).ToList();
            foreach (var p in pre.Concat(post))
                if (!Runnable(p.PatchMethod, false)) { notes.Add($"{name}: patch {p.PatchMethod.DeclaringType?.Name}.{p.PatchMethod.Name}, original kept"); return false; }
            foreach (var p in fin)
                if (!Runnable(p.PatchMethod, true)) { notes.Add($"{name}: finalizer {p.PatchMethod.DeclaringType?.Name}.{p.PatchMethod.Name}, original kept"); return false; }

            // one __state slot per patch class (Harmony shares __state between the patches of one class)
            var slots = new Dictionary<Type, int>();
            int SlotOf(MethodInfo m) {
                if (!m.GetParameters().Any(p => p.Name == "__state")) return -1;
                var t = m.DeclaringType ?? typeof(object);
                if (!slots.TryGetValue(t, out int s)) slots[t] = s = slots.Count;
                return s;
            }
            var inst = Expression.Parameter(typeof(object), "inst");
            var exn = Expression.Parameter(typeof(Exception), "ex");
            var st = Expression.Parameter(typeof(object[]), "st");
            c.Pre = pre.Select(p => Expression.Lambda<Func<object, object[], bool>>(
                CallPatch(p.PatchMethod, inst, exn, st, SlotOf(p.PatchMethod), r => r == null ? Expression.Constant(true) : r), inst, st).Compile()).ToArray();
            c.Post = post.Select(p => Expression.Lambda<Action<object, object[]>>(
                CallPatch(p.PatchMethod, inst, exn, st, SlotOf(p.PatchMethod), _ => Expression.Empty()), inst, st).Compile()).ToArray();
            c.Fin = fin.Select(p => Expression.Lambda<Func<object, Exception, object[], Exception>>(
                CallPatch(p.PatchMethod, inst, exn, st, SlotOf(p.PatchMethod), r => r == null ? exn : r), inst, exn, st).Compile()).ToArray();
            c.StateSlots = slots.Count;
            if (!c.Plain) notes.Add($"{name}: {c.Pre.Length}+{c.Post.Length}+{c.Fin.Length} patches run around the copy");
            return true;
        }

        // ================================================================================================
        // The two swaps
        // ================================================================================================
        private sealed class Swap {
            public string Label, TorClass;
            public MethodInfo Target, TorPatch, Ours;
            public int Priority;
            public bool Active, Off;
            public int RootId = -1, Failures;
        }

        private static readonly List<Swap> swaps = new();

        private static IEnumerable<MethodBase> StaticHelpers(Type t) =>
            t == null ? Enumerable.Empty<MethodBase>()
                : t.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                    .Where(m => !m.IsGenericMethod && m.GetMethodBody() != null && DispatcherFor(m) != null);

        private static List<(MethodBase m, bool hud)> Targets() {
            var list = new List<(MethodBase, bool)>();
            foreach (var m in StaticHelpers(TorType.Get("TheOtherRoles.Patches.HudManagerUpdatePatch"))) list.Add((m, true));
            list.Add((AccessTools.Method(typeof(CustomButton), nameof(CustomButton.HudUpdate)), true));
            list.Add((AccessTools.Method(typeof(CustomButton), nameof(CustomButton.Update)), true));
            foreach (var m in StaticHelpers(TorType.Get("TheOtherRoles.Patches.PlayerControlFixedUpdatePatch"))) list.Add((m, false));
            return list.Where(x => x.Item1 != null).ToList();
        }

        private static string Signature(IEnumerable<MethodBase> methods) =>
            string.Join("|", methods.Select(m => {
                var i = Harmony.GetPatchInfo(m);
                return i == null ? m.Name + ":-" : $"{m.Name}:{string.Join(",", i.Prefixes.Concat(i.Postfixes).Concat(i.Finalizers).Concat(i.Transpilers).Select(p => p.owner + "." + p.PatchMethod.Name))}";
            }));

        private static void BuildAll() {
            if (fastAll == null) BuildFast();
            var targets = Targets();
            copies.Clear();
            idOf.Clear();
            TorButtonLoop.Forget();
            foreach (var (m, hud) in targets) {
                idOf[(m.Module, m.MetadataToken)] = copies.Count;
                copies.Add(new Copy { Orig = m, Hud = hud });
            }
            var notes = new List<string>();
            foreach (var c in copies) {
                if (c.Orig.Name == "playerSizeUpdate" && OnlyOurs(c.Orig)) {
                    c.Body = new Action<PlayerControl>(MultiModifiers.Size);      // TOR's body and our patch on it in one
                    notes.Add("playerSizeUpdate: own body");
                    continue;
                }
                if (!AttachPatches(c, notes)) continue;   // Body stays null: the dispatcher calls TOR's original
                try {
                    bool button = c.Orig.DeclaringType == typeof(CustomButton);
                    c.Body = button && c.Orig.Name == nameof(CustomButton.HudUpdate) ? new Action(ButtonLoop) : BuildCopy(c, notes);
                    c.Run = RunFor(c);
                    c.IdleSkip = button && c.Orig.Name == nameof(CustomButton.Update) && KnownIdle(c.Orig);
                    c.InfoText = c.Orig.Name == "updatePlayerInfo";
                }
                catch (Exception e) { notes.Add($"{c.Orig.Name}: copy failed ({e.GetType().Name}: {e.Message}), original kept"); c.Body = null; }
            }
            buttonId = copies.FindIndex(c => c.Orig.DeclaringType == typeof(CustomButton) && c.Orig.Name == nameof(CustomButton.Update));
            // every method after the button loop runs from its copy, and only our own patches (which know the drafts) around it
            draftsOk = copies.Where(c => c.Hud && c.Orig.DeclaringType != typeof(CustomButton)).All(c => c.Body != null && OnlyOurs(c.Orig));
            int bid = buttonId;
            copies[bid].Update = b => DButton(b, bid);
            foreach (var s in swaps) {
                s.RootId = copies.FindIndex(c => c.Orig.DeclaringType?.FullName == s.TorClass && c.Orig.Name == "Postfix");
                if (s.RootId < 0 || copies[s.RootId].Body == null) s.RootId = -1;
            }
            patchSignature = Signature(targets.Select(t => t.m));
            UsefulTORStuffPlugin.Logger?.LogInfo($"[TorFrameDiet] {copies.Count(c => c.Body != null)}/{copies.Count} TOR methods run from copies (calls to copies/cheap calls): "
                                                 + string.Join("; ", notes) + (draftsOk ? "" : "; name tags without drafts"));
        }

        private static void Install() {
            installed = true;
            if (Enabled != null && !Enabled.Value) return;
            harmony ??= new Harmony("com.usefultorstuff.torframediet");
            swaps.Clear();
            swaps.Add(new Swap {
                Label = "HUD", TorClass = "TheOtherRoles.Patches.HudManagerUpdatePatch",
                Target = AccessTools.Method(typeof(HudManager), nameof(HudManager.Update)),
                Ours = AccessTools.Method(typeof(TorFrameDiet), nameof(HudPostfix)),
            });
            swaps.Add(new Swap {
                Label = "FixedUpdate", TorClass = "TheOtherRoles.Patches.PlayerControlFixedUpdatePatch",
                Target = AccessTools.Method(typeof(PlayerControl), nameof(PlayerControl.FixedUpdate)),
                Ours = AccessTools.Method(typeof(TorFrameDiet), nameof(FixedPostfix)),
            });
            try {
                BuildAll();
            } catch (Exception e) {
                UsefulTORStuffPlugin.Logger?.LogError($"[TorFrameDiet] building the copies failed, TOR's originals stay: {e}");
                return;
            }
            foreach (var s in swaps) {
                try {
                    var info = Harmony.GetPatchInfo(s.Target);
                    var tor = info?.Postfixes.FirstOrDefault(p => p.PatchMethod.DeclaringType?.FullName == s.TorClass && p.PatchMethod.Name == "Postfix");
                    if (tor == null) { UsefulTORStuffPlugin.Logger?.LogWarning($"[TorFrameDiet] {s.Label}: TOR's postfix not found, left alone."); continue; }
                    if (s.RootId < 0) { UsefulTORStuffPlugin.Logger?.LogWarning($"[TorFrameDiet] {s.Label}: TOR's postfix could not be copied, left alone."); continue; }
                    s.TorPatch = tor.PatchMethod;
                    s.Priority = tor.priority;
                    int earlierSame = info.Postfixes.Count(p => p.priority == tor.priority && p.index < tor.index && p.PatchMethod != tor.PatchMethod);
                    new Harmony(tor.owner).Unpatch(s.Target, s.TorPatch);
                    harmony.Patch(s.Target, postfix: new HarmonyMethod(s.Ours) { priority = s.Priority + 1 });
                    s.Active = true;
                    UsefulTORStuffPlugin.Logger?.LogInfo($"[TorFrameDiet] {s.Label}: TOR's postfix runs from the copy now (priority {s.Priority + 1}"
                                                         + (earlierSame > 0 ? $"; {earlierSame} postfix(es) of TOR's priority registered before it now run after it" : "") + ").");
                } catch (Exception e) {
                    UsefulTORStuffPlugin.Logger?.LogError($"[TorFrameDiet] {s.Label}: swap failed: {e.Message}");
                    Restore(s);
                }
            }
        }

        private static void Restore(Swap s) {
            s.Off = true;
            try {
                if (s.Target == null || s.TorPatch == null) return;
                harmony?.Unpatch(s.Target, s.Ours);
                var info = Harmony.GetPatchInfo(s.Target);
                if (info == null || !info.Postfixes.Any(p => p.PatchMethod == s.TorPatch))
                    new Harmony("com.usefultorstuff.torframediet.restore").Patch(s.Target, postfix: new HarmonyMethod(s.TorPatch) { priority = s.Priority });
                UsefulTORStuffPlugin.Logger?.LogWarning($"[TorFrameDiet] {s.Label}: TOR's own postfix is back.");
            } catch (Exception e) {
                UsefulTORStuffPlugin.Logger?.LogError($"[TorFrameDiet] {s.Label}: restore failed: {e}");
            }
        }

        // TOR's original would have thrown the same way into Harmony; after a run of failures in a row the
        // original comes back, so a copy problem never costs more than a moment.
        private static void Failed(Swap s, Exception e) {
            if (++s.Failures <= 3) UsefulTORStuffPlugin.Logger?.LogWarning($"[TorFrameDiet] {s.Label} copy threw: {e.GetType().Name}: {e.Message}");
            if (s.Failures >= 30) Restore(s);
        }

        public static void HudPostfix(HudManager __instance) {
            if (swaps.Count < 1) return;
            var s = swaps[0];
            if (s.Off || s.RootId < 0) return;
            deltaTime = Time.deltaTime;     // one read per frame for every button
            hudNow = __instance;
            DietNewButtons();
            try { DHud(__instance, s.RootId); s.Failures = 0; }
            catch (Exception e) { Failed(s, e); }
            finally { WriteDrafts(); }
        }

        public static void FixedPostfix(PlayerControl __instance) {
            if (swaps.Count < 2) return;
            var s = swaps[1];
            if (s.Off || s.RootId < 0) return;
            try { DPlayer(__instance, s.RootId); s.Failures = 0; }
            catch (Exception e) { Failed(s, e); }
        }

        // ================================================================================================
        // Button delegates (18.11.2026)
        // ================================================================================================
        // CustomButton.Update calls HasButton() and CouldUse() of every one of the ~110 buttons each frame. Those
        // lambdas (TOR's, Unknown's Collection's, ours) test roles with Unity's ==/!= and implicit bool, each a boxed
        // bool on the il2cpp heap: DuoTest profile 18.11., CustomButton.Update ~62 MB of the run's ~570 MB. New
        // buttons get their two delegates swapped for copies of the same lambdas (DynamicMethods, never re-tiered)
        // with only those operators replaced by the cheap test. A lambda that another mod patched with Harmony, that
        // cannot be copied or that has nothing to replace keeps its original. Wrapping lambdas (a CouldUse that calls
        // the button's former CouldUse) get the delegates in their closure fields swapped too, two levels deep.
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<CustomButton, object> dieted = new();
        private static readonly Dictionary<MethodInfo, MethodInfo> lambdaCopies = new();   // null = keep the original
        private static readonly object dietMark = new();
        private static int dietCount = -1;
        private static CustomButton dietLast;
        private static int dietSwapped, dietWarned;

        private static void DietNewButtons() {
            var list = CustomButton.buttons;
            if (list == null || fastAll == null) return;
            int n = list.Count;
            var last = n > 0 ? list[n - 1] : null;
            if (n == dietCount && ReferenceEquals(last, dietLast)) return;
            dietCount = n;
            dietLast = last;
            int before = dietSwapped;
            for (int i = 0; i < n; i++) {
                var b = list[i];
                if (b == null || dieted.TryGetValue(b, out _)) continue;
                dieted.Add(b, dietMark);
                try {
                    b.HasButton = DietFunc(b.HasButton, 0);
                    b.CouldUse = DietFunc(b.CouldUse, 0);
                } catch (Exception e) {
                    if (dietWarned++ < 3) UsefulTORStuffPlugin.Logger?.LogWarning($"[TorFrameDiet] button delegates kept: {e.Message}");
                }
            }
            if (dietSwapped != before)
                UsefulTORStuffPlugin.Logger?.LogInfo($"[TorFrameDiet] button delegates on copies: {dietSwapped} so far ({lambdaCopies.Count(kv => kv.Value != null)} lambdas copied).");
        }

        private static Func<bool> DietFunc(Func<bool> f, int depth) {
            if (f == null || f.GetInvocationList().Length != 1) return f;
            var m = f.Method;
            if (m == null || m.DeclaringType == null) return f;   // already a copy (DynamicMethods have no declaring type)
            var target = f.Target;
            if (depth < 2 && target != null && target.GetType().IsClass) {
                foreach (var fi in target.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)) {
                    if (fi.FieldType != typeof(Func<bool>) || fi.IsInitOnly) continue;
                    var inner = fi.GetValue(target) as Func<bool>;
                    if (inner == null || ReferenceEquals(inner, f)) continue;
                    var swapped = DietFunc(inner, depth + 1);
                    if (!ReferenceEquals(swapped, inner)) fi.SetValue(target, swapped);
                }
            }
            var copy = LambdaCopy(m);
            if (copy == null) return f;
            dietSwapped++;
            var made = (Func<bool>)(m.IsStatic ? copy.CreateDelegate(typeof(Func<bool>)) : copy.CreateDelegate(typeof(Func<bool>), target));
            TorButtonLoop.Copied(m, made);
            return made;
        }

        private static MethodInfo LambdaCopy(MethodInfo m) {
            if (lambdaCopies.TryGetValue(m, out var c)) return c;
            c = null;
            try {
                string asm = m.DeclaringType.Assembly.GetName().Name;
                if ((asm == "TheOtherRoles" || asm == "UsefulTORStuff" || asm.StartsWith("Unknowns", StringComparison.Ordinal))
                    && !m.IsGenericMethod && !m.DeclaringType.ContainsGenericParameters
                    && m.GetMethodBody() != null && Harmony.GetPatchInfo(m) == null) {
                    using var dmd = new DynamicMethodDefinition(m);
                    var body = dmd.Definition.Body;
                    var module = dmd.Definition.Module;
                    int fasts = 0;
                    TorButtonLoop.Learn(m, body);
                    foreach (var ins in body.Instructions) {
                        if (ins.OpCode != OpCodes.Call && ins.OpCode != OpCodes.Callvirt) continue;
                        if (ins.Operand is not Mono.Cecil.MethodReference mr) continue;
                        MethodBase t;
                        try { t = mr.ResolveReflection(); } catch { continue; }
                        if (t == null || !fastAll.TryGetValue((t.Module, t.MetadataToken), out var rep)) continue;
                        ins.OpCode = OpCodes.Call;
                        ins.Operand = module.ImportReference(rep);
                        fasts++;
                    }
                    if (fasts > 0) c = dmd.Generate();
                }
            } catch (Exception e) {
                if (dietWarned++ < 3) UsefulTORStuffPlugin.Logger?.LogWarning($"[TorFrameDiet] lambda {m.DeclaringType?.Name}.{m.Name} kept: {e.GetType().Name}: {e.Message}");
                c = null;
            }
            lambdaCopies[m] = c;
            return c;
        }

        // ================================================================================================
        // Bodies of TOR helpers that other code calls directly (22.12.2026)
        // ================================================================================================
        private static T CopyBody<T>(MethodInfo m) where T : Delegate {
            if (Enabled != null && !Enabled.Value) return null;
            try {
                if (fastAll == null) BuildFast();
                using var dmd = new DynamicMethodDefinition(m);
                var module = dmd.Definition.Module;
                foreach (var ins in dmd.Definition.Body.Instructions) {
                    if (ins.OpCode != OpCodes.Call && ins.OpCode != OpCodes.Callvirt) continue;
                    if (ins.Operand is not Mono.Cecil.MethodReference mr) continue;
                    MethodBase t;
                    try { t = mr.ResolveReflection(); } catch { continue; }
                    if (t == null || !fastAll.TryGetValue((t.Module, t.MetadataToken), out var rep)) continue;
                    ins.OpCode = OpCodes.Call;
                    ins.Operand = module.ImportReference(rep);
                }
                return (T)dmd.Generate().CreateDelegate(typeof(T));
            } catch (Exception e) {
                UsefulTORStuffPlugin.Logger?.LogWarning($"[TorFrameDiet] {m?.Name} not copied, TOR's runs: {e.GetType().Name}: {e.Message}");
                return null;
            }
        }

        // hidePlayerName / Chameleon.visibility: nobody patches them, asked for every player every frame (name tags)
        private static Func<PlayerControl, PlayerControl, bool> hideName;
        private static Func<byte, float> visibility;
        internal static bool HidePlayerName(PlayerControl source, PlayerControl target) =>
            (hideName ??= CopyBody<Func<PlayerControl, PlayerControl, bool>>(AccessTools.Method(typeof(TheOtherRoles.Helpers), nameof(TheOtherRoles.Helpers.hidePlayerName)))
                          ?? TheOtherRoles.Helpers.hidePlayerName)(source, target);
        internal static float Visibility(byte playerId) =>
            (visibility ??= CopyBody<Func<byte, float>>(AccessTools.Method(typeof(TheOtherRoles.Chameleon), nameof(TheOtherRoles.Chameleon.visibility)))
                            ?? TheOtherRoles.Chameleon.visibility)(playerId);

        // getRoleInfoForPlayer compares the player with some 60 role statics through Unity's ==. The body runs from a
        // copy with the cheap test; every postfix of the role mods still runs on its result.
        [HarmonyPatch(typeof(TheOtherRoles.RoleInfo), nameof(TheOtherRoles.RoleInfo.getRoleInfoForPlayer))]
        private static class RoleInfoBody {
            private static Func<PlayerControl, bool, List<TheOtherRoles.RoleInfo>> body;
            private static bool tried;

            [HarmonyPriority(Priority.Last)]
            public static bool Prefix(PlayerControl p, bool showModifier, ref List<TheOtherRoles.RoleInfo> __result) {
                if (!tried) {
                    if (!installed) return true;      // not before the first lobby: every mod has loaded by then
                    tried = true;
                    body = CopyBody<Func<PlayerControl, bool, List<TheOtherRoles.RoleInfo>>>(
                        AccessTools.Method(typeof(TheOtherRoles.RoleInfo), nameof(TheOtherRoles.RoleInfo.getRoleInfoForPlayer)));
                }
                if (body == null) return true;
                __result = body(p, showModifier);
                return false;
            }
        }

        [HarmonyPatch(typeof(TheOtherRoles.RPCProcedure), nameof(TheOtherRoles.RPCProcedure.resetVariables))]
        private static class RoundResetPatch {
            public static void Postfix() => ForgetTexts();
        }

        [HarmonyPatch(typeof(AmongUsClient), nameof(AmongUsClient.OnGameJoined))]
        private static class JoinPatch {
            public static void Postfix() {
                try {
                    ClearCaches();
                    if (!installed) { Install(); return; }
                    if (!swaps.Any(s => s.Active && !s.Off)) return;
                    // another mod patched one of the copied methods since: build the copies again
                    var sig = Signature(copies.Select(c => c.Orig));
                    if (sig == patchSignature) return;
                    BuildAll();
                    foreach (var s in swaps.Where(s => s.Active && !s.Off && s.RootId < 0)) Restore(s);
                } catch (Exception e) {
                    UsefulTORStuffPlugin.Logger?.LogError($"[TorFrameDiet] lobby check failed: {e.Message}");
                }
            }
        }
    }
}
