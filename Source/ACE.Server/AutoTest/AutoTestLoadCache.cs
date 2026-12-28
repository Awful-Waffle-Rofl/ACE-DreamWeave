using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace ACE.Server.AutoTest
{
    /// <summary>
    /// Non-blocking cache for a /test lookup that reads the world database: the first ask for a key starts the load on a worker and answers "not yet" (the
    /// caller replies PEND and the runner retries); a finished load is kept for <see cref="TtlMs"/> (a content reload then shows up); a load that threw is
    /// kept as <c>emptyValue</c> for the same time and logged. The player's action queue never waits on the database.
    /// </summary>
    internal class AutoTestLoadCache<TKey, TValue> where TKey : notnull
    {
        public const long TtlMs = 5 * 60 * 1000;

        private static readonly log4net.ILog log = log4net.LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        private sealed class Entry
        {
            public Task<TValue> Task;
            public long StartedMs;
        }

        private readonly Func<TKey, TValue> load;
        private readonly TValue emptyValue;
        private readonly Func<TKey, string> describe;
        private readonly Func<long> nowMs;
        private readonly ConcurrentDictionary<TKey, Entry> entries = new ConcurrentDictionary<TKey, Entry>();

        public AutoTestLoadCache(Func<TKey, TValue> load, TValue emptyValue, Func<TKey, string> describe, Func<long> nowMs = null)
        {
            this.load = load;
            this.emptyValue = emptyValue;
            this.describe = describe;
            this.nowMs = nowMs ?? (() => Environment.TickCount64);
        }

        /// <summary>True with the value when it is loaded; false (a load is under way) otherwise.</summary>
        public bool TryGet(TKey key, out TValue value)
        {
            if (entries.TryGetValue(key, out var entry))
            {
                if (!entry.Task.IsCompleted)
                {
                    value = default;
                    return false;
                }

                if (nowMs() - entry.StartedMs < TtlMs)
                {
                    value = entry.Task.Result;
                    return true;
                }

                entries.TryRemove(new KeyValuePair<TKey, Entry>(key, entry));
            }

            entries.TryAdd(key, new Entry { StartedMs = nowMs(), Task = Task.Run(() => Run(key)) });
            value = default;
            return false;
        }

        private TValue Run(TKey key)
        {
            try
            {
                var value = load(key);
                return value == null ? emptyValue : value;
            }
            catch (Exception ex)
            {
                log.Error($"[AutoTest] loading {describe(key)} failed", ex);
                return emptyValue;
            }
        }
    }
}
