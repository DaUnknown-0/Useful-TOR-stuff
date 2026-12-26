// Useful TOR Stuff - Copyright (C) 2026 DaUnknown-0
// Licensed under GPL-3.0-or-later. See LICENSE for details.

/*
 * WhatsNew - after an update, the main menu shows what is new in each updated mod (User 2026-11-13).
 *
 * The versions of the mods in the UTS catalog (UTSModCatalog, own repositories only) are remembered in the
 * config ([Interface] Seen Versions). At the first main menu of a start, every mod whose loaded version
 * differs from the remembered one gets its release notes from the GitHub Atom feed (ReleaseFeed, the same
 * source the updaters read, not counted against the API limit): the notes of EVERY version between the
 * remembered and the loaded one, newest first, so a skipped version loses nothing.
 * One window for all of them (A17): the updated mods on the left, the notes of the chosen one on the right in
 * a scroll area, one button that closes it all. Up/Down change the mod, PageUp/PageDown and the wheel scroll.
 * The notes are laid out in pieces, one per frame: a long text at once is a hitch, and one label cannot hold
 * more than about 16,000 characters.
 * A fresh install (nothing remembered yet) only remembers and shows nothing. A release without notes, a
 * private repository or no network: nothing is shown for that mod, the version is remembered anyway.
 * Switch: [Interface] Whats New.
 */

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Il2CppInterop.Runtime.Attributes;
using UnityEngine;
using UnityEngine.UI;

namespace UsefulTORStuff {

    public class WhatsNew : MonoBehaviour {
        public static WhatsNew Instance { get; private set; }
        public WhatsNew(IntPtr ptr) : base(ptr) { }

        internal static BepInEx.Configuration.ConfigEntry<bool> Enabled;
        internal static BepInEx.Configuration.ConfigEntry<string> Seen;
        private const int MaxFeedPages = 5;      // of ten releases each
        private const float LoadSeconds = 20f;
        private const int PieceLines = 24, PieceChars = 2400;
        private const float TextSize = 19f, HeadSize = 26f;

        private sealed class Item {
            public CatalogEntry Entry;
            public string Version, Old;
            public List<ReleaseFeed.Entry> Releases;
            public bool Read;
            public GameObject Selected;
            public TMPro.TextMeshProUGUI Label;
        }
        private readonly List<Item> items = new List<Item>();
        private int chosen;
        private GameObject root;
        private static bool started;
        private ScrollRect scroll;
        private RectTransform content;
        private float contentY, contentWidth;
        // what of the chosen mod's text still has to be laid out: (text, is a version heading)
        private readonly Queue<(string Text, bool Head)> pieces = new Queue<(string, bool)>();

        internal static void Bind(BepInEx.Configuration.ConfigFile config) {
            Enabled = config.Bind("Interface", "Whats New", true, "After an update, show the release notes of each updated mod in the main menu.");
            Seen = config.Bind("Interface", "Seen Versions", "", "Mod versions the what's-new panel has already handled (guid=version;...).");
        }

        public void Awake() {
            if (Instance) Destroy(Instance);
            Instance = this;
        }

        public void Update() {
            try {
                if (root != null) {
                    if (MainMenu() == null || Input.GetKeyDown(KeyCode.Escape)) { Close(); return; }
                    LayOutPiece();
                    if (Input.GetKeyDown(KeyCode.DownArrow)) Choose(chosen + 1);
                    else if (Input.GetKeyDown(KeyCode.UpArrow)) Choose(chosen - 1);
                    else if (Input.GetKeyDown(KeyCode.PageDown)) ScrollBy(1f);
                    else if (Input.GetKeyDown(KeyCode.PageUp)) ScrollBy(-1f);
                    return;
                }
                if (started || Enabled == null || !Enabled.Value) return;
                if (MainMenu() == null) return;
                started = true;
                BepInEx.Unity.IL2CPP.Utils.MonoBehaviourExtensions.StartCoroutine(this, Collect());
            } catch { }
        }

        [HideFromIl2Cpp]
        private static MainMenuManager MainMenu() {
            try { return FindObjectOfType<MainMenuManager>(); } catch { return null; }
        }

