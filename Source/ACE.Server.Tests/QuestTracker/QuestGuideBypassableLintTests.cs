using System;
using System.Linq;
using System.Text.Json.Nodes;

using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>Parse and lint of the step field <c>bypassable</c>: only on a required step with a condition of its own.</summary>
    [TestClass]
    public class QuestGuideBypassableLintTests
    {
        private const string Text = """
        {
          "version": 1, "id": "BypGuide", "title": "Bypass Guide", "tier": "A",
          "level": { "min": 1 },
          "steps": [
            { "id": "keys", "text": "Collect the four keys.", "done": { "hasItem": 500, "count": 4 }, "bypassable": true },
            { "id": "gate", "text": "Open the gate.", "done": { "stamp": "GateOpened" } },
            { "id": "bonus", "text": "Find the bonus.", "done": { "stamp": "BonusDone" }, "optional": true },
            { "id": "walk", "text": "Walk on.", "done": { "manual": true } }
          ],
          "complete": { "stamp": "BossDead" }
        }
        """;

        private static JsonObject Good() => JsonNode.Parse(Text) as JsonObject;

        private static JsonObject Mutate(Action<JsonObject> edit)
        {
            var o = Good();
            edit(o);
            return o;
        }

        private static QuestGuideCatalog.ParseResult Lint(JsonObject o) => QuestGuideCatalog.ParseAndLint(o.ToJsonString(), "BypGuide.json");

        private static void AssertRefused(JsonObject o, string fragment)
        {
            var r = Lint(o);
            Assert.IsNull(r.Guide, $"expected '{fragment}' to drop the file");
            Assert.IsTrue(r.Diagnostics.Any(d => d.Contains(fragment)), $"no finding contains '{fragment}': {string.Join(" | ", r.Diagnostics)}");
        }

        [TestMethod]
        public void GoodFile_ParsesTheFlag_AndIndexesTheMarkableSteps()
        {
            var r = Lint(Good());

            Assert.IsNotNull(r.Guide, string.Join(" | ", r.Diagnostics));
            var g = r.Guide;

            Assert.IsTrue(g.Steps[0].Bypassable);
            Assert.IsFalse(g.Steps[1].Bypassable, "the flag defaults to false");
            Assert.IsTrue(g.IsMarkable(0), "bypassable");
            Assert.IsFalse(g.IsMarkable(1), "a plain required step");
            Assert.IsTrue(g.IsMarkable(2), "optional needs no field");
            Assert.IsFalse(g.IsMarkable(3), "a manual step is inferred, not marked");
            CollectionAssert.AreEquivalent(new[] { "QuestTracker:BypGuide:keys:mark", "QuestTracker:BypGuide:bonus:mark" }, g.MarkStamps.ToArray());
        }

        [TestMethod]
        public void AnOptionalStep_MayNotAlsoBeBypassable()
            => AssertRefused(Mutate(o => o["steps"][2]["bypassable"] = true), "$.steps[2].bypassable");

        [TestMethod]
        public void AManualStep_MayNotBeBypassable()
            => AssertRefused(Mutate(o => o["steps"][3]["bypassable"] = true), "$.steps[3].bypassable");

        [TestMethod]
        public void ABypassableStep_MayHoldADetectorOrAnyCondition()
        {
            var r = Lint(Mutate(o =>
            {
                o["landblockSets"] = JsonNode.Parse("""{ "cave": ["0x1234"] }""");
                o["steps"][1]["bypassable"] = true;
                o["steps"][1]["done"] = JsonNode.Parse("""{ "enter": "cave" }""");
            }));

            Assert.IsNotNull(r.Guide, string.Join(" | ", r.Diagnostics));
            Assert.IsTrue(r.Guide.IsMarkable(1));
        }

        [TestMethod]
        public void TheFlag_MustBeABoolean_AndAnUnknownStepKeyIsStillRefused()
        {
            Assert.IsNull(Lint(Mutate(o => o["steps"][0]["bypassable"] = "yes")).Guide);
            Assert.IsNull(Lint(Mutate(o => o["steps"][0]["bypassible"] = true)).Guide, "a typo drops the file");
        }
    }
}
