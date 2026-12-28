using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using ACE.Entity;
using ACE.Server.DriftTiers;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>
    /// The tier state machine as pure logic: the slot's transition table, the Armed decision, and the manager driven through fake
    /// seams. The fake event table behaves like EventManager: a start of a held event is refused (and remembered by the lock).
    /// </summary>
    [TestClass]
    public class DriftTierManagerTests
    {
        private sealed class FakeNpc
        {
            public bool Gone;
        }

        private sealed class Recorder : IDriftDefenseRunner, IDriftTierRefund
        {
            private readonly object sync = new object();
            private readonly List<string> calls = new List<string>();
            public bool ThrowOnStart;
            public Action OnStart;

            public List<string> Calls { get { lock (sync) return calls.ToList(); } }

            private void Add(string s) { lock (sync) calls.Add(s); }

            public void Start(DriftTierDef tier, Position position, DriftTierStarter starter)
            {
                Add($"start {tier.Id} {starter?.Name}");
                OnStart?.Invoke();

                if (ThrowOnStart)
                    throw new InvalidOperationException("boom");
            }

            public void Stop(DriftTierDef tier, DriftTierEndReason reason) => Add($"stop {tier.Id} {reason}");

            public void Refund(DriftTierDef tier, DriftTierStarter starter, IReadOnlyList<uint> tomeWcids, string reason)
                => Add($"refund {tier.Id} {starter?.Name} [{string.Join(",", tomeWcids)}]");
        }

        private const string Ready = "SummoningTthuunReady";
        private const string Started = "SummoningTthuunStarted";

        private DateTime now;
        private bool enabled;
        private bool anchorLoaded;
        private Recorder rec;
        private readonly object eventsSync = new object();
        private List<string> eventLog;
        private Dictionary<string, bool> eventOn;
        private DriftTierEventLock eventLock;
        private Action onStopEvent;

        private List<string> Events { get { lock (eventsSync) return eventLog.ToList(); } }

        private void Log(string s) { lock (eventsSync) eventLog.Add(s); }

        private bool On(string n) { lock (eventsSync) return eventOn.TryGetValue(n, out var v) && v; }

        private void SetOn(string n, bool v) { lock (eventsSync) eventOn[n] = v; }

        /// <summary>A retail-side StartEvent (an emote): refused while held, like EventManager.StartEvent.</summary>
        private void RetailStart(string n)
        {
            if (eventLock.TryRefuseStart(n))
                Log("refused " + n);
            else
            {
                SetOn(n, true);
                Log("retail-start " + n);
            }
        }

        private DriftTierManager NewManager(params DriftTierDef[] tiers)
        {
            now = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
            enabled = true;
            anchorLoaded = true;
            rec = new Recorder();
            eventLog = new List<string>();
            eventOn = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase) { [Ready] = true, [Started] = false };
            eventLock = new DriftTierEventLock();
            onStopEvent = null;

            var env = new DriftTierEnvironment
            {
                Enabled = () => enabled,
                Now = () => now,
                NpcGone = h => ((FakeNpc)h).Gone,
                AnchorLoaded = h => h != null && anchorLoaded,
                IsEventOn = On,
                Defense = rec,
                Refund = rec,
                EventLock = eventLock,
                StopEvent = n => { onStopEvent?.Invoke(); SetOn(n, false); Log("stop " + n); },
                StartEvent = n =>
                {
                    if (eventLock.TryRefuseStart(n))
                        Log("start-refused " + n);
                    else
                    {
                        SetOn(n, true);
                        Log("start " + n);
                    }
                },
            };

            var store = DriftTierStore.Parse(tiers.Select(t => ($"{t.Id}.json", System.Text.Json.JsonSerializer.Serialize(t))).ToList());
            Assert.AreEqual(tiers.Length, store.Tiers.Count, string.Join("; ", store.Diagnostics));

            return new DriftTierManager(env, store);
        }

        private static DriftTierDef Tier(string id = "testtier", bool enabled = true, string lockEvent = Ready, string restartUnless = null)
        {
            var o = DriftTierTestData.Good();
            o["id"] = id;
            o["enabled"] = enabled;

            if (lockEvent == null)
                o.Remove("retailLock");
            else
            {
                o["retailLock"]["eventName"] = lockEvent;

                if (restartUnless != null)
                    o["retailLock"]["restartUnlessEvent"] = restartUnless;
            }

            var tier = DriftTierStore.ParseFile(id + ".json", o.ToJsonString(), out var d);
            Assert.IsNotNull(tier, d);
            return tier;
        }

        /// <summary>An NPC arm whose lifespan ends 180 s after the fixture's start time; a null npc is an admin arm.</summary>
        private DriftTierArmRequest Request(FakeNpc npc, string who = "Starter") => new DriftTierArmRequest
        {
            NpcGuid = npc == null ? 0u : 0x80000001u,
            NpcHandle = npc,
            NpcExpiresAt = npc == null ? null : now.AddSeconds(180),
            AnchorHandle = npc == null ? null : new object(),
            Position = new Position(),
            Starter = new DriftTierStarter(0x50000001, who),
        };

        // ---- the pure rules --------------------------------------------------------------------------------------

        [TestMethod]
        public void TransitionTable_AllowsOnlyTheFourEdges()
        {
            var legal = new HashSet<(DriftTierState, DriftTierState)>
            {
                (DriftTierState.Idle, DriftTierState.Armed),
                (DriftTierState.Armed, DriftTierState.Active),
                (DriftTierState.Armed, DriftTierState.Idle),
                (DriftTierState.Active, DriftTierState.Idle),
            };

            foreach (DriftTierState from in Enum.GetValues(typeof(DriftTierState)))
                foreach (DriftTierState to in Enum.GetValues(typeof(DriftTierState)))
                    Assert.AreEqual(legal.Contains((from, to)), DriftTierSlot.IsLegal(from, to), $"{from} -> {to}");
        }

        [TestMethod]
        public void Slot_RefusesIllegalTransitions_AndChangesNothing()
        {
            var slot = new DriftTierSlot("t");
            var tier = Tier();
            var t0 = DateTime.UtcNow;

            Assert.IsFalse(slot.TryActivate(t0), "Idle -> Active");
            Assert.IsFalse(slot.TryEnd(null, out _), "Idle -> Idle");
            Assert.AreEqual(DriftTierState.Idle, slot.State);

            Assert.IsTrue(slot.TryArm(tier, new DriftTierArmRequest(), 1, t0, out var run));
            Assert.AreEqual(DriftTierState.Armed, slot.State);
            Assert.IsFalse(slot.TryArm(tier, new DriftTierArmRequest(), 2, t0, out _), "double arm");
            Assert.AreSame(run, slot.Run);

            Assert.IsTrue(slot.TryActivate(t0));
            Assert.IsFalse(slot.TryActivate(t0), "Active -> Active");
            Assert.IsFalse(slot.TryArm(tier, new DriftTierArmRequest(), 3, t0, out _), "Active -> Armed");
            Assert.IsFalse(slot.TryEnd(99, out _), "an End naming another run");
            Assert.AreEqual(DriftTierState.Active, slot.State);

            Assert.IsTrue(slot.TryEnd(1, out var ended));
            Assert.AreSame(run, ended);
            Assert.AreEqual(DriftTierState.Idle, slot.State);
        }

        [TestMethod]
        public void ArmedStep_Table()
        {
            var armed = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
            var expiry = armed.AddSeconds(180);

            DriftArmedStep Step(bool admin, bool gone, int at, DateTime? exp, bool loaded)
                => DriftTierSlot.ArmedStep(admin, gone, armed.AddSeconds(at), armed, 600, exp, loaded);

            Assert.AreEqual(DriftArmedStep.Activate, Step(true, false, 0, null, false), "admin arm");
            Assert.AreEqual(DriftArmedStep.Wait, Step(false, false, 599, expiry, true));
            Assert.AreEqual(DriftArmedStep.Wait, Step(false, false, 600, expiry, true), "at the backstop, still waiting");
            Assert.AreEqual(DriftArmedStep.AbortTimedOut, Step(false, false, 601, expiry, true));
            Assert.AreEqual(DriftArmedStep.Activate, Step(false, true, 180, expiry, true), "lifespan ended");
            Assert.AreEqual(DriftArmedStep.Activate, Step(false, true, 180 - DriftTierSlot.ExpirySlackSeconds, expiry, true), "inside the slack");
            Assert.AreEqual(DriftArmedStep.AbortVanished, Step(false, true, 180 - DriftTierSlot.ExpirySlackSeconds - 1, expiry, true), "before the slack");
            Assert.AreEqual(DriftArmedStep.AbortVanished, Step(false, true, 60, expiry, true), "destroyed early (unload, kill, delete)");
            Assert.AreEqual(DriftArmedStep.AbortVanished, Step(false, true, 200, expiry, false), "past expiry but the landblock unloaded");
            Assert.AreEqual(DriftArmedStep.AbortVanished, Step(false, true, 200, null, true), "no known lifespan");
        }

        [TestMethod]
        public void ShouldRestart_Table()
        {
            Assert.IsTrue(DriftTierManager.ShouldRestart(new DriftTierEventRelease(true, true, false), false));
            Assert.IsTrue(DriftTierManager.ShouldRestart(new DriftTierEventRelease(true, false, true), false));
            Assert.IsFalse(DriftTierManager.ShouldRestart(new DriftTierEventRelease(true, false, false), false), "retail never asked");
            Assert.IsFalse(DriftTierManager.ShouldRestart(new DriftTierEventRelease(false, true, true), false), "another tier holds it");
            Assert.IsFalse(DriftTierManager.ShouldRestart(new DriftTierEventRelease(true, true, true), true), "restartUnlessEvent running");
        }

        // ---- arming ----------------------------------------------------------------------------------------------

        [TestMethod]
        public void Arm_LocksAndStopsTheRetailEvent_AndRefusesADoubleArm()
        {
            var m = NewManager(Tier());

            Assert.AreEqual(DriftTierArmRefusal.None, m.Arm("testtier", Request(new FakeNpc()), out var run));
            Assert.AreEqual(DriftTierState.Armed, m.StateOf("testtier"));
            Assert.AreEqual(Ready, run.LockedEvent);
            Assert.IsTrue(eventLock.IsLocked("summoningtthuunready"), "locked, case-insensitively");
            Assert.IsFalse(On(Ready));
            CollectionAssert.AreEqual(new[] { "stop " + Ready }, Events);

            Assert.AreEqual(DriftTierArmRefusal.NotIdle, m.Arm("testtier", Request(new FakeNpc(), "Second"), out _));
            Assert.AreEqual("Starter", m.RunOf("testtier").Starter.Name, "the second arm changed nothing");
            Assert.AreEqual(1, Events.Count);
        }

        [TestMethod]
        public void Arm_Refusals()
        {
            var m = NewManager(Tier(), Tier("draft", enabled: false));

            Assert.AreEqual(DriftTierArmRefusal.UnknownTier, m.Arm("nope", Request(null), out _));
            Assert.AreEqual(DriftTierArmRefusal.Draft, m.Arm("draft", Request(null), out _));

            enabled = false;
            Assert.AreEqual(DriftTierArmRefusal.Disabled, m.Arm("testtier", Request(null), out _));
            Assert.AreEqual(DriftTierArmRefusal.None, m.Arm("testtier", Request(null), out _, ignoreMasterSwitch: true), "the admin arm ignores the switch");
        }

        // ---- Armed -> Active / abort -----------------------------------------------------------------------------

        [TestMethod]
        public void Tick_StaysArmed_WhileTheNpcExists_ThenGoesActiveWhenItsLifespanEnds()
        {
            var m = NewManager(Tier());
            var npc = new FakeNpc();
            var t0 = now;
            m.Arm("testtier", Request(npc), out _);

            m.TickAt(t0.AddSeconds(170));
            Assert.AreEqual(DriftTierState.Armed, m.StateOf("testtier"));
            Assert.AreEqual(0, rec.Calls.Count);

            npc.Gone = true;
            m.TickAt(t0.AddSeconds(181));

            Assert.AreEqual(DriftTierState.Active, m.StateOf("testtier"));
            Assert.AreEqual(t0.AddSeconds(181), m.RunOf("testtier").ActiveAt);
            CollectionAssert.AreEqual(new[] { "start testtier Starter" }, rec.Calls);
            Assert.IsTrue(eventLock.IsLocked(Ready), "still locked while Active");

            m.TickAt(t0.AddSeconds(182));
            Assert.AreEqual(1, rec.Calls.Count, "the defense starts once");
        }

        [TestMethod]
        public void NpcDestroyedBeforeItsLifespan_Aborts_AndRefunds()
        {
            var m = NewManager(Tier());
            var npc = new FakeNpc();
            var t0 = now;
            m.Arm("testtier", Request(npc), out var run);
            m.NoteTomesTaken("testtier", run.RunId, new uint[] { 7, 8, 9 });

            npc.Gone = true;
            m.TickAt(t0.AddSeconds(60));

            Assert.AreEqual(DriftTierState.Idle, m.StateOf("testtier"));
            CollectionAssert.AreEqual(new[] { "refund testtier Starter [7,8,9]" }, rec.Calls, "no defense started");
            Assert.IsFalse(eventLock.IsLocked(Ready));
        }

        [TestMethod]
        public void NpcGonePastExpiry_ButItsLandblockUnloaded_Aborts()
        {
            var m = NewManager(Tier());
            var npc = new FakeNpc();
            var t0 = now;
            m.Arm("testtier", Request(npc), out _);

            npc.Gone = true;
            anchorLoaded = false;
            m.TickAt(t0.AddSeconds(200));

            Assert.AreEqual(DriftTierState.Idle, m.StateOf("testtier"));
            Assert.IsFalse(rec.Calls.Any(c => c.StartsWith("start")), "no defense in an unloaded landblock");
            Assert.IsTrue(rec.Calls.Single().StartsWith("refund"));
        }

        [TestMethod]
        public void AdminArm_WithNoNpc_GoesActiveOnTheNextTick()
        {
            var m = NewManager(Tier());
            m.Arm("testtier", Request(null), out _);
            m.TickAt(now);
            Assert.AreEqual(DriftTierState.Active, m.StateOf("testtier"));
        }

        [TestMethod]
        public void Armed_PastMaxArmedSeconds_Aborts()
        {
            var m = NewManager(Tier());
            var t0 = now;
            m.Arm("testtier", Request(new FakeNpc()), out _);

            m.TickAt(t0.AddSeconds(600));
            Assert.AreEqual(DriftTierState.Armed, m.StateOf("testtier"), "at the limit, still armed");

            m.TickAt(t0.AddSeconds(601));
            Assert.AreEqual(DriftTierState.Idle, m.StateOf("testtier"));
            Assert.IsTrue(rec.Calls.Single().StartsWith("refund"));
            Assert.IsFalse(eventLock.IsLocked(Ready));
        }

        [TestMethod]
        public void DefenseStartThrow_AbortsTheRun()
        {
            var m = NewManager(Tier());
            rec.ThrowOnStart = true;
            m.Arm("testtier", Request(null), out _);

            m.TickAt(now);

            Assert.AreEqual(DriftTierState.Idle, m.StateOf("testtier"));
            CollectionAssert.AreEqual(new[] { "start testtier Starter", "stop testtier Abort", "refund testtier Starter []" }, rec.Calls);
            Assert.IsFalse(eventLock.IsLocked(Ready));
        }

        [TestMethod]
        public void EndDuringDefenseStart_StopsTheDefenseAgainAfterStartReturns()
        {
            // A console /drifttier end runs off the world thread: its Stop can land before the runner's Start finishes.
            var m = NewManager(Tier());
            rec.OnStart = () => m.End("testtier", DriftTierEndReason.Abort, "console end");
            m.Arm("testtier", Request(null), out _);

            m.TickAt(now);

            Assert.AreEqual(DriftTierState.Idle, m.StateOf("testtier"));
            CollectionAssert.AreEqual(
                new[] { "start testtier Starter", "stop testtier Abort", "refund testtier Starter []", "stop testtier Abort" },
                rec.Calls,
                "the last call is the re-check's Stop, after Start returned");
        }

        [TestMethod]
        public void NoEndDuringStart_StopsNothing()
        {
            var m = NewManager(Tier());
            m.Arm("testtier", Request(null), out _);
            m.TickAt(now);

            CollectionAssert.AreEqual(new[] { "start testtier Starter" }, rec.Calls);
        }

        // ---- End and the retail event -----------------------------------------------------------------------------

        [TestMethod]
        public void End_FromActive_StopsTheDefense_UnlocksAndRestartsTheEvent()
        {
            var m = NewManager(Tier());
            m.Arm("testtier", Request(null), out _);
            m.TickAt(now);

            Assert.IsTrue(m.End("testtier", DriftTierEndReason.Success));

            Assert.AreEqual(DriftTierState.Idle, m.StateOf("testtier"));
            Assert.IsFalse(eventLock.IsLocked(Ready));
            CollectionAssert.AreEqual(new[] { "stop " + Ready, "start " + Ready }, Events, "Ready was On at arm, so End restarts it");
            CollectionAssert.AreEqual(new[] { "start testtier Starter", "stop testtier Success" }, rec.Calls, "no refund on success");

            Assert.IsFalse(m.End("testtier", DriftTierEndReason.Success), "already Idle");
            Assert.AreEqual(DriftTierArmRefusal.None, m.Arm("testtier", Request(null), out _), "re-armable after End");
        }

        [TestMethod]
        public void End_LeavesTheEventOff_WhenItWasOffAtArm_AndRetailNeverAskedForIt()
        {
            var m = NewManager(Tier());
            SetOn(Ready, false);
            m.Arm("testtier", Request(null), out _);

            m.End("testtier", DriftTierEndReason.Abort);

            Assert.IsFalse(On(Ready));
            Assert.IsFalse(Events.Any(e => e.StartsWith("start ")));
        }

        [TestMethod]
        public void End_RestartsTheEvent_WhenRetailsStartWasRefusedWhileHeld()
        {
            // The Summoning timeline: Ready is Off when the reward Tulmada takes the tomes (the counter re-arms it at +180 s).
            var m = NewManager(Tier());
            SetOn(Ready, false);
            m.Arm("testtier", Request(null), out _);

            RetailStart(Ready); // the counter's delayed StartEvent
            Assert.IsFalse(On(Ready));

            m.End("testtier", DriftTierEndReason.Fail);

            Assert.IsTrue(On(Ready), "End replays the start retail asked for");
            Assert.AreEqual("start " + Ready, Events.Last());
        }

        [TestMethod]
        public void End_DoesNotRestart_WhileTheRestartUnlessEventRuns()
        {
            var m = NewManager(Tier(restartUnless: Started));
            m.Arm("testtier", Request(null), out _);
            SetOn(Started, true);

            m.End("testtier", DriftTierEndReason.Success);

            Assert.IsFalse(On(Ready), "a retail run in progress keeps Ready off");
            Assert.IsFalse(Events.Any(e => e.StartsWith("start ")));
        }

        [TestMethod]
        public void End_Fail_DoesNotRefund()
        {
            var m = NewManager(Tier());
            m.Arm("testtier", Request(null), out var run);
            m.NoteTomesTaken("testtier", run.RunId, new uint[] { 1, 2, 3 });
            m.TickAt(now);

            m.End("testtier", DriftTierEndReason.Fail);

            Assert.IsFalse(rec.Calls.Any(c => c.StartsWith("refund")), "Q6: a failed defense consumes the tomes");
        }

        [TestMethod]
        public void Abort_FromArmed_RefundsTheTakenTomes_WithoutStoppingADefense()
        {
            var m = NewManager(Tier());
            m.Arm("testtier", Request(new FakeNpc()), out var run);
            Assert.IsTrue(m.NoteTomesTaken("testtier", run.RunId, new uint[] { 1008755, 1008756, 1008757 }));

            m.End("testtier", DriftTierEndReason.Abort, "test");

            CollectionAssert.AreEqual(new[] { "refund testtier Starter [1008755,1008756,1008757]" }, rec.Calls);
            Assert.AreEqual("start " + Ready, Events.Last());
        }

        [TestMethod]
        public void StaleEnd_ForAnOlderRun_IsIgnored()
        {
            var m = NewManager(Tier());
            m.Arm("testtier", Request(null), out var first);
            m.End("testtier", DriftTierEndReason.Abort);
            m.Arm("testtier", Request(null), out var second);

            Assert.IsFalse(m.End("testtier", DriftTierEndReason.Fail, runId: first.RunId));
            Assert.AreEqual(DriftTierState.Armed, m.StateOf("testtier"));
            Assert.IsFalse(m.NoteTomesTaken("testtier", first.RunId, new uint[] { 1 }));
            Assert.IsTrue(m.End("testtier", DriftTierEndReason.Abort, runId: second.RunId));
        }

        [TestMethod]
        public void RunnerEndingFromInsideStart_DoesNotDeadlock()
        {
            var m = NewManager(Tier());
            rec.OnStart = () => m.End("testtier", DriftTierEndReason.Fail, "instant loss");
            m.Arm("testtier", Request(null), out _);

            m.TickAt(now);

            Assert.AreEqual(DriftTierState.Idle, m.StateOf("testtier"));
        }

        [TestMethod]
        public void Shutdown_AbortsEveryLiveTier_WithRefund()
        {
            var m = NewManager(Tier("one"), Tier("two", lockEvent: null), Tier("three"));
            m.Arm("one", Request(null), out _);
            m.TickAt(now);
            m.Arm("two", Request(new FakeNpc()), out _);

            m.Shutdown();

            Assert.AreEqual(DriftTierState.Idle, m.StateOf("one"));
            Assert.AreEqual(DriftTierState.Idle, m.StateOf("two"));
            Assert.AreEqual(2, rec.Calls.Count(c => c.StartsWith("refund")));
            Assert.IsTrue(rec.Calls.Contains("stop one Abort"));
            Assert.IsFalse(rec.Calls.Contains("stop two Abort"), "an Armed run had no defense to stop");
        }

        [TestMethod]
        public void TwoTiersOnOneEvent_TheEventRestartsOnlyWhenBothEnd_FromTheFirstHoldersRecord()
        {
            var m = NewManager(Tier("one"), Tier("two"));
            m.Arm("one", Request(null), out _);   // Ready was On: recorded
            m.Arm("two", Request(null), out _);   // Ready now Off, but the first holder's record stands

            m.End("one", DriftTierEndReason.Abort);
            Assert.IsTrue(eventLock.IsLocked(Ready));
            Assert.IsFalse(Events.Any(e => e.StartsWith("start ")), "still held by two");

            m.End("two", DriftTierEndReason.Abort);
            Assert.AreEqual("start " + Ready, Events.Last());
        }

        [TestMethod]
        public void Reload_KeepsTheRunInFlightOnItsOwnDefinition()
        {
            var m = NewManager(Tier());
            m.Arm("testtier", Request(null), out var run);

            m.ReplaceStore(DriftTierStore.Empty);

            Assert.AreSame(run, m.RunOf("testtier"));
            Assert.IsTrue(m.StatusLines().Any(l => l.Contains("removed by reload")));
            Assert.IsTrue(m.End("testtier", DriftTierEndReason.Abort));
            Assert.IsFalse(eventLock.IsLocked(Ready), "unlocked from the run's own definition");
        }

        // ---- concurrency -----------------------------------------------------------------------------------------

        /// <summary>
        /// An End racing an Arm must not leave the event Off with no holder. The Arm's StopEvent runs inside the slot lock, so an
        /// End issued from another thread at that moment waits for the Arm to finish and then restarts the event.
        /// </summary>
        [TestMethod]
        [TestCategory("Concurrency")]
        public void EndRacingArm_NeverLeavesTheEventOffWithNoHolder()
        {
            var m = NewManager(Tier());
            Thread ender = null;
            bool? enderFinishedDuringStop = null;

            onStopEvent = () =>
            {
                ender = new Thread(() => m.End("testtier", DriftTierEndReason.Abort, "race"));
                ender.Start();
                enderFinishedDuringStop = ender.Join(200);
            };

            Assert.AreEqual(DriftTierArmRefusal.None, m.Arm("testtier", Request(null), out _));
            onStopEvent = null;
            Assert.IsTrue(ender.Join(5000), "the End completed after the Arm released the lock");

            Assert.AreEqual(false, enderFinishedDuringStop, "the End waited for the Arm's StopEvent");
            Assert.AreEqual(DriftTierState.Idle, m.StateOf("testtier"));
            Assert.IsFalse(eventLock.IsLocked(Ready));
            Assert.IsTrue(On(Ready), "the End's restart came after the Arm's stop");
            CollectionAssert.AreEqual(new[] { "stop " + Ready, "start " + Ready }, Events);
        }

        [TestMethod]
        [TestCategory("Concurrency")]
        public void ConcurrentArms_ExactlyOneWins()
        {
            var m = NewManager(Tier());
            var wins = 0;
            using var barrier = new Barrier(8);

            var threads = Enumerable.Range(0, 8).Select(i => new Thread(() =>
            {
                barrier.SignalAndWait();

                if (m.Arm("testtier", Request(null, "p" + i), out _) == DriftTierArmRefusal.None)
                    Interlocked.Increment(ref wins);
            })).ToList();

            threads.ForEach(t => t.Start());
            threads.ForEach(t => Assert.IsTrue(t.Join(5000)));

            Assert.AreEqual(1, wins);
            CollectionAssert.AreEqual(new[] { "stop " + Ready }, Events, "one lock, one stop");
        }
    }
}
