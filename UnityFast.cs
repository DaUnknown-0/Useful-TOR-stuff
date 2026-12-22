// Useful TOR Stuff - Copyright (C) 2026 DaUnknown-0
// Licensed under GPL-3.0-or-later. See LICENSE for details.

/*
 * UnityFast - the handful of engine reads our per-frame code lives on, without the interop toll (2026-12-22).
 *
 * Every METHOD call through Il2CppInterop goes over il2cpp_runtime_invoke, and a value type it returns (Time.time,
 * GameObject.activeSelf, Unity's own ==) comes back as a new boxed object on the il2cpp heap, which never shrinks.
 * The engine functions behind those properties are plain C functions; calling them by address costs a few
 * nanoseconds and allocates nothing. Fields (IsDead, PlayerId, ...) were never the problem: interop reads them straight.
 *
 *  - FastTime / FastInput stand in for UnityEngine.Time / UnityEngine.Input in this whole assembly through the two
 *    `global using` aliases below: every `Time.time` and `Input.GetKeyDown(...)` in any file compiles to these. The
 *    values are the engine's own. A member that is missing here is a compile error, not a silent difference.
 *  - Fast: alive/identity tests and the common getters/setters for hot paths.
 *  - Now: the state nearly every HudManager.Update postfix asks for (round, meeting, exile, local player), read at
 *    most once per frame and shared.
 *
 * An engine function that cannot be resolved falls back to the interop call. The native side throws C++ exceptions
 * for a destroyed object, which must never cross into .NET: everything that takes an object checks the native
 * pointer first and leaves a dead one to the interop call (which throws the usual managed exception).
 */

global using Time = UsefulTORStuff.FastTime;
global using Input = UsefulTORStuff.FastInput;

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using InnerNet;
using UnityEngine;
using UTime = UnityEngine.Time;
using UInput = UnityEngine.Input;

namespace UsefulTORStuff {

    public static unsafe class FastTime {
        private static readonly delegate* unmanaged[Cdecl]<float> fTime = (delegate* unmanaged[Cdecl]<float>)Fast.Icall("UnityEngine.Time::get_time");
        private static readonly delegate* unmanaged[Cdecl]<float> fUnscaled = (delegate* unmanaged[Cdecl]<float>)Fast.Icall("UnityEngine.Time::get_unscaledTime");
        private static readonly delegate* unmanaged[Cdecl]<float> fReal = (delegate* unmanaged[Cdecl]<float>)Fast.Icall("UnityEngine.Time::get_realtimeSinceStartup");
        private static readonly delegate* unmanaged[Cdecl]<float> fDelta = (delegate* unmanaged[Cdecl]<float>)Fast.Icall("UnityEngine.Time::get_deltaTime");
        private static readonly delegate* unmanaged[Cdecl]<float> fUnscaledDelta = (delegate* unmanaged[Cdecl]<float>)Fast.Icall("UnityEngine.Time::get_unscaledDeltaTime");
        private static readonly delegate* unmanaged[Cdecl]<float> fFixedDelta = (delegate* unmanaged[Cdecl]<float>)Fast.Icall("UnityEngine.Time::get_fixedDeltaTime");
        private static readonly delegate* unmanaged[Cdecl]<int> fFrame = (delegate* unmanaged[Cdecl]<int>)Fast.Icall("UnityEngine.Time::get_frameCount");

        public static float time => fTime != null ? fTime() : UTime.time;
        public static float unscaledTime => fUnscaled != null ? fUnscaled() : UTime.unscaledTime;
        public static float realtimeSinceStartup => fReal != null ? fReal() : UTime.realtimeSinceStartup;
        public static float deltaTime => fDelta != null ? fDelta() : UTime.deltaTime;
        public static float unscaledDeltaTime => fUnscaledDelta != null ? fUnscaledDelta() : UTime.unscaledDeltaTime;
        public static float fixedDeltaTime => fFixedDelta != null ? fFixedDelta() : UTime.fixedDeltaTime;
        public static int frameCount => fFrame != null ? fFrame() : UTime.frameCount;
    }

