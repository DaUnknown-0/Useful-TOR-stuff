// Useful TOR Stuff - Copyright (C) 2026 DaUnknown-0
// Licensed under GPL-3.0-or-later. See LICENSE for details.
// Based on The Other Roles (https://github.com/TheOtherRolesAU/TheOtherRoles), GPL-3.0.

/*
 * ChatMention - a chat line that names you stands out.
 *
 * When somebody else writes your name (or one of the extra names from the config, e.g. a nickname the
 * group uses for you) in chat, this client:
 *   - tints that bubble gold and marks the name inside the text,
 *   - plays the chat sound at a higher pitch (a short "ding"),
 *   - puts a gold "@" on the chat button while the chat is closed, until you open it.
 *
 * The sound never stacks: SoundManager keeps one AudioSource per clip. While the chat is closed the game
 * has just started that source for the same line, so this only raises its pitch; while the chat is open
 * the game plays nothing and the ding is the only sound. It runs on the SFX volume.
 *
 * Purely local: nothing is sent, nobody else sees anything, no option and no host authority, so it is
 * a BepInEx config section ([ChatMention]) and the settings gate does not apply.
 *
 * Bubbles are pooled by the game. A bubble we tinted is put back to the colour it had before as soon
 * as the pool hands it out again for a line that is not a mention (only if the game has not recoloured
 * it itself in between).
 *
 * Diagnostics: UTS_PROTO_DIAG=mention (freeplay, meeting, sample lines, screenshots in BepInEx/UTSProtoShots).
 */

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using BepInEx.Configuration;
using BepInEx.Unity.IL2CPP.Utils.Collections;
using HarmonyLib;
using TMPro;
using UnityEngine;

namespace UsefulTORStuff {
    public static class ChatMention {
        internal static ConfigEntry<bool> Enabled;
        internal static ConfigEntry<bool> Ding;
        internal static ConfigEntry<string> ExtraNames;

        private static readonly Color Tint = new Color(1f, 0.86f, 0.42f, 1f);
        private const string MarkOpen = "<mark=#FFC83D66><b>";
        private const string MarkClose = "</b></mark>";

        // bubble pointer -> colour before we tinted it
        private static readonly Dictionary<IntPtr, Color> tinted = new Dictionary<IntPtr, Color>();
        private static IntPtr lastBefore;
        private static GameObject badge;
        internal static int MentionCount;   // diagnostics only

        public static void Bind(ConfigFile cfg) {
            Enabled = cfg.Bind("ChatMention", "Enabled", true,
                "Highlight chat lines that contain your name (gold bubble, marked name, short sound, '@' on the chat button while it is closed). Local only.");
            Ding = cfg.Bind("ChatMention", "Sound", true, "Play a short sound when your name is mentioned.");
            ExtraNames = cfg.Bind("ChatMention", "Extra Names", "",
                "Comma separated nicknames that also count as your name, e.g. 'Mo, Momo'. Your in-game name always counts.");
        }

