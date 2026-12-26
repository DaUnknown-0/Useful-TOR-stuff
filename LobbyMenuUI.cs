// Useful TOR Stuff - Copyright (C) 2026 DaUnknown-0
// Licensed under GPL-3.0-or-later. See LICENSE for details.

/*
 * LobbyMenuUI - one tile in the bottom-left lobby corner that opens a menu with every lobby panel.
 *
 * Until 2026-10-05 each panel (newcomer shield, early-death shield, session stats, replay, UC's colour
 * grant) brought its own wide button, and the row along the bottom edge ran across half the screen.
 * Now the panels register an entry here (label, visibility, click) and only this tile sits in the
 * corner. The mod sync tile stays on its own: it is a warning for guests, and its chat notice points
 * at it.
 *
 * Look (VanillaUI): the tile is the game's own square corner button with a three-bar glyph; the menu
 * is a lobby-pane card above it. Since 2026-12-25 the entries are grouped (a host with every mod has up
 * to 19 of them, one wide button each ran off the top of the screen) and the player picks one of three
 * layouts with the small switch at the top right, stored locally ([LobbyMenu] Layout):
 *   0 sections   two columns under four headings (default)
 *   1 tabs       one heading at a time, the smallest card; the last tab is remembered
 *   2 tiles      a grid of symbols (MenuGlyphs)
 * Offers that go away once used (settings rescue, evening plan, preset suggestion) are a green line on top.
 * A state in brackets at the end of a label, "Omens (on)", is shown at the right edge. Whatever is in it,
 * the card is scaled down until it fits above the tile.
 *
 * Other mods: UTS publishes LobbyMenu.Add under AddKey as an
 * Action<string, int, Func<bool>, Func<string>, Action, Color> (id, order, visible, label, click,
 * colour). UC's colour grant uses it and falls back to its own button without UTS. For a UC from
 * before the menu, NextFreeX still points right of this tile so its button does not cover it.
 */

using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;

namespace UsefulTORStuff {

    public static class LobbyMenu {
        public const string AddKey = "UTS.LobbyMenu.Add";
        public const string NextFreeXKey = "UTS.LobbyButtons.NextFreeX";

        internal sealed class Entry {
            public string Id;
            public int Order;
            public Func<bool> Visible;
            public Func<string> Label;
            public Action Click;
            public Color Color;
        }

        internal static readonly List<Entry> Entries = new List<Entry>();

        // Things that want a look, per entry (UTS-internal; the AppDomain contract stays unchanged):
        // the tile shows their sum as a badge.
        internal static readonly Dictionary<string, Func<int>> Badges = new Dictionary<string, Func<int>>();

        internal static int BadgeCount() {
            int n = 0;
            foreach (var kv in Badges) {
                var e = Entries.Find(x => x.Id == kv.Key);
                if (e == null || !IsVisible(e)) continue;
                try { n += Math.Max(0, kv.Value()); } catch { }
            }
            return n;
        }

        /// <summary>Adds or replaces (same id) a menu entry. Lower order comes first.</summary>
        public static void Add(string id, int order, Func<bool> visible, Func<string> label, Action click, Color color) {
            if (string.IsNullOrEmpty(id) || label == null || click == null) return;
            Entries.RemoveAll(e => e.Id == id);
            Entries.Add(new Entry { Id = id, Order = order, Visible = visible, Label = label, Click = click, Color = color });
            Entries.Sort((a, b) => a.Order.CompareTo(b.Order));
        }

        internal static void Publish() {
            try {
                AppDomain.CurrentDomain.SetData(AddKey,
                    new Action<string, int, Func<bool>, Func<string>, Action, Color>(Add));
            } catch { }
        }

        internal static bool IsVisible(Entry e) {
            if (UIGallery.Active) return true;
            try { return e.Visible == null || e.Visible(); } catch { return false; }
        }

        internal static string LabelOf(Entry e) {
            try { return e.Label() ?? ""; } catch { return ""; }
        }

