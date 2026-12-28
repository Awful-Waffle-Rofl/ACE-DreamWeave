using System.Linq;
using System.Text.RegularExpressions;
using ACE.Server.DriftTiers;
using ACE.Server.ThreadDungeons;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static ACE.Server.Tests.DriftTiers.DriftBossRoomContentTestKit;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>
    /// Pins the shipped Drift Virindi Rescue content (Content/drift-tiers/dravann.json and weenies 1009225 and 1009226) against the tier JSON
    /// that consumes it, in the shape of DriftCuratorContentTests: the spec values and texts, one authored weenie per wcid, no link to the retail
    /// Dravann's quest chain, the guaranteed Essence drop, the kill reward (recomputed from the Threads standard, never a literal), the picked
    /// look (palette template 39, scale 1.25, no graft rows), the Essence's own pickup quest and underlay, and the egg and pedestal placement.
    /// </summary>
    [TestClass]
    public class DriftDravannContentTests
    {
        private const uint Dravann = 1009225, Essence = 1009226, RetailEssence = 45858;

        private static DriftTierSummonerSiteDef Site() => Tier("dravann").SummonerSites.Single();

        [TestMethod]
        public void DravannJson_Loads_SummonerOnly_WithTheSpecValues()
        {
            var t = Tier("dravann");
            var site = Site();

            Assert.AreEqual("dravann", t.Id);
            Assert.AreEqual("Drifted Dravann", t.DisplayName);
            Assert.IsTrue(t.Enabled);
            Assert.IsTrue(t.IsSummonerOnly);
            Assert.IsNull(t.TurnIn);
            Assert.IsNull(t.DefenseDef);
            Assert.AreEqual(250, t.MinPlayerTargetLevel);
            Assert.AreEqual(1, t.SummonerSites.Count);

            Assert.AreEqual("arena", site.SiteId);
            Assert.AreEqual(1448411399u, site.Position.Cell);
            Assert.AreEqual(Dravann, site.BossWcid);
            Assert.AreEqual(450, site.BossLevel);
            Assert.IsNull(site.BossDisplayLevel, "no bossDisplayLevel: the shown level is the scaled level");
            Assert.IsNull(site.BossMaxHealth, "no bossMaxHealth: the boss keeps the curve's health");
            Assert.IsNull(site.Hazard, "no hazard block");
            Assert.AreEqual(0, site.AddCount, "he fights alone");
            Assert.AreEqual(0u, site.AddWcid);
            Assert.IsTrue(site.AddPositions == null || site.AddPositions.Count == 0, "no add positions");
            Assert.AreEqual(30, site.TetherRadius);
            Assert.AreEqual(900, site.TtlSeconds);
            Assert.AreEqual(300, site.RearmSeconds);
            Assert.AreEqual(120, site.IdleDespawnSeconds);
            Assert.AreEqual(45855u, site.Window.OpenOnDeathOfWcid);
            Assert.AreEqual(300, site.Window.OpenSeconds);
            Assert.AreEqual(0, site.Window.HoldEvents.Count, "retail Dravann has no Death emote and no signal, so nothing to hold");
            Assert.AreEqual(0, site.Window.HoldSignals.Count);
            Assert.AreEqual("The stone cracks with violet light, and Drifted Dravann steps out of the Drift.", site.Texts.Summoned);
            Assert.AreEqual("The stone is dark. Drifted Dravann is already here.", site.Texts.Busy);
            Assert.AreEqual("The stone is still cooling. ({time} remaining)", site.Texts.Cooldown);
            Assert.AreEqual("The stone is cold and silent. Only Dravann's fall will wake it.", site.Texts.Disabled);
        }

        [TestMethod]
        public void EveryWcidTheTierNames_HasExactlyOneAuthoredWeenie()
        {
            var site = Site();

            Assert.AreEqual(Dravann, site.BossWcid);
            StringAssert.Contains(Code(Dravann), $"(1009225, 9, {Essence}, ", "the boss drops the Essence (named by its create_list, not by the JSON)");

            foreach (var wcid in new[] { Dravann, Essence })
            {
                StringAssert.Contains(WeenieSql(wcid), $"-- @owns: wcid:{wcid}\n", wcid.ToString());
                StringAssert.Contains(WeenieSql(wcid), "-- @owner: drift-tier-dravann\n", wcid.ToString());
            }
        }

        [TestMethod]
        public void Egg_IsWithin15m_OfTheSite_OnItsPedestal() => AssertEggOnPedestalWithinRule(Site());

        [TestMethod]
        public void NoPlacementUnit_PlacesTheEggOrPedestal() => AssertNoPlacementUnitPlacesTheEggOrPedestal("dravann");

        [TestMethod]
        public void DriftedDravann_IsHalfHollow() => AssertResolvesHalfHollow(null, BuildFromContent(Dravann));

        [TestMethod]
        public void DriftedDravann_IsMobile_WithNoRetailLink() => AssertMobileWithNoRetailLink(Dravann);

        [TestMethod]
        public void DriftedDravann_DropsOnlyTheDriftedEssence_Guaranteed() => AssertDropsOnlyTheTrophy(Dravann, Essence, 9, 45855, RetailEssence);

        [TestMethod]
        public void DriftedDravann_KillReward_IsTheThreadsStandard_AtBossLevel450() => AssertKillReward(Dravann, Site().BossLevel, DungeonRole.Boss, Site().BossLevel);

        [TestMethod]
        public void DriftedDravann_CarriesTheS2Look_NoGraftRows()
        {
            var sql = Code(Dravann);

            // Owner pick 2026-12-17, option S2: the stock palette template 39 (retail 2) at the retail shade 0.5. Scale 1.25 (retail 1.2): owner ruling 2026-12-23,
            // down from 1.68, at which he stood 3.87 m tall and could not pass the 3.00 m exits of his arena.
            Assert.IsTrue(Int(Dravann, 3, 39), "PaletteTemplate 39");
            Assert.AreEqual(0.5, FloatValue(Dravann, 12), "the retail shade");
            Assert.AreEqual(1.25, FloatValue(Dravann, 39), "DefaultScale: he must fit the 3.00 m arena exits");
            Assert.AreEqual(string.Empty, Block(sql, "palette"), "no graft: a palette row would make the client ignore the ClothingBase");
            Assert.AreEqual(string.Empty, Block(sql, "anim_part"));
            Assert.AreEqual(string.Empty, Block(sql, "texture_map"));
            Assert.IsTrue(Regex.IsMatch(Block(sql, "d_i_d"), @"\(1009225,\s+7, 0x10000489\)"), "the retail ClothingBase stays");
            Assert.IsTrue(Regex.IsMatch(Block(sql, "d_i_d"), @"\(1009225,\s+1, 0x02000938\)"), "the retail Setup stays");
            Assert.AreEqual("'Drifted Dravann'", Regex.Match(Block(sql, "string"), @"\(1009225,\s+1, (?<n>'[^']*')\)").Groups["n"].Value);
        }

        [TestMethod]
        public void Essence_CarriesItsOwnPickupQuest_NeverTheRetailOne() => AssertTrophy(Essence, "DriftDravannEssencePickup", "'DravannEssencePickup'", RetailEssence, "DriftDravannEssencePickup.sql");

        [TestMethod]
        public void Essence_LongDesc_NamesOmarah()
        {
            StringAssert.Contains(Code(Essence), "'Dravann''s essence, twisted by the Drift. It flickers teal and violet. Omarah, beneath Plateau Village, would want to see it.'");
        }

        [TestMethod]
        public void Files_AreAscii()
        {
            AssertFilesAreAscii(new[] { "Content/drift-tiers/dravann.json", "Content/sql/quests/DriftDravannReward.sql", "Content/sql/quests/DriftDravannEssencePickup.sql",
                "Content/sql/patches/drift_dravann_reward.sql", WeenieRelative(Dravann), WeenieRelative(Essence) });
        }
    }
}
