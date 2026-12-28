using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;

using ACE.Entity;
using ACE.Server.Factories;
using ACE.Server.ThreadDungeons;
using ACE.Server.WorldObjects;

using log4net;

namespace ACE.Server.TestYourMight.Challenges
{
    /// <summary>
    /// Test Your Might: Power. A giant target drudge (the Colossal Target Drudge, wcid from tuning, scaled at runtime) stands at the anchor
    /// and never fights back; whoever deals the most damage to it in the tuned time wins. Only contestants count, and a pet's damage is
    /// credited to its owner (the Attack arena's rule, Player_DpsChallenge.FinishDpsChallenge).
    ///
    /// The drudge stands <c>centreOffset</c> metres from the anchor (<see cref="TymCentre"/>), not on it: the Weave Cache is at the anchor and
    /// the contest must not bury it. A contest that cannot be set up (the spawn refused, or the drudge not in the world within
    /// <c>power.entrySeconds</c> of Start) is called off with no winner and no rewards, never half-built and never silent.
    ///
    /// The drudge is created only when the contest goes Running (<see cref="Start"/>), never during the countdown, so no damage can exist
    /// before the start: its DamageHistory is born empty. The score is read on the anchor landblock's queue each tick (the thread that owns
    /// the drudge) and published as an immutable snapshot; the world thread folds snapshots into <see cref="PowerBoard"/>, which keeps the
    /// time each contestant's total last changed for the tie-break.
    /// </summary>
    public sealed class PowerChallenge : ITymChallenge
    {
        private static readonly ILog log = LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);

        /// <summary>
        /// Would the drudge enter at the anchor? Called with the create hook to probe with, the wcid and the anchor; null = yes, otherwise why not.
        /// A seam so TryPlan is testable without a physics world.
        /// </summary>
        private readonly Func<Func<uint, WorldObject>, uint, Position, string> probe;

        /// <summary>Makes the unscaled drudge the probe (and nothing else) builds from. A seam for the same reason.</summary>
        private readonly Func<uint, WorldObject> create;

        /// <summary>One read of the drudge. Final: taken at or after the end of the window, after the drudge was made unattackable.</summary>
        private sealed class Snapshot
        {
            public readonly double At;
            public readonly bool Final;
            public readonly IReadOnlyDictionary<uint, double> Totals;

            public Snapshot(double at, bool final, IReadOnlyDictionary<uint, double> totals)
            {
                At = at;
                Final = final;
                Totals = totals;
            }
        }

        private readonly PowerBoard board = new PowerBoard();

        /// <summary>The terrain at a landblock-local x, y for this anchor, or null where it is refused. Production: <see cref="TymGround.ProductionGround"/>. A test replaces it.</summary>
        internal Func<Position, Func<float, float, float?>> GroundFor = TymGround.ProductionGround;

        /// <summary>Where the drudge stands: the planned centre (<see cref="TymCentre"/>), the anchor itself when nothing was planned or no offset point fit. For tests.</summary>
        internal Position Centre => centre;

        private Position centre;

        // World thread only: the contest could not be set up, so it ends at the next tick with no result; and the start line was said.
        private bool broken;
        private bool announced;

        // Written on the anchor landblock's thread, read on the world thread.
        private Snapshot latest;
        private Snapshot absorbed;
        private volatile Creature drudge;
        private double endAt = double.NaN;

        // Fixed at Start on the world thread, read on the landblock thread.
        private HashSet<uint> admitted = new HashSet<uint>();

        public PowerChallenge() : this(LiveProbe, WorldObjectFactory.CreateNewWorldObject)
        {
        }

        internal PowerChallenge(Func<Func<uint, WorldObject>, uint, Position, string> probe, Func<uint, WorldObject> create)
        {
            this.probe = probe;
            this.create = create;
        }

        public TymChallengeKind Kind => TymChallengeKind.Power;

        public string RuleLine => "Power: strike the giant drudge. The most damage before time runs out wins. A pet's damage counts for its owner.";

        /// <summary>The same would-it-enter check the Jump pads use, with the drudge's wcid. Nothing enters the world.</summary>
        private static string LiveProbe(Func<uint, WorldObject> create, uint wcid, Position anchor)
            => JumpPlacementProbe.Probe(create, wcid, anchor, false);

