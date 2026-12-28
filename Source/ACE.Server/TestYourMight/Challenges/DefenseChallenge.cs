using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Server.Entity;
using ACE.Server.Managers;
using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.ThreadDungeons;
using ACE.Server.WorldEvents;
using ACE.Server.WorldEvents.Defs;
using ACE.Server.WorldObjects;

using log4net;

namespace ACE.Server.TestYourMight.Challenges
{
    /// <summary>What the Defense challenge reads about a contestant each tick: dead or alive, and current health.</summary>
    public readonly record struct DefenseVitals(bool Dead, double Health);

    /// <summary>
    /// Test Your Might: Defense. A ring of wisps marks a circle <c>centreOffset</c> metres from the anchor
    /// (the Weave Cache stands on the anchor, so the circle keeps clear of it, <see cref="TymCentre"/>); proving-ground enemies (the survival challenge's
    /// unkillable, ramping creatures) spawn inside it, a wave at the start and another every interval, scaled to the contestants. A
    /// contestant is out when they die or stay outside the circle past the grace (<see cref="TymDefenseRules.Step"/>); the last one
    /// standing wins and the last one out takes 2nd (<see cref="TymRanking.RankDefense"/>). At the cap, survivors rank by damage taken. Only a
    /// contestant who was inside the circle at least once after it formed can place: nobody takes a crate for standing still.
    ///
    /// A contest that cannot be set up (a wisp or a first-wave enemy refused, or the circle not in the world within <c>defense.formSeconds</c> of
    /// Start) is called off with no winner and no rewards. The enter-window clock starts only once the circle has formed. Every enemy is
    /// confined to the circle (a tether and a home radius, as the world event confines its boss) so none can chase a player out of the protected zone.
    ///
    /// All world access goes through <see cref="ITymWorld"/>; the only direct live reads are the two seams below (<see cref="ReadVitals"/>,
    /// <see cref="GroundZ"/>), which a test replaces. World thread for Plan/Start/Tick/Rank/Cleanup; spawn callbacks and the ramp run
    /// on the anchor landblock's queue.
    /// </summary>
    public sealed class DefenseChallenge : ITymChallenge
    {
        private static readonly ILog log = LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);

        /// <summary>How far past the circle's radius an enemy's tether reaches (the world event's boss tether is likewise wider than its arena).</summary>
        internal const double EnemyTetherMargin = 2.0;

        /// <summary>The wisp ring recipe (spacing, count bounds, probe height) is the world-event ring's own defaults.</summary>
        private static readonly ArenaDef RingDefaults = new ArenaDef();

        /// <summary>Seam: a contestant's live vitals, or null when they are not online. Tests replace it.</summary>
        internal Func<uint, DefenseVitals?> ReadVitals = LiveVitals;

        /// <summary>Seam: the ground height under a position (probe, else terrain), or null when neither works. Tests replace it.</summary>
        internal Func<Position, float?> GroundZ = Ground;

        /// <summary>
        /// Seam: would this wcid enter at this position? Null when clear, otherwise why not. Production: the Jump encounter's own probe (enters nothing).
        /// The bool is <c>mustLandExactly</c>: false lets the physics placement slide the body to free ground nearby and still call it clear (right for
        /// a wisp, which the world then enters wherever it lands); true refuses a point that is not itself free (what a respawn needs, because the
        /// player is teleported to the planned coordinates, not to wherever a slide would have put a body).
        /// </summary>
        internal Func<uint, Position, bool, string> Probe = (wcid, at, mustLandExactly) => JumpEncounterType.ProbePlacement(wcid, at, mustLandExactly);

        /// <summary>Seam: the random source for the ring rotation, enemy picks and enemy points. Tests seed it.</summary>
        internal Random Rng = new Random();

        // ---- Plan output ---------------------------------------------------------------------------------------------------
        private List<Position> ring = new List<Position>();
        private Position centre;
        private List<Position> respawnPoints = new List<Position>();

        /// <summary>
        /// The circle's radius for this contest: the tuned base grown for the expected contestants (<see cref="TymDefenseRules.EffectiveRadius"/>),
        /// stepped down when the grown circle did not fit. Every use of the circle's size (arena, ring, out rule, tether, respawn ring) reads
        /// this, never <c>defense.radius</c>. Set by TryPlan; 0 before a plan.
        /// </summary>
        private double radius;

        /// <summary>How many points the respawn ring is sampled at (every 30 degrees).</summary>
        internal const int RespawnPointCount = 12;

