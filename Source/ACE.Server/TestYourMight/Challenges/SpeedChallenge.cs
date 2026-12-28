using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Threading;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Server.ThreadDungeons;
using ACE.Server.WorldEvents;
using ACE.Server.WorldObjects;

using log4net;

using Position = ACE.Entity.Position;

namespace ACE.Server.TestYourMight.Challenges
{
    /// <summary>
    /// Test Your Might: Speed. Numbered circles of ring wisps (one marker at each centre) are set out on the ground around the anchor;
    /// each contestant must pass through them in order, Circle 1 first. The first to pass them all wins and the run ends when the
    /// second does, or at the cap, when the contestants are ranked by circles passed (<see cref="TymRanking.RankSpeed"/>).
    ///
    /// Geometry is <see cref="TymSpeedLayout"/> (pure): <c>PlaceCircles</c> for the centres, <c>RingSamples</c> for the wisp points and the
    /// swept <c>Passed</c> for detection. Detection is per tick on the segment from the contestant's last position to this one, so a fast
    /// runner cannot step over a circle between ticks; a jump of more than <c>speed.teleportResetMetres</c> in one tick (a recall, a portal)
    /// starts a fresh segment so a sweep never spans a teleport. One segment can pass several circles, but only in order along the segment.
    ///
    /// A contest that cannot be set up (a spawn refused, or a marker not in the world within <c>speed.markerEntrySeconds</c> of Start) is
    /// called off: the run ends with no winner and no rewards, never half-built and never silently running to the cap.
    ///
    /// All world access goes through <see cref="ITymWorld"/>. The live reads are the three seams below, which a test replaces. World thread
    /// for Plan/Start/Tick/Rank/Cleanup; the spawn callbacks run on the anchor landblock's queue and publish through Interlocked.
    /// </summary>
    public sealed class SpeedChallenge : ITymChallenge
    {
        private static readonly ILog log = LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);

        /// <summary>One contestant's progress (world thread only).</summary>
        private sealed class Runner
        {
            public int Passed;
            public double LastPassAt;
            public bool HasPrev;
            public Vector2 Prev;

            /// <summary>The circle index (0-based, = Passed at the time) last highlighted for this runner, or -1 for none yet.</summary>
            public int HighlightedFor = -1;
            public double NextHighlightAt;
        }

        // ---- seams (tests replace them; the defaults are the production behaviour) ----

        /// <summary>The terrain at a landblock-local x, y for this anchor, or null where it is refused. Production: <see cref="TymGround.ProductionGround"/>.</summary>
        internal Func<Position, Func<float, float, float?>> GroundFor = TymGround.ProductionGround;

        /// <summary>Would this wcid enter at this position? Null when clear, otherwise why not. Production: the Jump encounter's own probe (enters nothing).</summary>
        internal Func<uint, Position, string> Probe = (wcid, at) => JumpEncounterType.ProbePlacement(wcid, at, false);

        /// <summary>The random source for the circle placement. Tests seed it.</summary>
        internal Random Rng = new Random();

        // ---- Plan output ----

        private List<Vector2> circles = new List<Vector2>();
        private List<Position> circlePositions = new List<Position>();
        private List<List<Position>> wispPositions = new List<List<Position>>();

        // ---- Run state ----

        /// <summary>
        /// The guid of each circle's marker once it has entered the world (0 until then). Written on the landblock thread in the spawn's
        /// after-enter callback and read on the world thread, so every access is Volatile.
        /// </summary>
        private uint[] markerGuids = Array.Empty<uint>();

        /// <summary>The highlight script from the tuning, or Invalid when it is off ("none", or highlightSeconds 0). Set by Start.</summary>
        private PlayScript highlight = PlayScript.Invalid;

        /// <summary>1 once the "effect not in the marker's table" warning has been logged for this run (also read by tests).</summary>
        private int unlistedEffectWarned;

        /// <summary>True when Start's spawn callback found the chosen highlight is in neither the marker's table nor the creature table. For tests.</summary>
        internal bool WarnedUnlistedEffect => Volatile.Read(ref unlistedEffectWarned) != 0;

        private bool started;
        private bool broken;
        private double startAt;
        private int markersEntered;
        private bool formedSeen;
        private readonly Dictionary<uint, Runner> runners = new Dictionary<uint, Runner>();
        private readonly List<uint> finishers = new List<uint>();

        public TymChallengeKind Kind => TymChallengeKind.Speed;

        public string RuleLine => "Speed: run through the numbered circles in order, starting with Circle 1. The first to pass them all wins, and the run ends when the second one does.";

