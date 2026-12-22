// Useful TOR Stuff - Copyright (C) 2026 DaUnknown-0
// Feedback module, taken over from the standalone Unknown's Feedback (2026-10-30).
// Licensed under GPL-3.0-or-later. See LICENSE for details.

/*
 * FeedbackNet - delivery of the outbox to the author's client.
 *
 * Own callId 233 (free as a callId; 233 is only a module byte on UC's channel 230, see ID-Registry.md):
 *
 *   [233][0][id][created i32][map][x f32][y f32][shape][w f32][h f32][phase][ghost][roundSec f32][category][text][author][version]
 *        note, player -> author only (targeted at the author's client id)
 *        (since 2026-10-28 two more fields at the end: [parts][edited i32]; the text field holds the first 300 chars)
 *   [233][1][id]
 *        ack, author -> that player only; the player drops the note from its outbox
 *   [233][2][id][index][total][chunk]
 *        the rest of a long note (up to 1000 chars) in parts of 300 chars, sent one per send slot BEFORE the note
 *        itself; the author assembles them when the note arrives and acks only a complete note
 *   [233][3][id][version][reply][snippet]
 *        author -> the note's sender only: the note went into the game (FeedbackReplies, 2026-11-05)
 *   [233][4][id]
 *        ack of 3, player -> author; the author marks it delivered in done.json
 *   [233][5..7]
 *        the lobby skin vote, see FeedbackSkinVote
 *
 * Rules that keep this harmless:
 *  - Sending happens only in the lobby (no ShipStatus), so a position never travels during a round.
 *  - Paced: one note every 0.5 s, a note without an ack is retried after 20 s. A lobby full of notes
 *    therefore never becomes a burst (the Modded EU server drops clients on bursts, see UTS 1.5.2).
 *  - The sender is the PlayerControl the message arrived on (transport), never a payload field.
 *    An ack counts only from the author; the author's client caps notes per sender and process.
 *  - Text and names are cut to fixed lengths on both ends.
 */

using System;
using System.Collections.Generic;
using HarmonyLib;
using Hazel;
using UnityEngine;

namespace UsefulTORStuff;

internal static class FeedbackNet
{
    internal const byte CallId = 233;
    private const byte SubNote = 0, SubAck = 1, SubPart = 2, SubDone = 3, SubDoneAck = 4, SubVote = 5, SubVoteChoice = 6, SubVoteResult = 7;

    internal const int MaxText = FeedbackMultipart.MaxText;
    private const int Chunk = FeedbackMultipart.Chunk, MaxParts = FeedbackMultipart.MaxParts;
    private static readonly Dictionary<string, int> partProgress = new();                 // sender: next part to send
    private static readonly Dictionary<(string Key, string Id), string[]> partsIn = new();  // author: received parts
    private const int MaxName = 32, MaxMap = 32, MaxPerSender = 200;
    private const int MaxPendingPerSender = 8, MaxPendingTotal = 256;   // unfinished multipart notes (partsIn)
    private const float SendGap = 0.5f, RetryAfter = 20f;

    private static readonly Dictionary<string, float> lastSent = new();
    private static readonly Dictionary<string, int> receivedFrom = new();
    private static float nextSend;
    private static int ackedThisLobby;
    private static float lastAckAt = -1f;
    private static string ownerName = "";

    internal static void Init() { }

    internal static bool InLobby()
    {
        try {
            var c = AmongUsClient.Instance;
            return c != null && c.NetworkMode != NetworkModes.FreePlay
                   && Fast.LobbyUp && !Fast.ShipUp
                   && Fast.MeUp;
        } catch { return false; }
    }

