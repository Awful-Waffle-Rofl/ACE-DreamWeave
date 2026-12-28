using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ACE.Server.DriftTiers;

/// <summary>
/// A tier's "defense" block (WP4): the defended knight, the portals around him, the static waves, the finale, and the run's
/// clocks. Parsed from the tier file's raw "defense" object by <see cref="DriftDefenseSchema.Parse"/> (the store's lint), so a
/// draft file that still carries "defense": { } keeps loading. Every field has the default the Summoning plan uses.
///
/// <code>
/// "defense": {
///   "knightWcid": 1008758,             // the defended NPC; spawned at the turn-in NPC's spot
///   "knightLingerSeconds": 300,        // after a win he stays this long (the reward claim window), 0..3600
///   "knightUndefendedSeconds": 90,     // Hold pacing: one seeker alone brings him down in this many seconds, 5..1800
///   "knightMinDeathSeconds": 30,       // Hold pacing: the fastest any number of seekers can, 0..600 (0 = no floor)
///   "knightPlayerHealCap": 0.10,       // players may heal him, at most this share of his max health per 10 s, 0..1 (0 = off)
///                                      // (static: no per-participant scaling exists in this host - one participant, 0 per head)
///   "portalScale": 1.2,                // the Hold portal stack's scale (Threads outdoor uses 0.6), (0, 2]
///   "portalSearchMin": 40,             // a portal whose spot is not walkable is moved along its bearing within
///   "portalSearchMax": 60,             //   [portalSearchMin, portalSearchMax] metres
///   "portals": [ { "wcid": 1008765, "bearingDegrees": 60, "distance": 50 }, ... ],  // 1..6; default 3 at 60/180/300, 50 m
///   "waves": [ { "perPortal": 4, "levelMin": 350, "levelMax": 380, "wcidPool": [ ... ], "seekerShare": 0.34 }, ... ],
///   "waveAdvance": { "intervalSeconds": 75, "onCleared": true, "minWaveSeconds": 40 },  // cleared advances only after min
///   "finale": { "bossWcids": [ a, b, c ], "bossLevel": 500, "escortPerPortal": 3, "escortLevel": 450,
///               "escortWcidPool": [ ... ], "escortSeekerShare": 0.34 },
///   "timeoutSeconds": 1500,            // the knight still standing at this point loses (the run never ends in a draw)
///   "sweepWcids": [ 39455 ],           // leftover creatures removed from the held blocks at start (0..16 wcids)
///   "presenceRadius": 120,             // reward eligibility: present within this radius (3D) of the knight AT THE WIN,
///                                      // same instance, outdoors, any level
///   "knightStrike": {                  // optional (absent = he never strikes): the knight holds his post and strikes this
///     "intervalSeconds": 3,            //   run's nearest standing creature within range, once per interval, 1..60
///     "range": 5,                      //   metres, 3D, same landblock instance, outdoors, (0, 100]; his sword's reach
///     "damageFraction": 0.05,          //   of the target's max health, trash and escorts, (0, 1]
///     "bossDamageFraction": 0.01 }     //   of the target's max health, finale bosses, (0, 1]
/// }
/// </code>
/// </summary>
public sealed class DriftDefenseDef
{
    [JsonPropertyName("knightWcid")] public uint KnightWcid { get; set; }
    [JsonPropertyName("knightLingerSeconds")] public int KnightLingerSeconds { get; set; } = 300;
    [JsonPropertyName("knightUndefendedSeconds")] public double KnightUndefendedSeconds { get; set; } = 90;
    [JsonPropertyName("knightMinDeathSeconds")] public double KnightMinDeathSeconds { get; set; } = 30;

    /// <summary>Players may heal the knight, at most this share of his max health per ten seconds; 0 = no player healing.</summary>
    [JsonPropertyName("knightPlayerHealCap")] public double KnightPlayerHealCap { get; set; } = 0.10;
    [JsonPropertyName("portalScale")] public double PortalScale { get; set; } = 1.2;
    [JsonPropertyName("portalSearchMin")] public double PortalSearchMin { get; set; } = 40;
    [JsonPropertyName("portalSearchMax")] public double PortalSearchMax { get; set; } = 60;

    /// <summary>Null (absent) reads as <see cref="DriftDefenseSchema.DefaultPortals"/>.</summary>
    [JsonPropertyName("portals")] public List<DriftDefensePortalDef> Portals { get; set; }

