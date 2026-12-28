using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

using ACE.Server.DriftTiers;
using ACE.Server.Tests.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>The defense block's schema (DriftDefenseSchema): defaults, the draft/enabled split, every range, and the shipped numbers.</summary>
    [TestClass]
    public class DriftDefenseSchemaTests
    {
        private static JsonObject Good() => (JsonObject)DriftTierTestData.Good()["defense"].DeepClone();

        private static DriftDefenseDef Parse(JsonNode o, bool enabled, out string refusal)
            => DriftDefenseSchema.Parse(JsonDocument.Parse(o.ToJsonString()).RootElement, enabled, out refusal);

        private static void Refused(JsonObject o, string field, bool enabled = true)
        {
            Assert.IsNull(Parse(o, enabled, out var r), "should be refused for " + field);
            StringAssert.Contains(r, field);
        }

        [TestMethod]
        public void EmptyBlock_LoadsForADraft_WithEveryDefault()
        {
            var d = Parse(new JsonObject(), false, out var r);

            Assert.IsNotNull(d, r);
            Assert.AreEqual(0u, d.KnightWcid);
            Assert.AreEqual(300, d.KnightLingerSeconds);
            Assert.AreEqual(90.0, d.KnightUndefendedSeconds);
            Assert.AreEqual(30.0, d.KnightMinDeathSeconds);
            Assert.AreEqual(0.10, d.KnightPlayerHealCap);
            CollectionAssert.AreEqual(new[] { 60.0, 180.0, 300.0 }, d.Portals.Select(p => p.BearingDegrees).ToArray(), "default bearings 60/180/300");
            Assert.IsTrue(d.Portals.All(p => p.Distance == 50.0 && p.Wcid == 0));
            Assert.AreEqual(75, d.WaveAdvance.IntervalSeconds);
            Assert.IsTrue(d.WaveAdvance.OnCleared);
            Assert.AreEqual(40, d.WaveAdvance.MinWaveSeconds);
            Assert.AreEqual(500, d.Finale.BossLevel);
            Assert.AreEqual(3, d.Finale.EscortPerPortal);
            Assert.AreEqual(450, d.Finale.EscortLevel);
            Assert.AreEqual(1500, d.TimeoutSeconds);
            Assert.AreEqual(120.0, d.PresenceRadius);
            Assert.AreEqual(0, d.SweepWcids.Count);
        }

        [TestMethod]
        public void EmptyBlock_IsRefusedForAnEnabledTier()
        {
            Refused(new JsonObject(), "knightWcid");
        }

        [TestMethod]
        public void NotAnObject_IsRefused()
        {
            Assert.IsNull(Parse(new JsonArray(), false, out var r));
            StringAssert.Contains(r, "object");
        }

        [TestMethod]
        public void GoodBlock_LoadsEnabled()
        {
            Assert.IsNotNull(Parse(Good(), true, out var r), r);
        }

        [TestMethod]
        public void Enabled_RefusesEveryPlaceholder()
        {
            var o = Good(); o["portals"][0]["wcid"] = 0; Refused(o, "portals[].wcid");
            o = Good(); o["waves"] = new JsonArray(); Refused(o, "waves is empty");
            o = Good(); o["waves"][0]["wcidPool"] = new JsonArray(0); Refused(o, "wcidPool");
            o = Good(); o["finale"]["bossWcids"] = new JsonArray(); Refused(o, "finale.bossWcids");
            o = Good(); o["finale"]["escortWcidPool"] = new JsonArray(); Refused(o, "finale.escortWcidPool");

            // the same placeholders load on a draft
            o = Good(); o["portals"][0]["wcid"] = 0; o["waves"] = new JsonArray(); o["finale"]["bossWcids"] = new JsonArray();
            Assert.IsNotNull(Parse(o, false, out var r), r);
        }

        [TestMethod]
        public void Ranges_AreEnforced_OnDraftsToo()
        {
            var cases = new (string Path, JsonNode Value, string Field)[]
            {
                ("knightLingerSeconds", -1, "knightLingerSeconds"),
                ("knightLingerSeconds", 3601, "knightLingerSeconds"),
                ("knightUndefendedSeconds", 4, "knightUndefendedSeconds"),
                ("knightMinDeathSeconds", 601, "knightMinDeathSeconds"),
                ("knightPlayerHealCap", 1.5, "knightPlayerHealCap"),
                ("knightPlayerHealCap", -0.1, "knightPlayerHealCap"),
                ("portalScale", 0, "portalScale"),
                ("portalScale", 2.5, "portalScale"),
                ("portalSearchMin", 70, "portalSearchMin"),
                ("timeoutSeconds", 59, "timeoutSeconds"),
                ("presenceRadius", 0, "presenceRadius"),
            };

            foreach (var (path, value, field) in cases)
            {
                var o = Good();
                o[path] = value;
                Refused(o, field, enabled: false);
            }
        }

        [TestMethod]
        public void PortalHazardElement_IsOptional_AndParsesWhenValid()
        {
            var o = Good();
            o["portals"][0]["hazardElement"] = "frost";

            var d = Parse(o, false, out var r);

            Assert.IsNotNull(d, r);
            Assert.AreEqual("frost", d.Portals[0].HazardElement);
            Assert.IsNull(d.Portals[1].HazardElement, "absent: the finaleHazard block's element applies");
        }

        [TestMethod]
        public void WaveRanges_AreEnforced()
        {
            var o = Good(); o["waves"][0]["perPortal"] = 0; Refused(o, "waves[0].perPortal", false);
            o = Good(); o["waves"][0]["perPortal"] = 13; Refused(o, "waves[0].perPortal", false);
            o = Good(); o["waves"][0]["levelMin"] = 400; o["waves"][0]["levelMax"] = 300; Refused(o, "waves[0].levelMin", false);
            o = Good(); o["waves"][0]["seekerShare"] = 1.2; Refused(o, "waves[0].seekerShare", false);
            o = Good(); o["portals"][1]["distance"] = 5; Refused(o, "portals[1].distance", false);
            o = Good(); o["portals"][1]["hazardElement"] = "nether"; Refused(o, "portals[1].hazardElement", false);
            o = Good(); o["waveAdvance"] = new JsonObject { ["intervalSeconds"] = 75, ["minWaveSeconds"] = 76 }; Refused(o, "minWaveSeconds", false);
            o = Good(); o["waveAdvance"] = new JsonObject { ["intervalSeconds"] = 4 }; Refused(o, "intervalSeconds", false);
            o = Good(); o["sweepWcids"] = new JsonArray(0); Refused(o, "sweepWcids", false);
        }

        /// <summary>The shipped Summoning numbers are DEFENSE-PLAN.md v1 plus the playability-review revisions, exactly.</summary>
        [TestMethod]
        public void ShippedSummoning_DefenseMatchesThePlan()
        {
            var json = PooledLootSourceText.ReadRaw("Content/drift-tiers/summoning.json");
            var tier = DriftTierStore.ParseFile("summoning.json", json, out var diagnostic);

            Assert.IsNotNull(tier, diagnostic);
            Assert.IsTrue(tier.Enabled, "WP7 assigned every wcid and enabled the tier");

            var d = tier.DefenseDef;

            Assert.IsNull(DriftDefenseSchema.RunnableRefusal(d), "the shipped defense is runnable for /drifttier defense");
            Assert.AreEqual(1008758u, d.KnightWcid, "Defense Captain Tulmada");
            Assert.AreEqual(300, d.KnightLingerSeconds);
            Assert.AreEqual(450.0, d.KnightUndefendedSeconds, "B3, then 5x (2026-12-03: Tulmada 5x HP)");
            Assert.AreEqual(150.0, d.KnightMinDeathSeconds, "B3, then 5x (2026-12-03: Tulmada 5x HP)");
            Assert.AreEqual(0.10, d.KnightPlayerHealCap, "B3: 10% per 10 s");
            CollectionAssert.AreEqual(new uint[] { 1008765, 1008766, 1008767 }, d.Portals.Select(p => p.Wcid).ToArray());
            CollectionAssert.AreEqual(new[] { 60.0, 180.0, 300.0 }, d.Portals.Select(p => p.BearingDegrees).ToArray());
            Assert.IsTrue(d.Portals.All(p => p.Distance == 50.0));
            Assert.AreEqual(40.0, d.PortalSearchMin);
            Assert.AreEqual(60.0, d.PortalSearchMax);

            CollectionAssert.AreEqual(new[] { 4, 4, 5, 5, 6, 6 }, d.Waves.Select(w => w.PerPortal).ToArray());
            CollectionAssert.AreEqual(new[] { 350, 360, 380, 390, 410, 420 }, d.Waves.Select(w => w.LevelMin).ToArray());
            CollectionAssert.AreEqual(new[] { 380, 400, 420, 430, 450, 450 }, d.Waves.Select(w => w.LevelMax).ToArray());
            Assert.IsTrue(d.Waves.All(w => DriftDefenseRules.SeekerCount(w.PerPortal, w.SeekerShare) == (w.PerPortal + 1) / 3), "about a third seek");

            Assert.AreEqual(75, d.WaveAdvance.IntervalSeconds);
            Assert.IsTrue(d.WaveAdvance.OnCleared);
            Assert.AreEqual(40, d.WaveAdvance.MinWaveSeconds, "I4");

            // Review item 1: the trash and escorts are the 8 MOBILE Drifted cultist weenies 1008771-1008778 (Content/sql/weenies; none sets
            // AiImmobile, see DriftSummoningContentTests), never the AiImmobile retail Tendrils/Eyestalks 39451/39454/39342. The runner's Start
            // refuses any AiImmobile wcid at run time.
            var mobile = new uint[] { 1008771, 1008772, 1008773, 1008774, 1008775, 1008776, 1008777, 1008778 };
            Assert.IsTrue(d.Waves.All(w => w.WcidPool.SequenceEqual(mobile)), "every wave pool is the 8 Drifted trash types");
            CollectionAssert.AreEqual(mobile, d.Finale.EscortWcidPool);
            CollectionAssert.AreEqual(new uint[] { 1008768, 1008769, 1008770 }, d.Finale.BossWcids, "the Drifted Rift-Sovereigns");
            Assert.AreEqual(500, d.Finale.BossLevel);
            Assert.AreEqual(3, d.Finale.EscortPerPortal);
            Assert.AreEqual(450, d.Finale.EscortLevel);

            Assert.AreEqual(1500, d.TimeoutSeconds, "25 minutes");
            Assert.AreEqual(120.0, d.PresenceRadius);
            CollectionAssert.AreEqual(new uint[] { 39455 }, d.SweepWcids, "P3: leftover retail tentacles");
            StringAssert.Contains(tier.Announcements.Start, "valley floor", "the start line says Tulmada went down to the valley floor");
        }
    }
}
