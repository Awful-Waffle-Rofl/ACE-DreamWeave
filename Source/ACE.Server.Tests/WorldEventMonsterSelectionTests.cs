using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Server.WorldEvents;
using ACE.Server.WorldEvents.Defs;
using ACE.Server.WorldEvents.Hold;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Owner ruling 2026-12-20: "the crowd level should not be driving monster selection". Which member of a composed roster is
    /// drawn must not depend on the audience level or band; the level only sets how the drawn member is SCALED.
    ///
    /// The fixture is the Christmas pair (families snowman_winter + snow_tusker, wcids 1009262-1009271, levels and roles as in
    /// Content/sql/weenies). Live bug that started this: with a level-50 audience the union roster's nearest-band fall-through
    /// handed every trash slot to the two level-100 snowmen, and no snow tusker (level 185-240) ever spawned.
    /// </summary>
    [TestClass]
    public class WorldEventMonsterSelectionTests
    {
        private static readonly int[] AudienceLevels = { 50, 150, 300, 600 };

        private Func<WorldEventRosterSelector.UpliftDials> originalUpliftSource;
        private Func<BandDials> originalDialSource;

        [TestInitialize]
        public void Pin()
        {
            originalUpliftSource = WorldEventRosterSelector.UpliftDialSource;
            originalDialSource = WorldEventRosterSelector.DialSource;

            WorldEventRosterSelector.UpliftDialSource = () => WorldEventRosterSelector.UpliftDials.Defaults;
            WorldEventRosterSelector.DialSource = () => BandDials.Defaults;
        }

        [TestCleanup]
        public void Restore()
        {
            WorldEventRosterSelector.UpliftDialSource = originalUpliftSource;
            WorldEventRosterSelector.DialSource = originalDialSource;
        }

        private static FamilyMember M(uint wcid, int level, int role, string family) =>
            new FamilyMember { Wcid = wcid, Name = "m" + wcid, Level = level, Role = role, FamilyId = family };

        /// <summary>The ten clones as shipped: snow_tusker 1009262-6 and snowman_winter 1009267-71.</summary>
        private static readonly FamilyMember[] Tuskers =
        {
            M(1009262, 240, 0, "snow_tusker"), M(1009263, 240, 0, "snow_tusker"), M(1009264, 240, 1, "snow_tusker"),
            M(1009265, 185, 0, "snow_tusker"), M(1009266, 240, 0, "snow_tusker")
        };

        private static readonly FamilyMember[] Snowmen =
        {
            M(1009267, 100, 0, "snowman_winter"), M(1009268, 100, 0, "snowman_winter"), M(1009269, 186, 0, "snowman_winter"),
            M(1009270, 135, 1, "snowman_winter"), M(1009271, 135, 1, "snowman_winter")
        };

        /// <summary>The union roster as WorldEventComposition builds it: sorted by (Level, Wcid), first family wins a shared wcid.</summary>
        private static FamilyDef Roster() => new FamilyDef
        {
            Id = "snowman_winter+snow_tusker",
            DisplayName = "the Winter Snowmen and the Snow Tuskers",
            Members = Snowmen.Concat(Tuskers).OrderBy(m => m.Level).ThenBy(m => m.Wcid).ToList()
        };

        private static SourceThemeDef Theme() => new SourceThemeDef
        {
            Id = "sky_rift",
            MaxAlive = 24,
            WaveCount = new ScaledCount { Base = 4, PerParticipant = 1.5, Cap = 18 }
        };

        private static AudienceEstimate Audience(int level) =>
            WorldEventRosterSelector.EstimateFromLevels(new[] { level, level, level, level });

        private sealed class Draw
        {
            public readonly List<uint> Trash = new List<uint>();
            public readonly List<uint> Elites = new List<uint>();
            public readonly List<uint> Champions = new List<uint>();
            public readonly List<int> TrashSlotLevels = new List<int>();
        }

        /// <summary>Many waves with one seeded stream: trash, the every-third-wave elite, and overflow champions.</summary>
        private static Draw DrawWaves(int audienceLevel, int seed, int waves = 240)
        {
            var roster = Roster();
            var est = Audience(audienceLevel);
            var theme = Theme();
            var rng = new Random(seed);
            var draw = new Draw();

            for (var wave = 0; wave < waves; wave++)
            {
                // currentAlive 0, an overflow quantity bonus on every wave, so the elite slot and the overflow champions both draw.
                var pick = WorldEventRosterSelector.PickWave(roster, est, theme, wave, 0, quantityBonus: 40, championsAlive: 0, rng);

                for (var i = 0; i < pick.Trash.Count; i++)
                {
                    if (i == pick.EliteIndex)
                        draw.Elites.Add(pick.Trash[i]);
                    else
                        draw.Trash.Add(pick.Trash[i]);

                    draw.TrashSlotLevels.Add(pick.TrashSlotLevelAt(i));
                }

                draw.Champions.AddRange(pick.Champions);
            }

            return draw;
        }

        private static IEnumerable<uint> Wcids(IEnumerable<FamilyMember> members, int role) =>
            members.Where(m => m.Role == role).Select(m => m.Wcid);

        // ---- the reproduction (red before the fix) -----------------------------------------------------------------------------

        [TestMethod]
        public void EveryTrashMemberOfBothFamilies_IsDrawable_AtEveryAudienceLevel()
        {
            foreach (var level in AudienceLevels)
            {
                var draw = DrawWaves(level, seed: 7);

                CollectionAssert.AreEquivalent(Wcids(Tuskers, 0).ToList(), draw.Trash.Intersect(Wcids(Tuskers, 0)).ToList(),
                    $"audience {level}: every role-0 snow tusker is drawn");

                CollectionAssert.AreEquivalent(Wcids(Snowmen, 0).ToList(), draw.Trash.Intersect(Wcids(Snowmen, 0)).ToList(),
                    $"audience {level}: every role-0 winter snowman is drawn");
            }
        }

        [TestMethod]
        public void BothFamilies_FieldMinions_AtEveryAudienceLevel_AndNeitherDominates()
        {
            var tuskerWcids = new HashSet<uint>(Tuskers.Select(m => m.Wcid));
            var snowmanWcids = new HashSet<uint>(Snowmen.Select(m => m.Wcid));

            foreach (var level in AudienceLevels)
            {
                var draw = DrawWaves(level, seed: 11);
                var tuskers = draw.Trash.Count(tuskerWcids.Contains);
                var snowmen = draw.Trash.Count(snowmanWcids.Contains);

                Assert.IsTrue(tuskers > 0, $"audience {level}: snow tuskers spawn");
                Assert.IsTrue(snowmen > 0, $"audience {level}: winter snowmen spawn");

                // 4 role-0 tuskers and 3 role-0 snowmen, drawn uniformly: the split is about 4:3, never lopsided.
                var share = tuskers / (double)(tuskers + snowmen);
                Assert.IsTrue(share > 0.45 && share < 0.70, $"audience {level}: tusker share {share:0.00} is about 4/7");
            }
        }

        [TestMethod]
        public void TheDrawnMembers_AreTheSameStream_AtEveryAudienceLevel()
        {
            var baseline = DrawWaves(50, seed: 23);

            foreach (var level in AudienceLevels.Skip(1))
            {
                var other = DrawWaves(level, seed: 23);

                CollectionAssert.AreEqual(baseline.Trash, other.Trash, $"trash draw at {level} equals the draw at 50");
                CollectionAssert.AreEqual(baseline.Elites, other.Elites, $"elite draw at {level} equals the draw at 50");
                CollectionAssert.AreEqual(baseline.Champions, other.Champions, $"overflow champion draw at {level} equals the draw at 50");
            }
        }

        [TestMethod]
        public void TheSlotLevel_FollowsTheAudience_WhileTheMemberDoesNot()
        {
            var low = DrawWaves(50, seed: 5);
            var high = DrawWaves(300, seed: 5);

            Assert.IsTrue(low.TrashSlotLevels.All(l => l == 50), "the slot level is the audience level (what scales the monster)");
            Assert.IsTrue(high.TrashSlotLevels.All(l => l == 300));
            CollectionAssert.AreEqual(low.Trash, high.Trash);
        }

        [TestMethod]
        public void TheElitesAndChampions_AreTheWholeFamilys_AtEveryAudienceLevel()
        {
            var role1 = Wcids(Tuskers, 1).Concat(Wcids(Snowmen, 1)).ToList();

            foreach (var level in AudienceLevels)
            {
                var draw = DrawWaves(level, seed: 31);

                CollectionAssert.AreEquivalent(role1, draw.Elites.Distinct().ToList(), $"audience {level}: every role-1 member can fill the elite slot");
                CollectionAssert.AreEquivalent(role1, draw.Champions.Distinct().ToList(), $"audience {level}: with no role-2 member, every role-1 member can fill a champion slot");
            }
        }

        [TestMethod]
        public void TheFamilyChampion_IsTheSameMember_AtEveryAudienceLevel()
        {
            var roster = Roster();

            foreach (var level in AudienceLevels)
            {
                var pick = WorldEventRosterSelector.PickChampion(roster, Audience(level));

                Assert.AreEqual(1009264u, pick.Wcid, $"audience {level}: the highest role-1 member of the whole roster");
                Assert.IsFalse(pick.Synthetic);
            }
        }

        [TestMethod]
        public void ALowFamily_IsStillDrawn_AtAHighAudience_AndScaledUp()
        {
            // A level-20 creature at slot 300: it is drawn (selection ignores the crowd) and flagged for uplift to the slot level.
            var roster = new FamilyDef
            {
                Id = "low",
                Members = new List<FamilyMember> { M(1, 20, 0, "low") }
            };

            var pick = WorldEventRosterSelector.PickWave(roster, Audience(300), Theme(), 0, 0, new Random(1));

            Assert.IsTrue(pick.Trash.Count > 0);
            Assert.IsTrue(pick.Trash.All(w => w == 1u));
            Assert.IsTrue(Enumerable.Range(0, pick.Trash.Count).All(i => pick.TrashUpliftAt(i) == 300), "uplifted to the slot level");
        }

        [TestMethod]
        public void AHighFamily_IsStillDrawn_AtALowAudience_AndIsNotUplifted()
        {
            // A level-300 creature at slot 50: it is drawn, and there is no uplift (the downward scaling is the combat guard and the
            // damage ceiling, which key off the slot level the pick carries).
            var roster = new FamilyDef
            {
                Id = "high",
                Members = new List<FamilyMember> { M(2, 300, 0, "high") }
            };

            var pick = WorldEventRosterSelector.PickWave(roster, Audience(50), Theme(), 0, 0, new Random(1));

            Assert.IsTrue(pick.Trash.Count > 0);
            Assert.IsTrue(pick.Trash.All(w => w == 2u));
            Assert.IsTrue(Enumerable.Range(0, pick.Trash.Count).All(i => pick.TrashUpliftAt(i) == 0));
            Assert.IsTrue(Enumerable.Range(0, pick.Trash.Count).All(i => pick.TrashSlotLevelAt(i) == 50), "the slot level the guards scale against");
        }

        // ---- Hold ---------------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void HoldFinaleAdds_AreDrawnFromEveryOrdinaryMember_WhateverTheirLevel()
        {
            var members = Roster().Members;
            var adds = WorldEventHoldRules.PickAdds(members, bossWcid: 1009264, count: 600, new Random(3));

            CollectionAssert.AreEquivalent(Wcids(members, 0).ToList(), adds.Distinct().ToList());
        }

        [TestMethod]
        public void HoldRangedPool_IsEveryRangedMember_WhateverTheirLevel()
        {
            var members = Roster().Members;
            var pool = WorldEventRangedMembers.Pool(members, m => m.Wcid == 1009262 || m.Wcid == 1009267);

            CollectionAssert.AreEquivalent(new uint[] { 1009262, 1009267 }, pool);
        }

        [TestMethod]
        public void HoldLevelOffsets_MoveTheSlotLevel_NeverTheMonster()
        {
            var moved = WorldEventHoldRules.SlotsMovedByLevelOffsets(4, new HashSet<int> { 1 }, i => i == 3 ? 0 : 20);

            CollectionAssert.AreEquivalent(new[] { 0, 2 }, moved.Keys.ToList());
            Assert.IsTrue(moved.Values.All(v => v == 20));
        }

        [TestMethod]
        public void TheHoldSpawnEntries_ScaleAMovedSlotToItsMovedLevel_AndLeaveTheOthersAlone()
        {
            var roster = new FamilyDef { Id = "low", Members = new List<FamilyMember> { M(1, 20, 0, "low") } };
            var pick = WorldEventRosterSelector.PickWave(roster, Audience(50), Theme(), 0, 0, new Random(1));
            Assert.IsTrue(pick.Trash.Count >= 2);

            var plan = new HoldWavePlan { Type = HoldWaveType.Normal, LevelOffsetSlots = new Dictionary<int, int> { [0] = 100 } };
            var entries = WorldEventSpawner.HoldWaveEntries(pick, plan, wcid => 20);

            Assert.AreEqual(1u, entries[0].Wcid, "the moved slot keeps its monster");
            Assert.AreEqual(150, entries[0].SlotLevel, "slot level 50 moved by +100");
            Assert.AreEqual(150, entries[0].UpliftLevel, "a level-20 monster is uplifted to the moved level, not to 50 and not left at 20");
            Assert.AreEqual(50, entries[1].SlotLevel, "an unmoved slot keeps its own level");
            Assert.AreEqual(50, entries[1].UpliftLevel);
        }

        [TestMethod]
        public void AMovedHoldSlot_IsUpliftedToTheMovedLevel_WhenTheMonsterSitsBelowIt()
        {
            int? LevelOf(uint wcid) => wcid == 1 ? 20 : 400;

            Assert.AreEqual(120, WorldEventSpawner.MovedSlotUplift(LevelOf, 1, 120), "a level-20 monster is raised to the moved level");
            Assert.AreEqual(0, WorldEventSpawner.MovedSlotUplift(LevelOf, 2, 120), "a level-400 monster is not raised");
            Assert.AreEqual(0, WorldEventSpawner.MovedSlotUplift(null, 1, 120));
        }

        // ---- the empty-role fallbacks (review of #2781, F3) ---------------------------------------------------------------------

        private static FamilyDef RosterOf(params FamilyMember[] members) => new FamilyDef
        {
            Id = "fallback_roster",
            DisplayName = "fallback roster",
            Members = members.OrderBy(m => m.Level).ThenBy(m => m.Wcid).ToList()
        };

        private static List<WavePick> PicksOf(FamilyDef roster, int audienceLevel, int seed, int waves = 120)
        {
            var est = Audience(audienceLevel);
            var theme = Theme();
            var rng = new Random(seed);
            var picks = new List<WavePick>();

            for (var wave = 0; wave < waves; wave++)
                picks.Add(WorldEventRosterSelector.PickWave(roster, est, theme, wave, 0, quantityBonus: 40, championsAlive: 0, rng));

            return picks;
        }

        [TestMethod]
        public void ARosterWithOnlyRole0Members_PromotesRole0MembersIntoTheEliteAndChampionSlots()
        {
            var role0 = new[] { M(2001, 100, 0, "f"), M(2002, 150, 0, "f"), M(2003, 240, 0, "f"), M(2004, 240, 0, "f") };
            var roster = RosterOf(role0);
            var wcids = role0.Select(m => m.Wcid).ToList();

            foreach (var level in AudienceLevels)
            {
                var picks = PicksOf(roster, level, seed: 7);
                var elites = 0;
                var champions = 0;

                foreach (var pick in picks)
                {
                    if (pick.EliteIndex >= 0)
                    {
                        elites++;
                        Assert.IsTrue(pick.EliteSynthetic, $"audience {level}: a promoted elite is marked synthetic");
                        CollectionAssert.Contains(wcids, pick.Trash[pick.EliteIndex]);
                    }

                    for (var i = 0; i < pick.Champions.Count; i++)
                    {
                        champions++;
                        Assert.IsTrue(pick.ChampionsSynthetic[i], $"audience {level}: a promoted champion is marked synthetic");
                        CollectionAssert.Contains(wcids, pick.Champions[i]);
                    }
                }

                Assert.IsTrue(elites > 0, $"audience {level}: the elite slot is filled by a promotion, not left empty");
                Assert.IsTrue(champions > 0, $"audience {level}: the overflow champions are filled by promotions, not left empty");

                var family = WorldEventRosterSelector.PickChampion(roster, Audience(level));

                Assert.IsTrue(family.Synthetic, $"audience {level}: the family champion is a promoted role-0 member");
                Assert.AreEqual(2003u, family.Wcid, $"audience {level}: the highest-level role-0 member, the lower wcid on a tie");
            }
        }

        [TestMethod]
        public void ARosterWithOnlyRole1Members_FillsTrashFromTheAnyRoleFallback_WithNoPromotion()
        {
            var role1 = new[] { M(3001, 135, 1, "f"), M(3002, 135, 1, "f"), M(3003, 240, 1, "f") };
            var roster = RosterOf(role1);
            var wcids = role1.Select(m => m.Wcid).ToList();

            foreach (var level in AudienceLevels)
            {
                var picks = PicksOf(roster, level, seed: 9);
                var trash = picks.SelectMany(p => p.Trash).ToList();

                Assert.IsTrue(trash.Count > 0, $"audience {level}: trash is not empty just because no member has role 0");
                CollectionAssert.AreEquivalent(wcids, trash.Distinct().ToList(), $"audience {level}: every role-1 member can fill a trash slot");

                Assert.IsFalse(picks.Any(p => p.EliteSynthetic), $"audience {level}: a real role-1 elite is never marked synthetic");
                Assert.IsFalse(picks.SelectMany(p => p.ChampionsSynthetic).Any(s => s), $"audience {level}: real role-1 champions are never synthetic");

                var family = WorldEventRosterSelector.PickChampion(roster, Audience(level));

                Assert.IsFalse(family.Synthetic);
                Assert.AreEqual(3003u, family.Wcid, $"audience {level}: the highest-level role-1 member");
            }
        }

        [TestMethod]
        public void ARosterWithOnlyANamedBoss_YieldsAnEmptyPick_AndDoesNotThrow()
        {
            var roster = RosterOf(M(4001, 300, WorldEventRosterSelector.NamedBossRole, "f"));

            foreach (var level in AudienceLevels)
            {
                foreach (var pick in PicksOf(roster, level, seed: 5, waves: 30))
                {
                    Assert.AreEqual(0, pick.Trash?.Count ?? 0, $"audience {level}: a named boss never fills a trash slot");
                    Assert.AreEqual(0, pick.Champions?.Count ?? 0, $"audience {level}: nor an overflow champion");
                    Assert.AreEqual(-1, pick.EliteIndex);
                }

                Assert.AreEqual(0u, WorldEventRosterSelector.PickChampion(roster, Audience(level)).Wcid, $"audience {level}: no family champion either");
            }
        }
    }
}
