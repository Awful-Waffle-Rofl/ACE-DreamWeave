using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;

using ACE.Server.HazardMechanics;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.HazardMechanics
{
    /// <summary>
    /// scatter_bias (WispSettings.ScatterBias, WispFormations.Scatter): a soft lean of scatter spots toward the players' CURRENT
    /// positions. The default (0, or nobody to lean on) must be byte-for-byte the scatter origin/master produced, so the golden
    /// spot lists below were captured by running the UNMODIFIED origin/master WispFormations.Plan (seeds 1/7/42/43/5, three
    /// consecutive cycles on one Random, then the next draw of that Random, which pins the number of draws too). They are not
    /// computed from the new code: a test comparing new code with itself could not fail. Mutation proof (recorded in the PR): an
    /// extra rng draw in the unbiased path, or a changed draw order, fails every Golden_* test.
    /// </summary>
    [TestClass]
    public class WispScatterBiasTests
    {
        private static HazardRegion Pinnacle() => HazardRegionPresets.Pinnacle(0);

        /// <summary>The Drift Curator's chamber rect (curator.json hazard.area): x 5..55, y -124..-76.</summary>
        private static HazardRegion Curator() => HazardRegion.Rect("c", 0x5954, 0, false, 5, 55, -124, -76, HazardGroundMode.Plane, groundPlaneZ: -42, hazardPlaneZ: null,
            hazardOffset: HazardRegionPresets.PinnacleWispOffset, ceilingZ: -32, bandBelow: 0.5f, bandAbove: 9.5f);

        private static WispSettings S(string args = "") => WispSettings.From(HazardArgs.Parse(args));

        private static string F(float v) => v.ToString("R", CultureInfo.InvariantCulture);

        private static string Line(IEnumerable<Vector2> points) => string.Join(" ", points.Select(p => F(p.X) + "/" + F(p.Y)));

        // name, seed, cycle, pattern, the spots of the cycle's first step: captured from origin/master (see the class summary)
        private static readonly (string Name, int Seed, int Cycle, string Pattern, string Spots)[] GoldenCycles =
        {
            ("pinnacle-default", 1, 0, "scatter", "5.1478076/-31.366274 13.706818/-12.069159 21.17474/-21.962748 -0.63035536/-15.840296 22.139223/-15.477272 6.482985/-16.631884 1.707561/-23.446442 26.679546/-29.651558"),
            ("pinnacle-default", 1, 1, "scatter", "26.516315/-25.628933 27.662714/-8.715088 17.207048/-13.671368 15.564234/-19.262459 21.95336/-20.792059 4.9851346/-24.278263 16.0291/-29.652721 8.98624/-14.402506"),
            ("pinnacle-default", 1, 2, "scatter", "10.889608/-30.065819 0.13668633/-28.327929 16.910343/-25.650324 26.608854/-28.169403 11.169535/-11.990683 32.547375/-31.021767 -2.1417878/-20.889305 9.5205/-23.30325"),
            ("pinnacle-default", 7, 0, "scatter", "10.422241/-9.159332 9.764185/-14.85585 28.46781/-9.635103 12.836803/-31.350075 29.972605/-22.861212 24.682463/-18.090067 2.2575397/-20.641045 -0.20804644/-29.810085"),
            ("pinnacle-default", 7, 1, "scatter", "27.890501/-30.176308 29.856829/-15.30641 23.573418/-18.047394 4.15449/-9.090004 23.119612/-7.9095516 21.518164/-24.73425 13.96756/-30.951763 -1.3231399/-30.166122"),
            ("pinnacle-default", 7, 2, "scatter", "27.554823/-26.401272 17.868412/-15.521086 1.1241851/-32.08114 12.703821/-31.407335 7.5463367/-23.3433 14.815689/-8.386028 18.529642/-28.81889 9.90444/-15.738342"),
            ("curator-n12", 42, 0, "scatter", "38.405323/-117.23645 11.275915/-98.90732 13.421711/-111.39555 41.22042/-99.37971 13.682559/-87.45998 30.280178/-108.62881 24.048481/-111.508255 7.207357/-89.86458 12.388063/-80.501785 20.409985/-96.00831 31.7861/-85.35114 42.417946/-105.54047"),
            ("curator-n12", 42, 1, "scatter", "7.5504503/-86.48114 36.32282/-118.471535 17.498041/-86.92344 19.480335/-92.88899 12.182323/-121.86408 35.227966/-99.23616 7.5397344/-103.822426 40.329117/-93.83375 23.258078/-111.16296 26.958975/-99.35218 50.67571/-79.40941 28.059689/-105.98402"),
            ("curator-n12", 42, 2, "scatter", "35.830303/-121.8667 23.638363/-117.18976 26.847534/-85.97026 31.61828/-104.76645 19.868626/-80.4516 34.336945/-88.71495 52.883934/-108.02396 40.535/-116.20659 10.157143/-102.29673 12.427456/-117.534706 15.783021/-95.600204 43.31115/-91.74193"),
            ("curator-n12", 43, 0, "scatter", "14.526588/-103.15236 46.225315/-88.662056 35.996/-117.448456 19.868393/-117.75992 14.65273/-83.656555 9.047073/-81.53126 51.89051/-92.54473 31.517052/-104.91857 50.709385/-115.208626 50.195606/-108.1234 26.198713/-89.84453 37.868916/-93.928085"),
            ("curator-n12", 43, 1, "scatter", "37.470722/-91.09822 40.348694/-106.096596 30.802744/-92.20492 41.06329/-117.30383 22.382727/-80.579315 25.289303/-119.25537 48.5202/-112.08519 45.23945/-85.935905 13.760415/-87.039604 46.100975/-103.03522 8.41171/-114.808075 14.155509/-102.18673"),
            ("curator-n12", 43, 2, "scatter", "16.767553/-111.88689 52.417213/-101.52543 27.417343/-82.338715 38.813198/-118.25852 28.812653/-111.90857 15.823793/-86.89265 50.470825/-107.666695 12.020458/-91.63109 8.58823/-117.49743 8.563466/-105.436165 52.386604/-81.125854 44.99392/-79.03142"),
            ("curator-mixed-n6", 5, 0, "scatter", "19.22092/-111.37779 36.26879/-101.75383 51.41869/-116.9771 52.529995/-95.385605 23.544346/-120.64411 8.539412/-100.863495"),
            ("curator-mixed-n6", 5, 1, "scatter", "45.626656/-111.97042 29.06303/-120.412704 46.846363/-86.59098 14.498528/-88.374435 51.39402/-118.82042 20.389585/-118.53295"),
            ("curator-mixed-n6", 5, 2, "scatter", "44.42493/-114.428734 44.82353/-107.506775 46.963573/-97.92266 31.776913/-93.505905 30.33013/-114.589035 18.181728/-102.52042"),
        };

        // name, seed, the first Next() of the Random after the three cycles: captured from origin/master
        private static readonly (string Name, int Seed, int Next)[] GoldenNext =
        {
            ("pinnacle-default", 1, 794882901),
            ("pinnacle-default", 7, 1041994510),
            ("curator-n12", 42, 1535342240),
            ("curator-n12", 43, 250692935),
            ("curator-mixed-n6", 5, 1038540372),
        };

        private static readonly (string Name, Func<HazardRegion> Region, string Args, string Pattern, int Seed)[] GoldenCases =
        {
            ("pinnacle-default", Pinnacle, "", "scatter", 1),
            ("pinnacle-default", Pinnacle, "", "scatter", 7),
            ("curator-n12", Curator, "n=12 cycles=3", "scatter", 42),
            ("curator-n12", Curator, "n=12 cycles=3", "scatter", 43),
            ("curator-mixed-n6", Curator, "n=6 mixed_pool=scatter", "mixed", 5),
        };

        /// <summary>Plans the three cycles of every golden case with <paramref name="extraArgs"/> appended and <paramref name="attractors"/> handed in; the actual lines and next draws.</summary>
        private static (List<(string Name, int Seed, int Cycle, string Pattern, string Spots)> Cycles, List<(string Name, int Seed, int Next)> Next) Replay(string extraArgs, IReadOnlyList<Vector2> attractors)
        {
            var cycles = new List<(string, int, int, string, string)>();
            var next = new List<(string, int, int)>();

            foreach (var c in GoldenCases)
            {
                var region = c.Region();
                var s = S((c.Args + " " + extraArgs).Trim());
                var rng = new Random(c.Seed);

                for (var k = 0; k < 3; k++)
                {
                    var plan = WispFormations.Plan(region, s, c.Pattern, rng, attractors);
                    cycles.Add((c.Name, c.Seed, k, plan.Pattern, Line(plan.Steps[0].Points)));
                }

                next.Add((c.Name, c.Seed, rng.Next()));
            }

            return (cycles, next);
        }

        private static void AssertGolden(string extraArgs, IReadOnlyList<Vector2> attractors, string label)
        {
            var (cycles, next) = Replay(extraArgs, attractors);

            Assert.AreEqual(GoldenCycles.Length, cycles.Count, label);

            for (var i = 0; i < GoldenCycles.Length; i++)
            {
                var g = GoldenCycles[i];
                Assert.AreEqual(g.Spots, cycles[i].Spots, $"{label}: {g.Name} seed {g.Seed} cycle {g.Cycle}");
                Assert.AreEqual(g.Pattern, cycles[i].Pattern, $"{label}: {g.Name} seed {g.Seed} cycle {g.Cycle} pattern");
            }

            for (var i = 0; i < GoldenNext.Length; i++)
                Assert.AreEqual(GoldenNext[i].Next, next[i].Next, $"{label}: {GoldenNext[i].Name} seed {GoldenNext[i].Seed} draws left the Random in a different state");
        }

        private static readonly Vector2[] SomePlayers = { new Vector2(10f, -100f), new Vector2(40f, -90f) };

        [TestMethod]
        public void Golden_the_default_scatter_is_byte_for_byte_origin_masters()
            => AssertGolden("", null, "no scatter_bias, no attractors");

        [TestMethod]
        public void Golden_bias_zero_ignores_the_attractors_it_is_handed()
        {
            AssertGolden("scatter_bias=0", SomePlayers, "scatter_bias=0 with players");
            AssertGolden("", SomePlayers, "default bias with players");
        }

        [TestMethod]
        public void Golden_a_bias_with_nobody_in_the_region_is_the_unbiased_scatter()
        {
            AssertGolden("scatter_bias=0.5", null, "scatter_bias=0.5, attractors null");
            AssertGolden("scatter_bias=0.5", new List<Vector2>(), "scatter_bias=0.5, attractors empty");
            AssertGolden("scatter_bias=1", Array.Empty<Vector2>(), "scatter_bias=1, attractors empty");
        }

        [TestMethod]
        public void Control_the_golden_is_not_vacuous_a_real_bias_with_players_changes_the_spots()
        {
            var (cycles, _) = Replay("scatter_bias=0.5", SomePlayers);
            var different = Enumerable.Range(0, GoldenCycles.Length).Count(i => GoldenCycles[i].Spots != cycles[i].Spots);

            Assert.IsTrue(different >= GoldenCycles.Length - 1, $"{different} of {GoldenCycles.Length} cycles changed");
        }

        // ---- the key ---------------------------------------------------------------------------------------------

        [TestMethod]
        public void The_key_defaults_to_off_clamps_to_0_1_and_a_non_number_is_refused()
        {
            Assert.AreEqual(0.0, S().ScatterBias);
            Assert.AreEqual(0.5, S("scatter_bias=0.5").ScatterBias);
            Assert.AreEqual(1.0, S("scatter_bias=7").ScatterBias);
            Assert.AreEqual(0.0, S("scatter_bias=-2").ScatterBias);

            Assert.IsNull(WispRules.Validate(Curator(), HazardArgs.Parse("n=12 scatter_bias=0.5"), "scatter"));
            StringAssert.Contains(WispRules.Validate(Curator(), HazardArgs.Parse("scatter_bias=lots"), "scatter"), "scatter_bias");
        }

        // ---- what a bias does -------------------------------------------------------------------------------------

        private static IEnumerable<WispFormation> Formations(HazardRegion region, WispSettings s, IReadOnlyList<Vector2> attractors, int seeds)
        {
            for (var seed = 0; seed < seeds; seed++)
                yield return WispFormations.Plan(region, s, "scatter", new Random(seed), attractors).Steps[0];
        }

        [TestMethod]
        public void A_biased_scatter_keeps_every_rule_of_the_unbiased_one()
        {
            // players at awkward places: in a corner, on the wall line, one OUTSIDE the region (a stale position), two stacked
            var players = new[] { new Vector2(5.2f, -123.7f), new Vector2(55f, -100f), new Vector2(80f, -100f), new Vector2(30f, -100f), new Vector2(30.5f, -100.5f) };

            foreach (var (region, args) in new[] { (Curator(), "n=12 scatter_bias=0.5"), (Curator(), "n=12 scatter_bias=1"), (Pinnacle(), "n=8 scatter_bias=0.7") })
            {
                var s = S(args);
                var limit = WispRules.ScatterLimit(region, s);

                foreach (var f in Formations(region, s, players, 300))
                {
                    Assert.IsTrue(f.Points.Count <= Math.Min(s.Count, limit), "never more than n or the scatter_cover limit");

                    foreach (var p in f.Points)
                    {
                        Assert.IsTrue(region.IsPlaceable(p.X, p.Y), $"({p.X},{p.Y}) is inside the region");
                        Assert.IsTrue(region.DistanceToEdge(p.X, p.Y) >= s.EdgeInset - 1e-3f, $"({p.X},{p.Y}) is inside edge_inset");
                    }

                    for (var i = 0; i < f.Points.Count; i++)
                        for (var j = i + 1; j < f.Points.Count; j++)
                            Assert.IsTrue(Vector2.Distance(f.Points[i], f.Points[j]) >= s.MinSpacing - 1e-3f, $"{args}: two pillars closer than MinSpacing {s.MinSpacing}");
                }
            }
        }

        [TestMethod]
        public void A_moderate_bias_with_n12_still_places_every_wisp_and_leans_toward_the_players()
        {
            var region = Curator();
            var players = new[] { new Vector2(12f, -118f), new Vector2(48f, -118f), new Vector2(30f, -90f), new Vector2(10f, -82f) };
            var plain = S("n=12");
            var leaning = S("n=12 scatter_bias=0.5");
            var radius = WispFormations.LeanRadius(leaning);

            Assert.AreEqual(radius, leaning.MinSpacing, 1e-6f);

            double Near(WispSettings s)
            {
                var spots = Formations(region, s, players, 200).SelectMany(f => f.Points).ToList();
                return spots.Count(p => players.Any(q => Vector2.Distance(p, q) <= radius + 0.5f)) / (double)spots.Count;
            }

            var full = Formations(region, leaning, players, 200).Count(f => f.Points.Count == 12);
            var nearPlain = Near(plain);
            var nearLean = Near(leaning);

            Assert.IsTrue(full >= 195, $"bias 0.5 placed all 12 in {full}/200 cycles");
            Assert.IsTrue(nearLean > nearPlain + 0.25, $"fraction of spots within a MinSpacing of a player: bias {nearLean:0.00} vs none {nearPlain:0.00}");
            Assert.IsTrue(nearLean < 0.85, $"a soft lean, not a swarm: {nearLean:0.00}");

            // the room is still covered: every quarter of the area gets spots
            var all = Formations(region, leaning, players, 200).SelectMany(f => f.Points).ToList();
            Assert.IsTrue(all.Any(p => p.X < 20) && all.Any(p => p.X > 40) && all.Any(p => p.Y < -110) && all.Any(p => p.Y > -90));
        }

        [TestMethod]
        public void A_biased_plan_is_reproducible_per_seed()
        {
            var s = S("n=12 scatter_bias=0.5");
            var a = WispFormations.Plan(Curator(), s, "scatter", new Random(3), SomePlayers).Steps[0].Points;
            var b = WispFormations.Plan(Curator(), s, "scatter", new Random(3), SomePlayers).Steps[0].Points;

            CollectionAssert.AreEqual(a.ToArray(), b.ToArray());
        }

        // ---- the director: per cycle, current positions, no memory, no cost when off ---------------------------------

        /// <summary>A director over a fake port whose players come from <paramref name="players"/>; Reads counts how often the director asked for them.</summary>
        private static (WispDirector<WispDirectorTests.FakeHandle> Director, WispDirectorTests.FakePort Port, int[] Reads) Director(string args, Func<double, IReadOnlyList<(Vector3 Position, uint Id)>> players)
        {
            var (director, port, _) = WispDirectorTests.Setup(args, "scatter", squad: 6);
            var reads = new int[1];

            port.Open = _ => true;
            port.Candidates = now => { reads[0]++; return players(now); };
            return (director, port, reads);
        }

        [TestMethod]
        public void The_director_leans_on_where_the_players_are_in_each_cycle_and_remembers_nothing()
        {
            // cycles of 1.5 + 1 + 1 + 1 ... a player stands at A for the first cycle and at B for the rest
            var a = new Vector3(2f, -30f, -51f);
            var b = new Vector3(30f, -10f, -51f);
            var (director, port, reads) = Director("n=6 cycles=3 move=1 hold=1.5 burst=1 rest=0.5 scatter_bias=1", now => new[] { (now < 4.0 ? a : b, 7u) });
            var radius = WispFormations.LeanRadius(S("n=6 scatter_bias=1"));

            WispDirectorTests.Run(director, port, 0.1);

            Assert.IsTrue(port.Moves.Count >= 3, "three cycles glided");

            // every move is one whole-crew leg to that cycle's spots; with bias 1 and ONE player all of them lie within radius of the player at the cycle's start
            Assert.IsTrue(port.Moves[0].Group.All(g => Vector2.Distance(new Vector2(g.End.X, g.End.Y), new Vector2(a.X, a.Y)) <= radius + 1e-3f), "cycle 1 leans on A");

            var late = port.Moves.Where(m => m.At >= 4.0).ToList();
            Assert.IsTrue(late.Count > 0);
            Assert.IsTrue(late.All(m => m.Group.All(g => Vector2.Distance(new Vector2(g.End.X, g.End.Y), new Vector2(b.X, b.Y)) <= radius + 1e-3f)), "later cycles lean on B, with no trace of A");
            Assert.AreEqual(3, reads[0], "the players are read once per cycle, not per tick");
        }

        [TestMethod]
        public void A_bias_of_zero_never_even_asks_for_the_players()
        {
            var (director, port, reads) = Director("n=6 cycles=3 move=1 hold=1.5 burst=1 rest=0.5", now => new[] { (new Vector3(2f, -30f, -51f), 7u) });

            WispDirectorTests.Run(director, port, 0.1);

            Assert.AreEqual(0, reads[0]);
            Assert.IsTrue(port.Moves.Count >= 3);
        }
    }
}
