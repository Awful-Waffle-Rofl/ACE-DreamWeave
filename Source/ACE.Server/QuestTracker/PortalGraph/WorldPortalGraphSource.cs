using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Database.Extensions;
using ACE.Database.Models.World;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;

using Microsoft.EntityFrameworkCore;

namespace ACE.Server.QuestTracker.Portals
{
    /// <summary>
    /// A portal weenie (WeenieType 7). <see cref="DestCell"/> is its own Destination position (PositionType 2), or 0 for a
    /// portal that has none: such a row exists only when a placement of it is linked to a linkspot, whose position is the
    /// destination (<see cref="LinkedDestinationRow"/>).
    /// </summary>
    public sealed class PortalWeenieRow
    {
        public uint Wcid;
        public string Name;
        public uint DestCell;
        public int MinLevel;
        public int MaxLevel;
        public bool QuestGated;

        /// <summary>The QuestRestriction text (PropertyString 37), kept so the nav planner can tell which quest gates the portal. Null when the weenie has none.</summary>
        public string QuestName;

        /// <summary>PortalRealm (PropertyInt 9022), or null when the weenie has none.</summary>
        public int? DestRealm;

        /// <summary>PortalInstancing (PropertyInt 9021) is 1.</summary>
        public bool Ephemeral;

        /// <summary>ItemUseable (PropertyInt 16), or null when the weenie has none.</summary>
        public int? ItemUseable;

        /// <summary>PhysicsState (PropertyInt 93), or null when the weenie has none. With <see cref="ItemUseable"/> it marks an inert decoy (<see cref="PortalUsability"/>).</summary>
        public int? PhysicsState;

        public float DestX, DestY, DestZ;
    }

    /// <summary>One placed instance: a landblock_instance row (Realm 0) or a landblock_instance_realm row.</summary>
    public sealed class PlacementRow
    {
        public ushort Realm;

        /// <summary>The instance guid (landblock_instance.guid, or landblock_instance_realm.guid within <see cref="Realm"/>); a link names its parent by it.</summary>
        public uint Guid;
        public uint Wcid;
        public uint Cell;
        public float X, Y, Z;
    }

    /// <summary>
    /// Where a LINKED portal placement lands: the position of its linkspot child (a Generic weenie of class name
    /// portaldestination, linked from the placement by landblock_instance_link, or landblock_instance_link_realm in a realm).
    /// The server copies that position over the portal's Destination (Portal.SetLinkProperties), so it beats the weenie's own.
    /// One row per (<see cref="Realm"/>, <see cref="ParentGuid"/>): each placement of a weenie has its own link.
    /// </summary>
    public sealed class LinkedDestinationRow
    {
        public ushort Realm;
        public uint ParentGuid;
        public uint DestCell;
        public float X, Y, Z;
    }

    /// <summary>A generator profile that spawns a portal weenie.</summary>
    public sealed class GeneratorSpawnRow
    {
        public uint GeneratorWcid;
        public uint PortalWcid;

        /// <summary>The profile's own absolute spawn position, when it is a Specific profile that carries one.</summary>
        public bool HasSpecificPosition;
        public uint Cell;
        public float X, Y, Z;
    }

    /// <summary>An NPC emote with a TeleportTarget action to an absolute position.</summary>
    public sealed class NpcTeleportRow
    {
        public uint NpcWcid;
        public string Name;
        public uint DestCell;
        public bool Gated;
        public float DestX, DestY, DestZ;
    }

    /// <summary>Everything the graph is built from, as plain rows (so the builder is testable with no database).</summary>
    public sealed class PortalSourceRows
    {
        public List<PortalWeenieRow> Portals = new();
        public List<PlacementRow> Placements = new();
        public List<GeneratorSpawnRow> GeneratorSpawns = new();
        public List<NpcTeleportRow> NpcTeleports = new();

        /// <summary>The linkspot destination of each linked portal placement, by (realm, parent guid).</summary>
        public List<LinkedDestinationRow> LinkedDestinations = new();

