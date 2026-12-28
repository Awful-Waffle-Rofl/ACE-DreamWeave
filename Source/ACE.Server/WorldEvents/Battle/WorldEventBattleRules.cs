using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Server.WorldEvents.Defs;

namespace ACE.Server.WorldEvents.Battle
{
    /// <summary>The phases of a Battle run, in order. Resolved is set when the run finishes, whatever the outcome.</summary>
    public enum BattlePhase
    {
        /// <summary>Both sides' portals send waves.</summary>
        Waves,

        /// <summary>The warlords have been sent and fight only each other (from arrival until the window ends).</summary>
        Duel,

        /// <summary>The warlords target normally; the clock to bring both down is running.</summary>
        Boss,

        Resolved
    }

    /// <summary>One portal of the battlefield: whose it is, how big, and where it stands (compass bearing and distance from the anchor).</summary>
    public readonly struct BattlePortalSpot
    {
        public BattlePortalSpot(BattleSide side, PortalRole role, double bearing, double radius)
        {
            Side = side;
            Role = role;
            Bearing = bearing;
            Radius = radius;
        }

        public BattleSide Side { get; }

        public PortalRole Role { get; }

        public double Bearing { get; }

        public double Radius { get; }
    }

    /// <summary>
    /// Pure rules of the Battle World Event, kept free of any live object so their truth tables are testable.
    /// </summary>
    public static class WorldEventBattleRules
    {
        /// <summary>
        /// A Battle army creature's death is UNEARNED when players dealt it no damage at all: it died to the other
        /// army (or to anything that is not a player or a player's combat pet), so it must pay nothing, bank no loot
        /// and not count as event credit. ANY player damage, including a combat pet's, earns the death. A creature
        /// that is not a Battle creature is never unearned, so every other World Event goal is untouched. Owner
        /// decision, 2026-12-06.
        /// </summary>
        public static bool IsUnearned(bool isBattleCreature, float playerCreditedDamage)
            => isBattleCreature && !(playerCreditedDamage > 0f);

        /// <summary>How long both warlords have to appear before the run is given up as a placement fault, in seconds.</summary>
        public const double BossPlacementGraceSeconds = 20;

        /// <summary>
        /// How long a warlord must have been seen dead or destroyed continuously, on the objective's clock, before the run counts it
        /// dead WITHOUT its death event. The creature reads dead (health 0) a moment before Creature.Die forwards the death to the
        /// run, so counting it at once could finish the run before the killing blow's credit and the MVP were recorded. The death
        /// event itself is never debounced.
        /// </summary>
        public const double BossGoneDebounceSeconds = 2;

        /// <summary>How often the march pass looks for idle army creatures, in seconds.</summary>
        public const double MarchIntervalSeconds = 2;

        /// <summary>
        /// Which army a portal belongs to: the western half of the battlefield (bearings 180 to 360, exclusive of 180) is side A
        /// (the first composed family), the eastern half side B. The layout never places a portal on the north-south axis.
        /// </summary>
        public static BattleSide SideOfBearing(double bearing)
        {
            var b = ((bearing % 360) + 360) % 360;

            return b > 180 ? BattleSide.A : BattleSide.B;
        }

        /// <summary>
        /// The portals of a run: the start-spot plan's portals when it made one, else the layout's own six at
        /// <paramref name="radius"/> (an anchor with no checked ground, such as an indoor one).
        /// </summary>
        public static List<BattlePortalSpot> PortalSpots(WorldEventAreaPlan plan, double radius)
        {
            if (plan != null && plan.Ok && plan.Portals != null && plan.Portals.Count > 0)
                return plan.Portals.Select(p => new BattlePortalSpot(SideOfBearing(p.Bearing), p.Role, p.Bearing, p.Radius)).ToList();

            return WorldEventBattleLayout.Requests(radius)
                .Select(r => new BattlePortalSpot(SideOfBearing(r.Bearing), r.Role, r.Bearing, r.Radius))
                .ToList();
        }

        /// <summary>
        /// The resend interval for one side's wave that never arrived, in a phase (WaveDue): the base interval, divided by the rate multiplier from the moment the
        /// warlords are sent. That is BOTH the duel window and the boss phase (owner ruling: waves run at half rate once the
        /// warlords are out), so the rate does not step back up when the duel ends.
        /// </summary>
        public static double WaveInterval(BattlePhase phase, double baseInterval, double rateMultiplier)
            => phase == BattlePhase.Waves || phase == BattlePhase.Resolved
                ? baseInterval
                : BattleDef.BossPhaseInterval(baseInterval, rateMultiplier);

