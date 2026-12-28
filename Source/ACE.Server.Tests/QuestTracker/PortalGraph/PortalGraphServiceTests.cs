using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using ACE.Server.QuestTracker.Portals;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Portals.Fx;

namespace ACE.Server.Tests.QuestTracker.Portals
{
    [TestClass]
    public class PortalGraphServiceTests
    {
        private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

        [TestMethod]
        public void BuildsInTheBackgroundOnceAndRetriesAfterAFailure()
        {
            var now = new DateTime(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);
            var calls = 0;
            var fail = true;
            var svc = new PortalGraphService(() =>
            {
                Interlocked.Increment(ref calls);
                if (fail) throw new InvalidOperationException("db down");
                return Graph(Edge(Holtburg, A));
            }, () => now, IsDungeon, () => true);

            _ = svc.Graph; // starts the background build
            svc.Ready.Wait(Wait);
            Assert.IsNull(svc.Graph, "a failed build is not published as an empty graph");
            Assert.IsTrue(svc.LastBuildFailed, "failed, and distinct from pending");
            Assert.AreEqual(1, calls);

            fail = false;
            Assert.IsNull(svc.Graph);
            svc.Ready.Wait(Wait);
            Assert.AreEqual(1, calls, "no retry before the cool-down");

            now = now.AddMinutes(6);
            _ = svc.Graph;
            svc.Ready.Wait(Wait);
            Assert.IsNotNull(svc.Graph);
            Assert.IsFalse(svc.LastBuildFailed);
            Assert.AreEqual(2, calls);

            var again = svc.Graph;
            Assert.AreSame(again, svc.Graph);
            Assert.AreEqual(2, calls, "a built graph is never rebuilt");
        }

        [TestMethod]
        public void PendingIsNotFailed()
        {
            var release = new ManualResetEventSlim(false);
            var svc = new PortalGraphService(() => { release.Wait(Wait); return Graph(); }, null, IsDungeon, () => true);

            Assert.IsNull(svc.Graph);
            Assert.IsFalse(svc.LastBuildFailed, "still building, not failed");

            release.Set();
            svc.Ready.Wait(Wait);
            Assert.IsNotNull(svc.Graph);
        }

        [TestMethod]
        public void CellDatMissing_NeverPublishes_ThenRecoversWhenItLoads()
        {
            var now = new DateTime(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);
            var dat = false;
            var loads = 0;
            var svc = new PortalGraphService(() => { Interlocked.Increment(ref loads); return Graph(Edge(Holtburg, A)); }, () => now, IsDungeon, () => dat);

            _ = svc.Graph;
            svc.Ready.Wait(Wait);

            Assert.IsNull(svc.Graph, "a graph classified without the dat would turn every pin into an X");
            Assert.IsTrue(svc.LastBuildFailed);
            Assert.AreEqual(0, loads, "the database is not even read while the dat is missing");

            dat = true;
            now = now.AddMinutes(6);
            _ = svc.Graph;
            svc.Ready.Wait(Wait);

            Assert.IsNotNull(svc.Graph);
            Assert.AreEqual(1, loads);
        }

        [TestMethod]
        public void TheClassifierIsWarmedOnTheBackgroundThread_BeforePublishing()
        {
            var caller = Environment.CurrentManagedThreadId;
            var threads = new List<int>();
            var warmed = new HashSet<ushort>();
            var svc = new PortalGraphService(() => Graph(Edge(Holtburg, A), Edge(A, B)), null, lb =>
            {
                lock (threads) { threads.Add(Environment.CurrentManagedThreadId); warmed.Add(lb); }
                return IsDungeon(lb);
            }, () => true);

            _ = svc.Graph;
            svc.Ready.Wait(Wait);

            Assert.IsNotNull(svc.Graph);
            CollectionAssert.AreEquivalent(new ushort[] { Holtburg, A, B }, warmed.ToArray(), "every landblock on an edge was classified before the graph was published");
            Assert.IsFalse(threads.Contains(caller), "the calling thread never classifies during the build");
        }

