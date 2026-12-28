using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using ACE.Entity;
using ACE.Server.QuestTracker.Portals;

using log4net;

namespace ACE.Server.QuestTracker
{
    /// <summary>
    /// A placed instance of a weenie class: its cell and landblock-local position. <paramref name="Realm"/> is null for a base
    /// landblock_instance row (it is present wherever the base content loads, so the pin takes the player's own instance) and the
    /// realm id for a landblock_instance_realm row (it exists only in that realm's persistent instance). <paramref name="Via"/> is 0 for a row placed
    /// with the wcid itself, and the wcid of the generator whose profile creates it for a spawn place found through a generator
    /// (<see cref="GeneratorPlacementExpansion"/>): callers that rank copies keep each source apart.
    /// </summary>
    public readonly record struct WcidPlacement(uint Cell, float X, float Y, float Z, ushort? Realm = null, uint Via = 0);

    /// <summary>Where a wcid is placed in the world. The production source reads the world database off the player's tick.</summary>
    public interface IWcidPlacements
    {
        /// <summary>False while the answer is still loading; the pin is then pending, not absent.</summary>
        bool TryGet(uint wcid, out IReadOnlyList<WcidPlacement> placements);

        /// <summary>
        /// Loads many wcids together, on the calling thread (never the world's): each then answers at once. Throws when the load as a whole
        /// failed. A seam default: a source that answers at once has nothing to load.
        /// </summary>
        void Prime(IReadOnlyCollection<uint> wcids) { }

        /// <summary>
        /// <see cref="TryGet(uint, out IReadOnlyList{WcidPlacement})"/>, also saying whether the placements are the event-only FALLBACK: every place the wcid has hangs under an
        /// event-gated generator whose event is not running (see <see cref="GeneratorPlacementExpansion"/>), so nothing of it spawns now. A seam default: a source that does
        /// not know about events says false.
        /// </summary>
        bool TryGet(uint wcid, out IReadOnlyList<WcidPlacement> placements, out bool eventOnly)
        {
            eventOnly = false;
            return TryGet(wcid, out placements);
        }
    }

    /// <summary>
    /// Production <see cref="IWcidPlacements"/>: the first ask for a wcid starts a background query of landblock_instance (and of the generators that
    /// create the wcid, <see cref="GeneratorPlacementExpansion"/>) and answers
    /// "still loading"; later asks get the result. A failed query is logged once and read as "still loading" for
    /// <see cref="FailureRetry"/>, then asked again, so a database that was not ready at start-up (or one transient error) neither
    /// hides a pin until the next guide reload nor makes the tracker query on every tick. <see cref="Clear"/> (a guide reload or a
    /// portal-content change) forgets everything.
    /// </summary>
    public sealed class WorldWcidPlacements : IWcidPlacements
    {
        private static readonly ILog log = LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        public static readonly TimeSpan FailureRetry = TimeSpan.FromSeconds(60);

        public static WorldWcidPlacements Instance { get; } = Create();

        private sealed class Entry
        {
            public Task<GatedPlacements> Task;
            public long FailedAtMs;
        }

        private readonly Func<uint, GatedPlacements> load;
        private readonly Func<string, bool> isEventOff;
        private readonly Func<long> nowMs;
        private readonly ConcurrentDictionary<uint, Lazy<Entry>> cache = new();
        private int failuresObserved;

        /// <summary>Wcids with an entry (loading, loaded or failed). For tests.</summary>
        internal int CachedCount => cache.Count;

        /// <summary>Failed queries seen (and logged) so far. For tests.</summary>
        internal int FailuresObserved => Volatile.Read(ref failuresObserved);

        /// <summary>A source whose <paramref name="load"/> answers are final (no event gating).</summary>
        public WorldWcidPlacements(Func<uint, IReadOnlyList<WcidPlacement>> load, Func<long> nowMs = null)
            : this(load == null ? null : w => GatedPlacements.Ungated(load(w) ?? Array.Empty<WcidPlacement>()), null, nowMs)
        {
        }

