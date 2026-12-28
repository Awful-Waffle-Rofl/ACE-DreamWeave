using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

using ACE.Server.Managers;
using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestTracker
{
    [TestClass]
    public class QuestGuideCatalogTests
    {
        private string folder;

        [ClassInitialize]
        public static void ClassInit(TestContext _) => DefaultPropertyManager.LoadDefaultProperties();

        [TestInitialize]
        public void Init()
        {
            folder = Path.Combine(Path.GetTempPath(), "questguides-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
        }

        [TestCleanup]
        public void Cleanup()
        {
            QuestGuideCatalog.SetCurrent(QuestGuideCatalog.Empty);

            if (Directory.Exists(folder))
                Directory.Delete(folder, true);
        }

        /// <summary>A guide that passes every rule and uses every condition and location kind.</summary>
        private const string GoodText = """
        {
          // comments and trailing commas are accepted
          "version": 1,
          "id": "TestGuide",
          "title": "Test Guide",
          "tier": "A",
          "exclusive": true,
          "level": { "min": 1, "recommended": 5, "max": 15 },
          "giver": { "wcid": 30991, "name": "Academy Greeter" },
          "repeat": { "resetOn": "RunStart", "cooldownStamp": "CoolStamp" },
          "requires": [ { "stamp": "ReqStamp" } ],
          "spoilers": "hideFuture",
          "wikiUrl": "https://example.invalid/wiki/Test",
          "source": { "kind": "curated" },
          "landblockSets": { "academy": ["0x7202", "0x7203"], "other": [29187] },
          "steps": [
            { "id": "greet", "text": "Talk to the greeter.", "done": { "stamp": "StampOne" },
              "npc": 30991, "pin": { "set": "academy", "cell": "0x01AD", "x": 1.5, "y": 2, "z": 3 },
              "via": [ { "cell": "0x72020100", "x": 0, "y": 0, "z": 0, "realm": 1 }, { "wcid": 1234 } ], "optional": false },
            { "id": "kill", "text": "Kill ten.", "done": { "stampCount": "KillStamp", "need": 10 }, "optional": true },
            { "id": "bring", "text": "Bring items.", "done": { "allOf": [ { "hasItem": 555, "count": 2 }, { "anyOf": [ { "stamp": "StampTwo", "min": 3 }, { "manual": true } ] } ] } }
          ],
          "complete": { "stamp": "DoneStamp" },
        }
        """;

        private static JsonObject Good()
            => JsonNode.Parse(GoodText, null, new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject;

        private static string Text(JsonObject o) => o.ToJsonString();

        private static void AssertLintFinding(JsonObject o, string fragment, string fileName = "TestGuide.json")
        {
            var r = QuestGuideCatalog.ParseAndLint(Text(o), fileName);

            Assert.IsNull(r.Guide, $"expected '{fragment}' to drop the file");
            Assert.IsTrue(r.Diagnostics.Any(d => d.Contains(fragment)), $"no finding contains '{fragment}': {string.Join(" | ", r.Diagnostics)}");
        }

        private static JsonObject Mutate(Action<JsonObject> edit)
        {
            var o = Good();
            edit(o);
            return o;
        }

        // ---- requiresGuides ---------------------------------------------------------------------------------------------

        private static JsonObject WithLinks(params string[] ids)
            => Mutate(o => o["requiresGuides"] = new JsonArray(ids.Select(i => (JsonNode)JsonValue.Create(i)).ToArray()));

        [TestMethod]
        public void RequiresGuides_ParsesInFileOrder_AndIsEmptyWhenAbsent()
        {
            var r = QuestGuideCatalog.ParseAndLint(Text(WithLinks("Beta", "Alpha")), "TestGuide.json");

            Assert.IsNotNull(r.Guide, string.Join(" | ", r.Diagnostics));
            CollectionAssert.AreEqual(new[] { "Beta", "Alpha" }, r.Guide.RequiresGuides.ToArray());
            Assert.AreEqual(0, QuestGuideCatalog.ParseAndLint(Text(Good()), "TestGuide.json").Guide.RequiresGuides.Count);
        }

        [TestMethod]
        public void RequiresGuides_OneToFour_FourPasses()
        {
            Assert.IsNotNull(QuestGuideCatalog.ParseAndLint(Text(WithLinks("A", "B", "C", "D")), "TestGuide.json").Guide, "four is the limit");
            AssertLintFinding(WithLinks(), "$.requiresGuides");
            AssertLintFinding(WithLinks("A", "B", "C", "D", "E"), "$.requiresGuides");
        }

        [TestMethod]
        public void RequiresGuides_NeedsANonEmptyRequires()
        {
            var o = WithLinks("Other");
            o["requires"] = new JsonArray();
            AssertLintFinding(o, "needs a non-empty requires");

            var absent = WithLinks("Other");
            absent.Remove("requires");
            AssertLintFinding(absent, "needs a non-empty requires");
        }

        [TestMethod]
        public void RequiresGuides_RefusesTheGuideItself_ABadIdAndADuplicate()
        {
            AssertLintFinding(WithLinks("TestGuide"), "$.requiresGuides[0] names the guide itself");
            AssertLintFinding(WithLinks("has:colon"), "$.requiresGuides[0]");
            AssertLintFinding(WithLinks("Other", "other"), "$.requiresGuides[1] names 'other' twice");
        }

        [TestMethod]
        public void RequiresGuides_IsStrict_AboutShape()
        {
            AssertLintFinding(Mutate(o => o["requiresGuides"] = "Other"), "$.requiresGuides");
            AssertLintFinding(Mutate(o => o["requiresGuides"] = new JsonArray(JsonValue.Create(5))), "$.requiresGuides[0]");
            AssertLintFinding(Mutate(o => o["requiresGuide"] = new JsonArray()), "unknown key 'requiresGuide'");
        }

        // ---- season ---------------------------------------------------------------------------------------------------

        private static JsonObject WithSeason(string ev = "HollyJollyHelperEvent", int? generator = 80018)
            => Mutate(o =>
            {
                var s = new JsonObject { ["event"] = ev };

                if (generator != null)
                    s["windowGenerator"] = generator;

                o["season"] = s;
            });

        [TestMethod]
        public void Season_Parses_AndIsNullWhenAbsent()
        {
            var r = QuestGuideCatalog.ParseAndLint(Text(WithSeason()), "TestGuide.json");

            Assert.IsNotNull(r.Guide, string.Join(" | ", r.Diagnostics));
            Assert.AreEqual(new QuestGuideSeason("HollyJollyHelperEvent", 80018), r.Guide.Season);
            Assert.IsNull(QuestGuideCatalog.ParseAndLint(Text(Good()), "TestGuide.json").Guide.Season);
            Assert.IsNull(QuestGuideCatalog.ParseAndLint(Text(WithSeason(generator: null)), "TestGuide.json").Guide.Season.WindowGenerator);
        }

        [TestMethod]
        public void Season_IsStrict_AboutShapeAndKeys()
        {
            AssertLintFinding(Mutate(o => o["season"] = "HollyJollyHelperEvent"), "$.season");
            AssertLintFinding(Mutate(o => o["season"] = new JsonObject()), "$.season.event");
            AssertLintFinding(Mutate(o => o["season"] = new JsonObject { ["event"] = "E", ["windowGeneratr"] = 1 }), "unknown key 'windowGeneratr'");
            AssertLintFinding(Mutate(o => o["season"] = new JsonObject { ["event"] = "E", ["label"] = "Dec 4" }), "unknown key 'label'");
            AssertLintFinding(Mutate(o => o["season"] = new JsonObject { ["event"] = 5 }), "$.season.event");
            AssertLintFinding(Mutate(o => o["season"] = new JsonObject { ["event"] = "E", ["windowGenerator"] = "80018" }), "$.season.windowGenerator");
        }

        [TestMethod]
        public void Season_RefusesABadEventName_AndAZeroGenerator()
        {
            AssertLintFinding(WithSeason(ev: ""), "$.season.event");
            AssertLintFinding(WithSeason(ev: " Event"), "$.season.event");
            AssertLintFinding(WithSeason(ev: "Event@comment"), "$.season.event");
            AssertLintFinding(WithSeason(ev: "Ev\u00e9nt"), "$.season.event");
            AssertLintFinding(WithSeason(ev: new string('E', 65)), "$.season.event");
            Assert.IsNotNull(QuestGuideCatalog.ParseAndLint(Text(WithSeason(ev: new string('E', 64))), "TestGuide.json").Guide, "64 bytes is the limit");
            AssertLintFinding(WithSeason(generator: 0), "$.season.windowGenerator");
            AssertLintFinding(WithSeason(generator: -3), "$.season.windowGenerator");
        }

        [TestMethod]
        public void Season_InAStep_IsRefused()
        {
            AssertLintFinding(Mutate(o => ((JsonObject)((JsonArray)o["steps"])[0])["season"] = new JsonObject { ["event"] = "E" }), "unknown key 'season'");
        }

        [TestMethod]
        public void Season_WindowGenerator_JoinsAllWcids_AndAnAbsentOneDoesNot()
        {
            var with = QuestGuideCatalog.ParseAndLint(Text(WithSeason()), "TestGuide.json").Guide;
            var without = QuestGuideCatalog.ParseAndLint(Text(WithSeason(generator: null)), "TestGuide.json").Guide;

            Assert.IsTrue(with.AllWcids().Contains(80018), "the CI wcid-exists check must cover the window generator");
            Assert.IsFalse(without.AllWcids().Contains(80018));
            CollectionAssert.AreEquivalent(new[] { 30991, 1234, 555, 80018 }, with.AllWcids().ToArray());
        }

        private static string LinkedGuide(string id, params string[] links)
        {
            var o = Good();
            o["id"] = id;
            o["requiresGuides"] = new JsonArray(links.Select(i => (JsonNode)JsonValue.Create(i)).ToArray());
            return Text(o);
        }

        [TestMethod]
        public void Load_ReportsAMissingLinkAndACycle_ButKeepsTheFiles()
        {
            File.WriteAllText(Path.Combine(folder, "Ca.json"), LinkedGuide("Ca", "Cb"));
            File.WriteAllText(Path.Combine(folder, "Cb.json"), LinkedGuide("Cb", "Ca"));
            File.WriteAllText(Path.Combine(folder, "Lone.json"), LinkedGuide("Lone", "Nowhere"));

            var c = QuestGuideCatalog.Load(folder);

            Assert.AreEqual(3, c.Guides.Count, "a bad link never drops a file");
            Assert.AreEqual(0, c.DroppedFiles);
            Assert.IsTrue(c.Diagnostics.Any(d => d.StartsWith("Lone.json:") && d.Contains("$.requiresGuides[0] names 'Nowhere', which is not a loaded guide")), string.Join(" | ", c.Diagnostics));
            Assert.IsTrue(c.Diagnostics.Any(d => d.StartsWith("Ca.json:") && d.Contains("cycle")), string.Join(" | ", c.Diagnostics));
            Assert.IsTrue(c.Diagnostics.Any(d => d.StartsWith("Cb.json:") && d.Contains("cycle")), string.Join(" | ", c.Diagnostics));
            Assert.IsFalse(c.Diagnostics.Any(d => d.StartsWith("Lone.json:") && d.Contains("cycle")), "a dangling link is not a cycle");
        }

        [TestMethod]
        public void Load_ALinkWhoseCaseDiffersFromTheGuideId_IsReported_AndAnExactOneIsNot()
        {
            var target = Good();
            target["id"] = "Target";
            File.WriteAllText(Path.Combine(folder, "Target.json"), Text(target));
            File.WriteAllText(Path.Combine(folder, "Wrong.json"), LinkedGuide("Wrong", "target"));
            File.WriteAllText(Path.Combine(folder, "Right.json"), LinkedGuide("Right", "Target"));

            var c = QuestGuideCatalog.Load(folder);

            Assert.IsTrue(c.Diagnostics.Any(d => d.StartsWith("Wrong.json:") && d.Contains("$.requiresGuides[0] names 'target'") && d.Contains("case-exactly")), string.Join(" | ", c.Diagnostics));
            Assert.IsFalse(c.Diagnostics.Any(d => d.StartsWith("Right.json:") || d.StartsWith("Target.json:")), string.Join(" | ", c.Diagnostics));
        }

        [TestMethod]
        public void RequiresGuides_ASelfLinkInTheWrongCase_IsStillTheGuideItself()
        {
            AssertLintFinding(WithLinks("testguide"), "$.requiresGuides[0] names the guide itself");
        }

        [TestMethod]
        public void Load_AnAcyclicChain_HasNoDiagnostics()
        {
            File.WriteAllText(Path.Combine(folder, "Ca.json"), LinkedGuide("Ca", "Cb", "Cc"));
            File.WriteAllText(Path.Combine(folder, "Cb.json"), LinkedGuide("Cb", "Cc"));
            File.WriteAllText(Path.Combine(folder, "Cc.json"), Text(Mutate(o => o["id"] = "Cc")));

            var c = QuestGuideCatalog.Load(folder);

            Assert.AreEqual(3, c.Guides.Count);
            Assert.AreEqual(0, c.Diagnostics.Count, string.Join(" | ", c.Diagnostics));
        }

        // ---- parse ------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void GroupRandomAndRecommendedMax_Parse_WithTheirDefaults()
        {
            var plain = QuestGuideCatalog.ParseAndLint(Good().ToJsonString(), "TestGuide.json").Guide;

            Assert.IsFalse(plain.NeedsGroup);
            Assert.IsTrue(plain.OfferedByRandom);
            Assert.IsNull(plain.Level.RecommendedMax);

            var json = Good();
            json["group"] = true;
            json["random"] = false;
            json["level"] = JsonNode.Parse("""{ "min": 1, "recommended": 5, "recommendedMax": 15, "max": 15 }""");
            var r = QuestGuideCatalog.ParseAndLint(json.ToJsonString(), "TestGuide.json");

            Assert.IsNotNull(r.Guide, string.Join(" | ", r.Diagnostics));
            Assert.IsTrue(r.Guide.NeedsGroup);
            Assert.IsFalse(r.Guide.OfferedByRandom);
            Assert.AreEqual(15, r.Guide.Level.RecommendedMax);
        }

        [TestMethod]
        public void ATierAGuide_WithNoRecommendedLevel_StillLoads()
        {
            var json = Good();
            json["level"] = JsonNode.Parse("""{ "min": 1 }""");
            var r = QuestGuideCatalog.ParseAndLint(json.ToJsonString(), "TestGuide.json");

            Assert.IsNotNull(r.Guide, string.Join(" | ", r.Diagnostics));
        }

        [DataTestMethod]
        [DataRow("""{ "min": 1, "recommendedMax": 15 }""", "needs level.recommended")]
        [DataRow("""{ "min": 1, "recommended": 5, "recommendedMax": 5 }""", "is not above level.recommended")]
        [DataRow("""{ "min": 1, "recommended": 5, "recommendedMax": 4 }""", "is not above level.recommended")]
        [DataRow("""{ "min": 1, "recommended": 5, "recommendedMax": 16, "max": 15 }""", "is above level.max")]
        public void Lint_Level_RecommendedMax(string level, string expected)
        {
            var json = Good();
            json["level"] = JsonNode.Parse(level);
            var r = QuestGuideCatalog.ParseAndLint(json.ToJsonString(), "TestGuide.json");

            Assert.IsTrue(r.Diagnostics.Any(d => d.Contains("$.level.recommendedMax") && d.Contains(expected)), string.Join(" | ", r.Diagnostics));
        }

        [TestMethod]
        public void GoodFile_ParsesEveryField()
        {
            var r = QuestGuideCatalog.ParseAndLint(Good().ToJsonString(), "TestGuide.json");

            Assert.IsNotNull(r.Guide, string.Join(" | ", r.Diagnostics));
            var g = r.Guide;

            Assert.AreEqual("TestGuide", g.Id);
            Assert.AreEqual(QuestGuideTier.A, g.Tier);
            Assert.IsTrue(g.Exclusive);
            Assert.AreEqual(new QuestGuideLevel(1, 5, 15), g.Level);
            Assert.AreEqual(30991, g.Giver.Wcid);
            Assert.AreEqual("RunStart", g.Repeat.ResetOn);
            Assert.AreEqual("CoolStamp", g.Repeat.CooldownStamp);
            Assert.AreEqual(QuestGuideSpoilers.HideFuture, g.Spoilers);
            Assert.AreEqual("curated", g.Source.Kind);
            CollectionAssert.AreEqual(new ushort[] { 0x7202, 0x7203 }, g.LandblockSets["academy"].ToArray());
            CollectionAssert.AreEqual(new ushort[] { 29187 }, g.LandblockSets["other"].ToArray());
            Assert.AreEqual(3, g.Steps.Count);
            Assert.IsInstanceOfType<StampCondition>(g.Requires[0]);

            var s0 = g.Steps[0];
            Assert.AreEqual(new StampCondition("StampOne", null), s0.Done);
            Assert.AreEqual(30991, s0.Npc);
            Assert.AreEqual(new RelativeLocation("academy", 0x01AD, 1.5, 2, 3), s0.Pin);
            Assert.AreEqual(new AbsoluteLocation(0x72020100u, 0, 0, 0, 1), s0.Via[0]);
            Assert.AreEqual(new ByWcidLocation(1234), s0.Via[1]);

            Assert.IsTrue(g.Steps[1].Optional);
            Assert.AreEqual(new StampCountCondition("KillStamp", 10), g.Steps[1].Done);

            var all = (AllOfCondition)g.Steps[2].Done;
            Assert.AreEqual(new HasItemCondition(555, 2), all.Children[0]);
            var any = (AnyOfCondition)all.Children[1];
            Assert.AreEqual(new StampCondition("StampTwo", 3), any.Children[0]);
            Assert.IsInstanceOfType<ManualCondition>(any.Children[1]);

            Assert.AreEqual(new StampCondition("DoneStamp", null), g.Complete);
        }

        [TestMethod]
        public void RawText_WithCommentsAndTrailingCommas_Parses()
        {
            var r = QuestGuideCatalog.ParseAndLint(GoodText, "TestGuide.json");

            Assert.IsNotNull(r.Guide, string.Join(" | ", r.Diagnostics));
        }

        [TestMethod]
        public void Defaults_WhenOptionalBlocksAreAbsent()
        {
            var o = Good();
            foreach (var k in new[] { "exclusive", "level", "giver", "repeat", "requires", "spoilers", "wikiUrl", "source", "landblockSets" })
                o.Remove(k);
            o["tier"] = "C";
            o["steps"] = JsonNode.Parse("""[ { "id": "a", "text": "t", "done": { "manual": true } } ]""");

            var r = QuestGuideCatalog.ParseAndLint(Text(o), "TestGuide.json");

            Assert.IsNotNull(r.Guide, string.Join(" | ", r.Diagnostics));
            Assert.IsFalse(r.Guide.Exclusive);
            Assert.IsNull(r.Guide.Level.Min);
            Assert.IsNull(r.Guide.Giver);
            Assert.AreEqual(QuestGuideSpoilers.All, r.Guide.Spoilers);
            Assert.AreEqual(0, r.Guide.Requires.Count);
            Assert.AreEqual(0, r.Guide.LandblockSets.Count);
        }

        [TestMethod]
        public void MalformedJson_IsOneDiagnostic_NotAThrow()
        {
            var r = QuestGuideCatalog.Parse("{ not json", "Bad.json");

            Assert.IsNull(r.Guide);
            Assert.AreEqual(1, r.Diagnostics.Count);
            StringAssert.Contains(r.Diagnostics[0], "Bad.json");
            StringAssert.Contains(r.Diagnostics[0], QuestGuideCatalog.BadFile);
        }

        [TestMethod]
        public void Parse_RejectsStructuralErrors()
        {
            foreach (var (label, edit, fragment) in new (string, Action<JsonObject>, string)[]
            {
                ("missing complete", o => o.Remove("complete"), "$.complete"),
                ("missing steps", o => o.Remove("steps"), "$.steps"),
                ("bad tier", o => o["tier"] = "D", "$.tier"),
                ("bad spoilers", o => o["spoilers"] = "some", "$.spoilers"),
                ("version not int", o => o["version"] = "1", "$.version"),
                ("unknown condition key", o => o["complete"] = JsonNode.Parse("""{ "stamp": "X", "bogus": 1 }"""), "unknown condition key"),
                ("two condition kinds", o => o["complete"] = JsonNode.Parse("""{ "stamp": "X", "hasItem": 1, "count": 1 }"""), "is not one of"),
                ("stampCount without need", o => o["complete"] = JsonNode.Parse("""{ "stampCount": "X" }"""), "is not one of"),
                ("manual false", o => o["complete"] = JsonNode.Parse("""{ "manual": false }"""), "must be true"),
                ("fractional need", o => o["complete"] = JsonNode.Parse("""{ "stampCount": "X", "need": 1.5 }"""), "must be an integer"),
                ("relative cell too big", o => o["steps"][0]["pin"]["cell"] = "0x1FFFF", "16-bit"),
                ("root typo spoliers", o => { o.Remove("spoilers"); o["spoliers"] = "hideFuture"; }, "unknown key 'spoliers'"),
                ("level typo", o => o["level"]["minn"] = 1, "unknown key 'minn'"),
                ("giver typo", o => o["giver"]["wcidd"] = 1, "unknown key 'wcidd'"),
                ("repeat typo", o => o["repeat"]["resetOnn"] = "X", "unknown key 'resetOnn'"),
                ("source typo", o => o["source"]["urll"] = "x", "unknown key 'urll'"),
                ("step typo optionl", o => o["steps"][0]["optionl"] = true, "unknown key 'optionl'"),
                ("pin has wcid and cell", o => o["steps"][0]["pin"] = JsonNode.Parse("""{ "wcid": 5, "cell": "0x1", "x": 0, "y": 0, "z": 0 }"""), "unknown key"),
                ("relative pin has realm", o => o["steps"][0]["pin"]["realm"] = 1, "unknown key 'realm'"),
                ("absolute via typo", o => o["steps"][0]["via"][0]["zz"] = 1, "unknown key 'zz'"),
                ("landblock entry too big", o => o["landblockSets"]["academy"] = JsonNode.Parse("""["0x10000"]"""), "16-bit landblock"),
            })
            {
                var o = Good();
                edit(o);
                var r = QuestGuideCatalog.Parse(Text(o), "TestGuide.json");

                Assert.IsNull(r.Guide, label);
                Assert.IsTrue(r.Diagnostics.Single().Contains(fragment), $"{label}: {r.Diagnostics.FirstOrDefault()}");
            }
        }

        // ---- lint: each rule ----------------------------------------------------------------------------------------------

        [TestMethod]
        public void Lint_AbsoluteCell_MustIncludeALandblock()
        {
            AssertLintFinding(Mutate(o => o["steps"][0]["via"][0]["cell"] = "0x01AD"), "must include a landblock");
            AssertLintFinding(Mutate(o => o["steps"][0]["via"][0]["cell"] = "0xFFFF"), "must include a landblock");
            Assert.IsNotNull(QuestGuideCatalog.ParseAndLint(Text(Mutate(o => o["steps"][0]["via"][0]["cell"] = "0x10000")), "TestGuide.json").Guide);
        }

        [TestMethod]
        public void Lint_Version_MustBe1() => AssertLintFinding(Mutate(o => o["version"] = 2), "$.version");

        [TestMethod]
        public void Lint_Id_MustEqualFileName()
            => AssertLintFinding(Good(), "must equal the file name", "OtherName.json");

        [TestMethod]
        public void Lint_Id_MustMatchPattern()
        {
            AssertLintFinding(Mutate(o => o["id"] = "Bad Id"), QuestGuideCatalog.BadId, "Bad Id.json");
            AssertLintFinding(Mutate(o => o["id"] = new string('a', 49)), QuestGuideCatalog.BadId, new string('a', 49) + ".json");
            // 48 is the longest allowed id
            var ok = QuestGuideCatalog.ParseAndLint(Text(Mutate(o => o["id"] = new string('a', 48))), new string('a', 48) + ".json");
            Assert.IsNotNull(ok.Guide, string.Join(" | ", ok.Diagnostics));
        }

        [TestMethod]
        public void Lint_Title_64BytesAscii()
        {
            AssertLintFinding(Mutate(o => o["title"] = new string('t', 65)), "$.title");
            AssertLintFinding(Mutate(o => o["title"] = "Caf\u00e9"), "ASCII");
            AssertLintFinding(Mutate(o => o["title"] = ""), "$.title");
            Assert.IsNotNull(QuestGuideCatalog.ParseAndLint(Text(Mutate(o => o["title"] = new string('t', 64))), "TestGuide.json").Guide);
        }

        [TestMethod]
        public void Lint_StepText_160BytesAscii()
        {
            AssertLintFinding(Mutate(o => o["steps"][0]["text"] = new string('x', 161)), "$.steps[0].text");
            AssertLintFinding(Mutate(o => o["steps"][0]["text"] = "caf\u00e9"), "ASCII");
            Assert.IsNotNull(QuestGuideCatalog.ParseAndLint(Text(Mutate(o => o["steps"][0]["text"] = new string('x', 160))), "TestGuide.json").Guide);
        }

        [TestMethod]
        public void Lint_StepCount_1To32()
        {
            string Steps(int n) => "[" + string.Join(",", Enumerable.Range(0, n).Select(i => $"{{\"id\":\"s{i}\",\"text\":\"t\",\"done\":{{\"manual\":true}}}}")) + "]";

            AssertLintFinding(Mutate(o => o["steps"] = JsonNode.Parse("[]")), "$.steps");
            AssertLintFinding(Mutate(o => o["steps"] = JsonNode.Parse(Steps(33))), "$.steps");
            Assert.IsNotNull(QuestGuideCatalog.ParseAndLint(Text(Mutate(o => o["steps"] = JsonNode.Parse(Steps(1)))), "TestGuide.json").Guide);
            Assert.IsNotNull(QuestGuideCatalog.ParseAndLint(Text(Mutate(o => o["steps"] = JsonNode.Parse(Steps(32)))), "TestGuide.json").Guide);
        }

        [TestMethod]
        public void Lint_StepIds_MustBeUnique()
            => AssertLintFinding(Mutate(o => o["steps"][1]["id"] = "GREET"), "is used twice");

        [TestMethod]
        public void Lint_ConditionNesting_AtMost4Deep()
        {
            static string Nest(int depth) => depth == 1 ? "{\"manual\":true}" : "{\"allOf\":[" + Nest(depth - 1) + "]}";

            // complete may not nest a manual leaf (Lint_Complete_ManualOnlyAsTheWholeCondition), so its nesting cases use a stamp leaf.
            static string NestStamp(int depth) => depth == 1 ? "{\"stamp\":\"X\"}" : "{\"allOf\":[" + NestStamp(depth - 1) + "]}";

            Assert.AreEqual(4, QuestGuideCatalog.ConditionDepth(QuestGuideCatalog.Parse(Text(Mutate(o => o["complete"] = JsonNode.Parse(NestStamp(4)))), "TestGuide.json").Guide.Complete));
            Assert.IsNotNull(QuestGuideCatalog.ParseAndLint(Text(Mutate(o => o["complete"] = JsonNode.Parse(NestStamp(4)))), "TestGuide.json").Guide);
            AssertLintFinding(Mutate(o => o["complete"] = JsonNode.Parse(NestStamp(5))), "deep");
            AssertLintFinding(Mutate(o => o["steps"][0]["done"] = JsonNode.Parse(Nest(5))), "$.steps[0].done");
            AssertLintFinding(Mutate(o => o["requires"] = JsonNode.Parse("[" + Nest(5) + "]")), "$.requires[0]");
        }

        [TestMethod]
        public void Lint_Complete_ManualOnlyAsTheWholeCondition()
        {
            Assert.IsNotNull(QuestGuideCatalog.ParseAndLint(Text(Mutate(o => o["complete"] = JsonNode.Parse("""{ "manual": true }"""))), "TestGuide.json").Guide);

            AssertLintFinding(Mutate(o => o["complete"] = JsonNode.Parse("""{ "allOf": [ { "stamp": "X" }, { "manual": true } ] }""")), "manual is only allowed as the entire complete condition");
            AssertLintFinding(Mutate(o => o["complete"] = JsonNode.Parse("""{ "anyOf": [ { "stamp": "X" }, { "allOf": [ { "manual": true } ] } ] }""")), "manual is only allowed as the entire complete condition");

            // A manual step or requires entry is unaffected.
            Assert.IsNotNull(QuestGuideCatalog.ParseAndLint(Text(Mutate(o => o["steps"][0]["done"] = JsonNode.Parse("""{ "allOf": [ { "stamp": "X" }, { "manual": true } ] }"""))), "TestGuide.json").Guide);
        }

        [TestMethod]
        public void Lint_ConditionValues()
        {
            AssertLintFinding(Mutate(o => o["complete"] = JsonNode.Parse("""{ "allOf": [] }""")), "must not be empty");
            AssertLintFinding(Mutate(o => o["complete"] = JsonNode.Parse("""{ "stampCount": "K", "need": 0 }""")), ".need");
            AssertLintFinding(Mutate(o => o["complete"] = JsonNode.Parse("""{ "hasItem": 5, "count": 0 }""")), ".count");
            AssertLintFinding(Mutate(o => o["complete"] = JsonNode.Parse("""{ "hasItem": 0, "count": 1 }""")), "wcid must be above 0");
            AssertLintFinding(Mutate(o => o["complete"] = JsonNode.Parse("""{ "stamp": "has space" }""")), "not a valid stamp name");
            AssertLintFinding(Mutate(o => o["complete"] = JsonNode.Parse("""{ "stamp": "X", "min": 0 }""")), ".min");
        }

        [TestMethod]
        public void Lint_SetReferences_MustResolve()
        {
            AssertLintFinding(Mutate(o => o["steps"][0]["pin"]["set"] = "nowhere"), "'nowhere' is not a key of landblockSets");
            AssertLintFinding(Mutate(o => o["steps"][0]["via"] = JsonNode.Parse("""[ { "set": "nowhere", "cell": "0x1", "x": 0, "y": 0, "z": 0 } ]""")), "$.steps[0].via[0].set");
            AssertLintFinding(Mutate(o => o["landblockSets"]["empty"] = JsonNode.Parse("[]")), "is empty");
        }

        [TestMethod]
        public void Lint_Level_MinRequiredForTierAandB()
        {
            AssertLintFinding(Mutate(o => ((JsonObject)o["level"]).Remove("min")), "$.level.min");
            AssertLintFinding(Mutate(o => o.Remove("level")), "$.level.min");

            AssertLintFinding(Mutate(o => { o["tier"] = "B"; o["source"] = BSource(); ((JsonObject)o["level"]).Remove("min"); }), "$.level.min");

            // tier C may omit it
            var c = Mutate(o => { o["tier"] = "C"; o.Remove("level"); });
            Assert.IsNotNull(QuestGuideCatalog.ParseAndLint(Text(c), "TestGuide.json").Guide);

            AssertLintFinding(Mutate(o => o["level"] = JsonNode.Parse("""{ "min": 20, "max": 10 }""")), "$.level.max");
        }

        private static JsonNode BSource() => JsonNode.Parse("""{ "kind": "fandom", "url": "https://example.invalid/x", "attribution": "Source: Wiki (CC-BY-SA)" }""");

        [TestMethod]
        public void Lint_TierB_NeedsSourceUrlAndAttribution()
        {
            AssertLintFinding(Mutate(o => o["tier"] = "B"), "$.source.url");
            AssertLintFinding(Mutate(o => { o["tier"] = "B"; o["source"] = JsonNode.Parse("""{ "kind": "fandom", "url": "https://example.invalid/x" }"""); }), "$.source.attribution");
            AssertLintFinding(Mutate(o => { o["tier"] = "B"; o["source"] = JsonNode.Parse("""{ "kind": "fandom", "attribution": "a" }"""); }), "$.source.url");

            var ok = Mutate(o => { o["tier"] = "B"; o["source"] = BSource(); });
            Assert.IsNotNull(QuestGuideCatalog.ParseAndLint(Text(ok), "TestGuide.json").Guide);
        }

        [TestMethod]
        public void Lint_TierB_NeedsAWikiUrl_SoTheCreditShipsWithItsLink()
        {
            AssertLintFinding(Mutate(o => { o["tier"] = "B"; o["source"] = BSource(); o.AsObject().Remove("wikiUrl"); }), "$.wikiUrl");
            AssertLintFinding(Mutate(o => { o["tier"] = "B"; o["source"] = BSource(); o["wikiUrl"] = ""; }), "$.wikiUrl");

            // Tier A without a wikiUrl stays legal.
            Assert.IsNotNull(QuestGuideCatalog.ParseAndLint(Text(Mutate(o => o.AsObject().Remove("wikiUrl"))), "TestGuide.json").Guide);
        }

        [TestMethod]
        public void Lint_Attribution_AtMost96Bytes()
        {
            JsonNode WithAttribution(int n) => JsonNode.Parse("{ \"kind\": \"fandom\", \"url\": \"https://example.invalid/x\", \"attribution\": \"" + new string('a', n) + "\" }");

            AssertLintFinding(Mutate(o => { o["tier"] = "B"; o["source"] = WithAttribution(97); }), "$.source.attribution");
            Assert.IsNotNull(QuestGuideCatalog.ParseAndLint(Text(Mutate(o => { o["tier"] = "B"; o["source"] = WithAttribution(96); })), "TestGuide.json").Guide);
        }

        [TestMethod]
        public void Lint_UntrackOnLeave_MustNameALandblockSet()
        {
            AssertLintFinding(Mutate(o => o["untrackOnLeave"] = "nope"), "$.untrackOnLeave");

            var ok = QuestGuideCatalog.ParseAndLint(Text(Mutate(o => o["untrackOnLeave"] = "academy")), "TestGuide.json");
            Assert.IsNotNull(ok.Guide);
            Assert.AreEqual("academy", ok.Guide.UntrackOnLeave);
        }

        [TestMethod]
        public void Lint_ReportsEveryFinding_NotJustTheFirst()
        {
            var o = Mutate(x => { x["version"] = 9; x["title"] = ""; });
            var r = QuestGuideCatalog.ParseAndLint(Text(o), "TestGuide.json");

            Assert.IsTrue(r.Diagnostics.Count >= 2, string.Join(" | ", r.Diagnostics));
        }

        // ---- load ---------------------------------------------------------------------------------------------------------

        private void Write(string name, string text) => File.WriteAllText(Path.Combine(folder, name), text);

        [TestMethod]
        public void Load_OneBadFileIsDropped_TheRestLoad()
        {
            Write("TestGuide.json", Text(Good()));
            Write("Second.json", Text(Mutate(o => { o["id"] = "Second"; o["steps"][0]["id"] = "x"; })));
            Write("Broken.json", "{ nope");
            Write("Bad.json", Text(Mutate(o => { o["id"] = "Bad"; o["version"] = 5; })));
            Write("WrongName.json", Text(Good())); // id TestGuide, file WrongName
            File.WriteAllText(Path.Combine(folder, "notes.txt"), "ignored");

            var c = QuestGuideCatalog.Load(folder);

            CollectionAssert.AreEqual(new[] { "Second", "TestGuide" }, c.Guides.Select(g => g.Id).ToArray());
            Assert.AreEqual(3, c.DroppedFiles);
            Assert.AreEqual(3, c.Diagnostics.Count, "one line per dropped file");
            Assert.IsTrue(c.Diagnostics.Any(d => d.StartsWith("Broken.json:")));
            Assert.IsTrue(c.Diagnostics.Any(d => d.StartsWith("Bad.json:")));
            Assert.IsTrue(c.Diagnostics.Any(d => d.StartsWith("WrongName.json:")));
            Assert.AreEqual(folder, c.Folder);
        }

        [TestMethod]
        public void Load_IdsDifferingOnlyInCase_SecondIsDropped()
        {
            Write("TestGuide.json", Text(Good()));
            Write("testguide.json", Text(Mutate(o => o["id"] = "testguide")));

            if (Directory.GetFiles(folder, "*.json").Length < 2)
                Assert.Inconclusive("case-insensitive file system: the two files cannot coexist");

            var c = QuestGuideCatalog.Load(folder);

            Assert.AreEqual(1, c.Guides.Count);
            Assert.AreEqual(1, c.DroppedFiles);
            StringAssert.Contains(c.Diagnostics.Single(), "duplicates the id of");
        }

        [TestMethod]
        public void LoadFromServerConfig_ResolvesTheSeasonWindowsAtLoad_SoNoPlayerThreadDoesTheDatabaseRead()
        {
            var guides = Path.Combine(folder, QuestGuideCatalog.FolderName);
            Directory.CreateDirectory(guides);
            File.WriteAllText(Path.Combine(guides, "TestGuide.json"), Text(WithSeason()));

            var original = PropertyManager.GetString("content_folder").Item;

            try
            {
                PropertyManager.ModifyString("content_folder", folder);

                var c = QuestGuideCatalog.LoadFromServerConfig();
                Assert.IsNotNull(c.Get("TestGuide").Season);

                var seamCalls = 0;
                ACE.Server.QuestTracker.QuestSeasonWindows.For(c, _ => { seamCalls++; return null; });

                Assert.AreEqual(0, seamCalls, "the windows were already resolved by the load; a later first ask would have read the database on its own thread");
            }
            finally
            {
                PropertyManager.ModifyString("content_folder", original);
            }
        }

        [TestMethod]
        public void LoadFromServerConfig_ResolvesContentFolderSlashQuestGuides()
        {
            var guides = Path.Combine(folder, QuestGuideCatalog.FolderName);
            Directory.CreateDirectory(guides);
            File.WriteAllText(Path.Combine(guides, "TestGuide.json"), Text(Good()));

            var original = PropertyManager.GetString("content_folder").Item;

            try
            {
                PropertyManager.ModifyString("content_folder", folder);

                var c = QuestGuideCatalog.LoadFromServerConfig();

                Assert.AreEqual(guides, c.Folder);
                Assert.IsNotNull(c.Get("TestGuide"));
            }
            finally
            {
                PropertyManager.ModifyString("content_folder", original);
            }
        }

        [TestMethod]
        public void Load_MissingFolder_IsEmptyNeverAThrow()
        {
            var c = QuestGuideCatalog.Load(Path.Combine(folder, "does-not-exist"));

            Assert.AreEqual(0, c.Guides.Count);
            Assert.AreEqual(1, c.Diagnostics.Count);
        }

        [TestMethod]
        public void Load_EmptyFolder_IsEmpty()
        {
            var c = QuestGuideCatalog.Load(folder);

            Assert.AreEqual(0, c.Guides.Count);
            Assert.AreEqual(0, c.DroppedFiles);
            Assert.AreEqual(0, c.Diagnostics.Count);
        }

        // ---- indexes ------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void StampIndex_IsCaseInsensitive_AndCoversEveryConditionSite()
        {
            Write("TestGuide.json", Text(Good()));
            Write("Second.json", Text(Mutate(o =>
            {
                o["id"] = "Second";
                o["steps"] = JsonNode.Parse("""[ { "id": "a", "text": "t", "done": { "stamp": "stampone" } } ]""");
                o["complete"] = JsonNode.Parse("""{ "stamp": "SecondOnly" }""");
            })));

            var c = QuestGuideCatalog.Load(folder);

            CollectionAssert.AreEqual(new[] { "Second", "TestGuide" }, c.GuideIdsForStamp("STAMPONE").OrderBy(x => x, StringComparer.Ordinal).ToArray());
            CollectionAssert.AreEqual(new[] { "Second" }, c.GuideIdsForStamp("secondonly").ToArray());

            // every site of the first guide is indexed
            foreach (var stamp in new[] { "ReqStamp", "StampOne", "KillStamp", "StampTwo", "DoneStamp", "RunStart", "CoolStamp" })
                CollectionAssert.Contains(c.GuideIdsForStamp(stamp.ToLowerInvariant()).ToArray(), "TestGuide", stamp);

            Assert.AreEqual(0, c.GuideIdsForStamp("NoSuchStamp").Count);
            Assert.AreEqual(0, c.GuideIdsForStamp(null).Count);
        }

        [TestMethod]
        public void GuideReferences_StampsAndItemWcids()
        {
            var g = QuestGuideCatalog.ParseAndLint(Text(Good()), "TestGuide.json").Guide;

            Assert.IsTrue(g.ReferencedStamps.Contains("killstamp"));
            CollectionAssert.AreEquivalent(new[] { 555 }, g.ReferencedItemWcids.ToArray());
            CollectionAssert.AreEquivalent(new[] { 30991, 1234, 555 }, g.AllWcids().ToArray());
        }

        [TestMethod]
        public void Get_ById_IsCaseInsensitive()
        {
            Write("TestGuide.json", Text(Good()));
            var c = QuestGuideCatalog.Load(folder);

            Assert.AreEqual("TestGuide", c.Get("testguide").Id);
            Assert.IsNull(c.Get("nope"));
            Assert.IsNull(c.Get(null));
        }

        // ---- reload swap --------------------------------------------------------------------------------------------------

        [TestMethod]
        public void Current_IsSwappedAtomically_AndAnOldReaderKeepsItsSnapshot()
        {
            Write("TestGuide.json", Text(Good()));
            var first = QuestGuideCatalog.Load(folder);

            QuestGuideCatalog.SetCurrent(first);
            var held = QuestGuideCatalog.Current;
            Assert.AreSame(first, held);
            Assert.AreEqual(1, held.Guides.Count);

            File.Delete(Path.Combine(folder, "TestGuide.json"));
            Write("Second.json", Text(Mutate(o => o["id"] = "Second")));
            var second = QuestGuideCatalog.Load(folder);
            QuestGuideCatalog.SetCurrent(second);

            Assert.AreSame(second, QuestGuideCatalog.Current);
            Assert.IsNull(QuestGuideCatalog.Current.Get("TestGuide"));
            Assert.IsNotNull(QuestGuideCatalog.Current.Get("Second"));

            // the snapshot a caller already holds is untouched by the swap
            Assert.IsNotNull(held.Get("TestGuide"));
            Assert.IsNull(held.Get("Second"));

            QuestGuideCatalog.SetCurrent(null);
            Assert.AreSame(QuestGuideCatalog.Empty, QuestGuideCatalog.Current);
        }

        [TestMethod]
        public void Reload_NeverThrows_AndPublishesWhatItReturns()
        {
            var original = PropertyManager.GetString("content_folder").Item;

            try
            {
                // a folder with no quest-guides inside: the exe-adjacent fallback may or may not exist, so assert only the contract
                PropertyManager.ModifyString("content_folder", folder);

                var returned = QuestGuideCatalog.Reload();

                Assert.IsNotNull(returned);
                Assert.AreSame(returned, QuestGuideCatalog.Current);
            }
            finally
            {
                PropertyManager.ModifyString("content_folder", original);
            }
        }
    }
}
