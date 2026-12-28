using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Reflection;

using log4net;

using ACE.Entity.Enum;
using ACE.Server.Entity;
using ACE.Server.Entity.Actions;
using ACE.Server.Factories;
using ACE.Server.HazardMechanics;
using ACE.Server.Managers;
using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.Pinnacles;
using ACE.Server.WorldObjects;

using Position = ACE.Entity.Position;

namespace ACE.Server.DriftTiers;

/// <summary>The world the summoner state touches, as seams. <see cref="DriftSummoner.LiveEnvironment"/> wires the real one.</summary>
public sealed class DriftSummonerEnvironment
{
    public Func<DateTime> Now { get; init; } = () => DateTime.UtcNow;

    /// <summary>The drift_tiers_enabled master switch.</summary>
    public Func<bool> Enabled { get; init; } = () => true;

    /// <summary>Liveness: true once a set member is destroyed (killed and removed, despawned, or unloaded with its landblock).</summary>
    public Func<object, bool> MemberDestroyed { get; init; } = h => h == null;

    /// <summary>True once a member is dead or destroyed (read for the boss: its death starts the re-arm clock).</summary>
    public Func<object, bool> MemberDead { get; init; } = h => h == null;

    /// <summary>
    /// The time a member last took damage, or null when it never has (or it cannot be read). Only a hit that dealt damage
    /// counts: a fully warded (zero-damage) hit writes no damage entry, so it does not reset the idle-despawn clock.
    /// </summary>
    public Func<object, DateTime?> LastDamagedAt { get; init; } = _ => null;

    // ---- the pedestal window's seams (defaults inert, like DriftTierEnvironment) ----------------------------------------

    /// <summary>The event's current state is On (EventManager.GetEventStatus). Read inside the summoner lock when a window opens.</summary>
    public Func<string, bool> IsEventOn { get; init; } = _ => false;

    /// <summary>Holds a retail event OFF when a window opens (EventManager.StopEvent). Called INSIDE the summoner lock; must never call back into the summoner.</summary>
    public Action<string> StopEvent { get; init; } = _ => { };

    /// <summary>Restarts a held retail event at a window's release when retail wanted it (EventManager.StartEvent). Called INSIDE the summoner lock; must never call back into the summoner.</summary>
    public Action<string> StartEvent { get; init; } = _ => { };

    /// <summary>The event lock a window holds its holdEvents in (DriftTierEventLock.Live in the live wiring).</summary>
    public DriftTierEventLock EventLock { get; init; } = new DriftTierEventLock();

    /// <summary>The local signal hold a window holds its holdSignals in (DriftSignalHold.Live in the live wiring).</summary>
    public DriftSignalHold SignalHold { get; init; } = new DriftSignalHold();

    /// <summary>True while the landblock recorded when the window opened is still the loaded one. Read inside the summoner lock.</summary>
    public Func<object, bool> AnchorLoaded { get; init; } = _ => true;

    /// <summary>The draw behind the storm's random origins when no Warden stands (the hazard pass, under the summoner lock). A test passes a seeded one.</summary>
    public Random HazardRng { get; init; } = new Random();

    /// <summary>A tier's live difficulty dials by tier id (DriftTierTunables.Read live). Default: every dial at its default.</summary>
    public Func<string, DriftTierDials> Dials { get; init; } = _ => DriftTierDials.Defaults;

    /// <summary>A member's landblock-local (x, y), or null when it cannot be read (the hazard pass: where a standing add's wisps spawn).</summary>
    public Func<object, Vector2?> MemberPoint { get; init; } = _ => null;

    /// <summary>Where the hazard pass starts and stops runs. Default: inert (every start refused).</summary>
    public IDriftHazardPort HazardPort { get; init; } = DriftHazardPorts.None;

    // ---- the reinforcement waves' seams (defaults inert) ------------------------------------------------------------------

    /// <summary>The boss's health as a fraction of its max, or null when it cannot be read (then no wave is called).</summary>
    public Func<object, double?> MemberHealthFraction { get; init; } = _ => null;

    /// <summary>The landblock the set was spawned on, read once from the boss as the set is recorded (a wave spawns on its queue).</summary>
    public Func<object, object> AnchorOf { get; init; } = _ => null;

    /// <summary>Runs an action later on the anchor landblock's own thread; false when it cannot be queued.</summary>
    public Func<object, Action, bool> QueueOnAnchor { get; init; } = (_, _) => false;

    /// <summary>Creates and enters one wave minion (on the anchor's thread); null when it would not enter anywhere.</summary>
    public Func<DriftWaveCall, DriftSummonSpawn, object> SpawnMinion { get; init; } = (_, _) => null;

    /// <summary>Destroys a wave minion whose set no longer takes it.</summary>
    public Action<object> DespawnMember { get; init; } = _ => { };

    /// <summary>Tells the players near an object: a wave's line (at the boss), a window's appeared line (at its egg).</summary>
    public Action<object, string> TellNear { get; init; } = (_, _) => { };

    /// <summary>Opens a window's exit door (anchor, static guid) and restarts its close timer. Runs on the anchor's thread.</summary>
    public Action<object, uint> OpenExitDoor { get; init; } = (_, _) => { };
}

/// <summary>One reinforcement pass's order for one set, decided under the summoner lock and spawned on the site's landblock.</summary>
public sealed class DriftWaveCall
{
    public string TierId { get; init; }
    public string SiteId { get; init; }
    public uint Instance { get; init; }

    /// <summary>The set the wave was called for: an attach for any other set is refused.</summary>
    public long SetId { get; init; }

    public DriftSummonerSiteMatch Match { get; init; }

    /// <summary>The set's own plan, so a wave minion gets the opening adds' tether, level gate, TTL, transient stamp and dials.</summary>
    public DriftSummonPlan Plan { get; init; }

    /// <summary>The site's whole add list (the points a refused minion tries).</summary>
    public IReadOnlyList<DriftSummonSpawn> Adds { get; init; }

    /// <summary>What this pass spawns (every wave it crossed, within maxStanding).</summary>
    public IReadOnlyList<DriftSummonSpawn> Spawns { get; init; }

    public object Boss { get; init; }
    public object Anchor { get; init; }
}

