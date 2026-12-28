using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Threading;

using ACE.Entity;
using ACE.Server.ThreadDungeons;
using ACE.Server.WorldObjects;

using log4net;

using Position = ACE.Entity.Position;

namespace ACE.Server.TestYourMight.Challenges
{
    /// <summary>
    /// The Test Your Might Jump challenge (design "Jump"): round 1 climbs from the ground at the anchor to a large Skyward Summit;
    /// everyone who reaches it goes on to a new course from that summit to a higher one (harder every round: longer jumps, smaller pads),
    /// until nobody tops a round, the next course cannot be planned or spawned, or <c>jump.maxRounds</c> rounds are complete. Height counts in the
    /// ranking: the highest pad each contestant stood on is kept per round (<see cref="RecordClimbs"/>). Round N+1's course
    /// is built over summit N, so a fall in it lands on summit N; a contestant who falls past it to the ground is out at once (see <see cref="RecordFalls"/>). Reaching a summit is detected on the tick
    /// (no bell). Fall damage is waived over the whole contest area by <see cref="JumpFallGuard"/>; deaths are protected by the
    /// contest's own cylinder zone (TymRun).
    ///
    /// Layout comes from <see cref="TymJumpLayout"/> (pure); this class adds the world: ground probing, the placement probes,
    /// the spawns, the per-round finish order, and the fall zone. All calls are on the world thread except the spawn callbacks,
    /// which run on the anchor landblock's queue and publish through Interlocked / volatile fields.
    /// </summary>
    public sealed class JumpChallenge : ITymChallenge
    {
        private static readonly ILog log = LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);

        /// <summary>
        /// The summit is detected inside its own edge, no more: only a point over the square counts. (The 0.6 m band the top-pad test
        /// allows would read a failed jump across the gap as a finish.)
        /// </summary>
        private const float SummitXyMargin = 0f;

        private sealed class Round
        {
            public int Number;
            public TymJumpRound Plan;
            public double Deadline;

            /// <summary>Latest the round may finish forming (all its objects entered) before the contest ends.</summary>
            public double FormDeadline;

            public bool Announced;
            public int Expected;

            /// <summary>Top face of the summit this round climbs from (round 2 on); null in round 1, where a fall to the ground is recoverable.</summary>
            public float? StartTop;

            /// <summary>Contestants who ended up on the ground in this round (round 2 on): out of the round, for good.</summary>
            public readonly List<uint> Fallen = new List<uint>();

            /// <summary>Objects that entered the world where intended (landblock thread writes, world thread reads).</summary>
            public int Entered;

            /// <summary>A pad or the summit entered somewhere else (beyond the placement tolerance), or a spawn was refused: the round cannot be complete.</summary>
            public volatile bool Broken;

            public readonly List<uint> Participants = new List<uint>();
            public readonly List<uint> FinishOrder = new List<uint>();

            /// <summary>The highest pad (course index) each contestant has stood on in this round, and when first. A later fall does not lower it. World thread.</summary>
            public readonly Dictionary<uint, (int Pad, double At)> Best = new Dictionary<uint, (int Pad, double At)>();
            public readonly object Gate = new object();
            public readonly List<WorldObject> Pads = new List<WorldObject>();
            public readonly List<WorldObject> SummitPanels = new List<WorldObject>();

            public bool Formed => Volatile.Read(ref Entered) == Expected;
        }

        private readonly List<Round> rounds = new List<Round>();
        private TymJumpRound planned;
        private JumpFallGuard.Zone zone;
        private bool ended;

        // ---- seams (tests replace them; production values are the defaults) ----

        /// <summary>The terrain at a landblock-local x, y for this anchor, or null where it is refused. Production: <see cref="TymGround.ProductionGround"/>.</summary>
        internal Func<Position, Func<float, float, float?>> GroundFor = TymGround.ProductionGround;

        /// <summary>
        /// Would this wcid, at this scale (ObjScale, 1 = the weenie's own size), enter (and land exactly) there? Null when clear. Production: the Jump
        /// encounter's own probe over an object built at that scale, so the probe walks the geometry that will spawn.
        /// </summary>
        internal Func<uint, Position, bool, float, string> Probe = (wcid, at, exact, scale) => JumpPlacementProbe.Probe(w =>
        {
            var wo = JumpEncounterType.CreateObject(w);

            if (wo != null)
                wo.ObjScale = scale;

            return wo;
        }, wcid, at, exact);

