using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ACE.Server.QuestStatus
{
    /// <summary>One award as the summary will name it ("30,000,000 XP", "Empyrean Sword of Gaerlan", "random loot").</summary>
    /// <param name="Wcid">The weenie a Give hands out. Two items with one name and different wcids are different rewards (four "Elysa's Favor" rings).</param>
    /// <param name="Categories">The <see cref="QuestRewardCategory"/> mask of the award (0 = unclassified). Part of the record's generated Equals, but NOT of <see cref="Key"/>; the normal form (merge, hoist, dedupe) compares by Key, so the mask never changes a summary line or a merge.</param>
    public sealed record RewardItem(string Text, bool IsRandomLoot = false, uint? Wcid = null, uint Categories = 0)
    {
        /// <summary>Identity of the award: its text and, for an item, which weenie it is.</summary>
        public string Key => Wcid == null ? Text : Text + "#" + Wcid.Value;
    }

    public enum RewardGroupKind
    {
        /// <summary>One sibling emote set of a probability ladder is picked at random (weights p_i - p_(i-1)).</summary>
        Random,

        /// <summary>The player's own state (a quest flag, a skill, a level) picks the branch; every branch is listed, whoever takes it.</summary>
        Varies,
    }

    /// <summary>One alternative of a <see cref="RewardGroup"/>: what the player gets on that branch.</summary>
    public sealed record RewardOption(string Label, double Weight, RewardForm Form);

    /// <summary>A set of mutually exclusive alternatives. <see cref="Hint"/> is the reading of the choice ("by trained skill"), or null.</summary>
    public sealed class RewardGroup
    {
        public RewardGroup(RewardGroupKind kind, string hint, IReadOnlyList<RewardOption> options)
        {
            Kind = kind;
            Hint = hint;
            Options = options;
            Labelled = options.Any(o => o.Label != null);

            var sb = new StringBuilder();
            sb.Append(kind == RewardGroupKind.Random ? 'R' : 'V').Append('|').Append(hint).Append('|');

            foreach (var key in options.Select(o => $"{o.Label}={o.Form.Key}").OrderBy(k => k, StringComparer.Ordinal))
                sb.Append('{').Append(key).Append('}');

            Key = sb.ToString();
        }

        public RewardGroupKind Kind { get; }
        public string Hint { get; }
        public IReadOnlyList<RewardOption> Options { get; }

        /// <summary>The options carry "First time" / "Repeat" labels and are printed one line each.</summary>
        public bool Labelled { get; }

        /// <summary>Canonical text of the whole group, independent of option order. Two groups with one key are the same reward.</summary>
        public string Key { get; }
    }

    /// <summary>
    /// What one walked emote set (or a sequence of them) hands out: awards that happen, then groups of alternatives. Immutable; built only
    /// through <see cref="Of"/>, <see cref="Seq"/> and <see cref="Choice"/>, which keep it in the one normal form the summary and the tests
    /// read: awards common to every branch of a choice are hoisted out of it, identical branches merge, and a lone group of unlabelled
    /// "varies" branches inside another is flattened into it (so an 18-deep skill chain is one group of 18, not 18 nested ones).
    /// </summary>
    public sealed class RewardForm
    {
        public static readonly RewardForm Empty = new RewardForm(Array.Empty<RewardItem>(), Array.Empty<RewardGroup>());

        private RewardForm(IReadOnlyList<RewardItem> items, IReadOnlyList<RewardGroup> groups)
        {
            Items = items;
            Groups = groups;
            Key = string.Join(",", items.Select(i => i.Key)) + "||" + string.Join(",", groups.Select(g => g.Key));
        }

        public IReadOnlyList<RewardItem> Items { get; }
        public IReadOnlyList<RewardGroup> Groups { get; }
        public string Key { get; }
        public bool IsEmpty => Items.Count == 0 && Groups.Count == 0;

        public static RewardForm Of(RewardItem item) => new RewardForm(new[] { item }, Array.Empty<RewardGroup>());

        public static RewardForm Seq(IEnumerable<RewardForm> parts)
        {
            var items = new List<RewardItem>();
            var groups = new List<RewardGroup>();

            foreach (var part in parts)
            {
                if (part == null)
                    continue;

                items.AddRange(part.Items);
                groups.AddRange(part.Groups);
            }

            return items.Count == 0 && groups.Count == 0 ? Empty : new RewardForm(items, groups);
        }

        /// <summary>The form as indented text, for the quest-rewards report's --tree view and for test failure messages.</summary>
        public string Dump(int depth = 0)
        {
            var pad = new string(' ', depth * 2);
            var sb = new StringBuilder();

            foreach (var i in Items)
                sb.Append(pad).Append("- ").AppendLine(i.Text);

            foreach (var g in Groups)
            {
                sb.Append(pad).Append(g.Kind).Append(g.Hint == null ? "" : " (" + g.Hint + ")").AppendLine(":");

                foreach (var o in g.Options)
                {
                    sb.Append(pad).Append("  * ").Append(o.Label == null ? "" : o.Label + " ").Append("w=").Append(o.Weight.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)).AppendLine();
                    sb.Append(o.Form.Dump(depth + 2));
                }
            }

            return sb.ToString();
        }

        /// <summary>The union of every award's category mask over every path and every option of every group, including options the printed lines hide behind "+N more".</summary>
        public uint AllCategories()
        {
            uint mask = 0;

            foreach (var i in Items)
                mask |= i.Categories;

            foreach (var g in Groups)
                foreach (var o in g.Options)
                    mask |= o.Form.AllCategories();

            return mask;
        }

        /// <summary>Whether any award in this form is "random loot" (the Random wire flag).</summary>
        public bool HasRandomLoot() => Items.Any(i => i.IsRandomLoot) || Groups.Any(g => g.Options.Any(o => o.Form.HasRandomLoot()));

        private static string ItemKey(RewardItem i) => "i:" + i.Key;
        private static string GroupKey(RewardGroup g) => "g:" + g.Key;

        private IEnumerable<string> PartKeys() => Items.Select(ItemKey).Concat(Groups.Select(GroupKey));

        private RewardForm Minus(Dictionary<string, int> remove)
        {
            var items = new List<RewardItem>();
            var groups = new List<RewardGroup>();
            var left = new Dictionary<string, int>(remove, StringComparer.Ordinal);

            foreach (var i in Items)
            {
                if (left.TryGetValue(ItemKey(i), out var n) && n > 0)
                    left[ItemKey(i)] = n - 1;
                else
                    items.Add(i);
            }

            foreach (var g in Groups)
            {
                if (left.TryGetValue(GroupKey(g), out var n) && n > 0)
                    left[GroupKey(g)] = n - 1;
                else
                    groups.Add(g);
            }

            return items.Count == 0 && groups.Count == 0 ? Empty : new RewardForm(items, groups);
        }

        /// <summary>
        /// The normal form of "exactly one of these branches happens". Null options (branches that never complete the quest) are dropped;
        /// null when none is left. <paramref name="options"/> in walk order; a Random choice lists the likeliest first.
        /// </summary>
        public static RewardForm Choice(RewardGroupKind kind, string hint, IEnumerable<RewardOption> options)
        {
            var list = options.Where(o => o?.Form != null).ToList();

            if (list.Count == 0)
                return null;

            list = Merge(list);

            // Every branch hands out the same thing: there is no choice to show, whatever the labels say.
            if (list.Count > 1 && list.All(o => o.Form.Key == list[0].Form.Key))
                return list[0].Form;

            if (list.Count == 1)
                return list[0].Form;

            // What every branch hands out comes out of the choice first, so branches that differ only in a split show it.
            var hoisted = Hoist(ref list);

            if (list.Count == 0)
                return hoisted;

            // Branches that are each only a first-time / repeat split are one split, with the alternatives inside each side.
            if (kind == RewardGroupKind.Varies && list.Count > 1
                && list.All(o => o.Label == null && o.Form.Items.Count == 0 && o.Form.Groups.Count == 1 && o.Form.Groups[0].Labelled))
            {
                var labels = list[0].Form.Groups[0].Options.Select(o => o.Label).ToList();

                if (list.All(o => o.Form.Groups[0].Options.Select(x => x.Label).OrderBy(l => l, StringComparer.Ordinal).SequenceEqual(labels.OrderBy(l => l, StringComparer.Ordinal))))
                {
                    var sides = labels.Select(l => new RewardOption(l, 1,
                        Choice(RewardGroupKind.Varies, hint, list.Select(o => new RewardOption(null, 1, o.Form.Groups[0].Options.First(x => x.Label == l).Form))))).ToList();

                    return Seq(new[] { hoisted, new RewardForm(Array.Empty<RewardItem>(), new[] { new RewardGroup(RewardGroupKind.Varies, null, sides) }) });
                }
            }

            // Flatten a branch that is only a lone unlabelled "varies" group into this one.
            if (kind == RewardGroupKind.Varies)
            {
                var flat = new List<RewardOption>();

                foreach (var o in list)
                {
                    if (o.Label == null && o.Form.Items.Count == 0 && o.Form.Groups.Count == 1
                        && o.Form.Groups[0].Kind == RewardGroupKind.Varies && !o.Form.Groups[0].Labelled)
                    {
                        hint ??= o.Form.Groups[0].Hint;
                        flat.AddRange(o.Form.Groups[0].Options.Select(c => c with { Label = null }));
                    }
                    else
                    {
                        flat.Add(o);
                    }
                }

                list = Merge(flat);
            }

            // Flattening can merge branches or expose a shared award.
            hoisted = Seq(new[] { hoisted, Hoist(ref list) });

            if (list.Count == 0)
                return hoisted;

            if (list.Count == 1)
                return Seq(new[] { hoisted, list[0].Form });

            // A random group lists the likeliest first; a varies group keeps walk order with "nothing" last.
            list = kind == RewardGroupKind.Random
                ? list.Select((o, idx) => (o, idx)).OrderByDescending(t => t.o.Weight).ThenBy(t => t.idx).Select(t => t.o).ToList()
                : list.Select((o, idx) => (o, idx)).OrderBy(t => t.o.Form.IsEmpty ? 1 : 0).ThenBy(t => t.idx).Select(t => t.o).ToList();

            var group = new RewardGroup(kind, hint, list);
            return Seq(new[] { hoisted, new RewardForm(Array.Empty<RewardItem>(), new[] { group }) });
        }

        /// <summary>
        /// Takes the parts every option shares out of the options (merging the options that become equal) and returns them. When that
        /// leaves a single option, or none, the list holds that one (or is empty) and the caller continues with the shared parts.
        /// </summary>
        private static RewardForm Hoist(ref List<RewardOption> list)
        {
            var common = Common(list);

            if (common.Count == 0)
                return Empty;

            var hoisted = list[0].Form.PartsMatching(common);
            var rest = Merge(list.Select(o => o with { Form = o.Form.Minus(common) }).ToList());

            // Every branch left with nothing but the shared parts: no choice remains.
            list = rest.All(o => o.Form.IsEmpty) ? new List<RewardOption>() : rest;
            return hoisted;
        }

        private RewardForm PartsMatching(Dictionary<string, int> parts)
        {
            var items = new List<RewardItem>();
            var groups = new List<RewardGroup>();
            var left = new Dictionary<string, int>(parts, StringComparer.Ordinal);

            foreach (var i in Items)
            {
                if (left.TryGetValue(ItemKey(i), out var n) && n > 0)
                {
                    left[ItemKey(i)] = n - 1;
                    items.Add(i);
                }
            }

            foreach (var g in Groups)
            {
                if (left.TryGetValue(GroupKey(g), out var n) && n > 0)
                {
                    left[GroupKey(g)] = n - 1;
                    groups.Add(g);
                }
            }

            return items.Count == 0 && groups.Count == 0 ? Empty : new RewardForm(items, groups);
        }

        /// <summary>Options with the same label and form become one (weights add), in first-seen order.</summary>
        private static List<RewardOption> Merge(List<RewardOption> options)
        {
            var result = new List<RewardOption>();
            var seen = new Dictionary<string, int>(StringComparer.Ordinal);

            foreach (var o in options)
            {
                var key = o.Label + "#" + o.Form.Key;

                if (seen.TryGetValue(key, out var at))
                    result[at] = result[at] with { Weight = result[at].Weight + o.Weight };
                else
                {
                    seen[key] = result.Count;
                    result.Add(o);
                }
            }

            return result;
        }

        /// <summary>The multiset intersection of the options' parts, by key.</summary>
        private static Dictionary<string, int> Common(List<RewardOption> options)
        {
            Dictionary<string, int> common = null;

            foreach (var o in options)
            {
                var counts = new Dictionary<string, int>(StringComparer.Ordinal);

                foreach (var k in o.Form.PartKeys())
                    counts[k] = counts.TryGetValue(k, out var n) ? n + 1 : 1;

                if (common == null)
                {
                    common = counts;
                    continue;
                }

                foreach (var k in common.Keys.ToList())
                {
                    if (!counts.TryGetValue(k, out var n))
                        common.Remove(k);
                    else
                        common[k] = Math.Min(common[k], n);
                }
            }

            return common ?? new Dictionary<string, int>();
        }
    }
}
