using System;
using System.Collections.Generic;
using System.Linq;

using ACE.DatLoader.FileTypes;
using ACE.Entity.Enum;

namespace ACE.Server.Entity.AccountVault
{
    /// <summary>
    /// A melee mule's mean ATTACK CYCLE and the per-hit damage factor it earns (Fighting Mules,
    /// Docs/MuleVendor/2026-12-17-fighting-mules-design.md, melee speed rule).
    ///
    /// WHY. The level curve (MuleLevelCurve) sets the damage of one HIT and nothing in it accounts for how often a form swings, so a form
    /// with a short attack animation out-damages a slow one at the same level. The curve's own population has the same spread, and its
    /// medians sit at the middle of it, so the mule's hit is scaled by how its form's cycle compares with the median cycle of that
    /// population: <c>hit = DamageVal x clamp(C_form / C_ref, FactorFloor, FactorCeiling)</c>. A slower form hits harder per swing, a
    /// faster one lighter, and the damage per second stays near the curve's.
    ///
    /// THE CYCLE. What Monster_Melee.Attack does between two swings: <c>NextAttackTime = PrevAttackTime + animLength + random(0,
    /// PowerupTime ?? 1.0)</c> (Monster_Melee.cs), so one cycle is the mean animation length of the maneuvers the form can pick in the
    /// stance it fights in, at the animation speed its quickness gives (<see cref="ACE.Server.WorldObjects.Creature.BaseAnimSpeed"/>,
    /// the formula GetAnimSpeed starts from, with no enchantment), plus half the powerup time. The maneuver walk mirrors
    /// Monster_Melee.GetCombatManeuver step for step (attack height, then attack type, then a uniform pick among that type's maneuvers,
    /// with the same fallbacks), only taking the mean where it rolls. Buffs applied later (a Swift Killer, a quickness aura) are NOT
    /// read: speed a player earns is earned.
    ///
    /// Pure over its inputs apart from the dat tables passed in, so every outcome is testable with fake tables.
    /// </summary>
    internal static class MuleAttackCycle
    {
        /// <summary>
        /// The lowest factor a very fast form earns. It guards against broken animation data and must stay BELOW every real form, or that form
        /// out-damages the curve: at the old floor of 0.5 the seven Phyntos and Brier wasp swarms, which land three strikes a swing (true factor
        /// 0.17 to 0.21), dealt 2.4 to 3 times the damage per second of a reference form. The next fastest forms sit at 0.41.
        /// </summary>
        internal const double FactorFloor = 0.1;

        /// <summary>The highest factor a very slow form earns: its hits are never lifted above twice the curve's.</summary>
        internal const double FactorCeiling = 2.0;

        /// <summary>Monster_Melee's powerup time when a weenie authors none (<c>PowerupTime ?? 1.0f</c>); the pause is uniform in [0, it].</summary>
        internal const double DefaultPowerupTime = 1.0;

        /// <summary>
        /// The reference cycle in seconds: the median melee attack cycle of the creatures the curve's Melee table was derived from.
        /// MEASURED ONCE, by MuleAttackCycleReferenceProbe over tools/mule-level-curve/measure_melee_cycles.py's facts (the same candidate
        /// set and non-boss rule as derive.py, ace_world_prod nightly backup, client_portal.dat from the dat directory); the figures and
        /// how they were taken are in the comment on <see cref="ReferenceAnchors"/>. Rerun the probe when the curve is rederived.
        /// </summary>
        internal static double ReferenceCycle(int level)
        {
            // piecewise linear between the anchors, flat before the first and after the last: a step function would move a mule's hit by
            // 12-26 percent in one level at a band edge
            var anchors = ReferenceAnchors;

            if (level <= anchors[0].Level)
                return anchors[0].Cycle;

            for (var i = 1; i < anchors.Length; i++)
            {
                if (level <= anchors[i].Level)
                {
                    var (l0, c0) = anchors[i - 1];
                    var (l1, c1) = anchors[i];

                    return c0 + (c1 - c0) * (level - l0) / (l1 - l0);
                }
            }

            return anchors[^1].Cycle;
        }

