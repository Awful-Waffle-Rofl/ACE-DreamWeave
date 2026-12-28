using System;
using System.Runtime.CompilerServices;

using ACE.Server.Entity.Actions;
using ACE.Server.Network.Enum;
using ACE.Server.Network.GameMessages;
using ACE.Server.Pins;
using ACE.Server.QuestTracker;

namespace ACE.Server.Network.Handlers
{
    /// <summary>
    /// C2S QuestTrackerSubscribe (0x4457000C) and QuestTrackerRequest (0x4457000E), sent by the DreamWeave web client.
    /// Contracts: Docs/WebClient/quest-tracker-v1.md and quest-tracker-v2.md. The retail client never sends either. Both run on a network thread:
    /// they parse and gate, then hand the work to the player's own action queue.
    /// </summary>
    public static class DreamWeaveQuestTrackerHandler
    {
        private static readonly ConditionalWeakTable<Session, WebSummaryRateGate> subscribeGates = new ConditionalWeakTable<Session, WebSummaryRateGate>();
        private static readonly ConditionalWeakTable<Session, PinRequestGate> requestGates = new ConditionalWeakTable<Session, PinRequestGate>();

        [GameMessage(GameMessageOpcode.QuestTrackerSubscribe, SessionState.WorldConnected)]
        public static void QuestTrackerSubscribe(ClientMessage message, Session session)
        {
            var player = session?.Player;

            if (player == null)
                return;

            var payload = DreamWeavePinsHandler.ReadPayload(message);

            if (!TryAcceptSubscribe(payload, subscribeGates.GetValue(session, _ => new WebSummaryRateGate()), DateTime.UtcNow.Ticks))
                return;

            // The highest version the client parses; the session is answered in min(that, QuestTrackerWire.MaxVersion). TryAcceptSubscribe parsed it already.
            QuestTrackerWire.TryParseSubscribe(payload, out var clientVersion, out _);

            player.EnqueueAction(new ActionEventDelegate(() => player.OnQuestTrackerSubscribe(clientVersion)));
        }

        [GameMessage(GameMessageOpcode.QuestTrackerRequest, SessionState.WorldConnected)]
        public static void QuestTrackerRequest(ClientMessage message, Session session)
        {
            var player = session?.Player;

            if (player == null)
                return;

            if (!requestGates.GetValue(session, _ => new PinRequestGate()).TryPass(DateTime.UtcNow.Ticks))
                return;

            if (!QuestTrackerWire.TryParseRequest(DreamWeavePinsHandler.ReadPayload(message), out var req))
                return;

            player.EnqueueAction(new ActionEventDelegate(() => player.OnQuestTrackerRequest(req)));
        }

        /// <summary>
        /// Whether a Subscribe body is acted on. A payload under 8 bytes and version 0 are ignored without spending the rate
        /// gate; otherwise at most one Subscribe per 2 s per session passes.
        /// </summary>
        public static bool TryAcceptSubscribe(ReadOnlySpan<byte> payload, WebSummaryRateGate gate, long nowTicks)
        {
            if (!QuestTrackerWire.TryParseSubscribe(payload, out _, out _))
                return false;

            return gate != null && gate.TryPass(nowTicks);
        }
    }
}
