using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using ACE.DatLoader;
using ACE.DatLoader.FileTypes;
using ACE.Server.DriftTiers;
using ACE.Server.Pinnacles;
using MotionTable = ACE.Server.Physics.Animation.MotionTable;
using ACE.Server.Tests.ThreadDungeons;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static ACE.Server.Tests.DriftTiers.DriftBossRoomContentTestKit;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>
    /// Pins the shipped Drift Bloodstone tier (Content/drift-tiers/bloodstone.json), through the plan the summoner builds from it, and its
    /// weenies (1009330-1009334): levels, scales, kill pay, the Amethyst look rows, no link to the retail quest chain,
    /// the boss's nine guaranteed shards and no other loot, and the shard's own pickup quest. The two dat tests read what the client and physics
    /// are handed: every swapped texture is on the model the weenie shows, and the bloodstones' motion table can run.
    /// </summary>
    [TestClass]
    public class DriftBloodstoneContentTests
    {
        private const uint Master = 1009330, Gurog = 1009331, Wight = 1009332, Bloodstone = 1009333, Shard = 1009334;
        private const uint Violet = 0x0500244D, RedCrystal = 0x05002FAD, RedGurog = 0x05002FAB;

        private static readonly uint[] Creatures = { Master, Gurog, Wight, Bloodstone };
        private static readonly uint[] Minions = { Gurog, Wight, Bloodstone };

        private static List<(uint Part, uint Old, uint New)> Textures(uint wcid) =>
            Regex.Matches(Block(Code(wcid), "texture_map"), $@"\({wcid}, (?<i>\d+), (?<o>\d+), (?<n>\d+)\)")
                .Select(m => (uint.Parse(m.Groups["i"].Value), uint.Parse(m.Groups["o"].Value), uint.Parse(m.Groups["n"].Value))).ToList();

        private static List<(uint Part, uint Model)> AnimParts(uint wcid) =>
            Regex.Matches(Block(Code(wcid), "anim_part"), $@"\({wcid}, (?<i>\d+), (?<m>\d+)\)")
                .Select(m => (uint.Parse(m.Groups["i"].Value), uint.Parse(m.Groups["m"].Value))).ToList();

        private static uint Did(uint wcid, int type)
        {
            var m = Regex.Match(Block(Code(wcid), "d_i_d"), $@"\({wcid},\s+{type}, 0x(?<v>[0-9A-F]{{8}})\)");

            Assert.IsTrue(m.Success, $"{wcid} carries PropertyDataId {type}");
            return Convert.ToUInt32(m.Groups["v"].Value, 16);
        }

        private static string Text(uint wcid, int type)
        {
            var m = Regex.Match(Block(Code(wcid), "string"), $@"\({wcid},\s+{type}, '(?<v>(?:[^']|'')*)'\)");

            return m.Success ? m.Groups["v"].Value : null;
        }

        [TestMethod]
        public void EveryWeenie_IsOwnedByTheTier()
        {
            foreach (var wcid in Creatures.Append(Shard))
            {
                StringAssert.Contains(WeenieSql(wcid), $"-- @owns: wcid:{wcid}\n", wcid.ToString());
                StringAssert.Contains(WeenieSql(wcid), "-- @owner: drift-tier-bloodstone\n", wcid.ToString());
            }

            Assert.AreEqual("Drift Master Bloodstone", Text(Master, 1));
            Assert.AreEqual("Drift Gurog Guardian", Text(Gurog, 1));
            Assert.AreEqual("Drift Wight", Text(Wight, 1));
            Assert.AreEqual("Drift Bloodstone", Text(Bloodstone, 1));
        }

        [TestMethod]
        public void LevelsAndScales_AreTheSpawnValues()
        {
            foreach (var (wcid, level, scale) in new[] { (Master, 500, 2.2), (Gurog, 450, 1.5), (Wight, 450, 1.3), (Bloodstone, 450, 1.6) })
            {
                Assert.AreEqual(level, IntValue(wcid, 25), $"{wcid} Level");
                Assert.AreEqual(scale, FloatValue(wcid, 39), $"{wcid} DefaultScale");
            }
        }

        [TestMethod]
        public void KillPay_IsTheApprovedTotal()
        {
            // An approved deviation from the Threads elite standard (spec 2026-12-23): the minion pay is chosen so the boss and all 32 minions
            // (8 at the start and 8 in each of 3 waves) pay about what the Drifted Curator fight does. So it is pinned as a literal, not recomputed.
            Assert.AreEqual(109_350_000, IntValue(Master, 146));
            Assert.AreEqual(27_270, IntValue(Master, 332));

            foreach (var wcid in Minions)
            {
                Assert.AreEqual(8_400_000, IntValue(wcid, 146), $"{wcid} XpOverride");
                Assert.AreEqual(2_095, IntValue(wcid, 332), $"{wcid} LuminanceAward");
            }

            Assert.AreEqual(378_150_000, IntValue(Master, 146) + 8 * 4 * IntValue(Gurog, 146));
        }

        [TestMethod]
        public void EveryCreature_IsMobile_WithNoRetailLink()
        {
            foreach (var wcid in Creatures)
            {
                AssertMobileWithNoRetailLink(wcid);
                Assert.AreEqual(string.Empty, Block(Code(wcid), "emote"), $"{wcid}: no emote set at all (no Death, no Activate)");
                Assert.IsNull(Text(wcid, 45), $"{wcid}: no kill-quest string");
                Assert.IsNull(Text(wcid, 33), $"{wcid}: no quest string");
                Assert.IsFalse(Regex.IsMatch(Block(Code(wcid), "d_i_d"), $@"\({wcid},\s+35,"), $"{wcid}: no DeathTreasureType");
            }
        }

        [TestMethod]
        public void Master_DropsNineDriftShards_Guaranteed_AndNothingElse() => AssertDropsOnlyTheTrophy(Master, Shard, 9, 43826, 72635);

        [TestMethod]
        public void Minions_HaveNoLoot_AndKeepTheirRetailArms()
        {
            AssertNoLoot(Bloodstone);
            AssertNoLoot(Wight);
            Assert.AreEqual(0x7E4u, Did(Wight, 32), "the wight keeps its wielded treasure type 2020");

            var rows = Regex.Matches(Block(Code(Gurog), "create_list"), $@"\({Gurog}, (?<dest>\d+), (?<wcid>\d+),");

            Assert.AreEqual(1, rows.Count, "the gurog's create list is the axe it wields");
            Assert.AreEqual("10", rows[0].Groups["dest"].Value);
            Assert.AreEqual("43397", rows[0].Groups["wcid"].Value);
        }

        [TestMethod]
        public void Bloodstones_CarryTheVioletSetups_Parts_AndTextureSwap()
        {
            Assert.AreEqual(0x020008FCu, Did(Master, 1));
            CollectionAssert.AreEqual(new[] { (0u, 0x01004539u), (1u, 0x010001ECu) }, AnimParts(Master));
            CollectionAssert.AreEqual(new[] { (0u, RedCrystal, Violet) }, Textures(Master));

            Assert.AreEqual(0x020008F9u, Did(Bloodstone, 1));
            CollectionAssert.AreEqual(new[] { (0u, 0x01004D09u) }, AnimParts(Bloodstone));
            CollectionAssert.AreEqual(new[] { (0u, RedCrystal, Violet) }, Textures(Bloodstone));

            foreach (var wcid in new[] { Master, Bloodstone })
            {
                Assert.AreEqual(0x09000098u, Did(wcid, 2), $"{wcid}: the retail bloodstone motion table");
                Assert.AreEqual(string.Empty, Block(Code(wcid), "palette"), $"{wcid}: the texture is direct colour");
            }
        }

        [TestMethod]
        public void Gurog_SwapsItsBodyTexture_AndKeepsTheRetailHead()
        {
            Assert.AreEqual(0x02001A2Cu, Did(Gurog, 1));
            CollectionAssert.AreEqual(new uint[] { 0, 1, 2, 3, 5, 6, 7, 9, 10, 11, 12, 13, 14, 15 }.Select(p => (p, RedGurog, Violet)).ToArray(), Textures(Gurog).ToArray());
            Assert.AreEqual(string.Empty, Block(Code(Gurog), "anim_part"));
        }

        [TestMethod]
        public void Wight_CarriesTheAmethystPaletteAndTextures()
        {
            Assert.AreEqual(0x02001A36u, Did(Wight, 1));
            Assert.AreEqual(0x04000742u, Did(Wight, 6), "PaletteBase stays retail");

            var palette = Regex.Matches(Block(Code(Wight), "palette"), $@"\({Wight}, (?<p>\d+), (?<o>\d+), (?<l>\d+)\)")
                .Select(m => (uint.Parse(m.Groups["p"].Value), int.Parse(m.Groups["o"].Value), int.Parse(m.Groups["l"].Value))).ToArray();

            CollectionAssert.AreEqual(new[] { (0x04001EB5u, 0, 128), (0x04001EB5u, 128, 128) }, palette);

            var expected = new (uint, uint)[] { (0, 0x05000C05), (2, 0x05000C06), (3, 0x05000C09), (4, 0x05000C09), (6, 0x05000C06), (7, 0x05000C09), (8, 0x05000C09), (11, 0x05000BFE), (14, 0x05000BFE) };

            CollectionAssert.AreEqual(expected.Select(e => (e.Item1, e.Item2, Violet)).ToArray(), Textures(Wight).ToArray());
        }

        [TestMethod]
        public void Shard_KeepsTheRetailRules_WithItsOwnText_AndSwap()
        {
            Assert.IsTrue(Int(Shard, 33, 1), "Bonded");
            Assert.IsTrue(Int(Shard, 114, 1), "Attuned");
            Assert.IsTrue(Int(Shard, 19, 0), "Value 0");
            Assert.IsTrue(HasBool(Shard, 69, "False"), "not sellable");
            Assert.AreEqual(0x02001A4Fu, Did(Shard, 1), "retail model");
            Assert.AreEqual(0x06006E2Bu, Did(Shard, 8), "retail icon");
            CollectionAssert.AreEqual(new[] { (0u, RedCrystal, Violet) }, Textures(Shard));

            Assert.AreEqual("Drift Master Bloodstone Shard", Text(Shard, 1));
            Assert.AreEqual("Bring this to Sir Donovan for a reward.", Text(Shard, 14));
            Assert.AreEqual("A violet shard of the Drift Master Bloodstone. It hums faintly, and it is warm to the touch.", Text(Shard, 16));
        }

        [TestMethod]
        public void Shard_CarriesItsOwnPickupQuest_AndTheTrophyFlags()
        {
            AssertTrophy(Shard, "DriftBloodstoneShardPickup", "ShatteredMasterBloodstoneShardPickedUp", 43826, "DriftBloodstoneShardPickup.sql");
        }

        [TestMethod]
        [TestCategory("RequiresDatFiles")]
        public void EverySwappedTexture_IsOnTheModelTheWeenieShows()
        {
            RequireDats();

            var checkedSwaps = 0;

            foreach (var wcid in Creatures.Append(Shard))
            {
                var parts = DatManager.PortalDat.ReadFromDat<SetupModel>(Did(wcid, 1)).Parts.ToList();

                foreach (var (part, model) in AnimParts(wcid))
                    parts[(int)part] = model;

                foreach (var (part, old, _) in Textures(wcid))
                {
                    var surfaces = DatManager.PortalDat.ReadFromDat<GfxObj>(parts[(int)part]).Surfaces;
                    var textures = surfaces.Select(s => DatManager.PortalDat.ReadFromDat<Surface>(s).OrigTextureId).ToList();

                    CollectionAssert.Contains(textures, old, $"{wcid} part {part} (model 0x{parts[(int)part]:X8}) does not draw 0x{old:X8}: the swap would change nothing");
                    checkedSwaps++;
                }
            }

            Assert.AreEqual(1 + 14 + 9 + 1 + 1, checkedSwaps);
        }

        [TestMethod]
        [TestCategory("RequiresDatFiles")]
        public void EveryMotionTable_CanRun()
        {
            RequireDats();

            foreach (var wcid in Creatures)
                Assert.IsTrue(MotionTable.GetRunSpeed(Did(wcid, 2)) > 0, $"{wcid}: motion table 0x{Did(wcid, 2):X8} has no run speed, so it cannot chase");
        }

        // ---- the tier file, through what the summoner runtime receives from it ----

        private static DriftTierSummonerSiteDef Site() => Tier("bloodstone").SummonerSites.Single();

        private static DriftSummonPlan Plan() => DriftSummonerLogic.BuildPlan(Tier("bloodstone"), Site());

        private static readonly uint[] AddOrder = { Gurog, Wight, Bloodstone, Gurog, Wight, Gurog, Wight, Bloodstone };

        [TestMethod]
        public void BloodstoneJson_Loads_AnEnabledSummonerOnlyTier()
        {
            var t = Tier("bloodstone");

            Assert.AreEqual("bloodstone", t.Id);
            Assert.AreEqual("The Drift Master Bloodstone", t.DisplayName);
            Assert.IsTrue(t.Enabled);
            Assert.IsTrue(t.IsSummonerOnly);
            Assert.IsNull(t.DefenseDef);
            Assert.AreEqual(1, t.SummonerSites.Count);

            var site = Site();

            Assert.AreEqual("pit", site.SiteId);
            Assert.AreEqual((0x79E90128u, -136.464f, 16.7587f, 90.4f), (site.Position.Cell, site.Position.X, site.Position.Y, site.Position.Z), "the retail Master's spot");
            Assert.IsNull(site.BossDisplayLevel);
            Assert.IsNull(site.Hazard, "no hazard block (the waves lint refuses one)");
            Assert.AreEqual("The stone flares violet, and the Drift Master Bloodstone rises from the pit floor with its guardians around it.", site.Texts.Summoned);
            Assert.AreEqual("The stone is dark. The Drift Master Bloodstone is already here.", site.Texts.Busy);
            Assert.AreEqual("The stone is still cooling. ({time} remaining)", site.Texts.Cooldown);
            Assert.AreEqual("The stone is cold and silent. Only the Master Bloodstone's fall will wake it.", site.Texts.Disabled);
        }

        [TestMethod]
        public void ThePlan_HoldsTheBoss_ThenTheEightAdds_OnTheirPoints()
        {
            var plan = Plan();

            Assert.AreEqual(9, plan.Spawns.Count);

            var boss = plan.Spawns[0];

            Assert.IsTrue(boss.IsBoss);
            Assert.AreEqual(Master, boss.Wcid);
            Assert.AreEqual((500, 500), (boss.Level, boss.DisplayLevel));
            Assert.AreEqual(1_500_000, boss.MaxHealth);

            var adds = plan.Spawns.Skip(1).ToList();

            CollectionAssert.AreEqual(AddOrder, adds.Select(a => a.Wcid).ToArray(), "alternating, so a partial wave stays mixed");
            Assert.IsTrue(adds.All(a => !a.IsBoss && a.Level == 450 && a.Tier == PinnacleTier.Elite && a.MaxHealth == null));
            CollectionAssert.AreEqual(new[]
                {
                    (0x79E9012Cu, -126.5f, 20f, 90.4f), (0x79E9012Du, -127f, 10f, 90.4f), (0x79E90129u, -136.5f, 6.5f, 90.4f), (0x79E90130u, -121f, 27f, 90.4f),
                    (0x79E90131u, -121.5f, 15f, 90.4f), (0x79E90120u, -146f, 29f, 90.4f), (0x79E9012Cu, -129.5f, 29.5f, 90.4f), (0x79E90126u, -136.5f, 33f, 90.4f),
                },
                adds.Select(a => (a.FixedPosition.Cell, a.FixedPosition.X, a.FixedPosition.Y, a.FixedPosition.Z)).ToArray());

            Assert.AreEqual(250, plan.MinPlayerTargetLevel);
            Assert.AreEqual(45, plan.TetherRadius);
            Assert.AreEqual(2700, plan.TimeToRot);
            Assert.AreEqual(300, plan.RearmSeconds);
            Assert.AreEqual(300, plan.IdleDespawnSeconds);
            Assert.AreEqual(60, plan.AddsLingerSeconds);
            CollectionAssert.AreEqual(new[] { 0.75, 0.5, 0.25 }, plan.Reinforcements.AtBossHealth);
            Assert.AreEqual(16, plan.Reinforcements.MaxStanding);
            Assert.AreEqual("The Drift Master Bloodstone cracks, and more of its guardians step out of the Drift.", plan.Reinforcements.Text);
        }

        [TestMethod]
        public void EveryAdd_FacesTheSiteCentre()
        {
            var site = Site();

            foreach (var p in site.AddPositions)
            {
                // AC yaw: qw = cos(a/2), qz = sin(a/2) turns the forward vector (0, 1) to (-sin a, cos a).
                var yaw = 2 * Math.Atan2(p.QZ, p.QW);
                double dx = site.Position.X - p.X, dy = site.Position.Y - p.Y, len = Math.Sqrt(dx * dx + dy * dy);
                var dot = (-Math.Sin(yaw) * dx + Math.Cos(yaw) * dy) / len;

                Assert.IsTrue(dot > 0.999, $"the add at ({p.X}, {p.Y}) faces away from the centre ({dot:0.000})");
            }
        }

        [TestMethod]
        public void AWaveIntoThreeFreePlaces_BringsOneOfEach_AndNoWavePassesSixteenStanding()
        {
            var plan = Plan();
            var adds = plan.Spawns.Where(s => !s.IsBoss).ToList();
            var cap = plan.Reinforcements.MaxStanding;

            CollectionAssert.AreEqual(new[] { Gurog, Wight, Bloodstone }, DriftSummonerLogic.WaveSpawns(adds, cap - 3, cap).Select(s => s.Wcid).ToArray());

            Assert.AreEqual(3, DriftSummonerLogic.WavesCrossed(plan.Reinforcements.AtBossHealth, 0.2), "all three thresholds");

            var standing = adds.Count;

            for (var wave = 0; wave < 3; wave++)
            {
                standing += DriftSummonerLogic.WaveSpawns(adds, standing, cap).Count;
                Assert.AreEqual(16, standing, $"wave {wave}: the room fills to the cap and no further");
            }
        }

        [TestMethod]
        public void TheWindow_OpensOnTheRetailMaster_HoldsTheStockpile_AndNamesTheExitDoor()
        {
            var w = Site().Window;

            Assert.AreEqual(70368u, w.OpenOnDeathOfWcid);
            Assert.AreEqual(300, w.OpenSeconds);
            CollectionAssert.AreEqual(new[] { "bloodstonestockpilealive" }, w.HoldEvents);
            Assert.AreEqual(0, w.HoldSignals.Count);
            Assert.AreEqual(0x779E90A9u, w.ExitDoorGuid);
            Assert.AreEqual((0x79E90121u, -150f, 14f, 90.4f), (w.PedestalPosition.Cell, w.PedestalPosition.X, w.PedestalPosition.Y, w.PedestalPosition.Z));
            Assert.AreEqual((w.PedestalPosition.Cell, w.PedestalPosition.X, w.PedestalPosition.Y), (w.EggPosition.Cell, w.EggPosition.X, w.EggPosition.Y), "the egg stands on its pedestal");
            Assert.AreEqual(0.9, w.EggPosition.Z - w.PedestalPosition.Z, 0.001);
            Assert.IsTrue(Distance(w.EggPosition, Site().Position) <= DriftSummonerLogic.SiteRadiusMetres, "the egg resolves to the site");
        }

        [TestMethod]
        public void StonePedestalAndAddPoints_AreClearOfTheDropShaft_AndInsideTheTether()
        {
            var site = Site();
            var points = site.AddPositions.Append(site.Position).Append(site.Window.EggPosition).Append(site.Window.PedestalPosition).ToList();

            Assert.AreEqual(11, points.Count);

            foreach (var p in points)
            {
                Assert.IsFalse(p.X >= -143 && p.X <= -133 && p.Y >= 20 && p.Y <= 30, $"({p.X}, {p.Y}) is over the drop shaft");
                Assert.AreEqual(0x79E9u, p.Cell >> 16);
                Assert.IsTrue(Distance(p, site.Position) <= site.TetherRadius, $"({p.X}, {p.Y}) is outside the tether");
            }
        }

        [TestMethod]
        public void TheStone_IsAtLeastFifteenMetres_FromEveryAddPoint()
        {
            // Stricter than the shared 10 m rule (DriftBossRoomContentTestKit.AssertEggOnPedestalWithinRule): a player using the stone must not stand among
            // the spawns. That kit method is not called here because it also wants the pedestal 5-12 m from the site, and this pit's is 13.8 m.
            var site = Site();
            var egg = site.Window.EggPosition;

            Assert.AreEqual(8, site.AddPositions.Count);

            foreach (var a in site.AddPositions)
            {
                var flat = Math.Sqrt(Math.Pow(egg.X - a.X, 2) + Math.Pow(egg.Y - a.Y, 2));

                Assert.IsTrue(flat >= 15, $"the stone is {flat:0.0} m from the add point ({a.X}, {a.Y})");
            }
        }

        private static double Distance(ACE.Server.ThreadDungeons.Defs.DungeonSpawnPointDef a, ACE.Server.ThreadDungeons.Defs.DungeonSpawnPointDef b) =>
            Math.Sqrt(Math.Pow(a.X - b.X, 2) + Math.Pow(a.Y - b.Y, 2) + Math.Pow(a.Z - b.Z, 2));

        [TestMethod]
        public void NoPlacementUnit_PlacesTheEggOrPedestal() => AssertNoPlacementUnitPlacesTheEggOrPedestal("bloodstone");

        [TestMethod]
        public void TheWholeFight_PaysTheApprovedTotal()
        {
            // The boss once, and the site's add list once at the start and once per wave threshold (32 minions in all).
            var plan = Plan();
            var adds = plan.Spawns.Where(s => !s.IsBoss).ToList();
            var calls = 1 + plan.Reinforcements.AtBossHealth.Count;

            Assert.AreEqual(32, calls * adds.Count);
            Assert.AreEqual(378_150_000, IntValue(plan.Spawns[0].Wcid, 146) + calls * adds.Sum(a => IntValue(a.Wcid, 146)));
        }

        [TestMethod]
        public void TheOtherShippedTiers_CarryNeitherWavesNorAnExitDoor()
        {
            var ids = Directory.GetFiles(RepoFile("Content/drift-tiers"), "*.json").Select(Path.GetFileNameWithoutExtension).Where(id => id != "bloodstone").ToList();

            Assert.IsTrue(ids.Count >= 5, "positive control: the other tier files are found");

            foreach (var site in ids.SelectMany(id => Tier(id).SummonerSites))
            {
                Assert.IsNull(site.Reinforcements, site.SiteId);
                Assert.AreEqual(0u, site.Window?.ExitDoorGuid ?? 0u, site.SiteId);
            }
        }

        [TestMethod]
        public void Files_AreAscii()
        {
            AssertFilesAreAscii(Creatures.Append(Shard).Select(WeenieRelative).Concat(new[] { "Content/drift-tiers/bloodstone.json", "Content/sql/quests/DriftBloodstoneShardPickup.sql" }));
        }

        private static void RequireDats()
        {
            if (DatManager.PortalDat != null)
                return;

            var datDir = new[] { System.Environment.GetEnvironmentVariable("ACE_DAT_PATH"), @"C:\ACE\Dats\", @"C:\Turbine\Asheron's Call\" }
                .FirstOrDefault(d => !string.IsNullOrWhiteSpace(d) && File.Exists(Path.Combine(d, "client_portal.dat")));

            if (datDir == null)
                Assert.Inconclusive("client_portal.dat not found; set ACE_DAT_PATH");

            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
            DatManager.Initialize(datDir, true, false);
        }
    }
}
