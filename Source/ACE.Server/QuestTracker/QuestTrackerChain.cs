using System;
using System.Collections.Generic;
using System.Linq;

namespace ACE.Server.QuestTracker
{
    /// <summary>
    /// Guide chaining (guide field <c>next</c>): which guide the tracker starts when the primary one is left (<c>on: leave</c>, see
    /// <see cref="QuestTrackerLeave"/>) or finished (<c>on: complete</c>, see Player_QuestTracker). Pure over the guide, the catalog and
    /// the character's facts: no Player, no clock, no setting (the caller reads <c>quest_tracker_chain_enabled</c>).
    ///
    /// The candidates are tried in file order and the FIRST that qualifies wins; there is no recursion and no ring. A candidate qualifies when
    /// <list type="number">
    /// <item>its <c>at</c> is absent, or names a landblockSets key of the guide being left that holds the player's landblock (the town an
    /// Academy exit lands in is told apart this way, with no town table in code);</item>
    /// <item>the catalog holds the guide, and it is not the guide being left;</item>
    /// <item>it does not evaluate complete for this character (so a chain list can name every guide and skip the finished ones), and is not Locked
    /// (<see cref="QuestPrerequisites.IsLocked(QuestGuide, IQuestTrackerFacts)"/>) and not out of season (<see cref="QuestSeason"/>);</item>
    /// <item>it can be tracked from here: a guide tied to an area (untrackOnLeave) is never chosen from outside that area.</item>
    /// </list>
    /// The chain never blocks on level: an under-level target is chosen and <see cref="Lines"/> says so.
    /// </summary>
    public static class QuestTrackerChain
    {
        /// <summary>The guide the chain starts, or null (no <c>next</c>, a different trigger, or no candidate qualifies).</summary>
        public static QuestGuide NextGuide(QuestGuide from, QuestGuideNextOn on, ushort landblock, QuestGuideCatalog catalog, IQuestTrackerFacts facts)
        {
            if (from?.Next == null || from.Next.On != on || catalog == null || facts == null)
                return null;

            foreach (var cand in from.Next.Guides)
            {
                if (cand.At != null)
                {
                    if (!from.LandblockSets.TryGetValue(cand.At, out var set) || !set.Contains(landblock))
                        continue;
                }

                var target = catalog.Get(cand.Id);

                if (target == null || string.Equals(target.Id, from.Id, StringComparison.Ordinal))
                    continue;

                if (QuestTrackerLeave.HasLeft(target, landblock))
                    continue;

                var ev = QuestTrackerEvaluator.Evaluate(target, facts, includeEarnsStamp: false);

                if (ev.Complete)
                    continue;

                // A Locked candidate is skipped like a complete one (design 4.5): the chain never starts a quest the giver would refuse.
                if (QuestPrerequisites.IsLocked(target, facts))
                    continue;

                // So is a seasonal guide whose event is not On: the chain never starts a quest whose NPCs are not spawned (QuestSeason.OutOfSeason, the one rule).
                if (QuestSeason.OutOfSeason(target, facts, ev.Started, ev.Complete))
                    continue;

                return target;
            }

            return null;
        }

        /// <summary>The primary value that starts the chosen guide (<c>v1|id</c>), or null when no candidate qualifies.</summary>
        public static string NextPrimary(QuestGuide from, QuestGuideNextOn on, ushort landblock, QuestGuideCatalog catalog, IQuestTrackerFacts facts)
        {
            var target = NextGuide(from, on, landblock, catalog, facts);
            return target == null ? null : QuestTrackerPrimary.Format(target.Id);
        }

        /// <summary>
        /// The chat lines the player gets when the chain switches guide. <paramref name="fromComplete"/>: the guide being left was finished
        /// (a latched primary), so the first line reports it. The under-level line follows when <paramref name="level"/> is below the target's
        /// level.min. Every line is clipped to the chat limit.
        /// </summary>
        public static List<string> Lines(QuestGuide from, QuestGuide target, int level, bool fromComplete)
        {
            var lines = new List<string>(2)
            {
                QuestTrackerCommandService.Clip(fromComplete
                    ? $"{from.Title} complete. Now tracking: {target.Title}."
                    : $"Now tracking: {target.Title}."),
            };

            if (target.Level?.Min is int min && level < min)
                lines.Add(QuestTrackerCommandService.Clip($"{target.Title} is meant for level {min}+. You can start it now, but it will be dangerous."));

            return lines;
        }
    }
}
