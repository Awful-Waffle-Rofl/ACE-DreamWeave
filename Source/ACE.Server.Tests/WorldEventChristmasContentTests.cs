using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

using ACE.Server.WorldEvents;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Pins the shipped Christmas World Event content (wcids 1009250-1009272, rewards.json profile "christmas", bosses.json
    /// "gladwick_glumwick"). Everything here reads the committed files: no database, no landblock, no Player. The reward-profile
    /// checks read rewards.json as raw JSON so they hold whatever shape the engine's typed bonus fields take.
    /// </summary>
    [TestClass]
    public class WorldEventChristmasContentTests
    {
        private const uint Sweater = 1009272, Boss = 1009250, Ball = 1009251, Tree = 1009252, Crate = 1009261;
        private static readonly uint[] Lights = { 1009253, 1009254, 1009255, 1009256 };
        private static readonly uint[] Presents = { 1009257, 1009258, 1009259, 1009260 };

        private static string ContentDir()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);

            while (dir != null)
            {
                var candidate = Path.Combine(dir.FullName, "Content");

                if (Directory.Exists(Path.Combine(candidate, "events", "axes")) && Directory.Exists(Path.Combine(candidate, "sql", "weenies")))
                    return candidate;

                dir = dir.Parent;
            }

            Assert.Inconclusive("Could not locate Content/ by walking up from the test assembly -- skipping.");
            return null;
        }

        private static string Sql(uint wcid)
        {
            var file = Directory.GetFiles(Path.Combine(ContentDir(), "sql", "weenies"), wcid + " *.sql").SingleOrDefault();

            Assert.IsNotNull(file, $"no weenie unit for wcid {wcid}");

            return File.ReadAllText(file);
        }

        private static string CodeOnly(string sql) => Regex.Replace(sql, @"/\*.*?\*/", "", RegexOptions.Singleline);

        private static JsonElement ChristmasProfile()
        {
            var json = File.ReadAllText(Path.Combine(ContentDir(), "events", "axes", "rewards.json"));
            var doc = JsonDocument.Parse(json);

            return doc.RootElement.GetProperty("rewards").EnumerateArray().Single(r => r.GetProperty("id").GetString() == "christmas");
        }

        [TestMethod]
        public void TheBossRow_IsManualOnly_WithItsOwnMinionsAndReward()
        {
            var axes = Path.Combine(ContentDir(), "events", "axes");
            var store = WorldEventAxisStore.Parse(null, File.ReadAllText(Path.Combine(axes, "families.json")), null,
                File.ReadAllText(Path.Combine(axes, "rewards.json")), null, File.ReadAllText(Path.Combine(axes, "bosses.json")));

            CollectionAssert.AreEqual(Array.Empty<string>(), store.Diagnostics.ToArray());

            var boss = store.Bosses["gladwick_glumwick"];

            Assert.AreEqual(Boss, boss.NamedWcid);
            Assert.IsTrue(boss.ManualOnly, "the Christmas boss must never join the rotation");
            CollectionAssert.AreEqual(new[] { "snowman_winter", "snow_tusker" }, boss.MinionFamilyIds);
            Assert.AreEqual("christmas", boss.RewardId);
            Assert.AreEqual(3, boss.FailLines.Count);
            Assert.IsTrue(boss.FailLines.All(l => l.Length <= 255 && !l.Contains('\u2013') && !l.Contains('\u2014')));
        }

        [TestMethod]
        public void TheBossWeenie_IsAStubbornMissileThrowerWithHollowDamage()
        {
            var code = CodeOnly(Sql(Boss));

            StringAssert.Matches(code, new Regex(@"\(1009250,\s+101,\s+524288\)"), "AiAllowedCombatStyle must be exactly StubbornMissile");
            StringAssert.Matches(code, new Regex(@"\(1009250,\s+2,\s+39\)"), "CreatureType Snowman");
            StringAssert.Matches(code, new Regex(@"\(1009250,\s+25,\s+400\)"), "Level 400");
            StringAssert.Matches(code, new Regex(@"\(1009250,\s+9043,\s+3\)"), "WorldEventRole 3 (named boss)");
            StringAssert.Matches(code, new Regex(@"\(1009250,\s+65,\s+True\s*\)"), "IgnoreMagicResist");
            StringAssert.Matches(code, new Regex(@"\(1009250,\s+66,\s+True\s*\)"), "IgnoreMagicArmor");
            Assert.IsFalse(Regex.IsMatch(code, @"\(1009250,\s+9038,"), "the held ball is not scaled to the body: it matches the thrown one");
            StringAssert.Matches(code, new Regex(@"\(1009250,\s+9010,\s+'snowman'\)"), "WorldEventFamily");
            StringAssert.Matches(code, new Regex(@"\(1009250,\s+39,\s+4\.1\)"), "DefaultScale puts the body at the median named-boss height (declared Setup.Height x scale)");
            StringAssert.Matches(code, new Regex(@"\(1009250,\s+47,\s+0,\s+3,\s+0,\s+1100,"), "Missile Weapons >= 1000");
            StringAssert.Matches(code, new Regex(@"\(1009250, 2,\s+1009251,"), "wields the Frost Snowball");

            Assert.IsFalse(code.Contains("weenie_properties_spell_book"), "a thrower carries no spell book");
            Assert.IsFalse(Regex.IsMatch(code, @"\(1009250,\s+(6|50),\s+True"), "no AiUsesMana / NeverFailCasting");
            Assert.IsFalse(Regex.IsMatch(code, @"\(1009250,\s+(31|33|34),\s+0,\s+3"), "no magic skills");
        }

        [TestMethod]
        public void TheBossVoice_IsAllWorldBroadcast_AndFitsTheChatLimit()
        {
            var code = Sql(Boss);   // raw: the category and action names live in the row comments

            var cats = Regex.Matches(code, @"VALUES \(1009250,\s+(\d+) /\* (\w+) \*/,\s+([0-9.]+), NULL, NULL, NULL, NULL, NULL, (\S+), (\S+)\);")
                .Select(m => (cat: m.Groups[2].Value, prob: double.Parse(m.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture),
                    min: m.Groups[4].Value, max: m.Groups[5].Value)).ToList();

            Assert.AreEqual(3, cats.Count(c => c.cat == "Death"));
            Assert.AreEqual(3, cats.Count(c => c.cat == "Generation"));
            Assert.AreEqual(3, cats.Count(c => c.cat == "Taunt"));
            Assert.AreEqual(3, cats.Count(c => c.cat == "KillTaunt"));
            Assert.AreEqual(7, cats.Count(c => c.cat == "WoundedTaunt"));

            Assert.AreEqual(0.03, cats.Where(c => c.cat == "Taunt").Max(c => c.prob), 1e-9, "Taunt totals about 0.03");
            Assert.AreEqual(1, cats.Count(c => c.cat == "Taunt" && c.prob == 0.01));

            foreach (var cat in new[] { "Death", "Generation", "KillTaunt" })
                Assert.AreEqual(1.0, cats.Where(c => c.cat == cat).Max(c => c.prob), 1e-9, $"{cat}: the last set is 1.0 so the category always fires once");

            foreach (var band in new[] { ("0.5", "0.75", 3), ("0.25", "0.5", 2), ("0", "0.25", 2) })
                Assert.AreEqual(band.Item3, cats.Count(c => c.cat == "WoundedTaunt" && c.min == band.Item1 && c.max == band.Item2), $"band {band.Item1}-{band.Item2}");

            var actions = Regex.Matches(code, @"VALUES \(@parent_id,\s+0,\s+(\d+) /\* (\w+) \*/, 0, 0, NULL, '((?:[^']|'')*)'").ToList();

            Assert.AreEqual(cats.Count, actions.Count, "one action per emote set");

            foreach (Match a in actions)
            {
                Assert.AreEqual("WorldBroadcast", a.Groups[2].Value);

                var text = a.Groups[3].Value.Replace("''", "'").Replace("%tn", new string('X', 40));

                Assert.IsTrue(text.Length <= 255, $"{text.Length} chars: {text}");
                Assert.IsFalse(text.Contains('\u2013') || text.Contains('\u2014'), text);
            }

            Assert.IsTrue(actions.Count(a => a.Groups[3].Value.Contains("%tn")) >= 7, "most wounded and kill taunts name the player");
        }

        [TestMethod]
        public void TheFrostSnowball_IsABossOnlyThrownColdWeapon_OnTheFrostRollingDeathLook()
        {
            var code = CodeOnly(Sql(Ball));

            StringAssert.Contains(code, "VALUES (1009251, 'ace1009251-frostsnowball', 4,");
            StringAssert.Matches(code, new Regex(@"\(1009251,\s+44,\s+600\)"), "Damage 600 x DamageMod 1.0 = the 600 boss hit");
            StringAssert.Matches(code, new Regex(@"\(1009251,\s+45,\s+8\)"), "Cold");
            StringAssert.Matches(code, new Regex(@"\(1009251,\s+46,\s+128\)"), "thrown");
            StringAssert.Matches(code, new Regex(@"\(1009251,\s+9,\s+4194304\)"), "held thrown weapon");
            StringAssert.Matches(code, new Regex(@"\(1009251,\s+3,\s+2\)"), "PaletteTemplate 2 (Blue)");
            StringAssert.Matches(code, new Regex(@"\(1009251,\s+1, 0x02000DDE\)"), "the Rolling Death setup");
            StringAssert.Matches(code, new Regex(@"\(1009251,\s+7, 0x100003F4\)"), "ClothingBase");
            StringAssert.Matches(code, new Regex(@"\(1009251,\s+22, 0x3400009E\)"), "PhysicsEffectTable of the donor");
            Assert.IsFalse(Regex.IsMatch(code, @"\(1009251,\s+63,"), "no DamageMod: the ball is its own launcher, the damage is the Damage row");
            StringAssert.Matches(code, new Regex(@"\(1009251,\s+39,\s+1\.4\)"), "DefaultScale 1.4: the held ball is 1.4x its old rendered size (1.0 x the 0.67 boss multiplier)");
            StringAssert.Matches(code, new Regex(@"\(1009251,\s+33,\s+-2\)"), "Bonded Destroy: WieldedTreasureToDrop never drops it");
        }

        /// <summary>The Frost Snowball as the weapon the boss holds, built from the committed SQL rows (ints, bools and floats).</summary>
        private static ACE.Server.WorldObjects.WorldObject SnowballWeapon()
        {
            var code = CodeOnly(Sql(Ball));
            var weenie = new ACE.Entity.Models.Weenie { WeenieClassId = Ball, WeenieType = ACE.Entity.Enum.WeenieType.Missile };

            weenie.PropertiesInt = new Dictionary<ACE.Entity.Enum.Properties.PropertyInt, int>();
            foreach (Match m in Regex.Matches(Section(code, "int"), @"\(1009251,\s+(\d+),\s+(-?\d+)\)"))
                weenie.PropertiesInt[(ACE.Entity.Enum.Properties.PropertyInt)int.Parse(m.Groups[1].Value)] = int.Parse(m.Groups[2].Value);

            weenie.PropertiesBool = new Dictionary<ACE.Entity.Enum.Properties.PropertyBool, bool>();
            foreach (Match m in Regex.Matches(Section(code, "bool"), @"\(1009251,\s+(\d+),\s+(True|False)\s*\)"))
                weenie.PropertiesBool[(ACE.Entity.Enum.Properties.PropertyBool)int.Parse(m.Groups[1].Value)] = m.Groups[2].Value == "True";

            weenie.PropertiesFloat = new Dictionary<ACE.Entity.Enum.Properties.PropertyFloat, double>();
            foreach (Match m in Regex.Matches(Section(code, "float"), @"\(1009251,\s+(\d+),\s+(-?[\d.]+)\)"))
                weenie.PropertiesFloat[(ACE.Entity.Enum.Properties.PropertyFloat)int.Parse(m.Groups[1].Value)] = double.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);

            return new ACE.Server.WorldObjects.Missile(weenie, new ACE.Entity.ObjectGuid(0x7F7A0002));
        }

        [TestMethod]
        public void TheFrostSnowball_CarriesMultiShot_ThreeBallsAThrow_AtTheStockDamage()
        {
            var weapon = SnowballWeapon();

            Assert.IsTrue(weapon.IsThrownWeapon, "a thrown weapon: it is its own ammo");
            Assert.IsTrue(weapon.IsMultiShot, "PropertyBool 9011 MultiShot");
            Assert.IsTrue(weapon.ThrownProjectileMatchesHeldScale, "PropertyBool 9111: the opt-in that makes the thrown ball take the held ball's scale");
            Assert.AreEqual(2, weapon.MultiShotCount, "MultiShotCount counts the ADDITIONAL balls, so 2 = 3 per throw");
            Assert.AreEqual(1.0f, weapon.MultiShotDamageMultiplier, "no multiplier row: every ball is the full 600 hit");

            var extra = ACE.Server.WorldObjects.Creature.WeaponMultiShotMultipliers(weapon);
            Assert.AreEqual(3, 1 + ACE.Server.WorldObjects.Creature.PlanMonsterMultiShot(extra, 0).Count, "the main ball plus the volley's extras");
            CollectionAssert.AreEqual(new[] { 1.0f, 1.0f }, extra);
        }

        [TestMethod]
        public void TheFrostSnowball_ThrownBall_IsTheSizeOfTheHeldBall_AtTheShippedBossScaleMultiplier()
        {
            var weapon = SnowballWeapon();
            var multiplier = ACE.Server.WorldEvents.WorldEventSpawner.ResolveBossScaleMultiplier(0.67);

            // what the boss's hand copy renders at: the weenie scale through ApplyRuntimeScaleMultiplier's own recipe
            var held = ACE.Server.WorldObjects.Creature.ScaleBy(weapon.ObjScale, multiplier);

            var thrown = ACE.Server.WorldObjects.Creature.ResolveThrownProjectileScale(false, weapon.IsThrownWeapon, weapon.ThrownProjectileMatchesHeldScale, held);

            Assert.AreEqual(held, thrown.Value, 1e-6f, "the ball in flight is the size of the ball in the hand");
            Assert.AreEqual(1.4f * 0.67f, held, 1e-5f);

            // setup 0x02000DDE: largest mesh extent 1.700 m at scale 1 (client_portal.dat). Before: held 0.67, thrown 1.0
            const float meshExtent = 1.700f;
            Assert.AreEqual(1.139f, meshExtent * 0.67f, 1e-3f, "old held ball, metres");
            Assert.AreEqual(1.700f, meshExtent * 1.0f, 1e-3f, "old thrown ball, metres");
            Assert.AreEqual(1.4f, held / 0.67f, 1e-5f, "the held ball is 1.4x its old rendered size");
        }

        [TestMethod]
        public void TheTreeCache_IsClaimableLikeTheStandardCache()
        {
            var code = CodeOnly(Sql(Tree));

            StringAssert.Matches(code, new Regex(@"\(1009252,\s+9027,\s+True\)"), "WorldEventCache");
            StringAssert.Matches(code, new Regex(@"\(1009252,\s+16,\s+32\)"), "usable from range");
            StringAssert.Matches(code, new Regex(@"\(1009252,\s+1, 0x02000BD1\)"), "Large Pine Tree setup");
            StringAssert.Matches(code, new Regex(@"\(1009252,\s+39,\s+3\.0\)"), "3x");
            StringAssert.Matches(code, new Regex(@"\(1009252,\s+54,\s+12\.0\)"), "UseRadius reaches the 3x tree's wider base");
            StringAssert.Contains(code, "'ace1009252-christmastree', 1,");
        }

        [TestMethod]
        public void TheDecor_IsInert_AndThePresentsSwapTheirTexture()
        {
            foreach (var wcid in Lights.Concat(Presents))
            {
                var code = CodeOnly(Sql(wcid));

                Assert.IsFalse(code.Contains("9027"), $"{wcid} must not be claimable");
                StringAssert.Matches(code, new Regex($@"\({wcid},\s+24,\s+True"), $"{wcid} UiHidden");
                StringAssert.Matches(code, new Regex($@"\({wcid},\s+16,\s+1\)"), $"{wcid} not usable");
            }

            foreach (var wcid in Lights)
            {
                var code = CodeOnly(Sql(wcid));

                StringAssert.Matches(code, new Regex($@"\({wcid},\s+19,\s+False\)"), $"{wcid} not attackable");
                StringAssert.Matches(code, new Regex($@"\({wcid},\s+93,\s+2069\)"), $"{wcid} hill-marker physics");
            }

            foreach (var wcid in Presents)
            {
                var code = CodeOnly(Sql(wcid));

                StringAssert.Matches(code, new Regex($@"\({wcid},\s+1, 0x0200165B\)"), $"{wcid} Present setup");
                StringAssert.Contains(code, $"({wcid}, 0, {0x05002086},");
                StringAssert.Contains(code, $"({wcid}, 1, {0x05002086},");
            }
        }

        [TestMethod]
        public void TheHolidayPresent_IsAnOpenableRewardCrateWithUseText()
        {
            var code = CodeOnly(Sql(Crate));

            StringAssert.Contains(code, "'ace1009261-holidaypresent', 38,");
            StringAssert.Matches(code, new Regex(@"\(1009261,\s+9078,\s+True\)"), "opened by WorldEventRewardCrate");
            StringAssert.Matches(code, new Regex(@"\(1009261,\s+16,\s+8\)"), "contained use");
            StringAssert.Matches(code, new Regex(@"\(1009261,\s+1, 0x0200165B\)"), "Present setup");
            StringAssert.Matches(code, new Regex(@"\(1009261,\s+8, 0x06002975\)"), "Present icon");
            StringAssert.Contains(code, "'Open this present to see what is inside.'");
            Assert.IsFalse(code.Contains("weenie_properties_emote"), "no Use emote: it would pay a second reward");
        }

        [TestMethod]
        public void TheChristmasProfile_WiresTheTreePresentsLightsAndOneBonusPerList()
        {
            var r = ChristmasProfile();

            Assert.AreEqual(Crate, r.GetProperty("successCrateWcid").GetUInt32());
            Assert.AreEqual(1002601u, r.GetProperty("consolationCrateWcid").GetUInt32());
            Assert.AreEqual(Tree, r.GetProperty("cacheWcid").GetUInt32());
            CollectionAssert.AreEqual(new[] { Tree }, r.GetProperty("cacheWcids").EnumerateArray().Select(e => e.GetUInt32()).ToArray());

            var standard = JsonDocument.Parse(File.ReadAllText(Path.Combine(ContentDir(), "events", "axes", "rewards.json")))
                .RootElement.GetProperty("rewards").EnumerateArray().Single(x => x.GetProperty("id").GetString() == "standard");

            foreach (var key in new[] { "participantsPerCache", "cacheCount", "claimWindowSeconds", "coalWcid", "gateByCharacter", "gateByAccount", "gateByIp" })
                Assert.AreEqual(standard.GetProperty(key).ToString(), r.GetProperty(key).ToString(), key);

            Assert.IsTrue(System.Text.Json.Nodes.JsonNode.DeepEquals(
                    System.Text.Json.Nodes.JsonNode.Parse(standard.GetProperty("pool").GetRawText()),
                    System.Text.Json.Nodes.JsonNode.Parse(r.GetProperty("pool").GetRawText())),
                "the pool is the standard pool (every entry, weight and quantity)");

            var decor = r.GetProperty("cacheDecor").EnumerateArray().ToList();
            var lights = decor.Where(d => Lights.Contains(d.GetProperty("wcid").GetUInt32())).ToList();
            var presents = decor.Where(d => Presents.Contains(d.GetProperty("wcid").GetUInt32())).ToList();

            Assert.AreEqual(decor.Count, lights.Count + presents.Count, "only the Christmas decor");
            Assert.AreEqual(30, lights.Count, "the 3x tree carries about 2.25 times the 14 lights of the 2x tree");
            Assert.AreEqual(9, presents.Count);
            Assert.AreEqual(Lights.Length, lights.Select(d => d.GetProperty("wcid").GetUInt32()).Distinct().Count(), "all four light colours");
            Assert.AreEqual(Presents.Length, presents.Select(d => d.GetProperty("wcid").GetUInt32()).Distinct().Count(), "all four present colours");
            Assert.IsTrue(presents.Select(d => d.GetProperty("scale").GetDouble()).Distinct().Count() >= 5, "mixed present sizes");
            Assert.IsTrue(presents.Select(d => d.GetProperty("yaw").GetDouble()).Distinct().Count() >= 5, "mixed present yaw");
            Assert.IsTrue(lights.Select(d => d.GetProperty("dz").GetDouble()).Zip(lights.Select(d => d.GetProperty("dz").GetDouble()).Skip(1), (a, b) => b > a).All(x => x),
                "the lights climb");

            var groups = r.GetProperty("bonusPickGroups").EnumerateArray().ToList();

            CollectionAssert.AreEqual(new[] { "wearable", "decor", "consumable" }, groups.Select(g => g.GetProperty("name").GetString()).ToArray());

            var expected = new Dictionary<string, uint[]>
            {
                ["wearable"] = new uint[] { 22883, 30741, 1009272, 32162, 32167 },
                ["decor"] = new uint[] { 22873, 52576, 52581, 52577, 52582, 36922, 34404, 22730, 36909, 13204, 13226, 13205, 22851, 34402, 34405, 34407, 34403 },
                ["consumable"] = new uint[] { 14765, 14763, 23126, 25781 },
            };

            foreach (var g in groups)
            {
                var name = g.GetProperty("name").GetString();
                var entries = g.GetProperty("entries").EnumerateArray().ToList();

                Assert.AreEqual(1, g.GetProperty("count").GetInt32(), name);
                CollectionAssert.AreEqual(expected[name], entries.Select(e => e.GetProperty("wcid").GetUInt32()).ToArray(), name);
                Assert.IsTrue(entries.All(e => e.GetProperty("qty").GetInt32() == 1 && e.GetProperty("weight").GetDouble() == 1.0), $"{name}: equal weights, qty 1");
            }
        }

        private static readonly uint[] TuskerClones = { 1009262, 1009263, 1009264, 1009265, 1009266 };
        private static readonly uint[] SnowmanClones = { 1009267, 1009268, 1009269, 1009270, 1009271 };

        [TestMethod]
        public void TheSnowmanClones_AggroAt30Metres_ThroughVisualAwarenessRange()
        {
            // Monster_Awareness: wake-up and targeting read PropertyFloat 31 (VisualAwarenessRange); AuralAwarenessRange (32) falls back to it.
            // An explicit 32 row below 30 would cap the alert radius, so it must be absent or at least 30.
            foreach (var wcid in SnowmanClones)
            {
                var floats = Section(CodeOnly(Sql(wcid)), "float");
                var visual = Regex.Match(floats, $@"\({wcid},\s+31,\s+([0-9.]+)\)");
                Assert.IsTrue(visual.Success, $"{wcid}: VisualAwarenessRange row");
                Assert.AreEqual(30.0, double.Parse(visual.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture), $"{wcid}: visual range");

                var aural = Regex.Match(floats, $@"\({wcid},\s+32,\s+([0-9.]+)\)");
                var effectiveAural = aural.Success ? double.Parse(aural.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : 30.0;
                Assert.IsTrue(effectiveAural >= 30.0, $"{wcid}: aural range must not cap the 30 m aggro");
            }
        }

        [TestMethod]
        public void TheMinionClones_AreAttackableCreatures_FlaggedIntoTheirCatalogFamilies_WithDistinctClassNames()
        {
            var names = new HashSet<string>();

            foreach (var wcid in TuskerClones.Concat(SnowmanClones))
            {
                var sql = Sql(wcid);
                var code = CodeOnly(sql);
                var family = TuskerClones.Contains(wcid) ? "snow_tusker" : "snowman_winter";

                StringAssert.Contains(sql, "-- @owner: world-events-christmas");
                StringAssert.Contains(sql, $"-- @owns: wcid:{wcid}");
                StringAssert.Contains(code, $"VALUES ({wcid}, 'ace{wcid}-");
                StringAssert.Contains(code, "', 10, '0001-01-01 00:00:00')");
                Assert.IsTrue(Regex.IsMatch(code, $@"\({wcid}, 19, True\)"), $"{wcid}: PropertyBool 19 Attackable must be True");
                Assert.IsTrue(Regex.IsMatch(code, $@"\({wcid}, 9028, True\)"), $"{wcid}: PropertyBool 9028 WorldEventCreature must be True");
                Assert.IsTrue(Regex.IsMatch(code, $@"\({wcid}, 9010, '{family}'\)"), $"{wcid}: PropertyString 9010 WorldEventFamily must be {family}");
                Assert.IsTrue(Regex.IsMatch(code, $@"\({wcid}, 9043, [0-2]\)"), $"{wcid}: PropertyInt 9043 WorldEventRole must be 0..2");
                Assert.IsTrue(names.Add(Regex.Match(code, @"'(ace\d+-[a-z]+)'").Groups[1].Value), $"{wcid}: duplicate class name");
            }

            // The clones join the catalog through the weenie scan, never a species table: a species table is also a Threads family,
            // which moves the Threads goldens and the weak-point census.
            var axes = Path.Combine(ContentDir(), "events", "axes");

            Assert.IsFalse(File.Exists(Path.Combine(axes, "species", "snow_tusker.json")));
            Assert.IsFalse(File.Exists(Path.Combine(axes, "species", "snowman_winter.json")));

            var families = File.ReadAllText(Path.Combine(axes, "families.json"));
            StringAssert.Contains(families, "\"id\": \"snow_tusker\"");
            StringAssert.Contains(families, "\"id\": \"snowman_winter\"");
        }

        /// <summary>The weenie rows of a unit as a Weenie, for the tools' decisions: ints, and the name/type only.</summary>
        private static ACE.Entity.Models.Weenie WeenieFromSql(uint wcid, bool withWorkmanship = true)
        {
            var code = CodeOnly(Sql(wcid));
            var ints = new Dictionary<ACE.Entity.Enum.Properties.PropertyInt, int>();

            foreach (Match m in Regex.Matches(Section(code, "int"), @"\(" + wcid + @",\s+(\d+),\s+(-?\d+)\)"))
                ints[(ACE.Entity.Enum.Properties.PropertyInt)int.Parse(m.Groups[1].Value)] = int.Parse(m.Groups[2].Value);

            if (!withWorkmanship)
                ints.Remove(ACE.Entity.Enum.Properties.PropertyInt.ItemWorkmanship);

            return new ACE.Entity.Models.Weenie
            {
                WeenieClassId = wcid,
                WeenieType = ACE.Entity.Enum.WeenieType.Clothing,
                PropertiesString = new Dictionary<ACE.Entity.Enum.Properties.PropertyString, string> { { ACE.Entity.Enum.Properties.PropertyString.Name, "Holiday Sweater" } },
                PropertiesInt = ints,
            };
        }

        private static ACE.Server.WorldObjects.WorldObject SweaterObject(bool withWorkmanship = true)
            => new ACE.Server.WorldObjects.Clothing(WeenieFromSql(Sweater, withWorkmanship), new ACE.Entity.ObjectGuid(0x7F7A0001));

        [TestMethod]
        public void TheHolidaySweater_IsASpelllessUnrestrictedClone_OfTheRetailSweater()
        {
            var code = CodeOnly(Sql(Sweater));
            var ints = Section(code, "int");

            StringAssert.Contains(code, "VALUES (1009272, 'ace1009272-holidaysweater', 2,");
            StringAssert.Matches(ints, new Regex(@"\(1009272,\s+28,\s+100\)"), "ArmorLevel 100");
            Assert.IsFalse(code.Contains("weenie_properties_spell_book"), "no spells");
            Assert.IsFalse(Regex.IsMatch(ints, @"\(1009272,\s+(106|107|108|109|18),"), "no spellcraft, mana, difficulty or magical glow");
            Assert.IsFalse(Regex.IsMatch(Section(code, "float"), @"\(1009272,\s+5,"), "no ManaRate");
            Assert.IsFalse(Regex.IsMatch(ints, @"\(1009272,\s+(158|159|160),"), "no wield requirement (the retail level-180 gate is removed)");
            StringAssert.Contains(code, "'Holiday Sweater'");

            var groups = ChristmasProfile().GetProperty("bonusPickGroups").EnumerateArray().ToDictionary(g => g.GetProperty("name").GetString(), g => g.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("wcid").GetUInt32()).ToList());

            CollectionAssert.Contains(groups["wearable"], Sweater);
            CollectionAssert.DoesNotContain(groups["wearable"], 52580u, "the retail sweater is not the reward");
            CollectionAssert.DoesNotContain(groups["consumable"], 5759u, "no Fruitcake");
        }

        /// <summary>
        /// The armor Main Reduction Tool (42622; the fork copy 1004316 aliases to it) decides from the TARGET alone (Tailoring.ReductionResult:
        /// ItemWorkmanship, then ValidLocations). The Armor Tailoring Kit (41956; fork 1004315) maps the target's ValidLocations to an
        /// intermediate (GetArmorWCID) and both tools' TargetType must cover the sweater's ItemType. Neither reads a cook_book row.
        /// </summary>
        [TestMethod]
        public void TheHolidaySweater_WorksWithTheArmorMainReductionTool_AndTheArmorTailoringKit()
        {
            var sweater = SweaterObject();

            var reduced = ACE.Server.Entity.Tailoring.ReductionResult(sweater, ACE.Server.Entity.Tailoring.ReductionTool.Main);

            Assert.IsNotNull(reduced, "the Main Reduction Tool accepts the sweater");
            Assert.AreEqual(ACE.Entity.Enum.EquipMask.ChestArmor, reduced.Value.validLocations);
            Assert.AreEqual(ACE.Entity.Enum.CoverageMask.OuterwearChest, reduced.Value.clothingPriority);

            Assert.AreEqual(ACE.Server.Entity.Tailoring.WingedCoat, ACE.Server.Entity.Tailoring.GetArmorWCID(sweater.ValidLocations ?? 0), "the tailoring kit has an intermediate for the sweater's locations");

            var itemType = (int)sweater.ItemType;

            foreach (var tool in new uint[] { 1004315, 1004316 })
            {
                var target = int.Parse(Regex.Match(Section(CodeOnly(Sql(tool)), "int"), @"\(" + tool + @",\s+94,\s+(\d+)\)").Groups[1].Value);

                Assert.AreEqual(itemType, target & itemType, $"tool {tool} TargetType {target} covers the sweater's ItemType {itemType}");
            }

            // negative control: the retail sweater has no ItemWorkmanship, and the same decision refuses it
            Assert.IsNull(ACE.Server.Entity.Tailoring.ReductionResult(SweaterObject(withWorkmanship: false), ACE.Server.Entity.Tailoring.ReductionTool.Main), "without ItemWorkmanship the Main Reduction Tool refuses");
        }

        private static string Section(string code, string table)
        {
            var m = Regex.Match(code, @"INSERT INTO `weenie_properties_" + table + @"`.*?;", RegexOptions.Singleline);
            return m.Success ? m.Value : "";
        }

        [TestMethod]
        public void EveryChristmasCreature_IsAHostileMonster_NotAPeacefulDonor()
        {
            // The snowman clones were copied from retail peaceful donors (Tolerance Retaliate / Appraise / NoAttack, a RubberGlue
            // PlayerKillerStatus), so the minions stood still. A hostile monster has no Tolerance, an Unprotected or absent
            // PlayerKillerStatus, is Attackable, and is not AiImmobile.
            foreach (var wcid in new[] { Boss }.Concat(TuskerClones).Concat(SnowmanClones))
            {
                var code = CodeOnly(Sql(wcid));
                var ints = Section(code, "int");
                var bools = Section(code, "bool");

                Assert.IsTrue(ints.Length > 0 && bools.Length > 0, $"{wcid}: guard - the int and bool sections were found");

                foreach (Match m in Regex.Matches(ints, @"\(" + wcid + @",\s*67,\s*(-?\d+)\)"))
                    Assert.AreEqual(0, int.Parse(m.Groups[1].Value), $"{wcid}: Tolerance (PropertyInt 67) must be absent or 0");

                foreach (Match m in Regex.Matches(ints, @"\(" + wcid + @",\s*134,\s*(-?\d+)\)"))
                {
                    var pk = int.Parse(m.Groups[1].Value);
                    Assert.AreEqual(0, pk & (0x01 | 0x02 | 0x10), $"{wcid}: PlayerKillerStatus {pk} must not be Protected, NPK or RubberGlue");
                }

                StringAssert.Matches(bools, new Regex(@"\(" + wcid + @",\s*19,\s*True\s*\)"), $"{wcid}: Attackable");
                Assert.IsFalse(Regex.IsMatch(bools, @"\(" + wcid + @",\s*52,\s*True"), $"{wcid}: AiImmobile");
            }
        }

        [TestMethod]
        public void TheMinionClones_CarryNoDormantLoot_NoDebuffs_AndNoVendorResidue()
        {
            foreach (var wcid in TuskerClones.Concat(SnowmanClones))
            {
                var code = CodeOnly(Sql(wcid));

                Assert.IsFalse(Regex.IsMatch(Section(code, "create_list"), $@"\({wcid},\s+9,"), $"{wcid}: no death-treasure create-list rows (destination 9)");
            }

            Assert.IsFalse(Regex.IsMatch(Section(CodeOnly(Sql(1009270)), "spell_book"), @"\(1009270,\s+3866,"), "Abominable Snowman: no Glacial Speed");
            Assert.IsFalse(Regex.IsMatch(Section(CodeOnly(Sql(1009266)), "spell_book"), @"\(1009266,\s+4312,"), "Tusker Heaver: no Imperil Other");
            StringAssert.Contains(Sql(1009265), "51436", "the Snow Tuskie keeps its Frozen Coconut");

            foreach (var wcid in new uint[] { 1009267, 1009268, 1009269 })
            {
                var code = CodeOnly(Sql(wcid));
                var ints = Section(code, "int");

                StringAssert.Matches(ints, new Regex($@"\({wcid},\s+16,\s+1\)"), $"{wcid}: ItemUseable No");
                Assert.IsFalse(Regex.IsMatch(ints, $@"\({wcid},\s+(74|75|76|126|127),"), $"{wcid}: no merchandise or vendor-happiness ints");
                Assert.IsFalse(Regex.IsMatch(Section(code, "create_list"), $@"\({wcid},\s+4,"), $"{wcid}: no Shop create-list rows");
                var categories = Regex.Matches(code, @"INSERT INTO `weenie_properties_emote` \([^)]*\)\s*VALUES \(" + wcid + @",\s+(\d+),").Select(m => m.Groups[1].Value).ToList();

                if (wcid != 1009269)
                    Assert.IsTrue(categories.Count > 0, $"{wcid}: guard - the emote sets were found (the Jolly Snowman donor has only Vendor sets, so none remain)");
                CollectionAssert.DoesNotContain(categories, "2", $"{wcid}: no Vendor emote sets");
                Assert.IsFalse(code.Contains("weenie_properties_generator"), $"{wcid}: no generator");
            }

            // The Jolly Snowman donor has 2 damage and no skills; it takes the Snowman's, so it is a real minion.
            StringAssert.Contains(Section(CodeOnly(Sql(1009269)), "skill"), "(1009269, 6,");
            StringAssert.Contains(Section(CodeOnly(Sql(1009269)), "body_part"), ", 45,");
        }

        /// <summary>A present is about 2.0 m x scale across (setup 0x0200165B): its inner edge must clear the 3x tree's 3.6 m card tips.</summary>
        [TestMethod]
        public void ThePresents_StandClearOfTheThreeTimesTreeBase()
        {
            var presents = ChristmasProfile().GetProperty("cacheDecor").EnumerateArray().Where(d => Presents.Contains(d.GetProperty("wcid").GetUInt32())).ToList();

            Assert.AreEqual(9, presents.Count);

            foreach (var d in presents)
            {
                var r = Math.Sqrt(d.GetProperty("dx").GetDouble() * d.GetProperty("dx").GetDouble() + d.GetProperty("dy").GetDouble() * d.GetProperty("dy").GetDouble());
                var halfSize = 1.0 * d.GetProperty("scale").GetDouble();

                Assert.IsTrue(r - halfSize >= 4.5, $"present at {r:0.0} m (half size {halfSize:0.0}) overlaps the tree's 3.6 m base");
                Assert.IsTrue(r <= 11.5, $"present at {r:0.0} m is out of the tree's 12 m use radius");
            }
        }

        /// <summary>
        /// The tree (setup 0x02000BD1, DefaultScale 2.0) is two parts of two crossed cards each: part 0 is unrotated (cards along local X, half
        /// width 2.4 m, and local Y, 2.08 m) and part 1 is turned -45 degrees about Z (cards along -45 and 45 degrees). So the card planes sit at
        /// 0, 45, 90 and 135 degrees in the tree's frame, the tree is 12.96 m tall, and the lights (offsets are in the cache's frame) must lie on
        /// those planes, inside the foliage, rise to near the tip and taper in.
        /// </summary>
        [TestMethod]
        public void TheTreeLights_LieOnTheCardPlanes_AndTaperUpToTheTip()
        {
            var halfWidth = new Dictionary<int, double> { [0] = 3.6, [90] = 3.12, [45] = 3.12, [135] = 3.6 };
            var lights = ChristmasProfile().GetProperty("cacheDecor").EnumerateArray().Where(d => Lights.Contains(d.GetProperty("wcid").GetUInt32())).ToList();
            var parts = new HashSet<int>();
            var radii = new List<double>();
            var previousZ = -1.0;

            foreach (var d in lights)
            {
                double dx = d.GetProperty("dx").GetDouble(), dy = d.GetProperty("dy").GetDouble(), dz = d.GetProperty("dz").GetDouble();
                var r = Math.Sqrt(dx * dx + dy * dy);
                var angle = (int)Math.Round(((Math.Atan2(dy, dx) * 180.0 / Math.PI) + 360.0) % 180.0);

                Assert.IsTrue(halfWidth.ContainsKey(angle), $"light at ({dx}, {dy}) is not on a card plane (angle {angle})");
                Assert.AreEqual(angle, ((Math.Atan2(dy, dx) * 180.0 / Math.PI) + 360.0) % 180.0, 0.6, $"({dx}, {dy}) is off its card plane");
                Assert.IsTrue(r <= 0.8 * halfWidth[angle] * Math.Pow(1.0 - dz / 12.96, 0.8) + 0.02, $"light at height {dz} is outside the foliage ({r} m out)");
                Assert.IsTrue(dz > previousZ, "lights rise");

                previousZ = dz;
                parts.Add(angle == 0 || angle == 90 ? 0 : 1);
                radii.Add(r);
            }

            CollectionAssert.AreEquivalent(new[] { 0, 1 }, parts.ToList(), "both cards of the tree carry lights");
            Assert.IsTrue(previousZ >= 10.0 && previousZ + 1.27 <= 12.75, "the top light is near the tip, and its glow (about 1.27 m) stays under the 12.96 m tip");
            Assert.IsTrue(radii.Last() < 0.8, "the top light sits close to the axis");
            Assert.IsTrue(radii.First() > radii.Last() * 3, "the lights taper in");
        }

        [TestMethod]
        public void TheRegistryFragmentReservesTheBlock_AndEveryUnitStaysInsideIt()
        {
            var row = File.ReadAllLines(Path.Combine(ContentDir(), "wcid-registry.d", "wcid-1009250.tsv")).Single(l => l.StartsWith("wcid\t"));
            var cols = row.Split('\t');

            Assert.AreEqual("1009250", cols[1]);
            Assert.AreEqual("1009279", cols[2]);
            Assert.AreEqual("world-events-christmas", cols[4]);

            foreach (var wcid in new[] { Boss, Ball, Tree, Crate }.Concat(Lights).Concat(Presents).Concat(TuskerClones).Concat(SnowmanClones).Concat(new[] { Sweater }))
            {
                Assert.IsTrue(wcid >= 1009250 && wcid <= 1009279, wcid.ToString());
                StringAssert.Contains(Sql(wcid), "-- @owner: world-events-christmas");
                StringAssert.Contains(Sql(wcid), $"-- @owns: wcid:{wcid}");
            }
        }
    }
}