    [JsonPropertyName("waves")] public List<DriftDefenseWaveDef> Waves { get; set; } = new List<DriftDefenseWaveDef>();
    [JsonPropertyName("waveAdvance")] public DriftDefenseWaveAdvanceDef WaveAdvance { get; set; } = new DriftDefenseWaveAdvanceDef();
    [JsonPropertyName("finale")] public DriftDefenseFinaleDef Finale { get; set; } = new DriftDefenseFinaleDef();
    [JsonPropertyName("timeoutSeconds")] public int TimeoutSeconds { get; set; } = 1500;
    [JsonPropertyName("presenceRadius")] public double PresenceRadius { get; set; } = 120;

    /// <summary>Leftover creatures of these wcids are removed from the held landblocks when the defense starts (arena hygiene).</summary>
    [JsonPropertyName("sweepWcids")] public List<uint> SweepWcids { get; set; } = new List<uint>();

    /// <summary>Optional. The knight's own strikes at this run's creatures (<see cref="DriftKnightStrike"/>); null = he never strikes.</summary>
    [JsonPropertyName("knightStrike")] public DriftKnightStrikeDef KnightStrike { get; set; }

    /// <summary>Optional. Rolling balls from every portal during the finale (<see cref="DriftFinaleHazardDef"/>); null = none.</summary>
    [JsonPropertyName("finaleHazard")] public DriftFinaleHazardDef FinaleHazard { get; set; }
}

/// <summary>
/// The knight fights from his post (owner rulings 2026-12-03 "Holds post, strikes" and 2026-12-04 "visible melee strikes"): he never
/// moves, he holds a sword and shield in melee stance, and while the run is active (not during the win's claim window) and he
/// stands, every <see cref="IntervalSeconds"/> he turns to the nearest standing creature of THIS run within <see cref="Range"/>,
/// swings at it, and it takes a share of its max health when the swing connects (the share is fixed, not rolled). Every field is
/// optional and defaults as below.
/// </summary>
public sealed class DriftKnightStrikeDef
{
    public const double DefaultIntervalSeconds = 3;
    public const double DefaultRange = 5;
    public const double DefaultDamageFraction = 0.05;
    public const double DefaultBossDamageFraction = 0.01;

    /// <summary>Seconds between strikes, 1..60 (the runner ticks once a second, so less than 1 would not strike faster).</summary>
    [JsonPropertyName("intervalSeconds")] public double IntervalSeconds { get; set; } = DefaultIntervalSeconds;

    /// <summary>Metres, 3D, in the knight's landblock instance, outdoors; (0, 100].</summary>
    [JsonPropertyName("range")] public double Range { get; set; } = DefaultRange;

    /// <summary>A strike on trash or an escort deals this share of the target's max health, (0, 1].</summary>
    [JsonPropertyName("damageFraction")] public double DamageFraction { get; set; } = DefaultDamageFraction;

    /// <summary>A strike on a finale boss deals this share of the target's max health, (0, 1].</summary>
    [JsonPropertyName("bossDamageFraction")] public double BossDamageFraction { get; set; } = DefaultBossDamageFraction;
}

public sealed class DriftDefensePortalDef
{
    /// <summary>The portal weenie: every layer of the Hold portal stack at this portal uses it. 0 = draft placeholder.</summary>
    [JsonPropertyName("wcid")] public uint Wcid { get; set; }

    /// <summary>Compass bearing from the knight, degrees (0 = north, 90 = east).</summary>
    [JsonPropertyName("bearingDegrees")] public double BearingDegrees { get; set; }

    [JsonPropertyName("distance")] public double Distance { get; set; } = 50;

    /// <summary>
    /// The finale hazard's element for the balls rolling out of THIS portal (fire | acid | frost | lightning | earth), so each portal's
    /// balls can match the boss it sends. Absent: the finaleHazard block's own element.
    /// </summary>
    [JsonPropertyName("hazardElement")] public string HazardElement { get; set; }
}

public sealed class DriftDefenseWaveDef
{
    /// <summary>Creatures each portal sends in this wave (all portals at once).</summary>
    [JsonPropertyName("perPortal")] public int PerPortal { get; set; }

    /// <summary>Each creature's fixed level is drawn uniformly from [levelMin, levelMax].</summary>
    [JsonPropertyName("levelMin")] public int LevelMin { get; set; }
    [JsonPropertyName("levelMax")] public int LevelMax { get; set; }

    [JsonPropertyName("wcidPool")] public List<uint> WcidPool { get; set; } = new List<uint>();

    /// <summary>The share of each portal's creatures that go for the knight (rounded half away from zero); the rest fight players.</summary>
    [JsonPropertyName("seekerShare")] public double SeekerShare { get; set; } = 1.0 / 3.0;
}

