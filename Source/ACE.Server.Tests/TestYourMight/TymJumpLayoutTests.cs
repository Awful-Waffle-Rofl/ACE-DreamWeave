using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Server.TestYourMight;
using ACE.Server.ThreadDungeons;

namespace ACE.Server.Tests.TestYourMight
{
    [TestClass]
    public class TymJumpLayoutTests
    {
        private const float SummitHalf = 8.0f;
        private const float SummitThickness = 0.15f * 0.8f;
        private const float SummitGap = 1.0f;

        private static readonly JumpProgression Ramp = new JumpProgression(0.25f, 0.1f, 0.1f, 0.6f, 1.5f);
        private static readonly Func<float, float, bool> Bounds = (x, y) => x >= 0.5f && x <= 191.5f && y >= 0.5f && y <= 191.5f;
        private static readonly Func<float, float, float?> Flat40 = (x, y) => 40f;
        private static readonly Vector3 Anchor = new Vector3(96f, 96f, 40f);

        private static TymJumpRound Plan(int round, int seed, Summit? from, Func<float, float, float?> ground, Func<float, float, bool> bounds, out string failure, float summitGap = SummitGap, JumpProgression ramp = null)
            => TymJumpLayout.Plan(new JumpConfig(), ramp ?? Ramp, round, seed, JumpEncounterType.LayoutAttempts, Anchor, from, SummitHalf, summitGap, ground, bounds, out failure);

        [TestMethod]
        [DataRow(4f, 1, 0.8f)]
        [DataRow(5f, 1, 1f)]
        [DataRow(6.5f, 2, 0.65f)]
        [DataRow(8f, 2, 0.8f)]
        [DataRow(10f, 2, 1f)]
        [DataRow(10.1f, 3, 0.67333f)]
        [DataRow(14f, 3, 0.93333f)]
        public void Panels_TileTheSummitExactly_AndNeverStretchThePanel(float half, int perSide, float scale)
        {
            var s = new Summit(100f, 60f, 50f, 49.88f, half);
            var panels = TymJumpLayout.Panels(s);
            var panelScale = TymJumpLayout.PanelScale(half);
            var panelHalf = panelScale * 5f;

            Assert.AreEqual(perSide, TymJumpLayout.PanelsPerSide(half));
            Assert.AreEqual(scale, panelScale, 1e-4f);
            Assert.IsTrue(panelScale <= 1f, "a solid slab stretched past its own size is not solid in every land cell it reaches");
            Assert.AreEqual(perSide * perSide, panels.Count);
            Assert.AreEqual(4f * half * half, panels.Count * 4f * panelHalf * panelHalf, 1e-2f, "the panels' area is the summit's");
            Assert.AreEqual(s.X - half, panels.Min(p => p.X) - panelHalf, 1e-3f);
            Assert.AreEqual(s.X + half, panels.Max(p => p.X) + panelHalf, 1e-3f);
            Assert.AreEqual(s.Y - half, panels.Min(p => p.Y) - panelHalf, 1e-3f);
            Assert.AreEqual(s.Y + half, panels.Max(p => p.Y) + panelHalf, 1e-3f);

            for (var a = 0; a < panels.Count; a++)
                for (var b = a + 1; b < panels.Count; b++)
                    Assert.IsTrue(Math.Max(Math.Abs(panels[a].X - panels[b].X), Math.Abs(panels[a].Y - panels[b].Y)) >= 2f * panelHalf - 1e-3f, "no two panels overlap, so with the area above there is no hole");
        }

        private static TymJumpRound Round1(int seed, Func<float, float, float?> ground, out string failure) => Plan(1, seed, null, ground, Bounds, out failure);

        /// <summary>Plans rounds 1..<paramref name="rounds"/> one over the last; stops (short list) at the first round that does not fit.</summary>
        private static List<TymJumpRound> Chain(int seed, int rounds, Func<float, float, bool> bounds = null)
        {
            var list = new List<TymJumpRound>();
            Summit? from = null;

            for (var round = 1; round <= rounds; round++)
            {
                var r = Plan(round, seed + round * 7919, from, Flat40, bounds ?? Bounds, out _);

                if (r == null)
                    break;

                list.Add(r);
                from = r.Summit;
            }

            return list;
        }

