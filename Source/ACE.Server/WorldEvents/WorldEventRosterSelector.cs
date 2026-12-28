using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Common;
using ACE.Server.Managers;
using ACE.Server.ThreadDungeons;
using ACE.Server.WorldEvents.Defs;

using log4net;

namespace ACE.Server.WorldEvents
{
    /// <summary>
    /// An inclusive integer level range, as used by the trash and elite bands (PLAN 1.5).
    /// </summary>
    public readonly struct LevelBand
    {
        public readonly int Low;
        public readonly int High;

        public LevelBand(int low, int high)
        {
            Low = low;
            High = high;
        }

        public bool Contains(int level) => level >= Low && level <= High;

        public override string ToString() => $"{Low}-{High}";
    }

    /// <summary>
    /// The four trash/elite band multipliers (world_events_trash_band_low/high, world_events_elite_band_low/high),
    /// bundled so <see cref="WorldEventRosterSelector.DialSource"/> can hand them over in one call.
    /// </summary>
    public readonly struct BandDials
    {
        public readonly double TrashLow;
        public readonly double TrashHigh;
        public readonly double EliteLow;
        public readonly double EliteHigh;

        public BandDials(double trashLow, double trashHigh, double eliteLow, double eliteHigh)
        {
            TrashLow = trashLow;
            TrashHigh = trashHigh;
            EliteLow = eliteLow;
            EliteHigh = eliteHigh;
        }

        /// <summary>The built-in constants (<see cref="WorldEventRosterSelector.DefaultTrashBandLow"/> and friends).</summary>
        public static BandDials Defaults => new BandDials(
            WorldEventRosterSelector.DefaultTrashBandLow,
            WorldEventRosterSelector.DefaultTrashBandHigh,
            WorldEventRosterSelector.DefaultEliteBandLow,
            WorldEventRosterSelector.DefaultEliteBandHigh);
    }

    /// <summary>
    /// The level-only audience estimate (TECH-DESIGN 5.6, decision C3 - permanently simple; gear inputs
    /// are out of scope, and PowerSum is derived from levels alone). All four values are 0 for an empty
    /// audience.
    ///
    /// Declared with readonly fields rather than the mutable ones sketched in 5.6, because a
    /// "public readonly struct" cannot hold mutable instance fields.
    /// </summary>
    public readonly struct AudienceEstimate
    {
        public readonly int Count;
        public readonly int MedianLevel;
        public readonly int P90Level;

        /// <summary>
        /// The sorted-ascending participant levels the estimate was computed from (user directive
        /// 2026-08-16, proportional band selection). Never null - the constructors that take no list set this
        /// to an empty array, which is what makes <see cref="WorldEventRosterSelector.SampleParticipantLevel"/>
        /// fall back to <see cref="MedianLevel"/> and reproduces the pre-directive behaviour exactly.
        /// </summary>
        public readonly IReadOnlyList<int> Levels;

        /// <summary>
        /// The audience's POWER, as sum((clamp(level, 0, 275) / 275)^2) over the sampled players
        /// (BOSS-STANDARD.md section 3). Squared so a crowd of low-level bystanders barely moves it while a
        /// handful of endgame characters does - a level 275 contributes 1.0, a level 100 about 0.13.
        ///
        /// Only the named-boss health curve reads it. Every count-based dial (crowd health, wave size,
        /// kill target) still reads <see cref="Count"/>, and 0 is the correct value for an estimate built
        /// without a level list, which is why the constructor parameter is optional.
        /// </summary>
        public readonly double PowerSum;

        public AudienceEstimate(int count, int medianLevel, int p90Level, double powerSum = 0)
            : this(count, medianLevel, p90Level, Array.Empty<int>(), powerSum)
        {
        }

        /// <summary>From a level list: <see cref="Levels"/> is the list and <see cref="PowerSum"/> is computed from it.</summary>
        public AudienceEstimate(int count, int medianLevel, int p90Level, IReadOnlyList<int> levels)
            : this(count, medianLevel, p90Level, levels, WorldEventRosterSelector.PowerSum(levels))
        {
        }

        /// <summary>
        /// The p90 an offset audience was MOVED from (the Hold finale offset), or 0 for an estimate nobody moved. At or below
        /// 400 it keeps the champion's band ceiling and uplift level on the 400 rules the unmoved audience had, so
        /// finale_level_offset never lifts a 400-and-under audience into the 600 ones. See
        /// <see cref="WorldEventRosterSelector.PickChampion"/>.
        /// </summary>
        public readonly int MovedFromP90;

        public AudienceEstimate(int count, int medianLevel, int p90Level, IReadOnlyList<int> levels, double powerSum, int movedFromP90 = 0)
        {
            MovedFromP90 = movedFromP90;
            Count = count;
            MedianLevel = medianLevel;
            P90Level = p90Level;
            Levels = levels ?? Array.Empty<int>();
            PowerSum = powerSum;
        }

        public override string ToString()
        {
            return $"count={Count} median={MedianLevel} p90={P90Level} power={PowerSum:F2}";
        }
    }

    /// <summary>
    /// What one wave pick produced (TECH-DESIGN 2.15). Two lists rather than one, because the two halves
    /// are budgeted differently: <see cref="Trash"/> is what fits under the theme's MaxAlive, and
    /// <see cref="Champions"/> is what the OVERFLOW bought, which is deliberately additive ABOVE MaxAlive.
    ///
    /// Both are still spawned through the wave path (kind Wave), so both count toward LiveCount and toward
    /// the cleared-field trigger, and neither ever touches BossGuid.
    ///
    /// WP-24: <see cref="EliteIndex"/>/<see cref="EliteSynthetic"/> mark the every-third-wave elite slot
    /// (index into <see cref="Trash"/>, -1 when this pick placed no elite) and <see cref="ChampionsSynthetic"/>
    /// parallels <see cref="Champions"/> one bool per entry. "Synthetic" means the slot could not be filled
    /// from a real role-1/role-2 member (the roster has none) and was instead promoted from a role-0 member
    /// of the roster (owner ruling 2026-08-16) - the spawner renames it and gives it extra health.
    /// </summary>
    public sealed class WavePick
    {
        public static readonly WavePick Empty = new WavePick(new List<uint>(), new List<uint>());

        public WavePick(IReadOnlyList<uint> trash, IReadOnlyList<uint> champions)
            : this(trash, champions, default, default)
        {
        }

        public WavePick(IReadOnlyList<uint> trash, IReadOnlyList<uint> champions, WaveSizing sizing)
            : this(trash, champions, sizing, default)
        {
        }

        public WavePick(IReadOnlyList<uint> trash, IReadOnlyList<uint> champions, WaveSizing sizing, LevelBand band)
            : this(trash, champions, sizing, band, -1, false, null)
        {
        }

        public WavePick(IReadOnlyList<uint> trash, IReadOnlyList<uint> champions, WaveSizing sizing, LevelBand band,
            int eliteIndex, bool eliteSynthetic, IReadOnlyList<bool> championsSynthetic)
            : this(trash, champions, sizing, band, eliteIndex, eliteSynthetic, championsSynthetic, null, null)
        {
        }

        public WavePick(IReadOnlyList<uint> trash, IReadOnlyList<uint> champions, WaveSizing sizing, LevelBand band,
            int eliteIndex, bool eliteSynthetic, IReadOnlyList<bool> championsSynthetic,
            IReadOnlyList<int> trashUplift, IReadOnlyList<int> championsUplift)
            : this(trash, champions, sizing, band, eliteIndex, eliteSynthetic, championsSynthetic, trashUplift, championsUplift, null, null)
        {
        }

