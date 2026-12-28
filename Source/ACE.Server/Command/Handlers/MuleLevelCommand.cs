using System;

using ACE.Server.Entity.AccountVault;

namespace ACE.Server.Command.Handlers
{
    /// <summary>
    /// The logic of the Developer command <c>@mulelevel &lt;formWcid&gt; &lt;level&gt;</c>, which sets the caller's account's Fighting Mule
    /// level for one form so a live test can reach mastery without editing the database or restarting. Kept off <c>Player</c> (its static
    /// initializer needs server state a unit test does not have): the live effects arrive as delegates, the progress goes through
    /// <see cref="MuleLevelStore"/>, which a test seams.
    /// </summary>
    internal static class MuleLevelCommand
    {
        internal const string Usage = "Usage: @mulelevel <formWcid> <level>";

        /// <summary>Parses the two arguments. A usage or range error comes back as <paramref name="error"/>.</summary>
        internal static bool TryParse(string[] parameters, int ceiling, out uint formWcid, out int level, out string error)
        {
            formWcid = 0;
            level = 0;
            error = Usage;

            if (parameters == null || parameters.Length != 2)
                return false;

            if (!uint.TryParse(parameters[0], out formWcid) || formWcid == 0 || !int.TryParse(parameters[1], out level))
                return false;

            if (level < 1 || level > ceiling)
            {
                error = $"{Usage} (level must be 1 to {ceiling})";
                return false;
            }

            error = null;
            return true;
        }

        /// <summary>The XP that takes a form from <paramref name="currentTotal"/> to exactly <paramref name="target"/>'s curve XP (never negative).</summary>
        internal static long AwardFor(ulong currentTotal, int target, Func<int, ulong> totalFor)
        {
            var want = totalFor(target);

            return want > currentTotal ? (long)(want - currentTotal) : 0L;
        }

        /// <summary>The one-line reply.</summary>
        internal static string Reply(uint formWcid, int oldLevel, int newLevel, int target, int cap, bool lowered)
        {
            var text = $"@mulelevel: form {formWcid} level {oldLevel} -> {newLevel}.";

            if (!lowered && newLevel < target && target > cap)
                text += $" Capped at {cap}: your highest character is level {cap} (floor {MuleLevelStore.MinLevel}).";
            else if (!lowered && newLevel < target)
                text += " No change: progress unreadable or XP already at/above the target.";
            else if (lowered)
                text += newLevel != target
                    ? $" Held to {newLevel} (floor {MuleLevelStore.MinLevel}, cap {cap})."
                    : " The mastery stamp is not erased (@qst erase " + MuleMastery.QuestName(MuleFormKey.Of(formWcid)) + " does that).";

            return text;
        }

        /// <summary>
        /// Runs the command for an account. <paramref name="earn"/> awards XP through the player's live path (stamp, chat, live mule);
        /// <paramref name="restamp"/> puts a lowered level on a live summoned mule of that form; <paramref name="refreshCaps"/> re-reads the
        /// account's vault and market capacity after a lowering that changed the level (no store lock is held). Returns the reply line.
        /// </summary>
        internal static string Run(string[] parameters, uint accountId, uint characterGuid, string characterName,
            Action<uint, long> earn, Action<uint, int> restamp, Action<uint> refreshCaps)
        {
            if (!TryParse(parameters, MuleLevelStore.Ceiling(), out var formWcid, out var target, out var error))
                return error;

            if (!MuleLevelStore.TryGet(accountId, formWcid, out var snapshot, out var cap))
                return "@mulelevel: this account's mule progress could not be read.";

            var oldLevel = snapshot.Level;

            if (target > oldLevel)
            {
                earn(formWcid, AwardFor(snapshot.TotalXp, target, MuleLevelStore.TotalFor));

                var after = MuleLevelStore.Get(accountId, formWcid);

                return Reply(formWcid, oldLevel, after.Level, target, cap, false);
            }

            if (!MuleLevelStore.SetLevel(accountId, formWcid, target, characterGuid, characterName, out var change))
                return "@mulelevel: this account's mule progress could not be read.";

            restamp(formWcid, change.NewLevel);

            if (change.NewLevel != change.OldLevel)
                refreshCaps(accountId);

            return Reply(formWcid, oldLevel, change.NewLevel, target, cap, true);
        }
    }
}
