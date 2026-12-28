using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;

using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>Contract v3 (Docs/WebClient/quest-tracker-v3.md): the goldens in the doc are exactly what the encoders produce.</summary>
    [TestClass]
    public class QuestTrackerWireV3Tests
    {
        private const uint Now = QuestTrackerWireTests.Now;

        internal const string GoldenEntriesHex = "9500000101000a000f000f7900000f00547261696e696e6741636164656d791000547261696e696e672041636164656d790f00536f63696574792047726565746572010100801000040d0033302c3030302c3030302058500d0052696e67206f66204d696768741e004f6e65206f6620323a20426c61636b20526f62652c2052656420526f62650e00506c757320352070797265616c732b000302280000003c000000000009004d6974655f4d617a6509004d697465204d617a65000000000000000000";
        internal const string GoldenCatalogStateHex = "0300000005000000c086fd6a8d3c0b9c4ca092b4020001";
        internal const string GoldenCatalogChunkHex = "0300000006000200c086fd6a8d3c0b9c4ca092b40000010002009500000101000a000f000f7900000f00547261696e696e6741636164656d791000547261696e696e672041636164656d790f00536f63696574792047726565746572010100801000040d0033302c3030302c3030302058500d0052696e67206f66204d696768741e004f6e65206f6620323a20426c61636b20526f62652c2052656420526f62650e00506c757320352070797265616c732b000302280000003c000000000009004d6974655f4d617a6509004d697465204d617a65000000000000000000";
        internal const string GoldenStatusHex = "0300000007000200c086fd6a8d3c0b9c4ca092b400000200060301000000000c0ad094fd6a";
        internal const string GoldenRequestCatalogHex = "010000000900000000008d3c0b9c4ca092b4";
        internal const string GoldenRequestCatalogNoneHex = "01000000090000000000";
        internal const string GoldenRequestStatusHex = "010000000a00000000008d3c0b9c4ca092b4";
        internal const ulong GoldenHash = 0xb492a04c9c0b3c8dUL;

        private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

        internal static QuestCatalogEntryView Academy() => new QuestCatalogEntryView(0, QuestTier.A, 1, 10, 15, 30991, "TrainingAcademy", "Training Academy", "Society Greeter",
            new QuestRewardBlock(QuestRewardStatus.Derived, QuestRewardFlags.Random,
                new[] { "30,000,000 XP", "Ring of Might", "One of 2: Black Robe, Red Robe", "Plus 5 pyreals" }, 0x00108000));

        internal static QuestCatalogEntryView MiteMaze() => new QuestCatalogEntryView(QuestCatalogFlags.Exclusive | QuestCatalogFlags.HasCooldown, QuestTier.B, 40, 0, 60, 0,
            "Mite_Maze", "Mite Maze", "", new QuestRewardBlock(QuestRewardStatus.Pending, 0, Array.Empty<string>()));

        internal static byte[][] SampleEntries() => new[] { QuestTrackerWire.EncodeCatalogEntry(Academy()), QuestTrackerWire.EncodeCatalogEntry(MiteMaze()) };

        internal static QuestStatusRecordView[] SampleRecords() => new[]
        {
            new QuestStatusRecordView(QuestStatusFlags.Primary | QuestStatusFlags.Started, QuestKind.Once, QuestStatusGroup.InProgress, 0),
            new QuestStatusRecordView(QuestStatusFlags.Complete | QuestStatusFlags.Cooldown, QuestKind.Daily, QuestStatusGroup.CompleteRepeatable, 1795003600),
        };

        [TestMethod]
        public void TheCatalogEntries_MatchTheGoldenHex()
            => Assert.AreEqual(GoldenEntriesHex, Hex(SampleEntries().SelectMany(e => e).ToArray()));

        [TestMethod]
        public void TheCatalogHash_IsTheFirstEightSha256BytesOfTheEntries_AndMatchesTheGolden()
        {
            var entries = SampleEntries();
            Assert.AreEqual(GoldenHash, QuestTrackerWire.CatalogHash(entries));

            var digest = System.Security.Cryptography.SHA256.HashData(entries.SelectMany(e => e).ToArray());
            Assert.AreEqual("8d3c0b9c4ca092b4", Convert.ToHexString(digest, 0, 8).ToLowerInvariant(), "the doc's digest bytes");
            Assert.AreEqual("e3b0c44298fc1c14", Hex(BitConverter.GetBytes(QuestTrackerWire.CatalogHash(Array.Empty<byte[]>()))), "the empty catalog");
        }

        [TestMethod]
        public void TheHash_ChangesWithAnySingleByteOfAnyEntry_RewardsIncluded()
        {
            var baseline = QuestTrackerWire.CatalogHash(SampleEntries());

            var pendingToDerived = new[] { SampleEntries()[0], QuestTrackerWire.EncodeCatalogEntry(MiteMaze() with { Reward = new QuestRewardBlock(QuestRewardStatus.Derived, 0, new[] { "1 XP" }, 0x100000) }) };
            Assert.AreNotEqual(baseline, QuestTrackerWire.CatalogHash(pendingToDerived), "a reward finishing");

            var otherCategories = new[] { QuestTrackerWire.EncodeCatalogEntry(Academy() with { Reward = Academy().Reward with { Categories = 0x00108001 } }), SampleEntries()[1] };
            Assert.AreNotEqual(baseline, QuestTrackerWire.CatalogHash(otherCategories), "a category bit");

            var otherLine = new[] { QuestTrackerWire.EncodeCatalogEntry(Academy() with { Reward = Academy().Reward with { Lines = new[] { "30,000,000 XP", "Ring of Might", "One of 2: Black Robe, Red Robe", "Plus 6 pyreals" } } }), SampleEntries()[1] };
            Assert.AreNotEqual(baseline, QuestTrackerWire.CatalogHash(otherLine), "the fourth line");

            Assert.AreNotEqual(baseline, QuestTrackerWire.CatalogHash(SampleEntries().Reverse().ToArray()), "the order");
            Assert.AreNotEqual(baseline, QuestTrackerWire.CatalogHash(SampleEntries().Take(1).ToArray()), "a removed guide");
        }

        [TestMethod]
        public void CatalogState_MatchesTheGoldenHex()
            => Assert.AreEqual(GoldenCatalogStateHex, Hex(QuestTrackerWire.EncodeCatalogState(Now, GoldenHash, 2, true)));

        [TestMethod]
        public void CatalogChunk_MatchesTheGoldenHex()
        {
            var entries = SampleEntries();
            Assert.AreEqual(GoldenCatalogChunkHex, Hex(QuestTrackerWire.EncodeCatalogChunk(Now, GoldenHash, 0, 1, 2, entries, 0, 2)));
        }

        [TestMethod]
        public void Status_MatchesTheGoldenHex()
            => Assert.AreEqual(GoldenStatusHex, Hex(QuestTrackerWire.EncodeStatus(Now, GoldenHash, 2, SampleRecords(), 0, 2)));

        [TestMethod]
        public void Requests_MatchTheGoldenHex_AndParse()
        {
            Assert.IsTrue(QuestTrackerWire.TryParseRequest(Convert.FromHexString(GoldenRequestCatalogHex), out var r9));
            Assert.AreEqual(QuestTrackerOp.CatalogRequest, r9.Op);
            Assert.AreEqual(GoldenHash, r9.CatalogHash);
            Assert.AreEqual("", r9.QuestId);

            Assert.IsTrue(QuestTrackerWire.TryParseRequest(Convert.FromHexString(GoldenRequestCatalogNoneHex), out var none));
            Assert.AreEqual(QuestTrackerOp.CatalogRequest, none.Op);
            Assert.AreEqual(0UL, none.CatalogHash, "no tail: nothing held");

            Assert.IsTrue(QuestTrackerWire.TryParseRequest(Convert.FromHexString(GoldenRequestStatusHex), out var r10));
            Assert.AreEqual(QuestTrackerOp.StatusRequest, r10.Op);
            Assert.AreEqual(GoldenHash, r10.CatalogHash);

            var short7 = Convert.FromHexString(GoldenRequestStatusHex).Take(10 + 7).ToArray();
            Assert.IsTrue(QuestTrackerWire.TryParseRequest(short7, out var shortReq));
            Assert.AreEqual(0UL, shortReq.CatalogHash, "a short tail reads as nothing held");

            // The v2 ops are unchanged: a v2 List has no hash, and op 13 is rejected.
            Assert.IsTrue(QuestTrackerWire.TryParseRequest(Convert.FromHexString(QuestTrackerWireV2Tests.GoldenV2RequestListHex), out var list));
            Assert.AreEqual(QuestTrackerOp.List, list.Op);
            Assert.AreEqual(0UL, list.CatalogHash);
            var op13 = Convert.FromHexString(GoldenRequestCatalogNoneHex);
            op13[4] = 13;
            Assert.IsFalse(QuestTrackerWire.TryParseRequest(op13, out _));
        }

        [TestMethod]
        public void TheV3Messages_RefuseAnOlderVersion()
        {
            Assert.ThrowsExactly<ArgumentException>(() => QuestTrackerWire.EncodeCatalogState(Now, 1, 0, false, 2));
            Assert.ThrowsExactly<ArgumentException>(() => QuestTrackerWire.EncodeCatalogChunk(Now, 1, 0, 1, 0, Array.Empty<byte[]>(), 0, 0, 2));
            Assert.ThrowsExactly<ArgumentException>(() => QuestTrackerWire.EncodeStatus(Now, 1, 0, Array.Empty<QuestStatusRecordView>(), 0, 0, 1));
        }

        [TestMethod]
        public void TheEntry_CapsTheFourLines_TheStringsAndRefusesUndefinedBits()
        {
            var many = new QuestRewardBlock(QuestRewardStatus.Derived, 0, Enumerable.Range(1, 6).Select(i => new string((char)('a' + i), 100)).ToArray(), 1);
            var bytes = QuestTrackerWire.EncodeCatalogEntry(Academy() with { Reward = many, GiverName = new string('g', 200), Title = new string('t', 200) });
            var e = ReadEntry(bytes, 0, out _);
            Assert.AreEqual(4, e.Lines.Count, "at most 4 lines");
            Assert.IsTrue(e.Lines.All(l => l.Length == 64), "each line at most 64 bytes");
            Assert.AreEqual(64, e.GiverName.Length);
            Assert.AreEqual(64, e.Title.Length);

            Assert.ThrowsExactly<ArgumentException>(() => QuestTrackerWire.EncodeCatalogEntry(Academy() with { Flags = (QuestCatalogFlags)8 }));
            Assert.ThrowsExactly<ArgumentException>(() => QuestTrackerWire.EncodeCatalogEntry(Academy() with { Tier = QuestTier.None }));
            Assert.ThrowsExactly<ArgumentException>(() => QuestTrackerWire.EncodeStatus(Now, 1, 1, new[] { new QuestStatusRecordView((QuestStatusFlags)64, 0, 0, 0) }, 0, 1));
        }

        [TestMethod]
        public void TheChunkPlan_IsGreedy_InOrder_AndNeverPassesTheLimit()
        {
            // 100 entries of 700 bytes with a 4,000 byte limit: 12 header + 14 fixed, then five entries per chunk.
            var entries = Enumerable.Range(0, 100).Select(_ => new byte[700]).ToArray();
            var plan = QuestTrackerWire.PlanChunks(entries, 4000);

            Assert.AreEqual(20, plan.Count);
            Assert.IsTrue(plan.All(c => c.Count == 5));
            Assert.AreEqual(0, plan[0].Start);
            Assert.AreEqual(5, plan[1].Start);

            foreach (var c in plan)
                Assert.IsTrue(QuestTrackerWire.EncodeCatalogChunk(Now, 1, 0, 1, 100, entries, c.Start, c.Count).Length <= 4000);

            var one = QuestTrackerWire.PlanChunks(new[] { new byte[5000] }, 4000);
            Assert.AreEqual(1, one.Count, "an entry too big for a chunk still goes out, alone");

            var empty = QuestTrackerWire.PlanChunks(Array.Empty<byte[]>());
            Assert.AreEqual(1, empty.Count);
            Assert.AreEqual(0, empty[0].Count);

            Assert.AreEqual(17920, QuestTrackerWire.MaxChunkBytes, "40 fragments of 448 bytes");
        }

        // ------------------------------------------------------------------ an independent reader of the doc's layout

        internal sealed record ReadEntryResult(byte Flags, byte Tier, ushort LevelMin, ushort LevelRec, ushort LevelMax, uint GiverWcid, string Id, string Title, string GiverName,
            byte RewardStatus, byte RewardFlags, uint Categories, List<string> Lines);

        private static string ReadStr(byte[] b, ref int p)
        {
            var n = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(p));
            var s = Encoding.UTF8.GetString(b, p + 2, n);
            p += 2 + n;
            return s;
        }

        /// <summary>Reads the entry that starts at <paramref name="offset"/> (its u16 length first); <paramref name="next"/> is where the next entry starts.</summary>
        internal static ReadEntryResult ReadEntry(byte[] b, int offset, out int next)
        {
            var len = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(offset));
            next = offset + 2 + len;
            var p = offset + 2;
            var flags = b[p];
            var tier = b[p + 1];
            var min = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(p + 2));
            var rec = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(p + 4));
            var max = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(p + 6));
            var wcid = BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(p + 8));
            p += 12;
            var id = ReadStr(b, ref p);
            var title = ReadStr(b, ref p);
            var giver = ReadStr(b, ref p);
            var status = b[p];
            var rflags = b[p + 1];
            var cats = BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(p + 2));
            var lines = new List<string>();
            var n = b[p + 6];
            p += 7;

            for (var i = 0; i < n; i++)
                lines.Add(ReadStr(b, ref p));

            Assert.AreEqual(next, p, "the entry length covers exactly the fields");
            return new ReadEntryResult(flags, tier, min, rec, max, wcid, id, title, giver, status, rflags, cats, lines);
        }

        /// <summary>The header and body of a CatalogChunk message, read from the doc's layout.</summary>
        internal sealed record ReadChunkResult(uint Version, ulong Hash, int Index, int Count, int Total, List<ReadEntryResult> Entries, List<byte[]> Raw);

        internal static ReadChunkResult ReadChunk(byte[] b)
        {
            Assert.AreEqual((byte)QuestTrackerKind.CatalogChunk, b[4]);
            var count = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(6));
            var hash = BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(12));
            var index = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(20));
            var chunks = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(22));
            var total = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(24));
            var p = 26;
            var entries = new List<ReadEntryResult>();
            var raw = new List<byte[]>();

            for (var i = 0; i < count; i++)
            {
                var start = p;
                entries.Add(ReadEntry(b, p, out p));
                raw.Add(b.AsSpan(start, p - start).ToArray());
            }

            Assert.AreEqual(b.Length, p, "no bytes after the last entry");
            return new ReadChunkResult(BinaryPrimitives.ReadUInt32LittleEndian(b), hash, index, chunks, total, entries, raw);
        }

        internal sealed record ReadStatusResult(uint Version, ulong Hash, int FirstIndex, int Total, List<(byte Flags, byte KindGroup, uint AvailableAt)> Records);

        internal static ReadStatusResult ReadStatus(byte[] b)
        {
            Assert.AreEqual((byte)QuestTrackerKind.Status, b[4]);
            var count = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(6));
            var hash = BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(12));
            var first = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(20));
            var total = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(22));
            var len = b[24];
            var records = new List<(byte, byte, uint)>();

            for (var i = 0; i < count; i++)
            {
                var p = 25 + i * len;
                records.Add((b[p], b[p + 1], BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(p + 2))));
            }

            Assert.AreEqual(25 + count * len, b.Length);
            return new ReadStatusResult(BinaryPrimitives.ReadUInt32LittleEndian(b), hash, first, total, records);
        }

        [TestMethod]
        public void TheIndependentReader_ReadsTheGoldenChunk()
        {
            var chunk = ReadChunk(Convert.FromHexString(GoldenCatalogChunkHex));
            Assert.AreEqual(3u, chunk.Version);
            Assert.AreEqual(GoldenHash, chunk.Hash);
            Assert.AreEqual(2, chunk.Entries.Count);
            Assert.AreEqual("TrainingAcademy", chunk.Entries[0].Id);
            Assert.AreEqual(0x00108000u, chunk.Entries[0].Categories);
            CollectionAssert.AreEqual(new[] { "30,000,000 XP", "Ring of Might", "One of 2: Black Robe, Red Robe", "Plus 5 pyreals" }, chunk.Entries[0].Lines);
            Assert.AreEqual("Mite_Maze", chunk.Entries[1].Id);
            Assert.AreEqual((byte)0, chunk.Entries[1].RewardStatus);
            Assert.AreEqual(GoldenHash, QuestTrackerWire.CatalogHash(chunk.Raw), "the hash of the entries a client received is the hash in the chunk");
        }
    }
}
