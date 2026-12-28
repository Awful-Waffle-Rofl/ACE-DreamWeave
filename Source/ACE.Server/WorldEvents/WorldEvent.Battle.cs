using System;
using System.Collections.Generic;

using ACE.Server.WorldEvents.Battle;
using ACE.Server.WorldEvents.Defs;
using ACE.Server.WorldObjects;

namespace ACE.Server.WorldEvents
{
    /// <summary>
    /// The Battle half of a run: how a warlord's health is sized from its named boss's dials, and the per-warlord outgoing-damage
    /// controllers (one per side, the same controller and the same dials Kill Boss's single boss has). The single-boss state in
    /// WorldEvent.cs is never touched: a warlord is Wave-kind, so Spawner.BossGuid is never one of them.
    /// </summary>
    public sealed partial class WorldEvent
    {
        // ---- warlord health ---------------------------------------------------------------------------------------------

        /// <summary>
        /// The sizing of <paramref name="boss"/>'s warlord right now (WorldEventBattleWarlordSizing.Resolve), with the run's own
        /// measurements: the throughput flag, the measured health cleared per second, and the audience's power (never below the
        /// biggest crowd the run has seen, so a momentary dip cannot soften a warlord). Logs the numbers it used. Never throws: a
        /// failed read sizes from the power curve with no crowd.
        /// </summary>
        internal WorldEventBattleWarlordSizing.Result ResolveBattleWarlordSizing(BossDef boss, double killShare)
        {
            var hps = 0.0;
            var hasSample = false;
            var power = 0.0;
            var enabled = false;

            try
            {
                enabled = ThroughputScalingEnabled();

                var elapsed = ActiveSeconds(Now());

                hps = Throughput.Throughput(elapsed);
                hasSample = Throughput.HasSample(elapsed, boss?.EffectiveMinSampleSeconds ?? 0);
                power = Math.Max(Audience.PowerSum, PeakPower);
            }
            catch (Exception ex)
            {
                log.Error($"[WORLDEVENT] run={RunId} battle warlord sizing inputs threw; sizing from the power curve", ex);
                hasSample = false;
            }

            var result = WorldEventBattleWarlordSizing.Resolve(boss, enabled, hasSample, hps, power, killShare);

            log.Info($"[WORLDEVENT] run={RunId} battle warlord sizing boss={boss?.Id} mode={result.Mode} throughputFlag={enabled} sample={hasSample} " +
                     $"hps={hps:F1} power={power:F2} killShare={WorldEventBattleWarlordSizing.SanitizeKillShare(killShare):F2} rebase={result.Rebase} mult=x{result.Mult:F2}");

            return result;
        }

        // ---- the failure line --------------------------------------------------------------------------------------------

        /// <summary>
        /// The boss whose "I won" lines a failed run plays: the composed boss for every goal but a Battle (which composes none), and
        /// for a Battle a random surviving warlord's boss (WorldEventBattleWarlords.PickFailBoss). Never throws.
        /// </summary>
        private BossDef FailLineBoss()
        {
            var boss = Composition?.Boss;

            if (Composition?.Goal?.TypeKind != GoalType.Battle)
                return boss;

            try
            {
                bool Stands(BattleSide side)
                {
                    var warlord = Spawner.BattleBoss(side);

                    return warlord != null && !warlord.IsDead && !warlord.IsDestroyed;
                }

                return WorldEventBattleWarlords.PickFailBoss(Composition.BattleWarlords, Stands(BattleSide.A), Stands(BattleSide.B), null) ?? boss;
            }
            catch (Exception ex)
            {
                log.Error($"[WORLDEVENT] run={RunId} battle fail-line boss pick threw", ex);
                return boss;
            }
        }

        // ---- warlord damage ---------------------------------------------------------------------------------------------

        /// <summary>One side's warlord damage state: the measured controller and what the tick tracks around it.</summary>
        internal sealed class WarlordDamageState
        {
            public readonly WorldEventBossDamageController Controller = new WorldEventBossDamageController();

            public int Rating;
            public bool Seeded;
            public uint TopMaxHealth;
            public double TargetHit;
        }

