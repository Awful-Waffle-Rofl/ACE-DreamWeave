using System;

using ACE.Server.Network;
using ACE.Server.Network.GameMessages;
using ACE.Server.WebAutoPlayZone;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.AutoPlayZone
{
    [TestClass]
    public class AutoPlayZoneWireTests
    {
        [TestMethod]
        public void Opcodes_AreFixed()
        {
            Assert.AreEqual(0x44570005u, (uint)GameMessageOpcode.AutoPlayZoneSubscribe);
            Assert.AreEqual(0x44570006u, (uint)GameMessageOpcode.AutoPlayZoneUpdate);
        }

        [TestMethod]
        public void BuildUpdate_InThread_Bytes()
        {
            CollectionAssert.AreEqual(new byte[] { 0x06, 0x00, 0x57, 0x44, 1, 0, 0, 0, 1, 0, 0, 0 }, AutoPlayZoneWire.BuildUpdate(true));
        }

        [TestMethod]
        public void BuildUpdate_NotInThread_EndsWithZeroFlags()
        {
            CollectionAssert.AreEqual(new byte[] { 0x06, 0x00, 0x57, 0x44, 1, 0, 0, 0, 0, 0, 0, 0 }, AutoPlayZoneWire.BuildUpdate(false));
        }

        [TestMethod]
        public void GameMessage_WritesOpcodeThenBody()
        {
            var msg = new ACE.Server.Network.GameMessages.Messages.GameMessageAutoPlayZoneUpdate(true);
            CollectionAssert.AreEqual(AutoPlayZoneWire.BuildUpdate(true), msg.Data.ToArray());
            Assert.AreEqual(GameMessageGroup.UIQueue, msg.Group);
        }

        [TestMethod]
        public void TryParseSubscribe_RejectsSevenBytes_AndVersionZero()
        {
            Assert.IsFalse(AutoPlayZoneWire.TryParseSubscribe(new byte[] { 1, 0, 0, 0, 0, 0, 0 }, out _, out _));
            Assert.IsFalse(AutoPlayZoneWire.TryParseSubscribe(new byte[8], out _, out _));
        }

        [TestMethod]
        public void TryParseSubscribe_AcceptsVersion1_IgnoresTrailingBytes()
        {
            Assert.IsTrue(AutoPlayZoneWire.TryParseSubscribe(new byte[] { 1, 0, 0, 0, 5, 0, 0, 0, 9, 9 }, out var v, out var f));
            Assert.AreEqual(1u, v);
            Assert.AreEqual(5u, f);
        }

        [TestMethod]
        public void InThread_Rules()
        {
            Assert.IsFalse(AutoPlayZoneRules.InThread(0, _ => true), "instance 0 is the public world");
            Assert.IsTrue(AutoPlayZoneRules.InThread(7, i => i == 7));
            Assert.IsFalse(AutoPlayZoneRules.InThread(7, _ => false));
        }
    }
}
