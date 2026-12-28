using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>The v8 kill task message (kind 8), byte for byte against the goldens of Docs/WebClient/quest-tracker-v8.md.</summary>
    [TestClass]
    public class QuestTrackerWireV8Tests
    {
        private const uint N = 1_795_000_000;

        private const string ListGolden =
            "0800000008000300c086fd6a00014d0002028486fd6a000000000000000001000a0053616d706c6548756e740b0053616d706c652048756e740d0048756e7465722053616d706c650000220032000d0053616d706c65204f6c74686f69610002034886fd6a000000000000000002000c0053616d706c6543686f6963650d0053616d706c652043686f6963650d0048756e7465722043686f69636500000c0032000b005265642047726f6d6e6965000032000c00426c75652047726f6d6e69655a0003009485fd6a000000000000000001000c0053616d706c6554726f7068790d0053616d706c652054726f7068790000230047697665207468652074726f706869657320746f2074686520636f6c6c6563746f722e140014000000";

        private const string ChangeGolden =
            "0800000008000300c086fd6a00004d0004026686fd6abb86fd6afb9ffe6a01000a0053616d706c6548756e740b0053616d706c652048756e740d0048756e7465722053616d706c650000000032000d0053616d706c65204f6c74686f692400000000000000000000000000000000000c0053616d706c6543686f69636500000000000048000204c086fd6a0000000000000000010010002373616d706c656b696c6c636f756e740d0053616d706c652044727564676500000000030019000d0053616d706c6520447275646765";

        private const string EmptyGolden = "0800000008000000c086fd6a0001";

        private const string PartOneGolden =
            "0800000008000100c086fd6a00024d0002028486fd6a000000000000000001000a0053616d706c6548756e740b0053616d706c652048756e740d0048756e7465722053616d706c650000220032000d0053616d706c65204f6c74686f69";

        private const string PartTwoGolden =
            "0800000008000100c086fd6a0102610002034886fd6a000000000000000002000c0053616d706c6543686f6963650d0053616d706c652043686f6963650d0048756e7465722043686f69636500000c0032000b005265642047726f6d6e6965000032000c00426c75652047726f6d6e6965";

        private static KillTaskRowView Row(KillTaskState state, KillTaskRowFlags flags, uint touched, uint turnedIn, uint available, string id, string title,
            string npc, string text, params KillTaskCounterView[] counters)
            => new(state, flags, touched, turnedIn, available, id, title, npc, text, counters);

        private static KillTaskCounterView C(int have, int need, string label) => new((ushort)have, (ushort)need, label);

        private static readonly KillTaskRowView Hunt = Row(KillTaskState.InProgress, KillTaskRowFlags.Directions, N - 60, 0, 0,
            "SampleHunt", "Sample Hunt", "Hunter Sample", "", C(34, 50, "Sample Olthoi"));

        private static readonly KillTaskRowView Choice = Row(KillTaskState.InProgress, KillTaskRowFlags.AnyCounter | KillTaskRowFlags.Directions, N - 120, 0, 0,
            "SampleChoice", "Sample Choice", "Hunter Choice", "", C(12, 50, "Red Gromnie"), C(0, 50, "Blue Gromnie"));

        private static readonly KillTaskRowView Trophy = Row(KillTaskState.Ready, 0, N - 300, 0, 0,
            "SampleTrophy", "Sample Trophy", "", "Give the trophies to the collector.", C(20, 20, ""));

        private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

        [TestMethod]
        public void List_IsTheGolden()
        {
            var messages = QuestTrackerWire.EncodeKillTaskList(N, new[] { Hunt, Choice, Trophy });

            Assert.AreEqual(1, messages.Count);
            Assert.AreEqual(ListGolden, Hex(messages[0]));
        }

        [TestMethod]
        public void Change_IsTheGolden()
        {
            var rows = new[]
            {
                Row(KillTaskState.TurnedIn, KillTaskRowFlags.Directions, N - 90, N - 5, N + 71995, "SampleHunt", "Sample Hunt", "Hunter Sample", "",
                    C(0, 50, "Sample Olthoi")),
                Row(KillTaskState.Gone, 0, 0, 0, 0, "SampleChoice", "", "", ""),
                Row(KillTaskState.InProgress, KillTaskRowFlags.NoGuide, N, 0, 0, "#samplekillcount", "Sample Drudge", "", "", C(3, 25, "Sample Drudge")),
            };

            Assert.AreEqual(ChangeGolden, Hex(QuestTrackerWire.EncodeKillTaskChange(N, rows)));
        }

        private const string AnswerGolden =
            "0800000008000100c086fd6a00004d00010a00000000000000000000000001000a0053616d706c6548756e740b0053616d706c652048756e740d0048756e7465722053616d706c650000000032000d0053616d706c65204f6c74686f69";

        [TestMethod]
        public void AnAnswerToATrack_IsTheGolden()
        {
            var row = Row(KillTaskState.NotTaken, KillTaskRowFlags.Directions | KillTaskRowFlags.Asked, 0, 0, 0, "SampleHunt", "Sample Hunt", "Hunter Sample", "",
                C(0, 50, "Sample Olthoi"));
            var hex = Hex(QuestTrackerWire.EncodeKillTaskChange(N, new[] { row }));

            Assert.AreEqual(10, (byte)row.Flags);
            Assert.AreEqual(AnswerGolden, hex, "NOW=" + hex);
        }

        [TestMethod]
        public void AnEmptyList_IsOneMessage()
        {
            var messages = QuestTrackerWire.EncodeKillTaskList(N, Array.Empty<KillTaskRowView>());

            Assert.AreEqual(1, messages.Count);
            Assert.AreEqual(EmptyGolden, Hex(messages[0]));
        }

        /// <summary>The contract's two-message golden is one list cut after its first row, so the two halves are built from their rows and renumbered.</summary>
        [TestMethod]
        public void TwoParts_AreNumberedAsTheGolden()
        {
            var rows = new[] { Hunt, Choice }.Select(QuestTrackerWire.EncodeKillTaskRow).ToArray();
            var one = QuestTrackerWire.EncodeKillTaskList(N, new[] { Hunt })[0];
            var two = QuestTrackerWire.EncodeKillTaskList(N, new[] { Choice })[0];
            one[12] = 0;
            one[13] = 2;
            two[12] = 1;
            two[13] = 2;

            Assert.AreEqual(PartOneGolden, Hex(one));
            Assert.AreEqual(PartTwoGolden, Hex(two));
            Assert.AreEqual(Hex(rows[0]) + Hex(rows[1]), Hex(one).Substring(28) + Hex(two).Substring(28));
        }

        [TestMethod]
        public void TheContractFile_HoldsTheseGoldens()
        {
            var text = File.ReadAllText(Path.Combine(ShippedGuides.RepoRoot(), "Docs", "WebClient", "quest-tracker-v8.md"));

            foreach (var golden in new[] { ListGolden, ChangeGolden, AnswerGolden, EmptyGolden, PartOneGolden, PartTwoGolden })
                StringAssert.Contains(text, golden);
        }

        [TestMethod]
        public void OverCapStrings_AreCutOnACodePoint()
        {
            var long3 = new string('\u20ac', 80); // 3 bytes each
            var row = QuestTrackerWire.EncodeKillTaskRow(Row(KillTaskState.Ready, 0, 1, 0, 0, long3, long3, long3, long3, C(1, 1, long3)));

            var p = 18;
            var lengths = new List<int>();

            for (var i = 0; i < 5; i++)
            {
                if (i == 4)
                    p += 4; // have, need

                var n = BinaryPrimitives.ReadUInt16LittleEndian(row.AsSpan(p));
                _ = new UTF8Encoding(false, true).GetString(row, p + 2, n);
                lengths.Add(n);
                p += 2 + n;
            }

            CollectionAssert.AreEqual(new[] { 48, 63, 63, 159, 48 }, lengths);
            Assert.AreEqual(row.Length, p);
            Assert.AreEqual(row.Length - 2, BinaryPrimitives.ReadUInt16LittleEndian(row));
        }

        private static KillTaskRowView Largest(int i)
        {
            string Fill(int n) => new('x', n);

            return Row(KillTaskState.InProgress, 0, 1, 2, 3, i.ToString("D4") + Fill(60), Fill(70), Fill(70), Fill(170),
                Enumerable.Range(0, 8).Select(_ => C(1, 2, Fill(60))).ToArray());
        }

        private static List<string> Ids(IReadOnlyList<byte[]> messages)
        {
            var ids = new List<string>();

            foreach (var m in messages)
            {
                var p = 14;

                for (var i = 0; i < BinaryPrimitives.ReadUInt16LittleEndian(m.AsSpan(6)); i++)
                {
                    var length = BinaryPrimitives.ReadUInt16LittleEndian(m.AsSpan(p));
                    ids.Add(Encoding.UTF8.GetString(m, p + 2 + 18, 4));
                    p += 2 + length;
                }

                Assert.AreEqual(m.Length, p, "the count covers the whole message");
            }

            return ids;
        }

        [TestMethod]
        public void TwoHundredAndSixteenLargestRows_SplitUnderTheMessageCap()
        {
            var rows = Enumerable.Range(0, 216).Select(Largest).ToArray();
            var messages = QuestTrackerWire.EncodeKillTaskList(N, rows);

            Assert.IsTrue(messages.Count > 1);

            for (var i = 0; i < messages.Count; i++)
            {
                Assert.IsTrue(messages[i].Length <= 17920, $"message {i} is {messages[i].Length} bytes");
                Assert.AreEqual(i, messages[i][12], "part");
                Assert.AreEqual(messages.Count, messages[i][13], "parts");

                if (i < messages.Count - 1)
                    Assert.IsTrue(messages[i].Length + QuestTrackerWire.EncodeKillTaskRow(rows[0]).Length > 17920, "a part is filled before the next starts");
            }

            CollectionAssert.AreEqual(Enumerable.Range(0, 216).Select(i => i.ToString("D4")).ToArray(), Ids(messages));

            var changes = QuestTrackerWire.EncodeKillTaskChanges(N, rows);

            Assert.AreEqual(messages.Count, changes.Count);
            Assert.IsTrue(changes.All(m => m.Length <= 17920 && m[12] == 0 && m[13] == 0));
            CollectionAssert.AreEqual(Ids(messages), Ids(changes));
            Assert.ThrowsExactly<ArgumentException>(() => QuestTrackerWire.EncodeKillTaskChange(N, rows), "one change message refuses what does not fit it");
        }

        [TestMethod]
        public void MoreThan256ChangedRows_GoOutAsSeveralChanges()
        {
            var rows = Enumerable.Range(0, 600).Select(i => Row(KillTaskState.Gone, 0, 0, 0, 0, i.ToString("D4"), "", "", "")).ToArray();
            var changes = QuestTrackerWire.EncodeKillTaskChanges(N, rows);

            CollectionAssert.AreEqual(new[] { 256, 256, 88 }, changes.Select(m => (int)BinaryPrimitives.ReadUInt16LittleEndian(m.AsSpan(6))).ToArray());
            CollectionAssert.AreEqual(Enumerable.Range(0, 600).Select(i => i.ToString("D4")).ToArray(), Ids(changes));
        }

        [TestMethod]
        public void BelowVersion8_IsRefused()
        {
            for (uint v = 1; v < 8; v++)
            {
                var version = v;
                Assert.ThrowsExactly<ArgumentException>(() => QuestTrackerWire.EncodeKillTaskList(N, new[] { Hunt }, version));
                Assert.ThrowsExactly<ArgumentException>(() => QuestTrackerWire.EncodeKillTaskChange(N, new[] { Hunt }, version));
            }
        }

        [TestMethod]
        public void Negotiate_KeepsV8_AndV8ReadsTheV7Catalog()
        {
            Assert.AreEqual(10u, QuestTrackerWire.MaxVersion); // v10 raised it from 9 (quest-tracker-v10.md)
            Assert.AreEqual(8u, QuestTrackerWire.Negotiate(8));
            Assert.AreEqual(7u, QuestTrackerWire.Negotiate(7));

            var catalog = QuestTrackerCatalog.Build(Gd.Catalog(Gd.Guide("A", new[] { Gd.Step("one", Gd.Stamp("x")) })), UnknownQuestRewardSource.Instance);

            Assert.AreEqual(catalog.HashFor(7), catalog.HashFor(8));
        }
    }
}
