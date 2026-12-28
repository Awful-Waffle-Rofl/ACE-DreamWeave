using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

using ACE.Entity;
using ACE.Entity.Enum;

namespace ACE.Server.QuestTracker
{
    /// <summary>One generator profile row that creates a weenie class: the generator weenie it belongs to, and where it creates (weenie_properties_generator).</summary>
    public readonly record struct GeneratorProfileRow(uint GeneratorWcid, uint WhereCreate, uint Cell, float X, float Y, float Z);

    /// <summary>A placed weenie and the rotation it is placed with: a generator's rotation turns the offset of its Specific profiles.</summary>
    /// <param name="Gates">The world events whose generators this place hangs under: each must be running for the place to spawn anything (null or empty: none). Set only on places found through generators.</param>
    internal readonly record struct PlacedSite(WcidPlacement Place, Quaternion Rotation, IReadOnlyList<string> Gates = null);

    /// <summary>The two reads <see cref="GeneratorPlacementExpansion"/> needs: the placed rows of a weenie class, and the generator profiles that create it. A seam so tests run without a database.</summary>
    internal interface IWcidPlacementRows
    {
        /// <summary>The placements of the weenie class itself (landblock_instance and landblock_instance_realm rows), <c>Via</c> 0, with their rotations.</summary>
        IReadOnlyList<PlacedSite> Direct(uint wcid);

        /// <summary>Every generator profile row whose spawned weenie class is <paramref name="wcid"/>.</summary>
        IReadOnlyList<GeneratorProfileRow> ProfilesCreating(uint wcid);

        /// <summary>
        /// The world event that gates <paramref name="generator"/>, or null when nothing does: its GeneratorTimeType is Event and its GeneratorEvent names an event.
        /// (<c>WorldObject.CheckEventStatus</c> leaves a generator with no event name ungated, so null covers that too.) A seam default, so a fake world with no events needs nothing.
        /// </summary>
        string EventGate(uint generator) => null;
    }

    /// <summary>
    /// The places <see cref="GeneratorPlacementExpansion"/> found for one wcid, each with the world events its generators hang under. Holds NO event state: the events
    /// are names, and <see cref="Live"/> asks the server's live predicate every time it is called, so an event that starts or stops after this was built (and cached)
    /// changes the next answer without rebuilding anything.
    /// </summary>
    internal sealed class GatedPlacements
    {
        private readonly IReadOnlyList<WcidPlacement> all;

        /// <summary>Per place (parallel to <see cref="All"/>): null when it is ungated, else the alternative ways it is spawned, each the events that must ALL be running. Never contains an empty alternative.</summary>
        private readonly IReadOnlyList<string>[][] alternatives;

        private readonly bool anyGated;

        public static GatedPlacements Ungated(IReadOnlyList<WcidPlacement> all) => new(all, new IReadOnlyList<string>[all.Count][]);

        internal GatedPlacements(IReadOnlyList<WcidPlacement> all, IReadOnlyList<string>[][] alternatives)
        {
            this.all = all;
            this.alternatives = alternatives;
            anyGated = alternatives.Any(a => a != null);
        }

        /// <summary>Every place, whatever any event says.</summary>
        public IReadOnlyList<WcidPlacement> All => all;

        /// <summary>
        /// The places to answer with, preferring what spawns right now. A place is live when it is ungated, or when at least one of its generator chains has every event
        /// running (<paramref name="isEventOff"/> says an event does not). When the wcid has at least one live place, only the live ones are returned; when it has none
        /// (everything it can be found at hangs under an event that is off) every place is returned, event-only ones included, so a creature that only an event spawns
        /// stays findable. Called at every lookup: nothing here is remembered.
        /// </summary>
        public IReadOnlyList<WcidPlacement> Live(Func<string, bool> isEventOff) => Select(isEventOff, out _);

        /// <summary>
        /// <see cref="Live"/>, also saying whether the answer is the event-only FALLBACK: the wcid has places, none of them spawns now, and every one hangs under an event that is
        /// off. A caller that chooses among several wcids (a navto over a step's candidate creatures) ranks such a wcid below one that has a live place.
        /// </summary>
        public IReadOnlyList<WcidPlacement> Select(Func<string, bool> isEventOff, out bool eventOnly)
        {
            eventOnly = false;

            if (!anyGated || isEventOff == null)
                return all;

            var off = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

            bool Off(string e)
            {
                if (!off.TryGetValue(e, out var v))
                    off[e] = v = isEventOff(e);

                return v;
            }

            var live = new List<WcidPlacement>(all.Count);

            for (var i = 0; i < all.Count; i++)
                if (alternatives[i] == null || alternatives[i].Any(chain => !chain.Any(Off)))
                    live.Add(all[i]);

            // Prefer live; with nothing live the event-only places are all there is.
            eventOnly = live.Count == 0 && all.Count > 0;
            return live.Count == 0 || live.Count == all.Count ? all : live;
        }
    }

