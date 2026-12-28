using System;
using System.Collections.Generic;
using System.Linq;

namespace ACE.Server.QuestTracker
{
    /// <summary>The result of evaluating one guide for one character, before any pin is attached.</summary>
    public sealed class QuestEvaluation
    {
        public QuestEvaluation(QuestGuide guide, QuestBlockFlags flags, int currentIndex, uint availableAtUnix,
            IReadOnlyList<QuestTrackerStepView> steps, bool started)
        {
            Guide = guide;
            Flags = flags;
            CurrentIndex = currentIndex;
            AvailableAtUnix = availableAtUnix;
            Steps = steps;
            Started = started;
        }

        public QuestGuide Guide { get; }

        public QuestBlockFlags Flags { get; }

        /// <summary>Index of the current step in <see cref="Steps"/>, or -1 when there is none (complete, or every required step is done).</summary>
        public int CurrentIndex { get; }

        public uint AvailableAtUnix { get; }

        /// <summary>The steps, at most <see cref="QuestTrackerWire.MaxSteps"/>.</summary>
        public IReadOnlyList<QuestTrackerStepView> Steps { get; }

        /// <summary>Some step is done or the quest is complete: the character has begun this quest.</summary>
        public bool Started { get; }

        public bool Complete => (Flags & QuestBlockFlags.Complete) != 0;

        public bool Cooldown => (Flags & QuestBlockFlags.Cooldown) != 0;

        /// <summary>The step the pin is for, or null when there is no current step.</summary>
        public QuestGuideStep CurrentStep => CurrentIndex >= 0 && CurrentIndex < Guide.Steps.Count ? Guide.Steps[CurrentIndex] : null;

        public QuestTrackerView ToView(QuestTrackerPinView pin) => new QuestTrackerView(
            Flags, TierOf(Guide.Tier), CurrentIndex < 0 ? QuestTrackerView.NoCurrentStep : (byte)CurrentIndex, AvailableAtUnix,
            Guide.Id, Guide.Title, Guide.WikiUrl ?? "", Guide.Source?.Attribution ?? "", Steps, pin,
            LevelOf(Guide.Level?.Min), LevelOf(Guide.Level?.Max));

        /// <summary>A guide level as the wire's u16: 0 when the guide has none.</summary>
        public static ushort LevelOf(int? level) => (ushort)Math.Clamp(level ?? 0, 0, ushort.MaxValue);

        public static QuestTier TierOf(QuestGuideTier tier) => tier switch
        {
            QuestGuideTier.A => QuestTier.A,
            QuestGuideTier.B => QuestTier.B,
            _ => QuestTier.C,
        };
    }

