using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

using ACE.Server.Managers;
using ACE.Server.QuestStatus;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestStatus
{
    /// <summary>
    /// The live hooks, driven through the REAL QuestManager, Container and WorldObject.SetStackSize code on a bare
    /// Player (no constructor), with the tracker's sends captured as bytes. Each behavioural test fails when its hook
    /// line is deleted; the census tests pin every hook site and its null-conditional shape.
    /// </summary>
    [TestClass]
    public class QuestStatusHookTests
    {
        private const uint G1 = 0x80000001;
        private const string Q = "HookTestQuest";
        private const uint Item = 7_100_001;

        private static FakeCandidate Npc(uint guid, List<ACE.Entity.Models.PropertiesEmote> emotes) => new FakeCandidate { Guid = guid, Emotes = emotes };

        private static (Player player, RegistryFacts facts, TrackerRig rig) Subscribed(List<ACE.Entity.Models.PropertiesEmote> emotes)
        {
            var player = QuestStatusPlayerKit.BarePlayer();
            var facts = new RegistryFacts(player, Q, Q + "Done");

            // The facts' pack hangs off the player, exactly as a side pack does: its root owner is the player.
            facts.MainPack.Container = player;

            var rig = new TrackerRig(facts, null, 1, Npc(G1, emotes));
            player.QuestStatus = rig.Tracker;
            return (player, facts, rig);
        }

        // ---------------------------------------------------------------- QuestManager

        [TestMethod]
        public void QuestManager_Erase_DirtiesTheNpcThatReadsTheQuest()
        {
            var (player, _, rig) = Subscribed(QuestStatusTrackerTests.QuestGiver(Q));
            QuestStatusPlayerKit.AddRow(player, Q, 1, 1_000_000);
            rig.Tracker.Flush();
            CollectionAssert.AreEqual(Hex.Bytes("01000000 00 00 0100 40420F00   0600 01000080 02 00"), rig.Last, Hex.Of(rig.Last));

            new QuestManager(player).Erase(Q);
            rig.FlushAfter(250);

            Assert.AreEqual(2, rig.Sent.Count, "the Erase hook must reach the tracker");
            CollectionAssert.AreEqual(Hex.Bytes("01000000 01 00 0100 40420F00   0600 01000080 01 00"), rig.Last, Hex.Of(rig.Last));
        }

        [TestMethod]
        public void QuestManager_Decrement_DirtiesTheNpcThatReadsTheQuest()
        {
            var (player, _, rig) = Subscribed(QuestStatusTrackerTests.QuestGiver(Q));
            QuestStatusPlayerKit.AddRow(player, Q, 1, 1_000_000);
            rig.Tracker.Flush();

            new QuestManager(player).Decrement(Q);
            rig.FlushAfter(250);

            Assert.AreEqual(2, rig.Sent.Count, "the Decrement hook must reach the tracker");
            CollectionAssert.AreEqual(Hex.Bytes("01000000 01 00 0100 40420F00   0600 01000080 01 00"), rig.Last, Hex.Of(rig.Last));
        }

        [TestMethod]
        public void QuestManager_EraseAll_DirtiesTheNpcThatReadsTheQuest()
        {
            var (player, _, rig) = Subscribed(QuestStatusTrackerTests.QuestGiver(Q));
            QuestStatusPlayerKit.AddRow(player, Q, 1, 1_000_000);
            rig.Tracker.Flush();

            new QuestManager(player).EraseAll();
            rig.FlushAfter(250);

            Assert.AreEqual(2, rig.Sent.Count, "the EraseAll hook must reach the tracker");
            CollectionAssert.AreEqual(Hex.Bytes("01000000 01 00 0100 40420F00   0600 01000080 01 00"), rig.Last, Hex.Of(rig.Last));
        }

        [TestMethod]
        public void QuestManager_EveryNotifyOfQuestUpdateSite_HasItsHookOnTheNextLine()
        {
            var lines = SourceLines("Source/ACE.Server/Managers/QuestManager.cs");

            var sites = Enumerable.Range(0, lines.Length).Where(i => lines[i].Contains("player.ContractManager.NotifyOfQuestUpdate(")).ToList();
            Assert.AreEqual(7, sites.Count, "the 7 quest-registry write sites");

            foreach (var i in sites)
            {
                var next = lines[i + 1].Trim();
                var arg = Regex.Match(lines[i], @"NotifyOfQuestUpdate\((.+)\);").Groups[1].Value;

                var ok = next == $"player.QuestStatus?.OnQuestChanged({arg});" || next == "player.QuestStatus?.OnQuestsChanged(questNamesErased);";
                Assert.IsTrue(ok, $"QuestManager.cs:{i + 2} must carry the quest-status hook, found: {next}");
            }

            Assert.AreEqual(7, lines.Count(l => l.Contains("player.QuestStatus?.OnQuest")), "exactly one hook per site, nothing more");
        }

        // ---------------------------------------------------------------- Container

        [TestMethod]
        public void Container_AddAndRemove_UnderThePlayer_DirtyTheItemsNpcs()
        {
            var (_, facts, rig) = Subscribed(QuestStatusTrackerTests.GiveNpc(Item));
            rig.Tracker.Flush();
            CollectionAssert.AreEqual(Hex.Bytes("01000000 00 00 0000 40420F00"), rig.Last);

            var stack = FakeVaultWorld.MakeStack(Item, 1, 100);
            Assert.IsTrue(facts.MainPack.TryAddToInventory(stack));
            rig.FlushAfter(250);

            Assert.AreEqual(2, rig.Sent.Count, "the add hook must reach the tracker");
            CollectionAssert.AreEqual(Hex.Bytes("01000000 01 00 0100 40420F00   0600 01000080 03 00"), rig.Last, Hex.Of(rig.Last));

            Assert.IsTrue(facts.MainPack.TryRemoveFromInventory(stack.Guid));
            rig.FlushAfter(250);

            Assert.AreEqual(3, rig.Sent.Count, "the remove hook must reach the tracker");
            CollectionAssert.AreEqual(Hex.Bytes("01000000 01 00 0100 40420F00   0600 01000080 00 00"), rig.Last, Hex.Of(rig.Last));
        }

        [TestMethod]
        public void Container_NotUnderAPlayer_FiresNothing()
        {
            var (_, _, rig) = Subscribed(QuestStatusTrackerTests.GiveNpc(Item));
            rig.Tracker.Flush();

            var chest = FakeQuestFacts.MakePack(10, 0);
            var before = rig.Tracker.QueuedEventCount;
            Assert.IsTrue(chest.TryAddToInventory(FakeVaultWorld.MakeStack(Item, 1, 100)));

            Assert.AreEqual(before, rig.Tracker.QueuedEventCount);
        }

        // ---------------------------------------------------------------- SetStackSize

        /// <summary>
        /// SetStackSize is the stack-size path of splits, vendor sales and emote TakeItems; a live MERGE goes through
        /// Player.AdjustStack instead (see AdjustStack_FivePlusFiveMerge_FlipsToTurnIn_WithNoAddEvent).
        /// </summary>
        [TestMethod]
        public void SetStackSize_StackGrowth_FlipsToTurnIn_WithNoAddEvent()
        {
            var (player, facts, rig) = Subscribed(QuestStatusTrackerTests.BulkHeartNpc());

            var stack = FakeVaultWorld.MakeStack(QuestStatusTrackerTests.Heart, 5, 1000);
            facts.MainPack.Container = null; // place the first 5 without any hook firing
            Assert.IsTrue(facts.MainPack.TryAddToInventory(stack));
            facts.MainPack.Container = player;

            rig.Tracker.Flush();
            CollectionAssert.AreEqual(Hex.Bytes("01000000 00 00 0000 40420F00"), rig.Last, "5 hearts: no entry");

            var inventoryBefore = facts.MainPack.Inventory.Count;

            // Only the stack size changes; nothing is added to or removed from any container.
            stack.SetStackSize(10);

            Assert.AreEqual(inventoryBefore, facts.MainPack.Inventory.Count, "no add happened");
            rig.FlushAfter(250);

            Assert.AreEqual(2, rig.Sent.Count, "the SetStackSize hook must reach the tracker");
            CollectionAssert.AreEqual(Hex.Bytes("01000000 01 00 0100 40420F00   0600 01000080 03 00"), rig.Last, Hex.Of(rig.Last));
        }

        [TestMethod]
        public void SetStackSize_RootOwner_MainPackSidePackAndEquipped_AreThePlayer_AVaultIsNot()
        {
            var player = QuestStatusPlayerKit.BarePlayer();
            var rig = new TrackerRig(new FakeQuestFacts(), null, 1);
            player.QuestStatus = rig.Tracker;
            var baseline = rig.Tracker.QueuedEventCount;

            var inMain = FakeVaultWorld.MakeStack(Item, 1, 100);
            inMain.Container = player;
            inMain.SetStackSize(2);
            Assert.AreEqual(baseline + 1, rig.Tracker.QueuedEventCount, "main pack");

            var side = FakeQuestFacts.MakePack(10, 0);
            side.Container = player;
            var inSide = FakeVaultWorld.MakeStack(Item, 1, 100);
            inSide.Container = side;
            inSide.SetStackSize(2);
            Assert.AreEqual(baseline + 2, rig.Tracker.QueuedEventCount, "side pack");

            var worn = FakeVaultWorld.MakeStack(Item, 1, 100);
            worn.Wielder = player;
            worn.SetStackSize(2);
            Assert.AreEqual(baseline + 3, rig.Tracker.QueuedEventCount, "equipped (ammo)");

            var vault = FakeQuestFacts.MakePack(10, 0);
            var inVault = FakeVaultWorld.MakeStack(Item, 1, 100);
            inVault.Container = vault;
            inVault.SetStackSize(2);
            Assert.AreEqual(baseline + 3, rig.Tracker.QueuedEventCount, "a vault (or any non-player root) fires nothing");
        }

        // ---------------------------------------------------------------- EmoteManager / tracking / tick census

        [TestMethod]
        public void EmoteManager_EveryUnwindToZero_HasTheHook()
        {
            var lines = SourceLines("Source/ACE.Server/WorldObjects/Managers/EmoteManager.cs");
            const string hook = "if (Nested == 0) (targetObject as Player)?.QuestStatus?.OnEmoteChainFinished(WorldObject);";

            var unwinds = Enumerable.Range(0, lines.Length)
                .Where(i => lines[i].Trim() == "if (Nested == 0)" && lines[i + 1].Trim() == "IsBusy = false;")
                .ToList();

            Assert.AreEqual(4, unwinds.Count, "loop abort, exception, delayed end, immediate end");

            foreach (var i in unwinds)
                Assert.AreEqual(hook, lines[i + 2].Trim(), $"EmoteManager.cs:{i + 3}");

            Assert.AreEqual(4, lines.Count(l => l.Contains("QuestStatus")));
        }

        [TestMethod]
        public void EmoteChainFinished_ReEvaluatesThatNpcOnly()
        {
            var facts = QuestStatusTrackerTests.GiverFacts(Q, "Other");
            var rig = new TrackerRig(facts, null, 1, Npc(G1, QuestStatusTrackerTests.QuestGiver(Q)), Npc(0x80000002, QuestStatusTrackerTests.QuestGiver("Other")));
            rig.Tracker.Flush();

            facts.Row(Q, 1).Row("Other", 1);
            rig.Tracker.OnEmoteChainFinished(G1);
            rig.FlushAfter(250);

            CollectionAssert.AreEqual(Hex.Bytes("01000000 01 00 0100 40420F00   0600 01000080 02 00"), rig.Last, Hex.Of(rig.Last));
        }

        [TestMethod]
        public void Tracking_And_Tick_Hooks_ArePresent_NullConditional_AndInPlace()
        {
            var tracking = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_Tracking.cs");

            var track = PooledLootSourceText.MethodBody(tracking, "public void TrackObject(");
            var send = track.IndexOf("VisualEffectManager.SendTo(Session, worldObject, resend);", StringComparison.Ordinal);
            var hook = track.IndexOf("QuestStatus?.OnTracked(worldObject);", StringComparison.Ordinal);
            Assert.IsTrue(send >= 0 && hook > send, "TrackObject adds the candidate after the CreateObject went out");

            var remove = PooledLootSourceText.MethodBody(tracking, "public void RemoveTrackedObject(");
            Assert.IsTrue(remove.Contains("QuestStatus?.OnForgotten(wo);"), "RemoveTrackedObject forgets");

            var tick = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_Tick.cs"), "public void Player_Tick(");
            var run = tick.IndexOf("actionQueue.RunActions();", StringComparison.Ordinal);
            var drain = tick.IndexOf("DrainTeleportDeletes();", StringComparison.Ordinal);
            var flush = tick.IndexOf("QuestStatus?.Flush();", StringComparison.Ordinal);
            Assert.IsTrue(run >= 0 && drain > run && flush > drain, "Flush runs on the player's tick after RunActions (and after the drain, which must stay first)");

            var container = SourceLines("Source/ACE.Server/WorldObjects/Container.cs");
            Assert.AreEqual(2, container.Count(l => l.Trim().StartsWith("(this as Player ?? Container as Player)?.QuestStatus?.OnItemChanged(")));

            var props = SourceLines("Source/ACE.Server/WorldObjects/WorldObject_Properties.cs");
            Assert.AreEqual(1, props.Count(l => l.Trim() == "(Container as Player ?? Container?.Container as Player ?? Wielder as Player)?.QuestStatus?.OnItemChanged(this);"));
        }

        // ---------------------------------------------------------------- isolation (owner requirement)

        [TestMethod]
        public void Unsubscribed_Player_HooksSendNothing_AndAllocateNoTracker()
        {
            var player = QuestStatusPlayerKit.BarePlayer();
            Assert.IsNull(player.QuestStatus);

            // A subscribed bystander: nothing an unsubscribed player does may reach it.
            var other = new TrackerRig(QuestStatusTrackerTests.GiverFacts(Q), null, 1, Npc(G1, QuestStatusTrackerTests.QuestGiver(Q)));
            other.Tracker.Flush();
            var otherQueued = other.Tracker.QueuedEventCount;

            QuestStatusPlayerKit.AddRow(player, Q, 2, 1_000_000);
            var qm = new QuestManager(player);
            qm.Decrement(Q);
            qm.Erase(Q);
            QuestStatusPlayerKit.AddRow(player, Q, 1, 1_000_000);
            qm.EraseAll();

            var side = FakeQuestFacts.MakePack(10, 0);
            side.Container = player;
            var stack = FakeVaultWorld.MakeStack(Item, 1, 100);
            Assert.IsTrue(side.TryAddToInventory(stack));
            stack.SetStackSize(5);
            Assert.IsTrue(side.TryRemoveFromInventory(stack.Guid));

            var worn = FakeVaultWorld.MakeStack(Item, 1, 100);
            worn.Wielder = player;
            worn.SetStackSize(3);

            Assert.IsNull(player.QuestStatus, "no hook creates a tracker");
            Assert.AreEqual(otherQueued, other.Tracker.QueuedEventCount);
            other.FlushAfter(6000);
            Assert.AreEqual(1, other.Sent.Count);
        }

        [TestMethod]
        public void OnlyTheSubscribeHandler_CreatesATracker_AndOnlyATrackerSends()
        {
            var server = ServerSourceFiles().ToList();

            var sends = server.Where(f => File.ReadAllText(f).Contains("new GameMessageQuestStatusUpdate(")).Select(Path.GetFileName).ToList();
            CollectionAssert.AreEquivalent(new[] { "Player_QuestStatus.cs" }, sends, "a QuestStatusUpdate is only built inside the tracker's send delegate");

            var trackers = server.Where(f => File.ReadAllText(f).Contains("new QuestStatusTracker(")).Select(Path.GetFileName).ToList();
            CollectionAssert.AreEquivalent(new[] { "Player_QuestStatus.cs" }, trackers);

            var subscribers = server.Where(f => File.ReadAllText(f).Contains(".SubscribeQuestStatus")).Select(Path.GetFileName).ToList();
            CollectionAssert.AreEquivalent(new[] { "DreamWeaveQuestStatusHandler.cs" }, subscribers, "only a Subscribe message creates a tracker");

            var assigns = server.Where(f => Regex.IsMatch(File.ReadAllText(f), @"\bQuestStatus\s*=[^=]")).Select(Path.GetFileName).ToList();
            Assert.AreEqual(0, assigns.Count, "nothing in the server assigns Player.QuestStatus directly: " + string.Join(", ", assigns));
        }

        // ---------------------------------------------------------------- helpers

        private static string[] SourceLines(string repoRelative) => File.ReadAllLines(RepoFile(repoRelative));

        private static string RepoFile(string repoRelative)
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                var candidate = Path.Combine(dir.FullName, repoRelative);
                if (File.Exists(candidate))
                    return candidate;
                dir = dir.Parent;
            }

            Assert.Fail($"Could not find {repoRelative} by walking up from {AppContext.BaseDirectory}");
            return null;
        }

        private static IEnumerable<string> ServerSourceFiles()
        {
            var root = Path.GetDirectoryName(RepoFile("Source/ACE.Server/ACE.Server.csproj"));
            return Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
                .Where(f => !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar) && !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar));
        }
    }
}
