using ACE.Entity.Enum.Properties;

namespace ACE.Server.Entity
{
    /// <summary>
    /// The range test of EmoteType.InqInt64Stat. QuestStatusEvaluator (the quest guide's dry run of an NPC) keeps its
    /// own copy of this rule, by its isolation rule; change both together or the guide disagrees with the NPC.
    /// </summary>
    public static class Int64StatInquiry
    {
        /// <summary>The most Luminance a retail character could hold.</summary>
        public const long RetailLuminanceCap = 1_500_000;

        /// <summary>
        /// True when <paramref name="value"/> is within the emote row's bounds; a null bound is open.
        ///
        /// A Luminance ceiling at or above the retail cap is open too. Retail wrote "can afford this" as
        /// "between the price and the cap", which no retail character could exceed. Here the check also counts
        /// the uncapped bank (Player.GetSpendableLuminance), so the ceiling would refuse exactly the players
        /// with the most Luminance. 180 of the 290 Luminance checks in the world data carry it: Summercrown,
        /// Fianhe, Chafulumisa and every Mastery object.
        /// </summary>
        public static bool InRange(PropertyInt64 stat, long value, long? min, long? max)
        {
            if (stat == PropertyInt64.AvailableLuminance && max >= RetailLuminanceCap)
                max = null;

            return value >= (min ?? long.MinValue) && value <= (max ?? long.MaxValue);
        }
    }
}
