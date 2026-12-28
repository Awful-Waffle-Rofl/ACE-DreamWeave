using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Managers;

namespace ACE.Server.QuestStatus
{
    /// <summary>
    /// A read-only dry run of one NPC's emote tree for one character (design doc section 6). It walks the Use,
    /// Give and Refuse sets the way EmoteManager would, reading predicates from <see cref="IQuestStatusFacts"/>,
    /// and classifies what the character would reach.
    ///
    /// Pure: no side effects, no RNG, no locks of its own (the only shared state is the immutable
    /// <see cref="QuestStatusIndex"/> and its caches). It deliberately does NOT share code with
    /// EmoteManager.ExecuteEmote: the owner's isolation rule keeps the live emote path untouched, so the branch
    /// choices below are copies. The census tests pin every EmoteType that EmoteManager.EmoteIsBranchingType lists
    /// to either <see cref="MirroredBranchTypes"/> or <see cref="UndecidableBranchTypes"/>.
    ///
    /// Rules (owner's general rule, 2026-12-01): can do = yellow "?" (Available), not eligible = grey "?"
    /// (InProgress), requirements met, even none = green "!" (TurnIn). Ranks None &lt; grey &lt; yellow &lt; green.
    /// - Entry points: the Use sets; and for every Give / Refuse wcid the character holds at least one of, the
    ///   set the live give path would run (Refuse wins over Give, WorldObject.HasGiveOrRefuseEmoteForItem; a
    ///   Give set needs AllowGive). Giving takes one item from a stack, so holding one is enough to enter.
    ///   Separate entry points are separate choices the character can make, so the BEST of them counts.
    /// - Probability: when the roll could select more than one set, or none, the LOWEST result over the selectable
    ///   sets counts (None when the roll can select nothing).
    /// - Branches follow the category each Inq* emote executes, with the emote's Message as the quest key.
    ///   After a branch the rest of the set still runs, as it does live (DoEnqueue continues the set). An emote
    ///   whose live case would throw (a null quest name, a null skill award amount, a null Stat) abandons the
    ///   rest of its set, as the DoEnqueue catch does. Undecidable predicates explore every branch and keep the
    ///   LOWEST result. InqYesNo takes "yes".
    /// - Turn-in context: the path started from an item entry, or passed a satisfied InqOwnsItems, a TakeItems the
    ///   character holds enough for, a satisfied InqQuestSolves on an owned quest the character holds, or a
    ///   satisfied InqQuest on a held quest this NPC erases (it consumes the flag on payout).
    /// - An award is XP, luminance, skill XP or credit, training credits, treasure, a title, Fiber, or a Give. A
    ///   refund is not an award (R6): a Give of the entry item, or of an item TakeItems already took on the path.
    /// - A state-changing quest write is a StampQuest / IncrementQuest / SetQuestCompletions that is not a live
    ///   no-op and would change the registry now (not at max solves, solvable now), or an UpdateQuest that would
    ///   add or re-stamp its row.
    /// - R1: an award in a turn-in context is TurnIn.
    /// - R2: a state-changing quest write in a turn-in context is TurnIn (a hand-in that only advances a quest).
    /// - R3: a non-Give award outside a turn-in context is TurnIn, with or without a quest gate or write,
    ///   including one that pays on every talk.
    /// - R4: a Give award outside a turn-in context is Available (a quest-start or intermediate-step item, a
    ///   daily crate, or a free handout all look the same), whether or not the path involves a quest. Exclusion:
    ///   when the path passed a predicate on a quest this NPC owns (writes) that the character already holds, the
    ///   Give is a "here is a replacement" and is None, not an offer.
    /// - R5 (owner ruling 2026-12-10, supersedes the 2026-12-01 "R5 = green"): green only when the handout IS the
    ///   quest completion, which is the turn-in context (R1). A Give outside a turn-in context is a start or an
    ///   intermediate step, so it is never TurnIn. It stays Available even when the character already carries the
    ///   given item (the quest is still to be finished and handed in).
    /// - R6: a refund Give is not an award (above).
    /// - R7: a state-changing write behind a quest predicate, outside a turn-in context, is Available.
    /// - R8: an ungated state-changing write on a quest the character has never held, with a world row, is
    ///   Available (talk-to-start).
    /// - R9: an ungated state-changing write on a held FINITE quest (max solves &gt; 1), not at max and solvable now
    ///   (a lever sequence part way), is Available.
    /// - R10: any other ungated write (a held unlimited quest, a quest on cooldown) is None on its own; the giver
    ///   fallback below decides.
    /// - R11: "you started this and there is something left to hand in" is InProgress. The walk reached a turn-in
    ///   gate that is currently UNSATISFIED (InqOwnsItems short of its count, InqQuestSolves below its minimum on an
    ///   owned quest, TakeItems without enough held, or a failed InqQuest on an owned, held quest whose world row
    ///   has a solve limit not yet reached - the kill-task counter shape) whose satisfied branch would classify as
    ///   TurnIn, and the path to it passed a predicate on an owned quest (one this NPC's emotes write) that the
    ///   character holds.
    /// - R12 / giver fallback (owner ruling): an NPC whose tree holds a StampQuest, SetQuestCompletions,
    ///   IncrementQuest or UpdateQuest (in a set reachable from Use, Give or Refuse) on a quest with a world row
    ///   gets at least InProgress (grey) when the walk finds nothing: a cooldown, a failing level or stat gate, a
    ///   quest started and not finished. The flip re-walk at each cooldown expiry can turn that grey into yellow OR
    ///   green.
    /// - R13: a finished giver is None: every finite quest it stamps and does not itself erase is at max solves
    ///   (unlimited and NPC-erased quests are ignored for that test), or every stamped quest is at max solves.
    /// - R14: <c>mode=off</c>, mules, PvP-templated characters, a text-only NPC (no award and no state-changing
    ///   quest write anywhere it can reach), and a quest with no world row get None. The account vault never counts
    ///   toward an item.
    /// </summary>
    public static class QuestStatusEvaluator
    {
        /// <summary>Nested set depth cap; deeper sets count as None.</summary>
        public const int MaxDepth = 32;

        /// <summary>Total set evaluations per clock evaluation; beyond it sets count as None (pathological trees).</summary>
        public const int MaxSetVisits = 4096;

        /// <summary>Cooldown expiry times examined when looking for a flip.</summary>
        public const int MaxFlipCandidates = 16;

        /// <summary>The most Luminance a retail character could hold; see <see cref="ACE.Server.Entity.Int64StatInquiry"/>.</summary>
        private const long RetailLuminanceCap = 1_500_000;

