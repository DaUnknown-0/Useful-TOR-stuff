// Useful TOR Stuff - Copyright (C) 2026 DaUnknown-0
// Licensed under GPL-3.0-or-later. See LICENSE for details.
// Based on The Other Roles (https://github.com/TheOtherRolesAU/TheOtherRoles), GPL-3.0.

/*
 * DeathTimeHistory - how long each player survives a round, remembered across sessions.
 *
 * The export plugin already stamps every death with a wall-clock time, but only for the
 * external Python tracker, and only on the machine that runs it. This is the in-game half: a small
 * rolling history per player that the EarlyDeathShield reads to decide who keeps dying early.
 *
 * WHAT ONE ROUND CONTRIBUTES
 * One number per player: the SHARE of the round's gameplay time they survived before they died
 * (0.0 = killed right after the intro, 1.0 = alive at the end). A share and not
 * seconds, because rounds differ wildly in length: dying after two minutes of a three minute round
 * is a normal round, after two minutes of a fifteen minute round it is an early death.
 *
 * Gameplay time excludes meetings. The clock starts when the intro ends, pauses while a MeetingHud
 * or an ExileController exists and stops at game end - the same split the export draws
 * between "gameplaySeconds" and "meetingSeconds".
 *
 * WHICH DEATHS COUNT
 * Every death the player did not cause themselves (the user's rule, 2026-09-25): kills, correct
 * guesses, Bomber, Arsonist and Witch curse by somebody else, being voted out, and a Lover or Lawyer
 * dying along with their partner or client. Left out are the self-inflicted ones - a Sheriff or
 * Thief misfire, a failed guess, a bomb of one's own, a shift gone wrong (TOR names the victim as
 * their own killer for all of these) - plus disconnects and deaths without a known killer. A left
 * out round is skipped for that player entirely: counting it as "survived" would be as wrong as
 * counting it as "killed". (Until v1.4.9.1 being voted out was left out as well.)
 *
 * A player can own several GameHistory entries (TOR adds one per MurderPlayer, even on somebody
 * already exiled - seen 2026-09-25: an exile followed 12 s later by a "Kill" without a killer).
 * The FIRST entry is the actual death, so that one decides.
 *
 * GameHistory is read in an OnGameEnd PREFIX: TOR's own OnGameEnd postfix ends with
 * resetVariables(), which replaces the list (see project notes).
 * Its timestamps are DateTime.UtcNow, so this file keeps its own clock in UtcNow as well.
 *
 * WHO RECORDS
 * Every client records, not only the host: every client applies every murder and sees every
 * meeting, so the numbers agree, and whoever hosts next already has a history. Nothing is sent
 * over the network; the file stays on the machine that wrote it.
 *
 * Identity is PlayerIdentity.KeyOf (via NewcomerShield.CodeOf): the PUID first, then the friend code, then
 * "name:<PlayerName>". Older entries move to the PUID key when the player is seen (PlayerIdentity).
 *
 * The file also carries the host's per-player override for the shield, so a "never shield this
 * one" survives a restart like the numbers it overrides.
 */

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using HarmonyLib;
using TheOtherRoles;
using TheOtherRoles.CustomGameModes;
using UnityEngine;

namespace UsefulTORStuff {

    public static class DeathTimeHistory {

        // Rounds remembered per player. Twenty is long enough to average out a bad evening and
        // short enough that somebody who got better stops being "the one who dies early".
        public const int Window = 20;

        // Sessions (user, 2026-09-25): the numbers belong to one gaming evening.
        // - A session is alive while its newest round (any player) ended at most SessionGap ago.
        //   Then the rounds of the last MaxAge count; a restart or a lobby change in between keeps them.
        // - Once the newest round is older than SessionGap, the evening is over: the stats read as
        //   empty, and the next recorded round starts from zero (older rounds are dropped, the host
        //   overrides stay). Loading a file whose newest round is that old drops its rounds right away.
        public static readonly TimeSpan SessionGap = TimeSpan.FromMinutes(120);
        public static readonly TimeSpan MaxAge = TimeSpan.FromHours(24);
        private static DateTime newestRound = DateTime.MinValue;

