using System;
using System.Linq;
using System.Text.Json.Nodes;

using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>Parse and lint of the step field <c>guide</c> (a wrapped step): <c>{"id", "through"}</c>, both required.</summary>
    [TestClass]
    public class QuestGuideWrapParseTests
    {
        private const string Text = """
        {
          "version": 1, "id": "WrapGuide", "title": "Wrap Guide", "tier": "A",
          "level": { "min": 1 },
          "steps": [
            { "id": "inner", "text": "Do the inner quest.", "done": { "stamp": "InnerDone" },
              "pin": { "wcid": 5 }, "guide": { "id": "Inner", "through": "loot" } },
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

        private static QuestGuideCatalog.ParseResult Lint(JsonObject o) => QuestGuideCatalog.ParseAndLint(o.ToJsonString(), "WrapGuide.json");

        private static void AssertRefused(JsonObject o, string fragment)
        {
            var r = Lint(o);
            Assert.IsNull(r.Guide, $"expected '{fragment}' to drop the file");
            Assert.IsTrue(r.Diagnostics.Any(d => d.Contains(fragment)), $"no finding contains '{fragment}': {string.Join(" | ", r.Diagnostics)}");
        }

        [TestMethod]
        public void GoodFile_Lints()
        {
            var r = Lint(Good());
            Assert.IsNotNull(r.Guide, string.Join(" | ", r.Diagnostics));
        }

        [TestMethod]
        public void Parse_StepGuide_ReadsIdAndThrough()
        {
            var r = QuestGuideCatalog.Parse(Good().ToJsonString(), "WrapGuide.json");
            Assert.IsNotNull(r.Guide, string.Join(" | ", r.Diagnostics));
            Assert.AreEqual(new QuestGuideInnerRef("Inner", "loot"), r.Guide.Steps[0].Guide);
        }

        [TestMethod]
        public void Parse_StepWithoutGuide_HasNullGuide()
        {
            var r = QuestGuideCatalog.Parse(Good().ToJsonString(), "WrapGuide.json");
            Assert.IsNotNull(r.Guide, string.Join(" | ", r.Diagnostics));
            Assert.IsNull(r.Guide.Steps[1].Guide);
        }

        [TestMethod]
        public void Parse_StepGuide_UnknownKey_IsRefused()
        {
            var r = QuestGuideCatalog.Parse(Mutate(o => o["steps"][0]["guide"] = JsonNode.Parse("""{"id":"I","through":"x","depth":1}""")).ToJsonString(), "WrapGuide.json");
            Assert.IsNull(r.Guide);
            Assert.IsTrue(r.Diagnostics.Any(d => d.Contains("unknown key 'depth'")), string.Join(" | ", r.Diagnostics));
        }

        [TestMethod]
        public void Parse_StepGuide_MissingThrough_IsRefused()
        {
            var r = QuestGuideCatalog.Parse(Mutate(o => o["steps"][0]["guide"] = JsonNode.Parse("""{"id":"I"}""")).ToJsonString(), "WrapGuide.json");
            Assert.IsNull(r.Guide);
            Assert.IsTrue(r.Diagnostics.Any(d => d.Contains("$.steps[0].guide.through is required")), string.Join(" | ", r.Diagnostics));
        }

        [TestMethod]
        public void Parse_StepGuide_NotAnObject_IsRefused()
        {
            var r = QuestGuideCatalog.Parse(Mutate(o => o["steps"][0]["guide"] = "Inner").ToJsonString(), "WrapGuide.json");
            Assert.IsNull(r.Guide);
            Assert.IsTrue(r.Diagnostics.Any(d => d.Contains("$.steps[0].guide") && d.Contains("must be an object")), string.Join(" | ", r.Diagnostics));
        }

        [TestMethod]
        public void Lint_StepGuide_NamingItself_IsAFinding()
            => AssertRefused(Mutate(o => o["steps"][0]["guide"]["id"] = "WrapGuide"), "$.steps[0].guide.id");

        [TestMethod]
        public void Lint_StepGuide_BadIdOrThroughPattern_IsAFinding()
        {
            AssertRefused(Mutate(o => o["steps"][0]["guide"]["id"] = "a b"), "$.steps[0].guide.id");
            AssertRefused(Mutate(o => o["steps"][0]["guide"]["through"] = "a b"), "$.steps[0].guide.through");
        }

        [TestMethod]
        public void Lint_StepGuide_WithoutAFallbackPin_IsAFinding()
            => AssertRefused(Mutate(o => ((JsonObject)o["steps"][0]).Remove("pin")), "$.steps[0].guide");
    }
}
