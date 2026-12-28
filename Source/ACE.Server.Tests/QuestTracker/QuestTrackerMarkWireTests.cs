using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

using ACE.Server.QuestTracker;
using ACE.Server.Tests.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>
    /// Wire contract of the step marks (quest-tracker-v1.md, additive): request ops 6 MarkStep and 7 UnmarkStep, step flag bits 4 Markable and
    /// 5 Marked. The goldens are whole lines of the document, so a client built from the document and the server agree byte for byte.
    /// </summary>
    [TestClass]
    public class QuestTrackerMarkWireTests
    {
        private const uint Now = QuestTrackerWireTests.Now;

        internal const string GoldenTrackerMarkableMarkedHex = "0100000000000300c086fd6a490001010100000000000c00486976655f436c65616e75700c004869766520436c65616e7570210068747470733a2f2f77696b692e6578616d706c652f486976655f436c65616e7570000016000222120046696e6420746865207369646520646f6f721d000111010004001500436f6c6c6563742074686520666f7572206b657973120000000e004f70656e20746865207661756c740000";
        internal const string GoldenRequestMarkHex = "01000000060001000c00486976655f436c65616e7570";
        internal const string GoldenRequestUnmarkHex = "01000000070000000c00486976655f436c65616e7570";

        private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

        /// <summary>
        /// Quest "Hive_Cleanup" (tier A, flags HasQuest, current step 1), three steps and no pin. Step 1: Done, Optional and Marked, "Find the side door".
        /// Step 2: Current, Counter and Markable, 1 of 4, "Collect the four keys". Step 3: Todo, "Open the vault".
        /// </summary>
        internal static QuestTrackerView MarkableMarked() => new QuestTrackerView(
            QuestBlockFlags.HasQuest, QuestTier.A, 1, 0,
            "Hive_Cleanup", "Hive Cleanup", "https://wiki.example/Hive_Cleanup", "",
            new[]
            {
                new QuestTrackerStepView(QuestStepState.Done, QuestStepFlags.Optional | QuestStepFlags.Marked, 0, 0, 0, "Find the side door"),
                new QuestTrackerStepView(QuestStepState.Current, QuestStepFlags.Counter | QuestStepFlags.Markable, 1, 4, 0, "Collect the four keys"),
                new QuestTrackerStepView(QuestStepState.Todo, 0, 0, 0, 0, "Open the vault"),
            },
            null);

        private static byte[] BuildRequest(byte op, ushort page, string questId)
        {
            var id = Encoding.UTF8.GetBytes(questId);
            var b = new List<byte>();
            b.AddRange(BitConverter.GetBytes(1u));
            b.Add(op);
            b.Add(0);
            b.AddRange(BitConverter.GetBytes(page));
            b.AddRange(BitConverter.GetBytes((ushort)id.Length));
            b.AddRange(id);
            return b.ToArray();
        }

        [TestMethod]
        public void Tracker_MarkableAndMarked_MatchesTheGoldenHex()
            => Assert.AreEqual(GoldenTrackerMarkableMarkedHex, Hex(QuestTrackerWire.EncodeTracker(Now, MarkableMarked())));

        [TestMethod]
        public void Request_MarkStep_MatchesTheGoldenHex_AndParses()
        {
            var b = BuildRequest(6, 1, "Hive_Cleanup");
            Assert.AreEqual(GoldenRequestMarkHex, Hex(b));
            Assert.AreEqual(6, (byte)QuestTrackerOp.MarkStep);
            Assert.IsTrue(QuestTrackerWire.TryParseRequest(b, out var r));
            Assert.AreEqual(QuestTrackerOp.MarkStep, r.Op);
            Assert.AreEqual((ushort)1, r.Page, "page is the zero-based step index");
            Assert.AreEqual("Hive_Cleanup", r.QuestId);
        }

        [TestMethod]
        public void Request_UnmarkStep_MatchesTheGoldenHex_AndParses()
        {
            var b = BuildRequest(7, 0, "Hive_Cleanup");
            Assert.AreEqual(GoldenRequestUnmarkHex, Hex(b));
            Assert.AreEqual(7, (byte)QuestTrackerOp.UnmarkStep);
            Assert.IsTrue(QuestTrackerWire.TryParseRequest(b, out var r));
            Assert.AreEqual(QuestTrackerOp.UnmarkStep, r.Op);
            Assert.AreEqual((ushort)0, r.Page);
        }

        [TestMethod]
        public void Request_Ops13AndUp_AreStillDropped()
        {
            Assert.IsFalse(QuestTrackerWire.TryParseRequest(BuildRequest(13, 0, ""), out _), "op 8 is List (v2), ops 9 and 10 are v3, op 11 is v7, op 12 is v10");
            Assert.IsFalse(QuestTrackerWire.TryParseRequest(BuildRequest(255, 0, ""), out _));
        }

        [TestMethod]
        public void StepFlagBits_AreTheDocumentedValues()
        {
            Assert.AreEqual(16, (byte)QuestStepFlags.Markable);
            Assert.AreEqual(32, (byte)QuestStepFlags.Marked);
        }

        [TestMethod]
        public void AHiddenStep_NeverCarriesAMarkBit()
        {
            var view = MarkableMarked() with
            {
                Steps = new[]
                {
                    new QuestTrackerStepView(QuestStepState.Hidden, QuestStepFlags.Optional | QuestStepFlags.Markable | QuestStepFlags.Marked | QuestStepFlags.Counter | QuestStepFlags.Npc, 1, 4, 9, "secret"),
                },
            };

            var d = Decoded.Parse(QuestTrackerWire.EncodeTracker(Now, view));

            Assert.AreEqual(QuestStepFlags.Optional, d.Steps[0].Flags, "Optional is kept; Counter, Npc, Markable and Marked are dropped");
            Assert.AreEqual("", d.Steps[0].Text);
        }

        [TestMethod]
        public void EveryStepFlagBitIsDefined_BitSevenIsGuided()
        {
            Assert.AreEqual(128, (byte)QuestStepFlags.Guided);

            var all = (QuestStepFlags)0xFF;

            foreach (var bit in Enumerable.Range(0, 8))
                Assert.IsTrue(Enum.GetValues<QuestStepFlags>().Any(f => (byte)f == 1 << bit), "bit " + bit);

            var view = MarkableMarked() with { Steps = new[] { new QuestTrackerStepView(QuestStepState.Todo, all, 0, 0, 0, "x") } };
            QuestTrackerWire.EncodeTracker(Now, view);
        }

        [TestMethod]
        public void ContractDoc_CarriesTheMarkGoldens_AndTheNewVocabulary()
        {
            var doc = PooledLootSourceText.ReadRaw("Docs/WebClient/quest-tracker-v1.md").Replace("\r\n", "\n");
            var fenced = new HashSet<string>();
            var inFence = false;

            foreach (var raw in doc.Split('\n'))
            {
                var line = raw.Trim();

                if (line.StartsWith("```", StringComparison.Ordinal)) { inFence = !inFence; continue; }
                if (inFence) fenced.Add(line);
            }

            foreach (var (name, hex) in new[]
            {
                ("tracker markable and marked", GoldenTrackerMarkableMarkedHex),
                ("request mark", GoldenRequestMarkHex),
                ("request unmark", GoldenRequestUnmarkHex),
            })
                Assert.IsTrue(fenced.Contains(hex), name + " golden is a whole line of a fenced block");

            foreach (var word in new[] { "MarkStep", "UnmarkStep", "Markable", "Marked", "6 MarkStep", "7 UnmarkStep", "bit4 Markable", "bit5 Marked" })
                StringAssert.Contains(doc, word);
        }
    }
}
