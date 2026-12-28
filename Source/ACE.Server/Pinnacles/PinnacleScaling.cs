using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Database;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.ThreadDungeons;
using ACE.Server.WorldEvents;
using ACE.Server.WorldObjects;

using log4net;

namespace ACE.Server.Pinnacles
{
    /// <summary>
    /// Scales one freshly constructed encounter creature to the Knot's level (section 7 Q2), with the existing
    /// Threads / World Events band-uplift machinery and NO new formula. The reusable entry point is
    /// <see cref="BandUplift.Apply"/> (level floor, skill medians, body-part ratio) against the band standard
    /// <see cref="WorldEventBandMemo.StandardFor"/> computes for that level, then the band-median health floor
    /// (<see cref="WorldEventSpawner.HealthFloorTarget"/> / <see cref="WorldEventSpawner.ApplyHealth"/>): the same
    /// sequence <c>WorldEventSpawner.ApplyBandUplift</c> runs (an internal static method there) - but only with its Threads steps
    /// off (world_events_threads_uplift: spell tier, attributes, skill top-up, exact health write) and against the
    /// plain StandardFor (Pinnacles never read the World Events stat curve). Threads itself has no
    /// stand-alone per-creature entry point (its scaling is interleaved with a whole-run plan inside
    /// ThreadDungeonSpawner.TryPlaceOnce).
    ///
    /// That uplift is UPWARD-ONLY. The TIER step that follows it (<see cref="PinnacleTier"/>, ApplyTier) is two-way:
    /// health is SET to a multiple of the Threads health curve T(L) and the level is SET, and a Boss or Head also takes
    /// the Threads boss normalization and boss ratings. No Threads name prefixes, XP pricing, group factors or
    /// combat-trait strip. Call it BEFORE EnterWorld. Never throws: a failure is logged and the creature spawns with
    /// whatever was written before the failure.
    /// </summary>
    public static class PinnacleScaling
    {
        private static readonly ILog log = LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        /// <summary>
        /// The high edge of the band Pinnacles sample. Pinnacle bands stay capped at the retail level (275);
        /// World Events band edges follow <see cref="WorldEventRosterSelector.BandCeilingFor"/> (400 for a slot level at or below 400,
        /// <see cref="WorldEventRosterSelector.MaxConsideredLevel"/> 600 above it).
        /// </summary>
        internal const int BandHighEdge = 275;

        /// <summary>
        /// WorldEventBandMemo is documented world-thread-only (unlocked Dictionary writes), but a fight spawns from its
        /// landblock thread under the parallel landblock tick and an entry warms it from a player thread. Every memo
        /// call goes through this one gate; BandUplift.Apply (the creature write) stays outside it.
        /// </summary>
        private static readonly object MemoGate = new object();

        /// <summary>
        /// Builds (and memoizes) the band standard and median health for <paramref name="knotLevel"/> under the gate.
        /// Called at entry, on the player thread, so the DB reads behind the profiles stay off the fight tick.
        /// Never throws.
        /// </summary>
        public static void Warm(int knotLevel, PinnacleScalingOptions options = null)
        {
            if (knotLevel <= 0)
                return;

            try
            {
                BandFor(knotLevel);

                if (UsesThreadsCurve(knotLevel, options))
                    ThreadsCurveStandardFor(knotLevel);
            }
            catch (Exception ex)
            {
                log.Error($"[PINNACLE] could not warm the band memo for knot level {knotLevel}", ex);
            }
        }

        // ================================================================ the Threads-curve standard (options only)

        /// <summary>
        /// True when <paramref name="options"/> asks for the Threads curve and <paramref name="knotLevel"/> is above
        /// <see cref="BandHighEdge"/>. Always false for null options (every Pinnacle call). Pure.
        /// </summary>
        internal static bool UsesThreadsCurve(int knotLevel, PinnacleScalingOptions options)
            => options != null && options.ThreadsCurveAboveBandEdge && knotLevel > BandHighEdge;

