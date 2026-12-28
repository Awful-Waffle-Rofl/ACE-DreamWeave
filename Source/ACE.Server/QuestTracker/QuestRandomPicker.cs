using System;
using System.Collections.Generic;
using System.Linq;

namespace ACE.Server.QuestTracker
{
    /// <summary>The last few quests a session was offered by Random, so a reroll does not repeat them. Session only, never persisted.</summary>
    public sealed class QuestRerollHistory
    {
        public const int Capacity = 5;

        private readonly object gate = new();
        private readonly List<string> ids = new();

        public void Add(string questId)
        {
            lock (gate)
            {
                ids.RemoveAll(i => string.Equals(i, questId, StringComparison.OrdinalIgnoreCase));
                ids.Add(questId);

                while (ids.Count > Capacity)
                    ids.RemoveAt(0);
            }
        }

        /// <summary>The ids held, ordered oldest offer to newest (a quest offered again moves to the newest end).</summary>
        public IReadOnlyList<string> Snapshot()
        {
            lock (gate)
                return ids.ToArray();
        }
    }

    /// <summary>
    /// The random quest picker (Docs/superpowers/specs/2026-12-26-quest-random-level-fit-design.md). Pure: facts and the random draw are
    /// arguments. A guide can be offered when <see cref="QuestTrackerLog.IsEligible"/> holds (tier A or B with a level.min, level at or above
    /// the min with no max gate, complete stamp solvable and not at max solves, every requires met), it is not the current primary,
    /// it does not say <c>random: false</c>, it has a level.recommended, and a <c>group</c> guide only while the character is in a fellowship.
    /// A kill task already taken is not offered either, whoever asks.
    /// <list type="number">
    /// <item>It fits a character of level L when recommended is at most L + <see cref="LevelsAbove"/> and the top of its range
    /// (recommendedMax, else recommended) is at least 0.7 x L.</item>
    /// <item>Three steps, in order: A, the guides that fit, the exclusive ones first if any is among them; B, the guides the character has never
    /// completed (<see cref="NeverCompleted"/>) that would still pay a quest stamp (<see cref="StampWouldPay"/>); C, every guide never completed.
    /// From B and C the pool is the <see cref="HighestNewCount"/> with the highest top level and every guide level with the last of those, and
    /// exclusive guides have no priority.</item>
    /// <item>The guides of the skip list (the last offers) are left out, and the first of A, B and C that holds another guide is used. So rerolling
    /// past the few quests that fit reaches the highest new ones.</item>
    /// <item>When each of them is empty or was offered lately, the guide of the three offered longest ago is the whole pool, so they all stay in
    /// rotation and the same quest is not offered twice in a row while they hold another.</item>
    /// <item>Only when A, B and C are all empty does the lower bound drop, in steps of 0.1 (0.6 x L down to 0). The first step with a candidate is
    /// used by the same rule: the guides not offered lately, exclusive first, else the one offered longest ago.
    /// L + <see cref="LevelsAbove"/> never moves.</item>
    /// </list>
    /// A finished guide that left no trace (no stamp of its own and never tracked, or tracked again since) reads as never completed. Guides that
    /// share a cooldown stamp read as completed together once the character holds it, unless their completion needs it several times.
    /// Where an earlier step sets the cooldown stamp (123 shipped guides), a started, unfinished one reads as completed too, so B and C leave it
    /// out (A and the lower steps can still offer it): for many of them that stamp is all a finished run leaves, and offering finished quests as new is worse.
    /// The draw is weighted by <c>1 / (1 + distance)</c>, where distance is 0 inside recommended..recommendedMax and else the distance to
    /// the nearer end.
    /// </summary>
    public static class QuestRandomPicker
    {
        /// <summary>How far above the character a guide's recommended level may be. The fallback never moves it.</summary>
        public const int LevelsAbove = 10;

        /// <summary>The lower bound of the first step, in tenths of the character's level.</summary>
        public const int LowerTenths = 7;

        /// <summary>How many of the highest never completed guides the draw is over when nothing fits (more when the last ones are level).</summary>
        public const int HighestNewCount = 10;

        /// <summary>True when any guide is tied to an area, so the caller needs the player's landblock at all.</summary>
        public static bool AnyAreaBound(IReadOnlyList<QuestGuide> guides) => guides != null && guides.Any(g => g.UntrackOnLeave != null);

        /// <summary>
        /// Whether the guide suits the level with the lower bound at <paramref name="lowerTenths"/> tenths of it. Integer arithmetic, so a
        /// boundary is exact. A guide with no recommended level never fits.
        /// </summary>
        public static bool Fits(QuestGuide g, int level, int lowerTenths = LowerTenths)
        {
            if (g.Level?.Recommended is not int low)
                return false;

            var high = g.Level.RecommendedMax ?? low;
            return low <= (long)level + LevelsAbove && 10L * high >= (long)lowerTenths * level;
        }

