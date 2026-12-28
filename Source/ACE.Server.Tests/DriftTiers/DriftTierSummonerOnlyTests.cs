using System;
using System.Linq;
using System.Text.Json.Nodes;

using ACE.Server.DriftTiers;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>A summoner-only tier (no turnIn, no defense): the lint, and every reader of TurnIn staying safe with one.</summary>
    [TestClass]
    public class DriftTierSummonerOnlyTests
    {
        private static JsonObject SummonerOnly(string id = "testtier")
        {
            var o = DriftTierTestData.Good();
            o["id"] = id;

            foreach (var k in new[] { "turnIn", "defense", "retailLock", "stamps", "announcements" })
                o.Remove(k);

            return o;
        }

        private static void AssertDropped(JsonObject o, string expectedTag, string expectedField)
        {
            var tier = DriftTierStore.ParseFile("testtier.json", o.ToJsonString(), out var d);

            Assert.IsNull(tier, "the file should have been dropped");
            Assert.IsNotNull(d);
            StringAssert.Contains(d, expectedTag);
            StringAssert.Contains(d, expectedField);
        }

        private static DriftTierStore MixedStore()
            => DriftTierStore.Parse(new[]
            {
                ("solo.json", SummonerOnly("solo").ToJsonString()),
                ("testtier.json", DriftTierTestData.Good().ToJsonString()),
            });

        private static DriftTierManager NewManager(DriftTierStore store)
            => new DriftTierManager(new DriftTierEnvironment
            {
                Enabled = () => true,
                Now = () => new DateTime(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc),
                NpcGone = _ => false,
                AnchorLoaded = _ => true,
                IsEventOn = _ => false,
                EventLock = new DriftTierEventLock(),
            }, store);

        [TestMethod]
        public void SummonerOnly_Loads_AsSummonerOnly()
        {
            var t = DriftTierStore.ParseFile("testtier.json", SummonerOnly().ToJsonString(), out var d);

            Assert.IsNotNull(t, d);
            Assert.IsTrue(t.IsSummonerOnly);
            Assert.IsNull(t.DefenseDef);
            Assert.AreEqual(1, t.SummonerSites.Count);
        }

        [TestMethod]
        public void DefenseTier_IsNotSummonerOnly()
        {
            var t = DriftTierStore.ParseFile("testtier.json", DriftTierTestData.Good().ToJsonString(), out var d);

            Assert.IsNotNull(t, d);
            Assert.IsFalse(t.IsSummonerOnly);
        }

        [TestMethod]
        public void TurnInWithoutDefense_IsDropped()
        {
            var o = DriftTierTestData.Good();
            o.Remove("defense");
            AssertDropped(o, DriftTierStore.BadField, "defense");
        }

        [TestMethod]
        public void DefenseWithoutTurnIn_IsDropped()
        {
            var o = DriftTierTestData.Good();
            o.Remove("turnIn");
            AssertDropped(o, DriftTierStore.BadField, "turnIn");
        }

        [TestMethod]
        public void NullDefense_CountsAsAbsent()
        {
            var o = SummonerOnly();
            o["defense"] = null;
            var t = DriftTierStore.ParseFile("testtier.json", o.ToJsonString(), out var d);

            Assert.IsNotNull(t, d);
            Assert.IsTrue(t.IsSummonerOnly);
        }

        [TestMethod]
        public void SummonerOnly_WithRetailLock_IsDropped()
        {
            var o = SummonerOnly();
            o["retailLock"] = new JsonObject { ["eventName"] = "SummoningTthuunReady" };
            AssertDropped(o, DriftTierStore.BadField, "retailLock");
        }

        [TestMethod]
        public void DefenseTier_StillNeedsStampsAndAnnouncements()
        {
            var o = DriftTierTestData.Good();
            o.Remove("stamps");
            AssertDropped(o, DriftTierStore.BadField, "stamps");

            o = DriftTierTestData.Good();
            o.Remove("announcements");
            AssertDropped(o, DriftTierStore.BadField, "announcements");
        }

        [TestMethod]
        public void EnabledSummonerOnly_StillNeedsASite_AndRealWcids()
        {
            var o = SummonerOnly();
            o["summonerSites"] = new JsonArray();
            AssertDropped(o, DriftTierStore.BadField, "summonerSites");

            o = SummonerOnly();
            o["summonerSites"][0]["bossWcid"] = 0;
            AssertDropped(o, DriftTierStore.PlaceholderWcid, "bossWcid");
        }

        [TestMethod]
        public void MatchGive_SkipsSummonerOnlyTiers_WithoutThrowing()
        {
            var store = MixedStore();
            Assert.AreEqual(2, store.Tiers.Count, string.Join("; ", store.Diagnostics));

            Assert.AreEqual("testtier", DriftTierTurnIn.MatchGive(store, 39387, 1008755)?.Id);
            Assert.IsNull(DriftTierTurnIn.MatchGive(store, 51987, 1008802));
        }

        [TestMethod]
        public void Decide_OnASummonerOnlyTier_IsBusy_NotAThrow()
        {
            var tier = DriftTierStore.ParseFile("testtier.json", SummonerOnly().ToJsonString(), out var d);
            Assert.IsNotNull(tier, d);

            Assert.AreEqual(DriftTurnInDecision.Busy,
                DriftTierTurnIn.Decide(true, tier, DriftTierState.Idle, npcPresent: true, _ => 1));
        }

        [TestMethod]
        public void TakeTomes_OnASummonerOnlyTier_TakesNothing_NotAThrow()
        {
            var store = MixedStore();
            var m = NewManager(store);
            var consumed = 0;

            var r = DriftTierTurnIn.TakeTomes(m, store.Get("solo"), null, _ => { consumed++; return true; });

            Assert.AreEqual(DriftTomeTake.Missing, r);
            Assert.AreEqual(0, consumed);
        }

        [TestMethod]
        public void Arm_RefusesASummonerOnlyTier()
        {
            var m = NewManager(MixedStore());
            var req = new DriftTierArmRequest { NpcGuid = 0, NpcHandle = null, Starter = new DriftTierStarter(1, "Admin") };

            Assert.AreEqual(DriftTierArmRefusal.SummonerOnly, m.Arm("solo", req, out _, ignoreMasterSwitch: true, allowDraft: true));
            Assert.AreEqual(DriftTierState.Idle, m.StateOf("solo"));
            Assert.AreEqual(DriftTierArmRefusal.SummonerOnly, m.Arm("solo", req, out _), "refused before the master switch and draft checks too");
        }

        [TestMethod]
        public void StatusLines_ShowTheMode()
        {
            var lines = NewManager(MixedStore()).StatusLines();

            Assert.IsTrue(lines.Any(l => l.StartsWith("solo") && l.Contains("[summoner-only]")), string.Join(" | ", lines));
            Assert.IsFalse(lines.Any(l => l.StartsWith("testtier") && l.Contains("[summoner-only]")));
        }
    }
}