        /// <summary>The planned circle centres, landblock-local. For tests.</summary>
        internal IReadOnlyList<Vector2> Circles => circles;

        /// <summary>Contestants in the order they passed the last circle. For tests.</summary>
        internal IReadOnlyList<uint> Finishers => finishers;

        /// <summary>True when Start could not set the circles up (a spawn was refused): the run ends at the next tick with no result. For tests.</summary>
        internal bool Broken => broken;

        /// <summary>Circles a contestant has passed so far. For tests.</summary>
        internal int PassedBy(uint guid) => runners.TryGetValue(guid, out var r) ? r.Passed : 0;

        /// <summary>The marker's name as the client reads it.</summary>
        internal static string MarkerName(int index1Based) => $"Circle {index1Based.ToString(CultureInfo.InvariantCulture)}";

        // ---------------------------------------------------------------------------------------------------------------------
        // Plan
        // ---------------------------------------------------------------------------------------------------------------------

        public bool TryPlan(ITymWorld world, TymContext ctx, out string failure)
        {
            circles = new List<Vector2>();
            circlePositions = new List<Position>();
            wispPositions = new List<List<Position>>();

            var s = ctx.Tuning.Speed;
            var anchor = ctx.Anchor;

            if (anchor == null)
            {
                failure = "Speed has no anchor";
                return false;
            }

            if (s.Circles <= 0 || s.MarkerWcid == 0 || s.WispWcid == 0 || ctx.Radius <= 0)
            {
                failure = "Speed is not configured (circles, marker or wisp wcid, radius)";
                return false;
            }

            if (anchor.Indoors)
            {
                failure = "Speed needs open ground; the anchor is indoors";
                return false;
            }

            var landblock = (ushort)(anchor.Cell >> 16);
            var ground = GroundFor(anchor);

            // JumpEncounterType.Allowed with no perimeter: every circle sample stays inside the anchor's own landblock (0.5 m inset),
            // the one queue every contest object shares.
            Func<float, float, bool> allowed = (x, y) => JumpEncounterType.Allowed(landblock, x, y, null, 0, 0);

            // The preferred spacing first, then 2 m closer at a time down to the 6 m floor: a smaller site gets tighter circles rather than no contest.
            var placed = TymSpeedLayout.PlaceCirclesWithFallback(Rng, new Vector2(anchor.PositionX, anchor.PositionY), ctx.Radius, s.Circles, (float)s.MinSpacing,
                (float)s.CircleRadius, (float)s.MaxSlopeDeltaZ, ground, allowed, out var usedSpacing, out var why);

            if (why != null)
            {
                failure = $"Speed circles: {why}";
                return false;
            }

            log.Info($"[TYM] contest {ctx.ContestId} Speed circles placed at spacing {usedSpacing:0.#} m (preferred {s.MinSpacing:0.#} m, floor {TymSpeedLayout.MinSpacingFloor:0.#} m, radius {ctx.Radius:0.#} m)");

            var centres = new List<Vector2>(placed);
            var centrePositions = new List<Position>();
            var wisps = new List<List<Position>>();

            for (var i = 0; i < centres.Count; i++)
            {
                var c = centres[i];
                var z = ground(c.X, c.Y);

                if (!z.HasValue)
                {
                    failure = $"Circle {i + 1} has no ground at its centre";
                    return false;
                }

                var centrePosition = TymGround.At(anchor, c.X, c.Y, z.Value);
                var markerWhy = Probe(s.MarkerWcid, centrePosition);

                if (markerWhy != null || !LiveTymWorld.OnAnchorBlock(anchor, centrePosition))
                {
                    failure = $"the marker of Circle {i + 1} at {centrePosition.ToLOCString()} ({markerWhy ?? "off the anchor landblock"})";
                    return false;
                }

                var ring = new List<Position>();

                foreach (var sample in WispSamples(c, (float)s.CircleRadius, s.WispsPerCircle))
                {
                    var wz = ground(sample.X, sample.Y);

                    if (!wz.HasValue)
                    {
                        failure = $"a wisp of Circle {i + 1} has no ground at ({sample.X:0.#}, {sample.Y:0.#})";
                        return false;
                    }

                    var wispPosition = TymGround.At(anchor, sample.X, sample.Y, wz.Value);
                    var wispWhy = Probe(s.WispWcid, wispPosition);

                    if (wispWhy != null || !LiveTymWorld.OnAnchorBlock(anchor, wispPosition))
                    {
                        failure = $"a wisp of Circle {i + 1} at {wispPosition.ToLOCString()} ({wispWhy ?? "off the anchor landblock"})";
                        return false;
                    }

                    ring.Add(wispPosition);
                }

                centrePositions.Add(centrePosition);
                wisps.Add(ring);
            }

            circles = centres;
            circlePositions = centrePositions;
            wispPositions = wisps;
            failure = null;
            return true;
        }

