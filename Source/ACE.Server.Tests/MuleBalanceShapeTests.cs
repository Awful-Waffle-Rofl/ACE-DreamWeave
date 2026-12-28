using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity.Enum;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Factories.Tables;
using ACE.Server.Tests.ThreadDungeons;

namespace ACE.Server.Tests
{
    /// <summary>
    /// The balance shape (owner ruling 2026-12-23, <see cref="MuleBalance.ApplyShape"/>): Melee health and damage are never under the curve,
    /// Missile health and damage replace it (above level 300 the curve times one ratio each), and the Caster's health and magic skill are one
    /// straight line each from level 106.
    ///
    /// The curve without the shape is <see cref="MuleLevelCurve.UnshapedRow"/>, pinned by hashes computed at commit b13606164, before the
    /// balance shape existed, so a test comparing the shaped rows with that accessor cannot pass alone. The literal values are computed from
    /// the anchors by hand; the arithmetic is in the assert messages.
    ///
    /// Needs no PropertyManager key (the Focus key is a seam), no database and no dat file.
    /// </summary>
    [TestClass]
    public class MuleBalanceShapeTests
    {
        private const string TsvRepoPath = "Source/ACE.Server/Entity/AccountVault/mule-level-curve.tsv";
        private const double PerPoint = 0.0015;
        private const int Ceiling = 1445;
        private const int BlockSize = 100;

        // The first 16 hex digits of the SHA-256 of each table's rows at commit b13606164, one per block of 100 levels (1-100, 101-200 ...
        // 1401-1445). To recompute: check out b13606164; for each level of a block take MuleLevelCurve.Row there, join with tabs the values
        // Line() lists, end each line with "\n" and hash the UTF-8 text. Never paste the actual value of a failing run here.
        private static readonly Dictionary<MuleArchetype, string> BlockHashes = new Dictionary<MuleArchetype, string>
        {
            { MuleArchetype.Melee, "750832b81dea815b feac3f204169954d 78f1f842cbcc0ace 08de8564c8ad997c b37004512473adfa d3e478ef68292e19 dcfc28f2e0ea699e 50bdbd3df0a5c10a df0cca443f23a7cc bb66a5f960f3d8b0 df7c5b44052306ae 97e9d2dc50500e6a 4748cc6c091c32e6 f791f6a888b3ad4c 40fc13995c27fd46" },
            { MuleArchetype.Missile, "730d4e3e8d23365d ea8ed2bd7265197a 29bace49b1203efe db9edd66a3c90b87 4899ca4820cc9926 a04dfcb2793f3052 fd6a3c4f8930974d 6d835d1d037b3c6e 34b7bb768b8d8dde 7f65c019295b3853 73aadc9bc0970aef 2bebd62525e1d3eb 7eeb6d74179cf62c b7dbcbf66f284e9b 15275b1aca0c94ca" },
            { MuleArchetype.Caster, "dc2875754b3d31ef d45334da7d0b0da9 cbe0e32bc9f33cce 03ebb056c85beff1 a042444c757b66b9 c350313794c06501 30d6426ae942f665 2d3ca5c8f53b5df5 5da28025d33cb953 17f544a21c72490e 9c8d0864fe484e91 7da421521c9e1ebf 60d438a9fdde8af6 2b8cac1e08c13cfe 94431bd3b5055e60" },
        };

        [TestCleanup]
        public void Cleanup() => MuleSpellDamage.ResetSeams();

        private static string Line(MuleArchetype a, MuleCurveRow r) => string.Join("\t",
            new object[]
            {
                a, r.Level, r.Strength, r.Endurance, r.Coordination, r.Quickness, r.Focus, r.Self, r.Attack, r.MeleeDefense,
                r.MissileDefense, r.MagicDefense, r.MagicSkill, r.MaxHealth, r.ArmorLevel, r.DamageVal,
                r.DamageVariance.ToString("R", CultureInfo.InvariantCulture), r.SpellTier, r.KillXp,
            }.Select(v => Convert.ToString(v, CultureInfo.InvariantCulture)));

        private static MuleCurveRow Row(MuleArchetype a, int level) => MuleLevelCurve.Row(a, level);

        private static MuleCurveRow Before(MuleArchetype a, int level) => MuleLevelCurve.UnshapedRow(a, level);