        /// <summary>
        /// The standard the scaling uses: <paramref name="bandStandard"/> (the Pinnacle band, the SAME object) unless
        /// <see cref="UsesThreadsCurve"/>, in which case <paramref name="threadsCurve"/>'s standard at the level - falling back
        /// to the band standard when the curve has nothing (null or empty). <paramref name="threadsCurve"/> is never invoked
        /// when the curve does not apply. Pure over the delegate.
        /// </summary>
        internal static DungeonBandStandard SelectStandard(int knotLevel, PinnacleScalingOptions options, DungeonBandStandard bandStandard,
            Func<int, DungeonBandStandard> threadsCurve)
        {
            if (!UsesThreadsCurve(knotLevel, options) || threadsCurve == null)
                return bandStandard;

            var curve = threadsCurve(knotLevel);

            return curve == null || curve.IsEmpty ? bandStandard : curve;
        }

        private static readonly ThreadsCurveMemo CurveMemo = new ThreadsCurveMemo();

        /// <summary>
        /// The Threads standard at <paramref name="knotLevel"/> exactly as a solo Threads run derives it
        /// (DungeonPopulationBuilder.ThreadsStandardAt over the live dynamic_dungeons_* dials, the live species tables and the
        /// Threads profile reader: the inputs ThreadBaseline.Live uses), memoized per (level, dials) by <see cref="ThreadsCurveMemo"/>
        /// under the same gate as the band memo. Each tables generation shares one ThreadPlanMemo, so the pivot measurement
        /// every level above the pivot carries is taken once. Null when it cannot be built (logged once per call);
        /// SelectStandard then keeps the band standard.
        /// </summary>
        private static DungeonBandStandard ThreadsCurveStandardFor(int knotLevel)
        {
            try
            {
                var tables = WorldEventHooks.Store?.SpeciesTables;

                if (tables == null)
                    return null;

                var limits = ThreadDungeonSpawner.ReadLimits(GroupScaling.Solo);

                lock (MemoGate)
                {
                    return CurveMemo.Get(knotLevel, ThreadBaseline.DialsKey(limits), tables,
                        () => ThreadPlanMemo.Scratch(ThreadDungeonSpawner.LiveLevelOf, ThreadDungeonSpawner.LiveProfileOf, null, null),
                        planMemo => DungeonPopulationBuilder.ThreadsStandardAt(knotLevel, limits, tables, ThreadDungeonSpawner.LiveLevelOf, ThreadDungeonSpawner.LiveProfileOf, planMemo));
                }
            }
            catch (Exception ex)
            {
                log.Error($"[PINNACLE] could not build the Threads curve standard for level {knotLevel}; the band standard is used", ex);
                return null;
            }
        }

        private static (DungeonBandStandard Standard, uint Median) BandFor(int knotLevel)
        {
            var tables = WorldEventHooks.Store?.SpeciesTables;
            var (low, high) = WorldEventRosterSelector.EffectiveTrashMultipliers();
            var dials = WorldEventRosterSelector.CurrentUpliftDials();

            lock (MemoGate)
            {
                var standard = WorldEventBandMemo.StandardFor(tables, knotLevel, low, high, dials.LowFloor, LiveProfileOf, BandHighEdge);
                var median = WorldEventBandMemo.MedianHealthFor(tables, knotLevel, low, high, LiveProfileOf, BandHighEdge);
                return (standard, median);
            }
        }

        /// <summary>
        /// The level to record as the creature's LootGateLevel: its AUTHORED level when the uplift will raise it, else
        /// null (leave it). Rare-drop eligibility reads the authored level (the World Events rule), so a Pinnacle corpse
        /// never rolls a rare off the Knot level; the reward is the cache. Pure.
        /// </summary>
        internal static int? LootGateFor(int? currentLevel, int knotLevel)
            => BandUplift.LevelFloor(currentLevel, knotLevel).HasValue ? currentLevel ?? 0 : (int?)null;

        // ================================================================ tiers (E2)

