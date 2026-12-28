using System.Collections.Generic;

namespace ACE.Server.Entity.AccountVault
{
    /// <summary>
    /// Fighting Mules: the text of /mule status, kept pure so it is testable without a Player or a live mule.
    /// The strings are the spec's, verbatim.
    /// </summary>
    internal static class MuleStatusText
    {
        /// <summary>The chat limit is 255 characters; a line stays under it.</summary>
        internal const int ChatLineLimit = 255;

        /// <summary>
        /// The "levels by form" line: forms sorted by level (highest first) then name, as many "Name N" entries as fit in ONE line under
        /// <see cref="ChatLineLimit"/> characters, then ", and k more" for the k that did not fit.
        /// </summary>
        internal static string FormsLine(IReadOnlyList<KeyValuePair<string, int>> forms)
        {
            const string prefix = "Your mule levels by form: ";

            var sorted = new List<KeyValuePair<string, int>>(forms);
            sorted.Sort((a, b) =>
            {
                var byLevel = b.Value.CompareTo(a.Value);
                return byLevel != 0 ? byLevel : string.CompareOrdinal(a.Key, b.Key);
            });

            for (var take = sorted.Count; take >= 0; take--)
            {
                var parts = new List<string>();

                for (var i = 0; i < take; i++)
                    parts.Add($"{sorted[i].Key} {sorted[i].Value}");

                var more = sorted.Count - take;
                var text = prefix + string.Join(", ", parts);

                if (more > 0)
                    text += take > 0 ? $", and {more} more" : $"and {more} more";

                if (text.Length < ChatLineLimit)
                    return text;
            }

            return prefix + $"and {sorted.Count} more";
        }

        /// <summary>The line a form with no attack of its own gets (design rule 14): it fights, with a strike taken from its own motions.</summary>
        internal const string ImprovisedLine = "Your mule's form has no attacks of its own, so it fights with an improvised strike.";

        internal static IReadOnlyList<string> Lines(string form, int level, ulong toNext, bool atCeiling, int vaultBonus, int listingBonus,
            int accountMax, uint monsterKills, uint duelKills, bool canFight, int blockSeconds, bool atCharacterCap = false, bool atFloorCap = false, bool improvised = false, bool mastery = false, bool masteryPending = false)
        {
            var lines = new List<string>();

            // atCharacterCap: the mule is held at the level of the account's highest-level character (it earns no XP until that character levels up).
            lines.Add(atCeiling
                ? $"Your {form} mule is level {level}, its highest level."
                : atCharacterCap
                    ? $"Your {form} mule is level {level}, as high as your highest-level character allows. It earns no more XP until that character levels up."
                    : atFloorCap
                        ? $"Your {form} mule is level {level}. It earns no more XP until one of your characters passes level {level}."
                        : $"Your {form} mule is level {level} ({toNext} XP to level {level + 1}).");

            lines.Add($"Mule bonus for your account: +{vaultBonus} vault entries, +{listingBonus} market listings (highest mule level {accountMax}).");
            lines.Add($"Monster kills: {monsterKills}. Mule duel wins: {duelKills}.");

            if (!canFight)
                lines.Add("Your mule's form has no attacks, so it cannot fight or earn XP.");
            else if (improvised)
                lines.Add(ImprovisedLine);

            if (mastery)
                lines.Add(MuleMastery.StatusLine);
            else if (masteryPending)
                lines.Add(MuleMastery.PendingStatusLine);

            if (blockSeconds > 0)
                lines.Add($"Your mule can fight again in {blockSeconds} seconds.");

            return lines;
        }
    }

    /// <summary>Fighting Mules: the Beast Effigy appraisal level line. Computed at appraisal, never written to the item.</summary>
    internal static class MuleEffigyText
    {
        internal static string LevelLine(string formName, int level) => $"Your {formName} mule is level {level}.";

        /// <summary>
        /// Appends the level line on a new line of the LongDesc in <paramref name="propertiesString"/> (the appraisal's copy)
        /// when <paramref name="token"/> is an attuned effigy. The examiner's account decides the level.
        /// </summary>
        internal static void ApplyToAppraisal(Dictionary<ACE.Entity.Enum.Properties.PropertyString, string> propertiesString,
            ACE.Server.WorldObjects.WorldObject token, uint examinerAccountId, System.Func<uint, string> formNameOf)
        {
            if (propertiesString == null || !MuleFormToken.IsAttuned(token))
                return;

            var formWcid = MuleFormToken.GetFormWcid(token).Value;

            // An unreadable account says nothing rather than claiming level 1.
            if (!MuleLevelStore.TryGet(examinerAccountId, formWcid, out var snapshot))
                return;

            var level = snapshot.Level;

            var name = formNameOf?.Invoke(formWcid);
            if (string.IsNullOrWhiteSpace(name))
                name = "Lugian";

            var line = LevelLine(name, level);

            propertiesString.TryGetValue(ACE.Entity.Enum.Properties.PropertyString.LongDesc, out var longDesc);

            propertiesString[ACE.Entity.Enum.Properties.PropertyString.LongDesc] = string.IsNullOrEmpty(longDesc) ? line : longDesc + "\n" + line;
        }
    }
}
