// Useful TOR Stuff - Copyright (C) 2026 DaUnknown-0
// Licensed under GPL-3.0-or-later. See LICENSE for details.
// Based on The Other Roles (https://github.com/TheOtherRolesAU/TheOtherRoles), GPL-3.0.

/*
 * SettingsPasteNote - what a pasted settings code changed: "212 settings applied, 1 skipped: <name>".
 * TOR's button only turns green, yellow or red. A code from another mod version may hold a value this
 * version does not have: that one option keeps its old value, so the note names it (A06).
 */

using System.Collections.Generic;
using System.Linq;
using TheOtherRoles;

namespace UsefulTORStuff {

    internal static class SettingsPasteNote {
        private const int MaxNames = 3;

        internal static void Show(int applied, List<CustomOption> skipped) {
            SettingsSearch.Raise(SearchRedraw.Values);   // the values changed without updateSelection
            if (skipped == null || skipped.Count == 0) {
                FeedbackToast.Show(UTSLocalization.Tr("uts.paste.done", applied), FeedbackToast.Kind.Good, 3.5f);
                return;
            }
            string names = string.Join(", ", skipped.Take(MaxNames).Select(SettingsChangeFeed.PlainLabel));
            string text = skipped.Count > MaxNames
                ? UTSLocalization.Tr("uts.paste.skipped_more", applied, skipped.Count, names, skipped.Count - MaxNames)
                : UTSLocalization.Tr("uts.paste.skipped", applied, skipped.Count, names);
            FeedbackToast.Show(text, FeedbackToast.Kind.Warn, 9f);
        }

        internal static void Refused() =>
            FeedbackToast.Show(UTSLocalization.Tr("uts.paste.refused"), FeedbackToast.Kind.Warn, 5f);
    }
}
