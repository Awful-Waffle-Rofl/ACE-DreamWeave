using System;
using System.Collections.Generic;

namespace ACE.Server.QuestTracker;

/// <summary>
/// One bound step: a guide's step that carries a <c>guide</c> link (a wrapped step) or <c>parts</c>, and the synthetic <see cref="Bound"/>
/// guide the evaluator, detectors and marks run on. For a wrapped step that is the steps of <see cref="Inner"/> up to and including the
/// link's <c>through</c> step; for a step with parts it is one step per part, in any order (<see cref="QuestGuide.PartsGuide"/>). The bound
/// guide's id is <c>&lt;wrapperId&gt;/&lt;stepId&gt;</c>, so every row it writes is named
/// <c>QuestTracker:&lt;wrapperId&gt;/&lt;stepId&gt;:&lt;innerStepId or partId&gt;</c>: it belongs to the wrapper's run and can never equal an inner-guide row
/// (those lack the slash) or a wrapper row (those put a colon after the wrapper id).
/// </summary>
public sealed class QuestGuideWrap
{
    /// <summary>Joins the wrapper id and the step id in <see cref="BoundId"/>. Outside the guide id pattern, so it never collides with a real guide id.</summary>
    public const char Separator = '/';

    /// <summary>The <see cref="InnerTitle"/> of a step with parts, on the wire as is.</summary>
    public const string AnyOrderTitle = "In any order";

    public QuestGuide Wrapper { get; }
    public int StepIndex { get; }

    /// <summary>The guide a wrapped step names; null for a step with parts, which has none.</summary>
    public QuestGuide Inner { get; }

    /// <summary>The index in <see cref="QuestGuide.Steps"/> of Inner of the link's <c>through</c> step; for parts, of the last part in <see cref="Bound"/>.</summary>
    public int ThroughIndex { get; }

    public QuestGuide Bound { get; }

    /// <summary>The bound guide holds the parts of one step (<see cref="QuestGuide.AnyOrder"/>), not the steps of another guide.</summary>
    public bool AnyOrder => Bound.AnyOrder;

    /// <summary>The guide id the client is told the sub-steps come from: the inner guide's, or the guide's own for parts.</summary>
    public string InnerQuestId => Inner?.Id ?? Wrapper.Id;

    /// <summary>The heading the client is given for the sub-steps: the inner guide's title, or <see cref="AnyOrderTitle"/> for parts.</summary>
    public string InnerTitle => Inner?.Title ?? AnyOrderTitle;

    private QuestGuideWrap(QuestGuide wrapper, int stepIndex, QuestGuide inner, int throughIndex, QuestGuide bound)
    {
        Wrapper = wrapper;
        StepIndex = stepIndex;
        Inner = inner;
        ThroughIndex = throughIndex;
        Bound = bound;
    }

    public static string BoundId(string wrapperId, string stepId) => wrapperId + Separator + stepId;

    /// <summary>The binding of a step's <c>parts</c>, or null when the step has none. Needs no other guide, so it cannot fail to resolve.</summary>
    internal static QuestGuideWrap ForParts(QuestGuide wrapper, int stepIndex)
    {
        var parts = wrapper?.PartsGuide(stepIndex);

        return parts == null ? null : new QuestGuideWrap(wrapper, stepIndex, inner: null, parts.Steps.Count - 1, parts);
    }

    /// <summary>
    /// Binds the wrapper's step to the inner guide. Null when the step has no link, the link's id is not the inner guide's id case-exactly, its
    /// <c>through</c> is not a step id of the inner guide (case-exact), or the inner guide itself holds a wrapped step (depth 1).
    /// An inner step with parts is not expanded here: it is one ordinary sub-step with its own text and allOf condition.
    /// </summary>
    internal static QuestGuideWrap TryBind(QuestGuide wrapper, int stepIndex, QuestGuide inner)
    {
        var link = wrapper?.Steps[stepIndex].Guide;

        if (link == null || inner == null || ReferenceEquals(wrapper, inner) || !string.Equals(link.Id, inner.Id, StringComparison.Ordinal))
            return null;

        var through = -1;

        for (var i = 0; i < inner.Steps.Count; i++)
        {
            if (inner.Steps[i].Guide != null)
                return null;

            if (through < 0 && string.Equals(inner.Steps[i].Id, link.Through, StringComparison.Ordinal))
                through = i;
        }

        if (through < 0)
            return null;

        var steps = new QuestGuideStep[through + 1];

        for (var i = 0; i <= through; i++)
            steps[i] = inner.Steps[i].Parts == null ? inner.Steps[i] : inner.Steps[i] with { Parts = null };

        var bound = new QuestGuide(
            inner.Version, BoundId(wrapper.Id, wrapper.Steps[stepIndex].Id), inner.Title, inner.Tier, exclusive: false,
            new QuestGuideLevel(null, null, null), giver: null, wrapper.Repeat,
            requires: null, inner.Spoilers, inner.WikiUrl,
            inner.Source, inner.LandblockSets,
            steps, new ManualCondition(), untrackOnLeave: null, inner.Realm);

        // D3: the run is the wrapper's, the repeat-run rule included.
        bound.RunOwner = wrapper;

        return new QuestGuideWrap(wrapper, stepIndex, inner, through, bound);
    }
}
