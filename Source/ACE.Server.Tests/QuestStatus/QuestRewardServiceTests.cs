using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;

using ACE.Entity.Enum;
using ACE.Server.Managers;
using ACE.Server.QuestStatus;
using ACE.Server.QuestTracker;
using ACE.Server.Tests.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestStatus.RewardKit;
using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestStatus
{
    /// <summary>The reward service: answers Pending without blocking, builds once per catalog in the background, and wakes the feed when done.</summary>
    [TestClass]
    public class QuestRewardServiceTests
    {
        [ClassInitialize]
        public static void ClassInit(TestContext _) => DefaultPropertyManager.LoadDefaultProperties();

        private const uint Npc = 9001;

        private static QuestGuide GuideOf(string id = "Rewarded")
            => Guide(id, new[] { Step("a", Stamp("DoneStamp")) }, complete: Stamp("DoneStamp"), giver: new QuestGuideGiver((int)Npc, "Giver"));

        private static FakeRewardWorld PayingWorld()
            => new FakeRewardWorld().Npc(Npc, false, Set(EmoteCategory.Use, null, Stmp("DoneStamp"), Xp(30000000)));

        private sealed class ThrowingWorld : IQuestRewardWorld
        {
            public QuestRewardNpc GetNpc(uint wcid) => throw new InvalidOperationException("database is down");
            public QuestRewardItem GetItem(uint wcid) => null;
            public IReadOnlyDictionary<string, IReadOnlyList<uint>> WcidsByStamp(IReadOnlyCollection<string> stamps) => throw new InvalidOperationException("database is down");
        }

        [TestMethod]
        public void Get_IsPendingAtOnce_BuildsOncePerCatalogInTheBackground_ThenAnswersFromTheCache()
        {
            var queue = new List<Action>();
            var guide = GuideOf();
            var catalog = Catalog(guide);
            var world = PayingWorld();
            var service = new QuestRewardService(world, () => catalog, queue.Add);

            var first = service.Get(guide);
            Assert.AreEqual(QuestRewardStatus.Pending, first.Status);
            Assert.AreEqual(0, first.Lines.Count);
            Assert.AreEqual(0, world.NpcCalls, "nothing is read on the calling thread");
            Assert.AreEqual(1, queue.Count);

            Assert.AreEqual(QuestRewardStatus.Pending, service.Get(guide).Status, "still pending while the build has not run");
            Assert.AreEqual(1, queue.Count, "the build is queued once, not once per ask");

            var epoch = service.Epoch;
            queue[0]();

            Assert.AreNotEqual(epoch, service.Epoch, "finishing the build changes the epoch");

            var done = service.Get(guide);
            Assert.AreEqual(QuestRewardStatus.Derived, done.Status);
            CollectionAssert.AreEqual(new[] { "30,000,000 XP" }, done.Lines.ToList());

            var calls = world.NpcCalls;
            service.Get(guide);
            Assert.AreEqual(calls, world.NpcCalls, "answered from the cache");
            Assert.AreEqual(1, queue.Count);
        }

        [TestMethod]
        public void AReloadedCatalog_HasNewGuideInstances_AndIsComputedAgain()
        {
            var queue = new List<Action>();
            var catalog = Catalog(GuideOf());
            var world = PayingWorld();
            var service = new QuestRewardService(world, () => catalog, queue.Add);

            service.Get(catalog.Get("Rewarded"));
            queue[0]();
            var settled = service.Get(catalog.Get("Rewarded"));
            Assert.AreEqual(QuestRewardStatus.Derived, settled.Status);
            var epoch = service.Epoch;

            // The catalog is swapped (a reload): the new instance of the same guide is computed again. Its definition is unchanged, so until the
            // pass finishes it answers the block already settled (not Pending: a client's cached catalog stays valid), and the pass has the last word.
            world.Npc(Npc, false, Set(EmoteCategory.Use, null, Stmp("DoneStamp"), Xp(5)));
            catalog = Catalog(GuideOf());

            var carried = service.Get(catalog.Get("Rewarded"));
            Assert.AreEqual(QuestRewardStatus.Derived, carried.Status);
            CollectionAssert.AreEqual(settled.Lines.ToList(), carried.Lines.ToList(), "the settled block, shown while the pass runs again");
            Assert.AreEqual(2, queue.Count);
            queue[1]();
            CollectionAssert.AreEqual(new[] { "5 XP" }, service.Get(catalog.Get("Rewarded")).Lines.ToList());
            Assert.AreNotEqual(epoch, service.Epoch, "the new derivation differed, so the epoch moved");
        }

        [TestMethod]
        public void AGuideOutsideTheLiveCatalog_IsUnknown_NotPendingForever()
        {
            var queue = new List<Action>();
            var service = new QuestRewardService(PayingWorld(), () => Catalog(GuideOf("Other")), queue.Add);

            Assert.AreEqual(QuestRewardStatus.Unknown, service.Get(GuideOf("Rewarded")).Status);
            Assert.AreEqual(QuestRewardStatus.Unknown, service.Get(null).Status);
            Assert.AreEqual(0, queue.Count);
        }

        [TestMethod]
        public void ADatabaseThatThrows_LeavesEveryGuideUnknown_AndStillWakesTheFeed()
        {
            var queue = new List<Action>();
            var guide = GuideOf();
            var catalog = Catalog(guide);
            var service = new QuestRewardService(new ThrowingWorld(), () => catalog, queue.Add);

            service.Get(guide);
            var epoch = service.Epoch;
            queue[0]();

            Assert.AreEqual(QuestRewardStatus.Unknown, service.Get(guide).Status);
            Assert.AreNotEqual(epoch, service.Epoch);
        }

        private sealed class FlakyWorld : IQuestRewardWorld
        {
            private readonly FakeRewardWorld inner;
            public bool Down = true;
            public bool ReverseDown;
            public int ReverseCalls;
            public readonly HashSet<uint> DownFor = new();

            public FlakyWorld(FakeRewardWorld inner) => this.inner = inner;

            public QuestRewardNpc GetNpc(uint wcid) => Down || DownFor.Contains(wcid) ? throw new InvalidOperationException("database is down") : inner.GetNpc(wcid);
            public QuestRewardItem GetItem(uint wcid) => inner.GetItem(wcid);
            public IReadOnlyDictionary<string, IReadOnlyList<uint>> WcidsByStamp(IReadOnlyCollection<string> stamps)
            {
                ReverseCalls++;
                return ReverseDown ? throw new InvalidOperationException("database is down") : inner.WcidsByStamp(stamps);
            }
        }

        [TestMethod]
        public void AGuideThatFailed_IsUnknownUntilItsBackoffPasses_ThenDerivedAgain_WithTheBackoffDoubling()
        {
            var queue = new List<Action>();
            var guide = GuideOf();
            var catalog = Catalog(guide);
            var world = new FlakyWorld(PayingWorld());
            var now = new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
            var service = new QuestRewardService(world, () => catalog, queue.Add, () => now);

            Assert.AreEqual(QuestRewardStatus.Pending, service.Get(guide).Status);
            queue[0]();
            Assert.AreEqual(QuestRewardStatus.Unknown, service.Get(guide).Status, "the pass failed");
            Assert.AreEqual(1, queue.Count);

            now += TimeSpan.FromSeconds(29);
            Assert.AreEqual(QuestRewardStatus.Unknown, service.Get(guide).Status);
            Assert.AreEqual(1, queue.Count, "no retry inside the first backoff (30 s)");

            // The first retry fails too: the next backoff is twice as long.
            now += TimeSpan.FromSeconds(2);
            Assert.AreEqual(QuestRewardStatus.Unknown, service.Get(guide).Status, "Unknown, not Pending, while the retry is queued");
            Assert.AreEqual(2, queue.Count);
            service.Get(guide);
            Assert.AreEqual(2, queue.Count, "one retry is queued at a time");
            queue[1]();

            now += TimeSpan.FromSeconds(59);
            service.Get(guide);
            Assert.AreEqual(2, queue.Count, "the second backoff is 60 s");

            now += TimeSpan.FromSeconds(2);
            world.Down = false;
            service.Get(guide);
            Assert.AreEqual(3, queue.Count);

            var epoch = service.Epoch;
            queue[2]();

            Assert.AreNotEqual(epoch, service.Epoch, "a retry wakes the feed");
            var done = service.Get(guide);
            Assert.AreEqual(QuestRewardStatus.Derived, done.Status);
            CollectionAssert.AreEqual(new[] { "30,000,000 XP" }, done.Lines.ToList());
            Assert.AreEqual(3, queue.Count, "a derived guide is never queued again");
        }

        [TestMethod]
        public void ARetry_DerivesOnlyTheGuidesThatFailed()
        {
            var queue = new List<Action>();
            var good = GuideOf("Good");
            var bad = Guide("Bad", new[] { Step("a", Stamp("BadStamp")) }, complete: Stamp("BadStamp"), giver: new QuestGuideGiver(9002, "Other"));
            var catalog = Catalog(good, bad);
            var fake = PayingWorld().Npc(9002, false, Set(EmoteCategory.Use, null, Stmp("BadStamp"), Xp(7)));
            var world = new FlakyWorld(fake) { DownFor = { 9002 }, Down = false };
            var now = DateTime.UtcNow;
            var service = new QuestRewardService(world, () => catalog, queue.Add, () => now);

            service.Get(good);
            queue[0]();

            Assert.AreEqual(QuestRewardStatus.Derived, service.Get(good).Status);
            Assert.AreEqual(QuestRewardStatus.Unknown, service.Get(bad).Status);
            var calls = fake.NpcCalls;

            now += TimeSpan.FromMinutes(1);
            world.DownFor.Clear();
            service.Get(bad);
            queue[1]();

            Assert.AreEqual(QuestRewardStatus.Derived, service.Get(bad).Status);
            CollectionAssert.AreEqual(new[] { "7 XP" }, service.Get(bad).Lines.ToList());
            Assert.AreEqual(calls + 1, fake.NpcCalls, "only the failed guide's NPC was read again");
        }

        [TestMethod]
        public void FiveGuidesThatFailTogether_RetryInOnePass_AndAFailedRetryWakesNobody()
        {
            var queue = new List<Action>();
            var guides = Enumerable.Range(1, 5).Select(i => GuideOf("G" + i)).ToArray();
            var catalog = Catalog(guides);
            var world = new FlakyWorld(PayingWorld());
            var now = new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
            var service = new QuestRewardService(world, () => catalog, queue.Add, () => now);

            service.Get(guides[0]);
            queue[0]();
            Assert.IsTrue(guides.All(g => service.Get(g).Status == QuestRewardStatus.Unknown));

            now += TimeSpan.FromSeconds(31);

            foreach (var g in guides)
                service.Get(g);

            Assert.AreEqual(2, queue.Count, "one retry pass for the catalog, not one per guide");

            var epoch = service.Epoch;
            queue[1]();
            Assert.AreEqual(epoch, service.Epoch, "a retry that changed nothing wakes nobody");

            // The retry is over, the backoff doubled for every guide (60 s): the next window queues one pass again, not before.
            now += TimeSpan.FromSeconds(31);
            foreach (var g in guides)
                service.Get(g);
            Assert.AreEqual(2, queue.Count);

            now += TimeSpan.FromSeconds(31);
            world.Down = false;
            foreach (var g in guides)
                service.Get(g);
            Assert.AreEqual(3, queue.Count);
            queue[2]();

            Assert.AreNotEqual(epoch, service.Epoch);
            Assert.IsTrue(guides.All(g => service.Get(g).Status == QuestRewardStatus.Derived));
        }

        [TestMethod]
        public void AReverseIndexQueryThatThrows_LeavesEveryGuideRetryable_NotCachedAsUnknown()
        {
            // Guides with no giver or NPC step: the reverse index is the only way to find the stamp's writer (the shipped anchor-only guides).
            QuestGuide AnchorOnly(string id, string stamp) => Guide(id, new[] { Step("a", Stamp(stamp)) }, complete: Stamp(stamp));

            var queue = new List<Action>();
            var g1 = AnchorOnly("R1", "S1");
            var g2 = AnchorOnly("R2", "S2");
            var catalog = Catalog(g1, g2);
            var fake = new FakeRewardWorld()
                .Npc(9001, false, Set(EmoteCategory.Use, null, Stmp("S1"), Xp(11)))
                .Npc(9002, false, Set(EmoteCategory.Use, null, Stmp("S2"), Xp(22)));
            fake.Reverse["S1"] = new uint[] { 9001 };
            fake.Reverse["S2"] = new uint[] { 9002 };
            var world = new FlakyWorld(fake) { Down = false, ReverseDown = true };
            var now = new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
            var service = new QuestRewardService(world, () => catalog, queue.Add, () => now);

            service.Get(g1);
            queue[0]();

            now += TimeSpan.FromSeconds(31);
            world.ReverseDown = false;
            service.Get(g2);
            Assert.AreEqual(2, queue.Count);
            queue[1]();

            CollectionAssert.AreEqual(new[] { "11 XP" }, service.Get(g1).Lines.ToList());
            CollectionAssert.AreEqual(new[] { "22 XP" }, service.Get(g2).Lines.ToList());
        }

        [TestMethod]
        public void AFailedReverseIndexQuery_IsRememberedForThePass_NotReissuedPerGuide()
        {
            QuestGuide AnchorOnly(string id, string stamp) => Guide(id, new[] { Step("a", Stamp(stamp)) }, complete: Stamp(stamp));

            var queue = new List<Action>();
            var guides = new[] { AnchorOnly("R1", "S1"), AnchorOnly("R2", "S2"), AnchorOnly("R3", "S3") };
            var catalog = Catalog(guides);
            var world = new FlakyWorld(new FakeRewardWorld()) { Down = false, ReverseDown = true };
            var service = new QuestRewardService(world, () => catalog, queue.Add);

            service.Get(guides[0]);
            queue[0]();

            Assert.AreEqual(1, world.ReverseCalls, "one query for the pass, not one per guide");
            Assert.IsTrue(guides.All(g => service.Get(g).Status == QuestRewardStatus.Unknown));
        }

        private sealed class BlockingWorld : IQuestRewardWorld
        {
            public readonly ManualResetEventSlim Reached = new(false);
            public readonly ManualResetEventSlim Release = new(false);

            public QuestRewardNpc GetNpc(uint wcid)
            {
                if (wcid == 9001)
                    throw new InvalidOperationException("database is down");

                Reached.Set();
                Release.Wait(TimeSpan.FromSeconds(10));
                return null;
            }

            public QuestRewardItem GetItem(uint wcid) => null;
            public IReadOnlyDictionary<string, IReadOnlyList<uint>> WcidsByStamp(IReadOnlyCollection<string> stamps) => new Dictionary<string, IReadOnlyList<uint>>();
        }

        [TestMethod]
        public void ARetry_NeverOverlapsASlowFirstPass()
        {
            var queue = new List<Action>();
            var failing = Guide("G1", new[] { Step("a", Stamp("S1")) }, complete: Stamp("S1"), giver: new QuestGuideGiver(9001, "A"));
            var slow = Guide("G2", new[] { Step("a", Stamp("S2")) }, complete: Stamp("S2"), giver: new QuestGuideGiver(9002, "B"));
            var catalog = Catalog(failing, slow);
            var world = new BlockingWorld();
            var now = new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
            var service = new QuestRewardService(world, () => catalog, queue.Add, () => now);

            service.Get(failing);
            var pass = System.Threading.Tasks.Task.Run(queue[0]);

            // The first pass has failed guide 1 and is stuck on guide 2.
            Assert.IsTrue(world.Reached.Wait(TimeSpan.FromSeconds(10)));
            Assert.AreEqual(QuestRewardStatus.Unknown, service.Get(failing).Status);

            now += TimeSpan.FromSeconds(31);
            service.Get(failing);
            Assert.AreEqual(1, queue.Count, "no retry while the first pass runs");

            world.Release.Set();
            pass.Wait(TimeSpan.FromSeconds(10));

            service.Get(failing);
            Assert.AreEqual(2, queue.Count, "once the first pass is over, the retry is queued");
        }

        // ------------------------------------------------------------------ on the wire, through the feed

        private static byte[] TailOf(byte[] b)
        {
            var blockLen = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(QuestTrackerWire.HeaderLength));
            var start = QuestTrackerWire.HeaderLength + 2;
            var p = start + 8;

            for (var i = 0; i < 4; i++)
                p += 2 + BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(p));

            return b.AsSpan(p, start + blockLen - p).ToArray();
        }

        private static List<string> LinesOfTail(byte[] tail)
        {
            var lines = new List<string>();
            var p = 8;

            for (var i = 0; i < tail[7]; i++)
            {
                var len = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(p));
                lines.Add(Encoding.UTF8.GetString(tail, p + 2, len));
                p += 2 + len;
            }

            return lines;
        }

        [TestMethod]
        public void TheTracker_SendsPending_ThenDerived_AfterTheBackgroundBuild()
        {
            var queue = new List<Action>();
            var guide = GuideOf();
            var catalog = Catalog(guide);
            var service = new QuestRewardService(PayingWorld(), () => catalog, queue.Add);

            var rig = new FeedRig(rewards: service) { Catalog = catalog, Primary = "v1|" + guide.Id };
            rig.Feed.SetClientVersion(2);
            rig.Tick();

            var tail = TailOf(rig.Last);
            Assert.AreEqual((byte)QuestRewardStatus.Pending, tail[5], "Pending until the build is ready");
            Assert.AreEqual(0, tail[7], "no lines yet");

            var sentBefore = rig.Sent.Count;
            rig.Tick(300);
            Assert.AreEqual(sentBefore, rig.Sent.Count, "nothing changes while the build has not run");

            queue.Single()();
            rig.Tick(300);

            Assert.IsTrue(rig.Sent.Count > sentBefore, "the finished build re-sends the block without any other trigger");
            tail = TailOf(rig.Last);
            Assert.AreEqual((byte)QuestRewardStatus.Derived, tail[5]);
            Assert.AreEqual(0, tail[6], "no flags for a single always-present award");
            CollectionAssert.AreEqual(new[] { "30,000,000 XP" }, LinesOfTail(tail));
        }

        [TestMethod]
        public void TheTracker_WithoutAService_StaysUnknown()
        {
            var guide = GuideOf();
            var rig = new FeedRig { Catalog = Catalog(guide), Primary = "v1|" + guide.Id };
            rig.Feed.SetClientVersion(2);
            rig.Tick();

            Assert.AreEqual((byte)QuestRewardStatus.Unknown, TailOf(rig.Last)[5]);
        }

        [TestMethod]
        public void TheProductionSubscribe_HandsTheFeedTheSharedRewardService()
        {
            // The consumer pin: the service is only worth anything if the live feed is built with it (the default answers every guide Unknown).
            var dir = AppContext.BaseDirectory;

            while (dir != null && !System.IO.File.Exists(System.IO.Path.Combine(dir, "Source", "ACE.sln")))
                dir = System.IO.Path.GetDirectoryName(dir);

            Assert.IsNotNull(dir, "repo root not found by walking up from the test output");

            var text = System.IO.File.ReadAllText(System.IO.Path.Combine(dir, "Source", "ACE.Server", "WorldObjects", "Player_QuestTracker.cs"));
            StringAssert.Contains(text, "Rewards = QuestRewardService.Shared,");
        }
    }
}
