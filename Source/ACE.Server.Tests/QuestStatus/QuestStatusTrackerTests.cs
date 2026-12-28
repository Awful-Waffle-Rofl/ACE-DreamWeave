using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Entity.Enum;
using ACE.Entity.Models;
using ACE.Server.QuestStatus;
using ACE.Server.WebQuestStatus;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestStatus
{
    /// <summary>
    /// QuestStatusTracker over fakes: every assertion is on the encoded bytes a session would receive (the body after
    /// the opcode), written out by hand from Docs/WebClient/quest-status-v1.md where the message is small enough.
    /// Header: version u32, kind u8, reserved u8, count u16, serverNowUnix u32 (1_000_000 = 40 42 0F 00).
    /// Entry: length u16, guid u32, status u8, flags u8 [, flipAt u32, flipStatus u8] [, title str, hint str].
    /// </summary>
    [TestClass]
    public class QuestStatusTrackerTests
    {
        private const uint G1 = 0x80000001;
        private const uint G2 = 0x80000002;
        private const uint G3 = 0x00000003;
        private const string Q = "TrackerTestQuest";
        private const uint Item = 7_100_001;

        internal const uint GiverItem = 7_200_001;

        /// <summary>
        /// Talk to start (stamps the quest), then bring 10 GiverItems on a later Use; shaped like the evaluator tests'
        /// StartedHeartNpc. Not started: Available. Started and short of items: InProgress. Enough items: TurnIn.
        /// </summary>
        internal static List<PropertiesEmote> QuestGiver(string quest = Q) => E.List(
            E.Use(E.InqQuest(quest + "Done")),
            E.On(EmoteCategory.QuestSuccess, quest + "Done", E.Tell("thank you again")),
            E.On(EmoteCategory.QuestFailure, quest + "Done", E.InqQuest(quest)),
            E.On(EmoteCategory.QuestFailure, quest, E.Tell("will you bring me 10?"), E.Stamp(quest)),
            E.On(EmoteCategory.QuestSuccess, quest, E.InqOwns(quest + "Items", GiverItem, 10)),
            E.On(EmoteCategory.TestSuccess, quest + "Items", E.Take(GiverItem, 10), E.AwardXP(), E.Erase(quest), E.Stamp(quest + "Done")),
            E.On(EmoteCategory.TestFailure, quest + "Items", E.Tell("bring 10")));

        /// <summary>World quest rows for <see cref="QuestGiver"/>: each quest and its Done flag, one solve each.</summary>
        internal static FakeQuestFacts GiverFacts(params string[] quests)
        {
            var facts = new FakeQuestFacts();
            foreach (var q in quests)
                facts.WorldQuest(q, maxSolves: 1).WorldQuest(q + "Done", maxSolves: 1);
            return facts;
        }

        /// <summary>Takes one item and rewards it: TurnIn while the character holds one, else None.</summary>
        internal static List<PropertiesEmote> GiveNpc(uint wcid = Item) => E.List(E.Give(wcid, E.AwardXP()));

        internal const uint Heart = 7_000_001;
        internal const string HeartQuest = "ObsidianHeartsDelivered";

        /// <summary>Design section 10 shape A: Refuse on the heart -> InqOwnsItems 10 -> TakeItems 10 + award.</summary>
        internal static List<PropertiesEmote> BulkHeartNpc() => E.List(
            E.Refuse(Heart, E.InqOwns("Hearts10", Heart, 10)),
            E.On(EmoteCategory.TestSuccess, "Hearts10", E.Take(Heart, 10), E.AwardXP(), E.Stamp(HeartQuest)),
            E.On(EmoteCategory.TestFailure, "Hearts10", E.Tell("bring 10")));

        private static FakeCandidate Npc(uint guid, List<PropertiesEmote> emotes, QuestIndicatorSpec spec = null)
            => new FakeCandidate { Guid = guid, Emotes = emotes, Spec = spec ?? QuestIndicatorSpec.Default };

        // ---------------------------------------------------------------- snapshot

        [TestMethod]
        public void Snapshot_AfterSubscribe_CarriesOnlyNonNoneEntries()
        {
            var facts = GiverFacts(Q);
            var rig = new TrackerRig(facts, null, 1, Npc(G1, QuestGiver()), Npc(G2, GiveNpc()));

            rig.Tracker.Flush();

            Assert.AreEqual(1, rig.Sent.Count);
            CollectionAssert.AreEqual(
                Hex.Bytes("01000000 00 00 0100 40420F00   0600 01000080 01 00"),
                rig.Last, Hex.Of(rig.Last));
        }

        [TestMethod]
        public void Snapshot_IsSortedByUnsignedGuid_AndTextComesFromTheOverlayOnly()
        {
            var facts = GiverFacts(Q);
            var spec = QuestIndicatorSpec.Parse("v1|title=Hi|hint=Go");
            var rig = new TrackerRig(facts, null, 1, Npc(G1, QuestGiver()), Npc(G3, QuestGiver(), spec));

            rig.Tracker.Flush();

            CollectionAssert.AreEqual(
                Hex.Bytes("01000000 00 00 0200 40420F00" +
                          "   0E00 03000000 01 02 0200 4869 0200 476F" +
                          "   0600 01000080 01 00"),
                rig.Last, Hex.Of(rig.Last));
        }

        [TestMethod]
        public void NoMessageAtAll_WhenNothingChanged()
        {
            var facts = GiverFacts(Q);
            var rig = new TrackerRig(facts, null, 1, Npc(G1, QuestGiver()));

            rig.Tracker.Flush();
            rig.FlushAfter(250);
            rig.FlushAfter(250);
            rig.FlushAfter(6000); // the sweep re-evaluates, finds nothing new, sends nothing

            Assert.AreEqual(1, rig.Sent.Count);
        }

        // ---------------------------------------------------------------- delta

        [TestMethod]
        public void Delta_WhenADependencyQuestChanges()
        {
            var facts = GiverFacts(Q);
            var rig = new TrackerRig(facts, null, 1, Npc(G1, QuestGiver()), Npc(G2, QuestGiver("Other")));
            rig.Tracker.Flush();

            facts.Row(Q, 1);

            // Control: without the hook event nothing is re-evaluated before the 5 s sweep.
            rig.FlushAfter(250);
            Assert.AreEqual(1, rig.Sent.Count, "no event, no delta");

            rig.Tracker.OnQuestChanged(Q + "@some comment");
            rig.FlushAfter(250);

            Assert.AreEqual(2, rig.Sent.Count);
            CollectionAssert.AreEqual(
                Hex.Bytes("01000000 01 00 0100 40420F00   0600 01000080 02 00"),
                rig.Last, Hex.Of(rig.Last));
        }

        [TestMethod]
        public void UnrelatedQuestChange_SendsNothing()
        {
            var facts = GiverFacts(Q);
            var rig = new TrackerRig(facts, null, 1, Npc(G1, QuestGiver()));
            rig.Tracker.Flush();

            rig.Tracker.OnQuestChanged("SomethingElse");
            rig.FlushAfter(250);

            Assert.AreEqual(1, rig.Sent.Count);
        }

        [TestMethod]
        public void NoneRemoves_TheEntry()
        {
            var facts = new FakeQuestFacts();
            var held = facts.AddToPack(Item, 1);
            var rig = new TrackerRig(facts, null, 1, Npc(G1, GiveNpc()));
            rig.Tracker.Flush();

            CollectionAssert.AreEqual(Hex.Bytes("01000000 00 00 0100 40420F00   0600 01000080 03 00"), rig.Last, Hex.Of(rig.Last));

            Assert.IsTrue(facts.MainPack.TryRemoveFromInventory(held.Guid));
            rig.Tracker.OnItemChanged(Item);
            rig.FlushAfter(250);

            CollectionAssert.AreEqual(Hex.Bytes("01000000 01 00 0100 40420F00   0600 01000080 00 00"), rig.Last, Hex.Of(rig.Last));

            // Already removed: a second change to None sends nothing more.
            rig.Tracker.OnItemChanged(Item);
            rig.FlushAfter(250);
            Assert.AreEqual(2, rig.Sent.Count);
        }

        // ---------------------------------------------------------------- forget

        [TestMethod]
        public void Forget_SendsNoMessage_AndARecreateSendsAFreshEntry()
        {
            var facts = GiverFacts(Q);
            var npc = Npc(G1, QuestGiver());
            var rig = new TrackerRig(facts, null, 1, npc);
            rig.Tracker.Flush();

            rig.Tracker.OnForgotten(G1);
            rig.Held.Remove(npc); // the session no longer holds it (the 5 s sweep reconciles against this)
            rig.FlushAfter(250);
            facts.Row(Q, 1);
            rig.Tracker.OnQuestChanged(Q);
            rig.FlushAfter(6000);

            Assert.AreEqual(1, rig.Sent.Count, "a forgotten object is never mentioned again");

            rig.Held.Add(npc);
            rig.Tracker.Track(npc);
            rig.FlushAfter(250);

            Assert.AreEqual(2, rig.Sent.Count);
            CollectionAssert.AreEqual(Hex.Bytes("01000000 01 00 0100 40420F00   0600 01000080 02 00"), rig.Last, Hex.Of(rig.Last));
        }

        [TestMethod]
        public void ReTrack_WithoutAnObservedForget_ReSendsTheEntry()
        {
            var facts = GiverFacts(Q);
            var npc = Npc(G1, QuestGiver());
            var rig = new TrackerRig(facts, null, 1, npc);
            rig.Tracker.Flush();

            // A CreateObject after a DeleteObject the tracker never saw: the client dropped its entry, so it is sent again.
            rig.Tracker.Track(npc);
            rig.FlushAfter(250);

            Assert.AreEqual(2, rig.Sent.Count);
            CollectionAssert.AreEqual(Hex.Bytes("01000000 01 00 0100 40420F00   0600 01000080 01 00"), rig.Last, Hex.Of(rig.Last));
        }

        [TestMethod]
        public void Track_OfANoneObject_SendsNothing()
        {
            var facts = new FakeQuestFacts();
            var rig = new TrackerRig(facts, null, 1);
            rig.Tracker.Flush();
            Assert.AreEqual(Hex.Of(Hex.Bytes("01000000 00 00 0000 40420F00")), Hex.Of(rig.Last), "empty snapshot");

            rig.Tracker.Track(Npc(G1, GiveNpc()));
            rig.FlushAfter(250);

            Assert.AreEqual(1, rig.Sent.Count);
        }

        // ---------------------------------------------------------------- disabled

        [TestMethod]
        public void Disabled_ThenReEnable_SendsDisabledOnce_ThenASnapshot()
        {
            var facts = GiverFacts(Q);
            var rig = new TrackerRig(facts, null, 1, Npc(G1, QuestGiver()));
            rig.Tracker.Flush();

            rig.Enabled = false;
            rig.FlushAfter(250);
            CollectionAssert.AreEqual(Hex.Bytes("01000000 02 00 0000 40420F00"), rig.Last, Hex.Of(rig.Last));

            facts.Row(Q, 1);
            rig.Tracker.OnQuestChanged(Q);
            rig.FlushAfter(250);
            rig.FlushAfter(6000);
            Assert.AreEqual(2, rig.Sent.Count, "nothing more while disabled");

            rig.Enabled = true;
            rig.FlushAfter(250);

            Assert.AreEqual(3, rig.Sent.Count);
            CollectionAssert.AreEqual(Hex.Bytes("01000000 00 00 0100 40420F00   0600 01000080 02 00"), rig.Last, Hex.Of(rig.Last));
        }

        [TestMethod]
        public void Resubscribe_ForcesAFreshSnapshot_AndReseeds()
        {
            var facts = GiverFacts(Q);
            var rig = new TrackerRig(facts, null, 1, Npc(G1, QuestGiver()));
            rig.Tracker.Flush();

            rig.Held.Add(Npc(G3, QuestGiver()));
            rig.Tracker.RequestResync(1);
            rig.FlushAfter(250);

            Assert.AreEqual(2, rig.Sent.Count);
            CollectionAssert.AreEqual(
                Hex.Bytes("01000000 00 00 0200 40420F00   0600 03000000 01 00   0600 01000080 01 00"),
                rig.Last, Hex.Of(rig.Last));
        }

        [TestMethod]
        public void Version_IsMinOfRequestedAndOne()
        {
            var rig = new TrackerRig(new FakeQuestFacts(), null, 9);
            Assert.AreEqual(1u, rig.Tracker.Version);
        }

        // ---------------------------------------------------------------- flip

        [TestMethod]
        public void Flip_IsSent_AndTheServerReChecksAtFlipAt()
        {
            const string cd = "CooldownQuest";
            var facts = new FakeQuestFacts().WorldQuest(cd, minDelta: 600).WorldQuest(cd + "Done", maxSolves: 1).Row(cd, 1, lastCompleted: 1_000_000);
            var npc = QuestGiver(cd);
            var rig = new TrackerRig(facts, null, 1, Npc(G1, npc));

            rig.Tracker.Flush();

            // InProgress, FLIP at 1_000_600 (0x000F4498) to Available.
            CollectionAssert.AreEqual(
                Hex.Bytes("01000000 00 00 0100 40420F00   0B00 01000080 02 01 98440F00 01"),
                rig.Last, Hex.Of(rig.Last));

            facts.NowUnix = 1_000_599;
            rig.FlushAfter(250);
            Assert.AreEqual(1, rig.Sent.Count, "before flipAt: nothing");

            facts.NowUnix = 1_000_600;
            rig.FlushAfter(250);

            Assert.AreEqual(2, rig.Sent.Count, "the server re-checks at flipAt without any event");
            CollectionAssert.AreEqual(
                Hex.Bytes("01000000 01 00 0100 98440F00   0600 01000080 01 00"),
                rig.Last, Hex.Of(rig.Last));
        }

        // ---------------------------------------------------------------- coalescing and budget

        [TestMethod]
        public void Flush_IsCoalescedTo250ms_AndOneDeltaCarriesEveryChange()
        {
            var facts = GiverFacts(Q, "Q2");
            var rig = new TrackerRig(facts, null, 1, Npc(G1, QuestGiver()), Npc(G2, QuestGiver("Q2")));
            rig.Tracker.Flush();

            facts.Row(Q, 1);
            rig.Tracker.OnQuestChanged(Q);
            rig.FlushAfter(100);
            rig.FlushAfter(149);
            Assert.AreEqual(1, rig.Sent.Count, "inside 250 ms: no flush");

            facts.Row("Q2", 1);
            rig.Tracker.OnQuestChanged("Q2");
            rig.FlushAfter(1); // 250 ms after the snapshot flush

            Assert.AreEqual(2, rig.Sent.Count);
            CollectionAssert.AreEqual(
                Hex.Bytes("01000000 01 00 0200 40420F00   0600 01000080 02 00   0600 02000080 02 00"),
                rig.Last, Hex.Of(rig.Last));
        }

        [TestMethod]
        public void Budget_CarriesUnfinishedCandidatesOver_AndTheSnapshotWaitsForAllOfThem()
        {
            var facts = GiverFacts(Q);
            var rig = new TrackerRig(facts, TimeSpan.FromMilliseconds(2), 1, Npc(G1, QuestGiver()), Npc(G2, QuestGiver()), Npc(G3, QuestGiver()));
            rig.Clock.StepPerRead = 1; // every timestamp read = 1 ms later: two evaluations fit in 2 ms

            rig.Tracker.Flush();
            Assert.AreEqual(0, rig.Sent.Count, "two of three evaluated: no partial snapshot");

            rig.FlushAfter(250);

            Assert.AreEqual(1, rig.Sent.Count);
            CollectionAssert.AreEqual(
                Hex.Bytes("01000000 00 00 0300 40420F00   0600 03000000 01 00   0600 01000080 01 00   0600 02000080 01 00"),
                rig.Last, Hex.Of(rig.Last));
        }

        [TestMethod]
        public void Budget_LiveDeltas_AreSpreadOverFlushes_WithCarryOver()
        {
            var facts = GiverFacts(Q);
            var rig = new TrackerRig(facts, TimeSpan.FromMilliseconds(2), 1, Npc(G1, QuestGiver()), Npc(G2, QuestGiver()), Npc(G3, QuestGiver()));
            rig.Clock.StepPerRead = 1;
            rig.Tracker.Flush();
            rig.FlushAfter(250);
            Assert.AreEqual(1, rig.Sent.Count);

            facts.Row(Q, 1);
            rig.Tracker.OnQuestChanged(Q);
            rig.FlushAfter(250);
            rig.FlushAfter(250);

            Assert.AreEqual(3, rig.Sent.Count);
            var first = QuestStatusTestDecoder.Decode(rig.Sent[1]);
            var second = QuestStatusTestDecoder.Decode(rig.Sent[2]);
            Assert.AreEqual(2, first.Entries.Count);
            Assert.AreEqual(1, second.Entries.Count);
            CollectionAssert.AreEquivalent(new[] { G1, G2, G3 }, first.Entries.Concat(second.Entries).Select(e => e.Guid).ToList());
            Assert.IsTrue(first.Entries.Concat(second.Entries).All(e => e.Status == QuestMarker.InProgress));
        }

        [TestMethod]
        public void Snapshot_SplitsAt1024_OverflowContinuesAsDeltas()
        {
            var facts = GiverFacts(Q);
            var emotes = QuestGiver();
            var npcs = Enumerable.Range(1, 1030).Select(i => (IQuestStatusCandidate)Npc((uint)i, emotes)).ToArray();
            var rig = new TrackerRig(facts, null, 1, npcs);

            rig.Tracker.Flush();

            Assert.AreEqual(2, rig.Sent.Count);
            var snap = QuestStatusTestDecoder.Decode(rig.Sent[0]);
            var rest = QuestStatusTestDecoder.Decode(rig.Sent[1]);
            Assert.AreEqual((byte)QuestStatusKind.Snapshot, snap.Kind);
            Assert.AreEqual(1024, snap.Entries.Count);
            Assert.AreEqual(1u, snap.Entries[0].Guid);
            Assert.AreEqual((byte)QuestStatusKind.Delta, rest.Kind);
            CollectionAssert.AreEqual(Enumerable.Range(1025, 6).Select(i => (uint)i).ToList(), rest.Entries.Select(e => e.Guid).ToList());
        }

        // ---------------------------------------------------------------- design section 10 at tracker level

        [TestMethod]
        public void ShapeA_NineHearts_NoTurnIn_TenHearts_TurnIn()
        {
            var facts = new FakeQuestFacts().WorldQuest(HeartQuest);
            facts.AddToPack(Heart, 9);
            var rig = new TrackerRig(facts, null, 1, Npc(G1, BulkHeartNpc()));
            rig.Tracker.Flush();

            // 9 hearts: not a turn-in. The NPC stamps a quest, so it is grey (owner ruling), not absent.
            CollectionAssert.AreEqual(Hex.Bytes("01000000 00 00 0100 40420F00   0600 01000080 02 00"), rig.Last, "9 hearts: " + Hex.Of(rig.Last));

            facts.AddToPack(Heart, 1); // the 10th heart arrives as a new stack
            rig.Tracker.OnItemChanged(Heart);
            rig.FlushAfter(250);

            CollectionAssert.AreEqual(Hex.Bytes("01000000 01 00 0100 40420F00   0600 01000080 03 00"), rig.Last, Hex.Of(rig.Last));
        }

        [TestMethod]
        public void VaultHearts_DoNotCount()
        {
            var facts = new FakeQuestFacts().WorldQuest(HeartQuest);
            facts.AddToPack(Heart, 5);

            // The account vault is a separate store: a container that is not in the character's inventory tree.
            var vault = FakeQuestFacts.MakePack(100, 0);
            Assert.IsTrue(vault.TryAddToInventory(FakeVaultWorld.MakeStack(Heart, 10, 1000)));

            var rig = new TrackerRig(facts, null, 1, Npc(G1, BulkHeartNpc()));
            rig.Tracker.Flush();

            // 5 counted, so grey (a quest giver short of its hand-in); the 10 in the vault would make it green (03).
            CollectionAssert.AreEqual(Hex.Bytes("01000000 00 00 0100 40420F00   0600 01000080 02 00"), rig.Last, Hex.Of(rig.Last));
        }
    }
}
