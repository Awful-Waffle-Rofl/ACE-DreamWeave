using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;

using ACE.Entity.Enum;
using ACE.Entity.Models;
using ACE.Server.Managers;

namespace ACE.Server.QuestStatus
{
    /// <summary>An NPC (or chest) the reward walk can read: its emote list and whether it takes gifts.</summary>
    public sealed record QuestRewardNpc(ICollection<PropertiesEmote> Emotes, bool AllowGive);

    /// <summary>
    /// An item a Give hands out: its name, whether it is a generator (a loot roll, not a fixed item), and the weenie facts
    /// <see cref="QuestRewardClassifier"/> reads. The classification fields default to "absent".
    /// </summary>
    public sealed record QuestRewardItem(
        string Name,
        bool IsLootGenerator,
        WeenieType WeenieType = WeenieType.Undef,
        ItemType ItemType = ItemType.None,
        EquipMask ValidLocations = EquipMask.None,
        int? WeaponSkill = null,
        int? AmmoType = null,
        int? WeaponType = null);

    /// <summary>
    /// What the reward walk reads of the world. The server implements it over the world database; tests implement it over hand-built emote
    /// lists. Every call may be made from a background thread.
    /// </summary>
    public interface IQuestRewardWorld
    {
        /// <summary>The NPC's emote list, or null when the wcid has no weenie or no emotes.</summary>
        QuestRewardNpc GetNpc(uint wcid);

        /// <summary>The item's name, or null when the wcid is unknown.</summary>
        QuestRewardItem GetItem(uint wcid);

        /// <summary>
        /// The reverse index: for each of the stamps, the distinct wcids with a StampQuest / SetQuestCompletions / IncrementQuest /
        /// UpdateQuest emote action whose quest (comment-stripped, case-insensitive) is that stamp. One pass over the whole table; called
        /// once per catalog load, and only when some guide has no candidate that writes its anchor.
        /// </summary>
        IReadOnlyDictionary<string, IReadOnlyList<uint>> WcidsByStamp(IReadOnlyCollection<string> stamps);
    }

    /// <summary>What walking one NPC for the anchor stamps found.</summary>
    public sealed class QuestRewardWalkResult
    {
        /// <summary>The reward form, or null when no path from Use / Give / Refuse reaches a write of the anchor.</summary>
        public RewardForm Form { get; init; }

        /// <summary>The walk was cut (visit cap, depth cap) or an item could not be named: the form is a lower bound.</summary>
        public bool Partial { get; init; }

        /// <summary>
        /// The guide names no item this NPC takes, and the items it does take reach different rewards: the guide cannot say which applies,
        /// so listing them would show some other quest bracket's reward as this guide's.
        /// </summary>
        public bool Ambiguous { get; init; }
    }

    /// <summary>
    /// The pure dry run behind the quest reward summary. It walks one NPC's emote tree from the entry points a player can reach (Use,
    /// and Give / Refuse for each item an emote set names), player-independent: it takes every branch of every predicate and reports
    /// what each branch hands out. Nothing is executed, nothing is read from a player, and no live emote code is shared: set selection
    /// goes through <see cref="QuestStatusIndex"/> (the same cached index the quest indicator walk uses) and the branch table is
    /// <see cref="QuestStatusEvaluator.BranchTargets"/>.
    ///
    /// What counts as the reward of an anchor stamp (the quest's completion stamp):
    /// - an "anchor set" is a set that writes the anchor (StampQuest / SetQuestCompletions / IncrementQuest / UpdateQuest). Everything an
    ///   anchor set does counts, including every set nested below it through branches and gotos (the Gaerlan gifts are three sets deeper
    ///   than the set that stamps the anchor);
    /// - on the way down to an anchor set, the awards of each enclosing set count too, and a branch that cannot reach an anchor write
    ///   is dropped (the "you already did this" and "come back later" branches complete nothing);
    /// - a Give of the item the player handed over, or of an item an earlier TakeItems took, is a refund and not a reward.
    ///
    /// A choice among sibling sets of one category with probabilities is a Random group weighted by the live selection rule (a set is
    /// picked when the previous probability &lt;= roll &lt; its own, so the weight is p_i - p_(i-1) over the sets sorted by probability);
    /// every other branch is a Varies group. One instance is one walk of one NPC: not shared between threads.
    /// </summary>
    public sealed class QuestRewardWalker
    {
        /// <summary>Nested category depth cap. Deeper than the indicator walk's 32: a gift chain over every skill nests two categories per skill.</summary>
        public const int MaxDepth = 128;

