using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Server.DebuffFeed;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DebuffFeed
{
    [TestClass]
    public class DebuffFeedTrackerTests
    {
        private const byte Snapshot = (byte)DebuffFeedKind.Snapshot;
        private const byte Delta = (byte)DebuffFeedKind.Delta;
        private const byte Disabled = (byte)DebuffFeedKind.Disabled;

        private static FakeSource Src(uint n, params (uint, float)[] spells)
        {
            var s = new FakeSource(0x50000000u + n);
            if (spells.Length > 0)
                s.Set(spells);
            return s;
        }

        private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

        private static string Describe(IReadOnlyList<DebuffSpell> l) => string.Join(";", l.Select(s => $"{s.SpellId}:{s.RemainingSeconds}"));

        [TestMethod]
        public void FirstFlush_SendsSnapshot_OfNonEmptySourcesOnly()
        {
            var a = Src(1, (7, 30f));
            var b = Src(2);
            var rig = new TrackerRig(a, b);

            var msgs = rig.Flush();

            Assert.AreEqual(1, msgs.Count);
            Assert.AreEqual(Snapshot, msgs[0].Kind);
            Assert.IsNull(msgs[0].Error);
            Assert.AreEqual(1, msgs[0].Entries.Count);
            Assert.AreEqual(a.DebuffFeedGuid, msgs[0].Entries[0].Guid);
            Assert.AreEqual("7:30", Describe(msgs[0].Entries[0].Spells));
            Assert.AreEqual(1u, rig.Tracker.Version);
        }

        [TestMethod]
        public void FirstFlush_NoSources_SendsEmptySnapshot()
        {
            var rig = new TrackerRig();

            var msgs = rig.Flush();

            Assert.AreEqual(1, msgs.Count);
            Assert.AreEqual("010000000000000000000000", Hex(rig.LastBytes));
        }

        [TestMethod]
        public void UnchangedVersion_SendsNothing()
        {
            var a = Src(1, (7, 30f));
            var rig = new TrackerRig(a);
            rig.Flush();

            Assert.AreEqual(0, rig.Flush().Count);
            Assert.AreEqual(0, rig.Flush().Count);
        }

        [TestMethod]
        public void Bump_SendsOneDelta_WithTheNewList()
        {
            var a = Src(1, (7, 30f));
            var b = Src(2, (9, 5f));
            var rig = new TrackerRig(a, b);
            rig.Flush();

            a.Set((7, 25f), (11, -1f));
            var msgs = rig.Flush();

            Assert.AreEqual(1, msgs.Count);
            Assert.AreEqual(Delta, msgs[0].Kind);
            Assert.AreEqual(1, msgs[0].Entries.Count);
            Assert.AreEqual(a.DebuffFeedGuid, msgs[0].Entries[0].Guid);
            Assert.AreEqual("7:25;11:-1", Describe(msgs[0].Entries[0].Spells));
        }

        [TestMethod]
        public void BecomingEmpty_SendsNZero_OnlyIfClientHeldIt()
        {
            var held = Src(1, (7, 30f));
            var never = Src(2);
            var rig = new TrackerRig(held, never);
            rig.Flush();

            held.Set();
            never.Bump();
            var msgs = rig.Flush();

            Assert.AreEqual(1, msgs.Count);
            Assert.AreEqual(Delta, msgs[0].Kind);
            Assert.AreEqual(1, msgs[0].Entries.Count);
            Assert.AreEqual(held.DebuffFeedGuid, msgs[0].Entries[0].Guid);
            Assert.AreEqual(0, msgs[0].Entries[0].Spells.Count);

            // Once cleared, a further change to empty sends nothing.
            held.Bump();
            Assert.AreEqual(0, rig.Flush().Count);
        }

        [TestMethod]
        public void Forget_SendsNothing_AndRetrackSendsFreshEntry()
        {
            var a = Src(1, (7, 30f));
            var rig = new TrackerRig(a);
            rig.Flush();

            rig.Tracker.OnForgotten(a.DebuffFeedGuid);
            Assert.AreEqual(0, rig.Flush().Count);
            Assert.AreEqual(0, rig.Tracker.WatchedCount);

            rig.Tracker.Track(a);
            var msgs = rig.Flush();

            Assert.AreEqual(1, msgs.Count);
            Assert.AreEqual(Delta, msgs[0].Kind);
            Assert.AreEqual(1, msgs[0].Entries.Count);
            Assert.AreEqual("7:30", Describe(msgs[0].Entries[0].Spells));
        }

        [TestMethod]
        public void Retrack_EmptyAfterForget_SendsNZeroOnce()
        {
            // A server cull or a silent purge sends no DeleteObject, so the client still draws the debuffs.
            var a = Src(1, (7, 30f));
            var rig = new TrackerRig(a);
            rig.Flush();

            rig.Tracker.OnForgotten(a.DebuffFeedGuid);
            Assert.AreEqual(0, rig.Flush().Count, "a forget sends nothing");
            a.Set();
            rig.Tracker.Track(a);

            AssertCleared(rig.Flush(), a);
            Assert.AreEqual(1, rig.Tracker.WatchedCount);
            Assert.AreEqual(0, rig.Tracker.HeldForgottenCount);

            a.Bump();
            Assert.AreEqual(0, rig.Flush().Count);
        }

        [TestMethod]
        public void ReaddedBySweep_EmptyAfterADropBySweep_SendsNZero()
        {
            var a = Src(1, (7, 30f));
            var rig = new TrackerRig(a);
            rig.Flush();

            // dropped by the 5 s reconcile, then added by it again: no hook on either side
            rig.Known.Remove(a);
            rig.Clock.Advance(DebuffFeedTracker.SweepMs);
            Assert.AreEqual(0, rig.Flush().Count);
            Assert.AreEqual(1, rig.Tracker.HeldForgottenCount);

            a.Set();
            rig.Known.Add(a);
            rig.Clock.Advance(DebuffFeedTracker.SweepMs);

            AssertCleared(rig.Flush(), a);
        }

        [TestMethod]
        public void Retrack_OfACreatureNeverSent_SendsNothing()
        {
            var a = Src(1);
            var rig = new TrackerRig(a);
            rig.Flush();

            rig.Tracker.OnForgotten(a.DebuffFeedGuid);
            rig.Flush();
            Assert.AreEqual(0, rig.Tracker.HeldForgottenCount);

            a.Bump();
            rig.Tracker.Track(a);
            Assert.AreEqual(0, rig.Flush().Count);
        }

        [TestMethod]
        public void RememberedValues_PastTheCap_AreReplacedByOneSnapshot()
        {
            const int cap = DebuffFeedTracker.MaxHeldForgotten;
            var all = Enumerable.Range(1, cap + 2).Select(i => Src((uint)i, (7, 30f))).ToArray();
            var rig = new TrackerRig(all);
            rig.Flush();

            foreach (var s in all.Take(cap))
            {
                rig.Known.Remove(s);
                rig.Tracker.OnForgotten(s.DebuffFeedGuid);
            }
            Assert.AreEqual(0, rig.Flush().Count, "at the cap nothing is sent");
            Assert.AreEqual(cap, rig.Tracker.HeldForgottenCount);

            rig.Known.Remove(all[cap]);
            rig.Tracker.OnForgotten(all[cap].DebuffFeedGuid);
            var msgs = rig.Flush();

            Assert.AreEqual(1, msgs.Count);
            Assert.AreEqual(Snapshot, msgs[0].Kind);
            Assert.AreEqual(all[cap + 1].DebuffFeedGuid, msgs[0].Entries.Single().Guid, "only what the session still holds");
            Assert.AreEqual(0, rig.Tracker.HeldForgottenCount);
            Assert.AreEqual(0, rig.Flush().Count, "one Snapshot, not one per flush");
        }

        [TestMethod]
        public void RememberedValues_PastTheCap_InTheSweep_AreReplacedOnTheNextFlush()
        {
            var all = Enumerable.Range(1, DebuffFeedTracker.MaxHeldForgotten + 1).Select(i => Src((uint)i, (7, 30f))).ToArray();
            var rig = new TrackerRig(all);
            rig.Flush();

            // no hook: only the 5 s reconcile notices that they are gone
            rig.Known.Clear();
            rig.Clock.Advance(DebuffFeedTracker.SweepMs);
            Assert.AreEqual(0, rig.Flush().Count);

            var msgs = rig.Flush();
            Assert.AreEqual(1, msgs.Count);
            Assert.AreEqual(Snapshot, msgs[0].Kind);
            Assert.AreEqual(0, msgs[0].Entries.Count);
            Assert.AreEqual(0, rig.Tracker.HeldForgottenCount);
            Assert.AreEqual(0, rig.Flush().Count);
        }

        private static void AssertCleared(IReadOnlyList<DebuffFeedTestDecoder.Result> msgs, FakeSource source)
        {
            Assert.AreEqual(1, msgs.Count);
            Assert.AreEqual(Delta, msgs[0].Kind);
            Assert.AreEqual(source.DebuffFeedGuid, msgs[0].Entries.Single().Guid);
            Assert.AreEqual(0, msgs[0].Entries.Single().Spells.Count);
        }

        [TestMethod]
        public void Flush_ReadsVersionBeforeContent_SoAMidReadChangeIsResent()
        {
            var a = Src(1, (7, 30f));
            var rig = new TrackerRig(a);

            // The first read captures list A, then a change lands (list B, version bumped) before Flush is done.
            a.OnRead = () => a.Set((8, 20f));

            var first = rig.Flush();
            Assert.AreEqual(1, first.Count);
            Assert.AreEqual("7:30", Describe(first[0].Entries[0].Spells));

            var second = rig.Flush();
            Assert.AreEqual(1, second.Count);
            Assert.AreEqual(Delta, second[0].Kind);
            Assert.AreEqual("8:20", Describe(second[0].Entries[0].Spells));

            Assert.AreEqual(0, rig.Flush().Count);
        }

        [TestMethod]
        public void Coalesce_SecondFlushWithin100ms_SendsNothing()
        {
            var a = Src(1, (7, 30f));
            var rig = new TrackerRig(a);
            rig.Tracker.Flush();
            rig.Clock.Advance(50);
            a.Set((8, 20f));

            int before = rig.Sent.Count;
            rig.Tracker.Flush();
            Assert.AreEqual(before, rig.Sent.Count);

            rig.Clock.Advance(50);
            rig.Tracker.Flush();
            Assert.AreEqual(before + 1, rig.Sent.Count);
        }

        [TestMethod]
        public void Disabled_SendsDisabledOnce_AndReadsNoSource()
        {
            var a = Src(1, (7, 30f));
            var rig = new TrackerRig(a);
            rig.Enabled = false;

            var first = rig.Flush();
            var second = rig.Flush();
            a.Bump();
            var third = rig.Flush();

            Assert.AreEqual(1, first.Count);
            Assert.AreEqual(Disabled, first[0].Kind);
            Assert.AreEqual("010000000200000000000000", Hex(rig.LastBytes));
            Assert.AreEqual(0, second.Count);
            Assert.AreEqual(0, third.Count);
            Assert.AreEqual(0, a.ContentReads);
            Assert.AreEqual(0, a.VersionReads);
        }

        [TestMethod]
        public void Disabled_ThenReenabled_SendsSnapshot()
        {
            var a = Src(1, (7, 30f));
            var rig = new TrackerRig(a);
            rig.Flush();

            rig.Enabled = false;
            Assert.AreEqual(Disabled, rig.Flush()[0].Kind);

            // A change while disabled is not read; re-enabling sends a full Snapshot, not a Delta.
            a.Set((8, 20f));
            rig.Enabled = true;
            var msgs = rig.Flush();

            Assert.AreEqual(1, msgs.Count);
            Assert.AreEqual(Snapshot, msgs[0].Kind);
            Assert.AreEqual(1, msgs[0].Entries.Count);
            Assert.AreEqual("8:20", Describe(msgs[0].Entries[0].Spells));
        }

        [TestMethod]
        public void RequestResync_SendsSnapshot()
        {
            var a = Src(1, (7, 30f));
            var rig = new TrackerRig(a);
            rig.Flush();
            Assert.AreEqual(0, rig.Flush().Count);

            rig.Tracker.RequestResync(1);
            var msgs = rig.Flush();

            Assert.AreEqual(1, msgs.Count);
            Assert.AreEqual(Snapshot, msgs[0].Kind);
            Assert.AreEqual(1, msgs[0].Entries.Count);
            Assert.AreEqual(0, rig.Flush().Count);
        }

        [TestMethod]
        public void Snapshot_Over256_ContinuesAsDeltas()
        {
            var sources = Enumerable.Range(1, 300).Select(i => Src((uint)i, (7, 30f))).Cast<IDebuffFeedSource>().ToArray();
            var rig = new TrackerRig(sources);

            var msgs = rig.Flush();

            Assert.AreEqual(2, msgs.Count);
            Assert.AreEqual(Snapshot, msgs[0].Kind);
            Assert.AreEqual(256, msgs[0].Entries.Count);
            Assert.AreEqual(Delta, msgs[1].Kind);
            Assert.AreEqual(44, msgs[1].Entries.Count);

            // The 256 lowest guids lead; nothing is sent twice.
            var all = msgs.SelectMany(m => m.Entries.Select(e => e.Guid)).ToList();
            Assert.AreEqual(300, all.Distinct().Count());
            Assert.IsTrue(msgs[0].Entries.Max(e => e.Guid) < msgs[1].Entries.Min(e => e.Guid));
            Assert.AreEqual(0, rig.Flush().Count);
        }

        [TestMethod]
        public void Sweep_DropsUnknown_AddsMissed()
        {
            var a = Src(1, (7, 30f));
            var b = Src(2, (8, 20f));
            var rig = new TrackerRig(a, b);
            rig.Flush();
            Assert.AreEqual(2, rig.Tracker.WatchedCount);

            // b leaves the session's known set without a hook; c arrives without a hook.
            var c = Src(3, (9, 10f));
            lock (rig.Known)
            {
                rig.Known.Remove(b);
                rig.Known.Add(c);
            }

            // Before the sweep is due, nothing changes.
            for (var i = 0; i < 10; i++)
                Assert.AreEqual(0, rig.Flush().Count);
            Assert.AreEqual(2, rig.Tracker.WatchedCount);

            rig.Clock.Advance(DebuffFeedTracker.SweepMs);
            var msgs = rig.Flush();

            Assert.AreEqual(2, rig.Tracker.WatchedCount);
            Assert.AreEqual(1, msgs.Count);
            Assert.AreEqual(Delta, msgs[0].Kind);
            Assert.AreEqual(1, msgs[0].Entries.Count);
            Assert.AreEqual(c.DebuffFeedGuid, msgs[0].Entries[0].Guid);
        }

        [TestMethod]
        public void QueueOverflow_TriggersFullReseed()
        {
            var known = Src(1, (7, 30f));
            var rig = new TrackerRig(known);
            rig.Flush();

            // A hook storm fills the queue; the events past the cap are dropped and force a reseed instead.
            var strays = new List<FakeSource>();
            for (var i = 0; i < DebuffFeedTracker.MaxQueuedEvents + 50; i++)
            {
                var s = Src((uint)(1000 + i));
                strays.Add(s);
                rig.Tracker.Track(s);
            }
            Assert.AreEqual(DebuffFeedTracker.MaxQueuedEvents, rig.Tracker.QueuedEventCount);

            // While the storm ran, the world changed on a path whose event was dropped.
            known.Set((8, 20f));
            var late = Src(90000, (9, 10f));
            lock (rig.Known)
                rig.Known.Add(late);
            rig.Tracker.Track(late);

            var msgs = rig.Flush();

            Assert.AreEqual(0, rig.Tracker.QueuedEventCount);
            Assert.AreEqual(1, msgs.Count);
            Assert.AreEqual(Snapshot, msgs[0].Kind);
            Assert.AreEqual(2, msgs[0].Entries.Count);
            Assert.AreEqual("8:20", Describe(msgs[0].Entries.First(e => e.Guid == known.DebuffFeedGuid).Spells));

            // The reseed replaced the watch set with what the session actually knows: the strays are gone.
            Assert.AreEqual(2, rig.Tracker.WatchedCount);
        }

        [TestMethod]
        public void QueueOverflow_WhileDisabled_ReseedOnReenableDropsStrays()
        {
            var known = Src(1, (7, 30f));
            var rig = new TrackerRig(known);
            rig.Flush();

            rig.Enabled = false;
            Assert.AreEqual(Disabled, rig.Flush()[0].Kind);

            // The hook storm overflows while the feed is off. The strays' Forget events were dropped, so they must not
            // come back as creatures the session holds.
            var strays = new List<FakeSource>();
            for (var i = 0; i < DebuffFeedTracker.MaxQueuedEvents + 50; i++)
            {
                var s = Src((uint)(1000 + i), (9, 10f));
                strays.Add(s);
                rig.Tracker.Track(s);
            }

            Assert.AreEqual(0, rig.Flush().Count);

            rig.Enabled = true;
            var msgs = rig.Flush();

            Assert.AreEqual(1, msgs.Count);
            Assert.AreEqual(Snapshot, msgs[0].Kind);
            Assert.AreEqual(1, msgs[0].Entries.Count);
            Assert.AreEqual(known.DebuffFeedGuid, msgs[0].Entries[0].Guid);
            Assert.AreEqual(1, rig.Tracker.WatchedCount);
        }

        [TestMethod]
        public void QueueOverflow_WhileSeedThrows_ReseedStaysPendingUntilTheSeedWorks()
        {
            var known = Src(1, (7, 30f));
            var failSeed = false;
            var sent = new List<byte[]>();
            var clock = new ManualClock();
            var tracker = new DebuffFeedTracker(
                () => failSeed ? throw new InvalidOperationException("seed") : new IDebuffFeedSource[] { known },
                sent.Add,
                () => true,
                1,
                clock);

            tracker.Flush();
            Assert.AreEqual(1, sent.Count);

            failSeed = true;
            for (var i = 0; i < DebuffFeedTracker.MaxQueuedEvents + 50; i++)
                tracker.Track(Src((uint)(1000 + i), (9, 10f)));

            // The watch set is untrustworthy and cannot be rebuilt yet: no Snapshot goes out, and the request is not lost.
            clock.Advance(100);
            tracker.Flush();
            clock.Advance(100);
            tracker.Flush();
            Assert.AreEqual(1, sent.Count);

            failSeed = false;
            clock.Advance(100);
            tracker.Flush();

            Assert.AreEqual(2, sent.Count);
            var r = DebuffFeedTestDecoder.Decode(sent[1]);
            Assert.AreEqual(Snapshot, r.Kind);
            Assert.AreEqual(1, r.Entries.Count);
            Assert.AreEqual(known.DebuffFeedGuid, r.Entries[0].Guid);
            Assert.AreEqual(1, tracker.WatchedCount);
        }

        [TestMethod]
        public void FlushThatThrows_DoesNotEscape()
        {
            // A source whose read fails does not stop the others and does not escape.
            var good = Src(1, (7, 30f));
            var rig = new TrackerRig(new ThrowingSource(0x50000002u), good);

            List<DebuffFeedTestDecoder.Result> msgs = null;
            for (var i = 0; i < 3; i++)
                msgs = rig.Flush();
            Assert.IsNotNull(msgs);

            // A failing seed, a failing enabled() and a failing send do not escape either.
            var failing = new DebuffFeedTracker(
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
            var a = Src(1, (7, 30f));
            var rig = new TrackerRig(a);
            rig.Flush();

            var failNext = true;
            var sent = new List<byte[]>();
            var tracker = new DebuffFeedTracker(
                () => new IDebuffFeedSource[] { a },
                b => { if (failNext) throw new InvalidOperationException("send"); sent.Add(b); },
                () => true,
                1,
                rig.Clock);

            tracker.Flush();
            Assert.AreEqual(0, sent.Count);

            failNext = false;
            rig.Clock.Advance(100);
            tracker.Flush();

            Assert.AreEqual(1, sent.Count);
            var r = DebuffFeedTestDecoder.Decode(sent[0]);
            Assert.AreEqual(Snapshot, r.Kind);
            Assert.AreEqual(1, r.Entries.Count);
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
            var tracker = new DebuffFeedTracker(() => Array.Empty<IDebuffFeedSource>(), b => { }, () => true, 7, new ManualClock());
            Assert.AreEqual(1u, tracker.Version);

            tracker.RequestResync(9);
            Assert.AreEqual(1u, tracker.Version);
        }
    }
}
