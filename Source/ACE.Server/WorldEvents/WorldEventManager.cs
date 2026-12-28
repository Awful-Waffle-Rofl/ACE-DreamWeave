using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;

using ACE.Common;
using ACE.Database;
using ACE.Entity;
using ACE.Entity.Enum.Properties;
using ACE.Server.Entity;
using ACE.Server.Managers;
using ACE.Server.TestYourMight;
using ACE.Server.WorldEvents.Defs;
using ACE.Server.WorldEvents.Objectives;
using ACE.Server.WorldObjects;

using log4net;

namespace ACE.Server.WorldEvents
{
    /// <summary>
    /// Why <see cref="WorldEventManager.TryStart(WorldEventRequest, out WorldEvent, out string, out WorldEventStartRefusal)"/>
    /// refused, in its fixed refusal order. The human text still travels in the error string; this is the
    /// value a caller maps on.
    /// </summary>
    public enum WorldEventStartRefusal
    {
        None,
        Disabled,
        AlreadyRunning,
        NoAxes,
        InvalidDurations,
        CompositionFailed,
        ObjectiveFailed,

        /// <summary>A Test Your Might contest is still running (after an event, or admin-started). Appended last so the earlier values keep their numbers.</summary>
        ContestRunning
    }

    /// <summary>Why <see cref="WorldEventManager.TryStopCurrent"/> refused.</summary>
    public enum WorldEventStopRefusal
    {
        None,
        NotRunning,
        RunChanged,

        /// <summary>The expected run is current but has already resolved; its claim window may be open.</summary>
        Finished
    }

    /// <summary>
    /// The World Events entry point (TECH-DESIGN 2.1). Owns the single running event (hard cap of 1 per
    /// decision C14), the composition axis store, and the family catalog.
    ///
    /// NEVER "EventManager" - that name is taken by the retail game-event system in Managers/EventManager.cs.
    ///
    /// Everything here is inert while the "world_events_enabled" server property is false.
    /// </summary>
    public static class WorldEventManager
    {
        private static readonly ILog log = LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);

        /// <summary>
        /// Guards Current / Store / Catalog against a command handler racing the world tick. Monitor is
        /// reentrant, so TryStart can call TryCompose without deadlocking.
        /// </summary>
        private static readonly object sync = new object();

        private static int runIdCounter;

        private static double nextTickTime;

        /// <summary>Family ids already warned about as catalog-only, reset on every catalog rebuild.</summary>
        private static readonly HashSet<string> warnedSynthesizedFamilies = new HashSet<string>();

        /// <summary>The one running event, or null. Cleared as soon as a run reaches Done.</summary>
        public static WorldEvent Current { get; private set; }

        /// <summary>
        /// The run with id <paramref name="runId"/>, or null. Only the current run can match today: a finished
        /// run is cleared from <see cref="Current"/> and nothing else is kept. Reads Current once.
        /// </summary>
        public static WorldEvent FindRun(uint runId) => FindRun(Current, runId);

        /// <summary>Pure core of <see cref="FindRun(uint)"/>: <paramref name="current"/> when its RunId matches, else null.</summary>
        internal static WorldEvent FindRun(WorldEvent current, uint runId) =>
            current != null && current.RunId == runId ? current : null;

        /// <summary>Immutable axis store. Reload swaps the reference; a running event keeps its own snapshot.</summary>
        public static WorldEventAxisStore Store { get; private set; } = WorldEventAxisStore.Empty;

        /// <summary>Family id -> members, built from a targeted flagged-wcid query plus the species tables (C2, C15).</summary>
        public static WorldEventCatalog Catalog { get; private set; } = WorldEventCatalog.Empty;

        public static bool Enabled => PropertyManager.GetBool("world_events_enabled").Item;

        /// <summary>
        /// The radius death protection covers around the anchor: the run's participant radius (WorldEvent.EffectiveParticipantRadius),
        /// which is the source's rewardRadius exactly unless the objective sets its own. 0 without a run.
        /// </summary>
        internal static float DeathProtectionRadius(WorldEvent evt) => evt?.EffectiveParticipantRadius ?? 0f;

        /// <summary>
        /// Whether a player death at <paramref name="loc"/> should waive vitae, item loss and enchantment
        /// purge (Asheron's Protection): the world_events master switch AND world_event_death_protection are
        /// both on, the current run is Announced OR Active (not yet Resolved), and <paramref name="loc"/> is
        /// in the SAME landblock instance as the event anchor and within the anchor's reward radius - the
        /// same containment rule <see cref="WorldEventAudienceSampler.Sample"/> uses for audience/reward
        /// eligibility, and the same radius (<see cref="DeathProtectionRadius"/>: the run's participant radius, the source's rewardRadius unless the objective sets its own) every other "is
        /// this player at the event" check in this system already reads (see
        /// <see cref="WorldEvent.SampleAudience"/> and <see cref="WorldEventRewardDelivery.SpawnCaches"/>).
        ///
        /// A death inside a live <see cref="ProtectedZoneRegistry"/> zone (the post-event contest) is protected too,
        /// gated on world_event_death_protection alone - see <see cref="ProtectedZoneRegistry"/>.
        ///
        /// Announced is included, not just Active, because Asheron's start line broadcasts at the Announced
        /// transition (WorldEvent.Stage), up to AnnounceLeadSeconds (default 30s) before the run reaches
        /// Active - without this, a death in that window would hear "fight without fear" and then take the
        /// normal penalty anyway.
        ///
        /// Called from the player death path (Player_Death.cs), so this must never throw: any internal
        /// failure - a property read, a null composition, anything - is caught and treated as "not
        /// protected", which is the safe direction (a death simply keeps its normal penalties).
        /// </summary>
        public static bool ProtectsDeathAt(Position loc)
        {
            try
            {
                // world_events_enabled is read on its own: a failure there only turns off the event half, the
                // contest-zone half below is gated on world_event_death_protection alone.
                var worldEventsEnabled = false;

                try
                {
                    worldEventsEnabled = Enabled;
                }
                catch (Exception ex)
                {
                    log.Warn("[WORLDEVENT] could not read world_events_enabled; treating the event half of death protection as off", ex);
                }

                bool deathProtectionEnabled;

                try
                {
                    deathProtectionEnabled = PropertyManager.GetBool("world_event_death_protection").Item;
                }
                catch (Exception ex)
                {
                    log.Warn("[WORLDEVENT] could not read world_event_death_protection; treating death protection as off", ex);
                    return false;
                }

                var evt = Current;

                if (ProtectsDeathAtCore(worldEventsEnabled, deathProtectionEnabled, evt?.State,
                        loc, evt?.Composition?.AnchorPosition, DeathProtectionRadius(evt)))
                    return true;

                // Post-event contest zones (Test Your Might). Gated on world_event_death_protection alone, so a
                // world_events_enabled of false still allows this half.
                return ProtectedZoneRegistry.Protects(loc, DateTime.UtcNow);
            }
            catch (Exception ex)
            {
                log.Warn("[WORLDEVENT] ProtectsDeathAt threw; treating death protection as off", ex);
                return false;
            }
        }

