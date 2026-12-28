using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

using ACE.Server.Managers;
using ACE.Server.QuestTracker;
using ACE.Server.WebQuestStatus;

namespace ACE.Server.QuestStatus
{
    /// <summary>
    /// Turns a guide into the reward block of the v2 quest tail (Docs/WebClient/quest-tracker-v2.md): the anchor stamps, the NPCs that
    /// write them, the dry-run <see cref="QuestRewardWalker"/>, then at most 4 lines of at most 64 bytes. Pure over an
    /// <see cref="IQuestRewardWorld"/>; no player, no database of its own.
    ///
    /// Never a guess: a guide with no anchor, no NPC that writes it, or no award on any path is <see cref="QuestRewardStatus.Unknown"/>
    /// (the client says "Reward not listed"), never "no reward".
    /// </summary>
    public static class QuestRewardSummary
    {
        /// <summary>An anchor's writers are looked up in the reverse index only when there are this few of them; more means a shared stamp.</summary>
        public const int MaxReverseIndexWcids = 3;

        /// <summary>
        /// The stamps whose write completes the quest: the stamp leaves of the guide's complete condition (for allSteps, of the last
        /// required step's condition), else the cooldown stamp. Empty when the guide has neither (a manual finish).
        /// </summary>
        public static IReadOnlySet<string> Anchors(QuestGuide guide) => AnchorsOf(guide, out _);

        /// <summary>As <see cref="Anchors"/>, also saying whether the anchor is only the cooldown stamp fallback (the guide's own completion names no stamp).</summary>
        private static HashSet<string> AnchorsOf(QuestGuide guide, out bool fromCooldown)
        {
            fromCooldown = false;
            var anchors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (guide.Complete is AllStepsCondition)
            {
                for (var i = guide.Steps.Count - 1; i >= 0; i--)
                {
                    if (guide.Steps[i].Optional)
                        continue;

                    Leaves(guide.Steps[i].Done, anchors);
                    break;
                }
            }
            else
            {
                Leaves(guide.Complete, anchors);
            }

            if (anchors.Count == 0 && QuestTrackerEvaluator.CooldownStamp(guide) is { } cooldown)
            {
                anchors.Add(cooldown);
                fromCooldown = true;
            }

            return anchors;
        }

        private static void Leaves(QuestCondition c, HashSet<string> into)
        {
            switch (c)
            {
                case StampCondition s:
                    into.Add(QuestManager.GetQuestName(s.Stamp));
                    break;
                case StampCountCondition sc:
                    into.Add(QuestManager.GetQuestName(sc.Stamp));
                    break;
                case AllOfCondition a:
                    foreach (var child in a.Children)
                        Leaves(child, into);
                    break;
                case AnyOfCondition o:
                    foreach (var child in o.Children)
                        Leaves(child, into);
                    break;
            }
        }

        /// <summary>A hand-in or talk step that ends the quest: what the player hands over and to whom, when the quest has no stamp to anchor on.</summary>
        public sealed record HandInRoots(IReadOnlyList<uint> Items, IReadOnlyList<uint> Npcs, bool Talk);

        /// <summary>
        /// The reward roots of a guide that completes on a hand-in or talk step with no stamp leaf: the last required step's hand-in leaves
        /// (item wcids and NPC wcids) or talk leaves (NPC wcids). Null when the guide is not of that shape, or when the step names no item
        /// (hand-in) or no NPC: nothing is guessed.
        /// </summary>
        public static HandInRoots RootsOf(QuestGuide guide)
        {
            if (guide.Complete is not AllStepsCondition)
                return null;

            QuestCondition last = null;

            for (var i = guide.Steps.Count - 1; i >= 0; i--)
            {
                if (guide.Steps[i].Optional)
                    continue;

                last = guide.Steps[i].Done;
                break;
            }

            var items = new SortedSet<uint>();
            var npcs = new SortedSet<uint>();
            var talk = false;
            HandLeaves(last, items, npcs, ref talk);

            if (npcs.Count == 0 || (!talk && items.Count == 0))
                return null;

            return new HandInRoots(items.ToList(), npcs.ToList(), talk);
        }

