using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using ACE.Server.WorldObjects;

using log4net;

namespace ACE.Server.CreatureFeed
{
    /// <summary>Millisecond clock of a creature feed tracker; a test moves it by hand.</summary>
    public interface IFeedClock
    {
        long NowMs { get; }
    }

    internal sealed class SystemFeedClock : IFeedClock
    {
        public static readonly SystemFeedClock Instance = new SystemFeedClock();

        public long NowMs => Environment.TickCount64;
    }

    /// <summary>
    /// The shared core of the per-session creature feeds (debuff: Docs/WebClient/debuff-feed-v1.md, health:
    /// Docs/WebClient/health-feed-v1.md). A derived tracker says how to read a creature, what "empty" means (nothing to
    /// say, or clear) and how to encode a message.
    ///
    /// Threading: <see cref="OnTracked"/>, <see cref="OnForgotten(uint)"/>, <see cref="Track"/> and
    /// <see cref="RequestResync"/> may be called from any thread (landblock threads, the network thread). They only add to
    /// a lock-free queue or set a volatile flag. <see cref="Flush"/> runs on the player's own tick and is the only code
    /// that keeps state, reads a source or sends.
    ///
    /// The feed is a pull: a creature carries a version counter that rises on every change, and Flush re-reads a creature
    /// only when its counter differs from the one last sent. Flush reads the counter BEFORE the content, so a change that
    /// lands mid-read leaves the stored counter behind the source and is resent next flush.
    /// </summary>
    public abstract class CreatureFeedTracker<TSource, TPayload> where TSource : class
    {
        public const int CoalesceMs = 100;

        public const int SweepMs = 5000;

        /// <summary>Queued hook events past this count are dropped and force one full reseed instead.</summary>
        public const int MaxQueuedEvents = 4096;

        /// <summary>
        /// Past this many remembered values a Snapshot is sent (in the same flush, or the next when the 5 s reconcile
        /// crosses the line). It replaces all the client holds and empties the set. A destroyed creature is never tracked
        /// again, so its value would otherwise stay all session.
        /// </summary>
        public const int MaxHeldForgotten = 1024;

        private enum EventKind { Track, Forget }

        private readonly struct Event
        {
            public readonly EventKind Kind;
            public readonly uint Guid;
            public readonly TSource Source;

            public Event(EventKind kind, uint guid, TSource source)
            {
                Kind = kind;
                Guid = guid;
                Source = source;
            }
        }

        private sealed class Watch
        {
            public TSource Src;
            public int SentVersion;
            public bool Fresh = true;
            public bool ClientHoldsNonEmpty;
            public TPayload Sent; // meaningful only while ClientHoldsNonEmpty
        }

        /// <summary>One entry a flush has decided to send, and the state to commit once it is sent.</summary>
        private readonly struct Pending
        {
            public readonly uint Guid;
            public readonly Watch Watch;
            public readonly int Version;
            public readonly TPayload Payload;

            public Pending(uint guid, Watch watch, int version, TPayload payload)
            {
                Guid = guid;
                Watch = watch;
                Version = version;
                Payload = payload;
            }
        }

        private readonly string tag;
        private readonly ILog log;
        private readonly int maxEntriesPerMessage;
        private readonly uint maxVersion;
        private readonly Func<IEnumerable<TSource>> seed;
        private readonly Action<byte[]> send;
        private readonly Func<bool> enabled;
        private readonly IFeedClock clock;

        private readonly ConcurrentQueue<Event> events = new ConcurrentQueue<Event>();
        private int queuedEvents;
        private int overflowed;
        private int resyncRequested;
        private uint version;

        // ---- owned by the flushing thread only ----
        private readonly Dictionary<uint, Watch> watches = new Dictionary<uint, Watch>();
        // What the client may still hold for a creature no longer watched: not every forget sends it a DeleteObject.
        private readonly Dictionary<uint, TPayload> heldForgotten = new Dictionary<uint, TPayload>();
        private bool needSnapshot = true;

        // Events were dropped on overflow, so the watch set must be rebuilt from the seed. Held until a seed read succeeds,
        // even across a disabled spell or a seed that throws.
        private bool replacePending;
        private bool disabledSent;
        private long nextFlushMs = long.MinValue;
        private long nextSweepMs;
        private bool loggedFailure;

