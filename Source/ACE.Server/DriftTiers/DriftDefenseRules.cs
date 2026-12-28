using System;
using System.Collections.Generic;
using System.Linq;

namespace ACE.Server.DriftTiers;

/// <summary>What a planned defense creature is.</summary>
public enum DriftSpawnKind
{
    Trash,
    Escort,
    Boss,
}

/// <summary>One planned creature: the portal it comes through, what it is, its fixed level, and whether it goes for the knight.</summary>
public readonly record struct DriftPlannedSpawn(int Portal, uint Wcid, int Level, bool Seeker, DriftSpawnKind Kind);

/// <summary>A whole run, planned at Start from one seed: every wave's creatures, then the finale's. Immutable.</summary>
public sealed class DriftDefensePlan
{
    public IReadOnlyList<IReadOnlyList<DriftPlannedSpawn>> Waves { get; init; } = Array.Empty<IReadOnlyList<DriftPlannedSpawn>>();
    public IReadOnlyList<DriftPlannedSpawn> Finale { get; init; } = Array.Empty<DriftPlannedSpawn>();

    /// <summary>Every distinct level the plan uses, ascending (the runner warms the scaling memo for these).</summary>
    public IReadOnlyList<int> Levels => Waves.SelectMany(w => w).Concat(Finale).Select(s => s.Level).Distinct().OrderBy(l => l).ToList();
}

/// <summary>What the director tells the runner to do this tick.</summary>
public enum DriftDefenseStepKind
{
    None,
    SpawnWave,
    SpawnFinale,

    /// <summary>Every finale boss fell with the knight standing: announce, stamp, clear the field. The knight lingers; NO End yet.</summary>
    Win,

    /// <summary>The claim window is over (or the knight is gone): destroy the knight, then End(Success).</summary>
    EndSuccess,

    LoseKnight,
    LoseTimeout,

    /// <summary>The knight was removed without dying (an admin delete, a landblock reset), or the finale could place no boss: abort (refund).</summary>
    Abort,
}

public readonly record struct DriftDefenseStep(DriftDefenseStepKind Kind, int Wave = -1, string Why = null);

/// <summary>What the runner sees this tick. Elapsed is seconds since the defense started.</summary>
public readonly record struct DriftDefenseObservation(
    double Elapsed,
    bool KnightStanding,
    bool KnightRemoved,
    int PendingSpawns,
    int TrashStanding,
    bool FinaleResolved,
    int FinaleBossesPlaced,
    int FinaleBossesStanding);

public enum DriftDefensePhase
{
    NotStarted,
    Waves,
    Finale,

    /// <summary>Won: the field is cleared and the knight stands for the claim window. The tier stays Active (the retail lock held).</summary>
    Lingering,

    Over,
}

/// <summary>
/// The wave director: the defense's whole outcome table as a small state machine over <see cref="DriftDefenseObservation"/>.
/// Pure (no clock, no world): the runner feeds it one observation per tick and acts on the step it returns. Not thread-safe;
/// the runner calls it under its session lock.
///
/// Order each tick: once Over, nothing. While Lingering, the claim window ending (lingerSeconds after the win) or the knight
/// gone gives EndSuccess, and nothing else happens. Otherwise: the knight removed without dying aborts; the knight down loses;
/// in the finale, every placed boss down with the knight standing wins (Lingering; a finale whose spawns all ran and placed no
/// boss aborts); the timeout loses; then the first tick spawns wave 1 (the finale when there are no waves), and during the
/// waves the next wave comes once intervalSeconds have passed since the current one began, or, with onCleared, once no planned
/// spawn is pending, no wave creature is standing AND minWaveSeconds have passed. After the last wave the finale comes the
/// same way.
/// </summary>
public sealed class DriftDefenseDirector
{
    private readonly int waveCount;
    private readonly double intervalSeconds;
    private readonly bool onCleared;
    private readonly double minWaveSeconds;
    private readonly double timeoutSeconds;
    private readonly double lingerSeconds;
    private readonly int plannedFinaleBosses;

