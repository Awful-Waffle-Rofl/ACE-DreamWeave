using System;
using System.Runtime.CompilerServices;

using ACE.Server.Network.Enum;
using ACE.Server.Network.GameMessages;
using ACE.Server.WebAutoPlayZone;

namespace ACE.Server.Network.Handlers
{
    /// <summary>
    /// C2S AutoPlayZoneSubscribe (0x44570005), sent by the DreamWeave web client at login-complete. Contract:
    /// Docs/WebClient/autoplay-zone-v1.md. The retail client never sends it, so a retail session never receives an
    /// AutoPlayZoneUpdate (0x44570006).
    /// </summary>
    public static class DreamWeaveAutoPlayZoneHandler
    {
        private static readonly ConditionalWeakTable<Session, WebSummaryRateGate> gates = new ConditionalWeakTable<Session, WebSummaryRateGate>();

        [GameMessage(GameMessageOpcode.AutoPlayZoneSubscribe, SessionState.WorldConnected)]
        public static void AutoPlayZoneSubscribe(ClientMessage message, Session session)
        {
            var player = session?.Player;

            if (player == null)
                return;

            HandleSubscribe(message, gates.GetValue(session, _ => new WebSummaryRateGate()), DateTime.UtcNow.Ticks, player.SubscribeAutoPlayZone);
        }

        /// <summary>
        /// The handler body behind the session lookup: reads the payload, applies <see cref="TryAccept"/>, and on
        /// acceptance calls <paramref name="subscribe"/>. Returns whether it subscribed.
        /// </summary>
        public static bool HandleSubscribe(ClientMessage message, WebSummaryRateGate gate, long nowTicks, Action subscribe)
        {
            if (!TryAccept(ReadSubscribePayload(message), gate, nowTicks))
                return false;

            subscribe();
            return true;
        }

        /// <summary>
        /// Everything after the opcode. Reads through the message's BinaryReader: an unsplit message is built with
        /// <c>new ClientMessage(byte[])</c>, whose MemoryStream is not exposable, so GetBuffer() would throw there.
        /// </summary>
        public static byte[] ReadSubscribePayload(ClientMessage message)
        {
            var data = message.Data;
            var remaining = (int)Math.Max(0, data.Length - data.Position);

            return message.Payload.ReadBytes(remaining);
        }

        /// <summary>
        /// Whether a Subscribe body is acted on. A payload under 8 bytes and version 0 are ignored without spending the
        /// rate gate; otherwise at most one Subscribe per 2 s per session passes.
        /// </summary>
        public static bool TryAccept(ReadOnlySpan<byte> payload, WebSummaryRateGate gate, long nowTicks)
        {
            if (!AutoPlayZoneWire.TryParseSubscribe(payload, out _, out _))
                return false;

            return gate != null && gate.TryPass(nowTicks);
        }
    }
}