        private static void HandLeaves(QuestCondition c, SortedSet<uint> items, SortedSet<uint> npcs, ref bool talk)
        {
            switch (c)
            {
                case HandInCondition h:
                    foreach (var w in h.Wcids.Where(w => w > 0))
                        items.Add((uint)w);
                    foreach (var n in h.Npcs.Where(n => n > 0))
                        npcs.Add((uint)n);
                    break;
                case TalkCondition t:
                    talk = true;
                    foreach (var n in t.Npcs.Where(n => n > 0))
                        npcs.Add((uint)n);
                    break;
                case AllOfCondition a:
                    foreach (var child in a.Children)
                        HandLeaves(child, items, npcs, ref talk);
                    break;
                case AnyOfCondition o:
                    foreach (var child in o.Children)
                        HandLeaves(child, items, npcs, ref talk);
                    break;
            }
        }

        /// <summary>The item wcids a guide names: what its hasItem conditions read and what its hand-in steps hand over.</summary>
        public static IReadOnlySet<uint> ItemsOf(QuestGuide guide)
        {
            var items = new HashSet<uint>(guide.ReferencedItemWcids.Where(w => w > 0).Select(w => (uint)w));

            void Visit(QuestCondition c)
            {
                switch (c)
                {
                    case HandInCondition h:
                        foreach (var w in h.Wcids.Where(w => w > 0))
                            items.Add((uint)w);
                        break;
                    case AllOfCondition a:
                        foreach (var child in a.Children)
                            Visit(child);
                        break;
                    case AnyOfCondition o:
                        foreach (var child in o.Children)
                            Visit(child);
                        break;
                }
            }

            foreach (var step in guide.Steps)
                Visit(step.Done);

            return items;
        }

        /// <summary>The wcids that may pay out: the giver, step NPCs, hand-in and talk NPCs and by-wcid pins (kill targets pay on death, which the walk never reads).</summary>
        public static IReadOnlyList<uint> Candidates(QuestGuide guide)
        {
            var kills = new HashSet<int>(guide.KillSteps.Keys);

            return guide.ParticipantWcids().Where(w => w > 0 && !kills.Contains(w)).OrderBy(w => w).Select(w => (uint)w).ToList();
        }

        /// <summary>
        /// The block of one guide as the tracker sends it and the review tool prints it: derived from the emotes, then shaped by the guide's
        /// curated <c>rewards</c> block. "replace" skips derivation altogether (the lines and mask are the whole answer, so no world is
        /// read and <paramref name="walked"/> is null); "add" ORs its categories into whatever derivation gave, including an Unknown or
        /// partial result, and leaves the lines alone. A derivation that THROWS propagates (the service then answers Unknown until retried).
        /// </summary>
        public static QuestRewardBlock ForGuide(QuestGuide guide, IQuestRewardWorld world, Func<IReadOnlyDictionary<string, IReadOnlyList<uint>>> reverse, out RewardForm walked)
        {
            var curated = guide.Rewards;

            if (curated != null && curated.Mode == QuestGuideRewards.Replace)
            {
                walked = null;
                return new QuestRewardBlock(QuestRewardStatus.Derived, 0, curated.Lines.ToList(), curated.Mask);
            }

            var derived = Derive(guide, world, reverse, out walked);

            if (curated != null && curated.Mode == QuestGuideRewards.Add)
                return derived with { Categories = derived.Categories | curated.Mask };

            return derived;
        }

        /// <summary>Derives the reward block for one guide. Never throws for content problems; a missing weenie is just not a candidate.</summary>
        /// <param name="reverse">Supplies the reverse index (stamp to writer wcids) for the fallback, built only when asked; null disables the fallback.</param>
        public static QuestRewardBlock Derive(QuestGuide guide, IQuestRewardWorld world, Func<IReadOnlyDictionary<string, IReadOnlyList<uint>>> reverse)
            => Derive(guide, world, reverse, out _);