        private static bool SessionOver() =>
            newestRound == DateTime.MinValue || DateTime.UtcNow - newestRound > SessionGap;

        private static int DropAllRounds() {
            int n = 0;
            foreach (var e in entries.Values) { n += e.Shares.Count; e.Shares.Clear(); }
            newestRound = DateTime.MinValue;
            return n;
        }

        // Rounds shorter than this say nothing about anybody (an instant sabotage win, a host who
        // ended the game from the lobby menu).
        private const double MinRoundSeconds = 30;

        public const int OverrideAuto = 0;
        public const int OverrideOn = 1;
        public const int OverrideOff = -1;

        // A forced shield can last up to this many meetings into the round (User 2026-10-02).
        public const int MaxForcedMeetings = 3;

        private sealed class Entry {
            public string Name = "";
            public int Override;
            public int ForcedMeetings = 1;   // only read while Override == OverrideOn
            public readonly List<Round> Shares = new List<Round>();
        }

        private struct Round {
            public float Share;
            public DateTime EndUtc;   // when the round ended
        }

        public struct Stat {
            public int Rounds;
            public float Mean;   // average survived share, 0..1; 0 when Rounds == 0
        }

        private static readonly Dictionary<string, Entry> entries = new Dictionary<string, Entry>();
        private static bool loaded;

        private static string FilePath =>
            Path.Combine(BepInEx.Paths.ConfigPath, "UTSDeathTimes.txt");

        // ---- queries (host side, for the shield and its lobby panel) ----

        public static Stat StatOf(string code) {
            EnsureLoaded();
            if (string.IsNullOrEmpty(code) || !entries.TryGetValue(code, out var e) || SessionOver()) return new Stat();
            DateTime cut = DateTime.UtcNow - MaxAge;
            var recent = e.Shares.Where(r => r.EndUtc >= cut).ToList();
            if (recent.Count == 0) return new Stat();
            return new Stat { Rounds = recent.Count, Mean = recent.Average(r => r.Share) };
        }

        public static int OverrideOf(string code) {
            EnsureLoaded();
            return !string.IsNullOrEmpty(code) && entries.TryGetValue(code, out var e) ? e.Override : OverrideAuto;
        }

        public static void SetOverride(string code, string name, int value) {
            if (string.IsNullOrEmpty(code)) return;
            EnsureLoaded();
            var e = GetOrAdd(code, name);
            if (e.Override == value) return;
            e.Override = value;
            Save();
        }

        /// <summary>Up to which meeting a FORCED shield lasts (1-3); 1 when never set.</summary>
        public static int ForcedMeetingsOf(string code) {
            EnsureLoaded();
            return !string.IsNullOrEmpty(code) && entries.TryGetValue(code, out var e) ? e.ForcedMeetings : 1;
        }

        public static void SetForcedMeetings(string code, string name, int meetings) {
            if (string.IsNullOrEmpty(code)) return;
            EnsureLoaded();
            var e = GetOrAdd(code, name);
            meetings = Mathf.Clamp(meetings, 1, MaxForcedMeetings);
            if (e.ForcedMeetings == meetings) return;
            e.ForcedMeetings = meetings;
            Save();
        }

        // PlayerIdentity: a player's older key (friend code, "name:") becomes his PUID key. Recorded under both
        // (possible when he played on two machines): rounds merged, the host's override kept where one exists.
        internal static bool RenameKey(string oldKey, string newKey) {
            EnsureLoaded();
            if (string.IsNullOrEmpty(oldKey) || !entries.TryGetValue(oldKey, out var old)) return false;
            entries.Remove(oldKey);
            if (!entries.TryGetValue(newKey, out var cur)) entries[newKey] = old;
            else {
                cur.Shares.AddRange(old.Shares);
                cur.Shares.Sort((x, y) => x.EndUtc.CompareTo(y.EndUtc));
                while (cur.Shares.Count > Window) cur.Shares.RemoveAt(0);
                if (cur.Override == OverrideAuto) { cur.Override = old.Override; cur.ForcedMeetings = old.ForcedMeetings; }
                if (string.IsNullOrEmpty(cur.Name)) cur.Name = old.Name;
            }
            Save();
            return true;
        }

