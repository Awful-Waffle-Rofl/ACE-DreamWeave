using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Entity;

namespace ACE.Server.AutoTest
{
    /// <summary>
    /// How a pickup of the item would behave. <see cref="Live"/> is an object standing in a loaded landblock now; the rest are the static answer from the
    /// world database: <see cref="Generator"/> (a generator profile creates it), <see cref="Linked"/> (a link child of a generator parent, which the
    /// generator spawns), <see cref="Plain"/> (a placed instance nobody owns).
    /// </summary>
    internal enum AutoTestItemKind
    {
        Live,
        Generator,
        Linked,
        Plain,
    }

    /// <summary>
    /// One place the item can be found. <see cref="GenWcid"/> / <see cref="GenGuid"/> name the owning generator (0 when none); <see cref="ProfileId"/> is
    /// the link child's instance guid for <see cref="AutoTestItemKind.Linked"/> (the profile id the generator gives that child). <see cref="ObjectGuid"/> is the live object.
    /// </summary>
    internal readonly record struct AutoTestItemCandidate(AutoTestItemKind Kind, uint Cell, float X, float Y, float Z, ushort Realm,
        uint GenWcid = 0, uint GenGuid = 0, uint ProfileId = 0, uint ObjectGuid = 0, uint GenCell = 0)
    {
        /// <summary>Live only: whether the object has a GeneratorId. Anything a generator owns stamps its quest on pickup; a live object with none does not.</summary>
        public bool HasGenerator => GenGuid != 0;

        /// <summary>Picking it up would NOT stamp the item's quest: a plain placement, or a live object no generator spawned (Player_Inventory stamps only a generator's item or a stranger's corpse loot).</summary>
        public bool NoStamp => Kind == AutoTestItemKind.Plain || (Kind == AutoTestItemKind.Live && !HasGenerator);

        /// <summary>
        /// Where the OWNING GENERATOR stands, for finding it in its landblock: its own cell when known (<see cref="GenCell"/>), else the item's. A profile that
        /// names an absolute cell puts the item in a different landblock from its generator, so the item's cell is not the generator's.
        /// </summary>
        public Position GeneratorPosition() => new Position(GenCell != 0 ? GenCell : Cell, X, Y, Z, 0f, 0f, 0f, 1f, Position.InstanceIDFromVars(Realm, 0, false));

        public Position ToPosition() => new Position(Cell, X, Y, Z, 0f, 0f, 0f, 1f, Position.InstanceIDFromVars(Realm, 0, false));
    }

    /// <summary>The static answer for one item wcid, from the world database. See <see cref="AutoTestItemLocator.Classify"/>.</summary>
    internal sealed class AutoTestItemRows
    {
        /// <summary>Every placed instance of the item itself (base and per-realm).</summary>
        public IReadOnlyList<ACE.Database.WorldDatabase.InstancePlacement> Instances { get; init; } = Array.Empty<ACE.Database.WorldDatabase.InstancePlacement>();

        /// <summary>The links whose child is one of <see cref="Instances"/>.</summary>
        public IReadOnlyList<ACE.Database.WorldDatabase.InstanceLinkParent> Links { get; init; } = Array.Empty<ACE.Database.WorldDatabase.InstanceLinkParent>();

        /// <summary>Which of the link parents' weenie classes are generators (have a generator profile).</summary>
        public IReadOnlySet<uint> GeneratorParents { get; init; } = new HashSet<uint>();

        /// <summary>The generator profiles that create the item, as (generator weenie class, profile absolute cell or 0, profile x, y, z).</summary>
        public IReadOnlyList<AutoTestProfileRow> Profiles { get; init; } = Array.Empty<AutoTestProfileRow>();

