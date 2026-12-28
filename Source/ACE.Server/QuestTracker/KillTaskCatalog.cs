using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

namespace ACE.Server.QuestTracker;

/// <summary>How the server knows a kill task was turned in.</summary>
public enum KillTaskEnd : byte
{
    /// <summary>The guide's <c>complete</c> is one stamp, and the evaluator answers.</summary>
    FinishStamp,

    /// <summary>World content erases every counter at the turn-in. Only a guide with <c>killTask: true</c> ends this way.</summary>
    CounterCleared,
}

/// <summary>One counter of a kill task: the stamp that counts, and how many it needs.</summary>
public sealed record KillTaskCounterDef(string Stamp, int Need);

/// <summary>One guide that is a kill task. Indexes are into Guide.Steps.</summary>
public sealed record KillTask(QuestGuide Guide, int CounterStep, int LastStep, IReadOnlyList<KillTaskCounterDef> Counters, bool AnyCounter, KillTaskEnd End)
{
    /// <summary>
    /// The guide without its last required step: what the evaluator says about these steps is what is done BEFORE the turn-in, so the turn-in's
    /// own condition (a trophy still held, a paid flag of an earlier run) never carries an earlier step to done.
    /// </summary>
    internal QuestGuide Lead { get; init; }

    /// <summary>Parallel to <see cref="Counters"/>: the stamps that say "this one is done" (the plain stamps beside the count in an anyOf).</summary>
    internal IReadOnlyList<IReadOnlyList<StampCondition>> DoneStamps { get; init; }

    /// <summary>The world quest rows to load before an evaluation is trusted.</summary>
    internal IReadOnlyList<string> WorldStamps { get; init; }
}

/// <summary>
/// The kill tasks of one guide catalog (design "Which quests count as kill tasks"). Immutable, so any thread may read it.
///
/// THE RULE, over required steps: at most four; exactly one with a <c>stampCount</c> leaf, not the last, holding only <c>stampCount</c> and
/// <c>stamp</c> leaves; the steps between it and the last hold only <c>stamp</c> and <c>hasItem</c> leaves; and <c>complete</c> is one stamp.
/// The guide key <c>killTask</c> overrides: false takes a guide out, true puts it in (it needs the one counter step that is not last), which
/// is how a guide whose counters are erased at the turn-in is named, because no guide file shows the erase.
/// </summary>
public sealed class KillTaskCatalog
{
    private const int MaxRequiredSteps = 4;

    private static readonly ConditionalWeakTable<QuestGuideCatalog, KillTaskCatalog> built = new();
    private static readonly IReadOnlyList<KillTask> None = Array.Empty<KillTask>();

    private readonly QuestGuideCatalog catalog;
    private readonly Dictionary<string, KillTask> byId = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<KillTask>> byStamp = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, List<KillTask>> byItem = new();

    /// <summary>The kill tasks of <paramref name="catalog"/>, built once per catalog instance.</summary>
    public static KillTaskCatalog Of(QuestGuideCatalog catalog) => built.GetValue(catalog, c => new KillTaskCatalog(c));

