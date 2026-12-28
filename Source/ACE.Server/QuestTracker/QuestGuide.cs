using System;
using System.Collections.Generic;
using System.Linq;

namespace ACE.Server.QuestTracker;

/// <summary>Guide tier: A curated, B imported from the wiki, C stub.</summary>
public enum QuestGuideTier
{
    A,
    B,
    C,
}

/// <summary>Whether a client may show steps that are not yet reached.</summary>
public enum QuestGuideSpoilers
{
    All,
    HideFuture,
}

/// <summary>
/// level block. Min is required for tier A and B (lint); Recommended, Max and RecommendedMax are optional. RecommendedMax is the top of the
/// range the quest suits, from Recommended up: it needs Recommended and is above it. Only Random reads Recommended and RecommendedMax to
/// decide what to offer (<see cref="QuestRandomPicker"/>).
/// </summary>
public sealed record QuestGuideLevel(int? Min, int? Recommended, int? Max, int? RecommendedMax = null);

/// <summary>giver block: the NPC that starts the quest.</summary>
public sealed record QuestGuideGiver(int Wcid, string Name);

/// <summary>
/// repeat block: ResetOn is the stamp whose LastTimeCompleted starts a run; CooldownStamp overrides the complete stamp for the cooldown.
/// Kind (<see cref="Once"/> or <see cref="Repeatable"/>, kept as written; the lint checks it) decides the quest kind over the world quest row.
/// UntimedFinish: the finish (complete) stamp has no timer of its own and CooldownStamp is the limiter of an earlier step (a trophy's pickup
/// quest), so the countdown reads CooldownStamp while the repeat-run rule still dates runs from the finish stamp.
/// The CI lint (questguides-lint) requires it when the guide has no cooldown stamp, because nothing else says whether the quest can
/// be repeated; the server loads a guide without it, and its kind is Unknown.
/// </summary>
public sealed record QuestGuideRepeat(string ResetOn, string CooldownStamp, string Kind = null, bool UntimedFinish = false)
{
    public const string Once = "once";
    public const string Repeatable = "repeatable";
}

/// <summary>When a guide's <c>next</c> field fires: as the player leaves the guide's area (<c>untrackOnLeave</c>), or as the guide completes.</summary>
public enum QuestGuideNextOn
{
    Leave,
    Complete,
}

/// <summary>
/// rewards block (optional, curated): for rewards the emotes cannot show. Mode is "add" (OR Categories into the derived block's mask) or
/// "replace" (skip derivation; Lines and Categories are the whole answer). Categories are <see cref="ACE.Server.QuestStatus.QuestRewardCategories"/> tokens.
/// Mode and tokens are kept as written; the lint checks them.
/// </summary>
public sealed record QuestGuideRewards(string Mode, IReadOnlyList<string> Categories, IReadOnlyList<string> Lines)
{
    public const string Add = "add";
    public const string Replace = "replace";
    public const int MaxLines = 4;
    public const int MaxLineBytes = 64;

    /// <summary>The category mask of <see cref="Categories"/>; a token that is not one contributes nothing (the lint rejects it).</summary>
    public uint Mask
    {
        get
        {
            uint mask = 0;

            foreach (var token in Categories)
                mask |= (uint)(ACE.Server.QuestStatus.QuestRewardCategories.FromToken(token) ?? ACE.Server.QuestStatus.QuestRewardCategory.None);

            return mask;
        }
    }
}

/// <summary>One <c>next.guides</c> candidate: the guide id, and At, an optional landblockSets key of the CURRENT guide the player's landblock must be in.</summary>
public sealed record QuestGuideNextCandidate(string Id, string At);

/// <summary>next block: the ordered candidates the tracker starts when On fires. The first that qualifies wins (see QuestTrackerChain).</summary>
public sealed record QuestGuideNext(QuestGuideNextOn On, IReadOnlyList<QuestGuideNextCandidate> Guides);

/// <summary>
/// Guide field <c>season</c> (guide level only): the guide is open only while the named world event is On (see <see cref="QuestSeason"/>).
/// <see cref="Event"/> is the event name as <c>EventManager</c> knows it. <see cref="WindowGenerator"/> is optional: the wcid of the RealTime
/// generator whose PropertyInts 143/144 are the display window (read at snapshot build by <see cref="QuestSeasonWindows"/>); null shows no dates.
/// </summary>
public sealed record QuestGuideSeason(string Event, int? WindowGenerator);

/// <summary>source block. Kind is "curated" or "fandom"; tier B needs Url and Attribution.</summary>
public sealed record QuestGuideSource(string Kind, string Page, string Url, long? Revid, string Licence, string Attribution);