        [TestMethod]
        public void The_unshaped_tables_are_exactly_the_tables_from_before_the_shape()
        {
            foreach (var archetype in MuleArchetypeExtensions.TableArchetypes)
            {
                var expected = BlockHashes[archetype].Split(' ');
                Assert.AreEqual((Ceiling + BlockSize - 1) / BlockSize, expected.Length, archetype.ToString());

                for (var block = 0; block < expected.Length; block++)
                {
                    var from = block * BlockSize + 1;
                    var to = Math.Min(from + BlockSize - 1, Ceiling);
                    var text = string.Concat(Enumerable.Range(from, to - from + 1).Select(l => Line(archetype, Before(archetype, l)) + "\n"));
                    var actual = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).Substring(0, 16).ToLowerInvariant();

                    Assert.AreEqual(expected[block], actual, $"{archetype} levels {from}-{to}: the unshaped curve moved");
                }
            }
        }

        // ---- the invariants ----------------------------------------------------------------------------------------------------

        [TestMethod]
        public void Melee_is_never_under_the_curve_and_is_the_curve_below_75_and_from_300()
        {
            for (var level = 1; level <= Ceiling; level++)
            {
                var (now, before) = (Row(MuleArchetype.Melee, level), Before(MuleArchetype.Melee, level));

                Assert.IsTrue(now.MaxHealth >= before.MaxHealth, $"L{level}: MaxHealth {now.MaxHealth} under {before.MaxHealth}");
                Assert.IsTrue(now.DamageVal >= before.DamageVal, $"L{level}: DamageVal {now.DamageVal} under {before.DamageVal}");
                Assert.AreEqual(before with { MaxHealth = now.MaxHealth, DamageVal = now.DamageVal }, now, $"L{level}: only health and damage are shaped");

                if (level < 75 || level >= 300)
                    Assert.AreEqual(before, now, $"L{level}: outside the shape");
            }
        }

        [TestMethod]
        public void Missile_damage_is_never_under_the_curve_and_past_300_both_columns_are_the_curve_times_one_ratio()
        {
            for (var level = 1; level <= Ceiling; level++)
            {
                var (now, before) = (Row(MuleArchetype.Missile, level), Before(MuleArchetype.Missile, level));

                Assert.IsTrue(now.DamageVal >= before.DamageVal, $"L{level}: DamageVal {now.DamageVal} under {before.DamageVal}");
                Assert.AreEqual(before with { MaxHealth = now.MaxHealth, DamageVal = now.DamageVal }, now, $"L{level}: only health and damage are shaped");

                if (level < 75)
                    Assert.AreEqual(before, now, $"L{level}: below the shape");

                if (level > 300)
                {
                    // 33597 and 610 are the curve's own health and damage at level 300, 16500 and 1450 the shape's
                    Assert.AreEqual(before.MaxHealth * 16500.0 / 33597, now.MaxHealth, 0.500001, $"L{level}: health");
                    Assert.AreEqual(before.DamageVal * 1450.0 / 610, now.DamageVal, 0.500001, $"L{level}: damage");
                }
            }

            Assert.AreEqual(33597, Before(MuleArchetype.Missile, 300).MaxHealth);
            Assert.AreEqual(610, Before(MuleArchetype.Missile, 300).DamageVal);
        }

        [TestMethod]
        public void The_Caster_table_differs_only_in_health_and_magic_skill_between_106_and_276()
        {
            var lowerHealth = new List<int>();
            var lowerSkill = new List<int>();

            for (var level = 1; level <= Ceiling; level++)
            {
                var (now, before) = (Row(MuleArchetype.Caster, level), Before(MuleArchetype.Caster, level));

                Assert.AreEqual(before with { MaxHealth = now.MaxHealth, MagicSkill = now.MagicSkill }, now, $"L{level}: only health and magic skill are shaped");

                if (level <= 106 || level >= 276)
                    Assert.AreEqual(before, now, $"L{level}: outside the shape");

                if (now.MaxHealth < before.MaxHealth)
                    lowerHealth.Add(level);

                if (now.MagicSkill < before.MagicSkill)
                    lowerSkill.Add(level);
            }

            // where the curve jumped, the line is under it: casters and hybrids are weaker there (accepted by the owner)
            CollectionAssert.AreEqual(Enumerable.Range(162, 245 - 162 + 1).ToArray(), lowerHealth.ToArray(), "health: " + string.Join(",", lowerHealth));
            CollectionAssert.AreEqual(Enumerable.Range(159, 275 - 159 + 1).ToArray(), lowerSkill.ToArray(), "magic skill: " + string.Join(",", lowerSkill));
        }

