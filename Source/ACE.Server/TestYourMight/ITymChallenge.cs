using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

using ACE.Entity;

using log4net;

namespace ACE.Server.TestYourMight
{
    public enum TymState { Pending, Countdown, Running, Resolving, Done, Cancelled }

    public enum TymChallengeKind { Power, Jump, Speed, Defense }

    /// <summary>What a challenge's <see cref="ITymChallenge.Tick"/> answers: keep going, or the contest is over and can be ranked.</summary>
    public enum TymTickResult { Continue, Finished }

    /// <summary>
    /// Everything one contest run shares with its challenge: the anchor, the event radius, the tuning snapshot (read-only, taken
    /// once per run), and who is in. Built by <see cref="TymRun"/>; a challenge test builds its own. World thread only.
    /// </summary>
    public sealed class TymContext
    {
        private readonly List<uint> contestants = new List<uint>();
        private readonly HashSet<uint> left = new HashSet<uint>();
        private readonly HashSet<uint> eliminated = new HashSet<uint>();

        public TymContext(uint contestId, TymChallengeKind kind, Position anchor, float radius, TymTuning tuning)
        {
            ContestId = contestId;
            Kind = kind;
            Anchor = anchor == null ? null : new Position(anchor);
            Radius = radius;
            Tuning = tuning;
        }

        public uint ContestId { get; }
        public TymChallengeKind Kind { get; }

        /// <summary>A private copy of the hand-off anchor.</summary>
        public Position Anchor { get; }

        /// <summary>The world event's participant radius. The leave limit is this plus Tuning.ZoneExtraRadius, measured on the ground plane.</summary>
        public float Radius { get; }

        /// <summary>The run's tuning snapshot. Read-only: never write it, and never re-read TymTuning.Current mid-run.</summary>
        public TymTuning Tuning { get; }

        /// <summary>
        /// The contestant count a challenge may size its layout for, estimated before the countdown (admission is after it, so the exact number is
        /// not known while the layout is planned). 0 when unknown. Set by the run before TryPlan.
        /// </summary>
        public int ExpectedContestants { get; internal set; }

        /// <summary>Admitted contestants in admit (arrival) order. Empty while the layout is being planned.</summary>
        public IReadOnlyList<uint> Contestants => contestants;

        /// <summary>Contestants who went offline, changed instance or stayed outside the zone past the grace. Permanent.</summary>
        public IReadOnlySet<uint> Left => left;

        /// <summary>Contestants a challenge has put out (Defense, Jump). Permanent.</summary>
        public IReadOnlySet<uint> Eliminated => eliminated;

        /// <summary>The run clock reading when the contest went Running (0 before that).</summary>
        public double StartedAt { get; internal set; }

        public bool IsContestant(uint guid) => contestants.Contains(guid);

        /// <summary>The only gate a scoring path may use: admitted, not left, not eliminated.</summary>
        public bool IsActiveContestant(uint guid) => contestants.Contains(guid) && !left.Contains(guid) && !eliminated.Contains(guid);

        /// <summary>True while at least one contestant is still active.</summary>
        public bool AnyActive => contestants.Any(g => !left.Contains(g) && !eliminated.Contains(g));

        /// <summary>0-based arrival order of an admitted contestant, or -1. The last tie-break of every ranker.</summary>
        public int AdmitOrder(uint guid) => contestants.IndexOf(guid);

        public void Admit(IEnumerable<uint> guids)
        {
            foreach (var g in guids)
                if (!contestants.Contains(g))
                    contestants.Add(g);
        }

        public void MarkLeft(uint guid)
        {
            if (contestants.Contains(guid))
                left.Add(guid);
        }

        /// <summary>A challenge puts an admitted contestant out. Idempotent. A non-contestant is ignored.</summary>
        public void Eliminate(uint guid)
        {
            if (contestants.Contains(guid))
                eliminated.Add(guid);
        }
    }