    /// <summary>
    /// Where a weenie class is in the world: the rows placed with its own wcid, PLUS the places a generator creates it. A creature the world spawns
    /// through a generator (the Mosswart Muckers of the camp: generator 1471 at the camp, one profile creating 1461) has no landblock_instance row of
    /// its own at the camp, so a lookup of the direct rows alone sees only a stray static copy somewhere else (1461's single row is in another landblock, 6297 m
    /// from the camp) and every route to "a Mosswart Mucker" ends there.
    /// <para>
    /// Each generator placement yields one spawn place, tagged <see cref="WcidPlacement.Via"/> with the generator's wcid so callers can rank the
    /// sources apart (a generator placed forty times must not crowd out one placed once). Where the server puts the spawn
    /// (<c>GeneratorProfile.Spawn_Specific</c> / <c>Spawn_Scatter</c>):
    /// </para>
    /// <list type="bullet">
    /// <item>a Specific profile with its own cell: that absolute cell and origin (the generator's realm);</item>
    /// <item>a Specific profile with no cell: the generator's spot plus the profile origin as an offset, TURNED by the generator's rotation when
    /// <c>use_generator_rotation_offset</c> is on (its default; the <c>rotateOffset</c> argument), as the server does;</item>
    /// <item>a Scatter profile with no cell: the generator's spot plus the profile origin, never rotated (<c>Spawn_Scatter</c> adds it as is). Either offset
    /// that crosses a landblock edge is carried into the next landblock;</item>
    /// <item>an OnTop profile, or a Scatter one that names a cell (the server throws that position out and uses the generator's): the generator's spot;</item>
    /// <item>Contain, Wield and Shop profiles (the weenie is made inside another, not placed in the world) and Treasure ones (the class id names a
    /// treasure table, not a weenie) create nothing placeable and are skipped.</item>
    /// </list>
    /// Simplifications, all for routing to within a few metres: the rotation used is the generator's PLACED rotation (a generator that another generator
    /// creates is taken as unrotated after a Specific profile, and as carrying its parent's rotation after an OnTop or Scatter one), a Relative generator type
    /// and the profile's own angles are ignored, and a Scatter generator's radius is not searched.
    /// A generator that is itself created by another generator is followed up to <see cref="MaxDepth"/> levels (common in the world data: 23230 profile rows
    /// belong to a generator that another generator creates); a generator already on the path is not entered twice, so a cycle ends. The result is
    /// duplicate-free. Each read is made at most once per <see cref="Resolve"/> call (a generator named by many profile rows, or reached by two paths, is
    /// asked about once): against the world database a <c>landblock_instance</c> read by wcid is a full table scan (no index on weenie_class_id), so a
    /// chain of 1079 reads for wcid 4179 cost about 45 s. Pure.
    /// </summary>
    internal static class GeneratorPlacementExpansion
    {
        /// <summary>How many generator-of-generator levels are followed: wcid, its generators, their generators, and so on this many times.</summary>
        public const int MaxDepth = 3;

        private const uint WorldSpawn = (uint)(RegenLocationType.OnTop | RegenLocationType.Scatter | RegenLocationType.Specific);

        /// <summary>
        /// The wcid's own rows, then the places generators create it. <paramref name="rotateOffset"/> is the <c>use_generator_rotation_offset</c> setting.
        /// <paramref name="isEventOff"/>, when given, drops the places whose generator chain is event-gated by an event it calls off (null keeps every place);
        /// a caller that caches the answer should use <see cref="ResolveGated"/> and ask <see cref="GatedPlacements.Live"/> at each lookup instead. Event-gated places are dropped only when the wcid has a live place (see <see cref="GatedPlacements.Live"/>).
        /// </summary>
        public static IReadOnlyList<WcidPlacement> Resolve(uint wcid, IWcidPlacementRows rows, bool rotateOffset = true, Func<string, bool> isEventOff = null)
            => ResolveGated(wcid, rows, rotateOffset).Live(isEventOff);

        /// <summary>Every place <see cref="Resolve"/> finds, with the world events each hangs under, so the event filter can run later than the (cacheable) expansion.</summary>
        public static GatedPlacements ResolveGated(uint wcid, IWcidPlacementRows rows, bool rotateOffset = true)
        {
            var memo = new MemoRows(rows);
            var found = new List<WcidPlacement>();
            var gatedBy = new List<List<IReadOnlyList<string>>>();     // per place: null = ungated, else the alternative chains
            var index = new Dictionary<WcidPlacement, int>();

            // The wcid's own rows come first and are never gated; a duplicate of one is the same place.
            foreach (var site in memo.Direct(wcid))
            {
                if (index.ContainsKey(site.Place))
                    continue;

                index[site.Place] = found.Count;
                found.Add(site.Place);
                gatedBy.Add(null);
            }

            foreach (var site in Spawned(wcid, memo, rotateOffset, 1, new HashSet<uint> { wcid }))
            {
                var gates = site.Gates ?? Array.Empty<string>();

                if (!index.TryGetValue(site.Place, out var at))
                {
                    index[site.Place] = found.Count;
                    found.Add(site.Place);
                    gatedBy.Add(gates.Count == 0 ? null : new List<IReadOnlyList<string>> { gates });
                    continue;
                }

                // The same place reached by another chain: it spawns if EITHER chain does. An ungated chain makes it ungated for good.
                if (gatedBy[at] == null)
                    continue;

                if (gates.Count == 0)
                    gatedBy[at] = null;
                else if (!gatedBy[at].Any(g => g.SequenceEqual(gates)))
                    gatedBy[at].Add(gates);
            }

            return new GatedPlacements(found, gatedBy.Select(g => g?.ToArray()).ToArray());
        }

