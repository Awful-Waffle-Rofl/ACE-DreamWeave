using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Server.ThreadDungeons;
using ACE.Server.ThreadDungeons.Defs;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.ThreadDungeons
{
    [TestClass]
    public class ThreadCachePlacementTests
    {
        private const uint OwnerCell = 0x01500100;
        private const float OX = 100f, OY = 100f, OZ = 10f;
        private const float Tol = 1e-3f;

        private static readonly (float X, float Y, float Z)[] None = new (float, float, float)[0];

        private static List<CacheCandidate> Build(float qz = 0f, float qw = 1f, IReadOnlyList<DungeonSpawnPointDef> curated = null, IReadOnlyList<(float X, float Y, float Z)> exclusions = null)
            => ThreadCachePlacement.BuildCandidates(OwnerCell, OX, OY, OZ, qz, qw, curated ?? new List<DungeonSpawnPointDef>(), exclusions ?? None);

        private static DungeonSpawnPointDef P(uint cell, float x, float y, float z, bool curated = true)
            => new DungeonSpawnPointDef { Cell = cell, X = x, Y = y, Z = z, Curated = curated };

        [TestMethod]
        public void Stages_come_in_spec_order_with_no_curated_points()
        {
            var stages = Build().Select(c => c.Stage).ToList();

            Assert.AreEqual(18, stages.Count, "1 in front + 16 ring + 0 curated + 1 owner spot");
            Assert.AreEqual(CacheCandidateStage.InFront, stages[0]);
            Assert.IsTrue(stages.Skip(1).Take(16).All(s => s == CacheCandidateStage.Ring));
            Assert.AreEqual(CacheCandidateStage.OwnerSpot, stages[17]);
        }

        [TestMethod]
        public void In_front_uses_Position_InFrontOf_math_and_asks_for_a_cell_recompute()
        {
            var front = Build()[0];

            Assert.AreEqual(OX, front.X, Tol);
            Assert.AreEqual(OY + 2f, front.Y, Tol);
            Assert.AreEqual(OZ + 0.05f, front.Z, Tol);
            Assert.AreEqual(OwnerCell, front.Cell);
            Assert.IsTrue(front.RecomputeCell);

            var s = (float)Math.Sqrt(0.5);
            var turned = Build(qz: s, qw: s)[0];
            Assert.AreEqual(OX - 2f, turned.X, Tol, "a 90 degree heading moves -X, as InFrontOf does");
            Assert.AreEqual(OY, turned.Y, Tol);
        }

        [TestMethod]
        public void Ring_is_ordered_by_angular_distance_positive_offset_first_and_near_radius_first()
        {
            var ring = Build().Skip(1).Take(16).ToList();
            var expected = new (double Deg, float R)[]
            {
                (0, 1.5f), (0, 3f), (45, 1.5f), (45, 3f), (-45, 1.5f), (-45, 3f), (90, 1.5f), (90, 3f),
                (-90, 1.5f), (-90, 3f), (135, 1.5f), (135, 3f), (-135, 1.5f), (-135, 3f), (180, 1.5f), (180, 3f),
            };

            for (var i = 0; i < 16; i++)
            {
                var a = expected[i].Deg * Math.PI / 180.0;
                Assert.AreEqual((float)(OX - Math.Sin(a) * expected[i].R), ring[i].X, Tol, $"ring {i} x");
                Assert.AreEqual((float)(OY + Math.Cos(a) * expected[i].R), ring[i].Y, Tol, $"ring {i} y");
                Assert.IsTrue(ring[i].RecomputeCell);
            }
        }

        [TestMethod]
        public void Curated_points_within_15m_on_this_landblock_nearest_first()
        {
            var points = new List<DungeonSpawnPointDef>
            {
                P(0x01500105, 105f, 100f, 10f),
                P(0x01500105, 120f, 100f, 10f),
                P(0x01500105, 110f, 100f, 10f),
                P(0x01510100, 103f, 100f, 10f),
                P(0x01500105, 102f, 100f, 10f, curated: false),
                P(0x01500105, 115f, 100f, 10f),
            };

            var curated = Build(curated: points).Where(c => c.Stage == CacheCandidateStage.Curated).ToList();

            CollectionAssert.AreEqual(new[] { 105f, 110f, 115f }, curated.Select(c => c.X).ToArray(), "15 m is inclusive; other landblocks and non-curated points are out");
            Assert.IsTrue(curated.All(c => c.Cell == 0x01500105 && !c.RecomputeCell));
        }

        [TestMethod]
        public void Owner_spot_is_last_and_exact()
        {
            var last = Build().Last();

            Assert.AreEqual(CacheCandidateStage.OwnerSpot, last.Stage);
            Assert.AreEqual(OX, last.X);
            Assert.AreEqual(OY, last.Y);
            Assert.AreEqual(OZ, last.Z);
            Assert.IsFalse(last.RecomputeCell);
        }

        [TestMethod]
        public void Exclusions_drop_every_candidate_closer_than_1_5m()
        {
            var atFront = new[] { (OX, OY + 2f, OZ + 0.05f) };
            var kept = Build(exclusions: atFront);

            Assert.AreEqual(13, kept.Count, "in front, ring 0 at 1.5 and 3, and ring +-45 at 1.5 are all within 1.5 m of it");
            Assert.IsFalse(kept.Any(c => ThreadCachePlacement.IsExcluded(c.X, c.Y, c.Z, atFront)));

            var atOwner = new[] { (OX, OY, OZ) };
            var withPortal = Build(exclusions: atOwner);
            Assert.IsFalse(withPortal.Any(c => c.Stage == CacheCandidateStage.OwnerSpot), "the summoned exit sits on the owner's spot");
            Assert.AreEqual(17, withPortal.Count, "ring points at 1.5 m (plus the bump height) are not closer than 1.5 m");
        }

        [TestMethod]
        public void Exclusion_boundary_is_exclusive()
        {
            var ex = new[] { (0f, 0f, 0f) };

            Assert.IsFalse(ThreadCachePlacement.IsExcluded(1.5f, 0f, 0f, ex));
            Assert.IsTrue(ThreadCachePlacement.IsExcluded(1.49f, 0f, 0f, ex));
            Assert.IsFalse(ThreadCachePlacement.IsExcluded(0f, 0f, 0f, null));
        }

        private static double Dist(CacheCandidate c, (float X, float Y, float Z) e)
            => Math.Sqrt(Math.Pow(c.X - e.X, 2) + Math.Pow(c.Y - e.Y, 2) + Math.Pow(c.Z - e.Z, 2));

        private static List<CacheCandidate> Peddler(IReadOnlyList<(float X, float Y, float Z)> exits)
            => ThreadCachePlacement.OrderPeddlerCandidates(OwnerCell, OX, OY, OZ, 0f, 1f, new List<DungeonSpawnPointDef>(), None, exits);

        [TestMethod]
        public void Peddler_with_exit_at_owner_spot_puts_a_candidate_at_least_5m_from_the_exit_first()
        {
            var exit = (OX, OY, OZ);
            var list = Peddler(new[] { exit });

            Assert.IsTrue(Dist(list[0], exit) >= 5.0, "first candidate must be 5 m or more from the exit");
        }

        [TestMethod]
        public void Peddler_with_every_candidate_near_an_exit_orders_farthest_first()
        {
            var exits = new List<(float X, float Y, float Z)>();
            for (var dx = -20; dx <= 20; dx += 4)
                for (var dy = -20; dy <= 20; dy += 4)
                    exits.Add((OX + dx, OY + dy, OZ));

            var list = Peddler(exits);

            Assert.IsTrue(list.Count > 1);
            Assert.IsTrue(list.All(c => exits.Min(e => Dist(c, e)) < ThreadCachePlacement.PeddlerExitClearance));

            for (var i = 1; i < list.Count; i++)
                Assert.IsTrue(exits.Min(e => Dist(list[i - 1], e)) >= exits.Min(e => Dist(list[i], e)) - 1e-6, "descending distance at " + i);
        }

        [TestMethod]
        public void Peddler_with_no_exits_keeps_cache_order_with_extra_rings_after_the_existing_rings()
        {
            var list = Peddler(null);
            var plain = Build();

            Assert.IsTrue(list.Count > 0);
            Assert.AreEqual(CacheCandidateStage.InFront, list[0].Stage);
            Assert.AreEqual(plain.Count + ThreadCachePlacement.RingHeadings * ThreadCachePlacement.PeddlerRingRadii.Count, list.Count);

            for (var i = 0; i < 1 + ThreadCachePlacement.RingHeadings * ThreadCachePlacement.RingRadii.Count; i++)
            {
                Assert.AreEqual(plain[i].X, list[i].X, Tol);
                Assert.AreEqual(plain[i].Y, list[i].Y, Tol);
            }

            Assert.AreEqual(CacheCandidateStage.OwnerSpot, list[list.Count - 1].Stage);
        }

        // Literal golden values: qz = 0, qw = 1 at (100, 100, 10), bump 0.05, heading 0 faces +Y.
        [TestMethod]
        public void Peddler_golden_first_clear_candidates_are_5m_then_7m_dead_ahead()
        {
            var list = Peddler(new[] { (100f, 100f, 10f) });

            Assert.AreEqual(100f, list[0].X, Tol);
            Assert.AreEqual(105f, list[0].Y, Tol);
            Assert.AreEqual(10.05f, list[0].Z, Tol);
            Assert.AreEqual(100f, list[1].X, Tol);
            Assert.AreEqual(107f, list[1].Y, Tol);
            Assert.AreEqual(10.05f, list[1].Z, Tol);
        }

        [TestMethod]
        public void Peddler_golden_clear_tier_keeps_original_ring_order_and_is_not_resorted()
        {
            var clear = Peddler(new[] { (100f, 100f, 10f) }).Take(16).ToList();
            var noExit = Peddler(null).Skip(1 + 16).Take(16).ToList();

            for (var i = 0; i < 16; i++)
            {
                Assert.AreEqual(noExit[i].X, clear[i].X, Tol, "x at " + i);
                Assert.AreEqual(noExit[i].Y, clear[i].Y, Tol, "y at " + i);
            }

            // heading +45 degrees (k = +1), 5 m then 7 m; heading -45 degrees (k = -1), 5 m then 7 m.
            Assert.AreEqual(96.46447f, clear[2].X, Tol);
            Assert.AreEqual(103.53553f, clear[2].Y, Tol);
            Assert.AreEqual(95.05025f, clear[3].X, Tol);
            Assert.AreEqual(104.94975f, clear[3].Y, Tol);
            Assert.AreEqual(103.53553f, clear[4].X, Tol);
            Assert.AreEqual(103.53553f, clear[4].Y, Tol);
            Assert.AreEqual(104.94975f, clear[5].X, Tol);
            Assert.AreEqual(104.94975f, clear[5].Y, Tol);
        }

        [TestMethod]
        public void Peddler_exclusion_at_the_5m_spot_drops_it_but_keeps_the_7m_spot()
        {
            var list = ThreadCachePlacement.OrderPeddlerCandidates(OwnerCell, OX, OY, OZ, 0f, 1f, new List<DungeonSpawnPointDef>(),
                new[] { (100f, 105f, 10f) }, new[] { (100f, 100f, 10f) });

            Assert.IsFalse(list.Any(c => Math.Abs(c.X - 100f) < Tol && Math.Abs(c.Y - 105f) < Tol), "5 m heading-0 spot dropped");
            Assert.AreEqual(100f, list[0].X, Tol);
            Assert.AreEqual(107f, list[0].Y, Tol);
            Assert.AreEqual(10.05f, list[0].Z, Tol);
        }

        [TestMethod]
        public void IsWithinLandblock_is_inclusive_of_zero_and_exclusive_of_192()
        {
            Assert.IsTrue(ThreadCachePlacement.IsWithinLandblock(0f, 0f));
            Assert.IsTrue(ThreadCachePlacement.IsWithinLandblock(191.99f, 100f));
            Assert.IsFalse(ThreadCachePlacement.IsWithinLandblock(192f, 100f));
            Assert.IsFalse(ThreadCachePlacement.IsWithinLandblock(100f, 192f));
            Assert.IsFalse(ThreadCachePlacement.IsWithinLandblock(-0.01f, 100f));
            Assert.IsFalse(ThreadCachePlacement.IsWithinLandblock(100f, -3f));
        }
    }
}
