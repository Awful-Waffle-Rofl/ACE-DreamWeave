using System;
using System.Collections.Concurrent;
using System.Collections.Generic;

using ACE.DatLoader;
using ACE.DatLoader.FileTypes;

using log4net;

namespace ACE.Server.Pins
{
    /// <summary>
    /// Where a player pin may be placed: not inside a dungeon. Also the dungeon rule of the quest pin and Nav route planner.
    /// "Dungeon" is evaluated from the cell dat alone (CellLandblock + LandblockInfo), never by loading a landblock. It has two
    /// parts: a landblock has the dungeon shape (<see cref="IsDungeonFromDat(ushort)"/>), and a position is in a dungeon
    /// (<see cref="IsDungeonCell"/>). They differ only in the far north-west corner, where one landblock can hold both real
    /// outdoor ground and a dungeon. Landblock.IsDungeon, which drives gameplay, is a separate rule.
    /// </summary>
    public static class PinPlaceRule
    {
        private static readonly ILog log = LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        public const string DungeonMessage = "Pins can't be placed inside a dungeon.";

        private static readonly ConcurrentDictionary<ushort, bool> dungeonCache = new();

        /// <summary>The dat facts of one landblock that the dungeon shape is decided from.</summary>
        internal readonly record struct LandblockFacts(IReadOnlyList<byte> Heights, uint NumCells, int BuildingCount);

        /// <summary>True unless the cell is in a dungeon.</summary>
        public static bool Allowed(uint cell, Func<uint, bool> isDungeonLandblock) => !IsDungeonCell(cell, lb => isDungeonLandblock(lb));

        /// <summary>
        /// Whether a position is in a dungeon: its landblock has the dungeon shape, except that an outdoor cell (low word below
        /// 0x0100) in the north-west corner is outdoors. Everywhere else the cell's low word does not matter.
        /// </summary>
        /// <param name="isDungeonLandblock">The landblock shape rule (<see cref="IsDungeonFromDat(ushort)"/> in production).</param>
        public static bool IsDungeonCell(uint cell, Func<ushort, bool> isDungeonLandblock) =>
            !IsCornerOutdoorCell(cell) && isDungeonLandblock((ushort)(cell >> 16));

        /// <summary>The far north-west corner of the map: X below 0x08 and Y above 0xF8.</summary>
        internal static bool IsNorthWestCorner(ushort landblock) => (landblock >> 8) < 0x08 && (landblock & 0xFF) > 0xF8;

        /// <summary>An outdoor cell of a corner landblock: never in a dungeon, whatever the landblock's shape.</summary>
        internal static bool IsCornerOutdoorCell(uint cell) => IsNorthWestCorner((ushort)(cell >> 16)) && (cell & 0xFFFF) < 0x100;

        /// <summary>Every terrain height 0, at least one EnvCell and no buildings. No facts (missing from the dat) is no dungeon.</summary>
        internal static bool HasDungeonShape(LandblockFacts? facts)
        {
            if (facts is not { Heights: not null } f)
                return false;

            foreach (var h in f.Heights)
                if (h != 0)
                    return false;

            return f.NumCells > 0 && f.BuildingCount == 0;
        }

        /// <summary>
        /// Whether the landblock has the dungeon shape, from the cell dat. A landblock missing from the dat (or no cell dat) has
        /// not, so a dat read failure never blocks a pin. Cached per landblock. A caller that knows a cell asks
        /// <see cref="IsDungeonCell"/> with this rule; only a dungeon named by its landblock reads it alone.
        /// </summary>
        public static bool IsDungeonFromDat(ushort landblock) => IsDungeonFromDat(landblock, Compute);

        /// <summary>Test seam: where debug lines go (default: the class logger).</summary>
        internal static Action<string> DebugSink = msg => log.Debug(msg);

        /// <summary>
        /// Seam over the dat computation. A throwing read is caught, logged once at debug, and cached as false (allowed),
        /// so a dat failure never blocks a pin and later calls neither retry nor log again.
        /// </summary>
        internal static bool IsDungeonFromDat(ushort landblock, Func<ushort, bool> compute) =>
            dungeonCache.GetOrAdd(landblock, lb =>
            {
                try
                {
                    return compute(lb);
                }
                catch (Exception ex)
                {
                    DebugSink($"PinPlaceRule: reading landblock 0x{lb:X4} from the cell dat failed, treating as not a dungeon: {ex.Message}");
                    return false;
                }
            });

        /// <summary>Test hook: forget cached answers.</summary>
        internal static void ClearCache() => dungeonCache.Clear();

        private static bool Compute(ushort landblock) => Compute(landblock, ReadFacts);

        /// <summary>Seam over the dat read.</summary>
        internal static bool Compute(ushort landblock, Func<ushort, LandblockFacts?> read) => HasDungeonShape(read(landblock));

        private static LandblockFacts? ReadFacts(ushort landblock)
        {
            var cellDat = DatManager.CellDat;
            if (cellDat == null)
            {
                log.Debug($"PinPlaceRule: no cell dat loaded, treating landblock 0x{landblock:X4} as not a dungeon");
                return null;
            }

            var id = (uint)landblock << 16;
            if (!cellDat.AllFiles.ContainsKey(id | 0xFFFF))
            {
                log.Debug($"PinPlaceRule: landblock 0x{landblock:X4} not in the cell dat, treating as not a dungeon");
                return null;
            }

            var cl = cellDat.ReadFromDat<CellLandblock>(id | 0xFFFF);
            var info = cellDat.AllFiles.ContainsKey(id | 0xFFFE) ? cellDat.ReadFromDat<LandblockInfo>(id | 0xFFFE) : null;

            // no LandblockInfo, or no building list: no cells, so no dungeon
            return info?.Buildings == null
                ? new LandblockFacts(cl.Height, 0, 0)
                : new LandblockFacts(cl.Height, info.NumCells, info.Buildings.Count);
        }
    }
}
