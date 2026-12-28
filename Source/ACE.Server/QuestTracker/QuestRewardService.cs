using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using ACE.Database;
using ACE.Database.Models.World;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Managers;
using ACE.Server.QuestStatus;
using ACE.Server.WebQuestStatus;

using log4net;

namespace ACE.Server.QuestTracker
{
    /// <summary>
    /// The server's <see cref="IQuestRewardSource"/>: each guide's reward block, derived from its turn-in NPC's emotes by
    /// <see cref="QuestRewardSummary"/> and cached by guide INSTANCE. A catalog reload builds new guide instances, so the old results drop
    /// with the old catalog and the new one is computed again; emote data changed by <c>@import-sql</c> is picked up at the next reload.
    ///
    /// Never blocks the caller: <see cref="Get"/> is one table lookup. The first miss for a catalog starts ONE background pass over every
    /// guide of that catalog (so nothing runs at startup before the world database is up: the catalog loads from content files at
    /// startup, the world database is read only once a player is online); guides answer Pending until it finishes, then
    /// <see cref="Epoch"/> changes and every live tracker re-sends its block as Derived or Unknown. A guide whose derivation throws is
    /// Unknown, never a guess, and is tried again at the first <see cref="Get"/> after a backoff (30 seconds, doubling, at most 10
    /// minutes), so a database that was down at the first pass is not remembered until the next catalog reload.
    ///
    /// A reload of unchanged content does not send every tracker back through Pending: a guide whose reward-relevant definition
    /// (<see cref="Fingerprint"/>) matches the last block this service settled for the same id answers THAT block at once, as a provisional
    /// answer, while the pass derives it again. The pass always derives again, so changed emote data (<c>@import-sql</c>) still wins; the
    /// epoch moves only when the new derivation differs from what <see cref="Get"/> was answering, so an unchanged reload leaves the
    /// catalog hash, and every client's cached catalog, alone.
    /// </summary>
    public sealed class QuestRewardService : IQuestRewardSource
    {
        private static readonly ILog log = LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        /// <summary>The process-wide service the web quest tracker uses.</summary>
        public static QuestRewardService Shared { get; } = new QuestRewardService(new DatabaseQuestRewardWorld(), () => QuestGuideCatalog.Current);

        private readonly IQuestRewardWorld world;
        private readonly Func<QuestGuideCatalog> catalog;
        private readonly Action<Action> background;
        private readonly ConditionalWeakTable<QuestGuide, QuestRewardBlock> blocks = new();
        private readonly ConditionalWeakTable<QuestGuideCatalog, object> started = new();
        private readonly ConditionalWeakTable<QuestGuide, Failure> failures = new();
        private readonly ConditionalWeakTable<QuestGuideCatalog, RetryState> retries = new();
        private readonly ConcurrentDictionary<string, Settled> settled = new(StringComparer.Ordinal);
        private readonly Func<DateTime> utcNow;
        private readonly object startLock = new();
        private int epoch;

        /// <summary>The first backoff before a failed guide is derived again.</summary>
        public static readonly TimeSpan FirstRetryDelay = TimeSpan.FromSeconds(30);

        /// <summary>The longest backoff.</summary>
        public static readonly TimeSpan MaxRetryDelay = TimeSpan.FromMinutes(10);

        /// <summary>The last block a pass settled for a guide id, with the fingerprint of the definition it was derived from.</summary>
        private sealed record Settled(string Fingerprint, QuestRewardBlock Block);

        private sealed class Failure
        {
            public Failure(int attempts, DateTime retryAt)
            {
                Attempts = attempts;
                RetryAt = retryAt;
            }

            public int Attempts { get; }
            public DateTime RetryAt { get; }
        }

        /// <summary>One per catalog: whether a retry pass is queued or running, so the guides that fail together retry together, in one pass.</summary>
        private sealed class RetryState
        {
            public int Queued;
        }

