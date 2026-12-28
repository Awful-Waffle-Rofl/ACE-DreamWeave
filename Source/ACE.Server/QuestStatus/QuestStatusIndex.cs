using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.CompilerServices;

using ACE.Entity.Enum;
using ACE.Entity.Models;
using ACE.Server.Managers;

namespace ACE.Server.QuestStatus
{
    /// <summary>
    /// Facts about one NPC emote list that do not depend on the character: the sets by category, each set's
    /// action array, the quests the NPC itself writes, the item-entry wcids, the dependency sets and a cache of
    /// probability selections.
    ///
    /// Cached per emote-list INSTANCE (reference identity, through a ConditionalWeakTable), never per wcid. An
    /// <c>@import-sql</c> reload builds new emote collections, so a reloaded NPC gets a fresh index on its next
    /// evaluation and the old one is collected with the old list. The cache holds the list weakly, so it never
    /// keeps a despawned NPC's data alive.
    ///
    /// The index snapshots the list when it is built (emote collections are only filled while a weenie or biota is
    /// converted, before any evaluation can see them). Everything it hands out is immutable, so one index is safe to
    /// share between threads.
    /// </summary>
    public sealed class QuestStatusIndex
    {
        private static readonly ConditionalWeakTable<ICollection<PropertiesEmote>, QuestStatusIndex> cache = new ConditionalWeakTable<ICollection<PropertiesEmote>, QuestStatusIndex>();

        private static readonly Selection noSelection = new Selection(ImmutableArray<PropertiesEmote>.Empty, true);

        private static readonly ImmutableArray<PropertiesEmoteAction> noActions = ImmutableArray<PropertiesEmoteAction>.Empty;

        private readonly Dictionary<EmoteCategory, ImmutableArray<PropertiesEmote>> byCategory;

        private readonly Dictionary<PropertiesEmote, ImmutableArray<PropertiesEmoteAction>> actionsBySet = new Dictionary<PropertiesEmote, ImmutableArray<PropertiesEmoteAction>>(ReferenceEqualityComparer.Instance);

        private readonly ConcurrentDictionary<SelectKey, Selection> selections = new ConcurrentDictionary<SelectKey, Selection>();

        private readonly ConcurrentDictionary<PropertiesEmote, ImmutableDictionary<uint, long>> reachableTakes = new ConcurrentDictionary<PropertiesEmote, ImmutableDictionary<uint, long>>(ReferenceEqualityComparer.Instance);

        /// <summary>Player quests (comment-stripped, case-insensitive) that any emote in this list writes: the NPC's "owned" quests.</summary>
        public IReadOnlySet<string> OwnedQuests { get; }

        /// <summary>
        /// Player quests (comment-stripped, case-insensitive) that an EraseQuest emote in this list erases: the flags
        /// this NPC consumes on payout. A satisfied InqQuest is a turn-in gate only on one of these.
        /// </summary>
        public IReadOnlySet<string> ErasedQuests { get; }

        /// <summary>
        /// Player quests (comment-stripped, case-insensitive) that a StampQuest, SetQuestCompletions, IncrementQuest or
        /// UpdateQuest writes in a set reachable from Use, Give or Refuse (directly or through any branch): the quest
        /// stamps this NPC can provide (the owner's "can provide a quest stamp" rule). A Death-only or Vendor-only stamp
        /// does not count.
        /// </summary>
        public IReadOnlySet<string> StampedQuests { get; }

        /// <summary>The distinct wcids of the Give and Refuse sets, ascending: the item entry points.</summary>
        public IReadOnlyList<uint> ItemEntryWcids { get; }

        public IReadOnlySet<string> QuestDependencies { get; }

        public IReadOnlySet<uint> WcidDependencies { get; }

        /// <summary>The sets GetEmoteSet could return for one lookup (list order), and whether it could return none.</summary>
        public sealed class Selection
        {
            public IReadOnlyList<PropertiesEmote> Sets => sets;
            internal readonly ImmutableArray<PropertiesEmote> sets;

