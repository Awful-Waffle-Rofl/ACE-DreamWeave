using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;

using log4net;

using ACE.Server.Entity;
using ACE.Server.Managers;
using ACE.Server.WorldObjects;

namespace ACE.Server.DriftTiers;

/// <summary>The world the manager touches, as seams. <see cref="DriftTierManager.LiveEnvironment"/> wires the real one.</summary>
public sealed class DriftTierEnvironment
{
    /// <summary>The drift_tiers_enabled master switch (new arms only; runs in flight finish).</summary>
    public Func<bool> Enabled { get; init; } = () => true;

    public Func<DateTime> Now { get; init; } = () => DateTime.UtcNow;

    /// <summary>True when the armed turn-in NPC has been destroyed (for any reason; ArmedStep decides what that means).</summary>
    public Func<object, bool> NpcGone { get; init; } = h => h == null;

    /// <summary>True while the landblock recorded at arm is still the loaded one (not unloaded, not replaced).</summary>
    public Func<object, bool> AnchorLoaded { get; init; } = _ => true;

    /// <summary>The event's current state is On (EventManager.GetEventStatus). Read inside the slot lock.</summary>
    public Func<string, bool> IsEventOn { get; init; } = _ => false;

    public IDriftDefenseRunner Defense { get; init; } = new LoggingDriftDefenseRunner();

    public IDriftTierRefund Refund { get; init; } = new LoggingDriftTierRefund();

    public DriftTierEventLock EventLock { get; init; } = new DriftTierEventLock();

    /// <summary>Holds the retail event OFF (EventManager.StopEvent). Called INSIDE the slot lock; must never call back into the manager.</summary>
    public Action<string> StopEvent { get; init; } = _ => { };

    /// <summary>
    /// Restarts the retail event on End (EventManager.StartEvent; the lock is released first, so the guard passes it). Called
    /// INSIDE the slot lock; must never call back into the manager.
    /// </summary>
    public Action<string> StartEvent { get; init; } = _ => { };

    /// <summary>
    /// A server-wide announcement, already filled (the live one is the channel the defense's announcements.start uses:
    /// WorldEventAnnouncer.Broadcast of a Global line, relayed to Discord). Called outside every lock. Default inert.
    /// </summary>
    public Action<string> Announce { get; init; } = _ => { };

    /// <summary>A tier's live difficulty dials, for /drifttier status (DriftTierTunables.Read live). Default: every dial at its default.</summary>
    public Func<string, DriftTierDials> Dials { get; init; } = _ => DriftTierDials.Defaults;

    /// <summary>A tier's live summoner-site hazard runs, one status line each (DriftSummoner.Live.HazardRuns live). Default: none.</summary>
    public Func<string, IReadOnlyList<string>> SiteHazardStatus { get; init; } = _ => Array.Empty<string>();
}

public enum DriftTierArmRefusal
{
    None,
    UnknownTier,
    Disabled,
    Draft,
    NotIdle,

    /// <summary>The tier is summoner-only (no turnIn, no defense): there is nothing to arm.</summary>
    SummonerOnly,
}

