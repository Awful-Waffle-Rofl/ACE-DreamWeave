using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;

using ACE.Entity;
using ACE.Server.Managers;
using ACE.Server.WorldObjects;

using log4net;

namespace ACE.Server.TestYourMight
{
    /// <summary>
    /// Runs the one Test Your Might contest at a time. The world thread ticks it from <c>WorldManager</c>: it takes the world
    /// event's hand-off from <see cref="TymInbox"/> (only when no contest runs), builds a <see cref="TymRun"/> over the live
    /// world, and drives it. Commands on other threads reach it through <see cref="TryStartAdmin"/> and <see cref="Stop"/>, which
    /// only hand the world thread a run or a cancel request; no world object is touched off the world thread.
    ///
    /// <see cref="ContestRunning"/> is read inside <c>WorldEventManager.sync</c>, so it is one volatile read and never locks.
    /// </summary>
    public static class TestYourMightManager
    {
        private static readonly ILog log = LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);

        /// <summary>An offer older than this is a stale anchor (the world moved on) and never starts a contest.</summary>
        public const double MaxOfferAgeSeconds = 120;

        private const string Name = "Test Your Might";

        private static TymRun run;
        private static double lastTick;

        /// <summary>The live world; a test swaps in a fake and restores it in finally.</summary>
        internal static ITymWorld World = new LiveTymWorld();

        /// <summary>Test seam: builds a challenge by kind. Null uses <see cref="TymChallenges.Create"/>. Restore in finally.</summary>
        internal static Func<TymChallengeKind, ITymChallenge> ChallengeFactory;

        /// <summary>Test seam: the clock the offer age is read against. Restore in finally (<see cref="ResetForTest"/> does).</summary>
        internal static Func<DateTime> UtcNow = () => DateTime.UtcNow;

        /// <summary>Test seam: overrides <see cref="ContestRunning"/> (the world event start-refusal tests). Restore in finally.</summary>
        internal static Func<bool> ContestRunningOverride;

        /// <summary>The shape of <see cref="TymTuning.Reload"/>: how many errors, and the list of them.</summary>
        internal delegate int TuningReloader(out List<string> errors);

        /// <summary>Test seam: what <see cref="LoadTuning"/> loads from. Production: <see cref="TymTuning.Reload"/> (Content/events/test-your-might/tuning.json). Restore in finally (<see cref="ResetForTest"/> does).</summary>
        internal static TuningReloader TuningLoader = TymTuning.Reload;

        /// <summary>
        /// Loads <c>Content/events/test-your-might/tuning.json</c> into <see cref="TymTuning.Current"/>: called once at server startup (Program) and
        /// again by <c>/worldevent reload</c>, so the file is what the next contest runs on. A contest already running keeps the snapshot it was
        /// built with. Never throws; a missing or bad file keeps the previous tuning and is logged. Returns a one-line summary for the reload reply.
        /// </summary>
        public static string LoadTuning()
        {
            try
            {
                var errorCount = TuningLoader(out var errors);

                if (errorCount == 0)
                {
                    log.Info($"[TYM] tuning loaded from {TymTuning.FolderName}/{TymTuning.FileName}");
                    return $"{Name} tuning loaded";
                }

                log.Warn($"[TYM] tuning loaded with {errorCount} error(s): {string.Join("; ", errors ?? new List<string>())}");
                return $"{Name} tuning: {errorCount} error(s), see the log";
            }
            catch (Exception ex)
            {
                log.Error("[TYM] tuning load threw; the previous tuning stays", ex);
                return $"{Name} tuning: load failed, see the log";
            }
        }

        /// <summary>True while a contest exists that has not finished. One volatile read, never a lock.</summary>
        public static bool ContestRunning
        {
            get
            {
                var over = ContestRunningOverride;

                if (over != null)
                    return over();

                var r = Volatile.Read(ref run);
                return r != null && !r.IsTerminal;
            }
        }

        /// <summary>"Test Your Might (Jump)", or just the name before a layout is drawn.</summary>
        public static string RunningLabel
        {
            get
            {
                var kind = Volatile.Read(ref run)?.Kind;
                return kind == null ? Name : $"{Name} ({kind})";
            }
        }

        /// <summary>
        /// World thread, once per heartbeat; self-throttled to <see cref="TymTuning.TickSeconds"/> (a cancel request skips the
        /// throttle). Never throws.
        /// </summary>
        public static void Tick()
        {
            try
            {
                var r = Volatile.Read(ref run);

                if (r != null && r.CancelRequested)
                {
                    r.Tick(World.Now);
                    Retire(r);
                    return;
                }

                var now = World.Now;

                if (now - lastTick < TymTuning.Current.TickSeconds)
                    return;

                lastTick = now;

                if (r != null)
                {
                    r.Tick(now);
                    Retire(r);

                    // One contest at a time: an offer that arrives meanwhile is dropped, not queued behind it.
                    if (TymInbox.TryTake(out var late, out _))
                        log.Info($"[TYM] hand-off for run {late.RunId} dropped: contest {r.ContestId} is still running");

                    return;
                }

                if (!TymInbox.TryTake(out var h, out var offeredUtc))
                    return;

                if (!PropertyManager.GetBool("test_your_might_enabled", true).Item)
                {
                    log.Info($"[TYM] hand-off for run {h.RunId} dropped: test_your_might_enabled is off");
                    return;
                }

                var age = (UtcNow() - offeredUtc).TotalSeconds;

                if (age > MaxOfferAgeSeconds)
                {
                    log.Info($"[TYM] hand-off for run {h.RunId} dropped: offered {age:0}s ago (limit {MaxOfferAgeSeconds:0}s)");
                    return;
                }

                Begin(h, null, admin: false);
            }
            catch (Exception ex)
            {
                log.Error("[TYM] Tick threw; skipping it this heartbeat", ex);
            }
        }

