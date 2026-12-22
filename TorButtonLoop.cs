// Useful TOR Stuff - Copyright (C) 2026 DaUnknown-0
// Licensed under GPL-3.0-or-later. See LICENSE for details.
// Based on The Other Roles (https://github.com/TheOtherRolesAU/TheOtherRoles), GPL-3.0.

/*
 * TorButtonLoop - CustomButton.HudUpdate for TorFrameDiet (22.12.2026).
 *
 * TOR updates every one of the ~115 buttons (its own, Unknown's Collection's, ours) each frame, though a player has
 * a handful of them. For a button that stays hidden, CustomButton.Update asks HasButton(), hides the button once more
 * and leaves. Here such a button costs a few field reads:
 *
 *  - Hidden: the button was hidden when its last full Update ended. Only then is anything skipped, and never while an
 *    effect is running on it (a cast, a drain) or when an unknown mod patched CustomButton.Update.
 *  - Gate: what HasButton needs before it can say yes, read once from its IL. Nearly every one of these lambdas starts
 *    with `X.x != null && X.x == PlayerControl.LocalPlayer` or `active && IsLocalX()`: a static flag that must be true, a
 *    static player that must be the local one. A closed gate means HasButton() returns false. Gates are looked at every
 *    frame, so a role that arrives in the middle of a round (Shifter, Sidekick, a reset) opens its button in the same
 *    frame TOR would. An open gate, or a lambda without a readable one, asks HasButton() itself.
 *  - In a meeting or an exile scene TOR hides every button without asking: hidden ones are skipped outright.
 *  - Every hidden button is looked at in full every 16th frame, in case somebody else switched it on.
 *  - Buttons of a destroyed HUD are taken out when a new HUD arrives (and every 16th frame), not in every frame.
 */

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Utils;
using TheOtherRoles.Objects;
using MethodBody = Mono.Cecil.Cil.MethodBody;
using Code = Mono.Cecil.Cil.Code;

namespace UsefulTORStuff {

    internal static class TorButtonLoop {
        // ---- what has to hold before HasButton can be true ---------------------------------------------------
        private sealed class Role {
            private readonly AccessTools.FieldRef<PlayerControl> field;
            private PlayerControl seen, me;
            private bool mine;
            internal Role(FieldInfo f) { field = AccessTools.StaticFieldRefAccess<PlayerControl>(f); }
            internal bool Mine(PlayerControl local) {
                var p = field();
                if (ReferenceEquals(p, seen) && ReferenceEquals(local, me)) return mine;
                mine = p is not null && local is not null && p.Pointer == local.Pointer;
                seen = p;
                me = local;
                return mine;
            }
        }

        internal sealed class Gate {
            internal readonly List<FieldInfo> FlagFields = new(), RoleFields = new();
            private AccessTools.FieldRef<bool>[] flags;
            private Role[] roles;
            internal void Close() {      // the list is complete
                flags = FlagFields.ConvertAll(f => AccessTools.StaticFieldRefAccess<bool>(f)).ToArray();
                roles = RoleFields.ConvertAll(RoleOf).ToArray();
            }
            internal bool Open(PlayerControl local) {
                foreach (var f in flags) if (!f()) return false;
                foreach (var r in roles) if (!r.Mine(local)) return false;
                return true;
            }
        }

        private static readonly Dictionary<FieldInfo, Role> roleOf = new();       // one per role, shared by its buttons
        private static Role RoleOf(FieldInfo f) => roleOf.TryGetValue(f, out var r) ? r : roleOf[f] = new Role(f);

        private static readonly Dictionary<MethodInfo, Gate> gateOfLambda = new();
        private static readonly ConditionalWeakTable<Delegate, Gate> gateOfCopy = new();

        /// TorFrameDiet read this HasButton/CouldUse lambda; its IL is at hand.
        internal static void Learn(MethodInfo lambda, MethodBody body) {
            Gate g = null;
            try {
                g = new Gate();
                Read(body, g, 0);
                if (g.FlagFields.Count + g.RoleFields.Count == 0) g = null; else g.Close();
            } catch { g = null; }
            gateOfLambda[lambda] = g;
        }
        /// `copy` runs in the place of `lambda`.
        internal static void Copied(MethodInfo lambda, Delegate copy) {
            if (gateOfLambda.TryGetValue(lambda, out var g) && g != null) gateOfCopy.AddOrUpdate(copy, g);
        }
        private static Gate GateOf(Func<bool> has) {
            if (has == null || has.GetInvocationList().Length != 1) return null;
            if (gateOfCopy.TryGetValue(has, out var g)) return g;
            return has.Method is { DeclaringType: not null } m && gateOfLambda.TryGetValue(m, out g) ? g : null;
        }

