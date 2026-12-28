using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;

using ACE.Server.Managers;
using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>
    /// The seasonal gate on the feed, driven the way the runtime drives it (Docs/WebClient/quest-tracker-v5.md): a Subscribe, a catalog fetch, a status fetch, a
    /// Track op, an event flipping and the epoch moving. The pure rules are in QuestSeasonTests.
    /// </summary>
    [TestClass]
    public class QuestTrackerFeedV5Tests
    {
        private const string Holly = "HollyJollyHelperEvent";

        [ClassInitialize]
        public static void ClassInit(TestContext _) => DefaultPropertyManager.LoadDefaultProperties();

        private sealed class Rewards : IQuestRewardSource
        {
            public int Epoch => 0;

            public QuestRewardBlock Get(QuestGuide guide)
                => new(QuestRewardStatus.Derived, 0, new[] { "A reward for " + guide.Id }, 0x8000);
        }

        private static QuestGuide Seasonal(string id = "HollyQuest", int? generator = null)
            => Guide(id, new[] { Step("a", Stamp(id + "A")) }, complete: Stamp(id + "Done"), title: "Holly Jolly Helper", levelMin: 1,
                giver: new QuestGuideGiver(1000, "Santa"), season: new QuestGuideSeason(Holly, generator));

        private static QuestGuide Plain(string id = "Plain")
            => Guide(id, new[] { Step("a", Stamp(id + "A")) }, complete: Stamp(id + "Done"), title: "Plain Quest", levelMin: 1, giver: new QuestGuideGiver(1001, "Giver"));

        private static FeedRig Rig(uint version, params QuestGuide[] guides)
        {
            var rig = new FeedRig(rewards: new Rewards()) { Catalog = QuestGuideCatalog.FromGuides(guides) };
            rig.Feed.SetClientVersion(version);
            rig.Tick();
            return rig;
        }

        private static int TrackerCount(FeedRig rig) => rig.Sent.Count(b => b[4] == (byte)QuestTrackerKind.Tracker);

        // ------------------------------------------------------------------ the event epoch (step 4)

        [TestMethod]
        public void AnEventEpochBump_ResendsTheTracker_EvenWhenItsBytesAreUnchanged_AndNoBumpSendsNothing()
        {
            var rig = Rig(4, Seasonal(), Plain());
            Assert.AreEqual(1, TrackerCount(rig), "the subscribe's tracker (no primary quest)");

            rig.Tick(1000);
            Assert.AreEqual(1, TrackerCount(rig), "the control: with no bump a tick sends nothing");

            rig.Facts.EventOn(Holly);
            rig.SeasonEpoch++;
            rig.Tick(1000);

            Assert.AreEqual(2, TrackerCount(rig), "the epoch moved: a tracker goes out although the player tracks nothing and its bytes are the same");

            rig.Tick(1000);
            Assert.AreEqual(2, TrackerCount(rig), "and only once");
        }

        [TestMethod]
        public void AnEventEpochBump_IsIgnoredBelowV3_WhichHasNoStatusAndNoSeasonBit()
        {
            foreach (var version in new uint[] { 1, 2 })
            {
                var rig = Rig(version, Seasonal(), Plain());
                var before = rig.Sent.Count;

                rig.SeasonEpoch++;
                rig.Tick(1000);

                Assert.AreEqual(before, rig.Sent.Count, $"v{version}: byte-identical to a server with no season");
            }
        }

        [TestMethod]
        public void TheEpochTheFeedWatchesByDefault_IsEventManagersStateEpoch()
        {
            var env = new QuestTrackerFeedEnvironment();
            var before = env.SeasonEpoch();

            var row = new ACE.Database.Models.World.Event { Name = "FeedEpochTest_Event", State = (int)ACE.Entity.Enum.GameEventState.Off, StartTime = -1, EndTime = -1 };
            EventManager.Events[row.Name] = row;

            try
            {
                Assert.IsTrue(EventManager.StartEvent(row.Name, null, null));
                Assert.AreEqual(before + 1, env.SeasonEpoch(), "the production default reads the real counter, so a real StartEvent reaches every feed");
            }
            finally
            {
                EventManager.Events.Remove(row.Name);
            }
        }

        // ------------------------------------------------------------------ the wire through the feed

        private const byte OutOfSeasonBit = 0x80;
        private const byte EligibleBit = 0x10;

        private static Rewards NewRewards() => new Rewards();

        /// <summary>The same guide with its season removed: what the catalog looked like before v5 existed.</summary>
        private static QuestGuide Without(QuestGuide g)
            => Guide(g.Id, g.Steps, complete: g.Complete, title: g.Title, levelMin: g.Level?.Min, giver: g.Giver);

        private static FeedRig RigOf(uint version, QuestGuideCatalog catalog, Action<string> say = null, bool live = false, FakeTrackerFacts facts = null)
        {
            var rig = new FeedRig(facts: facts, say: say, rewards: NewRewards(), liveSeasonEpoch: live) { Catalog = catalog };
            rig.Feed.SetClientVersion(version);
            rig.Tick();
            return rig;
        }

        /// <summary>The catalog request, then a status request over the hash the server announced: what the web client does. Returns the last Status message's records.</summary>
        private static List<(byte Flags, byte KindGroup, uint AvailableAt)> FetchStatus(FeedRig rig)
        {
            rig.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.CatalogRequest, 0, "", 0));
            var hash = BinaryPrimitives.ReadUInt64LittleEndian(rig.Sent.Last(b => b[4] == (byte)QuestTrackerKind.CatalogState).AsSpan(12));
            rig.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.StatusRequest, 0, "", hash));
            rig.Tick(600);
            return QuestTrackerWireV3Tests.ReadStatus(rig.Sent.Last(b => b[4] == (byte)QuestTrackerKind.Status)).Records;
        }

        private static QuestTrackerWireV5Tests.ReadChunkV5Result FetchChunk(FeedRig rig)
        {
            rig.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.CatalogRequest, 0, "", 0));
            return QuestTrackerWireV5Tests.ReadChunk(rig.Sent.Last(b => b[4] == (byte)QuestTrackerKind.CatalogChunk));
        }

        // Catalog order is the ordinal id order: HollyQuest (seasonal), NoDates (seasonal, no generator), Plain.
        private static QuestGuideCatalog Seeded(out QuestGuide[] guides)
        {
            guides = new[] { Seasonal("HollyQuest", generator: 80018), Seasonal("NoDates"), Plain() };
            var catalog = QuestGuideCatalog.FromGuides(guides);
            QuestSeasonWindows.For(catalog, wcid => QuestSeasonWindowsTests_Generator(wcid));
            return catalog;
        }

        private static ACE.Entity.Models.Weenie QuestSeasonWindowsTests_Generator(uint wcid)
            => new ACE.Entity.Models.Weenie
            {
                PropertiesInt = new Dictionary<ACE.Entity.Enum.Properties.PropertyInt, int>
                {
                    [ACE.Entity.Enum.Properties.PropertyInt.GeneratorTimeType] = 1,
                    [ACE.Entity.Enum.Properties.PropertyInt.GeneratorStartTime] = QuestSeasonWindowsTests.HolidayStart,
                    [ACE.Entity.Enum.Properties.PropertyInt.GeneratorEndTime] = QuestSeasonWindowsTests.HolidayEnd,
                },
            };

        [TestMethod]
        public void TheV5CatalogChunk_CarriesTheSeasonKindAndExactlyTheGeneratorsUnixWindow()
        {
            var rig = RigOf(5, Seeded(out _));
            var chunk = FetchChunk(rig);

            Assert.AreEqual(5u, chunk.Version);
            Assert.AreEqual(3, chunk.Entries.Count);

            Assert.AreEqual("HollyQuest", chunk.Entries[0].Id);
            Assert.AreEqual((byte)2, chunk.Entries[0].SeasonKind);
            Assert.AreEqual((uint)QuestSeasonWindowsTests.HolidayStart, chunk.Entries[0].WindowStart, "what the encoder was handed is the weenie's PropertyInt 143");
            Assert.AreEqual((uint)QuestSeasonWindowsTests.HolidayEnd, chunk.Entries[0].WindowEnd, "and 144");

            Assert.AreEqual("NoDates", chunk.Entries[1].Id);
            Assert.AreEqual((byte)1, chunk.Entries[1].SeasonKind, "seasonal, no windowGenerator");

            Assert.AreEqual("Plain", chunk.Entries[2].Id);
            Assert.AreEqual((byte)0, chunk.Entries[2].SeasonKind);
            Assert.IsFalse(Encoding.ASCII.GetString(chunk.Raw[0]).Contains(Holly), "the event name is never sent");
        }

        [TestMethod]
        public void AWindowThatEndsWhileTheServerStaysUp_IsAnsweredWithANewHash_AndNextYearsWindow()
        {
            var rig = RigOf(5, Seeded(out _));
            rig.ServerNow = (uint)QuestSeasonWindowsTests.HolidayEnd;
            var first = FetchChunk(rig);
            Assert.AreEqual((uint)QuestSeasonWindowsTests.HolidayStart, first.Entries[0].WindowStart, "not over yet: as stored");

            rig.ServerNow = (uint)QuestSeasonWindowsTests.HolidayEnd + 1;
            var statuses = rig.Sent.Count(b => b[4] == (byte)QuestTrackerKind.Status);
            rig.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.StatusRequest, 0, "", first.Hash));
            rig.Tick(600);

            var state = rig.Sent.Last(b => b[4] == (byte)QuestTrackerKind.CatalogState);
            Assert.AreNotEqual(first.Hash, BinaryPrimitives.ReadUInt64LittleEndian(state.AsSpan(12)), "the old hash is stale once the window it carries has ended");
            Assert.AreEqual(statuses, rig.Sent.Count(b => b[4] == (byte)QuestTrackerKind.Status), "no status over a stale hash");

            var second = FetchChunk(rig);
            Assert.AreEqual((uint)new DateTimeOffset(2027, 12, 4, 5, 1, 0, TimeSpan.Zero).ToUnixTimeSeconds(), second.Entries[0].WindowStart);
            Assert.AreEqual((uint)new DateTimeOffset(2028, 1, 2, 4, 59, 0, TimeSpan.Zero).ToUnixTimeSeconds(), second.Entries[0].WindowEnd);
        }

        [TestMethod]
        public void TheV5Hash_IsPerVersion_AndASeasonRestampChangesOnlyIt()
        {
            var catalog = Seeded(out var guides);
            var snap = QuestTrackerCatalog.Build(catalog, NewRewards(), _ => throw new InvalidOperationException("windows are already resolved for this catalog"));
            var plain = QuestTrackerCatalog.Build(QuestGuideCatalog.FromGuides(guides.Select(Without).ToArray()), NewRewards());

            Assert.AreNotEqual(snap.HashV5, snap.HashV4);
            Assert.AreNotEqual(snap.HashV4, snap.Hash);
            Assert.AreEqual(plain.Hash, snap.Hash, "the v3 hash cannot see the season");
            Assert.AreEqual(snap.HashV5, snap.HashFor(5));
            Assert.AreEqual(snap.HashV4, snap.HashFor(4));
            Assert.AreEqual(snap.Hash, snap.HashFor(3));
            Assert.AreSame(snap.EntriesV5, snap.EntriesFor(5));
        }

        [TestMethod]
        public void TheStatus_OutOfSeasonBitFollowsTheEvent_EligibleAndTheBitAreOpposites_APlainGuideNeverCarriesIt()
        {
            var rig = RigOf(5, Seeded(out _));
            rig.Facts.WorldQuest("HollyQuestDone").WorldQuest("NoDatesDone").WorldQuest("PlainDone");
            rig.Facts.Level = 10;

            var closed = FetchStatus(rig);
            Assert.AreEqual(OutOfSeasonBit, closed[0].Flags & OutOfSeasonBit, "HollyQuest, event Off");
            Assert.AreEqual(OutOfSeasonBit, closed[1].Flags & OutOfSeasonBit, "NoDates, event Off");
            Assert.AreEqual(0, closed[0].Flags & EligibleBit, "the Eligible bit clears with it");
            Assert.AreEqual(0, closed[2].Flags & OutOfSeasonBit, "Plain");
            Assert.AreEqual(EligibleBit, closed[2].Flags & EligibleBit, "the control: Plain is eligible for this same character");

            rig.Facts.EventOn(Holly);
            var open = FetchStatus(rig);
            Assert.AreEqual(0, open[0].Flags & OutOfSeasonBit);
            Assert.AreEqual(EligibleBit, open[0].Flags & EligibleBit);
        }

        [TestMethod]
        public void TheStatus_AnInProgressRun_AndACompleteRecord_NeverCarryTheBit_WhateverTheEventDoes()
        {
            var rig = RigOf(5, Seeded(out _));
            rig.Facts.WorldQuest("HollyQuestDone").WorldQuest("NoDatesDone").Stamp("HollyQuestA");
            rig.Facts.Stamp("NoDatesDone").Stamp("NoDatesA");

            var status = FetchStatus(rig);

            Assert.AreEqual(0, status[0].Flags & OutOfSeasonBit, "started: never gated");
            Assert.AreEqual((byte)0x02, (byte)(status[0].Flags & 0x02), "the control: it reads Started");
            Assert.AreEqual(0, status[1].Flags & OutOfSeasonBit, "a Complete record is never flagged (the Locked rule's shape)");
            Assert.AreEqual((byte)0x04, (byte)(status[1].Flags & 0x04), "the control: it reads Complete");
        }

        [TestMethod]
        public void AV4Session_OverASeasonalCatalog_IsSentExactlyTheBytesOfTheSameCatalogWithoutSeason_WhileTheEventIsOn()
        {
            foreach (var version in new uint[] { 1, 2, 3, 4 })
            {
                var guides = new[] { Seasonal("HollyQuest", 80018), Seasonal("NoDates"), Plain() };
                var with = SessionOf(version, guides);
                var without = SessionOf(version, guides.Select(Without).ToArray());

                Assert.AreEqual(without.Count, with.Count, $"v{version}");

                for (var i = 0; i < with.Count; i++)
                    CollectionAssert.AreEqual(without[i], with[i], $"v{version} message {i} (kind {with[i][4]})");

                Assert.IsTrue(with.All(b => BinaryPrimitives.ReadUInt32LittleEndian(b) == version), $"every header says {version}");
            }
        }

        private static List<byte[]> SessionOf(uint version, QuestGuide[] guides)
        {
            var catalog = QuestGuideCatalog.FromGuides(guides);
            QuestSeasonWindows.For(catalog, QuestSeasonWindowsTests_Generator);
            var rig = RigOf(version, catalog);
            rig.Facts.EventOn(Holly);

            if (version >= 3)
                FetchStatus(rig);

            return rig.Sent;
        }

        [TestMethod]
        public void AV4Session_WhileTheEventIsOff_DiffersFromTheSeasonlessCatalogInTheEligibleBitOnly()
        {
            var seasonal = RigOf(4, Seeded(out _));
            seasonal.Facts.WorldQuest("HollyQuestDone").WorldQuest("NoDatesDone").WorldQuest("PlainDone");
            Seeded(out var guides);
            var plain = RigOf(4, QuestGuideCatalog.FromGuides(guides.Select(Without).ToArray()));
            plain.Facts.WorldQuest("HollyQuestDone").WorldQuest("NoDatesDone").WorldQuest("PlainDone");

            var a = FetchStatus(seasonal);
            var b = FetchStatus(plain);

            for (var i = 0; i < a.Count; i++)
                Assert.AreEqual(b[i].Flags & ~EligibleBit, a[i].Flags & ~EligibleBit, $"record {i}: bit 7 never appears on a v4 record");

            Assert.AreEqual(0, a[0].Flags & EligibleBit, "the closed seasonal guide is not offered");
            Assert.AreEqual(EligibleBit, b[0].Flags & EligibleBit);
        }

        [TestMethod]
        public void TheQuestBlock_CarriesSeasonClosed_ForAnInProgressRunWhoseEventStopped_V5Only()
        {
            var catalog = Seeded(out _);

            foreach (var (version, expected) in new[] { (5u, true), (4u, false), (3u, false), (2u, false), (1u, false) })
            {
                var rig = RigOf(version, catalog);
                rig.Facts.Stamp("HollyQuestA");
                rig.Primary = "v1|HollyQuest";
                rig.Feed.Resync();
                rig.Tick(300);

                var flags = rig.Decode(rig.Sent.FindLastIndex(b => b[4] == (byte)QuestTrackerKind.Tracker)).Flags;
                Assert.AreEqual(expected, (flags & QuestBlockFlags.SeasonClosed) != 0, $"v{version}");
                Assert.AreEqual(QuestBlockFlags.HasQuest, flags & QuestBlockFlags.HasQuest);
            }

            var open = RigOf(5, catalog);
            open.Facts.Stamp("HollyQuestA").EventOn(Holly);
            open.Primary = "v1|HollyQuest";
            open.Feed.Resync();
            open.Tick(300);
            Assert.AreEqual(0, (int)(open.Decode().Flags & QuestBlockFlags.SeasonClosed), "event On");
        }

        // ------------------------------------------------------------------ the web Track op

        private const string TrackLine = "Holly Jolly Helper is a seasonal quest and is out of season (Dec 4 - Jan 1).";

        private static void ChatTrack(FakeTrackerFacts facts, QuestGuideCatalog catalog, List<string> said, string primary = null, ushort? landblock = null)
        {
            var p = primary;
            QuestTrackerCommandService.Run(new QuestTrackerCommandEnvironment
            {
                Facts = facts,
                ReadPrimary = () => p,
                WritePrimary = v => p = v,
                Say = said.Add,
                Enabled = () => true,
                Catalog = () => catalog,
                NowUnix = () => (uint)facts.NowUnix,
                Landblock = () => landblock,
            }, "track", "HollyQuest");
        }

        [TestMethod]
        public void TheWebTrackOp_RefusesAClosedSeasonalGuide_WithTheExactLineTheChatSays_AndWritesNoPrimary()
        {
            var said = new List<string>();
            var rig = RigOf(5, Seeded(out _), said.Add);
            rig.Facts.NowUnix = QuestSeasonWindowsTests.HolidayStart - 86400;
            rig.Primary = "v1|Keep";

            rig.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.Track, 0, "HollyQuest"));

            Assert.AreEqual("v1|Keep", rig.Primary, "no primary written");
            Assert.AreEqual(TrackLine, said.Single());

            var chat = new List<string>();
            ChatTrack(rig.Facts, rig.Catalog, chat, "v1|Keep");
            Assert.AreEqual(said.Single(), chat.Single(), "the web op and the chat command say the same string");
        }

        [TestMethod]
        public void TheWebTrackOp_TracksOnceTheEventIsOn_AndForAnInProgressRun()
        {
            var open = RigOf(5, Seeded(out _), _ => { });
            open.Facts.EventOn(Holly);
            open.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.Track, 0, "HollyQuest"));
            Assert.AreEqual("v1|HollyQuest", open.Primary);

            var running = RigOf(5, Seeded(out _), _ => { });
            running.Facts.Stamp("HollyQuestA");
            running.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.Track, 0, "HollyQuest"));
            Assert.AreEqual("v1|HollyQuest", running.Primary, "in progress with the event Off");
        }

        [TestMethod]
        public void TheWebTrackOp_AndTheChat_CheckInTheSameOrder_AreaThenLockedThenSeason()
        {
            var sets = new Dictionary<string, IReadOnlyList<ushort>> { ["here"] = new ushort[] { 0x7202 } };
            QuestGuide Make(bool locked, bool area) => Guide("HollyQuest", new[] { Step("a", Stamp("HollyQuestA")) }, title: "Holly Jolly Helper", levelMin: 1,
                requires: locked ? new QuestCondition[] { Stamp("Flag") } : null, untrackOnLeave: area ? "here" : null, sets: sets,
                season: new QuestGuideSeason(Holly, null));

            foreach (var (locked, area, expected) in new[]
            {
                (true, false, "Holly Jolly Helper needs an earlier quest first."),
                (false, true, "Holly Jolly Helper can only be tracked inside its area."),
                (true, true, "Holly Jolly Helper can only be tracked inside its area."),
                (false, false, "Holly Jolly Helper is a seasonal quest and is out of season (not scheduled this year)."),
            })
            {
                var catalog = QuestGuideCatalog.FromGuides(new[] { Make(locked, area) });
                var web = new List<string>();
                var rig = RigOf(5, catalog, web.Add);
                rig.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.Track, 0, "HollyQuest"));
                Assert.AreEqual(expected, web.Single(), $"web, locked={locked} area={area}");

                var chat = new List<string>();
                ChatTrack(rig.Facts, catalog, chat, landblock: area ? (ushort)0x1234 : null);
                Assert.AreEqual(expected, chat.Single(), $"chat, locked={locked} area={area}");
            }
        }

        // ------------------------------------------------------------------ driven as at runtime: a real EventManager row, the production fact, the real epoch

        private sealed class LiveEventFacts : FakeTrackerFacts
        {
            private readonly ACE.Server.QuestStatus.PlayerQuestStatusFacts real = new(ACE.Server.Tests.QuestStatus.QuestStatusPlayerKit.BarePlayer());

            public override bool IsEventActive(string eventName) => real.IsEventActive(eventName);
        }

        [TestMethod]
        public void ARealEventStartAndStop_ReachTheFeed_ThroughTheRealEpoch_AndFlipTheStatusBit()
        {
            var row = new ACE.Database.Models.World.Event { Name = Holly, State = (int)ACE.Entity.Enum.GameEventState.Off, StartTime = -1, EndTime = -1 };
            var hadRow = EventManager.Events.TryGetValue(Holly, out var previous);
            EventManager.Events[Holly] = row;

            try
            {
                var rig = RigOf(5, Seeded(out _), live: true, facts: new LiveEventFacts());
                rig.Facts.WorldQuest("HollyQuestDone").WorldQuest("NoDatesDone").WorldQuest("PlainDone");

                Assert.AreEqual(OutOfSeasonBit, FetchStatus(rig)[0].Flags & OutOfSeasonBit, "the row is Off");

                var trackers = TrackerCount(rig);
                rig.Tick(1000);
                Assert.AreEqual(trackers, TrackerCount(rig), "the control: nothing moved, nothing is sent");

                Assert.IsTrue(EventManager.StartEvent(Holly, null, null));
                rig.Tick(1000);
                Assert.AreEqual(trackers + 1, TrackerCount(rig), "a real StartEvent produced a new tracker message");
                Assert.AreEqual(0, FetchStatus(rig)[0].Flags & OutOfSeasonBit, "and the next status has the bit clear");

                trackers = TrackerCount(rig);
                Assert.IsTrue(EventManager.StopEvent(Holly, null, null));
                rig.Tick(1000);
                Assert.AreEqual(trackers + 1, TrackerCount(rig));
                Assert.AreEqual(OutOfSeasonBit, FetchStatus(rig)[0].Flags & OutOfSeasonBit, "stopped again: closed");
            }
            finally
            {
                if (hadRow)
                    EventManager.Events[Holly] = previous;
                else
                    EventManager.Events.Remove(Holly);
            }
        }
    }
}
