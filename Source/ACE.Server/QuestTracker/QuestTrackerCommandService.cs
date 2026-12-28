using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ACE.Server.QuestTracker
{
    /// <summary>Everything the /quest subcommands read or do outside themselves, so they run without a Player in tests. Production wiring: Player_QuestTracker.cs.</summary>
    public sealed class QuestTrackerCommandEnvironment
    {
        public IQuestTrackerFacts Facts { get; init; }

        public Func<string> ReadPrimary { get; init; }

        public Action<string> WritePrimary { get; init; }

        /// <summary>One chat line to the player.</summary>
        public Action<string> Say { get; init; }

        /// <summary>Asks the web tracker feed (when there is one) to resend. Null for a desktop player.</summary>
        public Action ResyncFeed { get; init; }

        /// <summary>The player's web tracker session, so a command acts as its window does. Null without one.</summary>
        public QuestTrackerFeed Web { get; init; }

        public Func<bool> Enabled { get; init; } = QuestTrackerReplies.IsEnabled;

        public Func<QuestGuideCatalog> Catalog { get; init; } = () => QuestGuideCatalog.Current;

        /// <summary>Warms the world quest rows a cooldown reads; false while they load.</summary>
        public Func<IEnumerable<string>, bool> EnsureWorldQuests { get; init; } = _ => true;

        public Func<uint> NowUnix { get; init; }

        public QuestRerollHistory Rerolls { get; init; } = new QuestRerollHistory();

        /// <summary>The player's landblock (the high half of the cell), or null when unknown. Used to refuse tracking an area-bound guide from outside its area.</summary>
        public Func<ushort?> Landblock { get; init; } = () => null;

        /// <summary>The one writer of derived registry rows (Player.ApplyQuestTrackerDetectorWrites): a step mark is written and removed through it. Null refuses every mark.</summary>
        public Action<IReadOnlyList<DetectorWrite>> ApplyWrites { get; init; }

        public Func<double> Rng { get; init; } = () => ACE.Common.ThreadSafeRandom.Next(0.0f, 1.0f);
    }

    /// <summary>Why a guide cannot be tracked from where the player stands (see <see cref="QuestTrackerCommandService.CheckTrackable"/>).</summary>
    public enum TrackRefusalKind
    {
        None,
        NotInArea,
        Locked,
        OutOfSeason,
    }

    /// <summary>The verdict of <see cref="QuestTrackerCommandService.CheckTrackable"/>: the kind, and the chat line for a refusal (null when allowed).</summary>
    public readonly record struct TrackCheck(TrackRefusalKind Kind, string Line);

    /// <summary>The /quest subcommands (design 2.4). Each evaluates on demand, so a desktop player with no tracker object works.</summary>
    public static class QuestTrackerCommandService
    {
        /// <summary>The chat line limit the client shows without clipping.</summary>
        public const int MaxLine = 250;

        public const string Usage = "Usage: /quest track <id or title>, /quest untrack, /quest next, /quest random, /quest done, /quest mark <n>, /quest unmark <n>, /quest log [page]";

        public const int MaxListed = 5;

        /// <summary>What /quest random and the web Random op tell the player when nothing can be picked.</summary>
        public const string NoEligibleLine = "No eligible quest right now.";

        /// <summary>What the web RandomFiltered op says when no quest the picker could offer matches the search text and reward mask.</summary>
        public const string NoFilteredLine = "No quest near your level matches that filter.";

        public const string StillLoadingLine = "Quest data is still loading. Try again in a moment.";

        /// <summary>Appended while the world quest rows load: cooldowns and availability read as unknown until they are in.</summary>
        public const string LoadingNote = " (quest data still loading)";

        public static void Run(QuestTrackerCommandEnvironment env, string sub, string arg)
        {
            if (!env.Enabled())
            {
                env.Say("The quest tracker is turned off.");
                return;
            }

            switch ((sub ?? "").ToLowerInvariant())
            {
                case "track": Track(env, arg); break;
                case "untrack": Untrack(env); break;
                case "next": Next(env); break;
                case "random": Random(env); break;
                case "done": Done(env); break;
                case "mark": Mark(env, arg, unmark: false); break;
                case "unmark": Mark(env, arg, unmark: true); break;
                case "log": Log(env, arg); break;
                default: env.Say(Usage); break;
            }
        }

        public static void Track(QuestTrackerCommandEnvironment env, string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                env.Say("Usage: /quest track <id or title>");
                return;
            }

            var matches = QuestGuideLookup.Matches(env.Catalog(), text);

            if (matches.Count == 0)
            {
                env.Say(Clip($"No quest matches '{text.Trim()}'. Try /quest log."));
                return;
            }

            if (matches.Count > 1)
            {
                var shown = string.Join(", ", matches.Take(MaxListed).Select(g => $"{g.Title} [{g.Id}]"));
                var more = matches.Count > MaxListed ? $" and {matches.Count - MaxListed} more" : "";
                env.Say(Clip($"{matches.Count} quests match '{text.Trim()}': {shown}{more}. Be more specific."));
                return;
            }

            var check = CheckTrackable(matches[0], env.Catalog(), env.Facts, env.ReadPrimary(), env.Landblock());

            if (check.Kind != TrackRefusalKind.None)
            {
                env.Say(check.Line);
                return;
            }

            if (env.Web?.ShowKillTask(env.Catalog(), matches[0].Id, out var refusal) == true)
            {
                env.Say(refusal ?? Clip($"Tracking: {matches[0].Title}. It is a kill task, shown in your Kill Tasks window."));
                return;
            }

            env.WritePrimary(QuestTrackerPrimary.Format(matches[0].Id));
            env.ResyncFeed?.Invoke();
            env.Say(Clip($"Tracking: {matches[0].Title}. /quest next shows your steps."));
        }

        /// <summary>
        /// The rule behind every Track refusal, with its kind, so a caller that wants a code and not a sentence (the /test track verb) reads the
        /// same decision the chat command makes. Order is area, then Locked, then season (the web op says the same). The chat line is unchanged.
        /// </summary>
        public static TrackCheck CheckTrackable(QuestGuide guide, QuestGuideCatalog catalog, IQuestTrackerFacts facts, string primary, ushort? landblock)
        {
            if (guide.UntrackOnLeave != null && landblock is ushort lb && QuestTrackerLeave.HasLeft(guide, lb))
                return new TrackCheck(TrackRefusalKind.NotInArea, Clip(CannotTrackHere(guide)));

            var latchedDoneId = QuestPrerequisites.LatchedDoneId(primary);

            if (QuestPrerequisites.RefusalLine(guide, catalog, facts, latchedDoneId) is string locked)
                return new TrackCheck(TrackRefusalKind.Locked, locked);

            if (QuestSeason.TrackRefusal(guide, catalog, facts, latchedDoneId) is string closed)
                return new TrackCheck(TrackRefusalKind.OutOfSeason, closed);

            return new TrackCheck(TrackRefusalKind.None, null);
        }

        /// <summary>The refusal for an area-bound guide asked for from outside its area.</summary>
        public static string CannotTrackHere(QuestGuide g) => $"{g.Title} can only be tracked inside its area.";

        public static void Untrack(QuestTrackerCommandEnvironment env)
        {
            env.WritePrimary(null);
            env.ResyncFeed?.Invoke();
            env.Say("No longer tracking a quest.");
        }

        /// <summary>
        /// /quest done: finishes the tracked guide whose complete condition is manual, by writing the completion latch (v1|id|done).
        /// A guide that is already complete (latched, or its own condition holds) is told so; any other guide finishes on its own
        /// when its stamps say so, and marking it done here would desync it, so it is refused. Re-tracking clears the latch (Track
        /// writes the value without it), which is how a repeat guide starts its next run.
        /// </summary>
        public static void Done(QuestTrackerCommandEnvironment env)
        {
            var latched = TryFinishManual(env.Facts, env.Catalog(), env.ReadPrimary, env.WritePrimary, out var reply);

            if (latched)
                env.ResyncFeed?.Invoke();

            env.Say(reply);
        }

        /// <summary>
        /// The one rule behind /quest done and the web Done request: latches the tracked guide when its complete is manual and it is not
        /// complete yet. Returns true when the latch was written; <paramref name="reply"/> is the chat line either way. A refusal writes nothing.
        /// </summary>
        public static bool TryFinishManual(IQuestTrackerFacts facts, QuestGuideCatalog catalog, Func<string> readPrimary, Action<string> writePrimary, out string reply)
        {
            var kind = QuestTrackerPrimary.Parse(readPrimary(), out var id, out var latched);

            if (kind == PrimaryKind.None)
            {
                reply = "You are not tracking a quest. Try /quest random or /quest track <name>.";
                return false;
            }

            var guide = kind == PrimaryKind.Quest ? catalog.Get(id) : null;

            if (guide == null)
            {
                reply = "Your tracked quest is no longer in the quest guides. /quest untrack clears it.";
                return false;
            }

            if (QuestTrackerEvaluator.Evaluate(guide, facts, latched, includeEarnsStamp: false).Complete)
            {
                reply = Clip($"{guide.Title} is already complete.");
                return false;
            }

            if (guide.Complete is not ManualCondition)
            {
                reply = Clip($"{guide.Title} finishes on its own when the quest is done. /quest next shows your steps.");
                return false;
            }

            writePrimary(QuestTrackerPrimary.Format(guide.Id, done: true));
            reply = Clip($"{guide.Title} marked complete.");
            return true;
        }

        /// <summary>
        /// /quest mark n and /quest unmark n. <paramref name="arg"/> is the step number the hint beside the step in /quest next shows
        /// (1-based: the step's position in the guide). Both go through <see cref="TryMarkStep"/> / <see cref="TryUnmarkStep"/>, which the web
        /// requests share.
        /// </summary>
        public static void Mark(QuestTrackerCommandEnvironment env, string arg, bool unmark)
        {
            var verb = unmark ? "unmark" : "mark";

            // "3" is step 3; "3b" is sub-step b of the wrapped step 3 (or part b of a step with parts).
            if (!QuestTrackerMarks.TryParseLabel(arg, out var stepIndex, out var subIndex))
            {
                env.Say($"Usage: /quest {verb} <step number>, or 3b for a sub-step (the number /quest next shows beside the step)");
                return;
            }

            var changed = unmark
                ? TryUnmarkStep(env.Facts, env.Catalog(), env.ReadPrimary, env.ApplyWrites, stepIndex, null, out var reply, subIndex)
                : TryMarkStep(env.Facts, env.Catalog(), env.ReadPrimary, env.ApplyWrites, stepIndex, null, out reply, subIndex);

            if (changed)
                env.ResyncFeed?.Invoke();

            env.Say(reply);
        }

        /// <summary>
        /// The one rule behind /quest mark and the web MarkStep request: ticks step <paramref name="stepIndex"/> (zero-based) of the tracked
        /// guide done by hand. Accepted only for the tracked guide (a non-null <paramref name="questId"/>, the web client's, must also name
        /// it: a mismatch is a stale click), only for a markable step (optional, or flagged bypassable) that is not already done, is
        /// revealed and is reachable (<see cref="QuestTrackerMarks.CanMark"/>), and only while the guide is not complete or latched.
        /// Returns true when the mark was written; <paramref name="reply"/> is the chat line either way. A refusal writes nothing.
        /// </summary>
        public static bool TryMarkStep(IQuestTrackerFacts facts, QuestGuideCatalog catalog, Func<string> readPrimary,
            Action<IReadOnlyList<DetectorWrite>> applyWrites, int stepIndex, string questId, out string reply, int subIndex = -1)
        {
            if (!TrackedGuide(catalog, readPrimary, questId, out var guide, out var latched, out reply))
                return false;

            if (applyWrites == null)
            {
                reply = "Step marks are not available right now.";
                return false;
            }

            var ev = QuestTrackerEvaluator.Evaluate(guide, facts, latched, includeEarnsStamp: false);

            // The guide and evaluation the mark rules run on: the tracked guide itself, or (a sub-step) the bound guide of its wrapped current step.
            var target = guide;
            var tev = ev;
            var index = stepIndex;
            var label = (stepIndex + 1).ToString();

            if (subIndex >= 0)
            {
                label = QuestTrackerMarks.SubLabel(stepIndex, subIndex);

                if (ev.Complete)
                {
                    reply = Clip($"{guide.Title} is already complete.");
                    return false;
                }

                if (!TryResolveSub(guide, ev, catalog, facts, stepIndex, label, out var wrap, out var sub, out reply))
                    return false;

                target = wrap.Bound;
                tev = sub;
                index = subIndex;
            }

            var n = label;

            switch (QuestTrackerMarks.CanMark(target, tev, index))
            {
                case MarkVerdict.Ok:
                    break;
                case MarkVerdict.NoSuchStep:
                    reply = Clip($"{guide.Title} has no step {n}.");
                    return false;
                case MarkVerdict.Complete:
                    reply = Clip($"{guide.Title} is already complete.");
                    return false;
                case MarkVerdict.NotMarkable:
                    // A manual step is never ticked by doing something: it is passed once a later step is done.
                    reply = Clip(target.Steps[index].Done is ManualCondition
                        ? $"Step {n} cannot be marked by hand. It is passed once a later step is done."
                        : $"Step {n} cannot be marked by hand. It is ticked when you do it.");
                    return false;
                case MarkVerdict.Hidden:
                    reply = Clip($"Step {n} is not revealed yet.");
                    return false;
                case MarkVerdict.AlreadyDone:
                    reply = Clip($"Step {n} is already done.");
                    return false;
                case MarkVerdict.AlreadySkipped:
                    reply = Clip($"Step {n} is already skipped. Undo with /quest unmark {n}.");
                    return false;
                default:
                    reply = Clip($"Step {n} is not available yet. Finish the steps before it first.");
                    return false;
            }

            applyWrites(new[] { QuestTrackerMarks.MarkWrite(target, facts, index) });

            // The writer reports nothing, and QuestManager.Update is a silent no-op for a mule or a PvP template: believe the registry, not the call.
            if (!QuestTrackerMarks.Held(target, facts, QuestTrackerEvaluator.RunStart(target, facts), index))
            {
                reply = Clip($"Step {n} could not be marked.");
                return false;
            }

            // A guided step is skipped, not finished: say so, because the step does not tick.
            reply = Clip((tev.Steps[index].Flags & QuestStepFlags.Guided) != 0
                ? $"Skipped step {n}: {target.Steps[index].Text}"
                : $"Marked step {n} done: {target.Steps[index].Text}");
            return true;
        }

        /// <summary>
        /// v10 ChoosePart: the part the player wants the pin and the route on. Accepted when <paramref name="questId"/> names the tracked quest, the step is its
        /// current step, that step has parts and the part is open; then <paramref name="choice"/> is what the player keeps. Writes nothing and has no reply line:
        /// there is no chat command for it, and a refused click is answered by the tracker update alone.
        /// </summary>
        public static bool TryChoosePart(IQuestTrackerFacts facts, QuestGuideCatalog catalog, Func<string> readPrimary, int stepIndex, int partIndex, string questId,
            out QuestPartChoice choice)
        {
            choice = null;

            if (!TrackedGuide(catalog, readPrimary, questId ?? "", out var guide, out var latched, out _))
                return false;

            var ev = QuestTrackerEvaluator.Evaluate(guide, facts, latched, includeEarnsStamp: false);

            if (stepIndex != ev.CurrentIndex)
                return false;

            var wrap = catalog.WrapAt(guide, stepIndex);

            if (wrap == null || !wrap.AnyOrder || partIndex < 0 || partIndex >= wrap.Bound.Steps.Count)
                return false;

            var parts = QuestTrackerEvaluator.Evaluate(wrap.Bound, facts, latchedComplete: false, includeEarnsStamp: false);

            if (parts.Steps[partIndex].State == QuestStepState.Done)
                return false;

            choice = new QuestPartChoice(guide.Id, guide.Steps[stepIndex].Id, wrap.Bound.Steps[partIndex].Id);
            return true;
        }

        /// <summary>
        /// The wrapped step a sub-step mark addresses (the caller has already refused a complete guide). The sub-step must belong to the tracked guide's CURRENT step (the only step whose sub-steps are
        /// evaluated and sent, D4), and that step must carry a bound guide; anything else is the NoSuchStep reply. The evaluation is the one the pin,
        /// Nav and the wire read (<see cref="QuestTrackerFocus"/>), so a mark can never address a sub-step the player is not shown.
        /// </summary>
        private static bool TryResolveSub(QuestGuide guide, QuestEvaluation ev, QuestGuideCatalog catalog, IQuestTrackerFacts facts, int stepIndex, string label,
            out QuestGuideWrap wrap, out QuestEvaluation sub, out string reply)
        {
            wrap = null;
            sub = null;
            reply = null;

            if (stepIndex < 0 || stepIndex != ev.CurrentIndex || catalog.WrapAt(guide, stepIndex) == null)
            {
                reply = Clip($"{guide.Title} has no step {label}.");
                return false;
            }

            var focus = QuestTrackerFocus.Of(ev, catalog, facts, includeEarnsStamp: false);
            wrap = focus.Wrap;
            sub = focus.Sub;
            return true;
        }

        /// <summary>
        /// The undo of <see cref="TryMarkStep"/>: removes the player's own mark from a step. Same guide rules (the tracked guide, a matching
        /// <paramref name="questId"/> when given, not complete or latched), and only while the step is marked in this run and its own
        /// condition does not also hold (then it is done by itself and the mark changes nothing). Returns true when the mark was removed.
        /// </summary>
        public static bool TryUnmarkStep(IQuestTrackerFacts facts, QuestGuideCatalog catalog, Func<string> readPrimary,
            Action<IReadOnlyList<DetectorWrite>> applyWrites, int stepIndex, string questId, out string reply, int subIndex = -1)
        {
            if (!TrackedGuide(catalog, readPrimary, questId, out var guide, out var latched, out reply))
                return false;

            if (applyWrites == null)
            {
                reply = "Step marks are not available right now.";
                return false;
            }

            var label = subIndex >= 0 ? QuestTrackerMarks.SubLabel(stepIndex, subIndex) : (stepIndex + 1).ToString();
            var n = label;

            if (stepIndex < 0 || stepIndex >= guide.Steps.Count || stepIndex >= QuestTrackerWire.MaxSteps)
            {
                reply = Clip($"{guide.Title} has no step {n}.");
                return false;
            }

            var ev = QuestTrackerEvaluator.Evaluate(guide, facts, latched, includeEarnsStamp: false);

            if (ev.Complete)
            {
                reply = Clip($"{guide.Title} is already complete.");
                return false;
            }

            // The guide and evaluation the rules run on: the tracked guide itself, or (a sub-step) the bound guide of its wrapped current step.
            var target = guide;
            var tev = ev;
            var index = stepIndex;

            if (subIndex >= 0)
            {
                if (!TryResolveSub(guide, ev, catalog, facts, stepIndex, label, out var wrap, out var sub, out reply))
                    return false;

                if (subIndex >= wrap.Bound.Steps.Count)
                {
                    reply = Clip($"{guide.Title} has no step {n}.");
                    return false;
                }

                target = wrap.Bound;
                tev = sub;
                index = subIndex;
            }

            if (!QuestTrackerMarks.Held(target, facts, QuestTrackerEvaluator.RunStart(target, facts), index))
            {
                reply = Clip($"Step {n} is not marked.");
                return false;
            }

            if (QuestTrackerEvaluator.OwnConditionHolds(target, facts, index))
            {
                reply = Clip($"Step {n} is done on its own, so there is nothing to unmark.");
                return false;
            }

            // Held but not Marked: a later required step is done by itself, so this step stays done by carry and the mark changes nothing.
            if ((tev.Steps[index].Flags & QuestStepFlags.Marked) == 0)
            {
                reply = Clip($"Step {n} is done without the mark, so there is nothing to unmark.");
                return false;
            }

            applyWrites(new[] { QuestTrackerMarks.UnmarkWrite(target, index) });

            if (QuestTrackerMarks.Held(target, facts, QuestTrackerEvaluator.RunStart(target, facts), index))
            {
                reply = Clip($"Step {n} could not be unmarked.");
                return false;
            }

            reply = Clip((tev.Steps[index].Flags & QuestStepFlags.Guided) != 0
                ? $"Restored step {n}: {target.Steps[index].Text}"
                : $"Unmarked step {n}: {target.Steps[index].Text}");
            return true;
        }

        /// <summary>The guide the mark rules act on: the tracked one (and the one a web click names, when it names one).</summary>
        private static bool TrackedGuide(QuestGuideCatalog catalog, Func<string> readPrimary, string questId, out QuestGuide guide, out bool latched, out string reply)
        {
            guide = null;
            latched = false;
            var kind = QuestTrackerPrimary.Parse(readPrimary(), out var id, out latched);

            if (kind == PrimaryKind.None)
            {
                reply = "You are not tracking a quest. Try /quest random or /quest track <name>.";
                return false;
            }

            guide = kind == PrimaryKind.Quest ? catalog.Get(id) : null;

            if (guide == null)
            {
                reply = "Your tracked quest is no longer in the quest guides. /quest untrack clears it.";
                return false;
            }

            if (questId != null && !string.Equals(questId, guide.Id, StringComparison.OrdinalIgnoreCase))
            {
                reply = Clip($"You are tracking {guide.Title} now. That step belongs to a different quest.");
                return false;
            }

            reply = null;
            return true;
        }

        public static void Next(QuestTrackerCommandEnvironment env)
        {
            foreach (var line in NextLines(env))
                env.Say(line);
        }

        public static List<string> NextLines(QuestTrackerCommandEnvironment env)
        {
            var kind = QuestTrackerPrimary.Parse(env.ReadPrimary(), out var id, out var latched);

            if (kind == PrimaryKind.None)
                return new List<string> { "You are not tracking a quest. Try /quest random or /quest track <name>." };

            var catalog = env.Catalog();
            var guide = kind == PrimaryKind.Quest ? catalog.Get(id) : null;

            if (guide == null)
                return new List<string> { "Your tracked quest is no longer in the quest guides. /quest untrack clears it." };

            var warm = env.EnsureWorldQuests(guide.WarmStamps);

            if (latched && !QuestTrackerEvaluator.LatchStands(guide, latched, env.Facts))
            {
                env.WritePrimary(QuestTrackerPrimary.Format(guide.Id));
                latched = false;
            }

            var ev = QuestTrackerEvaluator.Evaluate(guide, env.Facts, latched);

            if (ev.Complete && !latched && (warm || !QuestTrackerEvaluator.MayBeANewRun(guide, env.Facts)))
                env.WritePrimary(QuestTrackerPrimary.Format(guide.Id, done: true));

            var lines = new List<string>();
            var head = guide.Title;

            if (ev.Complete)
                head += " (complete)";

            if (ev.Cooldown)
                head += $" - available again in {Remaining(ev.AvailableAtUnix, env.NowUnix())}";

            lines.Add(Clip(head));

            // A complete guide (its own stamps, or the done latch) is never "not open yet": the note is about a quest that has not been done.
            if (!ev.Complete && QuestPrerequisites.NotOpenYetLine(guide, catalog, env.Facts, latched ? guide.Id : null) is string notOpen)
                lines.Add(notOpen);
            else if (QuestSeason.NextNote(guide, catalog, env.Facts, ev.Started, ev.Complete) is string seasonNote)
                lines.Add(seasonNote); // Locked wins the wording: it names something the player can do now.

            // The sub-steps of a wrapped CURRENT step, or its parts (D4: the only one evaluated), from the same focus the pin and the wire read.
            var focus = ev.CurrentIndex >= 0 ? QuestTrackerFocus.Of(ev, catalog, env.Facts, includeEarnsStamp: true) : null;

            for (var i = 0; i < ev.Steps.Count; i++)
            {
                var view = ev.Steps[i];

                if (view.State == QuestStepState.Hidden)
                    continue;

                // The number is the step's position in the guide: the one /quest mark and /quest unmark take.
                lines.Add(StepLine(view, "", "", (i + 1).ToString()));

                if (i == ev.CurrentIndex && focus?.Wrap != null)
                {
                    for (var k = 0; k < focus.Sub.Steps.Count; k++)
                    {
                        var subView = focus.Sub.Steps[k];

                        if (subView.State != QuestStepState.Hidden)
                        {
                            var label = QuestTrackerMarks.SubLabel(i, k);
                            lines.Add(StepLine(subView, "    ", label + " ", label));
                        }
                    }
                }
            }

            if (!warm)
                lines.Add(LoadingNote.TrimStart());

            return lines;
        }

        /// <summary>One /quest next line for a step (or a sub-step): <paramref name="indent"/>, the state box, <paramref name="labelPrefix"/> (the sub-step's "3b "), the text and its hints. <paramref name="number"/> is what /quest mark takes.</summary>
        private static string StepLine(QuestTrackerStepView view, string indent, string labelPrefix, string number)
        {
            var mark = view.State switch { QuestStepState.Done => "[x]", QuestStepState.Current => "[>]", _ => "[ ]" };
            var sb = new StringBuilder(indent).Append(mark).Append(' ').Append(labelPrefix).Append(view.Text);

            if ((view.Flags & QuestStepFlags.Counter) != 0)
                sb.Append($" ({view.Have}/{view.Need})");

            if ((view.Flags & QuestStepFlags.Optional) != 0)
                sb.Append(" (optional)");

            // Retail chat has no icons: the web tracker's stamp icon is this short marker here.
            if ((view.Flags & QuestStepFlags.EarnsStamp) != 0)
                sb.Append(" (stamp)");

            if ((view.Flags & QuestStepFlags.Markable) != 0)
                sb.Append((view.Flags & QuestStepFlags.Guided) != 0
                    ? $" (skip with /quest mark {number})"
                    : $" (mark with /quest mark {number})");
            else if ((view.Flags & QuestStepFlags.Marked) != 0)
                sb.Append((view.Flags & QuestStepFlags.Guided) != 0
                    ? $" (skipped; undo with /quest unmark {number})"
                    : $" (marked; undo with /quest unmark {number})");

            return Clip(sb.ToString());
        }

        public static void Random(QuestTrackerCommandEnvironment env)
        {
            var catalog = env.Catalog();

            env.Web?.EndOfferWait();

            var tasks = KillTaskCatalog.Of(catalog);
            var stamps = QuestTrackerFeed.DistinctCooldownStamps(catalog.Guides).Union(tasks.WorldStamps, StringComparer.OrdinalIgnoreCase).ToList();

            if (!env.EnsureWorldQuests(stamps))
            {
                env.Say(StillLoadingLine);
                return;
            }

            // This command answers now: a web Random still waiting on the rows would pick again after it.
            env.Web?.CancelPendingRandom();

            QuestTrackerPrimary.Parse(env.ReadPrimary(), out var primaryId);

            var pick = QuestRandomPicker.Pick(catalog.Guides, env.Facts, primaryId, env.Rerolls.Snapshot(), env.Rng,
                QuestRandomPicker.AnyAreaBound(catalog.Guides) ? env.Landblock() : null, env.Web?.RandomAccepts(catalog), tasks);

            // A v9 web session is offered the pick and accepts it itself: nothing is written or listed here.
            var offer = env.Web?.OffersRandom == true;
            var asKillTask = !offer && env.Web?.TakeRandomPick(catalog, pick) == true;

            if (pick == null)
            {
                env.Say(NoEligibleLine);
                return;
            }

            env.Rerolls.Add(pick.Id);

            if (offer)
            {
                env.Web.OfferRandom(catalog, pick);
                env.Say(OfferLine(pick));
                return;
            }

            if (asKillTask)
            {
                env.Say(KillTaskPickLine(pick));
                return;
            }

            env.WritePrimary(QuestTrackerPrimary.Format(pick.Id));
            env.ResyncFeed?.Invoke();

            env.Say(Clip($"Random quest: {pick.Title}{RandomNote(pick)}. /quest random again to reroll; /quest next shows your steps."));
        }

        /// <summary>The chat line for /quest random in a v9 web session.</summary>
        public static string OfferLine(QuestGuide g) => Clip($"Random quest: {g.Title}{RandomNote(g)}. Accept it in the Random quest box.");

        /// <summary>The chat line for a Random that picked a kill task in a v8 web session.</summary>
        public static string KillTaskPickLine(QuestGuide g) => Clip($"Random quest: {g.Title}. It is in the Kill Tasks window.");

        /// <summary>The bracket after the title of a random pick: the recommended level or range, else the level gate; then the group mark.</summary>
        internal static string RandomNote(QuestGuide g)
        {
            var rec = g.Level?.Recommended;
            var min = g.Level?.Min;
            var max = g.Level?.Max;

            var levels = rec != null
                ? g.Level.RecommendedMax is int top ? $"recommended levels {rec}-{top}" : $"recommended level {rec}"
                : min == null ? null : max == null ? $"level {min}+" : $"level {min}-{max}";

            var note = string.Join(", ", new[] { levels, g.NeedsGroup ? "group quest" : null }.Where(p => p != null));

            return note.Length == 0 ? "" : $" ({note})";
        }

        public static void Log(QuestTrackerCommandEnvironment env, string arg)
        {
            var page = 1;

            if (!string.IsNullOrWhiteSpace(arg) && (!int.TryParse(arg.Trim(), out page) || page < 1))
            {
                env.Say("Usage: /quest log [page]");
                return;
            }

            var catalog = env.Catalog();

            var warm = env.EnsureWorldQuests(QuestTrackerFeed.DistinctCooldownStamps(catalog.Guides));
            QuestTrackerPrimary.Parse(env.ReadPrimary(), out var primaryId, out var primaryDone);

            var view = QuestTrackerLog.BuildPage(catalog.Guides, env.Facts, primaryId, page - 1, primaryDone: primaryDone);

            if (view.Entries.Count == 0)
            {
                env.Say("There are no quest guides.");
                return;
            }

            env.Say($"Quest log, page {view.Page + 1} of {view.Pages}:{(warm ? "" : LoadingNote)}");

            foreach (var e in view.Entries)
                // A finished guide reads "done" even when its prerequisite is gone: it is not locked to the player (Track still refuses a re-run).
            {
                var guide = catalog.Get(e.QuestId);
                var complete = (e.Flags & QuestLogFlags.Complete) != 0;

                // Locked wins over season (it names something the player can do now); a finished guide reads "done" whatever its gates say.
                var needs = complete ? null : QuestPrerequisites.LogNeeds(guide, catalog, env.Facts, primaryDone ? primaryId : null);
                var season = needs != null || complete ? null : QuestSeason.LogState(guide, catalog, env.Facts, (e.Flags & QuestLogFlags.Started) != 0, complete);
                env.Say(LogLine(e, needs, season));
            }
        }

        /// <param name="lockedNeeds">Non-null when the guide is Locked (design 4.1): the state word is then "locked (needs X)".</param>
        /// <param name="seasonState">Non-null when the guide is out of season (<see cref="QuestSeason.LogState"/>): the state word, after Locked and after done.</param>
        public static string LogLine(QuestLogEntryView e, string lockedNeeds = null, string seasonState = null)
        {
            var state = lockedNeeds != null ? $"locked (needs {lockedNeeds})"
                : (e.Flags & QuestLogFlags.Complete) != 0 ? "done"
                : seasonState != null ? seasonState
                : (e.Flags & QuestLogFlags.Cooldown) != 0 ? "cooldown"
                : (e.Flags & QuestLogFlags.Started) != 0 ? "started"
                : (e.Flags & QuestLogFlags.Eligible) != 0 ? "available"
                : "locked";

            var levels = e.LevelMin == 0 ? "" : e.LevelMax == 0 ? $" L{e.LevelMin}+" : $" L{e.LevelMin}-{e.LevelMax}";
            var mark = (e.Flags & QuestLogFlags.Primary) != 0 ? "*" : "-";
            var ex = (e.Flags & QuestLogFlags.Exclusive) != 0 ? " [DW]" : "";

            return Clip($"{mark} {e.Title} [{e.QuestId}]{levels}{ex} {state}");
        }

        /// <summary>"2h 5m", "5m", or "under a minute".</summary>
        public static string Remaining(uint availableAtUnix, uint nowUnix)
        {
            var secs = (long)availableAtUnix - nowUnix;

            if (secs < 60)
                return "under a minute";

            var d = secs / 86400;
            var h = secs % 86400 / 3600;
            var m = secs % 3600 / 60;

            if (d > 0)
                return $"{d}d {h}h";

            return h > 0 ? $"{h}h {m}m" : $"{m}m";
        }

        public static string Clip(string s) => s.Length <= MaxLine ? s : s.Substring(0, MaxLine - 3) + "...";
    }
}