        // ---- groups: by id here, so the entries of other mods need no new contract; unknown ones are extras ----
        internal const int Offer = -1, Host = 0, Round = 1, Look = 2, Extras = 3, Groups = 4;
        internal static readonly string[] GroupKeys = { "uts.lobbymenu.group_host", "uts.lobbymenu.group_round", "uts.lobbymenu.group_look", "uts.lobbymenu.group_extras" };

        internal static int GroupOf(Entry e) {
            switch (e.Id) {
                case "hosttools.rescue": case "hosttools.plan": case "hostfix.presets.offer": return Offer;
                case "hosttools.panel": case "uts.presets": case "uts.lastround": case "uts.connections": case "uts.newcomershield": case "uts.consent": return Host;
                case "uts.earlydeath": return Fast.AmHost ? Host : Round;   // guests see the numbers of the round there
                case "uts.settingssearch": case "uts.sessionstats": case "uts.replay": return Round;
                case "uts.draftmusic": case "uc.colorgrant": case "uts.trailer": case "halloween.radiomic": return Look;
                default: return Extras;
            }
        }

        /// <summary>"Omens (on)" -> "Omens" and "on".</summary>
        internal static (string Name, string State) Split(string label) {
            label = label.Trim();
            int open = label.EndsWith(")") ? label.LastIndexOf(" (", StringComparison.Ordinal) : -1;
            return open > 0 ? (label.Substring(0, open), label.Substring(open + 2, label.Length - open - 3)) : (label, "");
        }
    }

    public class LobbyMenuUI : MonoBehaviour {
        public static LobbyMenuUI Instance { get; private set; }

        public LobbyMenuUI(IntPtr ptr) : base(ptr) { }

        private const float Gap = 12f, Pad = 22f, RowH = 46f, RowStep = 53f, HeadH = 32f, ColGap = 8f;
        private const float SectionsW = 600f, TabsW = 560f, TileW = 142f, TileH = 112f, TileStep = 8f;
        private const int TileColumns = 6;

        // ---- layout (local, per player) ----
        internal const int Sections = 0, Tabs = 1, Tiles = 2;
        private static readonly string[] LayoutGlyphs = { "layout.sections", "layout.tabs", "layout.tiles" };
        private static BepInEx.Configuration.ConfigEntry<int> layout, lastTab;

        internal static void Bind(BepInEx.Configuration.ConfigFile config) {
            layout = config.Bind("LobbyMenu", "Layout", Sections, "Lobby menu: 0 = sections in two columns, 1 = tabs, 2 = tiles with symbols. The switch at the top right of the menu changes it.");
            lastTab = config.Bind("LobbyMenu", "Tab", LobbyMenu.Host, "Lobby menu, tab layout: the tab that was open last.");
        }

        internal static int LayoutNow => layout == null || layout.Value < Sections || layout.Value > Tiles ? Sections : layout.Value;
        [HideFromIl2Cpp] internal void DiagLayout(int value) { layout.Value = value; if (menuRoot != null) Rebuild(); }
        [HideFromIl2Cpp] internal void DiagTab(int value) { lastTab.Value = value; if (menuRoot != null) Rebuild(); }

        private GameObject buttonRoot;
        private RectTransform buttonRect;
        private GameObject menuRoot;
        private RectTransform cardRect;
        private float openedAt;
        private float nextPoll;
        private string shownKey = "";
        private float cardScale = 1f;
        // State null: the whole label goes into Text
        private readonly List<(LobbyMenu.Entry Entry, TMPro.TextMeshProUGUI Text, TMPro.TextMeshProUGUI State)> rows =
            new List<(LobbyMenu.Entry, TMPro.TextMeshProUGUI, TMPro.TextMeshProUGUI)>();

        public void Awake() {
            if (Instance) Destroy(Instance);
            Instance = this;
            LobbyMenu.Publish();
        }

