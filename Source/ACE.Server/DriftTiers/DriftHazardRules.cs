using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;

using ACE.Server.HazardMechanics;
using ACE.Server.WorldEvents;

namespace ACE.Server.DriftTiers;

/// <summary>One possible wisp origin: an add's landblock-local point and whether it still stands.</summary>
public readonly record struct DriftHazardOrigin(bool Standing, float X, float Y);

/// <summary>
/// One defense tick's finale-hazard decision (<see cref="DriftHazardRules.FinaleStep"/>): stop the live runs (and why), launch one run
/// per portal, or skip a due launch because no eligible player stands in the arena; and the next launch time to keep.
/// </summary>
public sealed record DriftFinaleHazardStep(bool Stop, string StopReason, bool Launch, bool SkippedNoPlayer, DateTime? NextAt);

/// <summary>
/// Every decision of the Drift Tier hazards that is not world access (Drift difficulty step 8): the regions, the run args (host
/// defaults under the tier file's args under the host-owned keys), and the launch and stop decisions both drivers take. Pure: no
/// PropertyManager, no world, no clock of its own.
/// </summary>
public static class DriftHazardRules
{
    /// <summary>The wisps' height over the floor plane (the Pinnacle rooms' offset).</summary>
    public const float HazardOffset = HazardRegionPresets.PinnacleWispOffset;

    /// <summary>The host's structural defaults for a site's wisps; the tier file's args may override them.</summary>
    public const string WispDefaults = "pattern=scatter cycles=1";

    /// <summary>The host's structural defaults for a finale's balls; the tier file's args may override them.</summary>
    public const string BallDefaults = "pattern=fan waves=1";

    // ---- regions ------------------------------------------------------------------------------------------------------

    /// <summary>The site hazard's indoor rect on the site's landblock: a flat floor at groundZ, the wisps HazardOffset over it.</summary>
    public static HazardRegion SiteRegion(DriftSiteHazardDef h, string name, ushort landblock, uint instance)
    {
        var a = h.Area;

        return HazardRegion.Rect(name, landblock, instance, false,
            a.MinX, a.MaxX, a.MinY, a.MaxY,
            HazardGroundMode.Plane,
            groundPlaneZ: a.GroundZ,
            hazardPlaneZ: null,
            hazardOffset: HazardOffset,
            ceilingZ: a.CeilingZ,
            bandBelow: a.BandBelow,
            bandAbove: a.BandAbove);
    }

    /// <summary>The finale arena: a circle of the block's radius round the anchor (spanning landblocks), its band halfHeight either side of the anchor's z.</summary>
    public static HazardRegion FinaleRegion(DriftFinaleHazardDef h, string name, ushort anchorLandblock, uint instance, Vector3 anchorLocal)
        => HazardRegion.ArenaCircle(name, anchorLandblock, instance, anchorLocal.X, anchorLocal.Y, (float)h.Radius, HazardOffset,
            anchorLocal.Z - (float)h.HalfHeight, anchorLocal.Z + (float)h.HalfHeight);

    // ---- args ---------------------------------------------------------------------------------------------------------

    /// <summary>The element keys of <paramref name="kind"/> (WorldEventHazards.BuildStart's set): damage_type and hit_verb, plus the kind's weenie and scripts.</summary>
    public static HazardArgs ElementArgs(WorldEventHazardElement element, string kind)
    {
        var v = WorldEventHazardElements.For(element);
        var parts = new List<string>
        {
            HazardDefaults.DamageTypeKey + "=" + WorldEventHazards.DamageWord(v.DamageType),
            HazardDefaults.HitVerbKey + "=" + v.HitVerb,
        };

        if (kind == HazardMechanicRegistry.Wisps)
        {
            parts.Add("wisp_wcid=" + U(v.WispWcid));
            parts.Add("script=" + U(v.PillarScript));
            parts.Add("mark_script=" + U(v.MarkerScript));
        }
        else if (kind == HazardMechanicRegistry.Balls)
        {
            parts.Add("ball_wcid=" + U(v.BallWcid));
            parts.Add("marker_script=" + U(v.MarkerScript));
        }

        return HazardArgs.FromTokens(parts);
    }

    /// <summary>The standing origins, in the order given (the site's addPositions order).</summary>
    public static IReadOnlyList<Vector2> StandingOrigins(IEnumerable<DriftHazardOrigin> origins)
        => (origins ?? Enumerable.Empty<DriftHazardOrigin>()).Where(o => o.Standing).Select(o => new Vector2(o.X, o.Y)).ToList();