    /// <summary>Called every frame (HudManager.Update postfix).</summary>
    internal static void Tick()
    {
        // one summary line once the acks have stopped coming for a moment
        if (ackedThisLobby > 0 && Time.realtimeSinceStartup - lastAckAt > 2.5f) {
            FeedbackToast.Show(FeedbackText.Get("delivered", ackedThisLobby, FeedbackText.Plain(ownerName)), FeedbackToast.Kind.Good);
            ackedThisLobby = 0;
        }

        FeedbackReplies.Tick();
        FeedbackSkinVote.Tick();

        if (!InLobby()) return;
        if (FeedbackOwner.LocalIsOwner) {
            // notes written on this machine under another account end up here; the author keeps them
            if (FeedbackStore.Outbox.Count > 0) foreach (var n in new List<FeedbackNote>(FeedbackStore.Outbox)) {
                n.Received = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                n.FromKey = FeedbackOwner.KeyOf(PlayerControl.LocalPlayer);
                // Audit 16.11. UTS-1-11: Outbox bei fehlgeschlagenem Schreiben erhalten.
                if (FeedbackStore.AddToInbox(n) || (FeedbackStore.InInbox(n.Id) && FeedbackStore.InboxEdited(n.Id) >= n.Edited))
                    FeedbackStore.RemoveFromOutbox(n.Id);
            }
            DeliverReplies();
            return;
        }
        if (FeedbackStore.Outbox.Count == 0) return;
        float now = Time.realtimeSinceStartup;
        if (now < nextSend) return;
        var owner = FeedbackOwner.Find();
        // author not in this lobby: look again in a second, not every frame (PERF_UTS.md no. 1)
        if (owner == null) { nextSend = now + 1f; return; }

        foreach (var n in FeedbackStore.Outbox) {
            if (lastSent.TryGetValue(n.Id, out float t) && now - t < RetryAfter) continue;
            int parts = Parts(n.Text);
            partProgress.TryGetValue(n.Id, out int next);
            if (next < 1) next = 1;
            if (next < parts) {
                // die Teile 1..k-1 zuerst, je einer pro Sendetakt
                SendPart(owner, n, next, parts);
                partProgress[n.Id] = next + 1;
                nextSend = now + SendGap;
                return;
            }
            partProgress.Remove(n.Id);
            if (Send(owner, n)) {
                lastSent[n.Id] = now;
                ownerName = owner.Data?.PlayerName ?? "";
            }
            nextSend = now + SendGap;
            return;
        }
    }

    // ---- replies (author -> player) ----

    private static readonly Dictionary<string, float> replySent = new();
    private static readonly Dictionary<string, int> replyUnacked = new();      // per player: sends without any ack
    private static readonly Dictionary<string, float> replyPausedUntil = new();
    private const int UnackedBeforePause = 5;
    private const float PauseFor = 120f;

    /// <summary>The author's client in the lobby: one undelivered reply per send slot to the player it belongs to.
    /// A player whose client never acks (no UTS) is left alone for two minutes after a few tries.</summary>
    private static void DeliverReplies()
    {
        float now = Time.realtimeSinceStartup;
        if (now < nextSend) return;
        nextSend = now + 0.25f;   // nobody to tell anything: look four times a second, not every frame
        FeedbackReplies.ReloadDoneIfChanged();
        foreach (var p in Fast.Players) {
            if (p == null || p == PlayerControl.LocalPlayer || p.Data == null || p.Data.Disconnected) continue;
            string key = FeedbackOwner.KeyOf(p);
            if (replyPausedUntil.TryGetValue(key, out float until) && now < until) continue;
            foreach (var r in FeedbackReplies.PendingFor(key)) {
                if (replySent.TryGetValue(r.Id, out float t) && now - t < RetryAfter) continue;
                if (SendReply(p, r)) {
                    replySent[r.Id] = now;
                    replyUnacked.TryGetValue(key, out int miss);
                    replyUnacked[key] = ++miss;
                    if (miss >= UnackedBeforePause) { replyPausedUntil[key] = now + PauseFor; replyUnacked[key] = 0; }
                }
                nextSend = now + SendGap;
                return;
            }
        }
    }

    private static bool SendReply(PlayerControl to, FeedbackReply r)
    {
        try {
            var client = AmongUsClient.Instance;
            var w = client.StartRpcImmediately(PlayerControl.LocalPlayer.NetId, CallId, SendOption.Reliable, to.OwnerId);
            w.Write(SubDone);
            w.Write(r.Id);
            w.Write(Cut(r.Version, FeedbackReplies.MaxVersion));
            w.Write(Cut(r.Reply, FeedbackReplies.MaxReply));
            w.Write(Cut(r.Snippet, FeedbackReplies.MaxSnippet));
            client.FinishRpcImmediately(w);
            return true;
        } catch (Exception e) {
            UsefulTORStuffPlugin.Logger.LogError($"[Feedback] reply send failed: {e.Message}");
            return false;
        }
    }

