// Forgotten Fixes - Copyright (C) 2026 DaUnknown-0
// Licensed under GPL-3.0-or-later. See LICENSE for details.
// Copy of a file shared by several mods: change the original (Shared/ReleaseFeed.cs), not this one.

/*
 * ReleaseFeed - which releases a mod has, and which of them an installed copy should move to.
 *
 * The list comes from GitHub's Atom feed (github.com/<owner>/<repo>/releases.atom), not from the REST API:
 * api.github.com allows 60 unauthenticated requests per hour and IP, and every mod's updater asks once per game
 * start. The feed does not count against that, and neither does a download from github.com/.../releases/download.
 *
 * The feed carries what the updaters need: tag, title and release notes. The channel follows from the tag, vX.Y.Z is
 * stable and vX.Y.Z.W a test version. One page holds the newest 10 releases only. With ten or more test versions since
 * the last stable that stable is on the next page (releases.atom?after=<tag>), so Load() turns pages until it has one.
 * Only when the feed cannot be read, or five pages hold no stable, the API is asked once.
 *
 * The feed has no asset list. The download URL is built from the tag and the plugin's file name; a release whose build
 * failed answers 404 and the update fails cleanly.
 *
 * No Unity in here: _rework/durchgang-20261226/bau/UPD/test runs this file as it is.
 */

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace UsefulTORStuff
{
    internal static class ReleaseFeed
    {
        public sealed class Entry
        {
            public string Tag;
            public string Title;
            public string Notes;      // plain text, Markdown-like bullets
            public string Updated;    // ISO 8601
        }

        // Only the test program changes these.
        internal static string Web = "https://github.com";
        internal static string Api = "https://api.github.com";

        private const int PageSize = 10;
        private const int MaxPages = 5;
        private static readonly HttpClient Http = new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All })
            { Timeout = TimeSpan.FromSeconds(30) };

        public static string Url(string owner, string repo) => $"{Web}/{owner}/{repo}/releases.atom";

        public static string ApiUrl(string owner, string repo) => $"{Api}/repos/{owner}/{repo}/releases?per_page=100";

        public static string DownloadUrl(string owner, string repo, string tag, string asset) =>
            $"{Web}/{owner}/{repo}/releases/download/{Uri.EscapeDataString(tag)}/{Uri.EscapeDataString(asset)}";

        // ---- the list ----

        /// <summary>The releases of a repository, newest first, with the newest stable among them if there is one. Throws when
        /// neither the feed nor the API answers.</summary>
        public static async Task<List<GithubRelease>> Load(string owner, string repo, string asset, string userAgent)
        {
            var found = new List<GithubRelease>();
            bool complete = false;
            try
            {
                string after = null;
                for (int page = 0; page < MaxPages && !complete; page++)
                {
                    string url = Url(owner, repo) + (after == null ? "" : "?after=" + Uri.EscapeDataString(after));
                    var entries = Parse(await Text(url, userAgent).ConfigureAwait(false));
                    // nothing, or the same page again: paging is not to be trusted, the API decides
                    if (entries.Count == 0 || found.Exists(r => r.Tag == entries[0].Tag)) break;
                    foreach (var e in entries) found.Add(FromTag(owner, repo, e.Tag, asset, e));
                    after = entries[entries.Count - 1].Tag;
                    complete = entries.Count < PageSize || Latest(found, asset, true) != null;
                }
            }
            catch (Exception) when (!complete) { /* the API below answers instead */ }

            if (!complete)
            {
                try
                {
                    var all = await LoadApi(owner, repo, asset, userAgent).ConfigureAwait(false);
                    if (all.Count > 0) found = all;
                }
                catch (Exception) when (found.Count > 0) { /* the pages that were read are better than nothing */ }
            }
            found.Sort((a, b) => Compare(b.Version, a.Version));
            return found;
        }

        /// <summary>The same list from the REST API (for repositories with another tag scheme, and as the last resort).</summary>
        public static async Task<List<GithubRelease>> LoadApi(string owner, string repo, string asset, string userAgent)
        {
            // rate-limited, GitHub answers 403 with an object instead of an array: both end in an exception here
            var all = JsonSerializer.Deserialize<List<GithubRelease>>(await Text(ApiUrl(owner, repo), userAgent).ConfigureAwait(false))
                      ?? new List<GithubRelease>();
            all.RemoveAll(r => r == null || r.Draft || string.IsNullOrEmpty(r.Tag));
            foreach (var r in all)
            {
                var file = r.Assets?.Find(a => a != null && a.Name == asset);
                // never a URL that came over the network
                if (file != null) file.DownloadUrl = DownloadUrl(owner, repo, r.Tag, asset);
            }
            return all;
        }

        /// <summary>A release known by its tag alone.</summary>
        public static GithubRelease FromTag(string owner, string repo, string tag, string asset, Entry entry = null) => new GithubRelease
        {
            Tag = tag, Name = entry?.Title, Description = entry?.Notes, PublishedAt = entry?.Updated,
            Assets = new List<GithubAsset> { new GithubAsset { Name = asset, DownloadUrl = DownloadUrl(owner, repo, tag, asset) } }
        };

        /// <summary>A small text from GitHub. Throws on every error status and after 30 seconds.</summary>
        public static async Task<string> Text(string url, string userAgent)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("User-Agent", userAgent);   // GitHub turns clients without one away
            using var response = await Http.SendAsync(request).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        }

        // ---- which one ----

        /// <summary>Order of the tags as they are cut: a test version vX.Y.Z.W FOLLOWS the stable vX.Y.Z it builds on and comes
        /// before vX.Y.(Z+1), e.g. 1.4.9 &lt; 1.4.9.1 &lt; 1.4.9.2 &lt; 1.4.10. A missing part counts as 0. Above 0: a is newer.</summary>
        public static int Compare(Version a, Version b)
        {
            int c = a.Major.CompareTo(b.Major);
            if (c == 0) c = Math.Max(0, a.Minor).CompareTo(Math.Max(0, b.Minor));
            if (c == 0) c = Math.Max(0, a.Build).CompareTo(Math.Max(0, b.Build));
            if (c == 0) c = Math.Max(0, a.Revision).CompareTo(Math.Max(0, b.Revision));
            return c;
        }

        /// <summary>The newest release of one channel that carries the file, or null.</summary>
        public static GithubRelease Latest(List<GithubRelease> releases, string asset, bool stable)
        {
            GithubRelease newest = null;
            if (releases == null) return null;
            foreach (var r in releases)
            {
                if (r == null || r.Draft || !r.IsVersion || stable == (r.Version.Revision > 0) || r.Find(asset) == null) continue;
                if (newest == null || Compare(r.Version, newest.Version) > 0) newest = r;
            }
            return newest;
        }

        /// <summary>The release a channel points at. Stable: the newest stable. Test: the newest of BOTH channels, because the
        /// test channel must never fall behind a newer stable.</summary>
        public static GithubRelease Target(List<GithubRelease> releases, string asset, bool stable)
        {
            var full = Latest(releases, asset, true);
            if (stable) return full;
            var test = Latest(releases, asset, false);
            if (test == null || full == null) return test ?? full;
            return Compare(test.Version, full.Version) > 0 ? test : full;
        }

        // ---- the Atom document ----

        private static readonly Regex EntryRx = new Regex(@"<entry>(.*?)</entry>", RegexOptions.Singleline);
        private static readonly Regex TagRx = new Regex(@"<link[^>]*href=""[^""]*/releases/tag/([^""]+)""", RegexOptions.Singleline);
        private static readonly Regex TitleRx = new Regex(@"<title>(.*?)</title>", RegexOptions.Singleline);
        private static readonly Regex UpdatedRx = new Regex(@"<updated>(.*?)</updated>", RegexOptions.Singleline);
        private static readonly Regex ContentRx = new Regex(@"<content[^>]*>(.*?)</content>", RegexOptions.Singleline);

        /// <summary>The entries of a releases.atom document, newest first; empty when it is not one.</summary>
        public static List<Entry> Parse(string xml)
        {
            var list = new List<Entry>();
            if (string.IsNullOrEmpty(xml) || xml.IndexOf("<feed", StringComparison.Ordinal) < 0) return list;
            foreach (Match m in EntryRx.Matches(xml))
            {
                string body = m.Groups[1].Value;
                var tag = TagRx.Match(body);
                if (!tag.Success) continue;
                var e = new Entry
                {
                    Tag = Uri.UnescapeDataString(WebUtility.HtmlDecode(tag.Groups[1].Value)),
                    Title = WebUtility.HtmlDecode(TitleRx.Match(body).Groups[1].Value).Trim(),
                    Updated = UpdatedRx.Match(body).Groups[1].Value.Trim(),
                };
                // content is HTML escaped once more inside the XML
                var c = ContentRx.Match(body);
                e.Notes = c.Success ? HtmlToText(WebUtility.HtmlDecode(c.Groups[1].Value)) : "";
                list.Add(e);
            }
            return list;
        }

        // the rendered release notes back to plain text: headings and paragraphs as lines, list items as "- "
        private static string HtmlToText(string html)
        {
            string s = html;
            s = Regex.Replace(s, @"<\s*br\s*/?>", "\n", RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"<\s*li[^>]*>", "\n- ", RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"</\s*(p|h[1-6]|li|ul|ol|div|pre)\s*>", "\n", RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"<[^>]+>", "");
            s = WebUtility.HtmlDecode(s);
            s = Regex.Replace(s, @"[ \t]+\n", "\n");
            s = Regex.Replace(s, @"\n{3,}", "\n\n");
            return s.Trim();
        }
    }

    /// <summary>One release, as the API's JSON describes it. TOR has a class of the same name whose version throws on a tag
    /// that is no version; this one reads such a tag as 0.0.0.0 and never offers it.</summary>
    public class GithubRelease
    {
        [JsonPropertyName("tag_name")] public string Tag { get; set; }
        [JsonPropertyName("name")] public string Name { get; set; }
        [JsonPropertyName("draft")] public bool Draft { get; set; }
        [JsonPropertyName("prerelease")] public bool Prerelease { get; set; }
        [JsonPropertyName("published_at")] public string PublishedAt { get; set; }
        [JsonPropertyName("body")] public string Description { get; set; }
        [JsonPropertyName("assets")] public List<GithubAsset> Assets { get; set; }

        private static readonly Version None = new Version(0, 0, 0, 0);
        private Version version;

        [JsonIgnore]
        public Version Version =>
            version ??= Version.TryParse((Tag ?? "").Replace("v", ""), out var v) ? v : None;

        [JsonIgnore]
        public bool IsVersion => !ReferenceEquals(Version, None);

        /// <summary>The file with exactly this name (never the .sha256 beside it), or null.</summary>
        public GithubAsset Find(string asset) => Assets?.Find(a => a != null && a.Name == asset);
    }

    public class GithubAsset
    {
        [JsonPropertyName("name")] public string Name { get; set; }
        [JsonPropertyName("size")] public long Size { get; set; }      // 0 = unknown (the feed has no sizes)
        [JsonPropertyName("browser_download_url")] public string DownloadUrl { get; set; }
    }
}
