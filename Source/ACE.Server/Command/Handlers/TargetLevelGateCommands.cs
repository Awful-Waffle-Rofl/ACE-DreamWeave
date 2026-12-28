using ACE.Entity.Enum;
using ACE.Server.Network;
using ACE.Server.WorldObjects;

namespace ACE.Server.Command.Handlers
{
    /// <summary>
    /// In-game verification for the Drift Tier level gate (TargetLevelGate, Creature.MinPlayerTargetLevel). Stamps the gate on
    /// the last appraised creature, the same in-memory stamp a tier spawner applies, so the gate can be tested on any monster
    /// without a tier. Never persisted: the stamp is gone when the creature is destroyed or its landblock unloads.
    /// </summary>
    public static class TargetLevelGateCommands
    {
        public const string Usage =
            "@mintargetlevel - show the selected creature's level gate.\n" +
            "@mintargetlevel <level> - the selected creature never targets or damages a player below <level>, nor a combat pet whose owner is below it. 0 clears.\n" +
            "Select/appraise a creature first. In-memory only, never saved.";

        [CommandHandler("mintargetlevel", AccessLevel.Developer, CommandHandlerFlag.RequiresWorld, 0,
            "Sets or shows the Drift Tier min player target level on the last appraised creature.",
            Usage)]
        public static void HandleMinTargetLevel(Session session, params string[] parameters)
        {
            var target = CommandHandlerHelper.GetLastAppraisedObject(session);

            if (target == null)
                return;

            if (!(target is Creature creature) || target is Player)
            {
                CommandHandlerHelper.WriteOutputInfo(session, $"{target.Name} is not a monster. {Usage}");
                return;
            }

            if (parameters.Length == 0)
            {
                CommandHandlerHelper.WriteOutputInfo(session, Describe(creature));
                return;
            }

            if (!TryParseLevel(parameters[0], out var level))
            {
                CommandHandlerHelper.WriteOutputInfo(session, $"Invalid level '{parameters[0]}'. {Usage}");
                return;
            }

            creature.MinPlayerTargetLevel = level;

            CommandHandlerHelper.WriteOutputInfo(session, Describe(creature));
        }

        /// <summary>A whole number from 0 up. Pure, for tests.</summary>
        internal static bool TryParseLevel(string text, out int level)
        {
            return int.TryParse(text, out level) && level >= 0;
        }

        internal static string Describe(Creature creature)
        {
            var level = creature.MinPlayerTargetLevel;

            return level > 0
                ? $"{creature.Name} (0x{creature.Guid}) never targets or damages players below level {level}, nor their combat pets."
                : $"{creature.Name} (0x{creature.Guid}) has no level gate.";
        }
    }
}