// ---- conditions: a closed set -------------------------------------------------------------------------------------------

/// <summary>A done / requires / complete condition. The set of subtypes is closed (private constructor); no evaluation logic lives here.</summary>
public abstract record QuestCondition
{
    private protected QuestCondition() { }
}

/// <summary>{"stamp":"X"} or {"stamp":"X","min":N}: the stamp exists, or has been solved at least Min times.</summary>
public sealed record StampCondition(string Stamp, int? Min) : QuestCondition;

/// <summary>{"stampCount":"X","need":N}: a kill counter shown as have/need.</summary>
public sealed record StampCountCondition(string Stamp, int Need) : QuestCondition;

/// <summary>{"hasItem":wcid,"count":N}: the pack holds Count of the wcid.</summary>
public sealed record HasItemCondition(int Wcid, int Count) : QuestCondition;

/// <summary>{"allOf":[...]}: every child holds.</summary>
public sealed record AllOfCondition(IReadOnlyList<QuestCondition> Children) : QuestCondition;

/// <summary>{"anyOf":[...]}: at least one child holds.</summary>
public sealed record AnyOfCondition(IReadOnlyList<QuestCondition> Children) : QuestCondition;

/// <summary>{"manual":true}: never auto-done.</summary>
public sealed record ManualCondition() : QuestCondition;

// ---- detector conditions: written by the server, read back through a derived QuestManager row --------------------------------
// Only allowed inside steps[].done, at most one per step (the lint). The row each reads is QuestGuide.DetectorStamp(stepIndex).

/// <summary>{"kill":w|[w],"need":N}: the player killed N of any listed creature wcid while this guide was tracked (a counter, have/need).</summary>
public sealed record KillCondition(IReadOnlyList<int> Wcids, int Need) : QuestCondition;

/// <summary>{"enter":"set"}: the player has been inside the landblockSets key (in the guide's realm) since this step became reachable.</summary>
public sealed record EnterCondition(string Set) : QuestCondition;

/// <summary>{"handIn":w|[w],"npc":n|[n]}: the player handed one of the item wcids to one of the npc wcids.</summary>
public sealed record HandInCondition(IReadOnlyList<int> Wcids, IReadOnlyList<int> Npcs) : QuestCondition;

/// <summary>{"talk":n|[n]}: the player used (talked to) a creature of one of these npc wcids while this step was reachable.</summary>
public sealed record TalkCondition(IReadOnlyList<int> Npcs) : QuestCondition;

/// <summary>{"allSteps":true}: only valid as a guide's whole complete condition. Holds when the last required step's own condition holds.</summary>
public sealed record AllStepsCondition() : QuestCondition;

// ---- locations ----------------------------------------------------------------------------------------------------------

/// <summary>A pin or via location. The set of subtypes is closed.</summary>
public abstract record QuestLocation
{
    private protected QuestLocation() { }
}

/// <summary>{cell,x,y,z,realm?}: a full 32-bit cell id.</summary>
public sealed record AbsoluteLocation(uint Cell, double X, double Y, double Z, int? Realm) : QuestLocation;

/// <summary>{set,cell,x,y,z}: a 16-bit cell resolved against the landblock set named Set.</summary>
public sealed record RelativeLocation(string Set, ushort Cell, double X, double Y, double Z) : QuestLocation;

/// <summary>{wcid}: the placed instance of that wcid.</summary>
public sealed record ByWcidLocation(int Wcid) : QuestLocation;

// ---- guide --------------------------------------------------------------------------------------------------------------

/// <summary>
/// A wrapped step's reference to another guide: the inner guide's id and the id of the last inner step to show (the cut-off).
/// </summary>
public sealed record QuestGuideInnerRef(string Id, string Through);

/// <summary>
/// One part of a step with <c>parts</c>: its own id (unique within the step), its own line and its own place. Its condition is the child of
/// the step's allOf at the same index. <see cref="Npc"/>, <see cref="Pin"/> and <see cref="Via"/> mean what they mean on a step.
/// </summary>
public sealed record QuestGuidePart(string Id, string Text, int? Npc, QuestLocation Pin, IReadOnlyList<QuestLocation> Via);