        /// <summary>Elite max health = this x the Threads health curve T(L) (owner ruling: a 1.5x boost; Threads Elite has no stat tier).</summary>
        public const double EliteHealthCurveMultiplier = 1.5;

        /// <summary>Boss max health = this x T(L).</summary>
        public const double BossHealthCurveMultiplier = 3.0;

        /// <summary>Head max health = this x the Boss health (so 4.5 x T(L)); its damage stays the Boss's.</summary>
        public const double HeadHealthOverBossMultiplier = 1.5;

        /// <summary>
        /// The Boss / Head DamageRating, SET after the authored ratings are zeroed: the figure the Threads spawner gives a
        /// normalized boss over a pack with no ratings of its own (DungeonPopulationLimits.DefaultBossDamageRatingFloor).
        /// Own literal so a Threads retune does not move it silently; PinnacleScalingTests pins the two equal.
        /// </summary>
        public const int BossDamageRating = 30;

        /// <summary>The Boss / Head DamageResistRating (DungeonPopulationLimits.DefaultBossDamageResistFloor), same rule.</summary>
        public const int BossDamageResistRating = 15;

        /// <summary>The tier's multiple of T(L). Pure.</summary>
        internal static double TierHealthFactor(PinnacleTier tier)
            => tier switch
            {
                PinnacleTier.Elite => EliteHealthCurveMultiplier,
                PinnacleTier.Boss => BossHealthCurveMultiplier,
                _ => BossHealthCurveMultiplier * HeadHealthOverBossMultiplier,
            };

        /// <summary>
        /// A script's per-wcid health multiplier (PinnacleScriptData.HealthMultipliers) as the scaling uses it: a positive,
        /// finite value as given, anything else (0, negative, NaN, infinity) 1.0, so a bad data row can never zero or blow
        /// up a creature's health. Pure.
        /// </summary>
        internal static double SanitizeHealthMultiplier(double healthMultiplier)
            => double.IsFinite(healthMultiplier) && healthMultiplier > 0 ? healthMultiplier : 1.0;

        /// <summary>
        /// The tier's max health at <paramref name="knotLevel"/>: TierHealthFactor x DungeonHealthCurve.Target (which
        /// sanitizes the anchors and the top level itself) x <paramref name="healthMultiplier"/> (SanitizeHealthMultiplier),
        /// rounded, in [1, int.MaxValue]; 0 ("leave it") at a level of 0 or below. Two-way: may be lower than authored. Pure.
        /// </summary>
        internal static uint TierHealth(PinnacleTier tier, int knotLevel, double anchorLow, double anchorHigh, long topLevel, double healthMultiplier = 1.0)
        {
            if (knotLevel <= 0)
                return 0;

            var curve = DungeonHealthCurve.Target(knotLevel, anchorLow, anchorHigh, topLevel);

            if (!(curve > 0))
                return 0;

            return (uint)Math.Clamp(Math.Round(curve * TierHealthFactor(tier) * SanitizeHealthMultiplier(healthMultiplier)), 1, int.MaxValue);
        }

        /// <summary>
        /// The tier's level: Elite = the Knot level; Boss and Head = the Threads boss stamp max(ceil(L x 1.10), L + 1)
        /// (DungeonPopulationBuilder's margin, with its 1e-9 guard so 100 x 1.10 reads 110, not 111). Pure.
        /// </summary>
        internal static int TierLevel(PinnacleTier tier, int knotLevel)
        {
            if (tier == PinnacleTier.Elite)
                return knotLevel;

            var stamped = Math.Ceiling(knotLevel * DungeonPopulationLimits.DefaultBossLevelMargin - 1e-9);

            return (int)Math.Clamp(Math.Max(stamped, knotLevel + 1.0), 1, int.MaxValue);
        }

