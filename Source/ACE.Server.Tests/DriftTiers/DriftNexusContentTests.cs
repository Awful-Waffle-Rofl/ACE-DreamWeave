using System.Linq;
using System.Text.RegularExpressions;
using ACE.Server.DriftTiers;
using ACE.Server.ThreadDungeons;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static ACE.Server.Tests.DriftTiers.DriftBossRoomContentTestKit;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>
    /// Pins the shipped Drift Nexus Crawl content (Content/drift-tiers/nexus.json and weenies 1009200-1009203) against the tier JSON that
    /// consumes it, in the shape of DriftCuratorContentTests: the spec values and texts, the mixed add list (addWcids) the runtime reads by index,
    /// one authored weenie per wcid, no link to the retail Master's quest chain, the guaranteed mask drop, the kill rewards (recomputed from the
    /// Threads standard, never a literal), the picked look (Abyss Teal palette rows, the Servant's restated ClothingBase head part, scales), the
    /// mask's own pickup quest and underlay, and the egg and pedestal placement.
    /// </summary>
    [TestClass]
    public class DriftNexusContentTests
    {
        private const uint Master = 1009200, Servant = 1009201, Minion = 1009202, Mask = 1009203;

        private static DriftTierSummonerSiteDef Site() => Tier("nexus").SummonerSites.Single();

        private static System.Collections.Generic.List<(string Pal, int Off, int Len)> PaletteRows(uint wcid) =>
            Regex.Matches(Block(Code(wcid), "palette"), $@"\({wcid}, (?<pal>\d+), (?<off>\d+), (?<len>\d+)\)")
                .Select(m => (m.Groups["pal"].Value, int.Parse(m.Groups["off"].Value), int.Parse(m.Groups["len"].Value))).ToList();

        [TestMethod]
        public void NexusJson_Loads_SummonerOnly_WithTheSpecValues()
        {
            var t = Tier("nexus");
            var site = Site();

            Assert.AreEqual("nexus", t.Id);
            Assert.AreEqual("The Drifted Nexus Master", t.DisplayName);
            Assert.IsTrue(t.Enabled);
            Assert.IsTrue(t.IsSummonerOnly);
            Assert.IsNull(t.TurnIn);
            Assert.IsNull(t.DefenseDef);
            Assert.AreEqual(250, t.MinPlayerTargetLevel);
            Assert.AreEqual(1, t.SummonerSites.Count);

            Assert.AreEqual("master-room", site.SiteId);
            Assert.AreEqual(2130837918u, site.Position.Cell);
            Assert.AreEqual(Master, site.BossWcid);
            Assert.AreEqual(450, site.BossLevel);
            Assert.IsNull(site.BossDisplayLevel, "no bossDisplayLevel");
            Assert.IsNull(site.BossMaxHealth, "no bossMaxHealth: the boss keeps the curve's health");
            Assert.IsNull(site.Hazard, "no hazard block");
            Assert.AreEqual(4, site.AddCount);
            Assert.AreEqual(425, site.AddLevel);
            CollectionAssert.AreEqual(new uint[] { 2130837919, 2130837919, 2130837910, 2130837927 }, site.AddPositions.Select(p => p.Cell).ToArray(), "the four retail add rows, servants first");
            Assert.AreEqual(30, site.TetherRadius);
            Assert.AreEqual(900, site.TtlSeconds);
            Assert.AreEqual(300, site.RearmSeconds);
            Assert.AreEqual(120, site.IdleDespawnSeconds);
            Assert.AreEqual(60, site.AddsLingerSeconds);
            Assert.AreEqual(40803u, site.Window.OpenOnDeathOfWcid);
            Assert.AreEqual(300, site.Window.OpenSeconds);
            Assert.AreEqual(0, site.Window.HoldEvents.Count, "retail 40803 has no Death emote and no signal, so nothing to hold");
            Assert.AreEqual(0, site.Window.HoldSignals.Count);
            Assert.AreEqual("The stone flares teal, and the Drifted Apostate Nexus Master tears free of the Drift.", site.Texts.Summoned);
            Assert.AreEqual("The stone is dark. The Drifted Nexus Master is already here.", site.Texts.Busy);
            Assert.AreEqual("The stone is still cooling. ({time} remaining)", site.Texts.Cooldown);
            Assert.AreEqual("The stone is cold and silent. Only the Apostate Nexus Master's fall will wake it.", site.Texts.Disabled);
        }

        [TestMethod]
        public void TheMixedAddList_IsWhatTheRuntimeReadsByIndex()
        {
            // The consumer: the spawner asks AddWcidAt(i) for add i, with addPositions[i] as its point (DriftSummoner). Two Servants stand on the two
            // servant rows (retail guids 2012225751/2) and two Hollow Minions on the two minion rows (2012225754/5), so index i must name the body
            // the retail row held, not the single addWcid.
            var site = Site();

            CollectionAssert.AreEqual(new uint[] { Servant, Servant, Minion, Minion }, Enumerable.Range(0, site.AddCount).Select(site.AddWcidAt).ToArray());
            CollectionAssert.AreEqual(new uint[] { Servant, Servant, Minion, Minion }, site.AddWcids.ToArray(), "the authored list");
            CollectionAssert.AreEquivalent(new[] { Servant, Minion }, site.AllAddWcids().Distinct().ToArray(), "every body the room can spawn");
            Assert.AreEqual(site.AddCount, site.AddWcids.Count);
            Assert.AreEqual(site.AddCount, site.AddPositions.Count);
            Assert.AreEqual((2130837919u, 2130837919u), (site.AddPositions[0].Cell, site.AddPositions[1].Cell), "servant rows");
        }

        [TestMethod]
        public void EveryWcidTheTierNames_HasExactlyOneAuthoredWeenie()
        {
            var site = Site();
            var named = new[] { site.BossWcid }.Concat(site.AllAddWcids()).Distinct().ToArray();

            CollectionAssert.AreEquivalent(new[] { Master, Servant, Minion }, named);
            StringAssert.Contains(Code(Master), $"(1009200, 9, {Mask}, ", "the boss drops the mask (named by its create_list, not by the JSON)");

            foreach (var wcid in named.Append(Mask))
            {
                StringAssert.Contains(WeenieSql(wcid), $"-- @owns: wcid:{wcid}\n", wcid.ToString());
                StringAssert.Contains(WeenieSql(wcid), "-- @owner: drift-tier-nexus\n", wcid.ToString());
            }
        }

        [TestMethod]
        public void Egg_IsWithin15m_OfTheSite_OnItsPedestal_AndClearOfTheAddPoints() => AssertEggOnPedestalWithinRule(Site());

        [TestMethod]
        public void NoPlacementUnit_PlacesTheEggOrPedestal() => AssertNoPlacementUnitPlacesTheEggOrPedestal("nexus");

        [TestMethod]
        public void EverySpawnedBody_IsAMobileCreature_WithNoRetailCounterLink()
        {
            foreach (var wcid in new[] { Master, Servant, Minion })
                AssertMobileWithNoRetailLink(wcid);
        }

        [TestMethod]
        public void Master_DropsNineDriftedMasks_Guaranteed() => AssertDropsOnlyTheTrophy(Master, Mask, 9, 40803, 40804, 40805); // one per member of a full fellowship (owner ruling 2026-12-18)

        [TestMethod]
        public void Adds_HaveNoLoot()
        {
            AssertNoLoot(Servant);
            AssertNoLoot(Minion);
        }

        [TestMethod]
        public void KillRewards_AreTheThreadsStandard()
        {
            var site = Site();

            AssertKillReward(Master, site.BossLevel, DungeonRole.Boss, site.BossLevel);
            AssertKillReward(Servant, site.AddLevel, DungeonRole.Elite, 0);
            AssertKillReward(Minion, site.AddLevel, DungeonRole.Elite, 0);
        }

        // ---- the Abyss Teal look (owner pick 2026-12-17, option 5) ----

        [TestMethod]
        public void MasterAndServant_CarryTheAbyssTealRows_AccentsFirstThenTheBaseAroundThem()
        {
            // Rows load in (sub_Palette_Id, offset, length) order (WorldDatabase.cs:242), so the violet accents (0x0400137D = 67113853, the lower
            // id) come first and the base 0x04001BC6 (= 67115974) is split around them. The base covers the whole palette minus the 64 accent units.
            var expected = new[] { ("67113853", 48, 16), ("67113853", 176, 48), ("67115974", 0, 48), ("67115974", 64, 112), ("67115974", 224, 32) };

            foreach (var wcid in new[] { Master, Servant })
            {
                var rows = PaletteRows(wcid);

                CollectionAssert.AreEqual(expected, rows, $"{wcid}: accents, then the base split around them");
                Assert.AreEqual(256 - 64, rows.Where(r => r.Pal == "67115974").Sum(r => r.Len), $"{wcid}: the base covers the whole palette minus the 64 accent units");
                Assert.IsTrue(rows.All(r => r.Off <= 255 && r.Len <= 255 && r.Off + r.Len <= 256), $"{wcid}: every row inside the palette");
            }
        }

        [TestMethod]
        public void Minion_CarriesTheAbyssTealRows()
        {
            var rows = PaletteRows(Minion);

            CollectionAssert.AreEqual(new[] { ("67113853", 104, 16), ("67116725", 0, 104), ("67116725", 120, 136) }, rows, "the violet accent (67113853), then base 0x04001EB5 (67116725) around it");
            Assert.AreEqual(256 - 16, rows.Where(r => r.Pal == "67116725").Sum(r => r.Len));
        }

        [TestMethod]
        public void TheServant_RestatesItsClothingBaseHeadPart_BeforeItsPaletteRows()
        {
            // The retail Servant is ClothingBase-driven (0x100000C1); `clothingeffects` lists part 9 -> model 0x01000D9E (16780702) with the texture swap
            // 0x05000F6C (83890028) -> 0x05000F6B (83890027) for its Setup. A palette row makes the client ignore the ClothingBase (trap 5), so both are restated.
            var sql = Code(Servant);

            Assert.IsTrue(Regex.IsMatch(Block(sql, "anim_part"), @"\(1009201, 9, 16780702\)"), "the head part is restated");
            Assert.IsTrue(Regex.IsMatch(Block(sql, "texture_map"), @"\(1009201, 9, 83890028, 83890027\)"), "its texture swap is restated");
            Assert.IsTrue(sql.IndexOf("weenie_properties_anim_part", System.StringComparison.Ordinal) < sql.IndexOf("weenie_properties_palette", System.StringComparison.Ordinal), "head part before palette rows");
        }

        [TestMethod]
        public void MasterAndMinion_HaveNoPartSwapToRestate()
        {
            // clothingeffects (dat-only, 2026-12-17): 0x100007AF for Setup 0x020019F4 and 0x10000489 for Setup 0x02000938 list 0 CloObjectEffects.
            foreach (var wcid in new[] { Master, Minion })
            {
                Assert.AreEqual(string.Empty, Block(Code(wcid), "anim_part"), $"{wcid}: no part swap in its ClothingBase");
                Assert.AreEqual(string.Empty, Block(Code(wcid), "texture_map"), $"{wcid}: no texture swap in its ClothingBase");
            }
        }

        [TestMethod]
        public void PaletteBase_StaysTheRetailValue_AndTheScalesArePicked()
        {
            // PaletteBase must equal the body textures' DefaultPaletteId, so it stays the retail value of each clone.
            Assert.IsTrue(Regex.IsMatch(Block(Code(Master), "d_i_d"), @"\(1009200,\s+6, 0x040009B2\)"));
            Assert.IsTrue(Regex.IsMatch(Block(Code(Servant), "d_i_d"), @"\(1009201,\s+6, 0x040009B2\)"));
            Assert.IsTrue(Regex.IsMatch(Block(Code(Minion), "d_i_d"), @"\(1009202,\s+6, 0x04001007\)"));

            Assert.AreEqual(1.4, FloatValue(Master, 39));
            Assert.AreEqual(1.25, FloatValue(Servant, 39));
            Assert.AreEqual(1.25, FloatValue(Minion, 39));
        }

        [TestMethod]
        public void Mask_CarriesItsOwnPickupQuest_NeverTheRetailOne() => AssertTrophy(Mask, "DriftNexusMaskPickup", "'ApostateBrokenMaskPickupTimer'", 40804, "DriftNexusMaskPickup.sql");

        [TestMethod]
        public void Mask_LongDesc_NamesNed()
        {
            StringAssert.Contains(Code(Mask), "'A broken mask that came back through the Drift. It is colder than the Master''s own, and it hums faintly. Ned the Clever in Zaikhal would want to see it.'");
        }

        [TestMethod]
        public void Files_AreAscii()
        {
            AssertFilesAreAscii(new[] { "Content/drift-tiers/nexus.json", "Content/sql/quests/DriftNexusReward.sql", "Content/sql/quests/DriftNexusMaskPickup.sql",
                "Content/sql/patches/drift_nexus_reward.sql", WeenieRelative(Master), WeenieRelative(Servant), WeenieRelative(Minion), WeenieRelative(Mask) });
        }
    }
}
