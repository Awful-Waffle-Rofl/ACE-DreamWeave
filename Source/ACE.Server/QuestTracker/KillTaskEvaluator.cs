using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;

namespace ACE.Server.QuestTracker;

/// <summary>The state of a kill task row. The values are the wire's (Docs/WebClient/quest-tracker-v8.md).</summary>
public enum KillTaskState : byte
{
    Gone = 0,
    NotTaken = 1,
    InProgress = 2,
    Ready = 3,
    TurnedIn = 4,
    OnCooldown = 5,
    ReadyAgain = 6,
}

/// <summary>
/// One counter as a row lists it: the stamp that counts, what the character has, and what it needs. It names its own stamp because a status
/// need not list every counter of its task, so nothing may match it to <see cref="KillTask.Counters"/> by position.
/// </summary>
public readonly record struct KillTaskCount(string Stamp, int Have, int Need);

/// <summary>
/// StepIndex: the step to do now (turn-in, take, or current), -1 none. Counters are the task's, in its order; where any one of them will do
/// and some are held in this run, only the held ones (the species the NPC picked). TurnedInAtUnix is the last turn-in, in every state, when
/// the character's rows still say it.
/// </summary>
public readonly record struct KillTaskStatus(KillTaskState State, uint TouchedAtUnix, uint TurnedInAtUnix, uint AvailableAtUnix, int StepIndex,
    IReadOnlyList<KillTaskCount> Counters)
{
    /// <summary>A taken task only: when a timer ending next changes what it reads (a part turn-in's counter dropping from full); 0 never.</summary>
    public uint ChangesAtUnix { get; init; }
}

/// <summary>
/// Where one character stands on one kill task. Pure over <see cref="IQuestTrackerFacts"/>: no Player, no clock of its own. What is done and
/// which run counts are the guide evaluator's answers (<see cref="QuestTrackerEvaluator"/>); this only sorts them into a state.
///
/// First match wins: turned in (TurnedIn for 60 s, then OnCooldown, ReadyAgain or Gone by the timer); taken (Ready when only the turn-in is
/// left, else InProgress); the timer running (OnCooldown); the timer ended under three days ago (ReadyAgain); NotTaken.
///
/// A <see cref="KillTaskEnd.CounterCleared"/> task never asks the evaluator whether it is complete: its counter row says whether it is taken,
/// and the caller says when it saw that row go (<c>clearedAtUnix</c>).
///
/// A cold world quest row reads as "no timer known". The caller loads <c>task.Guide.ReferencedStamps</c> first: without them a second run of
/// a FinishStamp task can still read as the last one.
/// </summary>
public static class KillTaskEvaluator
{
    public const int TurnedInSeconds = 60;
    public const int ReadyAgainSeconds = 3 * 86400;

