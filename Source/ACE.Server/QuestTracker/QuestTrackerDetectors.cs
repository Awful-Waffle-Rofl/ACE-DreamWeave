using System;
using System.Collections.Generic;
using System.Linq;

namespace ACE.Server.QuestTracker
{
    /// <summary>What just happened to a player that a guide's detector steps may care about.</summary>
    public abstract record DetectorTrigger
    {
        private protected DetectorTrigger() { }

        /// <summary>The player earned kill credit for a creature of this wcid.</summary>
        public sealed record Kill(int Wcid) : DetectorTrigger;

        /// <summary>The player stands in this landblock, in this realm (Position.RealmID: every instance of a realm is the same realm).</summary>
        public sealed record Enter(ushort Landblock, int Realm) : DetectorTrigger;

        /// <summary>The player handed this item wcid to this npc wcid.</summary>
        public sealed record HandIn(int ItemWcid, int NpcWcid) : DetectorTrigger;

        /// <summary>The player used (talked to) a creature of this npc wcid, standing in this realm (Position.RealmID).</summary>
        public sealed record Talk(int NpcWcid, int Realm) : DetectorTrigger;

        /// <summary>
        /// Something a plain step reads may have changed (an item, a stamp, the place): latch every step whose own condition holds (see PlanLatches for which gate applies)
        /// now. The planner reads the facts; the trigger carries nothing.
        /// </summary>
        public sealed record Observe : DetectorTrigger;
    }

    /// <summary>
    /// One registry write the detector planner asks for: <see cref="Stamp"/> is a QuestGuide.DetectorStamp name. EraseFirst removes the
    /// row before the write (a stale row from an earlier run); Update false means erase only (a re-tracked guide's run is dropped).
    /// </summary>
    public readonly record struct DetectorWrite(string Stamp, bool EraseFirst, bool Update = true);

    /// <summary>
    /// The pure half of the quest tracker's server-side step detection (Player_QuestTracker.cs is the other half). Nothing here reads
    /// a Player, a clock or a static: a guide, the character's facts and a trigger go in, a list of registry writes comes out.
    ///
    /// REACHABILITY. A detector writes only for a step that is not done and that no required step before it blocks. Without this gate
    /// carry-forward would mark earlier steps done from a later step's incidental event (a landblock crossed on the way, a kill that
    /// happens to match). A required MANUAL step does not block: its own condition can never hold, so it is passed only when a later
    /// step is done, and a gate that waited for it would stop every detector behind it from ever firing. An optional step never blocks, and
    /// neither does a required step the guide flags bypassable (a player may legitimately skip past it, for example by lockpicking past a key);
    /// such a step still shows as current until it, or a later step, is done. Only this gate changes.
    ///
    /// LATCHES. A step with no detector leaf (a stamp, a counter, an item, or an allOf / anyOf of those) keeps a row of its own too: when the
    /// planner is asked to observe (an item or stamp changed, the place was checked) it writes <see cref="QuestGuide.LatchStamp"/> for every
    /// step whose own condition holds (see PlanLatches for the gate), and the evaluator counts that row, held in this run, as done. A key that is picked up and then
    /// used, or a stamp that a later hand-in erases, therefore leaves its step done and the detectors behind it still fire. A kill beside
    /// an item (anyOf) latches the item half on its own row and keeps counting its kill (KillStillCounts).
    ///
    /// RUNS. A derived row older than the run start (QuestTrackerEvaluator.RunStart: repeat.resetOn, or the repeat-run rule) is stale:
    /// it is erased first and the write starts it again (a kill counter restarts at 1).
    /// </summary>
    public static class QuestTrackerDetectors
    {
        private static readonly IReadOnlyList<DetectorWrite> None = Array.Empty<DetectorWrite>();

