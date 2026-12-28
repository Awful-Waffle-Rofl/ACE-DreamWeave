using System.Linq;
using System.Text.Json.Nodes;

using ACE.Server.DriftTiers;
using ACE.Server.ThreadDungeons.Defs;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>
    /// The optional site field addWcids: one wcid per add, by index, for a mixed room. The spawn-plan tests read what the runtime
    /// receives (DriftSummonerLogic.BuildPlan's spawns), not the def.
    /// </summary>
    [TestClass]
    public class DriftSummonerAddWcidsTests
    {
        private const uint Cell = 0x59540141;

        private static JsonObject Site(JsonObject root) => root["summonerSites"].AsArray()[0].AsObject();

        private static JsonObject Point(double x) => new JsonObject { ["cell"] = Cell, ["x"] = x, ["y"] = 2, ["z"] = 3 };

        private static JsonObject Good(params uint[] wcids)
        {
            var o = DriftTierTestData.Good();
            var s = Site(o);
            s["position"] = Point(1);
            s["addCount"] = 2;
            s["addWcid"] = 0;
            s["addWcids"] = new JsonArray(wcids.Select(w => (JsonNode)w).ToArray());
            return o;
        }

        private static string Rejected(JsonObject o)
        {
            Assert.IsNull(DriftTierStore.ParseFile("testtier.json", o.ToJsonString(), out var d));
            return d;
        }

        private static DriftTierSummonerSiteDef SiteDef(uint[] wcids, bool positions)
        {
            var site = new DriftTierSummonerSiteDef
            {
                SiteId = "m",
                Position = new DungeonSpawnPointDef { Cell = Cell, X = 1, Y = 2, Z = 3 },
                BossWcid = 1, BossLevel = 500, AddWcid = 7, AddCount = 2, AddLevel = 475,
                TetherRadius = 30, TtlSeconds = 900, RearmSeconds = 300,
                AddWcids = wcids?.ToList(),
            };

            if (positions)
                site.AddPositions = Enumerable.Range(0, 2).Select(i => new DungeonSpawnPointDef { Cell = Cell, X = 10 + i, Y = 20, Z = 3 }).ToList();

            return site;
        }

        private static DriftSummonPlan PlanOf(DriftTierSummonerSiteDef site) => DriftSummonerLogic.BuildPlan(new DriftTierDef { Id = "t", MinPlayerTargetLevel = 250 }, site);

        [TestMethod]
        public void Parse_ReadsAddWcids_AndAddWcidMayBeZero()
        {
            var tier = DriftTierStore.ParseFile("testtier.json", Good(11, 22).ToJsonString(), out var d);

            Assert.IsNotNull(tier, d);
            CollectionAssert.AreEqual(new uint[] { 11, 22 }, tier.SummonerSites[0].AddWcids);
            Assert.AreEqual(0u, tier.SummonerSites[0].AddWcid);
        }

        [TestMethod]
        public void Parse_AbsentAddWcids_IsNull_AndTheSingleWcidStands()
        {
            var tier = DriftTierStore.ParseFile("testtier.json", DriftTierTestData.Good().ToJsonString(), out var d);

            Assert.IsNotNull(tier, d);
            Assert.IsNull(tier.SummonerSites[0].AddWcids);
            CollectionAssert.AreEqual(new uint[] { tier.SummonerSites[0].AddWcid }, tier.SummonerSites[0].AllAddWcids().ToArray());
        }

        [TestMethod]
        public void Lint_RefusesAWrongCount()
        {
            StringAssert.Contains(Rejected(Good(11, 22, 33)), "summonerSites[0].addWcids");
            StringAssert.Contains(Rejected(Good(11)), "summonerSites[0].addWcids");
        }

        [TestMethod]
        public void Lint_RefusesAZeroEntryOnAnEnabledTier()
        {
            var msg = Rejected(Good(11, 0));

            StringAssert.Contains(msg, DriftTierStore.PlaceholderWcid);
            StringAssert.Contains(msg, "addWcids");
        }

        [TestMethod]
        public void SpawnPlan_WithAddWcids_GivesEachPositionItsOwnWcid()
        {
            var adds = PlanOf(SiteDef(new uint[] { 11, 22 }, positions: true)).Spawns.Where(s => !s.IsBoss).ToList();

            Assert.AreEqual(2, adds.Count);
            Assert.AreEqual(11u, adds[0].Wcid);
            Assert.AreEqual(22u, adds[1].Wcid);
            Assert.AreEqual(10f, adds[0].FixedPosition.X);
            Assert.AreEqual(11f, adds[1].FixedPosition.X);
        }

        [TestMethod]
        public void SpawnPlan_WithAddWcidsAndNoPositions_UsesTheRingByIndex()
        {
            var adds = PlanOf(SiteDef(new uint[] { 11, 22 }, positions: false)).Spawns.Where(s => !s.IsBoss).ToList();

            CollectionAssert.AreEqual(new uint[] { 11, 22 }, adds.Select(s => s.Wcid).ToArray());
            Assert.IsTrue(adds.All(s => s.FixedPosition == null), "no positions: the ring offsets are used");
        }

        [TestMethod]
        public void SpawnPlan_WithoutAddWcids_UsesTheSingleWcidForEveryAdd()
        {
            foreach (var positions in new[] { true, false })
            {
                var adds = PlanOf(SiteDef(null, positions)).Spawns.Where(s => !s.IsBoss).ToList();

                CollectionAssert.AreEqual(new uint[] { 7, 7 }, adds.Select(s => s.Wcid).ToArray(), $"positions={positions}");
            }
        }
    }
}