        /// <summary>
        /// The synthetic plan DungeonCreatureNormalizer.NormalizeBoss reads: ONLY BandStandard, BossOffenseBandRatio and
        /// BossDefenseBandRatio (PinnacleScalingTests pins that set against the normalizer's source, so a Threads change
        /// that starts reading another field fails a test instead of reading a default here). Threads default ratios.
        /// </summary>
        internal static DungeonSpawnPlan BossPlan(DungeonBandStandard standard)
            => BossPlan(standard, DungeonPopulationLimits.DefaultBossOffenseBandRatio, DungeonPopulationLimits.DefaultBossDefenseBandRatio);

        /// <summary>
        /// <see cref="BossPlan(DungeonBandStandard)"/> with explicit band ratios (PinnacleScalingOptions); a ratio that is not a
        /// positive finite number reads as the Threads default 1.0. Pure.
        /// </summary>
        internal static DungeonSpawnPlan BossPlan(DungeonBandStandard standard, double offenseRatio, double defenseRatio)
            => new DungeonSpawnPlan
            {
                BandStandard = standard ?? DungeonBandStandard.Empty,
                BossOffenseBandRatio = SanitizeBandRatio(offenseRatio, DungeonPopulationLimits.DefaultBossOffenseBandRatio),
                BossDefenseBandRatio = SanitizeBandRatio(defenseRatio, DungeonPopulationLimits.DefaultBossDefenseBandRatio),
            };

        /// <summary>A band ratio as the boss plan uses it: positive and finite as given, anything else <paramref name="fallback"/>. Pure.</summary>
        internal static double SanitizeBandRatio(double ratio, double fallback)
            => double.IsFinite(ratio) && ratio > 0 ? ratio : fallback;

        /// <summary>
        /// The tier step, after the band uplift and weapon scaling. Boss / Head: NormalizeBossAttributes (the six attributes
        /// SET to the band medians, as the Threads spawner does before its health block), NormalizeBoss (skills, body
        /// parts, regen, weapons SET to the band standard), authored ratings zeroed, then the Boss ratings. Every tier:
        /// Level set to TierLevel, max health SET (two-way) to TierHealth through WorldEventSpawner.ApplyHealth, LAST, so
        /// the Endurance write above cannot move it (ApplyHealth measures its delta against the live MaxValue). Returns a
        /// short description for the log line. The boss band ratios come from <paramref name="options"/> (null: the Threads
        /// defaults, 1.0 and 1.0, exactly as before the options existed).
        /// </summary>
        internal static string ApplyTier(Creature creature, int knotLevel, PinnacleTier tier, DungeonBandStandard standard, (double Low, double High, long Top) dials,
            double healthMultiplier = 1.0, PinnacleScalingOptions options = null)
        {
            var notes = new List<string>();

            if (tier != PinnacleTier.Elite)
            {
                var plan = options == null ? BossPlan(standard) : BossPlan(standard, options.BossOffenseBandRatio, options.BossDefenseBandRatio);
                var attributesSet = DungeonCreatureNormalizer.NormalizeBossAttributes(creature, plan);
                var (skillsSet, partsChanged, regenSet, weaponsChanged) = DungeonCreatureNormalizer.NormalizeBoss(creature, plan);
                var zeroed = DungeonCreatureNormalizer.ZeroBossRatings(creature);

                creature.DamageRating = BossDamageRating;
                creature.DamageResistRating = BossDamageResistRating;

                notes.Add($"boss normalize {attributesSet} attribute(s) {skillsSet} skill(s) {partsChanged} part(s) {weaponsChanged} weapon(s) regen {(regenSet ? "set" : "authored")}, " +
                          $"{zeroed} rating(s) zeroed, dr {BossDamageRating} drr {BossDamageResistRating}" +
                          (options == null ? "" : $", band ratios {plan.BossOffenseBandRatio:0.###}/{plan.BossDefenseBandRatio:0.###}"));
            }

            creature.Level = TierLevel(tier, knotLevel);

            // Owner ruling 2026-10-20: Pinnacle tiers ALWAYS use the curve; the Threads master switch dynamic_dungeons_health_curve is not read.
            var health = TierHealth(tier, knotLevel, dials.Low, dials.High, dials.Top, healthMultiplier);

            if (health > 0 && WorldEventSpawner.ApplyHealth(creature, (int)health))
                log.Warn($"[PINNACLE] wcid {creature.WeenieClassId} {tier} health target {health} unreachable; StartingValue clamped to 1 (MaxValue={creature.Health.MaxValue})");

            notes.Add($"level {creature.Level}, health {(health > 0 ? health.ToString() : "unchanged")}" +
                      (SanitizeHealthMultiplier(healthMultiplier) != 1.0 ? $" (x{SanitizeHealthMultiplier(healthMultiplier):0.###})" : ""));

            return string.Join("; ", notes);
        }