    /// <summary>
    /// Evaluates a guide against a character (design section 1): pure over <see cref="IQuestTrackerFacts"/>, no Player, no
    /// catalog, no clock of its own.
    ///
    /// DONE CARRIES FORWARD, to required steps only. A required step counts as done when its own condition holds OR when any
    /// LATER required step is done (a later step's own condition; a carried step is never itself a reason, so the answer does
    /// not depend on order of evaluation). An OPTIONAL step is done only when its own condition holds: it never carries to done
    /// (a skipped shortcut must not read as taken), and an optional manual step therefore stays undone. The Training Academy "hive" step is "hasItem 29336", and that item is handed in at the next step, so
    /// its own condition has gone false by the time the step after it is done. A required manual step is never done by its own
    /// condition and is passed once ANY later step is done, optional or not (design: "it stops being the current step once
    /// any later step is done"). The current step is the first required step that is not done, or the first GUIDED step (below) that is
    /// not done and not skipped; any other optional step never blocks and is never current.
    ///
    /// GUIDED STEPS (owner ruling 2026-12-07: an optional step with a reward or stamp defaults to a step players can skip, not one that is skipped).
    /// An optional step is guided when its guide sets <c>guided: true</c> (<see cref="IsGuided"/>; no run-time default: the lint makes the guide say so). A guided step is current in its turn like a required one, but it never blocks and never carries: once any LATER
    /// required step is done it is passed over (not done, not current), and it is done only by its own condition. A by-hand mark SKIPS a guided step
    /// (the pointer moves past it) instead of finishing it: the step stays NOT done, with the Marked flag, and reads done only if the player really does it.
    /// A mark on any other optional step still finishes it.
    ///
    /// LATCH. A step with no detector leaf is also done when the character holds its latch row (<see cref="QuestGuide.LatchStamp"/>; a kill-or-item anyOf has one too) in the
    /// current run: the planner writes it when the step's own condition is observed true (gated by reachability for an optional step only: see QuestTrackerDetectors.PlanLatches), so a key that is picked
    /// up and then used, or a stamp a later hand-in erases, leaves the step done. Detector kinds already read their row.
    ///
    /// MARKS. A step the player can tick by hand (optional, or a required step the guide flags bypassable) is also done when the
    /// character holds its mark row (<see cref="QuestGuide.MarkStamp"/>) in the current run: its own condition is "condition OR mark",
    /// so a marked step carries forward like any other done step. A mark on any other step is never read. The Markable and Marked
    /// step flags are set here too (see <see cref="QuestTrackerMarks"/>).
    ///
    /// LATCHED COMPLETION. <paramref name="latchedComplete"/> (the "done" part of the primary value) makes the guide complete whatever the
    /// stamps say now, because retail hand-ins often erase the stamps the guide read.
    ///
    /// REPEATS. With repeat.resetOn set, the run starts at that stamp's LastTimeCompleted; a stamp condition counts only if
    /// its own LastTimeCompleted is at or after the run start, so a repeat run's checklist resets without any erase.
    ///
    /// REPEATS WITHOUT resetOn (<see cref="NewRunStart"/>), for a repeatable guide whose complete condition is its cooldown stamp:
    /// once the cooldown is over AND a new run has begun, the run starts one second after the finish stamp. The finish stamp, the
    /// latch, the completion row and every row of the last run then stop counting; a held once-only stamp still counts.
    /// </summary>
    public static class QuestTrackerEvaluator
    {
        /// <summary>The longest condition tree the evaluator walks (lint caps it at 4); a deeper one reads as not met.</summary>
        private const int MaxDepth = 8;

