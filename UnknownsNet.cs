// Copyright (C) 2026 DaUnknown-0. Licensed under GPL-3.0-or-later.
//
// SHARED NETWORK CHECKS.
//
// One bug kept coming back in every mod separately, because every mod carried its own copy of the code: a
// receiver that believed what a message said about its sender. This file is the one place for that. No
// cross-assembly references: it is duplicated verbatim per mod (only the namespace differs), exactly like
// UnknownsCollective.cs. Fix a rule here and copy the file to the other mods.
// (What a download must look like before it replaces a plugin is in PluginDownload.cs.)

using UnityEngine;

namespace UsefulTORStuff {
    internal static class UnknownsNet {
        /// <summary>The client a message really came from: the owner of the object the RPC arrived on. Never
        /// take a client id out of the payload, any client can write any number there. -1 without a sender.</summary>
        internal static int SenderClientId(PlayerControl sender) => sender == null ? -1 : sender.OwnerId;

        /// <summary>The sender exists, is in the game and alive.</summary>
        internal static bool SenderAlive(PlayerControl sender) =>
            sender != null && sender.Data != null && !sender.Data.IsDead && !sender.Data.Disconnected;

        /// <summary>The message came from the host (owner of the sending object, not a field in the payload).</summary>
        internal static bool SenderIsHost(PlayerControl sender) =>
            sender != null && AmongUsClient.Instance != null && sender.OwnerId == AmongUsClient.Instance.HostId;

        /// <summary>Host side: the sender stands within reach of a point. slack covers the distance a player
        /// moves between pressing and the message arriving; keep it generous, a wrongly refused action is worse
        /// than a cheat by a modified client.</summary>
        internal static bool SenderNear(PlayerControl sender, Vector2 point, float reach, float slack = 2f) =>
            SenderAlive(sender) && Vector2.Distance(sender.GetTruePosition(), point) <= reach + slack;
    }
}