    // FeedbackInputLock hooks these same engine functions at their address, so its lock covers these calls too.
    public static unsafe class FastInput {
        private static readonly delegate* unmanaged[Cdecl]<int, byte> fKey = (delegate* unmanaged[Cdecl]<int, byte>)Fast.Icall("UnityEngine.Input::GetKeyInt");
        private static readonly delegate* unmanaged[Cdecl]<int, byte> fKeyDown = (delegate* unmanaged[Cdecl]<int, byte>)Fast.Icall("UnityEngine.Input::GetKeyDownInt");
        private static readonly delegate* unmanaged[Cdecl]<int, byte> fKeyUp = (delegate* unmanaged[Cdecl]<int, byte>)Fast.Icall("UnityEngine.Input::GetKeyUpInt");
        private static readonly delegate* unmanaged[Cdecl]<int, byte> fMouse = (delegate* unmanaged[Cdecl]<int, byte>)Fast.Icall("UnityEngine.Input::GetMouseButton");
        private static readonly delegate* unmanaged[Cdecl]<int, byte> fMouseDown = (delegate* unmanaged[Cdecl]<int, byte>)Fast.Icall("UnityEngine.Input::GetMouseButtonDown");
        private static readonly delegate* unmanaged[Cdecl]<int, byte> fMouseUp = (delegate* unmanaged[Cdecl]<int, byte>)Fast.Icall("UnityEngine.Input::GetMouseButtonUp");
        private static readonly delegate* unmanaged[Cdecl]<byte> fAny = (delegate* unmanaged[Cdecl]<byte>)Fast.Icall("UnityEngine.Input::get_anyKey");
        private static readonly delegate* unmanaged[Cdecl]<byte> fAnyDown = (delegate* unmanaged[Cdecl]<byte>)Fast.Icall("UnityEngine.Input::get_anyKeyDown");
        private static readonly delegate* unmanaged[Cdecl]<Vector3*, void> fMousePos = (delegate* unmanaged[Cdecl]<Vector3*, void>)Fast.Icall("UnityEngine.Input::get_mousePosition_Injected");

        public static bool GetKey(KeyCode k) => fKey != null ? fKey((int)k) != 0 : UInput.GetKey(k);
        public static bool GetKeyDown(KeyCode k) => fKeyDown != null ? fKeyDown((int)k) != 0 : UInput.GetKeyDown(k);
        public static bool GetKeyUp(KeyCode k) => fKeyUp != null ? fKeyUp((int)k) != 0 : UInput.GetKeyUp(k);
        // 0-2 are the only buttons the engine accepts without throwing
        public static bool GetMouseButton(int b) => fMouse != null && (uint)b <= 2 ? fMouse(b) != 0 : UInput.GetMouseButton(b);
        public static bool GetMouseButtonDown(int b) => fMouseDown != null && (uint)b <= 2 ? fMouseDown(b) != 0 : UInput.GetMouseButtonDown(b);
        public static bool GetMouseButtonUp(int b) => fMouseUp != null && (uint)b <= 2 ? fMouseUp(b) != 0 : UInput.GetMouseButtonUp(b);
        public static bool anyKey => fAny != null ? fAny() != 0 : UInput.anyKey;
        public static bool anyKeyDown => fAnyDown != null ? fAnyDown() != 0 : UInput.anyKeyDown;
        public static Vector3 mousePosition {
            get {
                if (fMousePos == null) return UInput.mousePosition;
                Vector3 v;
                fMousePos(&v);
                return v;
            }
        }
        public static float GetAxis(string axis) => UInput.GetAxis(axis);
        public static string inputString => UInput.inputString;
        public static Vector2 mouseScrollDelta => UInput.mouseScrollDelta;
    }

