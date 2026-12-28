using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.DatLoader;
using ACE.Server.Physics;
using ACE.Server.Physics.Util;
using ACE.Server.ThreadDungeons;

using Position = ACE.Entity.Position;

namespace ACE.Server.Tests.ThreadDungeons
{
    /// <summary>
    /// The Taut Jump row (Encounter Lures design 5.4) against the plain row. The proposed Taut values live here as named
    /// constants (Task 11 ships them in encounters.json): 12 platforms, designJumpSkill 400, timeSeconds 90, a gap.max the
    /// 400 skill reaches and 300 does not, and radius 12, kept at the plain row's value: growing it lowered placement, so it
    /// was not grown. The dat-free test pins that
    /// the config parses and generates 12 pads on open ground. The probe (dats, local only) counts, over every curated
    /// outdoor point of every shipped outdoor site, how many points pass FitsLandblock(radius) and how many take a course
    /// (JumpCourse.Generate over the real terrain, production's ground probe, up to LayoutAttempts layouts stopping after
    /// NoRoomStopAfter misses in a row), then reports "plain x/N, taut y/N" through Assert.Inconclusive. It never passes:
    /// it measures, it asserts nothing about the rates. Not modelled: the run's outdoor perimeter and the per-pad placement
    /// probe (both only remove points), so the rates are upper bounds on in-game placement.
    /// </summary>
    [TestClass]
    public class JumpTautPlacementProbeTests
    {
        public const float TautGapMax = 6.0f;
        public const float TautGapMin = 2.0f;
        public const float TautRadius = 12.0f;

        public static readonly string TautConfigJson =
            "{\"platforms\": 12, \"designJumpSkill\": 400, \"timeSeconds\": 90, \"radius\": " + TautRadiusText
            + ", \"gap\": {\"min\": 2.0, \"max\": 6.0}}";

        private static string TautRadiusText => TautRadius.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);

        private static readonly object initLock = new object();
        private static bool initialized;
        private static string skipReason;
        private static readonly HashSet<uint> touched = new HashSet<uint>();

        public TestContext TestContext { get; set; }

        [TestMethod]
        public void The_Taut_config_parses_and_generates_12_pads_on_open_ground()
        {
            var config = JumpEncounterType.ParseConfig(Json(TautConfigJson), out var error);
            Assert.IsNull(error);
            Assert.AreEqual(12, config.Platforms);
            Assert.AreEqual(90L, config.TimeSeconds);
            Assert.AreEqual(TautGapMax, config.GapMax);

            var made = 0;

            for (var seed = 1; seed <= 20; seed++)
            {
                var layout = JumpCourse.Generate(config, new Random(seed), new Vector3(96, 96, 40), (x, y) => 40f,
                    (x, y) => JumpEncounterType.Allowed(0x5456, x, y, null, 0, 0), out _);

                if (layout == null)
                    continue;

                made++;
                Assert.AreEqual(12, layout.Pads.Count);
            }

            TestContext.WriteLine($"Taut radius {TautRadiusText}: {made}/20 seeds generate 12 pads on flat ground");
            Assert.IsTrue(made >= 15, $"only {made}/20 seeds generated; grow the radius");
        }

        [TestMethod]
        [TestCategory("Probe")]
        [TestCategory("RequiresDatFiles")]
        public void Placement_rate_of_the_plain_row_and_the_Taut_config_over_the_shipped_outdoor_sites()
        {
            RequireDats();

            var plain = new JumpConfig();
            var taut = JumpEncounterType.ParseConfig(Json(TautConfigJson), out var error);
            Assert.IsNull(error);

            var store = ThreadDungeonStore.Load(ThreadDungeonStoreTests.FindDynamicDir());
            var sites = store.Dungeons.Values.Where(d => d.IsOutdoor).OrderBy(d => d.Id, StringComparer.Ordinal).ToList();
            var points = sites.SelectMany(s => s.Points.Where(p => p.Curated && p.Kind == "outdoor").Select(p => (Site: s.Id, Point: p))).ToList();
            Assert.IsTrue(points.Count > 0, "the shipped outdoor sites have curated outdoor points");

            var lines = new List<string>();
            int plainFits = 0, plainMade = 0, tautFits = 0, tautMade = 0;

            WithClientPhysics(() =>
            {
                foreach (var group in points.GroupBy(x => x.Site))
                {
                    int sp = 0, st = 0, n = 0;

                    foreach (var (site, p) in group)
                    {
                        n++;
                        var lb = p.Cell >> 16;
                        touched.Add(lb);

                        if (JumpEncounterType.FitsLandblock(p.X, p.Y, plain.Radius))
                            plainFits++;

                        if (JumpEncounterType.FitsLandblock(p.X, p.Y, taut.Radius))
                            tautFits++;

                        if (Takes(plain, p))
                        {
                            plainMade++;
                            sp++;
                        }

                        if (Takes(taut, p))
                        {
                            tautMade++;
                            st++;
                        }
                    }

                    lines.Add($"{group.Key}: {n} points, plain {sp}, taut {st}");
                }
            });

            var n2 = points.Count;
            var summary = $"plain {plainMade}/{n2}, taut {tautMade}/{n2} (FitsLandblock: plain {plainFits}/{n2} at radius {plain.Radius:0.#}, taut {tautFits}/{n2} at radius {taut.Radius:0.#}); "
                          + $"{sites.Count} outdoor sites, Taut = platforms 12, designJumpSkill 400, timeSeconds 90, gap {{{TautGapMin}, {TautGapMax}}}, radius {TautRadiusText}";
            TestContext.WriteLine(string.Join(System.Environment.NewLine, lines));
            TestContext.WriteLine(summary);
            Assert.Inconclusive("MEASUREMENT, not a verdict: " + summary);
        }

