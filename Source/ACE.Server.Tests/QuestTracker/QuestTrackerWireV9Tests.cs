using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Text;

using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>The v9 random offer (kind 9), byte for byte against the goldens of Docs/WebClient/quest-tracker-v9.md.</summary>
    [TestClass]
    public class QuestTrackerWireV9Tests
    {
        private const uint N = 1_795_000_000;

        internal const string OfferGolden =
            "0900000009000100c086fd6a570001500000000b0053616d706c6551756573740c0053616d706c652051756573743c000000010101020d0033302c3030302c3030302058501e004f6e65206f6620323a20426c61636b20526f62652c2052656420526f6265";

        internal const string PendingGolden =
            "0900000009000100c086fd6a2600063200f4010a0053616d706c6548756e740b0053616d706c652048756e743200000003000000";

        internal const string UpdateGolden =
            "0900000009000100c086fd6a26000e3200f4010a0053616d706c6548756e740b0053616d706c652048756e743200000003020000";

        private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

        private static RandomOfferView Sample(RandomOfferFlags flags, QuestRewardStatus status)
            => new(flags, 50, 500, "SampleHunt", "Sample Hunt", 50, 0, QuestKind.Repeatable, new QuestRewardBlock(status, 0, Array.Empty<string>()));

        [TestMethod]
        public void AnExclusiveOffer_IsTheGolden()
        {
            var view = new RandomOfferView(RandomOfferFlags.Exclusive, 80, 0, "SampleQuest", "Sample Quest", 60, 0, QuestKind.Once,
                new QuestRewardBlock(QuestRewardStatus.Derived, QuestRewardFlags.Random, new[] { "30,000,000 XP", "One of 2: Black Robe, Red Robe" }));

            Assert.AreEqual(OfferGolden, Hex(QuestTrackerWire.EncodeRandomOffer(N, view)));
        }

        [TestMethod]
        public void APendingGroupKillTask_IsTheGolden_AndSoIsItsUpdate()
        {
            var flags = RandomOfferFlags.Group | RandomOfferFlags.KillTask;

            Assert.AreEqual(6, (byte)flags);
            Assert.AreEqual(PendingGolden, Hex(QuestTrackerWire.EncodeRandomOffer(N, Sample(flags, QuestRewardStatus.Pending))));
            Assert.AreEqual(14, (byte)(flags | RandomOfferFlags.Update));
            Assert.AreEqual(UpdateGolden, Hex(QuestTrackerWire.EncodeRandomOffer(N, Sample(flags | RandomOfferFlags.Update, QuestRewardStatus.Unknown))));
        }

        [TestMethod]
        public void TheContractFile_HoldsTheseGoldens()
        {
            var text = File.ReadAllText(Path.Combine(ShippedGuides.RepoRoot(), "Docs", "WebClient", "quest-tracker-v9.md"));

            foreach (var golden in new[] { OfferGolden, PendingGolden, UpdateGolden })
                StringAssert.Contains(text, golden);
        }

        [TestMethod]
        public void OverCapStrings_AreCutOnACodePoint_AndTheBlockLengthCoversTheRest()
        {
            var long3 = new string('\u20ac', 80); // 3 bytes each
            var b = QuestTrackerWire.EncodeRandomOffer(N, new RandomOfferView(0, 1, 0, long3, long3, 1, 0, QuestKind.Unknown, null));

            Assert.AreEqual(b.Length - 14, BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(12)));
            var p = 19;

            foreach (var expected in new[] { 48, 63 })
            {
                var n = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(p));
                Assert.AreEqual(expected, n);
                _ = new UTF8Encoding(false, true).GetString(b, p + 2, n);
                p += 2 + n;
            }

            // A missing reward block is Unknown, with no lines.
            CollectionAssert.AreEqual(new byte[] { 1, 0, 0, 0, 0, 2, 0, 0 }, b.Skip(p).ToArray());
        }

        [TestMethod]
        public void BelowVersion9_AndAnUndefinedFlag_AreRefused()
        {
            for (uint v = 1; v < 9; v++)
            {
                var version = v;
                Assert.ThrowsExactly<ArgumentException>(() => QuestTrackerWire.EncodeRandomOffer(N, Sample(0, QuestRewardStatus.Unknown), version));
            }

            Assert.ThrowsExactly<ArgumentException>(() => QuestTrackerWire.EncodeRandomOffer(N, Sample((RandomOfferFlags)16, QuestRewardStatus.Unknown)));
        }

        [TestMethod]
        public void Negotiate_ClampsTo9()
        {
            Assert.AreEqual(9u, QuestTrackerWire.V9);
            Assert.AreEqual(10u, QuestTrackerWire.MaxVersion); // v10 raised it from 9 (quest-tracker-v10.md)
            Assert.AreEqual(9u, QuestTrackerWire.Negotiate(9));
            Assert.AreEqual(10u, QuestTrackerWire.Negotiate(11));
            Assert.AreEqual(8u, QuestTrackerWire.Negotiate(8));
            Assert.AreEqual(9, (byte)QuestTrackerKind.RandomOffer);
        }

        // ------------------------------------------------------------------ the v9 catalog: the v6 entries plus recommendedMax

        internal const string CatalogChunkGolden =
            "0900000006000200c086fd6a5f73769c754254180000010002009900000101000a000f000f7900000f00547261696e696e6741636164656d791000547261696e696e672041636164656d790f00536f63696574792047726565746572010100801000040d0033302c3030302c3030302058500d0052696e67206f66204d696768741e004f6e65206f6620323a20426c61636b20526f62652c2052656420526f62650e00506c757320352070797265616c7300010f0048000302280000003c000000000009004d6974655f4d617a6509004d697465204d617a65000000000000000000010f00547261696e696e6741636164656d79020c49126b1484386b0000";

        /// <summary>The hash bytes of the doc, <c>5f73769c75425418</c>, as the little-endian u64.</summary>
        private const ulong CatalogHashGolden = 0x185442759c76735fUL;

        private static QuestCatalogEntryView Academy() => QuestTrackerWireV5Tests.Academy() with { LevelRecMax = 15 };

        private static byte[][] Entries(uint version)
            => new[] { QuestTrackerWire.EncodeCatalogEntry(Academy(), version), QuestTrackerWire.EncodeCatalogEntry(QuestTrackerWireV5Tests.MiteMaze(), version) };

        [TestMethod]
        public void TheV9CatalogChunk_IsTheGolden_AndSoIsItsHash()
        {
            var entries = Entries(9);

            Assert.AreEqual(CatalogHashGolden, QuestTrackerWire.CatalogHash(entries));
            Assert.AreEqual(CatalogChunkGolden, Hex(QuestTrackerWire.EncodeCatalogChunk(N, CatalogHashGolden, 0, 1, 2, entries, 0, 2, 9)));
            StringAssert.Contains(File.ReadAllText(Path.Combine(ShippedGuides.RepoRoot(), "Docs", "WebClient", "quest-tracker-v9.md")), CatalogChunkGolden);
        }

        [TestMethod]
        public void AV9Entry_IsTheV6EntryPlusRecommendedMax_CountedByItsLength()
        {
            foreach (var (view, tail) in new[] { (Academy(), new byte[] { 15, 0 }), (QuestTrackerWireV5Tests.MiteMaze(), new byte[] { 0, 0 }) })
            {
                var six = QuestTrackerWire.EncodeCatalogEntry(view, 6);
                var nine = QuestTrackerWire.EncodeCatalogEntry(view, 9);

                Assert.AreEqual(BinaryPrimitives.ReadUInt16LittleEndian(six) + 2, BinaryPrimitives.ReadUInt16LittleEndian(nine), view.QuestId);
                Assert.AreEqual(nine.Length - 2, BinaryPrimitives.ReadUInt16LittleEndian(nine), view.QuestId);
                CollectionAssert.AreEqual(six.Skip(2).Concat(tail).ToArray(), nine.Skip(2).ToArray(), view.QuestId);
            }
        }

        [TestMethod]
        public void BelowV9_AnEntryNeverCarriesRecommendedMax()
        {
            for (var version = 3u; version <= 8; version++)
                CollectionAssert.AreEqual(QuestTrackerWire.EncodeCatalogEntry(QuestTrackerWireV5Tests.Academy(), version),
                    QuestTrackerWire.EncodeCatalogEntry(Academy(), version), $"v{version}");

            Assert.AreEqual(QuestTrackerWireV5Tests.GoldenHash, QuestTrackerWire.CatalogHash(Entries(8)), "the frozen v5 to v8 hash");
            Assert.AreEqual(QuestTrackerWireV5Tests.GoldenEntriesHex, Hex(Entries(8).SelectMany(e => e).ToArray()));
        }

        private static QuestGuide[] RangeAndNone() => new[]
        {
            Gd.Guide("Ranged", new[] { Gd.Step("one", Gd.Stamp("x")) }, levelRec: 10, levelRecMax: 15),
            Gd.Guide("Single", new[] { Gd.Step("one", Gd.Stamp("y")) }, levelRec: 20),
        };

        [TestMethod]
        public void TheSnapshot_GivesEachVersionItsOwnEntriesHashAndChunks()
        {
            var snap = QuestTrackerCatalog.Build(Gd.Catalog(RangeAndNone()), UnknownQuestRewardSource.Instance);
            var views = RangeAndNone().Select(g => QuestTrackerCatalog.EntryOf(g, UnknownQuestRewardSource.Instance.Get(g))).ToArray();

            CollectionAssert.AreEqual(new ushort[] { 15, 0 }, views.Select(v => v.LevelRecMax).ToArray());

            for (var version = 3u; version <= 9; version++)
            {
                var entries = views.Select(v => QuestTrackerWire.EncodeCatalogEntry(v, version)).ToArray();

                CollectionAssert.AreEqual(entries.SelectMany(e => e).ToArray(), snap.EntriesFor(version).SelectMany(e => e).ToArray(), $"v{version} entries");
                Assert.AreEqual(QuestTrackerWire.CatalogHash(entries), snap.HashFor(version), $"v{version} hash");
            }

            for (var version = 6u; version <= 8; version++)
            {
                Assert.AreSame(snap.EntriesV5, snap.EntriesFor(version));
                Assert.AreSame(snap.ChunksV5, snap.ChunksFor(version));
            }

            Assert.AreSame(snap.EntriesV9, snap.EntriesFor(9));
            Assert.AreSame(snap.ChunksV9, snap.ChunksFor(9));
            Assert.AreEqual(snap.HashV9, snap.HashFor(9));
            Assert.AreNotEqual(snap.HashFor(8), snap.HashFor(9));
        }

        [TestMethod]
        public void TheV9Chunks_ArePlannedOverTheLongerEntries()
        {
            var guides = Enumerable.Range(0, 600).Select(i => Gd.Guide($"G{i:000}", new[] { Gd.Step("one", Gd.Stamp("x")) })).ToArray();
            var snap = QuestTrackerCatalog.Build(Gd.Catalog(guides), UnknownQuestRewardSource.Instance);

            CollectionAssert.AreEqual(QuestTrackerWire.PlanChunks(snap.EntriesV9).ToArray(), snap.ChunksFor(9).ToArray());
            CollectionAssert.AreNotEqual(snap.ChunksFor(8).ToArray(), snap.ChunksFor(9).ToArray(), "control: the two plans differ for this catalog");

            foreach (var (start, count) in snap.ChunksFor(9))
                Assert.IsTrue(QuestTrackerWire.EncodeCatalogChunk(N, snap.HashFor(9), 0, 1, 600, snap.EntriesFor(9), start, count, 9).Length <= QuestTrackerWire.MaxChunkBytes);
        }

        /// <summary>A CatalogRequest with <paramref name="held"/>: the messages it was answered with.</summary>
        private static byte[][] Request(FeedRig rig, ulong held)
        {
            var before = rig.Sent.Count;
            rig.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.CatalogRequest, 0, "", held));
            return rig.Sent.Skip(before).ToArray();
        }

        private static ulong HashOf(byte[] message) => BinaryPrimitives.ReadUInt64LittleEndian(message.AsSpan(12));

        [TestMethod]
        public void ASessionIsSentAndAskedWithItsOwnVersionsCatalog()
        {
            var catalog = Gd.Catalog(RangeAndNone());
            var snap = QuestTrackerCatalog.Build(catalog, UnknownQuestRewardSource.Instance);

            foreach (var (version, other) in new[] { (8u, snap.HashFor(9)), (9u, snap.HashFor(8)) })
            {
                var rig = new FeedRig { Catalog = catalog };
                rig.Feed.SetClientVersion(version);
                rig.Tick();
                Assert.AreEqual(snap.HashFor(version), HashOf(rig.Sent.Last(b => b[4] == (byte)QuestTrackerKind.CatalogState)), $"v{version} announces its hash");

                var chunk = Request(rig, other).Single();
                Assert.AreEqual((byte)QuestTrackerKind.CatalogChunk, chunk[4], $"v{version}: the other version's hash is stale");
                CollectionAssert.AreEqual(QuestTrackerWire.EncodeCatalogChunk(BinaryPrimitives.ReadUInt32LittleEndian(chunk.AsSpan(8)), snap.HashFor(version), 0, 1, 2,
                    snap.EntriesFor(version), 0, 2, version), chunk, $"v{version} chunk");

                Assert.AreEqual((byte)QuestTrackerKind.CatalogState, Request(rig, snap.HashFor(version)).Single()[4], $"v{version}: its own hash is current");

                rig.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.StatusRequest, 0, "", snap.HashFor(version)));
                rig.Tick(600);
                Assert.AreEqual(snap.HashFor(version), HashOf(rig.Sent.Last(b => b[4] == (byte)QuestTrackerKind.Status)), $"v{version} status");
            }
        }

        [TestMethod]
        public void ATrackerUpdate_AtV9_IsTheV8BytesButTheVersion()
        {
            var view = new QuestTrackerView(QuestBlockFlags.HasQuest, QuestTier.A, 0, 0, "A", "A title", "", "",
                new[] { new QuestTrackerStepView(QuestStepState.Current, 0, 0, 0, 0, "one") }, null, 5, 0, QuestKind.Once);

            var eight = QuestTrackerWire.EncodeTracker(N, view, 8);
            var nine = QuestTrackerWire.EncodeTracker(N, view, 9);

            Assert.AreEqual(9u, BinaryPrimitives.ReadUInt32LittleEndian(nine));
            CollectionAssert.AreEqual(eight.Skip(4).ToArray(), nine.Skip(4).ToArray());
        }
    }
}
