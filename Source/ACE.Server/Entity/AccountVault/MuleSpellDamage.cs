using System;
using System.Collections.Generic;

using ACE.Entity.Enum;
using ACE.Server.Factories.Tables;
using ACE.Server.Managers;

namespace ACE.Server.Entity.AccountVault
{
    /// <summary>
    /// The level multiplier on a Fighting Mule's own spell damage (owner ruling 2026-12-20, "the damage and vuln spell should scale with the
    /// creature level"). Without it a mule's bolt is flat within a spell tier (25 to 100 levels) and flat for good past level 226, where the
    /// curve's SpellTier tops out at 8, while its physical damage (DamageVal) keeps growing to level 1445.
    ///
    /// What Threads does, and why it is not reused. A Threads creature is lifted by its DamageRating: ArchetypeUplift.SpellDamageRating
    /// picks the smallest rating that takes the spell output (mean x (1 + DR / 100)) to the run's standard, and DamageRatingOffset then
    /// divides the creature's PHYSICAL damage by what that top-up added, because a rating scales every attack. A mule has its ratings
    /// stripped on purpose (FightingMule_MeleeWeapon StrippedInts) and carries a hybrid's physical and spell halves on separate tables, so
    /// a DamageRating would move both halves; and Threads has no debuff-magnitude scaling at all (nothing in ThreadDungeons scales a
    /// Vulnerability's stat value). So the mule has its own multiplier, read at the hit (SpellProjectile) and by the tourney kit.
    ///
    /// The target. The total expected damage of a cast is <c>tier base x Focus mod x multiplier</c>, where the Focus mod is the one every
    /// caster pet earns (CombatPet.FocusSpellDamageModFor, 1 + Focus x magic_damage_per_focus_point) and the multiplier is whatever puts that
    /// total on <c>Z(L)</c>, a curve that follows the Caster row's DamageVal:
    ///  - inside a tier t (levels s_t .. s_t+1 - 1, s_t the first level the curve gives tier t) Z runs from <c>S_t</c> to <c>S_t+1</c> in
    ///    proportion to how far DamageVal has climbed between the two (DamageVal(L) - DamageVal(s_t)) / (DamageVal(s_t+1) - DamageVal(s_t)),
    ///    where <c>S_t</c> is the tier's own bolt at the Focus mod of its first level;
    ///  - from the first level of tier 8 on, Z grows exactly as DamageVal does: <c>S_8 x DamageVal(L) / DamageVal(s_8)</c>.
    /// The curve climbs the stretches its measured data holds flat (<see cref="MuleCurveClimb"/>, owner ruling 2026-12-23), and Z takes the
    /// climb so that it only ever rises above what the unclimbed curve gave:
    ///  - S_t and S_t+1 take the UNCLIMBED Focus of their tier's first level;
    ///  - inside a tier the share of the way from S_t to S_t+1 is the larger of two: DamageVal's share measured wholly on the unclimbed rows,
    ///    and the same share measured wholly on the climbed rows (which reaches 1 only as the tier ends, so the climbed share never holds a total still; stretches the unclimbed curve already held can remain);
    ///  - past tier 8's first level DamageVal(s_8) is the unclimbed value and DamageVal(L) the climbed one.
    /// The casts floor's held stretches climb by the same rule as the curve's. Above the latest retail level nothing is climbed, so every
    /// total there is what the unclimbed curve gave. One exception to "only ever rises": the casts floor follows the Caster row's health,
    /// which the balance shape (<see cref="MuleBalance.CasterHealthShape"/>) holds UNDER the curve across the levels where the curve jumped,
    /// so a total the floor sets is lower there than the unshaped curve gave.
    /// Anchoring each tier to its own start and growing by DamageVal alone (the multiplier resetting to 1 at every tier) was measured on the
    /// real curve and rejected: DamageVal climbs 3.2x across tier 7 (71 to 224) while tier 8's bolt is 1.14x tier 7's, so the damage would
    /// fall 2.8x when level 226 arrived. This curve gives at each tier's first level at least the tier's own bolt, plus what the climb added
    /// there (the climbed Focus on the bolt, and past tier 8's first level the climbed DamageVal), never falls, and is the same for a Caster
    /// and for either hybrid, whose spells read the Caster row.
    ///
    /// Nothing here is fitted to a per-Focus-point value. The multiplier is derived at the hit from the live
    /// <c>magic_damage_per_focus_point</c> (the Focus mod enters Z and the division by it), so changing the key moves the total by the
    /// Focus mod alone, never off the curve. The multiplier is never below 1 (a mule never casts below its tier's bolt).
    ///
    /// The Focus mod that divides the target (the bolt's own) is the curve's Focus (the stamp), while the live hit reads the mule's buffed Focus.Current; a buffed mule's total is
    /// therefore Z x (buffed Focus mod / curve Focus mod), exactly as a player's buffed Focus adds on top of a tier's bolt. The tourney reads the same Focus.Current.
    ///
    /// The balance layer (owner ruling 2026-12-20, <see cref="MuleBalance"/>) sits on top of that target: a hybrid's target takes
    /// <see cref="MuleBalance.HybridSpellFactor"/>, and no target falls under <see cref="CastsFloor"/>, the total at which a cast kills an equal-level
    /// Caster-row mule in <see cref="MuleBalance.CastsToKillCeiling"/> casts (never falling with the level). Past the point where the floor binds,
    /// the total follows the Caster row's health, which follows DamageVal, so "grows exactly as DamageVal does" holds to a whole health point.
    ///
    /// The Vulnerability is NOT scaled: its stat value multiplies the resistance mod, so scaling it with the level would compound with the
    /// damage multiplier. It tracks the level through its TIER only (MuleCasterBook), which stops at 8 like the bolts' tier does.
    /// </summary>
    internal static class MuleSpellDamage
    {
        /// <summary>Seam for tests: magic_damage_per_focus_point, as the live Focus mod reads it.</summary>
        internal static Func<double> PerFocusPoint = () => PropertyManager.GetDouble("magic_damage_per_focus_point").Item;

