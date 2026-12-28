using System;

using ACE.Server.Network;
using ACE.Server.Network.Handlers;
using ACE.Server.Tests.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.AutoPlayZone
{
    [TestClass]
    public class AutoPlayZoneHandlerTests
    {
        private static readonly long T0 = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;

        /// <summary>A whole AutoPlayZoneSubscribe message as it arrives: opcode, then the body.</summary>
        private static byte[] Message(uint version, uint flags = 0)
        {
            var m = new byte[12];
            BitConverter.GetBytes(0x44570005u).CopyTo(m, 0);
            BitConverter.GetBytes(version).CopyTo(m, 4);
            BitConverter.GetBytes(flags).CopyTo(m, 8);
            return m;
        }

        [TestMethod]
        public void HandleSubscribe_CallsSubscribeOnce_AndNotAgainWithinTwoSeconds()
        {
            var calls = 0;
            var gate = new WebSummaryRateGate();

            Assert.IsTrue(DreamWeaveAutoPlayZoneHandler.HandleSubscribe(new ClientMessage(Message(1)), gate, T0, () => calls++));
            Assert.IsFalse(DreamWeaveAutoPlayZoneHandler.HandleSubscribe(new ClientMessage(Message(1)), gate, T0 + TimeSpan.FromMilliseconds(1999).Ticks, () => calls++));
            Assert.AreEqual(1, calls);

            Assert.IsTrue(DreamWeaveAutoPlayZoneHandler.HandleSubscribe(new ClientMessage(Message(1)), gate, T0 + TimeSpan.FromSeconds(2).Ticks, () => calls++));
            Assert.AreEqual(2, calls);
        }

        [TestMethod]
        public void HandleSubscribe_IgnoresVersion0_AndShortBodies_WithoutSpendingTheGate()
        {
            var calls = 0;
            var gate = new WebSummaryRateGate();

            Assert.IsFalse(DreamWeaveAutoPlayZoneHandler.HandleSubscribe(new ClientMessage(Message(0)), gate, T0, () => calls++));
            var shortMsg = new byte[11];
            Array.Copy(Message(1), shortMsg, 11);
            Assert.IsFalse(DreamWeaveAutoPlayZoneHandler.HandleSubscribe(new ClientMessage(shortMsg), gate, T0, () => calls++));
            Assert.AreEqual(0, calls);

            Assert.IsTrue(DreamWeaveAutoPlayZoneHandler.HandleSubscribe(new ClientMessage(Message(1)), gate, T0, () => calls++));
            Assert.AreEqual(1, calls);
        }

        [TestMethod]
        public void LiveHandler_IsWorldConnected_GatesBeforeSubscribing_NeverGetBuffer()
        {
            var raw = PooledLootSourceText.ReadRaw("Source/ACE.Server/Network/Handlers/DreamWeaveAutoPlayZoneHandler.cs");
            StringAssert.Contains(raw, "[GameMessage(GameMessageOpcode.AutoPlayZoneSubscribe, SessionState.WorldConnected)]");

            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/Network/Handlers/DreamWeaveAutoPlayZoneHandler.cs"), "public static void AutoPlayZoneSubscribe(");
            StringAssert.Contains(body, "HandleSubscribe(message, gates.GetValue(session, _ => new WebSummaryRateGate()), DateTime.UtcNow.Ticks, player.SubscribeAutoPlayZone);");
            Assert.IsFalse(body.Contains("GetBuffer"), "GetBuffer throws on new ClientMessage(byte[])");
        }

        [TestMethod]
        public void OnTeleportComplete_SendsTheZone_RightAfterNoteThreadDungeonArrival()
        {
            var src = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_Location.cs");
            var a = src.IndexOf("NoteThreadDungeonArrival();", StringComparison.Ordinal);
            var b = src.IndexOf("SendAutoPlayZoneIfSubscribed();", StringComparison.Ordinal);
            Assert.IsTrue(a > 0 && b > a, "the zone send must follow the Thread arrival latch");
        }
    }
}
