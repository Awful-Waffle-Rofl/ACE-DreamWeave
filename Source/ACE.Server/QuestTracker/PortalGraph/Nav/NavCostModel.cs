using System;

using ACE.Server.Managers;

namespace ACE.Server.QuestTracker.Portals.Nav
{
    /// <summary>
    /// The route cost, in metre-equivalents: a walked metre costs 1, each portal or NPC teleport costs
    /// <see cref="PortalHopMetres"/>, and a locked (quest-gated) portal adds <see cref="LockedPenaltyMetres"/>.
    ///
    /// A recall costs <see cref="RecallCost"/>: a hop plus a share of the cast time, scaled so that a 14 second recall
    /// followed by ONE portal hop costs exactly <see cref="BreakEvenMetres"/>. That is what makes the owner's rule
    /// ("recall plus portal beats walking beyond about 250 m": recalls are fast, so a long nav is not worth it when a
    /// recall is available) exact: with break-even 250 and hop 50, a 14 s recall is 50 + (250 - 100) = 200, plus the
    /// portal's 50 = 250. The hop must stay under half the break-even, or the slope below goes flat or negative.
    /// </summary>
    public sealed class NavCostModel
    {
        public const double DefaultBreakEvenMetres = 250;
        public const double DefaultPortalHopMetres = 50;

        /// <summary>Added to a quest-gated portal so a clean detour of up to this many metres wins over it.</summary>
        public const double LockedPenaltyMetres = 5000;

        /// <summary>The cast time the break-even is defined for: the Marketplace, Town Network and Drift Network recalls.</summary>
        public const double ReferenceCastSeconds = 14;

        /// <summary>The cheapest a hop may be, in metres. A zero or negative hop makes a cycle of portals free or profitable, so the planner would never finish.</summary>
        public const double MinPortalHopMetres = 1;

        /// <summary>
        /// Ceilings, in metres. The planner sums whole millimetres in a long (9.2e18): a hop of 1e5 m is 1e8 mm and a break-even of 1e6 m is
        /// 1e9 mm, so even a path of a million hops stays at 1e14 mm. A setting past these would saturate the conversion and wrap the sums
        /// negative, which would make portal routes look free.
        /// </summary>
        public const double MaxPortalHopMetres = 100_000;

        public const double MaxBreakEvenMetres = 1_000_000;

        /// <summary>
        /// Both values are clamped: break-even to 0..<see cref="MaxBreakEvenMetres"/> and the hop to
        /// <see cref="MinPortalHopMetres"/>..<see cref="MaxPortalHopMetres"/> (NaN takes the floor). A negative setting must not make portal
        /// cycles lower the cost every lap, and a huge one must not wrap the millimetre sums.
        /// </summary>
        public NavCostModel(double breakEvenMetres, double portalHopMetres)
            : this(breakEvenMetres, portalHopMetres, clamp: true)
        {
        }

        private NavCostModel(double breakEvenMetres, double portalHopMetres, bool clamp)
        {
            BreakEvenMetres = clamp ? Clamp(breakEvenMetres, 0, MaxBreakEvenMetres) : breakEvenMetres;
            PortalHopMetres = clamp ? Clamp(portalHopMetres, MinPortalHopMetres, MaxPortalHopMetres) : portalHopMetres;
        }

        // NaN has no order, so it takes the floor.
        private static double Clamp(double v, double lo, double hi) => double.IsNaN(v) ? lo : Math.Min(hi, Math.Max(lo, v));

        /// <summary>A model with no clamping, so a test can hand the planner the negative hop the clamp exists to stop and prove its own cap holds.</summary>
        internal static NavCostModel Unclamped(double breakEvenMetres, double portalHopMetres) => new NavCostModel(breakEvenMetres, portalHopMetres, clamp: false);

        public static NavCostModel Default { get; } = new NavCostModel(DefaultBreakEvenMetres, DefaultPortalHopMetres);

        public double BreakEvenMetres { get; }
        public double PortalHopMetres { get; }

        /// <summary>
        /// Hop + max(0, BreakEven - 2 * Hop) * castSeconds / 14, never below 0. A gem (0 s) costs one hop. The slope is floored at 0 so the cost never
        /// falls as the cast gets longer and a gem never costs more than a recall, whatever the two settings are (a hop of half the
        /// break-even or more would otherwise give a negative slope). With such settings every recall costs one hop and the 14 s
        /// recall plus its portal is 2 * Hop, past the break-even.
        /// </summary>
        public double RecallCost(float castSeconds)
        {
            var cast = castSeconds < 0 || float.IsNaN(castSeconds) ? 0 : castSeconds;
            var slope = Math.Max(0, BreakEvenMetres - 2 * PortalHopMetres);
            if (slope == 0 || cast == 0)
                return PortalHopMetres < 0 ? 0 : PortalHopMetres; // also keeps 0 * Infinity (an infinite cast) from becoming NaN

            var cost = PortalHopMetres + slope * cast / ReferenceCastSeconds;
            return cost < 0 ? 0 : cost; // only an unclamped (test) model has a hop below 1
        }

        /// <summary>
        /// The live tunables (nav_walk_break_even_m, nav_portal_hop_m), read at call time so a change applies to the next
        /// plan. The fallbacks are the defaults and are not cached into the settings table: the keys are registered
        /// with the settings task, not here.
        /// </summary>
        public static NavCostModel FromSettings() => new NavCostModel(
            PropertyManager.GetLong("nav_walk_break_even_m", (long)DefaultBreakEvenMetres, cacheFallback: false).Item,
            PropertyManager.GetLong("nav_portal_hop_m", (long)DefaultPortalHopMetres, cacheFallback: false).Item);
    }
}
