using ACE.Entity.Enum;
using ACE.Server.Entity.Actions;
using ACE.Server.Network;
using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.Pins;
using ACE.Server.WorldObjects;

namespace ACE.Server.Command.Handlers
{
    /// <summary>The /pin command (World Pins, Docs/WebClient/pins-v1.md). Parsing is PinCommandParser; the rules are Player.RequestPin.</summary>
    public static class PinCommands
    {
        [CommandHandler("pin", AccessLevel.Player, CommandHandlerFlag.RequiresWorld, 0,
            "Mark up to 5 places to travel to.",
            PinCommandParser.HelpText)]
        public static void HandlePin(Session session, params string[] parameters)
        {
            var player = session?.Player;

            if (player == null)
                return;

            if (!PinCommandParser.TryParse(parameters, out var cmd, out var error))
            {
                session.Network.EnqueueSend(new GameMessageSystemChat(error, ChatMessageType.Broadcast));
                return;
            }

            // The PinBook is only touched on the player's own action queue, so both paths hand off.
            if (cmd.IsList)
            {
                player.EnqueueAction(new ActionEventDelegate(() => player.ListPins()));
                return;
            }

            var body = cmd.Request;

            if (body.Op == PinOp.SetTarget)
                body = body with { TargetGuid = player.CurrentAppraisalTarget ?? player.RequestedAppraisalTarget ?? 0 };

            // RequestPin stays quiet on success (the web client draws the pin); the command confirms in chat for the retail client.
            player.EnqueueAction(new ActionEventDelegate(() =>
            {
                var result = player.RequestPin(body);

                if (!result.Ok)
                    return;

                var stored = body.Op == PinOp.Clear || body.Op == PinOp.ClearAllPlayer ? null : player.GetPin(result.Slot);
                var line = PinText.Confirm(body.Op, result, stored, player.Location);

                if (line != null)
                    player.SendMessage(line, ChatMessageType.Broadcast);
            }));
        }
    }
}
