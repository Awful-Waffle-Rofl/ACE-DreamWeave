using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using ACE.Database.Models.World;
using ACE.Entity.Enum;
using ACE.Server.DriftTiers;
using ACE.Server.Managers;
using ACE.Server.QuestTracker;
using ACE.Server.Tests.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>
    /// The live half of "prefer live, fall back to event-only": a wcid that has a place which spawns now is answered with those places only, and the places an event-gated
    /// generator makes while its event is off are left out; a wcid with no such place keeps its event-only ones. The answer follows the event WITHOUT a reload. Every test seeds its own rows in the real
    /// <see cref="EventManager.Events"/> and removes them in a finally; nothing else of the process is touched (each test builds its own source, never
    /// <c>WorldWcidPlacements.Instance</c>).
    /// </summary>
    [TestClass]
    public class GeneratorEventGateTests
    {
        private const uint Guard = 6882;
        private const uint PrisonGen = 6850;
        private const uint ParentGen = 6851;
        private const string Alert = "GatedSpawnTest_Alert";
        private const string Other = "GatedSpawnTest_Other";
        private const string Unknown = "GatedSpawnTest_NoSuchEvent";
        private const uint Scatter = (uint)RegenLocationType.Scatter;

        private sealed class Rows : IWcidPlacementRows
        {
            public readonly Dictionary<uint, List<PlacedSite>> Placed = new();
            public readonly List<(uint Creates, GeneratorProfileRow Row)> Profiles = new();
            public readonly Dictionary<uint, string> Gates = new();

            public IReadOnlyList<PlacedSite> Direct(uint wcid) => Placed.TryGetValue(wcid, out var l) ? l : new List<PlacedSite>();

            public IReadOnlyList<GeneratorProfileRow> ProfilesCreating(uint wcid) => Profiles.Where(p => p.Creates == wcid).Select(p => p.Row).ToList();

            public string EventGate(uint generator) => Gates.TryGetValue(generator, out var e) ? e : null;

            public Rows Place(uint wcid, WcidPlacement at)
            {
                if (!Placed.TryGetValue(wcid, out var l))
                    Placed[wcid] = l = new List<PlacedSite>();

                l.Add(new PlacedSite(at, System.Numerics.Quaternion.Identity));
                return this;
            }

            public Rows Creates(uint generator, uint spawns)
            {
                Profiles.Add((spawns, new GeneratorProfileRow(generator, Scatter, 0, 0, 0, 0)));
                return this;
            }
        }

        private static readonly WcidPlacement PrisonSpot = new(0xDB740104, 10f, 20f, 0f);

        private const uint LiveGen = 6860;
        private static readonly WcidPlacement LiveSpot = new(0x01010101, 3f, 4f, 0f);

        private static Rows PrisonWorld(string gate, bool withLivePlace = false)
        {
            var rows = new Rows().Place(PrisonGen, PrisonSpot).Creates(PrisonGen, Guard);

            if (gate != null)
                rows.Gates[PrisonGen] = gate;

            // An ungated generator that also creates the Guard, elsewhere: the wcid's one live place.
            if (withLivePlace)
                rows.Place(LiveGen, LiveSpot).Creates(LiveGen, Guard);

            return rows;
        }

        /// <summary>A source the way production builds it: the cached event-independent expansion, filtered by the real predicate on every ask. Counts the loads.</summary>
        private static WorldWcidPlacements Source(Rows rows, out int[] loads)
        {
            var counter = new int[1];
            loads = counter;

            return WorldWcidPlacements.Gated(w =>
            {
                Interlocked.Increment(ref counter[0]);
                return GeneratorPlacementExpansion.ResolveGated(w, rows);
            }, GeneratorEventGate.IsOff);
        }

        private static IReadOnlyList<WcidPlacement> Ask(WorldWcidPlacements source, uint wcid)
        {
            var deadline = Environment.TickCount64 + 10_000;

            while (!source.TryGet(wcid, out _))
            {
                Assert.IsTrue(Environment.TickCount64 < deadline, "the placement load did not finish within 10 s");
                Thread.Sleep(5);
            }

            source.TryGet(wcid, out var list);
            return list;
        }

        private static void Seed(string name, GameEventState state, int start = -1, int end = -1)
            => EventManager.Events[name] = new Event { Name = name, State = (int)state, StartTime = start, EndTime = end };

        private static void Clean()
        {
            foreach (var name in new[] { Alert, Other, Unknown })
            {
                EventManager.Events.Remove(name);

                foreach (var holder in DriftTierEventLock.Live.HoldersOf(name))
                    DriftTierEventLock.Live.Unlock(name, holder);
            }
        }

        [TestMethod]
        public void AWcidWithALivePlace_DropsTheGatedOne_WhileItsEventIsOff()
        {
            try
            {
                Seed(Alert, GameEventState.Off);

                var found = Ask(Source(PrisonWorld(Alert, withLivePlace: true), out _), Guard).Single();

                Assert.AreEqual(LiveSpot with { Via = LiveGen }, found);
            }
            finally { Clean(); }
        }

        [TestMethod]
        public void AWcidWithOnlyAnEventGatedPlace_KeepsIt_WhileItsEventIsOff()
        {
            // The Dryreach Tumerok Guard shape: its one place hangs under an event that is off, and nothing else makes it.
            try
            {
                Seed(Alert, GameEventState.Off);

                Assert.AreEqual(PrisonSpot with { Via = PrisonGen }, Ask(Source(PrisonWorld(Alert), out _), Guard).Single());
            }
            finally { Clean(); }
        }

        [TestMethod]
        public void AnEventGatedGenerator_WhoseEventIsOn_IsKeptBesideTheLiveOne()
        {
            try
            {
                Seed(Alert, GameEventState.On);

                var found = Ask(Source(PrisonWorld(Alert, withLivePlace: true), out _), Guard);

                CollectionAssert.AreEquivalent(new[] { PrisonGen, LiveGen }, found.Select(p => p.Via).ToList());
            }
            finally { Clean(); }
        }

        [TestMethod]
        public void AnEventStartedAfterTheFirstLookup_AddsItsPlaceAtTheSecond_WithoutAReload()
        {
            // The cache trap: the first ask loads and CACHES the expansion while the event is Off. Starting the event later (as an admin command or an emote does,
            // through StartEvent) must make the very next ask include the gated place beside the live one, with no second load and no Clear.
            try
            {
                Seed(Alert, GameEventState.Off);
                var source = Source(PrisonWorld(Alert, withLivePlace: true), out var loads);

                Assert.AreEqual(1, Ask(source, Guard).Count, "off at the first lookup: the live place only");

                Assert.IsTrue(EventManager.StartEvent(Alert, null, null));

                Assert.AreEqual(2, Ask(source, Guard).Count, "on at the second lookup: the event's place is back");
                Assert.AreEqual(1, loads[0], "the expansion was cached, not rebuilt: the filter is what made the answer follow the event");

                Assert.IsTrue(EventManager.StopEvent(Alert, null, null));

                Assert.AreEqual(1, Ask(source, Guard).Count, "and the live place only again when the event stops");
            }
            finally { Clean(); }
        }

        [TestMethod]
        public void AWcidWithOnlyGatedPlaces_ReturnsThemWhileOff_AndStillWhenTheEventStarts()
        {
            try
            {
                Seed(Alert, GameEventState.Off);
                var source = Source(PrisonWorld(Alert), out var loads);

                Assert.AreEqual(1, Ask(source, Guard).Count, "off: nothing is live, so the event-only place stands");

                EventManager.StartEvent(Alert, null, null);

                Assert.AreEqual(1, Ask(source, Guard).Count, "on: it is live now");
                Assert.AreEqual(1, loads[0]);
            }
            finally { Clean(); }
        }

        [TestMethod]
        public void ANestedChain_UnderAGatedParent_IsDropped_BesideALivePlace_AndFollowsTheParentsEvent()
        {
            try
            {
                var rows = new Rows().Place(ParentGen, PrisonSpot).Creates(ParentGen, PrisonGen).Creates(PrisonGen, Guard).Place(LiveGen, LiveSpot).Creates(LiveGen, Guard);
                rows.Gates[ParentGen] = Alert;
                Seed(Alert, GameEventState.Off);
                var source = Source(rows, out _);

                Assert.AreEqual(LiveGen, Ask(source, Guard).Single().Via, "the parent's event is off, so the ungated child under it adds nothing beside the live place");

                EventManager.StartEvent(Alert, null, null);

                Assert.AreEqual(2, Ask(source, Guard).Count);
            }
            finally { Clean(); }
        }

        [TestMethod]
        public void AnEventTheServerDoesNotKnow_LeavesTheGeneratorUngated_AsCheckEventStatusDoes()
        {
            try
            {
                Assert.IsFalse(EventManager.IsEventAvailable(Unknown), "precondition: no such event");

                Assert.AreEqual(2, Ask(Source(PrisonWorld(Unknown, withLivePlace: true), out _), Guard).Count, "ungated, so live: both places");
            }
            finally { Clean(); }
        }

        [TestMethod]
        public void AGeneratorWithNoEvent_IsUnchanged()
        {
            try
            {
                Seed(Alert, GameEventState.Off);

                Assert.AreEqual(2, Ask(Source(PrisonWorld(null, withLivePlace: true), out _), Guard).Count, "ungated generators are kept whatever events are off");
            }
            finally { Clean(); }
        }

        [TestMethod]
        public void ADisabledEvent_CountsAsOff()
        {
            // HandleStatusStaged: change = !enabled || !started. A Disabled event is not enabled, so its generator is switched off.
            try
            {
                Seed(Alert, GameEventState.Disabled);

                Assert.AreEqual(1, Ask(Source(PrisonWorld(Alert, withLivePlace: true), out _), Guard).Count);
            }
            finally { Clean(); }
        }

        [TestMethod]
        public void AnEventWithATimeWindow_FollowsIsEventStarted()
        {
            // An Enabled event whose window has opened is started by IsEventStarted itself (the generator's own check does that too); one whose window is in the future is not.
            try
            {
                var now = (int)ACE.Common.Time.GetUnixTime();

                Seed(Alert, GameEventState.Enabled, start: now - 100, end: now + 1000);
                Seed(Other, GameEventState.Enabled, start: now + 1000, end: now + 2000);

                Assert.AreEqual(2, Ask(Source(PrisonWorld(Alert, withLivePlace: true), out _), Guard).Count, "window open");
                Assert.AreEqual(1, Ask(Source(PrisonWorld(Other, withLivePlace: true), out _), Guard).Count, "window not open yet");
            }
            finally { Clean(); }
        }

        [TestMethod]
        public void AnEventHeldByADriftTier_CountsAsOff_EvenInStateOn()
        {
            try
            {
                Seed(Alert, GameEventState.On);
                DriftTierEventLock.Live.Lock(Alert, "gated-spawn-test", true);

                Assert.AreEqual(LiveGen, Ask(Source(PrisonWorld(Alert, withLivePlace: true), out _), Guard).Single().Via);
            }
            finally { Clean(); }
        }

        private static bool AskEventOnly(WorldWcidPlacements source, uint wcid)
        {
            var deadline = Environment.TickCount64 + 10_000;
            bool found;
            bool eventOnly;

            while (!(found = source.TryGet(wcid, out _, out eventOnly)))
            {
                Assert.IsTrue(Environment.TickCount64 < deadline, "the placement load did not finish within 10 s");
                Thread.Sleep(5);
            }

            source.TryGet(wcid, out _, out eventOnly);
            return eventOnly;
        }

        [TestMethod]
        public void TheSourceSaysWhetherTheAnswerIsTheEventOnlyFallback_FromTheLiveEventState()
        {
            try
            {
                Seed(Alert, GameEventState.Off);
                var lone = Source(PrisonWorld(Alert), out var loads);
                var withLive = Source(PrisonWorld(Alert, withLivePlace: true), out _);
                var ungated = Source(PrisonWorld(null), out _);

                Assert.IsTrue(AskEventOnly(lone, Guard), "only an event-gated place, event off: the fallback");
                Assert.IsFalse(AskEventOnly(withLive, Guard), "a live place beside it: not the fallback");
                Assert.IsFalse(AskEventOnly(ungated, Guard), "an ungated generator: live");

                EventManager.StartEvent(Alert, null, null);

                Assert.IsFalse(AskEventOnly(lone, Guard), "the event started: its place is live, with no reload");
                Assert.AreEqual(1, loads[0]);

                EventManager.StopEvent(Alert, null, null);

                Assert.IsTrue(AskEventOnly(lone, Guard), "and the fallback again when it stops");
            }
            finally { Clean(); }
        }

        [TestMethod]
        public void ASourceWithNoEventKnowledge_NeverSaysEventOnly()
        {
            var plain = new WorldWcidPlacements(w => new[] { PrisonSpot });

            Assert.IsFalse(AskEventOnly(plain, Guard));
        }

        [TestMethod]
        public void TheNavtoReadsTheFallbackFlag_AndDropsFallbackOnlyWcidsOnlyWhenAnotherCandidateIsLive()
        {
            var navto = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_AutoTest.cs");

            StringAssert.Matches(navto, new System.Text.RegularExpressions.Regex(@"source\.TryGet\(wcid,\s*out var list,\s*out var fallback\)"));
            StringAssert.Matches(navto, new System.Text.RegularExpressions.Regex(@"if\s*\(anyLive\s*&&\s*eventOnly\[w\]\)\s*continue;"));
        }

        [TestMethod]
        public void TheProductionWiring_CachesTheExpansion_AndFiltersWithTheLivePredicateOnEveryAsk()
        {
            var planner = PooledLootSourceText.Read("Source/ACE.Server/QuestTracker/QuestPinPlanner.cs");

            StringAssert.Contains(PooledLootSourceText.ExpressionBody(planner, "LoadFromWorldDatabase(uint wcid)"), "GeneratorPlacementExpansion.ResolveGated(wcid");
            StringAssert.Matches(planner, new System.Text.RegularExpressions.Regex(@"Gated\(\s*LoadFromWorldDatabase,\s*GeneratorEventGate\.IsOff\s*\)"));
            StringAssert.Matches(planner, new System.Text.RegularExpressions.Regex(@"task\.Result\?\.Select\(\s*isEventOff,\s*out\s+eventOnly\s*\)"));
        }

        [TestMethod]
        public void TheWorldDatabaseRows_ReadTheGeneratorsEventFromItsTimeTypeAndEventProperties()
        {
            var rows = PooledLootSourceText.Read("Source/ACE.Server/QuestTracker/WorldDatabaseWcidRows.cs");

            StringAssert.Contains(rows, "PropertyInt.GeneratorTimeType");
            StringAssert.Contains(rows, "GeneratorTimeType.Event");
            StringAssert.Contains(rows, "PropertyString.GeneratorEvent");
            StringAssert.Contains(rows, "EventGates");
        }
    }
}
