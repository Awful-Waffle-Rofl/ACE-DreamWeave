using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text.Json.Nodes;

using ACE.Server.DriftTiers;
using ACE.Server.Pinnacles;
using ACE.Server.Tests.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>
    /// The Drift Summoner's pure rules (DriftSummonerLogic): site resolution, the use decision, the spawn plan and its fan-out
    /// invariants, the reply texts, and the summonerSites texts block in the store.
    /// </summary>
    [TestClass]
    public class DriftSummonerLogicTests
    {
        private const uint Lb = 0x00CB;
        private static uint Cell(uint low) => (Lb << 16) | low;

        private static DriftTierSummonerSiteDef Site(string id, float x, float y, float z = 24f, uint cell = 0)
            => new DriftTierSummonerSiteDef
            {
                SiteId = id,
                Position = new ACE.Server.ThreadDungeons.Defs.DungeonSpawnPointDef { Cell = cell == 0 ? Cell(0x04B0) : cell, X = x, Y = y, Z = z },
                BossWcid = 1008759,
                BossLevel = 400,
                AddWcid = 1008762,
                AddCount = 2,
                AddLevel = 375,
                TetherRadius = 40,
                TtlSeconds = 900,
                RearmSeconds = 300,
            };

        private static DriftTierDef Tier(string id, params DriftTierSummonerSiteDef[] sites)
            => new DriftTierDef { Id = id, Enabled = true, MinPlayerTargetLevel = 250, SummonerSites = sites.ToList() };

        // ---- site resolution ---------------------------------------------------------------------------------------

        [TestMethod]
        public void Resolve_PicksTheNearestSiteWithinRadius()
        {
            var tiers = new[] { Tier("t", Site("far", 110, 100), Site("near", 104, 100)) };

            var m = DriftSummonerLogic.ResolveSite(tiers, Cell(0x0494), new Vector3(100, 100, 24));

            Assert.IsNotNull(m);
            Assert.AreEqual("near", m.Site.SiteId);
            Assert.AreEqual(4.0, m.Distance, 1e-4);
            Assert.AreEqual("t/near", m.Key);
        }

        [TestMethod]
        public void Resolve_AcrossTiers_NearestWins()
        {
            var tiers = new[] { Tier("a", Site("s", 112, 100)), Tier("b", Site("s", 101, 100)) };

            Assert.AreEqual("b", DriftSummonerLogic.ResolveSite(tiers, Cell(0x04B0), new Vector3(100, 100, 24)).Tier.Id);
        }

        [TestMethod]
        public void Resolve_OutsideRadius_IsNone()
        {
            var tiers = new[] { Tier("t", Site("s", 115.01f, 100)) };

            Assert.IsNull(DriftSummonerLogic.ResolveSite(tiers, Cell(0x04B0), new Vector3(100, 100, 24)));
            Assert.IsNotNull(DriftSummonerLogic.ResolveSite(tiers, Cell(0x04B0), new Vector3(100.02f, 100, 24)), "15 m is inside");
        }

        [TestMethod]
        public void Resolve_HeightCounts()
        {
            var tiers = new[] { Tier("t", Site("s", 100, 100, 24)) };

            Assert.IsNull(DriftSummonerLogic.ResolveSite(tiers, Cell(0x04B0), new Vector3(100, 100, 24 + 16)), "a site 16 m below is out of range");
        }

        [TestMethod]
        public void Resolve_WrongLandblock_IsNone()
        {
            var tiers = new[] { Tier("t", Site("s", 100, 100)) };

            Assert.IsNull(DriftSummonerLogic.ResolveSite(tiers, 0x00CC04B0, new Vector3(100, 100, 24)), "same local coordinates in another landblock");
            Assert.IsNotNull(DriftSummonerLogic.ResolveSite(tiers, 0x00CB0100, new Vector3(100, 100, 24)), "another cell of the same landblock matches");
        }

        [TestMethod]
        public void Resolve_NoTiersOrNoSites_IsNone()
        {
            Assert.IsNull(DriftSummonerLogic.ResolveSite(null, Cell(0x04B0), Vector3.Zero));
            Assert.IsNull(DriftSummonerLogic.ResolveSite(new DriftTierDef[0], Cell(0x04B0), Vector3.Zero));
            Assert.IsNull(DriftSummonerLogic.ResolveSite(new[] { new DriftTierDef { Id = "x", SummonerSites = null } }, Cell(0x04B0), Vector3.Zero));
        }

        [TestMethod]
        public void Resolve_MatchesADraftTier_SoTheUseCanSayDisabled()
        {
            var tier = Tier("t", Site("s", 100, 100));
            tier.Enabled = false;

            Assert.IsNotNull(DriftSummonerLogic.ResolveSite(new[] { tier }, Cell(0x04B0), new Vector3(100, 100, 24)));
        }

        // ---- the decision --------------------------------------------------------------------------------------

        private static readonly DateTime Now = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

        [TestMethod]
        public void Decide_EachOutcome()
        {
            Assert.AreEqual(DriftSummonDecision.NoSite, DriftSummonerLogic.Decide(false, true, true, false, null, Now, out _));
            Assert.AreEqual(DriftSummonDecision.Disabled, DriftSummonerLogic.Decide(true, false, true, false, null, Now, out _), "master switch off");
            Assert.AreEqual(DriftSummonDecision.Disabled, DriftSummonerLogic.Decide(true, true, false, false, null, Now, out _), "draft tier");
            Assert.AreEqual(DriftSummonDecision.Busy, DriftSummonerLogic.Decide(true, true, true, true, null, Now, out _));
            Assert.AreEqual(DriftSummonDecision.Summon, DriftSummonerLogic.Decide(true, true, true, false, null, Now, out _));
        }

        [TestMethod]
        public void Decide_Cooldown_ReportsTheTimeLeft_AndEndsExactlyAtRearm()
        {
            var rearm = Now.AddSeconds(90);

            Assert.AreEqual(DriftSummonDecision.Cooldown, DriftSummonerLogic.Decide(true, true, true, false, rearm, Now, out var left));
            Assert.AreEqual(TimeSpan.FromSeconds(90), left);
            Assert.AreEqual(DriftSummonDecision.Summon, DriftSummonerLogic.Decide(true, true, true, false, rearm, rearm, out _));
        }

        [TestMethod]
        public void Decide_Precedence_DisabledBeforeBusyBeforeCooldown()
        {
            Assert.AreEqual(DriftSummonDecision.Disabled, DriftSummonerLogic.Decide(true, false, true, true, Now.AddSeconds(5), Now, out _));
            Assert.AreEqual(DriftSummonDecision.Busy, DriftSummonerLogic.Decide(true, true, true, true, Now.AddSeconds(5), Now, out _));
        }

        // ---- the plan and its invariants -----------------------------------------------------------------------

        [TestMethod]
        public void Plan_BossThenExactlyAddCountElites()
        {
            var site = Site("s", 100, 100);
            site.AddCount = 3;
            var plan = DriftSummonerLogic.BuildPlan(Tier("t", site), site);

            Assert.AreEqual(4, plan.Spawns.Count);

            var boss = plan.Spawns[0];
            Assert.IsTrue(boss.IsBoss);
            Assert.AreEqual((1008759u, 400, PinnacleTier.Boss, Vector2.Zero), (boss.Wcid, boss.Level, boss.Tier, boss.Offset));

            foreach (var add in plan.Spawns.Skip(1))
            {
                Assert.IsFalse(add.IsBoss);
                Assert.AreEqual((1008762u, 375, PinnacleTier.Elite), (add.Wcid, add.Level, add.Tier));
                Assert.AreEqual(DriftSummonerLogic.AddRingMetres, add.Offset.Length(), 1e-4, "adds stand on the ring");
            }

            Assert.AreEqual(3, plan.Spawns.Skip(1).Select(a => a.Offset).Distinct().Count(), "adds do not stack");
        }

        [TestMethod]
        public void Plan_ZeroAdds_IsTheBossAlone()
        {
            var site = Site("s", 100, 100);
            site.AddCount = 0;

            Assert.AreEqual(1, DriftSummonerLogic.BuildPlan(Tier("t", site), site).Spawns.Count);
        }

        [TestMethod]
        public void Plan_GateTetherTtlRearm_ComeFromTheJson_AndEverySpawnIsTransient()
        {
            var site = Site("s", 100, 100);
            site.TetherRadius = 37.5;
            site.TtlSeconds = 777;
            site.RearmSeconds = 123;
            var tier = Tier("t", site);
            tier.MinPlayerTargetLevel = 311;

            var plan = DriftSummonerLogic.BuildPlan(tier, site);

            Assert.AreEqual(311, plan.MinPlayerTargetLevel);
            Assert.AreEqual(37.5, plan.TetherRadius);
            Assert.AreEqual(75.0, plan.HomeRadius, "HomeRadius is twice the tether (MlRelariaSpawner.HomeRadiusFor)");
            Assert.AreEqual(777.0, plan.TimeToRot);
            Assert.AreEqual(123, plan.RearmSeconds);
            Assert.IsTrue(plan.IsTransientSpawn);
        }

        [TestMethod]
        public void Plan_SameSiteShape_SamePlan_AcrossTiers()
        {
            // Fan-out invariant: the plan depends on the site and the tier's gate level only, never on which tier it is.
            var a = Site("x", 100, 100);
            var b = Site("y", 5, 5);
            var pa = DriftSummonerLogic.BuildPlan(Tier("alpha", a), a);
            var pb = DriftSummonerLogic.BuildPlan(Tier("beta", b), b);

            CollectionAssert.AreEqual(
                pa.Spawns.Select(s => (s.Wcid, s.Level, s.Tier, s.IsBoss, s.Offset)).ToList(),
                pb.Spawns.Select(s => (s.Wcid, s.Level, s.Tier, s.IsBoss, s.Offset)).ToList());
            Assert.AreEqual((pa.MinPlayerTargetLevel, pa.TetherRadius, pa.TimeToRot, pa.RearmSeconds), (pb.MinPlayerTargetLevel, pb.TetherRadius, pb.TimeToRot, pb.RearmSeconds));
        }

        [TestMethod]
        public void Plan_IdleAndLinger_ComeFromTheJson()
        {
            var site = Site("s", 100, 100);
            site.IdleDespawnSeconds = 45;
            site.AddsLingerSeconds = 7;

            var plan = DriftSummonerLogic.BuildPlan(Tier("t", site), site);

            Assert.AreEqual((45, 7), (plan.IdleDespawnSeconds, plan.AddsLingerSeconds));
        }

        [TestMethod]
        public void Store_IdleAndLinger_DefaultTo120And60_WhenAbsent()
        {
            var tier = DriftTierStore.ParseFile("testtier.json", DriftTierTestData.GoodJson, out var d);

            Assert.IsNotNull(tier, d);
            Assert.AreEqual((120, 60), (tier.SummonerSites[0].IdleDespawnSeconds, tier.SummonerSites[0].AddsLingerSeconds));
        }

        [TestMethod]
        public void Store_IdleAndLinger_OutOfRange_DropsTheFile()
        {
            foreach (var field in new[] { "idleDespawnSeconds", "addsLingerSeconds" })
            {
                foreach (var bad in new[] { -1, DriftTierStore.MaxSiteTimerSeconds + 1 })
                {
                    var o = DriftTierTestData.Good();
                    FirstSite(o)[field] = bad;

                    Assert.IsNull(DriftTierStore.ParseFile("testtier.json", o.ToJsonString(), out var d), $"{field} {bad}");
                    StringAssert.Contains(d, $"summonerSites[0].{field}");
                }

                var ok = DriftTierTestData.Good();
                FirstSite(ok)[field] = 0;
                Assert.IsNotNull(DriftTierStore.ParseFile("testtier.json", ok.ToJsonString(), out var d0), d0);
            }
        }

        // ---- texts ---------------------------------------------------------------------------------------------

        [TestMethod]
        public void FormatRemaining_RoundsUp()
        {
            Assert.AreEqual("1s", DriftSummonerLogic.FormatRemaining(TimeSpan.FromMilliseconds(100)));
            Assert.AreEqual("59s", DriftSummonerLogic.FormatRemaining(TimeSpan.FromSeconds(59)));
            Assert.AreEqual("1m 00s", DriftSummonerLogic.FormatRemaining(TimeSpan.FromSeconds(60)));
            Assert.AreEqual("4m 05s", DriftSummonerLogic.FormatRemaining(TimeSpan.FromSeconds(244.2)));
            Assert.AreEqual("0s", DriftSummonerLogic.FormatRemaining(TimeSpan.FromSeconds(-3)));
        }

        [TestMethod]
        public void Reply_UsesTheSiteTexts_FillsTokens_AndFallsBackPerField()
        {
            var site = Site("s", 1, 1);
            site.Texts = new DriftSummonerTextsDef { Summoned = "{player} woke it.", Cooldown = "Wait {time}." };

            Assert.AreEqual("Ann woke it.", DriftSummonerLogic.ReplyFor(DriftSummonDecision.Summon, site, "Ann", TimeSpan.Zero));
            Assert.AreEqual("Wait 1m 30s.", DriftSummonerLogic.ReplyFor(DriftSummonDecision.Cooldown, site, "Ann", TimeSpan.FromSeconds(90)));
            Assert.AreEqual(DriftSummonerTextsDef.DefaultBusy, DriftSummonerLogic.ReplyFor(DriftSummonDecision.Busy, site, "Ann", TimeSpan.Zero));
            Assert.AreEqual(DriftSummonerTextsDef.DefaultDisabled, DriftSummonerLogic.ReplyFor(DriftSummonDecision.Disabled, site, "Ann", TimeSpan.Zero));
            Assert.IsNull(DriftSummonerLogic.ReplyFor(DriftSummonDecision.NoSite, site, "Ann", TimeSpan.Zero));
        }

        [TestMethod]
        public void Reply_NoTextsBlock_UsesDefaults()
        {
            var site = Site("s", 1, 1);

            Assert.AreEqual(DriftSummonerTextsDef.DefaultSummoned, DriftSummonerLogic.ReplyFor(DriftSummonDecision.Summon, site, "Ann", TimeSpan.Zero));
            StringAssert.Contains(DriftSummonerLogic.ReplyFor(DriftSummonDecision.Cooldown, site, "Ann", TimeSpan.FromSeconds(5)), "5s");
        }

        // ---- the store's texts block ---------------------------------------------------------------------------

        private static JsonObject FirstSite(JsonObject o) => o["summonerSites"]!.AsArray()[0]!.AsObject();

        [TestMethod]
        public void Store_TextsBlock_ParsesAndIsOptionalPerField()
        {
            var o = DriftTierTestData.Good();
            FirstSite(o)["texts"] = new JsonObject { ["busy"] = "Busy now." };

            var tier = DriftTierStore.ParseFile("testtier.json", o.ToJsonString(), out var d);

            Assert.IsNotNull(tier, d);
            Assert.AreEqual("Busy now.", tier.SummonerSites[0].Texts.Busy);
            Assert.IsNull(tier.SummonerSites[0].Texts.Summoned);
            Assert.AreEqual(DriftSummonerTextsDef.DefaultSummoned, DriftSummonerTextsDef.SummonedOf(tier.SummonerSites[0]));
        }

        [TestMethod]
        public void Store_TextsBlock_EmptyOrTooLongField_DropsTheFile()
        {
            foreach (var field in new[] { "summoned", "busy", "cooldown", "disabled", "appeared" })
            {
                foreach (var bad in new[] { " ", new string('x', DriftTierStore.MaxTextLength + 1) })
                {
                    var o = DriftTierTestData.Good();
                    FirstSite(o)["texts"] = new JsonObject { [field] = bad };

                    Assert.IsNull(DriftTierStore.ParseFile("testtier.json", o.ToJsonString(), out var d), $"{field} '{bad.Length}'");
                    StringAssert.Contains(d, $"summonerSites[0].texts.{field}");
                }
            }
        }

        [TestMethod]
        public void ShippedSummoningFile_EverySiteCarriesAllFourTexts_AndNamesItsBodies()
        {
            var json = PooledLootSourceText.ReadRaw("Content/drift-tiers/summoning.json");
            var tier = DriftTierStore.ParseFile("summoning.json", json, out var d);

            Assert.IsNotNull(tier, d);
            Assert.IsTrue(tier.Enabled, "WP7 enables the tier");
            CollectionAssert.AreEqual(new uint[] { 1008759, 1008760, 1008761 }, tier.SummonerSites.Select(s => s.BossWcid).ToArray(), "the Drifted Raid Commanders");
            CollectionAssert.AreEqual(new uint[] { 1008762, 1008763, 1008764 }, tier.SummonerSites.Select(s => s.AddWcid).ToArray(), "the Vanguard adds");
            Assert.AreEqual(3, tier.SummonerSites.Count);

            // Plan-stage playability review numbers (DEFENSE-PLAN.md "Revisions").
            foreach (var s in tier.SummonerSites)
                Assert.AreEqual((400, 2, 375, 30.0, 900, 300, 120, 60),
                    (s.BossLevel, s.AddCount, s.AddLevel, s.TetherRadius, s.TtlSeconds, s.RearmSeconds, s.IdleDespawnSeconds, s.AddsLingerSeconds), s.SiteId);

            foreach (var s in tier.SummonerSites)
            {
                Assert.IsNotNull(s.Texts, s.SiteId);
                Assert.IsNotNull(s.Texts.Summoned, s.SiteId);
                Assert.IsNotNull(s.Texts.Busy, s.SiteId);
                StringAssert.Contains(s.Texts.Cooldown, "{time}", s.SiteId);
                Assert.IsNotNull(s.Texts.Disabled, s.SiteId);
            }
        }
    }
}
