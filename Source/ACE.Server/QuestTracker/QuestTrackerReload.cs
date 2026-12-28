using System;
using System.Threading;

using ACE.Server.QuestTracker.Portals;

namespace ACE.Server.QuestTracker
{
    /// <summary>
    /// What a change of portal content or of the guide catalog must do beyond swapping the data: new portal content does not otherwise
    /// reach a built graph until restart, a cached route can name a portal that no longer exists, a cached wcid placement can be
    /// stale, and every live tracker must look at the new data.
    ///
    /// ONE entry point: <see cref="PortalGraphCaches.InvalidateAll()"/> drops the graph and the route cache and raises
    /// <see cref="PortalGraphCaches.Invalidated"/>; this class answers that event by bumping <see cref="Epoch"/> (and
    /// <see cref="WorldWcidPlacements"/> clears itself on the same event). <c>@clearcache</c>, <c>/reload-realms</c> and the guide reload
    /// all go through it, so none of them can leave a live tracker on the old pin.
    ///
    /// "Mark every live tracker dirty" is an epoch, not a registry of trackers: each <see cref="QuestTrackerFeed"/> compares the
    /// epoch it last saw with <see cref="Epoch"/> on its own tick and re-evaluates (and re-resolves its pin) when it changed. Nothing
    /// holds a reference to a feed, so a feed that ends with its session costs nothing here.
    /// </summary>
    public static class QuestTrackerReload
    {
        private static int epoch;

        static QuestTrackerReload()
        {
            PortalGraphCaches.Invalidated += OnPortalContentChanged;
        }

        public static int Epoch => Volatile.Read(ref epoch);

        /// <summary>Every live tracker re-evaluates and re-resolves its pin on its next tick.</summary>
        public static void OnPortalContentChanged() => Interlocked.Increment(ref epoch);

        /// <summary>
        /// Called after the guide catalog has been swapped. It is the same invalidation as <c>@clearcache</c>. The targets default to the
        /// live process-wide ones; a test passes its own, and a <paramref name="placements"/> of its own is cleared as well.
        /// </summary>
        public static void OnCatalogReloaded(PortalGraphService graph = null, RouteCache routes = null, WorldWcidPlacements placements = null)
        {
            PortalGraphCaches.InvalidateAll(graph ?? PortalGraphService.Instance, routes ?? RouteCache.Shared);
            placements?.Clear();
        }
    }
}
