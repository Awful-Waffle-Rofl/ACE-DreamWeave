using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;

namespace ACE.Server.DriftTiers;

/// <summary>
/// Holder keys for a summoner window (a pedestal site on one landblock instance). The "window:" prefix and the '/' and '@'
/// separators can never match a tier id (lowercase letters, digits, '_' and '-'), so a window and a tier never share a holder
/// slot in DriftTierEventLock.
/// </summary>
public static class DriftWindowKeys
{
    public static string Holder(string tierId, string siteId, uint instance) => $"window:{tierId}/{siteId}@{instance:X8}";
}

/// <summary>
/// A local signal hold: while a holder holds a set of signal names on one (landblock, instance), Landblock.EmitSignal drops
/// those signals there instead of delivering them, and remembers who sent them (the first emitter per name). When the LAST
/// holder of that landblock instance releases, the remembered (emitter, signal) pairs come back to the caller, which decides
/// whether to replay them. Other signals, other instances and other landblocks are untouched. Names compare case-insensitively.
///
/// THREADING. Hold and Release run on the world thread or another landblock's thread; TryDrop runs on the emitting landblock's
/// thread. The hot path (nothing held anywhere) is one volatile read of <see cref="Any"/>. With something held, TryDrop does a
/// lock-free ConcurrentDictionary miss for every other landblock instance, and only a hit takes the write lock. That lookup is
/// only a filter: under the lock TryDrop re-reads whatever entry is current for the key and decides on it. So a drop serialized
/// after a Release that lifted the hold is delivered normally, and a drop serialized after a new Hold on the same key lands in
/// the new entry's records, which that hold's last Release returns. A drop that returns true is therefore never lost, and a
/// held signal is never delivered unrecorded. Never throws on null or unknown input.
/// </summary>
public sealed class DriftSignalHold
{
    /// <summary>The live hold Landblock.EmitSignal consults.</summary>
    public static DriftSignalHold Live { get; } = new DriftSignalHold();

    private sealed class Entry
    {
        // holder -> the signal names it holds (holder keys compare case-insensitively, like DriftTierEventLock's)
        public readonly Dictionary<string, HashSet<string>> Holders = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        // the first emitter per dropped name, in drop order
        public readonly List<(uint EmitterGuid, string Signal)> Records = new List<(uint, string)>();
        public readonly HashSet<string> Recorded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public bool Holds(string signal)
        {
            foreach (var set in Holders.Values)
            {
                if (set.Contains(signal))
                    return true;
            }

            return false;
        }
    }

    private static readonly IReadOnlyList<(uint EmitterGuid, string Signal)> None = Array.Empty<(uint, string)>();

    private readonly ConcurrentDictionary<(ushort Landblock, uint Instance), Entry> held = new ConcurrentDictionary<(ushort, uint), Entry>();
    private readonly object writeGate = new object();
    private int active;

    /// <summary>Test seam: runs inside TryDrop between the lock-free lookup and taking the lock. Null in production.</summary>
    internal Action AfterLockFreeRead;

    /// <summary>True while any landblock instance is held (the hot path's only read).</summary>
    public bool Any => Volatile.Read(ref active) > 0;

    /// <summary>Adds <paramref name="holder"/>'s hold on <paramref name="signals"/> for one landblock instance. A repeat Hold by the same holder adds to its names.</summary>
    public void Hold(ushort landblock, uint instance, string holder, IEnumerable<string> signals)
    {
        if (holder == null)
            return;

        lock (writeGate)
        {
            var key = (landblock, instance);

            if (!held.TryGetValue(key, out var entry))
            {
                entry = new Entry();
                held[key] = entry;
            }

            if (!entry.Holders.TryGetValue(holder, out var set))
                entry.Holders[holder] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (signals != null)
            {
                foreach (var signal in signals)
                {
                    if (!string.IsNullOrWhiteSpace(signal))
                        set.Add(signal);
                }
            }

            Volatile.Write(ref active, held.Count);
        }
    }

    /// <summary>
    /// EmitSignal's check. True means drop: the signal is held on this landblock instance, and (emitterGuid, signal) is recorded
    /// unless that name was already recorded. False means deliver as usual. Any thread.
    /// </summary>
    public bool TryDrop(ushort landblock, uint instance, uint emitterGuid, string signal)
    {
        if (!Any || signal == null)
            return false;

        var key = (landblock, instance);

        // Lock-free "nothing held here" filter only; every decision is made under the lock on whatever entry is current.
        if (!held.TryGetValue(key, out _))
            return false;

        AfterLockFreeRead?.Invoke();

        lock (writeGate)
        {
            // A Release (and a new Hold) may have run between the lock-free read and the lock: decide on the current entry.
            if (!held.TryGetValue(key, out var current) || !current.Holds(signal))
                return false;

            if (current.Recorded.Add(signal))
                current.Records.Add((emitterGuid, signal));

            return true;
        }
    }

    /// <summary>
    /// Releases <paramref name="holder"/>'s hold. When it was the last holder of the landblock instance, the hold lifts and the
    /// dropped (emitter, signal) records come back; otherwise (other holders remain, or the holder held nothing) empty.
    /// </summary>
    public IReadOnlyList<(uint EmitterGuid, string Signal)> Release(ushort landblock, uint instance, string holder)
    {
        if (holder == null)
            return None;

        lock (writeGate)
        {
            var key = (landblock, instance);

            if (!held.TryGetValue(key, out var entry) || !entry.Holders.Remove(holder))
                return None;

            if (entry.Holders.Count > 0)
                return None;

            held.TryRemove(key, out _);
            Volatile.Write(ref active, held.Count);

            return entry.Records.Count == 0 ? None : entry.Records.ToArray();
        }
    }

    /// <summary>Test seam: drops every hold and record.</summary>
    internal void ResetForTests()
    {
        lock (writeGate)
        {
            held.Clear();
            Volatile.Write(ref active, 0);
        }
    }
}
