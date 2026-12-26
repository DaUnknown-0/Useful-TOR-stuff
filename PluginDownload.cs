// Forgotten Fixes - Copyright (C) 2026 DaUnknown-0
// Licensed under GPL-3.0-or-later. See LICENSE for details.
// Copy of a file shared by several mods: change the original (Shared/PluginDownload.cs), not this one.

/*
 * PluginDownload - fetches the DLL of one release, checks it and swaps it in. Everything on worker threads.
 *
 *   var job = new PluginDownload(owner, repo, release.Tag, "UnknownsAtlas.dll", size, targetPath, userAgent, log);
 *   while (!job.Finished) { ... job.Progress ... yield return null; }
 *   if (job.Result == PluginDownload.Fault.None) ...
 *
 * Loading is FileDownload's part: a slow line may take as long as it needs, only a standstill counts as a failure.
 *
 * Nothing replaces a working DLL before the new one is shown to be whole:
 *   - The build puts "<file>.dll.sha256" beside the DLL. When it is there, the hash has to match.
 *   - Releases from before 26.12.2026 have none. As for all of them: the announced length, a PE file whose sections all lie
 *     inside the download (a cut-off file fails here), and the assembly name of the plugin.
 * The old DLL stays beside the new one as "<file>.dll.old" until the next start; when anything fails, it stays where it is
 * or goes back.
 *
 * No Unity in here: _rework/durchgang-20261226/bau/UPD/test runs this file as it is.
 */

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace UsefulTORStuff
{
    internal sealed class PluginDownload
    {
        public enum Fault { None, NotFound, Download, Write }

        private volatile float progress;
        private readonly Task work;

        /// <summary>0 to 1 while loading.</summary>
        public float Progress => progress;
        public bool Finished => work.IsCompleted;
        /// <summary>What went wrong; valid once Finished.</summary>
        public Fault Result { get; private set; }
        /// <summary>The reason in words, for the log.</summary>
        public string Message { get; private set; } = "";

        public PluginDownload(string owner, string repo, string tag, string asset, long size, string targetPath, string userAgent, Action<string> log)
        {
            string url = ReleaseFeed.DownloadUrl(owner, repo, tag, asset);
            work = Task.Run(() => Run(url, asset, size, Path.GetFullPath(targetPath), userAgent, log));
        }

        private async Task Run(string url, string asset, long size, string target, string userAgent, Action<string> log)
        {
            string temp = TempFor(target);
            try
            {
                string hash = await Checksum(url + ".sha256", userAgent).ConfigureAwait(false);
                if (hash == null) log($"{asset}: this release has no checksum, checking the file itself only");
                long total = size;
                string error = await FileDownload.ToFile(url, temp, size, hash, userAgent,
                    got => { if (total > 0) progress = Math.Min(1f, got / (float)total); }, CancellationToken.None, length => total = length).ConfigureAwait(false);
                if (error != null) { Fail(error == "HTTP 404" ? Fault.NotFound : Fault.Download, error); return; }
                progress = 1f;
                Swap(temp, target, Path.GetFileNameWithoutExtension(asset));
            }
            catch (Exception e) { Fail(e is HttpRequestException || e is OperationCanceledException || e is BadImageFormatException ? Fault.Download : Fault.Write, e.Message); }
            finally { Delete(temp); }
        }

        private void Fail(Fault fault, string message)
        {
            Message = message;
            Result = fault;
        }

        /// <summary>The hash beside a release file, or null when the release has none (404). Any other error throws: without
        /// an answer it is not known whether there is one.</summary>
        private static async Task<string> Checksum(string url, string userAgent)
        {
            try
            {
                return ParseChecksum(await ReleaseFeed.Text(url, userAgent).ConfigureAwait(false))
                       ?? throw new HttpRequestException("the checksum beside the file is unreadable");
            }
            catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.NotFound) { return null; }
        }

        internal static string ParseChecksum(string text)
        {
            var m = Regex.Match(text, @"\b[0-9a-fA-F]{64}\b");
            return m.Success ? m.Value : null;
        }

        /// <summary>A PE file with every section completely inside the data: an error page or a cut-off body is none.</summary>
        internal static bool IsWholeImage(Stream file)
        {
            long length = file.Length;
            var r = new BinaryReader(file);   // not disposed: the stream belongs to the caller
            if (length < 4096 || r.ReadUInt16() != 0x5A4D) return false;                      // "MZ"
            file.Position = 0x3C;
            uint pe = r.ReadUInt32();
            if (pe > length - 24) return false;
            file.Position = pe;
            if (r.ReadUInt32() != 0x4550) return false;                                       // "PE\0\0"
            file.Position = pe + 6;
            int sections = r.ReadUInt16();
            file.Position = pe + 20;
            long table = pe + 24 + r.ReadUInt16();
            if (sections == 0 || table + sections * 40L > length) return false;
            for (int i = 0; i < sections; i++)
            {
                file.Position = table + i * 40 + 16;
                long size = r.ReadUInt32(), start = r.ReadUInt32();
                if (size > 0 && start + size > length) return false;
            }
            return true;
        }

        // ---- the swap ----

        /// <summary>Puts a DLL that is already in memory at <paramref name="path"/>, with the same checks as a download.</summary>
        public static void Install(string path, byte[] dll, string assemblyName)
        {
            path = Path.GetFullPath(path);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string temp = TempFor(path);
            try
            {
                File.WriteAllBytes(temp, dll);
                Swap(temp, path, assemblyName);
            }
            finally { Delete(temp); }
        }

        private static string TempFor(string path) => $"{path}.{Guid.NewGuid():N}.part";

        // Throws when the file is not the whole, expected assembly or cannot be put in place; the DLL that was there is then
        // still there.
        private static void Swap(string temp, string path, string assemblyName)
        {
            using (var file = new FileStream(temp, FileMode.Open, FileAccess.ReadWrite))
            {
                if (!IsWholeImage(file)) throw new BadImageFormatException($"the download is no complete DLL ({file.Length} bytes)");
                file.Flush(true);   // on the disk before the old one gives way
            }
            string name = AssemblyName.GetAssemblyName(temp).Name;
            if (name != assemblyName) throw new BadImageFormatException($"the download is \"{name}\", not \"{assemblyName}\"");
            // interned strings are the same object in every mod: two updaters never work on one file at a time
            lock (string.Intern("TORMods.Install:" + path.ToLowerInvariant()))
            {
                if (File.Exists(path)) Replace(temp, path);
                else File.Move(temp, path);
            }
        }

        // The running DLL can be renamed but not deleted, so a second update in the same session finds a ".old" that has to stay
        // and takes another name. Older backups go only once the new DLL is in place.
        private static void Replace(string temp, string path)
        {
            string backup = path + ".old";
            if (File.Exists(backup)) backup = $"{path}.{Guid.NewGuid():N}.old";
            try { File.Replace(temp, path, backup); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                // ReplaceFile asks for more rights than renaming does: move the old DLL aside instead
                if (File.Exists(path)) File.Move(path, backup);
                try { File.Move(temp, path); }
                catch
                {
                    if (!File.Exists(path) && File.Exists(backup)) File.Move(backup, path);
                    throw;
                }
            }
            foreach (string old in LeftBehind(path)) if (old != backup) Delete(old);
        }

        /// <summary>Removes what earlier updates of this DLL left behind (the old DLL is free after a restart).</summary>
        public static void CleanUp(string path)
        {
            foreach (string file in LeftBehind(path)) Delete(file);
        }

        // Not the ".part" of a download that is running right now, from another component or a second copy of the game.
        private static List<string> LeftBehind(string path)
        {
            string folder = Path.GetDirectoryName(path), file = Path.GetFileName(path);
            var found = new List<string>(Directory.GetFiles(folder, file + ".old"));
            found.AddRange(Directory.GetFiles(folder, file + ".*.old"));
            foreach (string part in Directory.GetFiles(folder, file + ".*.part"))
                if (File.GetLastWriteTimeUtc(part) < DateTime.UtcNow.AddMinutes(-10)) found.Add(part);
            return found;
        }

        private static bool Delete(string file)
        {
            try { File.Delete(file); return true; }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { return false; }
        }
    }
}
