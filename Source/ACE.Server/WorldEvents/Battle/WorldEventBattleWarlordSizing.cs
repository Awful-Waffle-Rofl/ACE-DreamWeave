using System;

using ACE.Server.WorldEvents.Defs;

namespace ACE.Server.WorldEvents.Battle
{
    /// <summary>
    /// World Events Battle: how a warlord's health is sized from its named boss's own dials (pure; the same formulas Kill Boss
    /// uses, see WorldEvent.ResolveNamedBossSpawnMult, less its budget mode, which is Kill Boss only).
    ///
    ///  - Throughput mode (the flag is on, the boss has a throughput floor, and the run has a usable sample): the standard
    ///    multiplier, WorldEventThroughput.ResolveBossMult with the boss's FULL targetKillSeconds, clamped to [1, cap / floor]
    ///    exactly as a Kill Boss's is, on a rebase to the floor.
    ///  - Power mode (everything else): the standard multiplier, the boss's power curve at the audience's power (already clamped
    ///    to [1, healthCap] as Kill Boss's is), on the SAME rebase Kill Boss uses in power mode
    ///    (WorldEvent.BossRebaseHealth = BossDef.BaseHealth; 0, which every shipped boss has, leaves the weenie's own health).
    ///    The throughput floor is not the power-mode rebase.
    ///
    /// The kill share is Battle's own dial (BattleDef.WarlordKillShare, default 0.5: half of a standard boss each) and is
    /// applied AFTER the standard clamp, in both modes: a warlord's health is exactly share x what a standard Kill Boss of the
    /// same BossDef would get from the same inputs. It is not floored back up to the rebase, so a small crowd gives
    /// share x floor. Each side's warlord is one of two and both must die inside the boss phase.
    /// </summary>
    public static class WorldEventBattleWarlordSizing
    {
        public enum Mode
        {
            Power,
            Throughput
        }

        public readonly struct Result
        {
            public Result(Mode mode, double mult, uint rebase)
            {
                Mode = mode;
                Mult = mult;
                Rebase = rebase;
            }

            public Mode Mode { get; }

            /// <summary>The multiplier on the rebased health.</summary>
            public double Mult { get; }

            /// <summary>The health the warlord is rebased to before the multiplier; 0 leaves the weenie's own.</summary>
            public uint Rebase { get; }

            /// <summary>The max health this sizing gives a warlord whose own health is <paramref name="weenieHealth"/>.</summary>
            public double Health(uint weenieHealth) => (Rebase != 0 ? Rebase : weenieHealth) * Mult;
        }

        /// <summary>The shipped kill share, and the value a non-finite or out-of-range one falls back to.</summary>
        public const double DefaultKillShare = 0.5;

        /// <summary>The smallest and largest kill share a block may carry.</summary>
        public const double MinKillShare = 0.1;
        public const double MaxKillShare = 1.0;

        /// <summary>A usable kill share: finite and within the range, else the default.</summary>
        public static double SanitizeKillShare(double share)
            => double.IsFinite(share) && share >= MinKillShare && share <= MaxKillShare ? share : DefaultKillShare;

        /// <summary>
        /// The sizing of <paramref name="boss"/>'s warlord. <paramref name="throughputEnabled"/> is
        /// world_events_boss_throughput_scaling_enabled, <paramref name="hasSample"/> whether the run measured long enough
        /// (the boss's own minSampleSeconds), <paramref name="hps"/> the measured health cleared per second and
        /// <paramref name="powerSum"/> the audience's power.
        /// </summary>
        public static Result Resolve(BossDef boss, bool throughputEnabled, bool hasSample, double hps, double powerSum, double killShare)
        {
            if (boss == null)
                return new Result(Mode.Power, 1.0, 0);

            var share = SanitizeKillShare(killShare);
            var floor = boss.EffectiveThroughputFloorHealth;

            if (throughputEnabled && floor > 0 && hasSample)
            {
                var standard = WorldEventThroughput.ResolveBossMult(hps, boss.EffectiveThroughputCalibration,
                    boss.EffectiveTargetKillSeconds, floor, boss.EffectiveThroughputCapHealth);

                return new Result(Mode.Throughput, standard * share, floor);
            }

            // ResolveHealthMult is the standard Kill Boss power multiplier, already clamped to [1, healthCap]; the share follows it.
            // The rebase is Kill Boss's own power-mode rebase (WorldEvent.cs: BossRebaseHealth = boss.BaseHealth), not the floor.
            return new Result(Mode.Power, boss.ResolveHealthMult(powerSum) * share, boss.BaseHealth);
        }
    }
}
