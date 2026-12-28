using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

using ACE.DatLoader;
using ACE.Server.DriftTiers;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldEvents;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>
    /// The Summoning defense's portal placement against the REAL valley terrain (client_cell_1.dat): from the reward
    /// Tulmada's spot (0x72C9001D 95.9, 98.9), the shipped portals (60/180/300 degrees, 50 m, search 40-60 m) each resolve to
    /// walkable, dry, obstacle-free ground. Uses the runner's own predicate (DriftDefenseRunner.PortalSpotOk) and logs the
    /// resolved spots. RequiresDatFiles: Inconclusive without ACE_DAT_PATH; the cell dat is swapped into DatManager for the
    /// test and restored after, as WorldEventGroundProbeDatTests does.
    /// </summary>
    [TestClass]
    public class DriftDefensePortalDatTests
    {
        public TestContext TestContext { get; set; }

        private static readonly PropertyInfo cellDatProperty = typeof(DatManager).GetProperty(nameof(DatManager.CellDat));

        [TestMethod]
        [TestCategory("RequiresDatFiles")]
        public void SummoningPortals_ResolveToWalkableGround()
        {
            var datDir = new[] { Environment.GetEnvironmentVariable("ACE_DAT_PATH"), @"C:\ACE\Dats\", @"C:\Turbine\Asheron's Call\" }
                .Where(d => !string.IsNullOrWhiteSpace(d))
                .FirstOrDefault(d => File.Exists(Path.Combine(d, "client_portal.dat")) && File.Exists(Path.Combine(d, "client_cell_1.dat")));

            if (datDir == null)
                Assert.Inconclusive("client_portal.dat + client_cell_1.dat not found. Set ACE_DAT_PATH.");

            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);

            if (DatManager.PortalDat == null)
                DatManager.Initialize(datDir, true, false);

            var previous = DatManager.CellDat;
            var cell = new CellDatDatabase(Path.Combine(datDir, "client_cell_1.dat"), true);
            cellDatProperty.SetValue(null, cell);

            try
            {
                var tier = DriftTierStore.ParseFile("summoning.json", PooledLootSourceText.ReadRaw("Content/drift-tiers/summoning.json"), out var d);
                Assert.IsNotNull(tier, d);

                var def = tier.DefenseDef;
                var landscape = new WorldEventDatLandscape();
                var (ax, ay) = DriftDefenseRules.Global(0x72C9001D, 95.9f, 98.9f);
                var lines = new List<string> { $"anchor terrain z {landscape.TerrainZ(ax, ay):0.00}" };

                Assert.IsTrue(landscape.TerrainZ(ax, ay).HasValue, "the dat reads the valley");

                foreach (var p in def.Portals)
                {
                    var spot = DriftDefenseRules.ResolvePortalSpot(ax, ay, p.BearingDegrees, p.Distance, def.PortalSearchMin, def.PortalSearchMax,
                        (x, y) => DriftDefenseRunner.PortalSpotOk(landscape, x, y));

                    var localX = spot.GlobalX - 0x72 * 192.0;
                    var localY = spot.GlobalY - 0xC9 * 192.0;
                    lines.Add($"bearing {p.BearingDegrees:0}: {spot.Distance:0} m, 0x72C9 local ({localX:0.0}, {localY:0.0}) z {landscape.TerrainZ(spot.GlobalX, spot.GlobalY):0.00} walkable {spot.Walkable}");

                    Assert.IsTrue(spot.Walkable, $"bearing {p.BearingDegrees}: no walkable spot in {def.PortalSearchMin}-{def.PortalSearchMax} m\n" + string.Join("\n", lines));
                    Assert.IsTrue(localX >= 0 && localX < 192 && localY >= 0 && localY < 192, "every Summoning portal stands in 0x72C9");
                }

                TestContext.WriteLine(string.Join("\n", lines));
                Console.WriteLine(string.Join("\n", lines));
            }
            finally
            {
                cellDatProperty.SetValue(null, previous);
            }
        }
    }
}