/// <summary>
/// The Drift Tier state machine host: one <see cref="DriftTierSlot"/> per tier id, each under its own lock.
///
/// THREADING. <see cref="Arm"/> runs on the turn-in NPC's landblock thread (the DriftTier emote) or the command thread (admin);
/// <see cref="TickAt"/> runs on the world thread; <see cref="End"/> can come from any of them or the defense runtime. Every state
/// change, the retail-lock bookkeeping and the EventManager stop/start happen inside the slot lock (so an Arm and an End that
/// interleave cannot leave the event off with no holder); the defense runner and the refund are called after it is released,
/// so a runner that calls End from inside Start cannot deadlock. After Defense.Start returns the run is re-checked: if it was
/// ended meanwhile (a console /drifttier end runs off the world thread) the defense is stopped again.
///
/// RETAIL LOCK. Arm adds the tier's retailLock event to the lock (EventManager.StartEvent then refuses it and the reads report
/// it Off) and stops it. End releases the lock and starts the event again only when retail wanted it running (it was On at arm,
/// or a start was refused meanwhile, such as the counter's +180 s re-arm) and retailLock.restartUnlessEvent is not running.
/// </summary>
public sealed class DriftTierManager
{
    private static readonly ILog log = LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);

    public const double TickSeconds = 1.0;

    private readonly DriftTierEnvironment env;
    private readonly ConcurrentDictionary<string, DriftTierSlot> slots = new ConcurrentDictionary<string, DriftTierSlot>(StringComparer.OrdinalIgnoreCase);
    private long nextRunId;
    private DateTime nextTickAt = DateTime.MinValue;

    public DriftTierManager(DriftTierEnvironment env, DriftTierStore store = null)
    {
        this.env = env ?? throw new ArgumentNullException(nameof(env));
        Store = store ?? DriftTierStore.Empty;
    }

    /// <summary>The loaded tiers. Swapped whole by a reload; a run in flight keeps the definition it was armed with.</summary>
    public DriftTierStore Store { get; private set; }

    public DriftTierEnvironment Environment => env;

    public void ReplaceStore(DriftTierStore store) => Store = store ?? DriftTierStore.Empty;

    private DriftTierSlot Slot(string tierId) => slots.GetOrAdd(tierId, id => new DriftTierSlot(id));

    public DriftTierState StateOf(string tierId)
    {
        if (tierId == null || !slots.TryGetValue(tierId, out var slot))
            return DriftTierState.Idle;

        lock (slot.Sync)
            return slot.State;
    }

    /// <summary>The current run of <paramref name="tierId"/>, or null while Idle.</summary>
    public DriftTierRun RunOf(string tierId)
    {
        if (tierId == null || !slots.TryGetValue(tierId, out var slot))
            return null;

        lock (slot.Sync)
            return slot.Run;
    }

    /// <summary>
    /// Idle -> Armed. Refuses an unknown tier, a summoner-only tier, the master switch off, a draft tier, or a tier not Idle (a double arm). On success
    /// locks and stops the tier's retail event. <paramref name="ignoreMasterSwitch"/> is for the admin arm only, and
    /// <paramref name="allowDraft"/> for the admin /drifttier defense test start only (a draft's defense still has to be runnable,
    /// or its Start throws and the run aborts).
    /// </summary>
    public DriftTierArmRefusal Arm(string tierId, DriftTierArmRequest request, out DriftTierRun run, bool ignoreMasterSwitch = false, bool allowDraft = false)
    {
        run = null;
        var tier = Store.Get(tierId);

        if (tier == null)
            return DriftTierArmRefusal.UnknownTier;

        if (tier.IsSummonerOnly)
            return DriftTierArmRefusal.SummonerOnly;

        if (!ignoreMasterSwitch && !MasterSwitch())
            return DriftTierArmRefusal.Disabled;

        if (!tier.Enabled && !allowDraft)
            return DriftTierArmRefusal.Draft;

        var slot = Slot(tier.Id);

        lock (slot.Sync)
        {
            if (!slot.TryArm(tier, request, Interlocked.Increment(ref nextRunId), env.Now(), out run))
                return DriftTierArmRefusal.NotIdle;

            var lockedEvent = run.LockedEvent;

            if (lockedEvent != null)
            {
                var wasOn = Probe(() => env.IsEventOn(lockedEvent), $"{tier.Id}: reading retail event {lockedEvent}");
                env.EventLock.Lock(lockedEvent, tier.Id, wasOn);
                Call(() => env.StopEvent(lockedEvent), $"{tier.Id}: stopping retail event {lockedEvent}");
            }
        }

        log.Info($"[DRIFTTIER] {tier.Id}: armed (run {run.RunId}) by {request?.Starter?.Name} at {request?.Position}, npc 0x{request?.NpcGuid:X8}, expires {request?.NpcExpiresAt:O}");

        return DriftTierArmRefusal.None;
    }

    /// <summary>Records the tomes the turn-in actually took for the current run (refunded on Abort). False when that run is no longer current.</summary>
    public bool NoteTomesTaken(string tierId, long runId, IReadOnlyList<uint> taken)
    {
        if (tierId == null || !slots.TryGetValue(tierId, out var slot))
            return false;

        lock (slot.Sync)
        {
            if (slot.Run == null || slot.Run.RunId != runId)
                return false;

            slot.Run.TakenTomeWcids = (taken ?? Array.Empty<uint>()).ToList();

            // The escrow's pending stamp, under the lock: an End of this run can only come after it, so its refund or settle sees it.
            if (slot.Run.TakenTomeWcids.Count > 0)
            {
                var run = slot.Run;
                Call(() => env.Refund.OnTomesTaken(run.Tier, run.Starter), $"{run.Tier.Id}: pending stamp");
            }

            return true;
        }
    }

    /// <summary>
    /// Armed or Active -> Idle. An Active run's defense is stopped FIRST, then the retail lock is released and the event restarted; an Abort
    /// refunds the taken tomes. <paramref name="runId"/>, when given, makes a stale End (an older run's) a no-op. False when the
    /// tier was already Idle.
    /// </summary>
    public bool End(string tierId, DriftTierEndReason reason, string why = null, long? runId = null)
    {
        if (tierId == null || !slots.TryGetValue(tierId, out var slot))
            return false;

        // A won defense in its claim window (the rewards are stamped) ends as a success, never an Abort: no tome refund.
        if (reason == DriftTierEndReason.Abort && Probe(() => env.Defense.HasWon(tierId), $"{tierId}: defense HasWon"))
        {
            log.Info($"[DRIFTTIER] {tierId}: abort requested after the defense was won ({why ?? "no reason"}); ending it as Success");
            reason = DriftTierEndReason.Success;
        }

        DriftTierRun ended;
        var restarted = false;
        var handedOn = false;

        lock (slot.Sync)
        {
            if (!slot.TryEnd(runId, out ended))
                return false;
        }

        // The defense is torn down FIRST (review item 4), outside the slot lock, for the run captured above: an admin end or a
        // shutdown arrives here with the field still standing, and the retail event must not restart into it.
        if (ended.State == DriftTierState.Active)
            Call(() => env.Defense.Stop(ended.Tier, reason), $"{ended.Tier.Id}: defense stop");

        lock (slot.Sync)
        {
            var lockedEvent = ended.LockedEvent;

            if (lockedEvent != null)
            {
                // A new run of this tier armed while the defense was torn down holds the same event (the lock is per tier):
                // it keeps the hold and releases it at its own End.
                if (slot.Run != null && slot.Run.LockedEvent == lockedEvent)
                    handedOn = true;
                else
                {
                    var release = env.EventLock.Unlock(lockedEvent, ended.Tier.Id);
                    var unless = ended.RestartUnlessEvent;
                    var blocked = unless != null && Probe(() => env.IsEventOn(unless), $"{ended.Tier.Id}: reading {unless}");

                    if (ShouldRestart(release, blocked))
                    {
                        Call(() => env.StartEvent(lockedEvent), $"{ended.Tier.Id}: restarting retail event {lockedEvent}");
                        restarted = true;
                    }
                }
            }
        }

        log.Info($"[DRIFTTIER] {ended.Tier.Id}: run {ended.RunId} ended {reason} from {ended.State}{(why == null ? "" : $" ({why})")}{(ended.LockedEvent == null ? "" : handedOn ? $", {ended.LockedEvent} stays held by run {slot.Run?.RunId}" : restarted ? $", restarted {ended.LockedEvent}" : $", left {ended.LockedEvent} as it is")}");

        if (reason == DriftTierEndReason.Abort)
            Call(() => env.Refund.Refund(ended.Tier, ended.Starter, ended.TakenTomeWcids, why ?? "abort"), $"{ended.Tier.Id}: refund");
        else
            Call(() => env.Refund.OnSettled(ended.Tier, ended.Starter, reason), $"{ended.Tier.Id}: settle");

        return true;
    }

    /// <summary>
    /// End's restart rule: the event is free of every tier, retail wanted it running (it was On when first locked, or a start
    /// was refused while held), and the restartUnlessEvent is not running. Pure.
    /// </summary>
    public static bool ShouldRestart(DriftTierEventRelease release, bool restartUnlessEventRunning)
        => release.Free && (release.WasOnAtLock || release.StartRefused) && !restartUnlessEventRunning;

    /// <summary>World-thread tick, self-rate-limited to <see cref="TickSeconds"/>.</summary>
    public void Tick()
    {
        var now = env.Now();

        if (now < nextTickAt)
            return;

        nextTickAt = now.AddSeconds(TickSeconds);
        TickAt(now);
    }

    /// <summary>
    /// One pass: an Armed tier whose turn-in NPC is gone goes Active and its defense starts; one still present past
    /// turnIn.maxArmedSeconds is aborted. A defense start that throws aborts the run.
    /// </summary>
    public void TickAt(DateTime now)
    {
        foreach (var slot in slots.Values)
        {
            DriftTierRun toStart = null;
            DriftTierRun toAbort = null;
            string abortWhy = null;

            lock (slot.Sync)
            {
                var run = slot.Run;

                if (run == null || run.State != DriftTierState.Armed)
                    continue;

                // run.Tier.TurnIn is non-null here: Arm refuses a summoner-only tier before a run can exist.
                var adminArm = run.NpcHandle == null;
                var gone = !adminArm && Probe(() => env.NpcGone(run.NpcHandle), $"{run.Tier.Id}: NpcGone");
                var anchorLoaded = gone && Probe(() => env.AnchorLoaded(run.AnchorHandle), $"{run.Tier.Id}: AnchorLoaded");

                switch (DriftTierSlot.ArmedStep(adminArm, gone, now, run.ArmedAt, run.Tier.TurnIn.MaxArmedSeconds, run.NpcExpiresAt, anchorLoaded))
                {
                    case DriftArmedStep.Activate:
                        if (slot.TryActivate(now))
                            toStart = run;
                        break;

                    case DriftArmedStep.AbortVanished:
                        toAbort = run;
                        abortWhy = anchorLoaded
                            ? $"turn-in NPC vanished before its lifespan ended (expected {run.NpcExpiresAt:O})"
                            : "the turn-in NPC's landblock unloaded";
                        break;

                    case DriftArmedStep.AbortTimedOut:
                        toAbort = run;
                        abortWhy = $"turn-in NPC still present after {run.Tier.TurnIn.MaxArmedSeconds} s";
                        break;
                }
            }

            if (toStart != null)
                StartDefense(slot, toStart);

            if (toAbort != null)
                End(toAbort.Tier.Id, DriftTierEndReason.Abort, abortWhy, toAbort.RunId);
        }

        // The defense runner's own pass (waves, outcome), outside every slot lock: it reports through End.
        Call(() => env.Defense.Tick(now), "defense tick");
    }

    /// <summary>
    /// Starts the defense outside the lock. A throw aborts the run. If the run was ended while Start ran (a console
    /// /drifttier end runs off the world thread, so its Stop can land before this Start), the defense is stopped again.
    /// </summary>
    private void StartDefense(DriftTierSlot slot, DriftTierRun run)
    {
        log.Info($"[DRIFTTIER] {run.Tier.Id}: run {run.RunId} active (turn-in NPC's lifespan ended)");

        try
        {
            env.Defense.Start(run.Tier, run.Position, run.Starter);
        }
        catch (Exception ex)
        {
            log.Error($"[DRIFTTIER] {run.Tier.Id}: defense start threw; aborting run {run.RunId}", ex);
            End(run.Tier.Id, DriftTierEndReason.Abort, "defense start failed", run.RunId);
            return;
        }

        bool stillCurrent;

        lock (slot.Sync)
            stillCurrent = ReferenceEquals(slot.Run, run);

        if (!stillCurrent)
        {
            log.Warn($"[DRIFTTIER] {run.Tier.Id}: run {run.RunId} ended while its defense was starting; stopping it again");
            Call(() => env.Defense.Stop(run.Tier, DriftTierEndReason.Abort), $"{run.Tier.Id}: defense stop after a raced end");
        }
    }

    /// <summary>Ends every Armed or Active tier with Abort (refunding its tomes). The world-thread shutdown hook.</summary>
    public void Shutdown()
    {
        foreach (var id in slots.Keys.ToList())
            End(id, DriftTierEndReason.Abort, "server shutdown");
    }

    /// <summary>One line per known tier, for /drifttier status.</summary>
    public IReadOnlyList<string> StatusLines()
    {
        var lines = new List<string>();
        var now = env.Now();

        foreach (var tier in Store.Tiers)
        {
            var run = RunOf(tier.Id);
            var state = run?.State ?? DriftTierState.Idle;
            var detail = run == null
                ? ""
                : $", run {run.RunId} by {run.Starter?.Name ?? "?"}, armed {(int)(now - run.ArmedAt).TotalSeconds} s ago" + (run.LockedEvent != null ? $", holding {run.LockedEvent}" : "");

            lines.Add($"{tier.Id} ({tier.DisplayName}){(tier.Enabled ? "" : tier.HeldReason != null ? " [" + tier.HeldReason + "]" : " [draft]")}{(tier.IsSummonerOnly ? " [summoner-only]" : "")}: {state}{detail}");

            try
            {
                lines.Add("  " + DriftTierTunables.Describe(env.Dials(tier.Id) ?? DriftTierDials.Defaults, tier.DefenseDef != null));
                lines.AddRange(env.SiteHazardStatus(tier.Id).Select(l => "  " + l));
            }
            catch (Exception ex)
            {
                log.Error($"[DRIFTTIER] {tier.Id}: dial or hazard status threw", ex);
            }

            if (state == DriftTierState.Active)
            {
                try
                {
                    lines.AddRange(env.Defense.StatusLines(tier.Id).Select(l => "  " + l));
                }
                catch (Exception ex)
                {
                    log.Error($"[DRIFTTIER] {tier.Id}: defense status threw", ex);
                }
            }
        }

        // runs whose tier a reload removed
        foreach (var slot in slots.Values)
        {
            var run = RunOf(slot.TierId);

            if (run != null && Store.Get(slot.TierId) == null)
                lines.Add($"{slot.TierId} (removed by reload): {run.State}, run {run.RunId}");
        }

        return lines;
    }

    /// <summary>The master switch, read safely (a throw reads as off).</summary>
    public bool MasterSwitch()
    {
        try
        {
            return env.Enabled();
        }
        catch (Exception ex)
        {
            log.Error("[DRIFTTIER] reading drift_tiers_enabled threw; treating it as off", ex);
            return false;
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
            log.Error($"[DRIFTTIER] {what} threw; reading it as false", ex);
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
            log.Error($"[DRIFTTIER] {what} threw", ex);
        }
    }

    // ---- the live instance -------------------------------------------------------------------------------------------

    /// <summary>The live manager; null until <see cref="Initialize"/>.</summary>
    public static DriftTierManager Live { get; private set; }

    /// <summary>The real world: the tunable, the NPC's IsDestroyed, EventManager, the live event lock, the live defense runner and the live tome escrow.</summary>
    public static DriftTierEnvironment LiveEnvironment() => new DriftTierEnvironment
    {
        Enabled = () => PropertyManager.GetBool("drift_tiers_enabled").Item,
        Now = () => DateTime.UtcNow,
        NpcGone = h => h is not WorldObject wo || wo.IsDestroyed,
        AnchorLoaded = h => h is Landblock lb && LandblockManager.IsCurrentInstance(lb),
        IsEventOn = name => EventManager.GetEventStatus(name) == ACE.Entity.Enum.GameEventState.On,
        EventLock = DriftTierEventLock.Live,
        StopEvent = name => EventManager.StopEvent(name, null, null),
        StartEvent = name => EventManager.StartEvent(name, null, null),
        Defense = DriftDefenseRunner.CreateLive(),
        Refund = DriftTierRefund.Live,
        Dials = DriftTierTunables.Read,
        SiteHazardStatus = id => DriftSummoner.Live.HazardRuns()
            .Where(r => string.Equals(r.Site.Split('/')[0], id, StringComparison.OrdinalIgnoreCase))
            .Select(r => $"site hazard {r.Site} instance 0x{r.Instance:X8}: {r.Runs.Count} run(s) live{(r.Runs.Count > 0 ? " (" + string.Join(", ", r.Runs.Select(x => "#" + x)) + ")" : "")}")
            .ToList(),
        Announce = text => ACE.Server.WorldEvents.WorldEventAnnouncer.Broadcast(ACE.Server.WorldEvents.WorldEventAnnouncer.Global(text), relayToDiscord: true),
    };

    /// <summary>Startup, after EventManager.Initialize. Loads Content/drift-tiers. Never throws.</summary>
    public static void Initialize()
    {
        try
        {
            Live = new DriftTierManager(LiveEnvironment(), DriftTierStore.LoadFromServerConfig());

            // The summoner's scaling memo: built here (startup, after WorldEventHooks) rather than on a landblock thread at first use.
            DriftSummoner.WarmLevels(Live.Store);
        }
        catch (Exception ex)
        {
            log.Error("[DRIFTTIER] Initialize threw; Drift Tiers are unavailable for this session", ex);
        }
    }

    /// <summary>The world-thread tick (WorldManager.UpdateGameWorld).</summary>
    public static void TickLive()
    {
        // Isolated: a throwing tier tick must never skip the summoner (its window pass is what releases retail's door and wave 1).
        RunIsolated("tier tick", () => Live?.Tick());

        // The Drift Summoner's sets: a gone set starts its re-arm cooldown; a set past its TTL is despawned. Its window pass
        // releases pedestal windows. DriftSummoner.TickLive isolates its own two passes; this catch is the backstop.
        RunIsolated("summoner tick", () => DriftSummoner.TickLive());
    }

    /// <summary>Runs one world-tick pass; a throw is logged and swallowed so the passes after it still run. World thread.</summary>
    internal static void RunIsolated(string what, Action pass)
    {
        try
        {
            pass?.Invoke();
        }
        catch (Exception ex)
        {
            log.Error($"[DRIFTTIER] {what} threw; the other passes still run", ex);
        }
    }

    /// <summary>The world-thread shutdown hook (WorldManager, beside WorldEventHooks.OnShutdown).</summary>
    public static void OnShutdown()
    {
        Live?.Shutdown();
    }

    /// <summary>
    /// Re-reads Content/drift-tiers. Runs in flight keep their definitions. Pedestal windows whose tier, site or window the new
    /// store dropped (or whose tier it disabled) release at once (DriftSummoner.ApplyStoreReplacedLive).
    /// </summary>
    public static DriftTierStore ReloadLive()
    {
        var store = DriftTierStore.LoadFromServerConfig();
        Live?.ReplaceStore(store);
        DriftSummoner.WarmLevels(store);
        DriftSummoner.ApplyStoreReplacedLive(store);
        return store;
    }
}
