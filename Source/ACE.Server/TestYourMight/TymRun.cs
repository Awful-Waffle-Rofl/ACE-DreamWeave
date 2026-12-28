using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;

using ACE.Entity;
using ACE.Server.ThreadDungeons;
using ACE.Server.WorldEvents;

using log4net;

namespace ACE.Server.TestYourMight
{
    /// <summary>
    /// One Test Your Might contest: Pending -> Countdown -> Running -> Resolving -> Done, or Cancelled from any state. Pure: no
    /// PropertyManager, no PlayerManager, no landblock; everything outside it goes through <see cref="ITymWorld"/>, so a fake
    /// world and a scripted clock drive it in tests. Tick, Cancel and the challenge calls all run on the world thread
    /// (<see cref="RequestCancel"/> is the one call another thread may make).
    ///
    /// The run owns three things that must never outlive it: the challenge's world objects, the protected zone, and the
    /// crates (granted once, only from Resolving, only when <c>h.Rewards</c>). Every terminal path goes through one close
    /// sequence that cleans up even when a step throws.
    /// </summary>
    public sealed class TymRun
    {
        private static readonly ILog log = LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);

        private static int lastContestId;

        /// <summary>
        /// Seconds the run's hard cap adds to the drawn challenge's own tuned duration, so the challenge normally ends itself
        /// first and the cap only catches a stuck one. The duration itself comes from tuning (<see cref="HardCapSeconds"/>).
        /// </summary>
        public const double HardCapSlackSeconds = 30;

        private readonly TymHandoff h;
        private readonly TymTuning t;
        private readonly ITymWorld world;
        private readonly Func<TymChallengeKind[], int> pick;
        private readonly bool admin;
        private readonly int minContestants;
        private readonly Func<TymChallengeKind, ITymChallenge> create;
        private readonly TymChallengeKind[] kinds;

        private volatile TymState state = TymState.Pending;
        private volatile bool closing;
        private volatile string cancelRequest;

        private ITymChallenge challenge;
        private TymContext ctx;
        private ProtectedZone zone;
        private bool cleaned;
        private bool bound;
        private double countdownEnd;
        private double hardCapAt;
        private readonly HashSet<int> marksAnnounced = new HashSet<int>();
        private readonly Dictionary<uint, double> awaySince = new Dictionary<uint, double>();

        /// <param name="pick">Chooses an index into the kinds still in the draw (the live one is random; tests script it).</param>
        /// <param name="admin">An admin contest: contestants are everyone in range, and a layout failure is announced locally.</param>
        /// <param name="create">Builds a challenge by kind; null uses <see cref="TymChallenges.Create"/>.</param>
        /// <param name="kinds">The kinds in the draw; null is <see cref="TymChallenges.DrawableKinds"/> (Speed is withheld). An admin who names one passes just that one.</param>
        public TymRun(TymHandoff h, TymTuning t, ITymWorld world, Func<TymChallengeKind[], int> pick, bool admin, int minContestants,
            Func<TymChallengeKind, ITymChallenge> create = null, IReadOnlyList<TymChallengeKind> kinds = null)
        {
            this.h = h ?? throw new ArgumentNullException(nameof(h));
            this.t = t ?? throw new ArgumentNullException(nameof(t));
            this.world = world ?? throw new ArgumentNullException(nameof(world));
            this.pick = pick ?? (k => 0);
            this.admin = admin;
            this.minContestants = Math.Max(1, minContestants);
            this.create = create ?? TymChallenges.Create;
            this.kinds = (kinds ?? TymChallenges.DrawableKinds).ToArray();
            ContestId = (uint)Interlocked.Increment(ref lastContestId);
        }

        public TymState State => state;
        public uint ContestId { get; }

        /// <summary>
        /// Where a contestant who dies in a live Defense contest respawns, or null (another kind, a non-contestant, a death outside the zone, no
        /// clear point, the contest over). Any thread: it only reads the challenge's immutable respawn snapshot.
        /// </summary>
        internal Position DefenseRespawnFor(uint guid, Position death)
            => (Volatile.Read(ref challenge) as Challenges.DefenseChallenge)?.RespawnFor(guid, death);

