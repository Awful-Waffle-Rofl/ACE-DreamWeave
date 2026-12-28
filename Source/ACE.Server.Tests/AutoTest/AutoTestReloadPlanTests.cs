using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

using ACE.Entity.Enum.Properties;
using ACE.Server.AutoTest;
using ACE.Server.Entity.Actions;
using ACE.Server.Managers;
using ACE.Server.Tests.QuestStatus;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.AutoTest
{
    /// <summary>
    /// The decision of <c>reload lb</c> with the landblock lookup and the reload injected (loaded: reload, unloaded: skip, never a load), the tally that
    /// holds the reply back until the last reload has been applied, and the handler on a bare Player through <see cref="AutoTestSeams.Reload"/>.
    /// </summary>
    [TestClass]
    public class AutoTestReloadPlanTests
    {
        private sealed class FakeLandblock
        {
            public readonly ushort Id;
            public FakeLandblock(ushort id) => Id = id;
        }

        [ClassInitialize]
        public static void ClassInit(TestContext _)
        {
            DefaultPropertyManager.LoadDefaultProperties();
            TestGameTables.EnsureInitialized();
        }

        // ---- the decision

        private static AutoTestReloadOutcome O(int reloaded = 0, int notLoaded = 0, int busy = 0, int timedOut = 0, int failed = 0)
            => new AutoTestReloadOutcome(reloaded, notLoaded, busy, timedOut, failed);

        private static AutoTestReloadTally RunPlan(IReadOnlyList<ushort> ids, Func<ushort, FakeLandblock> lookup, Action<FakeLandblock, Action<AutoTestReloadResult>> reload,
            Action<AutoTestReloadOutcome> done, Func<FakeLandblock, bool> isCurrent = null)
            => AutoTestReloadPlan.Run(ids, lookup, isCurrent ?? (_ => true), reload, done);

        [TestMethod]
        public void Loaded_IsReloaded_Unloaded_IsSkipped_AndTheLookupIsAskedForEveryIdExactlyOnce()
        {
            var loaded = new Dictionary<ushort, FakeLandblock> { [0x8A04] = new FakeLandblock(0x8A04), [0x0007] = new FakeLandblock(0x0007) };
            var asked = new List<ushort>();
            var reloaded = new List<ushort>();
            AutoTestReloadOutcome? outcome = null;

            RunPlan(new ushort[] { 0x8A04, 0x1234, 0x0007 },
                id => { asked.Add(id); return loaded.GetValueOrDefault(id); },
                (lb, report) => { reloaded.Add(lb.Id); report(AutoTestReloadResult.Reloaded); },
                o => outcome = o);

            CollectionAssert.AreEqual(new ushort[] { 0x8A04, 0x1234, 0x0007 }, asked);
            CollectionAssert.AreEqual(new ushort[] { 0x8A04, 0x0007 }, reloaded, "an unloaded landblock must never reach the reload");
            Assert.AreEqual(O(reloaded: 2, notLoaded: 1), outcome);
        }

        [TestMethod]
        public void NothingLoaded_ReloadIsNeverCalled_AndTheOutcomeIsAllNotLoaded()
        {
            var calls = 0;
            AutoTestReloadOutcome? outcome = null;

            RunPlan(new ushort[] { 1, 2, 3 }, _ => null, (_, _) => calls++, o => outcome = o);

            Assert.AreEqual(0, calls);
            Assert.AreEqual(O(notLoaded: 3), outcome);
        }

        [TestMethod]
        public void AReloadThatThrows_CountsFailed_AndTheRestStillRun()
        {
            AutoTestReloadOutcome? outcome = null;
            var ran = new List<ushort>();

            RunPlan(new ushort[] { 1, 2 }, id => new FakeLandblock(id),
                (lb, report) =>
                {
                    if (lb.Id == 1)
                        throw new InvalidOperationException();

                    ran.Add(lb.Id);
                    report(AutoTestReloadResult.Reloaded);
                },
                o => outcome = o);

            CollectionAssert.AreEqual(new ushort[] { 2 }, ran);
            Assert.AreEqual(O(reloaded: 1, failed: 1), outcome);
        }

        [TestMethod]
        public void ALookupThatThrows_CountsFailed()
        {
            AutoTestReloadOutcome? outcome = null;

            RunPlan(new ushort[] { 1 }, id => id == 1 ? throw new InvalidOperationException() : null, (_, _) => { }, o => outcome = o);

            Assert.AreEqual(O(failed: 1), outcome);
        }

        [TestMethod]
        public void BusyAndFailedAndTimedOutReports_AreCountedEachOnItsOwn()
        {
            AutoTestReloadOutcome? outcome = null;
            var results = new Queue<AutoTestReloadResult>(new[] { AutoTestReloadResult.Busy, AutoTestReloadResult.TimedOut, AutoTestReloadResult.Failed, AutoTestReloadResult.NotLoaded });

            RunPlan(new ushort[] { 1, 2, 3, 4 }, id => new FakeLandblock(id), (_, report) => report(results.Dequeue()), o => outcome = o);

            Assert.AreEqual(O(notLoaded: 1, busy: 1, timedOut: 1, failed: 1), outcome);
        }

        // ---- the reply waits for the last reload

        [TestMethod]
        public void Completion_WaitsForEveryQueuedReload_AndFiresExactlyOnce()
        {
            var pendingReports = new List<Action<AutoTestReloadResult>>();
            var fired = new List<AutoTestReloadOutcome>();

            RunPlan(new ushort[] { 1, 2, 3 }, id => id == 2 ? null : new FakeLandblock(id), (_, report) => pendingReports.Add(report), fired.Add);

            Assert.AreEqual(0, fired.Count, "queued but not yet applied: no completion (so no reply)");
            Assert.AreEqual(2, pendingReports.Count);

            pendingReports[0](AutoTestReloadResult.Reloaded);
            Assert.AreEqual(0, fired.Count, "one landblock is still pending");

            pendingReports[1](AutoTestReloadResult.Reloaded);
            Assert.AreEqual(1, fired.Count);
            Assert.AreEqual(O(reloaded: 2, notLoaded: 1), fired[0]);

            pendingReports[1](AutoTestReloadResult.Failed);
            Assert.AreEqual(1, fired.Count, "a duplicate report must not fire it again");
            Assert.AreEqual(O(reloaded: 2, notLoaded: 1), fired[0]);
        }

        [TestMethod]
        public void ADuplicateReport_DoesNotCountTwice()
        {
            var reports = new List<Action<AutoTestReloadResult>>();
            var fired = new List<AutoTestReloadOutcome>();

            RunPlan(new ushort[] { 1, 2 }, id => new FakeLandblock(id), (_, report) => reports.Add(report), fired.Add);

            reports[0](AutoTestReloadResult.Reloaded);
            reports[0](AutoTestReloadResult.Reloaded);
            Assert.AreEqual(0, fired.Count, "the second landblock has not reported; a repeat of the first must not stand in for it");

            reports[1](AutoTestReloadResult.Reloaded);
            Assert.AreEqual(O(reloaded: 2), fired.Single());
        }

        [TestMethod]
        public void Expire_CountsAStillLoadedSilentLandblockTimedOut_AndAnUnloadedOneNotLoaded()
        {
            var reports = new List<Action<AutoTestReloadResult>>();
            var fired = new List<AutoTestReloadOutcome>();
            var unloaded = new HashSet<ushort> { 3 };

            var tally = RunPlan(new ushort[] { 1, 2, 3 }, id => new FakeLandblock(id), (_, report) => reports.Add(report), fired.Add, lb => !unloaded.Contains(lb.Id));

            reports[0](AutoTestReloadResult.Reloaded);
            tally.Expire();

            Assert.AreEqual(O(reloaded: 1, notLoaded: 1, timedOut: 1), fired.Single());

            reports[1](AutoTestReloadResult.Reloaded);
            tally.Expire();
            Assert.AreEqual(1, fired.Count, "a late report after the expiry changes nothing");
        }

        [TestMethod]
        public void Expire_AfterCompletion_DoesNothing()
        {
            var fired = 0;
            var tally = RunPlan(new ushort[] { 1 }, id => new FakeLandblock(id), (_, report) => report(AutoTestReloadResult.Reloaded), _ => fired++);

            tally.Expire();

            Assert.AreEqual(1, fired);
        }

        [TestMethod]
        public void ExpiryIsThirtySeconds()
        {
            Assert.AreEqual(30d, AutoTestReloadPlan.ExpireSeconds);
        }

        [TestMethod]
        public void NoIds_StillCompletes()
        {
            AutoTestReloadOutcome? outcome = null;

            RunPlan(Array.Empty<ushort>(), _ => null, (_, _) => { }, o => outcome = o);

            Assert.AreEqual(O(), outcome);
        }

        [TestMethod]
        public void ConcurrentReports_FireOnce_WithTheRightCounts()
        {
            for (var round = 0; round < 50; round++)
            {
                var reports = new List<Action<AutoTestReloadResult>>();
                var fired = new List<AutoTestReloadOutcome>();
                var ids = Enumerable.Range(1, 16).Select(i => (ushort)i).ToArray();

                RunPlan(ids, id => new FakeLandblock(id), (_, report) => reports.Add(report), o => { lock (fired) fired.Add(o); });

                System.Threading.Tasks.Parallel.ForEach(reports, r => r(AutoTestReloadResult.Reloaded));

                Assert.AreEqual(1, fired.Count);
                Assert.AreEqual(O(reloaded: 16), fired[0]);
            }
        }

        // ---- the reply line

        [TestMethod]
        public void Reply_Ok_IsTheFamilyFormat()
        {
            Assert.AreEqual("@@T1 3 reload-lb OK reloaded=2 notloaded=1", AutoTestReloadPlan.Reply("3", "reload-lb", O(reloaded: 2, notLoaded: 1)));
            Assert.AreEqual("@@T1 - reload-lb OK reloaded=0 notloaded=0", AutoTestReloadPlan.Reply("-", "reload-lb", O()));
        }

        [TestMethod]
        public void Reply_BusyTimeoutAndFailed_AreErr_WithTheirOwnCounts_AndTheMostSevereReason()
        {
            Assert.AreEqual("@@T1 3 reload-lb ERR reloadbusy reloaded=1 notloaded=0 busy=1", AutoTestReloadPlan.Reply("3", "reload-lb", O(reloaded: 1, busy: 1)));
            Assert.AreEqual("@@T1 3 reload-lb ERR reloadtimeout reloaded=1 notloaded=0 busy=1 timeout=2", AutoTestReloadPlan.Reply("3", "reload-lb", O(reloaded: 1, busy: 1, timedOut: 2)));
            Assert.AreEqual("@@T1 3 reload-lb ERR reloadfailed reloaded=1 notloaded=0 timeout=1 failed=2", AutoTestReloadPlan.Reply("3", "reload-lb", O(reloaded: 1, timedOut: 1, failed: 2)));
        }

        // ---- one landblock's reload sequence (the live path, with the world side injected)

        private sealed class Rig
        {
            public readonly FakeLandblock Lb = new FakeLandblock(0x8A04);
            public readonly List<string> Calls = new List<string>();
            public readonly List<AutoTestReloadResult> Reports = new List<AutoTestReloadResult>();
            public readonly Queue<Action> Queue = new Queue<Action>();
            public readonly Queue<Action> NextTick = new Queue<Action>();
            public readonly Queue<Action> NextPoll = new Queue<Action>();

            public bool Current = true;
            public bool Settled = true;
            public bool Faulted;
            public double Clock;
            public Action OnInit = () => { };
            public Action OnDestroy = () => { };
            public Action OnClear = () => { };

            public AutoTestReloadSteps<FakeLandblock> Steps => new AutoTestReloadSteps<FakeLandblock>
            {
                IsCurrent = _ => { Calls.Add("current?"); return Current; },
                IsSettled = _ => { Calls.Add("settled?"); return Settled; },
                HasFaulted = _ => Faulted,
                Begin = _ => { Calls.Add("begin"); Settled = false; Faulted = false; },
                Abort = _ => { Calls.Add("abort"); Settled = true; },
                Destroy = _ => { Calls.Add("destroy"); OnDestroy(); },
                ClearCache = _ => { Calls.Add("clear"); OnClear(); },
                Init = _ => { Calls.Add("init"); OnInit(); },
                RunOnLandblock = (_, a) => Queue.Enqueue(a),
                AfterOneTick = (_, a) => NextTick.Enqueue(a),
                AfterPollInterval = (_, a) => NextPoll.Enqueue(a),
                Now = () => Clock,
            };

            public void Start() => AutoTestReloadPlan.ReloadOne(Lb, Steps, Reports.Add);

            public void DrainQueue() { while (Queue.Count > 0) Queue.Dequeue()(); }

            public void Tick() { var a = NextTick.Dequeue(); a(); DrainQueue(); }

            public void Poll() { var a = NextPoll.Dequeue(); a(); DrainQueue(); }

            public string Order => string.Join(",", Calls.Where(c => !c.EndsWith("?")));
        }

        [TestMethod]
        public void Sequence_HappyPath_RunsDestroyClearInit_InOrder_AndReportsOnlyOnceSettled()
        {
            var r = new Rig();
            r.OnInit = () => { };

            r.Start();
            Assert.AreEqual(0, r.Calls.Count, "nothing runs until the landblock's own queue does");

            r.DrainQueue();
            Assert.AreEqual("begin,destroy,clear", r.Order);
            Assert.AreEqual(0, r.Reports.Count);

            r.Tick();
            Assert.AreEqual("begin,destroy,clear,init", r.Order);
            Assert.AreEqual(0, r.Reports.Count, "Init returned but the new load has not settled: no report yet");

            r.Poll();
            Assert.AreEqual(0, r.Reports.Count, "still not settled");

            r.Settled = true;
            r.Poll();
            CollectionAssert.AreEqual(new[] { AutoTestReloadResult.Reloaded }, r.Reports);
        }

        [TestMethod]
        public void Sequence_TheReportIsQueuedBehindTheLoadsOwnActions_NotSentInline()
        {
            var r = new Rig();
            r.Start();
            r.DrainQueue();
            r.Tick();
            r.Settled = true;

            var a = r.NextPoll.Dequeue();
            a();

            Assert.AreEqual(0, r.Reports.Count, "settled seen, but the report is a queued barrier so every action the load queued runs first");
            r.DrainQueue();
            Assert.AreEqual(1, r.Reports.Count);
        }

        [TestMethod]
        public void Sequence_NotCurrentAtStart_IsNotLoaded_AndNothingIsTouched()
        {
            var r = new Rig { Current = false };

            r.Start();
            r.DrainQueue();

            CollectionAssert.AreEqual(new[] { AutoTestReloadResult.NotLoaded }, r.Reports);
            Assert.AreEqual("", r.Order);
        }

        [TestMethod]
        public void Sequence_NotCurrentAfterTheTick_IsNotLoaded_AndInitIsNeverCalled()
        {
            var r = new Rig();
            r.Start();
            r.DrainQueue();
            r.Current = false;
            r.Tick();

            CollectionAssert.AreEqual(new[] { AutoTestReloadResult.NotLoaded }, r.Reports);
            Assert.AreEqual("begin,destroy,clear", r.Order, "init must not run on an unloaded landblock");
        }

        [TestMethod]
        public void Sequence_AnUnfinishedLoad_IsBusy_AndNothingIsDestroyed()
        {
            var r = new Rig { Settled = false };

            r.Start();
            r.DrainQueue();

            CollectionAssert.AreEqual(new[] { AutoTestReloadResult.Busy }, r.Reports);
            Assert.AreEqual("", r.Order, "destroying now would clear the actions the unfinished load has queued");
        }

        [TestMethod]
        public void Sequence_AFaultedLoad_IsReloaded_BecauseTheRearmClearsTheFault()
        {
            var r = new Rig { Faulted = true, Settled = false };

            r.Start();
            r.DrainQueue();
            r.Tick();
            r.Settled = true;
            r.Poll();

            Assert.AreEqual("begin,destroy,clear,init", r.Order);
            CollectionAssert.AreEqual(new[] { AutoTestReloadResult.Reloaded }, r.Reports);
        }

        [TestMethod]
        public void Sequence_ASecondReloadDuringTheFirst_IsBusy_AndDoesNotDestroyAgain()
        {
            var r = new Rig();
            r.Start();
            r.DrainQueue();       // the first reload has begun: the landblock is no longer settled
            r.Calls.Clear();

            r.Start();            // the second reload arrives before the first one's load has settled
            r.DrainQueue();

            CollectionAssert.AreEqual(new[] { AutoTestReloadResult.Busy }, r.Reports);
            Assert.AreEqual("", r.Order, "a second destroy would clear the first reload's queued population action");
        }

        [TestMethod]
        public void Sequence_DestroyThrows_ReportsFailedOnce_AndUndoesTheRearm_AndInitNeverRuns()
        {
            var r = new Rig { OnDestroy = () => throw new InvalidOperationException() };

            r.Start();
            r.DrainQueue();

            CollectionAssert.AreEqual(new[] { AutoTestReloadResult.Failed }, r.Reports);
            Assert.AreEqual("begin,destroy,abort", r.Order);
            Assert.IsTrue(r.Settled, "a failed reload must not leave the landblock flagged unpopulated forever");
            Assert.AreEqual(0, r.NextTick.Count);
        }

        [TestMethod]
        public void Sequence_ClearCacheThrows_ReportsFailedOnce_AndUndoesTheRearm()
        {
            var r = new Rig { OnClear = () => throw new InvalidOperationException() };

            r.Start();
            r.DrainQueue();

            CollectionAssert.AreEqual(new[] { AutoTestReloadResult.Failed }, r.Reports);
            Assert.AreEqual("begin,destroy,clear,abort", r.Order);
        }

        [TestMethod]
        public void Sequence_InitThrows_ReportsFailedOnce_AndUndoesTheRearm()
        {
            var r = new Rig { OnInit = () => throw new InvalidOperationException() };

            r.Start();
            r.DrainQueue();
            r.Tick();

            CollectionAssert.AreEqual(new[] { AutoTestReloadResult.Failed }, r.Reports);
            Assert.AreEqual("begin,destroy,clear,init,abort", r.Order);
            Assert.AreEqual(0, r.NextPoll.Count);
        }

        [TestMethod]
        public void Sequence_AFaultInTheNewLoad_ReportsFailedOnce()
        {
            var r = new Rig();
            r.Start();
            r.DrainQueue();
            r.Tick();
            r.Faulted = true;
            r.Poll();

            CollectionAssert.AreEqual(new[] { AutoTestReloadResult.Failed }, r.Reports);
            Assert.AreEqual(0, r.NextPoll.Count, "polling stops after a fault");
        }

        [TestMethod]
        public void Sequence_UnloadedWhileWaiting_IsNotLoaded_AndPollingStops()
        {
            var r = new Rig();
            r.Start();
            r.DrainQueue();
            r.Tick();
            r.Current = false;
            r.Poll();

            CollectionAssert.AreEqual(new[] { AutoTestReloadResult.NotLoaded }, r.Reports);
            Assert.AreEqual(0, r.NextPoll.Count);
        }

        [TestMethod]
        public void Sequence_NeverSettling_StopsPollingAtTheDeadline_AndLeavesTheReportToTheExpiry()
        {
            var r = new Rig();
            r.Start();
            r.DrainQueue();
            r.Tick();

            r.Clock = AutoTestReloadPlan.ExpireSeconds - 1;
            r.Poll();
            Assert.AreEqual(1, r.NextPoll.Count, "still inside the deadline: keep polling");

            r.Clock = AutoTestReloadPlan.ExpireSeconds + 1;
            r.Poll();

            Assert.AreEqual(0, r.Reports.Count, "no report of its own: the tally's expiry classifies it");
            Assert.AreEqual(0, r.NextPoll.Count);
        }

        [TestMethod]
        public void Sequence_ThroughTheTally_ExpiryOfAStuckReload_IsTimedOut_NotFailed()
        {
            var r = new Rig();
            AutoTestReloadOutcome? outcome = null;

            var tally = AutoTestReloadPlan.Run(new ushort[] { 0x8A04 }, _ => r.Lb, _ => r.Current, (lb, report) => AutoTestReloadPlan.ReloadOne(lb, r.Steps, report), o => outcome = o);
            r.DrainQueue();
            r.Tick();
            tally.Expire();

            Assert.AreEqual(O(timedOut: 1), outcome);
        }

        // ---- secondary wiring pins (the live landblock cannot run here; the behaviour above is tested through the delegates)

        [TestMethod]
        public void Wiring_TheLiveStepsAreTheEngineCallsTheSequenceNames()
        {
            var live = ACE.Server.Tests.ThreadDungeons.PooledLootSourceText.Read("Source/ACE.Server/AutoTest/AutoTestReloadLive.cs");

            foreach (var pin in new[]
            {
                @"IsCurrent\s*=\s*LandblockManager\.IsCurrentInstance",
                @"IsSettled\s*=\s*lb\s*=>\s*lb\.PopulationSettled",
                @"HasFaulted\s*=\s*lb\s*=>\s*lb\.CreateWorldObjectsFaulted",
                @"Begin\s*=\s*lb\s*=>\s*lb\.BeginReloadPopulation\(\)",
                @"Abort\s*=\s*lb\s*=>\s*lb\.AbortReloadPopulation\(\)",
                @"Destroy\s*=\s*lb\s*=>\s*lb\.DestroyAllNonPlayerObjects\(\)",
                @"ClearCache\s*=\s*lb\s*=>\s*DatabaseManager\.World\.ClearCachedInstancesByLandblock\(lb\.Id\.Landblock\)",
                @"Init\s*=\s*lb\s*=>\s*lb\.Init\(true\)",
                @"expiry\.AddAction\(watchdog,\s*tally\.Expire\)",
            })
                Assert.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(live, pin), pin);

            var player = ACE.Server.Tests.ThreadDungeons.PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_AutoTest.cs");
            Assert.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(player, @"AutoTestReloadLive\.Run\(ids,\s*this,\s*done\)"));
        }

        [TestMethod]
        public void Wiring_TheLandblockMarksItsPopulationTaskDone_EvenWhenAStepThrows()
        {
            var src = ACE.Server.Tests.ThreadDungeons.PooledLootSourceText.Read("Source/ACE.Server/Entity/Landblock.cs");

            Assert.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(src, @"SpawnAvatarSeats\(\);\s*\}\s*finally\s*\{\s*populationTaskDone\s*=\s*true;"));
            Assert.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(src, @"PopulationSettled\s*=>\s*populationTaskDone\s*&&\s*CreateWorldObjectsCompleted"));
        }

        // ---- the handler on a bare Player

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "ephemeralPositions")]
        private static extern ref Dictionary<PositionType, ACE.Entity.Position> EphemeralPositions(WorldObject wo);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "positionCache")]
        private static extern ref Dictionary<PositionType, ACE.Entity.Position> PositionCache(WorldObject wo);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "actionQueue")]
        private static extern ref ActionQueue QueueOf(Player player);

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "Dispatch")]
        private static extern void Dispatch(Player player, AutoTestCommand cmd);

        private static Player Bare(List<string> replies, AutoTestSeams seams)
        {
            var p = QuestStatusPlayerKit.BarePlayer();
            EphemeralPositions(p) = new Dictionary<PositionType, ACE.Entity.Position>();
            PositionCache(p) = new Dictionary<PositionType, ACE.Entity.Position>();
            QueueOf(p) = new ActionQueue();
            p.AutoTestReplyHook = replies.Add;
            p.AutoTestHooks = seams;
            return p;
        }

        [TestMethod]
        public void Handler_RepliesOnlyWhenTheReloadCompletes_WithTheIdsTyped()
        {
            var replies = new List<string>();
            Action<AutoTestReloadOutcome> complete = null;
            IReadOnlyList<ushort> seen = null;
            var p = Bare(replies, new AutoTestSeams { Reload = (ids, done) => { seen = ids; complete = done; } });

            var parsed = AutoTestArgs.Parse("#9 reload lb 8A04,0007".Split(' '));
            Dispatch(p, parsed.Command);

            CollectionAssert.AreEqual(new ushort[] { 0x8A04, 0x0007 }, seen.ToArray());
            Assert.AreEqual(0, replies.Count, "no reply while the reload is still queued");

            complete(O(reloaded: 1, notLoaded: 1));

            Assert.AreEqual("@@T1 9 reload-lb OK reloaded=1 notloaded=1", replies.Single());
        }
    }
}
