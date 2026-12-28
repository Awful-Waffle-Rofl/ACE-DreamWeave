using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

using ACE.Server.DriftTiers;
using ACE.Server.Tests.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.DriftTiers.DriftWindowKeys;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>
    /// The two hold primitives a summoner window uses: the retail event lock with window holders (several pedestal windows may
    /// hold one event), and the local signal hold that swallows named EmitSignal messages on one landblock instance and hands
    /// them back when the last holder releases. Every test uses its own instance, never the Live singletons.
    /// </summary>
    [TestClass]
    public class DriftSummonerHoldTests
    {
        [TestMethod]
        public void EventLock_TwoWindowHolders_FirstReleaseKeepsItHeld()
        {
            var lk = new DriftTierEventLock();

            lk.Lock("TormentWave1", Holder("curator", "sanctum", 0), false);
            lk.Lock("TormentWave1", Holder("curator", "sanctum", 1), false);
            Assert.IsTrue(lk.TryRefuseStart("TormentWave1"));

            Assert.IsFalse(lk.Unlock("TormentWave1", Holder("curator", "sanctum", 0)).Free);

            var r = lk.Unlock("TormentWave1", Holder("curator", "sanctum", 1));
            Assert.IsTrue(r.Free && r.StartRefused);
            Assert.IsFalse(lk.IsLocked("TormentWave1"));
        }

        [TestMethod]
        public void HolderKey_CannotBeATierId()
        {
            var key = Holder("curator", "sanctum", 0);

            Assert.AreEqual("window:curator/sanctum@00000000", key);
            Assert.IsFalse(Regex.IsMatch(key, "^[a-z0-9][a-z0-9_-]{0,31}$"));
        }

        [TestMethod]
        public void SignalHold_HeldSignal_IsDroppedAndRecorded()
        {
            var h = new DriftSignalHold();

            h.Hold(0x5954, 0, "w", new[] { "ClosePortalDoor" });
            Assert.IsTrue(h.Any);
            Assert.IsTrue(h.TryDrop(0x5954, 0, 0x7595418A, "closeportaldoor"), "names compare case-insensitively");

            CollectionAssert.AreEqual(new[] { (0x7595418Au, "closeportaldoor") }, h.Release(0x5954, 0, "w").ToList());
        }

        [TestMethod]
        public void SignalHold_OtherSignal_OtherInstance_OtherLandblock_PassThrough()
        {
            var h = new DriftSignalHold();
            h.Hold(0x5954, 0, "w", new[] { "ClosePortalDoor" });

            Assert.IsFalse(h.TryDrop(0x5954, 0, 0x7595418A, "OpenPortalDoor"));
            Assert.IsFalse(h.TryDrop(0x5954, 1, 0x7595418A, "ClosePortalDoor"));
            Assert.IsFalse(h.TryDrop(0x5955, 0, 0x7595418A, "ClosePortalDoor"));

            Assert.AreEqual(0, h.Release(0x5954, 0, "w").Count, "pass-through signals are not recorded");
        }

        [TestMethod]
        public void SignalHold_ReleasedOnce_Deduped()
        {
            var h = new DriftSignalHold();
            h.Hold(0x5954, 0, "w", new[] { "ClosePortalDoor" });

            Assert.IsTrue(h.TryDrop(0x5954, 0, 0x7595418A, "ClosePortalDoor"));
            Assert.IsTrue(h.TryDrop(0x5954, 0, 0x7595418B, "ClosePortalDoor"));

            var first = h.Release(0x5954, 0, "w");
            CollectionAssert.AreEqual(new[] { (0x7595418Au, "ClosePortalDoor") }, first.ToList(), "the first emitter per name is kept");

            Assert.AreEqual(0, h.Release(0x5954, 0, "w").Count);
            Assert.IsFalse(h.Any);
            Assert.IsFalse(h.TryDrop(0x5954, 0, 0x7595418A, "ClosePortalDoor"));
        }

        [TestMethod]
        public void SignalHold_TwoHolders_OnlyTheLastReleaseReturnsTheRecord()
        {
            var h = new DriftSignalHold();
            h.Hold(0x5954, 0, "a", new[] { "ClosePortalDoor" });
            h.Hold(0x5954, 0, "b", new[] { "ResetGate" });

            Assert.IsTrue(h.TryDrop(0x5954, 0, 1, "ClosePortalDoor"));
            Assert.IsTrue(h.TryDrop(0x5954, 0, 2, "ResetGate"));

            Assert.AreEqual(0, h.Release(0x5954, 0, "a").Count);
            Assert.IsTrue(h.Any);
            Assert.IsFalse(h.TryDrop(0x5954, 0, 3, "ClosePortalDoor"), "only the remaining holders' names are held; a released holder's names pass through");
            Assert.IsTrue(h.TryDrop(0x5954, 0, 4, "ResetGate"));

            CollectionAssert.AreEqual(new[] { (1u, "ClosePortalDoor"), (2u, "ResetGate") }, h.Release(0x5954, 0, "b").ToList());
            Assert.IsFalse(h.Any);
        }

        [TestMethod]
        public void SignalHold_UnknownHolderOrBadInput_NeverThrows()
        {
            var h = new DriftSignalHold();

            Assert.AreEqual(0, h.Release(0x5954, 0, "nobody").Count);
            Assert.AreEqual(0, h.Release(0x5954, 0, null).Count);
            h.Hold(0x5954, 0, null, new[] { "X" });
            h.Hold(0x5954, 0, "w", null);
            Assert.IsFalse(h.TryDrop(0x5954, 0, 1, null));
            Assert.IsFalse(h.TryDrop(0x5954, 0, 1, "X"), "a null holder adds nothing; a holder with no signals drops nothing");

            h.Release(0x5954, 0, "w");
            Assert.IsFalse(h.Any);
        }

        /// <summary>
        /// Hold/Release on one thread against TryDrop on four emitter threads, as a smoke test. It checks no exceptions, no
        /// phantom records (every (guid, name) any Release returns was reported dropped by some TryDrop) and a clean end state.
        /// It cannot hit the lookup-to-lock race; SignalHold_ReleaseAndHoldBetweenLookupAndLock_DropLandsInTheNewHold does.
        /// </summary>
        [TestMethod]
        public void SignalHold_ConcurrentHoldReleaseAndDrops_StayConsistent()
        {
            var h = new DriftSignalHold();
            var dropped = new ConcurrentDictionary<uint, string>();
            var released = new List<(uint, string)>();
            var stop = 0;
            var next = 0;

            var emitters = Enumerable.Range(0, 4).Select(t => Task.Run(() =>
            {
                while (Volatile.Read(ref stop) == 0)
                {
                    var guid = (uint)Interlocked.Increment(ref next);

                    if (h.Any && h.TryDrop(0x5954, 0, guid, "Sig" + t))
                        dropped[guid] = "Sig" + t;
                }
            })).ToArray();

            for (var i = 0; i < 2000; i++)
            {
                h.Hold(0x5954, 0, "w", new[] { "Sig0", "Sig1", "Sig2", "Sig3" });
                Thread.SpinWait(50);
                released.AddRange(h.Release(0x5954, 0, "w"));
            }

            Volatile.Write(ref stop, 1);
            Task.WaitAll(emitters);

            foreach (var (guid, name) in released)
                Assert.IsTrue(dropped.TryGetValue(guid, out var n) && n == name, $"released {guid:X8} {name} was never reported dropped");

            Assert.IsFalse(h.Any);
            Assert.AreEqual(0, h.Release(0x5954, 0, "w").Count);
        }

        [TestMethod]
        public void SignalHold_ReleaseThenHoldAgain_SequentialDropIsRecordedInTheNewHold()
        {
            var h = new DriftSignalHold();
            h.Hold(0x5954, 0, "w1", new[] { "ClosePortalDoor" });
            Assert.AreEqual(0, h.Release(0x5954, 0, "w1").Count);
            h.Hold(0x5954, 0, "w2", new[] { "ClosePortalDoor" });

            Assert.IsTrue(h.TryDrop(0x5954, 0, 0x7595418A, "ClosePortalDoor"));
            CollectionAssert.AreEqual(new[] { (0x7595418Au, "ClosePortalDoor") }, h.Release(0x5954, 0, "w2").ToList());
        }

        /// <summary>
        /// The race the lock must close: TryDrop finds entry E lock-free, then before it takes the lock the last holder releases
        /// E and a new Hold creates E' on the same key. The decision must be made on E' (drop and record), never return false
        /// for a signal E' holds. Driven deterministically through the AfterLockFreeRead seam.
        /// </summary>
        [TestMethod]
        public void SignalHold_ReleaseAndHoldBetweenLookupAndLock_DropLandsInTheNewHold()
        {
            var h = new DriftSignalHold();
            h.Hold(0x5954, 0, "w1", new[] { "ClosePortalDoor" });

            IReadOnlyList<(uint, string)> firstRelease = null;
            h.AfterLockFreeRead = () =>
            {
                h.AfterLockFreeRead = null;
                firstRelease = h.Release(0x5954, 0, "w1");
                h.Hold(0x5954, 0, "w2", new[] { "ClosePortalDoor" });
            };

            Assert.IsTrue(h.TryDrop(0x5954, 0, 0x7595418A, "ClosePortalDoor"), "a signal the new hold holds must be dropped, not delivered unrecorded");
            Assert.AreEqual(0, firstRelease.Count);
            CollectionAssert.AreEqual(new[] { (0x7595418Au, "ClosePortalDoor") }, h.Release(0x5954, 0, "w2").ToList());
            Assert.IsFalse(h.Any);
        }

        [TestMethod]
        public void SignalHold_HolderNames_CompareCaseInsensitively()
        {
            var h = new DriftSignalHold();
            h.Hold(0x5954, 0, "W", new[] { "ClosePortalDoor" });
            Assert.IsTrue(h.TryDrop(0x5954, 0, 1, "ClosePortalDoor"));

            CollectionAssert.AreEqual(new[] { (1u, "ClosePortalDoor") }, h.Release(0x5954, 0, "w").ToList());
            Assert.IsFalse(h.Any);
        }

        [TestMethod]
        public void EmitSignal_ConsultsTheHoldBeforeDelivering()
        {
            var body = PooledLootSourceText.MethodBody(
                PooledLootSourceText.Read("Source/ACE.Server/Entity/Landblock.cs"),
                "public void EmitSignal(WorldObject emitter, string message)");

            var hold = body.IndexOf("DriftSignalHold.Live.TryDrop(", System.StringComparison.Ordinal);
            var fast = body.IndexOf("DriftSignalHold.Live.Any", System.StringComparison.Ordinal);
            var deliver = body.IndexOf("foreach (var wo in worldObjects", System.StringComparison.Ordinal);

            Assert.IsTrue(fast >= 0 && hold > fast && deliver > hold, $"fast path {fast} < TryDrop {hold} < delivery loop {deliver}");
        }
    }
}
