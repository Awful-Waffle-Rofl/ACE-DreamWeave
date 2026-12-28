using System.Collections.Generic;
using System.Linq;

namespace ACE.Server.QuestTracker.Portals
{
    /// <summary>
    /// The realm content configuration that decides which base placements a realm inherits, resolved in the loader's
    /// own order (WorldDatabaseWithEntityCache.GetCachedInstancesByLandblock(landblock, realmId)):
    ///   1. realm 0 is the base world and keeps everything;
    ///   2. the realm has authored override rows for the landblock (of ANY weenie, not only portals): they replace the base rows;
    ///   3. a realm_landblock_rule row exists for the pair: its strip_statics decides, in both directions;
    ///   4. otherwise the realm's default_strip_statics;
    ///   5. no realm row at all: base content.
    /// </summary>
    public sealed class RealmContentRules
    {
        private readonly HashSet<(ushort Realm, ushort Landblock)> overlay;
        private readonly Dictionary<(ushort Realm, ushort Landblock), bool> rules;
        private readonly Dictionary<ushort, bool> defaults;

        public static RealmContentRules None { get; } = new RealmContentRules(null, null, null);

        public RealmContentRules(IEnumerable<(ushort Realm, ushort Landblock)> overlayLandblocks,
            IEnumerable<(ushort Realm, ushort Landblock, bool StripStatics)> landblockRules,
            IEnumerable<(ushort Realm, bool DefaultStripStatics)> realmDefaults)
        {
            overlay = (overlayLandblocks ?? Enumerable.Empty<(ushort, ushort)>()).ToHashSet();
            rules = new Dictionary<(ushort, ushort), bool>();
            foreach (var r in landblockRules ?? Enumerable.Empty<(ushort, ushort, bool)>())
                rules[(r.Item1, r.Item2)] = r.Item3;
            defaults = new Dictionary<ushort, bool>();
            foreach (var d in realmDefaults ?? Enumerable.Empty<(ushort, bool)>())
                defaults[d.Item1] = d.Item2;
        }

        /// <summary>Every realm id that appears in any rule, overlay or default.</summary>
        public IEnumerable<ushort> Realms =>
            overlay.Select(o => o.Realm).Concat(rules.Keys.Select(k => k.Realm)).Concat(defaults.Keys).Distinct();

        /// <summary>True when base placements in <paramref name="landblock"/> exist in <paramref name="realm"/>.</summary>
        public bool KeepsBase(ushort realm, ushort landblock)
        {
            if (realm == 0)
                return true;

            if (overlay.Contains((realm, landblock)))
                return false; // the realm's own rows replace the base rows (they are added back as overlay edges)

            if (rules.TryGetValue((realm, landblock), out var strip))
                return !strip;

            return !(defaults.TryGetValue(realm, out var def) && def);
        }
    }
}