        public WavePick(IReadOnlyList<uint> trash, IReadOnlyList<uint> champions, WaveSizing sizing, LevelBand band,
            int eliteIndex, bool eliteSynthetic, IReadOnlyList<bool> championsSynthetic,
            IReadOnlyList<int> trashUplift, IReadOnlyList<int> championsUplift,
            IReadOnlyList<int> trashSlotLevels, IReadOnlyList<int> championsSlotLevels)
        {
            TrashSlotLevels = trashSlotLevels ?? new List<int>();
            ChampionsSlotLevels = championsSlotLevels ?? new List<int>();
            TrashUplift = trashUplift ?? new List<int>();
            ChampionsUplift = championsUplift ?? new List<int>();
            Trash = trash ?? new List<uint>();
            Champions = champions ?? new List<uint>();
            Sizing = sizing;
            Band = band;
            EliteIndex = eliteIndex;
            EliteSynthetic = eliteSynthetic;
            ChampionsSynthetic = championsSynthetic ?? new List<bool>();
        }

        public IReadOnlyList<uint> Trash { get; }

        public IReadOnlyList<uint> Champions { get; }

        /// <summary>
        /// Band uplift level per <see cref="Trash"/> slot (world_events_band_uplift): the participant level L
        /// the slot was drawn against when its member sits BELOW the natural low edge floor(L * trash low),
        /// else 0 (no uplift). Parallel to <see cref="Trash"/>, but a list shorter than Trash (a pick built by
        /// a constructor that never carried one) reads as all zeros - see <see cref="TrashUpliftAt"/>.
        /// </summary>
        public IReadOnlyList<int> TrashUplift { get; }

        /// <summary>Band uplift level per <see cref="Champions"/> entry; same contract as <see cref="TrashUplift"/>.</summary>
        public IReadOnlyList<int> ChampionsUplift { get; }

        /// <summary>
        /// The participant level L each <see cref="Trash"/> slot was drawn against (clamped to
        /// <see cref="MaxConsideredLevel"/>), recorded for EVERY slot whether or not it is uplifted. The
        /// combat-trait guard measures its band standard against this level. A list shorter than Trash reads
        /// as 0 ("unknown") through <see cref="TrashSlotLevelAt"/>.
        /// </summary>
        public IReadOnlyList<int> TrashSlotLevels { get; }

        /// <summary>The slot level per <see cref="Champions"/> entry; same contract as <see cref="TrashSlotLevels"/>.</summary>
        public IReadOnlyList<int> ChampionsSlotLevels { get; }

        /// <summary>
        /// True when this pick recorded a slot level for every slot (a pick from <c>PickWave</c>); false for one
        /// built by a constructor that never carried them, whose slot levels all read 0 as "unknown".
        /// </summary>
        public bool HasSlotLevels => TrashSlotLevels.Count == Trash.Count && ChampionsSlotLevels.Count == Champions.Count;

        public int TrashSlotLevelAt(int index) => index >= 0 && index < TrashSlotLevels.Count ? TrashSlotLevels[index] : 0;

        public int ChampionSlotLevelAt(int index) => index >= 0 && index < ChampionsSlotLevels.Count ? ChampionsSlotLevels[index] : 0;

        public int TrashUpliftAt(int index) => index >= 0 && index < TrashUplift.Count ? TrashUplift[index] : 0;

        public int ChampionUpliftAt(int index) => index >= 0 && index < ChampionsUplift.Count ? ChampionsUplift[index] : 0;

        /// <summary>
        /// The arithmetic this pick came out of. The pace controller reads
        /// <see cref="WaveSizing.QuantityMaxed"/> off it when this wave later clears, to decide whether a
        /// speed-up goes to quantity or to health.
        /// </summary>
        public WaveSizing Sizing { get; }

        /// <summary>Index into <see cref="Trash"/> of the every-third-wave elite slot, or -1 when none.</summary>
        public int EliteIndex { get; }

        /// <summary>True when the elite slot is a role-0 promotion rather than a real role-1 elite.</summary>
        public bool EliteSynthetic { get; }

        /// <summary>One bool per <see cref="Champions"/> entry: true when that champion is a role-0 promotion.</summary>
        public IReadOnlyList<bool> ChampionsSynthetic { get; }

        /// <summary>
        /// The span of the per-slot trash bands actually drawn from this pick (user directive 2026-08-16,
        /// proportional band selection): Low is the lowest Low and High the highest High among the bands
        /// used across every trash slot. When no trash slot was drawn, this is <c>TrashBand(est.MedianLevel)</c>.
        /// Used only for the 5.2 wave log line's <c>band=lo-hi</c> field - it is a reporting span, not a
        /// band any single slot was drawn against.
        /// </summary>
        public LevelBand Band { get; }

        public int Total => Trash.Count + Champions.Count;

        public bool IsEmpty => Total == 0;

        public override string ToString() => $"trash={Trash.Count} champions={Champions.Count}";
    }

    /// <summary>
    /// What <see cref="WorldEventRosterSelector.PickChampion"/> produced (WP-24 follow-up, owner ruling
    /// 2026-08-16). <see cref="None"/> (Wcid 0) means the family has nothing at all in the elite/champion
    /// band and no role-0 member to promote either - the caller must decline the champion rather than fall
    /// back to an out-of-band member, exactly like the wave-path elite/champion slots.
    /// </summary>
    public readonly struct ChampionPick
    {
        public static readonly ChampionPick None = new ChampionPick(0, false);

        /// <summary>
        /// The band uplift level for the family champion: the p90 level it was drawn against when it sits
        /// below the natural trash low edge there, else 0. See <see cref="WavePick.TrashUplift"/>.
        /// </summary>
        public readonly int UpliftLevel;

        /// <summary>The p90 level the champion was drawn against (clamped to MaxConsideredLevel); the combat-trait guard's band level.</summary>
        public readonly int SlotLevel;

        public readonly uint Wcid;

        /// <summary>True when this is a role-0 member promoted into the champion slot rather than a real
        /// role-2/role-1 member (the roster has none) - the spawner renames it and gives it extra health.</summary>
        public readonly bool Synthetic;

        public ChampionPick(uint wcid, bool synthetic)
            : this(wcid, synthetic, 0)
        {
        }

        public ChampionPick(uint wcid, bool synthetic, int upliftLevel)
            : this(wcid, synthetic, upliftLevel, 0)
        {
        }

        public ChampionPick(uint wcid, bool synthetic, int upliftLevel, int slotLevel)
        {
            Wcid = wcid;
            Synthetic = synthetic;
            UpliftLevel = upliftLevel;
            SlotLevel = slotLevel;
        }

        public bool IsNone => Wcid == 0;

        public override string ToString() => IsNone ? "none" : $"wcid={Wcid} synthetic={Synthetic} uplift={UpliftLevel}";
    }

    /// <summary>
    /// The pure size arithmetic behind one wave pick (TECH-DESIGN 2.15, D6). Split out from
    /// <see cref="WorldEventRosterSelector.PickWave"/> so the whole cap/room/overflow rule can be tested
    /// without a family roster or an rng.
    /// </summary>
    public readonly struct WaveSizing
    {
        /// <summary>Uncapped demand: waveCount.base + ceil(perParticipant * count) + the pace bonus.</summary>
        public readonly int Raw;

        /// <summary>The most trash this pick could place: min(waveCount.cap, room under MaxAlive).</summary>
        public readonly int Ceiling;

        /// <summary>What is actually placed as trash: min(max(1, Raw), Ceiling).</summary>
        public readonly int TrashSize;

        /// <summary>Demand the cap and the room threw away: max(0, Raw - TrashSize).</summary>
        public readonly int Overflow;

        /// <summary>Overflow champions this pick may add, already capped by how many are alive.</summary>
        public readonly int ChampionCount;

        public WaveSizing(int raw, int ceiling, int trashSize, int overflow, int championCount)
        {
            Raw = raw;
            Ceiling = ceiling;
            TrashSize = trashSize;
            Overflow = overflow;
            ChampionCount = championCount;
        }

        /// <summary>
        /// True when quantity has nothing left to give at this pick - the trash size is already at its
        /// ceiling. The pace controller reads this to decide whether a speed-up goes to quantity or health.
        /// </summary>
        public bool QuantityMaxed => TrashSize >= Ceiling;

        public override string ToString() =>
            $"raw={Raw} ceiling={Ceiling} trash={TrashSize} overflow={Overflow} champions={ChampionCount}";
    }