        /// <summary>
        /// Whether a side may be sent its next wave now. The first wave goes once the first-wave delay has passed. After that a
        /// side's next wave waits for its current one to be killed: nothing is sent while any of the side's army stands
        /// (<paramref name="alive"/> above 0). Once the current wave has been seen standing (<paramref name="currentWaveSeen"/>) and
        /// is then all dead, the next goes at once. A wave never seen standing (its placement failed, or nothing was picked) is
        /// retried after <paramref name="interval"/> from its send, so a lost wave cannot stall the side, nor resend every tick
        /// while a placed one is still on its way into the world.
        /// </summary>
        public static bool WaveDue(double now, double activeAt, double firstWaveDelay, double lastSentAt, double interval, int alive, bool currentWaveSeen)
        {
            if (lastSentAt < 0)
                return now - activeAt >= firstWaveDelay;

            if (alive > 0)
                return false;

            return currentWaveSeen || now - lastSentAt >= interval;
        }

        /// <summary>
        /// The phase a run is in (pure, for the clock rules): Waves until <paramref name="wavePhase"/> seconds after Active, then
        /// Duel while the window runs, then Boss.
        /// </summary>
        public static bool WavePhaseOver(double now, double activeAt, int wavePhaseSeconds) => now - activeAt >= wavePhaseSeconds;

        /// <summary>The duel window is over: its time is up or either warlord has died.</summary>
        public static bool DuelOver(double now, double duelStartedAt, int duelSeconds, bool anyBossDead)
            => anyBossDead || now - duelStartedAt >= duelSeconds;

        /// <summary>The boss phase has run out of time: its clock started at <paramref name="bossPhaseStartedAt"/>.</summary>
        public static bool BossPhaseOver(double now, double bossPhaseStartedAt, int bossPhaseSeconds) => now - bossPhaseStartedAt >= bossPhaseSeconds;

        /// <summary>One creature the march pass may aim an idle army creature at: its side, whether it is a player, whether it carries a duel tag, and its squared distance.</summary>
        public readonly struct MarchCandidate
        {
            public MarchCandidate(BattleSide side, bool isPlayer, bool inDuel, double distanceSquared)
            {
                Side = side;
                IsPlayer = isPlayer;
                InDuel = inDuel;
                DistanceSquared = distanceSquared;
            }

            public BattleSide Side { get; }

            public bool IsPlayer { get; }

            public bool InDuel { get; }

            public double DistanceSquared { get; }
        }

        /// <summary>
        /// May the march pass aim this creature at all? It must be an army creature (it has a side), must not be fighting in the
        /// warlord duel (the duel owns its target: the march never overrides it), and must be idle (not already awake on a target).
        /// </summary>
        public static bool MayMarch(BattleSide side, bool inDuel, bool awake) => side != BattleSide.None && !inDuel && !awake;

        /// <summary>
        /// <see cref="MayMarch(BattleSide, bool, bool)"/> plus the opening window: an AWAKE army creature still inside its window is
        /// marched too (to be put on the other army) when it is NOT already on a holdable enemy-army target - it was woken by a
        /// player before the first pass, or has no target. Outside the window an awake creature is never marched, and a creature in
        /// the duel never is.
        /// </summary>
        public static bool MayMarch(BattleSide side, bool inDuel, bool awake, bool inArmyWindow, bool onEnemyArmyTarget)
            => side != BattleSide.None && !inDuel && (!awake || (inArmyWindow && !onEnemyArmyTarget));

        /// <summary>
        /// The index of the candidate an idle creature of <paramref name="mine"/> is aimed at, or -1: the nearest within
        /// <paramref name="maxDistanceSquared"/> that is a player or a creature of the OTHER army. Never its own side, never a
        /// creature of no side that is not a player, never a creature in the duel, never a non-finite or negative distance.
        /// With <paramref name="preferArmy"/> (the creature is inside its opening window, see <see cref="ArmyFirstActive"/>) the
        /// nearest creature of the other army wins whenever there is one in range, a player however close notwithstanding; with
        /// none in range the ordinary pick stands.
        /// </summary>
        public static int PickMarchTarget(BattleSide mine, IReadOnlyList<MarchCandidate> candidates, double maxDistanceSquared, bool preferArmy = false)
        {
            if (candidates == null || mine == BattleSide.None)
                return -1;

            if (preferArmy)
            {
                var army = PickArmyFirstTarget(mine, candidates, maxDistanceSquared);

                if (army >= 0)
                    return army;
            }

            var best = -1;

            for (var i = 0; i < candidates.Count; i++)
            {
                var c = candidates[i];

                if (c.InDuel || !(c.IsPlayer || IsEnemyArmy(mine, c.Side)))
                    continue;

                if (!UsableDistance(c.DistanceSquared, maxDistanceSquared))
                    continue;

                if (best < 0 || c.DistanceSquared < candidates[best].DistanceSquared)
                    best = i;
            }

            return best;
        }