        /// <summary>Where each generator weenie class is placed (keyed by the generator's weenie class).</summary>
        public IReadOnlyDictionary<uint, IReadOnlyList<ACE.Database.WorldDatabase.InstancePlacement>> GeneratorPlacements { get; init; }
            = new Dictionary<uint, IReadOnlyList<ACE.Database.WorldDatabase.InstancePlacement>>();
    }

    /// <summary>A generator profile that creates the item: the generator weenie it belongs to and, when the profile names an absolute cell, where.</summary>
    internal readonly record struct AutoTestProfileRow(uint GeneratorWcid, uint Cell, float X, float Y, float Z, uint WhereCreate = 0)
    {
        /// <summary>A treasure profile rolls loot from a death table rather than creating its wcid, so it is never an answer for an item.</summary>
        public bool IsTreasure => (WhereCreate & (uint)ACE.Entity.Enum.RegenLocationType.Treasure) != 0;
    }

    /// <summary>The static candidates of an item wcid; false while they are still loading.</summary>
    internal delegate bool AutoTestItemLookup(uint wcid, out IReadOnlyList<AutoTestItemCandidate> candidates);

    /// <summary>
    /// The decisions behind <c>/test locate|goto|navto|regen item</c>. Pure over plain rows, so each kind and the pick are tested without a world.
    /// </summary>
    internal static class AutoTestItemLocator
    {
        /// <summary>The wire name of a kind (the <c>kind=</c> value).</summary>
        public static string Name(AutoTestItemKind kind) => kind switch
        {
            AutoTestItemKind.Live => "live",
            AutoTestItemKind.Generator => "generator",
            AutoTestItemKind.Linked => "linked",
            _ => "plain",
        };

        /// <summary>
        /// Turns the database rows into candidates:
        /// <list type="bullet">
        /// <item><b>linked</b>: a placed instance of the item that is the child of a link whose parent weenie is a generator (the generator spawns it,
        /// so its pickup stamps); at the child's own position, owner = the parent;</item>
        /// <item><b>plain</b>: any other placed instance (nothing owns it, so its pickup does not stamp);</item>
        /// <item><b>generator</b>: each placement of each generator weenie with a profile creating the item, at the profile's absolute cell when it names
        /// one, otherwise at the generator's own spot (the profile offset is not applied: it is a few metres and the route ends at the generator).</item>
        /// </list>
        /// A base row (no realm) is realm 0, the convention goto npc uses.
        /// </summary>
        public static List<AutoTestItemCandidate> Classify(AutoTestItemRows rows)
        {
            var found = new List<AutoTestItemCandidate>();

            foreach (var inst in rows.Instances)
            {
                var parent = rows.Links.FirstOrDefault(l => l.ChildGuid == inst.Guid && l.Realm == inst.Realm && rows.GeneratorParents.Contains(l.ParentWcid));
                var realm = inst.Realm ?? 0;

                if (parent.ParentGuid != 0)
                    found.Add(new AutoTestItemCandidate(AutoTestItemKind.Linked, inst.Cell, inst.X, inst.Y, inst.Z, realm, parent.ParentWcid, parent.ParentGuid, inst.Guid));
                else
                    found.Add(new AutoTestItemCandidate(AutoTestItemKind.Plain, inst.Cell, inst.X, inst.Y, inst.Z, realm));
            }

            foreach (var profile in rows.Profiles)
            {
                if (profile.IsTreasure)
                    continue;

                if (!rows.GeneratorPlacements.TryGetValue(profile.GeneratorWcid, out var placements) || placements == null)
                    continue;

                foreach (var g in placements)
                {
                    var at = profile.Cell != 0 ? (profile.Cell, profile.X, profile.Y, profile.Z) : (g.Cell, g.X, g.Y, g.Z);
                    found.Add(new AutoTestItemCandidate(AutoTestItemKind.Generator, at.Item1, at.Item2, at.Item3, at.Item4, g.Realm ?? 0, profile.GeneratorWcid, g.Guid, 0, 0, g.Cell));
                }
            }

            return Order(found.Distinct()).ToList();
        }

