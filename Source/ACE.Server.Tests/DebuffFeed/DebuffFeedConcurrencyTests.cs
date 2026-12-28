using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;

using ACE.Server.DebuffFeed;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DebuffFeed
{
    [TestClass]
    public class DebuffFeedConcurrencyTests
    {
        private const int SourceCount = 50;
        private const int Threads = 4;
        private const int OpsPerThread = 5000;
        private static readonly TimeSpan GateTimeout = TimeSpan.FromSeconds(60);

        [TestMethod]
        public void ConcurrentHooks_ConvergeToSourceState()
        {
            var clock = new ManualClock();
            var sources = Enumerable.Range(1, SourceCount).Select(i => new FakeSource(0x50000000u + (uint)i)).ToArray();

            // The creatures the session holds. Each source is tracked/forgotten by ONE thread (index % Threads), so for
            // every source the order of world changes and hook calls is the same, and the tracker's watch set must end up
            // equal to this dictionary.
            var world = new ConcurrentDictionary<uint, FakeSource>();
            foreach (var s in sources)
                world[s.DebuffFeedGuid] = s;

            var model = new ClientModel();
            var tracker = new DebuffFeedTracker(
                () => world.Values.Cast<IDebuffFeedSource>().ToList(),
                model.Apply,
                () => true,
                1,
                clock);

            // Forget is called between flushes, together with the client's DeleteObject for that creature when it gets one: no
            // Delta for it is in flight when the client drops it. Everything else (changes, Track) races with Flush freely.
            var flushGate = new object();

            var failures = new ConcurrentQueue<Exception>();
            var running = Threads;

            // Every worker stops half way until the main thread has made a flush that began with all of them stopped, so that
            // a flush always falls between the two halves of the hook calls. The main thread flushes all along, so the first
            // half races with Flush too.
            var halfWay = new CountdownEvent(Threads);
            var flushedOnce = new ManualResetEventSlim();

            var workers = new Thread[Threads];
            for (var t = 0; t < Threads; t++)
            {
                var id = t;
                workers[t] = new Thread(() =>
                {
                    var signalled = false;
                    try
                    {
                        var rng = new Random(1000 + id);
                        for (var i = 0; i < OpsPerThread; i++)
                        {
                            if (i == OpsPerThread / 2)
                            {
                                signalled = true;
                                halfWay.Signal();
                                if (!flushedOnce.Wait(GateTimeout))
                                    throw new TimeoutException($"worker {id}: the main thread did not flush while the worker waited half way");
                            }

                            var index = rng.Next(SourceCount);
                            var s = sources[index];
                            var owned = index % Threads == id;

                            switch (rng.Next(6))
                            {
                                case 0:
                                case 1:
                                    s.Set(RandomList(rng));
                                    break;
                                case 2:
                                    // A change whose counter bump lands a moment later.
                                    s.SwapList(RandomList(rng));
                                    s.Bump();
                                    break;
                                case 3:
                                    s.Bump();
                                    break;
                                case 4:
                                    if (owned)
                                    {
                                        world[s.DebuffFeedGuid] = s;
                                        tracker.Track(s);
                                    }
                                    break;
                                default:
                                    if (owned)
                                    {
                                        lock (flushGate)
                                        {
                                            world.TryRemove(s.DebuffFeedGuid, out _);
                                            // a cull or a silent purge forgets with no DeleteObject
                                            if (rng.Next(2) == 0)
                                                model.Delete(s.DebuffFeedGuid);
                                            else
                                                model.ForgetWithoutDelete(s.DebuffFeedGuid);
                                            tracker.OnForgotten(s.DebuffFeedGuid);
                                        }
                                    }
                                    break;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        failures.Enqueue(ex);
                    }
                    finally
                    {
                        // A worker that failed early must not leave the main thread waiting for it.
                        if (!signalled)
                            halfWay.Signal();
                        Interlocked.Decrement(ref running);
                    }
                })
                { IsBackground = true };
            }

            foreach (var w in workers)
                w.Start();

            var sinceStart = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                while (Volatile.Read(ref running) > 0)
                {
                    var allParked = halfWay.IsSet; // read BEFORE the flush
                    lock (flushGate)
                        tracker.Flush();
                    clock.Advance(100);
                    if (allParked)
                        flushedOnce.Set();
                    else
                        Assert.IsTrue(sinceStart.Elapsed < GateTimeout, "the workers did not all reach the half way point");
                }
            }
            finally
            {
                flushedOnce.Set();
            }

            foreach (var w in workers)
                Assert.IsTrue(w.Join(TimeSpan.FromSeconds(60)), "worker did not finish");

            Assert.AreEqual(0, failures.Count, failures.FirstOrDefault()?.ToString());

            // The hooks are quiet now. Keep changing creatures from INSIDE the reads for a few flushes (a change landing
            // between the version read and the spell read, which is exactly the race a pull feed must survive), then stop
            // and let the feed settle.
            var midRng = new Random(77);
            foreach (var s in sources)
                s.OnEveryRead = src =>
                {
                    if (midRng.NextDouble() < 0.5)
                        src.Set(RandomList(midRng));
                };

            for (var i = 0; i < 6; i++)
            {
                tracker.Flush();
                clock.Advance(100);
            }

            foreach (var s in sources)
                s.OnEveryRead = null;

            void AssertWorldConverged()
            {
                foreach (var s in sources.Where(s => world.ContainsKey(s.DebuffFeedGuid)))
                {
                    var expected = s.ReadDebuffs();
                    var actual = model.Get(s.DebuffFeedGuid);
                    Assert.AreEqual(expected.Count, actual.Count, $"0x{s.DebuffFeedGuid:X8}");
                    for (var i = 0; i < expected.Count; i++)
                    {
                        Assert.AreEqual(expected[i].SpellId, actual[i].SpellId, $"0x{s.DebuffFeedGuid:X8}[{i}]");
                        Assert.AreEqual(expected[i].RemainingSeconds, actual[i].RemainingSeconds, $"0x{s.DebuffFeedGuid:X8}[{i}]");
                    }
                }
            }

            clock.Advance(DebuffFeedTracker.SweepMs);
            for (var i = 0; i < 6; i++)
            {
                tracker.Flush();
                clock.Advance(100);
            }

            // Before the cull below: a creature tracked again is resent whole, which would repair a wrong list unseen.
            AssertWorldConverged();

            // Cull creatures the client holds debuffs for. The threads above cannot promise one: they can forget a creature
            // before any flush has sent it.
            foreach (var s in sources.Where(s => world.ContainsKey(s.DebuffFeedGuid) && model.Get(s.DebuffFeedGuid).Count > 0).ToArray())
            {
                world.TryRemove(s.DebuffFeedGuid, out _);
                model.ForgetWithoutDelete(s.DebuffFeedGuid);
                tracker.OnForgotten(s.DebuffFeedGuid);
            }

            tracker.Flush();
            clock.Advance(100);

            // Whatever was forgotten without a delete comes back into view, some of it free of debuffs by now.
            int returned = 0, stale = 0;
            foreach (var s in sources.Where(s => !world.ContainsKey(s.DebuffFeedGuid) && model.WasForgottenWithoutDelete(s.DebuffFeedGuid)).ToArray())
            {
                if (returned++ % 2 == 0)
                {
                    s.Set();
                    if (model.Get(s.DebuffFeedGuid).Count > 0)
                        stale++;
                }
                world[s.DebuffFeedGuid] = s;
                tracker.Track(s);
            }
            Assert.IsTrue(stale > 0, "positive control: the client still draws debuffs for a creature that lost them while culled");

            clock.Advance(DebuffFeedTracker.SweepMs);
            for (var i = 0; i < 6; i++)
            {
                tracker.Flush();
                clock.Advance(100);
            }

            Assert.IsTrue(model.Errors.IsEmpty, model.Errors.FirstOrDefault());
            Assert.AreEqual(0, tracker.QueuedEventCount);
            Assert.AreEqual(world.Count, tracker.WatchedCount);

            AssertWorldConverged();

            // A creature the session no longer holds is unknown to the client: nothing may have been left behind for it.
            foreach (var s in sources.Where(s => !world.ContainsKey(s.DebuffFeedGuid)))
                Assert.AreEqual(0, model.Get(s.DebuffFeedGuid).Count, $"0x{s.DebuffFeedGuid:X8} forgotten but the client still holds it");
        }

        private static (uint, float)[] RandomList(Random rng)
        {
            var n = rng.Next(0, 4);
            var list = new (uint, float)[n];
            for (var i = 0; i < n; i++)
                list[i] = ((uint)rng.Next(1, 500), rng.Next(-1, 600));
            return list;
        }
    }
}
