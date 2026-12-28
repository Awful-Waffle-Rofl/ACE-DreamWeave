using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;

using ACE.Database.Models.World;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using Microsoft.EntityFrameworkCore;

namespace ACE.Server.QuestTracker
{
    /// <summary>
    /// The world database behind <see cref="IWcidPlacementRows"/>. <c>landblock_instance</c> has no index on weenie_class_id, so one read by wcid is a
    /// full table scan (about 43 ms on the retail world), and a generator expansion can ask about hundreds of generators. So the generator side is read
    /// ONCE, as a snapshot: every generator profile row (one scan of weenie_properties_generator), and every placed row of every generator weenie
    /// (one pass each over landblock_instance and landblock_instance_realm, semi-joined to the generators). Questions about a generator, or about what creates
    /// a wcid, are then answered from memory; only the placed rows of the asked wcid itself (when it is not a generator) are read by wcid, two queries.
    /// The snapshot also holds the event name that gates each event-typed generator (<see cref="EventGate"/>): names only, never an event's state, which is read live at lookup time (<see cref="GeneratorEventGate"/>).
    /// <see cref="Reset"/> forgets the snapshot (a portal-content change: <c>@clearcache</c>, <c>/reload-realms</c>). Thread-safe; a failed load is not remembered.
    /// </summary>
    internal sealed class WorldDatabaseWcidRows : IWcidPlacementRows
    {
        public static readonly WorldDatabaseWcidRows Shared = new(() => new WorldDbContext());

        private sealed class Snapshot
        {
            public readonly Dictionary<uint, List<GeneratorProfileRow>> CreatedBy = new();
            public readonly Dictionary<uint, List<PlacedSite>> GeneratorSites = new();
            public readonly HashSet<uint> GeneratorIds = new();
            public readonly Dictionary<uint, string> EventGates = new();

            /// <summary>The placements <see cref="PrimeDirect"/> read, empty lists included.</summary>
            public readonly ConcurrentDictionary<uint, List<PlacedSite>> Primed = new();
        }

        private readonly Func<WorldDbContext> context;
        private Lazy<Snapshot> snapshot;
        private int queries;

        public WorldDatabaseWcidRows(Func<WorldDbContext> context)
        {
            this.context = context ?? throw new ArgumentNullException(nameof(context));
            snapshot = NewSnapshot();
        }

        /// <summary>Database queries issued since construction (a read of the snapshot counts its five). For measurements and tests.</summary>
        internal int QueryCount => Volatile.Read(ref queries);

        /// <summary>Forget the snapshot; the next question loads it again.</summary>
        public void Reset() => Volatile.Write(ref snapshot, NewSnapshot());

        private Lazy<Snapshot> NewSnapshot() => new(Load, LazyThreadSafetyMode.PublicationOnly);

        /// <summary>
        /// <see cref="Direct"/> for many wcids at once: one query of landblock_instance and one of landblock_instance_realm for all of them
        /// (weenie_Class_Id has no index on the first, so one read per wcid costs a table scan each). Kept until <see cref="Reset"/>.
        /// </summary>
        public void PrimeDirect(IReadOnlyCollection<uint> wcids)
        {
            var snap = Volatile.Read(ref snapshot).Value;
            var wanted = wcids.Where(w => !snap.GeneratorIds.Contains(w) && !snap.Primed.ContainsKey(w)).Distinct().ToList();

            if (wanted.Count == 0)
                return;

            using var ctx = context();
            Interlocked.Add(ref queries, 2);

            var baseRows = ctx.LandblockInstance.AsNoTracking().Where(i => wanted.Contains(i.WeenieClassId))
                .Select(i => new { i.WeenieClassId, i.ObjCellId, i.OriginX, i.OriginY, i.OriginZ, i.AnglesX, i.AnglesY, i.AnglesZ, i.AnglesW }).ToList();

            var realmRows = ctx.LandblockInstanceRealm.AsNoTracking().Where(i => wanted.Contains(i.WeenieClassId) && i.RealmId <= ACE.Server.Realms.LandblockRealmList.MaxRealmId)
                .Select(i => new { i.WeenieClassId, i.RealmId, i.ObjCellId, i.OriginX, i.OriginY, i.OriginZ, i.AnglesX, i.AnglesY, i.AnglesZ, i.AnglesW }).ToList();

            var found = wanted.ToDictionary(w => w, _ => new List<PlacedSite>());

            foreach (var i in baseRows)
                found[i.WeenieClassId].Add(Site(i.ObjCellId, i.OriginX, i.OriginY, i.OriginZ, null, i.AnglesX, i.AnglesY, i.AnglesZ, i.AnglesW));

            foreach (var i in realmRows)
                found[i.WeenieClassId].Add(Site(i.ObjCellId, i.OriginX, i.OriginY, i.OriginZ, i.RealmId, i.AnglesX, i.AnglesY, i.AnglesZ, i.AnglesW));

            foreach (var (wcid, sites) in found)
                snap.Primed[wcid] = sites;
        }

