using System.Collections.Generic;
using System.Linq;

namespace ACE.Server.WebChargen
{
    /// <summary>
    /// The skill-credit calculator for presets: the pure part of what PlayerFactory.Create does with a
    /// CharacterCreate's 55-entry skill array. PlayerFactory charges, per skill, the trained cost for
    /// Trained and trained cost + upgrade cost for Specialized, where both costs are the heritage's override
    /// (SkillCG NormalCost / PrimaryCost) if the heritage group has one for that skill, else the SkillTable's
    /// (TrainedCost / UpgradeCostFromTrainedToSpecialized); it refuses when the running total passes the
    /// heritage's SkillCredits. The costs here are already resolved into <see cref="ChargenHeritage.SkillCosts"/>
    /// by ChargenRulesBuilder, so this class never sees the dat and a hand-built rules object drives it.
    /// </summary>
    internal static class ChargenSkillCredits
    {
        /// <summary>
        /// Total credits for training <paramref name="trained"/> and specializing <paramref name="specialized"/>
        /// (a specialized skill is charged its trained cost too, and must not also be listed as trained).
        /// False with <paramref name="error"/> for a skill the creator does not offer, a specialization the
        /// skill cannot take, or a skill with no resolved cost. A total above the heritage's credits is NOT an
        /// error here: the caller compares <paramref name="total"/> with <see cref="ChargenHeritage.SkillCredits"/>.
        /// </summary>
        public static bool TryTotal(ChargenRules rules, ChargenHeritage heritage, IEnumerable<int> trained, IEnumerable<int> specialized, out int total, out string error)
        {
            total = 0;
            error = null;

            var costs = heritage.SkillCosts.ToDictionary(c => c.Skill);

            foreach (var skill in trained)
            {
                if (!TryCost(rules, costs, skill, specializing: false, out var cost, out error))
                    return false;

                total += cost;
            }

            foreach (var skill in specialized)
            {
                if (!TryCost(rules, costs, skill, specializing: true, out var cost, out error))
                    return false;

                total += cost;
            }

            return true;
        }

        private static bool TryCost(ChargenRules rules, Dictionary<int, ChargenSkillCost> costs, int skill, bool specializing, out int cost, out string error)
        {
            cost = 0;
            error = null;

            if (skill < 0 || skill >= rules.Skills.Count)
            {
                error = $"skill {skill} is outside the skill index space 0-{rules.Skills.Count - 1}";
                return false;
            }

            var entry = rules.Skills[skill];

            if (!entry.Trainable)
            {
                error = $"skill {skill} ({entry.Name}) cannot be trained at character creation";
                return false;
            }

            if (specializing && !entry.Specializable)
            {
                error = $"skill {skill} ({entry.Name}) cannot be specialized at character creation";
                return false;
            }

            if (!costs.TryGetValue(skill, out var skillCost))
            {
                error = $"skill {skill} ({entry.Name}) has no credit cost for this heritage";
                return false;
            }

            cost = specializing ? skillCost.Trained + skillCost.Specialize : skillCost.Trained;
            return true;
        }
    }
}
