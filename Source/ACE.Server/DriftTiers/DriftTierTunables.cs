using System;
using System.Collections.Concurrent;

using ACE.Server.Managers;

namespace ACE.Server.DriftTiers;

/// <summary>
/// One Drift Tier's live dial keys (drift_tier_&lt;tierId&gt;_&lt;dial&gt;), built once per tier id by
/// <see cref="DriftTierTunables.KeysFor"/> so no hit or tick builds a key string. It is also the in-memory tag a tier
/// creature carries (Creature.DriftTier): a creature tagged with it deals damage scaled by its tier's damage dial.
/// </summary>
public sealed class DriftTierDialKeys
{
    internal DriftTierDialKeys(string tierId)
    {
        TierId = tierId;

        var prefix = "drift_tier_" + tierId + "_";

        BossHealthMult = prefix + "boss_health_mult";
        DamageMult = prefix + "damage_mult";
        HazardsEnabled = prefix + "hazards_enabled";
        HazardPct = prefix + "hazard_pct";
        HazardIntervalSeconds = prefix + "hazard_interval_seconds";
        KnightHealthMult = prefix + "knight_health_mult";
    }

    /// <summary>The tier id, lower-case (DriftTierStore requires it).</summary>
    public string TierId { get; }

    public string BossHealthMult { get; }
    public string DamageMult { get; }
    public string HazardsEnabled { get; }
    public string HazardPct { get; }
    public string HazardIntervalSeconds { get; }

    /// <summary>Only a tier with a defense block has this row (drift_tier_summoning_knight_health_mult).</summary>
    public string KnightHealthMult { get; }
}

/// <summary>
/// One tier's live dial values, read together (DriftTierTunables.Read): the seam the summoner and the defense take, so a test
/// can hand them fixed values without the config store.
/// </summary>
public sealed record DriftTierDials(double BossHealthMult, double DamageMult, bool HazardsEnabled, double HazardPct, long HazardIntervalSeconds, double KnightHealthMult)
{
    /// <summary>Every dial at its shipped default.</summary>
    public static readonly DriftTierDials Defaults = new DriftTierDials(
        DriftTierTunables.DefaultBossHealthMult, DriftTierTunables.DefaultDamageMult, DriftTierTunables.DefaultHazardsEnabled,
        DriftTierTunables.DefaultHazardPct, DriftTierTunables.DefaultHazardIntervalSeconds, DriftTierTunables.DefaultKnightHealthMult);
}

/// <summary>
/// The ONLY reader of the per-tier Drift difficulty dials (PinnacleTunables style). Every read has an explicit fallback equal
/// to the shipped default: a PropertyManager read that cannot reach the config store (it throws in unit tests with no
/// database) returns the fallback, so a hit or a tick can never fault on a settings read. Every value is sanitized: a
/// non-finite double reads as the default, anything else is clamped to its range.
/// </summary>
public static class DriftTierTunables
{
    public const double DefaultBossHealthMult = 1.0;
    public const double DefaultDamageMult = 1.0;
    public const bool DefaultHazardsEnabled = true;
    public const double DefaultHazardPct = 0.20;
    public const long DefaultHazardIntervalSeconds = 20;
    public const double DefaultKnightHealthMult = 1.0;

    /// <summary>The range of every multiplier dial (boss health, damage, knight health).</summary>
    public const double MinMult = 0.1, MaxMult = 10.0;

    /// <summary>The range of the hazard pct dial (a fraction of the player's max health per hit; 0 = visual only).</summary>
    public const double MinHazardPct = 0.0, MaxHazardPct = 1.0;

    /// <summary>The range of the hazard interval dial, in seconds.</summary>
    public const long MinHazardIntervalSeconds = 5, MaxHazardIntervalSeconds = 600;

    private static readonly ConcurrentDictionary<string, DriftTierDialKeys> Keys = new ConcurrentDictionary<string, DriftTierDialKeys>(StringComparer.Ordinal);

    /// <summary>The key object of <paramref name="tierId"/> (lower-cased), built once and shared. Null for a blank id.</summary>
    public static DriftTierDialKeys KeysFor(string tierId)
    {
        if (string.IsNullOrWhiteSpace(tierId))
            return null;

        return Keys.GetOrAdd(tierId.Trim().ToLowerInvariant(), id => new DriftTierDialKeys(id));
    }

    /// <summary>Every live dial of <paramref name="tierId"/>, sanitized (the defaults for a blank id). Never throws.</summary>
    public static DriftTierDials Read(string tierId)
    {
        var k = KeysFor(tierId);

        if (k == null)
            return DriftTierDials.Defaults;

        return new DriftTierDials(BossHealthMult(k), DamageMult(k), HazardsEnabled(k), HazardPct(k), HazardIntervalSeconds(k), KnightHealthMult(k));
    }