        /// <summary>
        /// Presence payout: a player died. Forwards to the current run, which starts the death grace when the
        /// death is inside its arena while the window is open (WorldEvent.OnPlayerDied). Called from Player.Die
        /// beside <see cref="ProtectsDeathAt"/>, on a landblock thread.
        ///
        /// Costs one field read when no run exists, and never throws: a failure here must never touch the death
        /// itself, and the worst it can cost is a missed grace.
        /// </summary>
        public static void OnPlayerDied(Player player)
        {
            var evt = Current;

            if (evt == null || player == null)
                return;

            try
            {
                evt.OnPlayerDied(player.Guid.Full, player.Location);
            }
            catch (Exception ex)
            {
                log.Warn("[WORLDEVENT] OnPlayerDied threw; the death grace was not applied", ex);
            }
        }

        /// <summary>
        /// Pure core of <see cref="ProtectsDeathAt"/> (D6 - no PropertyManager, no Player, no Current): takes
        /// every input as a plain value so a unit test can exercise state gating, radius containment, and
        /// instance mismatch without a live event or a property store.
        /// </summary>
        internal static bool ProtectsDeathAtCore(bool worldEventsEnabled, bool deathProtectionEnabled,
            WorldEventState? state, Position loc, Position anchor, float radius)
        {
            if (!worldEventsEnabled || !deathProtectionEnabled)
                return false;

            if (state != WorldEventState.Announced && state != WorldEventState.Active)
                return false;

            if (loc == null || anchor == null || radius <= 0)
                return false;

            if (loc.Instance != anchor.Instance)
                return false;

            return loc.DistanceTo(anchor) <= radius;
        }

        /// <summary>
        /// Called once from Program.cs, after EventManager.Initialize(). Loads the axis store and builds the
        /// family catalog.
        ///
        /// Never throws: a broken axis folder or an unreachable world database must not stop the server
        /// from booting, it just leaves the system unable to start an event.
        ///
        /// The build runs OUTSIDE <see cref="sync"/> and only the finished store and catalog are published
        /// under it. Program.cs runs this after WorldManager.Initialize has started the world thread, and
        /// the very first <see cref="Tick"/> takes <see cref="sync"/>; while the build held the lock (the
        /// catalog alone is ~16 s of lazy per-wcid world-DB reads on stage), that first Tick blocked for
        /// the whole build and world-loop iteration 1 logged SLOW_TICK total_ms=17274 / 18034 with all of
        /// it in ph_world_managers (stage 2026-09-21 21:14:58 and 19:29:32).
        /// </summary>
        public static void Initialize()
        {
            InitializeWith(LoadStoreAndCatalog);

            // Never throws, and publishes under its own lock (WorldEventTownIndex.Load).
            WorldEventTownIndex.Load();
        }

        /// <summary>
        /// Test seam for <see cref="Initialize"/> (InternalsVisibleTo, ACE.Server.csproj:15): runs
        /// <paramref name="load"/> with <see cref="sync"/> NOT held, then publishes its result under it.
        /// </summary>
        internal static void InitializeWith(Func<(WorldEventAxisStore Store, WorldEventCatalog Catalog)> load)
        {
            try
            {
                var (store, catalog) = load();

                Publish(store, catalog);
            }
            catch (Exception ex)
            {
                log.Error("[WORLDEVENT] Initialize failed; world events will refuse to start", ex);
            }
        }

        /// <summary>
        /// Swaps in a fully built store and its catalog as one step, so no reader holding the lock ever sees
        /// a new store paired with the previous catalog. The synthesized-family warnings are per catalog
        /// build, so they reset here.
        /// </summary>
        private static void Publish(WorldEventAxisStore store, WorldEventCatalog catalog)
        {
            lock (sync)
            {
                Store = store;
                Catalog = catalog;
                warnedSynthesizedFamilies.Clear();
            }
        }

        private static (WorldEventAxisStore Store, WorldEventCatalog Catalog) LoadStoreAndCatalog()
        {
            var store = WorldEventAxisStore.LoadFromServerConfig();

            foreach (var diagnostic in store.Diagnostics)
                log.Warn($"[WORLDEVENT] axis: {diagnostic}");

            // Notes are working-as-intended outcomes, so they stay off the WARN channel - see
            // WorldEventAxisStore.Notes for why that separation matters. The count still appears
            // in the summary line below, so a boot never hides that they happened.
            foreach (var note in store.Notes)
                log.Debug($"[WORLDEVENT] axis note: {note}");

            log.Info($"[WORLDEVENT] axes loaded: sources={store.Sources.Count} families={store.Families.Count} bosses={store.Bosses.Count} goals={store.Goals.Count} rewards={store.Rewards.Count} anchors={store.Anchors.Count} diagnostics={store.Diagnostics.Count} notes={store.Notes.Count}");

            var catalog = BuildCatalog(store);

            WarnUnknownMinionFamilies(store, catalog);

            return (store, catalog);
        }

        /// <summary>
        /// A named boss's minionFamilyIds that the composer would refuse (neither in families.json / a species table nor in the weenie
        /// catalog; the same <see cref="WorldEventComposer.FamilyKnown"/> test). The store cannot make this check - it never sees the
        /// catalog - so it is a boot warning here, and an explicit start of that boss is refused with "unknown family".
        /// </summary>
        internal static void WarnUnknownMinionFamilies(WorldEventAxisStore store, WorldEventCatalog catalog)
        {
            foreach (var boss in store?.Bosses?.Values ?? Enumerable.Empty<BossDef>())
            {
                foreach (var id in boss?.MinionFamilyIds ?? new List<string>())
                {
                    if (!WorldEventComposer.FamilyKnown(store, catalog, id))
                        log.Warn($"[WORLDEVENT] boss '{boss.Id}' names minion family '{id}', which is in neither the axis files nor the weenie catalog; starting that boss will be refused");
                }
            }
        }

