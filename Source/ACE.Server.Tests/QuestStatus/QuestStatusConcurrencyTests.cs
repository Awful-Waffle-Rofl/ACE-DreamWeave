using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;

using ACE.Server.QuestStatus;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestStatus
{
    /// <summary>
    /// The hook side of the tracker is called from many landblock threads at once. Threads released together by a
    /// Barrier hammer every hook; the queue counter must account for every event exactly, and one flush must drain it
    /// to zero with every Track applied. Sends go to a lock-free recorder. Run repeatedly (doctrine: a Barrier test needs
    /// repeat runs, not one green run).
    /// </summary>
    [TestClass]
    public class QuestStatusConcurrencyTests
    {
        private const int Threads = 8;
        private const int PerThread = 400; // 3200 events: under the 4096 cap, so none may be dropped

        [TestMethod]
        public void ConcurrentHooks_CountEveryEvent_AndOneFlushDrainsAndAppliesThemAll()
        {
            var facts = QuestStatusTrackerTests.GiverFacts("C");
            var recorder = new ConcurrentQueue<byte[]>();
            var clock = new FakeQuestStatusClock();
            var tracker = new QuestStatusTracker(facts, () => Array.Empty<(uint, object)>(), recorder.Enqueue, () => true, 1, clock, TimeSpan.FromHours(1));

            tracker.Flush();
            Assert.AreEqual(1, recorder.Count, "empty snapshot");
            Assert.AreEqual(0, tracker.QueuedEventCount);

            var emotes = QuestStatusTrackerTests.GiveNpc(9_999_999); // None while the item is not held: Tracks send nothing
            var barrier = new Barrier(Threads);
            var errors = new ConcurrentQueue<Exception>();
            var tracks = 0;

            var workers = Enumerable.Range(0, Threads).Select(t => new Thread(() =>
            {
                try
                {
                    barrier.SignalAndWait();

                    for (var i = 0; i < PerThread; i++)
                    {
                        switch (i % 4)
                        {
                            case 0: tracker.OnItemChanged((uint)i); break;
                            case 1: tracker.OnQuestChanged("C"); break;
                            case 2: tracker.OnEmoteChainFinished((uint)(t * PerThread + i)); break;
                            case 3:
                                tracker.Track(new FakeCandidate { Guid = (uint)(1 + t * PerThread + i), Emotes = emotes });
                                Interlocked.Increment(ref tracks);
                                break;
                        }
                    }
                }
                catch (Exception ex)
                {
                    errors.Enqueue(ex);
                }
            })).ToList();

            workers.ForEach(w => w.Start());
            workers.ForEach(w => w.Join());

            Assert.AreEqual(0, errors.Count, errors.FirstOrDefault()?.ToString());
            Assert.AreEqual(Threads * PerThread, tracker.QueuedEventCount, "every event counted exactly once");

            clock.NowMs += 250;
            tracker.Flush();

            Assert.AreEqual(0, tracker.QueuedEventCount, "drained to zero");
            Assert.AreEqual(tracks, tracker.CandidateGuids.Count, "every Track applied");
            Assert.AreEqual(1, recorder.Count, "all None: nothing more sent");
        }

        [TestMethod]
        public void ConcurrentHooks_PastTheCap_CountExactly4096_AndOneFlushLeavesTheTrackerQuiescent()
        {
            const int threads = 8;
            const int perThread = 1000; // 8000 events: well past the 4096 cap

            var facts = QuestStatusTrackerTests.GiverFacts("C");
            var recorder = new ConcurrentQueue<byte[]>();
            var clock = new FakeQuestStatusClock();
            var tracker = new QuestStatusTracker(facts, () => Array.Empty<(uint, object)>(), recorder.Enqueue, () => true, 1, clock, TimeSpan.FromHours(1));

            tracker.Flush();
            Assert.AreEqual(0, tracker.QueuedEventCount);

            var emotes = QuestStatusTrackerTests.GiveNpc(9_999_999);
            var barrier = new Barrier(threads);
            var errors = new ConcurrentQueue<Exception>();

            var workers = Enumerable.Range(0, threads).Select(t => new Thread(() =>
            {
                try
                {
                    barrier.SignalAndWait();

                    for (var i = 0; i < perThread; i++)
                    {
                        switch (i % 4)
                        {
                            case 0: tracker.OnItemChanged((uint)i); break;
                            case 1: tracker.OnQuestChanged("C"); break;
                            case 2: tracker.OnForgotten((uint)(t * perThread + i)); break;
                            case 3: tracker.Track(new FakeCandidate { Guid = (uint)(1 + t * perThread + i), Emotes = emotes }); break;
                        }
                    }
                }
                catch (Exception ex)
                {
                    errors.Enqueue(ex);
                }
            })).ToList();

            workers.ForEach(w => w.Start());
            workers.ForEach(w => w.Join());

            Assert.AreEqual(0, errors.Count, errors.FirstOrDefault()?.ToString());
            Assert.AreEqual(QuestStatusTracker.MaxQueuedEvents, tracker.QueuedEventCount, "exactly the cap was admitted; the rest were dropped, none double-counted");

            clock.NowMs += 250;
            tracker.Flush();

            Assert.AreEqual(0, tracker.QueuedEventCount, "the overflow flush discards the queue");
            Assert.AreEqual(0, tracker.CandidateGuids.Count, "re-seeded from what the session holds (nothing): no stale Track survives");

            clock.NowMs += 250;
            tracker.Flush();

            Assert.AreEqual(0, tracker.QueuedEventCount, "quiescent");
            Assert.AreEqual(1, recorder.Count, "only the first empty snapshot was ever sent");
        }
    }
}
