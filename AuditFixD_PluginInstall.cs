using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading.Tasks;

namespace UsefulTORStuff {
    // Audit 16.11. UTS-3-06/07/08, TOR-038: welche Fassung einer Mod für den nächsten Start bereitliegt. Der Austausch der
    // Datei selbst steht seit dem 26.12.2026 in PluginDownload.cs, für alle Mods gemeinsam.
    internal static class AuditFixD_PluginInstall {
        private static readonly ConcurrentDictionary<string, Version> prepared = new(StringComparer.OrdinalIgnoreCase);

        internal static Version PreparedVersion(string path, Version fallback) =>
            prepared.TryGetValue(Path.GetFullPath(path), out var v) ? v : fallback;

        /// <summary>Nach jedem gelungenen Austausch: neue Fassung merken, vorgemerktes Löschen dieser DLL aufheben.</summary>
        internal static void Remember(string path, Version version) {
            path = Path.GetFullPath(path);
            prepared[path] = version;
            ModManagerDelete.CancelPending(path);
        }

        /// <summary>Für Dateien, die nicht über PluginDownload geladen wurden (TOR selbst).</summary>
        internal static Task Install(string path, byte[] bytes, string assemblyName, Version version) => Task.Run(() => {
            PluginDownload.Install(path, bytes, assemblyName);
            Remember(path, version);
        });
    }
}