        /// <summary>Seam for tests: the mean damage of one projectile of a spell, null when it is not a priced damage spell.</summary>
        internal static Func<int, double?> MeanOf = id => MuleCasterBook.DamageFactsOf(id)?.MeanDamage;

        internal static void ResetSeams()
        {
            PerFocusPoint = () => PropertyManager.GetDouble("magic_damage_per_focus_point").Item;
            MeanOf = id => MuleCasterBook.DamageFactsOf(id)?.MeanDamage;
        }

        private static readonly Lazy<int[]> TierStarts = new Lazy<int[]>(() =>
        {
            var starts = new int[10];

            for (var level = 1; level <= MuleLevelCurve.MaxLevel; level++)
            {
                var tier = MuleLevelCurve.Row(MuleArchetype.Caster, level).SpellTier;

                if (tier >= 1 && tier <= 8 && starts[tier] == 0)
                    starts[tier] = level;
            }

            return starts;
        });

        private static readonly Lazy<double[]> Floors = new Lazy<double[]>(() =>
        {
            var raw = new double[MuleLevelCurve.MaxLevel + 1];

            for (var level = 1; level <= MuleLevelCurve.MaxLevel; level++)
                raw[level] = MuleLevelCurve.Row(MuleArchetype.Caster, level).MaxHealth / MuleBalance.CastsToKillCeiling(level);

            // never falls: where the Caster row's health stands still the ceiling keeps rising, and a cast must not get weaker with the level.
            // The stretch a peak is held over climbs to the next level that passes it, like the curve's own held runs.
            return MuleCurveClimb.ClimbHeld(raw, MuleLevelCurve.LatestRetailEnd);
        });

        /// <summary>The least a cast's total damage may be at <paramref name="level"/>: the Caster row's MaxHealth over <see cref="MuleBalance.CastsToKillCeiling"/>, never falling with the level and climbing where that maximum would be held (<see cref="MuleCurveClimb.ClimbHeld"/>).</summary>
        internal static double CastsFloor(int level) => Floors.Value[Math.Max(1, Math.Min(level, MuleLevelCurve.MaxLevel))];