    /// <summary>
    /// One Test Your Might challenge (Power, Jump, Speed, Defense). All calls arrive on the world thread; anything that touches a
    /// world object goes through <see cref="ITymWorld"/> (the landblock queue). A challenge has a public parameterless constructor
    /// and is found by <see cref="TymChallenges"/> through its <see cref="Kind"/>.
    /// </summary>
    public interface ITymChallenge
    {
        TymChallengeKind Kind { get; }

        /// <summary>The rule, announced locally at Countdown. ASCII, no quest-completion spoilers.</summary>
        string RuleLine { get; }

        /// <summary>One short sentence said after the winners in the result line, or null. ASCII.</summary>
        string ResultNote => null;

        /// <summary>Pending: probe only. Enters nothing into the world. False (with a reason) removes this challenge from the draw.</summary>
        bool TryPlan(ITymWorld world, TymContext ctx, out string failure);

        /// <summary>Running: spawn through <see cref="ITymWorld.Spawn"/> (the anchor landblock's queue). Contestants are admitted by now.</summary>
        void Start(ITymWorld world, TymContext ctx);

        /// <summary>One run tick. <paramref name="now"/> is the run clock (<see cref="ITymWorld.Now"/>).</summary>
        TymTickResult Tick(ITymWorld world, TymContext ctx, double now);

        /// <summary>The 1st and 2nd places, from <see cref="TymRanking"/> only. <paramref name="online"/> drives the offline pass-down.</summary>
        IReadOnlyList<TymPlace> Rank(TymContext ctx, Func<uint, bool> online);

        /// <summary>Destroys everything this challenge spawned, through <see cref="ITymWorld.DestroyAll"/>. Idempotent; called from Cancel, Stop and shutdown too.</summary>
        void Cleanup(ITymWorld world, TymContext ctx);
    }

    /// <summary>
    /// Finds the challenge implementations. Every non-abstract <see cref="ITymChallenge"/> in this assembly with a public
    /// parameterless constructor is registered under its <see cref="ITymChallenge.Kind"/>, so T11-T14 add a class and no
    /// registration line. A kind with no implementation is simply never drawn.
    /// </summary>
    public static class TymChallenges
    {
        /// <summary>
        /// The kinds a random draw may pick: the single source of truth for what is in play. Speed is withheld pending rework
        /// (its code stays); TymRun's default pool and the admin refusal both read this.
        /// </summary>
        public static readonly IReadOnlyList<TymChallengeKind> DrawableKinds =
            new[] { TymChallengeKind.Power, TymChallengeKind.Jump, TymChallengeKind.Defense };

        private static readonly ILog log = LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);

        private static readonly object gate = new object();
        private static Dictionary<TymChallengeKind, Type> found;

        public static ITymChallenge Create(TymChallengeKind kind)
        {
            Dictionary<TymChallengeKind, Type> map;

            lock (gate)
                map = found ??= Scan();

            if (!map.TryGetValue(kind, out var type))
                return null;

            try
            {
                return (ITymChallenge)Activator.CreateInstance(type);
            }
            catch (Exception ex)
            {
                log.Error($"[TYM] challenge {type.Name} could not be constructed", ex);
                return null;
            }
        }

        private static Dictionary<TymChallengeKind, Type> Scan()
        {
            var map = new Dictionary<TymChallengeKind, Type>();

            foreach (var type in typeof(ITymChallenge).Assembly.GetTypes())
            {
                if (type.IsAbstract || type.IsInterface || !typeof(ITymChallenge).IsAssignableFrom(type) || type.GetConstructor(Type.EmptyTypes) == null)
                    continue;

                try
                {
                    var kind = ((ITymChallenge)Activator.CreateInstance(type)).Kind;

                    if (!map.TryAdd(kind, type))
                        log.Error($"[TYM] two challenges claim kind {kind}: {map[kind].Name} and {type.Name}; the first is used");
                }
                catch (Exception ex)
                {
                    log.Error($"[TYM] challenge {type.Name} could not be probed", ex);
                }
            }

            return map;
        }
    }
}