    /// <summary>
    /// Pure roster and audience arithmetic (TECH-DESIGN 5.6, PLAN 1.5).
    ///
    /// Nothing here reads the world or the clock, which is what lets the whole selection rule set be unit
    /// tested (D6). The production entry points draw from ThreadSafeRandom; every one of them has an
    /// overload taking a System.Random so a test can pin the draw. The one exception is the trash/elite
    /// band multipliers: the single-arg <see cref="TrashBand(int)"/>/<see cref="EliteBand(int)"/> overloads
    /// read them from PropertyManager through the <see cref="DialSource"/> test seam, while the two-arg pure
    /// overloads that take explicit multipliers stay database-free.
    /// </summary>
    public static class WorldEventRosterSelector
    {
        /// <summary>
        /// WP-24 (owner ruling 2026-08-16, raised 400 -> 600 by owner ruling 2026-12-20): the highest PLAYER AUDIENCE
        /// level a wave/elite/champion pick will ever consider: the audience estimate (median/p90), every PER-SLOT
        /// sampled participant level (user directive 2026-08-16, proportional bands - a sampled level is clamped to
        /// this before it is handed to <see cref="TrashBand"/>/<see cref="EliteBand"/>, while
        /// <see cref="AudienceEstimate.Levels"/> itself stays raw), and /worldevent simulate. Players can reach far
        /// past it (Player_Xp.cs), and a character above it is treated as exactly this level.
        ///
        /// This is the AUDIENCE clamp only. The monster band's high edge keeps the old 400 ceiling for any slot level
        /// at or below 400 and ramps up from there (<see cref="LegacyBandCeiling"/>, <see cref="BandCeilingFor"/>), so an
        /// audience at or below 400 draws exactly what it drew before the raise. Pinnacles keep the retail cap through
        /// PinnacleScaling.BandHighEdge; <see cref="PowerReferenceLevel"/> stays 275 because it is a named-boss power
        /// normalizer, not a cap.
        /// </summary>
        public const int MaxConsideredLevel = 600;

        /// <summary>
        /// The band high-edge ceiling every slot level at or below it keeps (the old audience cap, 400): a band for a
        /// slot level L at or below this is [floor(L * low), min(this, ceil(L * high))], bit for bit what it was before
        /// the 2026-12-20 raise. Above it the ceiling ramps, see <see cref="BandCeilingFor"/>.
        /// </summary>
        public const int LegacyBandCeiling = 400;

        /// <summary>
        /// How many levels the band high-edge ceiling gains per slot level above <see cref="LegacyBandCeiling"/> (owner
        /// decision 2026-12-20, replacing a step from 400 straight to 600): level 401 tops at 402, 450 at 500, and 500 reaches
        /// <see cref="MaxConsideredLevel"/>.
        /// </summary>
        public const int BandCeilingRampPerLevel = 2;

        /// <summary>
        /// The "use World Events' per-level band ceiling" sentinel for the maxHighEdge parameters in
        /// WorldEventBandMemo (the memo resolves it per slot level with <see cref="ResolveBandCeiling"/>). An explicit
        /// positive value (the Pinnacles pass 275) is used as given; Threads passes no cap at all
        /// (DungeonRosterSelector's own default, int.MaxValue) and never sees this constant.
        /// </summary>
        public const int PerLevelBandCeiling = 0;

        /// <summary>
        /// The ceiling on the high edge of the trash/elite band for a slot level (pure): <see cref="LegacyBandCeiling"/>
        /// for a level at or below it, then min(<see cref="MaxConsideredLevel"/>, 400 + 2 * (level - 400)) above it.
        /// Every audience at or below 400 keeps exactly the draws it had, and there is no cliff at 401: a level-401 slot
        /// reaches 402, level 450 reaches 500, level 500 and up reach 600.
        /// </summary>
        public static int BandCeilingFor(int level) => level <= LegacyBandCeiling
            ? LegacyBandCeiling
            : (int)Math.Min(MaxConsideredLevel, LegacyBandCeiling + (long)BandCeilingRampPerLevel * (level - LegacyBandCeiling));

        /// <summary>
        /// The ceiling on a MOVED level or level band that started at <paramref name="originalLevel"/> (pure): 400 for an
        /// original at or below 400, <see cref="MaxConsideredLevel"/> above it. The Hold level offsets use it, so a slot at or
        /// below 400 is never shifted past the 400 it was capped at before the raise. Unlike <see cref="BandCeilingFor"/> it does
        /// not ramp: a moved level is a level, not the high edge of a band built from one.
        /// </summary>
        public static int LevelCeilingFor(int originalLevel) => originalLevel > LegacyBandCeiling ? MaxConsideredLevel : LegacyBandCeiling;

        /// <summary>
        /// A maxHighEdge argument as the band memo reads it for <paramref name="level"/> (pure):
        /// <see cref="PerLevelBandCeiling"/> (or any non-positive value) becomes <see cref="BandCeilingFor"/>, anything
        /// else is the caller's explicit cap, unchanged.
        /// </summary>
        public static int ResolveBandCeiling(int level, int maxHighEdge) => maxHighEdge > 0 ? maxHighEdge : BandCeilingFor(level);

        /// <summary>
        /// WP-24: an elite band narrower than this many levels (owner ruling - a band collapsed to a single
        /// level, which happens once p90 itself is clamped at <see cref="MaxConsideredLevel"/>) is not worth
        /// treating as its own band; <see cref="EliteBand"/> falls back to <see cref="TrashBand"/> instead.
        /// </summary>
        public const int NarrowEliteBandFallbackWidth = 10;

        /// <summary>
        /// WorldEventRole 3, the NAMED BOSS role (BOSS-STANDARD.md section 1). A member carrying it is in
        /// the catalog so the family reads coherently and so "/worldevent list families" can report it, but
        /// it is never drawn by the wave or champion selection: a named boss arrives only when the boss
        /// axis explicitly asks for it by id. Every pool in this class therefore excludes it.
        /// </summary>
        public const int NamedBossRole = 3;

        private static readonly ILog log = LogManager.GetLogger(typeof(WorldEventRosterSelector));

        /// <summary>Built-in trash band LOW multiplier, used when world_events_trash_band_low is unreadable or invalid.</summary>
        public const double DefaultTrashBandLow = 1.0;

        /// <summary>Built-in trash band HIGH multiplier, used when world_events_trash_band_high is unreadable or invalid.</summary>
        public const double DefaultTrashBandHigh = 1.5;

        /// <summary>Built-in elite/champion band LOW multiplier, used when world_events_elite_band_low is unreadable or invalid.</summary>
        public const double DefaultEliteBandLow = 1.25;

        /// <summary>Built-in elite/champion band HIGH multiplier, used when world_events_elite_band_high is unreadable or invalid.</summary>
        public const double DefaultEliteBandHigh = 1.75;

        /// <summary>
        /// Test seam for the four band-dial server properties. Null-coalesces to <see cref="ReadDialsFromProperties"/>
        /// in practice (this field is never actually null - it is assigned that method group below - but a
        /// test may reassign it to a fixed <see cref="BandDials"/> and must restore it afterward). Only the
        /// single-arg <see cref="TrashBand(int)"/>/<see cref="EliteBand(int)"/> overloads read this; the pure
        /// overloads that take explicit multipliers never touch it.
        /// </summary>
        internal static Func<BandDials> DialSource = ReadDialsFromProperties;

        /// <summary>
        /// world_events_trash_band_low/high and world_events_elite_band_low/high, through PropertyManager. A
        /// property read that throws - a unit test has no shard config at all - reads as the built-in
        /// defaults, which is the only safe direction for a failure here.
        /// </summary>
        private static BandDials ReadDialsFromProperties()
        {
            try
            {
                return new BandDials(
                    PropertyManager.GetDouble("world_events_trash_band_low", DefaultTrashBandLow).Item,
                    PropertyManager.GetDouble("world_events_trash_band_high", DefaultTrashBandHigh).Item,
                    PropertyManager.GetDouble("world_events_elite_band_low", DefaultEliteBandLow).Item,
                    PropertyManager.GetDouble("world_events_elite_band_high", DefaultEliteBandHigh).Item);
            }
            catch (Exception ex)
            {
                log.Error("[WORLDEVENT] could not read the trash/elite band dial properties; falling back to built-in defaults", ex);

                return BandDials.Defaults;
            }
        }