        // Walks from the first instruction over `condition; brfalse <return false>` steps and notes the conditions it
        // knows. Anything else ends the walk: what was noted until then still has to hold for a true answer, and nothing
        // walked over does more than read. True when the whole method was understood (a caller may walk on behind it).
        private static bool Read(MethodBody body, Gate g, int depth) {
            var i = body.Instructions.Count > 0 ? body.Instructions[0] : null;
            for (int step = 0; step < 16 && i != null; step++) {
                i = Skip(i);
                if (i == null) return false;
                FieldInfo flag = null, role = null;
                MethodInfo helper = null;
                Instruction next;
                if (StaticField(i, typeof(PlayerControl)) is { } p && Skip(i.Next) is { } a) {
                    if (a.OpCode.Code == Code.Ldnull && Skip(a.Next) is { } n1 && IsUnityOp(n1, "op_Inequality")) next = n1.Next;      // x != null
                    else if (IsUnityOp(a, "op_Implicit")) next = a.Next;                                                                // x
                    else if (IsLocalPlayer(a) && Skip(a.Next) is { } n2 && IsUnityOp(n2, "op_Equality")) { role = p; next = n2.Next; } // x == LocalPlayer
                    else if (Called(a) is { Name: "IsMe", DeclaringType.Name: "UCFast" } m1 && m1.GetParameters().Length == 1) { role = p; next = a.Next; }
                    else return false;
                } else if (IsLocalPlayer(i) && Skip(i.Next) is { } f1 && StaticField(f1, typeof(PlayerControl)) is { } q
                           && Skip(f1.Next) is { } n3 && IsUnityOp(n3, "op_Equality")) { role = q; next = n3.Next; }                    // LocalPlayer == x
                else if (StaticField(i, typeof(bool)) is { } b) { flag = b; next = i.Next; }
                else if (depth < 3 && Called(i) is { IsStatic: true } h && h.ReturnType == typeof(bool) && h.GetParameters().Length == 0) { helper = h; next = i.Next; }
                else return false;

                next = Skip(next);
                if (next == null) return false;
                bool branch = next.OpCode.Code is Code.Brfalse or Code.Brfalse_S && ReturnsFalse((Instruction)next.Operand);
                if (!branch && !ReturnsTop(next)) return false;
                if (flag != null) g.FlagFields.Add(flag);
                if (role != null) g.RoleFields.Add(role);
                if (helper != null) {
                    if (helper.GetMethodBody() == null || Harmony.GetPatchInfo(helper) != null) return false;
                    using var dmd = new DynamicMethodDefinition(helper);
                    if (!Read(dmd.Definition.Body, g, depth + 1)) return false;
                }
                if (!branch) return true;
                i = next.Next;
            }
            return false;
        }

