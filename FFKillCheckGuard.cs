// Useful TOR Stuff - Copyright (C) 2026 DaUnknown-0
// Licensed under GPL-3.0-or-later. See LICENSE for details.
// Based on The Other Roles (https://github.com/TheOtherRolesAU/TheOtherRoles), GPL-3.0.
//
// FFKillCheckGuard.cs - watches the detour on TOR's Helpers.checkMuderAttempt while an armor is whole.
//
// Tiered compilation recompiles managed TOR methods in the background; the Harmony detour then points nowhere and every
// postfix on the method silently stops running. Measured on 18.12.2026 in the armor self test (UTS_PROTO_DIAG=armor): in a
// fresh Freeplay round neither the hooks on checkArmored nor the postfix on checkMuderAttempt ran for the first calls. The
// extra armor (MultiModifiers), the Bomber self-probe fix (BomberArmoredFix) and the armored Spy (AuditFixC_Targets) all
// sit on this check.
//
// A fresh Patch() rebuilds the wrapper and sets the detour again. That is a native write on the main thread, and the
// DetourWatchdog stopped doing such writes on 2026-09-24 for good reason. This guard is the narrow exception, built like
// the guards in Unknown's Cold Case (two-client tested since 11.12.2026) and Unknown's Halloween:
//   - only while an unbroken armor exists in a running round, at most one probe every 10 s
//   - only after a probe proved the drop (canary postfix, a call without a killer, TOR returns SuppressKill at once)
//   - before the write the old detour is inspected (ReleaseStale): when our jump is no longer at its address, the old
//     detour counts as gone and MonoMod writes nothing back. That write-back into memory the runtime had released or
//     reused is the measured cause of "IL Compile Error (unknown location)" (Win32 error 487) and the suspected cause of
//     the hard crashes after repairs.
// A failed refresh is retried after 2 s, after five failures once a minute. Switch: [DetourWatchdog] GuardKillCheck.
// The kill button stage (MultiModifiers.BlockAtKillButton) stays as the net below this one.

using System;
using System.Collections;
using System.Reflection;
using System.Runtime.InteropServices;
using HarmonyLib;
using MonoMod.RuntimeDetour;
using TheOtherRoles;
using UnityEngine;

namespace UsefulTORStuff;

/// <summary>Counts every run of the wrapper. First in the chain, so a throwing postfix of another mod cannot hide it.</summary>
[HarmonyPatch(typeof(Helpers), nameof(Helpers.checkMuderAttempt))]
internal static class FFKillCheckCanary
{
    internal static int Seen;

    [HarmonyPriority(Priority.First)]
    public static void Postfix() => Seen++;
}

internal static class FFKillCheckGuard
{
    private const string LogPrefix = "[KillCheckGuard]";

    private static Harmony _heal;
    private static MethodInfo _target;
    private static float _retryAt = -999f, _probeAt = -999f;
    private static int _fails;

    /// <summary>How often the detour was set again in this session.</summary>
    internal static int Heals { get; private set; }

    /// <summary>[DetourWatchdog] GuardKillCheck, set at load. Off: nothing is probed and nothing is written.</summary>
    internal static bool Enabled = true;

    private static float _tickAt = -999f;

    /// <summary>Once a second: is a round running with an unbroken armor? Then Watch (which probes every 10 s at most).</summary>
    [HarmonyPatch(typeof(HudManager), nameof(HudManager.Update))]
    private static class TickPatch
    {
        public static void Postfix()
        {
            if (!Enabled) return;
            float now = Time.realtimeSinceStartup;
            if (now - _tickAt < 1f) return;
            _tickAt = now;
            try
            {
                if (ShipStatus.Instance == null || PlayerControl.LocalPlayer == null) return;
                if (!MultiModifiers.AnyWholeArmor()) return;
            }
            catch { return; }
            Watch("the armor");
        }
    }

