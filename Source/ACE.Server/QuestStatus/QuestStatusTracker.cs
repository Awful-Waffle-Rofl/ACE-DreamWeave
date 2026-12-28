using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;

using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Managers;
using ACE.Server.WebQuestStatus;
using ACE.Server.WorldObjects;

using log4net;

namespace ACE.Server.QuestStatus
{
    /// <summary>One object the session holds a CreateObject for and whose emote tree can show a marker.</summary>
    public interface IQuestStatusCandidate
    {
        uint Guid { get; }

        /// <summary>The NPC's emote list (Biota.PropertiesEmote), read-only after load.</summary>
        ICollection<PropertiesEmote> Emotes { get; }

        /// <summary>The parsed QuestIndicator overlay (PropertyString 9036); never null.</summary>
        QuestIndicatorSpec Spec { get; }

        bool AllowGive { get; }
    }

    /// <summary>
    /// Time sources for the tracker. <see cref="NowMs"/> is monotonic and drives the 250 ms coalescing and the 5 s sweep;
    /// <see cref="Timestamp"/> / <see cref="TimestampFrequency"/> measure the per-flush budget. Unix time (the wire header
    /// and the cooldown flips) comes from <see cref="IQuestStatusFacts.NowUnix"/>.
    /// </summary>
    public interface IQuestStatusClock
    {
        long NowMs { get; }

        long Timestamp { get; }

        long TimestampFrequency { get; }
    }

    public sealed class SystemQuestStatusClock : IQuestStatusClock
    {
        public static readonly SystemQuestStatusClock Instance = new SystemQuestStatusClock();

        public long NowMs => Environment.TickCount64;

        public long Timestamp => Stopwatch.GetTimestamp();

        public long TimestampFrequency => Stopwatch.Frequency;
    }

    /// <summary>
    /// A creature with emotes, as the tracker sees it. Built on the player's tick from an object TrackObject sent.
    /// </summary>
    public sealed class WorldObjectQuestStatusCandidate : IQuestStatusCandidate
    {
        private readonly WorldObject worldObject;

        public uint Guid { get; }

        public ICollection<PropertiesEmote> Emotes => worldObject.Biota.PropertiesEmote;

        public QuestIndicatorSpec Spec { get; }

        public bool AllowGive => worldObject.AllowGive;

        private static int created;

        /// <summary>Candidates built so far, process-wide. For tests: proves the sweep does not rebuild held ones.</summary>
        internal static int CreatedCount => Volatile.Read(ref created);

        private WorldObjectQuestStatusCandidate(WorldObject worldObject)
        {
            Interlocked.Increment(ref created);
            this.worldObject = worldObject;
            Guid = worldObject.Guid.Full;
            Spec = QuestIndicatorSpec.Parse(worldObject.GetProperty(PropertyString.QuestIndicator));
        }

        /// <summary>A candidate for an object <see cref="QuestStatusCandidate.IsCandidate"/> accepts, or null.</summary>
        public static IQuestStatusCandidate TryCreate(WorldObject worldObject)
            => QuestStatusCandidate.IsCandidate(worldObject) ? new WorldObjectQuestStatusCandidate(worldObject) : null;
    }

    /// <summary>
    /// The quest-status feed of ONE subscribed session (Docs/WebClient/quest-status-v1.md). Exists only after the session
    /// sent QuestStatusSubscribe; <c>Player.QuestStatus</c> is null otherwise, so every hook costs an unsubscribed player
    /// one null check.
    ///
    /// Threading: the On* hook methods may be called from any thread (landblock threads, the network thread). They only
    /// enqueue onto a lock-free queue. <see cref="Flush"/> runs on the player's own tick (Player_Tick) and is the only
    /// place that evaluates, keeps state or sends; nothing else touches that state.
    ///
    /// Flush cadence: at most once per <see cref="CoalesceMs"/>. Evaluation stops when the per-flush time budget is
    /// spent (at least one candidate is always evaluated, so progress is guaranteed); unfinished dirty candidates carry
    /// over. Candidates dirtied by an event (a hook, a flip, a new object) are evaluated before the sweep backlog. A
    /// Snapshot is sent only once every candidate has been evaluated, so it may be assembled over several flushes. A
    /// candidate whose world quest rows are not cached yet is deferred while they load off the tick thread.
    /// </summary>
    public sealed class QuestStatusTracker
    {
        private static readonly ILog log = LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        public const int CoalesceMs = 250;

