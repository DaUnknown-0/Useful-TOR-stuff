// Forgotten Fixes - Copyright (C) 2026 DaUnknown-0
// Licensed under GPL-3.0-or-later. See LICENSE for details.
// Copy of a file shared by several mods: change the original (Shared/ModUpdater.cs), not this one.

/*
 * ModUpdater - the updater of all mods: looks for a newer release, offers it in the main menu and installs it.
 * (The class is called UpdaterCore, because TOR has a ModUpdater of its own.)
 *
 * Every mod keeps a small component of its own (AtlasUpdater, HalloweenUpdater, ...) that creates one UpdaterCore and hands
 * its calls on. The names in that component are a contract: the Mod Manager in Forgotten Fixes, in ALL published versions,
 * finds the type, its static Instance and these methods by reflection:
 *   HasUpdate, TriggerUpdateFromManager, GetUpdateState, GetUpdateProgress, GetCheckCompleted, TriggerCheckFromManager,
 *   GetReleaseNotes, HasChannelRelease(bool), TriggerChannelSwitch(bool), ReleasesLoaded
 * Forgotten Fixes also runs an UpdaterCore for installed mods without such a component (CatalogUpdater.cs).
 *
 * How to add it to a mod: _rework/durchgang-20261226/bau/UPD/SHARED_UPDATER.md. Belongs together with ReleaseFeed.cs (which
 * release), PluginDownload.cs (checks and swap) and FileDownload.cs (the download itself).
 *
 * This C# version is the last one: one of the mods also brings all of them to the Rust version (RustMove.cs).
 *
 * With the Mod Manager on, the mod shows nothing itself, the manager does. With it off: a button in the main menu, the
 * release notes as an announcement, and the game's own popup with the progress. Nothing is ever shown outside the main menu.
 */

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using AmongUs.Data;
using Assets.InnerNet;
using BepInEx;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP.Utils;
using Twitch;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace UsefulTORStuff
{
    internal enum UpdaterText
    {
        Updating, Downloading /* {0} bar */, Copying, Done, Failed, Button,
        Announcement /* {0} tag, {1} release notes */, ShortTitle, Title
    }

    internal sealed class UpdaterSetup
    {
        public string Owner = "DaUnknown-0";
        public string Repo;                   // name of the GitHub repository
        public string Dll;                    // file name in the release = assembly name + ".dll"
        public string Name;                   // the mod as players know it
        public Version Running;               // the version that is running
        public ManualLogSource Log;
        public Color Color = Color.cyan;      // of the button in the main menu
        /// <summary>Height of that button, one rung per mod: TOR 0.124, Chaos 0.21, Host Tools 0.30, Forgotten Fixes 0.39,
        /// Collection 0.48, Nightfall 0.57, Atlas 0.66, Halloween 0.75, Cold Case 0.84. That column is full (above it is the
        /// account bar), the next one begins at ButtonX 0.629: Smokescreen 0.124.</summary>
        public float ButtonHeight;
        public float ButtonX = 0.458f;
        /// <summary>One per mod: Chaos 6970, Host Tools 6971, Nightfall 6972, Forgotten Fixes 6973, Collection 6974, Atlas 6975,
        /// Halloween 6976, Cold Case 6977, Smokescreen 6978.</summary>
        public int AnnouncementNumber;
        // Several mods may have an announcement at the same start, they appear one after the other: wait this long first,
        // and this long after the previous one was closed.
        public float AnnouncementDelay = 1.8f, AnnouncementSettle = 0.2f;

        // ---- optional ----
        public Func<UpdaterText, object[], string> Translate { get; set; }   // null = English
        public Func<string> TargetPath { get; set; }                         // null = the DLL this code was loaded from
        public Action<string, Version> Installed { get; set; }               // path and version of the new DLL
        public Action<RustMove.Answer> RustTold { get; set; }                // the Rust version is ready or did not start; null = the game's popup, English
    }

    internal sealed class UpdaterCore
    {
        private readonly MonoBehaviour host;
        private readonly UpdaterSetup setup;
        private readonly string userAgent;

        private List<GithubRelease> releases;
        private bool checking, checkCompleted, announced;
        private int state;                // 0 nothing, 1 downloading, 2 installed (restart needed), 3 failed
        private float progress;
        private GameObject button;

        public UpdaterCore(MonoBehaviour host, UpdaterSetup setup)
        {
            this.host = host;
            this.setup = setup;
            userAgent = setup.Repo + "/" + setup.Running;
        }

        /// <summary>Once, from the component's Start().</summary>
        public void Start()
        {
            string dll = TargetPath();
            Task.Run(() => PluginDownload.CleanUp(dll));
            Check();
            if (RustMove.Claim()) host.StartCoroutine(CoRust());
            SceneManager.add_sceneLoaded((Action<Scene, LoadSceneMode>)((scene, _) => { if (scene.name == "MainMenu") Offer(); }));
        }

        // ---- what the Mod Manager asks ----

        public int State => state;
        public float Progress => progress;
        /// <summary>The release check has ended, one way or the other.</summary>
        public bool CheckCompleted => checkCompleted;
        /// <summary>False: the check failed, "up to date" would be a guess.</summary>
        public bool ReleasesLoaded => releases != null && releases.Count > 0;
        public bool HasUpdate => Update() != null;
        public string ReleaseNotes => Target(!ShowTestVersions)?.Description ?? "";

        /// <summary>Switching to this channel would install another version than the running one (also an older one).</summary>
        public bool HasChannelRelease(bool stable) => ChannelRelease(stable) != null;

        public void InstallUpdate() => Install(Update(), true);
        public void InstallChannel(bool stable) => Install(ChannelRelease(stable), true);

        public void Check()
        {
            if (checking) return;
            checking = true;
            checkCompleted = false;
            host.StartCoroutine(CoCheck());
        }

        // "Show test versions" of the Mod Manager, one switch for all mods (VersionDisplay). Off: stable versions only.
        private static bool ShowTestVersions => AppDomain.CurrentDomain.GetData("TORMods.ShowTestVersions") is bool b && b;
        private static bool ModManagerEnabled => AppDomain.CurrentDomain.GetData("ModManager.IsEnabled") is bool b && b;

        private GithubRelease Target(bool stable) => ReleaseFeed.Target(releases, setup.Dll, stable);

        private GithubRelease Update()
        {
            var r = Target(!ShowTestVersions);
            return r != null && ReleaseFeed.Compare(r.Version, setup.Running) > 0 ? r : null;
        }

        private GithubRelease ChannelRelease(bool stable)
        {
            var r = Target(stable);
            return r != null && ReleaseFeed.Compare(r.Version, setup.Running) != 0 ? r : null;
        }

        // ---- check ----

        private IEnumerator CoCheck()
        {
            var task = Task.Run(() => ReleaseFeed.Load(setup.Owner, setup.Repo, setup.Dll, userAgent));
            while (!task.IsCompleted) yield return null;
            // a failed re-check keeps the list of the last good one
            if (task.IsCompletedSuccessfully) releases = task.Result;
            else setup.Log?.LogWarning($"[Updater] {setup.Name}: release check failed ({task.Exception?.GetBaseException().Message}).");
            checkCompleted = true;
            checking = false;
            // on a slow line the main menu is there before the answer
            if (SceneManager.GetActiveScene().name == "MainMenu") Offer();
        }

        // ---- the Rust version (RustMove.cs) ----

        private IEnumerator CoRust()
        {
            var task = RustMove.Prepare(userAgent, m => setup.Log?.LogInfo("[Rust] " + m));
            while (!task.IsCompleted) yield return null;
            var answer = task.Result;
            if (answer.What != RustMove.Outcome.Ready && answer.What != RustMove.Outcome.Failed) yield break;   // everything else: quietly again at the next start
            while (SceneManager.GetActiveScene().name != "MainMenu" || TwitchManager.Instance == null) yield return new WaitForSeconds(0.5f);
            yield return new WaitForSeconds(1f);
            if (setup.RustTold != null) { setup.RustTold(answer); yield break; }
            var popup = OpenPopup();
            if (popup == null) yield break;
            popup.TextAreaTMP.text = answer.What == RustMove.Outcome.Ready
                ? "Our mods now run in Rust.\nPlease restart the game.\nYour settings stay."
                : "The Rust version did not start properly.\nThe original mods are active again.\nThe next version is tried by itself.";
            popup.transform.GetChild(2).gameObject.SetActive(true);
        }

        // ---- install ----

        private string TargetPath()
        {
            if (setup.TargetPath != null) return setup.TargetPath();
            // where the running DLL lies, not simply plugins\: BepInEx also loads from sub-folders and under other file names,
            // and a second copy with the same GUID beside it would be the result
            string own = typeof(UpdaterCore).Assembly.Location;
            return !string.IsNullOrEmpty(own) && File.Exists(own) ? own : Path.Combine(Paths.PluginPath, setup.Dll);
        }

        private void Install(GithubRelease release, bool quiet)
        {
            if (release == null || state == 1) return;
            state = 1;
            progress = 0f;
            host.StartCoroutine(CoInstall(release, quiet));
        }

        /// <param name="quiet">The Mod Manager shows the progress itself; otherwise the game's popup does.</param>
        private IEnumerator CoInstall(GithubRelease release, bool quiet)
        {
            var popup = quiet ? null : OpenPopup();
            string target = TargetPath();
            var job = new PluginDownload(setup.Owner, setup.Repo, release.Tag, setup.Dll, release.Find(setup.Dll).Size, target, userAgent,
                m => setup.Log?.LogInfo("[Updater] " + m));
            int shown = 0;
            while (!job.Finished)
            {
                progress = job.Progress;
                int blocks = Mathf.CeilToInt(progress * 10);
                if (blocks != shown)
                {
                    shown = blocks;
                    Say(popup, progress < 1f ? UpdaterText.Downloading : UpdaterText.Copying, new string('\u25A0', blocks) + new string('\u25A1', 10 - blocks));
                }
                yield return null;
            }
            bool ok = job.Result == PluginDownload.Fault.None;
            if (ok)
            {
                setup.Log?.LogInfo($"[Updater] {setup.Name} {release.Tag} installed: {target} (restart needed).");
                setup.Installed?.Invoke(target, release.Version);
            }
            else setup.Log?.LogError($"[Updater] {setup.Name} {release.Tag}: update failed, the previous version stays ({job.Result}: {job.Message}).");
            state = ok ? 2 : 3;
            Say(popup, ok ? UpdaterText.Done : UpdaterText.Failed);
            if (popup != null) popup.transform.GetChild(2).gameObject.SetActive(true);
        }

        // The popup is decoration: without it (main menu not ready, another build of the game) the update goes on unseen.
        private GenericPopup OpenPopup()
        {
            try
            {
                var popup = UnityEngine.Object.Instantiate(TwitchManager.Instance.TwitchPopup);
                popup.TextAreaTMP.fontSize *= 0.7f;
                popup.TextAreaTMP.enableAutoSizing = false;
                popup.Show();
                popup.transform.GetChild(2).gameObject.SetActive(false);   // its close button, back at the end
                Say(popup, UpdaterText.Updating);
                return popup;
            }
            catch (Exception e)
            {
                setup.Log?.LogWarning($"[Updater] no popup ({e.Message}), updating without it.");
                return null;
            }
        }

        private void Say(GenericPopup popup, UpdaterText what, params object[] args)
        {
            if (popup != null) popup.TextAreaTMP.text = Text(what, args);
        }

        // ---- main menu, only with the Mod Manager off ----

        private void Offer()
        {
            var release = Update();
            if (release == null || state == 1 || state == 2 || button != null || ModManagerEnabled) return;
            var template = GameObject.Find("ExitGameButton");
            if (template == null) return;

            var made = UnityEngine.Object.Instantiate(template, null);
            button = made;
            made.GetComponent<AspectPosition>().anchorPoint = new Vector2(setup.ButtonX, setup.ButtonHeight);
            var press = made.GetComponent<PassiveButton>();
            press.OnClick = new Button.ButtonClickedEvent();
            press.OnClick.AddListener((Action)(() => { made.SetActive(false); Install(release, false); }));
            var label = made.GetComponentInChildren<TMPro.TMP_Text>();
            string caption = Text(UpdaterText.Button);
            host.StartCoroutine(Effects.Lerp(0.1f, (Action<float>)(_ => label.SetText(caption))));   // its translator writes the old text once more
            press.OnMouseOut.AddListener((Action)(() => label.color = setup.Color));
            press.OnMouseOver.AddListener((Action)(() => label.color = Color.white));
            label.color = setup.Color;

            if (announced) return;
            announced = true;
            host.StartCoroutine(CoAnnounce(Text(UpdaterText.Announcement, release.Tag, release.Description), Text(UpdaterText.ShortTitle), Text(UpdaterText.Title), release.PublishedAt));
        }

        /// <summary>Shows a text in the game's announcement window, after all others.</summary>
        public IEnumerator CoAnnounce(string text, string shortTitle, string title, string date = null)
        {
            yield return new WaitForSeconds(setup.AnnouncementDelay);
            for (float left = 60f; left > 0f; left -= setup.AnnouncementSettle)
            {
                for (; left > 0f && AnnouncementOpen(); left -= 0.25f) yield return new WaitForSeconds(0.25f);
                yield return new WaitForSeconds(setup.AnnouncementSettle);
                if (!AnnouncementOpen()) break;   // otherwise another mod's came first
            }
            var menu = UnityEngine.Object.FindObjectOfType<MainMenuManager>(true);
            if (menu == null) yield break;
            var template = menu.announcementPopUp;
            if (template == null) template = UnityEngine.Object.FindObjectOfType<AnnouncementPopUp>(true);
            if (template == null) yield break;

            var window = UnityEngine.Object.Instantiate(template);
            // the copy brings along the entries of a list that was already shown, they would lie under ours
            foreach (var entry in window.GetComponentsInChildren<AnnouncementPanel>(true))
                if (entry != window.ErrorPanel && entry != window.AnnouncementPanelPrefab) UnityEngine.Object.Destroy(entry.gameObject);
            window.gameObject.SetActive(true);
            var announcement = new Announcement
            {
                Id = setup.Repo + "Update", Language = 0, Number = setup.AnnouncementNumber, PinState = false,
                Title = title, ShortTitle = shortTitle, SubTitle = "", Text = text,
                Date = string.IsNullOrEmpty(date) ? DateTime.Now.Date.ToString() : date
            };
            menu.StartCoroutine(Effects.Lerp(0.1f, (Action<float>)(p =>
            {
                if (p != 1) return;
                // the window draws the player's own list: ours for a moment, then theirs again, whatever happens
                var player = DataManager.Player.Announcements;
                var own = player.allAnnouncements;
                player.allAnnouncements = new();
                try
                {
                    window.Init(false);
                    player.SetAnnouncements(new[] { announcement });
                    window.CreateAnnouncementList();
                    window.UpdateAnnouncementText(announcement.Number);
                    window.visibleAnnouncements[0].PassiveButton.OnClick.RemoveAllListeners();
                }
                finally { player.allAnnouncements = own; }
            })));
        }

        private static bool AnnouncementOpen() => UnityEngine.Object.FindObjectOfType<AnnouncementPopUp>() != null;

        private string Text(UpdaterText what, params object[] args) => setup.Translate?.Invoke(what, args) ?? what switch
        {
            UpdaterText.Updating => $"Updating {setup.Name}\nPlease wait...",
            UpdaterText.Downloading => $"Updating {setup.Name}\nDownloading...\n{args[0]}",
            UpdaterText.Copying => $"Updating {setup.Name}\nCopying file...",
            UpdaterText.Done => $"{setup.Name} is updated.\nPlease restart the game.",
            UpdaterText.Failed => "The update failed, the previous version is still installed.\nTry again later.",
            UpdaterText.Button => $"Update {setup.Name}",
            UpdaterText.Announcement => $"<size=150%>{setup.Name} {args[0]} is available</size>\n\n{args[1]}",
            _ => $"{setup.Name} Update"
        };
    }
}
