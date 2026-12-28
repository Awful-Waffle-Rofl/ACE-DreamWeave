using System;
using System.Collections.Generic;
using System.Linq;

namespace ACE.Server.DriftTiers;

/// <summary>What releasing a hold found: whether the event is now free, and what the retail side wanted while it was held.</summary>
public readonly record struct DriftTierEventRelease(bool Free, bool WasOnAtLock, bool StartRefused);

/// <summary>
/// The retail world events held locked by Drift Tiers and Drift summoner windows. While a tier is Armed or Active its
/// retailLock event is in here (a summoner window holds its events the same way, under a DriftWindowKeys.Holder key), and
/// EventManager refuses to start it (StartEvent) and reports it Off (IsEventStarted, GetEventStatus), so a retail re-arm (for
/// the Summoning, the counter's "StartEvent SummoningTthuunReady" 180 s after the third boss kill) or an @import-sql reload of
/// the event row cannot reopen the retail quest underneath a Drift defense.
///
/// Each held event remembers, from its first holder on, whether it was On when it was locked and whether any start was refused
/// while it was held; the tier's End reads both to decide whether retail would have it running now. Thread-safe. Names
/// compare case-insensitively, like EventManager's own table.
/// </summary>
public sealed class DriftTierEventLock
{
    /// <summary>The live lock EventManager consults.</summary>
    public static DriftTierEventLock Live { get; } = new DriftTierEventLock();

    private sealed class Entry
    {
        public readonly HashSet<string> Holders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public bool WasOnAtLock;
        public bool StartRefused;
    }

    private readonly object sync = new object();

    // event name -> its holders (two tiers, or several summoner windows, may lock the same event) and what retail wanted meanwhile
    private readonly Dictionary<string, Entry> entries = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Adds <paramref name="holder"/>'s hold (a tier id, or a summoner window's DriftWindowKeys.Holder key). <paramref name="eventWasOn"/> is recorded only by the first holder.</summary>
    public void Lock(string eventName, string holder, bool eventWasOn)
    {
        if (string.IsNullOrWhiteSpace(eventName) || holder == null)
            return;

        lock (sync)
        {
            if (!entries.TryGetValue(eventName, out var entry))
                entries[eventName] = entry = new Entry { WasOnAtLock = eventWasOn };

            entry.Holders.Add(holder);
        }
    }

    /// <summary>Releases <paramref name="holder"/>'s hold. Free when no holder (tier or window) holds the event any more.</summary>
    public DriftTierEventRelease Unlock(string eventName, string holder)
    {
        if (string.IsNullOrWhiteSpace(eventName) || holder == null)
            return new DriftTierEventRelease(true, false, false);

        lock (sync)
        {
            if (!entries.TryGetValue(eventName, out var entry))
                return new DriftTierEventRelease(true, false, false);

            entry.Holders.Remove(holder);

            if (entry.Holders.Count > 0)
                return new DriftTierEventRelease(false, entry.WasOnAtLock, entry.StartRefused);

            entries.Remove(eventName);
            return new DriftTierEventRelease(true, entry.WasOnAtLock, entry.StartRefused);
        }
    }

    public bool IsLocked(string eventName)
    {
        if (string.IsNullOrWhiteSpace(eventName))
            return false;

        lock (sync)
            return entries.ContainsKey(eventName);
    }

    /// <summary>The start guard: true (and the refusal is remembered) when the event is held.</summary>
    public bool TryRefuseStart(string eventName)
    {
        if (string.IsNullOrWhiteSpace(eventName))
            return false;

        lock (sync)
        {
            if (!entries.TryGetValue(eventName, out var entry))
                return false;

            entry.StartRefused = true;
            return true;
        }
    }

    /// <summary>The holders (tier ids and window keys) holding <paramref name="eventName"/>, for the refusal log line.</summary>
    public IReadOnlyList<string> HoldersOf(string eventName)
    {
        if (string.IsNullOrWhiteSpace(eventName))
            return Array.Empty<string>();

        lock (sync)
            return entries.TryGetValue(eventName, out var entry) ? entry.Holders.OrderBy(s => s, StringComparer.Ordinal).ToList() : (IReadOnlyList<string>)Array.Empty<string>();
    }
}
