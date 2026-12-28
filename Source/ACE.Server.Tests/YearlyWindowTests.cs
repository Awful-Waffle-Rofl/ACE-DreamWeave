using System;

using ACE.Server.Entity;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>The yearly repeat of a seasonal window (<see cref="YearlyWindow"/>): the pure rule and its per-generator cache.</summary>
    [TestClass]
    public class YearlyWindowTests
    {
        private static long Utc(int year, int month, int day, int hour = 0, int minute = 0)
            => new DateTimeOffset(year, month, day, hour, minute, 0, TimeSpan.Zero).ToUnixTimeSeconds();

        // The stored prod window of the spring generator 87093: 2026-04-01T05:01Z .. 2026-05-02T04:59Z.
        private static readonly long SpringStart = Utc(2026, 4, 1, 5, 1), SpringEnd = Utc(2026, 5, 2, 4, 59);

        private static void AssertWindow(long start, long end, (long Start, long End) actual, string message = null)
            => Assert.AreEqual((start, end), actual, message);

        [TestMethod]
        public void AWindowThatIsNotOver_IsInForceAsStored_HoweverFarInTheFutureItIs()
        {
            foreach (var now in new[] { Utc(2020, 1, 1), SpringStart - 1, SpringStart, SpringEnd - 1, SpringEnd })
                AssertWindow(SpringStart, SpringEnd, YearlyWindow.InForce(SpringStart, SpringEnd, now), $"now {now}");
        }

        [TestMethod]
        public void OneSecondAfterTheEnd_TheNextYearsSameDatesAreInForce()
        {
            AssertWindow(Utc(2027, 4, 1, 5, 1), Utc(2027, 5, 2, 4, 59), YearlyWindow.InForce(SpringStart, SpringEnd, SpringEnd + 1));
        }

        [TestMethod]
        public void TheShiftIsTheSmallestNumberOfYearsWhoseEndHasNotPassed()
        {
            AssertWindow(Utc(2027, 4, 1, 5, 1), Utc(2027, 5, 2, 4, 59), YearlyWindow.InForce(SpringStart, SpringEnd, Utc(2027, 5, 2, 4, 59)), "at the end of year two");
            AssertWindow(Utc(2028, 4, 1, 5, 1), Utc(2028, 5, 2, 4, 59), YearlyWindow.InForce(SpringStart, SpringEnd, Utc(2027, 5, 2, 5, 0)));
            AssertWindow(Utc(2041, 4, 1, 5, 1), Utc(2041, 5, 2, 4, 59), YearlyWindow.InForce(SpringStart, SpringEnd, Utc(2041, 1, 1)), "years later, past 2038");
        }

        [TestMethod]
        public void AWindowAcrossNewYear_MovesBothEndsByTheSameNumberOfYears()
        {
            long start = Utc(2026, 12, 31, 16), end = Utc(2027, 2, 2, 9, 59);

            AssertWindow(Utc(2027, 12, 31, 16), Utc(2028, 2, 2, 9, 59), YearlyWindow.InForce(start, end, end + 1));
            AssertWindow(Utc(2027, 12, 31, 16), Utc(2028, 2, 2, 9, 59), YearlyWindow.InForce(start, end, Utc(2028, 1, 15)), "inside the repeat, in the end's year");
            AssertWindow(Utc(2028, 12, 31, 16), Utc(2029, 2, 2, 9, 59), YearlyWindow.InForce(start, end, Utc(2028, 3, 1)));
        }

        [TestMethod]
        public void TheTwentyNinthOfFebruary_BecomesTheTwentyEighthInACommonYear_AndReturnsInALeapYear()
        {
            long start = Utc(2028, 2, 29, 5, 1), end = Utc(2028, 3, 8, 4, 59);

            AssertWindow(Utc(2029, 2, 28, 5, 1), Utc(2029, 3, 8, 4, 59), YearlyWindow.InForce(start, end, end + 1));
            AssertWindow(Utc(2032, 2, 29, 5, 1), Utc(2032, 3, 8, 4, 59), YearlyWindow.InForce(start, end, Utc(2032, 1, 1)));
        }

        [TestMethod]
        public void AWindowWithoutBothEnds_OrNotOrdered_OrAYearOrLonger_DoesNotRepeat()
        {
            var now = Utc(2030, 1, 1);
            var start = Utc(2026, 4, 1);

            foreach (var (s, e, why) in new (long, long, string)[]
            {
                (start, 0, "start without end (Heart of the Innocent)"),
                (0, Utc(2026, 5, 1), "end without start"),
                (start, start, "empty"),
                (start, start - 60, "reversed"),
                (start, Utc(2027, 4, 1), "exactly a year"),
                (start, Utc(2028, 1, 1), "longer than a year"),
            })
                AssertWindow(s, e, YearlyWindow.InForce(s, e, now), why);

            Assert.AreNotEqual(Utc(2027, 3, 31), YearlyWindow.InForce(start, Utc(2027, 3, 31), now).End, "a day short of a year repeats");
        }

        [TestMethod]
        public void TheCache_AnswersAsTheRuleDoes_AndFollowsAChangedStoredWindow()
        {
            var cache = new YearlyWindow.Cache();

            foreach (var now in new[] { SpringStart, SpringEnd, SpringEnd + 1, Utc(2027, 4, 15), Utc(2027, 5, 2, 4, 59), Utc(2027, 5, 2, 5, 0), Utc(2029, 1, 1) })
                Assert.AreEqual(YearlyWindow.InForce(SpringStart, SpringEnd, now), cache.InForce(SpringStart, SpringEnd, now), $"now {now}");

            long start = Utc(2026, 10, 1), end = Utc(2026, 11, 1);
            AssertWindow(Utc(2029, 10, 1), Utc(2029, 11, 1), cache.InForce(start, end, Utc(2029, 1, 1)), "an admin changed 143/144");
            AssertWindow(Utc(2029, 10, 1), Utc(2029, 11, 2), cache.InForce(start, Utc(2026, 11, 2), Utc(2029, 1, 1)), "the end alone changed");
        }
    }
}