        /// <summary>The places generators create <paramref name="wcid"/>, one level of generators per <paramref name="depth"/>; <paramref name="path"/> is the wcids already on this chain.</summary>
        private static IEnumerable<PlacedSite> Spawned(uint wcid, IWcidPlacementRows rows, bool rotateOffset, int depth, HashSet<uint> path)
        {
            foreach (var profile in rows.ProfilesCreating(wcid))
            {
                var where = profile.WhereCreate;

                if ((where & WorldSpawn) == 0 || (where & (uint)RegenLocationType.Treasure) != 0)
                    continue;

                var generator = profile.GeneratorWcid;

                if (path.Contains(generator))
                    continue;

                // The places the generator itself is: its own rows, and (one level deeper) where another generator creates it. An event-gated generator gates
                // every place under it: a generator its event switches off is not running, and takes what it created with it.
                var gate = rows.EventGate(generator);
                var sites = new List<PlacedSite>(rows.Direct(generator));

                if (depth < MaxDepth)
                {
                    var deeper = new HashSet<uint>(path) { generator };
                    sites.AddRange(Spawned(generator, rows, rotateOffset, depth + 1, deeper));
                }

                foreach (var g in sites)
                    yield return SpawnSite(profile, gate == null ? g : g with { Gates = (g.Gates ?? Array.Empty<string>()).Append(gate).ToArray() }, rotateOffset);
            }
        }

        private static PlacedSite SpawnSite(GeneratorProfileRow profile, PlacedSite generator, bool rotateOffset)
        {
            var specific = (profile.WhereCreate & (uint)RegenLocationType.Specific) != 0;
            var scatter = (profile.WhereCreate & (uint)RegenLocationType.Scatter) != 0;
            var g = generator.Place;

            if (specific && profile.Cell > 0)
                return new PlacedSite(new WcidPlacement(profile.Cell, profile.X, profile.Y, profile.Z, g.Realm, profile.GeneratorWcid), Quaternion.Identity, generator.Gates);

            if ((specific || scatter) && profile.Cell == 0 && (profile.X != 0f || profile.Y != 0f || profile.Z != 0f))
            {
                // Spawn_Specific turns the offset by the generator's rotation under use_generator_rotation_offset; Spawn_Scatter adds it as it is.
                var offset = new Vector3(profile.X, profile.Y, profile.Z);

                if (specific && rotateOffset)
                    offset = Vector3.Transform(offset, generator.Rotation);

                var at = new Position(g.Cell, g.X + offset.X, g.Y + offset.Y, g.Z + offset.Z, 0f, 0f, 0f, 1f, 0);

                // Outdoors, an offset can cross a landblock edge or a cell edge: keep the cell id in step with the coordinates (no-ops indoors).
                at.SetLandblock();
                at.SetLandCell();

                return new PlacedSite(new WcidPlacement(at.Cell, at.PositionX, at.PositionY, at.PositionZ, g.Realm, profile.GeneratorWcid), specific ? Quaternion.Identity : generator.Rotation, generator.Gates);
            }

            return new PlacedSite(new WcidPlacement(g.Cell, g.X, g.Y, g.Z, g.Realm, profile.GeneratorWcid), specific ? Quaternion.Identity : generator.Rotation, generator.Gates);
        }

        /// <summary>Asks the wrapped rows each question once.</summary>
        private sealed class MemoRows : IWcidPlacementRows
        {
            private readonly IWcidPlacementRows inner;
            private readonly Dictionary<uint, IReadOnlyList<PlacedSite>> direct = new();
            private readonly Dictionary<uint, IReadOnlyList<GeneratorProfileRow>> profiles = new();
            private readonly Dictionary<uint, string> gates = new();

            public MemoRows(IWcidPlacementRows inner) => this.inner = inner;

            public IReadOnlyList<PlacedSite> Direct(uint wcid)
            {
                if (!direct.TryGetValue(wcid, out var list))
                    direct[wcid] = list = inner.Direct(wcid);

                return list;
            }

            public IReadOnlyList<GeneratorProfileRow> ProfilesCreating(uint wcid)
            {
                if (!profiles.TryGetValue(wcid, out var list))
                    profiles[wcid] = list = inner.ProfilesCreating(wcid);

                return list;
            }

            public string EventGate(uint generator)
            {
                if (!gates.TryGetValue(generator, out var gate))
                    gates[generator] = gate = inner.EventGate(generator);

                return gate;
            }
        }
    }
}
