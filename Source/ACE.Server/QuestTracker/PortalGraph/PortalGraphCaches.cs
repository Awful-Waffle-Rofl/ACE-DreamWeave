using System;

namespace ACE.Server.QuestTracker.Portals
{
    /// <summary>
    /// The one call that makes the quest tracker's portal data follow a content change. The graph is built from the same
    /// tables the landblock loader reads (placements, portal weenies, realm rules), so whatever drops one of those
    /// caches drops this too. Callers: <c>@clearcache</c> (landblock and weenie blocks), <c>/reload-realms</c> and the quest guide
    /// reload (<see cref="QuestTrackerReload.OnCatalogReloaded"/>).
    ///
    /// Everything else that is derived from the same content (the tracker's wcid placements, the live trackers' pins) follows through
    /// <see cref="Invalidated"/>, so a new caller of <see cref="InvalidateAll()"/> cannot forget one of them.
    /// </summary>
    public static class PortalGraphCaches
    {
        /// <summary>Raised after the graph and the route cache were dropped. Subscribers must be cheap and must not throw.</summary>
        public static event Action Invalidated;

        /// <summary>Rebuilds the production graph and clears the shared route cache.</summary>
        public static void InvalidateAll() => InvalidateAll(PortalGraphService.Instance, RouteCache.Shared);

        public static void InvalidateAll(PortalGraphService service, RouteCache routes)
        {
            service.Invalidate();
            routes.Clear();

            Invalidated?.Invoke();
        }
    }
}