        /// <summary>Does a course generate at this point on the real terrain, in the layouts Place would try (production's stop rule)?</summary>
        private static bool Takes(JumpConfig config, ACE.Server.ThreadDungeons.Defs.DungeonSpawnPointDef p)
        {
            if (!JumpEncounterType.FitsLandblock(p.X, p.Y, config.Radius))
                return false;

            var lb = (ushort)(p.Cell >> 16);

            Func<float, float, float?> ground = (x, y) =>
            {
                var pos = new Position(p.Cell, x, y, p.Z, 0f, 0f, 0f, 1f, 0);

                if (pos.Indoors)
                    return null;

                pos.SetLandCell();

                if (pos.LandblockId.Landblock != lb)
                    return null;

                return ThreadDungeonSpawner.ProbeOutdoorGround(pos, p.Z, ThreadDungeonSpawner.ScatterMaxDropZ, out var z) ? z : (float?)null;
            };

            var npc = new Vector3(p.X, p.Y, p.Z);
            var noRoomInARow = 0;

            for (var attempt = 0; attempt < JumpEncounterType.LayoutAttempts; attempt++)
            {
                var layout = JumpCourse.Generate(config, new Random(JumpEncounterType.LayoutSeedFor(ProbeSeed, attempt)), npc, ground,
                    (x, y) => JumpEncounterType.Allowed(lb, x, y, null, 0, 0), out _);

                if (layout != null)
                    return true;

                if (++noRoomInARow >= JumpEncounterType.NoRoomStopAfter)
                    return false;
            }

            return false;
        }

        private const int ProbeSeed = 7;

        private static System.Text.Json.JsonElement Json(string text)
        {
            using var doc = System.Text.Json.JsonDocument.Parse(text);
            return doc.RootElement.Clone();
        }

        private static void WithClientPhysics(Action body)
        {
            var engine = PhysicsEngine.Instance;
            var wasServer = engine.Server;
            engine.Server = false;

            try
            {
                body();
            }
            finally
            {
                engine.Server = wasServer;
            }
        }

        // ================= dat handling (as PinnacleArenaGeometryTests) =================

        private static CellDatDatabase ownCellDat;
        private static bool cellDatSwapped;
        private static CellDatDatabase previousCellDat;

        private static readonly System.Reflection.PropertyInfo cellDatProperty = typeof(DatManager).GetProperty(nameof(DatManager.CellDat));

        private static void RequireDats()
        {
            lock (initLock)
            {
                if (!initialized)
                {
                    initialized = true;
                    skipReason = InitializeDats();
                }
            }

            if (skipReason != null)
                Assert.Inconclusive(skipReason);

            previousCellDat = DatManager.CellDat;
            cellDatProperty.SetValue(null, ownCellDat);
            cellDatSwapped = true;
        }

        [TestCleanup]
        public void RestoreGlobalState()
        {
            if (!cellDatSwapped)
                return;

            try
            {
                WithClientPhysics(() =>
                {
                    foreach (var lb in touched)
                    {
                        ACE.Server.Physics.Common.LScape.unload_landblock(lb << 16 | 0xFFFF, 0);
                        AdjustCell.TryRemove(lb, 0);
                    }

                    touched.Clear();
                });
            }
            finally
            {
                cellDatProperty.SetValue(null, previousCellDat);
                previousCellDat = null;
                cellDatSwapped = false;
            }
        }

        private static string InitializeDats()
        {
            if (PhysicsEngine.Instance == null)
            {
                var engine = new PhysicsEngine(new ACE.Server.Physics.Common.ObjectMaint(), new ACE.Server.Physics.Common.SmartBox());
                engine.Server = true;
            }

            var candidates = new List<string>();

            var fromEnv = System.Environment.GetEnvironmentVariable("ACE_DAT_PATH");
            if (!string.IsNullOrWhiteSpace(fromEnv))
                candidates.Add(fromEnv);

            candidates.Add(@"C:\ACE\Dats\");
            candidates.Add(@"C:\Turbine\Asheron's Call\");

            var datDir = candidates.FirstOrDefault(c => File.Exists(Path.Combine(c, "client_portal.dat")) && File.Exists(Path.Combine(c, "client_cell_1.dat")));

            if (datDir == null)
                return $"Skipped: client_portal.dat + client_cell_1.dat not found in any of [{string.Join(", ", candidates)}]. Set ACE_DAT_PATH to a directory containing the client .dat files.";

            try
            {
                System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);

                if (DatManager.PortalDat == null)
                    DatManager.Initialize(datDir, true, false);

                ownCellDat = new CellDatDatabase(Path.Combine(datDir, "client_cell_1.dat"), true);
            }
            catch (Exception ex)
            {
                return $"Skipped: loading the dats from {datDir} failed: {ex.Message}";
            }

            if (DatManager.PortalDat == null || ownCellDat == null)
                return $"Skipped: {datDir} did not produce both a PortalDat and a CellDat.";

            return null;
        }
    }
}