        /// <param name="includeEarnsStamp">
        /// Whether to work out the EarnsStamp step flag, which reads the character's quest registry per stamp step. Only the web feed and
        /// <c>/quest next</c> show it: the detector planner, the latches, the desktop latch, the log and the mark and done rules read states and
        /// Complete only, and pass false so the hot detector paths pay nothing for an icon.
        /// </param>
        public static QuestEvaluation Evaluate(QuestGuide guide, IQuestTrackerFacts facts, bool latchedComplete = false, bool includeEarnsStamp = true)
        {
            if (guide == null) throw new ArgumentNullException(nameof(guide));
            if (facts == null) throw new ArgumentNullException(nameof(facts));

            var runStart = RunStart(guide, facts);
            // A new run found by the repeat-run rule (never a resetOn guide's run).
            var newRun = runStart > 0 && guide.Repeat?.ResetOn == null;
            var all = guide.Steps;
            var count = all.Count;

            var own = new bool[count];
            var marked = new bool[count];
            var guided = new bool[count];
            var have = new uint[count];
            var need = new uint[count];

            for (var i = 0; i < count; i++)
            {
                var met = Eval(all[i].Done, facts, runStart, newRun, 0, guide.DetectorStamp(i), out var h, out var n);

                // A step with parts is also done when every part is (parts latch one by one, the allOf does not), so every part ticked can never leave it open.
                if (!met && guide.PartsGuide(i) is { } parts)
                    met = EveryPartDone(parts, facts, runStart, newRun);

                // A markable step (optional, or flagged bypassable) is also done by the player's own mark in this run. Marked: done by the
                // mark alone. A mark on any other step is not read, whatever row exists.
                // A latch row (see QuestGuide.IsLatchable) keeps the step done once its condition has held in this run.
                var byLatch = !met && LatchHeld(guide, facts, runStart, i);
                var byMark = !met && !byLatch && QuestTrackerMarks.Held(guide, facts, runStart, i);

                // A guided step that is not done by itself: a mark SKIPS it (Marked, but not done). Asked only here, so a step already done pays nothing.
                guided[i] = !met && !byLatch && IsGuided(guide, i);
                marked[i] = byMark;
                own[i] = met || byLatch || (byMark && !guided[i]);
                have[i] = h;
                need[i] = n;
            }

            // In a new run neither the latch nor the completion row stands, whatever their dates: both speak of the last run.
            var complete = (!newRun && (latchedComplete || CompletionHeld(guide, facts, runStart))) || (guide.Complete is AllStepsCondition
                ? LastRequiredOwn(all, own)
                : guide.Complete != null && Eval(guide.Complete, facts, runStart, newRun, 0, null, out _, out _));

            // carried[i]: some later step is done by its own condition. carriedByRequired[i]: some later REQUIRED one is.
            var carried = new bool[count];
            var carriedByRequired = new bool[count];
            var laterAny = false;
            var laterRequired = false;

            for (var i = count - 1; i >= 0; i--)
            {
                carried[i] = laterAny;
                carriedByRequired[i] = laterRequired;

                // Parts are in any order: none of them carries another (QuestGuide.AnyOrder).
                if (own[i] && !guide.AnyOrder)
                {
                    laterAny = true;
                    if (!all[i].Optional)
                        laterRequired = true;
                }
            }

            var done = new bool[count];
            // eligible[i]: the step may be the current one. A required step that is not done always; an optional one only when guided, not skipped
            // by the player and not passed over (a later required step is done).
            var eligible = new bool[count];
            var current = -1;

            for (var i = 0; i < count; i++)
            {
                var manual = all[i].Done is ManualCondition;
                // An optional step is done only by its own condition: carrying would show a skipped shortcut as done.
                done[i] = own[i] || (!all[i].Optional && ((manual ? carried[i] : carriedByRequired[i]) || complete));
                eligible[i] = !done[i] && !complete && (!all[i].Optional || (guided[i] && !marked[i] && !carriedByRequired[i]));

                if (eligible[i] && current < 0)
                    current = i;
            }

            // SHARED CURRENT. A required manual step has no way to tick on its own (a later step being done is the only thing that passes it), so
            // the player needs the step after it to know what to do now: each following required step is Current too, up to and including the
            // first one that has a condition of its own. The CurrentIndex stays the first of them. Optional steps in between are not Current, except a guided
            // one that is still open (eligible).
            var currentRun = new bool[count];

            if (current >= 0)
            {
                currentRun[current] = true;
                var last = current;
                var extend = all[last].Done is ManualCondition;

                while (extend)
                {
                    var next = last + 1;

                    while (next < count && all[next].Optional && !eligible[next])
                        next++;

                    if (next >= count || done[next])
                        break;

                    currentRun[next] = true;
                    last = next;

                    // A guided step in the run does not end it: it never passes the manual step before it (only a later step being done does), so the run
                    // goes on to the first required step with a condition of its own.
                    extend = all[last].Done is ManualCondition || all[last].Optional;
                }
            }

            var cap = Math.Min(count, QuestTrackerWire.MaxSteps);
            // No part is a future step: every one can be done now, so none is Hidden whatever the guide's spoilers say.
            var hideFuture = guide.Spoilers == QuestGuideSpoilers.HideFuture && !guide.AnyOrder;
            var steps = new List<QuestTrackerStepView>(cap);
            bool? stampsActive = null;
            // Started: the quest is complete or some step's OWN condition holds (a carried step implies one does). A new run has started
            // even with no step done yet, so it is never Locked and never out of season.
            var started = complete || newRun || Array.IndexOf(own, true) >= 0;

            for (var i = 0; i < cap; i++)
            {
                var step = all[i];
                var flags = (QuestStepFlags)0;

                if (step.Done is StampCountCondition or KillCondition)
                    flags |= QuestStepFlags.Counter;
                if (step.Optional)
                    flags |= QuestStepFlags.Optional;
                if (step.Done is ManualCondition)
                    flags |= QuestStepFlags.Manual;
                // Marked only while the mark ALONE makes the step done: a required step a later required step now carries stays done without it.
                if (marked[i] && !complete && (step.Optional || !carriedByRequired[i]))
                    flags |= QuestStepFlags.Marked;
                if (step.Npc is int npc && npc > 0)
                    flags |= QuestStepFlags.Npc;

                QuestStepState state;
                if (done[i])
                    state = QuestStepState.Done;
                else if (currentRun[i])
                    state = QuestStepState.Current;
                else if (hideFuture && current >= 0 && i > current)
                    state = QuestStepState.Hidden;
                else
                    state = QuestStepState.Todo;

                // A guided step the player has not done and can still see: the client draws it as a side task it may skip.
                if (guided[i] && state != QuestStepState.Done && state != QuestStepState.Hidden)
                    flags |= QuestStepFlags.Guided;

                // A stamp step the player would still be PAID a quest stamp for. Not for a step already done or a Hidden one (no spoiler).
                if (includeEarnsStamp && state != QuestStepState.Done && state != QuestStepState.Hidden && HoldsStampLeaf(step.Done)
                    && (stampsActive ??= facts.QuestStampsActive) && EarnsStamp(step.Done, facts))
                    flags |= QuestStepFlags.EarnsStamp;

                steps.Add(new QuestTrackerStepView(
                    state, flags,
                    (flags & QuestStepFlags.Counter) != 0 ? (ushort)Math.Min(have[i], ushort.MaxValue) : (ushort)0,
                    (flags & QuestStepFlags.Counter) != 0 ? (ushort)Math.Min(need[i], ushort.MaxValue) : (ushort)0,
                    (flags & QuestStepFlags.Npc) != 0 ? (uint)step.Npc.Value : 0u,
                    step.Text ?? ""));
            }

            // A current step past the wire cap cannot be pointed at: the client has no such entry.
            if (current >= cap)
                current = -1;

            var flagsOut = QuestBlockFlags.HasQuest;

            if (guide.Exclusive)
                flagsOut |= QuestBlockFlags.Exclusive;
            if (complete)
                flagsOut |= QuestBlockFlags.Complete;
            else if (guide.Complete is ManualCondition)
                flagsOut |= QuestBlockFlags.ManualFinish;
            if (!string.IsNullOrEmpty(guide.Source?.Attribution))
                flagsOut |= QuestBlockFlags.Attributed;

            uint availableAt = 0;
            var stamp = CooldownStamp(guide);

            if (stamp != null)
            {
                var next = facts.GetNextSolveUnix(stamp);

                if (next.HasValue && next.Value > facts.NowUnix)
                {
                    flagsOut |= QuestBlockFlags.Cooldown;
                    availableAt = (uint)Math.Min(next.Value, uint.MaxValue);
                }
            }

            var evaluation = new QuestEvaluation(guide, flagsOut, current, availableAt, steps, started);

            // Markable is "a MarkStep request would succeed now", so it is asked of the finished evaluation (the reachability rule reads
            // every step's state). It only edits flag bits of entries in the list this method owns, never a state, so the answers do not
            // depend on the order the steps are visited in.
            if (guide.MarkStamps.Count > 0)
            {
                for (var i = 0; i < cap; i++)
                    if (guide.IsMarkable(i) && QuestTrackerMarks.CanMark(guide, evaluation, i) == MarkVerdict.Ok)
                        steps[i] = steps[i] with { Flags = steps[i].Flags | QuestStepFlags.Markable };
            }

            return evaluation;
        }