        /// <summary>
        /// The ring points that get a wisp: <paramref name="wanted"/> of the <see cref="TymSpeedLayout.RingSamples"/> points, evenly spread.
        /// Never more than the samples (the layout probed exactly those points). Pure.
        /// </summary>
        internal static IReadOnlyList<Vector2> WispSamples(Vector2 centre, float radius, int wanted)
        {
            var all = TymSpeedLayout.RingSamples(centre, radius);
            var count = Math.Min(Math.Max(wanted, 0), all.Count);
            var picked = new List<Vector2>(count);

            for (var i = 0; i < count; i++)
                picked.Add(all[i * all.Count / count]);

            return picked;
        }



        // ---------------------------------------------------------------------------------------------------------------------
        // Start
        // ---------------------------------------------------------------------------------------------------------------------

        public void Start(ITymWorld world, TymContext ctx)
        {
            started = true;
            startAt = world.Now;
            markersEntered = 0;

            if (circles.Count == 0)
            {
                CallOff(world, ctx, "there is no layout");
                return;
            }

            var s = ctx.Tuning.Speed;

            formedSeen = false;
            markerGuids = new uint[circles.Count];
            highlight = PlayScript.Invalid;

            var effectName = s.HighlightSeconds > 0 ? s.HighlightEffect : null;

            if (effectName != null && WorldEventHooks.TryParseEffectName(effectName, out var parsed))
                highlight = parsed;

            var guids = markerGuids;
            var contestId = ctx.ContestId;
            unlistedEffectWarned = 0;

            for (var i = 0; i < circles.Count; i++)
            {
                var name = MarkerName(i + 1);
                var index = i;

                // The marker's runtime name is set before EnterWorld (beforeEnter), so the client reads "Circle N" when it appears. The
                // marker weenie has no effect table of its own, so it takes the stock creature one, which lists the highlight.
                if (!world.Spawn(ctx.ContestId, s.MarkerWcid, new Position(circlePositions[i]),
                    wo =>
                    {
                        wo.Name = name;

                        if (highlight != PlayScript.Invalid)
                        {
                            WorldEventEffectTables.EnsureCanPlay(wo, effectName, WorldEventEffectTables.CreatureTable);

                            // A valid PlayScript that neither the marker's own table nor the creature table lists passes validation and then
                            // shows nothing: say so once per contest instead of sending highlights nobody can see.
                            if (WorldEventEffectTables.TableLists(wo.PhysicsTableId, highlight) == false
                                && WorldEventEffectTables.TableLists(WorldEventEffectTables.CreatureTable, highlight) == false
                                && Interlocked.CompareExchange(ref unlistedEffectWarned, 1, 0) == 0)
                            {
                                log.Warn($"[TYM] contest {contestId} Speed highlight {effectName} is not in the marker's effect table 0x{wo.PhysicsTableId:X8}; the highlight will not show (set speed.highlightEffect to a listed script, or none)");
                            }
                        }
                    },
                    wo =>
                    {
                        // The guid is published BEFORE the count, so a tick that sees every marker in also sees every guid.
                        if (wo != null)
                            Volatile.Write(ref guids[index], wo.Guid.Full);

                        Interlocked.Increment(ref markersEntered);
                    }))
                {
                    CallOff(world, ctx, $"the marker of Circle {i + 1} was refused");
                    return;
                }

                foreach (var at in wispPositions[i])
                {
                    if (!world.Spawn(ctx.ContestId, s.WispWcid, new Position(at), null))
                    {
                        CallOff(world, ctx, $"a wisp of Circle {i + 1} was refused");
                        return;
                    }
                }
            }

            // Markers that entered while Start was still running (a test world) need no later reset: the readings below are fresh.
            formedSeen = Volatile.Read(ref markersEntered) >= circles.Count;

            foreach (var guid in ctx.Contestants)
            {
                if (!ctx.IsActiveContestant(guid))
                    continue;

                var runner = RunnerFor(guid);
                Observe(world, ctx, guid, runner, out _);
            }

            // Nobody is sent to a circle that is not there yet: when the markers are still on their way, the first tick that sees them in says it.
            if (formedSeen)
            {
                TellFirstCircle(world, ctx);

                foreach (var guid in ctx.Contestants)
                    if (ctx.IsActiveContestant(guid))
                        HighlightNext(world, ctx, guid, RunnerFor(guid), world.Now);
            }
        }