        private static bool SummitOverlapsPad(Summit s, JumpPad p, float padHalf)
        {
            var span = s.Half + JumpCourse.OverlapInflation + padHalf;
            return Math.Abs(s.X - p.X) < span && Math.Abs(s.Y - p.Y) < span;
        }

        // ---- difficulty ramp ----------------------------------------------------------------------------------------------

        [TestMethod]
        public void Difficulty_Round1_IsTheConfigAtFullSize()
        {
            var d = TymJumpLayout.DifficultyFor(new JumpConfig(), Ramp, 1);
            Assert.AreEqual(1, d.Round);
            Assert.AreEqual(1.5f, d.GapMin, 1e-6f);
            Assert.AreEqual(3.0f, d.GapMax, 1e-6f);
            Assert.AreEqual(2.0f, d.RiseMin, 1e-6f);
            Assert.AreEqual(3.0f, d.RiseMax, 1e-6f);
            Assert.AreEqual(1.0f, d.PadScale, 1e-6f);
        }

        [TestMethod]
        public void Difficulty_Rounds1To6_LiteralValues()
        {
            // gap +0.25 per round, rise +0.1 (the top capped at the design jump's reach), pad scale -0.1 down to 0.6.
            var expected = new[]
            {
                (1, 1.50f, 3.00f, 2.0f, 3.0f, 1.0f),
                (2, 1.75f, 3.25f, 2.1f, 3.1f, 0.9f),
                (3, 2.00f, 3.50f, 2.2f, 3.2f, 0.8f),
                (4, 2.25f, 3.75f, 2.3f, 3.3f, 0.7f),
                (5, 2.50f, 4.00f, 2.4f, 3.4f, 0.6f),
                (6, 2.75f, 4.25f, 2.5f, 3.4f, 0.6f),
            };

            foreach (var (round, gapMin, gapMax, riseMin, riseMax, scale) in expected)
            {
                var d = TymJumpLayout.DifficultyFor(new JumpConfig(), Ramp, round);
                Assert.AreEqual(gapMin, d.GapMin, 1e-5f, $"round {round} gapMin");
                Assert.AreEqual(gapMax, d.GapMax, 1e-5f, $"round {round} gapMax");
                Assert.AreEqual(riseMin, d.RiseMin, 1e-5f, $"round {round} riseMin");
                Assert.AreEqual(riseMax, d.RiseMax, 0.011f, $"round {round} riseMax");
                Assert.AreEqual(scale, d.PadScale, 1e-5f, $"round {round} pad scale");
            }
        }

        [TestMethod]
        public void Difficulty_StrictlyIncreases_UpToTheFloorAndTheRiseCeiling()
        {
            var cfg = new JumpConfig();
            var ceiling = TymJumpLayout.RiseCeiling(cfg);
            var rounds = Enumerable.Range(1, 8).Select(n => TymJumpLayout.DifficultyFor(cfg, Ramp, n)).ToList();

            for (var i = 1; i < rounds.Count; i++)
            {
                var a = rounds[i - 1];
                var b = rounds[i];
                Assert.IsTrue(b.GapMax > a.GapMax && b.GapMin > a.GapMin, $"round {b.Round}: the gap range widens upward");
                Assert.IsTrue(b.RiseMin > a.RiseMin, $"round {b.Round}: the rise floor climbs");
                Assert.IsTrue(b.RiseMax >= a.RiseMax && b.RiseMax <= ceiling + 1e-5f, $"round {b.Round}: the rise top climbs but never past the ceiling {ceiling}");

                if (a.PadScale > Ramp.PadScaleMin + 1e-5f)
                    Assert.IsTrue(b.PadScale < a.PadScale, $"round {b.Round}: the pads shrink until the floor");
                else
                    Assert.AreEqual(Ramp.PadScaleMin, b.PadScale, 1e-6f, $"round {b.Round}: held at the floor");

                Assert.IsTrue(b.PadScale >= Ramp.PadScaleMin - 1e-6f);
            }

            Assert.IsTrue(rounds.Any(d => d.RiseMax < ceiling - 0.05f) && rounds.Any(d => Math.Abs(d.RiseMax - ceiling) < 1e-4f), "the control: the ceiling is reached inside the table, so the clamp is exercised");
            Assert.AreEqual(JumpCourse.JumpHeight(300) - JumpCourse.RiseMargin, ceiling, 0.02f, "the ceiling is the design jump less the margin");
            Assert.IsTrue(JumpCourse.IsStepReachable(ceiling, 0f, 300, 4.0f, out var why), why);
        }