    private static void ReceiveReply(PlayerControl sender, MessageReader r)
    {
        var reply = new FeedbackReply {
            Id = Cut(r.ReadString(), 16),
            Version = Cut(r.ReadString(), FeedbackReplies.MaxVersion),
            Reply = Cut(r.ReadString(), FeedbackReplies.MaxReply),
            Snippet = Cut(r.ReadString(), FeedbackReplies.MaxSnippet),
        };
        if (sender == null || !FeedbackOwner.IsOwner(sender) || string.IsNullOrEmpty(reply.Id)) return;
        // Audit 16.11. UTS-1-12: ohne persistierte Antwort keine Empfangsbestätigung.
        if (!FeedbackReplies.Store(reply, sender.Data?.PlayerName) && !FeedbackReplies.Has(reply.Id)) return;
        UsefulTORStuffPlugin.Logger.LogInfo($"[Feedback] note {reply.Id} done ({reply.Version})");
        try {
            var client = AmongUsClient.Instance;
            var w = client.StartRpcImmediately(PlayerControl.LocalPlayer.NetId, CallId, SendOption.Reliable, sender.OwnerId);
            w.Write(SubDoneAck);
            w.Write(reply.Id);
            client.FinishRpcImmediately(w);
        } catch (Exception e) {
            UsefulTORStuffPlugin.Logger.LogError($"[Feedback] reply ack failed: {e.Message}");
        }
    }

    private static void ReceiveReplyAck(PlayerControl sender, MessageReader r)
    {
        string id = Cut(r.ReadString(), 16);
        if (sender == null || !FeedbackOwner.LocalIsOwner) return;
        string key = FeedbackOwner.KeyOf(sender);
        FeedbackReplies.MarkDelivered(key, id);
        replySent.Remove(id);
        replyUnacked[key] = 0;
    }

    // ---- skin vote ----

    internal static void SendVoteStart(string voteId, int seconds, string[] options)
    {
        try {
            var client = AmongUsClient.Instance;
            var w = client.StartRpcImmediately(PlayerControl.LocalPlayer.NetId, CallId, SendOption.Reliable, -1);
            w.Write(SubVote);
            w.Write(voteId);
            w.Write((byte)seconds);
            w.Write((byte)options.Length);
            foreach (var o in options) w.Write(Cut(o, FeedbackSkinVote.MaxOption));
            client.FinishRpcImmediately(w);
        } catch (Exception e) { UsefulTORStuffPlugin.Logger.LogError($"[Feedback] vote start failed: {e.Message}"); }
    }

    internal static void SendVoteChoice(string voteId, byte choice)
    {
        var owner = FeedbackOwner.Find();
        if (owner == null) return;
        try {
            var client = AmongUsClient.Instance;
            var w = client.StartRpcImmediately(PlayerControl.LocalPlayer.NetId, CallId, SendOption.Reliable, owner.OwnerId);
            w.Write(SubVoteChoice);
            w.Write(voteId);
            w.Write(choice);
            client.FinishRpcImmediately(w);
        } catch (Exception e) { UsefulTORStuffPlugin.Logger.LogError($"[Feedback] vote choice failed: {e.Message}"); }
    }

    internal static void SendVoteResult(string voteId, byte winner, int[] counts)
    {
        try {
            var client = AmongUsClient.Instance;
            var w = client.StartRpcImmediately(PlayerControl.LocalPlayer.NetId, CallId, SendOption.Reliable, -1);
            w.Write(SubVoteResult);
            w.Write(voteId);
            w.Write(winner);
            w.Write((byte)counts.Length);
            foreach (var c in counts) w.Write((byte)Mathf.Clamp(c, 0, 255));
            client.FinishRpcImmediately(w);
        } catch (Exception e) { UsefulTORStuffPlugin.Logger.LogError($"[Feedback] vote result failed: {e.Message}"); }
    }

