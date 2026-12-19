using System;

namespace ACE.Server.Entity
{
    /// <summary>
    /// WaffleACE: sanitizes a server-wide animation playback speed tunable (healing_kit_animation_speed,
    /// consumable_animation_speed). Kept as a pure function - no PropertyManager reads - because PropertyManager
    /// reads THROW in unit tests on a cache miss (same reason as PickupSpeed.Compute).
    ///
    /// Uses the same reject-to-1.0 semantics as the pickup_animation_speed base value: anything non-finite or
    /// outside [MinSpeed, MaxSpeed] is treated as 1.0 (retail) rather than clamped, because an out-of-range value
    /// here means a misconfigured server, and retail speed is the safe fallback.
    /// </summary>
    public static class AnimationSpeedTunable
    {
        public const double MinSpeed = 0.1;
        public const double MaxSpeed = 10.0;

        public static float Sanitize(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value) || value < MinSpeed || value > MaxSpeed)
                return 1.0f;

            return (float)value;
        }
    }
}