        [TestMethod]
        public void Difficulty_FlatRamp_IsTheConfigEveryRound()
        {
            var flat = new JumpProgression(0f, 0f, 0f, 0.6f, 1.5f);

            foreach (var n in new[] { 1, 4, 9 })
            {
                var d = TymJumpLayout.DifficultyFor(new JumpConfig(), flat, n);
                Assert.AreEqual(1.5f, d.GapMin, 1e-6f);
                Assert.AreEqual(3.0f, d.GapMax, 1e-6f);
                Assert.AreEqual(1.0f, d.PadScale, 1e-6f);
            }
        }

        // ---- the chain of rounds ------------------------------------------------------------------------------------------

        [TestMethod]
        public void SixRounds_EveryStepIsReachableAtItsScale_AndInsideItsRoundsRanges()
        {
            var planned = 0;

            for (var seed = 1; seed <= 30; seed++)
            {
                var chain = Chain(seed * 101, 6);

                foreach (var r in chain)
                {
                    var d = r.Difficulty;
                    Assert.AreEqual(d.PadScale, r.PadScale);

                    for (var i = 0; i < r.Course.Pads.Count; i++)
                    {
                        var p = r.Course.Pads[i];
                        Assert.AreEqual(JumpCourse.PadThickness * d.PadScale, p.Top - p.Bottom, 1e-4f, $"seed {seed} round {d.Round}: the slab is scaled");
                        Assert.IsTrue(JumpCourse.IsStepReachable(p.Rise, p.Gap, 300, 4.0f, out var why), $"seed {seed} round {d.Round} pad {i}: {why}");
                        Assert.IsTrue(p.Rise >= d.RiseMin - 1e-4f && p.Rise <= d.RiseMax + 1e-4f, $"seed {seed} round {d.Round} pad {i}: rise {p.Rise} outside {d.RiseMin}..{d.RiseMax}");

                        if (i > 0)
                            Assert.IsTrue(p.Gap >= d.GapMin - 1e-4f && p.Gap <= d.GapMax + 1e-4f, $"seed {seed} round {d.Round} pad {i}: gap {p.Gap} outside {d.GapMin}..{d.GapMax}");
                    }

                    var gap = TymJumpLayout.SquareEdgeGap(r.Course.TopPad.X, r.Course.TopPad.Y, JumpCourse.PadHalf * d.PadScale, r.Summit.X, r.Summit.Y, r.Summit.Half);
                    Assert.AreEqual(SummitGap, gap, 1e-3f, $"seed {seed} round {d.Round}: the summit is one gap beyond the top pad");
                    Assert.IsTrue(JumpCourse.IsStepReachable(0f, gap, 300, 4.0f, out var whyTop), whyTop);
                }

                if (chain.Count == 6)
                    planned++;
            }

            Assert.IsTrue(planned >= 27, $"the control: nearly every seed plans all six rounds on open ground (got {planned} of 30)");
        }