        public const int SweepMs = 5000;

        public static readonly TimeSpan DefaultBudget = TimeSpan.FromMilliseconds(2);

        /// <summary>Queued hook events past this count collapse into one "re-seed and re-evaluate everything".</summary>
        public const int MaxQueuedEvents = 4096;

        private enum Mode { Snapshot, Live, Disabled }

        private enum EventKind { Resync, Track, Forget, Quest, Quests, Item, AllItems, Npc }

        private readonly struct Event
        {
            public readonly EventKind Kind;
            public readonly uint Id;
            public readonly object Payload;

            public Event(EventKind kind, uint id, object payload)
            {
                Kind = kind;
                Id = id;
                Payload = payload;
            }
        }

        private sealed class State
        {
            public IQuestStatusCandidate Candidate;
            public QuestStatusResult Result;
            public QuestStatusEntry Entry;
        }

        private readonly IQuestStatusFacts facts;
        private readonly Func<IEnumerable<(uint Guid, object Source)>> seed;
        private readonly Action<byte[]> send;
        private readonly Func<bool> enabled;
        private readonly IQuestStatusClock clock;
        private readonly IQuestStatusQuestCache questCache;
        private readonly long budgetTicks;

        private readonly ConcurrentQueue<Event> events = new ConcurrentQueue<Event>();
        private int queuedEvents;
        private int overflowed;

        // ---- owned by the flushing thread only ----
        private readonly Dictionary<uint, State> candidates = new Dictionary<uint, State>();
        private readonly Dictionary<uint, QuestStatusEntry> lastSent = new Dictionary<uint, QuestStatusEntry>();
        private readonly HashSet<uint> dirty = new HashSet<uint>();
        private readonly Queue<uint> urgentOrder = new Queue<uint>();
        private readonly HashSet<uint> urgentQueued = new HashSet<uint>();
        private readonly Queue<uint> backgroundOrder = new Queue<uint>();
        private Mode mode = Mode.Snapshot;
        private long nextFlushMs = long.MinValue;
        private long nextSweepMs;
        private long earliestFlipUnix = long.MaxValue;
        private bool loggedFailure;

        /// <summary>Hook events waiting for the next flush. For tests: proves a hook reached (or did not reach) the queue.</summary>
        internal int QueuedEventCount => Volatile.Read(ref queuedEvents);

        /// <summary>The guids the tracker currently holds as candidates. For tests.</summary>
        internal IReadOnlyCollection<uint> CandidateGuids => candidates.Keys.ToList();

        /// <summary>The version the client asked for, capped at what this server speaks (1).</summary>
        public uint Version { get; private set; }

        /// <param name="facts">The subscribed character, read on the flushing thread only.</param>
        /// <param name="seed">
        /// The candidate objects the session holds right now, as (guid, source) where source is a WorldObject or an
        /// <see cref="IQuestStatusCandidate"/>. Read on the flushing thread on subscribe, re-subscribe, queue overflow and
        /// every 5 s sweep (to reconcile against objects forgotten on a path no hook covers). A candidate is built only
        /// for a guid the tracker does not already hold, so the sweep costs a set walk, not a rebuild.
        /// </param>
        /// <param name="send">Receives each encoded QuestStatusUpdate body (everything after the opcode).</param>
        /// <param name="enabled">The live kill switch (quest_status_feed_enabled).</param>
        /// <param name="questCache">When set, a candidate is evaluated only once its dependency world quests are cached.</param>
        public QuestStatusTracker(IQuestStatusFacts facts, Func<IEnumerable<(uint Guid, object Source)>> seed, Action<byte[]> send, Func<bool> enabled, uint version, IQuestStatusClock clock = null, TimeSpan? budget = null, IQuestStatusQuestCache questCache = null)
        {
            this.facts = facts ?? throw new ArgumentNullException(nameof(facts));
            this.seed = seed ?? (() => Array.Empty<(uint, object)>());
            this.send = send ?? throw new ArgumentNullException(nameof(send));
            this.enabled = enabled ?? (() => true);
            this.clock = clock ?? SystemQuestStatusClock.Instance;
            this.questCache = questCache;

            var b = budget ?? DefaultBudget;
            budgetTicks = Math.Max(1, (long)(b.TotalSeconds * this.clock.TimestampFrequency));

            SetVersion(version);
            Enqueue(new Event(EventKind.Resync, 0, null), force: true);
        }

