using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

namespace ACE.Server.QuestTracker
{
    /// <summary>
    /// The static catalog as encoded once for a catalog instance and a reward epoch (Docs/WebClient/quest-tracker-v3.md to quest-tracker-v5.md, and quest-tracker-v9.md): the guides in
    /// catalog order, each guide's encoded entry, the catalog hash and the chunk plan, in four encodings built together from one reward read: the v3 one (the
    /// plain properties, byte-identical to what v3 always sent), the v4 one (entries with the requiresGuides tail, its own hash and chunk plan, the
    /// <c>V4</c> properties), the v5 one (the v4 entry plus the season tail, the <c>V5</c> properties) and the v9 one (the v5 entry plus recommendedMax, the
    /// <c>V9</c> properties). A session uses the encoding of its wire version (<see cref="EntriesFor"/>, <see cref="HashFor"/>, <see cref="ChunksFor"/>).
    /// Shared by every session, so the cost is paid once per catalog load and once per reward step, never per request.
    /// </summary>
    public sealed class QuestCatalogSnapshot
    {
        public QuestCatalogSnapshot(QuestGuideCatalog source, IReadOnlyList<QuestGuide> guides, IReadOnlyList<byte[]> entries, ulong hash, int pendingCount, IReadOnlyList<(int Start, int Count)> chunks,
            IReadOnlyList<byte[]> entriesV4 = null, ulong hashV4 = 0, IReadOnlyList<(int Start, int Count)> chunksV4 = null, QuestSeasonWindows windows = null,
            IReadOnlyList<byte[]> entriesV5 = null, ulong hashV5 = 0, IReadOnlyList<(int Start, int Count)> chunksV5 = null,
            IReadOnlyList<byte[]> entriesV9 = null, ulong hashV9 = 0, IReadOnlyList<(int Start, int Count)> chunksV9 = null,
            long windowsValidUntilUnix = long.MaxValue)
        {
            WindowsValidUntilUnix = windowsValidUntilUnix;
            Windows = windows ?? QuestSeasonWindows.None;
            Source = source;
            Guides = guides;
            Entries = entries;
            Hash = hash;
            PendingCount = pendingCount;
            Chunks = chunks;
            EntriesV4 = entriesV4 ?? entries;
            HashV4 = entriesV4 == null ? hash : hashV4;
            ChunksV4 = chunksV4 ?? chunks;
            EntriesV5 = entriesV5 ?? EntriesV4;
            HashV5 = entriesV5 == null ? HashV4 : hashV5;
            ChunksV5 = chunksV5 ?? ChunksV4;
            EntriesV9 = entriesV9 ?? EntriesV5;
            HashV9 = entriesV9 == null ? HashV5 : hashV9;
            ChunksV9 = chunksV9 ?? ChunksV5;
        }

        /// <summary>The seasonal guides' display windows, resolved when this snapshot was built (<see cref="QuestSeasonWindows.For"/>). Beside the snapshot, never on the immutable guide.</summary>
        public QuestSeasonWindows Windows { get; }

        /// <summary>The entries carry the windows in force when they were built; past this time one of them has ended and the snapshot is rebuilt.</summary>
        public long WindowsValidUntilUnix { get; }

        /// <summary>The catalog this was built from.</summary>
        public QuestGuideCatalog Source { get; }

        /// <summary>The guides in catalog order (ascending id, ordinal): position i is status record i.</summary>
        public IReadOnlyList<QuestGuide> Guides { get; }

        /// <summary>Each guide's encoded v3 entry (length prefix included): the bytes the v3 hash covers.</summary>
        public IReadOnlyList<byte[]> Entries { get; }

        /// <summary>The v3 catalog hash.</summary>
        public ulong Hash { get; }

        /// <summary>Each guide's encoded v4 entry (the v3 entry plus the requiresGuides tail): the bytes the v4 hash covers.</summary>
        public IReadOnlyList<byte[]> EntriesV4 { get; }

        /// <summary>The v4 catalog hash.</summary>
        public ulong HashV4 { get; }

        public IReadOnlyList<(int Start, int Count)> ChunksV4 { get; }

        /// <summary>Each guide's encoded v5 entry (the v4 entry plus the season tail): the bytes the v5 hash covers.</summary>
        public IReadOnlyList<byte[]> EntriesV5 { get; }