        /// <summary>
        /// What a dying contestant's death routing reads, published once at Start and dropped at Cleanup. Immutable, so the landblock thread
        /// that runs Player.Die reads it without a lock (see <see cref="RespawnFor"/>).
        /// </summary>
        private sealed class RespawnSnapshot
        {
            public HashSet<uint> Contestants;
            public Position[] Points;
            public Position Anchor;
            public float ZoneRadius;
            public float ZoneBand;
        }

        private volatile RespawnSnapshot respawnSnapshot;

        // ---- Run state (world thread) --------------------------------------------------------------------------------------
        private bool started;
        private bool broken;
        private bool formed;
        private double startAt;
        private double formedAt;
        private int firstWaveEnemies;
        private double nextWaveAt;
        private double lastTickAt;
        private int startContestants;
        private int tickSeq;
        private int enemiesRequested;
        private WorldEventArena arena;

        private readonly Dictionary<uint, double> outsideSince = new Dictionary<uint, double>();
        private readonly HashSet<uint> warnedOutside = new HashSet<uint>();
        private readonly List<DefenseOut> outs = new List<DefenseOut>();
        private readonly HashSet<uint> recorded = new HashSet<uint>();
        private readonly HashSet<uint> everInside = new HashSet<uint>();
        private readonly Dictionary<uint, double> lastHealth = new Dictionary<uint, double>();
        private readonly Dictionary<uint, double> damageTaken = new Dictionary<uint, double>();

        /// <summary>Ramp tiers queued so far (world thread only; each spawn callback captures its own copy).</summary>
        private int tier;

        // ---- Shared with the landblock thread (spawn callbacks add, the ramp reads) ----------------------------------------
        private int wispsEntered;
        private int enemiesEntered;
        private readonly object enemyGate = new object();
        private readonly List<Creature> enemies = new List<Creature>();

        public TymChallengeKind Kind => TymChallengeKind.Defense;

        public string RuleLine => "Defense: get inside the circle when it appears and stay there. Enemies pour in and grow stronger. Leave the circle or fall and you are out. Last one standing wins.";

        /// <summary>Enemies requested so far (spawn calls the world accepted). For tests.</summary>
        internal int EnemiesRequested => enemiesRequested;

        /// <summary>
        /// Contest enemies that count against <c>defense.maxEnemies</c> right now: every accepted spawn that has not entered the world yet, plus
        /// every entered enemy that is neither dead nor destroyed. A dead or destroyed enemy frees its slot. World thread; the enemy list is
        /// written on the landblock thread, so it is read under <see cref="enemyGate"/>. The entered counter is read BEFORE the list: a spawn
        /// callback adds to the list and only then bumps the counter, so an enemy entering between the two reads is counted twice (a slot too
        /// few for one wave), never missed (which could let a wave overshoot the cap).
        /// </summary>
        internal int LiveEnemies()
        {
            var pending = Math.Max(0, enemiesRequested - Volatile.Read(ref enemiesEntered));

            lock (enemyGate)
                return pending + enemies.Count(c => !c.IsDestroyed && !c.IsDead);
        }

        /// <summary>The ramp tiers queued so far. For tests.</summary>
        internal int Tier => tier;

        internal IReadOnlyList<Position> RingPositions => ring;

        /// <summary>The respawn points that survived planning (on the anchor landblock, on the ground, inside the protected zone, clear of obstructions). For tests.</summary>
        internal IReadOnlyList<Position> RespawnPoints => respawnPoints;

        /// <summary>The circle's centre: planned off the anchor, or the anchor itself when no offset point fit. Null before a plan. For tests.</summary>
        internal Position Centre => centre;

        /// <summary>The planned circle radius (the base grown for the expected contestants). 0 before a plan. For tests.</summary>
        internal double CircleRadius => radius;

        /// <summary>True once every ring wisp and first-wave enemy is in the world. For tests.</summary>
        internal bool Formed => formed;

        /// <summary>True when Start could not set the circle up: the run ends at the next tick with no result. For tests.</summary>
        internal bool Broken => broken;

        internal IReadOnlyList<DefenseOut> Outs => outs;

        // ---------------------------------------------------------------------------------------------------------------------
        // Plan
        // ---------------------------------------------------------------------------------------------------------------------