        public void Update() {
            bool overlay = SettingsOverlayView.OverlayOpen();
            if (overlay) {
                if (Fast.Shown(buttonRoot)) buttonRoot.SetActive(false);
                Close();
                return;
            }
            if (menuRoot != null) {
                Animate();
                if (Input.GetKeyDown(KeyCode.Escape)) { Close(); return; }
            }
            // Tab opens and closes the menu (not while the chat takes the keyboard)
            if (Fast.Shown(buttonRoot) && Input.GetKeyDown(KeyCode.Tab) && !ChatOpen()) { Toggle(); return; }

            if (Time.realtimeSinceStartup < nextPoll) return;
            nextPoll = Time.realtimeSinceStartup + 0.5f;

            var visible = LobbyScreen.Exists
                ? LobbyMenu.Entries.Where(LobbyMenu.IsVisible).ToList()
                : new List<LobbyMenu.Entry>();
            bool show = visible.Count > 0;

            if (show && buttonRoot == null) BuildButton();
            Vector2 pos = UTSModSyncUI.LobbySlot(0);
            if (buttonRoot != null) {
                if (Fast.ActiveSelf(buttonRoot) != show) buttonRoot.SetActive(show);
                if (buttonRect != null) buttonRect.anchoredPosition = pos;
                if (show) UpdateBadge();
            }
            // a UC from before the menu places its own button here: right of ours
            try { AppDomain.CurrentDomain.SetData(LobbyMenu.NextFreeXKey, pos.x + (show ? UTSModSyncUI.TileSize + 8f : 0f)); } catch { }

            if (menuRoot == null) return;
            if (!show) { Close(); return; }
            string key = string.Join("|", visible.Select(e => e.Id));
            if (key != shownKey) { Rebuild(); return; }
            RefreshLabels();
            if (cardRect != null) cardRect.anchoredPosition = CardPos();
        }

        [HideFromIl2Cpp]
        public void Toggle() {
            if (menuRoot != null) Close();
            else Open();
        }

        private Image badgeImage;
        private TMPro.TextMeshProUGUI badgeText;

        [HideFromIl2Cpp]
        private void UpdateBadge() {
            if (badgeImage == null) return;
            int n = LobbyMenu.BadgeCount();
            bool show = n > 0 && menuRoot == null;
            if (Fast.ActiveSelf(badgeImage.gameObject) != show) badgeImage.gameObject.SetActive(show);
            if (show) VanillaUI.SetText(badgeText, n > 9 ? "9+" : n.ToString());
        }

        private static bool ChatOpen() {
            try {
                if (!DestroyableSingleton<HudManager>.InstanceExists) return false;
                var chat = HudManager.Instance.Chat;
                return chat != null && chat.IsOpenOrOpening;
            } catch { return false; }
        }

        [HideFromIl2Cpp]
        public void Close() {
            if (menuRoot != null) { Destroy(menuRoot); menuRoot = null; }
            cardRect = null;
            rows.Clear();
            shownKey = "";
        }

        // ====================================================================
        // The corner tile
        // ====================================================================
        [HideFromIl2Cpp]
        private void BuildButton() {
            try {
                buttonRoot = VanillaUI.Canvas("UTSLobbyMenuButton", 9000, false);
                var tile = VanillaUI.Tile(buttonRoot, UTSModSyncUI.TileSize, VanillaUI.GlyphMenu(), new Color(0.9f, 0.92f, 0.94f), Toggle);
                buttonRect = tile.GetComponent<RectTransform>();
                buttonRect.anchoredPosition = UTSModSyncUI.LobbySlot(0);

                // badge, top right: how many things in the menu want a look (LobbyMenu.Badges)
                var badge = new GameObject("Badge");
                badge.transform.SetParent(tile.transform, false);
                var brt = VanillaUI.Rect(badge, new Vector2(1, 1), new Vector2(1, 1), new Vector2(0.5f, 0.5f));
                brt.anchoredPosition = new Vector2(-10f, -10f); brt.sizeDelta = new Vector2(30f, 30f);
                badgeImage = badge.AddComponent<Image>();
                badgeImage.sprite = VanillaUI.Circle();
                badgeImage.color = VanillaUI.Red;
                badgeImage.raycastTarget = false;
                badgeText = VanillaUI.Label(badge, "", 17f, Color.white, Vector2.zero, Vector2.one, new Vector2(0.5f, 0.5f),
                                            Vector2.zero, Vector2.zero, TMPro.TextAlignmentOptions.Center, TMPro.FontStyles.Bold);
                badge.SetActive(false);
            } catch (Exception ex) {
                UsefulTORStuffPlugin.Logger?.LogWarning($"[LobbyMenu] button failed: {ex.Message}");
                if (buttonRoot != null) Destroy(buttonRoot);
                buttonRoot = null; buttonRect = null;
            }
        }