public sealed class DriftDefenseWaveAdvanceDef
{
    /// <summary>The next wave comes this many seconds after the current one began, cleared or not.</summary>
    [JsonPropertyName("intervalSeconds")] public int IntervalSeconds { get; set; } = 75;

    /// <summary>The next wave also comes as soon as no wave creature is standing (but never before minWaveSeconds).</summary>
    [JsonPropertyName("onCleared")] public bool OnCleared { get; set; } = true;

    /// <summary>A cleared wave still lasts at least this many seconds (0..intervalSeconds).</summary>
    [JsonPropertyName("minWaveSeconds")] public int MinWaveSeconds { get; set; } = 40;
}

public sealed class DriftDefenseFinaleDef
{
    /// <summary>One boss per portal, in portal order (boss i comes through portal i, wrapping when there are more portals).</summary>
    [JsonPropertyName("bossWcids")] public List<uint> BossWcids { get; set; } = new List<uint>();
    [JsonPropertyName("bossLevel")] public int BossLevel { get; set; } = 500;
    [JsonPropertyName("escortPerPortal")] public int EscortPerPortal { get; set; } = 3;
    [JsonPropertyName("escortLevel")] public int EscortLevel { get; set; } = 450;
    [JsonPropertyName("escortWcidPool")] public List<uint> EscortWcidPool { get; set; } = new List<uint>();

    /// <summary>The share of each portal's escorts that go for the knight. The bosses never do: they fight players.</summary>
    [JsonPropertyName("escortSeekerShare")] public double EscortSeekerShare { get; set; } = 1.0 / 3.0;
}

/// <summary>Parses and lints the defense block. Pure; never throws.</summary>
public static class DriftDefenseSchema
{
    public const int MaxPortals = 6;
    public const int MaxWaves = 20;
    public const int MaxPerPortal = 12;
    public const int MaxPool = 16;
    public const int MaxLevel = DriftTierStore.MaxLevel;
    public const double MaxPortalScale = 2.0;
    public const double MinPortalDistance = 10;
    public const double MaxPortalDistance = 120;
    public const int MaxLingerSeconds = 3600;
    public const int MinTimeoutSeconds = 60;
    public const int MaxTimeoutSeconds = 7200;
    public const int MinIntervalSeconds = 5;
    public const int MaxIntervalSeconds = 1800;
    public const double MaxPresenceRadius = 400;
    public const double MinStrikeIntervalSeconds = 1;
    public const double MaxStrikeIntervalSeconds = 60;
    public const double MaxStrikeRange = 100;

    private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>The portals an absent "portals" key gets: three at 60, 180 and 300 degrees, 50 m out, wcid 0 (a draft placeholder).</summary>
    public static List<DriftDefensePortalDef> DefaultPortals() => new List<DriftDefensePortalDef>
    {
        new DriftDefensePortalDef { BearingDegrees = 60, Distance = 50 },
        new DriftDefensePortalDef { BearingDegrees = 180, Distance = 50 },
        new DriftDefensePortalDef { BearingDegrees = 300, Distance = 50 },
    };

    /// <summary>
    /// The defense block as a validated def, or null with <paramref name="refusal"/> (a "field why" text the store prefixes
    /// with "defense."). <paramref name="enabled"/> additionally demands a runnable defense: a knight and every wcid set, at
    /// least one wave and at least one finale boss. A draft may leave all of that out ("defense": { } loads). Pure.
    /// </summary>
    public static DriftDefenseDef Parse(JsonElement raw, bool enabled, out string refusal)
    {
        refusal = null;

        if (raw.ValueKind != JsonValueKind.Object)
        {
            refusal = "must be a JSON object";
            return null;
        }

        DriftDefenseDef def;

        try
        {
            def = raw.Deserialize<DriftDefenseDef>(JsonOptions);
        }
        catch (Exception ex)
        {
            refusal = $"is not a valid defense block - {ex.Message}";
            return null;
        }

        if (def == null)
        {
            refusal = "must be a JSON object";
            return null;
        }

        def.Portals ??= DefaultPortals();
        def.Waves ??= new List<DriftDefenseWaveDef>();
        def.WaveAdvance ??= new DriftDefenseWaveAdvanceDef();
        def.Finale ??= new DriftDefenseFinaleDef();
        def.SweepWcids ??= new List<uint>();

        refusal = Lint(def, enabled);
        return refusal == null ? def : null;
    }