        /// <summary>Branching emote types whose branch choice this evaluator reproduces from the facts.</summary>
        public static readonly IReadOnlySet<EmoteType> MirroredBranchTypes = ImmutableHashSet.Create(
            EmoteType.UpdateQuest,
            EmoteType.InqQuest,
            EmoteType.InqQuestSolves,
            EmoteType.InqQuestBitsOn,
            EmoteType.InqQuestBitsOff,
            EmoteType.InqBoolStat,
            EmoteType.InqIntStat,
            EmoteType.InqInt64Stat,
            EmoteType.InqFloatStat,
            EmoteType.InqStringStat,
            EmoteType.InqAttributeStat,
            EmoteType.InqRawAttributeStat,
            EmoteType.InqSecondaryAttributeStat,
            EmoteType.InqRawSecondaryAttributeStat,
            EmoteType.InqSkillStat,
            EmoteType.InqRawSkillStat,
            EmoteType.InqSkillTrained,
            EmoteType.InqSkillSpecialized,
            EmoteType.InqNumCharacterTitles,
            EmoteType.InqOwnsItems,
            EmoteType.InqYesNo,
            EmoteType.Goto);

        /// <summary>
        /// Branching emote types the facts cannot decide (NPC-own quests, fellowship state, pack space, contracts,
        /// world events, the claim store). Every branch is explored and the lowest result kept.
        /// </summary>
        public static readonly IReadOnlySet<EmoteType> UndecidableBranchTypes = ImmutableHashSet.Create(
            EmoteType.InqMyQuest,
            EmoteType.InqMyQuestSolves,
            EmoteType.InqMyQuestBitsOn,
            EmoteType.InqMyQuestBitsOff,
            EmoteType.UpdateMyQuest,
            EmoteType.InqFellowQuest,
            EmoteType.InqFellowNum,
            EmoteType.UpdateFellowQuest,
            EmoteType.InqEvent,
            EmoteType.InqPackSpace,
            EmoteType.InqContractsFull,
            EmoteType.ClaimRewardOnce);

        private static readonly IReadOnlyList<EmoteCategory> none = ImmutableArray<EmoteCategory>.Empty;
        private static readonly IReadOnlyList<EmoteCategory> questBranches = ImmutableArray.Create(EmoteCategory.QuestSuccess, EmoteCategory.QuestFailure);
        private static readonly IReadOnlyList<EmoteCategory> fellowQuestBranches = ImmutableArray.Create(EmoteCategory.QuestSuccess, EmoteCategory.QuestFailure, EmoteCategory.QuestNoFellow);
        private static readonly IReadOnlyList<EmoteCategory> testBranches = ImmutableArray.Create(EmoteCategory.TestSuccess, EmoteCategory.TestFailure);
        private static readonly IReadOnlyList<EmoteCategory> qualityBranches = ImmutableArray.Create(EmoteCategory.TestSuccess, EmoteCategory.TestFailure, EmoteCategory.TestNoQuality);
        private static readonly IReadOnlyList<EmoteCategory> eventBranches = ImmutableArray.Create(EmoteCategory.EventSuccess, EmoteCategory.EventFailure);
        private static readonly IReadOnlyList<EmoteCategory> fellowNumBranches = ImmutableArray.Create(EmoteCategory.NumFellowsSuccess, EmoteCategory.NumFellowsFailure, EmoteCategory.TestNoFellow);
        private static readonly IReadOnlyList<EmoteCategory> titleBranches = ImmutableArray.Create(EmoteCategory.NumCharacterTitlesSuccess, EmoteCategory.NumCharacterTitlesFailure);
        private static readonly IReadOnlyList<EmoteCategory> gotoBranches = ImmutableArray.Create(EmoteCategory.GotoSet);

        /// <summary>
        /// Every category the live ExecuteEmote case for this type can execute (with the emote's Message as the
        /// quest key). Empty for non-branching types. The returned list is immutable.
        /// </summary>
        public static IReadOnlyList<EmoteCategory> BranchTargets(EmoteType type)
        {
            switch (type)
            {
                case EmoteType.InqQuest:
                case EmoteType.InqMyQuest:
                case EmoteType.InqQuestSolves:
                case EmoteType.InqMyQuestSolves:
                case EmoteType.InqQuestBitsOn:
                case EmoteType.InqMyQuestBitsOn:
                case EmoteType.InqQuestBitsOff:
                case EmoteType.InqMyQuestBitsOff:
                case EmoteType.UpdateQuest:
                case EmoteType.UpdateMyQuest:
                    return questBranches;

                case EmoteType.InqFellowQuest:
                case EmoteType.UpdateFellowQuest:
                    return fellowQuestBranches;

                case EmoteType.InqBoolStat:
                case EmoteType.InqIntStat:
                case EmoteType.InqInt64Stat:
                case EmoteType.InqFloatStat:
                case EmoteType.InqStringStat:
                case EmoteType.InqAttributeStat:
                case EmoteType.InqRawAttributeStat:
                case EmoteType.InqSecondaryAttributeStat:
                case EmoteType.InqRawSecondaryAttributeStat:
                case EmoteType.InqSkillStat:
                case EmoteType.InqRawSkillStat:
                case EmoteType.InqSkillTrained:
                case EmoteType.InqSkillSpecialized:
                    return qualityBranches;

                case EmoteType.InqOwnsItems:
                case EmoteType.InqPackSpace:
                case EmoteType.InqContractsFull:
                case EmoteType.InqYesNo:
                case EmoteType.ClaimRewardOnce:
                    return testBranches;

                case EmoteType.InqEvent:
                    return eventBranches;

                case EmoteType.InqFellowNum:
                    return fellowNumBranches;

                case EmoteType.InqNumCharacterTitles:
                    return titleBranches;

                case EmoteType.Goto:
                    return gotoBranches;

                default:
                    return none;
            }
        }

