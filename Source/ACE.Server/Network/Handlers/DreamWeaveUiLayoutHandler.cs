using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

using ACE.Server.Entity.Actions;
using ACE.Server.Network.Enum;
using ACE.Server.Network.GameMessages;
using ACE.Server.WebUiLayout;

namespace ACE.Server.Network.Handlers
{
    /// <summary>
    /// Per-session limit on UiLayoutSave: at most <see cref="Limit"/> pass in any rolling <see cref="Window"/>. A save over
    /// the limit is dropped by the handler without an answer.
    /// </summary>
    public sealed class UiLayoutSaveGate
    {
        public const int Limit = 4;

        public static readonly TimeSpan Window = TimeSpan.FromSeconds(2);

        private readonly object sync = new object();
        private readonly Queue<long> passed = new Queue<long>();

        public bool TryPass(long nowTicks)
        {
            lock (sync)
            {
                while (passed.Count > 0 && nowTicks - passed.Peek() >= Window.Ticks)
                    passed.Dequeue();

                if (passed.Count >= Limit)
                    return false;

                passed.Enqueue(nowTicks);
                return true;
            }
        }
    }

    /// <summary>
    /// C2S UiLayoutRequest (0x4457000F) and UiLayoutSave (0x44570011), sent by the DreamWeave web client. Contract:
    /// Docs/WebClient/ui-layout-v1.md. The retail client never sends either. Both handlers run on the world thread's
    /// inbound message queue: they parse, validate and gate, then hand every property touch to the player's own action queue.
    /// </summary>
    public static class DreamWeaveUiLayoutHandler
    {
        private static readonly ConditionalWeakTable<Session, WebSummaryRateGate> requestGates = new ConditionalWeakTable<Session, WebSummaryRateGate>();
        private static readonly ConditionalWeakTable<Session, UiLayoutSaveGate> saveGates = new ConditionalWeakTable<Session, UiLayoutSaveGate>();

        [GameMessage(GameMessageOpcode.UiLayoutRequest, SessionState.WorldConnected)]
        public static void UiLayoutRequest(ClientMessage message, Session session)
        {
            var player = session?.Player;

            if (player == null)
                return;

            if (!TryAcceptRequest(DreamWeavePinsHandler.ReadPayload(message), requestGates.GetValue(session, _ => new WebSummaryRateGate()), DateTime.UtcNow.Ticks))
                return;

            player.EnqueueAction(new ActionEventDelegate(() => player.SendWebUiLayout()));
        }

        [GameMessage(GameMessageOpcode.UiLayoutSave, SessionState.WorldConnected)]
        public static void UiLayoutSave(ClientMessage message, Session session)
        {
            var player = session?.Player;

            if (player == null)
                return;

            if (!saveGates.GetValue(session, _ => new UiLayoutSaveGate()).TryPass(DateTime.UtcNow.Ticks))
                return;

            // The save delegate only enqueues a Player action, so it must not throw (TryApplySave calls it unguarded).
            WebUiLayoutRecord.TryApplySave(DreamWeavePinsHandler.ReadPayload(message), json => player.EnqueueAction(new ActionEventDelegate(() => player.SaveWebUiLayout(json))));
        }

        /// <summary>
        /// Whether a Request body is acted on. A payload under 4 bytes and version 0 are ignored without spending the rate
        /// gate; otherwise at most one Request per 2 s per session passes.
        /// </summary>
        public static bool TryAcceptRequest(ReadOnlySpan<byte> payload, WebSummaryRateGate gate, long nowTicks)
        {
            if (!UiLayoutWire.TryParseRequest(payload, out _))
                return false;

            return gate != null && gate.TryPass(nowTicks);
        }
    }
}