        public bool TryPlan(ITymWorld world, TymContext ctx, out string failure)
        {
            var d = ctx.Tuning.Defense;
            var anchor = ctx.Anchor;

            if (anchor == null)
            {
                failure = "Defense has no anchor";
                return false;
            }

            if (d.Radius <= 0 || d.EnemyWcids == null || d.EnemyWcids.Length == 0 || d.WispWcid == 0)
            {
                failure = "Defense is not configured (radius, wisp or enemy wcids)";
                return false;
            }

            if (anchor.Indoors)
            {
                failure = "Defense needs open ground; the anchor is indoors";
                return false;
            }

            string lastWhy = null;
            List<Position> planned = null;

            // The circle grows with the contestants expected (the run's estimate before the countdown). A grown circle must also leave the whole
            // circle, the enemies' tether and the respawn ring inside the protected zone (a death outside it costs vitae and items); the base circle
            // keeps the old behaviour (a respawn point outside the zone is dropped at planning, below).
            var zoneRadius = ZoneRadius(ctx);
            // The reach past the rim a grown circle must still fit in the zone: the respawn ring and its edge margin, and the enemy leash at its
            // floor (tether + 1, see TymDefenseRules.LeashRadius) with the same margin.
            var growReach = Math.Max(EnemyTetherMargin + LeashFloorMargin + ZoneEdgeMargin, d.RespawnRingOffset + ZoneEdgeMargin);

            // Never ask for more than the zone can ever cover from an offset centre: bounds the step-down loop whatever the tuning says.
            var zoneLimited = Math.Max(d.Radius, zoneRadius - Math.Abs(ctx.Tuning.CentreOffset) - growReach);
            var target = Math.Min(zoneLimited, TymDefenseRules.EffectiveRadius(d.Radius, d.RadiusPerContestant, d.MaxRadius, ctx.ExpectedContestants));
            var tryRadius = d.Radius;

            // The protected zone is a band of zoneExtraRadius above and below the anchor, so the circle and everything on it must sit inside that band
            // (less a body margin: a contestant who jumps at the edge must not leave it). Past it, a death in the circle loses its protection.
            var heightLimit = TymRun.HeightLimit(ctx.Tuning);

            // One centre candidate: the whole circle and every ring point on the anchor landblock and clear of obstructions. Enters nothing.
            Func<Position, Position> tryCentre = candidate =>
            {
                // The zone test needs only the horizontal distance, so it runs before the ground probe.
                if (tryRadius > d.Radius && !TymDefenseRules.ZoneCovers(zoneRadius, candidate.Distance2D(anchor), tryRadius, growReach))
                {
                    lastWhy = "the grown Defense circle would reach outside the protected zone";
                    return null;
                }

                var c = new Position(candidate);
                var cz = GroundZ(c);

                if (cz.HasValue)
                    c.PositionZ = cz.Value;

                if (Math.Abs(c.PositionZ - anchor.PositionZ) > heightLimit)
                {
                    lastWhy = "the Defense circle would sit outside the protected zone's height";
                    return null;
                }

                var circle = new WorldEventArena(c, (float)tryRadius, (float)tryRadius);

                // Every ring point and every enemy point is on the anchor landblock only if the whole circle is.
                if (circle.CrossesBlockEdge())
                {
                    lastWhy = "the Defense circle would cross the edge of the anchor landblock";
                    return null;
                }

                var points = new List<Position>();

                foreach (var nominal in circle.RingPoints(RingDefaults.RingSpacing, RingDefaults.RingMin, RingDefaults.RingMax, Rng))
                {
                    var p = new Position(nominal);
                    var z = GroundZ(p);

                    if (z.HasValue)
                        p.PositionZ = z.Value;

                    if (Math.Abs(p.PositionZ - anchor.PositionZ) > heightLimit)
                    {
                        lastWhy = "a Defense ring point would sit outside the protected zone's height";
                        return null;
                    }

                    points.Add(p);
                }

                if (!AllOnAnchorBlock(anchor, points))
                {
                    lastWhy = "a Defense ring point fell off the anchor landblock";
                    return null;
                }

                foreach (var p in points)
                {
                    var why = Probe(d.WispWcid, p, false);

                    if (why != null)
                    {
                        lastWhy = $"a Defense ring wisp at {p.ToLOCString()} ({why})";
                        return null;
                    }
                }

                planned = points;
                return c;
            };

            // The circle sits off the anchor, where the Weave Cache is: the first compass point whose whole ring fits. The anchor itself is the fallback.
            // Largest first, 1 m smaller each time, the base radius last: the circle fails only when even the base does not fit.
            Position chosen = null;

            foreach (var step in TymDefenseRules.RadiusSteps(d.Radius, target))
            {
                tryRadius = step;
                planned = null;
                // A grown circle takes only an offset centre: sitting it on the anchor would cover the Weave Cache, so a smaller offset circle is
                // better. The anchor fallback stays what it always was, the last resort of the base circle.
                chosen = TymCentre.Choose(anchor, ctx.Tuning.CentreOffset, tryCentre);

                if (chosen == null && step <= d.Radius)
                    chosen = tryCentre(new Position(anchor));

                if (chosen != null)
                    break;
            }

            if (chosen == null)
            {
                failure = lastWhy ?? "the Defense circle does not fit";
                return false;
            }

            radius = tryRadius;
            ring = planned;
            centre = chosen;
            respawnPoints = PlanRespawnPoints(ctx, anchor, chosen);

            log.Info($"[TYM] contest {ctx.ContestId} Defense circle radius {radius:0.##} m for {ctx.ExpectedContestants} expected contestant(s) " +
                     $"(base {d.Radius:0.##}, wanted {target:0.##}), {ring.Count} ring wisps, {respawnPoints.Count} respawn points");
            failure = null;
            return true;
        }