    /// <summary>Is the detour alive? true yes, false no, null no verdict (no player, or TOR throws before the postfixes,
    /// as in the lobby). Probed directly and by reflection; only when both ways reach the wrapper it counts as alive.</summary>
    internal static bool? Alive()
    {
        var lp = PlayerControl.LocalPlayer;
        if (lp == null) return null;
        _target ??= AccessTools.Method(typeof(Helpers), nameof(Helpers.checkMuderAttempt));
        if (_target == null) return null;
        bool threw = false;
        int c0 = FFKillCheckCanary.Seen;
        try { Helpers.checkMuderAttempt(null, lp); } catch { threw = true; }
        int c1 = FFKillCheckCanary.Seen;
        try { _target.Invoke(null, new object[] { null, lp, false, false, false, false }); } catch { threw = true; }
        int c2 = FFKillCheckCanary.Seen;
        if (c1 != c0 && c2 != c1) return true;
        return threw ? null : false;
    }

    /// <summary>Set the detour again when the probe shows the drop. always: also without a verdict.
    /// Returns true when it was set again.</summary>
    internal static bool Ensure(string who, bool always)
    {
        if (!Enabled) return false;
        try
        {
            float now = Time.realtimeSinceStartup;
            if (now < _retryAt) return false;
            bool? alive = Alive();
            if (alive == true || (alive == null && !always)) return false;
            if (_target == null) return false;
            string stale = ReleaseStale(_target);
            try
            {
                _heal ??= new Harmony("com.usefultorstuff.killcheckheal");
                _heal.Patch(_target);        // no patch of its own: only rebuilds the wrapper and sets the detour
            }
            catch (Exception e)
            {
                _fails++;
                _retryAt = now + (_fails >= 5 ? 60f : 2f);
                UsefulTORStuffPlugin.Logger?.LogWarning($"{LogPrefix} refresh for {who} failed (attempt {_fails}): {e}");
                return false;
            }
            Heals++;
            bool? after = Alive();
            if (after == false) { _fails++; _retryAt = now + (_fails >= 5 ? 60f : 2f); }   // did not help: do not rebuild on every probe
            else _fails = 0;
            UsefulTORStuffPlugin.Logger?.LogInfo($"{LogPrefix} detour on checkMuderAttempt was {(alive == false ? "dropped" : "unknown")}, " +
                $"set again for {who} (#{Heals}), now {(after == true ? "alive" : after == false ? "still dropped" : "unknown")}; old detour: {stale}");
            return true;
        }
        catch (Exception e)
        {
            UsefulTORStuffPlugin.Logger?.LogWarning($"{LogPrefix} check for {who} failed: {e}");
            return false;
        }
    }

    /// <summary>While the protection is needed: probe every 10 s at most. Not more often, every probe is a call of the
    /// method and counts for the tiering.</summary>
    internal static bool Watch(string who)
    {
        float now = Time.realtimeSinceStartup;
        if (now - _probeAt < 10f) return false;
        _probeAt = now;
        return Ensure(who, false);
    }

    // ------------------------------------------------------------------ inspect the old detour before the refresh

    [StructLayout(LayoutKind.Sequential)]
    private struct MemInfo
    {
        public IntPtr BaseAddress, AllocationBase;
        public uint AllocationProtect;
        public IntPtr RegionSize;
        public uint State, Protect, Type;
    }

    [DllImport("kernel32.dll")]
    private static extern UIntPtr VirtualQuery(IntPtr address, out MemInfo info, UIntPtr length);

    private const uint MemCommit = 0x1000, PageNoAccess = 0x01, PageGuard = 0x100;