        [TestMethod]
        public void RoundNPlus1_PadsAreAllInsideSummitN_LessTheMargin_AndTheFirstJumpIsReachableFromItsTop()
        {
            var checkedRounds = 0;

            for (var seed = 1; seed <= 30; seed++)
            {
                var chain = Chain(seed * 53, 6);

                for (var n = 1; n < chain.Count; n++)
                {
                    var under = chain[n - 1].Summit;
                    var next = chain[n];
                    var inner = under.Half - Ramp.SummitMargin;
                    var padHalf = JumpCourse.PadHalf * next.PadScale;

                    foreach (var p in next.Course.Pads)
                    {
                        Assert.IsTrue(Math.Abs(p.X - under.X) + padHalf <= inner + 1e-4f && Math.Abs(p.Y - under.Y) + padHalf <= inner + 1e-4f,
                            $"seed {seed} round {n + 1}: pad ({p.X},{p.Y}) leaves summit {n} less its {Ramp.SummitMargin} m margin");
                        Assert.IsTrue(p.Bottom > under.Top, $"seed {seed} round {n + 1}: a pad is not above the start summit's top");
                    }

                    var pad0 = next.Course.Pads[0];
                    var gap = TymJumpLayout.SquareEdgeGap(under.X, under.Y, under.Half, pad0.X, pad0.Y, padHalf);
                    Assert.AreEqual(0f, gap, 1e-5f, $"seed {seed} round {n + 1}: the first pad is over the summit");
                    Assert.IsTrue(JumpCourse.IsStepReachable(pad0.Top - under.Top, gap, 300, 4.0f, out var why), $"seed {seed} round {n + 1}: {why}");

                    // The slab never touches the one under it, and nothing sits under the new summit.
                    Assert.IsTrue(next.Summit.Bottom >= under.Top + 0.5f, $"seed {seed} round {n + 1}: the new slab is well above the old one");
                    Assert.AreEqual(next.Course.TopPad.Top, next.Summit.Top, $"seed {seed}: level with the top pad");
                    Assert.AreEqual(next.Summit.Top - SummitThickness, next.Summit.Bottom, 1e-4f, "thickness follows the scale");

                    foreach (var p in next.Course.Pads)
                        Assert.IsFalse(SummitOverlapsPad(next.Summit, p, padHalf), $"seed {seed} round {n + 1}: the summit sits over a pad");

                    checkedRounds++;
                }
            }

            Assert.IsTrue(checkedRounds >= 100, $"the control: the invariant was checked on many rounds (got {checkedRounds})");
        }

        [TestMethod]
        public void AllSixRounds_FitInsideTheAdminDefaultLeaveLimit_OnOpenGround()
        {
            // The tightest contest the shipped tuning allows: adminRadius 30 + zoneExtraRadius 10, less the Jump encounter's 5 m perimeter inset.
            // Measured when the summit size was chosen (200 seeds, flat ground): half sides 7 to 10 all planned six rounds every time at limits
            // 35, 50, 65 and 90, so the 8 m default has room to spare; a regression in the placement pick (nearest the centre) shows here first.
            const float limit = 30f + 10f - JumpEncounterType.PerimeterInset;
            Func<float, float, bool> inside = (x, y) => Bounds(x, y) && Math.Sqrt((x - Anchor.X) * (x - Anchor.X) + (y - Anchor.Y) * (y - Anchor.Y)) <= limit;
            var full = 0;

            for (var seed = 1; seed <= 100; seed++)
                if (Chain(seed * 31, 6, inside).Count == 6)
                    full++;

            Assert.IsTrue(full >= 95, $"{full} of 100 seeds planned all six rounds inside a {limit} m limit");
        }

        [TestMethod]
        public void NoPadButTheTopPad_IsWithinTheSummitGapOfTheNewSummit_SoNoJumpSkipsTheTopPad()
        {
            var checkedPads = 0;

            for (var seed = 1; seed <= 30; seed++)
            {
                foreach (var r in Chain(seed * 67, 6))
                {
                    var padHalf = JumpCourse.PadHalf * r.PadScale;

                    for (var i = 0; i < r.Course.Pads.Count - 1; i++)
                    {
                        var p = r.Course.Pads[i];
                        var gap = TymJumpLayout.SquareEdgeGap(p.X, p.Y, padHalf, r.Summit.X, r.Summit.Y, r.Summit.Half);
                        Assert.IsTrue(gap >= SummitGap - 1e-3f, $"seed {seed} round {r.Difficulty.Round} pad {i}: {gap} m from the summit edge, under the {SummitGap} m gap");
                        checkedPads++;
                    }
                }
            }

            Assert.IsTrue(checkedPads > 1000, $"the control: many pads were checked ({checkedPads})");
        }

        [TestMethod]
        public void Round1_SummitLevelWithTopPad_AndClearOfAllPads()
        {
            for (var seed = 1; seed <= 50; seed++)
            {
                var r = Round1(seed, Flat40, out var why);
                Assert.IsNotNull(r, $"seed {seed}: {why}");
                Assert.AreEqual(r.Course.TopPad.Top, r.Summit.Top, $"seed {seed}");
                Assert.AreEqual(r.Summit.Top - SummitThickness, r.Summit.Bottom, 1e-4f);
                Assert.AreEqual(1.0f, r.PadScale);

                foreach (var p in r.Course.Pads)
                    Assert.IsFalse(SummitOverlapsPad(r.Summit, p, JumpCourse.PadHalf), $"seed {seed}: summit inflated square meets pad at ({p.X},{p.Y})");
            }
        }

