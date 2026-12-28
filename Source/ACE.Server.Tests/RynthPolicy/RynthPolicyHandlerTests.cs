using System;

using ACE.Server.Network;
using ACE.Server.Network.Handlers;
using ACE.Server.Tests.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.RynthPolicy
{
    [TestClass]
    public class RynthPolicyHandlerTests
    {
        private static readonly long T0 = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;

        /// <summary>A whole RynthPolicySubscribe message as it arrives: opcode, then the body.</summary>
        private static byte[] Message(uint version, uint flags = 0)
        {
            var m = new byte[12];
            BitConverter.GetBytes(0x44570016u).CopyTo(m, 0);
            BitConverter.GetBytes(version).CopyTo(m, 4);
            BitConverter.GetBytes(flags).CopyTo(m, 8);
            return m;
        }

        [TestMethod]
        public void HandleSubscribe_CallsSubscribeOnce_AndNotAgainWithinTwoSeconds()
        {
            var calls = 0;
            var gate = new WebSummaryRateGate();

            Assert.IsTrue(DreamWeaveRynthPolicyHandler.HandleSubscribe(new ClientMessage(Message(1)), gate, T0, () => calls++));
            Assert.IsFalse(DreamWeaveRynthPolicyHandler.HandleSubscribe(new ClientMessage(Message(1)), gate, T0 + TimeSpan.FromMilliseconds(1999).Ticks, () => calls++));
            Assert.AreEqual(1, calls);

            Assert.IsTrue(DreamWeaveRynthPolicyHandler.HandleSubscribe(new ClientMessage(Message(1)), gate, T0 + TimeSpan.FromSeconds(2).Ticks, () => calls++));
            Assert.AreEqual(2, calls);
        }

        [TestMethod]
        public void HandleSubscribe_IgnoresVersion0_AndShortBodies_WithoutSpendingTheGate()
        {
            var calls = 0;
            var gate = new WebSummaryRateGate();

            Assert.IsFalse(DreamWeaveRynthPolicyHandler.HandleSubscribe(new ClientMessage(Message(0)), gate, T0, () => calls++));
            var shortMsg = new byte[11];
            Array.Copy(Message(1), shortMsg, 11);
            Assert.IsFalse(DreamWeaveRynthPolicyHandler.HandleSubscribe(new ClientMessage(shortMsg), gate, T0, () => calls++));
            Assert.AreEqual(0, calls);

            Assert.IsTrue(DreamWeaveRynthPolicyHandler.HandleSubscribe(new ClientMessage(Message(1)), gate, T0, () => calls++));
            Assert.AreEqual(1, calls);
        }

        [TestMethod]
        public void HandleSubscribe_IgnoresTrailingBytes()
        {
            var calls = 0;
            var longMsg = new byte[20];
            Array.Copy(Message(1), longMsg, 12);
            longMsg[19] = 0xFF;

            Assert.IsTrue(DreamWeaveRynthPolicyHandler.HandleSubscribe(new ClientMessage(longMsg), new WebSummaryRateGate(), T0, () => calls++));
            Assert.AreEqual(1, calls);
        }

        [TestMethod]
        public void LiveHandler_IsWorldConnected_GatesBeforeSubscribing_NeverGetBuffer()
        {
            var raw = PooledLootSourceText.ReadRaw("Source/ACE.Server/Network/Handlers/DreamWeaveRynthPolicyHandler.cs");
            StringAssert.Contains(raw, "[GameMessage(GameMessageOpcode.RynthPolicySubscribe, SessionState.WorldConnected)]");

            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/Network/Handlers/DreamWeaveRynthPolicyHandler.cs"), "public static void RynthPolicySubscribe(");
            StringAssert.Contains(body, "HandleSubscribe(message, gates.GetValue(session, _ => new WebSummaryRateGate()), DateTime.UtcNow.Ticks, () => RynthPolicyFeed.Subscribe(session));");
            Assert.IsFalse(body.Contains("GetBuffer"), "GetBuffer throws on new ClientMessage(byte[])");
        }
    }
}