        private void SetVersion(uint version) => Version = Math.Min(Math.Max(version, 1u), QuestStatusWire.Version);

        // ------------------------------------------------------------------ hooks (any thread, enqueue only)

        /// <summary>Re-subscribe: forces a fresh Snapshot on the next flush.</summary>
        public void RequestResync(uint version)
        {
            SetVersion(version);
            Enqueue(new Event(EventKind.Resync, 0, null), force: true);
        }

        /// <summary>QuestManager write sites: a registry row of this quest changed.</summary>
        public void OnQuestChanged(string questName)
        {
            if (!string.IsNullOrEmpty(questName))
                Enqueue(new Event(EventKind.Quest, 0, questName));
        }

        /// <summary>QuestManager.EraseAll: several registry rows changed.</summary>
        public void OnQuestsChanged(IEnumerable<string> questNames)
        {
            if (questNames != null)
                Enqueue(new Event(EventKind.Quests, 0, questNames.ToList()));
        }

        /// <summary>
        /// Container add / remove, SetStackSize and Player.AdjustStack, when the root owner is this player: the count of
        /// this item's wcid may have changed. A container moving in or out changes the counts of everything inside it, so
        /// it dirties every item-dependent candidate.
        /// </summary>
        public void OnItemChanged(WorldObject item)
        {
            if (item == null)
                return;

            if (item is Container)
                Enqueue(new Event(EventKind.AllItems, 0, null));
            else
                Enqueue(new Event(EventKind.Item, item.WeenieClassId, null));
        }

        /// <summary>Test seam for <see cref="OnItemChanged(WorldObject)"/>.</summary>
        public void OnItemChanged(uint wcid) => Enqueue(new Event(EventKind.Item, wcid, null));

        /// <summary>EmoteManager: an emote chain this NPC ran against this player has fully unwound.</summary>
        public void OnEmoteChainFinished(WorldObject npc)
        {
            if (npc != null)
                OnEmoteChainFinished(npc.Guid.Full);
        }

        public void OnEmoteChainFinished(uint npcGuid) => Enqueue(new Event(EventKind.Npc, npcGuid, null));

        /// <summary>
        /// Player_Tracking.TrackObject: the session now holds a CreateObject for this object. Anything that cannot be a
        /// candidate (see QuestStatusCandidate.IsCandidate) is dropped here, before it costs a queue slot.
        /// </summary>
        public void OnTracked(WorldObject worldObject)
        {
            if (QuestStatusCandidate.IsCandidate(worldObject))
                Enqueue(new Event(EventKind.Track, worldObject.Guid.Full, worldObject));
        }

        public void Track(IQuestStatusCandidate candidate)
        {
            if (candidate != null)
                Enqueue(new Event(EventKind.Track, candidate.Guid, candidate));
        }

        /// <summary>
        /// RemoveTrackedObject and the teleport-flush forget path: forget it. No message: the client drops it on
        /// DeleteObject.
        /// </summary>
        public void OnForgotten(WorldObject worldObject)
        {
            if (worldObject != null)
                OnForgotten(worldObject.Guid.Full);
        }

        public void OnForgotten(uint guid) => Enqueue(new Event(EventKind.Forget, guid, null));

        private void Enqueue(Event e, bool force = false)
        {
            if (!force && Interlocked.Increment(ref queuedEvents) > MaxQueuedEvents)
            {
                Interlocked.Decrement(ref queuedEvents);
                Volatile.Write(ref overflowed, 1);
                return;
            }

            if (force)
                Interlocked.Increment(ref queuedEvents);

            events.Enqueue(e);
        }

        // ------------------------------------------------------------------ flush (the player's tick only)

        /// <summary>
        /// Called every player tick. Never throws: a failure is logged once per tracker and the tick continues.
        /// </summary>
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
            log.Error($"[QuestStatus] {what}", ex);
        }

