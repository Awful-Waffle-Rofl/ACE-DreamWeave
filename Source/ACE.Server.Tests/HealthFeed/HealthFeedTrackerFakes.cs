using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using ACE.Server.CreatureFeed;
using ACE.Server.HealthFeed;

namespace ACE.Server.Tests.HealthFeed
{
    /// <summary>A clock the test moves by hand.</summary>
    internal sealed class ManualClock : IFeedClock
    {
        private long nowMs;

        public long NowMs => Interlocked.Read(ref nowMs);

        public void Advance(long ms) => Interlocked.Add(ref nowMs, ms);
    }

    /// <summary>A creature stand-in. The percent changes first, then the counter, as in production.</summary>
    internal sealed class FakeSource : IHealthFeedSource
    {
        private int percent;
        private int version;
        private int versionReads;
        private int contentReads;

        public FakeSource(uint guid, byte percent = 100)
        {
            HealthFeedGuid = guid;
            this.percent = percent;
        }

        public uint HealthFeedGuid { get; }

        public int HealthFeedVersion
        {
            get
            {
                Interlocked.Increment(ref versionReads);
                return Volatile.Read(ref version);
            }
        }

        /// <summary>Runs inside the next read AFTER the percent was captured: a change that lands mid-read.</summary>
        public Action OnRead;

        /// <summary>Like <see cref="OnRead"/> but runs on every read.</summary>
        public Action<FakeSource> OnEveryRead;

        public int VersionReads => Volatile.Read(ref versionReads);
        public int ContentReads => Volatile.Read(ref contentReads);

        public void Bump() => Interlocked.Increment(ref version);

        public void SwapPercent(byte value) => Volatile.Write(ref percent, value);

        public void Set(byte value)
        {
            SwapPercent(value);
            Bump();
        }

        public byte ReadHealthPercent()
        {
            Interlocked.Increment(ref contentReads);

            var captured = (byte)Volatile.Read(ref percent);

            Interlocked.Exchange(ref OnRead, null)?.Invoke();
            Volatile.Read(ref OnEveryRead)?.Invoke(this);

            return captured;
        }
    }

    internal sealed class ThrowingSource : IHealthFeedSource
    {
        public ThrowingSource(uint guid) { HealthFeedGuid = guid; }
        public uint HealthFeedGuid { get; }
        public int HealthFeedVersion => 1;
        public byte ReadHealthPercent() => throw new InvalidOperationException("boom");
    }

    /// <summary>A HealthUpdate body decoded by the contract's byte layout, independently of the encoder.</summary>
    internal static class HealthFeedTestDecoder
    {
        public sealed class Result
        {
            public byte Kind;
            public uint Count;
            public List<(uint Guid, byte Percent)> Entries = new List<(uint, byte)>();
            public string Error;
        }

        public static Result Decode(byte[] b)
        {
            var r = new Result();
            if (b.Length < 12 || BitConverter.ToUInt32(b, 0) != 1 || b[5] != 0 || b[6] != 0 || b[7] != 0)
            {
                r.Error = "bad header";
                return r;
            }

            r.Kind = b[4];
            r.Count = BitConverter.ToUInt32(b, 8);
            if (b.Length != 12 + r.Count * 5)
            {
                r.Error = $"length {b.Length} for count {r.Count}";
                return r;
            }

            for (var i = 0; i < r.Count; i++)
                r.Entries.Add((BitConverter.ToUInt32(b, 12 + i * 5), b[12 + i * 5 + 4]));

            return r;
        }
    }

    /// <summary>What a reader of the v1 contract holds after applying every message in order.</summary>
    internal sealed class ClientModel
    {
        private readonly object gate = new object();
        private readonly Dictionary<uint, byte> held = new Dictionary<uint, byte>();
        // what was last SENT below 100, which sender rule 4 is about: a DeleteObject does not change it
        private readonly HashSet<uint> sentBelow100 = new HashSet<uint>();
        private readonly HashSet<uint> forgottenWithoutDelete = new HashSet<uint>();

        /// <summary>Recorded rather than thrown: the tracker swallows what its send callback throws.</summary>
        public readonly ConcurrentQueue<string> Errors = new ConcurrentQueue<string>();

        public void Apply(byte[] bytes)
        {
            var r = HealthFeedTestDecoder.Decode(bytes);
            if (r.Error != null)
            {
                Errors.Enqueue("undecodable message: " + r.Error);
                return;
            }

            for (var i = 1; i < r.Entries.Count; i++)
                if (r.Entries[i].Guid <= r.Entries[i - 1].Guid)
                    Errors.Enqueue("entries not sorted and unique");

            if (r.Entries.Any(e => e.Percent > 100))
                Errors.Enqueue("percent over 100");
            if (r.Count > 256)
                Errors.Enqueue("more than 256 entries");

            lock (gate)
            {
                switch ((HealthFeedKind)r.Kind)
                {
                    case HealthFeedKind.Snapshot:
                        if (r.Entries.Any(e => e.Percent == 100))
                            Errors.Enqueue("Snapshot carried 100");
                        held.Clear();
                        sentBelow100.Clear();
                        foreach (var e in r.Entries)
                        {
                            held[e.Guid] = e.Percent;
                            sentBelow100.Add(e.Guid);
                        }
                        break;
                    case HealthFeedKind.Delta:
                        if (r.Count == 0)
                            Errors.Enqueue("empty Delta");
                        foreach (var e in r.Entries)
                        {
                            if (e.Percent != 100)
                            {
                                held[e.Guid] = e.Percent;
                                sentBelow100.Add(e.Guid);
                            }
                            else
                            {
                                if (!sentBelow100.Remove(e.Guid))
                                    Errors.Enqueue($"100 sent for 0x{e.Guid:X8}, which was not last sent below 100");
                                held.Remove(e.Guid);
                            }
                        }
                        break;
                    case HealthFeedKind.Disabled:
                        if (r.Count != 0)
                            Errors.Enqueue("Disabled carried entries");
                        held.Clear();
                        sentBelow100.Clear();
                        break;
                    default:
                        Errors.Enqueue("unknown kind");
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

        /// <summary>The percent the client would draw: 100 when it holds no entry.</summary>
        public byte Get(uint guid)
        {
            lock (gate)
                return held.TryGetValue(guid, out var p) ? p : (byte)100;
        }
    }

    /// <summary>A tracker wired to a manual clock and a recording send; <see cref="Flush"/> is one coalesce window.</summary>
    internal sealed class TrackerRig
    {
        public readonly ManualClock Clock = new ManualClock();
        public readonly List<IHealthFeedSource> Known = new List<IHealthFeedSource>();
        public readonly List<byte[]> Sent = new List<byte[]>();
        public volatile bool Enabled = true;
        public HealthFeedTracker Tracker;

        public TrackerRig(params IHealthFeedSource[] known)
        {
            Known.AddRange(known);
            Tracker = new HealthFeedTracker(
                () => Known.ToList(),
                Sent.Add,
                () => Enabled,
                1,
                Clock);
        }

        public List<HealthFeedTestDecoder.Result> Flush()
        {
            var before = Sent.Count;

            Tracker.Flush();
            Clock.Advance(100);

            return Sent.Skip(before).Select(HealthFeedTestDecoder.Decode).ToList();
        }

        public string LastHex => Convert.ToHexString(Sent[Sent.Count - 1]).ToLowerInvariant();
    }
}
