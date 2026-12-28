using ACE.Entity.Enum;
using ACE.Server.Entity.Actions;
using ACE.Server.Network;
using ACE.Server.WorldObjects;

namespace ACE.Server.Command.Handlers
{
    /// <summary>The /quest command (DreamWeave quest tracker). The rules are QuestTrackerCommandService; the player state is Player.RunQuestCommand.</summary>
    public static class QuestTrackerCommands
    {
        [CommandHandler("quest", AccessLevel.Player, CommandHandlerFlag.RequiresWorld, 0,
            "Track a quest and see its next steps; done finishes a quest the guide cannot detect; mark ticks an optional or bypassable step by hand.",
            "/quest track <id or title> | untrack | next | random | done | mark <n> | unmark <n> | log [page]")]
        public static void HandleQuest(Session session, params string[] parameters)
        {
            var player = session?.Player;

            if (player == null)
                return;

            var sub = parameters.Length > 0 ? parameters[0] : "";
            var arg = parameters.Length > 1 ? string.Join(" ", parameters, 1, parameters.Length - 1) : "";

            // The primary quest and the feed are only touched on the player's own action queue.
            player.EnqueueAction(new ActionEventDelegate(() => player.RunQuestCommand(sub, arg)));
        }
    }
}