        /// <summary>
        /// Builds the family catalog from a targeted world-database read rather than a full weenie-cache
        /// warm-up (TECH-DESIGN C15, 2026-08-16): one indexed query for every wcid flagged
        /// PropertyBool.WorldEventCreature, unioned with every wcid referenced by a species table
        /// (WorldEventCatalogBuilder.CollectWcids), each then resolved with a lazy per-wcid
        /// DatabaseManager.World.GetCachedWeenie read. This replaces the old CacheAllWeenies() boot warm-up,
        /// which paid a 10+ second cost to iterate every weenie in the world database just to find the
        /// handful carrying the flag.
        ///
        /// Pure with respect to this manager's state: it reads only <paramref name="store"/> and returns the
        /// catalog, so callers can run it without holding <see cref="sync"/> and publish afterwards.
        /// </summary>
        private static WorldEventCatalog BuildCatalog(WorldEventAxisStore store)
        {
            try
            {
                var stopwatch = Stopwatch.StartNew();

                var flagged = DatabaseManager.World.GetWeenieClassIdsWithBool((ushort)PropertyBool.WorldEventCreature, true);

                var tableIds = store.SpeciesTables.Values
                    .SelectMany(t => t?.Members ?? new List<SpeciesMemberDef>())
                    .Select(m => m?.Wcid ?? 0)
                    .Where(w => w != 0)
                    .Distinct()
                    .Count();

                var wcids = WorldEventCatalogBuilder.CollectWcids(flagged, store.SpeciesTables.Values);

                var weenies = wcids.Select(DatabaseManager.World.GetCachedWeenie).Where(w => w != null).ToList();

                var catalog = WorldEventCatalogBuilder.Build(weenies, store.SpeciesTables.Values, out var diagnostics);

                stopwatch.Stop();

                foreach (var diagnostic in diagnostics)
                    log.Warn($"[WORLDEVENT] catalog: {diagnostic}");

                log.Info($"[WORLDEVENT] catalog built: flaggedIds={flagged.Count} tableIds={tableIds} resolved={weenies.Count} families={catalog.Families.Count} members={catalog.MemberCount} tables={store.SpeciesTables.Count} diagnostics={catalog.Diagnostics.Count} in {stopwatch.ElapsedMilliseconds} ms");

                return catalog;
            }
            catch (Exception ex)
            {
                log.Error("[WORLDEVENT] catalog build failed; no family will resolve", ex);
                return WorldEventCatalog.Empty;
            }
        }

        /// <summary>
        /// One second of manager time, self-throttled off the world tick (which runs far faster). Never
        /// throws: anything escaping the running event aborts that event rather than the world thread.
        /// </summary>
        public static void Tick()
        {
            try
            {
                var now = Time.GetUnixTime();

                if (now < nextTickTime)
                    return;

                nextTickTime = now + 1.0;

                // The daily scheduler runs every manager second whether or not a run is current, so it sits
                // before the no-event early return below. It never throws.
                WorldEventScheduler.TickLive();

                WorldEvent evt;

                lock (sync)
                {
                    ClearCurrentIfDone();
                    evt = Current;
                }

                if (evt == null)
                    return;

                // Deliberately ticked outside the lock on a local reference: a Finish raised from inside
                // Tick reenters nothing the manager is iterating.
                evt.Tick(now);

                lock (sync)
                    ClearCurrentIfDone();
            }
            catch (Exception ex)
            {
                log.Error("[WORLDEVENT] Tick threw; aborting the current event", ex);

                try
                {
                    Current?.Finish(WorldEventOutcome.AbortedError);
                }
                catch (Exception inner)
                {
                    log.Error("[WORLDEVENT] abort after a Tick failure also threw", inner);
                }

                lock (sync)
                    ClearCurrentIfDone();
            }
        }

        /// <summary>Must be called under <see cref="sync"/>.</summary>
        private static void ClearCurrentIfDone()
        {
            if (Current != null && Current.State == WorldEventState.Done)
            {
                log.Info($"[WORLDEVENT] run={Current.RunId} cleared (outcome={Current.Outcome})");
                Current = null;
            }
        }

        /// <summary>
        /// Pure resolution of axis ids into definitions - no side effects, nothing staged. Used by
        /// TryStart, by "--dry" and by "/worldevent simulate".
        /// </summary>
        public static bool TryCompose(WorldEventRequest request, out WorldEventComposition composition, out string error)
        {
            var store = Store;

            var composed = WorldEventComposer.TryCompose(store, Catalog, request, out composition, out error);

            if (composed)
                WarnSynthesizedFamilies(store, composition);

            return composed;
        }

        /// <summary>
        /// How many composed candidates a RANDOM start tries, in the weighted draw order, before it gives up: a candidate the
        /// goal's start-spot rule or the objective factory refuses is logged and the next one is tried. A pinned start is
        /// always one candidate.
        /// </summary>
        public const int MaxRandomStartCandidates = 8;

        /// <summary>
        /// The candidates TryStart walks: for a random request the composer's lazy weighted sequence
        /// (<see cref="WorldEventComposer.RandomCompositions"/>), else the single result of <see cref="TryCompose"/>. Either
        /// way the sequence ends with one step whose composition is null and whose error is the composition refusal.
        /// </summary>
        private static IEnumerable<WorldEventComposer.RandomComposeStep> StartCandidates(WorldEventRequest request)
        {
            if (request == null || !request.Random)
            {
                yield return TryCompose(request, out var single, out var singleError)
                    ? new WorldEventComposer.RandomComposeStep(single, null)
                    : new WorldEventComposer.RandomComposeStep(null, singleError);

                yield break;
            }

            var store = Store;

            foreach (var step in WorldEventComposer.RandomCompositions(store, Catalog, request, RandomStartRngOverride?.Invoke()))
            {
                if (step.Composition != null)
                    WarnSynthesizedFamilies(store, step.Composition);

                yield return step;
            }
        }

        /// <summary>
        /// Test seam: when set, a random start's candidate order is drawn from this function's rng instead of a fresh
        /// ThreadSafeRandom seed, so a test can force which candidate comes first. Production never sets it. Process-wide,
        /// so a test that sets it must restore it in a finally.
        /// </summary>
        internal static Func<Random> RandomStartRngOverride;