        // ---- band uplift dials ----------------------------------------------------------------------------

        /// <summary>Built-in world_events_band_uplift default (ON, owner ruling: new settings default on).</summary>
        public const bool DefaultBandUpliftEnabled = true;

        /// <summary>Built-in world_events_band_low_floor default: the lowest the trash band's LOW edge may step to, as a ratio of the slot level.</summary>
        public const double DefaultBandLowFloor = 0.60;

        /// <summary>
        /// The two band-uplift dials (world_events_band_uplift, world_events_band_low_floor), bundled so <see cref="UpliftDialSource"/> hands them over in one call.
        /// Deliberately WE-owned: this code never reads a dynamic_dungeons_* key.
        /// </summary>
        public readonly struct UpliftDials
        {
            public readonly bool Enabled;
            public readonly double LowFloor;

            public UpliftDials(bool enabled, double lowFloor)
            {
                Enabled = enabled;
                LowFloor = lowFloor;
            }

            public static UpliftDials Defaults => new UpliftDials(DefaultBandUpliftEnabled, DefaultBandLowFloor);

            public static UpliftDials Off => new UpliftDials(false, DefaultBandLowFloor);
        }

        /// <summary>
        /// Test seam for the band-uplift dials, the same contract as <see cref="DialSource"/>: a test may
        /// reassign it and must restore it afterward.
        /// </summary>
        internal static Func<UpliftDials> UpliftDialSource = ReadUpliftDialsFromProperties;

        /// <summary>The live dials, sanitized (see <see cref="SanitizeUplift"/>).</summary>
        internal static UpliftDials CurrentUpliftDials() => SanitizeUplift(UpliftDialSource());

        private static UpliftDials ReadUpliftDialsFromProperties()
        {
            try
            {
                return new UpliftDials(
                    PropertyManager.GetBool("world_events_band_uplift", DefaultBandUpliftEnabled).Item,
                    PropertyManager.GetDouble("world_events_band_low_floor", DefaultBandLowFloor).Item);
            }
            catch (Exception)
            {
                // A unit test (or a not-yet-initialized server) has no shard config: read as the built-in
                // defaults. Unlike the band dials this does not log - it is read per pick, and the band
                // dials' own read already reports a missing config once per call.
                return UpliftDials.Defaults;
            }
        }

        /// <summary>
        /// The band-uplift dials with garbage collapsed to something safe: a NaN/Infinity/non-positive floor
        /// reads as the built-in default and a floor above 1.0 reads as 1.0, mirroring how the
        /// Threads equivalent treats its floor.
        /// </summary>
        internal static UpliftDials SanitizeUplift(UpliftDials dials)
        {
            var floor = dials.LowFloor;

            if (double.IsNaN(floor) || double.IsInfinity(floor) || floor <= 0)
                floor = DefaultBandLowFloor;
            else if (floor > 1.0)
                floor = 1.0;

            return new UpliftDials(dials.Enabled, floor);
        }

        /// <summary>
        /// The trash band multipliers as <see cref="TrashBand(int, double, double)"/> will actually use them:
        /// a non-finite or non-positive value replaced by its built-in default. The band standard is measured
        /// with the same numbers the draw band used.
        /// </summary>
        public static (double Low, double High) EffectiveTrashMultipliers()
        {
            var dials = DialSource();

            return (IsValidMultiplier(dials.TrashLow) ? dials.TrashLow : DefaultTrashBandLow,
                    IsValidMultiplier(dials.TrashHigh) ? dials.TrashHigh : DefaultTrashBandHigh);
        }

        /// <summary>
        /// The uplift level for one slot (pure): <paramref name="slotLevel"/> when the member sits BELOW the
        /// natural low edge <paramref name="naturalLow"/>, else 0. A member at or above the low edge is in
        /// band (or above it) and is spawned exactly as authored.
        /// </summary>
        public static int UpliftLevelFor(int memberLevel, int slotLevel, int naturalLow)
        {
            return slotLevel > 0 && memberLevel < naturalLow ? slotLevel : 0;
        }

        /// <summary>True for a multiplier that can meaningfully scale a level: finite and strictly positive.</summary>
        private static bool IsValidMultiplier(double multiplier) => !double.IsNaN(multiplier) && !double.IsInfinity(multiplier) && multiplier > 0;

        /// <summary>
        /// Trash band, using the world_events_trash_band_low/high server properties (built-in defaults 1.0/1.5).
        /// Reads <see cref="DialSource"/>; see <see cref="TrashBand(int, double, double)"/> for the pure form.
        /// </summary>
        public static LevelBand TrashBand(int medianLevel)
        {
            var dials = DialSource();

            return TrashBand(medianLevel, dials.TrashLow, dials.TrashHigh);
        }

        /// <summary>
        /// Trash band: [medianLevel * low, medianLevel * high], pure - no property reads.
        ///
        /// ROUNDING: the low edge floors and the high edge ceilings, so the integer band always CONTAINS
        /// the real-valued interval rather than clipping members that sit just inside it. At median 100 and
        /// the built-in defaults (1.0/1.5) that is [100, 150] - level 100 and level 150 are both in, 99 and
        /// 151 are both out.
        ///
        /// WP-24: the high edge additionally clamps to <see cref="BandCeilingFor"/> (400 for a median at or below 400,
        /// 600 above it), so a cap-level audience is never handed a trash member above the cap. A non-finite or non-positive <paramref
        /// name="low"/>/<paramref name="high"/> falls back to <see cref="DefaultTrashBandLow"/>/<see
        /// cref="DefaultTrashBandHigh"/>. If the rounded high edge ends up below the low edge (a
        /// pathologically low high multiplier), the high edge is raised to match the low edge rather than
        /// returning an inverted band.
        /// </summary>
        public static LevelBand TrashBand(int medianLevel, double low, double high)
            => TrashBand(medianLevel, low, high, BandCeilingFor(Math.Max(0, medianLevel)));

        /// <summary>
        /// <see cref="TrashBand(int, double, double)"/> with an explicit high-edge <paramref name="ceiling"/> instead of the one
        /// <see cref="BandCeilingFor"/> derives from the level: for a level that was MOVED from an audience with a different
        /// ceiling (the Hold finale offset keeps a 400-and-under audience on the 400 ceiling).
        /// </summary>
        public static LevelBand TrashBand(int medianLevel, double low, double high, int ceiling)
        {
            if (!IsValidMultiplier(low))
                low = DefaultTrashBandLow;

            if (!IsValidMultiplier(high))
                high = DefaultTrashBandHigh;

            var level = Math.Max(0, medianLevel);

            var lowEdge = (int)Math.Floor(level * low);
            var highEdge = Math.Min(ceiling, (int)Math.Ceiling(level * high));

            if (highEdge < lowEdge)
                highEdge = lowEdge;

            return new LevelBand(lowEdge, highEdge);
        }

        /// <summary>
        /// Elite / champion band, using the world_events_elite_band_low/high server properties (built-in
        /// defaults 1.25/1.75). Reads <see cref="DialSource"/>; see <see cref="EliteBand(int, double, double)"/>
        /// for the pure form.
        /// </summary>
        public static LevelBand EliteBand(int p90Level)
        {
            var dials = DialSource();

            return EliteBand(p90Level, dials.EliteLow, dials.EliteHigh, dials.TrashLow, dials.TrashHigh);
        }

        /// <summary><see cref="EliteBand(int)"/> with an explicit high-edge <paramref name="ceiling"/> (see <see cref="TrashBand(int, double, double, int)"/>).</summary>
        public static LevelBand EliteBand(int p90Level, int ceiling)
        {
            var dials = DialSource();

            return EliteBand(p90Level, dials.EliteLow, dials.EliteHigh, dials.TrashLow, dials.TrashHigh, ceiling);
        }

