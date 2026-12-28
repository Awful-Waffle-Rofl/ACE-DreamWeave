using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;

using ACE.Server.Entity;
using ACE.Server.Managers;
using ACE.Server.QuestStatus;
using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>
    /// Measures the v3 catalog and status cost at the size the live catalog is heading for. Needs the generated stubs
    /// (<c>python3 -I tools/quest-guides/gen_stubs.py --out DIR</c>): set QRW_STUBS_DIR to DIR. The two stub measurements are tagged Probe (the repo's
    /// category for measurement probes that are Inconclusive by default): the default test filter and CI's <c>TestCategory!=Probe</c> leave them out, so they do not count
    /// as silent skips in the test budget. Run them with <c>--filter "TestCategory=Probe&amp;FullyQualifiedName~QuestTrackerCatalogPerfTests"</c>.
    /// The numbers go to the test output (the measurement table in the review).
    /// </summary>
    [TestClass]
    public class QuestTrackerCatalogPerfTests
    {
        public TestContext TestContext { get; set; }

        [ClassInitialize]
        public static void ClassInit(TestContext _) => DefaultPropertyManager.LoadDefaultProperties();

        private sealed class ModelRewards : IQuestRewardSource
        {
            private readonly int mode; // 0 pending, 1 unknown, 2 typical, 3 worst case (4 full lines)
            public ModelRewards(int mode) => this.mode = mode;
            public int Epoch => 0;

            public QuestRewardBlock Get(QuestGuide guide)
            {
                switch (mode)
                {
                    case 0: return new QuestRewardBlock(QuestRewardStatus.Pending, 0, Array.Empty<string>());
                    case 1: return QuestRewardBlock.Unknown;
                    case 3: return new QuestRewardBlock(QuestRewardStatus.Derived, QuestRewardFlags.Random, Enumerable.Range(0, 4).Select(i => new string((char)('a' + i), 64)).ToArray(), 0x00108000);
                }

                // typical: a stable pseudo-random 1 to 4 lines of 20 to 60 characters
                var h = Math.Abs(guide.Id.GetHashCode());
                var n = 1 + h % 4;
                var lines = Enumerable.Range(0, n).Select(i => ("Reward line " + guide.Id + " " + new string('x', 60)).Substring(0, 20 + (h >> i) % 40)).ToArray();
                return new QuestRewardBlock(QuestRewardStatus.Derived, 0, lines, (uint)(h & 0x1FFFFFFF));
            }
        }

        private static string FindContentGuides()
        {
            var root = ShippedGuides.TryRepoRoot();

            return root == null ? null : Path.Combine(root, "Content", "quest-guides");
        }

        private static QuestGuideCatalog LoadBig(out string note, bool withRequires = false)
        {
            var stubs = Environment.GetEnvironmentVariable("QRW_STUBS_DIR");

            if (string.IsNullOrEmpty(stubs) || !Directory.Exists(stubs))
                Assert.Inconclusive("QRW_STUBS_DIR is not set (see the class comment).");

            var real = FindContentGuides();
            Assert.IsNotNull(real, "Content/quest-guides not found above the test output");

            var tmp = Path.Combine(Path.GetTempPath(), "qrw-perf-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmp);

            try
            {
                foreach (var f in Directory.GetFiles(real, "*.json"))
                    File.Copy(f, Path.Combine(tmp, Path.GetFileName(f)));

                var realCount = Directory.GetFiles(tmp, "*.json").Length;

                foreach (var f in Directory.GetFiles(stubs, "*.json"))
                {
                    var target = Path.Combine(tmp, Path.GetFileName(f));

                    if (!File.Exists(target))
                        File.Copy(f, target);
                }

                var gated = withRequires ? AddRequires(tmp, stubs) : 0;
                var catalog = QuestGuideCatalog.Load(tmp);
                note = $"{realCount} real files + {Directory.GetFiles(tmp, "*.json").Length - realCount} stub files copied; {catalog.Guides.Count} guides loaded, {catalog.DroppedFiles} dropped"
                    + (withRequires ? $"; {gated} stubs carry requires, {catalog.Guides.Count(g => g.RequiresGuides.Count > 0)} of them also requiresGuides" : "");
                return catalog;
            }
            finally
            {
                Directory.Delete(tmp, true);
            }
        }

        /// <summary>
        /// Rewrites every copied stub (not the real guides) so it carries a <c>requires</c> block, the way a prerequisite chain would: stub i needs the complete stamp of
        /// stub i-1 (in file order), every third one needs two stamps as an <c>anyOf</c>, and every fourth also names stub i-1 in <c>requiresGuides</c>. Acyclic by construction.
        /// Returns how many stubs were rewritten.
        /// </summary>
        private static int AddRequires(string tmp, string stubsDir)
        {
            var names = Directory.GetFiles(stubsDir, "*.json").Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal).ToArray();
            string prevId = null, prevStamp = null, prevPrevStamp = null;
            var n = 0;

            for (var i = 0; i < names.Length; i++)
            {
                var path = Path.Combine(tmp, names[i]);
                var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path)).AsObject();
                var id = node["id"].GetValue<string>();
                var stamp = node["complete"]["stamp"].GetValue<string>();

                if (prevStamp != null)
                {
                    var cond = i % 3 == 0 && prevPrevStamp != null
                        ? new System.Text.Json.Nodes.JsonObject { ["anyOf"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject { ["stamp"] = prevStamp }, new System.Text.Json.Nodes.JsonObject { ["stamp"] = prevPrevStamp }) }
                        : new System.Text.Json.Nodes.JsonObject { ["stamp"] = prevStamp };
                    node["requires"] = new System.Text.Json.Nodes.JsonArray(cond);

                    if (i % 4 == 0)
                        node["requiresGuides"] = new System.Text.Json.Nodes.JsonArray(prevId);

                    File.WriteAllText(path, node.ToJsonString());
                    n++;
                }

                prevPrevStamp = prevStamp;
                prevStamp = stamp;
                prevId = id;
            }

            return n;
        }

        private static double MedianMs(int runs, Action a)
        {
            var times = new List<double>();

            for (var i = 0; i < runs; i++)
            {
                var sw = Stopwatch.StartNew();
                a();
                times.Add(sw.Elapsed.TotalMilliseconds);
            }

            times.Sort();
            return times[times.Count / 2];
        }

        private static long Gzip(IEnumerable<byte[]> parts)
        {
            using var ms = new MemoryStream();

            using (var gz = new GZipStream(ms, CompressionLevel.Optimal, true))
                foreach (var p in parts)
                    gz.Write(p, 0, p.Length);

            return ms.Length;
        }

        [TestMethod]
        [TestCategory("Probe")]
        public void Measure_CatalogBytes_AndBuildTime()
        {
            var catalog = LoadBig(out var note);
            TestContext.WriteLine(note);
            Assert.IsTrue(catalog.Guides.Count > 1000, note);

            foreach (var (mode, label) in new[] { (0, "all Pending"), (1, "all Unknown"), (2, "typical lines"), (3, "worst case 4 x 64") })
            {
                var rewards = new ModelRewards(mode);
                var first = Stopwatch.StartNew();
                var snap = QuestTrackerCatalog.Build(catalog, rewards);
                var firstMs = first.Elapsed.TotalMilliseconds;
                var median = MedianMs(15, () => QuestTrackerCatalog.Build(catalog, rewards));

                var chunks = snap.Chunks.Select(c => QuestTrackerWire.EncodeCatalogChunk(1, snap.Hash, 0, (ushort)snap.Chunks.Count, (ushort)snap.Guides.Count, snap.Entries, c.Start, c.Count)).ToList();
                var raw = chunks.Sum(c => (long)c.Length);
                var gz = Gzip(chunks);

                TestContext.WriteLine($"catalog [{label}]: {snap.Guides.Count} guides, {raw:N0} bytes raw in {chunks.Count} chunks (largest {chunks.Max(c => c.Length):N0}), gzip {gz:N0} bytes; build first {firstMs:F1} ms, median {median:F2} ms");
                Assert.IsTrue(chunks.All(c => c.Length <= QuestTrackerWire.MaxChunkBytes));
            }
        }

        [TestMethod]
        [TestCategory("Probe")]
        public void Measure_StatusBuild_OnThePlayerThread()
        {
            var catalog = LoadBig(out var note);
            TestContext.WriteLine(note);

            var player = ACE.Server.Tests.QuestStatus.QuestStatusPlayerKit.BarePlayer();
            var cache = new ACE.Server.Tests.QuestStatus.FakeQuestCache();
            var guides = catalog.Guides.OrderBy(g => g.Id, StringComparer.Ordinal).ToArray();
            var rows = 0;

            for (var i = 0; i < guides.Length; i++)
            {
                var stamp = QuestTrackerEvaluator.CooldownStamp(guides[i]);

                if (stamp == null)
                    continue;

                cache.Cached(stamp, i % 3 == 0 ? 86400u : 604800u, i % 5 == 0 ? 1 : -1);

                // a third of the character's guides are done, some with a cooldown still running
                if (i % 3 == 0)
                {
                    ACE.Server.Tests.QuestStatus.QuestStatusPlayerKit.AddRow(player, stamp, 1, (uint)(ACE.Common.Time.GetUnixTime() - (i % 2 == 0 ? 1000 : 900000)));
                    rows++;
                }
            }

            var facts = new PlayerQuestStatusFacts(player, cache);
            var snap = QuestTrackerCatalog.Build(catalog, new ModelRewards(2));

            var firstSw = Stopwatch.StartNew();
            var records = QuestTrackerCatalog.BuildStatus(snap.Guides, facts, snap.Guides[0].Id, false);
            var firstMs = firstSw.Elapsed.TotalMilliseconds;

            var buildMs = MedianMs(25, () => QuestTrackerCatalog.BuildStatus(snap.Guides, facts, snap.Guides[0].Id, false));
            byte[] msg = null;
            var encodeMs = MedianMs(25, () => msg = QuestTrackerWire.EncodeStatus(1, snap.Hash, (ushort)records.Length, records, 0, records.Length));

            // The whole feed path: the warm check, the build and the encode, as SendStatus runs them.
            var stampList = QuestTrackerFeed.DistinctCooldownStamps(guides);
            var warmMs = MedianMs(25, () => cache.EnsureCached(QuestTrackerFeed.DistinctCooldownStamps(guides)));

            var groups = records.GroupBy(r => r.Group).ToDictionary(g => g.Key, g => g.Count());
            TestContext.WriteLine($"status: {records.Length} records, {msg.Length:N0} bytes (gzip {Gzip(new[] { msg }):N0}); {rows} character rows; build first {firstMs:F1} ms, median {buildMs:F2} ms; encode median {encodeMs:F3} ms; warm check ({stampList.Count} stamps) median {warmMs:F3} ms; groups {string.Join(", ", groups.Select(kv => kv.Key + "=" + kv.Value))}");

            Assert.AreEqual(snap.Guides.Count, records.Length);
        }

        /// <summary>
        /// One Random over the shipped guides for a character holding 2000 registry rows, on the player's thread: with a fitting quest not offered
        /// lately (nothing is evaluated), and at a level nothing fits (every guide is evaluated and asked whether it would pay).
        /// </summary>
        [TestMethod]
        [TestCategory("Probe")]
        public void Measure_RandomCandidates_OverTheShippedGuides_WithABigRegistry()
        {
            const int registry = 2000;

            var catalog = QuestGuideCatalog.Load(ShippedGuides.Folder());
            var tasks = KillTaskCatalog.Of(catalog);
            var player = ACE.Server.Tests.QuestStatus.QuestStatusPlayerKit.BarePlayer();
            ACE.Server.Tests.QuestStatus.QuestStatusPlayerKit.GiveBiota(player);
            var cache = new ACE.Server.Tests.QuestStatus.FakeQuestCache();
            var stamps = QuestTrackerFeed.DistinctCooldownStamps(catalog.Guides).ToList();

            foreach (var stamp in stamps.Concat(tasks.WorldStamps))
                cache.Cached(stamp, 86400u, -1);

            // A third of the cooldown stamps are held, long solved; the rest of the registry is other quests and their ledger rows.
            var held = stamps.Where((_, i) => i % 3 == 0).ToList();

            foreach (var stamp in held)
                ACE.Server.Tests.QuestStatus.QuestStatusPlayerKit.AddRow(player, stamp, 1, 1_000_000);

            for (var i = 0; i < registry - held.Count; i++)
                ACE.Server.Tests.QuestStatus.QuestStatusPlayerKit.AddRow(player, i % 2 == 0 ? $"Filler{i}" : QuestStamps.LedgerName($"Filler{i}"), 1, 1_000_000);

            var was = PropertyManager.GetBool("quest_stamps_enabled").Item;
            PropertyManager.ModifyBool("quest_stamps_enabled", true);

            try
            {
                var facts = new PlayerQuestStatusFacts(player, cache);
                Assert.IsTrue(facts.QuestStampsActive, "setup: the stamp preference runs");
                Assert.AreEqual(registry, player.QuestManager.GetQuests().Count, "setup");

                foreach (var level in new[] { 100, 2000 })
                {
                    player.Level = level;
                    List<QuestGuide> pool = null;
                    var sw = Stopwatch.StartNew();
                    pool = QuestRandomPicker.Candidates(catalog.Guides, facts, null, null, killTasks: tasks);
                    var first = sw.Elapsed.TotalMilliseconds;
                    var median = MedianMs(15, () => pool = QuestRandomPicker.Candidates(catalog.Guides, facts, null, null, killTasks: tasks));

                    TestContext.WriteLine($"PROBE Candidates level {level}: {catalog.Guides.Count} guides, {registry} rows, pool {pool.Count}; first {first:F1} ms, median {median:F1} ms");
                }
            }
            finally
            {
                PropertyManager.ModifyBool("quest_stamps_enabled", was);
            }

            Assert.Inconclusive("measurement only");
        }

        /// <summary>
        /// The v4 cost over stubs that carry <c>requires</c> (and some <c>requiresGuides</c>): the snapshot build with both encodings, and the status build with and
        /// without the Locked bit, so the extra cost of the Locked computation is the difference of the last two. Same character as
        /// <see cref="Measure_StatusBuild_OnThePlayerThread"/>, plus the prerequisite stamps held for the first third of the chain. Probe: needs QRW_STUBS_DIR.
        /// </summary>
        [TestMethod]
        [TestCategory("Probe")]
        public void Measure_StatusBuild_V3VersusV4_OverStubsWithRequires()
        {
            var catalog = LoadBig(out var note, withRequires: true);
            TestContext.WriteLine(note);

            var player = ACE.Server.Tests.QuestStatus.QuestStatusPlayerKit.BarePlayer();
            var cache = new ACE.Server.Tests.QuestStatus.FakeQuestCache();
            var guides = catalog.Guides.OrderBy(g => g.Id, StringComparer.Ordinal).ToArray();

            for (var i = 0; i < guides.Length; i++)
            {
                var stamp = QuestTrackerEvaluator.CooldownStamp(guides[i]);

                if (stamp == null)
                    continue;

                cache.Cached(stamp, i % 3 == 0 ? 86400u : 604800u, i % 5 == 0 ? 1 : -1);

                if (i % 3 == 0)
                    ACE.Server.Tests.QuestStatus.QuestStatusPlayerKit.AddRow(player, stamp, 1, (uint)(ACE.Common.Time.GetUnixTime() - (i % 2 == 0 ? 1000 : 900000)));
            }

            var facts = new PlayerQuestStatusFacts(player, cache);
            var rewards = new ModelRewards(2);
            var snap = QuestTrackerCatalog.Build(catalog, rewards);
            var gated = snap.Guides.Count(g => g.Requires.Count > 0);

            var buildMs = MedianMs(15, () => QuestTrackerCatalog.Build(catalog, rewards));
            var v3Ms = MedianMs(25, () => QuestTrackerCatalog.BuildStatus(snap.Guides, facts, snap.Guides[0].Id, false));
            var v4Ms = MedianMs(25, () => QuestTrackerCatalog.BuildStatus(snap.Guides, facts, snap.Guides[0].Id, false, includeLocked: true));

            var v3Records = QuestTrackerCatalog.BuildStatus(snap.Guides, facts, snap.Guides[0].Id, false);
            var v4Records = QuestTrackerCatalog.BuildStatus(snap.Guides, facts, snap.Guides[0].Id, false, includeLocked: true);
            var locked = v4Records.Count(r => (r.Flags & QuestStatusFlags.Locked) != 0);
            var v3Bytes = QuestTrackerWire.EncodeStatus(1, snap.Hash, (ushort)v3Records.Length, v3Records, 0, v3Records.Length, 3).Length;
            var v4Bytes = QuestTrackerWire.EncodeStatus(1, snap.HashV4, (ushort)v4Records.Length, v4Records, 0, v4Records.Length, 4).Length;

            TestContext.WriteLine($"{snap.Guides.Count} guides, {gated} gated, {locked} Locked for this character; catalog build (v3 and v4 encodings together) median {buildMs:F2} ms; "
                + $"v3 entries {snap.EntryBytes:N0} bytes in {snap.Chunks.Count} chunks, v4 entries {snap.EntriesV4.Sum(e => (long)e.Length):N0} bytes in {snap.ChunksV4.Count} chunks; "
                + $"status median v3 (no Locked) {v3Ms:F2} ms, v4 (Locked) {v4Ms:F2} ms; status message {v3Bytes:N0} bytes both");

            Assert.AreEqual(snap.Guides.Count, v4Records.Length);
            Assert.IsTrue(gated > 500, "the stubs carry requires");
            Assert.IsTrue(locked > 0, "some of the chain is Locked for this character");
            Assert.AreEqual(v3Bytes, v4Bytes);
        }

        /// <summary>
        /// The status build for a character who carries a real pack: 120 stacks in the main pack and a side pack, 360 registry rows, and 1,127 guides of which
        /// 800 carry have-item conditions (two each), so the item count is asked about 1,600 times. Runs everywhere (no stubs needed); the time goes to the test output and
        /// the only assertions are the counts, because a clock bound would flake on a loaded runner. The status request answers on the player's action queue, so
        /// this is the number that has to stay small.
        /// </summary>
        [TestMethod]
        public void Measure_StatusBuild_ForAPlayerWithAPackAndManyHaveItemGuides()
        {
            var player = ACE.Server.Tests.QuestStatus.QuestStatusPlayerKit.BarePlayer();
            var cache = new ACE.Server.Tests.QuestStatus.FakeQuestCache();

            // 120 stacks: 100 in the main pack, 20 worn. Wcids 5000..5119.
            for (var w = 0; w < 100; w++)
                ACE.Server.Tests.QuestStatus.QuestStatusPlayerKit.PutInMainPack(player, ACE.Server.Tests.FakeVaultWorld.MakeStack((uint)(5000 + w), 1 + w % 5, 100));

            for (var w = 100; w < 120; w++)
                ACE.Server.Tests.QuestStatus.QuestStatusPlayerKit.Wear(player, ACE.Server.Tests.FakeVaultWorld.MakeStack((uint)(5000 + w), 1, 100));

            var guides = new List<QuestGuide>();

            for (var i = 0; i < 1127; i++)
            {
                var id = "P" + i.ToString("D4");
                var steps = i % 10 < 7
                    ? new[] { Gd.Step("a", Gd.Item(5000 + i % 150, 1 + i % 3)), Gd.Step("b", Gd.Item(5000 + (i * 7) % 150, 2)), Gd.Step("c", Gd.Stamp(id + "C")) }
                    : new[] { Gd.Step("a", Gd.Stamp(id + "A")), Gd.Step("c", Gd.Stamp(id + "C")) };

                guides.Add(Gd.Guide(id, steps, complete: Gd.Stamp(id + "Done"), cooldownStamp: i % 2 == 0 ? "Cd" + id : null));
            }

            var rows = 0;

            for (var i = 0; i < guides.Count && rows < 360; i += 3)
            {
                var stamp = QuestTrackerEvaluator.CooldownStamp(guides[i]);
                cache.Cached(stamp, 86400u, -1);
                ACE.Server.Tests.QuestStatus.QuestStatusPlayerKit.AddRow(player, stamp, 1, (uint)(ACE.Common.Time.GetUnixTime() - 1000));
                rows++;
            }

            var facts = new PlayerQuestStatusFacts(player, cache);
            var sorted = guides.OrderBy(g => g.Id, StringComparer.Ordinal).ToArray();

            var first = Stopwatch.StartNew();
            var records = QuestTrackerCatalog.BuildStatus(sorted, facts, sorted[0].Id, false);
            var firstMs = first.Elapsed.TotalMilliseconds;
            var medianMs = MedianMs(25, () => QuestTrackerCatalog.BuildStatus(sorted, facts, sorted[0].Id, false));

            var haveItem = guides.Count(g => g.Steps.Any(s => s.Done is HasItemCondition));
            TestContext.WriteLine($"status build, {sorted.Length} guides ({haveItem} with have-item steps), {player.Inventory.Count} pack stacks + {player.EquippedObjects.Count} worn, {rows} registry rows: first {firstMs:F2} ms, median of 25 {medianMs:F2} ms");

            Assert.AreEqual(sorted.Length, records.Length);
            Assert.IsTrue(haveItem >= 700, "the sample is dominated by have-item guides");
        }
    }
}
