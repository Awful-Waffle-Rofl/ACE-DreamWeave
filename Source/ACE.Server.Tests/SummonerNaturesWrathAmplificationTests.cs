using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity.Enum;
using ACE.Server.Entity;
using ACE.Server.Managers;
using ACE.Server.WorldObjects;

using static ACE.Server.Tests.SummonerTransferFixtures;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Nature's Wrath Amplification (retail 52756, recipe 9130: +0.01 PropertyFloat 152 ElementalDamageMod on a loot-generated caster)
    /// is usable on the loot-generated Summoner casters (Discord bug report 1580736090078453781, owner approved 2026-12-16). Two pins:
    /// the committed cook_book rows that make the pair reachable (recipe 9130 lives in the retail ace_world, so its mods are not in the
    /// repo), and the runtime consumer, the summon-damage term a focus's ElementalDamageMod feeds, which is what makes "+1% elemental
    /// damage" mean +1% pet damage on a summoner wand.
    /// </summary>
    [TestClass]
    public class SummonerNaturesWrathAmplificationTests
    {
        private const int Recipe = 9130;
        private const int Amplification = 52756;

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            TestGameTables.EnsureInitialized();
            DefaultPropertyManager.LoadDefaultProperties();
        }

        [TestInitialize]
        public void SeedKeys() => Seed();

        [TestCleanup]
        public void RestoreKeys() => Restore();

        private static string ContentDir()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);

            while (dir != null)
            {
                var candidate = Path.Combine(dir.FullName, "Content");

                if (Directory.Exists(Path.Combine(candidate, "sql", "recipes")))
                    return candidate;

                dir = dir.Parent;
            }

            Assert.Fail($"Could not locate the repo's Content/ directory by walking up from {AppContext.BaseDirectory}.");
            return null;
        }

        private static string CookbookSql() =>
            Regex.Replace(File.ReadAllText(Path.Combine(ContentDir(), "sql", "recipes", "SummonerCasterCookbook.sql")).Replace("\r\n", "\n"), @"/\*.*?\*/", "", RegexOptions.Singleline);

        [TestMethod]
        public void CookBook_pairs_the_amplification_with_each_summoner_caster()
        {
            // (id, recipe, source, target) tuples from the INSERT, comments stripped
            var rows = Regex.Matches(CookbookSql(), @"\(\s*(\d+),\s*(\d+),\s*(\d+),\s*(\d+),\s*'[^']*'\s*\)")
                .Cast<Match>()
                .Select(m => (Id: int.Parse(m.Groups[1].Value), Recipe: int.Parse(m.Groups[2].Value), Source: int.Parse(m.Groups[3].Value), Target: int.Parse(m.Groups[4].Value)))
                .Where(r => r.Recipe == Recipe)
                .OrderBy(r => r.Target)
                .ToArray();

            CollectionAssert.AreEqual(new[] { 1008550, 1008551, 1008552 }, rows.Select(r => r.Target).ToArray(), "Summoner Sceptre, Baton and Staff");
            Assert.IsTrue(rows.All(r => r.Source == Amplification), "source is Nature's Wrath Amplification 52756");
            CollectionAssert.AreEqual(new[] { 1005530, 1005531, 1005532 }, rows.Select(r => r.Id).ToArray());
        }

        [TestMethod]
        public void CookBook_ids_sit_inside_the_units_owned_and_registered_blocks()
        {
            var sql = File.ReadAllText(Path.Combine(ContentDir(), "sql", "recipes", "SummonerCasterCookbook.sql")).Replace("\r\n", "\n");
            StringAssert.Contains(sql, "-- @owns: cookbook:1005510-1005519, cookbook:1005530-1005539");
            StringAssert.Contains(sql, "DELETE FROM `cook_book` WHERE `id` BETWEEN 1005530 AND 1005539;");

            var fragment = File.ReadAllText(Path.Combine(ContentDir(), "wcid-registry.d", "cookbook-1005530.tsv")).Split('\t');
            Assert.AreEqual("cookbook", fragment[0]);
            Assert.AreEqual("1005530", fragment[1]);
            Assert.AreEqual("1005539", fragment[2]);
            Assert.AreEqual("summoner-casters", fragment[4]);
        }

        [TestMethod]
        public void The_amplified_elemental_damage_mod_reaches_the_pets_damage()
        {
            var monster = Monster();

            // the recipe adds 0.01 to a Summoner caster's 1.0 ElementalDamageMod (weenies 1008550-1008552)
            var plain = Pet(Owner(SummonerFocusTests.Wand(true, edm: 1.0)));
            var amplified = Pet(Owner(SummonerFocusTests.Wand(true, edm: 1.0 + 0.01)));

            AssertNear(1.0, SummonerFocus.PetDealtMod(plain, monster), 1e-6, "an unamplified 1.0 focus adds nothing");
            AssertNear(1.01, SummonerFocus.PetDealtMod(amplified, monster), 1e-6, "+0.01 elemental damage is +1% pet damage at summoner_pet_damage_scale 1.0");
        }
    }
}