        /// <summary>
        /// Elite / champion band: [p90Level * low, p90Level * high], pure - no property reads. Same edge
        /// rounding as <see cref="TrashBand(int, double, double)"/>. At p90 150 and the built-in defaults
        /// (1.25/1.75) that is [187, 263] (150 * 1.25 = 187.5 -> floor 187; 150 * 1.75 = 262.5 -> ceil 263).
        ///
        /// WP-24: the high edge clamps to <see cref="BandCeilingFor"/> (a cap-level audience is never
        /// handed an elite above the cap), and once that clamp (or a tight <paramref name="low"/>/<paramref
        /// name="high"/> pair) narrows the band below <see cref="NarrowEliteBandFallbackWidth"/> levels wide,
        /// this returns <see cref="TrashBand(int, double, double)"/> at the BUILT-IN trash DEFAULT constants
        /// (this 3-arg overload has no configured trash multipliers to fall back to - see
        /// <see cref="EliteBand(int, double, double, double, double)"/> for the 5-arg form that takes them)
        /// instead, so the elite/champion draw still has a real range to work with rather than a single
        /// collapsed level.
        /// </summary>
        public static LevelBand EliteBand(int p90Level, double low, double high)
        {
            return EliteBand(p90Level, low, high, DefaultTrashBandLow, DefaultTrashBandHigh);
        }

        /// <summary>
        /// Elite / champion band, pure - no property reads, with the narrow-band trash fallback taking its
        /// OWN explicit multipliers (<paramref name="trashLow"/>/<paramref name="trashHigh"/>) rather than
        /// the built-in trash defaults. This is what <see cref="EliteBand(int)"/> calls with the currently
        /// configured trash dials, so a narrow-elite fallback under a live run reflects whatever
        /// world_events_trash_band_low/high are actually set to, not the compiled-in constants; see
        /// <see cref="EliteBand(int, double, double)"/> for the 3-arg form that always uses the constants.
        /// </summary>
        public static LevelBand EliteBand(int p90Level, double low, double high, double trashLow, double trashHigh)
            => EliteBand(p90Level, low, high, trashLow, trashHigh, BandCeilingFor(Math.Max(0, p90Level)));

        /// <summary>The 5-multiplier <see cref="EliteBand(int, double, double, double, double)"/> with an explicit high-edge <paramref name="ceiling"/>, used by the narrow-band fallback too.</summary>
        public static LevelBand EliteBand(int p90Level, double low, double high, double trashLow, double trashHigh, int ceiling)
        {
            if (!IsValidMultiplier(low))
                low = DefaultEliteBandLow;

            if (!IsValidMultiplier(high))
                high = DefaultEliteBandHigh;

            var level = Math.Max(0, p90Level);

            var lowEdge = (int)Math.Floor(level * low);
            var highEdge = Math.Min(ceiling, (int)Math.Ceiling(level * high));

            if (highEdge < lowEdge)
                highEdge = lowEdge;

            if (highEdge - lowEdge < NarrowEliteBandFallbackWidth)
                return TrashBand(level, trashLow, trashHigh, ceiling);

            return new LevelBand(lowEdge, highEdge);
        }

        /// <summary>
        /// The level a character has to reach to contribute a full 1.0 to
        /// <see cref="AudienceEstimate.PowerSum"/> (BOSS-STANDARD.md section 3). Levels above it are
        /// clamped rather than allowed to contribute more than one whole player's worth.
        /// </summary>
        public const int PowerReferenceLevel = 275;

        /// <summary>
        /// Median is the lower-middle element for an even count; p90 is the element at
        /// ceil(0.9 * n) - 1, clamped into range. Both are 0 for an empty list.
        ///
        /// WP-24: both are additionally clamped to <see cref="MaxConsideredLevel"/> before being returned,
        /// so a run staged near a handful of high-level characters never computes a band above what the
        /// fork actually considers a real level. <see cref="AudienceEstimate.Levels"/> keeps the RAW sorted
        /// levels - the clamp is re-applied per slot where a sampled level meets a band.
        ///
        /// PowerSum is sum((clamp(level, 0, PowerReferenceLevel) / PowerReferenceLevel)^2), and is also 0
        /// for an empty list.
        /// </summary>
        public static AudienceEstimate EstimateFromLevels(IReadOnlyList<int> levels)
        {
            if (levels == null || levels.Count == 0)
                return new AudienceEstimate(0, 0, 0);

            var sorted = new List<int>(levels);
            sorted.Sort();

            var n = sorted.Count;

            var median = Math.Min(MaxConsideredLevel, sorted[(n - 1) / 2]);

            var p90Index = (int)Math.Ceiling(0.9 * n) - 1;

            if (p90Index < 0)
                p90Index = 0;
            else if (p90Index > n - 1)
                p90Index = n - 1;

            var p90 = Math.Min(MaxConsideredLevel, sorted[p90Index]);

            return new AudienceEstimate(n, median, p90, sorted);
        }

        /// <summary>sum((clamp(level, 0, PowerReferenceLevel) / PowerReferenceLevel)^2) (D6 - pure).</summary>
        public static double PowerSum(IReadOnlyList<int> levels)
        {
            if (levels == null || levels.Count == 0)
                return 0;

            var total = 0.0;

            foreach (var level in levels)
            {
                var clamped = level < 0 ? 0 : (level > PowerReferenceLevel ? PowerReferenceLevel : level);

                var share = clamped / (double)PowerReferenceLevel;

                total += share * share;
            }

            return total;
        }

        /// <summary>
        /// The participant count the scaling floor stands in for. An estimate at or above this is passed
        /// through untouched.
        /// </summary>
        public const int FloorParticipantCount = 1;

        /// <summary>The level the single floor participant is treated as being.</summary>
        public const int FloorParticipantLevel = 50;

        /// <summary>
        /// Exactly one participant at <see cref="FloorParticipantLevel"/>: count 1, median and p90 50, and a
        /// one-element level list so <see cref="AudienceEstimate.PowerSum"/> is COMPUTED - (50/275)^2 - rather
        /// than left at the 0 the list-free constructor would give it. A zero power sum would leave the named
        /// boss curve at exactly 1.0, which is the degenerate case this floor exists to remove.
        ///
        /// The list is wrapped read-only because this is a shared static: nothing that receives the estimate
        /// may edit the levels behind it.
        /// </summary>
        public static readonly AudienceEstimate FloorEstimate =
            new AudienceEstimate(FloorParticipantCount, FloorParticipantLevel, FloorParticipantLevel,
                Array.AsReadOnly(new[] { FloorParticipantLevel }));

        /// <summary>
        /// The scaling floor (D6 - pure, no world access): an estimate that saw at least
        /// <see cref="FloorParticipantCount"/> participant is returned unchanged, and anything below it reads
        /// as <see cref="FloorEstimate"/> instead.
        ///
        /// This exists so a run that samples nobody - a staff-only field, a sampler that threw, a landblock
        /// nobody had reached yet - still sizes against a real, if minimal, audience rather than against
        /// zero, which collapses every band to level 0. It is applied at <c>WorldEvent.SetAudience</c> and
        /// NOWHERE else; in particular <see cref="EstimateFromLevels"/> keeps returning a genuine zero for an
        /// empty list, because it is also the "/worldevent simulate" entry point for an explicitly given
        /// level list.
        /// </summary>
        public static AudienceEstimate WithFloor(AudienceEstimate est)
        {
            return est.Count >= FloorParticipantCount ? est : FloorEstimate;
        }

        /// <summary>
        /// The wcids for one wave (PLAN 1.5, TECH-DESIGN 5.6).
        ///
        /// Size = theme.WaveCount.Resolve(audience count), capped at what is left of theme.MaxAlive and
        /// floored at 1 while there is any room at all - so a wave is never empty on a live field and is
        /// always empty on a full one. Composition is role-0 trash, one participant level sampled PER SLOT
        /// (user directive 2026-08-16: proportional to who is present, not anchored on the audience
        /// median - see <see cref="SampleParticipantLevel"/>) and a member drawn uniformly at random from
        /// that level's trash band with repetition; every third wave (index 2, 5, 8, ...) upgrades one slot
        /// to a role-1 elite from the elite band of one sampled participant level, when the family has one.
        /// </summary>
        public static WavePick PickWave(FamilyDef family, AudienceEstimate est, SourceThemeDef theme,
            int waveIndex, int currentAlive)
        {
            return PickWave(family, est, theme, waveIndex, currentAlive, 0, 0, null);
        }