        /// <summary>The grouped read a <see cref="Prime"/> does before expanding each wcid; null reads each wcid's rows as it is expanded.</summary>
        private Action<IReadOnlyCollection<uint>> loadTogether;
        private int generation;

        public void Prime(IReadOnlyCollection<uint> wcids)
        {
            var missing = wcids.Where(w => !cache.ContainsKey(w)).Distinct().ToList();

            if (missing.Count == 0)
                return;

            var at = Volatile.Read(ref generation);
            loadTogether?.Invoke(missing);

            foreach (var wcid in missing)
            {
                GatedPlacements found;

                try
                {
                    found = load(wcid);
                }
                catch (Exception e)
                {
                    // This wcid alone: the next ask loads it on its own, with its own retry.
                    log.Warn($"[QuestTracker] the placements of wcid {wcid} could not be expanded", e);
                    continue;
                }

                // Cleared meanwhile: what was read is of the old content.
                if (Volatile.Read(ref generation) != at)
                    return;

                cache.TryAdd(wcid, new Lazy<Entry>(new Entry { Task = Task.FromResult(found) }));
            }
        }

        private WorldWcidPlacements(Func<uint, GatedPlacements> load, Func<string, bool> isEventOff, Func<long> nowMs)
        {
            this.load = load ?? throw new ArgumentNullException(nameof(load));
            this.isEventOff = isEventOff;
            this.nowMs = nowMs ?? (() => Environment.TickCount64);
        }

        /// <summary>
        /// A source that caches the event-INDEPENDENT expansion (<paramref name="load"/>, the places with the events their generators hang under) and applies
        /// <paramref name="isEventOff"/> on every <see cref="TryGet"/>: the cache never holds an event's state, so an event that starts later counts at the next lookup.
        /// </summary>
        internal static WorldWcidPlacements Gated(Func<uint, GatedPlacements> load, Func<string, bool> isEventOff, Func<long> nowMs = null, Action<IReadOnlyCollection<uint>> prime = null)
            => new(load, isEventOff ?? throw new ArgumentNullException(nameof(isEventOff)), nowMs) { loadTogether = prime };

        private static WorldWcidPlacements Create()
        {
            var instance = Gated(LoadFromWorldDatabase, GeneratorEventGate.IsOff);
            instance.loadTogether = WorldDatabaseWcidRows.Shared.PrimeDirect;

            // A portal-content change (@clearcache, /reload-realms, a guide reload) can move placements: the one entry point
            // (PortalGraphCaches.InvalidateAll) tells every cache that follows it.
            // The snapshot goes first, so a lookup started right after the clear never reads the old one.
            PortalGraphCaches.Invalidated += WorldDatabaseWcidRows.Shared.Reset;
            PortalGraphCaches.Invalidated += instance.Clear;
            return instance;
        }

        public bool TryGet(uint wcid, out IReadOnlyList<WcidPlacement> placements) => TryGet(wcid, out placements, out _);

        public bool TryGet(uint wcid, out IReadOnlyList<WcidPlacement> placements, out bool eventOnly)
        {
            eventOnly = false;
            var lazy = cache.GetOrAdd(wcid, w => new Lazy<Entry>(() => Start(w)));
            var entry = lazy.Value;
            var task = entry.Task;

            if (task.IsCompletedSuccessfully)
            {
                // The event filter runs here, on every ask, over the cached expansion: the cache holds event names, never event state.
                placements = task.Result?.Select(isEventOff, out eventOnly) ?? Array.Empty<WcidPlacement>();
                return true;
            }

            if (task.IsCompleted)
            {
                var now = nowMs();

                if (Interlocked.CompareExchange(ref entry.FailedAtMs, now == 0 ? 1 : now, 0) == 0)
                {
                    Interlocked.Increment(ref failuresObserved);
                    log.Warn($"[QuestTracker] the placement query for wcid {wcid} failed; asking again in {FailureRetry.TotalSeconds:0} s", task.Exception?.GetBaseException());
                }
                else if (now - Volatile.Read(ref entry.FailedAtMs) >= (long)FailureRetry.TotalMilliseconds)
                    cache.TryRemove(new KeyValuePair<uint, Lazy<Entry>>(wcid, lazy));
            }

            placements = null;
            return false;
        }

