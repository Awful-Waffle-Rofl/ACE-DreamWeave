using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Server.HealthFeed;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.HealthFeed
{
    [TestClass]
    public class HealthFeedTrackerTests
    {
        private const byte Snapshot = (byte)HealthFeedKind.Snapshot;
        private const byte Delta = (byte)HealthFeedKind.Delta;
        private const byte Disabled = (byte)HealthFeedKind.Disabled;

        private static FakeSource Src(uint n, byte percent = 100) => new FakeSource(0x50000000u + n, percent);

        private static string Describe(HealthFeedTestDecoder.Result r)
            => string.Join(";", r.Entries.Select(e => $"{e.Guid - 0x50000000u}:{e.Percent}"));

        private static void AssertOne(List<HealthFeedTestDecoder.Result> msgs, byte kind, string entries)
        {
            Assert.AreEqual(1, msgs.Count);
            Assert.IsNull(msgs[0].Error);
            Assert.AreEqual(kind, msgs[0].Kind);
            Assert.AreEqual(entries, Describe(msgs[0]));
        }

        [TestMethod]
        public void FirstFlush_SendsSnapshot_OfHurtSourcesOnly()
        {
            var rig = new TrackerRig(Src(1, 75), Src(2), Src(3, 0));

            AssertOne(rig.Flush(), Snapshot, "1:75;3:0");
            Assert.AreEqual(1u, rig.Tracker.Version);
        }

        [TestMethod]
        public void FirstFlush_NothingHurt_SendsEmptySnapshot()
        {
            var rig = new TrackerRig(Src(1));

            rig.Flush();

            Assert.AreEqual(1, rig.Sent.Count);
            Assert.AreEqual("010000000000000000000000", rig.LastHex);
        }

        [TestMethod]
        public void UnchangedVersion_ReadsAndSendsNothing()
        {
            var a = Src(1, 50);
            var rig = new TrackerRig(a);
            rig.Flush();

            Assert.AreEqual(0, rig.Flush().Count);
            Assert.AreEqual(1, a.ContentReads);
        }

        [TestMethod]
        public void MovedVersion_WithTheSamePercent_SendsNothing_AndSettles()
        {
            var a = Src(1, 50);
            var rig = new TrackerRig(a);
            rig.Flush();

            a.Bump();
            Assert.AreEqual(0, rig.Flush().Count);
            Assert.AreEqual(2, a.ContentReads);

            Assert.AreEqual(0, rig.Flush().Count);
            Assert.AreEqual(2, a.ContentReads, "the watch was settled, so it is not read again");

            a.Set(49);
            AssertOne(rig.Flush(), Delta, "1:49");
        }

        [TestMethod]
        public void BackToFull_Sends100Once_OnlyForAGuidTheClientHeld()
        {
            var held = Src(1, 75);
            var never = Src(2);
            var rig = new TrackerRig(held, never);
            rig.Flush();

            held.Set(100);
            never.Bump();
            AssertOne(rig.Flush(), Delta, "1:100");

            held.Bump();
            Assert.AreEqual(0, rig.Flush().Count);
        }

        [TestMethod]
        public void Forget_SendsNothing_AndRetrackSendsAFreshEntry()
        {
            var a = Src(1, 50);
            var rig = new TrackerRig(a);
            rig.Flush();

            rig.Tracker.OnForgotten(a.HealthFeedGuid);
            Assert.AreEqual(0, rig.Flush().Count);
            Assert.AreEqual(0, rig.Tracker.WatchedCount);

            rig.Tracker.Track(a);
            AssertOne(rig.Flush(), Delta, "1:50");
        }

        // A server cull or a silent purge forgets a creature and sends no DeleteObject, so the client keeps its value.

        private static TrackerRig Forgotten(FakeSource source)
        {
            var rig = new TrackerRig(source);
            rig.Flush();
            rig.Known.Remove(source);
            rig.Tracker.OnForgotten(source.HealthFeedGuid);
            Assert.AreEqual(0, rig.Flush().Count, "a forget sends nothing");
            return rig;
        }

        [TestMethod]
        public void ForgottenHurt_HealedToFull_ThenTracked_SendsThe100()
        {
            var a = Src(1, 40);
            var rig = Forgotten(a);

            a.Set(100);
            rig.Tracker.Track(a);

            AssertOne(rig.Flush(), Delta, "1:100");
            Assert.AreEqual(0, rig.Tracker.HeldForgottenCount);
            a.Bump();
            Assert.AreEqual(0, rig.Flush().Count);
        }

        [TestMethod]
        public void ForgottenHurt_ReaddedBySweep_HealedToFull_SendsThe100()
        {
            var a = Src(1, 40);
            var rig = new TrackerRig(a);
            rig.Flush();

            // dropped by the 5 s reconcile, then added by it again: no hook on either side
            rig.Known.Remove(a);
            rig.Clock.Advance(HealthFeedTracker.SweepMs);
            Assert.AreEqual(0, rig.Flush().Count);
            Assert.AreEqual(1, rig.Tracker.HeldForgottenCount);

            a.Set(100);
            rig.Known.Add(a);
            rig.Clock.Advance(HealthFeedTracker.SweepMs);

            AssertOne(rig.Flush(), Delta, "1:100");
        }

        [TestMethod]
        public void ForgottenTwiceBeforeAFlush_StillRemembersTheValue()
        {
            var a = Src(1, 40);
            var rig = Forgotten(a);

            a.Set(100);
            rig.Tracker.Track(a);
            rig.Tracker.OnForgotten(a.HealthFeedGuid);
            rig.Tracker.Track(a);

            AssertOne(rig.Flush(), Delta, "1:100");
        }

        [TestMethod]
        public void AKill_IsNotRememberedAcrossAForget()
        {
            var a = Src(1, 0);
            var rig = Forgotten(a);

            Assert.AreEqual(0, rig.Tracker.HeldForgottenCount);
            a.Set(100);
            rig.Tracker.Track(a);
            Assert.AreEqual(0, rig.Flush().Count);
        }

        [TestMethod]
        public void ACreatureNeverSent_SendsNothingOnRetrack()
        {
            var a = Src(1);
            var rig = Forgotten(a);

            Assert.AreEqual(0, rig.Tracker.HeldForgottenCount);
            a.Bump();
            rig.Tracker.Track(a);
            Assert.AreEqual(0, rig.Flush().Count);
        }

        [TestMethod]
        public void ASnapshot_ClearsWhatWasRemembered()
        {
            var a = Src(1, 40);
            var rig = Forgotten(a);
            Assert.AreEqual(1, rig.Tracker.HeldForgottenCount);

            rig.Tracker.RequestResync(1);
            rig.Flush();
            Assert.AreEqual(0, rig.Tracker.HeldForgottenCount);

            a.Set(100);
            rig.Tracker.Track(a);
            Assert.AreEqual(0, rig.Flush().Count, "the Snapshot already replaced everything the client held");
        }

        [TestMethod]
        public void Disabled_ClearsWhatWasRemembered()
        {
            var a = Src(1, 40);
            var rig = Forgotten(a);

            rig.Enabled = false;
            Assert.AreEqual(Disabled, rig.Flush().Single().Kind);

            Assert.AreEqual(0, rig.Tracker.HeldForgottenCount);
        }

        [TestMethod]
        public void RetrackWithoutForget_ResendsTheSamePercent()
        {
            // TrackObject can delete and re-create an object on the client without a forget: the client dropped the value.
            var a = Src(1, 50);
            var rig = new TrackerRig(a);
            rig.Flush();

            rig.Tracker.Track(a);

            AssertOne(rig.Flush(), Delta, "1:50");
        }

        [TestMethod]
        public void Flush_ReadsVersionBeforeContent_SoAMidReadChangeIsResent()
        {
            var a = Src(1, 50);
            var rig = new TrackerRig(a);
            a.OnRead = () => a.Set(20);

            AssertOne(rig.Flush(), Snapshot, "1:50");
            AssertOne(rig.Flush(), Delta, "1:20");
            Assert.AreEqual(0, rig.Flush().Count);
        }

        [TestMethod]
        public void Coalesce_SecondFlushWithin100ms_SendsNothing()
        {
            var a = Src(1, 50);
            var rig = new TrackerRig(a);
            rig.Tracker.Flush();
            rig.Clock.Advance(99);
            a.Set(40);

            rig.Tracker.Flush();
            Assert.AreEqual(1, rig.Sent.Count);

            rig.Clock.Advance(1);
            rig.Tracker.Flush();
            Assert.AreEqual(2, rig.Sent.Count);
        }

        [TestMethod]
        public void Disabled_SendsDisabledOnce_AndReadsNoSource()
        {
            var a = Src(1, 50);
            var rig = new TrackerRig(a) { Enabled = false };

            var first = rig.Flush();
            Assert.AreEqual(Disabled, first.Single().Kind);
            Assert.AreEqual("010000000200000000000000", rig.LastHex);
            Assert.AreEqual(0, rig.Flush().Count);
            a.Bump();
            Assert.AreEqual(0, rig.Flush().Count);
            Assert.AreEqual(0, a.ContentReads);
            Assert.AreEqual(0, a.VersionReads);
        }

        [TestMethod]
        public void Disabled_ThenReenabled_SendsSnapshot_EvenOfAnUnchangedPercent()
        {
            var a = Src(1, 50);
            var rig = new TrackerRig(a);
            rig.Flush();

            rig.Enabled = false;
            Assert.AreEqual(Disabled, rig.Flush().Single().Kind);

            rig.Enabled = true;
            AssertOne(rig.Flush(), Snapshot, "1:50");
        }

        [TestMethod]
        public void RequestResync_SendsSnapshot()
        {
            var rig = new TrackerRig(Src(1, 50));
            rig.Flush();

            rig.Tracker.RequestResync(1);

            AssertOne(rig.Flush(), Snapshot, "1:50");
            Assert.AreEqual(0, rig.Flush().Count);
        }

        [TestMethod]
        public void Snapshot_Over256_ContinuesAsDeltas_LowestGuidsFirst()
        {
            var sources = Enumerable.Range(1, 300).Reverse().Select(i => Src((uint)i, 50)).Cast<IHealthFeedSource>().ToArray();
            var rig = new TrackerRig(sources);

            var msgs = rig.Flush();

            Assert.AreEqual(2, msgs.Count);
            Assert.AreEqual(Snapshot, msgs[0].Kind);
            Assert.AreEqual(256, msgs[0].Entries.Count);
            Assert.AreEqual(Delta, msgs[1].Kind);
            Assert.AreEqual(44, msgs[1].Entries.Count);
            Assert.AreEqual(300, msgs.SelectMany(m => m.Entries.Select(e => e.Guid)).Distinct().Count());
            Assert.IsTrue(msgs[0].Entries.Max(e => e.Guid) < msgs[1].Entries.Min(e => e.Guid));
            Assert.AreEqual(0, rig.Flush().Count);
        }

        [TestMethod]
        public void Sweep_DropsUnknown_AddsMissed()
        {
            var a = Src(1, 50);
            var b = Src(2, 40);
            var rig = new TrackerRig(a, b);
            rig.Flush();

            var c = Src(3, 30);
            rig.Known.Remove(b);
            rig.Known.Add(c);
            for (var i = 0; i < 10; i++)
                Assert.AreEqual(0, rig.Flush().Count);
            Assert.AreEqual(2, rig.Tracker.WatchedCount);

            rig.Clock.Advance(HealthFeedTracker.SweepMs);

            AssertOne(rig.Flush(), Delta, "3:30");
            Assert.AreEqual(2, rig.Tracker.WatchedCount);
        }

        [TestMethod]
        public void QueueOverflow_TriggersFullReseed()
        {
            var known = Src(1, 50);
            var rig = new TrackerRig(known);
            rig.Flush();

            for (var i = 0; i < HealthFeedTracker.MaxQueuedEvents + 50; i++)
                rig.Tracker.Track(Src((uint)(1000 + i)));
            Assert.AreEqual(HealthFeedTracker.MaxQueuedEvents, rig.Tracker.QueuedEventCount);

            known.Set(20);
            var late = Src(90000, 10);
            rig.Known.Add(late);
            rig.Tracker.Track(late);

            AssertOne(rig.Flush(), Snapshot, "1:20;90000:10");
            Assert.AreEqual(0, rig.Tracker.QueuedEventCount);
            Assert.AreEqual(2, rig.Tracker.WatchedCount);
        }

        [TestMethod]
        public void QueueOverflow_WhileDisabled_ReseedOnReenableDropsStrays()
        {
            var rig = new TrackerRig(Src(1, 50));
            rig.Flush();
            rig.Enabled = false;
            rig.Flush();

            for (var i = 0; i < HealthFeedTracker.MaxQueuedEvents + 50; i++)
                rig.Tracker.Track(Src((uint)(1000 + i), 10));
            Assert.AreEqual(0, rig.Flush().Count);

            rig.Enabled = true;

            AssertOne(rig.Flush(), Snapshot, "1:50");
            Assert.AreEqual(1, rig.Tracker.WatchedCount);
        }

        [TestMethod]
        public void QueueOverflow_WhileSeedThrows_ReseedStaysPendingUntilTheSeedWorks()
        {
            var known = Src(1, 50);
            var failSeed = false;
            var sent = new List<byte[]>();
            var clock = new ManualClock();
            var tracker = new HealthFeedTracker(
                () => failSeed ? throw new InvalidOperationException("seed") : new IHealthFeedSource[] { known },
                sent.Add, () => true, 1, clock);

            tracker.Flush();
            failSeed = true;
            for (var i = 0; i < HealthFeedTracker.MaxQueuedEvents + 50; i++)
                tracker.Track(Src((uint)(1000 + i), 10));

            clock.Advance(100);
            tracker.Flush();
            clock.Advance(100);
            tracker.Flush();
            Assert.AreEqual(1, sent.Count);

            failSeed = false;
            clock.Advance(100);
            tracker.Flush();

            Assert.AreEqual(2, sent.Count);
            var r = HealthFeedTestDecoder.Decode(sent[1]);
            Assert.AreEqual(Snapshot, r.Kind);
            Assert.AreEqual("1:50", Describe(r));
            Assert.AreEqual(1, tracker.WatchedCount);
        }

        [TestMethod]
        public void FlushThatThrows_DoesNotEscape()
        {
            var rig = new TrackerRig(new ThrowingSource(0x50000002u), Src(1, 50));

            AssertOne(rig.Flush(), Snapshot, "1:50");

            var failing = new HealthFeedTracker(
                () => throw new InvalidOperationException("seed"),
                b => throw new InvalidOperationException("send"),
                () => throw new InvalidOperationException("enabled"),
                1,
                new ManualClock());
            failing.Flush();
            failing.Flush();
        }

        [TestMethod]
        public void FlushThatThrows_OnSend_RetriesTheSameStateNextFlush()
        {
            var a = Src(1, 50);
            var failNext = true;
            var sent = new List<byte[]>();
            var clock = new ManualClock();
            var tracker = new HealthFeedTracker(
                () => new IHealthFeedSource[] { a },
                b => { if (failNext) throw new InvalidOperationException("send"); sent.Add(b); },
                () => true, 1, clock);

            tracker.Flush();
            failNext = false;
            clock.Advance(100);
            tracker.Flush();

            Assert.AreEqual(1, sent.Count);
            Assert.AreEqual("1:50", Describe(HealthFeedTestDecoder.Decode(sent[0])));
        }

        [TestMethod]
        public void OnTracked_IgnoresObjectsThatAreNotSources()
        {
            var rig = new TrackerRig();
            rig.Flush();

            rig.Tracker.OnTracked(null);

            Assert.AreEqual(0, rig.Tracker.QueuedEventCount);
        }

        [TestMethod]
        public void Version_IsCappedAtOne()
        {
            var tracker = new HealthFeedTracker(() => Array.Empty<IHealthFeedSource>(), b => { }, () => true, 7, new ManualClock());
            Assert.AreEqual(1u, tracker.Version);

            tracker.RequestResync(9);
            Assert.AreEqual(1u, tracker.Version);
        }
    }
}