        public static WavePick PickWave(FamilyDef family, AudienceEstimate est, SourceThemeDef theme,
            int waveIndex, int currentAlive, Random rng)
        {
            return PickWave(family, est, theme, waveIndex, currentAlive, 0, 0, rng);
        }

        /// <summary>
        /// The full pick (TECH-DESIGN 2.15). <paramref name="quantityBonus"/> is the pace controller's
        /// dial, added to the UNCAPPED size so it feeds both the trash count and the overflow;
        /// <paramref name="championsAlive"/> is how many overflow champions this run already has standing,
        /// which is the only thing bounding them.
        ///
        /// WHICH monster is drawn never reads the audience (owner ruling 2026-12-20): trash is drawn from every
        /// role-0 member of the roster, the elite and champion slots from every role-1/role-2 member, and
        /// <see cref="PickChampion"/> takes the highest-level member of the best role. Trash and the elite/champion
        /// slots each still sample ONE participant level (user directive 2026-08-16); that level only sets how the
        /// drawn creature is SCALED (the slot level the spawner normalizes a below-band member up to), so 9 level-50s
        /// and 1 level-275 yield roughly 90% level-50-scaled monsters and 10% level-275-scaled ones from the SAME pool.
        /// </summary>
        public static WavePick PickWave(FamilyDef family, AudienceEstimate est, SourceThemeDef theme,
            int waveIndex, int currentAlive, int quantityBonus, int championsAlive, Random rng)
        {
            return PickWave(family, est, theme, waveIndex, currentAlive, quantityBonus, championsAlive, rng, 1.0);
        }

        /// <summary>
        /// The full pick with the boss-phase trash scale (world_events_boss_phase_trash_multiplier). A
        /// <paramref name="trashScale"/> of 1.0 is the unscaled pick exactly; see
        /// <see cref="SizeWave(SourceThemeDef, int, int, int, int, double)"/> for what the scale touches.
        /// </summary>
        public static WavePick PickWave(FamilyDef family, AudienceEstimate est, SourceThemeDef theme,
            int waveIndex, int currentAlive, int quantityBonus, int championsAlive, Random rng, double trashScale)
        {
            if (theme == null || family?.Members == null || family.Members.Count == 0)
                return WavePick.Empty;

            var sizing = SizeWave(theme, est.Count, currentAlive, quantityBonus, championsAlive, trashScale);

            if (sizing.TrashSize <= 0 && sizing.ChampionCount <= 0)
                return new WavePick(null, null, sizing, TrashBand(est.MedianLevel));

            rng = rng ?? NewRandom();

            var result = new List<uint>();

            var eliteIndex = -1;
            var eliteSynthetic = false;

            var lowBand = int.MaxValue;
            var highBand = int.MinValue;

            // Band uplift (world_events_band_uplift). Read ONCE per pick. Off reads as "never widen, never
            // uplift", which is the pre-uplift behaviour exactly - the rng is drawn the same way either way.
            var uplift = SanitizeUplift(UpliftDialSource());
            var trashUplift = new List<int>();
            var championsUplift = new List<int>();
            var trashSlotLevels = new List<int>();
            var championsSlotLevels = new List<int>();

            if (sizing.TrashSize > 0)
            {
                // Monster selection does not read the crowd (owner ruling 2026-12-20): the trash pool is every role-0 member of
                // the whole roster, built once, and each slot draws uniformly from it. The sampled participant level below only
                // sets the slot's SCALING (uplift, combat guard, damage ceiling, health), never which monster is drawn.
                var trashPool = SelectPool(family.Members, role: 0, strictRole: false);
                var bandsByLevel = new Dictionary<int, LevelBand>();

                for (var i = 0; i < sizing.TrashSize; i++)
                {
                    var level = ConsideredLevel(SampleParticipantLevel(est, rng));

                    if (!bandsByLevel.TryGetValue(level, out var slotBand))
                    {
                        slotBand = TrashBand(level);
                        bandsByLevel[level] = slotBand;

                        if (slotBand.Low < lowBand)
                            lowBand = slotBand.Low;
                        if (slotBand.High > highBand)
                            highBand = slotBand.High;
                    }

                    if (trashPool.Count > 0)
                    {
                        var member = trashPool[rng.Next(trashPool.Count)];

                        result.Add(member.Wcid);
                        trashUplift.Add(uplift.Enabled ? UpliftLevelFor(member.Level, level, slotBand.Low) : 0);
                        trashSlotLevels.Add(level);
                    }
                }

                // The elite slot (owner ruling 2026-12-20: monster selection does not read the crowd): a role-1 member
                // drawn from the whole roster, or - when the roster has no role-1 member - a role-0 member promoted
                // instead (synthetic = true); the spawner renames and health-buffs it. The slot level comes from ONE
                // sampled participant level (user directive 2026-08-16) and sets only how the elite is SCALED.
                if (result.Count > 0 && waveIndex % 3 == 2)
                {
                    var eliteLevel = ConsideredLevel(SampleParticipantLevel(est, rng));

                    var elites = ElitePool(family.Members);

                    FamilyMember chosen = null;

                    if (elites.Count > 0)
                    {
                        chosen = elites[rng.Next(elites.Count)];
                    }
                    else
                    {
                        var promotion = PromotionPool(family.Members);

                        if (promotion.Count > 0)
                        {
                            chosen = promotion[rng.Next(promotion.Count)];
                            eliteSynthetic = true;
                        }
                    }

                    if (chosen != null)
                    {
                        eliteIndex = rng.Next(result.Count);
                        result[eliteIndex] = chosen.Wcid;
                        trashUplift[eliteIndex] = uplift.Enabled ? UpliftLevelFor(chosen.Level, eliteLevel, TrashBand(eliteLevel).Low) : 0;
                        trashSlotLevels[eliteIndex] = eliteLevel;
                    }
                }
            }

            var champions = new List<uint>();
            var championsSynthetic = new List<bool>();

            if (sizing.ChampionCount > 0)
            {
                // Same rule as the elite slot: ChampionPool first (role-2, else role-1), then a role-0 promotion,
                // then nothing for that slot. Each champion samples its OWN participant level (user directive
                // 2026-08-16), which sets only its scaling.
                for (var i = 0; i < sizing.ChampionCount; i++)
                {
                    var championLevel = ConsideredLevel(SampleParticipantLevel(est, rng));

                    var pool = ChampionPool(family.Members);

                    if (pool.Count > 0)
                    {
                        var real = pool[rng.Next(pool.Count)];

                        champions.Add(real.Wcid);
                        championsSynthetic.Add(false);
                        championsUplift.Add(uplift.Enabled ? UpliftLevelFor(real.Level, championLevel, TrashBand(championLevel).Low) : 0);
                        championsSlotLevels.Add(championLevel);
                        continue;
                    }

                    var promotionPool = PromotionPool(family.Members);

                    if (promotionPool.Count > 0)
                    {
                        var promoted = promotionPool[rng.Next(promotionPool.Count)];

                        champions.Add(promoted.Wcid);
                        championsSynthetic.Add(true);
                        championsUplift.Add(uplift.Enabled ? UpliftLevelFor(promoted.Level, championLevel, TrashBand(championLevel).Low) : 0);
                        championsSlotLevels.Add(championLevel);
                    }
                }
            }

            var band = lowBand <= highBand ? new LevelBand(lowBand, highBand) : TrashBand(est.MedianLevel);

            return new WavePick(result, champions, sizing, band, eliteIndex, eliteSynthetic, championsSynthetic, trashUplift, championsUplift,
                trashSlotLevels, championsSlotLevels);
        }