        [TestMethod]
        public void Invalidate_ForcesARebuildAtOnce()
        {
            var calls = 0;
            var svc = new PortalGraphService(() => { var n = Interlocked.Increment(ref calls); return n == 1 ? Graph() : Graph(Edge(Holtburg, A)); }, null, IsDungeon, () => true);

            _ = svc.Graph;
            svc.Ready.Wait(Wait);
            var first = svc.Graph;
            Assert.IsNotNull(first);
            Assert.AreEqual(0, first.EdgeCount);

            svc.Invalidate();
            svc.Ready.Wait(Wait);
            var second = svc.Graph;

            Assert.IsNotNull(second);
            Assert.AreNotSame(first, second);
            Assert.AreEqual(1, second.EdgeCount, "the rebuilt graph carries the new content");
            Assert.AreEqual(2, calls);
        }

        [TestMethod]
        public void Invalidate_AfterAFailure_RetriesWithoutWaitingForTheCoolDown()
        {
            var now = new DateTime(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);
            var fail = true;
            var svc = new PortalGraphService(() => { if (fail) throw new InvalidOperationException("down"); return Graph(); }, () => now, IsDungeon, () => true);

            _ = svc.Graph;
            svc.Ready.Wait(Wait);
            Assert.IsTrue(svc.LastBuildFailed);

            fail = false;
            svc.Invalidate();
            svc.Ready.Wait(Wait);

            Assert.IsNotNull(svc.Graph);
            Assert.IsFalse(svc.LastBuildFailed);
        }

        [TestMethod]
        public void Invalidate_DuringABuild_DiscardsTheStaleResult()
        {
            var entered = new ManualResetEventSlim(false);
            var release = new ManualResetEventSlim(false);
            var calls = 0;
            var svc = new PortalGraphService(() =>
            {
                var n = Interlocked.Increment(ref calls);
                if (n == 1)
                {
                    entered.Set();
                    release.Wait(Wait);
                    return Graph(); // the stale one
                }
                return Graph(Edge(Holtburg, A));
            }, null, IsDungeon, () => true);

            _ = svc.Graph;
            Assert.IsTrue(entered.Wait(Wait));
            svc.Invalidate();
            release.Set();
            svc.Ready.Wait(Wait);

            // the in-flight build finishes, notices it was superseded and rebuilds
            var deadline = DateTime.UtcNow + Wait;
            while (svc.Graph == null && DateTime.UtcNow < deadline)
                Thread.Sleep(10);

            Assert.IsNotNull(svc.Graph);
            Assert.AreEqual(1, svc.Graph.EdgeCount, "only the post-invalidation build is ever published");
            Assert.AreEqual(2, calls);
        }

        [TestMethod]
        public void Invalidate_LandingJustAfterABuildEnds_StillRebuilds()
        {
            var calls = 0;
            var hookRuns = 0;
            var svc = new PortalGraphService(() => { Interlocked.Increment(ref calls); return Graph(Edge(Holtburg, A)); }, null, IsDungeon, () => true);

            // the invalidation lands in the window after the build has decided its result but before its task returns
            svc.AfterBuildEnds = () =>
            {
                if (Interlocked.Increment(ref hookRuns) == 1)
                    svc.Invalidate();
            };

            _ = svc.Graph;

            // wait on the loader count only: reading Graph or Ready would itself restart a build and hide the bug
            var deadline = DateTime.UtcNow + Wait;
            while (Volatile.Read(ref calls) < 2 && DateTime.UtcNow < deadline)
                Thread.Sleep(10);

            Assert.AreEqual(2, Volatile.Read(ref calls), "the invalidation started a rebuild by itself");
            svc.Ready.Wait(Wait);
            Assert.IsNotNull(svc.Graph);
            Assert.AreEqual(2, calls, "and no more than one");
        }