        // ====================================================================
        // The menu: a card above the tile, one button per entry
        // ====================================================================
        [HideFromIl2Cpp]
        private Vector2 CardPos() {
            Vector2 b = buttonRect != null ? buttonRect.anchoredPosition : UTSModSyncUI.LobbySlot(0);
            return new Vector2(b.x, b.y + UTSModSyncUI.TileSize + Gap);
        }

        [HideFromIl2Cpp]
        private void Rebuild() {
            float at = openedAt;
            Close();
            Open();
            openedAt = at;   // no second pop
            Animate();
        }

        [HideFromIl2Cpp]
        private void Open() {
            var visible = LobbyMenu.Entries.Where(LobbyMenu.IsVisible).ToList();
            if (visible.Count == 0) return;
            try {
                menuRoot = VanillaUI.Canvas("UTSLobbyMenu", 9400, true);

                // anywhere outside the card closes the menu
                var catcher = new GameObject("Outside");
                catcher.transform.SetParent(menuRoot.transform, false);
                VanillaUI.Stretch(catcher);
                catcher.AddComponent<Image>().color = new Color(0, 0, 0, 0.001f);
                catcher.AddComponent<Button>().onClick.AddListener((UnityEngine.Events.UnityAction)Close);

                var offers = visible.Where(e => LobbyMenu.GroupOf(e) == LobbyMenu.Offer).ToList();
                var groups = new List<(int Group, List<LobbyMenu.Entry> Entries)>();
                for (int g = 0; g < LobbyMenu.Groups; g++) {
                    var list = visible.Where(e => LobbyMenu.GroupOf(e) == g).ToList();
                    if (list.Count > 0) groups.Add((g, list));
                }
                int mode = LayoutNow;
                var tiles = groups.SelectMany(g => g.Entries).ToList();
                int columns = Mathf.Clamp(tiles.Count, 3, TileColumns);
                int tab = Mathf.Max(0, groups.FindIndex(g => g.Group == (lastTab?.Value ?? 0)));

                float inner = mode == Tiles ? columns * (TileW + TileStep) - TileStep : mode == Tabs ? TabsW : SectionsW;
                float body = offers.Count * RowStep;
                if (mode == Sections) body += groups.Sum(g => HeadH + (g.Entries.Count + 1) / 2 * RowStep);
                else if (mode == Tabs) body += RowH + 12f + (groups.Count > 0 ? groups.Max(g => g.Entries.Count) : 0) * RowStep;   // every tab the same size
                else body += (tiles.Count + columns - 1) / columns * (TileH + TileStep);

                float head = 16f + 30f * 1.2f + 14f + 8f;   // Title(): top + height + rule
                float left = VanillaUI.FrameW + Pad;
                var size = new Vector2(inner + 2 * left, 2 * VanillaUI.FrameW + head + 10f + body + Pad - (RowStep - RowH));
                var card = VanillaUI.Panel(menuRoot, size, Vector2.zero, Vector2.zero, CardPos());
                cardRect = card.GetComponent<RectTransform>();
                // always on the screen: the canvas is 1080 high only at 16:9, wide screens have less
                Canvas.ForceUpdateCanvases();
                var screen = menuRoot.GetComponent<RectTransform>().rect;
                cardScale = Mathf.Min(1f, Mathf.Min((screen.height - CardPos().y - 16f) / size.y, (screen.width - CardPos().x - 16f) / size.x));

                float y = VanillaUI.Title(card, UTSLocalization.Tr("uts.lobbymenu.title"), 16f, 30f) - 10f;
                BuildSwitch(card, mode);

                foreach (var e in offers) {
                    BuildRow(card, e, left, y, inner, true);
                    y -= RowStep;
                }
                if (mode == Sections) {
                    float w = (inner - ColGap) / 2f;
                    foreach (var (group, entries) in groups) {
                        var t = VanillaUI.Text(card, UTSLocalization.Tr(LobbyMenu.GroupKeys[group]), 19f, VanillaUI.Muted, new Vector2(left + 4f, y - 4f), new Vector2(inner, HeadH - 6f), TMPro.FontStyles.Bold | TMPro.FontStyles.UpperCase);
                        t.enableWordWrapping = false;
                        y -= HeadH;
                        for (int i = 0; i < entries.Count; i++)
                            BuildRow(card, entries[i], left + i % 2 * (w + ColGap), y - i / 2 * RowStep, w, false);
                        y -= (entries.Count + 1) / 2 * RowStep;
                    }
                } else if (mode == Tabs) {
                    float w = (inner + 6f) / Mathf.Max(1, groups.Count);
                    var top = new Vector2(0, 1);
                    for (int i = 0; i < groups.Count; i++) {
                        int g = groups[i].Group;
                        VanillaUI.Button(card, UTSLocalization.Tr(LobbyMenu.GroupKeys[g]), new Vector2(left + i * w, y), new Vector2(w - 6f, RowH),
                            i == tab ? VanillaUI.TealBright : VanillaUI.Teal, () => { lastTab.Value = g; Rebuild(); }, top, top, top);
                    }
                    y -= RowH + 12f;
                    if (groups.Count > 0)
                        foreach (var e in groups[tab].Entries) {
                            BuildRow(card, e, left, y, inner, false);
                            y -= RowStep;
                        }
                } else {
                    for (int i = 0; i < tiles.Count; i++)
                        BuildTile(card, tiles[i], left + i % columns * (TileW + TileStep), y - i / columns * (TileH + TileStep));
                }
                RefreshLabels();
                shownKey = string.Join("|", visible.Select(e => e.Id));
                openedAt = Time.unscaledTime;
                Animate();
            } catch (Exception ex) {
                UsefulTORStuffPlugin.Logger?.LogWarning($"[LobbyMenu] menu failed: {ex.Message}");
                Close();
            }
        }

