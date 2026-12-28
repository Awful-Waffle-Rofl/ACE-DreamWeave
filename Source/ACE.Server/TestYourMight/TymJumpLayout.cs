using System;
using System.Collections.Generic;
using System.Numerics;

using ACE.Server.ThreadDungeons;

namespace ACE.Server.TestYourMight
{
    /// <summary>The large top platform of a Test Your Might jump round, in landblock-local metres. Half is the half side of the square.</summary>
    public readonly record struct Summit(float X, float Y, float Top, float Bottom, float Half);

    /// <summary>
    /// How hard one round is: the gap and rise ranges its pads are drawn from (metres, edge to edge and per pad) and the pad size as a multiple
    /// of the 2 x 2 x 0.4 m slab. Round 1 is JumpConfig's own ranges at full size; every later round is harder (see <see cref="TymJumpLayout.DifficultyFor"/>).
    /// </summary>
    public readonly record struct JumpDifficulty(int Round, float GapMin, float GapMax, float RiseMin, float RiseMax, float PadScale);

    /// <summary>The per-round steps of the difficulty ramp and the safety margin of a round's course inside the summit under it.</summary>
    public sealed record JumpProgression(float GapStep, float RiseStep, float PadScaleStep, float PadScaleMin, float SummitMargin);

    /// <summary>One planned jump round: the pad course, the summit beyond its top pad, the layout seed that produced it, and its difficulty.</summary>
    public sealed record TymJumpRound(JumpLayout Course, Summit Summit, int Seed, JumpDifficulty Difficulty)
    {
        /// <summary>The pads' size as a multiple of the weenie's slab (spawned as ObjScale).</summary>
        public float PadScale => Difficulty.PadScale;
    }

    /// <summary>
    /// The pure Jump layout of the Test Your Might contest: rounds that each climb from the previous round's summit to a new
    /// one. Built around JumpCourse.Generate, which it does not change. No world, no PropertyManager.
    ///
    /// Round N+1's whole course sits OVER round N's summit, inside its footprint less a margin: a fall during N+1 lands on summit N, from
    /// where the player can climb again, and only a fall off its edge reaches the ground. The summit is therefore one fixed size, sized for a
    /// full course; the course is constrained to that square rather than the summit being sized to a course planned first (the course needs the
    /// summit's position and the summit needs the course's top pad, so sizing it per course would be circular).
    /// </summary>
    public static class TymJumpLayout
    {
        /// <summary>
        /// The summit's floor panel (setup 0x02000898) at scale 1: half its 10 m side, and its thickness. Its origin is the centre of its TOP face.
        /// </summary>
        public const float PanelHalf = 5f;
        public const float PanelThickness = 0.15f;

        /// <summary>
        /// How many panels a summit of this half side takes along each side: the fewest that never need a scale above 1. NEVER STRETCH A SOLID SLAB PAST
        /// ITS OWN SIZE: the client registers a solid (physics BSP) object only in the 24 m land cells its UNSCALED box touches, so whatever part of a
        /// stretched slab reaches into another cell is drawn but not solid. The one 2 m slab at scale 8 used until 2026-12-21 had such a part on about
        /// four placements in five, always toward an outer edge, and players fell through it.
        /// </summary>
        public static int PanelsPerSide(float half) => Math.Max(1, (int)MathF.Ceiling(half / PanelHalf - 1e-4f));

        /// <summary>The ObjScale every panel of a summit of this half side spawns at: never above 1 (see <see cref="PanelsPerSide"/>).</summary>
        public static float PanelScale(float half) => Math.Min(1f, half / (PanelsPerSide(half) * PanelHalf));

        /// <summary>The panel centres that tile the summit's square exactly, edge to edge. Pure.</summary>
        public static IReadOnlyList<(float X, float Y)> Panels(Summit s)
        {
            var n = PanelsPerSide(s.Half);
            var step = 2f * s.Half / n;
            var centres = new List<(float X, float Y)>(n * n);

            for (var ix = 0; ix < n; ix++)
                for (var iy = 0; iy < n; iy++)
                    centres.Add((s.X - s.Half + (ix + 0.5f) * step, s.Y - s.Half + (iy + 0.5f) * step));

            return centres;
        }