        [HideFromIl2Cpp]
        private static Dictionary<string, string> ParseSeen() {
            var d = new Dictionary<string, string>();
            foreach (var part in (Seen?.Value ?? "").Split(';')) {
                int eq = part.IndexOf('=');
                if (eq > 0) d[part.Substring(0, eq)] = part.Substring(eq + 1);
            }
            return d;
        }

        [HideFromIl2Cpp]
        private IEnumerator Collect() {
            var seen = ParseSeen();
            bool fresh = seen.Count == 0;
            var changed = new List<Item>();
            // the exact version (4 parts for test builds) from the Mod Manager registry; BepInEx keeps only 3
            var registry = new Dictionary<string, string>();
            try {
                foreach (var m in ModManagerRegistry.GetAllMods())
                    if (m != null && !string.IsNullOrEmpty(m.Guid) && m.Version != null) registry[m.Guid] = m.Version.ToString();
            } catch { }
            foreach (var e in UTSModCatalog.Entries) {
                if (e.External) continue;
                string ver = null;
                if (!registry.TryGetValue(e.Guid, out ver)) {
                    try {
                        if (BepInEx.Unity.IL2CPP.IL2CPPChainloader.Instance.Plugins.TryGetValue(e.Guid, out var info) && info?.Metadata != null)
                            ver = info.Metadata.Version.ToString();
                    } catch { }
                }
                if (ver == null) continue;
                if (seen.TryGetValue(e.Guid, out var old) && old == ver) continue;
                if (!fresh && old != null) changed.Add(new Item { Entry = e, Version = ver, Old = old });
                seen[e.Guid] = ver;
            }
            // remembered right away: a crash or a closed game must not show the same notes forever
            Seen.Value = string.Join(";", seen.Select(kv => kv.Key + "=" + kv.Value));
            if (changed.Count == 0) yield break;
            // self tests photograph the main menu: UTS_NO_WHATSNEW=1 keeps the panel away (nothing else reads it)
            if (Environment.GetEnvironmentVariable("UTS_NO_WHATSNEW") == "1") yield break;

            var loads = changed.Select(i => Task.Run(() => Between(i.Entry.RepositoryOwner, i.Entry.RepositoryName, i.Old, i.Version))).ToList();
            var all = Task.WhenAll(loads);
            float until = Time.realtimeSinceStartup + LoadSeconds;
            while (!all.IsCompleted && Time.realtimeSinceStartup < until) yield return null;

            items.Clear();
            for (int i = 0; i < changed.Count; i++) {
                if (loads[i].IsFaulted)
                    UsefulTORStuffPlugin.Logger?.LogInfo($"[WhatsNew] {changed[i].Entry.DisplayName}: {loads[i].Exception?.GetBaseException().Message}");
                if (!loads[i].IsCompletedSuccessfully || loads[i].Result.Count == 0) continue;
                changed[i].Releases = loads[i].Result;
                items.Add(changed[i]);
            }
            if (items.Count > 0 && MainMenu() != null) Show();
        }

        /// The releases after `old` up to and including `now`, newest first, only those with notes. After a step
        /// back to an older version just that version's own notes. Runs outside the main thread.
        [HideFromIl2Cpp]
        private static async Task<List<ReleaseFeed.Entry>> Between(string owner, string repo, string old, string now) {
            var found = new List<(Version V, ReleaseFeed.Entry E)>();
            if (!Version.TryParse(now, out var to)) return new List<ReleaseFeed.Entry>();
            if (!Version.TryParse(old, out var from)) from = to;
            string after = null;
            for (int page = 0; page < MaxFeedPages; page++) {
                string url = ReleaseFeed.Url(owner, repo) + (after == null ? "" : "?after=" + Uri.EscapeDataString(after));
                var entries = ReleaseFeed.Parse(await ReleaseFeed.Text(url, $"UsefulTORStuff/{UsefulTORStuffPlugin.PluginVersion}").ConfigureAwait(false));
                bool reached = entries.Count < 10;
                foreach (var e in entries) {
                    if (!Version.TryParse((e.Tag ?? "").TrimStart('v', 'V'), out var v)) continue;
                    bool loaded = ReleaseFeed.Compare(v, to) == 0;
                    if (ReleaseFeed.Compare(v, from) <= 0) reached = true;
                    if (!loaded && (ReleaseFeed.Compare(v, to) > 0 || ReleaseFeed.Compare(v, from) <= 0)) continue;
                    if (!string.IsNullOrWhiteSpace(e.Notes) && !found.Exists(f => f.E.Tag == e.Tag)) found.Add((v, e));
                }
                if (reached) break;
                after = entries[entries.Count - 1].Tag;
            }
            found.Sort((a, b) => ReleaseFeed.Compare(b.V, a.V));
            return found.Select(f => f.E).ToList();
        }

