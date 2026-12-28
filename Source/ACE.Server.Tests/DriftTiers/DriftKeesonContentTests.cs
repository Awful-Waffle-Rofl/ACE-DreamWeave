using System.Linq;
using System.Text.RegularExpressions;
using ACE.Server.DriftTiers;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.ThreadDungeons;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static ACE.Server.Tests.DriftTiers.DriftBossRoomContentTestKit;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>
    /// Pins the shipped Drift Lugian Assault content (Content/drift-tiers/keeson.json and weenies 1009305-1009309) against the tier JSON that
    /// consumes it, in the shape of DriftNexusContentTests: the spec values and texts, one authored weenie per wcid, no link to the retail
    /// Captain's quest chain, the guaranteed chain link drop beside the wielded maces, the kill rewards (recomputed from the Threads standard, never a
    /// literal), the scales, the wake shout, the link's own pickup quest and underlay, and the egg and pedestal placement.
    /// </summary>
    [TestClass]
    public class DriftKeesonContentTests
    {
        private const uint Captain = 1009305, Guardian = 1009306, Link = 1009307;
        private const uint KeesonsMace = 1009308, RetailKeesonsMace = 51898, LugianMace = 1009309;

        private const string Shout = "Drifted Captain Keeson grunts, \"Commander Presk has not answered his door in a very long time, and he is not to be disturbed. Guards! Kill them again!\"";

        private static DriftTierSummonerSiteDef Site() => Tier("keeson").SummonerSites.Single();

        [TestMethod]
        public void KeesonJson_Loads_SummonerOnly_WithTheSpecValues()
        {
            var t = Tier("keeson");
            var site = Site();

            Assert.AreEqual("keeson", t.Id);
            Assert.AreEqual("Drifted Captain Keeson", t.DisplayName);
            Assert.IsTrue(t.Enabled);
            Assert.IsTrue(t.IsSummonerOnly);
            Assert.IsNull(t.TurnIn);
            Assert.IsNull(t.DefenseDef);
            Assert.AreEqual(250, t.MinPlayerTargetLevel);
            Assert.AreEqual(1, t.SummonerSites.Count);

            Assert.AreEqual("treasury-guard", site.SiteId);
            Assert.AreEqual(0x5951010Eu, site.Position.Cell);
            Assert.AreEqual((70f, -90f, 0.01f), (site.Position.X, site.Position.Y, site.Position.Z), "the retail Captain's spot");
            Assert.AreEqual(Captain, site.BossWcid);
            Assert.AreEqual(475, site.BossLevel);
            Assert.IsNull(site.BossDisplayLevel, "no bossDisplayLevel");
            Assert.AreEqual(600_000, site.BossMaxHealth, "owner 2026-12-24");
            Assert.IsNull(site.Hazard, "no hazard block");
            Assert.AreEqual(3, site.AddCount);
            Assert.AreEqual(450, site.AddLevel);
            CollectionAssert.AreEqual(new[] { Guardian, Guardian, Guardian }, Enumerable.Range(0, site.AddCount).Select(site.AddWcidAt).ToArray());
            CollectionAssert.AreEqual(new[] { (0x5951010Bu, 60f, -90f), (0x59510111u, 80f, -90f), (0x5951010Du, 70f, -80f) },
                site.AddPositions.Select(p => (p.Cell, p.X, p.Y)).ToArray(), "the three retail Guardian spots, in order");
            Assert.AreEqual(30, site.TetherRadius);
            Assert.AreEqual(900, site.TtlSeconds);
            Assert.AreEqual(300, site.RearmSeconds);
            Assert.AreEqual(120, site.IdleDespawnSeconds);
            Assert.AreEqual(60, site.AddsLingerSeconds);
            Assert.AreEqual(51920u, site.Window.OpenOnDeathOfWcid);
            Assert.AreEqual(300, site.Window.OpenSeconds);
            Assert.AreEqual(0, site.Window.HoldEvents.Count, "retail 51920 has no Death emote and no signal, so nothing to hold");
            Assert.AreEqual(0, site.Window.HoldSignals.Count);
            Assert.AreEqual((0x59510112u, 75.5f, -99.5f, 0f), (site.Window.PedestalPosition.Cell, site.Window.PedestalPosition.X, site.Window.PedestalPosition.Y, site.Window.PedestalPosition.Z));
            Assert.AreEqual((0x59510112u, 75.5f, -99.5f, 0.9f), (site.Window.EggPosition.Cell, site.Window.EggPosition.X, site.Window.EggPosition.Y, site.Window.EggPosition.Z));
            Assert.AreEqual("The stone splits with violet light, and Drifted Captain Keeson strides out of the Drift with his Guardians around him.", site.Texts.Summoned);
            Assert.AreEqual("The stone is dark. Drifted Captain Keeson is already here.", site.Texts.Busy);
            Assert.AreEqual("The stone is still cooling. ({time} remaining)", site.Texts.Cooldown);
            Assert.AreEqual("The stone is cold and silent. Only Captain Keeson's fall will wake it.", site.Texts.Disabled);
        }

        [TestMethod]
        public void EveryWcidTheTierNames_HasExactlyOneAuthoredWeenie()
        {
            var site = Site();
            var named = new[] { site.BossWcid }.Concat(site.AllAddWcids()).Distinct().ToArray();

            CollectionAssert.AreEquivalent(new[] { Captain, Guardian }, named);
            StringAssert.Contains(Code(Captain), $"(1009305, 9, {Link}, ", "the boss drops the link (named by its create_list, not by the JSON)");

            foreach (var wcid in named.Append(Link).Append(KeesonsMace).Append(LugianMace))
            {
                StringAssert.Contains(WeenieSql(wcid), $"-- @owns: wcid:{wcid}\n", wcid.ToString());
                StringAssert.Contains(WeenieSql(wcid), "-- @owner: drift-tier-keeson\n", wcid.ToString());
            }
        }

        [TestMethod]
        public void Egg_IsWithin15m_OfTheSite_OnItsPedestal_AndClearOfTheAddPoints() => AssertEggOnPedestalWithinRule(Site());

        [TestMethod]
        public void NoPlacementUnit_PlacesTheEggOrPedestal() => AssertNoPlacementUnitPlacesTheEggOrPedestal("keeson");

        [TestMethod]
        public void EverySpawnedBody_IsAMobileCreature_WithNoRetailCounterLink()
        {
            AssertMobileWithNoRetailLink(Captain, Shout);
            AssertMobileWithNoRetailLink(Guardian);
        }

        [TestMethod]
        public void Captain_DropsNineDriftedLinks_Guaranteed_AndKeepsHisMace() =>
            AssertDropsOnlyTheTrophy(Captain, Link, 9, new[] { KeesonsMace }, 51920, 51918, 34964, RetailKeesonsMace);

        [TestMethod]
        public void Captain_IsHalfHollow_ThroughTheMaceHeWields() => AssertHalfHollowThroughItsWieldedWeapon(Captain);

        [TestMethod]
        public void Guardian_IsHalfHollow_ThroughTheMaceItWields() => AssertHalfHollowThroughItsWieldedWeapon(Guardian);

        private static void AssertHalfHollowThroughItsWieldedWeapon(uint body)
        {
            var wielded = Regex.Matches(Block(Code(body), "create_list"), $@"\({body}, 2, (?<wcid>\d+), ").Select(m => uint.Parse(m.Groups["wcid"].Value)).Single();

            AssertResolvesHalfHollow(BuildFromContent(wielded), BuildFromContent(body));
        }

        [TestMethod]
        public void Guardians_HaveNoLoot_OnlyTheirMace() => AssertNoLoot(Guardian, LugianMace);

        [TestMethod]
        public void KillRewards_AreTheThreadsStandard()
        {
            var site = Site();

            AssertKillReward(Captain, site.BossLevel, DungeonRole.Boss, site.BossLevel);
            AssertKillReward(Guardian, site.AddLevel, DungeonRole.Elite, 0);
        }

        [TestMethod]
        public void TheScalesFitTheDoorway()
        {
            // The room's one ground-level doorway (0x59510109 to 0x5951010A) is 3.00 m high and the model at 1.5 is 3.11 m: Keeson, melee only,
            // could not follow a player out and could be shot from the corridor for free (cells --clearance --fits=0x02000A0B@1.4).
            Assert.AreEqual(1.4, FloatValue(Captain, 39));
            Assert.AreEqual(1.2, FloatValue(Guardian, 39));
        }

        [TestMethod]
        public void Guardian_CarriesNoDamageRatingRows()
        {
            var ints = Block(Code(Guardian), "int");

            StringAssert.Contains(ints, "(1009306, 146,", "positive control: the int block is read");

            foreach (var type in new[] { 307, 308, 313, 314 })
                Assert.IsFalse(Regex.IsMatch(ints, $@"\({Guardian},\s+{type},"), $"no PropertyInt {type}: an Elite spawn keeps authored ratings");
        }

        // ---- the Dusk Indigo look (owner pick 2026-12-23) ----

        private static System.Collections.Generic.List<(uint Pal, int Off, int Len)> PaletteRows(uint wcid) =>
            Regex.Matches(Block(Code(wcid), "palette"), $@"\({wcid}, (?<pal>\d+), (?<off>\d+), (?<len>\d+)\)")
                .Select(m => (uint.Parse(m.Groups["pal"].Value), int.Parse(m.Groups["off"].Value), int.Parse(m.Groups["len"].Value))).ToList();

        [TestMethod]
        public void BothBodies_CarryTheDuskIndigoPaletteRows_InLoadOrder()
        {
            CollectionAssert.AreEqual(new[] { (67113160u, 0, 64), (67113857u, 64, 8), (67114422u, 160, 32), (67116702u, 128, 32) }, PaletteRows(Captain));
            CollectionAssert.AreEqual(new[] { (67113160u, 0, 64), (67113857u, 64, 8), (67114422u, 160, 32), (67115988u, 128, 32) }, PaletteRows(Guardian));

            foreach (var wcid in new[] { Captain, Guardian })
            {
                var units = PaletteRows(wcid).SelectMany(r => Enumerable.Range(r.Off, r.Len)).ToList();

                Assert.AreEqual(units.Count, units.Distinct().Count(), $"{wcid}: no two palette rows overlap");
                Assert.IsTrue(units.All(u => u >= 0 && u < 256), $"{wcid}: every row inside the palette");
            }
        }

        [TestMethod]
        public void BothBodies_RestateTheClothingBaseParts_BeforeTheirPaletteRows()
        {
            var parts = new[] { (0, 16785699), (2, 16785662), (5, 16785662), (7, 16785659), (9, 16785701), (12, 16785701), (19, 16785704), (20, 16785705) };
            var textures = new[]
            {
                (0, 83893224, 83893223), (0, 83893231, 83893230), (2, 83893218, 83893217), (5, 83893218, 83893217), (7, 83893227, 83893213),
                (7, 83893214, 83893213), (9, 83893218, 83893217), (12, 83893218, 83893217), (19, 83893240, 83893239), (20, 83893240, 83893239),
            };

            foreach (var wcid in new[] { Captain, Guardian })
            {
                var sql = Code(wcid);

                CollectionAssert.AreEqual(parts, Regex.Matches(Block(sql, "anim_part"), $@"\({wcid}, (?<i>\d+), (?<m>\d+)\)")
                    .Select(m => (int.Parse(m.Groups["i"].Value), int.Parse(m.Groups["m"].Value))).ToArray(), $"{wcid}: part swaps");
                CollectionAssert.AreEqual(textures, Regex.Matches(Block(sql, "texture_map"), $@"\({wcid}, (?<i>\d+), (?<o>\d+), (?<n>\d+)\)")
                    .Select(m => (int.Parse(m.Groups["i"].Value), int.Parse(m.Groups["o"].Value), int.Parse(m.Groups["n"].Value))).ToArray(), $"{wcid}: texture swaps");

                var palette = sql.IndexOf("weenie_properties_palette", System.StringComparison.Ordinal);
                var animPart = sql.IndexOf("weenie_properties_anim_part", System.StringComparison.Ordinal);
                var textureMap = sql.IndexOf("weenie_properties_texture_map", System.StringComparison.Ordinal);

                Assert.IsTrue(animPart >= 0 && animPart < textureMap && textureMap < palette, $"{wcid}: anim_part, texture_map, then palette");
                Assert.IsTrue(Regex.IsMatch(Block(sql, "d_i_d"), $@"\({wcid},\s+6, 0x040010C6\)"), $"{wcid}: PaletteBase stays retail's");
            }
        }

        [TestMethod]
        public void Link_CarriesItsOwnPickupQuest_AndTheTrophyFlags()
        {
            AssertTrophy(Link, "DriftKeesonLinkPickup", "LinkofaFalatacotChainPickupTimer", 34964, "DriftKeesonLinkPickup.sql");

            Assert.IsTrue(Regex.IsMatch(Code(Link), @"VALUES \(1009307, 'ace1009307-driftedlinkofarynthidchain', 1, "), "a Generic, as retail");
            Assert.IsTrue(Regex.IsMatch(Block(Code(Link), "d_i_d"), $@"\({Link},\s+1, 0x020016A4\)"), "the chain link model (owner pick 2026-12-24)");
            Assert.IsTrue(Regex.IsMatch(Block(Code(Link), "d_i_d"), $@"\({Link},\s+8, 0x060065FF\)"), "the chain link icon");
            Assert.IsTrue(HasBool(Link, 23, "True"), "DestroyOnSell");
            Assert.IsTrue(HasBool(Link, 69, "False"), "not sellable");

            foreach (var type in new[] { 11, 12 })
                Assert.IsFalse(Regex.IsMatch(Block(Code(Link), "int"), $@"\({Link},\s+{type},"), $"not stackable: no PropertyInt {type}");
        }

        [TestMethod]
        public void Link_NameAndLongDesc_PointToPresk()
        {
            StringAssert.Contains(Code(Link), "'Drifted Link of a Rynthid Chain'");
            StringAssert.Contains(Code(Link), "'One link of the chain the Rynthid put on Captain Keeson, in a world where they won. Take it to Commander Presk, behind the treasury door.'");
        }

        [TestMethod]
        public void RetireMigration_ClearsExactlyTheOldRaksaaTurnIn()
        {
            const string relative = "Content/migrations/2026-12-24_retire_drift_keeson_raksaa_turnin.sql";
            var sql = Regex.Replace(PooledLootSourceText.ReadRaw(relative), @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);

            CollectionAssert.AreEqual(new[]
            {
                "DELETE FROM `weenie_properties_emote` WHERE `object_Id` = 51923 AND `category` = 1 AND `weenie_Class_Id` = 1009307;",
                "DELETE FROM `weenie_properties_emote` WHERE `object_Id` = 51923 AND `category` IN (12, 13, 22, 23) AND `quest` IN ('DriftKeesonReward', 'DriftKeesonRewardRoom', 'DriftKeesonRewardScroll');",
                "DELETE FROM `quest` WHERE `name` = 'DriftKeesonScrollPickup';",
            }, Regex.Matches(sql, @"^(?![ \t]*--)[ \t]*\S.*$", RegexOptions.Multiline).Select(m => m.Value.Trim()).ToArray(), "three exact deletes and nothing else, so Raksaa's retail sets stay");
            AssertFilesAreAscii(new[] { relative });
        }

        [TestMethod]
        public void Files_AreAscii()
        {
            AssertFilesAreAscii(new[] { "Content/drift-tiers/keeson.json", "Content/sql/quests/DriftKeesonReward.sql", "Content/sql/quests/DriftKeesonLinkPickup.sql",
                "Content/sql/patches/drift_keeson_reward.sql", WeenieRelative(Captain), WeenieRelative(Guardian), WeenieRelative(Link), WeenieRelative(KeesonsMace), WeenieRelative(LugianMace) });
        }
    }
}
