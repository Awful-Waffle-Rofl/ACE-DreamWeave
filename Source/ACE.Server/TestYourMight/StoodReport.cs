using System;

using ACE.Entity;

namespace ACE.Server.TestYourMight
{
    /// <summary>
    /// Where a player's client last reported itself standing on something, and since when they have been on that surface.
    /// Immutable, so the landblock thread publishes it with one reference write and the world thread never sees half of it.
    /// </summary>
    public sealed record StoodReport(Position Position, double At)
    {
        /// <summary>A report this close in height to the arrival is still on that surface: far under the smallest rise between two pads.</summary>
        internal const float SameSurfaceZ = 0.3f;

        /// <summary>A report this close to the arrival on the ground plane is still on that surface: about the far corner of a pad.</summary>
        internal const float SameSurfaceReach = 4.0f;

        /// <summary>Where the player was when <see cref="At"/> was taken. Carried forward unchanged while they stay on that surface.</summary>
        public Position Arrival { get; init; } = Position;

        /// <summary>
        /// The report that replaces <paramref name="previous"/>. It holds its OWN copy of <paramref name="reported"/> (the live
        /// Location object is moved in place), and keeps the earlier time while the player is still where they arrived: a player
        /// standing still reports again, and that must not make them look later than someone who arrived after them. Measured
        /// from the ARRIVAL, not the previous report, so a walk up a gentle slope cannot carry an old time along. Pure.
        /// </summary>
        public static StoodReport Next(StoodReport previous, Position reported, double now)
        {
            var copy = new Position(reported);

            var sameSurface = previous != null
                && Math.Abs(previous.Arrival.PositionZ - reported.PositionZ) <= SameSurfaceZ
                && previous.Arrival.Distance2D(reported) <= SameSurfaceReach;

            return sameSurface ? new StoodReport(copy, previous.At) { Arrival = previous.Arrival } : new StoodReport(copy, now);
        }
    }
}
