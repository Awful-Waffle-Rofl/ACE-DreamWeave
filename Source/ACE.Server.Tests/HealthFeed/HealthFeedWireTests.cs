using System;
using System.Linq;

using ACE.Server.HealthFeed;
using ACE.Server.Network;
using ACE.Server.Network.GameMessages;
using ACE.Server.Network.GameMessages.Messages;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.HealthFeed
{
    /// <summary>The golden samples and limits of Docs/WebClient/health-feed-v1.md.</summary>
    [TestClass]
    public class HealthFeedWireTests
    {
        private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

        [TestMethod]
        public void Golden_Snapshot_SortsByGuid()
        {
            var body = HealthFeedWire.EncodeUpdate(HealthFeedKind.Snapshot, new[]
            {
                new HealthFeedEntry(0x50000002u, 40),
                new HealthFeedEntry(0x50000001u, 75),
            });

            Assert.AreEqual("010000000000000002000000010000504b0200005028", Hex(body));
        }

        [TestMethod]
        public void Golden_Delta_ReturningToFull()
        {
            var body = HealthFeedWire.EncodeUpdate(HealthFeedKind.Delta, new[] { new HealthFeedEntry(0x50000001u, 100) });

            Assert.AreEqual("0100000001000000010000000100005064", Hex(body));
        }

        [TestMethod]
        public void Golden_Disabled()
            => Assert.AreEqual("010000000200000000000000", Hex(HealthFeedWire.EncodeDisabled()));

        [TestMethod]
        public void Sorting_IsUnsigned()
        {
            var body = HealthFeedWire.EncodeUpdate(HealthFeedKind.Delta, new[]
            {
                new HealthFeedEntry(0x80000001u, 1),
                new HealthFeedEntry(0x00000002u, 2),
            });

            CollectionAssert.AreEqual(new[] { 0x00000002u, 0x80000001u },
                HealthFeedTestDecoder.Decode(body).Entries.Select(e => e.Guid).ToArray());
        }

        [TestMethod]
        public void Encoder_RejectsWhatTheContractForbids()
        {
            var one = new HealthFeedEntry(1, 50);

            Assert.ThrowsExactly<ArgumentException>(() => HealthFeedWire.EncodeUpdate(HealthFeedKind.Delta, new[] { one, new HealthFeedEntry(1, 60) }), "duplicate");
            Assert.ThrowsExactly<ArgumentException>(() => HealthFeedWire.EncodeUpdate(HealthFeedKind.Delta, new[] { new HealthFeedEntry(1, 101) }), "percent");
            Assert.ThrowsExactly<ArgumentException>(() => HealthFeedWire.EncodeUpdate(HealthFeedKind.Disabled, new[] { one }), "disabled with entries");
            Assert.ThrowsExactly<ArgumentException>(() => HealthFeedWire.EncodeUpdate((HealthFeedKind)3, Array.Empty<HealthFeedEntry>()), "kind");
            Assert.ThrowsExactly<ArgumentException>(() => HealthFeedWire.EncodeUpdate(HealthFeedKind.Snapshot,
                Enumerable.Range(1, 257).Select(i => new HealthFeedEntry((uint)i, 1)).ToArray()), "257 entries");

            Assert.AreEqual(12 + 256 * 5, HealthFeedWire.EncodeUpdate(HealthFeedKind.Snapshot,
                Enumerable.Range(1, 256).Select(i => new HealthFeedEntry((uint)i, 1)).ToArray()).Length);
        }

        [TestMethod]
        public void TryParseSubscribe_ReadsVersionAndFlags_AndDropsAShortPayload()
        {
            Assert.IsTrue(HealthFeedWire.TryParseSubscribe(new byte[] { 1, 0, 0, 0, 2, 0, 0, 0, 9 }, out var version, out var flags));
            Assert.AreEqual(1u, version);
            Assert.AreEqual(2u, flags);

            Assert.IsFalse(HealthFeedWire.TryParseSubscribe(new byte[7], out _, out _));
        }

        [TestMethod]
        public void Message_IsOpcode_ThenBody_OnTheUiQueue()
        {
            Assert.AreEqual(0x44570018u, (uint)GameMessageOpcode.HealthSubscribe);

            var message = new GameMessageHealthUpdate(HealthFeedWire.EncodeDisabled());

            Assert.AreEqual(GameMessageOpcode.HealthUpdate, message.Opcode);
            Assert.AreEqual(GameMessageGroup.UIQueue, message.Group);
            Assert.AreEqual("19005744010000000200000000000000", Hex(message.Data.ToArray()));
        }
    }
}