        public IReadOnlyList<PlacedSite> Direct(uint wcid)
        {
            var snap = Volatile.Read(ref snapshot).Value;

            if (snap.GeneratorIds.Contains(wcid))
                return snap.GeneratorSites.TryGetValue(wcid, out var known) ? known : new List<PlacedSite>();

            if (snap.Primed.TryGetValue(wcid, out var primed))
                return primed;

            using var ctx = context();
            Interlocked.Add(ref queries, 2);

            var baseRows = ctx.LandblockInstance.AsNoTracking().Where(i => i.WeenieClassId == wcid)
                .Select(i => new { i.ObjCellId, i.OriginX, i.OriginY, i.OriginZ, i.AnglesX, i.AnglesY, i.AnglesZ, i.AnglesW }).ToList();

            var realmRows = ctx.LandblockInstanceRealm.AsNoTracking().Where(i => i.WeenieClassId == wcid && i.RealmId <= ACE.Server.Realms.LandblockRealmList.MaxRealmId)
                .Select(i => new { i.RealmId, i.ObjCellId, i.OriginX, i.OriginY, i.OriginZ, i.AnglesX, i.AnglesY, i.AnglesZ, i.AnglesW }).ToList();

            return baseRows.Select(i => Site(i.ObjCellId, i.OriginX, i.OriginY, i.OriginZ, null, i.AnglesX, i.AnglesY, i.AnglesZ, i.AnglesW))
                .Concat(realmRows.Select(i => Site(i.ObjCellId, i.OriginX, i.OriginY, i.OriginZ, i.RealmId, i.AnglesX, i.AnglesY, i.AnglesZ, i.AnglesW)))
                .ToList();
        }

        public string EventGate(uint generator)
            => Volatile.Read(ref snapshot).Value.EventGates.TryGetValue(generator, out var e) ? e : null;

        public IReadOnlyList<GeneratorProfileRow> ProfilesCreating(uint wcid)
            => Volatile.Read(ref snapshot).Value.CreatedBy.TryGetValue(wcid, out var list) ? list : Array.Empty<GeneratorProfileRow>();

        private Snapshot Load()
        {
            var snap = new Snapshot();

            using var ctx = context();
            Interlocked.Add(ref queries, 5);

            // Every profile row, in the order GetGeneratorProfilesCreating gives (generator, then row), so a wcid's list is the same as that method's.
            foreach (var g in ctx.WeeniePropertiesGenerator.AsNoTracking().OrderBy(g => g.ObjectId).ThenBy(g => g.Id).ToList())
            {
                snap.GeneratorIds.Add(g.ObjectId);

                if (!snap.CreatedBy.TryGetValue(g.WeenieClassId, out var list))
                    snap.CreatedBy[g.WeenieClassId] = list = new List<GeneratorProfileRow>();

                list.Add(WorldWcidPlacements.ProfileRow(g));
            }

            void Add(uint wcid, PlacedSite site)
            {
                if (!snap.GeneratorSites.TryGetValue(wcid, out var list))
                    snap.GeneratorSites[wcid] = list = new List<PlacedSite>();

                list.Add(site);
            }

            foreach (var i in ctx.LandblockInstance.AsNoTracking().Where(i => ctx.WeeniePropertiesGenerator.Any(g => g.ObjectId == i.WeenieClassId))
                .Select(i => new { i.WeenieClassId, i.ObjCellId, i.OriginX, i.OriginY, i.OriginZ, i.AnglesX, i.AnglesY, i.AnglesZ, i.AnglesW }).ToList())
                Add(i.WeenieClassId, Site(i.ObjCellId, i.OriginX, i.OriginY, i.OriginZ, null, i.AnglesX, i.AnglesY, i.AnglesZ, i.AnglesW));

            // A realm id past the last real one cannot name an instance (InstanceIDFromVars throws): drop the row, as the direct lookup does.
            foreach (var i in ctx.LandblockInstanceRealm.AsNoTracking().Where(i => i.RealmId <= ACE.Server.Realms.LandblockRealmList.MaxRealmId && ctx.WeeniePropertiesGenerator.Any(g => g.ObjectId == i.WeenieClassId))
                .Select(i => new { i.WeenieClassId, i.RealmId, i.ObjCellId, i.OriginX, i.OriginY, i.OriginZ, i.AnglesX, i.AnglesY, i.AnglesZ, i.AnglesW }).ToList())
                Add(i.WeenieClassId, Site(i.ObjCellId, i.OriginX, i.OriginY, i.OriginZ, i.RealmId, i.AnglesX, i.AnglesY, i.AnglesZ, i.AnglesW));

            // The generators an event gates: GeneratorTimeType Event, with a GeneratorEvent name (one without a name is never gated: CheckEventStatus returns first).
            var eventTyped = new HashSet<uint>(ctx.WeeniePropertiesInt.AsNoTracking()
                .Where(p => p.Type == (ushort)PropertyInt.GeneratorTimeType && p.Value == (int)GeneratorTimeType.Event).Select(p => p.ObjectId).ToList());

            foreach (var p in ctx.WeeniePropertiesString.AsNoTracking().Where(p => p.Type == (ushort)PropertyString.GeneratorEvent).Select(p => new { p.ObjectId, p.Value }).ToList())
                if (eventTyped.Contains(p.ObjectId) && snap.GeneratorIds.Contains(p.ObjectId) && !string.IsNullOrEmpty(p.Value))
                    snap.EventGates[p.ObjectId] = p.Value;

            return snap;
        }

        /// <summary>A placed row with its rotation; an all-zero quaternion (a row that never had angles) is the identity.</summary>
        internal static PlacedSite Site(uint cell, float x, float y, float z, ushort? realm, float ax, float ay, float az, float aw)
        {
            var q = new Quaternion(ax, ay, az, aw);
            return new PlacedSite(new WcidPlacement(cell, x, y, z, realm), q.LengthSquared() < 1e-6f ? Quaternion.Identity : Quaternion.Normalize(q));
        }
    }
}