        /// <summary>
        /// One participant drawn uniformly at random, so a slot anchored on it is proportional to who is
        /// present: 9 level 50s and 1 level 275 anchor ~90% of slots at 50 and ~10% at 275 (user directive
        /// 2026-08-16). Empty Levels (a 3-arg estimate, or nobody in range) falls back to the median, which
        /// preserves the pre-directive behaviour exactly.
        /// </summary>
        public static int SampleParticipantLevel(AudienceEstimate est, Random rng)
        {
            if (est.Levels != null && est.Levels.Count > 0)
                return est.Levels[rng.Next(est.Levels.Count)];

            return est.MedianLevel;
        }

        /// <summary>
        /// A participant level as the band arithmetic is allowed to see it: clamped to
        /// <see cref="MaxConsideredLevel"/> (WP-24, owner ruling 2026-08-16). Applied where a sampled level
        /// meets <see cref="TrashBand"/>/<see cref="EliteBand"/> rather than inside
        /// <see cref="SampleParticipantLevel"/>, so <see cref="AudienceEstimate.Levels"/> and the sample
        /// itself stay the raw player levels.
        /// </summary>
        private static int ConsideredLevel(int level)
        {
            return level > MaxConsideredLevel ? MaxConsideredLevel : level;
        }

        /// <summary>
        /// The size half of a pick (TECH-DESIGN 2.15, D6 - pure, no roster and no rng).
        ///
        /// The trash arithmetic is exactly what it was before overflow champions existed - min of the
        /// resolved wave count, the theme cap and the room left under MaxAlive, floored at 1 while there is
        /// any room at all - with the pace bonus folded into the UNCAPPED demand before the clamp. What is
        /// new is that the clamped-away remainder is no longer discarded: every
        /// theme.overflowPerChampion of it buys one role-2 champion, up to
        /// theme.overflowChampionMaxAlive standing at once.
        ///
        /// The champion count deliberately does NOT consult the room: overflow champions are additive above
        /// MaxAlive by design, so a full field still gets them (and a full field is precisely the state that
        /// produces overflow in the first place).
        /// </summary>
        public static WaveSizing SizeWave(SourceThemeDef theme, int participantCount, int currentAlive,
            int quantityBonus, int championsAlive)
        {
            return SizeWave(theme, participantCount, currentAlive, quantityBonus, championsAlive, 1.0);
        }

        /// <summary>
        /// Whether the boss-phase trash cut is in play: only on a kill_boss run (the boss is the objective,
        /// so focus fire is the point) and only while the boss stands. A champion on a kill_count /
        /// destroy_source run does not qualify - trash deaths feed those objectives. Pure.
        /// </summary>
        public static bool BossPhaseApplies(GoalType? goal, bool bossAlive)
        {
            return bossAlive && goal == GoalType.KillBoss;
        }

        /// <summary>
        /// Whether the pace controller is held for this pick: only when the cut applies AND actually cuts
        /// (scale below 1.0), so a multiplier of 1.0 leaves pace exactly as before the feature. Pure.
        /// </summary>
        public static bool ShouldHoldPace(bool bossPhaseApplies, double scale)
        {
            return bossPhaseApplies && scale < 1.0;
        }

        /// <summary>Built-in world_events_boss_phase_trash_multiplier default: a third of the normal pressure.</summary>
        public const double DefaultBossPhaseTrashMultiplier = 0.33;

        /// <summary>Lowest boss-phase trash scale; below this a "reduced" wave would be a rounding artifact.</summary>
        public const double MinBossPhaseTrashMultiplier = 0.05;

        /// <summary>
        /// The tunable's value as the sizing arithmetic may use it: clamped to
        /// [<see cref="MinBossPhaseTrashMultiplier"/>, 1.0]; a non-finite value reads as
        /// <see cref="DefaultBossPhaseTrashMultiplier"/>. 1.0 is "off". Pure.
        /// </summary>
        public static double ResolveBossPhaseTrashMultiplier(double configured)
        {
            if (double.IsNaN(configured) || double.IsInfinity(configured))
                return DefaultBossPhaseTrashMultiplier;

            return Math.Min(1.0, Math.Max(MinBossPhaseTrashMultiplier, configured));
        }

        /// <summary>
        /// world_events_boss_phase_trash_multiplier through PropertyManager, resolved. A read that throws
        /// (a unit test has no shard config) reads as the default.
        /// </summary>
        public static double ReadBossPhaseTrashMultiplier()
        {
            return ReadBossPhaseTrashMultiplier(
                () => PropertyManager.GetDouble("world_events_boss_phase_trash_multiplier", DefaultBossPhaseTrashMultiplier).Item);
        }

        /// <summary>
        /// <see cref="ReadBossPhaseTrashMultiplier()"/> with the property read injected: a delegate that
        /// throws reads as the default, anything else is resolved (clamped / non-finite -> default).
        /// </summary>
        public static double ReadBossPhaseTrashMultiplier(Func<double> read)
        {
            try
            {
                return ResolveBossPhaseTrashMultiplier(read());
            }
            catch (Exception ex)
            {
                log.Error("[WORLDEVENT] could not read world_events_boss_phase_trash_multiplier; falling back to the default", ex);

                return DefaultBossPhaseTrashMultiplier;
            }
        }

        /// <summary>
        /// The MaxAlive ceiling under a boss-phase scale (what <see cref="SizeWave(SourceThemeDef, int, int, int, int, double)"/>
        /// budgets against); 1.0 or a non-finite scale returns the theme's own EffectiveMaxAlive. Pure.
        /// </summary>
        public static int ScaledMaxAlive(SourceThemeDef theme, double trashScale)
        {
            if (theme == null)
                return 0;

            var scale = double.IsFinite(trashScale) ? ResolveBossPhaseTrashMultiplier(trashScale) : 1.0;

            var maxAlive = Math.Max(0, theme.EffectiveMaxAlive);

            return scale < 1.0 ? ScaleCount(maxAlive, scale) : maxAlive;
        }

        /// <summary>
        /// Scales a non-negative count by <paramref name="scale"/>, rounding half away from zero and
        /// keeping a positive count at 1 or more. Pure.
        /// </summary>
        private static int ScaleCount(int count, double scale)
        {
            if (count <= 0)
                return count;

            return Math.Max(1, (int)Math.Round(count * scale, MidpointRounding.AwayFromZero));
        }

        /// <summary>
        /// <see cref="SizeWave(SourceThemeDef, int, int, int, int)"/> under a boss-phase
        /// <paramref name="trashScale"/> (1.0 = unscaled, byte-identical to the five-argument overload; out
        /// of range values are clamped by <see cref="ResolveBossPhaseTrashMultiplier"/>, a non-finite value reads as 1.0
        /// here so a bad caller never shrinks a wave by accident). The scale applies to BOTH the uncapped
        /// demand (pace bonus included, so the overflow shrinks with it) and the MaxAlive CEILING, i.e.
        /// the room is max(0, scaled maxAlive - currentAlive): trash already standing is never culled, it
        /// simply uses up the smaller allowance. A positive demand or ceiling never scales below 1; a
        /// full (scaled) field still yields an empty wave, exactly as an unscaled full field does.
        /// </summary>
        public static WaveSizing SizeWave(SourceThemeDef theme, int participantCount, int currentAlive,
            int quantityBonus, int championsAlive, double trashScale)
        {
            if (theme == null)
                return new WaveSizing(0, 0, 0, 0, 0);

            var scale = double.IsFinite(trashScale) ? ResolveBossPhaseTrashMultiplier(trashScale) : 1.0;

            var maxAlive = ScaledMaxAlive(theme, scale);

            var room = Math.Max(0, maxAlive - Math.Max(0, currentAlive));

            var cap = theme.WaveCount != null ? theme.EffectiveWaveCountCap : 1;

            var raw = (theme.WaveCount != null ? theme.ResolveWaveCountRaw(Math.Max(0, participantCount)) : 1) + Math.Max(0, quantityBonus);

            if (scale < 1.0)
                raw = ScaleCount(raw, scale);

            var ceiling = Math.Max(0, Math.Min(cap, room));

            // Floored at 1 rather than at the theme base: the backstop's job is only to guarantee that a
            // wave with room to land is never empty.
            var trashSize = Math.Min(Math.Max(1, raw), ceiling);

            var overflow = Math.Max(0, raw - trashSize);

            var championCount = 0;

            var perChampion = theme.EffectiveOverflowPerChampion;

            if (perChampion > 0)
            {
                var room4Champions = Math.Max(0, theme.OverflowChampionMaxAlive - Math.Max(0, championsAlive));

                championCount = Math.Max(0, Math.Min(room4Champions, overflow / perChampion));
            }

            return new WaveSizing(raw, ceiling, trashSize, overflow, championCount);
        }