        private static Entry GetOrAdd(string code, string name) {
            if (!entries.TryGetValue(code, out var e)) {
                e = new Entry();
                entries[code] = e;
            }
            // Keep the last seen name: on friend-code servers it is the only human-readable part.
            if (!string.IsNullOrEmpty(name)) e.Name = PlayerIdentity.NoControl(name);   // no tab or line break in the file
            return e;
        }

        // ---- persistence ----
        // One player per line: code, last name, override, then the rounds oldest first as
        // "share@unix seconds of the round end", then the forced shield's meetings (1-3). Tab separated (names cannot contain tabs after the
        // Replace above, codes never do). Files from v1.4.10 and older hold bare shares without a time;
        // those get the file's last write time, which is when their newest round was saved.

        private static void EnsureLoaded() {
            if (loaded) return;
            loaded = true;
            try {
                if (!File.Exists(FilePath)) return;
                int n = 0, dropped = 0;
                DateTime legacyTime = File.GetLastWriteTimeUtc(FilePath);
                DateTime cut = DateTime.UtcNow - MaxAge;
                foreach (var line in File.ReadAllLines(FilePath)) {
                    var parts = line.Split('\t');
                    if (parts.Length < 3 || string.IsNullOrEmpty(parts[0])) continue;
                    var e = GetOrAdd(parts[0], parts[1]);
                    int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out e.Override);
                    if (e.Override < OverrideOff || e.Override > OverrideOn) e.Override = OverrideAuto;
                    if (parts.Length > 3 && parts[3].Length > 0) {
                        foreach (var s in parts[3].Split(',')) {
                            var bits = s.Split('@');
                            if (!float.TryParse(bits[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float f)) continue;
                            DateTime at = legacyTime;
                            if (bits.Length > 1 && long.TryParse(bits[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long unix))
                                at = DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime;
                            if (at < cut) { dropped++; continue; }
                            e.Shares.Add(new Round { Share = Mathf.Clamp01(f), EndUtc = at });
                            if (at > newestRound) newestRound = at;
                        }
                        while (e.Shares.Count > Window) e.Shares.RemoveAt(0);
                    }
                    // fifth column (since 2026-10-02): meetings of a forced shield; older files have none
                    if (parts.Length > 4 && int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out int fm))
                        e.ForcedMeetings = Mathf.Clamp(fm, 1, MaxForcedMeetings);
                    n++;
                }
                string session = "";
                if (newestRound != DateTime.MinValue && SessionOver()) {
                    session = $", last round {(DateTime.UtcNow - newestRound).TotalMinutes:F0} min ago - new session, "
                        + $"{DropAllRounds()} round(s) dropped";
                } else if (newestRound != DateTime.MinValue) {
                    session = $", session continues (last round {(DateTime.UtcNow - newestRound).TotalMinutes:F0} min ago)";
                }
                UsefulTORStuffPlugin.Logger?.LogInfo(
                    $"[DeathTimeHistory] loaded {n} player(s), {dropped} round(s) older than 24 h left out{session}.");
            } catch (Exception e) {
                UsefulTORStuffPlugin.Logger?.LogWarning($"[DeathTimeHistory] load failed: {e.Message}");
            }
        }

