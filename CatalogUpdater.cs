// Useful TOR Stuff - Copyright (C) 2026 DaUnknown-0
// Licensed under GPL-3.0-or-later. See LICENSE for details.

/*
 * CatalogUpdater - updates for installed mods that have no updater of their own (Smokescreen up to 1.0.1.4).
 *
 * It runs the same UpdaterCore the other mods run themselves, so such a mod behaves like all others: counted and updated in
 * the Mod Manager, named in the collected announcement, and with the Mod Manager off a button of its own in the main menu.
 * ModManagerRegistry decides per mod: when the updater type exists in the installed version, that one does the work and
 * nothing is started here. So there are never two for one mod.
 */

using System.Collections.Generic;
using UnityEngine;

namespace UsefulTORStuff {
    internal static class CatalogUpdater {
        private static readonly Dictionary<string, UpdaterCore> running = new Dictionary<string, UpdaterCore>();

        /// <summary>Starts the release check for every installed mod that needs one from here.</summary>
        public static void StartAll() {
            foreach (var mod in ModManagerRegistry.GetAllMods())
                if (mod.NeedsCatalogUpdater) For(mod);
        }

        /// <summary>Hands the mod's callbacks in the Mod Manager to its updater in here.</summary>
        public static void Connect(ModInfo mod) {
            mod.NeedsCatalogUpdater = true;
            mod.HasUpdate = () => For(mod)?.HasUpdate ?? false;
            mod.TriggerUpdate = () => For(mod)?.InstallUpdate();
            mod.GetUpdateState = () => For(mod)?.State ?? 0;
            mod.GetUpdateProgress = () => For(mod)?.Progress ?? 0f;
            mod.GetCheckCompleted = () => For(mod)?.CheckCompleted ?? false;
            mod.TriggerCheck = () => For(mod)?.Check();
            mod.GetReleaseNotes = () => For(mod)?.ReleaseNotes;
            mod.HasChannelRelease = stable => For(mod)?.HasChannelRelease(stable) ?? false;
            mod.TriggerChannelSwitch = stable => For(mod)?.InstallChannel(stable);
            mod.ReleasesLoaded = () => For(mod)?.ReleasesLoaded ?? true;
        }

        private static UpdaterCore For(ModInfo mod) {
            if (running.TryGetValue(mod.Guid, out var core)) return core;
            var host = UsefulTORStuffUpdater.Instance;
            var entry = UTSModCatalog.ByGuid(mod.Guid);
            if (host == null || entry == null || !mod.RuntimeEnabled || mod.Version == null) return null;
            running[mod.Guid] = core = new UpdaterCore(host, new UpdaterSetup {
                Owner = entry.RepositoryOwner, Repo = entry.RepositoryName, Dll = entry.AssetName, Name = entry.DisplayName, Running = mod.Version,
                Log = UsefulTORStuffPlugin.Logger, Color = Color.Lerp(mod.ButtonColor, Color.white, 0.5f),   // Smokescreen's grey is hard to read on the button
                ButtonX = 0.629f, ButtonHeight = 0.124f, AnnouncementNumber = 6978,   // Smokescreen's place and number
                Translate = (what, args) => UsefulTORStuffUpdater.Translate(entry.DisplayName, what, args),
                TargetPath = () => entry.WriteTargetPath,
                Installed = AuditFixD_PluginInstall.Remember
            });
            UsefulTORStuffPlugin.Logger?.LogInfo($"[Updater] {entry.DisplayName} {mod.Version} has no updater of its own, looking for updates from here.");
            core.Start();
            return core;
        }
    }
}