    private KillTaskCatalog(QuestGuideCatalog catalog)
    {
        this.catalog = catalog;
        var tasks = new List<KillTask>();

        foreach (var guide in catalog.Guides)
        {
            var task = TryBuild(guide);

            if (task == null)
                continue;

            tasks.Add(task);
            byId[guide.Id] = task;

            var stamps = new HashSet<string>(guide.ReferencedStamps, StringComparer.OrdinalIgnoreCase);
            stamps.UnionWith(guide.DetectorStamps);
            stamps.UnionWith(guide.LatchStamps);
            stamps.UnionWith(guide.MarkStamps);
            stamps.Add(guide.RunMarkerStamp);
            stamps.Add(guide.CompletionStamp);

            if (QuestTrackerEvaluator.CooldownStamp(guide) is string cooldown)
                stamps.Add(cooldown);

            foreach (var stamp in stamps)
                Add(byStamp, stamp, task);

            foreach (var wcid in guide.ReferencedItemWcids)
                Add(byItem, wcid, task);
        }

        Tasks = tasks;
        WorldStamps = tasks.SelectMany(t => t.WorldStamps).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>Every stamp an evaluation of any task needs the world quest row of.</summary>
    public IReadOnlyList<string> WorldStamps { get; }

    private static void Add<TKey>(Dictionary<TKey, List<KillTask>> index, TKey key, KillTask task)
    {
        if (!index.TryGetValue(key, out var list))
            index[key] = list = new List<KillTask>();

        list.Add(task);
    }

    /// <summary>In the catalog's guide order.</summary>
    public IReadOnlyList<KillTask> Tasks { get; }

    /// <summary>The task of this guide, or null when it is not one. Case-insensitive.</summary>
    public KillTask Get(string guideId) => guideId != null && byId.TryGetValue(guideId, out var t) ? t : null;

    /// <summary>The tasks whose state depends on this stamp: steps, finish, cooldown, resetOn, run marker, completion, latch, detector and mark rows.</summary>
    public IReadOnlyList<KillTask> ReadersOfStamp(string stamp) => stamp != null && byStamp.TryGetValue(stamp, out var t) ? t : None;

    /// <summary>The tasks whose state depends on how many of this item the character holds.</summary>
    public IReadOnlyList<KillTask> ReadersOfItem(int wcid) => byItem.TryGetValue(wcid, out var t) ? t : None;

    /// <summary>Whether any guide of the catalog, kill task or not, reads this stamp.</summary>
    public bool AnyGuideReadsStamp(string stamp) => catalog.GuideIdsForStamp(stamp).Count > 0;

    /// <summary>
    /// The one required step with a <c>stampCount</c> leaf, and the last required step after it. False when there is no such step, more than
    /// one, or it is itself the last.
    /// </summary>
    internal static bool TryFindCounterStep(QuestGuide guide, out int counterStep, out int lastStep)
    {
        counterStep = -1;
        lastStep = -1;
        var counterSteps = 0;

        for (var i = 0; i < guide.Steps.Count; i++)
        {
            if (guide.Steps[i].Optional)
                continue;

            lastStep = i;

            if (Leaves(guide.Steps[i].Done).Any(l => l is StampCountCondition))
            {
                counterStep = i;
                counterSteps++;
            }
        }

        return counterSteps == 1 && counterStep != lastStep;
    }

    private static KillTask TryBuild(QuestGuide guide)
    {
        if (guide.KillTask == false || !TryFindCounterStep(guide, out var counterStep, out var lastStep))
            return null;

        var finishStamp = guide.Complete is StampCondition;

        if (guide.KillTask != true && !(finishStamp && FollowsTheRule(guide, counterStep, lastStep)))
            return null;

        var counters = new List<KillTaskCounterDef>();
        var doneStamps = new List<IReadOnlyList<StampCondition>>();
        var condition = guide.Steps[counterStep].Done;
        CollectCounters(condition, Array.Empty<StampCondition>(), counters, doneStamps);

        var anyCounter = counters.Count > 1 && condition is AnyOfCondition any
            && any.Children.All(c => c is StampCountCondition or StampCondition) && any.Children.Count(c => c is StampCountCondition) > 1;

        return new KillTask(guide, counterStep, lastStep, counters, anyCounter, finishStamp ? KillTaskEnd.FinishStamp : KillTaskEnd.CounterCleared)
        {
            Lead = LeadOf(guide, lastStep),
            WorldStamps = guide.ReferencedStamps.Union(guide.WarmStamps, StringComparer.OrdinalIgnoreCase).ToArray(),
            DoneStamps = doneStamps,
        };
    }

    private static bool FollowsTheRule(QuestGuide guide, int counterStep, int lastStep)
    {
        var required = 0;

        for (var i = 0; i < guide.Steps.Count; i++)
        {
            var step = guide.Steps[i];

            if (step.Optional)
                continue;

            required++;

            if (i == counterStep && !Leaves(step.Done).All(l => l is StampCountCondition or StampCondition))
                return false;

            if (i > counterStep && i < lastStep && !Leaves(step.Done).All(l => l is StampCondition or HasItemCondition))
                return false;
        }

        return required <= MaxRequiredSteps;
    }

    private static IEnumerable<QuestCondition> Leaves(QuestCondition c) => c switch
    {
        AllOfCondition a => a.Children.SelectMany(Leaves),
        AnyOfCondition o => o.Children.SelectMany(Leaves),
        null => Enumerable.Empty<QuestCondition>(),
        _ => new[] { c },
    };

    private static void CollectCounters(QuestCondition c, IReadOnlyList<StampCondition> beside, List<KillTaskCounterDef> counters,
        List<IReadOnlyList<StampCondition>> doneStamps)
    {
        switch (c)
        {
            case StampCountCondition n:
                counters.Add(new KillTaskCounterDef(n.Stamp, n.Need));
                doneStamps.Add(beside);
                break;
            case AllOfCondition a:
                foreach (var child in a.Children)
                    CollectCounters(child, beside, counters, doneStamps);
                break;
            case AnyOfCondition o:
                var here = o.Children.OfType<StampCondition>().ToArray();

                foreach (var child in o.Children)
                    CollectCounters(child, here.Length > 0 ? here : beside, counters, doneStamps);
                break;
        }
    }

    /// <summary>The same guide under the same id, so it reads the same rows and follows the same run, cut before the last required step.</summary>
    private static QuestGuide LeadOf(QuestGuide g, int lastStep)
        => new(g.Version, g.Id, g.Title, g.Tier, g.Exclusive, g.Level, g.Giver, g.Repeat, g.Requires, g.Spoilers, g.WikiUrl, g.Source,
            g.LandblockSets, g.Steps.Take(lastStep).ToArray(), new ManualCondition(), realm: g.Realm)
        {
            RunOwner = g.RunOwner,
        };
}