        private static void Save() {
            try {
                var lines = new List<string>(entries.Count);
                foreach (var kv in entries) {
                    string shares = string.Join(",",
                        kv.Value.Shares.Select(r => r.Share.ToString("0.###", CultureInfo.InvariantCulture) + "@"
                            + new DateTimeOffset(r.EndUtc).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)));
                    lines.Add($"{PlayerIdentity.NoControl(kv.Key)}\t{kv.Value.Name}\t{kv.Value.Override.ToString(CultureInfo.InvariantCulture)}\t{shares}"
                              + $"\t{kv.Value.ForcedMeetings.ToString(CultureInfo.InvariantCulture)}");
                }
                // tmp + move: a crash mid-write must not cost the whole history.
                string tmp = FilePath + ".tmp";
                File.WriteAllLines(tmp, lines);
                File.Move(tmp, FilePath, true);
            } catch (Exception e) {
                UsefulTORStuffPlugin.Logger?.LogWarning($"[DeathTimeHistory] save failed: {e.Message}");
            }
        }

        // ====================================================================
        // The round clock. Driven every frame from EarlyDeathShieldUI.Update - a MonoBehaviour on the
        // plugin's own GameObject, for the reason NewcomerShield's header gives: no foreign patch
        // that throws can skip it.
        // ====================================================================

        private sealed class Participant {
            public string Code;
            public string Name;
            public int MeetingsSurvived;   // for SessionStats: alive when a meeting (incl. its exile) ended
        }

        private static DateTime? roundStart;
        private static readonly List<DateTime[]> meetings = new List<DateTime[]>();   // [start, end]
        private static DateTime? meetingOpen;
        private static readonly Dictionary<byte, Participant> participants = new Dictionary<byte, Participant>();

        private static bool roundSeen;
        private static float roundSeenAt;
        private static bool introOverSeen;
        private static DateTime introOverAt;
        private const float IntroFallbackSeconds = 10f;

        public static void Tick() {
            try {
                var client = AmongUsClient.Instance;
                bool inRound = client != null && Fast.ShipUp && client.IsGameStarted;
                if (!inRound) {
                    // Only mark the round as left. The clock itself must survive: the game state flips to
                    // Ended BEFORE OnGameEnd runs, and clearing roundStart here made FinishRound bail out
                    // silently - not one round was ever recorded (playtest 2026-09-25, 6 players, Polus).
                    // The next round start clears it instead.
                    if (roundSeen) {
                        roundSeen = false;
                        UsefulTORStuffPlugin.Logger?.LogInfo(
                            $"[DeathTimeHistory] round left (state {client?.GameState}, clock {(roundStart != null ? "running" : "not started")}).");
                    }
                    return;
                }

                if (!roundSeen) {
                    ResetRound();
                    roundSeen = true;
                    roundSeenAt = Time.realtimeSinceStartup;
                }

                if (roundStart == null) {
                    if (introOverSeen) StartRound(introOverAt);
                    else if (Time.realtimeSinceStartup - roundSeenAt >= IntroFallbackSeconds) StartRound(DateTime.UtcNow);
                    return;
                }

                bool meetingRunning = Fast.MeetingUp || Fast.ExileUp;
                if (meetingRunning && meetingOpen == null) {
                    meetingOpen = DateTime.UtcNow;
                } else if (!meetingRunning && meetingOpen != null) {
                    meetings.Add(new[] { meetingOpen.Value, DateTime.UtcNow });
                    meetingOpen = null;
                    CountMeetingSurvivors();
                }
            } catch { }
        }

        private static void StartRound(DateTime at) {
            roundStart = at;
            participants.Clear();
            foreach (var p in PlayerControl.AllPlayerControls.ToArray()) {
                if (p == null || p.Data == null || p.Data.IsDead || p.Data.Disconnected) continue;
                string code = NewcomerShield.CodeOf(p);
                if (string.IsNullOrEmpty(code)) continue;
                participants[p.PlayerId] = new Participant { Code = code, Name = p.Data.PlayerName };
            }
            UsefulTORStuffPlugin.Logger?.LogInfo(
                $"[DeathTimeHistory] round clock started ({(introOverSeen ? "intro end" : "fallback")}), {participants.Count} participant(s).");
        }