        [HideFromIl2Cpp]
        private void Close() {
            if (root != null) { Destroy(root); root = null; }
            scroll = null; content = null;
            pieces.Clear(); items.Clear();
        }

        // ---- the window ----

        [HideFromIl2Cpp]
        private void Show() {
            try {
                const float W = 1500f, H = 900f, Edge = 34f, Foot = 112f;
                float listW = items.Count > 1 ? 350f : 0f;   // one mod needs no list
                root = VanillaUI.Canvas("UTSWhatsNew", 9600, true);
                VanillaUI.Backdrop(root, null);
                var panel = VanillaUI.CenterPanel(root, new Vector2(W, H));
                // Title returns the (negative) offset below the title
                float top = VanillaUI.Title(panel, UTSLocalization.Tr("uts.whatsnew.header")) - 8f;

                float rowH = Mathf.Min(74f, (H + top - Foot) / Mathf.Max(1, items.Count));
                for (int i = 0; items.Count > 1 && i < items.Count; i++) {
                    var item = items[i];
                    int index = i;
                    var row = VanillaUI.Box(panel, new Vector2(Edge, top - i * rowH), new Vector2(listW - 14f, rowH - 6f));
                    item.Selected = VanillaUI.Box(row, Vector2.zero, new Vector2(listW - 14f, rowH - 6f), VanillaUI.FieldLight);
                    var bar = VanillaUI.Rounded(item.Selected, VanillaUI.Teal, 4);
                    var brt = VanillaUI.Rect(bar, new Vector2(0, 0), new Vector2(0, 1), new Vector2(0, 0.5f));
                    brt.sizeDelta = new Vector2(7f, -8f); brt.anchoredPosition = new Vector2(4f, 0f);
                    item.Label = VanillaUI.Label(row, item.Entry.ShortName, 22f, Color.white, Vector2.zero, Vector2.one, new Vector2(0.5f, 0.5f),
                                                 Vector2.zero, new Vector2(-40f, 0f), TMPro.TextAlignmentOptions.Left);
                    item.Label.enableWordWrapping = false;
                    var ver = VanillaUI.Label(row, item.Version, 17f, VanillaUI.Muted, Vector2.zero, Vector2.one, new Vector2(0.5f, 0.5f),
                                              Vector2.zero, new Vector2(-36f, 0f), TMPro.TextAlignmentOptions.Right);
                    ver.enableWordWrapping = false;
                    VanillaUI.Clickable(row, () => Choose(index));
                }

                var box = VanillaUI.Box(panel, new Vector2(Edge + listW, top), new Vector2(W - 2 * Edge - listW, H + top - Foot));
                scroll = VanillaUI.ScrollArea(box, new Vector2(20f, 12f), new Vector2(-12f, -12f), out content);
                contentWidth = W - 2 * Edge - listW - 20f - 12f - VanillaUI.ScrollbarWidth - 12f;

                bool many = items.Count > 1;
                VanillaUI.Button(panel, UTSLocalization.Tr(many ? "uts.whatsnew.all_read" : "uts.whatsnew.close"), new Vector2(230, 30), new Vector2(400, 60),
                                 VanillaUI.Green, Close);
                VanillaUI.Button(panel, UTSLocalization.Tr("uts.whatsnew.open"), new Vector2(-230, 30), new Vector2(400, 60), VanillaUI.Blue, () => {
                    try {
                        var it = items[chosen];
                        Application.OpenURL($"https://github.com/{it.Entry.RepositoryOwner}/{it.Entry.RepositoryName}/releases");
                    } catch { }
                });
                chosen = -1;
                Choose(0);
            } catch (Exception e) {
                UsefulTORStuffPlugin.Logger?.LogWarning($"[WhatsNew] panel failed: {e.Message}");
                Close();
            }
        }