        /// <summary>
        /// How far under a summit's top the terrain beneath it must stay, as a multiple of its half side (3.2 m for the shipped 8 m). More than the panels
        /// need: the fall rule (<c>jump.groundFallBelow</c>, 2 m) never judges a body standing on ground closer to the top than that.
        /// </summary>
        private const float TerrainDepthPerHalf = 0.4f;

        private const int Headings = 8;

        /// <summary>The summit sits at least this far (metres) above the summit it is built over, slab to slab: a slab never touches another.</summary>
        private const float SummitSeparation = 0.5f;

        /// <summary>The tallest single rise a round may ask for: the design jump height less <see cref="JumpCourse.RiseMargin"/>, 0.01 m under so float noise never refuses it.</summary>
        public static float RiseCeiling(JumpConfig config)
            => MathF.Floor((JumpCourse.JumpHeight(config.DesignJumpSkill) - JumpCourse.RiseMargin) * 100f) / 100f - 0.01f;

        /// <summary>
        /// The difficulty of <paramref name="round"/> (1-based): the config's ranges plus the per-round steps. Gaps and rises step up each round (the
        /// rise ceiling is <see cref="RiseCeiling"/>, so a step is never unreachable by design) and the pads shrink to the minimum scale. Pure.
        /// </summary>
        public static JumpDifficulty DifficultyFor(JumpConfig config, JumpProgression p, int round)
        {
            var n = Math.Max(1, round) - 1;
            var ceiling = RiseCeiling(config);
            var riseMax = Math.Min(ceiling, config.RiseMax + n * p.RiseStep);
            var riseMin = Math.Min(riseMax, config.RiseMin + n * p.RiseStep);
            var scale = Math.Max(Math.Min(1f, p.PadScaleMin), 1f - n * p.PadScaleStep);

            return new JumpDifficulty(Math.Max(1, round), config.GapMin + n * p.GapStep, config.GapMax + n * p.GapStep, riseMin, riseMax, scale);
        }