        // A meeting counts as survived for everyone still alive once it is over, the exile included:
        // whoever was voted out is dead by then.
        private static void CountMeetingSurvivors() {
            foreach (var kv in participants) {
                var p = Fast.ById(kv.Key);
                if (p != null && p.Data != null && !p.Data.IsDead && !p.Data.Disconnected) kv.Value.MeetingsSurvived++;
            }
        }

        private static void ResetRound() {
            roundSeen = false;
            introOverSeen = false;
            roundStart = null;
            meetingOpen = null;
            meetings.Clear();
            participants.Clear();
        }

        // Gameplay seconds between the round start and `t`: wall time minus every meeting overlap.
        private static double GameplayAt(DateTime t) {
            if (roundStart == null) return 0;
            DateTime start = roundStart.Value;
            if (t <= start) return 0;
            double total = (t - start).TotalSeconds;
            foreach (var m in meetings) total -= Overlap(start, t, m[0], m[1]);
            if (meetingOpen != null) total -= Overlap(start, t, meetingOpen.Value, t);
            return Math.Max(0, total);
        }

        private static double Overlap(DateTime a0, DateTime a1, DateTime b0, DateTime b1) {
            DateTime s = a0 > b0 ? a0 : b0;
            DateTime e = a1 < b1 ? a1 : b1;
            return e > s ? (e - s).TotalSeconds : 0;
        }

        [HarmonyPatch(typeof(IntroCutscene), nameof(IntroCutscene.OnDestroy))]
        static class IntroOverMarkerPatch {
            [HarmonyPriority(Priority.First)]
            public static void Prefix() {
                if (introOverSeen) return;
                introOverSeen = true;
                introOverAt = DateTime.UtcNow;
            }
        }

        // ====================================================================
        // Round end: turn TOR's death list into one share per participant
        // ====================================================================

        private static System.Reflection.FieldInfo fiDeadPlayers;
        private static bool deadPlayersResolved;