        /// <summary>Hook events waiting for the next flush. For tests: proves a hook reached (or did not reach) the queue.</summary>
        internal int QueuedEventCount => Volatile.Read(ref queuedEvents);

        /// <summary>How many creatures the tracker watches. Read on the flushing thread only; for tests.</summary>
        internal int WatchedCount => watches.Count;

        /// <summary>How many forgotten creatures' values are remembered. Read on the flushing thread only; for tests.</summary>
        internal int HeldForgottenCount => heldForgotten.Count;

        /// <summary>The version the client asked for, capped at what this server speaks (1).</summary>
        public uint Version => Volatile.Read(ref version);

        /// <param name="tag">The log prefix of the derived feed.</param>
        /// <param name="seed">
        /// The creatures the session holds right now. Read on the flushing thread on the first flush, a resync, a
        /// re-enable, queue overflow and every 5 s sweep (to reconcile against creatures forgotten on a path no hook covers).
        /// </param>
        /// <param name="send">Receives each encoded update body (everything after the opcode).</param>
        /// <param name="enabled">The live kill switch of the feed.</param>
        private protected CreatureFeedTracker(string tag, ILog log, int maxEntriesPerMessage, uint maxVersion,
            Func<IEnumerable<TSource>> seed, Action<byte[]> send, Func<bool> enabled, uint version, IFeedClock clock)
        {
            this.tag = tag;
            this.log = log;
            this.maxEntriesPerMessage = maxEntriesPerMessage;
            this.maxVersion = maxVersion;
            this.seed = seed ?? (() => Array.Empty<TSource>());
            this.send = send ?? throw new ArgumentNullException(nameof(send));
            this.enabled = enabled ?? (() => true);
            this.clock = clock ?? SystemFeedClock.Instance;

            SetVersion(version);
        }

        private void SetVersion(uint requested) => Volatile.Write(ref version, Math.Min(requested, maxVersion));

        // ------------------------------------------------------------------ what a derived feed supplies

        private protected abstract uint GuidOf(TSource source);

        private protected abstract int VersionOf(TSource source);

        /// <summary>The creature's current content. Called on the flushing thread only.</summary>
        private protected abstract TPayload Read(TSource source);

        /// <summary>Nothing to say about this creature; sent only to clear what the client holds.</summary>
        private protected abstract bool IsEmpty(TPayload payload);

        /// <summary>True when resending <paramref name="now"/> over <paramref name="sent"/> would tell the client nothing.</summary>
        private protected virtual bool SameAsSent(TPayload sent, TPayload now) => false;

        /// <summary>
        /// True when a value the client was sent must be remembered after the creature is forgotten. A server cull or a
        /// silent purge sends no DeleteObject, so the client keeps the value; the next track then treats the client as
        /// holding it and sends the current content, empty included.
        /// </summary>
        private protected virtual bool SurvivesForget(TPayload sent) => false;

        /// <summary>A Snapshot or a Delta body; the entries are sorted by guid and at most one message's worth.</summary>
        private protected abstract byte[] Encode(bool snapshot, IReadOnlyList<(uint Guid, TPayload Payload)> entries);

        private protected abstract byte[] EncodeDisabled();

        // ------------------------------------------------------------------ hooks (any thread)

        /// <summary>The client subscribed again: the next flush sends a full Snapshot (or Disabled).</summary>
        public void RequestResync(uint requestedVersion)
        {
            SetVersion(requestedVersion);
            Volatile.Write(ref resyncRequested, 1);
        }

        /// <summary>The session now holds this object. Only a creature-like source is of interest.</summary>
        public void OnTracked(WorldObject worldObject)
        {
            if (worldObject is TSource source)
                Track(source);
        }

        public void Track(TSource source)
        {
            if (source != null)
                Enqueue(new Event(EventKind.Track, GuidOf(source), source));
        }

        /// <summary>
        /// RemoveTrackedObject and the teleport-flush forget paths: forget it. No message: on DeleteObject the client
        /// drops it, and where no DeleteObject is sent see <see cref="SurvivesForget"/>.
        /// </summary>
        public void OnForgotten(WorldObject worldObject)
        {
            if (worldObject != null)
                OnForgotten(worldObject.Guid.Full);
        }