        /// <summary>The drawn challenge's kind; null until Pending has found a layout that fits.</summary>
        public TymChallengeKind? Kind { get; private set; }

        /// <summary>Why the run was cancelled (null while it is not).</summary>
        public string CancelReason { get; private set; }

        public bool IsAdmin => admin;
        public bool IsTerminal => state == TymState.Done || state == TymState.Cancelled;
        public bool CancelRequested => cancelRequest != null;

        /// <summary>
        /// True for this run's id while it can still change the world: not closing and not terminal. Read from landblock threads
        /// (volatile fields, no lock), so queued work that lands after a cancel is dropped.
        /// </summary>
        public bool IsValid(uint contestId) => contestId == ContestId && !closing && !IsTerminal;

        /// <summary>
        /// The seconds after Running starts at which the run resolves whatever the challenge says. From tuning: the drawn kind's
        /// own duration (Power duration, Jump rounds x round seconds, Speed and Defense caps) plus <see cref="HardCapSlackSeconds"/>.
        /// </summary>
        public static double HardCapSeconds(TymChallengeKind kind, TymTuning t)
        {
            var own = kind switch
            {
                TymChallengeKind.Power => t.Power.DurationSeconds,
                TymChallengeKind.Jump => t.Jump.MaxRounds * t.Jump.RoundSeconds,
                TymChallengeKind.Speed => t.Speed.CapSeconds,
                _ => t.Defense.CapSeconds,
            };

            return own + HardCapSlackSeconds;
        }

        /// <summary>
        /// The horizontal radius of the protected zone: the event radius plus the tuned zoneExtraRadius, for every kind. The same number is
        /// the leave limit, so the zone and the leave rule agree. Height is separate (<see cref="ZoneAbove"/>).
        /// </summary>
        public static float ZoneRadius(TymChallengeKind kind, float radius, TymTuning t) => (float)(radius + t.ZoneExtraRadius);

        /// <summary>
        /// How far above the anchor the zone reaches. Every kind registers a CYLINDER, measured on the ground plane like every other contest limit
        /// (the leave rule, the admit check, the announcements): a 3D sphere would leave a contestant on a ledge inside the contest but outside
        /// the protection. Jump's is the tallest course Jump tuning allows (a sphere covering that height would be about 220 m wide and protect
        /// strangers' deaths across several landblocks): maxRounds x the most pads a course can have (JumpConfig.MaxPlatforms) x the tallest
        /// rise (the ramp raises the rise range each round, up to TymJumpLayout.RiseCeiling), plus the summit slab. Every other kind is a band of zoneExtraRadius above and, as <see cref="ProtectedZoneRegistry"/> is given
        /// it, below the anchor. A zoneExtraRadius of 0 leaves those kinds a plain sphere (a zero-height cylinder would protect nobody).
        /// </summary>
        public static float ZoneAbove(TymChallengeKind kind, TymTuning t)
        {
            if (kind != TymChallengeKind.Jump)
                return (float)t.ZoneExtraRadius;

            return (float)(t.Jump.MaxRounds * JumpConfig.MaxPlatforms * TymJumpLayout.RiseCeiling(new JumpConfig()) + t.Jump.PlatformThickness);
        }

        /// <summary>A body's height margin inside the zone band: a point at the band's edge would let a jump leave it.</summary>
        internal const float BodyMargin = 2f;

        /// <summary>
        /// How far above or below the anchor's height a Defense or Power centre (and every point planned around it) may sit: the zone's band less
        /// <see cref="BodyMargin"/>. The band is zoneExtraRadius (see <see cref="ZoneAbove"/>), so it follows the tuning.
        /// </summary>
        internal static float HeightLimit(TymTuning t) => (float)t.ZoneExtraRadius - BodyMargin;

