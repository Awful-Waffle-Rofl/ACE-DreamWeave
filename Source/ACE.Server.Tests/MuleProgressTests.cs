using System;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Server.Entity.AccountVault;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Fighting Mules: the pure level math. totalFor is a straight line here (level L needs (L-1)*100 total XP,
    /// so level 1 is 0) so every expected value can be checked by hand.
    /// </summary>
    [TestClass]
    public class MuleProgressTests
    {
        private static ulong TotalFor(int level) => level < 1 ? 0UL : (ulong)(level - 1) * 100UL;

        private const int Ceiling = 10;

        [TestMethod]
        public void A_jump_across_three_levels_gains_three()
        {
            var (level, total, gained) = MuleProgress.Add(1, 0, 300, TotalFor, Ceiling);

            Assert.AreEqual(4, level);
            Assert.AreEqual(300UL, total);
            Assert.AreEqual(3, gained);
        }

        [TestMethod]
        public void A_small_award_gains_nothing_and_keeps_the_remainder()
        {
            var (level, total, gained) = MuleProgress.Add(2, 150, 49, TotalFor, Ceiling);

            Assert.AreEqual(2, level);
            Assert.AreEqual(199UL, total);
            Assert.AreEqual(0, gained);
        }

        [TestMethod]
        public void An_exact_threshold_levels_up()
        {
            var (level, total, gained) = MuleProgress.Add(1, 50, 50, TotalFor, Ceiling);

            Assert.AreEqual(2, level);
            Assert.AreEqual(100UL, total);
            Assert.AreEqual(1, gained);
        }

        [TestMethod]
        public void At_the_ceiling_the_level_stays_and_the_total_clamps()
        {
            var (level, total, gained) = MuleProgress.Add(Ceiling, TotalFor(Ceiling), 5000, TotalFor, Ceiling);

            Assert.AreEqual(Ceiling, level);
            Assert.AreEqual(TotalFor(Ceiling), total);
            Assert.AreEqual(0, gained);
        }

        [TestMethod]
        public void An_award_that_overshoots_the_ceiling_stops_at_it()
        {
            var (level, total, gained) = MuleProgress.Add(8, TotalFor(8), long.MaxValue, TotalFor, Ceiling);

            Assert.AreEqual(Ceiling, level);
            Assert.AreEqual(TotalFor(Ceiling), total);
            Assert.AreEqual(2, gained);
        }

        [TestMethod]
        public void A_negative_or_zero_award_is_ignored()
        {
            Assert.AreEqual((3, 250UL, 0), MuleProgress.Add(3, 250, -500, TotalFor, Ceiling));
            Assert.AreEqual((3, 250UL, 0), MuleProgress.Add(3, 250, 0, TotalFor, Ceiling));
        }

        [TestMethod]
        public void ToNext_is_the_distance_to_the_next_threshold()
        {
            Assert.AreEqual(100UL, MuleProgress.ToNext(1, 0, TotalFor, Ceiling));
            Assert.AreEqual(1UL, MuleProgress.ToNext(2, 199, TotalFor, Ceiling));
        }

        [TestMethod]
        public void ToNext_is_zero_at_the_ceiling()
        {
            Assert.AreEqual(0UL, MuleProgress.ToNext(Ceiling, TotalFor(Ceiling), TotalFor, Ceiling));
            Assert.AreEqual(0UL, MuleProgress.ToNext(Ceiling + 3, TotalFor(Ceiling), TotalFor, Ceiling));
        }
    }
}