        /// <summary>As <see cref="Derive(QuestGuide, IQuestRewardWorld, Func{IReadOnlyDictionary{string, IReadOnlyList{uint}}})"/>, also returning the walked form (null for Unknown) for the report tool's tree view.</summary>
        public static QuestRewardBlock Derive(QuestGuide guide, IQuestRewardWorld world, Func<IReadOnlyDictionary<string, IReadOnlyList<uint>>> reverse, out RewardForm walked)
        {
            walked = null;
            var anchors = AnchorsOf(guide, out var anchorIsCooldown);

            if (anchors.Count == 0)
                return DeriveFromHandIn(guide, world, out walked);

            var writers = new List<(QuestStatusIndex Index, bool AllowGive)>();
            var seen = new HashSet<uint>();

            foreach (var wcid in Candidates(guide))
                TryAddWriter(world, wcid, anchors, writers, seen);

            if (writers.Count == 0 && reverse != null)
            {
                var byStamp = reverse() ?? throw new InvalidOperationException("The reverse index of stamp writers is unavailable.");
                var found = anchors.SelectMany(a => byStamp.TryGetValue(a, out var w) ? w : Array.Empty<uint>()).Distinct().OrderBy(w => w).ToList();

                if (found.Count > 0 && found.Count <= MaxReverseIndexWcids)
                {
                    foreach (var wcid in found)
                        TryAddWriter(world, wcid, anchors, writers, seen);
                }
            }

            // The anchor was only the cooldown stamp (an item pickup nobody writes in an emote, say), not a stamp the guide's completion names:
            // the completing hand-in or talk step still pays, so the reward is read from it rather than given up on.
            if (writers.Count == 0)
                return anchorIsCooldown ? DeriveFromHandIn(guide, world, out walked) : QuestRewardBlock.Unknown;

            var options = new List<RewardOption>();
            var partial = false;

            var guideItems = ItemsOf(guide);

            foreach (var (index, allowGive) in writers)
            {
                var result = new QuestRewardWalker(index, anchors, world).Walk(allowGive, guideItems);
                partial |= result.Partial;

                // The NPC pays by the item handed in, the guide names none of them, and they pay differently: nothing says which is this guide's.
                if (result.Ambiguous)
                    return QuestRewardBlock.Unknown;

                if (result.Form != null)
                    options.Add(new RewardOption(null, 1, result.Form));
            }

            walked = RewardForm.Choice(RewardGroupKind.Varies, null, options);
            return Build(walked, partial);
        }

        /// <summary>
        /// No stamp completes the quest, but its last step is a hand-in or talk step: the NPC that takes the item (or is talked to) is the
        /// turn-in NPC, so its Give sets for the item (its Use sets for a talk) are the reward root.
        /// </summary>
        private static QuestRewardBlock DeriveFromHandIn(QuestGuide guide, IQuestRewardWorld world, out RewardForm walked)
        {
            walked = null;
            var roots = RootsOf(guide);

            if (roots == null)
                return QuestRewardBlock.Unknown;

            var options = new List<RewardOption>();
            var partial = false;
            var none = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var wcid in roots.Npcs)
            {
                var npc = world.GetNpc(wcid);

                if (npc?.Emotes == null || npc.Emotes.Count == 0)
                    continue;

                var result = new QuestRewardWalker(QuestStatusIndex.For(npc.Emotes), none, world, awardMode: true).WalkAwards(roots.Items, roots.Talk);
                partial |= result.Partial;

                if (result.Form != null)
                    options.Add(new RewardOption(null, 1, result.Form));
            }

            walked = RewardForm.Choice(RewardGroupKind.Varies, null, options);
            return Build(walked, partial);
        }

        private static void TryAddWriter(IQuestRewardWorld world, uint wcid, IReadOnlySet<string> anchors, List<(QuestStatusIndex, bool)> writers, HashSet<uint> seen)
        {
            if (!seen.Add(wcid))
                return;

            var npc = world.GetNpc(wcid);

            if (npc?.Emotes == null || npc.Emotes.Count == 0)
                return;

            var index = QuestStatusIndex.For(npc.Emotes);

            if (QuestRewardWalker.WritesAnchor(index, anchors))
                writers.Add((index, npc.AllowGive));
        }

