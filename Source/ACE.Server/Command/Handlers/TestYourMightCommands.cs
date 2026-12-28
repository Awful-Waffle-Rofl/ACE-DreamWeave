using System;
using System.Collections.Generic;

using ACE.Entity.Enum;
using ACE.Server.Managers;
using ACE.Server.Network;
using ACE.Server.TestYourMight;

namespace ACE.Server.Command.Handlers
{
    /// <summary>The parsed form of a /testyourmight line. Kind is null for "random"; it is meaningless when Stop is true.</summary>
    public sealed record TymAdminRequest(bool Stop, TymChallengeKind? Kind, bool Rewards);

    /// <summary>
    /// Admin command for Test Your Might: <c>/testyourmight start &lt;power|jump|defense|random&gt; [--rewards]</c> runs a contest at the
    /// admin's own position (everyone in range is a contestant, one contestant is enough, no crates unless --rewards), and
    /// <c>/testyourmight stop</c> cancels the running one. The parser and hand-off builder are pure; the handler only calls the manager.
    /// Admin start deliberately ignores test_your_might_enabled: that setting gates event hand-offs only, so an admin can still run a contest.
    /// </summary>
    public static class TestYourMightCommands
    {
        public const string Usage = "/testyourmight start <power|jump|defense|random> [--rewards] | /testyourmight stop";

        /// <summary>The hand-off run id of an admin contest (event hand-offs carry their world event's run id).</summary>
        internal const uint AdminRunId = 0;

        [CommandHandler("testyourmight", AccessLevel.Admin, CommandHandlerFlag.RequiresWorld, 0,
            "Start or stop a Test Your Might contest at your position", Usage)]
        public static void HandleTestYourMight(Session session, params string[] parameters)
        {
            if (!TryParse(parameters, out var req, out var error))
            {
                Reply(session, error);
                return;
            }

            var name = session?.Player?.Name ?? "console";

            if (req.Stop)
            {
                var stopped = TestYourMightManager.Stop("admin " + name);
                Reply(session, stopped ? "Test Your Might: cancelling the running contest." : "Test Your Might: no contest is running.");

                if (stopped)
                    PlayerManager.BroadcastToAuditChannel(session?.Player, "[TYM] stop");

                return;
            }

            var loc = session?.Player?.Location;

            if (loc == null)
            {
                Reply(session, "Test Your Might: start needs your position; run it in game.");
                return;
            }

            var handoff = BuildHandoff(loc, (float)TymTuning.Current.AdminRadius, req.Rewards);

            if (!TestYourMightManager.TryStartAdmin(handoff, req.Kind, out var startError))
            {
                Reply(session, "Test Your Might: not started - " + startError + ".");
                return;
            }

            var kindText = req.Kind?.ToString().ToLowerInvariant() ?? "random";
            Reply(session, $"Test Your Might: starting a {kindText} contest here{(req.Rewards ? " with rewards" : "")}.");
            PlayerManager.BroadcastToAuditChannel(session?.Player, $"[TYM] start {kindText} rewards={req.Rewards}");
        }

        /// <summary>The hand-off for an admin contest: a private copy of the position, everyone in range (no qualifier list), crates only when asked.</summary>
        internal static TymHandoff BuildHandoff(ACE.Entity.Position loc, float radius, bool rewards) =>
            new TymHandoff(AdminRunId, new ACE.Entity.Position(loc), radius, null, rewards);

        /// <summary>Pure parser. On failure <paramref name="error"/> carries the text to show (always including the usage line).</summary>
        internal static bool TryParse(string[] args, out TymAdminRequest req, out string error)
        {
            req = null;
            error = Usage;

            if (args == null || args.Length == 0)
                return false;

            switch (args[0].ToLowerInvariant())
            {
                case "stop":
                    if (args.Length != 1)
                        return false;

                    req = new TymAdminRequest(true, null, false);
                    error = null;
                    return true;

                case "start":
                    if (args.Length < 2)
                        return false;

                    TymChallengeKind? kind;
                    var word = args[1].ToLowerInvariant();

                    if (word == "random")
                        kind = null;
                    else if (Enum.TryParse<TymChallengeKind>(word, true, out var k) && Enum.IsDefined(typeof(TymChallengeKind), k) && !int.TryParse(word, out _))
                        kind = k;
                    else
                    {
                        error = $"Unknown kind '{args[1]}'. {Usage}";
                        return false;
                    }

                    var rewards = false;

                    for (var i = 2; i < args.Length; i++)
                    {
                        if (args[i].Equals("--rewards", StringComparison.OrdinalIgnoreCase))
                            rewards = true;
                        else
                        {
                            error = $"Unknown option '{args[i]}'. {Usage}";
                            return false;
                        }
                    }

                    req = new TymAdminRequest(false, kind, rewards);
                    error = null;
                    return true;

                default:
                    return false;
            }
        }

        private static void Reply(Session session, string message) =>
            CommandHandlerHelper.WriteOutputInfo(session, message, ChatMessageType.Broadcast);
    }
}