    /// <param name="plannedFinaleBosses">How many bosses the finale plan holds. A finale that resolves with fewer placed aborts (the
    /// tomes are refunded) rather than being winnable short-handed. 0: at least one.</param>
    public DriftDefenseDirector(int waveCount, double intervalSeconds, bool onCleared, double timeoutSeconds, double minWaveSeconds = 0, double lingerSeconds = 0, int plannedFinaleBosses = 0)
    {
        this.plannedFinaleBosses = Math.Max(1, plannedFinaleBosses);
        this.waveCount = Math.Max(0, waveCount);
        this.intervalSeconds = intervalSeconds;
        this.onCleared = onCleared;
        this.minWaveSeconds = minWaveSeconds;
        this.timeoutSeconds = timeoutSeconds;
        this.lingerSeconds = lingerSeconds;
    }

    /// <summary>The def's director. <paramref name="plannedFinaleBosses"/>: the finale plan's boss count (null: one per portal, as PlanFinale draws).</summary>
    public static DriftDefenseDirector For(DriftDefenseDef def, int? plannedFinaleBosses = null)
        => new DriftDefenseDirector(def.Waves.Count, def.WaveAdvance.IntervalSeconds, def.WaveAdvance.OnCleared, def.TimeoutSeconds,
            def.WaveAdvance.MinWaveSeconds, def.KnightLingerSeconds, plannedFinaleBosses ?? def.Portals?.Count ?? 0);

    /// <summary>The finale boss count this director requires placed before the finale can be won.</summary>
    public int PlannedFinaleBosses => plannedFinaleBosses;

    public DriftDefensePhase Phase { get; private set; } = DriftDefensePhase.NotStarted;

    /// <summary>The wave in progress, 0-based (-1 before the first).</summary>
    public int WaveIndex { get; private set; } = -1;

    /// <summary>Elapsed seconds at which the current wave, the finale or the claim window began.</summary>
    public double PhaseStartedAt { get; private set; }

    public DriftDefenseStep Step(DriftDefenseObservation o)
    {
        if (Phase == DriftDefensePhase.Over)
            return new DriftDefenseStep(DriftDefenseStepKind.None);

        if (Phase == DriftDefensePhase.Lingering)
        {
            if (!o.KnightStanding || o.KnightRemoved)
                return Over(DriftDefenseStepKind.EndSuccess, "the knight left before the claim window ended");

            if (o.Elapsed - PhaseStartedAt >= lingerSeconds)
                return Over(DriftDefenseStepKind.EndSuccess, "the claim window ended");

            return new DriftDefenseStep(DriftDefenseStepKind.None);
        }

        if (o.KnightRemoved)
            return Over(DriftDefenseStepKind.Abort, "the knight was removed without dying");

        if (!o.KnightStanding)
            return Over(DriftDefenseStepKind.LoseKnight, "the knight fell");

        if (Phase == DriftDefensePhase.Finale && o.FinaleResolved)
        {
            if (o.FinaleBossesPlaced < plannedFinaleBosses)
                return Over(DriftDefenseStepKind.Abort, $"the finale placed only {Math.Max(0, o.FinaleBossesPlaced)} of {plannedFinaleBosses} boss(es)");

            if (o.FinaleBossesStanding <= 0)
            {
                Phase = DriftDefensePhase.Lingering;
                PhaseStartedAt = o.Elapsed;
                return new DriftDefenseStep(DriftDefenseStepKind.Win, WaveIndex, "every finale boss fell with the knight standing");
            }
        }

        if (o.Elapsed >= timeoutSeconds)
            return Over(DriftDefenseStepKind.LoseTimeout, "the defense timed out");

        if (Phase == DriftDefensePhase.NotStarted)
            return Advance(o.Elapsed);

        if (Phase == DriftDefensePhase.Waves)
        {
            var inWave = o.Elapsed - PhaseStartedAt;
            var cleared = onCleared && o.PendingSpawns <= 0 && o.TrashStanding <= 0 && inWave >= minWaveSeconds;

            if (cleared || inWave >= intervalSeconds)
                return Advance(o.Elapsed);
        }

        return new DriftDefenseStep(DriftDefenseStepKind.None);
    }

    private DriftDefenseStep Advance(double elapsed)
    {
        PhaseStartedAt = elapsed;

        if (WaveIndex + 1 < waveCount)
        {
            WaveIndex++;
            Phase = DriftDefensePhase.Waves;
            return new DriftDefenseStep(DriftDefenseStepKind.SpawnWave, WaveIndex);
        }

        Phase = DriftDefensePhase.Finale;
        return new DriftDefenseStep(DriftDefenseStepKind.SpawnFinale);
    }

