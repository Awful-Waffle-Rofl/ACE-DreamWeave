using System;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Text;

using ACE.Server.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.ThreadDungeons
{
    /// <summary>
    /// The Thread Jump encounter's layouts must not change when JumpCourse learned to scale its pads for Test Your Might. The expected strings below
    /// were captured by running the SAME generator calls on origin/master's JumpCourse (before PadScale existed), printing every float with the
    /// round-trip "R" format, so equality here is byte-for-byte on the pad geometry, rise and gap, and the goal. They are literal values, not a
    /// comparison of the new code with itself.
    /// </summary>
    [TestClass]
    public class JumpCourseThreadGoldenTests
    {
        private static readonly Func<float, float, float?> Flat = (x, y) => 40f;
        private static readonly Func<float, float, float?> Hill = (x, y) => 40f + 0.02f * (x - 96f) + (float)Math.Sin(y * 0.3) * 0.5f;
        private static readonly Func<float, float, bool> Allowed = (x, y) => JumpEncounterType.Allowed(0xAAB3, x, y, null, 0, 0);

        private static readonly (string Ground, int Seed, string Expected)[] Golden =
        {
            ("flat", 1, "96.71826,101.29562,41.974907,42.37491,2.3749073,0;101.09818,102.69807,44.30328,44.70328,2.3283741,2.3799188;101.68127,99.01685,47.20377,47.60377,2.9004903,1.6812118;102.16706,94.89453,49.855442,50.255444,2.6516707,2.1223183;102.87784,91.26095,51.971478,52.37148,2.1160362,1.6335824;99.11274,90.66193,54.43608,54.836082,2.464603,1.7650965;98.021805,86.90357,57.079765,57.479767,2.6436849,1.758357;93.48088,85.57733,60.05317,60.45317,2.973403,2.5409265;goal=93.48088,85.57733,60.50317"),
            ("flat", 7, "100.07023,91.733604,41.65226,42.05226,2.0522616,0;101.4451,87.21935,43.694683,44.094685,2.042424,2.514254;96.8246,86.24196,46.260094,46.660095,2.5654087,2.6205025;93.83133,90.22408,48.646076,49.046078,2.385982,2.2170696;90.958145,94.64964,51.417446,51.817448,2.7713687,2.5779407;91.44577,98.3177,53.581486,53.981487,2.1640382,1.6680595;86.95466,100.111496,55.70547,56.105473,2.1239846,2.491109;85.23206,96.392456,57.791733,58.191734,2.0862622,1.7190378;goal=85.23206,96.392456,58.241734"),
            ("flat", 42, "98.70949,99.313484,42.122765,42.522766,2.5227642,0;102.60338,98.22728,44.84717,45.247173,2.7244084,1.893889;106.36385,97.35897,47.60842,48.008423,2.7612505,1.7604768;105.96675,92.80124,50.424603,50.824604,2.816182,2.5577283;101.10743,91.53794,53.11719,53.517193,2.6925898,2.8593192;97.327866,90.32041,55.158703,55.558704,2.0415099,1.7795677;92.953125,91.95645,57.979767,58.37977,2.8210652,2.3747404;88.89336,89.69057,60.128887,60.52889,2.1491191,2.0768604;goal=88.89336,89.69057,60.578888"),
            ("flat", 1234, "99.85271,93.04626,42.546738,42.94674,2.9467375,0;101.68469,88.12309,45.35473,45.75473,2.807992,2.9231672;96.7816,86.83446,47.860085,48.260086,2.5053575,2.9030929;92.92922,86.16429,50.266605,50.666607,2.4065192,1.8523753;91.12978,89.73004,52.361668,52.76167,2.0950608,1.5657481;88.08177,92.95619,54.481102,54.881104,2.1194332,1.6130008;91.518364,95.575005,57.02378,57.423782,2.5426805,1.5642011;94.4285,91.7493,59.74934,60.14934,2.7255578,2.0399876;goal=94.4285,91.7493,60.19934"),
            ("flat", 3, "93.95381,90.01361,41.79849,42.19849,2.19849,0;93.50599,86.242744,44.048687,44.44869,2.2501972,1.7708673;97.52904,85.72549,46.428646,46.828648,2.3799577,2.0230498;102.25162,88.5318,48.944088,49.34409,2.5154421,2.8394666;102.073135,92.855965,51.779488,52.17949,2.8353977,2.324166;100.10345,97.08917,54.21617,54.616173,2.4366853,2.233209;100.362495,101.34548,56.65608,57.05608,2.4399061,2.2563097;98.66693,105.9834,58.726906,59.126907,2.0708282,2.637917;goal=98.66693,105.9834,59.176907"),
            ("flat", 11, "100.849266,97.40653,42.50603,42.906033,2.9060335,0;103.82294,93.94322,45.340683,45.740685,2.8346508,1.757641;102.09714,89.420456,48.24078,48.64078,2.900097,2.5227628;97.93263,86.01494,50.5051,50.9051,2.2643206,2.5808034;94.1917,89.73068,52.726555,53.126556,2.2214558,2.4443004;89.65964,90.51114,55.40299,55.80299,2.676432,2.5320694;89.21443,94.86776,58.183315,58.583317,2.7803273,2.3566184;91.36272,98.92574,60.581684,60.981686,2.398368,2.0633218;goal=91.36272,98.92574,61.031685"),
            ("flat", 99, "100.53128,90.91003,42.28901,42.68901,2.6890113,0;104.12079,93.1793,44.55265,44.952652,2.2636402,1.6121515;101.28541,96.90698,47.410587,47.81059,2.8579357,1.9190489;98.714836,100.88943,49.76774,50.16774,2.3571494,2.0629206;93.81198,103.450806,51.90412,52.304123,2.136385,2.956637;89.38518,102.08929,54.30663,54.70663,2.4025075,2.4268007;89.83746,97.37172,57.04235,57.442352,2.735721,2.717564;90.58878,93.710556,59.512886,59.912888,2.4705355,1.6611668;goal=90.58878,93.710556,59.962887"),
            ("hill", 3, "93.81296,89.60151,42.178955,42.578957,2.19849,0;93.305756,85.33064,44.429153,44.829155,2.2501972,2.2708673;97.828804,84.7491,46.809113,47.209114,2.3799577,2.5230498;102.9927,87.81766,49.324554,49.724556,2.5154421,3.3394666;102.79358,92.64182,52.15995,52.55995,2.8353977,2.824166;100.59462,97.36778,54.596634,54.996635,2.4366853,2.733209;100.884094,102.12409,57.03654,57.436543,2.4399061,2.7563097;99.00574,107.26201,59.10737,59.50737,2.0708282,3.137917;94.85702,107.9859,61.90297,62.30297,2.7956023,2.1487231;90.64707,105.35587,64.687294,65.087296,2.7843237,2.297996;goal=90.64707,105.35587,65.1373"),
            ("hill", 11, "101.07195,97.47112,42.110367,42.51037,2.9060335,0;104.373245,93.62624,44.94502,45.34502,2.8346508,2.257641;108.28575,97.24817,47.274986,47.674988,2.3299665,2.5076501;106.03632,102.55191,50.05299,50.45299,2.778005,3.3131447;102.3281,106.49493,52.556297,52.9563,2.5033078,2.5871499;98.01631,104.13032,54.759586,55.159588,2.203289,2.3403692;93.15479,101.04609,57.24139,57.64139,2.4818048,3.0600405;89.59953,105.546104,59.462845,59.862846,2.2214558,2.9443004;85.43798,102.78704,62.044304,62.444305,2.5814607,2.2909594;88.25203,97.83421,64.486465,64.88647,2.4421601,3.0629864;goal=88.25203,97.83421,64.93647"),
            ("hill", 99, "100.85309,90.548546,42.728134,43.128136,2.6890113,0;104.89154,93.10164,44.991776,45.391777,2.2636402,2.1121514;101.74861,97.23366,47.849712,48.249714,2.8579357,2.419049;98.897285,101.651054,50.206863,50.606865,2.3571494,2.5629206;93.53485,104.45253,52.343246,52.743248,2.136385,3.456637;88.60805,102.93723,54.745754,55.145756,2.4025075,2.9268007;89.10827,97.719666,57.481476,57.881477,2.735721,3.217564;89.9622,93.5585,59.95201,60.352013,2.4705355,2.161167;86.42465,90.15745,61.988987,62.38899,2.0369756,2.0801408;83.49922,93.94421,64.80749,65.20749,2.8185022,2.0121984;goal=83.49922,93.94421,65.25749")
        };

        private static string R(float v) => v.ToString("R", CultureInfo.InvariantCulture);

        private static string Describe(JumpLayout layout)
        {
            var sb = new StringBuilder();

            foreach (var p in layout.Pads)
                sb.Append(R(p.X)).Append(',').Append(R(p.Y)).Append(',').Append(R(p.Bottom)).Append(',').Append(R(p.Top)).Append(',').Append(R(p.Rise)).Append(',').Append(R(p.Gap)).Append(';');

            return sb.Append("goal=").Append(R(layout.Goal.X)).Append(',').Append(R(layout.Goal.Y)).Append(',').Append(R(layout.Goal.Z)).ToString();
        }

        [TestMethod]
        public void ThreadEncounterConfigs_GenerateTheLayoutsOriginMasterGenerated()
        {
            foreach (var (ground, seed, expected) in Golden)
            {
                var config = ground == "hill" ? new JumpConfig { Platforms = 10, GapMin = 2f, GapMax = 3.5f, Radius = 14f, PrizeRolls = 2 } : new JumpConfig();
                var layout = JumpCourse.Generate(config, new Random(seed), new Vector3(96f, 96f, 40f), ground == "hill" ? Hill : Flat, Allowed, out var why);

                Assert.IsNotNull(layout, $"{ground} seed {seed}: {why}");
                Assert.AreEqual(expected, Describe(layout), $"{ground} seed {seed}: the Thread encounter's layout changed");
            }

            Assert.AreEqual(10, Golden.Length);
        }

        [TestMethod]
        public void TheDefaultConfig_IsFullSizePads()
        {
            var config = new JumpConfig();
            Assert.AreEqual(1.0f, config.PadScale);
            Assert.AreEqual(JumpCourse.PadHalf, config.PadHalfSize);
            Assert.AreEqual(JumpCourse.PadThickness, config.PadThicknessSize);
        }

        [TestMethod]
        public void ScaledPads_UseTheScaledFootprintThicknessAndOverlapEverywhere()
        {
            foreach (var scale in new[] { 0.6f, 0.8f })
            {
                var config = new JumpConfig { PadScale = scale };
                var half = JumpCourse.PadHalf * scale;

                for (var seed = 1; seed <= 60; seed++)
                {
                    var layout = JumpCourse.Generate(config, new Random(seed), new Vector3(96f, 96f, 40f), Flat, Allowed, out var why);
                    Assert.IsNotNull(layout, why);

                    for (var i = 0; i < layout.Pads.Count; i++)
                    {
                        var p = layout.Pads[i];
                        Assert.AreEqual(JumpCourse.PadThickness * scale, p.Top - p.Bottom, 1e-4f, $"scale {scale} seed {seed} pad {i}: thickness");

                        if (i > 0)
                        {
                            var q = layout.Pads[i - 1];
                            Assert.AreEqual(p.Gap, JumpCourse.EdgeGap(p.X - q.X, p.Y - q.Y, half), 1e-3f, $"scale {scale} seed {seed} pad {i}: the recorded gap is the scaled edge-to-edge gap");
                            Assert.IsFalse(JumpCourse.InflatedOverlap(p.X, p.Y, q.X, q.Y, half), "no inflated overlap at the scaled size");
                        }
                    }
                }
            }
        }
    }
}