        [TestMethod]
        public void Deterministic_ForSeed()
        {
            var a = Round1(17, Flat40, out _);
            var b = Round1(17, Flat40, out _);
            Assert.IsNotNull(a);
            Assert.AreEqual(a.Course.TopPad, b.Course.TopPad);
            Assert.AreEqual(a.Summit, b.Summit);
            Assert.AreEqual(a.Seed, b.Seed);
            Assert.AreEqual(a.Difficulty, b.Difficulty);
        }

        [TestMethod]
        public void WallEverywhere_FailsWithReason()
        {
            Func<float, float, float?> wall = (x, y) => Vector2.Distance(new Vector2(x, y), new Vector2(96f, 96f)) <= 5f ? 40f : (float?)null;
            var r = Round1(3, wall, out var why);
            Assert.IsNull(r);
            Assert.IsFalse(string.IsNullOrEmpty(why));
        }

        [TestMethod]
        public void IsOnSummit_EdgeAndHeight()
        {
            var s = new Summit(100f, 100f, 60f, 58.8f, 3f);
            Assert.IsTrue(TymJumpLayout.IsOnSummit(s, 0.5f, 1.0f, 2.0f, 103.5, 100, 60f));
            Assert.IsTrue(TymJumpLayout.IsOnSummit(s, 0.5f, 1.0f, 2.0f, 100, 96.5, 60f));
            Assert.IsFalse(TymJumpLayout.IsOnSummit(s, 0.5f, 1.0f, 2.0f, 103.51, 100, 60f));
            Assert.IsFalse(TymJumpLayout.IsOnSummit(s, 0.5f, 1.0f, 2.0f, 100, 96.49, 60f));
            Assert.IsFalse(TymJumpLayout.IsOnSummit(s, 0.5f, 1.0f, 2.0f, 100, 100, 58.9f));
            Assert.IsTrue(TymJumpLayout.IsOnSummit(s, 0.5f, 1.0f, 2.0f, 100, 100, 59.0f));
        }

        private static IEnumerable<(float X, float Y)> SummitSamples(Summit s)
        {
            for (var ix = -1; ix <= 1; ix++)
                for (var iy = -1; iy <= 1; iy++)
                    yield return (s.X + ix * s.Half, s.Y + iy * s.Half);
        }

        [TestMethod]
        public void SquareEdgeGap_LiteralValues()
        {
            Assert.AreEqual(4.0f, TymJumpLayout.SquareEdgeGap(0f, 0f, 3f, 8f, 0f, 1f), 1e-5f);
            Assert.AreEqual(MathF.Sqrt(32f), TymJumpLayout.SquareEdgeGap(0f, 0f, 3f, 8f, 8f, 1f), 1e-4f);
            Assert.AreEqual(0f, TymJumpLayout.SquareEdgeGap(0f, 0f, 3f, 3f, 0f, 1f), 1e-5f);
        }

        [TestMethod]
        public void WideGaps_OnlyReachableStepsAreReturned()
        {
            // Gap ranges that run past what the jump carries (round 2: 3.75 to 6.25 m at rises of 2.6 to 3.1 m): candidates beyond the reach are refused
            // and whatever is returned is reachable, so the gate is live on every jump of a round, not only the first.
            var cfg = new JumpConfig { Platforms = 4, GapMin = 3.5f, GapMax = 6.0f, RiseMin = 2.5f, RiseMax = 3.0f };
            var from = new Summit(96f, 96f, 60f, 58.8f, SummitHalf);
            var planned = 0;
            var widest = 0f;
            var reach = JumpCourse.HorizontalReach(2.6f, 300, 4.0f) - JumpCourse.LandingMargin;

            for (var seed = 1; seed <= 200; seed++)
            {
                var r = TymJumpLayout.Plan(cfg, Ramp, 2, seed, JumpEncounterType.LayoutAttempts, Vector3.Zero, from, SummitHalf, SummitGap, Flat40, Bounds, out _);

                if (r == null)
                    continue;

                planned++;

                foreach (var p in r.Course.Pads)
                {
                    Assert.IsTrue(JumpCourse.IsStepReachable(p.Rise, p.Gap, 300, 4.0f, out var why), $"seed {seed}: {why}");
                    widest = Math.Max(widest, p.Gap);
                }
            }

            Assert.IsTrue(planned >= 20, $"only {planned} plans, the test would prove nothing");
            Assert.IsTrue(widest < 6.25f && widest <= reach + 1e-3f, $"the widest gap returned was {widest} m; the jump carries {reach} m even at the lowest rise the round asks for");
        }