        /// <summary>
        /// The composition a start of <paramref name="request"/> would be built from, as far as composing and the goal's
        /// duration ceiling go - for "--dry" and the web Admin preview, so they agree with <see cref="TryStart(WorldEventRequest, out WorldEvent, out string)"/>.
        /// A pinned request is exactly <see cref="TryCompose"/>. A RANDOM request walks the same candidate order TryStart
        /// does and returns the first composition whose goal passes <see cref="WorldEvent.ValidateDurations"/>; when none
        /// does, it returns the LAST composed one, so the caller's own duration check reports the refusal the live start
        /// would end on. Neither the start-spot rule nor the objective factory runs here. False only when nothing composed.
        /// </summary>
        public static bool TryComposeForStart(WorldEventRequest request, out WorldEventComposition composition, out string error)
        {
            composition = null;
            error = null;

            if (request == null || !request.Random)
                return TryCompose(request, out composition, out error);

            foreach (var step in StartCandidates(request))
            {
                if (step.Composition == null)
                {
                    if (composition != null)
                        return true;

                    error = step.Error;
                    return false;
                }

                composition = step.Composition;

                if (WorldEvent.ValidateDurations(request.MinDurationSeconds,
                        WorldEvent.ResolveMaxDuration(request.MaxDurationSeconds, WorldEvent.GoalMaxSeconds(composition.Goal)), out _))
                    return true;
            }

            return composition != null;
        }

        private static void WarnSynthesizedFamilies(WorldEventAxisStore store, WorldEventComposition composition)
        {
            // A family that exists in the weenie catalog but not in families.json gets a synthesized
            // definition rather than a refusal (so a throwaway flagged clone works without a content edit).
            // The composer is pure, so the warning is emitted here, once per catalog build.
            if (composition != null && store != null)
            {
                // Every composed family is checked, not just the first: a two-family run can synthesize
                // either half (or both), and a warning that only ever looked at slot A would go silent on
                // exactly the throwaway clone this exists to flag.
                foreach (var family in composition.Families)
                {
                    if (family?.Id == null || store.Families.ContainsKey(family.Id))
                        continue;

                    lock (sync)
                    {
                        if (warnedSynthesizedFamilies.Add(family.Id))
                            log.Warn($"[WORLDEVENT] family '{family.Id}' is in the weenie catalog but not in families.json; using a synthesized definition (displayName = id, no tags)");
                    }
                }
            }
        }

        /// <summary>
        /// Composes and stages a run. The refusal order is fixed so the command handler's message is
        /// predictable: disabled, then already-running, then no axes, then composition, then objective.
        ///
        /// A dry run composes, logs one line and returns true with a null event.
        ///
        /// A RANDOM request falls back along the composer's weighted order: a candidate refused by the start-spot rule
        /// or the objective factory is logged and the next is tried, up to <see cref="MaxRandomStartCandidates"/>.
        /// </summary>
        public static bool TryStart(WorldEventRequest request, out WorldEvent evt, out string error)
        {
            return TryStart(request, out evt, out error, out _);
        }

        /// <summary>
        /// <see cref="TryStart(WorldEventRequest, out WorldEvent, out string)"/> with the refusal also
        /// reported as a <see cref="WorldEventStartRefusal"/>, so a caller that has to MAP a refusal (the
        /// web Admin panel's error codes) never matches on the human text in <paramref name="error"/>.
        /// <paramref name="runningRunId"/> is the blocking run's id when the refusal is
        /// <see cref="WorldEventStartRefusal.AlreadyRunning"/>, read under the same lock, and 0 otherwise.
        /// </summary>
        public static bool TryStart(WorldEventRequest request, out WorldEvent evt, out string error,
            out WorldEventStartRefusal refusal)
        {
            return TryStart(request, out evt, out error, out refusal, out _);
        }

