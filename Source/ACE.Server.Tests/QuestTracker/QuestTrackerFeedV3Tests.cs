using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;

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
    /// <summary>Contract v3 on the feed: negotiation, the catalog request and its "unchanged" answer, the hash pushes, the status reply.</summary>
    [TestClass]
    public class QuestTrackerFeedV3Tests
    {
        [ClassInitialize]
        public static void ClassInit(TestContext _) => DefaultPropertyManager.LoadDefaultProperties();

        /// <summary>A reward source the test controls: guides answer Pending until set, and the epoch moves only when the test says.</summary>
        private sealed class ControlledRewards : IQuestRewardSource
        {
            private readonly Dictionary<string, QuestRewardBlock> blocks = new(StringComparer.OrdinalIgnoreCase);
            public int Epoch { get; set; }

            public void Set(string id, QuestRewardBlock block) => blocks[id] = block;

            public QuestRewardBlock Get(QuestGuide guide)
                => blocks.TryGetValue(guide.Id, out var b) ? b : new QuestRewardBlock(QuestRewardStatus.Pending, 0, Array.Empty<string>());
        }

        private static QuestGuide G(string id, string title = null, string cooldown = null, bool exclusive = false, int? min = 1, int? max = null)
            => Guide(id, new[] { Step("a", Stamp(id + "A")) }, complete: Stamp(id + "Done"), title: title ?? id + " Quest", cooldownStamp: cooldown, exclusive: exclusive,
                levelMin: min, levelMax: max, giver: new QuestGuideGiver(1000 + id.Length, id + " Giver"));

        private static FeedRig V3Rig(IQuestRewardSource rewards, params QuestGuide[] guides)
        {
            var rig = new FeedRig(rewards: rewards) { Catalog = Catalog(guides) };
            rig.Feed.SetClientVersion(3);
            rig.Tick();
            return rig;
        }

        private static List<byte[]> OfKind(FeedRig rig, QuestTrackerKind kind) => rig.Sent.Where(b => b[4] == (byte)kind).ToList();

        private static ulong HashOf(byte[] message) => BinaryPrimitives.ReadUInt64LittleEndian(message.AsSpan(12));

        private static void Request(FeedRig rig, QuestTrackerOp op, ulong hash = 0) => rig.Feed.HandleRequest(new QuestTrackerRequest(op, 0, "", hash));

        /// <summary>Asks for the catalog and returns the entries of the chunks the server sent, reassembled.</summary>
        private static (ulong Hash, List<QuestTrackerWireV3Tests.ReadEntryResult> Entries, int Chunks) FetchCatalog(FeedRig rig)
        {
            var before = rig.Sent.Count;
            Request(rig, QuestTrackerOp.CatalogRequest);
            var chunks = rig.Sent.Skip(before).Where(b => b[4] == (byte)QuestTrackerKind.CatalogChunk).Select(QuestTrackerWireV3Tests.ReadChunk).ToList();
            Assert.IsTrue(chunks.Count > 0, "chunks were sent");
            CollectionAssert.AreEqual(Enumerable.Range(0, chunks.Count).ToList(), chunks.Select(c => c.Index).ToList(), "in order");
            Assert.IsTrue(chunks.All(c => c.Count == chunks.Count && c.Hash == chunks[0].Hash));
            return (chunks[0].Hash, chunks.SelectMany(c => c.Entries).ToList(), chunks.Count);
        }

        // ------------------------------------------------------------------ negotiation

        [TestMethod]
        public void AV3Session_IsAnsweredInVersion3_AndGetsACatalogStateAfterTheFirstTracker()
        {
            var rig = new FeedRig(rewards: new ControlledRewards()) { Catalog = Catalog(G("A"), G("B")), Primary = "v1|A" };
            rig.Feed.SetClientVersion(3);
            rig.Tick();

            Assert.AreEqual(3u, rig.Feed.WireVersion);
            Assert.AreEqual((byte)QuestTrackerKind.Tracker, rig.Sent[0][4]);
            Assert.AreEqual(3u, BinaryPrimitives.ReadUInt32LittleEndian(rig.Sent[0]), "every header carries 3");
            var state = rig.Sent.Single(b => b[4] == (byte)QuestTrackerKind.CatalogState);
            Assert.IsTrue(rig.Sent.IndexOf(state) > 0, "after the tracker");
            Assert.AreEqual(3u, BinaryPrimitives.ReadUInt32LittleEndian(state));
            Assert.AreEqual(2, BinaryPrimitives.ReadUInt16LittleEndian(state.AsSpan(20)), "guideCount");
            Assert.AreEqual((byte)1, state[22], "RewardsPending: nothing derived yet");
        }

        [TestMethod]
        public void AV2Session_NeverGetsKinds5To7_AndOpsNineAndTenAreDroppedSilently()
        {
            var rewards = new ControlledRewards();
            var rig = new FeedRig(rewards: rewards) { Catalog = Catalog(G("A")), Primary = "v1|A" };
            rig.Feed.SetClientVersion(2);
            rig.Tick();
            var before = rig.Sent.Count;
            var warmed = rig.Warmed.Count;

            Request(rig, QuestTrackerOp.CatalogRequest);
            Request(rig, QuestTrackerOp.StatusRequest, 5);
            rig.Tick(300);
            Assert.AreEqual(before, rig.Sent.Count, "no reply, not even a tracker");
            Assert.AreEqual(warmed, rig.Warmed.Count);

            // A reload and a reward step push nothing to a v2 session.
            rig.Epoch++;
            rewards.Epoch++;
            rewards.Set("A", new QuestRewardBlock(QuestRewardStatus.Unknown, 0, Array.Empty<string>()));
            rig.Tick(300);
            Assert.IsFalse(rig.Sent.Any(b => b[4] >= 5), "no kind 5, 6 or 7");
            Assert.IsTrue(rig.Sent.All(b => BinaryPrimitives.ReadUInt32LittleEndian(b) == 2u));
        }

        [TestMethod]
        public void AV1Session_DropsOpsNineAndTen_Too()
        {
            var rig = new FeedRig { Catalog = Catalog(G("A")), Primary = "v1|A" };
            rig.Tick();
            var before = rig.Sent.Count;
            Request(rig, QuestTrackerOp.CatalogRequest);
            Request(rig, QuestTrackerOp.StatusRequest, 1);
            rig.Tick(300);
            Assert.AreEqual(before, rig.Sent.Count);
        }

        [TestMethod]
        public void OpsNineAndTen_AreDroppedOnAV1OrV2Session_EvenWithTheKillSwitchOff()
        {
            foreach (var version in new uint[] { 1, 2 })
            {
                var rig = new FeedRig { Catalog = Catalog(G("A")), Primary = "v1|A" };
                rig.Feed.SetClientVersion(version);
                rig.Tick();
                rig.Enabled = false;

                // The control: an op the session does know is answered with Disabled while the switch is off, so a silent op 9 is the guard's doing.
                var before = rig.Sent.Count;
                rig.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.Untrack, 0, ""));
                rig.Tick(300);
                Assert.IsTrue(rig.Sent.Skip(before).Any(b => b[4] == (byte)QuestTrackerKind.Disabled), $"v{version}: control");

                before = rig.Sent.Count;
                Request(rig, QuestTrackerOp.CatalogRequest);
                Request(rig, QuestTrackerOp.StatusRequest, 5);
                rig.Tick(300);
                Assert.AreEqual(before, rig.Sent.Count, $"v{version}: ops 9 and 10 are dropped, not answered with Disabled");
            }
        }

        [TestMethod]
        public void AV3Session_StillAnswersOpFourAndOpEight_AsV2()
        {
            var rig = V3Rig(new ControlledRewards(), G("A"), G("B"));
            var before = rig.Sent.Count;
            rig.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.List, 0, ""));
            rig.Tick(600);

            var log = rig.Sent.Skip(before).Single(b => b[4] == (byte)QuestTrackerKind.Log);
            Assert.AreEqual(3u, BinaryPrimitives.ReadUInt32LittleEndian(log));
            Assert.AreEqual(2, BinaryPrimitives.ReadUInt16LittleEndian(log.AsSpan(6)));
        }

        // ------------------------------------------------------------------ the catalog

        [TestMethod]
        public void TheCatalog_IsSentInIdOrder_WithTheStaticFields_AndMatchesItsHash()
        {
            var rig = V3Rig(new ControlledRewards(), G("Zed", "Zed Quest", exclusive: true, cooldown: "ZedCd", min: 20, max: 40), G("Alpha", "Alpha Quest"), G("alpha2"));
            var (hash, entries, _) = FetchCatalog(rig);

            CollectionAssert.AreEqual(new[] { "Alpha", "Zed", "alpha2" }, entries.Select(e => e.Id).ToList(), "ordinal id order: capitals first");

            var zed = entries[1];
            Assert.AreEqual((byte)(QuestCatalogFlags.Exclusive | QuestCatalogFlags.HasCooldown), zed.Flags);
            Assert.AreEqual((ushort)20, zed.LevelMin);
            Assert.AreEqual((ushort)40, zed.LevelMax);
            Assert.AreEqual("Zed Giver", zed.GiverName);
            Assert.AreEqual(1003u, zed.GiverWcid);
            Assert.AreEqual((byte)QuestCatalogFlags.HasCooldown, entries[0].Flags, "a plain complete stamp is a cooldown stamp");

            var raw = rig.Sent.Where(b => b[4] == (byte)QuestTrackerKind.CatalogChunk).Select(QuestTrackerWireV3Tests.ReadChunk).SelectMany(c => c.Raw).ToList();
            Assert.AreEqual(hash, QuestTrackerWire.CatalogHash(raw), "the hash covers exactly the entries received");
        }

        [TestMethod]
        public void AMatchingHash_IsAnsweredUnchanged_AndAStaleOrZeroOneGetsTheChunks()
        {
            var rig = V3Rig(new ControlledRewards(), G("A"), G("B"));
            var (hash, _, _) = FetchCatalog(rig);
            var before = rig.Sent.Count;
            var full = rig.Feed.CatalogSendCount;

            Request(rig, QuestTrackerOp.CatalogRequest, hash);
            Assert.AreEqual(before + 1, rig.Sent.Count, "one small message");
            Assert.AreEqual((byte)QuestTrackerKind.CatalogState, rig.Last[4]);
            Assert.AreEqual(hash, HashOf(rig.Last));
            Assert.IsTrue(rig.Last.Length < 32);
            Assert.AreEqual(full, rig.Feed.CatalogSendCount, "no catalog was sent");

            // A stale hash is a full send, after the throttle window.
            rig.Tick(QuestTrackerFeed.CatalogResendMinMs + 1);
            Request(rig, QuestTrackerOp.CatalogRequest, hash ^ 1);
            Assert.AreEqual(full + 1, rig.Feed.CatalogSendCount);
            Assert.AreEqual((byte)QuestTrackerKind.CatalogChunk, rig.Last[4]);
        }

        [TestMethod]
        public void TheSameCatalogIsNotSentToOneSessionTwiceInFiveSeconds_ARepeatInsideTheWindowGetsACatalogStateNeverSilence()
        {
            var rig = V3Rig(new ControlledRewards(), G("A"));
            var (hash, _, _) = FetchCatalog(rig);

            // The client failed its SHA check and asks again at once: a reply, but no second catalog.
            rig.Tick(1000);
            var before = rig.Sent.Count;
            Request(rig, QuestTrackerOp.CatalogRequest);
            var second = rig.Sent.Skip(before).ToList();
            Assert.AreEqual(1, second.Count, "one reply, not silence");
            Assert.AreEqual((byte)QuestTrackerKind.CatalogState, second[0][4]);
            Assert.AreEqual(hash, HashOf(second[0]), "the state names the same catalog: 'retry later'");
            Assert.AreEqual(0, second.Count(b => b[4] == (byte)QuestTrackerKind.CatalogChunk));

            // Still inside the window of the FIRST send: the third is a state too. Once 5 s have passed since that send, the catalog goes out again.
            rig.Tick(3000);
            before = rig.Sent.Count;
            Request(rig, QuestTrackerOp.CatalogRequest);
            Assert.AreEqual(0, rig.Sent.Skip(before).Count(b => b[4] == (byte)QuestTrackerKind.CatalogChunk), "4 s after the send");
            Assert.AreEqual(1, rig.Sent.Skip(before).Count(b => b[4] == (byte)QuestTrackerKind.CatalogState));

            rig.Tick(1000);
            before = rig.Sent.Count;
            Request(rig, QuestTrackerOp.CatalogRequest);
            Assert.IsTrue(rig.Sent.Skip(before).Any(b => b[4] == (byte)QuestTrackerKind.CatalogChunk), "answered with the chunks after the window");
        }

        [TestMethod]
        public void ABigCatalog_IsCutIntoChunksUnderTheLimit_InOrder_WithoutLoss()
        {
            var guides = Enumerable.Range(0, 1200).Select(i => G("Guide" + i.ToString("D4"), new string('T', 60), exclusive: i % 3 == 0)).ToArray();
            var rewards = new ControlledRewards();

            foreach (var g in guides)
                rewards.Set(g.Id, new QuestRewardBlock(QuestRewardStatus.Derived, 0, Enumerable.Range(0, 4).Select(_ => new string('r', 64)).ToArray(), 0x8000));

            var rig = V3Rig(rewards, guides);
            var (_, entries, chunks) = FetchCatalog(rig);

            Assert.IsTrue(chunks > 1);
            Assert.AreEqual(1200, entries.Count);
            CollectionAssert.AreEqual(guides.Select(g => g.Id).OrderBy(i => i, StringComparer.Ordinal).ToList(), entries.Select(e => e.Id).ToList());
            Assert.IsTrue(entries.All(e => e.Lines.Count == 4 && e.Categories == 0x8000));
            Assert.IsTrue(rig.Sent.Where(b => b[4] == (byte)QuestTrackerKind.CatalogChunk).All(b => b.Length <= QuestTrackerWire.MaxChunkBytes));
        }

        // ------------------------------------------------------------------ the consumer path: a ring from a fake world reaches the client's entry

        private const uint Npc = 9001;
        private const uint RingWcid = 7001;

        internal static (QuestRewardService Service, List<Action> Queue, QuestGuideCatalog Catalog) RingWorld()
        {
            var guide = Guide("RingQuest", new[] { Step("a", Stamp("RingDone")) }, complete: Stamp("RingDone"), title: "The Ring Quest", giver: new QuestGuideGiver((int)Npc, "Ringmaster"));
            var plain = Guide("PlainQuest", new[] { Step("a", Stamp("PlainDone")) }, complete: Stamp("PlainDone"), title: "A Plain Quest", giver: new QuestGuideGiver(9002, "Plain"));
            var catalog = Catalog(guide, plain);

            var world = new FakeRewardWorld()
                .Npc(Npc, false, Set(EmoteCategory.Use, null, Stmp("RingDone"), Give(RingWcid), Xp(500)))
                .Npc(9002, false, Set(EmoteCategory.Use, null, Stmp("PlainDone"), Xp(900)))
                .Item(RingWcid, new QuestRewardItem("Ring of Testing", false, WeenieType.Generic, ItemType.Jewelry, EquipMask.FingerWearLeft | EquipMask.FingerWearRight));

            var queue = new List<Action>();
            return (new QuestRewardService(world, () => catalog, queue.Add), queue, catalog);
        }

        [TestMethod]
        public void ARingTheFakeWorldGives_ReachesTheCatalogEntryTheClientReceives()
        {
            var (service, queue, catalog) = RingWorld();
            var rig = new FeedRig(rewards: service) { Catalog = catalog };
            rig.Feed.SetClientVersion(3);
            rig.Tick();

            // The first catalog is built while the pass has not run: Pending, and the client is told so.
            var (pendingHash, pendingEntries, _) = FetchCatalog(rig);
            Assert.IsTrue(pendingEntries.All(e => e.RewardStatus == (byte)QuestRewardStatus.Pending && e.Categories == 0 && e.Lines.Count == 0));
            Assert.AreEqual(1, queue.Count, "the first request started the one background pass");

            queue[0]();
            rig.Tick(QuestTrackerFeed.CatalogResendMinMs + 1);

            var (hash, entries, _) = FetchCatalog(rig);
            var ring = entries.Single(e => e.Id == "RingQuest");
            var plain = entries.Single(e => e.Id == "PlainQuest");

            Assert.AreNotEqual(pendingHash, hash, "the hash changed when the reward finished deriving");
            Assert.AreEqual((byte)QuestRewardStatus.Derived, ring.RewardStatus);
            Assert.AreNotEqual(0u, ring.Categories & (uint)QuestRewardCategory.Ring, "the Ring bit");
            Assert.AreNotEqual(0u, ring.Categories & (uint)QuestRewardCategory.Xp, "and the XP bit");
            Assert.IsTrue(ring.Lines.Any(l => l.Contains("Ring of Testing")), string.Join(" | ", ring.Lines));

            Assert.AreEqual(0u, plain.Categories & (uint)QuestRewardCategory.Ring, "the other guide has no ring");
            Assert.AreNotEqual(0u, plain.Categories & (uint)QuestRewardCategory.Xp);
        }

        // ------------------------------------------------------------------ a reload through the REAL reward service

        /// <summary>The ring world again, but the catalog is rebuilt from the same definitions on demand: every call makes NEW guide instances, as a reload does.</summary>
        private sealed class ReloadWorld
        {
            public readonly FakeRewardWorld World;
            public readonly List<Action> Queue = new();
            public QuestGuideCatalog Current;
            public readonly QuestRewardService Service;
            public int GiverOfRing = (int)Npc;

            public ReloadWorld(int xp = 500)
            {
                World = new FakeRewardWorld()
                    .Npc(Npc, false, Set(EmoteCategory.Use, null, Stmp("RingDone"), Give(RingWcid), Xp(xp)))
                    .Npc(9002, false, Set(EmoteCategory.Use, null, Stmp("PlainDone"), Xp(900)))
                    .Item(RingWcid, new QuestRewardItem("Ring of Testing", false, WeenieType.Generic, ItemType.Jewelry, EquipMask.FingerWearLeft | EquipMask.FingerWearRight));
                Current = Fresh();
                Service = new QuestRewardService(World, () => Current, Queue.Add);
            }

            public QuestGuideCatalog Fresh()
            {
                var ring = Guide("RingQuest", new[] { Step("a", Stamp("RingDone")) }, complete: Stamp("RingDone"), title: "The Ring Quest", giver: new QuestGuideGiver(GiverOfRing, "Ringmaster"));
                var plain = Guide("PlainQuest", new[] { Step("a", Stamp("PlainDone")) }, complete: Stamp("PlainDone"), title: "A Plain Quest", giver: new QuestGuideGiver(9002, "Plain"));
                return Catalog(ring, plain);
            }

            /// <summary>Loads the same content again as new guide instances.</summary>
            public void Reload() => Current = Fresh();

            public void RunPass()
            {
                var work = Queue.ToList();
                Queue.Clear();

                foreach (var w in work)
                    w();
            }
        }

        [TestMethod]
        public void AReloadOfUnchangedContent_KeepsTheHashAndPushesNothing_ThroughTheRealRewardService()
        {
            var w = new ReloadWorld();
            var rig = new FeedRig(rewards: w.Service) { Catalog = w.Current };
            rig.Feed.SetClientVersion(3);
            rig.Tick();
            Request(rig, QuestTrackerOp.CatalogRequest);   // starts the pass
            w.RunPass();
            rig.Tick(QuestTrackerFeed.CatalogResendMinMs + 1);

            var (settledHash, settledEntries, _) = FetchCatalog(rig);
            Assert.IsTrue(settledEntries.All(e => e.RewardStatus == (byte)QuestRewardStatus.Derived), "the pass finished");
            var epoch = w.Service.Epoch;
            var states = OfKind(rig, QuestTrackerKind.CatalogState).Count;
            var chunksSent = rig.Feed.CatalogSendCount;

            // @questguides reload of the same files: new guide instances, the portal reload epoch moves.
            w.Reload();
            rig.Catalog = w.Current;
            rig.Epoch++;
            rig.Tick(300);

            Assert.AreEqual(states, OfKind(rig, QuestTrackerKind.CatalogState).Count, "no push at the reload: the hash did not move");

            // Not Pending in between: the new instances answer the settled block at once.
            var ring = w.Service.Get(w.Current.Get("RingQuest"));
            Assert.AreEqual(QuestRewardStatus.Derived, ring.Status);
            Assert.AreNotEqual(0u, ring.Categories & (uint)QuestRewardCategory.Ring);

            Assert.AreEqual(1, w.Queue.Count, "the pass still runs again");
            w.RunPass();
            rig.Tick(300);

            Assert.AreEqual(epoch, w.Service.Epoch, "the pass re-derived the same blocks: the epoch did not move");
            Assert.AreEqual(states, OfKind(rig, QuestTrackerKind.CatalogState).Count, "and still nothing was pushed");

            rig.Tick(QuestTrackerFeed.CatalogResendMinMs + 1);
            var (hash, _, _) = FetchCatalog(rig);
            Assert.AreEqual(settledHash, hash, "the same hash the client already holds");
            Assert.AreEqual(chunksSent + 1, rig.Feed.CatalogSendCount, "(only the fetch just made)");
        }

        [TestMethod]
        public void AReloadAfterTheEmotesChanged_StillWins_TheNewDerivationReplacesTheCarriedBlock()
        {
            var w = new ReloadWorld(xp: 500);
            var rig = new FeedRig(rewards: w.Service) { Catalog = w.Current };
            rig.Feed.SetClientVersion(3);
            rig.Tick();
            Request(rig, QuestTrackerOp.CatalogRequest);
            w.RunPass();
            rig.Tick(QuestTrackerFeed.CatalogResendMinMs + 1);
            var (oldHash, oldEntries, _) = FetchCatalog(rig);
            var states = OfKind(rig, QuestTrackerKind.CatalogState).Count;
            var epoch = w.Service.Epoch;

            // An @import-sql changed the NPC's pay, then the guides were reloaded.
            w.World.Npc(Npc, false, Set(EmoteCategory.Use, null, Stmp("RingDone"), Give(RingWcid), Xp(777)));
            w.Reload();
            rig.Catalog = w.Current;
            rig.Epoch++;
            rig.Tick(300);

            Assert.AreEqual(states, OfKind(rig, QuestTrackerKind.CatalogState).Count, "the carried block is shown first: no push yet");
            w.RunPass();
            Assert.AreNotEqual(epoch, w.Service.Epoch, "the pass found a different block");
            rig.Tick(300);

            var pushed = OfKind(rig, QuestTrackerKind.CatalogState);
            Assert.AreEqual(states + 1, pushed.Count, "the client is told once, at the end of the pass");
            Assert.AreNotEqual(oldHash, HashOf(pushed.Last()));

            rig.Tick(QuestTrackerFeed.CatalogResendMinMs + 1);
            var (_, entries, _) = FetchCatalog(rig);
            CollectionAssert.AreNotEqual(oldEntries.Single(e => e.Id == "RingQuest").Lines.ToList(), entries.Single(e => e.Id == "RingQuest").Lines.ToList());
            Assert.IsTrue(entries.Single(e => e.Id == "RingQuest").Lines.Any(l => l.Contains("777")), string.Join(" | ", entries.Single(e => e.Id == "RingQuest").Lines));
        }

        [TestMethod]
        public void AGuideWhoseRewardDefinitionChanged_IsNotCarried_ItAnswersPendingUntilTheNewPassFinishes()
        {
            var w = new ReloadWorld();
            Assert.AreEqual(QuestRewardStatus.Pending, w.Service.Get(w.Current.Get("RingQuest")).Status);
            w.RunPass();
            Assert.AreEqual(QuestRewardStatus.Derived, w.Service.Get(w.Current.Get("RingQuest")).Status);

            // The giver moved to another NPC: a different candidate set, so the old block says nothing about it.
            w.GiverOfRing = 9002;
            w.Reload();

            Assert.AreEqual(QuestRewardStatus.Pending, w.Service.Get(w.Current.Get("RingQuest")).Status, "changed definition: Pending");
            Assert.AreEqual(QuestRewardStatus.Derived, w.Service.Get(w.Current.Get("PlainQuest")).Status, "the untouched guide is carried");
        }

        // ------------------------------------------------------------------ the hash pushes

        [TestMethod]
        public void TheHashChanges_WhenARewardFinishes_AndTheClientIsToldOnceAtTheEndNotAtEveryStep()
        {
            var rewards = new ControlledRewards();
            var rig = V3Rig(rewards, G("A"), G("B"), G("C"));
            var firstState = OfKind(rig, QuestTrackerKind.CatalogState).Single();
            Assert.AreEqual((byte)1, firstState[22]);

            // A step in the middle of the pass: some guides derived, some still Pending. Nothing is pushed.
            rewards.Set("A", new QuestRewardBlock(QuestRewardStatus.Derived, 0, new[] { "1 XP" }, 0x100000));
            rewards.Epoch++;
            rig.Tick(300);
            Assert.AreEqual(1, OfKind(rig, QuestTrackerKind.CatalogState).Count, "no push mid-pass");

            // The pass ends.
            rewards.Set("B", new QuestRewardBlock(QuestRewardStatus.Derived, 0, new[] { "2 XP" }, 0x100000));
            rewards.Set("C", new QuestRewardBlock(QuestRewardStatus.Unknown, 0, Array.Empty<string>()));
            rewards.Epoch++;
            rig.Tick(300);

            var states = OfKind(rig, QuestTrackerKind.CatalogState);
            Assert.AreEqual(2, states.Count);
            Assert.AreNotEqual(HashOf(firstState), HashOf(states[1]), "the hash changed");
            Assert.AreEqual((byte)0, states[1][22], "RewardsPending clear");

            rig.Tick(300);
            Assert.AreEqual(2, OfKind(rig, QuestTrackerKind.CatalogState).Count, "an identical state is not sent again");

            // And the hash the push names is the hash of the catalog the server then sends.
            Assert.AreEqual(HashOf(states[1]), FetchCatalog(rig).Hash);
        }

        [TestMethod]
        public void ACatalogReload_PushesTheNewHashAtOnce_EvenWithSummariesPending_AndAnUnchangedReloadPushesNothing()
        {
            var rewards = new ControlledRewards();
            var rig = V3Rig(rewards, G("A"), G("B"));
            var first = OfKind(rig, QuestTrackerKind.CatalogState).Single();

            // A reload that leaves the content as it was (portal content, a re-read of the same files): the same hash, no push.
            rig.Catalog = Catalog(G("A"), G("B"));
            rig.Epoch++;
            rig.Tick(300);
            Assert.AreEqual(1, OfKind(rig, QuestTrackerKind.CatalogState).Count, "same content, same hash, nothing to tell");

            // A guide was added.
            rig.Catalog = Catalog(G("A"), G("B"), G("C"));
            rig.Epoch++;
            rig.Tick(300);

            var states = OfKind(rig, QuestTrackerKind.CatalogState);
            Assert.AreEqual(2, states.Count);
            Assert.AreNotEqual(HashOf(first), HashOf(states[1]));
            Assert.AreEqual(3, BinaryPrimitives.ReadUInt16LittleEndian(states[1].AsSpan(20)));
            Assert.AreEqual((byte)1, states[1][22], "pending: the hash will change again");
        }

        [TestMethod]
        public void AResubscribe_SendsTheStateAgain()
        {
            var rig = V3Rig(new ControlledRewards(), G("A"));
            rig.Feed.SetClientVersion(3);
            rig.Tick(300);
            Assert.AreEqual(2, OfKind(rig, QuestTrackerKind.CatalogState).Count);
        }

        [TestMethod]
        public void TheFullCatalogRequest_MakesAnUnchangedStatePushUnnecessary()
        {
            var rewards = new ControlledRewards();
            var rig = V3Rig(rewards, G("A"));
            FetchCatalog(rig);
            var states = OfKind(rig, QuestTrackerKind.CatalogState).Count;

            rewards.Epoch++;
            rig.Tick(300);
            Assert.AreEqual(states, OfKind(rig, QuestTrackerKind.CatalogState).Count, "the client holds this catalog and the hash did not change");
        }

        // ------------------------------------------------------------------ the status

        [TestMethod]
        public void TheStatus_CoversEveryCatalogEntry_InCatalogOrder_TiedToTheHash()
        {
            var guides = new[] { G("Mid"), G("Alpha"), G("Zulu"), G("Beta", cooldown: "BetaCd") };
            var rig = V3Rig(new ControlledRewards(), guides);
            rig.Primary = "v1|Zulu";
            rig.Facts.Stamp("AlphaDone").Stamp("MidA").WorldQuest("BetaCd").Level = 5;
            var (hash, entries, _) = FetchCatalog(rig);

            var before = rig.Sent.Count;
            Request(rig, QuestTrackerOp.StatusRequest, hash);
            var status = QuestTrackerWireV3Tests.ReadStatus(rig.Sent.Skip(before).Single());

            Assert.AreEqual(hash, status.Hash);
            Assert.AreEqual(entries.Count, status.Total);
            Assert.AreEqual(0, status.FirstIndex);
            Assert.AreEqual(entries.Count, status.Records.Count, "one record per catalog entry");
            Assert.AreEqual(3u, BitConverter.ToUInt32(rig.Sent[before], 0));

            var byId = entries.Select((e, i) => (e.Id, Rec: status.Records[i])).ToDictionary(x => x.Id, x => x.Rec);

            // Alpha: its complete stamp is held and its kind is unknown with no cooldown: Complete (group 3).
            Assert.AreNotEqual(0, byId["Alpha"].Flags & (byte)QuestStatusFlags.Complete);
            Assert.AreEqual((int)QuestStatusGroup.Complete, byId["Alpha"].KindGroup >> 2);

            // Mid: its one step is done but the quest is not complete: In progress.
            Assert.AreNotEqual(0, byId["Mid"].Flags & (byte)QuestStatusFlags.Started);
            Assert.AreEqual((int)QuestStatusGroup.InProgress, byId["Mid"].KindGroup >> 2);

            // Zulu is the tracked quest and has not been started: Not started, Primary.
            Assert.AreNotEqual(0, byId["Zulu"].Flags & (byte)QuestStatusFlags.Primary);
            Assert.AreEqual((int)QuestStatusGroup.NotStarted, byId["Zulu"].KindGroup >> 2);
            Assert.AreEqual(0, byId["Beta"].Flags & (byte)QuestStatusFlags.Primary);
            Assert.AreEqual(0, byId["Zulu"].KindGroup & ~0x0F, "the high bits are zero");
        }

        [TestMethod]
        public void TheStatusReflectsTheCharacter_AndTheRecordCarriesKindCooldownAndEligibility()
        {
            var daily = G("Daily", cooldown: "DailyCd", min: 3);
            var rig = V3Rig(new ControlledRewards(), daily, G("Other"));
            rig.Facts.Level = 10;
            rig.Facts.Stamp("DailyDone", 2, rig.Facts.NowUnix).Stamp("DailyCd", 2, rig.Facts.NowUnix).WorldRow("DailyCd", 3, 3600).WorldQuest("DailyCd", rig.Facts.NowUnix + 600).WorldQuest("OtherDone");
            var (hash, entries, _) = FetchCatalog(rig);

            var before = rig.Sent.Count;
            Request(rig, QuestTrackerOp.StatusRequest, hash);
            var status = QuestTrackerWireV3Tests.ReadStatus(rig.Sent.Skip(before).Single());
            var rec = status.Records[entries.FindIndex(e => e.Id == "Daily")];

            Assert.AreEqual((int)QuestKind.Daily, rec.KindGroup & 3);
            Assert.AreNotEqual(0, rec.Flags & (byte)QuestStatusFlags.Cooldown);
            Assert.AreEqual((uint)(rig.Facts.NowUnix + 600), rec.AvailableAt);
            Assert.AreEqual((int)QuestStatusGroup.CompleteRepeatable, rec.KindGroup >> 2);

            var other = status.Records[entries.FindIndex(e => e.Id == "Other")];
            Assert.AreNotEqual(0, other.Flags & (byte)QuestStatusFlags.Eligible, "level 10 meets level.min 1");
        }

        [TestMethod]
        public void AStatusRequestWithAStaleOrNoHash_IsAnsweredWithTheCatalogState()
        {
            var rig = V3Rig(new ControlledRewards(), G("A"));
            var (hash, _, _) = FetchCatalog(rig);

            foreach (var held in new[] { 0UL, hash ^ 0xFF })
            {
                var before = rig.Sent.Count;
                Request(rig, QuestTrackerOp.StatusRequest, held);
                Assert.AreEqual(before + 1, rig.Sent.Count);
                Assert.AreEqual((byte)QuestTrackerKind.CatalogState, rig.Last[4]);
                Assert.AreEqual(hash, HashOf(rig.Last), "the current hash, so the client asks for the catalog");
            }

            Assert.AreEqual(0, OfKind(rig, QuestTrackerKind.Status).Count);
        }

        [TestMethod]
        public void TheStatus_WaitsForTheCooldownRows_AndGivesUpAfterFiveSeconds()
        {
            var rig = V3Rig(new ControlledRewards(), G("A", cooldown: "ACd"));
            var (hash, _, _) = FetchCatalog(rig);
            rig.WarmReady = false;
            var before = rig.Sent.Count;

            Request(rig, QuestTrackerOp.StatusRequest, hash);
            Assert.AreEqual(before, rig.Sent.Count, "waiting for the world quest rows");
            Assert.IsTrue(rig.Warmed.Contains("ACd"));

            rig.Tick(QuestTrackerFeed.WorldQuestWarmRetryMs);
            Assert.AreEqual(before, rig.Sent.Count, "still cold");

            rig.WarmReady = true;
            rig.Tick(QuestTrackerFeed.WorldQuestWarmRetryMs);
            Assert.AreEqual(1, rig.Sent.Skip(before).Count(b => b[4] == (byte)QuestTrackerKind.Status), "sent once the rows are warm");

            // A world database that never answers still gets a reply.
            rig.WarmReady = false;
            before = rig.Sent.Count;
            Request(rig, QuestTrackerOp.StatusRequest, hash);

            for (var i = 0; i < 12; i++)
                rig.Tick(QuestTrackerFeed.WorldQuestWarmRetryMs);

            Assert.AreEqual(1, rig.Sent.Skip(before).Count(b => b[4] == (byte)QuestTrackerKind.Status), "given up after 5 s: sent with what is known");
        }

        [TestMethod]
        public void ARepeatedStatusRequest_DoesNotPushTheColdCacheGiveUpBack()
        {
            var rig = V3Rig(new ControlledRewards(), G("A", cooldown: "ACd"));
            var (hash, _, _) = FetchCatalog(rig);
            rig.WarmReady = false;
            var before = rig.Sent.Count;

            // The client asks once a second (the documented ceiling) while the world database never answers: the wait still ends 5 s after the first ask.
            Request(rig, QuestTrackerOp.StatusRequest, hash);

            for (var i = 0; i < 8; i++)
            {
                rig.Tick(1000);
                Request(rig, QuestTrackerOp.StatusRequest, hash);
            }

            Assert.IsTrue(rig.Sent.Skip(before).Any(b => b[4] == (byte)QuestTrackerKind.Status), "answered with what is known although the cache stayed cold");
        }

        [TestMethod]
        public void TheStatusOfAHugeCatalog_ContinuesByFirstIndex_AcrossMessages()
        {
            var guides = Enumerable.Range(0, 5000).Select(i => G("G" + i.ToString("D5"))).ToArray();
            var rig = V3Rig(new ControlledRewards(), guides);
            var (hash, entries, _) = FetchCatalog(rig);
            var before = rig.Sent.Count;

            Request(rig, QuestTrackerOp.StatusRequest, hash);
            var parts = rig.Sent.Skip(before).Select(QuestTrackerWireV3Tests.ReadStatus).ToList();

            Assert.IsTrue(parts.Count > 1);
            Assert.IsTrue(rig.Sent.Skip(before).All(b => b.Length <= QuestTrackerWire.MaxChunkBytes));
            Assert.IsTrue(parts.All(p => p.Total == 5000 && p.Hash == hash));
            Assert.AreEqual(0, parts[0].FirstIndex);

            for (var i = 1; i < parts.Count; i++)
                Assert.AreEqual(parts[i - 1].FirstIndex + parts[i - 1].Records.Count, parts[i].FirstIndex);

            Assert.AreEqual(5000, parts.Sum(p => p.Records.Count));
        }

        [TestMethod]
        public void WhileTheKillSwitchIsOff_ARequestIsAnsweredWithDisabled()
        {
            var rig = V3Rig(new ControlledRewards(), G("A"));
            var (hash, _, _) = FetchCatalog(rig);
            rig.Enabled = false;
            var before = rig.Sent.Count;
            Request(rig, QuestTrackerOp.StatusRequest, hash);
            rig.Tick(300);

            Assert.AreEqual(0, rig.Sent.Skip(before).Count(b => b[4] == (byte)QuestTrackerKind.Status));
            Assert.IsTrue(rig.Sent.Skip(before).Any(b => b[4] == (byte)QuestTrackerKind.Disabled));
        }

        [TestMethod]
        public void TheBatchedStatus_ReadsTheSameAnswersAsTheScanOfTheRegistry_ForARealPlayer()
        {
            var player = QuestStatusPlayerKit.BarePlayer();
            var cache = new FakeQuestCache();
            var guides = Enumerable.Range(0, 60).Select(i => G("Q" + i.ToString("D2"), cooldown: i % 2 == 0 ? "Cd" + i : null, min: i % 7)).ToArray();

            for (var i = 0; i < guides.Length; i++)
            {
                var stamp = QuestTrackerEvaluator.CooldownStamp(guides[i]);
                cache.Cached(stamp, i % 3 == 0 ? 86400u : 604800u, i % 5 == 0 ? 1 : -1);

                if (i % 3 == 0)
                    QuestStatusPlayerKit.AddRow(player, stamp, 1 + i % 2, (uint)(ACE.Common.Time.GetUnixTime() - (i % 2 == 0 ? 1000 : 900000)));

                if (i % 4 == 0)
                    QuestStatusPlayerKit.AddRow(player, guides[i].Id + "A", 1, 5);

                // A row whose name differs from the guide's stamp only by case, and a second row of the same name: the scan takes the first match, ignoring case.
                if (i % 6 == 1)
                    QuestStatusPlayerKit.AddRow(player, (guides[i].Id + "A").ToLowerInvariant(), 1, 7);

                if (i % 8 == 0)
                    QuestStatusPlayerKit.AddRow(player, guides[i].Id + "A", 3, 9);

                if (i % 8 == 0 && stamp != null && i % 3 == 0)
                    QuestStatusPlayerKit.AddRow(player, stamp.ToUpperInvariant(), 9, 11);
            }

            var facts = new PlayerQuestStatusFacts(player, cache);
            var batched = QuestTrackerCatalog.BuildStatus(guides, facts, "Q03", false);

            for (var i = 0; i < guides.Length; i++)
            {
                var e = QuestTrackerLog.Entry(guides[i], facts, "Q03", false);   // the scan: GetQuest per lookup
                var flags = (e.Flags & QuestLogFlags.Primary) != 0 ? QuestStatusFlags.Primary : 0;
                flags |= (e.Flags & QuestLogFlags.Started) != 0 ? QuestStatusFlags.Started : 0;
                flags |= (e.Flags & QuestLogFlags.Complete) != 0 ? QuestStatusFlags.Complete : 0;
                flags |= (e.Flags & QuestLogFlags.Cooldown) != 0 ? QuestStatusFlags.Cooldown : 0;
                flags |= (e.Flags & QuestLogFlags.Eligible) != 0 ? QuestStatusFlags.Eligible : 0;
                flags |= (e.Flags2 & QuestLogFlags2.MaxSolvesReached) != 0 ? QuestStatusFlags.MaxSolvesReached : 0;

                Assert.AreEqual(flags, batched[i].Flags, guides[i].Id);
                Assert.AreEqual(e.Kind, batched[i].Kind, guides[i].Id);
                Assert.AreEqual(e.AvailableAtUnix, batched[i].AvailableAtUnix, guides[i].Id);
            }

            Assert.IsTrue(batched.Select(r => r.Group).Distinct().Count() > 1, "the sample spans more than one group");
        }

        [TestMethod]
        public void TheGroupRule_IsTheDwWebListRule()
        {
            const QuestKind U = QuestKind.Unknown;
            const QuestKind O = QuestKind.Once;
            const QuestKind D = QuestKind.Daily;
            const QuestKind R = QuestKind.Repeatable;

            // complete, started, cooldown, availableAt, kind, maxSolvesReached
            Assert.AreEqual(QuestStatusGroup.CompleteRepeatable, QuestTrackerCatalog.GroupOf(true, true, true, 0, U, false), "complete, unknown kind, cooldown");
            Assert.AreEqual(QuestStatusGroup.CompleteRepeatable, QuestTrackerCatalog.GroupOf(true, true, false, 5, U, false), "complete, unknown kind, available time");
            Assert.AreEqual(QuestStatusGroup.Complete, QuestTrackerCatalog.GroupOf(true, true, false, 0, U, false), "complete, unknown kind, neither");
            Assert.AreEqual(QuestStatusGroup.Complete, QuestTrackerCatalog.GroupOf(true, true, true, 5, O, false), "once");
            Assert.AreEqual(QuestStatusGroup.Complete, QuestTrackerCatalog.GroupOf(true, true, false, 0, D, true), "solve limit reached");
            Assert.AreEqual(QuestStatusGroup.CompleteRepeatable, QuestTrackerCatalog.GroupOf(true, true, false, 0, D, false));
            Assert.AreEqual(QuestStatusGroup.CompleteRepeatable, QuestTrackerCatalog.GroupOf(true, true, false, 0, R, false));
            Assert.AreEqual(QuestStatusGroup.InProgress, QuestTrackerCatalog.GroupOf(false, true, true, 9, D, false));
            Assert.AreEqual(QuestStatusGroup.NotStarted, QuestTrackerCatalog.GroupOf(false, false, false, 0, O, false));
        }
    }
}