            public bool MayBeNone { get; }

            internal Selection(ImmutableArray<PropertiesEmote> sets, bool mayBeNone)
            {
                this.sets = sets;
                MayBeNone = mayBeNone;
            }
        }

        private readonly struct SelectKey : IEquatable<SelectKey>
        {
            private readonly EmoteCategory category;
            private readonly string quest;
            private readonly uint? wcid;

            public SelectKey(EmoteCategory category, string quest, uint? wcid)
            {
                this.category = category;
                this.quest = quest;
                this.wcid = wcid;
            }

            public bool Equals(SelectKey other) => category == other.category && wcid == other.wcid && string.Equals(quest, other.quest, StringComparison.OrdinalIgnoreCase);

            public override bool Equals(object obj) => obj is SelectKey other && Equals(other);

            public override int GetHashCode() => HashCode.Combine(category, wcid, quest == null ? 0 : StringComparer.OrdinalIgnoreCase.GetHashCode(quest));
        }

        public static QuestStatusIndex For(ICollection<PropertiesEmote> emotes)
        {
            if (emotes == null)
                throw new ArgumentNullException(nameof(emotes));

            return cache.GetValue(emotes, list => new QuestStatusIndex(list));
        }

        private QuestStatusIndex(ICollection<PropertiesEmote> emotes)
        {
            var itemWcids = new SortedSet<uint>();
            var owned = ImmutableHashSet.CreateBuilder<string>(StringComparer.OrdinalIgnoreCase);
            var erased = ImmutableHashSet.CreateBuilder<string>(StringComparer.OrdinalIgnoreCase);
            var buckets = new Dictionary<EmoteCategory, List<PropertiesEmote>>();

            foreach (var set in emotes)
            {
                if (set == null || actionsBySet.ContainsKey(set))
                    continue;

                if (!buckets.TryGetValue(set.Category, out var list))
                    buckets[set.Category] = list = new List<PropertiesEmote>();

                list.Add(set);

                var actions = set.PropertiesEmoteAction == null
                    ? noActions
                    : set.PropertiesEmoteAction.Where(a => a != null).ToImmutableArray();

                actionsBySet[set] = actions;

                if ((set.Category == EmoteCategory.Give || set.Category == EmoteCategory.Refuse) && set.WeenieClassId.HasValue)
                    itemWcids.Add(set.WeenieClassId.Value);

                foreach (var action in actions)
                {
                    if (QuestStatusEvaluator.IsPlayerQuestWrite((EmoteType)action.Type) && !string.IsNullOrEmpty(action.Message))
                        owned.Add(QuestManager.GetQuestName(action.Message));

                    if ((EmoteType)action.Type == EmoteType.EraseQuest && !string.IsNullOrEmpty(action.Message))
                        erased.Add(QuestManager.GetQuestName(action.Message));
                }
            }

            byCategory = buckets.ToDictionary(b => b.Key, b => b.Value.ToImmutableArray());

            OwnedQuests = owned.ToImmutable();
            ErasedQuests = erased.ToImmutable();
            ItemEntryWcids = itemWcids.ToImmutableArray();

            var questDeps = ImmutableHashSet.CreateBuilder<string>(StringComparer.OrdinalIgnoreCase);
            var wcidDeps = ImmutableSortedSet.CreateBuilder<uint>();
            var stamped = ImmutableHashSet.CreateBuilder<string>(StringComparer.OrdinalIgnoreCase);
            wcidDeps.UnionWith(itemWcids);

            CollectDependencies(questDeps, wcidDeps, stamped);

            StampedQuests = stamped.ToImmutable();

            QuestDependencies = questDeps.ToImmutable();
            WcidDependencies = wcidDeps.ToImmutable();
        }