        /// <summary>
        /// Seconds until the zone's backstop expiry: the tuned zoneExpirySeconds, but never less than countdown + hard cap + 60, so a
        /// retuned cap can never let the zone lapse under a running contest.
        /// </summary>
        public static double ZoneExpirySeconds(TymChallengeKind kind, TymTuning t)
            => Math.Max(t.ZoneExpirySeconds, t.CountdownSeconds + HardCapSeconds(kind, t) + 60);

        /// <summary>Another thread's way to cancel: the world thread's next Tick performs it. The first request wins.</summary>
        public void RequestCancel(string why) => Interlocked.CompareExchange(ref cancelRequest, why ?? "cancelled", null);

        public void Tick(double now)
        {
            if (IsTerminal)
                return;

            try
            {
                var requested = cancelRequest;

                if (requested != null)
                {
                    Cancel(requested);
                    return;
                }

                switch (state)
                {
                    case TymState.Pending:
                        Plan(now);
                        break;
                    case TymState.Countdown:
                        Countdown(now);
                        break;
                    case TymState.Running:
                        Running(now);
                        break;
                }
            }
            catch (Exception ex)
            {
                log.Error($"[TYM] contest {ContestId} tick threw in {state}; cancelling", ex);
                Cancel("internal error");
            }
        }

        /// <summary>Cancels from any state: cleans up, removes the zone, grants nothing. Idempotent.</summary>
        public void Cancel(string why) => CancelWith(why, "Test Your Might has been called off.");

        /// <summary>Cancel with the one local line the players hear. The line is said only if the contest had been announced.</summary>
        private void CancelWith(string why, string publicLine)
        {
            if (IsTerminal)
                return;

            var announce = state == TymState.Countdown || state == TymState.Running || state == TymState.Resolving;

            CancelReason = why;
            log.Info($"[TYM] contest {ContestId} cancelled in {state}: {why}");

            Close(TymState.Cancelled);

            if (announce)
                Say(publicLine);
        }

        // ---- Pending -------------------------------------------------------------------------------------------------------

        private void Plan(double now)
        {
            if (!world.AnchorLoaded(ContestId, h.Anchor))
            {
                Quiet("the anchor landblock is not loaded");
                return;
            }

            var remaining = kinds.ToList();
            var lastFailure = "no challenge is available";
            var expected = ExpectedContestants();

            while (remaining.Count > 0)
            {
                var index = pick(remaining.ToArray());

                if (index < 0 || index >= remaining.Count)
                    index = 0;

                var kind = remaining[index];
                remaining.RemoveAt(index);

                var candidate = create(kind);

                if (candidate == null)
                {
                    lastFailure = $"{kind} has no implementation";
                    continue;
                }

                var planCtx = new TymContext(ContestId, kind, h.Anchor, h.Radius, t) { ExpectedContestants = expected };
                string failure;
                bool planned;

                try
                {
                    planned = candidate.TryPlan(world, planCtx, out failure);
                }
                catch (Exception ex)
                {
                    log.Error($"[TYM] contest {ContestId} {kind} TryPlan threw", ex);
                    planned = false;
                    failure = "its layout check threw";
                }

                if (!planned)
                {
                    lastFailure = $"{kind}: {failure}";
                    log.Info($"[TYM] contest {ContestId} {kind} layout failed ({failure}); out of the draw");
                    continue;
                }

                challenge = candidate;
                ctx = planCtx;
                Kind = kind;
                break;
            }

            if (challenge == null)
            {
                // Quiet for an event hand-off (nobody asked for a contest); an admin did, so the admin hears why.
                if (admin)
                    Say($"Test Your Might cannot be placed here ({lastFailure}).");

                Quiet(lastFailure);
                return;
            }

            StartCountdown(now);
        }

