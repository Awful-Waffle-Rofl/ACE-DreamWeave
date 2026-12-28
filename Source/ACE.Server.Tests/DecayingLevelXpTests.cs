using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using ACE.DatLoader;

using ACE.Server.Entity;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>EnlightenmentXpCurve.DecayingLevelXp on a synthetic chart (no dats). Expectations are computed independently here.</summary>
    [TestClass]
    public class DecayingLevelXpTests
    {
        // totals[n] = 1000 * (1 + 2 + ... + n), so delta(n, n+1) = 1000 * (n + 1).
        private static readonly IReadOnlyList<ulong> Chart = Build(400);

        private static IReadOnlyList<ulong> Build(int maxLevel)
        {
            var t = new ulong[maxLevel + 1];
            for (var i = 1; i <= maxLevel; i++)
                t[i] = t[i - 1] + (ulong)(1000 * i);
            return t;
        }

        private static long Delta(int level) => (long)(Chart[level + 1] - Chart[level]);

        [TestMethod]
        public void AtOrBelowAnchor_PaysTheFullLevel()
        {
            foreach (var level in new[] { 1, 50, 299, 300 })
                Assert.AreEqual(Delta(level), EnlightenmentXpCurve.DecayingLevelXp(Chart, level, 300, 1.008307, 0), $"level {level}");
        }

        [TestMethod]
        public void AboveAnchor_IsAnchorCostTimesGrowthToTheDistance()
        {
            foreach (var level in new[] { 301, 310, 350, 399 })
            {
                var expected = (long)System.Math.Round(Delta(300) * System.Math.Pow(1.008307, level - 300));
                Assert.AreEqual(expected, EnlightenmentXpCurve.DecayingLevelXp(Chart, level, 300, 1.008307, 0), $"level {level}");
            }
            // Hand value: delta(300) = 301 * 1000 = 301000; one level up at growth 1.5 is 451500.
            Assert.AreEqual(451500L, EnlightenmentXpCurve.DecayingLevelXp(Chart, 301, 300, 1.5, 0));
        }

        [TestMethod]
        public void Max_CapsWhenPositive_AndZeroOrNegativeMeansUncapped()
        {
            Assert.AreEqual(1234L, EnlightenmentXpCurve.DecayingLevelXp(Chart, 350, 300, 1.008307, 1234));
            Assert.AreEqual(1234L, EnlightenmentXpCurve.DecayingLevelXp(Chart, 10, 300, 1.008307, 1234), "cap applies below the anchor too");
            var uncapped = EnlightenmentXpCurve.DecayingLevelXp(Chart, 350, 300, 1.008307, 0);
            Assert.AreEqual(uncapped, EnlightenmentXpCurve.DecayingLevelXp(Chart, 350, 300, 1.008307, -5));
            Assert.AreEqual(uncapped, EnlightenmentXpCurve.DecayingLevelXp(Chart, 350, 300, 1.008307, long.MaxValue));
        }

        [TestMethod]
        public void GrowthOfOne_IsTheFlatAnchorCost()
        {
            foreach (var level in new[] { 301, 350, 399 })
                Assert.AreEqual(Delta(300), EnlightenmentXpCurve.DecayingLevelXp(Chart, level, 300, 1.0, 0));
        }

        [TestMethod]
        public void InvalidInputs_ReturnZero()
        {
            Assert.AreEqual(0L, EnlightenmentXpCurve.DecayingLevelXp(Chart, 350, 0, 1.008307, 0));
            Assert.AreEqual(0L, EnlightenmentXpCurve.DecayingLevelXp(Chart, 350, -1, 1.008307, 0));
            Assert.AreEqual(0L, EnlightenmentXpCurve.DecayingLevelXp(Chart, 350, 300, 0.0, 0));
            Assert.AreEqual(0L, EnlightenmentXpCurve.DecayingLevelXp(Chart, 350, 300, -1.2, 0));
            Assert.AreEqual(0L, EnlightenmentXpCurve.DecayingLevelXp(Chart, 350, 300, double.NaN, 0));
            Assert.AreEqual(0L, EnlightenmentXpCurve.DecayingLevelXp(Chart, 350, 300, double.PositiveInfinity, 0));
        }

        [TestMethod]
        public void HugeExponent_ClampsInsteadOfWrapping()
        {
            var v = EnlightenmentXpCurve.DecayingLevelXp(Chart, 399, 300, 1e300, 0);
            Assert.AreEqual(long.MaxValue / 2, v);
            Assert.AreEqual(777L, EnlightenmentXpCurve.DecayingLevelXp(Chart, 399, 300, 1e300, 777), "a cap still applies to the clamp");
        }

        /// <summary>
        /// The REAL extended chart (client dat). 4,922,035,298 is XPBetween(300, 301) read from the dat by a separate dump program, not by
        /// the code under test. Skipped (Inconclusive) without a client dat: set ACE_DAT_PATH.
        /// </summary>
        [TestMethod]
        [TestCategory("RequiresDatFiles")]
        public void RealChart_AnchorPinAndGrowth()
        {
            RequireDats();

            var chart = EnlightenmentXpCurve.ExtendedTotals;
            const long anchorCost = 4_922_035_298L;

            Assert.AreEqual(anchorCost, EnlightenmentXpCurve.DecayingLevelXp(chart, 300, 300, 1.008307, 0));
            Assert.AreEqual(anchorCost, (long)EnlightenmentXpCurve.GetXPBetweenLevels(chart, 300, 301));

            // Literal goldens (independent of the formula in this test).
            Assert.AreEqual(58_881_570_960L, EnlightenmentXpCurve.DecayingLevelXp(chart, 600, 300, 1.008307, 0), "L600 golden");
            Assert.AreEqual(63_955_862_528_711L, EnlightenmentXpCurve.DecayingLevelXp(chart, 1445, 300, 1.008307, 0), "L1445 golden");

            foreach (var level in new[] { 400, 600, 1000, 1445 })
            {
                var expected = (long)Math.Round(anchorCost * Math.Pow(1.008307, level - 300));
                var actual = EnlightenmentXpCurve.DecayingLevelXp(chart, level, 300, 1.008307, 0);
                Assert.AreEqual(expected, actual, $"level {level}");
                Console.WriteLine($"DECAYING L{level} reward={actual} levelCost={EnlightenmentXpCurve.GetXPBetweenLevels(chart, level, level + 1)}");
            }

            // Below the anchor a player always gets exactly their next level.
            Assert.AreEqual((long)EnlightenmentXpCurve.GetXPBetweenLevels(chart, 200, 201), EnlightenmentXpCurve.DecayingLevelXp(chart, 200, 300, 1.008307, 0));
        }

        private static readonly object initLock = new object();
        private static bool initialized;
        private static string skipReason;

        internal static void RequireDats()
        {
            lock (initLock)
            {
                if (!initialized)
                {
                    initialized = true;
                    skipReason = InitializeDats();
                }
            }

            if (skipReason != null)
                Assert.Inconclusive(skipReason);
        }

        private static string InitializeDats()
        {
            if (DatManager.PortalDat != null)
                return null;

            var candidates = new List<string>();
            var fromEnv = Environment.GetEnvironmentVariable("ACE_DAT_PATH");
            if (!string.IsNullOrWhiteSpace(fromEnv))
                candidates.Add(fromEnv);

            var datDir = candidates.FirstOrDefault(c => File.Exists(Path.Combine(c, "client_portal.dat")));
            if (datDir == null)
                return "Skipped: client_portal.dat not found. Set ACE_DAT_PATH to a directory containing the client .dat files.";

            try
            {
                System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
                DatManager.Initialize(datDir, true, false);
            }
            catch (Exception ex)
            {
                return $"Skipped: DatManager.Initialize({datDir}) failed: {ex.Message}";
            }

            return DatManager.PortalDat == null ? "Skipped: DatManager.Initialize did not produce a PortalDat." : null;
        }
    }
}