/// <summary>
/// One checklist step. <see cref="Bypassable"/> (guide field <c>bypassable</c>) marks a REQUIRED step the player can legitimately
/// skip past (a lockpicker never holds the keys): together with <see cref="Optional"/> it makes the step markable by hand.
/// <see cref="Guided"/> (guide field <c>guided</c>) applies to an OPTIONAL step only: true makes it a guided step (current in its turn, and a
/// by-hand mark SKIPS it); false or unset is a plain optional step. There is no run-time default: the lint requires the field on an optional step
/// that reads a stamp which would earn a quest stamp or pays a reward. <see cref="Parts"/> (guide field <c>parts</c>) splits a step whose
/// <c>done</c> is an allOf into one entry per child, in the same order, each ticked on its own in any order (<see cref="QuestGuide.PartsGuide"/>).
/// </summary>
public sealed record QuestGuideStep(
    string Id,
    string Text,
    QuestCondition Done,
    int? Npc,
    QuestLocation Pin,
    IReadOnlyList<QuestLocation> Via,
    bool Optional,
    bool Bypassable = false,
    bool? Guided = null,
    QuestGuideInnerRef Guide = null,
    IReadOnlyList<QuestGuidePart> Parts = null)
{
    /// <summary>
    /// The location the Quest Pin points at: the authored <see cref="Pin"/> when the step has one, else the step's <see cref="Npc"/> placed
    /// by wcid (a <see cref="ByWcidLocation"/>), else the single map coordinate pair in the step's text (none when it names two or more) (a <see cref="MapLocation"/>), else
    /// null. An authored pin always wins, then the npc; the multi-placement rule lives in the planner.
    /// </summary>
    public QuestLocation EffectivePin => Pin ?? (Npc is int npc ? new ByWcidLocation(npc) : QuestMapCoordinates.ForStep(this));
}

/// <summary>
/// One parsed guide (Content/quest-guides/&lt;id&gt;.json). Plain and immutable; produced by <see cref="QuestGuideCatalog.Parse"/>
/// and only trusted once <see cref="QuestGuideCatalog.Lint"/> has passed. LandblockSets maps a set name to its 16-bit landblock ids
/// (the high half of a cell id), in file order: the first is the fallback for a relative location.
/// </summary>
public sealed class QuestGuide
{
    public QuestGuide(
        int version, string id, string title, QuestGuideTier tier, bool exclusive,
        QuestGuideLevel level, QuestGuideGiver giver, QuestGuideRepeat repeat,
        IReadOnlyList<QuestCondition> requires, QuestGuideSpoilers spoilers, string wikiUrl,
        QuestGuideSource source, IReadOnlyDictionary<string, IReadOnlyList<ushort>> landblockSets,
        IReadOnlyList<QuestGuideStep> steps, QuestCondition complete, string untrackOnLeave = null, int realm = 0,
        QuestGuideNext next = null, QuestGuideRewards rewards = null, IReadOnlyList<string> requiresGuides = null,
        QuestGuideSeason season = null, bool needsGroup = false, bool offeredByRandom = true, bool? killTask = null)
    {
        NeedsGroup = needsGroup;
        OfferedByRandom = offeredByRandom;
        KillTask = killTask;
        Season = season;
        RequiresGuides = requiresGuides ?? Array.Empty<string>();
        Rewards = rewards;
        UntrackOnLeave = untrackOnLeave;
        Realm = realm;
        Next = next;
        CompletionStamp = DetectorStampPrefix + id;
        Version = version;
        Id = id;
        Title = title;
        Tier = tier;
        Exclusive = exclusive;
        Level = level;
        Giver = giver;
        Repeat = repeat;
        Requires = requires ?? Array.Empty<QuestCondition>();
        Spoilers = spoilers;
        WikiUrl = wikiUrl;
        Source = source;
        LandblockSets = landblockSets ?? new Dictionary<string, IReadOnlyList<ushort>>();
        Steps = steps ?? Array.Empty<QuestGuideStep>();
        Complete = complete;

        var stamps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var wcids = new HashSet<int>();

        if (repeat?.ResetOn != null)
            stamps.Add(repeat.ResetOn);
        if (repeat?.CooldownStamp != null)
            stamps.Add(repeat.CooldownStamp);

        foreach (var c in Requires)
            Collect(c, stamps, wcids);

        foreach (var s in Steps)
            Collect(s.Done, stamps, wcids);

        Collect(complete, stamps, wcids);

        ReferencedStamps = stamps;
        ReferencedItemWcids = wcids;

        // Detector indexes. Derived names are deliberately NOT in ReferencedStamps (the CI lint checks that set against the quest
        // registry, and a derived row has no world row); WatchesStamp is the hook filter that covers both.
        // Built once: Evaluate asks for every step's name on every evaluation, and most guides have no detector.
        stampByStep = new string[Steps.Count];

        for (var i = 0; i < stampByStep.Length; i++)
            stampByStep[i] = $"{DetectorStampPrefix}{Id}:{Steps[i].Id}";

        var detectorStamps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var killSteps = new Dictionary<int, List<int>>();
        var enterSteps = new Dictionary<ushort, List<int>>();
        var handInSteps = new Dictionary<int, List<int>>();
        var talkSteps = new Dictionary<int, List<int>>();

        for (var i = 0; i < Steps.Count; i++)
        {
            var leaf = DetectorOf(Steps[i].Done);

            if (leaf == null)
                continue;

            detectorStamps.Add(DetectorStamp(i));

            switch (leaf)
            {
                case KillCondition k:
                    foreach (var w in k.Wcids)
                        AddIndex(killSteps, w, i);
                    break;
                case EnterCondition e:
                    if (LandblockSets.TryGetValue(e.Set, out var set))
                        foreach (var lb in set)
                            AddIndex(enterSteps, lb, i);
                    break;
                case HandInCondition h:
                    foreach (var w in h.Wcids)
                        AddIndex(handInSteps, w, i);
                    break;
                case TalkCondition t:
                    foreach (var w in t.Npcs)
                        AddIndex(talkSteps, w, i);
                    break;
            }
        }

        // Mark rows: one per markable step (optional or bypassable), named by MarkStamp. Like the detector rows, deliberately not in ReferencedStamps.
        markStampByStep = new string[Steps.Count];
        var markStamps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < markStampByStep.Length; i++)
        {
            markStampByStep[i] = stampByStep[i] + MarkSuffix;

            if (IsMarkable(i))
                markStamps.Add(markStampByStep[i]);
        }