        [HideFromIl2Cpp]
        private void RefreshLabels() {
            foreach (var (entry, text, state) in rows) {
                if (text == null) continue;
                string label = LobbyMenu.LabelOf(entry);
                if (state == null) { VanillaUI.SetText(text, label); continue; }
                var (name, value) = LobbyMenu.Split(label);
                VanillaUI.SetText(text, name);
                VanillaUI.SetText(state, value);
            }
        }

        [HideFromIl2Cpp]
        private void Press(LobbyMenu.Entry e) {
            Close();
            try { e.Click(); }
            catch (Exception ex) { UsefulTORStuffPlugin.Logger?.LogWarning($"[LobbyMenu] {e.Id} failed: {ex.Message}"); }
        }

        // the three layouts, top right in the title line
        [HideFromIl2Cpp]
        private void BuildSwitch(GameObject card, int mode) {
            const float size = 36f, step = 42f;
            for (int i = 0; i < LayoutGlyphs.Length; i++) {
                int value = i;
                var box = VanillaUI.Rounded(card, i == mode ? VanillaUI.Teal : VanillaUI.Field, 8);
                box.name = "Layout_" + i;
                var rt = VanillaUI.Rect(box, new Vector2(1, 1), new Vector2(1, 1), new Vector2(1, 1));
                rt.anchoredPosition = new Vector2(-VanillaUI.FrameW - Pad - (LayoutGlyphs.Length - 1 - i) * step, -VanillaUI.FrameW - 22f);
                rt.sizeDelta = new Vector2(size, size);
                Icon(box, MenuGlyphs.For(LayoutGlyphs[i]), i == mode ? Color.white : VanillaUI.Muted, 7f);
                VanillaUI.Clickable(box, () => { if (LayoutNow != value) { layout.Value = value; Rebuild(); } }, 8);
            }
        }