        /// <summary>
        /// Plans round <paramref name="round"/>. Round 1 (<paramref name="from"/> null) climbs from the ground at <paramref name="startLocal"/>;
        /// round N+1 climbs from <paramref name="from"/>'s top, its pads all inside that summit's footprint less
        /// <see cref="JumpProgression.SummitMargin"/>. The new summit is <paramref name="summitHalf"/> from centre to edge (tiled from <see cref="Panels"/>), level with the top pad,
        /// <paramref name="summitGap"/> beyond it edge to edge, and clear of every pad (inflated), so nothing sits under it; of the placements that fit, the
        /// one nearest <paramref name="startLocal"/> wins, which keeps a tall contest from drifting out of its leave limit. Null with
        /// <paramref name="failure"/> when no attempt fits. Deterministic for a seed. Pure.
        /// </summary>
        public static TymJumpRound Plan(JumpConfig config, JumpProgression progression, int round, int seed, int attempts, Vector3 startLocal, Summit? from,
            float summitHalf, float summitGap, Func<float, float, float?> ground, Func<float, float, bool> allowed, out string failure)
        {
            failure = null;

            if (config == null || progression == null || ground == null || allowed == null)
            {
                failure = "no config, progression, ground or bounds";
                return null;
            }

            var difficulty = DifficultyFor(config, progression, round);
            var padHalf = JumpCourse.PadHalf * difficulty.PadScale;
            var npc = startLocal;
            var groundUsed = ground;
            var allowedUsed = allowed;
            var radius = config.Radius;
            var firstDistance = config.FirstDistance;

            if (from is Summit prev)
            {
                // The whole course floats over the summit: its footprint less the margin bounds every pad, and what is below the slab is not the
                // course's business (the summit itself was checked against the terrain when it was placed).
                var region = prev.Half - progression.SummitMargin;
                npc = new Vector3(prev.X, prev.Y, prev.Top);
                radius = prev.Half * 2f;
                firstDistance = 0f;
                groundUsed = (x, y) => prev.Top;
                allowedUsed = (x, y) => allowed(x, y) && Math.Abs(x - prev.X) <= region && Math.Abs(y - prev.Y) <= region;
            }

            var useConfig = new JumpConfig
            {
                NpcWcid = config.NpcWcid, PlatformWcid = config.PlatformWcid, GoalWcid = config.GoalWcid,
                PrizeRolls = config.PrizeRolls, TimeSeconds = config.TimeSeconds, Platforms = config.Platforms,
                RiseMin = difficulty.RiseMin, RiseMax = difficulty.RiseMax, GapMin = difficulty.GapMin, GapMax = difficulty.GapMax,
                Radius = radius, FirstDistance = firstDistance,
                DesignJumpSkill = config.DesignJumpSkill, DesignRunSpeed = config.DesignRunSpeed,
                PadScale = difficulty.PadScale,
            };

            var summitThickness = PanelThickness * PanelScale(summitHalf);
            var lastWhy = "no attempt";

            for (var attempt = 0; attempt < attempts; attempt++)
            {
                var layoutSeed = JumpEncounterType.LayoutSeedFor(seed, attempt);
                var course = JumpCourse.Generate(useConfig, new Random(layoutSeed), npc, groundUsed, allowedUsed, out var why);

                if (course == null)
                {
                    lastWhy = why;
                    continue;
                }

                if (from is Summit start)
                {
                    var pad0 = course.Pads[0];
                    var gap = SquareEdgeGap(start.X, start.Y, start.Half, pad0.X, pad0.Y, padHalf);

                    // The real rise from the summit's top (0 horizontal gap while the pad is over the summit, which the region bound guarantees).
                    if (!JumpCourse.IsStepReachable(pad0.Top - start.Top, gap, config.DesignJumpSkill, config.DesignRunSpeed, out why))
                    {
                        lastWhy = "round start: " + why;
                        continue;
                    }
                }

                if (TryPlaceSummit(course, padHalf, summitHalf, summitThickness, summitGap, config.DesignJumpSkill, config.DesignRunSpeed, startLocal, ground, allowed, from, out var summit))
                    return new TymJumpRound(course, summit, layoutSeed, difficulty);

                lastWhy = "no clear spot for the summit";
            }

            failure = $"no jump round fits after {attempts} attempts (last: {lastWhy})";
            return null;
        }

        private static bool TryPlaceSummit(JumpLayout course, float padHalf, float half, float thickness, float gap, uint jumpSkill, float runSpeed, Vector3 centre,
            Func<float, float, float?> rawGround, Func<float, float, bool> allowed, Summit? from, out Summit summit)
        {
            summit = default;
            var top = course.TopPad.Top;
            var bottom = top - thickness;

            // The step from the top pad onto the summit is level; the caller's gap must be jumpable.
            if (!JumpCourse.IsStepReachable(0f, gap, jumpSkill, runSpeed, out _))
                return false;

            // One slab never touches another: the summit this one is built over ends well under this one's underside.
            if (from is Summit under && !(bottom >= under.Top + SummitSeparation))
                return false;

            var found = false;
            var bestDistance = float.MaxValue;

            for (var h = 0; h < Headings; h++)
            {
                var angle = h * Math.PI / 4;
                var dir = new Vector2((float)Math.Cos(angle), (float)Math.Sin(angle));
                var d = CentreDistanceForGap(dir, gap, half, padHalf);
                var cx = course.TopPad.X + dir.X * d;
                var cy = course.TopPad.Y + dir.Y * d;
                var candidate = new Summit(cx, cy, top, bottom, half);
                var away = (cx - centre.X) * (cx - centre.X) + (cy - centre.Y) * (cy - centre.Y);

                if (away < bestDistance && SummitFits(candidate, course, padHalf, gap, rawGround, allowed))
                {
                    summit = candidate;
                    bestDistance = away;
                    found = true;
                }
            }

            return found;
        }