        /// <summary>
        /// The writes <paramref name="trigger"/> earns for <paramref name="guide"/>, the player's primary guide. Empty when the guide is
        /// latched or complete, when no step's detector matches, or when no matching step is reachable. enter, handIn and talk rows are written
        /// once per run; a kill row is incremented on every matching kill.
        /// </summary>
        public static IReadOnlyList<DetectorWrite> Plan(QuestGuide guide, IQuestTrackerFacts facts, bool latched, DetectorTrigger trigger)
        {
            if (guide == null || facts == null || trigger == null || QuestTrackerEvaluator.LatchStands(guide, latched, facts))
                return None;

            if (trigger is DetectorTrigger.Observe)
                return PlanLatches(guide, facts);

            if (guide.DetectorStamps.Count == 0)
                return None;

            var candidates = Candidates(guide, trigger);

            if (candidates.Count == 0)
                return None;

            var ev = QuestTrackerEvaluator.Evaluate(guide, facts, includeEarnsStamp: false);

            if (ev.Complete)
                return None;

            var runStart = QuestTrackerEvaluator.RunStart(guide, facts);
            var writes = new List<DetectorWrite>();

            foreach (var i in candidates)
            {
                if (!Reachable(guide, ev, i) && !KillStillCounts(guide, facts, ev, i))
                    continue;

                var stamp = guide.DetectorStamp(i);
                var held = facts.HasQuest(stamp);
                var stale = held && facts.GetQuestLastSolvedUnix(stamp) < runStart;

                // enter, handIn and talk are marks: already held in this run, nothing to do. A kill counts every time.
                if (held && !stale && QuestGuide.DetectorOf(guide.Steps[i].Done) is not KillCondition)
                    continue;

                writes.Add(new DetectorWrite(stamp, stale));
            }

            return writes;
        }

        /// <summary>
        /// <see cref="Plan"/> for the tracked guide, then <see cref="Plan"/> for the bound guide of every wrapped step (<see cref="QuestGuideWrap.Bound"/>)
        /// whose wrapper step is <see cref="Reachable"/> in ONE evaluation of the wrapper. The wrapper's own writes come first. A sub-step's
        /// row is named for the bound guide (<c>QuestTracker:&lt;wrapper&gt;/&lt;step&gt;:&lt;innerStep&gt;</c>), never for the inner guide, so the inner
        /// guide's own history is untouched. Nothing for a sub-step when the wrapper is latched or complete. A guide with no wrapped step costs nothing extra.
        /// </summary>
        public static IReadOnlyList<DetectorWrite> PlanTracked(QuestGuide guide, QuestGuideCatalog catalog, IQuestTrackerFacts facts, bool latched, DetectorTrigger trigger)
        {
            var own = Plan(guide, facts, latched, trigger);

            if (guide == null || catalog == null || facts == null || trigger == null)
                return own;

            var wraps = catalog.WrapsOf(guide);

            if (wraps.Count == 0 || QuestTrackerEvaluator.LatchStands(guide, latched, facts))
                return own;

            var ev = QuestTrackerEvaluator.Evaluate(guide, facts, includeEarnsStamp: false);

            if (ev.Complete)
                return own;

            List<DetectorWrite> all = null;

            for (var i = 0; i < wraps.Count; i++)
            {
                if (!Reachable(guide, ev, wraps[i].StepIndex))
                    continue;

                var sub = Plan(wraps[i].Bound, facts, false, trigger);

                if (sub.Count == 0)
                    continue;

                all ??= new List<DetectorWrite>(own);
                all.AddRange(sub);
            }

            return all ?? own;
        }

        /// <summary>
        /// The latch rows to write now: for each latchable step whose own condition holds, and that no later required step already carries,
        /// the row that keeps it done.
        ///
        /// REACHABILITY HERE ONLY GATES AN OPTIONAL STEP. The evaluation this reads already counts the candidate's own condition, and a
        /// required step whose condition holds carries every earlier required step to done (a later step proves the earlier ones). So for a
        /// required step "nothing before it blocks" is always true, and it latches whenever its condition holds, an item already in the pack
        /// when the guide is tracked included; the earlier steps then read done too. An optional step carries nothing back, so an undone
        /// required step before it does block it. A row already held in this run is left; a stale one
        /// (from before the run start) is erased first. One evaluation answers the whole chain, because a step whose own condition holds
        /// counts as done for the steps behind it.
        /// </summary>
        private static IReadOnlyList<DetectorWrite> PlanLatches(QuestGuide guide, IQuestTrackerFacts facts)
        {
            if (guide.LatchStamps.Count == 0)
                return None;

            var ev = QuestTrackerEvaluator.Evaluate(guide, facts, includeEarnsStamp: false);

            if (ev.Complete)
                return None;

            var runStart = QuestTrackerEvaluator.RunStart(guide, facts);
            var writes = new List<DetectorWrite>();

            for (var i = 0; i < ev.Steps.Count; i++)
            {
                if (!guide.IsLatchable(i) || !QuestTrackerEvaluator.LatchConditionHolds(guide, facts, i) || !NothingBlocks(guide, ev, i) || CarriedByRequired(guide, ev, i))
                    continue;

                var stamp = guide.LatchStamp(i);
                var held = facts.HasQuest(stamp);

                if (held && facts.GetQuestLastSolvedUnix(stamp) >= runStart)
                    continue;

                writes.Add(new DetectorWrite(stamp, held));
            }

            return writes;
        }