        /// <param name="background">Runs the build off the calling thread; defaults to the thread pool. A test passes a queue it drains by hand.</param>
        public QuestRewardService(IQuestRewardWorld world, Func<QuestGuideCatalog> catalog, Action<Action> background = null, Func<DateTime> utcNow = null)
        {
            this.world = world ?? throw new ArgumentNullException(nameof(world));
            this.catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
            this.background = background ?? (work => Task.Run(work));
            this.utcNow = utcNow ?? (() => DateTime.UtcNow);
        }

        public int Epoch => Volatile.Read(ref epoch);

        public QuestRewardBlock Get(QuestGuide guide)
        {
            if (guide == null)
                return QuestRewardBlock.Unknown;

            if (blocks.TryGetValue(guide, out var known))
                return known;

            var current = catalog();

            // A guide that is not in the live catalog (a stale reference) is never derived: Unknown, not Pending forever.
            if (current == null || !ReferenceEquals(current.Get(guide.Id), guide))
                return QuestRewardBlock.Unknown;

            // A curated "replace" block needs no database, so it is answered at once, never Pending.
            if (guide.Rewards?.Mode == QuestGuideRewards.Replace)
                return blocks.GetValue(guide, g => QuestRewardSummary.ForGuide(g, world, null, out _));

            lock (startLock)
            {
                if (blocks.TryGetValue(guide, out known))
                    return known;

                // A guide whose derivation failed answers Unknown, and is derived again once its backoff has passed.
                if (failures.TryGetValue(guide, out var failure))
                {
                    if (utcNow() >= failure.RetryAt)
                        TryQueuePass(current);

                    return QuestRewardBlock.Unknown;
                }

                if (!started.TryGetValue(current, out _))
                {
                    started.Add(current, new object());
                    TryQueuePass(current);
                }
            }

            return Provisional(guide) ?? new QuestRewardBlock(QuestRewardStatus.Pending, 0, Array.Empty<string>());
        }

        /// <summary>The block settled for the same guide id when its reward-relevant definition is unchanged, else null.</summary>
        private QuestRewardBlock Provisional(QuestGuide guide)
            => settled.TryGetValue(guide.Id, out var s) && s.Fingerprint == Fingerprint(guide) ? s.Block : null;

        /// <summary>
        /// Everything of a guide that the reward derivation reads: its id, the anchor stamps, the candidate NPC wcids, the item wcids, the
        /// hand-in roots, and the curated rewards block. Used only to decide whether the previous block may be shown while the pass runs
        /// again, so a field missed here costs one stale answer until the pass finishes, never a permanent one.
        /// </summary>
        public static string Fingerprint(QuestGuide guide)
        {
            var sb = new System.Text.StringBuilder();
            sb.Append(guide.Id).Append('|');
            sb.Append(string.Join(",", QuestRewardSummary.Anchors(guide).OrderBy(a => a, StringComparer.OrdinalIgnoreCase).Select(a => a.ToLowerInvariant()))).Append('|');
            sb.Append(string.Join(",", QuestRewardSummary.Candidates(guide))).Append('|');
            sb.Append(string.Join(",", QuestRewardSummary.ItemsOf(guide).OrderBy(w => w))).Append('|');

            var roots = QuestRewardSummary.RootsOf(guide);

            if (roots != null)
                sb.Append(string.Join(",", roots.Items)).Append('/').Append(string.Join(",", roots.Npcs)).Append('/').Append(roots.Talk);

            sb.Append('|');

            if (guide.Rewards is { } r)
            {
                sb.Append(r.Mode).Append('/').Append(r.Mask).Append('/');

                foreach (var line in r.Lines)
                    sb.Append(line.Length).Append(':').Append(line).Append(';');
            }

            return sb.ToString();
        }