        private static bool SummitFits(Summit s, JumpLayout course, float padHalf, float gap, Func<float, float, float?> rawGround, Func<float, float, bool> allowed)
        {
            foreach (var (x, y) in SummitSamples(s))
            {
                if (!allowed(x, y))
                    return false;

                var g = rawGround(x, y);

                if (g == null || float.IsNaN(g.Value) || !(g.Value < s.Top - s.Half * TerrainDepthPerHalf - JumpCourse.GroundClearance))
                    return false;
            }

            var span = s.Half + JumpCourse.OverlapInflation + padHalf;

            for (var i = 0; i < course.Pads.Count; i++)
            {
                var p = course.Pads[i];

                if (Math.Abs(s.X - p.X) < span && Math.Abs(s.Y - p.Y) < span)
                    return false;

                // No jump may skip the top pad: every other pad is at least the summit gap from the slab's edge, so the step from it onto the
                // summit is no easier than the top pad's own (and a pad lower than that is out of reach anyway).
                if (i < course.Pads.Count - 1 && SquareEdgeGap(p.X, p.Y, padHalf, s.X, s.Y, s.Half) < gap - 1e-3f)
                    return false;
            }

            return true;
        }

        /// <summary>The centre and the four corners and four edge midpoints of the summit's square.</summary>
        private static IEnumerable<(float X, float Y)> SummitSamples(Summit s)
        {
            for (var ix = -1; ix <= 1; ix++)
                for (var iy = -1; iy <= 1; iy++)
                    yield return (s.X + ix * s.Half, s.Y + iy * s.Half);
        }

        /// <summary>Centre distance along <paramref name="dir"/> at which the summit square is exactly <paramref name="gap"/> from a pad's edge (bisection; the gap is monotone).</summary>
        private static float CentreDistanceForGap(Vector2 dir, float gap, float summitHalf, float padHalf)
        {
            float lo = 0f, hi = gap + 2 * (summitHalf + padHalf) + 1f;

            for (var i = 0; i < 40; i++)
            {
                var mid = (lo + hi) * 0.5f;

                if (SquareEdgeGap(0f, 0f, padHalf, dir.X * mid, dir.Y * mid, summitHalf) < gap)
                    lo = mid;
                else
                    hi = mid;
            }

            return hi;
        }

        /// <summary>Is the point on the summit, within <paramref name="margin"/> of its edge and between Top - below and Top + above? Local coordinates. Pure.</summary>
        public static bool IsOnSummit(Summit s, float margin, float below, float above, double x, double y, float z)
        {
            var limit = (double)(s.Half + margin);
            return Math.Abs(x - s.X) <= limit && Math.Abs(y - s.Y) <= limit
                && z >= s.Top - below && z <= s.Top + above;
        }

        /// <summary>How far above a pad's top face a standing body still counts as on it. Far under the smallest rise between two pads.</summary>
        internal const float PadStandAbove = 1.0f;

        /// <summary>
        /// The index of the pad of <paramref name="course"/> (0 = the lowest) that a body STANDING at the point is on, the highest
        /// when two match, or -1. Within <paramref name="padHalf"/> plus <see cref="JumpEncounterType.TopPadXyMargin"/> (a body can
        /// stand with its origin past the edge) and from <see cref="JumpEncounterType.TopPadBelow"/> under to
        /// <see cref="PadStandAbove"/> over the top face. The caller must know the body is on the ground: at the top of a jump
        /// this says nothing. Local coordinates. Pure.
        /// </summary>
        public static int PadStoodOn(JumpLayout course, float padHalf, double x, double y, float z)
        {
            var limit = (double)(padHalf + JumpEncounterType.TopPadXyMargin);

            for (var i = course.Pads.Count - 1; i >= 0; i--)
            {
                var pad = course.Pads[i];

                if (Math.Abs(x - pad.X) <= limit && Math.Abs(y - pad.Y) <= limit
                    && z >= pad.Top - JumpEncounterType.TopPadBelow && z <= pad.Top + PadStandAbove)
                    return i;
            }

            return -1;
        }

        /// <summary>The edge-to-edge (closest-point) distance between two axis-aligned squares of the given half sides. Pure.</summary>
        internal static float SquareEdgeGap(float ax, float ay, float aHalf, float bx, float by, float bHalf)
        {
            var gx = Math.Max(0f, Math.Abs(ax - bx) - aHalf - bHalf);
            var gy = Math.Max(0f, Math.Abs(ay - by) - aHalf - bHalf);
            return MathF.Sqrt(gx * gx + gy * gy);
        }
    }
}
