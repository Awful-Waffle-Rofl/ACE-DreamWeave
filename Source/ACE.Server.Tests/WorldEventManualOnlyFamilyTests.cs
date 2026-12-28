using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using ACE.Server.WorldEvents;
using ACE.Server.WorldEvents.Defs;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// A family flagged manualOnly in families.json (FamilyDef.ManualOnly) is never drawn by a random composition, as either half
    /// of a pair, in the ordinary or the Battle draw; a pinned family still resolves. Every random-draw test has a positive control
    /// with the flag absent, so it cannot pass by the family simply never being eligible.
    /// </summary>
    [TestClass]
    public class WorldEventManualOnlyFamilyTests
    {
        private const string Snow = "snowlike";

        private static string FamiliesJson(bool manualOnly) =>
            @"{ ""families"": [ { ""id"": ""emberwrought"", ""displayName"": ""the Emberwrought"" }, " +
            @"{ ""id"": ""frostbound"", ""displayName"": ""the Frostbound"" }, " +
            @"{ ""id"": """ + Snow + @""", ""displayName"": ""the Snowlike""" + (manualOnly ? @", ""manualOnly"": true" : "") + " } ] }";

        private static WorldEventAxisStore Store(bool manualOnly) =>
            WorldEventAxisStore.Parse(WorldEventRandomComposeTests.RandomSources, FamiliesJson(manualOnly), WorldEventRandomComposeTests.RandomGoals,
                WorldEventRandomComposeTests.RandomRewards, null, WorldEventRandomComposeTests.RandomBosses);

        /// <summary>Two ordinary families at the floor (one casts) and a level-100 caster family, like the shipped Christmas minions.</summary>
        private static WorldEventCatalog Catalog()
        {
            var weenies = new List<ACE.Entity.Models.Weenie>
            {
                WorldEventRandomComposeTests.FamilyMemberWeenie(1002604, "emberwrought", level: 20, caster: true),
                WorldEventRandomComposeTests.FamilyMemberWeenie(1002605, "frostbound", level: 30),
                WorldEventRandomComposeTests.FamilyMemberWeenie(1002606, Snow, level: 100, caster: true)
            };

            return WorldEventCatalogBuilder.Build(weenies, out _);
        }

        private static bool Draws(IEnumerable<(string a, string b)> pairs) => pairs.Any(p => p.a == Snow || p.b == Snow);

        [TestMethod]
        public void TheFamilyFlag_ParsesFromFamiliesJson_AndDefaultsToFalse()
        {
            Assert.IsTrue(Store(true).Families[Snow].ManualOnly);
            Assert.IsFalse(Store(false).Families[Snow].ManualOnly);
            Assert.IsFalse(Store(true).Families["frostbound"].ManualOnly);
        }

        [TestMethod]
        public void CandidatePairs_SkipsAManualOnlyFamily_InBothTiers_AndTheControlDoesNot()
        {
            var catalog = Catalog();
            var manual = Store(true);
            var plain = Store(false);

            foreach (var floor in new[] { 50, 10 })
            {
                var skipped = WorldEventFamilyPairing.CandidatePairs(catalog, floor, out _, id => WorldEventComposer.IsManualOnlyFamily(manual, id));
                var control = WorldEventFamilyPairing.CandidatePairs(catalog, floor, out _, id => WorldEventComposer.IsManualOnlyFamily(plain, id));

                Assert.IsFalse(Draws(skipped), $"floor {floor}: a manualOnly family is in a candidate pair");
                Assert.IsTrue(Draws(control), $"floor {floor}: positive control - without the flag the family IS a candidate");
            }
        }

        [TestMethod]
        public void CandidateBattlePairs_SkipsAManualOnlyFamily_AndTheControlDoesNot()
        {
            var catalog = Catalog();
            var manual = Store(true);
            var plain = Store(false);

            // floor 150 lets the level-100 family reach the Battle floor, so only the flag can exclude it
            var skipped = WorldEventFamilyPairing.CandidateBattlePairs(catalog, 150, manual.KinOf, id => WorldEventComposer.IsManualOnlyFamily(manual, id));
            var control = WorldEventFamilyPairing.CandidateBattlePairs(catalog, 150, plain.KinOf, id => WorldEventComposer.IsManualOnlyFamily(plain, id));

            Assert.IsFalse(Draws(skipped));
            Assert.IsTrue(Draws(control), "positive control: without the flag the family is a battle candidate");
        }

        [TestMethod]
        public void RandomCompose_Over200Seeds_NeverFieldsAManualOnlyFamily_AndTheControlDoes()
        {
            var catalog = Catalog();
            var manual = Store(true);
            var plain = Store(false);
            var controlHits = 0;

            for (var seed = 0; seed < 200; seed++)
            {
                Assert.IsTrue(WorldEventComposer.TryCompose(manual, catalog, WorldEventRandomComposeTests.RandomRequest(), out var c1, out var e1, new Random(seed)), e1);
                CollectionAssert.DoesNotContain(c1.Families.Select(f => f.Id).ToList(), Snow, $"seed {seed}");

                Assert.IsTrue(WorldEventComposer.TryCompose(plain, catalog, WorldEventRandomComposeTests.RandomRequest(), out var c2, out var e2, new Random(seed)), e2);

                if (c2.Families.Any(f => f.Id == Snow))
                    controlHits++;
            }

            Assert.IsTrue(controlHits > 0, "positive control: without the flag the family is drawn in some of the 200 seeds");
        }

        private static WorldEventAxisStore StoreWithBoss(bool bossManualOnly) =>
            WorldEventAxisStore.Parse(WorldEventRandomComposeTests.RandomSources, FamiliesJson(false), WorldEventRandomComposeTests.RandomGoals,
                WorldEventRandomComposeTests.RandomRewards, null,
                @"{ ""bosses"": [ { ""id"": ""snow_boss"", ""displayName"": ""Snow Boss"", ""wcid"": 1002619, ""minionFamilyIds"": [ """ + Snow + @""" ]"
                + (bossManualOnly ? @", ""manualOnly"": true" : "") + " } ] }");

        /// <summary>Fail closed: with the families.json flag gone, a family a manualOnly boss fields as minions is still never drawn.</summary>
        [TestMethod]
        public void AFamilyNamedByAManualOnlyBoss_IsNeverDrawn_EvenWithoutTheFamilyFlag()
        {
            var catalog = Catalog();
            var manualBoss = StoreWithBoss(true);
            var plainBoss = StoreWithBoss(false);

            Assert.IsFalse(manualBoss.Families[Snow].ManualOnly, "guard: the families.json flag is absent");
            Assert.IsTrue(manualBoss.Bosses["snow_boss"].ManualOnly, "guard: the boss parsed as manualOnly");

            var skipped = WorldEventFamilyPairing.CandidatePairs(catalog, 50, out _, id => WorldEventComposer.IsManualOnlyFamily(manualBoss, id));
            var control = WorldEventFamilyPairing.CandidatePairs(catalog, 50, out _, id => WorldEventComposer.IsManualOnlyFamily(plainBoss, id));

            Assert.IsFalse(Draws(skipped));
            Assert.IsTrue(Draws(control), "positive control: a boss that is NOT manualOnly does not hide its minion family");

            for (var seed = 0; seed < 200; seed++)
            {
                Assert.IsTrue(WorldEventComposer.TryCompose(manualBoss, catalog, WorldEventRandomComposeTests.RandomRequest(), out var composition, out var error, new Random(seed)), error);
                CollectionAssert.DoesNotContain(composition.Families.Select(f => f.Id).ToList(), Snow, $"seed {seed}");
            }
        }

        [TestMethod]
        public void APinnedManualOnlyFamily_StillResolves()
        {
            var catalog = Catalog();
            var manual = Store(true);

            Assert.IsTrue(WorldEventComposer.TryCompose(manual, catalog, WorldEventRandomComposeTests.RandomRequest(familyId: Snow), out var composition, out var error, new Random(1)), error);
            CollectionAssert.Contains(composition.Families.Select(f => f.Id).ToList(), Snow);
        }

        [TestMethod]
        public void TheShippedChristmasMinionFamilies_AreManualOnly()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);

            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Content", "events", "axes", "families.json")))
                dir = dir.Parent;

            if (dir == null)
                Assert.Inconclusive("Could not locate Content/ by walking up from the test assembly -- skipping.");

            var store = WorldEventAxisStore.Parse(null, File.ReadAllText(Path.Combine(dir.FullName, "Content", "events", "axes", "families.json")), null, null, null, null);

            Assert.IsTrue(store.Families["snow_tusker"].ManualOnly);
            Assert.IsTrue(store.Families["snowman_winter"].ManualOnly);
        }
    }
}