        /// <summary>Whether two blocks say the same thing to a client (the record's own equality compares the line list by reference).</summary>
        internal static bool SameBlock(QuestRewardBlock a, QuestRewardBlock b)
            => a.Status == b.Status && a.Flags == b.Flags && a.Categories == b.Categories && a.Lines.SequenceEqual(b.Lines);

        /// <summary>
        /// Queues one pass over the catalog unless one is already queued or running (the first pass included): a retry never overlaps a
        /// slow first pass, and guides that fail together retry together.
        /// </summary>
        private void TryQueuePass(QuestGuideCatalog current)
        {
            var state = retries.GetOrCreateValue(current);

            if (Interlocked.CompareExchange(ref state.Queued, 1, 0) != 0)
                return;

            background(() =>
            {
                try
                {
                    Build(current);
                }
                finally
                {
                    Volatile.Write(ref state.Queued, 0);
                }
            });
        }

        /// <summary>
        /// Derives every guide of the catalog that has no block yet (and, on a retry, whose backoff has passed), then bumps
        /// <see cref="Epoch"/> when what <see cref="Get"/> answers changed for some guide. Public so a test can run it directly.
        /// </summary>
        public void Build(QuestGuideCatalog target)
        {
            var changed = false;

            try
            {
                IReadOnlyDictionary<string, IReadOnlyList<uint>> reverse = null;
                Exception reverseError = null;

                IReadOnlyDictionary<string, IReadOnlyList<uint>> Reverse()
                {
                    // Latched only once the query has returned: a throw leaves it unbuilt, so every later guide of this pass throws too and
                    // is retried, instead of being told "no writers" and cached as Unknown for good.
                    // A failure is remembered for the rest of the pass and rethrown: the failing query is not re-issued once per guide.
                    if (reverseError != null)
                        throw new InvalidOperationException("The reverse index of stamp writers failed earlier in this pass.", reverseError);

                    if (reverse == null)
                    {
                        try
                        {
                            var anchors = target.Guides.SelectMany(g => QuestRewardSummary.Anchors(g)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                            reverse = world.WcidsByStamp(anchors);
                        }
                        catch (Exception ex)
                        {
                            reverseError = ex;
                            throw;
                        }
                    }

                    return reverse;
                }

                foreach (var guide in target.Guides)
                {
                    // A retry pass derives only what has no block yet, and not a guide still inside its own backoff.
                    if (blocks.TryGetValue(guide, out _))
                        continue;

                    if (failures.TryGetValue(guide, out var waiting) && waiting.RetryAt > utcNow())
                        continue;

                    // What Get was answering until now: Unknown for a guide in failure backoff, else the provisional block of an unchanged guide, else Pending (null).
                    var before = failures.TryGetValue(guide, out _) ? QuestRewardBlock.Unknown : Provisional(guide);

                    try
                    {
                        var block = QuestRewardSummary.ForGuide(guide, world, Reverse, out _);
                        blocks.AddOrUpdate(guide, block);
                        settled[guide.Id] = new Settled(Fingerprint(guide), block);
                        failures.Remove(guide);
                        changed |= before == null || !SameBlock(before, block);
                    }
                    catch (Exception ex)
                    {
                        log.Warn($"Quest reward summary for guide '{guide.Id}' failed; it stays Unknown until retried: {ex.Message}");

                        // Pending (or a different provisional block) becomes Unknown the first time; a failed retry leaves Unknown as it was.
                        changed |= before == null || !SameBlock(before, QuestRewardBlock.Unknown);
                        Fail(guide);
                    }
                }
            }
            catch (Exception ex)
            {
                log.Error($"Quest reward summary build failed: {ex}");

                foreach (var guide in target.Guides.Where(g => !blocks.TryGetValue(g, out _)))
                {
                    var before = failures.TryGetValue(guide, out _) ? QuestRewardBlock.Unknown : Provisional(guide);
                    changed |= before == null || !SameBlock(before, QuestRewardBlock.Unknown);
                    Fail(guide);
                }
            }
            finally
            {
                if (changed)
                    Interlocked.Increment(ref epoch);
            }
        }

        private void Fail(QuestGuide guide)
        {
            var attempts = failures.TryGetValue(guide, out var previous) ? previous.Attempts + 1 : 1;
            var delay = TimeSpan.FromTicks(Math.Min(MaxRetryDelay.Ticks, FirstRetryDelay.Ticks << Math.Min(attempts - 1, 20)));

            failures.AddOrUpdate(guide, new Failure(attempts, utcNow() + delay));
        }
    }