    /// <summary>0 our jump is still there, 1 memory released or locked, 2 other bytes are there, 3 the original bytes
    /// are already there.</summary>
    private static int Inspect(IntPtr at, IntPtr to, int size, IntPtr backup, out string seen)
    {
        seen = "";
        if (at == IntPtr.Zero || size <= 0 || size > 32) return 1;
        if (VirtualQuery(at, out MemInfo mi, (UIntPtr)(uint)Marshal.SizeOf<MemInfo>()) == UIntPtr.Zero) return 1;
        if (mi.State != MemCommit || (mi.Protect & (PageNoAccess | PageGuard)) != 0 || mi.Protect == 0) return 1;
        long room = mi.BaseAddress.ToInt64() + mi.RegionSize.ToInt64() - at.ToInt64();
        if (room < size) return 1;
        var b = new byte[size];
        Marshal.Copy(at, b, 0, size);
        seen = $"at 0x{at.ToInt64():X} now {BitConverter.ToString(b)}, jump would go to 0x{to.ToInt64():X}";
        long src = at.ToInt64(), dst = to.ToInt64();
        if (size >= 5 && b[0] == 0xE9 && src + 5 + BitConverter.ToInt32(b, 1) == dst) return 0;                     // jmp rel32
        if (size >= 6 && b[0] == 0x68 && b[5] == 0xC3 && BitConverter.ToUInt32(b, 1) == (uint)dst) return 0;          // push imm32, ret
        if (size >= 14 && b[0] == 0xFF && b[1] == 0x25 && BitConverter.ToInt32(b, 2) == 0 && BitConverter.ToInt64(b, 6) == dst) return 0;   // jmp [rip]
        if (backup != IntPtr.Zero)
        {
            var o = new byte[size];
            Marshal.Copy(backup, o, 0, size);
            seen += $", saved original {BitConverter.ToString(o)}";
            bool same = true;
            for (int i = 0; i < size; i++) if (o[i] != b[i]) { same = false; break; }
            if (same) return 3;
        }
        return 2;
    }

    private static bool Same(MethodBase a, MethodBase b)
    {
        if (ReferenceEquals(a, b)) return true;
        try { return a.Module == b.Module && a.MetadataToken == b.MetadataToken && a.DeclaringType == b.DeclaringType; }
        catch { return false; }
    }

    /// <summary>Marks old detours on the method as done when our jump is no longer at their address: MonoMod then writes
    /// nothing back there. Everything else stays as MonoMod intends. Returns a short finding for the log.</summary>
    private static string ReleaseStale(MethodBase target)
    {
        try
        {
            const BindingFlags inst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var mapF = typeof(Detour).GetField("_DetourMap", BindingFlags.Static | BindingFlags.NonPublic);
            var topF = typeof(Detour).GetField("_TopDetour", inst);
            var backF = typeof(NativeDetour).GetField("_BackupNative", inst);
            var setApplied = typeof(NativeDetour).GetProperty("IsApplied", inst)?.GetSetMethod(true);
            if (mapF == null || topF == null || backF == null || setApplied == null) return "not checked (MonoMod internals differ)";
            if (mapF.GetValue(null) is not IDictionary map) return "not checked (no detour map)";
            int live = 0, freed = 0, foreign = 0, original = 0;
            string seen = "";
            foreach (DictionaryEntry e in map)
            {
                if (e.Key is not MethodBase m || !Same(m, target) || e.Value is not IEnumerable list) continue;
                foreach (object d in list)
                {
                    if (d == null || topF.GetValue(d) is not NativeDetour nd || !nd.IsApplied) continue;
                    var data = nd.Data;
                    int st = Inspect(data.Method, data.Target, (int)data.Size, backF.GetValue(nd) is IntPtr p ? p : IntPtr.Zero, out string what);
                    if (st == 0) { live++; continue; }
                    setApplied.Invoke(nd, new object[] { false });
                    if (what.Length > 0) seen = "; " + what;
                    if (st == 1) freed++; else if (st == 2) foreign++; else original++;
                }
            }
            if (freed + foreign + original == 0) return live > 0 ? "jump still in place, undone the normal way" : "none found";
            return $"left alone ({(freed > 0 ? "memory released" : foreign > 0 ? "other bytes there now" : "original bytes already there")}), nothing written back{seen}";
        }
        catch (Exception e)
        {
            return "not checked (" + e.GetType().Name + ": " + e.Message + ")";
        }
    }
}
