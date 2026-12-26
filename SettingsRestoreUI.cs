// Useful TOR Stuff - Copyright (C) 2026 DaUnknown-0
// Licensed under GPL-3.0-or-later. See LICENSE for details.
// Based on The Other Roles (https://github.com/TheOtherRolesAU/TheOtherRoles), GPL-3.0.

/*
 * SettingsRestoreUI - the host's way back to the settings of the last round (A33).
 *
 * The settings list marks what changed since the last round (SettingsChangeMarks). This entry of the lobby menu lists
 * exactly those options, "now > last round", and puts back one of them or all. Host only, only while something is
 * marked. The values are applied like a pasted settings code (one config write, the menu rows, onChange) and sent
 * through PacedOptionSync, so the others receive nothing they would not receive from a click on plus or minus.
 */

using System;
using System.Collections.Generic;
using System.Linq;
using TheOtherRoles;
using UnityEngine;

namespace UsefulTORStuff {

    internal static class SettingsRestoreUI {
        private const float W = 1240f, H = 800f, RowH = 50f, RowStep = 56f;
        private const int MaxRows = 120;      // another preset changes hundreds: "all" still means all of them

        private static GameObject root;
        private static RectTransform content;
        private static TMPro.TextMeshProUGUI count;

        internal static void Register() =>
            LobbyMenu.Add("uts.lastround", 14, Visible, () => UTSLocalization.Tr("uts.lastround.button"), Open, VanillaUI.Amber);

        private static bool Visible() => LobbyScreen.Exists && Fast.AmHost && SettingsChangeMarks.AnyChanged();

        internal static void Tick() {
            if (root == null) return;
            if (!LobbyScreen.Exists || !Fast.AmHost || Input.GetKeyDown(KeyCode.Escape)) Close();
        }

        internal static void Close() {
            if (root != null) UnityEngine.Object.Destroy(root);
            root = null; content = null; count = null;
        }

        internal static void Open() {
            Close();
            try {
                root = VanillaUI.Canvas("UTSSettingsRestore", 9600, true);
                VanillaUI.Backdrop(root, Close);
                var panel = VanillaUI.CenterPanel(root, new Vector2(W, H));
                float y = VanillaUI.Title(panel, UTSLocalization.Tr("uts.lastround.title"));
                VanillaUI.CloseButton(panel, UTSLocalization.Tr("uts.whatsnew.close"), Close);
                var box = VanillaUI.Box(panel, new Vector2(34f, y - 8f), new Vector2(W - 68f, H + y - 8f - 108f));
                VanillaUI.ScrollArea(box, new Vector2(12f, 10f), new Vector2(-10f, -10f), out content);
                count = VanillaUI.Label(panel, "", 19f, VanillaUI.Muted, Vector2.zero, Vector2.zero, Vector2.zero,
                                        new Vector2(46f, 30f), new Vector2(560f, 56f), TMPro.TextAlignmentOptions.Left);
                var corner = new Vector2(1f, 0f);
                VanillaUI.Button(panel, UTSLocalization.Tr("uts.lastround.all"), new Vector2(-46f, 30f), new Vector2(420f, 58f), VanillaUI.Green,
                                 () => Restore(SettingsChangeMarks.Differences()), corner, corner, corner);
                Fill();
            } catch (Exception e) {
                UsefulTORStuffPlugin.Logger?.LogWarning($"[LastRound] panel failed: {e.Message}");
                Close();
            }
        }

        private static void Fill() {
            for (int i = content.childCount - 1; i >= 0; i--) UnityEngine.Object.Destroy(content.GetChild(i).gameObject);
            var all = SettingsChangeMarks.Differences();
            if (all.Count == 0) { Close(); return; }
            float y = 0f;
            foreach (var change in all.Take(MaxRows)) {
                var (option, before) = change;
                var row = VanillaUI.Row(content.gameObject, y, RowH, 0f);
                var left = new Vector2(0f, 0.5f);
                var name = VanillaUI.Label(row, SettingsChangeFeed.RichLabel(option), 20f, Color.white, left, left, left,
                                           new Vector2(16f, 0f), new Vector2(560f, RowH - 6f), TMPro.TextAlignmentOptions.Left);
                name.enableWordWrapping = false; name.enableAutoSizing = true; name.fontSizeMin = 12f; name.fontSizeMax = 20f;
                string arrow = SettingsChangeFeed.Arrow;
                var values = VanillaUI.Label(row, $"{SettingsOverlayView.ValueOf(option)} {arrow} <color=#9EFFA1>{SettingsOverlayView.ValueOf(option, before)}</color>",
                                             20f, new Color(1f, 0.74f, 0.25f), left, left, left, new Vector2(590f, 0f), new Vector2(330f, RowH - 6f), TMPro.TextAlignmentOptions.Left);
                values.enableWordWrapping = false; values.enableAutoSizing = true; values.fontSizeMin = 12f; values.fontSizeMax = 20f;
                var right = new Vector2(1f, 0.5f);
                VanillaUI.Button(row, UTSLocalization.Tr("uts.lastround.one"), new Vector2(-8f, 0f), new Vector2(190f, RowH - 10f), VanillaUI.Blue,
                                 () => Restore(new List<(CustomOption, int)> { (option, before) }), right, right, right);
                y -= RowStep;
            }
            content.sizeDelta = new Vector2(0f, -y);
            VanillaUI.SetText(count, UTSLocalization.Tr("uts.lastround.count", all.Count));
        }

        private static void Restore(List<(CustomOption Option, int Selection)> changes) {
            if (!Fast.AmHost || !LobbyScreen.Exists || changes.Count == 0) { Close(); return; }
            try {
                AuditFixB_Clipboard.Apply(changes);
                PacedOptionSync.SendPaced(changes.Select(c => c.Option));
                SettingsSearch.Raise(SearchRedraw.Values);
                UsefulTORStuffPlugin.Logger?.LogInfo($"[LastRound] {changes.Count} setting(s) back to the last round.");
                FeedbackToast.Show(UTSLocalization.Tr("uts.lastround.done", changes.Count), FeedbackToast.Kind.Good, 3f);
                Fill();
            } catch (Exception e) {
                UsefulTORStuffPlugin.Logger?.LogWarning($"[LastRound] restore failed: {e.Message}");
                Close();
            }
        }
    }
}