    /// <summary>The production <see cref="IQuestRewardWorld"/>: weenies through the world database's entity cache, the reverse index by one query.</summary>
    public sealed class DatabaseQuestRewardWorld : IQuestRewardWorld
    {
        private static readonly uint[] StampTypes =
        {
            (uint)EmoteType.StampQuest,
            (uint)EmoteType.SetQuestCompletions,
            (uint)EmoteType.IncrementQuest,
            (uint)EmoteType.UpdateQuest,
        };

        public QuestRewardNpc GetNpc(uint wcid)
        {
            var weenie = DatabaseManager.World.GetCachedWeenie(wcid);

            if (weenie?.PropertiesEmote == null || weenie.PropertiesEmote.Count == 0)
                return null;

            return new QuestRewardNpc(weenie.PropertiesEmote, weenie.GetProperty(PropertyBool.AllowGive) ?? false);
        }

        public QuestRewardItem GetItem(uint wcid)
        {
            var weenie = DatabaseManager.World.GetCachedWeenie(wcid);

            if (weenie == null)
                return null;

            return ItemFrom(weenie);
        }

        /// <summary>The item facts the reward classifier reads, taken from a weenie. Static so a test can pin each property to its field.</summary>
        public static QuestRewardItem ItemFrom(ACE.Entity.Models.Weenie weenie)
            => new QuestRewardItem(
                weenie.GetName(),
                weenie.PropertiesGenerator != null && weenie.PropertiesGenerator.Count > 0,
                weenie.WeenieType,
                (ItemType)(weenie.GetProperty(PropertyInt.ItemType) ?? 0),
                (EquipMask)(weenie.GetProperty(PropertyInt.ValidLocations) ?? 0),
                weenie.GetProperty(PropertyInt.WeaponSkill),
                weenie.GetProperty(PropertyInt.AmmoType),
                weenie.GetProperty(PropertyInt.WeaponType));

        public IReadOnlyDictionary<string, IReadOnlyList<uint>> WcidsByStamp(IReadOnlyCollection<string> stamps)
        {
            var wanted = new HashSet<string>(stamps, StringComparer.OrdinalIgnoreCase);
            var list = wanted.ToList();
            var byStamp = new Dictionary<string, HashSet<uint>>(StringComparer.OrdinalIgnoreCase);

            using var context = new WorldDbContext();

            // Exact quest names in one pass, plus the rows that carry an "@comment" suffix (QuestManager.GetQuestName strips it), which an
            // exact match would miss. Both are filtered again in memory under the same rule the live emote uses.
            var rows = (from a in context.WeeniePropertiesEmoteAction
                        join e in context.WeeniePropertiesEmote on a.EmoteId equals e.Id
                        where StampTypes.Contains(a.Type) && a.Message != null && (list.Contains(a.Message) || a.Message.Contains("@"))
                        select new { e.ObjectId, a.Message }).Distinct().ToList();

            foreach (var row in rows)
            {
                var name = QuestManager.GetQuestName(row.Message);

                if (!wanted.Contains(name))
                    continue;

                if (!byStamp.TryGetValue(name, out var set))
                    byStamp[name] = set = new HashSet<uint>();

                set.Add(row.ObjectId);
            }

            return byStamp.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<uint>)kv.Value.OrderBy(w => w).ToList(), StringComparer.OrdinalIgnoreCase);
        }
    }
}