        [TestMethod]
        public void Summit_StaysInsideLandblockBounds()
        {
            var planned = 0;

            for (var seed = 1; seed <= 100; seed++)
            {
                var r = TymJumpLayout.Plan(new JumpConfig(), Ramp, 1, seed, JumpEncounterType.LayoutAttempts, new Vector3(160f, 96f, 40f), null, SummitHalf, SummitGap, Flat40, Bounds, out _);

                if (r == null)
                    continue;

                planned++;

                foreach (var (x, y) in SummitSamples(r.Summit))
                    Assert.IsTrue(Bounds(x, y), $"seed {seed}: summit sample ({x},{y}) is outside the landblock");

                foreach (var p in r.Course.Pads)
                    foreach (var (x, y) in JumpCourse.FootprintSamples(p.X, p.Y))
                        Assert.IsTrue(Bounds(x, y), $"seed {seed}: pad sample ({x},{y}) is outside the landblock");
            }

            Assert.IsTrue(planned >= 20, $"only {planned} plans");
        }

        [TestMethod]
        public void Summit_NeverOnRidgeAboveItsBottom()
        {
            Func<float, float, float?> ridge = (x, y) => x > 120f ? 100f : 40f;
            var planned = 0;

            for (var seed = 1; seed <= 200; seed++)
            {
                var r = Round1(seed, ridge, out _);

                if (r == null)
                    continue;

                planned++;

                foreach (var (x, y) in SummitSamples(r.Summit))
                    Assert.IsTrue(ridge(x, y) < r.Summit.Bottom - JumpCourse.GroundClearance, $"seed {seed}: summit sample ({x},{y}) is buried in the ridge");
            }

            Assert.IsTrue(planned >= 20, $"only {planned} plans");
        }

        [TestMethod]
        public void Summit_KeepsThreeMetresOverTheTerrainUnderIt_NotJustThePanelsThickness()
        {
            var control = Round1(5, Flat40, out _);
            Assert.IsNotNull(control, "control: this seed plans on flat ground");

            // Raise the ground under that very summit, and nowhere else, to a given depth below its top.
            Func<float, Func<float, float, float?>> mound = depth => (x, y) =>
                Math.Abs(x - control.Summit.X) <= SummitHalf + 0.01f && Math.Abs(y - control.Summit.Y) <= SummitHalf + 0.01f ? control.Summit.Top - depth : 40f;

            bool SameSummit(TymJumpRound r) => r != null && r.Seed == control.Seed && r.Summit == control.Summit;

            Assert.IsTrue(SameSummit(Round1(5, mound(3.3f), out _)), "control: ground 3.3 m under the top is clear");
            Assert.IsFalse(SameSummit(Round1(5, mound(1f), out _)), "ground 1 m under the top would be out of the fall rule's reach");
            Assert.IsFalse(SameSummit(Round1(5, mound(3.2f), out _)), "the depth is the 3.2 m the thick slab used to need");
        }

        [TestMethod]
        public void SummitGap_BeyondJumpReach_IsRefused()
        {
            var r = Plan(1, 5, null, Flat40, Bounds, out var why, summitGap: 8.0f);
            Assert.IsNull(r);
            Assert.IsFalse(string.IsNullOrEmpty(why));
        }

        [TestMethod]
        public void RiseStep_PastTheJumpHeight_NeverProducesAnUnreachableStep()
        {
            // A ramp that would ask for rises far beyond the jump: the ceiling clamps it, every returned step stays reachable.
            var wild = new JumpProgression(0.25f, 2.0f, 0.1f, 0.6f, 1.5f);

            for (var seed = 1; seed <= 20; seed++)
            {
                var r = Plan(4, seed, null, Flat40, Bounds, out _, ramp: wild);

                if (r == null)
                    continue;

                foreach (var p in r.Course.Pads)
                    Assert.IsTrue(JumpCourse.IsStepReachable(p.Rise, p.Gap, 300, 4.0f, out var why), $"seed {seed}: {why}");
            }
        }
    }
}
