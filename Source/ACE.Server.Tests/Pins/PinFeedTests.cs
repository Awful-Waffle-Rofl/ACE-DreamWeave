using System.Collections.Generic;

using ACE.Server.Pins;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.Pins
{
    /// <summary>The per-session pin feed (Docs/WebClient/pins-v1.md): when a Snapshot or Disabled goes out. Pure, fakes only.</summary>
    [TestClass]
    public class PinFeedTests
    {
        private sealed class Rig
        {
            public readonly List<byte[]> Sent = new();
            public bool Enabled = true;
            public uint Now = 1795000000;
            public int SnapshotCalls;
            public List<PinWireEntry> Entries = new() { new PinWireEntry(1, 0, 0xA9B40022, 84.5f, 102.25f, 20f, 0, "Hub", "") };
            public readonly PinFeed Feed;

            public Rig() => Feed = new PinFeed(Sent.Add, () => Enabled, () => Now);

            public void Flush() => Feed.Flush(() => { SnapshotCalls++; return Entries; });

            public byte[] Snapshot() => PinWire.EncodeSnapshot(Now, Entries);
        }

        [TestMethod]
        public void Subscribe_SendsSnapshot()
        {
            var rig = new Rig();

            rig.Feed.Subscribe();
            Assert.AreEqual(0, rig.Sent.Count, "nothing goes out until the next flush");

            rig.Flush();

            Assert.AreEqual(1, rig.Sent.Count);
            CollectionAssert.AreEqual(rig.Snapshot(), rig.Sent[0]);

            rig.Flush();
            Assert.AreEqual(1, rig.Sent.Count, "an unchanged state is not re-sent");
        }

        [TestMethod]
        public void TwoChangesInOneTick_SendOneSnapshot()
        {
            var rig = new Rig();
            rig.Feed.Subscribe();
            rig.Flush();
            rig.Sent.Clear();

            rig.Feed.MarkDirty();
            rig.Feed.MarkDirty();
            rig.Flush();

            Assert.AreEqual(1, rig.Sent.Count);

            rig.Flush();
            Assert.AreEqual(1, rig.Sent.Count);
        }

        [TestMethod]
        public void ResubscribeForcesAResyncSnapshot()
        {
            var rig = new Rig();
            rig.Feed.Subscribe();
            rig.Flush();

            rig.Feed.Subscribe();
            rig.Flush();

            Assert.AreEqual(2, rig.Sent.Count);
        }

        [TestMethod]
        public void NotSubscribed_SendsNothing()
        {
            var rig = new Rig();

            rig.Feed.MarkDirty();
            rig.Flush();
            rig.Enabled = false;
            rig.Flush();

            Assert.AreEqual(0, rig.Sent.Count);
            Assert.AreEqual(0, rig.SnapshotCalls, "the snapshot is not even built for an unsubscribed session");
        }

        [TestMethod]
        public void KillSwitch_OffThenOn_SendsDisabledThenSnapshot()
        {
            var rig = new Rig();
            rig.Feed.Subscribe();
            rig.Flush();
            rig.Sent.Clear();

            rig.Enabled = false;
            rig.Flush();
            rig.Flush();

            Assert.AreEqual(1, rig.Sent.Count, "Disabled is sent once");
            CollectionAssert.AreEqual(PinWire.EncodeDisabled(rig.Now), rig.Sent[0]);

            rig.Feed.MarkDirty();
            rig.Flush();
            Assert.AreEqual(1, rig.Sent.Count, "no snapshot while disabled");

            rig.Enabled = true;
            rig.Flush();

            Assert.AreEqual(2, rig.Sent.Count);
            CollectionAssert.AreEqual(rig.Snapshot(), rig.Sent[1]);
        }

        [TestMethod]
        public void SubscribeWhileDisabled_SendsDisabledNotSnapshot()
        {
            var rig = new Rig { Enabled = false };

            rig.Feed.Subscribe();
            rig.Flush();

            Assert.AreEqual(1, rig.Sent.Count);
            CollectionAssert.AreEqual(PinWire.EncodeDisabled(rig.Now), rig.Sent[0]);
        }

        [TestMethod]
        public void MarkDirty_FromAnotherThreadDuringFlush_DoesNotBlock()
        {
            // The snapshot runs inside Flush and takes the player's pin lock; a quest hook holding that lock calls MarkDirty.
            // MarkDirty must never wait on the feed's own lock, or the two orders deadlock.
            var rig = new Rig();
            rig.Feed.Subscribe();
            rig.Flush();
            rig.Sent.Clear();
            rig.Feed.MarkDirty();

            var returned = false;

            rig.Feed.Flush(() =>
            {
                returned = System.Threading.Tasks.Task.Run(rig.Feed.MarkDirty).Wait(2000);
                return rig.Entries;
            });

            Assert.IsTrue(returned, "MarkDirty from another thread returned while Flush was inside its snapshot");
            Assert.AreEqual(1, rig.Sent.Count);

            rig.Flush();
            Assert.AreEqual(2, rig.Sent.Count, "the change made during the snapshot is sent on the next flush");
        }
    }
}
