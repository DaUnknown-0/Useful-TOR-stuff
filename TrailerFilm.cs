// Useful TOR Stuff - Copyright (C) 2026 DaUnknown-0
// Licensed under GPL-3.0-or-later. See LICENSE for details.

/*
 * TrailerFilm - the current update trailer, full screen in the lobby (User 2026-12-25).
 *
 * Two ways to it:
 *   - the lobby menu's "Trailer" entry: everybody, for himself, any time;
 *   - the mod author's chat command ff.trigger.trailer() (LobbyCommandsFF): everybody together, once the host has
 *     allowed it. The command is only a request: the host gets a card with Allow and Decline, and nothing happens
 *     anywhere without his answer. The host cannot start it himself: his "allowed" counts only on clients that saw a
 *     request of the author just before. If the author is the host, there is nothing to ask.
 * Esc ends it for the one who presses it, in every phase. Leaving the lobby or the start of the round ends it too.
 *
 * The video is a release attachment on GitHub (no player, no ads). trailer/manifest.json in UTS-Music names it:
 *   { "title": "...", "files": [ { "name", "url", "size", "sha256" } ] }     (first entry = the current trailer)
 * so a new trailer needs no new DLL. Nothing is fetched before somebody asks for the trailer. The file stays in
 * BepInEx/trailer (checked by SHA-256, older ones are removed) and counts as "film" in the Mod Manager, which can
 * delete it. Without a connection the copy that is already here plays.
 *
 * Together: every client that got the command loads the file and reports its state on UTS channel module 228
 *   sub 0 [state]  0 = loading, 1 = ready, 2 = not taking part (Esc, failed)     (anyone, only the author's client listens)
 *   sub 1          play now                                                       (accepted from the author only)
 *   sub 2 [target] the host allows the open request (255 = everybody, else one player)          (host only)
 *   sub 3          the host declines it                                                          (host only)
 * The author's client gives the start once nobody who reported is still loading, at the latest after MaxWait. Who is
 * later than that starts when the file is there. Clients without this version simply never report.
 */

using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Hazel;
using Il2CppInterop.Runtime.Attributes;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.Video;
using Object = UnityEngine.Object;

namespace UsefulTORStuff {
    public static class TrailerFilm {
        internal const byte ModuleId = 228;
        private const string LogPrefix = "[Trailer]";
        internal static string ManifestUrl = "https://raw.githubusercontent.com/DaUnknown-0/UTS-Music/main/trailer/manifest.json";
        private const string ManifestFile = "manifest.json";
        private const float MaxWait = 120f, MinWait = 2f, AskSeconds = 60f;

        private enum Step { Idle, Asking, Loading, Waiting, Playing }

        private static Step step;
        private static bool together;             // started by the command: wait for the common start
        private static float stepSince;
        private static string message = "";       // short notice on the card (failed)
        private static float messageUntil;
        private static int closeMenuFrames;       // Esc was meant for us: the game's menu must not stay open

        internal static bool IsPlaying => step == Step.Playing;
        internal static string DiagState => $"{step} loading={loading} video={(player != null ? player.time : -1.0):F1}";

        private static void Log(string s) => UsefulTORStuffPlugin.Logger?.LogInfo($"{LogPrefix} {s}");
        private static void Warn(string s) => UsefulTORStuffPlugin.Logger?.LogWarning($"{LogPrefix} {s}");

        // ====================================================================
        // Requests
        // ====================================================================
        /// <summary>Lobby menu: only for me.</summary>
        internal static void StartOwn() {
            if (step == Step.Playing) return;
            together = false;
            if (step == Step.Waiting) { Play(); return; }
            Enter(Step.Loading);
            Load();
        }

        // ---- the request: seen by every client as the author's chat line, answered by the host ----
        internal const byte Everybody = 255;
        private static byte requestTarget;
        private static float requestUntil;        // an answer of the host counts until then
        private static float approveAt;           // host = author: allowed without a question, a moment after the chat line went out

        private static bool RequestOpen => Time.realtimeSinceStartup < requestUntil;
        private static bool AmAuthor => EasterEggCoding.IsOwner(PlayerControl.LocalPlayer);

        /// <summary>The author's command arrived (on every client).</summary>
        internal static void Request(byte target, string authorName) {
            requestTarget = target;
            requestUntil = Time.realtimeSinceStartup + AskSeconds + 5f;
            if (AmAuthor && step == Step.Idle) Enter(Step.Asking);
            if (!Fast.AmHost) return;
            if (AmAuthor) approveAt = Time.realtimeSinceStartup + 0.5f;   // RpcSendChat shows the line here before it sends it
            else ShowQuestion(authorName);
        }

