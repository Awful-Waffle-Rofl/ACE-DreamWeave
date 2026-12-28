using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

using ACE.Entity.Enum.Properties;
using ACE.Server.Managers;
using ACE.Server.QuestTracker;
using ACE.Server.Tests.QuestStatus;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>
    /// The talk detector kind {"talk": npcWcid | [wcids]}: lint, indexes, the pure planner, the evaluator, the Player hook end to end on a
    /// bare Player with the real QuestManager, and the call-site pin on WorldObject.OnActivate. It mirrors the hand-in tests.
    /// </summary>
    [TestClass]
    public class QuestTrackerTalkTests
    {
        private const ushort Dungeon = 0x1234;

        [ClassInitialize]
        public static void ClassInit(TestContext _) => DefaultPropertyManager.LoadDefaultProperties();

        // ------------------------------------------------------------------ lint and indexes

        private const string Text = """
        {
          "version": 1, "id": "TalkGuide", "title": "Talk Guide", "tier": "A",
          "level": { "min": 1 },
          "steps": [
            { "id": "greet", "text": "Speak to the greeter.", "done": { "talk": 300 } },
            { "id": "either", "text": "Speak to either guard.", "done": { "talk": [301, 302] } },
            { "id": "mixed", "text": "Speak to the clerk or show the stamp.", "done": { "anyOf": [ { "talk": 303 }, { "stamp": "ClerkShortcut" } ] }, "optional": true }
          ],
          "complete": { "allSteps": true }
        }
        """;

        private static JsonObject Good() => JsonNode.Parse(Text) as JsonObject;

        private static QuestGuideCatalog.ParseResult Lint(JsonObject o) => QuestGuideCatalog.ParseAndLint(o.ToJsonString(), "TalkGuide.json");

        private static JsonObject Mutate(Action<JsonObject> edit)
        {
            var o = Good();
            edit(o);
            return o;
        }

        private static void AssertRefused(JsonObject o, string fragment)
        {
            var r = Lint(o);
            Assert.IsNull(r.Guide, $"expected '{fragment}' to drop the file");
            Assert.IsTrue(r.Diagnostics.Any(d => d.Contains(fragment)), $"no finding contains '{fragment}': {string.Join(" | ", r.Diagnostics)}");
        }

        [TestMethod]
        public void Lint_ParsesASingleWcid_AList_AndANestedLeaf()
        {
            var r = Lint(Good());

            Assert.IsNotNull(r.Guide, string.Join(" | ", r.Diagnostics));
            CollectionAssert.AreEqual(new[] { 300 }, ((TalkCondition)r.Guide.Steps[0].Done).Npcs.ToArray(), "a single wcid reads as a one-item list");
            CollectionAssert.AreEqual(new[] { 301, 302 }, ((TalkCondition)r.Guide.Steps[1].Done).Npcs.ToArray());
            Assert.IsInstanceOfType<TalkCondition>(QuestGuide.DetectorOf(r.Guide.Steps[2].Done), "found inside anyOf");
        }

        [TestMethod]
        public void Lint_Rules()
        {
            AssertRefused(Mutate(o => o["steps"][0]["done"]["talk"] = 0), "above 0");
            AssertRefused(Mutate(o => o["steps"][0]["done"]["talk"] = new JsonArray()), "at least one wcid");
            AssertRefused(Mutate(o => o["steps"][1]["done"]["talk"] = new JsonArray(301, -2)), "above 0");
            AssertRefused(Mutate(o => o["steps"][0]["done"]["need"] = 1), "is not one of");
            AssertRefused(Mutate(o => o["steps"][0]["done"] = JsonNode.Parse("""{ "talk": "tirenia" }""")), "talk");
        }

        [TestMethod]
        public void Lint_ATalkLeafIsAnAtMostOneDetector_AndOnlyAllowedInStepDone()
        {
            AssertRefused(Mutate(o => o["steps"][0]["done"] = JsonNode.Parse("""{ "allOf": [ { "talk": 300 }, { "kill": 100, "need": 1 } ] }""")), "at most one per step");
            AssertRefused(Mutate(o => o["complete"] = JsonNode.Parse("""{ "talk": 300 }""")), "only allowed in steps[].done");
            AssertRefused(Mutate(o => o["requires"] = JsonNode.Parse("""[ { "talk": 300 } ]""")), "only allowed in steps[].done");
        }

        [TestMethod]
        public void Indexes_MapNpcWcidsToSteps_AndEveryNpcReachesTheCiWcidCheck()
        {
            var g = Lint(Good()).Guide;

            CollectionAssert.AreEqual(new[] { 0 }, g.TalkSteps[300].ToArray());
            CollectionAssert.AreEqual(new[] { 1 }, g.TalkSteps[301].ToArray());
            CollectionAssert.AreEqual(new[] { 1 }, g.TalkSteps[302].ToArray());
            CollectionAssert.AreEqual(new[] { 2 }, g.TalkSteps[303].ToArray());

            foreach (var wcid in new[] { 300, 301, 302, 303 })
                Assert.IsTrue(g.AllWcids().Contains(wcid), $"wcid {wcid} must reach the CI wcid-exists check");

            Assert.IsTrue(g.DetectorStamps.Contains("QuestTracker:TalkGuide:greet"));
            Assert.AreEqual(0, g.ReferencedItemWcids.Count, "a talk wcid is not an item: it must not make every pack change dirty the feed");
        }

        [TestMethod]
        public void HasTalkDetector_IsCatalogWide()
        {
            var catalog = Catalog(Lint(Good()).Guide, Guide("Other", new[] { Step("a", Manual()) }));

            Assert.IsTrue(catalog.HasTalkDetector(300));
            Assert.IsTrue(catalog.HasTalkDetector(302));
            Assert.IsFalse(catalog.HasTalkDetector(304));
            Assert.IsFalse(catalog.HasTalkDetector(uint.MaxValue));
            Assert.IsFalse(QuestGuideCatalog.Empty.HasTalkDetector(300));
        }

        // ------------------------------------------------------------------ the pure planner and the evaluator

        /// <summary>greet (stamp) -> talk to 300 or 301 -> shortcut talk (optional) to 305 -> finish (stamp).</summary>
        private static QuestGuide Chain(int realm = 0, string resetOn = null)
            => Guide("G", new[]
            {
                Step("greet", Stamp("Greeted")),
                Step("talk", TalkDet(300, 301)),
                Step("side", TalkDet(305), optional: true),
                Step("last", Stamp("Finished")),
            }, complete: Stamp("AllDone"), realm: realm, resetOn: resetOn);

        private static string[] Stamps(IReadOnlyList<DetectorWrite> w) => w.Select(x => x.Stamp).ToArray();

        [TestMethod]
        public void Plan_WritesTheRow_ForEitherListedNpc_OnceReachable()
        {
            var g = Chain();
            var facts = new FakeTrackerFacts().Stamp("Greeted");

            CollectionAssert.AreEqual(new[] { "QuestTracker:G:talk" }, Stamps(QuestTrackerDetectors.Plan(g, facts, false, new DetectorTrigger.Talk(300, 0))));
            CollectionAssert.AreEqual(new[] { "QuestTracker:G:talk" }, Stamps(QuestTrackerDetectors.Plan(g, facts, false, new DetectorTrigger.Talk(301, 0))));
            Assert.AreEqual(0, QuestTrackerDetectors.Plan(g, facts, false, new DetectorTrigger.Talk(999, 0)).Count, "another npc");
        }

        [TestMethod]
        public void Plan_WritesNothing_WhileAnEarlierRequiredStepBlocks()
        {
            Assert.AreEqual(0, QuestTrackerDetectors.Plan(Chain(), new FakeTrackerFacts(), false, new DetectorTrigger.Talk(300, 0)).Count, "greet is not done");
        }

        [TestMethod]
        public void Plan_AnOptionalTalkStep_IsWritten_AndDoesNotBlockTheNextOne()
        {
            var g = Chain();
            var facts = new FakeTrackerFacts().Stamp("Greeted").Stamp("QuestTracker:G:talk");

            CollectionAssert.AreEqual(new[] { "QuestTracker:G:side" }, Stamps(QuestTrackerDetectors.Plan(g, facts, false, new DetectorTrigger.Talk(305, 0))));
        }

        [TestMethod]
        public void Plan_IsAMark_OnceHeldInThisRun_AndRestartsAStaleRow()
        {
            var g = Chain(resetOn: "Reset");
            var held = new FakeTrackerFacts().Stamp("Greeted", last: 2_000_000).Stamp("Reset", last: 1_000_000).Stamp("QuestTracker:G:talk", last: 2_000_000);

            Assert.AreEqual(0, QuestTrackerDetectors.Plan(g, held, false, new DetectorTrigger.Talk(300, 0)).Count, "already held in this run: nothing to do");

            var stale = new FakeTrackerFacts().Stamp("Greeted", last: 2_000_000).Stamp("Reset", last: 1_500_000).Stamp("QuestTracker:G:talk", last: 1_000_000);
            var plan = QuestTrackerDetectors.Plan(g, stale, false, new DetectorTrigger.Talk(300, 0));

            Assert.AreEqual(1, plan.Count);
            Assert.IsTrue(plan[0].EraseFirst, "a row from before the run start is erased first");
        }

        [TestMethod]
        public void Plan_RespectsTheGuideRealm_AsEnterDoes()
        {
            var facts = new FakeTrackerFacts().Stamp("Greeted");

            Assert.AreEqual(1, QuestTrackerDetectors.Plan(Chain(realm: 1), facts, false, new DetectorTrigger.Talk(300, 1)).Count);
            Assert.AreEqual(0, QuestTrackerDetectors.Plan(Chain(realm: 1), facts, false, new DetectorTrigger.Talk(300, 0)).Count, "retail realm, guide wants realm 1");
            Assert.AreEqual(0, QuestTrackerDetectors.Plan(Chain(), facts, false, new DetectorTrigger.Talk(300, 1)).Count, "the guide is retail");
        }

        [TestMethod]
        public void Plan_IgnoresALatchedGuide_AndACompleteOne()
        {
            var facts = new FakeTrackerFacts().Stamp("Greeted");

            Assert.AreEqual(0, QuestTrackerDetectors.Plan(Chain(), facts, latched: true, new DetectorTrigger.Talk(300, 0)).Count);
            Assert.AreEqual(0, QuestTrackerDetectors.Plan(Chain(), new FakeTrackerFacts().Stamp("AllDone"), false, new DetectorTrigger.Talk(300, 0)).Count);
        }

        [TestMethod]
        public void Evaluator_ARowMakesTheStepDone_AndCarriesEarlierStepsForward()
        {
            var g = Chain();
            var ev = QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts().Stamp("QuestTracker:G:talk"));

            Assert.AreEqual(QuestStepState.Done, ev.Steps[0].State, "greet is carried by the later step");
            Assert.AreEqual(QuestStepState.Done, ev.Steps[1].State);
            Assert.AreEqual(QuestStepState.Current, ev.Steps[3].State);

            var none = QuestTrackerEvaluator.Evaluate(g, new FakeTrackerFacts().Stamp("Greeted"));
            Assert.AreEqual(QuestStepState.Current, none.Steps[1].State, "no row, not done");
        }

        // ------------------------------------------------------------------ the Player hook, end to end

        private static readonly string[] DerivedRows = { "QuestTracker:G:talk", "QuestTracker:G:side" };

        [TestInitialize]
        public void SeedWorldQuests()
        {
            foreach (var name in DerivedRows)
                ACE.Database.DatabaseManager.World.AddCachedQuest(new ACE.Database.Models.World.Quest { Name = name, MaxSolves = -1, MinDelta = 0 });
        }

        [TestCleanup]
        public void ClearWorldQuests()
        {
            foreach (var name in DerivedRows)
                ACE.Database.DatabaseManager.World.ClearCachedQuest(name);
        }

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "ephemeralPositions")]
        private static extern ref Dictionary<PositionType, ACE.Entity.Position> EphemeralPositions(WorldObject wo);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "positionCache")]
        private static extern ref Dictionary<PositionType, ACE.Entity.Position> PositionCache(WorldObject wo);

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "OnQuestTrackerTalk")]
        private static extern void Talk(Player player, int npcWcid, int realm);

        private static Player Bare()
        {
            var p = QuestStatusPlayerKit.BarePlayer();
            EphemeralPositions(p) = new Dictionary<PositionType, ACE.Entity.Position>();
            PositionCache(p) = new Dictionary<PositionType, ACE.Entity.Position>();
            return p;
        }

        private static bool Has(Player p, string quest) => p.QuestManager.GetQuest(quest) != null;

        private static void With(QuestGuide guide, Action body)
        {
            var prior = QuestGuideCatalog.Current;
            var priorEnabled = PropertyManager.GetBool("quest_tracker_enabled").Item;

            try
            {
                QuestGuideCatalog.SetCurrent(Catalog(guide));
                body();
            }
            finally
            {
                QuestGuideCatalog.SetCurrent(prior);
                PropertyManager.ModifyBool("quest_tracker_enabled", priorEnabled);
            }
        }

        [TestMethod]
        public void Player_Talk_WritesTheRow_OnlyForTheRightNpc_WhenReachable()
        {
            var p = Bare();

            With(Chain(), () =>
            {
                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|G");

                Talk(p, 300, 0);
                Assert.IsFalse(Has(p, "QuestTracker:G:talk"), "greet is not done: not reachable");

                QuestStatusPlayerKit.AddRow(p, "Greeted", 1, 1_000_000);

                Talk(p, 999, 0);
                Assert.IsFalse(Has(p, "QuestTracker:G:talk"), "wrong npc");

                Talk(p, 301, 0);
                Assert.AreEqual(1, p.QuestManager.GetQuest("QuestTracker:G:talk").NumTimesCompleted);

                Talk(p, 300, 0);
                Assert.AreEqual(1, p.QuestManager.GetQuest("QuestTracker:G:talk").NumTimesCompleted, "a mark: talking again does not count again");
            });
        }

        [TestMethod]
        public void Player_Talk_UsesTheRealmItWasCalledWith()
        {
            var p = Bare();

            With(Chain(realm: 1), () =>
            {
                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|G");
                QuestStatusPlayerKit.AddRow(p, "Greeted", 1, 1_000_000);

                Talk(p, 300, 0);
                Assert.IsFalse(Has(p, "QuestTracker:G:talk"), "spoke in retail");

                Talk(p, 300, 1);
                Assert.IsTrue(Has(p, "QuestTracker:G:talk"), "spoke in the guide's realm");
            });
        }

        [TestMethod]
        public void Player_Talk_IgnoresAGuideThatIsNotThePrimary_AndALatchedOne_AndTheKillSwitch()
        {
            var p = Bare();

            With(Chain(), () =>
            {
                QuestStatusPlayerKit.AddRow(p, "Greeted", 1, 1_000_000);

                Talk(p, 300, 0);
                Assert.IsFalse(Has(p, "QuestTracker:G:talk"), "no primary");

                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|Other");
                Talk(p, 300, 0);
                Assert.IsFalse(Has(p, "QuestTracker:G:talk"), "another primary");

                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|G|done");
                Talk(p, 300, 0);
                Assert.IsFalse(Has(p, "QuestTracker:G:talk"), "latched");

                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|G");
                PropertyManager.ModifyBool("quest_tracker_enabled", false);
                Talk(p, 300, 0);
                Assert.IsFalse(Has(p, "QuestTracker:G:talk"), "kill switch off");
            });
        }

        [TestMethod]
        public void Player_Talk_ByAMule_OrAPvpTemplatedPlayer_WritesNothing()
        {
            With(Chain(), () =>
            {
                var mule = Bare();
                QuestStatusPlayerKit.GiveBiota(mule);
                mule.SetProperty(PropertyString.QuestTrackerPrimary, "v1|G");
                QuestStatusPlayerKit.AddRow(mule, "Greeted", 1, 1_000_000);
                mule.IsMule = true;
                Talk(mule, 300, 0);
                Assert.IsFalse(Has(mule, "QuestTracker:G:talk"), "a mule makes no quest progress");

                var templated = Bare();
                QuestStatusPlayerKit.GiveBiota(templated);
                templated.SetProperty(PropertyString.QuestTrackerPrimary, "v1|G");
                QuestStatusPlayerKit.AddRow(templated, "Greeted", 1, 1_000_000);
                templated.SetProperty(PropertyString.PvpTemplateRestore, "x");
                Talk(templated, 300, 0);
                Assert.IsFalse(Has(templated, "QuestTracker:G:talk"), "a PvP template makes no quest progress");

                var plain = Bare();
                QuestStatusPlayerKit.GiveBiota(plain);
                plain.SetProperty(PropertyString.QuestTrackerPrimary, "v1|G");
                QuestStatusPlayerKit.AddRow(plain, "Greeted", 1, 1_000_000);
                Talk(plain, 300, 0);
                Assert.IsTrue(Has(plain, "QuestTracker:G:talk"), "control: the same setup without the mule or the template writes the row");
            });
        }

        /// <summary>True when the call got past the filters and reached the action queue, which a bare Player does not have.</summary>
        private static bool ReachedTheQueue(Player p, uint npc)
        {
            try
            {
                p.QueueQuestTrackerTalk(npc);
                return false;
            }
            catch
            {
                return true;
            }
        }

        [TestMethod]
        public void Player_Queueing_OnlyHappensForAPlayerWhoseTrackedGuideHasATalkStepForThatNpc()
        {
            With(Chain(), () =>
            {
                var p = Bare();

                Assert.IsFalse(ReachedTheQueue(p, 55555), "no guide names this npc");
                Assert.IsFalse(ReachedTheQueue(p, 300), "a guide names it, but this player tracks nothing");

                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|Other");
                Assert.IsFalse(ReachedTheQueue(p, 300), "tracking another guide");

                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|G|done");
                Assert.IsFalse(ReachedTheQueue(p, 300), "latched");

                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|G");
                Assert.IsFalse(ReachedTheQueue(p, 999), "tracking G, but G has no talk step for 999");
                Assert.IsTrue(ReachedTheQueue(p, 300), "control: tracking G, which has a talk step for 300, reaches the queue");
            });
        }

        [TestMethod]
        public void With_RestoresTheKillSwitchToItsPriorValue_NotToTrue()
        {
            var prior = PropertyManager.GetBool("quest_tracker_enabled").Item;

            try
            {
                PropertyManager.ModifyBool("quest_tracker_enabled", false);
                With(Chain(), () => PropertyManager.ModifyBool("quest_tracker_enabled", true));
                Assert.IsFalse(PropertyManager.GetBool("quest_tracker_enabled").Item);
            }
            finally
            {
                PropertyManager.ModifyBool("quest_tracker_enabled", prior);
            }
        }

        // ------------------------------------------------------------------ the call site

        private static string ReadSource(string relative)
        {
            var dir = AppContext.BaseDirectory;

            while (dir != null && !File.Exists(Path.Combine(dir, relative)))
                dir = Path.GetDirectoryName(dir);

            Assert.IsNotNull(dir, relative + " not found walking up from the test directory");
            return File.ReadAllText(Path.Combine(dir, relative)).Replace("\r\n", "\n");
        }

        [TestMethod]
        public void TheHook_IsOnTheActivationPath_OncePerUse_AfterTheUseGate_AndBeforeTheEmote()
        {
            var use = ReadSource("Source/ACE.Server/WorldObjects/WorldObject_Use.cs");
            var hook = Regex.Match(use, @"if \(player != null && this is Creature\)\s+player\.QueueQuestTrackerTalk\(WeenieClassId\);");

            Assert.IsTrue(hook.Success, "the one hook line");
            Assert.AreEqual(1, Regex.Matches(use, @"QueueQuestTrackerTalk\(").Count);
            Assert.IsTrue(hook.Index > use.IndexOf("var result = CheckUseRequirements(activator);", StringComparison.Ordinal), "a refused use does not tick");
            Assert.IsTrue(hook.Index < use.IndexOf("EmoteManager.OnUse(creature);", StringComparison.Ordinal), "an emote NPC counts, and the hook does not depend on the Use response flag");

            var player = ReadSource("Source/ACE.Server/WorldObjects/Player_QuestTracker.cs");
            var queue = player.Substring(player.IndexOf("public void QueueQuestTrackerTalk(", StringComparison.Ordinal));

            Assert.IsTrue(queue.IndexOf("HasTalkDetector(npcWcid)", StringComparison.Ordinal) < queue.IndexOf("EnqueueAction(", StringComparison.Ordinal), "the fast path comes first");
            StringAssert.Contains(queue, "TrackedWatchesTalk(tracked, npc)");
            StringAssert.Contains(queue, "Location?.RealmID");
        }
    }
}
