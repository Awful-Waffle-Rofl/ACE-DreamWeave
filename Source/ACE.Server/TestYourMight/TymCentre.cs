using System;

using ACE.Entity;
using ACE.Server.ThreadDungeons;

namespace ACE.Server.TestYourMight
{
    /// <summary>
    /// Where Power's drudge and Defense's circle sit. The contest is handed the anchor of the world event that just ended, and the Weave
    /// Cache stands exactly on it, so those two challenges move their centre off the anchor to keep the cache reachable. The search is
    /// pure geometry plus a caller-supplied acceptance test (the challenge's own placement probe); nothing here touches the world.
    /// </summary>
    internal static class TymCentre
    {
        private static readonly double Diagonal = 1.0 / Math.Sqrt(2.0);

        /// <summary>The eight compass steps, tried in this order: east, north-east, north, north-west, west, south-west, south, south-east. Landblock-local x is east, y is north.</summary>
        internal static readonly (double X, double Y)[] Directions =
        {
            (1, 0), (Diagonal, Diagonal), (0, 1), (-Diagonal, Diagonal), (-1, 0), (-Diagonal, -Diagonal), (0, -1), (Diagonal, -Diagonal),
        };

        /// <summary>
        /// The candidate points, in order: <paramref name="offset"/> metres from the anchor along each compass direction, on the anchor's
        /// landblock and instance and inside the landblock's own bounds. A point that would leave the landblock is skipped. Pure.
        /// </summary>
        internal static System.Collections.Generic.IEnumerable<Position> Candidates(Position anchor, double offset)
        {
            var landblock = (ushort)(anchor.Cell >> 16);

            foreach (var (dx, dy) in Directions)
            {
                var x = (float)(anchor.PositionX + dx * offset);
                var y = (float)(anchor.PositionY + dy * offset);

                if (!JumpEncounterType.Allowed(landblock, x, y, null, 0, 0))
                    continue;

                var candidate = TymGround.At(anchor, x, y, anchor.PositionZ);

                if (LiveTymWorld.OnAnchorBlock(anchor, candidate))
                    yield return candidate;
            }
        }

        /// <summary>
        /// The first candidate the challenge accepts. <paramref name="accept"/> gets the raw candidate and returns the position to use (its
        /// z settled to the ground, say) or null to refuse it. Null when no direction is accepted: the caller then falls back to the anchor
        /// itself, probed the same way.
        /// </summary>
        internal static Position Choose(Position anchor, double offset, Func<Position, Position> accept)
        {
            if (anchor == null || accept == null || !(offset > 0))
                return null;

            foreach (var candidate in Candidates(anchor, offset))
            {
                var accepted = accept(candidate);

                if (accepted != null)
                    return accepted;
            }

            return null;
        }
    }
}