        /// <summary>
        /// The points a contestant who dies is sent to instead of their lifestone, chosen NOW (Pending, world thread, probes enter nothing) so
        /// the death path only picks among them. They sit on a ring of radius circle + <c>respawnRingOffset</c> around the circle's centre,
        /// outside the enemies' tether, and survive only when each is: on the anchor landblock and instance, on ground, inside the protected zone
        /// (the same cylinder the contest registers, less a body margin of height; a point outside it would cost a death its protection), and
        /// clear for a player-sized body AT THAT EXACT POINT. The clearance probe is <see cref="Probe"/> with mustLandExactly (JumpPlacementProbe:
        /// the physics placement a real spawn runs, which collides with the environment cells and with every object in the cells the body touches).
        /// Exactness matters: without it placement slides the body up to about 4 m to free ground and calls that clear, yet the player is teleported
        /// to the planned coordinates, not to where a slide would have put them. Contest objects spawned later (wisps, enemies) are all inside
        /// the circle, so the offset keeps the ring clear of them. None surviving is not a failure: deaths then take the normal lifestone path.
        /// </summary>
        private List<Position> PlanRespawnPoints(TymContext ctx, Position anchor, Position middle)
        {
            var d = ctx.Tuning.Defense;
            var ringRadius = radius + d.RespawnRingOffset;
            var zone = ZoneRadius(ctx) - ZoneEdgeMargin;
            var band = TymRun.HeightLimit(ctx.Tuning);
            var landblock = (ushort)(anchor.Cell >> 16);
            var kept = new List<Position>();
            var dropped = new List<string>();

            for (var i = 0; i < RespawnPointCount; i++)
            {
                var angle = 2.0 * Math.PI * i / RespawnPointCount;
                var x = (float)(middle.PositionX + ringRadius * Math.Cos(angle));
                var y = (float)(middle.PositionY + ringRadius * Math.Sin(angle));

                if (!JumpEncounterType.Allowed(landblock, x, y, null, 0, 0))
                {
                    dropped.Add($"#{i} off the landblock");
                    continue;
                }

                var p = TymGround.At(anchor, x, y, middle.PositionZ);

                if (!LiveTymWorld.OnAnchorBlock(anchor, p))
                {
                    dropped.Add($"#{i} off the anchor landblock");
                    continue;
                }

                var z = GroundZ(p);

                if (!z.HasValue)
                {
                    dropped.Add($"#{i} no ground");
                    continue;
                }

                p.PositionZ = z.Value;

                if (p.Distance2D(anchor) > zone || Math.Abs(p.PositionZ - anchor.PositionZ) > band)
                {
                    dropped.Add($"#{i} outside the protected zone");
                    continue;
                }

                var why = Probe(d.RespawnProbeWcid, p, true);

                if (why != null)
                {
                    dropped.Add($"#{i} {why}");
                    continue;
                }

                kept.Add(p);
            }

            if (kept.Count == 0)
                log.Warn($"[TYM] contest {ctx.ContestId} Defense has no clear respawn point, so a death goes to the lifestone: {string.Join("; ", dropped)}");
            else if (dropped.Count > 0)
                log.Info($"[TYM] contest {ctx.ContestId} Defense respawn points: {kept.Count} of {RespawnPointCount} clear; dropped {string.Join("; ", dropped)}");

            return kept;
        }

        /// <summary>A respawn point must sit this far inside the zone edge, so the arrival is never on the boundary.</summary>
        private const float ZoneEdgeMargin = 1.0f;

