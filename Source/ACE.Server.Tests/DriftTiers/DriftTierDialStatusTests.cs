using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Server.DriftTiers;
using ACE.Server.Tests.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>
    /// /drifttier status shows each tier's live dials and its live hazard runs (Drift difficulty step 12): the pure dial line, the
    /// manager's status through its Dials and SiteHazardStatus seams, the live wiring, and the defense's finale hazard line.
    /// </summary>
    [TestClass]
    public class DriftTierDialStatusTests
    {
        [TestMethod]
        public void Describe_prints_every_dial_and_the_knight_only_with_a_defense()
        {
            var d = new DriftTierDials(2.0, 0.5, false, 0.35, 45, 1.5);

            Assert.AreEqual("dials: boss health x2, damage x0.5, hazards OFF (pct 0.35, every 45 s), knight health x1.5", DriftTierTunables.Describe(d, true));
            Assert.AreEqual("dials: boss health x1, damage x1, hazards on (pct 0.2, every 20 s)", DriftTierTunables.Describe(DriftTierDials.Defaults, false));
        }

        [TestMethod]
        public void Status_lists_each_tiers_dials_and_its_site_hazard_runs()
        {
            var store = DriftTierStore.Parse(new[] { ("testtier.json", DriftTierTestData.Good().ToJsonString()) });
            var asked = new List<string>();
            var m = new DriftTierManager(new DriftTierEnvironment
            {
                Now = () => new DateTime(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc),
                Dials = id => { asked.Add(id); return DriftTierDials.Defaults with { DamageMult = 3 }; },
                SiteHazardStatus = id => new[] { $"site hazard {id}/a instance 0x00000000: 1 run(s) live (#7)" },
            }, store);

            var lines = m.StatusLines();

            CollectionAssert.Contains(asked, "testtier");
            Assert.IsTrue(lines.Contains("  dials: boss health x1, damage x3, hazards on (pct 0.2, every 20 s), knight health x1"), string.Join(" | ", lines));
            Assert.IsTrue(lines.Contains("  site hazard testtier/a instance 0x00000000: 1 run(s) live (#7)"), string.Join(" | ", lines));
        }

        [TestMethod]
        public void A_throwing_seam_never_breaks_status()
        {
            var store = DriftTierStore.Parse(new[] { ("testtier.json", DriftTierTestData.Good().ToJsonString()) });
            var m = new DriftTierManager(new DriftTierEnvironment { Dials = _ => throw new InvalidOperationException("config down") }, store);

            Assert.IsTrue(m.StatusLines().Any(l => l.StartsWith("testtier")));
        }

        [TestMethod]
        public void The_live_wiring_reads_the_live_dials_the_summoners_runs_and_the_defenses_finale_runs()
        {
            var manager = PooledLootSourceText.Read("Source/ACE.Server/DriftTiers/DriftTierManager.cs");

            StringAssert.Contains(manager, "Dials = DriftTierTunables.Read,");
            StringAssert.Contains(manager, "SiteHazardStatus = id => DriftSummoner.Live.HazardRuns()");

            var runner = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/DriftTiers/DriftDefenseRunner.cs"), "public IReadOnlyList<string> StatusLines(string tierId)");

            StringAssert.Contains(runner, "finale hazard: {runs.Count} run(s) live");
        }
    }
}
