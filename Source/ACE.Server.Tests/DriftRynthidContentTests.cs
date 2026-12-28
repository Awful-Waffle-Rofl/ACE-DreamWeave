using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Managers;
using ACE.Server.WorldObjects;
using ACE.Server.Entity;
using ACE.Server.WeaponMods;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Content pins for the Drift Rynthid Stone (Drift Tier: The Curator reward). Pure file and regex parsing of the committed SQL, same idiom
    /// as DriftAtlanContentTests: the 10 cook_book pairs and their recipes (name, workmanship 10, the 9080 flag, the already-Drift requirement,
    /// destroy source 1 / target 0), the stone and the Summoner wand weenies, the generator and its placement, and the Morgethais payout.
    /// </summary>
    [TestClass]
    public class DriftRynthidContentTests
    {
        private const int Stone = 1008803;
        private const int SummonerWand = 1008804;
        private const int Generator = 1008805;
        private const int FirstRecipe = 1005520;

        private const string SuccessText = "The stone dissolves into the weapon, and the Drift awakens within it.";
        private const string AlreadyDriftText = "This weapon already carries the Drift.";

        /// <summary>Target wcid, then the exact name the weapon has before the stone (the recipe prefixes "Drift ").</summary>
        private static readonly (int Wcid, string Name)[] Targets =
        {
            (51965, "Rynthid Tentacle Dagger"),
            (51966, "Rynthid Tentacle Mace"),
            (51967, "Rynthid Tentacle Spear"),
            (51968, "Rynthid Tentacle Greatspear"),
            (51988, "Rynthid Tentacle Bow"),
            (51989, "Rynthid Tentacle Wand"),
            (51990, "Life-attuned Rynthid Tentacle Wand"),
            (51991, "Nether-attuned Rynthid Tentacle Wand"),
            (1005168, "Rynthid Tentacle Wand"),
            (SummonerWand, "Rynthid Tentacle Summoner Wand"),
        };

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            TestGameTables.EnsureInitialized();
            DefaultPropertyManager.LoadDefaultProperties();
        }

        // ---- helpers ----

        private static string FindContentDir()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);

            while (dir != null)
            {
                var candidate = Path.Combine(dir.FullName, "Content");

                if (Directory.Exists(candidate) && Directory.Exists(Path.Combine(candidate, "sql", "recipes")))
                    return candidate;

                dir = dir.Parent;
            }

            Assert.Fail($"Could not locate the repo's Content/ directory by walking up from {AppContext.BaseDirectory}.");
            return null;
        }

        private static string ReadContent(params string[] parts) =>
            File.ReadAllText(Path.Combine(new[] { FindContentDir() }.Concat(parts).ToArray())).Replace("\r\n", "\n");

        private static string ReadWeenie(int wcid)
        {
            var dir = Path.Combine(FindContentDir(), "sql", "weenies");
            var file = Directory.EnumerateFiles(dir, wcid + " *.sql").OrderBy(f => f, StringComparer.Ordinal).FirstOrDefault();
            Assert.IsNotNull(file, $"no weenie file for {wcid}");
            return File.ReadAllText(file).Replace("\r\n", "\n");
        }

        private static string StripBlockComments(string sql) => Regex.Replace(sql, @"/\*.*?\*/", "", RegexOptions.Singleline);

        /// <summary>The recipe SQL cut into one section per "-- recipe N:" marker.</summary>
        private static Dictionary<int, string> RecipeSections()
        {
            var text = StripBlockComments(ReadContent("sql", "recipes", "DriftRynthidStone.sql"));
            var parts = Regex.Split(text, @"-- recipe (\d+):");
            var sections = new Dictionary<int, string>();

            for (var i = 1; i < parts.Length; i += 2)
                sections[int.Parse(parts[i])] = parts[i + 1];

            return sections;
        }

        private static string RecipeSql() => StripBlockComments(ReadContent("sql", "recipes", "DriftRynthidStone.sql"));

        // ---- recipes and cook_book ----

        [TestMethod]
        public void CookBook_HasExactlyTheTenStonePairs_EachToItsOwnRecipe()
        {
            var sql = RecipeSql();
            var rows = Regex.Matches(sql, @"\((\d+), (\d+), (\d+), (\d+), '[^']*'\)")
                .Cast<Match>()
                .Select(m => (Id: int.Parse(m.Groups[1].Value), Recipe: int.Parse(m.Groups[2].Value), Source: int.Parse(m.Groups[3].Value), Target: int.Parse(m.Groups[4].Value)))
                .ToList();

            Assert.AreEqual(Targets.Length, rows.Count);

            for (var i = 0; i < Targets.Length; i++)
            {
                var row = rows[i];
                Assert.AreEqual(FirstRecipe + i, row.Id, $"cook_book id of row {i}");
                Assert.AreEqual(FirstRecipe + i, row.Recipe, $"cook_book recipe of row {i}");
                Assert.AreEqual(Stone, row.Source, $"cook_book source of row {i}");
                Assert.AreEqual(Targets[i].Wcid, row.Target, $"cook_book target of row {i}");
            }
        }

        [TestMethod]
        public void EveryRecipe_IsAZeroSkillInPlaceTransform_ThatConsumesOnlyTheStone()
        {
            var sql = RecipeSql();
            var matches = Regex.Matches(sql,
                @"\(\s*(\d{7}), 0, (\d+), (\d+), (\d+),\s*(\d+), (\d+), '([^']*)',\s*(\d+), (\d+), '([^']*)',\s*(\d+), (\d+), '[^']*',\s*(\d+), (\d+), '[^']*',");

            Assert.AreEqual(Targets.Length, matches.Count);

            for (var i = 0; i < Targets.Length; i++)
            {
                var g = matches[i].Groups;
                Assert.AreEqual(FirstRecipe + i, int.Parse(g[1].Value));
                Assert.AreEqual("0", g[2].Value, "skill 0 so the roll cannot fail");
                Assert.AreEqual("0", g[3].Value, "difficulty 0 so the roll cannot fail");
                Assert.AreEqual("0", g[4].Value, "salvage_Type 0 (not tinkering)");
                Assert.AreEqual("0", g[5].Value, "no result item: the weapon is changed in place");
                Assert.AreEqual(SuccessText, g[7].Value);
                Assert.AreEqual("1", g[11].Value, "destroy source chance");
                Assert.AreEqual("1", g[12].Value, "destroy source amount");
                Assert.AreEqual("0", g[13].Value, "destroy target chance");
                Assert.AreEqual("0", g[14].Value, "destroy target amount");
            }
        }

        [TestMethod]
        public void EveryRecipe_SetsNameWorkmanshipTheDriftFlagAndIvoryableOnTheTarget()
        {
            var sections = RecipeSections();
            Assert.AreEqual(Targets.Length, sections.Count);

            for (var i = 0; i < Targets.Length; i++)
            {
                var rid = FirstRecipe + i;
                var text = sections[rid];

                // one mod, run on success
                Assert.AreEqual(1, Regex.Matches(text, @"INSERT INTO `recipe_mod` ").Count, $"recipe {rid} recipe_mod count");
                StringAssert.Contains(text, $"VALUES ({rid}, 1, 0, 0, 0, 0, 0, 0, 0);");

                // index 0 = SuccessTarget, enum 1 = SetValue, source 1
                StringAssert.Contains(text, $"INSERT INTO `recipe_mods_string` (`recipe_Mod_Id`, `index`, `stat`, `value`, `enum`, `source`)\nVALUES (@parent_id, 0, 1, 'Drift {Targets[i].Name}', 1, 1);");
                StringAssert.Contains(text, "INSERT INTO `recipe_mods_int` (`recipe_Mod_Id`, `index`, `stat`, `value`, `enum`, `source`)\nVALUES (@parent_id, 0, 105, 10, 1, 1);");
                StringAssert.Contains(text, "INSERT INTO `recipe_mods_bool` (`recipe_Mod_Id`, `index`, `stat`, `value`, `enum`, `source`)\nVALUES (@parent_id, 0, 9080, 1, 1, 1) \n     , (@parent_id, 0, 99, 1, 1, 1);");

                // nothing else is modified
                Assert.AreEqual(3, Regex.Matches(text, @"INSERT INTO `recipe_mods_").Count, $"recipe {rid} has no extra mod rows");
            }
        }

        [TestMethod]
        public void EveryBoolMod_TargetsTheWeapon_NotTheStone()
        {
            // recipe_mods_*.index is the ModificationType (RecipeManager.ModifyBool -> GetTargetMod), NOT a row ordinal:
            // 0 = SuccessTarget (the weapon), 1 = SuccessSource (the stone, which is destroyed). RecipeManager.ModifyBool needs a
            // Player (player.UpdateProperty), which cannot be built without a session, so the pin is on the SQL rows themselves.
            Assert.AreEqual(0, (int)ModificationType.SuccessTarget);

            foreach (var kv in RecipeSections())
            {
                var rows = Regex.Matches(kv.Value, @"\(@parent_id, (\d+), (\d+), 1, 1, 1\)").Cast<Match>()
                    .Where(m => m.Groups[2].Value == "9080" || m.Groups[2].Value == "99").ToList();
                Assert.AreEqual(2, rows.Count, $"recipe {kv.Key} bool mod rows (9080 and 99)");
                foreach (var m in rows)
                    Assert.AreEqual("0", m.Groups[1].Value, $"recipe {kv.Key} stat {m.Groups[2].Value} must use index 0 (SuccessTarget)");
            }
        }

        [TestMethod]
        public void EveryRecipe_RefusesATargetThatAlreadyCarriesTheDriftFlag()
        {
            var sections = RecipeSections();

            for (var i = 0; i < Targets.Length; i++)
            {
                var rid = FirstRecipe + i;

                // Target (index 0), PropertyBool 9080, value 1, CompareType.Equal (6): RecipeManager.VerifyRequirement fails the use when the property equals the value.
                StringAssert.Contains(sections[rid],
                    $"INSERT INTO `recipe_requirements_bool` (`recipe_Id`, `index`, `stat`, `value`, `enum`, `message`)\nVALUES ({rid}, 0, 9080, 1, 6, '{AlreadyDriftText}');");
            }
        }

        [TestMethod]
        public void RecipeEnumPins_MatchTheServerEnums()
        {
            Assert.AreEqual(6, (int)CompareType.Equal);
            Assert.AreEqual(0, (int)RequirementType.Target);
            Assert.AreEqual(0, (int)ModificationType.SuccessTarget);
            Assert.AreEqual(1, (int)ModificationOperation.SetValue);
            Assert.AreEqual(9080, (int)System.Enum.Parse<ACE.Entity.Enum.Properties.PropertyBool>("DriftAtlanWeapon"));
            Assert.AreEqual(105, (int)ACE.Entity.Enum.Properties.PropertyInt.ItemWorkmanship);
        }

        // ---- weenies ----

        [TestMethod]
        public void Stone_IsAttunedBondedAndUsableOnMeleeMissileAndCasters()
        {
            var sql = ReadWeenie(Stone);

            StringAssert.Contains(sql, "(1008803,  33,          1) /* Bonded");
            StringAssert.Contains(sql, "(1008803, 114,          1) /* Attuned");
            StringAssert.Contains(sql, "(1008803,  16,     524296) /* ItemUseable - SourceContainedTargetContained */");
            StringAssert.Contains(sql, "(1008803,  94,      33025) /* TargetType");
            StringAssert.Contains(sql, "(1008803,   1, 'Drift Rynthid Stone') /* Name */");
            StringAssert.Contains(sql, "'A shard of Drift-touched obsidian, humming with the Curator''s torment. Use it on a Rynthid weapon to awaken the Drift within it, opening the weapon to Tourmaline and Amethyst.') /* LongDesc */");
            Assert.AreEqual(33025, (int)(ItemType.MeleeWeapon | ItemType.MissileWeapon | ItemType.Caster));
        }

        [TestMethod]
        public void SummonerWand_IsASummonerFocusCaster_OnTheSharedRynthidPickupTimer()
        {
            var sql = ReadWeenie(SummonerWand);

            StringAssert.Contains(sql, "(1008804, 9099, True ) /* SummonerFocus */");
            StringAssert.Contains(sql, "(1008804,  33, 'TentacleWeaponPickup') /* Quest */");
            StringAssert.Contains(sql, "(1008804,   1, 'Rynthid Tentacle Summoner Wand') /* Name */");
            StringAssert.Contains(sql, "VALUES (1008804, 'ace1008804-rynthidtentaclesummonerwand', 35,");
            Assert.AreEqual(9099, (int)System.Enum.Parse<ACE.Entity.Enum.Properties.PropertyBool>("SummonerFocus"));

            // matches retail 51989: weenie type 35 (Caster), ItemType 32768, the five spells
            Assert.AreEqual((int)WeenieType.Caster, 35);
            StringAssert.Contains(sql, "(1008804,   1,      32768) /* ItemType - Caster */");
            Assert.AreEqual(32768, (int)ItemType.Caster);
            // Departure from retail 51989 (DamageType 16): no DamageType row. ElementalDamageMod matches retail's 1.16 since 2026-12-10 (pinned separately)
            Assert.IsFalse(Regex.IsMatch(sql, @"\(1008804,\s+45,"), "PropertyInt 45 DamageType is absent");
            StringAssert.Contains(sql, "(1008804, 152,    1.16) /* ElementalDamageMod");
            var spells = Regex.Matches(sql, @"\(1008804,\s+(\d+), 2\)").Cast<Match>().Select(m => int.Parse(m.Groups[1].Value)).ToArray();
            CollectionAssert.AreEqual(new[] { 3964, 4227, 4400, 4414, 6060 }, spells, "6075 War Magic Aptitude was swapped for 6060 Life Magic Aptitude (owner, 2026-12-04)");
        }

        [TestMethod]
        public void Generator_KeepsOneSummonerWandOnTheFloor_AndIsPlacedInTheRewardRoom()
        {
            var gen = ReadWeenie(Generator);

            StringAssert.Contains(gen, "(1008805, -1, 1008804, 60, 1, 1, 1, 1,");
            StringAssert.Contains(gen, "(1008805,  81,          1) /* MaxGeneratedObjects */");
            StringAssert.Contains(gen, "(1008805,  82,          1) /* InitGeneratedObjects */");
            StringAssert.Contains(gen, "(1008805,  41,      30) /* RegenerationInterval */");

            var placement = ReadContent("placements", "drift_rynthid_summoner_wand.sql");
            StringAssert.Contains(placement, "(0x75954FFF, 1008805, 0x59540147, 40, -19.9, -41.9, 1, 0, 0, 0, 0, NOW());");
        }

        // ---- 2026-12-04 wand fixes: the template patches and the held-item migration ----

        private const string WandMigration = "2026-12-04-00-Drift-Wands-Life-Aptitude-And-Health-Damage.sql";

        private static string ReadMigration()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "Database", "Updates", "Shard")))
                dir = dir.Parent;
            Assert.IsNotNull(dir, "Could not find Database/Updates/Shard by walking up from the test directory");
            return File.ReadAllText(Path.Combine(dir.FullName, "Database", "Updates", "Shard", WandMigration)).Replace("\r\n", "\n");
        }

        [TestMethod]
        public void SummonerWand_DropsWarAptitude_AndWieldsOnLifeMagic375()
        {
            var sql = StripBlockComments(ReadWeenie(SummonerWand));

            Assert.IsFalse(Regex.IsMatch(sql, @"\(1008804,\s+6075,"), "6075 Legendary War Magic Aptitude is gone");
            StringAssert.Contains(sql, "(1008804,  6060, 2)");
            // 2026-12-10 owner ruling: wield skill is Life Magic; RawSkill and 375 are unchanged
            Assert.AreEqual(33, (int)Skill.LifeMagic);
            Assert.IsTrue(Regex.IsMatch(sql, @"\(1008804,\s+158,\s+2\)"), "WieldRequirements RawSkill kept");
            Assert.IsTrue(Regex.IsMatch(sql, @"\(1008804,\s+159,\s+33\)"), "WieldSkillType is Life Magic");
            Assert.IsFalse(Regex.IsMatch(sql, @"\(1008804,\s+159,\s+34\)"), "no War Magic wield skill");
            Assert.IsTrue(Regex.IsMatch(sql, @"\(1008804,\s+160,\s+375\)"), "WieldDifficulty 375 kept");
        }

        private static double WeenieElementalDamageMod(int wcid)
        {
            var m = Regex.Match(StripBlockComments(ReadWeenie(wcid)), @"\(" + wcid + @",\s+152,\s+([0-9.]+)\)");
            Assert.IsTrue(m.Success, $"{wcid} has an ElementalDamageMod row");
            return double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        }

        [TestMethod]
        public void SummonerWand_ElementalDamageMod_Is1_16_LikeTheWarAndNetherRynthidWands()
        {
            // 1.16 is the ace_world value of retail 51989 (War) and 51991 (Nether-attuned), read 2026-12-10
            Assert.AreEqual(1.16, WeenieElementalDamageMod(SummonerWand), 1e-9);
        }

        [TestMethod]
        public void SummonerWand_TemplateDamageMod_ReachesThePetDamagePath()
        {
            // The consumer: SummonerFocus.PetDealtMod on the wielder's combat pet, with the focus carrying the value the weenie file ships.
            SummonerTransferFixtures.Seed();
            try
            {
                var edm = WeenieElementalDamageMod(SummonerWand);
                var focus = SummonerFocusTests.Wand(true, edm);
                var pet = SummonerTransferFixtures.Pet(SummonerTransferFixtures.Owner(focus));
                var monster = SummonerTransferFixtures.Monster();

                // damage scale seeded at 1.0: 1 + 1.0 * (1.16 - 1)
                Assert.AreEqual(1.16, SummonerFocus.PetDealtMod(pet, monster), 1e-4);
            }
            finally
            {
                SummonerTransferFixtures.Restore();
            }
        }

        [TestMethod]
        public void DerubloomWandPatch_SetsHealthDamage_OnlyOnWcids53331And53333()
        {
            var sql = StripBlockComments(ReadContent("sql", "patches", "derubloom_wand_health.sql"));
            var stmts = sql.Split('\n').Where(l => l.TrimStart().StartsWith("UPDATE", StringComparison.Ordinal)).ToArray();

            Assert.AreEqual(1, stmts.Length);
            StringAssert.Contains(stmts[0], "SET `value` = 128 WHERE `object_Id` IN (53331, 53333) AND `type` = 45");
            Assert.AreEqual(128, (int)DamageType.Health);
            Assert.AreEqual(64, (int)DamageType.Electric, "the retired value the migration guards on");
        }

        private const string WandFixMigration = "2026-12-10-00-Wand-Fixes-Summoner-Life-Wield-And-Derubloom-Health.sql";

        [TestMethod]
        public void WandFixMigration_RewritesOnlyTheExactOldValues_OnTheRightWcids()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "Database", "Updates", "Shard")))
                dir = dir.Parent;
            Assert.IsNotNull(dir);
            var sql = StripBlockComments(File.ReadAllText(Path.Combine(dir.FullName, "Database", "Updates", "Shard", WandFixMigration)).Replace("\r\n", "\n"));
            var updates = Regex.Split(sql, @"(?=\bUPDATE\b)").Where(p => p.TrimStart().StartsWith("UPDATE", StringComparison.Ordinal)).ToArray();

            Assert.AreEqual(3, updates.Length);

            var wield = updates.Single(u => u.Contains("SET bi.`value` = 33"));
            StringAssert.Contains(wield, "biota_properties_int");
            StringAssert.Contains(wield, "bi.`type` = 159");
            StringAssert.Contains(wield, "b.`weenie_Class_Id` = 1008804");
            StringAssert.Contains(wield, "bi.`value` = 34");
            Assert.AreEqual(34, (int)Skill.WarMagic);

            var edm = updates.Single(u => u.Contains("biota_properties_float"));
            StringAssert.Contains(edm, "SET bf.`value` = 1.16");
            StringAssert.Contains(edm, "bf.`type` = 152");
            StringAssert.Contains(edm, "b.`weenie_Class_Id` = 1008804");
            StringAssert.Contains(edm, "bf.`value` = 1;");

            var dmg = updates.Single(u => u.Contains("SET bi.`value` = 128"));
            StringAssert.Contains(dmg, "bi.`type` = 45");
            StringAssert.Contains(dmg, "b.`weenie_Class_Id` IN (53331, 53333)");
            StringAssert.Contains(dmg, "bi.`value` = 64");
        }

        [TestMethod]
        public void LifeAttunedWandPatch_SetsHealthDamage_OnlyOnWcid51990()
        {
            var sql = StripBlockComments(ReadContent("sql", "patches", "drift_life_attuned_wand_health.sql"));
            var stmts = sql.Split('\n').Where(l => l.TrimStart().StartsWith("UPDATE", StringComparison.Ordinal)).ToArray();

            Assert.AreEqual(1, stmts.Length);
            StringAssert.Contains(stmts[0], "SET `value` = 128 WHERE `object_Id` = 51990 AND `type` = 45");
            Assert.AreEqual(128, (int)DamageType.Health);
            Assert.AreEqual(1024, (int)DamageType.Nether, "the sibling 51991 shape this mirrors");
        }

        [TestMethod]
        public void WandMigration_SwapsSpellAndDamageType_WithNeverOverwriteGuards()
        {
            var sql = StripBlockComments(ReadMigration());
            var updates = Regex.Split(sql, @"(?=\bUPDATE\b)").Where(p => p.TrimStart().StartsWith("UPDATE", StringComparison.Ordinal)).ToArray();

            Assert.AreEqual(2, updates.Length);

            var del = Regex.Split(sql, @"(?=\bDELETE\b)").Single(p => p.TrimStart().StartsWith("DELETE", StringComparison.Ordinal));
            StringAssert.Contains(del, "biota_properties_enchantment_registry");
            StringAssert.Contains(del, "er.`spell_Id` = 6075");
            StringAssert.Contains(del, "c.`weenie_Class_Id` = 1008804");
            StringAssert.Contains(del, "er.`caster_Object_Id`");
            StringAssert.Contains(ReadMigration(), "re-wield the wand after the update");

            var spell = updates.Single(u => u.Contains("biota_properties_spell_book"));
            StringAssert.Contains(spell, "SET sb.`spell` = 6060");
            StringAssert.Contains(spell, "b.`weenie_Class_Id` = 1008804");
            StringAssert.Contains(spell, "sb.`spell` = 6075");
            Assert.IsFalse(spell.Contains("NOT EXISTS"), "no subquery on the target table (MySQL error 1093)");
            StringAssert.Contains(spell, "LEFT JOIN `biota_properties_spell_book` ex ON ex.`object_Id` = sb.`object_Id` AND ex.`spell` = 6060");
            StringAssert.Contains(spell, "ex.`object_Id` IS NULL");

            var dmg = updates.Single(u => u.Contains("biota_properties_int"));
            StringAssert.Contains(dmg, "SET bi.`value` = 128");
            StringAssert.Contains(dmg, "bi.`type` = 45");
            StringAssert.Contains(dmg, "b.`weenie_Class_Id` = 51990");
            StringAssert.Contains(dmg, "bi.`value` = 16");
        }

        [TestMethod]
        public void StoneRecipe_ForTheLifeAttunedWand_KeepsTheWcid_SoTheMigrationFiltersStillMatchStonedWands()
        {
            var parts = Regex.Split(RecipeSql(), @"-- recipe (\d+):");
            var idx = Array.IndexOf(parts, "1005526");
            Assert.IsTrue(idx >= 0);
            var block = parts[idx + 1];
            Assert.IsFalse(block.Contains("recipe_mods_did") || block.Contains("recipe_mod_instance"), "the stone changes no wcid");
            StringAssert.Contains(block, "recipe_mods_string");
        }

        // ---- Morgethais ----

        [TestMethod]
        public void MorgethaisPayout_GivesTheStoneAfterTheFiber_AndAsksForTwoPackSlots()
        {
            var sql = ReadContent("sql", "patches", "drift_curator_reward.sql");
            var lines = sql.Split('\n');

            var inq = lines.Single(l => l.Contains("/* InqPackSpace */"));
            Assert.AreEqual("2", TupleFields(inq)[16], "InqPackSpace amount (the Fiber plus the stone)");

            var fiber = Array.FindIndex(lines, l => l.Contains("/* GiveFiber */"));
            var give = Array.FindIndex(lines, l => l.Contains("/* Give Drift Rynthid Stone */"));
            var stamp = Array.FindIndex(lines, l => l.Contains("/* StampQuest */"));
            Assert.IsTrue(fiber >= 0 && give == fiber + 1 && stamp == give + 1, "Give directly follows GiveFiber, then StampQuest");

            var f = TupleFields(lines[give]);
            Assert.AreEqual("3", f[1], "order");
            Assert.AreEqual("3", f[2], "emote type Give");
            Assert.AreEqual("1008803", f[27], "weenie_Class_Id");
            Assert.AreEqual("1", f[28], "stack_Size");
            Assert.AreEqual("4", TupleFields(lines[stamp])[1], "StampQuest renumbered");

            StringAssert.Contains(sql, "'The Drifted Curator as well? Few could survive what you have faced. Take this stone, and let the Drift into a Rynthid weapon.'");
        }

        private static List<string> TupleFields(string line)
        {
            var start = line.IndexOf("(@parent_id", StringComparison.Ordinal);
            Assert.IsTrue(start >= 0, line);
            var end = line.IndexOf(") /*", start, StringComparison.Ordinal);
            if (end < 0)
                end = line.LastIndexOf(')');

            var body = line.Substring(start + 1, end - start - 1);
            var fields = new List<string>();
            var cur = new System.Text.StringBuilder();
            var quoted = false;

            foreach (var c in body)
            {
                if (c == '\'')
                    quoted = !quoted;

                if (c == ',' && !quoted)
                {
                    fields.Add(cur.ToString().Trim());
                    cur.Clear();
                }
                else
                    cur.Append(c);
            }

            fields.Add(cur.ToString().Trim());
            return fields;
        }

        // ---- TinkerLock: what a Drift weapon admits ----

        [TestMethod]
        public void DriftWeapon_AdmitsTourmalineAndAmethyst_AndRefusesIronSalvage()
        {
            bool Refused(MaterialType material) =>
                TinkerLock.IsRefused(targetLocked: false, targetIsDriftAtlan: true, sourceIsManaStone: false, hasCookbookRow: false,
                    sourceIsWeaponModMaterial: WeaponModManager.IsModMaterial(ItemType.TinkeringMaterial, material), weaponModsEnabled: true);

            Assert.IsFalse(Refused(MaterialType.Tourmaline), "Tourmaline");
            Assert.IsFalse(Refused(MaterialType.Amethyst), "Amethyst");
            Assert.IsTrue(Refused(MaterialType.Iron), "Iron salvage");
            Assert.IsTrue(Refused(MaterialType.Steel), "Steel salvage");
        }

        [TestMethod]
        public void StoneOnANotYetDriftRynthidWeapon_IsNotRefused_AndOnADriftOneStillPassesTheLockViaItsCookbookRow()
        {
            // not yet Drift: no 9080, no TinkerLocked, no mask -> the lock does not apply at all
            Assert.IsFalse(TinkerLock.IsRefused(targetLocked: false, targetIsDriftAtlan: false, sourceIsManaStone: false, hasCookbookRow: true,
                sourceIsWeaponModMaterial: false, weaponModsEnabled: true));

            // already Drift: the exact cook_book pair lets the stone through the lock, so the recipe requirement row is the only guard
            Assert.IsFalse(TinkerLock.IsRefused(targetLocked: false, targetIsDriftAtlan: true, sourceIsManaStone: false, hasCookbookRow: true,
                sourceIsWeaponModMaterial: false, weaponModsEnabled: true));
        }

        // ---- runtime path: the requirement check and the production TinkerLock ----

        [TestMethod]
        public void RequirementCheck_CompareTypeEqual_RefusesATrueFlag_AndPassesAbsentOrFalse()
        {
            var captured = new List<string>();
            var saved = RecipeManager.RequirementFailureSink;

            try
            {
                RecipeManager.RequirementFailureSink = (player, msg) => captured.Add(msg);

                Assert.IsFalse(RecipeManager.VerifyRequirement(null, CompareType.Equal, 1.0, 1.0, AlreadyDriftText));
                CollectionAssert.AreEqual(new[] { AlreadyDriftText }, captured);

                Assert.IsTrue(RecipeManager.VerifyRequirement(null, CompareType.Equal, null, 1.0, AlreadyDriftText), "absent flag");
                Assert.IsTrue(RecipeManager.VerifyRequirement(null, CompareType.Equal, 0.0, 1.0, AlreadyDriftText), "false flag");
                Assert.AreEqual(1, captured.Count, "a passing check sends nothing");
            }
            finally
            {
                RecipeManager.RequirementFailureSink = saved;
            }
        }

        private static uint nextGuid = 0x7DD00000;

        private static WorldObject MakeObject(uint wcid, string name, Dictionary<PropertyInt, int> ints, Dictionary<PropertyBool, bool> bools = null)
        {
            var weenie = new Weenie
            {
                WeenieClassId = wcid,
                WeenieType = WeenieType.Generic,
                PropertiesInt = ints,
                PropertiesBool = bools ?? new Dictionary<PropertyBool, bool>(),
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, name } },
            };

            return ACE.Server.Factories.WorldObjectFactory.CreateWorldObject(weenie, new ObjectGuid(nextGuid++));
        }

        [TestMethod]
        public void ProductionTinkerLock_OnADriftRynthidWand_RefusesIronSalvage_AndAdmitsTheStoneThroughItsCookbookRow()
        {
            var savedCookbook = TinkerLock.HasCookbookRow;

            try
            {
                PropertyManager.ModifyBool("weapon_mods_enabled", true);
                PropertyManager.ModifyBool("equipment_mods_enabled", true);

                var target = MakeObject(51989, "Drift Rynthid Tentacle Wand", new Dictionary<PropertyInt, int>(),
                    new Dictionary<PropertyBool, bool> { { PropertyBool.DriftAtlanWeapon, true } });
                var iron = MakeObject(20986, "Salvage", new Dictionary<PropertyInt, int>
                    { { PropertyInt.ItemType, (int)ItemType.TinkeringMaterial }, { PropertyInt.MaterialType, (int)MaterialType.Iron } });
                var stone = MakeObject(Stone, "Drift Rynthid Stone", new Dictionary<PropertyInt, int> { { PropertyInt.ItemType, (int)ItemType.Gem } });

                TinkerLock.HasCookbookRow = (src, tgt) => src == Stone && tgt == 51989;

                Assert.IsTrue(TinkerLock.IsRefused(iron, target), "iron salvage is refused");
                Assert.IsFalse(TinkerLock.IsRefused(stone, target), "the stone passes through its exact cook_book pair");
            }
            finally
            {
                TinkerLock.HasCookbookRow = savedCookbook;
                PropertyManager.ModifyBool("weapon_mods_enabled", DefaultPropertyManager.DefaultBooleanProperties["weapon_mods_enabled"].Item);
                PropertyManager.ModifyBool("equipment_mods_enabled", DefaultPropertyManager.DefaultBooleanProperties["equipment_mods_enabled"].Item);
            }
        }
    }
}
