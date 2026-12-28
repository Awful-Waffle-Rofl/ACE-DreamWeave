using System;

namespace ACE.Server.Entity.AccountVault
{
    /// <summary>
    /// The monster spellbook probability encoding, and the one merge a fighting mule's hybrid needs. A monster's book value is a chance
    /// per attack decision: above 2.0 it is the fraction over 2.0 (2.05 is 5 percent), otherwise a plain percentage (1.5 is 1.5 percent);
    /// see Creature.TryRollSpell_Unconditional and MonsterSpellSelector.ToProbability. Pure, no server state.
    /// </summary>
    internal static class MuleSpellBook
    {
        /// <summary>The chance, 0 to 1, a book value stands for. The float subtraction is not exact (2.05f reads 0.0499999), so compare with a tolerance.</summary>
        internal static double ChanceOf(float raw) => Math.Clamp(raw > 2.0f ? raw - 2.0f : raw / 100.0f, 0.0f, 1.0f);

        /// <summary>The book value for a chance, the inverse of <see cref="ChanceOf"/> (up to float rounding).</summary>
        internal static float RawOf(double chance)
        {
            chance = Math.Clamp(chance, 0.0, 1.0);

            // up to 2 percent the plain-percentage form is exact; past it the 2.0-based form is the only one that reaches that high
            return chance <= 0.02 ? (float)(chance * 100.0) : (float)(2.0 + chance);
        }

        /// <summary>
        /// The book value of ONE entry that casts as often as two entries rolled one after the other: the first success wins, so the
        /// chance is 1 - (1 - a)(1 - b). Used when a retier collapses two tiers of one spell family into one id, where the shared
        /// dungeon rule would keep only the larger and cut the donor's cast chance (the median cut over the 404 prod books it touches is 8.6 percent).
        /// </summary>
        internal static float Union(float a, float b) => RawOf(1.0 - (1.0 - ChanceOf(a)) * (1.0 - ChanceOf(b)));
    }
}