        private void FlushCore()
        {
            var nowMs = clock.NowMs;

            if (nowMs < nextFlushMs)
                return;

            nextFlushMs = nowMs + CoalesceMs;

            Drain(nowMs);

            bool on;
            try
            {
                on = enabled();
            }
            catch
            {
                on = true;
            }

            var nowUnix = facts.NowUnix;
            var header = ToUnix32(nowUnix);

            if (!on)
            {
                if (mode != Mode.Disabled)
                {
                    send(QuestStatusWire.EncodeDisabled(header));
                    mode = Mode.Disabled;
                    lastSent.Clear();
                }

                ClearDirty();
                return;
            }

            if (mode == Mode.Disabled)
                BeginSnapshot(nowMs);

            if (nowMs >= nextSweepMs)
            {
                nextSweepMs = nowMs + SweepMs;

                // Backstop for forget paths no hook covers: drop candidates the session no longer holds.
                Reconcile();

                foreach (var guid in candidates.Keys)
                    MarkDirty(guid, urgent: false);
            }

            if (nowUnix >= earliestFlipUnix)
            {
                foreach (var state in candidates.Values)
                {
                    if (state.Result?.FlipAtUnix is long flipAt && flipAt <= nowUnix)
                        MarkDirty(state.Candidate.Guid, urgent: true);
                }
            }

            var evaluated = new List<State>();
            var deferred = new List<uint>();

            var started = clock.Timestamp;

            while (TryNextDirty(out var guid))
            {
                if (!candidates.TryGetValue(guid, out var state))
                    continue;

                if (questCache != null && !QuestsCached(state))
                {
                    deferred.Add(guid);
                    continue;
                }

                Evaluate(state);
                evaluated.Add(state);

                if (clock.Timestamp - started >= budgetTicks)
                    break;
            }

            foreach (var guid in deferred)
                MarkDirty(guid, urgent: true);

            RecomputeEarliestFlip();

            if (mode == Mode.Snapshot)
            {
                if (dirty.Count == 0)
                    SendSnapshot(header);
            }
            else
            {
                SendDelta(header, evaluated);
            }
        }

        private void SendSnapshot(uint header)
        {
            var all = candidates.Values
                .Where(s => s.Entry != null && s.Entry.Status != QuestMarker.None)
                .Select(s => s.Entry)
                .OrderBy(e => e.Guid)
                .ToList();

            var first = all.Take(QuestStatusWire.MaxEntries).ToList();

            send(QuestStatusWire.EncodeUpdate(QuestStatusKind.Snapshot, header, first));

            // Committed only once the send succeeded.
            lastSent.Clear();
            foreach (var entry in first)
                lastSent[entry.Guid] = entry;

            mode = Mode.Live;

            // Overflow past 1024 continues as Deltas.
            var rest = all.Skip(QuestStatusWire.MaxEntries).ToList();
            if (rest.Count > 0)
                SendChanges(header, rest, rest.Select(e => (e.Guid, e)).ToList());
        }

        private void SendDelta(uint header, List<State> evaluated)
        {
            var wire = new List<QuestStatusEntry>();
            var commits = new List<(uint guid, QuestStatusEntry entry)>();

            foreach (var state in evaluated)
            {
                var guid = state.Candidate.Guid;

                if (!candidates.ContainsKey(guid))
                    continue;

                lastSent.TryGetValue(guid, out var previous);

                if (state.Entry.Status == QuestMarker.None)
                {
                    if (previous != null)
                    {
                        wire.Add(new QuestStatusEntry { Guid = guid, Status = QuestMarker.None });
                        commits.Add((guid, null));
                    }
                }
                else if (!SameEntry(previous, state.Entry))
                {
                    wire.Add(state.Entry);
                    commits.Add((guid, state.Entry));
                }
            }

            if (wire.Count > 0)
                SendChanges(header, wire.OrderBy(e => e.Guid).ToList(), commits);
        }

        /// <summary>
        /// Sends Delta messages (split at 1024), and only then records what was sent. If a send throws, nothing is
        /// recorded and every changed guid is dirtied again, so the next flush retries instead of believing the client
        /// already has it.
        /// </summary>
        private void SendChanges(uint header, List<QuestStatusEntry> wire, List<(uint guid, QuestStatusEntry entry)> commits)
        {
            try
            {
                for (var i = 0; i < wire.Count; i += QuestStatusWire.MaxEntries)
                    send(QuestStatusWire.EncodeUpdate(QuestStatusKind.Delta, header, wire.Skip(i).Take(QuestStatusWire.MaxEntries).ToList()));
            }
            catch
            {
                foreach (var (guid, _) in commits)
                    MarkDirty(guid, urgent: true);
                throw;
            }

            foreach (var (guid, entry) in commits)
            {
                if (entry == null)
                    lastSent.Remove(guid);
                else
                    lastSent[guid] = entry;
            }
        }

