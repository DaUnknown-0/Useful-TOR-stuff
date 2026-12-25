// Useful TOR Stuff - Copyright (C) 2026 DaUnknown-0
// Licensed under GPL-3.0-or-later. See LICENSE for details.

/*
 * HostConsent - the host decides about the mod author's lobby commands (User 2026-12-25).
 *
 * The author can type commands into the lobby chat that every client carries out (<x>.trigger.<y>(...) in Forgotten
 * Fixes, Unknown's Collection and Unknown's Halloween). Such a line is only a request: every client that sees it puts
 * it aside here, the host gets a card, and nothing happens anywhere without his answer:
 *   Allow, Decline            this one command
 *   Always allow, Never allow every command of the author from now on, no more questions. Stored on the host's computer
 *                             ([LobbyCommands] HostAnswer), changed back in the lobby menu under Host.
 * No answer within 60 seconds counts as no. The host cannot start a command himself: his "yes" counts only on clients
 * that saw the author's line. If the author is the host there is nobody to ask. Without this version on the host's
 * side nothing runs. The /load... commands (reload the lists of online hats, pets, costumes) are not part of this.
 *
 * Other mods: AskKey holds an Action<string, PlayerControl, Action> (the chat line, who wrote it, what to do once it is
 * allowed). Call it on every client when the line arrives.
 *
 * UTS channel module 226:  sub 0 [reply][chat line]   reply 0 = no, 1 = yes, 2 = never, 3 = no answer      (host only)
 */

