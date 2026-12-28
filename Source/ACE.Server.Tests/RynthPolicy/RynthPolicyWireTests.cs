using ACE.Server.Managers;
using ACE.Server.Network;
using ACE.Server.Network.GameMessages;
using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.WebRynthPolicy;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.RynthPolicy
{
    [TestClass]
    public class RynthPolicyWireTests
    {
        [TestMethod]
        public void Opcodes_AreFixed()
        {
            Assert.AreEqual(0x44570016u, (uint)GameMessageOpcode.RynthPolicySubscribe);
            Assert.AreEqual(0x44570017u, (uint)GameMessageOpcode.RynthPolicyUpdate);
        }

        [TestMethod]
        public void BuildUpdate_Allowed_Bytes()
        {
            CollectionAssert.AreEqual(new byte[] { 0x17, 0x00, 0x57, 0x44, 1, 0, 0, 0, 1, 0, 0, 0 }, RynthPolicyWire.BuildUpdate(true));
        }

        [TestMethod]
        public void BuildUpdate_NotAllowed_Bytes()
        {
            CollectionAssert.AreEqual(new byte[] { 0x17, 0x00, 0x57, 0x44, 1, 0, 0, 0, 0, 0, 0, 0 }, RynthPolicyWire.BuildUpdate(false));
        }

        [TestMethod]
        public void GameMessage_WritesOpcodeThenBody_OnTheUiQueue()
        {
            foreach (var allowed in new[] { true, false })
            {
                var msg = new GameMessageRynthPolicyUpdate(allowed);
                CollectionAssert.AreEqual(RynthPolicyWire.BuildUpdate(allowed), msg.Data.ToArray());
                Assert.AreEqual(GameMessageGroup.UIQueue, msg.Group);
            }
        }

        [TestMethod]
        public void TryParseSubscribe_RejectsSevenBytes_AndVersionZero()
        {
            Assert.IsFalse(RynthPolicyWire.TryParseSubscribe(new byte[] { 1, 0, 0, 0, 0, 0, 0 }, out _, out _));
            Assert.IsFalse(RynthPolicyWire.TryParseSubscribe(new byte[8], out _, out _));
        }

        [TestMethod]
        public void TryParseSubscribe_AcceptsVersion1_IgnoresTrailingBytes()
        {
            Assert.IsTrue(RynthPolicyWire.TryParseSubscribe(new byte[] { 1, 0, 0, 0, 5, 0, 0, 0, 9, 9 }, out var v, out var f));
            Assert.AreEqual(1u, v);
            Assert.AreEqual(5u, f);
        }

        [TestMethod]
        public void TheSetting_DefaultsToAllowed()
        {
            Assert.AreEqual("web_rynth_enabled", RynthPolicyFeed.SettingKey);
            Assert.IsTrue(DefaultPropertyManager.DefaultBooleanProperties["web_rynth_enabled"].Item);
        }
    }
}
