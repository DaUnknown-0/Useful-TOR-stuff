// Forgotten Fixes - Copyright (C) 2026 DaUnknown-0
// Licensed under GPL-3.0-or-later. See LICENSE for details.
// Copy of a file shared by several mods: change the original (Shared/RoundLog.cs), not this one.

/*
 * RoundLog - log lines that would tell something secret (who has which role, who just died, what the scanner showed)
 * wait until the round is over. During a round the console or the log file must not answer such questions.
 *
 *   RoundLog.Info(logger, text)      outside a round: written at once. In a round: kept, with its time.
 *   RoundLog.Flush()                 writes what was kept. Call it where the mod handles the end of a round; the next
 *                                    Info outside a round does it as well.
 * Freeplay counts as "outside a round": nobody else plays, and the tests read the log.
 */

using System;
using System.Collections.Generic;
using BepInEx.Logging;

namespace UsefulTORStuff
{
    internal static class RoundLog
    {
        private const int Limit = 3000;
        private static readonly List<(ManualLogSource log, string text)> kept = new List<(ManualLogSource, string)>();
        private static int dropped;

        public static void Info(ManualLogSource log, string text)
        {
            if (log == null) return;
            if (!InRound) { Flush(); log.LogInfo(text); return; }
            lock (kept)
            {
                if (kept.Count >= Limit) { dropped++; return; }
                kept.Add((log, $"({DateTime.Now:HH:mm:ss}) {text}"));
            }
        }

        public static void Flush()
        {
            (ManualLogSource log, string text)[] lines;
            int lost;
            lock (kept)
            {
                if (kept.Count == 0) return;
                lines = kept.ToArray();
                lost = dropped;
                kept.Clear();
                dropped = 0;
            }
            foreach (var (log, text) in lines) log.LogInfo(text);
            if (lost > 0) lines[0].log.LogInfo($"({lost} more lines of the last round were not kept)");
        }

        private static bool InRound
        {
            get
            {
                try
                {
                    var client = AmongUsClient.Instance;
                    return client != null && client.NetworkMode != NetworkModes.FreePlay
                        && client.GameState == InnerNet.InnerNetClient.GameStates.Started;
                }
                catch { return false; }
            }
        }
    }
}