        /// <summary>The realm table's default_strip_statics, per realm id (realm 0 excluded by the loader).</summary>
        public List<(ushort Realm, bool DefaultStripStatics)> RealmDefaults = new();

        /// <summary>EVERY realm_landblock_rule row, with its strip_statics value (a 0 row restores base content on a default-stripping realm).</summary>
        public List<(ushort Realm, ushort Landblock, bool StripStatics)> RealmRules = new();

        /// <summary>Every (realm, landblock) that has at least one landblock_instance_realm row of ANY weenie.</summary>
        public List<(ushort Realm, ushort Landblock)> OverlayLandblocks = new();

        public RealmContentRules ToRules() => new RealmContentRules(OverlayLandblocks, RealmRules, RealmDefaults);
    }

    public sealed class PortalSourceOptions
    {
        public bool IncludeGenerators = true;
        public bool IncludeNpcTeleports = true;
    }

    /// <summary>
    /// Builds the portal graph from the world database. Read-only, and it goes through WorldDbContext directly: it
    /// never touches the world entity cache (WorldDatabaseWithEntityCache), so building the graph neither warms nor
    /// disturbs it.
    ///
    /// Edge sources:
    ///   placed      portal weenies (weenie.type = 7) placed by landblock_instance, and by landblock_instance_realm for realm
    ///               overlays. A placement lands at its linkspot child when it has one (landblock_instance_link, or
    ///               landblock_instance_link_realm in a realm: the child is a Generic weenie of class name portaldestination in
    ///               the same landblock), else at the weenie's Destination position (PositionType 2);
    ///   generator   portal weenies spawned by a placed generator profile (placed only or Specific/Scatter/OnTop);
    ///   npc emote   placed NPCs whose emote has a TeleportTarget (type 99) action with an absolute destination.
    /// Gates come from the portal weenie: MinLevel (PropertyInt 86), MaxLevel (87), QuestRestriction (PropertyString 37),
    /// whose text is kept as the edge's QuestName.
    /// A placement with neither a linkspot nor a Destination position (a random portal) is skipped.
    /// An inert decoy portal (<see cref="PortalUsability.IsInertDecoy"/>: ItemUseable No and no ReportCollisions) makes no edge of any source.
    /// </summary>
    public sealed class WorldPortalGraphSource
    {
        private const int Portal = (int)WeenieType.Portal;
        private const uint TeleportTargetEmote = (uint)EmoteType.TeleportTarget;
        private const ushort NameProperty = (ushort)PropertyString.Name;

        private readonly Func<WorldDbContext> contextFactory;

        public WorldPortalGraphSource(Func<WorldDbContext> contextFactory = null)
        {
            this.contextFactory = contextFactory ?? (() => new WorldDbContext());
        }

        public PortalGraph Load(PortalSourceOptions options = null) => BuildGraph(ReadRows(), options);

