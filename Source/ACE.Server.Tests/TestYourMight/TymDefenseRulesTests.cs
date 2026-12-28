using System.Linq;

using ACE.Server.TestYourMight;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.TestYourMight
{
    /// <summary>The pure Defense rules: the circle's growth with the expected contestants and the zone-coverage test. No world, no PropertyManager.</summary>
    [TestClass]
    public class TymDefenseRulesTests
    {
        [TestMethod]
        public void EffectiveRadius_TwoOrFewer_IsTheBase()
        {
            foreach (var expected in new[] { -3, 0, 1, 2 })
                Assert.AreEqual(8.0, TymDefenseRules.EffectiveRadius(8.0, 1.0, 14.0, expected), "expected " + expected);
        }

        [TestMethod]
        public void EffectiveRadius_GrowsPerContestantPastTwo_ThenClampsAtMax()
        {
            // The shipped tuning: 8 m base, 1 m per contestant past 2, 14 m ceiling.
            var got = new[] { 3, 4, 5, 8, 10, 11, 20, 1000 }.Select(n => TymDefenseRules.EffectiveRadius(8.0, 1.0, 14.0, n)).ToArray();

            CollectionAssert.AreEqual(new[] { 9.0, 10.0, 11.0, 14.0, 14.0, 14.0, 14.0, 14.0 }, got);
        }

        [TestMethod]
        public void EffectiveRadius_ReportedValues_At2_5_10_20Contestants()
        {
            Assert.AreEqual(8.0, TymDefenseRules.EffectiveRadius(8.0, 1.0, 14.0, 2));
            Assert.AreEqual(11.0, TymDefenseRules.EffectiveRadius(8.0, 1.0, 14.0, 5));
            Assert.AreEqual(14.0, TymDefenseRules.EffectiveRadius(8.0, 1.0, 14.0, 10), "8 + 8 = 16 clamps to 14");
            Assert.AreEqual(14.0, TymDefenseRules.EffectiveRadius(8.0, 1.0, 14.0, 20));
        }

        [TestMethod]
        public void EffectiveRadius_FractionalPerContestant_AndMaxEqualToBase()
        {
            Assert.AreEqual(9.5, TymDefenseRules.EffectiveRadius(8.0, 0.5, 14.0, 5), 1e-9);
            Assert.AreEqual(8.0, TymDefenseRules.EffectiveRadius(8.0, 1.0, 8.0, 20), "max == base: never grows");
        }

        [TestMethod]
        public void EffectiveRadius_BadTuning_NeverShrinksUnderTheBase()
        {
            Assert.AreEqual(8.0, TymDefenseRules.EffectiveRadius(8.0, 1.0, 5.0, 20), "a max under the base is ignored");
            Assert.AreEqual(8.0, TymDefenseRules.EffectiveRadius(8.0, -2.0, 14.0, 20), "a negative per-contestant is 0");
            Assert.AreEqual(8.0, TymDefenseRules.EffectiveRadius(8.0, 0.0, 14.0, 20));
        }

        [TestMethod]
        public void RadiusSteps_LargestFirst_OneMetreDown_BaseLast()
        {
            CollectionAssert.AreEqual(new[] { 11.0, 10.0, 9.0, 8.0 }, TymDefenseRules.RadiusSteps(8.0, 11.0).ToArray());
            CollectionAssert.AreEqual(new[] { 10.5, 9.5, 8.5, 8.0 }, TymDefenseRules.RadiusSteps(8.0, 10.5).ToArray(), "a fractional target steps by 1 m and ends on the base");
            CollectionAssert.AreEqual(new[] { 8.0 }, TymDefenseRules.RadiusSteps(8.0, 8.0).ToArray());
            CollectionAssert.AreEqual(new[] { 8.0 }, TymDefenseRules.RadiusSteps(8.0, 5.0).ToArray(), "never below the base");
            Assert.AreEqual(7, TymDefenseRules.RadiusSteps(8.0, 14.0).Count(), "14 down to 8 inclusive");
        }

        [TestMethod]
        public void LeashRadius_IsTwiceTheTether_PulledInToTheZone_NeverUnderTetherPlusOne()
        {
            Assert.AreEqual(20.0, TymDefenseRules.LeashRadius(10, 40, 12), "base circle, admin zone: 2 x tether fits (12 + 20 <= 39)");
            Assert.AreEqual(27.0, TymDefenseRules.LeashRadius(16, 40, 12), "grown circle: 40 - 12 - 1");
            Assert.AreEqual(69.0 - 12.0, TymDefenseRules.LeashRadius(40, 70, 12), "pulled in at the zone as well");
            Assert.AreEqual(32.0, TymDefenseRules.LeashRadius(16, 70, 12), "a big zone leaves 2 x tether alone");
            Assert.AreEqual(17.0, TymDefenseRules.LeashRadius(16, 20, 12), "the floor wins when the zone cannot hold it");
        }

        [TestMethod]
        public void RadiusSteps_NonFiniteTarget_YieldsOnlyTheBase()
        {
            CollectionAssert.AreEqual(new[] { 8.0 }, TymDefenseRules.RadiusSteps(8.0, double.PositiveInfinity).ToArray());
            CollectionAssert.AreEqual(new[] { 8.0 }, TymDefenseRules.RadiusSteps(8.0, double.NaN).ToArray());
            Assert.AreEqual(8.0, TymDefenseRules.EffectiveRadius(8.0, double.PositiveInfinity, double.PositiveInfinity, 2), "inf x 0 is NaN: the base");
        }

        [TestMethod]
        public void ZoneCovers_IsCentreDistancePlusRadiusPlusReach()
        {
            Assert.IsTrue(TymDefenseRules.ZoneCovers(40, 12, 14, 9), "12 + 14 + 9 = 35");
            Assert.IsTrue(TymDefenseRules.ZoneCovers(35, 12, 14, 9), "exactly on the limit");
            Assert.IsFalse(TymDefenseRules.ZoneCovers(34.9, 12, 14, 9));
            Assert.IsFalse(TymDefenseRules.ZoneCovers(30, 12, 14, 9));
        }
    }
}
