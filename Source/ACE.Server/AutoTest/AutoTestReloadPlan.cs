using System;
using System.Collections.Generic;
using System.Linq;

namespace ACE.Server.AutoTest
{
    /// <summary>How one landblock's reload ended.</summary>
    internal enum AutoTestReloadResult
    {
        /// <summary>Its non-player objects were destroyed, its cached instances cleared, <c>Init(true)</c> ran and the new load has finished populating.</summary>
        Reloaded,

        /// <summary>It was not loaded (at the lookup, or by the time the queued reload ran, or it unloaded before it reported). Nothing was reset: the next load spawns fresh anyway.</summary>
        NotLoaded,

        /// <summary>It is still in a load of its own (first load, or an earlier reload). Nothing was done: clearing its queue now could drop that load's actions.</summary>
        Busy,

        /// <summary>It was still loaded but had not reported when <see cref="AutoTestReloadTally.Expire"/> ran: the reload may well still finish, but the reply cannot vouch for it.</summary>
        TimedOut,

        /// <summary>The reload threw, or its population task faulted.</summary>
        Failed,
    }

    internal readonly record struct AutoTestReloadOutcome(int Reloaded, int NotLoaded, int Busy, int TimedOut, int Failed);

    /// <summary>
    /// Counts the landblocks of one <c>reload lb</c> as they report back and fires the completion exactly once, after the last of them. The
    /// reply is built from the completion, so it can never arrive before every queued reload has been applied. Thread-safe: each landblock
    /// reports from its own thread. Each landblock holds a slot that reports at most once; whatever has not reported at <see cref="Expire"/> is
    /// classified by that slot's own expiry rule.
    /// </summary>
    internal sealed class AutoTestReloadTally
    {
        private sealed class Slot
        {
            public bool Reported;
            public Func<AutoTestReloadResult> OnExpire;
        }

        private readonly object gate = new object();
        private readonly Action<AutoTestReloadOutcome> done;
        private readonly List<Slot> slots = new List<Slot>();

        // One hold for the dispatch loop itself, so a reload that reports synchronously cannot complete the tally while later ones are still being queued.
        private int pending = 1;
        private int reloaded, notLoaded, busy, timedOut, failed;
        private bool fired;

        public AutoTestReloadTally(Action<AutoTestReloadOutcome> done) => this.done = done;

        /// <summary>
        /// One more landblock is about to be queued. Returns its report callback (safe from any thread; only the first call counts).
        /// <paramref name="onExpire"/> says how to count it if it never reports.
        /// </summary>
        public Action<AutoTestReloadResult> Expect(Func<AutoTestReloadResult> onExpire)
        {
            var slot = new Slot { OnExpire = onExpire };

            lock (gate)
            {
                pending++;
                slots.Add(slot);
            }

            return result =>
            {
                lock (gate)
                {
                    if (slot.Reported)
                        return;

                    slot.Reported = true;
                    Count(result);
                    pending--;
                }

                TryFire();
            };
        }

        /// <summary>The dispatch loop is finished: drops its hold, so the tally completes once every queued landblock has reported.</summary>
        public void Seal()
        {
            lock (gate)
                pending--;

            TryFire();
        }

        /// <summary>Gives up on landblocks that never reported: each is counted by its own expiry rule, and the completion fires now.</summary>
        public void Expire()
        {
            List<Slot> open;

            lock (gate)
            {
                if (fired)
                    return;

                open = slots.Where(s => !s.Reported).ToList();

                foreach (var slot in open)
                    slot.Reported = true;
            }

            foreach (var slot in open)
            {
                AutoTestReloadResult result;

                try
                {
                    result = slot.OnExpire();
                }
                catch (Exception)
                {
                    result = AutoTestReloadResult.TimedOut;
                }

                lock (gate)
                {
                    Count(result);
                    pending--;
                }
            }

            TryFire();
        }

        private void Count(AutoTestReloadResult result)
        {
            switch (result)
            {
                case AutoTestReloadResult.Reloaded: reloaded++; break;
                case AutoTestReloadResult.NotLoaded: notLoaded++; break;
                case AutoTestReloadResult.Busy: busy++; break;
                case AutoTestReloadResult.TimedOut: timedOut++; break;
                default: failed++; break;
            }
        }