        public PortalSourceRows ReadRows()
        {
            using var ctx = contextFactory();
            var rows = new PortalSourceRows();

            // 1. Portal weenies with a destination (one destination row each; the lowest id wins).
            var destinations = (from p in ctx.WeeniePropertiesPosition.AsNoTracking()
                                join w in ctx.Weenie.AsNoTracking() on p.ObjectId equals w.ClassId
                                where w.Type == Portal && p.PositionType == (ushort)PositionType.Destination
                                select new { p.Id, p.ObjectId, p.ObjCellId, p.OriginX, p.OriginY, p.OriginZ }).AsEnumerable()
                .GroupBy(x => x.ObjectId)
                .ToDictionary(g => g.Key, g => g.OrderBy(x => x.Id).First());

            // 1b. Portal weenies with NO destination of their own. A placement of one is still an edge when it is linked to a
            // linkspot (the server overwrites the Destination with the linkspot's position: Portal.SetLinkProperties).
            var linkOnlyWcids = ctx.Weenie.AsNoTracking().Where(w => w.Type == Portal).Select(w => w.ClassId).AsEnumerable()
                .Where(id => !destinations.ContainsKey(id))
                .ToHashSet();

            // 2. Generators that spawn a portal (only those with a Destination: a generator-spawned portal has no link).
            var portalWcids = destinations.Keys.ToHashSet();
            var allPortalWcids = portalWcids.Concat(linkOnlyWcids).ToList();
            var allPortalSet = allPortalWcids.ToHashSet();
            var generatorProfiles = ctx.WeeniePropertiesGenerator.AsNoTracking()
                .Select(g => new { g.ObjectId, g.WeenieClassId, g.WhereCreate, g.ObjCellId, g.OriginX, g.OriginY, g.OriginZ })
                .AsEnumerable()
                .Where(g => portalWcids.Contains(g.WeenieClassId)
                    && (g.WhereCreate & ((uint)RegenLocationType.OnTop | (uint)RegenLocationType.Scatter | (uint)RegenLocationType.Specific)) != 0)
                .ToList();

            foreach (var g in generatorProfiles)
            {
                var specific = (g.WhereCreate & (uint)RegenLocationType.Specific) != 0 && (g.ObjCellId ?? 0) > 0;
                rows.GeneratorSpawns.Add(new GeneratorSpawnRow
                {
                    GeneratorWcid = g.ObjectId,
                    PortalWcid = g.WeenieClassId,
                    HasSpecificPosition = specific,
                    Cell = g.ObjCellId ?? 0,
                    X = g.OriginX ?? 0,
                    Y = g.OriginY ?? 0,
                    Z = g.OriginZ ?? 0,
                });
            }

            // 3. NPC teleport emotes: action type 99 with an absolute destination, on a Use, Give or quest-flow emote.
            var teleports = (from a in ctx.WeeniePropertiesEmoteAction.AsNoTracking()
                             join e in ctx.WeeniePropertiesEmote.AsNoTracking() on a.EmoteId equals e.Id
                             where a.Type == TeleportTargetEmote && a.ObjCellId != null && a.ObjCellId > 0
                             select new { e.ObjectId, e.Category, e.Quest, DestCell = a.ObjCellId.Value, X = a.OriginX, Y = a.OriginY, Z = a.OriginZ }).AsEnumerable()
                .Select(t => new { t.ObjectId, t.DestCell, t.X, t.Y, t.Z, Include = EmoteTeleportIncluded(t.Category), Gated = EmoteTeleportGated(t.Category, t.Quest) })
                .Where(t => t.Include)
                .GroupBy(t => (t.ObjectId, t.DestCell))
                .Select(g => (g.Key.ObjectId, g.Key.DestCell, Gated: g.All(x => x.Gated), X: g.First().X ?? 0f, Y: g.First().Y ?? 0f, Z: g.First().Z ?? 0f))
                .ToList();

            var wantedWcids = allPortalWcids
                .Concat(rows.GeneratorSpawns.Select(g => g.GeneratorWcid))
                .Concat(teleports.Select(t => t.ObjectId))
                .Distinct()
                .ToList();

            // 4. Names and gates for the portal and NPC weenies.
            var nameAndGateIds = allPortalWcids.Concat(teleports.Select(t => t.ObjectId)).Distinct().ToList();

            var names = QueryableExtensions.QueryChunked(nameAndGateIds, chunk =>
                    ctx.WeeniePropertiesString.AsNoTracking().Where(s => s.Type == NameProperty && chunk.Contains(s.ObjectId))
                        .Select(s => new { s.ObjectId, s.Value }).ToList())
                .GroupBy(s => s.ObjectId).ToDictionary(g => g.Key, g => g.First().Value);

            var levels = QueryableExtensions.QueryChunked(allPortalWcids, chunk =>
                    ctx.WeeniePropertiesInt.AsNoTracking()
                        .Where(i => (i.Type == (ushort)PropertyInt.MinLevel || i.Type == (ushort)PropertyInt.MaxLevel
                            || i.Type == (ushort)PropertyInt.PortalInstancing || i.Type == (ushort)PropertyInt.PortalRealm
                            || i.Type == (ushort)PropertyInt.ItemUseable || i.Type == (ushort)PropertyInt.PhysicsState) && chunk.Contains(i.ObjectId))
                        .Select(i => new { i.ObjectId, i.Type, i.Value }).ToList())
                .ToLookup(i => i.ObjectId);

            var quests = QueryableExtensions.QueryChunked(allPortalWcids, chunk =>
                    ctx.WeeniePropertiesString.AsNoTracking()
                        .Where(s => s.Type == (ushort)PropertyString.QuestRestriction && chunk.Contains(s.ObjectId))
                        .Select(s => new { s.ObjectId, s.Value }).ToList())
                .Where(s => !string.IsNullOrWhiteSpace(s.Value))
                .GroupBy(s => s.ObjectId).ToDictionary(g => g.Key, g => g.First().Value);

            PortalWeenieRow PortalRow(uint wcid, uint destCell, float x, float y, float z)
            {
                var lv = levels[wcid].ToList();
                quests.TryGetValue(wcid, out var questName);
                return new PortalWeenieRow
                {
                    Wcid = wcid,
                    Name = names.TryGetValue(wcid, out var n) ? n : "",
                    DestCell = destCell,
                    MinLevel = lv.Where(v => v.Type == (ushort)PropertyInt.MinLevel).Select(v => v.Value).DefaultIfEmpty(0).Max(),
                    MaxLevel = lv.Where(v => v.Type == (ushort)PropertyInt.MaxLevel).Select(v => v.Value).DefaultIfEmpty(0).Max(),
                    QuestGated = questName != null,
                    QuestName = questName,
                    DestRealm = lv.Where(v => v.Type == (ushort)PropertyInt.PortalRealm).Select(v => (int?)v.Value).FirstOrDefault(),
                    Ephemeral = lv.Any(v => v.Type == (ushort)PropertyInt.PortalInstancing && v.Value == 1),
                    ItemUseable = lv.Where(v => v.Type == (ushort)PropertyInt.ItemUseable).Select(v => (int?)v.Value).FirstOrDefault(),
                    PhysicsState = lv.Where(v => v.Type == (ushort)PropertyInt.PhysicsState).Select(v => (int?)v.Value).FirstOrDefault(),
                    DestX = x,
                    DestY = y,
                    DestZ = z,
                };
            }

            foreach (var (wcid, dest) in destinations)
                rows.Portals.Add(PortalRow(wcid, dest.ObjCellId, dest.OriginX, dest.OriginY, dest.OriginZ));

            foreach (var t in teleports)
                rows.NpcTeleports.Add(new NpcTeleportRow
                {
                    NpcWcid = t.ObjectId,
                    Name = names.TryGetValue(t.ObjectId, out var n) ? n : "",
                    DestCell = t.DestCell,
                    Gated = t.Gated,
                    DestX = t.X,
                    DestY = t.Y,
                    DestZ = t.Z,
                });

            // 5. Placements: the base world, then the realm overlays.
            rows.Placements.AddRange(QueryableExtensions.QueryChunked(wantedWcids, chunk =>
                ctx.LandblockInstance.AsNoTracking().Where(li => chunk.Contains(li.WeenieClassId))
                    .Select(li => new PlacementRow { Realm = 0, Guid = li.Guid, Wcid = li.WeenieClassId, Cell = li.ObjCellId, X = li.OriginX, Y = li.OriginY, Z = li.OriginZ })
                    .ToList()));

            rows.Placements.AddRange(QueryableExtensions.QueryChunked(wantedWcids, chunk =>
                ctx.LandblockInstanceRealm.AsNoTracking().Where(li => chunk.Contains(li.WeenieClassId))
                    .Select(li => new PlacementRow { Realm = li.RealmId, Guid = li.Guid, Wcid = li.WeenieClassId, Cell = li.ObjCellId, X = li.OriginX, Y = li.OriginY, Z = li.OriginZ })
                    .ToList()));

            // 5b. Linked placements: a portal placement's linkspot child (same landblock, same realm) is where it lands. The
            // base rows come from landblock_instance_link; a realm's from landblock_instance_link_realm, whose child is a
            // landblock_instance_realm row of the SAME realm (guids repeat across realms, so the realm is part of every join).
            // The server walks a parent's links in order and each linkspot overwrites the Destination, so the last one wins.
            var portalPlacements = rows.Placements.Where(p => allPortalSet.Contains(p.Wcid)).ToList();
            var parentCells = portalPlacements.ToDictionary(p => (p.Realm, p.Guid), p => p.Cell);
            const int Generic = (int)WeenieType.Generic;

            var baseLinks = QueryableExtensions.QueryChunked(portalPlacements.Where(p => p.Realm == 0).Select(p => p.Guid).Distinct().ToList(), chunk =>
                    (from l in ctx.LandblockInstanceLink.AsNoTracking()
                     join c in ctx.LandblockInstance.AsNoTracking() on l.ChildGuid equals c.Guid
                     join w in ctx.Weenie.AsNoTracking() on c.WeenieClassId equals w.ClassId
                     where chunk.Contains(l.ParentGuid) && w.Type == Generic
                     select new { Realm = (ushort)0, l.Id, l.ParentGuid, l.ChildGuid, w.ClassName, c.ObjCellId, c.OriginX, c.OriginY, c.OriginZ }).ToList());

            var realmPlacementGuids = portalPlacements.Where(p => p.Realm != 0).Select(p => p.Guid).Distinct().ToList();
            var realmLinks = QueryableExtensions.QueryChunked(realmPlacementGuids, chunk =>
                    (from l in ctx.LandblockInstanceLinkRealm.AsNoTracking()
                     join c in ctx.LandblockInstanceRealm.AsNoTracking() on new { l.RealmId, Guid = l.ChildGuid } equals new { c.RealmId, c.Guid }
                     join w in ctx.Weenie.AsNoTracking() on c.WeenieClassId equals w.ClassId
                     where chunk.Contains(l.ParentGuid) && w.Type == Generic
                     select new { Realm = l.RealmId, Id = (uint)0, l.ParentGuid, l.ChildGuid, w.ClassName, c.ObjCellId, c.OriginX, c.OriginY, c.OriginZ }).ToList());

            rows.LinkedDestinations.AddRange(ResolveLinkedDestinations(
                baseLinks.Concat(realmLinks).Select(l => new LinkCandidate
                {
                    Realm = l.Realm, LinkId = l.Id, ParentGuid = l.ParentGuid, ChildGuid = l.ChildGuid, ChildClassName = l.ClassName,
                    ChildCell = l.ObjCellId, X = l.OriginX, Y = l.OriginY, Z = l.OriginZ,
                }),
                parentCells));

            // A portal with no destination of its own only matters when some placement of it is linked.
            var linkedKeys = rows.LinkedDestinations.Select(l => (l.Realm, l.ParentGuid)).ToHashSet();

            foreach (var wcid in portalPlacements.Where(p => linkOnlyWcids.Contains(p.Wcid) && linkedKeys.Contains((p.Realm, p.Guid))).Select(p => p.Wcid).Distinct().OrderBy(w => w))
                rows.Portals.Add(PortalRow(wcid, 0, 0, 0, 0));

            // 6. The realm content configuration, read exactly as the server's loader reads it: EVERY landblock rule
            // (a strip_statics = 0 row restores base content on a default-stripping realm), every realm's default, and
            // every landblock a realm has authored rows for (any weenie: the loader replaces base rows on any row).
            rows.RealmRules.AddRange(ctx.RealmLandblockRule.AsNoTracking()
                .Select(r => new { r.RealmId, r.Landblock, r.StripStatics }).AsEnumerable()
                .Select(r => (r.RealmId, r.Landblock, r.StripStatics)));

            rows.RealmDefaults.AddRange(ctx.Realm.AsNoTracking()
                .Select(r => new { r.Id, r.DefaultStripStatics }).AsEnumerable()
                .Where(r => r.Id != 0)
                .Select(r => (r.Id, r.DefaultStripStatics)));

            rows.OverlayLandblocks.AddRange(ctx.LandblockInstanceRealm.AsNoTracking()
                .Select(r => new { r.RealmId, r.ObjCellId }).AsEnumerable()
                .Select(r => (r.RealmId, (ushort)(r.ObjCellId >> 16))).Distinct());

            return rows;
        }

