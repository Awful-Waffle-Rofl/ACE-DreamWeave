using System;
using System.Collections.Generic;
using System.Linq;

namespace ACE.Server.QuestTracker.Portals
{
    /// <summary>
    /// The portal graph: every directed placement-to-landblock edge, plus the portal weenies that have a destination
    /// but no placement. Immutable once built, so one instance is shared by every reader with no locking.
    ///
    /// One edge list per realm, following the server's own loader (WorldDatabaseWithEntityCache
    /// .GetCachedInstancesByLandblock(landblock, realm)) for every base landblock: realm 0 sees the base edges; in another
    /// realm, authored landblock_instance_realm rows replace the base rows; else a realm_landblock_rule row decides in
    /// both directions; else the realm's default_strip_statics decides; else base content is inherited. See
    /// <see cref="RealmContentRules"/>.
    /// </summary>
    public sealed class PortalGraph
    {
        private readonly IReadOnlyList<PortalEdge> baseEdges;
        private readonly Dictionary<ushort, IReadOnlyList<PortalEdge>> realmEdges;
        private readonly Dictionary<ushort, List<UnplacedPortal>> unplacedByDest;

        private PortalGraph(IReadOnlyList<PortalEdge> all, IReadOnlyList<PortalEdge> baseEdges,
            Dictionary<ushort, IReadOnlyList<PortalEdge>> realmEdges, IReadOnlyList<UnplacedPortal> unplaced, RealmContentRules rules)
        {
            Rules = rules;
            AllEdges = all;
            this.baseEdges = baseEdges;
            this.realmEdges = realmEdges;
            Unplaced = unplaced;
            unplacedByDest = unplaced.GroupBy(u => u.DestLandblock).ToDictionary(g => g.Key, g => g.ToList());
        }

        /// <summary>The realm content configuration this graph was built with: which base placements each realm keeps.</summary>
        public RealmContentRules Rules { get; }

        /// <summary>Every edge as given, across all realms.</summary>
        public IReadOnlyList<PortalEdge> AllEdges { get; }

        public IReadOnlyList<UnplacedPortal> Unplaced { get; }

        public int EdgeCount => AllEdges.Count;

        private IReadOnlyCollection<string> questGateNames;

        /// <summary>The distinct QuestRestriction texts that gate an edge (ordinal), for asking a player which gates they pass. Computed once.</summary>
        public IReadOnlyCollection<string> QuestGateNames =>
            questGateNames ??= AllEdges.Where(e => e.QuestGated && e.QuestName != null).Select(e => e.QuestName).Distinct(StringComparer.Ordinal).ToList();

        /// <summary>Distinct landblocks that appear as the source or the destination of any edge.</summary>
        public int LandblockCount =>
            AllEdges.SelectMany(e => new[] { e.SourceLandblock, e.DestLandblock }).Distinct().Count();

        public static PortalGraph Empty { get; } = Build(Array.Empty<PortalEdge>(), Array.Empty<UnplacedPortal>());

        public static PortalGraph Build(IEnumerable<PortalEdge> edges, IEnumerable<UnplacedPortal> unplaced, RealmContentRules rules = null)
        {
            rules ??= RealmContentRules.None;
            var all = (edges ?? Enumerable.Empty<PortalEdge>()).ToList();
            var baseList = all.Where(e => e.Realm == 0).ToList();

            var overlayEdges = all.Where(e => e.Realm != 0)
                .GroupBy(e => e.Realm)
                .ToDictionary(g => g.Key, g => g.ToList());

            var realmEdges = new Dictionary<ushort, IReadOnlyList<PortalEdge>>();
            foreach (var realm in overlayEdges.Keys.Union(rules.Realms).Where(r => r != 0))
            {
                var overlay = overlayEdges.TryGetValue(realm, out var o) ? o : new List<PortalEdge>();
                var overlaySources = overlay.Select(e => e.RealmKeyLandblock).ToHashSet(); // an overlay edge is an overlay row
                var kept = baseList.Where(e => !overlaySources.Contains(e.RealmKeyLandblock) && rules.KeepsBase(realm, e.RealmKeyLandblock));
                realmEdges[realm] = kept.Concat(overlay).ToList();
            }

            return new PortalGraph(all, baseList, realmEdges, (unplaced ?? Enumerable.Empty<UnplacedPortal>()).ToList(), rules);
        }

        /// <summary>The edges a player in <paramref name="realm"/> can use.</summary>
        public IReadOnlyList<PortalEdge> EdgesForRealm(ushort realm) =>
            realmEdges.TryGetValue(realm, out var list) ? list : baseEdges;

        /// <summary>Unplaced portal weenies (gem, recall or spell only) whose destination is this landblock.</summary>
        public IReadOnlyList<UnplacedPortal> UnplacedTo(ushort landblock) =>
            unplacedByDest.TryGetValue(landblock, out var list) ? list : (IReadOnlyList<UnplacedPortal>)Array.Empty<UnplacedPortal>();
    }
}