    public static unsafe class Fast {
        internal static IntPtr Icall(string name) {
            try {
                var p = IL2CPP.il2cpp_resolve_icall(name);
                if (p == IntPtr.Zero) UsefulTORStuffPlugin.Logger?.LogWarning($"[UnityFast] {name} not found, using the interop call.");
                return p;
            } catch { return IntPtr.Zero; }
        }

        private static readonly delegate* unmanaged[Cdecl]<IntPtr, byte> fActiveSelf = (delegate* unmanaged[Cdecl]<IntPtr, byte>)Icall("UnityEngine.GameObject::get_activeSelf");
        private static readonly delegate* unmanaged[Cdecl]<IntPtr, byte> fActiveInHierarchy = (delegate* unmanaged[Cdecl]<IntPtr, byte>)Icall("UnityEngine.GameObject::get_activeInHierarchy");
        private static readonly delegate* unmanaged[Cdecl]<IntPtr, byte> fBehaviourEnabled = (delegate* unmanaged[Cdecl]<IntPtr, byte>)Icall("UnityEngine.Behaviour::get_enabled");
        private static readonly delegate* unmanaged[Cdecl]<IntPtr, byte> fActiveAndEnabled = (delegate* unmanaged[Cdecl]<IntPtr, byte>)Icall("UnityEngine.Behaviour::get_isActiveAndEnabled");
        private static readonly delegate* unmanaged[Cdecl]<IntPtr, byte> fRendererEnabled = (delegate* unmanaged[Cdecl]<IntPtr, byte>)Icall("UnityEngine.Renderer::get_enabled");
        private static readonly delegate* unmanaged[Cdecl]<IntPtr, IntPtr> fSprite = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr>)Icall("UnityEngine.SpriteRenderer::get_sprite");
        private static readonly delegate* unmanaged[Cdecl]<IntPtr, Color*, void> fSpriteColor = (delegate* unmanaged[Cdecl]<IntPtr, Color*, void>)Icall("UnityEngine.SpriteRenderer::get_color_Injected");
        private static readonly delegate* unmanaged[Cdecl]<IntPtr, Color*, void> fSetSpriteColor = (delegate* unmanaged[Cdecl]<IntPtr, Color*, void>)Icall("UnityEngine.SpriteRenderer::set_color_Injected");
        private static readonly delegate* unmanaged[Cdecl]<IntPtr, int, float, void> fSetMatFloat = (delegate* unmanaged[Cdecl]<IntPtr, int, float, void>)Icall("UnityEngine.Material::SetFloatImpl");
        private static readonly delegate* unmanaged[Cdecl]<IntPtr, int, Color*, void> fSetMatColor = (delegate* unmanaged[Cdecl]<IntPtr, int, Color*, void>)Icall("UnityEngine.Material::SetColorImpl_Injected");
        private static readonly delegate* unmanaged[Cdecl]<IntPtr, Vector3*, void> fLocalPos = (delegate* unmanaged[Cdecl]<IntPtr, Vector3*, void>)Icall("UnityEngine.Transform::get_localPosition_Injected");
        private static readonly delegate* unmanaged[Cdecl]<IntPtr, Vector3*, void> fPos = (delegate* unmanaged[Cdecl]<IntPtr, Vector3*, void>)Icall("UnityEngine.Transform::get_position_Injected");
        private static readonly delegate* unmanaged[Cdecl]<IntPtr, Vector3*, void> fLocalScale = (delegate* unmanaged[Cdecl]<IntPtr, Vector3*, void>)Icall("UnityEngine.Transform::get_localScale_Injected");

        private static readonly delegate* unmanaged[Cdecl]<IntPtr, float> fRadius = (delegate* unmanaged[Cdecl]<IntPtr, float>)Icall("UnityEngine.CircleCollider2D::get_radius");
        private static readonly delegate* unmanaged[Cdecl]<IntPtr, Vector2*, void> fOffset = (delegate* unmanaged[Cdecl]<IntPtr, Vector2*, void>)Icall("UnityEngine.Collider2D::get_offset_Injected");