        /// <summary>Emote types that write the character's (not the NPC's, not the fellowship's) quest registry.</summary>
        public static bool IsPlayerQuestWrite(EmoteType type)
        {
            switch (type)
            {
                case EmoteType.StampQuest:
                case EmoteType.SetQuestCompletions:
                case EmoteType.IncrementQuest:
                case EmoteType.DecrementQuest:
                case EmoteType.EraseQuest:
                case EmoteType.SetQuestBitsOn:
                case EmoteType.SetQuestBitsOff:
                case EmoteType.UpdateQuest:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// The writes that provide a quest stamp (StampQuest, SetQuestCompletions, IncrementQuest, UpdateQuest). An NPC
        /// whose tree holds one is a quest giver for the grey-marker rule (<see cref="QuestStatusIndex.StampedQuests"/>).
        /// </summary>
        public static bool IsStampProvidingWrite(EmoteType type)
        {
            switch (type)
            {
                case EmoteType.StampQuest:
                case EmoteType.SetQuestCompletions:
                case EmoteType.IncrementQuest:
                case EmoteType.UpdateQuest:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>Emote types that read or write the character's quest registry.</summary>
        public static bool IsPlayerQuestEmote(EmoteType type)
        {
            switch (type)
            {
                case EmoteType.InqQuest:
                case EmoteType.InqQuestSolves:
                case EmoteType.InqQuestBitsOn:
                case EmoteType.InqQuestBitsOff:
                    return true;
                default:
                    return IsPlayerQuestWrite(type);
            }
        }

        /// <summary>Emote types that hand the character a reward.</summary>
        public static bool IsAward(EmoteType type)
        {
            switch (type)
            {
                case EmoteType.AwardXP:
                case EmoteType.AwardNoShareXP:
                case EmoteType.AwardLevelProportionalXP:
                case EmoteType.AwardDecayingLevelXP:
                case EmoteType.AwardLevelProportionalSkillXP:
                case EmoteType.AwardSkillXP:
                case EmoteType.AwardSkillPoints:
                case EmoteType.AwardLuminance:
                case EmoteType.AwardTrainingCredits:
                case EmoteType.CreateTreasure:
                case EmoteType.Give:
                case EmoteType.GiveFiber:
                case EmoteType.AddCharacterTitle:
                    return true;
                default:
                    return false;
            }
        }

        /// <param name="emotes">The NPC's emote list (Biota.PropertiesEmote). Cached by instance in <see cref="QuestStatusIndex"/>.</param>
        /// <param name="facts">The character being evaluated.</param>
        /// <param name="spec">The NPC's QuestIndicator overlay; null means <see cref="QuestIndicatorSpec.Default"/>.</param>
        /// <param name="allowGive">The NPC's AllowGive. The live give path runs a Give set only when it is true.</param>
        public static QuestStatusResult Evaluate(ICollection<PropertiesEmote> emotes, IQuestStatusFacts facts, QuestIndicatorSpec spec, bool allowGive = true)
        {
            if (emotes == null || facts == null)
                return new QuestStatusResult(QuestMarker.None, null, null, QuestStatusResult.NoQuests, QuestStatusResult.NoWcids);

            var index = QuestStatusIndex.For(emotes);

            spec ??= QuestIndicatorSpec.Default;

            if (spec.Mode == QuestIndicatorMode.Off || facts.IsMule || facts.IsPvpTemplate)
                return new QuestStatusResult(QuestMarker.None, null, null, index.QuestDependencies, index.WcidDependencies);

            // Item counts do not depend on the clock: one cache serves the evaluation and every flip re-walk.
            var counts = new Dictionary<uint, long>();

            var now = facts.NowUnix;
            var status = EvaluateAt(index, facts, counts, allowGive, now);

            long? flipAt = null;
            QuestMarker? flipStatus = null;

            SortedSet<long> candidates = null;

            foreach (var quest in index.QuestDependencies)
            {
                var next = facts.GetNextSolveUnix(quest);

                if (next.HasValue && next.Value > now)
                    (candidates ??= new SortedSet<long>()).Add(next.Value);
            }

            // No dependency quest on cooldown: no re-walk at all.
            if (candidates != null)
            {
                foreach (var at in candidates.Take(MaxFlipCandidates))
                {
                    var later = EvaluateAt(index, facts, counts, allowGive, at);

                    if (later != status)
                    {
                        flipAt = at;
                        flipStatus = later;
                        break;
                    }
                }
            }

            return new QuestStatusResult(status, flipAt, flipStatus, index.QuestDependencies, index.WcidDependencies);
        }

        private static QuestMarker EvaluateAt(QuestStatusIndex index, IQuestStatusFacts facts, Dictionary<uint, long> counts, bool allowGive, long at)
        {
            var walk = new Walk(index, facts, counts, at);

            var rank = walk.Category(EmoteCategory.Use, null, null, Context.Root);

            foreach (var wcid in index.ItemEntryWcids)
            {
                if (walk.CountItems(wcid) < 1)
                    continue;

                rank = Math.Max(rank, ItemEntry(index, walk, wcid, allowGive));
            }

            // Owner ruling: an NPC that can provide a quest stamp always has a marker. When nothing it can do for the
            // character right now offers or pays, it is grey: the write is blocked (cooldown, a failing level or stat
            // gate, a quest started and not finished; R10-R12). The flip re-walk turns a cooldown grey into yellow or
            // green at expiry, whichever the walk then finds.
            if (rank == RankNone && ProvidesStamp(index, facts))
                rank = RankInProgress;

            return QuestMarkerRank.FromRank(rank);
        }

        /// <summary>
        /// Whether the NPC can still provide a quest stamp to this character, for the grey fallback.
        ///
        /// Done (owner ruling "show nothing once done"): when the NPC stamps at least one FINITE quest it does not
        /// itself erase (world max_solves &gt; 0, not in <see cref="QuestStatusIndex.ErasedQuests"/>), and the character
        /// has every such quest at max solves, the giver is finished: None. Unlimited quests (cooldown timers, helper
        /// counters) and quests the NPC erases (start flags, counters reset on payout) do not keep a finished giver
        /// grey. They still count below, so an erase-and-restart giver stays grey while it is active.
        ///
        /// Not done while incomplete (owner intent "Gray if ... incomplete"): an unlimited, non-erased quest the NPC
        /// stamps that the character does not hold yet (a completion stamp after a max=1 Started flag, as Sir
        /// Draithon 42734 or the Ivory Crafters) means the quest is still mid-way, so the giver stays grey.
        ///
        /// Otherwise: some quest it stamps has a world row (so the evaluator can name its limits) and is not at max
        /// solves.
        /// </summary>
        private static bool ProvidesStamp(QuestStatusIndex index, IQuestStatusFacts facts)
        {
            var anyFinite = false;
            var allFiniteDone = true;
            var anyOpen = false;
            var anyUnstartedUnlimited = false;

            foreach (var quest in index.StampedQuests)
            {
                var max = facts.GetMaxSolves(quest);

                if (max == null)
                    continue;

                var done = facts.IsMaxSolves(quest);

                if (!done)
                    anyOpen = true;

                if (index.ErasedQuests.Contains(quest))
                    continue;

                if (max.Value > 0)
                {
                    anyFinite = true;

                    if (!done)
                        allFiniteDone = false;
                }
                else if (!facts.HasQuest(quest))
                {
                    anyUnstartedUnlimited = true;
                }
            }

            if (anyFinite && allFiniteDone && !anyUnstartedUnlimited)
                return false;

            return anyOpen;
        }

        /// <summary>
        /// The give path for one held wcid. The live path checks Refuse first and runs a Give set only when no Refuse
        /// set was selected; the roll can make either happen, so the lowest possible outcome counts.
        /// </summary>
        private static int ItemEntry(QuestStatusIndex index, Walk walk, uint wcid, bool allowGive)
        {
            var refuse = index.Select(EmoteCategory.Refuse, null, wcid);

            var lowest = int.MaxValue;

            foreach (var set in refuse.sets)
                lowest = Math.Min(lowest, walk.Set(set, Context.Root.ItemEntry(wcid, null)));

            if (refuse.sets.Length == 0 || refuse.MayBeNone)
            {
                int give;

                if (!allowGive)
                {
                    give = RankNone;
                }
                else
                {
                    // A Give set runs after the one given item has left the character.
                    var gives = index.Select(EmoteCategory.Give, null, wcid);

                    if (gives.sets.Length == 0 || gives.MayBeNone)
                    {
                        give = RankNone;
                    }
                    else
                    {
                        give = int.MaxValue;

                        foreach (var set in gives.sets)
                            give = Math.Min(give, walk.Set(set, Context.Root.ItemEntry(wcid, wcid)));
                    }
                }

                lowest = Math.Min(lowest, give);
            }

            return lowest == int.MaxValue ? RankNone : lowest;
        }

        private const int RankNone = 0;
        private const int RankInProgress = 1;
        private const int RankAvailable = 2;
        private const int RankTurnIn = 3;

        /// <summary>What the path to the current emote has passed through.</summary>
        private readonly struct Context
        {
            public static readonly Context Root = default;

            /// <summary>Entered from a Give or Refuse set.</summary>
            public readonly bool FromItemEntry;

            /// <summary>Past a satisfied turn-in gate (InqOwnsItems, enough for TakeItems, owned InqQuestSolves, or InqQuest on an erased quest).</summary>
            public readonly bool TurnInGate;

            /// <summary>Past a predicate on any quest.</summary>
            public readonly bool QuestGated;

            /// <summary>The wcid of the item a Give entry already took one of, or null.</summary>
            public readonly uint? GivenWcid;

            /// <summary>The wcid of the Give / Refuse entry this path started from, or null.</summary>
            public readonly uint? EntryWcid;

            /// <summary>
            /// Quantity a TakeItems earlier on this path took, by wcid (long.MaxValue for "all"). A Give of one of
            /// these wcids is a refund, and the counts a later predicate sees are reduced by it. Null means none.
            /// </summary>
            public readonly ImmutableDictionary<uint, long> Taken;

            /// <summary>Past a predicate on an owned quest (one this NPC writes) that the character holds.</summary>
            public readonly bool OwnedHeld;

            /// <summary>
            /// Past a gate satisfied by ITEMS (InqOwnsItems, a TakeItems held in full), or inside a hypothetical walk
            /// that assumes the hand-in is satisfied. A satisfied quest gate (InqQuest / InqQuestSolves) sets
            /// <see cref="TurnInGate"/> but not this: a quest flag says the deed is done, not that the items are held.
            /// </summary>
            public readonly bool ItemGate;

            private Context(bool fromItemEntry, bool turnInGate, bool questGated, uint? givenWcid, uint? entryWcid, ImmutableDictionary<uint, long> taken, bool ownedHeld, bool itemGate)
            {
                FromItemEntry = fromItemEntry;
                TurnInGate = turnInGate;
                QuestGated = questGated;
                GivenWcid = givenWcid;
                EntryWcid = entryWcid;
                Taken = taken;
                OwnedHeld = ownedHeld;
                ItemGate = itemGate;
            }

            public Context ItemEntry(uint entryWcid, uint? givenWcid) => new Context(true, TurnInGate, QuestGated, givenWcid, entryWcid, Taken, OwnedHeld, ItemGate);

            /// <summary>Past a satisfied quest gate (owned InqQuestSolves, or InqQuest on a quest this NPC erases).</summary>
            public Context WithTurnInGate() => new Context(FromItemEntry, true, QuestGated, GivenWcid, EntryWcid, Taken, OwnedHeld, ItemGate);

            /// <summary>Past a gate satisfied by items, or assuming one is (a hypothetical walk).</summary>
            public Context WithItemGate() => new Context(FromItemEntry, true, QuestGated, GivenWcid, EntryWcid, Taken, OwnedHeld, true);

            public Context WithQuestGate() => new Context(FromItemEntry, TurnInGate, true, GivenWcid, EntryWcid, Taken, OwnedHeld, ItemGate);

            /// <summary>A quest predicate: always quest-gated, and owned-held once any owned, held quest was passed.</summary>
            public Context WithQuestPredicate(bool ownedHeld) => new Context(FromItemEntry, TurnInGate, true, GivenWcid, EntryWcid, Taken, OwnedHeld || ownedHeld, ItemGate);

            /// <summary>A TakeItems on this path: quantities ADD along one path (two takes of 1 take 2).</summary>
            public Context WithTaken(uint wcid, long quantity)
            {
                var taken = Taken ?? ImmutableDictionary<uint, long>.Empty;
                taken.TryGetValue(wcid, out var already);
                var total = already > long.MaxValue - quantity ? long.MaxValue : already + quantity;
                return new Context(FromItemEntry, TurnInGate, QuestGated, GivenWcid, EntryWcid, taken.SetItem(wcid, total), OwnedHeld, ItemGate);
            }

            /// <summary>
            /// Takes made inside a nested set the path went through. The nested set inherited this path's takes, so
            /// the larger quantity per wcid wins (a sum would count the inherited ones twice).
            /// </summary>
            public Context WithNestedTaken(ImmutableDictionary<uint, long> nested)
            {
                if (nested == null || nested.Count == 0)
                    return this;

                var taken = Taken ?? ImmutableDictionary<uint, long>.Empty;

                foreach (var (wcid, quantity) in nested)
                {
                    if (!taken.TryGetValue(wcid, out var mine) || quantity > mine)
                        taken = taken.SetItem(wcid, quantity);
                }

                return new Context(FromItemEntry, TurnInGate, QuestGated, GivenWcid, EntryWcid, taken, OwnedHeld, ItemGate);
            }

            public long TakenOf(uint wcid) => Taken != null && Taken.TryGetValue(wcid, out var quantity) ? quantity : 0;

            public bool InTurnIn => FromItemEntry || TurnInGate;

            /// <summary>A Give of this wcid hands back the entry item or an item taken earlier on the path.</summary>
            public bool IsRefund(uint wcid) => EntryWcid == wcid || (Taken != null && Taken.ContainsKey(wcid));
        }

        /// <summary>One clock-time traversal. Not shared between threads; created per evaluation.</summary>
        private sealed class Walk
        {
            private readonly QuestStatusIndex index;
            private readonly IQuestStatusFacts facts;
            private readonly Dictionary<uint, long> counts;
            private readonly long at;
            private int visits;

            public Walk(QuestStatusIndex index, IQuestStatusFacts facts, Dictionary<uint, long> counts, long at)
            {
                this.index = index;
                this.facts = facts;
                this.counts = counts;
                this.at = at;
            }

            /// <summary>
            /// Takes recorded by the sets that finished inside the emote currently being walked. Each Actions call
            /// folds its final takes in here on the way out, and its caller merges them into its own path after
            /// the emote (live, a nested set's TakeItems happens before the outer set's next emote). With several
            /// selectable sets this is the union of their takes: the conservative choice under the min rule.
            /// </summary>
            private ImmutableDictionary<uint, long> nestedTaken;

            private static ImmutableDictionary<uint, long> MergeTaken(ImmutableDictionary<uint, long> a, ImmutableDictionary<uint, long> b)
            {
                if (a == null || a.Count == 0)
                    return b;
                if (b == null || b.Count == 0)
                    return a;

                foreach (var (wcid, quantity) in b)
                {
                    if (!a.TryGetValue(wcid, out var existing) || quantity > existing)
                        a = a.SetItem(wcid, quantity);
                }

                return a;
            }

            /// <summary>Path of (category, quest key) entered so far, for cycle detection.</summary>
            private readonly List<(EmoteCategory, string)> path = new List<(EmoteCategory, string)>();

            /// <summary>Whether GetEmoteSet(category, questKey) is already being walked (a Goto or branch cycle).</summary>
            private bool OnPath(EmoteCategory category, string questKey)
            {
                foreach (var (c, q) in path)
                {
                    if (c == category && string.Equals(q, questKey, StringComparison.OrdinalIgnoreCase))
                        return true;
                }

                return false;
            }

            /// <summary>facts.CountItems, memoised for the whole Evaluate call.</summary>
            public long CountItems(uint wcid)
            {
                if (!counts.TryGetValue(wcid, out var count))
                    counts[wcid] = count = facts.CountItems(wcid);

                return count;
            }

            /// <summary>
            /// The result of GetEmoteSet(category, questKey) followed by that set. One selectable set that the roll
            /// always picks counts as itself; otherwise the LOWEST over the selectable sets counts, and None when
            /// the roll can select nothing.
            /// </summary>
            public int Category(EmoteCategory category, string questKey, uint? wcid, Context ctx)
            {
                var selection = index.Select(category, questKey, wcid);
                var sets = selection.sets;

                if (sets.Length == 0)
                    return RankNone;

                var key = (category, questKey);

                if (selection.MayBeNone || path.Count >= MaxDepth || OnPath(category, questKey))
                {
                    SkippedTakes(index.ReachableTakes(category, questKey), ctx);
                    return RankNone;
                }

                path.Add(key);

                try
                {
                    var rank = int.MaxValue;

                    for (var i = 0; i < sets.Length; i++)
                    {
                        rank = Math.Min(rank, Set(sets[i], ctx));

                        if (rank == RankNone && i < sets.Length - 1)
                        {
                            // The rank cannot go lower; the sets not walked still count for their takes.
                            SkippedTakes(index.ReachableTakes(category, questKey), ctx);
                            break;
                        }
                    }

                    return rank;
                }
                finally
                {
                    path.RemoveAt(path.Count - 1);
                }
            }

            /// <summary>
            /// Records the takes of sets the walk did not need for the rank (a superset, added on top of this path's
            /// own takes), so a refund or count after them in an outer set still sees them.
            /// </summary>
            private void SkippedTakes(ImmutableDictionary<uint, long> reachable, Context ctx)
            {
                if (reachable.Count == 0)
                    return;

                nestedTaken = MergeTaken(nestedTaken, QuestStatusIndex.AddTakes(ctx.Taken ?? ImmutableDictionary<uint, long>.Empty, reachable));
            }

            public int Set(PropertiesEmote set, Context ctx)
            {
                if (++visits > MaxSetVisits)
                {
                    SkippedTakes(index.ReachableTakes(set), ctx);
                    return RankNone;
                }

                return Actions(index.ActionsOf(set), 0, ctx);
            }

            /// <summary>
            /// The quest a StampQuest / IncrementQuest / SetQuestCompletions writes, or null when the live case is a
            /// no-op (SetQuestCompletions with no Amount, IncrementQuest with Amount &lt;= 0) or throws (a null
            /// Message: <paramref name="abandon"/> is set). Null for any other emote type.
            /// </summary>
            private static string WriteQuestName(PropertiesEmoteAction emote, out bool abandon)
            {
                abandon = false;

                var type = (EmoteType)emote.Type;

                if (type != EmoteType.StampQuest && type != EmoteType.IncrementQuest && type != EmoteType.SetQuestCompletions)
                    return null;

                // Live no-ops: SetQuestCompletions needs an Amount; QuestManager.Increment loops Amount times,
                // so zero or a negative amount never reaches the quest name.
                if (type == EmoteType.SetQuestCompletions && emote.Amount == null)
                    return null;

                if (type == EmoteType.IncrementQuest && (emote.Amount ?? 1) <= 0)
                    return null;

                if (emote.Message == null)
                {
                    // StampQuest reads questName.EndsWith and throws on null; the others pass the null on to
                    // QuestManager.GetQuestName, which throws too.
                    abandon = true;
                    return null;
                }

                return QuestManager.GetQuestName(emote.Message);
            }

            /// <summary>The emotes of one set from <paramref name="start"/> on, in order.</summary>
            private int Actions(ImmutableArray<PropertiesEmoteAction> actions, int start, Context ctx)
            {
                var rank = RankNone;

                for (var i = start; i < actions.Length; i++)
                {
                    var action = actions[i];

                    if ((EmoteType)action.Type == EmoteType.TakeItems)
                    {
                        var take = TakeItems(action, ctx);

                        if (take == TakeOutcome.Invalid)
                            continue;

                        // Live TakeItems takes what it can either way, so a later Give of the same wcid is a refund,
                        // and a later count of it sees it gone.
                        var quantity = (action.StackSize ?? 1) == -1 ? long.MaxValue : (action.StackSize ?? 1);
                        var taken = ctx.WithTaken(action.WeenieClassId.Value, quantity);

                        if (take == TakeOutcome.Enough)
                        {
                            ctx = taken.WithItemGate();
                        }
                        else if (ctx.OwnedHeld && !ctx.FromItemEntry && !ctx.ItemGate)
                        {
                            // An unsatisfied TakeItems gate on a started quest: if the rest of the set would turn in
                            // with enough held, it is a hand-in that is still short - InProgress, and its effects
                            // are not also counted as an offer (live they would land anyway, because TakeItems is
                            // not a branch, but showing yellow "?" for a short hand-in would mislead). This holds
                            // past a satisfied quest gate too (InqQuest or InqQuestSolves): the quest flag
                            // says the deed is done, not that the items are in the pack. Live content of the shape
                            // "InqQuest success -> TakeItems -> award" pays even when TakeItems finds nothing, so
                            // reading the rest of the set there would show a green for a hand-in that is short.
                            var outer = nestedTaken;
                            var wouldTurnIn = Actions(actions, i + 1, taken.WithItemGate()) == RankTurnIn;
                            nestedTaken = outer; // a hypothetical walk records no takes

                            if (wouldTurnIn)
                            {
                                nestedTaken = MergeTaken(nestedTaken, taken.Taken);
                                return Math.Max(rank, RankInProgress);
                            }

                            ctx = taken;
                        }
                        else
                        {
                            ctx = taken;
                        }

                        continue;
                    }

                    // A title in a set that hands the entry item (or a taken item) back is a rejection, not a payout:
                    // Aun Gehaua 11200 (33319 / 33320) titles a repeat bell-ringer and returns the bell. Only the
                    // title is discounted; any other award in the set still counts.
                    if ((EmoteType)action.Type == EmoteType.AddCharacterTitle && SetRefunds(actions, ctx))
                        continue;

                    var saved = nestedTaken;
                    nestedTaken = null;

                    var step = Action(action, ctx, out var abandon);

                    var inner = nestedTaken;
                    nestedTaken = saved;
                    ctx = ctx.WithNestedTaken(inner);

                    rank = Math.Max(rank, step);

                    // A live ExecuteEmote that throws abandons the rest of its set (DoEnqueue catch).
                    if (abandon)
                        break;
                }

                nestedTaken = MergeTaken(nestedTaken, ctx.Taken);

                return rank;
            }

            /// <summary>Whether the set contains a Give that is a refund on this path (of the entry item, or of an item taken).</summary>
            private static bool SetRefunds(ImmutableArray<PropertiesEmoteAction> actions, Context ctx)
            {
                foreach (var a in actions)
                {
                    if ((EmoteType)a.Type == EmoteType.Give && a.WeenieClassId.HasValue && ctx.IsRefund(a.WeenieClassId.Value))
                        return true;
                }

                return false;
            }

            private enum TakeOutcome { Invalid, Short, Enough }

            /// <summary>
            /// Live TakeItems is not a branch: it takes what it can and the set carries on. Here it is a turn-in gate
            /// for the rest of its set, satisfied when the character holds the full amount (any, for -1).
            /// </summary>
            private TakeOutcome TakeItems(PropertiesEmoteAction emote, Context ctx)
            {
                var wcid = emote.WeenieClassId ?? 0;
                var amount = emote.StackSize ?? 1;

                if (wcid == 0 || amount < -1 || amount == 0)
                    return TakeOutcome.Invalid;

                var required = amount == -1 ? 1 : amount;

                return Count(wcid, ctx) >= required ? TakeOutcome.Enough : TakeOutcome.Short;
            }

            /// <summary>
            /// InProgress for an unsatisfied gate: the path passed an owned quest the character holds, and the gate's
            /// satisfied branch would classify as TurnIn.
            /// </summary>
            private int UnsatisfiedGate(EmoteCategory satisfiedCategory, string message, Context ctx)
            {
                if (!ctx.OwnedHeld)
                    return RankNone;

                var outer = nestedTaken;
                var wouldTurnIn = Category(satisfiedCategory, message, null, ctx.WithItemGate()) == RankTurnIn;
                nestedTaken = outer; // a hypothetical walk records no takes

                return wouldTurnIn ? RankInProgress : RankNone;
            }

            private bool CanSolve(string questName)
            {
                var next = facts.GetNextSolveUnix(questName);
                return next.HasValue && at >= next.Value;
            }

            /// <summary>
            /// Whether a StampQuest, IncrementQuest or SetQuestCompletions would change the character's registry.
            ///
            /// Deliberately STRICTER than live: QuestManager.Update refuses an existing row only on IsMaxSolves (and
            /// SetQuestCompletions does not check the cooldown at all), so live content can re-stamp a row inside its
            /// cooldown. Here a write on an existing row also needs CanSolve. The effect is that Available is
            /// under-reported for a write landing inside a cooldown, never over-reported.
            /// </summary>
            private bool WriteChangesState(string questName) => CanSolve(questName) && !facts.IsMaxSolves(questName);

            private long Count(uint wcid, Context ctx)
            {
                var count = CountItems(wcid);

                if (ctx.GivenWcid == wcid)
                    count -= 1;

                var taken = ctx.TakenOf(wcid);
                count = taken >= count ? 0 : count - taken;

                return Math.Max(0, count);
            }

            private bool IsOwnedAndHeld(string questName) => index.OwnedQuests.Contains(questName) && facts.HasQuest(questName);

            /// <summary>
            /// An award (refunds are already excluded by the caller, R6). In a turn-in context: TurnIn (R1). Outside
            /// one, any award other than a Give is TurnIn (R3: talking pays). A Give outside a turn-in context is a
            /// quest start or an intermediate step, never the completion, so it is Available (R4, R5), whether or not
            /// the path involves a quest and whether or not the character already carries the given item. The one
            /// exclusion is a predicate on an owned quest the character holds (a replacement Give), which is None.
            /// Owner ruling 2026-12-10: "Green if the handout is quest completion. Yellow ? if the handout is the
            /// start or intermediate step of the quest." This supersedes the 2026-12-01 ruling that an ungated Give
            /// was TurnIn (R5), which painted Worcer and Flinrala Ryndmad green with no quest complete.
            /// </summary>
            private static int AwardEffect(EmoteType type, Context ctx)
            {
                if (ctx.InTurnIn)
                    return RankTurnIn;

                if (type != EmoteType.Give)
                    return RankTurnIn;

                // A "here is a replacement" Give past a predicate on a quest this NPC owns that the character already
                // holds is not an offer (R4 exclusion).
                return ctx.OwnedHeld ? RankNone : RankAvailable;
            }

            /// <summary>
            /// A quest write the caller has already found would change the character's registry. In a turn-in context:
            /// TurnIn (R2, a hand-in that only advances a quest). Behind a quest predicate: Available (R7). Ungated, it
            /// is Available on a quest the character has never held that has a world row (R8), or on a held FINITE
            /// quest with more than one solve that is not maxed and can be solved now (R9, a lever sequence part way).
            /// Any other ungated write (a held unlimited quest; a held max-1 quest) is None (R10), and the giver
            /// fallback decides.
            /// </summary>
            private int WriteEffect(Context ctx, string quest)
            {
                if (ctx.InTurnIn)
                    return RankTurnIn;

                if (ctx.QuestGated)
                    return RankAvailable;

                var max = facts.GetMaxSolves(quest);

                if (max == null)
                    return RankNone;

                if (!facts.HasQuest(quest))
                    return RankAvailable;

                if (max.Value > 1 && !facts.IsMaxSolves(quest) && CanSolve(quest))
                    return RankAvailable;

                return RankNone;
            }

            private int Action(PropertiesEmoteAction emote, Context ctx, out bool abandon)
            {
                abandon = false;

                var type = (EmoteType)emote.Type;
                var message = emote.Message;

                if (IsAward(type))
                {
                    switch (type)
                    {
                        case EmoteType.Give:
                            if (emote.WeenieClassId == null || ctx.IsRefund(emote.WeenieClassId.Value))
                                return RankNone;
                            break;

                        case EmoteType.AwardXP:
                            if ((emote.Amount64 ?? emote.Amount ?? 0) <= 0)
                                return RankNone;
                            break;

                        case EmoteType.AwardSkillPoints:
                        case EmoteType.AwardSkillXP:
                            // Live casts (Skill)emote.Stat and (uint)emote.Amount: a null throws and the set is abandoned.
                            if (emote.Stat == null || emote.Amount == null)
                            {
                                abandon = true;
                                return RankNone;
                            }
                            break;

                        case EmoteType.AddCharacterTitle:
                            // Live: AddTitle((CharacterTitle)emote.Amount) when Amount != 0. A null Amount passes
                            // that test and the cast throws, abandoning the set; 0 is a no-op.
                            if (emote.Amount == null)
                            {
                                abandon = true;
                                return RankNone;
                            }
                            if (emote.Amount == 0)
                                return RankNone;
                            break;
                    }

                    return AwardEffect(type, ctx);
                }

                switch (type)
                {
                    case EmoteType.StampQuest:
                    case EmoteType.IncrementQuest:
                    case EmoteType.SetQuestCompletions:
                    {
                        var quest = WriteQuestName(emote, out abandon);

                        if (quest == null)
                            return RankNone;

                        return WriteChangesState(quest) ? WriteEffect(ctx, quest) : RankNone;
                    }

                    case EmoteType.Goto:
                        return Category(EmoteCategory.GotoSet, message, null, ctx);

                    case EmoteType.UpdateQuest:
                    {
                        if (message == null)
                        {
                            abandon = true; // QuestManager.HasQuest(null) -> GetQuestName throws
                            return RankNone;
                        }

                        var quest = QuestManager.GetQuestName(message);

                        // A quest with no world row is never state-changing here (R14), matching WriteChangesState:
                        // the write half contributes nothing, the branch walk is unchanged.
                        var hasRow = facts.GetMaxSolves(quest) != null;

                        if (!facts.HasQuest(quest))
                        {
                            // Update adds the row, so HasQuest is then true: QuestSuccess.
                            var added = ctx.WithQuestGate();
                            var write = hasRow ? WriteEffect(added, quest) : RankNone;
                            return Math.Max(write, Category(EmoteCategory.QuestSuccess, message, null, added));
                        }

                        var gated = ctx.WithQuestPredicate(IsOwnedAndHeld(quest));

                        if (CanSolve(quest))
                        {
                            var write = hasRow ? WriteEffect(gated, quest) : RankNone;
                            return Math.Max(write, Category(EmoteCategory.QuestSuccess, message, null, gated));
                        }

                        return Category(EmoteCategory.QuestFailure, message, null, gated);
                    }

                    case EmoteType.InqQuest:
                    {
                        if (message == null)
                        {
                            abandon = true;
                            return RankNone;
                        }

                        var quest = QuestManager.GetQuestName(message);
                        var has = facts.HasQuest(quest);
                        var success = has && !CanSolve(quest);
                        var owned = index.OwnedQuests.Contains(quest);
                        var branch = ctx.WithQuestPredicate(has && owned);

                        // "Done the deed": a flag stamped by a kill or an object, held by the character, that this NPC
                        // ERASES on payout. A flag the NPC only stamps (a "met you" or cooldown flag) stays set. For a
                        // non-Give award the flag no longer matters: it is green either way (R3). Only a Give or a
                        // quest write behind it still depends on the turn-in gate, so gating on a stamped-only flag
                        // would turn a replacement Give green: Roderick 38034.
                        if (success && has && owned && index.ErasedQuests.Contains(quest))
                            branch = branch.WithTurnInGate();

                        var rank = Category(success ? EmoteCategory.QuestSuccess : EmoteCategory.QuestFailure, message, null, branch);

                        // A counter with a solve limit not yet reached (the kill-task shape: QuestManager.HandleKillTask ->
                        // ApplyKillStamp -> Stamp increments a HELD row until IsMaxSolves, and only then does InqQuest
                        // succeed, because CanSolve turns false at max solves): an unsatisfied turn-in gate.
                        if (!success && has && owned && facts.GetMaxSolves(quest) is int max && max > 0 && facts.GetQuestSolves(quest) < max)
                            rank = Math.Max(rank, UnsatisfiedGate(EmoteCategory.QuestSuccess, message, branch));

                        return rank;
                    }

                    case EmoteType.InqQuestSolves:
                    {
                        if (message == null)
                        {
                            abandon = true;
                            return RankNone;
                        }

                        var quest = QuestManager.GetQuestName(message);
                        var has = facts.HasQuest(quest);
                        var solves = has ? facts.GetQuestSolves(quest) : 0;
                        var success = solves >= (emote.Min ?? int.MinValue) && solves <= (emote.Max ?? int.MaxValue);
                        var owned = index.OwnedQuests.Contains(quest);
                        var branch = ctx.WithQuestPredicate(has && owned);

                        if (success && has && owned)
                            branch = branch.WithTurnInGate();

                        var rank = Category(success ? EmoteCategory.QuestSuccess : EmoteCategory.QuestFailure, message, null, branch);

                        // Below the minimum on an owned quest the character holds: an unsatisfied turn-in gate.
                        if (!success && has && owned && solves < (emote.Min ?? int.MinValue))
                            rank = Math.Max(rank, UnsatisfiedGate(EmoteCategory.QuestSuccess, message, branch));

                        return rank;
                    }

                    case EmoteType.InqQuestBitsOn:
                    case EmoteType.InqQuestBitsOff:
                    {
                        if (message == null)
                        {
                            abandon = true; // QuestManager.HasQuestBits / HasNoQuestBits -> GetQuestName throws
                            return RankNone;
                        }

                        var quest = QuestManager.GetQuestName(message);
                        var has = facts.HasQuest(quest);
                        var bits = emote.Amount ?? 0;
                        var solves = has ? facts.GetQuestSolves(quest) : 0;

                        bool success;

                        if (type == EmoteType.InqQuestBitsOn)
                            success = has && (solves & bits) == bits;
                        else
                            success = !has || (solves & bits) == 0;

                        var branch = ctx.WithQuestPredicate(has && index.OwnedQuests.Contains(quest));

                        return Category(success ? EmoteCategory.QuestSuccess : EmoteCategory.QuestFailure, message, null, branch);
                    }

                    case EmoteType.InqOwnsItems:
                    {
                        var required = emote.StackSize ?? 1;
                        var success = Count(emote.WeenieClassId ?? 0, ctx) >= required;

                        if (success)
                            return Category(EmoteCategory.TestSuccess, message, null, ctx.WithItemGate());

                        return Math.Max(Category(EmoteCategory.TestFailure, message, null, ctx), UnsatisfiedGate(EmoteCategory.TestSuccess, message, ctx));
                    }

                    case EmoteType.InqYesNo:
                        // Assume the character answers yes (Confirmation_YesNo runs TestSuccess on yes).
                        return Category(EmoteCategory.TestSuccess, message, null, ctx);

                    case EmoteType.InqNumCharacterTitles:
                    {
                        var titles = facts.GetIntStat(PropertyInt.NumCharacterTitles);
                        var success = titles != null && titles >= (emote.Min ?? int.MinValue) && titles <= (emote.Max ?? int.MaxValue);

                        return Category(success ? EmoteCategory.NumCharacterTitlesSuccess : EmoteCategory.NumCharacterTitlesFailure, message, null, ctx);
                    }

                    case EmoteType.InqBoolStat:
                    case EmoteType.InqIntStat:
                    case EmoteType.InqInt64Stat:
                    case EmoteType.InqFloatStat:
                    case EmoteType.InqStringStat:
                    case EmoteType.InqAttributeStat:
                    case EmoteType.InqRawAttributeStat:
                    case EmoteType.InqSecondaryAttributeStat:
                    case EmoteType.InqRawSecondaryAttributeStat:
                    case EmoteType.InqSkillStat:
                    case EmoteType.InqRawSkillStat:
                    case EmoteType.InqSkillTrained:
                    case EmoteType.InqSkillSpecialized:
                    {
                        if (emote.Stat == null)
                        {
                            // The live cast of a null Stat throws, and DoEnqueue abandons the rest of the set.
                            abandon = true;
                            return RankNone;
                        }

                        return StatInquiry(type, emote, ctx);
                    }
                }

                if (UndecidableBranchTypes.Contains(type))
                {
                    var gated = type == EmoteType.InqEvent || type == EmoteType.InqPackSpace || type == EmoteType.InqContractsFull || type == EmoteType.ClaimRewardOnce || type == EmoteType.InqFellowNum
                        ? ctx
                        : ctx.WithQuestGate();

                    var lowest = int.MaxValue;

                    foreach (var target in BranchTargets(type))
                    {
                        lowest = Math.Min(lowest, Category(target, message, null, gated));

                        if (lowest == RankNone)
                        {
                            // The rank cannot go lower; every branch still counts for its takes.
                            foreach (var other in BranchTargets(type))
                                SkippedTakes(index.ReachableTakes(other, message), gated);

                            break;
                        }
                    }

                    return lowest == int.MaxValue ? RankNone : lowest;
                }

                return RankNone;
            }

            private int StatInquiry(EmoteType type, PropertiesEmoteAction emote, Context ctx)
            {
                var message = emote.Message;
                var stat = emote.Stat.Value;

                bool missing;
                bool success;

                switch (type)
                {
                    case EmoteType.InqBoolStat:
                    {
                        var value = facts.GetBoolStat((PropertyBool)stat);
                        missing = value == null;
                        success = value ?? false;
                        break;
                    }

                    case EmoteType.InqIntStat:
                    {
                        var value = (PropertyInt)stat == PropertyInt.Level ? facts.Level : facts.GetIntStat((PropertyInt)stat);
                        missing = value == null;
                        var v = value ?? 0;
                        success = v >= (emote.Min ?? int.MinValue) && v <= (emote.Max ?? int.MaxValue);
                        break;
                    }

                    case EmoteType.InqInt64Stat:
                    {
                        var value = facts.GetInt64Stat((PropertyInt64)stat);
                        missing = value == null;
                        var v = value ?? 0;
                        // Copy of Int64StatInquiry.InRange: a Luminance ceiling at the retail cap is open, because the bank is uncapped.
                        var max = (PropertyInt64)stat == PropertyInt64.AvailableLuminance && emote.Max64 >= RetailLuminanceCap ? null : emote.Max64;
                        success = v >= (emote.Min64 ?? long.MinValue) && v <= (max ?? long.MaxValue);
                        break;
                    }

                    case EmoteType.InqFloatStat:
                    {
                        var value = facts.GetFloatStat((PropertyFloat)stat);
                        missing = value == null;
                        var v = value ?? 0.0;
                        success = v >= (emote.MinDbl ?? double.MinValue) && v <= (emote.MaxDbl ?? double.MaxValue);
                        break;
                    }

                    case EmoteType.InqStringStat:
                    {
                        var value = facts.GetStringStat((PropertyString)stat);
                        missing = value == null;
                        success = value != null && value.Equals(emote.TestString);
                        break;
                    }

                    case EmoteType.InqAttributeStat:
                    case EmoteType.InqRawAttributeStat:
                    {
                        var value = facts.GetAttribute((PropertyAttribute)stat, type == EmoteType.InqRawAttributeStat);
                        missing = value == null;
                        success = value != null && value >= (emote.Min ?? int.MinValue) && value <= (emote.Max ?? int.MaxValue);
                        break;
                    }

                    case EmoteType.InqSecondaryAttributeStat:
                    case EmoteType.InqRawSecondaryAttributeStat:
                    {
                        var value = facts.GetVital((PropertyAttribute2nd)stat, type == EmoteType.InqRawSecondaryAttributeStat);
                        missing = value == null;
                        success = value != null && value >= (emote.Min ?? int.MinValue) && value <= (emote.Max ?? int.MaxValue);
                        break;
                    }

                    case EmoteType.InqSkillStat:
                    case EmoteType.InqRawSkillStat:
                    {
                        var value = facts.GetSkill((Skill)stat, type == EmoteType.InqRawSkillStat);
                        missing = value == null;
                        success = value != null && value >= (emote.Min ?? int.MinValue) && value <= (emote.Max ?? int.MaxValue);
                        break;
                    }

                    case EmoteType.InqSkillTrained:
                    {
                        var adv = facts.GetSkillAdvancement((Skill)stat);
                        missing = adv == null;
                        success = adv != null && adv >= SkillAdvancementClass.Trained;
                        break;
                    }

                    case EmoteType.InqSkillSpecialized:
                    {
                        var adv = facts.GetSkillAdvancement((Skill)stat);
                        missing = adv == null;
                        success = adv == SkillAdvancementClass.Specialized;
                        break;
                    }

                    default:
                        return RankNone;
                }

                var normal = success ? EmoteCategory.TestSuccess : EmoteCategory.TestFailure;

                if (missing)
                {
                    // HasValidTestNoQuality: GetEmoteSet(TestNoQuality, message) != null, itself rolled.
                    var noQuality = index.Select(EmoteCategory.TestNoQuality, message, null, out var noQualityMayBeNone);

                    if (noQuality.Count > 0)
                    {
                        var viaNoQuality = Category(EmoteCategory.TestNoQuality, message, null, ctx);

                        if (!noQualityMayBeNone)
                            return viaNoQuality;

                        // The existence check itself can roll none: either branch can run, keep the lower.
                        return Math.Min(viaNoQuality, Category(normal, message, null, ctx));
                    }
                }

                return Category(normal, message, null, ctx);
            }
        }
    }
}
