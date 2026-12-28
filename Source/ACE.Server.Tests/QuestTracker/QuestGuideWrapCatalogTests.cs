using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>Binding of wrapped steps in the catalog: the bound guide, the cross-guide findings, and the allocation-free tracked filters.</summary>
    [TestClass]
    public class QuestGuideWrapCatalogTests
    {
        private static QuestGuideStep Step(string id, QuestCondition done = null, QuestGuideInnerRef guide = null, bool optional = false)
            => new QuestGuideStep(id, id, done ?? new ManualCondition(), null, guide != null ? new ByWcidLocation(1) : null,
                null, optional, Guide: guide);

        private static QuestGuide Guide(
            string id, IReadOnlyList<QuestGuideStep> steps, int realm = 0, QuestGuideRepeat repeat = null,
            IReadOnlyDictionary<string, IReadOnlyList<ushort>> sets = null)
            => new QuestGuide(1, id, id + " title", QuestGuideTier.A, true, new QuestGuideLevel(5, null, null), new QuestGuideGiver(9, "G"),
                repeat, new List<QuestCondition> { new StampCondition("Gate", null) }, QuestGuideSpoilers.HideFuture, "http://wiki/" + id,
                new QuestGuideSource("curated", null, null, null, null, null), sets, steps, new StampCondition("Done", null), "set", realm,
                season: new QuestGuideSeason("Ev", null));

        private static QuestGuide Inner(string id = "Inner", int realm = 0) => Guide(id, new[]
        {
            Step("a", new KillCondition(new[] { 100 }, 2)),
            Step("b", new TalkCondition(new[] { 200 })),
            Step("c", new EnterCondition("room")),
            Step("d", new HasItemCondition(300, 1)),
            Step("e", new KillCondition(new[] { 101 }, 1)),
            Step("f", new TalkCondition(new[] { 201 })),
        }, realm, new QuestGuideRepeat("InnerReset", null), new Dictionary<string, IReadOnlyList<ushort>> { ["room"] = new ushort[] { 0x1234 } });

        private static QuestGuide Wrapper(string id = "W", string inner = "Inner", string through = "c")
            => Guide(id, new[]
            {
                Step("first", new StampCondition("WStamp", null)),
                Step("item", new StampCondition("Wrapped", null), new QuestGuideInnerRef(inner, through)),
            }, 0, new QuestGuideRepeat("WReset", null));

        [TestMethod]
        public void Bound_Id_IsWrapperSlashStep_AndRowsAreKeyedByTheWrapper()
        {
            var cat = QuestGuideCatalog.FromGuides(new[] { Wrapper(), Inner() });
            var w = cat.WrapAt(cat.Get("W"), 1);
            Assert.IsNotNull(w);
            Assert.AreEqual("W/item", w.Bound.Id);
            Assert.AreEqual("W/item", QuestGuideWrap.BoundId("W", "item"));
            Assert.AreEqual("QuestTracker:W/item:a", w.Bound.DetectorStamp(0));
            Assert.AreEqual("QuestTracker:W/item", w.Bound.CompletionStamp);
            Assert.IsNull(cat.WrapAt(cat.Get("W"), 0));
        }

        [TestMethod]
        public void Bound_DetectorStamp_UsesTheBoundIdAndInnerStepId()
        {
            var inner = Guide("Inner", new[] { Step("enter", new EnterCondition("room")) }, 0, null,
                new Dictionary<string, IReadOnlyList<ushort>> { ["room"] = new ushort[] { 1 } });
            var cat = QuestGuideCatalog.FromGuides(new[] { Wrapper(through: "enter"), inner });
            Assert.AreEqual("QuestTracker:W/item:enter", cat.WrapAt(cat.Get("W"), 1).Bound.DetectorStamp(0));
        }

        [TestMethod]
        public void Bound_Steps_StopAtThrough_InclusiveOfThrough()
        {
            var cat = QuestGuideCatalog.FromGuides(new[] { Wrapper(), Inner() });
            var w = cat.WrapsOf(cat.Get("W")).Single();
            CollectionAssert.AreEqual(new[] { "a", "b", "c" }, w.Bound.Steps.Select(s => s.Id).ToArray());
            Assert.AreEqual(2, w.ThroughIndex);
            Assert.AreSame(cat.Get("Inner"), w.Inner);
            Assert.AreSame(cat.Get("W"), w.Wrapper);
        }

        [TestMethod]
        public void Bound_UsesInnerSetsAndRealm_AndWrapperRepeat_AndNoGates()
        {
            var inner = Inner(realm: 2);
            var wrapper = Wrapper();
            var cat = QuestGuideCatalog.FromGuides(new[] { wrapper, inner });
            var b = cat.WrapsOf(wrapper).Single().Bound;
            Assert.AreSame(wrapper.Repeat, b.Repeat);
            Assert.AreEqual(0, b.Requires.Count);
            Assert.IsNull(b.Level.Min);
            Assert.IsNull(b.Level.Recommended);
            Assert.IsNull(b.Level.Max);
            Assert.IsFalse(b.Exclusive);
            Assert.AreEqual(2, b.Realm);
            Assert.AreSame(inner.LandblockSets, b.LandblockSets);
            Assert.AreEqual(inner.Spoilers, b.Spoilers);
            Assert.AreEqual(inner.Title, b.Title);
            Assert.AreEqual(inner.Tier, b.Tier);
            Assert.AreSame(inner.Source, b.Source);
            Assert.AreEqual(inner.WikiUrl, b.WikiUrl);
            Assert.IsNull(b.Giver);
            Assert.IsNull(b.Next);
            Assert.IsNull(b.Rewards);
            Assert.IsNull(b.Season);
            Assert.IsNull(b.UntrackOnLeave);
            Assert.IsInstanceOfType(b.Complete, typeof(ManualCondition));
        }

        [TestMethod]
        public void Bound_RowNames_AreDisjointFromTheInnerAndWrapperRows()
        {
            var inner = Inner();
            var wrapper = Wrapper();
            var cat = QuestGuideCatalog.FromGuides(new[] { wrapper, inner });
            var b = cat.WrapsOf(wrapper).Single().Bound;

            IEnumerable<string> Rows(QuestGuide g) =>
                g.DetectorStamps.Concat(g.LatchStamps).Concat(g.MarkStamps).Append(g.CompletionStamp);

            var boundRows = Rows(b).ToList();
            Assert.IsTrue(boundRows.Count > 3);
            var others = new HashSet<string>(Rows(inner).Concat(Rows(wrapper)), StringComparer.OrdinalIgnoreCase);
            // The inner/wrapper sets above have only some of their rows (marks need markable steps); also compare every step row by name.
            for (var i = 0; i < inner.Steps.Count; i++)
                others.Add(inner.MarkStamp(i));
            for (var i = 0; i < wrapper.Steps.Count; i++)
            {
                others.Add(wrapper.DetectorStamp(i));
                others.Add(wrapper.MarkStamp(i));
            }
            for (var i = 0; i < inner.Steps.Count; i++)
                others.Add(inner.DetectorStamp(i));

            foreach (var row in boundRows)
                Assert.IsFalse(others.Contains(row), $"bound row '{row}' collides");

            Assert.IsTrue(boundRows.All(r => r.StartsWith("QuestTracker:W/item")));
        }

        [TestMethod]
        public void Bound_LongestRowName_FitsTheRegistryColumn()
        {
            var id48 = new string('x', 48);
            var inner = Guide(id48, new[] { Step(id48 + "", new KillCondition(new[] { 1 }, 1), optional: true) });
            // inner step id is 48 chars; the wrapper id and step id are 48 each.
            var wrapper = Guide(new string('w', 48), new[] { Step(new string('s', 48), null, new QuestGuideInnerRef(id48, id48)) });
            var cat = QuestGuideCatalog.FromGuides(new[] { wrapper, inner });
            var b = cat.WrapsOf(wrapper).Single().Bound;
            Assert.AreEqual(164, b.MarkStamp(0).Length);
            Assert.IsTrue(b.MarkStamp(0).Length <= 255);
        }

        private static QuestGuide Loaded(string id, params QuestGuideStep[] steps) => Guide(id, steps);

        private static IReadOnlyList<string> Findings(params QuestGuide[] guides)
            => QuestGuideCatalog.WrappedGuideFindings(guides.Select(g => (g, g.Id + ".json")).ToList());

        [TestMethod]
        public void WrappedGuideFindings_EachBrokenLinkIsOneFinding()
        {
            var inner = Inner();

            // 1. target not loaded
            var f = Findings(Wrapper(inner: "Missing"));
            Assert.AreEqual(1, f.Count, string.Join(" | ", f));
            StringAssert.Contains(f[0], "not a loaded guide");

            // 2. id not case-exact
            f = Findings(Wrapper(inner: "inner"), inner);
            Assert.AreEqual(1, f.Count, string.Join(" | ", f));
            StringAssert.Contains(f[0], "case-exactly");

            // 3. through is not a step of the target (and case-exact)
            f = Findings(Wrapper(through: "nope"), inner);
            Assert.AreEqual(1, f.Count, string.Join(" | ", f));
            StringAssert.Contains(f[0], "not a step id");
            f = Findings(Wrapper(through: "C"), inner);
            Assert.AreEqual(1, f.Count, string.Join(" | ", f));

            // 4. the target itself wraps (depth 1)
            var deep = Loaded("Inner", Step("a"), Step("w", null, new QuestGuideInnerRef("Third", "x")));
            var third = Loaded("Third", Step("x"));
            f = Findings(Wrapper(through: "a"), deep, third);
            Assert.AreEqual(1, f.Count, string.Join(" | ", f));
            StringAssert.Contains(f[0], "wrapped step");
            Assert.AreEqual(0, QuestGuideCatalog.FromGuides(new[] { Wrapper(through: "a"), deep, third }).WrapsOf(Wrapper(through: "a")).Count);
        }

        [TestMethod]
        public void WrappedGuideFindings_SameInnerUnderTwoWrappers_IsClean()
        {
            var f = Findings(Wrapper("W1"), Wrapper("W2"), Inner());
            Assert.AreEqual(0, f.Count, string.Join(" | ", f));
            var cat = QuestGuideCatalog.FromGuides(new[] { Wrapper("W1"), Wrapper("W2"), Inner() });
            Assert.AreEqual("W1/item", cat.WrapsOf(cat.Get("W1")).Single().Bound.Id);
            Assert.AreEqual("W2/item", cat.WrapsOf(cat.Get("W2")).Single().Bound.Id);
        }

        [TestMethod]
        public void Load_BadLink_KeepsTheWrapperLoaded_ReportsOneDiagnostic_AndBindsNothing()
        {
            var dir = Path.Combine(Path.GetTempPath(), "wrapcat-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);

            try
            {
                File.WriteAllText(Path.Combine(dir, "WrapGuide.json"), """
                {
                  "version": 1, "id": "WrapGuide", "title": "Wrap Guide", "tier": "A",
                  "level": { "min": 1 },
                  "steps": [
                    { "id": "inner", "text": "Do the inner quest.", "done": { "stamp": "InnerDone" },
                      "pin": { "wcid": 5 }, "guide": { "id": "NoSuchGuide", "through": "loot" } }
                  ],
                  "complete": { "stamp": "BossDead" }
                }
                """);

                var cat = QuestGuideCatalog.Load(dir);
                Assert.AreEqual(0, cat.DroppedFiles, string.Join(" | ", cat.Diagnostics));
                var g = cat.Get("WrapGuide");
                Assert.IsNotNull(g);
                Assert.AreEqual(0, cat.WrapsOf(g).Count);
                Assert.IsNull(cat.WrapAt(g, 0));
                Assert.AreEqual(1, cat.Diagnostics.Count, string.Join(" | ", cat.Diagnostics));
                StringAssert.Contains(cat.Diagnostics[0], "NoSuchGuide");
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }

        [TestMethod]
        public void TrackedFilters_SeeTheBoundGuidesKillTalkEnterLatchStampAndItem()
        {
            // through = c: steps a (kill 100), b (talk 200), c (enter). d (item 300, latch) is past the cut-off.
            var wrapper = Guide("W", new[] { Step("first"), Step("item", null, new QuestGuideInnerRef("Inner", "c")) }, 0, null);
            var inner = Inner();
            var cat = QuestGuideCatalog.FromGuides(new[] { wrapper, inner });

            Assert.IsTrue(cat.TrackedWatchesKill(wrapper, 100));
            Assert.IsFalse(cat.TrackedWatchesKill(wrapper, 999));
            Assert.IsTrue(cat.TrackedWatchesKill(inner, 101));
            Assert.IsFalse(cat.TrackedWatchesKill(wrapper, 101)); // step e is past the cut-off
            Assert.IsFalse(cat.TrackedWatchesTalk(wrapper, 201)); // step f is past the cut-off
            Assert.IsTrue(cat.TrackedWatchesTalk(wrapper, 200));
            Assert.IsFalse(cat.TrackedWatchesTalk(wrapper, 100));
            Assert.IsTrue(cat.TrackedHasEnterSteps(wrapper));
            Assert.IsFalse(wrapper.EnterSteps.Count > 0);
            Assert.IsTrue(cat.TrackedWatchesStamp(wrapper, "QuestTracker:W/item:a"));
            Assert.IsFalse(cat.TrackedWatchesStamp(wrapper, "QuestTracker:Inner:a"));
            // step d (past the cut-off): its item and latch row are not seen
            Assert.IsFalse(cat.TrackedReadsItem(wrapper, 300));
            Assert.IsFalse(cat.TrackedWatchesStamp(wrapper, "QuestTracker:W/item:d"));
            Assert.IsFalse(cat.TrackedHasLatches(wrapper));
            Assert.IsFalse(cat.TrackedReadsAnyItem(wrapper));

            // through = d: the item and the latch appear
            var wrapper2 = Guide("W2", new[] { Step("item", null, new QuestGuideInnerRef("Inner", "d")) }, 0, null);
            var cat2 = QuestGuideCatalog.FromGuides(new[] { wrapper2, inner });
            Assert.IsTrue(cat2.TrackedReadsItem(wrapper2, 300));
            Assert.IsTrue(cat2.TrackedReadsAnyItem(wrapper2));
            Assert.IsTrue(cat2.TrackedHasLatches(wrapper2));
            Assert.IsTrue(cat2.TrackedWatchesStamp(wrapper2, "QuestTracker:W2/item:d"));

            // a guide with no wraps answers from itself
            Assert.IsTrue(cat.TrackedWatchesKill(inner, 100));
            Assert.AreEqual(0, cat.WrapsOf(inner).Count);
        }
    }
}
