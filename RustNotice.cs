// Forgotten Fixes - Copyright (C) 2026-2027 DaUnknown-0
// Licensed under GPL-3.0-or-later. See LICENSE for details.

/*
 * RustNotice - the window in the main menu that says that our mods go on in Rust (RustMove.cs): what changes over at the next start, with
 * "Restart now", or that the start failed and the original mods are back.
 */

using System.Linq;
using UnityEngine;

namespace UsefulTORStuff
{
    internal static class RustNotice
    {
        private static GameObject root;

        public static void Show(RustMove.Answer answer)
        {
            bool ready = answer.What == RustMove.Outcome.Ready;
            if (ready) UTSRestart.Mark();   // "Restart now" in the Mod Manager too
            if (root != null) Object.Destroy(root);
            root = VanillaUI.Canvas("UTSRust", 9650, true);
            VanillaUI.Backdrop(root, null);
            var panel = VanillaUI.CenterPanel(root, new Vector2(820, 430));
            float y = VanillaUI.Title(panel, UTSLocalization.Tr("uts.modmanagerui.rust_title"));
            string text = ready ? UTSLocalization.Tr("uts.modmanagerui.rust_on_msg", Names(answer.Package))
                : UTSLocalization.Tr("uts.modmanagerui.rust_failed", answer.Detail == "start" ? UTSLocalization.Tr("uts.modmanagerui.rust_why_start") : answer.Detail);
            var label = VanillaUI.Label(panel, text, 19, Color.white, Vector2.zero, Vector2.one, new Vector2(0.5f, 0.5f), Vector2.zero, Vector2.zero, TMPro.TextAlignmentOptions.Top);
            label.rectTransform.offsetMin = new Vector2(VanillaUI.FrameW + 30f, 96f);
            label.rectTransform.offsetMax = new Vector2(-VanillaUI.FrameW - 30f, y - 8f);
            label.enableAutoSizing = true;
            label.fontSizeMin = 13f;
            label.fontSizeMax = 19f;
            if (ready) VanillaUI.Button(panel, UTSLocalization.Tr("uts.modmanagerui.restart_now"), new Vector2(-130, 24), new Vector2(240, 52), VanillaUI.Green, () =>
            {
                if (UTSRestart.Busy()) label.text = UTSLocalization.Tr("uts.modmanagerui.restart_busy");
                else UTSRestart.Now();
            });
            VanillaUI.Button(panel, UTSLocalization.Tr("uts.modmanagerui.close_button"), new Vector2(ready ? 130 : 0, 24), new Vector2(240, 52), VanillaUI.Grey, Close);
        }

        private static void Close()
        {
            if (root != null) Object.Destroy(root);
            root = null;
        }

        /// <summary>What of ours is installed and comes in Rust.</summary>
        private static string Names(TorRust.RustPackage package) =>
            string.Join(", ", ModManagerRegistry.GetAllMods().Where(m => m != null && package.Mods.Any(p => p.Guid == m.Guid)).Select(m => m.Name));
    }
}
