// Forgotten Fixes - Copyright (C) 2026 DaUnknown-0
// Licensed under GPL-3.0-or-later. See LICENSE for details.
// Copy of a file shared by several mods: change the original (Shared/DownloadBoard.cs), not this one.

/*
 * DownloadBoard - one table of running downloads for all mods (AppDomain "TORMods.Downloads"), so one line in the main
 * menu and the lobby can say how far they are. Forgotten Fixes draws that line.
 *
 *   DownloadBoard.Report("Unknown's Halloween", doneBytes, totalBytes)   any thread, as often as it likes
 *   DownloadBoard.Done("Unknown's Halloween")                            finished or given up: the entry goes away
 * Only downloads the player waits for belong here, not files that are fetched quietly for later rounds.
 */

using System;
using System.Collections.Concurrent;

namespace UsefulTORStuff
{
    internal static class DownloadBoard
    {
        private const string Key = "TORMods.Downloads";
        private static ConcurrentDictionary<string, long[]> table;

        /// <summary>Mod name to { bytes done, bytes in total }. The arrays are replaced, never changed.</summary>
        public static ConcurrentDictionary<string, long[]> Table
        {
            get
            {
                if (table != null) return table;
                var domain = AppDomain.CurrentDomain;
                lock (domain)
                {
                    var t = domain.GetData(Key) as ConcurrentDictionary<string, long[]>;
                    if (t == null) domain.SetData(Key, t = new ConcurrentDictionary<string, long[]>());
                    return table = t;
                }
            }
        }

        public static void Report(string mod, long done, long total) => Table[mod] = new[] { done, total };

        public static void Done(string mod) => Table.TryRemove(mod, out _);
    }
}
