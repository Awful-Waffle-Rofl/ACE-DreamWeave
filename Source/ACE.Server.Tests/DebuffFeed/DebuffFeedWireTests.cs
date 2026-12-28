using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;

using ACE.Server.DebuffFeed;
using ACE.Server.Network;
using ACE.Server.Network.GameMessages;
using ACE.Server.Tests.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DebuffFeed
{
    /// <summary>Test-side v1 decoder: the reference reader the web client's parser must agree with.</summary>
    internal static class DebuffFeedTestDecoder
    {
        internal sealed class Result
        {
            public string Error;
            public uint Version;
            public byte Kind;
            public byte Reserved;
            public ushort Reserved2;
            public uint Count;
            public List<DebuffFeedEntry> Entries = new List<DebuffFeedEntry>();
        }

        internal static Result Decode(byte[] b)
        {
            var r = new Result();
            if (b.Length < DebuffFeedWire.HeaderLength) { r.Error = "short header"; return r; }

            r.Version = BinaryPrimitives.ReadUInt32LittleEndian(b);
            r.Kind = b[4];
            r.Reserved = b[5];
            r.Reserved2 = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(6));
            r.Count = BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(8));

            var pos = DebuffFeedWire.HeaderLength;
            for (var i = 0; i < r.Count; i++)
            {
                if (pos + 6 > b.Length) { r.Error = "short entry"; return r; }
                var e = new DebuffFeedEntry { Guid = BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(pos)) };
                var n = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(pos + 4));
                pos += 6;
                var spells = new List<DebuffSpell>();
                for (var j = 0; j < n; j++)
                {
                    if (pos + 8 > b.Length) { r.Error = "short spell"; return r; }
                    spells.Add(new DebuffSpell(
                        BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(pos)),
                        BinaryPrimitives.ReadSingleLittleEndian(b.AsSpan(pos + 4))));
                    pos += 8;
                }
                e.Spells = spells;
                r.Entries.Add(e);
            }

            if (pos != b.Length) r.Error = "trailing bytes";
            return r;
        }
    }

    [TestClass]
    public class DebuffFeedWireTests
    {
        internal const string GoldenSnapshotHex = "010000000000000002000000010000500200d20400000000f041881300000000484102000050010002000000000080bf";
        internal const string GoldenDeltaClearHex = "010000000100000001000000010000500000";
        internal const string GoldenDisabledHex = "010000000200000000000000";

        private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

        // Deliberately out of guid order: the encoder sorts.
        internal static List<DebuffFeedEntry> GoldenSnapshotEntries() => new List<DebuffFeedEntry>
        {
            new DebuffFeedEntry { Guid = 0x50000002, Spells = new[] { new DebuffSpell(2, DebuffSpell.NoExpiry) } },
            new DebuffFeedEntry { Guid = 0x50000001, Spells = new[] { new DebuffSpell(1234, 30f), new DebuffSpell(5000, 12.5f) } },
        };

        [TestMethod]
        public void Snapshot_MatchesTheGoldenHex()
        {
            Assert.AreEqual(GoldenSnapshotHex, Hex(DebuffFeedWire.EncodeUpdate(DebuffFeedKind.Snapshot, GoldenSnapshotEntries())));
        }

        [TestMethod]
        public void DeltaClear_MatchesTheGoldenHex()
        {
            var entries = new[] { new DebuffFeedEntry { Guid = 0x50000001, Spells = Array.Empty<DebuffSpell>() } };
            Assert.AreEqual(GoldenDeltaClearHex, Hex(DebuffFeedWire.EncodeUpdate(DebuffFeedKind.Delta, entries)));
        }

        [TestMethod]
        public void Disabled_MatchesTheGoldenHex()
        {
            Assert.AreEqual(GoldenDisabledHex, Hex(DebuffFeedWire.EncodeDisabled()));
        }

        [TestMethod]
        public void Disabled_WithEntries_IsRejected()
        {
            Assert.ThrowsExactly<ArgumentException>(() =>
                DebuffFeedWire.EncodeUpdate(DebuffFeedKind.Disabled, GoldenSnapshotEntries()));
        }

        [TestMethod]
        public void DuplicateGuids_AreRejected()
        {
            var dup = new[]
            {
                new DebuffFeedEntry { Guid = 0x50000001, Spells = Array.Empty<DebuffSpell>() },
                new DebuffFeedEntry { Guid = 0x50000001, Spells = Array.Empty<DebuffSpell>() },
            };
            Assert.ThrowsExactly<ArgumentException>(() => DebuffFeedWire.EncodeUpdate(DebuffFeedKind.Delta, dup));
        }

        [TestMethod]
        public void MoreThan256Entries_IsRejected()
        {
            List<DebuffFeedEntry> Make(int n) => Enumerable.Range(0, n)
                .Select(i => new DebuffFeedEntry { Guid = 0x50000000u + (uint)i, Spells = Array.Empty<DebuffSpell>() }).ToList();

            Assert.AreEqual(256, DebuffFeedTestDecoder.Decode(DebuffFeedWire.EncodeUpdate(DebuffFeedKind.Snapshot, Make(256))).Entries.Count);
            Assert.ThrowsExactly<ArgumentException>(() => DebuffFeedWire.EncodeUpdate(DebuffFeedKind.Snapshot, Make(257)));
        }

        [TestMethod]
        public void Guids_AreOrderedAsUnsigned32()
        {
            var entries = new[]
            {
                new DebuffFeedEntry { Guid = 0x80000001, Spells = Array.Empty<DebuffSpell>() },
                new DebuffFeedEntry { Guid = 0x7FFFFFFF, Spells = Array.Empty<DebuffSpell>() },
            };
            var body = DebuffFeedWire.EncodeUpdate(DebuffFeedKind.Snapshot, entries);
            Assert.AreEqual(0x7FFFFFFFu, BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(12)));
        }

        [TestMethod]
        public void Opcodes_AreTheDocumentedValues()
        {
            Assert.AreEqual(0x44570012u, (uint)GameMessageOpcode.DebuffSubscribe);
            Assert.AreEqual(0x44570013u, (uint)GameMessageOpcode.DebuffUpdate);
        }

        [TestMethod]
        public void Message_IsOnTheUiQueue_WithTheOpcodeThenTheGoldenBody()
        {
            var body = DebuffFeedWire.EncodeUpdate(DebuffFeedKind.Snapshot, GoldenSnapshotEntries());
            var msg = new ACE.Server.Network.GameMessages.Messages.GameMessageDebuffUpdate(body);
            var all = msg.Data.ToArray();

            Assert.AreEqual(GameMessageGroup.UIQueue, msg.Group);
            CollectionAssert.AreEqual(new byte[] { 0x13, 0x00, 0x57, 0x44 }, all.Take(4).ToArray(), "opcode 0x44570013 little-endian");
            Assert.AreEqual(GoldenSnapshotHex, Hex(all.Skip(4).ToArray()));
        }

        [TestMethod]
        public void TryParseSubscribe_ShortPayloadFalse_TrailingIgnored()
        {
            Assert.IsFalse(DebuffFeedWire.TryParseSubscribe(new byte[7], out _, out _));
            Assert.IsFalse(DebuffFeedWire.TryParseSubscribe(ReadOnlySpan<byte>.Empty, out _, out _));

            var ok = new byte[] { 1, 0, 0, 0, 5, 0, 0, 0, 0xAA, 0xBB };
            Assert.IsTrue(DebuffFeedWire.TryParseSubscribe(ok, out var v, out var f));
            Assert.AreEqual(1u, v);
            Assert.AreEqual(5u, f);
        }

        [TestMethod]
        public void RoundTrip_ThroughTheTestDecoder()
        {
            var r = DebuffFeedTestDecoder.Decode(DebuffFeedWire.EncodeUpdate(DebuffFeedKind.Snapshot, GoldenSnapshotEntries()));

            Assert.IsNull(r.Error);
            Assert.AreEqual(1u, r.Version);
            Assert.AreEqual((byte)DebuffFeedKind.Snapshot, r.Kind);
            Assert.AreEqual((byte)0, r.Reserved);
            Assert.AreEqual((ushort)0, r.Reserved2);
            Assert.AreEqual(2u, r.Count);
            Assert.AreEqual(0x50000001u, r.Entries[0].Guid);
            Assert.AreEqual(2, r.Entries[0].Spells.Count);
            Assert.AreEqual(1234u, r.Entries[0].Spells[0].SpellId);
            Assert.AreEqual(30f, r.Entries[0].Spells[0].RemainingSeconds);
            Assert.AreEqual(5000u, r.Entries[0].Spells[1].SpellId);
            Assert.AreEqual(12.5f, r.Entries[0].Spells[1].RemainingSeconds);
            Assert.AreEqual(0x50000002u, r.Entries[1].Guid);
            Assert.AreEqual(DebuffSpell.NoExpiry, r.Entries[1].Spells[0].RemainingSeconds);
        }

        [TestMethod]
        public void Doc_CarriesTheGoldenHexVerbatim()
        {
            var doc = PooledLootSourceText.ReadRaw("Docs/WebClient/debuff-feed-v1.md").Replace("\r\n", "\n");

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
            Assert.IsTrue(fenced.Contains(GoldenDeltaClearHex), "delta golden is a whole line of a fenced block");
            Assert.IsTrue(fenced.Contains(GoldenDisabledHex), "disabled golden is a whole line of a fenced block");
        }

        [TestMethod]
        public void Doc_IsAsciiOnly()
        {
            var bytes = System.IO.File.ReadAllBytes(PooledLootSourceText.ReadPath("Docs/WebClient/debuff-feed-v1.md"));
            Assert.IsFalse(bytes.Any(b => b >= 0x80), "document holds a non-ASCII byte (or a BOM)");
        }
    }
}