        /// <summary>The leash sits at least this far outside the tether (<see cref="TymDefenseRules.LeashRadius"/>).</summary>
        private const double LeashFloorMargin = 1.0;

        /// <summary>
        /// Where a contestant who just died in the zone respawns: the planned point nearest the death spot (first on a tie), or null when this is
        /// not a contestant of this contest, the contest is over, the death was outside the protected zone, or no point survived planning. Reads only
        /// the immutable snapshot and its arguments, so any thread may call it (the landblock thread of the dying player does, from Player.Die).
        /// </summary>
        internal Position RespawnFor(uint guid, Position death)
        {
            var s = respawnSnapshot;

            if (s == null || death == null || s.Points.Length == 0 || !s.Contestants.Contains(guid) || death.Instance != s.Anchor.Instance)
                return null;

            if (death.Distance2D(s.Anchor) > s.ZoneRadius || Math.Abs(death.PositionZ - s.Anchor.PositionZ) > s.ZoneBand)
                return null;

            Position best = null;
            var bestDistance = double.MaxValue;

            foreach (var point in s.Points)
            {
                var distance = death.Distance2D(point);

                if (distance < bestDistance)
                {
                    best = point;
                    bestDistance = distance;
                }
            }

            return best == null ? null : new Position(best);
        }

        /// <summary>True when every point is on the anchor's landblock and instance (the one queue every contest object shares).</summary>
        internal static bool AllOnAnchorBlock(Position anchor, IEnumerable<Position> points)
            => points.All(p => LiveTymWorld.OnAnchorBlock(anchor, p));

        // ---------------------------------------------------------------------------------------------------------------------
        // Start
        // ---------------------------------------------------------------------------------------------------------------------

        public void Start(ITymWorld world, TymContext ctx)
        {
            var d = ctx.Tuning.Defense;
            var middle = centre ?? ctx.Anchor;

            started = true;
            startAt = world.Now;
            lastTickAt = startAt;
            nextWaveAt = startAt + d.IntervalSeconds;
            arena = new WorldEventArena(middle, (float)radius, (float)radius);
            startContestants = ctx.Contestants.Count(ctx.IsActiveContestant);

            respawnSnapshot = respawnPoints.Count == 0 ? null : new RespawnSnapshot
            {
                Contestants = new HashSet<uint>(ctx.Contestants),
                Points = respawnPoints.Select(p => new Position(p)).ToArray(),
                Anchor = new Position(ctx.Anchor),
                ZoneRadius = ZoneRadius(ctx),
                ZoneBand = TymRun.ZoneAbove(TymChallengeKind.Defense, ctx.Tuning),
            };

            var refused = 0;

            foreach (var point in ring)
                if (!world.Spawn(ctx.ContestId, d.WispWcid, new Position(point), null, wo => Interlocked.Increment(ref wispsEntered)))
                    refused++;

            if (refused > 0)
            {
                CallOff(world, ctx, $"{refused} of {ring.Count} circle wisps were refused");
                return;
            }

            var wave = SpawnWave(world, ctx);
            firstWaveEnemies = wave.Accepted;

            if (wave.Refused > 0)
            {
                CallOff(world, ctx, $"{wave.Refused} of the first {wave.Accepted + wave.Refused} enemies were refused");
                return;
            }

            // Wisps and enemies that entered while Start was still running (a test world) form the circle now; otherwise a later tick does.
            TryForm(world, ctx, startAt);
        }

        /// <summary>The circle could not be set up: nothing is half-built. The run ends at the next tick with no result, and Cleanup removes what was spawned.</summary>
        private void CallOff(ITymWorld world, TymContext ctx, string why)
        {
            broken = true;
            log.Warn($"[TYM] contest {ctx.ContestId} Defense called off: {why}");
            world.Local(ctx.Anchor, ZoneRadius(ctx), "Defense: the circle could not be set up here, so this contest is called off.");
        }

        private static float ZoneRadius(TymContext ctx) => TymRun.ZoneRadius(TymChallengeKind.Defense, ctx.Radius, ctx.Tuning);