        // host: the answer, to everybody
        private static void Answer(bool allow) {
            CloseQuestion();
            approveAt = 0f;
            if (!RequestOpen || !Fast.AmHost) return;
            Log(allow ? "allowed by the host" : "declined by the host");
            try {
                if (UTSRpc.CanSend) {
                    MessageWriter w = UTSRpc.Begin(ModuleId);
                    w.Write((byte)(allow ? 2 : 3));
                    if (allow) w.Write(requestTarget);
                    AmongUsClient.Instance.FinishRpcImmediately(w);
                }
            } catch (Exception e) { Warn($"answer failed: {e.Message}"); }
            if (allow) Allowed(requestTarget);
            else requestUntil = 0f;
        }

        private static void Allowed(byte target) {
            if (!RequestOpen || target != requestTarget) { Log("an answer without an open request of the author, ignored"); return; }
            requestUntil = 0f;
            var me = PlayerControl.LocalPlayer;
            if (me == null) return;
            if (step == Step.Asking) Enter(Step.Idle);
            StartShared(target == Everybody || target == me.PlayerId, AmAuthor);
        }

        private static void Declined() {
            requestUntil = 0f;
            if (step == Step.Asking) Notice("uts.trailer.declined");
        }

        private static void Notice(string key) {
            Enter(Step.Idle);
            message = UTSLocalization.Tr(key);
            messageUntil = Time.realtimeSinceStartup + 4f;
        }

        // allowed: everybody loads, the author's client gives the start
        private static void StartShared(bool forMe, bool amAuthor) {
            if (amAuthor) { coordinating = true; coordinateSince = Time.realtimeSinceStartup; states.Clear(); }
            if (!forMe || step == Step.Playing) return;
            together = true;
            Enter(Step.Loading);
            Report(0);
            Load();
        }

        /// <summary>The author's "stop": the end for everybody.</summary>
        internal static void StopAll() {
            coordinating = false;
            requestUntil = approveAt = 0f;
            CloseQuestion();
            End("stopped by the author");
        }

        private static void Enter(Step s) { step = s; stepSince = Time.realtimeSinceStartup; messageUntil = 0f; }

        private static void End(string why) {
            if (step != Step.Idle) Log($"ended: {why}");
            CleanupVideo();
            Enter(Step.Idle);
        }

        // ====================================================================
        // Together
        // ====================================================================
        private static bool coordinating;
        private static float coordinateSince;
        private static readonly Dictionary<byte, byte> states = new Dictionary<byte, byte>();   // player -> last reported state

        internal static void RegisterRpc() => UTSRpc.Register(ModuleId, Handle);

        private static void Report(byte state) {
            if (!together || !UTSRpc.CanSend) return;
            try {
                MessageWriter w = UTSRpc.Begin(ModuleId);
                w.Write((byte)0);
                w.Write(state);
                AmongUsClient.Instance.FinishRpcImmediately(w);
            } catch (Exception e) { Warn($"report failed: {e.Message}"); }
        }

        private static void Handle(MessageReader r) {
            byte sub = r.ReadByte();
            var sender = UTSRpc.Sender;
            if (sub == 0) {
                byte state = r.ReadByte();
                if (coordinating && sender != null) states[sender.PlayerId] = state;
                return;
            }
            if (sub == 1) { if (EasterEggCoding.IsOwner(sender)) Go(); return; }
            if (sub == 2) { byte target = r.ReadByte(); if (UTSRpc.RequireHost("trailer allowed")) Allowed(target); return; }
            if (sub == 3 && UTSRpc.RequireHost("trailer declined")) Declined();
        }

        // the common start: who is ready plays now, who still loads plays as soon as the file is there
        private static void Go() {
            if (!together) return;
            together = false;
            if (step == Step.Waiting) Play();
        }