        private readonly QuestStatusIndex index;
        private readonly IReadOnlySet<string> anchors;
        private readonly IQuestRewardWorld world;
        private readonly Dictionary<uint, QuestRewardItem> items = new();
        private readonly List<(EmoteCategory, string)> path = new();
        private readonly Dictionary<MemoKey, RewardForm> memo = new();
        private readonly Dictionary<PropertiesEmote, IReadOnlySet<string>> stampsBySet = new(ReferenceEqualityComparer.Instance);

        private readonly bool awardMode;
        private int visits;
        private int cuts;
        private bool partial;

        private readonly record struct MemoKey(PropertiesEmote Set, bool InAnchor, uint? Entry, string Taken);

        /// <summary>The walk state flowing down a path: the item entry and what TakeItems took, for refund detection.</summary>
        private readonly record struct Ctx(bool InAnchor, uint? Entry, ImmutableSortedSet<uint> Taken)
        {
            public string TakenKey => string.Join(",", Taken ?? ImmutableSortedSet<uint>.Empty);
            public bool IsRefund(uint wcid) => Entry == wcid || (Taken != null && Taken.Contains(wcid));
        }

        /// <param name="awardMode">
        /// No anchor stamp: the roots are a hand-in or talk step's own sets, and a set that pays an award plays the part of the anchor set
        /// (everything it does, and everything nested under it, counts; a branch that cannot reach an award is dropped).
        /// </param>
        public QuestRewardWalker(QuestStatusIndex index, IReadOnlySet<string> anchors, IQuestRewardWorld world, bool awardMode = false)
        {
            this.awardMode = awardMode;
            this.index = index ?? throw new ArgumentNullException(nameof(index));
            this.anchors = anchors ?? throw new ArgumentNullException(nameof(anchors));
            this.world = world ?? throw new ArgumentNullException(nameof(world));
        }

        /// <summary>Whether the NPC can write any of the anchors from Use / Give / Refuse (the candidate test).</summary>
        public static bool WritesAnchor(QuestStatusIndex index, IReadOnlySet<string> anchors) => index.StampedQuests.Any(anchors.Contains);

        /// <summary>
        /// Walks every entry point: Use, then each Refuse and Give item wcid (Give only when <paramref name="allowGive"/>).
        /// <paramref name="guideItems"/> are the item wcids the guide itself names. When the NPC takes any of them and pays for it (a set
        /// that reaches the anchor), only those items are roots: an NPC with one set per item for several quest brackets pays this guide's
        /// bracket only. Otherwise (the guide names no such item, or the ones it names only start the quest) every item the NPC takes is a
        /// root, unless they reach different rewards: then the result is <see cref="QuestRewardWalkResult.Ambiguous"/>.
        /// </summary>
        public QuestRewardWalkResult Walk(bool allowGive, IReadOnlySet<uint> guideItems = null)
        {
            var root = new Ctx(false, null, ImmutableSortedSet<uint>.Empty);
            var use = new RewardOption(null, 1, Category(EmoteCategory.Use, null, null, root));

            (RewardForm Refuse, RewardForm Give) ItemForms(uint wcid)
            {
                var ctx = root with { Entry = wcid };
                return (Category(EmoteCategory.Refuse, null, wcid, ctx), allowGive ? Category(EmoteCategory.Give, null, wcid, ctx) : null);
            }

            var named = guideItems == null ? new List<uint>() : index.ItemEntryWcids.Where(guideItems.Contains).ToList();
            var forms = new Dictionary<uint, (RewardForm Refuse, RewardForm Give)>();

            foreach (var wcid in named)
                forms[wcid] = ItemForms(wcid);

            var restricted = forms.Values.Any(f => f.Refuse != null || f.Give != null);

            if (!restricted)
            {
                foreach (var wcid in index.ItemEntryWcids.Where(w => !forms.ContainsKey(w)))
                    forms[wcid] = ItemForms(wcid);
            }

            var entries = new List<RewardOption> { use };
            var itemForms = new List<RewardForm>();

            foreach (var (_, f) in forms.OrderBy(kv => kv.Key))
            {
                entries.Add(new RewardOption(null, 1, f.Refuse));
                entries.Add(new RewardOption(null, 1, f.Give));
                itemForms.AddRange(new[] { f.Refuse, f.Give }.Where(x => x != null));
            }

            return new QuestRewardWalkResult
            {
                Form = RewardForm.Choice(RewardGroupKind.Varies, null, entries),
                Partial = partial,
                Ambiguous = !restricted && itemForms.Select(f => f.Key).Distinct().Count() > 1,
            };
        }

