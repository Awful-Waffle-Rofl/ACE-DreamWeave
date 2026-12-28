using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Common;
using ACE.Server.Managers.Analytics;

namespace ACE.Server.Tests
{
    /// <summary>
    /// The web client telemetry ingester: tail -> parse -> batched insert -> commit offset only after the insert.
    /// A temp dir stands in for the relay's volume and a FakeStore for ace_analytics.
    /// </summary>
    [TestClass]
    public class WebTelemetryIngesterTests
    {
        private static readonly DateTime Now = new DateTime(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc);

        private string dir;
        private string basePath;

        [TestInitialize]
        public void Setup()
        {
            dir = Path.Combine(Path.GetTempPath(), "webtelem-ingester-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            basePath = Path.Combine(dir, "first-minute.ndjson");
        }

        [TestCleanup]
        public void Teardown()
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
            // The Maintenance seams are process statics shared with SessionEventTests; leave them reset.
            AnalyticsManager.SetMaintenanceSeamsForTests(null, null, 0);
            AnalyticsManager.SetWebClientPruneSeamForTests(null, 180);
        }

        private sealed class FakeStore : IWebClientStore
        {
            public readonly List<int> BatchSizes = new List<int>();
            public readonly HashSet<string> Eids = new HashSet<string>();
            public int ThrowOnCalls;   // the next N calls throw before recording anything

            public int InsertIgnore(IReadOnlyList<WebClientFirstMinuteRow> rows)
            {
                if (ThrowOnCalls > 0)
                {
                    ThrowOnCalls--;
                    throw new InvalidOperationException("store down");
                }
                BatchSizes.Add(rows.Count);
                int inserted = 0;
                foreach (var r in rows)
                    if (Eids.Add(r.Eid))
                        inserted++;
                return inserted;
            }

            public void Prune(int retentionDays) { }
        }

        private static string Good(int n)
            => "{\"outcome\":\"first_minute\",\"eid\":\"abcdef" + n.ToString("D4") + "\",\"t\":\"2026-12-09T11:59:00Z\",\"entryIndex\":1}";

        private void Append(string path, params string[] lines)
            => File.AppendAllText(path, string.Concat(lines.Select(l => l + "\n")), new UTF8Encoding(false));

        private string TodayFile(WebTelemetryIngester ing) => ing.BasePath + "." + Now.ToString("yyyy-MM-dd");

        [TestMethod]
        public void Pass_StoreThrows_KeepsOffset_SameRowsRetriedNextPass()
        {
            var store = new FakeStore { ThrowOnCalls = 1 };
            var ing = new WebTelemetryIngester(basePath, store);
            Append(TodayFile(ing), Good(1), Good(2), Good(3));

            Assert.ThrowsExactly<InvalidOperationException>(() => ing.Pass(Now));
            Assert.AreEqual(0, ing.Inserted);

            ing.Pass(Now.AddSeconds(30));
            Assert.AreEqual(3, ing.Inserted);
            CollectionAssert.AreEqual(new[] { 3 }, store.BatchSizes);

            ing.Pass(Now.AddSeconds(60));
            Assert.AreEqual(3, ing.Inserted, "committed: nothing is re-read");
            Assert.AreEqual(1, store.BatchSizes.Count);
        }

        [TestMethod]
        public void Pass_CountsMalformedMissingEidWrongOutcome_InsertsRest()
        {
            var store = new FakeStore();
            var ing = new WebTelemetryIngester(basePath, store);
            Append(TodayFile(ing),
                Good(1),
                "{",
                "{\"outcome\":\"first_minute\",\"t\":\"2026-12-09T11:59:00Z\"}",
                "{\"outcome\":\"world_left\",\"eid\":\"abcdef0099\",\"t\":\"2026-12-09T11:59:00Z\"}");

            ing.Pass(Now);
            Assert.AreEqual(1, ing.Inserted);
            Assert.AreEqual(1, ing.Malformed);
            Assert.AreEqual(1, ing.MissingEid);
            Assert.AreEqual(1, ing.WrongOutcome);

            ing.Pass(Now.AddSeconds(30));
            ing.Pass(Now.AddSeconds(60));
            Assert.AreEqual(1, ing.Inserted);
            Assert.AreEqual(1, ing.Malformed);
            Assert.AreEqual(1, ing.MissingEid);
            Assert.AreEqual(1, ing.WrongOutcome);
        }