        /// <summary>The wire block for a walked form: Unknown when it holds no award at all.</summary>
        public static QuestRewardBlock Build(RewardForm form, bool partial)
        {
            if (form == null || form.IsEmpty)
                return QuestRewardBlock.Unknown;

            var flags = (QuestRewardFlags)0;

            if (form.HasRandomLoot() || AnyGroup(form, g => g.Kind == RewardGroupKind.Random))
                flags |= QuestRewardFlags.Random;

            if (AnyGroup(form, g => g.Kind == RewardGroupKind.Varies))
                flags |= QuestRewardFlags.Varies;

            if (partial)
                flags |= QuestRewardFlags.Partial;

            return new QuestRewardBlock(QuestRewardStatus.Derived, flags, Lines(form), form.AllCategories());
        }

        private static bool AnyGroup(RewardForm form, Func<RewardGroup, bool> test)
            => form.Groups.Any(g => test(g) || g.Options.Any(o => AnyGroup(o.Form, test)));

        /// <summary>One group's lines: the compact form (one line), and the one-line-per-option form that replaces it when the compact line cannot name every option and lines are free.</summary>
        private sealed record Slot(List<string> Compact, List<string> Expanded);

        /// <summary>
        /// The summary lines: the awards every path gives first, then one line per group of alternatives ("One of 4 (random): ...") or, for
        /// a first-time / repeat split, one line per side. At most <see cref="QuestRewardBlock.MaxLines"/> lines of at most
        /// <see cref="QuestRewardBlock.MaxLineBytes"/> bytes. A group whose one line cannot name every option gets a line per option
        /// when the lines are free; otherwise what does not fit becomes "+N more". Nothing is left out without saying so.
        /// </summary>
        public static IReadOnlyList<string> Lines(RewardForm form)
        {
            var slots = new List<Slot>();
            var once = new List<(string Label, RewardOption Option)>();

            foreach (var g in form.Groups)
            {
                if (!g.Labelled)
                {
                    slots.Add(GroupSlot(g));
                    continue;
                }

                // A side that hands out nothing is left unsaid: "Repeat: nothing" would claim more than the emotes show.
                var sides = g.Options.Where(o => !o.Form.IsEmpty).OrderBy(o => o.Label == "First time" ? 0 : 1).ToList();

                if (sides.Count >= 2)
                {
                    foreach (var o in sides)
                        slots.Add(new Slot(new List<string> { OptionLine($"{o.Label ?? "Otherwise"}: ", o, 1) }, null));
                }
                else if (sides.Count == 1)
                {
                    once.Add((sides[0].Label ?? "Otherwise", sides[0]));
                }
            }

            slots.AddRange(OnceSlots(once));

            var itemBudget = form.Items.Count == 0 ? 0 : Math.Max(1, QuestRewardBlock.MaxLines - slots.Count);
            var itemTexts = CountedItems(form.Items);

            // Tier payouts paid once as the player reaches them: what the quest itself pays is the last of them, not an unconditional base.
            if (itemTexts.Count > 0 && once.Count(x => x.Label == "First time") > 1)
                itemTexts[0] = "On completion: " + itemTexts[0];

            var lines = PackItems(itemTexts, itemBudget);
            var used = lines.Count + slots.Sum(sl => sl.Compact.Count);
            var chosen = new List<List<string>>();

            foreach (var slot in slots)
            {
                if (slot.Expanded != null && used - slot.Compact.Count + slot.Expanded.Count <= QuestRewardBlock.MaxLines)
                {
                    used += slot.Expanded.Count - slot.Compact.Count;
                    chosen.Add(slot.Expanded);
                }
                else
                {
                    chosen.Add(slot.Compact);
                }
            }

            foreach (var c in chosen)
                lines.AddRange(c);

            if (lines.Count > QuestRewardBlock.MaxLines)
            {
                var kept = lines.Take(QuestRewardBlock.MaxLines - 1).ToList();
                kept.Add($"+{lines.Count - kept.Count} more");
                return kept;
            }

            return lines;
        }