        private static void CoordinateTick() {
            if (!coordinating) return;
            float waited = Time.realtimeSinceStartup - coordinateSince;
            if (waited < MinWait || (step == Step.Loading && waited < MaxWait)) return;
            int pending = 0;
            foreach (var kv in states) if (kv.Value == 0 && Present(kv.Key)) pending++;
            if (pending > 0 && waited < MaxWait) return;
            coordinating = false;
            Log($"start for everybody after {waited:F0} s ({states.Count} others, {pending} still loading)");
            try {
                if (UTSRpc.CanSend) {
                    MessageWriter w = UTSRpc.Begin(ModuleId);
                    w.Write((byte)1);
                    AmongUsClient.Instance.FinishRpcImmediately(w);
                }
            } catch (Exception e) { Warn($"start failed: {e.Message}"); }
            Go();
        }

        private static bool Present(byte id) {
            try { var p = Fast.ById(id); return p != null && p.Data != null && !p.Data.Disconnected; } catch { return false; }
        }

        // ====================================================================
        // The file
        // ====================================================================
        private static string Folder => Path.Combine(BepInEx.Paths.BepInExRootPath, "trailer");
        private static volatile bool loading;
        private static volatile string readyFile;   // set by the worker: the checked file
        private static long bytesTotal, bytesDone;
        private static CancellationTokenSource cancel;

        internal static float Progress {
            get { long t = Interlocked.Read(ref bytesTotal); return t <= 0 ? 0f : Mathf.Clamp01(Interlocked.Read(ref bytesDone) / (float)t); }
        }

        internal static long LocalBytes() {
            long sum = 0;
            try { if (Directory.Exists(Folder)) foreach (var f in Directory.GetFiles(Folder)) sum += new FileInfo(f).Length; } catch { }
            return sum;
        }

        internal static void Delete() {
            cancel?.Cancel();
            try {
                if (!Directory.Exists(Folder)) return;
                foreach (var f in Directory.GetFiles(Folder, "trailer-*")) File.Delete(f);
                File.Delete(Path.Combine(Folder, ManifestFile));
            } catch (Exception e) { Warn($"delete: {e.Message}"); }
        }

        private static void Load() {
            if (loading) return;
            loading = true;
            readyFile = null;
            Interlocked.Exchange(ref bytesTotal, 0);
            Interlocked.Exchange(ref bytesDone, 0);
            cancel = new CancellationTokenSource();
            var token = cancel.Token;
            string dir = Folder;
            Task.Run(async () => {
                try { readyFile = await Fetch(dir, token); }
                catch (OperationCanceledException) { Log("loading stopped"); }
                catch (Exception e) { Warn($"loading failed: {e.Message}"); }
                finally { loading = false; }
            });
        }

        // Worker thread.
        private static async Task<string> Fetch(string dir, CancellationToken token) {
            Directory.CreateDirectory(dir);
            string manifestPath = Path.Combine(dir, ManifestFile);
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd($"UsefulTORStuff/{UsefulTORStuffPlugin.PluginVersion}");
            string json;
            try {
                using var quick = CancellationTokenSource.CreateLinkedTokenSource(token);
                quick.CancelAfter(TimeSpan.FromSeconds(6));
                json = await http.GetStringAsync(ManifestUrl, quick.Token);
            } catch (Exception e) when (!token.IsCancellationRequested && File.Exists(manifestPath)) {
                Warn($"manifest: {e.Message}; using the copy on this computer");
                json = File.ReadAllText(manifestPath);
            }
            using var doc = JsonDocument.Parse(json);
            var f = doc.RootElement.GetProperty("files")[0];
            string name = f.GetProperty("name").GetString() ?? "", url = f.GetProperty("url").GetString() ?? "";
            string sha = (f.GetProperty("sha256").GetString() ?? "").ToLowerInvariant();
            long size = f.GetProperty("size").GetInt64();
            if (Path.GetFileName(name) != name || !name.StartsWith("trailer-") || !name.EndsWith(".mp4") || !IntroFilm.Allowed(url))
                throw new InvalidDataException($"manifest entry {name} refused");
            string path = Path.Combine(dir, name), part = path + ".part";
            var fi = new FileInfo(path);
            if (!fi.Exists || fi.Length != size || IntroFilm.HashOf(path) != sha) {
                Interlocked.Exchange(ref bytesTotal, size);
                Log($"loading {name} ({size / 1048576.0:F1} MB)");
                try { await IntroFilm.Fetch(http, url, part, size, sha, token, n => Interlocked.Add(ref bytesDone, n)); }
                catch { try { File.Delete(part); } catch { } throw; }
                if (File.Exists(path)) File.Delete(path);
                File.Move(part, path);
            }
            File.WriteAllText(manifestPath, json);
            foreach (var old in Directory.GetFiles(dir, "trailer-*")) if (Path.GetFileName(old) != name) try { File.Delete(old); } catch { }
            Log($"{name} is here");
            return path;
        }