        /// <summary>The v5 catalog hash.</summary>
        public ulong HashV5 { get; }

        public IReadOnlyList<(int Start, int Count)> ChunksV5 { get; }

        /// <summary>Each guide's encoded v9 entry (the v5 entry plus recommendedMax): the bytes the v9 hash covers.</summary>
        public IReadOnlyList<byte[]> EntriesV9 { get; }

        /// <summary>The v9 catalog hash.</summary>
        public ulong HashV9 { get; }

        public IReadOnlyList<(int Start, int Count)> ChunksV9 { get; }

        /// <summary>The entries a session of <paramref name="wireVersion"/> is sent.</summary>
        public IReadOnlyList<byte[]> EntriesFor(uint wireVersion) => wireVersion >= QuestTrackerWire.V9 ? EntriesV9 : wireVersion >= QuestTrackerWire.V5 ? EntriesV5 : wireVersion >= QuestTrackerWire.V4 ? EntriesV4 : Entries;

        /// <summary>The catalog hash a session of <paramref name="wireVersion"/> is told and asks with.</summary>
        public ulong HashFor(uint wireVersion) => wireVersion >= QuestTrackerWire.V9 ? HashV9 : wireVersion >= QuestTrackerWire.V5 ? HashV5 : wireVersion >= QuestTrackerWire.V4 ? HashV4 : Hash;

        /// <summary>The chunk plan of a session of <paramref name="wireVersion"/>.</summary>
        public IReadOnlyList<(int Start, int Count)> ChunksFor(uint wireVersion) => wireVersion >= QuestTrackerWire.V9 ? ChunksV9 : wireVersion >= QuestTrackerWire.V5 ? ChunksV5 : wireVersion >= QuestTrackerWire.V4 ? ChunksV4 : Chunks;

        /// <summary>Guides whose reward summary is still Pending. The hash will change when this reaches 0.</summary>
        public int PendingCount { get; }

        public IReadOnlyList<(int Start, int Count)> Chunks { get; }

        public bool RewardsPending => PendingCount > 0;

        /// <summary>The encoded size of every entry together, for the measurement.</summary>
        public long EntryBytes => Entries.Sum(e => (long)e.Length);
    }

    /// <summary>The v3 catalog and status builders: pure over the catalog, the reward source and the facts.</summary>
    public static class QuestTrackerCatalog
    {
        private sealed class Holder
        {
            public readonly object Lock = new();
            public QuestGuideCatalog Catalog;
            public int Epoch;
            public QuestCatalogSnapshot Snapshot;
        }

        // One holder per reward source: the production source is one object, and a test's own source keeps its snapshots apart from other tests'.
        private static readonly ConditionalWeakTable<IQuestRewardSource, Holder> holders = new();

        /// <summary>
        /// The snapshot of <paramref name="catalog"/> with the reward summaries as <paramref name="rewards"/> holds them now. Built at most once per
        /// (catalog instance, reward epoch), and again once a season window it carries has ended (the next year's window then changes the v5 and v9
        /// hashes, and a client refetches); a call from any thread. Asking for a guide's reward starts the background pass on the first miss, as it does
        /// for a v2 tracker.
        /// </summary>
        public static QuestCatalogSnapshot Snapshot(QuestGuideCatalog catalog, IQuestRewardSource rewards, long? nowUnix = null)
        {
            catalog ??= QuestGuideCatalog.Empty;
            var holder = holders.GetValue(rewards, _ => new Holder());

            lock (holder.Lock)
            {
                var epoch = rewards.Epoch;

                var now = nowUnix ?? (long)ACE.Common.Time.GetUnixTime();

                if (holder.Snapshot != null && ReferenceEquals(holder.Catalog, catalog) && holder.Epoch == epoch && now <= holder.Snapshot.WindowsValidUntilUnix)
                    return holder.Snapshot;

                var built = Build(catalog, rewards, nowUnix: now);
                holder.Catalog = catalog;
                holder.Epoch = epoch;
                holder.Snapshot = built;
                return built;
            }
        }