        /// <summary>Says why a later round could not be planned (the contest then ends with the results so far). Production: a warning in the server log; a test collects it.</summary>
        internal Action<string> PlanFailureLog = message => log.Warn(message);

        internal Func<int> SeedSource = () => Random.Shared.Next();
        internal Func<DateTime> UtcNow = () => DateTime.UtcNow;

        /// <summary>How far above the anchor the protected zone reaches. Production: <see cref="TymRun.ZoneAbove"/>; a test lowers it to make the height guard matter.</summary>
        internal Func<TymTuning, float> ZoneAboveFor = t => TymRun.ZoneAbove(TymChallengeKind.Jump, t);

        /// <summary>Destroys one spawned object (the landblock thread). A test replaces it so no world object is needed.</summary>
        internal Action<WorldObject> DestroyObject = wo =>
        {
            if (!wo.IsDestroyed)
                wo.Destroy();
        };

        public TymChallengeKind Kind => TymChallengeKind.Jump;

        public string RuleLine => "Jump: climb to the Skyward Summit; reach it to climb again, with longer jumps and smaller platforms each round. Height counts even if you miss it. After round 1, falling to the ground puts you out. Falls will not hurt you here.";

        public string ResultNote => "Height counts, even short of the summit.";

        // ---- plan ----

        public bool TryPlan(ITymWorld world, TymContext ctx, out string failure)
        {
            planned = null;
            var round = PlanRound(ctx, null, 1, out failure);

            if (round == null)
                return false;

            planned = round;
            return true;
        }

        /// <summary>
        /// Plans and probes one round: round 1 from the ground at the anchor (<paramref name="from"/> null), else from that summit.
        /// Every pad and summit stays on the anchor landblock and inside the contest's horizontal leave limit
        /// (<see cref="LeaveLimit"/>, less the Jump encounter's perimeter inset), the whole course stays inside the protected
        /// zone's height (<see cref="WithinZoneHeight"/>), and every object passes the placement probe. Enters nothing.
        /// </summary>
        private TymJumpRound PlanRound(TymContext ctx, Summit? from, int number, out string failure)
        {
            var t = ctx.Tuning;
            var anchor = ctx.Anchor;

            // Tuning validation already refuses this; a hand-built tuning still must not plan a summit the top-pad margin could blur into.
            if (t.Jump.PlatformGap <= JumpEncounterType.TopPadXyMargin)
            {
                failure = $"jump.platformGap {t.Jump.PlatformGap.ToString(CultureInfo.InvariantCulture)} must exceed {JumpEncounterType.TopPadXyMargin.ToString(CultureInfo.InvariantCulture)}";
                return null;
            }

            var config = new JumpConfig { PlatformWcid = t.Jump.PadWcid };
            var landblock = (ushort)(anchor.Cell >> 16);
            var centreGx = OutdoorSiteGeometry.ToGlobalX(landblock, anchor.PositionX);
            var centreGy = OutdoorSiteGeometry.ToGlobalY(landblock, anchor.PositionY);
            var limit = LeaveLimit(ctx);

            Func<float, float, bool> allowed = (x, y) => JumpEncounterType.Allowed(landblock, x, y, centreGx, centreGy, limit);

            var round = TymJumpLayout.Plan(config, ProgressionOf(t), number, SeedSource(), t.Jump.LayoutAttempts, new Vector3(anchor.PositionX, anchor.PositionY, anchor.PositionZ), from,
                (float)t.Jump.PlatformHalf, (float)t.Jump.PlatformGap, GroundFor(anchor), allowed, out failure);

            if (round == null)
                return null;

            if (!WithinZoneHeight(round, anchor.PositionZ, ZoneAboveFor(t), (float)t.ZoneExtraRadius))
            {
                failure = "the course would leave the protected zone's height";
                return null;
            }

            for (var i = 0; i < round.Course.Pads.Count; i++)
            {
                var pad = round.Course.Pads[i];
                var at = TymGround.At(anchor, pad.X, pad.Y, pad.Bottom);
                var why = Probe(t.Jump.PadWcid, at, true, round.PadScale);

                if (why != null)
                {
                    failure = $"pad {(i + 1).ToString(CultureInfo.InvariantCulture)} at {at.ToLOCString()} ({why})";
                    return null;
                }
            }

            foreach (var (x, y) in TymJumpLayout.Panels(round.Summit))
            {
                var summitAt = TymGround.At(anchor, x, y, round.Summit.Top);
                var summitWhy = Probe(t.Jump.SummitPanelWcid, summitAt, true, TymJumpLayout.PanelScale(round.Summit.Half));

                if (summitWhy != null)
                {
                    failure = $"the summit panel at {summitAt.ToLOCString()} ({summitWhy})";
                    return null;
                }
            }

            failure = null;
            return round;
        }

