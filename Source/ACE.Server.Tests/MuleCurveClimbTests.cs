using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Entity.Enum;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Factories.Tables;
using ACE.Server.Tests.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// The climb over the mule level curve (owner ruling 2026-12-23: a stat climbs steadily to its next real increase instead of sitting
    /// flat; <see cref="MuleCurveClimb"/>): the '#@climb' parser, each kind of run on hand-built tables, and on the committed table the
    /// promise that no mule got weaker, that nothing above the retail data moved and that the long dead stretches are gone.
    ///
    /// "Before" is <see cref="MuleLevelCurve.UnclimbedRow"/>, and the literal values in
    /// <see cref="The_unclimbed_curve_and_the_old_spell_total_are_the_values_master_f777494c4_held"/> were printed by a build of master
    /// f777494c4 (before the climb existed), so a mistake in the accessor cannot hide a regression.
    ///
    /// Needs no PropertyManager key (the Focus key is a seam), no database and no dat file.
    /// </summary>
    [TestClass]
    public class MuleCurveClimbTests
    {
        private const string TsvRepoPath = "Source/ACE.Server/Entity/AccountVault/mule-level-curve.tsv";
        private const double PerPoint = 0.0015;
        private const int Ceiling = 1445;

        /// <summary>The longest run of level-ups (levels 10 to 316) on which all six attributes may stand still.</summary>
        private const int LongestAttributeStandstill = 6;

        private static readonly double[] RealisticFlame = { 23, 39, 63, 79, 102, 126, 152, 173 };
        private static readonly double[] VolleyLike = { 9, 16, 25, 31, 41, 50, 61, 70 };

        private static readonly Lazy<string> Tsv = new Lazy<string>(() => PooledLootSourceText.ReadRaw(TsvRepoPath));

        private static readonly string[] Attributes = { "Strength", "Endurance", "Coordination", "Quickness", "Focus", "Self" };

        [TestInitialize]
        public void Init()
        {
            MuleSpellDamage.PerFocusPoint = () => PerPoint;
            MuleSpellDamage.MeanOf = id =>
            {
                var ladder = SpellLevelProgression.GetSpellLevels((SpellId)id);

                if (ladder == null)
                    return null;

                if (ReferenceEquals(ladder, SpellLevelProgression.FlameBolt))
                    return RealisticFlame[ladder.IndexOf((SpellId)id)];

                return ReferenceEquals(ladder, SpellLevelProgression.FrostBolt) ? VolleyLike[ladder.IndexOf((SpellId)id)] : (double?)null;
            };
        }

        [TestCleanup]
        public void Cleanup() => MuleSpellDamage.ResetSeams();

        private static MuleCurveExtension.Column ColumnNamed(string name) => MuleCurveExtension.Columns.Single(c => c.Name == name);

        // ---- the parser ---------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void Parse_reads_closed_and_open_runs_and_rejects_a_bad_line()
        {
            var ok = MuleCurveClimb.Parse("# x\n#@climb Melee Strength=46:76,76:96,196: MaxHealth=156:196\r\n#@climb Missile Self=186:\n");

            CollectionAssert.AreEqual(new[] { new MuleCurveClimb.Run(46, 76), new MuleCurveClimb.Run(76, 96), new MuleCurveClimb.Run(196, null) }, ok[MuleArchetype.Melee]["Strength"]);
            CollectionAssert.AreEqual(new[] { new MuleCurveClimb.Run(156, 196) }, ok[MuleArchetype.Melee]["MaxHealth"]);
            CollectionAssert.AreEqual(new[] { new MuleCurveClimb.Run(186, null) }, ok[MuleArchetype.Missile]["Self"]);
            Assert.AreEqual(0, MuleCurveClimb.Parse("# no directive\n#@retail-end Melee Strength=5\n").Count);

            foreach (var bad in new[]
            {
                "#@climb Wizard Strength=1:2",              // unknown archetype
                "#@climb MeleeCaster Strength=1:2",         // a hybrid has no table
                "#@climb Melee",                            // no pair
                "#@climb Melee Wisdom=1:2",                 // not a column
                "#@climb Melee KillXp=1:2",                 // never climbed
                "#@climb Melee SpellTier=1:2",
                "#@climb Missile Attack=1:2",               // parity generates it
                "#@climb Melee Strength",
                "#@climb Melee Strength=",
                "#@climb Melee Strength=16",                // no colon
                "#@climb Melee Strength=16:26:36",
                "#@climb Melee Strength=0:26",              // not a level
                "#@climb Melee Strength=26:26",             // empty
                "#@climb Melee Strength=36:26",             // backwards
                "#@climb Melee Strength=a:26",
                "#@climb Melee Strength=16:b",
                "#@climb Melee Strength=16:36,26:46",       // overlap
                "#@climb Melee Strength=16:,26:46",         // open before the last
                "#@climb Melee Strength=16:26 Strength=36:46",
                "#@climb Melee Strength=16:26\n#@climb Melee Self=16:26",
            })
            {
                Assert.ThrowsExactly<FormatException>(() => MuleCurveClimb.Parse(bad), bad);
            }
        }

        [TestMethod]
        public void The_committed_table_carries_climb_lines_for_every_table_archetype()
        {
            var climbs = MuleCurveClimb.Parse(Tsv.Value);

            CollectionAssert.AreEquivalent(MuleArchetypeExtensions.TableArchetypes.ToList(), climbs.Keys.ToList());
            CollectionAssert.AreEqual(new[] { new MuleCurveClimb.Run(156, 196), new MuleCurveClimb.Run(266, null) }, climbs[MuleArchetype.Melee]["MaxHealth"]);
        }

        // ---- each kind of run, hand computed -----------------------------------------------------------------------------------

        private const int Levels = 40;

        // a table of Levels rows with every climbable column at 1 except what a test sets
        private static MuleCurveRow[] Table(Func<int, int> strength, Func<int, int> health = null, Func<int, int> damage = null) =>
            Enumerable.Range(1, Levels)
                .Select(l => new MuleCurveRow(l, strength(l), 1, 1, 1, 1, 1, 1, 1, 1, 1, 0, health?.Invoke(l) ?? 1, 1, damage?.Invoke(l) ?? 1, 0.75f, 0, 1L))
                .ToArray();

        private static Dictionary<MuleArchetype, MuleCurveRow[]> Three(MuleCurveRow[] melee, MuleCurveRow[] missile, MuleCurveRow[] caster) =>
            new Dictionary<MuleArchetype, MuleCurveRow[]> { { MuleArchetype.Melee, melee }, { MuleArchetype.Missile, missile }, { MuleArchetype.Caster, caster } };

        [TestMethod]
        public void A_closed_run_is_the_line_between_its_two_ends_and_never_below_the_row()
        {
            // held at 100 from 6 to 14, then up to 120 at 16: the line from (6, 100) to (16, 120) is 100 + 2 a level
            var melee = Table(l => l <= 14 ? 100 : l == 15 ? 119 : l == 16 ? 120 : 120);
            var result = MuleCurveClimb.Apply(Three(melee, Table(l => 1), Table(l => 1)),
                MuleCurveExtension.ParseRetailEnds("#@retail-end Melee Strength=36\n"), MuleCurveClimb.Parse("#@climb Melee Strength=6:16\n"));
            var climbed = result[MuleArchetype.Melee];

            Assert.AreEqual(100, climbed[5].Strength, "the start row is unchanged");
            Assert.AreEqual(102, climbed[6].Strength);
            Assert.AreEqual(110, climbed[10].Strength);
            Assert.AreEqual(116, climbed[13].Strength);
            Assert.AreEqual(119, climbed[14].Strength, "the row (119) is above the line (118) and stands");
            Assert.AreEqual(120, climbed[15].Strength, "the end row is unchanged");
            Assert.AreEqual(100, melee[6].Strength, "Apply does not write into its input");
            Assert.AreEqual(100, climbed[4].Strength, "nothing before the run moves");
        }

        [TestMethod]
        public void An_open_run_ends_at_the_first_10b_plus_6_level_past_the_retail_end_that_is_higher_and_stays_flat_without_one()
        {
            // Melee's data runs to 36 (G); the caster's ends at 16 (E). The caster is held at 50 from 6; past E the (hand built) row
            // rises at level 20, so the first 10b+6 level above 16 that is higher is 26 (value 90): a line from (6, 50) to (26, 90), 2 a level
            var caster = Table(l => l < 20 ? 50 : 90);
            var ends = MuleCurveExtension.ParseRetailEnds("#@retail-end Melee Strength=36\n#@retail-end Caster Strength=16\n");
            var climbs = MuleCurveClimb.Parse("#@climb Caster Strength=6:\n");
            var climbed = MuleCurveClimb.Apply(Three(Table(l => 7), Table(l => 1), caster), ends, climbs)[MuleArchetype.Caster];

            Assert.AreEqual(52, climbed[6].Strength);
            Assert.AreEqual(70, climbed[15].Strength);
            Assert.AreEqual(76, climbed[18].Strength, "level 19: 50 + 2 x 13");
            Assert.AreEqual(90, climbed[19].Strength, "level 20: the row (90) is above the line (78) and stands");

            // nothing higher up to G: the run stays flat
            var flat = MuleCurveClimb.Apply(Three(Table(l => 7), Table(l => 1), Table(l => l <= 36 ? 50 : 90)), ends, climbs)[MuleArchetype.Caster];
            Assert.AreEqual(50, flat[15].Strength, "the only higher value lies past G");

            // the archetype whose own data runs to G has nowhere to end an open run
            var meleeRows = Table(l => l < 30 ? 50 : 90);
            var reference = MuleCurveClimb.Apply(Three(meleeRows, Table(l => 1), Table(l => 1)), ends, MuleCurveClimb.Parse("#@climb Melee Strength=6:\n"))[MuleArchetype.Melee];
            Assert.AreEqual(50, reference[15].Strength);
        }

        [TestMethod]
        public void A_run_past_the_tables_last_level_is_a_format_error_open_or_closed()
        {
            var ends = MuleCurveExtension.ParseRetailEnds("#@retail-end Melee Strength=36\n#@retail-end Caster Strength=16\n");
            var tables = Three(Table(l => 7), Table(l => 1), Table(l => 50));

            // both parse (the parser does not know the table's length), and Apply refuses them
            foreach (var line in new[] { "#@climb Caster Strength=46:\n", "#@climb Caster Strength=6:46\n", "#@climb Caster Strength=46:56\n" })
                Assert.ThrowsExactly<FormatException>(() => MuleCurveClimb.Apply(tables, ends, MuleCurveClimb.Parse(line)), line);
        }

        [TestMethod]
        public void A_bridged_archetype_climbs_the_references_runs_from_its_own_retail_end()
        {
            // Melee (G = 36) is climbed 6:36. The missile table's data ends at 16, so it takes the same run from 16: (16, 60) to (36, 100)
            var missile = Table(l => l < 36 ? 60 : 100);
            var ends = MuleCurveExtension.ParseRetailEnds("#@retail-end Melee Strength=36\n#@retail-end Missile Strength=16\n");
            var climbed = MuleCurveClimb.Apply(Three(Table(l => l < 36 ? 70 : 90), missile, Table(l => 1)), ends,
                MuleCurveClimb.Parse("#@climb Melee Strength=6:36\n"))[MuleArchetype.Missile];

            Assert.AreEqual(60, climbed[9].Strength, "below its own retail end the missile table takes none of Melee's runs");
            Assert.AreEqual(60, climbed[15].Strength);
            Assert.AreEqual(62, climbed[16].Strength);
            Assert.AreEqual(80, climbed[25].Strength);
            Assert.AreEqual(98, climbed[34].Strength);
        }

        [TestMethod]
        public void Health_above_its_anchor_climbs_the_references_damage_runs_not_its_health_runs()
        {
            var melee = Table(l => 1, health: l => l < 36 ? 500 : 900, damage: l => l < 36 ? 10 : 20);
            var caster = Table(l => 1, health: l => l < 36 ? 1000 : 1200, damage: l => l < 36 ? 30 : 36);
            var ends = MuleCurveExtension.ParseRetailEnds(
                "#@retail-end Melee MaxHealth=36 DamageVal=36\n#@retail-end Caster MaxHealth=16 DamageVal=16\n");

            // Melee's health run (6:36) must not reach the caster; its damage run (26:36) must, on the caster's health too
            var climbed = MuleCurveClimb.Apply(Three(melee, Table(l => 1), caster), ends,
                MuleCurveClimb.Parse("#@climb Melee MaxHealth=6:36 DamageVal=26:36\n"))[MuleArchetype.Caster];

            Assert.AreEqual(1000, climbed[19].MaxHealth, "level 20 is inside Melee's health run only");
            Assert.AreEqual(1100, climbed[30].MaxHealth, "level 31: halfway from (26, 1000) to (36, 1200)");
            Assert.AreEqual(33, climbed[30].DamageVal, "and the damage itself: halfway from 30 to 36");
        }

        [TestMethod]
        public void The_committed_curve_holds_one_hand_computed_value_per_kind_of_run()
        {
            // closed: Melee Strength 196:266 runs from 390 to 400, so 395 halfway (231)
            Assert.AreEqual(395, MuleLevelCurve.Row(MuleArchetype.Melee, 231).Strength);
            // open: Missile MaxHealth 156: is 2840 at 156 and its data ends at 196; the first 10b+6 level past that which is higher is 206
            // (3115), so 2840 + 275 x (186 - 156) / 50 = 3005 at 186 (the balance factor then applies, as to every Missile health)
            // (UnshapedRow: the balance shape, MuleBalance.ApplyShape, sits on top of the climbed and factored health)
            Assert.AreEqual(MuleBalance.Scaled(3005, MuleBalance.MissileHealthFactor(186)), MuleLevelCurve.UnshapedRow(MuleArchetype.Missile, 186).MaxHealth);
            // inherited: Missile Strength takes Melee's 196:266 from its bridged 380 at 196 to 380 x 400 / 390 = 390 at 266: 385 at 231
            Assert.AreEqual(385, MuleLevelCurve.Row(MuleArchetype.Missile, 231).Strength);
            // health takes Melee's damage run 216:296: the Missile row's (216, 3391) to (296, 10327) is 6859 at 256
            Assert.AreEqual(MuleBalance.Scaled(6859, MuleBalance.MissileHealthFactor(256)), MuleLevelCurve.UnshapedRow(MuleArchetype.Missile, 256).MaxHealth);
        }

        // ---- no mule got weaker ------------------------------------------------------------------------------------------------

        [TestMethod]
        public void The_unclimbed_curve_and_the_old_spell_total_are_the_values_master_f777494c4_held()
        {
            MuleCurveRow Old(MuleArchetype archetype, int level) => MuleLevelCurve.UnclimbedRow(archetype, level);

            Assert.AreEqual(360, Old(MuleArchetype.Melee, 169).Strength);
            Assert.AreEqual(547, Old(MuleArchetype.Melee, 169).Attack);
            Assert.AreEqual(150, Old(MuleArchetype.Melee, 185).DamageVal);
            Assert.AreEqual(22000, Old(MuleArchetype.Melee, 300).MaxHealth);
            Assert.AreEqual(4340, Old(MuleArchetype.Missile, 186).MaxHealth);
            Assert.AreEqual(380, Old(MuleArchetype.Missile, 231).Strength);
            Assert.AreEqual(8663, Old(MuleArchetype.Missile, 256).MaxHealth);
            Assert.AreEqual(420, Old(MuleArchetype.Caster, 200).Focus);
            Assert.AreEqual(6000, Old(MuleArchetype.Caster, 200).MaxHealth);
            Assert.AreEqual(226, Old(MuleArchetype.Caster, 226).DamageVal);
            Assert.AreEqual(400, Old(MuleArchetype.Caster, 266).Strength);
            Assert.AreEqual(10000, Old(MuleArchetype.MissileCaster, 200).MaxHealth);

            // spell totals as that build dealt them: (level, pure Flame Bolt, hybrid Flame Bolt, pure Volley-like)
            foreach (var (level, flame, hybridFlame, volley) in new[]
            {
                (50, 96.1825, 153.892, 66.4),
                (166, 300.540973752755, 408.49472, 300.540973752755),
                (200, 300.540973752755, 447.54752, 300.540973752755),
                (226, 300.540973752755, 464.4704, 300.540973752755),
                (265, 381.125, 513.7946902654868, 381.125),
                (300, 389.3125, 614.4984495575221, 389.3125),
            })
            {
                Assert.AreEqual(flame, OldTotal(RealisticFlame, level, hybrid: false), 1e-6, $"flame L{level}");
                Assert.AreEqual(hybridFlame, OldTotal(RealisticFlame, level, hybrid: true), 1e-6, $"hybrid flame L{level}");
                Assert.AreEqual(volley, OldTotal(VolleyLike, level, hybrid: false), 1e-6, $"volley L{level}");
            }
        }

        [TestMethod]
        public void No_column_of_any_archetype_is_below_its_unclimbed_value_at_any_level_and_the_missile_attack_is_still_parity()
        {
            var raised = 0;

            foreach (var archetype in Enum.GetValues<MuleArchetype>())
            {
                for (var level = 1; level <= Ceiling; level++)
                {
                    var before = MuleLevelCurve.UnclimbedRow(archetype, level);
                    // without the balance shape, which would hide a climb that fell short (and lowers some columns on purpose)
                    var after = MuleLevelCurve.UnshapedRow(archetype, level);

                    foreach (var column in MuleCurveExtension.Columns)
                    {
                        // the Missile Attack is not climbed: it is the parity value of the climbed defences and melee attack, below
                        if (archetype == MuleArchetype.Missile && column.Name == "Attack")
                        {
                            Assert.AreEqual(Math.Max(1, MuleLevelCurve.MissileDefenseRef(level) + MuleLevelCurve.MeleeMargin(level)), (int)column.Get(after), $"parity at L{level}");
                            continue;
                        }

                        Assert.IsTrue(column.Get(after) >= column.Get(before), $"{archetype} {column.Name} L{level}: {column.Get(after)} is below {column.Get(before)}");

                        if (column.Get(after) > column.Get(before))
                            raised++;
                    }

                    Assert.AreEqual(before.SpellTier, after.SpellTier, $"{archetype} SpellTier L{level}");
                    Assert.AreEqual(before.KillXp, after.KillXp, $"{archetype} KillXp L{level}");
                    Assert.AreEqual(before.DamageVariance, after.DamageVariance, $"{archetype} DamageVariance L{level}");
                }
            }

            Assert.IsTrue(raised > 5000, "the climb really raised something: " + raised);
        }

        [TestMethod]
        public void Nothing_above_the_latest_retail_end_moves()
        {
            Assert.AreEqual(316, MuleLevelCurve.LatestRetailEnd);

            foreach (var archetype in Enum.GetValues<MuleArchetype>())
            {
                for (var level = MuleLevelCurve.LatestRetailEnd + 1; level <= Ceiling; level++)
                    Assert.AreEqual(MuleLevelCurve.UnclimbedRow(archetype, level), MuleLevelCurve.UnshapedRow(archetype, level), $"{archetype} L{level}");
            }

            for (var level = MuleLevelCurve.LatestRetailEnd; level <= Ceiling; level++)
                Assert.AreEqual(OldFloor(level), MuleSpellDamage.CastsFloor(level), 1e-9, $"casts floor L{level}");
        }

        /// <summary>The casts floor as it was: the running maximum of the unclimbed Caster health over the casts-to-kill ceiling.</summary>
        private static double OldFloor(int level)
        {
            var floor = 0.0;

            for (var l = 1; l <= level; l++)
                floor = Math.Max(floor, MuleLevelCurve.UnclimbedRow(MuleArchetype.Caster, l).MaxHealth / MuleBalance.CastsToKillCeiling(l));

            return floor;
        }

        /// <summary>
        /// The total of one cast before the climb (MuleSpellDamage as of master f777494c4, over the unclimbed rows): the larger of the tier's
        /// own bolt and the target. The literal test above pins it against that build.
        /// </summary>
        private static double OldTotal(double[] means, int level, bool hybrid, double floor = double.PositiveInfinity)
        {
            var tier = MuleLevelCurve.UnclimbedRow(MuleArchetype.Caster, level).SpellTier;
            var start = MuleSpellDamage.TierStart(tier);
            double Focus(int l) => 1.0 + MuleLevelCurve.UnclimbedRow(MuleArchetype.Caster, l).Focus * PerPoint;
            double Damage(int l) => MuleLevelCurve.UnclimbedRow(MuleArchetype.Caster, l).DamageVal;
            var anchor = means[tier - 1] * Focus(start);
            double target;

            if (tier == 8)
                target = anchor * Damage(level) / Damage(start);
            else
            {
                var next = MuleSpellDamage.TierStart(tier + 1);
                var weight = Math.Max(0.0, Math.Min(1.0, (Damage(level) - Damage(start)) / (Damage(next) - Damage(start))));
                target = anchor + (means[tier] * Focus(next) - anchor) * weight;
            }

            target = Math.Max(target * (hybrid ? MuleBalance.HybridSpellFactor : 1.0), Math.Min(floor, OldFloor(level)));

            return Math.Max(means[tier - 1] * Focus(level), target);
        }

        private static double NewTotal(List<SpellId> ladder, double[] means, int level, bool hybrid)
        {
            var tier = MuleLevelCurve.Row(MuleArchetype.Caster, level).SpellTier;

            return means[tier - 1] * MuleSpellDamage.FocusMod(level, PerPoint) * MuleSpellDamage.Multiplier((int)ladder[tier - 1], level, PerPoint, hybrid);
        }

        [TestMethod]
        public void No_spell_total_is_below_the_old_one_at_any_level_for_a_pure_caster_or_a_hybrid()
        {
            foreach (var (ladder, means) in new[] { (SpellLevelProgression.FlameBolt, RealisticFlame), (SpellLevelProgression.FrostBolt, VolleyLike) })
            {
                foreach (var hybrid in new[] { false, true })
                {
                    var previous = 0.0;

                    for (var level = 1; level <= Ceiling; level++)
                    {
                        // the balance shape holds the Caster row's health under the curve from 162 to 245 (MuleBalanceShapeTests), and the
                        // casts floor follows that health: there the old total takes a floor no higher than today's
                        var before = level >= 162 && level <= 245 ? OldTotal(means, level, hybrid, MuleSpellDamage.CastsFloor(level)) : OldTotal(means, level, hybrid);
                        var after = NewTotal(ladder, means, level, hybrid);

                        Assert.IsTrue(after >= before - 1e-9, $"level {level} (hybrid {hybrid}, first bolt {means[0]}): {after:0.###} is below {before:0.###}");

                        if (level > MuleLevelCurve.LatestRetailEnd)
                            Assert.AreEqual(before, after, before * 1e-12, $"level {level} (hybrid {hybrid}, first bolt {means[0]}): nothing above the retail data moves");
                        Assert.IsTrue(after >= previous - 1e-9 || MuleLevelCurve.Row(MuleArchetype.Caster, level).SpellTier != MuleLevelCurve.Row(MuleArchetype.Caster, level - 1).SpellTier,
                            $"level {level} (hybrid {hybrid}): the total fell from {previous:0.###} to {after:0.###}");
                        previous = after;
                    }
                }
            }
        }

        [TestMethod]
        public void A_pure_casters_floored_spell_no_longer_stands_still_from_level_166_to_236()
        {
            // the casts floor was the running maximum of the Caster row's health over the ceiling: its peak at 166 held the total flat to
            // about 236. The held stretch now climbs on a straight line to the next level that passes the peak.
            for (var level = 167; level <= 236; level++)
                Assert.IsTrue(MuleSpellDamage.CastsFloor(level) > MuleSpellDamage.CastsFloor(level - 1), $"the casts floor stands still at L{level}");

            Assert.AreEqual(OldFloor(166), OldFloor(230), 1e-9, "fixture: the old floor was flat across this stretch");
        }

        [TestMethod]
        public void A_flame_casters_total_is_not_constant_at_the_end_of_tiers_6_and_7()
        {
            // the climbed DamageVal passes the unclimbed damage of the next tier's first level before the tier ends; a blend weight measured
            // against that unclimbed value alone then sits at 1 and the total stands still (pure 116-125, hybrid 217-225)
            foreach (var (from, to) in new[] { (116, 125), (217, 225) })
            {
                foreach (var hybrid in new[] { false, true })
                {
                    var first = NewTotal(SpellLevelProgression.FlameBolt, RealisticFlame, from, hybrid);
                    var last = NewTotal(SpellLevelProgression.FlameBolt, RealisticFlame, to, hybrid);

                    Assert.IsTrue(last > first + 1e-9, $"hybrid {hybrid}: the total is {first:0.###} at L{from} and {last:0.###} at L{to}");
                }
            }
        }

        [TestMethod]
        public void ClimbHeld_climbs_a_held_peak_to_the_next_10b_plus_6_level_that_passes_it()
        {
            // a peak of 10 at level 4, then lower values; level 16 is the first 10b+6 level above it (30): 10 + 20 x (L - 4) / 12
            var raw = new double[21];
            raw[1] = 2; raw[2] = 4; raw[3] = 6; raw[4] = 10;
            for (var level = 5; level <= 20; level++)
                raw[level] = level < 16 ? 1 : 30;

            var climbed = MuleCurveClimb.ClimbHeld(raw, 20);

            Assert.AreEqual(6.0, climbed[3], 1e-12);
            Assert.AreEqual(10.0, climbed[4], 1e-12);
            Assert.AreEqual(15.0, climbed[7], 1e-12);
            Assert.AreEqual(20.0, climbed[10], 1e-12);
            Assert.AreEqual(30.0, climbed[16], 1e-12);
            Assert.AreEqual(10.0, MuleCurveClimb.ClimbHeld(raw, 15)[10], 1e-12, "no level up to 15 passes the peak: flat");
            Assert.AreEqual(2.0, raw[1], 1e-12, "the input is not modified");
        }

        // ---- no dead stretch ---------------------------------------------------------------------------------------------------

        [TestMethod]
        public void From_level_10_to_316_no_mule_stands_still()
        {
            foreach (var archetype in Enum.GetValues<MuleArchetype>())
            {
                var standing = 0;

                for (var level = 11; level <= MuleLevelCurve.LatestRetailEnd; level++)
                {
                    var before = MuleLevelCurve.Row(archetype, level - 1);
                    var after = MuleLevelCurve.Row(archetype, level);

                    standing = Attributes.All(n => ColumnNamed(n).Get(before) == ColumnNamed(n).Get(after)) ? standing + 1 : 0;

                    Assert.IsTrue(standing <= LongestAttributeStandstill, $"{archetype}: all six attributes unchanged for {standing} level-ups up to L{level}");
                    Assert.IsTrue(MuleCurveExtension.Columns.Any(c => c.Get(before) != c.Get(after)), $"{archetype}: nothing moved at all from L{level - 1} to L{level}");
                }
            }
        }
    }
}