        /// <summary>The first instruction, to every contestant still in: sent once, when every marker is in the world.</summary>
        private void TellFirstCircle(ITymWorld world, TymContext ctx)
        {
            foreach (var guid in ctx.Contestants)
                if (ctx.IsActiveContestant(guid))
                    world.Tell(guid, NextLine(world, ctx, guid, 1));
        }

        /// <summary>The "head for Circle N of T" line for <paramref name="guid"/>, with the bearing from their current position when it is known and on the anchor's landblock.</summary>
        private string NextLine(ITymWorld world, TymContext ctx, uint guid, int next1Based, Vector2? from = null)
        {
            if (!from.HasValue)
            {
                var loc = world.LocationOf(guid);

                if (loc != null && LiveTymWorld.OnAnchorBlock(ctx.Anchor, loc))
                    from = new Vector2(loc.PositionX, loc.PositionY);
            }

            return TymSpeedLayout.NextLine(next1Based, circles.Count, from, circles[next1Based - 1]);
        }

        /// <summary>A circle could not be set up: nothing is half-built. The run ends at the next tick with no result, and Cleanup removes what was spawned.</summary>
        private void CallOff(ITymWorld world, TymContext ctx, string why)
        {
            broken = true;
            log.Warn($"[TYM] contest {ctx.ContestId} Speed called off: {why}");
            world.Local(ctx.Anchor, LeaveRadius(ctx), "Speed: the circles could not be set up here, so this contest is called off.");
        }

        private static float LeaveRadius(TymContext ctx) => TymRun.ZoneRadius(TymChallengeKind.Speed, ctx.Radius, ctx.Tuning);

        // ---------------------------------------------------------------------------------------------------------------------
        // Tick
        // ---------------------------------------------------------------------------------------------------------------------

        public TymTickResult Tick(ITymWorld world, TymContext ctx, double now)
        {
            if (!started || broken)
                return TymTickResult.Finished;

            var s = ctx.Tuning.Speed;

            var entered = Volatile.Read(ref markersEntered);

            // Nothing scores until every marker is in the world: a circle the contestants cannot see is not one they can be asked to pass.
            if (entered < circles.Count && now - startAt > s.MarkerEntrySeconds)
            {
                // Resolves as "no winner" (Rank is empty, so no rewards): the alternative is a run that sits idle until the cap.
                CallOff(world, ctx, $"only {entered} of {circles.Count} circle markers entered the world within {s.MarkerEntrySeconds:0.#} s");
                return TymTickResult.Finished;
            }

            if (entered >= circles.Count)
            {
                // The markers just came into the world: whatever a contestant did before that (the wait between Start and the spawn landing)
                // must not be swept as a segment through circles they could not see.
                if (!formedSeen)
                {
                    formedSeen = true;

                    foreach (var r in runners.Values)
                        r.HasPrev = false;

                    TellFirstCircle(world, ctx);
                }

                foreach (var guid in ctx.Contestants)
                {
                    // Invariant 4: the gate comes first. A contestant who left or was put out stops scoring, and loses the swept segment.
                    if (!ctx.IsActiveContestant(guid))
                    {
                        if (runners.TryGetValue(guid, out var gone))
                            gone.HasPrev = false;

                        continue;
                    }

                    var runner = RunnerFor(guid);

                    if (runner.Passed >= circles.Count)
                        continue;

                    ScoreTick(world, ctx, guid, runner, now);
                    HighlightNext(world, ctx, guid, runner, now);
                }
            }

            if (finishers.Count >= 2)
                return TymTickResult.Finished;

            // Everyone who can still race has finished (or there is nobody): waiting for the cap would only stall the event.
            if (!ctx.Contestants.Any(g => ctx.IsActiveContestant(g) && PassedBy(g) < circles.Count))
                return TymTickResult.Finished;

            return now >= startAt + s.CapSeconds ? TymTickResult.Finished : TymTickResult.Continue;
        }

        private Runner RunnerFor(uint guid)
        {
            if (!runners.TryGetValue(guid, out var r))
                runners[guid] = r = new Runner();

            return r;
        }

