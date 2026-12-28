using System;
using System.Collections.Generic;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.DatLoader.Entity;
using ACE.DatLoader.FileTypes;
using ACE.Entity.Enum;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// A melee form's mean attack cycle and the per-hit factor it earns (MuleAttackCycle), over fake combat and motion tables so no dat file
    /// is needed. The maneuver walk mirrors Monster_Melee.GetCombatManeuver; each branch of that method has a case here.
    /// </summary>
    [TestClass]
    public class MuleAttackCycleTests
    {
        private static readonly uint ReadyKey = (uint)MotionCommand.Ready & 0xFFFFFF;

        private const MotionCommand PunchHigh = MotionCommand.AttackHigh1;
        private const MotionCommand PunchMed = MotionCommand.AttackMed1;
        private const MotionCommand KickLow = MotionCommand.AttackLow1;

        private static CombatManeuverTable Cmt(MotionStance stance, params (AttackHeight Height, AttackType Type, MotionCommand[] Commands)[] rows)
        {
            var table = new CombatManeuverTable { Stances = new Dictionary<MotionStance, CombatManeuverTable.AttackHeights>() };
            var heights = new CombatManeuverTable.AttackHeights();

            foreach (var row in rows)
            {
                if (!heights.Table.TryGetValue(row.Height, out var types))
                    heights.Table[row.Height] = types = new CombatManeuverTable.AttackTypes();

                types.Table[row.Type] = row.Commands.ToList();
            }

            table.Stances[stance] = heights;
            return table;
        }

        private static MotionTable Motion(MotionStance stance, params MotionCommand[] playable)
        {
            var table = new MotionTable();
            table.Links[(uint)stance << 16 | ReadyKey] = playable.ToDictionary(c => (uint)c, _ => new MotionData());
            return table;
        }

        private static readonly Dictionary<MotionCommand, double> Lengths = new Dictionary<MotionCommand, double>
        {
            [PunchHigh] = 1.0, [PunchMed] = 2.0, [KickLow] = 3.0,
            [MotionCommand.SlashHigh] = 1.0, [MotionCommand.BackhandHigh] = 3.0,
            [MotionCommand.SlashMed] = 1.0, [MotionCommand.BackhandMed] = 3.0,
            [MotionCommand.SlashLow] = 1.0, [MotionCommand.BackhandLow] = 3.0,
        };

        private static double Len(MotionCommand c) => Lengths.TryGetValue(c, out var v) ? v : 1.0;

        private static CombatManeuverTable ThreeHeightUnarmed() => Cmt(MotionStance.HandCombat,
            (AttackHeight.High, AttackType.Punch, new[] { PunchHigh }),
            (AttackHeight.Medium, AttackType.Punch, new[] { PunchMed }),
            (AttackHeight.Low, AttackType.Kick, new[] { KickLow }));

        // ---- the walk --------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void An_unarmed_form_punches_high_and_middle_and_kicks_low_each_height_equally_likely()
        {
            var cycle = MuleAttackCycle.MeanCycle(ThreeHeightUnarmed(), Motion(MotionStance.HandCombat, PunchHigh, PunchMed, KickLow), MotionStance.HandCombat, null, 1.0, 1.0, Len);

            // (1 + 2 + 3) / 3 = 2.0 s of animation, plus half of the 1.0 s powerup range
            Assert.AreEqual(2.5, cycle.Value, 1e-9);
        }

        [TestMethod]
        public void Animation_length_scales_with_the_animation_speed_and_the_pause_does_not()
        {
            var cycle = MuleAttackCycle.MeanCycle(ThreeHeightUnarmed(), Motion(MotionStance.HandCombat, PunchHigh, PunchMed, KickLow), MotionStance.HandCombat, null, 2.0, 1.0, Len);

            Assert.AreEqual(2.0 / 2.0 + 0.5, cycle.Value, 1e-9);
        }

        [TestMethod]
        public void A_table_without_all_three_heights_never_rolls_the_high_one()
        {
            // Monster_Melee: startHeight = Table.Count == 3 ? 1 : 2. Two heights (medium, low): only those two are rolled.
            var two = Cmt(MotionStance.HandCombat,
                (AttackHeight.Medium, AttackType.Punch, new[] { PunchMed }),
                (AttackHeight.Low, AttackType.Kick, new[] { KickLow }));

            var cycle = MuleAttackCycle.MeanCycle(two, Motion(MotionStance.HandCombat, PunchMed, KickLow), MotionStance.HandCombat, null, 1.0, 0.0, Len);

            Assert.AreEqual((2.0 + 3.0) / 2.0, cycle.Value, 1e-9);
        }

        [TestMethod]
        public void A_height_the_table_lacks_is_a_roll_that_plays_nothing_and_is_left_out()
        {
            var onlyMedium = Cmt(MotionStance.HandCombat, (AttackHeight.Medium, AttackType.Punch, new[] { PunchMed }));

            var cycle = MuleAttackCycle.MeanCycle(onlyMedium, Motion(MotionStance.HandCombat, PunchMed), MotionStance.HandCombat, null, 1.0, 0.0, Len);

            Assert.AreEqual(2.0, cycle.Value, 1e-9);
        }

        [TestMethod]
        public void An_armed_form_swings_the_attack_type_its_weapon_asks_for_and_picks_among_that_types_maneuvers_uniformly()
        {
            var sword = Cmt(MotionStance.SwordCombat,
                (AttackHeight.High, AttackType.Slash, new[] { MotionCommand.SlashHigh, MotionCommand.BackhandHigh }),
                (AttackHeight.Medium, AttackType.Slash, new[] { MotionCommand.SlashMed, MotionCommand.BackhandMed }),
                (AttackHeight.Low, AttackType.Slash, new[] { MotionCommand.SlashLow, MotionCommand.BackhandLow }),
                (AttackHeight.Medium, AttackType.Punch, new[] { PunchMed }));

            var motion = Motion(MotionStance.SwordCombat, MotionCommand.SlashHigh, MotionCommand.BackhandHigh, MotionCommand.SlashMed, MotionCommand.BackhandMed,
                MotionCommand.SlashLow, MotionCommand.BackhandLow, PunchMed);

            var cycle = MuleAttackCycle.MeanCycle(sword, motion, MotionStance.SwordCombat, () => AttackType.Slash, 1.0, 0.0, Len);

            Assert.AreEqual((1.0 + 3.0) / 2.0, cycle.Value, 1e-9, "the punch the weapon never asks for is not in the mean");
        }

        [TestMethod]
        public void A_missing_multi_strike_type_reduces_to_its_single_strike_as_the_monster_does()
        {
            var table = Cmt(MotionStance.SwordCombat,
                (AttackHeight.Medium, AttackType.Slash, new[] { MotionCommand.SlashMed }),
                (AttackHeight.Low, AttackType.Slash, new[] { MotionCommand.SlashLow }));

            var cycle = MuleAttackCycle.MeanCycle(table, Motion(MotionStance.SwordCombat, MotionCommand.SlashMed, MotionCommand.SlashLow), MotionStance.SwordCombat,
                () => AttackType.DoubleSlash, 1.0, 0.0, Len);

            Assert.AreEqual(1.0, cycle.Value, 1e-9);
        }

        [TestMethod]
        public void A_maneuver_the_motion_table_cannot_play_is_left_out_and_a_stance_it_lacks_has_no_cycle()
        {
            var table = ThreeHeightUnarmed();

            // the motion table plays the high and middle punch only: the low kick is a roll that returns null in the monster
            var cycle = MuleAttackCycle.MeanCycle(table, Motion(MotionStance.HandCombat, PunchHigh, PunchMed), MotionStance.HandCombat, null, 1.0, 0.0, Len);
            Assert.AreEqual(1.5, cycle.Value, 1e-9);

            // the combat table has no sword stance
            Assert.IsNull(MuleAttackCycle.MeanCycle(table, Motion(MotionStance.SwordCombat, MotionCommand.SlashMed), MotionStance.SwordCombat, () => AttackType.Slash, 1.0, 0.0, Len));

            // the motion table has no Ready link for the stance
            Assert.IsNull(MuleAttackCycle.MeanCycle(table, new MotionTable(), MotionStance.HandCombat, null, 1.0, 0.0, Len));

            Assert.IsNull(MuleAttackCycle.MeanCycle(null, null, MotionStance.HandCombat, null, 1.0, 0.0, Len));
        }

        // ---- the factor ------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void A_form_as_slow_as_the_reference_hits_for_the_curves_damage_and_a_slower_one_for_more()
        {
            Assert.AreEqual(1.0, MuleAttackCycle.Factor(2.0, 2.0), 1e-12);
            Assert.AreEqual(1.5, MuleAttackCycle.Factor(3.0, 2.0), 1e-12, "a 50% longer cycle hits 50% harder per swing");
            Assert.AreEqual(0.75, MuleAttackCycle.Factor(1.5, 2.0), 1e-12, "a 25% shorter cycle hits 25% lighter");
        }

        [TestMethod]
        public void A_triple_strike_swarm_keeps_the_references_damage_per_second()
        {
            // the Phyntos and Brier swarms land three strikes in a 0.75 s cycle at high quickness: 0.25 s a hit
            foreach (var level in new[] { 25, 50, 150, 300 })
            {
                const double perHit = 0.75 / 3.0;
                var reference = MuleAttackCycle.ReferenceCycle(level);

                Assert.AreEqual(1.0 / reference, MuleAttackCycle.Factor(perHit, level) / perHit, 1e-9, $"level {level}: damage per second equals a reference form's");
            }
        }

        [TestMethod]
        public void The_factor_is_clamped_to_a_tenth_and_double()
        {
            Assert.AreEqual(MuleAttackCycle.FactorFloor, MuleAttackCycle.Factor(0.02, 2.0), 1e-12);
            Assert.AreEqual(0.1, MuleAttackCycle.Factor(0.02, 2.0), 1e-12);
            Assert.AreEqual(MuleAttackCycle.FactorCeiling, MuleAttackCycle.Factor(20.0, 2.0), 1e-12);
            Assert.AreEqual(2.0, MuleAttackCycle.Factor(20.0, 2.0), 1e-12);
        }

        [TestMethod]
        public void A_cycle_that_cannot_be_used_earns_no_factor()
        {
            Assert.AreEqual(1.0, MuleAttackCycle.Factor(0.0, 2.0));
            Assert.AreEqual(1.0, MuleAttackCycle.Factor(-1.0, 2.0));
            Assert.AreEqual(1.0, MuleAttackCycle.Factor(double.NaN, 2.0));
            Assert.AreEqual(1.0, MuleAttackCycle.Factor(double.PositiveInfinity, 2.0));
            Assert.AreEqual(1.0, MuleAttackCycle.Factor(2.0, 0.0));
        }

        [TestMethod]
        public void The_reference_cycle_is_positive_at_every_level_and_the_anchors_ascend()
        {
            var anchors = MuleAttackCycle.ReferenceAnchors;

            Assert.IsTrue(anchors.Length >= 2);

            for (var i = 1; i < anchors.Length; i++)
                Assert.IsTrue(anchors[i].Level > anchors[i - 1].Level, "anchors ascend by level");

            foreach (var level in new[] { 1, 10, 50, 100, 300, 1445 })
                Assert.IsTrue(MuleAttackCycle.ReferenceCycle(level) > 0.5, $"level {level}");
        }

        [TestMethod]
        public void The_reference_cycle_is_exact_at_each_anchor_flat_outside_them_and_linear_between()
        {
            var anchors = MuleAttackCycle.ReferenceAnchors;

            foreach (var (level, cycle) in anchors)
                Assert.AreEqual(cycle, MuleAttackCycle.ReferenceCycle(level), 1e-12, $"anchor at level {level}");

            Assert.AreEqual(anchors[0].Cycle, MuleAttackCycle.ReferenceCycle(1), 1e-12, "flat before the first anchor");
            Assert.AreEqual(anchors[^1].Cycle, MuleAttackCycle.ReferenceCycle(5000), 1e-12, "flat after the last");

            var mid = (anchors[0].Level + anchors[1].Level) / 2.0;
            var level2 = (int)mid;

            if (mid == level2)
                Assert.AreEqual((anchors[0].Cycle + anchors[1].Cycle) / 2.0, MuleAttackCycle.ReferenceCycle(level2), 1e-12, "halfway between two anchors");
        }

        [TestMethod]
        public void The_reference_cycle_never_jumps_between_adjacent_levels()
        {
            // a step function moved the per-hit damage by 12-26 percent in one level at a band edge
            for (var level = 1; level < 2000; level++)
            {
                var now = MuleAttackCycle.ReferenceCycle(level);
                var next = MuleAttackCycle.ReferenceCycle(level + 1);

                Assert.IsTrue(Math.Abs(next / now - 1.0) < 0.02, $"level {level} -> {level + 1}: {now:F4} -> {next:F4}");
            }
        }

        // ---- strikes ---------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void A_three_strike_maneuver_gets_a_third_of_the_per_hit_time_of_a_one_strike_maneuver_of_the_same_length()
        {
            var table = Cmt(MotionStance.HandCombat, (AttackHeight.Medium, AttackType.Punch, new[] { PunchMed }));
            var motion = Motion(MotionStance.HandCombat, PunchMed);

            var one = MuleAttackCycle.MeanCycle(table, motion, MotionStance.HandCombat, null, 1.0, 0.0, Len, _ => 1);
            var three = MuleAttackCycle.MeanCycle(table, motion, MotionStance.HandCombat, null, 1.0, 0.0, Len, _ => 3);

            Assert.AreEqual(2.0, one.Value, 1e-9);
            Assert.AreEqual(one.Value / 3.0, three.Value, 1e-9);

            // the pause between swings is spent once per swing, so it is shared by the swing's strikes too
            var paused = MuleAttackCycle.MeanCycle(table, motion, MotionStance.HandCombat, null, 1.0, 1.0, Len, _ => 3);
            Assert.AreEqual((2.0 + 0.5) / 3.0, paused.Value, 1e-9);
        }

        [TestMethod]
        public void The_per_hit_time_is_the_mean_cycle_over_the_mean_strikes_which_is_the_dps_ratio_not_the_mean_of_ratios()
        {
            // medium: a 1 s one-strike swing, low: a 6 s three-strike swing, equally likely (a two-height table rolls medium or low)
            var table = Cmt(MotionStance.HandCombat,
                (AttackHeight.Medium, AttackType.Punch, new[] { MotionCommand.SlashMed }),
                (AttackHeight.Low, AttackType.Kick, new[] { MotionCommand.SlashLow }));
            var motion = Motion(MotionStance.HandCombat, MotionCommand.SlashMed, MotionCommand.SlashLow);

            double Length(MotionCommand c) => c == MotionCommand.SlashLow ? 6.0 : 1.0;
            int Strikes(MotionCommand c) => c == MotionCommand.SlashLow ? 3 : 1;

            var perHit = MuleAttackCycle.MeanCycle(table, motion, MotionStance.HandCombat, null, 1.0, 1.0, Length, Strikes).Value;

            // E[cycle] = (1 + 6) / 2 + 0.5 = 4.0 s per swing, E[strikes] = 2: 2.0 s per hit
            Assert.AreEqual(2.0, perHit, 1e-9);

            // the creature's long-run hits per second is E[strikes] / E[cycle] = 1 / perHit, whatever the mix (the simulation of many swings)
            var rng = new Random(7);
            var time = 0.0;
            var hits = 0;

            for (var i = 0; i < 200000; i++)
            {
                var low = rng.Next(2) == 1;
                time += (low ? 6.0 : 1.0) + rng.NextDouble();      // the pause is uniform in [0, 1.0], mean 0.5
                hits += low ? 3 : 1;
            }

            Assert.AreEqual(perHit, time / hits, 0.02, "seconds per hit over many swings");

            // the mean over maneuvers of (cycle / strikes), (1.5 + 6.5 / 3) / 2 = 1.83 s, is NOT the dps ratio
            var meanOfRatios = ((1.0 + 0.5) / 1 + (6.0 + 0.5) / 3) / 2.0;
            Assert.AreNotEqual(perHit, meanOfRatios, 0.1);
        }

        [TestMethod]
        public void A_form_with_no_strike_count_is_one_hit_per_swing_and_a_zero_count_is_one()
        {
            var table = Cmt(MotionStance.HandCombat, (AttackHeight.Medium, AttackType.Punch, new[] { PunchMed }));
            var motion = Motion(MotionStance.HandCombat, PunchMed);

            Assert.AreEqual(2.0, MuleAttackCycle.MeanCycle(table, motion, MotionStance.HandCombat, null, 1.0, 0.0, Len).Value, 1e-9);
            Assert.AreEqual(2.0, MuleAttackCycle.MeanCycle(table, motion, MotionStance.HandCombat, null, 1.0, 0.0, Len, _ => 0).Value, 1e-9, "no attack frames: Monster_Melee uses one default frame");
        }

        [TestMethod]
        public void The_live_cycle_counts_the_attack_frames_of_each_maneuver()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/FightingMule_MeleeWeapon.cs"), "private double? LiveAttackCycle(uint quickness)");

            Assert.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(body, @"strikes:\s*command\s*=>\s*ACE\.Server\.Physics\.Animation\.MotionTable\.GetAttackFrames\(motionId,\s*stance,\s*command\)\.Count"),
                "the swing's strikes are the attack frames Monster_Melee rolls a DamageEvent for");
        }

        // ---- the animation speed ---------------------------------------------------------------------------------------------

        [TestMethod]
        public void The_base_animation_speed_is_the_formula_GetAnimSpeed_starts_from()
        {
            // 1 / (1 - quickness / 300 + weaponSpeed / 150), clamped to [0.5, 2.0]; the default weapon speed of a monster is 40
            Assert.AreEqual(1.0 / (1.0 - 70.0 / 300.0 + 40.0 / 150.0), Creature.BaseAnimSpeed(70, WorldObject.defaultSpeed), 1e-6);
            Assert.AreEqual(1.0 / (1.0 - 125.0 / 300.0 + 40.0 / 150.0), Creature.BaseAnimSpeed(125, WorldObject.defaultSpeed), 1e-6);
            Assert.AreEqual(2.0f, Creature.BaseAnimSpeed(400, WorldObject.defaultSpeed), "the ceiling");
            Assert.AreEqual(0.5f, Creature.BaseAnimSpeed(0, 400), "the floor");
        }

        [TestMethod]
        public void GetAnimSpeed_reads_the_shared_formula_and_nothing_replaced_it()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Creature_Combat.cs"), "public float GetAnimSpeed()");

            Assert.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(body, @"var animSpeed = BaseAnimSpeed\(quickness, weaponSpeed\);"), "GetAnimSpeed starts from the shared formula");
        }
    }
}