        public void OnForgotten(uint guid) => Enqueue(new Event(EventKind.Forget, guid, null));

        private void Enqueue(Event e)
        {
            if (Interlocked.Increment(ref queuedEvents) > MaxQueuedEvents)
            {
                Interlocked.Decrement(ref queuedEvents);
                Volatile.Write(ref overflowed, 1);
                return;
            }

            events.Enqueue(e);
        }

        // ------------------------------------------------------------------ flush (the player's tick only)

        /// <summary>Called every player tick. Never throws: a failure is logged once per tracker and the tick continues.</summary>
        public void Flush()
        {
            try
            {
                FlushCore();
            }
            catch (Exception ex)
            {
                LogOnce("flush failed; the feed for this session keeps running but this flush was dropped", ex);
            }
        }

        private void LogOnce(string what, Exception ex)
        {
            if (loggedFailure)
                return;

            loggedFailure = true;
            log.Error($"[{tag}] {what}", ex);
        }

        private void FlushCore()
        {
            var nowMs = clock.NowMs;

            if (nowMs < nextFlushMs)
                return;

            nextFlushMs = nowMs + CoalesceMs;

            if (Drain())
                replacePending = true;

            if (Interlocked.Exchange(ref resyncRequested, 0) == 1)
            {
                needSnapshot = true;
                disabledSent = false;
            }

            if (replacePending)
                needSnapshot = true;

            bool on;
            try
            {
                on = enabled();
            }
            catch
            {
                on = true;
            }

            if (!on)
            {
                if (!disabledSent)
                {
                    send(EncodeDisabled());
                    disabledSent = true;
                    needSnapshot = true;

                    foreach (var w in watches.Values)
                        w.ClientHoldsNonEmpty = false;

                    heldForgotten.Clear();
                }

                return;
            }

            disabledSent = false;

            if (needSnapshot)
            {
                var seeded = Reseed(replacePending);

                // The watch set cannot be trusted until a seed read has rebuilt it, and a Snapshot built from it would
                // carry creatures the session no longer holds: wait for the next flush.
                if (!seeded && replacePending)
                    return;

                if (seeded)
                    replacePending = false;

                nextSweepMs = nowMs + SweepMs;
                SendSnapshot();
                return;
            }

            if (nowMs >= nextSweepMs)
            {
                nextSweepMs = nowMs + SweepMs;
                Reconcile();
            }

            SendDeltas();
        }

        /// <summary>Applies the queued hook events in order. True when events were dropped, so the watch set must be rebuilt from the seed.</summary>
        private bool Drain()
        {
            var lost = Interlocked.Exchange(ref overflowed, 0) == 1;

            while (events.TryDequeue(out var e))
            {
                Interlocked.Decrement(ref queuedEvents);

                if (e.Kind == EventKind.Forget)
                {
                    Unwatch(e.Guid);
                    continue;
                }

                // A creature seen again is resent whole. A watch that already exists keeps what the client holds.
                if (watches.TryGetValue(e.Guid, out var existing))
                {
                    existing.Src = e.Source;
                    existing.Fresh = true;
                }
                else
                {
                    watches[e.Guid] = NewWatch(e.Guid, e.Source);
                }
            }

            return lost;
        }

        private List<TSource> ReadSeed()
        {
            try
            {
                return seed()?.Where(s => s != null).ToList() ?? new List<TSource>();
            }
            catch (Exception ex)
            {
                LogOnce("seed failed; the watch set was left as it was", ex);
                return null;
            }
        }

        /// <summary>Adds every creature the seed knows. With <paramref name="replace"/>, also drops the ones it does not.</summary>
        private bool Reseed(bool replace)
        {
            var known = ReadSeed();
            if (known == null)
                return false;

            AddMissing(known);

            if (replace)
                DropUnknown(known);

            return true;
        }

        /// <summary>The 5 s backstop for paths no hook covers: drop what the session no longer holds, add what it holds and we miss.</summary>
        private void Reconcile()
        {
            var known = ReadSeed();
            if (known == null)
                return;

            DropUnknown(known);
            AddMissing(known);
        }

        private void AddMissing(List<TSource> known)
        {
            foreach (var s in known)
            {
                var guid = GuidOf(s);
                if (!watches.ContainsKey(guid))
                    watches[guid] = NewWatch(guid, s);
            }
        }

