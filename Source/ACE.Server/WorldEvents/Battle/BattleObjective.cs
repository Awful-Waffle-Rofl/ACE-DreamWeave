using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Linq;

using ACE.Server.Entity;
using ACE.Server.WorldEvents.Defs;
using ACE.Server.WorldEvents.Objectives;
using ACE.Server.WorldObjects;

using log4net;

namespace ACE.Server.WorldEvents.Battle
{
    /// <summary>
    /// goals.json type "Battle": two armies, side A (the first composed family) and side B (the second), on one battlefield.
    ///
    ///   * WAVES (battle.wavePhaseSeconds from Active): each side's portals send waves at the other side and at any player. A
    ///     side's next wave comes as soon as its current one has been killed (<see cref="WorldEventBattleRules.WaveDue"/>), each
    ///     side on its own; battle.maxAlivePerSide caps how large one wave may be;
    ///   * DUEL (battle.duelSeconds): each side's large portal brings out a warlord; for the window the two fight only each
    ///     other (WorldEventBattleDuel). Waves go on, each after the last is killed;
    ///   * BOSS: the warlords target normally. The run is WON when both are dead, by any cause - one killed by the other counts.
    ///     It FAILS (<see cref="WorldEventOutcome.FailedTimeout"/>) when battle.bossPhaseSeconds pass after the duel with a warlord
    ///     still standing. It also FAILS the same way (the failure line and the consolation cache, never an abort) when a warlord
    ///     could not be placed even after one retry.
    ///
    /// The phases run on the clock Tick is handed (the run's, in seconds), so a test drives them with a fake. A creature that died
    /// with no player damage on it is no credit (<see cref="CountsAsCredit"/>), and pays nothing (Creature.IsBattleDeathUnearned).
    ///
    /// THREADING: <see cref="Tick"/>, the phase and wave logic and every read of <see cref="IsComplete"/> or
    /// <see cref="FailureOutcome"/> run on the world thread. <see cref="OnCreatureDied"/> does NOT: it is called from
    /// Creature.Die on the dying creature's landblock thread, and the two warlords can stand on different landblock groups,
    /// so the dead-boss set is a concurrent collection, and the win also reads the warlords' own state through the host
    /// (<see cref="IBattleHost.BossGone"/>) so a death event that is missed, or that arrives before the warlord is recorded,
    /// cannot leave a won run unwon.
    ///
    /// TIMING: the warlords arrive after battle.wavePhaseSeconds. The wave interval (stretched by battle.bossPhaseWaveRateMultiplier
    /// once the warlords are out, <see cref="WorldEventBattleRules.WaveInterval"/>) only paces the resend of a wave that never
    /// arrived; a wave that arrived is followed by the next one as soon as it is killed.
    /// </summary>
    public sealed class BattleObjective : IWorldEventObjective
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(BattleObjective));

        private readonly GoalDef goal;

        // The clock, the lines and the radius: latched when the run is staged (the settings' NextRun rows), so a change made
        // mid-run never moves a phase boundary that has been announced.
        private readonly BattleDef def;

        // The wave cadence and caps: re-read every tick, so a running battle sees a changed setting at its next wave.
        private readonly Func<BattleDef> liveDef;

        private readonly IBattleHost host;
        private readonly Func<double> activeAt;
        private readonly WorldEventParticipation ledger;

        // Written from landblock threads (OnCreatureDied), read on the world thread (IsComplete): never a plain HashSet.
        private readonly ConcurrentDictionary<uint, byte> deadBosses = new ConcurrentDictionary<uint, byte>();

        // When each side's warlord was first seen gone (dead or destroyed) and has been ever since, on the objective's clock. Debounces
        // the BossGone fallback (WorldEventBattleRules.BossGoneDebounceSeconds). Written by Tick, read by IsComplete.
        private readonly ConcurrentDictionary<BattleSide, double> goneSince = new ConcurrentDictionary<BattleSide, double>();

        private double now;
        private BattlePhase phase = BattlePhase.Waves;

        private double bossesIssuedAt = -1;
        private double duelStartedAt = -1;
        private double bossPhaseStartedAt = -1;
        private bool failed;
        private bool bossRetried;

        private double lastSentA = -1;
        private double lastSentB = -1;
        // Whether each side's current wave has been seen standing since it was sent: until it has, a count of 0 means "still on
        // its way into the world" (the adopt runs on a landblock queue), not "killed".
        private bool seenA;
        private bool seenB;
        private bool anyWaveSent;
        private double lastMarchAt = -1;

        private volatile string lastKillerName;
        private volatile string topDamagerName;

        internal BattleObjective(GoalDef goal, IBattleHost host, Func<double> activeAt, WorldEventParticipation ledger, Func<BattleDef> settings = null)
        {
            this.goal = goal;

            if (goal?.Battle == null)
                throw new ArgumentException("a Battle objective needs a goal with a battle block", nameof(goal));

            // No settings seam: the goal's own block, as before the Battle settings existed.
            liveDef = settings ?? (() => goal.Battle);
            def = liveDef() ?? goal.Battle;
            this.host = host ?? throw new ArgumentNullException(nameof(host));
            this.activeAt = activeAt ?? (() => 0);
            this.ledger = ledger;
        }

        /// <summary>The block this run latched when it was built: its clock and its run limit (<see cref="BattleDef.RunMaxSeconds"/>).</summary>
        internal BattleDef RunDef => def;

        /// <summary>The phase the run is in as of the last <see cref="Tick"/>.</summary>
        public BattlePhase Phase => phase;

        internal bool Failed => failed;

        /// <summary>The wave interval in force now, in seconds (the battle's own, else the source theme's; stretched once the warlords are out).</summary>
        internal double CurrentWaveInterval()
        {
            var live = LiveDef();
            var baseInterval = live.WaveIntervalSeconds > 0 ? live.WaveIntervalSeconds : host.SourceWaveIntervalSeconds;

            if (!(baseInterval > 0))
                baseInterval = 45;

            return WorldEventBattleRules.WaveInterval(phase, baseInterval, live.BossPhaseWaveRateMultiplier);
        }

        /// <summary>The wave settings in force now (the goal's block with the live settings applied); the latched def if that cannot be read.</summary>
        private BattleDef LiveDef()
        {
            if (liveSnapshot != null)
                return liveSnapshot;

            try
            {
                return liveSnapshot = liveDef() ?? def;
            }
            catch (Exception ex)
            {
                log.Error("[WORLDEVENT] battle settings read threw; the run's own values are used", ex);
                return liveSnapshot = def;
            }
        }

        // One read of the settings per tick, however many wave values the tick consults. Written and read on the world thread.
        private BattleDef liveSnapshot;

        private int MaxAlive => Math.Max(1, LiveDef().MaxAlivePerSide.Resolve(Math.Max(0, host.AudienceCount)));

        private bool BothBossesPlaced => host.BossGuid(BattleSide.A) != 0 && host.BossGuid(BattleSide.B) != 0;

        private bool BossDead(BattleSide side)
        {
            var guid = host.BossGuid(side);

            if (guid == 0)
                return false;

            // The death event counts at once. The creature's own state counts only after it has been gone for the debounce: it reads
            // dead before Creature.Die has forwarded the death, and finishing the run in that gap would lose the last kill's credit.
            if (deadBosses.ContainsKey(guid))
                return true;

            return goneSince.TryGetValue(side, out var since) && now - since >= WorldEventBattleRules.BossGoneDebounceSeconds;
        }

        private bool AnyBossDead => BossDead(BattleSide.A) || BossDead(BattleSide.B);

        // ---- IWorldEventObjective ------------------------------------------------------------------------------------

        public void OnCreatureDied(Creature creature, DamageHistoryInfo lastDamager, DamageHistoryInfo topDamager)
        {
            var guid = creature?.Guid.Full ?? 0;

            // A warlord's death is recorded whatever killed it: the other warlord, a player, a pet, anything.
            if (guid != 0 && host.BossSideOf(guid) != BattleSide.None)
            {
                deadBosses.TryAdd(guid, 0);
                log.Info($"[WORLDEVENT] battle warlord of side {host.BossSideOf(guid)} 0x{guid:X8} died; killer={lastDamager?.Name ?? "none"}");
            }

            if (creature == null || creature.IsBattleDeathUnearned)
                return;

            lastKillerName = WorldEventMvpResolver.ResolveName(lastDamager);
            topDamagerName = WorldEventMvpResolver.ResolveName(topDamager);
        }

        /// <summary>
        /// A death with no player damage on it earned nothing, so it is no run credit (it neither keeps an empty run alive nor
        /// feeds the throughput). A null creature counts: the existing behaviour is kept for a death the run cannot identify.
        /// </summary>
        public bool CountsAsCredit(Creature creature) => creature == null || !creature.IsBattleDeathUnearned;

        public void Tick(double now)
        {
            this.now = now;
            liveSnapshot = null;

            var start = activeAt();

            if (start <= 0 || phase == BattlePhase.Resolved || failed)
                return;

            Guard("gone", () => NoteGone(now));
            Guard("phases", () => TickPhases(now, start));
            Guard("waves", () => TickWaves(now, start));
            Guard("march", () => TickMarch(now));
        }

        /// <summary>Keeps <see cref="goneSince"/>: a side's warlord is stamped the first tick it is seen gone and unstamped if it is not.</summary>
        private void NoteGone(double tickNow)
        {
            foreach (var side in new[] { BattleSide.A, BattleSide.B })
            {
                if (host.BossGuid(side) != 0 && host.BossGone(side))
                    goneSince.TryAdd(side, tickNow);
                else
                    goneSince.TryRemove(side, out _);
            }
        }

        private void TickPhases(double tickNow, double start)
        {
            if (phase == BattlePhase.Waves && WorldEventBattleRules.WavePhaseOver(tickNow, start, def.WavePhaseSeconds))
            {
                bossesIssuedAt = tickNow;
                phase = BattlePhase.Duel;

                bool issued;

                try
                {
                    issued = host.IssueBosses(tickNow);
                }
                catch (Exception ex)
                {
                    log.Error("[WORLDEVENT] battle warlord spawn threw", ex);
                    issued = false;
                }

                if (!issued)
                {
                    failed = true;
                    log.Warn("[WORLDEVENT] battle: the warlords could not be made; the run fails");
                    return;
                }

                log.Info($"[WORLDEVENT] battle warlords sent at +{tickNow - start:0}s");
            }

            if (phase == BattlePhase.Duel)
            {
                if (duelStartedAt < 0)
                {
                    if (BothBossesPlaced)
                    {
                        duelStartedAt = tickNow;

                        host.Announce(WorldEventAnnouncer.Global(def.BossesArriveLine));

                        var began = host.BeginDuel(TimeSpan.FromSeconds(def.DuelSeconds));

                        log.Info($"[WORLDEVENT] battle duel {(began ? "begins" : "could not begin (the warlords fight as ordinary bosses)")} for {def.DuelSeconds}s");
                    }
                    else if (tickNow - bossesIssuedAt >= WorldEventBattleRules.BossPlacementGraceSeconds)
                    {
                        if (!bossRetried)
                        {
                            // One retry for the side(s) that never landed, with a fresh grace, before the run is given up.
                            bossRetried = true;
                            bossesIssuedAt = tickNow;

                            bool again;

                            try
                            {
                                again = host.RetryBosses(tickNow);
                            }
                            catch (Exception ex)
                            {
                                log.Error("[WORLDEVENT] battle warlord retry threw", ex);
                                again = false;
                            }

                            log.Warn($"[WORLDEVENT] battle: both warlords were not placed within {WorldEventBattleRules.BossPlacementGraceSeconds:0} s; retry {(again ? "sent" : "could not be sent")}");

                            if (!again)
                            {
                                failed = true;
                                return;
                            }
                        }
                        else
                        {
                            failed = true;
                            log.Warn($"[WORLDEVENT] battle: the warlords were still not placed after the retry; the run fails");
                            return;
                        }
                    }
                }

                if (duelStartedAt >= 0 && WorldEventBattleRules.DuelOver(tickNow, duelStartedAt, def.DuelSeconds, AnyBossDead))
                {
                    // The line is only true while both warlords still stand: one that fell in the duel leaves the other alone.
                    var both = !AnyBossDead;

                    phase = BattlePhase.Boss;
                    bossPhaseStartedAt = tickNow;

                    if (both)
                        host.Announce(WorldEventAnnouncer.Global(def.DuelEndLine));

                    log.Info($"[WORLDEVENT] battle boss phase begins ({(both ? "the duel window ran out" : "a warlord has fallen")}); {def.BossPhaseSeconds}s to finish it");
                }
            }
        }

        private void TickWaves(double tickNow, double start)
        {
            var interval = CurrentWaveInterval();
            var cap = MaxAlive;

            foreach (var side in new[] { BattleSide.A, BattleSide.B })
            {
                var last = side == BattleSide.A ? lastSentA : lastSentB;
                var alive = host.LiveCount(side);

                if (alive > 0)
                {
                    if (side == BattleSide.A)
                        seenA = true;
                    else
                        seenB = true;
                }

                var seen = side == BattleSide.A ? seenA : seenB;

                if (!WorldEventBattleRules.WaveDue(tickNow, start, LiveDef().FirstWaveDelaySeconds, last, interval, alive, seen))
                    continue;

                var trigger = last < 0 ? "initial" : seen ? "cleared" : "retry";
                bool placed;

                try
                {
                    placed = host.SendWave(side, tickNow, !anyWaveSent, trigger, cap);
                }
                catch (Exception ex)
                {
                    log.Error($"[WORLDEVENT] battle wave for side {side} threw", ex);
                    placed = false;
                }

                // The next wave waits for this one to be seen and killed; an unplaced pick (an empty roster) retries after the
                // interval rather than every second.
                if (side == BattleSide.A)
                {
                    lastSentA = tickNow;
                    seenA = false;
                }
                else
                {
                    lastSentB = tickNow;
                    seenB = false;
                }

                if (placed)
                    anyWaveSent = true;
            }
        }

        private void TickMarch(double tickNow)
        {
            if (lastMarchAt >= 0 && tickNow - lastMarchAt < WorldEventBattleRules.MarchIntervalSeconds)
                return;

            lastMarchAt = tickNow;
            host.March(tickNow);
        }

        private void Guard(string what, Action tick)
        {
            try
            {
                tick();
            }
            catch (Exception ex)
            {
                log.Error($"[WORLDEVENT] battle {what} tick threw", ex);
            }
        }

        /// <summary>Won when both warlords have been placed and both are dead.</summary>
        public bool IsComplete
        {
            get
            {
                if (activeAt() <= 0)
                    return false;

                return BossDead(BattleSide.A) && BossDead(BattleSide.B);
            }
        }

        /// <summary>
        /// A boss phase that ran out of time fails the run (<see cref="WorldEventOutcome.FailedTimeout"/>), and so does a warlord
        /// that could not be made or placed even after one retry: both go the ordinary failure path (the failure line and the
        /// consolation cache), never an abort. A run whose warlords are both dead is never failed on the same tick (the engine
        /// reads this before IsComplete).
        /// </summary>
        public WorldEventOutcome? FailureOutcome
        {
            get
            {
                if (activeAt() <= 0 || IsComplete)
                    return null;

                if (failed)
                    return WorldEventOutcome.FailedTimeout;

                if (phase == BattlePhase.Boss && bossPhaseStartedAt >= 0
                    && WorldEventBattleRules.BossPhaseOver(now, bossPhaseStartedAt, def.BossPhaseSeconds))
                    return WorldEventOutcome.FailedTimeout;

                return null;
            }
        }

        /// <summary>Waves of both sides are the run's own: the core's wave tick stands down.</summary>
        public bool ReplacesWaveCadence => true;

        /// <summary>The portals stand 27 m out and the armies chase up to 96 m: the neighbouring landblocks stay loaded.</summary>
        public bool HoldsAdjacentLandblocks => true;

        /// <summary>The presence arena reaches 20 m past the portal ring, so a player standing among the armies counts as present.</summary>
        public float? ArenaRadius => (float)(def.Radius + 20.0);

        /// <summary>"No opinion": the run is won by the warlords, never by a kill count.</summary>
        public int? RemainingKills => null;

        public void OnStaged(double stagedAt)
        {
            try
            {
                host.PlacePortals();
            }
            catch (Exception ex)
            {
                log.Error("[WORLDEVENT] battle portals threw", ex);
            }
        }

        public void OnFinish(WorldEventOutcome outcome, double finishedAt) => phase = BattlePhase.Resolved;

        public void OnAudienceResampled(int participantCount)
        {
        }

        public WorldEventMvp Mvp()
        {
            switch (goal?.RuleKind)
            {
                case MvpRule.MostKills:
                    return WorldEventMvpResolver.MostKills(ledger);

                case MvpRule.KillingBlow:
                    return WorldEventMvpResolver.KillingBlow(lastKillerName);

                case MvpRule.KillingBlowAndTopDamage:
                    return WorldEventMvpResolver.KillingBlowAndTopDamage(lastKillerName, topDamagerName);

                default:
                    return WorldEventMvp.None;
            }
        }

        /// <summary>The progress line for the phase the run is in. ASCII only.</summary>
        public string ProgressText
        {
            get
            {
                var start = activeAt();
                var elapsed = start > 0 && now > 0 ? Math.Max(0, now - start) : 0;

                switch (phase)
                {
                    case BattlePhase.Waves:
                        return $"The warbands clash. The warlords step through in {WorldEventBattleRules.FormatClock(def.WavePhaseSeconds - elapsed)}.";

                    case BattlePhase.Duel:
                        return duelStartedAt < 0
                            ? "The warlords are stepping through."
                            : $"The warlords duel each other for another {WorldEventBattleRules.FormatClock(def.DuelSeconds - (now - duelStartedAt))}.";

                    case BattlePhase.Boss:
                        return $"{WarlordsStanding()} of 2 warlords stand. {WorldEventBattleRules.FormatClock(def.BossPhaseSeconds - (now - bossPhaseStartedAt))} to bring them down.";

                    default:
                        return IsComplete ? "Both warlords have fallen." : "The battle is over.";
                }
            }
        }

        private int WarlordsStanding() => (BossDead(BattleSide.A) ? 0 : 1) + (BossDead(BattleSide.B) ? 0 : 1);
    }
}