        private static Instruction Skip(Instruction i) {
            while (i != null && i.OpCode.Code == Code.Nop) i = i.Next;
            return i;
        }
        private static bool ReturnsFalse(Instruction i) {
            i = Skip(i);
            return i != null && i.OpCode.Code == Code.Ldc_I4_0 && ReturnsTop(i.Next);
        }
        // The value on top of the stack is what the method returns (debug builds park it in a local first).
        private static bool ReturnsTop(Instruction i) {
            bool top = true;
            int held = -1;
            for (int n = 0; n < 12 && (i = Skip(i)) != null; n++) {
                switch (i.OpCode.Code) {
                    case Code.Ret: return top;
                    case Code.Br: case Code.Br_S: i = (Instruction)i.Operand; continue;
                    default:
                        if (top && Local(i, true) is >= 0 and var s) { held = s; top = false; }
                        else if (!top && Local(i, false) is >= 0 and var l && l == held) top = true;
                        else return false;
                        break;
                }
                i = i.Next;
            }
            return false;
        }
        private static int Local(Instruction i, bool store) => i.OpCode.Code switch {
            Code.Stloc_0 when store => 0, Code.Stloc_1 when store => 1, Code.Stloc_2 when store => 2, Code.Stloc_3 when store => 3,
            Code.Ldloc_0 when !store => 0, Code.Ldloc_1 when !store => 1, Code.Ldloc_2 when !store => 2, Code.Ldloc_3 when !store => 3,
            Code.Stloc or Code.Stloc_S when store => ((VariableDefinition)i.Operand).Index,
            Code.Ldloc or Code.Ldloc_S when !store => ((VariableDefinition)i.Operand).Index,
            _ => -1,
        };
        private static FieldInfo StaticField(Instruction i, Type type) {
            if (i.OpCode.Code != Code.Ldsfld || i.Operand is not FieldReference r) return null;
            return r.ResolveReflection() is { IsStatic: true, IsLiteral: false } f && f.FieldType == type ? f : null;
        }
        private static MethodInfo Called(Instruction i) =>
            i.OpCode.Code is Code.Call or Code.Callvirt && i.Operand is MethodReference r ? r.ResolveReflection() as MethodInfo : null;
        private static bool IsUnityOp(Instruction i, string name) => Called(i) is { } m && m.Name == name && m.DeclaringType == typeof(UnityEngine.Object);
        private static bool IsLocalPlayer(Instruction i) =>
            Called(i) is { } m && (m.Name == "get_LocalPlayer" && m.DeclaringType == typeof(PlayerControl) || m.Name == "get_Me" && m.DeclaringType?.Name == "UCFast");

        // ---- the loop ---------------------------------------------------------------------------------------
        private sealed class Slot {
            internal CustomButton Button;
            internal bool Hidden;            // after its last full Update
            internal Func<bool> Has;         // the delegate Gate was read for
            internal Gate Gate;
        }
        private static readonly List<Slot> slots = new();
        private static IntPtr hudOf;
        private static int turn;

        internal static void Forget() { slots.Clear(); hudOf = IntPtr.Zero; }

        /// One frame of CustomButton.HudUpdate. `update` is CustomButton.Update (the copy with its patches), `hide` TOR's
        /// "no player data, meeting or exile", `maySkip` false when an unknown patch wants every Update.
        internal static void Run(HudManager hud, Action<CustomButton> update, Func<bool> hide, bool maySkip) {
            var list = CustomButton.buttons;
            turn++;
            var hudNow = Fast.Ptr(hud);
            if (hudNow != hudOf || (turn & 15) == 0) {
                hudOf = hudNow;
                list.RemoveAll(gone);
            }
            var me = Fast.Me;
            bool hideAll = hide(), missing = false;
            for (int i = 0; i < list.Count; i++) {
                var b = list[i];
                if (i == slots.Count) slots.Add(new Slot());
                var s = slots[i];
                if (!ReferenceEquals(s.Button, b)) slots[i] = s = new Slot { Button = b };
                if (b == null) { missing = true; continue; }

                if (maySkip && s.Hidden && !b.isEffectActive && ((i + turn) & 15) != 0) {
                    if (hideAll) continue;
                    var has = b.HasButton;
                    if (!ReferenceEquals(has, s.Has)) { s.Has = has; s.Gate = GateOf(has); }
                    if (s.Gate != null && !s.Gate.Open(me)) continue;
                    try { if (!has()) continue; } catch { }     // the full Update throws it again where TOR expects it
                }

                if (Fast.Dead(b.actionButton)) { missing = true; continue; }
                try { update(b); }
                catch (NullReferenceException) {
                    System.Console.WriteLine("[WARNING] NullReferenceException from HudUpdate().HasButton(), if theres only one warning its fine");
                }
                hideAll = hide();       // a click may have opened a meeting
                s.Hidden = Fast.Dead(b.actionButtonGameObject) || !Fast.ActiveSelf(b.actionButtonGameObject);
            }
            if (missing) list.RemoveAll(gone);
            if (slots.Count > list.Count) slots.RemoveRange(list.Count, slots.Count - list.Count);
        }
        private static readonly Predicate<CustomButton> gone = b => b == null || Fast.Dead(b.actionButton);
    }
}