        /// <summary>
        /// The groups of which only one side pays, the paying side being the first time (or the repeat). One is "First time only: X". Several
        /// of the first-time kind are tier payouts (each claimed once, as the player reaches it) and read as one line, never as several
        /// "First time" lines.
        /// </summary>
        private static IEnumerable<Slot> OnceSlots(List<(string Label, RewardOption Option)> once)
        {
            var first = once.Where(x => x.Label == "First time").ToList();

            if (first.Count == 1)
                yield return new Slot(new List<string> { OptionLine("Once: ", first[0].Option, 1) }, null);
            else if (first.Count > 1)
                yield return new Slot(new List<string> { FitTiers("Each paid once: ", first.Select(x => OptionText(x.Option)).ToList()) }, null);

            foreach (var x in once.Where(x => x.Label != "First time"))
                yield return new Slot(new List<string> { OptionLine("Repeat only: ", x.Option, 1) }, null);
        }

        private const string XpMarker = "#xp#";

        private static readonly System.Text.RegularExpressions.Regex PlainXp = new(@"^([\d,]+) XP$");

        /// <summary>The names as they fit; when that drops some, the same names with each XP figure shortened ("120M XP") if more of them fit.</summary>
        private static string FitTiers(string prefix, IReadOnlyList<string> names)
        {
            var (line, shown) = FitCount(prefix, names);

            if (shown == names.Count)
                return line;

            var shortened = names.Select(n => System.Text.RegularExpressions.Regex.Replace(n, @"\b(\d{1,3}(?:,\d{3})+) XP\b",
                m => QuestRewardWalker.Compact(long.Parse(m.Groups[1].Value.Replace(",", ""))) + " XP")).ToList();
            var (shortLine, shortShown) = FitCount(prefix, shortened);

            return shortShown > shown ? shortLine : line;
        }

        private static readonly System.Text.RegularExpressions.Regex Counted = new(@"^(\d+)x (.+)$");

        /// <summary>
        /// The award texts with a repeated item folded into one ("Sturdy Iron Key" twice is "2x Sturdy Iron Key"), in first-seen order, and
        /// the plain XP figures of one path added into one ("5,000,000 XP" and "10,000,000 XP" are "15,000,000 XP": both are paid).
        /// </summary>
        private static List<string> CountedItems(IReadOnlyList<RewardItem> items)
        {
            var order = new List<string>();
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            var folded = new HashSet<string>(StringComparer.Ordinal);
            long xp = 0;
            var xpSlot = -1;

            foreach (var item in items)
            {
                var xpMatch = PlainXp.Match(item.Text);

                if (xpMatch.Success && long.TryParse(xpMatch.Groups[1].Value.Replace(",", ""), out var amount))
                {
                    if (xpSlot < 0)
                    {
                        xpSlot = order.Count;
                        order.Add(XpMarker);
                        folded.Add(XpMarker);
                    }

                    xp += amount;
                    continue;
                }

                var m = Counted.Match(item.Text);
                var name = m.Success ? m.Groups[2].Value : item.Text;
                var n = m.Success ? int.Parse(m.Groups[1].Value) : 1;

                // An award with a figure of its own ("30,000,000 XP") is not an item to count.
                if (!m.Success && (item.Text.Contains("XP") || item.Text.Contains("luminance") || item.Text.Contains("%") || item.Text.StartsWith("the title ", StringComparison.Ordinal)))
                {
                    order.Add(item.Text);
                    folded.Add(item.Text);
                    continue;
                }

                if (!counts.ContainsKey(name))
                    order.Add(name);

                counts[name] = counts.TryGetValue(name, out var c) ? c + n : n;
            }

            return order.Select(t => t == XpMarker ? $"{QuestRewardWalker.Number(xp)} XP" : counts.TryGetValue(t, out var n) && !folded.Contains(t) ? (n > 1 ? $"{n}x {t}" : t) : t).ToList();
        }

