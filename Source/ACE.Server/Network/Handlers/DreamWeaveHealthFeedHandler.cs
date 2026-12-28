using System;
using System.Runtime.CompilerServices;

using ACE.Server.HealthFeed;
using ACE.Server.Network.Enum;
using ACE.Server.Network.GameMessages;
using ACE.Server.WebQuestStatus;

namespace ACE.Server.Network.Handlers
{
    /// <summary>
    /// C2S HealthSubscribe (0x44570018), sent by the DreamWeave web client. Contract: Docs/WebClient/health-feed-v1.md.
    /// The retail client never sends it, so a retail session never gets a tracker and never receives a HealthUpdate
    /// (0x44570019). The rate gate is this feed's own, so both feeds' subscribes can arrive back to back.
    /// </summary>
    public static class DreamWeaveHealthFeedHandler
    {
        private static readonly ConditionalWeakTable<Session, WebSummaryRateGate> gates = new ConditionalWeakTable<Session, WebSummaryRateGate>();

        [GameMessage(GameMessageOpcode.HealthSubscribe, SessionState.WorldConnected)]
        public static void HealthSubscribe(ClientMessage message, Session session)
        {
            var player = session?.Player;

            if (player == null)
                return;

            HandleSubscribe(message, gates.GetValue(session, _ => new WebSummaryRateGate()), DateTime.UtcNow.Ticks, player.SubscribeHealthFeed);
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

            if (!HealthFeedWire.TryParseSubscribe(payload, out var requested, out _))
                return false;

            if (requested == 0)
                return false;

            if (gate == null || !gate.TryPass(nowTicks))
                return false;

            version = Math.Min(requested, HealthFeedWire.Version);
            return true;
        }
    }
}
