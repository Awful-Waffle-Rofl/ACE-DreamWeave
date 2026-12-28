using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>Parse and lint of the guide field <c>next</c> (guide chaining): one test per rule, plus a positive control that parses.</summary>
    [TestClass]
    public class QuestGuideNextLintTests
    {
        private const string Text = """
        {
          "version": 1, "id": "NextGuide", "title": "Next Guide", "tier": "A",
          "level": { "min": 1 },
          "landblockSets": { "area": ["0x7202"], "town": ["0xA9B4"] },
          "steps": [
            { "id": "one", "text": "Do the thing.", "done": { "stamp": "ThingDone" } }
          ],
          "complete": { "stamp": "ThingDone" },
          "untrackOnLeave": "area",
          "next": { "on": "leave", "guides": [ { "id": "Other", "at": "town" }, { "id": "Third" } ] }
        }
        """;

        private static JsonObject Good() => JsonNode.Parse(Text) as JsonObject;

        private static JsonObject Mutate(Action<JsonObject> edit)
        {
            var o = Good();
            edit(o);
            return o;
        }

        private static QuestGuideCatalog.ParseResult Lint(JsonObject o) => QuestGuideCatalog.ParseAndLint(o.ToJsonString(), "NextGuide.json");

        private static void AssertRefused(JsonObject o, string fragment)
        {
            var r = Lint(o);
            Assert.IsNull(r.Guide, $"expected '{fragment}' to drop the file");
            Assert.IsTrue(r.Diagnostics.Any(d => d.Contains(fragment)), $"no finding contains '{fragment}': {string.Join(" | ", r.Diagnostics)}");
        }

        [TestMethod]
        public void GoodFile_ParsesTheNextBlock_AndTheCompletionStampName()
        {
            var r = Lint(Good());

            Assert.IsNotNull(r.Guide, string.Join(" | ", r.Diagnostics));
            var next = r.Guide.Next;

            Assert.AreEqual(QuestGuideNextOn.Leave, next.On);
            Assert.AreEqual(2, next.Guides.Count);
            Assert.AreEqual(new QuestGuideNextCandidate("Other", "town"), next.Guides[0]);
            Assert.AreEqual(new QuestGuideNextCandidate("Third", null), next.Guides[1], "at is optional");
            Assert.AreEqual("QuestTracker:NextGuide", r.Guide.CompletionStamp);
            Assert.IsFalse(r.Guide.ReferencedStamps.Contains(r.Guide.CompletionStamp), "a derived row is not an authored stamp");
        }

        [TestMethod]
        public void NoNextBlock_IsNull()
        {
            var r = Lint(Mutate(o => o.Remove("next")));

            Assert.IsNotNull(r.Guide, string.Join(" | ", r.Diagnostics));
            Assert.IsNull(r.Guide.Next, "a guide without the field has no chain");
        }

        [TestMethod]
        public void OnComplete_NeedsNoUntrackOnLeave()
        {
            var r = Lint(Mutate(o =>
            {
                o.Remove("untrackOnLeave");
                o["next"]["on"] = "complete";
            }));

            Assert.IsNotNull(r.Guide, string.Join(" | ", r.Diagnostics));
            Assert.AreEqual(QuestGuideNextOn.Complete, r.Guide.Next.On);
        }

        [TestMethod]
        public void On_MustBeLeaveOrComplete()
            => AssertRefused(Mutate(o => o["next"]["on"] = "never"), "$.next.on");

        [TestMethod]
        public void OnLeave_RequiresUntrackOnLeave()
            => AssertRefused(Mutate(o => o.Remove("untrackOnLeave")), "$.next.on");

        [TestMethod]
        public void Guides_MustHoldOneToEightCandidates()
        {
            AssertRefused(Mutate(o => o["next"]["guides"] = new JsonArray()), "$.next.guides");

            AssertRefused(Mutate(o =>
            {
                var many = new JsonArray();

                for (var i = 0; i < 9; i++)
                    many.Add(new JsonObject { ["id"] = "G" + i });

                o["next"]["guides"] = many;
            }), "$.next.guides");

            var eight = Lint(Mutate(o =>
            {
                var many = new JsonArray();

                for (var i = 0; i < 8; i++)
                    many.Add(new JsonObject { ["id"] = "G" + i });

                o["next"]["guides"] = many;
            }));

            Assert.IsNotNull(eight.Guide, "eight is the limit and passes: " + string.Join(" | ", eight.Diagnostics));
        }

        [TestMethod]
        public void ACandidateId_MustBeAValidId()
            => AssertRefused(Mutate(o => o["next"]["guides"][1]["id"] = "has:colon"), "$.next.guides[1].id");

        [TestMethod]
        public void ACandidate_MayNotNameTheGuideItself()
            => AssertRefused(Mutate(o => o["next"]["guides"][0]["id"] = "NextGuide"), "$.next.guides[0].id");

        [TestMethod]
        public void At_MustBeAKeyOfLandblockSets()
            => AssertRefused(Mutate(o => o["next"]["guides"][0]["at"] = "nowhere"), "$.next.guides[0].at");

        [TestMethod]
        public void UnknownKeys_AreRefused_AtEveryLevel()
        {
            Assert.IsNull(Lint(Mutate(o => o["next"]["onn"] = "leave")).Guide, "a typo in next");
            Assert.IsNull(Lint(Mutate(o => o["next"]["guides"][0]["att"] = "town")).Guide, "a typo in a candidate");
            Assert.IsNull(Lint(Mutate(o => o["next"]["guides"][0] = "Other")).Guide, "a candidate must be an object");
            Assert.IsNull(Lint(Mutate(o => o["next"] = "Other")).Guide, "next must be an object");
        }

        [TestMethod]
        public void ACandidateThatNamesNoLoadedGuide_IsReported_ButNeverDropsTheFile()
        {
            var dir = Path.Combine(Path.GetTempPath(), "qg-next-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);

            try
            {
                File.WriteAllText(Path.Combine(dir, "NextGuide.json"), Text);
                var catalog = QuestGuideCatalog.Load(dir);

                Assert.IsNotNull(catalog.Get("NextGuide"), "the file stays loaded");
                Assert.AreEqual(0, catalog.DroppedFiles);
                Assert.IsTrue(catalog.Diagnostics.Any(d => d.Contains("NextGuide.json") && d.Contains("'Other'") && d.Contains("not a loaded guide")), string.Join(" | ", catalog.Diagnostics));
                Assert.IsTrue(catalog.Diagnostics.Any(d => d.Contains("'Third'")));

                // a candidate that IS loaded draws no finding
                File.WriteAllText(Path.Combine(dir, "Other.json"), Text.Replace("NextGuide", "Other").Replace("\"next\": { \"on\": \"leave\", \"guides\": [ { \"id\": \"Other\", \"at\": \"town\" }, { \"id\": \"Third\" } ] }", "\"realm\": 0"));
                File.WriteAllText(Path.Combine(dir, "Third.json"), Text.Replace("NextGuide", "Third").Replace("\"next\": { \"on\": \"leave\", \"guides\": [ { \"id\": \"Other\", \"at\": \"town\" }, { \"id\": \"Third\" } ] }", "\"realm\": 0"));
                var full = QuestGuideCatalog.Load(dir);

                Assert.AreEqual(3, full.Guides.Count, string.Join(" | ", full.Diagnostics));
                Assert.AreEqual(0, full.Diagnostics.Count, string.Join(" | ", full.Diagnostics));
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }
    }
}