        public void Clear()
        {
            Interlocked.Increment(ref generation);
            cache.Clear();
        }

        private Entry Start(uint wcid) => new Entry { Task = Task.Run(() => load(wcid)) };

        private static GatedPlacements LoadFromWorldDatabase(uint wcid)
            => GeneratorPlacementExpansion.ResolveGated(wcid, WorldDatabaseWcidRows.Shared, ACE.Server.Managers.PropertyManager.GetBool("use_generator_rotation_offset").Item);

        /// <summary>A generator profile row as the expansion reads it: no cell and no origin (the nullable columns) are 0.</summary>
        internal static GeneratorProfileRow ProfileRow(ACE.Database.Models.World.WeeniePropertiesGenerator g)
            => new GeneratorProfileRow(g.ObjectId, g.WhereCreate, g.ObjCellId ?? 0, g.OriginX ?? 0f, g.OriginY ?? 0f, g.OriginZ ?? 0f);

        /// <summary>The base landblock_instance rows (Realm null) followed by the landblock_instance_realm rows (Realm = their realm).</summary>
        internal static IReadOnlyList<WcidPlacement> Merge(IEnumerable<ACE.Database.Models.World.LandblockInstance> baseRows, IEnumerable<ACE.Database.Models.World.LandblockInstanceRealm> realmRows)
            => (baseRows ?? Enumerable.Empty<ACE.Database.Models.World.LandblockInstance>())
                .Select(i => new WcidPlacement(i.ObjCellId, i.OriginX, i.OriginY, i.OriginZ))
                .Concat((realmRows ?? Enumerable.Empty<ACE.Database.Models.World.LandblockInstanceRealm>())
                    // A realm id past the last real one cannot name an instance (InstanceIDFromVars throws): drop the row rather than throw on the player tick.
                    .Where(i => i.RealmId <= ACE.Server.Realms.LandblockRealmList.MaxRealmId)
                    .Select(i => new WcidPlacement(i.ObjCellId, i.OriginX, i.OriginY, i.OriginZ, i.RealmId)))
                .ToList();
    }

    /// <summary>The planner's answer: what to draw (null for no pin yet), the resolver's result, and the (now always null) route portal.</summary>
    public sealed class QuestPinPlan
    {
        public static readonly QuestPinPlan Absent = new QuestPinPlan(null, null, false);
        public static readonly QuestPinPlan Waiting = new QuestPinPlan(null, null, true);

        public QuestPinPlan(QuestTrackerPinView view, Portals.QuestPinResult result, bool pending)
        {
            View = view;
            Result = result;
            Pending = pending;
        }

        /// <summary>The pin block to send; null means no pin block (absent, or still pending).</summary>
        public QuestTrackerPinView View { get; }

        public Portals.QuestPinResult Result { get; }

        /// <summary>The answer is not final (the portal graph or a wcid placement is still loading): ask again shortly.</summary>
        public bool Pending { get; }

        public PortalEdge Waypoint => Result?.Waypoint;
    }

    /// <summary>The one place the portal-graph result becomes the wire pin block.</summary>
    public static class QuestPinMapper
    {
        /// <summary>
        /// Pending maps to no pin yet (null). Every other result maps field for field, each enum member by NAME (never by numeric cast):
        /// a mode the wire does not know becomes Unreachable, and a flag bit it does not know is dropped, so the encoder cannot be handed
        /// a value it refuses. A failed graph build already arrives as an Unreachable result.
        /// </summary>
        public static QuestTrackerPinView ToWire(Portals.QuestPinResult r, string place = "")
        {
            if (r == null || r.IsPending)
                return null;

            return new QuestTrackerPinView(ModeToWire(r.Mode), FlagsToWire(r.Flags), r.CellId, r.X, r.Y, r.Z, r.RealmId, r.Label ?? "", place ?? "");
        }