    private DriftDefenseStep Over(DriftDefenseStepKind kind, string why)
    {
        Phase = DriftDefensePhase.Over;
        return new DriftDefenseStep(kind, WaveIndex, why);
    }
}

/// <summary>One online player as the presence rule sees it (level carried only to prove it is never read).</summary>
public readonly record struct DriftPresenceCandidate(uint Guid, uint Instance, double GlobalX, double GlobalY, double GlobalZ, int Level);

/// <summary>A portal's resolved ground spot, in global metres, and how it got there.</summary>
public readonly record struct DriftPortalSpot(double GlobalX, double GlobalY, double Distance, bool Walkable);

/// <summary>The knight's scaled Hold seconds and the unscaled player heal cap for one defense run (DriftDefenseRules.KnightTuning).</summary>
public readonly record struct DriftKnightTuning(double UndefendedSeconds, double MinDeathSeconds, double PlayerHealCap);

/// <summary>The defense's pure rules: planning, portal placement, reward eligibility, text. Never touches the world.</summary>
public static class DriftDefenseRules
{
    /// <summary>
    /// The knight's durability numbers for one run: the defense block's knightUndefendedSeconds and knightMinDeathSeconds, BOTH
    /// times <paramref name="knightHealthMult"/> (the tier's knight health dial, drift_tier_&lt;tier&gt;_knight_health_mult: 2.0 = he
    /// lasts twice as long against one seeker and against all of them), with the player heal cap unchanged. A non-finite or
    /// non-positive multiplier reads as 1. The runner turns these into the Hold tuning (ThreadDefenseHoldView.BuildTuning), so
    /// this file names no World Events type. Pure.
    /// </summary>
    public static DriftKnightTuning KnightTuning(DriftDefenseDef def, double knightHealthMult)
    {
        if (!double.IsFinite(knightHealthMult) || knightHealthMult <= 0.0)
            knightHealthMult = 1.0;

        return new DriftKnightTuning(
            def.KnightUndefendedSeconds * knightHealthMult, def.KnightMinDeathSeconds * knightHealthMult, def.KnightPlayerHealCap);
    }

    /// <summary>Every creature wcid the defense can spawn: every wave pool, the escort pool and the bosses. Distinct, in order.</summary>
    public static IReadOnlyList<uint> CreatureWcids(DriftDefenseDef def)
    {
        var all = new List<uint>();

        foreach (var w in def?.Waves ?? new List<DriftDefenseWaveDef>())
            all.AddRange(w?.WcidPool ?? new List<uint>());

        if (def?.Finale != null)
        {
            all.AddRange(def.Finale.EscortWcidPool ?? new List<uint>());
            all.AddRange(def.Finale.BossWcids ?? new List<uint>());
        }

        return all.Distinct().ToList();
    }

    /// <summary>
    /// Review item 1: a defense creature that cannot move (AiImmobile, as the retail Summoning tendrils and eyestalks are) never
    /// leaves its portal, so no seeker ever reaches the knight. Null when every creature wcid is mobile and exists; otherwise the
    /// refusal naming each immobile or missing wcid. <paramref name="isImmobile"/> returns null for a wcid with no weenie.
    /// </summary>
    public static string ImmobileRefusal(DriftDefenseDef def, Func<uint, bool?> isImmobile)
    {
        var immobile = new List<uint>();
        var missing = new List<uint>();

        foreach (var wcid in CreatureWcids(def))
        {
            var v = isImmobile(wcid);

            if (v == null)
                missing.Add(wcid);
            else if (v.Value)
                immobile.Add(wcid);
        }

        if (immobile.Count == 0 && missing.Count == 0)
            return null;

        var parts = new List<string>();

        if (immobile.Count > 0)
            parts.Add($"AiImmobile creature wcid(s) {string.Join(", ", immobile)} can never reach the knight");

        if (missing.Count > 0)
            parts.Add($"creature wcid(s) {string.Join(", ", missing)} have no world weenie");

        return string.Join("; ", parts);
    }

    /// <summary>
    /// Runs <paramref name="body"/>; when it throws, runs <paramref name="release"/> (then <paramref name="report"/>) and rethrows.
    /// Start uses it between the landblock hold and the session's registration (review item 3), so a throw never leaks the hold.
    /// A release that itself throws is swallowed: the original exception is the one that matters.
    /// </summary>
    public static T ReleasingOnThrow<T>(Func<T> body, Action release, Action<Exception> report = null)
    {
        try
        {
            return body();
        }
        catch (Exception ex)
        {
            try
            {
                release();
            }
            catch
            {
                // the original exception is the one reported
            }

            report?.Invoke(ex);
            throw;
        }
    }

