using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Entity.Enum;
using ACE.Entity.Models;
using ACE.Server.QuestStatus;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;
using ACE.Server.WorldObjects.Managers;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestStatus
{
    /// <summary>
    /// The second round of hook paths: the live stack merge (Player.AdjustStack), the teleport-flush forget path, the
    /// EmoteManager unwind driven for real, and the cost of every hook for an UNSUBSCRIBED player (zero bytes).
    /// </summary>
    [TestClass]
    public class QuestStatusHookPathTests
    {
        private const uint G1 = 0x80000001;
        private const string Q = "HookPathQuest";
        private const uint Item = 7_100_002;

        private static (Player player, RegistryFacts facts, TrackerRig rig) Subscribed(List<PropertiesEmote> emotes, uint guid = G1)
        {
            var player = QuestStatusPlayerKit.BarePlayer();
            var facts = new RegistryFacts(player, Q, Q + "Done");
            facts.MainPack.Container = player;
            var rig = new TrackerRig(facts, null, 1, new FakeCandidate { Guid = guid, Emotes = emotes });
            player.QuestStatus = rig.Tracker;
            return (player, facts, rig);
        }

        // ---------------------------------------------------------------- F2: the live merge path

        [TestMethod]
        public void AdjustStack_FivePlusFiveMerge_FlipsToTurnIn_WithNoAddEvent()
        {
            var (player, facts, rig) = Subscribed(QuestStatusTrackerTests.BulkHeartNpc());

            var stack = FakeVaultWorld.MakeStack(QuestStatusTrackerTests.Heart, 5, 1000);
            facts.MainPack.Container = null; // place the first 5 without any hook firing
            Assert.IsTrue(facts.MainPack.TryAddToInventory(stack));
            facts.MainPack.Container = player;

            rig.Tracker.Flush();
            CollectionAssert.AreEqual(Hex.Bytes("01000000 00 00 0000 40420F00"), rig.Last, "5 hearts: no entry");

            var inventoryBefore = facts.MainPack.Inventory.Count;

            // HandleActionStackableMerge (a ground pickup landing on an existing stack) does exactly this.
            Assert.IsTrue(QuestStatusPlayerKit.AdjustStack(player, stack, 5, facts.MainPack, null));

            Assert.AreEqual(10, stack.StackSize);
            Assert.AreEqual(inventoryBefore, facts.MainPack.Inventory.Count, "no add happened");
            rig.FlushAfter(250);

            Assert.AreEqual(2, rig.Sent.Count, "the AdjustStack hook must reach the tracker");
            CollectionAssert.AreEqual(Hex.Bytes("01000000 01 00 0100 40420F00   0600 01000080 03 00"), rig.Last, Hex.Of(rig.Last));
        }

        [TestMethod]
        public void AdjustStack_And_TeleportFlushForget_Hooks_ArePinned()
        {
            var inventory = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_Inventory.cs"), "private bool AdjustStack(");
            var update = inventory.IndexOf("stack.StackSize += amount;", StringComparison.Ordinal);
            var hook = inventory.IndexOf("QuestStatus?.OnItemChanged(stack);", StringComparison.Ordinal);
            Assert.IsTrue(update >= 0 && hook > update, "AdjustStack notifies after the stack size changed");

            var forget = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_TeleportFlush.cs"), "private void ForgetObjectAndEquipped(");
            StringAssert.Contains(forget, "QuestStatus?.OnForgotten(wo);", "the non-legacy teleport-flush arms forget through here, not RemoveTrackedObject");
        }

        [TestMethod]
        public void TeleportFlushForget_ForgetsTheCandidate_WithoutAMessage()
        {
            var npc = FakeVaultWorld.MakeStack(7_300_010, 1, 10);
            var (player, _, rig) = Subscribed(QuestStatusTrackerTests.QuestGiver(Q), npc.Guid.Full);
            rig.Tracker.Flush();
            CollectionAssert.AreEqual(Hex.Bytes("01000000 00 00 0100 40420F00   0600" + GuidHex(npc.Guid.Full) + "01 00"), rig.Last, Hex.Of(rig.Last));

            // The non-legacy teleport-flush arms forget through here, never through RemoveTrackedObject.
            QuestStatusPlayerKit.ForgetObjectAndEquipped(player, npc);
            rig.FlushAfter(250);

            Assert.IsFalse(rig.Tracker.CandidateGuids.Contains(npc.Guid.Full), "the forget hook must reach the tracker");

            QuestStatusPlayerKit.AddRow(player, Q, 1, 1_000_000);
            rig.Tracker.OnQuestChanged(Q);
            rig.FlushAfter(250);

            Assert.AreEqual(1, rig.Sent.Count, "no message for the forget, none after it");
        }

        // ---------------------------------------------------------------- EmoteManager driven for real

        private static PropertiesEmote Set(params EmoteType[] types)
        {
            var set = new PropertiesEmote { Category = EmoteCategory.Use, Probability = 1f };
            foreach (var t in types)
                set.PropertiesEmoteAction.Add(new PropertiesEmoteAction { Type = (uint)t, Message = "hello" });
            return set;
        }

        [TestMethod]
        public void EmoteChain_FiresTheHookOncePerChain_WhenItUnwindsToZero()
        {
            var npc = FakeVaultWorld.MakeStack(7_300_001, 1, 10);
            var (player, _, rig) = Subscribed(QuestStatusTrackerTests.QuestGiver(Q), npc.Guid.Full);
            QuestStatusPlayerKit.AddRow(player, Q, 1, 1_000_000);
            rig.Tracker.Flush();
            CollectionAssert.AreEqual(Hex.Bytes("01000000 00 00 0100 40420F00   0600" + GuidHex(npc.Guid.Full) + "02 00"), rig.Last, Hex.Of(rig.Last));

            var emotes = new EmoteManager(npc);
            var before = rig.Tracker.QueuedEventCount;

            emotes.ExecuteEmoteSet(Set((EmoteType)9999, (EmoteType)9999), player);

            Assert.AreEqual(0, emotes.Nested);
            Assert.IsFalse(emotes.IsBusy);
            Assert.AreEqual(before + 1, rig.Tracker.QueuedEventCount, "one event per chain, not one per action");

            // The NPC's state changed during the "conversation" without a quest hook: the chain-end event re-checks it.
            player.Character.CharacterPropertiesQuestRegistry.Clear();
            rig.FlushAfter(250);

            CollectionAssert.AreEqual(Hex.Bytes("01000000 01 00 0100 40420F00   0600" + GuidHex(npc.Guid.Full) + "01 00"), rig.Last, Hex.Of(rig.Last));
        }

        [TestMethod]
        public void EmoteChain_ExceptionUnwind_AlsoFiresTheHook()
        {
            var npc = FakeVaultWorld.MakeStack(7_300_002, 1, 10);
            var (player, _, rig) = Subscribed(QuestStatusTrackerTests.QuestGiver(Q), npc.Guid.Full);
            rig.Tracker.Flush();

            var emotes = new EmoteManager(npc);
            var before = rig.Tracker.QueuedEventCount;

            // A Tell to a player with no session throws inside ExecuteEmote; DoEnqueue's catch unwinds the chain.
            emotes.ExecuteEmoteSet(Set(EmoteType.Tell, (EmoteType)9999), player);

            Assert.AreEqual(0, emotes.Nested);
            Assert.IsFalse(emotes.IsBusy);
            Assert.AreEqual(before + 1, rig.Tracker.QueuedEventCount);
        }

        private static string GuidHex(uint guid) => " " + Hex.Of(BitConverter.GetBytes(guid)) + " ";

        // ---------------------------------------------------------------- unsubscribed: nothing at all

        [TestMethod]
        public void Unsubscribed_EmoteChain_CreatesNoTracker_AndReachesNoOtherSession()
        {
            var player = QuestStatusPlayerKit.BarePlayer();
            var other = new TrackerRig(QuestStatusTrackerTests.GiverFacts(Q), null, 1, new FakeCandidate { Guid = G1, Emotes = QuestStatusTrackerTests.QuestGiver(Q) });
            other.Tracker.Flush();
            var otherQueued = other.Tracker.QueuedEventCount;

            var npc = FakeVaultWorld.MakeStack(7_300_003, 1, 10);
            var emotes = new EmoteManager(npc);
            emotes.ExecuteEmoteSet(Set((EmoteType)9999, (EmoteType)9999), player);
            emotes.ExecuteEmoteSet(Set(EmoteType.Tell), player);

            Assert.IsNull(player.QuestStatus);
            Assert.AreEqual(otherQueued, other.Tracker.QueuedEventCount);
            other.FlushAfter(6000);
            Assert.AreEqual(1, other.Sent.Count);
        }

        private const int Calls = 100_000;

        private static long Allocated(Action body)
        {
            for (var i = 0; i < 1000; i++)
                body(); // warm up (JIT, tiering, lazy statics)

            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < Calls; i++)
                body();
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }

        [TestMethod]
        public void Unsubscribed_SetStackSize_Hook_AllocatesNothing()
        {
            var player = QuestStatusPlayerKit.BarePlayer();

            var owned = FakeVaultWorld.MakeStack(Item, 1, 1000);
            owned.Container = player;
            var flip = false;
            var withPlayerRoot = Allocated(() => owned.SetStackSize((flip = !flip) ? 2 : 1));

            var loose = FakeVaultWorld.MakeStack(Item, 1, 1000);
            var noRoot = Allocated(() => loose.SetStackSize((flip = !flip) ? 2 : 1));

            Assert.AreEqual(noRoot, withPlayerRoot, "the hook line adds no allocation for an unsubscribed player");
            Assert.AreEqual(0, withPlayerRoot, $"{withPlayerRoot} bytes over {Calls} calls");
        }

        [TestMethod]
        public void Unsubscribed_AdjustStack_Hook_AllocatesNothing()
        {
            var player = QuestStatusPlayerKit.BarePlayer();
            var stack = FakeVaultWorld.MakeStack(Item, 5, 1000);
            var flip = false;

            var bytes = Allocated(() => QuestStatusPlayerKit.AdjustStack(player, stack, (flip = !flip) ? 1 : -1, null, null));

            Assert.AreEqual(0, bytes, $"{bytes} bytes over {Calls} calls");
            Assert.IsNull(player.QuestStatus);
        }

        [TestMethod]
        public void Unsubscribed_Container_Hook_AddsNoAllocation()
        {
            var player = QuestStatusPlayerKit.BarePlayer();

            var underPlayer = FakeQuestFacts.MakePack(10, 0);
            underPlayer.Container = player;
            var item1 = FakeVaultWorld.MakeStack(Item, 1, 1000);
            var withPlayerRoot = Allocated(() => { underPlayer.TryAddToInventory(item1); underPlayer.TryRemoveFromInventory(item1.Guid); });

            var loosePack = FakeQuestFacts.MakePack(10, 0);
            var item2 = FakeVaultWorld.MakeStack(Item, 1, 1000);
            var noRoot = Allocated(() => { loosePack.TryAddToInventory(item2); loosePack.TryRemoveFromInventory(item2.Guid); });

            // TryAddToInventory itself allocates (LINQ lists, about 1 KB per add/remove pair here), so the two arms are
            // compared. A real per-call allocation in the hook is at least one object (24+ bytes) per call; run-to-run
            // noise (tiering, pool growth) is a few KB in total. So "less than one byte per call" proves zero per call.
            var difference = Math.Abs(withPlayerRoot - noRoot);
            Assert.IsTrue(difference < Calls, $"the hook line adds no per-call allocation: under a player {withPlayerRoot} B, no root {noRoot} B, over {Calls} add/remove pairs");
            Assert.IsNull(player.QuestStatus);
        }
    }
}