    private static void ReceiveVote(PlayerControl sender, MessageReader r)
    {
        string voteId = Cut(r.ReadString(), 16);
        int seconds = r.ReadByte();
        int n = r.ReadByte();
        if (n > FeedbackSkinVote.MaxOptions) return;
        var options = new string[n];
        for (int i = 0; i < n; i++) options[i] = Cut(r.ReadString(), FeedbackSkinVote.MaxOption);
        if (sender == null || !FeedbackOwner.IsOwner(sender) || FeedbackOwner.LocalIsOwner || !InLobby()) return;
        FeedbackSkinVote.Show(voteId, seconds, options);
    }

    private static void ReceiveVoteChoice(PlayerControl sender, MessageReader r)
    {
        string voteId = Cut(r.ReadString(), 16);
        byte choice = r.ReadByte();
        if (sender == null || !FeedbackOwner.LocalIsOwner) return;
        FeedbackSkinVote.ReceiveChoice(FeedbackOwner.KeyOf(sender), voteId, choice);
    }

    private static void ReceiveVoteResult(PlayerControl sender, MessageReader r)
    {
        string voteId = Cut(r.ReadString(), 16);
        int winner = r.ReadByte();
        int n = r.ReadByte();
        if (n > FeedbackSkinVote.MaxOptions) return;
        var counts = new int[n];
        for (int i = 0; i < n; i++) counts[i] = r.ReadByte();
        if (sender == null || !FeedbackOwner.IsOwner(sender) || FeedbackOwner.LocalIsOwner) return;
        if (!InLobby() && !FeedbackSkinVote.TestOutsideLobby) return;   // like the vote itself: lobby only
        FeedbackSkinVote.ShowResult(voteId, winner == 255 ? -1 : winner, counts);
    }

    private static bool Send(PlayerControl owner, FeedbackNote n)
    {
        try {
            var client = AmongUsClient.Instance;
            var w = client.StartRpcImmediately(PlayerControl.LocalPlayer.NetId, CallId, SendOption.Reliable, owner.OwnerId);
            w.Write(SubNote);
            w.Write(n.Id);
            w.Write((int)n.Created);
            w.Write(Cut(n.Map, MaxMap));
            w.Write(n.X);
            w.Write(n.Y);
            w.Write(n.Shape);
            w.Write(n.W);
            w.Write(n.H);
            w.Write(Cut(n.Phase, 16));
            w.Write(n.Ghost);
            w.Write(n.RoundSec);
            w.Write(n.Category);
            w.Write(Cut(n.Text, Chunk));
            w.Write(Cut(n.Author, MaxName));
            w.Write(Cut(n.Version, 16));
            w.Write((byte)Parts(n.Text));
            w.Write((int)n.Edited);
            client.FinishRpcImmediately(w);
            UsefulTORStuffPlugin.Logger.LogInfo($"[Feedback] sent note {n.Id} to the author (client {owner.OwnerId})");
            return true;
        } catch (Exception e) {
            UsefulTORStuffPlugin.Logger.LogError($"[Feedback] send failed: {e.Message}");
            return false;
        }
    }

    private static int Parts(string text)
    {
        int len = Math.Min((text ?? "").Length, MaxText);
        return Math.Max(1, Math.Min(MaxParts, (len + Chunk - 1) / Chunk));
    }

    private static void SendPart(PlayerControl owner, FeedbackNote n, int index, int total)
    {
        try {
            var client = AmongUsClient.Instance;
            var w = client.StartRpcImmediately(PlayerControl.LocalPlayer.NetId, CallId, SendOption.Reliable, owner.OwnerId);
            w.Write(SubPart);
            w.Write(n.Id);
            w.Write((byte)index);
            w.Write((byte)total);
            string text = Cut(n.Text, MaxText);
            w.Write(text.Substring(index * Chunk, Math.Min(Chunk, text.Length - index * Chunk)));
            client.FinishRpcImmediately(w);
        } catch (Exception e) {
            UsefulTORStuffPlugin.Logger.LogError($"[Feedback] part send failed: {e.Message}");
        }
    }