    /// <summary>"x/y,x/y" in invariant culture, round-tripping each float.</summary>
    public static string FormatOrigins(IEnumerable<Vector2> origins)
        => string.Join(",", origins.Select(o => F(o.X) + "/" + F(o.Y)));

    /// <summary>
    /// <paramref name="count"/> random origin points inside the site's area, from <paramref name="rng"/>: the storm's fallback when no
    /// Warden stands (owner 2026-12-04, keep storming until the boss dies). Each point is placeable, at least HazardDefaults.EdgeInset
    /// from the rect's edge (so WispRules.Validate accepts every one), and the draw is the region's own TrySamplePoint, whose area is a
    /// flat floor (DriftHazardGeometryTests). A point that cannot be drawn (cannot happen on a rect this size) is left out.
    /// </summary>
    public static IReadOnlyList<Vector2> FallbackOrigins(HazardRegion region, int count, Random rng)
    {
        var points = new List<Vector2>(Math.Max(0, count));

        for (var i = 0; i < count; i++)
        {
            if (region.TrySamplePoint(rng, out var p, 32, (float)HazardDefaults.EdgeInset))
                points.Add(p);
        }

        return points;
    }

    /// <summary>
    /// A site's wisps run: <see cref="WispDefaults"/> under the tier file's args under the host-owned keys (n, origins, pct, element).
    /// The storm's strength is CONSTANT (owner 2026-12-04): n = perOrigin x <paramref name="addCount"/> (every add the site spawned, standing or
    /// not; at least the standing count), however many Wardens still stand. With Wardens standing the origins are theirs, and the mechanic deals the
    /// n wisps round-robin over them (wisp i at origin i mod count: WispFormations.SpawnPointsFrom), so one Warden alone raises them all. With none
    /// standing the origins are <paramref name="fallback"/> (<see cref="FallbackOrigins"/>, one random point per wisp), so the storm goes on from
    /// the room. Null only when nothing stands and no fallback point could be drawn.
    /// </summary>
    public static HazardArgs WispArgs(DriftSiteHazardDef h, IReadOnlyList<Vector2> standing, double pct, IReadOnlyList<Vector2> fallback = null, int addCount = 0)
    {
        IReadOnlyList<Vector2> origins;

        if (standing != null && standing.Count > 0)
            origins = standing;
        else if (fallback != null && fallback.Count > 0)
            origins = fallback;
        else
            return null;

        // every add the site has, standing or not; never fewer than the Wardens standing (a caller that omits addCount keeps perOrigin x standing)
        var n = standing != null && standing.Count > 0
            ? h.PerOrigin * Math.Max(addCount, standing.Count)
            : Math.Max(h.PerOrigin * addCount, fallback.Count);

        var owned = HazardArgs.Merge(
            HazardArgs.FromTokens(new[]
            {
                "n=" + n.ToString(CultureInfo.InvariantCulture),
                "origins=" + FormatOrigins(origins),
                HazardDefaults.PctKey + "=" + D(pct),
            }),
            ElementArgs(h.ElementValue, HazardMechanicRegistry.Wisps));

        return HazardArgs.Merge(owned, HazardArgs.Merge(FileArgs(h.Args), HazardArgs.Parse(WispDefaults)));
    }

    /// <summary>
    /// The element of the balls out of one portal: the portal's own hazardElement when it names one, else the finaleHazard block's.
    /// </summary>
    public static WorldEventHazardElement PortalElement(DriftFinaleHazardDef h, string portalHazardElement)
        => portalHazardElement != null && WorldEventHazardElements.TryParse(portalHazardElement, out var e) ? e : h.ElementValue;

    /// <summary>One portal's balls run in the block's own element (see the overload).</summary>
    public static HazardArgs BallArgs(DriftFinaleHazardDef h, Vector2 portalAnchorFrame, double pct)
        => BallArgs(h, portalAnchorFrame, pct, h.ElementValue);

    /// <summary>One portal's balls run: <see cref="BallDefaults"/> under the tier file's args under the host-owned keys (cx/cy = the portal, pct, element).</summary>
    public static HazardArgs BallArgs(DriftFinaleHazardDef h, Vector2 portalAnchorFrame, double pct, WorldEventHazardElement element)
    {
        var owned = HazardArgs.Merge(
            HazardArgs.FromTokens(new[]
            {
                "cx=" + F(portalAnchorFrame.X),
                "cy=" + F(portalAnchorFrame.Y),
                HazardDefaults.PctKey + "=" + D(pct),
            }),
            ElementArgs(element, HazardMechanicRegistry.Balls));

        return HazardArgs.Merge(owned, HazardArgs.Merge(FileArgs(h.Args), HazardArgs.Parse(BallDefaults)));
    }