        /// <summary>
        /// A kill-or-item step reads done by its item half (a held key, a latch row) but would still count this kill as a plain kill step:
        /// the kill half is unmet, the player has not ticked it by hand, no later required step carries it and nothing before it blocks.
        /// </summary>
        private static bool KillStillCounts(QuestGuide guide, IQuestTrackerFacts facts, QuestEvaluation ev, int index)
            => guide.LatchStamp(index) != guide.DetectorStamp(index)
                && NothingBlocks(guide, ev, index)
                && (guide.Steps[index].Optional || !CarriedByRequired(guide, ev, index))
                && !QuestTrackerEvaluator.DetectorHalfHolds(guide, facts, index)
                && (QuestTrackerEvaluator.IsGuided(guide, index) || !QuestTrackerMarks.Held(guide, facts, QuestTrackerEvaluator.RunStart(guide, facts), index));

        /// <summary>Some later REQUIRED step is done, so this step is done by carry whatever its own condition does. Never for parts: they carry nothing.</summary>
        private static bool CarriedByRequired(QuestGuide guide, QuestEvaluation ev, int index)
        {
            if (guide.AnyOrder)
                return false;

            for (var j = index + 1; j < ev.Steps.Count; j++)
                if (!guide.Steps[j].Optional && ev.Steps[j].State == QuestStepState.Done)
                    return true;

            return false;
        }

        /// <summary>The step indexes whose detector matches the trigger (a hand-in needs the npc too; an enter needs the guide's realm).</summary>
        private static IReadOnlyList<int> Candidates(QuestGuide guide, DetectorTrigger trigger)
        {
            switch (trigger)
            {
                case DetectorTrigger.Kill k:
                    return guide.KillSteps.TryGetValue(k.Wcid, out var kills) ? kills : Array.Empty<int>();

                case DetectorTrigger.Enter e:
                    return e.Realm == guide.Realm && guide.EnterSteps.TryGetValue(e.Landblock, out var enters) ? enters : Array.Empty<int>();

                case DetectorTrigger.HandIn h:
                {
                    if (!guide.HandInSteps.TryGetValue(h.ItemWcid, out var handIns))
                        return Array.Empty<int>();

                    var matched = new List<int>(handIns.Count);

                    foreach (var i in handIns)
                        if (QuestGuide.DetectorOf(guide.Steps[i].Done) is HandInCondition hc && hc.Npcs.Contains(h.NpcWcid))
                            matched.Add(i);

                    return matched;
                }

                case DetectorTrigger.Talk t:
                    return t.Realm == guide.Realm && guide.TalkSteps.TryGetValue(t.NpcWcid, out var talks) ? talks : Array.Empty<int>();

                default:
                    return Array.Empty<int>();
            }
        }

        /// <summary>
        /// Not done, and every required step before it is done, or manual, or flagged bypassable (see the class comment). False for a step
        /// past the wire cap. The by-hand mark rule (<see cref="QuestTrackerMarks.CanMark"/>) shares it.
        /// </summary>
        public static bool Reachable(QuestGuide guide, QuestEvaluation ev, int index)
        {
            if (index < 0 || index >= ev.Steps.Count || ev.Steps[index].State == QuestStepState.Done)
                return false;

            return NothingBlocks(guide, ev, index);
        }

        /// <summary>Every required step before <paramref name="index"/> is done, or manual, or bypassable: no earlier step holds this one back. Parts are in any order, so none ever does.</summary>
        private static bool NothingBlocks(QuestGuide guide, QuestEvaluation ev, int index)
        {
            if (index < 0 || index >= ev.Steps.Count)
                return false;

            if (guide.AnyOrder)
                return true;

            for (var j = 0; j < index; j++)
            {
                if (guide.Steps[j].Optional || guide.Steps[j].Bypassable || guide.Steps[j].Done is ManualCondition)
                    continue;

                if (ev.Steps[j].State != QuestStepState.Done)
                    return false;
            }

            return true;
        }

