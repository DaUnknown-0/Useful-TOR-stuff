// Useful TOR Stuff - Copyright (C) 2026 DaUnknown-0
// Licensed under GPL-3.0-or-later. See LICENSE for details.

/*
 * The updater of this mod. Check, download, installation and the button in the main menu are in ModUpdater.cs, the file all
 * mods share. The names in here are looked up by reflection (see there) and stay as they are.
 *
 * With the Mod Manager on, no mod announces its own update; this one shows ONE announcement with all mods that have one.
 */

using System;
using System.Collections;
using System.Collections.Generic;
using BepInEx.Unity.IL2CPP.Utils;
using Il2CppInterop.Runtime.Attributes;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace UsefulTORStuff {
    public class UsefulTORStuffUpdater : MonoBehaviour {
        public const string RepositoryOwner = "DaUnknown-0";
        public const string RepositoryName = "Useful-TOR-stuff";
        public const string PluginAssetName = "UsefulTORStuff.dll";

        public static UsefulTORStuffUpdater Instance { get; private set; }

        public UsefulTORStuffUpdater(IntPtr ptr) : base(ptr) { }

        private UpdaterCore core;
        private bool consolidatedShown;

        public void Awake() {
            if (Instance) Destroy(Instance);
            Instance = this;
            core = new UpdaterCore(this, new UpdaterSetup {
                Repo = RepositoryName, Dll = PluginAssetName, Name = UsefulTORStuffPlugin.PluginName, Running = UsefulTORStuffPlugin.Version,
                Log = UsefulTORStuffPlugin.Logger, Color = Color.green, ButtonHeight = 0.39f, AnnouncementNumber = 6973,
                // after the announcements of all other mods
                AnnouncementDelay = 2f, AnnouncementSettle = 0.6f,
                Translate = (what, args) => Translate(UsefulTORStuffPlugin.PluginName, what, args),
                TargetPath = () => UTSModCatalog.ByGuid(UsefulTORStuffPlugin.PluginGuid).WriteTargetPath,
                Installed = AuditFixD_PluginInstall.Remember,
                RustTold = RustNotice.Show
            });
        }

        public void Start() {
            core.Start();
            CatalogUpdater.StartAll();
            SceneManager.add_sceneLoaded((Action<Scene, LoadSceneMode>)((scene, _) => {
                if (scene.name != "MainMenu") return;
                CatalogUpdater.StartAll();
                if (consolidatedShown || !ModManagerRegistry.IsModManagerEnabled()) return;
                consolidatedShown = true;
                this.StartCoroutine(CoShowConsolidatedUpdateAnnouncement());
            }));
        }

        // ---- the contract with the Mod Manager (reflection, also from older versions of this mod) ----
        [HideFromIl2Cpp] public bool HasUpdate() => core.HasUpdate;
        [HideFromIl2Cpp] public void TriggerUpdateFromManager() => core.InstallUpdate();
        [HideFromIl2Cpp] public int GetUpdateState() => core.State;
        [HideFromIl2Cpp] public float GetUpdateProgress() => core.Progress;
        [HideFromIl2Cpp] public bool GetCheckCompleted() => core.CheckCompleted;
        [HideFromIl2Cpp] public void TriggerCheckFromManager() => core.Check();
        [HideFromIl2Cpp] public string GetReleaseNotes() => core.ReleaseNotes;
        [HideFromIl2Cpp] public bool HasChannelRelease(bool stable) => core.HasChannelRelease(stable);
        [HideFromIl2Cpp] public void TriggerChannelSwitch(bool stable) => core.InstallChannel(stable);
        [HideFromIl2Cpp] public bool ReleasesLoaded() => core.ReleasesLoaded;

        /// <summary>The updater's texts in the player's language, for any mod: they are written for this one and name it in full.</summary>
        [HideFromIl2Cpp]
        internal static string Translate(string mod, UpdaterText what, object[] args) {
            string text = what switch {
                UpdaterText.Updating => UTSLocalization.Tr("uts.updater.updating_wait"),
                UpdaterText.Downloading => UTSLocalization.Tr("uts.updater.downloading_progress", args),
                UpdaterText.Copying => UTSLocalization.Tr("uts.updater.download_complete"),
                UpdaterText.Done => UTSLocalization.Tr("uts.updater.update_success"),
                UpdaterText.Failed => UTSLocalization.Tr("uts.updater.update_failed"),
                UpdaterText.Button => UTSLocalization.Tr("uts.updater.button_label"),
                // the release notes may mention this mod, so only the frame is renamed
                UpdaterText.Announcement => UTSLocalization.Tr("uts.updater.announcement_new_update", args[0], "\u0001"),
                UpdaterText.ShortTitle => UTSLocalization.Tr("uts.updater.announcement_short_title"),
                _ => UTSLocalization.Tr("uts.updater.announcement_default_title")
            };
            if (mod != UsefulTORStuffPlugin.PluginName)
                text = text.Replace("TOR - Forgotten Fixes", mod).Replace("TOR - FORGOTTEN FIXES", mod.ToUpperInvariant());
            return what == UpdaterText.Announcement ? text.Replace("\u0001", args[1] as string) : text;
        }

        // With the Mod Manager on: one announcement with every mod that has an update.
        [HideFromIl2Cpp]
        private IEnumerator CoShowConsolidatedUpdateAnnouncement() {
            var mods = ModManagerRegistry.GetAllMods();

            // until every running mod has finished its release check, 20 seconds at most
            for (float left = 20f; left > 0f; left -= 0.25f) {
                bool allDone = true;
                foreach (var m in mods) {
                    if (!m.RuntimeEnabled) continue;   // switched off: no check to wait for
                    bool done = false;
                    try { done = m.GetCheckCompleted?.Invoke() ?? true; } catch { }
                    if (!done) { allDone = false; break; }
                }
                if (allDone) break;
                yield return new WaitForSeconds(0.25f);
            }

            var names = new List<string>();
            foreach (var m in mods) {
                bool has = false;
                try { has = m.RuntimeEnabled && (m.HasUpdate?.Invoke() ?? false); } catch { }
                if (has) names.Add(UTSLocalization.Tr("uts.updater.mod_list_line", m.Name, m.Version));
            }
            if (names.Count == 0) yield break;

            // A singular and a plural sentence where the language has them, the old form with a suffix otherwise.
            string key = names.Count == 1 ? "uts.updater.consolidated_announcement_one" : "uts.updater.consolidated_announcement_many";
            string announcement = UTSLocalization.ActiveHas(key)
                ? UTSLocalization.Tr(key, string.Join("\n", names))
                : UTSLocalization.Tr("uts.updater.consolidated_announcement", names.Count == 1 ? "" : "s", string.Join("\n", names));
            yield return this.StartCoroutine(core.CoAnnounce(announcement,
                UTSLocalization.Tr("uts.updater.consolidated_short_title"), UTSLocalization.Tr("uts.updater.consolidated_title")));
        }
    }
}
