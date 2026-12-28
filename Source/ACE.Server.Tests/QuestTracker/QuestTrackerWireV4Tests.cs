using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;

using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>Contract v4 (Docs/WebClient/quest-tracker-v4.md): the goldens in the doc are exactly what the encoders produce, and a v3 entry or record never changes.</summary>
    [TestClass]
    public class QuestTrackerWireV4Tests
    {
        private const uint Now = QuestTrackerWireTests.Now;

        // The two v3 sample guides of quest-tracker-v3.md, except that Mite Maze now names Training Academy as its prerequisite guide.
        internal const string GoldenEntriesHex = "9600000101000a000f000f7900000f00547261696e696e6741636164656d791000547261696e696e672041636164656d790f00536f63696574792047726565746572010100801000040d0033302c3030302c3030302058500d0052696e67206f66204d696768741e004f6e65206f6620323a20426c61636b20526f62652c2052656420526f62650e00506c757320352070797265616c73003d000302280000003c000000000009004d6974655f4d617a6509004d697465204d617a65000000000000000000010f00547261696e696e6741636164656d79";
        internal const string GoldenCatalogStateHex = "0400000005000000c086fd6a5341c8a83a20f5d2020001";
        internal const string GoldenCatalogChunkHex = "0400000006000200c086fd6a5341c8a83a20f5d20000010002009600000101000a000f000f7900000f00547261696e696e6741636164656d791000547261696e696e672041636164656d790f00536f63696574792047726565746572010100801000040d0033302c3030302c3030302058500d0052696e67206f66204d696768741e004f6e65206f6620323a20426c61636b20526f62652c2052656420526f62650e00506c757320352070797265616c73003d000302280000003c000000000009004d6974655f4d617a6509004d697465204d617a65000000000000000000010f00547261696e696e6741636164656d79";
        internal const string GoldenStatusHex = "0400000007000200c086fd6a5341c8a83a20f5d200000200064005000000000c0ad094fd6a";
        internal const string GoldenRequestCatalogHex = "010000000900000000005341c8a83a20f5d2";
        internal const string GoldenRequestStatusHex = "010000000a00000000005341c8a83a20f5d2";
        internal const ulong GoldenHash = 0xd2f5203aa8c84153UL;

        private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

        internal static QuestCatalogEntryView Academy() => QuestTrackerWireV3Tests.Academy();

        internal static QuestCatalogEntryView MiteMaze() => QuestTrackerWireV3Tests.MiteMaze() with { RequiresGuides = new[] { "TrainingAcademy" } };

        internal static byte[][] SampleEntries() => new[] { QuestTrackerWire.EncodeCatalogEntry(Academy(), 4), QuestTrackerWire.EncodeCatalogEntry(MiteMaze(), 4) };

        /// <summary>Record 1: Locked, not started, Once, Not started (kindGroup 0x05). Record 2: as in the v3 sample (Complete and Cooldown, Daily, Complete repeatable).</summary>
        internal static QuestStatusRecordView[] SampleRecords() => new[]
        {
            new QuestStatusRecordView(QuestStatusFlags.Locked, QuestKind.Once, QuestStatusGroup.NotStarted, 0),
            new QuestStatusRecordView(QuestStatusFlags.Complete | QuestStatusFlags.Cooldown, QuestKind.Daily, QuestStatusGroup.CompleteRepeatable, 1795003600),
        };

        [TestMethod]
        public void TheCatalogEntries_MatchTheGoldenHex()
            => Assert.AreEqual(GoldenEntriesHex, Hex(SampleEntries().SelectMany(e => e).ToArray()));

        [TestMethod]
        public void TheV4Entry_IsTheV3EntryPlusTheTail_AndTheLengthCoversIt()
        {
            var v3 = QuestTrackerWire.EncodeCatalogEntry(MiteMaze(), 3);
            var v4 = QuestTrackerWire.EncodeCatalogEntry(MiteMaze(), 4);
            var tail = new byte[] { 1, 15, 0 }.Concat(Encoding.ASCII.GetBytes("TrainingAcademy")).ToArray();

            Assert.AreEqual(BinaryPrimitives.ReadUInt16LittleEndian(v3) + tail.Length, BinaryPrimitives.ReadUInt16LittleEndian(v4), "entryLength grows by exactly the tail");
            CollectionAssert.AreEqual(v3.Skip(2).Concat(tail).ToArray(), v4.Skip(2).ToArray(), "everything before the tail is the v3 body");

            var none = QuestTrackerWire.EncodeCatalogEntry(Academy(), 4);
            Assert.AreEqual(0, none[^1], "no requiresGuides is a count of 0");
            CollectionAssert.AreEqual(QuestTrackerWire.EncodeCatalogEntry(Academy(), 3).Skip(2).Concat(new byte[] { 0 }).ToArray(), none.Skip(2).ToArray());
        }

        [TestMethod]
        public void AV3Entry_NeverCarriesTheTail_WhateverTheViewHolds()
        {
            // The same bytes as the frozen v3 golden even though Mite Maze names a prerequisite guide.
            Assert.AreEqual(QuestTrackerWireV3Tests.GoldenEntriesHex,
                Hex(new[] { QuestTrackerWire.EncodeCatalogEntry(Academy()), QuestTrackerWire.EncodeCatalogEntry(MiteMaze()) }.SelectMany(e => e).ToArray()));
            Assert.AreEqual(QuestTrackerWireV3Tests.GoldenEntriesHex,
                Hex(new[] { QuestTrackerWire.EncodeCatalogEntry(Academy(), 3), QuestTrackerWire.EncodeCatalogEntry(MiteMaze(), 3) }.SelectMany(e => e).ToArray()));
            Assert.AreEqual(QuestTrackerWireV3Tests.GoldenHash, QuestTrackerWire.CatalogHash(new[] { QuestTrackerWire.EncodeCatalogEntry(Academy()), QuestTrackerWire.EncodeCatalogEntry(MiteMaze()) }));
        }

        [TestMethod]
        public void TheHash_IsTheFirstEightSha256BytesOfTheV4Entries_AndMatchesTheGolden()
        {
            var entries = SampleEntries();
            Assert.AreEqual(GoldenHash, QuestTrackerWire.CatalogHash(entries));

            var digest = System.Security.Cryptography.SHA256.HashData(entries.SelectMany(e => e).ToArray());
            Assert.AreEqual(Hex(BitConverter.GetBytes(GoldenHash)), Convert.ToHexString(digest, 0, 8).ToLowerInvariant());
            Assert.AreNotEqual(QuestTrackerWireV3Tests.GoldenHash, GoldenHash, "v3 and v4 caches never collide");
        }

        [TestMethod]
        public void TheV4Hash_ChangesWithAnyRequiresGuides_TheV3HashNever()
        {
            ulong H(QuestCatalogEntryView e, uint v) => QuestTrackerWire.CatalogHash(new[] { QuestTrackerWire.EncodeCatalogEntry(e, v) });

            var bare = Academy();
            var one = Academy() with { RequiresGuides = new[] { "A" } };
            var other = Academy() with { RequiresGuides = new[] { "B" } };
            var two = Academy() with { RequiresGuides = new[] { "A", "B" } };
            var swapped = Academy() with { RequiresGuides = new[] { "B", "A" } };

            Assert.AreEqual(5, new[] { H(bare, 4), H(one, 4), H(other, 4), H(two, 4), H(swapped, 4) }.Distinct().Count(), "adding, editing and reordering a link each change the v4 hash");
            Assert.AreEqual(1, new[] { H(bare, 3), H(one, 3), H(other, 3), H(two, 3), H(swapped, 3) }.Distinct().Count(), "v3 does not see requiresGuides");
        }

        [TestMethod]
        public void CatalogState_Chunk_AndStatus_MatchTheGoldenHex_AndCarryVersion4()
        {
            var entries = SampleEntries();
            Assert.AreEqual(GoldenCatalogStateHex, Hex(QuestTrackerWire.EncodeCatalogState(Now, GoldenHash, 2, true, 4)));
            Assert.AreEqual(GoldenCatalogChunkHex, Hex(QuestTrackerWire.EncodeCatalogChunk(Now, GoldenHash, 0, 1, 2, entries, 0, 2, 4)));
            Assert.AreEqual(GoldenStatusHex, Hex(QuestTrackerWire.EncodeStatus(Now, GoldenHash, 2, SampleRecords(), 0, 2, 4)));

            foreach (var hex in new[] { GoldenCatalogStateHex, GoldenCatalogChunkHex, GoldenStatusHex })
                Assert.IsTrue(hex.StartsWith("04000000"), "the header version is 4");
        }

        [TestMethod]
        public void Requests_MatchTheGoldenHex_AndParse_TheRequestVersionStaysOne()
        {
            Assert.AreEqual("01000000", GoldenRequestCatalogHex.Substring(0, 8));
            Assert.IsTrue(QuestTrackerWire.TryParseRequest(Convert.FromHexString(GoldenRequestCatalogHex), out var r9));
            Assert.AreEqual(QuestTrackerOp.CatalogRequest, r9.Op);
            Assert.AreEqual(GoldenHash, r9.CatalogHash);

            Assert.IsTrue(QuestTrackerWire.TryParseRequest(Convert.FromHexString(GoldenRequestStatusHex), out var r10));
            Assert.AreEqual(QuestTrackerOp.StatusRequest, r10.Op);
            Assert.AreEqual(GoldenHash, r10.CatalogHash);
        }

        [TestMethod]
        public void TheLockedBit_IsBit6_V4Only()
        {
            Assert.AreEqual((byte)0x40, (byte)QuestStatusFlags.Locked);

            var rec = new[] { new QuestStatusRecordView(QuestStatusFlags.Locked | QuestStatusFlags.Eligible, QuestKind.Once, QuestStatusGroup.NotStarted, 0) };
            var v4 = QuestTrackerWire.EncodeStatus(Now, 1, 1, rec, 0, 1, 4);
            Assert.AreEqual((byte)0x50, v4[12 + 13], "Locked (0x40) and Eligible (0x10) in the first record's flags byte");
            Assert.AreEqual((byte)6, v4[12 + 12], "recordLength stays 6");

            Assert.ThrowsExactly<ArgumentException>(() => QuestTrackerWire.EncodeStatus(Now, 1, 1, rec, 0, 1, 3), "a v3 record can never carry bit 6");
            Assert.ThrowsExactly<ArgumentException>(() => QuestTrackerWire.EncodeStatus(Now, 1, 1, rec, 0, 1));
            Assert.ThrowsExactly<ArgumentException>(() => QuestTrackerWire.EncodeStatus(Now, 1, 1, new[] { new QuestStatusRecordView((QuestStatusFlags)0x80, 0, 0, 0) }, 0, 1, 4), "bit 7 is still undefined");
        }

        [TestMethod]
        public void TheTail_HoldsAtMostFourIds_EachAtMost48Bytes()
        {
            var many = Academy() with { RequiresGuides = new[] { "a", new string('b', 80), "c", "d", "e", "f" } };
            var bytes = QuestTrackerWire.EncodeCatalogEntry(many, 4);
            var e = ReadEntry(bytes, 0, out var next);

            Assert.AreEqual(bytes.Length, next);
            Assert.AreEqual(4, e.RequiresGuides.Count, "at most 4 ids");
            CollectionAssert.AreEqual(new[] { "a", new string('b', 48), "c", "d" }, e.RequiresGuides, "ids cut at 48 bytes, file order kept");
        }

        [TestMethod]
        public void Negotiate_StillAnswersAV4ClientInV4_TheCapMovedToFiveWithV5()
        {
            Assert.AreEqual(3u, QuestTrackerWire.Negotiate(3));
            Assert.AreEqual(4u, QuestTrackerWire.Negotiate(4), "a v4 client is still answered in v4");
            Assert.AreEqual(1u, QuestTrackerWire.Negotiate(0));
            Assert.AreEqual(10u, QuestTrackerWire.MaxVersion, "v10 raised the cap (quest-tracker-v10.md)");
        }

        // ------------------------------------------------------------------ an independent reader of the doc's layout

        internal sealed record ReadEntryV4Result(byte Flags, string Id, string Title, byte RewardStatus, List<string> Lines, List<string> RequiresGuides);

        private static string ReadStr(byte[] b, ref int p)
        {
            var n = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(p));
            var s = Encoding.ASCII.GetString(b, p + 2, n);
            p += 2 + n;
            return s;
        }

        /// <summary>Reads the v4 entry that starts at <paramref name="offset"/>: the v3 fields, then u8 count and that many strings.</summary>
        internal static ReadEntryV4Result ReadEntry(byte[] b, int offset, out int next)
        {
            var len = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(offset));
            next = offset + 2 + len;
            var p = offset + 2;
            var flags = b[p];
            p += 12;
            var id = ReadStr(b, ref p);
            var title = ReadStr(b, ref p);
            ReadStr(b, ref p);
            var status = b[p];
            var n = b[p + 6];
            p += 7;
            var lines = new List<string>();

            for (var i = 0; i < n; i++)
                lines.Add(ReadStr(b, ref p));

            var count = b[p++];
            var requires = new List<string>();

            for (var i = 0; i < count; i++)
                requires.Add(ReadStr(b, ref p));

            Assert.AreEqual(next, p, "the entry length covers exactly the fields and the tail");
            return new ReadEntryV4Result(flags, id, title, status, lines, requires);
        }
    
        internal sealed record ReadChunkV4Result(uint Version, ulong Hash, int Index, int Count, int Total, List<ReadEntryV4Result> Entries, List<byte[]> Raw);

        /// <summary>The header and body of a v4 CatalogChunk (the v3 chunk layout; every entry carries its tail).</summary>
        internal static ReadChunkV4Result ReadChunk(byte[] b)
        {
            Assert.AreEqual((byte)QuestTrackerKind.CatalogChunk, b[4]);
            var count = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(6));
            var hash = BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(12));
            var index = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(20));
            var chunks = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(22));
            var total = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(24));
            var p = 26;
            var entries = new List<ReadEntryV4Result>();
            var raw = new List<byte[]>();

            for (var i = 0; i < count; i++)
            {
                var start = p;
                entries.Add(ReadEntry(b, p, out p));
                raw.Add(b.AsSpan(start, p - start).ToArray());
            }

            Assert.AreEqual(b.Length, p, "no bytes after the last entry");
            return new ReadChunkV4Result(BinaryPrimitives.ReadUInt32LittleEndian(b), hash, index, chunks, total, entries, raw);
        }
    }
}
