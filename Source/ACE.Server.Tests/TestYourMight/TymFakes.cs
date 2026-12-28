using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Entity;
using ACE.Server.Entity;
using ACE.Server.TestYourMight;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests.TestYourMight
{
    /// <summary>A scripted <see cref="ITymWorld"/>: a clock the test advances, players it places, and a record of everything the run did.</summary>
    internal sealed class FakeTymWorld : ITymWorld
    {
        public const uint Cell = 0x016C0025;
        public const uint Instance = 7;

        public sealed class FakePlayer
        {
            public bool Online = true;
            public Position Location;

            /// <summary>Where the client last reported itself standing; null until a test sets it.</summary>
            public StoodReport Stood;
            public uint Account;
            public string Ip;
            public string Name;
        }

        public double Clock = 1000;
        public bool AnchorIsLoaded = true;
        public TymGates Gates = new TymGates(true, true, new HashSet<string>());

        public readonly Dictionary<uint, FakePlayer> Players = new Dictionary<uint, FakePlayer>();
        public readonly List<string> Locals = new List<string>();

        /// <summary>The radius of each <see cref="Locals"/> entry, in step with it.</summary>
        public readonly List<float> LocalRadii = new List<float>();
        public readonly List<string> Globals = new List<string>();
        public readonly List<(uint Guid, string Line)> Tells = new List<(uint, string)>();
        public readonly List<(uint Guid, string Profile, double Multiplier)> Grants = new List<(uint, string, double)>();
        public readonly List<uint> DestroyAlls = new List<uint>();
        public readonly List<uint> Binds = new List<uint>();
        public readonly List<uint> AnchorLoadedIds = new List<uint>();

        public double Now => Clock;

        public static Position At(float eastOfAnchor, float northOfAnchor = 0, float up = 0, uint instance = Instance)
            => new Position(Cell, 96f + eastOfAnchor, 96f + northOfAnchor, 42f + up, 0f, 0f, 0f, 1f, instance);

        public static Position Anchor() => At(0);

        public FakePlayer Add(uint guid, float east = 0, uint? account = null, string ip = null)
        {
            var p = new FakePlayer { Location = At(east), Account = account ?? guid, Ip = ip ?? $"10.0.0.{guid}", Name = $"Player{guid}" };
            Players[guid] = p;
            return p;
        }

        public void Bind(uint contestId, Position anchor, Func<bool> isLive) => Binds.Add(contestId);
        public bool IsOnline(uint guid) => Players.TryGetValue(guid, out var p) && p.Online;
        public Position LocationOf(uint guid) => IsOnline(guid) ? Players[guid].Location : null;
        public StoodReport StoodOf(uint guid) => IsOnline(guid) ? Players[guid].Stood : null;
        public string NameOf(uint guid) => Players.TryGetValue(guid, out var p) ? p.Name : "someone";
        public void Tell(uint guid, string line) => Tells.Add((guid, line));
        public void Local(Position at, float radius, string line) { Locals.Add(line); LocalRadii.Add(radius); }
        public void Global(string line) => Globals.Add(line);
        public bool AnchorLoaded(uint contestId, Position anchor) { AnchorLoadedIds.Add(contestId); return AnchorIsLoaded; }
        public Landblock AnchorLandblock(Position anchor) => null;

        public IReadOnlyList<uint> PlayersNear(Position at, float radius)
            => Players.Where(kv => kv.Value.Online && kv.Value.Location.Distance2D(at) <= radius).Select(kv => kv.Key).ToList();

        public TymGates RosterGates() => Gates;

        public TymCandidate? CandidateOf(uint guid)
            => IsOnline(guid) ? new TymCandidate(guid, Players[guid].Account, Players[guid].Ip, Players[guid].Ip) : null;

        public void OnAnchorQueue(uint contestId, Action work) { }
        public bool Spawn(uint contestId, uint wcid, Position at, Action<WorldObject> beforeEnter, Action<WorldObject> afterEnter = null) => true;
        public void DestroyAll(uint contestId) => DestroyAlls.Add(contestId);
        public void GrantCrate(uint guid, string profile, double multiplier) => Grants.Add((guid, profile, multiplier));
        /// <summary>Every per-player effect the run asked for: who saw it, on which object, and which script.</summary>
        public readonly List<(uint Player, uint Object, ACE.Entity.Enum.PlayScript Script)> Effects = new List<(uint, uint, ACE.Entity.Enum.PlayScript)>();

        public void PlayEffectFor(uint playerGuid, uint objectGuid, ACE.Entity.Enum.PlayScript script) => Effects.Add((playerGuid, objectGuid, script));
    }

    /// <summary>A scripted <see cref="ITymChallenge"/> that records every call and answers what the test says.</summary>
    internal sealed class FakeChallenge : ITymChallenge
    {
        public FakeChallenge(TymChallengeKind kind) { Kind = kind; }

        public TymChallengeKind Kind { get; }
        public string RuleLine => $"Rule of {Kind}.";
        public string ResultNote { get; set; }

        public bool PlanOk = true;
        public int PlanCalls, StartCalls, TickCalls, RankCalls, CleanupCalls;
        public TymTickResult NextTick = TymTickResult.Continue;
        public Action<TymContext, double> OnTick;
        public Func<TymContext, IReadOnlyList<TymPlace>> Places = _ => Array.Empty<TymPlace>();

        /// <summary>When set, ranks with the predicate the run passed in (a real ranker call); takes precedence over <see cref="Places"/>.</summary>
        public Func<TymContext, Func<uint, bool>, IReadOnlyList<TymPlace>> RankWith;
        public Exception RankThrows;
        public Exception StartThrows;
        public TymContext LastContext;

        /// <summary>The context the run handed to the latest TryPlan.</summary>
        public TymContext PlanContext;

        public bool TryPlan(ITymWorld world, TymContext ctx, out string failure)
        {
            PlanCalls++;
            PlanContext = ctx;
            failure = PlanOk ? null : $"{Kind} has no room";
            return PlanOk;
        }

        public void Start(ITymWorld world, TymContext ctx)
        {
            StartCalls++;
            LastContext = ctx;

            if (StartThrows != null)
                throw StartThrows;
        }

        public TymTickResult Tick(ITymWorld world, TymContext ctx, double now)
        {
            TickCalls++;
            LastContext = ctx;
            OnTick?.Invoke(ctx, now);
            return NextTick;
        }

        public IReadOnlyList<TymPlace> Rank(TymContext ctx, Func<uint, bool> online)
        {
            RankCalls++;

            if (RankThrows != null)
                throw RankThrows;

            return RankWith != null ? RankWith(ctx, online) : Places(ctx);
        }

        public void Cleanup(ITymWorld world, TymContext ctx) => CleanupCalls++;
    }

    /// <summary>One fake challenge per kind, and the factory a run (or the manager) builds them through.</summary>
    internal sealed class FakeChallenges
    {
        public readonly Dictionary<TymChallengeKind, FakeChallenge> ByKind =
            Enum.GetValues<TymChallengeKind>().ToDictionary(k => k, k => new FakeChallenge(k));

        public ITymChallenge Create(TymChallengeKind kind) => ByKind[kind];

        public FakeChallenge this[TymChallengeKind kind] => ByKind[kind];
    }
}
