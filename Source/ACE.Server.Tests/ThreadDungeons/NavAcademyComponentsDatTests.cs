using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using ACE.DatLoader;
using ACE.Server.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.ThreadDungeons
{
    /// <summary>
    /// The Training Academy dungeon (landblock 0x7202) against the REAL cell dat: the nav planner's dungeon components
    /// must separate the Training Master's hall from the blacksmith and foreman rooms, which only the Central
    /// Courtyard portal (wcid 31061) joins. Env-gated on ACE_DAT_PATH (or the usual Windows folders), so it is tagged
    /// Probe: CI has no dats and must not count it as a new silent skip.
    /// </summary>
    [TestClass]
    public class NavAcademyComponentsDatTests
    {
        private const ushort Landblock = 0x7202;

        private const uint MasterHall = 0x7202023A;
        private const uint Blacksmith = 0x720201F6;
        private const uint Foreman = 0x720201F4;
        private const uint CourtyardPortal = 0x72020273;
        private const uint Linkspot = 0x7202021E;

        private static readonly object InitLock = new object();
        private static bool initialized;
        private static string skipReason;
        private static CellDatDatabase ownCellDat;

        [TestMethod]
        [TestCategory("Probe")]
        public void The_academy_hall_and_the_blacksmith_room_are_different_components()
        {
            var parts = Components();

            Assert.AreNotEqual(parts[MasterHall], parts[Blacksmith], "the Training Master's hall and the blacksmith room are joined only by a portal");
            Assert.AreEqual(parts[Blacksmith], parts[Foreman], "the foreman room is with the blacksmith room");
            Assert.AreEqual(parts[MasterHall], parts[CourtyardPortal], "the Central Courtyard portal stands in the master's hall component");
            Assert.AreEqual(parts[Blacksmith], parts[Linkspot], "the portal's linkspot lies in the blacksmith room component");
        }

        /// <summary>
        /// A census, not a pin: how many dungeon landblocks of the real cell dat read as more than one walkable component, and how many cannot be built
        /// at all. A landblock with several components and an in-landblock portal is split by the planner; one with several components and no portal
        /// inside it would read as NoRoute between its parts, which the session's fallback replan turns back into today's free walk. The number is
        /// reported through the test output; it is not asserted, because the dat can only grow.
        /// </summary>
        [TestMethod]
        [TestCategory("Probe")]
        public void Census_OfDungeonLandblocksWithMoreThanOneComponent_IsReported()
        {
            Components(); // initializes the dats or marks the run inconclusive

            var landblocks = ownCellDat.AllFiles.Keys
                .Where(id => (id & 0xFFFF) >= 0x100 && (id & 0xFFFF) < 0xFFFE)
                .Select(id => (ushort)(id >> 16))
                .Distinct()
                .OrderBy(lb => lb)
                .ToList();

            int built = 0, failed = 0, multi = 0, cellsInMulti = 0;
            var examples = new List<string>();

            foreach (var lb in landblocks)
            {
                var graph = DungeonWalkGraphSource.Build(lb, ownCellDat, DatManager.PortalDat, out _);

                if (graph == null)
                {
                    failed++;
                    continue;
                }

                built++;
                var parts = graph.Components();
                var count = parts.Values.Distinct().Count();

                if (count > 1)
                {
                    multi++;
                    cellsInMulti += parts.Count;

                    if (examples.Count < 12)
                        examples.Add($"0x{lb:X4}:{count}");
                }
            }

            Console.WriteLine($"NAV-COMPONENT-CENSUS dungeon landblocks={landblocks.Count} built={built} failedToBuild={failed} withMoreThanOneComponent={multi} cellsInThose={cellsInMulti} first=[{string.Join(" ", examples)}]");
            Assert.IsTrue(built > 0, "at least one dungeon landblock built");
        }

        private static IReadOnlyDictionary<uint, int> Components()
        {
            lock (InitLock)
            {
                if (!initialized)
                {
                    initialized = true;
                    skipReason = InitializeDats();
                }
            }

            if (skipReason != null)
                Assert.Inconclusive(skipReason);

            var graph = DungeonWalkGraphSource.Build(Landblock, ownCellDat, DatManager.PortalDat, out var error);
            Assert.IsNotNull(graph, error);

            foreach (var cell in new[] { MasterHall, Blacksmith, Foreman, CourtyardPortal, Linkspot })
                Assert.IsTrue(graph.HasCell(cell), $"0x{cell:X8} is a cell of the dungeon");

            return graph.Components();
        }

        private static string InitializeDats()
        {
            var candidates = new List<string>();
            var fromEnv = System.Environment.GetEnvironmentVariable("ACE_DAT_PATH");

            if (!string.IsNullOrWhiteSpace(fromEnv))
                candidates.Add(fromEnv);

            candidates.Add(@"C:\ACE\Dats\");
            candidates.Add(@"C:\Turbine\Asheron's Call\");

            var datDir = candidates.FirstOrDefault(c => File.Exists(Path.Combine(c, "client_portal.dat")) && File.Exists(Path.Combine(c, "client_cell_1.dat")));

            if (datDir == null)
                return $"Skipped: client_portal.dat + client_cell_1.dat not found in any of [{string.Join(", ", candidates)}]. Set ACE_DAT_PATH.";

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

            return DatManager.PortalDat == null || ownCellDat == null ? $"Skipped: {datDir} did not produce both a PortalDat and a CellDat." : null;
        }
    }
}
