using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using ACE.Server.WorldObjects;

namespace ACE.Server.DriftTiers;

/// <summary>
/// Arena hygiene while a Drift defense runs (playability review P3): the defense landblock's AMBIENT ENCOUNTER generators
/// (the world DB encounter table, spawned by Landblock.SpawnEncounters; for the Summoning valley 0x72C9 that is two High North
/// Mountains Drudge Generators, wcid 2002) do not generate. A suppressed generator skips its whole Generator_Generate pass,
/// initial and regen spawns alike, and resumes on its next heartbeat after the release; what it spawned before stays.
///
/// What counts as an encounter generator: a dynamic-guid object (encounter spawns are never landblock_instance rows) whose wcid
/// is one of the landblock's encounter wcids, standing on a suppressed (landblock, instance). Static generators, such as the
/// retail Summoning event generators, are never touched.
///
/// THREADING. Suppress and Release run on the world thread (the defense runner); <see cref="SuppressesEncounterSpawn"/> runs on
/// every generator's landblock thread. The map is concurrent and the fast path (nothing suppressed anywhere) is one volatile read.
/// A landblock held by two runs at once (only one run per tier exists, but two tiers could share a block) is counted.
/// </summary>
public static class DriftTierArena
{
    private sealed class Entry
    {
        public int Holders;
        public HashSet<uint> EncounterWcids;
    }

    private static readonly ConcurrentDictionary<(ushort Landblock, uint Instance), Entry> suppressed = new ConcurrentDictionary<(ushort, uint), Entry>();
    private static readonly object writeGate = new object();
    private static int active;

    /// <summary>True while any landblock is suppressed (the hot path's only read).</summary>
    public static bool Any => Volatile.Read(ref active) > 0;

    /// <summary>Suppresses the encounter generators of <paramref name="encounterWcids"/> on one landblock instance. Counted.</summary>
    public static void Suppress(ushort landblock, uint instance, IEnumerable<uint> encounterWcids)
    {
        lock (writeGate)
        {
            var key = (landblock, instance);

            if (!suppressed.TryGetValue(key, out var entry))
            {
                entry = new Entry { EncounterWcids = new HashSet<uint>(encounterWcids ?? Enumerable.Empty<uint>()) };
                suppressed[key] = entry;
            }

            entry.Holders++;
            Volatile.Write(ref active, suppressed.Count);
        }
    }

    /// <summary>Releases one hold on the landblock instance; the last release lifts the suppression. No-op when not held.</summary>
    public static void Release(ushort landblock, uint instance)
    {
        lock (writeGate)
        {
            var key = (landblock, instance);

            if (!suppressed.TryGetValue(key, out var entry))
                return;

            if (--entry.Holders <= 0)
                suppressed.TryRemove(key, out _);

            Volatile.Write(ref active, suppressed.Count);
        }
    }

    /// <summary>The rule, pure over its inputs: a dynamic-guid generator of a suppressed landblock whose wcid is one of its encounter wcids.</summary>
    public static bool Suppresses(ushort landblock, uint instance, bool dynamicGuid, uint wcid)
    {
        if (!Any || !dynamicGuid)
            return false;

        return suppressed.TryGetValue((landblock, instance), out var entry) && entry.EncounterWcids.Contains(wcid);
    }

    /// <summary>Generator_Generate's check. False after one volatile read whenever no defense is running. Any thread.</summary>
    public static bool SuppressesEncounterSpawn(WorldObject generator)
    {
        if (!Any || generator == null)
            return false;

        var lb = generator.CurrentLandblock;

        return lb != null && Suppresses(lb.Id.Landblock, lb.Instance, generator.Guid.IsDynamic(), generator.WeenieClassId);
    }

    /// <summary>Test seam: drops every suppression.</summary>
    internal static void ResetForTests()
    {
        lock (writeGate)
        {
            suppressed.Clear();
            Volatile.Write(ref active, 0);
        }
    }
}