    /// <param name="clearedAtUnix">When this session saw a CounterCleared task's counter go after it was Ready; 0 never.</param>
    public static KillTaskStatus Evaluate(KillTask task, IQuestTrackerFacts facts, uint clearedAtUnix = 0)
    {
        if (task == null) throw new ArgumentNullException(nameof(task));
        if (facts == null) throw new ArgumentNullException(nameof(facts));

        var guide = task.Guide;
        var cleared = task.End == KillTaskEnd.CounterCleared;
        var steps = cleared ? new EarlierRunsHidden(task, facts) : facts;
        var now = facts.NowUnix;

        var runStart = QuestTrackerEvaluator.RunStart(guide, facts);
        var keepOnceOnly = runStart > 0 && guide.Repeat?.ResetOn == null;

        var solves = new int[task.Counters.Count];
        var held = new bool[solves.Length];
        var counterHeld = false;
        long touched = 0;

        for (var i = 0; i < solves.Length; i++)
        {
            var stamp = task.Counters[i].Stamp;

            if (!QuestTrackerEvaluator.StampInRun(facts, stamp, runStart, keepOnceOnly))
                continue;

            held[i] = counterHeld = true;
            solves[i] = Math.Max(0, facts.GetQuestSolves(stamp));
            touched = Math.Max(touched, facts.GetQuestLastSolvedUnix(stamp));
        }

        if (!counterHeld)
            touched = NewestStepStamp(task, steps, runStart, keepOnceOnly);

        var cooldown = QuestTrackerEvaluator.CooldownStamp(guide);
        var timer = Timer(cooldown, facts);
        var repeats = cooldown != null && guide.Repeat?.Kind != QuestGuideRepeat.Once && facts.GetMaxSolves(cooldown) != 1;

        // The finish stamp's row is the last turn-in; a CounterCleared task has none, so only what the caller saw.
        var lastTurnIn = cleared ? clearedAtUnix
            : guide.Complete is StampCondition finish && facts.HasQuest(finish.Stamp) ? facts.GetQuestLastSolvedUnix(finish.Stamp) : 0;

        KillTaskStatus Idle(KillTaskState state, long turnedInAt, long availableAt)
            => new(state, Unix(touched), Unix(turnedInAt), Unix(availableAt), state == KillTaskState.Gone ? -1 : FirstRequired(guide),
                task.Counters.Select(c => new KillTaskCount(c.Stamp, 0, c.Need)).ToArray());

        var turnedIn = cleared
            ? clearedAtUnix > 0 && !counterHeld
            : QuestTrackerEvaluator.Evaluate(guide, facts, includeEarnsStamp: false).Complete;

        if (turnedIn)
        {
            var at = cleared ? clearedAtUnix : facts.GetQuestLastSolvedUnix(((StampCondition)guide.Complete).Stamp);
            var next = timer?.Next ?? 0;

            if (at + TurnedInSeconds > now)
                return Idle(KillTaskState.TurnedIn, at, next);

            if (timer != null && repeats)
            {
                if (next > now)
                    return Idle(KillTaskState.OnCooldown, at, next);

                if (now - next < ReadyAgainSeconds)
                    return Idle(KillTaskState.ReadyAgain, at, next);
            }

            return Idle(KillTaskState.Gone, at, 0);
        }

        if (counterHeld || (!cleared && AnyRequiredStepHolds(guide, facts)))
            return Taken(task, steps, runStart, solves, held, counterHeld, touched) with
            {
                TurnedInAtUnix = Unix(lastTurnIn),
                ChangesAtUnix = cleared ? NextHidden(task, facts) : 0,
            };

        if (timer is { } t)
        {
            if (t.Next > now)
                return Idle(KillTaskState.OnCooldown, t.StampedAt, t.Next);

            if (repeats && now - t.Next < ReadyAgainSeconds)
                return Idle(KillTaskState.ReadyAgain, t.StampedAt, t.Next);
        }

        return Idle(KillTaskState.NotTaken, lastTurnIn, 0);
    }

    /// <summary>Whether the task can be taken again once it is Gone: not once-only, by its guide or by its cooldown quest's solve limit.</summary>
    public static bool Retakable(QuestGuide guide, IQuestTrackerFacts facts)
    {
        if (guide.Repeat?.Kind == QuestGuideRepeat.Once)
            return false;

        var stamp = QuestTrackerEvaluator.CooldownStamp(guide);
        return stamp == null || facts.GetMaxSolves(stamp) != 1;
    }

    /// <summary>
    /// The status as a player who asks for this task reads it: one turned in long ago (or without a timer) that can be taken again is
    /// NotTaken at its take step, not Gone. The tracked row, its Directions flag and nav op 3 all read it through this.
    /// </summary>
    public static KillTaskStatus AsAsked(KillTaskStatus status, QuestGuide guide, IQuestTrackerFacts facts)
        => status.State == KillTaskState.Gone && Retakable(guide, facts)
            ? status with { State = KillTaskState.NotTaken, StepIndex = FirstRequired(guide) }
            : status;

    /// <summary>When the state changes by itself next (the end of TurnedIn, of the timer, of ReadyAgain); 0 never.</summary>
    public static uint NextChangeUnix(KillTaskStatus status) => status.State switch
    {
        KillTaskState.TurnedIn => Unix((long)status.TurnedInAtUnix + TurnedInSeconds),
        KillTaskState.OnCooldown => status.AvailableAtUnix,
        KillTaskState.ReadyAgain => Unix((long)status.AvailableAtUnix + ReadyAgainSeconds),
        KillTaskState.InProgress or KillTaskState.Ready => status.ChangesAtUnix,
        _ => 0,
    };

