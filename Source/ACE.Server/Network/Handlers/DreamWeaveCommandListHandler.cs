using System;
using System.Runtime.CompilerServices;

using ACE.Server.Command;
using ACE.Server.Network.Enum;
using ACE.Server.Network.GameMessages;
using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.WebCommandList;

namespace ACE.Server.Network.Handlers
{
    /// <summary>
    /// C2S DreamWeaveCommandListRequest (0x44570007), sent by the DreamWeave web client for its command autocomplete;
    /// answered with <see cref="GameMessageDreamWeaveCommandList"/> (0x44570008). Contract:
    /// Docs/WebClient/command-list-v1.md. The retail client never sends it.
    /// </summary>
    public static class DreamWeaveCommandListHandler
    {
        private static readonly ConditionalWeakTable<Session, WebSummaryRateGate> gates = new ConditionalWeakTable<Session, WebSummaryRateGate>();

        [GameMessage(GameMessageOpcode.DreamWeaveCommandListRequest, SessionState.WorldConnected)]
        public static void CommandListRequest(ClientMessage message, Session session)
        {
            if (session?.Player == null)
                return;

            var json = HandleRequest(message, gates.GetValue(session, _ => new WebSummaryRateGate()), DateTime.UtcNow.Ticks, session.AccessLevel, CommandManager.GetCommands);

            if (json != null)
                session.Network.EnqueueSend(new GameMessageDreamWeaveCommandList(json));
        }

        /// <summary>
        /// The handler body behind the session lookup: applies <see cref="TryAccept"/> and returns the response JSON,
        /// or null when the request is ignored.
        /// </summary>
        public static string HandleRequest(ClientMessage message, WebSummaryRateGate gate, long nowTicks, ACE.Entity.Enum.AccessLevel access, Func<System.Collections.Generic.IEnumerable<CommandHandlerInfo>> commands)
        {
            if (!TryAccept(ReadPayload(message), gate, nowTicks))
                return null;

            return CommandListBuilder.BuildJson(access, commands());
        }

        /// <summary>Everything after the opcode, read through the message's BinaryReader (see the AutoPlayZone handler).</summary>
        public static byte[] ReadPayload(ClientMessage message)
        {
            var data = message.Data;
            var remaining = (int)Math.Max(0, data.Length - data.Position);

            return message.Payload.ReadBytes(remaining);
        }

        /// <summary>
        /// A body under 4 bytes and version 0 are ignored without spending the rate gate; otherwise at most one
        /// request per 2 s per session passes.
        /// </summary>
        public static bool TryAccept(ReadOnlySpan<byte> payload, WebSummaryRateGate gate, long nowTicks)
        {
            if (!CommandListBuilder.TryParseRequest(payload, out _))
                return false;

            return gate != null && gate.TryPass(nowTicks);
        }
    }
}