        // The median melee attack cycle PER HIT (seconds) of the creatures the curve's Melee table was derived from, by level span.
        //
        // How it was measured (2026-12-18): tools/mule-level-curve/measure_melee_cycles.py reads ace_world_prod (the nightly prod backup)
        // through derive.py's own candidate set and non-boss rule and writes the 746 kept Melee creatures (level, base Quickness, motion
        // table, combat table, melee weapon candidates) to tools/mule-level-curve/fixtures/melee-cycle-facts.json. The Probe test
        // MuleAttackCycleReferenceProbe then runs each through THIS file's MeanCycle (their own tables, their own weapon when they wield or
        // are given one, animation speed from their Quickness at the default weapon speed 40, the 0.5 s mean pause, and the attack frames
        // of each maneuver as its strikes, so a TripleSlash counts as three hits), 743 of 746 readable.
        // Medians over all of them: 1.415 s (p10 0.96, p90 2.13); armed 1.47 s (n 231), unarmed 1.39 s (n 512).
        //
        // It varies strongly with level, so it is a curve and not one number: 1.9 s below level 50 (the early creatures are slow and low in
        // Quickness) falling to 1.2 s past level 150 (fast, high Quickness). One figure would hand every early mule a 30% penalty or every
        // late one a 20% bonus. The probe's spans: 1-50 n=236 median 1.917, 51-100 n=194 median 1.460, 101-150 n=114 median 1.389,
        // 151-200 n=94 median 1.243, 201-400 n=102 median 1.185. Each is an ANCHOR at its midpoint level (the last at 300), and the
        // reference is linear between anchors, flat before the first and after the last, so the per-hit damage of a mule never steps by more
        // than the slope (under 1 percent a level). Rerun the probe when the curve is rederived.
        internal static readonly (int Level, double Cycle)[] ReferenceAnchors =
        {
            (25, 1.92),
            (75, 1.46),
            (125, 1.39),
            (175, 1.24),
            (300, 1.19),
        };

        /// <summary>The per-hit factor of a form whose mean cycle is <paramref name="cycle"/> seconds at <paramref name="level"/>.</summary>
        internal static double Factor(double cycle, int level) => Factor(cycle, ReferenceCycle(level));

        internal static double Factor(double cycle, double reference)
        {
            if (!(cycle > 0) || !(reference > 0) || double.IsNaN(cycle) || double.IsInfinity(cycle))
                return 1.0;

            return Math.Clamp(cycle / reference, FactorFloor, FactorCeiling);
        }

        /// <summary>
        /// The mean seconds of attack cycle PER HIT of a creature fighting in <paramref name="stance"/>: the mean animation length of the
        /// maneuvers it can pick, at <paramref name="animSpeed"/>, plus half of <paramref name="powerupTime"/>, divided by the mean number of
        /// strikes a swing lands (<paramref name="strikes"/>: the attack frames of a maneuver, 1 when null). Null when the stance offers no
        /// playable maneuver (the caller then uses a factor of 1.0). <paramref name="weaponAttackType"/> is the attack type the wielded
        /// weapon asks for (null for a creature with no melee weapon, which punches high and middle and kicks low).
        /// <paramref name="baseLength"/> is the unscaled animation length of one maneuver; null reads the motion table.
        ///
        /// WHY A RATIO OF MEANS. Monster_Melee rolls one DamageEvent per attack frame, so a TripleSlash swing lands three hits in one
        /// animation. The creature's long-run hits per second is E[strikes] / E[cycle] (each swing is one renewal that pays its strikes),
        /// which is exactly what the damage per second is proportional to. Making the per-hit damage proportional to E[cycle] / E[strikes]
        /// therefore holds damage per second at the curve's, whatever mix of one- and three-strike swings the form uses. The other candidate,
        /// the mean over maneuvers of (cycle / strikes), weights a short one-strike swing and a long three-strike swing equally per
        /// maneuver, which is not how time is spent (a form that mostly swings the long three-strike maneuver spends most of its seconds in
        /// it), so it is NOT the dps ratio and is not used.
        /// </summary>
        internal static double? MeanCycle(CombatManeuverTable cmt, MotionTable motion, MotionStance stance, Func<AttackType> weaponAttackType,
            double animSpeed, double powerupTime, Func<MotionCommand, double> baseLength = null, Func<MotionCommand, int> strikes = null)
        {
            var maneuvers = Maneuvers(cmt, motion, stance, weaponAttackType);

            if (maneuvers.Count == 0 || !(animSpeed > 0))
                return null;

            baseLength ??= command => motion.GetAnimationLength(stance, command, null);

            var total = 0.0;
            var hits = 0.0;
            var weight = 0.0;

            foreach (var (w, command) in maneuvers)
            {
                total += w * baseLength(command) / animSpeed;
                hits += w * Math.Max(1, strikes?.Invoke(command) ?? 1);
                weight += w;
            }

            var meanCycle = total / weight + Math.Max(0.0, powerupTime) / 2.0;

            return meanCycle / (hits / weight);
        }

