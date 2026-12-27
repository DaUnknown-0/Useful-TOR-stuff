// Forgotten Fixes - Copyright (C) 2026 DaUnknown-0
// Licensed under GPL-3.0-or-later. See LICENSE for details.

/*
 * RustSwitch - the button "Rust Test Version" in the Mod Manager. All it does is prepare the change; the change itself is made
 * by a small BepInEx patcher (BepInEx/patchers/TorRustSwitch.dll, part of the package) before the next start loads any mod.
 * That patcher also brings the C# mods back when the Rust version did not get as far as the main menu.
 *
 * The files come from the newest release of the repository this mod's own repository links to (RustLink), or from
 * BepInEx/rust/package when that is not older or GitHub cannot be reached. Until the first release is public the button says so and
 * changes nothing. No update of this mod is needed for it later on.
 * What the folder and its files mean: RustPackage.cs.
 */

using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using BepInEx;
using TorRust;

namespace UsefulTORStuff
{
    internal static class RustSwitch
    {
        private const string OldRepo = "Useful-TOR-stuff", Asset = "tor-mods-rust.zip";
        private static string Root => Paths.BepInExRootPath;

        private static RustState state;
        private static RustState State
        {
            get
            {
                if (state != null) return state;
                try { return state = new RustState(Root); }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { return new RustState(Path.Combine(Root, "rust", "none")); }
            }
        }

        /// <summary>Rust from the next start on.</summary>
        public static bool On => State.Wanted;

        /// <summary>Text key of the reason why it cannot be switched on, null when it can.</summary>
        public static string Blocked =>
            IntPtr.Size != 4 ? "uts.modmanagerui.rust_bits" : !VersionDisplay.ShowTestVersions() ? "uts.modmanagerui.rust_needs_test" : null;

        /// <summary>Why the last start brought the C# mods back, told once.</summary>
        public static string TakeFailure()
        {
            string why = State["failed"];
            if (why == "") return "";
            State["failed"] = "";
            try { State.Save(); } catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
            return why == "start" ? UTSLocalization.Tr("uts.modmanagerui.rust_why_start") : why == "missing" ? "manifest.txt" : why;
        }

        /// <summary>A whole package that fits, or the text key of the problem. The newest release wins over an older package from the
        /// last time, because only players with the same version can play together. A package that is there works without a network.</summary>
        public static Task<(RustPackage package, string problem, string detail)> Prepare() => Task.Run(async () =>
        {
            RustPackage package = null;
            string problem = "uts.modmanagerui.rust_none", detail = "";
            try
            {
                package = RustPackage.Read(Root);
                if (package?.Damaged() is string file) { package = null; problem = "uts.modmanagerui.rust_damaged"; detail = file; }
                package = await Download(package).ConfigureAwait(false) ?? package;
            }
            catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.NotFound) { }   // nothing released yet
            catch (Exception e)
            {
                UsefulTORStuffPlugin.Logger?.LogWarning($"[RustSwitch] {e.Message}");
                if (detail == "") (problem, detail) = e is IOException || e is UnauthorizedAccessException || e is InvalidDataException
                    ? ("uts.modmanagerui.rust_damaged", e.Message) : ("uts.modmanagerui.rust_offline", "");
            }
            if (package == null) return ((RustPackage)null, problem, detail);
            return package.Fits ? (package, (string)null, "") : ((RustPackage)null, "uts.modmanagerui.rust_bits", "");
        });

        /// <summary>The newest release, null when there is none or none newer than the package that is here.</summary>
        private static async Task<RustPackage> Download(RustPackage here)
        {
            string agent = $"UsefulTORStuff/{UsefulTORStuffPlugin.PluginVersion}";
            var (repo, fullOnly) = await RustLink.Find(OldRepo, agent).ConfigureAwait(false);
            if (repo == null) return null;
            await ReleaseFeed.Text(ReleaseFeed.Url(RustLink.Owner, repo), agent).ConfigureAwait(false);   // not public: 404, and no question to the API
            var release = ReleaseFeed.Target(await ReleaseFeed.Load(RustLink.Owner, repo, Asset, agent).ConfigureAwait(false), Asset, fullOnly);
            if (release == null) return null;
            if (here != null && Version.TryParse(here.Version, out var have) && ReleaseFeed.Compare(release.Version, have) <= 0) return null;
            string url = ReleaseFeed.DownloadUrl(RustLink.Owner, repo, release.Tag, Asset);
            string hash = PluginDownload.ParseChecksum(await ReleaseFeed.Text(url + ".sha256", agent).ConfigureAwait(false));
            if (hash == null) throw new IOException("no checksum");   // never without one
            string zip = Path.Combine(Root, "rust", Asset), fresh = Path.Combine(Root, "rust", "package.new"), folder = RustPackage.FolderIn(Root);
            Directory.CreateDirectory(Path.GetDirectoryName(zip));
            string error = await FileDownload.ToFile(url, zip, 0, hash, agent, _ => { }, CancellationToken.None).ConfigureAwait(false);
            if (error != null) throw new IOException(error);
            if (Directory.Exists(fresh)) Directory.Delete(fresh, true);
            ZipFile.ExtractToDirectory(zip, fresh);
            File.Delete(zip);
            var package = RustPackage.ReadFrom(fresh);
            if (package == null || package.Damaged() != null) { Directory.Delete(fresh, true); throw new IOException("the package is not whole"); }
            if (Directory.Exists(folder)) Directory.Delete(folder, true);   // older or damaged, and C# is running: nothing in it is in use
            Directory.Move(fresh, folder);
            return RustPackage.Read(Root);
        }

        /// <summary>Names for the question: what will run in Rust, and what stays as it is.</summary>
        public static void Split(RustPackage package, out string rust, out string stays)
        {
            var mods = ModManagerRegistry.GetAllMods().Where(m => m != null).ToList();
            bool InRust(string guid) => package.Mods.Any(p => p.Guid == guid);
            rust = string.Join(", ", mods.Where(m => InRust(m.Guid)).Select(m => m.Name));
            var rest = mods.Where(m => !InRust(m.Guid)).Select(m => m.Name).ToList();
            if (!InRust("me.eisbison.theotherroles")) rest.Add("The Other Roles");
            if (!InRust("bepinex")) rest.Add("BepInEx");
            stays = string.Join(", ", rest);
        }

        /// <summary>Null when it worked, otherwise what went wrong.</summary>
        public static string Set(bool on)
        {
            try
            {
                if (on)
                {
                    var package = RustPackage.Read(Root);
                    if (package == null || package.Damaged() is string) return package?.Damaged() ?? "manifest.txt";
                    PlacePatcher(Path.Combine(package.Folder, package.Patcher.Path), Path.Combine(Paths.PatcherPluginPath, "TorRustSwitch.dll"));
                }
                State["want"] = on ? "rust" : "";
                State["failed"] = "";
                State.Save();
                UsefulTORStuffPlugin.Logger?.LogInfo($"[RustSwitch] from the next start on: {(on ? "Rust" : "C#")}");
                return null;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                state = null;   // what the file says counts
                UsefulTORStuffPlugin.Logger?.LogError($"[RustSwitch] {e}");
                return e.Message;
            }
        }

        // The one that is loaded can be renamed, not overwritten.
        private static void PlacePatcher(string from, string to)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(to));
            if (File.Exists(to))
            {
                if (File.ReadAllBytes(to).AsSpan().SequenceEqual(File.ReadAllBytes(from))) return;
                File.Move(to, to + ".old", true);
            }
            File.Copy(from, to);
        }
    }
}