        /// <summary>
        /// Whether step <paramref name="index"/> is GUIDED: it is optional and its guide sets <c>guided: true</c>. Purely data-driven, so a skip (a mark row)
        /// can never turn into a done step because the character's stamp state changed; the lint (questguides-lint) requires the field on every optional step
        /// that reads a stamp which would earn a quest stamp or pays a reward, so the choice is always made in the guide, never at run time.
        /// </summary>
        public static bool IsGuided(QuestGuide guide, int index)
            => guide.Steps[index] is { Optional: true, Guided: true };

        private static bool HoldsStampLeaf(QuestCondition c, int depth = 0)
            => depth <= MaxDepth && c switch
            {
                StampCondition => true,
                AllOfCondition a => a.Children.Any(x => HoldsStampLeaf(x, depth + 1)),
                AnyOfCondition o => o.Children.Any(x => HoldsStampLeaf(x, depth + 1)),
                _ => false,
            };

        /// <summary>Whether a step condition is, or holds as a leaf, a stamp the character would still be paid a quest stamp for (<see cref="IQuestTrackerFacts.QuestStampWouldPay"/>).</summary>
        private static bool EarnsStamp(QuestCondition c, IQuestTrackerFacts facts, int depth = 0)
        {
            if (c == null || depth > MaxDepth)
                return false;

            switch (c)
            {
                case StampCondition s:
                    return facts.QuestStampWouldPay(s.Stamp);

                case AllOfCondition all:
                    foreach (var child in all.Children)
                        if (EarnsStamp(child, facts, depth + 1))
                            return true;

                    return false;

                case AnyOfCondition any:
                    foreach (var child in any.Children)
                        if (EarnsStamp(child, facts, depth + 1))
                            return true;

                    return false;

                default:
                    return false;
            }
        }