        /// <summary>How many guides of the catalog still answer Pending. Cheap: one reward lookup per guide, no encoding.</summary>
        public static int PendingCount(QuestGuideCatalog catalog, IQuestRewardSource rewards)
            => (catalog ?? QuestGuideCatalog.Empty).Guides.Count(g => rewards.Get(g).Status == QuestRewardStatus.Pending);

        /// <summary>Builds a snapshot, uncached.</summary>
        public static QuestCatalogSnapshot Build(QuestGuideCatalog catalog, IQuestRewardSource rewards, Func<uint, ACE.Entity.Models.Weenie> weenies = null, long? nowUnix = null)
        {
            var now = nowUnix ?? (long)ACE.Common.Time.GetUnixTime();
            // Resolved here, once per catalog instance: a seasonal guide's window is read from its stopgap generator's PropertyInts (step 3 of the seasonal gate).
            var windows = QuestSeasonWindows.For(catalog, weenies);
            var guides = catalog.Guides.OrderBy(g => g.Id, StringComparer.Ordinal).ToArray();
            var entries = new byte[guides.Length][];
            var entriesV4 = new byte[guides.Length][];
            var entriesV5 = new byte[guides.Length][];
            var entriesV9 = new byte[guides.Length][];
            var pending = 0;

            for (var i = 0; i < guides.Length; i++)
            {
                var reward = rewards.Get(guides[i]);

                if (reward.Status == QuestRewardStatus.Pending)
                    pending++;

                // One reward read, four encodings: a v3 entry is the same bytes whatever requiresGuides or season say, a v4 entry whatever season says, and
                // a v5 entry whatever recommendedMax says.
                var view = EntryOf(guides[i], reward, windows, now);
                entries[i] = QuestTrackerWire.EncodeCatalogEntry(view);
                entriesV4[i] = QuestTrackerWire.EncodeCatalogEntry(view, QuestTrackerWire.V4);
                entriesV5[i] = QuestTrackerWire.EncodeCatalogEntry(view, QuestTrackerWire.V5);
                entriesV9[i] = QuestTrackerWire.EncodeCatalogEntry(view, QuestTrackerWire.V9);
            }

            return new QuestCatalogSnapshot(catalog, guides, entries, QuestTrackerWire.CatalogHash(entries), pending, QuestTrackerWire.PlanChunks(entries),
                entriesV4, QuestTrackerWire.CatalogHash(entriesV4), QuestTrackerWire.PlanChunks(entriesV4), windows,
                entriesV5, QuestTrackerWire.CatalogHash(entriesV5), QuestTrackerWire.PlanChunks(entriesV5),
                entriesV9, QuestTrackerWire.CatalogHash(entriesV9), QuestTrackerWire.PlanChunks(entriesV9), windows.ValidUntil(now));
        }

        /// <summary>The character-independent fields of a guide, with its reward block.</summary>
        public static QuestCatalogEntryView EntryOf(QuestGuide g, QuestRewardBlock reward, QuestSeasonWindows windows = null, long nowUnix = 0)
        {
            var flags = (QuestCatalogFlags)0;

            if (g.Exclusive)
                flags |= QuestCatalogFlags.Exclusive;
            if (QuestTrackerEvaluator.CooldownStamp(g) != null)
                flags |= QuestCatalogFlags.HasCooldown;
            if (g.Repeat?.ResetOn != null)
                flags |= QuestCatalogFlags.HasReset;

            // The season tail (v5 only): the guide's window in force at nowUnix (0: as stored); the event name is never sent.
            var window = g.Season == null ? null : windows?.InForce(g.Id, nowUnix);
            var kind = g.Season == null ? QuestSeasonKind.None : window == null ? QuestSeasonKind.Seasonal : QuestSeasonKind.SeasonalWindow;

            return new QuestCatalogEntryView(flags, QuestEvaluation.TierOf(g.Tier),
                QuestEvaluation.LevelOf(g.Level?.Min), QuestEvaluation.LevelOf(g.Level?.Recommended), QuestEvaluation.LevelOf(g.Level?.Max),
                g.Giver == null ? 0u : (uint)Math.Max(0, g.Giver.Wcid), g.Id, g.Title, g.Giver?.Name ?? "", reward, g.RequiresGuides,
                kind, window?.StartUnix ?? 0, window?.EndUnix ?? 0, QuestEvaluation.LevelOf(g.Level?.RecommendedMax));
        }

