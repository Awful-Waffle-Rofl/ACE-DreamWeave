using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization;

using ACE.Server.HazardMechanics;
using ACE.Server.WorldEvents;

namespace ACE.Server.DriftTiers;

/// <summary>
/// A summoner site's optional "hazard" block (Drift difficulty step 7): the wisps that launch from the site's STANDING adds
/// (the Curator's Torment Wardens; from random points of the area once none stands) while the boss fights. Geometry lives here; the live dials (on/off, pct, interval) are the
/// tier's drift_tier_&lt;id&gt;_hazard_* settings. Pure data, linted by <see cref="DriftHazardSchema.LintSiteHazard"/>.
///
/// <code>
/// "hazard": {
///   "kind": "wisps",            // the only kind a site takes
///   "element": "lightning",     // fire | acid | frost | lightning | earth (WorldEventHazardElements): wisp, pillar, damage type, verb
///   "from": "adds",             // the wisps spawn at the standing adds' addPositions (the site must have addPositions)
///   "perOrigin": 1,             // wisps per standing add, 1..4 (n = perOrigin x ALL the adds, standing or not, dealt round-robin over the standing ones; with none standing, one random point of the area per wisp)
///   "area": { "minX": 8, "maxX": 52, "minY": -120, "maxY": -79,   // landblock-local rect on the site's landblock, measured
///             "groundZ": -42, "ceilingZ": -30,                    // the floor plane; the ceiling face (optional)
///             "bandBelow": 0.5, "bandAbove": 12 },                // the hit band around the floor
///   "args": { "cycles": "3" }   // optional extra wisps keys; host-owned keys are refused (DriftHazardSchema.HostOwnedKeys)
/// }
/// </code>
/// </summary>
public sealed class DriftSiteHazardDef
{
    public const string KindWisps = "wisps";
    public const string FromAdds = "adds";
    public const int DefaultPerOrigin = 1;

    [JsonPropertyName("kind")] public string Kind { get; set; }
    [JsonPropertyName("element")] public string Element { get; set; }
    [JsonPropertyName("from")] public string From { get; set; }
    [JsonPropertyName("perOrigin")] public int PerOrigin { get; set; } = DefaultPerOrigin;
    [JsonPropertyName("area")] public DriftHazardAreaDef Area { get; set; }

    /// <summary>Optional extra mechanic keys (key -> value), laid over the host's defaults and under its owned keys.</summary>
    [JsonPropertyName("args")] public Dictionary<string, string> Args { get; set; }

    /// <summary>The parsed element (valid once linted).</summary>
    public WorldEventHazardElement ElementValue => WorldEventHazardElements.TryParse(Element, out var e) ? e : WorldEventHazardElement.Fire;
}

/// <summary>An indoor hazard area: a landblock-local rect with a flat floor (HazardRegion.Rect, HazardGroundMode.Plane).</summary>
public sealed class DriftHazardAreaDef
{
    [JsonPropertyName("minX")] public float MinX { get; set; }
    [JsonPropertyName("maxX")] public float MaxX { get; set; }
    [JsonPropertyName("minY")] public float MinY { get; set; }
    [JsonPropertyName("maxY")] public float MaxY { get; set; }
    [JsonPropertyName("groundZ")] public float GroundZ { get; set; }

    /// <summary>Optional ceiling face: above the floor when present.</summary>
    [JsonPropertyName("ceilingZ")] public float? CeilingZ { get; set; }

    [JsonPropertyName("bandBelow")] public float BandBelow { get; set; } = 0.5f;
    [JsonPropertyName("bandAbove")] public float BandAbove { get; set; } = 10f;

    /// <summary>True when (x, y) is inside the rect, edges included.</summary>
    public bool Contains(float x, float y) => x >= MinX && x <= MaxX && y >= MinY && y <= MaxY;
}

