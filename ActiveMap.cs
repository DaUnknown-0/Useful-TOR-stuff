// Useful TOR Stuff - Copyright (C) 2026 DaUnknown-0
// Licensed under GPL-3.0-or-later. See LICENSE for details.

/*
 * ActiveMap - which map of Unknown's Atlas stands right now (F02).
 *
 * Every Atlas map is built into the Skeld: its ship is a SkeldShipStatus, so asking the ship answers "The Skeld" for
 * all of them. Atlas publishes the truth while such a map stands (AppDomain, no reference between the mods):
 *   "UnknownsAtlas.ActiveMap"      the key, "museum" (null without an Atlas map)
 *   "UnknownsAtlas.ActiveMapName"  the name to show, "Vesper Museum" (newer versions only)
 * The ship's prefab index is another matter: RoundReplay keeps the Skeld's bundle for the copy of an Atlas map.
 */

using System;

namespace UsefulTORStuff {
    internal static class ActiveMap {
        /// <summary>The key of the standing Atlas map, null on every other map.</summary>
        internal static string Key => Text("UnknownsAtlas.ActiveMap");

        /// <summary>The name of the standing Atlas map, null on every other map.</summary>
        internal static string Name {
            get {
                string key = Key;
                return key == null ? null : Text("UnknownsAtlas.ActiveMapName") ?? FeedbackText.MapName(key.ToLowerInvariant());
            }
        }

        private static string Text(string entry) {
            try { return AppDomain.CurrentDomain.GetData(entry) is string s && s.Length > 0 ? s : null; }
            catch { return null; }
        }
    }
}
