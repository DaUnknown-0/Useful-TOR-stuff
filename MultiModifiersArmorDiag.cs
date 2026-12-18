// Useful TOR Stuff - Copyright (C) 2026 DaUnknown-0
// Licensed under GPL-3.0-or-later. See LICENSE for details.
// Based on The Other Roles (https://github.com/TheOtherRolesAU/TheOtherRoles), GPL-3.0.

/*
 * Self test of the armor stages (only with the environment variable UTS_PROTO_DIAG=armor, nothing is patched without it).
 *
 * Enters Freeplay on its own and asks TOR's kill check directly, as a killer's client would:
 *   1. extra armor (MultiModifiers): the first attempt is a blank, the armor is broken afterwards, the second attempt kills
 *   2. a Sheriff shooting an innocent with extra armor: no attempt on the target, the armor stays whole
 *   3. the Bomber's self-probe with TOR's own armor: the armor stays whole
 *   4. the Sheriff shooting an armored Spy with "Spy Can Die To Sheriff": blank, the armor breaks
 *   0. when the hook on the kill check is dead at round start (tiering): the kill button stage holds the armor, and the
 *      guard (FFKillCheckGuard) sets the detour again
 *   5. the kill button stage stays out of the way while the hook on the kill check runs
 * Each line also says whether the old hooks on checkArmored ran at all (they are the unreliable ones).
 * Ends with "[ArmorDiag] diag: all done".
 */

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Unity.IL2CPP.Utils.Collections;
using HarmonyLib;
using TheOtherRoles;
using UnityEngine;
using static TheOtherRoles.TheOtherRoles;

namespace UsefulTORStuff {
    internal static class MultiModifiersArmorDiag {
        private static readonly string DiagMode = Environment.GetEnvironmentVariable("UTS_PROTO_DIAG") ?? "";
        private static void Log(string s) => UsefulTORStuffPlugin.Logger?.LogInfo("[ArmorDiag] " + s);

        [HarmonyPatch(typeof(MainMenuManager), nameof(MainMenuManager.Start))]
        private static class DiagMenuPatch {
            private static bool fired;
            public static bool Prepare() => DiagMode == "armor";
            public static void Postfix() {
                if (fired) return;
                fired = true;
                FreshDeathsDriver.Instance.StartCoroutine(Diag().WrapToIl2Cpp());
            }
        }

        private static void Check(string what, bool ok, string values) =>
            Log($"diag: {(ok ? "OK" : "FAIL")} {what} ({values}; old armor hook ran {MultiModifiers.ArmoredPatchSeen}x, kill check hook {MultiModifiers.KillCheckSeen}x)");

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
            var lp = PlayerControl.LocalPlayer;
            var d = PlayerControl.AllPlayerControls.ToArray().Where(p => p != null && p != lp && p.Data != null && !p.Data.IsDead).ToList();
            Log($"diag: dummies {d.Count}");
            if (d.Count < 4) { Log("diag: FAIL need four dummies"); Log("diag: all done"); yield break; }

            List<byte> armoreds = null;
            HashSet<byte> broken = null;
            try {
                armoreds = AccessTools.Field(typeof(MultiModifiers), "armoreds").GetValue(null) as List<byte>;
                broken = AccessTools.Field(typeof(MultiModifiers), "brokenExtraArmor").GetValue(null) as HashSet<byte>;
            } catch (Exception e) { Log($"diag: FAIL fields {e.Message}"); }
            if (armoreds == null || broken == null) { Log("diag: FAIL no armor lists"); Log("diag: all done"); yield break; }

            // a clean slate: nobody holds a role that would change the outcome
            var keepSheriff = Sheriff.sheriff; var keepSpy = Spy.spy; var keepArmored = Armored.armored;
            bool keepBroken = Armored.isBrokenArmor, keepSpyDies = Sheriff.spyCanDieToSheriff;
            Sheriff.sheriff = null; Spy.spy = null; Armored.armored = null; Armored.isBrokenArmor = false;

            // 0. the state the round starts in. With the hook dead: the kill button net must hold, then the guard must
            //    set the detour again. With the hook alive there is nothing to show here.
            bool? alive0 = FFKillCheckGuard.Alive();
            Log($"diag: kill check hook at round start: {(alive0 == true ? "alive" : alive0 == false ? "dropped" : "unknown")}");
            if (alive0 == false) {
                try {
                    armoreds.Add(d[3].PlayerId); broken.Remove(d[3].PlayerId);
                    bool blocked1 = MultiModifiers.BlockAtKillButton(d[3]);
                    bool brokeNow = broken.Contains(d[3].PlayerId);
                    bool blocked2 = MultiModifiers.BlockAtKillButton(d[3]);
                    Check("kill button net with the hook dead: first click blank, second goes through",
                        blocked1 && brokeNow && !blocked2, $"first blocked {blocked1}, broken {brokeNow}, second blocked {blocked2}");
                    armoreds.Remove(d[3].PlayerId); broken.Remove(d[3].PlayerId);
                } catch (Exception e) { Log($"diag: FAIL step 0 threw {e.Message}"); }
                try {
                    armoreds.Add(d[3].PlayerId);
                    bool set = FFKillCheckGuard.Ensure("the self test", false);
                    bool? after = FFKillCheckGuard.Alive();
                    Check("guard sets the detour again while an armor is whole", set && after == true, $"set again {set}, alive after {after}");
                    armoreds.Remove(d[3].PlayerId);
                } catch (Exception e) { Log($"diag: FAIL guard threw {e.Message}"); }
            } else Log("diag: NOTE the dead path was not exercised in this run");
            yield return new WaitForSeconds(0.5f);