        /// <summary>
        /// The pool an OVERFLOW champion is drawn from: every role-2 member of the roster, else every role-1 member, else EMPTY
        /// (the caller then falls back to <see cref="PromotionPool"/>). Owner ruling 2026-12-20: which monster is drawn does not
        /// depend on the crowd's level - the whole roster is eligible at any audience, and the slot level only scales the draw.
        /// </summary>
        private static List<FamilyMember> ChampionPool(IReadOnlyList<FamilyMember> members)
        {
            var pool = ByRole(members, role: 2);

            if (pool.Count > 0)
                return pool;

            return ByRole(members, role: 1);
        }

        /// <summary>The elite-slot pool: every role-1 member of the roster, else EMPTY (see <see cref="ChampionPool"/>).</summary>
        private static List<FamilyMember> ElitePool(IReadOnlyList<FamilyMember> members)
        {
            return ByRole(members, role: 1);
        }

        /// <summary>
        /// The role-0 promotion pool an elite/champion slot falls back to once <see cref="ElitePool"/>/<see cref="ChampionPool"/>
        /// come back empty: every role-0 member of the roster, promoted with a "Champion "/"Elite " name prefix and extra health
        /// rather than left as plain trash. Role 0 ONLY: a family with no role-0 member returns EMPTY and the caller declines the
        /// slot rather than reaching for another role.
        /// </summary>
        private static List<FamilyMember> PromotionPool(IReadOnlyList<FamilyMember> members)
        {
            return ByRole(members, role: 0);
        }

        /// <summary>Members of the given role, whatever their level.</summary>
        private static List<FamilyMember> ByRole(IReadOnlyList<FamilyMember> members, int role)
        {
            return members.Where(m => m != null && m.Role == role).ToList();
        }

        /// <summary>
        /// The family champion - the once-per-run boss the kill_boss goal and the escalation path both place
        /// (PLAN 1.5, TECH-DESIGN 5.6), in preference order:
        ///   1. the highest-Level role-2 member of the roster;
        ///   2. the highest-Level role-1 member;
        ///   3. the highest-Level role-0 member, promoted (synthetic).
        /// Returns <see cref="ChampionPick.None"/> only when the roster has none of those.
        ///
        /// Owner ruling 2026-12-20: monster selection does not read the crowd's level, so the pool is the WHOLE roster at any
        /// audience; <paramref name="est"/> only sets the slot level the champion is scaled to (<see cref="WithUplift"/>). Level
        /// ties break on the lower wcid, so the pick is stable for a given roster.
        ///
        /// <see cref="NamedBossRole"/> members are filtered out before any of that: a named boss arrives
        /// only when the boss axis asks for it by id, never through the family-champion slot.
        /// </summary>
        public static ChampionPick PickChampion(FamilyDef family, AudienceEstimate est)
        {
            if (family?.Members == null || family.Members.Count == 0)
                return ChampionPick.None;

            var members = family.Members.Where(m => m != null && m.Role != NamedBossRole).ToList();

            if (members.Count == 0)
                return ChampionPick.None;

            var pool = ChampionPool(members);

            if (pool.Count > 0)
                return WithUplift(HighestMember(pool), false, est);

            var promotion = PromotionPool(members);

            if (promotion.Count > 0)
                return WithUplift(HighestMember(promotion), true, est);

            return ChampionPick.None;
        }

        /// <summary>
        /// World Events Hold H5: the finale's last-resort boss, used only when <see cref="PickChampion"/> finds nothing - the
        /// highest-level family member (<see cref="FinaleBossFallbackMember"/>), promoted as a synthetic
        /// champion so the spawner names and buffs it. None only for a family with no eligible member at all. Reads the uplift dials. Ported from DreamWeave #17.
        /// </summary>
        public static ChampionPick PickFinaleBossFallback(FamilyDef family, AudienceEstimate est)
        {
            var member = FinaleBossFallbackMember(family?.Members);

            return member == null ? ChampionPick.None : WithUplift(member, true, est);
        }

        /// <summary>
        /// The pure rule behind <see cref="PickFinaleBossFallback"/>: any member but a named boss, the highest level (then the
        /// lowest wcid) among them. Null when none. Independent of the crowd (owner ruling 2026-12-20).
        /// </summary>
        public static FamilyMember FinaleBossFallbackMember(IEnumerable<FamilyMember> members)
        {
            var eligible = members?.Where(m => m != null && m.Wcid != 0 && m.Role != NamedBossRole).ToList();

            if (eligible == null || eligible.Count == 0)
                return null;

            return HighestMember(eligible);
        }

        /// <summary>
        /// The members of the given role, whatever their level (owner ruling 2026-12-20: which monster is drawn does not depend on
        /// the crowd's level, so there is no band and no nearest-band fall-through here; the slot level only scales the draw).
        ///
        /// Falls back to members of ANY role when the role itself is unrepresented, which is what keeps a wave from coming back
        /// empty for a family whose members were all authored as elites. The fallback excludes <see cref="NamedBossRole"/>:
        /// without that a family whose only authored members are its named boss would put a 10 m boss into a trash wave.
        /// <paramref name="strictRole"/> true (no caller passes it) declines instead of taking the any-role escape.
        /// </summary>
        private static List<FamilyMember> SelectPool(IReadOnlyList<FamilyMember> members, int role, bool strictRole)
        {
            var pool = members.Where(m => m != null && m.Role == role).ToList();

            if (pool.Count == 0 && !strictRole)
                pool = members.Where(m => m != null && m.Role != NamedBossRole).ToList();

            return pool;
        }

        /// <summary>
        /// The champion pick for <paramref name="member"/>, carrying its band uplift level against the p90
        /// slot level (<see cref="WavePick.TrashUplift"/> explains the rule) when the dial is on.
        /// </summary>
        private static ChampionPick WithUplift(FamilyMember member, bool synthetic, AudienceEstimate est)
        {
            var uplift = SanitizeUplift(UpliftDialSource());
            var level = ConsideredLevel(est.P90Level);

            // An audience moved from 400 or below stays on the 400 rules (the finale offset); see AudienceEstimate.MovedFromP90.
            if (MovedFromLegacyAudience(est))
                level = Math.Min(level, LegacyBandCeiling);

            var upliftLevel = uplift.Enabled ? UpliftLevelFor(member.Level, level, TrashBand(level).Low) : 0;

            return new ChampionPick(member.Wcid, synthetic, upliftLevel, level);
        }

        /// <summary>True when <paramref name="est"/> was moved by an offset from a p90 at or below <see cref="LegacyBandCeiling"/>.</summary>
        private static bool MovedFromLegacyAudience(AudienceEstimate est) => est.MovedFromP90 > 0 && est.MovedFromP90 <= LegacyBandCeiling;

        private static FamilyMember HighestMember(List<FamilyMember> members)
        {
            var best = members[0];

            foreach (var member in members)
            {
                if (member.Level > best.Level || (member.Level == best.Level && member.Wcid < best.Wcid))
                    best = member;
            }

            return best;
        }

        /// <summary>
        /// int.MaxValue is excluded because ThreadSafeRandom.Next(int, int) is INCLUSIVE of its upper bound
        /// and computes max + 1 internally, which overflows at int.MaxValue.
        /// </summary>
        private static Random NewRandom()
        {
            return new Random(ThreadSafeRandom.Next(0, int.MaxValue - 1));
        }
    }
}
