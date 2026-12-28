using System;
using System.Collections.Generic;

namespace ACE.Server.QuestTracker.Portals.Nav
{
    /// <summary>What <see cref="NavCheapestPick"/> (and <see cref="NavRequests.PickCheapest"/>) answered.</summary>
    public enum NavPickKind : byte
    {
        /// <summary>A candidate won: <see cref="NavPick.Index"/> is its position in the list that was asked about.</summary>
        Picked = 0,

        /// <summary>No candidate has a route. <see cref="NavPick.Reason"/> says which of NoRoute and OtherRealm.</summary>
        NoRoute = 1,

        /// <summary>The portal graph is still building; ask again.</summary>
        Pending = 2,

        /// <summary>The planner could not run (no graph, or it threw). <see cref="NavPick.Reason"/> is GraphFailed.</summary>
        Failed = 3,

        /// <summary>nav_route_enabled is off.</summary>
        Disabled = 4,

        /// <summary>The player cannot be routed from where they stand (an ephemeral realm).</summary>
        NotHere = 5,

        /// <summary>The caller's <c>stale</c> check said the request was superseded; planning stopped early. <see cref="NavPick.Reason"/> is Stopped.</summary>
        Stale = 6,
    }

    /// <param name="Kind">The answer.</param>
    /// <param name="Index">The winner's index in the asked list; -1 unless <paramref name="Kind"/> is Picked.</param>
    /// <param name="Cost">The winner's plan cost in metre-equivalents (0 when it was not planned: a single candidate).</param>
    /// <param name="Reason">The route-ended reason to report when nothing was picked.</param>
    public readonly record struct NavPick(NavPickKind Kind, int Index, double Cost, NavClearReason Reason)
    {
        public static NavPick Picked(int index, double cost) => new NavPick(NavPickKind.Picked, index, cost, NavClearReason.None);

        public static NavPick Of(NavPickKind kind, NavClearReason reason) => new NavPick(kind, -1, 0, reason);
    }

    /// <summary>
    /// Which of several copies of one destination is cheapest to reach by route. Pure: the planner is a function the caller passes in, so the rule
    /// is tested without a graph.
    ///
    /// The candidates arrive already ranked (the caller's best guess first, the nearest by grid distance). They are planned in batches of
    /// <see cref="MaxCandidates"/>, best ranked first, because each plan is a whole planner search on a background thread: the first batch that has
    /// ANY route decides (the lowest <see cref="NavPlan.Cost"/> in that batch wins; equal costs go to the EARLIER candidate, the better ranked), and
    /// the next batch is planned only when every candidate so far has no route, so the extra cost falls on the all-fail path alone, and that path is
    /// bounded: at most <see cref="MaxBatches"/> batches (40 plans), then NoRoute, however many copies there are. A candidate with no
    /// route never wins. <c>stale</c> is asked before each plan (it runs on the background thread): once it says true the pick stops and answers
    /// <see cref="NavPickKind.Stale"/>.
    /// </summary>
    public static class NavCheapestPick
    {
        /// <summary>The most candidates planned for one pick.</summary>
        public const int MaxCandidates = 8;

        /// <summary>The most batches one pick plans; with <see cref="MaxCandidates"/> that is 40 plans in all. Past it the pick gives up as NoRoute.</summary>
        public const int MaxBatches = 5;

        public static NavPick Choose(IReadOnlyList<NavTarget> ranked, Func<NavTarget, NavPlan> plan, Func<bool> stale = null)
        {
            if (ranked == null || ranked.Count == 0)
                return NavPick.Of(NavPickKind.NoRoute, NavClearReason.NoRoute);

            var best = -1;
            var bestCost = 0.0;
            var allOtherRealm = true;

            for (var batch = 0; batch < ranked.Count && batch < MaxBatches * MaxCandidates && best < 0; batch += MaxCandidates)
            {
                var limit = Math.Min(ranked.Count, batch + MaxCandidates);

                for (var i = batch; i < limit; i++)
                {
                    if (stale != null && stale())
                        return NavPick.Of(NavPickKind.Stale, NavClearReason.Stopped);

                    var result = plan(ranked[i]);

                    // A route a request would be refused (empty, or longer than the wire carries) is no route (NavRequests.Ask).
                    if (result.Outcome != NavClearReason.None || result.Steps.Count == 0 || result.Steps.Count > NavRouteWire.MaxSteps)
                    {
                        allOtherRealm &= result.Outcome == NavClearReason.OtherRealm;
                        continue;
                    }

                    allOtherRealm = false;

                    if (best < 0 || result.Cost < bestCost)
                    {
                        best = i;
                        bestCost = result.Cost;
                    }
                }
            }

            return best >= 0
                ? NavPick.Picked(best, bestCost)
                : NavPick.Of(NavPickKind.NoRoute, allOtherRealm ? NavClearReason.OtherRealm : NavClearReason.NoRoute);
        }
    }
}
