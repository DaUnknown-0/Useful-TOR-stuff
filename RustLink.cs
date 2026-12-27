// Forgotten Fixes - Copyright (C) 2026 DaUnknown-0
// Licensed under GPL-3.0-or-later. See LICENSE for details.

/*
 * RustLink - the way from the repository of a C# mod to the one with its Rust version. The old repository holds a small file,
 * rust.json on the main branch: {"repo": "DaUnknown-0/FF-rust", "channel": "test"}. "channel" is "test" (the newest of all
 * releases) or "full" (full releases only). So the Rust version can move without a new release of the C# mod.
 *
 * Works the same for every mod: the file always lies in the repository its C# releases come from. It only names a repository, and
 * only one of the same owner counts. The addresses are built here, nothing else from the file is ever used.
 */

using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace UsefulTORStuff
{
    internal static class RustLink
    {
        public const string Owner = "DaUnknown-0", File = "rust.json";
        private static readonly Regex Repo = new Regex(@"^DaUnknown-0/([A-Za-z0-9_-][A-Za-z0-9._-]{0,99})\z");

        public static string Url(string oldRepo) => $"{ReleaseFeed.Web}/{Owner}/{oldRepo}/raw/main/{File}";

        /// <summary>Name of the repository, null when the file says nothing usable. Throws like ReleaseFeed.Text when it cannot be read.</summary>
        public static async Task<(string repo, bool fullOnly)> Find(string oldRepo, string userAgent) =>
            Parse(await ReleaseFeed.Text(Url(oldRepo), userAgent).ConfigureAwait(false));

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
    }
}
