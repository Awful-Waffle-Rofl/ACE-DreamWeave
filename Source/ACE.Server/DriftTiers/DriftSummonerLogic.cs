using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;

using ACE.Server.Pinnacles;

namespace ACE.Server.DriftTiers;

/// <summary>The tier and site a Drift Summoner stands at (<see cref="DriftSummonerLogic.ResolveSite"/>).</summary>
public sealed class DriftSummonerSiteMatch
{
    public DriftSummonerSiteMatch(DriftTierDef tier, DriftTierSummonerSiteDef site, double distance)
    {
        Tier = tier;
        Site = site;
        Distance = distance;
    }

    public DriftTierDef Tier { get; }
    public DriftTierSummonerSiteDef Site { get; }
    public double Distance { get; }

    public string Key => DriftSummonerLogic.SiteKey(Tier.Id, Site.SiteId);
}

public enum DriftSummonDecision
{
    /// <summary>No tier lists a site within range of this summoner.</summary>
    NoSite,

    /// <summary>drift_tiers_enabled is off, or the site's tier is a draft.</summary>
    Disabled,

    /// <summary>A set from this site is alive (or is being spawned).</summary>
    Busy,

    /// <summary>The site's last set is gone, but its re-arm time has not passed.</summary>
    Cooldown,

    Summon,

    /// <summary>The site has a pedestal window and it is not Open: nothing answers (the reply is the site's disabled line).</summary>
    Dormant,
}

/// <summary>One creature of a summoned set.</summary>
public sealed class DriftSummonSpawn
{
    public DriftSummonSpawn(uint wcid, int level, PinnacleTier tier, bool isBoss, Vector2 offset)
        : this(wcid, level, tier, isBoss, offset, null, null)
    {
    }

    public DriftSummonSpawn(uint wcid, int level, PinnacleTier tier, bool isBoss, Vector2 offset, int? displayLevel = null, ThreadDungeons.Defs.DungeonSpawnPointDef fixedPosition = null, int? maxHealth = null, double healthMultiplier = 1.0)
    {
        MaxHealth = maxHealth;
        HealthMultiplier = healthMultiplier;
        Wcid = wcid;
        Level = level;
        Tier = tier;
        IsBoss = isBoss;
        Offset = offset;
        DisplayLevel = displayLevel ?? level;
        FixedPosition = fixedPosition;
    }

    /// <summary>The Level the creature shows after scaling (defaults to <see cref="Level"/>); stats still scale at <see cref="Level"/>.</summary>
    public int DisplayLevel { get; }

    /// <summary>
    /// The max health set exactly after the scaling (the site's bossMaxHealth, on the boss only); null = the scaled health.
    /// </summary>
    public int? MaxHealth { get; }

    /// <summary>
    /// The tier's boss health dial (drift_tier_&lt;tier&gt;_boss_health_mult) read when the set was planned, on the boss only (1 on
    /// every add): the max health is (<see cref="MaxHealth"/> ?? the scaled max) x this, clamped to 1..DriftTierStore.MaxBossMaxHealth.
    /// </summary>
    public double HealthMultiplier { get; }

    /// <summary>A fixed point for this creature (null = <see cref="Offset"/> from the site position, the ring).</summary>
    public ThreadDungeons.Defs.DungeonSpawnPointDef FixedPosition { get; }

    public uint Wcid { get; }
    public int Level { get; }
    public PinnacleTier Tier { get; }
    public bool IsBoss { get; }

    /// <summary>Metres from the site position (x east, y north), in the site's cell.</summary>
    public Vector2 Offset { get; }
}

/// <summary>Everything the live spawn applies to a site's set, built from the tier JSON alone (<see cref="DriftSummonerLogic.BuildPlan"/>).</summary>
public sealed class DriftSummonPlan
{
    public IReadOnlyList<DriftSummonSpawn> Spawns { get; init; }

    /// <summary>The tier the set belongs to: every spawn is tagged with its dial keys (Creature.DriftTier) before EnterWorld.</summary>
    public string TierId { get; init; }

    public int MinPlayerTargetLevel { get; init; }
    public double TetherRadius { get; init; }
    public double HomeRadius { get; init; }

    /// <summary>The TimeToRot stamped on every spawn: the site's ttlSeconds.</summary>
    public double TimeToRot { get; init; }

    public int RearmSeconds { get; init; }

    /// <summary>The whole set despawns after this long with no member damaged while the boss lives (0 = off).</summary>
    public int IdleDespawnSeconds { get; init; }

    /// <summary>The adds still standing this long after the boss dies are despawned.</summary>
    public int AddsLingerSeconds { get; init; }

    /// <summary>Always true: the set is never written to the shard.</summary>
    public bool IsTransientSpawn { get; init; }

