namespace ACE.Server.Pinnacles
{
    /// <summary>
    /// Optional knobs on <see cref="PinnacleScaling.Apply"/> for a caller that is NOT a Pinnacle knot. Pinnacles pass none
    /// (null), and every knob below is then off, so a Pinnacle spawn scales exactly as it did before the options existed.
    /// The Drift Tiers build one from their tier JSON's "scaling" block (DriftTierScalingDef.ToOptions).
    /// </summary>
    public sealed class PinnacleScalingOptions
    {
        /// <summary>
        /// Above <see cref="PinnacleScaling.BandHighEdge"/> (275), measure the band standard on the Threads level curve
        /// (DungeonPopulationBuilder.ThreadsStandardAt, the standard a solo Threads run at that level carries) instead of the
        /// Pinnacle band, whose 275 cap collapses the sample to a single exact level (or to nothing) above 275.
        /// </summary>
        public bool ThreadsCurveAboveBandEdge { get; init; }

        /// <summary>
        /// Elite tier: raise the six primary attributes to the standard's medians, upward only (BandUplift.RaiseAttributes,
        /// the Threads uplift step), so effective skills follow the standard and not only the InitLevel floors.
        /// </summary>
        public bool EliteRaiseAttributes { get; init; }

        /// <summary>Boss / Head: the offense band ratio the boss normalization scales the standard by (attack skills, offense attributes, damage).</summary>
        public double BossOffenseBandRatio { get; init; } = 1.0;

        /// <summary>Boss / Head: the defense band ratio (defense skills, Endurance and Quickness, armor).</summary>
        public double BossDefenseBandRatio { get; init; } = 1.0;

        /// <summary>
        /// Give the creature the Threads runtime skill ceilings (<see cref="ThreadsCeilings"/>): magic attack and missile defense
        /// on every tier, the defense-skill ceilings on an Elite. The values are read live from the Threads dials at spawn time,
        /// never copied (owner ruling 2026-12-01).
        /// </summary>
        public bool ApplyThreadsCeilings { get; init; }
    }
}