        private void TryFire()
        {
            AutoTestReloadOutcome outcome;

            lock (gate)
            {
                if (fired || pending > 0)
                    return;

                fired = true;
                outcome = new AutoTestReloadOutcome(reloaded, notLoaded, busy, timedOut, failed);
            }

            done(outcome);
        }
    }

    /// <summary>
    /// The world side of one landblock's reload, as delegates, so the sequence is a tested behaviour with no LandblockManager, database or tick.
    /// Every delegate that touches the landblock runs on the landblock's own queue (<see cref="RunOnLandblock"/> and the two "after" hops).
    /// </summary>
    internal sealed class AutoTestReloadSteps<T> where T : class
    {
        /// <summary>The very object still loaded at its id (false once unloaded, or replaced).</summary>
        public Func<T, bool> IsCurrent;

        /// <summary>The landblock's load has finished populating (population task returned and its completion action ran).</summary>
        public Func<T, bool> IsSettled;

        /// <summary>The landblock's population task faulted before it could complete.</summary>
        public Func<T, bool> HasFaulted;

        /// <summary>Rearms the populated flags so <see cref="IsSettled"/> turns true again only for the new load.</summary>
        public Action<T> Begin;

        /// <summary>Undoes <see cref="Begin"/> when the reload failed before <see cref="Init"/>.</summary>
        public Action<T> Abort;

        public Action<T> Destroy;
        public Action<T> ClearCache;
        public Action<T> Init;

        /// <summary>Queues the action on the landblock's own action queue.</summary>
        public Action<T, Action> RunOnLandblock;

        /// <summary>Queues the action on the landblock's queue after one world tick.</summary>
        public Action<T, Action> AfterOneTick;

        /// <summary>Queues the action on the landblock's queue after <see cref="AutoTestReloadPlan.PollSeconds"/>.</summary>
        public Action<T, Action> AfterPollInterval;

        /// <summary>Monotonic seconds.</summary>
        public Func<double> Now;

        /// <summary>Logs an exception the reload turned into a Failed report. Optional.</summary>
        public Action<T, Exception> OnError;
    }

    /// <summary>
    /// The decision of <c>reload lb</c>, with the landblock lookup and the reload itself injected: a landblock the lookup finds is reloaded, one it
    /// does not is skipped and counted as not loaded. Pure: no LandblockManager, no database.
    /// </summary>
    internal static class AutoTestReloadPlan
    {
        /// <summary>The wait before an unreported landblock is given up on (it counts as timed out, or as not loaded when it has unloaded since).</summary>
        public const double ExpireSeconds = 30;

        /// <summary>How often a reloaded landblock is asked whether its new load has finished.</summary>
        public const double PollSeconds = 0.25;

        /// <summary>
        /// For each id: <paramref name="lookup"/> returns the loaded landblock or null (it must NEVER load one). A hit is handed to
        /// <paramref name="reload"/> with a callback to report back on (any thread, exactly once); a miss is counted not loaded at once.
        /// <paramref name="done"/> fires once, after the last report. A landblock that never reports counts as not loaded when
        /// <paramref name="isCurrent"/> says it has unloaded since, else as timed out. Returns the tally so a caller can <see cref="AutoTestReloadTally.Expire"/> it.
        /// </summary>
        public static AutoTestReloadTally Run<T>(IReadOnlyList<ushort> ids, Func<ushort, T> lookup, Func<T, bool> isCurrent, Action<T, Action<AutoTestReloadResult>> reload,
            Action<AutoTestReloadOutcome> done) where T : class
        {
            var tally = new AutoTestReloadTally(done);

            foreach (var id in ids)
            {
                T landblock = null;
                var lookupFailed = false;

                try
                {
                    landblock = lookup(id);
                }
                catch (Exception)
                {
                    lookupFailed = true;
                }

                var found = landblock;
                var report = tally.Expect(() => found != null && isCurrent(found) ? AutoTestReloadResult.TimedOut : AutoTestReloadResult.NotLoaded);

                if (lookupFailed)
                {
                    report(AutoTestReloadResult.Failed);
                    continue;
                }

                if (landblock == null)
                {
                    report(AutoTestReloadResult.NotLoaded);
                    continue;
                }

                try
                {
                    reload(landblock, report);
                }
                catch (Exception)
                {
                    report(AutoTestReloadResult.Failed);
                }
            }

            tally.Seal();
            return tally;
        }