        /// <summary>
        /// Award mode roots: for a hand-in step, the NPC's Refuse and Give sets for each handed-in item wcid (that item is the entry, so giving it back is
        /// a refund); for a talk step, its Use sets. Gifts are not required to be enabled: the guide says the player hands the item in.
        /// </summary>
        public QuestRewardWalkResult WalkAwards(IEnumerable<uint> handedInItems, bool talk)
        {
            var entries = new List<RewardOption>();
            var root = new Ctx(false, null, ImmutableSortedSet<uint>.Empty);

            // The live give path runs a Refuse set for the item first, then a Give set; retail turn-ins use either.
            foreach (var wcid in handedInItems)
            {
                entries.Add(new RewardOption(null, 1, Category(EmoteCategory.Refuse, null, wcid, root with { Entry = wcid })));
                entries.Add(new RewardOption(null, 1, Category(EmoteCategory.Give, null, wcid, root with { Entry = wcid })));
            }

            if (talk)
                entries.Add(new RewardOption(null, 1, Category(EmoteCategory.Use, null, null, root)));

            return new QuestRewardWalkResult
            {
                Form = RewardForm.Choice(RewardGroupKind.Varies, null, entries),
                Partial = partial,
            };
        }

        /// <summary>
        /// The result of the selection for (category, quest key, wcid): one selectable set is that set; several are a Random group; null
        /// when none reaches an anchor. <paramref name="ctx"/> InAnchor means an enclosing set already wrote the anchor, so a branch that
        /// completes nothing still counts (as an empty alternative) instead of being dropped.
        /// </summary>
        private RewardForm Category(EmoteCategory category, string questKey, uint? wcid, Ctx ctx)
        {
            var selection = index.Select(category, questKey, wcid);

            if (selection.Sets.Count == 0)
                return null;

            if (path.Count >= MaxDepth)
            {
                partial = true;
                cuts++;
                return null;
            }

            var key = (category, questKey);

            foreach (var (c, q) in path)
            {
                if (c == category && string.Equals(q, questKey, StringComparison.OrdinalIgnoreCase))
                {
                    cuts++;
                    return null;
                }
            }

            path.Add(key);

            try
            {
                // The sets in the order the live roll sorts them (a stable sort by probability); each selectable set owns the slice
                // of [0, 1) from the previous probability to its own.
                var ordered = selection.Sets.OrderBy(s => s.Probability).ToList();
                var options = new List<RewardOption>();
                var lower = 0.0;

                foreach (var set in ordered)
                {
                    var weight = Weight(set.Probability, lower);
                    lower = Math.Max(lower, set.Probability);

                    var form = WalkSet(set, ctx);

                    if (form != null)
                        options.Add(new RewardOption(null, weight, form));
                }

                // Past an anchor write, a roll that can pick no set at all is a chance of nothing.
                if (ctx.InAnchor && selection.MayBeNone && options.Count > 0)
                    options.Add(new RewardOption(null, Math.Max(0, 1.0 - lower), RewardForm.Empty));

                if (options.Count == 0)
                    return null;

                // One set that is always picked is just that set.
                if (ordered.Count == 1 && !selection.MayBeNone)
                    return options[0].Form;

                return RewardForm.Choice(RewardGroupKind.Random, null, options);
            }
            finally
            {
                path.RemoveAt(path.Count - 1);
            }
        }

        /// <summary>The share of the roll a selectable set owns: p_i - p_(i-1), the live "first set with probability above the roll" rule.</summary>
        public static double Weight(float probability, double previousProbability) => Math.Max(0.0, Math.Min(probability, 1.0) - previousProbability);

