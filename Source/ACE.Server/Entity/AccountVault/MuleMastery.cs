using System;
using System.Collections.Generic;
using System.Linq;

namespace ACE.Server.Entity.AccountVault
{
    /// <summary>
    /// Fighting Mules: mastery, what a combat mule gains the day its form reaches level 300. Everything here is decided at SUMMON
    /// time from the level the summon plan read (owner ruling: no live mid-fight change, so a mule that levels past 299 while
    /// fighting gets its mastery on its next summon), and it applies in mule-vs-mule duels like anywhere else.
    ///
    /// ONE PLACE for the numbers: the threshold, the two monster-effect ramp specs (Frenzy and Mana Rush, in the PropertyString 9015
    /// grammar Creature.ApplyMonsterEffectOverlay takes), the size factor and the quest-stamp name. The functions are pure so the
    /// tests pin what the runtime receives, never the constants themselves. There are deliberately no PropertyManager settings.
    /// </summary>
    internal static class MuleMastery
    {
        /// <summary>The mule level (of one form) at which mastery starts. 299 has none of it, 300 has all of it.</summary>
        internal const int Level = 300;

        /// <summary>Frenzy: each landed hit adds 4% attack speed, up to 5 stacks, lapsing after 8 s without a hit (RampEffect, axis attackspeed).</summary>
        internal const string FrenzySpec = "ramp axis=attackspeed on=hit per=0.04 max=5 window=8";

        /// <summary>Mana Rush: each completed cast adds 4% cast speed, up to 5 stacks, lapsing after 8 s without a cast (RampEffect, axis castspeed).</summary>
        internal const string ManaRushSpec = "ramp axis=castspeed on=cast per=0.04 max=5 window=8";

        /// <summary>The composed overlay string, one record per effect: what ApplyMonsterEffectOverlay is given.</summary>
        internal const string OverlaySpec = FrenzySpec + "; " + ManaRushSpec;

        /// <summary>Mastery makes the body 25% bigger than the form's own summon scale.</summary>
        internal const double ScaleFactor = 1.25;

        /// <summary>Extra arrows a mastered missile mule fires per shot, each at the player Multishot ability's rank-1 extra-arrow damage.</summary>
        internal const int ExtraArrows = 1;

        /// <summary>Prefix of the per-form quest stamp: MuleMastery_&lt;form wcid in decimal&gt;.</summary>
        internal const string QuestPrefix = "MuleMastery_";

        /// <summary>What the stamp notification calls the default form (<see cref="ACE.Server.WorldObjects.FightingMule.DefaultFormWcid"/>), instead of its weenie name.</summary>
        internal const string DefaultFormDisplayName = "Mule";

        internal static bool IsMastered(int level) => level >= Level;

        /// <summary>The effect overlay a mule summoned at <paramref name="level"/> carries, or null below the threshold.</summary>
        internal static string OverlayFor(int level) => IsMastered(level) ? OverlaySpec : null;

        /// <summary>
        /// The DefaultScale the summoned body gets: <paramref name="current"/> (the form's own, null when the weenie authors none, which
        /// reads as 1) times <see cref="ScaleFactor"/> at mastery, else exactly what it was.
        /// </summary>
        internal static double? ScaleFor(double? current, int level)
        {
            if (!IsMastered(level))
                return current;

            return (current is > 0 ? current.Value : 1.0) * ScaleFactor;
        }

        /// <summary>The quest name stamped on the owner the first time <paramref name="formWcid"/> reaches mastery.</summary>
        internal static string QuestName(uint formWcid) => QuestPrefix + formWcid.ToString(System.Globalization.CultureInfo.InvariantCulture);

        /// <summary>
        /// Whether the mastery of <paramref name="formWcid"/> is already held, under its key's name or the name of any wcid that shares
        /// its progress (<see cref="MuleFormKey"/>): a MuleMastery_35132 stamped earlier counts, so one form is never stamped twice.
        /// </summary>
        internal static bool IsHeld(uint formWcid, Func<string, bool> has) => MuleFormKey.AliasesOf(formWcid).Any(wcid => has(QuestName(wcid)));