        /// <summary>The tuning's difficulty ramp and summit margin, as the pure layout takes them.</summary>
        internal static JumpProgression ProgressionOf(TymTuning t) => new JumpProgression((float)t.Jump.GapStepPerRound, (float)t.Jump.RiseStepPerRound,
            (float)t.Jump.PadScaleStepPerRound, (float)t.Jump.PadScaleMin, (float)t.Jump.SummitMargin);

        /// <summary>The contest's horizontal leave limit: the event radius plus the tuned zone extra (TymRun.ZoneRadius), on the ground plane.</summary>
        internal static float LeaveLimit(TymContext ctx) => TymRun.ZoneRadius(TymChallengeKind.Jump, ctx.Radius, ctx.Tuning);

        /// <summary>
        /// Pure: does the whole round sit inside the protected zone's cylinder, measured from the anchor's z? Above is
        /// <see cref="TymRun.ZoneAbove"/>; below is the tuned zoneExtraRadius (what TymRun registers).
        /// </summary>
        internal static bool WithinZoneHeight(TymJumpRound round, float anchorZ, TymTuning t)
            => WithinZoneHeight(round, anchorZ, TymRun.ZoneAbove(TymChallengeKind.Jump, t), (float)t.ZoneExtraRadius);

        internal static bool WithinZoneHeight(TymJumpRound round, float anchorZ, float above, float below)
        {
            return round.Summit.Top - anchorZ <= above
                && round.Course.Pads.All(p => p.Top - anchorZ <= above && p.Bottom - anchorZ >= -below);
        }



        // ---- start ----

        public void Start(ITymWorld world, TymContext ctx)
        {
            if (planned == null)
            {
                ended = true;
                SayCourseLost(world, ctx, null);
                return;
            }

            var anchor = ctx.Anchor;
            var landblock = (ushort)(anchor.Cell >> 16);

            // One zone for the whole contest, over the leave limit: every pad and summit of every round is inside it.
            zone = JumpFallGuard.Open(anchor.Instance, OutdoorSiteGeometry.ToGlobalX(landblock, anchor.PositionX), OutdoorSiteGeometry.ToGlobalY(landblock, anchor.PositionY),
                LeaveLimit(ctx), UtcNow());

            var round = new Round { Number = 1, Plan = planned, StartTop = null };
            round.Participants.AddRange(ctx.Contestants.Where(ctx.IsActiveContestant));
            rounds.Add(round);

            BeginRound(world, ctx, round, world.Now);
        }

        /// <summary>Spawns the round's pads and summit panels and starts its clock. A refused spawn marks the round broken.</summary>
        private void BeginRound(ITymWorld world, TymContext ctx, Round round, double now)
        {
            var t = ctx.Tuning;
            var anchor = ctx.Anchor;
            var plan = round.Plan;

            round.Deadline = now + t.Jump.RoundSeconds;
            round.FormDeadline = now + t.Jump.RoundFormSeconds;
            var panels = TymJumpLayout.Panels(plan.Summit);
            round.Expected = plan.Course.Pads.Count + panels.Count;
            var padScale = plan.PadScale;

            foreach (var pad in plan.Course.Pads)
            {
                var at = TymGround.At(anchor, pad.X, pad.Y, pad.Bottom);

                if (!world.Spawn(ctx.ContestId, t.Jump.PadWcid, at, wo => wo.ObjScale = padScale, wo => Entered(round, wo, at, false)))
                    round.Broken = true;
            }

            var panelScale = TymJumpLayout.PanelScale(plan.Summit.Half);

            foreach (var (x, y) in panels)
            {
                // A panel's origin is its top face, so it goes in at the summit's top (a pad's is its underside).
                var panelAt = TymGround.At(anchor, x, y, plan.Summit.Top);

                if (!world.Spawn(ctx.ContestId, t.Jump.SummitPanelWcid, panelAt, wo => wo.ObjScale = panelScale, wo => Entered(round, wo, panelAt, true)))
                    round.Broken = true;
            }
        }

