using ACE.Database.Models.World;
using ACE.Entity.Enum;
using ACE.Server.DriftTiers;
using ACE.Server.Managers;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// EventManager.StateEpoch (the quest tracker feed's "an event flipped" signal): bumped exactly when StartEvent or StopEvent actually changes a row's state,
    /// never otherwise. Every test seeds its own real row in EventManager.Events and removes it in a finally.
    /// </summary>
    [TestClass]
    public class EventManagerStateEpochTests
    {
        private const string Name = "StateEpochTest_Event";

        private static Event Seed(GameEventState state, int start = -1, int end = -1)
        {
            var evnt = new Event { Name = Name, State = (int)state, StartTime = start, EndTime = end };
            EventManager.Events[Name] = evnt;
            return evnt;
        }

        private static void Clean()
        {
            EventManager.Events.Remove(Name);

            foreach (var holder in DriftTierEventLock.Live.HoldersOf(Name))
                DriftTierEventLock.Live.Unlock(Name, holder);
        }

        [TestMethod]
        public void StartAndStop_BumpOnlyWhenTheStateReallyChanges()
        {
            try
            {
                var evnt = Seed(GameEventState.Off);

                var e0 = EventManager.StateEpoch;
                Assert.IsTrue(EventManager.StartEvent(Name, null, null));
                Assert.AreEqual((int)GameEventState.On, evnt.State);
                Assert.AreEqual(e0 + 1, EventManager.StateEpoch, "Off to On");

                Assert.IsTrue(EventManager.StartEvent(Name, null, null), "starting an On event still reports success");
                Assert.AreEqual(e0 + 1, EventManager.StateEpoch, "On to On changes nothing");

                Assert.IsTrue(EventManager.StopEvent(Name, null, null));
                Assert.AreEqual((int)GameEventState.Off, evnt.State);
                Assert.AreEqual(e0 + 2, EventManager.StateEpoch, "On to Off");

                Assert.IsTrue(EventManager.StopEvent(Name, null, null));
                Assert.AreEqual(e0 + 2, EventManager.StateEpoch, "Off to Off changes nothing");

                Seed(GameEventState.Enabled);
                Assert.IsTrue(EventManager.StartEvent(Name + "@a comment", null, null));
                Assert.AreEqual(e0 + 3, EventManager.StateEpoch, "Enabled to On, through the @comment form content uses");

                Seed(GameEventState.Enabled);
                Assert.IsTrue(EventManager.StopEvent(Name, null, null));
                Assert.AreEqual(e0 + 4, EventManager.StateEpoch, "Enabled to Off");
            }
            finally
            {
                Clean();
            }
        }

        [TestMethod]
        public void ARefusedOrUnknownStartOrStop_NeverBumps()
        {
            try
            {
                var e0 = EventManager.StateEpoch;

                Assert.IsFalse(EventManager.StartEvent("StateEpochTest_NoSuchEvent", null, null));
                Assert.IsFalse(EventManager.StopEvent("StateEpochTest_NoSuchEvent", null, null));

                Seed(GameEventState.Disabled);
                Assert.IsFalse(EventManager.StartEvent(Name, null, null));
                Assert.IsFalse(EventManager.StopEvent(Name, null, null));

                var held = Seed(GameEventState.Off);
                DriftTierEventLock.Live.Lock(Name, "stateepochtest", eventWasOn: false);
                Assert.IsFalse(EventManager.StartEvent(Name, null, null), "a Drift Tier hold refuses the start");
                Assert.AreEqual((int)GameEventState.Off, held.State);

                Assert.AreEqual(e0, EventManager.StateEpoch, "nothing changed, so nothing bumped");
            }
            finally
            {
                Clean();
            }
        }

        [TestMethod]
        public void ATimedEventThatIsStartedByItsWindow_BumpsToo()
        {
            try
            {
                // IsEventStarted starts an Off row whose window has opened (EventManager.cs, the start/end branch): that goes through StartEvent.
                var evnt = Seed(GameEventState.Off, start: 1, end: int.MaxValue);
                var e0 = EventManager.StateEpoch;

                Assert.IsTrue(EventManager.IsEventStarted(Name, null, null));
                Assert.AreEqual((int)GameEventState.On, evnt.State);
                Assert.AreEqual(e0 + 1, EventManager.StateEpoch);

                Assert.IsTrue(EventManager.IsEventStarted(Name, null, null), "asked again: no change, no bump");
                Assert.AreEqual(e0 + 1, EventManager.StateEpoch);
            }
            finally
            {
                Clean();
            }
        }
    }
}
