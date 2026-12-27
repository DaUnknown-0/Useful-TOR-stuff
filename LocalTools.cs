// Useful TOR Stuff - Copyright (C) 2026 DaUnknown-0
// Licensed under GPL-3.0-or-later. See LICENSE for details.

/*
 * LocalTools - a host may run tools of their own beside the published mods. They are in no catalog, so the mod sync never
 * counts them as missing, and an error of theirs gets its own card. Only fingerprints (FNV-1a) of their names stand here.
 */
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using BepInEx.Unity.IL2CPP;

namespace UsefulTORStuff {
    internal static class LocalTools {
        private static readonly HashSet<ulong> Plugins = new HashSet<ulong> {
            0x75fc8b77bacc4a91, 0xed1e3b88904275ce, 0xb4f21f5b2be4243b, 0xe1c10be30d07e956, 0x9b1933763fe1bd9b,
        };
        private static readonly HashSet<ulong> Namespaces = new HashSet<ulong> { 0x38fe9ce6ca0afc4b, 0x3219aeaa23238d21, 0x2220437fdb196bf7 };
        private static readonly Regex Word = new Regex(@"[A-Za-z_]\w*", RegexOptions.CultureInvariant);

        internal static bool IsPlugin(string guid) => Plugins.Contains(Fingerprint(guid));

        /// <summary>The first word of the text that is the namespace of such a tool, otherwise null.</summary>
        internal static string NamespaceIn(string text) => Word.Matches(text).Select(m => m.Value).FirstOrDefault(w => Namespaces.Contains(Fingerprint(w)));

        /// <summary>Autotest: the types of these tools that can open their panel by themselves.</summary>
        internal static IEnumerable<string> Panels() => IL2CPPChainloader.Instance.Plugins.Values
            .Where(p => IsPlugin(p.Metadata.GUID) && p.Instance != null).SelectMany(p => p.Instance.GetType().Assembly.GetTypes())
            .Where(t => t.GetMethod("DiagToggle", BindingFlags.Public | BindingFlags.Static) != null).Select(t => t.AssemblyQualifiedName);

        private static ulong Fingerprint(string s) {
            ulong h = 0xcbf29ce484222325;
            foreach (byte b in Encoding.UTF8.GetBytes(s)) h = unchecked((h ^ b) * 0x100000001b3);
            return h;
        }
    }
}