    /// <summary>The boss health multiplier (0.1..10). Read when a boss spawns; a standing boss is never rescaled.</summary>
    public static double BossHealthMult(DriftTierDialKeys keys)
        => keys == null ? DefaultBossHealthMult : SanitizeMult(ReadDouble(keys.BossHealthMult, DefaultBossHealthMult), DefaultBossHealthMult);

    /// <summary>The multiplier on damage a tier creature deals to players (0.1..10). Read on every hit.</summary>
    public static double DamageMult(DriftTierDialKeys keys)
        => keys == null ? DefaultDamageMult : SanitizeMult(ReadDouble(keys.DamageMult, DefaultDamageMult), DefaultDamageMult);

    /// <summary>Hazards on or off. Read every tick; off stops the tier's live hazard runs.</summary>
    public static bool HazardsEnabled(DriftTierDialKeys keys)
        => keys == null ? DefaultHazardsEnabled : ReadBool(keys.HazardsEnabled, DefaultHazardsEnabled);

    /// <summary>The fraction of max health one hazard hit takes (0..1; 0 = visual only). Read at each launch.</summary>
    public static double HazardPct(DriftTierDialKeys keys)
        => keys == null ? DefaultHazardPct : SanitizeHazardPct(ReadDouble(keys.HazardPct, DefaultHazardPct));

    /// <summary>Seconds between hazard launches (5..600). Read at each launch.</summary>
    public static long HazardIntervalSeconds(DriftTierDialKeys keys)
        => keys == null ? DefaultHazardIntervalSeconds : SanitizeHazardInterval(ReadLong(keys.HazardIntervalSeconds, DefaultHazardIntervalSeconds));

    /// <summary>The defended knight's health multiplier (0.1..10): multiplies both of the defense's knight seconds. Read at defense Start.</summary>
    public static double KnightHealthMult(DriftTierDialKeys keys)
        => keys == null ? DefaultKnightHealthMult : SanitizeMult(ReadDouble(keys.KnightHealthMult, DefaultKnightHealthMult), DefaultKnightHealthMult);

    /// <summary>
    /// The /drifttier status line of a tier's dials: "dials: boss health x1, damage x1, hazards on (pct 0.2, every 20 s)", plus the
    /// knight's health dial for a tier with a defense. Pure.
    /// </summary>
    public static string Describe(DriftTierDials d, bool hasDefense)
    {
        static string N(double v) => v.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);

        var line = $"dials: boss health x{N(d.BossHealthMult)}, damage x{N(d.DamageMult)}, hazards {(d.HazardsEnabled ? "on" : "OFF")} (pct {N(d.HazardPct)}, every {d.HazardIntervalSeconds} s)";

        return hasDefense ? line + $", knight health x{N(d.KnightHealthMult)}" : line;
    }

    /// <summary>Pure: a non-finite value reads as <paramref name="fallback"/>; anything else is clamped to [0.1, 10].</summary>
    internal static double SanitizeMult(double value, double fallback)
        => double.IsFinite(value) ? Math.Clamp(value, MinMult, MaxMult) : fallback;

    /// <summary>Pure: a non-finite value reads as the default; anything else is clamped to [0, 1].</summary>
    internal static double SanitizeHazardPct(double value)
        => double.IsFinite(value) ? Math.Clamp(value, MinHazardPct, MaxHazardPct) : DefaultHazardPct;

    /// <summary>Pure: clamped to [5, 600].</summary>
    internal static long SanitizeHazardInterval(long value)
        => Math.Clamp(value, MinHazardIntervalSeconds, MaxHazardIntervalSeconds);

    /// <summary>
    /// Pure: <paramref name="baseHealth"/> x <paramref name="mult"/>, rounded, clamped to 1..<see cref="DriftTierStore.MaxBossMaxHealth"/>.
    /// A non-finite or non-positive multiplier reads as 1.
    /// </summary>
    public static int ScaleHealth(double baseHealth, double mult)
    {
        if (!double.IsFinite(mult) || mult <= 0.0)
            mult = 1.0;

        if (!double.IsFinite(baseHealth))
            return 1;

        var scaled = Math.Round(baseHealth * mult, MidpointRounding.AwayFromZero);

        return (int)Math.Clamp(scaled, 1.0, DriftTierStore.MaxBossMaxHealth);
    }

    private static double ReadDouble(string key, double fallback)
    {
        try { return PropertyManager.GetDouble(key, fallback).Item; }
        catch (Exception) { return fallback; }
    }

    private static bool ReadBool(string key, bool fallback)
    {
        try { return PropertyManager.GetBool(key, fallback).Item; }
        catch (Exception) { return fallback; }
    }

    private static long ReadLong(string key, long fallback)
    {
        try { return PropertyManager.GetLong(key, fallback).Item; }
        catch (Exception) { return fallback; }
    }
}