    private static void ReceivePart(PlayerControl sender, MessageReader r)
    {
        string id = Cut(r.ReadString(), 16);
        int index = r.ReadByte(), total = r.ReadByte();
        string chunk = Cut(r.ReadString(), Chunk);
        if (sender == null || !FeedbackOwner.LocalIsOwner || total < 2 || total > MaxParts || index < 1 || index >= total) return;
        var key = (FeedbackOwner.KeyOf(sender), id);
        if (!partsIn.ContainsKey(key)) {
            // Bounded: at most MaxPendingPerSender unfinished notes per sender (his older ones are dropped, a
            // lost note is resent) and MaxPendingTotal overall, so random ids cannot grow this for the session.
            int mineCount = 0;
            foreach (var k in partsIn.Keys) if (k.Key == key.Item1) mineCount++;
            if (mineCount >= MaxPendingPerSender) {
                var drop = new List<(string Key, string Id)>();
                foreach (var k in partsIn.Keys) if (k.Key == key.Item1) drop.Add(k);
                foreach (var k in drop) partsIn.Remove(k);
            }
            if (partsIn.Count >= MaxPendingTotal) partsIn.Clear();
        }
        if (!partsIn.TryGetValue(key, out var arr) || arr.Length != total) partsIn[key] = arr = new string[total];
        arr[index] = chunk;
    }

    private static void SendAck(PlayerControl to, string id)
    {
        try {
            var client = AmongUsClient.Instance;
            var w = client.StartRpcImmediately(PlayerControl.LocalPlayer.NetId, CallId, SendOption.Reliable, to.OwnerId);
            w.Write(SubAck);
            w.Write(id);
            client.FinishRpcImmediately(w);
        } catch (Exception e) {
            UsefulTORStuffPlugin.Logger.LogError($"[Feedback] ack failed: {e.Message}");
        }
    }

    private static void Handle(PlayerControl sender, MessageReader r)
    {
        byte sub = r.ReadByte();
        if (sub == SubNote) ReceiveNote(sender, r);
        else if (sub == SubAck) ReceiveAck(sender, r);
        else if (sub == SubPart) ReceivePart(sender, r);
        else if (sub == SubDone) ReceiveReply(sender, r);
        else if (sub == SubDoneAck) ReceiveReplyAck(sender, r);
        else if (sub == SubVote) ReceiveVote(sender, r);
        else if (sub == SubVoteChoice) ReceiveVoteChoice(sender, r);
        else if (sub == SubVoteResult) ReceiveVoteResult(sender, r);
    }

