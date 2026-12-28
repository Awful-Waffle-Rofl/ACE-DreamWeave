using System;
using System.Collections.Concurrent;
using System.Threading;

namespace ACE.Server.QuestTracker.Portals
{
    /// <summary>
    /// Global route cache keyed by (target landblock, target realm, player SpaceKey). Cleared by PortalGraphCaches.InvalidateAll (@clearcache, /reload-realms). An
    /// entry built from a different graph instance than the one asked about is recomputed, so a rebuilt graph can never
    /// serve stale routes.
    /// </summary>
    public sealed class RouteCache
    {
        private readonly ConcurrentDictionary<(ushort Target, ushort Realm, SpaceKey Space), RouteSearchResult> cache = new();
        private long searches;

        /// <summary>The process-wide cache the quest pin uses.</summary>
        public static RouteCache Shared { get; } = new RouteCache();

        /// <summary>How many times the finder actually ran (a cache hit does not count).</summary>
        public long SearchCount => Interlocked.Read(ref searches);

        public int Count => cache.Count;

        public RouteSearchResult GetOrFind(PortalGraph graph, ushort targetLandblock, ushort realm, SpaceKey from, Func<ushort, bool> isDungeon)
        {
            var key = (targetLandblock, realm, from);
            if (cache.TryGetValue(key, out var hit) && ReferenceEquals(hit.Graph, graph))
                return hit;

            Interlocked.Increment(ref searches);
            var result = RouteFinder.Find(graph, targetLandblock, realm, from, isDungeon);
            cache[key] = result;
            return result;
        }

        public void Clear() => cache.Clear();
    }
}
