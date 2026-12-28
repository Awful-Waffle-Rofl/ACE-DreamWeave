using System;
using System.Runtime.CompilerServices;

using ACE.Server.Entity.Actions;
using ACE.Server.Network.Enum;
using ACE.Server.Network.GameMessages;
using ACE.Server.Pins;
using ACE.Server.QuestTracker.Portals.Nav;

namespace ACE.Server.Network.Handlers
{
    /// <summary>What the handler does with a NavRequest (<see cref="DreamWeaveNavHandler.Choose"/>).</summary>
    public enum NavHandling : byte { Drop, TooSoon, Subscribe, Start, Stop, StartGuide }

    /// <summary>
    /// C2S NavRequest (0x44570014), sent by the DreamWeave web client: op 0 Subscribe (at login-complete), 1 Start (indicator 0-5),
    /// 2 Stop (older clients only), 3 StartGuide (a kill task by guide id, indicator 6). Contract: Docs/WebClient/nav-route-v1.md. The retail client
    /// never sends it; retail players use /navto instead.
    /// The handler runs on a network thread: it parses and gates, then hands everything that touches the player to the player's own
    /// action queue.
    /// </summary>
    public static class DreamWeaveNavHandler
    {
        private static readonly ConditionalWeakTable<Session, WebSummaryRateGate> subscribeGates = new ConditionalWeakTable<Session, WebSummaryRateGate>();
        private static readonly ConditionalWeakTable<Session, PinRequestGate> requestGates = new ConditionalWeakTable<Session, PinRequestGate>();

        [GameMessage(GameMessageOpcode.NavRequest, SessionState.WorldConnected)]
        public static void NavRequest(ClientMessage message, Session session)
        {
            var player = session?.Player;

            if (player == null)
                return;

            var accepted = TryAccept(ReadPayload(message), subscribeGates.GetValue(session, _ => new WebSummaryRateGate()),
                requestGates.GetValue(session, _ => new PinRequestGate()), DateTime.UtcNow.Ticks, out var request, out var tooSoon);

            var indicator = request.Indicator;
            var requestId = request.RequestId;

            switch (Choose(request.Op, accepted, tooSoon))
            {
                case NavHandling.TooSoon:
                    player.EnqueueAction(new ActionEventDelegate(() => player.NavRefuseTooSoon(indicator, requestId)));
                    break;

                case NavHandling.Subscribe:
                    player.EnqueueAction(new ActionEventDelegate(() => player.NavFeedOn(requestId)));
                    break;

                case NavHandling.Start:
                    player.EnqueueAction(new ActionEventDelegate(() => player.NavAskWeb(indicator, requestId)));
                    break;

                case NavHandling.Stop:
                    player.EnqueueAction(new ActionEventDelegate(() => player.NavStopRequest(indicator, requestId)));
                    break;

                case NavHandling.StartGuide:
                    var guideId = request.GuideId;
                    player.EnqueueAction(new ActionEventDelegate(() => player.NavAskGuide(guideId, requestId)));
                    break;
            }
        }

        /// <summary>
        /// What to do with a request <see cref="TryAccept"/> has judged. A Start or StartGuide over the rate limit is still answered (TooSoon); a Stop
        /// over it is answered like any Stop, because an older client ignores a TooSoon for a route on another indicator. Anything else not accepted is dropped.
        /// </summary>
        public static NavHandling Choose(NavOp op, bool accepted, bool tooSoon)
        {
            if (tooSoon)
                return op == NavOp.Stop ? NavHandling.Stop : NavHandling.TooSoon;

            if (!accepted)
                return NavHandling.Drop;

            return op switch
            {
                NavOp.Subscribe => NavHandling.Subscribe,
                NavOp.Start => NavHandling.Start,
                NavOp.Stop => NavHandling.Stop,
                NavOp.StartGuide => NavHandling.StartGuide,
                _ => NavHandling.Drop,
            };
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
        /// Whether a request is acted on. A payload that does not parse (<see cref="NavRouteWire.TryParseRequest"/>) is ignored without
        /// spending a gate. A Subscribe then needs the subscribe gate (one per 2 s per session) and over it is dropped; a Start, Stop or StartGuide
        /// needs the request gate (<see cref="PinRequestGate.Limit"/> per rolling 2 s) and over it sets <paramref name="tooSoon"/>: the request is owed an answer.
        /// </summary>
        public static bool TryAccept(ReadOnlySpan<byte> payload, WebSummaryRateGate subscribeGate, PinRequestGate requestGate, long nowTicks,
            out NavRequest request, out bool tooSoon)
        {
            tooSoon = false;

            if (!NavRouteWire.TryParseRequest(payload, out request))
                return false;

            if (request.Op == NavOp.Subscribe)
                return subscribeGate != null && subscribeGate.TryPass(nowTicks);

            if (requestGate != null && requestGate.TryPass(nowTicks))
                return true;

            tooSoon = requestGate != null;
            return false;
        }
    }
}
