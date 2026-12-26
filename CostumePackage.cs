// Useful TOR Stuff - Copyright (C) 2026 DaUnknown-0
// Licensed under GPL-3.0-or-later. See LICENSE for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;

namespace UsefulTORStuff;

/// <summary>
/// Ein Kostümpaket aus UTS-Music/costumes: zuerst aus dem Cache (Größe + SHA-256), sonst im Hintergrund geladen.
/// Das Ergebnis wird im Hauptthread über <see cref="Poll"/> abgeholt, weil Texturen nur dort entstehen dürfen.
/// Abgebrochen wird nur bei Stillstand (FileDownload). Was nicht geklappt hat, wird beim Betreten einer Lobby noch einmal versucht.
/// </summary>
internal sealed class CostumePackage {
    private const string AssetUrl = "https://raw.githubusercontent.com/DaUnknown-0/UTS-Music/main/costumes/";

    private readonly string label, file, hash;
    private readonly int size;
    private readonly Action<byte[]> ready;
    private Task<byte[]> download;
    private bool failed;
    private static readonly List<CostumePackage> all = new();

    internal CostumePackage(string label, string file, int size, string hash, Action<byte[]> ready) {
        this.label = label;
        this.file = file;
        this.size = size;
        this.hash = hash;
        this.ready = ready;
        all.Add(this);
    }

    private string CacheFile => Path.Combine(BepInEx.Paths.BepInExRootPath, "uts-costumes", file);

    private void Warn(string message) => UsefulTORStuffPlugin.Logger?.LogWarning($"[{label}] {message}");

    internal void Load() {
        try {
            if (File.Exists(CacheFile) && new FileInfo(CacheFile).Length == size) {
                byte[] cached = File.ReadAllBytes(CacheFile);
                if (Verify(cached)) {
                    Deliver(cached);
                    return;
                }
            }
        } catch (Exception ex) {
            Warn("Der Kostümcache konnte nicht geladen werden. " + ex.Message);
        }
        download = Task.Run(Fetch);
    }

    internal void Poll() {
        if (download == null || !download.IsCompleted) return;
        var complete = download;
        download = null;
        try { Deliver(complete.GetAwaiter().GetResult()); }
        catch (Exception ex) {
            failed = !FileDownload.Pointless(ex.Message);
            Warn("Das Kostüm konnte nicht geladen werden. " + ex.Message);
        }
    }

    [HarmonyPatch(typeof(AmongUsClient), nameof(AmongUsClient.OnGameJoined))]
    private static class RetryInLobby {
        private static void Postfix() {
            foreach (var package in all) {
                if (!package.failed || package.download != null) continue;
                package.failed = false;
                package.download = Task.Run(package.Fetch);
            }
        }
    }

    /// <summary>Ein Eintrag aus dem schon geprüften Paket auf der Platte, null wenn er fehlt.</summary>
    internal byte[] ReadCached(string name) {
        try {
            using var archive = ZipFile.OpenRead(CacheFile);
            return ReadEntry(archive, name);
        } catch (Exception ex) { Warn($"{name}: {ex.Message}"); return null; }
    }

    private void Deliver(byte[] data) {
        try { ready(data); }
        catch (Exception ex) { Warn("Das Kostümpaket ist unvollständig. " + ex.Message); }
    }

    private bool Verify(byte[] bytes) => bytes.Length == size &&
        Convert.ToHexString(SHA256.HashData(bytes)).Equals(hash, StringComparison.OrdinalIgnoreCase);

    private async Task<byte[]> Fetch() {
        string source = AssetUrl;
        string local = Environment.GetEnvironmentVariable("UTS_COSTUME_SOURCE");
        if (Uri.TryCreate(local, UriKind.Absolute, out var loopback) && loopback.Scheme == "http" &&
            loopback.Host == "127.0.0.1" && local.EndsWith("/", StringComparison.Ordinal))
            source = local;

        string error = await FileDownload.ToFile(source + file, CacheFile, size, hash, null, null, CancellationToken.None);
        if (error != null) throw new IOException(error);
        return File.ReadAllBytes(CacheFile);
    }

    internal static byte[] ReadEntry(ZipArchive archive, string name) {
        var entry = archive.GetEntry(name) ?? throw new InvalidDataException(name);
        using var stream = entry.Open();
        using var bytes = new MemoryStream((int)entry.Length);
        stream.CopyTo(bytes);
        return bytes.ToArray();
    }
}