        /// <summary>Said once the round's whole course exists, so nobody is told to climb a course that is not there.</summary>
        private static void Announce(ITymWorld world, TymContext ctx, Round round)
        {
            if (round.Announced)
                return;

            round.Announced = true;
            world.Local(ctx.Anchor, LeaveLimit(ctx),
                $"Jump round {round.Number.ToString(CultureInfo.InvariantCulture)}: climb to the Skyward Summit within {TymText.Seconds(ctx.Tuning.Jump.RoundSeconds)} seconds."
                + (round.StartTop.HasValue ? " Fall to the ground and you are out." : ""));
        }

        /// <summary>Landblock thread, after a successful EnterWorld: did the object land where intended (the Jump encounter's check)?</summary>
        private static void Entered(Round round, WorldObject wo, Position intended, bool summit)
        {
            if (!LandedAt(wo, intended))
            {
                round.Broken = true;
                return;
            }

            lock (round.Gate)
            {
                if (summit)
                    round.SummitPanels.Add(wo);
                else
                    round.Pads.Add(wo);
            }

            Interlocked.Increment(ref round.Entered);
        }

        internal static bool LandedAt(WorldObject wo, Position intended)
        {
            var at = wo?.Location;

            return at != null && at.Instance == intended.Instance && at.LandblockId.Landblock == intended.LandblockId.Landblock
                && Vector3.Distance(at.Pos, intended.Pos) <= JumpEncounterType.PlacementTolerance;
        }

        // ---- tick ----

        public TymTickResult Tick(ITymWorld world, TymContext ctx, double now)
        {
            if (ended || rounds.Count == 0)
                return TymTickResult.Finished;

            var round = rounds[rounds.Count - 1];

            if (round.Broken)
                return CourseLost(world, ctx, round);

            if (round.Formed)
            {
                Announce(world, ctx, round);
                RecordFinishers(world, ctx, round);
                // before RecordFalls, so a pad stood on is kept for a contestant judged out on this same tick
                RecordClimbs(world, ctx, round);
                RecordFalls(world, ctx, round);
            }
            else if (now >= round.FormDeadline)
            {
                log.Warn($"[TYM] contest {ctx.ContestId} jump round {round.Number} did not finish forming within {ctx.Tuning.Jump.RoundFormSeconds:0.#} s ({Volatile.Read(ref round.Entered)}/{round.Expected} objects); ending with the results so far");
                return CourseLost(world, ctx, round);
            }

            var active = round.Participants.Where(ctx.IsActiveContestant).ToList();

            // Early advance: the round is over the moment every contestant still in it is ON its summit right now (topped and still standing there; a finisher
            // who has since left it is not settled, though the finish still counts for ranking) or, round 2 on, out on the ground. No waiting for the clock.
            var settled = active.Count == 0 || active.All(g => round.Fallen.Contains(g) || (round.FinishOrder.Contains(g) && IsOnRoundSummit(world, ctx, round, g)));
            var over = now >= round.Deadline || (round.Formed && settled);

            if (!over)
                return TymTickResult.Continue;

            // A round that never finished forming is not a round anyone could complete: the contest ends with what it has.
            if (!round.Formed)
                return CourseLost(world, ctx, round);

            var finishers = round.FinishOrder.Where(ctx.IsActiveContestant).ToList();

            if (finishers.Count == 0 || round.Number >= ctx.Tuning.Jump.MaxRounds)
                return End();

            var next = PlanRound(ctx, round.Plan.Summit, round.Number + 1, out var nextFailure);

            if (next == null)
            {
                // An ordinary end for the players, but never a silent one for the operator: a tuning that leaves no room for the next course ends here.
                PlanFailureLog($"[TYM] contest {ctx.ContestId} jump round {(round.Number + 1).ToString(CultureInfo.InvariantCulture)} could not be planned, so the contest ends after round {round.Number.ToString(CultureInfo.InvariantCulture)}: {nextFailure}");
                return End();
            }

            Advance(world, ctx, round, next, finishers, now);
            return TymTickResult.Continue;
        }

        private TymTickResult End()
        {
            ended = true;
            return TymTickResult.Finished;
        }