        // ====================================================================
        // Per frame (TrailerFilmDriver)
        // ====================================================================
        internal static void Tick() {
            if (closeMenuFrames > 0) {
                closeMenuFrames--;
                try { var hud = Fast.Hud; if (hud != null && hud.GameMenu != null && hud.GameMenu.IsOpen) hud.GameMenu.Close(); } catch { }
            }
            if (step != Step.Idle || coordinating || question != null || approveAt > 0f) {
                if (!LobbyScreen.Exists) {
                    coordinating = false;
                    requestUntil = approveAt = 0f;
                    CloseQuestion();
                    if (step != Step.Idle) End("lobby left or round started");
                } else {
                    if (approveAt > 0f && Time.realtimeSinceStartup >= approveAt) Answer(true);
                    QuestionTick();
                    CoordinateTick();
                    if (step != Step.Idle && Input.GetKeyDown(KeyCode.Escape)) Skip();
                }
            }
            switch (step) {
                case Step.Asking:
                    if (!RequestOpen) Notice("uts.trailer.no_answer");
                    break;
                case Step.Loading:
                    if (loading) break;
                    // started again while the load that Esc cancelled was still winding down
                    if (readyFile == null && cancel != null && cancel.IsCancellationRequested) { Load(); break; }
                    if (readyFile == null) { Report(2); Notice("uts.trailer.failed"); break; }
                    if (together) { Report(1); Enter(Step.Waiting); }
                    else Play();
                    break;
                case Step.Waiting:
                    // the author is gone or his start never came
                    if (!coordinating && Time.realtimeSinceStartup - stepSince > MaxWait + 10f) { together = false; Play(); }
                    break;
                case Step.Playing: VideoTick(); break;
            }
            CardTick();
        }

        /// <summary>Esc: over for this player only.</summary>
        internal static void Skip() {
            if (step == Step.Loading || step == Step.Waiting) { Report(2); cancel?.Cancel(); }
            together = false;
            closeMenuFrames = 3;
            End("Esc");
        }

        // ====================================================================
        // The small card while it loads or waits
        // ====================================================================
        private static GameObject card;
        private static TMPro.TextMeshProUGUI cardText;
        private static RectTransform cardBar;
        private const float CardW = 560f;

        private static void CardTick() {
            bool failed = step == Step.Idle && Time.realtimeSinceStartup < messageUntil;
            bool show = step == Step.Asking || step == Step.Loading || step == Step.Waiting || failed;
            if (!show) { if (card != null) { Object.Destroy(card); card = null; } return; }
            if (card == null) BuildCard();
            float p = step == Step.Loading ? Progress : step == Step.Waiting ? 1f : 0f;
            VanillaUI.SetText(cardText, failed ? message
                : step == Step.Asking ? UTSLocalization.Tr("uts.trailer.asking")
                : step == Step.Waiting ? UTSLocalization.Tr("uts.trailer.waiting") : UTSLocalization.Tr("uts.trailer.loading", Mathf.RoundToInt(p * 100f)));
            cardBar.sizeDelta = new Vector2((CardW - 72f) * p, 8f);
        }

        private static void BuildCard() {
            card = VanillaUI.Canvas("UTSTrailerCard", 9600, false);
            var top = new Vector2(0.5f, 1f);
            var panel = VanillaUI.Panel(card, new Vector2(CardW, 118f), top, top, new Vector2(0f, -150f));
            cardText = VanillaUI.Label(panel, "", 24f, Color.white, new Vector2(0, 1), new Vector2(1, 1), new Vector2(0.5f, 1),
                new Vector2(0, -18f), new Vector2(-72f, 34f), TMPro.TextAlignmentOptions.Center, TMPro.FontStyles.Bold);
            cardText.enableWordWrapping = false; cardText.enableAutoSizing = true; cardText.fontSizeMin = 13f; cardText.fontSizeMax = 24f;
            VanillaUI.Label(panel, UTSLocalization.Tr("uts.trailer.skip"), 17f, VanillaUI.Muted, new Vector2(0, 0), new Vector2(1, 0), new Vector2(0.5f, 0),
                new Vector2(0, 14f), new Vector2(-72f, 24f), TMPro.TextAlignmentOptions.Center);
            Bar(panel, VanillaUI.Rule).sizeDelta = new Vector2(CardW - 72f, 8f);
            cardBar = Bar(panel, VanillaUI.Teal);
        }

