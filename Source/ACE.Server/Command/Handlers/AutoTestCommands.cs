using ACE.Entity.Enum;
using ACE.Server.AutoTest;
using ACE.Server.Entity.Actions;
using ACE.Server.Network;
using ACE.Server.Network.GameMessages.Messages;

namespace ACE.Server.Command.Handlers
{
    /// <summary>
    /// The /test command family: a Developer-only, self-targeted, machine-readable interface for the automated web-client playtest bot.
    /// Local and sim shards only (the gate is <see cref="AutoTestGate"/>). Parsing is <see cref="AutoTestArgs"/>, replies are
    /// <see cref="AutoTestReply"/>, and the work is <c>Player.RunAutoTest</c> on the player's own action queue.
    /// </summary>
    public static class AutoTestCommands
    {
        [CommandHandler("test", AccessLevel.Developer, CommandHandlerFlag.RequiresWorld, 0,
            "Automated playtest interface: setup, assertions and teardown on your own character. Test shards only; replies on their own chat channel.",
            "[#seq] ping | reset quests <guideId[,..]|all> | reset inv [keep <wcid,..>] (destroys attuned, bonded and quest pack items too) | stamp set <name> [n=1] | stamp erase <name> | " +
            "assert stamp <name> [=n|>=n] | assert step <guideId> <stepId|idx> done|notdone | assert guide <guideId> complete | " +
            "assert item <wcid> [=n|>=n] | assert tracked <guideId|none> | goto npc <wcid> [i] | goto step <guideId> <stepId|idx> | " +
            "goto set <guideId> <setKey> [i=0] | goto loc <cellHex> <x> <y> <z> [realm=0] | goto item <wcid> [i] | " +
            "navto npc|step|set|loc|item <same arguments as goto; navto npc also takes wcid,wcid,.. (up to 8, no index): the cheapest route among their copies nearest by grid (each wcid ranked on its own, 8 per batch, up to 5 batches); the reply names the winner as wcid=> | locate item <wcid> [i] | regen item <wcid> [i] | track <guideId|none> | " +
            "reload lb <hex4>[,<hex4>..] (up to 16 realm-0 landblocks, 4 hex digits each: every LOADED one has its non-player objects destroyed and is re-initialised, players stay; unloaded ones are skipped and never loaded; one still in its own load is refused as busy; the reply OK reloaded=n notloaded=m comes only after each reloaded landblock has finished repopulating (its objects are added, generators then spawn on their own timers), up to 30 s, else ERR with busy= / timeout= / failed=)" +
            "give <wcid> [n] | spawn <wcid> [n] | kill <wcid> [n=1] | snapshot inv | snapshot stamps [guideId|prefix]")]
        public static void HandleTest(Session session, params string[] parameters)
        {
            var player = session?.Player;

            if (player == null)
                return;

            // Gate first, then parse, then the player's own action queue (quest registry, pack and position are only touched there);
            // the work replies from inside it. AutoTestRouter holds that order so a test can pin it.
            AutoTestRouter.Route(parameters, () => AutoTestGate.IsOpen(session), line => Reply(session, line),
                cmd => player.EnqueueAction(new ActionEventDelegate(() => player.RunAutoTest(cmd))));
        }

        private static void Reply(Session session, string line)
            => session.Network.EnqueueSend(new GameMessageSystemChat(line, ChatMessageType.x1C));
    }
}
