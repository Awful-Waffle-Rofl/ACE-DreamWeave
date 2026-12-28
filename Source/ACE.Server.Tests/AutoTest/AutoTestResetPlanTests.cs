using System.Collections.Generic;
using System.Linq;

using ACE.Server.AutoTest;
using ACE.Server.QuestTracker;
using ACE.Server.Tests.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.AutoTest
{
    [TestClass]
    public class AutoTestResetPlanTests
    {
        /// <summary>
        /// Steps: a (stamp, latchable), b (hasItem, latchable), c (OPTIONAL stamp: latchable and markable), d (kill detector).
        /// resetOn R_G. complete stamp G_Done.
        /// </summary>
        private static QuestGuide G() => Guide("G", new[]
        {
            Step("a", Stamp("A_Stamp")),
            Step("b", Item(100)),
            Side("c", Stamp("C_Stamp")),
            Step("d", KillDet(3, 500)),
        }, complete: Stamp("G_Done"), resetOn: "R_G");

        private static QuestGuide H() => Guide("H", new[] { Step("x", Stamp("X_Stamp")) }, complete: Stamp("H_Done"));

        [TestMethod]
        public void RowsFor_IsExactlyTheFiveSets_AndNothingElse()
        {
            var g = G();

            // Built by hand from the naming rules, not from the guide's own sets.
            var expected = new HashSet<string>(System.StringComparer.OrdinalIgnoreCase)
            {
                // referenced
                "A_Stamp", "C_Stamp", "G_Done", "R_G",
                // detector (the kill step)
                "QuestTracker:G:d",
                // mark (the optional step)
                "QuestTracker:G:c:mark",
                // latch (every latchable step: no detector leaf, not manual)
                "QuestTracker:G:a", "QuestTracker:G:b", "QuestTracker:G:c",
                // completion
                "QuestTracker:G",
            };

            var rows = AutoTestResetPlan.RowsFor(g);

            Assert.IsTrue(expected.SetEquals(rows), "plan: " + string.Join(", ", rows.OrderBy(r => r)) + " | expected: " + string.Join(", ", expected.OrderBy(r => r)));
            Assert.AreEqual(rows.Count, rows.Distinct(System.StringComparer.OrdinalIgnoreCase).Count(), "no row listed twice");
        }

        [TestMethod]
        public void RowsFor_NeverNamesARowOutsideTheGuide()
        {
            var rows = AutoTestResetPlan.RowsFor(G());

            foreach (var outside in new[] { "ClassAbility_Foo", "QuestTracker:Other", "QuestTracker:Other:step", "H_Done", "X_Stamp", "A_Stamp2" })
                Assert.IsFalse(rows.Contains(outside, System.StringComparer.OrdinalIgnoreCase), outside);
        }

        [TestMethod]
        public void RowsFor_SeveralGuides_IsTheUnion()
        {
            var rows = AutoTestResetPlan.RowsFor(new[] { G(), H() });

            Assert.IsTrue(rows.Contains("X_Stamp"));
            Assert.IsTrue(rows.Contains("QuestTracker:H"));
            Assert.IsTrue(rows.Contains("A_Stamp"));
            Assert.AreEqual(rows.Count, rows.Distinct(System.StringComparer.OrdinalIgnoreCase).Count());
        }

        [TestMethod]
        public void RowsFor_BoundGuideRowsAreIncluded_ButNotItsCompletionRow()
        {
            var wrapper = G();
            var bound = Guide("W/s", new[] { Step("k", KillDet(1, 9)) }, complete: Stamp("W_Done"));

            var rows = AutoTestResetPlan.RowsFor(wrapper, new[] { bound });

            Assert.IsTrue(rows.Contains("QuestTracker:W/s:k"));
            Assert.IsFalse(rows.Contains("QuestTracker:W/s"), "a bound guide's completion row is never written");
        }

        /// <summary>
        /// The effect on a character: a registry holding the guide's rows plus a row outside it. Erasing exactly the plan leaves the
        /// outside row, which is the property that rules out EraseAll.
        /// </summary>
        [TestMethod]
        public void ErasingThePlan_LeavesARowOutsideTheGuide()
        {
            var registry = new HashSet<string>(AutoTestResetPlan.RowsFor(G()), System.StringComparer.OrdinalIgnoreCase)
            {
                "ClassAbility_Foo",
                "QuestTracker:H",
            };

            foreach (var row in AutoTestResetPlan.RowsFor(G()))
                registry.Remove(row);

            CollectionAssert.AreEquivalent(new[] { "ClassAbility_Foo", "QuestTracker:H" }, registry.ToArray());
        }

        [TestMethod]
        public void Resolve_NamedAndAll_AndUnknown()
        {
            var catalog = new[] { G(), H() };
            QuestGuide find(string id) => catalog.FirstOrDefault(g => g.Id.Equals(id, System.StringComparison.OrdinalIgnoreCase));

            var one = AutoTestResetPlan.Resolve(false, new[] { "h" }, catalog, find, out var unknown);
            Assert.AreEqual(1, one.Count);
            Assert.AreEqual(0, unknown.Count);

            var all = AutoTestResetPlan.Resolve(true, new string[0], catalog, find, out unknown);
            Assert.AreEqual(2, all.Count);

            AutoTestResetPlan.Resolve(false, new[] { "G", "Nope" }, catalog, find, out unknown);
            CollectionAssert.AreEqual(new[] { "Nope" }, unknown);

            var dup = AutoTestResetPlan.Resolve(false, new[] { "G", "g" }, catalog, find, out _);
            Assert.AreEqual(1, dup.Count, "the same guide named twice is planned once");
        }

        // ---- the teardown sequence, by recorded call order --------------------------------------------------------------------

        private static (int Erased, List<string> Log) RunReset(IEnumerable<string> rows, bool hasPrimary, ISet<string> held)
        {
            var log = new List<string>();
            var erased = AutoTestResetPlan.Run(rows, () => hasPrimary, () => log.Add("untrack"), r => held.Contains(r), r => log.Add("erase:" + r), () => log.Add("resync"));
            return (erased, log);
        }

        [TestMethod]
        public void Run_UntracksFirst_ThenErasesHeldRows_ThenResyncs()
        {
            var (erased, log) = RunReset(new[] { "a", "b", "c" }, true, new HashSet<string> { "a", "c" });

            CollectionAssert.AreEqual(new[] { "untrack", "erase:a", "erase:c", "resync" }, log);
            Assert.AreEqual(2, erased);
        }

        [TestMethod]
        public void Run_WithNoTrackedGuide_SkipsTheUntrack_ButStillResyncs()
        {
            var (erased, log) = RunReset(new[] { "a" }, false, new HashSet<string> { "a" });

            CollectionAssert.AreEqual(new[] { "erase:a", "resync" }, log);
            Assert.AreEqual(1, erased);
        }

        [TestMethod]
        public void Run_TouchesOnlyTheNamedRows()
        {
            var (_, log) = RunReset(new[] { "a" }, false, new HashSet<string> { "a", "ClassAbility_Foo" });

            CollectionAssert.DoesNotContain(log, "erase:ClassAbility_Foo");
        }
    }
}