        /// <summary>
        /// Returns true when the scaling ran (even if the band had nothing to measure). <paramref name="knotLevel"/> 0 or
        /// below: nothing at all, the creature spawns as authored. <paramref name="options"/> null (every Pinnacle call) is the
        /// Pinnacle scaling exactly; the Drift Tiers pass their tier's options (PinnacleScalingOptions).
        /// </summary>
        public static bool Apply(Creature creature, int knotLevel, PinnacleTier tier, double healthMultiplier = 1.0, PinnacleScalingOptions options = null)
        {
            if (creature == null || knotLevel <= 0)
                return false;

            try
            {
                var (bandStandard, median) = BandFor(knotLevel);
                var standard = SelectStandard(knotLevel, options, bandStandard, ThreadsCurveStandardFor);
                var authoredLevel = creature.Level ?? 0;

                var notes = ApplyScaled(creature, knotLevel, tier, standard, median, PinnacleTunables.HealthCurveDials(), healthMultiplier, options,
                    CeilingsFor(options, LiveThreadsCeilings));

                // The Pinnacle line is origin/master's text exactly; the Drift-only notes ride inside notes and after it.
                log.Info($"[PINNACLE] scaled wcid {creature.WeenieClassId} to knot level {knotLevel} as {tier} (authored {authoredLevel}): {notes}" +
                         (ReferenceEquals(standard, bandStandard) ? "" : " (Threads curve standard)"));

                return true;
            }
            catch (Exception ex)
            {
                log.Error($"[PINNACLE] could not scale wcid {creature.WeenieClassId} to knot level {knotLevel}", ex);
                return false;
            }
        }

        /// <summary>
        /// Everything <see cref="Apply"/> does once the standard and the band median health are chosen (the test seam: no memo,
        /// no settings read). Order: loot gate, the body ratio measured BEFORE the uplift, BandUplift.Apply, the Elite attribute
        /// raise (options only), the wielded weapons (capped at the standard's max hit), the median health floor, then the tier
        /// step's two-way SETs. Returns the log text.
        /// </summary>
        internal static string ApplyScaled(Creature creature, int knotLevel, PinnacleTier tier, DungeonBandStandard standard, uint median,
            (double Low, double High, long Top) dials, double healthMultiplier, PinnacleScalingOptions options, ThreadsCeilings? ceilings = null)
        {
            // Rare eligibility reads the AUTHORED level: recorded BEFORE Apply raises Level.
            var gate = LootGateFor(creature.Level, knotLevel);

            if (gate.HasValue)
                creature.LootGateLevel = gate.Value;

            // C6: the body-part damage ratio BandUplift.Apply is about to use, measured BEFORE it rewrites the parts
            var damageRatio = standard == null || standard.IsEmpty ? 1.0 : BodyDamageRatio(creature.Biota?.PropertiesBodyPart, standard.MaxBodyDamage);

            var (skillsRaised, partsScaled) = BandUplift.Apply(creature, knotLevel, standard);

            // Options only (Drift Tiers): the Threads uplift's attribute step, before the health writes below (Endurance feeds max health).
            var attributesRaised = tier == PinnacleTier.Elite && options != null && options.EliteRaiseAttributes ? BandUplift.RaiseAttributes(creature, standard) : 0;

            var weaponsScaled = ScaleWieldedWeapons(creature, damageRatio, standard == null || standard.IsEmpty ? 0u : standard.MaxBodyDamage);
            var floorTarget = WorldEventSpawner.HealthFloorTarget(creature.Health.MaxValue, median);

            if (floorTarget > 0)
                WorldEventSpawner.ApplyHealth(creature, (int)Math.Min(floorTarget, (uint)int.MaxValue));

            // AFTER the uplift, the weapon scaling and the floor: the tier's two-way SETs are what stand.
            var tierNotes = ApplyTier(creature, knotLevel, tier, standard, dials, healthMultiplier, options);

            // Options only (Drift Tiers): the Threads runtime ceilings LAST, after every step that can raise a skill (the uplift,
            // the attribute raise, the boss normalization), the same placement the Threads spawner gives them. Read-time clamps.
            var ceilingNotes = ceilings.HasValue ? ceilings.Value.Apply(creature, tier, standard) : "";

            return $"{skillsRaised} skill(s) raised, {partsScaled} body part(s) scaled, " +
                   (options != null && options.EliteRaiseAttributes && tier == PinnacleTier.Elite ? $"{attributesRaised} attribute(s) raised, " : "") +
                   $"{weaponsScaled} weapon(s) scaled x{damageRatio:0.###}, health floor {(floorTarget > 0 ? floorTarget.ToString() : "none")}; {tierNotes}" +
                   ceilingNotes +
                   (standard == null || standard.IsEmpty ? " (no band standard)" : "");
        }