        public bool TryPlan(ITymWorld world, TymContext ctx, out string failure)
        {
            failure = null;

            if (ctx.Anchor == null)
            {
                failure = "there is no anchor to place the giant drudge at";
                return false;
            }

            // The body that spawns is the tuned multiple of the weenie's size, so the probe checks that body, not the default one.
            var scale = (float)ctx.Tuning.Power.Scale;

            Func<uint, WorldObject> scaled = wcid =>
            {
                var wo = create(wcid);

                if (wo is Creature creature)
                    creature.ApplyRuntimeScaleMultiplier(scale);

                return wo;
            };

            // On the world thread, deliberately: TymRun.Tick runs after LandblockManager.Tick has joined (WorldManager), so no landblock thread is
            // mutating cells or physics while the probe walks them.
            var ground = GroundFor(ctx.Anchor);
            var wcid = ctx.Tuning.Power.Wcid;

            var heightLimit = TymRun.HeightLimit(ctx.Tuning);

            // The drudge stands off the anchor, where the Weave Cache is: the first compass point with ground that the body would enter at.
            var chosen = TymCentre.Choose(ctx.Anchor, ctx.Tuning.CentreOffset, candidate =>
            {
                var z = ground(candidate.PositionX, candidate.PositionY);

                // The zone is a band around the anchor's height: a drudge fought on a slope above it would sit outside the protection.
                if (!z.HasValue || Math.Abs(z.Value - ctx.Anchor.PositionZ) > heightLimit)
                    return null;

                var at = TymGround.At(ctx.Anchor, candidate.PositionX, candidate.PositionY, z.Value);

                return probe(scaled, wcid, at) == null ? at : null;
            });

            if (chosen == null)
            {
                // No offset point fits: the anchor itself, probed as before.
                var why = probe(scaled, wcid, ctx.Anchor);

                if (why != null)
                {
                    failure = $"the giant drudge cannot be placed ({why})";
                    return false;
                }

                chosen = new Position(ctx.Anchor);
            }

            centre = chosen;
            return true;
        }

        public void Start(ITymWorld world, TymContext ctx)
        {
            var power = ctx.Tuning.Power;

            admitted = new HashSet<uint>(ctx.Contestants);

            var scale = (float)power.Scale;

            var queued = world.Spawn(ctx.ContestId, power.Wcid, new Position(centre ?? ctx.Anchor),
                // Before EnterWorld, so the first CreateObject the clients see already carries the size.
                wo =>
                {
                    if (wo is Creature creature)
                        creature.ApplyRuntimeScaleMultiplier(scale);
                },
                wo =>
                {
                    if (wo is Creature creature)
                    {
                        drudge = creature;
                        Volatile.Write(ref endAt, world.Now + power.DurationSeconds);
                    }
                    else
                        log.Error($"[TYM] contest {ctx.ContestId} power wcid {power.Wcid} is not a Creature, so it carries no DamageHistory and cannot be scored");
                });

            if (!queued)
            {
                CallOff(world, ctx, "the giant drudge spawn was refused");
                return;
            }

            // Said once the drudge is in the world (the clock starts there), never before: in a live world that is a later tick.
            TryAnnounce(world, ctx);
        }

        /// <summary>The drudge could not be set up: the contest ends at the next tick with no result (Rank is empty), and Cleanup removes whatever entered.</summary>
        private void CallOff(ITymWorld world, TymContext ctx, string why)
        {
            broken = true;
            log.Warn($"[TYM] contest {ctx.ContestId} power called off: {why}");
            world.Local(ctx.Anchor, TymRun.ZoneRadius(TymChallengeKind.Power, ctx.Radius, ctx.Tuning), "Power: the giant drudge could not be set up here, so this contest is called off.");
        }

        /// <summary>World thread: says the start line once, when the drudge has entered (the landblock thread sets the end time there).</summary>
        private void TryAnnounce(ITymWorld world, TymContext ctx)
        {
            if (announced || broken || double.IsNaN(Volatile.Read(ref endAt)))
                return;

            announced = true;
            world.Local(ctx.Anchor, TymRun.ZoneRadius(TymChallengeKind.Power, ctx.Radius, ctx.Tuning),
                $"Power: the giant drudge stands before you. You have {TymText.Seconds(ctx.Tuning.Power.DurationSeconds)} seconds - strike!");
        }

        public TymTickResult Tick(ITymWorld world, TymContext ctx, double now)
        {
            if (broken)
                return TymTickResult.Finished;

            Absorb(ctx);

            var power = ctx.Tuning.Power;
            var end = Volatile.Read(ref endAt);

            if (double.IsNaN(end))
            {
                // The drudge has not entered (the spawn queue is behind, or it never will). Give it power.entrySeconds, then call the contest off:
                // waiting out the whole window would sit idle and then pay nobody.
                if (now < ctx.StartedAt + power.EntrySeconds)
                    return TymTickResult.Continue;

                CallOff(world, ctx, $"the giant drudge did not enter the world within {power.EntrySeconds:0.##} s");
                return TymTickResult.Finished;
            }

            TryAnnounce(world, ctx);

            var snapshot = Volatile.Read(ref latest);

            if (snapshot != null && snapshot.Final)
                return TymTickResult.Finished;

            if (now >= end + power.FinalReadGraceSeconds)
            {
                log.Warn($"[TYM] contest {ctx.ContestId} power finished on a pre-end snapshot: no final read landed within {power.FinalReadGraceSeconds:0.##} s of the end");
                return TymTickResult.Finished;
            }

            // On the anchor queue: the drudge, and the DamageHistory it owns, belong to that landblock's thread.
            world.OnAnchorQueue(ctx.ContestId, () => Read(world));

            return TymTickResult.Continue;
        }