    private static KillTaskStatus Taken(KillTask task, IQuestTrackerFacts steps, long runStart, int[] solves, bool[] held, bool counterHeld,
        long touched)
    {
        var views = QuestTrackerEvaluator.Evaluate(task.Lead, steps, includeEarnsStamp: false).Steps;
        var counterStepDone = views[task.CounterStep].State == QuestStepState.Done;

        var counters = new (int Have, int Need)[solves.Length];
        var reached = 0;

        for (var i = 0; i < counters.Length; i++)
        {
            var need = task.Counters[i].Need;
            var doneByStamp = task.DoneStamps[i].Any(s => QuestTrackerEvaluator.Holds(s, steps, runStart));
            counters[i] = (doneByStamp ? Math.Max(solves[i], need) : solves[i], need);

            if (counters[i].Have >= need)
                reached++;
        }

        // Done some other way (a latch, a later step): the counts no longer say it, so they read full.
        if (counterStepDone && reached < (task.AnyCounter ? 1 : counters.Length))
            for (var i = 0; i < counters.Length; i++)
                counters[i] = (Math.Max(counters[i].Have, counters[i].Need), counters[i].Need);

        // A step before the counter that was never recorded (a talk) is behind a character who holds the counter.
        var from = counterHeld || counterStepDone ? task.CounterStep : 0;
        var current = task.LastStep;

        for (var i = from; i < task.LastStep; i++)
        {
            if (task.Guide.Steps[i].Optional || views[i].State == QuestStepState.Done)
                continue;

            current = i;
            break;
        }

        var state = current == task.LastStep ? KillTaskState.Ready : KillTaskState.InProgress;
        // Any one will do and the character holds some: those are what it is on, the others were never picked.
        var listed = counters.Select((c, i) => new KillTaskCount(task.Counters[i].Stamp, c.Have, c.Need))
            .Where((_, i) => !task.AnyCounter || !counterHeld || held[i]).ToArray();

        return new KillTaskStatus(state, Unix(touched), 0, 0, current, listed);
    }

    /// <summary>
    /// The soonest moment a stamp a CounterCleared task's steps read stops counting: its quest timer ends and <see cref="EarlierRunsHidden"/>
    /// hides it. The counters are never hidden, so their own timers change nothing.
    /// </summary>
    private static uint NextHidden(KillTask task, IQuestTrackerFacts facts)
    {
        var now = facts.NowUnix;
        long soonest = 0;

        foreach (var stamp in task.Guide.ReferencedStamps)
        {
            if (task.Counters.Any(c => string.Equals(c.Stamp, stamp, StringComparison.OrdinalIgnoreCase)))
                continue;

            if (!(facts.GetRawMinDelta(stamp) is int delta && delta > 0) || facts.GetMaxSolves(stamp) == 1 || !facts.HasQuest(stamp))
                continue;

            if (facts.GetNextSolveUnix(stamp) is long next && next > now && (soonest == 0 || next < soonest))
                soonest = next;
        }

        return Unix(soonest);
    }

    private static bool AnyRequiredStepHolds(QuestGuide guide, IQuestTrackerFacts facts)
    {
        for (var i = 0; i < guide.Steps.Count; i++)
            if (!guide.Steps[i].Optional && QuestTrackerEvaluator.OwnConditionHolds(guide, facts, i))
                return true;

        return false;
    }

    private static long NewestStepStamp(KillTask task, IQuestTrackerFacts facts, long runStart, bool keepOnceOnly)
    {
        var read = new List<string>();

        foreach (var step in task.Guide.Steps)
            if (!step.Optional)
                QuestGuide.CollectStampLeaves(step.Done, read);

        long newest = 0;

        foreach (var stamp in read)
            if (QuestTrackerEvaluator.StampInRun(facts, stamp, runStart, keepOnceOnly))
                newest = Math.Max(newest, facts.GetQuestLastSolvedUnix(stamp));

        return newest;
    }

