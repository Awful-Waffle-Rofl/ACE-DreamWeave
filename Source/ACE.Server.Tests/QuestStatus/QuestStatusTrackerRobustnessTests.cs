using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.QuestStatus;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestStatus
{
    /// <summary>
    /// The tracker under hostile conditions: hook floods and the queue cap, forget paths no hook sees, world quest rows
    /// that are not cached yet, a sweep backlog, failed sends, and the seed filter.
    /// </summary>
    [TestClass]
    public class QuestStatusTrackerRobustnessTests
    {
        private const uint G1 = 0x80000001;
        private const string Q = "RobustQuest";

        private static FakeCandidate Npc(uint guid, string quest = Q) => new FakeCandidate { Guid = guid, Emotes = QuestStatusTrackerTests.QuestGiver(quest) };

        // ---------------------------------------------------------------- F3: filter before enqueue, overflow ordering

        [TestMethod]
        public void OnTracked_NonCandidates_NeverTakeAQueueSlot()
        {
            var rig = new TrackerRig(new FakeQuestFacts());
            rig.Tracker.Flush();
            Assert.AreEqual(0, rig.Tracker.QueuedEventCount);

            for (var i = 0; i < 5000; i++)
                rig.Tracker.OnTracked(FakeVaultWorld.MakeStack(7_300_000, 1, 10));

            Assert.AreEqual(0, rig.Tracker.QueuedEventCount, "items are not creatures: filtered before the queue");

            // Positive control: a real non-player creature with emotes does queue; one without emotes does not.
            rig.Tracker.OnTracked(QuestStatusPlayerKit.NpcCreature(QuestStatusTrackerTests.QuestGiver(Q)));
            rig.Tracker.OnTracked(QuestStatusPlayerKit.NpcCreature(null));
            Assert.AreEqual(1, rig.Tracker.QueuedEventCount);
        }

        [TestMethod]
        public void QueueCap_Is4096_AndAnOverflowFlushEmptiesIt()
        {
            var rig = new TrackerRig(QuestStatusTrackerTests.GiverFacts(Q), null, 1, Npc(G1));
            rig.Tracker.Flush();

            for (var i = 0; i < 5000; i++)
                rig.Tracker.OnItemChanged(1u);

            Assert.AreEqual(QuestStatusTracker.MaxQueuedEvents, rig.Tracker.QueuedEventCount);

            rig.FlushAfter(250);

            Assert.AreEqual(0, rig.Tracker.QueuedEventCount);
            CollectionAssert.AreEquivalent(new[] { G1 }, rig.Tracker.CandidateGuids.ToList(), "re-seeded from what the session holds");
            Assert.AreEqual(1, rig.Sent.Count, "nothing changed, so the overflow re-evaluation sends nothing");
        }

        [TestMethod]
        public void Overflow_DiscardsTheQueueBeforeReseeding_SoAStaleTrackCannotResurrectAForgottenObject()
        {
            var rig = new TrackerRig(QuestStatusTrackerTests.GiverFacts(Q));
            rig.Tracker.Flush();
            Assert.AreEqual(1, rig.Sent.Count, "empty snapshot");

            rig.Tracker.Track(Npc(G1));           // queued
            for (var i = 0; i < 4200; i++)
                rig.Tracker.OnItemChanged(1u);     // fills the queue, then overflows
            rig.Tracker.OnForgotten(G1);           // dropped: the queue is full

            rig.FlushAfter(250);
            rig.FlushAfter(6000);

            Assert.AreEqual(1, rig.Sent.Count, "G1 is never announced");
            Assert.IsFalse(rig.Tracker.CandidateGuids.Contains(G1));
        }

        // ---------------------------------------------------------------- F4: sweep reconciles the candidate set

        [TestMethod]
        public void Sweep_ForgetsObjectsTheSessionNoLongerHolds_WithoutAMessage()
        {
            var facts = QuestStatusTrackerTests.GiverFacts(Q);
            var npc = Npc(G1);
            var rig = new TrackerRig(facts, null, 1, npc);
            rig.Tracker.Flush();

            // Forgotten on a path with no hook: only the held set changes.
            rig.Held.Remove(npc);
            rig.FlushAfter(6000);

            Assert.IsFalse(rig.Tracker.CandidateGuids.Contains(G1), "the 5 s sweep reconciles");

            facts.Row(Q, 1);
            rig.Tracker.OnQuestChanged(Q);
            rig.FlushAfter(250);

            Assert.AreEqual(1, rig.Sent.Count, "no message for the drop, none after it");
        }

        [TestMethod]
        public void Sweep_AddsHeldObjectsNoTrackEventAnnounced()
        {
            var rig = new TrackerRig(QuestStatusTrackerTests.GiverFacts(Q));
            rig.Tracker.Flush();

            rig.Held.Add(Npc(G1));
            rig.FlushAfter(6000);

            CollectionAssert.AreEqual(Hex.Bytes("01000000 01 00 0100 40420F00   0600 01000080 01 00"), rig.Last, Hex.Of(rig.Last));
        }

        [TestMethod]
        public void Sweep_BuildsCandidatesOnlyForNewGuids()
        {
            ThornsCloseRangeTests.EnsurePlayerTypeInitializable(); // QuestStatusSeedFilter is a Player static

            var npcs = Enumerable.Range(0, 500).Select(_ => (WorldObject)QuestStatusPlayerKit.NpcCreature(QuestStatusTrackerTests.QuestGiver(Q))).ToList();
            var rig = new TrackerRig(QuestStatusTrackerTests.GiverFacts(Q));
            rig.Seed = () => Player.QuestStatusSeedFilter(npcs, adminvision: false, hideSkyDecor: false);

            var before = WorldObjectQuestStatusCandidate.CreatedCount;
            rig.Tracker.Flush();
            Assert.AreEqual(500, WorldObjectQuestStatusCandidate.CreatedCount - before, "the first reconcile builds each candidate once");
            Assert.AreEqual(500, rig.Tracker.CandidateGuids.Count);

            rig.FlushAfter(6000);
            rig.FlushAfter(6000);

            Assert.AreEqual(500, WorldObjectQuestStatusCandidate.CreatedCount - before, "sweeps build nothing for guids already held");
            Assert.AreEqual(500, rig.Tracker.CandidateGuids.Count);
        }

        // ---------------------------------------------------------------- F5: never a database query on the tick

        [TestMethod]
        public void UncachedWorldQuests_DeferTheNpc_WarmOffThread_NeverQueryOnTheTick()
        {
            var tick = Environment.CurrentManagedThreadId;
            var cache = new FakeQuestCache().InDatabase(Q, maxSolves: 1).InDatabase(Q + "Done", maxSolves: 1);
            var rig = new TrackerRig(QuestStatusTrackerTests.GiverFacts(Q), cache, null, 1, Npc(G1));

            rig.Tracker.Flush();

            Assert.AreEqual(0, rig.Sent.Count, "deferred: the Snapshot waits for the NPC");
            Assert.IsTrue(cache.Pending.Count > 0, "the missing names were handed to the warm");

            rig.FlushAfter(250);
            Assert.AreEqual(0, rig.Sent.Count, "still not cached: still deferred, still no query");

            cache.CompleteWarm();
            rig.FlushAfter(250);

            Assert.AreEqual(1, rig.Sent.Count);
            CollectionAssert.AreEqual(Hex.Bytes("01000000 00 00 0100 40420F00   0600 01000080 01 00"), rig.Last, Hex.Of(rig.Last));

            Assert.IsTrue(cache.LoadThreads.Count > 0);
            Assert.IsFalse(cache.LoadThreads.Contains(tick), "no load ran on the flushing thread");
        }

        // ---------------------------------------------------------------- F6: events jump the sweep backlog

        [TestMethod]
        public void EventMarks_AreEvaluatedBeforeTheSweepBacklog()
        {
            var facts = QuestStatusTrackerTests.GiverFacts(Q, "Special");
            const uint special = 0x00000190; // the last guid, so a FIFO would reach it last
            var held = Enumerable.Range(1, 399).Select(i => (IQuestStatusCandidate)Npc((uint)i)).Append(Npc(special, "Special")).ToArray();
            var rig = new TrackerRig(facts, TimeSpan.FromMilliseconds(2), 1, held);

            rig.Tracker.Flush(); // budget clock frozen: the whole Snapshot fits
            Assert.AreEqual(1, rig.Sent.Count);

            rig.Clock.StepPerRead = 1; // from now on two evaluations per flush
            rig.FlushAfter(6000);      // the sweep marks all 400

            facts.Row("Special", 1);
            rig.Tracker.OnQuestChanged("Special");
            rig.FlushAfter(250);

            CollectionAssert.AreEqual(Hex.Bytes("01000000 01 00 0100 40420F00   0600 90010000 02 00"), rig.Last, Hex.Of(rig.Last));
        }

        // ---------------------------------------------------------------- F8: commit only after a successful send

        [TestMethod]
        public void FailedDeltaSend_IsRetriedOnTheNextFlush()
        {
            var facts = QuestStatusTrackerTests.GiverFacts(Q);
            var rig = new TrackerRig(facts, null, 1, Npc(G1));
            rig.Tracker.Flush();

            facts.Row(Q, 1);
            rig.Tracker.OnQuestChanged(Q);
            rig.FailSends = 1;
            rig.FlushAfter(250);
            Assert.AreEqual(1, rig.Sent.Count, "the send threw");

            rig.FlushAfter(250);

            Assert.AreEqual(2, rig.Sent.Count, "not recorded as sent, so it is sent again");
            CollectionAssert.AreEqual(Hex.Bytes("01000000 01 00 0100 40420F00   0600 01000080 02 00"), rig.Last, Hex.Of(rig.Last));
        }

        [TestMethod]
        public void FailedSnapshotSend_IsRetried()
        {
            var rig = new TrackerRig(QuestStatusTrackerTests.GiverFacts(Q), null, 1, Npc(G1));
            rig.FailSends = 1;

            rig.Tracker.Flush();
            Assert.AreEqual(0, rig.Sent.Count);

            rig.FlushAfter(250);
            CollectionAssert.AreEqual(Hex.Bytes("01000000 00 00 0100 40420F00   0600 01000080 01 00"), rig.Last, Hex.Of(rig.Last));
        }

        [TestMethod]
        public void FailedDisabledSend_IsRetried()
        {
            var rig = new TrackerRig(QuestStatusTrackerTests.GiverFacts(Q), null, 1, Npc(G1));
            rig.Tracker.Flush();

            rig.Enabled = false;
            rig.FailSends = 1;
            rig.FlushAfter(250);
            rig.FlushAfter(250);

            Assert.AreEqual(2, rig.Sent.Count);
            CollectionAssert.AreEqual(Hex.Bytes("01000000 02 00 0000 40420F00"), rig.Last);
        }

        // ---------------------------------------------------------------- F8: the seed matches what TrackObject sends

        [TestMethod]
        public void Seed_SkipsSkyDecorTheClientOptedOutOf_AndInvisibleObjects()
        {
            ThornsCloseRangeTests.EnsurePlayerTypeInitializable(); // QuestStatusSeedFilter is a Player static

            var npc = QuestStatusPlayerKit.NpcCreature(QuestStatusTrackerTests.QuestGiver(Q));
            var decor = QuestStatusPlayerKit.NpcCreature(QuestStatusTrackerTests.QuestGiver(Q));
            decor.IsSkyDecor = true;
            var hidden = QuestStatusPlayerKit.NpcCreature(QuestStatusTrackerTests.QuestGiver(Q));
            hidden.Visibility = true;
            var item = FakeVaultWorld.MakeStack(7_300_000, 1, 10);

            var known = new WorldObject[] { npc, decor, hidden, item };

            CollectionAssert.AreEquivalent(new[] { npc.Guid.Full }, Player.QuestStatusSeedFilter(known, adminvision: false, hideSkyDecor: true).Select(c => c.Guid).ToList());
            CollectionAssert.AreEquivalent(new[] { npc.Guid.Full, decor.Guid.Full }, Player.QuestStatusSeedFilter(known, adminvision: false, hideSkyDecor: false).Select(c => c.Guid).ToList());
            CollectionAssert.AreEquivalent(new[] { npc.Guid.Full, decor.Guid.Full, hidden.Guid.Full }, Player.QuestStatusSeedFilter(known, adminvision: true, hideSkyDecor: false).Select(c => c.Guid).ToList());
        }

        // ---------------------------------------------------------------- used objects are candidates too

        private static uint nextObjectGuid = 0x7E600000;

        private static WorldObject Placed(WeenieType type, Usable? usable, ActivationResponse? response = null, bool emotes = true)
        {
            TestGameTables.EnsureInitialized();

            var weenie = new Weenie
            {
                WeenieClassId = 996_810,
                WeenieType = type,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Used Thing" } },
                PropertiesInt = new Dictionary<PropertyInt, int>(),
                PropertiesEmote = emotes ? new List<PropertiesEmote>(QuestStatusTrackerTests.QuestGiver(Q)) : null,
            };
            if (usable.HasValue)
                weenie.PropertiesInt[PropertyInt.ItemUseable] = (int)usable.Value;
            if (response.HasValue)
                weenie.PropertiesInt[PropertyInt.ActivationResponse] = (int)response.Value;

            var guid = new ObjectGuid(nextObjectGuid++);
            switch (type)
            {
                case WeenieType.Switch: return new Switch(weenie, guid);
                case WeenieType.Gem: return new Gem(weenie, guid);
                case WeenieType.Portal: return new Portal(weenie, guid);
                case WeenieType.HousePortal: return new HousePortal(weenie, guid);
                case WeenieType.Door: return new Door(weenie, guid);
                case WeenieType.Book: return new Book(weenie, guid);
                case WeenieType.Chest: return new Chest(weenie, guid);
                case WeenieType.Storage: return new Storage(weenie, guid);
                case WeenieType.Hooker: return new Hooker(weenie, guid);
                default: return new GenericObject(weenie, guid);
            }
        }

        [TestMethod]
        public void Seed_AcceptsAPlacedUsableObject_AndRefusesTheRest()
        {
            ThornsCloseRangeTests.EnsurePlayerTypeInitializable();

            var placed = Placed(WeenieType.Generic, Usable.ViewedRemote);
            var lever = Placed(WeenieType.Switch, Usable.Remote);
            var contained = Placed(WeenieType.Gem, Usable.ContainedViewedRemote);
            contained.ContainerId = 0x50000001;
            var wielded = Placed(WeenieType.Generic, Usable.ViewedRemote);
            wielded.WielderId = 0x50000001;
            var notUsable = Placed(WeenieType.Switch, Usable.No);
            var noUsableRow = Placed(WeenieType.Switch, null);
            var noUse = Placed(WeenieType.Generic, Usable.Remote, ActivationResponse.Emote);
            var noEmotes = Placed(WeenieType.Generic, Usable.Remote, emotes: false);
            var creature = QuestStatusPlayerKit.NpcCreature(QuestStatusTrackerTests.QuestGiver(Q));

            var known = new WorldObject[] { placed, lever, contained, wielded, notUsable, noUsableRow, noUse, noEmotes, creature };

            CollectionAssert.AreEquivalent(
                new[] { placed.Guid.Full, lever.Guid.Full, creature.Guid.Full },
                Player.QuestStatusSeedFilter(known, adminvision: false, hideSkyDecor: false).Select(c => c.Guid).ToList());

            // A Player is refused before anything else is read (the bare test player has no Biota, so the seed filter's
            // own Visibility read cannot be driven with one).
            Assert.IsFalse(QuestStatusCandidate.IsCandidate(QuestStatusPlayerKit.BarePlayer()));
        }

        [TestMethod]
        public void OnTracked_QueuesAPlacedUsableObject_NotAContainedOne()
        {
            var rig = new TrackerRig(new FakeQuestFacts());
            rig.Tracker.Flush();

            rig.Tracker.OnTracked(Placed(WeenieType.Switch, Usable.Remote));
            Assert.AreEqual(1, rig.Tracker.QueuedEventCount);

            var contained = Placed(WeenieType.Gem, Usable.ContainedViewedRemote);
            contained.ContainerId = 0x50000001;
            rig.Tracker.OnTracked(contained);
            Assert.AreEqual(1, rig.Tracker.QueuedEventCount);
        }

        [TestMethod]
        public void WeenieForm_AgreesWithTheLiveForm_ForEveryUsableAndResponse()
        {
            // Every type is a REAL instance; Portal/HousePortal/Door/Book/Chest/Storage force Use in their constructors.
            var types = new[] { WeenieType.Generic, WeenieType.Switch, WeenieType.Gem, WeenieType.Portal, WeenieType.HousePortal,
                WeenieType.Door, WeenieType.Book, WeenieType.Chest, WeenieType.Storage, WeenieType.Hooker };
            var usables = new Usable?[] { null, Usable.No, Usable.Remote, Usable.ViewedRemote, Usable.Viewed, Usable.ContainedViewedRemote, Usable.Self };
            var responses = new ActivationResponse?[] { null, ActivationResponse.Use, ActivationResponse.Emote, ActivationResponse.Use | ActivationResponse.Talk, ActivationResponse.Talk };

            foreach (var type in types)
                foreach (var usable in usables)
                    foreach (var response in responses)
                    {
                        var live = QuestStatusCandidate.IsCandidate(Placed(type, usable, response));
                        var weenie = QuestStatusCandidate.IsCandidateWeenie((long)type, (int?)usable, (int?)response);
                        Assert.AreEqual(live, weenie, $"{type} usable={usable} response={response}");
                    }

            // The case review found: chests 14538-14541 store 4096 (CastSpell) and are still used.
            Assert.IsTrue(QuestStatusCandidate.IsCandidate(Placed(WeenieType.Chest, Usable.Remote, ActivationResponse.CastSpell)));
            Assert.IsTrue(QuestStatusCandidate.IsCandidateWeenie((long)WeenieType.Chest, (int)Usable.Remote, (int)ActivationResponse.CastSpell));
            Assert.IsFalse(QuestStatusCandidate.IsCandidateWeenie((long)WeenieType.Switch, (int)Usable.Remote, (int)ActivationResponse.CastSpell));

            Assert.IsTrue(QuestStatusCandidate.IsCandidateWeenie((long)WeenieType.Creature, null, null), "creature types need no use rows");
            Assert.IsTrue(QuestStatusCandidate.IsCandidateWeenie((long)WeenieType.Vendor, null, null));
            Assert.IsFalse(QuestStatusCandidate.IsCandidateWeenie((long)WeenieType.Admin, (int)Usable.Remote, null), "Admin is a Player");
            Assert.IsFalse(QuestStatusCandidate.IsCandidateWeenie(null, (int)Usable.Remote, null));
        }
    }
}