    private static void ReceiveNote(PlayerControl sender, MessageReader r)
    {
        var n = new FeedbackNote {
            Id = Cut(r.ReadString(), 16),
            Created = r.ReadInt32(),
            Map = Cut(r.ReadString(), MaxMap),
            X = r.ReadSingle(),
            Y = r.ReadSingle(),
            Shape = r.ReadByte(),
            W = r.ReadSingle(),
            H = r.ReadSingle(),
            Phase = Cut(r.ReadString(), 16),
            Ghost = r.ReadBoolean(),
            RoundSec = r.ReadSingle(),
            Category = r.ReadByte(),
            Text = Cut(r.ReadString(), Chunk),
        };
        r.ReadString();   // the sender's own idea of its name; the transport's name below is what counts
        n.Version = Cut(r.ReadString(), 16);
        int parts = 1;
        if (r.BytesRemaining >= 5) { parts = r.ReadByte(); n.Edited = r.ReadInt32(); }   // since 2026-10-28
        if (parts < 1 || parts > MaxParts) return;
        if (parts >= 2 && sender != null) {
            var pkey = (FeedbackOwner.KeyOf(sender), n.Id);
            if (!partsIn.TryGetValue(pkey, out var arr) || arr.Length != parts) return;            // parts missing: no ack, the sender retries
            if (!FeedbackMultipart.TryJoin(n.Text, arr, parts, out var complete)) return;
            n.Text = complete;
            partsIn.Remove(pkey);
        }

        if (sender == null || !FeedbackOwner.LocalIsOwner) return;   // targeted at the author; anything else is stray
        if (string.IsNullOrEmpty(n.Id) || string.IsNullOrWhiteSpace(n.Text)) return;
        if (!Finite(n.X) || !Finite(n.Y) || !Finite(n.W) || !Finite(n.H)) return;
        if (n.Shape > 2) n.Shape = 0;
        n.W = Mathf.Clamp(n.W, 0f, 300f);
        n.H = Mathf.Clamp(n.H, 0f, 300f);

        string key = FeedbackOwner.KeyOf(sender);
        bool known = FeedbackStore.InInbox(n.Id);
        if (known && n.Edited > FeedbackStore.InboxEdited(n.Id)) {
            // an edited note: replaces the old line (same sender only, the id is the sender's; checked in
            // FeedbackStore). Edits count towards MaxPerSender too: each one rewrites the whole inbox file.
            receivedFrom.TryGetValue(key, out int edits);
            if (edits >= MaxPerSender) {
                UsefulTORStuffPlugin.Logger.LogWarning($"[Feedback] {key} sent more than {MaxPerSender} notes this session - edit ignored");
                return;
            }
            receivedFrom[key] = edits + 1;
            n.Author = Cut(sender.Data?.PlayerName ?? "", MaxName);
            n.FromKey = key;
            n.Received = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (!FeedbackStore.AddToInbox(n)) return;
            UsefulTORStuffPlugin.Logger.LogInfo($"[Feedback] note {n.Id} from {n.Author} edited");
            FeedbackToast.Show(FeedbackText.Get("received.edit", FeedbackText.Plain(n.Author), FeedbackText.Plain(n.Text)), FeedbackToast.Kind.Info);
        }
        if (!known) {
            receivedFrom.TryGetValue(key, out int count);
            if (count >= MaxPerSender) {
                UsefulTORStuffPlugin.Logger.LogWarning($"[Feedback] {key} sent more than {MaxPerSender} notes this session - ignored");
                return;   // no ack either: the notes stay in that player's outbox for another day
            }
            receivedFrom[key] = count + 1;
            n.Author = Cut(sender.Data?.PlayerName ?? "", MaxName);
            n.FromKey = key;
            n.Received = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (FeedbackStore.AddToInbox(n)) {
                UsefulTORStuffPlugin.Logger.LogInfo($"[Feedback] note {n.Id} from {n.Author} ({n.Map}, {FeedbackCategories.Key(n.Category)})");
                FeedbackToast.Show(FeedbackText.Get("received", FeedbackText.Plain(n.Author), FeedbackText.MapName(n.Map),
                                                    FeedbackText.Category(n.Category), FeedbackText.Plain(n.Text)),
                                   FeedbackToast.Kind.Info);
            } else return;   // write failed: no ack, the sender retries
        }
        SendAck(sender, n.Id);
    }

    private static void ReceiveAck(PlayerControl sender, MessageReader r)
    {
        string id = r.ReadString();
        if (!FeedbackOwner.IsOwner(sender)) return;
        if (FeedbackStore.RemoveFromOutbox(id)) {
            lastSent.Remove(id);
            ackedThisLobby++;
            lastAckAt = Time.realtimeSinceStartup;
            ownerName = sender.Data?.PlayerName ?? ownerName;
            UsefulTORStuffPlugin.Logger.LogInfo($"[Feedback] note {id} delivered");
        }
    }

    private static bool Finite(float f) => !float.IsNaN(f) && !float.IsInfinity(f);

    private static string Cut(string s, int max)
    {
        s ??= "";
        return s.Length <= max ? s : s.Substring(0, max);
    }

    [HarmonyPatch(typeof(PlayerControl), nameof(PlayerControl.HandleRpc))]
    private static class HandleRpcPatch
    {
        [HarmonyPriority(Priority.High)]
        public static bool Prefix(PlayerControl __instance, byte callId, MessageReader reader)
        {
            if (callId != CallId) return true;
            try { Handle(__instance, reader); }
            catch (Exception e) { UsefulTORStuffPlugin.Logger.LogError($"[Feedback] receive failed: {e.Message}"); }
            return false;   // callId 233 is ours
        }
    }
}