        /// <summary>A guide with no recommended level is never a candidate; its weight is that of distance 0.</summary>
        public static double Weight(QuestGuide g, int level)
        {
            var low = g.Level?.Recommended ?? level;
            var high = g.Level?.RecommendedMax ?? low;
            var distance = level < low ? low - level : level > high ? level - high : 0;
            return 1.0 / (1 + distance);
        }

        /// <summary>The pool Pick draws from, ordered by id (OrdinalIgnoreCase), so a given draw value always lands on the same guide.</summary>
        /// <param name="skip">The last offers, oldest to newest (<see cref="QuestRerollHistory.Snapshot"/>); the order decides which one comes back first.</param>
        /// <param name="filter">An extra condition of a filtered pick; it applies before the level steps, so the fallback works on filtered guides.</param>
        /// <param name="killTasks">The catalog's kill tasks, so that one already taken (InProgress or Ready) is not offered; null: not judged.
        /// Its <see cref="KillTaskCatalog.WorldStamps"/> are what the judgement reads.</param>
        public static List<QuestGuide> Candidates(IReadOnlyList<QuestGuide> guides, IQuestTrackerFacts facts, string primaryId, IReadOnlyList<string> skip,
            ushort? landblock = null, Func<QuestGuide, bool> filter = null, KillTaskCatalog killTasks = null)
        {
            var found = new List<QuestGuide>();
            var level = facts.Level;
            IQuestTrackerFacts batch = null;

            foreach (var g in guides ?? Array.Empty<QuestGuide>())
            {
                if (primaryId != null && string.Equals(primaryId, g.Id, StringComparison.OrdinalIgnoreCase))
                    continue;

                // A guide tied to an area (untrackOnLeave) cannot be tracked from outside it: it would be dropped at the next crossing.
                if (landblock is ushort lb && QuestTrackerLeave.HasLeft(g, lb))
                    continue;

                // Lower bound 0 is the widest step: what does not fit there fits none.
                if (!g.OfferedByRandom || !Fits(g, level, 0) || (g.NeedsGroup && !facts.InFellowship))
                    continue;

                if (filter != null && !filter(g))
                    continue;

                if (!QuestTrackerLog.IsEligible(g, facts))
                    continue;

                // Judged last: only a guide that could otherwise be offered is evaluated.
                if (killTasks?.Get(g.Id) is KillTask task
                    && KillTaskEvaluator.Evaluate(task, batch ??= facts.BatchView()).State is KillTaskState.InProgress or KillTaskState.Ready)
                    continue;

                found.Add(g);
            }

            var fitting = found.Where(g => Fits(g, level)).ToList();
            var fresh = NotOffered(fitting, skip);

            if (fresh.Count > 0)
                return ById(ExclusiveFirst(fresh));

            // Nothing fits, or all that fits was offered lately: the highest quests the character has never completed.
            var (paying, never) = found.Count > 0 ? NewQuests(found, batch ??= facts.BatchView()) : (found, found);

            foreach (var step in new[] { paying, never })
            {
                var unoffered = NotOffered(step, skip);

                if (unoffered.Count > 0)
                    return ById(Highest(unoffered));
            }

            // A, B and C hold only guides offered lately (B is part of C): the one offered longest ago, whichever step holds it.
            var offered = fitting.Concat(never).ToList();

            if (offered.Count > 0)
                return OfferedLongestAgo(offered, skip);

            for (var tenths = LowerTenths - 1; tenths >= 0; tenths--)
            {
                var lower = found.Where(g => Fits(g, level, tenths)).ToList();

                if (lower.Count == 0)
                    continue;

                var unoffered = NotOffered(lower, skip);

                return unoffered.Count > 0 ? ById(ExclusiveFirst(unoffered)) : OfferedLongestAgo(lower, skip);
            }

            return new List<QuestGuide>();
        }

        private static List<QuestGuide> ById(List<QuestGuide> pool) => pool.OrderBy(g => g.Id, StringComparer.OrdinalIgnoreCase).ToList();

        private static List<QuestGuide> ExclusiveFirst(List<QuestGuide> step)
        {
            var exclusive = step.Where(g => g.Exclusive).ToList();

            return exclusive.Count > 0 ? exclusive : step;
        }

        /// <summary>A step's guides without the last offers.</summary>
        private static List<QuestGuide> NotOffered(List<QuestGuide> step, IReadOnlyList<string> skip)
            => step.Where(g => skip == null || !skip.Any(s => string.Equals(s, g.Id, StringComparison.OrdinalIgnoreCase))).ToList();

        /// <summary>Of guides the last offers hold whole (never empty), the one offered longest ago, alone.</summary>
        private static List<QuestGuide> OfferedLongestAgo(List<QuestGuide> offered, IReadOnlyList<string> skip)
            => new() { skip.Select(s => offered.Find(g => string.Equals(s, g.Id, StringComparison.OrdinalIgnoreCase))).First(g => g != null) };