        /// <summary>The character holds the step's latch row in the current run: its own condition held earlier in this run (false for a step with no latch row).</summary>
        public static bool LatchHeld(QuestGuide guide, IQuestTrackerFacts facts, long runStart, int index)
        {
            if (index < 0 || index >= guide.Steps.Count || !guide.IsLatchable(index))
                return false;

            var stamp = guide.LatchStamp(index);
            return facts.HasQuest(stamp) && facts.GetQuestLastSolvedUnix(stamp) >= runStart;
        }

        /// <summary>
        /// Every part of a step's parts guide (<see cref="QuestGuide.PartsGuide"/>) is done in the run that starts at <paramref name="runStart"/>:
        /// its condition holds, or its own latch row is held.
        /// </summary>
        private static bool EveryPartDone(QuestGuide parts, IQuestTrackerFacts facts, long runStart, bool newRun)
        {
            for (var k = 0; k < parts.Steps.Count; k++)
                if (!Eval(parts.Steps[k].Done, facts, runStart, newRun, 0, null, out _, out _) && !LatchHeld(parts, facts, runStart, k))
                    return false;

            return true;
        }

        /// <summary>
        /// Whether step <paramref name="index"/>'s OWN condition holds, ignoring any player mark and any carry-forward. The unmark rule:
        /// a mark may be removed only while the step is not also done by itself. A step with parts holds by itself once every part is done.
        /// </summary>
        public static bool OwnConditionHolds(QuestGuide guide, IQuestTrackerFacts facts, int index)
            => StepHolds(guide, facts, guide.Steps[index].Done, guide.DetectorStamp(index)) || AllPartsHold(guide, facts, index);

        /// <summary>The step's condition with every detector leaf unmet (or every part done): what a latch row remembers.</summary>
        internal static bool LatchConditionHolds(QuestGuide guide, IQuestTrackerFacts facts, int index)
            => StepHolds(guide, facts, guide.Steps[index].Done, null) || AllPartsHold(guide, facts, index);

        private static bool AllPartsHold(QuestGuide guide, IQuestTrackerFacts facts, int index)
        {
            var parts = guide.PartsGuide(index);

            if (parts == null)
                return false;

            var runStart = RunStart(guide, facts);
            return EveryPartDone(parts, facts, runStart, runStart > 0 && guide.Repeat?.ResetOn == null);
        }

        /// <summary>The step's detector leaf alone is met in this run.</summary>
        internal static bool DetectorHalfHolds(QuestGuide guide, IQuestTrackerFacts facts, int index)
            => StepHolds(guide, facts, QuestGuide.DetectorOf(guide.Steps[index].Done), guide.DetectorStamp(index));

        private static bool StepHolds(QuestGuide guide, IQuestTrackerFacts facts, QuestCondition condition, string detector)
        {
            var runStart = RunStart(guide, facts);
            return Eval(condition, facts, runStart, runStart > 0 && guide.Repeat?.ResetOn == null, 0, detector, out _, out _);
        }

        /// <summary>
        /// The stamp whose solve time is the cooldown: repeat.cooldownStamp, else the complete condition's own stamp when it is
        /// a plain stamp or a kill counter. Null when the guide has neither (no cooldown is shown).
        /// </summary>
        public static string CooldownStamp(QuestGuide guide)
        {
            if (guide.Repeat?.CooldownStamp != null)
                return guide.Repeat.CooldownStamp;

            return guide.Complete switch
            {
                StampCondition s => s.Stamp,
                StampCountCondition c => c.Stamp,
                _ => null,
            };
        }

        /// <summary>
        /// The character holds the guide's completion row (<see cref="QuestGuide.CompletionStamp"/>) in the current run. The row is written when
        /// the completion latch is set, or when a latched primary is replaced, so a finished guide keeps reading Complete after it stops being
        /// the primary even when a retail hand-in or exit portal has erased the stamps its complete condition reads. A row from before the run
        /// start (repeat.resetOn) is stale and does not count; a re-track of a complete guide erases it (QuestTrackerDetectors.RetrackErase).
        /// </summary>
        public static bool CompletionHeld(QuestGuide guide, IQuestTrackerFacts facts, long runStart)
            => facts.HasQuest(guide.CompletionStamp) && facts.GetQuestLastSolvedUnix(guide.CompletionStamp) >= runStart;

