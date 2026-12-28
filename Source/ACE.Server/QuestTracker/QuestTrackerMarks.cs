using System;
using System.Linq;

namespace ACE.Server.QuestTracker
{
    /// <summary>Why a mark request was or was not accepted. One rule for the evaluator's Markable bit and for TryMarkStep.</summary>
    public enum MarkVerdict
    {
        Ok,

        /// <summary>The step index is outside the guide (or past the wire's 32 steps).</summary>
        NoSuchStep,

        /// <summary>The guide is complete (its condition, or its latch): the run is over.</summary>
        Complete,

        /// <summary>The step is required and not flagged bypassable.</summary>
        NotMarkable,

        /// <summary>The step is not revealed yet (spoilers: hideFuture); it must not be addressable.</summary>
        Hidden,

        AlreadyDone,

        /// <summary>A required step before it is neither done nor manual (the <see cref="QuestTrackerDetectors.Reachable"/> rule).</summary>
        NotReachable,

        /// <summary>The step is guided and the player has already skipped it: it is not done, but a second mark changes nothing.</summary>
        AlreadySkipped,
    }

    /// <summary>
    /// The pure half of the player's by-hand step marks. A mark is a registry row named <see cref="QuestGuide.MarkStamp"/>; it counts only
    /// for a markable step (optional, or flagged bypassable) and only in the current run. The evaluator reads it (a markable step's own
    /// condition becomes "its condition OR a mark in this run"); this class decides whether a new mark may be written. On a GUIDED optional step
/// (<see cref="QuestStepFlags.Guided"/>) the mark is a SKIP: the evaluator keeps the step not done and moves the pointer past it.
    /// </summary>
    public static class QuestTrackerMarks
    {
        /// <summary>
        /// The character holds a mark on this step in the current run. False for a step that is not markable, whatever rows exist: a
        /// stray row for a required step is ignored. A row from before the run start (repeat.resetOn) is stale and does not count.
        /// </summary>
        public static bool Held(QuestGuide guide, IQuestTrackerFacts facts, long runStart, int index)
        {
            if (index < 0 || index >= guide.Steps.Count || !guide.IsMarkable(index))
                return false;

            var stamp = guide.MarkStamp(index);
            return facts.HasQuest(stamp) && facts.GetQuestLastSolvedUnix(stamp) >= runStart;
        }

        /// <summary>
        /// Whether a mark on step <paramref name="index"/> would be accepted now, given the guide's evaluation. A step is reachable by the
        /// same rule the detectors use (<see cref="QuestTrackerDetectors.Reachable"/>): not done, and no required step before it blocks.
        /// An optional step before the current step satisfies that rule already (every required step before it is done).
        /// </summary>
        public static MarkVerdict CanMark(QuestGuide guide, QuestEvaluation ev, int index)
        {
            if (index < 0 || index >= ev.Steps.Count)
                return MarkVerdict.NoSuchStep;

            if (ev.Complete)
                return MarkVerdict.Complete;

            if (!guide.IsMarkable(index))
                return MarkVerdict.NotMarkable;

            var state = ev.Steps[index].State;

            if (state == QuestStepState.Hidden)
                return MarkVerdict.Hidden;

            if (state == QuestStepState.Done)
                return MarkVerdict.AlreadyDone;

            // A skipped guided step is not done (so the rule above does not see it) and is already marked: offer unmark, not a second mark.
            var flags = ev.Steps[index].Flags;

            if ((flags & QuestStepFlags.Guided) != 0 && (flags & QuestStepFlags.Marked) != 0)
                return MarkVerdict.AlreadySkipped;

            return QuestTrackerDetectors.Reachable(guide, ev, index) ? MarkVerdict.Ok : MarkVerdict.NotReachable;
        }

        /// <summary>
        /// Splits the <c>page</c> of a web MarkStep / UnmarkStep request into a step index and a sub-step index (decision D7:
        /// <c>page = stepIndex | ((subIndex + 1) &lt;&lt; 8)</c>). The sub-step index is -1 for a plain step. Only a v6 session splits, and only a page
        /// of 256 or more (a nonzero high byte): a page below 256 is the plain step index, so pages 32 to 255 stay out of range and answer NoSuchStep,
        /// exactly as in v1 to v5. A v1 to v5 session is never split.
        /// </summary>
        public static void SplitPage(int page, uint wireVersion, out int stepIndex, out int subIndex)
        {
            if (wireVersion >= QuestTrackerWire.V6 && page >= 0x100)
            {
                stepIndex = page & 0xFF;
                subIndex = (page >> 8) - 1;
                return;
            }

            stepIndex = page;
            subIndex = -1;
        }

        /// <summary>The 1-based sub-step label of /quest next and the mark replies: <c>3b</c> (the step number, then a letter; a to z, then aa, ab and so on past 26).</summary>
        public static string SubLabel(int stepIndex, int subIndex)
        {
            var letters = "";

            for (var n = subIndex + 1; n > 0; n = (n - 1) / 26)
                letters = (char)('a' + (n - 1) % 26) + letters;

            return (stepIndex + 1) + letters;
        }

        /// <summary>Parses the argument of /quest mark and /quest unmark: <c>3</c> (a step) or <c>3b</c> (a sub-step of step 3). Letters are case-insensitive. False for anything else, including 0.</summary>
        public static bool TryParseLabel(string arg, out int stepIndex, out int subIndex)
        {
            stepIndex = -1;
            subIndex = -1;
            var s = (arg ?? "").Trim();
            var i = 0;

            while (i < s.Length && s[i] >= '0' && s[i] <= '9')
                i++;

            if (i == 0 || i > 6 || !int.TryParse(s.AsSpan(0, i), out var n) || n < 1)
                return false;

            var letters = s.Substring(i).ToLowerInvariant();

            if (letters.Length > 2 || letters.Any(c => c < 'a' || c > 'z'))
                return false;

            stepIndex = n - 1;

            if (letters.Length == 0)
                return true;

            var sub = 0;

            foreach (var c in letters)
                sub = sub * 26 + (c - 'a' + 1);

            subIndex = sub - 1;
            return true;
        }

        /// <summary>The registry write that records a mark on step <paramref name="index"/>: Erase then Update, like a detector row. A row already held is stale (a fresh one would have made the step done), so it is erased first.</summary>
        public static DetectorWrite MarkWrite(QuestGuide guide, IQuestTrackerFacts facts, int index)
            => new DetectorWrite(guide.MarkStamp(index), EraseFirst: facts.HasQuest(guide.MarkStamp(index)));

        /// <summary>The registry write that removes a mark: erase only.</summary>
        public static DetectorWrite UnmarkWrite(QuestGuide guide, int index)
            => new DetectorWrite(guide.MarkStamp(index), EraseFirst: true, Update: false);
    }
}