        /// <summary>
        /// One landblock's reload, in order, all on its own queue: re-check it is still the loaded one (else NotLoaded), refuse it while its own load is
        /// unfinished and has not faulted (Busy; a faulted load is dead, so reloading it is the way out), rearm the populated flags, destroy its non-player objects, clear its cached instances, wait one tick, re-check again,
        /// <c>Init(true)</c>, then poll until the new load has settled and report Reloaded from one more queued action (so every action the load queued has
        /// already run). Any throw reports Failed; before <c>Init</c> it also undoes the rearm. Each path reports at most once through <paramref name="report"/>.
        /// </summary>
        public static void ReloadOne<T>(T landblock, AutoTestReloadSteps<T> st, Action<AutoTestReloadResult> report) where T : class
        {
            void Guard(Action body)
            {
                try
                {
                    body();
                }
                catch (Exception ex)
                {
                    st.OnError?.Invoke(landblock, ex);
                    report(AutoTestReloadResult.Failed);
                }
            }

            void Wait(double deadline)
            {
                if (st.HasFaulted(landblock))
                {
                    report(AutoTestReloadResult.Failed);
                    return;
                }

                if (!st.IsCurrent(landblock))
                {
                    report(AutoTestReloadResult.NotLoaded);
                    return;
                }

                if (st.IsSettled(landblock))
                {
                    st.RunOnLandblock(landblock, () => report(AutoTestReloadResult.Reloaded));
                    return;
                }

                // Out of time: say nothing, the tally's expiry counts this landblock (timed out, or not loaded if it has unloaded).
                if (st.Now() >= deadline)
                    return;

                st.AfterPollInterval(landblock, () => Guard(() => Wait(deadline)));
            }

            st.RunOnLandblock(landblock, () => Guard(() =>
            {
                if (!st.IsCurrent(landblock))
                {
                    report(AutoTestReloadResult.NotLoaded);
                    return;
                }

                if (!st.IsSettled(landblock) && !st.HasFaulted(landblock))
                {
                    report(AutoTestReloadResult.Busy);
                    return;
                }

                st.Begin(landblock);

                try
                {
                    st.Destroy(landblock);
                    st.ClearCache(landblock);
                }
                catch (Exception)
                {
                    st.Abort(landblock);
                    throw;
                }

                st.AfterOneTick(landblock, () => Guard(() =>
                {
                    if (!st.IsCurrent(landblock))
                    {
                        report(AutoTestReloadResult.NotLoaded);
                        return;
                    }

                    try
                    {
                        st.Init(landblock);
                    }
                    catch (Exception)
                    {
                        st.Abort(landblock);
                        throw;
                    }

                    Wait(st.Now() + ExpireSeconds);
                }));
            }));
        }

        /// <summary>
        /// The reply line: <c>OK reloaded=n notloaded=m</c>. Busy, timed-out and failed landblocks add <c>busy=</c>, <c>timeout=</c> and <c>failed=</c> (only
        /// when non-zero) and make the status <c>ERR</c> with the reason <c>reloadfailed</c>, <c>reloadtimeout</c> or <c>reloadbusy</c> (the first that applies).
        /// An OK means every reloaded landblock's new load has finished populating (its objects are added; generators then spawn on their own timers).
        /// </summary>
        public static string Reply(string seq, string verb, AutoTestReloadOutcome o)
        {
            var pairs = new List<(string, string)> { ("reloaded", o.Reloaded.ToString()), ("notloaded", o.NotLoaded.ToString()) };

            if (o.Busy > 0)
                pairs.Add(("busy", o.Busy.ToString()));

            if (o.TimedOut > 0)
                pairs.Add(("timeout", o.TimedOut.ToString()));

            if (o.Failed > 0)
                pairs.Add(("failed", o.Failed.ToString()));

            if (o.Failed == 0 && o.TimedOut == 0 && o.Busy == 0)
                return AutoTestReply.Line(seq, verb, AutoTestReply.Ok, null, pairs.ToArray());

            var reason = o.Failed > 0 ? "reloadfailed" : o.TimedOut > 0 ? "reloadtimeout" : "reloadbusy";
            return AutoTestReply.Line(seq, verb, AutoTestReply.Err, reason, pairs.ToArray());
        }
    }
}