        /// <summary>The stable order every index refers to: kind (live, generator, linked, plain), realm, cell, x, y, z, owner, object. It does not depend on where the player stands.</summary>
        public static IEnumerable<AutoTestItemCandidate> Order(IEnumerable<AutoTestItemCandidate> candidates)
            => candidates.OrderBy(c => (int)c.Kind).ThenBy(c => c.Realm).ThenBy(c => c.Cell).ThenBy(c => c.X).ThenBy(c => c.Y).ThenBy(c => c.Z)
                .ThenBy(c => c.GenGuid).ThenBy(c => c.ObjectGuid);

        /// <summary>
        /// Which candidate of the stable <paramref name="ordered"/> list. An index given is that entry (-1 when out of range). With none, the NEAREST to
        /// <paramref name="here"/>: candidates in the player's own realm before any other realm, then the smaller 3D distance, ties to the earlier entry of the stable order.
        /// With no position (or one candidate) it is entry 0.
        /// </summary>
        public static int Pick(IReadOnlyList<AutoTestItemCandidate> ordered, bool indexGiven, int index, Position here)
        {
            if (ordered.Count == 0)
                return -1;

            if (indexGiven)
                return index >= 0 && index < ordered.Count ? index : -1;

            if (here == null || ordered.Count == 1)
                return 0;

            var best = 0;
            var bestKey = Rank(ordered[0], here);

            for (var i = 1; i < ordered.Count; i++)
            {
                var key = Rank(ordered[i], here);

                if (key.CompareTo(bestKey) < 0)
                {
                    best = i;
                    bestKey = key;
                }
            }

            return best;
        }

        private static (int, float) Rank(AutoTestItemCandidate c, Position here)
            => (c.Realm == here.RealmID ? 0 : 1, here.DistanceTo(c.ToPosition()));
    }

    /// <summary>The facts of one generator profile that regen selects on, so the selection is pure and tested without a landblock.</summary>
    internal readonly record struct AutoTestProfileFacts(uint Id, uint WeenieClassId, bool IsPlaceholder, bool IsMaxed, bool Treasure);

    /// <summary>The outcome of <see cref="AutoTestRegenPlan.Select"/>: the indices to spawn from, how many eligible profiles were already full, and how many were eligible at all.</summary>
    internal readonly record struct AutoTestRegenSelection(IReadOnlyList<int> Spawn, int Present, int Eligible);

    /// <summary>Which profiles of a generator <c>regen item</c> spawns from. Pure.</summary>
    internal static class AutoTestRegenPlan
    {
        /// <summary>
        /// Eligible: not the placeholder, not a treasure profile (it rolls loot, it does not create this wcid), creating <paramref name="wcid"/>, and for a
        /// <see cref="AutoTestItemKind.Linked"/> candidate only the profile of that link child (<paramref name="profileId"/>). Of those, one already at its maximum
        /// counts as present, the rest spawn, but never more than <paramref name="room"/> (the generator's own MaxCreate minus what it already has; 0 or less
        /// means the generator is full, so every eligible profile counts as present and nothing spawns).
        /// </summary>
        public static AutoTestRegenSelection Select(IReadOnlyList<AutoTestProfileFacts> profiles, AutoTestItemKind kind, uint wcid, uint profileId, int room)
        {
            var spawn = new List<int>();
            var present = 0;
            var eligible = 0;

            for (var i = 0; i < profiles.Count; i++)
            {
                var p = profiles[i];

                if (p.IsPlaceholder || p.Treasure || p.WeenieClassId != wcid || (kind == AutoTestItemKind.Linked && p.Id != profileId))
                    continue;

                eligible++;

                if (p.IsMaxed || room <= 0)
                    present++;
                else if (spawn.Count < room)
                    spawn.Add(i);
            }

            return new AutoTestRegenSelection(spawn, present, eligible);
        }
    }
}