        private void DropUnknown(List<TSource> known)
        {
            var held = new HashSet<uint>(known.Select(GuidOf));

            foreach (var guid in watches.Keys.Where(g => !held.Contains(g)).ToList())
                Unwatch(guid);
        }

        private void Unwatch(uint guid)
        {
            if (watches.Remove(guid, out var w) && w.ClientHoldsNonEmpty && SurvivesForget(w.Sent))
                heldForgotten[guid] = w.Sent;

            if (heldForgotten.Count > MaxHeldForgotten)
                needSnapshot = true;
        }

        private Watch NewWatch(uint guid, TSource source)
        {
            var watch = new Watch { Src = source };

            // Sent too, so a second forget before the next flush remembers it again
            if (heldForgotten.Remove(guid, out var sent))
            {
                watch.ClientHoldsNonEmpty = true;
                watch.Sent = sent;
            }

            return watch;
        }

        /// <summary>
        /// Reads every watched creature and sends the complete picture: a Snapshot of the non-empty ones, never an empty
        /// entry. More than a message holds continues as Deltas in the same flush.
        /// </summary>
        private void SendSnapshot()
        {
            // A Snapshot replaces what the client holds, so nothing is held until the first message lands.
            foreach (var w in watches.Values)
            {
                w.Fresh = true;
                w.ClientHoldsNonEmpty = false;
            }

            var pending = Collect(out var settled);
            pending.Sort((a, b) => a.Guid.CompareTo(b.Guid));

            var first = pending.Take(maxEntriesPerMessage).ToList();
            send(Encode(true, first.Select(ToEntry).ToList()));
            needSnapshot = false;
            heldForgotten.Clear();

            Commit(first);
            foreach (var w in settled)
                w.Fresh = false;

            SendInChunks(pending.Skip(first.Count).ToList());
        }

        private void SendDeltas()
        {
            var pending = Collect(out _);
            pending.Sort((a, b) => a.Guid.CompareTo(b.Guid));

            SendInChunks(pending);
        }

        private void SendInChunks(List<Pending> pending)
        {
            for (var i = 0; i < pending.Count; i += maxEntriesPerMessage)
            {
                var chunk = pending.Skip(i).Take(maxEntriesPerMessage).ToList();
                send(Encode(false, chunk.Select(ToEntry).ToList()));
                Commit(chunk);
            }
        }

        /// <summary>
        /// For each watch that is fresh or whose counter moved: the counter first, then the content. A watch with nothing
        /// to say (empty and the client holds nothing, or not fresh and the client already holds the same) is settled at
        /// once. A Snapshot's settled watches are listed in <paramref name="settled"/> so it can clear their Fresh mark
        /// only after the message went out.
        /// </summary>
        private List<Pending> Collect(out List<Watch> settled)
        {
            var pending = new List<Pending>();
            settled = new List<Watch>();

            foreach (var pair in watches)
            {
                var w = pair.Value;

                try
                {
                    var v = VersionOf(w.Src);
                    if (!w.Fresh && v == w.SentVersion)
                        continue;

                    var payload = Read(w.Src);
                    var unchanged = !w.Fresh && w.ClientHoldsNonEmpty && SameAsSent(w.Sent, payload);

                    if (!unchanged && (!IsEmpty(payload) || w.ClientHoldsNonEmpty))
                    {
                        pending.Add(new Pending(pair.Key, w, v, payload));
                        continue;
                    }

                    w.SentVersion = v;
                    settled.Add(w);
                    if (!needSnapshot)
                        w.Fresh = false;
                }
                catch (Exception ex)
                {
                    // This creature is retried next flush; the others are not held up by it.
                    LogOnce($"reading 0x{pair.Key:X8} failed; it is skipped this flush", ex);
                }
            }

            return pending;
        }

        private void Commit(List<Pending> sent)
        {
            foreach (var p in sent)
            {
                p.Watch.SentVersion = p.Version;
                p.Watch.Fresh = false;
                p.Watch.ClientHoldsNonEmpty = !IsEmpty(p.Payload);
                p.Watch.Sent = p.Payload;
            }
        }

        private static (uint Guid, TPayload Payload) ToEntry(Pending p) => (p.Guid, p.Payload);
    }
}
