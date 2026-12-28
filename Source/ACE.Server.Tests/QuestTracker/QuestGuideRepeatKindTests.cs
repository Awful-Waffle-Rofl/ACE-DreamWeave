using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>
    /// The guide key <c>repeat.kind</c>: the loader rules, how it decides the quest kind and the status group, and that no
    /// shipped guide is left with an Unknown kind (the web client files an Unknown guide as a one-time quest).
    /// </summary>
    [TestClass]
    public class QuestGuideRepeatKindTests
    {
        private static string Json(string repeat, string complete = "{ \"allSteps\": true }")
            => "{ \"version\": 1, \"id\": \"KindGuide\", \"title\": \"Kind Guide\", \"tier\": \"A\", \"level\": { \"min\": 1 }, "
             + (repeat == null ? "" : "\"repeat\": " + repeat + ", ")
             + "\"steps\": [ { \"id\": \"one\", \"text\": \"Do it.\", \"done\": { \"stamp\": \"StepStamp\" } } ], "
             + "\"complete\": " + complete + " }";

        private static QuestGuideCatalog.ParseResult Lint(string repeat, string complete = "{ \"allSteps\": true }")
            => QuestGuideCatalog.ParseAndLint(Json(repeat, complete), "KindGuide.json");

        private static void AssertDropped(QuestGuideCatalog.ParseResult r, string fragment)
        {
            Assert.IsNull(r.Guide, $"expected '{fragment}' to drop the file");
            Assert.IsTrue(r.Diagnostics.Any(d => d.Contains(fragment)), $"no finding contains '{fragment}': {string.Join(" | ", r.Diagnostics)}");
        }

        [DataTestMethod]
        [DataRow("once")]
        [DataRow("repeatable")]
        public void Loader_AcceptsTheTwoValues(string kind)
        {
            var r = Lint("{ \"kind\": \"" + kind + "\" }");

            Assert.IsNotNull(r.Guide, string.Join(" | ", r.Diagnostics));
            Assert.AreEqual(kind, r.Guide.Repeat.Kind);
        }

        [DataTestMethod]
        [DataRow("Once")]
        [DataRow("daily")]
        [DataRow("repeat")]
        [DataRow("")]
        public void Lint_RefusesAnyOtherValue(string kind)
            => AssertDropped(Lint("{ \"kind\": \"" + kind + "\" }", "{ \"stamp\": \"DoneStamp\" }"), "$.repeat.kind");

        [TestMethod]
        public void Loader_RefusesAMistypedKey()
            => AssertDropped(Lint("{ \"knd\": \"once\" }", "{ \"stamp\": \"DoneStamp\" }"), "knd");

        [DataTestMethod]
        [DataRow(null, "{ \"allSteps\": true }")]
        [DataRow(null, "{ \"manual\": true }")]
        [DataRow("{ \"resetOn\": \"RunStamp\" }", "{ \"allSteps\": true }")]
        public void Loader_LoadsAGuideWithNoKindAndNoStamp_AsUnknown(string repeat, string complete)
        {
            // Only the CI lint asks for the key (QuestGuidesLintCommandTests): the server must not drop the guide.
            var r = Lint(repeat, complete);

            Assert.IsNotNull(r.Guide, string.Join(" | ", r.Diagnostics));
            Assert.AreEqual(QuestKind.Unknown, QuestKindResolver.Resolve(r.Guide, new FakeTrackerFacts()));
        }

        private static QuestGuide Guide(string kind, string cooldownStamp = null)
            => Gd.Guide("G", new[] { Gd.Step("one", Gd.Stamp("StepStamp")) },
                complete: new AllStepsCondition(), cooldownStamp: cooldownStamp, kind: kind);

        [TestMethod]
        public void Kind_DecidesTheQuestKind_OverTheWorldRow()
        {
            var daily = new FakeTrackerFacts().WorldRow("Cool", -1, 3600);
            var once = new FakeTrackerFacts().WorldRow("Cool", 1, 0);

            Assert.AreEqual(QuestKind.Once, QuestKindResolver.Resolve(Guide("once", "Cool"), daily));
            Assert.AreEqual(QuestKind.Repeatable, QuestKindResolver.Resolve(Guide("repeatable", "Cool"), once));
            Assert.AreEqual(QuestKind.Once, QuestKindResolver.Resolve(Guide("once"), new FakeTrackerFacts()), "no stamp at all");
            Assert.AreEqual(QuestKind.Repeatable, QuestKindResolver.Resolve(Guide("repeatable"), new FakeTrackerFacts()), "no stamp at all");

            // Without the key the row decides, as before.
            Assert.AreEqual(QuestKind.Daily, QuestKindResolver.Resolve(Guide(null, "Cool"), daily));
            Assert.AreEqual(QuestKind.Once, QuestKindResolver.Resolve(Guide(null, "Cool"), once));
            Assert.AreEqual(QuestKind.Unknown, QuestKindResolver.Resolve(Guide(null), daily));
        }

        [DataTestMethod]
        [DataRow("repeatable", QuestKind.Repeatable, QuestStatusGroup.CompleteRepeatable)]
        [DataRow("once", QuestKind.Once, QuestStatusGroup.Complete)]
        public void AFinishedGuideWithNoCooldown_IsGroupedByItsKind(string kind, QuestKind expectedKind, QuestStatusGroup expectedGroup)
        {
            var guide = Guide(kind);
            var facts = new FakeTrackerFacts().Stamp("StepStamp");

            var record = QuestTrackerCatalog.BuildStatus(new[] { guide }, facts, null, false)[0];

            Assert.IsTrue((record.Flags & QuestStatusFlags.Complete) != 0, "the guide is finished");
            Assert.IsTrue((record.Flags & QuestStatusFlags.Cooldown) == 0, "and has no cooldown");
            Assert.AreEqual(expectedKind, record.Kind);
            Assert.AreEqual(expectedGroup, record.Group);
        }

        [DataTestMethod]
        [DataRow(false, QuestStatusGroup.CompleteRepeatable)]
        [DataRow(true, QuestStatusGroup.Complete)]
        public void ARepeatableSolveCounter_ReadsComplete_OnceTheLimitIsHeld(bool maxedOut, QuestStatusGroup expectedGroup)
        {
            var facts = new FakeTrackerFacts().Stamp("StepStamp").WorldRow("Counter", 5, 0);

            if (maxedOut)
                facts.MaxedOut("Counter");

            var record = QuestTrackerCatalog.BuildStatus(new[] { Guide("repeatable", "Counter") }, facts, null, false)[0];

            Assert.AreEqual(QuestKind.Repeatable, record.Kind);
            Assert.AreEqual(expectedGroup, record.Group);
        }

        /// <summary>The stamp that, while held, stops the next run: not merely one the paying NPC writes.</summary>
        [DataTestMethod]
        [DataRow("UnbiddenDoorHoltburg", "HoltburgUnbiddenDoor")]
        [DataRow("UnbiddenDoorSanamar", "SanamarDriftTrophy")]
        [DataRow("UnbiddenDoorShoushi", "ShoushiDriftTrophy")]
        [DataRow("UnbiddenDoorYaraq", "YaraqUnbiddenDoor")]
        [DataRow("BobosMedicine", "PickedUpKingsCrown")]
        [DataRow("DireChampions", "DireChampTokenWait")]
        [DataRow("Tesserae", "SkillPoint01")]
        public void ShippedGuide_CountsDownOnTheGatingStamp(string id, string stamp)
        {
            var guide = QuestGuideCatalog.Load(ShippedGuides.Folder()).Guides.Single(g => g.Id == id);

            Assert.AreEqual(stamp, QuestTrackerEvaluator.CooldownStamp(guide));
        }

        /// <summary>
        /// The world quest rows the repo holds: the retail registry (name, min_Delta, max_Solves), overridden by any quest defined
        /// under Content/sql/quests.
        /// </summary>
        private static FakeTrackerFacts RepoQuestRows(IEnumerable<string> stamps)
        {
            var root = ShippedGuides.RepoRoot();
            var registry = new Dictionary<string, (int MaxSolves, int MinDelta)>(StringComparer.OrdinalIgnoreCase);

            foreach (var line in File.ReadAllLines(Path.Combine(root, "quest-audit", "data", "quest_registry.tsv"), Encoding.Unicode))
            {
                var cells = line.Split('\t');

                if (cells.Length >= 3 && int.TryParse(cells[1], out var minDelta) && int.TryParse(cells[2], out var maxSolves))
                    registry[cells[0]] = (maxSolves, minDelta);
            }

            var files = Directory.GetFiles(Path.Combine(root, "Content", "sql", "quests"), "*.sql")
                .Select(f => (Path: f, Text: File.ReadAllText(f))).ToList();

            var facts = new FakeTrackerFacts();

            foreach (var stamp in stamps)
            {
                var content = files.Where(f => f.Text.Contains("'" + stamp + "'", StringComparison.Ordinal))
                    .Select(f => (MaxSolves: EmoteSqlParser.ReadQuestMaxSolves(f.Path, stamp), MinDelta: EmoteSqlParser.ReadQuestMinDelta(f.Path, stamp)))
                    .FirstOrDefault(r => r.MaxSolves != null && r.MinDelta != null);

                if (content.MaxSolves != null)
                    facts.WorldRow(stamp, content.MaxSolves.Value, content.MinDelta.Value);
                else if (registry.TryGetValue(stamp, out var row))
                    facts.WorldRow(stamp, row.MaxSolves, row.MinDelta);
            }

            return facts;
        }

        [TestMethod]
        public void NoShippedGuide_HasAnUnknownKind()
        {
            var catalog = QuestGuideCatalog.Load(ShippedGuides.Folder());

            Assert.AreEqual(0, catalog.DroppedFiles, string.Join("\n", catalog.Diagnostics));
            Assert.IsTrue(catalog.Guides.Count > 800, "the shipped guides loaded: " + catalog.Guides.Count);

            var facts = RepoQuestRows(catalog.Guides.Select(QuestTrackerEvaluator.CooldownStamp).Where(s => s != null)
                .Distinct(StringComparer.OrdinalIgnoreCase));

            var unknown = catalog.Guides.Where(g => QuestKindResolver.Resolve(g, facts) == QuestKind.Unknown)
                .Select(g => g.Id + " (" + (QuestTrackerEvaluator.CooldownStamp(g) ?? "no stamp") + ")").ToList();

            Assert.AreEqual(0, unknown.Count,
                "These guides resolve to Unknown; set repeat.kind or repeat.cooldownStamp:\n  " + string.Join("\n  ", unknown));
        }
    }
}