        /// <summary>The set's non-null actions, precomputed when the index was built.</summary>
        internal ImmutableArray<PropertiesEmoteAction> ActionsOf(PropertiesEmote set)
            => set != null && actionsBySet.TryGetValue(set, out var actions) ? actions : noActions;

        /// <summary>
        /// Every set GetEmoteSet could return for this lookup, in list order, plus whether it could return none.
        ///
        /// Mirrors EmoteManager.GetEmoteSet: filter by category, by Quest (case-insensitive, when questName is not
        /// null) and by WeenieClassId (when wcid is not null), then the probability roll keeps the sets with
        /// Probability > rng, rng uniform in [0, 1), and takes the first after a stable sort by Probability. With
        /// no RNG here, a set counts as selectable when SOME rng would pick it: its probability must exceed the
        /// highest probability sorted before it (floored at 0), and that lower value must be below 1, so a later set
        /// of an equal probability is always shadowed. "None" is possible when the highest probability is below 1.
        /// Results are cached in the index.
        /// </summary>
        public Selection Select(EmoteCategory category, string questName, uint? wcid)
            => selections.GetOrAdd(new SelectKey(category, questName, wcid), _ => Compute(category, questName, wcid));

        public IReadOnlyList<PropertiesEmote> Select(EmoteCategory category, string questName, uint? wcid, out bool mayBeNone)
        {
            var selection = Select(category, questName, wcid);
            mayBeNone = selection.MayBeNone;
            return selection.Sets;
        }

        private Selection Compute(EmoteCategory category, string questName, uint? wcid)
        {
            if (!byCategory.TryGetValue(category, out var all))
                return noSelection;

            var candidates = new List<PropertiesEmote>();

            foreach (var set in all)
            {
                if (questName != null && (set.Quest == null || !set.Quest.Equals(questName, StringComparison.OrdinalIgnoreCase)))
                    continue;

                if (wcid != null && set.WeenieClassId != wcid)
                    continue;

                candidates.Add(set);
            }

            if (candidates.Count == 0)
                return noSelection;

            // OrderBy is stable, exactly as the live LINQ sort. A set is picked when lower <= rng < p.
            var ordered = candidates.OrderBy(s => s.Probability).ToList();

            var selectable = new HashSet<PropertiesEmote>(ReferenceEqualityComparer.Instance);
            var lower = 0.0;

            foreach (var set in ordered)
            {
                var p = set.Probability;

                if (p > lower && lower < 1.0)
                    selectable.Add(set);

                if (p > lower)
                    lower = p;
            }

            var mayBeNone = ordered[ordered.Count - 1].Probability < 1.0f;

            return new Selection(candidates.Where(selectable.Contains).ToImmutableArray(), mayBeNone);
        }

        /// <summary>
        /// A superset of what walking these sets could take: every valid TakeItems in them or in any set reachable
        /// from them through any branch, by wcid, quantities summed (long.MaxValue for "all"). Used when the walk
        /// skips sets it does not need for the rank, so a later refund or count still sees their takes.
        /// </summary>
        public ImmutableDictionary<uint, long> ReachableTakes(EmoteCategory category, string questName)
        {
            var result = ImmutableDictionary<uint, long>.Empty;

            foreach (var set in AllMatching(category, questName))
                result = AddTakes(result, ReachableTakes(set));

            return result;
        }

        public ImmutableDictionary<uint, long> ReachableTakes(PropertiesEmote set)
            => set == null ? ImmutableDictionary<uint, long>.Empty : reachableTakes.GetOrAdd(set, ComputeReachableTakes);

        internal static ImmutableDictionary<uint, long> AddTakes(ImmutableDictionary<uint, long> into, ImmutableDictionary<uint, long> more)
        {
            foreach (var (wcid, quantity) in more)
            {
                into.TryGetValue(wcid, out var existing);
                into = into.SetItem(wcid, existing > long.MaxValue - quantity ? long.MaxValue : existing + quantity);
            }

            return into;
        }

