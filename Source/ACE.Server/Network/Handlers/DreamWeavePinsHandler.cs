using System;
using System.Runtime.CompilerServices;

using ACE.Server.Entity.Actions;
using ACE.Server.Network.Enum;
using ACE.Server.Network.GameMessages;
using ACE.Server.Pins;

namespace ACE.Server.Network.Handlers
{
    /// <summary>
    /// C2S PinSubscribe (0x44570009) and PinRequest (0x4457000B), sent by the DreamWeave web client. Contract:
    /// Docs/WebClient/pins-v1.md. The retail client never sends either, so a retail session never gets a feed. Both handlers
    /// run on a network thread: they parse and gate, then hand every PinBook touch to the player's own action queue.
    /// </summary>
    public static class DreamWeavePinsHandler
    {
        private static readonly ConditionalWeakTable<Session, WebSummaryRateGate> subscribeGates = new ConditionalWeakTable<Session, WebSummaryRateGate>();
        private static readonly ConditionalWeakTable<Session, PinRequestGate> requestGates = new ConditionalWeakTable<Session, PinRequestGate>();

        [GameMessage(GameMessageOpcode.PinSubscribe, SessionState.WorldConnected)]
        public static void PinSubscribe(ClientMessage message, Session session)
        {
            var player = session?.Player;

            if (player == null)
                return;

            if (!TryAcceptSubscribe(ReadPayload(message), subscribeGates.GetValue(session, _ => new WebSummaryRateGate()), DateTime.UtcNow.Ticks, out var version))
                return;

            player.EnqueueAction(new ActionEventDelegate(() => player.SubscribePins(version)));
        }

        [GameMessage(GameMessageOpcode.PinRequest, SessionState.WorldConnected)]
        public static void PinRequest(ClientMessage message, Session session)
        {
            var player = session?.Player;

            if (player == null)
                return;

            if (!requestGates.GetValue(session, _ => new PinRequestGate()).TryPass(DateTime.UtcNow.Ticks))
                return;

            if (!PinWire.TryParseRequest(ReadPayload(message), out var body))
                return;

            player.EnqueueAction(new ActionEventDelegate(() => player.RequestPin(body)));
        }

        /// <summary>
        /// Everything after the opcode. Reads through the message's BinaryReader: an unsplit message is built with
        /// <c>new ClientMessage(byte[])</c>, whose MemoryStream is not exposable, so GetBuffer() would throw there.
        /// </summary>
        public static byte[] ReadPayload(ClientMessage message)
        {
            var data = message.Data;
            var remaining = (int)Math.Max(0, data.Length - data.Position);

            return message.Payload.ReadBytes(remaining);
        }

        /// <summary>
        /// Whether a Subscribe body is acted on, and the version to store. A payload under 4 bytes and version 0 are ignored
        /// without spending the rate gate; otherwise at most one Subscribe per 2 s per session passes. The stored version is
        /// min(version, 1).
        /// </summary>
        public static bool TryAcceptSubscribe(ReadOnlySpan<byte> payload, WebSummaryRateGate gate, long nowTicks, out uint version)
        {
            version = 0;

            if (!PinWire.TryParseSubscribe(payload, out var requested))
                return false;

            if (gate == null || !gate.TryPass(nowTicks))
                return false;

            version = Math.Min(requested, PinWire.Version);
            return true;
        }
    }
}