        [TestMethod]
        public void Pass_FragmentAndGluedLines_AreMalformed_AndNotSeenAgain()
        {
            var store = new FakeStore();
            var ing = new WebTelemetryIngester(basePath, store);
            // what the tail hands back after an overlong skip (a fragment) or a failed relay write (two objects glued)
            Append(TodayFile(ing),
                "xyz\"}",
                Good(1) + Good(2));

            ing.Pass(Now);
            Assert.AreEqual(2, ing.Malformed);
            Assert.AreEqual(0, ing.Inserted);
            Assert.AreEqual(0, store.BatchSizes.Count);

            ing.Pass(Now.AddSeconds(30));
            Assert.AreEqual(2, ing.Malformed, "offset advanced: the same lines are not counted again");
        }

        [TestMethod]
        public void Pass_OnlyBlankLines_OffsetStillCommitted_NotReread()
        {
            var store = new FakeStore();
            var ing = new WebTelemetryIngester(basePath, store);
            File.WriteAllText(TodayFile(ing), "\n\n\r\n\n");

            // the tail reports a chunk with zero lines that still advances EndOffset over the blanks
            var probe = new WebTelemetryFileTail(basePath).ReadNew(Now);
            Assert.AreEqual(1, probe.Count);
            Assert.AreEqual(0, probe[0].Lines.Count);

            ing.Pass(Now);

            Assert.AreEqual(0, store.BatchSizes.Count);
            Assert.AreEqual(0, ing.Tail.ReadNew(Now).Count, "the zero-line chunk was committed, so the blank bytes are not handed back");
        }

        [TestMethod]
        public void Pass_BatchesOf200()
        {
            var store = new FakeStore();
            var ing = new WebTelemetryIngester(basePath, store);
            Append(TodayFile(ing), Enumerable.Range(1, 450).Select(Good).ToArray());

            ing.Pass(Now);

            CollectionAssert.AreEqual(new[] { 200, 200, 50 }, store.BatchSizes);
            Assert.AreEqual(450, ing.Inserted);
        }

        [TestMethod]
        public void PassIfDue_Respects30Seconds()
        {
            var ing = new WebTelemetryIngester(basePath, new FakeStore());

            Assert.IsTrue(ing.PassIfDue(Now));
            Assert.IsFalse(ing.PassIfDue(Now.AddSeconds(29)));
            Assert.IsTrue(ing.PassIfDue(Now.AddSeconds(30)));
        }

        [TestMethod]
        public void PassIfDue_StoreThrows_StillWaits30SecondsBeforeRetry()
        {
            var store = new FakeStore { ThrowOnCalls = 1 };
            var ing = new WebTelemetryIngester(basePath, store);
            Append(TodayFile(ing), Good(1));

            Assert.ThrowsExactly<InvalidOperationException>(() => ing.PassIfDue(Now));
            Assert.IsFalse(ing.PassIfDue(Now.AddSeconds(1)), "lastPass is set before the pass runs");
            Assert.IsTrue(ing.PassIfDue(Now.AddSeconds(30)));
            Assert.AreEqual(1, ing.Inserted);
        }

        [TestMethod]
        public void CreateWebIngester_BlankPath_Null_SetPath_UsesIt()
        {
            var store = new FakeStore();
            Assert.IsNull(AnalyticsManager.CreateWebIngester(new GameConfiguration { WebTelemetryFile = "" }, store));
            Assert.IsNull(AnalyticsManager.CreateWebIngester(new GameConfiguration { WebTelemetryFile = "  " }, store));

            var ing = AnalyticsManager.CreateWebIngester(new GameConfiguration { WebTelemetryFile = "/telemetry/first-minute.ndjson" }, store);
            Assert.IsNotNull(ing);
            Assert.AreEqual("/telemetry/first-minute.ndjson", ing.BasePath);
        }

        [TestMethod]
        public void Maintenance_PrunesWebClientRows_WithConfiguredRetention()
        {
            var pruned = new List<int>();
            AnalyticsManager.SetMaintenanceSeamsForTests(() => new HashSet<uint>(), _ => { }, 30);
            AnalyticsManager.SetWebClientPruneSeamForTests(d => pruned.Add(d), AnalyticsManager.WebClientRetentionDays(new GameConfiguration()));

            AnalyticsManager.RunMaintenanceForTests(() => throw new InvalidOperationException());

            CollectionAssert.AreEqual(new[] { 180 }, pruned);
        }
    }
}
