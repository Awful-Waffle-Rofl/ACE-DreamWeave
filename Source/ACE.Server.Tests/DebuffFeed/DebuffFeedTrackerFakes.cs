using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using ACE.Server.DebuffFeed;

namespace ACE.Server.Tests.DebuffFeed
{
    /// <summary>A clock the test moves by hand.</summary>
    internal sealed class ManualClock : IDebuffFeedClock
    {
        private long nowMs;

        public long NowMs => Interlocked.Read(ref nowMs);

        public void Advance(long ms) => Interlocked.Add(ref nowMs, ms);
    }

    /// <summary>
    /// A creature stand-in. Thread-safe: the list is replaced (never mutated) under a lock and the version moves through
    /// Interlocked, in the same order production uses (change the list first, then raise the counter).
    /// </summary>
    internal sealed class FakeSource : IDebuffFeedSource
    {
        private readonly object gate = new object();
        private IReadOnlyList<DebuffSpell> list = Array.Empty<DebuffSpell>();
        private int version;
        private int versionReads;
        private int contentReads;

        public FakeSource(uint guid)
        {
            DebuffFeedGuid = guid;
        }

        public uint DebuffFeedGuid { get; }

        public int DebuffFeedVersion
        {
            get
            {
                Interlocked.Increment(ref versionReads);
                return Volatile.Read(ref version);
            }
        }

        /// <summary>Runs inside <see cref="ReadDebuffs"/> AFTER the list was captured, so it models a change that lands mid-read.</summary>
        public Action OnRead;

        /// <summary>Like <see cref="OnRead"/> but runs on every read, after the list was captured. Set it before the flush that should see it.</summary>
        public Action<FakeSource> OnEveryRead;

        public int VersionReads => Volatile.Read(ref versionReads);
        public int ContentReads => Volatile.Read(ref contentReads);

        public void Bump() => Interlocked.Increment(ref version);

        /// <summary>Swaps the list without raising the counter (what a change does just before it bumps).</summary>
        public void SwapList(params (uint SpellId, float Seconds)[] spells)
        {
            var next = spells.Select(s => new DebuffSpell(s.SpellId, s.Seconds)).ToArray();
            lock (gate)
                list = next;
        }

        /// <summary>A full enchantment change: new list, then the counter.</summary>
        public void Set(params (uint SpellId, float Seconds)[] spells)
        {
            SwapList(spells);
            Bump();
        }

        public IReadOnlyList<DebuffSpell> ReadDebuffs()
        {
            Interlocked.Increment(ref contentReads);

            IReadOnlyList<DebuffSpell> captured;
            lock (gate)
                captured = list;

            var cb = Interlocked.Exchange(ref OnRead, null);
            cb?.Invoke();
            Volatile.Read(ref OnEveryRead)?.Invoke(this);

            return captured;
        }
    }

    /// <summary>A source whose reads fail.</summary>
    internal sealed class ThrowingSource : IDebuffFeedSource
    {
        public ThrowingSource(uint guid) { DebuffFeedGuid = guid; }
        public uint DebuffFeedGuid { get; }
        public int DebuffFeedVersion => 1;
        public IReadOnlyList<DebuffSpell> ReadDebuffs() => throw new InvalidOperationException("boom");
    }

    /// <summary>What a reader of the v1 contract holds after applying every message in order.</summary>
    internal sealed class ClientModel
    {
        private readonly object gate = new object();
        private readonly Dictionary<uint, List<DebuffSpell>> held = new Dictionary<uint, List<DebuffSpell>>();
        private readonly HashSet<uint> forgottenWithoutDelete = new HashSet<uint>();

        /// <summary>
        /// Malformed messages. Recorded rather than thrown: the model runs inside the tracker's send callback, whose caller
        /// swallows exceptions, so a throw would never reach the test.
        /// </summary>
        public readonly ConcurrentQueue<string> Errors = new ConcurrentQueue<string>();

        public void Apply(byte[] bytes)
        {
            var r = DebuffFeedTestDecoder.Decode(bytes);
            if (r.Error != null)
            {
                Errors.Enqueue("undecodable message: " + r.Error);
                return;
            }

            // The v1 contract: a Snapshot never carries n = 0.
            if (r.Kind == (byte)DebuffFeedKind.Snapshot && r.Entries.Any(e => e.Spells.Count == 0))
            {
                Errors.Enqueue("Snapshot carried an n = 0 entry");
                return;
            }

            if (r.Kind == (byte)DebuffFeedKind.Disabled && r.Count != 0)
            {
                Errors.Enqueue("Disabled carried entries");
                return;
            }

            lock (gate)
            {
                switch ((DebuffFeedKind)r.Kind)
                {
                    case DebuffFeedKind.Snapshot:
                        held.Clear();
                        goto case DebuffFeedKind.Delta;
                    case DebuffFeedKind.Delta:
                        foreach (var e in r.Entries)
                        {
                            if (e.Spells.Count == 0)
                                held.Remove(e.Guid);
                            else
                                held[e.Guid] = e.Spells.ToList();
                        }
                        break;
                    case DebuffFeedKind.Disabled:
                        held.Clear();
                        break;
                }
            }
        }

        /// <summary>The creature left view: the client got DeleteObject for it.</summary>
        public void Delete(uint guid)
        {
            lock (gate)
            {
                held.Remove(guid);
                forgottenWithoutDelete.Remove(guid);
            }
        }

        /// <summary>
        /// The server forgot the creature and sent no DeleteObject (a cull or a silent purge): the client keeps whatever
        /// it holds.
        /// </summary>
        public void ForgetWithoutDelete(uint guid)
        {
            lock (gate)
                forgottenWithoutDelete.Add(guid);
        }

        public bool WasForgottenWithoutDelete(uint guid)
        {
            lock (gate)
                return forgottenWithoutDelete.Contains(guid);
        }

        public IReadOnlyList<DebuffSpell> Get(uint guid)
        {
            lock (gate)
                return held.TryGetValue(guid, out var l) ? l.ToList() : new List<DebuffSpell>();
        }

        public int Count
        {
            get { lock (gate) return held.Count; }
        }
    }

    /// <summary>
    /// A tracker wired to a manual clock and a recording send. <see cref="Flush"/> flushes at the current time, then moves
    /// the clock 100 ms, so each call to it is one coalesce window.
    /// </summary>
    internal sealed class TrackerRig
    {
        public readonly ManualClock Clock = new ManualClock();
        public readonly List<IDebuffFeedSource> Known = new List<IDebuffFeedSource>();
        public readonly List<byte[]> Sent = new List<byte[]>();
        public readonly object SentLock = new object();
        public volatile bool Enabled = true;
        public DebuffFeedTracker Tracker;

        public TrackerRig(params IDebuffFeedSource[] known)
        {
            Known.AddRange(known);
            Tracker = new DebuffFeedTracker(
                () => { lock (Known) return Known.ToList(); },
                b => { lock (SentLock) Sent.Add(b); },
                () => Enabled,
                1,
                Clock);
        }

        /// <summary>Flushes once and returns the decoded messages that flush sent.</summary>
        public List<DebuffFeedTestDecoder.Result> Flush()
        {
            int before;
            lock (SentLock) before = Sent.Count;

            Tracker.Flush();
            Clock.Advance(100);

            List<byte[]> now;
            lock (SentLock) now = Sent.Skip(before).ToList();
            return now.Select(DebuffFeedTestDecoder.Decode).ToList();
        }

        public byte[] LastBytes
        {
            get { lock (SentLock) return Sent[Sent.Count - 1]; }
        }
    }
}