        private readonly Dictionary<BattleSide, WarlordDamageState> warlordDamage = new Dictionary<BattleSide, WarlordDamageState>
        {
            [BattleSide.A] = new WarlordDamageState(),
            [BattleSide.B] = new WarlordDamageState()
        };

        /// <summary>The damage state of a side's warlord; null for BattleSide.None.</summary>
        internal WarlordDamageState WarlordDamage(BattleSide side) => warlordDamage.TryGetValue(side, out var state) ? state : null;

        /// <summary>
        /// Routes one landed hit by <paramref name="attackerGuid"/> on a counted participant to the controller that owns it: the
        /// Kill Boss boss's, or the controller of the side whose warlord the attacker is. Any other attacker (an army creature, a
        /// wave monster) reaches none. Returns true when a controller took it. Called from landblock-group threads; each
        /// controller owns its own monitor.
        /// </summary>
        internal bool RouteBossHit(uint attackerGuid, int damage, uint defenderMaxHealth, bool crit)
        {
            if (attackerGuid == 0)
                return false;

            if (attackerGuid == Spawner.BossGuid)
            {
                OnBossHitPlayer(damage, defenderMaxHealth, crit);
                return true;
            }

            var side = Spawner.BattleBossSideOf(attackerGuid);

            if (side == BattleSide.None)
                return false;

            warlordDamage[side].Controller.NoteHit(damage, defenderMaxHealth, crit);
            return true;
        }

        /// <summary>
        /// The once-per-Active-tick damage decision for both warlords, beside <see cref="TickBossDamage"/>: the same dials, the same
        /// controller, the same write path, one controller per side. Only a Battle run has warlords. Never throws.
        /// </summary>
        private void TickWarlordDamage()
        {
            if (Composition?.Goal?.TypeKind != GoalType.Battle)
                return;

            foreach (var side in new[] { BattleSide.A, BattleSide.B })
                TickWarlordDamage(side);
        }

        private void TickWarlordDamage(BattleSide side)
        {
            try
            {
                var creature = Spawner.BattleBoss(side);

                if (creature == null)
                    return;

                var state = warlordDamage[side];
                var enabled = BossDamageScalingEnabled();

                if (!state.Seeded)
                {
                    state.Seeded = true;
                    state.Rating = Spawner.BattleBossAuthoredDamageRating(side);

                    log.Info($"[WORLDEVENT] run={RunId} battle warlord {side} damage scaling={(enabled ? "on" : "off")} rating={state.Rating}");
                }

                if (!enabled)
                    return;

                var dials = BossDamageDialSource();

                if (state.Controller.PendingHits < Math.Max(1, dials.SampleHits))
                    return;

                // Before TryAdvise, as the single boss's tick: a true advice consumes the window and the step-cap exemption.
                if (!WorldEventSpawner.DamageWriteAvailableFor(creature))
                    return;

                var sampled = WorldEventAudienceSampler.SampleTopMaxHealth(Composition?.AnchorPosition, EffectiveParticipantRadius);

                if (sampled > 0)
                    state.TopMaxHealth = sampled;

                if (state.TopMaxHealth == 0)
                    return;

                var hitsToKill = double.IsFinite(dials.HitsToKill) && dials.HitsToKill > 0
                    ? dials.HitsToKill
                    : WorldEventBossDamageController.DefaultHitsToKill;

                state.TargetHit = state.TopMaxHealth / hitsToKill;

                if (!state.Controller.TryAdvise(state.Rating, state.TopMaxHealth, dials, out var newRating, out var diag))
                    return;

                var oldRating = state.Rating;

                if (!Spawner.ApplyBossDamageRating(this, creature, newRating))
                    return;

                state.Rating = newRating;

                log.Info($"[WORLDEVENT] run={RunId} battle warlord {side} damage rating={oldRating}->{newRating} " +
                         $"targetHit={diag.TargetHit:F0} observedMean={diag.ObservedMean:F0} hits={diag.Hits} " +
                         $"crits={diag.Crits} topMaxHealth={state.TopMaxHealth} hitsToKill={hitsToKill:F2}");
            }
            catch (Exception ex)
            {
                log.Error($"[WORLDEVENT] run={RunId} battle warlord {side} damage tick threw", ex);
            }
        }
    }
}