        [TestMethod]
        public void No_shaped_column_falls_as_the_level_rises()
        {
            var columns = new (MuleArchetype Archetype, string Name, Func<MuleCurveRow, int> Get)[]
            {
                (MuleArchetype.Melee, "MaxHealth", r => r.MaxHealth), (MuleArchetype.Melee, "DamageVal", r => r.DamageVal),
                (MuleArchetype.Missile, "MaxHealth", r => r.MaxHealth), (MuleArchetype.Missile, "DamageVal", r => r.DamageVal),
                (MuleArchetype.Caster, "MaxHealth", r => r.MaxHealth), (MuleArchetype.Caster, "MagicSkill", r => r.MagicSkill),
                (MuleArchetype.MeleeCaster, "MaxHealth", r => r.MaxHealth), (MuleArchetype.MeleeCaster, "MagicSkill", r => r.MagicSkill),
                (MuleArchetype.MissileCaster, "MaxHealth", r => r.MaxHealth), (MuleArchetype.MissileCaster, "MagicSkill", r => r.MagicSkill),
            };

            foreach (var (archetype, name, get) in columns)
            {
                for (var level = 2; level <= Ceiling; level++)
                {
                    var (previous, now) = (get(Row(archetype, level - 1)), get(Row(archetype, level)));

                    Assert.IsTrue(now >= previous, $"{archetype} L{level}: {name} {previous} to {now}");
                }
            }
        }

        [TestMethod]
        public void A_hybrid_swings_and_shoots_on_the_unshaped_physical_row_and_Missile_Attack_parity_holds()
        {
            for (var level = 1; level <= Ceiling; level++)
            {
                Assert.AreEqual(Before(MuleArchetype.Melee, level), MuleLevelCurve.PhysicalRow(MuleArchetype.MeleeCaster, level), $"MeleeCaster L{level}");
                Assert.AreEqual(Before(MuleArchetype.Missile, level), MuleLevelCurve.PhysicalRow(MuleArchetype.MissileCaster, level), $"MissileCaster L{level}");

                var parity = Math.Max(1, MuleLevelCurve.MissileDefenseRef(level) + MuleLevelCurve.MeleeMargin(level));

                Assert.AreEqual(parity, Row(MuleArchetype.Missile, level).Attack, $"parity L{level}");
            }
        }

        [TestMethod]
        public void No_spell_total_falls_between_levels_100_and_300_on_the_shaped_health()
        {
            double[] flame = { 23, 39, 63, 79, 102, 126, 152, 173 };
            double[] volley = { 9, 16, 25, 31, 41, 50, 61, 70 };
            MuleSpellDamage.PerFocusPoint = () => PerPoint;
            MuleSpellDamage.MeanOf = id =>
            {
                var ladder = SpellLevelProgression.GetSpellLevels((SpellId)id);

                if (ladder == null)
                    return null;

                var index = ladder.IndexOf((SpellId)id);

                if (ReferenceEquals(ladder, SpellLevelProgression.FlameBolt))
                    return flame[index];

                return ReferenceEquals(ladder, SpellLevelProgression.FrostBolt) ? volley[index] : (double?)null;
            };

            foreach (var (ladder, means) in new[] { (SpellLevelProgression.FlameBolt, flame), (SpellLevelProgression.FrostBolt, volley) })
            {
                foreach (var hybrid in new[] { false, true })
                {
                    var previous = 0.0;

                    for (var level = 100; level <= 300; level++)
                    {
                        // tier changes included: no exemption where the bolt swaps
                        var tier = Row(MuleArchetype.Caster, level).SpellTier;
                        var total = means[tier - 1] * MuleSpellDamage.FocusMod(level, PerPoint) * MuleSpellDamage.Multiplier((int)ladder[tier - 1], level, PerPoint, hybrid);

                        Assert.IsTrue(total >= previous - 1e-9, $"level {level} (hybrid {hybrid}, first bolt {means[0]}): {total:0.###} fell below {previous:0.###}");
                        previous = total;
                    }
                }
            }
        }

        // ---- literal values, from the anchors ----------------------------------------------------------------------------------