        public static bool TryStart(WorldEventRequest request, out WorldEvent evt, out string error,
            out WorldEventStartRefusal refusal, out uint runningRunId)
        {
            evt = null;
            error = null;
            refusal = WorldEventStartRefusal.None;
            runningRunId = 0;

            lock (sync)
            {
                ClearCurrentIfDone();

                if (!Enabled)
                {
                    error = "world events are disabled (world_events_enabled)";
                    refusal = WorldEventStartRefusal.Disabled;
                    return false;
                }

                if (Current != null)
                {
                    error = $"an event is already running (run {Current.RunId}, {Current.State})";
                    refusal = WorldEventStartRefusal.AlreadyRunning;
                    runningRunId = Current.RunId;
                    return false;
                }

                // Test Your Might runs after its event has resolved, so Current is already clear. One volatile read, no lock:
                // this is inside sync. The scheduler maps the refusal to Busy and waits; an admin sees which contest it is.
                if (TestYourMightManager.ContestRunning)
                {
                    error = $"{TestYourMightManager.RunningLabel} is running; try again when it ends";
                    refusal = WorldEventStartRefusal.ContestRunning;
                    return false;
                }

                if (Store == null || Store.IsEmpty)
                {
                    error = "no axes loaded";
                    refusal = WorldEventStartRefusal.NoAxes;
                    return false;
                }

                // TECH-DESIGN 2.15, ahead of composition because it is a defect in the REQUEST rather than
                // in the axes: a run whose minimum duration meets or exceeds its maximum could only ever
                // end by timing out.
                // An explicit maximum is checked up front. With none, the effective maximum depends on the goal
                // (kill_boss and destroy_source run 900 s), so that check waits for the composition below.
                if (request?.MaxDurationSeconds != null && !WorldEvent.ValidateDurations(
                        request.MinDurationSeconds, request.MaxDurationSeconds.Value, out error))
                {
                    refusal = WorldEventStartRefusal.InvalidDurations;
                    return false;
                }

                // A spot the request names is judged once, before any candidate: a start-spot rule must not turn a refused
                // spot into an event somewhere else. The largest shipped arena is used; each candidate is checked again.
                if (request?.AnchorPosition != null)
                {
                    var askedRefusal = WorldEventHouseBarrier.StartRefusal(request.AnchorPosition, WorldEventHouseBarrier.FallbackArenaRadius);

                    if (askedRefusal != null)
                    {
                        error = askedRefusal;
                        refusal = WorldEventStartRefusal.CompositionFailed;
                        log.Warn($"[WORLDEVENT] start refused at the asked spot {request.AnchorPosition.ToLOCString()}: {askedRefusal}");
                        return false;
                    }
                }

                // A pinned start is one candidate. A RANDOM start walks the composer's weighted order: a candidate the
                // goal's duration ceiling, the start-spot rule or the objective factory refuses is logged and the next one
                // is tried, so a scheduled random start does not fail on the first draw alone. When every tried candidate
                // is refused, the LAST candidate's refusal is returned; when nothing composed at all, the composer's is.
                //
                // Only start-spot and objective refusals count toward MaxRandomStartCandidates. A duration refusal is a
                // pure comparison made before the start-spot rule and before NextRunId, so it costs nothing to skip; the
                // walk is still bounded by the composer's own attempt budget (WorldEventComposer.ResolveMaxAttempts).
                // "tried" numbers every candidate in the log; "counted" is the cap.
                var isRandom = request != null && request.Random;

                WorldEventComposition composition = null;
                WorldEvent candidate = null;

                var tried = 0;
                var counted = 0;

                foreach (var step in StartCandidates(request))
                {
                    if (step.Composition == null)
                    {
                        // The search is exhausted. With no candidate tried, this is the composition refusal; otherwise the
                        // last candidate's own refusal (already in error/refusal) says more than "no combination".
                        if (tried == 0)
                        {
                            error = step.Error;
                            refusal = WorldEventStartRefusal.CompositionFailed;
                        }

                        return false;
                    }

                    tried++;

                    if (TryBuildCandidate(request, step.Composition, out candidate, out error, out refusal))
                    {
                        // A dry run that passed the start-spot rule ends here, successfully, with no run built.
                        if (candidate == null)
                            return true;

                        composition = step.Composition;
                        break;
                    }

                    if (!isRandom)
                        return false;

                    log.Info($"[WORLDEVENT] random candidate {tried} source={step.Composition.Source?.Id} " +
                             $"goal={step.Composition.Goal?.Id} refused: {error}");

                    if (refusal != WorldEventStartRefusal.InvalidDurations && ++counted >= MaxRandomStartCandidates)
                        return false;
                }

                if (candidate == null)
                    return false;

                Current = candidate;

                log.Info(composition.ToLogLine(candidate.RunId));

                var kinWarning = composition.BattleSameKinWarning();

                if (kinWarning != null)
                    log.Warn($"[WORLDEVENT] run={candidate.RunId} {kinWarning}");

                var warlordsLine = composition.BattleWarlordsSummary();

                if (warlordsLine != null)
                    log.Info($"[WORLDEVENT] run={candidate.RunId} {warlordsLine}");

                // Two-family composition (2026-08-29): one line per RANDOMLY composed run saying which
                // pair was drawn and how constrained the draw could be. Warn on any degraded tier, because
                // a tier below FloorAndCaster means the catalog itself could not satisfy the pairing rule -
                // that is a content gap somebody should see, not a per-run accident. Nothing is announced
                // to players either way.
                if (composition.PairingTier != null)
                {
                    var a = composition.Families.Count > 0 ? composition.Families[0]?.Id : "none";
                    var b = composition.Families.Count > 1 ? composition.Families[1]?.Id : "none";

                    var pairingLine = $"[WORLDEVENT] run={candidate.RunId} family pairing tier={composition.PairingTier} " +
                                      $"a={a} b={b} floor={composition.PairingFloorLevel}";

                    // FloorOnly is the Battle's own expected tier (CandidateBattlePairs has no caster rule), not a degraded draw.
                    var expectedTier = composition.PairingTier == WorldEventFamilyPairing.PairTier.FloorAndCaster
                        || (composition.Goal?.TypeKind == GoalType.Battle && composition.PairingTier == WorldEventFamilyPairing.PairTier.FloorOnly);

                    if (expectedTier)
                        log.Info(pairingLine);
                    else
                        log.Warn(pairingLine);
                }

                // TECH-DESIGN "Live overrides": one visibility line per run listing which world_events dial
                // overrides are active, so a run's sizing can be explained from the log alone.
                log.Info($"[WORLDEVENT] run={candidate.RunId} {WorldEventOverrides.ActiveOverridesSummary()}");

                // Round-2 review: wave_count_base/wave_count_cap overrides are each individually validated
                // (positive, finite) but never validated as a PAIR - a cap override below the effective
                // base is a content-authoring mistake worth a diagnostic even though it changes nothing:
                // ScaledCount.Resolve's Math.Max(base, Math.Min(cap, raw)) already floors the result at
                // base regardless, so the wave is pinned to base every pick rather than broken. This is
                // NOT the same class of problem the pace window guard fixes (that one silently inverts
                // meaning; this one silently disables the cap) - a log line is enough, no clamp needed.
                var composedTheme = candidate.Composition?.Source;

                if (composedTheme != null && composedTheme.EffectiveWaveCountCap < composedTheme.EffectiveWaveCountBase)
                {
                    log.Warn($"[WORLDEVENT] run={candidate.RunId} wave_count overrides produce cap " +
                             $"({composedTheme.EffectiveWaveCountCap}) below base ({composedTheme.EffectiveWaveCountBase}) " +
                             $"for source '{composedTheme.Id}'; ScaledCount.Resolve still floors at base, so trash size is " +
                             $"pinned to {composedTheme.EffectiveWaveCountBase} every wave");
                }

                candidate.Begin(Time.GetUnixTime());

                evt = candidate;
                return true;
            }
        }