        /// <summary>
        /// The best contestant estimate before the countdown, for layouts that scale with the field (Defense's circle): the hand-off's qualifiers
        /// (an admin run: everyone in range) who are, right now, online in the anchor's instance and within the event radius. That is the
        /// <see cref="Admit"/> presence filter applied early; the roster gates (one per account or household) are not, so it can overcount a
        /// multiboxer, and a qualifier who is still travelling is missed. Both errors are small beside the 30 s the circle is planned ahead.
        /// </summary>
        private int ExpectedContestants()
        {
            var guids = admin
                ? world.PlayersNear(h.Anchor, h.Radius)
                : (h.Qualifiers ?? Array.Empty<TymQualifier>()).Select(q => q.Guid);

            var count = 0;

            foreach (var guid in guids.Distinct())
            {
                var loc = world.LocationOf(guid);

                if (loc != null && loc.Instance == h.Anchor.Instance && loc.Distance2D(h.Anchor) <= h.Radius)
                    count++;
            }

            return count;
        }

        private void Quiet(string why)
        {
            CancelReason = why;
            log.Info($"[TYM] contest {ContestId} cancelled quietly in Pending: {why}");
            Close(TymState.Cancelled);
        }

        // ---- Countdown -----------------------------------------------------------------------------------------------------

        private void StartCountdown(double now)
        {
            state = TymState.Countdown;
            countdownEnd = now + t.CountdownSeconds;

            world.Bind(ContestId, h.Anchor, () => IsValid(ContestId));
            bound = true;

            var above = ZoneAbove(ctx.Kind, t);

            zone = ProtectedZoneRegistry.Register(h.Anchor, ZoneRadius(ctx.Kind, h.Radius, t), above, above > 0f ? (float)t.ZoneExtraRadius : 0f,
                DateTime.UtcNow.AddSeconds(ZoneExpirySeconds(ctx.Kind, t)));

            log.Info($"[TYM] contest {ContestId} {ctx.Kind} countdown {t.CountdownSeconds:0.#}s anchor={h.Anchor.ToLOCString()} radius={h.Radius:0.#} " +
                     $"zone={zone.Radius:0.#}/above {zone.Above:0.#} admin={admin} rewards={h.Rewards}");

            Say($"Test Your Might! {challenge.RuleLine}");
            AnnounceMarks(now);
        }

        private void Countdown(double now)
        {
            if (!world.AnchorLoaded(ContestId, h.Anchor))
            {
                Cancel("the anchor landblock unloaded");
                return;
            }

            if (now < countdownEnd)
            {
                AnnounceMarks(now);
                return;
            }

            var admitted = Admit();

            if (admitted.Count < minContestants)
            {
                CancelWith($"{admitted.Count} contestant(s), {minContestants} needed",
                    "Test Your Might is called off: too few qualified contenders at the anchor.");
                return;
            }

            ctx.Admit(admitted);
            ctx.StartedAt = now;
            hardCapAt = now + HardCapSeconds(ctx.Kind, t);

            state = TymState.Running;
            log.Info($"[TYM] contest {ContestId} {ctx.Kind} running with {admitted.Count} contestant(s): {string.Join(",", admitted.Select(g => $"0x{g:X8}"))}");

            Say("Test Your Might begins now!");
            challenge.Start(world, ctx);
        }

        /// <summary>
        /// Says the countdown mark that has come due: the smallest of those due this tick (a stalled tick skips the stale ones),
        /// and only marks inside the countdown (a 30 s mark on a 20 s countdown never fires).
        /// </summary>
        private void AnnounceMarks(double now)
        {
            var remaining = countdownEnd - now;
            var due = t.CountdownMarks.Where(m => m <= t.CountdownSeconds && remaining <= m && !marksAnnounced.Contains(m)).ToList();

            if (due.Count == 0)
                return;

            foreach (var m in due)
                marksAnnounced.Add(m);

            Say($"Test Your Might begins in {due.Min()} seconds.");
        }