        private static void Icon(GameObject parent, Sprite sprite, Color color, float margin) {
            var go = new GameObject("Glyph");
            go.transform.SetParent(parent.transform, false);
            VanillaUI.Inset(VanillaUI.Stretch(go), margin);
            var img = go.AddComponent<Image>();
            img.sprite = sprite; img.color = color; img.preserveAspect = true; img.raycastTarget = false;
        }

        private static readonly Color OfferColor = new Color(0.12f, 0.49f, 0.26f), RowColor = new Color(0.17f, 0.17f, 0.18f);

        // drawn, not the game's grey label plate: that one is nearly as dark as the card
        private static GameObject Plate(GameObject card, float x, float y, float w, float h, Color color) {
            var box = VanillaUI.Rounded(card, color, 9);
            var rt = VanillaUI.Rect(box, new Vector2(0, 1), new Vector2(0, 1), new Vector2(0, 1));
            rt.anchoredPosition = new Vector2(x, y); rt.sizeDelta = new Vector2(w, h);
            VanillaUI.Stretch(VanillaUI.Ring(box, new Color(color.r + 0.13f, color.g + 0.13f, color.b + 0.13f), 9, 2));
            return box;
        }

        // a dark row: the entry's colour as a thin bar, the name, its state at the right edge
        [HideFromIl2Cpp]
        private void BuildRow(GameObject card, LobbyMenu.Entry e, float x, float y, float w, bool offer) {
            var box = Plate(card, x, y, w, RowH, offer ? OfferColor : RowColor);
            box.name = "Row_" + e.Id;
            var bar = VanillaUI.Rounded(box, offer ? Color.white : Saturated(e.Color), 3);
            var brt = VanillaUI.Rect(bar, new Vector2(0, 0.5f), new Vector2(0, 0.5f), new Vector2(0, 0.5f));
            brt.anchoredPosition = new Vector2(11f, 0f); brt.sizeDelta = new Vector2(6f, RowH - 20f);

            float stateW = offer ? 0f : Mathf.Min(96f, w * 0.3f);
            var name = VanillaUI.Label(box, "", 21f, Color.white, Vector2.zero, Vector2.one, new Vector2(0.5f, 0.5f), Vector2.zero, Vector2.zero,
                                       TMPro.TextAlignmentOptions.Left, TMPro.FontStyles.Bold);
            bool hasState = !offer && LobbyMenu.Split(LobbyMenu.LabelOf(e)).State.Length > 0;
            name.rectTransform.offsetMin = new Vector2(27f, 0f); name.rectTransform.offsetMax = new Vector2(hasState ? -stateW - 12f : -12f, 0f);
            OneLine(name, 21f);
            TMPro.TextMeshProUGUI state = null;
            if (!offer) {
                state = VanillaUI.Label(box, "", 17f, VanillaUI.Good, new Vector2(1, 0), Vector2.one, new Vector2(1, 0.5f), new Vector2(-12f, 0f), new Vector2(stateW, 0f),
                                        TMPro.TextAlignmentOptions.Right, TMPro.FontStyles.Bold);
                OneLine(state, 17f);
            }
            VanillaUI.Clickable(box, () => Press(e));
            rows.Add((e, name, state));
        }

