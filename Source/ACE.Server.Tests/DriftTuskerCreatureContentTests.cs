using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Content pins for the Drift Tusker Den (level 500) creatures, thrown weapons, trophy and tally quest rows.
    /// Pure file + regex parsing of the committed SQL and JSON, same idiom as LugianDungeonCreatureContentTests.
    /// </summary>
    [TestClass]
    public class DriftTuskerCreatureContentTests
    {
        private const int Emberfist = 1009280, Frostfist = 1009281, Emberhurler = 1009282, Frosthurler = 1009283,
            Boss = 1009284, BurningCoconut = 1009285, FrozenCoconut = 1009286, Tusk = 1009287;

        // The Excavations counterparts the peak hits are measured against.
        private const int ExcavationsBrute = 1008454, ExcavationsHurler = 1008455, ExcavationsBoss = 1008457, ExcavationsRock = 1008459;

        private const int Cold = 8, Fire = 16, Electric = 64;

        private static readonly int[] Melee = { Emberfist, Frostfist };
        private static readonly int[] Ranged = { Emberhurler, Frosthurler };
        private static readonly int[] Creatures = { Emberfist, Frostfist, Emberhurler, Frosthurler, Boss };

        private static int Element(int wcid) => wcid == Boss ? Electric : wcid == Emberfist || wcid == Emberhurler ? Fire : Cold;

        [TestMethod]
        public void Creatures_AreLevel500Tuskers_WithTheSpecXpAndLuminance()
        {
            foreach (var w in Creatures)
            {
                var text = File.ReadAllText(GetFile(w));
                StringAssert.Contains(text, $"-- @unit: weenies/{w}");
                StringAssert.Contains(text, "-- @owner: drift-tusker-den");
                StringAssert.Contains(text, $"-- @owns: wcid:{w}");

                var ints = ParseNumeric(w, "weenie_properties_int");
                var boss = w == Boss;
                Assert.AreEqual(8, (int)ints[2], $"{w} CreatureType Tusker");
                Assert.AreEqual(boss ? 520 : 500, (int)ints[25], $"{w} Level");
                Assert.AreEqual(boss ? 843750000 : 33750000, (int)ints[146], $"{w} XpOverride");
                Assert.AreEqual(boss ? 210950 : 8450, (int)ints[332], $"{w} LuminanceAward");
                Assert.AreEqual(2000, (int)ParseNumeric(w, "weenie_properties_d_i_d")[35], $"{w} DeathTreasureType");
                Assert.AreEqual(boss ? 1152675 : Ranged.Contains(w) ? 71160 : 76845, MaxHealth(w), $"{w} MaxHealth");

                Assert.IsFalse(text.Contains("weenie_properties_emote"), $"{w}: no retail emotes");
                Assert.IsFalse(text.Contains("weenie_properties_generator"), $"{w}: no retail generator rows");
                Assert.AreEqual(boss ? 15.0 : 0.0, ints.TryGetValue(308, out var drr) ? drr : 0.0, $"{w} DamageResistRating");
                Assert.IsFalse(ints.ContainsKey(307), $"{w}: no DamageRating");
            }
        }

        [TestMethod]
        public void BodyParts_CarryTheElementAndTheSpecDamage()
        {
            foreach (var w in Creatures)
            {
                var (hand, foot) = w == Boss ? (3920, 3920) : Ranged.Contains(w) ? (2000, 2000) : (3225, 3225);
                var parts = BodyParts(w);
                CollectionAssert.AreEqual(new[] { 5, 8 }, parts.Where(p => p.Value.DVal != 0).Select(p => p.Key).OrderBy(k => k).ToArray(), $"{w} damaging parts");
                Assert.AreEqual(hand, parts[5].DVal, $"{w} hand damage");
                Assert.AreEqual(foot, parts[8].DVal, $"{w} foot damage");
                foreach (var key in new[] { 5, 8 })
                {
                    Assert.AreEqual(Element(w), parts[key].DType, $"{w} part {key} d_Type");
                    Assert.AreEqual(0.75, parts[key].DVar, 1e-9, $"{w} part {key} variance");
                }
                foreach (var p in parts)
                    Assert.AreEqual(p.Value.VsCold, p.Value.VsFire, $"{w} part {p.Key}: armor_vs_cold == armor_vs_fire");
            }
        }

        [TestMethod]
        public void Resists_FavourTheOwnElement()
        {
            foreach (var w in Melee.Concat(Ranged))
            {
                var floats = ParseNumeric(w, "weenie_properties_float");
                var own = Element(w) == Fire ? 67 : 68;
                Assert.AreEqual(0.5, floats[own], 1e-9, $"{w} own element");
                Assert.AreEqual(1.25, floats[own == 67 ? 68 : 67], 1e-9, $"{w} opposite element");
            }

            var boss = ParseNumeric(Boss, "weenie_properties_float");
            Assert.AreEqual(0.5, boss[70], 1e-9, "boss ResistElectric");
            foreach (var key in Enumerable.Range(64, 7))
                Assert.IsTrue(boss[key] <= 1.0, $"boss resist {key} = {boss[key]}");
        }

        private static double Peak(int wcid, double damage)
        {
            var strength = ParseNumeric(wcid, "weenie_properties_attribute", 1)[1];
            var rating = ParseNumeric(wcid, "weenie_properties_int").TryGetValue(307, out var r) ? r : 0;
            return damage * (1 + (strength - 55) * 0.011) * (1 + rating / 100.0);
        }

        [TestMethod]
        public void PeakHits_AreOnePointFourTimesTheExcavations()
        {
            double Body(int wcid) => BodyParts(wcid).Values.Max(p => p.DVal);
            double Thrown(int wcid)
            {
                var wielded = CreateRows(wcid).Single(r => r.Dest == 2).Wcid;
                return Peak(wcid, ParseNumeric(wielded, "weenie_properties_int")[44]);
            }

            // The Excavations brute and boss hit with their wielded maces (1008477, 1008478), not their body parts.
            double Mace(int wcid) => ParseNumeric(CreateRows(wcid).Single(r => r.Dest == 2).Wcid, "weenie_properties_int")[44];

            var excavationsThrown = Thrown(ExcavationsHurler);
            Assert.AreEqual(ExcavationsRock, CreateRows(ExcavationsHurler).Single(r => r.Dest == 2).Wcid);

            var cases = new List<(string Label, double Ratio)>();
            foreach (var w in Melee)
                cases.Add(($"melee {w}", Peak(w, Body(w)) / Peak(ExcavationsBrute, Mace(ExcavationsBrute))));
            foreach (var w in Ranged)
                cases.Add(($"thrown {w}", Thrown(w) / excavationsThrown));
            cases.Add(("boss", Peak(Boss, Body(Boss)) / Peak(ExcavationsBoss, Mace(ExcavationsBoss))));

            foreach (var c in cases)
                Assert.IsTrue(c.Ratio >= 1.35 && c.Ratio <= 1.45, $"{c.Label}: {c.Ratio:F3} times the Excavations");
        }

        [TestMethod]
        public void AllFive_HaveHomeRadius80()
        {
            foreach (var w in Creatures)
            {
                var floats = ParseNumeric(w, "weenie_properties_float");
                Assert.IsTrue(floats.ContainsKey(55), $"{w}: HomeRadius missing");
                Assert.AreEqual(80, floats[55], 1e-9, $"{w} HomeRadius");
            }
        }

        [TestMethod]
        public void MeleeAndBoss_CarryNoRetailBehaviourLeftovers()
        {
            foreach (var w in Melee.Append(Boss))
            {
                var lugian = w == Boss ? ExcavationsBoss : ExcavationsBrute;
                var ints = ParseNumeric(w, "weenie_properties_int");
                var floats = ParseNumeric(w, "weenie_properties_float");
                Assert.AreEqual(13, (int)ints[68], $"{w} TargetingTactic");
                Assert.AreEqual(4195336, (int)ints[93], $"{w} PhysicsState");
                Assert.AreEqual(2, (int)ints[133], $"{w} ShowableOnRadar");
                Assert.AreEqual(ParseNumeric(lugian, "weenie_properties_float")[3], floats[3], 1e-9, $"{w} HealthRate");
                foreach (var key in new[] { 72, 74, 125 })
                    Assert.AreEqual(1, floats[key], 1e-9, $"{w} float {key}");

                var bools = ParseBools(w);
                foreach (var pair in ParseBools(lugian))
                    Assert.AreEqual(pair.Value, bools[pair.Key], $"{w} bool {pair.Key}");
            }

            var bossBools = ParseBools(Boss);
            Assert.IsFalse(bossBools.ContainsKey(6) || bossBools.ContainsKey(50), "boss casts nothing");
            Assert.IsFalse(ParseNumeric(Boss, "weenie_properties_int").ContainsKey(72), "boss FriendType");
        }

        [TestMethod]
        public void MeleeAndBoss_WieldNothing()
        {
            foreach (var w in Melee.Append(Boss))
                CollectionAssert.AreEqual(Array.Empty<int>(), CreateRows(w).Where(r => r.Dest != 9).Select(r => r.Wcid).ToArray(), $"{w} wields nothing");
        }

        [TestMethod]
        public void AllFive_CarryNoStrayWeaponTreasureOrSpells()
        {
            foreach (var w in Melee.Concat(Ranged).Append(Boss))
            {
                // Section() reads the first INSERT only, so a second create_list statement would go unseen.
                Assert.AreEqual(1, Regex.Matches(File.ReadAllText(GetFile(w)), "INSERT INTO `weenie_properties_create_list`").Count, $"{w} create_list statements");
                var written = Regex.Matches(StripComments(Section(w, "weenie_properties_create_list")), @"\(\s*" + w + @",").Count;
                Assert.IsTrue(written > 0, $"{w} create_list rows");
                Assert.AreEqual(written, CreateRows(w).Count, $"{w}: every create_list row must be parsed");

                var dids = ParseNumeric(w, "weenie_properties_d_i_d");
                Assert.IsFalse(dids.ContainsKey(32), $"{w}: no wielded treasure (d_i_d 32)");
                Assert.IsFalse(dids.ContainsKey(33), $"{w}: no inventory treasure (d_i_d 33)");
                Assert.IsFalse(File.ReadAllText(GetFile(w)).Contains("weenie_properties_spell_book"), $"{w}: no spell book");
            }
        }

        [TestMethod]
        public void Hurlers_WieldTheirOwnCoconutAndStandStill()
        {
            var lugianInts = ParseNumeric(ExcavationsHurler, "weenie_properties_int");
            var lugianFloats = ParseNumeric(ExcavationsHurler, "weenie_properties_float");

            foreach (var w in Ranged)
            {
                var wield = CreateRows(w).Where(r => r.Dest != 9).ToList();
                Assert.AreEqual(1, wield.Count, $"{w} one wielded item");
                Assert.AreEqual(2, wield[0].Dest, $"{w} wield destination");
                Assert.AreEqual(w == Emberhurler ? BurningCoconut : FrozenCoconut, wield[0].Wcid, $"{w} coconut");

                Assert.IsTrue(ParseBools(w)[52], $"{w} AiImmobile");
                var ints = ParseNumeric(w, "weenie_properties_int");
                Assert.AreEqual(524288, (int)ints[101], $"{w} AiAllowedCombatStyle StubbornMissile");
                Assert.AreEqual(lugianInts[101], ints[101], $"{w} AiAllowedCombatStyle as 1008455");
                Assert.AreEqual(lugianFloats[55], ParseNumeric(w, "weenie_properties_float")[55], 1e-9, $"{w} HomeRadius");
            }
        }

        [TestMethod]
        public void Coconuts_HaveElementDamage915_AndNoCriticalMultiplier()
        {
            foreach (var (wcid, type, name, script) in new[] { (BurningCoconut, Fire, "Burning Coconut", 0x330008D4), (FrozenCoconut, Cold, "Frozen Coconut", 0x330007C2) })
            {
                var ints = ParseNumeric(wcid, "weenie_properties_int");
                var floats = ParseNumeric(wcid, "weenie_properties_float");
                StringAssert.Contains(File.ReadAllText(GetFile(wcid)), $"-- @owns: wcid:{wcid}");
                Assert.AreEqual(name, ParseStrings(wcid)[1]);
                Assert.AreEqual(915, (int)ints[44], $"{wcid} Damage");
                Assert.AreEqual(type, (int)ints[45], $"{wcid} DamageType");
                Assert.AreEqual(0.5, floats[22], 1e-9, $"{wcid} DamageVariance");
                Assert.IsFalse(floats.ContainsKey(136), $"{wcid}: no CriticalMultiplier");
                // owner, 2026-12-24: twice the retail-cloned 0.7, and a visible effect on the ball
                Assert.AreEqual(1.4, floats[39], 1e-9, $"{wcid} DefaultScale");
                Assert.AreEqual(script, (int)ParseNumeric(wcid, "weenie_properties_d_i_d")[9000], $"{wcid} VisualEffectScript");
                var rock = ParseNumeric(ExcavationsRock, "weenie_properties_int");
                foreach (var key in new[] { 9, 33, 46, 48, 49 })
                    Assert.AreEqual(rock[key], ints[key], $"{wcid} int {key} as the rock");
                Assert.AreEqual(WeenieType(ExcavationsRock), WeenieType(wcid), $"{wcid} weenie type");
                Assert.AreEqual(0x020000ED, (int)ParseNumeric(wcid, "weenie_properties_d_i_d")[1], $"{wcid} Setup");
            }
        }

        [TestMethod]
        public void Looks_MatchTheSpec()
        {
            var meleeParts = new[] { (4, 0x01001EB6), (7, 0x01001EB6) };
            var rangedParts = new[] { (2, 0x01001EAA), (3, 0x01001EA7), (4, 0x01001EB6), (5, 0x01001EAE), (6, 0x01001EA7), (7, 0x01001EB6) };
            var bossParts = new[] { (23, 0x01002CEC) };

            foreach (var w in Creatures)
            {
                var boss = w == Boss;
                var ranged = Ranged.Contains(w);
                var dids = ParseNumeric(w, "weenie_properties_d_i_d");
                Assert.AreEqual(0x02000E79, (long)dids[1], $"{w} Setup");
                Assert.AreEqual(ranged ? 0x09000119 : 0x0900000C, (long)dids[2], $"{w} MotionTable");
                Assert.AreEqual(0x20000011, (long)dids[3], $"{w} SoundTable");
                Assert.AreEqual(0x3000000B, (long)dids[4], $"{w} CombatTable");
                Assert.AreEqual(0x0400102F, (long)dids[6], $"{w} PaletteBase");
                Assert.IsFalse(dids.ContainsKey(7), $"{w}: no ClothingBase");
                Assert.AreEqual(0x34000027, (long)dids[22], $"{w} PhysicsEffectTable");
                Assert.AreEqual(boss ? 0x33000F63 : Element(w) == Fire ? 0x3300121B : 0x3300121C, (long)dids[9000], $"{w} VisualEffectScript");
                Assert.AreEqual(boss ? 1.8 : 1.1, ParseNumeric(w, "weenie_properties_float")[39], 1e-9, $"{w} DefaultScale");

                var armour = boss ? 0x04001127 : 0x04000FB2;
                var fur = boss ? 0x04000E99 : Element(w) == Fire ? 0x04001E8F : 0x04000FA2;
                CollectionAssert.AreEqual(new[] { (armour, 48, 40), (armour, 0, 16), (fur, 112, 128), (fur, 240, 16) }, Palettes(w), $"{w} palette rows");
                CollectionAssert.AreEqual(boss ? bossParts : ranged ? rangedParts : meleeParts, AnimParts(w), $"{w} anim_part rows");
            }
        }

        [TestMethod]
        public void KillQuests_NameOneExistingRowPair()
        {
            var expected = new Dictionary<int, (string Quest, int Solves, int Cooldown)>
            {
                { Emberfist, ("DriftTuskerFire", 375, 72000) },
                { Emberhurler, ("DriftTuskerFire", 375, 72000) },
                { Frostfist, ("DriftTuskerFrost", 375, 72000) },
                { Frosthurler, ("DriftTuskerFrost", 375, 72000) },
                { Boss, ("DriftTuskerBoss", 1, 72000) },
            };

            foreach (var w in Creatures)
            {
                var (quest, solves, cooldown) = expected[w];
                var strings = ParseStrings(w);
                Assert.AreEqual(quest + "Kills", strings[45], $"{w} KillQuest");
                Assert.IsFalse(strings.ContainsKey(46) || strings.ContainsKey(47), $"{w}: exactly one kill row");
                AssertQuest(quest + "Kills", solves, 0);
                AssertQuest(quest, -1, cooldown);
            }
        }

        [TestMethod]
        public void Names_AreTheSpecNamesWithPlurals()
        {
            var expected = new[] { (Emberfist, "Jadeback Emberfist"), (Frostfist, "Jadeback Frostfist"), (Emberhurler, "Jadeback Emberhurler"), (Frosthurler, "Jadeback Frosthurler") };
            foreach (var (w, name) in expected)
            {
                Assert.AreEqual(name, ParseStrings(w)[1]);
                Assert.AreEqual(name + "s", ParseStrings(w)[20], $"{w} PluralName");
            }
            Assert.AreEqual("Stormfist the Black", ParseStrings(Boss)[1]);
            Assert.AreEqual("Stormfist the Black", ParseStrings(Boss)[20], "boss PluralName");
        }

        [TestMethod]
        public void Awareness_Is15And10_AndPowerupTimeIs2()
        {
            foreach (var w in Creatures)
            {
                var floats = ParseNumeric(w, "weenie_properties_float");
                Assert.AreEqual(15, floats[31], 1e-9, $"{w} VisualAwarenessRange");
                Assert.AreEqual(10, floats[32], 1e-9, $"{w} AuralAwarenessRange");
                Assert.AreEqual(2, floats[34], 1e-9, $"{w} PowerupTime");
            }
        }

        [TestMethod]
        public void Tusk_IsBondedStackableWorthless_AndDropsAt7Point5Percent()
        {
            var text = File.ReadAllText(GetFile(Tusk));
            var ints = ParseNumeric(Tusk, "weenie_properties_int");
            StringAssert.Contains(text, $"-- @owns: wcid:{Tusk}");
            StringAssert.Contains(text, "', 51, '", "WeenieType Stackable (51)");
            Assert.AreEqual(128, (int)ints[1], "ItemType Misc");
            Assert.AreEqual(1, (int)ints[33], "Bonded");
            Assert.AreEqual(0, (int)ints[19], "Value");
            Assert.IsTrue(ints[11] > 1, "MaxStackSize");

            var strings = ParseStrings(Tusk);
            Assert.AreEqual("Jade-Veined Tusk", strings[1]);
            Assert.AreEqual("A broken Tusker tusk shot through with veins of green jade.", strings[15]);
            Assert.AreEqual("A tusk broken from one of the jadeback Tuskers of the Den. The quartermaster in the Drift trades a Full Bag of Green Jade Salvage for every ten.", strings[16]);

            var dids = ParseNumeric(Tusk, "weenie_properties_d_i_d");
            Assert.AreEqual(0x02000D4E, (long)dids[1], "Setup");
            Assert.AreEqual(0x06002620, (long)dids[8], "Icon");

            foreach (var w in Melee.Concat(Ranged))
                CollectionAssert.AreEqual(new[] { (Tusk, 0.075), (0, 0.925) }, CreateRows(w).Where(r => r.Dest == 9).Select(r => (r.Wcid, r.Shade)).ToArray(), $"{w} drops");
            CollectionAssert.AreEqual(new[] { (Tusk, 1.0) }, CreateRows(Boss).Where(r => r.Dest == 9).Select(r => (r.Wcid, r.Shade)).ToArray(), "boss drops");
        }

        // ---- helpers ----

        private static void AssertQuest(string name, int maxSolves, int minDelta)
        {
            var root = RepoRoot();
            var json = Path.Combine(root, "Content", "json", "quests", name + ".json");
            var sql = Path.Combine(root, "Content", "sql", "quests", name + ".sql");
            Assert.IsTrue(File.Exists(json), json);
            Assert.IsTrue(File.Exists(sql), sql);

            var j = File.ReadAllText(json);
            StringAssert.Matches(j, new Regex(@"""key"":\s*""" + name + @""""), name);
            StringAssert.Matches(j, new Regex(@"""maxsolves"":\s*" + maxSolves + @"\b"), name);
            StringAssert.Matches(j, new Regex(@"""mindelta"":\s*" + minDelta + @"\b"), name);
            StringAssert.Contains(File.ReadAllText(sql), $"VALUES ('{name}', {minDelta}, {maxSolves},");
        }

        private static int WeenieType(int wcid)
        {
            var m = Regex.Match(StripComments(Section(wcid, "weenie")), @"\(\s*" + wcid + @",\s*'[^']*',\s*(\d+),");
            Assert.IsTrue(m.Success, $"{wcid} weenie row");
            return int.Parse(m.Groups[1].Value);
        }

        // As CreatureVital computes it: init plus endurance / 2, halves rounded away from zero.
        private static int MaxHealth(int wcid)
        {
            var endurance = ParseNumeric(wcid, "weenie_properties_attribute", 1)[2];
            var health = Regex.Match(Section(wcid, "weenie_properties_attribute_2nd"), @"\(\s*" + wcid + @",\s*1,\s*(\d+),");
            Assert.IsTrue(health.Success, $"{wcid} health row");
            return int.Parse(health.Groups[1].Value) + (int)Math.Round(endurance / 2, MidpointRounding.AwayFromZero);
        }

        private static Dictionary<int, (int DType, int DVal, double DVar, int VsCold, int VsFire)> BodyParts(int wcid)
        {
            var parts = new Dictionary<int, (int, int, double, int, int)>();
            foreach (Match m in Regex.Matches(StripComments(Section(wcid, "weenie_properties_body_part")), @"\(\s*" + wcid + @",([^()]*)\)"))
            {
                var c = m.Groups[1].Value.Split(',').Select(v => double.Parse(v.Trim(), CultureInfo.InvariantCulture)).ToArray();
                // key, d_Type, d_Val, d_Var, base_Armor, slash, pierce, bludgeon, cold, fire, ...
                parts.Add((int)c[0], ((int)c[1], (int)c[2], c[3], (int)c[8], (int)c[9]));
            }
            Assert.AreEqual(9, parts.Count, $"{wcid} body part rows");
            return parts;
        }

        private static long Number(string v) => v.StartsWith("0x", StringComparison.Ordinal) ? Convert.ToInt64(v, 16) : long.Parse(v, CultureInfo.InvariantCulture);

        private static (int, int, int)[] Palettes(int wcid)
            => Regex.Matches(StripComments(Section(wcid, "weenie_properties_palette")), @"\(\s*" + wcid + @",\s*(0x[0-9A-Fa-f]+|\d+),\s*(\d+),\s*(\d+)\s*\)")
                .Select(m => ((int)Number(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value))).ToArray();

        private static (int, int)[] AnimParts(int wcid)
            => Regex.Matches(StripComments(Section(wcid, "weenie_properties_anim_part")), @"\(\s*" + wcid + @",\s*(\d+),\s*(0x[0-9A-Fa-f]+|\d+)\s*\)")
                .Select(m => (int.Parse(m.Groups[1].Value), (int)Number(m.Groups[2].Value))).ToArray();

        private static List<(int Dest, int Wcid, double Shade)> CreateRows(int wcid)
        {
            var rows = new List<(int, int, double)>();
            foreach (Match m in Regex.Matches(StripComments(Section(wcid, "weenie_properties_create_list")),
                @"\(\s*" + wcid + @",\s*(\d+),\s*(\d+),\s*-?\d+,\s*-?\d+,\s*([\d.]+),"))
                rows.Add((int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture)));
            return rows;
        }

        private static string RepoRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                if (Directory.Exists(Path.Combine(dir.FullName, "Content", "sql", "weenies")))
                    return dir.FullName;
                dir = dir.Parent;
            }
            Assert.Fail($"Could not locate Content/sql/weenies by walking up from {AppContext.BaseDirectory}.");
            return null;
        }

        private static string GetFile(int wcid)
        {
            var weenies = Path.Combine(RepoRoot(), "Content", "sql", "weenies");
            var file = Directory.EnumerateFiles(weenies, wcid + " *.sql", SearchOption.TopDirectoryOnly)
                .OrderBy(f => f, StringComparer.Ordinal).FirstOrDefault();
            Assert.IsNotNull(file, $"{wcid}: no weenie file found in {weenies}.");
            return file;
        }

        private static string StripComments(string s) => Regex.Replace(s, @"/\*.*?\*/", " ", RegexOptions.Singleline);

        private static string Section(int wcid, string table)
        {
            var text = File.ReadAllText(GetFile(wcid));
            var m = Regex.Match(text, @"INSERT INTO `" + table + @"`[^;]*?VALUES(.*?);", RegexOptions.Singleline);
            return m.Success ? m.Groups[1].Value : string.Empty;
        }

        // Value taken from column index valueColumn (1 = the first column after the type) of each row.
        private static Dictionary<int, double> ParseNumeric(int wcid, string table, int valueColumn)
        {
            var d = new Dictionary<int, double>();
            foreach (Match m in Regex.Matches(StripComments(Section(wcid, table)), @"\(\s*" + wcid + @",\s*(\d+)((?:,\s*-?[\d.]+)+)\s*\)"))
            {
                var cols = m.Groups[2].Value.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(c => c.Trim()).ToArray();
                d[int.Parse(m.Groups[1].Value)] = double.Parse(cols[valueColumn - 1], CultureInfo.InvariantCulture);
            }
            return d;
        }

        private static Dictionary<int, double> ParseNumeric(int wcid, string table)
        {
            var d = new Dictionary<int, double>();
            var body = StripComments(Section(wcid, table));
            foreach (Match m in Regex.Matches(body, @"\(\s*" + wcid + @",\s*(\d+),\s*(0x[0-9A-Fa-f]+|-?[\d.]+)\s*\)"))
            {
                var v = m.Groups[2].Value;
                d[int.Parse(m.Groups[1].Value)] = v.StartsWith("0x", StringComparison.Ordinal)
                    ? Convert.ToInt64(v, 16) : double.Parse(v, CultureInfo.InvariantCulture);
            }
            return d;
        }

        private static Dictionary<int, bool> ParseBools(int wcid)
        {
            var d = new Dictionary<int, bool>();
            foreach (Match m in Regex.Matches(StripComments(Section(wcid, "weenie_properties_bool")), @"\(\s*" + wcid + @",\s*(\d+),\s*(True|False)\s*\)"))
                d[int.Parse(m.Groups[1].Value)] = m.Groups[2].Value == "True";
            return d;
        }

        private static Dictionary<int, string> ParseStrings(int wcid)
        {
            var d = new Dictionary<int, string>();
            foreach (Match m in Regex.Matches(Section(wcid, "weenie_properties_string"), @"\(\s*" + wcid + @",\s*(\d+),\s*'((?:[^']|'')*)'\)"))
                d[int.Parse(m.Groups[1].Value)] = m.Groups[2].Value.Replace("''", "'");
            return d;
        }
    }
}