        [TestMethod]
        public void ARetryBuildInFlight_ReadsAsPending_NotFailed()
        {
            var now = new DateTime(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);
            var fail = true;
            var release = new ManualResetEventSlim(false);
            var entered = new ManualResetEventSlim(false);
            var svc = new PortalGraphService(() =>
            {
                if (fail) throw new InvalidOperationException("db down");
                entered.Set();
                release.Wait(Wait);
                return Graph(Edge(Holtburg, A));
            }, () => now, IsDungeon, () => true);

            _ = svc.Graph;
            svc.Ready.Wait(Wait);
            Assert.IsTrue(svc.LastBuildFailed);

            fail = false;
            now = now.AddMinutes(6);
            _ = svc.Graph; // starts the retry
            Assert.IsTrue(entered.Wait(Wait));
            Assert.IsFalse(svc.LastBuildFailed, "while the retry is building the pin must say pending, not X");
            Assert.IsNull(svc.Graph);

            release.Set();
            svc.Ready.Wait(Wait);
            Assert.IsNotNull(svc.Graph);
            Assert.IsFalse(svc.LastBuildFailed);
        }

        [TestMethod]
        public void InvalidateAll_RebuildsTheGraphAndEmptiesTheRouteCache()
        {
            var calls = 0;
            var svc = new PortalGraphService(() => { Interlocked.Increment(ref calls); return Graph(Edge(Holtburg, A)); }, null, IsDungeon, () => true);
            var cache = new RouteCache();
            _ = svc.Graph;
            svc.Ready.Wait(Wait);
            var first = svc.Graph;
            cache.GetOrFind(first, A, 0, Out, IsDungeon);
            Assert.AreEqual(1, cache.Count);

            PortalGraphCaches.InvalidateAll(svc, cache);

            Assert.AreEqual(0, cache.Count, "the route cache is cleared");
            svc.Ready.Wait(Wait);
            var deadline = DateTime.UtcNow + Wait;
            while (svc.Graph == null && DateTime.UtcNow < deadline)
                Thread.Sleep(10);
            Assert.AreEqual(2, calls, "the graph was rebuilt");
            Assert.AreNotSame(first, svc.Graph);
        }

        /// <summary>
        /// The commands that change content must call the invalidation. A source scan, because the handlers need a live
        /// session and database; it fails if a call is removed from either file.
        /// </summary>
        [TestMethod]
        public void TheContentCommandsCallInvalidateAll()
        {
            var dir = new System.IO.DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !System.IO.File.Exists(System.IO.Path.Combine(dir.FullName, "ACE.Server", "Command", "Handlers", "RealmContentCommands.cs")))
                dir = dir.Parent;
            Assert.IsNotNull(dir, "walked up from the test directory without finding Source/ACE.Server");

            var handlers = System.IO.Path.Combine(dir.FullName, "ACE.Server", "Command", "Handlers");
            var realm = System.IO.File.ReadAllText(System.IO.Path.Combine(handlers, "RealmContentCommands.cs"));
            var dev = System.IO.File.ReadAllText(System.IO.Path.Combine(handlers, "DeveloperContentCommands.cs"));

            var realmCache = realm.IndexOf("CacheAllRealmLandblockRules()", StringComparison.Ordinal);
            var realmCall = realm.IndexOf("PortalGraphCaches.InvalidateAll()", realmCache, StringComparison.Ordinal);
            Assert.IsTrue(realmCache >= 0 && realmCall > realmCache, "/reload-realms invalidates after CacheAllRealmLandblockRules");

            var lbBlock = dev.IndexOf("Clearing landblock instance cache", StringComparison.Ordinal);
            Assert.IsTrue(lbBlock >= 0 && dev.IndexOf("PortalGraphCaches.InvalidateAll()", lbBlock, StringComparison.Ordinal) is var a && a > lbBlock && a < lbBlock + 400,
                "@clearcache landblock block invalidates");

            var weenieBlock = dev.IndexOf("Clearing weenie cache", StringComparison.Ordinal);
            Assert.IsTrue(weenieBlock >= 0 && dev.IndexOf("PortalGraphCaches.InvalidateAll()", weenieBlock, StringComparison.Ordinal) is var b && b > weenieBlock && b < weenieBlock + 2500,
                "@clearcache weenie block invalidates");
        }
    }
}