        /// <summary>
        /// Every maneuver Monster_Melee.GetCombatManeuver can return in <paramref name="stance"/>, each with its probability weight.
        /// The roll order is the original's: the attack height (uniform over high, medium and low when the table has all three,
        /// else medium and low), then the attack type (the weapon's, or punch for a high or medium swing and kick for a low one when
        /// unarmed), then one of that type's maneuvers uniformly. A roll the original abandons (no such height, type or motion) is
        /// left out, so the mean is over the swings that land.
        /// </summary>
        internal static List<(double Weight, MotionCommand Command)> Maneuvers(CombatManeuverTable cmt, MotionTable motion, MotionStance stance, Func<AttackType> weaponAttackType)
        {
            var result = new List<(double, MotionCommand)>();

            if (cmt?.Stances == null || motion?.Links == null)
                return result;

            if (!cmt.Stances.TryGetValue(stance, out var stanceManeuvers))
                return result;

            var stanceKey = (uint)stance << 16 | ((uint)MotionCommand.Ready & 0xFFFFFF);

            if (!motion.Links.TryGetValue(stanceKey, out var motions) || motions == null)
                return result;

            // Monster_Melee: startHeight = Table.Count == 3 ? 1 : 2, AttackHeight = ThreadSafeRandom.Next(startHeight, 3), inclusive
            var firstHeight = stanceManeuvers.Table.Count == 3 ? 1 : 2;
            var heights = Enumerable.Range(firstHeight, 3 - firstHeight + 1).Select(h => (AttackHeight)h).ToList();

            var weaponType = weaponAttackType?.Invoke();

            foreach (var height in heights)
            {
                if (!stanceManeuvers.Table.TryGetValue(height, out var attackTypes))
                    continue;

                var attackType = weaponType ?? (height != AttackHeight.Low ? AttackType.Punch : AttackType.Kick);

                if (!attackTypes.Table.TryGetValue(attackType, out var list) || list.Count == 0)
                {
                    if (attackType == AttackType.Punch && height == AttackHeight.Low || attackType == AttackType.Kick)
                    {
                        attackType = attackType == AttackType.Punch ? AttackType.Kick : AttackType.Punch;

                        if (!attackTypes.Table.TryGetValue(attackType, out list) || list.Count == 0)
                            continue;
                    }
                    else if (attackType.IsMultiStrike())
                    {
                        if (!attackTypes.Table.TryGetValue(attackType.ReduceMultiStrike(), out list) || list.Count == 0)
                            continue;
                    }
                    else
                    {
                        continue;
                    }
                }

                var each = 1.0 / heights.Count / list.Count;

                foreach (var command in list)
                {
                    var played = command;

                    if (!motions.ContainsKey((uint)played))
                    {
                        if (played.IsMultiStrike() && motions.ContainsKey((uint)played.ReduceMultiStrike()))
                            played = played.ReduceMultiStrike();
                        else if (!played.IsMultiStrike() && played.IsSubsequent() && motions.ContainsKey((uint)played.ReduceSubsequent()))
                            played = played.ReduceSubsequent();
                        else
                            continue;
                    }

                    result.Add((each, played));
                }
            }

            return result;
        }
    }
}