    private static HazardArgs FileArgs(Dictionary<string, string> args)
        => args == null || args.Count == 0 ? HazardArgs.Empty : HazardArgs.FromTokens(args.Select(kv => kv.Key + "=" + kv.Value));

    // ---- decisions ----------------------------------------------------------------------------------------------------

    /// <summary>
    /// The Curator site's launch: boss standing AND the set engaged (a member was hit since the spawn) AND hazards on AND no run of
    /// this site live AND the interval elapsed. No Warden needs to stand: the storm goes on from random room points until the boss
    /// dies (owner 2026-12-04, which replaces the 2026-12-03 rule "no Warden standing = no wisps").
    /// </summary>
    public static bool SiteShouldLaunch(bool bossStanding, bool engaged, bool hazardsOn, int liveRuns, DateTime now, DateTime nextLaunchAt)
        => bossStanding && engaged && hazardsOn && liveRuns == 0 && now >= nextLaunchAt;

    /// <summary>The Curator site's live runs stop when the boss is down, the set is gone, or hazards are switched off.</summary>
    public static bool SiteShouldStop(bool bossStanding, bool setPresent, bool hazardsOn)
        => !bossStanding || !setPresent || !hazardsOn;

    /// <summary>
    /// The Summoning finale's launch: the run is in its finale AND a finale boss stands AND the knight stands AND hazards are on AND
    /// no run of this defense is live AND the interval elapsed.
    /// </summary>
    public static bool FinaleShouldLaunch(bool inFinale, bool finaleBossStanding, bool knightStanding, bool hazardsOn, int liveRuns, DateTime now, DateTime nextLaunchAt)
        => inFinale && finaleBossStanding && knightStanding && hazardsOn && liveRuns == 0 && now >= nextLaunchAt;

    /// <summary>The finale's live runs stop when the run leaves its finale (won, lost, lingering) or hazards are switched off.</summary>
    public static bool FinaleShouldStop(bool inFinale, bool hazardsOn) => !inFinale || !hazardsOn;

    /// <summary>
    /// The Summoning's finale hazard, once per defense tick (Drift difficulty step 10). Outside the finale nothing launches, the live
    /// runs stop and the clock resets. The first finale tick only starts the clock (the first launch comes one interval later). A
    /// due launch needs a finale boss and the knight standing, hazards on, no run live, and at least one eligible player (in the
    /// arena, at or above the tier gate): without one the launch is skipped (a fan with nobody to aim at would only end at once),
    /// and retried next tick. Pure.
    /// </summary>
    public static DriftFinaleHazardStep FinaleStep(DriftDefensePhase phase, bool finaleBossStanding, bool knightStanding, bool hazardsOn,
        int eligiblePlayers, int liveRuns, DateTime now, DateTime? nextAt, long intervalSeconds)
    {
        var inFinale = phase == DriftDefensePhase.Finale;
        var stop = liveRuns > 0 && FinaleShouldStop(inFinale, hazardsOn);
        var reason = stop ? (inFinale ? "hazards off" : "finale over") : null;

        if (!inFinale)
            return new DriftFinaleHazardStep(stop, reason, false, false, null);

        if (!nextAt.HasValue)
            return new DriftFinaleHazardStep(stop, reason, false, false, now.AddSeconds(intervalSeconds));

        var due = FinaleShouldLaunch(true, finaleBossStanding, knightStanding, hazardsOn, liveRuns, now, nextAt.Value);

        if (due && eligiblePlayers <= 0)
            return new DriftFinaleHazardStep(stop, reason, false, true, nextAt);

        return due
            ? new DriftFinaleHazardStep(stop, reason, true, false, now.AddSeconds(intervalSeconds))
            : new DriftFinaleHazardStep(stop, reason, false, false, nextAt);
    }

    /// <summary>One ball run's args per portal (cx/cy = that portal's centre in the anchor frame, the element PortalElement picks), in portal order.</summary>
    public static IReadOnlyList<HazardArgs> FinaleLaunches(DriftFinaleHazardDef h, IReadOnlyList<(Vector2 Centre, string HazardElement)> portals, double pct)
        => (portals ?? Array.Empty<(Vector2, string)>()).Select(p => BallArgs(h, p.Centre, pct, PortalElement(h, p.HazardElement))).ToList();

    private static string F(float v) => v.ToString("R", CultureInfo.InvariantCulture);

    private static string D(double v) => v.ToString("R", CultureInfo.InvariantCulture);

    private static string U(uint v) => v.ToString(CultureInfo.InvariantCulture);
}