        MarkStamps = markStamps;

        // Latch rows: a step with no detector leaf (and not manual) keeps a row that says its own condition held in this run, so it
        // stays done when the item is used up or a later hand-in erases the stamp. Same name as a detector row would have (DetectorStamp),
        // except for a kill-or-item step (below).
        latchable = new bool[Steps.Count];
        latchStampByStep = new string[Steps.Count];
        var latchStamps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < latchable.Length; i++)
        {
            // A kill beside an item and nothing else (anyOf: a held key) latches the item half under its OWN row: a write to the step's
            // detector row counts as a kill. A stamp half, alone or beside the item, is left as a plain detector step.
            var killOrItem = Steps[i].Done is AnyOfCondition any && any.Children.Any(c => c is KillCondition)
                && any.Children.All(c => c is KillCondition or HasItemCondition);
            latchable[i] = Steps[i].Done != null && Steps[i].Done is not ManualCondition && (killOrItem || DetectorOf(Steps[i].Done) == null);
            latchStampByStep[i] = killOrItem ? stampByStep[i] + LatchSuffix : stampByStep[i];

            if (latchable[i])
                latchStamps.Add(latchStampByStep[i]);
        }

        LatchStamps = latchStamps;
        DetectorStamps = detectorStamps;
        KillSteps = Freeze(killSteps);
        EnterSteps = Freeze(enterSteps);
        HandInSteps = Freeze(handInSteps);
        TalkSteps = Freeze(talkSteps);

        BuildRepeatRunData();
        partsGuides = BuildPartsGuides();
    }

    /// <summary>
    /// One synthetic guide per step with <c>parts</c>, built with the guide because the evaluator needs it with no catalog: id
    /// <c>&lt;guideId&gt;/&lt;stepId&gt;</c>, one step per part (part i's condition is child i of the step's allOf), <see cref="AnyOrder"/>,
    /// the guide's own run, sets, spoilers and realm, and a manual complete that never fires. A step whose done is not an allOf of as
    /// many children as it has parts gets none (the lint refuses that; only a hand-built guide can hold it). Null when no step has parts.
    /// </summary>
    private QuestGuide[] BuildPartsGuides()
    {
        QuestGuide[] built = null;

        for (var i = 0; i < Steps.Count; i++)
        {
            var step = Steps[i];

            if (step.Parts == null || step.Done is not AllOfCondition all || all.Children.Count != step.Parts.Count)
                continue;

            var parts = new QuestGuideStep[step.Parts.Count];

            for (var k = 0; k < parts.Length; k++)
            {
                var p = step.Parts[k];
                parts[k] = new QuestGuideStep(p.Id, p.Text, all.Children[k], p.Npc, p.Pin, p.Via ?? Array.Empty<QuestLocation>(), false);
            }

            built ??= new QuestGuide[Steps.Count];
            built[i] = new QuestGuide(
                Version, QuestGuideWrap.BoundId(Id, step.Id), Title, Tier, exclusive: false,
                new QuestGuideLevel(null, null, null), giver: null, Repeat,
                requires: null, Spoilers, WikiUrl,
                Source, LandblockSets,
                parts, new ManualCondition(), untrackOnLeave: null, Realm)
            {
                AnyOrder = true,
                RunOwner = this,
            };
        }

        return built;
    }

    private readonly QuestGuide[] partsGuides;

    /// <summary>The synthetic guide of this step's <c>parts</c>, or null when the step has none. Allocation-free.</summary>
    public QuestGuide PartsGuide(int stepIndex)
        => partsGuides != null && stepIndex >= 0 && stepIndex < partsGuides.Length ? partsGuides[stepIndex] : null;

    /// <summary>
    /// True for the guide of a step's parts (<see cref="PartsGuide"/>): no step carries another to done and no step blocks another
    /// (the evaluator, the detectors' latch gates and the marks read this). False for every other guide, a bound wrapped one included.
    /// </summary>
    public bool AnyOrder { get; private init; }

    /// <summary>Every wcid a part names (npc, by-wcid pin or via), for the CI lint's wcid-exists check. Not in <see cref="AllWcids"/>, which the playbook and rewards read.</summary>
    public IReadOnlySet<int> PartWcids()
    {
        var all = new HashSet<int>();

        foreach (var s in Steps)
            foreach (var p in s.Parts ?? Array.Empty<QuestGuidePart>())
            {
                if (p.Npc is int n)
                    all.Add(n);
                if (p.Pin is ByWcidLocation pin)
                    all.Add(pin.Wcid);
                foreach (var v in p.Via ?? Array.Empty<QuestLocation>())
                    if (v is ByWcidLocation w)
                        all.Add(w.Wcid);
            }

        return all;
    }

    /// <summary>
    /// What the repeat-run rule (QuestTrackerEvaluator.NewRunStart) reads, built once. In scope: no repeat.resetOn, repeat.kind is not
    /// once, and complete is a single plain stamp (no min) of the cooldown stamp itself. A complete with a min, or a stampCount, is a running count or a
    /// bitfield, not the end of a run. The third condition, a repeatable world row, is read per character. The catalog then drops the
    /// signs other guides read (<see cref="DropSharedSigns"/>).
    /// </summary>
    private void BuildRepeatRunData()
    {
        RunOwner = this;
        RunMarkerStamp = DetectorStampPrefix + Id + RunMarkerSuffix;

        var cooldown = QuestTrackerEvaluator.CooldownStamp(this);
        if (Repeat?.ResetOn == null && Repeat?.Kind != QuestGuideRepeat.Once && Complete is StampCondition { Min: null } finish
            && (Repeat?.UntimedFinish == true || string.Equals(finish.Stamp, cooldown, StringComparison.OrdinalIgnoreCase)))
            RepeatFinishStamp = finish.Stamp;

        var warm = new List<string>();

        if (cooldown != null)
            warm.Add(cooldown);

        // The repeat-run rule reads the finish stamp's world row too, and with untimedFinish it is not the cooldown stamp.
        if (RepeatFinishStamp != null && !warm.Contains(RepeatFinishStamp, StringComparer.OrdinalIgnoreCase))
            warm.Add(RepeatFinishStamp);

        var sign = new List<string>();
        var countSign = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (RepeatFinishStamp != null)
        {
            var beforeFinish = true;

            foreach (var step in Steps)
            {
                var read = new List<string>();
                CollectStampLeaves(step.Done, read);

                foreach (var stamp in read)
                    if (!warm.Contains(stamp, StringComparer.OrdinalIgnoreCase))
                        warm.Add(stamp);

                // A sign of a new run: a stamp a required step reads before the first required step that reads the finish.
                if (step.Optional || !beforeFinish)
                    continue;

                if (read.Contains(RepeatFinishStamp, StringComparer.OrdinalIgnoreCase))
                {
                    beforeFinish = false;
                    continue;
                }

                foreach (var stamp in read)
                    if (!sign.Contains(stamp, StringComparer.OrdinalIgnoreCase))
                        sign.Add(stamp);

                CollectStampCounts(step.Done, countSign);
            }
        }

        signCandidates = sign.ToArray();
        countSigns = countSign;
        RepeatSignStamps = signCandidates;
        WarmStamps = warm.ToArray();
    }

    /// <summary>
    /// Called once by the catalog over all its guides: a stamp another guide's steps read is never a sign of a new run, because that
    /// guide's play writes it too.
    /// </summary>
    internal void DropSharedSigns(Func<string, bool> readByAnotherGuide)
        => RepeatSignStamps = signCandidates.Where(s => !readByAnotherGuide(s)).ToArray();

    /// <summary>Some step before the finish reads this sign stamp as a counter (stampCount).</summary>
    public bool IsCountSign(string stamp) => countSigns.Contains(stamp);

    private static void CollectStampCounts(QuestCondition c, HashSet<string> into, int depth = 0)
    {
        if (depth > 8)
            return;

        switch (c)
        {
            case StampCountCondition n:
                into.Add(n.Stamp);
                break;
            case AllOfCondition a:
                foreach (var child in a.Children)
                    CollectStampCounts(child, into, depth + 1);
                break;
            case AnyOfCondition o:
                foreach (var child in o.Children)
                    CollectStampCounts(child, into, depth + 1);
                break;
        }
    }

    internal static void CollectStampLeaves(QuestCondition c, List<string> into, int depth = 0)
    {
        if (depth > 8)
            return;

        switch (c)
        {
            case StampCondition s:
                into.Add(s.Stamp);
                break;
            case StampCountCondition n:
                into.Add(n.Stamp);
                break;
            case AllOfCondition a:
                foreach (var child in a.Children)
                    CollectStampLeaves(child, into, depth + 1);
                break;
            case AnyOfCondition o:
                foreach (var child in o.Children)
                    CollectStampLeaves(child, into, depth + 1);
                break;
        }
    }

    /// <summary>The guide whose repeat-run rule this guide follows: itself, except a bound wrapped guide, which follows its wrapper.</summary>
    public QuestGuide RunOwner { get; internal set; }

    /// <summary>The finish (and cooldown) stamp of a guide the repeat-run rule covers, else null.</summary>
    public string RepeatFinishStamp { get; private set; }

    private string[] signCandidates;
    private HashSet<string> countSigns;

    /// <summary>The stamps whose write can say a new run has begun. Empty for a guide out of scope; a catalog drops the ones other guides read.</summary>
    public IReadOnlyList<string> RepeatSignStamps { get; private set; }

    /// <summary>The derived row written when a finished guide is tracked again after its cooldown: <c>QuestTracker:&lt;guideId&gt;::again</c>. No step id is empty, so it equals no step's row.</summary>
    public string RunMarkerStamp { get; private set; }

    /// <summary>The world quest rows an evaluation must have loaded to be trusted: the cooldown stamp, and for a guide in scope every stamp its steps read.</summary>
    public IReadOnlyList<string> WarmStamps { get; private set; }

    private static void AddIndex<TKey>(Dictionary<TKey, List<int>> map, TKey key, int step)
    {
        if (!map.TryGetValue(key, out var list))
            map[key] = list = new List<int>();

        if (!list.Contains(step))
            list.Add(step);
    }

    private static IReadOnlyDictionary<TKey, IReadOnlyList<int>> Freeze<TKey>(Dictionary<TKey, List<int>> map)
    {
        var frozen = new Dictionary<TKey, IReadOnlyList<int>>(map.Count);

        foreach (var kv in map)
            frozen[kv.Key] = kv.Value.ToArray();

        return frozen;
    }

    /// <summary>The registry row a step's detector condition reads and the server writes: <c>QuestTracker:&lt;guideId&gt;:&lt;stepId&gt;</c>. The only place the name is built.</summary>
    public string DetectorStamp(int stepIndex) => stampByStep[stepIndex];

    private readonly string[] stampByStep;

    /// <summary>
    /// The registry row of a player's by-hand mark on a step: <c>QuestTracker:&lt;guideId&gt;:&lt;stepId&gt;:mark</c>. The only place the name is
    /// built. A step id cannot hold a colon, so no step's DetectorStamp can equal another step's MarkStamp.
    /// </summary>
    public string MarkStamp(int stepIndex) => markStampByStep[stepIndex];

    private readonly string[] markStampByStep;

    private readonly bool[] latchable;

    /// <summary>
    /// Whether the step keeps a latch row (<see cref="LatchStamp"/>): its condition holds no detector leaf (those read their own row
    /// already), or is an anyOf of a kill and an item only, and is not manual (which never holds). The planner writes the row when the step's own condition is observed true while
    /// the step is reachable; the evaluator then counts the row, held in this run, as done.
    /// </summary>
    public bool IsLatchable(int stepIndex) => latchable[stepIndex];

    private const string LatchSuffix = ":latch";

    /// <summary>The row that latches the step: its detector row, or <c>...:latch</c> for a kill-or-item step.</summary>
    public string LatchStamp(int stepIndex) => latchStampByStep[stepIndex];

    private readonly string[] latchStampByStep;

    /// <summary>The latch row names of every latchable step, OrdinalIgnoreCase.</summary>
    public IReadOnlySet<string> LatchStamps { get; }

    internal const string MarkSuffix = ":mark";

    /// <summary>The tail of <see cref="RunMarkerStamp"/>.</summary>
    public const string RunMarkerSuffix = "::again";

    /// <summary>Whether the player may mark this step done by hand: any optional step, and any required step the guide flags bypassable.</summary>
    public bool IsMarkable(int stepIndex) => Steps[stepIndex].Optional || Steps[stepIndex].Bypassable;

    /// <summary>The mark row names of every markable step, OrdinalIgnoreCase.</summary>
    public IReadOnlySet<string> MarkStamps { get; }

    /// <summary>The prefix of every derived row. Excluded from quest stamps (QuestStamps.ExcludedPrefixes) and refused in authored stamp names (lint).</summary>
    public const string DetectorStampPrefix = "QuestTracker:";

    /// <summary>The derived row names of every step that carries a detector condition, OrdinalIgnoreCase.</summary>
    public IReadOnlySet<string> DetectorStamps { get; }

    /// <summary>Hook filter: a stamp this guide reads (<see cref="ReferencedStamps"/>) or one of its own derived rows (detector, latch or mark).</summary>
    public bool WatchesStamp(string name) => ReferencedStamps.Contains(name) || DetectorStamps.Contains(name) || MarkStamps.Contains(name) || LatchStamps.Contains(name)
        || (RepeatFinishStamp != null && string.Equals(RunMarkerStamp, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Creature wcid to the indexes of the steps whose kill detector lists it.</summary>
    public IReadOnlyDictionary<int, IReadOnlyList<int>> KillSteps { get; }

    /// <summary>Landblock id to the indexes of the steps whose enter detector's set holds it.</summary>
    public IReadOnlyDictionary<ushort, IReadOnlyList<int>> EnterSteps { get; }

    /// <summary>Item wcid to the indexes of the steps whose hand-in detector lists it.</summary>
    public IReadOnlyDictionary<int, IReadOnlyList<int>> HandInSteps { get; }

    /// <summary>Npc wcid to the indexes of the steps whose talk detector lists it.</summary>
    public IReadOnlyDictionary<int, IReadOnlyList<int>> TalkSteps { get; }

    /// <summary>
    /// The registry row that says this guide was finished in the current run: <c>QuestTracker:&lt;guideId&gt;</c>. The only place the name is
    /// built. A guide or step id cannot hold a colon, so it never equals a step row (<c>QuestTracker:&lt;g&gt;:&lt;step&gt;</c>). Like every derived row it is
    /// deliberately NOT in <see cref="ReferencedStamps"/> and is excluded from quest stamps by the <see cref="DetectorStampPrefix"/> prefix.
    /// </summary>
    public string CompletionStamp { get; }

    /// <summary>Optional <c>next</c> block: which guide the tracker starts when this one is left or completed. Null = no chaining.</summary>
    public QuestGuideNext Next { get; }

    /// <summary>The realm id (0 = retail) an enter step counts in. Guide field <c>realm</c>.</summary>
    public int Realm { get; }

    /// <summary>The detector condition inside a step's done tree (the first, when a broken guide has several), or null.</summary>
    public static QuestCondition DetectorOf(QuestCondition c)
    {
        switch (c)
        {
            case KillCondition or EnterCondition or HandInCondition or TalkCondition:
                return c;
            case AllOfCondition a:
                foreach (var child in a.Children)
                    if (DetectorOf(child) is { } found)
                        return found;
                break;
            case AnyOfCondition o:
                foreach (var child in o.Children)
                    if (DetectorOf(child) is { } found)
                        return found;
                break;
        }

        return null;
    }

    /// <summary>How many detector leaves a condition tree holds (the lint allows at most one per step).</summary>
    public static int CountDetectors(QuestCondition c) => c switch
    {
        KillCondition or EnterCondition or HandInCondition or TalkCondition => 1,
        AllOfCondition a => a.Children.Sum(CountDetectors),
        AnyOfCondition o => o.Children.Sum(CountDetectors),
        _ => 0,
    };

    public int Version { get; }
    public string Id { get; }
    public string Title { get; }
    public QuestGuideTier Tier { get; }
    public bool Exclusive { get; }

    /// <summary>Guide field <c>group</c> (default false): the quest needs a fellowship, so Random offers it only to a character in one.</summary>
    public bool NeedsGroup { get; }

    /// <summary>Guide field <c>random</c> (default true): false means Random never offers it.</summary>
    public bool OfferedByRandom { get; }
    public QuestGuideLevel Level { get; }
    public QuestGuideGiver Giver { get; }
    public QuestGuideRepeat Repeat { get; }
    public IReadOnlyList<QuestCondition> Requires { get; }

    /// <summary>
    /// Display and walk only (design 4.2): the guides whose completion the <see cref="Requires"/> gate stands for, in file order. Never a gate:
    /// <see cref="Requires"/> stays the single gate. Empty when the key is absent; the lint needs a non-empty <see cref="Requires"/> beside it.
    /// </summary>
    public IReadOnlyList<string> RequiresGuides { get; }
    public QuestGuideSpoilers Spoilers { get; }

    /// <summary>The curated rewards block, or null when the guide has none.</summary>
    public QuestGuideRewards Rewards { get; }
    public string WikiUrl { get; }
    public QuestGuideSource Source { get; }
    public IReadOnlyDictionary<string, IReadOnlyList<ushort>> LandblockSets { get; }
    public IReadOnlyList<QuestGuideStep> Steps { get; }
    public QuestCondition Complete { get; }

    /// <summary>Guide key <c>killTask</c>: true makes the guide a kill task, false takes it out, null leaves it to the rule (<see cref="KillTaskCatalog"/>).</summary>
    public bool? KillTask { get; }

    /// <summary>Optional <c>season</c> gate (null for an all-year guide). Guide level only; the open/closed rule is <see cref="QuestSeason"/>.</summary>
    public QuestGuideSeason Season { get; }

    /// <summary>Optional: a landblockSets key. While this is the primary quest and the player's landblock is outside that set, the tracker clears it.</summary>
    public string UntrackOnLeave { get; }

    /// <summary>Every stamp name this guide reads (conditions, repeat stamps), OrdinalIgnoreCase.</summary>
    public IReadOnlySet<string> ReferencedStamps { get; }

    /// <summary>Every wcid a hasItem condition reads.</summary>
    public IReadOnlySet<int> ReferencedItemWcids { get; }

    private static void Collect(QuestCondition c, HashSet<string> stamps, HashSet<int> wcids)
    {
        switch (c)
        {
            case StampCondition s: stamps.Add(s.Stamp); break;
            case StampCountCondition sc: stamps.Add(sc.Stamp); break;
            case HasItemCondition h: wcids.Add(h.Wcid); break;
            case AllOfCondition a:
                foreach (var child in a.Children) Collect(child, stamps, wcids);
                break;
            case AnyOfCondition o:
                foreach (var child in o.Children) Collect(child, stamps, wcids);
                break;
        }
    }

    private static void AddDetectorWcids(QuestCondition c, HashSet<int> all)
    {
        switch (c)
        {
            case KillCondition k:
                foreach (var w in k.Wcids) all.Add(w);
                break;
            case HandInCondition h:
                foreach (var w in h.Wcids) all.Add(w);
                foreach (var n in h.Npcs) all.Add(n);
                break;
            case TalkCondition t:
                foreach (var n in t.Npcs) all.Add(n);
                break;
            case AllOfCondition a:
                foreach (var child in a.Children) AddDetectorWcids(child, all);
                break;
            case AnyOfCondition o:
                foreach (var child in o.Children) AddDetectorWcids(child, all);
                break;
        }
    }

    /// <summary>Every wcid named by a giver, step npc, by-wcid location, kill, hand-in or talk detector (for the CI lint's wcid-exists check), plus the item wcids.</summary>
    public IReadOnlySet<int> AllWcids()
    {
        var all = new HashSet<int>(ParticipantWcids());

        // The window generator is a weenie the CI wcid-exists check must cover (a typo would otherwise read as "no dates" in silence).
        // It takes no part in the quest, so ParticipantWcids (the reward candidates) leaves it out.
        if (Season?.WindowGenerator is int gen && gen > 0)
            all.Add(gen);

        return all;
    }

    /// <summary>AllWcids without the season's window generator: the weenies that actually take part in the quest.</summary>
    public IReadOnlySet<int> ParticipantWcids()
    {
        var all = new HashSet<int>(ReferencedItemWcids);

        if (Giver != null && Giver.Wcid > 0)
            all.Add(Giver.Wcid);

        foreach (var s in Steps)
        {
            if (s.Npc is int n)
                all.Add(n);
            if (s.Pin is ByWcidLocation p)
                all.Add(p.Wcid);
            AddDetectorWcids(s.Done, all);
            foreach (var v in s.Via ?? Array.Empty<QuestLocation>())
                if (v is ByWcidLocation w)
                    all.Add(w.Wcid);
        }

        return all;
    }
}
