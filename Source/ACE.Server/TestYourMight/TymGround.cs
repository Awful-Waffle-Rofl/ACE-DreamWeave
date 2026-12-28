using System;

using ACE.Entity;
using ACE.Server.ThreadDungeons;

namespace ACE.Server.TestYourMight
{
    /// <summary>
    /// Ground helpers every Test Your Might challenge shares (Jump, Speed, and the Power and Defense centre search), so the
    /// production ground rule exists once.
    /// </summary>
    internal static class TymGround
    {
        /// <summary>
        /// The Jump encounter's production ground (JumpEncounterType.ProductionGround is private and tied to a ThreadEncounterPlaceRequest),
        /// keyed to the anchor's cell and instance: no building in the cell, walkable, within the scatter's drop tolerance of the anchor's own
        /// height, and never off the anchor's landblock. Returns the terrain z at a landblock-local x, y, or null where it is refused.
        /// </summary>
        internal static Func<float, float, float?> ProductionGround(Position anchor)
        {
            var landblock = (ushort)(anchor.Cell >> 16);

            return (x, y) =>
            {
                var pos = new Position(anchor.Cell, x, y, anchor.PositionZ, 0f, 0f, 0f, 1f, anchor.Instance);

                if (pos.Indoors)
                    return null;

                pos.SetLandCell();

                if (pos.LandblockId.Landblock != landblock)
                    return null;

                return ThreadDungeonSpawner.ProbeOutdoorGround(pos, anchor.PositionZ, ThreadDungeonSpawner.ScatterMaxDropZ, out var terrainZ) ? terrainZ : (float?)null;
            };
        }

        /// <summary>A position on the anchor's landblock and instance at a landblock-local x, y, z, its cell resolved from x and y.</summary>
        internal static Position At(Position anchor, float x, float y, float z)
        {
            var pos = new Position(anchor.Cell, x, y, z, 0f, 0f, 0f, 1f, anchor.Instance);
            pos.SetLandCell();
            return pos;
        }
    }
}