        /// <summary>
        /// The run start: with repeat.resetOn, that stamp's LastTimeCompleted (0 when never stamped); without it,
        /// <see cref="NewRunStart"/>. Rows dated before it do not count.
        /// </summary>
        public static long RunStart(QuestGuide guide, IQuestTrackerFacts facts)
        {
            var reset = guide.Repeat?.ResetOn;

            if (reset != null)
                return facts.HasQuest(reset) ? facts.GetQuestLastSolvedUnix(reset) : 0;

            return NewRunStart(guide, facts);
        }

        /// <summary>
        /// The repeat-run rule for a guide without repeat.resetOn: 0 (the last run still stands) unless the guide is in scope
        /// (<see cref="QuestGuide.RepeatFinishStamp"/>), is finished with its cooldown over (<see cref="FinishedAndCooledDown"/>), and
        /// a new run has begun. Then the finish time F plus one second. A new run has begun when a
        /// <see cref="QuestGuide.RepeatSignStamps"/> stamp is a sign (<see cref="IsSign"/>), or the run marker
        /// (<see cref="QuestGuide.RunMarkerStamp"/>) is dated after F. The marker is what keeps a run begun after content erases the
        /// sign (QuestTrackerDetectors.SignMarkerWrite, RunMarkerWrite). Cached lookups only; nothing is allocated.
        /// </summary>
        public static long NewRunStart(QuestGuide guide, IQuestTrackerFacts facts)
        {
            var owner = guide.RunOwner;

            if (!FinishedAndCooledDown(owner, facts, out var finishedAt, out var cooledAt))
                return 0;

            var start = finishedAt + 1;
            return HasNewRunSign(owner, facts, finishedAt, Math.Max(cooledAt, start)) ? start : 0;
        }

        private static bool HasNewRunSign(QuestGuide owner, IQuestTrackerFacts facts, long finishedAt, long stampFrom)
        {
            var signs = owner.RepeatSignStamps;

            for (var i = 0; i < signs.Count; i++)
                if (IsSign(owner, facts, signs[i], finishedAt, stampFrom))
                    return true;

            return facts.HasQuest(owner.RunMarkerStamp) && facts.GetQuestLastSolvedUnix(owner.RunMarkerStamp) > finishedAt;
        }

        /// <summary>
        /// Whether the held sign stamp says a new run has begun after the finish at <paramref name="finishedAt"/>: written at or after
        /// <paramref name="stampFrom"/> (the cooldown's end, and after the finish), or, for a counter, above 0 and written after the
        /// finish at all (a task that counts during the cooldown, such as a PvP daily). A counter the turn-in recreates at 0 is neither.
        /// </summary>
        internal static bool IsSign(QuestGuide owner, IQuestTrackerFacts facts, string stamp, long finishedAt, long stampFrom)
        {
            if (!facts.HasQuest(stamp))
                return false;

            var written = facts.GetQuestLastSolvedUnix(stamp);
            return written >= stampFrom || (written > finishedAt && owner.IsCountSign(stamp) && facts.GetQuestSolves(stamp) > 0);
        }

        /// <summary>
        /// Something was written after the finish stamp that <see cref="NewRunStart"/> would take as a sign once the cooldown is known to be
        /// over. Reads no world row: while those are loading, a guide this is true for must not be latched (its "complete" may be the last run's).
        /// </summary>
        public static bool MayBeANewRun(QuestGuide guide, IQuestTrackerFacts facts)
        {
            var finish = guide.RepeatFinishStamp;

            if (finish == null || !facts.HasQuest(finish))
                return false;

            var finishedAt = facts.GetQuestLastSolvedUnix(finish);
            return HasNewRunSign(guide, facts, finishedAt, finishedAt + 1);
        }

        /// <summary>
        /// The guide is in scope of the repeat-run rule, the character holds its finish stamp, the world row
        /// is loaded and repeatable (max solves not 1), and the cooldown is over. False for a cold or missing row.
        /// </summary>
        internal static bool FinishedAndCooledDown(QuestGuide guide, IQuestTrackerFacts facts, out long finishedAt, out long cooledAt)
        {
            finishedAt = 0;
            cooledAt = 0;
            var finish = guide.RepeatFinishStamp;

            if (finish == null || !facts.HasQuest(finish))
                return false;

            var max = facts.GetMaxSolves(finish);

            if (max == null || max.Value == 1)
                return false;

            var next = facts.GetNextSolveUnix(finish);

            if (next == null || next.Value > facts.NowUnix)
                return false;

            finishedAt = facts.GetQuestLastSolvedUnix(finish);
            cooledAt = next.Value;
            return true;
        }

