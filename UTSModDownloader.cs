// Useful TOR Stuff - Copyright (C) 2026 DaUnknown-0
// Licensed under GPL-3.0-or-later. See LICENSE for details.
// Based on The Other Roles (https://github.com/TheOtherRolesAU/TheOtherRoles), GPL-3.0.

/*
 * UTSModDownloader - fetches catalogued mods, one job at a time.
 *
 * It keeps its OWN queue and busy state next to the updaters of the mods: a background check must not be able to block a sync
 * the player explicitly asked for. Release lists come from ReleaseFeed, download, checks and the swap from PluginDownload,
 * the same code the updaters use.
 *
 * Everything security-relevant, spelled out:
 *   - The releases URL is BUILT from the catalog entry, never received (rule V1).
 *   - The asset is picked by the catalog's file name, not by whatever the release calls its files.
 *   - The download URL is BUILT too: catalog entry plus the release's tag, escaped (V5). A URL in GitHub's answer is ignored.
 *   - The target path is the catalog's, not the GitHub asset's name field (V4).
 *   - The target release must match the host's version EXACTLY. If that version has no release,
 *     the job fails with a message instead of quietly grabbing something similar.
 *
 * Jobs run strictly one after the other.
 */

using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading.Tasks;
using BepInEx.Unity.IL2CPP.Utils;
using Il2CppInterop.Runtime.Attributes;
using UnityEngine;

namespace UsefulTORStuff {

    public enum JobState { Pending, Working, Done, Failed }

    // Which release a job fetches: the host's exact version (mod sync), the newest stable, or the
    // newest release of either channel (Mod Manager downloads and modpacks).
    public enum JobMode { Exact, Latest, LatestPrerelease }

    public sealed class SyncJob {
        public CatalogEntry Catalog;
        public JobMode Mode = JobMode.Exact;
        public Version TargetVersion;      // the exact target; filled in by the job for Latest modes
        public JobState State = JobState.Pending;
        public float Progress;
        // Localization key describing why the job failed (shown in the panel), null while fine.
        public string ErrorKey;
        // Done without a download: the newest release is the version already on disk.
        public bool NoChange;
    }

    public class UTSModDownloader : MonoBehaviour {
        public static UTSModDownloader Instance { get; private set; }

        public UTSModDownloader(IntPtr ptr) : base(ptr) { }

        private readonly List<SyncJob> jobs = new List<SyncJob>();
        private bool running;

        public void Awake() {
            if (Instance) Destroy(Instance);
            Instance = this;
        }

        [HideFromIl2Cpp]
        public IReadOnlyList<SyncJob> Jobs => jobs;

        [HideFromIl2Cpp]
        public bool IsRunning => running;

        [HideFromIl2Cpp]
        public bool AnySucceeded => jobs.Exists(j => j.State == JobState.Done);

        // Queue one row. Re-queuing a mod that is already pending/working is ignored so a double
        // click cannot download the same file twice.
        [HideFromIl2Cpp]
        public void Enqueue(SyncRow row) {
            if (row == null || !row.IsDownloadable || row.HostVersion == null) return;
            foreach (var j in jobs) {
                if (j.Catalog.Id != row.Catalog.Id) continue;
                if (j.State == JobState.Pending || j.State == JobState.Working) return;
            }
            jobs.Add(new SyncJob { Catalog = row.Catalog, TargetVersion = row.HostVersion });
            StartPump();
        }

        [HideFromIl2Cpp]
        public void EnqueueAll(List<SyncRow> rows) {
            if (rows == null) return;
            foreach (var r in rows) Enqueue(r);
        }

        /// <summary>Queue the newest release of a catalog entry (Mod Manager, modpacks). Same double-click guard.</summary>
        [HideFromIl2Cpp]
        public SyncJob EnqueueLatest(CatalogEntry entry, bool prerelease) {
            if (entry == null) return null;
            foreach (var j in jobs) {
                if (j.Catalog.Id != entry.Id) continue;
                if (j.State == JobState.Pending || j.State == JobState.Working) return j;
            }
            var job = new SyncJob { Catalog = entry, Mode = prerelease ? JobMode.LatestPrerelease : JobMode.Latest };
            jobs.Add(job);
            StartPump();
            return job;
        }

        /// <summary>The newest job of a catalog entry, or null.</summary>
        [HideFromIl2Cpp]
        public SyncJob JobOf(byte catalogId) {
            SyncJob newest = null;
            foreach (var j in jobs) if (j.Catalog.Id == catalogId) newest = j;
            return newest;
        }

        [HideFromIl2Cpp]
        private void StartPump() {
            if (running) return;
            running = true;
            this.StartCoroutine(CoPump());
        }

        [HideFromIl2Cpp]
        private IEnumerator CoPump() {
            while (true) {
                SyncJob job = null;
                foreach (var j in jobs) { if (j.State == JobState.Pending) { job = j; break; } }
                if (job == null) break;
                yield return this.StartCoroutine(CoRunJob(job));
            }
            running = false;

            // Remember where we were BEFORE the player restarts, so the main menu can offer the way
            // back into this lobby. Only worth doing when something actually landed on disk.
            if (AnySucceeded) UTSRejoin.RememberCurrentLobby(forRestart: true);
        }

