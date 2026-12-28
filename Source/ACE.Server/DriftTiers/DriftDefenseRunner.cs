using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Reflection;

using log4net;

using ACE.Common;
using ACE.Database;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Server.Entity;
using ACE.Server.Entity.Actions;
using ACE.Server.Factories;
using ACE.Server.HazardMechanics;
using ACE.Server.Managers;
using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.Physics;
using ACE.Server.Pinnacles;
using ACE.Server.ThreadDungeons;
using ACE.Server.WorldEvents;
using ACE.Server.WorldEvents.Defs;
using ACE.Server.WorldEvents.Hold;
using ACE.Server.WorldObjects;

namespace ACE.Server.DriftTiers;

/// <summary>
/// The Drift Tier defense (WP4): the defended knight at the turn-in NPC's spot, the portals around him, the static waves, the
/// finale, and the outcome. It hosts the World Events Hold engine through the host-agnostic view Thread Defense already uses
/// (ThreadDefenseHoldView + ThreadDefenseHold): the knight is a Hold knight of a view this runner owns, so only this run's
/// tagged seekers can hurt him (players, pets and every untagged monster cannot), and every seeker hit lands paced by
/// defense.knightUndefendedSeconds / knightMinDeathSeconds. Seekers are tagged once, before EnterWorld, and go for him through
/// the engine's own seeker targeting and seeker lock; the other creatures are ordinary monsters woken at the nearest eligible
/// player. It is NOT a World Event run (no one-event cap, no audience levels); it borrows only the announcer.
///
/// Every creature is stamped with the tier's minPlayerTargetLevel (the level gate), IsTransientSpawn, TimeToRot -1, no
/// ActivationTarget, and a fixed level (PinnacleScaling: Elite tier for trash and escorts, Boss tier for finale bosses, then
/// the level SET to the planned one), all BEFORE EnterWorld.
///
/// THREADING. Start, Tick and (normally) Stop run on the world thread: the manager calls Start/Stop outside its slot lock and
/// Tick from its own world-thread tick. A console /drifttier end can call Stop from another thread, so every session field is
/// read and written under the session's Gate. Objects are created and destroyed only on their OWN landblock's queue: the
/// knight on the anchor's, each portal's layers and creatures on the landblock that portal stands in (held loaded with the
/// anchor's adjacents). A queued action checks the session is still live first, and one that finishes after a Stop destroys
/// what it made instead of leaking it.
///
/// OUTCOMES. Every end path clears the field (all tier creatures and portals) BEFORE it calls End, because End releases
/// the retail lock and the retail event may restart in this arena. Win (every finale boss down, knight standing): announce
/// endSuccess, stamp rewardOwed on every player present at the win (3D within presenceRadius of the knight, same instance,
/// outdoors, any level), clear the field, and keep the knight for
/// knightLingerSeconds (the claim window) with the tier still Active; only when he goes is he destroyed and End(Success)
/// called (playability review B2). Lose (knight down, or timeoutSeconds): announce endFail, clear everything, End(Fail). The
/// knight removed without dying, never placed, the anchor landblock unloading, or a finale that places no boss: clear
/// everything, End(Abort) (refund; a won run ends Success instead, HasWon). Stop from the manager (abort, shutdown, admin)
/// destroys whatever still stands and stamps nothing. Teardown lifts the arena suppression (DriftTierArena: the anchor's
/// ambient encounter generators are quiet for the whole run) and releases the landblock hold's permaload per the snapshot
/// rule (WorldEventLandblockHold.ComputeRelease): only blocks this run made permanent.
///
/// THE KNIGHT STRIKES (defense.knightStrike, optional; owner ruling 2026-12-03 "Holds post, strikes"). He stays the Hold pillar
/// (no movement, not attackable, time-scaled health), and the tick, while the run is active and he stands, picks the nearest
/// standing creature of THIS run within range every intervalSeconds (DriftKnightStrike) and strikes it: he turns to it on his own
/// queue, and the hit (a hit effect and Creature.TakeDamage with him as the source) runs on the target's own queue. The damage is
/// recorded in the target's DamageHistory like any hit, so a creature he finishes dies normally. He is NoKillCredit: the players
/// keep their full pay (the XP and luminance shares are measured against the credited damage only, DamageHistory.CreditedHealth,
/// so his hits never dilute them; his own damage pays nobody), and he never takes corpse looting rights from them
/// (DamageHistory.GetTopDamager).
/// </summary>
public sealed class DriftDefenseRunner : IDriftDefenseRunner
{
    private static readonly ILog log = LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);

    /// <summary>Seconds the knight's placement may take before the run is aborted (its landblock never ran the action).</summary>
    public const double KnightPlacementTimeoutSeconds = 30.0;

    /// <summary>Metres around a portal's centre its creatures appear (a uniform disc), so a wave does not stack on one point.</summary>
    public const float SpawnScatterMetres = 3.0f;

    /// <summary>The knight's health milestones are said locally (to players within presenceRadius).</summary>
    public const string MilestoneFormat = "{0} is at {1}% strength.";

    public const string WaveLineFormat = "Wave {0} of {1} pours through the rifts.";
    public const string FinaleLine = "The rifts surge. Their champions are coming through.";

    /// <summary>The strike's hit effect on the target (the retail Harm/Drain Health target effect).</summary>
    public const PlayScript KnightStrikeHitScript = PlayScript.HealthDownRed;

    public const DamageType KnightStrikeDamageType = DamageType.Slash;

    private readonly Func<string, long?> currentRunId;
    private readonly Func<string, DriftTierEndReason, string, long?, bool> end;
    private readonly Func<uint, WorldObject> createObject;
    private readonly Func<uint, bool?> isImmobile;
    private readonly IDriftHazardPort hazardPort;
    private readonly ConcurrentDictionary<string, DriftDefenseSession> sessions = new ConcurrentDictionary<string, DriftDefenseSession>(StringComparer.OrdinalIgnoreCase);

    /// <param name="currentRunId">The manager's current run id for a tier (null when idle): the run this runner reports for.</param>
    /// <param name="end">DriftTierManager.End(tierId, reason, why, runId).</param>
    /// <param name="createObject">Null: WorldObjectFactory.CreateNewWorldObject.</param>
    /// <param name="isImmobile">Null: the world weenie cache's AiImmobile (null when the wcid has no weenie).</param>
    /// <param name="hazardPort">Where the finale hazard starts and stops runs. Null: inert (DriftHazardPorts.None).</param>
    public DriftDefenseRunner(Func<string, long?> currentRunId, Func<string, DriftTierEndReason, string, long?, bool> end, Func<uint, WorldObject> createObject = null, Func<uint, bool?> isImmobile = null, IDriftHazardPort hazardPort = null)
    {
        this.hazardPort = hazardPort ?? DriftHazardPorts.None;
        this.isImmobile = isImmobile ?? LiveIsImmobile;
        this.currentRunId = currentRunId ?? (_ => null);
        this.end = end ?? ((_, _, _, _) => false);
        this.createObject = createObject ?? (wcid => WorldObjectFactory.CreateNewWorldObject(wcid));
    }

    /// <summary>The live runner, reporting to <see cref="DriftTierManager.Live"/> (resolved at call time).</summary>
    public static DriftDefenseRunner CreateLive()
        => new DriftDefenseRunner(
            id => DriftTierManager.Live?.RunOf(id)?.RunId,
            (id, reason, why, runId) => DriftTierManager.Live?.End(id, reason, why, runId) ?? false,
            hazardPort: LiveDriftHazardPort.Instance);

    /// <summary>The world weenie's AiImmobile (false when unset); null when the wcid has no weenie.</summary>
    internal static bool? LiveIsImmobile(uint wcid)
    {
        var weenie = DatabaseManager.World.GetCachedWeenie(wcid);

        if (weenie == null)
            return null;

        return weenie.PropertiesBool != null && weenie.PropertiesBool.TryGetValue(PropertyBool.AiImmobile, out var immobile) && immobile;
    }

    // ---- IDriftDefenseRunner -------------------------------------------------------------------------------------

    public void Start(DriftTierDef tier, Position position, DriftTierStarter starter)
    {
        if (tier == null)
            throw new ArgumentNullException(nameof(tier));

        if (position == null)
            throw new InvalidOperationException($"{tier.Id}: no defense position");

        var def = tier.DefenseDef ?? throw new InvalidOperationException($"{tier.Id}: the tier has no parsed defense block");
        var refusal = DriftDefenseSchema.RunnableRefusal(def);

        if (refusal != null)
            throw new InvalidOperationException($"{tier.Id}: the defense cannot run: {refusal}");

        // Review item 1: a creature that cannot move (AiImmobile) never reaches the knight; refuse before anything is held or spawned.
        var immobile = DriftDefenseRules.ImmobileRefusal(def, isImmobile);

        if (immobile != null)
            throw new InvalidOperationException($"{tier.Id}: the defense cannot run: {immobile}");

        if (sessions.TryRemove(tier.Id, out var stale))
        {
            log.Warn($"[DRIFTTIER] {tier.Id}: a defense session was still standing at Start; tearing it down first");
            Teardown(stale, DriftTierEndReason.Abort);
        }

        var runId = currentRunId(tier.Id);
        var seed = unchecked((int)(runId ?? Environment.TickCount) * 7919 + (int)position.LandblockId.Raw);
        var plan = DriftDefenseRules.PlanRun(def, seed);

        // Warm the scaling memo for every level the run uses, here on the world thread, so its DB reads stay off the fights. The memo
        // is process-wide, so a second Start of the same tier only reads it.
        foreach (var level in plan.Levels)
            PinnacleScaling.Warm(level, tier.ScalingOptions);

        // Everything that can throw without holding anything comes first (review item 3): the knight's view and the portal spots.
        // The knight's durability: both knight seconds times the tier's knight health dial, read once here (the next run sees a change).
        var knightHealthMult = DriftTierTunables.KnightHealthMult(DriftTierTunables.KeysFor(tier.Id));
        var knight = DriftDefenseRules.KnightTuning(def, knightHealthMult);
        var view = new ThreadDefenseHoldView(ThreadDefenseHoldView.BuildTuning(knight.UndefendedSeconds, knight.MinDeathSeconds, knight.PlayerHealCap));
        var spots = ResolvePortals(tier, def, position);

        // The landblock hold: the anchor and its adjacents (a portal may stand across the edge), permaloaded and awake.
        var bridge = LiveWorldEventLandblockBridge.Instance;
        var prior = bridge.SnapshotPermaload();
        var anchorLandblock = bridge.Hold(position, true) ?? throw new InvalidOperationException($"{tier.Id}: could not load the anchor landblock at {position.ToLOCString()}");
        var keys = new List<ulong> { anchorLandblock.LongId };

        if (anchorLandblock.Adjacents != null)
            keys.AddRange(anchorLandblock.Adjacents.Where(a => a != null).Select(a => a.LongId));

        var release = WorldEventLandblockHold.ComputeRelease(prior, keys);

        // From the hold until the session is registered (its Teardown owns the release from then on), a throw releases the hold.
        var session = DriftDefenseRules.ReleasingOnThrow(() =>
        {
            var portals = spots.Select(p => p with { Landblock = LandblockManager.GetLandblock(new LandblockId(p.Centre.LandblockId.Raw), p.Centre.Instance, false) }).ToList();

            var created = new DriftDefenseSession
            {
                Tier = tier,
                DialKeys = DriftTierTunables.KeysFor(tier.Id),
                Def = def,
                RunId = runId,
                Anchor = new Position(position),
                Starter = starter,
                Plan = plan,
                Director = DriftDefenseDirector.For(def, plan.Finale.Count(x => x.Kind == DriftSpawnKind.Boss)),
                View = view,
                Portals = portals,
                AnchorLandblock = anchorLandblock,
                ReleaseKeys = release,
                StartedAt = DateTime.UtcNow,
                FinaleHazardHost = def.FinaleHazard != null ? new DriftHazardHost(tier.Id, tier.MinPlayerTargetLevel) : null,
                HazardPort = hazardPort,
            };

            sessions[tier.Id] = created;
            return created;
        }, () => bridge.ReleasePermaload(release), ex => log.Error($"[DRIFTTIER] {tier.Id}: defense start failed after the landblock hold; released {release.Count} permaload(s)", ex));

        var portals = session.Portals;

        log.Info($"[DRIFTTIER] {tier.Id}: defense start (run {runId}) at {position.ToLOCString()} by {starter?.Name}; view run 0x{view.RunId:X8}, seed {seed}, " +
                 $"{plan.Waves.Count} wave(s) of {string.Join("/", plan.Waves.Select(w => w.Count))} + finale {plan.Finale.Count}; hold {keys.Count} block(s), release {release.Count}; " +
                 string.Join("; ", portals.Select((p, i) => $"portal {i} {p.Spot.Distance:0.#} m{(p.Spot.Walkable ? "" : " (NOT walkable)")} at {p.Centre.ToLOCString()}")));

        foreach (var p in portals.Where(p => !p.Spot.Walkable))
            log.Warn($"[DRIFTTIER] {tier.Id}: portal at bearing {p.Def.BearingDegrees:0.#} found no walkable clear spot within {def.PortalSearchMin:0}-{def.PortalSearchMax:0} m; using {p.Spot.Distance:0.#} m anyway");

        // Arena hygiene: the anchor landblock's ambient encounter generators stay quiet until Teardown, and any leftover
        // creatures of defense.sweepWcids (the Summoning's retail tentacles) are removed from every held block now. The arena is
        // taken under the session gate and only while the session is not stopped (review item 2): a Stop that already ran
        // Teardown will never release a suppression taken after it.
        var encounterWcids = EncounterWcids(anchorLandblock);

        lock (session.Gate)
        {
            if (!session.Stopped)
            {
                DriftTierArena.Suppress(anchorLandblock.Id.Landblock, anchorLandblock.Instance, encounterWcids);
                session.ArenaHeld = true;
            }
        }

        if (def.SweepWcids.Count > 0)
            foreach (var block in new[] { anchorLandblock }.Concat(anchorLandblock.Adjacents ?? Enumerable.Empty<Landblock>()).Where(b => b != null).Distinct())
                Enqueue(block, () => Sweep(session, block));

        Enqueue(anchorLandblock, () => PlaceKnight(session));

        foreach (var portal in portals)
            Enqueue(portal.Landblock, () => OpenPortal(session, portal));

        WorldEventAnnouncer.Broadcast(WorldEventAnnouncer.Global(DriftDefenseRules.Fill(tier.Announcements?.Start, tier.DisplayName, starter?.Name)), relayToDiscord: true);
    }

    public void Stop(DriftTierDef tier, DriftTierEndReason reason)
    {
        if (tier == null || !sessions.TryRemove(tier.Id, out var session))
            return;

        Teardown(session, reason);
    }

    public void Tick(DateTime now)
    {
        foreach (var session in sessions.Values)
        {
            try
            {
                TickSession(session, now);
            }
            catch (Exception ex)
            {
                log.Error($"[DRIFTTIER] {session.Tier.Id}: defense tick threw; aborting the run", ex);
                Finish(session, new DriftDefenseStep(DriftDefenseStepKind.Abort, -1, "the defense tick threw"));
            }
        }
    }

    public IReadOnlyList<string> StatusLines(string tierId)
    {
        if (tierId == null || !sessions.TryGetValue(tierId, out var s))
            return Array.Empty<string>();

        lock (s.Gate)
        {
            var knight = s.Knight;
            var health = knight != null && knight.Health.MaxValue > 0 ? (int)Math.Round(100.0 * knight.Health.Current / knight.Health.MaxValue) : 0;
            var standing = s.Creatures.Where(c => IsStanding(c.Creature)).ToList();
            var phase = s.Director.Phase switch
            {
                DriftDefensePhase.Waves => $"wave {s.Director.WaveIndex + 1}/{s.Plan.Waves.Count}",
                DriftDefensePhase.Finale => "finale",
                DriftDefensePhase.Lingering => "WON, claim window",
                DriftDefensePhase.Over => "over",
                _ => "starting",
            };

            var lines = new List<string>
            {
                $"defense: {phase}, {(DateTime.UtcNow - s.StartedAt).TotalSeconds:0} s of {s.Def.TimeoutSeconds} s, knight {(knight == null ? "not placed" : IsStanding(knight) ? health + "%" : "DOWN")}, view 0x{s.View.RunId:X8}",
                $"  alive: trash {standing.Count(c => c.Kind == DriftSpawnKind.Trash)}, escorts {standing.Count(c => c.Kind == DriftSpawnKind.Escort)}, bosses {standing.Count(c => c.Kind == DriftSpawnKind.Boss)}/{s.Creatures.Count(c => c.Kind == DriftSpawnKind.Boss)}, seekers {standing.Count(c => c.Seeker)}; pending {s.Pending}; placed {s.Creatures.Count}",
            };

            if (s.FinaleHazardHost != null)
            {
                var runs = s.FinaleHazardHost.LiveRuns;
                var next = s.NextFinaleHazardAt.HasValue ? $", next launch in {Math.Max(0, (s.NextFinaleHazardAt.Value - DateTime.UtcNow).TotalSeconds):0} s" : ", finale only";

                lines.Add($"  finale hazard: {runs.Count} run(s) live{(runs.Count > 0 ? " (" + string.Join(", ", runs.Select(x => "#" + x)) + ")" : "")}{next}");
            }

            return lines;
        }
    }

    // ---- the tick (world thread) ---------------------------------------------------------------------------------

    private void TickSession(DriftDefenseSession s, DateTime now)
    {
        DriftDefenseStep step;
        List<DriftSpawnedCreature> idle = null;
        DriftKnightStrikeOrder strike = null;
        var milestone = 0;
        DriftFinaleHazardStep hazard = null;

        // The finale hazard's player count, read before the gate (PlayerManager has its own lock) and only in the finale.
        var eligible = s.FinaleHazardHost != null && s.Director.Phase == DriftDefensePhase.Finale ? EligibleInArena(s) : 0;

        lock (s.Gate)
        {
            if (s.Finished)
                return;

            if (!s.KnightResolved)
            {
                if ((now - s.StartedAt).TotalSeconds > KnightPlacementTimeoutSeconds)
                    step = new DriftDefenseStep(DriftDefenseStepKind.Abort, -1, "the knight was never placed");
                else
                    return;
            }
            else if (s.Knight == null)
                step = new DriftDefenseStep(DriftDefenseStepKind.Abort, -1, "the knight could not enter the world");
            else if (!LandblockManager.IsCurrentInstance(s.AnchorLandblock))
                step = new DriftDefenseStep(DriftDefenseStepKind.Abort, -1, "the defense landblock unloaded");
            else
            {
                s.DirectorStartedAt ??= now;

                var knight = s.Knight;
                var standing = s.Creatures.Where(c => IsStanding(c.Creature)).ToList();

                var observation = new DriftDefenseObservation(
                    Elapsed: (now - s.DirectorStartedAt.Value).TotalSeconds,
                    KnightStanding: IsStanding(knight),
                    KnightRemoved: knight.IsDestroyed && !knight.IsDead,
                    PendingSpawns: s.Pending,
                    TrashStanding: standing.Count(c => c.Kind == DriftSpawnKind.Trash),
                    FinaleResolved: s.FinaleOrdered && s.FinalePending <= 0,
                    FinaleBossesPlaced: s.Creatures.Count(c => c.Kind == DriftSpawnKind.Boss),
                    FinaleBossesStanding: standing.Count(c => c.Kind == DriftSpawnKind.Boss));

                var lingering = s.Director.Phase == DriftDefensePhase.Lingering;

                step = s.Director.Step(observation);

                s.View.PublishMonsters(standing.Select(c => c.Creature));

                if (!lingering)
                    idle = standing.Where(c => c.Creature.MonsterState == Creature.State.Idle).ToList();

                // The knight's strike: decided here under the gate, applied after it on the knight's and the target's own queues.
                if (DriftKnightStrike.Due(s.Def.KnightStrike, lingering, IsStanding(knight), now, s.NextStrikeAt))
                {
                    s.NextStrikeAt = now.AddSeconds(s.Def.KnightStrike.IntervalSeconds);
                    strike = PlanStrike(s.Def.KnightStrike, knight, standing);
                }

                // The finale hazard: decided here under the gate (after the director's step, so a finale that just ended stops), run after it.
                if (s.FinaleHazardHost != null)
                {
                    hazard = DriftHazardRules.FinaleStep(s.Director.Phase, standing.Any(c => c.Kind == DriftSpawnKind.Boss), IsStanding(knight),
                        DriftTierTunables.HazardsEnabled(s.DialKeys), eligible, s.FinaleHazardHost.LiveCount, now, s.NextFinaleHazardAt,
                        DriftTierTunables.HazardIntervalSeconds(s.DialKeys));
                    s.NextFinaleHazardAt = hazard.NextAt;
                }

                if (!lingering && IsStanding(knight) && knight.Health.MaxValue > 0)
                {
                    milestone = DefenseEncounterType.NextMilestone(s.LastMilestone, knight.Health.Current / (double)knight.Health.MaxValue);

                    if (milestone > 0)
                        s.LastMilestone = milestone;
                }
            }
        }

        switch (step.Kind)
        {
            case DriftDefenseStepKind.SpawnWave:
                SpawnGroup(s, s.Plan.Waves[step.Wave], finale: false);
                Local(s, string.Format(CultureInfo.InvariantCulture, WaveLineFormat, step.Wave + 1, s.Plan.Waves.Count));
                break;

            case DriftDefenseStepKind.SpawnFinale:
                SpawnGroup(s, s.Plan.Finale, finale: true);
                Local(s, FinaleLine);
                break;

            case DriftDefenseStepKind.None:
                break;

            default:
                Finish(s, step);
                return;
        }

        if (milestone > 0 && s.Knight != null)
            Local(s, string.Format(CultureInfo.InvariantCulture, MilestoneFormat, s.Knight.Name, milestone));

        if (strike != null)
            Strike(s, strike);

        if (idle != null && idle.Count > 0)
            WakeIdle(s, idle);

        if (hazard != null)
            ApplyFinaleHazard(s, hazard, now);
    }

    /// <summary>Seconds between "no eligible player in the arena" lines while due launches keep being skipped.</summary>
    public const double NoPlayerLogSeconds = 60;

    /// <summary>
    /// World thread, after the gate: stops the finale's live runs, or launches one ball run per portal through the port (cx/cy = the
    /// portal's centre in the anchor frame, pct read now), or logs a skipped launch at most once a minute. Never throws.
    /// </summary>
    internal static void ApplyFinaleHazard(DriftDefenseSession s, DriftFinaleHazardStep step, DateTime now)
    {
        var host = s.FinaleHazardHost;

        try
        {
            if (step.Stop)
            {
                var n = host.StopAll(s.HazardPort, step.StopReason);

                if (n > 0)
                    log.Info($"[DRIFTTIER] {s.Tier.Id}: stopped {n} finale hazard run(s) ({step.StopReason})");
            }

            if (step.SkippedNoPlayer && now >= s.NoPlayerLogAt)
            {
                s.NoPlayerLogAt = now.AddSeconds(NoPlayerLogSeconds);
                log.Info($"[DRIFTTIER] {s.Tier.Id}: finale hazard due, but no player at level {s.Tier.MinPlayerTargetLevel}+ in the arena; skipping (logged once a minute)");
            }

            if (!step.Launch)
                return;

            var h = s.Def.FinaleHazard;
            var anchor = s.Anchor;
            var anchorId = anchor.LandblockId.Landblock;
            var region = DriftHazardRules.FinaleRegion(h, $"drift-{s.Tier.Id}-finale", anchorId, anchor.Instance, anchor.Pos);
            // Each portal's centre in the anchor frame and its own ball element (portals[].hazardElement, else the block's element).
            var centres = s.Portals.Select(p =>
            {
                var v = HazardSpan.ToAnchorFrame(anchorId, p.Centre.LandblockId.Landblock, p.Centre.Pos);
                return (Centre: new Vector2(v.X, v.Y), HazardElement: p.Def?.HazardElement);
            }).ToList();
            var launched = 0;

            foreach (var args in DriftHazardRules.FinaleLaunches(h, centres, DriftTierTunables.HazardPct(s.DialKeys)))
            {
                var id = s.HazardPort.Start(region, HazardMechanicRegistry.Balls, args, host, out var error);

                if (id > 0)
                {
                    host.TrackRun(id);
                    launched++;
                }
                else
                    log.Warn($"[DRIFTTIER] {s.Tier.Id}: a finale hazard launch was refused: {error}");
            }

            log.Info($"[DRIFTTIER] {s.Tier.Id}: finale hazard launched {launched} of {centres.Count} ball run(s)");

            // The decision was taken under the gate and the launch ran after it: a Finish, a win or a teardown in between already ran
            // ClearField's StopAll, before these ids were tracked. Stop them now rather than leave them rolling over an empty field.
            bool over;

            lock (s.Gate)
                over = s.Finished || s.Won || s.Stopped;

            if (over && launched > 0)
            {
                var n = host.StopAll(s.HazardPort, "field cleared");
                log.Info($"[DRIFTTIER] {s.Tier.Id}: the run ended during the finale hazard launch; stopped {n} run(s)");
            }
        }
        catch (Exception ex)
        {
            log.Error($"[DRIFTTIER] {s.Tier.Id}: the finale hazard threw", ex);
        }
    }

    /// <summary>
    /// Online players inside the finale arena (2D, within the hazard radius of the anchor, same instance, outdoors) at or above the
    /// tier's level gate: who a fan could aim at. Never throws (0 on a failure).
    /// </summary>
    private static int EligibleInArena(DriftDefenseSession s)
    {
        try
        {
            var a = s.Anchor;
            var (ax, ay) = DriftDefenseRules.Global(a.LandblockId.Raw, a.PositionX, a.PositionY);
            var radius = s.Def.FinaleHazard.Radius;
            var gate = s.Tier.MinPlayerTargetLevel;

            return PlayerManager.GetAllOnline().Count(p =>
            {
                var loc = p?.Location;

                if (loc == null || loc.Indoors || loc.Instance != a.Instance || p.IsDead || (gate > 0 && (p.Level ?? 1) < gate))
                    return false;

                var (gx, gy) = DriftDefenseRules.Global(loc.LandblockId.Raw, loc.PositionX, loc.PositionY);
                return (gx - ax) * (gx - ax) + (gy - ay) * (gy - ay) <= radius * radius;
            });
        }
        catch (Exception ex)
        {
            log.Warn($"[DRIFTTIER] {s.Tier.Id}: counting the players in the finale arena threw", ex);
            return 0;
        }
    }

    /// <summary>
    /// World thread: an outcome. Every path clears the field (all tier creatures and portals) BEFORE any End. Win: announce,
    /// stamp the attendees, clear the field, and let the knight stand for the claim window with NO End: the tier stays Active,
    /// so the retail lock (SummoningTthuunReady) holds until he is gone (playability review B2). EndSuccess (the window is over):
    /// destroy the knight, then End(Success). Lose: announce, clear everything, End(Fail). Abort: clear everything, End(Abort).
    /// </summary>
    private void Finish(DriftDefenseSession s, DriftDefenseStep step)
    {
        var tier = s.Tier;

        if (step.Kind == DriftDefenseStepKind.Win)
        {
            lock (s.Gate)
            {
                if (s.Finished || s.Won)
                    return;

                s.Won = true;
            }

            // No hit lands on him again, and every seeker still standing falls back to ordinary targeting until it is cleared.
            s.View.Deactivate();
            WorldEventAnnouncer.Broadcast(WorldEventAnnouncer.Global(DriftDefenseRules.Fill(tier.Announcements?.EndSuccess, tier.DisplayName, s.Starter?.Name)), relayToDiscord: true);
            var stamped = StampEligible(s);
            var cleared = ClearField(s, includeKnight: false);
            log.Info($"[DRIFTTIER] {tier.Id}: defense WON ({step.Why}); {stamped} player(s) owed {tier.Stamps?.RewardOwed}; {cleared} object(s) cleared; the knight stands {s.Def.KnightLingerSeconds} s before End");
            return;
        }

        lock (s.Gate)
        {
            if (s.Finished)
                return;

            s.Finished = true;
        }

        s.View.Deactivate();

        var reason = step.Kind switch
        {
            DriftDefenseStepKind.EndSuccess => DriftTierEndReason.Success,
            DriftDefenseStepKind.LoseKnight or DriftDefenseStepKind.LoseTimeout => DriftTierEndReason.Fail,
            _ => s.Won ? DriftTierEndReason.Success : DriftTierEndReason.Abort,
        };

        if (reason == DriftTierEndReason.Abort)
            log.Warn($"[DRIFTTIER] {tier.Id}: defense ABORTED ({step.Why}); no outcome is announced and the manager refunds the tomes");

        if (reason == DriftTierEndReason.Fail)
            WorldEventAnnouncer.Broadcast(WorldEventAnnouncer.Global(DriftDefenseRules.Fill(tier.Announcements?.EndFail, tier.DisplayName, s.Starter?.Name)), relayToDiscord: true);

        // Everything goes BEFORE End: End releases the retail lock and may restart the retail event in this same arena.
        var destroyed = ClearField(s, includeKnight: true);

        log.Info($"[DRIFTTIER] {tier.Id}: defense {reason} ({step.Why}); {destroyed} object(s) cleared before End");

        end(tier.Id, reason, step.Why, s.RunId);

        // The manager's End calls Stop, which removes and tears down this session. One still registered means End refused (a
        // stale run id: the run was already ended elsewhere), so nobody else will tear it down.
        if (sessions.TryGetValue(tier.Id, out var current) && ReferenceEquals(current, s) && sessions.TryRemove(new KeyValuePair<string, DriftDefenseSession>(tier.Id, s)))
            Teardown(s, reason);
    }

    /// <summary>True once the tier's running defense has been won (the claim window): an Abort now must not refund the tomes.</summary>
    public bool HasWon(string tierId)
    {
        if (tierId == null || !sessions.TryGetValue(tierId, out var s))
            return false;

        lock (s.Gate)
            return s.Won;
    }

    /// <summary>Players as presence candidates. Indoors (a dungeon cell's local frame) never counts: NaN fails every distance.</summary>
    private static IEnumerable<DriftPresenceCandidate> Candidates(IEnumerable<Player> players)
        => players.Where(p => p?.Location != null).Select(p =>
        {
            var loc = p.Location;
            var (gx, gy) = DriftDefenseRules.Global(loc.LandblockId.Raw, loc.PositionX, loc.PositionY);

            return loc.Indoors
                ? new DriftPresenceCandidate(p.Guid.Full, loc.Instance, double.NaN, double.NaN, double.NaN, p.Level ?? 0)
                : new DriftPresenceCandidate(p.Guid.Full, loc.Instance, gx, gy, loc.PositionZ, p.Level ?? 0);
        }).ToList();

    /// <summary>
    /// The win's reward (owner ruling 2026-12-01): the tier's rewardOwed stamp on every player PRESENT AT THE WIN, within
    /// presenceRadius (3D) of the knight at this moment, same landblock instance, outdoors, any level
    /// (DriftDefenseRules.SelectEligible). Candidates are online players, so nobody offline can qualify. Each stamp runs on that
    /// player's own queue. Returns how many were stamped.
    /// </summary>
    private static int StampEligible(DriftDefenseSession s)
    {
        var stamp = s.Tier.Stamps?.RewardOwed;

        if (string.IsNullOrEmpty(stamp))
            return 0;

        var online = PlayerManager.GetAllOnline().Where(p => p != null).ToList();
        var at = s.Knight?.Location ?? s.Anchor;
        var (kx, ky) = DriftDefenseRules.Global(at.LandblockId.Raw, at.PositionX, at.PositionY);
        var present = DriftDefenseRules.SelectEligible(Candidates(online), at.Instance, kx, ky, at.PositionZ, s.Def.PresenceRadius);
        var byGuid = online.GroupBy(p => p.Guid.Full).ToDictionary(g => g.Key, g => g.First());

        var count = 0;

        foreach (var guid in present)
        {
            if (!byGuid.TryGetValue(guid, out var player))
                continue;

            var target = player;
            new ActionChain(target, () => target.QuestManager.Stamp(stamp)).EnqueueChain();
            log.Info($"[DRIFTTIER] {s.Tier.Id}: {target.Name} (level {target.Level}) present at the win; owed {stamp}");
            count++;
        }

        return count;
    }

    // ---- teardown ------------------------------------------------------------------------------------------------

    /// <summary>
    /// The run is over for the manager (Stop): destroy whatever is still standing, knight included (Finish normally cleared it
    /// all already; a manager or shutdown Stop arrives here directly), lift the arena suppression and release the permaload.
    /// Idempotent.
    /// </summary>
    private void Teardown(DriftDefenseSession s, DriftTierEndReason reason)
    {
        bool arena;

        lock (s.Gate)
        {
            s.Stopped = true;
            s.Finished = true;
            arena = s.ArenaHeld;
            s.ArenaHeld = false;
        }

        var destroyed = ClearField(s, includeKnight: true);

        if (arena && s.AnchorLandblock != null)
            DriftTierArena.Release(s.AnchorLandblock.Id.Landblock, s.AnchorLandblock.Instance);

        try
        {
            LiveWorldEventLandblockBridge.Instance.ReleasePermaload(s.ReleaseKeys);
        }
        catch (Exception ex)
        {
            log.Error($"[DRIFTTIER] {s.Tier.Id}: releasing the landblock hold threw", ex);
        }

        log.Info($"[DRIFTTIER] {s.Tier.Id}: defense torn down ({reason}): {destroyed} object(s) destroyed, {s.ReleaseKeys.Count} permaload(s) released, arena {(arena ? "released" : "already released")}");
    }

    /// <summary>Destroys every tier creature and portal layer (and the knight, when asked), each on its own queue. Returns the count.</summary>
    private static int ClearField(DriftDefenseSession s, bool includeKnight)
    {
        List<WorldObject> destroy;

        lock (s.Gate)
        {
            destroy = s.Creatures.Select(c => (WorldObject)c.Creature).Concat(s.PortalObjects).ToList();
            s.Creatures.Clear();
            s.PortalObjects.Clear();

            if (includeKnight && s.Knight != null)
                destroy.Add(s.Knight);
        }

        s.View.Deactivate();

        // Every end path clears the field (win, lose, abort, teardown): the finale hazard's runs go with it.
        if (s.FinaleHazardHost != null)
        {
            try
            {
                var stopped = s.FinaleHazardHost.StopAll(s.HazardPort, "field cleared");

                if (stopped > 0)
                    log.Info($"[DRIFTTIER] {s.Tier.Id}: stopped {stopped} finale hazard run(s) (field cleared)");
            }
            catch (Exception ex)
            {
                log.Error($"[DRIFTTIER] {s.Tier.Id}: stopping the finale hazard runs threw", ex);
            }
        }

        foreach (var wo in destroy)
            DestroyOnOwnQueue(wo);

        return destroy.Count;
    }

    private static void DestroyOnOwnQueue(WorldObject wo)
    {
        if (wo == null || wo.IsDestroyed)
            return;

        if (wo.CurrentLandblock != null)
            new ActionChain(wo, () => { if (!wo.IsDestroyed) wo.Destroy(); }).EnqueueChain();
        else
            wo.Destroy();
    }

    // ---- placement (each on its own landblock's queue) -----------------------------------------------------------

    /// <summary>Anchor landblock queue: the knight, a Hold knight of this run's view, at the turn-in NPC's spot.</summary>
    private void PlaceKnight(DriftDefenseSession s)
    {
        Creature knight = null;

        try
        {
            if (IsStopped(s))
                return;

            var wo = createObject(s.Def.KnightWcid);

            if (wo is not Creature c)
            {
                log.Error($"[DRIFTTIER] {s.Tier.Id}: knight wcid {s.Def.KnightWcid} {(wo == null ? "did not create" : "is not a creature")}");
                wo?.Destroy();
                return;
            }

            c.Location = new Position(s.Anchor);
            c.TimeToRot = -1;
            c.IsTransientSpawn = true;

            // His strikes (defense.knightStrike) never earn him a corpse's looting rights over the players who fought it.
            c.NoKillCredit = true;

            // His create_list sword and shield, both, every run: the stock wield pass picks only one of them for an NPC some of the time.
            c.WieldInventoryArms();

            // The tag before EnterWorld: the physics layer caches the knight run id while he enters.
            if (!ThreadDefenseHold.PreparePillar(c, s.View, ThreadDefenseHold.PillarMaxHealth) || !c.EnterWorld())
            {
                log.Error($"[DRIFTTIER] {s.Tier.Id}: knight {c.Name} could not be prepared or enter the world at {c.Location.ToLOCString()}");
                c.Destroy();
                return;
            }

            // He holds his post in melee stance for the whole defense: with the sword and shield his create_list wields, the
            // stance is Sword+Shield, and every strike's swing is played in it (Creature.PlayDriftKnightSwing).
            try
            {
                c.SetCombatMode(CombatMode.Melee);
            }
            catch (Exception ex)
            {
                log.Warn($"[DRIFTTIER] {s.Tier.Id}: {c.Name} could not take his melee stance; he strikes from where he stands", ex);
            }

            knight = c;
        }
        catch (Exception ex)
        {
            log.Error($"[DRIFTTIER] {s.Tier.Id}: placing the knight threw", ex);
        }
        finally
        {
            var keep = false;

            lock (s.Gate)
            {
                s.KnightResolved = true;

                if (knight != null && !s.Stopped)
                {
                    // Active BEFORE the knight is published (review item 5a): a seeker woken the moment the tick sees him must
                    // find a live view, or it retires itself to ordinary targeting.
                    s.View.Activate();
                    s.Knight = knight;
                    keep = true;
                }
            }

            if (keep)
            {
                log.Info($"[DRIFTTIER] {s.Tier.Id}: knight {knight.Name} 0x{knight.Guid.Full:X8} placed at {knight.Location.ToLOCString()}");
            }
            else if (knight != null && !knight.IsDestroyed)
                knight.Destroy();
        }
    }

    /// <summary>The portal's own landblock queue: the Hold portal stack (Threads' Sky Rift layout) in the portal's weenie.</summary>
    private void OpenPortal(DriftDefenseSession s, DriftDefensePortal portal)
    {
        try
        {
            if (IsStopped(s))
                return;

            var parts = ThreadEncounterPortalWaves.PortalParts
                .Select(p => new DecorDef { Wcid = portal.Def.Wcid, Scale = p.Scale, Speed = p.Speed, Dx = p.Dx, Dy = p.Dy, Dz = p.Dz, Pitch = p.Pitch, Yaw = p.Yaw, Inverted = p.Inverted })
                .ToList();

            foreach (var part in ThreadDefenseHold.PortalLayers(parts, s.Def.PortalScale, portal.Def.BearingDegrees))
            {
                var at = WorldEventSpawner.DecorPosition(portal.Centre, part.Dx, part.Dy, part.Dz, part.Inverted, part.Yaw, part.Pitch);

                if (at == null)
                    continue;

                if (!at.Indoors)
                {
                    at.AdjustMapCoords();
                    at.PositionZ += part.Dz;
                }

                // The threading rule: only ever onto the landblock this queue belongs to.
                if (portal.Landblock != null && at.LandblockId.Landblock != portal.Landblock.Id.Landblock)
                    continue;

                var wo = createObject(part.Wcid);

                if (wo == null)
                    continue;

                wo.Location = at;
                wo.SetProperty(PropertyFloat.DefaultScale, part.Scale);
                wo.SetProperty(PropertyFloat.MotionSpeed, part.Speed);

                if (wo.CurrentMotionState?.MotionState != null)
                    wo.CurrentMotionState.MotionState.ForwardSpeed = part.Speed;

                wo.TimeToRot = -1;
                wo.Stuck = true;
                wo.IsTransientSpawn = true;

                if (!wo.EnterWorld())
                {
                    wo.Destroy();
                    continue;
                }

                if (!Keep(s, wo, () => s.PortalObjects.Add(wo)))
                    return;
            }
        }
        catch (Exception ex)
        {
            log.Error($"[DRIFTTIER] {s.Tier.Id}: opening a portal threw", ex);
        }
    }

    /// <summary>World thread: orders one group (a wave or the finale), one action per portal on that portal's landblock.</summary>
    private void SpawnGroup(DriftDefenseSession s, IReadOnlyList<DriftPlannedSpawn> group, bool finale)
    {
        foreach (var byPortal in group.GroupBy(g => g.Portal))
        {
            var portal = s.Portals[byPortal.Key];
            var spawns = byPortal.ToList();

            lock (s.Gate)
            {
                s.Pending += spawns.Count;

                if (finale)
                    s.FinalePending += spawns.Count;
            }

            Enqueue(portal.Landblock, () =>
            {
                foreach (var spawn in spawns)
                {
                    try
                    {
                        SpawnOne(s, portal, spawn);
                    }
                    catch (Exception ex)
                    {
                        log.Error($"[DRIFTTIER] {s.Tier.Id}: spawning wcid {spawn.Wcid} threw", ex);
                    }
                    finally
                    {
                        lock (s.Gate)
                        {
                            s.Pending = Math.Max(0, s.Pending - 1);

                            if (finale)
                                s.FinalePending = Math.Max(0, s.FinalePending - 1);
                        }
                    }
                }
            });
        }

        lock (s.Gate)
        {
            if (finale)
                s.FinaleOrdered = true;
        }

        log.Info($"[DRIFTTIER] {s.Tier.Id}: ordered {(finale ? "the finale" : $"wave {s.Director.WaveIndex + 1}")}: {group.Count} creature(s), {group.Count(g => g.Seeker)} seeker(s)");
    }

    /// <summary>The portal's landblock queue: one planned creature, gated, transient, scaled, tagged (seekers), then in.</summary>
    private void SpawnOne(DriftDefenseSession s, DriftDefensePortal portal, DriftPlannedSpawn spawn)
    {
        if (IsStopped(s))
            return;

        var wo = createObject(spawn.Wcid);

        if (wo is not Creature c)
        {
            log.Error($"[DRIFTTIER] {s.Tier.Id}: wcid {spawn.Wcid} {(wo == null ? "did not create" : "is not a creature")}");
            wo?.Destroy();
            return;
        }

        c.Location = ScatterAround(portal, spawn);

        PrepareCreature(c, s.Tier.MinPlayerTargetLevel, spawn, s.Tier.ScalingOptions, s.DialKeys, spawn.Kind == DriftSpawnKind.Boss ? DriftTierTunables.BossHealthMult(s.DialKeys) : 1.0);

        if (spawn.Seeker)
            ThreadDefenseHold.TagAsSeeker(c, s.View);

        if (!c.EnterWorld())
        {
            log.Warn($"[DRIFTTIER] {s.Tier.Id}: wcid {spawn.Wcid} failed to enter the world at {c.Location.ToLOCString()}");
            c.Destroy();
            return;
        }

        if (!Keep(s, c, () => s.Creatures.Add(new DriftSpawnedCreature(c, spawn.Kind, spawn.Seeker))))
            return;

        if (spawn.Seeker)
            c.TryHoldWake();
    }

    /// <summary>
    /// Every defense creature's pre-EnterWorld writes, in this order: the level gate, the tier tag (<paramref name="tier"/>, its
    /// damage dial: Creature.DriftTier; the defended knight is never prepared here and never tagged), transient (never saved),
    /// never rots, no retail activation signal (retail 39348/39350/39352 fire the Summoning boss counter on death), the scaling
    /// with the tier's options (DriftTierDef.ScalingOptions), then the fixed level. Last, a finale BOSS (only) gets its scaled max
    /// health times <paramref name="bossHealthMult"/> (the tier's boss health dial, read at its spawn), current = max; trash and
    /// escorts never do, whatever is passed.
    /// </summary>
    internal static void PrepareCreature(Creature c, int minPlayerTargetLevel, DriftPlannedSpawn spawn, PinnacleScalingOptions options, DriftTierDialKeys tier, double bossHealthMult = 1.0)
    {
        c.MinPlayerTargetLevel = minPlayerTargetLevel;
        c.DriftTier = tier;
        c.IsTransientSpawn = true;
        c.TimeToRot = -1;
        c.ActivationTarget = 0;

        Scale(c, spawn.Level, spawn.Kind == DriftSpawnKind.Boss ? PinnacleTier.Boss : PinnacleTier.Elite, 1.0, options);

        // AFTER the scaling: a Boss tier sets the Threads boss stamp (ceil(L x 1.10)); the defense wants the planned level exactly.
        c.Level = spawn.Level;

        // AFTER the scaling too, which sets health last: the boss health dial on a finale boss alone.
        if (spawn.Kind == DriftSpawnKind.Boss && bossHealthMult != 1.0)
        {
            if (WorldEventSpawner.ApplyHealth(c, DriftTierTunables.ScaleHealth(c.Health.MaxValue, bossHealthMult)))
                log.Warn($"[DRIFTTIER] defense: wcid {c.WeenieClassId} boss health x{bossHealthMult} unreachable; StartingValue clamped to 1 (MaxValue={c.Health.MaxValue})");
        }
    }

    /// <summary>The scaling step (test seam): PinnacleScaling.Apply.</summary>
    internal static Func<Creature, int, PinnacleTier, double, PinnacleScalingOptions, bool> Scale = PinnacleScaling.Apply;

    /// <summary>A point within <see cref="SpawnScatterMetres"/> of the portal's centre, on the same landblock (else the centre).</summary>
    private static Position ScatterAround(DriftDefensePortal portal, DriftPlannedSpawn spawn)
    {
        var centre = portal.Centre;
        var angle = (float)ThreadSafeRandom.Next(0.0f, (float)(2 * Math.PI));
        var radius = (float)ThreadSafeRandom.Next(0.0f, SpawnScatterMetres);
        var at = new Position(centre);

        at.SetPosition(new Vector3(centre.PositionX + radius * MathF.Cos(angle), centre.PositionY + radius * MathF.Sin(angle), centre.PositionZ));

        if (at.LandblockId.Landblock != centre.LandblockId.Landblock)
            return new Position(centre);

        if (!at.Indoors)
            at.AdjustMapCoords();

        return at;
    }

    /// <summary>Adds a placed object under the gate, or destroys it when the run stopped meanwhile. True when kept.</summary>
    private static bool Keep(DriftDefenseSession s, WorldObject wo, Action add)
    {
        lock (s.Gate)
        {
            if (!s.Stopped)
            {
                add();
                return true;
            }
        }

        if (!wo.IsDestroyed)
            wo.Destroy();

        return false;
    }

    // ---- waking (each on the creature's own queue) ---------------------------------------------------------------

    /// <summary>
    /// World thread: every idle creature is woken on its own queue. A seeker retries the Hold engine's own wake
    /// (Creature.TryHoldWake, which sends it at the knight), as the World Events engine does each tick, so a seeker that slept
    /// through its spawn wake still goes. A non-seeker is given the nearest player its gate allows, within presenceRadius of the
    /// knight and within chase range of it, so a wave never stands at its portal while the defenders fight elsewhere.
    /// </summary>
    private static void WakeIdle(DriftDefenseSession s, List<DriftSpawnedCreature> idle)
    {
        var anchor = s.Knight?.Location ?? s.Anchor;
        var radius = s.Def.PresenceRadius;
        var (kx, ky) = DriftDefenseRules.Global(anchor.LandblockId.Raw, anchor.PositionX, anchor.PositionY);

        List<Player> defenders = null;

        foreach (var entry in idle)
        {
            var creature = entry.Creature;

            if (creature.CurrentLandblock == null)
                continue;

            if (entry.Seeker)
            {
                new ActionChain(creature, () =>
                {
                    if (IsStanding(creature) && creature.MonsterState == Creature.State.Idle)
                        creature.TryHoldWake();
                }).EnqueueChain();

                continue;
            }

            defenders ??= PlayerManager.GetAllOnline()
                .Where(p => p?.Location != null && p.Location.Instance == anchor.Instance && !p.Location.Indoors && !p.IsDead && !p.Teleporting && p.PhysicsObj != null)
                .Where(p =>
                {
                    var (gx, gy) = DriftDefenseRules.Global(p.Location.LandblockId.Raw, p.Location.PositionX, p.Location.PositionY);
                    return (gx - kx) * (gx - kx) + (gy - ky) * (gy - ky) <= radius * radius;
                })
                .ToList();

            if (defenders.Count == 0)
                continue;

            var nearest = defenders;
            new ActionChain(creature, () => WakeAtNearest(creature, nearest)).EnqueueChain();
        }
    }

    /// <summary>The creature's own queue: wake it at the nearest defender it may target. Nothing when it is no longer idle.</summary>
    private static void WakeAtNearest(Creature creature, List<Player> defenders)
    {
        if (!IsStanding(creature) || creature.PhysicsObj == null || creature.MonsterState != Creature.State.Idle)
            return;

        Player best = null;
        var bestDistSq = double.MaxValue;

        foreach (var p in defenders)
        {
            if (p.IsDead || p.Teleporting || !p.Attackable || p.PhysicsObj == null || creature.RefusesTarget(p))
                continue;

            var distSq = creature.PhysicsObj.get_distance_sq_to_object(p.PhysicsObj, true);

            if (distSq <= Creature.MaxChaseRangeSq && distSq < bestDistSq)
            {
                best = p;
                bestDistSq = distSq;
            }
        }

        if (best == null)
            return;

        if (!creature.IsVisibleTarget(best))
            creature.PhysicsObj.ObjMaint.AddVisibleTargets(new List<PhysicsObj> { best.PhysicsObj });

        if (!creature.IsVisibleTarget(best))
            return;

        creature.AttackTarget = best;
        creature.WakeUp(alertNearby: false);
    }

    // ---- the knight's strike ------------------------------------------------------------------------------------

    /// <summary>
    /// World thread, under the session gate: the strike the knight makes this interval, or null (no standing run creature in range).
    /// Candidates are this session's own standing creatures only, so a player, a retail creature or another run's creature is never
    /// one. Positions are global metres outdoors; indoors they are NaN and never in range (the defense, like presence, is outdoors).
    /// </summary>
    internal static DriftKnightStrikeOrder PlanStrike(DriftKnightStrikeDef def, Creature knight, IEnumerable<DriftSpawnedCreature> standing)
    {
        var at = knight?.Location;

        if (def == null || at == null)
            return null;

        var (kx, ky, kz) = StrikePoint(at);

        var candidates = standing.Select(c =>
        {
            var loc = c.Creature.Location;
            var (x, y, z) = loc == null ? (double.NaN, double.NaN, double.NaN) : StrikePoint(loc);

            return new DriftStrikeCandidate(c, loc?.Instance ?? 0, x, y, z, IsStanding(c.Creature), c.Kind, RunMember: true);
        }).ToList();

        var pick = DriftKnightStrike.SelectTarget(candidates, at.Instance, kx, ky, kz, def.Range);

        if (pick == null)
            return null;

        var target = ((DriftSpawnedCreature)pick.Value.Handle).Creature;
        var damage = DriftKnightStrike.DamageFor(def, pick.Value.Kind, target.Health.MaxValue);

        return damage == 0 ? null : new DriftKnightStrikeOrder(knight, target, pick.Value.Kind, damage);
    }

    /// <summary>A position in global metres for the strike's 3D distance; NaN indoors.</summary>
    private static (double X, double Y, double Z) StrikePoint(Position p)
    {
        if (p.Indoors)
            return (double.NaN, double.NaN, double.NaN);

        var (x, y) = DriftDefenseRules.Global(p.LandblockId.Raw, p.PositionX, p.PositionY);
        return (x, y, p.PositionZ);
    }

    /// <summary>
    /// After the gate: on his own queue the knight turns to the target (rotation only, Creature.Rotate), then plays a melee swing
    /// in his sword-and-shield stance (Creature.PlayDriftKnightSwing: one motion broadcast, no chase, no path, no step), and the
    /// blow connects when the swing's attack frame does. The hit effect and the damage run on the target's own queue
    /// (Creature.TakeDamage, the knight as the source, so it is recorded in the target's DamageHistory and a kill goes through
    /// OnDeath and Die as any kill does). A target that died, or a run stopped, in the meantime is left alone. With no world to
    /// swing in (the knight has no landblock) the hit lands at once, unanimated.
    /// </summary>
    private static void Strike(DriftDefenseSession s, DriftKnightStrikeOrder order)
    {
        var knight = order.Knight;
        var target = order.Target;

        if (knight.CurrentLandblock != null)
        {
            new ActionChain(knight, () =>
            {
                if (!IsStanding(knight) || !IsStanding(target))
                    return;

                var turn = knight.Rotate(target);
                var swing = new ActionChain();

                swing.AddDelaySeconds(turn);
                swing.AddAction(knight, () =>
                {
                    if (IsStopped(s) || !IsStanding(knight) || !IsStanding(target))
                        return;

                    var played = knight.PlayDriftKnightSwing(target, ThreadSafeRandom.Next(0, 1000));

                    LandStrike(s, order, played.HitSeconds);

                    var rest = new ActionChain();
                    rest.AddDelaySeconds(played.AnimSeconds);
                    rest.AddAction(knight, () => knight.EndDriftKnightSwing(played.Motion));
                    rest.EnqueueChain();
                });
                swing.EnqueueChain();
            }).EnqueueChain();
        }
        else
            LandStrike(s, order, 0);

        log.Debug($"[DRIFTTIER] {s.Tier.Id}: {knight.Name} strikes {target.Name} 0x{target.Guid.Full:X8} ({order.Kind}) for {order.Damage}");
    }

    /// <summary>The blow: <paramref name="delaySeconds"/> from now, on the target's own queue, the hit effect and the deterministic damage.</summary>
    private static void LandStrike(DriftDefenseSession s, DriftKnightStrikeOrder order, float delaySeconds)
    {
        var knight = order.Knight;
        var target = order.Target;

        if (target.CurrentLandblock == null)
            return;

        var chain = new ActionChain();
        chain.AddDelaySeconds(delaySeconds);
        chain.AddAction(target, () =>
        {
            if (!IsStanding(target) || IsStopped(s) || !IsStanding(knight))
                return;

            target.EnqueueBroadcast(new GameMessageScript(target.Guid, KnightStrikeHitScript));
            target.TakeDamage(knight, KnightStrikeDamageType, order.Damage);
        });
        chain.EnqueueChain();
    }

    // ---- portals (world thread, at Start) ------------------------------------------------------------------------

    /// <summary>
    /// Each portal's ground spot (DriftDefenseRules.ResolvePortalSpot over the client dat: walkable, dry, and clear of dat
    /// obstacles for <see cref="DriftDefenseRules.PortalClearance"/> m), its Position (re-addressed to the cell and landblock
    /// it lands in, Z from the terrain) and that landblock.
    /// </summary>
    private static List<DriftDefensePortal> ResolvePortals(DriftTierDef tier, DriftDefenseDef def, Position anchor)
    {
        var landscape = new WorldEventDatLandscape();
        var (ax, ay) = DriftDefenseRules.Global(anchor.LandblockId.Raw, anchor.PositionX, anchor.PositionY);
        var result = new List<DriftDefensePortal>();

        bool SpotOk(double x, double y)
        {
            try
            {
                return PortalSpotOk(landscape, x, y);
            }
            catch (Exception ex)
            {
                log.Warn($"[DRIFTTIER] {tier.Id}: reading the landscape at ({x:0.#}, {y:0.#}) threw; treating it as not walkable", ex);
                return false;
            }
        }

        foreach (var p in def.Portals)
        {
            var spot = anchor.Indoors
                ? DriftDefenseRules.ResolvePortalSpot(ax, ay, p.BearingDegrees, p.Distance, def.PortalSearchMin, def.PortalSearchMax, null)
                : DriftDefenseRules.ResolvePortalSpot(ax, ay, p.BearingDegrees, p.Distance, def.PortalSearchMin, def.PortalSearchMax, SpotOk);

            var centre = new Position(anchor);
            centre.SetPosition(new Vector3((float)(anchor.PositionX + (spot.GlobalX - ax)), (float)(anchor.PositionY + (spot.GlobalY - ay)), anchor.PositionZ));

            if (!centre.Indoors)
            {
                var z = landscape.TerrainZ(spot.GlobalX, spot.GlobalY);

                if (z.HasValue)
                    centre.PositionZ = z.Value;
            }

            // The landblock is attached after the hold (Start): an adjacent block may not be loaded before it.
            result.Add(new DriftDefensePortal(p, spot, centre, null));
        }

        return result;
    }

    // ---- arena hygiene ---------------------------------------------------------------------------------------------

    /// <summary>The block's own queue: destroys every leftover creature of defense.sweepWcids standing on it (never a player's).</summary>
    private static void Sweep(DriftDefenseSession s, Landblock block)
    {
        try
        {
            if (IsStopped(s))
                return;

            var sweep = new HashSet<uint>(s.Def.SweepWcids);
            var swept = 0;

            foreach (var wo in block.GetAllWorldObjectsForDiagnostics())
            {
                if (wo is Creature c && wo is not Player && sweep.Contains(c.WeenieClassId) && !c.IsDestroyed)
                {
                    c.Destroy();
                    swept++;
                }
            }

            if (swept > 0)
                log.Info($"[DRIFTTIER] {s.Tier.Id}: swept {swept} leftover creature(s) of [{string.Join(", ", sweep)}] from 0x{block.Id.Landblock:X4}");
        }
        catch (Exception ex)
        {
            log.Error($"[DRIFTTIER] {s.Tier.Id}: the arena sweep threw", ex);
        }
    }

    /// <summary>The world DB encounter wcids of <paramref name="landblock"/> in its realm (Landblock.SpawnEncounters' query).</summary>
    private static List<uint> EncounterWcids(Landblock landblock)
    {
        try
        {
            Position.ParseInstanceID(landblock.Instance, out _, out var realmId, out _);

            return ACE.Database.DatabaseManager.World.GetCachedEncountersByLandblock(landblock.Id.Landblock, realmId)
                .Select(e => e.WeenieClassId).Distinct().ToList();
        }
        catch (Exception ex)
        {
            log.Error($"[DRIFTTIER] reading the encounters of 0x{landblock.Id.Landblock:X4} threw; none are suppressed", ex);
            return new List<uint>();
        }
    }

    /// <summary>A portal spot's ground rule over the dat landscape: outdoors, dry, walkable, and no dat obstacle within PortalClearance m.</summary>
    internal static bool PortalSpotOk(IWorldEventLandscape landscape, double globalX, double globalY)
        => landscape.GroundOk(globalX, globalY) && landscape.ObstaclesNear(globalX, globalY, DriftDefenseRules.PortalClearance, 0.5).Count == 0;

    // ---- small helpers -------------------------------------------------------------------------------------------

    private static bool IsStanding(Creature c) => c != null && !c.IsDead && !c.IsDestroyed;

    private static bool IsStopped(DriftDefenseSession s)
    {
        lock (s.Gate)
            return s.Stopped;
    }

    /// <summary>
    /// A local line to every online player within presenceRadius of the knight (same landblock instance), in the World Events
    /// announce colour. Not the announcer's own radius send: WorldEventAudienceTests keeps that call to the World Events audience
    /// file (the private Avatar rule), and a Drift defense is not a World Event run, so it sends here with the same recipient rule.
    /// </summary>
    private static void Local(DriftDefenseSession s, string line)
    {
        var anchor = s.Knight?.Location ?? s.Anchor;
        var radius = (float)s.Def.PresenceRadius;

        if (anchor == null || radius <= 0 || string.IsNullOrEmpty(line))
            return;

        try
        {
            var type = WorldEventAnnouncer.ResolveAnnounceChatType(PropertyManager.GetLong("world_events_announce_chat_type").Item, out _);
            var recipients = 0;

            foreach (var player in PlayerManager.GetAllOnline())
            {
                if (player == null || !WorldEventAnnouncer.IncludesLocalRecipient(player.Guid.Full, player.Location, anchor, radius, null))
                    continue;

                player.SendMessage(line, type);
                recipients++;
            }

            log.Info($"[DRIFTTIER] {s.Tier.Id}: local recipients={recipients} text={line}");
        }
        catch (Exception ex)
        {
            log.Error($"[DRIFTTIER] {s.Tier.Id}: local line failed", ex);
        }
    }

    private static void Enqueue(Landblock landblock, Action action)
    {
        if (landblock == null)
        {
            log.Error("[DRIFTTIER] a defense action had no landblock to run on; dropped");
            return;
        }

        var chain = new ActionChain();
        chain.AddAction(landblock, action);
        chain.EnqueueChain();
    }
}

/// <summary>One strike the tick decided: the knight, the target, what the target was planned as, and the damage.</summary>
internal sealed record DriftKnightStrikeOrder(Creature Knight, Creature Target, DriftSpawnKind Kind, uint Damage);

/// <summary>One placed creature of a defense, with what it was planned as.</summary>
internal sealed record DriftSpawnedCreature(Creature Creature, DriftSpawnKind Kind, bool Seeker);

/// <summary>One portal of a running defense: its def, the resolved spot, its Position and the landblock it stands in.</summary>
internal sealed record DriftDefensePortal(DriftDefensePortalDef Def, DriftPortalSpot Spot, Position Centre, Landblock Landblock);

/// <summary>One running defense. Every mutable field is read and written under <see cref="Gate"/>.</summary>
internal sealed class DriftDefenseSession
{
    public object Gate { get; } = new object();

    public DriftTierDef Tier { get; init; }

    /// <summary>The tier's dial keys: every trash, escort and finale boss is tagged with them (never the knight).</summary>
    public DriftTierDialKeys DialKeys { get; init; }

    public DriftDefenseDef Def { get; init; }
    public long? RunId { get; init; }
    public Position Anchor { get; init; }
    public DriftTierStarter Starter { get; init; }
    public DriftDefensePlan Plan { get; init; }
    public DriftDefenseDirector Director { get; init; }
    public ThreadDefenseHoldView View { get; init; }
    public IReadOnlyList<DriftDefensePortal> Portals { get; init; }
    public Landblock AnchorLandblock { get; init; }
    public IReadOnlyList<ulong> ReleaseKeys { get; init; } = Array.Empty<ulong>();
    public DateTime StartedAt { get; init; }

    public DateTime? DirectorStartedAt { get; set; }
    public Creature Knight { get; set; }
    public bool KnightResolved { get; set; }
    public List<DriftSpawnedCreature> Creatures { get; } = new List<DriftSpawnedCreature>();
    public List<WorldObject> PortalObjects { get; } = new List<WorldObject>();
    public int Pending { get; set; }
    public int FinalePending { get; set; }
    public bool FinaleOrdered { get; set; }
    public int LastMilestone { get; set; } = 100;

    /// <summary>When the knight may strike next (defense.knightStrike); null until his first strike.</summary>
    public DateTime? NextStrikeAt { get; set; }
    public bool Finished { get; set; }
    public bool Stopped { get; set; }

    /// <summary>The finale was won: the field is cleared and the knight stands for the claim window (no End yet).</summary>
    public bool Won { get; set; }

    /// <summary>This session holds a DriftTierArena suppression on its anchor landblock (released once, in Teardown).</summary>
    public bool ArenaHeld { get; set; }

    /// <summary>The finale hazard's host (defense.finaleHazard), or null when the block has none.</summary>
    public DriftHazardHost FinaleHazardHost { get; init; }

    /// <summary>Where the finale hazard starts and stops runs (the runner's port).</summary>
    public IDriftHazardPort HazardPort { get; init; } = DriftHazardPorts.None;

    /// <summary>The next finale hazard launch may not come before this; null outside the finale.</summary>
    public DateTime? NextFinaleHazardAt { get; set; }

    /// <summary>The next "no eligible player" line may not come before this.</summary>
    public DateTime NoPlayerLogAt { get; set; }

}