        /// <summary>
        /// The Threads ceilings a call applies: none (null) without options (every Pinnacle) or with the dial off; otherwise
        /// <paramref name="live"/>'s, read only then. Pure over the delegate.
        /// </summary>
        internal static ThreadsCeilings? CeilingsFor(PinnacleScalingOptions options, Func<ThreadsCeilings> live)
            => options != null && options.ApplyThreadsCeilings ? live() : (ThreadsCeilings?)null;

        private static readonly ThreadsCeilingsMemo CeilingsMemo = new ThreadsCeilingsMemo();

        /// <summary>Test seams: the raw dial read and the full read behind <see cref="LiveThreadsCeilings"/>.</summary>
        internal static Func<ThreadsCeilingDials> ReadCeilingDials = PinnacleTunables.ThreadsCeilingDials;
        internal static Func<ThreadsCeilings> ReadThreadsCeilings = () => ThreadsCeilings.From(ThreadDungeonSpawner.ReadLimits(GroupScaling.Solo));

        /// <summary>
        /// The Threads ceilings as the live Threads dials configure them (ThreadDungeonSpawner.ReadLimits, solo), through
        /// <see cref="ThreadsCeilings.From"/>, memoized on the four raw dials (<see cref="ThreadsCeilingsMemo"/>), so the full
        /// read runs once per dial change rather than once per creature. Falls back to the Threads compiled defaults when the
        /// dials cannot be read; the failure is logged once and never cached, so the next spawn retries.
        /// </summary>
        internal static ThreadsCeilings LiveThreadsCeilings()
            => CeilingsMemo.Get(ReadCeilingDials, ReadThreadsCeilings,
                ex => log.Warn($"[PINNACLE] could not read the Threads ceiling dials; using the Threads defaults until a read succeeds: {ex.Message}"));

        /// <summary>
        /// The ratio <see cref="BandUplift.ApplyBodyPartUplift"/> scales body-part damage by: the creature's own maximum
        /// part DVal against the band standard's, upward only (<see cref="BandUplift.UpliftRatio"/>). Read BEFORE the
        /// uplift rewrites the parts. Pure.
        /// </summary>
        internal static double BodyDamageRatio(IDictionary<CombatBodyPart, PropertiesBodyPart> parts, uint standardMaxDamage)
        {
            var ownMax = 0;

            if (parts != null)
                foreach (var kvp in parts)
                    if (kvp.Value != null && kvp.Value.DVal > ownMax)
                        ownMax = kvp.Value.DVal;

            return BandUplift.UpliftRatio(ownMax, standardMaxDamage);
        }

