using System.Collections.Generic;

namespace ACE.Server.QuestTracker.Portals
{
    /// <summary>Why a pin is an X rather than a route.</summary>
    public enum UnreachableReason
    {
        None = 0,

        /// <summary>No placed route within the depth cap, and no unplaced portal leads to the target either.</summary>
        NoRoute = 1,

        /// <summary>No placed route, but an unplaced portal weenie (gem, recall or spell) leads to the target landblock.</summary>
        GemOrRecall = 2,

        /// <summary>The target is in another realm from the player.</summary>
        OtherRealm = 3,

        /// <summary>The graph is still building on its background task. Transient: ask again later, do not show an X.</summary>
        GraphPending = 4,

        /// <summary>No graph because the last build failed (database or cell dat unavailable). Shown as an X until the retry succeeds.</summary>
        GraphFailed = 5,
    }

    /// <summary>
    /// The best route from one space to a target. Only the FIRST hop matters to the pin, and because many outdoor
    /// portals can start an equally good route, every equally good first hop is kept so the resolver can pick the one
    /// nearest the player (the route itself is cached per space, not per position).
    /// </summary>
    public sealed class PortalRoute
    {
        public PortalRoute(IReadOnlyList<PortalEdge> firstHops, int hops, bool anyGated, int shortestHops = -1)
        {
            FirstHops = firstHops;
            Hops = hops;
            AnyGated = anyGated;
            ShortestHops = shortestHops < 0 ? hops : shortestHops;
        }

        /// <summary>Every portal in the player's own space that starts a best route. Never empty.</summary>
        public IReadOnlyList<PortalEdge> FirstHops { get; }

        /// <summary>Portal hops from the player's space to the target (1 to the depth cap).</summary>
        public int Hops { get; }

        /// <summary>The fewest portal hops to the target ignoring gates (equals <see cref="Hops"/> unless a longer ungated route was preferred). The census uses it.</summary>
        public int ShortestHops { get; }

        /// <summary>At least one portal on the route is level- or quest-gated. A fully ungated route is always preferred when one exists.</summary>
        public bool AnyGated { get; }
    }

    /// <summary>Either a route or the reason there is none. Cached whole, so a miss is cached too.</summary>
    public sealed class RouteSearchResult
    {
        private RouteSearchResult(PortalGraph graph, PortalRoute route, UnreachableReason reason)
        {
            Graph = graph;
            Route = route;
            Reason = reason;
        }

        public PortalGraph Graph { get; }
        public PortalRoute Route { get; }
        public UnreachableReason Reason { get; }

        public bool Found => Route != null;

        internal static RouteSearchResult Ok(PortalGraph graph, PortalRoute route) => new RouteSearchResult(graph, route, UnreachableReason.None);
        internal static RouteSearchResult None(PortalGraph graph, UnreachableReason reason) => new RouteSearchResult(graph, null, reason);
    }
}
