using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

using ACE.Server.Managers;
using ACE.Server.Network;
using ACE.Server.Network.GameMessages;
using ACE.Server.QuestStatus;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WebQuestStatus;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestStatus
{
    /// <summary>Test-side v1 decoder: the reference reader the web client's parser must agree with.</summary>
    internal static class QuestStatusTestDecoder
    {
        internal sealed class Result
        {
            public string Error;
            public uint Version;
            public byte Kind;
            public byte Reserved;
            public ushort Count;
            public uint ServerNow;
            public List<QuestStatusEntry> Entries = new List<QuestStatusEntry>();
        }

        internal static Result Decode(byte[] b)
        {
            var r = new Result();
            if (b.Length < 12) { r.Error = "short header"; return r; }

            r.Version = BitConverter.ToUInt32(b, 0);
            if (r.Version != 1) { r.Error = "unsupported version"; return r; }

            r.Kind = b[4];
            r.Reserved = b[5];
            r.Count = BitConverter.ToUInt16(b, 6);
            r.ServerNow = BitConverter.ToUInt32(b, 8);

            var p = 12;
            for (var i = 0; i < r.Count; i++)
            {
                if (p + 2 > b.Length) { r.Error = "short entry length"; return r; }
                int len = BitConverter.ToUInt16(b, p);
                p += 2;
                if (len < 6 || p + len > b.Length) { r.Error = "bad entry length"; return r; }

                var end = p + len;
                var e = new QuestStatusEntry { Guid = BitConverter.ToUInt32(b, p), Status = (QuestMarker)b[p + 4] };
                var flags = b[p + 5];
                var q = p + 6;

                if ((flags & QuestStatusWire.FlagFlip) != 0)
                {
                    e.FlipAtUnix = BitConverter.ToUInt32(b, q);
                    e.FlipStatus = (QuestMarker)b[q + 4];
                    q += 5;
                }

                if ((flags & QuestStatusWire.FlagText) != 0)
                {
                    int tl = BitConverter.ToUInt16(b, q);
                    e.Title = Encoding.UTF8.GetString(b, q + 2, tl);
                    q += 2 + tl;
                    int hl = BitConverter.ToUInt16(b, q);
                    e.Hint = Encoding.UTF8.GetString(b, q + 2, hl);
                    q += 2 + hl;
                }

                // Skip to the end of the entry whatever was left (forward compatibility).
                p = end;
                r.Entries.Add(e);
            }

            return r;
        }
    }

    [TestClass]
    public class QuestStatusWireTests
    {
        internal const uint Now = 1795000000;

        internal const string GoldenSnapshotHex =
            "0100000000000300c086fd6a06000100005001000b000200005002011889fd6a033500030000500303d094fd6a010e0053c3a9616e6365204b656570657218004272696e67203130204f6273696469616e20486561727473";

        internal const string GoldenDeltaRemoveHex = "0100000001000100c086fd6a0600020000500000";

        internal const string GoldenDisabledHex = "0100000002000000c086fd6a";

        // Deliberately out of guid order: the encoder sorts.
        internal static List<QuestStatusEntry> GoldenSnapshotEntries() => new List<QuestStatusEntry>
        {
            new QuestStatusEntry
            {
                Guid = 0x50000003, Status = QuestMarker.TurnIn,
                FlipAtUnix = Now + 3600, FlipStatus = QuestMarker.Available,
                Title = "Séance Keeper", Hint = "Bring 10 Obsidian Hearts",
            },
            new QuestStatusEntry { Guid = 0x50000001, Status = QuestMarker.Available },
            new QuestStatusEntry
            {
                Guid = 0x50000002, Status = QuestMarker.InProgress,
                FlipAtUnix = Now + 600, FlipStatus = QuestMarker.TurnIn,
            },
        };

        private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

        [TestMethod]
        public void Snapshot_MatchesTheGoldenHex()
        {
            Assert.AreEqual(GoldenSnapshotHex, Hex(QuestStatusWire.EncodeUpdate(QuestStatusKind.Snapshot, Now, GoldenSnapshotEntries())));
        }

        [TestMethod]
        public void Delta_WithANoneRemove_MatchesTheGoldenHex()
        {
            var entries = new[] { new QuestStatusEntry { Guid = 0x50000002, Status = QuestMarker.None } };
            Assert.AreEqual(GoldenDeltaRemoveHex, Hex(QuestStatusWire.EncodeUpdate(QuestStatusKind.Delta, Now, entries)));
        }

        [TestMethod]
        public void Disabled_MatchesTheGoldenHex()
        {
            Assert.AreEqual(GoldenDisabledHex, Hex(QuestStatusWire.EncodeDisabled(Now)));
        }

        [TestMethod]
        public void Disabled_WithEntries_IsRejected()
        {
            Assert.ThrowsExactly<ArgumentException>(() =>
                QuestStatusWire.EncodeUpdate(QuestStatusKind.Disabled, Now, GoldenSnapshotEntries()));
        }

        [TestMethod]
        public void Doc_CarriesTheGoldenHexVerbatim()
        {
            var doc = PooledLootSourceText.ReadRaw("Docs/WebClient/quest-status-v1.md").Replace("\r\n", "\n");

            // Whole trimmed lines inside fenced blocks, so a golden that gains or loses a byte cannot hide in a substring.
            var fenced = new HashSet<string>();
            var inFence = false;
            foreach (var raw in doc.Split('\n'))
            {
                var line = raw.Trim();
                if (line.StartsWith("```", StringComparison.Ordinal)) { inFence = !inFence; continue; }
                if (inFence) fenced.Add(line);
            }

            Assert.IsTrue(fenced.Contains(GoldenSnapshotHex), "snapshot golden is a whole line of a fenced block");
            Assert.IsTrue(fenced.Contains(GoldenDeltaRemoveHex), "delta golden is a whole line of a fenced block");
            Assert.IsTrue(fenced.Contains(GoldenDisabledHex), "disabled golden is a whole line of a fenced block");
        }

        [TestMethod]
        public void Message_IsOnTheUiQueue_WithTheOpcodeThenTheGoldenBody()
        {
            var msg = new ACE.Server.Network.GameMessages.Messages.GameMessageQuestStatusUpdate(QuestStatusKind.Snapshot, Now, GoldenSnapshotEntries());
            var all = msg.Data.ToArray();

            Assert.AreEqual(GameMessageGroup.UIQueue, msg.Group);
            CollectionAssert.AreEqual(new byte[] { 0x04, 0x00, 0x57, 0x44 }, all.Take(4).ToArray(), "opcode 0x44570004 little-endian");
            Assert.AreEqual(GoldenSnapshotHex, Hex(all.Skip(4).ToArray()));
        }

        [TestMethod]
        public void DuplicateGuids_AreRejected()
        {
            var dup = new[]
            {
                new QuestStatusEntry { Guid = 5, Status = QuestMarker.Available },
                new QuestStatusEntry { Guid = 5, Status = QuestMarker.TurnIn },
            };
            Assert.ThrowsExactly<ArgumentException>(() => QuestStatusWire.EncodeUpdate(QuestStatusKind.Snapshot, Now, dup));
        }

        [TestMethod]
        public void Guids_AreOrderedAsUnsigned32()
        {
            var entries = new[]
            {
                new QuestStatusEntry { Guid = 0x80000000, Status = QuestMarker.Available },
                new QuestStatusEntry { Guid = 0x7FFFFFFF, Status = QuestMarker.Available },
            };
            var r = QuestStatusTestDecoder.Decode(QuestStatusWire.EncodeUpdate(QuestStatusKind.Snapshot, Now, entries));

            Assert.IsNull(r.Error);
            CollectionAssert.AreEqual(new uint[] { 0x7FFFFFFF, 0x80000000 }, r.Entries.Select(e => e.Guid).ToArray());
        }

        [TestMethod]
        public void Status_AboveTurnIn_IsRejected()
        {
            var bad = new[] { new QuestStatusEntry { Guid = 1, Status = (QuestMarker)4 } };
            Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => QuestStatusWire.EncodeUpdate(QuestStatusKind.Snapshot, Now, bad));
        }

        [TestMethod]
        public void FlipStatus_AboveTurnIn_IsRejected_OnlyWhenFlipIsSet()
        {
            var bad = new[] { new QuestStatusEntry { Guid = 1, Status = QuestMarker.Available, FlipAtUnix = Now, FlipStatus = (QuestMarker)4 } };
            Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => QuestStatusWire.EncodeUpdate(QuestStatusKind.Snapshot, Now, bad));

            var unused = new[] { new QuestStatusEntry { Guid = 1, Status = QuestMarker.Available, FlipStatus = (QuestMarker)4 } };
            Assert.IsNotNull(QuestStatusWire.EncodeUpdate(QuestStatusKind.Snapshot, Now, unused), "FlipStatus is not written without FLIP");
        }

        [TestMethod]
        public void Opcodes_AreTheDocumentedValues()
        {
            Assert.AreEqual(0x44570003u, (uint)GameMessageOpcode.QuestStatusSubscribe);
            Assert.AreEqual(0x44570004u, (uint)GameMessageOpcode.QuestStatusUpdate);
        }

        [TestMethod]
        public void RoundTrip_ThroughTheTestDecoder()
        {
            var r = QuestStatusTestDecoder.Decode(QuestStatusWire.EncodeUpdate(QuestStatusKind.Snapshot, Now, GoldenSnapshotEntries()));

            Assert.IsNull(r.Error);
            Assert.AreEqual(1u, r.Version);
            Assert.AreEqual((byte)0, r.Kind);
            Assert.AreEqual((byte)0, r.Reserved);
            Assert.AreEqual(3, r.Count);
            Assert.AreEqual(Now, r.ServerNow);
            CollectionAssert.AreEqual(new uint[] { 0x50000001, 0x50000002, 0x50000003 }, r.Entries.Select(e => e.Guid).ToArray(), "sorted by guid");

            Assert.AreEqual(QuestMarker.Available, r.Entries[0].Status);
            Assert.IsNull(r.Entries[0].FlipAtUnix);
            Assert.IsNull(r.Entries[0].Title);

            Assert.AreEqual(Now + 600, r.Entries[1].FlipAtUnix);
            Assert.AreEqual(QuestMarker.TurnIn, r.Entries[1].FlipStatus);

            Assert.AreEqual(QuestMarker.TurnIn, r.Entries[2].Status);
            Assert.AreEqual(Now + 3600, r.Entries[2].FlipAtUnix);
            Assert.AreEqual("Séance Keeper", r.Entries[2].Title);
            Assert.AreEqual("Bring 10 Obsidian Hearts", r.Entries[2].Hint);
        }

        [TestMethod]
        public void Decoder_SkipsExtraTrailingBytesInsideAnEntry_UsingEntryLength()
        {
            // Hand-built v1 message whose first entry carries 3 unknown trailing bytes (a future minor field).
            var bytes = new List<byte>();
            bytes.AddRange(BitConverter.GetBytes(1u));
            bytes.Add(0); bytes.Add(0);
            bytes.AddRange(BitConverter.GetBytes((ushort)2));
            bytes.AddRange(BitConverter.GetBytes(Now));

            bytes.AddRange(BitConverter.GetBytes((ushort)(6 + 3)));
            bytes.AddRange(BitConverter.GetBytes(0x50000001u));
            bytes.Add(1); bytes.Add(0);
            bytes.AddRange(new byte[] { 0xAA, 0xBB, 0xCC });

            bytes.AddRange(BitConverter.GetBytes((ushort)6));
            bytes.AddRange(BitConverter.GetBytes(0x50000002u));
            bytes.Add(3); bytes.Add(0);

            var r = QuestStatusTestDecoder.Decode(bytes.ToArray());

            Assert.IsNull(r.Error);
            Assert.AreEqual(2, r.Entries.Count);
            Assert.AreEqual(0x50000002u, r.Entries[1].Guid, "the second entry is read from the right offset");
            Assert.AreEqual(QuestMarker.TurnIn, r.Entries[1].Status);
        }

        [TestMethod]
        public void Decoder_RejectsAnotherVersionWithAnErrorNotAThrow()
        {
            var b = QuestStatusWire.EncodeDisabled(Now);
            b[0] = 2;
            var r = QuestStatusTestDecoder.Decode(b);
            Assert.IsNotNull(r.Error);
        }

        [TestMethod]
        public void Text_IsTruncatedOnAUtf8Boundary()
        {
            // 40 x 2-byte chars = 80 bytes: the 64-byte cap lands exactly on a boundary (32 chars).
            var two = new string('é', 40);
            // 3-byte chars: 64 / 3 = 21 chars (63 bytes); the 64th byte would split the 22nd char.
            var three = new string('€', 40);
            // 4-byte chars (surrogate pairs): 160 / 4 = 40 chars exactly, then 41 chars must cut back to 40.
            var four = string.Concat(Enumerable.Repeat("\U0001F409", 41));

            var entry = new QuestStatusEntry { Guid = 1, Status = QuestMarker.Available, Title = three, Hint = four };
            var r = QuestStatusTestDecoder.Decode(QuestStatusWire.EncodeUpdate(QuestStatusKind.Snapshot, Now, new[] { entry }));

            Assert.IsNull(r.Error);
            Assert.AreEqual(new string('€', 21), r.Entries[0].Title, "63 bytes, no split character");
            Assert.AreEqual(string.Concat(Enumerable.Repeat("\U0001F409", 40)), r.Entries[0].Hint, "160 bytes");

            var t2 = QuestStatusWire.TruncateUtf8(two, QuestStatusWire.MaxTitleBytes);
            Assert.AreEqual(64, t2.Length);
            Assert.AreEqual(new string('é', 32), Encoding.UTF8.GetString(t2));

            // Round trips are valid UTF-8: strict decoding must not throw.
            var strict = new UTF8Encoding(false, true);
            strict.GetString(QuestStatusWire.TruncateUtf8(three, 64));
            strict.GetString(QuestStatusWire.TruncateUtf8(four, 160));
            strict.GetString(QuestStatusWire.TruncateUtf8(four, 161));
        }

        // The cap lands k bytes into a multi-byte character; the whole character must be dropped, leaving strict-valid UTF-8.
        [TestMethod]
        [DataRow(true, "\u00e9", 1)]
        [DataRow(true, "\u20ac", 1)]
        [DataRow(true, "\u20ac", 2)]
        [DataRow(true, "\U0001F409", 1)]
        [DataRow(true, "\U0001F409", 2)]
        [DataRow(true, "\U0001F409", 3)]
        [DataRow(false, "\u00e9", 1)]
        [DataRow(false, "\u20ac", 1)]
        [DataRow(false, "\u20ac", 2)]
        [DataRow(false, "\U0001F409", 1)]
        [DataRow(false, "\U0001F409", 2)]
        [DataRow(false, "\U0001F409", 3)]
        public void Text_CapInsideAMultiByteCharacter_DropsTheWholeCharacter(bool isTitle, string ch, int bytesThatFit)
        {
            var max = isTitle ? QuestStatusWire.MaxTitleBytes : QuestStatusWire.MaxHintBytes;
            var prefix = new string('a', max - bytesThatFit);
            var text = prefix + ch + "tail";

            var entry = new QuestStatusEntry
            {
                Guid = 1, Status = QuestMarker.Available,
                Title = isTitle ? text : "t", Hint = isTitle ? "h" : text,
            };
            var bytes = QuestStatusWire.EncodeUpdate(QuestStatusKind.Snapshot, Now, new[] { entry });

            // Strict UTF-8 decode of the whole title and hint region: invalid bytes would throw.
            var strict = new UTF8Encoding(false, true);
            var p = 12 + 2 + 6;
            var tl = BitConverter.ToUInt16(bytes, p);
            var title = strict.GetString(bytes, p + 2, tl);
            var hl = BitConverter.ToUInt16(bytes, p + 2 + tl);
            var hint = strict.GetString(bytes, p + 4 + tl, hl);

            Assert.AreEqual(prefix, isTitle ? title : hint);
            Assert.AreEqual(isTitle ? "h" : "t", isTitle ? hint : title);
            Assert.AreEqual(max - bytesThatFit, isTitle ? tl : hl);
        }

        [TestMethod]
        public void ShortStrings_AreNotChanged_AndATextEntryWithOnlyATitleGetsAnEmptyHint()
        {
            var entry = new QuestStatusEntry { Guid = 1, Status = QuestMarker.Available, Title = "Hi" };
            var r = QuestStatusTestDecoder.Decode(QuestStatusWire.EncodeUpdate(QuestStatusKind.Snapshot, Now, new[] { entry }));

            Assert.AreEqual("Hi", r.Entries[0].Title);
            Assert.AreEqual("", r.Entries[0].Hint);
        }

        [TestMethod]
        public void MoreThan1024Entries_AreRejected_And1024IsAccepted()
        {
            var ok = Enumerable.Range(1, 1024).Select(i => new QuestStatusEntry { Guid = (uint)i, Status = QuestMarker.Available }).ToList();
            var bytes = QuestStatusWire.EncodeUpdate(QuestStatusKind.Snapshot, Now, ok);
            Assert.AreEqual(1024, QuestStatusTestDecoder.Decode(bytes).Count);

            ok.Add(new QuestStatusEntry { Guid = 2000, Status = QuestMarker.Available });
            Assert.ThrowsExactly<ArgumentException>(() => QuestStatusWire.EncodeUpdate(QuestStatusKind.Snapshot, Now, ok));
        }

        [TestMethod]
        public void TryParseSubscribe_ReadsVersionAndFlags_IgnoringTrailingBytes()
        {
            var payload = new byte[] { 1, 0, 0, 0, 0, 0, 0, 0, 0xFF, 0xFF };
            Assert.IsTrue(QuestStatusWire.TryParseSubscribe(payload, out var version, out var flags));
            Assert.AreEqual(1u, version);
            Assert.AreEqual(0u, flags);

            Assert.IsTrue(QuestStatusWire.TryParseSubscribe(new byte[] { 2, 0, 0, 0, 5, 0, 0, 0 }, out version, out flags));
            Assert.AreEqual(2u, version);
            Assert.AreEqual(5u, flags);
        }

        [TestMethod]
        public void TryParseSubscribe_ShortOrEmptyInput_ReturnsFalse_NeverThrows()
        {
            for (var len = 0; len < 8; len++)
            {
                var payload = Enumerable.Repeat((byte)0xFF, len).ToArray();
                Assert.IsFalse(QuestStatusWire.TryParseSubscribe(payload, out var version, out var flags), "length " + len);
                Assert.AreEqual(0u, version);
                Assert.AreEqual(0u, flags);
            }

            Assert.IsFalse(QuestStatusWire.TryParseSubscribe(ReadOnlySpan<byte>.Empty, out _, out _));
        }

        [TestMethod]
        public void Tunable_DefaultsOn()
        {
            Assert.IsTrue(DefaultPropertyManager.DefaultBooleanProperties["quest_status_feed_enabled"].Item);
        }
    }
}
