using System;
using System.Linq;
using System.Numerics;

using ACE.Server.TestYourMight;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>Speed geometry: pure, seeded, no world, no PropertyManager.</summary>
    [TestClass]
    public class TymSpeedLayoutTests
    {
        private static readonly Vector2 Anchor = new Vector2(96f, 96f);
        private static float? Flat(float x, float y) => 10f;
        private static bool All(float x, float y) => true;

        [TestMethod]
        public void PlaceCircles_RespectsSpacingRadiusAndCount()
        {
            for (int seed = 1; seed <= 10; seed++)
            {
                var c = TymSpeedLayout.PlaceCircles(new Random(seed), Anchor, 30f, 8, 6f, 2.5f, 0.6f, Flat, All, out var failure);
                Assert.IsNull(failure, failure);
                Assert.AreEqual(8, c.Count);
                foreach (var p in c)
                    Assert.IsTrue(Vector2.Distance(p, Anchor) <= 30f - 2.5f + 0.001f, "outside radius");
                for (int i = 0; i < c.Count; i++)
                    for (int j = i + 1; j < c.Count; j++)
                        Assert.IsTrue(Vector2.Distance(c[i], c[j]) >= 6.0f, "spacing");
            }
        }

        [TestMethod]
        public void PlaceCircles_SameSeed_SameLayout()
        {
            var a = TymSpeedLayout.PlaceCircles(new Random(7), Anchor, 30f, 8, 6f, 2.5f, 0.6f, Flat, All, out _);
            var b = TymSpeedLayout.PlaceCircles(new Random(7), Anchor, 30f, 8, 6f, 2.5f, 0.6f, Flat, All, out _);
            CollectionAssert.AreEqual(a.ToList(), b.ToList());
        }

        [TestMethod]
        public void CircleOnRefusedGround_IsRejected()
        {
            // Ground is null (refused) for 90 <= x <= 104, a strip through the anchor.
            float? Ground(float x, float y) => (x >= 90f && x <= 104f) ? (float?)null : 10f;
            bool InStrip(Vector2 p) => p.X >= 90f && p.X <= 104f;

            for (int seed = 1; seed <= 10; seed++)
            {
                var c = TymSpeedLayout.PlaceCircles(new Random(seed), Anchor, 30f, 8, 6f, 2.5f, 0.6f, Ground, All, out var failure);
                Assert.IsNull(failure, failure);
                Assert.AreEqual(8, c.Count);
                foreach (var p in c)
                {
                    Assert.IsFalse(InStrip(p), "centre in refused strip");
                    foreach (var s in TymSpeedLayout.RingSamples(p, 2.5f))
                        Assert.IsFalse(InStrip(s), "wisp sample in refused strip");
                }
            }
        }

        [TestMethod]
        public void DisallowedCells_AreRejected()
        {
            bool Allowed(float x, float y) => y < 96f;
            for (int seed = 1; seed <= 10; seed++)
            {
                var c = TymSpeedLayout.PlaceCircles(new Random(seed), Anchor, 30f, 8, 6f, 2.5f, 0.6f, Flat, Allowed, out var failure);
                Assert.IsNull(failure, failure);
                foreach (var p in c)
                {
                    Assert.IsTrue(p.Y < 96f);
                    foreach (var s in TymSpeedLayout.RingSamples(p, 2.5f))
                        Assert.IsTrue(s.Y < 96f, "ring sample on a disallowed cell");
                }
            }
        }

        [TestMethod]
        public void NearLandblockEdge_EveryCentreAndSampleStaysInBounds()
        {
            bool Allowed(float x, float y) => x >= 0.5f && x <= 191.5f && y >= 0.5f && y <= 191.5f;
            for (int seed = 1; seed <= 10; seed++)
            {
                var c = TymSpeedLayout.PlaceCircles(new Random(seed), new Vector2(10f, 10f), 30f, 8, 6f, 2.5f, 0.6f, Flat, Allowed, out var failure);
                Assert.IsTrue(c.Count == 8 || !string.IsNullOrEmpty(failure), "short result must set failure");
                foreach (var p in c)
                {
                    Assert.IsTrue(Allowed(p.X, p.Y), "centre out of bounds");
                    foreach (var s in TymSpeedLayout.RingSamples(p, 2.5f))
                        Assert.IsTrue(Allowed(s.X, s.Y), "ring sample out of bounds");
                }
            }
        }

        [TestMethod]
        public void RingSamples_AreEightPointsAtExactlyCircleRadius()
        {
            Assert.AreEqual(8, TymSpeedLayout.RingSampleCount);
            var centre = new Vector2(40f, 55f);
            var pts = TymSpeedLayout.RingSamples(centre, 2.5f);
            Assert.AreEqual(8, pts.Count);
            foreach (var p in pts)
                Assert.AreEqual(2.5f, Vector2.Distance(p, centre), 0.0005f);
            Assert.AreEqual(8, pts.Distinct().Count());
        }

        [TestMethod]
        public void PlaceCircles_DifferentSeeds_DifferentLayouts()
        {
            var a = TymSpeedLayout.PlaceCircles(new Random(1), Anchor, 30f, 8, 6f, 2.5f, 0.6f, Flat, All, out _);
            var b = TymSpeedLayout.PlaceCircles(new Random(2), Anchor, 30f, 8, 6f, 2.5f, 0.6f, Flat, All, out _);
            Assert.IsFalse(a.SequenceEqual(b));
        }

        [TestMethod]
        public void Slope_OverMaxDelta_Rejected()
        {
            // z = 0.2 * x: 1 m across a 5 m diameter circle, more than 0.6.
            float? Slope(float x, float y) => 0.2f * x;
            var c = TymSpeedLayout.PlaceCircles(new Random(1), Anchor, 30f, 8, 6f, 2.5f, 0.6f, Slope, All, out var failure);
            Assert.IsNotNull(failure);
            Assert.IsTrue(c.Count < 8);

            // The same ground passes when the limit is loose enough.
            c = TymSpeedLayout.PlaceCircles(new Random(1), Anchor, 30f, 8, 6f, 2.5f, 1.2f, Slope, All, out failure);
            Assert.IsNull(failure, failure);
            Assert.AreEqual(8, c.Count);
        }

        [TestMethod]
        public void TooFewFit_Fails()
        {
            // 8 circles 6 m apart cannot fit in a 5 m radius.
            var c = TymSpeedLayout.PlaceCircles(new Random(1), Anchor, 5f, 8, 6f, 2.5f, 0.6f, Flat, All, out var failure);
            Assert.IsFalse(string.IsNullOrEmpty(failure));
            Assert.IsTrue(c.Count < 8);
        }

        [TestMethod]
        public void Passed_FastRunnerThroughCircle_Counts()
        {
            Assert.IsTrue(TymSpeedLayout.Passed(new Vector2(-6, 0), new Vector2(6, 0), Vector2.Zero, 2.5f));
        }

        [TestMethod]
        public void Passed_Tangent_Misses()
        {
            Assert.IsFalse(TymSpeedLayout.Passed(new Vector2(-6, 2.6f), new Vector2(6, 2.6f), Vector2.Zero, 2.5f));
        }

        [TestMethod]
        public void Passed_ZeroLengthSegment_UsesPointDistance()
        {
            Assert.IsTrue(TymSpeedLayout.Passed(new Vector2(1, 1), new Vector2(1, 1), Vector2.Zero, 2.5f));
            Assert.IsFalse(TymSpeedLayout.Passed(new Vector2(3, 3), new Vector2(3, 3), Vector2.Zero, 2.5f));
        }

        [TestMethod]
        public void Passed_SegmentEndingShortOfCircle_Misses()
        {
            Assert.IsFalse(TymSpeedLayout.Passed(new Vector2(-10, 0), new Vector2(-5, 0), Vector2.Zero, 2.5f));
        }

        [TestMethod]
        public void NextLine_IsNOfTotal_WithPassedCount_NeverARemainingCount()
        {
            Assert.AreEqual("Speed: head for Circle 8 of 8 (7 passed).", TymSpeedLayout.NextLine(8, 8, null, Vector2.Zero));
            Assert.AreEqual("Speed: head for Circle 1 of 8 (0 passed).", TymSpeedLayout.NextLine(1, 8, null, Vector2.Zero));
        }

        [TestMethod]
        public void NextLine_GivesWholeMetresAndAnEightPointCompass_YPlusIsNorth_XPlusIsEast()
        {
            var from = new Vector2(100f, 100f);

            Assert.AreEqual("Speed: head for Circle 3 of 8 (2 passed), 24 m north-east.", TymSpeedLayout.NextLine(3, 8, from, from + new Vector2(17f, 17f)));
            Assert.AreEqual("Speed: head for Circle 3 of 8 (2 passed), 20 m north.", TymSpeedLayout.NextLine(3, 8, from, from + new Vector2(0f, 20f)));
            Assert.AreEqual("Speed: head for Circle 3 of 8 (2 passed), 20 m east.", TymSpeedLayout.NextLine(3, 8, from, from + new Vector2(20f, 0f)));
            Assert.AreEqual("Speed: head for Circle 3 of 8 (2 passed), 20 m south.", TymSpeedLayout.NextLine(3, 8, from, from + new Vector2(0f, -20f)));
            Assert.AreEqual("Speed: head for Circle 3 of 8 (2 passed), 20 m west.", TymSpeedLayout.NextLine(3, 8, from, from + new Vector2(-20f, 0f)));
            Assert.AreEqual("Speed: head for Circle 3 of 8 (2 passed), 24 m south-east.", TymSpeedLayout.NextLine(3, 8, from, from + new Vector2(17f, -17f)));
            Assert.AreEqual("Speed: head for Circle 3 of 8 (2 passed), 24 m south-west.", TymSpeedLayout.NextLine(3, 8, from, from + new Vector2(-17f, -17f)));
            Assert.AreEqual("Speed: head for Circle 3 of 8 (2 passed), 24 m north-west.", TymSpeedLayout.NextLine(3, 8, from, from + new Vector2(-17f, 17f)));
            Assert.AreEqual("Speed: head for Circle 3 of 8 (2 passed), right here.", TymSpeedLayout.NextLine(3, 8, from, from + new Vector2(0.3f, 0.2f)));
        }

        [TestMethod]
        public void NextLine_IsAscii()
        {
            var s = TymSpeedLayout.NextLine(3, 6, new Vector2(1f, 2f), new Vector2(30f, -9f));
            Assert.IsFalse(s.Any(ch => ch > 126), "ASCII only");
        }

        // ---- spacing fallback ----------------------------------------------------------------------------------------------

        [TestMethod]
        public void SpacingLadder_StepsDownTwoMetresAndEndsExactlyOnTheFloor()
        {
            CollectionAssert.AreEqual(new[] { 14f, 12f, 10f, 8f, 6f }, TymSpeedLayout.SpacingLadder(14f).ToArray());
            CollectionAssert.AreEqual(new[] { 13f, 11f, 9f, 7f, 6f }, TymSpeedLayout.SpacingLadder(13f).ToArray(), "an odd start still ends on the floor, not past it");
            CollectionAssert.AreEqual(new[] { 6f }, TymSpeedLayout.SpacingLadder(6f).ToArray());
            CollectionAssert.AreEqual(new[] { 5f }, TymSpeedLayout.SpacingLadder(5f).ToArray(), "a configured spacing already under the floor is used as it is");
        }

        [TestMethod]
        public void PlaceCirclesWithFallback_RoomyGround_UsesThePreferredSpacing()
        {
            var c = TymSpeedLayout.PlaceCirclesWithFallback(new Random(3), Anchor, 60f, 8, 14f, 2f, 0.6f, Flat, All, out var used, out var failure);

            Assert.IsNull(failure);
            Assert.AreEqual(8, c.Count);
            Assert.AreEqual(14f, used);

            for (var i = 0; i < c.Count; i++)
                for (var j = i + 1; j < c.Count; j++)
                    Assert.IsTrue(Vector2.Distance(c[i], c[j]) >= 14f, "the preferred spacing holds");
        }

        [TestMethod]
        public void PlaceCirclesWithFallback_AdminRadius_FitsEightCirclesAtFourteen_ForEverySeed()
        {
            for (var seed = 0; seed < 100; seed++)
            {
                var c = TymSpeedLayout.PlaceCirclesWithFallback(new Random(seed), Anchor, 30f, 8, 14f, 2f, 0.6f, Flat, All, out var used, out var failure);

                Assert.IsNull(failure, $"seed {seed}: {failure}");
                Assert.AreEqual(14f, used, $"seed {seed}: 14 m was reachable at the admin radius");
            }
        }

        [TestMethod]
        public void PlaceCirclesWithFallback_TightSite_StepsDown_ButNeverBelowTheFloor()
        {
            // Reach 12 m: 8 circles cannot all be 14 m apart, but fit at a narrower spacing.
            var c = TymSpeedLayout.PlaceCirclesWithFallback(new Random(5), Anchor, 14f, 8, 14f, 2f, 0.6f, Flat, All, out var used, out var failure);

            Assert.IsNull(failure, failure);
            Assert.AreEqual(8, c.Count);
            Assert.IsTrue(used < 14f && used >= TymSpeedLayout.MinSpacingFloor, $"stepped down to {used}");

            for (var i = 0; i < c.Count; i++)
                for (var j = i + 1; j < c.Count; j++)
                    Assert.IsTrue(Vector2.Distance(c[i], c[j]) >= used - 1e-3f, "the spacing it reports is the one it kept");
        }

        [TestMethod]
        public void PlaceCirclesWithFallback_BelowTheFloor_FailsWithTheShortfallText_AtTheFloorSpacing()
        {
            // Reach 3 m: even 6 m spacing holds only two circles.
            var c = TymSpeedLayout.PlaceCirclesWithFallback(new Random(1), Anchor, 5f, 8, 14f, 2f, 0.6f, Flat, All, out var used, out var failure);

            Assert.IsNotNull(failure);
            StringAssert.Contains(failure, "of 8 circles");
            StringAssert.Contains(failure, "spacing 6");
            Assert.AreEqual(6f, used);
            Assert.IsTrue(c.Count < 8);
        }

        [TestMethod]
        public void PlaceCirclesWithFallback_SameSeed_SameLayoutAndSpacing()
        {
            var a = TymSpeedLayout.PlaceCirclesWithFallback(new Random(9), Anchor, 14f, 8, 14f, 2f, 0.6f, Flat, All, out var ua, out _);
            var b = TymSpeedLayout.PlaceCirclesWithFallback(new Random(9), Anchor, 14f, 8, 14f, 2f, 0.6f, Flat, All, out var ub, out _);

            Assert.AreEqual(ua, ub);
            CollectionAssert.AreEqual(a.ToArray(), b.ToArray());
        }
    }
}
