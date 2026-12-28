using System;
using System.Linq;
using System.Text.Json.Nodes;

using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>Parse, lint and binding of the step field <c>parts</c>: one entry per child of the step's <c>done.allOf</c>, in the same order.</summary>
    [TestClass]
    public class QuestGuidePartsParseTests
    {
        private const string Text = """
        {
          "version": 1, "id": "PartsGuide", "title": "Parts Guide", "tier": "A",
          "level": { "min": 1 },
          "steps": [
            { "id": "pages", "text": "Gather the pages, in any order.",
              "done": { "allOf": [ { "stamp": "Page1" }, { "hasItem": 31721, "count": 1 } ] },
              "parts": [
                { "id": "mine", "text": "Take page 1.", "pin": { "wcid": 31754 } },
                { "id": "vendor", "text": "Buy page 2.", "npc": 31731, "via": [ { "wcid": 7 } ] } ] },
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

        private static JsonObject Step0(Action<JsonNode> edit) => Mutate(o => edit(o["steps"][0]));

        private static JsonNode Json(string s) => JsonNode.Parse(s);

        private static QuestGuideCatalog.ParseResult Lint(JsonObject o) => QuestGuideCatalog.ParseAndLint(o.ToJsonString(), "PartsGuide.json");

        /// <summary>The file is dropped with exactly ONE finding, so a broken rule is reported once and nothing else fires with it.</summary>
        private static void AssertOneFinding(JsonObject o, string fragment)
        {
            var r = Lint(o);
            Assert.IsNull(r.Guide, $"expected '{fragment}' to drop the file");
            Assert.AreEqual(1, r.Diagnostics.Count, string.Join(" | ", r.Diagnostics));
            StringAssert.Contains(r.Diagnostics[0], fragment);
        }

        private static void AssertLints(JsonObject o)
        {
            var r = Lint(o);
            Assert.IsNotNull(r.Guide, string.Join(" | ", r.Diagnostics));
        }

        /// <summary>A parts step of <paramref name="n"/> stamp parts.</summary>
        private static JsonObject Sized(int n) => Step0(s =>
        {
            s["done"] = new JsonObject { ["allOf"] = new JsonArray(Enumerable.Range(0, n).Select(i => Json($$"""{"stamp":"S{{i}}"}""")).ToArray()) };
            s["parts"] = new JsonArray(Enumerable.Range(0, n).Select(i => Json($$"""{"id":"p{{i}}","text":"Part {{i}}."}""")).ToArray());
        });

        [TestMethod]
        public void GoodFile_Lints_AndReadsEveryPartField()
        {
            var r = Lint(Good());
            Assert.IsNotNull(r.Guide, string.Join(" | ", r.Diagnostics));

            var parts = r.Guide.Steps[0].Parts;
            Assert.AreEqual(2, parts.Count);
            Assert.AreEqual("mine", parts[0].Id);
            Assert.AreEqual("Take page 1.", parts[0].Text);
            Assert.AreEqual(new ByWcidLocation(31754), parts[0].Pin);
            Assert.IsNull(parts[0].Npc);
            Assert.AreEqual(31731, parts[1].Npc);
            Assert.AreEqual(new ByWcidLocation(7), parts[1].Via.Single());
            Assert.IsNull(r.Guide.Steps[1].Parts, "a step without parts has none");
            CollectionAssert.AreEquivalent(new[] { 31754, 31731, 7 }, r.Guide.PartWcids().ToArray());
        }

        [TestMethod]
        public void Parse_PartWithAnUnknownKey_IsRefused()
            => AssertOneFinding(Step0(s => s["parts"][0]["done"] = Json("""{"stamp":"X"}""")), "unknown key 'done'");

        [TestMethod]
        public void Parse_PartWithoutText_IsRefused()
            => AssertOneFinding(Step0(s => s["parts"][0].AsObject().Remove("text")), "$.steps[0].parts[0].text is required");

        [TestMethod]
        public void Parse_PartsThatAreNotObjects_AreRefused()
            => AssertOneFinding(Step0(s => s["parts"] = Json("""["a","b"]""")), "$.steps[0].parts[0] must be an object");

        [TestMethod]
        public void Lint_PartsNeedAnAllOf()
            => AssertOneFinding(Step0(s => s["done"] = Json("""{"anyOf":[{"stamp":"A"},{"stamp":"B"}]}""")), "$.steps[0].parts needs done to be an allOf");

        [TestMethod]
        public void Lint_PartCountMustMatchTheChildren()
            => AssertOneFinding(Step0(s => s["done"]["allOf"].AsArray().Add(Json("""{"stamp":"Third"}"""))), "has 2 part(s) for 3 condition(s)");

        [TestMethod]
        public void Lint_OnePartIsTooFew()
            => AssertOneFinding(Sized(1), "has 1 part(s), must be 2-32");

        [TestMethod]
        public void Lint_ThirtyThreePartsAreTooMany()
            => AssertOneFinding(Sized(33), "has 33 part(s), must be 2-32");

        [DataTestMethod]
        [DataRow(2)]
        [DataRow(32)]
        public void Lint_TheEndsOfTheRangeLint(int n) => AssertLints(Sized(n));

        [DataTestMethod]
        [DataRow("""{"kill":100,"need":1}""")]
        [DataRow("""{"talk":100}""")]
        [DataRow("""{"handIn":1,"npc":2}""")]
        [DataRow("""{"manual":true}""")]
        public void Lint_NoDetectorOrManualInDone(string leaf)
            => AssertOneFinding(Step0(s => s["done"]["allOf"][0] = Json(leaf)), "allows no detector");

        [TestMethod]
        public void Lint_NoDetectorNestedInAChild()
            => AssertOneFinding(Step0(s => s["done"]["allOf"][0] = Json("""{"anyOf":[{"stamp":"A"},{"talk":100}]}""")), "allows no detector");

        [TestMethod]
        public void Lint_PartsAndGuideNeverTogether()
            => AssertOneFinding(Step0(s =>
            {
                s["pin"] = Json("""{"wcid":5}""");
                s["guide"] = Json("""{"id":"Inner","through":"x"}""");
            }), "$.steps[0].parts is not allowed beside guide");

        [TestMethod]
        public void Lint_PartIdMustMatchThePattern()
            => AssertOneFinding(Step0(s => s["parts"][0]["id"] = "a:b"), "$.steps[0].parts[0].id 'a:b' must match");

        [TestMethod]
        public void Lint_PartIdUsedTwice()
            => AssertOneFinding(Step0(s => s["parts"][1]["id"] = "MINE"), "$.steps[0].parts[1].id 'MINE' is used twice");

        [TestMethod]
        public void Lint_PartTextFollowsTheStepTextRules()
            => AssertOneFinding(Step0(s => s["parts"][1]["text"] = new string('x', 161)), "$.steps[0].parts[1].text is 161 bytes");

        [TestMethod]
        public void Lint_PartNpcMustBeAboveZero()
            => AssertOneFinding(Step0(s => s["parts"][1]["npc"] = 0), "$.steps[0].parts[1].npc must be above 0");

        [TestMethod]
        public void Lint_PartPinFollowsTheLocationRules()
            => AssertOneFinding(Step0(s => s["parts"][0]["pin"] = Json("""{"set":"nowhere","cell":1,"x":0,"y":0,"z":0}""")), "$.steps[0].parts[0].pin");

        [TestMethod]
        public void Lint_PartViaFollowsTheLocationRules()
            => AssertOneFinding(Step0(s => s["parts"][1]["via"] = Json("""[{"set":"nowhere","cell":1,"x":0,"y":0,"z":0}]""")), "$.steps[0].parts[1].via[0]");

        [TestMethod]
        public void Lint_TheStepKeepsItsOwnRules_OptionalGuidedPinAndNpcStayLegal()
            => AssertLints(Step0(s =>
            {
                s["optional"] = true;
                s["guided"] = true;
                s["npc"] = 9;
                s["pin"] = Json("""{"wcid":5}""");
            }));

        [TestMethod]
        public void Lint_ABypassablePartsStepLints()
            => AssertLints(Step0(s => s["bypassable"] = true));

        [TestMethod]
        public void Binding_APartsStepNeedsNoPinAndNoOtherGuide()
        {
            var r = Lint(Good());
            var cat = QuestGuideCatalog.FromGuides(new[] { r.Guide });
            var w = cat.WrapsOf(r.Guide).Single();

            Assert.AreSame(cat.WrapAt(r.Guide, 0), w);
            Assert.IsNull(cat.WrapAt(r.Guide, 1));
            Assert.IsTrue(w.AnyOrder);
            Assert.IsNull(w.Inner);
            Assert.AreEqual("PartsGuide", w.InnerQuestId);
            Assert.AreEqual("In any order", w.InnerTitle);
            Assert.AreEqual(1, w.ThroughIndex);
            Assert.AreEqual("PartsGuide/pages", w.Bound.Id);
            Assert.AreSame(r.Guide, w.Bound.RunOwner);
            Assert.IsTrue(w.Bound.AnyOrder);
            Assert.IsFalse(r.Guide.AnyOrder);
            CollectionAssert.AreEqual(new[] { "mine", "vendor" }, w.Bound.Steps.Select(s => s.Id).ToArray());
            Assert.AreEqual(new StampCondition("Page1", null), w.Bound.Steps[0].Done, "part i's condition is child i");
            Assert.AreEqual(new HasItemCondition(31721, 1), w.Bound.Steps[1].Done);
            Assert.AreEqual("QuestTracker:PartsGuide/pages:mine", w.Bound.LatchStamp(0));
            Assert.AreEqual(0, w.Bound.MarkStamps.Count, "a part is never markable");

            // The hook filters are built from the guides alone; a part's leaves are the step's own, so they are already in.
            Assert.IsTrue(cat.ReadsItem(31721));
            CollectionAssert.Contains(cat.GuideIdsForStamp("Page1").ToArray(), "PartsGuide");
        }
    }
}
