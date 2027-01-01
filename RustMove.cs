// Forgotten Fixes - Copyright (C) 2026-2027 DaUnknown-0
// Licensed under GPL-3.0-or-later. See LICENSE for details.
// Copy of a file shared by several mods.

/*
 * RustMove - brings every player to the Rust version of our mods. This C# version is the last one; what comes after it is in Rust.
 *
 * All that happens here is the preparation: the newest package with all mods (release of the repository that rust.json on the main branch of
 * the Forgotten Fixes repository names) goes to BepInEx/rust/package, its small patcher to BepInEx/patchers, and the state file says "rust".
 * The change itself is made by that patcher before the next start loads any mod. It moves the C# mods aside and brings them back by itself
 * when a start does not reach the main menu. What the folder and its files mean: RustPackage.cs.
 *
 * Every mod carries this file, but only one does the work for all of them (Claim). Forgotten Fixes asks first, because it can say it in every
 * language. A package that did not start is not tried again by itself, a newer one is. Without a network nothing happens until the next start.
 * The Rust version exists for the 32-bit game (Steam, itch.io); in the 64-bit game everything stays as it is.
 */

using System;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BepInEx;
using TorRust;

namespace UsefulTORStuff
{
    internal static class RustMove
    {
        internal enum Outcome { None, Ready, Failed, Offline, Damaged }

        internal sealed class Answer
        {
            public Outcome What;
            public string Detail = "";      // Failed: "start" or what was wrong with the package; Damaged: the file or the error
            public RustPackage Package;     // Ready
        }

        private const string Owner = "DaUnknown-0", LinkRepo = "Useful-TOR-stuff", Asset = "tor-mods-rust.zip", Mark = "TORMods.RustMove";
        private static string Root => Paths.BepInExRootPath;
        private static string Patcher => Path.Combine(Paths.PatcherPluginPath, "TorRustSwitch.dll");

        /// <summary>The 64-bit game (Epic, Microsoft Store) has no Rust version.</summary>
        public static bool Possible => IntPtr.Size == 4;
        /// <summary>From the next start on in Rust.</summary>
        public static bool Wanted => Ask(s => s.Wanted);
        /// <summary>The last package did not start, so it is not tried again by itself.</summary>
        public static bool GaveUp => Ask(s => !s.Wanted && s["gaveup"] != "");

        private static bool Ask(Func<RustState, bool> what)
        {
            try { return what(new RustState(Root)); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { return false; }
        }

        private static bool begun;
        /// <summary>True for the one mod that does it, and there only once.</summary>
        public static bool Claim()
        {
            if (!Reserve() || begun) return false;
            return begun = true;
        }
        public static bool Reserve()
        {
            string me = typeof(RustMove).Assembly.GetName().Name;
            lock (AppDomain.CurrentDomain)
            {
                if (AppDomain.CurrentDomain.GetData(Mark) == null) AppDomain.CurrentDomain.SetData(Mark, me);
                return AppDomain.CurrentDomain.GetData(Mark) as string == me;
            }
        }

        /// <summary>Never throws.</summary>
        /// <param name="again">The player asks for it: also a package that did not start before.</param>
        public static Task<Answer> Prepare(string agent, Action<string> log, bool again = false) => Task.Run(async () =>
        {
            if (!Possible) return new Answer();
            var told = new Answer();
            try
            {
                var state = new RustState(Root);
                var here = RustPackage.Read(Root);
                if (state["failed"] != "")
                {
                    told = new Answer { What = Outcome.Failed, Detail = state["failed"] };
                    log($"the Rust version did not start: {state["failed"]}");
                    if (here != null) state["gaveup"] = here.Version;
                    state["failed"] = "";
                    state.Save();
                }
                if (state.Wanted && File.Exists(Patcher) && here != null) return told;     // waits for the next start
                if (here?.Damaged() is string) here = null;
                string not = again ? "" : state["gaveup"];
                var package = await Download(here, not, agent).ConfigureAwait(false);
                if (package == null || package.Version == not) return told;
                if (!package.Fits) return told;
                PlacePatcher(Path.Combine(package.Folder, package.Patcher.Path));
                state["want"] = "rust";
                state["gaveup"] = "";
                state.Save();
                log($"the Rust version {package.Version} is ready, from the next start on it is used");
                return new Answer { What = Outcome.Ready, Package = package };
            }
            catch (Exception e)
            {
                log($"the Rust version could not be fetched: {e.Message}");
                if (told.What != Outcome.None) return told;
                return e is IOException || e is UnauthorizedAccessException || e is InvalidDataException
                    ? new Answer { What = Outcome.Damaged, Detail = e.Message } : new Answer { What = Outcome.Offline };
            }
        });

        /// <summary>The newest package, whole and in its place: the one that is here when there is no newer one. Null when there is none, or only the one that did not start.</summary>
        private static async Task<RustPackage> Download(RustPackage here, string not, string agent)
        {
            var (repo, fullOnly) = Parse(await ReleaseFeed.Text($"{ReleaseFeed.Web}/{Owner}/{LinkRepo}/raw/main/rust.json", agent).ConfigureAwait(false));
            if (repo == null) return here;
            var release = ReleaseFeed.Target(await ReleaseFeed.Load(Owner, repo, Asset, agent).ConfigureAwait(false), Asset, fullOnly);
            if (release == null) return here;
            bool NewerThan(string version) => !Version.TryParse(version, out var v) || ReleaseFeed.Compare(release.Version, v) > 0;
            if (here != null && !NewerThan(here.Version)) return here;
            if (not != "" && !NewerThan(not)) return null;
            string url = ReleaseFeed.DownloadUrl(Owner, repo, release.Tag, Asset);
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

        // rust.json: {"repo": "DaUnknown-0/FF-rust", "channel": "full"}. "channel" is "full" (full releases only) or "test" (the newest of all).
        // The file only names a repository, and only one of the same owner counts. The addresses are built here, nothing else from it is ever used.
        private static readonly Regex Repo = new Regex(@"^DaUnknown-0/([A-Za-z0-9_-][A-Za-z0-9._-]{0,99})\z");
        internal static (string repo, bool fullOnly) Parse(string json)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                string Value(string name) => doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty(name, out var v)
                    && v.ValueKind == JsonValueKind.String ? v.GetString() : "";
                var repo = Repo.Match(Value("repo"));
                string channel = Value("channel");
                return repo.Success && channel is "test" or "full" ? (repo.Groups[1].Value, channel == "full") : (null, false);
            }
            catch (JsonException) { return (null, false); }
        }

        // The one that is loaded can be renamed, not overwritten.
        private static void PlacePatcher(string from)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Patcher));
            if (File.Exists(Patcher))
            {
                if (File.ReadAllBytes(Patcher).AsSpan().SequenceEqual(File.ReadAllBytes(from))) return;
                File.Move(Patcher, Patcher + ".old", true);
            }
            File.Copy(from, Patcher);
        }
    }
}