        public IReadOnlyList<TymPlace> Rank(TymContext ctx, Func<uint, bool> online)
        {
            if (broken)
                return Array.Empty<TymPlace>();

            Absorb(ctx);

            return TymRanking.RankPower(board.Scores(ctx.IsActiveContestant, ctx.AdmitOrder), online);
        }

        public void Cleanup(ITymWorld world, TymContext ctx)
        {
            drudge = null;
            world.DestroyAll(ctx.ContestId);
        }

        /// <summary>
        /// Anchor landblock thread: read the drudge's damage and publish it. The first read at or after the end of the window is the final one:
        /// the drudge is made unattackable first, so no hit can land after it. Which read is final is decided here, on the thread that owns
        /// the drudge, not by the tick that asked, so a read delayed past the end by queue latency is still a final one.
        /// </summary>
        private void Read(ITymWorld world)
        {
            var target = drudge;

            if (target == null || target.IsDestroyed)
                return;

            var now = world.Now;
            var final = now >= Volatile.Read(ref endAt);

            if (final)
                target.Attackable = false;

            var totals = Aggregate(ReadTotals(target), admitted);

            Volatile.Write(ref latest, new Snapshot(now, final, totals));
        }

        /// <summary>World thread: folds the newest unseen snapshot into the board.</summary>
        private void Absorb(TymContext ctx)
        {
            var snapshot = Volatile.Read(ref latest);

            if (snapshot == null || ReferenceEquals(snapshot, absorbed))
                return;

            absorbed = snapshot;
            board.Update(snapshot.Totals, snapshot.At, ctx.IsActiveContestant);
        }

        /// <summary>
        /// Every damager the drudge has recorded, as (the attacker's guid, its owner's guid when it is a combat pet with a live owner, the total).
        /// Landblock thread only.
        /// </summary>
        internal static List<(uint attacker, uint? petOwner, double dmg)> ReadTotals(Creature target)
        {
            var result = new List<(uint, uint?, double)>();
            var history = target?.DamageHistory;

            if (history == null)
                return result;

            foreach (var info in history.TotalDamage.Values.ToList())
            {
                // A pet whose owner is gone is credited to nobody (its own guid is never a contestant), as TryGetPetOwnerOrAttacker would.
                var owner = info.TryGetPetOwner();

                result.Add((info.Guid.Full, owner?.Guid.Full, info.TotalDamage));
            }

            return result;
        }

        /// <summary>
        /// Total damage per credited contestant: a pet's damage goes to its owner, anything not credited to a contestant is dropped. Pure.
        /// </summary>
        internal static Dictionary<uint, double> Aggregate(IEnumerable<(uint attacker, uint? petOwner, double dmg)> damage, ISet<uint> contestants)
        {
            var totals = new Dictionary<uint, double>();

            foreach (var (attacker, petOwner, dmg) in damage)
            {
                var credited = petOwner ?? attacker;

                if (dmg <= 0 || !contestants.Contains(credited))
                    continue;

                totals[credited] = totals.TryGetValue(credited, out var sum) ? sum + dmg : dmg;
            }

            return totals;
        }

        /// <summary>
        /// Each contestant's latest total and the time it last changed. A snapshot that repeats a total leaves its time alone, so two players
        /// on the same total are separated by who reached it first. The time is the time of the READ that first showed the total, so the
        /// tie-break has the resolution of the run tick (tuning tickSeconds, 0.5 s by default): two players whose last hits land inside one tick
        /// are separated by arrival order, not by who hit first. World thread only; pure.
        /// </summary>
        internal sealed class PowerBoard
        {
            private readonly Dictionary<uint, (double total, double reachedAt)> entries = new Dictionary<uint, (double, double)>();

            public void Update(IReadOnlyDictionary<uint, double> totals, double at, Func<uint, bool> eligible)
            {
                foreach (var (guid, total) in totals)
                {
                    if (!eligible(guid))
                        continue;

                    if (!entries.TryGetValue(guid, out var old) || old.total != total)
                        entries[guid] = (total, at);
                }
            }

            public IEnumerable<PowerScore> Scores(Func<uint, bool> eligible, Func<uint, int> admitOrder)
                => entries.Where(e => eligible(e.Key)).Select(e => new PowerScore(e.Key, e.Value.total, e.Value.reachedAt, admitOrder(e.Key))).ToList();
        }
    }
}
