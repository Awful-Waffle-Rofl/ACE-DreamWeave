using System;
using System.Collections.Generic;

namespace ACE.Server.QuestTracker
{
    /// <summary>
    /// What the quest pin, Nav and <c>/quest next</c> point at. <see cref="Guide"/>, <see cref="Step"/> and <see cref="Index"/> name the step
    /// (the tracked guide's current step, or a sub-step of a bound guide); <see cref="Wrap"/> and <see cref="Sub"/> are non-null only while
    /// the tracked guide's current step has a bound <c>guide</c> link or <c>parts</c>. When the focus is a sub-step, <see cref="Index"/> indexes
    /// <c>Bound.Steps</c> (the bound guide, <see cref="Guide"/>), not the wrapper's steps.
    /// </summary>
    public sealed record QuestFocus(QuestGuide Guide, QuestGuideStep Step, int Index, QuestGuideWrap Wrap, QuestEvaluation Sub);

    /// <summary>
    /// Resolves the focus step of a tracked guide with one evaluation of the bound guide (wrapped guide steps and steps with parts). Pure over
    /// <see cref="IQuestTrackerFacts"/>: the pin, the Nav target and the wire all read the same answer, so they cannot disagree on the
    /// current sub-step.
    /// </summary>
    public static class QuestTrackerFocus
    {
        /// <param name="tracked">The evaluation of the tracked (wrapper) guide.</param>
        /// <param name="includeEarnsStamp">Passed to the bound guide's evaluation, as for the tracked guide's own.</param>
        public static QuestFocus Of(QuestEvaluation tracked, QuestGuideCatalog catalog, IQuestTrackerFacts facts, bool includeEarnsStamp)
        {
            if (tracked == null) throw new ArgumentNullException(nameof(tracked));
            if (catalog == null) throw new ArgumentNullException(nameof(catalog));
            if (facts == null) throw new ArgumentNullException(nameof(facts));

            var w = catalog.WrapAt(tracked.Guide, tracked.CurrentIndex);

            if (w == null)
                return new QuestFocus(tracked.Guide, tracked.CurrentStep, tracked.CurrentIndex, null, null);

            // The only extra evaluation. The bound guide has the wrapper's repeat (so the wrapper's run start), no gates, and a manual complete
            // that never fires, so neither the inner guide's own history nor its completion comes into it.
            var sub = QuestTrackerEvaluator.Evaluate(w.Bound, facts, latchedComplete: false, includeEarnsStamp);

            // Parts only: the one the player chose is the current one while it is open.
            if (w.AnyOrder)
                sub = WithChosen(sub, facts.ChosenPart(w.Wrapper.Id, w.Wrapper.Steps[w.StepIndex].Id));

            // No current sub-step (every one done, but the wrapper step is not): fall back to the wrapper step itself.
            return sub.CurrentIndex >= 0
                ? new QuestFocus(w.Bound, sub.CurrentStep, sub.CurrentIndex, w, sub)
                : new QuestFocus(tracked.Guide, tracked.CurrentStep, tracked.CurrentIndex, w, sub);
        }

        /// <summary>
        /// <paramref name="parts"/> with the chosen part as its only Current one. Unchanged when there is no choice, the id names no part (a reload
        /// removed it), the part is done, or it is current already.
        /// </summary>
        private static QuestEvaluation WithChosen(QuestEvaluation parts, string partId)
        {
            if (partId == null || parts.CurrentIndex < 0)
                return parts;

            for (var k = 0; k < parts.Steps.Count; k++)
            {
                if (!string.Equals(parts.Guide.Steps[k].Id, partId, StringComparison.Ordinal))
                    continue;

                if (k == parts.CurrentIndex || parts.Steps[k].State == QuestStepState.Done)
                    break;

                var steps = new List<QuestTrackerStepView>(parts.Steps);
                steps[parts.CurrentIndex] = steps[parts.CurrentIndex] with { State = QuestStepState.Todo };
                steps[k] = steps[k] with { State = QuestStepState.Current };
                return new QuestEvaluation(parts.Guide, parts.Flags, k, parts.AvailableAtUnix, steps, parts.Started);
            }

            return parts;
        }
    }
}