        private bool QuestsCached(State state)
        {
            var emotes = state.Candidate.Emotes;

            if (emotes == null)
                return true;

            return questCache.EnsureCached(QuestStatusIndex.For(emotes).QuestDependencies);
        }

        private void Drain(long nowMs)
        {
            if (Interlocked.Exchange(ref overflowed, 0) != 0)
            {
                // Hook events were dropped, so the queued ones are an incomplete history: a queued Track whose Forget was
                // dropped would resurrect an object the client no longer holds. Discard the queue FIRST, then rebuild the
                // candidate set from what the session holds now and re-evaluate everything. No Snapshot is forced (the
                // client's store stays valid; changes go out as Deltas) unless a discarded event was a resync.
                var resync = false;

                while (events.TryDequeue(out var dropped))
                {
                    Interlocked.Decrement(ref queuedEvents);

                    if (dropped.Kind == EventKind.Resync)
                        resync = true;
                }

                Reconcile();

                if (resync)
                    BeginSnapshot(nowMs);
                else
                {
                    foreach (var guid in candidates.Keys)
                        MarkDirty(guid, urgent: false);
                }

                return;
            }

            while (events.TryDequeue(out var e))
            {
                Interlocked.Decrement(ref queuedEvents);

                switch (e.Kind)
                {
                    case EventKind.Resync:
                        Reconcile();
                        BeginSnapshot(nowMs);
                        break;

                    case EventKind.Track:
                        var candidate = Resolve(e.Payload);
                        if (candidate != null)
                        {
                            // A CreateObject means the client (re)built the object, possibly after a DeleteObject this
                            // tracker never saw, which dropped the client's entry. Forget what was sent so a non-None
                            // result goes out again.
                            candidates[candidate.Guid] = new State { Candidate = candidate };
                            lastSent.Remove(candidate.Guid);
                            MarkDirty(candidate.Guid, urgent: true);
                        }
                        break;

                    case EventKind.Forget:
                        Forget(e.Id);
                        break;

                    case EventKind.Quest:
                        DirtyByQuest((string)e.Payload);
                        break;

                    case EventKind.Quests:
                        foreach (var quest in (List<string>)e.Payload)
                            DirtyByQuest(quest);
                        break;

                    case EventKind.Item:
                        foreach (var state in candidates.Values)
                        {
                            if (state.Result == null || state.Result.WcidDependencies.Contains(e.Id))
                                MarkDirty(state.Candidate.Guid, urgent: true);
                        }
                        break;

                    case EventKind.AllItems:
                        foreach (var state in candidates.Values)
                        {
                            if (state.Result == null || state.Result.WcidDependencies.Count > 0)
                                MarkDirty(state.Candidate.Guid, urgent: true);
                        }
                        break;

                    case EventKind.Npc:
                        if (candidates.ContainsKey(e.Id))
                            MarkDirty(e.Id, urgent: true);
                        break;
                }
            }
        }

        private void Forget(uint guid)
        {
            candidates.Remove(guid);
            lastSent.Remove(guid);
            dirty.Remove(guid);
        }

        private void DirtyByQuest(string questName)
        {
            if (string.IsNullOrEmpty(questName))
                return;

            var name = QuestManager.GetQuestName(questName);

            foreach (var state in candidates.Values)
            {
                if (state.Result == null || state.Result.QuestDependencies.Contains(name))
                    MarkDirty(state.Candidate.Guid, urgent: true);
            }
        }

        /// <summary>
        /// Makes the candidate set match what the session holds now: objects no longer held are forgotten silently (the
        /// client dropped them on DeleteObject), new ones are added and dirtied. Existing state is kept.
        /// </summary>
        private void Reconcile()
        {
            var held = new HashSet<uint>();

            try
            {
                foreach (var (guid, source) in seed() ?? Array.Empty<(uint, object)>())
                {
                    held.Add(guid);

                    if (candidates.ContainsKey(guid))
                        continue;

                    var candidate = Resolve(source);

                    if (candidate != null)
                    {
                        candidates[guid] = new State { Candidate = candidate };
                        MarkDirty(guid, urgent: true);
                    }
                }
            }
            catch (Exception ex)
            {
                LogOnce("candidate seed failed; the candidate set was left as it was", ex);
                return;
            }

            foreach (var guid in candidates.Keys.Where(g => !held.Contains(g)).ToList())
                Forget(guid);
        }