    /// <summary>The site's hazard block (summonerSites[].hazard), or null: the summoner's hazard pass launches it while the boss fights.</summary>
    public DriftSiteHazardDef Hazard { get; init; }

    /// <summary>The site's waves (summonerSites[].reinforcements), or null: a wave is every non-boss entry of <see cref="Spawns"/>.</summary>
    public DriftSiteReinforcementsDef Reinforcements { get; init; }

    /// <summary>The site's landblock (position cell &gt;&gt; 16): the hazard area is on it.</summary>
    public ushort SiteLandblock { get; init; }
}

/// <summary>
/// The Drift Summoner's pure rules: which site a summoner stands at, what a use does, and the spawn plan. No world access, so
/// every rule is testable; <see cref="DriftSummoner"/> is the live half and calls these, never a copy of them.
/// </summary>
public static class DriftSummonerLogic
{
    /// <summary>A summoner further than this from every site in its landblock serves none.</summary>
    public const double SiteRadiusMetres = 15.0;

    /// <summary>Adds stand on a ring this far from the boss, evenly spaced, so the set does not spawn stacked.</summary>
    public const float AddRingMetres = 2.5f;

    public static string SiteKey(string tierId, string siteId) => $"{tierId}/{siteId}";

    /// <summary>
    /// The nearest site, within <paramref name="radius"/> metres of the summoner, whose cell is in the summoner's landblock
    /// (cell &gt;&gt; 16). Drafts and disabled tiers are matched too, so the use can say the tier is disabled. Positions in one
    /// landblock share its local frame, so the distance is the plain 3D distance. Ties keep the first (tiers by id, sites in
    /// file order). Null when none qualifies. Pure.
    /// </summary>
    public static DriftSummonerSiteMatch ResolveSite(IEnumerable<DriftTierDef> tiers, uint summonerCell, Vector3 summonerPos, double radius = SiteRadiusMetres)
    {
        DriftSummonerSiteMatch best = null;

        if (tiers == null)
            return null;

        var landblock = summonerCell >> 16;

        foreach (var tier in tiers)
        {
            if (tier?.SummonerSites == null)
                continue;

            foreach (var site in tier.SummonerSites)
            {
                var p = site?.Position;

                if (p == null || p.Cell >> 16 != landblock)
                    continue;

                var distance = Vector3.Distance(summonerPos, new Vector3(p.X, p.Y, p.Z));

                if (!(distance <= radius))
                    continue;

                if (best == null || distance < best.Distance)
                    best = new DriftSummonerSiteMatch(tier, site, distance);
            }
        }

        return best;
    }

    /// <summary>
    /// What one use does, in order: no site; disabled (master switch off, or a draft tier); busy (a set alive or being
    /// spawned); dormant (the site has a pedestal window and it is not Open; <paramref name="windowOpen"/> defaults to true, so
    /// a site without a window never reads dormant); cooldown (until <paramref name="rearmAt"/>, <paramref name="remaining"/>
    /// set); else summon. Pure.
    /// </summary>
    public static DriftSummonDecision Decide(bool siteFound, bool masterSwitch, bool tierEnabled, bool setAlive, DateTime? rearmAt, DateTime now, out TimeSpan remaining, bool windowOpen = true)
    {
        remaining = TimeSpan.Zero;

        if (!siteFound)
            return DriftSummonDecision.NoSite;

        if (!masterSwitch || !tierEnabled)
            return DriftSummonDecision.Disabled;

        if (setAlive)
            return DriftSummonDecision.Busy;

        if (!windowOpen)
            return DriftSummonDecision.Dormant;

        if (rearmAt.HasValue && now < rearmAt.Value)
        {
            remaining = rearmAt.Value - now;
            return DriftSummonDecision.Cooldown;
        }

        return DriftSummonDecision.Summon;
    }