        // ---- the host's question ----
        private static GameObject question;
        private static RectTransform questionBar;
        private static float questionUntil;
        private const float QuestionW = 640f;

        private static void ShowQuestion(string authorName) {
            CloseQuestion();
            questionUntil = Time.realtimeSinceStartup + AskSeconds;
            question = VanillaUI.Canvas("UTSTrailerQuestion", 32100, false);
            var top = new Vector2(0.5f, 1f);
            var panel = VanillaUI.Panel(question, new Vector2(QuestionW, 186f), top, top, new Vector2(0f, -150f));
            var t = VanillaUI.Label(panel, UTSLocalization.Tr("uts.trailer.question", authorName), 23f, Color.white, new Vector2(0, 1), new Vector2(1, 1), new Vector2(0.5f, 1),
                new Vector2(0, -16f), new Vector2(-72f, 66f), TMPro.TextAlignmentOptions.Center, TMPro.FontStyles.Bold);
            t.enableAutoSizing = true; t.fontSizeMin = 13f; t.fontSizeMax = 23f;
            var bottom = new Vector2(0.5f, 0f);
            VanillaUI.Button(panel, UTSLocalization.Tr("uts.trailer.allow"), new Vector2(-142f, 20f), new Vector2(264f, 52f), VanillaUI.Green, () => Answer(true), bottom, bottom, bottom);
            VanillaUI.Button(panel, UTSLocalization.Tr("uts.trailer.decline"), new Vector2(142f, 20f), new Vector2(264f, 52f), VanillaUI.Red, () => Answer(false), bottom, bottom, bottom);
            questionBar = Bar(panel, VanillaUI.Teal);
            questionBar.anchoredPosition = new Vector2(36f, -92f);
        }

        // runs down; no answer counts as no
        private static void QuestionTick() {
            if (question == null) return;
            float left = questionUntil - Time.realtimeSinceStartup;
            if (left <= 0f) { Answer(false); return; }
            questionBar.sizeDelta = new Vector2((QuestionW - 72f) * left / AskSeconds, 6f);
        }

        private static void CloseQuestion() {
            if (question != null) Object.Destroy(question);
            question = null; questionBar = null;
        }

        internal static void DiagAnswer(bool allow) { if (question != null) Answer(allow); }

        private static RectTransform Bar(GameObject panel, Color c) {
            var go = new GameObject("Bar");
            go.transform.SetParent(panel.transform, false);
            var rt = VanillaUI.Rect(go, new Vector2(0, 1), new Vector2(0, 1), new Vector2(0, 1));
            rt.anchoredPosition = new Vector2(36f, -62f);
            var img = go.AddComponent<Image>();
            img.sprite = VanillaUI.Solid(); img.color = c; img.raycastTarget = false;
            return rt;
        }

        // ====================================================================
        // Playback: a canvas above everything (the lobby's own overlays draw over any camera), black, the video, a key hint
        // ====================================================================
        private static GameObject root;
        private static RectTransform rootRect, picture;
        private static RawImage pictureImage;
        private static CanvasGroup hint;
        private static VideoPlayer player;
        private static RenderTexture texture;
        private static bool playCalled, started;
        private const float HintSeconds = 6f, FadeSeconds = 0.35f;

