using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

using ACE.Entity.Enum;
using ACE.Server.Managers;
using ACE.Server.QuestStatus;
using ACE.Server.QuestTracker;
using ACE.Server.Tests.QuestStatus;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestStatus.RewardKit;
using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>The optional curated "rewards" block of a guide: its lint, and what QuestRewardService (the runtime path) answers for it.</summary>
    [TestClass]
    public class QuestGuideRewardsTests
    {
        [ClassInitialize]
        public static void ClassInit(TestContext _) => DefaultPropertyManager.LoadDefaultProperties();

        private const string GoodText = """
        {
          "version": 1, "id": "TestGuide", "title": "Test Guide", "tier": "A",
          "level": { "min": 1 },
          "steps": [ { "id": "a", "text": "Do it.", "done": { "stamp": "DoneStamp" } } ],
          "complete": { "stamp": "DoneStamp" }
        }
        """;

        private static JsonObject WithRewards(string rewardsJson)
        {
            var o = JsonNode.Parse(GoodText) as JsonObject;
            o["rewards"] = JsonNode.Parse(rewardsJson);
            return o;
        }

        private static QuestGuideCatalog.ParseResult Run(string rewardsJson)
            => QuestGuideCatalog.ParseAndLint(WithRewards(rewardsJson).ToJsonString(), "TestGuide.json");

        private static void AssertDropped(string rewardsJson, string fragment)
        {
            var r = Run(rewardsJson);

            Assert.IsNull(r.Guide, $"expected '{fragment}' to drop the file");
            Assert.IsTrue(r.Diagnostics.Any(d => d.Contains(fragment)), $"no finding contains '{fragment}': {string.Join(" | ", r.Diagnostics)}");
        }

        [TestMethod]
        public void NoRewardsBlock_IsNull()
            => Assert.IsNull(QuestGuideCatalog.ParseAndLint(GoodText, "TestGuide.json").Guide.Rewards);

        [TestMethod]
        public void GoodBlocks_Parse()
        {
            var add = Run("""{ "mode": "add", "categories": ["ring", "xp"] }""").Guide.Rewards;
            Assert.AreEqual("add", add.Mode);
            Assert.AreEqual((uint)(QuestRewardCategory.Ring | QuestRewardCategory.Xp), add.Mask);

            var replace = Run("""{ "mode": "replace", "categories": [], "lines": ["A ring"] }""").Guide.Rewards;
            Assert.AreEqual(0u, replace.Mask);
            CollectionAssert.AreEqual(new[] { "A ring" }, replace.Lines.ToList());

            Assert.IsNotNull(Run("""{ "mode": "replace", "lines": ["64 bytes", "b", "c", "d"] }""").Guide);
            Assert.IsNotNull(Run("{ \"mode\": \"replace\", \"lines\": [\"" + new string('x', 64) + "\"] }").Guide);
        }

        [TestMethod]
        public void BadBlocks_AreRejected()
        {
            AssertDropped("""{ "categories": ["ring"] }""", "mode");
            AssertDropped("""{ "mode": "merge", "categories": ["ring"] }""", "must be add or replace");
            AssertDropped("""{ "mode": "add", "categories": ["ringz"] }""", "not a reward category token");
            AssertDropped("""{ "mode": "add", "categories": ["ring", "ring"] }""", "listed twice");
            AssertDropped("""{ "mode": "add", "categories": ["ring"], "lines": ["x"] }""", "not allowed under add");
            AssertDropped("""{ "mode": "replace", "categories": ["ring"] }""", "replace needs 1-4");
            AssertDropped("""{ "mode": "replace", "lines": ["1", "2", "3", "4", "5"] }""", "5 line(s)");
            AssertDropped("{ \"mode\": \"replace\", \"lines\": [\"" + new string('x', 65) + "\"] }", "is 65 bytes");
            AssertDropped("{ \"mode\": \"replace\", \"lines\": [\"caf" + (char)0xE9 + "\"] }", "printable ASCII");
            AssertDropped("""{ "mode": "add", "categories": ["ring"], "bogus": 1 }""", "unknown key 'bogus'");
            AssertDropped("""{ "mode": "add" }""", "empty under add");
            AssertDropped("""{ "mode": "replace", "lines": ["   "] }""", "must not be empty");
            AssertDropped("""{ "mode": "replace", "lines": ["a\tb"] }""", "printable ASCII");
        }

        // ---- the consumer: what the service the runtime calls answers ------------------------------------------------------

        private const uint Npc = 9001;

        private static QuestGuide GuideWith(QuestGuideRewards rewards)
            => Guide("Rewarded", new[] { Step("a", Stamp("DoneStamp")) }, complete: Stamp("DoneStamp"), giver: new QuestGuideGiver((int)Npc, "Giver"), rewards: rewards);

        private static QuestRewardBlock Answer(QuestGuideRewards rewards)
        {
            var guide = GuideWith(rewards);
            var catalog = Catalog(guide);
            var world = new FakeRewardWorld().Npc(Npc, false, Set(EmoteCategory.Use, null, Stmp("DoneStamp"), Xp(30000000)));
            var queue = new List<Action>();
            var service = new QuestRewardService(world, () => catalog, queue.Add);

            service.Get(guide);

            // A replace guide is answered at once and queues nothing; the others wait for the pass.
            if (queue.Count > 0)
                queue[0]();

            return service.Get(guide);
        }

        [TestMethod]
        public void Service_Replace_AnswersTheCuratedLinesAndMask_WithoutDeriving()
        {
            var block = Answer(new QuestGuideRewards("replace", new[] { "ring" }, new[] { "A rare ring" }));

            Assert.AreEqual(QuestRewardStatus.Derived, block.Status);
            Assert.AreEqual((QuestRewardFlags)0, block.Flags);
            CollectionAssert.AreEqual(new[] { "A rare ring" }, block.Lines.ToList());
            Assert.AreEqual((uint)QuestRewardCategory.Ring, block.Categories, "the derived Xp bit must not leak in: replace skips derivation");
        }

        [TestMethod]
        public void Service_Add_KeepsTheDerivedLines_AndOrsTheCategories()
        {
            var block = Answer(new QuestGuideRewards("add", new[] { "ring" }, Array.Empty<string>()));

            Assert.AreEqual(QuestRewardStatus.Derived, block.Status);
            CollectionAssert.AreEqual(new[] { "30,000,000 XP" }, block.Lines.ToList());
            Assert.AreEqual((uint)(QuestRewardCategory.Xp | QuestRewardCategory.Ring), block.Categories);
        }

        [TestMethod]
        public void Service_NoRewardsBlock_IsTheDerivedBlockUnchanged()
            => Assert.AreEqual((uint)QuestRewardCategory.Xp, Answer(null).Categories);

        [TestMethod]
        public void Service_Add_OnAnUnderivableGuide_StillCarriesTheCategories()
        {
            var guide = GuideWith(new QuestGuideRewards("add", new[] { "sigil" }, Array.Empty<string>()));
            var catalog = Catalog(guide);
            var queue = new List<Action>();
            var service = new QuestRewardService(new FakeRewardWorld(), () => catalog, queue.Add);

            service.Get(guide);
            queue[0]();
            var block = service.Get(guide);

            Assert.AreEqual(QuestRewardStatus.Unknown, block.Status);
            Assert.AreEqual((uint)QuestRewardCategory.Sigil, block.Categories);
        }

        // ---- JSON -> ParseAndLint -> service, the reload, the synchronous replace, and the shared function the review tool calls ----

        private static QuestGuide Parsed(string rewardsJson)
        {
            var r = Run(rewardsJson);
            Assert.IsNotNull(r.Guide, string.Join(" | ", r.Diagnostics));
            return r.Guide;
        }

        // The guide the JSON tests parse has stamp DoneStamp and no giver, so it derives Unknown unless the fake world is reached through a giver.
        private static FakeRewardWorld Paying()
            => new FakeRewardWorld().Npc(Npc, false, Set(EmoteCategory.Use, null, Stmp("DoneStamp"), Xp(30000000)));

        private static string WithGiver(string rewardsJson)
        {
            var o = WithRewards(rewardsJson);
            o["giver"] = JsonNode.Parse("{ \"wcid\": 9001, \"name\": \"Giver\" }");
            return o.ToJsonString();
        }

        private static QuestGuide ParsedWithGiver(string rewardsJson)
        {
            var r = QuestGuideCatalog.ParseAndLint(WithGiver(rewardsJson), "TestGuide.json");
            Assert.IsNotNull(r.Guide, string.Join(" | ", r.Diagnostics));
            return r.Guide;
        }

        private static QuestRewardBlock Serve(QuestRewardService service, List<Action> queue, QuestGuide guide)
        {
            service.Get(guide);

            while (queue.Count > 0)
            {
                var next = queue[0];
                queue.RemoveAt(0);
                next();
            }

            return service.Get(guide);
        }

        [TestMethod]
        public void Json_Replace_ReachesTheService()
        {
            var guide = ParsedWithGiver("""{ "mode": "replace", "categories": ["ring", "sigil"], "lines": ["Pack-paid ring", "A sigil"] }""");
            var queue = new List<Action>();
            var block = Serve(new QuestRewardService(Paying(), () => Catalog(guide), queue.Add), queue, guide);

            Assert.AreEqual(QuestRewardStatus.Derived, block.Status);
            CollectionAssert.AreEqual(new[] { "Pack-paid ring", "A sigil" }, block.Lines.ToList());
            Assert.AreEqual((uint)(QuestRewardCategory.Ring | QuestRewardCategory.Sigil), block.Categories);
        }

        [TestMethod]
        public void Json_Add_ReachesTheService()
        {
            var guide = ParsedWithGiver("""{ "mode": "add", "categories": ["Ring"] }""");
            var catalog = Catalog(guide);
            var queue = new List<Action>();
            var block = Serve(new QuestRewardService(Paying(), () => catalog, queue.Add), queue, guide);

            CollectionAssert.AreEqual(new[] { "30,000,000 XP" }, block.Lines.ToList());
            Assert.AreEqual((uint)(QuestRewardCategory.Xp | QuestRewardCategory.Ring), block.Categories);
        }

        [TestMethod]
        public void AReloadThatChangesTheRewardsBlock_IsServedTheNewBlock()
        {
            var first = ParsedWithGiver("""{ "mode": "add", "categories": ["ring"] }""");
            var catalog = Catalog(first);
            var queue = new List<Action>();
            var service = new QuestRewardService(Paying(), () => catalog, queue.Add);

            var before = Serve(service, queue, first);
            Assert.AreEqual((uint)(QuestRewardCategory.Xp | QuestRewardCategory.Ring), before.Categories);

            var epoch = service.Epoch;
            var second = ParsedWithGiver("""{ "mode": "replace", "categories": ["key"], "lines": ["A key"] }""");
            catalog = Catalog(second);

            var after = Serve(service, queue, second);
            CollectionAssert.AreEqual(new[] { "A key" }, after.Lines.ToList());
            Assert.AreEqual((uint)QuestRewardCategory.Key, after.Categories);
            Assert.AreEqual(epoch, service.Epoch, "a replace guide never waited for a pass, so nothing changed for the feed to re-send");

            var third = ParsedWithGiver("""{ "mode": "add", "categories": ["sigil"] }""");
            catalog = Catalog(third);
            Assert.AreEqual((uint)(QuestRewardCategory.Xp | QuestRewardCategory.Sigil), Serve(service, queue, third).Categories);
            Assert.AreNotEqual(epoch, service.Epoch);
        }

        [TestMethod]
        public void Service_Replace_IsAnsweredAtOnce_NeverPending_AndReadsNoDatabase()
        {
            var guide = ParsedWithGiver("""{ "mode": "replace", "lines": ["Pack-paid ring"] }""");
            var catalog = Catalog(guide);
            var queue = new List<Action>();
            var world = Paying();
            var service = new QuestRewardService(world, () => catalog, queue.Add);

            var block = service.Get(guide);

            Assert.AreEqual(QuestRewardStatus.Derived, block.Status);
            CollectionAssert.AreEqual(new[] { "Pack-paid ring" }, block.Lines.ToList());
            Assert.AreEqual(0, queue.Count, "no pass was queued for it");
            Assert.AreEqual(0, world.NpcCalls);
            Assert.AreEqual(0, world.ReverseCalls);
            Assert.AreSame(block, service.Get(guide), "cached");
        }

        [TestMethod]
        public void Service_Replace_OfAGuideNotInTheLiveCatalog_IsStillUnknown()
        {
            var guide = ParsedWithGiver("""{ "mode": "replace", "lines": ["Pack-paid ring"] }""");
            var service = new QuestRewardService(Paying(), () => Catalog(), Action_Discard);

            Assert.AreEqual(QuestRewardStatus.Unknown, service.Get(guide).Status);
        }

        private static void Action_Discard(Action _) { }

        [TestMethod]
        public void ForGuide_IsWhatTheReviewToolPrints_ForReplaceAddAndNone()
        {
            var world = Paying();

            var replace = QuestRewardSummary.ForGuide(ParsedWithGiver("""{ "mode": "replace", "categories": ["ring"], "lines": ["Pack-paid ring"] }"""), world, null, out var walked);
            Assert.IsNull(walked);
            Assert.AreEqual(QuestRewardStatus.Derived, replace.Status);
            CollectionAssert.AreEqual(new[] { "Pack-paid ring" }, replace.Lines.ToList());
            Assert.AreEqual((uint)QuestRewardCategory.Ring, replace.Categories);
            Assert.AreEqual(0, world.NpcCalls, "replace reads nothing");

            var add = QuestRewardSummary.ForGuide(ParsedWithGiver("""{ "mode": "add", "categories": ["ring"] }"""), world, null, out walked);
            CollectionAssert.AreEqual(new[] { "30,000,000 XP" }, add.Lines.ToList());
            Assert.AreEqual((uint)(QuestRewardCategory.Xp | QuestRewardCategory.Ring), add.Categories);
            Assert.IsNotNull(walked, "the tree view still gets the walked form for add");

            var none = QuestGuideCatalog.ParseAndLint(WithGiverNoRewards(), "TestGuide.json").Guide;
            Assert.AreEqual((uint)QuestRewardCategory.Xp, QuestRewardSummary.ForGuide(none, world, null, out _).Categories);
        }

        private static string WithGiverNoRewards()
        {
            var o = JsonNode.Parse(GoodText) as JsonObject;
            o["giver"] = JsonNode.Parse("{ \"wcid\": 9001, \"name\": \"Giver\" }");
            return o.ToJsonString();
        }
    }
}