    /// <summary>Metres between two candidate distances in the portal search.</summary>
    public const double PortalSearchStep = 2.0;

    /// <summary>Metres a portal spot must be clear of any dat obstacle (tree, rock, building) for creatures to come through it.</summary>
    public const double PortalClearance = 3.0;

    /// <summary>Global metres per landblock edge.</summary>
    public const double BlockLength = 192.0;

    /// <summary>How many of <paramref name="count"/> go for the knight: count x share rounded half away from zero, in [0, count]. Pure.</summary>
    public static int SeekerCount(int count, double share)
    {
        if (count <= 0 || !double.IsFinite(share) || share <= 0)
            return 0;

        return Math.Clamp((int)Math.Round(count * share, MidpointRounding.AwayFromZero), 0, count);
    }

    /// <summary>
    /// One wave: for each portal in order, perPortal creatures, each a uniform draw from the pool and a uniform level in
    /// [levelMin, levelMax] (wcid first, then level, per creature); the first SeekerCount of each portal go for the knight.
    /// Pure over <paramref name="rng"/>.
    /// </summary>
    public static List<DriftPlannedSpawn> PlanWave(DriftDefenseWaveDef wave, int portalCount, Random rng)
    {
        var result = new List<DriftPlannedSpawn>();

        if (wave == null || rng == null || portalCount <= 0 || wave.WcidPool == null || wave.WcidPool.Count == 0)
            return result;

        var seekers = SeekerCount(wave.PerPortal, wave.SeekerShare);

        for (var p = 0; p < portalCount; p++)
        {
            for (var k = 0; k < wave.PerPortal; k++)
            {
                var wcid = wave.WcidPool[rng.Next(wave.WcidPool.Count)];
                var level = rng.Next(wave.LevelMin, wave.LevelMax + 1);
                result.Add(new DriftPlannedSpawn(p, wcid, level, k < seekers, DriftSpawnKind.Trash));
            }
        }

        return result;
    }

    /// <summary>
    /// The finale: for each portal, its boss (bossWcids[p mod count], bossLevel, never a seeker) and then escortPerPortal
    /// escorts drawn from the escort pool at escortLevel, the first SeekerCount of them seekers. Pure over <paramref name="rng"/>.
    /// </summary>
    public static List<DriftPlannedSpawn> PlanFinale(DriftDefenseFinaleDef finale, int portalCount, Random rng)
    {
        var result = new List<DriftPlannedSpawn>();

        if (finale == null || rng == null || portalCount <= 0)
            return result;

        var bosses = finale.BossWcids ?? new List<uint>();
        var pool = finale.EscortWcidPool ?? new List<uint>();
        var seekers = SeekerCount(finale.EscortPerPortal, finale.EscortSeekerShare);

        for (var p = 0; p < portalCount; p++)
        {
            if (bosses.Count > 0)
                result.Add(new DriftPlannedSpawn(p, bosses[p % bosses.Count], finale.BossLevel, false, DriftSpawnKind.Boss));

            if (pool.Count == 0)
                continue;

            for (var k = 0; k < finale.EscortPerPortal; k++)
                result.Add(new DriftPlannedSpawn(p, pool[rng.Next(pool.Count)], finale.EscortLevel, k < seekers, DriftSpawnKind.Escort));
        }

        return result;
    }

    /// <summary>The whole run from one seed: every wave in order, then the finale, all from one Random(seed). Pure.</summary>
    public static DriftDefensePlan PlanRun(DriftDefenseDef def, int seed)
    {
        if (def == null)
            return new DriftDefensePlan();

        var rng = new Random(seed);
        var portals = def.Portals?.Count ?? 0;
        var waves = (def.Waves ?? new List<DriftDefenseWaveDef>()).Select(w => (IReadOnlyList<DriftPlannedSpawn>)PlanWave(w, portals, rng)).ToList();
        var finale = PlanFinale(def.Finale, portals, rng);

        return new DriftDefensePlan { Waves = waves, Finale = finale };
    }

