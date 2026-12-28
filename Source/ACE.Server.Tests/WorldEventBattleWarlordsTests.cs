using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using ACE.Entity;
using ACE.Server.WorldEvents;
using ACE.Server.WorldEvents.Battle;
using ACE.Server.WorldEvents.Defs;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// World Events Battle: which named boss each army sends as its warlord (WorldEventBattleWarlords.Pick), on a hand-built pool whose
    /// kins are chosen so each rule has exactly one way to pass, and on the shipped bosses.json.
    /// </summary>
    [TestClass]
    public class WorldEventBattleWarlordsTests
    {
        // b1 and b2 share kin k1; b3 is k3, b4 is k4, b5 is k5. "nofam" has no familyId.
        private static readonly Dictionary<string, string> Kins = new Dictionary<string, string>
        {
            ["f1"] = "k1", ["f2"] = "k1", ["f3"] = "k3", ["f4"] = "k4", ["f5"] = "k5"
        };

        private static string KinOf(string family) => Kins.TryGetValue(family, out var k) ? k : family;

        private static BossDef Boss(string id, string family, uint wcid) =>
            new BossDef { Id = id, Kind = BossKind.Named, NamedWcid = wcid, FamilyId = family };

        private static List<BossDef> Pool() => new List<BossDef>
        {
            Boss("b1", "f1", 11), Boss("b2", "f2", 12), Boss("b3", "f3", 13), Boss("b4", "f4", 14), Boss("b5", "f5", 15)
        };

        private static string Kin(BossDef b) => KinOf(b.FamilyId);

        [TestMethod]
        public void ABoundSide_TakesABossOfItsOwnKin_AndTheOtherSideNeverTheKinOfTheFirst()
        {
            for (var seed = 0; seed < 60; seed++)
            {
                var picks = WorldEventBattleWarlords.Pick(Pool(), "k3", "nothing", KinOf, new Random(seed));

                Assert.AreEqual("b3", picks[0].Id, $"seed {seed}: side A's kin has exactly one boss");
                Assert.AreNotEqual("b3", picks[1].Id, $"seed {seed}: distinct");
            }
        }

        [TestMethod]
        public void BothSidesBound_EachTakesItsOwnKinsBoss()
        {
            var picks = WorldEventBattleWarlords.Pick(Pool(), "k4", "k3", KinOf, new Random(1));

            CollectionAssert.AreEqual(new[] { "b4", "b3" }, picks.Select(b => b.Id).ToArray());
        }

        [TestMethod]
        public void AnUnboundSide_NeverTakesTheOtherArmysKin_WhenAnythingElseIsLeft()
        {
            var seen = new HashSet<string>();

            for (var seed = 0; seed < 200; seed++)
            {
                // side B is kin k1 (two bosses, so it is bound and resolved first); side A has no boss of its own.
                var picks = WorldEventBattleWarlords.Pick(Pool(), "nothing", "k1", KinOf, new Random(seed));

                Assert.AreEqual("k1", Kin(picks[1]), $"seed {seed}: side B is bound to its kin");
                Assert.AreNotEqual("k1", Kin(picks[0]), $"seed {seed}: side A never takes the enemy's kin");
                seen.Add(picks[0].Id);
            }

            CollectionAssert.AreEquivalent(new[] { "b3", "b4", "b5" }, seen.ToArray(), "and it is a real draw over every other boss");
        }

        [TestMethod]
        public void TheTwoPicksAreAlwaysDistinct_EvenWhenBothArmiesShareOneKin()
        {
            for (var seed = 0; seed < 60; seed++)
            {
                var picks = WorldEventBattleWarlords.Pick(Pool(), "k1", "k1", KinOf, new Random(seed));

                Assert.AreNotEqual(picks[0].Id, picks[1].Id, $"seed {seed}");
                CollectionAssert.AreEquivalent(new[] { "b1", "b2" }, picks.Select(b => b.Id).ToArray(), $"seed {seed}: the kin's two bosses, one each");
            }
        }

        [TestMethod]
        public void WhenOnlyTheOtherArmysKinIsLeft_AnUnboundSideTakesItRatherThanNothing()
        {
            var pool = new List<BossDef> { Boss("b1", "f1", 11), Boss("b2", "f2", 12) };

            var picks = WorldEventBattleWarlords.Pick(pool, "nothing", "k1", KinOf, new Random(3));

            Assert.AreEqual(2, picks.Select(b => b.Id).Distinct().Count());
            Assert.AreEqual("k1", Kin(picks[1]), "the bound side is resolved first");
            Assert.AreEqual("k1", Kin(picks[0]), "nothing else exists, so the fallback is any boss not already picked");
        }

        [TestMethod]
        public void ThePicksAreSeedReproducible_AndTheSeedMatters()
        {
            string Run(int seed) => string.Join(",", WorldEventBattleWarlords.Pick(Pool(), "nothing", "alsonothing", KinOf, new Random(seed)).Select(b => b.Id));

            for (var seed = 0; seed < 20; seed++)
                Assert.AreEqual(Run(seed), Run(seed), $"seed {seed}");

            Assert.IsTrue(Enumerable.Range(0, 40).Select(Run).Distinct().Count() > 3, "different seeds give different warlords");
        }

        [TestMethod]
        public void FewerThanTwoNamedBosses_IsNull()
        {
            Assert.IsNull(WorldEventBattleWarlords.Pick(new List<BossDef>(), "a", "b", KinOf, new Random(1)));
            Assert.IsNull(WorldEventBattleWarlords.Pick(null, "a", "b", KinOf, new Random(1)));
            Assert.IsNull(WorldEventBattleWarlords.Pick(new List<BossDef> { Boss("b1", "f1", 11) }, "k1", "k1", KinOf, new Random(1)));

            var builtIns = new List<BossDef> { Boss("b1", "f1", 11), BossDef.None, BossDef.FamilyChampion, new BossDef { Id = "x", Kind = BossKind.Named, NamedWcid = 0 } };
            Assert.IsNull(WorldEventBattleWarlords.Pick(builtIns, "k1", "k3", KinOf, new Random(1)), "the built-in entries and a wcid-less row are not warlords");

            Assert.IsNotNull(WorldEventBattleWarlords.Pick(new List<BossDef> { Boss("b1", "f1", 11), Boss("b3", "f3", 13) }, "k1", "k3", KinOf, new Random(1)), "positive control: two named bosses pick");
        }

        [TestMethod]
        public void ABossWithNoFamilyId_BindsToNoSide()
        {
            var pool = new List<BossDef> { Boss("b1", "f1", 11), Boss("bare", null, 20) };

            var picks = WorldEventBattleWarlords.Pick(pool, "k1", "", KinOf, new Random(1));

            Assert.AreEqual("b1", picks[0].Id);
            Assert.AreEqual("bare", picks[1].Id);
        }

        // ---- the shipped bosses.json ----------------------------------------------------------------------------------

        private static WorldEventAxisStore RealStore()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);

            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Content", "events", "axes", "goals.json")))
                dir = dir.Parent;

            Assert.IsNotNull(dir, $"Could not find Content/events/axes/goals.json by walking up from {AppContext.BaseDirectory}");

            return WorldEventAxisStore.Load(Path.Combine(dir.FullName, "Content", "events", "axes"));
        }

        [TestMethod]
        public void AnOlthoiLarvaeArmy_SendsVhaleth_OnTheShippedBosses_OnEitherSide()
        {
            var store = RealStore();
            var named = store.Bosses.Values.Where(b => b.Kind == BossKind.Named).OrderBy(b => b.Id, StringComparer.Ordinal).ToList();

            Assert.IsTrue(named.Count >= 2, "fixture: the shipped store has named bosses");
            Assert.AreEqual("olthoi", store.KinOf("olthoi_larvae"), "fixture: the species table's kin");

            for (var seed = 0; seed < 25; seed++)
            {
                var asA = WorldEventBattleWarlords.Pick(named, store.KinOf("olthoi_larvae"), store.KinOf("skeleton"), store.KinOf, new Random(seed));
                var asB = WorldEventBattleWarlords.Pick(named, store.KinOf("skeleton"), store.KinOf("olthoi_larvae"), store.KinOf, new Random(seed));

                Assert.AreEqual("vhaleth", asA[0].Id, $"seed {seed}");
                Assert.AreEqual("vhaleth", asB[1].Id, $"seed {seed}");
                Assert.AreEqual(1002619u, asA[0].NamedWcid);
            }
        }

        // ---- the failure line ----------------------------------------------------------------------------------------

        [TestMethod]
        public void TheFailBoss_IsASurvivingWarlord_ElseEither()
        {
            var warlords = new List<BossDef> { Boss("a", "f1", 11), Boss("b", "f3", 13) };

            for (var seed = 0; seed < 30; seed++)
            {
                Assert.AreEqual("a", WorldEventBattleWarlords.PickFailBoss(warlords, true, false, new Random(seed)).Id);
                Assert.AreEqual("b", WorldEventBattleWarlords.PickFailBoss(warlords, false, true, new Random(seed)).Id);
            }

            var either = Enumerable.Range(0, 40).Select(s => WorldEventBattleWarlords.PickFailBoss(warlords, true, true, new Random(s)).Id).Distinct().OrderBy(x => x).ToArray();
            CollectionAssert.AreEqual(new[] { "a", "b" }, either, "both stand: a random one of the two");

            var neither = Enumerable.Range(0, 40).Select(s => WorldEventBattleWarlords.PickFailBoss(warlords, false, false, new Random(s)).Id).Distinct().OrderBy(x => x).ToArray();
            CollectionAssert.AreEqual(new[] { "a", "b" }, neither, "none stands (never placed): the composed pair still speaks");

            Assert.IsNull(WorldEventBattleWarlords.PickFailBoss(null, true, true, new Random(1)));
        }

        [TestMethod]
        public void TheFailLine_OfAComposedWarlord_IsThatBossesOwnPool_AndABossWithNoPoolSaysNothing()
        {
            var talker = Boss("a", "f1", 11);
            talker.FailLines = new List<string> { "The clutch has fed." };

            Assert.IsNotNull(WorldEventAnnouncer.BossFailLine(WorldEventBattleWarlords.PickFailBoss(new[] { talker, Boss("b", "f3", 13) }, true, false, new Random(1)), new Random(1)));
            Assert.IsNull(WorldEventAnnouncer.BossFailLine(WorldEventBattleWarlords.PickFailBoss(new[] { talker, Boss("b", "f3", 13) }, false, true, new Random(1)), new Random(1)),
                "positive control: the same path says nothing for a boss with no lines");
        }
    }
}
