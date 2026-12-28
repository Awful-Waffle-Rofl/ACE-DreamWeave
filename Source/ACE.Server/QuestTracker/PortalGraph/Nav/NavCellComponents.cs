using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

using ACE.Server.ThreadDungeons;

namespace ACE.Server.QuestTracker.Portals.Nav
{
    /// <summary>
    /// Which walkable component of its dungeon a cell is in (<see cref="DungeonWalkGraph.Components"/>), for the nav planner.
    /// Inside one component the planner walks the 3D straight line (charged by length from the landing); between two components only a portal gets you across. Built over a PROVIDER, a function
    /// from landblock to that landblock's cell -> component map, or null when the landblock cannot be read (no cell dat, no cells).
    /// Production passes <see cref="FromDat"/>; a test passes a fake.
    ///
    /// Every failure falls back to today's model, the whole landblock as one space: a provider that returns null or throws, a cell the
    /// map does not name. The first failure of a landblock is logged, once. A map that was read is kept for the life of this object
    /// (the dat's geometry is static); a failure is not kept, so the next question asks the provider again (DungeonWalkGraphSource
    /// remembers its own failures for five minutes, so that is a lookup, not another dat read).
    /// </summary>
    public sealed class NavCellComponents
    {
        private static readonly log4net.ILog Log = log4net.LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        /// <summary>The disabled form: no landblock is split and every pair of cells is in one component (today's behaviour).</summary>
        public static readonly NavCellComponents Off = new NavCellComponents(null);

        private static readonly ConcurrentDictionary<ushort, IReadOnlyDictionary<uint, int>> DatMaps = new();

        private readonly Func<ushort, IReadOnlyDictionary<uint, int>> provider;
        private readonly ConcurrentDictionary<ushort, IReadOnlyDictionary<uint, int>> maps = new();
        private readonly ConcurrentDictionary<ushort, byte> logged = new();

        public NavCellComponents(Func<ushort, IReadOnlyDictionary<uint, int>> provider)
        {
            this.provider = provider;
        }

        public bool Enabled => provider != null;

        /// <summary>The production provider: the landblock's walk graph from the cell dat (cached per landblock), as components. Null when it cannot be built.</summary>
        public static IReadOnlyDictionary<uint, int> FromDat(ushort landblock)
        {
            if (DatMaps.TryGetValue(landblock, out var known))
                return known;

            var graph = DungeonWalkGraphSource.Get(landblock, out _);
            return graph == null ? null : DatMaps.GetOrAdd(landblock, graph.Components());
        }

        /// <summary>The cell -> component map of one landblock; null when disabled or unavailable.</summary>
        public IReadOnlyDictionary<uint, int> Map(ushort landblock)
        {
            if (provider == null)
                return null;

            if (maps.TryGetValue(landblock, out var known))
                return known;

            IReadOnlyDictionary<uint, int> map = null;
            string why = null;

            try
            {
                map = provider(landblock);

                if (map == null)
                    why = "no walk graph for it";
            }
            catch (Exception ex)
            {
                why = $"{ex.GetType().Name}: {ex.Message}";
            }

            if (map == null)
            {
                if (logged.TryAdd(landblock, 0))
                    Log.Warn($"Nav: landblock 0x{landblock:X4} has no cell components ({why}); the planner treats the whole dungeon as one connected space there.");

                return null;
            }

            return maps.GetOrAdd(landblock, map);
        }

        /// <summary>How many distinct components the landblock has; 1 when it cannot be read.</summary>
        public int ComponentCount(ushort landblock)
        {
            var map = Map(landblock);
            return map == null || map.Count == 0 ? 1 : map.Values.Distinct().Count();
        }

        /// <summary>The component of <paramref name="cell"/>; 0 when disabled, the landblock cannot be read or the map does not name the cell.</summary>
        public int ComponentOf(uint cell)
        {
            var map = Map((ushort)(cell >> 16));
            return map != null && map.TryGetValue(cell, out var component) ? component : 0;
        }

        /// <summary>True when the landblock's map names this cell (false when components are off, the landblock cannot be read or the cell is not in it).</summary>
        public bool Knows(uint cell)
        {
            var map = Map((ushort)(cell >> 16));
            return map != null && map.ContainsKey(cell);
        }

        /// <summary>
        /// Can one walk between the two cells with no portal? False for two landblocks. True when disabled, when the landblock cannot be read
        /// or when either cell is not in its map: with no evidence of a wall the planner keeps one connected dungeon (the straight-line walk, charged by length).
        /// </summary>
        public bool Same(uint a, uint b)
        {
            if ((a >> 16) != (b >> 16))
                return false;

            var map = Map((ushort)(a >> 16));
            return map == null || !map.TryGetValue(a, out var ca) || !map.TryGetValue(b, out var cb) || ca == cb;
        }
    }
}
