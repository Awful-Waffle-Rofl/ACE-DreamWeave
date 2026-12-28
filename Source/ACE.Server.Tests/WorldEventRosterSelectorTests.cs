using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Server.WorldEvents;
using ACE.Server.WorldEvents.Defs;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Unit coverage for the WP-03 half of <see cref="WorldEventRosterSelector"/> - the trash/elite bands,
    /// PickWave and PickChampion (PLAN 1.5, TECH-DESIGN 5.6). Everything is pure and rng-injected, so no
    /// world, no catalog scan and no live Player is involved (D6).
    /// </summary>
    [TestClass]
    public class WorldEventRosterSelectorTests
    {
        private Func<WorldEventRosterSelector.UpliftDials> originalUpliftSource;

        // These tests pin the PRE-uplift pick rules (a thin pool falls back to the nearest member, nothing is
        // tagged for uplift). world_events_band_uplift defaults ON, so they run with it pinned OFF; the uplift
        // behaviour has its own coverage in WorldEventBandUpliftTests.
        [TestInitialize]
        public void PinUpliftOff()
        {
            originalUpliftSource = WorldEventRosterSelector.UpliftDialSource;
            WorldEventRosterSelector.UpliftDialSource = () => WorldEventRosterSelector.UpliftDials.Off;
        }

        [TestCleanup]
        public void RestoreUplift()
        {
            WorldEventRosterSelector.UpliftDialSource = originalUpliftSource;
        }
        private static FamilyMember Member(uint wcid, int level, int role)
        {
            return new FamilyMember { Wcid = wcid, Name = $"member{wcid}", Level = level, Role = role };
        }

        private static FamilyDef Family(params FamilyMember[] members)
        {
            return new FamilyDef
            {
                Id = "emberwrought",
                DisplayName = "the Emberwrought",
                Members = members.ToList()
            };
        }

        private static SourceThemeDef Theme(int maxAlive = 24, int waveBase = 4, double perParticipant = 1.5,
            int cap = 18)
        {
            return new SourceThemeDef
            {
                Id = "ambush",
                MaxAlive = maxAlive,
                WaveCount = new ScaledCount { Base = waveBase, PerParticipant = perParticipant, Cap = cap }
            };
        }

        /// <summary>Median 100, p90 150: trash band [100, 150], elite band [187, 263].</summary>
        private static AudienceEstimate Estimate(int count = 4, int median = 100, int p90 = 150)
        {
            return new AudienceEstimate(count, median, p90);
        }

        // ---- (a) band edges ----------------------------------------------------------------------------

        [TestMethod]
        public void TrashBand_RoundsOutwardsAtBothEdges()
        {
            var band = WorldEventRosterSelector.TrashBand(100);

            Assert.AreEqual(100, band.Low);
            Assert.AreEqual(150, band.High);

            Assert.IsTrue(band.Contains(100), "the low edge is inclusive");
            Assert.IsTrue(band.Contains(150), "the high edge is inclusive");
            Assert.IsFalse(band.Contains(99));
            Assert.IsFalse(band.Contains(151));
        }

        [TestMethod]
        public void TrashBand_FractionalEdges_FloorLowAndCeilingHigh()
        {
            // 37 * 1.0 = 37 (exact - the low multiplier is a whole number); 37 * 1.5 = 55.5 -> 56.
            // Rounding outwards keeps the integer band a superset of the real-valued interval rather than
            // clipping members that sit just inside it.
            var band = WorldEventRosterSelector.TrashBand(37);

            Assert.AreEqual(37, band.Low);
            Assert.AreEqual(56, band.High);
        }

        [TestMethod]
        public void EliteBand_RunsFromP90LowMultToP90HighMult()
        {
            // 150 * 1.25 = 187.5 -> floor 187; 150 * 1.75 = 262.5 -> ceil 263.
            var band = WorldEventRosterSelector.EliteBand(150);

            Assert.AreEqual(187, band.Low);
            Assert.AreEqual(263, band.High);

            Assert.IsTrue(band.Contains(187));
            Assert.IsTrue(band.Contains(263));
            Assert.IsFalse(band.Contains(186));
            Assert.IsFalse(band.Contains(264));
        }

        [TestMethod]
        public void Bands_AtZero_AreDegenerateButValid()
        {
            Assert.AreEqual(0, WorldEventRosterSelector.TrashBand(0).Low);
            Assert.AreEqual(0, WorldEventRosterSelector.TrashBand(0).High);
            Assert.AreEqual(0, WorldEventRosterSelector.EliteBand(-50).High, "a negative estimate clamps to 0");
        }

        // ---- (a2) WP-24: the level cap (600 since 2026-12-20; the band high edge keeps 400 at or below 400) ---

        [TestMethod]
        public void EstimateFromLevels_ClampsMedianAndP90AtMaxConsideredLevel()
        {
            // n=10, all above 600: median (index 4) and p90 (index ceil(9)-1=8) both clamp to 600.
            var levels = new List<int> { 610, 620, 630, 640, 650, 660, 670, 680, 690, 700 };

            var estimate = WorldEventRosterSelector.EstimateFromLevels(levels);

            Assert.AreEqual(WorldEventRosterSelector.MaxConsideredLevel, estimate.MedianLevel);
            Assert.AreEqual(WorldEventRosterSelector.MaxConsideredLevel, estimate.P90Level);
        }

        [TestMethod]
        public void TrashBand_AtTheCap_HighEdgeClampsToMaxConsideredLevel()
        {
            var band = WorldEventRosterSelector.TrashBand(WorldEventRosterSelector.MaxConsideredLevel);

            Assert.AreEqual(WorldEventRosterSelector.MaxConsideredLevel, band.High, "a cap-level audience must never draw a trash member above the cap");
        }

        [TestMethod]
        public void TrashBand_AtTheLegacyCeiling_HighEdgeClampsToLegacyBandCeiling()
        {
            var band = WorldEventRosterSelector.TrashBand(WorldEventRosterSelector.LegacyBandCeiling);

            Assert.AreEqual(WorldEventRosterSelector.LegacyBandCeiling, band.High, "a level-400 audience still draws nothing above 400");
        }

        [TestMethod]
        public void EliteBand_AtTheCap_FallsBackToTheTrashBand()
        {
            // p90=400: low=floor(400*1.25)=500, high=min(400, ceil(400*1.75))=400; high<low so high is
            // pulled up to 500, leaving width 0 < 10 -> falls back to TrashBand(400) = [400, 400].
            var cap = WorldEventRosterSelector.LegacyBandCeiling;
            var elite = WorldEventRosterSelector.EliteBand(cap);
            var trash = WorldEventRosterSelector.TrashBand(cap);

            Assert.AreEqual(trash.Low, elite.Low);
            Assert.AreEqual(trash.High, elite.High);
        }

        [TestMethod]
        public void EliteBand_AtThreeHundred_ClampsTheHighEdgeWithoutFallingBack()
        {
            // low=floor(300*1.25)=375, high=min(400, ceil(300*1.75)=525)=400, width 25 >= 10 -> no fallback.
            var band = WorldEventRosterSelector.EliteBand(300);

            Assert.AreEqual(375, band.Low);
            Assert.AreEqual(WorldEventRosterSelector.LegacyBandCeiling, band.High);
        }

        // ---- (b) PickWave band membership ---------------------------------------------------------------

        [TestMethod]
        public void PickWave_DrawsEveryRoleZeroMember_WhateverTheirLevel_AndNeverAnotherRole()
        {
            // Owner ruling 2026-12-20: which monster is drawn does not read the crowd, so Estimate()'s trash band [100, 150]
            // filters nothing: every role-0 member is drawable, and only role-0 members.
            var family = Family(
                Member(1, 99, 0),
                Member(2, 100, 0),
                Member(3, 120, 0),
                Member(4, 150, 0),
                Member(5, 151, 0),
                Member(6, 120, 1),   // right level, wrong role
                Member(7, 120, 2));

            var rng = new Random(3);
            var seen = new HashSet<uint>();

            for (var wave = 0; wave < 40; wave++)
                foreach (var wcid in WorldEventRosterSelector.PickWave(family, Estimate(), Theme(), 0, 0, rng).Trash)
                    seen.Add(wcid);

            CollectionAssert.AreEquivalent(new uint[] { 1, 2, 3, 4, 5 }, seen.ToList());
        }

        [TestMethod]
        public void PickWave_NothingInTheBand_StillDrawsEveryRoleZeroMember()
        {
            // Band is [100, 150] and nothing is inside it. There is no nearest-band fall-through any more: both members are drawn.
            var family = Family(
                Member(1, 40, 0),
                Member(2, 300, 0));

            var rng = new Random(3);
            var seen = new HashSet<uint>();

            for (var wave = 0; wave < 20; wave++)
                foreach (var wcid in WorldEventRosterSelector.PickWave(family, Estimate(), Theme(), 0, 0, rng).Trash)
                    seen.Add(wcid);

            CollectionAssert.AreEquivalent(new uint[] { 1, 2 }, seen.ToList(), "neither the level-40 nor the level-300 member is filtered by the band");
        }

        [TestMethod]
        public void PickWave_FamilyWithNoRoleZeroMember_StillProducesAWave()
        {
            // Content mistake, not a reason to place nothing: a wave with room must never come back empty.
            var family = Family(Member(9, 100, 1), Member(10, 160, 2));

            var picked = WorldEventRosterSelector.PickWave(family, Estimate(), Theme(), 0, 0, new Random(3)).Trash;

            Assert.IsTrue(picked.Count > 0);
            Assert.IsTrue(picked.All(w => w == 9 || w == 10));
        }

        [TestMethod]
        public void PickWave_EmptyFamily_ReturnsEmpty()
        {
            Assert.AreEqual(0, WorldEventRosterSelector.PickWave(Family(), Estimate(), Theme(), 0, 0, new Random(1)).Trash.Count);
            Assert.AreEqual(0, WorldEventRosterSelector.PickWave(null, Estimate(), Theme(), 0, 0, new Random(1)).Trash.Count);
            Assert.AreEqual(0, WorldEventRosterSelector.PickWave(Family(Member(1, 100, 0)), Estimate(), null, 0, 0, new Random(1)).Trash.Count);
        }

        // ---- (c) PickWave size against MaxAlive ---------------------------------------------------------

        [TestMethod]
        public void PickWave_NeverExceedsTheRoomLeftUnderMaxAlive()
        {
            var family = Family(Member(1, 100, 0));

            // waveCount would resolve to base 4 + ceil(1.5 * 4) = 10, but only 3 slots are free.
            var picked = WorldEventRosterSelector.PickWave(family, Estimate(), Theme(maxAlive: 24), 0, 21, new Random(1)).Trash;

            Assert.AreEqual(3, picked.Count);
        }

        [TestMethod]
        public void PickWave_IsEmptyWhenTheFieldIsFull()
        {
            var family = Family(Member(1, 100, 0));

            Assert.AreEqual(0, WorldEventRosterSelector.PickWave(family, Estimate(), Theme(maxAlive: 24), 0, 24, new Random(1)).Trash.Count);
            Assert.AreEqual(0, WorldEventRosterSelector.PickWave(family, Estimate(), Theme(maxAlive: 24), 0, 99, new Random(1)).Trash.Count,
                "over-full counts as full, never as negative room");
        }

        [TestMethod]
        public void PickWave_IsNeverEmptyWhileThereIsAnyRoom()
        {
            var family = Family(Member(1, 100, 0));

            var picked = WorldEventRosterSelector.PickWave(family, Estimate(count: 0), Theme(maxAlive: 24, waveBase: 1, perParticipant: 0, cap: 1), 0, 23, new Random(1)).Trash;

            Assert.AreEqual(1, picked.Count);
        }

        [TestMethod]
        public void PickWave_ResolvesTheThemeWaveCountAgainstTheAudienceCount()
        {
            var family = Family(Member(1, 100, 0));
            var theme = Theme();   // base 4, perParticipant 1.5, cap 18

            Assert.AreEqual(4, WorldEventRosterSelector.PickWave(family, Estimate(count: 0), theme, 0, 0, new Random(1)).Trash.Count);
            Assert.AreEqual(10, WorldEventRosterSelector.PickWave(family, Estimate(count: 4), theme, 0, 0, new Random(1)).Trash.Count);
            Assert.AreEqual(18, WorldEventRosterSelector.PickWave(family, Estimate(count: 40), Theme(maxAlive: 100), 0, 0, new Random(1)).Trash.Count,
                "the ScaledCount cap holds");
        }

        // ---- (d) the every-third-wave elite slot --------------------------------------------------------

        [TestMethod]
        public void PickWave_OnWaveIndexTwo_ReplacesExactlyOneSlotWithAnElite()
        {
            // The elite slot bands on a SAMPLED participant level (#632), and Estimate() carries no level
            // list, so the sample is the median 100 and the band is EliteBand(100) = [125, 175]. The draw
            // inside it is strict (#629), so the elite must really sit in that band to be picked.
            var family = Family(
                Member(1, 100, 0),
                Member(2, 150, 1));   // inside the elite band [125, 175]

            var picked = WorldEventRosterSelector.PickWave(family, Estimate(), Theme(), 2, 0, new Random(5)).Trash;

            Assert.AreEqual(1, picked.Count(w => w == 2), "exactly one slot becomes the elite");
            Assert.IsTrue(picked.Count > 1, "the rest of the wave is still trash");
            Assert.IsTrue(picked.Where(w => w != 2).All(w => w == 1));
        }

        [TestMethod]
        public void PickWave_OnEveryOtherWaveIndex_NeverPlacesAnElite()
        {
            var family = Family(Member(1, 100, 0), Member(2, 120, 1));

            foreach (var waveIndex in new[] { 0, 1, 3, 4, 6, 7 })
            {
                var picked = WorldEventRosterSelector.PickWave(family, Estimate(), Theme(), waveIndex, 0, new Random(5)).Trash;

                Assert.AreEqual(0, picked.Count(w => w == 2), $"wave {waveIndex} must be all trash");
            }
        }

        [TestMethod]
        public void PickWave_OnWaveIndexFive_AlsoPlacesAnElite()
        {
            var family = Family(Member(1, 100, 0), Member(2, 150, 1));   // inside EliteBand(100) = [125, 175]

            var picked = WorldEventRosterSelector.PickWave(family, Estimate(), Theme(), 5, 0, new Random(5)).Trash;

            Assert.AreEqual(1, picked.Count(w => w == 2));
        }

        [TestMethod]
        public void PickWave_WithNoRoleOneMember_SkipsTheEliteSlotEntirely()
        {
            var family = Family(Member(1, 100, 0), Member(2, 160, 2));

            var picked = WorldEventRosterSelector.PickWave(family, Estimate(), Theme(), 2, 0, new Random(5)).Trash;

            Assert.IsTrue(picked.All(w => w == 1), "a family with no elite gets no elite, not a champion");
        }

        // ---- (d2) WP-24: no nearest-band fallback for elites/champions; role-0 promotion instead ----------

        [TestMethod]
        public void PickWave_ARoleOneMember_FillsTheEliteSlot_WhateverItsLevel()
        {
            // The role-1 member is level 300 for an audience around level 60: the old code refused it (the Captain Keeson fix) and
            // promoted a role-0 member instead. Owner ruling 2026-12-20: the whole roster is eligible; the slot level scales it.
            var family = Family(
                Member(1, 300, 1),
                Member(2, 40, 0),
                Member(3, 50, 0));

            var estimate = new AudienceEstimate(4, 60, 65);

            var pick = WorldEventRosterSelector.PickWave(family, estimate, Theme(), 2, 0, new Random(5));

            Assert.IsTrue(pick.EliteIndex >= 0);
            Assert.IsFalse(pick.EliteSynthetic, "a real role-1 member is not a promotion");
            Assert.AreEqual(1u, pick.Trash[pick.EliteIndex]);
            Assert.AreEqual(60, pick.TrashSlotLevelAt(pick.EliteIndex), "the elite is scaled to the sampled participant level");
        }

        [TestMethod]
        public void PickWave_NoRoleOneMember_PromotesARoleZeroMember_MarkedSynthetic()
        {
            var family = Family(
                Member(2, 40, 0),
                Member(3, 300, 0));

            var rng = new Random(5);
            var promoted = new HashSet<uint>();

            for (var i = 0; i < 40; i++)
            {
                var pick = WorldEventRosterSelector.PickWave(family, new AudienceEstimate(4, 60, 65), Theme(), 2, 0, rng);

                Assert.IsTrue(pick.EliteIndex >= 0, "a role-0 promotion must still fill the elite slot");
                Assert.IsTrue(pick.EliteSynthetic, "the promoted elite must be marked synthetic");
                promoted.Add(pick.Trash[pick.EliteIndex]);
            }

            CollectionAssert.AreEquivalent(new uint[] { 2, 3 }, promoted.ToList(), "any role-0 member of the roster can be promoted");
        }

        [TestMethod]
        public void PickWave_RealInBandElite_IsPickedAndNotSynthetic()
        {
            var family = Family(
                Member(1, 100, 0),
                // #632 composed with #629: the elite slot bands on a SAMPLED participant level, and
                // Estimate() has no level list, so the sample is the median 100 -> EliteBand(100) = [125, 175].
                Member(2, 150, 1));

            var pick = WorldEventRosterSelector.PickWave(family, Estimate(), Theme(), 2, 0, new Random(5));

            Assert.IsTrue(pick.EliteIndex >= 0);
            Assert.IsFalse(pick.EliteSynthetic, "a real in-band elite must never be marked synthetic");
            Assert.AreEqual(2u, pick.Trash[pick.EliteIndex]);
        }

        [TestMethod]
        public void PickWave_ARoleTwoMember_FillsTheOverflowChampionSlots_WhateverItsLevel_ElseARoleZeroPromotion()
        {
            var estimate = new AudienceEstimate(4, 60, 65);

            // Force at least one overflow champion: a big quantityBonus and an overflowPerChampion of 1.
            var theme = new SourceThemeDef
            {
                Id = "ambush",
                MaxAlive = 24,
                WaveCount = new ScaledCount { Base = 1, PerParticipant = 0, Cap = 1 },
                OverflowPerChampion = 1,
                OverflowChampionMaxAlive = 3
            };

            var withRoleTwo = Family(Member(1, 300, 2), Member(2, 40, 0), Member(3, 50, 0));
            var pick = WorldEventRosterSelector.PickWave(withRoleTwo, estimate, theme, 0, 0, quantityBonus: 5, championsAlive: 0, rng: new Random(5));

            Assert.IsTrue(pick.Champions.Count > 0, "the overflow arithmetic must produce at least one champion slot");
            Assert.IsTrue(pick.Champions.All(w => w == 1), "the level-300 role-2 member is the champion: the crowd does not filter it");
            Assert.IsTrue(pick.ChampionsSynthetic.All(s => !s));

            var withoutRoleTwo = Family(Member(2, 40, 0), Member(3, 50, 0));
            var promoted = WorldEventRosterSelector.PickWave(withoutRoleTwo, estimate, theme, 0, 0, quantityBonus: 5, championsAlive: 0, rng: new Random(5));

            Assert.IsTrue(promoted.Champions.Count > 0);
            Assert.IsTrue(promoted.ChampionsSynthetic.All(s => s), "no role-1/role-2 member: every champion is a role-0 promotion");
            Assert.IsTrue(promoted.Champions.All(w => w == 2 || w == 3));
        }

        /// <summary>
        /// Owner ruling 2026-12-20: the elite slot draws from every role-1 member of the roster, whatever the sampled participant
        /// level is. A nine-level-50-and-one-level-275 audience therefore sees BOTH role-1 members (the level-70 and the level-300
        /// one) in the elite slot, never a promotion; the sampled level only decides how the elite is scaled.
        /// </summary>
        [TestMethod]
        public void PickWave_MixedLevelAudience_DrawsEveryRoleOneElite_WhateverTheSampledLevel()
        {
            var family = Family(
                Member(1, 50, 0),
                Member(2, 70, 1),
                Member(3, 300, 1));

            var levels = new List<int> { 50, 50, 50, 50, 50, 50, 50, 50, 50, 275 };

            var estimate = WorldEventRosterSelector.EstimateFromLevels(levels);

            Assert.AreEqual(10, estimate.Levels.Count, "the estimate must carry the raw level list to sample from");

            var rng = new Random(20260816);
            var elites = new Dictionary<uint, int>();
            var slotLevels = new HashSet<int>();

            for (var i = 0; i < 200; i++)
            {
                var pick = WorldEventRosterSelector.PickWave(family, estimate, Theme(), waveIndex: 2,
                    currentAlive: 0, quantityBonus: 0, championsAlive: 0, rng: rng);

                Assert.IsTrue(pick.EliteIndex >= 0, "wave index 2 always fills the elite slot");
                Assert.IsFalse(pick.EliteSynthetic, "a real role-1 elite exists, so there is no promotion");

                var eliteWcid = pick.Trash[pick.EliteIndex];
                elites[eliteWcid] = elites.GetValueOrDefault(eliteWcid) + 1;
                slotLevels.Add(pick.TrashSlotLevelAt(pick.EliteIndex));
            }

            CollectionAssert.AreEquivalent(new uint[] { 2, 3 }, elites.Keys.ToList(), "both role-1 members are drawn");
            Assert.IsTrue(elites[2] > 50 && elites[3] > 50, "and about evenly: the level sample does not weight the draw");
            CollectionAssert.AreEquivalent(new[] { 50, 275 }, slotLevels.ToList(), "the sampled level still varies: it is what scales the elite");
        }

        // ---- (e) determinism -----------------------------------------------------------------------------

        [TestMethod]
        public void PickWave_IsDeterministicUnderTheInjectedRandom()
        {
            var family = Family(Member(1, 90, 0), Member(2, 100, 0), Member(3, 110, 0), Member(4, 160, 1));

            var a = WorldEventRosterSelector.PickWave(family, Estimate(), Theme(), 2, 0, new Random(777)).Trash;
            var b = WorldEventRosterSelector.PickWave(family, Estimate(), Theme(), 2, 0, new Random(777)).Trash;

            CollectionAssert.AreEqual(a.ToList(), b.ToList());
        }

        // ---- (f) PickChampion preference order ------------------------------------------------------------
        //
        // WP-24 follow-up (owner ruling 2026-08-16): PickChampion no longer falls back to an out-of-band
        // role-2/role-1/any-role member - that fallback is what let a level-50 audience's lugian family
        // still produce a level-300 Captain Keeson at the once-per-run champion mark. It is now exactly
        // ChampionPool then PromotionPool, the same shape the wave-path elite/champion slots use.

        [TestMethod]
        public void PickChampion_PrefersTheHighestRoleTwoMemberOfTheRoster()
        {
            var family = Family(
                Member(1, 100, 0),
                Member(2, 200, 2),
                Member(3, 250, 2),
                Member(4, 300, 2));  // above the elite band [187, 263], and still the champion: the crowd does not filter

            var pick = WorldEventRosterSelector.PickChampion(family, Estimate());

            Assert.AreEqual(4u, pick.Wcid);
            Assert.IsFalse(pick.Synthetic, "a real role-2 champion must never be marked synthetic");
        }

        [TestMethod]
        public void PickChampion_RoleTwoMembersBelowTheEliteBand_AreStillTheChampion()
        {
            // Both role-2 members sit below the elite band [187, 263]; they are the champion anyway (highest level wins).
            var family = Family(
                Member(1, 100, 0),
                Member(2, 60, 2),
                Member(3, 90, 2));

            var pick = WorldEventRosterSelector.PickChampion(family, Estimate());

            Assert.AreEqual(3u, pick.Wcid);
            Assert.IsFalse(pick.Synthetic);
        }

        [TestMethod]
        public void PickChampion_WithNoRoleTwo_TheHighestRoleOneMember_ElseARoleZeroPromotion()
        {
            var roleOne = Family(
                Member(1, 100, 0),
                Member(2, 130, 1));

            var pick = WorldEventRosterSelector.PickChampion(roleOne, Estimate());

            Assert.AreEqual(2u, pick.Wcid, "a role-1 member below the elite band is still the champion");
            Assert.IsFalse(pick.Synthetic);

            var roleZeroOnly = Family(Member(1, 100, 0), Member(5, 140, 0));
            var promoted = WorldEventRosterSelector.PickChampion(roleZeroOnly, Estimate());

            Assert.AreEqual(5u, promoted.Wcid, "no role-1 or role-2 member: the highest role-0 member, promoted");
            Assert.IsTrue(promoted.Synthetic);
        }

        [TestMethod]
        public void PickChampion_LugianShapedFamilyAtLowLevel_ReturnsTheCaptain_ScaledToTheSlot()
        {
            // The shape of the 2026-08 Captain Keeson report: a role-1 captain at level 300 and a level-50 audience. The old rule
            // refused the captain and promoted a role-0 member. Owner ruling 2026-12-20: the crowd does not drive monster selection,
            // so the captain is the champion; what keeps him fair is the scaling, which keys off the slot level the pick carries.
            var family = Family(
                Member(300, 300, 1),   // "Captain Keeson"
                Member(41, 41, 0),
                Member(50, 50, 0));

            var estimate = new AudienceEstimate(12, 50, 50);

            var pick = WorldEventRosterSelector.PickChampion(family, estimate);

            Assert.AreEqual(300u, pick.Wcid);
            Assert.IsFalse(pick.Synthetic);
            Assert.AreEqual(50, pick.SlotLevel, "the champion is scaled against the audience's slot level");
            Assert.AreEqual(0, pick.UpliftLevel, "a member above the slot is not uplifted");
        }

        [TestMethod]
        public void PickChampion_NoRoleZeroMember_StillReturnsTheRoleOneMember_AndNamedBossesAreNeverChampions()
        {
            var roleOneOnly = Family(Member(2, 300, 1));

            Assert.AreEqual(2u, WorldEventRosterSelector.PickChampion(roleOneOnly, Estimate()).Wcid);

            var namedBossOnly = Family(Member(9, 300, WorldEventRosterSelector.NamedBossRole));
            var pick = WorldEventRosterSelector.PickChampion(namedBossOnly, Estimate());

            Assert.IsTrue(pick.IsNone, "a named boss arrives only when the boss axis asks for it by id");
            Assert.AreEqual(0u, pick.Wcid);
        }

        [TestMethod]
        public void PickChampion_IsNeverZeroWhileTheFamilyHasARoleZeroMember()
        {
            Assert.AreNotEqual(0u, WorldEventRosterSelector.PickChampion(Family(Member(1, 1, 0)), Estimate()).Wcid);
            Assert.IsTrue(WorldEventRosterSelector.PickChampion(Family(), Estimate()).IsNone);
            Assert.IsTrue(WorldEventRosterSelector.PickChampion(null, Estimate()).IsNone);
        }

        [TestMethod]
        public void PickChampion_BreaksLevelTiesOnTheLowerWcid()
        {
            // Estimate() p90 150 -> EliteBand(150) = [187, 263]; both members must sit inside it to reach
            // ChampionPool rather than falling through to an empty pool (there is no role-0 member here).
            var family = Family(Member(9, 200, 2), Member(4, 200, 2));

            Assert.AreEqual(4u, WorldEventRosterSelector.PickChampion(family, Estimate()).Wcid);
        }

        // ---- (g) proportional band selection (user directive 2026-08-16) --------------------------------

        [TestMethod]
        public void SampleParticipantLevel_EmptyLevels_ReturnsMedian()
        {
            var est = Estimate(count: 4, median: 100, p90: 150);   // 3-arg constructor, empty Levels

            Assert.AreEqual(100, WorldEventRosterSelector.SampleParticipantLevel(est, new Random(1)));
            Assert.AreEqual(100, WorldEventRosterSelector.SampleParticipantLevel(est, new Random(999)));
        }

        [TestMethod]
        public void PickWave_MixedAudience_SlotLevelsAreProportionalToParticipants_ButTheMemberDrawIsNot()
        {
            // Nine level-50s and one level-275. Owner ruling 2026-12-20: the member drawn does not follow the level (the two role-0
            // members split about evenly), while the SLOT level, which is what scales the monster, stays proportional to who is present.
            var levels = new List<int>();
            for (var i = 0; i < 9; i++)
                levels.Add(50);
            levels.Add(275);

            var est = WorldEventRosterSelector.EstimateFromLevels(levels);

            var family = Family(Member(1, 50, 0), Member(2, 275, 0));
            var theme = Theme(maxAlive: 1000, waveBase: 10, perParticipant: 0, cap: 10);

            var rng = new Random(12345);
            var countA = 0;
            var countB = 0;
            var slotsAt275 = 0;
            var slots = 0;

            for (var wave = 0; wave < 200; wave++)
            {
                // waveIndex always 0 so the elite slot (index % 3 == 2) never fires.
                var pick = WorldEventRosterSelector.PickWave(family, est, theme, 0, 0, rng);

                for (var i = 0; i < pick.Trash.Count; i++)
                {
                    if (pick.Trash[i] == 1)
                        countA++;
                    else if (pick.Trash[i] == 2)
                        countB++;

                    slots++;

                    if (pick.TrashSlotLevelAt(i) == 275)
                        slotsAt275++;
                }
            }

            var shareB = (double)countB / (countA + countB);
            var shareSlot275 = (double)slotsAt275 / slots;

            Assert.IsTrue(shareB >= 0.45 && shareB <= 0.55, $"the level-275 member's draw share is about half, measured {shareB:P1}");
            Assert.IsTrue(shareSlot275 >= 0.06 && shareSlot275 <= 0.14, $"slots scaled to level 275 are near 10% (participant proportion), measured {shareSlot275:P1}");
        }

        [TestMethod]
        public void PickWave_UniformAudience_DrawsTheWholeRoster_AndReportsTheMedianBand()
        {
            var levels = new List<int>();
            for (var i = 0; i < 10; i++)
                levels.Add(100);

            var est = WorldEventRosterSelector.EstimateFromLevels(levels);

            var family = Family(Member(1, 100, 0), Member(2, 275, 0));
            var theme = Theme(maxAlive: 1000, waveBase: 40, perParticipant: 0, cap: 40);

            var pick = WorldEventRosterSelector.PickWave(family, est, theme, 0, 0, new Random(1));

            CollectionAssert.AreEquivalent(new uint[] { 1, 2 }, pick.Trash.Distinct().ToList(), "a uniform level-100 audience still draws the level-275 member");

            var expectedBand = WorldEventRosterSelector.TrashBand(100);
            Assert.AreEqual(expectedBand.Low, pick.Band.Low);
            Assert.AreEqual(expectedBand.High, pick.Band.High);
        }

        [TestMethod]
        public void PickWave_ThreeArgEstimate_FallsBackToTheMedianSlotLevel()
        {
            var est = Estimate(count: 4, median: 100, p90: 150);   // 3-arg constructor, empty Levels

            var family = Family(Member(1, 100, 0), Member(2, 275, 0));
            var theme = Theme(maxAlive: 1000, waveBase: 40, perParticipant: 0, cap: 40);

            var pick = WorldEventRosterSelector.PickWave(family, est, theme, 0, 0, new Random(1));

            Assert.IsTrue(pick.Trash.Count > 0);
            Assert.IsTrue(Enumerable.Range(0, pick.Trash.Count).All(i => pick.TrashSlotLevelAt(i) == 100), "an empty Levels list falls back to the median slot level every draw");
            CollectionAssert.AreEquivalent(new uint[] { 1, 2 }, pick.Trash.Distinct().ToList(), "and the draw is the whole roster");
        }

        [TestMethod]
        public void PickWave_Band_SpansEveryTrashBandUsed()
        {
            var levels = new List<int>();
            for (var i = 0; i < 9; i++)
                levels.Add(50);
            levels.Add(275);

            var est = WorldEventRosterSelector.EstimateFromLevels(levels);

            var family = Family(Member(1, 50, 0), Member(2, 275, 0));
            // A single large wave (many slots) so both the 50-band and the 275-band are drawn within it -
            // the Band assertion needs to read off ONE pick, since Band spans only the slots that pick drew.
            var theme = Theme(maxAlive: 1000, waveBase: 300, perParticipant: 0, cap: 300);

            var pick = WorldEventRosterSelector.PickWave(family, est, theme, 0, 0, new Random(42));

            Assert.IsTrue(pick.Trash.Any(w => w == 1), "expected the level-50 band wcid to appear in a 300-slot wave");
            Assert.IsTrue(pick.Trash.Any(w => w == 2), "expected the level-275 band wcid to appear in a 300-slot wave");

            var band50 = WorldEventRosterSelector.TrashBand(50);
            var band275 = WorldEventRosterSelector.TrashBand(275);

            Assert.AreEqual(band50.Low, pick.Band.Low);
            Assert.AreEqual(band275.High, pick.Band.High);
        }

        [TestMethod]
        public void PickChampion_IsUnaffectedByTheLevelList()
        {
            var family = Family(Member(1, 100, 0), Member(2, 160, 2), Member(3, 200, 2));

            var threeArg = new AudienceEstimate(4, 100, 150);
            var fourArg = new AudienceEstimate(4, 100, 150, new List<int> { 50, 50, 50, 275 });

            Assert.AreEqual(
                WorldEventRosterSelector.PickChampion(family, threeArg),
                WorldEventRosterSelector.PickChampion(family, fourArg));
        }

        // ---- (h) band dial server properties (world_events_trash_band_low/high, world_events_elite_band_low/high) ----

        [TestMethod]
        public void TrashBand_PureOverload_HonoursCustomMultipliers()
        {
            // 100 * 0.5 = 50 (exact); 100 * 0.6 = 60 (exact).
            var band = WorldEventRosterSelector.TrashBand(100, 0.5, 0.6);

            Assert.AreEqual(50, band.Low);
            Assert.AreEqual(60, band.High);
        }

        [TestMethod]
        public void EliteBand_PureOverload_HonoursCustomMultipliers()
        {
            // 100 * 0.5 = 50 (exact); 100 * 0.9 = 90 (exact); width 40 >= 10, no fallback.
            var band = WorldEventRosterSelector.EliteBand(100, 0.5, 0.9);

            Assert.AreEqual(50, band.Low);
            Assert.AreEqual(90, band.High);
        }

        [TestMethod]
        public void TrashBand_InvalidMultipliers_FallBackToTheBuiltInDefaults()
        {
            foreach (var badLow in new[] { 0.0, -1.0, double.NaN, double.PositiveInfinity, double.NegativeInfinity })
            {
                var band = WorldEventRosterSelector.TrashBand(100, badLow, WorldEventRosterSelector.DefaultTrashBandHigh);
                Assert.AreEqual(100, band.Low, $"low multiplier {badLow} must fall back to the default (1.0)");
            }

            foreach (var badHigh in new[] { 0.0, -1.0, double.NaN, double.PositiveInfinity, double.NegativeInfinity })
            {
                var band = WorldEventRosterSelector.TrashBand(100, WorldEventRosterSelector.DefaultTrashBandLow, badHigh);
                Assert.AreEqual(150, band.High, $"high multiplier {badHigh} must fall back to the default (1.5)");
            }
        }

        [TestMethod]
        public void EliteBand_InvalidMultipliers_FallBackToTheBuiltInDefaults()
        {
            // 100 * 1.25 = 125 (default low); 100 * 1.75 = 175 (default high); width 50 >= 10, no fallback.
            foreach (var badLow in new[] { 0.0, -1.0, double.NaN, double.PositiveInfinity, double.NegativeInfinity })
            {
                var band = WorldEventRosterSelector.EliteBand(100, badLow, WorldEventRosterSelector.DefaultEliteBandHigh);
                Assert.AreEqual(125, band.Low, $"low multiplier {badLow} must fall back to the default (1.25)");
            }

            foreach (var badHigh in new[] { 0.0, -1.0, double.NaN, double.PositiveInfinity, double.NegativeInfinity })
            {
                var band = WorldEventRosterSelector.EliteBand(100, WorldEventRosterSelector.DefaultEliteBandLow, badHigh);
                Assert.AreEqual(175, band.High, $"high multiplier {badHigh} must fall back to the default (1.75)");
            }
        }

        [TestMethod]
        public void TrashBand_HighMultiplierBelowLow_CollapsesToASingleLevel()
        {
            // low=floor(100*2.0)=200; high=min(275, ceil(100*0.5))=50, which is below low, so high is raised
            // to match rather than returning an inverted band.
            var band = WorldEventRosterSelector.TrashBand(100, 2.0, 0.5);

            Assert.AreEqual(200, band.Low);
            Assert.AreEqual(200, band.High);
        }

        [TestMethod]
        public void EliteBand_HighMultiplierBelowLow_CollapsesAndFallsBackToTheDefaultTrashBand()
        {
            // low=floor(100*2.0)=200; high=min(275, ceil(100*0.5))=50, raised to 200; width 0 < 10 ->
            // falls back to TrashBand(100) at the BUILT-IN trash defaults (this overload is pure) = [100, 150].
            var band = WorldEventRosterSelector.EliteBand(100, 2.0, 0.5);

            Assert.AreEqual(100, band.Low);
            Assert.AreEqual(150, band.High);
        }

        [TestMethod]
        public void SingleArgBands_ReadTheDialSourceSeam()
        {
            var original = WorldEventRosterSelector.DialSource;

            try
            {
                WorldEventRosterSelector.DialSource = () => new BandDials(2.0, 5.0, 2.0, 5.0);

                // 100 * 2.0 = 200; 100 * 5.0 = 500, clamped to LegacyBandCeiling 400 (a level-100 slot is at or below 400).
                var trash = WorldEventRosterSelector.TrashBand(100);
                Assert.AreEqual(200, trash.Low);
                Assert.AreEqual(WorldEventRosterSelector.LegacyBandCeiling, trash.High);

                var elite = WorldEventRosterSelector.EliteBand(100);
                Assert.AreEqual(200, elite.Low);
                Assert.AreEqual(WorldEventRosterSelector.LegacyBandCeiling, elite.High);
            }
            finally
            {
                WorldEventRosterSelector.DialSource = original;
            }
        }

        [TestMethod]
        public void SingleArgBands_ReadPropertyManagerWhenTheSeamIsUnset()
        {
            // With no test override, DialSource reads PropertyManager (or, absent shard config, falls back
            // to the built-in defaults) - so the single-arg forms must match the pure forms called with the
            // built-in default constants.
            var expectedTrash = WorldEventRosterSelector.TrashBand(100, WorldEventRosterSelector.DefaultTrashBandLow, WorldEventRosterSelector.DefaultTrashBandHigh);
            var expectedElite = WorldEventRosterSelector.EliteBand(100, WorldEventRosterSelector.DefaultEliteBandLow, WorldEventRosterSelector.DefaultEliteBandHigh);

            var trash = WorldEventRosterSelector.TrashBand(100);
            var elite = WorldEventRosterSelector.EliteBand(100);

            Assert.AreEqual(expectedTrash.Low, trash.Low);
            Assert.AreEqual(expectedTrash.High, trash.High);
            Assert.AreEqual(expectedElite.Low, elite.Low);
            Assert.AreEqual(expectedElite.High, elite.High);
        }

        [TestMethod]
        public void SingleArgEliteBand_NarrowFallback_UsesTheConfiguredTrashDials_NotTheBuiltInDefaults()
        {
            // Elite 1.25/1.30 at level 100: low=floor(125)=125, high=min(275, ceil(130))=130, width 5 < 10
            // -> falls back to TrashBand. The bug this covers: the fallback must use the CONFIGURED trash
            // dials (0.5/0.6 here), not the compiled-in DefaultTrashBandLow/High (1.0/1.5) - those would
            // give [100, 150], not [50, 60].
            var original = WorldEventRosterSelector.DialSource;

            try
            {
                WorldEventRosterSelector.DialSource = () => new BandDials(0.5, 0.6, 1.25, 1.30);

                var band = WorldEventRosterSelector.EliteBand(100);

                Assert.AreEqual(50, band.Low);
                Assert.AreEqual(60, band.High);
            }
            finally
            {
                WorldEventRosterSelector.DialSource = original;
            }
        }
    }
}
