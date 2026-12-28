using System;
using System.Collections.Generic;
using System.Numerics;

namespace ACE.Server.TestYourMight
{
    /// <summary>Pure geometry for the Speed challenge: circle placement and pass detection. No world access.</summary>
    public static class TymSpeedLayout
    {
        /// <summary>Wisps in one circle's ring. Every one of these points is probed, so a wisp never lands on refused ground.</summary>
        public const int RingSampleCount = 8;

        private const int AttemptsPerCircle = 400;

        /// <summary>The points a circle's ring wisps occupy: <see cref="RingSampleCount"/> evenly spaced points at <paramref name="radius"/>.</summary>
        public static IReadOnlyList<Vector2> RingSamples(Vector2 centre, float radius)
        {
            var pts = new Vector2[RingSampleCount];
            for (int i = 0; i < RingSampleCount; i++)
            {
                double a = 2.0 * Math.PI * i / RingSampleCount;
                pts[i] = new Vector2(centre.X + radius * (float)Math.Cos(a), centre.Y + radius * (float)Math.Sin(a));
            }
            return pts;
        }

        /// <summary>
        /// Place up to <paramref name="count"/> circle centres inside <paramref name="maxRadius"/> of the anchor (the whole circle stays inside),
        /// at least <paramref name="minSpacing"/> apart. A candidate is refused when its centre or any ring sample is on a cell
        /// <paramref name="allowed"/> refuses or has no ground, or when the ground height over the centre and ring varies by more than
        /// <paramref name="maxSlopeDeltaZ"/>. Deterministic for a given seeded <paramref name="rng"/>. On a shortfall the circles found
        /// are returned and <paramref name="failure"/> is set; otherwise it is null.
        /// </summary>
        public static IReadOnlyList<Vector2> PlaceCircles(Random rng, Vector2 anchorLocal, float maxRadius, int count, float minSpacing, float circleRadius,
            float maxSlopeDeltaZ, Func<float, float, float?> ground, Func<float, float, bool> allowed, out string failure)
        {
            var placed = new List<Vector2>();
            failure = null;
            float reach = maxRadius - circleRadius;

            if (count > 0 && reach > 0f)
            {
                int attempts = count * AttemptsPerCircle;
                for (int n = 0; n < attempts && placed.Count < count; n++)
                {
                    double ang = rng.NextDouble() * 2.0 * Math.PI;
                    double rad = reach * Math.Sqrt(rng.NextDouble());
                    var c = new Vector2(anchorLocal.X + (float)(rad * Math.Cos(ang)), anchorLocal.Y + (float)(rad * Math.Sin(ang)));

                    bool spaced = true;
                    foreach (var p in placed)
                        if (Vector2.Distance(p, c) < minSpacing) { spaced = false; break; }
                    if (!spaced)
                        continue;

                    if (CircleUsable(c, circleRadius, maxSlopeDeltaZ, ground, allowed))
                        placed.Add(c);
                }
            }

            if (placed.Count < count)
                failure = $"placed {placed.Count} of {count} circles (radius {maxRadius:0.#}, spacing {minSpacing:0.#}, slope limit {maxSlopeDeltaZ:0.##})";
            return placed;
        }

        private static bool CircleUsable(Vector2 c, float circleRadius, float maxSlopeDeltaZ, Func<float, float, float?> ground, Func<float, float, bool> allowed)
        {
            float lo = float.MaxValue, hi = float.MinValue;
            bool Probe(Vector2 p)
            {
                if (!allowed(p.X, p.Y))
                    return false;
                var z = ground(p.X, p.Y);
                if (z == null)
                    return false;
                if (z.Value < lo) lo = z.Value;
                if (z.Value > hi) hi = z.Value;
                return true;
            }

            if (!Probe(c))
                return false;
            foreach (var s in RingSamples(c, circleRadius))
                if (!Probe(s))
                    return false;
            return hi - lo <= maxSlopeDeltaZ;
        }

        /// <summary>A pass between two samples: the segment prev->cur comes within passRadius of the centre horizontally.</summary>
        public static bool Passed(Vector2 prev, Vector2 cur, Vector2 centre, float passRadius)
        {
            var seg = cur - prev;
            float len2 = seg.LengthSquared();
            float t = len2 <= 1e-9f ? 0f : Math.Clamp(Vector2.Dot(centre - prev, seg) / len2, 0f, 1f);
            var nearest = prev + seg * t;
            return Vector2.Distance(nearest, centre) <= passRadius;
        }

        /// <summary>
        /// Private message to a contestant: their next circle as "N of T" with how many they have passed, and, when their position
        /// is known, how far and which way it is (8-point compass in the landblock frame, +x east and +y north, whole metres).
        /// "Circle 8 of 8 (7 passed)" cannot be misread as nine circles, which "1 left" could.
        /// </summary>
        public static string NextLine(int nextIndex1Based, int total, Vector2? from, Vector2 centre)
        {
            var line = $"Speed: head for Circle {nextIndex1Based} of {total} ({nextIndex1Based - 1} passed)";

            if (from.HasValue)
            {
                var d = centre - from.Value;
                var metres = (int)Math.Round(d.Length(), MidpointRounding.AwayFromZero);
                var compass = ACE.Server.Pvp.Battlegrounds.KothHillSchedule.Compass(d.X, d.Y);

                line += compass == "centre" ? ", right here" : $", {metres} m {compass}";
            }

            return line + ".";
        }

        /// <summary>The last link of the fallback chain: the spacing never drops below this (the pre-2026-12-10 default).</summary>
        public const float MinSpacingFloor = 6f;

        /// <summary>How much each fallback attempt gives up.</summary>
        public const float SpacingStep = 2f;

        /// <summary>
        /// The spacings to try, widest first: <paramref name="preferred"/>, then 2 m less each time, ending exactly on the floor
        /// (<see cref="MinSpacingFloor"/>, or <paramref name="preferred"/> itself when that is already lower). Pure.
        /// </summary>
        public static IReadOnlyList<float> SpacingLadder(float preferred)
        {
            var floor = Math.Min(MinSpacingFloor, preferred);
            var steps = new List<float>();

            for (var s = preferred; s > floor + 1e-4f; s -= SpacingStep)
                steps.Add(s);

            steps.Add(floor);
            return steps;
        }

        /// <summary>
        /// <see cref="PlaceCircles"/> at <paramref name="preferredSpacing"/>; when that falls short, again at each narrower spacing of
        /// <see cref="SpacingLadder"/> down to the floor, sharing one <paramref name="rng"/> (so a seed still gives one layout). The result
        /// is the first complete placement, and <paramref name="usedSpacing"/> is the spacing it was made at. When even the floor falls short
        /// the circles found are returned, <paramref name="failure"/> names the shortfall at the floor, and <paramref name="usedSpacing"/> is the floor.
        /// </summary>
        public static IReadOnlyList<Vector2> PlaceCirclesWithFallback(Random rng, Vector2 anchorLocal, float maxRadius, int count, float preferredSpacing,
            float circleRadius, float maxSlopeDeltaZ, Func<float, float, float?> ground, Func<float, float, bool> allowed, out float usedSpacing, out string failure)
        {
            IReadOnlyList<Vector2> placed = Array.Empty<Vector2>();
            usedSpacing = preferredSpacing;
            failure = null;

            foreach (var spacing in SpacingLadder(preferredSpacing))
            {
                usedSpacing = spacing;
                placed = PlaceCircles(rng, anchorLocal, maxRadius, count, spacing, circleRadius, maxSlopeDeltaZ, ground, allowed, out failure);

                if (failure == null)
                    return placed;
            }

            return placed;
        }
    }
}
