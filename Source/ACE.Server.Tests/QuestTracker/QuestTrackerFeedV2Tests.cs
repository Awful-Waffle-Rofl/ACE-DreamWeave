using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;

using ACE.Server.Managers;
using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>Contract v2 on the feed: negotiation, the quest block tail, the kind resolver, op List and QuestStarted.</summary>
    [TestClass]
    public class QuestTrackerFeedV2Tests
    {
        [ClassInitialize]
        public static void ClassInit(TestContext _) => DefaultPropertyManager.LoadDefaultProperties();

        private static QuestGuide Tracked() => Guide("Tracked", new[] { Step("a", Stamp("TA")) }, title: "Tracked Quest", levelMin: 5, levelMax: 20);

        private static QuestGuide Other(string id = "Other") => Guide(id, new[] { Step("a", Stamp(id + "A")), Step("b", Stamp(id + "B")) }, title: id + " Quest", levelMin: 12);

        private static FeedRig Rig(uint version, params QuestGuide[] guides)
        {
            var rig = new FeedRig { Catalog = Catalog(guides), Primary = "v1|" + guides[0].Id };

            if (version >= 2)
                rig.Feed.SetClientVersion(version);

            return rig;
        }

        private static uint VersionOf(byte[] b) => BinaryPrimitives.ReadUInt32LittleEndian(b);

        private static List<byte[]> OfKind(FeedRig rig, QuestTrackerKind kind) => rig.Sent.Where(b => b[4] == (byte)kind).ToList();

        /// <summary>The v2 tail of a tracker body: from the end of the attribution string to the end of the quest block.</summary>
        private static byte[] TailOf(byte[] b)
        {
            var blockLen = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(QuestTrackerWire.HeaderLength));
            var start = QuestTrackerWire.HeaderLength + 2;
            var p = start + 8;

            for (var i = 0; i < 4; i++)
                p += 2 + BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(p));

            return b.AsSpan(p, start + blockLen - p).ToArray();
        }

        // ------------------------------------------------------------------ negotiation

        [TestMethod]
        public void NegotiatedVersion_IsMinOfClientAndTwo_NeverBelowOne()
        {
            Assert.AreEqual(1u, QuestTrackerWire.Negotiate(1));
            Assert.AreEqual(2u, QuestTrackerWire.Negotiate(2));
            Assert.AreEqual(3u, QuestTrackerWire.Negotiate(3));
            Assert.AreEqual(4u, QuestTrackerWire.Negotiate(4)); // v4 raised the cap from 3 (quest-tracker-v4.md)
            Assert.AreEqual(5u, QuestTrackerWire.Negotiate(5)); // v5 raised it from 4 (quest-tracker-v5.md)
            Assert.AreEqual(10u, QuestTrackerWire.Negotiate(uint.MaxValue)); // v10 raised it from 9 (quest-tracker-v10.md)
            Assert.AreEqual(1u, QuestTrackerWire.Negotiate(0));

            var rig = Rig(1, Tracked());
            Assert.AreEqual(1u, rig.Feed.WireVersion);
            rig.Feed.SetClientVersion(11);
            Assert.AreEqual(10u, rig.Feed.WireVersion);
        }

        [TestMethod]
        public void AV1Subscriber_GetsV1Bytes_NoTailAndNothingElse()
        {
            var rig = Rig(1, Tracked(), Other());
            rig.Tick();

            Assert.AreEqual(1, rig.Sent.Count);
            Assert.AreEqual(1u, VersionOf(rig.Last));

            var v1 = QuestTrackerWire.EncodeTracker(QuestTrackerWireTests.Now, QuestTrackerView.Empty);
            Assert.AreEqual(v1.Length, QuestTrackerWire.EncodeTracker(QuestTrackerWireTests.Now, QuestTrackerView.Empty, 1).Length);

            // Same state at v2 is the v1 body plus exactly the 8-byte tail (no lines) and the header version.
            var v2 = Rig(2, Tracked(), Other());
            v2.Tick();
            Assert.AreEqual(rig.Last.Length + 8, v2.Last.Length);
            Assert.AreEqual(2u, VersionOf(v2.Last));
            var v1Block = BinaryPrimitives.ReadUInt16LittleEndian(rig.Last.AsSpan(12));
            Assert.AreEqual(v1Block + 8, BinaryPrimitives.ReadUInt16LittleEndian(v2.Last.AsSpan(12)), "blockLength grows by the tail");
            Assert.IsTrue(rig.Last.Skip(14).Take(v1Block).SequenceEqual(v2.Last.Skip(14).Take(v1Block)), "the v1 fields of the quest block are unchanged");
            Assert.IsTrue(rig.Last.Skip(14 + v1Block).SequenceEqual(v2.Last.Skip(14 + v1Block + 8)), "steps and pin follow the tail unchanged");
        }

        [TestMethod]
        public void TheSubscribeVersion_ReachesTheFeed_OfTheProductionPlayer()
        {
            var player = ACE.Server.Tests.QuestStatus.QuestStatusPlayerKit.BarePlayer();
            player.OnQuestTrackerSubscribe(1);
            Assert.AreEqual(1u, player.QuestTracker.WireVersion, "a v1 client");

            player.OnQuestTrackerSubscribe(2);
            Assert.AreEqual(2u, player.QuestTracker.WireVersion, "a later Subscribe at 2 upgrades the session");

            var second = ACE.Server.Tests.QuestStatus.QuestStatusPlayerKit.BarePlayer();
            second.OnQuestTrackerSubscribe(11);
            Assert.AreEqual(10u, second.QuestTracker.WireVersion, "min(client, 10)");

            var legacy = ACE.Server.Tests.QuestStatus.QuestStatusPlayerKit.BarePlayer();
            legacy.OnQuestTrackerSubscribe();
            Assert.AreEqual(1u, legacy.QuestTracker.WireVersion);
        }

        [TestMethod]
        public void AV1Subscriber_NeverGetsQuestStarted_AndOpListIsIgnored()
        {
            var rig = Rig(1, Tracked(), Other());
            rig.Tick();
            rig.Facts.Stamp("OtherA");
            rig.Feed.OnQuestChanged("OtherA");
            rig.Tick(300);

            Assert.AreEqual(0, OfKind(rig, QuestTrackerKind.QuestStarted).Count);
            Assert.AreEqual(0, rig.Feed.StartedSendCount);

            var warmedBefore = rig.Warmed.Count;
            rig.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.List, 0, ""));
            Assert.AreEqual(warmedBefore, rig.Warmed.Count, "op 8 spends no warm on a v1 session");
            rig.Tick(300);
            Assert.AreEqual(0, OfKind(rig, QuestTrackerKind.Log).Count, "op 8 is out of range for a v1 session: no Log reply");
            Assert.AreEqual((byte)QuestTrackerKind.Tracker, rig.Last[4], "answered like an unknown op: the tracker");
            Assert.AreEqual(1u, VersionOf(rig.Last));
        }

        [TestMethod]
        public void AV2Subscriber_GetsAV2Header_AndTheTail()
        {
            var rig = Rig(2, Tracked(), Other());
            rig.Tick();

            Assert.AreEqual(2u, VersionOf(rig.Last));
            var tail = TailOf(rig.Last);

            Assert.AreEqual(5, BinaryPrimitives.ReadUInt16LittleEndian(tail), "levelMin from level.min");
            Assert.AreEqual(20, BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(2)), "levelMax from level.max");
            Assert.AreEqual((byte)QuestKind.Unknown, tail[4], "no world row yet");
            Assert.AreEqual((byte)QuestRewardStatus.Unknown, tail[5], "A3 fills rewards later");
            Assert.AreEqual(0, tail[6]);
            Assert.AreEqual(0, tail[7], "lineCount 0");
            Assert.AreEqual(8, tail.Length);
        }

        [TestMethod]
        public void AGuideWithNoLevel_SendsZeroLevels_AndTheKindFollowsTheWorldRow()
        {
            var g = Guide("NoLevel", new[] { Step("a", Stamp("NA")) }, levelMin: null);
            var rig = Rig(2, g);
            rig.Facts.WorldRow("NoLevelDone", maxSolves: 1, minDelta: 0);
            rig.Tick();

            var tail = TailOf(rig.Last);
            Assert.AreEqual(0, BinaryPrimitives.ReadUInt16LittleEndian(tail));
            Assert.AreEqual(0, BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(2)));
            Assert.AreEqual((byte)QuestKind.Once, tail[4]);
        }

        [TestMethod]
        public void ASecondSubscribeAtV2_ResendsInV2()
        {
            var rig = Rig(1, Tracked());
            rig.Tick();
            Assert.AreEqual(1u, VersionOf(rig.Last));

            rig.Feed.SetClientVersion(2);
            rig.Tick();
            Assert.AreEqual(2, rig.Sent.Count);
            Assert.AreEqual(2u, VersionOf(rig.Last));
        }

        [TestMethod]
        public void TheKillSwitch_AnswersDisabledInTheSessionVersion()
        {
            var rig = Rig(2, Tracked());
            rig.Tick();
            rig.Enabled = false;
            rig.Feed.Resync();
            rig.Tick(300);

            Assert.AreEqual(2u, VersionOf(rig.Last));
            Assert.AreEqual((byte)QuestTrackerKind.Disabled, rig.Last[4]);
        }

        // ------------------------------------------------------------------ quest kind

        private static QuestKind KindFor(int? maxSolves, int minDelta)
        {
            var g = Guide("K", new[] { Step("a", Stamp("KA")) });
            var facts = new FakeTrackerFacts();

            if (maxSolves != null)
                facts.WorldRow("KDone", maxSolves.Value, minDelta);

            return QuestKindResolver.Resolve(g, facts);
        }

        [TestMethod]
        public void QuestKind_OnceDailyRepeatableUnknown()
        {
            Assert.AreEqual(QuestKind.Once, KindFor(1, 0), "MaxSolves 1");
            Assert.AreEqual(QuestKind.Once, KindFor(1, 999_999), "MaxSolves 1 wins over a long MinDelta");
            Assert.AreEqual(QuestKind.Daily, KindFor(-1, 86400), "exactly one day is Daily");
            Assert.AreEqual(QuestKind.Daily, KindFor(-1, 0));
            Assert.AreEqual(QuestKind.Daily, KindFor(5, 3600));
            Assert.AreEqual(QuestKind.Repeatable, KindFor(-1, 86401), "one second more is Repeatable");
            Assert.AreEqual(QuestKind.Repeatable, KindFor(-1, 604800));
            Assert.AreEqual(QuestKind.Unknown, KindFor(null, 0), "no row, or a cold cache");
        }

        [TestMethod]
        public void QuestKind_UsesTheCooldownStamp_NotTheCompleteStampWhenOneIsSet()
        {
            var g = Guide("K", new[] { Step("a", Stamp("KA")) }, cooldownStamp: "KCool");
            var facts = new FakeTrackerFacts().WorldRow("KDone", 1, 0).WorldRow("KCool", -1, 86401);
            Assert.AreEqual(QuestKind.Repeatable, QuestKindResolver.Resolve(g, facts));
        }

        [TestMethod]
        public void PlayerFacts_GetRawMinDelta_IsRaw_WhateverTheMinDeltaRate()
        {
            var player = ACE.Server.Tests.QuestStatus.QuestStatusPlayerKit.BarePlayer();
            var cache = new ACE.Server.Tests.QuestStatus.FakeQuestCache().Cached("Timed", minDelta: 7200, maxSolves: -1);

            foreach (var rate in new[] { 0.5, 1.0, 2.0 })
            {
                var facts = new ACE.Server.QuestStatus.PlayerQuestStatusFacts(player, cache, () => rate);
                Assert.AreEqual(7200, facts.GetRawMinDelta("Timed"), "raw at rate " + rate);
            }

            // The scaled value does move with the rate (a solved row's next-solve time), which is why it is not used.
            QuestStatusPlayerKitAddRow(player);
            var half = new ACE.Server.QuestStatus.PlayerQuestStatusFacts(player, cache, () => 0.5).GetNextSolveUnix("Timed");
            var dbl = new ACE.Server.QuestStatus.PlayerQuestStatusFacts(player, cache, () => 2.0).GetNextSolveUnix("Timed");
            Assert.AreNotEqual(half, dbl);

            Assert.IsNull(new ACE.Server.QuestStatus.PlayerQuestStatusFacts(player, cache, () => 1.0).GetRawMinDelta("NotInWorld"), "a miss is null");
        }

        private static void QuestStatusPlayerKitAddRow(ACE.Server.WorldObjects.Player player)
            => ACE.Server.Tests.QuestStatus.QuestStatusPlayerKit.AddRow(player, "Timed", 1, 1_000_000);

        [TestMethod]
        public void LogEntry_CarriesTheKind_AndMaxSolvesReached()
        {
            var g = Guide("K", new[] { Step("a", Stamp("KA")) });
            var facts = new FakeTrackerFacts().WorldRow("KDone", 1, 0).MaxedOut("KDone");

            var entry = QuestTrackerLog.Entry(g, facts, null);
            Assert.AreEqual(QuestKind.Once, entry.Kind);
            Assert.AreEqual(QuestLogFlags2.MaxSolvesReached, entry.Flags2);

            var open = QuestTrackerLog.Entry(g, new FakeTrackerFacts().WorldRow("KDone", 1, 0), null);
            Assert.AreEqual((QuestLogFlags2)0, open.Flags2);
        }

        // ------------------------------------------------------------------ op List

        private static QuestGuide[] Many(int n) => Enumerable.Range(0, n).Select(i => Guide("G" + i.ToString("D3"), new[] { Step("a", Stamp("S" + i)) }, title: "Quest " + i.ToString("D3"))).ToArray();

        [TestMethod]
        public void OpList_ReturnsTheWholeCatalogInOnePage()
        {
            var rig = Rig(2, Many(25));
            rig.Tick();
            rig.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.List, 0, ""));

            var log = OfKind(rig, QuestTrackerKind.Log).Single();
            Assert.AreEqual(2u, VersionOf(log));
            Assert.AreEqual(25, BinaryPrimitives.ReadUInt16LittleEndian(log.AsSpan(6)), "count: 25 entries, past the 10-entry page size");
            Assert.AreEqual(0, BinaryPrimitives.ReadUInt16LittleEndian(log.AsSpan(12)), "page 0");
            Assert.AreEqual(1, BinaryPrimitives.ReadUInt16LittleEndian(log.AsSpan(14)), "pages 1");
        }

        [TestMethod]
        public void OpList_IsCappedAt256Entries()
        {
            var rig = Rig(2, Many(300));
            rig.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.List, 0, ""));

            var log = OfKind(rig, QuestTrackerKind.Log).Single();
            Assert.AreEqual(256, BinaryPrimitives.ReadUInt16LittleEndian(log.AsSpan(6)));
            Assert.AreEqual(1, BinaryPrimitives.ReadUInt16LittleEndian(log.AsSpan(14)));
        }

        [TestMethod]
        public void OpList_WaitsForTheColdCache_ThenRetries_AndWarmsEveryCooldownStamp()
        {
            var rig = Rig(2, Many(25));
            rig.WarmReady = false;
            rig.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.List, 0, ""));

            Assert.AreEqual(0, OfKind(rig, QuestTrackerKind.Log).Count, "no reply while the rows load");
            // Every guide, not one page: its cooldown stamp, and (the repeat-run rule covers these guides) the stamp its step reads.
            CollectionAssert.AreEquivalent(Enumerable.Range(0, 25).SelectMany(i => new[] { "G" + i.ToString("D3") + "Done", "S" + i }).ToArray(),
                rig.Warmed.Distinct().ToArray());

            rig.WarmReady = true;
            rig.Tick(QuestTrackerFeed.WorldQuestWarmRetryMs);

            var log = OfKind(rig, QuestTrackerKind.Log).Single();
            Assert.AreEqual(25, BinaryPrimitives.ReadUInt16LittleEndian(log.AsSpan(6)), "the retry answers with the whole catalog, not a page");
        }

        [TestMethod]
        public void OpList_GivesUpAndAnswersAfterTheWarmDeadline()
        {
            var rig = Rig(2, Many(3));
            rig.WarmReady = false;
            rig.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.List, 0, ""));
            rig.Tick(QuestTrackerFeed.LogWarmGiveUpMs + 1);

            Assert.AreEqual(1, OfKind(rig, QuestTrackerKind.Log).Count);
        }

        [TestMethod]
        public void OpList_ParsesAsAnOpOnTheRequestWire()
        {
            Assert.AreEqual(QuestTrackerOp.List, (QuestTrackerOp)8);
            var b = new byte[] { 1, 0, 0, 0, 8, 0, 0, 0, 0, 0 };
            Assert.IsTrue(QuestTrackerWire.TryParseRequest(b, out var r));
            Assert.AreEqual(QuestTrackerOp.List, r.Op);
        }

        // ------------------------------------------------------------------ Quest started

        [TestMethod]
        public void QuestStarted_FalseToTrue_SendsExactlyOneUpdate()
        {
            var rig = Rig(2, Tracked(), Other());
            rig.Tick();
            Assert.AreEqual(0, OfKind(rig, QuestTrackerKind.QuestStarted).Count, "nothing at subscribe");

            rig.Facts.Stamp("OtherA");
            rig.Feed.OnQuestChanged("OtherA");
            rig.Tick();

            var sent = OfKind(rig, QuestTrackerKind.QuestStarted);
            Assert.AreEqual(1, sent.Count);
            Assert.AreEqual(2u, VersionOf(sent[0]));
            Assert.AreEqual(0, BinaryPrimitives.ReadUInt16LittleEndian(sent[0].AsSpan(6)), "count 0");

            var bodyLen = BinaryPrimitives.ReadUInt16LittleEndian(sent[0].AsSpan(12));
            Assert.AreEqual(sent[0].Length - 14, bodyLen, "the block length covers the rest of the message");
            var idLen = BinaryPrimitives.ReadUInt16LittleEndian(sent[0].AsSpan(14));
            Assert.AreEqual("Other", System.Text.Encoding.UTF8.GetString(sent[0], 16, idLen));
            var p = 16 + idLen;
            var titleLen = BinaryPrimitives.ReadUInt16LittleEndian(sent[0].AsSpan(p));
            Assert.AreEqual("Other Quest", System.Text.Encoding.UTF8.GetString(sent[0], p + 2, titleLen));
            p += 2 + titleLen;
            Assert.AreEqual(12, BinaryPrimitives.ReadUInt16LittleEndian(sent[0].AsSpan(p)), "levelMin");

            // A further stamp of the same, already started, guide sends nothing.
            rig.Facts.Stamp("OtherB");
            rig.Feed.OnQuestChanged("OtherB");
            rig.Tick(300);
            Assert.AreEqual(1, OfKind(rig, QuestTrackerKind.QuestStarted).Count);
            Assert.AreEqual(1, rig.Feed.StartedSendCount);
        }

        [TestMethod]
        public void QuestStarted_NothingForTheTrackedGuide()
        {
            var rig = Rig(2, Tracked(), Other());
            rig.Tick();

            rig.Facts.Stamp("TA");
            rig.Feed.OnQuestChanged("TA");
            rig.Tick(300);

            Assert.AreEqual(0, OfKind(rig, QuestTrackerKind.QuestStarted).Count, "the tracked guide never sends one");
            Assert.AreEqual(0, rig.Feed.StartedSendCount);
        }

        [TestMethod]
        public void QuestStarted_AGuideAlreadyStartedAtSubscribe_SendsNothing()
        {
            var rig = new FeedRig { Catalog = Catalog(Tracked(), Other()), Primary = "v1|Tracked" };
            rig.Facts.Stamp("OtherA");
            rig.Feed.SetClientVersion(2);
            rig.Tick();

            rig.Feed.OnQuestChanged("OtherB");
            rig.Facts.Stamp("OtherB");
            rig.Tick(300);

            Assert.AreEqual(0, OfKind(rig, QuestTrackerKind.QuestStarted).Count, "it was started before the subscribe: cached, not announced");
        }

        [TestMethod]
        public void QuestStarted_AStampNoGuideReads_RechecksNothing()
        {
            var rig = Rig(2, Tracked(), Other());
            rig.Tick();
            rig.Facts.HasQuestCalls.Clear();

            rig.Feed.OnQuestChanged("Unrelated");
            rig.Tick(300);

            Assert.IsFalse(rig.Facts.HasQuestCalls.Any(), "no guide watches it, so no guide is evaluated");
        }

        [TestMethod]
        public void QuestStarted_OnlyTheGuidesThatReadTheStampAreRechecked()
        {
            var rig = Rig(2, Tracked(), Other("Alpha"), Other("Beta"));
            rig.Tick();
            rig.Facts.HasQuestCalls.Clear();

            rig.Facts.Stamp("AlphaA");
            rig.Feed.OnQuestChanged("AlphaA");
            rig.Tick(300);

            Assert.IsFalse(rig.Facts.HasQuestCalls.Any(n => n.StartsWith("Beta", StringComparison.Ordinal)), "Beta does not read AlphaA");
            Assert.AreEqual(1, OfKind(rig, QuestTrackerKind.QuestStarted).Count);
        }

        // ------------------------------------------------------------------ review fixes

        private static QuestGuide ItemOnly(string id, int wcid) => Guide(id, new[] { Step("a", Item(wcid)) }, complete: Item(wcid + 1), title: id + " Quest", levelMin: 3);

        [TestMethod]
        public void QuestStarted_AnItemOnlyGuide_IsAnnouncedAtPickup_AndNeverTwiceInASession()
        {
            var rig = Rig(2, Tracked(), ItemOnly("Bethel", 777));
            rig.Tick();

            rig.Facts.Items(777, 1);
            rig.Feed.OnItemChanged(777u);
            rig.Tick();
            Assert.AreEqual(1, OfKind(rig, QuestTrackerKind.QuestStarted).Count, "announced at the pickup, a guide with no stamp conditions");

            rig.Feed.OnItemChanged(777u);
            rig.Tick(300);
            Assert.AreEqual(1, OfKind(rig, QuestTrackerKind.QuestStarted).Count, "no second toast");

            rig.Facts.Items(777, 0);
            rig.Feed.OnItemChanged(777u);
            rig.Tick(300);
            rig.Facts.Items(777, 1);
            rig.Feed.OnItemChanged(777u);
            rig.Tick(300);
            Assert.AreEqual(1, OfKind(rig, QuestTrackerKind.QuestStarted).Count, "using the item up and regaining it does not toast again");
            Assert.AreEqual(1, rig.Feed.StartedSendCount);
        }

        [TestMethod]
        public void QuestStarted_AnItemHeldAtTheFirstFlush_SendsNothing()
        {
            var rig = Rig(2, Tracked(), ItemOnly("Bethel", 777));
            rig.Facts.Items(777, 1);
            rig.Tick();
            rig.Feed.OnItemChanged(777u);
            rig.Tick(300);

            Assert.AreEqual(0, OfKind(rig, QuestTrackerKind.QuestStarted).Count, "already started at the baseline: part of it, never a toast");

            rig.Facts.Items(777, 0);
            rig.Feed.OnItemChanged(777u);
            rig.Tick(300);
            rig.Facts.Items(777, 1);
            rig.Feed.OnItemChanged(777u);
            rig.Tick(300);
            Assert.AreEqual(0, OfKind(rig, QuestTrackerKind.QuestStarted).Count, "a baseline guide is announced never");
        }

        [TestMethod]
        public void QuestStarted_TheProductionOverload_ANonContainerQueuesOnlyTheGuidesThatReadItsWcid()
        {
            var rig = Rig(2, Tracked(), ItemOnly("Bethel", 777), ItemOnly("Other", 888));
            rig.Tick();

            rig.Facts.Items(777, 1).Items(888, 1);
            rig.Feed.OnItemChanged((ACE.Server.WorldObjects.WorldObject)ACE.Server.Tests.FakeVaultWorld.MakeStack(777, 1, 100));
            rig.Tick();

            var sent = OfKind(rig, QuestTrackerKind.QuestStarted);
            Assert.AreEqual(1, sent.Count, "only the guide that reads wcid 777 was looked at, though Other also became started");
            Assert.AreEqual("Bethel", System.Text.Encoding.UTF8.GetString(sent[0], 16, BinaryPrimitives.ReadUInt16LittleEndian(sent[0].AsSpan(14))));
        }

        [TestMethod]
        public void QuestStarted_TheProductionOverload_AContainerMoveQueuesEveryItemReadingGuide_AndNothingElse()
        {
            var plain = Guide("Plain", new[] { Step("a", Stamp("PlainA")) }, title: "Plain Quest");
            var rig = Rig(2, Tracked(), ItemOnly("Bethel", 777), ItemOnly("Other", 888), plain);
            rig.Tick();

            rig.Facts.Items(888, 1).Stamp("PlainA");
            rig.Feed.OnItemChanged((ACE.Server.WorldObjects.WorldObject)ACE.Server.Tests.QuestStatus.FakeQuestFacts.MakePack(24, 0));
            rig.Tick();

            var sent = OfKind(rig, QuestTrackerKind.QuestStarted);
            Assert.AreEqual(1, sent.Count, "the pack move re-checks the item guides: Other began, Bethel did not, Plain reads no item");
            Assert.AreEqual("Other", System.Text.Encoding.UTF8.GetString(sent[0], 16, BinaryPrimitives.ReadUInt16LittleEndian(sent[0].AsSpan(14))));

            var v1 = Rig(1, Tracked(), ItemOnly("Bethel", 777));
            v1.Tick();
            v1.Facts.Items(777, 1);
            v1.Feed.OnItemChanged((ACE.Server.WorldObjects.WorldObject)ACE.Server.Tests.QuestStatus.FakeQuestFacts.MakePack(24, 0));
            v1.Tick(300);
            Assert.AreEqual(0, OfKind(v1, QuestTrackerKind.QuestStarted).Count, "a v1 session ignores it");
        }

        [TestMethod]
        public void QuestStarted_AnItemNoGuideReads_RechecksNothing_AndAV1SessionIgnoresItems()
        {
            var rig = Rig(2, Tracked(), ItemOnly("Bethel", 777));
            rig.Tick();
            rig.Facts.Items(999, 1);
            rig.Feed.OnItemChanged(999u);
            rig.Tick(300);
            Assert.AreEqual(0, OfKind(rig, QuestTrackerKind.QuestStarted).Count);

            var v1 = Rig(1, Tracked(), ItemOnly("Bethel", 777));
            v1.Tick();
            v1.Facts.Items(777, 1);
            v1.Feed.OnItemChanged(777u);
            v1.Tick(300);
            Assert.AreEqual(0, OfKind(v1, QuestTrackerKind.QuestStarted).Count);
        }

        [TestMethod]
        public void QuestStarted_WaitsForTheCooldownRow_ThenSendsWithTheKind()
        {
            var rig = Rig(2, Tracked(), Other());
            rig.Tick();
            rig.WarmReady = false;

            rig.Facts.Stamp("OtherA");
            rig.Feed.OnQuestChanged("OtherA");
            rig.Tick();
            Assert.AreEqual(0, OfKind(rig, QuestTrackerKind.QuestStarted).Count, "the row is still loading: nothing yet");
            CollectionAssert.Contains(rig.Warmed, "OtherDone", "the guide's cooldown stamp is warmed");

            rig.Facts.WorldRow("OtherDone", maxSolves: 1, minDelta: 0);
            rig.WarmReady = true;
            rig.Tick(QuestTrackerFeed.WorldQuestWarmRetryMs);

            var sent = OfKind(rig, QuestTrackerKind.QuestStarted);
            Assert.AreEqual(1, sent.Count, "exactly one");
            Assert.AreEqual((byte)QuestKind.Once, sent[0][^1], "with the kind the row gave");
        }

        [TestMethod]
        public void QuestStarted_GivesUpAfterTheWarmDeadline_AndSendsUnknown()
        {
            var rig = Rig(2, Tracked(), Other());
            rig.Tick();
            rig.WarmReady = false;

            rig.Facts.Stamp("OtherA");
            rig.Feed.OnQuestChanged("OtherA");
            rig.Tick();
            rig.Tick(QuestTrackerFeed.LogWarmGiveUpMs + 1);

            var sent = OfKind(rig, QuestTrackerKind.QuestStarted);
            Assert.AreEqual(1, sent.Count);
            Assert.AreEqual((byte)QuestKind.Unknown, sent[0][^1]);

            rig.Tick(QuestTrackerFeed.LogWarmGiveUpMs);
            Assert.AreEqual(1, OfKind(rig, QuestTrackerKind.QuestStarted).Count, "not repeated");
        }

        [TestMethod]
        public void QuestStarted_AVersionChange_RebuildsTheCacheSilently()
        {
            var rig = Rig(2, Tracked(), Other());
            rig.Tick();

            rig.Feed.SetClientVersion(1);
            rig.Facts.Stamp("OtherA");
            rig.Feed.OnQuestChanged("OtherA");
            rig.Tick(300);

            rig.Feed.SetClientVersion(2);
            rig.Tick(300);
            rig.Facts.Stamp("OtherB");
            rig.Feed.OnQuestChanged("OtherB");
            rig.Tick(300);

            Assert.AreEqual(0, OfKind(rig, QuestTrackerKind.QuestStarted).Count, "begun while the session was v1: part of the new baseline, not a toast");
        }

        [TestMethod]
        public void OpList_HasItsOwnPendingSlot_AnOp4PageRequestDoesNotCancelIt()
        {
            var rig = Rig(2, Many(25));
            rig.WarmReady = false;
            rig.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.List, 0, ""));
            rig.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.Log, 0, ""));

            rig.WarmReady = true;
            rig.Tick(QuestTrackerFeed.WorldQuestWarmRetryMs);

            var counts = OfKind(rig, QuestTrackerKind.Log).Select(b => (int)BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(6))).OrderBy(x => x).ToList();
            CollectionAssert.AreEqual(new[] { QuestTrackerLog.PageSize, 25 }, counts, "both the page and the whole catalog are answered");
        }

        [TestMethod]
        public void QuestStarted_BlockLengthCoversAnAppendedTail()
        {
            var b = QuestTrackerWire.EncodeQuestStarted(QuestTrackerWireTests.Now, new QuestStartedView("A", "B", 3, QuestKind.Daily));
            var len = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(QuestTrackerWire.HeaderLength));
            Assert.AreEqual(b.Length - QuestTrackerWire.HeaderLength - 2, len);
            Assert.AreEqual(2 + 1 + 2 + 1 + 2 + 1, len);
        }
    }
}
