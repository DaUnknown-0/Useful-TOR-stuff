// Forgotten Fixes - Copyright (C) 2026 DaUnknown-0
// Licensed under GPL-3.0-or-later. See LICENSE for details.
// Copy of a file shared by several mods: change the original (Shared/FileDownload.cs), not this one.

/*
 * FileDownload - fetch one file straight to disk: never as a whole in memory, never on the main thread.
 *
 *   string error = FileDownload.ToFile(url, path, size, sha256, userAgent, progress, cancel).Result;   null = done
 *
 *   - Streams into <path>.part and counts the SHA-256 on the way. The file moves to its place only when size and checksum
 *     are right, so a broken download never replaces a good file.
 *   - No limit for the whole download (a 60 MB film takes minutes on a slow line). Only a standstill ends it: no byte
 *     for StallSeconds.
 *   - size <= 0: unknown, not checked. sha256 null: not checked.
 *   - announced (optional) gets the length the server names, for a progress bar when the size is not known beforehand.
 *   - One try per call; when and how often to try again is up to the caller (see Retry).
 * Call it from Task.Run and let the coroutine wait for the task: IL2CPP objects do not belong in here.
 */

using System;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace UsefulTORStuff
{
    internal static class FileDownload
    {
        public const int StallSeconds = 45;

        private static readonly HttpClient http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };

        /// <summary>HTTP answers after which another try in this session makes no sense.</summary>
        public static bool Pointless(string error) => error == "HTTP 401" || error == "HTTP 403" || error == "HTTP 404";

        /// <summary>Seconds to wait before try number <paramref name="tries"/> + 1 (10, 30, 90, then 300).</summary>
        public static int Retry(int tries) => tries <= 1 ? 10 : tries == 2 ? 30 : tries == 3 ? 90 : 300;

        public static async Task<string> ToFile(string url, string path, long size, string sha256, string userAgent,
            Action<long> progress, CancellationToken cancel, Action<long> announced = null)
        {
            string part = path + ".part";
            using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path)));
                stall.CancelAfter(TimeSpan.FromSeconds(StallSeconds));
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                if (!string.IsNullOrEmpty(userAgent)) request.Headers.UserAgent.ParseAdd(userAgent);
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stall.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) return $"HTTP {(int)response.StatusCode}";
                if (response.Content.Headers.ContentLength is long length) announced?.Invoke(length);
                long got = 0;
                using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                {
                    using (var source = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false))
                    using (var target = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
                    {
                        var buffer = new byte[1 << 16];
                        int n;
                        while ((n = await source.ReadAsync(buffer, 0, buffer.Length, stall.Token).ConfigureAwait(false)) > 0)
                        {
                            stall.CancelAfter(TimeSpan.FromSeconds(StallSeconds));
                            got += n;
                            if (size > 0 && got > size) return $"more than the expected {size} bytes";
                            hash.AppendData(buffer, 0, n);
                            target.Write(buffer, 0, n);
                            progress?.Invoke(got);
                        }
                    }
                    if (size > 0 && got != size) return $"size {got} instead of {size}";
                    if (size <= 0 && response.Content.Headers.ContentLength is long told && told != got) return $"size {got} instead of {told}";
                    if (!string.IsNullOrEmpty(sha256)
                        && !string.Equals(Convert.ToHexString(hash.GetHashAndReset()), sha256.Trim(), StringComparison.OrdinalIgnoreCase))
                        return "checksum does not match";
                }
                File.Move(part, path, true);
                return null;
            }
            catch (OperationCanceledException) { return cancel.IsCancellationRequested ? "cancelled" : $"no data for {StallSeconds} s"; }
            catch (Exception e) { return e.GetBaseException().Message; }
            finally
            {
                try { if (File.Exists(part)) File.Delete(part); } catch { }
            }
        }
    }
}
