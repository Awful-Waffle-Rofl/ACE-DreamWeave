using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;

using ACE.Server.QuestTracker;
using ACE.Server.Tests.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>Contract v2 (Docs/WebClient/quest-tracker-v2.md): the goldens in the doc are exactly what the encoder produces.</summary>
    [TestClass]
    public class QuestTrackerWireV2Tests
    {
        private const uint Now = QuestTrackerWireTests.Now;

        internal const string GoldenV2TrackerNoRewardLinesHex = "0200000000000200c086fd6a620011010000000000000f00547261696e696e6741636164656d791000547261696e696e672041636164656d79250068747470733a2f2f77696b692e6578616d706c652f547261696e696e675f41636164656d79060046616e646f6d01000f00010200001700010103000a000f004b696c6c20313020647275646765731d0000080f790000150052657475726e20746f207468652047726565746572270001002200b4a90000a9420080cc420000a04100000f0041636164656d7920477265657465720000";
        internal const string GoldenV2TrackerTwoRewardLinesHex = "0200000000000100c086fd6a7a0041020000000000000a0057616c6b5f41626f75740a0057616c6b2041626f75741f0068747470733a2f2f77696b692e6578616d706c652f57616c6b5f41626f7574000014000000020101020d0033302c3030302c3030302058501e004f6e65206f6620323a20426c61636b20526f62652c2052656420526f626515000104110057616c6b20746865206f6c6420726f61640000";
        internal const string GoldenV2LogHex = "0200000001000200c086fd6a000002002f00230101000f00000000000f00547261696e696e6741636164656d791000547261696e696e672041636164656d79010122000c0228003c00d094fd6a09004d6974655f4d617a6509004d697465204d617a650200";
        internal const string GoldenV2QuestStartedHex = "0200000003000000c086fd6a1f000c00486976655f436c65616e75700c004869766520436c65616e7570140003";
        internal const string GoldenV2RequestListHex = "01000000080000000000";
        internal const string GoldenV2ListReplyHex = "0200000001000200c086fd6a000001002f00230101000f00000000000f00547261696e696e6741636164656d791000547261696e696e672041636164656d79010122000c0228003c00d094fd6a09004d6974655f4d617a6509004d697465204d617a650200";

        private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

        /// <summary>The Training Academy v1 sample with a v2 tail: levels 1 to 15, Once, reward Unknown, no lines.</summary>
        internal static QuestTrackerView TrackerNoRewardLines() => QuestTrackerWireTests.CounterNpcBeam() with
        {
            LevelMin = 1,
            LevelMax = 15,
            Kind = QuestKind.Once,
            Reward = QuestRewardBlock.Unknown,
        };

        /// <summary>The Walk About v1 sample with a v2 tail: levels 20 to 0, Daily, reward Derived (Random), two lines.</summary>
        internal static QuestTrackerView TrackerTwoRewardLines() => QuestTrackerWireTests.ManualFinish() with
        {
            LevelMin = 20,
            LevelMax = 0,
            Kind = QuestKind.Daily,
            Reward = new QuestRewardBlock(QuestRewardStatus.Derived, QuestRewardFlags.Random, new[] { "30,000,000 XP", "One of 2: Black Robe, Red Robe" }),
        };

        internal static QuestLogPageView V2Log() => new QuestLogPageView(0, 2, new[]
        {
            new QuestLogEntryView(QuestLogFlags.Primary | QuestLogFlags.Started | QuestLogFlags.Eligible, QuestTier.A, 1, 15, 0, "TrainingAcademy", "Training Academy",
                QuestKind.Once, QuestLogFlags2.MaxSolvesReached),
            new QuestLogEntryView(QuestLogFlags.Complete | QuestLogFlags.Cooldown, QuestTier.B, 40, 60, 1795003600, "Mite_Maze", "Mite Maze",
                QuestKind.Daily, 0),
        });

        internal static QuestLogPageView V2ListReply() => new QuestLogPageView(0, 1, V2Log().Entries);

        internal static QuestStartedView Started() => new QuestStartedView("Hive_Cleanup", "Hive Cleanup", 20, QuestKind.Repeatable);

        [TestMethod]
        public void V2Tracker_NoRewardLines_MatchesTheGoldenHex()
            => Assert.AreEqual(GoldenV2TrackerNoRewardLinesHex, Hex(QuestTrackerWire.EncodeTracker(Now, TrackerNoRewardLines(), 2)));

        [TestMethod]
        public void V2Tracker_TwoRewardLines_MatchesTheGoldenHex()
            => Assert.AreEqual(GoldenV2TrackerTwoRewardLinesHex, Hex(QuestTrackerWire.EncodeTracker(Now, TrackerTwoRewardLines(), 2)));

        [TestMethod]
        public void V2Log_MatchesTheGoldenHex()
            => Assert.AreEqual(GoldenV2LogHex, Hex(QuestTrackerWire.EncodeLog(Now, V2Log(), 2)));

        [TestMethod]
        public void V2ListReply_MatchesTheGoldenHex()
            => Assert.AreEqual(GoldenV2ListReplyHex, Hex(QuestTrackerWire.EncodeLog(Now, V2ListReply(), 2)));

        [TestMethod]
        public void V2QuestStarted_MatchesTheGoldenHex()
            => Assert.AreEqual(GoldenV2QuestStartedHex, Hex(QuestTrackerWire.EncodeQuestStarted(Now, Started())));

        [TestMethod]
        public void V2Request_List_MatchesTheGoldenHex_AndParses()
        {
            var bytes = Convert.FromHexString(GoldenV2RequestListHex);
            Assert.IsTrue(QuestTrackerWire.TryParseRequest(bytes, out var r));
            Assert.AreEqual(QuestTrackerOp.List, r.Op);
            Assert.AreEqual(8, (int)QuestTrackerOp.List);
            Assert.AreEqual(0, r.Page);
            Assert.AreEqual("", r.QuestId);
        }

        [TestMethod]
        public void V1Encoding_OfAV2View_IsByteIdenticalToTheV1Golden()
        {
            // The v2 fields never leak into a v1 session: the same view encoded as v1 is the v1 golden.
            Assert.AreEqual(QuestTrackerWireTests.GoldenTrackerCounterNpcBeamHex, Hex(QuestTrackerWire.EncodeTracker(Now, TrackerNoRewardLines())));
            Assert.AreEqual(QuestTrackerWireTests.GoldenTrackerCounterNpcBeamHex, Hex(QuestTrackerWire.EncodeTracker(Now, TrackerNoRewardLines(), 1)));
            Assert.AreEqual(QuestTrackerWireTests.GoldenLogHex, Hex(QuestTrackerWire.EncodeLog(Now, new QuestLogPageView(0, 2, V2Log().Entries))));
            Assert.AreEqual(QuestTrackerWireTests.GoldenDisabledHex, Hex(QuestTrackerWire.EncodeDisabled(Now, 1)));
        }

        [TestMethod]
        public void V2Header_CarriesVersion2_AndTheKindByte()
        {
            Assert.AreEqual(2u, BinaryPrimitives.ReadUInt32LittleEndian(QuestTrackerWire.EncodeTracker(Now, TrackerNoRewardLines(), 2)));
            Assert.AreEqual(2u, BinaryPrimitives.ReadUInt32LittleEndian(QuestTrackerWire.EncodeDisabled(Now, 2)));

            var started = QuestTrackerWire.EncodeQuestStarted(Now, Started());
            Assert.AreEqual(2u, BinaryPrimitives.ReadUInt32LittleEndian(started));
            Assert.AreEqual(3, started[4], "kind 3");
            Assert.AreEqual(0, BinaryPrimitives.ReadUInt16LittleEndian(started.AsSpan(6)), "count 0");
            Assert.AreEqual(4, (int)QuestTrackerKind.Stamps);
        }

        [TestMethod]
        public void V2QuestBlockTail_DecodesIndependentlyOfTheEncoder()
        {
            var b = QuestTrackerWire.EncodeTracker(Now, TrackerTwoRewardLines(), 2);
            var (blockEnd, tail) = TailOfQuestBlock(b);

            Assert.AreEqual(20, BinaryPrimitives.ReadUInt16LittleEndian(tail));
            Assert.AreEqual(0, BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(2)));
            Assert.AreEqual(2, tail[4], "Daily");
            Assert.AreEqual(1, tail[5], "Derived");
            Assert.AreEqual(1, tail[6], "Random");
            Assert.AreEqual(2, tail[7], "two lines");

            var p = 8;
            var lines = new List<string>();

            for (var i = 0; i < 2; i++)
            {
                var n = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(p));
                lines.Add(Encoding.UTF8.GetString(tail.AsSpan(p + 2, n)));
                p += 2 + n;
            }

            CollectionAssert.AreEqual(new[] { "30,000,000 XP", "One of 2: Black Robe, Red Robe" }, lines);
            Assert.AreEqual(tail.Length, p, "the lines end the block");
            Assert.IsTrue(blockEnd > 0);
        }

        [TestMethod]
        public void RewardLines_AreCappedAtFourLines_AndSixtyFourBytesEach()
        {
            var long65 = new string('a', 70);
            var view = TrackerNoRewardLines() with
            {
                Reward = new QuestRewardBlock(QuestRewardStatus.Derived, 0, new[] { long65, "2", "3", "4", "5" }),
            };

            var (_, tail) = TailOfQuestBlock(QuestTrackerWire.EncodeTracker(Now, view, 2));
            Assert.AreEqual(4, tail[7], "at most 4 lines");
            Assert.AreEqual(64, BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(8)), "at most 64 bytes");
        }

        [TestMethod]
        public void V2Tail_RefusesUndefinedBits()
        {
            Assert.ThrowsExactly<ArgumentException>(() => QuestTrackerWire.EncodeTracker(Now, TrackerNoRewardLines() with { Kind = (QuestKind)4 }, 2));
            Assert.ThrowsExactly<ArgumentException>(() => QuestTrackerWire.EncodeTracker(Now,
                TrackerNoRewardLines() with { Reward = new QuestRewardBlock(QuestRewardStatus.Derived, (QuestRewardFlags)8, Array.Empty<string>()) }, 2));
            Assert.ThrowsExactly<ArgumentException>(() => QuestTrackerWire.EncodeLog(Now, new QuestLogPageView(0, 1, new[]
            {
                new QuestLogEntryView(0, QuestTier.A, 0, 0, 0, "a", "A", QuestKind.Once, (QuestLogFlags2)2),
            }), 2));
            Assert.ThrowsExactly<ArgumentException>(() => QuestTrackerWire.EncodeQuestStarted(Now, Started(), 1));
        }

        [TestMethod]
        public void V2LogEntry_TailIsTheLastTwoBytes_OfEachEntry()
        {
            var b = QuestTrackerWire.EncodeLog(Now, V2Log(), 2);
            var p = QuestTrackerWire.HeaderLength + 4;
            var kinds = new List<(byte Kind, byte Flags2)>();

            for (var i = 0; i < 2; i++)
            {
                var n = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(p));
                kinds.Add((b[p + 2 + n - 2], b[p + 2 + n - 1]));
                p += 2 + n;
            }

            CollectionAssert.AreEqual(new[] { ((byte)1, (byte)1), ((byte)2, (byte)0) }, kinds);
            Assert.AreEqual(b.Length, p);
        }

        [TestMethod]
        public void ContractDoc_CarriesTheV2GoldenHex()
        {
            var doc = PooledLootSourceText.ReadRaw("Docs/WebClient/quest-tracker-v2.md").Replace("\r\n", "\n");
            var fenced = new HashSet<string>();
            var inFence = false;

            foreach (var raw in doc.Split('\n'))
            {
                var line = raw.Trim();

                if (line.StartsWith("```", StringComparison.Ordinal))
                {
                    inFence = !inFence;
                    continue;
                }

                if (inFence)
                    fenced.Add(line);
            }

            foreach (var (name, hex) in new[]
            {
                ("v2 tracker no reward lines", GoldenV2TrackerNoRewardLinesHex),
                ("v2 tracker two reward lines", GoldenV2TrackerTwoRewardLinesHex),
                ("v2 log", GoldenV2LogHex),
                ("v2 quest started", GoldenV2QuestStartedHex),
                ("v2 request list", GoldenV2RequestListHex),
                ("v2 list reply", GoldenV2ListReplyHex),
            })
                Assert.IsTrue(fenced.Contains(hex), name + " golden is a whole line of a fenced block");

            Assert.IsFalse(doc.Contains((char)0x2013) || doc.Contains((char)0x2014), "ASCII hyphens only");
        }

        /// <summary>The tail bytes (after the attribution string) of a tracker's quest block, found by walking the v1 strings.</summary>
        private static (int BlockEnd, byte[] Tail) TailOfQuestBlock(byte[] b)
        {
            var blockLen = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(QuestTrackerWire.HeaderLength));
            var start = QuestTrackerWire.HeaderLength + 2;
            var p = start + 8;

            for (var i = 0; i < 4; i++)
                p += 2 + BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(p));

            var end = start + blockLen;
            return (end, b.AsSpan(p, end - p).ToArray());
        }
    }
}