        public static QuestPinMode ModeToWire(Portals.QuestPinMode mode) => mode switch
        {
            Portals.QuestPinMode.Beam => QuestPinMode.Beam,
            Portals.QuestPinMode.IndoorMarker => QuestPinMode.IndoorMarker,
            _ => QuestPinMode.Unreachable,
        };

        public static QuestPinFlags FlagsToWire(Portals.QuestPinFlags flags)
        {
            var wire = (QuestPinFlags)0;

            if ((flags & Portals.QuestPinFlags.Gated) != 0)
                wire |= QuestPinFlags.Gated;
            if ((flags & Portals.QuestPinFlags.RouteWaypoint) != 0)
                wire |= QuestPinFlags.RouteWaypoint;
            if ((flags & Portals.QuestPinFlags.OtherRealm) != 0)
                wire |= QuestPinFlags.OtherRealm;

            return wire;
        }
    }

    /// <summary>
    /// Turns the current step of a guide into the pin to show (design sections 2.6 and 4): the step's pin, preceded by its
    /// authored <c>via</c> waypoints, resolved from where the player stands.
    ///
    /// The chain is via[0] .. via[n-1], then the pin itself. The LAST chain entry in the player's own space wins and is shown
    /// directly (so a player already in the hive sees the orb, not the courtyard portal). With none in the player's space, the pin goes
    /// on the pin itself, in its own space: the portal graph is not consulted (Nav routes the player there), so a pin is never a route
    /// portal. An X still sits on the pin for another realm or another instance.
    ///
    /// Locations without a realm live wherever the player is: they take the player's own instance, so a guide author never has to
    /// name a realm and a relative pin follows the player into whichever realm's copy of the layout it stands in. A relative
    /// location picks the copy in the player's landblock, else the nearest copy by landblock grid distance, ties in file order.
    /// A <c>wcid</c> location picks, in order: the placement in the player's landblock that sits in the player's own instance, else any in
    /// the player's space, else one placed in the player's realm (or a base row her realm keeps, after the realm's own rows), else one in the guide's realm, else
    /// the first. A realm placement carries its realm's instance; a base placement takes the player's own.
    /// A player inside an ephemeral instance sees a pin only for what is inside that instance; any other target is the X (design 4.4).
    /// </summary>
    public class QuestPinPlanner
    {
        private readonly QuestPinResolver resolver;
        private readonly Func<ushort, bool> isDungeon;
        private readonly IWcidPlacements placements;
        private readonly Func<double, double, float?> terrainZ;
        private readonly Func<ushort, ushort, bool> keepsBase;

        /// <param name="keepsBase">(realm, landblock): whether the realm keeps the base landblock_instance rows of that landblock (it does not when it authors its own rows there, or strips statics). Null means every realm keeps every base row. Only asked for a player in a realm other than 0.</param>
        /// <param name="terrainZ">Ground height at a global (x, y) for a map-coordinate pin; the client dat by default (it never loads a landblock). Null from a test means 0.</param>
        public QuestPinPlanner(QuestPinResolver resolver, Func<ushort, bool> isDungeon, IWcidPlacements placements = null, Func<double, double, float?> terrainZ = null, Func<ushort, ushort, bool> keepsBase = null)
        {
            this.keepsBase = keepsBase;
            this.resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
            this.isDungeon = isDungeon ?? throw new ArgumentNullException(nameof(isDungeon));
            this.placements = placements;
            this.terrainZ = terrainZ ?? ACE.Server.WorldObjects.Player.DatTerrainZ;
        }