        /// <summary>
        /// One candidate of <see cref="TryStart(WorldEventRequest, out WorldEvent, out string, out WorldEventStartRefusal, out uint)"/>:
        /// the goal's duration ceiling, its start-spot rule, then the objective factory. True with a built (not yet current,
        /// not yet begun) run, or true with a null run for a dry run that passed the start-spot rule; false with the refusal.
        /// Must be called under <see cref="sync"/>.
        ///
        /// A refused candidate leaves nothing behind (traced 2026-11-16): the start-spot rule only writes the composition's
        /// own anchor copy and AreaPlan; the WorldEvent constructor only builds its own Participation, Spawner and Pace
        /// objects; and every refusal in WorldEventObjectiveFactory.Create returns before any objective is constructed, so
        /// no HoldObjective.AttachEvent or DestroySource phase wiring ever runs for a discarded run. Nothing is registered,
        /// announced, spawned or timed until TryStart sets Current and calls Begin. The one trace is the run id it consumed
        /// (NextRunId), so the next run's id skips it.
        /// </summary>
        private static bool TryBuildCandidate(WorldEventRequest request, WorldEventComposition composition,
            out WorldEvent candidate, out string error, out WorldEventStartRefusal refusal)
        {
            candidate = null;
            error = null;
            refusal = WorldEventStartRefusal.None;

            if (!WorldEvent.ValidateDurations(
                    request?.MinDurationSeconds ?? WorldEvent.DefaultMinDurationSeconds,
                    WorldEvent.ResolveMaxDuration(request?.MaxDurationSeconds, WorldEvent.GoalMaxSeconds(composition.Goal)),
                    out error))
            {
                refusal = WorldEventStartRefusal.InvalidDurations;
                return false;
            }

            // The goal's start-spot rule, before the candidate is built: it may move the composed anchor (the
            // composition's own copy, never the request's) or refuse the start outright.
            if (!WorldEventObjectiveFactory.StartSpotRuleFor(composition.Goal).TryResolve(composition, request, out error))
            {
                error ??= $"no start spot for goal '{composition.Goal?.Id}'";
                refusal = WorldEventStartRefusal.CompositionFailed;
                return false;
            }

            // Read after the rule, which may have moved the anchor: a spot with much of its arena behind house barriers is
            // refused like any other start spot (a random start tries the next candidate, the scheduler the next anchor).
            var barrierRefusal = WorldEventHouseBarrier.StartRefusal(composition.AnchorPosition,
                WorldEventHouseBarrier.ArenaRadius(composition.Source, composition.Goal, composition.AnchorPosition));

            if (barrierRefusal != null)
            {
                error = barrierRefusal;
                refusal = WorldEventStartRefusal.CompositionFailed;
                log.Warn($"[WORLDEVENT] start refused at {composition.AnchorPosition?.ToLOCString()}: {barrierRefusal}");
                return false;
            }

            if (request.DryRun)
            {
                log.Info($"[WORLDEVENT] dry-run compose {composition.ToAxisSummary()}");
                return true;
            }

            // The WP-06 objective factory needs a constructed event to read the composition from, so
            // the event is built first and the objective attached before it is ever staged. A refusal
            // here discards the candidate: Current is untouched and nothing was announced.
            var built = new WorldEvent(NextRunId(), composition, request, null,
                landblockBridge: LiveWorldEventLandblockBridge.Instance);

            var objective = WorldEventObjectiveFactory.Create(built, out var objectiveError);

            if (objective == null)
            {
                error = string.IsNullOrEmpty(objectiveError)
                    ? $"no objective could be created for goal '{composition.Goal?.Id}'"
                    : objectiveError;

                refusal = WorldEventStartRefusal.ObjectiveFailed;
                return false;
            }

            built.SetObjective(objective);

            candidate = built;
            return true;
        }

        /// <summary>Admin stop. A no-op with a log line when nothing is running.</summary>
        public static void StopCurrent(WorldEventOutcome outcome, string invoker)
        {
            lock (sync)
            {
                ClearCurrentIfDone();

                if (Current == null)
                {
                    log.Info($"[WORLDEVENT] stop requested by {invoker ?? "unknown"} with outcome={outcome}, but no event is running");
                    return;
                }

                log.Info($"[WORLDEVENT] run={Current.RunId} stop requested by {invoker ?? "unknown"} outcome={outcome}");

                Current.Finish(outcome);

                ClearCurrentIfDone();
            }
        }

        /// <summary>
        /// Compare-and-stop for a caller that read the run id earlier and must not stop a DIFFERENT run
        /// that started since (the web Admin panel's expected_run_id). The check and the stop share one
        /// hold of <see cref="sync"/>, so nothing can replace the run between them.
        /// <paramref name="runId"/> is the run that was stopped, or on <see cref="WorldEventStopRefusal.RunChanged"/>
        /// the run that is live instead; 0 when nothing is running.
        ///
        /// A run that has already resolved (Resolved, Rewarding or Cleanup) is refused as
        /// <see cref="WorldEventStopRefusal.Finished"/> and left alone: Finish would ignore a second
        /// failed outcome there, and an abort would cut the claim window short and destroy unclaimed caches.
        /// <paramref name="state"/> and <paramref name="finalOutcome"/> are read AFTER the call - on success
        /// they are what the run actually ended as, which is what a caller must report, never the outcome
        /// it asked for.
        /// </summary>
        public static bool TryStopCurrent(uint expectedRunId, WorldEventOutcome outcome, string invoker,
            out WorldEventStopRefusal refusal, out uint runId, out WorldEventState state, out WorldEventOutcome finalOutcome)
        {
            lock (sync)
            {
                ClearCurrentIfDone();

                var evt = Current;

                runId = evt?.RunId ?? 0;
                state = evt?.State ?? WorldEventState.Done;
                finalOutcome = evt?.Outcome ?? WorldEventOutcome.None;

                if (evt == null)
                {
                    refusal = WorldEventStopRefusal.NotRunning;
                    return false;
                }

                if (evt.RunId != expectedRunId)
                {
                    refusal = WorldEventStopRefusal.RunChanged;
                    return false;
                }

                if (evt.State >= WorldEventState.Resolved)
                {
                    refusal = WorldEventStopRefusal.Finished;
                    return false;
                }

                refusal = WorldEventStopRefusal.None;

                StopCurrent(outcome, invoker);

                state = evt.State;
                finalOutcome = evt.Outcome;
                return true;
            }
        }

        /// <summary>Called from the world thread loop as it concedes, before WorldActive goes false.</summary>
        public static void OnShutdown()
        {
            lock (sync)
            {
                if (Current == null || Current.State == WorldEventState.Done)
                {
                    Current = null;
                    return;
                }

                log.Info($"[WORLDEVENT] run={Current.RunId} aborting for server shutdown");

                try
                {
                    Current.Finish(WorldEventOutcome.AbortedShutdown);
                }
                catch (Exception ex)
                {
                    log.Error("[WORLDEVENT] shutdown abort threw", ex);
                }

                Current = null;
            }
        }