        // GameHistory is internal to TOR; DeadPlayer itself is public, so the list casts cleanly
        // (Pelican.cs in Unknown's Collection reads it the same way).
        internal static List<DeadPlayer> TorDeadPlayers() {
            try {
                if (!deadPlayersResolved) {
                    deadPlayersResolved = true;
                    fiDeadPlayers = typeof(CustomOption).Assembly.GetType("TheOtherRoles.GameHistory")
                        ?.GetField("deadPlayers", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                    if (fiDeadPlayers == null)
                        UsefulTORStuffPlugin.Logger?.LogWarning(
                            "[DeathTimeHistory] GameHistory.deadPlayers not found - death times are not recorded.");
                }
                return fiDeadPlayers?.GetValue(null) as List<DeadPlayer>;
            } catch { return null; }
        }

        private static bool CountsAsDeath(DeadPlayer dp) {
            if (dp.player == null) return false;
            switch (dp.deathReason) {
                // No killer by nature (TOR records exiles with none), never self-inflicted.
                case DeadPlayer.CustomDeathReason.Exile:
                    return true;
                // Dying with the partner or client: TOR records the suicide with the victim as killer
                // (or a Guesser), but the cause lies with whoever got the partner killed or voted out.
                case DeadPlayer.CustomDeathReason.LoverSuicide:
                case DeadPlayer.CustomDeathReason.LawyerSuicide:
                    return true;
                case DeadPlayer.CustomDeathReason.Kill:
                case DeadPlayer.CustomDeathReason.Guess:
                case DeadPlayer.CustomDeathReason.Bomb:
                case DeadPlayer.CustomDeathReason.Arson:
                case DeadPlayer.CustomDeathReason.WitchExile:
                    // Sheriff/Thief misfire, failed guess, own bomb: the victim is their own killer.
                    // No killer at all: nothing reliable to say.
                    return dp.killerIfExisting != null && dp.killerIfExisting.PlayerId != dp.player.PlayerId;
                default:
                    return false;   // Shift gone wrong (self-inflicted), Disconnect
            }
        }

        [HarmonyPatch(typeof(AmongUsClient), nameof(AmongUsClient.OnGameEnd))]
        static class GameEndPatch {
            [HarmonyPriority(Priority.First)]
            public static void Prefix() {
                try { FinishRound(); }
                catch (Exception e) { UsefulTORStuffPlugin.Logger?.LogError($"[DeathTimeHistory] round end failed: {e}"); }
            }
        }

        private static void FinishRound() {
            if (roundStart == null || participants.Count == 0) {
                UsefulTORStuffPlugin.Logger?.LogInfo(
                    $"[DeathTimeHistory] round not recorded: clock {(roundStart != null ? "running" : "not started")}, {participants.Count} participant(s).");
                return;
            }
            if (HideNSeek.isHideNSeekGM || AntiStartKill.IsPropHuntGM()) return;   // deaths are the game there

            DateTime end = DateTime.UtcNow;
            double length = GameplayAt(end);
            if (length < MinRoundSeconds) {
                UsefulTORStuffPlugin.Logger?.LogInfo(
                    $"[DeathTimeHistory] round too short ({length:F0}s gameplay) - not recorded.");
                roundStart = null;
                return;
            }

            var deaths = new Dictionary<byte, DeadPlayer>();
            var list = TorDeadPlayers();
            if (list != null)
                foreach (var dp in list)
                    if (dp?.player != null && !deaths.ContainsKey(dp.player.PlayerId)) deaths[dp.player.PlayerId] = dp;

            EnsureLoaded();
            // Judged at the round's START: 110 min in the lobby plus a 15 min round is still the same evening.
            if (newestRound != DateTime.MinValue && roundStart.Value - newestRound > SessionGap) {
                int gone = DropAllRounds();
                UsefulTORStuffPlugin.Logger?.LogInfo(
                    $"[DeathTimeHistory] no round for over {SessionGap.TotalMinutes:F0} min - new session, {gone} old round(s) dropped.");
            }
            int killed = 0, survived = 0, skipped = 0;
            foreach (var kv in participants) {
                float share;
                if (deaths.TryGetValue(kv.Key, out var dp)) {
                    if (!CountsAsDeath(dp)) { skipped++; continue; }
                    share = (float)Math.Clamp(GameplayAt(dp.timeOfDeath) / length, 0.0, 1.0);
                    killed++;
                } else {
                    var p = Helpers.playerById(kv.Key);
                    // Dead without a TOR entry (a revive undone, a foreign mod's kill) or gone:
                    // nothing reliable to say about this round.
                    if (p == null || p.Data == null || p.Data.Disconnected || p.Data.IsDead) { skipped++; continue; }
                    share = 1f;
                    survived++;
                }
                var e = GetOrAdd(kv.Value.Code, kv.Value.Name);
                e.Shares.Add(new Round { Share = share, EndUtc = end });
                while (e.Shares.Count > Window) e.Shares.RemoveAt(0);
            }
            newestRound = end;   // a played round keeps the session alive even if everybody was left out
            Save();
            CaptureForSessionStats(deaths, length, end);
            roundStart = null;   // one record per round, even if OnGameEnd fires twice

            UsefulTORStuffPlugin.Logger?.LogInfo(
                $"[DeathTimeHistory] round recorded ({length:F0}s gameplay): {killed} died, "
                + $"{survived} survived, {skipped} left out.");
        }

        // The map from the ship (the options name the lobby's map, which a random-map setting overrides).
        // Maps of Unknown's Atlas stand in the Skeld's ship: id -1 and the name Atlas gives. Submerged: id -1, the
        // ship object's name.
        private static (int, string) MapNow() {
            try {
                var ship = ShipStatus.Instance;
                if (ship == null) return (-1, "");
                string atlas = ActiveMap.Name;
                if (atlas != null) return (-1, atlas);
                string cls = "";
                try { cls = ship.GetIl2CppType().Name; } catch { }
                switch (cls) {
                    case "SkeldShipStatus": return ship.transform.localScale.x < 0f ? (3, "dlekS") : (0, "The Skeld");
                    case "MiraShipStatus": return (1, "MIRA HQ");
                    case "PolusShipStatus": return (2, "Polus");
                    case "AirshipStatus": return (4, "Airship");
                    case "FungleShipStatus": return (5, "The Fungle");
                }
                string n = ship.gameObject.name.Replace("(Clone)", "").Trim();
                return (-1, n.Length > 0 ? n : cls);
            } catch { return (-1, ""); }
        }

        // The wider round record for SessionStats: every participant, self-inflicted deaths included,
        // plus role, team and kills. Read here because this prefix is the last moment TOR's role statics
        // and GameHistory are intact; the winners are only known later (SessionStats finishes the round
        // when the end screen is set up).
        private static void CaptureForSessionStats(Dictionary<byte, DeadPlayer> deaths, double length, DateTime end) {
            try {
                var entries = new List<SessionStats.RoundEntry>();
                foreach (var kv in participants) {
                    var p = Helpers.playerById(kv.Key);
                    if (p == null || p.Data == null) continue;
                    var e = new SessionStats.RoundEntry {
                        Code = kv.Value.Code, Name = kv.Value.Name,
                        Meetings = kv.Value.MeetingsSurvived, Reason = SessionStats.ReasonSurvived, Share = 1f
                    };
                    var (team, role) = TeamAndRole(p);
                    e.Team = team; e.Role = role;
                    foreach (var dp in deaths.Values)
                        if (dp.killerIfExisting != null && dp.killerIfExisting.PlayerId == kv.Key
                            && dp.player.PlayerId != kv.Key && SessionStats.IsKillReason(dp.deathReason)) e.Kills++;
                    if (deaths.TryGetValue(kv.Key, out var mine)) {
                        e.Reason = (int)mine.deathReason;
                        if (mine.killerIfExisting != null) {
                            e.KillerCode = mine.killerIfExisting.PlayerId == kv.Key
                                ? kv.Value.Code
                                : participants.TryGetValue(mine.killerIfExisting.PlayerId, out var kp) ? kp.Code
                                : NewcomerShield.CodeOf(mine.killerIfExisting) ?? "";
                        }
                        e.Share = mine.deathReason == DeadPlayer.CustomDeathReason.Disconnect
                            ? -1f : (float)Math.Clamp(GameplayAt(mine.timeOfDeath) / length, 0.0, 1.0);
                        if (mine.deathReason != DeadPlayer.CustomDeathReason.Disconnect)
                            e.DeathSeconds = (float)Math.Clamp(GameplayAt(mine.timeOfDeath), 0.0, length);
                    } else if (p.Data.Disconnected) {
                        e.Reason = (int)DeadPlayer.CustomDeathReason.Disconnect;
                        e.Share = -1f;
                    }
                    entries.Add(e);
                }
                var (mapId, mapName) = MapNow();
                SessionStats.RoundCaptured(entries, roundStart ?? end, end, (float)length, mapId, mapName);
            } catch (Exception e) {
                UsefulTORStuffPlugin.Logger?.LogWarning($"[SessionStats] round capture failed: {e.Message}");
            }
        }

        // Main role (modifiers left out) and its team: 0 crew, 1 impostor, 2 neutral. Unknown's Collection
        // slips its roles into getRoleInfoForPlayer, so they come out right as well.
        private static (byte Team, string Role) TeamAndRole(PlayerControl p) {
            try {
                var info = RoleInfo.getRoleInfoForPlayer(p, false)?.FirstOrDefault(i => i != null && !i.isModifier);
                if (info != null)
                    return (info.isImpostor ? (byte)1 : info.isNeutral ? (byte)2 : (byte)0, info.name ?? "?");
            } catch { }
            bool imp = p.Data?.Role != null && p.Data.Role.IsImpostor;
            return (imp ? (byte)1 : (byte)0, imp ? "Impostor" : "Crewmate");
        }
    }
}