        /// <summary>The production planner: the shared resolver and route cache, the dat dungeon rule, the world wcid placements.</summary>
        public static QuestPinPlanner Shared { get; } = new QuestPinPlanner(QuestPinResolver.Shared, QuestPinResolver.DatDungeonRule, WorldWcidPlacements.Instance,
            keepsBase: (realm, landblock) => KeepsBaseIn(PortalGraphService.Instance.Graph, realm, landblock));

        /// <summary>Whether <paramref name="realm"/> keeps the base rows of <paramref name="landblock"/> in this graph; true while there is no graph (nothing is known yet, so a base row stays).</summary>
        internal static bool KeepsBaseIn(PortalGraph graph, ushort realm, ushort landblock) => graph?.Rules?.KeepsBase(realm, landblock) ?? true;

        public Func<ushort, bool> IsDungeon => isDungeon;

        /// <summary>Whether <paramref name="realm"/> keeps the base rows of <paramref name="landblock"/> (true when no rule is wired). A realm that does not has its own content there.</summary>
        public bool RealmKeepsBase(ushort realm, ushort landblock) => realm == 0 || keepsBase == null || keepsBase(realm, landblock);

        public virtual QuestPinPlan Plan(QuestGuide guide, QuestGuideStep step, Position player, PortalEdge previousWaypoint)
        {
            if (guide == null || step?.EffectivePin == null || player == null)
                return QuestPinPlan.Absent;

            var chain = new List<Position>();

            foreach (var via in step.Via ?? Array.Empty<QuestLocation>())
            {
                var p = Locate(guide, via, player, out var pendingVia);

                if (pendingVia)
                    return QuestPinPlan.Waiting;

                if (p != null)
                    chain.Add(p);
            }

            var target = Locate(guide, step.EffectivePin, player, out var pending);

            if (pending)
                return QuestPinPlan.Waiting;

            if (target == null)
                return QuestPinPlan.Absent;

            chain.Add(target);

            var label = DirectLabel(guide, step);
            var playerSpace = SpaceKey.Of(player.Cell, player.Instance, isDungeon);

            for (var k = chain.Count - 1; k >= 0; k--)
            {
                if (SpaceKey.Of(chain[k].Cell, chain[k].Instance, isDungeon) == playerSpace)
                    return Wrap(resolver.Resolve(chain[k], player, isDungeon, label, step.Text, previousWaypoint));
            }

            // Design 4.4: an ephemeral instance is a place the graph does not know. A target that is not in it is unreachable from it, so the
            // X, never a route out of the instance. A location without a realm took the player's own (ephemeral) instance above, so move it to
            // the realm's persistent instance first; the resolver then answers "same realm, other instance". A location that names its own realm
            // already differs from the player's instance and is answered as it is.
            if (player.IsEphemeralRealm)
            {
                var outside = target.Instance == player.Instance
                    ? new Position(target, Position.InstanceIDFromVars(player.RealmID, 0, false))
                    : target;

                return Wrap(resolver.Resolve(outside, player, isDungeon, label, step.Text, previousWaypoint));
            }

            // No chain entry is in the player's space: the pin goes on the real target. The way there is Nav's job.
            return Wrap(resolver.Resolve(target, player, isDungeon, label, step.Text, previousWaypoint));
        }

        /// <summary><see cref="IWcidPlacements.Prime"/> of the planner's placements.</summary>
        public void PrimePlacements(IReadOnlyCollection<uint> wcids) => placements.Prime(wcids);

        /// <summary>
        /// The place Nav routes to for a step: the step's own pin (not a via), resolved from where the player stands by the same rules
        /// the quest pin uses (an authored realm, else the player's own; a relative location's landblock copy; a by-wcid placement).
        /// Null when the step has no place to go; <paramref name="pending"/> is true while a wcid placement is still loading.
        /// </summary>
        public Position LocateTarget(QuestGuide guide, QuestGuideStep step, Position player, out bool pending)
        {
            pending = false;

            if (guide == null || step?.EffectivePin == null || player == null)
                return null;

            return Locate(guide, step.EffectivePin, player, out pending);
        }