        /// <summary>One link row joined to its child instance and the child weenie's class name, before the linkspot rules are applied.</summary>
        internal sealed class LinkCandidate
        {
            public ushort Realm;

            /// <summary>landblock_instance_link.id for a base link (the order the server walks them in); 0 for a realm link, which has no id.</summary>
            public uint LinkId;
            public uint ParentGuid;
            public uint ChildGuid;
            public string ChildClassName;
            public uint ChildCell;
            public float X, Y, Z;
        }

        /// <summary>
        /// The linkspot rules of the server's link activation (WorldObject.ActivateLinks, WorldObject.IsLinkSpot, Portal.SetLinkProperties),
        /// as a pure function: a link counts when its child is a linkspot (class name portaldestination) in the SAME landblock as
        /// its parent (the server resolves a parent's links only among that landblock's rows), and a parent with several linkspots
        /// ends at the last one it walks. <paramref name="parentCells"/> maps (realm, guid) to the parent placement's cell.
        /// </summary>
        internal static List<LinkedDestinationRow> ResolveLinkedDestinations(IEnumerable<LinkCandidate> candidates, IReadOnlyDictionary<(ushort, uint), uint> parentCells)
        {
            var result = new List<LinkedDestinationRow>();

            foreach (var group in candidates
                .Where(l => string.Equals(l.ChildClassName, "portaldestination", StringComparison.Ordinal)
                    && parentCells.TryGetValue((l.Realm, l.ParentGuid), out var parentCell) && (parentCell >> 16) == (l.ChildCell >> 16))
                .GroupBy(l => (l.Realm, l.ParentGuid)))
            {
                var last = group.OrderBy(l => l.LinkId).ThenBy(l => l.ChildGuid).Last();
                result.Add(new LinkedDestinationRow { Realm = last.Realm, ParentGuid = last.ParentGuid, DestCell = last.ChildCell, X = last.X, Y = last.Y, Z = last.Z });
            }

            return result;
        }