        private static List<string> Names() {
            var list = new List<string>();
            try {
                string own = PlayerControl.LocalPlayer?.Data?.PlayerName;
                if (!string.IsNullOrWhiteSpace(own)) list.Add(own.Trim());
            } catch { }
            foreach (var n in (ExtraNames?.Value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (!list.Contains(n, StringComparer.OrdinalIgnoreCase)) list.Add(n);
            return list.Where(n => n.Length >= 2).ToList();
        }

        private static Regex Pattern(IEnumerable<string> names) {
            // whole words only: "Mo" must not fire inside "Moritz" or "demo"
            string alt = string.Join("|", names.OrderByDescending(n => n.Length).Select(Regex.Escape));
            return new Regex($@"(?<![\p{{L}}\p{{N}}_])(?:{alt})(?![\p{{L}}\p{{N}}_])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        // Only the visible text counts: names inside rich-text tags (<color=...>) are not mentions.
        private static readonly Regex Tags = new Regex("<[^>]*>");

        internal static bool IsMention(string text, out Regex rx) {
            rx = null;
            if (string.IsNullOrEmpty(text)) return false;
            var names = Names();
            if (names.Count == 0) return false;
            rx = Pattern(names);
            return rx.IsMatch(Tags.Replace(text, " "));
        }

        private static ChatBubble NewestBubble(ChatController chat) {
            try {
                var act = chat.chatBubblePool?.activeChildren;
                if (act == null || act.Count == 0) return null;
                return act[act.Count - 1]?.TryCast<ChatBubble>();
            } catch { return null; }
        }

        [HarmonyPatch(typeof(ChatController), nameof(ChatController.AddChat))]
        private static class AddChatPatch {
            [HarmonyPriority(Priority.First)]
            public static void Prefix(ChatController __instance) {
                try { lastBefore = NewestBubble(__instance)?.Pointer ?? IntPtr.Zero; } catch { lastBefore = IntPtr.Zero; }
            }

            [HarmonyPriority(Priority.Last)]
            public static void Postfix(ChatController __instance, [HarmonyArgument(0)] PlayerControl sourcePlayer,
                                       [HarmonyArgument(1)] string chatText) {
                try {
                    var hud = HudManager.Instance;
                    if (hud == null || __instance != hud.Chat) return;
                    var bubble = NewestBubble(__instance);
                    if (bubble == null || bubble.Pointer == lastBefore) return;   // nothing was added (blocked line)
                    bool mine = sourcePlayer != null && PlayerControl.LocalPlayer != null
                                && sourcePlayer.PlayerId == PlayerControl.LocalPlayer.PlayerId;
                    if (Enabled.Value && !mine && IsMention(chatText, out var rx)) Highlight(__instance, bubble, rx, sourcePlayer);
                    else Restore(bubble);
                } catch (Exception e) {
                    UsefulTORStuffPlugin.Logger?.LogWarning($"[ChatMention] {e.Message}");
                }
            }
        }

        private static void Highlight(ChatController chat, ChatBubble bubble, Regex rx, PlayerControl from) {
            if (bubble.Background != null) {
                if (!tinted.ContainsKey(bubble.Pointer)) tinted[bubble.Pointer] = bubble.Background.color;
                bubble.Background.color = Tint;
            }
            var ta = bubble.TextArea;
            if (ta != null && !string.IsNullOrEmpty(ta.text)) {
                // mark only outside of tags
                var parts = Regex.Split(ta.text, "(<[^>]*>)");
                for (int i = 0; i < parts.Length; i++)
                    if (!parts[i].StartsWith("<")) parts[i] = rx.Replace(parts[i], m => MarkOpen + m.Value + MarkClose);
                ta.text = string.Concat(parts);
                ta.ForceMeshUpdate(true, true);
            }
            MentionCount++;
            if (Ding.Value) {
                try {
                    var clip = chat.messageSound;
                    if (clip != null && SoundManager.Instance != null) {
                        var src = SoundManager.Instance.PlaySound(clip, false, 1f);
                        if (src != null) src.pitch = 1.6f;
                    }
                } catch { }
            }
            if (chat.IsClosedOrClosing) ShowBadge(chat, true);
            UsefulTORStuffPlugin.Logger?.LogInfo($"[ChatMention] mention from {(from?.Data?.PlayerName ?? "?")}");
        }

        private static void Restore(ChatBubble bubble) {
            if (bubble.Background == null || !tinted.TryGetValue(bubble.Pointer, out var orig)) return;
            tinted.Remove(bubble.Pointer);
            if (bubble.Background.color == Tint) bubble.Background.color = orig;
        }

        internal static bool BadgeVisible => badge != null && badge.activeSelf;

        private static void ShowBadge(ChatController chat, bool on) {
            if (!on) { if (badge != null) badge.SetActive(false); return; }
            if (badge == null) {
                var btn = chat.chatButton;
                if (btn == null) return;
                badge = new GameObject("UTS_MentionBadge");
                badge.layer = btn.gameObject.layer;
                badge.transform.SetParent(btn.transform, false);
                badge.transform.localPosition = new Vector3(-0.32f, 0.3f, -2f);
                var tmp = badge.AddComponent<TextMeshPro>();
                tmp.text = "@";
                tmp.fontSize = 3.2f;
                tmp.fontStyle = FontStyles.Bold;
                tmp.alignment = TextAlignmentOptions.Center;
                tmp.color = new Color(1f, 0.78f, 0.2f, 1f);
                tmp.outlineWidth = 0.25f;
                tmp.outlineColor = new Color32(40, 25, 0, 255);
                tmp.rectTransform.sizeDelta = new Vector2(0.6f, 0.6f);
                try {
                    var r = tmp.GetComponent<MeshRenderer>();
                    if (r != null) { r.sortingOrder = 50; }
                } catch { }
            }
            badge.SetActive(true);
        }

        // The badge goes away as soon as the chat is opened (or the HUD is rebuilt).
        [HarmonyPatch(typeof(ChatController), "Update")]
        private static class ChatUpdatePatch {
            public static void Postfix(ChatController __instance) {
                try {
                    if (badge == null || !badge.activeSelf) return;
                    if (__instance.IsOpenOrOpening) badge.SetActive(false);
                } catch { }
            }
        }

        // ------------------------------------------------------------------ diagnostics

        private static readonly string DiagMode = Environment.GetEnvironmentVariable("UTS_PROTO_DIAG") ?? "";
        private static void Log(string s) => UsefulTORStuffPlugin.Logger?.LogInfo("[ChatMention] " + s);

        [HarmonyPatch(typeof(MainMenuManager), nameof(MainMenuManager.Start))]
        private static class DiagMenuPatch {
            private static bool fired;
            public static bool Prepare() => DiagMode == "mention";
            public static void Postfix(MainMenuManager __instance) {
                if (fired) return;
                fired = true;
                ChatMentionDriver.Instance.StartCoroutine(Diag().WrapToIl2Cpp());   // the menu object dies with the scene change
            }
        }

        private static PlayerControl Dummy(int i) {
            var lp = PlayerControl.LocalPlayer;
            var others = PlayerControl.AllPlayerControls.ToArray().Where(p => p != null && p != lp && p.Data != null).ToList();
            return others.Count == 0 ? null : others[i % others.Count];
        }

        private static IEnumerator Diag() {
            float t0 = Time.time;
            while (true) {
                bool ok = false;
                try { ok = EOSManager.Instance != null && EOSManager.Instance.HasFinishedLoginFlow(); } catch { }
                if (ok) break;
                if (Time.time - t0 > 60f) { Log("diag: FAIL login timeout"); Log("diag: all done"); yield break; }
                yield return null;
            }
            try {
                var popover = UnityEngine.Object.FindObjectOfType<FreeplayPopover>(true);
                for (var t = popover.transform; t != null; t = t.parent) if (!t.gameObject.activeSelf) t.gameObject.SetActive(true);
                popover.Show();
                popover.PlayMap(MapNames.Skeld);
                Log("diag: freeplay started");
            } catch (Exception e) { Log($"diag: FAIL freeplay {e.Message}"); Log("diag: all done"); yield break; }

            t0 = Time.time;
            while (ShipStatus.Instance == null || PlayerControl.LocalPlayer == null || HudManager.Instance == null) {
                if (Time.time - t0 > 60f) { Log("diag: FAIL no ship"); Log("diag: all done"); yield break; }
                yield return null;
            }
            yield return new WaitForSeconds(6f);
            string dir = Path.Combine(BepInEx.Paths.BepInExRootPath, "UTSProtoShots");
            Directory.CreateDirectory(dir);
            ExtraNames.Value = "Captain";
            string me = PlayerControl.LocalPlayer.Data.PlayerName;
            Log($"diag: local name '{me}', dummies {PlayerControl.AllPlayerControls.Count - 1}");

            // word-boundary checks without the game
            Regex dummyRx;
            bool a = IsMention($"where were you {me}?", out dummyRx);
            bool b = IsMention($"{me}x is not you", out dummyRx);
            bool c = IsMention("captain, report it", out dummyRx);
            bool d = IsMention($"<color=#ff0000>{me}</color> said hi", out dummyRx);
            Log(a && !b && c && d ? "diag: OK matcher (name, not inside a word, extra name, inside colour tag)" : $"diag: FAIL matcher {a} {b} {c} {d}");

            try { PlayerControl.LocalPlayer.CmdReportDeadBody(null); Log("diag: meeting called"); }
            catch (Exception e) { Log($"diag: FAIL meeting {e.Message}"); }
            t0 = Time.time;
            while (MeetingHud.Instance == null && Time.time - t0 < 15f) yield return null;
            yield return new WaitForSeconds(7f);   // intro over

            var chat = HudManager.Instance.Chat;
            try { if (!chat.IsOpenOrOpening) chat.Toggle(); } catch (Exception e) { Log($"diag: chat toggle {e.Message}"); }
            yield return new WaitForSeconds(1.2f);
            int before = MentionCount;
            chat.AddChat(Dummy(0), "I was in electrical the whole time");
            yield return new WaitForSeconds(0.3f);
            chat.AddChat(Dummy(1), $"where were you {me}? I did not see you");
            yield return new WaitForSeconds(0.3f);
            chat.AddChat(Dummy(2), "skip, no info");
            yield return new WaitForSeconds(0.3f);
            chat.AddChat(Dummy(3), "Captain was with me in medbay");
            yield return new WaitForSeconds(0.3f);
            chat.AddChat(PlayerControl.LocalPlayer, $"I am {me}, I was in admin");
            yield return new WaitForSeconds(1.2f);

            int got = MentionCount - before;
            Log(got == 2 ? "diag: OK two mentions highlighted, own line and others not" : $"diag: FAIL mentions {got} (want 2)");
            try {
                var act = chat.chatBubblePool.activeChildren;
                int gold = 0;
                for (int i = 0; i < act.Count; i++) {
                    var bb = act[i].TryCast<ChatBubble>();
                    if (bb != null && bb.Background != null && bb.Background.color == Tint) gold++;
                }
                Log(gold == 2 ? "diag: OK two gold bubbles" : $"diag: FAIL gold bubbles {gold}");
            } catch (Exception e) { Log($"diag: FAIL bubble scan {e.Message}"); }
            ScreenCapture.CaptureScreenshot(Path.Combine(dir, "mention_chat_open.png"));
            yield return new WaitForSeconds(1f);

            try { chat.Toggle(); } catch { }
            yield return new WaitForSeconds(1.5f);
            chat.AddChat(Dummy(4), $"{me} vote with us");
            yield return new WaitForSeconds(1.5f);
            Log(BadgeVisible ? "diag: OK badge on the closed chat button" : "diag: FAIL no badge");
            ScreenCapture.CaptureScreenshot(Path.Combine(dir, "mention_badge.png"));
            yield return new WaitForSeconds(1f);
            try { chat.Toggle(); } catch { }
            yield return new WaitForSeconds(1f);
            Log(!BadgeVisible ? "diag: OK badge gone after opening the chat" : "diag: FAIL badge still visible");
            ScreenCapture.CaptureScreenshot(Path.Combine(dir, "mention_reopened.png"));
            yield return new WaitForSeconds(1f);
            Log("diag: all done");
        }
    }

    /// <summary>Persistent host for ChatMention's self-test coroutine (the main menu object dies with the scene change).</summary>
    public class ChatMentionDriver : MonoBehaviour {
        public ChatMentionDriver(IntPtr ptr) : base(ptr) { }
        internal static ChatMentionDriver Instance;
        private void Awake() { Instance = this; }
    }
}