        private static IQuestStatusCandidate Resolve(object source)
            => source as IQuestStatusCandidate ?? WorldObjectQuestStatusCandidate.TryCreate(source as WorldObject);

        private void BeginSnapshot(long nowMs)
        {
            mode = Mode.Snapshot;
            ClearDirty();

            foreach (var state in candidates.Values)
            {
                state.Result = null;
                state.Entry = null;
                MarkDirty(state.Candidate.Guid, urgent: false);
            }

            // A full evaluation is about to happen: the sweep restarts from here.
            nextSweepMs = nowMs + SweepMs;
        }

        /// <summary>
        /// Marks a candidate for evaluation. Event marks (urgent) are evaluated before the sweep / snapshot backlog, so a
        /// hook's change is not queued behind a 5 s sweep of a large candidate set.
        /// </summary>
        private void MarkDirty(uint guid, bool urgent)
        {
            var added = dirty.Add(guid);

            if (urgent)
            {
                if (urgentQueued.Add(guid))
                    urgentOrder.Enqueue(guid);
            }
            else if (added)
            {
                backgroundOrder.Enqueue(guid);
            }
        }

        private bool TryNextDirty(out uint guid)
        {
            while (urgentOrder.Count > 0)
            {
                guid = urgentOrder.Dequeue();
                urgentQueued.Remove(guid);

                if (dirty.Remove(guid))
                    return true;
            }

            while (backgroundOrder.Count > 0)
            {
                guid = backgroundOrder.Dequeue();

                if (dirty.Remove(guid))
                    return true;
            }

            guid = 0;
            return false;
        }

        private void ClearDirty()
        {
            dirty.Clear();
            urgentOrder.Clear();
            urgentQueued.Clear();
            backgroundOrder.Clear();
        }

        private void Evaluate(State state)
        {
            QuestStatusResult result;

            try
            {
                result = QuestStatusEvaluator.Evaluate(state.Candidate.Emotes, facts, state.Candidate.Spec, state.Candidate.AllowGive);
            }
            catch (Exception ex)
            {
                LogOnce($"evaluation of 0x{state.Candidate.Guid:X8} failed; it shows no marker", ex);
                result = new QuestStatusResult(QuestMarker.None, null, null, null, null);
            }

            state.Result = result;
            state.Entry = ToEntry(state.Candidate, result);
        }

        private static QuestStatusEntry ToEntry(IQuestStatusCandidate candidate, QuestStatusResult result)
        {
            var entry = new QuestStatusEntry { Guid = candidate.Guid, Status = result.Status };

            if (result.Status == QuestMarker.None)
                return entry;

            if (result.FlipAtUnix is long flipAt && result.FlipStatus is QuestMarker flipStatus)
            {
                entry.FlipAtUnix = ToUnix32(flipAt);
                entry.FlipStatus = flipStatus;
            }

            var spec = candidate.Spec ?? QuestIndicatorSpec.Default;

            // Text comes from the authored overlay only (spoiler rule, design section 8).
            entry.Title = spec.Title;
            entry.Hint = spec.Hint;

            return entry;
        }

        private void RecomputeEarliestFlip()
        {
            var earliest = long.MaxValue;

            foreach (var state in candidates.Values)
            {
                if (state.Result?.FlipAtUnix is long flipAt && flipAt < earliest)
                    earliest = flipAt;
            }

            earliestFlipUnix = earliest;
        }

        private static bool SameEntry(QuestStatusEntry a, QuestStatusEntry b)
        {
            if (a == null || b == null)
                return a == b;

            return a.Guid == b.Guid
                && a.Status == b.Status
                && a.FlipAtUnix == b.FlipAtUnix
                && (!a.FlipAtUnix.HasValue || a.FlipStatus == b.FlipStatus)
                && string.Equals(a.Title, b.Title, StringComparison.Ordinal)
                && string.Equals(a.Hint, b.Hint, StringComparison.Ordinal);
        }

        private static uint ToUnix32(long unix) => unix <= 0 ? 0u : unix >= uint.MaxValue ? uint.MaxValue : (uint)unix;
    }
}
