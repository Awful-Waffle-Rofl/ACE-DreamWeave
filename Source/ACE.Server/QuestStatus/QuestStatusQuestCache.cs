using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using ACE.Database;
using ACE.Database.Models.World;

using log4net;

namespace ACE.Server.QuestStatus
{
    /// <summary>
    /// The world quest table as the quest-status feed reads it: never a database query on the caller's thread.
    /// WorldDatabaseWithEntityCache.GetCachedQuest runs a synchronous EF query on a cache miss, which on the player's
    /// tick no time budget could bound. Here a miss starts a background warm and the caller defers.
    /// </summary>
    public interface IQuestStatusQuestCache
    {
        /// <summary>
        /// True when the world quest row for this name is known (possibly known to be absent: <paramref name="quest"/>
        /// null). False on a miss: a warm is started and the caller must not block on it.
        /// </summary>
        bool TryGet(string questName, out Quest quest);

        /// <summary>True when every name is known. Otherwise starts a background warm of the missing ones and returns false.</summary>
        bool EnsureCached(IEnumerable<string> questNames);
    }

    /// <summary>
    /// Production cache. A hit is a peek at WorldDatabaseWithEntityCache's ConcurrentDictionary (TryGetCachedQuest, no
    /// query) or at this cache's own results. A miss queues the name for a background load through GetCachedQuest.
    ///
    /// - At most <see cref="MaxConcurrentLoads"/> loads run at once (a drain loop per worker over one queue), so the first
    ///   subscriber after a restart, standing near many distinct quests, cannot flood the database pool that gameplay
    ///   saves share, or park thread-pool threads on synchronous queries.
    /// - A name is queued once while it is in flight.
    /// - A load that throws is remembered as absent for <see cref="FailureRetry"/>, then treated as a miss again, so a
    ///   transient database error neither holds an NPC (or a Snapshot) back forever nor hides the quest forever.
    ///
    /// Filling WorldDatabaseWithEntityCache from a worker is safe: its quest cache is a ConcurrentDictionary and every
    /// GetCachedQuest call opens its own WorldDbContext.
    /// </summary>
    public sealed class WorldQuestStatusQuestCache : IQuestStatusQuestCache
    {
        private static readonly ILog log = LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        public const int MaxConcurrentLoads = 4;

        public static readonly TimeSpan FailureRetry = TimeSpan.FromSeconds(60);

        public static readonly WorldQuestStatusQuestCache Instance = new WorldQuestStatusQuestCache(
            name => DatabaseManager.World.GetCachedQuest(name),
            (string name, out Quest quest) => DatabaseManager.World.TryGetCachedQuest(name, out quest));

        public delegate bool PeekDelegate(string questName, out Quest quest);

        private readonly Func<string, Quest> loader;
        private readonly PeekDelegate peek;
        private readonly Func<long> nowMs;

        private readonly ConcurrentDictionary<string, Quest> loaded = new ConcurrentDictionary<string, Quest>(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, long> failedAtMs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, byte> inFlight = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        private readonly ConcurrentQueue<string> pending = new ConcurrentQueue<string>();
        private int workers;

        /// <param name="loader">The blocking load (production: GetCachedQuest). Only ever called on a worker.</param>
        /// <param name="peek">A non-blocking look at an existing cache (production: TryGetCachedQuest); optional.</param>
        /// <param name="nowMs">Monotonic milliseconds, for the failure retry; defaults to Environment.TickCount64.</param>
        public WorldQuestStatusQuestCache(Func<string, Quest> loader, PeekDelegate peek = null, Func<long> nowMs = null)
        {
            this.loader = loader ?? throw new ArgumentNullException(nameof(loader));
            this.peek = peek;
            this.nowMs = nowMs ?? (() => Environment.TickCount64);
        }

        /// <summary>Names queued or loading. For tests.</summary>
        internal int InFlightCount => inFlight.Count;

        public bool TryGet(string questName, out Quest quest)
        {
            // With a peek (production) the world cache is the only store: GetCachedQuest fills it, and a cache clear there
            // must not leave a stale copy here. Without one (tests), this cache keeps the loaded rows itself.
            if (peek != null ? peek(questName, out quest) : loaded.TryGetValue(questName, out quest))
                return true;

            if (failedAtMs.TryGetValue(questName, out var failedAt))
            {
                if (nowMs() - failedAt < (long)FailureRetry.TotalMilliseconds)
                {
                    quest = null;
                    return true;
                }

                failedAtMs.TryRemove(questName, out _);
            }

            Warm(questName);
            quest = null;
            return false;
        }

        public bool EnsureCached(IEnumerable<string> questNames)
        {
            var all = true;

            foreach (var name in questNames)
            {
                if (!TryGet(name, out _))
                    all = false;
            }

            return all;
        }

        private void Warm(string questName)
        {
            if (!inFlight.TryAdd(questName, 0))
                return;

            pending.Enqueue(questName);
            StartWorkers();
        }

        private void StartWorkers()
        {
            while (!pending.IsEmpty)
            {
                var current = Volatile.Read(ref workers);

                if (current >= MaxConcurrentLoads)
                    return;

                if (Interlocked.CompareExchange(ref workers, current + 1, current) == current)
                    Task.Run(Drain);
            }
        }

        private void Drain()
        {
            try
            {
                while (pending.TryDequeue(out var name))
                {
                    try
                    {
                        var quest = loader(name);

                        if (peek == null)
                            loaded[name] = quest;
                    }
                    catch (Exception ex)
                    {
                        failedAtMs[name] = nowMs();
                        log.Warn($"[QuestStatus] could not load world quest '{name}'; treated as absent for {FailureRetry.TotalSeconds:0} s", ex);
                    }
                    finally
                    {
                        inFlight.TryRemove(name, out _);
                    }
                }
            }
            finally
            {
                Interlocked.Decrement(ref workers);
            }

            // A name enqueued after this worker's last TryDequeue but while it still counted itself as running
            // would otherwise wait for the next miss.
            if (!pending.IsEmpty)
                StartWorkers();
        }
    }
}
