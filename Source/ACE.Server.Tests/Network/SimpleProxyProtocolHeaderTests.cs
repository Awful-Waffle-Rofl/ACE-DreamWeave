using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;

using ACE.Server.Network;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using Verdict = ACE.Server.Network.SimpleProxyProtocolHeader.UnwrapResult;

namespace ACE.Server.Tests.Network
{
    /// <summary>
    /// The Simple Proxy Protocol header: layout, the trusted-source rules (every datagram from a trusted address must carry
    /// a valid header; nothing from any other address is ever parsed), address normalisation and validation, and the
    /// rate-limited drop log. The bridge fixtures were produced by running dreamweave-web origin/main (85f062e)
    /// services/ws-tcp-bridge/src/spp.ts encodeSppHeader under node, with the relay's real client port 0.
    /// </summary>
    [TestClass]
    public class SimpleProxyProtocolHeaderTests
    {
        private const int Spp = SimpleProxyProtocolHeader.HeaderSize;

        // encodeSppHeader({address:'198.51.100.23',port:0},{address:'172.30.0.10',port:8080})
        private const string BridgeIpv4 = "56EC00000000000000000000FFFFC633641700000000000000000000FFFFAC1E000A00001F90";
        // encodeSppHeader({address:'::ffff:203.0.113.7',port:0},{address:'::ffff:172.30.0.10',port:443})
        private const string BridgeMapped = "56EC00000000000000000000FFFFCB00710700000000000000000000FFFFAC1E000A000001BB";
        // encodeSppHeader({address:'2001:db8::5',port:0},{address:'2001:db8::1',port:8080})
        private const string BridgeIpv6 = "56EC20010DB800000000000000000000000520010DB800000000000000000000000100001F90";
        // encodeSppHeader({address:'127.0.0.1',port:0},{address:'127.0.0.1',port:8080})
        private const string BridgeLoopback = "56EC00000000000000000000FFFF7F00000100000000000000000000FFFF7F00000100001F90";
        // encodeSppHeader({address:'garbage',port:0},...): the bridge writes all zeros for an address it cannot parse
        private const string BridgeUnparseable = "56EC0000000000000000000000000000000000000000000000000000FFFFAC1E000A00001F90";

        private static readonly IPAddress Relay = IPAddress.Parse("172.30.0.10");
        private static readonly IReadOnlySet<IPAddress> Trusted = new HashSet<IPAddress> { Relay };

        /// <summary>header + a minimal 20-byte AC header (+ padding to <paramref name="acSize"/>).</summary>
        private static byte[] Datagram(string headerHex, int acSize = PacketHeader.HeaderSize)
        {
            var header = Convert.FromHexString(headerHex);
            var datagram = new byte[header.Length + acSize];
            header.CopyTo(datagram, 0);
            return datagram;
        }

        [TestMethod]
        public void BridgeHeader_Ipv4_ParsesAsIpv4_AndPacksBackByteForByte()
        {
            var bytes = Convert.FromHexString(BridgeIpv4);

            Assert.IsTrue(SimpleProxyProtocolHeader.TryParse(bytes, out var header));
            Assert.AreEqual(IPAddress.Parse("198.51.100.23"), header.ClientAddress);
            Assert.AreEqual(AddressFamily.InterNetwork, header.ClientAddress.AddressFamily, "IPv4-mapped is normalised so a browser and a native client share a household");
            Assert.AreEqual(Relay, header.ProxyAddress);
            Assert.AreEqual((ushort)0, header.ClientPort, "the relay sends client port 0");
            Assert.AreEqual((ushort)8080, header.ProxyPort);

            var packed = new byte[Spp];
            header.Pack(packed);
            Assert.AreEqual(BridgeIpv4, Convert.ToHexString(packed));
        }

