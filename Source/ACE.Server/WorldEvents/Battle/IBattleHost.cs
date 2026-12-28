using System;

namespace ACE.Server.WorldEvents.Battle
{
    /// <summary>
    /// What a <see cref="BattleObjective"/> reads from and does to the run around it. Production wraps the run's spawner and wave
    /// step (<see cref="BattleEventHost"/>); a test supplies a fake, so the phases and timers are driven by a fake clock with no
    /// landblock. Members are called on the world thread, except <see cref="BossGuid"/> and <see cref="BossSideOf"/>,
    /// which the objective also calls from a dying creature's landblock thread and which must be thread-safe.
    /// </summary>
    internal interface IBattleHost
    {
        /// <summary>The run was staged: place the six portals (inert decor).</summary>
        void PlacePortals();

        /// <summary>How many army creatures of <paramref name="side"/> stand, the warlords excluded.</summary>
        int LiveCount(BattleSide side);

        /// <summary>The sampled audience size the wave and cap scale against.</summary>
        int AudienceCount { get; }

        /// <summary>The source theme's own wave interval, for a battle that sets none.</summary>
        double SourceWaveIntervalSeconds { get; }

        /// <summary>Sends one wave to <paramref name="side"/>'s portals through the run's wave step; true when a pick was placed.</summary>
        bool SendWave(BattleSide side, double now, bool initial, string trigger, int maxAlive);

        /// <summary>Sends both warlords, each from its side's large portal. False when either cannot be sent (no composed warlord, or no large portal to send it from).</summary>
        bool IssueBosses(double now);

        /// <summary>Sends the warlord of every side that has none placed yet, once more (the placement retry). False when nothing could be sent.</summary>
        bool RetryBosses(double now);

        /// <summary>True when the placed warlord of <paramref name="side"/> is dead or destroyed (read from the creature, not from a death event). False while it is unplaced.</summary>
        bool BossGone(BattleSide side);

        /// <summary>The placed warlord of <paramref name="side"/>, or 0 until it stands in the world.</summary>
        uint BossGuid(BattleSide side);

        /// <summary>The side a warlord guid belongs to, or <see cref="BattleSide.None"/> for any other creature.</summary>
        BattleSide BossSideOf(uint guid);

        /// <summary>Starts the duel between the two placed warlords. False when it could not start (they then fight as ordinary bosses).</summary>
        bool BeginDuel(TimeSpan duration);

        /// <summary>The march pass: idle army creatures are aimed at the nearest enemy-side creature or player in the arena.</summary>
        void March(double now);

        /// <summary>A world-wide in-run line.</summary>
        void Announce(string line);
    }
}
