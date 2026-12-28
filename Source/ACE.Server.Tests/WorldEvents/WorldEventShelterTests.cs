using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Server.Managers;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldEvents;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.WorldEvents
{
    /// <summary>
    /// The World Event shelter itself (WorldEventShelter): the pure helpers, the open / over / close sequence through the
    /// state-listener seam, the audience scoping, the settings (default on, clamped) and the listener seam in WorldEventHooks
    /// (a listener that throws stops nothing; the Avatar host is unchanged).
    ///
    /// <para/>
    /// PropertyManager keeps its values in process-static caches, so this class seeds every key it reads (the three shelter keys) in
    /// TestInitialize and puts the shipped defaults back in TestCleanup. The shelter, the listener list and the clock seam are
    /// process-static too; each test starts and ends with them reset.
    /// </summary>
    [TestClass]
    public class WorldEventShelterTests
    {
        private static readonly DateTime T = new DateTime(2026, 12, 9, 18, 0, 0, DateTimeKind.Utc);
        private static readonly string[] BoolKeys = { "world_events_shelter_enabled" };
        private static readonly string[] LongKeys = { "world_events_shelter_return_minutes", "world_events_shelter_max_minutes" };

        private DateTime clock;
        private IWorldEventStateListener[] savedListeners;
        private Func<uint, uint> savedMonarchOf;
        private Func<uint, IEnumerable<uint>> savedMembers;

        [ClassInitialize]
        public static void ClassInit(TestContext _) => DefaultPropertyManager.LoadDefaultProperties();

        [TestInitialize]
        public void Setup()
        {
            SeedDefaults();
            WorldEventShelter.ResetForTests();
            clock = T;
            WorldEventShelter.UtcNow = () => clock;
            savedListeners = WorldEventHooks.ClearStateListenersForTests();
            savedMonarchOf = WorldEventHooks.CharacterMonarchSource;
            savedMembers = WorldEventHooks.AllegianceMemberSource;
        }

        [TestCleanup]
        public void Cleanup()
        {
            WorldEventHooks.RestoreStateListenersForTests(savedListeners);
            WorldEventHooks.CharacterMonarchSource = savedMonarchOf;
            WorldEventHooks.AllegianceMemberSource = savedMembers;
            WorldEventShelter.UtcNow = () => DateTime.UtcNow;
            WorldEventShelter.ResetForTests();
            SeedDefaults();
        }

        private static void SeedDefaults()
        {
            foreach (var key in BoolKeys)
                PropertyManager.ModifyBool(key, DefaultPropertyManager.DefaultBooleanProperties[key].Item);

            foreach (var key in LongKeys)
                PropertyManager.ModifyLong(key, DefaultPropertyManager.DefaultLongProperties[key].Item);
        }

        private static TimeSpan M(double minutes) => TimeSpan.FromMinutes(minutes);

        private static WorldEvent Event(uint runId, uint? avatarId = null, uint? monarch = null, bool serverWide = true)
        {
            var request = new WorldEventRequest
            {
                SourceId = "ambush",
                FamilyId = "emberwrought",
                GoalId = "kill_count",
                AnnounceLeadSeconds = 30,
                Invoker = "test",
                AvatarId = avatarId,
                AvatarMonarchGuid = monarch,
                AnnounceServerWide = serverWide,
            };

            return new WorldEvent(runId, WorldEventCombatCreditTests.BuildComposition(), request, new WorldEventCombatCreditTests.OpenObjective(),
                () => new ACE.Server.WorldEvents.AudienceEstimate(3, 100, 150), () => 1_700_000_000d);
        }

        // ================= settings =================

        [TestMethod]
        public void TheShelter_IsOnByDefault_WithFifteenAndOneTwenty()
        {
            Assert.IsTrue(DefaultPropertyManager.DefaultBooleanProperties["world_events_shelter_enabled"].Item);
            Assert.AreEqual(15L, DefaultPropertyManager.DefaultLongProperties["world_events_shelter_return_minutes"].Item);
            Assert.AreEqual(120L, DefaultPropertyManager.DefaultLongProperties["world_events_shelter_max_minutes"].Item);

            Assert.IsTrue(WorldEventShelter.Enabled);
            Assert.AreEqual(M(15), WorldEventShelter.ReturnWindow);
            Assert.AreEqual(M(120), WorldEventShelter.MaxOpen);
        }

        [DataTestMethod]
        [DataRow(-3L, 5)]
        [DataRow(0L, 5)]
        [DataRow(4L, 5)]
        [DataRow(5L, 5)]
        [DataRow(30L, 30)]
        [DataRow(60L, 60)]
        [DataRow(61L, 60)]
        [DataRow(10000L, 60)]
        public void ReturnMinutes_AreClampedToFiveThroughSixty(long set, int expected)
        {
            PropertyManager.ModifyLong("world_events_shelter_return_minutes", set);
            Assert.AreEqual(M(expected), WorldEventShelter.ReturnWindow);
        }

        [DataTestMethod]
        [DataRow(0L, 30)]
        [DataRow(29L, 30)]
        [DataRow(30L, 30)]
        [DataRow(90L, 90)]
        [DataRow(240L, 240)]
        [DataRow(241L, 240)]
        [DataRow(100000L, 240)]
        public void MaxMinutes_AreClampedToThirtyThroughTwoForty(long set, int expected)
        {
            PropertyManager.ModifyLong("world_events_shelter_max_minutes", set);
            Assert.AreEqual(M(expected), WorldEventShelter.MaxOpen);
        }

        // ================= pure helpers =================

        [TestMethod]
        public void CloseUtc_IsDonePlusReturn_NeverPastTheCap()
        {
            Assert.AreEqual(T.AddMinutes(55), WorldEventShelter.CloseUtc(T, T.AddMinutes(40), M(15), M(120)));
            Assert.AreEqual(T.AddMinutes(120), WorldEventShelter.CloseUtc(T, null, M(15), M(120)), "no Done yet: the cap is the close");
            Assert.AreEqual(T.AddMinutes(120), WorldEventShelter.CloseUtc(T, T.AddMinutes(118), M(15), M(120)), "Done plus the window would pass the cap: capped");
            Assert.AreEqual(T.AddMinutes(120), WorldEventShelter.CloseUtc(T, T.AddMinutes(500), M(15), M(120)));
        }

        [TestMethod]
        public void IsOpen_FromTheOpenInstant_UntilTheCloseInstantExclusive()
        {
            var done = T.AddMinutes(40);

            Assert.IsFalse(WorldEventShelter.IsOpen(T, null, M(15), M(120), T.AddSeconds(-1)), "before it opened");
            Assert.IsTrue(WorldEventShelter.IsOpen(T, null, M(15), M(120), T), "the open instant");
            Assert.IsTrue(WorldEventShelter.IsOpen(T, null, M(15), M(120), T.AddMinutes(119)), "the event is still running");
            Assert.IsFalse(WorldEventShelter.IsOpen(T, null, M(15), M(120), T.AddMinutes(120)), "the cap closes it though Done never arrived");

            Assert.IsTrue(WorldEventShelter.IsOpen(T, done, M(15), M(120), done.AddMinutes(14.9)), "returning");
            Assert.IsFalse(WorldEventShelter.IsOpen(T, done, M(15), M(120), done.AddMinutes(15)), "closed at Done + the return window");
        }

        [TestMethod]
        public void CreditFor_IsTheOverlapOfTheShelterWithTheRunsLife()
        {
            var open = T;
            var close = T.AddMinutes(55);

            Assert.AreEqual(M(55), WorldEventShelter.CreditFor(T.AddMinutes(-30), open, close, T.AddMinutes(60)), "a run alive the whole shelter earns all of it");
            Assert.AreEqual(M(45), WorldEventShelter.CreditFor(T.AddMinutes(10), open, close, T.AddMinutes(60)), "a run that started inside it earns from its start");
            Assert.AreEqual(M(20), WorldEventShelter.CreditFor(T.AddMinutes(-30), open, close, T.AddMinutes(20)), "asked early: only what has elapsed");
            Assert.AreEqual(TimeSpan.Zero, WorldEventShelter.CreditFor(T.AddMinutes(56), open, close, T.AddMinutes(90)), "a run that started after the close earns nothing");
            Assert.AreEqual(TimeSpan.Zero, WorldEventShelter.CreditFor(T.AddMinutes(-30), open, close, T.AddMinutes(-5)), "never negative");
        }

        [TestMethod]
        public void SecondsSinceClose_IsNullUntilItCloses()
        {
            var close = T.AddMinutes(55);

            Assert.IsNull(WorldEventShelter.SecondsSinceClose(close, T.AddMinutes(54.99)));
            Assert.AreEqual(0d, WorldEventShelter.SecondsSinceClose(close, close));
            Assert.AreEqual(90d, WorldEventShelter.SecondsSinceClose(close, close.AddSeconds(90)));
        }

        // ================= the sequence, through the listener =================

        private static void Announced(WorldEvent evt) => WorldEventShelter.HandleStateChange(evt, WorldEventState.Announced);

        private static void Done(WorldEvent evt) => WorldEventShelter.HandleStateChange(evt, WorldEventState.Done);

        [TestMethod]
        public void Sequence_OpenOverClose()
        {
            var evt = Event(1);

            Assert.IsFalse(WorldEventShelter.IsActive(T), "nothing before the announcement");

            Announced(evt);
            Assert.IsTrue(WorldEventShelter.IsActive(T), "opens on Announced");
            Assert.IsTrue(WorldEventShelter.IsActive(T.AddMinutes(90)), "stays open while the event runs");
            Assert.IsFalse(WorldEventShelter.Current.IsOver);

            clock = T.AddMinutes(40);
            Done(evt);
            Assert.IsTrue(WorldEventShelter.Current.IsOver, "Done records the event as over");
            Assert.AreEqual(T.AddMinutes(55), WorldEventShelter.Current.CloseUtc);
            Assert.IsTrue(WorldEventShelter.IsActive(T.AddMinutes(54)), "still holding in the return window");
            Assert.IsFalse(WorldEventShelter.IsActive(T.AddMinutes(55)), "closed at Done + 15");
        }

        [TestMethod]
        public void Sequence_TheCapClosesAShelterWhoseEventNeverEnds()
        {
            Announced(Event(2));

            Assert.IsTrue(WorldEventShelter.IsActive(T.AddMinutes(119.9)));
            Assert.IsFalse(WorldEventShelter.IsActive(T.AddMinutes(120)), "world_events_shelter_max_minutes after it opened");

            PropertyManager.ModifyLong("world_events_shelter_max_minutes", 45);
            WorldEventShelter.ResetForTests();
            Announced(Event(3));
            Assert.IsTrue(WorldEventShelter.IsActive(T.AddMinutes(44)));
            Assert.IsFalse(WorldEventShelter.IsActive(T.AddMinutes(45)), "a lower cap applies to the next shelter");
        }

        [TestMethod]
        public void Sequence_AnEventAbortedBeforeActive_StillClosesNormally()
        {
            var evt = Event(4);
            evt.Stage(1_700_000_000d);
            Assert.AreEqual(WorldEventState.Announced, evt.State, "fixture");

            // the registered listener sees the real transitions
            WorldEventHooks.RegisterStateListener(WorldEventShelter.Listener);
            var live = Event(5);
            WorldEventShelter.ResetForTests();
            live.Stage(1_700_000_000d);
            Assert.IsTrue(WorldEventShelter.IsActive(T), "the real Announced transition opened it");

            clock = T.AddMinutes(1);
            live.Finish(WorldEventOutcome.AbortedAdmin);
            Assert.AreEqual(WorldEventState.Done, live.State, "an abort still reaches Done");
            Assert.IsTrue(WorldEventShelter.Current.IsOver, "so the shelter recorded the event as over");
            Assert.IsFalse(WorldEventShelter.IsActive(T.AddMinutes(16)), "and closed a return window later");
            Assert.IsTrue(WorldEventShelter.IsActive(T.AddMinutes(15.9)));
        }

        [TestMethod]
        public void Sequence_WithTheSettingOff_ItNeverOpens()
        {
            PropertyManager.ModifyBool("world_events_shelter_enabled", false);

            var evt = Event(6);
            Announced(evt);

            Assert.IsNull(WorldEventShelter.Current);
            Assert.IsFalse(WorldEventShelter.IsActive(T));
            Assert.IsFalse(WorldEventShelter.IsCharacterSheltered(1, T));

            Done(evt);
            Assert.IsNull(WorldEventShelter.Current, "a Done with no shelter changes nothing");
        }

        [TestMethod]
        public void Sequence_ADoneForADifferentRun_DoesNotCloseTheShelter()
        {
            Announced(Event(7));
            clock = T.AddMinutes(10);

            Done(Event(99));
            Assert.IsFalse(WorldEventShelter.Current.IsOver, "only the run that opened it ends it");

            Done(Event(7));
            Assert.IsTrue(WorldEventShelter.Current.IsOver);

            var closeBefore = WorldEventShelter.Current.CloseUtc;
            clock = T.AddMinutes(20);
            Done(Event(7));
            Assert.AreEqual(closeBefore, WorldEventShelter.Current.CloseUtc, "a second Done does not move the close");
        }

        [TestMethod]
        public void Sequence_AnEventAnnouncedInsideTheReturnWindow_ContinuesTheSameShelter()
        {
            var first = Event(8);
            Announced(first);
            clock = T.AddMinutes(30);
            Done(first);

            clock = T.AddMinutes(40);
            Announced(Event(9));

            Assert.AreEqual(T, WorldEventShelter.Current.OpenUtc, "one shelter: the cap still counts from the first open");
            Assert.IsFalse(WorldEventShelter.Current.IsOver, "the new event is running");
            Assert.IsTrue(WorldEventShelter.IsActive(T.AddMinutes(100)));
        }

        // ================= audience scoping =================

        [TestMethod]
        public void APublicEvent_ShelterEveryone()
        {
            Announced(Event(10));

            Assert.IsNull(WorldEventShelter.Current.Audience, "null means everyone");
            Assert.IsTrue(WorldEventShelter.IsCharacterSheltered(0x50000001u, T));
            Assert.IsTrue(WorldEventShelter.IsCharacterSheltered(0x50000999u, T));
        }

        [TestMethod]
        public void APrivateEvent_ShelterOnlyItsAllegiance_OfflineMembersIncluded()
        {
            const uint monarch = 0x500000A0u, vassal = 0x500000A1u, offlineVassal = 0x500000A2u, outsider = 0x500000B0u;

            WorldEventHooks.CharacterMonarchSource = g => g == monarch || g == vassal || g == offlineVassal ? monarch : g;
            WorldEventHooks.AllegianceMemberSource = m => m == monarch ? new[] { vassal, offlineVassal } : Array.Empty<uint>();

            Announced(Event(11, avatarId: 77, monarch: monarch, serverWide: false));

            CollectionAssert.AreEquivalent(new[] { monarch, vassal, offlineVassal }, WorldEventShelter.Current.Audience.ToArray(), "the whole roster, with no online check");
            Assert.IsTrue(WorldEventShelter.IsCharacterSheltered(vassal, T));
            Assert.IsTrue(WorldEventShelter.IsCharacterSheltered(offlineVassal, T), "an offline member is covered");
            Assert.IsFalse(WorldEventShelter.IsCharacterSheltered(outsider, T), "everyone else is not");
        }

        [TestMethod]
        public void AnAnnouncedPrivateEvent_StillShelterOnlyItsAllegiance()
        {
            const uint monarch = 0x500000A0u, outsider = 0x500000B0u;

            WorldEventHooks.CharacterMonarchSource = g => g == monarch ? monarch : g;
            WorldEventHooks.AllegianceMemberSource = m => Array.Empty<uint>();

            Announced(Event(12, avatarId: 77, monarch: monarch, serverWide: true));

            Assert.IsTrue(WorldEventShelter.IsCharacterSheltered(monarch, T));
            Assert.IsFalse(WorldEventShelter.IsCharacterSheltered(outsider, T), "buying the announcement buys the server-wide headline, not the shelter");
        }

        [TestMethod]
        public void APrivateEventWithNoResolvableAllegiance_ShelterNobody()
        {
            WorldEventHooks.CharacterMonarchSource = g => g;
            WorldEventHooks.AllegianceMemberSource = m => Array.Empty<uint>();

            Announced(Event(13, avatarId: 77, monarch: null, serverWide: false));

            Assert.AreEqual(0, WorldEventShelter.Current.Audience.Count);
            Assert.IsFalse(WorldEventShelter.IsCharacterSheltered(0x500000A0u, T));
        }

        [TestMethod]
        public void TwoOverlappingPrivateEvents_CoverBothAllegiances()
        {
            const uint a = 0x500000A0u, b = 0x500000C0u;

            WorldEventHooks.CharacterMonarchSource = g => g;
            WorldEventHooks.AllegianceMemberSource = m => Array.Empty<uint>();

            var first = Event(14, avatarId: 77, monarch: a, serverWide: false);
            Announced(first);
            clock = T.AddMinutes(5);
            Done(first);
            clock = T.AddMinutes(8);
            Announced(Event(15, avatarId: 78, monarch: b, serverWide: false));

            Assert.IsTrue(WorldEventShelter.IsCharacterSheltered(a, T.AddMinutes(9)));
            Assert.IsTrue(WorldEventShelter.IsCharacterSheltered(b, T.AddMinutes(9)));
        }

        // ================= the listener seam =================

        private sealed class Recorder : IWorldEventStateListener
        {
            public readonly List<(uint Run, WorldEventState From, WorldEventState To)> Calls = new List<(uint, WorldEventState, WorldEventState)>();
            public void OnStateChanged(WorldEvent evt, WorldEventState from, WorldEventState to) => Calls.Add((evt.RunId, from, to));
        }

        private sealed class Thrower : IWorldEventStateListener
        {
            public int Calls;
            public void OnStateChanged(WorldEvent evt, WorldEventState from, WorldEventState to)
            {
                Calls++;
                throw new InvalidOperationException("listener");
            }
        }

        [TestMethod]
        public void APublicRun_FiresTheListener_OnEveryTransition()
        {
            var recorder = new Recorder();
            WorldEventHooks.RegisterStateListener(recorder);

            var evt = Event(20);
            evt.Stage(1_700_000_000d);
            evt.Tick(1_700_000_030d);

            CollectionAssert.AreEqual(
                new[] { (20u, WorldEventState.Idle, WorldEventState.Staged), (20u, WorldEventState.Staged, WorldEventState.Announced), (20u, WorldEventState.Announced, WorldEventState.Active) },
                recorder.Calls, "an ordinary run (AvatarId null) reaches a listener, which the Avatar host's gate never lets through");
        }

        [TestMethod]
        public void AListenerThatThrows_StopsNeitherTheTransitionNorTheNextListener()
        {
            var thrower = new Thrower();
            var recorder = new Recorder();
            WorldEventHooks.RegisterStateListener(thrower);
            WorldEventHooks.RegisterStateListener(recorder);

            var evt = Event(21);
            evt.Stage(1_700_000_000d);

            Assert.AreEqual(WorldEventState.Announced, evt.State, "the run moved on");
            Assert.AreEqual(2, thrower.Calls, "it was asked twice (Staged, Announced) and threw twice");
            Assert.AreEqual(2, recorder.Calls.Count, "the listener after it still heard both");
        }

        [TestMethod]
        public void RegisteringTheSameListenerTwice_IsOneListener()
        {
            var recorder = new Recorder();
            WorldEventHooks.RegisterStateListener(recorder);
            WorldEventHooks.RegisterStateListener(recorder);

            Event(22).Stage(1_700_000_000d);

            Assert.AreEqual(2, recorder.Calls.Count);
        }

        [TestMethod]
        public void TheAvatarHost_IsUnchanged_PrivateRunsOnly_AndTheListenerHearsBoth()
        {
            var recorder = new Recorder();
            WorldEventHooks.RegisterStateListener(recorder);
            var savedHost = WorldEventHooks.AvatarEventHost;
            var host = new HostRecorder();

            try
            {
                WorldEventHooks.AvatarEventHost = host;

                Event(23, avatarId: null).Stage(1_700_000_000d);
                Event(24, avatarId: 77, monarch: 0x500000A0u, serverWide: false).Stage(1_700_000_000d);

                Assert.IsFalse(host.Runs.Contains(23), "the AvatarId gate still keeps an ordinary run from the host");
                Assert.IsTrue(host.Runs.Contains(24), "a private run still reaches it");
                Assert.IsTrue(recorder.Calls.Any(c => c.Run == 23) && recorder.Calls.Any(c => c.Run == 24), "the listener hears both");
            }
            finally
            {
                WorldEventHooks.AvatarEventHost = savedHost;
            }
        }

        private sealed class HostRecorder : IAvatarEventHost
        {
            public readonly HashSet<uint> Runs = new HashSet<uint>();
            public void OnStateChanged(WorldEvent evt, WorldEventState from, WorldEventState to) => Runs.Add(evt.RunId);
            public void OnWave(WorldEvent evt, int wave, int bandTop) { }
        }

        [TestMethod]
        public void TheListeners_AreCalledFromTransition_AndTheForcedDonePath()
        {
            var src = PooledLootSourceText.Read("Source/ACE.Server/WorldEvents/WorldEvent.cs").Replace("\r\n", "\n");

            var transition = PooledLootSourceText.MethodBody(src, "private bool Transition(WorldEventState to, string reason)");
            StringAssert.Contains(transition, "WorldEventHooks.NotifyStateListeners(this, from, to);");

            var forced = src.IndexOf("forcing Done", StringComparison.Ordinal);
            Assert.IsTrue(forced > 0);
            StringAssert.Contains(src.Substring(forced, 600), "WorldEventHooks.NotifyStateListeners(this, forcedFrom, WorldEventState.Done);", "the forced-Done fallback tells the listeners too");

            StringAssert.Contains(PooledLootSourceText.Read("Source/ACE.Server/WorldEvents/WorldEventHooks.cs"), "RegisterStateListener(WorldEventShelter.Listener);", "the shelter is registered at startup");
        }
    }
}
