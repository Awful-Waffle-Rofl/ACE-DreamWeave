using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using ACE.Entity;
using ACE.Server.TestYourMight;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.TestYourMight
{
    /// <summary>The helpers the four challenges share: the production ground and position builder (moved out of Jump and Speed), the centre search, the duration formatter.</summary>
    [TestClass]
    public class TymSharedHelperTests
    {
        // ---- TymGround: moved verbatim from JumpChallenge and SpeedChallenge; the expected values come from the old code's rule ----

        [TestMethod]
        public void At_ResolvesTheOutdoorCellFromXY_KeepsInstanceAndRotation()
        {
            var anchor = FakeTymWorld.Anchor();

            // cellX = 30 / 24 = 1, cellY = 50 / 24 = 2: cell = 1 * 8 + 2 + 1 = 11 (the old private At and Position.SetLandCell).
            var at = TymGround.At(anchor, 30f, 50f, 7f);

            Assert.AreEqual(0x016C000Bu, at.Cell);
            Assert.AreEqual(30f, at.PositionX);
            Assert.AreEqual(50f, at.PositionY);
            Assert.AreEqual(7f, at.PositionZ);
            Assert.AreEqual(FakeTymWorld.Instance, at.Instance);
            Assert.AreEqual(1f, at.RotationW);

            Assert.AreEqual(0x016C0025u, TymGround.At(anchor, 96f, 96f, 0f).Cell, "the anchor's own cell: 4 * 8 + 4 + 1 = 37");
        }

        [TestMethod]
        public void ProductionGround_IndoorsIsRefused_WhateverTheXY()
        {
            var indoor = new Position(0x016C0105, 10f, 10f, 0f, 0f, 0f, 0f, 1f, FakeTymWorld.Instance);
            var ground = TymGround.ProductionGround(indoor);

            Assert.IsNull(ground(10f, 10f));
            Assert.IsNull(ground(50f, 80f));
        }

        // ---- TymText ----

        [TestMethod]
        public void Seconds_IsWholeSeconds_RoundingHalvesUp_AndNeverZeroForAPositiveTime()
        {
            Assert.AreEqual("45", TymText.Seconds(45));
            Assert.AreEqual("45", TymText.Seconds(45.4));
            Assert.AreEqual("3", TymText.Seconds(2.5), "halves round away from zero, not to even");
            Assert.AreEqual("4", TymText.Seconds(3.5));
            Assert.AreEqual("1", TymText.Seconds(0.4), "a positive time never reads 0 seconds");
            Assert.AreEqual("0", TymText.Seconds(0));
        }

        [TestMethod]
        public void Seconds_IsCultureInvariant()
        {
            var saved = CultureInfo.CurrentCulture;

            try
            {
                CultureInfo.CurrentCulture = new CultureInfo("fr-FR");
                Assert.AreEqual("1234", TymText.Seconds(1234.4), "no group separator, no decimal comma");
                Assert.AreEqual("-3", TymText.Seconds(-3));
            }
            finally
            {
                CultureInfo.CurrentCulture = saved;
            }
        }

        // ---- TymCentre ----

        [TestMethod]
        public void Candidates_AreTheEightCompassPoints_InOrder_OffsetMetresFromTheAnchor()
        {
            var anchor = FakeTymWorld.Anchor();
            var points = TymCentre.Candidates(anchor, 12).ToList();
            var d = 12f / (float)Math.Sqrt(2);

            Assert.AreEqual(8, points.Count);

            var expected = new[] { (12f, 0f), (d, d), (0f, 12f), (-d, d), (-12f, 0f), (-d, -d), (0f, -12f), (d, -d) };

            for (var i = 0; i < 8; i++)
            {
                Assert.AreEqual(96f + expected[i].Item1, points[i].PositionX, 0.01f, $"x of direction {i}");
                Assert.AreEqual(96f + expected[i].Item2, points[i].PositionY, 0.01f, $"y of direction {i}");
                Assert.AreEqual(12.0, anchor.Distance2D(points[i]), 0.01, $"direction {i} is the offset away");
                Assert.AreEqual(anchor.Instance, points[i].Instance);
                Assert.IsTrue(LiveTymWorld.OnAnchorBlock(anchor, points[i]));
            }
        }

        [TestMethod]
        public void Candidates_NeverLeaveTheLandblock()
        {
            var edge = new Position(FakeTymWorld.Cell, 190f, 96f, 42f, 0f, 0f, 0f, 1f, FakeTymWorld.Instance);
            var points = TymCentre.Candidates(edge, 12).ToList();

            Assert.AreEqual(5, points.Count, "east, north-east and south-east would be past 191.5");
            Assert.IsTrue(points.All(p => p.PositionX >= 0.5f && p.PositionX <= 191.5f && p.PositionY >= 0.5f && p.PositionY <= 191.5f));
            Assert.AreEqual(190f, points[0].PositionX, 0.01f, "north is the first that stays on the block");
            Assert.AreEqual(108f, points[0].PositionY, 0.01f);
        }

        [TestMethod]
        public void Choose_TakesTheFirstAcceptedCandidate_AndPassesTheRawCandidateIn()
        {
            var anchor = FakeTymWorld.Anchor();
            var seen = new List<Position>();

            var chosen = TymCentre.Choose(anchor, 10, c =>
            {
                seen.Add(c);

                if (seen.Count < 3)
                    return null;

                var settled = new Position(c);
                settled.PositionZ = 77f;
                return settled;
            });

            Assert.AreEqual(3, seen.Count, "stops at the first accepted");
            Assert.AreEqual(77f, chosen.PositionZ, "the accepted (settled) position is what comes back");
            Assert.AreEqual(96f, chosen.PositionX, 0.01f, "the third direction is north");
            Assert.AreEqual(106f, chosen.PositionY, 0.01f);
        }

        [TestMethod]
        public void Choose_NothingAccepted_ReturnsNull_SoTheCallerFallsBackToTheAnchor()
        {
            var calls = 0;

            Assert.IsNull(TymCentre.Choose(FakeTymWorld.Anchor(), 10, c => { calls++; return null; }));
            Assert.AreEqual(8, calls);

            Assert.IsNull(TymCentre.Choose(FakeTymWorld.Anchor(), 0, c => c), "no offset, no search");
            Assert.IsNull(TymCentre.Choose(null, 10, c => c));
        }
    }
}
