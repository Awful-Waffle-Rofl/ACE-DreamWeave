using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.DatLoader;
using ACE.Server.DriftTiers;
using ACE.Server.HazardMechanics;
using ACE.Server.Physics;
using ACE.Server.Physics.Util;
using ACE.Server.Tests.ThreadDungeons;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>
    /// Dat-backed proofs of the shipped Curator site hazard (Drift difficulty step 11) through the ported physics the server runs:
    /// every addPositions point (the wisps' origins) and every point of a 1 m grid over the hazard area has a cell at wisp height
    /// (groundZ + the hazard offset), and nothing above the measured ceiling. Same dat handling as HarbingerRoomGeometryTests.
    /// Skips (Inconclusive) when the dats are absent.
    /// </summary>
    [TestClass]
    public class DriftHazardGeometryTests
    {
        private const uint Landblock = 0x5954;

        private static readonly object initLock = new object();
        private static bool initialized;
        private static string skipReason;

        private static DriftTierSummonerSiteDef CuratorSite()
        {
            var tier = DriftTierStore.ParseFile("curator.json", PooledLootSourceText.ReadRaw("Content/drift-tiers/curator.json"), out var d);

            Assert.IsNotNull(tier, d);
            return tier.SummonerSites[0];
        }

        [TestMethod]
        [TestCategory("RequiresDatFiles")]
        public void Every_Warden_point_has_a_cell_at_wisp_height()
        {
            RequireDats();

            var site = CuratorSite();
            var a = site.Hazard.Area;
            var z = a.GroundZ + DriftHazardRules.HazardOffset;
            var adjust = AdjustCell.Get(Landblock, 0);

            Assert.IsFalse(adjust.GetCell(new Vector3(150f, 150f, z)).HasValue, "control: a point off the dungeon has no cell, so the check discriminates");

            for (var i = 0; i < site.AddPositions.Count; i++)
            {
                var p = site.AddPositions[i];

                Assert.IsTrue(adjust.GetCell(new Vector3(p.X, p.Y, z)).HasValue, $"addPositions[{i}] ({p.X}, {p.Y}) has a cell at z {z}");
            }
        }

        /// <summary>MEASURED 2026-12-03: every 1 m grid point of x 5..55, y -124..-76 (51 x 49 = 2499) has a cell at wisp height.</summary>
        [TestMethod]
        [TestCategory("RequiresDatFiles")]
        public void The_whole_area_is_floor_on_a_1_m_grid_at_wisp_height()
        {
            RequireDats();

            var a = CuratorSite().Hazard.Area;
            var z = a.GroundZ + DriftHazardRules.HazardOffset;
            var adjust = AdjustCell.Get(Landblock, 0);
            var missing = new List<string>();
            var total = 0;

            for (var x = a.MinX; x <= a.MaxX + 0.001f; x += 1f)
                for (var y = a.MinY; y <= a.MaxY + 0.001f; y += 1f)
                {
                    total++;

                    if (!adjust.GetCell(new Vector3(x, y, z)).HasValue)
                        missing.Add($"({x}, {y})");
                }

            Assert.AreEqual(2499, total, "the grid covers the whole rect");
            Assert.AreEqual(0, missing.Count, $"{missing.Count} grid point(s) off the floor: {string.Join(", ", missing.Take(20))}");

            // one metre outside the rect's west edge at the octagon's diagonal corner there is no floor: the rect is near the room's own edge
            Assert.IsFalse(adjust.GetCell(new Vector3(a.MinX - 5f, a.MinY - 5f, z)).HasValue, "control: the room's cut corner beyond the rect has no cell");
        }

        /// <summary>MEASURED 2026-12-03: the chamber's cell column ends at z -32.0 at every sampled point (centre, the four Wardens, the rect corners).</summary>
        [TestMethod]
        [TestCategory("RequiresDatFiles")]
        public void The_ceiling_is_where_the_area_says()
        {
            RequireDats();

            var a = CuratorSite().Hazard.Area;
            var adjust = AdjustCell.Get(Landblock, 0);

            foreach (var (x, y) in new[] { (30f, -100f), (a.MinX, a.MinY), (a.MaxX, a.MaxY), (a.MinX, a.MaxY), (a.MaxX, a.MinY) })
            {
                Assert.IsTrue(adjust.GetCell(new Vector3(x, y, a.CeilingZ.Value - 0.25f)).HasValue, $"({x}, {y}): a cell just under the ceiling");
                Assert.IsFalse(adjust.GetCell(new Vector3(x, y, a.CeilingZ.Value + 0.25f)).HasValue, $"({x}, {y}): no cell just over the ceiling");
            }

            Assert.IsTrue(a.GroundZ + a.BandAbove <= a.CeilingZ.Value, "the hit band stays under the ceiling");
        }

        // ================= dat handling (as HarbingerRoomGeometryTests) =================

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
                    ACE.Server.Physics.Common.LScape.unload_landblock(Landblock << 16 | 0xFFFF, 0);
                    AdjustCell.TryRemove((ushort)Landblock, 0);
                });
            }
            finally
            {
                cellDatProperty.SetValue(null, previousCellDat);
                previousCellDat = null;
                cellDatSwapped = false;
            }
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
