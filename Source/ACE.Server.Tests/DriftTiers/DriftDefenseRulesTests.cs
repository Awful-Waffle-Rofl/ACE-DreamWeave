using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Server.DriftTiers;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>The defense's pure rules: seeded planning (golden), seekers, the portal search, presence and the 50% rule.</summary>
    [TestClass]
    public class DriftDefenseRulesTests
    {
        private static DriftDefenseWaveDef Wave(int perPortal, int min, int max, double share = 0.34, params uint[] pool)
            => new DriftDefenseWaveDef { PerPortal = perPortal, LevelMin = min, LevelMax = max, SeekerShare = share, WcidPool = pool.ToList() };

        private static string Render(IEnumerable<DriftPlannedSpawn> spawns)
            => string.Join(" ", spawns.Select(s => $"{s.Portal}:{s.Wcid}:{s.Level}{(s.Seeker ? "S" : "")}{(s.Kind == DriftSpawnKind.Boss ? "B" : s.Kind == DriftSpawnKind.Escort ? "E" : "")}"));

        [TestMethod]
        public void SeekerCount_RoundsHalfAwayFromZero_AndClamps()
        {
            Assert.AreEqual(1, DriftDefenseRules.SeekerCount(4, 0.34));
            Assert.AreEqual(2, DriftDefenseRules.SeekerCount(5, 0.34));
            Assert.AreEqual(2, DriftDefenseRules.SeekerCount(6, 0.34));
            Assert.AreEqual(1, DriftDefenseRules.SeekerCount(3, 0.34));
            Assert.AreEqual(1, DriftDefenseRules.SeekerCount(1, 0.5), "0.5 rounds up");
            Assert.AreEqual(0, DriftDefenseRules.SeekerCount(4, 0));
            Assert.AreEqual(4, DriftDefenseRules.SeekerCount(4, 1));
            Assert.AreEqual(0, DriftDefenseRules.SeekerCount(0, 0.5));
            Assert.AreEqual(0, DriftDefenseRules.SeekerCount(4, double.NaN));
        }

        [TestMethod]
        public void PlanWave_CountsPerPortal_SeekersFirst_LevelsInRange()
        {
            var plan = DriftDefenseRules.PlanWave(Wave(5, 380, 420, 0.34, 1, 2, 3), 3, new Random(7));

            Assert.AreEqual(15, plan.Count);

            for (var p = 0; p < 3; p++)
            {
                var mine = plan.Where(s => s.Portal == p).ToList();
                Assert.AreEqual(5, mine.Count);
                CollectionAssert.AreEqual(new[] { true, true, false, false, false }, mine.Select(s => s.Seeker).ToArray(), "the first 2 of 5 seek");
            }

            Assert.IsTrue(plan.All(s => s.Level >= 380 && s.Level <= 420));
            Assert.IsTrue(plan.All(s => s.Kind == DriftSpawnKind.Trash));
            Assert.IsTrue(plan.All(s => s.Wcid >= 1 && s.Wcid <= 3));
        }

        [TestMethod]
        public void PlanWave_LevelRangeIsInclusive()
        {
            var levels = DriftDefenseRules.PlanWave(Wave(12, 10, 11, 0, 9), 6, new Random(1)).Select(s => s.Level).Distinct().OrderBy(l => l).ToArray();
            CollectionAssert.AreEqual(new[] { 10, 11 }, levels);
        }

        [TestMethod]
        public void PlanWave_EmptyPoolOrNoPortals_PlansNothing()
        {
            Assert.AreEqual(0, DriftDefenseRules.PlanWave(Wave(4, 1, 2, 0.34), 3, new Random(1)).Count);
            Assert.AreEqual(0, DriftDefenseRules.PlanWave(Wave(4, 1, 2, 0.34, 5), 0, new Random(1)).Count);
        }

        [TestMethod]
        public void PlanFinale_OneBossPerPortal_NeverSeeking_ThenEscorts()
        {
            var finale = new DriftDefenseFinaleDef
            {
                BossWcids = new List<uint> { 100, 200 },
                BossLevel = 500,
                EscortPerPortal = 3,
                EscortLevel = 450,
                EscortWcidPool = new List<uint> { 7 },
                EscortSeekerShare = 0.34,
            };

            var plan = DriftDefenseRules.PlanFinale(finale, 3, new Random(1));

            Assert.AreEqual("0:100:500B 0:7:450SE 0:7:450E 0:7:450E 1:200:500B 1:7:450SE 1:7:450E 1:7:450E 2:100:500B 2:7:450SE 2:7:450E 2:7:450E", Render(plan),
                "boss i through portal i (wrapping), never a seeker; the first escort of three seeks");
        }

        /// <summary>
        /// Golden: the shipped Summoning shape (3 portals, waves 4/4/5/5/6/6, finale) from seed 12345. Pins the draw order (per
        /// creature: wcid then level, portal by portal, wave by wave, finale escorts last) so a reordered or added draw fails.
        /// </summary>
        [TestMethod]
        public void PlanRun_IsSeeded_Golden()
        {
            var pool = new uint[] { 39451, 39454, 39342 };
            var def = new DriftDefenseDef
            {
                Portals = DriftDefenseSchema.DefaultPortals(),
                Waves = new List<DriftDefenseWaveDef>
                {
                    Wave(4, 350, 380, 0.34, pool), Wave(4, 360, 400, 0.34, pool), Wave(5, 380, 420, 0.34, pool),
                    Wave(5, 390, 430, 0.34, pool), Wave(6, 410, 450, 0.34, pool), Wave(6, 420, 450, 0.34, pool),
                },
                Finale = new DriftDefenseFinaleDef { BossWcids = new List<uint> { 39348, 39350, 39352 }, EscortWcidPool = pool.ToList() },
            };

            var plan = DriftDefenseRules.PlanRun(def, 12345);

            CollectionAssert.AreEqual(new[] { 12, 12, 15, 15, 18, 18 }, plan.Waves.Select(w => w.Count).ToArray());
            Assert.AreEqual(12, plan.Finale.Count, "3 bosses + 9 escorts");

            Assert.AreEqual(GoldenWave1, Render(plan.Waves[0]), "wave 1");
            Assert.AreEqual(GoldenFinale, Render(plan.Finale), "finale");

            var again = DriftDefenseRules.PlanRun(def, 12345);
            Assert.AreEqual(Render(plan.Waves.SelectMany(w => w)), Render(again.Waves.SelectMany(w => w)), "same seed, same plan");
            Assert.AreNotEqual(Render(plan.Waves[0]), Render(DriftDefenseRules.PlanRun(def, 12346).Waves[0]), "another seed differs");
        }

        private const string GoldenWave1 = "0:39451:352S 0:39342:365 0:39342:375 0:39451:372 1:39451:365S 1:39451:362 1:39451:350 1:39451:372 2:39451:377S 2:39342:361 2:39451:366 2:39454:371";
        private const string GoldenFinale = "0:39348:500B 0:39342:450SE 0:39451:450E 0:39342:450E 1:39350:500B 1:39342:450SE 1:39342:450E 1:39451:450E 2:39352:500B 2:39451:450SE 2:39342:450E 2:39451:450E";

        [TestMethod]
        public void Offset_UsesCompassBearings()
        {
            var (x, y) = DriftDefenseRules.Offset(100, 100, 0, 50);
            Assert.AreEqual(100, x, 1e-9); Assert.AreEqual(150, y, 1e-9);

            (x, y) = DriftDefenseRules.Offset(100, 100, 90, 50);
            Assert.AreEqual(150, x, 1e-9); Assert.AreEqual(100, y, 1e-9);

            (x, y) = DriftDefenseRules.Offset(100, 100, 180, 50);
            Assert.AreEqual(100, x, 1e-9); Assert.AreEqual(50, y, 1e-9);
        }

        /// <summary>The review's expected Summoning spots: (95.9, 98.9) in 0x72C9, bearings 60/180/300 at 50 m.</summary>
        [TestMethod]
        public void Offset_SummoningBearings_MatchTheReviewedSpots()
        {
            var expected = new[] { (139.2, 123.9), (95.9, 48.9), (52.6, 123.9) };
            var bearings = new[] { 60.0, 180.0, 300.0 };

            for (var i = 0; i < 3; i++)
            {
                var (x, y) = DriftDefenseRules.Offset(95.9, 98.9, bearings[i], 50);
                Assert.AreEqual(expected[i].Item1, x, 0.05, $"bearing {bearings[i]} x");
                Assert.AreEqual(expected[i].Item2, y, 0.05, $"bearing {bearings[i]} y");
            }
        }

        [TestMethod]
        public void SearchDistances_ConfiguredFirst_ThenFurtherNearerAlternating_InsideTheBand()
        {
            CollectionAssert.AreEqual(new[] { 50.0, 52, 48, 54, 46, 56, 44, 58, 42, 60, 40 }, DriftDefenseRules.SearchDistances(50, 40, 60).ToArray());
            CollectionAssert.AreEqual(new[] { 58.0, 60, 56, 54, 52, 50 }, DriftDefenseRules.SearchDistances(58, 50, 60).ToArray(), "the far side runs out first");
        }

        [TestMethod]
        public void ResolvePortalSpot_TakesTheFirstAcceptedSpot()
        {
            // only ground further than 55 m along the bearing is walkable
            var spot = DriftDefenseRules.ResolvePortalSpot(0, 0, 0, 50, 40, 60, (x, y) => y > 55);

            Assert.IsTrue(spot.Walkable);
            Assert.AreEqual(56, spot.Distance, 1e-9);
            Assert.AreEqual(56, spot.GlobalY, 1e-9);
        }

        [TestMethod]
        public void ResolvePortalSpot_NothingAccepted_FallsBackToTheConfiguredSpot()
        {
            var tried = new List<double>();
            var spot = DriftDefenseRules.ResolvePortalSpot(0, 0, 90, 50, 40, 60, (x, y) => { tried.Add(x); return false; });

            Assert.IsFalse(spot.Walkable);
            Assert.AreEqual(50, spot.Distance);
            Assert.AreEqual(50, spot.GlobalX, 1e-9);
            Assert.IsTrue(tried.All(x => x >= 40 - 1e-6 && x <= 60 + 1e-6), "never outside the search band");
            Assert.AreEqual(11, tried.Count);
        }

        [TestMethod]
        public void ResolvePortalSpot_NullCheck_AcceptsTheConfiguredSpot()
        {
            var spot = DriftDefenseRules.ResolvePortalSpot(10, 10, 180, 50, 40, 60, null);
            Assert.IsTrue(spot.Walkable);
            Assert.AreEqual(-40, spot.GlobalY, 1e-9);
        }

        private static DriftPresenceCandidate P(uint guid, double x, double y, double z = 0, uint instance = 0, int level = 300)
            => new DriftPresenceCandidate(guid, instance, x, y, z, level);

        [TestMethod]
        public void SelectEligible_RadiusIn3D_SameInstance_AnyLevel_Distinct()
        {
            var candidates = new[]
            {
                P(1, 100, 0, level: 1),            // exactly on the radius, level 1: in
                P(2, 101, 0),                      // just outside
                P(3, 60, 0, 81),                   // 2D 60 m but 3D 100.8 m: out
                P(4, 60, 0, 79),                   // 3D 99.4 m: in
                P(5, 0, 0, instance: 7),           // another instance
                P(1, 0, 0),                        // duplicate
                P(6, double.NaN, double.NaN, double.NaN), // indoors
            };

            CollectionAssert.AreEqual(new uint[] { 1, 4 }, DriftDefenseRules.SelectEligible(candidates, 0, 0, 0, 0, 100));
        }

        /// <summary>
        /// Owner ruling 2026-12-01: eligibility is PRESENT AT THE WIN only, one selection at the knight's spot with the shipped
        /// 120 m. Whoever was there all run but walked off before the win does not qualify; whoever arrived only for the win does.
        /// </summary>
        [TestMethod]
        public void AtTheWin_IsOneSelection_At120m_AnyLevel()
        {
            // the knight at 0x72C9 (95.9, 98.9), z 79.75 in global coordinates
            var (kx, ky) = DriftDefenseRules.Global(0x72C9001D, 95.9f, 98.9f);
            const double kz = 79.75;

            var atTheWin = new[]
            {
                P(10, kx + 5, ky + 5, kz, level: 20),            // at his side, level 20: in
                P(11, kx, ky + 119.9, kz),                        // 119.9 m: in
                P(12, kx, ky + 120.5, kz),                        // just past it: out
                P(13, kx + 100, ky, kz + 70),                     // 100 m flat but 122 m in 3D (up the slope): out
                P(14, kx, ky, kz, instance: 3),                   // another instance of the valley: out
                P(15, double.NaN, double.NaN, double.NaN),        // indoors (a dungeon cell): out
                P(16, kx - 30, ky, kz, level: 999),               // any level: in
            };

            CollectionAssert.AreEqual(new uint[] { 10, 11, 16 }, DriftDefenseRules.SelectEligible(atTheWin, 0, kx, ky, kz, 120));
        }

        [TestMethod]
        public void Global_IsLandblockTimes192PlusLocal()
        {
            var (x, y) = DriftDefenseRules.Global(0x72C9001D, 95.9f, 98.9f);
            Assert.AreEqual(0x72 * 192 + 95.9, x, 1e-3);
            Assert.AreEqual(0xC9 * 192 + 98.9, y, 1e-3);
        }

        [TestMethod]
        public void Fill_ReplacesTokens()
        {
            Assert.AreEqual("Bob started The Tier.", DriftDefenseRules.Fill("{player} started {tier}.", "The Tier", "Bob"));
            Assert.AreEqual("someone", DriftDefenseRules.Fill("{player}", "x", null));
        }
    
        // ---- review item 1: no immobile creature ----------------------------------------------------------------

        private static DriftDefenseDef PoolDef() => new DriftDefenseDef
        {
            Waves = new List<DriftDefenseWaveDef>
            {
                new DriftDefenseWaveDef { WcidPool = new List<uint> { 10, 11 } },
                new DriftDefenseWaveDef { WcidPool = new List<uint> { 11, 12 } },
            },
            Finale = new DriftDefenseFinaleDef { BossWcids = new List<uint> { 30 }, EscortWcidPool = new List<uint> { 20, 10 } },
        };

        [TestMethod]
        public void CreatureWcids_AreEveryPoolAndTheBosses_Distinct()
            => CollectionAssert.AreEqual(new uint[] { 10, 11, 12, 20, 30 }, DriftDefenseRules.CreatureWcids(PoolDef()).ToArray());

        [TestMethod]
        public void ImmobileRefusal_AllMobile_IsNull()
            => Assert.IsNull(DriftDefenseRules.ImmobileRefusal(PoolDef(), _ => false));

        [TestMethod]
        public void ImmobileRefusal_NamesEveryImmobileWcid_InAnyPool()
        {
            // one in a wave pool, one only in the escort pool, one boss
            var immobile = new HashSet<uint> { 12, 20, 30 };
            var r = DriftDefenseRules.ImmobileRefusal(PoolDef(), w => immobile.Contains(w));

            Assert.AreEqual("AiImmobile creature wcid(s) 12, 20, 30 can never reach the knight", r);
        }

        [TestMethod]
        public void ImmobileRefusal_MissingWeenie_IsRefusedToo()
        {
            var r = DriftDefenseRules.ImmobileRefusal(PoolDef(), w => w == 11 ? (bool?)null : false);
            Assert.AreEqual("creature wcid(s) 11 have no world weenie", r);
        }

        // ---- review item 3: a throw after the hold releases it -----------------------------------------------------

        [TestMethod]
        public void ReleasingOnThrow_Success_NeverReleases()
        {
            var released = 0;
            Assert.AreEqual(7, DriftDefenseRules.ReleasingOnThrow(() => 7, () => released++));
            Assert.AreEqual(0, released);
        }

        [TestMethod]
        public void ReleasingOnThrow_Throw_ReleasesOnce_ReportsAndRethrowsTheOriginal()
        {
            var released = 0;
            Exception reported = null;
            var boom = new InvalidOperationException("boom");

            var thrown = Assert.ThrowsExactly<InvalidOperationException>(() =>
                DriftDefenseRules.ReleasingOnThrow<int>(() => throw boom, () => { released++; throw new ApplicationException("release failed too"); }, ex => reported = ex));

            Assert.AreSame(boom, thrown, "the original exception, not the release's");
            Assert.AreSame(boom, reported);
            Assert.AreEqual(1, released);
        }
}
}