        /// <summary>
        /// The circle has formed once every wisp and every first-wave enemy is in the world (the landblock thread counts them). Then, and only
        /// then, the contestants are told, their health baseline is read, and the enter-window clock and wave schedule start. True when formed.
        /// </summary>
        private bool TryForm(ITymWorld world, TymContext ctx, double now)
        {
            if (formed)
                return true;

            if (Volatile.Read(ref wispsEntered) < ring.Count || Volatile.Read(ref enemiesEntered) < firstWaveEnemies)
                return false;

            var d = ctx.Tuning.Defense;

            formed = true;
            formedAt = now;
            nextWaveAt = now + d.IntervalSeconds;

            foreach (var guid in ctx.Contestants)
            {
                if (!ctx.IsActiveContestant(guid))
                    continue;

                var v = ReadVitals(guid);

                if (v.HasValue)
                    lastHealth[guid] = v.Value.Health;
            }

            world.Local(ctx.Anchor, ZoneRadius(ctx),
                $"Defense: step into the circle now. You have {TymText.Seconds(d.EnterSeconds)} seconds to be inside it; after that, dying or staying outside it too long puts you out.");

            return true;
        }

        // ---------------------------------------------------------------------------------------------------------------------
        // Tick
        // ---------------------------------------------------------------------------------------------------------------------

        public TymTickResult Tick(ITymWorld world, TymContext ctx, double now)
        {
            if (!started)
                return TymTickResult.Continue;

            if (broken)
                return TymTickResult.Finished;

            var d = ctx.Tuning.Defense;
            lastTickAt = now;

            if (!TryForm(world, ctx, now))
            {
                // Nothing scores until the circle exists: a circle the contestants cannot see is not one they can be asked to stand in.
                if (now - startAt <= d.FormSeconds)
                    return TymTickResult.Continue;

                CallOff(world, ctx, $"the circle did not form within {d.FormSeconds:0.##} s ({Volatile.Read(ref wispsEntered)}/{ring.Count} wisps, {Volatile.Read(ref enemiesEntered)}/{firstWaveEnemies} enemies)");
                return TymTickResult.Finished;
            }

            var middle = centre ?? ctx.Anchor;

            foreach (var guid in ctx.Contestants)
            {
                if (recorded.Contains(guid))
                    continue;

                // The run's leave rule (offline, another instance, far past the zone) got there first: a leaver is out, never re-admitted.
                if (ctx.Left.Contains(guid))
                {
                    RecordOut(world, ctx, guid, now, "left the contest");
                    continue;
                }

                // Invariant 4: only an active contestant can be scored. Eliminated elsewhere and never recorded is picked up by Rank.
                if (!ctx.IsActiveContestant(guid))
                    continue;

                var vitals = ReadVitals(guid);
                var loc = world.LocationOf(guid);

                // Offline: nothing to measure. The run's leave rule marks them left once its grace passes, and the branch above records it.
                if (!vitals.HasValue || loc == null)
                    continue;

                TrackDamage(guid, vitals.Value);

                var horiz = loc.Instance != ctx.Anchor.Instance ? double.PositiveInfinity : middle.Distance2D(loc);

                // Earned: standing inside the formed circle at least once. Read before the death check, so a contestant who died in it still counts.
                if (horiz <= radius)
                    everInside.Add(guid);

                if (vitals.Value.Dead)
                {
                    RecordOut(world, ctx, guid, now, "was defeated");
                    continue;
                }

                // The enter window: nobody can be put out for standing outside until enterSeconds after the circle formed (deaths above still count).
                if (now - formedAt < d.EnterSeconds)
                {
                    outsideSince.Remove(guid);
                    continue;
                }

                double? since = outsideSince.TryGetValue(guid, out var s) ? s : (double?)null;
                var step = TymDefenseRules.Step(since, horiz, (float)radius, now, d.OutsideGraceSeconds);

                if (step.OutsideSince.HasValue)
                    outsideSince[guid] = step.OutsideSince.Value;
                else
                    outsideSince.Remove(guid);

                if (step.Out)
                {
                    RecordOut(world, ctx, guid, now, "stayed outside the circle");
                    continue;
                }

                if (step.OutsideSince.HasValue)
                {
                    if (warnedOutside.Add(guid))
                        world.Tell(guid, "Defense: get back inside the circle!");
                }
                else
                {
                    warnedOutside.Remove(guid);
                }
            }

            var standing = ctx.Contestants.Count(ctx.IsActiveContestant);

            // A one-contestant contest (admin test) runs until they are out; otherwise the last one standing ends it.
            var finishAt = startContestants >= 2 ? 1 : 0;

            if (standing <= finishAt)
                return TymTickResult.Finished;

            if (now - startAt >= d.CapSeconds)
                return TymTickResult.Finished;

            if (d.IntervalSeconds > 0 && now >= nextWaveAt)
            {
                nextWaveAt += d.IntervalSeconds;   // no drift: the schedule stays on formedAt + n * interval
                RampEnemies(world, ctx);
                SpawnWave(world, ctx);
            }

            return TymTickResult.Continue;
        }