        [HideFromIl2Cpp]
        private IEnumerator CoRunJob(SyncJob job) {
            job.State = JobState.Working;
            job.Progress = 0f;

            // Pinned entries (Submerged): never fetch any other version, whatever the row said. A
            // "latest" job on a pinned entry simply means the pinned version.
            if (job.Mode != JobMode.Exact && job.Catalog.PinnedVersion != null) {
                job.Mode = JobMode.Exact;
                job.TargetVersion = job.Catalog.PinnedVersion;
            }
            if (job.Mode == JobMode.Exact && !job.Catalog.AllowsVersion(job.TargetVersion)) {
                Fail(job, "uts.modsync.error_no_matching_release");
                yield break;
            }

            var mod = job.Catalog;
            string userAgent = $"UsefulTORStuff/{UsefulTORStuffPlugin.PluginVersion}";

            // ---- 1. release list ----
            // An exact version of our own mods is one known tag (vX.Y.Z / vX.Y.Z.W), nothing to look up. Submerged has a tag
            // scheme of its own and is looked up in the API.
            List<GithubRelease> releases;
            if (!mod.External && job.Mode == JobMode.Exact) {
                releases = new List<GithubRelease> {
                    ReleaseFeed.FromTag(mod.RepositoryOwner, mod.RepositoryName, "v" + TagVersion(job.TargetVersion), mod.AssetName) };
            } else {
                var load = Task.Run(() => mod.External
                    ? ReleaseFeed.LoadApi(mod.RepositoryOwner, mod.RepositoryName, mod.AssetName, userAgent)
                    : ReleaseFeed.Load(mod.RepositoryOwner, mod.RepositoryName, mod.AssetName, userAgent));
                while (!load.IsCompleted) yield return null;
                if (!load.IsCompletedSuccessfully) {
                    UsefulTORStuffPlugin.Logger?.LogWarning($"[ModSync] {mod.DisplayName}: no release list ({load.Exception?.GetBaseException().Message}).");
                    Fail(job, "uts.modsync.error_network");
                    yield break;
                }
                releases = load.Result;
            }
            if (releases.Count == 0) {
                Fail(job, "uts.modsync.error_releases");
                yield break;
            }

            // ---- 2. the release: the host's EXACT version, or the newest of the wanted channel ----
            var target = job.Mode == JobMode.Exact
                ? releases.Find(r => r.IsVersion && r.Find(mod.AssetName) != null && ReleaseFeed.Compare(r.Version, job.TargetVersion) == 0)
                : ReleaseFeed.Target(releases, mod.AssetName, job.Mode == JobMode.Latest);
            if (target == null) {
                Fail(job, "uts.modsync.error_no_matching_release");
                yield break;
            }
            string filePath = mod.WriteTargetPath;
            if (job.Mode != JobMode.Exact) {
                job.TargetVersion = target.Version;
                // nothing to do when that version is already installed (running or switched off)
                var local = UTSModCatalog.StateOf(mod, out var localVersion);
                // Audit 16.11. UTS-3-08: vorbereiteten Dateistand statt nur laufender Version vergleichen.
                localVersion = AuditFixD_PluginInstall.PreparedVersion(filePath, localVersion);
                if (local != LocalModState.Missing && localVersion != null
                    && ReleaseFeed.Compare(localVersion, job.TargetVersion) == 0) {
                    job.NoChange = true;
                    job.Progress = 1f;
                    job.State = JobState.Done;
                    yield break;
                }
            }

            // ---- 3. download, checks, swap ----
            var download = new PluginDownload(mod.RepositoryOwner, mod.RepositoryName, target.Tag, mod.AssetName,
                target.Find(mod.AssetName).Size, filePath, userAgent, m => UsefulTORStuffPlugin.Logger?.LogInfo("[ModSync] " + m));
            while (!download.Finished) {
                job.Progress = download.Progress;
                yield return null;
            }
            if (download.Result != PluginDownload.Fault.None) {
                UsefulTORStuffPlugin.Logger?.LogError($"[ModSync] {mod.DisplayName} {target.Tag}: {download.Result}, {download.Message}");
                Fail(job, download.Result switch {
                    PluginDownload.Fault.NotFound => "uts.modsync.error_no_asset",
                    PluginDownload.Fault.Write => "uts.modsync.error_write",
                    _ => "uts.modsync.error_download"
                });
                yield break;
            }
            AuditFixD_PluginInstall.Remember(filePath, job.TargetVersion);
            job.Progress = 1f;

            job.State = JobState.Done;
            UTSModSync.MarkFetched(job.Catalog.Id);
            UsefulTORStuffPlugin.Logger?.LogInfo(
                $"[ModSync] installed {job.Catalog.DisplayName} v{job.TargetVersion} -> {filePath} (restart required).");
        }

        // our tags: three parts, the fourth only on test builds
        [HideFromIl2Cpp]
        private static string TagVersion(Version v) =>
            v.Revision > 0 ? $"{v.Major}.{v.Minor}.{v.Build}.{v.Revision}" : $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";

        [HideFromIl2Cpp]
        private static void Fail(SyncJob job, string errorKey) {
            job.State = JobState.Failed;
            job.ErrorKey = errorKey;
            UsefulTORStuffPlugin.Logger?.LogWarning(
                $"[ModSync] {job.Catalog.DisplayName}: job failed ({errorKey}).");
        }
    }
}