        /// <summary>
        /// Receiver for the Creature.Die hook (the call site is in Creature_Death.cs, behind the
        /// P_WorldEvent back-reference check).
        ///
        /// Deliberately unlocked: it is called from a landblock tick thread and must not contend with the
        /// manager's own second.
        /// </summary>
        /// <summary>
        /// Called from WorldObject.OnGeneration, i.e. from inside EnterWorld on a landblock action queue,
        /// for EVERY object any generator on the server puts into the world (2026-09-05).
        ///
        /// THIS IS A HOT PATH. Retail generators are everywhere and most of them have nothing to do with a
        /// world event, so the common case must cost a bare static field read and return. The three gates,
        /// cheapest first:
        ///   1. <see cref="Current"/> is null - no run at all. One field read, no lock, exactly as
        ///      <see cref="ProtectsDeathAt"/> reads it.
        ///   2. the generator is not standing on a landblock this run holds - IsHeldLandblock reads a
        ///      snapshot field and does one HashSet lookup, still no lock. This is what eliminates every
        ///      retail generator on the rest of the map while a run is up.
        ///   3. only then, the ownership question: has this run ever held the generator's guid? That one
        ///      takes the HeldObjects monitor.
        ///
        /// Never throws into EnterWorld: a failure here must not stop an object entering the world.
        /// </summary>
        public static void OnGeneratedIntoWorld(WorldObject wo, WorldObject generator)
        {
            var evt = Current;

            if (evt == null || wo == null || generator == null)
                return;

            try
            {
                // Structurally impossible (a Player is not generated) and asserted anyway, because the
                // consequence of being wrong is a player character in a run's destroy list.
                if (wo is Player)
                    return;

                var loc = generator.Location ?? wo.Location;

                if (loc == null || !evt.IsHeldLandblock(loc.InstancedLandblock))
                    return;

                if (!WorldEventGeneratedAdds.AdoptsGeneratedChild(runActive: true,
                        generatorHeld: evt.IsHeld(generator.Guid.Full), childIsPlayer: false))
                    return;

                evt.Spawner.AdoptGeneratedAdd(evt, wo);
            }
            catch (Exception ex)
            {
                log.Error($"[WORLDEVENT] run={evt.RunId} generated-add adoption threw for guid=0x{wo.Guid.Full:X8}", ex);
            }
        }

        public static void OnEventCreatureDied(Creature creature, DamageHistoryInfo lastDamager, DamageHistoryInfo topDamager)
        {
            var evt = Current;

            if (evt == null || evt.State == WorldEventState.Done)
                return;

            // A creature left over from an EARLIER run - one whose destroy was queued but has not drained,
            // or one that outlived a stop - must never advance the run that is live now. The back-reference
            // is the only thing that can tell them apart, since both carry a WorldEventId stamp.
            if (creature?.P_WorldEvent == null || !ReferenceEquals(creature.P_WorldEvent, evt))
                return;

            try
            {
                evt.OnCreatureDied(creature, lastDamager, topDamager);
            }
            catch (Exception ex)
            {
                log.Error("[WORLDEVENT] OnEventCreatureDied threw", ex);
            }
        }

        /// <summary>
        /// Rebuilds the axis store from disk and the family catalog from a fresh targeted world-database
        /// query. BuildCatalog re-runs the flagged-wcid query every time, so a NEW wcid imported by SQL is
        /// picked up by a reload on its own; an EDITED weenie whose wcid is already resident in the world
        /// weenie cache still resolves through GetCachedWeenie to the cached copy, so run the Developer
        /// "clearcache weenie" command before the reload in that case. A running event keeps the store it
        /// staged with.
        ///
        /// As in <see cref="Initialize"/>, the build runs before <see cref="sync"/> is taken, so a reload
        /// issued from a thread other than the world thread no longer stalls the world tick for the
        /// length of the world-DB reads.
        /// </summary>
        public static string Reload()
        {
            try
            {
                var store = WorldEventAxisStore.LoadFromServerConfig();

                foreach (var diagnostic in store.Diagnostics)
                    log.Warn($"[WORLDEVENT] axis: {diagnostic}");

                var catalog = BuildCatalog(store);
                WorldEventTownIndex.Load();

                lock (sync)
                {
                    Publish(store, catalog);

                    // The species tables above are the Threads population-plan cache's biggest input
                    // (ThreadPlanCache). The swap on the line above already invalidates it implicitly - the
                    // cache keys hold the OLD dictionary by reference, so nothing keyed on it can match the new
                    // one - but those entries would then sit in the cache until they aged out of its bound.
                    // Dropping them here is what makes a reload cost nothing rather than a bound's worth of
                    // dead weight.
                    ACE.Server.ThreadDungeons.ThreadPlanCache.Invalidate();

                    // World Events' own band-standard memo is keyed on the same species-table dictionary and the same
                    // weenie reads; drop it with the swap for the same reason.
                    WorldEventBandMemo.Clear();

                    var running = Current != null && Current.State != WorldEventState.Done
                        ? $" Run {Current.RunId} is in progress and keeps the axis store it staged with."
                        : "";

                    return $"World Events reloaded from {store.ResolvedFolder ?? "no axis folder"}: " +
                           $"{store.Sources.Count} sources, {store.Families.Count} families, {store.Goals.Count} goals, " +
                           $"{store.Rewards.Count} rewards, {store.Anchors.Count} anchors, {store.SpeciesTables.Count} species tables " +
                           $"({store.Diagnostics.Count} axis diagnostics, {store.Notes.Count} notes). " +
                           $"Catalog: {catalog.Families.Count} families, {catalog.MemberCount} members " +
                           $"({catalog.Diagnostics.Count} catalog diagnostics). " +
                           $"Town index: {WorldEventTownIndex.Towns.Count} towns.{running}";
                }
            }
            catch (Exception ex)
            {
                log.Error("[WORLDEVENT] reload failed", ex);
                return $"World Events reload failed: {ex.Message}";
            }
        }