        /// <summary>
        /// Command thread. Starts an admin contest from <paramref name="h"/> (a hand-off built by the command: its position, a
        /// radius, no qualifiers, and Rewards only when the admin asked for crates). <paramref name="kind"/> null draws any kind
        /// that fits; a named kind that cannot be placed ends the contest with a local message. The layout is planned on the
        /// world thread's next tick, so a refusal here is only for "already running" and "no landblock".
        /// </summary>
        public static bool TryStartAdmin(TymHandoff h, TymChallengeKind? kind, out string error)
        {
            error = null;

            if (kind != null && !TymChallenges.DrawableKinds.Contains(kind.Value))
            {
                error = $"{kind.Value} is withdrawn for rework";
                return false;
            }

            if (h == null || h.Anchor == null)
            {
                error = "no position to run the contest at";
                return false;
            }

            ClearIfTerminal();

            if (ContestRunning)
            {
                error = $"{RunningLabel} is already running";
                return false;
            }

            if (!World.AnchorLoaded(0, h.Anchor))
            {
                error = "no landblock is loaded at that position";
                return false;
            }

            if (!Begin(h, kind, admin: true))
            {
                error = $"{RunningLabel} is already running";
                return false;
            }

            return true;
        }

        /// <summary>
        /// Command thread. Asks the running contest to cancel; the world thread's next tick cleans it up (no object is touched
        /// here). False when none is running.
        /// </summary>
        public static bool Stop(string why)
        {
            var r = Volatile.Read(ref run);

            if (r == null || r.IsTerminal)
                return false;

            r.RequestCancel(why);
            return true;
        }

        /// <summary>World thread, as it concedes: cancels any contest at once (cleanup, zone released, no crates).</summary>
        public static void OnShutdown()
        {
            try
            {
                var r = Interlocked.Exchange(ref run, null);

                r?.Cancel("server shutdown");
                TymInbox.TryTake(out _);
            }
            catch (Exception ex)
            {
                log.Error("[TYM] OnShutdown threw", ex);
            }
        }

        /// <summary>Test seam: what <see cref="DefenseRespawnFor"/> asks. Restore in finally (<see cref="ResetForTest"/> does).</summary>
        internal static Func<Player, Position> DefenseRespawnLookup = DefenseRespawnCore;

        /// <summary>
        /// Player.Die's question: where does this player respawn after dying in a live Defense contest? Null for every other death (no contest,
        /// another kind, not a contestant, outside the zone, no clear point), which then takes the normal destination. Called on the dying player's
        /// landblock thread, so it reads only the run reference and the challenge's immutable snapshot. Never throws.
        /// </summary>
        public static Position DefenseRespawnFor(Player player)
        {
            try
            {
                return DefenseRespawnLookup(player);
            }
            catch (Exception ex)
            {
                log.Error("[TYM] DefenseRespawnFor threw", ex);
                return null;
            }
        }

        private static Position DefenseRespawnCore(Player player)
        {
            var r = Volatile.Read(ref run);

            if (r == null || r.IsTerminal || player == null || player.Location == null)
                return null;

            return r.DefenseRespawnFor(player.Guid.Full, player.Location);
        }

        private static bool Begin(TymHandoff h, TymChallengeKind? kind, bool admin)
        {
            var tuning = TymTuning.Current;
            var create = ChallengeFactory ?? TymChallenges.Create;
            var pool = kind == null ? null : new List<TymChallengeKind> { kind.Value };

            var r = new TymRun(h, tuning, World, kinds => Random.Shared.Next(kinds.Length), admin, admin ? 1 : tuning.MinContestants, create, pool);

            if (Interlocked.CompareExchange(ref run, r, null) != null)
                return false;

            log.Info($"[TYM] contest {r.ContestId} accepted from run {h.RunId} admin={admin} kind={(kind?.ToString() ?? "random")} qualifiers={h.Qualifiers?.Count ?? 0}");
            return true;
        }

        private static void Retire(TymRun r)
        {
            if (!r.IsTerminal)
                return;

            Interlocked.CompareExchange(ref run, null, r);
            log.Info($"[TYM] contest {r.ContestId} {r.State}{(r.CancelReason == null ? "" : $" ({r.CancelReason})")}");
        }

        private static void ClearIfTerminal()
        {
            var r = Volatile.Read(ref run);

            if (r != null && r.IsTerminal)
                Interlocked.CompareExchange(ref run, null, r);
        }

        /// <summary>Test seam: drops any run and the throttle. Does not clean the old run up; a test cancels it first.</summary>
        internal static void ResetForTest()
        {
            DefenseRespawnLookup = DefenseRespawnCore;
            Interlocked.Exchange(ref run, null);
            lastTick = 0;
            ContestRunningOverride = null;
            ChallengeFactory = null;
            TuningLoader = TymTuning.Reload;
            UtcNow = () => DateTime.UtcNow;
        }

        internal static TymRun CurrentRunForTest => Volatile.Read(ref run);
    }
}