        [TestMethod]
        public void BridgeHeader_MappedInput_And_Ipv6_RoundTrip()
        {
            Assert.IsTrue(SimpleProxyProtocolHeader.TryParse(Convert.FromHexString(BridgeMapped), out var mapped));
            Assert.AreEqual("203.0.113.7", mapped.ClientAddress.ToString());

            Assert.IsTrue(SimpleProxyProtocolHeader.TryParse(Convert.FromHexString(BridgeIpv6), out var v6));
            Assert.AreEqual(IPAddress.Parse("2001:db8::5"), v6.ClientAddress);
            Assert.AreEqual(AddressFamily.InterNetworkV6, v6.ClientAddress.AddressFamily);
            var packed = new byte[Spp];
            v6.Pack(packed);
            Assert.AreEqual(BridgeIpv6, Convert.ToHexString(packed));
        }

        [TestMethod]
        public void Create_WritesTheBridgeLayout()
        {
            var header = SimpleProxyProtocolHeader.Create(IPAddress.Parse("198.51.100.23"), 0, Relay, 8080);
            var packed = new byte[Spp];
            header.Pack(packed);
            Assert.AreEqual(BridgeIpv4, Convert.ToHexString(packed));
        }

        [TestMethod]
        public void TryParse_RejectsShortBadAndReversedMagic()
        {
            var bytes = Convert.FromHexString(BridgeIpv4);

            Assert.IsFalse(SimpleProxyProtocolHeader.TryParse(bytes.AsSpan(0, Spp - 1), out var header));
            Assert.IsNull(header);

            bytes[1] = 0xED;
            Assert.IsFalse(SimpleProxyProtocolHeader.TryParse(bytes, out _));

            bytes[0] = 0xEC;
            bytes[1] = 0x56;
            Assert.IsFalse(SimpleProxyProtocolHeader.TryParse(bytes, out _), "byte order matters: 0xEC56 is not the magic");
        }

        [TestMethod]
        public void Trusted_WithValidHeader_IsProxied()
        {
            var datagram = Datagram(BridgeIpv4);

            Assert.AreEqual(Verdict.Proxied, SimpleProxyProtocolHeader.TryUnwrap(datagram, datagram.Length, Relay, Trusted, out var header));
            Assert.AreEqual(IPAddress.Parse("198.51.100.23"), header.ClientAddress);
        }

        [TestMethod]
        public void Trusted_MappedSourceAddress_IsStillTrusted()
        {
            var datagram = Datagram(BridgeIpv4);
            Assert.AreEqual(Verdict.Proxied, SimpleProxyProtocolHeader.TryUnwrap(datagram, datagram.Length, Relay.MapToIPv6(), Trusted, out _));
        }