        /// <summary>
        /// One-line status for "/worldevent status". Called from a command handler, i.e. off the world
        /// thread relative to the ledger's own writes. Safe: the ledger locks internally and Records/TopKiller
        /// hand back clones (see WorldEventParticipation's threading remarks), and this method only ever reads.
        /// </summary>
        public static string StatusText()
        {
            var evt = Current;

            // Global config, not per-run, so this is reported whether or not a run is active - the accepted
            // review finding (see the branch's history) was that only "/worldevent simulate" showed it.
            var bandDials = WorldEventRosterSelector.DialSource();
            var bandDialsText = $"band dials: trash x{bandDials.TrashLow:F2}-x{bandDials.TrashHigh:F2}, " +
                                 $"elite x{bandDials.EliteLow:F2}-x{bandDials.EliteHigh:F2}, " +
                                 $"family floor: {WorldEventFamilyPairing.FloorLevel()}";
            var overridesText = WorldEventOverrides.ActiveOverridesSummary();

            if (evt == null || evt.State == WorldEventState.Done)
                return $"World Events: idle. {bandDialsText}. {overridesText}.";

            // Before Stage(), Composition is set but wave/spawner/pace numbers are all meaningless - the
            // audience has not been sampled yet. A short line reporting the teaser countdown instead of the
            // full difficulty readout.
            if (evt.State == WorldEventState.Idle)
            {
                var remaining = Math.Max(0, evt.TeasedAt + evt.TeaserLeadSeconds - Time.GetUnixTime());
                return $"World Events run {evt.RunId}: teaser out, {evt.Composition?.ToAxisSummary()}, staging in {remaining:F0}s.";
            }

            var elapsed = evt.ActiveAt > 0 ? Time.GetUnixTime() - evt.ActiveAt : 0;

            var progress = string.IsNullOrEmpty(evt.ProgressText) ? "n/a" : evt.ProgressText;

            var topKiller = evt.Participation?.TopKiller();

            // WP-21: the resolved objective health, when the theme scales it, purely for /worldevent status
            // visibility - not the health each individual source may since carry, only what the axis
            // currently resolves to for this run's estimated participant count. Independent of the
            // crowd/pace multipliers below, which are a WAVE rule (see WorldEventSpawner.Spawn).
            var objectiveHealth = evt.Composition?.Source?.ObjectiveHealth;
            var objectiveHealthText = objectiveHealth != null
                ? $", objectiveHealth={objectiveHealth.Resolve(Math.Max(0, evt.ResolvedAudienceCount))}"
                : "";

            // TECH-DESIGN 2.15 difficulty readout. "target" is the RATCHETED kill target (n/a for a goal
            // that has none), "minLeft" the seconds still owed on the minimum duration, "crowd"/"pace" the
            // two halves of the spawn health multiplier, "qbonus" the pace controller's quantity dial,
            // "lastClear" how long the last wave took to die, and "ofChampions" how many overflow champions
            // are standing (they are additive ABOVE maxAlive, so they are reported separately).
            var target = evt.Objective?.TargetKills;
            var lastClear = evt.Pace?.LastClearSeconds;

            // C16: "hpCleared"/"hps" are the measured group throughput (HP removed per second of Active
            // time), reported whether or not the flag is on so the two sizing modes can be compared without
            // switching it. "bossMode" is which one this run's boss was sized by; while it is throughput,
            // "bossHps" is the rate the boss was SIZED at (frozen at spawn - the finish line's bossHps is a
            // different quantity, the rate actually achieved against it) and "bossFloor" the health it was
            // rebased to.
            var cleared = evt.Throughput?.TotalHealthCleared ?? 0;
            var hps = evt.Throughput?.Throughput(evt.ActiveSeconds(Time.GetUnixTime())) ?? 0;

            var bossThroughput = evt.BossThroughputActive
                ? $", bossHps={evt.BossThroughputHps:F1}, bossFloor={evt.Composition?.Boss?.EffectiveThroughputFloorHealth ?? 0}"
                : "";

            // TECH-DESIGN 2.16 boss damage readout, appended only while a NAMED boss is actually standing -
            // every field of it is meaningless otherwise. "rating" is what the run believes the boss's
            // DamageRating to be (the authored value until the first adjustment lands), "target" the damage
            // one ordinary hit should do (topMaxHealth / hitsToKill), "observed" the mean of the buffered
            // non-crit hits, and "hits" how many of those are buffered toward the next decision. The five
            // dials themselves are not repeated here - "/worldevent properties" lists them.
            //
            // ONE PendingSnapshot call, not two property reads: hits arrive on landblock threads while this
            // runs off the world thread, and a true advice zeroes the window, so two separate locked reads
            // could pair a pre-reset hit count with a post-reset mean of 0 - a readout saying the boss has
            // landed four hits for an average of nothing.
            var pending = evt.BossDamage.PendingSnapshot();

            var bossDamage = evt.Composition?.Boss?.Kind == BossKind.Named && evt.Spawner.BossGuid != 0
                ? $", boss damage: rating {evt.BossDamageRating} target {evt.BossDamageTargetHit:F0} " +
                  $"observed {pending.Mean:F0} hits {pending.Hits}"
                : "";

            // HAZARDS-PLAN B2: "hazard=kind/element/liveCount", present only while a hazard run is live.
            var hazardStatus = evt.HazardStatusText;
            var hazardText = hazardStatus != null ? $", hazard={hazardStatus}" : "";

            var difficulty = $"target={(target == null ? "n/a" : target.Value.ToString())}, " +
                             $"minLeft={evt.MinDurationRemaining(Time.GetUnixTime()):F0}s, " +
                             $"crowd=x{evt.CrowdHealthMult:F2}, pace=x{(evt.Pace?.HealthMult ?? 1.0):F2}, " +
                             $"qbonus={evt.Pace?.QuantityBonus ?? 0}, " +
                             $"lastClear={(lastClear == null ? "n/a" : $"{lastClear.Value:F0}s")}, " +
                             $"ofChampions={evt.Spawner.OverflowChampionsAlive}, " +
                             $"hpCleared={cleared:F0}, hps={hps:F1}, " +
                             $"bossMode={WorldEvent.BossModeLabel(evt.BossBudgetActive, evt.BossThroughputActive)}{bossThroughput}{bossDamage}";

            // "alive" is wave pressure (what MaxAlive budgets); "total" adds the objective spawns and the
            // champion, which are deliberately not charged against that budget. "decor" is the WP-14 scenery
            // and "npcs" the WP-15 attendants, which are in neither - neither is a kill, pressure or an
            // objective. "adds" (2026-09-05) is the same again for objects the run's OWN monsters generated
            // and it adopted purely so cleanup destroys them - a non-zero reading here is the visible
            // symptom of the leak this fix closes, which is why it belongs on the status line.
            return $"World Events run {evt.RunId}: state {evt.State}, {evt.Composition?.ToAxisSummary()}, " +
                   $"wave {evt.WaveIndex}, alive {evt.Spawner.LiveCount} (total {evt.Spawner.LiveTotal}), " +
                   $"decor={evt.Spawner.DecorCount}, npcs={evt.Spawner.NpcCount}, " +
                   $"adds={evt.Spawner.AddCount}{hazardText}{objectiveHealthText}, " +
                   $"progress: {progress}, elapsed {elapsed:F0}s, " +
                   $"{difficulty}, " +
                   $"participants={evt.Participation?.Count ?? 0} topKiller={topKiller?.Name ?? "none"}. " +
                   $"{bandDialsText}. {overridesText}.";
        }

        /// <summary>Monotonic run token, never 0, for the process lifetime.</summary>
        public static uint NextRunId()
        {
            return (uint)Interlocked.Increment(ref runIdCounter);
        }
    }
}