        /// <summary>
        /// The derived rows (detector rows and the player's step marks) to erase when the primary quest is rewritten, so that a repeat run starts clean. Two cases, both a guide the
        /// player has already finished:
        /// <list type="bullet">
        /// <item>the new value tracks a guide that evaluates complete now (re-tracking it): its step rows AND its completion row
        /// (<see cref="QuestGuide.CompletionStamp"/>) go, so the run starts clean;</item>
        /// <item>the old value was a guide's done latch and the new value is anything else (leaving a finished guide: the stamps a retail
        /// hand-in erased can no longer say it was finished). Only the step rows go: the completion row stays, because it is what keeps
        /// the guide reading Complete once it is no longer the primary. Not for an allSteps guide, whose rows are what says it was finished.</item>
        /// </list>
        /// A guide in a new run of the repeat-run rule keeps that run's rows: only rows from before the run start are listed. A finished
        /// guide in that rule's scope, tracked again with its cooldown over, also gets the run marker (<see cref="RunMarkerWrite"/>).
        /// Only rows the character holds are listed as erases, each an erase-only <see cref="DetectorWrite"/>. Pure.
        /// </summary>
        public static IReadOnlyList<DetectorWrite> RetrackErase(string oldPrimary, string newPrimary, QuestGuideCatalog catalog, IQuestTrackerFacts facts)
        {
            if (catalog == null || facts == null)
                return None;

            var rows = new List<DetectorWrite>();

            // An allSteps guide is excluded from this rule: its detector rows ARE its completion evidence (nothing else says it was finished),
            // and re-tracking it while it still evaluates complete is already covered by the second rule below.
            if (QuestTrackerPrimary.Parse(oldPrimary, out var oldId, out var oldDone) == PrimaryKind.Quest && oldDone
                && !string.Equals(oldPrimary, newPrimary, StringComparison.Ordinal)
                && catalog.Get(oldId)?.Complete is not AllStepsCondition)
                AddHeld(catalog.Get(oldId), catalog, facts, rows, includeCompletion: false);

            if (QuestTrackerPrimary.Parse(newPrimary, out var newId, out var newDone) == PrimaryKind.Quest && !newDone)
            {
                var guide = catalog.Get(newId);

                // A wrapper's bound rows count in the guard too: a wrapper whose only held rows are its sub-steps' still starts clean.
                if (guide != null
                    && (guide.DetectorStamps.Count > 0 || guide.MarkStamps.Count > 0 || guide.LatchStamps.Count > 0 || facts.HasQuest(guide.CompletionStamp) || BoundRowsPossible(guide, catalog))
                    && QuestTrackerEvaluator.Evaluate(guide, facts, includeEarnsStamp: false).Complete)
                    AddHeld(guide, catalog, facts, rows, includeCompletion: true);

                if (RunMarkerWrite(guide, facts) is DetectorWrite marker)
                    rows.Add(marker);
            }

            return rows;
        }

        /// <summary>
        /// The write that records "tracked again": for a guide in scope of the repeat-run rule, finished with its cooldown over, and not
        /// already in a new run. Null otherwise (on cooldown, never finished, a cold world row). The row carries the QuestTracker prefix,
        /// so it is no quest stamp, and has no world quest row.
        /// </summary>
        public static DetectorWrite? RunMarkerWrite(QuestGuide guide, IQuestTrackerFacts facts)
        {
            if (guide == null || facts == null || !QuestTrackerEvaluator.FinishedAndCooledDown(guide, facts, out _, out _)
                || QuestTrackerEvaluator.NewRunStart(guide, facts) != 0)
                return null;

            return new DetectorWrite(guide.RunMarkerStamp, EraseFirst: facts.HasQuest(guide.RunMarkerStamp));
        }

        /// <summary>
        /// The run marker for a sign stamp that was just written, so that a new run stays begun when content later erases the stamp.
        /// <paramref name="guide"/> is the one guide the stamp is a sign for (QuestGuideCatalog.SignGuide), tracked or not. Null when
        /// the guide was never finished, a marker after the finish is already held (one write per run), the stamp is no sign, or the
        /// finish stamp's world row is missing, not loaded or once-only. A counter above 0 is marked even while the cooldown still runs:
        /// it counts once the cooldown is over, and the marker does nothing before then.
        /// </summary>
        public static DetectorWrite? SignMarkerWrite(QuestGuide guide, IQuestTrackerFacts facts, string stamp)
        {
            var finish = guide?.RepeatFinishStamp;

            if (finish == null || facts == null || !facts.HasQuest(finish))
                return null;

            var finishedAt = facts.GetQuestLastSolvedUnix(finish);
            var marked = facts.HasQuest(guide.RunMarkerStamp);

            if (marked && facts.GetQuestLastSolvedUnix(guide.RunMarkerStamp) > finishedAt)
                return null;

            var max = facts.GetMaxSolves(finish);

            if (max == null || max.Value == 1)
                return null;

            var next = facts.GetNextSolveUnix(finish);
            var stampFrom = next is long cooledAt && cooledAt <= facts.NowUnix ? Math.Max(cooledAt, finishedAt + 1) : long.MaxValue;

            return QuestTrackerEvaluator.IsSign(guide, facts, stamp, finishedAt, stampFrom)
                ? new DetectorWrite(guide.RunMarkerStamp, EraseFirst: marked)
                : null;
        }