        /// <summary>A wielded weapon's Damage after the body-part ratio, uncapped: never lowered (<see cref="BandUplift.ScaleBodyValue"/>). Pure.</summary>
        internal static int ScaledWeaponDamage(int damage, double ratio) => ScaledWeaponDamage(damage, ratio, 0);

        /// <summary>
        /// A wielded weapon's Damage after the body-part ratio, capped at <paramref name="cap"/> (the standard's max hit for this
        /// weapon, <see cref="WeaponDamageCap"/>; 0 = no cap). The ratio never lowers a value (<see cref="BandUplift.ScaleBodyValue"/>)
        /// and the cap never does either: a scaled value above the cap lands ON the cap, and an authored value already above the
        /// cap is kept as authored. Owner ruling 2026-12-01: a creature with near-zero body damage (fists of 5) wielding a real
        /// weapon got the whole fist ratio on the weapon (x169 on a Khopesh 40, 6,752 a hit). Pure.
        /// </summary>
        internal static int ScaledWeaponDamage(int damage, double ratio, int cap)
        {
            var next = BandUplift.ScaleBodyValue(damage, ratio);

            if (cap > 0 && next > cap)
                next = Math.Max(damage, cap);

            return next;
        }

        /// <summary>
        /// The standard's max hit expressed as a weapon's Damage: the standard's MaxBodyDamage over the weapon's DamageMod (a
        /// non-positive or non-finite mod reads as 1.0), rounded away from zero, at least 1 - the same figure the boss
        /// normalization SETS a boss weapon to (DungeonCombatNormalizer.WeaponDamageTarget at ratio 1.0). 0 (no cap) for no
        /// standard. Pure.
        /// </summary>
        internal static int WeaponDamageCap(uint standardMaxDamage, double damageMod)
        {
            if (standardMaxDamage == 0)
                return 0;

            var mod = double.IsFinite(damageMod) && damageMod > 0 ? damageMod : 1.0;

            return (int)Math.Clamp(Math.Round(standardMaxDamage / mod, MidpointRounding.AwayFromZero), 1, int.MaxValue);
        }

        /// <summary>
        /// C6: a wielded weapon's Damage REPLACES the body part's DVal on the monster damage path, so a weapon-wielder
        /// keeps its authored hit unless the weapon climbs by the same ratio as the parts - up to the standard's max hit
        /// (<see cref="WeaponDamageCap"/>; ammunition reads its launcher's DamageMod, as NormalizeBossWeapons does). Same item
        /// set and launcher exclusion as ReachUpStamp / DungeonCreatureNormalizer.NormalizeBossWeapons (a launcher contributes
        /// only its DamageMod to its ammunition). Per instance: every wielded item has its own biota, the weenie is never
        /// touched. Returns how many items were rewritten.
        /// </summary>
        internal static int ScaleWieldedWeapons(Creature creature, double ratio, uint standardMaxDamage)
        {
            if (!(ratio > 1.0))
                return 0;

            var items = creature.EquippedObjects.Values.Concat(creature.Inventory.Values).Where(i => i != null).Distinct().ToList();
            var launcher = items.FirstOrDefault(i => i is MissileLauncher);
            var scaled = 0;

            foreach (var item in items)
            {
                if (item is MissileLauncher)
                    continue;

                var damage = item.GetProperty(PropertyInt.Damage) ?? 0;
                var modSource = item.WeenieType == WeenieType.Ammunition ? launcher : item;
                var cap = WeaponDamageCap(standardMaxDamage, modSource?.GetProperty(PropertyFloat.DamageMod) ?? 1.0);
                var next = ScaledWeaponDamage(damage, ratio, cap);

                if (next == damage)
                    continue;

                item.SetProperty(PropertyInt.Damage, next);
                scaled++;
            }

            return scaled;
        }

        private static DungeonStatProfile LiveProfileOf(uint wcid)
            => DungeonStatProfile.FromWeenie(DatabaseManager.World.GetCachedWeenie(wcid));
    }
}