        /// <summary>
        /// True when the pin or a via of this step is placed relative to the player's landblock (a relative or a by-wcid location): the
        /// answer can change when the player crosses into another landblock of the same space, which no space-change check sees.
        /// </summary>
        public static bool DependsOnPlayerLandblock(QuestGuideStep step)
        {
            if (step == null)
                return false;

            static bool Is(QuestLocation l) => l is RelativeLocation || l is ByWcidLocation;

            if (Is(step.EffectivePin))
                return true;

            foreach (var via in step.Via ?? Array.Empty<QuestLocation>())
                if (Is(via))
                    return true;

            return false;
        }

        private static QuestPinPlan Wrap(Portals.QuestPinResult r)
            => r.IsPending ? QuestPinPlan.Waiting : new QuestPinPlan(QuestPinMapper.ToWire(r), r, false);

        /// <summary>The label of a pin drawn at the target itself: the giver's name when the step is the giver's, else the step text, cut at a word boundary with "..." within the 64-byte label cap.</summary>
        public static string DirectLabel(QuestGuide guide, QuestGuideStep step)
        {
            if (step.Npc is int npc && guide.Giver != null && guide.Giver.Wcid == npc && !string.IsNullOrWhiteSpace(guide.Giver.Name))
                return guide.Giver.Name;

            var label = Portals.QuestPinResolver.ClampLabelAtWord(step.Text);

            // A pin that came from coordinates in the text: if the 64-byte cut lost them, say where the pin is.
            if (step.Pin == null && step.Npc == null && step.EffectivePin is MapLocation at
                && (label == null || label.IndexOf(at.Source, StringComparison.Ordinal) < 0))
                return "Pin: " + at.Display;

            return label;
        }

        /// <summary>The landblock copy a relative location resolves to for this player; null when the set is unknown or empty.</summary>
        public static ushort? PickSetLandblock(IReadOnlyList<ushort> set, ushort playerLandblock)
        {
            if (set == null || set.Count == 0)
                return null;

            foreach (var lb in set)
                if (lb == playerLandblock)
                    return lb;

            ushort best = set[0];
            var bestDistance = Distance(best, playerLandblock);

            for (var i = 1; i < set.Count; i++)
            {
                var d = Distance(set[i], playerLandblock);

                if (d < bestDistance)
                {
                    best = set[i];
                    bestDistance = d;
                }
            }

            return best;
        }

        private static int Distance(ushort a, ushort b)
        {
            var dx = (a >> 8) - (b >> 8);
            var dy = (a & 0xFF) - (b & 0xFF);
            return dx * dx + dy * dy;
        }

        /// <summary>The instance a placement lives in for this player: its own realm's persistent instance, or (a base row) the player's.</summary>
        private static uint InstanceOf(WcidPlacement p, uint playerInstance)
            => p.Realm is ushort realm ? Position.InstanceIDFromVars(realm, 0, false) : playerInstance;