        [TestMethod]
        public void Trusted_WithoutHeader_IsDropped()
        {
            // a plain AC packet whose sequence is 1
            var plain = new byte[] { 0x01, 0, 0, 0, 0, 0, 0x01, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
            Assert.AreEqual(Verdict.DropMissingHeader, SimpleProxyProtocolHeader.TryUnwrap(plain, plain.Length, Relay, Trusted, out var header));
            Assert.IsNull(header);

            // the origin/master golden AC packet begins 56 EC (sequence 0xEC56): the magic alone, with no room for a
            // header plus an AC header, is not a header
            var magicLooking = Convert.FromHexString("56EC0000044000003B6A1AF80B0034121B000100D4C3B2A10700000001000080010017000000050001020304050607");
            Assert.AreEqual(Verdict.DropMissingHeader, SimpleProxyProtocolHeader.TryUnwrap(magicLooking, magicLooking.Length, Relay, Trusted, out _));

            // a header with nothing behind it
            var bare = Convert.FromHexString(BridgeIpv4);
            Assert.AreEqual(Verdict.DropMissingHeader, SimpleProxyProtocolHeader.TryUnwrap(bare, bare.Length, Relay, Trusted, out _));

            // one byte short of header + AC header
            var shortOne = Datagram(BridgeIpv4, PacketHeader.HeaderSize - 1);
            Assert.AreEqual(Verdict.DropMissingHeader, SimpleProxyProtocolHeader.TryUnwrap(shortOne, shortOne.Length, Relay, Trusted, out _));
        }

        [TestMethod]
        public void Untrusted_MagicLookingBytes_AreNeverParsed()
        {
            // a client spoofing a header, or a real AC packet whose low sequence bytes are 56 EC
            var datagram = Datagram(BridgeIpv4);
            var original = (byte[])datagram.Clone();

            Assert.AreEqual(Verdict.NotProxied, SimpleProxyProtocolHeader.TryUnwrap(datagram, datagram.Length, IPAddress.Parse("198.51.100.99"), Trusted, out var header));
            Assert.IsNull(header);
            CollectionAssert.AreEqual(original, datagram);

            Assert.AreEqual(Verdict.NotProxied, SimpleProxyProtocolHeader.TryUnwrap(datagram, datagram.Length, Relay, new HashSet<IPAddress>(), out header), "nothing is trusted when the setting is empty");
            Assert.IsNull(header);

            var magicLooking = Convert.FromHexString("56EC0000044000003B6A1AF80B0034121B000100D4C3B2A10700000001000080010017000000050001020304050607");
            Assert.AreEqual(Verdict.NotProxied, SimpleProxyProtocolHeader.TryUnwrap(magicLooking, magicLooking.Length, IPAddress.Parse("198.51.100.99"), Trusted, out header));
            Assert.IsNull(header);
        }

        [TestMethod]
        public void LoopbackClient_IsRejected_UnlessTheProxyIsLoopback()
        {
            var datagram = Datagram(BridgeLoopback);

            // a LAN relay claiming a loopback client would make its players IP-limit-exempt
            Assert.AreEqual(Verdict.DropInvalidClient, SimpleProxyProtocolHeader.TryUnwrap(datagram, datagram.Length, Relay, Trusted, out _));

            // local dev: the relay itself on loopback
            var local = new HashSet<IPAddress> { IPAddress.Loopback };
            Assert.AreEqual(Verdict.Proxied, SimpleProxyProtocolHeader.TryUnwrap(datagram, datagram.Length, IPAddress.Loopback, local, out var header));
            Assert.AreEqual(IPAddress.Loopback, header.ClientAddress);
        }

        [TestMethod]
        public void UnspecifiedMulticastAndBroadcastClients_AreRejected()
        {
            var unparseable = Datagram(BridgeUnparseable);
            Assert.AreEqual(Verdict.DropInvalidClient, SimpleProxyProtocolHeader.TryUnwrap(unparseable, unparseable.Length, Relay, Trusted, out _), "the bridge writes :: for an address it cannot parse");

            foreach (var bad in new[] { "0.0.0.0", "224.0.0.1", "239.255.255.250", "255.255.255.255", "ff02::1" })
            {
                var header = SimpleProxyProtocolHeader.Create(IPAddress.Parse(bad), 0, Relay, 8080);
                var datagram = new byte[Spp + PacketHeader.HeaderSize];
                header.Pack(datagram);
                Assert.AreEqual(Verdict.DropInvalidClient, SimpleProxyProtocolHeader.TryUnwrap(datagram, datagram.Length, Relay, Trusted, out _), bad);
            }
        }

        [TestMethod]
        public void SizeLimits_FollowTheAcPacketNotTheDatagram()
        {
            var full = Datagram(BridgeIpv4, ClientPacket.MaxPacketSize);
            Assert.AreEqual(Verdict.Proxied, SimpleProxyProtocolHeader.TryUnwrap(full, full.Length, Relay, Trusted, out _), "a full 1024-byte AC packet behind the header fits");

            var over = Datagram(BridgeIpv4, ClientPacket.MaxPacketSize + 1);
            Assert.AreEqual(Verdict.DropTooLarge, SimpleProxyProtocolHeader.TryUnwrap(over, over.Length, Relay, Trusted, out _));

            // the enlarged buffer must not let an untrusted client past the old 1024 limit
            var plain = new byte[ClientPacket.MaxPacketSize + 1];
            Assert.AreEqual(Verdict.DropOversizeNotProxied, SimpleProxyProtocolHeader.TryUnwrap(plain, plain.Length, IPAddress.Parse("198.51.100.99"), Trusted, out _));
            Assert.AreEqual(Verdict.NotProxied, SimpleProxyProtocolHeader.TryUnwrap(plain, ClientPacket.MaxPacketSize, IPAddress.Parse("198.51.100.99"), Trusted, out _));
        }

        [TestMethod]
        public void ReceiveBuffer_GrowsOnlyWhenTrustIsConfigured()
        {
            Assert.AreEqual(1024, ConnectionListener.ReceiveBufferSize(false));
            Assert.AreEqual(1024 + 38, ConnectionListener.ReceiveBufferSize(true));
        }

        [TestMethod]
        public void ParseTrustedProxyAddresses_NormalisesAndSkipsInvalid()
        {
            var set = SimpleProxyProtocolHeader.ParseTrustedProxyAddresses(new[] { "172.30.0.10", "::ffff:192.0.2.1", "2001:db8::2", " 10.0.0.1 ", "not an address", "" });

            Assert.AreEqual(4, set.Count);
            Assert.IsTrue(set.Contains(Relay));
            Assert.IsTrue(set.Contains(IPAddress.Parse("192.0.2.1")));
            Assert.IsTrue(set.Contains(IPAddress.Parse("2001:db8::2")));
            Assert.IsTrue(set.Contains(IPAddress.Parse("10.0.0.1")));

            Assert.AreEqual(0, SimpleProxyProtocolHeader.ParseTrustedProxyAddresses(null).Count);
            Assert.AreEqual(0, SimpleProxyProtocolHeader.ParseTrustedProxyAddresses(Array.Empty<string>()).Count);
        }

        [TestMethod]
        public void DropWarn_IsRateLimited_AndReportsTheSuppressedCount()
        {
            SimpleProxyProtocolDrops.ResetForTests();
            try
            {
                var t0 = new DateTime(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc).Ticks;

                Assert.IsTrue(SimpleProxyProtocolDrops.TryTakeWarnSlot(t0, out var suppressed));
                Assert.AreEqual(0, suppressed);

                Assert.IsFalse(SimpleProxyProtocolDrops.TryTakeWarnSlot(t0 + TimeSpan.FromSeconds(1).Ticks, out _));
                Assert.IsFalse(SimpleProxyProtocolDrops.TryTakeWarnSlot(t0 + TimeSpan.FromSeconds(9).Ticks, out _));

                Assert.IsTrue(SimpleProxyProtocolDrops.TryTakeWarnSlot(t0 + SimpleProxyProtocolDrops.WarnInterval.Ticks, out suppressed));
                Assert.AreEqual(2, suppressed);
            }
            finally
            {
                SimpleProxyProtocolDrops.ResetForTests();
            }
        }

        [TestMethod]
        public void DropReasons_HaveStableMetricTags()
        {
            Assert.AreEqual("missing_header", SimpleProxyProtocolDrops.ReasonTag(Verdict.DropMissingHeader));
            Assert.AreEqual("invalid_client", SimpleProxyProtocolDrops.ReasonTag(Verdict.DropInvalidClient));
            Assert.AreEqual("too_large", SimpleProxyProtocolDrops.ReasonTag(Verdict.DropTooLarge));
            Assert.IsTrue(SimpleProxyProtocolHeader.IsAccepted(Verdict.Proxied));
            Assert.IsTrue(SimpleProxyProtocolHeader.IsAccepted(Verdict.NotProxied));
            Assert.IsFalse(SimpleProxyProtocolHeader.IsAccepted(Verdict.DropMissingHeader));
            Assert.IsFalse(SimpleProxyProtocolHeader.IsAccepted(Verdict.DropInvalidClient));
            Assert.IsFalse(SimpleProxyProtocolHeader.IsAccepted(Verdict.DropTooLarge));
            Assert.IsFalse(SimpleProxyProtocolHeader.IsAccepted(Verdict.DropOversizeNotProxied));
        }
    }
}