        /// <summary>The options of a group as (text, weight, how many options read the same). Options with equal text but different rewards (four rings of one name) stay counted.</summary>
        private static List<(string Text, double Weight, int Count)> Entries(RewardGroup g)
        {
            var list = new List<(string Text, double Weight, int Count)>();

            foreach (var o in g.Options)
            {
                var text = OptionText(o);
                var at = list.FindIndex(x => x.Text == text);

                if (at >= 0)
                    list[at] = (text, list[at].Weight + o.Weight, list[at].Count + 1);
                else
                    list.Add((text, o.Weight, 1));
            }

            return list;
        }

        /// <summary>The entries' names for a line: "(N versions)" where several options read the same, then the odds when a random group's are unequal.</summary>
        private static List<string> EntryNames(RewardGroup g, List<(string Text, double Weight, int Count)> entries)
        {
            var names = entries.Select(e => e.Count > 1 ? $"{e.Text} ({e.Count} versions)" : e.Text).ToList();

            // Unequal odds are part of the answer: say them.
            if (g.Kind == RewardGroupKind.Random && entries.Count > 1)
            {
                var total = entries.Sum(e => e.Weight);
                var even = entries.Max(e => e.Weight) - entries.Min(e => e.Weight) < 1e-6;

                if (total > 0 && !even)
                {
                    for (var i = 0; i < names.Count; i++)
                        names[i] += Odds(entries[i].Weight, total);
                }
            }

            return names;
        }

        private static string Odds(double weight, double total)
        {
            var pct = weight / total * 100;
            return pct < 1 ? " <1%" : $" {Math.Round(pct, MidpointRounding.AwayFromZero):0}%";
        }

        private static Slot GroupSlot(RewardGroup g)
        {
            var entries = Entries(g);

            // Every option reads the same: they are variants of one reward, and only which variant is not said.
            if (entries.Count == 1)
                return new Slot(new List<string> { Cut($"{entries[0].Text} (one of {entries[0].Count} versions)") }, null);

            var kind = g.Kind == RewardGroupKind.Random ? "random" : g.Hint;
            var prefix = kind == null ? $"One of {entries.Count}: " : $"One of {entries.Count} ({kind}): ";
            var names = EntryNames(g, entries);
            var (line, shown) = FitCount(prefix, names);

            if (shown == names.Count)
                return new Slot(new List<string> { line }, null);

            // The line cannot name every option. When the options are more than a lone item each (an XP figure beside the item, a nested
            // choice), a name list would leave out what tells them apart: one line per option, when the budget has the room.
            if (g.Options.All(o => OptionParts(o, 2).Count == 1))
                return new Slot(new List<string> { line }, null);

            var total = entries.Sum(e => e.Weight);
            var even = entries.Max(e => e.Weight) - entries.Min(e => e.Weight) < 1e-6;
            var expanded = new List<string>();

            for (var i = 0; i < entries.Count; i++)
            {
                string lead;

                if (g.Kind == RewardGroupKind.Random)
                    lead = $"{Math.Round((even || total <= 0 ? 1.0 / entries.Count : entries[i].Weight / total) * 100, MidpointRounding.AwayFromZero):0}%: ";
                else if (entries.Count == 2)
                    lead = i == 0 ? "Either: " : "Or: ";
                else
                    lead = $"{i + 1}) ";

                var option = g.Options.First(o => OptionText(o) == entries[i].Text);
                expanded.Add(OptionLine(lead, option, entries[i].Count));
            }

            return new Slot(new List<string> { line }, expanded);
        }

        /// <summary>One option on its own line: its awards separated by commas, the nested choices as long as the line allows; what is dropped ends as "+N more".</summary>
        private static string OptionLine(string lead, RewardOption o, int versions)
        {
            var suffix = versions > 1 ? $" ({versions} versions)" : "";
            string line = null;

            foreach (var take in new[] { int.MaxValue, 3, 2, 1, 0 })
            {
                var parts = OptionParts(o, take);
                var (candidate, shown) = FitCount(lead, parts);
                line = candidate;

                if (shown == parts.Count && Encoding.UTF8.GetByteCount(candidate + suffix) <= QuestRewardBlock.MaxLineBytes)
                    return candidate + suffix;
            }

            return Cut(line);
        }