        [HideFromIl2Cpp]
        private void Choose(int index) {
            if (index < 0 || index >= items.Count || index == chosen || content == null) return;
            chosen = index;
            for (int i = 0; i < items.Count; i++) {
                if (i == index) items[i].Read = true;
                if (items[i].Selected != null) items[i].Selected.SetActive(i == index);
                if (items[i].Label != null) items[i].Label.color = items[i].Read && i != index ? VanillaUI.Muted : Color.white;
            }
            pieces.Clear();
            for (int i = content.childCount - 1; i >= 0; i--) Destroy(content.GetChild(i).gameObject);
            contentY = -4f;
            content.sizeDelta = Vector2.zero;
            content.anchoredPosition = Vector2.zero;
            foreach (var release in items[index].Releases) {
                string tag = (release.Tag ?? "").TrimStart('v', 'V');
                string date = DateTime.TryParse(release.Updated, null, System.Globalization.DateTimeStyles.RoundtripKind, out var d) ? d.ToString("yyyy-MM-dd") : "";
                pieces.Enqueue(($"{UTSLocalization.Tr("uts.whatsnew.title", items[index].Entry.DisplayName, tag)}  <size=65%><color=#B3B3B3>{date}</color></size>", true));
                foreach (var piece in Pieces(release.Notes)) pieces.Enqueue((piece, false));
            }
            LayOutPiece();
            LayOutPiece();
        }

        /// The notes in pieces of a few lines, without blank runs and without anything TMP would read as markup.
        [HideFromIl2Cpp]
        private static List<string> Pieces(string notes) {
            var result = new List<string>();
            var cur = new StringBuilder();
            int lines = 0;
            bool blank = true;
            foreach (var raw in (notes ?? "").Replace("\r", "").Split('\n')) {
                string line = raw.TrimEnd().Replace("<", "‹").Replace(">", "›");
                if (line.Length == 0 && blank) continue;
                blank = line.Length == 0;
                if (lines > 0 && (lines >= PieceLines || cur.Length + line.Length > PieceChars)) {
                    result.Add(cur.ToString());
                    cur.Clear();
                    lines = 0;
                }
                if (lines++ > 0) cur.Append('\n');
                cur.Append(line);
            }
            if (cur.Length > 0) result.Add(cur.ToString().TrimEnd('\n'));
            return result;
        }

        [HideFromIl2Cpp]
        private void LayOutPiece() {
            if (content == null || pieces.Count == 0) return;
            var (text, head) = pieces.Dequeue();
            if (head && contentY < -10f) contentY -= 26f;
            var t = VanillaUI.Text(content.gameObject, text, head ? HeadSize : TextSize, Color.white, new Vector2(0f, contentY), new Vector2(contentWidth, 40f));
            t.overflowMode = TMPro.TextOverflowModes.Overflow;
            if (head) t.color = VanillaUI.TealBright;
            float h = t.GetPreferredValues(text, contentWidth, 0f).y + 2f;
            t.rectTransform.sizeDelta = new Vector2(contentWidth, h);
            contentY -= h + (head ? 8f : 0f);
            content.sizeDelta = new Vector2(0f, -contentY + 16f);
        }

        [HideFromIl2Cpp]
        private void ScrollBy(float pages) {
            if (scroll == null || content == null) return;
            float view = scroll.viewport.rect.height, room = content.rect.height - view;
            if (room <= 0f) return;
            scroll.verticalNormalizedPosition = Mathf.Clamp01(scroll.verticalNormalizedPosition - pages * view * 0.9f / room);
        }
    }
}