        /// <summary>True when <paramref name="other"/> is an army and not <paramref name="mine"/> (so neither is None, and they differ).</summary>
        public static bool IsEnemyArmy(BattleSide mine, BattleSide other) => mine != BattleSide.None && other != BattleSide.None && other != mine;

        private static bool UsableDistance(double d, double maxDistanceSquared) => double.IsFinite(d) && d >= 0 && d <= maxDistanceSquared;

        /// <summary>
        /// The opening preference of a wave creature: it holds from its spawn for <paramref name="seconds"/> (0 or less turns it
        /// off, as does a spawn time that was never recorded). Pure; all times on the server's running clock.
        /// </summary>
        public static bool ArmyFirstActive(double now, double spawnedAt, double seconds)
            => seconds > 0 && double.IsFinite(seconds) && double.IsFinite(spawnedAt) && now - spawnedAt < seconds;

        /// <summary>When the opening preference ends (the running-clock time a retarget should be pulled up to).</summary>
        public static double ArmyFirstEnd(double spawnedAt, double seconds) => spawnedAt + seconds;

        /// <summary>
        /// The index of the nearest candidate that is a creature of the OTHER army from <paramref name="mine"/>, within
        /// <paramref name="maxDistanceSquared"/>, or -1 when there is none (the caller then falls back to ordinary targeting). A
        /// player, a creature of no side, a creature of its own side and a creature in the duel are never picked.
        /// </summary>
        public static int PickArmyFirstTarget(BattleSide mine, IReadOnlyList<MarchCandidate> candidates, double maxDistanceSquared)
        {
            var best = -1;

            if (candidates == null || mine == BattleSide.None)
                return best;

            for (var i = 0; i < candidates.Count; i++)
            {
                var c = candidates[i];

                if (c.InDuel || c.IsPlayer || !IsEnemyArmy(mine, c.Side) || !UsableDistance(c.DistanceSquared, maxDistanceSquared))
                    continue;

                if (best < 0 || c.DistanceSquared < candidates[best].DistanceSquared)
                    best = i;
            }

            return best;
        }

        /// <summary>
        /// Whether an enemy-army target is still worth holding: alive (not dead, not destroyed), attackable, not itself a warlord in
        /// the duel, and within <paramref name="maxDistanceSquared"/> (the chase limit; past it the chase is abandoned). Otherwise
        /// the lock releases and the ordinary retarget runs.
        /// </summary>
        public static bool CanHoldArmyTarget(bool alive, bool attackable, bool targetInDuel, double distanceSquared, double maxDistanceSquared)
            => alive && attackable && !targetInDuel && UsableDistance(distanceSquared, maxDistanceSquared);

        /// <summary>
        /// The alert / attacked paths during the opening window: does the creature keep the enemy-army target it already has
        /// instead of switching to <paramref name="newTargetSide"/>'s creature (a player or pet is side None)? True only when the
        /// window is open, the creature is an army creature in no duel, its current target is holdable
        /// (<see cref="CanHoldArmyTarget"/>) and of the OTHER army, and the newcomer is not itself of the other army (a switch
        /// from one enemy-army creature to another is ordinary).
        /// </summary>
        public static bool KeepsArmyTarget(bool windowActive, BattleSide mine, bool inDuel, bool currentTargetHoldable, BattleSide currentTargetSide, BattleSide newTargetSide)
            => windowActive && mine != BattleSide.None && !inDuel && currentTargetHoldable
               && IsEnemyArmy(mine, currentTargetSide) && !IsEnemyArmy(mine, newTargetSide);

        /// <summary>m:ss, e.g. 6:05; never negative.</summary>
        public static string FormatClock(double seconds)
        {
            var s = (int)Math.Ceiling(Math.Max(0, seconds));

            return $"{s / 60}:{s % 60:D2}";
        }
    }
}