        /// <summary>The first level the Caster row gives spell tier <paramref name="tier"/> (1..8); 0 when it never does.</summary>
        internal static int TierStart(int tier) => tier >= 1 && tier <= 8 ? TierStarts.Value[tier] : 0;

        /// <summary>The Focus mod a caster mule of <paramref name="level"/> earns at <paramref name="perPoint"/>: the curve's Focus, as the stamp writes it.</summary>
        internal static double FocusMod(int level, double perPoint) => FocusModOf(MuleLevelCurve.Row(MuleArchetype.Caster, level).Focus, perPoint);

        private static double FocusModOf(int focus, double perPoint) => 1.0 + Math.Max(0, focus) * perPoint;

        /// <summary>How far <paramref name="damage"/> is from <paramref name="start"/> to <paramref name="next"/>, 0..1; 0 when there is no rise.</summary>
        private static double Share(double damage, double start, double next) => next > start ? Math.Max(0.0, Math.Min(1.0, (damage - start) / (next - start))) : 0.0;

        /// <summary>
        /// The multiplier on <paramref name="spellId"/>'s damage for a caster mule of <paramref name="level"/>, at <paramref name="perPoint"/>
        /// Focus damage per point (the Focus mod is part of the target, see the class comment). 1.0 for a spell with no tier ladder or no
        /// price, and never below 1.
        /// </summary>
        internal static double Multiplier(int spellId, int level, double perPoint, bool hybrid = false)
        {
            var ladder = SpellLevelProgression.GetSpellLevels((SpellId)spellId);

            if (ladder == null)
                return 1.0;

            var index = ladder.IndexOf((SpellId)spellId);

            if (index < 0)
                return 1.0;

            var tier = index + 1;
            var mean = MeanOf(spellId);

            if (mean == null || !(mean.Value > 0.0))
                return 1.0;

            var start = TierStart(tier);

            if (start == 0)
                return 1.0;

            level = Math.Max(1, Math.Min(level, MuleLevelCurve.MaxLevel));

            var damage = (double)MuleLevelCurve.Row(MuleArchetype.Caster, level).DamageVal;
            // the tier anchors are unclimbed: a climbed anchor damage would raise the divisor and lower the spells above it, and a climbed
            // anchor Focus would raise every total above the retail data
            var unclimbed = MuleLevelCurve.UnclimbedRow(MuleArchetype.Caster, start);
            var startDamage = (double)unclimbed.DamageVal;
            var anchor = mean.Value * FocusModOf(unclimbed.Focus, perPoint);
            double target;

            if (tier >= ladder.Count)
            {
                target = startDamage > 0.0 ? anchor * damage / startDamage : anchor;
            }
            else
            {
                var nextMean = MeanOf((int)ladder[tier]);
                var nextStart = TierStart(tier + 1);

                if (nextMean == null || !(nextMean.Value > 0.0) || nextStart == 0)
                    return 1.0;

                var unclimbedNext = MuleLevelCurve.UnclimbedRow(MuleArchetype.Caster, nextStart);
                var nextAnchor = nextMean.Value * FocusModOf(unclimbedNext.Focus, perPoint);

                // the larger share: wholly unclimbed (never below the curve without the climb), or wholly climbed (reaches 1 only at the
                // tier's end; the climbed damage against the unclimbed next tier would reach 1 early and hold the total still)
                var weight = Math.Max(
                    Share(MuleLevelCurve.UnclimbedRow(MuleArchetype.Caster, level).DamageVal, startDamage, unclimbedNext.DamageVal),
                    Share(damage, MuleLevelCurve.Row(MuleArchetype.Caster, start).DamageVal, MuleLevelCurve.Row(MuleArchetype.Caster, nextStart).DamageVal));

                target = anchor + (nextAnchor - anchor) * weight;
            }

            // the balance layer (MuleBalance): a hybrid's spells take their factor, and no spell's total sits under the casts-to-kill floor
            target = Math.Max(target * (hybrid ? MuleBalance.HybridSpellFactor : 1.0), CastsFloor(level));

            var own = mean.Value * FocusMod(level, perPoint);

            return own > 0.0 ? Math.Max(1.0, target / own) : 1.0;
        }
    }
}
