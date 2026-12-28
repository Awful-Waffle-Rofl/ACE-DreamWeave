using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

using ACE.Server.Entity.AccountVault;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Pins the Threads extension of the mule level curve (owner ruling 2026-12-19: past the last retail data every column follows the
    /// Threads stat curve for its axis). The measured rows are the committed TSV (<see cref="MuleLevelCurve.Parse"/>); the loaded curve
    /// (<see cref="MuleLevelCurve.Row"/>) is those rows with every extended column recomputed above its '#@retail-end' level by
    /// <see cref="MuleCurveExtension"/>, which reads <see cref="DungeonStatCurve"/> (and makes MaxHealth follow DamageVal) and copies no
    /// number from them. The tests of the extension's own rules read <see cref="MuleLevelCurve.UnclimbedRow"/>, the curve before the climb
    /// layer (<see cref="MuleCurveClimb"/>, pinned in MuleCurveClimbTests); the rest read <see cref="MuleLevelCurve.Row"/>, or
    /// <see cref="MuleLevelCurve.UnshapedRow"/> where the balance shape (MuleBalanceShapeTests) would sit on the column under test.
    ///
    /// Needs no PropertyManager key, no database and no dat file.
    /// </summary>
    [TestClass]
    public class MuleCurveExtensionTests
    {
        private const string TsvRepoPath = "Source/ACE.Server/Entity/AccountVault/mule-level-curve.tsv";
        private const string ExtensionRepoPath = "Source/ACE.Server/Entity/AccountVault/MuleCurveExtension.cs";
        private const int Ceiling = 1445;

        private static readonly MuleArchetype[] Tables = MuleArchetypeExtensions.TableArchetypes;

        private static readonly Lazy<string> TsvLazy = new Lazy<string>(() => PooledLootSourceText.ReadRaw(TsvRepoPath));
        private static readonly Lazy<Dictionary<MuleArchetype, MuleCurveRow[]>> RawLazy = new Lazy<Dictionary<MuleArchetype, MuleCurveRow[]>>(() => MuleLevelCurve.Parse(TsvLazy.Value));
        private static readonly Lazy<Dictionary<MuleArchetype, Dictionary<string, int>>> EndsLazy =
            new Lazy<Dictionary<MuleArchetype, Dictionary<string, int>>>(() => MuleCurveExtension.ParseRetailEnds(TsvLazy.Value));

        /// <summary>The measured rows of the committed TSV, before the extension. Read-only: no test writes into them.</summary>
        private static Dictionary<MuleArchetype, MuleCurveRow[]> Raw => RawLazy.Value;

        /// <summary>Every '#@retail-end' entry, KillXp (Missile only) included.</summary>
        private static Dictionary<MuleArchetype, Dictionary<string, int>> AllEnds => EndsLazy.Value;

        /// <summary>The retail ends of the Threads-extended columns only (KillXp, Missile's, is tested on its own).</summary>
        private static Dictionary<MuleArchetype, Dictionary<string, int>> Ends =>
            AllEnds.ToDictionary(kv => kv.Key, kv => kv.Value.Where(e => e.Key != MuleCurveExtension.KillXpName).ToDictionary(e => e.Key, e => e.Value));

        private static MuleCurveExtension.Column ColumnNamed(string name) => MuleCurveExtension.Columns.Single(c => c.Name == name);

        private static readonly MuleCurveExtension.Dials D = MuleCurveExtension.Dials.Default;

        /// <summary>The Threads curve's growth for an axis between two levels, read through the Threads code with the default dials.</summary>
        private static double ThreadsRatio(DungeonStatAxis axis, int from, int to) =>
            DungeonStatCurve.Ratio(axis, from, to, D.DefenseRate, D.MagicDefenseRate, D.DamageRate, from, D.WeaponAttackRate, D.MeleeDefenseRate);

        /// <summary>G: the latest retail end of a column across the archetypes, and the archetype that holds it (the bridge's reference), read from the data.</summary>
        private static int LatestEndOf(string column, out MuleArchetype reference)
        {
            var latest = Tables.Where(t => Ends[t].ContainsKey(column)).Max(t => Ends[t][column]);
            reference = Tables.First(t => Ends[t].TryGetValue(column, out var e) && e == latest);
            return latest;
        }

        /// <summary>
        /// What the extension must produce for one archetype's column at every level (index = level), computed here from the measured rows,
        /// independently of MuleCurveExtension.Extend: measured to the archetype's own end E, the reference archetype's own growth
        /// (value(E) x Ref(L) / Ref(E), every column including the magic defense) from E to G, then Threads growth from the value at G.
        /// Both ceilings hold the grown value at max(anchor, ceiling).
        /// </summary>
        private static long[] ExpectedColumn(MuleArchetype archetype, string name)
        {
            var raw = Raw;
            var column = ColumnNamed(name);
            var end = Ends[archetype][name];
            var latest = LatestEndOf(name, out var reference);
            var ceiling = MuleCurveExtension.CeilingOf(column, D);
            var values = new long[Ceiling + 1];

            for (var level = 1; level <= end; level++)
                values[level] = column.Get(raw[archetype][level - 1]);

            var anchor = values[end];
            var atFrom = anchor;

            for (var level = end + 1; level <= Math.Min(latest, Ceiling); level++)
            {
                var readAt = level;
                var atEnd = column.Get(raw[reference][end - 1]);
                var bridged = anchor;

                if (anchor > 0 && atEnd > 0 && column.Get(raw[reference][readAt - 1]) > atEnd)
                {
                    bridged = (long)Math.Min(Math.Round((decimal)anchor * column.Get(raw[reference][readAt - 1]) / atEnd, MidpointRounding.AwayFromZero), int.MaxValue);

                    if (ceiling.HasValue)
                        bridged = Math.Min(bridged, Math.Max(anchor, ceiling.Value));

                    bridged = Math.Max(anchor, bridged);
                }

                values[level] = bridged;
                atFrom = bridged;
            }

            var from = Math.Max(end, Math.Min(latest, Ceiling));

            for (var level = from + 1; level <= Ceiling; level++)
            {
                var grown = (long)Math.Min(Math.Round(atFrom * ThreadsRatio(column.Axis.Value, from, level), MidpointRounding.AwayFromZero), int.MaxValue);

                if (ceiling.HasValue)
                    grown = Math.Min(grown, Math.Max(atFrom, ceiling.Value));

                values[level] = Math.Max(atFrom, grown);
            }

            return values;
        }

        /// <summary>The level MaxHealth's extension anchors at for an archetype: the later of MaxHealth's and DamageVal's retail ends.</summary>
        private static int HealthAnchor(MuleArchetype archetype) => Math.Max(Ends[archetype]["MaxHealth"], Ends[archetype]["DamageVal"]);

        // ---- the retail ends --------------------------------------------------------------------------------------------------

        [TestMethod]
        public void The_committed_table_names_a_retail_end_for_every_extended_column_of_every_archetype_that_has_data()
        {
            var ends = Ends;

            CollectionAssert.AreEquivalent(new[] { MuleArchetype.Missile }, AllEnds.Where(kv => kv.Value.ContainsKey(MuleCurveExtension.KillXpName)).Select(kv => kv.Key).ToList(), "only the Missile line carries KillXp");

            CollectionAssert.AreEquivalent(Tables.ToList(), ends.Keys.ToList());

            foreach (var archetype in Tables)
            {
                var expected = MuleCurveExtension.Columns.Select(c => c.Name).Where(n => archetype == MuleArchetype.Caster || n != "MagicSkill");

                // the Missile Attack is regenerated for parity at every level, so it has no retail end
                if (archetype == MuleArchetype.Missile)
                    expected = expected.Where(n => n != "Attack");

                CollectionAssert.AreEquivalent(expected.ToList(), ends[archetype].Keys.ToList(), archetype.ToString());

                foreach (var (column, end) in ends[archetype])
                    Assert.IsTrue(end >= 1 && end < Ceiling, $"{archetype} {column} retail end {end}");
            }
        }

        [TestMethod]
        public void The_retail_end_is_the_first_whole_level_after_the_midpoint_of_the_last_band_with_data()
        {
            // owner ruling 2026-12-19: "beyond where retail data exists". The last band with data is 311-320 (Melee), 191-200 (Missile) and
            // 291-300 (Caster), midpoints 315.5, 195.5, 295.5: the retail end is the level above (10b+6), where the interpolation has
            // reached the band value. The plateau of the running maximum (Missile MaxHealth 2840, Melee MaxHealth 22000) is measured data.
            var expected = new Dictionary<MuleArchetype, int> { { MuleArchetype.Melee, 316 }, { MuleArchetype.Missile, 196 }, { MuleArchetype.Caster, 296 } };

            foreach (var archetype in Tables)
            {
                foreach (var (column, end) in Ends[archetype])
                    Assert.AreEqual(expected[archetype], end, $"{archetype} {column}");
            }

            Assert.AreEqual(196, AllEnds[MuleArchetype.Missile][MuleCurveExtension.KillXpName]);
        }

        /// <summary>The value the loaded curve holds for <paramref name="extended"/>: the Missile row's MaxHealth carries the balance layer's factor on top of the extension (MuleBalance), every other cell is the extension's.</summary>
        private static long Balanced(MuleArchetype archetype, string column, int level, long extended) =>
            archetype == MuleArchetype.Missile && column == "MaxHealth" ? MuleBalance.Scaled((int)extended, MuleBalance.MissileHealthFactor(level)) : extended;

        [TestMethod]
        public void Measured_rows_are_never_lowered_and_no_extended_column_drops_below_the_retail_value_it_anchors_on()
        {
            var raw = Raw;
            var climbs = MuleCurveClimb.Parse(TsvLazy.Value);
            var covered = 0;

            foreach (var archetype in Tables)
            {
                foreach (var (name, end) in Ends[archetype])
                {
                    var column = ColumnNamed(name);
                    var retailMax = Enumerable.Range(1, end).Max(level => column.Get(raw[archetype][level - 1]));

                    for (var level = 1; level <= Ceiling; level++)
                    {
                        // UnshapedRow: the balance shape sits on top and lowers some columns on purpose (MuleBalanceShapeTests)
                        var loaded = column.Get(MuleLevelCurve.UnshapedRow(archetype, level));

                        if (level <= end)
                        {
                            var measured = Balanced(archetype, name, level, column.Get(raw[archetype][level - 1]));

                            Assert.IsTrue(loaded >= measured, $"{archetype} {name} L{level}: {loaded} fell below the measured {measured}");

                            if (InARun(climbs, archetype, name, level, end))
                                covered++;
                            else
                                Assert.AreEqual(measured, loaded, $"{archetype} {name} L{level} is measured");
                        }
                        else
                            Assert.IsTrue(loaded >= retailMax, $"{archetype} {name} L{level}: {loaded} fell below the retail value {retailMax}");
                    }
                }
            }

            Assert.IsTrue(covered > 1000, "fixture: the runs cover measured levels: " + covered);

            // the reviewer's case (F2): the Caster plateau of 635 is held, not lowered to the interpolated 629
            Assert.AreEqual(635, MuleLevelCurve.Row(MuleArchetype.Caster, 300).MagicSkill);
            Assert.AreEqual(22000, MuleLevelCurve.Row(MuleArchetype.Melee, 316).MaxHealth, "the measured plateau, not the interpolated 21717");
        }

        /// <summary>True when a '#@climb' run (the archetype's own, or one the bridge copies from the reference) can raise this measured level.</summary>
        private static bool InARun(Dictionary<MuleArchetype, Dictionary<string, MuleCurveClimb.Run[]>> climbs, MuleArchetype archetype, string column, int level, int end)
        {
            if (!climbs.TryGetValue(archetype, out var columns) || !columns.TryGetValue(column, out var runs))
                return false;

            // an open run has no end of its own: it can cover every measured level past its start
            return runs.Any(run => level > run.From && level < (run.To ?? Math.Max(end + 1, LatestEndOf(column, out _))));
        }

        [TestMethod]
        public void The_python_tool_and_the_C_sharp_loader_name_the_same_extended_columns()
        {
            var derive = PooledLootSourceText.ReadRaw("tools/mule-level-curve/derive.py");
            var m = Regex.Match(derive, @"THREADS_COLUMNS = \(([^)]*)\)", RegexOptions.Singleline);

            Assert.IsTrue(m.Success, "derive.py THREADS_COLUMNS");

            var python = Regex.Matches(m.Groups[1].Value, "\"([A-Za-z]+)\"").Select(x => x.Groups[1].Value).ToList();

            CollectionAssert.AreEqual(python, MuleCurveExtension.Columns.Select(c => c.Name).ToList(), "same names in the same order");
        }

        [TestMethod]
        public void ParseRetailEnds_reads_a_good_line_and_rejects_a_bad_one()
        {
            var ok = MuleCurveExtension.ParseRetailEnds("# x\n#@retail-end Melee Strength=315 MaxHealth=265\n#@retail-end Caster Self=165\n");
            Assert.AreEqual(315, ok[MuleArchetype.Melee]["Strength"]);
            Assert.AreEqual(265, ok[MuleArchetype.Melee]["MaxHealth"]);
            Assert.AreEqual(165, ok[MuleArchetype.Caster]["Self"]);
            Assert.AreEqual(196, MuleCurveExtension.ParseRetailEnds("#@retail-end Missile KillXp=196\n")[MuleArchetype.Missile]["KillXp"]);
            Assert.AreEqual(0, MuleCurveExtension.ParseRetailEnds("# no directive\n").Count, "a document without the lines extends nothing");

            foreach (var bad in new[]
            {
                "#@retail-end Wizard Strength=1",           // unknown archetype
                "#@retail-end MeleeCaster Strength=1",      // a hybrid has no table
                "#@retail-end Melee Wisdom=10",             // not an extended column
                "#@retail-end Melee Strength=0",            // not a level
                "#@retail-end Melee Strength=abc",
                "#@retail-end Melee Strength",
                "#@retail-end Melee Strength=5 Strength=6", // twice
                "#@retail-end Melee Strength=5\n#@retail-end Melee Self=5", // two lines for one archetype
            })
            {
                Assert.ThrowsExactly<FormatException>(() => MuleCurveExtension.ParseRetailEnds(bad), bad);
            }
        }

        // ---- the extension is the Threads curve -------------------------------------------------------------------------------

        [TestMethod]
        public void Grow_by_hand_a_strength_a_health_and_a_damage_pin()
        {
            // Strength: slope 0.00217 a level, no softening: 400 x e^(0.00217 x 100) = 496.94
            Assert.AreEqual(497L, MuleCurveExtension.Grow(ColumnNamed("Strength"), 400, 300, 400, D));

            // MaxHealth follows damage: 22000 x 1891 / 992 = 41938.31 (health grows by the same factor as damage)
            Assert.AreEqual(41938L, MuleCurveExtension.GrowHealth(22000, 992, 1891));
            Assert.AreEqual(22000L, MuleCurveExtension.GrowHealth(22000, 992, 992), "no damage growth, no health growth");
            Assert.AreEqual(int.MaxValue, (int)MuleCurveExtension.GrowHealth(2000000000, 1, 1000), "held at int.MaxValue");
            Assert.AreEqual(315, MuleCurveExtension.HealthAnchorLevel(265, 315), "the later of the two retail ends");
            Assert.AreEqual(315, MuleCurveExtension.HealthAnchorLevel(315, 265));

            // Damage: 992 at 315 grows at 0.75 of 0.01012 from its own retail end: 992 x e^(0.01012 x 0.75 x 85) = 1891.02
            Assert.AreEqual(1891L, MuleCurveExtension.Grow(ColumnNamed("DamageVal"), 992, 315, 400, D));

            // no growth at the anchor level, and a non-positive anchor stays put
            Assert.AreEqual(400L, MuleCurveExtension.Grow(ColumnNamed("Strength"), 400, 300, 300, D));
            Assert.AreEqual(0L, MuleCurveExtension.Grow(ColumnNamed("MagicSkill"), 0, 100, 900, D));
        }

        [TestMethod]
        public void Every_extended_column_equals_the_bridge_then_the_Threads_curve_growth_at_every_level()
        {
            var checkedCells = 0;

            foreach (var archetype in Tables)
            {
                foreach (var (name, end) in Ends[archetype])
                {
                    if (name == "MaxHealth")
                        continue;       // follows DamageVal: Health_follows_damage_..., below

                    var column = ColumnNamed(name);
                    var expected = ExpectedColumn(archetype, name);

                    for (var level = end + 1; level <= Ceiling; level++)
                    {
                        Assert.AreEqual(expected[level], column.Get(MuleLevelCurve.UnclimbedRow(archetype, level)), $"{archetype} {name} L{level} (end {end}, G {LatestEndOf(name, out _)})");
                        checkedCells++;
                    }
                }
            }

            Assert.IsTrue(checkedCells > 30000, "the loop really covered the tables: " + checkedCells);
        }

        [TestMethod]
        public void An_unsoftened_axis_follows_the_live_Threads_slope_so_a_changed_slope_would_fail_here()
        {
            // The attributes and armor take no softening: value = anchor x e^(Slope(axis) x levels). The slope is read from the Threads
            // class at test time, so if DungeonStatCurve's slope moves and the mule extension kept its own copy, this fails.

            foreach (var (name, axis) in new[]
            {
                ("Strength", DungeonStatAxis.Strength), ("Endurance", DungeonStatAxis.Endurance), ("Coordination", DungeonStatAxis.Coordination),
                ("Quickness", DungeonStatAxis.Quickness), ("Focus", DungeonStatAxis.Focus), ("Self", DungeonStatAxis.Self), ("ArmorLevel", DungeonStatAxis.Armor),
            })
            {
                var slope = DungeonStatCurve.Slope(axis);
                Assert.IsTrue(slope > 0.0, name);

                foreach (var archetype in Tables)
                {
                    // Threads growth starts at G, the latest retail end of the column (the bridge covers E to G): the value at G is the anchor
                    var end = LatestEndOf(name, out _);
                    var anchor = ColumnNamed(name).Get(MuleLevelCurve.Row(archetype, end));
                    var level = Math.Min(Ceiling, end + 250);

                    var expected = (int)Math.Round(anchor * Math.Exp(slope * (level - end)), MidpointRounding.AwayFromZero);
                    Assert.AreEqual(expected, ColumnNamed(name).Get(MuleLevelCurve.Row(archetype, level)), $"{archetype} {name} L{level}");
                }
            }
        }

        [TestMethod]
        public void The_dials_flow_through_a_different_dial_gives_a_different_curve()
        {
            var attack = ColumnNamed("Attack");
            var normal = MuleCurveExtension.Grow(attack, 850, 315, 900, D);
            var unsoftened = MuleCurveExtension.Grow(attack, 850, 315, 900, D with { WeaponAttackRate = 1.0 });
            var frozen = MuleCurveExtension.Grow(attack, 850, 315, 900, D with { WeaponAttackRate = 0.0 });

            Assert.IsTrue(unsoftened > normal, $"{unsoftened} > {normal}");
            Assert.IsTrue(normal > frozen, $"{normal} > {frozen}");

            Assert.ThrowsExactly<ArgumentException>(() => MuleCurveExtension.Grow(ColumnNamed("MaxHealth"), 1000, 200, 400, D), "MaxHealth has no axis of its own");
        }

        [TestMethod]
        public void The_extension_source_calls_the_Threads_curve_and_copies_none_of_its_numbers()
        {
            var text = PooledLootSourceText.Read(ExtensionRepoPath);

            StringAssert.Matches(text, new Regex(@"DungeonStatCurve\.Ratio\("));
            StringAssert.Matches(text, new Regex(@"DungeonStatCurve\.Scale\("));
            Assert.IsFalse(text.Contains("DungeonHealthCurve"), "MaxHealth follows DamageVal, not the Threads health curve");

            foreach (var dial in new[]
            {
                "DefaultDefenseCurveRateAbove375", "DefaultMagicDefenseCurveRateAbove300", "DefaultDamageCurveRateAbovePivot",
                "DefaultWeaponAttackCurveRateAbove400", "DefaultMeleeDefenseCurveRateAbove400", "DefaultMagicAttackSkillCap",
                "DefaultMissileDefenseSkillCap",
            })
            {
                StringAssert.Contains(text, "DungeonPopulationLimits." + dial, $"{dial} is read from the Threads defaults");
            }

            // no slope, anchor or rate literal of its own: every number in the code is a level, a count or a bound, never a fitted constant
            foreach (var literal in new[] { "0.00", "0.01", "0.5", "0.33", "0.19", "0.75", "890", "13100", "490", "720", "1.014" })
                Assert.IsFalse(text.Contains(literal), $"the extension source must not carry the literal {literal}");
        }

        // ---- shape: monotone, seamless, not flat ------------------------------------------------------------------------------

        [TestMethod]
        public void Every_column_never_decreases_past_each_archetypes_last_retail_level()
        {
            foreach (var archetype in Tables)
            {
                var last = Ends[archetype].Values.Min();

                for (var level = last + 1; level <= Ceiling; level++)
                {
                    var prev = MuleLevelCurve.Row(archetype, level - 1);
                    var r = MuleLevelCurve.Row(archetype, level);
                    var where = $"{archetype} {level - 1}->{level}";

                    foreach (var column in MuleCurveExtension.Columns)
                    {
                        // the Missile Attack is regenerated for parity from the extended defences: not monotonic by design
                        if (archetype == MuleArchetype.Missile && column.Name == "Attack")
                            continue;

                        Assert.IsTrue(column.Get(r) >= column.Get(prev), $"{column.Name} {where}");
                    }

                    Assert.IsTrue(r.KillXp >= prev.KillXp, "KillXp " + where);
                    Assert.IsTrue(r.SpellTier >= prev.SpellTier, "SpellTier " + where);
                    Assert.IsTrue(r.DamageVariance >= prev.DamageVariance, "DamageVariance " + where);
                }
            }
        }

        [TestMethod]
        public void There_is_no_step_at_the_retail_end_or_at_G_the_anchor_row_is_the_measured_row_and_each_next_step_is_one_level_of_the_growth_that_applies()
        {
            var raw = Raw;

            foreach (var archetype in Tables)
            {
                foreach (var (name, end) in Ends[archetype])
                {
                    if (name == "MaxHealth")
                        continue;       // its seam is the later of two retail ends: Health_follows_damage_..., below

                    var column = ColumnNamed(name);
                    var anchor = column.Get(raw[archetype][end - 1]);
                    var latest = LatestEndOf(name, out var reference);

                    // at and below the retail end the loaded row IS the measured row
                    for (var level = 1; level <= end; level++)
                        Assert.AreEqual(column.Get(raw[archetype][level - 1]), column.Get(MuleLevelCurve.UnclimbedRow(archetype, level)), $"{archetype} {name} L{level} is measured data");

                    // E -> E+1: one level of the reference's own growth when the bridge applies (E < G), else one Threads level
                    var growth = end < latest
                        ? column.Get(raw[reference][end]) / (double)Math.Max(1, column.Get(raw[reference][end - 1]))
                        : ThreadsRatio(column.Axis.Value, end, end + 1);
                    var step = column.Get(MuleLevelCurve.UnclimbedRow(archetype, end + 1)) - anchor;

                    Assert.IsTrue(step >= 0, $"{archetype} {name} seam step {step}");
                    Assert.IsTrue(step <= Math.Ceiling(anchor * (growth - 1.0)) + 1, $"{archetype} {name}: seam step {step} against one level of growth ({anchor} x {growth - 1.0:P2})");

                    // G -> G+1: one Threads level from the value at G, whichever way the archetype got there
                    if (latest < Ceiling)
                    {
                        var atG = column.Get(MuleLevelCurve.UnclimbedRow(archetype, latest));
                        var stepG = column.Get(MuleLevelCurve.UnclimbedRow(archetype, latest + 1)) - atG;
                        var threads = ThreadsRatio(column.Axis.Value, latest, latest + 1);

                        Assert.IsTrue(stepG >= 0 && stepG <= Math.Ceiling(atG * (threads - 1.0)) + 1, $"{archetype} {name}: step at G ({latest}) {stepG} against one Threads level ({atG} x {threads - 1.0:P2})");
                    }
                }
            }
        }

        [TestMethod]
        public void No_extended_column_ever_jumps_more_than_two_percent_of_its_value_in_one_level_past_G_and_the_bridge_never_outruns_the_reference()
        {
            foreach (var archetype in Tables)
            {
                foreach (var (name, end) in Ends[archetype])
                {
                    if (name == "MaxHealth")
                        continue;       // follows DamageVal (the bridge's growth is the reference's own, steep in places): pinned by the hits-to-kill test

                    var column = ColumnNamed(name);
                    var latest = LatestEndOf(name, out var reference);

                    for (var level = end + 1; level <= Ceiling; level++)
                    {
                        var before = column.Get(MuleLevelCurve.UnclimbedRow(archetype, level - 1));
                        var after = column.Get(MuleLevelCurve.UnclimbedRow(archetype, level));

                        if (level > latest)
                        {
                            Assert.IsTrue(after - before <= before * 0.02 + 1, $"{archetype} {name} {level - 1}->{level}: {before} -> {after}");
                        }
                        else
                        {
                            // inside the bridge a level may grow by what the reference's column grew that level, and no more
                            var refBefore = column.Get(MuleLevelCurve.UnclimbedRow(reference, level - 1));
                            var refAfter = column.Get(MuleLevelCurve.UnclimbedRow(reference, level));
                            Assert.IsTrue(after - before <= before * (refAfter / (double)Math.Max(1, refBefore) - 1.0) + 2, $"{archetype} {name} {level - 1}->{level}: {before} -> {after} against the reference {refBefore} -> {refAfter}");
                        }
                    }
                }
            }
        }

        [TestMethod]
        public void Columns_with_no_Threads_axis_keep_their_derive_rule_exactly_and_Missile_KillXp_is_the_one_that_follows_Melee()
        {
            var raw = Raw;

            foreach (var archetype in Tables)
            {
                for (var level = 1; level <= Ceiling; level++)
                {
                    var measured = raw[archetype][level - 1];
                    var loaded = MuleLevelCurve.Row(archetype, level);

                    if (archetype != MuleArchetype.Missile)
                        Assert.AreEqual(measured.KillXp, loaded.KillXp, $"{archetype} KillXp L{level}");
                    else if (level <= AllEnds[archetype][MuleCurveExtension.KillXpName])
                        Assert.AreEqual(measured.KillXp, loaded.KillXp, $"{archetype} KillXp L{level} is measured");
                    Assert.AreEqual(measured.DamageVariance, loaded.DamageVariance, $"{archetype} DamageVariance L{level}");
                    Assert.AreEqual(measured.SpellTier, loaded.SpellTier, $"{archetype} SpellTier L{level}");
                    Assert.IsTrue(loaded.SpellTier <= 8, $"{archetype} SpellTier L{level} stays capped at 8");
                }
            }
        }

        [TestMethod]
        public void The_Missile_tail_is_no_longer_flat_Damage_and_MaxHealth_at_300_exceed_200_and_keep_rising()
        {
            var at200 = MuleLevelCurve.Row(MuleArchetype.Missile, 200);
            var at250 = MuleLevelCurve.Row(MuleArchetype.Missile, 250);
            var at300 = MuleLevelCurve.Row(MuleArchetype.Missile, 300);

            Assert.IsTrue(at200.DamageVal < at250.DamageVal && at250.DamageVal < at300.DamageVal, $"{at200.DamageVal} {at250.DamageVal} {at300.DamageVal}");
            Assert.IsTrue(at200.MaxHealth < at250.MaxHealth && at250.MaxHealth < at300.MaxHealth, $"{at200.MaxHealth} {at250.MaxHealth} {at300.MaxHealth}");
            Assert.IsTrue(MuleLevelCurve.Row(MuleArchetype.Missile, 1000).MaxHealth > at300.MaxHealth);
            Assert.IsTrue(MuleLevelCurve.Row(MuleArchetype.Melee, 1000).MaxHealth > MuleLevelCurve.Row(MuleArchetype.Melee, 300).MaxHealth, "Melee health no longer sits at 22000");
        }

        // ---- the Threads caps -------------------------------------------------------------------------------------------------

        [TestMethod]
        public void The_Threads_ceilings_hold_the_extension_without_lowering_retail_data()
        {
            var raw = Raw;

            // magic attack: the Caster's retail 635 already exceeds the 490 cap, so the extension holds it there (never falls to 490, never rises)
            var magicEnd = Ends[MuleArchetype.Caster]["MagicSkill"];
            var retailMagic = raw[MuleArchetype.Caster][magicEnd - 1].MagicSkill;
            Assert.IsTrue(retailMagic > D.MagicAttackCap, "fixture: the retail value is above the Threads cap");

            for (var level = magicEnd; level <= Ceiling; level++)
                Assert.AreEqual(retailMagic, MuleLevelCurve.Row(MuleArchetype.Caster, level).MagicSkill, $"Caster MagicSkill L{level}");

            // Melee and Missile carry no magic skill at all
            Assert.AreEqual(0, MuleLevelCurve.Row(MuleArchetype.Melee, Ceiling).MagicSkill);
            Assert.AreEqual(0, MuleLevelCurve.Row(MuleArchetype.Missile, Ceiling).MagicSkill);

            // missile defense: held at max(anchor, 720) in every table
            foreach (var archetype in Tables)
            {
                var end = Ends[archetype]["MissileDefense"];
                var cap = Math.Max(raw[archetype][end - 1].MissileDefense, (int)D.MissileDefenseCap);

                for (var level = end; level <= Ceiling; level++)
                    Assert.IsTrue(MuleLevelCurve.Row(archetype, level).MissileDefense <= cap, $"{archetype} MissileDefense L{level}");

                Assert.AreEqual(cap, MuleLevelCurve.Row(archetype, Ceiling).MissileDefense, $"{archetype} reaches its ceiling by the table's last level");
            }
        }

        [TestMethod]
        public void Magic_defense_follows_the_reference_to_G_then_stays_frozen_like_the_Thread_default()
        {
            Assert.AreEqual(0.0, D.MagicDefenseRate, "fixture: the Threads default freezes magic defense above 300");

            // "follow the melee growth until 316": the freeze applies only past G, so the bridge still grows between 300 and G
            var g = LatestEndOf("MagicDefense", out _);
            Assert.AreEqual(316, g);

            foreach (var archetype in Tables)
            {
                var atG = MuleLevelCurve.Row(archetype, g).MagicDefense;

                for (var level = g; level <= Ceiling; level++)
                    Assert.AreEqual(atG, MuleLevelCurve.Row(archetype, level).MagicDefense, $"{archetype} MagicDefense L{level}");
            }

            foreach (var archetype in new[] { MuleArchetype.Missile, MuleArchetype.Caster })
                Assert.IsTrue(MuleLevelCurve.Row(archetype, g).MagicDefense > MuleLevelCurve.Row(archetype, 300).MagicDefense, $"{archetype} still follows Melee between 300 and {g}");
        }

        [TestMethod]
        public void Health_keeps_growing_past_the_run_ceiling_and_no_column_overflows()
        {
            // not clamped at the Thread run ceiling (500): it keeps growing through 500..1000, with damage
            Assert.IsTrue(MuleLevelCurve.Row(MuleArchetype.Melee, 1000).MaxHealth > MuleLevelCurve.Row(MuleArchetype.Melee, 500).MaxHealth);
            Assert.IsTrue(MuleLevelCurve.Row(MuleArchetype.Caster, 600).MaxHealth > MuleLevelCurve.Row(MuleArchetype.Caster, 500).MaxHealth);

            foreach (var archetype in Tables)
            {
                for (var level = 1; level <= Ceiling; level++)
                {
                    var r = MuleLevelCurve.Row(archetype, level);
                    Assert.IsTrue(r.MaxHealth > 0 && r.DamageVal > 0 && r.Strength > 0 && r.ArmorLevel > 0, $"{archetype} L{level} nothing overflowed to a non-positive value");
                }
            }
        }

        // ---- the bridge: follow the reference archetype's growth from E to G, then Threads ---------------------------------------------

        [TestMethod]
        public void The_bridge_equals_the_Melee_ratio_between_E_and_G_for_Missile_and_Caster_and_G_is_read_from_the_data()
        {
            var raw = Raw;
            var cells = 0;

            Assert.AreEqual(316, LatestEndOf("DamageVal", out var reference), "G is Melee's retail end");
            Assert.AreEqual(MuleArchetype.Melee, reference);

            foreach (var archetype in new[] { MuleArchetype.Missile, MuleArchetype.Caster })
            {
                foreach (var name in new[] { "Strength", "Endurance", "Coordination", "Quickness", "Focus", "Self", "Attack", "MeleeDefense", "MissileDefense", "ArmorLevel", "DamageVal" })
                {
                    if (archetype == MuleArchetype.Missile && name == "Attack")
                        continue;       // regenerated for parity: Missile_Attack_is_the_parity_value_...

                    var column = ColumnNamed(name);
                    var end = Ends[archetype][name];
                    var anchor = column.Get(raw[archetype][end - 1]);
                    var meleeAtEnd = column.Get(raw[MuleArchetype.Melee][end - 1]);
                    var ceiling = MuleCurveExtension.CeilingOf(column, D);

                    Assert.IsTrue(end < 316, $"fixture: {archetype} {name} ends below G");

                    for (var level = end + 1; level <= 316; level++)
                    {
                        var expected = (long)Math.Round((decimal)anchor * column.Get(raw[MuleArchetype.Melee][level - 1]) / meleeAtEnd, MidpointRounding.AwayFromZero);

                        if (ceiling.HasValue)
                            expected = Math.Min(expected, Math.Max(anchor, ceiling.Value));

                        Assert.AreEqual(Math.Max(anchor, expected), column.Get(MuleLevelCurve.UnclimbedRow(archetype, level)), $"{archetype} {name} L{level}: value({end}) x Melee({level}) / Melee({end})");
                        cells++;
                    }
                }
            }

            Assert.IsTrue(cells > 1000, "the loop covered the bridge: " + cells);

            // the bridge really is Melee's growth, not Threads': Missile damage goes 165 -> 653 by 316 (Melee 251 -> 994), where Threads from 196 gives 410
            Assert.AreEqual(653, MuleLevelCurve.UnclimbedRow(MuleArchetype.Missile, 316).DamageVal);
            Assert.AreEqual(196, Ends[MuleArchetype.Missile]["DamageVal"]);
        }

        [TestMethod]
        public void A_column_the_reference_lacks_keeps_the_Threads_rule_from_its_own_end_and_the_ceilings_hold_the_bridged_values()
        {
            // Melee carries no MagicSkill, so Caster's G is its own end: no bridge, Threads from E (held at its measured 635: above the 490 cap)
            Assert.AreEqual(Ends[MuleArchetype.Caster]["MagicSkill"], LatestEndOf("MagicSkill", out var holder));
            Assert.AreEqual(MuleArchetype.Caster, holder);

            for (var level = Ends[MuleArchetype.Caster]["MagicSkill"]; level <= Ceiling; level++)
                Assert.AreEqual(635, MuleLevelCurve.Row(MuleArchetype.Caster, level).MagicSkill, $"Caster MagicSkill L{level}");

            // the missile defense ceiling: the Missile bridge would reach 722 (588 x 712 / 580) and is held at 720 from the level it gets there
            for (var level = 196; level <= Ceiling; level++)
                Assert.IsTrue(MuleLevelCurve.Row(MuleArchetype.Missile, level).MissileDefense <= 720, $"Missile MissileDefense L{level}");

            Assert.AreEqual(720, MuleLevelCurve.Row(MuleArchetype.Missile, 316).MissileDefense);

            // magic defense follows Melee to G (316) and is frozen from there on: Missile 419 x 522 / 459 at 316
            foreach (var archetype in new[] { MuleArchetype.Missile, MuleArchetype.Caster })
            {
                var atG = MuleLevelCurve.Row(archetype, 316).MagicDefense;

                for (var level = 316; level <= Ceiling; level++)
                    Assert.AreEqual(atG, MuleLevelCurve.Row(archetype, level).MagicDefense, $"{archetype} MagicDefense L{level}");
            }
        }

        [TestMethod]
        public void Past_G_every_archetype_follows_Threads_growth_from_its_value_at_G()
        {
            foreach (var archetype in Tables)
            {
                foreach (var name in new[] { "Strength", "Endurance", "Coordination", "Quickness", "Focus", "Self", "ArmorLevel", "DamageVal" })
                {
                    var column = ColumnNamed(name);
                    // UnshapedRow: past 300 the balance shape scales Missile health and damage by one ratio, which rounds apart from this
                    var atG = column.Get(MuleLevelCurve.UnshapedRow(archetype, 316));

                    foreach (var level in new[] { 317, 400, 700, 1000, Ceiling })
                    {
                        var ratio = DungeonStatCurve.Ratio(column.Axis.Value, 316, level, D.DefenseRate, D.MagicDefenseRate, D.DamageRate, 316, D.WeaponAttackRate, D.MeleeDefenseRate);
                        var expected = Math.Max(atG, (long)Math.Min(Math.Round(atG * ratio, MidpointRounding.AwayFromZero), int.MaxValue));

                        Assert.AreEqual(expected, column.Get(MuleLevelCurve.UnshapedRow(archetype, level)), $"{archetype} {name} L{level}: Threads from the value at 316 ({atG})");
                    }
                }
            }
        }

        [TestMethod]
        public void Extend_bridges_hand_built_tables_by_the_reference_ratio_whatever_the_levels_are()
        {
            // G is read from the retail-end lines, not a constant: a hand-built world with Melee ending at 6 and Missile at 3
            MuleCurveRow Row(int level, int strength) => new MuleCurveRow(level, strength, 1, 1, 1, 1, 1, 1, 1, 1, 1, 0, 1, 1, 1, 0.75f, 0, 1L);

            var melee = new[] { Row(1, 100), Row(2, 110), Row(3, 130), Row(4, 160), Row(5, 200), Row(6, 250), Row(7, 1), Row(8, 1), Row(9, 1), Row(10, 1) };
            var missile = new[] { Row(1, 50), Row(2, 60), Row(3, 80), Row(4, 1), Row(5, 1), Row(6, 1), Row(7, 1), Row(8, 1), Row(9, 1), Row(10, 1) };
            var caster = new[] { Row(1, 10), Row(2, 10), Row(3, 10), Row(4, 10), Row(5, 10), Row(6, 10), Row(7, 10), Row(8, 10), Row(9, 10), Row(10, 10) };
            var tables = new Dictionary<MuleArchetype, MuleCurveRow[]> { { MuleArchetype.Melee, melee }, { MuleArchetype.Missile, missile }, { MuleArchetype.Caster, caster } };
            var ends = MuleCurveExtension.ParseRetailEnds("#@retail-end Melee Strength=6\n#@retail-end Missile Strength=3\n");

            var result = MuleCurveExtension.Extend(tables, ends, D);

            // Missile: 80 at 3, then 80 x Melee(L) / Melee(3) = 80 x 160/130, 200/130, 250/130 at 4, 5, 6
            Assert.AreEqual(98, result[MuleArchetype.Missile][3].Strength);
            Assert.AreEqual(123, result[MuleArchetype.Missile][4].Strength);
            Assert.AreEqual(154, result[MuleArchetype.Missile][5].Strength);

            // past G = 6 both grow by Threads from their value at 6
            var meleeAt10 = result[MuleArchetype.Melee][9].Strength;
            var missileAt10 = result[MuleArchetype.Missile][9].Strength;
            Assert.AreEqual(meleeAt10 / 250.0, missileAt10 / 154.0, 0.01, "the same Threads ratio from the same level");
            Assert.IsTrue(meleeAt10 > 250 && missileAt10 > 154);

            // an archetype with no retail-end line is left alone
            CollectionAssert.AreEqual(caster.Select(r => r.Strength).ToArray(), result[MuleArchetype.Caster].Select(r => r.Strength).ToArray());
        }

        // ---- Missile KillXp follows Melee KillXp ----------------------------------------------------------------------------------

        [TestMethod]
        public void Missile_KillXp_above_its_retail_end_grows_by_the_Melee_KillXp_ratio_and_is_no_longer_flat()
        {
            var end = AllEnds[MuleArchetype.Missile][MuleCurveExtension.KillXpName];
            var anchor = Raw[MuleArchetype.Missile][end - 1].KillXp;
            var meleeAnchor = MuleLevelCurve.Row(MuleArchetype.Melee, end).KillXp;

            Assert.AreEqual(anchor, MuleLevelCurve.Row(MuleArchetype.Missile, end).KillXp);

            for (var level = end + 1; level <= Ceiling; level++)
            {
                var expected = (long)Math.Round((decimal)anchor * MuleLevelCurve.Row(MuleArchetype.Melee, level).KillXp / meleeAnchor, MidpointRounding.AwayFromZero);

                Assert.AreEqual(Math.Max(anchor, expected), MuleLevelCurve.Row(MuleArchetype.Missile, level).KillXp, $"Missile KillXp L{level}");
            }

            Assert.IsTrue(MuleLevelCurve.Row(MuleArchetype.Missile, Ceiling).KillXp > 20 * anchor / 1, "no flat 1500000 tail");

            // same growth ratio as the Melee column, from the shared seam: the two ratios agree at every level to rounding
            for (var level = end; level <= Ceiling; level += 37)
            {
                var missile = MuleLevelCurve.Row(MuleArchetype.Missile, level).KillXp / (double)anchor;
                var melee = MuleLevelCurve.Row(MuleArchetype.Melee, level).KillXp / (double)meleeAnchor;

                Assert.AreEqual(melee, missile, melee * 1e-6, $"L{level}");
            }
        }

        // ---- health follows damage ----------------------------------------------------------------------------------------------

        [TestMethod]
        public void Health_follows_damage_above_the_later_of_the_two_retail_ends_and_is_measured_data_below_it()
        {
            var raw = Raw;

            foreach (var archetype in Tables)
            {
                var anchor = HealthAnchor(archetype);
                var anchorHealth = raw[archetype][anchor - 1].MaxHealth;
                var anchorDamage = MuleLevelCurve.UnclimbedRow(archetype, anchor).DamageVal;

                for (var level = 1; level <= anchor; level++)
                    Assert.AreEqual((int)Balanced(archetype, "MaxHealth", level, raw[archetype][level - 1].MaxHealth), MuleLevelCurve.UnclimbedRow(archetype, level).MaxHealth, $"{archetype} L{level} is measured data");

                for (var level = anchor + 1; level <= Ceiling; level++)
                {
                    var damage = MuleLevelCurve.UnclimbedRow(archetype, level).DamageVal;
                    var expected = (int)Balanced(archetype, "MaxHealth", level, (int)Math.Min(Math.Max(anchorHealth, Math.Round(anchorHealth * (damage / (double)anchorDamage), MidpointRounding.AwayFromZero)), int.MaxValue));

                    Assert.AreEqual(expected, MuleLevelCurve.UnclimbedRow(archetype, level).MaxHealth, $"{archetype} MaxHealth L{level} (anchor {anchorHealth} at {anchor}, damage {anchorDamage} to {damage})");
                }

                // no step at the seam: one level above the anchor health moved by the damage's one-level growth and no more
                // the balance layer's Missile factor moves with the level too: allow the factor's own one-level growth on top of damage's
                var scaledAnchor = MuleLevelCurve.UnclimbedRow(archetype, anchor).MaxHealth;
                var step = MuleLevelCurve.UnclimbedRow(archetype, anchor + 1).MaxHealth - scaledAnchor;
                var damageGrowth = MuleLevelCurve.UnclimbedRow(archetype, anchor + 1).DamageVal / (double)anchorDamage - 1.0;
                var factorGrowth = archetype == MuleArchetype.Missile ? MuleBalance.MissileHealthFactor(anchor + 1) / MuleBalance.MissileHealthFactor(anchor) : 1.0;

                Assert.IsTrue(step >= 0 && step <= Math.Ceiling(scaledAnchor * ((1.0 + damageGrowth) * factorGrowth - 1.0)) + 2, $"{archetype} seam step {step}");
            }
        }

        [TestMethod]
        public void Hits_to_kill_stays_within_two_percent_of_its_value_at_the_seam_for_every_level_up_to_the_ceiling()
        {
            foreach (var archetype in Tables)
            {
                var anchor = HealthAnchor(archetype);
                var seam = MuleLevelCurve.UnclimbedRow(archetype, anchor);
                var seamHitsToKill = seam.MaxHealth / (double)seam.DamageVal;
                var from = anchor;

                // the Missile row's hits-to-kill is raised by the balance layer on a ramp (MuleBalance, from level 150 to 300): it is flat from the end of
                // the ramp, at the measured seam value times the layer's gain (MuleBalanceTests pins the layer itself)
                if (archetype == MuleArchetype.Missile)
                {
                    from = MuleBalance.RampEnd;
                    seamHitsToKill = MuleLevelCurve.UnclimbedRow(archetype, from).MaxHealth / (double)MuleLevelCurve.UnclimbedRow(archetype, from).DamageVal;
                    Assert.AreEqual(seam.MaxHealth / MuleBalance.MissileHealthFactor(anchor) / seam.DamageVal * MuleBalance.MissileHealthGain, seamHitsToKill, seamHitsToKill * 0.02, "the raised hits-to-kill is the measured one times the gain");
                }

                for (var level = from; level <= Ceiling; level++)
                {
                    var r = MuleLevelCurve.UnclimbedRow(archetype, level);
                    var hitsToKill = r.MaxHealth / (double)r.DamageVal;

                    Assert.AreEqual(seamHitsToKill, hitsToKill, seamHitsToKill * 0.02, $"{archetype} L{level}: hits-to-kill {hitsToKill:F2} against {seamHitsToKill:F2} at L{anchor}");
                }

                Assert.IsTrue(MuleLevelCurve.UnclimbedRow(archetype, Ceiling).MaxHealth > seam.MaxHealth, $"{archetype}: health really grew (the ratio is not flat because both columns are flat)");
            }
        }

        // ---- missile accuracy parity (#2740) past retail data -----------------------------------------------------------------

        [TestMethod]
        public void Missile_Attack_is_the_parity_value_of_the_final_rows_at_every_level_and_equals_the_committed_value_where_nothing_moved()
        {
            var raw = Raw;
            var firstMovedInput = new[] { "Attack", "MeleeDefense", "MissileDefense" }
                .SelectMany(n => Tables.Where(a => Ends[a].ContainsKey(n)).Select(a => Ends[a][n])).Min();

            for (var level = 1; level <= Ceiling; level++)
            {
                var expected = Math.Max(1, MuleLevelCurve.MissileDefenseRef(level) + MuleLevelCurve.MeleeMargin(level));
                Assert.AreEqual(expected, MuleLevelCurve.Row(MuleArchetype.Missile, level).Attack, $"parity at L{level}");

                if (level <= firstMovedInput)
                    Assert.AreEqual(raw[MuleArchetype.Missile][level - 1].Attack, MuleLevelCurve.UnclimbedRow(MuleArchetype.Missile, level).Attack, $"L{level} below every extended parity input is the committed value");
            }
        }

        [TestMethod]
        public void Parity_holds_when_Extend_is_given_hand_built_tables()
        {
            Dictionary<MuleArchetype, MuleCurveRow[]> Tbl(int attack, int meleeDef, int missileDef) => Tables.ToDictionary(a => a, a =>
                Enumerable.Range(1, 3).Select(l => new MuleCurveRow(l, 1, 1, 1, 1, 1, 1, attack, meleeDef, missileDef, 1, 0, 1, 1, 1, 0.5f, 0, 1L)).ToArray());

            var tables = Tbl(400, 416, 459);
            tables[MuleArchetype.Melee][0] = tables[MuleArchetype.Melee][0] with { Attack = 400 };
            tables[MuleArchetype.Missile][0] = tables[MuleArchetype.Missile][0] with { MeleeDefense = 417, MissileDefense = 468 };
            tables[MuleArchetype.Caster][0] = tables[MuleArchetype.Caster][0] with { MeleeDefense = 407, MissileDefense = 445 };

            var ends = new Dictionary<MuleArchetype, Dictionary<string, int>> { { MuleArchetype.Melee, new Dictionary<string, int> { { "Strength", 1 } } } };
            var result = MuleCurveExtension.Extend(tables, ends, D);

            // the hand-traced level-1 numbers: MeleeDefenseRef = median(416, 417, 407) = 416, MissileDefenseRef = median(459, 468, 445) = 459
            Assert.AreEqual(459 + (400 - 416), result[MuleArchetype.Missile][0].Attack);
            Assert.AreEqual(400, tables[MuleArchetype.Missile][0].Attack, "Extend returns new arrays and leaves its input alone");
        }

        // ---- the report ------------------------------------------------------------------------------------------------------

        [TestMethod]
        [TestCategory("Probe")]
        public void Probe_prints_the_before_and_after_tables()
        {
            var raw = Raw;
            var sb = new StringBuilder();

            sb.AppendLine("TABLE archetype level column before after");

            foreach (var archetype in Tables)
            {
                foreach (var level in new[] { 100, 200, 300, 500, 1000 })
                {
                    var b = raw[archetype][level - 1];
                    var a = MuleLevelCurve.Row(archetype, level);
                    sb.AppendLine($"TABLE {archetype} L{level} Attack {b.Attack} {a.Attack} | MeleeDef {b.MeleeDefense} {a.MeleeDefense} | MissileDef {b.MissileDefense} {a.MissileDefense} | MagicDef {b.MagicDefense} {a.MagicDefense} | MagicSkill {b.MagicSkill} {a.MagicSkill} | MaxHealth {b.MaxHealth} {a.MaxHealth} | DamageVal {b.DamageVal} {a.DamageVal} | Armor {b.ArmorLevel} {a.ArmorLevel} | Str {b.Strength} {a.Strength}");
                }
            }

            sb.AppendLine("HYBRID archetype level before(attack,damage) after(attack,damage)");

            foreach (var level in new[] { 50, 150, 300 })
            {
                var cb = raw[MuleArchetype.Caster][level - 1];
                var meleeRef = Median(raw[MuleArchetype.Melee][level - 1].MeleeDefense, raw[MuleArchetype.Missile][level - 1].MeleeDefense, cb.MeleeDefense);
                var missileRef = Median(raw[MuleArchetype.Melee][level - 1].MissileDefense, raw[MuleArchetype.Missile][level - 1].MissileDefense, cb.MissileDefense);
                var oldMissileCaster = Math.Max(1, missileRef + cb.Attack - meleeRef);
                var melee = MuleLevelCurve.PhysicalRow(MuleArchetype.MeleeCaster, level);
                var missile = MuleLevelCurve.PhysicalRow(MuleArchetype.MissileCaster, level);

                sb.AppendLine($"HYBRID MeleeCaster L{level} before=({cb.Attack},{cb.DamageVal}) after=({melee.Attack},{melee.DamageVal})");
                sb.AppendLine($"HYBRID MissileCaster L{level} before=({oldMissileCaster},{cb.DamageVal}) after=({missile.Attack},{missile.DamageVal})");
            }

            Console.WriteLine(sb.ToString());
            Assert.Inconclusive("Probe: reports measurements, asserts nothing.");
        }

        private static int Median(int a, int b, int c) => Math.Max(Math.Min(a, b), Math.Min(Math.Max(a, b), c));
    }
}
