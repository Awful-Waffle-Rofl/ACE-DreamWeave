using System;
using System.Collections.Generic;
using System.Text;

using ACE.Server.Network.GameMessages;
using ACE.Server.Pins;
using ACE.Server.Tests.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.Pins
{
    [TestClass]
    public class PinWireTests
    {
        internal const uint Now = 1795000000;

        internal const string GoldenSnapshotHex =
            "0100000000000200c086fd6a1b0001002200b4a90000a9420080cc420000a041000003004875620000260003070501ab0100004041000060c00000c04001000500436169726e09004d697465204d617a65";

        internal const string GoldenDisabledHex = "0100000002000000c086fd6a";

        private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

        private static List<PinWireEntry> GoldenEntries() => new List<PinWireEntry>
        {
            new PinWireEntry(1, 0, 0xA9B40022, 84.5f, 102.25f, 20.0f, 0, "Hub", ""),
            new PinWireEntry(3, PinFlags.Quest | PinFlags.Hidden | PinFlags.Indoor, 0x01AB0105, 12.0f, -3.5f, 6.0f, 1, "Cairn", "Mite Maze"),
        };

        [TestMethod]
        public void Snapshot_MatchesTheGoldenHex()
        {
            Assert.AreEqual(GoldenSnapshotHex, Hex(PinWire.EncodeSnapshot(Now, GoldenEntries())));
        }

        [TestMethod]
        public void Disabled_MatchesTheGoldenHex()
        {
            Assert.AreEqual(GoldenDisabledHex, Hex(PinWire.EncodeDisabled(Now)));
        }

        private static byte[] BuildRequest(PinOp op, byte slot, uint guid, float ns, float ew, string label)
        {
            var l = Encoding.UTF8.GetBytes(label);
            var b = new List<byte>();
            b.AddRange(BitConverter.GetBytes(1u));
            b.Add((byte)op);
            b.Add(slot);
            b.AddRange(BitConverter.GetBytes((ushort)0));
            b.AddRange(BitConverter.GetBytes(guid));
            b.AddRange(BitConverter.GetBytes(ns));
            b.AddRange(BitConverter.GetBytes(ew));
            b.AddRange(BitConverter.GetBytes((ushort)l.Length));
            b.AddRange(l);
            return b.ToArray();
        }

        [TestMethod]
        public void Request_RoundTripsEveryOp()
        {
            foreach (PinOp op in Enum.GetValues(typeof(PinOp)))
            {
                var payload = BuildRequest(op, 4, 0x50000009, 12.5f, -3.25f, "Mite Maze");
                Assert.IsTrue(PinWire.TryParseRequest(payload, out var body), op.ToString());
                Assert.AreEqual(op, body.Op);
                Assert.AreEqual((byte)4, body.Slot);
                Assert.AreEqual(0x50000009u, body.TargetGuid);
                Assert.AreEqual(12.5f, body.NorthSouth);
                Assert.AreEqual(-3.25f, body.EastWest);
                Assert.AreEqual("Mite Maze", body.Label);
            }
        }

        [TestMethod]
        public void Request_EmptyLabel_ParsesAtTheMinimumLength()
        {
            var payload = BuildRequest(PinOp.Clear, 0, 0, 0, 0, "");
            Assert.AreEqual(22, payload.Length);
            Assert.IsTrue(PinWire.TryParseRequest(payload, out var body));
            Assert.AreEqual("", body.Label);
        }

        [TestMethod]
        public void Request_ShortPayload_IsRejected()
        {
            var payload = BuildRequest(PinOp.Clear, 0, 0, 0, 0, "");
            Assert.IsFalse(PinWire.TryParseRequest(payload.AsSpan(0, 21), out _));
            Assert.IsFalse(PinWire.TryParseRequest(ReadOnlySpan<byte>.Empty, out _));
        }

        [TestMethod]
        public void Request_LabelLengthPastTheEnd_IsRejected()
        {
            var payload = BuildRequest(PinOp.Rename, 1, 0, 0, 0, "abcdef");
            Assert.IsFalse(PinWire.TryParseRequest(payload.AsSpan(0, payload.Length - 1), out _));
        }

        [TestMethod]
        public void Request_VersionOtherThanOne_IsRejected()
        {
            foreach (var version in new[] { 0u, 2u, uint.MaxValue })
            {
                var payload = BuildRequest(PinOp.Clear, 1, 0, 0, 0, "");
                BitConverter.GetBytes(version).CopyTo(payload, 0);
                Assert.IsFalse(PinWire.TryParseRequest(payload, out _), "version " + version);
            }

            Assert.IsTrue(PinWire.TryParseRequest(BuildRequest(PinOp.Clear, 1, 0, 0, 0, ""), out _));
        }

        [TestMethod]
        public void Request_UnknownOp_IsRejected()
        {
            var payload = BuildRequest((PinOp)99, 1, 0, 0, 0, "");
            Assert.IsFalse(PinWire.TryParseRequest(payload, out _));
        }

        [TestMethod]
        public void Subscribe_Version0_IsRejected()
        {
            Assert.IsFalse(PinWire.TryParseSubscribe(BitConverter.GetBytes(0u), out _));
            Assert.IsFalse(PinWire.TryParseSubscribe(new byte[] { 1, 0, 0 }, out _));
            Assert.IsTrue(PinWire.TryParseSubscribe(BitConverter.GetBytes(1u), out var v));
            Assert.AreEqual(1u, v);
        }

        [TestMethod]
        public void Label_TruncatesOnCharBoundary()
        {
            // 14 euro signs of 3 bytes each = 42 bytes: the cut at 32 lands inside a character, so it backs off to 30.
            var label = new string('\u20AC', 14); // 42 bytes
            var wire = PinWire.EncodeSnapshot(Now, new[] { new PinWireEntry(1, 0, 1, 0, 0, 0, 0, label, "") });
            // header 12 + entryLength 2 + fixed 20 = offset 34 for the label length field
            Assert.AreEqual((ushort)30, BitConverter.ToUInt16(wire, 34));
        }

        [TestMethod]
        public void MoreThanFiveEntries_OrASlotOutOfRange_IsRejected()
        {
            var six = new List<PinWireEntry>();
            for (byte i = 1; i <= 6; i++) six.Add(new PinWireEntry(i, 0, 1, 0, 0, 0, 0, "", ""));
            Assert.ThrowsExactly<ArgumentException>(() => PinWire.EncodeSnapshot(Now, six));
            Assert.ThrowsExactly<ArgumentException>(() => PinWire.EncodeSnapshot(Now, new[] { new PinWireEntry(0, 0, 1, 0, 0, 0, 0, "", "") }));
        }

        [TestMethod]
        public void Opcodes_AreTheDocumentedValues()
        {
            Assert.AreEqual(0x44570009u, (uint)GameMessageOpcode.PinSubscribe);
            Assert.AreEqual(0x4457000Au, (uint)GameMessageOpcode.PinUpdate);
            Assert.AreEqual(0x4457000Bu, (uint)GameMessageOpcode.PinRequest);
        }

        [TestMethod]
        public void ContractDoc_CarriesTheGoldenHex()
        {
            var doc = PooledLootSourceText.ReadRaw("Docs/WebClient/pins-v1.md").Replace("\r\n", "\n");
            var fenced = new HashSet<string>();
            var inFence = false;
            foreach (var raw in doc.Split('\n'))
            {
                var line = raw.Trim();
                if (line.StartsWith("```", StringComparison.Ordinal)) { inFence = !inFence; continue; }
                if (inFence) fenced.Add(line);
            }

            Assert.IsTrue(fenced.Contains(GoldenSnapshotHex), "snapshot golden is a whole line of a fenced block");
            Assert.IsTrue(fenced.Contains(GoldenDisabledHex), "disabled golden is a whole line of a fenced block");
        }
    }
}
