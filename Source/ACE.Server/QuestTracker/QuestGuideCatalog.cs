using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;

using log4net;

using ACE.Server.Managers;
using ACE.Server.WorldEvents;

namespace ACE.Server.QuestTracker;

/// <summary>
/// The Quest Tracker guide catalog: one JSON file per quest in Content/quest-guides/, loaded at boot and on @questguides reload.
/// Design: 2026-12-05 quest tracker design, sections 1 and 2.1. The schema is in Content/quest-guides/README.md.
///
/// Mirrors <c>DriftTierStore</c>: <see cref="Parse"/> and <see cref="Lint"/> are pure, <see cref="Load"/> reads one folder, and
/// <see cref="LoadFromServerConfig"/> resolves Content/quest-guides through content_folder. A file that breaks any rule is dropped
/// with ONE diagnostic line (never half-loaded); the other files still load. None of them throws.
///
/// The current catalog lives in one static reference read with <see cref="Current"/> and swapped atomically by <see cref="Reload"/>
/// (Volatile.Read / Volatile.Write), so a reader sees either the old or the new catalog, never a mix.
///
/// Condition nesting depth: a leaf condition has depth 1, and each allOf / anyOf adds one, so at most 4 means three nested
/// combinators over a leaf. Comments and trailing commas are accepted in the JSON.
/// </summary>
public sealed class QuestGuideCatalog
{
    private static readonly ILog log = LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);

    public const int SchemaVersion = 1;
    public const string FolderName = "quest-guides";

    public const int MaxTitleBytes = 64;
    public const int MaxStepTextBytes = 160;
    public const int MinSteps = 1;
    public const int MaxSteps = 32;
    public const int MaxNextGuides = 8;

    /// <summary>A step's <c>parts</c> list holds 2 to 32 entries (the wire's sub-step cap).</summary>
    public const int MinParts = 2;
    public const int MaxParts = 32;

    /// <summary>Most guide ids a <c>requiresGuides</c> list may name (design 4.2).</summary>
    public const int MaxRequiresGuides = 4;

    /// <summary>Most bytes a <c>season.event</c> name may hold.</summary>
    public const int MaxSeasonEventBytes = 64;
    public const int MaxConditionDepth = 4;
    public const int MaxStampLength = 100;
    public const int MaxWikiUrlBytes = 200;
    public const int MaxAttributionBytes = 96;

    public const string BadFile = "bad file";
    public const string BadId = "bad id";
    public const string BadField = "bad field";

    private static readonly Regex IdPattern = new Regex("^[A-Za-z0-9_-]{1,48}$", RegexOptions.CultureInvariant);

    /// <summary>Quest stamp names in the registry are printable ASCII without spaces (letters, digits and a few of ' ( ) - _ @).</summary>
    private static readonly Regex StampPattern = new Regex("^[\\x21-\\x7E]{1,100}$", RegexOptions.CultureInvariant);

    private static readonly JsonDocumentOptions DocOptions = new JsonDocumentOptions
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly QuestGuideWrap[] NoWraps = Array.Empty<QuestGuideWrap>();

    public static readonly QuestGuideCatalog Empty = new QuestGuideCatalog(new List<QuestGuide>(), new List<string>(), 0, null);

    private static QuestGuideCatalog current = Empty;

    private readonly Dictionary<string, QuestGuide> byId;
    private readonly Dictionary<string, IReadOnlyList<string>> byStamp;
    private readonly HashSet<int> killDetectorWcids;
    private readonly HashSet<int> handInDetectorWcids;
    private readonly HashSet<int> talkDetectorWcids;
    private readonly HashSet<int> itemReadWcids;
    private readonly Dictionary<string, QuestGuide> signGuides;
    private readonly Dictionary<QuestGuide, QuestGuideWrap[]> wraps = new Dictionary<QuestGuide, QuestGuideWrap[]>();

    private QuestGuideCatalog(List<QuestGuide> guides, List<string> diagnostics, int droppedFiles, string folder)
    {
        Guides = guides;
        Diagnostics = diagnostics;
        DroppedFiles = droppedFiles;
        Folder = folder;
        byId = guides.ToDictionary(g => g.Id, StringComparer.OrdinalIgnoreCase);

        var stamps = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var g in guides)
        {
            foreach (var stamp in g.ReferencedStamps)
            {
                if (!stamps.TryGetValue(stamp, out var ids))
                    stamps[stamp] = ids = new List<string>();

                ids.Add(g.Id);
            }
        }

        byStamp = stamps.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<string>)kv.Value, StringComparer.OrdinalIgnoreCase);

        killDetectorWcids = new HashSet<int>(guides.SelectMany(g => g.KillSteps.Keys));
        handInDetectorWcids = new HashSet<int>(guides.SelectMany(g => g.HandInSteps.Keys));
        talkDetectorWcids = new HashSet<int>(guides.SelectMany(g => g.TalkSteps.Keys));
        itemReadWcids = new HashSet<int>(guides.SelectMany(g => g.ReferencedItemWcids));

        // Bound steps: a step with parts gets its own parts guide; a wrapper step's guide link is bound to a synthetic guide of the inner
        // guide's steps. A link that does not resolve binds nothing (WrappedGuideFindings reports it).
        foreach (var g in guides)
        {
            List<QuestGuideWrap> bound = null;

            for (var i = 0; i < g.Steps.Count; i++)
            {
                var wrap = QuestGuideWrap.ForParts(g, i);
                var link = g.Steps[i].Guide;

                if (wrap == null && link?.Id != null && byId.TryGetValue(link.Id, out var inner))
                    wrap = QuestGuideWrap.TryBind(g, i, inner);

                if (wrap != null)
                    (bound ??= new List<QuestGuideWrap>()).Add(wrap);
            }

            if (bound != null)
                wraps[g] = bound.ToArray();
        }

        signGuides = BuildSignIndex(guides);
    }

    /// <summary>
    /// Drops every repeat-run sign that another guide's steps also read, then indexes what is left: each sign stamp belongs to exactly
    /// one guide.
    /// </summary>
    private static Dictionary<string, QuestGuide> BuildSignIndex(List<QuestGuide> guides)
    {
        // The guide that reads a stamp in its steps, or null when two or more do.
        var reader = new Dictionary<string, QuestGuide>(StringComparer.OrdinalIgnoreCase);
        var read = new List<string>();

        foreach (var g in guides)
        {
            read.Clear();

            foreach (var step in g.Steps)
                QuestGuide.CollectStampLeaves(step.Done, read);

            foreach (var stamp in read)
                reader[stamp] = !reader.TryGetValue(stamp, out var other) || ReferenceEquals(other, g) ? g : null;
        }

        var index = new Dictionary<string, QuestGuide>(StringComparer.OrdinalIgnoreCase);

        foreach (var g in guides)
        {
            g.DropSharedSigns(stamp => !reader.TryGetValue(stamp, out var only) || !ReferenceEquals(only, g));

            foreach (var stamp in g.RepeatSignStamps)
                index[stamp] = g;
        }

        return index;
    }

    /// <summary>The guide for which a write of this stamp can say a new run has begun, or null. One dictionary lookup: the stamp hook asks it for every quest write.</summary>
    public QuestGuide SignGuide(string stamp) => stamp != null && signGuides.TryGetValue(stamp, out var g) ? g : null;

    /// <summary>The bound wrapped steps of this guide, in step order; an empty array (never null) when it has none. Allocation-free.</summary>
    public IReadOnlyList<QuestGuideWrap> WrapsOf(QuestGuide guide)
        => guide != null && wraps.TryGetValue(guide, out var w) ? w : NoWraps;

    /// <summary>The bound link on this wrapper step, or null when the step has none (or its link did not resolve).</summary>
    public QuestGuideWrap WrapAt(QuestGuide guide, int stepIndex)
    {
        if (guide == null || !wraps.TryGetValue(guide, out var w))
            return null;

        for (var i = 0; i < w.Length; i++)
            if (w[i].StepIndex == stepIndex)
                return w[i];

        return null;
    }

    // Tracked filters: the wrapper's own answer, or any of its bound guides'. Plain for-loops over the array: the kill filter runs on the victim's thread.

    public bool TrackedWatchesKill(QuestGuide g, int wcid)
    {
        if (g.KillSteps.ContainsKey(wcid))
            return true;

        var w = WrapsOf(g);

        for (var i = 0; i < w.Count; i++)
            if (w[i].Bound.KillSteps.ContainsKey(wcid))
                return true;

        return false;
    }

    public bool TrackedWatchesTalk(QuestGuide g, int npcWcid)
    {
        if (g.TalkSteps.ContainsKey(npcWcid))
            return true;

        var w = WrapsOf(g);

        for (var i = 0; i < w.Count; i++)
            if (w[i].Bound.TalkSteps.ContainsKey(npcWcid))
                return true;

        return false;
    }

    public bool TrackedHasEnterSteps(QuestGuide g)
    {
        if (g.EnterSteps.Count > 0)
            return true;

        var w = WrapsOf(g);

        for (var i = 0; i < w.Count; i++)
            if (w[i].Bound.EnterSteps.Count > 0)
                return true;

        return false;
    }

    public bool TrackedHasLatches(QuestGuide g)
    {
        if (g.LatchStamps.Count > 0)
            return true;

        var w = WrapsOf(g);

        for (var i = 0; i < w.Count; i++)
            if (w[i].Bound.LatchStamps.Count > 0)
                return true;

        return false;
    }

    public bool TrackedWatchesStamp(QuestGuide g, string name)
    {
        if (g.WatchesStamp(name))
            return true;

        var w = WrapsOf(g);

        for (var i = 0; i < w.Count; i++)
            if (w[i].Bound.WatchesStamp(name))
                return true;

        return false;
    }

    public bool TrackedReadsItem(QuestGuide g, int wcid)
    {
        if (g.ReferencedItemWcids.Contains(wcid))
            return true;

        var w = WrapsOf(g);

        for (var i = 0; i < w.Count; i++)
            if (w[i].Bound.ReferencedItemWcids.Contains(wcid))
                return true;

        return false;
    }

    public bool TrackedReadsAnyItem(QuestGuide g)
    {
        if (g.ReferencedItemWcids.Count > 0)
            return true;

        var w = WrapsOf(g);

        for (var i = 0; i < w.Count; i++)
            if (w[i].Bound.ReferencedItemWcids.Count > 0)
                return true;

        return false;
    }

    /// <summary>
    /// The cross-guide half of the wrapped-step rules, shared by the server load (reported, never drops the file: the wrapper stays loaded, unbound)
    /// and the CI lint. One finding per broken link: the target is not a loaded guide, the id is not the target's id case-exactly, <c>through</c> is
    /// not a step id of the target (case-exact), or the target itself holds a wrapped step (depth 1, which also rules out any longer cycle). Pure.
    /// </summary>
    public static IReadOnlyList<string> WrappedGuideFindings(IReadOnlyList<(QuestGuide Guide, string FileName)> guides)
    {
        var found = new List<string>();
        var byId = new Dictionary<string, QuestGuide>(StringComparer.OrdinalIgnoreCase);

        foreach (var (g, _) in guides)
            byId.TryAdd(g.Id, g);

        foreach (var (g, file) in guides)
            for (var i = 0; i < g.Steps.Count; i++)
            {
                var link = g.Steps[i].Guide;

                if (link == null || link.Id == null)
                    continue;

                var at = $"$.steps[{i}].guide";

                if (!byId.TryGetValue(link.Id, out var target))
                    found.Add($"{file}: {BadField}: {at}.id names '{link.Id}', which is not a loaded guide");
                else if (!string.Equals(link.Id, target.Id, StringComparison.Ordinal))
                    found.Add($"{file}: {BadField}: {at}.id names '{link.Id}', which must match the guide id '{target.Id}' case-exactly");
                else if (ReferenceEquals(target, g))
                    continue; // naming itself is refused per guide
                else if (!target.Steps.Any(s => string.Equals(s.Id, link.Through, StringComparison.Ordinal)))
                    found.Add($"{file}: {BadField}: {at}.through '{link.Through}' is not a step id of '{target.Id}'");
                else if (target.Steps.Any(s => s.Guide != null))
                    found.Add($"{file}: {BadField}: {at}.id names '{target.Id}', which itself holds a wrapped step (a wrapped guide may not wrap another)");
            }

        return found;
    }

    /// <summary>True when any loaded guide has a hand-in detector naming this item wcid (the hand-in hooks' one cheap filter).</summary>
    public bool HasHandInDetector(uint wcid) => wcid <= int.MaxValue && handInDetectorWcids.Contains((int)wcid);

    /// <summary>True when any loaded guide has a talk detector naming this npc wcid (the NPC-use hook's one cheap filter).</summary>
    public bool HasTalkDetector(uint wcid) => wcid <= int.MaxValue && talkDetectorWcids.Contains((int)wcid);

    /// <summary>True when any loaded guide reads this item wcid (a hasItem condition): the item-change hook's one cheap filter for the step latches.</summary>
    public bool ReadsItem(uint wcid) => wcid <= int.MaxValue && itemReadWcids.Contains((int)wcid);

    /// <summary>True when any loaded guide reads any item. A container moving changes the counts of everything inside it.</summary>
    public bool ReadsAnyItem => itemReadWcids.Count > 0;

    /// <summary>
    /// True when any loaded guide has a kill detector naming this creature wcid. The one check a death pays for a creature no guide
    /// names: a single HashSet lookup, no allocation, no player read.
    /// </summary>
    public bool HasKillDetector(uint wcid) => wcid <= int.MaxValue && killDetectorWcids.Contains((int)wcid);

    /// <summary>Test seam: a catalog over hand-built guides, skipping the file read and the lint (so a test can hold a guide the lint would refuse).</summary>
    internal static QuestGuideCatalog FromGuides(IEnumerable<QuestGuide> guides)
        => new QuestGuideCatalog(guides.OrderBy(g => g.Id, StringComparer.Ordinal).ToList(), new List<string>(), 0, null);

    /// <summary>The guides that passed the lint, ordered by id.</summary>
    public IReadOnlyList<QuestGuide> Guides { get; }

    /// <summary>One line per dropped file or folder-level problem.</summary>
    public IReadOnlyList<string> Diagnostics { get; }

    /// <summary>How many files were refused (a lint failure, an unreadable file, or a duplicate id).</summary>
    public int DroppedFiles { get; }

    /// <summary>The folder this catalog was read from (null for a parsed or empty catalog).</summary>
    public string Folder { get; }

    /// <summary>
    /// <see cref="ContentSha"/> of <see cref="Folder"/>, taken once when the server loaded or reloaded the catalog (<see cref="LoadFromServerConfig"/>), so
    /// a /test ping reads a field and never hashes. Null for a catalog the server did not load from a folder (empty, parsed, or a test's), or when hashing failed.
    /// </summary>
    public string ContentShaAtLoad { get; private set; }

    /// <summary>Lookup by guide id, OrdinalIgnoreCase; null when absent.</summary>
    public QuestGuide Get(string id) => id != null && byId.TryGetValue(id, out var g) ? g : null;

    /// <summary>The ids of every guide that reads this stamp, OrdinalIgnoreCase; empty when none.</summary>
    public IReadOnlyList<string> GuideIdsForStamp(string stamp)
        => stamp != null && byStamp.TryGetValue(stamp, out var ids) ? ids : Array.Empty<string>();

    /// <summary>Every stamp name any loaded guide reads.</summary>
    public IEnumerable<string> IndexedStamps => byStamp.Keys;

    // ---- the live catalog ------------------------------------------------------------------------------------------------

    /// <summary>The live catalog; <see cref="Empty"/> until <see cref="Initialize"/>.</summary>
    public static QuestGuideCatalog Current => Volatile.Read(ref current);

    /// <summary>Swaps the live catalog atomically (also the test seam).</summary>
    public static void SetCurrent(QuestGuideCatalog catalog) => Volatile.Write(ref current, catalog ?? Empty);

    /// <summary>Startup, next to DriftTierManager.Initialize. A missing folder is an empty catalog. Never throws.</summary>
    public static void Initialize() => Reload();

    /// <summary>Re-reads Content/quest-guides and swaps the live catalog. Never throws; returns the catalog now live.</summary>
    public static QuestGuideCatalog Reload()
    {
        // Serialised so two concurrent reloads cannot publish the older read last.
        lock (reloadLock)
        {
            var fresh = LoadFromServerConfig();
            Volatile.Write(ref current, fresh);
            return fresh;
        }
    }

    private static readonly object reloadLock = new object();

    // ---- parse ---------------------------------------------------------------------------------------------------------------

    /// <summary>Guide is null when the file could not be parsed, and Diagnostics then says why (one entry).</summary>
    public sealed record ParseResult(QuestGuide Guide, IReadOnlyList<string> Diagnostics);

    private sealed class GuideFormatException : Exception
    {
        public GuideFormatException(string field, string why) : base($"{field} {why}") { }
    }

    /// <summary>
    /// Structural parse of one file's text. <paramref name="fileName"/> is only used to prefix the diagnostic. Checks shape and
    /// types (a condition must be exactly one of the closed kinds), not the value rules: those are <see cref="Lint"/>. Pure.
    /// </summary>
    public static ParseResult Parse(string json, string fileName)
    {
        try
        {
            using var doc = JsonDocument.Parse(json ?? string.Empty, DocOptions);
            var root = doc.RootElement;

            if (root.ValueKind != JsonValueKind.Object)
                throw new GuideFormatException("$", "must be a JSON object");

            RejectUnknown(root, "$", "version", "id", "title", "tier", "exclusive", "level", "giver", "repeat", "requires",
                "spoilers", "wikiUrl", "source", "landblockSets", "steps", "complete", "untrackOnLeave", "realm", "next", "rewards", "requiresGuides", "season", "group", "random", "killTask");

            var guide = new QuestGuide(
                version: ReqInt(root, "version", "$"),
                id: ReqString(root, "id", "$"),
                title: ReqString(root, "title", "$"),
                tier: ParseTier(ReqString(root, "tier", "$")),
                exclusive: OptBool(root, "exclusive", "$", false),
                level: ParseLevel(root),
                giver: ParseGiver(root),
                repeat: ParseRepeat(root),
                requires: ParseConditionList(root, "requires", "$", required: false),
                spoilers: ParseSpoilers(root),
                wikiUrl: OptString(root, "wikiUrl", "$"),
                source: ParseSource(root),
                landblockSets: ParseSets(root),
                steps: ParseSteps(root),
                complete: ParseCondition(Req(root, "complete", "$"), "complete"),
                untrackOnLeave: OptString(root, "untrackOnLeave", "$"),
                realm: OptInt(root, "realm", "$") ?? 0,
                next: ParseNext(root),
                rewards: ParseRewards(root),
                requiresGuides: ParseRequiresGuides(root),
                season: ParseSeason(root),
                needsGroup: OptBool(root, "group", "$", false),
                offeredByRandom: OptBool(root, "random", "$", true),
                killTask: Has(root, "killTask", out _) ? OptBool(root, "killTask", "$", false) : null);

            return new ParseResult(guide, Array.Empty<string>());
        }
        catch (GuideFormatException ex)
        {
            return new ParseResult(null, new[] { $"{fileName}: {BadField}: {ex.Message}" });
        }
        catch (JsonException ex)
        {
            return new ParseResult(null, new[] { $"{fileName}: {BadFile}: not valid JSON - {ex.Message}" });
        }
    }

    private static JsonElement Req(JsonElement obj, string name, string at)
    {
        if (!obj.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null)
            throw new GuideFormatException($"{at}.{name}", "is required");

        return v;
    }

    /// <summary>A typo in a key name must not silently change the guide, so every object kind is strict.</summary>
    private static void RejectUnknown(JsonElement obj, string at, params string[] allowed)
    {
        foreach (var p in obj.EnumerateObject())
            if (!allowed.Contains(p.Name, StringComparer.Ordinal))
                throw new GuideFormatException(at, $"has unknown key '{p.Name}' (allowed: {string.Join(", ", allowed)})");
    }

    private static bool Has(JsonElement obj, string name, out JsonElement v)
        => obj.TryGetProperty(name, out v) && v.ValueKind != JsonValueKind.Null;

    private static int ReqInt(JsonElement obj, string name, string at) => AsInt(Req(obj, name, at), $"{at}.{name}");

    private static int AsInt(JsonElement v, string path)
    {
        if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var i))
            throw new GuideFormatException(path, "must be an integer");

        return i;
    }

    /// <summary>A wcid or a list of them: {"kill": 5} and {"kill": [5, 6]} both read as a list.</summary>
    private static IReadOnlyList<int> ReqIntList(JsonElement obj, string name, string at)
    {
        var v = Req(obj, name, at);
        var path = $"{at}.{name}";

        if (v.ValueKind == JsonValueKind.Array)
            return AsArray(v, path).Select((e, i) => AsInt(e, $"{path}[{i}]")).ToList();

        return new[] { AsInt(v, path) };
    }

    private static int? OptInt(JsonElement obj, string name, string at)
        => Has(obj, name, out var v) ? AsInt(v, $"{at}.{name}") : null;

    private static double AsDouble(JsonElement v, string path)
    {
        if (v.ValueKind != JsonValueKind.Number || !v.TryGetDouble(out var d))
            throw new GuideFormatException(path, "must be a number");

        return d;
    }

    private static double ReqDouble(JsonElement obj, string name, string at) => AsDouble(Req(obj, name, at), $"{at}.{name}");

    private static string AsString(JsonElement v, string path)
    {
        if (v.ValueKind != JsonValueKind.String)
            throw new GuideFormatException(path, "must be a string");

        return v.GetString();
    }

    private static string ReqString(JsonElement obj, string name, string at) => AsString(Req(obj, name, at), $"{at}.{name}");

    private static string OptString(JsonElement obj, string name, string at)
        => Has(obj, name, out var v) ? AsString(v, $"{at}.{name}") : null;

    private static bool OptBool(JsonElement obj, string name, string at, bool dflt)
    {
        if (!Has(obj, name, out var v))
            return dflt;

        if (v.ValueKind != JsonValueKind.True && v.ValueKind != JsonValueKind.False)
            throw new GuideFormatException($"{at}.{name}", "must be true or false");

        return v.GetBoolean();
    }

    private static JsonElement[] AsArray(JsonElement v, string path)
    {
        if (v.ValueKind != JsonValueKind.Array)
            throw new GuideFormatException(path, "must be an array");

        return v.EnumerateArray().ToArray();
    }

    /// <summary>A cell or landblock id: a JSON number, or a string "0x..." (hex) or digits (decimal).</summary>
    private static long AsCellNumber(JsonElement v, string path)
    {
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n))
            return n;

        if (v.ValueKind == JsonValueKind.String)
        {
            var s = v.GetString().Trim();

            if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                if (long.TryParse(s.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var h))
                    return h;
            }
            else if (long.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var d))
                return d;
        }

        throw new GuideFormatException(path, "must be an integer or a \"0x...\" hex string");
    }

    private static QuestGuideTier ParseTier(string s) => s switch
    {
        "A" => QuestGuideTier.A,
        "B" => QuestGuideTier.B,
        "C" => QuestGuideTier.C,
        _ => throw new GuideFormatException("$.tier", $"'{s}' must be A, B or C"),
    };

    private static QuestGuideSpoilers ParseSpoilers(JsonElement root)
    {
        var s = OptString(root, "spoilers", "$");

        return s switch
        {
            null => QuestGuideSpoilers.All,
            "all" => QuestGuideSpoilers.All,
            "hideFuture" => QuestGuideSpoilers.HideFuture,
            _ => throw new GuideFormatException("$.spoilers", $"'{s}' must be all or hideFuture"),
        };
    }

    private static QuestGuideLevel ParseLevel(JsonElement root)
    {
        if (!Has(root, "level", out var l))
            return new QuestGuideLevel(null, null, null);

        if (l.ValueKind != JsonValueKind.Object)
            throw new GuideFormatException("$.level", "must be an object");

        RejectUnknown(l, "$.level", "min", "recommended", "max", "recommendedMax");
        return new QuestGuideLevel(OptInt(l, "min", "$.level"), OptInt(l, "recommended", "$.level"), OptInt(l, "max", "$.level"),
            OptInt(l, "recommendedMax", "$.level"));
    }

    private static QuestGuideGiver ParseGiver(JsonElement root)
    {
        if (!Has(root, "giver", out var g))
            return null;

        if (g.ValueKind != JsonValueKind.Object)
            throw new GuideFormatException("$.giver", "must be an object");

        RejectUnknown(g, "$.giver", "wcid", "name");
        return new QuestGuideGiver(ReqInt(g, "wcid", "$.giver"), OptString(g, "name", "$.giver"));
    }

    private static QuestGuideRepeat ParseRepeat(JsonElement root)
    {
        if (!Has(root, "repeat", out var r))
            return new QuestGuideRepeat(null, null);

        if (r.ValueKind != JsonValueKind.Object)
            throw new GuideFormatException("$.repeat", "must be an object");

        RejectUnknown(r, "$.repeat", "resetOn", "cooldownStamp", "kind", "untimedFinish");
        return new QuestGuideRepeat(OptString(r, "resetOn", "$.repeat"), OptString(r, "cooldownStamp", "$.repeat"), OptString(r, "kind", "$.repeat"),
            OptBool(r, "untimedFinish", "$.repeat", false));
    }

    private static QuestGuideNext ParseNext(JsonElement root)
    {
        if (!Has(root, "next", out var n))
            return null;

        if (n.ValueKind != JsonValueKind.Object)
            throw new GuideFormatException("$.next", "must be an object");

        RejectUnknown(n, "$.next", "on", "guides");

        var on = ReqString(n, "on", "$.next") switch
        {
            "leave" => QuestGuideNextOn.Leave,
            "complete" => QuestGuideNextOn.Complete,
            var other => throw new GuideFormatException("$.next.on", $"'{other}' must be leave or complete"),
        };

        var list = new List<QuestGuideNextCandidate>();
        var arr = AsArray(Req(n, "guides", "$.next"), "$.next.guides");

        for (var i = 0; i < arr.Length; i++)
        {
            var at = $"$.next.guides[{i}]";

            if (arr[i].ValueKind != JsonValueKind.Object)
                throw new GuideFormatException(at, "must be an object");

            RejectUnknown(arr[i], at, "id", "at");
            list.Add(new QuestGuideNextCandidate(ReqString(arr[i], "id", at), OptString(arr[i], "at", at)));
        }

        return new QuestGuideNext(on, list);
    }

    /// <summary>requiresGuides: an array of guide id strings, display and walk only. Shape only here; the count, id pattern and links are <see cref="Lint"/>.</summary>
    private static IReadOnlyList<string> ParseRequiresGuides(JsonElement root)
    {
        if (!Has(root, "requiresGuides", out var v))
            return Array.Empty<string>();

        var arr = AsArray(v, "$.requiresGuides");

        if (arr.Length == 0)
            throw new GuideFormatException("$.requiresGuides", $"is empty, must name 1-{MaxRequiresGuides} guide id(s) or be left out");

        return arr.Select((e, i) => AsString(e, $"$.requiresGuides[{i}]")).ToList();
    }

    /// <summary>season: {event, windowGenerator?}, guide level only (a step has its own closed key list, so a step-level season is an unknown key). Shape only here; the value rules are <see cref="Lint"/>.</summary>
    private static QuestGuideSeason ParseSeason(JsonElement root)
    {
        if (!Has(root, "season", out var s))
            return null;

        if (s.ValueKind != JsonValueKind.Object)
            throw new GuideFormatException("$.season", "must be an object");

        RejectUnknown(s, "$.season", "event", "windowGenerator");

        return new QuestGuideSeason(ReqString(s, "event", "$.season"), OptInt(s, "windowGenerator", "$.season"));
    }

    private static QuestGuideRewards ParseRewards(JsonElement root)
    {
        if (!Has(root, "rewards", out var r))
            return null;

        if (r.ValueKind != JsonValueKind.Object)
            throw new GuideFormatException("$.rewards", "must be an object");

        RejectUnknown(r, "$.rewards", "mode", "categories", "lines");

        return new QuestGuideRewards(
            ReqString(r, "mode", "$.rewards"),
            ParseStringArray(r, "categories", "$.rewards"),
            ParseStringArray(r, "lines", "$.rewards"));
    }

    /// <summary>An optional array of strings; absent reads as empty.</summary>
    private static IReadOnlyList<string> ParseStringArray(JsonElement obj, string name, string at)
    {
        if (!Has(obj, name, out var el))
            return Array.Empty<string>();

        if (el.ValueKind != JsonValueKind.Array)
            throw new GuideFormatException($"{at}.{name}", "must be an array of strings");

        var list = new List<string>();
        var i = 0;

        foreach (var item in el.EnumerateArray())
            list.Add(AsString(item, $"{at}.{name}[{i++}]"));

        return list;
    }

    private static QuestGuideSource ParseSource(JsonElement root)
    {
        if (!Has(root, "source", out var s))
            return null;

        if (s.ValueKind != JsonValueKind.Object)
            throw new GuideFormatException("$.source", "must be an object");

        RejectUnknown(s, "$.source", "kind", "page", "url", "revid", "licence", "attribution");
        long? revid = null;

        if (Has(s, "revid", out var rv))
        {
            if (rv.ValueKind != JsonValueKind.Number || !rv.TryGetInt64(out var r))
                throw new GuideFormatException("$.source.revid", "must be an integer");

            revid = r;
        }

        return new QuestGuideSource(
            OptString(s, "kind", "$.source"), OptString(s, "page", "$.source"), OptString(s, "url", "$.source"),
            revid, OptString(s, "licence", "$.source"), OptString(s, "attribution", "$.source"));
    }

    private static IReadOnlyDictionary<string, IReadOnlyList<ushort>> ParseSets(JsonElement root)
    {
        var sets = new Dictionary<string, IReadOnlyList<ushort>>(StringComparer.Ordinal);

        if (!Has(root, "landblockSets", out var el))
            return sets;

        if (el.ValueKind != JsonValueKind.Object)
            throw new GuideFormatException("$.landblockSets", "must be an object");

        foreach (var prop in el.EnumerateObject())
        {
            var path = $"$.landblockSets.{prop.Name}";
            var list = new List<ushort>();

            foreach (var item in AsArray(prop.Value, path))
            {
                var n = AsCellNumber(item, path);

                if (n < 0 || n > ushort.MaxValue)
                    throw new GuideFormatException(path, $"entry {n} is not a 16-bit landblock id");

                list.Add((ushort)n);
            }

            sets[prop.Name] = list;
        }

        return sets;
    }

    private static IReadOnlyList<QuestGuideStep> ParseSteps(JsonElement root)
    {
        var steps = new List<QuestGuideStep>();
        var arr = AsArray(Req(root, "steps", "$"), "$.steps");

        for (var i = 0; i < arr.Length; i++)
        {
            var at = $"$.steps[{i}]";
            var s = arr[i];

            if (s.ValueKind != JsonValueKind.Object)
                throw new GuideFormatException(at, "must be an object");

            RejectUnknown(s, at, "id", "text", "done", "npc", "pin", "via", "optional", "bypassable", "guided", "guide", "parts");
            var via = ParseVia(s, at);

            steps.Add(new QuestGuideStep(
                Id: ReqString(s, "id", at),
                Text: ReqString(s, "text", at),
                Done: ParseCondition(Req(s, "done", at), $"{at}.done"),
                Npc: OptInt(s, "npc", at),
                Pin: Has(s, "pin", out var pin) ? ParseLocation(pin, $"{at}.pin") : null,
                Via: via,
                Optional: OptBool(s, "optional", at, false),
                Bypassable: OptBool(s, "bypassable", at, false),
                Guided: Has(s, "guided", out _) ? OptBool(s, "guided", at, false) : null,
                Guide: Has(s, "guide", out var inner) ? ParseInnerRef(inner, $"{at}.guide") : null,
                Parts: Has(s, "parts", out var parts) ? ParseParts(parts, $"{at}.parts") : null));
        }

        return steps;
    }

    /// <summary>The <c>via</c> list of a step or a part; empty when absent.</summary>
    private static List<QuestLocation> ParseVia(JsonElement obj, string at)
    {
        var via = new List<QuestLocation>();

        if (Has(obj, "via", out var v))
        {
            var vs = AsArray(v, $"{at}.via");

            for (var j = 0; j < vs.Length; j++)
                via.Add(ParseLocation(vs[j], $"{at}.via[{j}]"));
        }

        return via;
    }

    /// <summary>The <c>parts</c> of a step. Shape only; the count and the match with <c>done</c> are <see cref="Lint"/>.</summary>
    private static IReadOnlyList<QuestGuidePart> ParseParts(JsonElement el, string path)
    {
        var arr = AsArray(el, path);
        var parts = new List<QuestGuidePart>(arr.Length);

        for (var i = 0; i < arr.Length; i++)
        {
            var at = $"{path}[{i}]";
            var p = arr[i];

            if (p.ValueKind != JsonValueKind.Object)
                throw new GuideFormatException(at, "must be an object");

            RejectUnknown(p, at, "id", "text", "npc", "pin", "via");

            parts.Add(new QuestGuidePart(
                Id: ReqString(p, "id", at),
                Text: ReqString(p, "text", at),
                Npc: OptInt(p, "npc", at),
                Pin: Has(p, "pin", out var pin) ? ParseLocation(pin, $"{at}.pin") : null,
                Via: ParseVia(p, at)));
        }

        return parts;
    }

    private static QuestGuideInnerRef ParseInnerRef(JsonElement el, string at)
    {
        if (el.ValueKind != JsonValueKind.Object)
            throw new GuideFormatException(at, "must be an object with id and through");

        RejectUnknown(el, at, "id", "through");
        return new QuestGuideInnerRef(ReqString(el, "id", at), ReqString(el, "through", at));
    }

    private static IReadOnlyList<QuestCondition> ParseConditionList(JsonElement obj, string name, string at, bool required)
    {
        if (!Has(obj, name, out var v))
        {
            if (required)
                throw new GuideFormatException($"{at}.{name}", "is required");

            return Array.Empty<QuestCondition>();
        }

        var arr = AsArray(v, $"{at}.{name}");
        var list = new List<QuestCondition>(arr.Length);

        for (var i = 0; i < arr.Length; i++)
            list.Add(ParseCondition(arr[i], $"{at}.{name}[{i}]"));

        return list;
    }

    private static readonly HashSet<string> ConditionKeys = new HashSet<string>(StringComparer.Ordinal)
    {
        "stamp", "min", "stampCount", "need", "hasItem", "count", "allOf", "anyOf", "manual",
        "kill", "enter", "handIn", "npc", "talk", "allSteps",
    };

    private static QuestCondition ParseCondition(JsonElement el, string at)
    {
        if (el.ValueKind != JsonValueKind.Object)
            throw new GuideFormatException(at, "must be a condition object");

        var keys = el.EnumerateObject().Select(p => p.Name).ToList();

        foreach (var k in keys)
            if (!ConditionKeys.Contains(k))
                throw new GuideFormatException(at, $"has unknown condition key '{k}'");

        bool Is(params string[] expected) => keys.Count == expected.Length && expected.All(keys.Contains);

        if (Is("stamp"))
            return new StampCondition(ReqString(el, "stamp", at), null);

        if (Is("stamp", "min"))
            return new StampCondition(ReqString(el, "stamp", at), ReqInt(el, "min", at));

        if (Is("stampCount", "need"))
            return new StampCountCondition(ReqString(el, "stampCount", at), ReqInt(el, "need", at));

        if (Is("hasItem", "count"))
            return new HasItemCondition(ReqInt(el, "hasItem", at), ReqInt(el, "count", at));

        if (Is("allOf"))
            return new AllOfCondition(ParseConditionList(el, "allOf", at, required: true));

        if (Is("anyOf"))
            return new AnyOfCondition(ParseConditionList(el, "anyOf", at, required: true));

        if (Is("manual"))
        {
            if (!OptBool(el, "manual", at, false))
                throw new GuideFormatException($"{at}.manual", "must be true");

            return new ManualCondition();
        }

        if (Is("kill", "need"))
            return new KillCondition(ReqIntList(el, "kill", at), ReqInt(el, "need", at));

        if (Is("enter"))
            return new EnterCondition(ReqString(el, "enter", at));

        if (Is("handIn", "npc"))
            return new HandInCondition(ReqIntList(el, "handIn", at), ReqIntList(el, "npc", at));

        if (Is("talk"))
            return new TalkCondition(ReqIntList(el, "talk", at));

        if (Is("allSteps"))
        {
            if (!OptBool(el, "allSteps", at, false))
                throw new GuideFormatException($"{at}.allSteps", "must be true");

            return new AllStepsCondition();
        }

        throw new GuideFormatException(at, "is not one of stamp, stamp+min, stampCount+need, hasItem+count, allOf, anyOf, manual, kill+need, enter, handIn+npc, talk, allSteps");
    }

    private static QuestLocation ParseLocation(JsonElement el, string at)
    {
        if (el.ValueKind != JsonValueKind.Object)
            throw new GuideFormatException(at, "must be a location object");

        if (Has(el, "wcid", out _))
        {
            RejectUnknown(el, at, "wcid");
            return new ByWcidLocation(ReqInt(el, "wcid", at));
        }

        if (Has(el, "set", out _))
        {
            RejectUnknown(el, at, "set", "cell", "x", "y", "z");
            var cell = AsCellNumber(Req(el, "cell", at), $"{at}.cell");

            if (cell < 0 || cell > ushort.MaxValue)
                throw new GuideFormatException($"{at}.cell", "a relative cell must be 16-bit");

            return new RelativeLocation(ReqString(el, "set", at), (ushort)cell, ReqDouble(el, "x", at), ReqDouble(el, "y", at), ReqDouble(el, "z", at));
        }

        RejectUnknown(el, at, "cell", "x", "y", "z", "realm");
        var abs = AsCellNumber(Req(el, "cell", at), $"{at}.cell");

        if (abs < 0 || abs > uint.MaxValue)
            throw new GuideFormatException($"{at}.cell", "an absolute cell must be 32-bit");

        return new AbsoluteLocation((uint)abs, ReqDouble(el, "x", at), ReqDouble(el, "y", at), ReqDouble(el, "z", at), OptInt(el, "realm", at));
    }

    // ---- lint ----------------------------------------------------------------------------------------------------------------

    private static void LintRewards(QuestGuideRewards rewards, Action<string, string> bad)
    {
        if (rewards == null)
            return;

        var replace = rewards.Mode == QuestGuideRewards.Replace;

        if (!replace && rewards.Mode != QuestGuideRewards.Add)
            bad("$.rewards.mode", $"'{rewards.Mode}' must be add or replace");

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < rewards.Categories.Count; i++)
        {
            var token = rewards.Categories[i];

            if (ACE.Server.QuestStatus.QuestRewardCategories.FromToken(token) == null)
                bad($"$.rewards.categories[{i}]", $"'{token}' is not a reward category token");
            else if (!seen.Add(token))
                bad($"$.rewards.categories[{i}]", $"'{token}' is listed twice");
        }

        if (rewards.Mode == QuestGuideRewards.Add && rewards.Lines.Count > 0)
            bad("$.rewards.lines", "is not allowed under add (the lines are derived); use replace");

        if (replace && (rewards.Lines.Count < 1 || rewards.Lines.Count > QuestGuideRewards.MaxLines))
            bad("$.rewards.lines", $"has {rewards.Lines.Count} line(s), replace needs 1-{QuestGuideRewards.MaxLines}");

        if (rewards.Mode == QuestGuideRewards.Add && rewards.Categories.Count == 0)
            bad("$.rewards.categories", "is empty under add, which would change nothing");

        for (var i = 0; i < rewards.Lines.Count; i++)
            CheckText(rewards.Lines[i], $"$.rewards.lines[{i}]", QuestGuideRewards.MaxLineBytes, bad);
    }

    /// <summary>
    /// Every server-load rule, as one finding per broken rule (empty when clean). <paramref name="fileName"/> is the bare file name
    /// ("TrainingAcademy.json"); the id must equal it without the extension. Pure.
    /// </summary>
    public static IReadOnlyList<string> Lint(QuestGuide guide, string fileName)
    {
        var found = new List<string>();

        void Bad(string field, string why) => found.Add($"{fileName}: {BadField}: {field} {why}");

        if (guide == null)
        {
            found.Add($"{fileName}: {BadFile}: no guide to lint");
            return found;
        }

        if (guide.Version != SchemaVersion)
            Bad("$.version", $"is {guide.Version}, must be {SchemaVersion}");

        if (guide.Id == null || !IdPattern.IsMatch(guide.Id))
            found.Add($"{fileName}: {BadId}: '{guide.Id}' must match [A-Za-z0-9_-]{{1,48}}");
        else if (!string.Equals(guide.Id, Path.GetFileNameWithoutExtension(fileName), StringComparison.Ordinal))
            found.Add($"{fileName}: {BadId}: '{guide.Id}' must equal the file name without its extension");

        CheckText(guide.Title, "$.title", MaxTitleBytes, Bad);
        LintRewards(guide.Rewards, Bad);

        if (guide.KillTask == true && !KillTaskCatalog.TryFindCounterStep(guide, out _, out _))
            Bad("$.killTask", "true needs exactly one required step with a stampCount, and it must not be the last required step");

        if (guide.Steps.Count < MinSteps || guide.Steps.Count > MaxSteps)
            Bad("$.steps", $"has {guide.Steps.Count} step(s), must be {MinSteps}-{MaxSteps}");

        var stepIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < guide.Steps.Count; i++)
        {
            var step = guide.Steps[i];
            var at = $"$.steps[{i}]";

            if (step.Id == null || !IdPattern.IsMatch(step.Id))
                Bad($"{at}.id", $"'{step.Id}' must match [A-Za-z0-9_-]{{1,48}}");
            else if (!stepIds.Add(step.Id))
                Bad($"{at}.id", $"'{step.Id}' is used twice");

            CheckText(step.Text, $"{at}.text", MaxStepTextBytes, Bad);
            CheckCondition(step.Done, $"{at}.done", 1, Bad);

            // A step the player can mark by hand: an optional one always can (no field), so the flag is for a REQUIRED step with its own
            // condition. A manual step is already passed once a later step is done.
            if (step.Bypassable && step.Optional)
                Bad($"{at}.bypassable", "is only for a required step; an optional step can already be marked by hand");
            else if (step.Bypassable && step.Done is ManualCondition)
                Bad($"{at}.bypassable", "is not allowed on a manual step; it is already passed once a later step is done");

            if (step.Guided != null && !step.Optional)
                Bad($"{at}.guided", "is only for an optional step; a required step is already guided");
            else if (step.Guided == true && step.Done is ManualCondition)
                Bad($"{at}.guided", "is not allowed on a manual step; it can never be done, so a skip would be its only outcome");

            if (step.Npc is int npc && npc <= 0)
                Bad($"{at}.npc", "must be above 0");

            if (step.Guide != null)
            {
                if (step.Guide.Id == null || !IdPattern.IsMatch(step.Guide.Id))
                    Bad($"{at}.guide.id", $"'{step.Guide.Id}' must match [A-Za-z0-9_-]{{1,48}}");
                else if (string.Equals(step.Guide.Id, guide.Id, StringComparison.Ordinal))
                    Bad($"{at}.guide.id", "names the guide itself");

                if (step.Guide.Through == null || !IdPattern.IsMatch(step.Guide.Through))
                    Bad($"{at}.guide.through", $"'{step.Guide.Through}' must match [A-Za-z0-9_-]{{1,48}}");

                if (step.Pin == null)
                    Bad($"{at}.guide", "needs a pin: it is the fallback pin when no wrapped sub-step is current");
            }

            CheckLocation(step.Pin, $"{at}.pin", guide, Bad);

            for (var j = 0; j < step.Via.Count; j++)
                CheckLocation(step.Via[j], $"{at}.via[{j}]", guide, Bad);

            if (step.Parts != null)
                CheckParts(step, at, guide, Bad);
        }

        for (var i = 0; i < guide.Requires.Count; i++)
            CheckCondition(guide.Requires[i], $"$.requires[{i}]", 1, Bad);

        CheckCondition(guide.Complete, "$.complete", 1, Bad);

        CheckDetectors(guide, Bad);

        if (guide.Realm < 0 || guide.Realm > 0x7FFF)
            Bad("$.realm", $"is {guide.Realm}, must be 0-{0x7FFF} (0 is retail)");

        // /quest done only finishes a guide whose whole complete is manual; a manual leaf inside allOf/anyOf could never be met.
        if (guide.Complete is not ManualCondition && ContainsManual(guide.Complete))
            Bad("$.complete", "manual is only allowed as the entire complete condition, not nested inside allOf or anyOf");

        CheckStampName(guide.Repeat?.ResetOn, "$.repeat.resetOn", Bad);
        CheckStampName(guide.Repeat?.CooldownStamp, "$.repeat.cooldownStamp", Bad);

        if (guide.Repeat?.Kind is { } kind && kind != QuestGuideRepeat.Once && kind != QuestGuideRepeat.Repeatable)
            Bad("$.repeat.kind", $"'{kind}' must be {QuestGuideRepeat.Once} or {QuestGuideRepeat.Repeatable}");

        // untimedFinish splits the countdown stamp from the finish stamp, so it needs both, and the repeat-run rule it opts into.
        if (guide.Repeat?.UntimedFinish == true
            && (guide.Repeat.ResetOn != null || guide.Repeat.Kind == QuestGuideRepeat.Once || guide.Repeat.CooldownStamp == null
                || guide.Complete is not StampCondition { Min: null } untimed
                || string.Equals(untimed.Stamp, guide.Repeat.CooldownStamp, StringComparison.OrdinalIgnoreCase)))
            Bad("$.repeat.untimedFinish", "needs a cooldownStamp, a plain stamp complete naming a different stamp, no resetOn, and kind not once");

        if (guide.UntrackOnLeave != null && !guide.LandblockSets.ContainsKey(guide.UntrackOnLeave))
            Bad("$.untrackOnLeave", $"'{guide.UntrackOnLeave}' is not a key of landblockSets");

        if (guide.Next != null)
        {
            var next = guide.Next;

            if (next.On == QuestGuideNextOn.Leave && guide.UntrackOnLeave == null)
                Bad("$.next.on", "is leave, which needs untrackOnLeave (the area the player leaves)");

            if (next.Guides.Count < 1 || next.Guides.Count > MaxNextGuides)
                Bad("$.next.guides", $"has {next.Guides.Count} candidate(s), must be 1-{MaxNextGuides}");

            for (var i = 0; i < next.Guides.Count; i++)
            {
                var cand = next.Guides[i];
                var at = $"$.next.guides[{i}]";

                if (cand.Id == null || !IdPattern.IsMatch(cand.Id))
                    Bad($"{at}.id", $"'{cand.Id}' must match [A-Za-z0-9_-]{{1,48}}");
                else if (string.Equals(cand.Id, guide.Id, StringComparison.Ordinal))
                    Bad($"{at}.id", "names the guide itself");

                if (cand.At != null && !guide.LandblockSets.ContainsKey(cand.At))
                    Bad($"{at}.at", $"'{cand.At}' is not a key of landblockSets");
            }
        }

        if (guide.RequiresGuides.Count > 0)
        {
            if (guide.RequiresGuides.Count > MaxRequiresGuides)
                Bad("$.requiresGuides", $"has {guide.RequiresGuides.Count} id(s), must be 1-{MaxRequiresGuides}");

            if (guide.Requires.Count == 0)
                Bad("$.requiresGuides", "needs a non-empty requires: a link with no gate would show a reason for a lock that never happens");

            for (var i = 0; i < guide.RequiresGuides.Count; i++)
            {
                var id = guide.RequiresGuides[i];
                var at = $"$.requiresGuides[{i}]";

                if (id == null || !IdPattern.IsMatch(id))
                    Bad(at, $"'{id}' must match [A-Za-z0-9_-]{{1,48}}");
                else if (string.Equals(id, guide.Id, StringComparison.OrdinalIgnoreCase))
                    Bad(at, "names the guide itself");
                else if (guide.RequiresGuides.Take(i).Contains(id, StringComparer.OrdinalIgnoreCase))
                    Bad(at, $"names '{id}' twice");
            }
        }

        if (guide.Season != null)
        {
            var ev = guide.Season.Event;

            // The name EventManager looks up (case-insensitive); an '@' would be read as the start of a comment (EventManager.GetEventName).
            if (string.IsNullOrWhiteSpace(ev) || !IsAscii(ev) || ev.Trim() != ev || ev.Contains('@'))
                Bad("$.season.event", "must be a printable ASCII event name with no '@' and no leading or trailing space");
            else if (Encoding.UTF8.GetByteCount(ev) > MaxSeasonEventBytes)
                Bad("$.season.event", $"is {Encoding.UTF8.GetByteCount(ev)} bytes, must be at most {MaxSeasonEventBytes}");

            if (guide.Season.WindowGenerator is int wg && wg <= 0)
                Bad("$.season.windowGenerator", "must be above 0");
        }

        foreach (var set in guide.LandblockSets)
        {
            if (!IdPattern.IsMatch(set.Key))
                Bad("$.landblockSets", $"set name '{set.Key}' must match [A-Za-z0-9_-]{{1,48}}");

            if (set.Value.Count == 0)
                Bad($"$.landblockSets.{set.Key}", "is empty");
        }

        if (guide.Tier == QuestGuideTier.A || guide.Tier == QuestGuideTier.B)
        {
            if (guide.Level?.Min == null)
                Bad("$.level.min", $"is required for tier {guide.Tier}");
        }

        if (guide.Level != null)
        {
            if (guide.Level.Min is int min && min < 1)
                Bad("$.level.min", "must be at least 1");

            if (guide.Level.Min is int lo && guide.Level.Max is int hi && hi < lo)
                Bad("$.level.max", $"{hi} is below level.min {lo}");

            if (guide.Level.Recommended is int rec
                && ((guide.Level.Min is int m1 && rec < m1) || (guide.Level.Max is int m2 && rec > m2)))
                Bad("$.level.recommended", $"{rec} is outside level.min..level.max");

            if (guide.Level.RecommendedMax is int top)
            {
                if (guide.Level.Recommended is not int from)
                    Bad("$.level.recommendedMax", "needs level.recommended");
                else if (top <= from)
                    Bad("$.level.recommendedMax", $"{top} is not above level.recommended {from}");

                if (guide.Level.Max is int cap && top > cap)
                    Bad("$.level.recommendedMax", $"{top} is above level.max {cap}");
            }
        }

        if (guide.Tier == QuestGuideTier.B)
        {
            if (string.IsNullOrWhiteSpace(guide.Source?.Url))
                Bad("$.source.url", "is required for tier B");

            if (string.IsNullOrWhiteSpace(guide.Source?.Attribution))
                Bad("$.source.attribution", "is required for tier B");

            // The Fandom credit ships with its link: the overlay's only link is the wiki button, which needs wikiUrl.
            if (string.IsNullOrWhiteSpace(guide.WikiUrl))
                Bad("$.wikiUrl", "is required for tier B");
        }

        // The wire carries at most MaxAttributionBytes; the encoder would otherwise cut a long licence line mid-credit, silently.
        if (guide.Source?.Attribution is string attr && Encoding.UTF8.GetByteCount(attr) > MaxAttributionBytes)
            Bad("$.source.attribution", $"is {Encoding.UTF8.GetByteCount(attr)} bytes, must be at most {MaxAttributionBytes}");

        if (guide.Source != null)
        {
            CheckAscii(guide.Source.Url, "$.source.url", Bad);
            CheckAscii(guide.Source.Attribution, "$.source.attribution", Bad);
        }

        if (guide.WikiUrl != null)
        {
            if (!(guide.WikiUrl.StartsWith("http://", StringComparison.Ordinal) || guide.WikiUrl.StartsWith("https://", StringComparison.Ordinal)))
                Bad("$.wikiUrl", "must start with http:// or https://");

            CheckText(guide.WikiUrl, "$.wikiUrl", MaxWikiUrlBytes, Bad);
        }

        if (guide.Giver != null)
        {
            if (guide.Giver.Wcid <= 0)
                Bad("$.giver.wcid", "must be above 0");

            CheckAscii(guide.Giver.Name, "$.giver.name", Bad);
        }

        return found;
    }

    /// <summary>
    /// The rules of a step's <c>parts</c>: a done that is an allOf with one child per part (2 to 32), no detector or manual anywhere in it,
    /// never beside <c>guide</c>, and each part's id, text and place by the step's own rules. The step itself keeps its own rules.
    /// </summary>
    private static void CheckParts(QuestGuideStep step, string at, QuestGuide guide, Action<string, string> bad)
    {
        var parts = step.Parts;

        if (step.Guide != null)
            bad($"{at}.parts", "is not allowed beside guide on the same step");

        if (parts.Count < MinParts || parts.Count > MaxParts)
            bad($"{at}.parts", $"has {parts.Count} part(s), must be {MinParts}-{MaxParts}");

        if (step.Done is not AllOfCondition all)
            bad($"{at}.parts", "needs done to be an allOf, with one child per part");
        else if (all.Children.Count != parts.Count)
            bad($"{at}.parts", $"has {parts.Count} part(s) for {all.Children.Count} condition(s) in done.allOf; they must match one to one, in order");

        if (QuestGuide.CountDetectors(step.Done) > 0 || ContainsManual(step.Done))
            bad($"{at}.parts", "allows no detector (kill, enter, handIn, talk) and no manual condition anywhere in done");

        var partIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < parts.Count; i++)
        {
            var part = parts[i];
            var partAt = $"{at}.parts[{i}]";

            if (part.Id == null || !IdPattern.IsMatch(part.Id))
                bad($"{partAt}.id", $"'{part.Id}' must match [A-Za-z0-9_-]{{1,48}}");
            else if (!partIds.Add(part.Id))
                bad($"{partAt}.id", $"'{part.Id}' is used twice");

            CheckText(part.Text, $"{partAt}.text", MaxStepTextBytes, bad);

            if (part.Npc is int npc && npc <= 0)
                bad($"{partAt}.npc", "must be above 0");

            CheckLocation(part.Pin, $"{partAt}.pin", guide, bad);

            for (var j = 0; j < part.Via.Count; j++)
                CheckLocation(part.Via[j], $"{partAt}.via[{j}]", guide, bad);
        }
    }

    private static bool IsAscii(string s) => s.All(c => c >= 0x20 && c <= 0x7E);

    private static void CheckAscii(string s, string field, Action<string, string> bad)
    {
        if (s != null && !IsAscii(s))
            bad(field, "must be printable ASCII only");
    }

    private static void CheckText(string s, string field, int maxBytes, Action<string, string> bad)
    {
        if (string.IsNullOrWhiteSpace(s))
        {
            bad(field, "must not be empty");
            return;
        }

        if (!IsAscii(s))
            bad(field, "must be printable ASCII only");

        var bytes = Encoding.UTF8.GetByteCount(s);

        if (bytes > maxBytes)
            bad(field, $"is {bytes} bytes, must be at most {maxBytes}");
    }

    private static void CheckStampName(string stamp, string field, Action<string, string> bad)
    {
        if (stamp != null && !StampPattern.IsMatch(stamp))
            bad(field, $"'{stamp}' is not a valid stamp name (1-{MaxStampLength} printable ASCII characters, no spaces)");
        else if (stamp != null && stamp.StartsWith(QuestGuide.DetectorStampPrefix, StringComparison.OrdinalIgnoreCase))
            bad(field, $"'{stamp}' starts with {QuestGuide.DetectorStampPrefix}, which is reserved for the server's detector rows");
    }

    /// <summary>
    /// The detector rules that need the whole guide: one detector per step, none outside steps[].done, an enter set that exists, and
    /// allSteps only as the whole complete condition with a detectable last required step.
    /// </summary>
    private static void CheckDetectors(QuestGuide guide, Action<string, string> bad)
    {
        for (var i = 0; i < guide.Steps.Count; i++)
        {
            var at = $"$.steps[{i}].done";
            var done = guide.Steps[i].Done;
            var n = QuestGuide.CountDetectors(done);

            if (n > 1)
                bad(at, $"holds {n} detector conditions (kill, enter, handIn, talk), at most one per step");

            if (QuestGuide.DetectorOf(done) is EnterCondition e && !guide.LandblockSets.ContainsKey(e.Set))
                bad($"{at}.enter", $"'{e.Set}' is not a key of landblockSets");

            if (ContainsAllSteps(done))
                bad(at, "allSteps is only allowed as the entire complete condition");
        }

        for (var i = 0; i < guide.Requires.Count; i++)
        {
            if (QuestGuide.CountDetectors(guide.Requires[i]) > 0)
                bad($"$.requires[{i}]", "detector conditions (kill, enter, handIn, talk) are only allowed in steps[].done");

            if (ContainsAllSteps(guide.Requires[i]))
                bad($"$.requires[{i}]", "allSteps is only allowed as the entire complete condition");
        }

        if (QuestGuide.CountDetectors(guide.Complete) > 0)
            bad("$.complete", "detector conditions (kill, enter, handIn, talk) are only allowed in steps[].done");

        if (guide.Complete is not AllStepsCondition && ContainsAllSteps(guide.Complete))
            bad("$.complete", "allSteps is only allowed as the entire complete condition, not nested inside allOf or anyOf");

        if (guide.Complete is AllStepsCondition)
        {
            var last = -1;

            for (var i = 0; i < guide.Steps.Count; i++)
                if (!guide.Steps[i].Optional)
                    last = i;

            if (last < 0)
                bad("$.complete", "allSteps needs at least one required (not optional) step");
            else if (guide.Steps[last].Done is ManualCondition)
                bad($"$.steps[{last}].done", "is the last required step and is manual, so complete allSteps could never be met; give it a detectable condition");
        }
    }

    private static bool ContainsAllSteps(QuestCondition c) => c switch
    {
        AllStepsCondition => true,
        AllOfCondition a => a.Children.Any(ContainsAllSteps),
        AnyOfCondition o => o.Children.Any(ContainsAllSteps),
        _ => false,
    };

    /// <summary>Depth is 1 for a leaf; each allOf / anyOf adds one.</summary>
    public static int ConditionDepth(QuestCondition c) => c switch
    {
        AllOfCondition a => 1 + (a.Children.Count == 0 ? 0 : a.Children.Max(ConditionDepth)),
        AnyOfCondition o => 1 + (o.Children.Count == 0 ? 0 : o.Children.Max(ConditionDepth)),
        _ => 1,
    };

    private static bool ContainsManual(QuestCondition c) => c switch
    {
        ManualCondition => true,
        AllOfCondition a => a.Children.Any(ContainsManual),
        AnyOfCondition o => o.Children.Any(ContainsManual),
        _ => false,
    };

    private static void CheckCondition(QuestCondition c, string at, int depth, Action<string, string> bad)
    {
        if (depth == 1 && ConditionDepth(c) > MaxConditionDepth)
        {
            bad(at, $"is nested {ConditionDepth(c)} deep, at most {MaxConditionDepth}");
            return;
        }

        switch (c)
        {
            case null:
                bad(at, "is missing");
                break;
            case StampCondition s:
                CheckStampName(s.Stamp, $"{at}.stamp", bad);

                if (s.Min is int min && min < 1)
                    bad($"{at}.min", "must be at least 1");
                break;
            case StampCountCondition sc:
                CheckStampName(sc.Stamp, $"{at}.stampCount", bad);

                if (sc.Need < 1)
                    bad($"{at}.need", "must be at least 1");
                break;
            case HasItemCondition h:
                if (h.Wcid <= 0)
                    bad($"{at}.hasItem", "wcid must be above 0");

                if (h.Count < 1)
                    bad($"{at}.count", "must be at least 1");
                break;
            case KillCondition k:
                CheckWcidList(k.Wcids, $"{at}.kill", bad);

                if (k.Need < 1)
                    bad($"{at}.need", "must be at least 1");
                break;
            case EnterCondition e:
                if (e.Set == null || !IdPattern.IsMatch(e.Set))
                    bad($"{at}.enter", $"'{e.Set}' must be a landblockSets key ([A-Za-z0-9_-]{{1,48}})");
                break;
            case HandInCondition hi:
                CheckWcidList(hi.Wcids, $"{at}.handIn", bad);
                CheckWcidList(hi.Npcs, $"{at}.npc", bad);
                break;
            case TalkCondition t:
                CheckWcidList(t.Npcs, $"{at}.talk", bad);
                break;
            case AllOfCondition a:
                if (a.Children.Count == 0)
                    bad($"{at}.allOf", "must not be empty");

                for (var i = 0; i < a.Children.Count; i++)
                    CheckCondition(a.Children[i], $"{at}.allOf[{i}]", depth + 1, bad);
                break;
            case AnyOfCondition o:
                if (o.Children.Count == 0)
                    bad($"{at}.anyOf", "must not be empty");

                for (var i = 0; i < o.Children.Count; i++)
                    CheckCondition(o.Children[i], $"{at}.anyOf[{i}]", depth + 1, bad);
                break;
        }
    }

    private static void CheckWcidList(IReadOnlyList<int> wcids, string field, Action<string, string> bad)
    {
        if (wcids.Count == 0)
            bad(field, "must name at least one wcid");

        foreach (var w in wcids)
            if (w <= 0)
                bad(field, $"wcid {w} must be above 0");
    }

    private static void CheckLocation(QuestLocation loc, string at, QuestGuide guide, Action<string, string> bad)
    {
        switch (loc)
        {
            case null:
                break;
            case AbsoluteLocation a:
                if (a.Cell <= 0xFFFF)
                    bad($"{at}.cell", "an absolute cell must include a landblock (above 0xFFFF); use set+cell for a relative location");

                if (!double.IsFinite(a.X) || !double.IsFinite(a.Y) || !double.IsFinite(a.Z))
                    bad(at, "has a non-finite coordinate");
                break;
            case RelativeLocation r:
                if (!guide.LandblockSets.ContainsKey(r.Set))
                    bad($"{at}.set", $"'{r.Set}' is not a key of landblockSets");

                if (!double.IsFinite(r.X) || !double.IsFinite(r.Y) || !double.IsFinite(r.Z))
                    bad(at, "has a non-finite coordinate");
                break;
            case ByWcidLocation w:
                if (w.Wcid <= 0)
                    bad($"{at}.wcid", "must be above 0");
                break;
        }
    }

    /// <summary>
    /// The cross-guide half of the <c>requiresGuides</c> rules, shared by the server load (reported, never drops the file: the walks keep a
    /// visited set and a depth cap) and the CI lint (a finding): every id names a guide in <paramref name="guides"/>, and the link graph has no
    /// cycle (one finding per guide that lies on a cycle). <paramref name="guides"/> pairs each guide with its file name. Pure.
    /// </summary>
    public static IReadOnlyList<string> RequiresGuidesFindings(IReadOnlyList<(QuestGuide Guide, string FileName)> guides)
    {
        var found = new List<string>();
        var byId = new Dictionary<string, QuestGuide>(StringComparer.OrdinalIgnoreCase);

        foreach (var (g, _) in guides)
            byId.TryAdd(g.Id, g);

        // An id must match the target guide's id exactly: the server resolves ids case-insensitively but the v4 wire carries the authored string, which the
        // client looks up exactly.
        foreach (var (g, file) in guides)
            for (var i = 0; i < g.RequiresGuides.Count; i++)
            {
                var id = g.RequiresGuides[i];

                if (!byId.TryGetValue(id, out var target))
                    found.Add($"{file}: {BadField}: $.requiresGuides[{i}] names '{id}', which is not a loaded guide");
                else if (!string.Equals(id, target.Id, StringComparison.Ordinal))
                    found.Add($"{file}: {BadField}: $.requiresGuides[{i}] names '{id}', which must match the guide id '{target.Id}' case-exactly");
            }

        foreach (var (g, file) in guides)
        {
            // g is on a cycle when it can reach itself through the links that name a loaded guide.
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var stack = new Stack<QuestGuide>();
            stack.Push(g);
            var cyclic = false;

            while (stack.Count > 0 && !cyclic)
            {
                foreach (var id in stack.Pop().RequiresGuides)
                {
                    if (string.Equals(id, g.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        cyclic = true;
                        break;
                    }

                    if (byId.TryGetValue(id, out var next) && seen.Add(id))
                        stack.Push(next);
                }
            }

            if (cyclic)
                found.Add($"{file}: {BadField}: $.requiresGuides is part of a cycle through '{g.Id}'");
        }

        return found;
    }

    /// <summary>Parse then Lint: Guide is non-null only when every rule passed. Diagnostics has one entry per finding (the CI tool prints each).</summary>
    public static ParseResult ParseAndLint(string json, string fileName)
    {
        var parsed = Parse(json, fileName);

        if (parsed.Guide == null)
            return parsed;

        var findings = Lint(parsed.Guide, fileName);
        return findings.Count == 0 ? parsed : new ParseResult(null, findings);
    }

    /// <summary>
    /// Fingerprint of the guide files in <paramref name="questGuidesFolder"/>, the contract the Quest Tracker playtest runner compares
    /// (the server reports it in <c>/test ping</c> as <c>guidesSha=</c>; the <c>questguides-playbook</c> tool writes it as <c>guidesSha</c>).
    /// Algorithm, do not change: take every <c>*.json</c> file directly in the folder (no subfolders), sorted by file name with
    /// <see cref="StringComparer.Ordinal"/>; for each file in turn feed SHA-256 the UTF-8 bytes of the file name, one 0x00 byte, the file's bytes
    /// NORMALIZED (a leading UTF-8 BOM, EF BB BF, is dropped, and every CR LF pair becomes a single LF; a lone CR is kept), and one 0x00 byte.
    /// The result is the first 16 characters of the lowercase hex digest. The normalization makes the value the same for a CRLF (Windows) and an LF
    /// checkout of the same content. An empty folder hashes nothing (the SHA-256 of zero bytes). A missing folder throws <see cref="DirectoryNotFoundException"/>.
    /// </summary>
    public static string ContentSha(string questGuidesFolder)
    {
        var paths = Directory.GetFiles(questGuidesFolder, "*.json");
        Array.Sort(paths, (a, b) => string.CompareOrdinal(Path.GetFileName(a), Path.GetFileName(b)));

        using var sha = System.Security.Cryptography.SHA256.Create();
        var zero = new byte[] { 0 };

        foreach (var path in paths)
        {
            var name = System.Text.Encoding.UTF8.GetBytes(Path.GetFileName(path));
            sha.TransformBlock(name, 0, name.Length, null, 0);
            sha.TransformBlock(zero, 0, 1, null, 0);
            var bytes = NormalizeForSha(File.ReadAllBytes(path));
            sha.TransformBlock(bytes, 0, bytes.Length, null, 0);
            sha.TransformBlock(zero, 0, 1, null, 0);
        }

        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return Convert.ToHexString(sha.Hash).Substring(0, 16).ToLowerInvariant();
    }

    private static byte[] NormalizeForSha(byte[] raw)
    {
        var start = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF ? 3 : 0;
        var output = new byte[raw.Length - start];
        var n = 0;

        for (var i = start; i < raw.Length; i++)
        {
            if (raw[i] == (byte)'\r' && i + 1 < raw.Length && raw[i + 1] == (byte)'\n')
                continue;

            output[n++] = raw[i];
        }

        Array.Resize(ref output, n);
        return output;
    }

    // ---- load ----------------------------------------------------------------------------------------------------------------

    /// <summary>Reads every *.json in <paramref name="folder"/>. Never throws: an unreadable folder or file is a diagnostic.</summary>
    public static QuestGuideCatalog Load(string folder)
    {
        var diagnostics = new List<string>();
        var guides = new List<QuestGuide>();
        var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var dropped = 0;

        string[] paths;

        try
        {
            paths = Directory.GetFiles(folder, "*.json");
        }
        catch (Exception ex)
        {
            return new QuestGuideCatalog(guides, new List<string> { $"{folder}: could not list - {ex.Message}" }, 0, folder);
        }

        Array.Sort(paths, StringComparer.Ordinal);

        foreach (var path in paths)
        {
            var fileName = Path.GetFileName(path);
            string text;

            try
            {
                text = File.ReadAllText(path);
            }
            catch (Exception ex)
            {
                diagnostics.Add($"{fileName}: {BadFile}: could not read - {ex.Message}");
                dropped++;
                continue;
            }

            var result = ParseAndLint(text, fileName);

            if (result.Guide == null)
            {
                // one line per file, however many rules it broke
                diagnostics.Add(string.Join("; ", result.Diagnostics));
                dropped++;
                continue;
            }

            if (seen.TryGetValue(result.Guide.Id, out var first))
            {
                diagnostics.Add($"{fileName}: {BadId}: '{result.Guide.Id}' duplicates the id of {first}");
                dropped++;
                continue;
            }

            seen[result.Guide.Id] = fileName;
            guides.Add(result.Guide);
        }

        guides.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));

        // Cross-guide: a next candidate that names no loaded guide is reported but never drops the file (the chain skips it at runtime).
        foreach (var g in guides)
        {
            if (g.Next == null)
                continue;

            foreach (var cand in g.Next.Guides)
                if (!seen.ContainsKey(cand.Id))
                    diagnostics.Add($"{seen[g.Id]}: {BadField}: $.next.guides names '{cand.Id}', which is not a loaded guide");
        }

        // Cross-guide: a requiresGuides id that names no loaded guide, or a cycle, is reported but never drops the file.
        diagnostics.AddRange(RequiresGuidesFindings(guides.Select(g => (g, seen[g.Id])).ToList()));

        // Cross-guide: a wrapped step whose link does not resolve is reported; the wrapper stays loaded, unbound.
        diagnostics.AddRange(WrappedGuideFindings(guides.Select(g => (g, seen[g.Id])).ToList()));

        return new QuestGuideCatalog(guides, diagnostics, dropped, folder);
    }

    /// <summary>
    /// The boot diagnostic for seasonal guides: one line per guide whose <c>season.event</c> is not an event the world database defines. Such a guide is
    /// closed for ever (an unknown event reads closed), which is the safe direction, but it is a content mistake worth one warning. Pure over the
    /// predicate; the server passes <c>EventManager.IsEventAvailable</c>.
    /// </summary>
    public static IReadOnlyList<string> SeasonFindings(IEnumerable<QuestGuide> guides, Func<string, bool> eventExists)
    {
        var found = new List<string>();

        foreach (var g in guides)
            if (g.Season != null && !eventExists(g.Season.Event))
                found.Add($"{g.Id}: $.season.event '{g.Season.Event}' is not an event in the world database; the guide reads out of season until it exists");

        return found;
    }

    /// <summary>Resolves Content/quest-guides (content_folder, then the exe folder) and loads it. A missing folder is an empty catalog. Never throws.</summary>
    public static QuestGuideCatalog LoadFromServerConfig()
    {
        try
        {
            var contentFolder = PropertyManager.GetString("content_folder").Item;
            var exeFolder = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            var folder = WorldEventAxisStore.ResolveFolder(null, contentFolder, exeFolder, new[] { FolderName }, Directory.Exists, out var reason);

            if (folder == null)
            {
                log.Info("[QUESTGUIDE] no quest-guides folder found; no guide is configured");
                return Empty;
            }

            var catalog = Load(folder);

            // The fingerprint the playtest runner compares (/test ping guidesSha), cached on the catalog it describes so it is never computed per ping.
            // Known and accepted: this re-reads the folder after Load, so a checkout landing between the two reads would make the sha describe files the
            // catalog does not hold. A reload is a manual admin act, not a background one, so the window is not worth a second pass.
            try { catalog.ContentShaAtLoad = ContentSha(folder); }
            catch (Exception ex) { log.Warn($"[QUESTGUIDE] could not fingerprint {folder}: {ex.Message}"); }

            log.Info($"[QUESTGUIDE] loaded {catalog.Guides.Count} guide(s) from {folder} ({reason}), dropped {catalog.DroppedFiles}");

            foreach (var d in catalog.Diagnostics)
                log.Warn($"[QUESTGUIDE] {d}");

            // EventManager loads before this (Program.cs), so every seasonal guide's event is known by now; a name it does not know never opens.
            foreach (var d in SeasonFindings(catalog.Guides, name => { try { return EventManager.IsEventAvailable(name); } catch { return false; } }))
                log.Warn($"[QUESTGUIDE] {d}");

            // Resolve the season windows here, on the boot or reload thread, so the world-database read never happens on a player thread
            // inside the tracker snapshot lock. Never throws; a no-op when no guide is seasonal.
            QuestSeasonWindows.For(catalog);

            return catalog;
        }
        catch (Exception ex)
        {
            log.Error("[QUESTGUIDE] LoadFromServerConfig threw; the guide catalog is empty", ex);
            return Empty;
        }
    }
}
