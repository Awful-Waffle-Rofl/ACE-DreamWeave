using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;

using ACE.Database.Models.World;
using ACE.Server.QuestStatus;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestStatus
{
    /// <summary>
    /// WorldQuestStatusQuestCache through its loader seam (the loader stands in for the synchronous EF query): bounded
    /// concurrency, in-flight dedupe, cache hits, and the failure retry.
    /// </summary>
    [TestClass]
    public class WorldQuestStatusQuestCacheTests
    {
        private static void WaitIdle(WorldQuestStatusQuestCache cache)
        {
            var sw = Stopwatch.StartNew();
            while (cache.InFlightCount > 0 && sw.Elapsed < TimeSpan.FromSeconds(20))
                Thread.Sleep(5);

            Assert.AreEqual(0, cache.InFlightCount, "the background loads finished");
        }

        [TestMethod]
        public void FiftyDistinctMisses_NeverRunMoreThanFourLoadsAtOnce()
        {
            var current = 0;
            var max = 0;
            var calls = 0;

            var cache = new WorldQuestStatusQuestCache(name =>
            {
                Interlocked.Increment(ref calls);
                var now = Interlocked.Increment(ref current);

                int seen;
                while (now > (seen = Volatile.Read(ref max)) && Interlocked.CompareExchange(ref max, now, seen) != seen)
                {
                }

                Thread.Sleep(10);
                Interlocked.Decrement(ref current);
                return new Quest { Name = name };
            });

            var names = Enumerable.Range(0, 50).Select(i => "Quest" + i).ToList();

            Assert.IsFalse(cache.EnsureCached(names), "all 50 miss");
            WaitIdle(cache);

            Assert.AreEqual(50, calls, "each name loaded once");
            Assert.IsTrue(max <= WorldQuestStatusQuestCache.MaxConcurrentLoads, $"peak concurrent loads {max}");
            Assert.IsTrue(cache.EnsureCached(names), "all 50 now hit");
        }

        [TestMethod]
        public void AName_InFlight_IsLoadedOnce()
        {
            var calls = 0;
            using var gate = new ManualResetEventSlim(false);

            var cache = new WorldQuestStatusQuestCache(name =>
            {
                Interlocked.Increment(ref calls);
                gate.Wait(TimeSpan.FromSeconds(20));
                return new Quest { Name = name };
            });

            for (var i = 0; i < 10; i++)
                Assert.IsFalse(cache.TryGet("Same", out _));

            gate.Set();
            WaitIdle(cache);

            Assert.AreEqual(1, calls);
            Assert.IsTrue(cache.TryGet("Same", out var quest));
            Assert.AreEqual("Same", quest.Name);
        }

        [TestMethod]
        public void Hit_NeverCallsTheLoaderAgain_AndAPeekHitNeverCallsItAtAll()
        {
            var calls = 0;
            var cache = new WorldQuestStatusQuestCache(name => { Interlocked.Increment(ref calls); return new Quest { Name = name, MinDelta = 7 }; });

            Assert.IsFalse(cache.TryGet("Hit", out _));
            WaitIdle(cache);

            for (var i = 0; i < 5; i++)
            {
                Assert.IsTrue(cache.TryGet("Hit", out var quest));
                Assert.AreEqual(7u, quest.MinDelta);
            }

            Assert.AreEqual(1, calls);

            var peekOnly = new WorldQuestStatusQuestCache(
                name => throw new AssertFailedException("a peek hit must never load"),
                (string name, out Quest quest) => { quest = new Quest { Name = name }; return true; });

            Assert.IsTrue(peekOnly.TryGet("Known", out var known));
            Assert.AreEqual("Known", known.Name);
            Assert.AreEqual(0, peekOnly.InFlightCount);
        }

        [TestMethod]
        public void FailedLoad_ReadsAbsent_ThenReWarmsAfter60Seconds()
        {
            var calls = 0;
            long now = 1_000;

            var cache = new WorldQuestStatusQuestCache(name =>
            {
                Interlocked.Increment(ref calls);
                throw new InvalidOperationException("database unavailable");
            }, nowMs: () => Volatile.Read(ref now));

            Assert.IsFalse(cache.TryGet("Broken", out _), "first read misses");
            WaitIdle(cache);
            Assert.AreEqual(1, calls);

            Assert.IsTrue(cache.TryGet("Broken", out var absent), "after the failure: known, absent");
            Assert.IsNull(absent);

            Volatile.Write(ref now, 1_000 + 59_000);
            Assert.IsTrue(cache.TryGet("Broken", out _), "inside the retry window: still absent, no new load");
            Assert.AreEqual(1, calls);

            Volatile.Write(ref now, 1_000 + 61_000);
            Assert.IsFalse(cache.TryGet("Broken", out _), "past 60 s: a miss again");
            WaitIdle(cache);
            Assert.AreEqual(2, calls, "re-warmed");
        }
    }
}
