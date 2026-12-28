using System;
using System.Buffers.Binary;
using System.Linq;
using System.Text;

using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>
    /// Contract v7 (Docs/WebClient/quest-tracker-v7.md): the request op RandomFiltered. No server-to-client body changes: a v7 message is the
    /// v6 bytes with header version 7.
    /// </summary>
    [TestClass]
    public class QuestTrackerWireV7Tests
    {
        private const uint Now = QuestTrackerWireTests.Now;

        /// <summary>Op 11: search text "holl", reward mask 0x00008000.</summary>
        internal const string GoldenRequestRandomFilteredHex = "010000000b0000000400686f6c6c00800000";

        private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

        private static byte[] Request(byte op, string id, params byte[] tail)
        {
            var text = Encoding.UTF8.GetBytes(id);
            return BitConverter.GetBytes(1u).Concat(new byte[] { op, 0, 0, 0 }).Concat(BitConverter.GetBytes((ushort)text.Length)).Concat(text).Concat(tail).ToArray();
        }

        [TestMethod]
        public void Negotiate_KeepsV7_AndClampsToTheHighest()
        {
            Assert.AreEqual(6u, QuestTrackerWire.Negotiate(6));
            Assert.AreEqual(7u, QuestTrackerWire.Negotiate(7));
            Assert.AreEqual(10u, QuestTrackerWire.Negotiate(11));
            Assert.AreEqual(10u, QuestTrackerWire.MaxVersion); // v10 raised it from 9 (quest-tracker-v10.md)
            Assert.AreEqual(7u, QuestTrackerWire.V7);
        }

        [TestMethod]
        public void RandomFilteredRequest_MatchesTheGoldenHex()
        {
            var b = Request(11, "holl", BitConverter.GetBytes(0x8000u));

            Assert.AreEqual(GoldenRequestRandomFilteredHex, Hex(b));
            Assert.IsTrue(QuestTrackerWire.TryParseRequest(b, out var r));
            Assert.AreEqual(QuestTrackerOp.RandomFiltered, r.Op);
            Assert.AreEqual(11, (int)r.Op);
            Assert.AreEqual((ushort)0, r.Page);
            Assert.AreEqual("holl", r.QuestId);
            Assert.AreEqual(0x8000u, r.RewardMask);
            Assert.AreEqual(0UL, r.CatalogHash);
        }

        [TestMethod]
        public void RewardMask_ShortOrAbsent_ReadsZero_AndTheTailIsNeverAHash()
        {
            Assert.IsTrue(QuestTrackerWire.TryParseRequest(Request(11, ""), out var none));
            Assert.AreEqual(0u, none.RewardMask);
            Assert.AreEqual("", none.QuestId);

            Assert.IsTrue(QuestTrackerWire.TryParseRequest(Request(11, "a", 1, 2, 3), out var three));
            Assert.AreEqual(0u, three.RewardMask);

            Assert.IsTrue(QuestTrackerWire.TryParseRequest(Request(11, "a", 1, 0, 0, 0, 9, 9, 9, 9), out var eight));
            Assert.AreEqual(1u, eight.RewardMask);
            Assert.AreEqual(0UL, eight.CatalogHash);

            // Ops 9 and 10 still read the u64, and no reward mask.
            Assert.IsTrue(QuestTrackerWire.TryParseRequest(Request(10, "", 1, 0, 0, 0, 0, 0, 0, 0), out var status));
            Assert.AreEqual(1UL, status.CatalogHash);
            Assert.AreEqual(0u, status.RewardMask);
        }

        [TestMethod]
        public void SearchText_IsCutAt48Bytes_OnACharacterBoundary()
        {
            Assert.IsTrue(QuestTrackerWire.TryParseRequest(Request(11, "a" + new string('\u20ac', 24), 1, 0, 0, 0), out var r));
            Assert.AreEqual("a" + new string('\u20ac', 15), r.QuestId);
            Assert.AreEqual(1u, r.RewardMask, "the mask follows the whole text as sent, not the cut one");
        }

        /// <summary>The message is the v6 one with 7 in the header's version field.</summary>
        private static void AssertSameButVersion(byte[] v6, byte[] v7, string what)
        {
            Assert.AreEqual(6u, BinaryPrimitives.ReadUInt32LittleEndian(v6), what);
            Assert.AreEqual(7u, BinaryPrimitives.ReadUInt32LittleEndian(v7), what);
            CollectionAssert.AreEqual(v6.Skip(4).ToArray(), v7.Skip(4).ToArray(), what);
        }

        [TestMethod]
        public void EveryServerMessage_IsTheV6Bytes_ApartFromTheHeaderVersion()
        {
            var tracker = QuestTrackerWireV5Tests.SampleTracker() with { SubSteps = QuestTrackerWireV6Tests.SubSteps() };
            AssertSameButVersion(QuestTrackerWire.EncodeTracker(Now, tracker, 6), QuestTrackerWire.EncodeTracker(Now, tracker, 7), "tracker with sub-steps");
            AssertSameButVersion(QuestTrackerWire.EncodeCatalogState(Now, 42, 3, true, 6), QuestTrackerWire.EncodeCatalogState(Now, 42, 3, true, 7), "catalog state");

            var entries = new[] { QuestTrackerWire.EncodeCatalogEntry(QuestTrackerWireV5Tests.MiteMaze(), 5) };
            CollectionAssert.AreEqual(entries[0], QuestTrackerWire.EncodeCatalogEntry(QuestTrackerWireV5Tests.MiteMaze(), 7), "a v7 catalog entry is the v5 one");
            AssertSameButVersion(QuestTrackerWire.EncodeCatalogChunk(Now, 42, 0, 1, 1, entries, 0, 1, 6), QuestTrackerWire.EncodeCatalogChunk(Now, 42, 0, 1, 1, entries, 0, 1, 7), "catalog chunk");

            var records = new[] { new QuestStatusRecordView(QuestStatusFlags.OutOfSeason | QuestStatusFlags.Locked, QuestKind.Daily, QuestStatusGroup.NotStarted, 7) };
            AssertSameButVersion(QuestTrackerWire.EncodeStatus(Now, 42, 1, records, 0, 1, 6), QuestTrackerWire.EncodeStatus(Now, 42, 1, records, 0, 1, 7), "status");
            AssertSameButVersion(QuestTrackerWire.EncodeDisabled(Now, 6), QuestTrackerWire.EncodeDisabled(Now, 7), "disabled");
        }

        [TestMethod]
        public void TheDocHoldsTheGolden()
        {
            string doc = null;

            for (var dir = new System.IO.DirectoryInfo(AppContext.BaseDirectory); dir != null && doc == null; dir = dir.Parent)
            {
                var path = System.IO.Path.Combine(dir.FullName, "Docs", "WebClient", "quest-tracker-v7.md");

                if (System.IO.File.Exists(path))
                    doc = System.IO.File.ReadAllText(path);
            }

            Assert.IsNotNull(doc, "Docs/WebClient/quest-tracker-v7.md not found by walking up from " + AppContext.BaseDirectory);

            foreach (var phrase in new[] { GoldenRequestRandomFilteredHex, "min(client version, 7)", "rewardMask", QuestTrackerCommandService.NoFilteredLine })
                StringAssert.Contains(doc, phrase);

            foreach (var bad in new[] { "\u2013", "\u2014" })
                Assert.IsFalse(doc.Contains(bad), "ASCII hyphens only");
        }
    }
}