        /// <summary>Steps B and C, unordered: the guides of <paramref name="found"/> never completed, and those of them that would still pay a quest stamp.</summary>
        /// <param name="facts">One batch view: every guide of <paramref name="found"/> is judged over it, once.</param>
        private static (List<QuestGuide> Paying, List<QuestGuide> Never) NewQuests(List<QuestGuide> found, IQuestTrackerFacts facts)
        {
            var never = found.Where(g => NeverCompleted(g, facts)).ToList();
            var paying = never.Count > 0 && facts.QuestStampsActive ? never.Where(g => StampWouldPay(g, facts)).ToList() : new List<QuestGuide>();

            return (paying, never);
        }

        /// <summary>The <see cref="HighestNewCount"/> guides with the highest top level, and every guide level with the last of those.</summary>
        private static List<QuestGuide> Highest(List<QuestGuide> step)
        {
            var lowest = step.Select(Top).OrderByDescending(t => t).Take(HighestNewCount).Last();

            return step.Where(g => Top(g) >= lowest).ToList();
        }

        /// <summary>The top of the recommended range; only asked of a candidate, which has a recommended level.</summary>
        private static int Top(QuestGuide g) => g.Level.RecommendedMax ?? g.Level.Recommended.Value;

        /// <summary>
        /// Whether nothing the character holds says the guide was ever finished: no row for its cooldown stamp (its finish stamp under
        /// <c>repeat.untimedFinish</c>), no completion row
        /// (<see cref="QuestGuide.CompletionStamp"/>) of any run, a complete condition that does not hold on stamps of any run, and an
        /// evaluation that is not Complete. The first three see what the evaluation ignores once a repeat run has begun. The cooldown stamp's
        /// row says nothing where the completion needs that stamp several times (<see cref="NeedsSeveral"/>): the count is judged instead.
        /// The limits of this rule are in the class summary.
        /// </summary>
        private static bool NeverCompleted(QuestGuide g, IQuestTrackerFacts facts)
        {
            // Under untimedFinish the cooldown stamp is written when the trophy is looted, so it says nothing about finishing.
            var finished = g.Repeat?.UntimedFinish == true ? g.RepeatFinishStamp : QuestTrackerEvaluator.CooldownStamp(g);

            if (finished != null && facts.HasQuest(finished) && !NeedsSeveral(g.Complete, finished))
                return false;

            if (facts.HasQuest(g.CompletionStamp) || QuestTrackerEvaluator.Holds(g.Complete, facts, 0))
                return false;

            return !QuestTrackerEvaluator.Evaluate(g, facts, includeEarnsStamp: false).Complete;
        }

        /// <summary>The completion reads this stamp as a count above one: a solve minimum, a bit of a bit field, or a counter.</summary>
        private static bool NeedsSeveral(QuestCondition complete, string stamp) => complete switch
        {
            StampCondition { Min: > 1 } s => string.Equals(s.Stamp, stamp, StringComparison.OrdinalIgnoreCase),
            StampCountCondition { Need: > 1 } c => string.Equals(c.Stamp, stamp, StringComparison.OrdinalIgnoreCase),
            _ => false,
        };

        /// <summary>
        /// Whether the guide would still pay a quest stamp: its cooldown stamp, or a stamp or counter leaf of its complete condition or of any
        /// step's condition (creating a counter's registry row pays like any other). Meaningful only while
        /// <see cref="IQuestTrackerFacts.QuestStampsActive"/>. The EarnsStamp step icon is a separate, narrower walk.
        /// </summary>
        private static bool StampWouldPay(QuestGuide g, IQuestTrackerFacts facts)
        {
            var stamps = new List<string>();

            if (QuestTrackerEvaluator.CooldownStamp(g) is string cooldown)
                stamps.Add(cooldown);

            QuestGuide.CollectStampLeaves(g.Complete, stamps);

            foreach (var step in g.Steps)
                QuestGuide.CollectStampLeaves(step.Done, stamps);

            return stamps.Any(facts.QuestStampWouldPay);
        }

        /// <param name="rng">Returns a value in [0, 1).</param>
        /// <param name="filter">See <see cref="Candidates"/>.</param>
        /// <param name="killTasks">See <see cref="Candidates"/>.</param>
        /// <returns>The picked guide, or null when nothing can be offered.</returns>
        public static QuestGuide Pick(IReadOnlyList<QuestGuide> guides, IQuestTrackerFacts facts, string primaryId, IReadOnlyList<string> skip, Func<double> rng,
            ushort? landblock = null, Func<QuestGuide, bool> filter = null, KillTaskCatalog killTasks = null)
        {
            var pool = Candidates(guides, facts, primaryId, skip, landblock, filter, killTasks);

            if (pool.Count == 0)
                return null;

            var weights = pool.Select(g => Weight(g, facts.Level)).ToArray();
            var target = Math.Clamp(rng(), 0.0, 0.9999999999) * weights.Sum();

            for (var i = 0; i < pool.Count; i++)
            {
                target -= weights[i];

                if (target < 0)
                    return pool[i];
            }

            return pool[pool.Count - 1];
        }
    }
}