        [TestMethod]
        public void Each_shaped_column_holds_its_hand_computed_values()
        {
            MuleCurveRow Melee(int level) => Row(MuleArchetype.Melee, level);
            MuleCurveRow Missile(int level) => Row(MuleArchetype.Missile, level);
            MuleCurveRow Caster(int level) => Row(MuleArchetype.Caster, level);

            Assert.AreEqual(1700, Melee(110).MaxHealth, "700 + 2500 x 10/25");
            Assert.AreEqual(5120, Melee(140).MaxHealth, "3200 + 3200 x 15/25");
            Assert.AreEqual(9800, Melee(190).MaxHealth, "8600 + 2000 x 15/25");
            Assert.AreEqual(19871, Melee(240).MaxHealth, "19300 + 2000 x 4/14 = 19871.43");
            Assert.AreEqual(21738, Melee(260).MaxHealth, "21300 + 700 x 10/16 = 21737.5");

            Assert.AreEqual(139, Melee(110).DamageVal, "95 + 110 x 10/25");
            Assert.AreEqual(279, Melee(140).DamageVal, "205 + 123 x 15/25 = 278.8");
            Assert.AreEqual(418, Melee(190).DamageVal, "385 + 55 x 15/25");
            Assert.AreEqual(719, Melee(240).DamageVal, "700 + 65 x 4/14 = 718.57");
            Assert.AreEqual(795, Melee(260).DamageVal, "765 + 75 x 10/25");

            Assert.AreEqual(580, Missile(110).MaxHealth, "400 + 450 x 10/25");
            Assert.AreEqual(1330, Missile(140).MaxHealth, "850 + 800 x 15/25");
            Assert.AreEqual(4220, Missile(190).MaxHealth, "3050 + 1950 x 15/25");
            Assert.AreEqual(9080, Missile(240).MaxHealth, "7400 + 2800 x 15/25");
            Assert.AreEqual(11440, Missile(260).MaxHealth, "10200 + 3100 x 10/25");

            Assert.AreEqual(282, Missile(110).DamageVal, "190 + 230 x 10/25");
            Assert.AreEqual(552, Missile(140).DamageVal, "420 + 220 x 15/25");
            Assert.AreEqual(875, Missile(190).DamageVal, "800 + 125 x 15/25");
            Assert.AreEqual(1314, Missile(240).DamageVal, "1237 + 128 x 15/25 = 1313.8");
            Assert.AreEqual(1386, Missile(260).DamageVal, "1365 + 53 x 10/25 = 1386.2");

            Assert.AreEqual(990, Caster(110).MaxHealth, "720 + 9434 x 4/140 = 989.54");
            Assert.AreEqual(3011, Caster(140).MaxHealth, "720 + 9434 x 34/140 = 3011.11");
            Assert.AreEqual(4763, Caster(166).MaxHealth, "720 + 9434 x 60/140 = 4763.14");
            Assert.AreEqual(7054, Caster(200).MaxHealth, "720 + 9434 x 94/140 = 7054.26");
            Assert.AreEqual(9750, Caster(240).MaxHealth, "720 + 9434 x 134/140 = 9749.69");

            Assert.AreEqual(332, Caster(110).MagicSkill, "325 + 310 x 4/170 = 332.29");
            Assert.AreEqual(387, Caster(140).MagicSkill, "325 + 310 x 34/170");
            Assert.AreEqual(434, Caster(166).MagicSkill, "325 + 310 x 60/170 = 434.41");
            Assert.AreEqual(496, Caster(200).MagicSkill, "325 + 310 x 94/170 = 496.41");
            Assert.AreEqual(606, Caster(260).MagicSkill, "325 + 310 x 154/170 = 605.82");
        }

        [TestMethod]
        public void The_Missile_tail_past_300_is_the_curve_times_the_ratio_the_shape_ends_at()
        {
            // the curve's own values at 301, 400 and 1445 are (33763, 613), (68022, 1235) and (189415181, 3438986)
            foreach (var (level, health, damage) in new[] { (301, 16582, 1457), (400, 33407, 2936), (1445, 93024689, 8174639) })
            {
                var row = Row(MuleArchetype.Missile, level);

                Assert.AreEqual(health, row.MaxHealth, $"L{level}: x 16500/33597");
                Assert.AreEqual(damage, row.DamageVal, $"L{level}: x 1450/610");
            }
        }

        [TestMethod]
        public void The_casts_floor_climbs_in_a_straight_line_over_the_shaped_health_from_150_to_226()
        {
            // the floor is the Caster health over the casts-to-kill ceiling. At level 150 that is 3685 / 14.3 = 257.69; the shaped health falls
            // behind the rising ceiling after it, and the next 10b+6 level whose value passes the peak is 226, at 8806 / 32 = 275.19
            const double peak = 3685 / 14.3;
            const double next = 8806 / 32.0;

            Assert.AreEqual(3685, Row(MuleArchetype.Caster, 150).MaxHealth);
            Assert.AreEqual(8806, Row(MuleArchetype.Caster, 226).MaxHealth);
            Assert.AreEqual(peak, MuleSpellDamage.CastsFloor(150), 1e-9);
            Assert.AreEqual(peak + (next - peak) * 25 / 76, MuleSpellDamage.CastsFloor(175), 1e-9, "263.45");
            Assert.AreEqual(peak + (next - peak) * 50 / 76, MuleSpellDamage.CastsFloor(200), 1e-9, "269.20");
            Assert.AreEqual(next, MuleSpellDamage.CastsFloor(226), 1e-9);
        }