        /// <summary>
        /// Display only: the player-facing text for a mastery stamp name, "Mule Mastery: &lt;form name&gt;". The stored quest name never changes
        /// (the registry row, the account dedupe, the ledger and the backfill all key on <see cref="QuestName"/>). False, with
        /// <paramref name="display"/> null, when <paramref name="questName"/> is not a mastery name, its suffix is not a decimal wcid, or
        /// <paramref name="formNameOf"/> yields no name, so the caller falls back to the raw name.
        /// </summary>
        internal static bool TryDisplayName(string questName, Func<uint, string> formNameOf, out string display)
        {
            display = null;

            if (questName == null || formNameOf == null || !questName.StartsWith(QuestPrefix, StringComparison.Ordinal))
                return false;

            if (!uint.TryParse(questName.Substring(QuestPrefix.Length), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var wcid)
                || QuestName(wcid) != questName)
                return false;

            // the default look is the "Mule Vendor" weenie; players know it as plain "Mule"
            var name = wcid == ACE.Server.WorldObjects.FightingMule.DefaultFormWcid ? DefaultFormDisplayName : formNameOf(wcid);

            if (string.IsNullOrWhiteSpace(name))
                return false;

            display = "Mule Mastery: " + name;
            return true;
        }

        /// <summary>True exactly when a level change goes from below the threshold to at or above it (299 to 300, or a jump over it), never again after.</summary>
        internal static bool Crossed(int oldLevel, int newLevel) => oldLevel < Level && newLevel >= Level;

        /// <summary>
        /// The stamps a login backfill owes: one quest name per form at mastery that no character on the account holds yet
        /// (<paramref name="accountHas"/>), in wcid order, each at most once. Empty when nothing is owed, so the common login does no work.
        /// </summary>
        internal static List<string> BackfillNames(IEnumerable<KeyValuePair<uint, int>> formLevels, Func<string, bool> accountHas)
        {
            var owed = new List<string>();

            if (formLevels == null)
                return owed;

            var seen = new HashSet<uint>();
            var masters = new List<uint>();

            foreach (var form in formLevels)
            {
                if (IsMastered(form.Value) && seen.Add(MuleFormKey.Of(form.Key)))
                    masters.Add(MuleFormKey.Of(form.Key));
            }

            masters.Sort();

            foreach (var wcid in masters)
            {
                if (!IsHeld(wcid, accountHas))
                    owed.Add(QuestName(wcid));
            }

            return owed;
        }

        /// <summary>
        /// The extra-arrow damage multipliers a mule summoned at <paramref name="level"/> adds to its volley: <see cref="ExtraArrows"/>
        /// entries of <paramref name="perArrow"/> for a mastered missile fighter, nothing otherwise. <paramref name="perArrow"/> is the
        /// player Multishot ability's own rank-1 figure (read through MultishotAbility.AddExtraShots), so a retune of that ability's
        /// tunable moves the mule with it.
        /// </summary>
        internal static void AddExtraArrows(int level, bool fightsMissile, List<float> multipliers, Func<float> perArrow)
        {
            if (!IsMastered(level) || !fightsMissile || multipliers == null)
                return;

            var each = perArrow();

            for (var i = 0; i < ExtraArrows; i++)
                multipliers.Add(each);
        }

        /// <summary>The /mule status line for a mastered mule.</summary>
        internal const string StatusLine = "Mastery: your mule's Frenzy and Mana Rush are active, a missile mule fires an extra arrow, and it stands a quarter larger.";

        /// <summary>The /mule status line for a live mule whose form reached mastery after it was summoned.</summary>
        internal const string PendingStatusLine = "Mastery: your mule's form has reached it. Summon it again to get Frenzy, Mana Rush, an extra arrow and the larger size.";

        /// <summary>The line the owner reads when a form first reaches mastery.</summary>
        internal const string CrossingText = "Your mule has reached mastery. From its next summon it gains Frenzy, Mana Rush, an extra arrow if it shoots, and a quarter more size.";
    }
}
