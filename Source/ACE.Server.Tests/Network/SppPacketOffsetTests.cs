using System;
using System.Linq;

using ACE.Server.Network;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.Network
{
    /// <summary>
    /// ServerPacket.CreateReadyToSendPacket(start) and ClientPacket.Unpack(offset) for Simple Proxy Protocol. The golden
    /// bytes and parsed fields below were captured from origin/master f2f84b6d6's CreateReadyToSendPacket and Unpack
    /// (no start/offset parameters existed then) BEFORE either was edited, so start=0 / offset=0 are proven unchanged
    /// and start=38 / offset=38 are proven to be the same bytes shifted.
    /// </summary>
    [TestClass]
    public class SppPacketOffsetTests
    {
        private const int Spp = SimpleProxyProtocolHeader.HeaderSize;

        // origin/master f2f84b6d6 CreateReadyToSendPacket output for Cleartext() (47 bytes). Note it starts 56 EC: the
        // little-endian sequence 0xEC56 looks like the SPP magic, which is why untrusted sources are never parsed.
        private const string CleartextGolden = "56EC0000044000003B6A1AF80B0034121B000100D4C3B2A10700000001000080010017000000050001020304050607";

        // origin/master f2f84b6d6 CreateReadyToSendPacket output for Encrypted() (76 bytes), IssacXor 0xDEADBEEF.
        private const string EncryptedGolden = "2A0000000600000067F94C580B000201380001000900000002000080010038000000090000070E151C232A31383F464D545B626970777E858C939AA1A8AFB6BDC4CBD2D9E0E7EEF5FC030A11";

        internal static ServerPacket Cleartext()
        {
            var p = new ServerPacket();
            p.Header.Sequence = 0x0000EC56;
            p.Header.Flags = PacketHeaderFlags.AckSequence | PacketHeaderFlags.BlobFragments;
            p.Header.Id = 0x000B;
            p.Header.Time = 0x1234;
            p.Header.Iteration = 1;
            p.InitializeDataWriter();
            p.DataWriter.Write(0xA1B2C3D4u);
            var f = new ServerPacketFragment(new byte[] { 1, 2, 3, 4, 5, 6, 7 });
            f.Header.Sequence = 7; f.Header.Id = 0x80000001; f.Header.Count = 1; f.Header.Index = 0; f.Header.Queue = 5;
            p.Fragments.Add(f);
            return p;
        }

        internal static ServerPacket Encrypted()
        {
            var p = new ServerPacket();
            p.Header.Sequence = 42;
            p.Header.Flags = PacketHeaderFlags.EncryptedChecksum | PacketHeaderFlags.BlobFragments;
            p.Header.Id = 0x000B;
            p.Header.Time = 0x0102;
            p.Header.Iteration = 1;
            p.IssacXor = 0xDEADBEEF;
            var f = new ServerPacketFragment(Enumerable.Range(0, 40).Select(i => (byte)(i * 7)).ToArray());
            f.Header.Sequence = 9; f.Header.Id = 0x80000002; f.Header.Count = 1; f.Header.Index = 0; f.Header.Queue = 9;
            p.Fragments.Add(f);
            return p;
        }

        private static byte[] Pack(ServerPacket packet, int start, out int size, byte fill = 0xAA)
        {
            var buffer = Enumerable.Repeat(fill, 512).ToArray();
            packet.CreateReadyToSendPacket(buffer, out size, start);
            return buffer;
        }

        [TestMethod]
        public void Start0_IsByteIdenticalToOriginMaster()
        {
            var a = Pack(Cleartext(), 0, out var sizeA);
            Assert.AreEqual(47, sizeA);
            Assert.AreEqual(CleartextGolden, Convert.ToHexString(a, 0, sizeA));

            var b = Pack(Encrypted(), 0, out var sizeB);
            Assert.AreEqual(76, sizeB);
            Assert.AreEqual(EncryptedGolden, Convert.ToHexString(b, 0, sizeB));
        }

        [TestMethod]
        public void Start38_WritesTheSameBytesShifted_AndNeverTouchesThePrefix()
        {
            foreach (var (golden, make) in new (string, Func<ServerPacket>)[] { (CleartextGolden, Cleartext), (EncryptedGolden, Encrypted) })
            {
                var buffer = Pack(make(), Spp, out var size);

                Assert.AreEqual(golden.Length / 2, size, "size excludes the start offset");
                Assert.AreEqual(golden, Convert.ToHexString(buffer, Spp, size));
                Assert.IsTrue(buffer.Take(Spp).All(b => b == 0xAA), "the proxy header slot is the caller's: CreateReadyToSendPacket must not write it");
            }
        }

        [TestMethod]
        public void Start38_ChecksumIsUnchanged()
        {
            var plain = Cleartext();
            Pack(plain, 0, out _);

            var shifted = Cleartext();
            Pack(shifted, Spp, out _);

            Assert.AreEqual(plain.Header.Checksum, shifted.Header.Checksum);
            Assert.AreEqual(4162480699u, shifted.Header.Checksum, "origin/master's checksum for Cleartext()");

            var enc = Encrypted();
            Pack(enc, Spp, out _);
            Assert.AreEqual(1481439591u, enc.Header.Checksum, "origin/master's checksum for Encrypted()");
        }

        [TestMethod]
        public void Unpack_Offset0_MatchesOriginMaster()
        {
            var bytes = Convert.FromHexString(CleartextGolden);
            var packet = new ClientPacket();

            Assert.IsTrue(packet.Unpack(bytes, bytes.Length));
            AssertCleartextFields(packet);
        }

        [TestMethod]
        public void Unpack_Offset38_YieldsTheSameHeaderFragmentsAndChecksum()
        {
            foreach (var golden in new[] { CleartextGolden, EncryptedGolden })
            {
                var ac = Convert.FromHexString(golden);

                // a valid-looking proxy header in front, so a reader that ignored the offset would parse garbage
                var datagram = new byte[Spp + ac.Length];
                SimpleProxyProtocolHeader.Create(System.Net.IPAddress.Parse("203.0.113.7"), 0, System.Net.IPAddress.Parse("172.30.0.10"), 9000).Pack(datagram);
                ac.CopyTo(datagram, Spp);

                var direct = new ClientPacket();
                Assert.IsTrue(direct.Unpack(ac, ac.Length));

                var shifted = new ClientPacket();
                Assert.IsTrue(shifted.Unpack(datagram, ac.Length, Spp));

                Assert.AreEqual(direct.Header.Sequence, shifted.Header.Sequence);
                Assert.AreEqual(direct.Header.Flags, shifted.Header.Flags);
                Assert.AreEqual(direct.Header.Checksum, shifted.Header.Checksum);
                Assert.AreEqual(direct.Header.Id, shifted.Header.Id);
                Assert.AreEqual(direct.Header.Size, shifted.Header.Size);
                Assert.AreEqual(direct.Fragments.Count, shifted.Fragments.Count);
                for (var i = 0; i < direct.Fragments.Count; i++)
                    CollectionAssert.AreEqual(direct.Fragments[i].Data, shifted.Fragments[i].Data);
            }

            var cleartext = Convert.FromHexString(CleartextGolden);
            var wrapped = new byte[Spp + cleartext.Length];
            cleartext.CopyTo(wrapped, Spp);
            var packet = new ClientPacket();
            Assert.IsTrue(packet.Unpack(wrapped, cleartext.Length, Spp));
            AssertCleartextFields(packet);
        }

        [TestMethod]
        public void Unpack_Offset38_SizeIsTheAcPacketSize()
        {
            var ac = Convert.FromHexString(CleartextGolden);
            var datagram = new byte[Spp + ac.Length];
            ac.CopyTo(datagram, Spp);

            // one byte short of what the AC header declares: rejected, as at offset 0
            Assert.IsFalse(new ClientPacket().Unpack(datagram, ac.Length - 1, Spp));
            Assert.IsFalse(new ClientPacket().Unpack(ac, ac.Length - 1));
        }

        private static void AssertCleartextFields(ClientPacket packet)
        {
            // origin/master f2f84b6d6 Unpack of CleartextGolden
            Assert.AreEqual(60502u, packet.Header.Sequence);
            Assert.AreEqual(16388u, (uint)packet.Header.Flags);
            Assert.AreEqual(4162480699u, packet.Header.Checksum);
            Assert.AreEqual((ushort)11, packet.Header.Id);
            Assert.AreEqual((ushort)27, packet.Header.Size);
            Assert.AreEqual(1, packet.Fragments.Count);
            Assert.AreEqual("01020304050607", Convert.ToHexString(packet.Fragments[0].Data));
            Assert.AreEqual(2712847316u, packet.HeaderOptional.AckSequence);
            Assert.IsTrue(packet.VerifyCRC(null), "the CRC still verifies behind the proxy header");
        }
    }
}
