using System.Text.RegularExpressions;

using ACE.Database.Models.World;
using ACE.Entity.Enum;
using ACE.Server.DriftTiers;
using ACE.Server.Managers;
using ACE.Server.Tests.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>
    /// The retail-event lock: the guard in EventManager.StartEvent against the live lock, and the manager driving the real
    /// EventManager. Every test registers its own event name in EventManager.Events and removes it, and releases every lock it
    /// takes, in a finally.
    /// </summary>
    [TestClass]
    public class DriftTierRetailLockTests
    {
        private const string Ready = "DriftTierTest_SummoningTthuunReady";

        private static Event Register(GameEventState state)
        {
            var evnt = new Event { Name = Ready, State = (int)state, StartTime = -1, EndTime = -1 };
            EventManager.Events[Ready] = evnt;
            return evnt;
        }

        private static void Cleanup()
        {
            EventManager.Events.Remove(Ready);

            foreach (var holder in DriftTierEventLock.Live.HoldersOf(Ready))
                DriftTierEventLock.Live.Unlock(Ready, holder);
        }

        [TestMethod]
        public void EventLock_LockUnlock_CaseInsensitive_AndRecordsRetailsWishes()
        {
            var l = new DriftTierEventLock();

            Assert.IsFalse(l.IsLocked("X"));
            Assert.IsFalse(l.TryRefuseStart("X"), "a free event is not refused");

            l.Lock("Ev", "a", eventWasOn: true);
            l.Lock("EV", "b", eventWasOn: false); // ignored: only the first holder records
            Assert.IsTrue(l.IsLocked("ev"));
            Assert.IsTrue(l.TryRefuseStart("eV"));

            var first = l.Unlock("ev", "a");
            Assert.IsFalse(first.Free, "b still holds it");
            Assert.IsTrue(l.IsLocked("Ev"));

            var last = l.Unlock("Ev", "b");
            Assert.AreEqual(new DriftTierEventRelease(true, true, true), last);
            Assert.IsFalse(l.IsLocked("Ev"));
            Assert.IsTrue(l.Unlock("Ev", "b").Free, "unlocking a free event is harmless");
        }

        /// <summary>
        /// @import-sql &lt;event&gt; removes the Event row and re-adds it with its DB state (On) behind StartEvent's back. The reads
        /// must still report it off while a tier holds it.
        /// </summary>
        [TestMethod]
        public void ReAddedStateOnEvent_ReadsOff_WhileLocked()
        {
            Register(GameEventState.Off);

            try
            {
                DriftTierEventLock.Live.Lock(Ready, "testtier", eventWasOn: false);

                EventManager.Events.Remove(Ready);
                var reAdded = Register(GameEventState.On);

                Assert.IsFalse(EventManager.IsEventStarted(Ready, null, null));
                Assert.AreEqual(GameEventState.Off, EventManager.GetEventStatus(Ready));
                Assert.AreEqual((int)GameEventState.On, reAdded.State, "the stored row is untouched");

                DriftTierEventLock.Live.Unlock(Ready, "testtier");
                Assert.IsTrue(EventManager.IsEventStarted(Ready, null, null), "unlocked, the stored state shows again");
                Assert.AreEqual(GameEventState.On, EventManager.GetEventStatus(Ready));
            }
            finally
            {
                Cleanup();
            }
        }

        [TestMethod]
        public void LockedEvent_IsRefused_AndKeepsItsState()
        {
            var evnt = Register(GameEventState.Off);

            try
            {
                DriftTierEventLock.Live.Lock(Ready, "testtier", eventWasOn: false);

                Assert.IsFalse(EventManager.StartEvent(Ready, null, null));
                Assert.AreEqual((int)GameEventState.Off, evnt.State);
                Assert.IsFalse(EventManager.IsEventStarted(Ready, null, null));

                // The "@comment" form content uses still resolves to the locked name.
                Assert.IsFalse(EventManager.StartEvent(Ready + "@retail counter", null, null));
                Assert.AreEqual((int)GameEventState.Off, evnt.State);
            }
            finally
            {
                Cleanup();
            }
        }

        [TestMethod]
        public void UnlockedEvent_Starts()
        {
            var evnt = Register(GameEventState.Off);

            try
            {
                Assert.IsTrue(EventManager.StartEvent(Ready, null, null));
                Assert.AreEqual((int)GameEventState.On, evnt.State);
            }
            finally
            {
                Cleanup();
            }
        }

        [TestMethod]
        public void StopEvent_IsNotGuarded()
        {
            var evnt = Register(GameEventState.On);

            try
            {
                DriftTierEventLock.Live.Lock(Ready, "testtier", eventWasOn: false);

                Assert.IsTrue(EventManager.StopEvent(Ready, null, null));
                Assert.AreEqual((int)GameEventState.Off, evnt.State);
            }
            finally
            {
                Cleanup();
            }
        }

        /// <summary>
        /// The retail sequence: the Summoning counter stops nothing we hold, spawns the reward Tulmada and, 180 s after the third
        /// kill, runs StartEvent SummoningTthuunReady. A Drift turn-in in that window arms the tier, which holds Ready OFF; the
        /// counter's delayed start is then refused, and only the tier's End reopens the retail quest.
        /// </summary>
        [TestMethod]
        public void RetailCountersDelayedRestart_IsRefusedWhileArmed_AndTheEndRestartsIt()
        {
            var evnt = Register(GameEventState.On);

            try
            {
                var o = DriftTierTestData.Good();
                o["retailLock"]["eventName"] = Ready;
                var tier = DriftTierStore.ParseFile("testtier.json", o.ToJsonString(), out var d);
                Assert.IsNotNull(tier, d);

                var env = new DriftTierEnvironment
                {
                    Enabled = () => true,
                    EventLock = DriftTierEventLock.Live,
                    IsEventOn = n => EventManager.GetEventStatus(n) == GameEventState.On,
                    StopEvent = n => EventManager.StopEvent(n, null, null),
                    StartEvent = n => EventManager.StartEvent(n, null, null),
                    Defense = new LoggingDriftDefenseRunner(),
                    Refund = new LoggingDriftTierRefund(),
                };

                var store = DriftTierStore.Parse(new[] { ("testtier.json", o.ToJsonString()) });
                var m = new DriftTierManager(env, store);

                Assert.AreEqual(DriftTierArmRefusal.None, m.Arm("testtier", new DriftTierArmRequest { Position = new ACE.Entity.Position() }, out _));
                Assert.AreEqual((int)GameEventState.Off, evnt.State, "arming holds the retail event off");

                // +180 s: the counter's StartEvent (EmoteManager -> EventManager.StartEvent at fire time).
                Assert.IsFalse(EventManager.StartEvent(Ready, null, null));
                Assert.AreEqual((int)GameEventState.Off, evnt.State);

                m.TickAt(System.DateTime.UtcNow);
                Assert.AreEqual(DriftTierState.Active, m.StateOf("testtier"));
                Assert.IsFalse(EventManager.StartEvent(Ready, null, null), "still refused while Active");

                Assert.IsTrue(m.End("testtier", DriftTierEndReason.Success));
                Assert.AreEqual((int)GameEventState.On, evnt.State, "End released the lock and restarted the retail event");
                Assert.IsFalse(DriftTierEventLock.Live.IsLocked(Ready));
            }
            finally
            {
                Cleanup();
            }
        }

        /// <summary>
        /// The delayed retail StartEvent reaches the guard only because the emote's StartEvent case calls EventManager.StartEvent
        /// when it fires (after its delay), and the guard sits in that method ahead of the state change. Pins both.
        /// </summary>
        [TestMethod]
        public void Source_EmoteStartEvent_RoutesThroughTheGuardedMethod()
        {
            var emote = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Managers/EmoteManager.cs");
            Assert.IsTrue(Regex.IsMatch(emote, @"case\s+EmoteType\.StartEvent\s*:[^;]*?EventManager\.StartEvent\(\s*emote\.Message"),
                "EmoteManager's StartEvent case must call EventManager.StartEvent(emote.Message, ...)");

            var start = PooledLootSourceText.MethodBody(
                PooledLootSourceText.Read("Source/ACE.Server/Managers/EventManager.cs"),
                "public static bool StartEvent(string e, WorldObject source, WorldObject target)");

            var guard = start.IndexOf("DriftTierEventLock.Live.TryRefuseStart(", System.StringComparison.Ordinal);
            var flip = start.IndexOf("evnt.State = (int)GameEventState.On", System.StringComparison.Ordinal);

            Assert.IsTrue(guard > 0, "the Drift Tier guard is in StartEvent");
            Assert.IsTrue(flip > guard, "the guard runs before the event is switched on");

            var source = PooledLootSourceText.Read("Source/ACE.Server/Managers/EventManager.cs");
            Assert.IsTrue(PooledLootSourceText.MethodBody(source, "public static bool IsEventStarted(string e, WorldObject source, WorldObject target)")
                .Contains("DriftTierEventLock.Live.IsLocked(evnt.Name)"), "IsEventStarted reads a held event as not started");
            Assert.IsTrue(PooledLootSourceText.MethodBody(source, "public static GameEventState GetEventStatus(string e)")
                .Contains("DriftTierEventLock.Live.IsLocked(evnt.Name)"), "GetEventStatus reports a held event Off");
        }
    }
}
