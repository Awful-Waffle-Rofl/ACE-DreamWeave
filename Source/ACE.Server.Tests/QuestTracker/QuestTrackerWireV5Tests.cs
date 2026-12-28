using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;

using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>Contract v5 (Docs/WebClient/quest-tracker-v5.md): the goldens in the doc are exactly what the encoders produce, and a v1 to v4 byte never changes.</summary>
    [TestClass]
    public class QuestTrackerWireV5Tests
    {
        private const uint Now = QuestTrackerWireTests.Now;

        // The window of generator 80018 (see QuestSeasonWindowsTests): 2026-12-04T05:01Z .. 2027-01-02T04:59Z.
        internal const uint WindowStart = 1796360460, WindowEnd = 1798865940;

        // The two v4 sample guides of quest-tracker-v4.md, with a season: Training Academy is seasonal with no window (kind 1), Mite Maze is seasonal with the holiday window (kind 2).
        internal const string GoldenEntriesHex = "9700000101000a000f000f7900000f00547261696e696e6741636164656d791000547261696e696e672041636164656d790f00536f63696574792047726565746572010100801000040d0033302c3030302c3030302058500d0052696e67206f66204d696768741e004f6e65206f6620323a20426c61636b20526f62652c2052656420526f62650e00506c757320352070797265616c73000146000302280000003c000000000009004d6974655f4d617a6509004d697465204d617a65000000000000000000010f00547261696e696e6741636164656d79020c49126b1484386b";
        internal const string GoldenCatalogStateHex = "0500000005000000c086fd6a44ddad69faceed68020001";
        internal const string GoldenCatalogChunkHex = "0500000006000200c086fd6a44ddad69faceed680000010002009700000101000a000f000f7900000f00547261696e696e6741636164656d791000547261696e696e672041636164656d790f00536f63696574792047726565746572010100801000040d0033302c3030302c3030302058500d0052696e67206f66204d696768741e004f6e65206f6620323a20426c61636b20526f62652c2052656420526f62650e00506c757320352070797265616c73000146000302280000003c000000000009004d6974655f4d617a6509004d697465204d617a65000000000000000000010f00547261696e696e6741636164656d79020c49126b1484386b";
        internal const string GoldenStatusHex = "0500000007000200c086fd6a44ddad69faceed680000020006c005000000000c0ad094fd6a";
        internal const string GoldenTrackerHex = "0500000000000100c086fd6a340081010000000000000a00486f6c6c7951756573741200486f6c6c79204a6f6c6c792048656c7065720000000001000000010200000e0001000a0046696e642053616e74610000";
        internal const string GoldenRequestCatalogHex = "01000000090000000000" + "44ddad69faceed68";
        internal const string GoldenRequestStatusHex = "010000000a0000000000" + "44ddad69faceed68";
        internal const ulong GoldenHash = 0x68edcefa69addd44UL;

        private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

        internal static QuestCatalogEntryView Academy() => QuestTrackerWireV3Tests.Academy() with { SeasonKind = QuestSeasonKind.Seasonal };

        internal static QuestCatalogEntryView MiteMaze()
            => QuestTrackerWireV4Tests.MiteMaze() with { SeasonKind = QuestSeasonKind.SeasonalWindow, WindowStartUnix = WindowStart, WindowEndUnix = WindowEnd };

        internal static byte[][] SampleEntries() => new[] { QuestTrackerWire.EncodeCatalogEntry(Academy(), 5), QuestTrackerWire.EncodeCatalogEntry(MiteMaze(), 5) };

        /// <summary>Record 1: Locked and OutOfSeason (flags 0xC0), not started, Once. Record 2: as in v3 and v4.</summary>
        internal static QuestStatusRecordView[] SampleRecords() => new[]
        {
            new QuestStatusRecordView(QuestStatusFlags.Locked | QuestStatusFlags.OutOfSeason, QuestKind.Once, QuestStatusGroup.NotStarted, 0),
            new QuestStatusRecordView(QuestStatusFlags.Complete | QuestStatusFlags.Cooldown, QuestKind.Daily, QuestStatusGroup.CompleteRepeatable, 1795003600),
        };

        /// <summary>A tracked, in-progress seasonal quest whose event has stopped: HasQuest (0x01) and SeasonClosed (0x80) in the quest block flags.</summary>
        internal static QuestTrackerView SampleTracker() => new QuestTrackerView(QuestBlockFlags.HasQuest | QuestBlockFlags.SeasonClosed, QuestTier.A, 0, 0, "HollyQuest", "Holly Jolly Helper", "", "",
            new[] { new QuestTrackerStepView(QuestStepState.Current, 0, 0, 0, 0, "Find Santa") }, null, 1, 0, QuestKind.Once, QuestRewardBlock.Unknown);

        [TestMethod]
        public void TheCatalogEntries_MatchTheGoldenHex()
            => Assert.AreEqual(GoldenEntriesHex, Hex(SampleEntries().SelectMany(e => e).ToArray()));

        [TestMethod]
        public void TheV5Entry_IsTheV4EntryPlusTheSeasonTail_AndTheLengthCoversIt()
        {
            var v4 = QuestTrackerWire.EncodeCatalogEntry(MiteMaze(), 4);
            var v5 = QuestTrackerWire.EncodeCatalogEntry(MiteMaze(), 5);
            var tail = new byte[] { 2 }.Concat(BitConverter.GetBytes(WindowStart)).Concat(BitConverter.GetBytes(WindowEnd)).ToArray();

            Assert.AreEqual(BinaryPrimitives.ReadUInt16LittleEndian(v4) + tail.Length, BinaryPrimitives.ReadUInt16LittleEndian(v5), "entryLength grows by exactly the tail");
            CollectionAssert.AreEqual(v4.Skip(2).Concat(tail).ToArray(), v5.Skip(2).ToArray(), "everything before the tail is the v4 body");

            var seasonal = QuestTrackerWire.EncodeCatalogEntry(Academy(), 5);
            CollectionAssert.AreEqual(QuestTrackerWire.EncodeCatalogEntry(Academy(), 4).Skip(2).Concat(new byte[] { 1 }).ToArray(), seasonal.Skip(2).ToArray(), "kind 1 is one byte");

            var none = QuestTrackerWire.EncodeCatalogEntry(QuestTrackerWireV3Tests.Academy(), 5);
            CollectionAssert.AreEqual(QuestTrackerWire.EncodeCatalogEntry(QuestTrackerWireV3Tests.Academy(), 4).Skip(2).Concat(new byte[] { 0 }).ToArray(), none.Skip(2).ToArray(), "kind 0 is one byte");
        }

        [TestMethod]
        public void AV4OrV3Entry_NeverCarriesTheSeasonTail_WhateverTheViewHolds_AndTheV4GoldensAndHashAreUntouched()
        {
            // The v4 goldens: the same entries as the v4 doc, with the season in the view. The bytes are exactly the frozen v4 golden.
            var v4 = new[] { QuestTrackerWire.EncodeCatalogEntry(Academy(), 4), QuestTrackerWire.EncodeCatalogEntry(MiteMaze(), 4) };
            Assert.AreEqual(QuestTrackerWireV4Tests.GoldenEntriesHex, Hex(v4.SelectMany(e => e).ToArray()));
            Assert.AreEqual(QuestTrackerWireV4Tests.GoldenHash, QuestTrackerWire.CatalogHash(v4));

            var v3 = new[] { QuestTrackerWire.EncodeCatalogEntry(Academy(), 3), QuestTrackerWire.EncodeCatalogEntry(MiteMaze(), 3) };
            Assert.AreEqual(QuestTrackerWireV3Tests.GoldenEntriesHex.Length, Hex(v3.SelectMany(e => e).ToArray()).Length);
            Assert.AreEqual(Hex(new[] { QuestTrackerWire.EncodeCatalogEntry(QuestTrackerWireV3Tests.Academy()), QuestTrackerWire.EncodeCatalogEntry(QuestTrackerWireV3Tests.MiteMaze()) }.SelectMany(e => e).ToArray()),
                Hex(v3.SelectMany(e => e).ToArray()), "v3: the season is invisible");
        }

        [TestMethod]
        public void TheHash_IsTheFirstEightSha256BytesOfTheV5Entries_AndMatchesTheGolden()
        {
            var entries = SampleEntries();
            Assert.AreEqual(GoldenHash, QuestTrackerWire.CatalogHash(entries));

            var digest = System.Security.Cryptography.SHA256.HashData(entries.SelectMany(e => e).ToArray());
            Assert.AreEqual(Hex(BitConverter.GetBytes(GoldenHash)), Convert.ToHexString(digest, 0, 8).ToLowerInvariant());
            CollectionAssert.AllItemsAreUnique(new[] { GoldenHash, QuestTrackerWireV4Tests.GoldenHash, QuestTrackerWireV3Tests.GoldenHash }, "v3, v4 and v5 caches never collide");
        }

        [TestMethod]
        public void TheV5Hash_ChangesWithTheSeasonOrTheWindow_TheV4AndV3HashesNever()
        {
            ulong H(QuestCatalogEntryView e, uint v) => QuestTrackerWire.CatalogHash(new[] { QuestTrackerWire.EncodeCatalogEntry(e, v) });

            var bare = QuestTrackerWireV3Tests.Academy();
            var seasonal = bare with { SeasonKind = QuestSeasonKind.Seasonal };
            var window = bare with { SeasonKind = QuestSeasonKind.SeasonalWindow, WindowStartUnix = WindowStart, WindowEndUnix = WindowEnd };
            var restamped = window with { WindowEndUnix = WindowEnd + 86400 };

            Assert.AreEqual(4, new[] { H(bare, 5), H(seasonal, 5), H(window, 5), H(restamped, 5) }.Distinct().Count(), "adding a season, adding a window and re-stamping the window each change the v5 hash");
            Assert.AreEqual(1, new[] { H(bare, 4), H(seasonal, 4), H(window, 4), H(restamped, 4) }.Distinct().Count(), "v4 does not see the season");
            Assert.AreEqual(1, new[] { H(bare, 3), H(seasonal, 3), H(window, 3), H(restamped, 3) }.Distinct().Count(), "v3 does not see the season");
        }

        [TestMethod]
        public void CatalogState_Chunk_Status_AndTracker_MatchTheGoldenHex_AndCarryVersion5()
        {
            var entries = SampleEntries();
            Assert.AreEqual(GoldenCatalogStateHex, Hex(QuestTrackerWire.EncodeCatalogState(Now, GoldenHash, 2, true, 5)));
            Assert.AreEqual(GoldenCatalogChunkHex, Hex(QuestTrackerWire.EncodeCatalogChunk(Now, GoldenHash, 0, 1, 2, entries, 0, 2, 5)));
            Assert.AreEqual(GoldenStatusHex, Hex(QuestTrackerWire.EncodeStatus(Now, GoldenHash, 2, SampleRecords(), 0, 2, 5)));
            Assert.AreEqual(GoldenTrackerHex, Hex(QuestTrackerWire.EncodeTracker(Now, SampleTracker(), 5)));

            foreach (var hex in new[] { GoldenCatalogStateHex, GoldenCatalogChunkHex, GoldenStatusHex, GoldenTrackerHex })
                Assert.IsTrue(hex.StartsWith("05000000"), "the header version is 5");
        }

        [TestMethod]
        public void Requests_MatchTheGoldenHex_AndParse_TheRequestVersionStaysOne()
        {
            Assert.IsTrue(QuestTrackerWire.TryParseRequest(Convert.FromHexString(GoldenRequestCatalogHex), out var r9));
            Assert.AreEqual(QuestTrackerOp.CatalogRequest, r9.Op);
            Assert.AreEqual(GoldenHash, r9.CatalogHash);

            Assert.IsTrue(QuestTrackerWire.TryParseRequest(Convert.FromHexString(GoldenRequestStatusHex), out var r10));
            Assert.AreEqual(QuestTrackerOp.StatusRequest, r10.Op);
            Assert.AreEqual(GoldenHash, r10.CatalogHash);
        }

        [TestMethod]
        public void TheOutOfSeasonBit_IsBit7_V5Only()
        {
            Assert.AreEqual((byte)0x80, (byte)QuestStatusFlags.OutOfSeason);

            var rec = new[] { new QuestStatusRecordView(QuestStatusFlags.OutOfSeason | QuestStatusFlags.Locked, QuestKind.Once, QuestStatusGroup.NotStarted, 0) };
            var v5 = QuestTrackerWire.EncodeStatus(Now, 1, 1, rec, 0, 1, 5);
            Assert.AreEqual((byte)0xC0, v5[12 + 13], "OutOfSeason (0x80) and Locked (0x40) in the first record's flags byte");
            Assert.AreEqual((byte)6, v5[12 + 12], "recordLength stays 6");

            Assert.ThrowsExactly<ArgumentException>(() => QuestTrackerWire.EncodeStatus(Now, 1, 1, rec, 0, 1, 4), "a v4 record can never carry bit 7");
            Assert.ThrowsExactly<ArgumentException>(() => QuestTrackerWire.EncodeStatus(Now, 1, 1, rec, 0, 1, 3));
            Assert.ThrowsExactly<ArgumentException>(() => QuestTrackerWire.EncodeStatus(Now, 1, 1, rec, 0, 1));
        }

        [TestMethod]
        public void TheSeasonClosedBit_IsBit7OfTheQuestBlock_V5Only()
        {
            Assert.AreEqual((byte)0x80, (byte)QuestBlockFlags.SeasonClosed);

            var v5 = QuestTrackerWire.EncodeTracker(Now, SampleTracker(), 5);
            Assert.AreEqual((byte)0x81, v5[12 + 2], "the quest block's first byte (after its u16 length) holds HasQuest and SeasonClosed");

            foreach (var version in new uint[] { 1, 2, 3, 4 })
                Assert.ThrowsExactly<ArgumentException>(() => QuestTrackerWire.EncodeTracker(Now, SampleTracker(), version), $"a v{version} quest block can never carry bit 7");
        }

        [TestMethod]
        public void TheSeasonTail_IsValidated()
        {
            var window = QuestTrackerWireV3Tests.Academy() with { SeasonKind = QuestSeasonKind.SeasonalWindow };

            Assert.ThrowsExactly<ArgumentException>(() => QuestTrackerWire.EncodeCatalogEntry(window, 5), "kind 2 with no window");
            Assert.ThrowsExactly<ArgumentException>(() => QuestTrackerWire.EncodeCatalogEntry(window with { WindowStartUnix = 9, WindowEndUnix = 9 }, 5), "start must be before end");
            Assert.ThrowsExactly<ArgumentException>(() => QuestTrackerWire.EncodeCatalogEntry(window with { WindowStartUnix = 0, WindowEndUnix = 9 }, 5), "start must be above 0");
            Assert.ThrowsExactly<ArgumentException>(() => QuestTrackerWire.EncodeCatalogEntry(window with { SeasonKind = (QuestSeasonKind)3, WindowStartUnix = 1, WindowEndUnix = 2 }, 5), "kind 3 is undefined");

            // Below v5 the tail is not written, so a view carrying a bad window is not an error there (the frozen encodings never read it).
            Assert.IsNotNull(QuestTrackerWire.EncodeCatalogEntry(window, 4));
        }

        [TestMethod]
        public void Negotiate_IsMinOfClientAndFive_NeverBelowOne()
        {
            Assert.AreEqual(3u, QuestTrackerWire.Negotiate(3));
            Assert.AreEqual(4u, QuestTrackerWire.Negotiate(4));
            Assert.AreEqual(5u, QuestTrackerWire.Negotiate(5));
            Assert.AreEqual(6u, QuestTrackerWire.Negotiate(6)); // v6 raised the cap (quest-tracker-v6.md)
            Assert.AreEqual(10u, QuestTrackerWire.Negotiate(uint.MaxValue)); // v7 to v10 raised it again
            Assert.AreEqual(1u, QuestTrackerWire.Negotiate(0));
            Assert.AreEqual(10u, QuestTrackerWire.MaxVersion); // v10 raised it from 9 (quest-tracker-v10.md)
        }

        private static string DocText()
        {
            for (var dir = new System.IO.DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            {
                var path = System.IO.Path.Combine(dir.FullName, "Docs", "WebClient", "quest-tracker-v5.md");

                if (System.IO.File.Exists(path))
                    return System.IO.File.ReadAllText(path);
            }

            Assert.Fail("Docs/WebClient/quest-tracker-v5.md not found by walking up from " + AppContext.BaseDirectory);
            return null;
        }

        /// <summary>The doc is what the dw-web worker builds from, so the goldens and the shared phrase strings it prints must be exactly the ones asserted here.</summary>
        [TestMethod]
        public void TheDoc_HoldsEveryGoldenHex_AndEverySharedPhraseString()
        {
            var doc = DocText();

            foreach (var hex in new[] { GoldenEntriesHex, GoldenCatalogStateHex, GoldenCatalogChunkHex, GoldenStatusHex, GoldenTrackerHex, GoldenRequestCatalogHex, GoldenRequestStatusHex, Hex(BitConverter.GetBytes(GoldenHash)) })
                StringAssert.Contains(doc, hex);

            foreach (var phrase in new[]
            {
                "Dec 4 - Jan 1", "Oct 1 - Nov 1", "Apr 1 - May 1", "Dec 31 - Feb 2",
                "Out of season - returns Dec 4", "Out of season - event not running", "Out of season - not scheduled", "Seasonal until Jan 1",
                "<Title> is a seasonal quest and is out of season (Dec 4 - Jan 1).", "<Title> is a seasonal quest and is out of season (event not running).",
                "<Title> is a seasonal quest and is out of season (not scheduled this year).",
                "out of season (Dec 4 - Jan 1)", "out of season (event not running)", "out of season (not scheduled)",
                "Not open yet: out of season (Dec 4 - Jan 1).", QuestSeason.InProgressNote,
                "1796360460", "1798865940", "1798865941",
            })
                StringAssert.Contains(doc, phrase);

            foreach (var bad in new[] { "\u2013", "\u2014" })
                Assert.IsFalse(doc.Contains(bad), "ASCII hyphens only");
        }

        // ------------------------------------------------------------------ an independent reader of the doc's layout

        internal sealed record ReadEntryV5Result(byte Flags, string Id, string Title, List<string> RequiresGuides, byte SeasonKind, uint WindowStart, uint WindowEnd);

        private static string ReadStr(byte[] b, ref int p)
        {
            var n = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(p));
            var s = Encoding.ASCII.GetString(b, p + 2, n);
            p += 2 + n;
            return s;
        }

        /// <summary>Reads the v5 entry that starts at <paramref name="offset"/>: the v3 fields, the v4 requiresGuides tail, then u8 seasonKind and (kind 2) two u32.</summary>
        internal static ReadEntryV5Result ReadEntry(byte[] b, int offset, out int next)
        {
            var len = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(offset));
            next = offset + 2 + len;
            var p = offset + 2;
            var flags = b[p];
            p += 12;
            var id = ReadStr(b, ref p);
            var title = ReadStr(b, ref p);
            ReadStr(b, ref p);
            var lineCount = b[p + 6];
            p += 7;

            for (var i = 0; i < lineCount; i++)
                ReadStr(b, ref p);

            var count = b[p++];
            var requires = new List<string>();

            for (var i = 0; i < count; i++)
                requires.Add(ReadStr(b, ref p));

            var kind = b[p++];
            uint start = 0, end = 0;

            if (kind == 2)
            {
                start = BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(p));
                end = BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(p + 4));
                p += 8;
            }

            Assert.AreEqual(next, p, "the entry length covers exactly the fields and both tails");
            return new ReadEntryV5Result(flags, id, title, requires, kind, start, end);
        }

        internal sealed record ReadChunkV5Result(uint Version, ulong Hash, int Index, int Count, int Total, List<ReadEntryV5Result> Entries, List<byte[]> Raw);

        /// <summary>The header and body of a v5 CatalogChunk (the v3 chunk layout; every entry carries both tails).</summary>
        internal static ReadChunkV5Result ReadChunk(byte[] b)
        {
            Assert.AreEqual((byte)QuestTrackerKind.CatalogChunk, b[4]);
            var count = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(6));
            var hash = BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(12));
            var index = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(20));
            var chunks = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(22));
            var total = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(24));
            var p = 26;
            var entries = new List<ReadEntryV5Result>();
            var raw = new List<byte[]>();

            for (var i = 0; i < count; i++)
            {
                var start = p;
                entries.Add(ReadEntry(b, p, out p));
                raw.Add(b.AsSpan(start, p - start).ToArray());
            }

            Assert.AreEqual(b.Length, p, "no bytes after the last entry");
            return new ReadChunkV5Result(BinaryPrimitives.ReadUInt32LittleEndian(b), hash, index, chunks, total, entries, raw);
        }

        [TestMethod]
        public void TheIndependentReader_ReadsTheGoldenChunk()
        {
            var chunk = ReadChunk(Convert.FromHexString(GoldenCatalogChunkHex));

            Assert.AreEqual(5u, chunk.Version);
            Assert.AreEqual(GoldenHash, chunk.Hash);
            Assert.AreEqual(2, chunk.Entries.Count);

            Assert.AreEqual("TrainingAcademy", chunk.Entries[0].Id);
            Assert.AreEqual((byte)1, chunk.Entries[0].SeasonKind);
            Assert.AreEqual(0u, chunk.Entries[0].WindowStart);

            Assert.AreEqual("Mite_Maze", chunk.Entries[1].Id);
            CollectionAssert.AreEqual(new[] { "TrainingAcademy" }, chunk.Entries[1].RequiresGuides);
            Assert.AreEqual((byte)2, chunk.Entries[1].SeasonKind);
            Assert.AreEqual(WindowStart, chunk.Entries[1].WindowStart);
            Assert.AreEqual(WindowEnd, chunk.Entries[1].WindowEnd);
        }
    }
}