    /// <summary>The cooldown stamp's timer: when it was stamped and when it ends. Null when there is none, or it is not known (yet).</summary>
    private static (long StampedAt, long Next)? Timer(string stamp, IQuestTrackerFacts facts)
    {
        if (stamp == null || !facts.HasQuest(stamp))
            return null;

        var stampedAt = facts.GetQuestLastSolvedUnix(stamp);
        var next = facts.GetNextSolveUnix(stamp);
        return next > stampedAt ? (stampedAt, next.Value) : null;
    }

    internal static int FirstRequired(QuestGuide guide)
    {
        for (var i = 0; i < guide.Steps.Count; i++)
            if (!guide.Steps[i].Optional)
                return i;

        return -1;
    }

    private static uint Unix(long t) => (uint)Math.Clamp(t, 0, uint.MaxValue);

    /// <summary>
    /// The character as a CounterCleared task's steps must read it. Such a guide has no finish the repeat-run rule can date a run from, so what
    /// an earlier run left behind is hidden instead: the tracker's derived rows, and a stamp whose quest timer has ended (the game itself no
    /// longer counts it: InqQuest asks for held AND not yet solvable). The counters are never hidden.
    /// </summary>
    private sealed class EarlierRunsHidden : IQuestTrackerFacts
    {
        private readonly KillTask task;
        private readonly IQuestTrackerFacts inner;

        public EarlierRunsHidden(KillTask task, IQuestTrackerFacts inner)
        {
            this.task = task;
            this.inner = inner;
        }

        private bool Hidden(string name)
        {
            if (name.StartsWith(QuestGuide.DetectorStampPrefix, StringComparison.OrdinalIgnoreCase))
                return true;

            foreach (var c in task.Counters)
                if (string.Equals(c.Stamp, name, StringComparison.OrdinalIgnoreCase))
                    return false;

            return inner.GetRawMinDelta(name) > 0 && inner.GetMaxSolves(name) != 1 && inner.GetNextSolveUnix(name) <= inner.NowUnix;
        }

        public bool HasQuest(string questName) => !Hidden(questName) && inner.HasQuest(questName);
        public int GetQuestSolves(string questName) => Hidden(questName) ? 0 : inner.GetQuestSolves(questName);
        public long GetQuestLastSolvedUnix(string questName) => Hidden(questName) ? 0 : inner.GetQuestLastSolvedUnix(questName);

        public long NowUnix => inner.NowUnix;
        public bool IsMule => inner.IsMule;
        public bool IsPvpTemplate => inner.IsPvpTemplate;
        public int Level => inner.Level;
        public bool InFellowship => inner.InFellowship;

        public string ChosenPart(string guideId, string stepId) => inner.ChosenPart(guideId, stepId);
        public long CountItems(uint wcid) => inner.CountItems(wcid);
        public bool IsMaxSolves(string questName) => inner.IsMaxSolves(questName);
        public long? GetNextSolveUnix(string questName) => inner.GetNextSolveUnix(questName);
        public int? GetMaxSolves(string questName) => inner.GetMaxSolves(questName);
        public int? GetRawMinDelta(string questName) => inner.GetRawMinDelta(questName);
        public bool QuestStampsActive => inner.QuestStampsActive;
        public bool QuestStampWouldPay(string questName) => inner.QuestStampWouldPay(questName);
        public bool IsEventActive(string eventName) => inner.IsEventActive(eventName);
        public int? GetIntStat(PropertyInt property) => inner.GetIntStat(property);
        public long? GetInt64Stat(PropertyInt64 property) => inner.GetInt64Stat(property);
        public double? GetFloatStat(PropertyFloat property) => inner.GetFloatStat(property);
        public bool? GetBoolStat(PropertyBool property) => inner.GetBoolStat(property);
        public string GetStringStat(PropertyString property) => inner.GetStringStat(property);
        public long? GetAttribute(PropertyAttribute attribute, bool raw) => inner.GetAttribute(attribute, raw);
        public long? GetVital(PropertyAttribute2nd vital, bool raw) => inner.GetVital(vital, raw);
        public long? GetSkill(Skill skill, bool raw) => inner.GetSkill(skill, raw);
        public SkillAdvancementClass? GetSkillAdvancement(Skill skill) => inner.GetSkillAdvancement(skill);
    }
}
