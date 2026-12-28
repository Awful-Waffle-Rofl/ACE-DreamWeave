using System;
using System.Runtime.CompilerServices;

using ACE.Entity.Enum;
using ACE.Server.Entity.Actions;
using ACE.Server.Network;
using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.Pins;

namespace ACE.Server.Command.Handlers
{
    /// <summary>What a /navto line asks for.</summary>
    public readonly record struct NavToRequest(bool Stop, byte Indicator);

    /// <summary>The /navto command (Nav to, Docs/WebClient/nav-route-v1.md): the retail client's way to ask for a route, printed once. The rules are NavRequests.AskChat.</summary>
    public static class NavCommands
    {
        public const string Usage = "Usage: /navto <1-5 | quest | off>  (1-5: that pin slot; quest: your tracked quest's current step; off: nothing to stop, a route is printed once)";

        public const string TooFastText = "You are using /navto too quickly.";

        // The same per-session gate the web request handler uses (8 in a rolling 2 s): each accepted /navto plans a route.
        private static readonly ConditionalWeakTable<Session, PinRequestGate> gates = new ConditionalWeakTable<Session, PinRequestGate>();

        [CommandHandler("navto", AccessLevel.Player, CommandHandlerFlag.RequiresWorld, 0,
            "Plan a route to a pin or your tracked quest and show the steps in chat.",
            "/navto <1-5 | quest | off>")]
        public static void HandleNavTo(Session session, params string[] parameters)
        {
            var player = session?.Player;

            if (player == null)
                return;

            if (!TryAccept(parameters, gates.GetValue(session, _ => new PinRequestGate()), DateTime.UtcNow.Ticks, out var request, out var error))
            {
                session.Network.EnqueueSend(new GameMessageSystemChat(error, ChatMessageType.Broadcast));
                return;
            }

            // The plan flag and the player's state are only touched on the player's own action queue.
            player.EnqueueAction(new ActionEventDelegate(() => Apply(request, player.NavAskChat, player.NavNothingToStop)));
        }

        /// <summary>What a parsed /navto does: ask for a route to the indicator, or (off) say there is nothing to stop.</summary>
        public static void Apply(NavToRequest request, Action<byte> ask, Action nothingToStop)
        {
            if (request.Stop)
                nothingToStop();
            else
                ask(request.Indicator);
        }

        /// <summary>Parses the arguments, then spends one pass of the rate gate; a line that does not parse costs nothing. False carries the chat line to send.</summary>
        public static bool TryAccept(string[] parameters, PinRequestGate gate, long nowTicks, out NavToRequest request, out string error)
        {
            if (!TryParse(parameters, out request, out error))
                return false;

            if (gate != null && !gate.TryPass(nowTicks))
            {
                error = TooFastText;
                return false;
            }

            error = null;
            return true;
        }

        /// <summary>Parses the arguments: one word, "quest" (indicator 0), "off" or "stop", or a slot 1-5. Anything else is the usage text.</summary>
        public static bool TryParse(string[] parameters, out NavToRequest request, out string error)
        {
            request = default;
            error = Usage;

            if (parameters == null || parameters.Length != 1)
                return false;

            var word = (parameters[0] ?? "").Trim();

            if (word.Equals("quest", StringComparison.OrdinalIgnoreCase))
            {
                request = new NavToRequest(false, 0);
                return true;
            }

            if (word.Equals("off", StringComparison.OrdinalIgnoreCase) || word.Equals("stop", StringComparison.OrdinalIgnoreCase))
            {
                request = new NavToRequest(true, 0);
                return true;
            }

            if (word.Length == 1 && word[0] >= '1' && word[0] <= '5')
            {
                request = new NavToRequest(false, (byte)(word[0] - '0'));
                return true;
            }

            return false;
        }
    }
}