        /// <summary>A round that broke or never formed ends the contest, and says so: players are not left on a course that silently stopped.</summary>
        private TymTickResult CourseLost(ITymWorld world, TymContext ctx, Round round)
        {
            SayCourseLost(world, ctx, round);
            return End();
        }

        /// <summary>
        /// Round 1 (or no course at all): nothing was ever playable, so the contest is called off. A later round: the earlier rounds stand and the contest
        /// ends with them. Not said for the ordinary ends (nobody topped a round, the last round, no further course fits).
        /// </summary>
        private static void SayCourseLost(ITymWorld world, TymContext ctx, Round round)
        {
            var line = round == null || round.Number <= 1
                ? "Jump: the course could not be set up, so this contest is called off."
                : $"Jump: round {round.Number.ToString(CultureInfo.InvariantCulture)} could not be set up, so the contest ends with the results so far.";

            world.Local(ctx.Anchor, LeaveLimit(ctx), line);
        }

        /// <summary>Is the contestant standing on this round's summit right now (on the anchor's landblock and instance, over the square, in the height band)?</summary>
        private static bool IsOnRoundSummit(ITymWorld world, TymContext ctx, Round round, uint guid)
        {
            var at = world.LocationOf(guid);

            return at != null && LiveTymWorld.OnAnchorBlock(ctx.Anchor, at)
                && TymJumpLayout.IsOnSummit(round.Plan.Summit, SummitXyMargin, JumpEncounterType.TopPadBelow, JumpEncounterType.TopPadAbove,
                    at.PositionX, at.PositionY, at.PositionZ);
        }

        /// <summary>Appends each active participant now on the summit to the round's finish order, in admit order within one tick.</summary>
        private static void RecordFinishers(ITymWorld world, TymContext ctx, Round round)
        {
            foreach (var guid in round.Participants)
            {
                if (!ctx.IsActiveContestant(guid) || round.FinishOrder.Contains(guid) || round.Fallen.Contains(guid))
                    continue;

                if (!IsOnRoundSummit(world, ctx, round, guid))
                    continue;

                round.FinishOrder.Add(guid);
                world.Tell(guid, $"You reached the top of round {round.Number.ToString(CultureInfo.InvariantCulture)}.");
            }
        }

        /// <summary>
        /// Keeps the highest pad each contestant still climbing has stood on. Read from the last position their client reported
        /// while on the ground (<see cref="ITymWorld.StoodOf"/>), never from where they are now, so the top of a jump arc
        /// counts for nothing. The time kept is the report's own, so two arrivals inside one tick still order by who was first.
        /// </summary>
        private static void RecordClimbs(ITymWorld world, TymContext ctx, Round round)
        {
            var padHalf = JumpCourse.PadHalf * round.Plan.PadScale;

            foreach (var guid in round.Participants)
            {
                if (!ctx.IsActiveContestant(guid) || round.FinishOrder.Contains(guid) || round.Fallen.Contains(guid))
                    continue;

                var stood = world.StoodOf(guid);
                var at = stood?.Position;

                if (at == null || !LiveTymWorld.OnAnchorBlock(ctx.Anchor, at))
                    continue;

                var pad = TymJumpLayout.PadStoodOn(round.Plan.Course, padHalf, at.PositionX, at.PositionY, at.PositionZ);

                if (pad >= 0 && (!round.Best.TryGetValue(guid, out var best) || pad > best.Pad))
                    round.Best[guid] = (pad, stood.At);
            }
        }