        [HideFromIl2Cpp]
        private void BuildTile(GameObject card, LobbyMenu.Entry e, float x, float y) {
            var box = Plate(card, x, y, TileW, TileH, RowColor);
            box.name = "Tile_" + e.Id;
            var disc = new GameObject("Disc");
            disc.transform.SetParent(box.transform, false);
            var drt = VanillaUI.Rect(disc, new Vector2(0.5f, 1), new Vector2(0.5f, 1), new Vector2(0.5f, 1));
            drt.anchoredPosition = new Vector2(0f, -8f); drt.sizeDelta = new Vector2(48f, 48f);
            var di = disc.AddComponent<Image>();
            di.sprite = VanillaUI.Circle(); di.color = Saturated(e.Color); di.raycastTarget = false;
            var ink = new Color(0.08f, 0.08f, 0.1f);
            var glyph = MenuGlyphs.For(e.Id);
            if (glyph != null) Icon(disc, glyph, ink, 10f);
            else VanillaUI.Label(disc, LobbyMenu.LabelOf(e).Trim().PadRight(1).Substring(0, 1).ToUpperInvariant(), 30f, ink, Vector2.zero, Vector2.one, new Vector2(0.5f, 0.5f),
                                 Vector2.zero, Vector2.zero, TMPro.TextAlignmentOptions.Center, TMPro.FontStyles.Bold);

            bool hasState = LobbyMenu.Split(LobbyMenu.LabelOf(e)).State.Length > 0;
            var name = VanillaUI.Label(box, "", 17f, Color.white, Vector2.zero, new Vector2(1, 0), new Vector2(0.5f, 0), new Vector2(0f, hasState ? 21f : 6f), new Vector2(-10f, hasState ? 34f : 46f),
                                       TMPro.TextAlignmentOptions.Center, TMPro.FontStyles.Bold);
            name.enableAutoSizing = true; name.fontSizeMin = 11f; name.fontSizeMax = 17f; name.lineSpacing = -18f;
            var state = VanillaUI.Label(box, "", 15f, VanillaUI.Good, Vector2.zero, new Vector2(1, 0), new Vector2(0.5f, 0), new Vector2(0f, 4f), new Vector2(-10f, 18f),
                                        TMPro.TextAlignmentOptions.Center, TMPro.FontStyles.Bold);
            OneLine(state, 15f);
            VanillaUI.Clickable(box, () => Press(e));
            rows.Add((e, name, state));
        }

        private static void OneLine(TMPro.TextMeshProUGUI t, float size) {
            t.enableWordWrapping = false; t.enableAutoSizing = true; t.fontSizeMin = 11f; t.fontSizeMax = size;
        }

        // a short pop: 0.88 -> 1 with a little overshoot, from the tile's corner
        [HideFromIl2Cpp]
        private void Animate() {
            if (cardRect == null) return;
            float t = Mathf.Clamp01((Time.unscaledTime - openedAt) / 0.14f);
            float s = cardScale * (t >= 1f ? 1f : 0.88f + 0.12f * (1f + 2.2f * Mathf.Pow(t - 1f, 3) + 1.2f * Mathf.Pow(t - 1f, 2)));
            cardRect.localScale = new Vector3(s, s, 1f);
        }

        // the entries' colours, lifted towards the game's bright flat buttons
        private static Color Saturated(Color c) {
            Color.RGBToHSV(c, out float h, out float s, out float v);
            var r = Color.HSVToRGB(h, Mathf.Clamp01(s * 1.1f), Mathf.Clamp(v * 1.45f, 0.55f, 0.92f));
            r.a = 1f;
            return r;
        }

        [HarmonyPatch(typeof(AmongUsClient), nameof(AmongUsClient.OnGameJoined))]
        static class LobbyResetPatch {
            public static void Postfix() => Instance?.Close();
        }
    }
}