        /// <summary>
        /// The placement to pin, by the order in the class remarks. The list is put in a stable order first (the placements of the player's
        /// own realm, then realm, cell, x, y, z; a base row sorts as realm 0): the database query has no ORDER BY, so its order is not a rule.
        /// </summary>
        private WcidPlacement PickPlacement(IReadOnlyList<WcidPlacement> unordered, ushort playerLandblock, SpaceKey playerSpace, Position player, int guideRealm)
        {
            var playerRealm = player.RealmID;

            // A base row is not there in a realm that replaces or strips its landblock (RealmContentRules). Leave those out, unless that
            // would leave nothing: a pin on the base copy is then the best available answer, as it was before realm rows were read.
            if (playerRealm != 0 && keepsBase != null && unordered.Any(p => p.Realm == null))
            {
                var present = unordered.Where(p => p.Realm != null || keepsBase(playerRealm, (ushort)(p.Cell >> 16))).ToList();

                if (present.Count > 0)
                    unordered = present;
            }

            // 0: the player's own realm's row (a base row, in realm 0). 1: a base row her realm keeps (it inherits it). 2: any other realm's row,
            // or a base row her realm replaces or strips. The exact realm row outranks the inherited base row.
            int Rank(WcidPlacement p)
            {
                if (p.Realm is ushort r)
                    return r == playerRealm ? 0 : 2;

                if (playerRealm == 0)
                    return 0;

                return keepsBase == null || keepsBase(playerRealm, (ushort)(p.Cell >> 16)) ? 1 : 2;
            }

            // Within a rank a row placed with the wcid itself comes before one a generator creates it at (Via), so a wcid that has both keeps the pin it had.
            var list = unordered
                .OrderBy(Rank)
                .ThenBy(p => p.Via == 0 ? 0 : 1)
                .ThenBy(p => p.Realm ?? 0)
                .ThenBy(p => p.Cell).ThenBy(p => p.X).ThenBy(p => p.Y).ThenBy(p => p.Z)
                .ToList();

            foreach (var p in list)
                if ((ushort)(p.Cell >> 16) == playerLandblock && InstanceOf(p, player.Instance) == player.Instance)
                    return p;

            foreach (var p in list)
                if (SpaceKey.Of(p.Cell, InstanceOf(p, player.Instance), isDungeon) == playerSpace)
                    return p;

            foreach (var p in list)
                if (Rank(p) <= 1)
                    return p;

            if (guideRealm > 0)
                foreach (var p in list)
                    if (p.Realm == guideRealm)
                        return p;

            return list.OrderBy(p => p.Realm ?? 0).ThenBy(p => p.Cell).ThenBy(p => p.X).ThenBy(p => p.Y).ThenBy(p => p.Z).First();
        }

        private Position Locate(QuestGuide guide, QuestLocation loc, Position player, out bool pending)
        {
            pending = false;

            switch (loc)
            {
                case AbsoluteLocation a:
                {
                    var instance = a.Realm is int realm && realm >= 0 && realm <= 0x7FFF
                        ? Position.InstanceIDFromVars((ushort)realm, 0, false)
                        : player.Instance;
                    return new Position(a.Cell, (float)a.X, (float)a.Y, (float)a.Z, 0f, 0f, 0f, 1f, instance);
                }

                case RelativeLocation r:
                {
                    if (guide.LandblockSets == null || !guide.LandblockSets.TryGetValue(r.Set, out var set))
                        return null;

                    var lb = PickSetLandblock(set, (ushort)(player.Cell >> 16));

                    if (lb == null)
                        return null;

                    return new Position(((uint)lb.Value << 16) | r.Cell, (float)r.X, (float)r.Y, (float)r.Z, 0f, 0f, 0f, 1f, player.Instance);
                }

                case ByWcidLocation w:
                {
                    if (placements == null)
                        return null;

                    if (!placements.TryGet((uint)w.Wcid, out var list))
                    {
                        pending = true;
                        return null;
                    }

                    if (list == null || list.Count == 0)
                        return null;

                    var playerLb = (ushort)(player.Cell >> 16);
                    var playerSpace = SpaceKey.Of(player.Cell, player.Instance, isDungeon);

                    var pick = PickPlacement(list, playerLb, playerSpace, player, guide.Realm);

                    return new Position(pick.Cell, pick.X, pick.Y, pick.Z, 0f, 0f, 0f, 1f, InstanceOf(pick, player.Instance));
                }

                case MapLocation m:
                    // The player's own instance, like an authored pin with no realm; outdoor only (a pair off the map is no pin).
                    return QuestMapCoordinates.TryPosition(m, player.Instance, terrainZ, out var at) ? at : null;

                default:
                    return null;
            }
        }
    }
}
