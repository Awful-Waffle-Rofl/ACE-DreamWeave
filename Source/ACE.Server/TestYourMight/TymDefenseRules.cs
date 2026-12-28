using System;
using System.Collections.Generic;

namespace ACE.Server.TestYourMight
{
    /// <summary>Pure rules for the Defense challenge. No world access.</summary>
    public static class TymDefenseRules
    {
        /// <summary>Enemies to spawn for a wave: base + perContestant * contestants, never below 0 and capped at max.</summary>
        public static int EnemyCount(int contestants, int baseEnemies, int perContestant, int max)
        {
            long n = (long)baseEnemies + (long)perContestant * Math.Max(0, contestants);
            return (int)Math.Max(0L, Math.Min(n, (long)Math.Max(0, max)));
        }

        /// <summary>
        /// The circle radius for <paramref name="expected"/> contestants: <c>clamp(baseRadius + perContestant * max(0, expected - 2), baseRadius, maxRadius)</c>.
        /// Two contestants or fewer get the base; a <paramref name="maxRadius"/> below the base never shrinks the circle under it; a negative
        /// <paramref name="perContestant"/> is treated as 0. Pure.
        /// </summary>
        public static double EffectiveRadius(double baseRadius, double perContestant, double maxRadius, int expected)
        {
            var grown = baseRadius + Math.Max(0.0, perContestant) * Math.Max(0, expected - 2);

            if (double.IsNaN(grown))   // an infinite per-contestant times zero extra contestants
                return baseRadius;

            return Math.Min(Math.Max(grown, baseRadius), Math.Max(baseRadius, maxRadius));
        }

        /// <summary>
        /// The radii a plan tries, largest first: <paramref name="target"/>, then 1 m smaller each time while still above the base, and the base
        /// last. A target at or under the base yields just the base. Pure.
        /// </summary>
        public static IEnumerable<double> RadiusSteps(double baseRadius, double target)
        {
            // A target that is not a finite number would never step down (r - 1 == r past 2^53); it gets the base only.
            if (double.IsFinite(target))
                for (var r = target; r > baseRadius; r -= 1.0)
                    yield return r;

            yield return baseRadius;
        }

        /// <summary>
        /// How far from its home (the circle's centre) an enemy may chase before its leash pulls it back: <c>2 * tether</c> as the world event's
        /// boss has it, but never so far that <paramref name="centreDistance"/> + leash leaves the zone (a player killed out there would lose
        /// the zone's death protection), and never under <c>tether + 1</c> (the leash must sit outside the tether). The floor wins when both
        /// cannot hold; the plan avoids that by growing the circle only while <see cref="ZoneCovers"/> keeps the floor inside the zone. Pure.
        /// </summary>
        public static double LeashRadius(double tether, double zoneRadius, double centreDistance)
            => Math.Max(tether + 1.0, Math.Min(2.0 * tether, zoneRadius - centreDistance - 1.0));

        /// <summary>
        /// True when a circle of <paramref name="radius"/> centred <paramref name="centreDistance"/> from the anchor, plus <paramref name="reach"/>
        /// beyond its rim (the enemy tether, the respawn ring), lies inside a protected zone of <paramref name="zoneRadius"/> about the anchor. Pure.
        /// </summary>
        public static bool ZoneCovers(double zoneRadius, double centreDistance, double radius, double reach)
            => centreDistance + radius + reach <= zoneRadius;

        /// <summary>
        /// Out-of-circle grace. Inside (horizDist &lt;= radius) clears the timer. Outside starts it at <paramref name="now"/> if it was not
        /// running, and the player is out once they have been outside for at least <paramref name="grace"/> seconds.
        /// </summary>
        public static (double? OutsideSince, bool Out) Step(double? outsideSince, double horizDist, float radius, double now, double grace)
        {
            if (horizDist <= radius)
                return (null, false);
            double since = outsideSince ?? now;
            return (since, now - since >= grace);
        }
    }
}