        private RewardForm WalkSet(PropertiesEmote set, Ctx ctx)
        {
            var key = new MemoKey(set, ctx.InAnchor, ctx.Entry, ctx.TakenKey);

            if (memo.TryGetValue(key, out var known))
                return known;

            if (++visits > QuestStatusEvaluator.MaxSetVisits)
            {
                partial = true;
                cuts++;
                return null;
            }

            var cutsBefore = cuts;
            var form = WalkSetCore(set, ctx);

            // A result that depended on a cut (a cycle on the current path, the visit cap) is not the set's own, so it is not reused.
            if (cuts == cutsBefore)
                memo[key] = form;

            return form;
        }

        private RewardForm WalkSetCore(PropertiesEmote set, Ctx ctx)
        {
            var actions = index.ActionsOf(set);
            var anchored = ctx.InAnchor
                || (awardMode ? PaysAward(actions, ctx) : actions.Any(a => IsAnchorWrite(a) && (EmoteType)a.Type != EmoteType.UpdateQuest));
            var inner = ctx with { InAnchor = anchored };

            var parts = new List<RewardForm>();
            var reached = anchored;

            foreach (var action in actions)
            {
                var type = (EmoteType)action.Type;

                if (type == EmoteType.TakeItems)
                {
                    if (action.WeenieClassId is uint taken && taken != 0)
                        inner = inner with { Taken = (inner.Taken ?? ImmutableSortedSet<uint>.Empty).Add(taken) };

                    continue;
                }

                if (QuestStatusEvaluator.IsAward(type))
                {
                    var award = Award(action, inner);

                    if (award != null)
                        parts.Add(RewardForm.Of(award));

                    continue;
                }

                if (type == EmoteType.Goto)
                {
                    var target = Category(EmoteCategory.GotoSet, action.Message, null, inner);

                    if (target != null)
                    {
                        parts.Add(target);
                        reached = true;
                    }

                    continue;
                }

                var targets = QuestStatusEvaluator.BranchTargets(type);

                if (targets.Count == 0)
                    continue;

                // A predicate with no message cannot select a branch live either (the emote throws and the set is abandoned).
                if (action.Message == null)
                {
                    partial = true;
                    break;
                }

                var branches = new List<(EmoteCategory Target, RewardForm Form)>();

                // UpdateQuest writes its row only when the player can solve it (the QuestSuccess branch); on a cooldown the failure branch
                // runs and nothing is stamped. So the anchor is written in the success branch, not by the emote as a whole.
                var writesAnchor = type == EmoteType.UpdateQuest && IsAnchorWrite(action);

                // A branch the NPC has no set for does nothing live. Past an anchor write that is an alternative (the player who takes it
                // gets nothing more), not a branch to drop: a reward guarded by "bits not yet set" is paid only on one side.
                var missing = new HashSet<EmoteCategory>();
                var cutHere = false;

                foreach (var target in targets)
                {
                    var branchCtx = writesAnchor && target == EmoteCategory.QuestSuccess ? inner with { InAnchor = true } : inner;
                    var cutsBeforeBranch = cuts;
                    var form = Category(target, action.Message, null, branchCtx);

                    if (form != null)
                        branches.Add((target, form));
                    else if (branchCtx.InAnchor && index.Select(target, action.Message, null).Sets.Count == 0)
                        missing.Add(target);

                    // Something below this branch was cut (a cycle back to a set on the path): what it holds is not known.
                    if (cuts != cutsBeforeBranch)
                        cutHere = true;
                }

                if (branches.Count == 0)
                    continue;

                if (missing.Count > 0)
                {
                    var ordered = new List<(EmoteCategory Target, RewardForm Form)>();

                    foreach (var target in targets)
                    {
                        if (missing.Contains(target))
                            ordered.Add((target, RewardForm.Empty));
                        else if (branches.FirstOrDefault(x => x.Target == target) is { Form: not null } found)
                            ordered.Add(found);
                    }

                    branches = ordered;
                }

                // A branch that was cut (a cycle) is neither empty nor absent: what it holds is unknown, so no once-only reading of this split.
                if (cutHere && (type == EmoteType.InqQuest || type == EmoteType.InqQuestBitsOn))
                    partial = true;

                reached = true;
                parts.Add(BranchForm(action, type, branches, inner, labelAllowed: !cutHere));
            }

            return reached ? RewardForm.Seq(parts) : null;
        }

