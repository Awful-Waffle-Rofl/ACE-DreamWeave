using System;
using System.IO;
using System.Linq;

using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>The v10 flags byte, placeMask and request op ChoosePart, byte for byte against the goldens of Docs/WebClient/quest-tracker-v10.md.</summary>
    [TestClass]
    public class QuestTrackerWireV10Tests
    {
        private const uint N = 1_795_000_000;

        internal const string AnyOrderGolden =
            "0a00000000000100c086fd6a340081010000000000000a00486f6c6c7951756573741200486f6c6c79204a6f6c6c792048656c7065720000000001000000010200000e0001000a0046696e642053616e746100005d00000204010a00486f6c6c7951756573740c00496e20616e79206f726465720c000000080050616765206f6e650c0002000800506167652074776f0e0001000a00506167652074687265650d00000009005061676520666f75720d000000";

        internal const string NoBlockGolden =
            "0a00000000000100c086fd6a340081010000000000000a00486f6c6c7951756573741200486f6c6c79204a6f6c6c792048656c7065720000000001000000010200000e0001000a0046696e642053616e746100000000";

        internal const string WrappedGolden =
            "0a00000000000100c086fd6a340081010000000000000a00486f6c6c7951756573741200486f6c6c79204a6f6c6c792048656c7065720000000001000000010200000e0001000a0046696e642053616e746100006a00000104000b00496e6e657253616d706c650c00496e6e65722053616d706c65110002000d00466574636820746865206b6579190001010100030011004465666561742074686520677561726473110000000d004f70656e2074686520646f6f7204000302000006000000";

        internal const string ChoosePartRequestGolden = "010000000c0001030a00486f6c6c795175657374";

        private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

        private static QuestTrackerStepView Part(QuestStepState state, string text) => new(state, 0, 0, 0, 0, text);

        private static QuestTrackerSubStepsView AnyOrderBlock() => new(0, 2, "HollyQuest", "In any order", new[]
        {
            Part(QuestStepState.Todo, "Page one"),
            Part(QuestStepState.Done, "Page two"),
            Part(QuestStepState.Current, "Page three"),
            Part(QuestStepState.Todo, "Page four"),
        }, AnyOrder: true, PlaceMask: 0b1101);

        private static QuestTrackerSubStepsView WrappedBlock() => QuestTrackerWireV6Tests.SubSteps() with { PlaceMask = 0b0110 };

        private static byte[] Encode(QuestTrackerSubStepsView sub, uint version)
            => QuestTrackerWire.EncodeTracker(N, QuestTrackerWireV5Tests.SampleTracker() with { SubSteps = sub }, version);

        [TestMethod]
        public void AnAnyOrderBlock_IsTheGolden() => Assert.AreEqual(AnyOrderGolden, Hex(Encode(AnyOrderBlock(), 10)));

        [TestMethod]
        public void NoBlock_IsTheGolden() => Assert.AreEqual(NoBlockGolden, Hex(Encode(null, 10)));

        [TestMethod]
        public void AWrappedBlock_IsTheGolden_WithFlagsZeroAndAMask()
        {
            Assert.AreEqual(WrappedGolden, Hex(Encode(WrappedBlock(), 10)));

            // The v6 block with the version raised and the mask appended inside subLen.
            var v9 = Encode(WrappedBlock(), 9);
            var v10 = Encode(WrappedBlock(), 10);
            Assert.AreEqual(v9.Length + 4, v10.Length);
            CollectionAssert.AreEqual(new byte[] { 6, 0, 0, 0 }, v10.TakeLast(4).ToArray());
        }

        [TestMethod]
        public void BelowVersion10_TheNewFieldsAreNeverWritten()
        {
            var plain = AnyOrderBlock() with { AnyOrder = false, PlaceMask = 0 };

            // The block exists from v6 (and the sample's SeasonClosed flag cannot be encoded below v5).
            for (uint v = 6; v < 10; v++)
                Assert.AreEqual(Hex(Encode(plain, v)), Hex(Encode(AnyOrderBlock(), v)), $"v{v}");

            // The frozen v6 golden, from a view that now carries the v10 fields.
            Assert.AreEqual(QuestTrackerWireV6Tests.GoldenTrackerWithSubStepsHex, Hex(Encode(WrappedBlock() with { AnyOrder = true }, 6)));
        }

        [TestMethod]
        public void TheChoosePartRequest_IsTheGolden()
        {
            Assert.IsTrue(QuestTrackerWire.TryParseRequest(Convert.FromHexString(ChoosePartRequestGolden), out var r));
            Assert.AreEqual(QuestTrackerOp.ChoosePart, r.Op);
            Assert.AreEqual(12, (byte)r.Op);
            Assert.AreEqual("HollyQuest", r.QuestId);
            Assert.AreEqual(0x0301, r.Page);

            QuestTrackerMarks.SplitPage(r.Page, 10, out var step, out var part);
            Assert.AreEqual(1, step);
            Assert.AreEqual(2, part);
        }

        [TestMethod]
        public void AMaskPastTheSentSteps_IsRefused()
        {
            Assert.ThrowsExactly<ArgumentException>(() => Encode(AnyOrderBlock() with { PlaceMask = 0b10000 }, 10));
        }

        [TestMethod]
        public void TheContractFile_HoldsTheseGoldens()
        {
            var text = File.ReadAllText(Path.Combine(ShippedGuides.RepoRoot(), "Docs", "WebClient", "quest-tracker-v10.md"));

            foreach (var golden in new[] { AnyOrderGolden, NoBlockGolden, WrappedGolden, ChoosePartRequestGolden })
                StringAssert.Contains(text, golden);
        }

        [TestMethod]
        public void Negotiate_ClampsTo10_AndV10ReadsTheV9Catalog()
        {
            Assert.AreEqual(10u, QuestTrackerWire.V10);
            Assert.AreEqual(10u, QuestTrackerWire.MaxVersion);
            Assert.AreEqual(10u, QuestTrackerWire.Negotiate(10));
            Assert.AreEqual(10u, QuestTrackerWire.Negotiate(11));
            Assert.AreEqual(9u, QuestTrackerWire.Negotiate(9));

            var catalog = QuestTrackerCatalog.Build(Gd.Catalog(Gd.Guide("A", new[] { Gd.Step("one", Gd.Stamp("x")) })), UnknownQuestRewardSource.Instance);

            Assert.AreEqual(catalog.HashFor(9), catalog.HashFor(10));
            Assert.AreSame(catalog.EntriesFor(9), catalog.EntriesFor(10));
            Assert.AreSame(catalog.ChunksFor(9), catalog.ChunksFor(10));
        }
    }
}
