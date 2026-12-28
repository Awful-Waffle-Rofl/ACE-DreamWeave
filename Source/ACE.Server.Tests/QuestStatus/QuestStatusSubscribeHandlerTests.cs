using System;

using ACE.Server.Network.Handlers;
using ACE.Server.QuestStatus;
using ACE.Server.Tests.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestStatus
{
    /// <summary>QuestStatusSubscribe (0x44570003): acceptance rules, the live handler's wiring, and the kill switch.</summary>
    [TestClass]
    public class QuestStatusSubscribeHandlerTests
    {
        private static readonly long T0 = new DateTime(2026, 11, 30, 0, 0, 0, DateTimeKind.Utc).Ticks;

        private static byte[] Body(uint version, uint flags = 0)
        {
            var b = new byte[8];
            BitConverter.GetBytes(version).CopyTo(b, 0);
            BitConverter.GetBytes(flags).CopyTo(b, 4);
            return b;
        }

        [TestMethod]
        public void Version0_IsIgnored_AndDoesNotSpendTheRateGate()
        {
            var gate = new WebSummaryRateGate();

            Assert.IsFalse(DreamWeaveQuestStatusHandler.TryAccept(Body(0), gate, T0, out _));
            Assert.IsTrue(DreamWeaveQuestStatusHandler.TryAccept(Body(1), gate, T0, out var v));
            Assert.AreEqual(1u, v);
        }

        [TestMethod]
        public void ShortPayload_IsIgnored()
        {
            var gate = new WebSummaryRateGate();

            Assert.IsFalse(DreamWeaveQuestStatusHandler.TryAccept(new byte[] { 1, 0, 0, 0, 0, 0, 0 }, gate, T0, out _));
            Assert.IsTrue(DreamWeaveQuestStatusHandler.TryAccept(Body(1), gate, T0, out _), "the short one did not spend the gate");
        }

        [TestMethod]
        public void RateGate_OnePerTwoSecondsPerSession()
        {
            var gate = new WebSummaryRateGate();

            Assert.IsTrue(DreamWeaveQuestStatusHandler.TryAccept(Body(1), gate, T0, out _));
            Assert.IsFalse(DreamWeaveQuestStatusHandler.TryAccept(Body(1), gate, T0 + TimeSpan.FromMilliseconds(1999).Ticks, out _));
            Assert.IsTrue(DreamWeaveQuestStatusHandler.TryAccept(Body(1), gate, T0 + TimeSpan.FromSeconds(2).Ticks, out _));

            Assert.IsTrue(DreamWeaveQuestStatusHandler.TryAccept(Body(1), new WebSummaryRateGate(), T0, out _), "another session has its own gate");
        }

        [TestMethod]
        public void StoredVersion_IsMinOfRequestedAndOne_TrailingBytesIgnored()
        {
            var body = new byte[12];
            Body(7, 0).CopyTo(body, 0);

            Assert.IsTrue(DreamWeaveQuestStatusHandler.TryAccept(body, new WebSummaryRateGate(), T0, out var v));
            Assert.AreEqual(1u, v);
        }

        [TestMethod]
        public void SettingOff_TheSubscribeIsAnsweredWithDisabled()
        {
            Assert.IsTrue(DreamWeaveQuestStatusHandler.TryAccept(Body(1), new WebSummaryRateGate(), T0, out var v));

            var facts = QuestStatusTrackerTests.GiverFacts("Q");
            var rig = new TrackerRig(facts, null, v, new FakeCandidate { Guid = 0x80000001, Emotes = QuestStatusTrackerTests.QuestGiver("Q") });
            rig.Enabled = false;

            rig.Tracker.Flush();

            Assert.AreEqual(1, rig.Sent.Count);
            CollectionAssert.AreEqual(Hex.Bytes("01000000 02 00 0000 40420F00"), rig.Last, Hex.Of(rig.Last));
        }

        /// <summary>A whole QuestStatusSubscribe message as it arrives: opcode, then the body.</summary>
        private static byte[] Message(uint version, uint flags = 0)
        {
            var m = new byte[12];
            BitConverter.GetBytes(0x44570003u).CopyTo(m, 0);
            Body(version, flags).CopyTo(m, 4);
            return m;
        }

        [TestMethod]
        public void ReadSubscribePayload_WorksForBothClientMessageConstructors()
        {
            // Unsplit fragments: new ClientMessage(byte[]) (NetworkSession), a NON-exposable MemoryStream.
            var fromBytes = new ACE.Server.Network.ClientMessage(Message(1, 7));
            CollectionAssert.AreEqual(Body(1, 7), DreamWeaveQuestStatusHandler.ReadSubscribePayload(fromBytes));

            // Reassembled split messages: new ClientMessage(MemoryStream).
            var fromStream = new ACE.Server.Network.ClientMessage(new System.IO.MemoryStream(Message(1, 7)));
            CollectionAssert.AreEqual(Body(1, 7), DreamWeaveQuestStatusHandler.ReadSubscribePayload(fromStream));

            // A non-exposable stream with an offset, as a worst case.
            var raw = new byte[20];
            Message(1, 7).CopyTo(raw, 5);
            var offset = new ACE.Server.Network.ClientMessage(new System.IO.MemoryStream(raw, 5, 12, writable: false, publiclyVisible: false));
            CollectionAssert.AreEqual(Body(1, 7), DreamWeaveQuestStatusHandler.ReadSubscribePayload(offset));
        }

        [TestMethod]
        public void HandleSubscribe_EndToEnd_FromTheWireBytes_SubscribesWithVersion1()
        {
            var subscribed = new System.Collections.Generic.List<uint>();
            var gate = new WebSummaryRateGate();

            Assert.IsTrue(DreamWeaveQuestStatusHandler.HandleSubscribe(new ACE.Server.Network.ClientMessage(Message(3)), gate, T0, subscribed.Add));
            CollectionAssert.AreEqual(new[] { 1u }, subscribed);

            Assert.IsFalse(DreamWeaveQuestStatusHandler.HandleSubscribe(new ACE.Server.Network.ClientMessage(Message(1)), gate, T0 + 1, subscribed.Add), "rate gated");
            Assert.IsFalse(DreamWeaveQuestStatusHandler.HandleSubscribe(new ACE.Server.Network.ClientMessage(Message(0)), new WebSummaryRateGate(), T0, subscribed.Add), "version 0");
            Assert.AreEqual(1, subscribed.Count);
        }

        [TestMethod]
        public void LiveHandler_IsWorldConnected_GatesBeforeSubscribing_AndTheTrackerReadsTheKillSwitch()
        {
            var raw = PooledLootSourceText.ReadRaw("Source/ACE.Server/Network/Handlers/DreamWeaveQuestStatusHandler.cs");
            StringAssert.Contains(raw, "[GameMessage(GameMessageOpcode.QuestStatusSubscribe, SessionState.WorldConnected)]");

            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/Network/Handlers/DreamWeaveQuestStatusHandler.cs"), "public static void QuestStatusSubscribe(");
            StringAssert.Contains(body, "HandleSubscribe(message, gates.GetValue(session, _ => new WebSummaryRateGate()), DateTime.UtcNow.Ticks, player.SubscribeQuestStatus);");
            Assert.IsFalse(body.Contains("GetBuffer"), "GetBuffer throws on new ClientMessage(byte[])");

            var player = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_QuestStatus.cs"), "public void SubscribeQuestStatus(");
            StringAssert.Contains(player, "PropertyManager.GetBool(\"quest_status_feed_enabled\").Item");
            StringAssert.Contains(player, "existing.RequestResync(version);");
        }
    }
}