        /// <summary>The awards and nested choices of one option as separate parts; "nothing" when it hands out nothing.</summary>
        private static List<string> OptionParts(RewardOption o, int take)
        {
            var parts = CountedItems(o.Form.Items);

            foreach (var g in o.Form.Groups)
                parts.Add(NestedText(g, take));

            if (parts.Count == 0)
                parts.Add("nothing");

            return parts;
        }

        /// <summary>What one option hands out: its awards joined with " + ", then any nested group as "random: A/B/+2"; "nothing" when it hands out nothing.</summary>
        private static string OptionText(RewardOption o) => string.Join(" + ", OptionParts(o, 2));

        /// <summary>A group nested in an option: "random: A 40%/B 40%/+1", "one of A/B", or both sides of a first-time / repeat split.</summary>
        private static string NestedText(RewardGroup g, int take)
        {
            if (g.Labelled)
            {
                var sides = g.Options.Where(x => !x.Form.IsEmpty).OrderBy(x => x.Label == "First time" ? 0 : 1).ToList();

                return sides.Count == 1
                    ? $"{sides[0].Label.ToLowerInvariant()} only: {OptionText(sides[0])}"
                    : string.Join("; ", sides.Select(x => $"{x.Label.ToLowerInvariant()}: {OptionText(x)}"));
            }

            var entries = Entries(g);
            var names = EntryNames(g, entries);
            var n = Math.Min(take, names.Count);

            if (entries.Count == 1)
                return $"{entries[0].Text} (one of {entries[0].Count} versions)";

            // No room to name any: say how many there are.
            if (take == 0)
                return g.Kind == RewardGroupKind.Random ? $"one of {entries.Count} random items" : $"one of {entries.Count}";

            // Alternatives that are all titles read "one of the titles A/B", not "the title A/the title B".
            if (names.All(x => x.StartsWith("the title ", StringComparison.Ordinal)))
                return (g.Kind == RewardGroupKind.Random ? "random: " : "one of ") + "the titles " + string.Join("/", names.Take(n).Select(x => x.Substring("the title ".Length))) + (names.Count > n ? $"/+{names.Count - n}" : "");

            return (g.Kind == RewardGroupKind.Random ? "random: " : "one of ") + string.Join("/", names.Take(n)) + (names.Count > n ? $"/+{names.Count - n}" : "");
        }

        /// <summary>prefix + names, as many names as fit in the line budget, the rest as ", +N more".</summary>
        private static string Fit(string prefix, IReadOnlyList<string> names) => FitCount(prefix, names).Line;

        private static (string Line, int Shown) FitCount(string prefix, IReadOnlyList<string> names)
        {
            for (var shown = names.Count; shown >= 1; shown--)
            {
                var line = prefix + string.Join(", ", names.Take(shown)) + (shown < names.Count ? $", +{names.Count - shown} more" : "");

                if (Encoding.UTF8.GetByteCount(line) <= QuestRewardBlock.MaxLineBytes)
                    return (line, shown);
            }

            return (Cut(prefix + (names.Count > 0 ? names[0] : "")), 0);
        }

        /// <summary>The awards packed greedily into at most <paramref name="maxLines"/> lines; what does not fit ends the last line as ", +N more".</summary>
        private static List<string> PackItems(IReadOnlyList<string> texts, int maxLines)
        {
            var lines = new List<string>();

            if (texts.Count == 0 || maxLines <= 0)
                return lines;

            var i = 0;

            while (i < texts.Count)
            {
                var last = lines.Count == maxLines - 1;

                if (last)
                {
                    lines.Add(Fit("", texts.Skip(i).ToList()));
                    break;
                }

                var line = texts[i++];

                while (i < texts.Count && Encoding.UTF8.GetByteCount(line + ", " + texts[i]) <= QuestRewardBlock.MaxLineBytes)
                    line += ", " + texts[i++];

                lines.Add(Cut(line));
            }

            return lines;
        }

        /// <summary>The line cut to the byte budget on a character boundary.</summary>
        private static string Cut(string line) => Encoding.UTF8.GetString(QuestStatusWire.TruncateUtf8(line, QuestRewardBlock.MaxLineBytes));
    }
}