    /// <summary>
    /// The global point at compass <paramref name="bearingDegrees"/> (0 = north/+Y, 90 = east/+X) and
    /// <paramref name="distance"/> metres from the anchor. Pure.
    /// </summary>
    public static (double X, double Y) Offset(double anchorX, double anchorY, double bearingDegrees, double distance)
    {
        var b = bearingDegrees * Math.PI / 180.0;
        return (anchorX + distance * Math.Sin(b), anchorY + distance * Math.Cos(b));
    }

    /// <summary>
    /// A portal's ground spot: along its bearing, the configured distance first, then alternately further and nearer in
    /// <see cref="PortalSearchStep"/> steps (further first), keeping only distances inside [searchMin, searchMax]; the first
    /// spot <paramref name="spotOk"/> accepts wins. When none does, the configured spot with Walkable false (the caller warns
    /// and uses it anyway: a defense never refuses for terrain). A null <paramref name="spotOk"/> accepts everything. Pure.
    /// </summary>
    public static DriftPortalSpot ResolvePortalSpot(double anchorX, double anchorY, double bearingDegrees, double distance,
        double searchMin, double searchMax, Func<double, double, bool> spotOk)
    {
        foreach (var d in SearchDistances(distance, searchMin, searchMax))
        {
            var (x, y) = Offset(anchorX, anchorY, bearingDegrees, d);

            if (spotOk == null || spotOk(x, y))
                return new DriftPortalSpot(x, y, d, true);
        }

        var (cx, cy) = Offset(anchorX, anchorY, bearingDegrees, distance);
        return new DriftPortalSpot(cx, cy, distance, false);
    }

    /// <summary>The distances <see cref="ResolvePortalSpot"/> tries, in order. Pure.</summary>
    public static IEnumerable<double> SearchDistances(double distance, double searchMin, double searchMax)
    {
        var lo = Math.Min(searchMin, searchMax);
        var hi = Math.Max(searchMin, searchMax);

        yield return distance;

        for (var k = 1; ; k++)
        {
            var further = distance + k * PortalSearchStep;
            var nearer = distance - k * PortalSearchStep;
            var any = false;

            if (further <= hi + 1e-9)
            {
                any = true;

                if (further >= lo - 1e-9)
                    yield return further;
            }

            if (nearer >= lo - 1e-9)
            {
                any = true;

                if (nearer <= hi + 1e-9)
                    yield return nearer;
            }

            if (!any)
                yield break;
        }
    }

    /// <summary>
    /// Reward eligibility, PRESENT AT THE WIN ONLY (owner ruling 2026-12-01, replacing the wave-sampled 50% rule): every
    /// candidate in <paramref name="instance"/> within <paramref name="radius"/> metres of the knight at the moment of the win,
    /// measured in 3D (global X/Y, and Z, which outdoors is already absolute; an indoor candidate carries NaN and never
    /// qualifies). Level is never read: any level counts (owner ruling Q5). Distinct guids, in input order. Pure.
    /// </summary>
    public static List<uint> SelectEligible(IEnumerable<DriftPresenceCandidate> candidates, uint instance, double knightX, double knightY, double knightZ, double radius)
    {
        var result = new List<uint>();
        var seen = new HashSet<uint>();

        if (candidates == null || !(radius > 0))
            return result;

        var r2 = radius * radius;

        foreach (var c in candidates)
        {
            if (c.Instance != instance)
                continue;

            var dx = c.GlobalX - knightX;
            var dy = c.GlobalY - knightY;
            var dz = c.GlobalZ - knightZ;

            if (dx * dx + dy * dy + dz * dz <= r2 && seen.Add(c.Guid))
                result.Add(c.Guid);
        }

        return result;
    }

    /// <summary>A landblock-local point in global metres: (landblock x byte x 192 + x, landblock y byte x 192 + y). Pure.</summary>
    public static (double X, double Y) Global(uint landblockRaw, float localX, float localY)
        => (((landblockRaw >> 24) & 0xFF) * BlockLength + localX, ((landblockRaw >> 16) & 0xFF) * BlockLength + localY);

    /// <summary>An announcement with its tokens filled: {tier} = the tier's display name, {player} = the starter's name. Pure.</summary>
    public static string Fill(string template, string displayName, string playerName)
        => (template ?? "").Replace("{tier}", displayName ?? "").Replace("{player}", playerName ?? "someone");
}