        private static void Play() {
            string file = readyFile;
            if (file == null || !File.Exists(file)) { End("no file"); return; }
            try {
                DraftMusic.StopPreview();
                LobbyMenuUI.Instance?.Close();
                try { var chat = Fast.Hud?.Chat; if (chat != null && chat.IsOpenOrOpening) chat.ForceClosed(); } catch { }
                Enter(Step.Playing);
                playCalled = started = false;
                root = VanillaUI.Canvas("UTSTrailer", 32000, true);   // blocking: clicks, hotkeys and walking rest meanwhile
                rootRect = root.GetComponent<RectTransform>();
                var black = new GameObject("Black");
                black.transform.SetParent(root.transform, false);
                VanillaUI.Stretch(black);
                var bi = black.AddComponent<Image>();
                bi.sprite = VanillaUI.Solid(); bi.color = Color.black;

                texture = new RenderTexture(1920, 1080, 0, RenderTextureFormat.ARGB32);
                texture.Create();
                var pic = new GameObject("Video");
                pic.transform.SetParent(root.transform, false);
                picture = VanillaUI.Rect(pic, new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f));
                pictureImage = pic.AddComponent<RawImage>();
                pictureImage.texture = texture; pictureImage.raycastTarget = false; pictureImage.color = Color.black;

                var hintGo = new GameObject("Hint");
                hintGo.transform.SetParent(root.transform, false);
                var hrt = VanillaUI.Rect(hintGo, new Vector2(1, 1), new Vector2(1, 1), new Vector2(1, 1));
                hrt.anchoredPosition = new Vector2(-28f, -24f); hrt.sizeDelta = new Vector2(300f, 44f);
                hint = hintGo.AddComponent<CanvasGroup>();
                var back = VanillaUI.Rounded(hintGo, new Color(0f, 0f, 0f, 0.6f), 12);
                VanillaUI.Stretch(back);
                VanillaUI.Label(hintGo, UTSLocalization.Tr("uts.trailer.close"), 21f, Color.white, Vector2.zero, Vector2.one, new Vector2(0.5f, 0.5f),
                    Vector2.zero, new Vector2(-16f, 0f), TMPro.TextAlignmentOptions.Center);

                player = root.AddComponent<VideoPlayer>();
                player.playOnAwake = false;
                player.isLooping = false;
                player.source = VideoSource.Url;
                player.renderMode = VideoRenderMode.RenderTexture;
                player.targetTexture = texture;
                player.aspectRatio = VideoAspectRatio.FitInside;
                player.audioOutputMode = VideoAudioOutputMode.Direct;
                player.skipOnDrop = true;
                player.url = Path.GetFullPath(file);   // a plain path: file URLs with %20 fail in this Unity build (IntroFilm.Queue)
                try {
                    player.SetControlledAudioTrackCount(1);
                    player.EnableAudioTrack(0, true);
                    player.SetDirectAudioVolume(0, IntroFilm.Volume());
                } catch (Exception e) { Warn($"audio: {e.Message}"); }
                player.Prepare();
                VideoTick();
            } catch (Exception e) { Warn($"playback failed: {e}"); End("error"); }
        }

        private static void VideoTick() {
            try {
                float w = rootRect.rect.width, h = rootRect.rect.height, pw = Mathf.Min(w, h * 16f / 9f);
                picture.sizeDelta = new Vector2(pw, pw * 9f / 16f);
                float age = Time.realtimeSinceStartup - stepSince;
                if (!playCalled) {
                    if (player.isPrepared && player.width > 0 && player.length > 0) { player.Play(); playCalled = true; stepSince = Time.realtimeSinceStartup; }
                    else if (age > 10f) { Warn("the video did not prepare"); End("not playable"); }
                    return;
                }
                float t = (float)player.time, length = (float)player.length;
                if (player.isPlaying && t > 0f && !started) { started = true; Log($"playing, {length:F0} s, {player.width}x{player.height}, {player.audioTrackCount} audio track(s)"); }
                float a = !started ? 0f : Mathf.Min(Mathf.Clamp01(t / FadeSeconds), Mathf.Clamp01((length - t) / FadeSeconds));
                pictureImage.color = new Color(a, a, a, 1f);
                hint.alpha = Mathf.Clamp01(HintSeconds - age);
                if (started && !player.isPlaying || age > length + 8f) End("finished");
            } catch (Exception e) { Warn($"playback failed: {e}"); End("error"); }
        }

        private static void CleanupVideo() {
            try { if (player != null) player.Stop(); } catch { }
            try { if (root != null) { root.SetActive(false); Object.Destroy(root); } } catch { }   // inactive at once: ModalGuard lets go this frame
            try { if (texture != null) { texture.Release(); Object.Destroy(texture); } } catch { }
            root = null; rootRect = null; picture = null; pictureImage = null; hint = null; player = null; texture = null;
        }
    }

    public class TrailerFilmDriver : MonoBehaviour {
        public TrailerFilmDriver(IntPtr ptr) : base(ptr) { }

        public void Awake() {
            TrailerFilm.RegisterRpc();
            LobbyMenu.Add("uts.trailer", 55, InLobby, () => UTSLocalization.Tr("uts.trailer.button"), TrailerFilm.StartOwn, VanillaUI.Amber);
        }

        [HideFromIl2Cpp]
        private static bool InLobby() => LobbyScreen.Exists;

        public void Update() => TrailerFilm.Tick();
    }
}