        /// <summary>
        /// The group for one branching emote, with the "First time" / "Repeat" labels where the shape is that of a once-only reward:
        /// InqQuest X (or InqQuestBitsOn X) whose failure outcome writes X, so the player has never held it (first time) or already does
        /// (repeat). Outside an anchor set both outcomes must reach the quest's completion; inside one, the repeat side must do nothing
        /// (an anchored gift chain whose other side also pays is a gift chain, not a first / repeat split).
        /// </summary>
        private RewardForm BranchForm(PropertiesEmoteAction action, EmoteType type, List<(EmoteCategory Target, RewardForm Form)> branches, Ctx ctx, bool labelAllowed)
        {
            var labelled = false;

            if (labelAllowed && (type == EmoteType.InqQuest || type == EmoteType.InqQuestBitsOn))
            {
                var success = branches.Where(b => b.Target == EmoteCategory.QuestSuccess).Select(b => b.Form).FirstOrDefault();
                var failure = branches.Where(b => b.Target == EmoteCategory.QuestFailure).Select(b => b.Form).FirstOrDefault();

                var shape = ctx.InAnchor
                    ? failure != null && !failure.IsEmpty && (success == null || success.IsEmpty)
                    : type == EmoteType.InqQuest && success != null && failure != null;

                if (shape && WritesTested(action, type))
                    labelled = true;
            }

            var options = branches.Select(b => new RewardOption(
                labelled ? (b.Target == EmoteCategory.QuestFailure ? "First time" : "Repeat") : null,
                1,
                b.Form));

            return RewardForm.Choice(RewardGroupKind.Varies, HintFor(type, action), options);
        }

        /// <summary>
        /// Whether the failure outcome of an inquiry on this quest writes the quest, i.e. only a player who never held it gets there: a
        /// stamp (or any write) for InqQuest; for InqQuestBitsOn, a SetQuestBitsOn that sets every bit the inquiry tests.
        /// </summary>
        private bool WritesTested(PropertiesEmoteAction action, EmoteType type)
        {
            var quest = QuestManager.GetQuestName(action.Message);
            var writes = StampsInCategory(EmoteCategory.QuestFailure, action.Message);

            if (type != EmoteType.InqQuestBitsOn)
                return writes.Contains(quest) || writes.Any(w => w.StartsWith(quest + BitsMark, StringComparison.OrdinalIgnoreCase));

            var tested = action.Amount ?? 0;
            var prefix = quest + BitsMark;

            return writes.Any(w => w.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && int.TryParse(w.AsSpan(prefix.Length), out var set) && (set & tested) == tested);
        }

        private const string BitsMark = "#bits#";

        private static string HintFor(EmoteType type, PropertiesEmoteAction action)
        {
            switch (type)
            {
                case EmoteType.InqSkillTrained:
                case EmoteType.InqSkillSpecialized:
                    return "by trained skill";
                case EmoteType.InqSkillStat:
                case EmoteType.InqRawSkillStat:
                    return "by skill";
                case EmoteType.InqIntStat when action.Stat == (int)ACE.Entity.Enum.Properties.PropertyInt.Level:
                    return "by level";
                default:
                    return null;
            }
        }

        /// <summary>The quests a write in this category's selectable sets (or any set below them) stamps, comment-stripped.</summary>
        private IReadOnlySet<string> StampsInCategory(EmoteCategory category, string questKey)
        {
            var all = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var set in index.Select(category, questKey, null).Sets)
                all.UnionWith(StampsOf(set, new HashSet<PropertiesEmote>(ReferenceEqualityComparer.Instance)));

            return all;
        }

