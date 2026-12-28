using System;
using System.Buffers.Binary;
using System.Linq;

using ACE.Server.Managers;
using ACE.Server.Network.Handlers;
using ACE.Server.QuestTracker;
using ACE.Server.Tests.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestTracker
{
    [TestClass]
    public class QuestTrackerHandlerTests
    {
        private static readonly long T0 = new DateTime(2026, 12, 5, 0, 0, 0, DateTimeKind.Utc).Ticks;

        [ClassInitialize]
        public static void TestSetup(TestContext context)
        {
            DefaultPropertyManager.LoadDefaultProperties();
        }

        private static byte[] Subscribe(uint version)
        {
            var b = new byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(b, version);
            return b;
        }

        private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

        [TestMethod]
        public void Subscribe_ShortOrVersion0_IsIgnored_AndDoesNotSpendTheRateGate()
        {
            var gate = new WebSummaryRateGate();

            Assert.IsFalse(DreamWeaveQuestTrackerHandler.TryAcceptSubscribe(new byte[] { 1, 0, 0, 0 }, gate, T0));
            Assert.IsFalse(DreamWeaveQuestTrackerHandler.TryAcceptSubscribe(Subscribe(0), gate, T0));
            Assert.IsTrue(DreamWeaveQuestTrackerHandler.TryAcceptSubscribe(Subscribe(1), gate, T0));
        }

        [TestMethod]
        public void Subscribe_IsLimitedToOnePerTwoSeconds()
        {
            var gate = new WebSummaryRateGate();

            Assert.IsTrue(DreamWeaveQuestTrackerHandler.TryAcceptSubscribe(Subscribe(1), gate, T0));
            Assert.IsFalse(DreamWeaveQuestTrackerHandler.TryAcceptSubscribe(Subscribe(1), gate, T0 + TimeSpan.FromMilliseconds(1999).Ticks));
            Assert.IsTrue(DreamWeaveQuestTrackerHandler.TryAcceptSubscribe(Subscribe(1), gate, T0 + TimeSpan.FromSeconds(2).Ticks));
        }

        [TestMethod]
        public void SettingOff_SubscribeAndEveryRequestOp_AnswerDisabled_AndChangeNothing()
        {
            var rig = new FeedRig { Enabled = false, Catalog = Gd.Catalog(Gd.Academy()) };

            rig.Tick();
            Assert.AreEqual(1, rig.Sent.Count);
            Assert.AreEqual(QuestTrackerWireTests.GoldenDisabledHex, rig.LastHex, "Subscribe while the kill switch is off");

            foreach (QuestTrackerOp op in Enum.GetValues(typeof(QuestTrackerOp)))
            {
                var before = rig.Sent.Count;
                rig.Feed.HandleRequest(new QuestTrackerRequest(op, 0, "TrainingAcademy"));
                rig.Tick(1000);

                // Ops 9 and 10 do not exist below v3: this v1 session drops them without a reply, kill switch or not.
                if (op >= QuestTrackerOp.CatalogRequest)
                {
                    Assert.AreEqual(before, rig.Sent.Count, op + " is out of range for a v1 session");
                    continue;
                }

                Assert.AreEqual(before + 1, rig.Sent.Count, op.ToString());
                Assert.AreEqual(QuestTrackerWireTests.GoldenDisabledHex, rig.LastHex, "op " + op + ", op 4 included");
            }

            Assert.IsNull(rig.Primary, "a Track while disabled changes nothing");
        }

        [TestMethod]
        public void SettingOn_SubscribeAnswersAnEmptyTracker_RandomAnswersTheTracker_AndLogAnswersAnEmptyLog()
        {
            var rig = new FeedRig();

            rig.Tick();
            Assert.AreEqual(QuestTrackerWireTests.GoldenTrackerEmptyHex, rig.LastHex);

            rig.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.Random, 0, ""));
            rig.Tick(1000);
            Assert.AreEqual(2, rig.Sent.Count);
            Assert.AreEqual(QuestTrackerWireTests.GoldenTrackerEmptyHex, rig.LastHex);

            rig.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.Log, 0, ""));
            Assert.AreEqual(3, rig.Sent.Count, "the Log reply is sent at once");
            CollectionAssert.AreEqual(QuestTrackerWire.EncodeLog(QuestTrackerWireTests.Now, QuestLogPageView.Empty), rig.Last);
        }

        [TestMethod]
        public void Request_FromASessionThatNeverSubscribed_IsIgnored_ForEveryOp()
        {
            var player = ACE.Server.Tests.QuestStatus.QuestStatusPlayerKit.BarePlayer();

            Assert.IsNull(player.QuestTracker);
            Assert.IsFalse(player.QuestTrackerSubscribed);

            foreach (QuestTrackerOp op in Enum.GetValues(typeof(QuestTrackerOp)))
                player.OnQuestTrackerRequest(new QuestTrackerRequest(op, 0, "TrainingAcademy"));

            Assert.IsNull(player.QuestTracker, "a request never creates the tracker; only Subscribe does");
        }

        [TestMethod]
        public void OnABarePlayer_TheProductionWiring_ReadsAndWritesPropertyString9044()
        {
            var probe = Gd.Guide("Probe", new[] { Gd.Step("a", Gd.Stamp("ProbeA")) }, complete: Gd.Manual(), title: "Probe Quest");
            var prior = QuestGuideCatalog.Current;
            QuestGuideCatalog.SetCurrent(Gd.Catalog(probe));

            try
            {
                var player = ACE.Server.Tests.QuestStatus.QuestStatusPlayerKit.BarePlayer();

                player.OnQuestTrackerSubscribe();
                Assert.IsNotNull(player.QuestTracker, "Subscribe creates the feed");
                Assert.IsNull(player.GetProperty(ACE.Entity.Enum.Properties.PropertyString.QuestTrackerPrimary));

                player.OnQuestTrackerRequest(new QuestTrackerRequest(QuestTrackerOp.Track, 0, "probe"));
                Assert.AreEqual("v1|Probe", player.GetProperty(ACE.Entity.Enum.Properties.PropertyString.QuestTrackerPrimary),
                    "Track writes v1|<id> to PropertyString 9044 through the production writer");
                Assert.AreEqual(9044, (int)ACE.Entity.Enum.Properties.PropertyString.QuestTrackerPrimary);

                player.OnQuestTrackerRequest(new QuestTrackerRequest(QuestTrackerOp.Untrack, 0, ""));
                Assert.IsNull(player.GetProperty(ACE.Entity.Enum.Properties.PropertyString.QuestTrackerPrimary), "Untrack removes the property");

                // The reader: a value set on the player is the primary quest the feed evaluates and watches.
                player.SetProperty(ACE.Entity.Enum.Properties.PropertyString.QuestTrackerPrimary, "v1|Probe");
                // An uninitialized Player has no position caches (field initializers did not run): give it the two, then a location.
                var worldObject = typeof(ACE.Server.WorldObjects.WorldObject);
                var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
                worldObject.GetField("ephemeralPositions", flags).SetValue(player, new System.Collections.Generic.Dictionary<ACE.Entity.Enum.Properties.PositionType, ACE.Entity.Position>());
                worldObject.GetField("positionCache", flags).SetValue(player, new System.Collections.Generic.Dictionary<ACE.Entity.Enum.Properties.PositionType, ACE.Entity.Position>());
                player.Location = ACE.Server.Tests.QuestTracker.Portals.Fx.Pos(ACE.Server.Tests.QuestTracker.Portals.Fx.OutCell(ACE.Server.Tests.QuestTracker.Portals.Fx.Holtburg));

                using var capture = new MarketLogCapture();
                player.QuestTracker.Flush();
                Assert.AreEqual("Probe", player.QuestTracker.HookGuide?.Id, "the production reader reads 9044: " + string.Join(" | ", capture.Events.Select(e => e.RenderedMessage + " " + e.GetExceptionString())));
            }
            finally
            {
                QuestGuideCatalog.SetCurrent(prior);
            }
        }

        [TestMethod]
        public void SettingDefaults_AreOn()
        {
            Assert.IsTrue(DefaultPropertyManager.DefaultBooleanProperties["quest_tracker_enabled"].Item);
            Assert.IsTrue(DefaultPropertyManager.DefaultBooleanProperties["quest_tracker_academy_autoassign"].Item);
        }

        [TestMethod]
        public void LiveHandlers_AreWorldConnected_GateBeforeHandingOff_AndThePlayerReadsTheKillSwitch()
        {
            var raw = PooledLootSourceText.ReadRaw("Source/ACE.Server/Network/Handlers/DreamWeaveQuestTrackerHandler.cs");
            StringAssert.Contains(raw, "[GameMessage(GameMessageOpcode.QuestTrackerSubscribe, SessionState.WorldConnected)]");
            StringAssert.Contains(raw, "[GameMessage(GameMessageOpcode.QuestTrackerRequest, SessionState.WorldConnected)]");

            var sub = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/Network/Handlers/DreamWeaveQuestTrackerHandler.cs"), "public static void QuestTrackerSubscribe(");
            StringAssert.Contains(sub, "player.EnqueueAction(");
            StringAssert.Contains(sub, "player.OnQuestTrackerSubscribe(clientVersion)");
            Assert.IsFalse(sub.Contains("GetBuffer"), "GetBuffer throws on new ClientMessage(byte[])");

            var req = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/Network/Handlers/DreamWeaveQuestTrackerHandler.cs"), "public static void QuestTrackerRequest(");
            StringAssert.Contains(req, "TryParseRequest");
            StringAssert.Contains(req, "player.OnQuestTrackerRequest(req)");

            var player = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_QuestTracker.cs");
            var onSub = PooledLootSourceText.MethodBody(player, "public void OnQuestTrackerSubscribe(");
            StringAssert.Contains(onSub, "new QuestTrackerFeed(");
            StringAssert.Contains(onSub, "Interlocked.CompareExchange(ref questTracker, created, null)");
            StringAssert.Contains(onSub, "existing.SetClientVersion(clientVersion)");
            StringAssert.Contains(PooledLootSourceText.ExpressionBody(player, "public void OnQuestTrackerRequest("), "QuestTracker?.HandleRequest(req)");

            var feed = PooledLootSourceText.Read("Source/ACE.Server/QuestTracker/QuestTrackerFeed.cs");
            StringAssert.Contains(feed, "public Func<bool> Enabled { get; init; } = QuestTrackerReplies.IsEnabled;", "the feed reads the live kill switch by default");
        }
    }
}