        /// <summary>The guide has a wrapped step whose bound guide can hold derived rows.</summary>
        private static bool BoundRowsPossible(QuestGuide guide, QuestGuideCatalog catalog)
        {
            var wraps = catalog.WrapsOf(guide);

            for (var i = 0; i < wraps.Count; i++)
            {
                var b = wraps[i].Bound;

                if (b.DetectorStamps.Count > 0 || b.LatchStamps.Count > 0 || b.MarkStamps.Count > 0)
                    return true;
            }

            return false;
        }

        private static void AddHeld(QuestGuide guide, QuestGuideCatalog catalog, IQuestTrackerFacts facts, List<DetectorWrite> rows, bool includeCompletion)
        {
            if (guide == null)
                return;

            // The player's by-hand marks are derived rows of the same run, so a clean run drops them too.
            var stamps = guide.DetectorStamps.Concat(guide.LatchStamps).Concat(guide.MarkStamps);

            // So are the rows of every bound wrapped step. The bound guide's completion row is never written, so it is never listed.
            var wraps = catalog.WrapsOf(guide);

            for (var i = 0; i < wraps.Count; i++)
            {
                var b = wraps[i].Bound;
                stamps = stamps.Concat(b.DetectorStamps).Concat(b.LatchStamps).Concat(b.MarkStamps);
            }

            if (includeCompletion)
                stamps = stamps.Concat(new[] { guide.CompletionStamp });

            // A new run of the repeat-run rule keeps its own rows: only the last run's go.
            var keepFrom = guide.Repeat?.ResetOn == null ? QuestTrackerEvaluator.NewRunStart(guide, facts) : 0;

            foreach (var stamp in stamps)
                if (facts.HasQuest(stamp) && (keepFrom == 0 || facts.GetQuestLastSolvedUnix(stamp) < keepFrom) && !rows.Exists(r => string.Equals(r.Stamp, stamp, StringComparison.OrdinalIgnoreCase)))
                    rows.Add(new DetectorWrite(stamp, EraseFirst: true, Update: false));
        }

        /// <summary>
        /// The completion row (<see cref="QuestGuide.CompletionStamp"/>) writes a primary rewrite earns. The row is what keeps a finished guide
        /// reading Complete once it is no longer the primary (the Quest Log honours the done latch for the primary only, and a retail exit
        /// portal or hand-in erases the stamps the guide read). Two cases:
        /// <list type="bullet">
        /// <item>old <c>(id, not done)</c> to new <c>(id, done)</c>, the latch transition: write the row (erasing a held one first, so its time is fresh);</item>
        /// <item>old <c>(id, done)</c> to anything other than a re-track of the same guide (<c>(id, not done)</c>, which RetrackErase's second
        /// rule clears): write the row only if the character does not hold it in this run. This covers a latch set before the row existed
        /// and a latch set by a path that bypassed the transition.</item>
        /// </list>
        /// Pure. Run it BEFORE the new primary is written and apply its writes AFTER RetrackErase's, so the two lists never fight over a row.
        /// </summary>
        public static IReadOnlyList<DetectorWrite> CompletionWrites(string oldPrimary, string newPrimary, QuestGuideCatalog catalog, IQuestTrackerFacts facts)
        {
            if (catalog == null || facts == null)
                return None;

            if (QuestTrackerPrimary.Parse(oldPrimary, out var oldId, out var oldDone) != PrimaryKind.Quest)
                return None;

            var guide = catalog.Get(oldId);

            if (guide == null)
                return None;

            var newKind = QuestTrackerPrimary.Parse(newPrimary, out var newId, out var newDone);
            var sameGuide = newKind == PrimaryKind.Quest && string.Equals(newId, oldId, StringComparison.Ordinal);
            var stamp = guide.CompletionStamp;
            var held = facts.HasQuest(stamp);

            if (!oldDone)
                return sameGuide && newDone ? new[] { new DetectorWrite(stamp, held) } : None;

            // old is the latch
            if (sameGuide)
                return None; // the same latch, or a re-track (rule 2 of RetrackErase starts a clean run)

            if (!QuestTrackerEvaluator.LatchStands(guide, true, facts))
                return None; // a new run is on: the latch is stale and the unfinished run gets no completion row

            if (held && facts.GetQuestLastSolvedUnix(stamp) >= QuestTrackerEvaluator.RunStart(guide, facts))
                return None;

            return new[] { new DetectorWrite(stamp, held) };
        }
    }
}