        /// <summary>Only a direct Use, a Give, or a quest-flow emote is a way a player can trigger a teleport.</summary>
        internal static bool EmoteTeleportIncluded(uint category) => category switch
        {
            (uint)EmoteCategory.Use => true,
            (uint)EmoteCategory.Give => true,
            (uint)EmoteCategory.QuestSuccess => true,
            (uint)EmoteCategory.QuestFailure => true,
            (uint)EmoteCategory.TestSuccess => true,
            (uint)EmoteCategory.TestFailure => true,
            (uint)EmoteCategory.EventSuccess => true,
            (uint)EmoteCategory.GotoSet => true,
            _ => false,
        };

        /// <summary>
        /// A plain Use emote with no quest is open to anyone. Everything else sits behind an item hand-in or a quest
        /// state. (GotoSet's Quest column names a jump target, not a quest, but a GotoSet is only reached from another
        /// emote's branch, so it is flow-gated just the same.)
        /// </summary>
        internal static bool EmoteTeleportGated(uint category, string quest) =>
            !(category == (uint)EmoteCategory.Use && string.IsNullOrWhiteSpace(quest));

        /// <summary>Pure: rows in, graph out.</summary>
        public static PortalGraph BuildGraph(PortalSourceRows rows, PortalSourceOptions options = null)
        {
            options ??= new PortalSourceOptions();

            // An inert decoy (a destroyed-portal prop: unusable and no collision report) keeps its Destination but leads nowhere, so it
            // is dropped here, before any edge source sees it: placed, generator-spawned and unplaced alike.
            var usable = rows.Portals.Where(p => !PortalUsability.IsInertDecoy(p.ItemUseable, p.PhysicsState)).ToList();
            var portals = usable.ToDictionary(p => p.Wcid);
            var placementsByWcid = rows.Placements.ToLookup(p => p.Wcid);
            var edges = new List<PortalEdge>();
            var placedPortalWcids = new HashSet<uint>();

            // Each placement has its own link: one weenie placed in 13 landblocks lands in 13 different linkspots.
            var links = new Dictionary<(ushort, uint), LinkedDestinationRow>();
            foreach (var l in rows.LinkedDestinations)
                links[(l.Realm, l.ParentGuid)] = l;

            PortalEdge MakePortalEdge(PortalWeenieRow p, ushort realm, uint cell, float x, float y, float z, PortalEdgeSource source, uint? ownerCell = null, LinkedDestinationRow link = null) =>
                link == null
                    ? new PortalEdge(cell, x, y, z, (ushort)(p.DestCell >> 16), p.DestCell, p.Wcid, p.Name, p.MinLevel, p.MaxLevel, p.QuestGated, realm, source,
                        p.DestRealm, p.Ephemeral, p.DestX, p.DestY, p.DestZ, (ushort)((ownerCell ?? cell) >> 16), p.QuestName)
                    : new PortalEdge(cell, x, y, z, (ushort)(link.DestCell >> 16), link.DestCell, p.Wcid, p.Name, p.MinLevel, p.MaxLevel, p.QuestGated, realm, source,
                        p.DestRealm, p.Ephemeral, link.X, link.Y, link.Z, (ushort)((ownerCell ?? cell) >> 16), p.QuestName);

            foreach (var p in usable)
                foreach (var pl in placementsByWcid[p.Wcid])
                {
                    links.TryGetValue((pl.Realm, pl.Guid), out var link);

                    if (link == null && p.DestCell == 0)
                        continue; // no linkspot and no Destination of its own: nowhere to land

                    edges.Add(MakePortalEdge(p, pl.Realm, pl.Cell, pl.X, pl.Y, pl.Z, PortalEdgeSource.Placed, link: link));
                    placedPortalWcids.Add(p.Wcid);
                }

            if (options.IncludeGenerators)
            {
                var seen = new HashSet<(ushort, uint, float, float, float, uint)>();
                foreach (var g in rows.GeneratorSpawns)
                {
                    if (!portals.TryGetValue(g.PortalWcid, out var p) || g.GeneratorWcid == g.PortalWcid || p.DestCell == 0)
                        continue;

                    foreach (var pl in placementsByWcid[g.GeneratorWcid])
                    {
                        var cell = g.HasSpecificPosition ? g.Cell : pl.Cell;
                        var x = g.HasSpecificPosition ? g.X : pl.X;
                        var y = g.HasSpecificPosition ? g.Y : pl.Y;
                        var z = g.HasSpecificPosition ? g.Z : pl.Z;

                        if (!seen.Add((pl.Realm, cell, x, y, z, p.Wcid)))
                            continue;

                        edges.Add(MakePortalEdge(p, pl.Realm, cell, x, y, z, PortalEdgeSource.Generator, pl.Cell));
                        placedPortalWcids.Add(p.Wcid);
                    }
                }
            }

            if (options.IncludeNpcTeleports)
            {
                var seen = new HashSet<(ushort, uint, float, float, float, uint)>();
                foreach (var t in rows.NpcTeleports)
                    foreach (var pl in placementsByWcid[t.NpcWcid])
                    {
                        if (!seen.Add((pl.Realm, pl.Cell, pl.X, pl.Y, pl.Z, t.DestCell)))
                            continue;

                        edges.Add(new PortalEdge(pl.Cell, pl.X, pl.Y, pl.Z, (ushort)(t.DestCell >> 16), t.DestCell, t.NpcWcid, t.Name,
                            0, 0, t.Gated, pl.Realm, PortalEdgeSource.NpcEmote, null, false, t.DestX, t.DestY, t.DestZ));
                    }
            }

            var unplaced = usable
                .Where(p => p.DestCell != 0 && !placedPortalWcids.Contains(p.Wcid))
                .Select(p => new UnplacedPortal(p.Wcid, p.Name, (ushort)(p.DestCell >> 16)));

            return PortalGraph.Build(edges, unplaced, rows.ToRules());
        }
    }
}