        /// <summary>
        /// Damage taken = the sum of health DROPS between consecutive ticks, i.e. net health deltas per tick. Healing between ticks is
        /// not subtracted back later, and damage that is healed inside one tick is never seen. It is only the cap tie-break (survivors
        /// ranked least damage first), not a combat statistic.
        /// </summary>
        private void TrackDamage(uint guid, DefenseVitals v)
        {
            if (lastHealth.TryGetValue(guid, out var prev) && v.Health < prev)
                damageTaken[guid] = (damageTaken.TryGetValue(guid, out var sum) ? sum : 0) + (prev - v.Health);

            lastHealth[guid] = v.Health;
        }

        /// <summary>Puts a contestant out at the tick's shared timestamp. TickSeq is the order this tick processed them.</summary>
        private void RecordOut(ITymWorld world, TymContext ctx, uint guid, double now, string why)
        {
            if (!recorded.Add(guid))
                return;

            ctx.Eliminate(guid);
            outs.Add(new DefenseOut(guid, now, ++tickSeq));

            var name = world.NameOf(guid);
            log.Info($"[TYM] contest {ctx.ContestId} Defense: 0x{guid:X8} ({name}) out ({why}) seq={tickSeq}");

            world.Tell(guid, "Defense: you are out.");
            world.Local(ctx.Anchor, ZoneRadius(ctx), $"Defense: {name} is out.");
        }

        // ---------------------------------------------------------------------------------------------------------------------
        // Enemies
        // ---------------------------------------------------------------------------------------------------------------------

        /// <summary>
        /// Spawns the next batch: <see cref="TymDefenseRules.EnemyCount"/> for the contestants still standing, never taking the enemies
        /// alive at once past maxEnemies (a dead or destroyed enemy frees its slot, <see cref="LiveEnemies"/>). Each enemy is a random
        /// proving-ground wcid at a random point in the circle, put on the ground,
        /// brought up to the current tier and confined to the circle on the landblock thread before it enters the world. Returns how many
        /// spawns the world accepted and how many it refused (a point it could not pick counts as refused).
        /// </summary>
        private (int Accepted, int Refused) SpawnWave(ITymWorld world, TymContext ctx)
        {
            var d = ctx.Tuning.Defense;
            var standing = ctx.Contestants.Count(ctx.IsActiveContestant);
            var want = TymDefenseRules.EnemyCount(standing, d.BaseEnemies, d.EnemiesPerContestant, d.MaxEnemies);
            var count = Math.Min(want, Math.Max(0, d.MaxEnemies - LiveEnemies()));
            var middle = centre ?? ctx.Anchor;
            var accepted = 0;
            var refused = 0;

            for (var i = 0; i < count; i++)
            {
                var wcid = d.EnemyWcids[Rng.Next(d.EnemyWcids.Length)];
                var point = arena.RandomPointInside(Rng);

                if (point == null)
                {
                    refused++;
                    continue;
                }

                var spawnTier = tier;
                var rate = d.RampRate;
                var rating = d.RatingPerTier;
                var tether = radius + EnemyTetherMargin;

                // The leash is the world-event boss's 2 x tether, pulled in so that it ends inside the protected zone (an enemy mid-chase can be
                // that far out when its target dies). The enemy's home is the circle's centre.
                var leash = TymDefenseRules.LeashRadius(tether, ZoneRadius(ctx), ctx.Anchor.Distance2D(middle));

                var ok = world.Spawn(ctx.ContestId, wcid, point,
                    wo =>
                    {
                        var z = GroundZ(wo.Location);

                        if (z.HasValue)
                        {
                            var at = new Position(wo.Location);
                            at.PositionZ = z.Value;
                            wo.Location = at;
                        }

                        if (wo is Creature c)
                        {
                            // Every live enemy is at the same tier, however late it spawned.
                            for (var t = 0; t < spawnTier; t++)
                                Player.RaiseSurvivalCreaturePower(c, rate, rating);

                            // Confined to the circle, as the world event confines its boss (WorldEventSpawner.ApplyBossTether): an enemy only
                            // targets a player within the tether of its home, and its leash sits outside the tether, so none chases a player
                            // out of the protected zone, where a death would cost vitae and items.
                            c.TetherRadius = tether;
                            c.HomeRadius = leash;
                            c.DisableSticky = true;

                            // Immune to taunt, and never attacks a summon (Creature.TymContestEnemy): a contestant cannot pull an enemy off the
                            // circle's fight with a taunt, nor hide behind a combat pet.
                            c.TymContestEnemy = true;
                        }
                    },
                    wo =>
                    {
                        // EnterWorld records the spawn point as Home. Every enemy keeps the CIRCLE's centre instead, so that every point in the
                        // circle is within the tether of it (the spawn point could be a full diameter from a player standing on the far side).
                        if (wo is Creature c)
                        {
                            c.Home = new Position(middle);

                            lock (enemyGate)
                                enemies.Add(c);
                        }

                        Interlocked.Increment(ref enemiesEntered);
                    });

                if (ok)
                {
                    enemiesRequested++;
                    accepted++;
                }
                else
                {
                    refused++;
                    log.Warn($"[TYM] contest {ctx.ContestId} Defense: enemy wcid {wcid} was refused");
                }
            }

            return (accepted, refused);
        }