/// <summary>
/// The Drift Summoner (wcid <see cref="SummonerWcid"/>, the one summoner every Drift Tier site uses): a usable object that,
/// when used at a tier's summoner site, spawns that site's set - the boss and its adds - for anyone, at any level.
///
/// RULES (owner, SCOPE.md section 0, and the plan-stage playability review in DEFENSE-PLAN.md): one live set per site and
/// landblock instance (a set in one realm copy never makes the egg in another say busy), and
/// a site is live while any member is not destroyed (so a landblock unload, which destroys transient spawns, frees it). The
/// re-arm clock (rearmSeconds) starts when the boss dies, or when the set despawns (idle, TTL, or unload) if the boss never
/// died. Anti-grief: while the boss lives, the whole set despawns once no member has taken damage for idleDespawnSeconds;
/// after the boss dies, the adds still standing despawn after addsLingerSeconds. Each spawn also carries TimeToRot =
/// ttlSeconds (the MlRelariaSpawner recipe), with a tick backstop. Every spawn carries the tier's MinPlayerTargetLevel,
/// IsTransientSpawn, and the site's tether. Drops are the weenies' own create lists: nothing is injected here.
///
/// STATE is in memory only. A restart clears it, along with the sets themselves (transient spawns never reach the shard).
///
/// THREADING. A use runs on the summoner's landblock thread; it reserves the site under the state lock (so two uses cannot
/// both summon) and enqueues the spawn on the summoner's landblock, which is also the site's landblock (ResolveSite only
/// matches sites in it). The world-thread tick observes the members (destroyed, boss dead, latest damage), decides the
/// despawns, and releases a reservation whose spawn never ran; the despawns run on each member's own landblock queue. The
/// admin reset runs on the command thread and despawns the same way. The pedestal window opens from Creature.Die on the
/// dying creature's landblock thread (OnCreatureDiedLive) and spawns its egg and pedestal on that landblock's queue; every
/// window pass (tick, reload, reset) decides under the lock and hands back despawns and replays, which run after it on
/// landblock queues (ApplyWindowEffects).
///
/// WAVES (summonerSites[].reinforcements). The world tick decides under the lock (TickWavesAt), the minions are created on the
/// set's anchor landblock queue (RunWave), and attached under the lock against the set's own id (AttachWave). A refused attach
/// (the set was reset, replaced, idle- or TTL-despawned, unloaded, or its boss died meanwhile) despawns what the wave spawned.
///
/// EXIT DOOR (window.exitDoorGuid). A set summoned into an Open window owes its door one opening, recorded under the lock at the
/// first of: boss down, set gone, admin reset. ApplyExitDoors (world tick) queues it on the anchor landblock after the lock.
/// </summary>
public sealed class DriftSummoner
{
    private static readonly ILog log = LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);

    /// <summary>The Drift Summoner (registry wcid-1008750.tsv). Every tier and every site uses this one wcid.</summary>
    public const uint SummonerWcid = 1008750;

    /// <summary>A reservation whose landblock action has not reported back after this long is released.</summary>
    public static readonly TimeSpan SpawnTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The tick force-despawns a member still alive this long after its TTL (a backstop: TimeToRot does it first).</summary>
    public static readonly TimeSpan TtlGrace = TimeSpan.FromSeconds(60);

    public const string NoSiteLine = "The stone is cold and silent. Nothing here answers it.";

    /// <summary>The reply when a summon was accepted but nothing could be spawned (the site stays free).</summary>
    public const string FailedLine = "The stone flickers and falls dark.";

    private sealed class SiteState
    {
        public string TierId;
        public string SiteId;
        public uint Instance;
        public long Ticket;
        public DateTime SpawningSince;

        /// <summary>The site match of the latest summon (a wave spawns from its site and tier).</summary>
        public DriftSummonerSiteMatch Match;

        // ---- the reinforcement waves, all reset when a set is recorded ----------------------------------------------------

        /// <summary>This live set's own id: a wave attaches only to the set it was called for.</summary>
        public long SetId;

        /// <summary>The landblock the set was recorded on.</summary>
        public object SetAnchor;

        /// <summary>Thresholds already called; only goes up, so healing never repeats a wave.</summary>
        public int WavesCalled;

        /// <summary>Minions called and not yet attached: they count toward maxStanding.</summary>
        public int WaveInFlight;

        /// <summary>The live set, boss first; null when the site has no set.</summary>
        public List<object> Members;
        public DateTime SpawnedAt;
        public DriftSummonPlan Plan;

        /// <summary>When the boss was first seen dead or destroyed.</summary>
        public DateTime? BossDownAt;

        /// <summary>The spawn, or the latest damage any member took, whichever is later.</summary>
        public DateTime LastActivityAt;

        /// <summary>The start of the re-arm clock: the boss's death, or the moment the set was despawned. Null until one happens.</summary>
        public DateTime? RearmFrom;

        public bool LingerIssued;
        public bool IdleIssued;
        public bool TtlIssued;
        public DateTime? RearmAt;

        // ---- the pedestal window (Closed when the site has none) --------------------------------------------------------

        public DriftWindowState Window;

        /// <summary>When an Open or Afterglow window releases; null while Fighting or Closed.</summary>
        public DateTime? WindowExpiresAt;

        /// <summary>Bumped each time the window opens: AttachFixtures refuses an older opening's egg and pedestal.</summary>
        public long WindowGeneration;

        /// <summary>The landblock the window opened on (AnchorLoaded's handle, and each replay's).</summary>
        public object WindowAnchor;

        /// <summary>What this window locked and holds, captured at open, so release frees exactly that even after a reload.</summary>
        public List<string> WindowEvents;
        public ushort WindowLandblock;
        public int WindowOpenSeconds;
        public uint WindowExitDoor;

        /// <summary>The door the live set still owes an opening (0 = none), and the landblock it is on. Outlives a window release.</summary>
        public uint SetExitDoor;
        public object SetExitAnchor;

        public object Egg;
        public object Pedestal;

        // ---- the site hazard (summonerSites[].hazard) --------------------------------------------------------------------

        /// <summary>This set's hazard host (its live runs); created when the set is first seen engaged, dropped when the boss is down or the set gone.</summary>
        public DriftHazardHost HazardHost;

        /// <summary>The next launch may not come before this.</summary>
        public DateTime NextHazardAt;
    }

    private readonly DriftSummonerEnvironment env;
    private readonly object sync = new object();
    private readonly Dictionary<string, SiteState> sites = new Dictionary<string, SiteState>(StringComparer.OrdinalIgnoreCase);
    private long nextTicket;
    private long nextWindowGeneration;
    private long nextSetId;

    /// <summary>Doors owed by sets that ended, waiting for <see cref="ApplyExitDoors"/>. Under the lock.</summary>
    private readonly List<(object Anchor, uint Guid, string Site)> exitDoorsDue = new List<(object, uint, string)>();
    private DateTime nextTickAt = DateTime.MinValue;
    private DateTime nextWaveTickAt = DateTime.MinValue;

    public DriftSummoner(DriftSummonerEnvironment env)
    {
        this.env = env ?? throw new ArgumentNullException(nameof(env));
    }

    private static string StateKey(string tierId, string siteId, uint instance)
        => $"{DriftSummonerLogic.SiteKey(tierId, siteId)}@{instance.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>The state of one site in one landblock instance (Position.Instance: realm and instance id).</summary>
    private SiteState State(string tierId, string siteId, uint instance)
    {
        var key = StateKey(tierId, siteId, instance);

        if (!sites.TryGetValue(key, out var s))
        {
            s = new SiteState { TierId = tierId, SiteId = siteId, Instance = instance };
            sites[key] = s;
        }

        return s;
    }

    private IEnumerable<SiteState> StatesOf(string tierId, string siteId)
        => sites.Values.Where(v => string.Equals(v.TierId, tierId, StringComparison.OrdinalIgnoreCase) && string.Equals(v.SiteId, siteId, StringComparison.OrdinalIgnoreCase));

    private bool Read(Func<object, bool> probe, object member, string what)
    {
        try
        {
            return probe(member);
        }
        catch (Exception ex)
        {
            log.Error($"[DRIFTTIER] summoner: {what} threw; reading it as true", ex);
            return true;
        }
    }

    private bool Destroyed(object m) => Read(env.MemberDestroyed, m, "MemberDestroyed");

    private bool Dead(object m) => Read(env.MemberDead, m, "MemberDead");

    private DateTime? Damaged(object m)
    {
        try
        {
            return env.LastDamagedAt(m);
        }
        catch (Exception ex)
        {
            log.Error("[DRIFTTIER] summoner: LastDamagedAt threw; ignoring it", ex);
            return null;
        }
    }

    /// <summary>
    /// Brings a site up to date at <paramref name="now"/> (inside the lock): records the boss's death (which starts the re-arm
    /// clock) and the latest damage; and once every member is destroyed, ends the set and sets the cooldown.
    /// </summary>
    private void Observe(SiteState s, DateTime now)
    {
        if (s.Members == null)
            return;

        if (!s.BossDownAt.HasValue && Dead(s.Members[0]))
        {
            s.BossDownAt = now;
            s.RearmFrom ??= now;
            log.Info($"[DRIFTTIER] summoner {s.TierId}/{s.SiteId}: boss down; re-arm clock started");
            SetEnded(s, now, "boss down");
            OweExitDoor(s);
        }

        foreach (var m in s.Members)
        {
            var hit = Damaged(m);

            if (hit.HasValue && hit.Value > s.LastActivityAt)
                s.LastActivityAt = hit.Value;
        }

        foreach (var m in s.Members)
            if (!Destroyed(m))
                return;

        // An unload (or anything else) took the whole set without a recorded death or despawn: the clock starts now.
        var from = s.RearmFrom ?? now;

        s.Members = null;
        s.RearmAt = from.AddSeconds(s.Plan?.RearmSeconds ?? 0);

        log.Info($"[DRIFTTIER] summoner {s.TierId}/{s.SiteId}: set gone; re-arms at {s.RearmAt:O}");
        SetEnded(s, now, "set gone");
        OweExitDoor(s);
    }

    /// <summary>The set ended: its exit door, if it owes one, is due. Once per set. Inside the lock.</summary>
    private void OweExitDoor(SiteState s)
    {
        if (s.SetExitDoor == 0)
            return;

        exitDoorsDue.Add((s.SetExitAnchor, s.SetExitDoor, $"{s.TierId}/{s.SiteId}"));
        s.SetExitDoor = 0;
        s.SetExitAnchor = null;
    }

    /// <summary>Fighting -> Afterglow (the first of boss down or set gone), with a fresh openSeconds. Inside the lock.</summary>
    private static void SetEnded(SiteState s, DateTime now, string why)
    {
        var next = DriftSummonerWindowRules.OnSetEnded(s.Window);

        if (next == s.Window)
            return;

        s.Window = next;
        s.WindowExpiresAt = now.AddSeconds(s.WindowOpenSeconds);
        log.Info($"[DRIFTTIER] summoner {s.TierId}/{s.SiteId} instance 0x{s.Instance:X8}: window afterglow ({why}); releases at {s.WindowExpiresAt:O}");
    }

    // ---- the site hazard -----------------------------------------------------------------------------------------------

    /// <summary>One hazard pass's world actions, decided under the lock and run after it (<see cref="ApplyHazards"/>).</summary>
    internal sealed class HazardTick
    {
        public readonly List<(DriftHazardHost Host, HazardRegion Region, HazardArgs Args, string Site)> Launches = new List<(DriftHazardHost, HazardRegion, HazardArgs, string)>();
        public readonly List<(DriftHazardHost Host, string Reason, string Site)> Stops = new List<(DriftHazardHost, string, string)>();

        public bool IsEmpty => Launches.Count == 0 && Stops.Count == 0;
    }

    private DateTime nextHazardTickAt = DateTime.MinValue;

    /// <summary>The hazard pass, self-rate-limited to one a second: decide under the lock, then start and stop runs through the port.</summary>
    public void TickHazards()
    {
        var now = env.Now();

        if (now < nextHazardTickAt)
            return;

        nextHazardTickAt = now.AddSeconds(1);
        ApplyHazards(TickHazardsAt(now));
    }

    /// <summary>
    /// One hazard pass (Drift difficulty step 9). Per site with a hazard block and a live set: the live runs stop when the boss is
    /// down, the set is gone (or reset), or hazards are off (the master switch or the tier's hazards_enabled dial); a launch comes
    /// when the boss stands, the set is engaged (a member took damage since the spawn), hazards are on, no
    /// run of the set is live and the interval (read at each launch) has elapsed. The first launch waits one interval after the set
    /// is first seen engaged. The wisp count is constant (perOrigin x every add, standing or not); they spawn at the STANDING adds, dealt round-robin, and with none standing at random points of the area (the storm goes on until the boss dies).
    /// </summary>
    internal HazardTick TickHazardsAt(DateTime now)
    {
        var tick = new HazardTick();

        lock (sync)
        {
            foreach (var s in sites.Values)
            {
                var plan = s.Plan;
                var h = plan?.Hazard;
                var key = $"{s.TierId}/{s.SiteId}";

                if (h == null || s.Members == null || s.Members.Count == 0)
                {
                    if (s.HazardHost != null)
                    {
                        tick.Stops.Add((s.HazardHost, "set gone", key));
                        s.HazardHost = null;
                    }

                    continue;
                }

                var bossStanding = !Dead(s.Members[0]);
                var dials = DialsOf(plan.TierId);
                // Only the tier's own dial gates a running set's hazards: drift_tiers_enabled stops new summons, and a set already
                // standing finishes normally (as the Summoning finale does), hazards included.
                var hazardsOn = dials.HazardsEnabled;

                if (s.HazardHost != null && s.HazardHost.LiveCount > 0 && DriftHazardRules.SiteShouldStop(bossStanding, true, hazardsOn))
                    tick.Stops.Add((s.HazardHost, bossStanding ? "hazards off" : "boss down", key));

                if (!bossStanding)
                {
                    s.HazardHost = null;
                    continue;
                }

                var engaged = s.LastActivityAt > s.SpawnedAt;

                if (!engaged)
                    continue;

                if (s.HazardHost == null)
                {
                    s.HazardHost = new DriftHazardHost(plan.TierId, plan.MinPlayerTargetLevel);
                    s.NextHazardAt = now.AddSeconds(dials.HazardIntervalSeconds);
                    continue;
                }

                // Standing Wardens inside the hazard area only: one pulled outside it would make WispRules.Validate refuse the whole run.
                var origins = DriftHazardRules.StandingOrigins(s.Members.Skip(1).Select(m =>
                {
                    var p = Point(m);
                    return new DriftHazardOrigin(p.HasValue && !Dead(m), p?.X ?? 0f, p?.Y ?? 0f);
                })).Where(o => h.Area == null || h.Area.Contains(o.X, o.Y)).ToList();

                if (!DriftHazardRules.SiteShouldLaunch(bossStanding, engaged, hazardsOn, s.HazardHost.LiveCount, now, s.NextHazardAt))
                    continue;

                var region = DriftHazardRules.SiteRegion(h, $"drift-{s.TierId}-{s.SiteId}", plan.SiteLandblock, s.Instance);

                // no Warden standing: the storm goes on from random points of the area until the boss dies (the draw is under this lock)
                var fallback = origins.Count == 0
                    ? DriftHazardRules.FallbackOrigins(region, h.PerOrigin * (s.Members.Count - 1), env.HazardRng)
                    : null;
                var args = DriftHazardRules.WispArgs(h, origins, dials.HazardPct, fallback, s.Members.Count - 1);

                if (args == null)
                    continue;

                tick.Launches.Add((s.HazardHost, region, args, key));
                s.NextHazardAt = now.AddSeconds(dials.HazardIntervalSeconds);
            }
        }

        return tick;
    }

    /// <summary>Runs a hazard pass's stops, then its launches, through the port (after the lock). Never throws.</summary>
    internal void ApplyHazards(HazardTick tick)
    {
        if (tick == null || tick.IsEmpty)
            return;

        foreach (var (host, reason, site) in tick.Stops)
        {
            try
            {
                var n = host.StopAll(env.HazardPort, reason);

                if (n > 0)
                    log.Info($"[DRIFTTIER] summoner {site}: stopped {n} hazard run(s) ({reason})");
            }
            catch (Exception ex)
            {
                log.Error($"[DRIFTTIER] summoner {site}: stopping the hazard runs threw", ex);
            }
        }

        foreach (var (host, region, args, site) in tick.Launches)
        {
            try
            {
                var id = env.HazardPort.Start(region, HazardMechanicRegistry.Wisps, args, host, out var error);

                if (id > 0)
                {
                    host.TrackRun(id);

                    // The decision was taken under the lock and the launch ran after it: a Reset or a set gone in between left this
                    // host owning nothing, so stop what it just started rather than leave it for the next pass.
                    if (!HostStillOwned(host))
                    {
                        var n = host.StopAll(env.HazardPort, "set gone");
                        log.Info($"[DRIFTTIER] summoner {site}: the set went during the launch; stopped {n} hazard run(s)");
                    }
                }
                else
                    log.Warn($"[DRIFTTIER] summoner {site}: hazard launch refused: {error}");
            }
            catch (Exception ex)
            {
                log.Error($"[DRIFTTIER] summoner {site}: the hazard launch threw", ex);
            }
        }
    }

    /// <summary>True while some set with members still standing owns <paramref name="host"/> (read under the lock).</summary>
    private bool HostStillOwned(DriftHazardHost host)
    {
        lock (sync)
            return sites.Values.Any(s => ReferenceEquals(s.HazardHost, host) && s.Members != null && s.Members.Count > 0);
    }

    /// <summary>The live hazard runs of every set (status read): "tier/site" and the run ids.</summary>
    public IReadOnlyList<(string Site, uint Instance, IReadOnlyList<int> Runs)> HazardRuns()
    {
        lock (sync)
            return sites.Values.Where(s => s.HazardHost != null)
                .Select(s => ($"{s.TierId}/{s.SiteId}", s.Instance, s.HazardHost.LiveRuns)).ToList();
    }

    private Vector2? Point(object m)
    {
        try
        {
            return env.MemberPoint(m);
        }
        catch (Exception ex)
        {
            log.Error("[DRIFTTIER] summoner: reading a member's point threw", ex);
            return null;
        }
    }

    /// <summary>A tier's dials (<see cref="DriftSummonerEnvironment.Dials"/>); the defaults when the seam throws or returns null.</summary>
    internal DriftTierDials DialsOf(string tierId)
    {
        try
        {
            return env.Dials(tierId) ?? DriftTierDials.Defaults;
        }
        catch (Exception ex)
        {
            log.Error($"[DRIFTTIER] summoner: reading the dials of {tierId} threw; using the defaults", ex);
            return DriftTierDials.Defaults;
        }
    }

    /// <summary>
    /// The set a use at <paramref name="match"/> summons: <see cref="DriftSummonerLogic.BuildPlan"/> with the tier's live boss
    /// health dial on the boss, read now (a boss already standing keeps the health it spawned with).
    /// </summary>
    public DriftSummonPlan PlanFor(DriftSummonerSiteMatch match)
        => DriftSummonerLogic.BuildPlan(match.Tier, match.Site, DialsOf(match.Tier.Id).BossHealthMult);

    /// <summary>
    /// One use at <paramref name="match"/>'s site in landblock <paramref name="instance"/>: the decision
    /// (<see cref="DriftSummonerLogic.Decide"/>) over that instance's state. On <see cref="DriftSummonDecision.Summon"/> the
    /// site is reserved (it reads busy until <see cref="Complete"/>) and <paramref name="ticket"/> is the reservation;
    /// otherwise ticket is 0.
    /// </summary>
    public DriftSummonDecision TryReserve(DriftSummonerSiteMatch match, DriftSummonPlan plan, out TimeSpan remaining, out long ticket, uint instance = 0)
    {
        ticket = 0;
        remaining = TimeSpan.Zero;

        if (match == null)
            return DriftSummonDecision.NoSite;

        var master = MasterSwitch();
        var now = env.Now();

        lock (sync)
        {
            var s = State(match.Tier.Id, match.Site.SiteId, instance);

            Observe(s, now);

            // A site with a pedestal window answers only while its window is Open; a site without one, always (as before).
            var windowOpen = match.Site.Window == null || s.Window == DriftWindowState.Open;
            var decision = DriftSummonerLogic.Decide(true, master, match.Tier.Enabled, s.Members != null || s.Ticket != 0, s.RearmAt, now, out remaining, windowOpen);

            if (decision != DriftSummonDecision.Summon)
                return decision;

            ticket = ++nextTicket;
            s.Ticket = ticket;
            s.SpawningSince = now;
            s.Plan = plan ?? PlanFor(match);
            s.Match = match;
            s.RearmAt = null;

            return decision;
        }
    }

    /// <summary>
    /// The spawn reports back, boss first. False when the reservation is no longer current (an admin reset or the timeout
    /// released it): the caller then despawns <paramref name="members"/> itself. An empty set releases the site with no cooldown.
    /// Forwards to the overload below and drops its fixtures, with a warning when there were any (a caller at a windowed site
    /// uses that overload).
    /// </summary>
    public bool Complete(string tierId, string siteId, long ticket, IReadOnlyList<object> members, uint instance = 0)
    {
        var ok = Complete(tierId, siteId, ticket, members, instance, out var fixtures);

        if (fixtures.Count > 0)
            log.Warn($"[DRIFTTIER] summoner {tierId}/{siteId} instance 0x{instance:X8}: the legacy Complete dropped {fixtures.Count} fixture(s) it should have despawned; call the overload with fixturesToDespawn");

        return ok;
    }

    /// <summary>
    /// <see cref="Complete(string, string, long, IReadOnlyList{object}, uint)"/>, plus the pedestal window: a set of one or more
    /// members at an Open window takes it to Fighting (no timer) and hands back its egg and pedestal in
    /// <paramref name="fixturesToDespawn"/> for the caller to despawn, so the fight cannot be restarted in this window. An
    /// empty set leaves the window Open (the egg stays for another try). Otherwise <paramref name="fixturesToDespawn"/> is empty.
    /// </summary>
    public bool Complete(string tierId, string siteId, long ticket, IReadOnlyList<object> members, uint instance, out IReadOnlyList<object> fixturesToDespawn)
    {
        fixturesToDespawn = Array.Empty<object>();

        lock (sync)
        {
            var s = State(tierId, siteId, instance);

            if (ticket == 0 || s.Ticket != ticket)
                return false;

            s.Ticket = 0;

            if (members == null || members.Count == 0)
            {
                s.Members = null;
                return true;
            }

            var now = env.Now();

            s.Members = members.ToList();
            s.SetId = ++nextSetId;
            s.SetAnchor = s.Plan?.Reinforcements == null ? null : AnchorOfMember(s.Members[0]);
            s.WavesCalled = 0;
            s.WaveInFlight = 0;
            s.SetExitDoor = 0;
            s.SetExitAnchor = null;
            s.SpawnedAt = now;
            s.LastActivityAt = now;
            s.BossDownAt = null;
            s.RearmFrom = null;
            s.LingerIssued = false;
            s.IdleIssued = false;
            s.TtlIssued = false;

            var next = DriftSummonerWindowRules.OnSummoned(s.Window);

            if (next != s.Window)
            {
                s.Window = next;
                s.WindowExpiresAt = null;
                s.SetExitDoor = s.WindowExitDoor;
                s.SetExitAnchor = s.WindowAnchor;
                fixturesToDespawn = TakeFixtures(s);
                log.Info($"[DRIFTTIER] summoner {tierId}/{siteId} instance 0x{instance:X8}: window fighting ({members.Count} summoned); the egg and pedestal go");
            }

            return true;
        }
    }

    /// <summary>The egg and pedestal (those attached), cleared from the state. Inside the lock.</summary>
    private static List<object> TakeFixtures(SiteState s)
    {
        var fixtures = new List<object>(2);

        if (s.Egg != null)
            fixtures.Add(s.Egg);

        if (s.Pedestal != null)
            fixtures.Add(s.Pedestal);

        s.Egg = null;
        s.Pedestal = null;
        return fixtures;
    }

    /// <summary>World-thread tick, self-rate-limited to one pass a second. Returns the members to despawn.</summary>
    public IReadOnlyList<object> Tick()
    {
        var now = env.Now();

        if (now < nextTickAt)
            return Array.Empty<object>();

        nextTickAt = now.AddSeconds(1);
        return TickAt(now);
    }

    /// <summary>
    /// One pass. Per site: release a reservation older than <see cref="SpawnTimeout"/>; observe the set; then decide, each at
    /// most once per set: the adds left <c>addsLingerSeconds</c> after the boss died; the whole set after
    /// <c>idleDespawnSeconds</c> with no damage while the boss lives (the re-arm clock starts there); and any member still
    /// alive <see cref="TtlGrace"/> past its TTL. Returns the members to despawn (the caller runs each on its landblock).
    /// </summary>
    public IReadOnlyList<object> TickAt(DateTime now)
    {
        List<object> despawn = null;

        void Take(SiteState s, IEnumerable<object> members, string why)
        {
            var alive = members.Where(m => !Destroyed(m)).ToList();

            if (alive.Count == 0)
                return;

            despawn ??= new List<object>();
            despawn.AddRange(alive);
            log.Info($"[DRIFTTIER] summoner {s.TierId}/{s.SiteId}: despawning {alive.Count} ({why})");
        }

        lock (sync)
        {
            foreach (var s in sites.Values)
            {
                if (s.Ticket != 0 && now - s.SpawningSince > SpawnTimeout)
                {
                    log.Warn($"[DRIFTTIER] summoner {s.TierId}/{s.SiteId}: the spawn never reported back; releasing the site");
                    s.Ticket = 0;
                }

                Observe(s, now);

                if (s.Members == null)
                    continue;

                var plan = s.Plan;

                if (s.BossDownAt.HasValue)
                {
                    if (!s.LingerIssued && now >= s.BossDownAt.Value.AddSeconds(plan.AddsLingerSeconds))
                    {
                        s.LingerIssued = true;
                        Take(s, s.Members.Skip(1), "adds outlived the boss");
                    }
                }
                else if (!s.IdleIssued && plan.IdleDespawnSeconds > 0 && now >= s.LastActivityAt.AddSeconds(plan.IdleDespawnSeconds))
                {
                    s.IdleIssued = true;
                    s.RearmFrom ??= now;
                    Take(s, s.Members, $"no damage for {plan.IdleDespawnSeconds} s");
                }

                if (!s.TtlIssued && now >= s.SpawnedAt.AddSeconds(plan.TimeToRot) + TtlGrace)
                {
                    s.TtlIssued = true;
                    s.RearmFrom ??= now;
                    Take(s, s.Members, "outlived its TTL");
                }
            }
        }

        return (IReadOnlyList<object>)despawn ?? Array.Empty<object>();
    }

    // ---- the exit door -------------------------------------------------------------------------------------------------

    /// <summary>
    /// Queues each door owed by an ended set on its anchor landblock (after the lock). An unloaded landblock is skipped: its
    /// door loads closed again with it.
    /// </summary>
    public void ApplyExitDoors()
    {
        List<(object Anchor, uint Guid, string Site)> due;

        lock (sync)
        {
            if (exitDoorsDue.Count == 0)
                return;

            due = exitDoorsDue.ToList();
            exitDoorsDue.Clear();
        }

        foreach (var (anchor, guid, site) in due)
        {
            try
            {
                if (!AnchorStillLoaded(anchor))
                    log.Info($"[DRIFTTIER] summoner {site}: exit door 0x{guid:X8} skipped; its landblock is gone");
                else if (!env.QueueOnAnchor(anchor, () => env.OpenExitDoor(anchor, guid)))
                    log.Warn($"[DRIFTTIER] summoner {site}: exit door 0x{guid:X8} could not be queued on its landblock");
            }
            catch (Exception ex)
            {
                log.Error($"[DRIFTTIER] summoner {site}: opening exit door 0x{guid:X8} threw", ex);
            }
        }
    }

    // ---- the reinforcement waves ---------------------------------------------------------------------------------------

    /// <summary>The wave pass, self-rate-limited to one a second: decide under the lock, then queue each call on its landblock.</summary>
    public void TickReinforcements()
    {
        var now = env.Now();

        if (now < nextWaveTickAt)
            return;

        nextWaveTickAt = now.AddSeconds(1);
        ApplyWaves(TickWavesAt(now));
    }

    /// <summary>A set still takes reinforcements: its boss stands and no despawn of it has been issued. Inside the lock.</summary>
    private bool TakesReinforcements(SiteState s)
        => s.Members != null && s.Members.Count > 0 && !s.BossDownAt.HasValue && !s.IdleIssued && !s.TtlIssued && !Dead(s.Members[0]);

    /// <summary>
    /// One wave pass. Per live set with a reinforcements block and a standing boss: every threshold newly reached is called (and
    /// never again), each wave filling only the places left under maxStanding, counting the standing minions (not dead, after
    /// index 0) and those still being spawned. A wave with no place is spent. One call per set per pass.
    /// </summary>
    internal IReadOnlyList<DriftWaveCall> TickWavesAt(DateTime now)
    {
        List<DriftWaveCall> calls = null;

        lock (sync)
        {
            foreach (var s in sites.Values)
            {
                var def = s.Plan?.Reinforcements;

                if (def == null || s.Members == null)
                    continue;

                Observe(s, now);

                if (!TakesReinforcements(s))
                    continue;

                var fraction = HealthFraction(s.Members[0]);

                if (!fraction.HasValue)
                    continue;

                var crossed = DriftSummonerLogic.WavesCrossed(def.AtBossHealth, fraction.Value);

                if (crossed <= s.WavesCalled)
                    continue;

                var adds = s.Plan.Spawns.Where(x => !x.IsBoss).ToList();
                var standing = s.Members.Skip(1).Count(m => !Dead(m)) + s.WaveInFlight;
                var spawns = new List<DriftSummonSpawn>();

                for (var wave = s.WavesCalled; wave < crossed; wave++)
                {
                    var filled = DriftSummonerLogic.WaveSpawns(adds, standing, def.MaxStanding);
                    standing += filled.Count;
                    spawns.AddRange(filled);
                }

                log.Info($"[DRIFTTIER] summoner {s.TierId}/{s.SiteId} instance 0x{s.Instance:X8}: boss at {fraction.Value.ToString("0.00", CultureInfo.InvariantCulture)}; waves {s.WavesCalled + 1}..{crossed} called, {spawns.Count} minion(s)");
                s.WavesCalled = crossed;

                if (spawns.Count == 0)
                    continue;

                s.WaveInFlight += spawns.Count;
                calls ??= new List<DriftWaveCall>();
                calls.Add(new DriftWaveCall
                {
                    TierId = s.TierId,
                    SiteId = s.SiteId,
                    Instance = s.Instance,
                    SetId = s.SetId,
                    Match = s.Match,
                    Plan = s.Plan,
                    Adds = adds,
                    Spawns = spawns,
                    Boss = s.Members[0],
                    Anchor = s.SetAnchor,
                });
            }
        }

        return (IReadOnlyList<DriftWaveCall>)calls ?? Array.Empty<DriftWaveCall>();
    }

    /// <summary>Queues each call on its anchor landblock (after the lock). A call that cannot be queued gives its places back.</summary>
    internal void ApplyWaves(IReadOnlyList<DriftWaveCall> calls)
    {
        foreach (var call in calls)
        {
            var queued = false;

            try
            {
                queued = env.QueueOnAnchor(call.Anchor, () => RunWave(call));
            }
            catch (Exception ex)
            {
                log.Error($"[DRIFTTIER] summoner {call.TierId}/{call.SiteId}: queueing a wave threw", ex);
            }

            if (queued)
                continue;

            log.Warn($"[DRIFTTIER] summoner {call.TierId}/{call.SiteId}: a wave could not be queued on its landblock; dropped");
            AttachWave(call, Array.Empty<object>());
        }
    }

    /// <summary>
    /// The anchor landblock's thread: spawns a call's minions and attaches them. Nothing is spawned when the set no longer takes
    /// them or its landblock is gone; a refused attach despawns exactly what was spawned. Never throws.
    /// </summary>
    internal void RunWave(DriftWaveCall call)
    {
        var entered = new List<object>(call.Spawns.Count);

        try
        {
            if (!StillWanted(call))
            {
                log.Info($"[DRIFTTIER] summoner {call.TierId}/{call.SiteId}: the set no longer takes its wave; nothing spawned");
                AttachWave(call, entered);
                return;
            }

            foreach (var spawn in call.Spawns)
            {
                try
                {
                    var minion = env.SpawnMinion(call, spawn);

                    if (minion != null)
                        entered.Add(minion);
                }
                catch (Exception ex)
                {
                    log.Error($"[DRIFTTIER] summoner {call.TierId}/{call.SiteId}: spawning a wave minion (wcid {spawn.Wcid}) threw", ex);
                }
            }

            if (!AttachWave(call, entered))
            {
                log.Warn($"[DRIFTTIER] summoner {call.TierId}/{call.SiteId}: the set went while its wave spawned; despawning {entered.Count}");

                foreach (var m in entered)
                    env.DespawnMember(m);

                return;
            }

            if (entered.Count == 0)
                return;

            log.Info($"[DRIFTTIER] summoner {call.TierId}/{call.SiteId}: {entered.Count} wave minion(s) arrived");

            var text = call.Plan.Reinforcements?.Text;

            if (!string.IsNullOrEmpty(text))
                env.TellNear(call.Boss, text);
        }
        catch (Exception ex)
        {
            log.Error($"[DRIFTTIER] summoner {call.TierId}/{call.SiteId}: a wave threw", ex);
        }
    }

    private bool StillWanted(DriftWaveCall call)
    {
        lock (sync)
        {
            if (!sites.TryGetValue(StateKey(call.TierId, call.SiteId, call.Instance), out var s) || s.SetId != call.SetId)
                return false;

            Observe(s, env.Now());

            return TakesReinforcements(s) && AnchorStillLoaded(call.Anchor);
        }
    }

    /// <summary>
    /// The wave reports back. True: the minions are now members of the set it was called for (linger, idle despawn, TTL, reset
    /// and "set gone" treat them like the first ones). False (the caller despawns them): that set is gone or replaced, its boss
    /// is down, or a despawn of it was already issued, which would never reach a late member.
    /// </summary>
    internal bool AttachWave(DriftWaveCall call, IReadOnlyList<object> members)
    {
        lock (sync)
        {
            if (!sites.TryGetValue(StateKey(call.TierId, call.SiteId, call.Instance), out var s) || s.SetId != call.SetId)
                return false;

            s.WaveInFlight = Math.Max(0, s.WaveInFlight - call.Spawns.Count);
            Observe(s, env.Now());

            if (!TakesReinforcements(s))
                return false;

            s.Members.AddRange(members);
            return true;
        }
    }

    private double? HealthFraction(object boss)
    {
        try
        {
            return env.MemberHealthFraction(boss);
        }
        catch (Exception ex)
        {
            log.Error("[DRIFTTIER] summoner: reading the boss's health threw; no wave this pass", ex);
            return null;
        }
    }

    private object AnchorOfMember(object member)
    {
        try
        {
            return env.AnchorOf(member);
        }
        catch (Exception ex)
        {
            log.Error("[DRIFTTIER] summoner: reading a set's landblock threw", ex);
            return null;
        }
    }

    private bool AnchorStillLoaded(object anchor)
    {
        try
        {
            return env.AnchorLoaded(anchor);
        }
        catch (Exception ex)
        {
            log.Error("[DRIFTTIER] summoner: AnchorLoaded threw for a wave; reading it as loaded", ex);
            return true;
        }
    }

    /// <summary>
    /// A wave minion's points: <paramref name="tryAt"/> gets its own entry of <paramref name="adds"/> first, then each other add
    /// once (whose point the minion then tries), until one returns a result. Null when every point refused. Pure.
    /// </summary>
    internal static T FirstThatEnters<T>(IReadOnlyList<DriftSummonSpawn> adds, DriftSummonSpawn spawn, Func<DriftSummonSpawn, T> tryAt) where T : class
    {
        var entered = tryAt(spawn);
        var own = 0;

        for (var i = 0; i < adds.Count; i++)
            if (ReferenceEquals(adds[i], spawn))
                own = i;

        for (var k = 1; entered == null && k < adds.Count; k++)
            entered = tryAt(adds[(own + k) % adds.Count]);

        return entered;
    }

    /// <summary>
    /// Admin: clears the site's reservation, live set and cooldown in every landblock instance, and releases its pedestal
    /// windows. Returns the members not yet destroyed and any window egg and pedestal, for the caller to despawn. Forwards to
    /// the overload below and drops its replays, with a warning when there were any (a caller at a windowed site uses that
    /// overload).
    /// </summary>
    public IReadOnlyList<object> Reset(string tierId, string siteId)
    {
        var alive = Reset(tierId, siteId, out var replays);

        if (replays.Count > 0)
            log.Warn($"[DRIFTTIER] summoner {tierId}/{siteId}: the legacy Reset dropped {replays.Count} held signal(s) it should have replayed ({string.Join(", ", replays.Select(r => r.Signal))}); call the overload with replays");

        return alive;
    }

    /// <summary><see cref="Reset(string, string)"/>, plus the held signals each released window hands back to replay.</summary>
    public IReadOnlyList<object> Reset(string tierId, string siteId, out IReadOnlyList<DriftSignalReplay> replays)
    {
        var tick = new DriftWindowTick();

        lock (sync)
        {
            var alive = new List<object>();

            foreach (var s in StatesOf(tierId, siteId))
            {
                if (s.Members != null)
                    alive.AddRange(s.Members.Where(m => !Destroyed(m)));

                s.Ticket = 0;
                s.Members = null;
                s.RearmAt = null;
                OweExitDoor(s);

                ReleaseWindow(s, tick, "admin reset");
            }

            alive.AddRange(tick.Despawn);
            replays = tick.Replays;
            return alive;
        }
    }

    /// <summary>The cooldown end of a site in one instance, or null (test and status read).</summary>
    public DateTime? RearmAtOf(string tierId, string siteId, uint instance = 0)
    {
        lock (sync)
            return sites.TryGetValue(StateKey(tierId, siteId, instance), out var s) ? s.RearmAt : null;
    }

    // ---- the pedestal window ------------------------------------------------------------------------------------------

    /// <summary>The window state of a site in one instance (Closed when it has none or never opened).</summary>
    public DriftWindowState WindowStateOf(string tierId, string siteId, uint instance = 0)
    {
        lock (sync)
            return sites.TryGetValue(StateKey(tierId, siteId, instance), out var s) ? s.Window : DriftWindowState.Closed;
    }

    /// <summary>
    /// A creature of <paramref name="wcid"/> died in <paramref name="cell"/> of landblock instance <paramref name="instance"/>.
    /// Every site of an ENABLED tier whose window opens on that wcid, in that landblock, goes Closed -> Open (with the master
    /// switch on): its holdEvents are locked under the window's holder and stopped, its holdSignals are held in that instance,
    /// and its timer is set to openSeconds. A window already Open, Fighting or in Afterglow is unchanged (one Drift fight per
    /// retail kill). Returns the windows that opened: the caller spawns each egg and pedestal and calls
    /// <see cref="AttachFixtures"/>. <paramref name="anchor"/> is the landblock (AnchorLoaded's handle, and the replays').
    /// A death that finds the window Fighting or in Afterglow is told to the players near <paramref name="fallen"/> (the dead
    /// creature; null tells nobody), after the lock: <see cref="NoStoneLine"/>. An Open window's stone already stands, so nothing is told.
    /// </summary>
    public IReadOnlyList<DriftWindowOpening> OnRetailDeath(DriftTierStore store, uint wcid, uint cell, uint instance, object anchor, object fallen = null)
    {
        if (store == null || wcid == 0 || !MasterSwitch())
            return Array.Empty<DriftWindowOpening>();

        var landblock = cell >> 16;
        var now = env.Now();
        List<DriftWindowOpening> opened = null;
        string noStone = null;

        lock (sync)
        {
            foreach (var tier in store.Tiers)
            {
                if (tier == null || !tier.Enabled)
                    continue;

                foreach (var site in tier.SummonerSites ?? new List<DriftTierSummonerSiteDef>())
                {
                    var w = site?.Window;

                    if (w == null || w.OpenOnDeathOfWcid != wcid || site.Position == null || site.Position.Cell >> 16 != landblock)
                        continue;

                    var s = State(tier.Id, site.SiteId, instance);
                    var next = DriftSummonerWindowRules.OnRetailDeath(s.Window);

                    if (next == s.Window)
                    {
                        log.Info($"[DRIFTTIER] summoner {tier.Id}/{site.SiteId} instance 0x{instance:X8}: retail {wcid} died with the window {s.Window}; one fight per kill, unchanged");

                        noStone ??= NoStoneLine(s.Window, (s.WindowExpiresAt ?? now) - now);
                        continue;
                    }

                    var holder = DriftWindowKeys.Holder(tier.Id, site.SiteId, instance);

                    s.Window = next;
                    s.WindowExpiresAt = now.AddSeconds(w.OpenSeconds);
                    s.WindowGeneration = ++nextWindowGeneration;
                    s.WindowAnchor = anchor;
                    s.WindowLandblock = (ushort)landblock;
                    s.WindowOpenSeconds = w.OpenSeconds;
                    s.WindowExitDoor = w.ExitDoorGuid;
                    s.WindowEvents = (w.HoldEvents ?? new List<string>()).Where(e => !string.IsNullOrWhiteSpace(e)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    s.Egg = null;
                    s.Pedestal = null;

                    // As DriftTierManager.Arm does for a tier's retailLock: probe, lock, then stop, all inside the lock.
                    foreach (var e in s.WindowEvents)
                    {
                        var wasOn = Probe(() => env.IsEventOn(e), $"{holder}: reading retail event {e}");
                        env.EventLock?.Lock(e, holder, wasOn);
                        Call(() => env.StopEvent(e), $"{holder}: stopping retail event {e}");
                    }

                    env.SignalHold?.Hold(s.WindowLandblock, instance, holder, w.HoldSignals);

                    log.Info($"[DRIFTTIER] summoner {tier.Id}/{site.SiteId} instance 0x{instance:X8}: retail {wcid} died; window open until {s.WindowExpiresAt:O} (generation {s.WindowGeneration}), holding [{string.Join(", ", s.WindowEvents)}] and signals [{string.Join(", ", w.HoldSignals ?? new List<string>())}]");

                    opened ??= new List<DriftWindowOpening>();
                    opened.Add(new DriftWindowOpening(tier.Id, site.SiteId, instance, s.WindowGeneration, w.EggPosition, w.PedestalPosition, anchor, DriftSummonerTextsDef.AppearedOf(site), w.OpenSeconds));
                }
            }
        }

        // One line per death, and none when another site opened for it: a stone does rise then.
        if (fallen != null && noStone != null && opened == null)
            Call(() => env.TellNear(fallen, noStone), $"retail {wcid}: telling the players no stone rises");

        return (IReadOnlyList<DriftWindowOpening>)opened ?? Array.Empty<DriftWindowOpening>();
    }

    /// <summary>
    /// Why a retail death brings no stone, for the players near it; null when it opens the window or the stone already stands. The
    /// time is at least 1 s: a window past its timer is still in Afterglow until the next window pass closes it.
    /// </summary>
    internal static string NoStoneLine(DriftWindowState state, TimeSpan remaining) => state switch
    {
        DriftWindowState.Fighting => DriftSummonerTextsDef.NoStoneFighting,
        DriftWindowState.Afterglow => DriftSummonerTextsDef.NoStoneClosing.Replace("{time}", DriftSummonerLogic.FormatRemaining(remaining.TotalSeconds < 1 ? TimeSpan.FromSeconds(1) : remaining)),
        _ => null,
    };

    /// <summary>
    /// The egg and pedestal spawned for the opening of <paramref name="generation"/>. False (the caller destroys them) when that
    /// window is no longer Open in that generation, or already has its fixtures.
    /// </summary>
    public bool AttachFixtures(string tierId, string siteId, uint instance, long generation, object egg, object pedestal)
    {
        lock (sync)
        {
            if (!sites.TryGetValue(StateKey(tierId, siteId, instance), out var s))
                return false;

            if (s.Window != DriftWindowState.Open || s.WindowGeneration != generation || s.Egg != null || s.Pedestal != null)
                return false;

            s.Egg = egg;
            s.Pedestal = pedestal;
            return true;
        }
    }

    /// <summary>The line told when an opening's egg rises: its template with {time} = how long the window stays open.</summary>
    internal static string AppearedLine(DriftWindowOpening o)
        => o.AppearedText.Replace("{time}", DriftSummonerLogic.FormatRemaining(TimeSpan.FromSeconds(o.OpenSeconds)));

    /// <summary>
    /// <see cref="AttachFixtures"/> for an opening and, only when it accepts, its appeared line to the players near the egg
    /// (AttachFixtures accepts once per generation, so once per opening). A throwing send is logged and swallowed: the egg
    /// stands and the window stays open. Returns what AttachFixtures returned.
    /// </summary>
    internal bool AttachAndAnnounce(DriftWindowOpening o, object egg, object pedestal)
    {
        if (!AttachFixtures(o.TierId, o.SiteId, o.Instance, o.Generation, egg, pedestal))
            return false;

        Call(() => env.TellNear(egg, AppearedLine(o)), $"{o.TierId}/{o.SiteId}: telling the players the egg appeared");
        return true;
    }

    /// <summary>
    /// One window pass (the world thread). Per window not Closed: the master switch off, or its anchor landblock no longer
    /// loaded, releases it at once (an unloaded anchor without replays); otherwise the set is observed (Fighting -> Afterglow)
    /// and an Open or Afterglow window past its timer releases. An Open window waits while a summon it accepted is still
    /// spawning (up to <see cref="SpawnTimeout"/>), so a set never spawns into a window that already closed. Returns the
    /// effects for the caller to run after the lock: despawns, and replays.
    /// </summary>
    public DriftWindowTick TickWindowsAt(DateTime now)
    {
        var master = MasterSwitch();
        var tick = new DriftWindowTick();

        lock (sync)
        {
            foreach (var s in sites.Values)
            {
                if (s.Window == DriftWindowState.Closed)
                    continue;

                if (!master)
                {
                    ReleaseWindow(s, tick, "drift_tiers_enabled is off");
                    continue;
                }

                if (!AnchorIsLoaded(s))
                {
                    ReleaseWindow(s, tick, "its landblock unloaded", anchorLoaded: false);
                    continue;
                }

                Observe(s, now);

                if (s.Window == DriftWindowState.Open && s.Ticket != 0 && now - s.SpawningSince <= SpawnTimeout)
                    continue;

                if (DriftSummonerWindowRules.Expired(s.Window, s.WindowExpiresAt, now))
                    ReleaseWindow(s, tick, $"{s.Window} timer ran out");
            }
        }

        return tick;
    }

    /// <summary>
    /// The opening of <paramref name="generation"/> got no egg (its wcid would not create or enter, or spawning threw): while
    /// that generation is still Open it releases at once ("no egg"), so retail is never held with nothing to use. Any other
    /// state or generation is a no-op. Returns the effects for the caller to run after the lock.
    /// </summary>
    public DriftWindowTick AbandonWindow(string tierId, string siteId, uint instance, long generation)
    {
        var tick = new DriftWindowTick();

        lock (sync)
        {
            if (sites.TryGetValue(StateKey(tierId, siteId, instance), out var s) && s.Window == DriftWindowState.Open && s.WindowGeneration == generation)
                ReleaseWindow(s, tick, "no egg");
        }

        return tick;
    }

    /// <summary>
    /// A store reload: every window whose tier is gone or disabled, whose site is gone, or whose site no longer has a window,
    /// releases at once. A window whose site is still there keeps running on what it captured when it opened.
    /// </summary>
    public DriftWindowTick OnStoreReplaced(DriftTierStore store)
    {
        var tick = new DriftWindowTick();

        lock (sync)
        {
            foreach (var s in sites.Values)
            {
                if (s.Window == DriftWindowState.Closed)
                    continue;

                var tier = store?.Get(s.TierId);
                var site = tier?.SummonerSites?.FirstOrDefault(x => x != null && string.Equals(x.SiteId, s.SiteId, StringComparison.OrdinalIgnoreCase));

                if (tier == null || !tier.Enabled || site?.Window == null)
                    ReleaseWindow(s, tick, tier == null ? "the reload removed its tier" : !tier.Enabled ? "the reload disabled its tier" : "the reload removed its site or window");
            }
        }

        return tick;
    }

    /// <summary>
    /// The one release of a window, inside the lock; a Closed window is a no-op, so every exit path releases at most once.
    /// Unlocks each held event and restarts it when retail wanted it (DriftTierManager.ShouldRestart); lifts the signal hold
    /// and adds its records to the replays (only when the anchor is still loaded); adds any egg and pedestal to the despawns;
    /// and closes the window.
    /// </summary>
    private void ReleaseWindow(SiteState s, DriftWindowTick tick, string why, bool? anchorLoaded = null)
    {
        if (s.Window == DriftWindowState.Closed)
            return;

        var holder = DriftWindowKeys.Holder(s.TierId, s.SiteId, s.Instance);
        var from = s.Window;
        var restarted = new List<string>();

        foreach (var e in s.WindowEvents ?? new List<string>())
        {
            var release = env.EventLock?.Unlock(e, holder) ?? new DriftTierEventRelease(true, false, false);

            if (DriftTierManager.ShouldRestart(release, false))
            {
                Call(() => env.StartEvent(e), $"{holder}: restarting retail event {e}");
                restarted.Add(e);
            }
        }

        var records = env.SignalHold?.Release(s.WindowLandblock, s.Instance, holder) ?? Array.Empty<(uint, string)>();
        var replay = anchorLoaded ?? AnchorIsLoaded(s);

        if (replay)
        {
            foreach (var (emitter, signal) in records)
                tick.Replays.Add(new DriftSignalReplay(s.WindowLandblock, s.Instance, emitter, signal, s.WindowAnchor));
        }

        var fixtures = TakeFixtures(s);
        tick.Despawn.AddRange(fixtures);

        s.Window = DriftWindowState.Closed;
        s.WindowExpiresAt = null;
        s.WindowAnchor = null;
        s.WindowEvents = null;

        log.Info($"[DRIFTTIER] summoner {s.TierId}/{s.SiteId} instance 0x{s.Instance:X8}: window released from {from} ({why}); restarted [{string.Join(", ", restarted)}], {(replay ? $"{records.Count} signal(s) to replay" : $"{records.Count} signal(s) dropped (anchor unloaded)")}, {fixtures.Count} fixture(s) to despawn");
    }

    /// <summary>AnchorLoaded for a window's anchor. A throwing probe reads as loaded: the window then still releases on its timer.</summary>
    private bool AnchorIsLoaded(SiteState s)
    {
        try
        {
            return env.AnchorLoaded(s.WindowAnchor);
        }
        catch (Exception ex)
        {
            log.Error($"[DRIFTTIER] summoner {s.TierId}/{s.SiteId}: AnchorLoaded threw; reading it as loaded", ex);
            return true;
        }
    }

    private static bool Probe(Func<bool> read, string what)
    {
        try
        {
            return read();
        }
        catch (Exception ex)
        {
            log.Error($"[DRIFTTIER] summoner {what} threw; reading it as false", ex);
            return false;
        }
    }

    private static void Call(Action action, string what)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            log.Error($"[DRIFTTIER] summoner {what} threw", ex);
        }
    }

    /// <summary>One line per site of every loaded tier, for /drifttier summoners.</summary>
    public IReadOnlyList<string> SiteLines(DriftTierStore store)
    {
        var lines = new List<string>();
        var now = env.Now();

        lock (sync)
        {
            foreach (var tier in (store ?? DriftTierStore.Empty).Tiers)
            {
                foreach (var site in tier.SummonerSites ?? new List<DriftTierSummonerSiteDef>())
                {
                    var p = site.Position;
                    var head = $"{tier.Id}/{site.SiteId}{(tier.Enabled ? "" : tier.HeldReason != null ? " [" + tier.HeldReason + "]" : " [draft]")} at 0x{p?.Cell ?? 0:X8} [{p?.X.ToString("0.0", CultureInfo.InvariantCulture)} {p?.Y.ToString("0.0", CultureInfo.InvariantCulture)} {p?.Z.ToString("0.0", CultureInfo.InvariantCulture)}]";
                    var states = StatesOf(tier.Id, site.SiteId).OrderBy(v => v.Instance).ToList();

                    if (states.Count == 0)
                    {
                        lines.Add($"{head}: ready");
                        continue;
                    }

                    foreach (var s in states)
                    {
                        Observe(s, now);

                        string state;

                        if (s.Ticket != 0)
                            state = "spawning";
                        else if (s.Members != null)
                            state = $"live set, {s.Members.Count(m => !Destroyed(m))}/{s.Members.Count} standing" +
                                    (s.BossDownAt.HasValue
                                        ? $", boss down, re-arms {DriftSummonerLogic.FormatRemaining(s.RearmFrom.Value.AddSeconds(s.Plan.RearmSeconds) - now)} after the adds go"
                                        : $", idle {(int)(now - s.LastActivityAt).TotalSeconds} s of {s.Plan.IdleDespawnSeconds}, TTL ends in {DriftSummonerLogic.FormatRemaining(s.SpawnedAt.AddSeconds(s.Plan.TimeToRot) - now)}");
                        else if (s.RearmAt.HasValue && now < s.RearmAt.Value)
                            state = $"cooldown, re-arms in {DriftSummonerLogic.FormatRemaining(s.RearmAt.Value - now)}";
                        else
                            state = "ready";

                        lines.Add($"{head} instance 0x{s.Instance:X8}: {state}{WindowText(s, now)}");
                    }
                }
            }
        }

        return lines;
    }

    /// <summary>The window part of a site line: empty while Closed. Inside the lock.</summary>
    private static string WindowText(SiteState s, DateTime now)
    {
        switch (s.Window)
        {
            case DriftWindowState.Open:
                return $"; window open, closes in {DriftSummonerLogic.FormatRemaining((s.WindowExpiresAt ?? now) - now)}" + (s.Egg == null ? " (no egg)" : "");
            case DriftWindowState.Fighting:
                return "; window fighting";
            case DriftWindowState.Afterglow:
                return $"; window afterglow, closes in {DriftSummonerLogic.FormatRemaining((s.WindowExpiresAt ?? now) - now)}";
            default:
                return "";
        }
    }

    public bool MasterSwitch()
    {
        try
        {
            return env.Enabled();
        }
        catch (Exception ex)
        {
            log.Error("[DRIFTTIER] summoner: reading drift_tiers_enabled threw; treating it as off", ex);
            return false;
        }
    }

    // ---- the live instance -------------------------------------------------------------------------------------------

    /// <summary>
    /// The real world: the tier manager's switch; liveness is IsDestroyed; the boss is down once dead or destroyed; the latest
    /// damage is the newest damage entry in the creature's DamageHistory. The window holds its events in the same
    /// DriftTierEventLock.Live that EventManager consults, and its signals in the DriftSignalHold.Live that Landblock.EmitSignal
    /// consults, exactly as DriftTierManager.LiveEnvironment wires EventManager and the anchor.
    /// </summary>
    public static DriftSummonerEnvironment LiveEnvironment() => new DriftSummonerEnvironment
    {
        Now = () => DateTime.UtcNow,
        Enabled = () => DriftTierManager.Live?.MasterSwitch() ?? false,
        MemberDestroyed = h => h is not WorldObject wo || wo.IsDestroyed,
        MemberDead = h => h is not WorldObject wo || wo.IsDestroyed || (wo is Creature c && c.IsDead),
        LastDamagedAt = h => h is Creature c ? LastDamageTime(c) : null,
        IsEventOn = name => EventManager.GetEventStatus(name) == ACE.Entity.Enum.GameEventState.On,
        EventLock = DriftTierEventLock.Live,
        SignalHold = DriftSignalHold.Live,
        StopEvent = name => EventManager.StopEvent(name, null, null),
        StartEvent = name => EventManager.StartEvent(name, null, null),
        AnchorLoaded = h => h is Landblock lb && LandblockManager.IsCurrentInstance(lb),
        Dials = DriftTierTunables.Read,
        MemberPoint = h => h is WorldObject wo && !wo.IsDestroyed && wo.Location != null ? new Vector2(wo.Location.PositionX, wo.Location.PositionY) : null,
        HazardPort = LiveDriftHazardPort.Instance,
        MemberHealthFraction = HealthFractionOf,
        AnchorOf = h => (h as WorldObject)?.CurrentLandblock,
        QueueOnAnchor = QueueOnLandblock,
        SpawnMinion = SpawnWaveMinion,
        DespawnMember = Despawn,
        TellNear = TellPlayersNear,
        OpenExitDoor = OpenExitDoorOn,
    };

    private static void OpenExitDoorOn(object anchor, uint guid)
        => OpenExit((anchor as Landblock)?.GetObject(new ACE.Entity.ObjectGuid(guid), false), guid);

    /// <summary>Opens <paramref name="found"/> when it is a Door; else one warning and nothing.</summary>
    internal static bool OpenExit(WorldObject found, uint guid)
    {
        if (found is not Door door)
        {
            log.Warn($"[DRIFTTIER] summoner: exit door 0x{guid:X8} is {(found == null ? "not on its landblock" : "not a Door")}; nothing done");
            return false;
        }

        door.OpenAndRestartTimer();
        return true;
    }

    private static double? HealthFractionOf(object member)
        => member is Creature c && !c.IsDestroyed && c.Health.MaxValue > 0 ? (double)c.Health.Current / c.Health.MaxValue : null;

    private static bool QueueOnLandblock(object anchor, Action action)
    {
        if (anchor is not Landblock lb)
            return false;

        lb.EnqueueAction(new ActionEventDelegate(action));
        return true;
    }

    /// <summary>
    /// One wave minion, through the opening adds' own path (<see cref="Create"/>: scale, <see cref="PrepareSpawn"/>, EnterWorld), at
    /// its own point, then each other add point once. Null (warned) when none took it.
    /// </summary>
    private static object SpawnWaveMinion(DriftWaveCall call, DriftSummonSpawn spawn)
    {
        var creature = FirstThatEnters(call.Adds, spawn, point => Create(call.Match, spawn, call.Plan, FirstPositionOf(call.Match.Site, point, call.Instance)));

        if (creature == null)
            log.Warn($"[DRIFTTIER] summoner {call.Match.Key}: wave wcid {spawn.Wcid} would not enter at any add point; skipped");

        return creature;
    }

    private static void TellPlayersNear(object boss, string text)
    {
        if (boss is WorldObject wo && !wo.IsDestroyed)
            wo.EnqueueBroadcast(new GameMessageSystemChat(text, ChatMessageType.Broadcast), WorldObject.LocalBroadcastRange);
    }

    /// <summary>
    /// The newest damage entry's time in <paramref name="creature"/>'s DamageHistory (Amount below 0, the DamageHistory.LastDamager
    /// convention). Read from the world thread while the landblock thread may append, so it walks the log by index from the end
    /// with every read bounds-checked, and gives up (null) rather than throw.
    /// </summary>
    internal static DateTime? LastDamageTime(Creature creature)
    {
        try
        {
            var log = creature?.DamageHistory?.Log;

            if (log == null)
                return null;

            for (var i = log.Count - 1; i >= 0 && i < log.Count; i--)
            {
                var entry = log[i];

                if (entry != null && entry.Amount < 0)
                    return entry.Time;
            }
        }
        catch (Exception)
        {
            // a concurrent prune moved the list under us; the next tick reads it again
        }

        return null;
    }

    public static DriftSummoner Live { get; } = new DriftSummoner(LiveEnvironment());

    /// <summary>The window tick's own one-pass-a-second limit (world thread only, like Tick's).</summary>
    private static DateTime nextWindowTickAt = DateTime.MinValue;

    /// <summary>
    /// The world-thread tick (DriftTierManager.TickLive). Five passes, in order: the set pass (despawns, on their own landblocks,
    /// what the set tick returns); the window pass, at most once a second (after the set pass, so a set that ended this pass
    /// already took its window to Afterglow), applying its despawns and replays; the site hazards; the reinforcement waves; and
    /// the exit doors owed by sets that ended.
    /// </summary>
    public static void TickLive()
    {
        // Each pass is isolated. Above all, a throwing set pass must never skip the window pass, or retail stays held (door and wave 1).
        DriftTierManager.RunIsolated("summoner set tick", () =>
        {
            foreach (var m in Live.Tick())
                Despawn(m);
        });

        DriftTierManager.RunIsolated("summoner window tick", () =>
        {
            var now = Live.env.Now();

            if (now < nextWindowTickAt)
                return;

            nextWindowTickAt = now.AddSeconds(1);
            ApplyWindowEffects(Live.TickWindowsAt(now));
        });

        // The third isolated pass: the site hazards (a throwing hazard pass never skips the set or window passes, nor they it).
        DriftTierManager.RunIsolated("summoner hazard tick", () => Live.TickHazards());

        // The fourth: the reinforcement waves (decided here, spawned on each set's landblock).
        DriftTierManager.RunIsolated("summoner reinforcement tick", () => Live.TickReinforcements());

        // The fifth: exit doors owed by sets that ended (this pass or a command's).
        DriftTierManager.RunIsolated("summoner exit door tick", () => Live.ApplyExitDoors());
    }

    /// <summary>
    /// Runs a window pass's effects, after the summoner lock: each despawn on its own landblock's queue, and each replay on
    /// its anchor landblock's queue. Any thread. Never throws.
    /// </summary>
    internal static void ApplyWindowEffects(DriftWindowTick tick)
    {
        if (tick == null || tick.IsEmpty)
            return;

        try
        {
            foreach (var m in tick.Despawn)
                Despawn(m);

            foreach (var r in tick.Replays)
                Replay(r);
        }
        catch (Exception ex)
        {
            log.Error("[DRIFTTIER] summoner: applying a window pass's effects threw", ex);
        }
    }

    /// <summary>
    /// Sends a held signal again once its window released: on the anchor landblock's queue, from the emitter recorded when it
    /// was dropped (the retail watcher, so the distance check at delivery is the one retail would have made). The hold is
    /// already lifted, so EmitSignal delivers it. A gone emitter or a non-landblock anchor is logged and dropped.
    /// </summary>
    internal static void Replay(DriftSignalReplay r)
    {
        if (r == null)
            return;

        if (r.Anchor is not Landblock lb)
        {
            log.Warn($"[DRIFTTIER] summoner: replay of {r.Signal} from 0x{r.EmitterGuid:X8} on 0x{r.Landblock:X4} instance 0x{r.Instance:X8} has no landblock anchor; dropped");
            return;
        }

        lb.EnqueueAction(new ActionEventDelegate(() =>
        {
            var e = lb.GetObject(r.EmitterGuid);

            if (e != null)
                lb.EmitSignal(e, r.Signal);
            else
                log.Warn($"[DRIFTTIER] summoner: replay of {r.Signal} on 0x{r.Landblock:X4} instance 0x{r.Instance:X8}: emitter 0x{r.EmitterGuid:X8} is gone; dropped");
        }));

        log.Info($"[DRIFTTIER] summoner: replaying {r.Signal} from 0x{r.EmitterGuid:X8} on 0x{r.Landblock:X4} instance 0x{r.Instance:X8}");
    }

    /// <summary>The store reload's window pass (DriftTierManager.ReloadLive): releases windows the new store dropped, then runs the effects.</summary>
    public static void ApplyStoreReplacedLive(DriftTierStore store)
    {
        try
        {
            ApplyWindowEffects(Live.OnStoreReplaced(store));
        }
        catch (Exception ex)
        {
            log.Error("[DRIFTTIER] summoner: the store reload's window pass threw", ex);
        }
    }

    // ---- the pedestal window, live -----------------------------------------------------------------------------------

    /// <summary>The pedestal the window spawns beside the egg (registry wcid-1008751.tsv).</summary>
    public const uint PedestalWcid = 1008751;

    /// <summary>How long after the summon flare the egg and pedestal go, so the flare is seen first.</summary>
    public const double FixtureDespawnDelaySeconds = 2.0;

    private static readonly HashSet<uint> NoWatches = new HashSet<uint>();

    /// <summary>Every loaded enabled tier's window openOnDeathOfWcid; replaced whole (never mutated) by RebuildWatches.</summary>
    private static volatile HashSet<uint> watched = NoWatches;

    /// <summary>The death hook's fast path: one volatile read and a set lookup, no lock. Any thread.</summary>
    internal static bool Watches(uint wcid) => wcid != 0 && watched.Contains(wcid);

    /// <summary>Rebuilds the watched wcids from <paramref name="store"/> (WarmLevels: at store load and reload).</summary>
    internal static void RebuildWatches(DriftTierStore store)
    {
        var next = new HashSet<uint>(
            (store ?? DriftTierStore.Empty).Tiers
                .Where(t => t != null && t.Enabled)
                .SelectMany(t => t.SummonerSites ?? new List<DriftTierSummonerSiteDef>())
                .Select(site => site?.Window?.OpenOnDeathOfWcid ?? 0)
                .Where(wcid => wcid != 0));

        watched = next.Count == 0 ? NoWatches : next;
    }

    /// <summary>
    /// Creature.Die's hook (after WorldEventHooks.OnCreatureDied, before EmoteManager.OnDeath, so the hold exists before the
    /// retail BossDead signal goes out). A creature whose wcid no loaded window watches returns at once, without the summoner
    /// lock. Otherwise the windows that open (DriftSummoner.OnRetailDeath, on this landblock instance) spawn their egg and
    /// pedestal on this landblock's queue. Runs on the dying creature's landblock thread. Never throws.
    /// </summary>
    public static void OnCreatureDiedLive(Creature c)
    {
        if (c == null || !Watches(c.WeenieClassId))
            return;

        try
        {
            var landblock = c.CurrentLandblock;
            var loc = c.Location;

            if (landblock == null || loc == null)
            {
                log.Warn($"[DRIFTTIER] summoner: watched wcid {c.WeenieClassId} 0x{c.Guid.Full:X8} died with no landblock or location; no window opens");
                return;
            }

            var openings = Live.OnRetailDeath(DriftTierManager.Live?.Store, c.WeenieClassId, loc.Cell, loc.Instance, landblock, c);

            foreach (var o in openings)
                landblock.EnqueueAction(new ActionEventDelegate(() => SpawnFixtures(landblock, o)));
        }
        catch (Exception ex)
        {
            log.Error($"[DRIFTTIER] summoner: the window hook threw for wcid {c.WeenieClassId} 0x{c.Guid.Full:X8}", ex);
        }
    }

    /// <summary>
    /// The opening's landblock thread: creates the egg and pedestal and hands them to AttachAndAnnounce. A refused attach (the
    /// window closed, or reopened in a newer generation, before this ran) destroys both. No egg (or a throw) abandons the
    /// window at once (AbandonWindow), so retail is never held with nothing to use. Never throws.
    /// </summary>
    private static void SpawnFixtures(Landblock landblock, DriftWindowOpening o)
    {
        WorldObject egg = null;
        WorldObject pedestal = null;

        try
        {
            egg = CreateFixture(o, SummonerWcid, o.EggPosition, "egg");

            if (egg == null)
            {
                log.Error($"[DRIFTTIER] summoner {o.TierId}/{o.SiteId} instance 0x{o.Instance:X8}: no egg for window generation {o.Generation}; releasing the window");
                ApplyWindowEffects(Live.AbandonWindow(o.TierId, o.SiteId, o.Instance, o.Generation));
                return;
            }

            pedestal = CreateFixture(o, PedestalWcid, o.PedestalPosition, "pedestal");

            if (!Live.AttachAndAnnounce(o, egg, pedestal))
            {
                log.Info($"[DRIFTTIER] summoner {o.TierId}/{o.SiteId} instance 0x{o.Instance:X8}: window generation {o.Generation} no longer open; its egg and pedestal go");
                egg?.Destroy();
                pedestal?.Destroy();
                return;
            }

            log.Info($"[DRIFTTIER] summoner {o.TierId}/{o.SiteId} instance 0x{o.Instance:X8}: egg 0x{egg.Guid.Full:X8}, pedestal {(pedestal == null ? "missing" : $"0x{pedestal.Guid.Full:X8}")} (generation {o.Generation}, landblock 0x{landblock?.Id.Raw ?? 0:X8})");
        }
        catch (Exception ex)
        {
            log.Error($"[DRIFTTIER] summoner {o?.TierId}/{o?.SiteId}: spawning the egg and pedestal threw", ex);

            if (egg != null && !egg.IsDestroyed)
                egg.Destroy();

            if (pedestal != null && !pedestal.IsDestroyed)
                pedestal.Destroy();

            ApplyWindowEffects(Live.AbandonWindow(o?.TierId, o?.SiteId, o?.Instance ?? 0, o?.Generation ?? 0));
        }
    }

    /// <summary>One window fixture: create, stamp (<see cref="PrepareFixture"/>), then EnterWorld. Null (logged) when nothing entered.</summary>
    private static WorldObject CreateFixture(DriftWindowOpening o, uint wcid, ThreadDungeons.Defs.DungeonSpawnPointDef p, string what)
    {
        if (p == null)
        {
            log.Error($"[DRIFTTIER] summoner {o.TierId}/{o.SiteId}: the window has no {what} position");
            return null;
        }

        var wo = WorldObjectFactory.CreateNewWorldObject(wcid);

        if (wo == null)
        {
            log.Error($"[DRIFTTIER] summoner {o.TierId}/{o.SiteId}: {what} wcid {wcid} is not in the world database");
            return null;
        }

        PrepareFixture(wo, PositionFor(p, Vector2.Zero, o.Instance));

        if (!wo.EnterWorld())
        {
            log.Warn($"[DRIFTTIER] summoner {o.TierId}/{o.SiteId}: {what} wcid {wcid} would not enter the world at {wo.Location?.ToLOCString()}");
            wo.Destroy();
            return null;
        }

        return wo;
    }

    /// <summary>
    /// The stamps a window fixture gets BEFORE EnterWorld (the PvpLiveAdapters zone-marker recipe): the position, TimeToRot -1
    /// so the heartbeat never rots it mid-window (the default 300 s would match openSeconds), and IsTransientSpawn so no save
    /// keeps it across a restart.
    /// </summary>
    internal static void PrepareFixture(WorldObject wo, Position at)
    {
        wo.Location = at;
        wo.TimeToRot = -1;
        wo.IsTransientSpawn = true;
    }

    /// <summary>Despawns <paramref name="fixtures"/> after <paramref name="seconds"/> (each on its own landblock).</summary>
    private static void DespawnAfter(IReadOnlyList<object> fixtures, double seconds)
    {
        if (fixtures == null || fixtures.Count == 0)
            return;

        var chain = new ActionChain();
        chain.AddDelaySeconds(seconds);
        chain.AddAction(WorldManager.ActionQueue, () =>
        {
            foreach (var f in fixtures)
                Despawn(f);
        });
        chain.EnqueueChain();
    }

    /// <summary>
    /// GenericObject.ActOnUse's hook: true (handled) for the Drift Summoner wcid, false for every other object (one compare).
    /// </summary>
    public static bool TryHandleUse(WorldObject summoner, Player player)
    {
        if (summoner == null || summoner.WeenieClassId != SummonerWcid)
            return false;

        try
        {
            HandleUse(summoner, player);
        }
        catch (Exception ex)
        {
            log.Error($"[DRIFTTIER] summoner 0x{summoner.Guid.Full:X8}: use by {player?.Name} threw", ex);
        }

        return true;
    }

    private static void Tell(Player player, string text)
    {
        if (!string.IsNullOrEmpty(text))
            player?.Session?.Network.EnqueueSend(new GameMessageSystemChat(text, ChatMessageType.Broadcast));
    }

    private static void HandleUse(WorldObject summoner, Player player)
    {
        var loc = summoner.Location;
        var store = DriftTierManager.Live?.Store ?? DriftTierStore.Empty;
        var match = loc == null ? null : DriftSummonerLogic.ResolveSite(store.Tiers, loc.Cell, loc.Pos);

        if (match == null)
        {
            log.Warn($"[DRIFTTIER] summoner 0x{summoner.Guid.Full:X8} at {loc?.ToLOCString()} used by {player?.Name}: no tier lists a site within {DriftSummonerLogic.SiteRadiusMetres} m in its landblock");
            Tell(player, NoSiteLine);
            return;
        }

        var plan = Live.PlanFor(match);
        var instance = loc.Instance;
        var decision = Live.TryReserve(match, plan, out var remaining, out var ticket, instance);

        if (decision != DriftSummonDecision.Summon)
        {
            Tell(player, DriftSummonerLogic.ReplyFor(decision, match.Site, player?.Name, remaining));
            log.Debug($"[DRIFTTIER] summoner {match.Key} (instance 0x{instance:X8}) used by {player?.Name}: {decision}");
            return;
        }

        var landblock = summoner.CurrentLandblock;

        if (landblock == null)
        {
            Live.Complete(match.Tier.Id, match.Site.SiteId, ticket, Array.Empty<object>(), instance, out _);
            Tell(player, FailedLine);
            return;
        }

        // Normally a memo hit: DriftTierManager warms every loaded tier's levels at store load and reload (WarmLevels), off
        // this landblock thread. Kept so a level that somehow missed that warm still builds before the spawn action runs.
        foreach (var level in plan.Spawns.Select(s => s.Level).Distinct())
            PinnacleScaling.Warm(level, match.Tier.ScalingOptions);

        var starter = player?.Name;

        landblock.EnqueueAction(new ActionEventDelegate(() => SpawnSet(match, plan, ticket, instance, summoner, player)));

        log.Info($"[DRIFTTIER] summoner {match.Key} (instance 0x{instance:X8}) used by {starter}: summoning boss {match.Site.BossWcid} L{match.Site.BossLevel} + {match.Site.AddCount} x [{string.Join(",", match.Site.AllAddWcids().Distinct())}] L{match.Site.AddLevel}");
    }

    /// <summary>
    /// The summoner's landblock thread: spawns the set and reports it. No boss means no set: the adds are not spawned. The
    /// user hears the summoned line and the egg flares only once the set is recorded; nothing spawned (or a reset that raced
    /// the spawn) gets <see cref="FailedLine"/> instead.
    /// </summary>
    private static void SpawnSet(DriftSummonerSiteMatch match, DriftSummonPlan plan, long ticket, uint instance, WorldObject summoner, Player player)
    {
        var members = new List<object>();
        var starter = player?.Name;

        try
        {
            foreach (var spawn in plan.Spawns)
            {
                var creature = SpawnOne(match, spawn, plan, instance);

                if (creature == null && spawn.IsBoss)
                    break;

                if (creature != null)
                    members.Add(creature);
            }
        }
        catch (Exception ex)
        {
            log.Error($"[DRIFTTIER] summoner {match.Key}: spawning the set threw", ex);

            foreach (var m in members)
                Despawn(m);

            members.Clear();
        }

        if (!Live.Complete(match.Tier.Id, match.Site.SiteId, ticket, members, instance, out var fixtures))
        {
            log.Warn($"[DRIFTTIER] summoner {match.Key}: the site was reset while its set spawned; despawning it");

            foreach (var m in members)
                Despawn(m);

            Tell(player, FailedLine);
            return;
        }

        if (members.Count == 0)
        {
            log.Info($"[DRIFTTIER] summoner {match.Key}: nothing spawned for {starter}; the site is free again");
            Tell(player, FailedLine);
            return;
        }

        Tell(player, DriftSummonerLogic.ReplyFor(DriftSummonDecision.Summon, match.Site, starter, TimeSpan.Zero));

        if (summoner != null && !summoner.IsDestroyed)
            summoner.EnqueueBroadcast(new GameMessageScript(summoner.Guid, PlayScript.EnchantUpPurple));

        // A windowed site's egg and pedestal go once the fight starts (one fight per window), after the flare is seen.
        DespawnAfter(fixtures, FixtureDespawnDelaySeconds);

        log.Info($"[DRIFTTIER] summoner {match.Key}: {members.Count} spawned for {starter} ({string.Join(", ", members.OfType<Creature>().Select(c => $"{c.Name} 0x{c.Guid.Full:X8} L{c.Level}"))})");
    }

    /// <summary>
    /// The live spawn of one creature: create, place, scale (PinnacleScaling.Apply as the spawn's tier), stamp
    /// (<see cref="PrepareSpawn"/>) and only then EnterWorld. A ring add whose point will not take it is tried once more at the
    /// site centre; the boss and a fixed-point add are not (see <see cref="UsesSiteCentreFallback"/>). Null when nothing entered.
    /// </summary>
    private static Creature SpawnOne(DriftSummonerSiteMatch match, DriftSummonSpawn spawn, DriftSummonPlan plan, uint instance)
    {
        var first = FirstPositionOf(match.Site, spawn, instance);

        var creature = Create(match, spawn, plan, first);

        if (creature != null)
            return creature;

        if (!UsesSiteCentreFallback(spawn))
        {
            if (spawn.FixedPosition != null)
                log.Warn($"[DRIFTTIER] summoner {match.Key}: wcid {spawn.Wcid} would not enter at its fixed point (cell {spawn.FixedPosition.Cell:X8}); skipped");

            return null;
        }

        return Create(match, spawn, plan, PositionFor(match.Site.Position, Vector2.Zero, instance));
    }

    /// <summary>
    /// Where a spawn is first tried: its fixed point (addPositions[i]) when it has one, else the site point plus its ring offset
    /// (the boss: the site point itself). Always in <paramref name="instance"/>.
    /// </summary>
    internal static Position FirstPositionOf(DriftTierSummonerSiteDef site, DriftSummonSpawn spawn, uint instance)
        => spawn.FixedPosition != null ? PositionFor(spawn.FixedPosition, Vector2.Zero, instance) : PositionFor(site.Position, spawn.Offset, instance);

    /// <summary>
    /// True only for a ring add (an offset, no fixed point): its retry at the site centre. A fixed-point add never falls back,
    /// because a turret at the centre would block the boss. Pure.
    /// </summary>
    internal static bool UsesSiteCentreFallback(DriftSummonSpawn spawn)
        => spawn.FixedPosition == null && spawn.Offset != Vector2.Zero;

    private static Creature Create(DriftSummonerSiteMatch match, DriftSummonSpawn spawn, DriftSummonPlan plan, Position at)
    {
        var wo = WorldObjectFactory.CreateNewWorldObject(spawn.Wcid);

        if (wo == null)
        {
            log.Error($"[DRIFTTIER] summoner {match.Key}: wcid {spawn.Wcid} is not in the world database");
            return null;
        }

        if (wo is not Creature creature)
        {
            log.Error($"[DRIFTTIER] summoner {match.Key}: wcid {spawn.Wcid} is a {wo.WeenieType}, not a Creature; not spawned");
            wo.Destroy();
            return null;
        }

        creature.Location = at;

        if (!ScaleToSpawnLevel(creature, spawn, match.Tier.ScalingOptions))
            log.Warn($"[DRIFTTIER] summoner {match.Key}: scaling wcid {spawn.Wcid} to level {spawn.Level} as {spawn.Tier} did not complete, so the creature may spawn partly scaled");

        PrepareSpawn(creature, plan);

        if (!creature.EnterWorld())
        {
            log.Warn($"[DRIFTTIER] summoner {match.Key}: wcid {spawn.Wcid} would not enter the world at {at.ToLOCString()}");
            creature.Destroy();
            return null;
        }

        try
        {
            creature.EmoteManager.OnGeneration();
        }
        catch (Exception ex)
        {
            log.Error($"[DRIFTTIER] summoner {match.Key}: generation emote threw for wcid {spawn.Wcid}", ex);
        }

        return creature;
    }

    /// <summary>The scaling step (test seam): PinnacleScaling.Apply, with the tier's scaling options.</summary>
    internal static Func<Creature, int, PinnacleTier, double, PinnacleScalingOptions, bool> Scale = PinnacleScaling.Apply;

    /// <summary>
    /// Scales the spawn as its tier, then pins the level to the plan: the Boss tier stamps ceil(L x 1.10) (PinnacleScaling.TierLevel), so
    /// a bossLevel 400 commander would otherwise show 440. DriftDefenseRunner.PrepareCreature does the same after its scaling.
    /// False (level untouched) when the scaling did not run. <paramref name="options"/> is the tier's scaling block
    /// (DriftTierDef.ScalingOptions). Last, a spawn with a <see cref="DriftSummonSpawn.MaxHealth"/> (the site's bossMaxHealth) gets
    /// exactly that max health, current = max: AFTER the scaling, because PinnacleScaling.Apply sets health LAST and would overwrite
    /// it. It applies whether or not the scaling ran, so the configured pool is never left at the authored value. A spawn with a
    /// <see cref="DriftSummonSpawn.HealthMultiplier"/> other than 1 (the boss health dial) gets (MaxHealth ?? the scaled max) x
    /// that multiplier instead, clamped to 1..DriftTierStore.MaxBossMaxHealth.
    /// </summary>
    internal static bool ScaleToSpawnLevel(Creature creature, DriftSummonSpawn spawn, PinnacleScalingOptions options)
    {
        var scaled = Scale(creature, spawn.Level, spawn.Tier, 1.0, options);

        if (scaled)
            creature.Level = spawn.DisplayLevel;

        ApplyMaxHealth(creature, TargetMaxHealth(spawn, creature.Health.MaxValue));
        return scaled;
    }

    /// <summary>
    /// The max health a spawn ends with: its <see cref="DriftSummonSpawn.MaxHealth"/> (null = keep <paramref name="scaledMax"/>), times
    /// its <see cref="DriftSummonSpawn.HealthMultiplier"/> when that is not 1 (clamped, DriftTierTunables.ScaleHealth). Null = leave
    /// the health as the scaling set it. Pure.
    /// </summary>
    internal static int? TargetMaxHealth(DriftSummonSpawn spawn, uint scaledMax)
    {
        if (spawn.HealthMultiplier == 1.0)
            return spawn.MaxHealth;

        return DriftTierTunables.ScaleHealth(spawn.MaxHealth ?? (double)scaledMax, spawn.HealthMultiplier);
    }

    /// <summary>Sets max health to <paramref name="maxHealth"/>, current = max (WorldEventSpawner.ApplyHealth, two-way). Null or below 1: nothing.</summary>
    internal static void ApplyMaxHealth(Creature creature, int? maxHealth)
    {
        if (creature == null || !maxHealth.HasValue || maxHealth.Value < 1)
            return;

        if (ACE.Server.WorldEvents.WorldEventSpawner.ApplyHealth(creature, maxHealth.Value))
            log.Warn($"[DRIFTTIER] summoner: wcid {creature.WeenieClassId} max health {maxHealth.Value} unreachable; StartingValue clamped to 1 (MaxValue={creature.Health.MaxValue})");
    }

    /// <summary>
    /// The stamps every summoned creature gets BEFORE EnterWorld, from the plan alone: the level gate, the tier tag (its damage
    /// dial, Creature.DriftTier), transient (never saved), the TTL as TimeToRot, and the tether (HomeRadius twice the tether,
    /// sticky off), all MlRelariaSpawner's recipe.
    /// </summary>
    public static void PrepareSpawn(Creature creature, DriftSummonPlan plan)
    {
        creature.MinPlayerTargetLevel = plan.MinPlayerTargetLevel;
        creature.DriftTier = DriftTierTunables.KeysFor(plan.TierId);
        creature.IsTransientSpawn = plan.IsTransientSpawn;
        creature.TimeToRot = plan.TimeToRot;

        if (plan.TetherRadius > 0 && double.IsFinite(plan.TetherRadius))
        {
            creature.TetherRadius = plan.TetherRadius;
            creature.HomeRadius = plan.HomeRadius;
            creature.DisableSticky = true;
        }
    }

    /// <summary>The site point plus an offset, in the summoner's instance. Outdoors the cell and the ground height are re-derived.</summary>
    internal static Position PositionFor(ThreadDungeons.Defs.DungeonSpawnPointDef p, Vector2 offset, uint instance)
    {
        var pos = new Position(p.Cell, p.X + offset.X, p.Y + offset.Y, p.Z, p.QX, p.QY, p.QZ, p.QW, instance);

        if (offset != Vector2.Zero && !pos.Indoors)
        {
            try
            {
                pos.SetLandCell();
                pos.AdjustMapCoords();
            }
            catch (Exception ex)
            {
                log.Warn($"[DRIFTTIER] summoner: ground snap failed at {pos.ToLOCString()}; using the authored height", ex);
            }
        }

        return pos;
    }

    /// <summary>Destroys a member on its own landblock's thread.</summary>
    private static void Despawn(object member)
    {
        if (member is not WorldObject wo || wo.IsDestroyed)
            return;

        var landblock = wo.CurrentLandblock;

        if (landblock == null)
        {
            wo.Destroy();
            return;
        }

        landblock.EnqueueAction(new ActionEventDelegate(() =>
        {
            if (!wo.IsDestroyed)
                wo.Destroy();
        }));
    }

    /// <summary>The distinct boss and add levels every loaded tier's sites spawn at (an add level only when addCount is above 0). Pure.</summary>
    public static IReadOnlyList<int> LevelsToWarm(DriftTierStore store) => LevelsToWarmOf((store ?? DriftTierStore.Empty).Tiers);

    /// <summary><see cref="LevelsToWarm"/> over a tier list. Pure.</summary>
    public static IReadOnlyList<int> LevelsToWarmOf(IEnumerable<DriftTierDef> tiers)
        => (tiers ?? Enumerable.Empty<DriftTierDef>())
            .Where(t => t != null)
            .SelectMany(t => t.SummonerSites ?? new List<DriftTierSummonerSiteDef>())
            .Where(site => site != null)
            .SelectMany(site => site.AddCount > 0 ? new[] { site.BossLevel, site.AddLevel } : new[] { site.BossLevel })
            .Where(level => level > 0)
            .Distinct()
            .OrderBy(level => level)
            .ToList();

    /// <summary>
    /// Builds the Pinnacle band memo (and its DB reads) for every level the loaded tiers spawn at, so the first summon on a
    /// landblock thread finds it warm. Called by DriftTierManager at store load and reload, never from a landblock thread.
    /// Never throws (PinnacleScaling.Warm logs its own failures).
    /// </summary>
    public static void WarmLevels(DriftTierStore store)
    {
        // The death hook's watched wcids follow the store (cheap, and first, so a slow warm never delays them).
        RebuildWatches(store);

        foreach (var tier in (store ?? DriftTierStore.Empty).Tiers)
            foreach (var level in LevelsToWarmOf(new[] { tier }))
                PinnacleScaling.Warm(level, tier.ScalingOptions);
    }

    /// <summary>
    /// Admin reset: clears the site, despawns whatever of its set is still alive (and any window egg and pedestal), and releases
    /// the site's pedestal windows: their held signals are replayed (<paramref name="replayed"/> counts them). Runs on the command thread; the despawns and replays run on landblock queues.
    /// </summary>
    public static int ResetLive(string tierId, string siteId, out int replayed)
    {
        var alive = Live.Reset(tierId, siteId, out var replays);

        foreach (var m in alive)
            Despawn(m);

        foreach (var r in replays)
            Replay(r);

        replayed = replays.Count;
        return alive.Count;
    }
}