        /// <summary>
        /// Round 2 on: puts a contestant who has not topped the round and is on the ground out of it. "On the ground" is: at least
        /// <c>jump.groundFallBelow</c> (2 m) under the TOP FACE of the summit this round climbs from. The round's whole course floats over that summit and the
        /// summit's slab is solid, so no body that is on or above it, or falling onto it, is ever that far below its top; only a fall past the edge takes one
        /// there. The test is on height alone, not on the xy footprint, so a body that fell off the edge is out the moment it has dropped 2 m, not when it lands.
        /// A body mid-air above the summit is never out. The rule ASSUMES the terrain beside the summit stays more than
        /// <c>groundFallBelow</c> under the summit's top face: summit 1's top is at least 16 m over the round-1 ground (8 pads, 2 m or more each), so only a cliff
        /// or building within a few metres of the summit that rises to within 2 m of its top would let a body step off onto "ground" the rule never judges. The
        /// summit placement samples nine points of the terrain under it, not the terrain around it; the contest still ends on the clock in that case. Round 1 has no start summit: a fall there is recoverable and not tested. Offline and off-landblock
        /// bodies are not judged (the contest's own leave rule handles them).
        /// </summary>
        private static void RecordFalls(ITymWorld world, TymContext ctx, Round round)
        {
            if (!round.StartTop.HasValue)
                return;

            var limit = round.StartTop.Value - (float)ctx.Tuning.Jump.GroundFallBelow;

            foreach (var guid in round.Participants)
            {
                if (!ctx.IsActiveContestant(guid) || round.FinishOrder.Contains(guid) || round.Fallen.Contains(guid))
                    continue;

                var at = world.LocationOf(guid);

                if (at == null || !LiveTymWorld.OnAnchorBlock(ctx.Anchor, at) || !(at.PositionZ < limit))
                    continue;

                round.Fallen.Add(guid);
                world.Tell(guid, $"You fell to the ground in round {round.Number.ToString(CultureInfo.InvariantCulture)}, so you are out of the climb.");
            }
        }

        /// <summary>
        /// Round N is complete: everyone who did not top it is out, its pads and the summit before it are removed (its own summit stays as
        /// the next round's start), and the next round is spawned.
        /// </summary>
        private void Advance(ITymWorld world, TymContext ctx, Round done, TymJumpRound nextPlan, List<uint> finishers, double now)
        {
            foreach (var guid in done.Participants)
                if (!finishers.Contains(guid))
                    ctx.Eliminate(guid);

            List<WorldObject> remove;

            lock (done.Gate)
                remove = done.Pads.ToList();

            if (rounds.Count >= 2)
            {
                var before = rounds[rounds.Count - 2];

                lock (before.Gate)
                    remove.AddRange(before.SummitPanels);
            }

            if (remove.Count > 0)
            {
                world.OnAnchorQueue(ctx.ContestId, () =>
                {
                    foreach (var wo in remove)
                    {
                        try
                        {
                            DestroyObject(wo);
                        }
                        catch
                        {
                            // DestroyAll at cleanup is the backstop; one stuck object must not leave the rest of the course up.
                        }
                    }
                });
            }

            var next = new Round { Number = done.Number + 1, Plan = nextPlan, StartTop = done.Plan.Summit.Top };
            // Admit order, not finish order, so a same-tick finish in the next round is broken the way every ranker breaks it.
            next.Participants.AddRange(ctx.Contestants.Where(finishers.Contains));
            rounds.Add(next);

            BeginRound(world, ctx, next, now);
        }

        // ---- rank and cleanup ----

        public IReadOnlyList<TymPlace> Rank(TymContext ctx, Func<uint, bool> online)
            => TymRanking.RankJump(rounds.Select(r => new JumpRound(r.Number, r.FinishOrder.ToList(),
                r.Best.Select(b => new JumpClimb(b.Key, b.Value.Pad, b.Value.At, ctx.AdmitOrder(b.Key))).ToList())).ToList(), online);

        /// <summary>
        /// How long the fall zone stays open after the contest: the free-fall time from <paramref name="heightMetres"/> plus the fixed
        /// grace as margin (landblock queue, landing report), never less than the fixed grace. A 144 m summit takes about 5.4 s to
        /// fall from, longer than the fixed 5 s. Pure.
        /// </summary>
        internal static double FallGraceSeconds(double heightMetres)
            => Math.Max(JumpFallGuard.GraceSeconds, Math.Sqrt(2.0 * Math.Max(0.0, heightMetres) / JumpCourse.Gravity) + JumpFallGuard.GraceSeconds);

        public void Cleanup(ITymWorld world, TymContext ctx)
        {
            ended = true;

            // Every exit path (cancel, stop, shutdown, resolve) lands here: the fall zone is closed (it then lapses after its grace). The
            // finishers stand on the highest summit and the DestroyAll below removes it, so the grace must outlast the fall from there.
            var height = rounds.Count == 0 ? 0f : rounds.Max(r => r.Plan.Summit.Top) - ctx.Anchor.PositionZ;
            JumpFallGuard.Close(Interlocked.Exchange(ref zone, null), UtcNow(), FallGraceSeconds(height));

            world.DestroyAll(ctx.ContestId);
        }
    }
}