        private static readonly int cachedPtrOffset = (int)IL2CPP.il2cpp_field_get_offset(
            IL2CPP.GetIl2CppField(Il2CppClassPointerStore<UnityEngine.Object>.NativeClassPtr, "m_CachedPtr"));

        /// Pointer of a LIVING object, Zero for null and destroyed ones.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static IntPtr Ptr(UnityEngine.Object o) {
            if (o is null) return IntPtr.Zero;
            var p = o.Pointer;
            return *(IntPtr*)(p + cachedPtrOffset) != IntPtr.Zero ? p : IntPtr.Zero;
        }

        internal static bool RawAlive(IntPtr obj) => obj != IntPtr.Zero && *(IntPtr*)(obj + cachedPtrOffset) != IntPtr.Zero;

        /// Same answer as Unity's `o != null`, without the boxed bool.
        public static bool Alive(UnityEngine.Object o) => Ptr(o) != IntPtr.Zero;
        public static bool Dead(UnityEngine.Object o) => Ptr(o) == IntPtr.Zero;

        /// Same answer as Unity's `a == b`: two missing objects are equal, else the native object decides.
        public static bool Same(UnityEngine.Object a, UnityEngine.Object b) => Ptr(a) == Ptr(b);

        public static bool ActiveSelf(GameObject g) {
            var p = Ptr(g);
            return p != IntPtr.Zero && fActiveSelf != null ? fActiveSelf(p) != 0 : g.activeSelf;
        }
        /// `g != null && g.activeSelf`
        public static bool Shown(GameObject g) => Ptr(g) != IntPtr.Zero && ActiveSelf(g);
        public static bool ActiveInHierarchy(GameObject g) {
            var p = Ptr(g);
            return p != IntPtr.Zero && fActiveInHierarchy != null ? fActiveInHierarchy(p) != 0 : g.activeInHierarchy;
        }
        /// Behaviour.isActiveAndEnabled: for a component this also answers "is its GameObject up", without a GameObject wrapper.
        public static bool ActiveAndEnabled(Behaviour b) {
            var p = Ptr(b);
            return p != IntPtr.Zero && fActiveAndEnabled != null ? fActiveAndEnabled(p) != 0 : b.isActiveAndEnabled;
        }
        public static bool Enabled(Behaviour b) {
            var p = Ptr(b);
            return p != IntPtr.Zero && fBehaviourEnabled != null ? fBehaviourEnabled(p) != 0 : b.enabled;
        }
        public static bool Enabled(Renderer r) {
            var p = Ptr(r);
            return p != IntPtr.Zero && fRendererEnabled != null ? fRendererEnabled(p) != 0 : r.enabled;
        }

        // Setters: the write goes to the game only when the engine holds something else.
        public static void SetActive(GameObject g, bool on) { if (ActiveSelf(g) != on) g.SetActive(on); }
        public static void SetEnabled(Behaviour b, bool on) { if (Enabled(b) != on) b.enabled = on; }
        public static void SetEnabled(Renderer r, bool on) { if (Enabled(r) != on) r.enabled = on; }

        public static void SetSprite(SpriteRenderer r, Sprite s) {
            var p = Ptr(r);
            var sp = Ptr(s);
            if (p != IntPtr.Zero && sp != IntPtr.Zero && fSprite != null && fSprite(p) == sp) return;
            r.sprite = s;
        }
        public static Color GetColor(SpriteRenderer r) {
            var p = Ptr(r);
            if (p == IntPtr.Zero || fSpriteColor == null) return r.color;
            Color c;
            fSpriteColor(p, &c);
            return c;
        }
        public static void SetColor(SpriteRenderer r, Color c) {
            var p = Ptr(r);
            if (p == IntPtr.Zero || fSetSpriteColor == null || fSpriteColor == null) { r.color = c; return; }
            Color have;
            fSpriteColor(p, &have);
            if (have.r == c.r && have.g == c.g && have.b == c.b && have.a == c.a) return;
            fSetSpriteColor(p, &c);
        }

        private static readonly Dictionary<string, int> shaderIds = new();
        internal static int ShaderId(string name) {
            if (!shaderIds.TryGetValue(name, out int id)) shaderIds[name] = id = Shader.PropertyToID(name);
            return id;
        }
        // no read first: asking a shader for a property it does not have logs an error, setting one does not
        public static void SetFloat(Material m, int id, float v) {
            var p = Ptr(m);
            if (p == IntPtr.Zero || fSetMatFloat == null) { m.SetFloat(id, v); return; }
            fSetMatFloat(p, id, v);
        }
        public static void SetColor(Material m, int id, Color v) {
            var p = Ptr(m);
            if (p == IntPtr.Zero || fSetMatColor == null) { m.SetColor(id, v); return; }
            fSetMatColor(p, id, &v);
        }

        public static Vector3 LocalPosition(Transform t) {
            var p = Ptr(t);
            if (p == IntPtr.Zero || fLocalPos == null) return t.localPosition;
            Vector3 v;
            fLocalPos(p, &v);
            return v;
        }
        public static Vector3 Position(Transform t) {
            var p = Ptr(t);
            if (p == IntPtr.Zero || fPos == null) return t.position;
            Vector3 v;
            fPos(p, &v);
            return v;
        }
        public static Vector3 LocalScale(Transform t) {
            var p = Ptr(t);
            if (p == IntPtr.Zero || fLocalScale == null) return t.localScale;
            Vector3 v;
            fLocalScale(p, &v);
            return v;
        }

        public static void SetLocalScale(Transform t, Vector3 v) {
            var c = LocalScale(t);
            if (c.x != v.x || c.y != v.y || c.z != v.z) t.localScale = v;
        }
        public static void SetCircle(CircleCollider2D c, float radius, Vector2 offset) {
            var p = Ptr(c);
            if (p == IntPtr.Zero || fRadius == null || fRadius(p) != radius) c.radius = radius;
            Vector2 have = default;
            if (p != IntPtr.Zero && fOffset != null) fOffset(p, &have);
            if (p == IntPtr.Zero || fOffset == null || have.x != offset.x || have.y != offset.y) c.offset = offset;
        }

        // ---- static singletons ---------------------------------------------------------------------------
        /// One `static T Instance` field of the game: the raw pointer costs a field read, the wrapper is made once per object.
        internal sealed class Slot<T> where T : UnityEngine.Object {
            private readonly IntPtr slotField;
            private T wrapper;
            private IntPtr last;

            public Slot(string name) : this(Il2CppClassPointerStore<T>.NativeClassPtr, name) { }
            public Slot(IntPtr owner, string name) { slotField = IL2CPP.GetIl2CppField(owner, name); }

            public IntPtr Raw {
                get {
                    IntPtr p;
                    IL2CPP.il2cpp_field_static_get_value(slotField, &p);
                    return p;
                }
            }
            /// `X.Instance != null`
            public bool Up => RawAlive(Raw);
            /// `X.Instance` (may be destroyed, exactly like the property)
            public T Value {
                get {
                    var p = Raw;
                    if (p == last) return wrapper;     // the wrapper holds the object, so its address cannot be reused
                    wrapper = p == IntPtr.Zero ? null : Il2CppInterop.Runtime.Runtime.Il2CppObjectPool.Get<T>(p);
                    last = p;
                    return wrapper;
                }
            }
        }

        internal static readonly Slot<PlayerControl> LocalPlayer = new("LocalPlayer");
        internal static readonly Slot<MeetingHud> Meeting = new("Instance");
        internal static readonly Slot<ExileController> Exile = new("Instance");
        internal static readonly Slot<ShipStatus> Ship = new("Instance");
        internal static readonly Slot<LobbyBehaviour> Lobby = new("Instance");
        internal static readonly Slot<AmongUsClient> ClientSlot = new("Instance");

        // HudManager.Instance is not a question: with no HUD in the scene (menu, end screen) that getter BUILDS an empty
        // one, whose Update then throws every frame (22.12.2026). This reads the field the getter fills.
        private static readonly Slot<HudManager> HudSlot =
            new(Il2CppClassPointerStore<DestroyableSingleton<HudManager>>.NativeClassPtr, "_instance");
        /// The HUD of the running lobby or round, null where there is none.
        public static HudManager Hud => HudSlot.Up ? HudSlot.Value : null;

        public static bool MeetingUp => Meeting.Up;
        public static bool ExileUp => Exile.Up;
        public static bool ShipUp => Ship.Up;
        public static bool LobbyUp => Lobby.Up;
        public static PlayerControl Me => LocalPlayer.Value;
        public static bool MeUp => LocalPlayer.Up;
        public static bool ClientUp => ClientSlot.Up;

        // The client's own getters are plain field compares (read in GameAssembly.dll 2026-12-22: AmHost is
        // HostId == ClientId, IsGameStarted is GameState == Started, AmOwner is OwnerId == ClientId). No client: false.
        private static int Offset<T>(string name) => (int)IL2CPP.il2cpp_field_get_offset(
            IL2CPP.GetIl2CppField(Il2CppClassPointerStore<T>.NativeClassPtr, name));
        private static readonly int hostIdAt = Offset<InnerNet.InnerNetClient>("HostId");
        private static readonly int clientIdAt = Offset<InnerNet.InnerNetClient>("ClientId");
        private static readonly int gameStateAt = Offset<InnerNet.InnerNetClient>("GameState");
        private static readonly int ownerIdAt = Offset<InnerNet.InnerNetObject>("OwnerId");

        public static bool AmHost {
            get {
                var c = ClientSlot.Raw;
                return RawAlive(c) && *(int*)(c + hostIdAt) == *(int*)(c + clientIdAt);
            }
        }
        public static bool GameStarted {
            get {
                var c = ClientSlot.Raw;
                return RawAlive(c) && *(int*)(c + gameStateAt) == (int)InnerNet.InnerNetClient.GameStates.Started;
            }
        }
        /// ShipStatus stands and the client says the game has started (read live, see Now.InRound for once a frame).
        public static bool InRound => ShipUp && GameStarted;
        public static bool AmOwner(InnerNet.InnerNetObject o) {
            var p = Ptr(o);
            var c = ClientSlot.Raw;
            return p != IntPtr.Zero && c != IntPtr.Zero && *(int*)(p + ownerIdAt) == *(int*)(c + clientIdAt);
        }

        // PlayerControl.Data returns CachedPlayerData while that object lives and searches GameData only otherwise.
        private static readonly int cachedDataAt = Offset<PlayerControl>("CachedPlayerData");
        private static readonly int playerIdAt = Offset<PlayerControl>("PlayerId");
        private static readonly int isDeadAt = Offset<NetworkedPlayerInfo>("IsDead");
        private static readonly IntPtr[] dataPtr = new IntPtr[256];
        private static readonly NetworkedPlayerInfo[] dataOf = new NetworkedPlayerInfo[256];

        /// `p.Data` of a living player (null for null, destroyed or data-less ones).
        public static NetworkedPlayerInfo Data(PlayerControl p) {
            var o = Ptr(p);
            if (o == IntPtr.Zero) return null;
            var d = *(IntPtr*)(o + cachedDataAt);
            if (!RawAlive(d)) { var info = p.Data; return Alive(info) ? info : null; }
            int id = *(byte*)(o + playerIdAt);
            if (dataPtr[id] != d) {
                dataOf[id] = Il2CppInterop.Runtime.Runtime.Il2CppObjectPool.Get<NetworkedPlayerInfo>(d);
                dataPtr[id] = d;
            }
            return dataOf[id];
        }
        /// `p.Data.IsDead`, false without data.
        public static bool IsGhost(PlayerControl p) {
            var o = Ptr(p);
            if (o == IntPtr.Zero) return false;
            var d = *(IntPtr*)(o + cachedDataAt);
            if (RawAlive(d)) return *(byte*)(d + isDeadAt) != 0;
            var info = p.Data;
            return Alive(info) && info.IsDead;
        }

        // ---- texts ------------------------------------------------------------------------------------------
        // TMP_Text.text hands back a fresh managed copy of the whole string; to know whether it already says the
        // right thing, comparing the characters in place is enough.
        private static readonly int tmpTextAt = Offset<TMPro.TMP_Text>("m_text");
        private static readonly int tmpDirtyAt = Offset<TMPro.TMP_Text>("m_IsTextBackingStringDirty");
        /// `t.text == s` without building a string.
        public static bool SaysText(TMPro.TMP_Text t, string s) {
            var p = Ptr(t);
            if (p == IntPtr.Zero || *(byte*)(p + tmpDirtyAt) != 0) return t.text == s;
            var n = *(IntPtr*)(p + tmpTextAt);
            if (n == IntPtr.Zero || s == null) return n == IntPtr.Zero && s == null;
            return new ReadOnlySpan<char>((void*)(n + 2 * IntPtr.Size + 4), *(int*)(n + 2 * IntPtr.Size)).SequenceEqual(s);
        }
        /// Writes only when the label says something else (TMP rebuilds its mesh on every assignment).
        public static void SetText(TMPro.TMP_Text t, string s) { if (!SaysText(t, s)) t.text = s; }

        /// TMP's colour setter marks the mesh dirty when it differs; the comparison needs no boxed Color this way.
        public static void SetColor(TMPro.TMP_Text t, Color c) => TorFrameDiet.SetGraphicColor(t, c);

        // The CPU copy of a readable texture (what GetRawTextureData<T> wraps); Zero when there is none.
        internal static IntPtr Pixels(Texture2D t, int bytes) {
            try { return t.isReadable && t.GetRawImageDataSize() == (ulong)bytes ? t.GetWritableImageData(0) : IntPtr.Zero; }
            catch { return IntPtr.Zero; }
        }

        // ---- fields of TOR's internal classes ---------------------------------------------------------------
        private static readonly Dictionary<System.Reflection.FieldInfo, HarmonyLib.AccessTools.FieldRef<bool>> boolRefs = new();
        /// `(bool)f.GetValue(null)` without reflection and without the box.
        public static bool Bool(System.Reflection.FieldInfo f) {
            if (!boolRefs.TryGetValue(f, out var get)) {
                try { get = HarmonyLib.AccessTools.StaticFieldRefAccess<bool>(f); get(); }
                catch { get = null; }
                boolRefs[f] = get;
            }
            return get != null ? get() : (bool)f.GetValue(null);
        }

        // ---- the player list ------------------------------------------------------------------------------
        /// `foreach (var p in Fast.Players)`: PlayerControl.AllPlayerControls without the il2cpp enumerator, which boxes
        /// itself and every MoveNext. Null entries come through as null, destroyed ones as destroyed, like the list's own.
        public static Everyone Players => default;
        private static readonly IntPtr allPlayersField =
            IL2CPP.GetIl2CppField(Il2CppClassPointerStore<PlayerControl>.NativeClassPtr, "AllPlayerControls");
        private static IntPtr[] seenPtr = new IntPtr[16];
        private static PlayerControl[] seen = new PlayerControl[16];

        private static IntPtr PlayerList {
            get { IntPtr p; IL2CPP.il2cpp_field_static_get_value(allPlayersField, &p); return p; }
        }
        public static int PlayerCount { get { var l = PlayerList; return l == IntPtr.Zero ? 0 : *(int*)(l + 3 * IntPtr.Size); } }

        /// Helpers.playerById without the boxing enumerator: null when nobody has the id.
        public static PlayerControl ById(byte id) {
            foreach (var p in Players)
                if (p is not null && *(byte*)(p.Pointer + playerIdAt) == id) return p;
            return null;
        }

        public readonly struct Everyone { public PlayerWalk GetEnumerator() => new(PlayerList); }
        public struct PlayerWalk {
            private readonly IntPtr list;
            private int next;
            internal PlayerWalk(IntPtr l) { list = l; next = 0; Current = null; }
            public PlayerControl Current { get; private set; }
            public bool MoveNext() {
                if (list == IntPtr.Zero) return false;
                var items = *(IntPtr*)(list + 2 * IntPtr.Size);
                if (items == IntPtr.Zero || next >= *(int*)(list + 3 * IntPtr.Size)) { Current = null; return false; }
                int i = next++;
                var p = *(IntPtr*)(items + 4 * IntPtr.Size + i * IntPtr.Size);
                if (p == IntPtr.Zero) { Current = null; return true; }
                if (i >= seen.Length) { Array.Resize(ref seenPtr, i + 16); Array.Resize(ref seen, i + 16); }
                if (seenPtr[i] != p) {            // the wrapper holds the object, so its address cannot be reused
                    seen[i] = Il2CppInterop.Runtime.Runtime.Il2CppObjectPool.Get<PlayerControl>(p);
                    seenPtr[i] = p;
                }
                Current = seen[i];
                return true;
            }
        }
    }

    /// The questions almost every per-frame hook starts with, answered once per frame for all of them.
    /// Our PingTracker postfix over an unchanged text. The line only moves with the ping, a click or a mod's own line;
    /// in between, the text that came in last time gives the text that went out last time. Looked at anew four times a
    /// second and on every mouse click (the collective's list opens on one).
    internal static class PingMemo {
        private static string cameIn, wentOut;
        private static float until;

        internal static bool Serve(TMPro.TMP_Text t) {
            if (wentOut == null || FastTime.realtimeSinceStartup >= until || FastInput.GetMouseButtonDown(0)) return false;
            if (Fast.SaysText(t, wentOut)) return true;
            if (!Fast.SaysText(t, cameIn)) return false;
            t.text = wentOut;
            return true;
        }
        internal static void Remember(string before, string after) {
            cameIn = before;
            wentOut = after;
            until = FastTime.realtimeSinceStartup + 0.25f;
        }
    }

    internal static class Now {
        private static int stamp = -1;
        private static bool started, inRound, amHost, freePlay;
        private static PlayerControl me;
        private static NetworkedPlayerInfo myData;

        private static void Refresh() {
            int f = FastTime.frameCount;
            if (f == stamp) return;
            stamp = f;
            started = inRound = amHost = freePlay = false;
            me = null;
            myData = null;
            var c = Fast.ClientSlot.Value;
            if (Fast.Alive(c)) {
                started = Fast.GameStarted;
                amHost = Fast.AmHost;
                freePlay = c.NetworkMode == NetworkModes.FreePlay;
                inRound = started && Fast.ShipUp;
            }
            var p = Fast.Me;
            if (Fast.Alive(p)) {
                me = p;
                myData = Fast.Data(p);
            }
        }

        /// The next question asks the game again (a lobby join or a round reset in the middle of a frame).
        internal static void Forget() { stamp = -1; me = null; myData = null; }

        internal static bool Started { get { Refresh(); return started; } }
        /// ShipStatus stands and the client says the game has started.
        internal static bool InRound { get { Refresh(); return inRound; } }
        internal static bool AmHost { get { Refresh(); return amHost; } }
        internal static bool FreePlay { get { Refresh(); return freePlay; } }
        /// The living local PlayerControl or null.
        internal static PlayerControl Me { get { Refresh(); return me; } }
        internal static NetworkedPlayerInfo MyData { get { Refresh(); return myData; } }
        internal static bool IAmDead { get { Refresh(); return myData != null && myData.IsDead; } }
        /// A meeting or an exile scene is up (always read live).
        internal static bool MeetingOrExile => Fast.MeetingUp || Fast.ExileUp;
    }
}
