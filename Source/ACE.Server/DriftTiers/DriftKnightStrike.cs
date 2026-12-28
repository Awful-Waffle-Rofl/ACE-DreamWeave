using System;
using System.Collections.Generic;

namespace ACE.Server.DriftTiers;

/// <summary>
/// One creature the knight might strike: a creature of the running defense, measured where it stands. <see cref="Handle"/> is the
/// creature (opaque here). <see cref="RunMember"/> is true only for a creature this run placed; the live builder takes candidates
/// from the session's own creature list alone, and the rule refuses any other as a second guard. Indoors (a dungeon cell's local
/// frame) the coordinates are NaN, so the candidate fails every distance.
/// </summary>
public readonly record struct DriftStrikeCandidate(object Handle, uint Instance, double GlobalX, double GlobalY, double GlobalZ, bool Standing, DriftSpawnKind Kind, bool RunMember);

/// <summary>
/// The knight's strikes (defense.knightStrike, owner ruling 2026-12-03 "Holds post, strikes"): when one is due, which creature he
/// hits, and for how much. Pure: the runner's tick decides with these under its session gate and applies the hit on the target's
/// own landblock queue.
/// </summary>
public static class DriftKnightStrike
{
    /// <summary>
    /// True when a strike is due at <paramref name="now"/>: the tier has a knightStrike block, the run is not in the win's claim window
    /// (<paramref name="lingering"/>), the knight stands, and <paramref name="nextStrikeAt"/> (null = never struck) has passed.
    /// </summary>
    public static bool Due(DriftKnightStrikeDef def, bool lingering, bool knightStanding, DateTime now, DateTime? nextStrikeAt)
        => def != null && !lingering && knightStanding && (!nextStrikeAt.HasValue || now >= nextStrikeAt.Value);

    /// <summary>
    /// The nearest candidate that is a member of this run, standing, in the knight's landblock <paramref name="instance"/>, and within
    /// <paramref name="range"/> metres of the knight in 3D. Ties keep the first. Null when none qualifies (no strike). Never a player,
    /// a retail creature or another run's creature: only this run's own creatures are candidates.
    /// </summary>
    public static DriftStrikeCandidate? SelectTarget(IEnumerable<DriftStrikeCandidate> candidates, uint instance, double knightX, double knightY, double knightZ, double range)
    {
        if (candidates == null || !(range > 0))
            return null;

        var r2 = range * range;
        DriftStrikeCandidate? best = null;
        var bestD2 = double.MaxValue;

        foreach (var c in candidates)
        {
            if (!c.RunMember || !c.Standing || c.Handle == null || c.Instance != instance)
                continue;

            var dx = c.GlobalX - knightX;
            var dy = c.GlobalY - knightY;
            var dz = c.GlobalZ - knightZ;
            var d2 = dx * dx + dy * dy + dz * dz;

            // NaN (indoors) fails both comparisons.
            if (d2 <= r2 && d2 < bestD2)
            {
                best = c;
                bestD2 = d2;
            }
        }

        return best;
    }

    /// <summary>The share of max health a strike on <paramref name="kind"/> deals: bossDamageFraction on a finale boss, else damageFraction.</summary>
    public static double FractionFor(DriftKnightStrikeDef def, DriftSpawnKind kind)
        => kind == DriftSpawnKind.Boss ? def.BossDamageFraction : def.DamageFraction;

    /// <summary>
    /// The damage one strike deals: the fraction of <paramref name="maxHealth"/>, rounded half away from zero, at least 1 (a strike
    /// always lands something). 0 when there is no def or no health to measure.
    /// </summary>
    public static uint DamageFor(DriftKnightStrikeDef def, DriftSpawnKind kind, uint maxHealth)
    {
        if (def == null || maxHealth == 0)
            return 0;

        var raw = Math.Round(maxHealth * FractionFor(def, kind), MidpointRounding.AwayFromZero);

        return (uint)Math.Clamp(raw, 1.0, maxHealth);
    }
}