/// <summary>
/// A defense's optional "finaleHazard" block: rolling balls from each portal during the FINALE only (the Summoning). The arena is
/// a circle of <see cref="Radius"/> round the defense anchor (HazardRegion.ArenaCircle, spanning landblocks), its band
/// <see cref="HalfHeight"/> above and below the anchor. Linted by <see cref="DriftHazardSchema.LintFinaleHazard"/>.
///
/// <code>
/// "finaleHazard": { "kind": "balls", "element": "fire", "from": "portals", "radius": 75, "halfHeight": 15,
///                   "args": { "pattern": "fan" } }   // pattern fan | ring-out; host-owned keys are refused
/// </code>
/// </summary>
public sealed class DriftFinaleHazardDef
{
    public const string KindBalls = "balls";
    public const string FromPortals = "portals";

    [JsonPropertyName("kind")] public string Kind { get; set; }
    [JsonPropertyName("element")] public string Element { get; set; }
    [JsonPropertyName("from")] public string From { get; set; }
    [JsonPropertyName("radius")] public double Radius { get; set; }
    [JsonPropertyName("halfHeight")] public double HalfHeight { get; set; } = 15;
    [JsonPropertyName("args")] public Dictionary<string, string> Args { get; set; }

    public WorldEventHazardElement ElementValue => WorldEventHazardElements.TryParse(Element, out var e) ? e : WorldEventHazardElement.Fire;
}

/// <summary>The pure lint of both hazard blocks. Each refusal is "field why", the field relative to the block's own path.</summary>
public static class DriftHazardSchema
{
    public const int MinPerOrigin = 1, MaxPerOrigin = 4;

    /// <summary>The arena radius cap: a circle of diameter under 192 m always fits the 2 x 2 landblocks a span can cover.</summary>
    public const double MaxFinaleRadius = 90;

    public const double MaxHalfHeight = 50;
    public const float MaxBand = 50f;

    /// <summary>The balls patterns a finale may name: both start at the portal (cx/cy).</summary>
    public static readonly IReadOnlyList<string> FinalePatterns = new[] { BallPatterns.Fan, BallPatterns.RingOut };

