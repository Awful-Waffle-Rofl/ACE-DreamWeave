using System;
using System.Runtime.CompilerServices;

using ACE.Server.DebuffFeed;
using ACE.Server.Network.Enum;
using ACE.Server.Network.GameMessages;
using ACE.Server.WebQuestStatus;

namespace ACE.Server.Network.Handlers
{
    /// <summary>
    /// C2S DebuffSubscribe (0x44570012), sent by the DreamWeave web client at login-complete. Contract:
    /// Docs/WebClient/debuff-feed-v1.md. The retail client never sends it, so a retail session never gets a tracker and
    /// never receives a DebuffUpdate (0x44570013).
    /// </summary>
    public static class DreamWeaveDebuffFeedHandler
    {
        private static readonly ConditionalWeakTable<Session, WebSummaryRateGate> gates = new ConditionalWeakTable<Session, WebSummaryRateGate>();

        [GameMessage(GameMessageOpcode.DebuffSubscribe, SessionState.WorldConnected)]
        public static void DebuffSubscribe(ClientMessage message, Session session)
        {
            var player = session?.Player;

            if (player == null)
                return;

            HandleSubscribe(message, gates.GetValue(session, _ => new WebSummaryRateGate()), DateTime.UtcNow.Ticks, player.SubscribeDebuffFeed);
        }

        /// <summary>
        /// The handler body behind the session lookup: reads the payload, applies <see cref="TryAccept"/>, and on
        /// acceptance calls <paramref name="subscribe"/> with the stored version. Returns whether it subscribed.
        /// </summary>
        public static bool HandleSubscribe(ClientMessage message, WebSummaryRateGate gate, long nowTicks, Action<uint> subscribe)
        {
            if (!TryAccept(DreamWeaveQuestStatusHandler.ReadSubscribePayload(message), gate, nowTicks, out var version))
                return false;

            subscribe(version);
            return true;
        }

        /// <summary>
        /// Whether a Subscribe body is acted on, and the version to store. A payload under 8 bytes and version 0 are
        /// ignored without spending the rate gate; otherwise at most one Subscribe per 2 s per session passes. The stored
        /// version is min(version, 1).
        /// </summary>
        public static bool TryAccept(ReadOnlySpan<byte> payload, WebSummaryRateGate gate, long nowTicks, out uint version)
        {
            version = 0;

            if (!DebuffFeedWire.TryParseSubscribe(payload, out var requested, out _))
                return false;

            if (requested == 0)
                return false;

            if (gate == null || !gate.TryPass(nowTicks))
                return false;

            version = Math.Min(requested, DebuffFeedWire.Version);
            return true;
        }
    }
}