        private IReadOnlySet<string> StampsOf(PropertiesEmote set, HashSet<PropertiesEmote> seen)
        {
            if (stampsBySet.TryGetValue(set, out var known))
                return known;

            var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (!seen.Add(set))
                return result;

            foreach (var action in index.ActionsOf(set))
            {
                var type = (EmoteType)action.Type;

                if (QuestStatusEvaluator.IsStampProvidingWrite(type) && !string.IsNullOrEmpty(action.Message))
                    result.Add(QuestManager.GetQuestName(action.Message));
                else if ((type == EmoteType.SetQuestBitsOn || type == EmoteType.SetMyQuestBitsOn) && !string.IsNullOrEmpty(action.Message))
                    result.Add(QuestManager.GetQuestName(action.Message) + BitsMark + (action.Amount ?? 0));

                foreach (var target in QuestStatusEvaluator.BranchTargets(type))
                    foreach (var next in index.Select(target, action.Message, null).Sets)
                        result.UnionWith(StampsOf(next, seen));
            }

            // Only a result that did not meet a cycle is final; one that did is cheap to recompute.
            if (seen.Count == 1)
                stampsBySet[set] = result;

            return result;
        }

        /// <summary>Whether the set itself hands out an award (a refund of the handed-in item is not one).</summary>
        private bool PaysAward(ImmutableArray<PropertiesEmoteAction> actions, Ctx ctx)
        {
            foreach (var action in actions)
            {
                var type = (EmoteType)action.Type;

                if (type == EmoteType.TakeItems)
                {
                    if (action.WeenieClassId is uint taken && taken != 0)
                        ctx = ctx with { Taken = (ctx.Taken ?? ImmutableSortedSet<uint>.Empty).Add(taken) };

                    continue;
                }

                if (QuestStatusEvaluator.IsAward(type) && Award(action, ctx) != null)
                    return true;
            }

            return false;
        }

        private bool IsAnchorWrite(PropertiesEmoteAction action)
        {
            var type = (EmoteType)action.Type;

            if (!QuestStatusEvaluator.IsStampProvidingWrite(type) || string.IsNullOrEmpty(action.Message))
                return false;

            // The live no-ops: SetQuestCompletions needs an Amount; IncrementQuest loops Amount times.
            if (type == EmoteType.SetQuestCompletions && action.Amount == null)
                return false;

            if (type == EmoteType.IncrementQuest && (action.Amount ?? 1) <= 0)
                return false;

            return anchors.Contains(QuestManager.GetQuestName(action.Message));
        }

        /// <summary>The award an action hands out, or null when it hands out nothing (a no-op amount, a refund).</summary>
        private RewardItem Award(PropertiesEmoteAction action, Ctx ctx)
        {
            var type = (EmoteType)action.Type;

            switch (type)
            {
                case EmoteType.AwardXP:
                case EmoteType.AwardNoShareXP:
                {
                    var amount = action.Amount64 ?? action.Amount ?? 0;
                    return amount > 0 ? new RewardItem($"{Number(amount)} XP", false, null, Cat.Xp) : null;
                }

                case EmoteType.AwardLevelProportionalXP:
                    return LevelXp("a level's XP", action.Percent, action.Min64 ?? action.Min, action.Max64 ?? action.Max);

                case EmoteType.AwardDecayingLevelXP:
                    return new RewardItem("level-scaled XP", false, null, Cat.Xp);

                case EmoteType.AwardLevelProportionalSkillXP:
                    return new RewardItem("skill XP", false, null, Cat.Skill);

                case EmoteType.AwardSkillXP:
                    return action.Amount is > 0 and var xp ? new RewardItem($"{Number(xp)} {SkillName(action.Stat)} XP", false, null, Cat.Skill) : null;

                case EmoteType.AwardSkillPoints:
                    return action.Amount is > 0 and var pts ? new RewardItem($"{Number(pts)} {SkillName(action.Stat)} skill {(pts == 1 ? "point" : "points")}", false, null, Cat.Skill) : null;

                case EmoteType.AwardLuminance:
                {
                    var amount = action.Amount64 ?? action.HeroXP64 ?? 0;
                    return amount > 0 ? new RewardItem($"{Number(amount)} luminance", false, null, Cat.Luminance) : null;
                }

                case EmoteType.AwardTrainingCredits:
                    return action.Amount is > 0 and var credits ? new RewardItem(credits == 1 ? "1 skill credit" : $"{Number(credits)} skill credits", false, null, Cat.Skill) : null;

                case EmoteType.CreateTreasure:
                    return new RewardItem("random loot", true, null, Cat.RandomLoot);

                case EmoteType.GiveFiber:
                    return new RewardItem("a Fiber", false, null, Cat.OtherItem);

                case EmoteType.AddCharacterTitle:
                    return action.Amount is > 0 and var title ? new RewardItem($"the title {TitleName(title)}", false, null, Cat.Title) : null;

                case EmoteType.Give:
                {
                    if (action.WeenieClassId is not uint wcid || wcid == 0 || ctx.IsRefund(wcid))
                        return null;

                    var item = Item(wcid);

                    if (item == null)
                    {
                        partial = true;
                        return new RewardItem("an item");
                    }

                    if (item.IsLootGenerator)
                        return new RewardItem("random loot", true, null, Cat.RandomLoot);

                    var stack = action.StackSize ?? 1;
                    return new RewardItem(stack > 1 ? $"{stack}x {item.Name}" : item.Name, false, wcid, QuestRewardClassifier.Classify(item));
                }

                default:
                    return null;
            }
        }