    /// <summary>Null when <paramref name="d"/> may be used; else "field why" (the field relative to "defense."). Pure.</summary>
    public static string Lint(DriftDefenseDef d, bool enabled)
    {
        if (d == null)
            return "is required";

        if (d.KnightLingerSeconds < 0 || d.KnightLingerSeconds > MaxLingerSeconds)
            return $"knightLingerSeconds {d.KnightLingerSeconds} is not in 0..{MaxLingerSeconds}";

        if (!InRange(d.KnightUndefendedSeconds, 5, 1800))
            return $"knightUndefendedSeconds {F(d.KnightUndefendedSeconds)} is not in 5..1800";

        if (!InRange(d.KnightMinDeathSeconds, 0, 600))
            return $"knightMinDeathSeconds {F(d.KnightMinDeathSeconds)} is not in 0..600";

        if (!InRange(d.KnightPlayerHealCap, 0, 1))
            return $"knightPlayerHealCap {F(d.KnightPlayerHealCap)} is not in 0..1";

        if (!double.IsFinite(d.PortalScale) || d.PortalScale <= 0 || d.PortalScale > MaxPortalScale)
            return $"portalScale {F(d.PortalScale)} is not in (0, {F(MaxPortalScale)}]";

        if (!InRange(d.PortalSearchMin, MinPortalDistance, MaxPortalDistance) || !InRange(d.PortalSearchMax, MinPortalDistance, MaxPortalDistance) || d.PortalSearchMin > d.PortalSearchMax)
            return $"portalSearchMin/portalSearchMax must satisfy {F(MinPortalDistance)} <= min <= max <= {F(MaxPortalDistance)}";

        if (d.Portals.Count < 1 || d.Portals.Count > MaxPortals)
            return $"portals has {d.Portals.Count} entries, 1 to {MaxPortals} needed";

        for (var i = 0; i < d.Portals.Count; i++)
        {
            var p = d.Portals[i];

            if (p == null)
                return $"portals[{i}] is null";

            if (!double.IsFinite(p.BearingDegrees))
                return $"portals[{i}].bearingDegrees must be finite";

            if (!InRange(p.Distance, MinPortalDistance, MaxPortalDistance))
                return $"portals[{i}].distance {F(p.Distance)} is not in {F(MinPortalDistance)}..{F(MaxPortalDistance)}";

            if (p.HazardElement != null && !ACE.Server.WorldEvents.WorldEventHazardElements.TryParse(p.HazardElement, out _))
                return $"portals[{i}].hazardElement '{p.HazardElement}' must be fire, acid, frost, lightning or earth";
        }

        if (d.Waves.Count > MaxWaves)
            return $"waves has {d.Waves.Count} entries, at most {MaxWaves}";

        for (var i = 0; i < d.Waves.Count; i++)
        {
            var w = d.Waves[i];
            var at = $"waves[{i}]";

            if (w == null)
                return $"{at} is null";

            if (w.PerPortal < 1 || w.PerPortal > MaxPerPortal)
                return $"{at}.perPortal {w.PerPortal} is not in 1..{MaxPerPortal}";

            if (w.LevelMin < 1 || w.LevelMax > MaxLevel || w.LevelMin > w.LevelMax)
                return $"{at}.levelMin/levelMax must satisfy 1 <= min <= max <= {MaxLevel}";

            var pool = PoolError(w.WcidPool, $"{at}.wcidPool");

            if (pool != null)
                return pool;

            if (!InRange(w.SeekerShare, 0, 1))
                return $"{at}.seekerShare {F(w.SeekerShare)} is not in 0..1";
        }

        if (d.WaveAdvance.IntervalSeconds < MinIntervalSeconds || d.WaveAdvance.IntervalSeconds > MaxIntervalSeconds)
            return $"waveAdvance.intervalSeconds {d.WaveAdvance.IntervalSeconds} is not in {MinIntervalSeconds}..{MaxIntervalSeconds}";

        if (d.WaveAdvance.MinWaveSeconds < 0 || d.WaveAdvance.MinWaveSeconds > d.WaveAdvance.IntervalSeconds)
            return $"waveAdvance.minWaveSeconds {d.WaveAdvance.MinWaveSeconds} is not in 0..intervalSeconds ({d.WaveAdvance.IntervalSeconds})";

        var f = d.Finale;
        var bosses = f.BossWcids ?? new List<uint>();

        if (bosses.Count > MaxPortals)
            return $"finale.bossWcids has {bosses.Count} entries, at most {MaxPortals}";

        if (f.BossLevel < 1 || f.BossLevel > MaxLevel)
            return $"finale.bossLevel {f.BossLevel} is not in 1..{MaxLevel}";

        if (f.EscortPerPortal < 0 || f.EscortPerPortal > MaxPerPortal)
            return $"finale.escortPerPortal {f.EscortPerPortal} is not in 0..{MaxPerPortal}";

        if (f.EscortPerPortal > 0)
        {
            if (f.EscortLevel < 1 || f.EscortLevel > MaxLevel)
                return $"finale.escortLevel {f.EscortLevel} is not in 1..{MaxLevel}";

            var pool = PoolError(f.EscortWcidPool, "finale.escortWcidPool");

            if (pool != null)
                return pool;
        }

        if (!InRange(f.EscortSeekerShare, 0, 1))
            return $"finale.escortSeekerShare {F(f.EscortSeekerShare)} is not in 0..1";

        if (d.TimeoutSeconds < MinTimeoutSeconds || d.TimeoutSeconds > MaxTimeoutSeconds)
            return $"timeoutSeconds {d.TimeoutSeconds} is not in {MinTimeoutSeconds}..{MaxTimeoutSeconds}";

        if (!double.IsFinite(d.PresenceRadius) || d.PresenceRadius <= 0 || d.PresenceRadius > MaxPresenceRadius)
            return $"presenceRadius {F(d.PresenceRadius)} is not in (0, {F(MaxPresenceRadius)}]";

        var sweep = PoolError(d.SweepWcids, "sweepWcids");

        if (sweep != null)
            return sweep;

        if (d.SweepWcids.Any(w => w == 0))
            return "sweepWcids has a 0";

        var k = d.KnightStrike;

        if (k != null)
        {
            if (!InRange(k.IntervalSeconds, MinStrikeIntervalSeconds, MaxStrikeIntervalSeconds))
                return $"knightStrike.intervalSeconds {F(k.IntervalSeconds)} is not in {F(MinStrikeIntervalSeconds)}..{F(MaxStrikeIntervalSeconds)}";

            if (!double.IsFinite(k.Range) || k.Range <= 0 || k.Range > MaxStrikeRange)
                return $"knightStrike.range {F(k.Range)} is not in (0, {F(MaxStrikeRange)}]";

            if (!double.IsFinite(k.DamageFraction) || k.DamageFraction <= 0 || k.DamageFraction > 1)
                return $"knightStrike.damageFraction {F(k.DamageFraction)} is not in (0, 1]";

            if (!double.IsFinite(k.BossDamageFraction) || k.BossDamageFraction <= 0 || k.BossDamageFraction > 1)
                return $"knightStrike.bossDamageFraction {F(k.BossDamageFraction)} is not in (0, 1]";
        }

        if (d.FinaleHazard != null)
        {
            var hazard = DriftHazardSchema.LintFinaleHazard(d.FinaleHazard);

            if (hazard != null)
                return hazard;
        }

        if (enabled)
            return RunnableRefusal(d);

        return null;
    }