        /// <summary>
        /// Reads where the contestant is now and the segment since their last reading. The contestant must be online, in the anchor's instance and on
        /// its landblock (the circles are landblock-local); otherwise the previous reading is dropped, so a swept segment never spans a gap.
        /// A jump larger than <c>speed.teleportResetMetres</c> also drops it: the new position is a point, not the end of a run.
        /// </summary>
        private bool Observe(ITymWorld world, TymContext ctx, uint guid, Runner runner, out (Vector2 from, Vector2 to) segment)
        {
            segment = default;

            var loc = world.LocationOf(guid);

            if (loc == null || !LiveTymWorld.OnAnchorBlock(ctx.Anchor, loc))
            {
                runner.HasPrev = false;
                return false;
            }

            var cur = new Vector2(loc.PositionX, loc.PositionY);
            var from = cur;

            if (runner.HasPrev && Vector2.Distance(runner.Prev, cur) <= ctx.Tuning.Speed.TeleportResetMetres)
                from = runner.Prev;

            runner.Prev = cur;
            runner.HasPrev = true;
            segment = (from, cur);
            return true;
        }

        private void ScoreTick(ITymWorld world, TymContext ctx, uint guid, Runner runner, double now)
        {
            if (!Observe(world, ctx, guid, runner, out var segment))
                return;

            var passRadius = (float)ctx.Tuning.Speed.PassRadius;
            var from = segment.from;
            var to = segment.to;
            var passedBefore = runner.Passed;

            // Only the NEXT circle can count, and when one segment passes it the rest of the segment (from the point nearest its centre) is
            // tried against the one after, so a fast runner gets both in order, while a segment that meets them in the other order gets one.
            while (runner.Passed < circles.Count && TymSpeedLayout.Passed(from, to, circles[runner.Passed], passRadius))
            {
                from = NearestOnSegment(from, to, circles[runner.Passed]);
                runner.Passed++;
                runner.LastPassAt = now;
            }

            if (runner.Passed == passedBefore)
                return;

            if (runner.Passed >= circles.Count)
            {
                finishers.Add(guid);
                world.Tell(guid, $"Speed: you passed Circle {circles.Count.ToString(CultureInfo.InvariantCulture)} of {circles.Count.ToString(CultureInfo.InvariantCulture)}. You finished number {finishers.Count.ToString(CultureInfo.InvariantCulture)}.");
                return;
            }

            world.Tell(guid, NextLine(world, ctx, guid, runner.Passed + 1, segment.to));
        }

        /// <summary>
        /// Shows <paramref name="guid"/>, and only them, which marker is theirs to run to next: sent when the circle becomes their next (the
        /// first tick the markers are in, and the moment they pass the one before) and again every <c>speed.highlightSeconds</c>. A marker whose
        /// guid is not known yet is retried next tick. Nothing is sent for a finished runner.
        /// </summary>
        private void HighlightNext(ITymWorld world, TymContext ctx, uint guid, Runner runner, double now)
        {
            if (highlight == PlayScript.Invalid || runner.Passed >= circles.Count || runner.Passed >= markerGuids.Length)
                return;

            if (runner.HighlightedFor == runner.Passed && now < runner.NextHighlightAt)
                return;

            var marker = Volatile.Read(ref markerGuids[runner.Passed]);

            if (marker == 0)
                return;

            world.PlayEffectFor(guid, marker, highlight);
            runner.HighlightedFor = runner.Passed;
            runner.NextHighlightAt = now + ctx.Tuning.Speed.HighlightSeconds;
        }

        /// <summary>The point of the segment prev-cur closest to <paramref name="centre"/>. Pure.</summary>
        internal static Vector2 NearestOnSegment(Vector2 prev, Vector2 cur, Vector2 centre)
        {
            var seg = cur - prev;
            var len2 = seg.LengthSquared();
            var t = len2 <= 1e-9f ? 0f : Math.Clamp(Vector2.Dot(centre - prev, seg) / len2, 0f, 1f);
            return prev + seg * t;
        }

        // ---------------------------------------------------------------------------------------------------------------------
        // Rank, Cleanup
        // ---------------------------------------------------------------------------------------------------------------------

        public IReadOnlyList<TymPlace> Rank(TymContext ctx, Func<uint, bool> online)
        {
            if (broken)
                return Array.Empty<TymPlace>();

            var scores = ctx.Contestants
                .Where(ctx.IsActiveContestant)
                .Select(g => runners.TryGetValue(g, out var r) ? new SpeedScore(g, r.Passed, r.LastPassAt, ctx.AdmitOrder(g)) : new SpeedScore(g, 0, 0, ctx.AdmitOrder(g)))
                .ToList();

            return TymRanking.RankSpeed(scores, online);
        }

        public void Cleanup(ITymWorld world, TymContext ctx) => world.DestroyAll(ctx.ContestId);
    }
}