        /// <summary>The category masks of the non-item awards, as the raw u32 <see cref="RewardItem.Categories"/> carries.</summary>
        private static class Cat
        {
            public const uint Xp = (uint)QuestRewardCategory.Xp;
            public const uint Luminance = (uint)QuestRewardCategory.Luminance;
            public const uint Skill = (uint)QuestRewardCategory.Skill;
            public const uint Title = (uint)QuestRewardCategory.Title;
            public const uint RandomLoot = (uint)QuestRewardCategory.RandomLoot;
            public const uint OtherItem = (uint)QuestRewardCategory.OtherItem;
        }

        private QuestRewardItem Item(uint wcid)
        {
            if (!items.TryGetValue(wcid, out var item))
            {
                item = world.GetItem(wcid);

                if (item != null && string.IsNullOrWhiteSpace(item.Name))
                    item = null;

                items[wcid] = item;
            }

            return item;
        }

        private static RewardItem LevelXp(string what, double? percent, long? min, long? max)
        {
            var text = $"{Percent(percent ?? 0)} of {what}";

            // A minimum of a few points is a guard value, not a reward worth saying.
            var showMin = min is >= 1000;

            if (max is > 0)
                text += showMin ? $" (min {Compact(min.Value)}, max {Compact(max.Value)})" : $" (max {Compact(max.Value)})";
            else if (showMin)
                text += $" (min {Compact(min.Value)})";

            return new RewardItem(text, false, null, Cat.Xp);
        }

        /// <summary>"20%" from the fraction 0.2.</summary>
        public static string Percent(double fraction) => (fraction * 100).ToString("0.##", CultureInfo.InvariantCulture) + "%";

        /// <summary>"30,000,000".</summary>
        public static string Number(long n) => n.ToString("N0", CultureInfo.InvariantCulture);

        /// <summary>"13.8M", "250K", "2B": one decimal, a trailing ".0" dropped.</summary>
        public static string Compact(long n)
        {
            string Scaled(double v, string unit) => Math.Round(v, 1, MidpointRounding.AwayFromZero).ToString("0.#", CultureInfo.InvariantCulture) + unit;

            if (n >= 1_000_000_000)
                return Scaled(n / 1e9, "B");
            if (n >= 1_000_000)
                return Scaled(n / 1e6, "M");
            if (n >= 1_000)
                return Scaled(n / 1e3, "K");

            return n.ToString(CultureInfo.InvariantCulture);
        }

        private static string SkillName(int? stat)
            => stat is int s && Enum.IsDefined(typeof(Skill), s) ? ((Skill)s).ToSentence() : "skill";

        private static string TitleName(int title)
        {
            if (!Enum.IsDefined(typeof(CharacterTitle), (uint)title))
                return "a new title";

            // The enum member is the title squashed together ("SlayerofRheaga"); the joiners below read back as words.
            var name = System.Text.RegularExpressions.Regex.Replace(((CharacterTitle)(uint)title).ToString(), "(?<=[a-z])(of|for|the|to)(?=[A-Z])", " $1 ");
            var sb = new System.Text.StringBuilder();

            for (var i = 0; i < name.Length; i++)
            {
                if (i > 0 && char.IsUpper(name[i]) && !char.IsUpper(name[i - 1]) && name[i - 1] != ' ')
                    sb.Append(' ');

                sb.Append(name[i]);
            }

            return sb.ToString();
        }
    }
}