    /// <summary>Keys the host sets itself (damage, element visuals, where and how many); a JSON args block may not name them.</summary>
    public static readonly IReadOnlyCollection<string> HostOwnedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        HazardDefaults.PctKey, HazardDefaults.DamageTypeKey, HazardDefaults.HitVerbKey,
        "wisp_wcid", "ball_wcid", "script", "mark_script", "marker_script", "origins", "n", "cx", "cy",
    };

    /// <summary>Null when every args entry is a plain key=value (no blank, no whitespace or '=') and no host-owned key.</summary>
    public static string LintArgs(Dictionary<string, string> args, string at)
    {
        if (args == null)
            return null;

        foreach (var kv in args)
        {
            if (!Plain(kv.Key) || !Plain(kv.Value))
                return $"{at} entry '{kv.Key}={kv.Value}' must be a non-empty key and value without spaces or '='";

            if (HostOwnedKeys.Contains(kv.Key))
                return $"{at}.{kv.Key} is set by the host (host-owned keys: {string.Join(", ", HostOwnedKeys.OrderBy(k => k, StringComparer.Ordinal))})";
        }

        return null;
    }

    /// <summary>Null when <paramref name="site"/>'s hazard (non-null) may be used; else "field why" with <paramref name="at"/> the block's path.</summary>
    public static string LintSiteHazard(DriftTierSummonerSiteDef site, string at)
    {
        var h = site.Hazard;

        if (!string.Equals(h.Kind, DriftSiteHazardDef.KindWisps, StringComparison.Ordinal))
            return $"{at}.kind '{h.Kind}' must be '{DriftSiteHazardDef.KindWisps}'";

        if (!WorldEventHazardElements.TryParse(h.Element, out _))
            return $"{at}.element '{h.Element}' must be fire, acid, frost, lightning or earth";

        if (!string.Equals(h.From, DriftSiteHazardDef.FromAdds, StringComparison.Ordinal))
            return $"{at}.from '{h.From}' must be '{DriftSiteHazardDef.FromAdds}'";

        if (site.AddPositions == null || site.AddPositions.Count == 0)
            return $"{at}.from 'adds' needs the site's addPositions";

        if (h.PerOrigin < MinPerOrigin || h.PerOrigin > MaxPerOrigin)
            return $"{at}.perOrigin {h.PerOrigin} is not in {MinPerOrigin}..{MaxPerOrigin}";

        if (site.AddPositions.Count * h.PerOrigin > WispSettings.MaxCount)
            return $"{at}.perOrigin {h.PerOrigin} x {site.AddPositions.Count} adds is more than {WispSettings.MaxCount} wisps";

        var a = h.Area;

        if (a == null)
            return $"{at}.area is required";

        if (!float.IsFinite(a.MinX) || !float.IsFinite(a.MaxX) || !float.IsFinite(a.MinY) || !float.IsFinite(a.MaxY) || !float.IsFinite(a.GroundZ)
            || (a.CeilingZ.HasValue && !float.IsFinite(a.CeilingZ.Value)) || !float.IsFinite(a.BandBelow) || !float.IsFinite(a.BandAbove))
            return $"{at}.area values must be finite";

        if (a.MinX >= a.MaxX || a.MinY >= a.MaxY)
            return $"{at}.area needs minX < maxX and minY < maxY";

        if (a.MinX < 0 || a.MaxX > 192 || a.MinY < -192 || a.MaxY > 192)
            return $"{at}.area must lie on the site's landblock (landblock-local metres)";

        if (a.CeilingZ.HasValue && a.CeilingZ.Value <= a.GroundZ)
            return $"{at}.area.ceilingZ {F(a.CeilingZ.Value)} must be above groundZ {F(a.GroundZ)}";

        if (a.BandBelow < 0 || a.BandBelow > MaxBand || a.BandAbove <= 0 || a.BandAbove > MaxBand)
            return $"{at}.area band (bandBelow {F(a.BandBelow)}, bandAbove {F(a.BandAbove)}) must be in 0..{F(MaxBand)} and (0, {F(MaxBand)}]";

        for (var p = 0; p < site.AddPositions.Count; p++)
        {
            var ap = site.AddPositions[p];

            if (ap == null || !a.Contains(ap.X, ap.Y))
                return $"{at}.area does not contain addPositions[{p}], where its wisps spawn";
        }

        return LintArgs(h.Args, $"{at}.args");
    }

    /// <summary>Null when the defense's finale hazard (non-null) may be used; else "field why" relative to "defense.".</summary>
    public static string LintFinaleHazard(DriftFinaleHazardDef h)
    {
        const string at = "finaleHazard";

        if (!string.Equals(h.Kind, DriftFinaleHazardDef.KindBalls, StringComparison.Ordinal))
            return $"{at}.kind '{h.Kind}' must be '{DriftFinaleHazardDef.KindBalls}'";

        if (!WorldEventHazardElements.TryParse(h.Element, out _))
            return $"{at}.element '{h.Element}' must be fire, acid, frost, lightning or earth";

        if (!string.Equals(h.From, DriftFinaleHazardDef.FromPortals, StringComparison.Ordinal))
            return $"{at}.from '{h.From}' must be '{DriftFinaleHazardDef.FromPortals}'";

        if (!double.IsFinite(h.Radius) || h.Radius <= 0 || h.Radius > MaxFinaleRadius)
            return $"{at}.radius {F(h.Radius)} is not in (0, {F(MaxFinaleRadius)}]";

        if (!double.IsFinite(h.HalfHeight) || h.HalfHeight <= 0 || h.HalfHeight > MaxHalfHeight)
            return $"{at}.halfHeight {F(h.HalfHeight)} is not in (0, {F(MaxHalfHeight)}]";

        var args = LintArgs(h.Args, $"{at}.args");

        if (args != null)
            return args;

        if (h.Args != null)
        {
            var pattern = h.Args.FirstOrDefault(kv => string.Equals(kv.Key, "pattern", StringComparison.OrdinalIgnoreCase)).Value;

            if (pattern != null && !FinalePatterns.Contains(pattern))
                return $"{at}.args.pattern '{pattern}' must be {string.Join(" or ", FinalePatterns)} (a pattern that starts at the portal)";
        }

        return null;
    }

    private static bool Plain(string s) => !string.IsNullOrWhiteSpace(s) && s.IndexOfAny(new[] { ' ', '\t', '\r', '\n', '=' }) < 0;

    private static string F(double v) => v.ToString(CultureInfo.InvariantCulture);
}