        /// <summary>
        /// Whether a done latch still stands: false once a new run has begun under <see cref="NewRunStart"/>. Every reader that
        /// returns early on the latch asks this. A guide out of scope costs one null check and reads nothing.
        /// </summary>
        public static bool LatchStands(QuestGuide guide, bool latched, IQuestTrackerFacts facts)
            => latched && (guide.RunOwner.RepeatFinishStamp == null || NewRunStart(guide, facts) == 0);

        /// <summary>Whether a condition holds, with the counter it shows (Have/Need are 0 unless it is a kill counter).</summary>
        public static bool Holds(QuestCondition condition, IQuestTrackerFacts facts, long runStart)
            => Eval(condition, facts, runStart, false, 0, null, out _, out _);

        /// <summary>complete {"allSteps":true}: the last REQUIRED step's own condition holds (the lint refuses a manual one, and a guide with no required step).</summary>
        private static bool LastRequiredOwn(IReadOnlyList<QuestGuideStep> steps, bool[] own)
        {
            for (var i = steps.Count - 1; i >= 0; i--)
                if (!steps[i].Optional)
                    return own[i];

            return false;
        }

        /// <summary>
        /// The character holds the stamp and it counts in this run: written at or after the run start, or, in a new run of the
        /// repeat-run rule, a once-only stamp (max solves 1), which cannot be earned again while held. A cold world row reads repeatable.
        /// </summary>
        internal static bool StampInRun(IQuestTrackerFacts facts, string stamp, long runStart, bool keepOnceOnly)
            => facts.HasQuest(stamp) && (facts.GetQuestLastSolvedUnix(stamp) >= runStart || (keepOnceOnly && facts.GetMaxSolves(stamp) == 1));

        /// <param name="keepOnceOnly">The run start came from <see cref="NewRunStart"/>: see <see cref="StampInRun"/>.</param>
        /// <param name="detector">The derived registry row of the step being evaluated (QuestGuide.DetectorStamp), null outside a step: a detector leaf then reads as not met.</param>
        private static bool Eval(QuestCondition c, IQuestTrackerFacts facts, long runStart, bool keepOnceOnly, int depth, string detector, out uint have, out uint need)
        {
            have = 0;
            need = 0;

            if (c == null || depth > MaxDepth)
                return false;

            switch (c)
            {
                case StampCondition s:
                    if (!StampInRun(facts, s.Stamp, runStart, keepOnceOnly))
                        return false;

                    return s.Min is not int min || facts.GetQuestSolves(s.Stamp) >= min;

                case StampCountCondition sc:
                {
                    var solves = StampInRun(facts, sc.Stamp, runStart, keepOnceOnly)
                        ? Math.Max(0, facts.GetQuestSolves(sc.Stamp))
                        : 0;

                    have = (uint)solves;
                    need = (uint)Math.Max(0, sc.Need);
                    return solves >= sc.Need;
                }

                case HasItemCondition h:
                    return facts.CountItems((uint)h.Wcid) >= h.Count;

                case KillCondition k:
                {
                    // The same rule as a stampCount, over the derived row: a row from before the run start counts as none.
                    var kills = detector != null && facts.HasQuest(detector) && facts.GetQuestLastSolvedUnix(detector) >= runStart
                        ? Math.Max(0, facts.GetQuestSolves(detector))
                        : 0;

                    have = (uint)kills;
                    need = (uint)Math.Max(0, k.Need);
                    return kills >= k.Need;
                }

                case EnterCondition or HandInCondition or TalkCondition:
                    // The same rule as a plain stamp, over the derived row.
                    return detector != null && facts.HasQuest(detector) && facts.GetQuestLastSolvedUnix(detector) >= runStart;

                case AllOfCondition all:
                    foreach (var child in all.Children)
                        if (!Eval(child, facts, runStart, keepOnceOnly, depth + 1, detector, out _, out _))
                            return false;

                    return true;

                case AnyOfCondition any:
                    foreach (var child in any.Children)
                        if (Eval(child, facts, runStart, keepOnceOnly, depth + 1, detector, out _, out _))
                            return true;

                    return false;

                default:
                    return false; // ManualCondition, AllStepsCondition (read only through Evaluate), or an unknown subtype: never auto-done
            }
        }
    }
}