        // ---- loading -----------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void A_load_without_the_climb_leaves_the_shape_out_too()
        {
            var tables = MuleLevelCurve.Load(PooledLootSourceText.ReadRaw(TsvRepoPath), climb: false);

            foreach (var archetype in MuleArchetypeExtensions.TableArchetypes)
                Assert.AreEqual(MuleLevelCurve.UnclimbedRow(archetype, 150), tables[archetype][149], archetype.ToString());
        }

        // ---- the shape itself, on hand-built rows ------------------------------------------------------------------------------

        private static MuleCurveRow[] Healths(params int[] health) =>
            health.Select((h, i) => new MuleCurveRow { Level = i + 1, MaxHealth = h, DamageVal = 10 }).ToArray();

        private static int[] Apply(MuleCurveRow[] rows, MuleBalance.ShapeJoin join, params MuleBalance.Anchor[] anchors) =>
            MuleBalance.ApplyShape(rows, MuleArchetype.Missile, new MuleBalance.Shape(MuleBalance.ShapedColumn.MaxHealth, join, anchors))
                .Select(r => r.MaxHealth).ToArray();

        [TestMethod]
        public void Each_join_does_what_it_says_and_leaves_the_input_alone()
        {
            var rows = Healths(100, 100, 500, 500, 600, 1000);
            var anchors = new MuleBalance.Anchor[] { new(1, 100), new(3, 500), new(5, 600) };

            CollectionAssert.AreEqual(new[] { 100, 300, 500, 550, 600, 1000 }, Apply(rows, MuleBalance.ShapeJoin.Floor, anchors), "the higher of the row and the line");
            CollectionAssert.AreEqual(new[] { 100, 300, 500, 550, 600, 1000 }, Apply(rows, MuleBalance.ShapeJoin.Replace, anchors), "the line");
            CollectionAssert.AreEqual(new[] { 100, 100, 500, 500, 600, 1000 }, rows.Select(r => r.MaxHealth).ToArray(), "the input");

            // a line under the row: Floor keeps the row, Replace takes the line
            var under = new MuleBalance.Anchor[] { new(1, 100), new(5, 600) };
            CollectionAssert.AreEqual(new[] { 100, 225, 500, 500, 600, 1000 }, Apply(rows, MuleBalance.ShapeJoin.Floor, under));
            CollectionAssert.AreEqual(new[] { 100, 225, 350, 475, 600, 1000 }, Apply(rows, MuleBalance.ShapeJoin.Replace, under));

            // the last anchor off the curve: past it the row is scaled by 300 / 600
            CollectionAssert.AreEqual(new[] { 100, 150, 200, 250, 300, 500 },
                Apply(rows, MuleBalance.ShapeJoin.ReplaceAndScaleAbove, new MuleBalance.Anchor(1, 100), new MuleBalance.Anchor(5, 300)));
        }

        [TestMethod]
        public void A_shape_that_does_not_fit_the_curve_is_refused_and_names_its_table_and_column()
        {
            var rows = Healths(100, 100, 500, 500, 600);

            void Refused(string why, MuleBalance.ShapeJoin join, params MuleBalance.Anchor[] anchors)
            {
                var thrown = Assert.ThrowsExactly<InvalidOperationException>(() => Apply(rows, join, anchors), why);

                StringAssert.Contains(thrown.Message, "the Missile MaxHealth shape", why);
            }

            foreach (var join in Enum.GetValues<MuleBalance.ShapeJoin>())
            {
                Refused("one anchor", join, new MuleBalance.Anchor(1, 100));
                Refused("levels not ascending", join, new(1, 100), new(3, 500), new(3, 500), new(5, 600));
                Refused("values falling", join, new(1, 100), new(2, 700), new(5, 600));
                Refused("the first end is off the curve", join, new(1, 101), new(5, 600));
                Refused("past the table", join, new(1, 100), new(6, 600));
            }

            Refused("the last end is off the curve", MuleBalance.ShapeJoin.Floor, new(1, 100), new(5, 599));
            Refused("the last end is off the curve", MuleBalance.ShapeJoin.Replace, new(1, 100), new(5, 599));
        }
    }
}