        /// <summary>Raises every live enemy by one tier on the landblock queue, with the survival challenge's own formula and flash.</summary>
        private void RampEnemies(ITymWorld world, TymContext ctx)
        {
            var d = ctx.Tuning.Defense;
            var rate = d.RampRate;
            var rating = d.RatingPerTier;

            tier++;

            world.OnAnchorQueue(ctx.ContestId, () =>
            {
                List<Creature> snapshot;

                lock (enemyGate)
                    snapshot = enemies.ToList();

                foreach (var creature in snapshot)
                {
                    if (creature.IsDestroyed || creature.IsDead)
                        continue;

                    Player.RaiseSurvivalCreaturePower(creature, rate, rating);
                    creature.EnqueueBroadcast(new GameMessageScript(creature.Guid, PlayScript.LevelUp));
                }
            });
        }

        // ---------------------------------------------------------------------------------------------------------------------
        // Rank, Cleanup
        // ---------------------------------------------------------------------------------------------------------------------

        public IReadOnlyList<TymPlace> Rank(TymContext ctx, Func<uint, bool> online)
        {
            if (broken)
                return Array.Empty<TymPlace>();

            var allOuts = new List<DefenseOut>(outs);
            var seq = tickSeq;
            var at = started ? lastTickAt : 0;

            // A contestant who is no longer active but was never recorded (left between the last tick and now) is out at the last tick.
            foreach (var guid in ctx.Contestants)
                if (!ctx.IsActiveContestant(guid) && !recorded.Contains(guid))
                    allOuts.Add(new DefenseOut(guid, at, ++seq));

            var standing = ctx.Contestants.Where(g => ctx.IsActiveContestant(g) && !recorded.Contains(g)).ToList();

            // Only a contestant who was inside the formed circle at least once can place: no place for standing still.
            return TymRanking.RankDefense(standing.Where(everInside.Contains).ToList(), allOuts.Where(o => everInside.Contains(o.Guid)).ToList(), damageTaken, online);
        }

        public void Cleanup(ITymWorld world, TymContext ctx)
        {
            respawnSnapshot = null;
            world.DestroyAll(ctx.ContestId);

            lock (enemyGate)
                enemies.Clear();
        }

        // ---------------------------------------------------------------------------------------------------------------------
        // Live seams
        // ---------------------------------------------------------------------------------------------------------------------

        private static DefenseVitals? LiveVitals(uint guid)
        {
            // World-thread read: it runs in the world heartbeat after LandblockManager.Tick has joined its parallel landblock passes, so no landblock write is concurrent.
            var player = PlayerManager.GetOnlinePlayer(guid);

            return player == null ? (DefenseVitals?)null : new DefenseVitals(player.IsDead, player.Health.Current);
        }

        /// <summary>Resting height under <paramref name="p"/>: the ground probe, else the terrain height; null if neither can be read.</summary>
        private static float? Ground(Position p)
        {
            try
            {
                var terrainZ = p.GetTerrainZ();

                var result = WorldEventGroundProbe.ProbeDown(p.LandblockId.Raw, p.Instance, p.PositionX, p.PositionY, terrainZ,
                    RingDefaults.ProbeHeight, WorldEventGroundProbe.BaseSphereRadius, out _);

                return result.Landed ? result.Rest.Z : terrainZ;
            }
            catch (Exception ex)
            {
                log.Warn($"[TYM] Defense ground height unavailable at {p?.ToLOCString()}: {ex.Message}");
                return null;
            }
        }
    }
}
