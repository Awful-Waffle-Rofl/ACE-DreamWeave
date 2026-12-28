namespace ACE.Server.QuestTracker.Portals.Nav
{
    /// <summary>
    /// The server's rule for a portal's quest gate, in one place: <c>Portal.CheckUseRequirements</c> asks it before it lets a player through,
    /// and the nav planner asks it (through <c>Player.NavPassedGates</c>) before it prices a gated portal as open. Two copies of the rule
    /// could drift apart, and a route would then promise a portal the server refuses.
    /// </summary>
    public static class NavGateRule
    {
        /// <summary>
        /// True when the player passes the gate: they ignore portal restrictions, or they hold the quest stamp and it is not solvable again
        /// (still in its cooldown), which is how the server reads "has done it".
        /// </summary>
        public static bool Passes(bool ignoreRestrictions, bool hasQuest, bool canSolve) => ignoreRestrictions || (hasQuest && !canSolve);

        /// <summary>
        /// Which of the graph's gate names the player passes, for the planner. <see cref="NavGateFacts.None"/> when the feature is off
        /// (nav_dungeon_components_enabled), so a gated portal is priced as it was before passed gates existed; every gate for a player who
        /// ignores portal restrictions. The two quest lookups run only for a name that is asked about.
        /// </summary>
        public static NavGateFacts Facts(bool enabled, bool ignoreRestrictions, System.Collections.Generic.IReadOnlyCollection<string> gateNames,
            System.Func<string, bool> hasQuest, System.Func<string, bool> canSolve)
        {
            if (!enabled)
                return NavGateFacts.None;

            if (ignoreRestrictions)
                return new NavGateFacts(null, true);

            var passed = new System.Collections.Generic.HashSet<string>(System.StringComparer.Ordinal);

            foreach (var quest in gateNames ?? System.Array.Empty<string>())
            {
                if (hasQuest(quest) && Passes(false, true, canSolve(quest)))
                    passed.Add(quest);
            }

            return new NavGateFacts(passed, false);
        }
    }
}