            // 1. extra armor: blank, broken, then a kill
            try {
                armoreds.Add(d[0].PlayerId); broken.Remove(d[0].PlayerId);
                var r1 = Helpers.checkMuderAttempt(lp, d[0]);
                bool brokeNow = broken.Contains(d[0].PlayerId);
                var r2 = Helpers.checkMuderAttempt(lp, d[0]);
                Check("extra armor: first attempt blank, second kills",
                    r1 == MurderAttemptResult.BlankKill && brokeNow && r2 == MurderAttemptResult.PerformKill,
                    $"first {r1}, broken {brokeNow}, second {r2}");
            } catch (Exception e) { Log($"diag: FAIL step 1 threw {e.Message}"); }
            yield return new WaitForSeconds(0.5f);

            // 2. Sheriff on an innocent with extra armor: TOR lets the shot through (the Sheriff dies), the armor stays whole
            try {
                armoreds.Add(d[1].PlayerId); broken.Remove(d[1].PlayerId);
                Sheriff.sheriff = lp;
                var r = Helpers.checkMuderAttempt(lp, d[1]);
                bool whole = !broken.Contains(d[1].PlayerId);
                Check("Sheriff on an innocent: armor stays whole", r == MurderAttemptResult.PerformKill && whole, $"result {r}, whole {whole}");
                Sheriff.sheriff = null;
            } catch (Exception e) { Log($"diag: FAIL step 2 threw {e.Message}"); Sheriff.sheriff = null; }
            yield return new WaitForSeconds(0.5f);

            // 3. the Bomber's self-probe with TOR's own armor
            try {
                Armored.armored = lp; Armored.isBrokenArmor = false;
                var r = Helpers.checkMuderAttempt(lp, lp, ignoreMedic: true);
                bool whole = !Armored.isBrokenArmor, back = Armored.armored == lp;
                Check("self-probe: TOR's armor stays whole", whole && back, $"result {r}, whole {whole}, holder restored {back}");
                Armored.armored = null; Armored.isBrokenArmor = false;
            } catch (Exception e) { Log($"diag: FAIL step 3 threw {e.Message}"); Armored.armored = null; }
            yield return new WaitForSeconds(0.5f);

            // 4. Sheriff on an armored Spy who can die to the Sheriff
            try {
                Sheriff.sheriff = lp; Spy.spy = d[2]; Sheriff.spyCanDieToSheriff = true;
                Armored.armored = d[2]; Armored.isBrokenArmor = false;
                var r = Helpers.checkMuderAttempt(lp, d[2]);
                bool brokeNow = Armored.isBrokenArmor;
                Check("Sheriff on an armored Spy: blank, armor breaks", r == MurderAttemptResult.BlankKill && brokeNow, $"result {r}, broken {brokeNow}");
            } catch (Exception e) { Log($"diag: FAIL step 4 threw {e.Message}"); }
            Sheriff.sheriff = null; Spy.spy = null; Armored.armored = null; Armored.isBrokenArmor = false;
            yield return new WaitForSeconds(0.5f);

            // 5. the kill button stage: with the hook alive it must not act (and must not break the armor)
            try {
                armoreds.Add(d[3].PlayerId); broken.Remove(d[3].PlayerId);
                bool blocked = MultiModifiers.BlockAtKillButton(d[3]);
                bool whole = !broken.Contains(d[3].PlayerId);
                Check("kill button stage idle while the hook runs", !blocked && whole, $"blocked {blocked}, whole {whole}");
            } catch (Exception e) { Log($"diag: FAIL step 5 threw {e.Message}"); }

            // tidy up
            foreach (var p in d.Take(4)) { armoreds.Remove(p.PlayerId); broken.Remove(p.PlayerId); }
            Sheriff.sheriff = keepSheriff; Spy.spy = keepSpy; Armored.armored = keepArmored;
            Armored.isBrokenArmor = keepBroken; Sheriff.spyCanDieToSheriff = keepSpyDies;
            Log("diag: all done");
        }
    }
}