        private ImmutableDictionary<uint, long> ComputeReachableTakes(PropertiesEmote start)
        {
            var result = ImmutableDictionary<uint, long>.Empty;
            var seenSets = new HashSet<PropertiesEmote>(ReferenceEqualityComparer.Instance);
            var visited = new HashSet<(EmoteCategory, string)>();
            var pending = new Stack<PropertiesEmote>();

            pending.Push(start);

            while (pending.Count > 0)
            {
                var set = pending.Pop();

                if (!seenSets.Add(set))
                    continue;

                foreach (var action in ActionsOf(set))
                {
                    var type = (EmoteType)action.Type;

                    if (type == EmoteType.TakeItems)
                    {
                        var wcid = action.WeenieClassId ?? 0;
                        var amount = action.StackSize ?? 1;

                        if (wcid != 0 && amount >= -1 && amount != 0)
                            result = AddTakes(result, ImmutableDictionary<uint, long>.Empty.Add(wcid, amount == -1 ? long.MaxValue : amount));
                    }

                    foreach (var target in QuestStatusEvaluator.BranchTargets(type))
                    {
                        if (!visited.Add((target, action.Message?.ToLowerInvariant())))
                            continue;

                        foreach (var next in AllMatching(target, action.Message))
                            pending.Push(next);
                    }
                }
            }

            return result;
        }

        /// <summary>Every set of this category matching the quest key, ignoring the probability roll (a superset).</summary>
        private IEnumerable<PropertiesEmote> AllMatching(EmoteCategory category, string questName)
        {
            if (!byCategory.TryGetValue(category, out var all))
                return Array.Empty<PropertiesEmote>();

            if (questName == null)
                return all;

            return all.Where(s => s.Quest != null && s.Quest.Equals(questName, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Walks the sets a character can reach by talking or handing over an item (Use, Give, Refuse and every branch
        /// target from them), collecting the quest and wcid dependencies and the quests stamped there. A stamp only in
        /// a Death, HeartBeat, Vendor or other non-interaction set is not one the character can be given by this NPC.
        /// </summary>
        private void CollectDependencies(ImmutableHashSet<string>.Builder questDeps, ImmutableSortedSet<uint>.Builder wcidDeps, ImmutableHashSet<string>.Builder stamped)
        {
            var visited = new HashSet<(EmoteCategory, string)>();
            var pending = new Stack<PropertiesEmote>();

            foreach (var category in new[] { EmoteCategory.Use, EmoteCategory.Give, EmoteCategory.Refuse })
            {
                foreach (var set in AllMatching(category, null))
                    pending.Push(set);
            }

            var seenSets = new HashSet<PropertiesEmote>(ReferenceEqualityComparer.Instance);

            while (pending.Count > 0)
            {
                var set = pending.Pop();

                if (!seenSets.Add(set))
                    continue;

                foreach (var action in ActionsOf(set))
                {
                    var type = (EmoteType)action.Type;

                    if (QuestStatusEvaluator.IsPlayerQuestEmote(type) && !string.IsNullOrEmpty(action.Message))
                        questDeps.Add(QuestManager.GetQuestName(action.Message));

                    if (QuestStatusEvaluator.IsStampProvidingWrite(type) && !string.IsNullOrEmpty(action.Message))
                        stamped.Add(QuestManager.GetQuestName(action.Message));

                    if ((type == EmoteType.InqOwnsItems || type == EmoteType.TakeItems) && action.WeenieClassId.HasValue && action.WeenieClassId.Value != 0)
                        wcidDeps.Add(action.WeenieClassId.Value);

                    foreach (var target in QuestStatusEvaluator.BranchTargets(type))
                    {
                        var key = (target, action.Message?.ToLowerInvariant());

                        if (!visited.Add(key))
                            continue;

                        foreach (var next in AllMatching(target, action.Message))
                            pending.Push(next);
                    }
                }
            }
        }
    }
}