        /// <summary>The status group of an entry, by the rule the dw-web quest list uses (see the v3 doc).</summary>
        public static QuestStatusGroup GroupOf(bool complete, bool started, bool cooldown, uint availableAtUnix, QuestKind kind, bool maxSolvesReached)
        {
            if (complete && kind == QuestKind.Unknown)
                return cooldown || availableAtUnix > 0 ? QuestStatusGroup.CompleteRepeatable : QuestStatusGroup.Complete;

            if (complete)
                return maxSolvesReached || kind == QuestKind.Once ? QuestStatusGroup.Complete : QuestStatusGroup.CompleteRepeatable;

            return started ? QuestStatusGroup.InProgress : QuestStatusGroup.NotStarted;
        }

        /// <summary>
        /// One status record per guide, in the order of <paramref name="guides"/>. <paramref name="includeLocked"/> (a v4 session) sets the Locked bit from
        /// <see cref="QuestPrerequisites.IsLocked(bool, bool, bool)"/> and only on a record that is not Complete; a guide with no <c>requires</c> is never Locked and costs nothing extra.
        /// <paramref name="includeSeason"/> (a v5 session) sets the OutOfSeason bit from <see cref="QuestSeason.OutOfSeason(bool, bool, bool)"/> the same way, on a record that is not Complete.
        /// </summary>
        public static QuestStatusRecordView[] BuildStatus(IReadOnlyList<QuestGuide> guides, IQuestTrackerFacts facts, string primaryId, bool primaryDone, bool includeLocked = false, bool includeSeason = false)
        {
            var records = new QuestStatusRecordView[guides.Count];
            facts = facts.BatchView();

            for (var i = 0; i < records.Length; i++)
            {
                var e = QuestTrackerLog.Entry(guides[i], facts, primaryId, primaryDone);
                var flags = (QuestStatusFlags)0;

                if ((e.Flags & QuestLogFlags.Primary) != 0)
                    flags |= QuestStatusFlags.Primary;
                if ((e.Flags & QuestLogFlags.Started) != 0)
                    flags |= QuestStatusFlags.Started;
                if ((e.Flags & QuestLogFlags.Complete) != 0)
                    flags |= QuestStatusFlags.Complete;
                if ((e.Flags & QuestLogFlags.Cooldown) != 0)
                    flags |= QuestStatusFlags.Cooldown;
                if ((e.Flags & QuestLogFlags.Eligible) != 0)
                    flags |= QuestStatusFlags.Eligible;
                if ((e.Flags2 & QuestLogFlags2.MaxSolvesReached) != 0)
                    flags |= QuestStatusFlags.MaxSolvesReached;

                // A finished guide is never shown as Locked (owner ruling): Locked here is "not complete, not started, gate closed". Tracking a complete,
                // re-locked repeatable is still refused by the server (QuestPrerequisites.RefusalLine); that is not a status bit.
                if (includeLocked && guides[i].Requires.Count > 0 && (flags & QuestStatusFlags.Complete) == 0
                    && QuestPrerequisites.IsLocked(QuestPrerequisites.Holds(guides[i], facts), (flags & QuestStatusFlags.Started) != 0, false))
                    flags |= QuestStatusFlags.Locked;

                // The same shape as Locked: not complete, not started, and the one season rule says closed. A guide with no season costs one null check.
                if (includeSeason && guides[i].Season != null && (flags & QuestStatusFlags.Complete) == 0
                    && QuestSeason.OutOfSeason(QuestSeason.Closed(guides[i], facts), (flags & QuestStatusFlags.Started) != 0, false))
                    flags |= QuestStatusFlags.OutOfSeason;

                var group = GroupOf((flags & QuestStatusFlags.Complete) != 0, (flags & QuestStatusFlags.Started) != 0, (flags & QuestStatusFlags.Cooldown) != 0,
                    e.AvailableAtUnix, e.Kind, (flags & QuestStatusFlags.MaxSolvesReached) != 0);

                records[i] = new QuestStatusRecordView(flags, e.Kind, group, e.AvailableAtUnix);
            }

            return records;
        }
    }
}