    /// <summary>
    /// Null when the defense can actually run: a knight, every portal and pool wcid above 0, at least one wave and at least
    /// one finale boss. The enabled-tier lint, and the runner's refusal for a draft started by /drifttier defense. Pure.
    /// </summary>
    public static string RunnableRefusal(DriftDefenseDef d)
    {
        if (d == null)
            return "is required";

        if (d.KnightWcid == 0)
            return "knightWcid is 0 (a placeholder)";

        if (d.Portals == null || d.Portals.Count == 0)
            return "portals is empty";

        if (d.Portals.Any(p => p.Wcid == 0))
            return "a portals[].wcid is 0 (a placeholder)";

        if (d.Waves == null || d.Waves.Count == 0)
            return "waves is empty";

        if (d.Waves.Any(w => w.WcidPool == null || w.WcidPool.Count == 0 || w.WcidPool.Any(x => x == 0)))
            return "a waves[].wcidPool is empty or has a 0 (a placeholder)";

        var bosses = d.Finale?.BossWcids;

        if (bosses == null || bosses.Count == 0 || bosses.Any(x => x == 0))
            return "finale.bossWcids is empty or has a 0 (a placeholder)";

        if (d.Finale.EscortPerPortal > 0 && (d.Finale.EscortWcidPool == null || d.Finale.EscortWcidPool.Count == 0 || d.Finale.EscortWcidPool.Any(x => x == 0)))
            return "finale.escortWcidPool is empty or has a 0 (a placeholder)";

        return null;
    }

    private static string PoolError(List<uint> pool, string at)
    {
        var p = pool ?? new List<uint>();

        if (p.Count > MaxPool)
            return $"{at} has {p.Count} entries, at most {MaxPool}";

        return null;
    }

    private static bool InRange(double v, double lo, double hi) => double.IsFinite(v) && v >= lo && v <= hi;

    private static string F(double v) => v.ToString(CultureInfo.InvariantCulture);
}