using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Configuration;
using Hazel;
using UnityEngine;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace UsefulTORStuff {
    public static class HostConsent {
        internal const byte ModuleId = 226;
        public const string AskKey = "UTS.HostConsent.Ask";
        private const string LogPrefix = "[HostConsent]";
        private const float AskSeconds = 60f, Grace = 5f, EarlySeconds = 2f, NoteSeconds = 4f;
        private const int MaxOpen = 4;

        internal enum Mode { Ask, Always, Never }
        private enum Reply : byte { No = 0, Yes = 1, Never = 2, Silence = 3 }

        private sealed class Request { public string Command, Question; public bool Mine; public Action Run; public float Until; }

        private static ConfigEntry<Mode> mode;
        private static readonly List<Request> open = new List<Request>();
        private static (string Command, Reply Reply, float Until) early;   // an answer that overtook the author's line

        private static float Now => Time.realtimeSinceStartup;
        private static void Log(string s) => UsefulTORStuffPlugin.Logger?.LogInfo($"{LogPrefix} {s}");
        private static void Warn(string s) => UsefulTORStuffPlugin.Logger?.LogWarning($"{LogPrefix} {s}");

        internal static void Init(ConfigFile config) {
            mode = config.Bind("LobbyCommands", "HostAnswer", Mode.Ask,
                "Lobby commands of the mod author, when you are the host: Ask = a card asks every time, Always = always allowed, Never = never allowed. Also in the lobby menu under Host.");
            UTSRpc.Register(ModuleId, Handle);
            try { AppDomain.CurrentDomain.SetData(AskKey, new Action<string, PlayerControl, Action>((command, author, run) => Ask(command, author, run))); } catch { }
            LobbyMenu.Add("uts.consent", 12, MenuVisible, MenuLabel, NextMode, VanillaUI.Teal);
        }

        // ====================================================================
        // The request
        // ====================================================================
        /// <summary>A command of the author arrived on this client. run happens once the host allows it.</summary>
        internal static void Ask(string command, PlayerControl author, Action run, string question = null) {
            command = (command ?? "").Trim();
            if (command.Length == 0 || run == null || !LobbyScreen.Exists || !EasterEggCoding.IsOwner(author)) return;
            if (UTSRpc.IsHost(author)) { Run(command, run); return; }

            var r = open.Find(x => x.Command == command);
            if (r != null) { r.Run = run; return; }   // the same line again while it is still open
            if (open.Count >= MaxOpen) { Log($"{open.Count} requests are open, ignored: {command}"); return; }
            r = new Request {
                Command = command, Run = run, Mine = author == PlayerControl.LocalPlayer,
                Question = question ?? UTSLocalization.Tr("uts.consent.question", author.Data.PlayerName),
                Until = Now + Grace + AskSeconds * (open.Count + 1),   // the host sees one card after the other
            };
            open.Add(r);
            if (Fast.AmHost) {
                if (mode.Value == Mode.Always) Answer(r, Reply.Yes);
                else if (mode.Value == Mode.Never) Answer(r, Reply.Never);
            } else if (early.Command == command && Now < early.Until) {
                Apply(command, early.Reply);
            }
        }

        /// <summary>The author takes back what is still open (a "stop" command).</summary>
        internal static void Cancel(string start) =>
            open.RemoveAll(r => r.Command.StartsWith(start, StringComparison.OrdinalIgnoreCase));

        // host: the answer, to everybody
        private static void Answer(Request r, Reply reply) {
            if (!Fast.AmHost || !open.Contains(r)) return;
            Send(r.Command, reply);
            Apply(r.Command, reply);
        }

        private static void Send(string command, Reply reply) {
            try {
                if (!UTSRpc.CanSend) return;
                MessageWriter w = UTSRpc.Begin(ModuleId);
                w.Write((byte)0);
                w.Write((byte)reply);
                w.Write(command);
                AmongUsClient.Instance.FinishRpcImmediately(w);
            } catch (Exception e) { Warn($"answer failed: {e.Message}"); }
        }

        private static void Handle(MessageReader reader) {
            if (reader.ReadByte() != 0) return;
            var reply = (Reply)reader.ReadByte();
            string command = reader.ReadString();
            if (UTSRpc.RequireHost("lobby command answer")) Apply(command, reply);
        }

        private static void Apply(string command, Reply reply) {
            var r = open.Find(x => x.Command == command);
            if (r == null) {
                Log($"{reply} for a command the author did not ask for: {command}");
                early = (command, reply, Now + EarlySeconds);
                return;
            }
            open.Remove(r);
            early = default;
            if (reply == Reply.Yes) { note = null; Run(command, r.Run); return; }
            Log($"{command}: {reply}");
            if (r.Mine) Note(reply == Reply.Never ? "uts.consent.off" : reply == Reply.Silence ? "uts.consent.no_answer" : "uts.consent.declined");
        }

        private static void Run(string command, Action run) {
            Log($"runs: {command}");
            try { run(); } catch (Exception e) { Warn($"{command} failed: {e.Message}"); }
        }

        // ====================================================================
        // The host's lasting choice
        // ====================================================================
        private static bool MenuVisible() => LobbyScreen.Exists && Fast.AmHost && !EasterEggCoding.IsOwner(PlayerControl.LocalPlayer);

        private static string MenuLabel() => $"{UTSLocalization.Tr("uts.consent.menu")} ({UTSLocalization.Tr(
            mode.Value == Mode.Always ? "uts.consent.state_always" : mode.Value == Mode.Never ? "uts.consent.state_never" : "uts.consent.state_ask")})";

        private static void NextMode() {
            SetMode((Mode)(((int)mode.Value + 1) % 3));
            LobbyMenuUI.Instance?.Toggle();   // a click closed the menu: show the new state
        }

        private static void SetMode(Mode m) {
            mode.Value = m;
            Log($"host answer: {m}");
            if (m != Mode.Ask) foreach (var r in open.ToList()) Answer(r, m == Mode.Always ? Reply.Yes : Reply.Never);
        }

        // ====================================================================
        // Per frame (HostConsentDriver)
        // ====================================================================
        internal static void Tick() {
            if (open.Count == 0 && asked == null && card == null && note == null) return;
            if (!LobbyScreen.Exists) { open.Clear(); note = null; CloseQuestion(); CloseCard(); return; }

            for (int i = open.Count - 1; i >= 0; i--) {
                if (Now < open[i].Until) continue;
                var r = open[i];
                open.RemoveAt(i);
                Log($"{r.Command}: no answer of the host");
                if (r.Mine) Note("uts.consent.no_answer");
            }

            if (asked != null && !open.Contains(asked)) CloseQuestion();
            if (asked == null && Fast.AmHost && open.Count > 0) ShowQuestion(open[0]);
            if (asked != null) {
                float left = askedUntil - Now;
                if (left <= 0f) Answer(asked, Reply.Silence);
                else questionBar.sizeDelta = new Vector2((QuestionW - 72f) * left / AskSeconds, 6f);
            }
            CardTick();
        }

        // ---- the host's card ----
        private static Request asked;
        private static float askedUntil;
        private static GameObject question;
        private static RectTransform questionBar;
        private const float QuestionW = 640f, QuestionH = 318f;

        private static void ShowQuestion(Request r) {
            CloseQuestion();
            asked = r;
            askedUntil = Now + AskSeconds;
            question = VanillaUI.Canvas("UTSHostConsent", 32100, false);
            var top = new Vector2(0.5f, 1f);
            var panel = VanillaUI.Panel(question, new Vector2(QuestionW, QuestionH), top, top, new Vector2(0f, -150f));
            Line(panel, r.Question, 23f, Color.white, -16f, 58f, TMPro.FontStyles.Bold);
            Line(panel, r.Command, 20f, VanillaUI.TealBright, -78f, 28f, TMPro.FontStyles.Bold).richText = false;

            var bar = new GameObject("Bar");
            bar.transform.SetParent(panel.transform, false);
            questionBar = VanillaUI.Rect(bar, new Vector2(0, 1), new Vector2(0, 1), new Vector2(0, 1));
            questionBar.anchoredPosition = new Vector2(36f, -114f);
            var img = bar.AddComponent<Image>();
            img.sprite = VanillaUI.Solid(); img.color = VanillaUI.Teal; img.raycastTarget = false;

            void Choice(string key, float x, float y, float h, Color color, Action click) {
                var bottom = new Vector2(0.5f, 0f);
                VanillaUI.Button(panel, UTSLocalization.Tr(key), new Vector2(x, y), new Vector2(264f, h), color, click, bottom, bottom, bottom);
            }
            Choice("uts.consent.allow", -142f, 130f, 52f, VanillaUI.Green, () => Answer(r, Reply.Yes));
            Choice("uts.consent.decline", 142f, 130f, 52f, VanillaUI.Red, () => Answer(r, Reply.No));
            Choice("uts.consent.always", -142f, 80f, 42f, new Color(0.17f, 0.42f, 0.25f), () => SetMode(Mode.Always));
            Choice("uts.consent.never", 142f, 80f, 42f, new Color(0.48f, 0.18f, 0.20f), () => SetMode(Mode.Never));
            Line(panel, UTSLocalization.Tr("uts.consent.hint", UTSLocalization.Tr("uts.lobbymenu.group_host"), UTSLocalization.Tr("uts.consent.always"), UTSLocalization.Tr("uts.consent.never")), 16f, VanillaUI.Muted, -QuestionH + 70f, 44f, TMPro.FontStyles.Normal);
        }

        private static TMPro.TextMeshProUGUI Line(GameObject panel, string text, float size, Color color, float y, float h, TMPro.FontStyles style) {
            var t = VanillaUI.Label(panel, text, size, color, new Vector2(0, 1), new Vector2(1, 1), new Vector2(0.5f, 1),
                new Vector2(0, y), new Vector2(-72f, h), TMPro.TextAlignmentOptions.Center, style);
            t.enableAutoSizing = true; t.fontSizeMin = 12f; t.fontSizeMax = size;
            return t;
        }

        private static void CloseQuestion() {
            if (question != null) Object.Destroy(question);
            question = null; questionBar = null; asked = null;
        }

        // ---- the author's small card: waiting, and what became of it ----
        private static GameObject card;
        private static TMPro.TextMeshProUGUI cardText, cardCommand;
        private static string note;
        private static float noteUntil;

        private static void Note(string key) { note = UTSLocalization.Tr(key); noteUntil = Now + NoteSeconds; }

        private static void CardTick() {
            if (note != null && Now >= noteUntil) note = null;
            var mine = open.FindLast(r => r.Mine);
            if (mine == null && note == null) { CloseCard(); return; }
            if (card == null) {
                card = VanillaUI.Canvas("UTSHostConsentCard", 9600, false);
                var top = new Vector2(0.5f, 1f);
                var panel = VanillaUI.Panel(card, new Vector2(560f, 106f), top, top, new Vector2(0f, TrailerFilm.CardShown ? -284f : -150f));
                cardText = Line(panel, "", 23f, Color.white, -18f, 32f, TMPro.FontStyles.Bold);
                cardCommand = Line(panel, "", 18f, VanillaUI.Muted, -54f, 26f, TMPro.FontStyles.Normal);
                cardCommand.richText = false;
            }
            VanillaUI.SetText(cardText, mine != null ? UTSLocalization.Tr("uts.consent.asking") : note);
            if (mine != null) VanillaUI.SetText(cardCommand, mine.Command);
        }

        private static void CloseCard() {
            if (card != null) Object.Destroy(card);
            card = null; cardText = null; cardCommand = null;
        }

        // ---- two-client test ----
        internal static string DiagState => $"mode={mode.Value} open={open.Count} question={(asked != null ? asked.Command : "-")} card={(card != null ? cardText.text : "-")}";
        internal static void DiagAnswer(string what) {
            if (what == "ask") SetMode(Mode.Ask);
            else if (what == "always") SetMode(Mode.Always);
            else if (what == "never") SetMode(Mode.Never);
            else if (asked != null) Answer(asked, what == "yes" ? Reply.Yes : Reply.No);
        }
        /// <summary>What a cheating host could send: a "yes" nobody asked for.</summary>
        internal static void DiagSend(string command) => Send(command, Reply.Yes);
    }

    public class HostConsentDriver : MonoBehaviour {
        public HostConsentDriver(IntPtr ptr) : base(ptr) { }
        public void Update() => HostConsent.Tick();
    }
}
