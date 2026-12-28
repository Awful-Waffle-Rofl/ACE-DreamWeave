using System;
using System.Linq;
using System.Text.Json.Nodes;

using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>Parse, lint and index rules of the server-side detector kinds: kill, enter, handIn, allSteps, and the guide field realm.</summary>
    [TestClass]
    public class QuestGuideDetectorLintTests
    {
        private const string Text = """
        {
          "version": 1, "id": "DetGuide", "title": "Detector Guide", "tier": "A",
          "level": { "min": 1 },
          "realm": 1,
          "landblockSets": { "dungeon": ["0x1234", "0x1235"] },
          "steps": [
            { "id": "enter", "text": "Go in.", "done": { "enter": "dungeon" } },
            { "id": "kill", "text": "Kill some.", "done": { "kill": [100, 101], "need": 3 } },
            { "id": "turnin", "text": "Hand it in.", "done": { "handIn": 200, "npc": [300, 301] } }
          ],
          "complete": { "allSteps": true }
        }
        """;

        private static JsonObject Good() => JsonNode.Parse(Text) as JsonObject;

        private static JsonObject Mutate(Action<JsonObject> edit)
        {
            var o = Good();
            edit(o);
            return o;
        }

        private static QuestGuideCatalog.ParseResult Lint(JsonObject o) => QuestGuideCatalog.ParseAndLint(o.ToJsonString(), "DetGuide.json");

        private static void AssertRefused(JsonObject o, string fragment)
        {
            var r = Lint(o);
            Assert.IsNull(r.Guide, $"expected '{fragment}' to drop the file");
            Assert.IsTrue(r.Diagnostics.Any(d => d.Contains(fragment)), $"no finding contains '{fragment}': {string.Join(" | ", r.Diagnostics)}");
        }

        [TestMethod]
        public void GoodFile_ParsesEveryDetectorKind()
        {
            var r = Lint(Good());

            Assert.IsNotNull(r.Guide, string.Join(" | ", r.Diagnostics));
            var g = r.Guide;

            Assert.AreEqual(1, g.Realm);
            Assert.AreEqual(new EnterCondition("dungeon"), g.Steps[0].Done);

            var kill = (KillCondition)g.Steps[1].Done;
            CollectionAssert.AreEqual(new[] { 100, 101 }, kill.Wcids.ToArray());
            Assert.AreEqual(3, kill.Need);

            var handIn = (HandInCondition)g.Steps[2].Done;
            CollectionAssert.AreEqual(new[] { 200 }, handIn.Wcids.ToArray(), "a single wcid reads as a one-item list");
            CollectionAssert.AreEqual(new[] { 300, 301 }, handIn.Npcs.ToArray());

            Assert.IsInstanceOfType<AllStepsCondition>(g.Complete);
        }

        [TestMethod]
        public void Realm_DefaultsToRetail_AndIsRangeChecked()
        {
            Assert.AreEqual(0, Lint(Mutate(o => o.Remove("realm"))).Guide.Realm);
            Assert.AreEqual(0x7FFF, Lint(Mutate(o => o["realm"] = 0x7FFF)).Guide.Realm);
            AssertRefused(Mutate(o => o["realm"] = 0x8000), "$.realm");
            AssertRefused(Mutate(o => o["realm"] = -1), "$.realm");
        }

        [TestMethod]
        public void KillRules()
        {
            AssertRefused(Mutate(o => o["steps"][1]["done"]["need"] = 0), "need");
            AssertRefused(Mutate(o => o["steps"][1]["done"]["kill"] = new JsonArray()), "at least one wcid");
            AssertRefused(Mutate(o => o["steps"][1]["done"]["kill"] = 0), "above 0");
            AssertRefused(Mutate(o => o["steps"][1]["done"]["kill"] = new JsonArray(100, -5)), "above 0");
            AssertRefused(Mutate(o => o["steps"][1]["done"] = JsonNode.Parse("""{ "kill": 100 }""")), "is not one of");
        }

        [TestMethod]
        public void EnterRules()
        {
            AssertRefused(Mutate(o => o["steps"][0]["done"]["enter"] = "nowhere"), "not a key of landblockSets");
            AssertRefused(Mutate(o => o["steps"][0]["done"]["enter"] = "bad name"), "enter");
        }

        [TestMethod]
        public void HandInRules()
        {
            AssertRefused(Mutate(o => o["steps"][2]["done"]["npc"] = new JsonArray()), "at least one wcid");
            AssertRefused(Mutate(o => o["steps"][2]["done"]["handIn"] = 0), "above 0");
            AssertRefused(Mutate(o => o["steps"][2]["done"] = JsonNode.Parse("""{ "handIn": 200 }""")), "is not one of");
        }

        [TestMethod]
        public void Detectors_AreOnlyAllowedInStepDone()
        {
            AssertRefused(Mutate(o => o["complete"] = JsonNode.Parse("""{ "kill": 100, "need": 1 }""")), "only allowed in steps[].done");
            AssertRefused(Mutate(o => o["requires"] = JsonNode.Parse("""[ { "enter": "dungeon" } ]""")), "only allowed in steps[].done");
        }

        [TestMethod]
        public void AtMostOneDetectorPerStep()
        {
            AssertRefused(Mutate(o => o["steps"][1]["done"] = JsonNode.Parse("""{ "allOf": [ { "kill": 100, "need": 1 }, { "enter": "dungeon" } ] }""")), "at most one per step");
        }

        [TestMethod]
        public void ADetectorMayNestInsideAllOfAndAnyOf_WithAStamp()
        {
            var r = Lint(Mutate(o => o["steps"][1]["done"] = JsonNode.Parse("""{ "anyOf": [ { "kill": 100, "need": 2 }, { "stamp": "Shortcut" } ] }""")));

            Assert.IsNotNull(r.Guide, string.Join(" | ", r.Diagnostics));
            Assert.IsTrue(r.Guide.KillSteps.ContainsKey(100));
        }

        [TestMethod]
        public void AuthoredStampNames_MayNotUseTheReservedPrefix()
        {
            AssertRefused(Mutate(o => o["steps"][0]["done"] = JsonNode.Parse("""{ "stamp": "QuestTracker:DetGuide:enter" }""")), "reserved");
            AssertRefused(Mutate(o => o["steps"][0]["done"] = JsonNode.Parse("""{ "stampCount": "questtracker:x:y", "need": 2 }""")), "reserved");
            AssertRefused(Mutate(o => o["repeat"] = JsonNode.Parse("""{ "resetOn": "QuestTracker:a:b" }""")), "reserved");
        }

        [TestMethod]
        public void AllSteps_OnlyAsTheWholeCompleteCondition()
        {
            AssertRefused(Mutate(o => o["complete"] = JsonNode.Parse("""{ "allOf": [ { "allSteps": true }, { "stamp": "X" } ] }""")), "allSteps is only allowed");
            AssertRefused(Mutate(o => o["steps"][0]["done"] = JsonNode.Parse("""{ "allSteps": true }""")), "allSteps is only allowed");
            AssertRefused(Mutate(o => o["requires"] = JsonNode.Parse("""[ { "allSteps": true } ]""")), "allSteps is only allowed");
            AssertRefused(Mutate(o => o["complete"] = JsonNode.Parse("""{ "allSteps": false }""")), "must be true");
        }

        [TestMethod]
        public void AllSteps_TheLastRequiredStepMustNotBeManual()
        {
            AssertRefused(Mutate(o => o["steps"][2]["done"] = JsonNode.Parse("""{ "manual": true }""")), "last required step and is manual");

            // an optional manual step after the last required one does not count
            var ok = Lint(Mutate(o =>
            {
                var steps = (JsonArray)o["steps"];
                steps.Add(JsonNode.Parse("""{ "id": "extra", "text": "Optional wrap-up.", "done": { "manual": true }, "optional": true }"""));
            }));
            Assert.IsNotNull(ok.Guide, string.Join(" | ", ok.Diagnostics));
        }

        [TestMethod]
        public void AllSteps_NeedsARequiredStep()
        {
            AssertRefused(Mutate(o =>
            {
                foreach (var s in (JsonArray)o["steps"])
                    s["optional"] = true;
            }), "at least one required");
        }

        // ------------------------------------------------------------------ the guide's derived indexes

        [TestMethod]
        public void DetectorStamp_IsBuiltFromTheGuideAndStepIds()
        {
            var g = Lint(Good()).Guide;

            Assert.AreEqual("QuestTracker:DetGuide:enter", g.DetectorStamp(0));
            Assert.AreEqual("QuestTracker:DetGuide:kill", g.DetectorStamp(1));
            Assert.AreSame(g.DetectorStamp(1), g.DetectorStamp(1), "built once per guide, so Evaluate allocates no name per step");
            CollectionAssert.AreEquivalent(new[] { "QuestTracker:DetGuide:enter", "QuestTracker:DetGuide:kill", "QuestTracker:DetGuide:turnin" }, g.DetectorStamps.ToArray());
        }

        [TestMethod]
        public void DerivedNames_AreWatched_ButNeverReferenced()
        {
            var g = Lint(Good()).Guide;

            Assert.AreEqual(0, g.ReferencedStamps.Count, "a derived name in ReferencedStamps would fail the CI quest-registry lint");
            Assert.IsTrue(g.WatchesStamp("QuestTracker:DetGuide:kill"));
            Assert.IsTrue(g.WatchesStamp("questtracker:detguide:KILL"), "case-insensitive, like the registry");
            Assert.IsFalse(g.WatchesStamp("QuestTracker:DetGuide:other"));
        }

        [TestMethod]
        public void WatchesStamp_StillCoversAnAuthoredStamp()
        {
            var g = Guide("W", new[] { Step("a", Stamp("Authored")), Step("b", KillDet(2, 5)) });

            Assert.IsTrue(g.WatchesStamp("Authored"));
            Assert.IsTrue(g.WatchesStamp("QuestTracker:W:b"));
            Assert.IsTrue(g.ReferencedStamps.Contains("Authored"));
            Assert.IsFalse(g.ReferencedStamps.Any(s => s.StartsWith("QuestTracker:")), "a derived row in ReferencedStamps would fail the CI quest-registry lint");
        }

        [TestMethod]
        public void Indexes_MapWcidsAndLandblocksToStepIndexes()
        {
            var g = Lint(Good()).Guide;

            CollectionAssert.AreEqual(new[] { 1 }, g.KillSteps[100].ToArray());
            CollectionAssert.AreEqual(new[] { 1 }, g.KillSteps[101].ToArray());
            CollectionAssert.AreEqual(new[] { 0 }, g.EnterSteps[0x1234].ToArray());
            CollectionAssert.AreEqual(new[] { 0 }, g.EnterSteps[0x1235].ToArray());
            CollectionAssert.AreEqual(new[] { 2 }, g.HandInSteps[200].ToArray());
        }

        [TestMethod]
        public void AllWcids_IncludesKillAndHandInWcids_ButNotTheItemHookSet()
        {
            var g = Lint(Good()).Guide;

            foreach (var wcid in new[] { 100, 101, 200, 300, 301 })
                Assert.IsTrue(g.AllWcids().Contains(wcid), $"wcid {wcid} must reach the CI wcid-exists check");

            Assert.AreEqual(0, g.ReferencedItemWcids.Count, "kill and hand-in wcids must not make every pack change dirty the feed");
        }

        [TestMethod]
        public void HasKillDetector_IsCatalogWide()
        {
            var catalog = Catalog(Lint(Good()).Guide, Guide("Other", new[] { Step("a", Manual()) }));

            Assert.IsTrue(catalog.HasKillDetector(100));
            Assert.IsTrue(catalog.HasKillDetector(101));
            Assert.IsFalse(catalog.HasKillDetector(102));
            Assert.IsFalse(catalog.HasKillDetector(uint.MaxValue));
            Assert.IsTrue(catalog.HasHandInDetector(200));
            Assert.IsFalse(catalog.HasHandInDetector(300), "the npc is not an item");
            Assert.IsFalse(QuestGuideCatalog.Empty.HasKillDetector(100));
        }
    }
}