    /// <summary>
    /// The set one site summons: the boss (bossWcid at bossLevel as <see cref="PinnacleTier.Boss"/>, at the site position, with
    /// the site's bossMaxHealth when it has one) and
    /// exactly addCount adds (addWcid at addLevel as <see cref="PinnacleTier.Elite"/>, on a ring around it). The gate level,
    /// tether, TTL and re-arm come from the JSON and nothing else. <paramref name="bossHealthMultiplier"/> (the live boss health
    /// dial, DriftSummoner.PlanFor reads it) goes on the boss alone. Pure.
    /// </summary>
    public static DriftSummonPlan BuildPlan(DriftTierDef tier, DriftTierSummonerSiteDef site, double bossHealthMultiplier = 1.0)
    {
        if (tier == null)
            throw new ArgumentNullException(nameof(tier));

        if (site == null)
            throw new ArgumentNullException(nameof(site));

        var spawns = new List<DriftSummonSpawn>
        {
            new DriftSummonSpawn(site.BossWcid, site.BossLevel, PinnacleTier.Boss, true, Vector2.Zero, displayLevel: site.BossDisplayLevel ?? site.BossLevel, maxHealth: site.BossMaxHealth, healthMultiplier: bossHealthMultiplier),
        };

        var addCount = Math.Max(0, site.AddCount);

        for (var i = 0; i < addCount; i++)
        {
            if (site.AddPositions != null)
            {
                spawns.Add(new DriftSummonSpawn(site.AddWcidAt(i), site.AddLevel, PinnacleTier.Elite, false, Vector2.Zero, fixedPosition: site.AddPositions[i]));
                continue;
            }

            var angle = 2.0 * Math.PI * i / addCount;
            var offset = new Vector2((float)(AddRingMetres * Math.Cos(angle)), (float)(AddRingMetres * Math.Sin(angle)));

            spawns.Add(new DriftSummonSpawn(site.AddWcidAt(i), site.AddLevel, PinnacleTier.Elite, false, offset));
        }

        return new DriftSummonPlan
        {
            Spawns = spawns,
            TierId = tier.Id,
            MinPlayerTargetLevel = tier.MinPlayerTargetLevel,
            TetherRadius = site.TetherRadius,
            HomeRadius = site.TetherRadius * 2.0,
            TimeToRot = site.TtlSeconds,
            RearmSeconds = Math.Max(0, site.RearmSeconds),
            IdleDespawnSeconds = Math.Max(0, site.IdleDespawnSeconds),
            AddsLingerSeconds = Math.Max(0, site.AddsLingerSeconds),
            IsTransientSpawn = true,
            Hazard = site.Hazard,
            Reinforcements = site.Reinforcements,
            SiteLandblock = (ushort)((site.Position?.Cell ?? 0) >> 16),
        };
    }

    /// <summary>
    /// How many wave thresholds a boss at <paramref name="bossHealthFraction"/> has reached (at or below counts). A null list or
    /// a NaN fraction reaches none. Pure.
    /// </summary>
    public static int WavesCrossed(IReadOnlyList<double> atBossHealth, double bossHealthFraction)
    {
        if (atBossHealth == null)
            return 0;

        var crossed = 0;

        foreach (var threshold in atBossHealth)
            if (bossHealthFraction <= threshold)
                crossed++;

        return crossed;
    }

    /// <summary>
    /// One wave's spawns: the first (<paramref name="maxStanding"/> - <paramref name="standing"/>) of <paramref name="adds"/>, in
    /// list order; empty when the room is full. Pure.
    /// </summary>
    public static IReadOnlyList<DriftSummonSpawn> WaveSpawns(IReadOnlyList<DriftSummonSpawn> adds, int standing, int maxStanding)
    {
        var free = Math.Min(maxStanding - standing, adds?.Count ?? 0);
        var wave = new List<DriftSummonSpawn>(Math.Max(0, free));

        for (var i = 0; i < free; i++)
            wave.Add(adds[i]);

        return wave;
    }

    /// <summary>"4m 05s" / "45s": the {time} token. Rounded up, so a player is never told 0s while still refused.</summary>
    public static string FormatRemaining(TimeSpan remaining)
    {
        var seconds = (int)Math.Ceiling(Math.Max(0.0, remaining.TotalSeconds));

        if (seconds < 60)
            return seconds.ToString(CultureInfo.InvariantCulture) + "s";

        return $"{(seconds / 60).ToString(CultureInfo.InvariantCulture)}m {(seconds % 60).ToString("00", CultureInfo.InvariantCulture)}s";
    }

    /// <summary>The reply text for a decision, tokens filled. Null for <see cref="DriftSummonDecision.NoSite"/> (the caller's own line).</summary>
    public static string ReplyFor(DriftSummonDecision decision, DriftTierSummonerSiteDef site, string playerName, TimeSpan remaining)
    {
        switch (decision)
        {
            case DriftSummonDecision.Disabled: return DriftSummonerTextsDef.DisabledOf(site);
            case DriftSummonDecision.Dormant: return DriftSummonerTextsDef.DisabledOf(site);
            case DriftSummonDecision.Busy: return DriftSummonerTextsDef.BusyOf(site);
            case DriftSummonDecision.Cooldown: return DriftSummonerTextsDef.CooldownOf(site).Replace("{time}", FormatRemaining(remaining));
            case DriftSummonDecision.Summon: return DriftSummonerTextsDef.SummonedOf(site).Replace("{player}", playerName ?? "");
            default: return null;
        }
    }
}
