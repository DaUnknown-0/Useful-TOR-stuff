// Forgotten Fixes - Copyright (C) 2026 DaUnknown-0
// Licensed under GPL-3.0-or-later. See LICENSE for details.

/*
 * DownloadLine - one quiet line in the main menu and the lobby that says what is still being downloaded:
 *
 *     Downloading: Halloween 160 of 415 MB, Atlas 12 of 80 MB
 *
 * After an update the maps, costumes, scenes and the 3D view are missing until their packages are here. Nothing in
 * the game said so. The mods with packages write their progress into DownloadBoard (one table for all mods); this is
 * the only place that reads it. No download, no line.
 *
 * In the lobby the host also sees who is not done yet, so he can decide whether waiting is worth it:
 *
 *     Still loading: Anna 64%, Ben 12%
 *
 * A guest tells only the host, on the UTS channel: [240][225][0][percent 0-100], 100 = done. Sent when a download
 * runs, then at most every 5 s and only after 5 more percent. A host with an older version drops the message.
 */

using System;
using System.Collections.Generic;
using System.Linq;
using Hazel;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace UsefulTORStuff {

    public static class DownloadLine {
        internal const byte ModuleId = 225;
        private const byte SubProgress = 0;
        private const float ReadEvery = 0.5f, SendEvery = 5f;
        private const int SendStep = 5, MaxNames = 4;

        private static float nextRead, nextSend;
        // Guest side: what the host was told last. -1 = nothing yet, 100 = done (nothing to say any more).
        private static int toldPercent = -1, toldHost = -1, toldGame;
        // Host side: client id -> percent, only while that client is still loading.
        private static readonly Dictionary<int, int> loading = new Dictionary<int, int>();

        private static GameObject root;
        private static RectTransform plate;            // dark plate, the menu's green background swallows plain text
        private static TMPro.TextMeshProUGUI label;
        private static string shown;
        private static float shownX;
        private static bool inLobby;

        internal static void RegisterRpc() => UTSRpc.Register(ModuleId, Handle);

        /// <summary>Called every frame by SessionStatsUI, works twice a second.</summary>
        internal static void Tick() {
            float now = Time.realtimeSinceStartup;
            if (now < nextRead) return;
            nextRead = now + ReadEvery;
            try {
                var running = DownloadBoard.Table.IsEmpty ? null : Running();
                bool lobby = LobbyScreen.Exists;
                if (lobby) Tell(running, now);
                string text = running != null || loading.Count > 0 ? Compose(running, lobby) : "";
                if (text == "") { if (root != null) root.SetActive(false); return; }
                Show(text, lobby);
            } catch (Exception e) {
                nextRead = now + 10f;
                UsefulTORStuffPlugin.Logger?.LogWarning($"[DownloadLine] {e.Message}");
            }
        }

        // ====================================================================
        // Text
        // ====================================================================
        private struct Item { public string Name; public long Done, Total; }

        private static List<Item> Running() {
            var list = new List<Item>();
            foreach (var kv in DownloadBoard.Table) {
                if (kv.Value == null || kv.Value.Length < 2) continue;
                list.Add(new Item { Name = Short(kv.Key), Done = Math.Max(0, kv.Value[0]), Total = Math.Max(0, kv.Value[1]) });
            }
            list.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));   // the order must not jump
            return list.Count > 0 ? list : null;
        }

        private static string Short(string mod) {
            string s = mod ?? "";
            foreach (var prefix in new[] { "Unknown's ", "TOR - " })
                if (s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) s = s.Substring(prefix.Length);
            return s;
        }

        private static string Compose(List<Item> running, bool lobby) {
            string text = "";
            if (running != null && (lobby || SceneManager.GetActiveScene().name == "MainMenu"))
                text = UTSLocalization.Tr("uts.downloads.line", string.Join(", ", running.Select(Describe)));
            if (lobby && loading.Count > 0) {
                string others = Others();
                if (others != "") text += (text == "" ? "" : "\n") + others;
            }
            return text;
        }

        private static string Describe(Item i) {
            if (i.Total <= 0) return i.Name;
            string format = i.Total < 10 * 1048576 ? "0.0" : "0";
            string Mb(long bytes) => (bytes / 1048576.0).ToString(format, System.Globalization.CultureInfo.InvariantCulture);
            return UTSLocalization.Tr("uts.downloads.item", i.Name, Mb(Math.Min(i.Done, i.Total)), Mb(i.Total));
        }

        private static string Others() {
            var c = AmongUsClient.Instance;
            if (!Fast.ClientUp || !c.AmHost) { loading.Clear(); return ""; }
            var names = new List<string>();
            var here = new HashSet<int>();
            for (int i = 0; i < c.allClients.Count; i++) {
                var cl = c.allClients[i];
                if (cl == null) continue;
                here.Add(cl.Id);
                if (!loading.TryGetValue(cl.Id, out int percent)) continue;
                string name = cl.Character != null && cl.Character.Data != null ? cl.Character.Data.PlayerName : cl.PlayerName;
                names.Add(UTSLocalization.Tr("uts.downloads.player", (name ?? "?").Replace("<", "").Replace(">", ""), percent));
            }
            foreach (int gone in loading.Keys.Where(id => !here.Contains(id)).ToList()) loading.Remove(gone);
            if (names.Count == 0) return "";
            string list = string.Join(", ", names.Take(MaxNames));
            if (names.Count > MaxNames) list += " " + UTSLocalization.Tr("uts.settingsfeed.more", names.Count - MaxNames);
            return UTSLocalization.Tr("uts.downloads.others", list);
        }

        // ====================================================================
        // Net
        // ====================================================================
        private static void Tell(List<Item> running, float now) {
            var c = AmongUsClient.Instance;
            if (!UTSRpc.CanSend || c.AmHost || c.NetworkMode == NetworkModes.FreePlay) return;
            // another lobby or another host: he knows nothing yet
            if (toldHost != c.HostId || toldGame != c.GameId) { toldHost = c.HostId; toldGame = c.GameId; toldPercent = -1; }
            int percent = Percent(running);
            if (percent == 100 && (toldPercent < 0 || toldPercent == 100)) return;   // never said a word, or said "done"
            if (percent < 100 && toldPercent >= 0 && Math.Abs(percent - toldPercent) < SendStep) return;
            if (now < nextSend) return;
            nextSend = now + SendEvery;
            toldPercent = percent;
            MessageWriter w = c.StartRpcImmediately(PlayerControl.LocalPlayer.NetId, UTSRpc.CallId, SendOption.Reliable, c.HostId);
            w.Write(ModuleId);
            w.Write(SubProgress);
            w.Write((byte)percent);
            c.FinishRpcImmediately(w);
        }

        private static int Percent(List<Item> running) {
            if (running == null) return 100;
            long done = 0, total = 0;
            foreach (var i in running) { total += i.Total; done += Math.Min(i.Done, i.Total); }
            return total <= 0 ? 0 : (int)Math.Min(99, done * 100 / total);   // 100 is only said when nothing runs any more
        }

        private static void Handle(MessageReader reader) {
            if (reader.ReadByte() != SubProgress) return;
            int percent = reader.ReadByte();
            var c = AmongUsClient.Instance;
            int id = UnknownsNet.SenderClientId(UTSRpc.Sender);
            if (c == null || !c.AmHost || id < 0) return;
            if (percent >= 100) loading.Remove(id);
            else loading[id] = percent;
        }

        // ====================================================================
        // Drawing
        // ====================================================================
        private static void Show(string text, bool lobby) {
            // The F1 overlay owns the screen while it is open.
            if (lobby && SettingsOverlayView.OverlayOpen()) { if (root != null) root.SetActive(false); return; }
            if (root == null) {
                root = VanillaUI.Canvas("UTSDownloadLine", 40, false);   // below every panel
                var go = new GameObject("Plate");
                go.transform.SetParent(root.transform, false);
                var img = go.AddComponent<UnityEngine.UI.Image>();
                img.sprite = VanillaUI.RoundedSprite(12);
                img.type = UnityEngine.UI.Image.Type.Sliced;
                img.color = new Color(0f, 0f, 0f, 0.62f);
                img.raycastTarget = false;
                plate = go.GetComponent<RectTransform>();
                label = VanillaUI.Label(go, "", 20f, Color.white, Vector2.zero, Vector2.one, new Vector2(0.5f, 0.5f),
                                        Vector2.zero, new Vector2(-20f, -8f), TMPro.TextAlignmentOptions.Left);
                label.overflowMode = TMPro.TextOverflowModes.Ellipsis;
                shown = null;
            }
            float x = lobby ? UTSModSyncUI.LobbySlot(1).x : 0f;   // the mod sync tile comes and goes
            if (shown != text || inLobby != lobby || shownX != x) {
                shown = text;
                inLobby = lobby;
                shownX = x;
                VanillaUI.SetText(label, text);
                Place(lobby);
            }
            if (!Fast.ActiveSelf(root)) root.SetActive(true);
        }

        // Main menu: the free strip under the big picture, on the right (the game's version stands on the left).
        // Lobby: at the bottom right of the tiles (lobby menu, mod sync) and below the start button. Above the tiles the
        // game shows its own messages ("... left the game").
        private static void Place(bool lobby) {
            float side = lobby ? 0f : 1f, width = lobby ? 440f : 1100f;
            var need = label.GetPreferredValues(shown, width, 0f);
            plate.anchorMin = plate.anchorMax = plate.pivot = new Vector2(side, 0f);
            plate.anchoredPosition = lobby ? new Vector2(shownX, 14f) : new Vector2(-24f, 4f);
            plate.sizeDelta = new Vector2(Mathf.Min(width, need.x) + 22f, Mathf.Clamp(need.y, 24f, lobby ? 100f : 24f) + 8f);
        }
    }
}
