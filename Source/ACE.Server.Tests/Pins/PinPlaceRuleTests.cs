using System;
using System.IO;
using System.Linq;

using ACE.DatLoader;
using ACE.Server.Pins;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.Pins
{
    [TestClass]
    public class PinPlaceRuleTests
    {
        private static readonly object initLock = new();
        private static bool initialized;
        private static string skipReason;
        private static CellDatDatabase ownCellDat;
        private static CellDatDatabase previousCellDat;
        private static bool swapped;

        private static readonly System.Reflection.PropertyInfo cellDatProperty = typeof(DatManager).GetProperty(nameof(DatManager.CellDat));

        [TestMethod]
        public void Allowed_OutdoorCell_True()
        {
            Assert.IsTrue(PinPlaceRule.Allowed(0xA9B40021, lb => lb == 0x01D9));
        }

        [TestMethod]
        public void Allowed_IndoorCellOnNonDungeonLandblock_True()
        {
            // a building interior: cell 0x0100+ on an outdoor landblock
            Assert.IsTrue(PinPlaceRule.Allowed(0xA9B40105, lb => lb == 0x01D9));
        }

        [TestMethod]
        public void Allowed_DungeonLandblock_False()
        {
            uint seen = 0;
            Assert.IsFalse(PinPlaceRule.Allowed(0x01D90105, lb => { seen = lb; return lb == 0x01D9; }));
            Assert.AreEqual(0x01D9u, seen);
        }

        [TestMethod]
        [TestCategory("RequiresDatFiles")]
        public void IsDungeonFromDat_Missing_False()
        {
            RequireDats();
            Assert.IsFalse(ownCellDat.AllFiles.ContainsKey(0x08FFu << 16 | 0xFFFF), "fixture landblock must be absent");
            Assert.IsFalse(PinPlaceRule.IsDungeonFromDat(0x08FF));
        }

        [TestMethod]
        public void IsDungeonFromDat_ThrowingRead_FalseLoggedOnceAndCached()
        {
            var prevSink = PinPlaceRule.DebugSink;
            var lines = new System.Collections.Generic.List<string>();
            var calls = 0;
            try
            {
                PinPlaceRule.ClearCache();
                PinPlaceRule.DebugSink = lines.Add;
                Func<ushort, bool> boom = _ => { calls++; throw new IOException("bad dat"); };

                Assert.IsFalse(PinPlaceRule.IsDungeonFromDat(0x7777, boom));
                Assert.IsFalse(PinPlaceRule.IsDungeonFromDat(0x7777, boom));
                Assert.IsFalse(PinPlaceRule.IsDungeonFromDat(0x7777, boom));

                Assert.AreEqual(1, calls);
                Assert.AreEqual(1, lines.Count);
                StringAssert.Contains(lines[0], "0x7777");
                StringAssert.Contains(lines[0], "bad dat");
            }
            finally
            {
                PinPlaceRule.DebugSink = prevSink;
                PinPlaceRule.ClearCache();
            }
        }

        [TestMethod]
        public void IsDungeonFromDat_NoCellDat_False()
        {
            var prev = DatManager.CellDat;
            try
            {
                cellDatProperty.SetValue(null, null);
                PinPlaceRule.ClearCache();
                Assert.IsFalse(PinPlaceRule.IsDungeonFromDat(0x01D9));
            }
            finally
            {
                cellDatProperty.SetValue(null, prev);
                PinPlaceRule.ClearCache();
            }
        }

        // Landblock ids below were confirmed with a one-off scan of client_cell_1.dat (2026-12-05), not taken from recall:
        // 0x01D9 reads all-zero heights, cells > 0, no buildings; 0xA9B4 has terrain; 0x00F9 (NW island) reads all-zero
        // heights, 1717 cells, no buildings, so it has the dungeon shape and only its outdoor cells are outdoors; 0x08FF has no
        // CellLandblock entry in the dat.
        [TestMethod]
        [TestCategory("RequiresDatFiles")]
        public void IsDungeonFromDat_KnownDungeon_True()
        {
            RequireDats();
            Assert.IsTrue(PinPlaceRule.IsDungeonFromDat(0x01D9));
        }

        [TestMethod]
        [TestCategory("RequiresDatFiles")]
        public void IsDungeonFromDat_Holtburg_False()
        {
            RequireDats();
            Assert.IsFalse(PinPlaceRule.IsDungeonFromDat(0xA9B4));
        }

        [TestMethod]
        [TestCategory("RequiresDatFiles")]
        public void IsDungeonFromDat_NwIsland_OutdoorCellIsNotADungeon_IndoorCellIs()
        {
            RequireDats();
            var id = 0x00F9u << 16;
            var cl = ownCellDat.ReadFromDat<ACE.DatLoader.FileTypes.CellLandblock>(id | 0xFFFF);
            var info = ownCellDat.ReadFromDat<ACE.DatLoader.FileTypes.LandblockInfo>(id | 0xFFFE);
            Assert.IsTrue(cl.Height.All(h => h == 0) && info.NumCells > 0 && info.Buildings.Count == 0, "fixture has the dungeon shape");
            Assert.IsTrue(PinPlaceRule.IsDungeonFromDat(0x00F9));
            Assert.IsFalse(PinPlaceRule.IsDungeonCell(0x00F90001, PinPlaceRule.IsDungeonFromDat));
            Assert.IsTrue(PinPlaceRule.IsDungeonCell(0x00F90100, PinPlaceRule.IsDungeonFromDat));
        }

        [TestCleanup]
        public void Restore()
        {
            if (!swapped) return;
            cellDatProperty.SetValue(null, previousCellDat);
            previousCellDat = null;
            swapped = false;
            PinPlaceRule.ClearCache();
        }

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
            swapped = true;
            PinPlaceRule.ClearCache();
        }

        private static string InitializeDats()
        {
            var fromEnv = Environment.GetEnvironmentVariable("ACE_DAT_PATH");
            var datDir = string.IsNullOrWhiteSpace(fromEnv) ? null : fromEnv;
            if (datDir == null || !File.Exists(Path.Combine(datDir, "client_cell_1.dat")))
                return "Skipped: client_cell_1.dat not found. Set ACE_DAT_PATH.";
            try
            {
                ownCellDat = new CellDatDatabase(Path.Combine(datDir, "client_cell_1.dat"), true);
            }
            catch (Exception ex)
            {
                return $"Skipped: loading the cell dat from {datDir} failed: {ex.Message}";
            }
            return null;
        }
    }
}
