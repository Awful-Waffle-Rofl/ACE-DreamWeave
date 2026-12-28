using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;

using ACE.Server.Managers;
using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>
    /// Contract v4 on the feed (Docs/WebClient/quest-tracker-v4.md): negotiation, the per-version catalog snapshot (a v3 session over a catalog whose guides carry
    /// requiresGuides is sent exactly the bytes it was sent before v4 existed), the entry tail, and status bit6 (Locked).
    /// </summary>
    [TestClass]
    public class QuestTrackerFeedV4Tests
    {
        [ClassInitialize]
        public static void ClassInit(TestContext _) => DefaultPropertyManager.LoadDefaultProperties();

        private sealed class Rewards : IQuestRewardSource
        {
            public int Epoch => 0;

            public QuestRewardBlock Get(QuestGuide guide)
                => new(QuestRewardStatus.Derived, 0, new[] { "A reward for " + guide.Id }, 0x8000);
        }

        private const byte LockedBit = 0x40;

        private static QuestGuide G(string id, string[] requiresGuides = null, QuestCondition[] requires = null)
            => Guide(id, new[] { Step("a", Stamp(id + "A")) }, complete: Stamp(id + "Done"), title: id + " Quest", levelMin: 1,
                giver: new QuestGuideGiver(1000 + id.Length, id + " Giver"), requires: requires, requiresGuides: requiresGuides);

        /// <summary>The same guides with every requiresGuides removed (what the catalog looked like before v4 existed, for the byte-identity checks).</summary>
        private static QuestGuide Plain(string id, QuestCondition[] requires = null) => G(id, null, requires);

        private static FeedRig Rig(uint version, QuestGuideCatalog catalog)
        {
            var rig = new FeedRig(rewards: new Rewards()) { Catalog = catalog };
            rig.Feed.SetClientVersion(version);
            rig.Tick();
            return rig;
        }

        private static QuestGuide[] Chain(bool withLinks)
        {
            QuestCondition[] flag = { Stamp("Flag") };
            return withLinks
                ? new[] { G("Base"), G("Mid", new[] { "Base" }, flag), G("Top", new[] { "Mid", "Base" }, flag), G("Free") }
                : new[] { Plain("Base"), Plain("Mid", flag), Plain("Top", flag), Plain("Free") };
        }

        /// <summary>Everything one session is sent for a Subscribe, a catalog fetch, and a status fetch with the character's stamps as given.</summary>
        private static List<byte[]> Session(uint version, QuestGuide[] guides, Action<FeedRig> facts = null)
        {
            var rig = Rig(version, QuestGuideCatalog.FromGuides(guides));
            facts?.Invoke(rig);

            if (version < 3)
                return rig.Sent;

            rig.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.CatalogRequest, 0, "", 0));
            var hash = BinaryPrimitives.ReadUInt64LittleEndian(rig.Sent.First(b => b[4] == (byte)QuestTrackerKind.CatalogState).AsSpan(12));
            rig.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.StatusRequest, 0, "", hash));
            rig.Tick(600);
            return rig.Sent;
        }

        /// <summary>The v4 chunks the session was sent, read with the v4 reader (every entry must end exactly at its tail).</summary>
        private static (ulong Hash, List<QuestTrackerWireV4Tests.ReadChunkV4Result> Chunks) CatalogOf(FeedRig rig)
        {
            var chunks = rig.Sent.Where(b => b[4] == (byte)QuestTrackerKind.CatalogChunk).Select(QuestTrackerWireV4Tests.ReadChunk).ToList();
            return (chunks[0].Hash, chunks);
        }

        /// <summary>The v3 chunks the session was sent, read with the frozen v3 reader (which refuses any byte past the reward lines).</summary>
        private static (ulong Hash, List<QuestTrackerWireV3Tests.ReadChunkResult> Chunks) CatalogOfV3(FeedRig rig)
        {
            var chunks = rig.Sent.Where(b => b[4] == (byte)QuestTrackerKind.CatalogChunk).Select(QuestTrackerWireV3Tests.ReadChunk).ToList();
            return (chunks[0].Hash, chunks);
        }

        // ------------------------------------------------------------------ v1, v2 and v3 are byte-identical

        [TestMethod]
        public void AV3Session_OverACatalogWithRequiresGuides_IsSentExactlyTheBytesOfTheSameCatalogWithoutThem()
        {
            Action<FeedRig> facts = r => r.Facts.Stamp("BaseDone").Stamp("MidA");

            var with = Session(3, Chain(true), facts);
            var without = Session(3, Chain(false), facts);

            Assert.IsTrue(with.Any(b => b[4] == (byte)QuestTrackerKind.CatalogChunk) && with.Any(b => b[4] == (byte)QuestTrackerKind.Status), "the control: chunks and a status were sent");
            Assert.AreEqual(without.Count, with.Count);

            for (var i = 0; i < with.Count; i++)
                CollectionAssert.AreEqual(without[i], with[i], $"message {i} (kind {with[i][4]})");

            Assert.IsTrue(with.All(b => BinaryPrimitives.ReadUInt32LittleEndian(b) == 3u), "every header says 3");
        }

        [TestMethod]
        public void AV3Session_GetsTheV3HashAndEntryBytes_AndNoLockedBit_OverAGateThatIsClosed()
        {
            var guides = Chain(true);
            var rig = Rig(3, QuestGuideCatalog.FromGuides(guides));
            rig.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.CatalogRequest, 0, "", 0));
            var (hash, chunks) = CatalogOfV3(rig);

            // The v3 hash is the hash of the v3 encoding of the same guides (the entries the v3 doc defines).
            var expected = QuestTrackerCatalog.Build(QuestGuideCatalog.FromGuides(guides), new Rewards());
            Assert.AreEqual(expected.Hash, hash);
            CollectionAssert.AreEqual(expected.Entries.ToList(), chunks.SelectMany(c => c.Raw).ToList(), new ByteComparer());
            Assert.AreNotEqual(expected.HashV4, hash, "v3 and v4 hashes differ");

            rig.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.StatusRequest, 0, "", hash));
            rig.Tick(600);
            var status = QuestTrackerWireV3Tests.ReadStatus(rig.Sent.Last(b => b[4] == (byte)QuestTrackerKind.Status));

            Assert.AreEqual(3u, status.Version);
            Assert.IsTrue(status.Records.All(r => (r.Flags & LockedBit) == 0), "bit 6 never appears on a v3 record, though Mid and Top are Locked");
        }

        private sealed class ByteComparer : System.Collections.IComparer
        {
            public int Compare(object x, object y) => ((byte[])x).AsSpan().SequenceEqual((byte[])y) ? 0 : 1;
        }

        [TestMethod]
        public void AV1AndAV2Session_AreUnaffected_ByRequiresGuides()
        {
            foreach (var version in new uint[] { 1, 2 })
            {
                var with = Session(version, Chain(true));
                var without = Session(version, Chain(false));

                Assert.AreEqual(without.Count, with.Count, $"v{version}");

                for (var i = 0; i < with.Count; i++)
                    CollectionAssert.AreEqual(without[i], with[i], $"v{version} message {i}");

                Assert.IsTrue(with.All(b => b[4] < 5), $"v{version}: no kind 5, 6 or 7");
            }
        }

        // ------------------------------------------------------------------ v4

        [TestMethod]
        public void AV4Session_IsAnsweredInVersion4_AndTheCatalogCarriesTheTailAndTheV4Hash()
        {
            var guides = Chain(true);
            var rig = Rig(4, QuestGuideCatalog.FromGuides(guides));
            Assert.AreEqual(4u, rig.Feed.WireVersion);

            var state = rig.Sent.Single(b => b[4] == (byte)QuestTrackerKind.CatalogState);
            Assert.AreEqual(4u, BinaryPrimitives.ReadUInt32LittleEndian(state));
            var expected = QuestTrackerCatalog.Build(QuestGuideCatalog.FromGuides(guides), new Rewards());
            Assert.AreEqual(expected.HashV4, BinaryPrimitives.ReadUInt64LittleEndian(state.AsSpan(12)), "the state carries the v4 hash");

            rig.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.CatalogRequest, 0, "", 0));
            var (hash, chunks) = CatalogOf(rig);
            Assert.AreEqual(expected.HashV4, hash);
            Assert.IsTrue(chunks.All(c => c.Version == 4u));
            CollectionAssert.AreEqual(expected.EntriesV4.ToList(), chunks.SelectMany(c => c.Raw).ToList(), new ByteComparer());

            var byId = chunks.SelectMany(c => c.Entries).ToDictionary(e => e.Id);
            CollectionAssert.AreEqual(new[] { "Mid", "Base" }, byId["Top"].RequiresGuides, "ids in file order");
            CollectionAssert.AreEqual(new[] { "Base" }, byId["Mid"].RequiresGuides);
            Assert.AreEqual(0, byId["Base"].RequiresGuides.Count);
            Assert.AreEqual(0, byId["Free"].RequiresGuides.Count);
        }

        [TestMethod]
        public void AV3HashOnAV4Session_IsStale_AndTheAnswerCarriesTheV4Hash()
        {
            var rig = Rig(4, QuestGuideCatalog.FromGuides(Chain(true)));
            var snap = QuestTrackerCatalog.Build(QuestGuideCatalog.FromGuides(Chain(true)), new Rewards());

            var before = rig.Sent.Count;
            rig.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.StatusRequest, 0, "", snap.Hash));
            Assert.AreEqual(before + 1, rig.Sent.Count);
            Assert.AreEqual((byte)QuestTrackerKind.CatalogState, rig.Last[4]);
            Assert.AreEqual(snap.HashV4, BinaryPrimitives.ReadUInt64LittleEndian(rig.Last.AsSpan(12)));

            // And the v4 hash is "unchanged" for a catalog request.
            before = rig.Sent.Count;
            rig.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.CatalogRequest, 0, "", snap.HashV4));
            Assert.AreEqual(before + 1, rig.Sent.Count);
            Assert.AreEqual((byte)QuestTrackerKind.CatalogState, rig.Last[4]);
        }

        [TestMethod]
        public void TheStatusBit6_IsLocked_ForAnUnmetGate_NeverForAnInProgressRun_OrAGuideWithoutRequires()
        {
            var rig = Rig(4, QuestGuideCatalog.FromGuides(Chain(true)));
            rig.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.CatalogRequest, 0, "", 0));
            var (hash, chunks) = CatalogOf(rig);
            var ids = chunks.SelectMany(c => c.Entries).Select(e => e.Id).ToList();

            ReadStatusById Status()
            {
                var before = rig.Sent.Count;
                rig.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.StatusRequest, 0, "", hash));
                rig.Tick(600);
                var s = QuestTrackerWireV3Tests.ReadStatus(rig.Sent.Skip(before).Single(b => b[4] == (byte)QuestTrackerKind.Status));
                Assert.AreEqual(4u, s.Version);
                Assert.AreEqual(hash, s.Hash);
                return new ReadStatusById(ids.Select((id, i) => (id, s.Records[i])).ToDictionary(x => x.id, x => x.Item2.Flags));
            }

            // Flag missing: Mid and Top are Locked; Base and Free (no requires) are not.
            var s1 = Status();
            Assert.IsTrue(s1.Locked("Mid") && s1.Locked("Top"));
            Assert.IsFalse(s1.Locked("Base") || s1.Locked("Free"));
            Assert.AreEqual(0, s1.Flags["Mid"] & ~(LockedBit | (byte)QuestStatusFlags.Eligible), "Locked is the only state bit set on a not-started gated guide");

            // Partway through Mid (its step is done, quest not complete): never Locked, even with the gate closed.
            rig.Facts.Stamp("MidA");
            var s2 = Status();
            Assert.IsFalse(s2.Locked("Mid"));
            Assert.AreNotEqual(0, s2.Flags["Mid"] & (byte)QuestStatusFlags.Started);
            Assert.IsTrue(s2.Locked("Top"));

            // Complete Mid with the gate still closed: a finished quest is never shown as Locked (owner ruling), even though tracking it again is refused.
            rig.Facts.Stamp("MidDone");
            var s3 = Status();
            Assert.IsFalse(s3.Locked("Mid"));
            Assert.AreNotEqual(0, s3.Flags["Mid"] & (byte)QuestStatusFlags.Complete);
            Assert.IsTrue(s3.Locked("Top"), "an unfinished gated guide is still Locked");

            // The flag arrives: nothing is Locked.
            rig.Facts.Stamp("Flag");
            var s4 = Status();
            Assert.IsFalse(ids.Any(s4.Locked));
        }

        [TestMethod]
        public void ACompleteGuide_IsNeverLocked_ByItsStamps_OrByTheDoneLatch_AndTrackingItAgainIsStillRefused()
        {
            var said = new List<string>();
            var rig = new FeedRig(rewards: new Rewards(), say: said.Add) { Catalog = QuestGuideCatalog.FromGuides(Chain(true)) };
            rig.Feed.SetClientVersion(4);
            rig.Tick();
            rig.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.CatalogRequest, 0, "", 0));
            var (hash, chunks) = CatalogOf(rig);
            var ids = chunks.SelectMany(c => c.Entries).Select(e => e.Id).ToList();

            Dictionary<string, byte> Flags()
            {
                var before = rig.Sent.Count;
                rig.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.StatusRequest, 0, "", hash));
                rig.Tick(600);
                var s = QuestTrackerWireV3Tests.ReadStatus(rig.Sent.Skip(before).Single(b => b[4] == (byte)QuestTrackerKind.Status));
                return ids.Select((id, i) => (id, s.Records[i].Flags)).ToDictionary(x => x.id, x => x.Flags);
            }

            // The tracked primary is latched done: its record reads Complete (the latch) and never Locked, though its gate is closed and its stamps are gone.
            rig.Primary = "v1|Top|done";
            var latched = Flags();
            Assert.AreNotEqual(0, latched["Top"] & (byte)QuestStatusFlags.Complete, "the latch makes the record Complete");
            Assert.AreNotEqual(0, latched["Top"] & (byte)QuestStatusFlags.Primary);
            Assert.AreEqual(0, latched["Top"] & LockedBit, "Complete + gate closed: no Locked bit");
            Assert.AreNotEqual(0, latched["Mid"] & LockedBit, "an unfinished gated guide next to it is still Locked");

            // Complete by its own stamp, no latch.
            rig.Primary = null;
            rig.Facts.Stamp("TopDone");
            Assert.AreEqual(0, Flags()["Top"] & LockedBit);

            // Server side the re-run is still refused: the status bit is display, the gate is the rule.
            rig.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.Track, 0, "Top"));
            rig.Tick(10);
            Assert.IsNull(rig.Primary);
            StringAssert.Contains(said.Single(), "Top Quest needs");
        }

        private sealed record ReadStatusById(Dictionary<string, byte> Flags)
        {
            public bool Locked(string id) => (Flags[id] & LockedBit) != 0;
        }

        [TestMethod]
        public void ChangingOnlyRequires_ChangesNoHash_ChangingRequiresGuides_ChangesOnlyTheV4Hash()
        {
            QuestTrackerCatalog.Build(QuestGuideCatalog.FromGuides(Chain(true)), new Rewards());

            QuestCatalogSnapshot Snap(params QuestGuide[] g) => QuestTrackerCatalog.Build(QuestGuideCatalog.FromGuides(g), new Rewards());

            var a = Snap(G("X", new[] { "Y" }, new QuestCondition[] { Stamp("F1") }), G("Y"));
            var otherRequires = Snap(G("X", new[] { "Y" }, new QuestCondition[] { Stamp("F2"), Stamp("F3") }), G("Y"));
            var otherLink = Snap(G("X", new[] { "Y", "Z" }, new QuestCondition[] { Stamp("F1") }), G("Y"));

            Assert.AreEqual(a.Hash, otherRequires.Hash);
            Assert.AreEqual(a.HashV4, otherRequires.HashV4, "requires is per character, in the status: no hash covers it");
            Assert.AreEqual(a.Hash, otherLink.Hash, "the v3 hash ignores requiresGuides");
            Assert.AreNotEqual(a.HashV4, otherLink.HashV4);
        }

        [TestMethod]
        public void ASessionThatChangesVersion_IsToldTheHashOfItsNewVersion()
        {
            var rig = Rig(3, QuestGuideCatalog.FromGuides(Chain(true)));
            var snap = QuestTrackerCatalog.Build(QuestGuideCatalog.FromGuides(Chain(true)), new Rewards());
            Assert.AreEqual(snap.Hash, BinaryPrimitives.ReadUInt64LittleEndian(rig.Sent.Single(b => b[4] == (byte)QuestTrackerKind.CatalogState).AsSpan(12)));

            rig.Feed.SetClientVersion(4);
            rig.Tick();
            var upgraded = rig.Sent.Last(b => b[4] == (byte)QuestTrackerKind.CatalogState);
            Assert.AreEqual(4u, BinaryPrimitives.ReadUInt32LittleEndian(upgraded));
            Assert.AreEqual(snap.HashV4, BinaryPrimitives.ReadUInt64LittleEndian(upgraded.AsSpan(12)));

            rig.Feed.SetClientVersion(3);
            rig.Tick();
            var downgraded = rig.Sent.Last(b => b[4] == (byte)QuestTrackerKind.CatalogState);
            Assert.AreEqual(3u, BinaryPrimitives.ReadUInt32LittleEndian(downgraded));
            Assert.AreEqual(snap.Hash, BinaryPrimitives.ReadUInt64LittleEndian(downgraded.AsSpan(12)));
        }

        [TestMethod]
        public void TheV4Chunks_StayWithinTheLimit_WhenEveryEntryCarriesFourMaxLengthIds()
        {
            var ids = Enumerable.Range(0, 4).Select(i => i + new string('x', 47)).ToArray();
            var guides = Enumerable.Range(0, 400).Select(i => G("G" + i.ToString("D4"), ids, new QuestCondition[] { Stamp("F") })).ToArray();
            var snap = QuestTrackerCatalog.Build(QuestGuideCatalog.FromGuides(guides), new Rewards());

            Assert.IsTrue(snap.ChunksV4.Count > snap.Chunks.Count, "the tail makes the v4 catalog bigger, so it needs more chunks");

            foreach (var (start, count) in snap.ChunksV4)
                Assert.IsTrue(QuestTrackerWire.EncodeCatalogChunk(1, snap.HashV4, 0, (ushort)snap.ChunksV4.Count, (ushort)guides.Length, snap.EntriesV4, start, count, 4).Length <= QuestTrackerWire.MaxChunkBytes);
        }
    }
}
