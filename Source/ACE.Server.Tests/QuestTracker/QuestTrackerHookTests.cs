using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

using ACE.Entity.Models;
using ACE.Server.Managers;
using ACE.Server.QuestTracker;
using ACE.Server.QuestStatus;
using ACE.Server.Tests.QuestStatus;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>
    /// The live hooks, driven through the REAL QuestManager, Container and WorldObject.SetStackSize code on a bare Player (no
    /// constructor), with the facts reading that player's real quest registry and pack. A player whose QuestTracker is null (every
    /// desktop session) must send nothing and must not throw.
    /// </summary>
    [TestClass]
    public class QuestTrackerHookTests
    {
        private const string StampName = "HookTrackerStamp";
        private const uint ItemWcid = 7_200_001;

        [ClassInitialize]
        public static void ClassInit(TestContext _) => DefaultPropertyManager.LoadDefaultProperties();

        /// <summary>Facts over a real player: the quest registry is the player's, the items are counted in a real pack.</summary>
        private sealed class PlayerFacts : FakeTrackerFacts
        {
            private readonly Player player;
            public readonly ACE.Server.WorldObjects.Container Pack = FakeQuestFacts.MakePack(102, 7);

            public PlayerFacts(Player player)
            {
                this.player = player;
                Pack.Container = player;
            }

            private ACE.Database.Models.Shard.CharacterPropertiesQuestRegistry Reg(string q)
                => player.Character.CharacterPropertiesQuestRegistry.FirstOrDefault(r => r.QuestName.Equals(q, StringComparison.OrdinalIgnoreCase));

            public override bool HasQuest(string questName) => Reg(questName) != null;
            public override int GetQuestSolves(string questName) => Reg(questName)?.NumTimesCompleted ?? 0;
            public override long GetQuestLastSolvedUnix(string questName) => Reg(questName)?.LastTimeCompleted ?? 0;
            public override long CountItems(uint wcid) => QuestStatusItemCount.Count(Pack, null, wcid);
        }

        private static (Player player, FeedRig rig, PlayerFacts facts) Subscribed(QuestGuide guide)
        {
            var player = QuestStatusPlayerKit.BarePlayer();
            var facts = new PlayerFacts(player);
            var rig = new FeedRig(facts: facts) { Catalog = Catalog(guide), Primary = "v1|" + guide.Id };
            player.QuestTracker = rig.Feed;
            rig.Tick();
            return (player, rig, facts);
        }

        private static QuestGuide StampGuide() => Guide("HookGuide", new[] { Step("a", Stamp(StampName)), Step("b", Item((int)ItemWcid)) });

        // ------------------------------------------------------------------ QuestManager (the real code)

        [TestMethod]
        public void QuestManager_Erase_Decrement_EraseAll_ReachTheFeed_WhenTheStampIsInTheGuide()
        {
            var (player, rig, _) = Subscribed(StampGuide());
            var qm = new QuestManager(player);

            QuestStatusPlayerKit.AddRow(player, StampName, 2, 1_000_000);
            Assert.IsFalse(rig.Feed.IsDirty);

            qm.Decrement(StampName);
            Assert.IsTrue(rig.Feed.IsDirty, "Decrement");
            rig.Tick(300);
            Assert.IsFalse(rig.Feed.IsDirty);

            qm.Erase(StampName);
            Assert.IsTrue(rig.Feed.IsDirty, "Erase");
            rig.Tick(300);

            QuestStatusPlayerKit.AddRow(player, StampName, 1, 1_000_000);
            qm.EraseAll();
            Assert.IsTrue(rig.Feed.IsDirty, "EraseAll");
        }

        [TestMethod]
        public void QuestManager_AStampOutsideTheGuide_IsIgnored()
        {
            var (player, rig, _) = Subscribed(StampGuide());
            var qm = new QuestManager(player);

            QuestStatusPlayerKit.AddRow(player, "SomeOtherQuest", 2, 1_000_000);
            qm.Decrement("SomeOtherQuest");
            qm.Erase("SomeOtherQuest");
            QuestStatusPlayerKit.AddRow(player, "SomeOtherQuest", 1, 1_000_000);
            qm.EraseAll();

            Assert.IsFalse(rig.Feed.IsDirty, "none of those stamps is read by the guide");
        }

        [TestMethod]
        public void QuestManager_AFlushAfterTheHook_SendsTheNewChecklist()
        {
            var (player, rig, _) = Subscribed(StampGuide());
            var before = rig.Sent.Count;

            QuestStatusPlayerKit.AddRow(player, StampName, 3, 1_000_000);
            new QuestManager(player).Decrement(StampName);   // 3 -> 2, the row stays
            rig.Tick(300);

            Assert.AreEqual(before + 1, rig.Sent.Count);
            Assert.AreEqual(ACE.Server.QuestTracker.QuestStepState.Done, rig.Decode().Steps[0].State);
        }

        // ------------------------------------------------------------------ items (the real code)

        [TestMethod]
        public void Container_AddAndRemove_UnderThePlayer_ReachTheFeed_OnlyForAGuideItem()
        {
            var (_, rig, facts) = Subscribed(StampGuide());

            var other = FakeVaultWorld.MakeStack(1234, 1, 100);
            Assert.IsTrue(facts.Pack.TryAddToInventory(other));
            Assert.IsFalse(rig.Feed.IsDirty, "an item the guide does not read");

            var stack = FakeVaultWorld.MakeStack(ItemWcid, 1, 100);
            Assert.IsTrue(facts.Pack.TryAddToInventory(stack));
            Assert.IsTrue(rig.Feed.IsDirty, "add");
            rig.Tick(300);
            Assert.AreEqual(ACE.Server.QuestTracker.QuestStepState.Done, rig.Decode().Steps[1].State, "the item is counted by the real pack");

            Assert.IsTrue(facts.Pack.TryRemoveFromInventory(stack.Guid));
            Assert.IsTrue(rig.Feed.IsDirty, "remove");
        }

        [TestMethod]
        public void SetStackSize_UnderThePlayer_ReachesTheFeed()
        {
            var (player, rig, facts) = Subscribed(StampGuide());

            var stack = FakeVaultWorld.MakeStack(ItemWcid, 1, 100);
            stack.Container = player;
            stack.SetStackSize(5);

            Assert.IsTrue(rig.Feed.IsDirty);
        }

        [TestMethod]
        public void ABagMoving_DirtiesTheFeed_WhenTheGuideReadsAnyItem_AndNotOtherwise()
        {
            var (_, rig, facts) = Subscribed(StampGuide());
            var bag = FakeQuestFacts.MakePack(3, 0);
            Assert.IsTrue(facts.Pack.TryAddToInventory(bag));
            Assert.IsTrue(rig.Feed.IsDirty, "a container moved in changes the counts of everything inside it");

            var (_, rigNoItems, factsNoItems) = Subscribed(Guide("NoItems", new[] { Step("a", Stamp(StampName)) }));
            Assert.IsTrue(factsNoItems.Pack.TryAddToInventory(FakeQuestFacts.MakePack(3, 0)));
            Assert.IsFalse(rigNoItems.Feed.IsDirty, "this guide reads no item");
        }

        // ------------------------------------------------------------------ the desktop invariant

        [TestMethod]
        public void NoTracker_EveryHookRunsWithoutThrowing_AndNothingCreatesATracker()
        {
            var player = QuestStatusPlayerKit.BarePlayer();
            Assert.IsNull(player.QuestTracker);

            // A subscribed bystander: nothing a tracker-less player does may reach it.
            var (_, bystander, _) = Subscribed(StampGuide());
            var sent = bystander.Sent.Count;

            QuestStatusPlayerKit.AddRow(player, StampName, 2, 1_000_000);
            var qm = new QuestManager(player);
            qm.Decrement(StampName);
            qm.Erase(StampName);
            QuestStatusPlayerKit.AddRow(player, StampName, 1, 1_000_000);
            qm.EraseAll();

            var pack = FakeQuestFacts.MakePack(10, 0);
            pack.Container = player;
            var stack = FakeVaultWorld.MakeStack(ItemWcid, 1, 100);
            Assert.IsTrue(pack.TryAddToInventory(stack));
            stack.SetStackSize(5);
            Assert.IsTrue(pack.TryRemoveFromInventory(stack.Guid));

            var worn = FakeVaultWorld.MakeStack(ItemWcid, 1, 100);
            worn.Wielder = player;
            worn.SetStackSize(3);

            Assert.IsNull(player.QuestTracker, "no hook creates a tracker");
            Assert.IsFalse(bystander.Feed.IsDirty);
            bystander.Tick(6000);
            Assert.AreEqual(sent, bystander.Sent.Count);
        }

        [TestMethod]
        public void NoTracker_RequestsAndFlushAreInert()
        {
            var player = QuestStatusPlayerKit.BarePlayer();

            foreach (QuestTrackerOp op in Enum.GetValues(typeof(QuestTrackerOp)))
                player.OnQuestTrackerRequest(new QuestTrackerRequest(op, 0, "x"));

            player.QuestTracker?.Flush();
            Assert.IsNull(player.QuestTracker);
            Assert.IsFalse(player.QuestTrackerSubscribed);
        }

        [TestMethod]
        public void OnlyTheSubscribeHandler_CreatesAFeed_AndOnlyTheFeedSends()
        {
            var server = ServerSourceFiles().ToList();

            var sends = server.Where(f => File.ReadAllText(f).Contains("new GameMessageQuestTrackerUpdate(")).Select(Path.GetFileName).ToList();
            CollectionAssert.AreEquivalent(new[] { "Player_QuestTracker.cs" }, sends, "an update is only built inside the feed's send delegate");

            var feeds = server.Where(f => File.ReadAllText(f).Contains("new QuestTrackerFeed(")).Select(Path.GetFileName).ToList();
            CollectionAssert.AreEquivalent(new[] { "Player_QuestTracker.cs" }, feeds);

            var subscribers = server.Where(f => File.ReadAllText(f).Contains(".OnQuestTrackerSubscribe(")).Select(Path.GetFileName).ToList();
            CollectionAssert.AreEquivalent(new[] { "DreamWeaveQuestTrackerHandler.cs" }, subscribers, "only a Subscribe message creates a feed");

            var assigns = server.Where(f => Regex.IsMatch(File.ReadAllText(f), @"\bQuestTracker\s*=[^=>]")).Select(Path.GetFileName).ToList();
            Assert.AreEqual(0, assigns.Count, "nothing in the server assigns Player.QuestTracker directly: " + string.Join(", ", assigns));
        }

        // ------------------------------------------------------------------ the hook census

        [TestMethod]
        public void QuestManager_EveryRegistryWriteSite_HasTheTrackerHookRightAfterTheStatusHook()
        {
            var lines = SourceLines("Source/ACE.Server/Managers/QuestManager.cs");
            var sites = Enumerable.Range(0, lines.Length).Where(i => lines[i].Contains("player.ContractManager.NotifyOfQuestUpdate(")).ToList();

            Assert.AreEqual(7, sites.Count, "the 7 quest-registry write sites");

            foreach (var i in sites)
            {
                var status = lines[i + 1].Trim();
                var tracker = lines[i + 2].Trim();

                Assert.IsTrue(status.StartsWith("player.QuestStatus?.OnQuest"), $"QuestManager.cs:{i + 2}: {status}");

                // A single-stamp site goes through Player.OnQuestTrackerStamp (feed, or the desktop latch); the erase-all site keeps the feed hook.
                var expected = status.StartsWith("player.QuestStatus?.OnQuestChanged(")
                    ? status.Replace("player.QuestStatus?.OnQuestChanged(", "player.OnQuestTrackerStamp(")
                    : status.Replace("QuestStatus?", "QuestTracker?");

                Assert.AreEqual(expected, tracker, $"QuestManager.cs:{i + 3} must carry the tracker hook with the same argument");
            }

            Assert.AreEqual(6, lines.Count(l => l.Contains("player.OnQuestTrackerStamp(")), "exactly one hook per single-stamp site");
            Assert.AreEqual(1, lines.Count(l => l.Contains("player.QuestTracker?.OnQuestsChanged(")), "the erase-all site");
        }

        [TestMethod]
        public void ItemSites_EachQuestStatusItemHook_HasATrackerHookOnTheNextLine()
        {
            foreach (var file in new[] { "Container.cs", "Player_Inventory.cs", "WorldObject_Properties.cs" })
            {
                var lines = SourceLines("Source/ACE.Server/WorldObjects/" + file);
                var sites = Enumerable.Range(0, lines.Length).Where(i => lines[i].Contains("QuestStatus?.OnItemChanged(")).ToList();

                foreach (var i in sites)
                    Assert.AreEqual(lines[i].Trim().Replace("QuestStatus?.OnItemChanged(", "OnQuestTrackerItemChanged("), lines[i + 1].Trim(), $"{file}:{i + 2}");

                // Player.OnQuestTrackerItemChanged hands the item to the web feed and asks for a step-latch pass
                Assert.AreEqual(sites.Count, lines.Count(l => l.Contains("OnQuestTrackerItemChanged(")), file);
            }

            var total = new[] { "Container.cs", "Player_Inventory.cs", "WorldObject_Properties.cs" }
                .Sum(f => SourceLines("Source/ACE.Server/WorldObjects/" + f).Count(l => l.Contains("OnQuestTrackerItemChanged(")));
            Assert.AreEqual(4, total, "the four item sites: Container x2, Player_Inventory, WorldObject_Properties");
        }

        [TestMethod]
        public void Tick_FlushesTheTrackerRightAfterTheQuestStatusFlush()
        {
            var tick = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_Tick.cs"), "public void Player_Tick(");
            var status = tick.IndexOf("QuestStatus?.Flush();", StringComparison.Ordinal);
            var tracker = tick.IndexOf("QuestTracker?.Flush();", StringComparison.Ordinal);

            Assert.IsTrue(status >= 0 && tracker > status, "the tracker flushes on the player's tick, after QuestStatus");
            Assert.AreEqual(1, Regex.Matches(tick, @"QuestTracker\?\.Flush\(\)").Count);
        }

        // ------------------------------------------------------------------ helpers

        private static string[] SourceLines(string repoRelative) => File.ReadAllLines(RepoFile(repoRelative));

        private static string RepoFile(string repoRelative)
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);

            while (dir != null)
            {
                var candidate = Path.Combine(dir.FullName, repoRelative.Replace('/', Path.DirectorySeparatorChar));

                if (File.Exists(candidate))
                    return candidate;

                dir = dir.Parent;
            }

            throw new FileNotFoundException("Could not find " + repoRelative + " by walking up from " + AppContext.BaseDirectory);
        }

        private static System.Collections.Generic.IEnumerable<string> ServerSourceFiles()
        {
            var root = Path.GetDirectoryName(RepoFile("Source/ACE.Server/ACE.Server.csproj"));
            return Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
                .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar) && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar));
        }
    }
}