        /// <summary>
        /// The contestants: qualifiers (or, for an admin, everyone in range) who are online, in the instance and within the radius,
        /// run through <see cref="TymRoster.Admit"/> with their LIVE session identity. The gates apply only when crates are at stake.
        /// </summary>
        private IReadOnlyList<uint> Admit()
        {
            IEnumerable<uint> guids;
            ISet<uint> qualifiers;

            if (admin)
            {
                qualifiers = null;
                guids = world.PlayersNear(h.Anchor, h.Radius);
            }
            else
            {
                var qualifierGuids = (h.Qualifiers ?? Array.Empty<TymQualifier>()).Select(q => q.Guid).ToList();
                qualifiers = new HashSet<uint>(qualifierGuids);
                guids = qualifierGuids;
            }

            var candidates = new List<TymCandidate>();

            foreach (var guid in guids)
            {
                var loc = world.LocationOf(guid);

                if (loc == null || loc.Instance != h.Anchor.Instance || loc.Distance2D(h.Anchor) > h.Radius)
                    continue;

                var candidate = world.CandidateOf(guid);

                if (candidate != null)
                    candidates.Add(candidate.Value);
            }

            var gates = h.Rewards ? world.RosterGates() : new TymGates(false, false, null);

            var admitted = TymRoster.Admit(candidates, qualifiers, gates.ExemptIps ?? new HashSet<string>(), gates.ByAccount, gates.ByIp, out var refused);

            foreach (var (guid, why) in refused)
            {
                log.Info($"[TYM] contest {ContestId} 0x{guid:X8} not admitted: {why}");
                world.Tell(guid, "Test Your Might: only one character per account or household may compete.");
            }

            return admitted;
        }

        // ---- Running -------------------------------------------------------------------------------------------------------

        private void Running(double now)
        {
            if (!world.AnchorLoaded(ContestId, h.Anchor))
            {
                Cancel("the anchor landblock unloaded");
                return;
            }

            UpdateLeavers(now);

            var result = challenge.Tick(world, ctx, now);

            if (result == TymTickResult.Finished)
                Resolve("finished");
            else if (now >= hardCapAt)
                Resolve("hard cap");
            else if (!ctx.AnyActive)
                Resolve("nobody left in the contest");
        }

        /// <summary>
        /// The leave rule every challenge shares: a contestant who is offline, in another instance, or farther than radius +
        /// zoneExtraRadius from the anchor (ground plane, so height on the Jump course never counts) for longer than
        /// leaveGraceSeconds has left, for good. Coming back inside the grace clears the clock.
        /// </summary>
        private void UpdateLeavers(double now)
        {
            var limit = h.Radius + t.ZoneExtraRadius;

            foreach (var guid in ctx.Contestants)
            {
                if (ctx.Left.Contains(guid))
                    continue;

                var away = true;

                if (world.IsOnline(guid))
                {
                    var loc = world.LocationOf(guid);
                    away = loc == null || loc.Instance != h.Anchor.Instance || loc.Distance2D(h.Anchor) > limit;
                }

                if (!away)
                {
                    awaySince.Remove(guid);
                    continue;
                }

                if (!awaySince.TryGetValue(guid, out var since))
                {
                    awaySince[guid] = now;
                    continue;
                }

                if (now - since > t.LeaveGraceSeconds)
                {
                    ctx.MarkLeft(guid);
                    log.Info($"[TYM] contest {ContestId} 0x{guid:X8} left the contest (away {now - since:0.#}s)");
                }
            }
        }

        // ---- Resolving -----------------------------------------------------------------------------------------------------

