using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using ACE.Server.QuestStatus;
using ACE.Server.QuestTracker;
using ACE.Server.WorldObjects;

namespace ACE.Server.AutoTest
{
    /// <summary>The outcome of resolving and evaluating one step.</summary>
    internal readonly record struct AutoTestStepResult(bool Found, int Index, QuestStepState State, bool Pass, bool Pending = false);

    /// <summary>
    /// The assertion logic behind <c>/test assert</c>. Pure: it reads a character only through <see cref="IQuestTrackerFacts"/> and,
    /// for items, a count the caller supplies, so it needs no Player.
    /// </summary>
    internal static class AutoTestAssert
    {
        public static bool Compare(long have, AutoTestCmp cmp, long n) => cmp == AutoTestCmp.Equal ? have == n : have >= n;

        /// <summary>A step by id (case-insensitive) first, else by numeric index into the guide's steps.</summary>
        public static bool TryResolveStep(QuestGuide guide, string stepRef, out int index)
        {
            index = -1;

            if (guide == null || string.IsNullOrEmpty(stepRef))
                return false;

            for (var i = 0; i < guide.Steps.Count; i++)
            {
                if (string.Equals(guide.Steps[i].Id, stepRef, StringComparison.OrdinalIgnoreCase))
                {
                    index = i;
                    return true;
                }
            }

            if (int.TryParse(stepRef, NumberStyles.None, CultureInfo.InvariantCulture, out var idx) && idx >= 0 && idx < guide.Steps.Count)
            {
                index = idx;
                return true;
            }

            return false;
        }

        /// <summary>
        /// Evaluates the guide the way the tracker does and compares one step's state: <paramref name="wantDone"/> passes on
        /// <see cref="QuestStepState.Done"/>, and "notdone" passes on any other state (Todo, Current or Hidden).
        /// </summary>
        public static AutoTestStepResult Step(QuestGuide guide, string stepRef, bool wantDone, IQuestTrackerFacts facts, bool latchedComplete = false,
            Func<IEnumerable<string>, bool> ensureCached = null)
        {
            if (!TryResolveStep(guide, stepRef, out var index))
                return new AutoTestStepResult(false, -1, QuestStepState.Todo, false);

            // World quest rows load off-thread and a miss reads as "no world quest": answer PEND, never a false FAIL.
            if (ensureCached != null && !ensureCached(WarmStamps(guide)))
                return new AutoTestStepResult(true, index, QuestStepState.Todo, false, Pending: true);

            var ev = QuestTrackerEvaluator.Evaluate(guide, facts, latchedComplete, includeEarnsStamp: false);

            if (index >= ev.Steps.Count)
                return new AutoTestStepResult(false, index, QuestStepState.Todo, false);

            var state = ev.Steps[index].State;
            var done = state == QuestStepState.Done;

            return new AutoTestStepResult(true, index, state, done == wantDone);
        }

        /// <summary>True/false, or null while the world quest rows the evaluation reads are still loading (the caller replies PEND).</summary>
        public static bool? GuideComplete(QuestGuide guide, IQuestTrackerFacts facts, bool latchedComplete = false,
            Func<IEnumerable<string>, bool> ensureCached = null)
        {
            if (ensureCached != null && !ensureCached(WarmStamps(guide)))
                return null;

            return QuestTrackerEvaluator.Evaluate(guide, facts, latchedComplete, includeEarnsStamp: false).Complete;
        }

        /// <summary>The world quest names an evaluation of the guide reads: its ReferencedStamps plus the cooldown stamp (which is not always one of them).</summary>
        public static IReadOnlyList<string> WarmStamps(QuestGuide guide)
        {
            var cooldown = QuestTrackerEvaluator.CooldownStamp(guide);

            return guide.ReferencedStamps.Concat(cooldown == null ? Array.Empty<string>() : new[] { cooldown })
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>
        /// Why a stamp set stopped short, or null when it landed. "capped" only when the world quest row has a solve limit and the character
        /// reached it; anything else (mule or PvP-template guard, a missing row) is "blocked".
        /// </summary>
        public static string StampSetReason(int have, int want, int? worldMaxSolves)
        {
            if (have == want)
                return null;

            return worldMaxSolves is int max && max > -1 && have >= max ? "capped" : "blocked";
        }

        /// <summary>The count the tracker's own hasItem facts use: main pack, side packs AND equipped items.</summary>
        public static long ItemCount(Container pack, IEnumerable<WorldObject> equipped, uint wcid)
            => QuestStatusItemCount.Count(pack, equipped, wcid);
    }
}
