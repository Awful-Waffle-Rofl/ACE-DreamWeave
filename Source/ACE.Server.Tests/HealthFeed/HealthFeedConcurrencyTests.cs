using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;

using ACE.Server.HealthFeed;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.HealthFeed
{
    [TestClass]
    public class HealthFeedConcurrencyTests
    {
        private const int SourceCount = 50;
        private const int Threads = 4;
        private const int OpsPerThread = 5000;

        [TestMethod]
        public void ConcurrentHooks_ConvergeToSourceState()
        {
            var clock = new ManualClock();
            var sources = Enumerable.Range(1, SourceCount).Select(i => new FakeSource(0x50000000u + (uint)i)).ToArray();

            // Each source is tracked and forgotten by ONE thread, so for every source the order of world changes and hook
            // calls is the same, and the tracker's watch set must end up equal to this dictionary.
            var world = new ConcurrentDictionary<uint, FakeSource>();
            foreach (var s in sources)
                world[s.HealthFeedGuid] = s;

            var model = new ClientModel();
            var tracker = new HealthFeedTracker(
                () => world.Values.Cast<IHealthFeedSource>().ToList(),
                model.Apply, () => true, 1, clock);

            // Forget runs between flushes, with or without the client's DeleteObject for that creature.
            var flushGate = new object();

            var failures = new ConcurrentQueue<Exception>();
            var running = Threads;
            var workers = new Thread[Threads];
            for (var t = 0; t < Threads; t++)
            {
                var id = t;
                workers[t] = new Thread(() =>
                {
                    try
                    {
                        var rng = new Random(2000 + id);
                        for (var i = 0; i < OpsPerThread; i++)
                        {
                            var index = rng.Next(SourceCount);
                            var s = sources[index];
                            var owned = index % Threads == id;

                            switch (rng.Next(5))
                            {
                                case 0:
                                case 1:
                                    s.Set(RandomPercent(rng));
                                    break;
                                case 2:
                                    s.Bump();
                                    break;
                                case 3:
                                    if (owned)
                                    {
                                        world[s.HealthFeedGuid] = s;
                                        tracker.Track(s);
                                    }
                                    break;
                                default:
                                    if (owned)
                                    {
                                        lock (flushGate)
                                        {
                                            world.TryRemove(s.HealthFeedGuid, out _);
                                            // a cull or a silent purge forgets with no DeleteObject
                                            if (rng.Next(2) == 0)
                                                model.Delete(s.HealthFeedGuid);
                                            else
                                                model.ForgetWithoutDelete(s.HealthFeedGuid);
                                            tracker.OnForgotten(s.HealthFeedGuid);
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
                        Interlocked.Decrement(ref running);
                    }
                })
                { IsBackground = true };
            }

            foreach (var w in workers)
                w.Start();

            while (Volatile.Read(ref running) > 0)
            {
                lock (flushGate)
                    tracker.Flush();
                clock.Advance(100);
            }

            foreach (var w in workers)
                Assert.IsTrue(w.Join(TimeSpan.FromSeconds(60)), "worker did not finish");

            Assert.AreEqual(0, failures.Count, failures.FirstOrDefault()?.ToString());

            // Keep changing creatures from INSIDE the reads for a few flushes, then let the feed settle.
            var midRng = new Random(77);
            foreach (var s in sources)
                s.OnEveryRead = src =>
                {
                    if (midRng.NextDouble() < 0.5)
                        src.Set(RandomPercent(midRng));
                };

            for (var i = 0; i < 6; i++)
            {
                tracker.Flush();
                clock.Advance(100);
            }

            foreach (var s in sources)
                s.OnEveryRead = null;

            // whatever was forgotten without a delete comes back into view, some of it healed meanwhile
            var returned = 0;
            foreach (var s in sources.Where(s => !world.ContainsKey(s.HealthFeedGuid) && model.WasForgottenWithoutDelete(s.HealthFeedGuid)).ToArray())
            {
                if (returned++ % 2 == 0)
                    s.Set(100);
                world[s.HealthFeedGuid] = s;
                tracker.Track(s);
            }
            Assert.IsTrue(returned > 0, "positive control: some creature was forgotten without a delete");

            clock.Advance(HealthFeedTracker.SweepMs);
            for (var i = 0; i < 6; i++)
            {
                tracker.Flush();
                clock.Advance(100);
            }

            Assert.IsTrue(model.Errors.IsEmpty, model.Errors.FirstOrDefault());
            Assert.AreEqual(0, tracker.QueuedEventCount);
            Assert.AreEqual(world.Count, tracker.WatchedCount);

            foreach (var s in sources.Where(s => world.ContainsKey(s.HealthFeedGuid)))
                Assert.AreEqual(s.ReadHealthPercent(), model.Get(s.HealthFeedGuid), $"0x{s.HealthFeedGuid:X8}");

            foreach (var s in sources.Where(s => !world.ContainsKey(s.HealthFeedGuid)))
                Assert.AreEqual(100, model.Get(s.HealthFeedGuid), $"0x{s.HealthFeedGuid:X8} forgotten but the client still holds it");
        }

        // A third full, so returns to 100 and unchanged values both happen often. Never 0: a dead creature is deleted, and
        // the tracker deliberately does not remember a sent 0 across a forget.
        private static byte RandomPercent(Random rng) => rng.Next(3) == 0 ? (byte)100 : (byte)((rng.Next(3) + 1) * 25);
    }
}
