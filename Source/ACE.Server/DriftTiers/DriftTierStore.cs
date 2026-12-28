using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

using log4net;

using ACE.Database;
using ACE.Server.Managers;
using ACE.Server.WorldEvents;

namespace ACE.Server.DriftTiers;

/// <summary>
/// The Drift Tier store: one JSON file per tier in Content/drift-tiers/, loaded at boot and on /drifttier reload.
///
/// FILE SCHEMA (version 1), Content/drift-tiers/&lt;id&gt;.json:
/// <code>
/// {
///   "version": 1,
///   "id": "summoning",                       // lower-case [a-z0-9_-], 1-32 chars, equal to the file name
///   "displayName": "The Drifted Summoning",
///   "enabled": false,                        // false = draft: loads, never arms, wcids may be 0
///   "minPlayerTargetLevel": 250,             // 1..1000, read by the level gate
///   "turnIn": {                              // turnIn and defense are both present (a defense tier) or both absent (a summoner-only tier)
///     "npcWcid": 39387,                      // the NPC whose DriftTier emote arms the tier
///     "tomeWcids": [ 0, 0, 0 ],              // 1..8 distinct wcids, one of each taken on arm
///     "texts": { "accepted": "...", "missingTomes": "...", "busy": "..." },   // 1..255 chars each
///     "maxArmedSeconds": 600                 // optional, 30..3600: abort+refund if the NPC never despawns
///   },
///   "retailLock": { "eventName": "SummoningTthuunReady",      // optional; no '@'; must exist in the event table when enabled
///                   "restartUnlessEvent": "SummoningTthuunStarted" },  // optional: End leaves the event off while this runs
///   "summonerSites": [ { "siteId": "...", "position": { "cell": 13305008, "x": 1, "y": 2, "z": 3 },
///                        "bossWcid": 0, "bossLevel": 400, "addWcid": 0, "addCount": 2, "addLevel": 400,
///                        "bossMaxHealth": 400000,                         // optional, 1..int.MaxValue/2: set exactly after scaling
///                        "tetherRadius": 30, "ttlSeconds": 900, "rearmSeconds": 300,
///                        "idleDespawnSeconds": 120, "addsLingerSeconds": 60,   // optional, 0..3600 (defaults shown)
///                        "reinforcements": { "atBossHealth": [ 0.75, 0.5, 0.25 ],   // optional mid-fight waves of the add list: 1..8
///                                            "maxStanding": 16, "text": "..." },     // fractions in (0,1), descending; addCount..24;
///                                                    // text optional; needs addCount above 0 and no hazard block
///                        "texts": { "summoned": "...", "busy": "...", "cooldown": "... {time}", "disabled": "...",
///                                   "appeared": "... {time}" },
///                                                    // texts optional, each field optional (null = default), 1-255 chars
///                        "window": { "openOnDeathOfWcid": 51992, "openSeconds": 300,     // optional pedestal window; 30..3600 s;
///                                    "eggPosition": { ... }, "pedestalPosition": { ... }, // both in the site landblock, egg within 15 m;
///                                    "holdEvents": [ "TormentWave1" ],                      // no '@', no duplicates, must exist when enabled;
///                                    "holdSignals": [ "ClosePortalDoor" ],                 // no duplicates; wcid above 0 when enabled
///                                    "exitDoorGuid": 2006880425 } } ],       // optional: a static door of the site landblock,
///                                                    // opened when the window's fight ends
///                                                    // a window is allowed on any tier, a defense tier's included: it gates
///                                                    // only the summoner, never the turn-in or the defense
///   "defense": { ... },                      // the defense block: DriftDefenseDef (DriftDefenseDefs.cs) has the schema
///   "announcements": { "start": "...", "endSuccess": "...", "endFail": "...",  // tokens {tier} {player}; a defense tier only
///                      "armed": "..." },     // optional: broadcast when a turn-in is accepted (tomes taken), 1-255 chars
///   "stamps": { "rewardOwed": "DriftTier_summoning_RewardOwed", "pending": "DriftTier_summoning_Pending" },
///   "scaling": { "threadsCurve": true, "eliteRaiseAttributes": true,      // optional block, every field optional
///                "bossOffenseBandRatio": 1.0, "bossDefenseBandRatio": 1.0,    // (defaults shown); ratios 0.5..2.0
///                "threadsCeilings": true }                                   // Threads runtime skill ceilings (live dials)
/// }
/// </code>
/// Comments and trailing commas are accepted.
///
/// The lint also parses the defense block onto DriftTierDef.DefenseDef (the one field Lint writes).
///
/// SUMMONER-ONLY. A tier with neither turnIn nor defense (DriftTierDef.IsSummonerOnly) carries only summonerSites: it has no
/// turn-in NPC, no tomes and no defense, so it never arms. It needs no stamps or announcements (only the defense runner and the
/// refund read them) and may not carry a retailLock (a lock is only taken on arm).
///
/// LINT. A file that breaks any rule is dropped with one diagnostic line (never half-loaded); other files still load.
/// The refusal starts with one of the public tags. An ENABLED tier additionally needs every wcid above 0 and at least one
/// summoner site; a draft may carry 0 placeholders and no sites. Parse and Lint are pure; Load reads a folder;
/// LoadFromServerConfig resolves Content/drift-tiers like the other content stores. None of them throws.
/// </summary>
public sealed class DriftTierStore
{
    private static readonly ILog log = LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);

    public const int SchemaVersion = 1;
    public const string FolderName = "drift-tiers";

    public const int MaxTextLength = 255;
    public const int MaxLevel = 1000;
    public const int MaxTomes = 8;
    public const int MaxAdds = 8;
    public const int MaxWaveThresholds = 8;
    public const int MaxStandingMinions = 24;
    public const double MaxTetherRadius = 500.0;
    public const int MinArmedSeconds = 30;
    public const int MaxArmedSeconds = 3600;
    public const int MaxSiteTimerSeconds = 3600;
    public const int MinWindowSeconds = 30;

    /// <summary>The largest summonerSites[].bossMaxHealth: half of int.MaxValue, so ApplyHealth's delta arithmetic never overflows.</summary>
    public const int MaxBossMaxHealth = int.MaxValue / 2;

    public const string BadFile = "bad file";
    public const string BadId = "bad id";
    public const string BadField = "bad field";
    public const string PlaceholderWcid = "placeholder wcid";
    public const string UnknownEvent = "unknown event";

    private static readonly Regex IdPattern = new Regex("^[a-z0-9][a-z0-9_-]{0,31}$", RegexOptions.CultureInvariant);
    private static readonly Regex StampPattern = new Regex("^[A-Za-z0-9_]{1,100}$", RegexOptions.CultureInvariant);

    /// <summary>Every tier stamp name starts with this; QuestStamps.ExcludedPrefixes lists it so the rows never pay a quest stamp.</summary>
    public const string StampPrefix = "DriftTier_";

    private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static readonly DriftTierStore Empty = new DriftTierStore(new List<DriftTierDef>(), new List<string>(), null);

    private readonly Dictionary<string, DriftTierDef> byId;

    private DriftTierStore(List<DriftTierDef> tiers, List<string> diagnostics, string folder)
    {
        Tiers = tiers;
        Diagnostics = diagnostics;
        Folder = folder;
        byId = tiers.ToDictionary(t => t.Id, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The tiers that passed the lint, ordered by id.</summary>
    public IReadOnlyList<DriftTierDef> Tiers { get; }

    /// <summary>One line per dropped file or folder-level problem.</summary>
    public IReadOnlyList<string> Diagnostics { get; }

    /// <summary>The folder this store was read from (null for a parsed or empty store).</summary>
    public string Folder { get; }

    public DriftTierDef Get(string id) => id != null && byId.TryGetValue(id, out var t) ? t : null;

    /// <summary>
    /// Parses and lints one file. <paramref name="fileName"/> is the bare file name (for example "summoning.json"); the id
    /// must equal it without the extension. Null with a diagnostic when the file is dropped. Pure.
    /// </summary>
    public static DriftTierDef ParseFile(string fileName, string json, out string diagnostic, Func<string, bool> eventExists = null)
    {
        diagnostic = null;

        if (string.IsNullOrWhiteSpace(json))
        {
            diagnostic = $"{fileName}: {BadFile}: missing or empty";
            return null;
        }

        DriftTierDef tier;

        try
        {
            tier = JsonSerializer.Deserialize<DriftTierDef>(json, JsonOptions);
        }
        catch (Exception ex)
        {
            diagnostic = $"{fileName}: {BadFile}: unparseable - {ex.Message}";
            return null;
        }

        var expectedId = fileName != null && fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
            ? fileName.Substring(0, fileName.Length - ".json".Length)
            : fileName;

        var refusal = Lint(tier, expectedId, eventExists);

        if (refusal != null)
        {
            diagnostic = $"{fileName}: tier '{tier?.Id ?? "(no id)"}' dropped - {refusal}";
            return null;
        }

        return tier;
    }

    /// <summary>
    /// Parses a set of (file name, json) pairs into a store. A duplicate id (only possible when two names differ by case) is
    /// dropped. Pure.
    /// </summary>
    public static DriftTierStore Parse(IEnumerable<(string FileName, string Json)> files, string folder = null, Func<string, bool> eventExists = null, Func<uint, bool> weenieExists = null)
    {
        var diagnostics = new List<string>();
        var tiers = new List<DriftTierDef>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (fileName, json) in (files ?? Enumerable.Empty<(string, string)>()).OrderBy(f => f.FileName, StringComparer.OrdinalIgnoreCase))
        {
            var tier = ParseFile(fileName, json, out var diagnostic, eventExists);

            if (tier == null)
            {
                diagnostics.Add(diagnostic);
                continue;
            }

            if (!seen.Add(tier.Id))
            {
                diagnostics.Add($"{fileName}: tier '{tier.Id}' dropped - {BadId}: duplicate id");
                continue;
            }

            var held = HoldMissingWeenies(tier, weenieExists);

            if (held != null)
                diagnostics.Add($"{fileName}: tier '{tier.Id}' is enabled but {held}; loaded as NOT enabled (not watched)");

            tiers.Add(tier);
        }

        return new DriftTierStore(tiers, diagnostics, folder);
    }

    /// <summary>
    /// The load-time guard for content that ships ahead of its weenies (a tier file reaches prod with the checkout while its weenie units are
    /// held back by prod-manifest-exclude.txt). An ENABLED tier any of whose summoner-site boss or add wcids has no world weenie is turned
    /// into a draft-equivalent: <see cref="DriftTierDef.Enabled"/> becomes false (so it is never watched or armed, and the stone never
    /// opens) and <see cref="DriftTierDef.HeldReason"/> says why. Returns the reason (naming the first missing wcid), or null when nothing is held.
    /// A disabled tier is not checked and a null predicate skips the check. Never throws: a predicate that throws counts as "present".
    /// </summary>
    public static string HoldMissingWeenies(DriftTierDef tier, Func<uint, bool> weenieExists)
    {
        if (tier == null || !tier.Enabled || weenieExists == null)
            return null;

        foreach (var site in tier.SummonerSites ?? new List<DriftTierSummonerSiteDef>())
        {
            foreach (var wcid in new[] { site.BossWcid }.Concat(site.AllAddWcids()))
            {
                bool present;

                try { present = weenieExists(wcid); }
                catch { present = true; }

                if (present)
                    continue;

                tier.Enabled = false;
                tier.HeldReason = $"held: weenie {wcid} missing";
                return $"weenie {wcid} (site {site.SiteId}) is missing from the world database";
            }
        }

        return null;
    }

    /// <summary>
    /// The lint for one tier: null when it may be loaded, else the refusal (starts with a public tag). <paramref name="eventExists"/>
    /// (the world event table) is consulted for an ENABLED tier's retailLock events; null skips that check. Pure.
    /// </summary>
    public static string Lint(DriftTierDef t, string expectedId, Func<string, bool> eventExists = null)
    {
        if (t == null)
            return $"{BadFile}: empty document";

        if (t.Version != SchemaVersion)
            return $"{BadFile}: version {t.Version.ToString(CultureInfo.InvariantCulture)} is not {SchemaVersion}";

        if (string.IsNullOrEmpty(t.Id) || !IdPattern.IsMatch(t.Id))
            return $"{BadId}: id must be 1-32 chars of a-z, 0-9, '_' or '-', starting with a letter or digit";

        if (expectedId != null && !string.Equals(t.Id, expectedId, StringComparison.Ordinal))
            return $"{BadId}: id '{t.Id}' does not match its file name '{expectedId}'";

        if (!TextOk(t.DisplayName))
            return Bad("displayName", "must be 1-255 characters");

        if (t.MinPlayerTargetLevel < 1 || t.MinPlayerTargetLevel > MaxLevel)
            return Bad("minPlayerTargetLevel", $"{t.MinPlayerTargetLevel} is not in 1..{MaxLevel}");

        // ---- turnIn
        var turnIn = t.TurnIn;

        // turnIn and defense go together: both present (a defense tier) or both absent (a summoner-only tier).
        var hasDefense = t.Defense.ValueKind != JsonValueKind.Undefined && t.Defense.ValueKind != JsonValueKind.Null;
        var summonerOnly = turnIn == null && !hasDefense;

        if (turnIn == null && hasDefense)
            return Bad("turnIn", "is required when defense is present");

        if (turnIn != null && !hasDefense)
            return Bad("defense", "is required when turnIn is present");

        var tomes = new List<uint>();

        if (turnIn != null)
        {
            tomes = turnIn.TomeWcids ?? new List<uint>();

            if (tomes.Count < 1 || tomes.Count > MaxTomes)
                return Bad("turnIn.tomeWcids", $"{tomes.Count} entries, 1 to {MaxTomes} needed");

            if (tomes.Where(w => w != 0).GroupBy(w => w).Any(g => g.Count() > 1))
                return Bad("turnIn.tomeWcids", "a wcid is listed twice");

            if (turnIn.Texts == null)
                return Bad("turnIn.texts", "is required");

            if (!TextOk(turnIn.Texts.Accepted))
                return Bad("turnIn.texts.accepted", "must be 1-255 characters");

            if (!TextOk(turnIn.Texts.MissingTomes))
                return Bad("turnIn.texts.missingTomes", "must be 1-255 characters");

            if (!TextOk(turnIn.Texts.Busy))
                return Bad("turnIn.texts.busy", "must be 1-255 characters");

            if (turnIn.MaxArmedSeconds < MinArmedSeconds || turnIn.MaxArmedSeconds > MaxArmedSeconds)
                return Bad("turnIn.maxArmedSeconds", $"{turnIn.MaxArmedSeconds} is not in {MinArmedSeconds}..{MaxArmedSeconds}");
        }

        // ---- retailLock (optional; a lock is taken on arm, and a summoner-only tier never arms)
        if (t.RetailLock != null)
        {
            if (summonerOnly)
                return Bad("retailLock", "is only for a tier with a turnIn");

            if (string.IsNullOrWhiteSpace(t.RetailLock.EventName))
                return Bad("retailLock.eventName", "is required when retailLock is present");

            // EventManager.GetEventName cuts a name at '@', so a lock on "X@y" would hold an event nobody starts by that name.
            if (t.RetailLock.EventName.Contains('@'))
                return Bad("retailLock.eventName", "must not contain '@'");

            if (t.RetailLock.RestartUnlessEvent != null && (string.IsNullOrWhiteSpace(t.RetailLock.RestartUnlessEvent) || t.RetailLock.RestartUnlessEvent.Contains('@')))
                return Bad("retailLock.restartUnlessEvent", "must be a non-empty event name without '@'");
        }

        // ---- summonerSites
        var sites = t.SummonerSites ?? new List<DriftTierSummonerSiteDef>();
        var siteIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < sites.Count; i++)
        {
            var s = sites[i];
            var at = $"summonerSites[{i}]";

            if (s == null)
                return Bad(at, "is null");

            if (string.IsNullOrWhiteSpace(s.SiteId) || !IdPattern.IsMatch(s.SiteId))
                return Bad($"{at}.siteId", "must be 1-32 chars of a-z, 0-9, '_' or '-'");

            if (!siteIds.Add(s.SiteId))
                return Bad($"{at}.siteId", $"'{s.SiteId}' is listed twice");

            if (s.Position == null || s.Position.Cell == 0)
                return Bad($"{at}.position", "a position with a non-zero cell is required");

            if (!float.IsFinite(s.Position.X) || !float.IsFinite(s.Position.Y) || !float.IsFinite(s.Position.Z))
                return Bad($"{at}.position", "coordinates must be finite");

            if (s.BossLevel < 1 || s.BossLevel > MaxLevel)
                return Bad($"{at}.bossLevel", $"{s.BossLevel} is not in 1..{MaxLevel}");

            if (s.BossDisplayLevel.HasValue && (s.BossDisplayLevel.Value < 1 || s.BossDisplayLevel.Value > MaxLevel || s.BossDisplayLevel.Value < s.BossLevel))
                return Bad($"{at}.bossDisplayLevel", $"{s.BossDisplayLevel.Value} must be in {Math.Max(1, s.BossLevel)}..{MaxLevel} (at least bossLevel)");

            if (s.BossMaxHealth.HasValue && (s.BossMaxHealth.Value < 1 || s.BossMaxHealth.Value > MaxBossMaxHealth))
                return Bad($"{at}.bossMaxHealth", $"{s.BossMaxHealth.Value} is not in 1..{MaxBossMaxHealth}");

            if (s.AddCount < 0 || s.AddCount > MaxAdds)
                return Bad($"{at}.addCount", $"{s.AddCount} is not in 0..{MaxAdds}");

            if (s.AddCount > 0 && (s.AddLevel < 1 || s.AddLevel > MaxLevel))
                return Bad($"{at}.addLevel", $"{s.AddLevel} is not in 1..{MaxLevel}");

            if (s.AddWcids != null && s.AddWcids.Count != s.AddCount)
                return Bad($"{at}.addWcids", $"has {s.AddWcids.Count} wcids but addCount is {s.AddCount}");

            if (s.AddPositions != null)
            {
                if (s.AddPositions.Count != s.AddCount)
                    return Bad($"{at}.addPositions", $"has {s.AddPositions.Count} points but addCount is {s.AddCount}");

                for (var p = 0; p < s.AddPositions.Count; p++)
                {
                    var ap = s.AddPositions[p];

                    if (ap == null || ap.Cell == 0 || (ap.Cell >> 16) != (s.Position.Cell >> 16))
                        return Bad($"{at}.addPositions[{p}]", "needs a non-zero cell in the site's landblock");

                    if (!float.IsFinite(ap.X) || !float.IsFinite(ap.Y) || !float.IsFinite(ap.Z)
                        || !float.IsFinite(ap.QW) || !float.IsFinite(ap.QX) || !float.IsFinite(ap.QY) || !float.IsFinite(ap.QZ))
                        return Bad($"{at}.addPositions[{p}]", "coordinates must be finite");
                }
            }

            if (!double.IsFinite(s.TetherRadius) || s.TetherRadius <= 0 || s.TetherRadius > MaxTetherRadius)
                return Bad($"{at}.tetherRadius", $"{s.TetherRadius.ToString(CultureInfo.InvariantCulture)} is not in (0, {MaxTetherRadius.ToString(CultureInfo.InvariantCulture)}]");

            if (s.TtlSeconds <= 0)
                return Bad($"{at}.ttlSeconds", "must be above 0");

            if (s.RearmSeconds < 0)
                return Bad($"{at}.rearmSeconds", "must not be negative");

            if (s.IdleDespawnSeconds < 0 || s.IdleDespawnSeconds > MaxSiteTimerSeconds)
                return Bad($"{at}.idleDespawnSeconds", $"{s.IdleDespawnSeconds} is not in 0..{MaxSiteTimerSeconds}");

            if (s.AddsLingerSeconds < 0 || s.AddsLingerSeconds > MaxSiteTimerSeconds)
                return Bad($"{at}.addsLingerSeconds", $"{s.AddsLingerSeconds} is not in 0..{MaxSiteTimerSeconds}");

            if (s.Texts != null)
            {
                if (s.Texts.Summoned != null && !TextOk(s.Texts.Summoned))
                    return Bad($"{at}.texts.summoned", "must be 1-255 characters when present");

                if (s.Texts.Busy != null && !TextOk(s.Texts.Busy))
                    return Bad($"{at}.texts.busy", "must be 1-255 characters when present");

                if (s.Texts.Cooldown != null && !TextOk(s.Texts.Cooldown))
                    return Bad($"{at}.texts.cooldown", "must be 1-255 characters when present");

                if (s.Texts.Disabled != null && !TextOk(s.Texts.Disabled))
                    return Bad($"{at}.texts.disabled", "must be 1-255 characters when present");

                if (s.Texts.Appeared != null && !TextOk(s.Texts.Appeared))
                    return Bad($"{at}.texts.appeared", "must be 1-255 characters when present");
            }

            if (s.Window != null)
            {
                var windowRefusal = LintWindow(s, $"{at}.window", at);

                if (windowRefusal != null)
                    return windowRefusal;
            }

            if (s.Hazard != null)
            {
                var hazardRefusal = DriftHazardSchema.LintSiteHazard(s, $"{at}.hazard");

                if (hazardRefusal != null)
                    return $"{BadField}: {hazardRefusal}";
            }

            if (s.Reinforcements != null)
            {
                var waveRefusal = LintReinforcements(s, $"{at}.reinforcements");

                if (waveRefusal != null)
                    return waveRefusal;
            }
        }

        // ---- defense, announcements, stamps: a defense tier only (a summoner-only tier has none of the three)
        if (!summonerOnly)
        {
            // ---- defense (DriftDefenseSchema owns its shape; a draft's "defense": { } still loads)
            var defense = DriftDefenseSchema.Parse(t.Defense, t.Enabled, out var defenseRefusal);

            if (defense == null)
                return Bad("defense", defenseRefusal);

            t.DefenseDef = defense;

            // ---- announcements
            var a = t.Announcements;

            if (a == null)
                return Bad("announcements", "is required");

            if (!TextOk(a.Start))
                return Bad("announcements.start", "must be 1-255 characters");

            if (!TextOk(a.EndSuccess))
                return Bad("announcements.endSuccess", "must be 1-255 characters");

            if (!TextOk(a.EndFail))
                return Bad("announcements.endFail", "must be 1-255 characters");

            if (a.Armed != null && !TextOk(a.Armed))
                return Bad("announcements.armed", "must be 1-255 characters when present");

            // ---- stamps
            var st = t.Stamps;

            if (st == null)
                return Bad("stamps", "is required");

            if (st.RewardOwed == null || !StampPattern.IsMatch(st.RewardOwed))
                return Bad("stamps.rewardOwed", "must be 1-100 chars of A-Z, a-z, 0-9 or '_'");

            if (st.Pending == null || !StampPattern.IsMatch(st.Pending))
                return Bad("stamps.pending", "must be 1-100 chars of A-Z, a-z, 0-9 or '_'");

            if (string.Equals(st.RewardOwed, st.Pending, StringComparison.OrdinalIgnoreCase))
                return Bad("stamps", "rewardOwed and pending must differ");

            if (st.RewardOwed.StartsWith("QuestStamp", StringComparison.OrdinalIgnoreCase) || st.Pending.StartsWith("QuestStamp", StringComparison.OrdinalIgnoreCase))
                return Bad("stamps", "the QuestStamp prefix is reserved for the quest stamp system");

            // Bookkeeping rows, not quests: QuestStamps.ExcludedPrefixes keeps "DriftTier_" rows from paying a quest stamp.
            if (!st.RewardOwed.StartsWith(StampPrefix, StringComparison.Ordinal) || !st.Pending.StartsWith(StampPrefix, StringComparison.Ordinal))
                return Bad("stamps", $"rewardOwed and pending must start with {StampPrefix} (excluded from quest stamps)");
        }

        // ---- scaling (optional; absent = DriftTierScalingDef.Defaults)
        if (t.Scaling != null)
        {
            if (!BandRatioOk(t.Scaling.BossOffenseBandRatio))
                return Bad("scaling.bossOffenseBandRatio", $"{t.Scaling.BossOffenseBandRatio.ToString(CultureInfo.InvariantCulture)} is not in {RatioRange}");

            if (!BandRatioOk(t.Scaling.BossDefenseBandRatio))
                return Bad("scaling.bossDefenseBandRatio", $"{t.Scaling.BossDefenseBandRatio.ToString(CultureInfo.InvariantCulture)} is not in {RatioRange}");
        }

        // ---- an enabled tier: no placeholders, at least one site
        if (t.Enabled)
        {
            if (turnIn != null)
            {
                if (turnIn.NpcWcid == 0)
                    return $"{PlaceholderWcid}: turnIn.npcWcid is 0 on an enabled tier";

                if (tomes.Any(w => w == 0))
                    return $"{PlaceholderWcid}: turnIn.tomeWcids has a 0 on an enabled tier";
            }

            if (sites.Count == 0)
                return Bad("summonerSites", "an enabled tier needs at least one site");

            for (var i = 0; i < sites.Count; i++)
            {
                if (sites[i].BossWcid == 0)
                    return $"{PlaceholderWcid}: summonerSites[{i}].bossWcid is 0 on an enabled tier";

                if (sites[i].AddCount > 0 && sites[i].AllAddWcids().Any(w => w == 0))
                    return $"{PlaceholderWcid}: summonerSites[{i}].{(sites[i].AddWcids != null ? "addWcids has a 0" : "addWcid is 0")} on an enabled tier";

                var window = sites[i].Window;

                if (window != null)
                {
                    if (window.OpenOnDeathOfWcid == 0)
                        return $"{PlaceholderWcid}: summonerSites[{i}].window.openOnDeathOfWcid is 0 on an enabled tier";

                    if (eventExists != null)
                    {
                        foreach (var e in window.HoldEvents ?? new List<string>())
                        {
                            if (!eventExists(e))
                                return $"{UnknownEvent}: summonerSites[{i}].window.holdEvents '{e}' is not in the world event table";
                        }
                    }
                }
            }

            if (t.RetailLock != null && eventExists != null)
            {
                if (!eventExists(t.RetailLock.EventName))
                    return $"{UnknownEvent}: retailLock.eventName '{t.RetailLock.EventName}' is not in the world event table";

                if (t.RetailLock.RestartUnlessEvent != null && !eventExists(t.RetailLock.RestartUnlessEvent))
                    return $"{UnknownEvent}: retailLock.restartUnlessEvent '{t.RetailLock.RestartUnlessEvent}' is not in the world event table";
            }
        }

        return null;
    }

    /// <summary>One site's reinforcements block: null when it may load. Pure.</summary>
    private static string LintReinforcements(DriftTierSummonerSiteDef s, string at)
    {
        var r = s.Reinforcements;

        if (s.AddCount <= 0)
            return Bad(at, "needs addCount above 0 (a wave is the site's add list)");

        // Hazard wisp counts are sized by the set's member count, which a wave grows.
        if (s.Hazard != null)
            return Bad(at, "may not be used together with a hazard block");

        var thresholds = r.AtBossHealth;

        if (thresholds == null || thresholds.Count < 1 || thresholds.Count > MaxWaveThresholds)
            return Bad($"{at}.atBossHealth", $"needs 1..{MaxWaveThresholds} fractions");

        for (var i = 0; i < thresholds.Count; i++)
        {
            if (!(thresholds[i] > 0.0 && thresholds[i] < 1.0))
                return Bad($"{at}.atBossHealth", $"{thresholds[i].ToString(CultureInfo.InvariantCulture)} is not strictly between 0 and 1");

            if (i > 0 && !(thresholds[i] < thresholds[i - 1]))
                return Bad($"{at}.atBossHealth", "must be strictly descending");
        }

        if (r.MaxStanding < s.AddCount || r.MaxStanding > MaxStandingMinions)
            return Bad($"{at}.maxStanding", $"{r.MaxStanding} is not in {s.AddCount}..{MaxStandingMinions}");

        if (r.Text != null && !TextOk(r.Text))
            return Bad($"{at}.text", "must be 1-255 characters when present");

        return null;
    }

    /// <summary>The shape of one site's window (the enabled-tier checks are in Lint): null when it may load. Pure.</summary>
    private static string LintWindow(DriftTierSummonerSiteDef s, string at, string siteAt)
    {
        var w = s.Window;
        var landblock = s.Position.Cell >> 16;

        if (w.OpenSeconds < MinWindowSeconds || w.OpenSeconds > MaxSiteTimerSeconds)
            return Bad($"{at}.openSeconds", $"{w.OpenSeconds} is not in {MinWindowSeconds}..{MaxSiteTimerSeconds}");

        // The Afterglow lasts openSeconds from the boss's death and the adds linger addsLingerSeconds from it: a longer linger
        // would release the hold (door shut, wave 1 restarted) with Drift adds still standing.
        if (s.AddsLingerSeconds > w.OpenSeconds)
            return Bad($"{siteAt}.addsLingerSeconds", $"{s.AddsLingerSeconds} is longer than window.openSeconds {w.OpenSeconds}");

        foreach (var (name, p) in new[] { ("eggPosition", w.EggPosition), ("pedestalPosition", w.PedestalPosition) })
        {
            if (p == null || p.Cell == 0 || (p.Cell >> 16) != landblock)
                return Bad($"{at}.{name}", "needs a non-zero cell in the site's landblock");

            if (!float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(p.Z)
                || !float.IsFinite(p.QW) || !float.IsFinite(p.QX) || !float.IsFinite(p.QY) || !float.IsFinite(p.QZ))
                return Bad($"{at}.{name}", "coordinates must be finite");
        }

        // A landblock instance's static guid is 0x70000000 | (landblock << 12) | n (DeveloperContentCommands).
        if (w.ExitDoorGuid != 0 && w.ExitDoorGuid >> 12 != (0x70000u | landblock))
            return Bad($"{at}.exitDoorGuid", $"0x{w.ExitDoorGuid:X8} is not a static guid of the site's landblock 0x{landblock:X4}");

        // Positions in one landblock share its local frame, so the plain 3D distance (the same one ResolveSite uses).
        var egg = w.EggPosition;
        var distance = System.Numerics.Vector3.Distance(new System.Numerics.Vector3(egg.X, egg.Y, egg.Z), new System.Numerics.Vector3(s.Position.X, s.Position.Y, s.Position.Z));

        if (!(distance <= DriftSummonerLogic.SiteRadiusMetres))
            return Bad($"{at}.eggPosition", $"is {distance.ToString("0.0", CultureInfo.InvariantCulture)} m from the site position; the egg must be within {DriftSummonerLogic.SiteRadiusMetres.ToString(CultureInfo.InvariantCulture)} m to resolve to this site");

        var events = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var e in w.HoldEvents ?? new List<string>())
        {
            if (string.IsNullOrWhiteSpace(e))
                return Bad($"{at}.holdEvents", "an entry is empty");

            // EventManager.GetEventName cuts a name at '@', so a hold on "X@y" would hold an event nobody starts by that name.
            if (e.Contains('@'))
                return Bad($"{at}.holdEvents", $"'{e}' must not contain '@'");

            if (!events.Add(e))
                return Bad($"{at}.holdEvents", $"'{e}' is listed twice");
        }

        var signals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var sig in w.HoldSignals ?? new List<string>())
        {
            if (string.IsNullOrWhiteSpace(sig))
                return Bad($"{at}.holdSignals", "an entry is empty");

            if (!signals.Add(sig))
                return Bad($"{at}.holdSignals", $"'{sig}' is listed twice");
        }

        return null;
    }

    private static bool BandRatioOk(double ratio)
        => double.IsFinite(ratio) && ratio >= DriftTierScalingDef.MinBandRatio && ratio <= DriftTierScalingDef.MaxBandRatio;

    private static string RatioRange
        => $"{DriftTierScalingDef.MinBandRatio.ToString(CultureInfo.InvariantCulture)}..{DriftTierScalingDef.MaxBandRatio.ToString(CultureInfo.InvariantCulture)}";

    private static bool TextOk(string s) => !string.IsNullOrWhiteSpace(s) && s.Length <= MaxTextLength;

    private static string Bad(string field, string why) => $"{BadField}: {field} {why}";

    /// <summary>Reads every *.json in <paramref name="folder"/>. Never throws: an unreadable folder or file is a diagnostic.</summary>
    public static DriftTierStore Load(string folder, Func<string, bool> eventExists = null, Func<uint, bool> weenieExists = null)
    {
        var files = new List<(string, string)>();
        var diagnostics = new List<string>();

        try
        {
            foreach (var path in Directory.GetFiles(folder, "*.json"))
            {
                try
                {
                    files.Add((Path.GetFileName(path), File.ReadAllText(path)));
                }
                catch (Exception ex)
                {
                    diagnostics.Add($"{Path.GetFileName(path)}: {BadFile}: could not read - {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            return new DriftTierStore(new List<DriftTierDef>(), new List<string> { $"{folder}: could not list - {ex.Message}" }, folder);
        }

        var parsed = Parse(files, folder, eventExists, weenieExists);

        if (diagnostics.Count == 0)
            return parsed;

        return new DriftTierStore(parsed.Tiers.ToList(), diagnostics.Concat(parsed.Diagnostics).ToList(), folder);
    }

    /// <summary>Resolves Content/drift-tiers (content_folder, then the exe folder) and loads it. Never throws.</summary>
    public static DriftTierStore LoadFromServerConfig()
    {
        try
        {
            var contentFolder = PropertyManager.GetString("content_folder").Item;
            var exeFolder = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            var folder = WorldEventAxisStore.ResolveFolder(null, contentFolder, exeFolder, new[] { FolderName }, Directory.Exists, out var reason);

            if (folder == null)
            {
                log.Info("[DRIFTTIER] no drift-tiers folder found; no tier is configured");
                return Empty;
            }

            var store = Load(folder, EventManager.IsEventAvailable, wcid => DatabaseManager.World.GetCachedWeenie(wcid) != null);
            log.Info($"[DRIFTTIER] loaded {store.Tiers.Count} tier(s) from {folder} ({reason}): {string.Join(", ", store.Tiers.Select(t => t.Id + (t.Enabled ? "" : t.HeldReason != null ? " (" + t.HeldReason + ")" : " (draft)")))}");

            foreach (var d in store.Diagnostics)
                log.Warn($"[DRIFTTIER] {d}");

            // An enabled tier with an unknown event is refused by the lint; a draft only warns.
            foreach (var t in store.Tiers)
                if (t.RetailLock != null && !EventManager.IsEventAvailable(t.RetailLock.EventName))
                    log.Warn($"[DRIFTTIER] {t.Id} (draft): retailLock event '{t.RetailLock.EventName}' is not in the world event table");

            return store;
        }
        catch (Exception ex)
        {
            log.Error("[DRIFTTIER] loading the tier store threw; no tier is configured", ex);
            return Empty;
        }
    }
}