        private void Resolve(string why)
        {
            state = TymState.Resolving;
            log.Info($"[TYM] contest {ContestId} {ctx.Kind} resolving ({why})");

            IReadOnlyList<TymPlace> places;

            try
            {
                // Eligibility is part of the ranking, so a place passes DOWN to the next player instead of being dropped afterwards: online,
                // admitted, and (except Defense, where an eliminated or departed player's placing is already history) not having left.
                places = challenge.Rank(ctx, Eligible) ?? Array.Empty<TymPlace>();
            }
            catch (Exception ex)
            {
                log.Error($"[TYM] contest {ContestId} ranking threw; nothing is granted", ex);
                Cancel("ranking failed");
                return;
            }

            // Belt and braces for a ranker that ignored the predicate: only an eligible contestant can place, and the places are renumbered 1..n
            // so dropping the first never pays the second at the second's multiplier while no first-place crate goes out.
            places = places.Where(p => Eligible(p.Guid)).Take(2).Select((p, i) => new TymPlace(p.Guid, i + 1)).ToList();

            try
            {
                Announce(places);
            }
            catch (Exception ex)
            {
                // A failed announcement must not cost the winners their crates.
                log.Error($"[TYM] contest {ContestId} result announcement threw", ex);
            }

            if (h.Rewards)
            {
                foreach (var place in places)
                {
                    var multiplier = place.Place == 1 ? t.Reward.FirstMultiplier : t.Reward.SecondMultiplier;

                    try
                    {
                        world.GrantCrate(place.Guid, t.Reward.Profile, multiplier);
                    }
                    catch (Exception ex)
                    {
                        log.Error($"[TYM] contest {ContestId} crate for 0x{place.Guid:X8} threw", ex);
                    }
                }
            }

            Close(TymState.Done);
        }

        private bool Eligible(uint guid)
            => world.IsOnline(guid) && ctx.IsContestant(guid) && (ctx.Kind == TymChallengeKind.Defense || !ctx.Left.Contains(guid));

        private void Announce(IReadOnlyList<TymPlace> places)
        {
            if (places.Count == 0)
            {
                Say("Test Your Might ends with no winner.");
                return;
            }

            var lines = new List<string>();

            foreach (var place in places)
            {
                var name = world.NameOf(place.Guid);
                var ordinal = place.Place == 1 ? "first" : "second";
                lines.Add($"{name} takes {ordinal} place");
            }

            // One run-wide line and nothing else: a per-winner Tell and a local copy printed the same result two more times
            // for everyone standing in the zone (owner playtest 2026-12-10).
            var line = $"Test Your Might ({ctx.Kind}): {string.Join(", ", lines)}.";

            if (challenge.ResultNote is string note)
                line += " " + note;

            SafeGlobal(line);
        }

        // ---- close ---------------------------------------------------------------------------------------------------------

        /// <summary>
        /// The one terminal path. Marks the run closing FIRST (queued spawn work then does nothing), then cleans up the challenge
        /// and every contest object, then drops the zone; the zone removal and the final state are in finally blocks so a throwing
        /// cleanup cannot leave either behind.
        /// </summary>
        private void Close(TymState terminal)
        {
            closing = true;

            try
            {
                if (challenge != null && !cleaned)
                {
                    cleaned = true;

                    try
                    {
                        challenge.Cleanup(world, ctx);
                    }
                    catch (Exception ex)
                    {
                        log.Error($"[TYM] contest {ContestId} challenge cleanup threw", ex);
                    }
                }

                if (bound)
                {
                    try
                    {
                        world.DestroyAll(ContestId);
                    }
                    catch (Exception ex)
                    {
                        log.Error($"[TYM] contest {ContestId} DestroyAll threw", ex);
                    }
                }
            }
            finally
            {
                var z = zone;
                zone = null;

                try
                {
                    ProtectedZoneRegistry.Remove(z);
                }
                finally
                {
                    state = terminal;
                }
            }
        }

        private void Say(string line)
        {
            try
            {
                world.Local(h.Anchor, h.Radius + (float)t.ZoneExtraRadius, line);
            }
            catch (Exception ex)
            {
                log.Error($"[TYM] contest {ContestId} announcement threw", ex);
            }
        }

        private void SafeGlobal(string line)
        {
            try
            {
                world.Global(line);
            }
            catch (Exception ex)
            {
                log.Error($"[TYM] contest {ContestId} global announcement threw", ex);
            }
        }
    }
}
