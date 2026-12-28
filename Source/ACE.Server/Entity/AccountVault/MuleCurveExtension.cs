using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using ACE.Server.ThreadDungeons;

namespace ACE.Server.Entity.AccountVault
{
    /// <summary>
    /// The Threads extension of the mule level curve (owner ruling 2026-12-19: "all of the curves should extend pretty much
    /// indefinitely using the thread curve beyond where retail data exists").
    ///
    /// WHAT IT DOES. mule-level-curve.tsv carries measured rows up to each column's RETAIL END (the '#@retail-end' header lines
    /// tools/mule-level-curve/derive.py writes: the first whole level at or after the midpoint of the column's last band with data). Above
    /// that level every column the Threads stat curve has an axis for is recomputed here:
    /// <code>
    ///   value(L) = anchor x R(axis, retailEnd, L),   anchor = the table's own value AT the retail end
    /// </code>
    /// where R is <see cref="DungeonStatCurve.Ratio"/> for the matching <see cref="DungeonStatAxis"/>. MaxHealth is the one column that does
    /// not follow its own Threads curve: it follows DamageVal (see <see cref="ExtendHealth"/>, owner ruling 2026-12-19) so hits-to-kill stays
    /// flat past retail data. A ratio, not an additive slope: the
    /// Threads curve IS geometric on every axis (its slopes are ln units per level), and a ratio of 1 at the retail end makes the seam
    /// step-free by construction. On top of the extended rows <see cref="MuleCurveClimb"/> raises the runs the measured data holds flat
    /// (owner ruling 2026-12-23); "measured" below means the value before that layer. Nothing here copies a Threads number: the slopes, the softening above levels 300 and 400 and the magic
    /// defense power law are all read through <see cref="DungeonStatCurve"/>, so a change to it moves the mules with it.
    ///
    /// THE DIALS. The Threads curve takes its softening rates from PropertyManager (dynamic_dungeons_*_curve_rate_*); a PropertyManager
    /// read throws under the unit-test harness and would make a static, lazily parsed table depend on live admin state, so the mule
    /// curve uses the COMPILED DEFAULTS of those dials (<see cref="Dials.Default"/>, which are the same constants the PropertyManager
    /// registrations use). A live /pm change to a Threads dial does not move the mules.
    ///
    /// THE THREADS RUNTIME CAPS, and what is applied. Applied: the softening rates above (defense above 300, melee defense and weapon
    /// attack above 400, damage above the pivot, magic defense frozen above 300), the magic attack skill ceiling
    /// (dynamic_dungeons_magic_attack_skill_cap, 490) and the missile defense skill ceiling (dynamic_dungeons_missile_defense_skill_cap,
    /// 720). A ceiling is a ceiling on the EXTENSION, not a rewrite of retail data: the grown value is held at max(anchor, ceiling),
    /// so a column whose retail value already sits above its ceiling (Caster MagicSkill, 635 against 490) stays flat instead of falling,
    /// and the column never decreases. NOT applied: the Threads health curve (MaxHealth follows
    /// DamageVal instead, <see cref="ExtendHealth"/>), the defense-skill-cap offset and the damage ceiling (both are per-run quantities
    /// measured against the band standard or the player), and the stat-curve pivot of 326 (a roster measurement; the damage softening
    /// instead starts at each column's own retail end, which is where the mule data stops, exactly as the pivot is where the authored
    /// Thread data stops). Integers are clamped at <see cref="int.MaxValue"/>.
    ///
    /// THE BRIDGE (owner ruling 2026-12-19). The archetypes' retail data ends at different levels (Melee 316, Caster 296, Missile 196). An
    /// archetype whose end E is below the latest end G of a column follows the reference archetype's (the one whose data runs to G, Melee)
    /// own growth of that column from E to G: <c>value(L) = value(E) x Ref(L) / Ref(E)</c>, <see cref="Bridge"/>. Past G every
    /// archetype follows Threads from its value at G. A column the reference lacks (Caster MagicSkill) has G = E and keeps the Threads rule
    /// from E. MaxHealth keeps following DamageVal from each archetype's own anchor, so it follows the bridged damage.
    ///
    /// NOT EXTENDED, keeping their derive.py rule: KillXp, DamageVariance (no Threads axis) and SpellTier (capped at 8). The Missile
    /// table's Attack is not extended either: it is regenerated for accuracy parity at EVERY level from the extended rows
    /// (<see cref="ApplyMissileParity"/>), which is what keeps parity (#2740) true past retail data.
    /// </summary>
    internal static class MuleCurveExtension
    {
        /// <summary>The compiled-default dials the extension reads (the same constants the Threads PropertyManager registrations use).</summary>
        internal readonly record struct Dials(
            double DefenseRate, double MagicDefenseRate, double DamageRate, double WeaponAttackRate, double MeleeDefenseRate,
            double MagicAttackCap, double MissileDefenseCap)
        {
            internal static readonly Dials Default = new Dials(
                DungeonPopulationLimits.DefaultDefenseCurveRateAbove375,
                DungeonPopulationLimits.DefaultMagicDefenseCurveRateAbove300,
                DungeonPopulationLimits.DefaultDamageCurveRateAbovePivot,
                DungeonPopulationLimits.DefaultWeaponAttackCurveRateAbove400,
                DungeonPopulationLimits.DefaultMeleeDefenseCurveRateAbove400,
                DungeonPopulationLimits.DefaultMagicAttackSkillCap,
                DungeonPopulationLimits.DefaultMissileDefenseSkillCap);
        }

        /// <summary>One extended column: its TSV name, the Threads axis it follows (null: MaxHealth, which follows DamageVal), and how to read and write it.</summary>
        internal sealed class Column
        {
            internal Column(string name, DungeonStatAxis? axis, Func<MuleCurveRow, long> get, Func<MuleCurveRow, long, MuleCurveRow> with)
            {
                Name = name;
                Axis = axis;
                Get = get;
                With = with;
            }

            internal string Name { get; }

            /// <summary>The Threads axis; null for MaxHealth, which follows the extended DamageVal (<see cref="ExtendHealth"/>).</summary>
            internal DungeonStatAxis? Axis { get; }

            internal Func<MuleCurveRow, long> Get { get; }

            internal Func<MuleCurveRow, long, MuleCurveRow> With { get; }
        }

        /// <summary>The extended columns. Derive.py's THREADS_COLUMNS lists the same names (a test pins the two).</summary>
        internal static readonly Column[] Columns =
        {
            new Column("Strength", DungeonStatAxis.Strength, r => r.Strength, (r, v) => r with { Strength = (int)v }),
            new Column("Endurance", DungeonStatAxis.Endurance, r => r.Endurance, (r, v) => r with { Endurance = (int)v }),
            new Column("Coordination", DungeonStatAxis.Coordination, r => r.Coordination, (r, v) => r with { Coordination = (int)v }),
            new Column("Quickness", DungeonStatAxis.Quickness, r => r.Quickness, (r, v) => r with { Quickness = (int)v }),
            new Column("Focus", DungeonStatAxis.Focus, r => r.Focus, (r, v) => r with { Focus = (int)v }),
            new Column("Self", DungeonStatAxis.Self, r => r.Self, (r, v) => r with { Self = (int)v }),
            new Column("Attack", DungeonStatAxis.WeaponAttack, r => r.Attack, (r, v) => r with { Attack = (int)v }),
            new Column("MeleeDefense", DungeonStatAxis.MeleeDefense, r => r.MeleeDefense, (r, v) => r with { MeleeDefense = (int)v }),
            new Column("MissileDefense", DungeonStatAxis.MissileDefense, r => r.MissileDefense, (r, v) => r with { MissileDefense = (int)v }),
            new Column("MagicDefense", DungeonStatAxis.MagicDefense, r => r.MagicDefense, (r, v) => r with { MagicDefense = (int)v }),
            new Column("MagicSkill", DungeonStatAxis.MagicAttack, r => r.MagicSkill, (r, v) => r with { MagicSkill = (int)v }),
            new Column("MaxHealth", null, r => r.MaxHealth, (r, v) => r with { MaxHealth = (int)v }),
            new Column("ArmorLevel", DungeonStatAxis.Armor, r => r.ArmorLevel, (r, v) => r with { ArmorLevel = (int)v }),
            new Column("DamageVal", DungeonStatAxis.Damage, r => r.DamageVal, (r, v) => r with { DamageVal = (int)v }),
        };

        /// <summary>The header-line prefix derive.py writes: <c>#@retail-end Melee Strength=315 Endurance=295 ...</c>.</summary>
        internal const string RetailEndPrefix = "#@retail-end ";

        /// <summary>The one non-Threads name a '#@retail-end' line may carry (Missile only): Missile KillXp follows Melee KillXp's growth.</summary>
        internal const string KillXpName = "KillXp";

        /// <summary>
        /// The retail end of every extended column, per archetype, from the '#@retail-end' lines of a mule-level-curve.tsv document.
        /// An archetype or column with no entry is not extended (a document without the lines parses to nothing and so extends nothing).
        /// Throws <see cref="FormatException"/> for an unknown archetype or column, a malformed pair or a non-positive level.
        /// </summary>
        internal static Dictionary<MuleArchetype, Dictionary<string, int>> ParseRetailEnds(string text)
        {
            var result = new Dictionary<MuleArchetype, Dictionary<string, int>>();

            foreach (var raw in (text ?? string.Empty).Replace("\r\n", "\n").Split('\n'))
            {
                if (!raw.StartsWith(RetailEndPrefix, StringComparison.Ordinal))
                    continue;

                var parts = raw.Substring(RetailEndPrefix.Length).Split(' ', StringSplitOptions.RemoveEmptyEntries);

                if (parts.Length == 0 || !Enum.TryParse<MuleArchetype>(parts[0], false, out var archetype) || !MuleArchetypeExtensions.TableArchetypes.Contains(archetype))
                    throw new FormatException($"mule-level-curve.tsv: '{raw}' names no table archetype.");

                if (result.ContainsKey(archetype))
                    throw new FormatException($"mule-level-curve.tsv: two #@retail-end lines for {archetype}.");

                var ends = new Dictionary<string, int>();

                foreach (var pair in parts.Skip(1))
                {
                    var kv = pair.Split('=');

                    if (kv.Length != 2 || (kv[0] != KillXpName && Columns.All(c => c.Name != kv[0])) || !int.TryParse(kv[1], NumberStyles.None, CultureInfo.InvariantCulture, out var level) || level < 1)
                        throw new FormatException($"mule-level-curve.tsv: '{pair}' on the {archetype} #@retail-end line is not <extended column>=<level>.");

                    if (!ends.TryAdd(kv[0], level))
                        throw new FormatException($"mule-level-curve.tsv: {kv[0]} appears twice on the {archetype} #@retail-end line.");
                }

                result[archetype] = ends;
            }

            return result;
        }

        /// <summary>
        /// The tables with every extended column recomputed above its retail end, then the held runs climbed (<see cref="MuleCurveClimb"/>,
        /// when <paramref name="climbs"/> is given), then the Missile Attack regenerated for parity.
        /// Returns new arrays; <paramref name="parsed"/> is not modified.
        /// </summary>
        internal static Dictionary<MuleArchetype, MuleCurveRow[]> Extend(
            Dictionary<MuleArchetype, MuleCurveRow[]> parsed, Dictionary<MuleArchetype, Dictionary<string, int>> retailEnds, Dials dials,
            Dictionary<MuleArchetype, Dictionary<string, MuleCurveClimb.Run[]>> climbs = null)
        {
            var result = parsed.ToDictionary(kv => kv.Key, kv => (MuleCurveRow[])kv.Value.Clone());

            foreach (var column in Columns)
            {
                // MaxHealth follows the extended DamageVal and is done after every archetype's other columns (ExtendHealth)
                if (!column.Axis.HasValue)
                    continue;

                // G: the latest retail end of this column across the archetypes, and the archetype that holds it (the REFERENCE: its measured
                // rows run to G). An archetype whose own end E is below G is bridged from E to G by the reference's growth, then follows Threads.
                var latest = LatestEnd(retailEnds, column.Name, out var reference);

                if (latest == 0 || !parsed.TryGetValue(reference, out var referenceRows))
                    continue;

                foreach (var (archetype, ends) in retailEnds)
                {
                    if (!result.TryGetValue(archetype, out var rows) || !ends.TryGetValue(column.Name, out var end) || end >= rows.Length)
                        continue;

                    var anchor = column.Get(rows[end - 1]);
                    var bridgeTo = Math.Min(latest, rows.Length);
                    var from = Math.Max(end, bridgeTo);
                    var atFrom = anchor;

                    for (var level = end + 1; level <= bridgeTo; level++)
                    {
                        atFrom = Bridge(column, anchor, end, level, referenceRows, dials);
                        rows[level - 1] = column.With(rows[level - 1], atFrom);
                    }

                    for (var level = from + 1; level <= rows.Length; level++)
                        rows[level - 1] = column.With(rows[level - 1], Grow(column, atFrom, from, level, dials));
                }
            }

            foreach (var (archetype, ends) in retailEnds)
            {
                if (result.TryGetValue(archetype, out var rows))
                    ExtendHealth(rows, ends);
            }

            ExtendMissileKillXp(result, retailEnds);

            // the climb reads the extended tables and comes before parity, so parity holds on the climbed defences and melee attack
            if (climbs != null)
                result = MuleCurveClimb.Apply(result, retailEnds, climbs);

            if (retailEnds.Count > 0)
                ApplyMissileParity(result);

            return result;
        }

        /// <summary>
        /// The latest retail end of <paramref name="column"/> across the archetypes (G), 0 when none has one, and the archetype that holds it
        /// (<paramref name="reference"/>; the first in table order on a tie). Read from the '#@retail-end' lines, never a constant.
        /// </summary>
        internal static int LatestEnd(Dictionary<MuleArchetype, Dictionary<string, int>> retailEnds, string column, out MuleArchetype reference)
        {
            var latest = 0;
            reference = MuleArchetype.Melee;

            foreach (var archetype in MuleArchetypeExtensions.TableArchetypes)
            {
                if (retailEnds.TryGetValue(archetype, out var ends) && ends.TryGetValue(column, out var end) && end > latest)
                {
                    latest = end;
                    reference = archetype;
                }
            }

            return latest;
        }

        /// <summary>
        /// The bridged value of <paramref name="column"/> at <paramref name="to"/> for an archetype whose retail data ends at
        /// <paramref name="from"/> (E) while the reference archetype's measured data runs on: <c>anchor x Ref(to) / Ref(E)</c> (owner ruling
        /// 2026-12-19, "follow the melee growth until 316, then Threads"). The same column's own ratio, so no step at E. The Threads ceilings
        /// apply as in <see cref="Grow"/> (held at max(anchor, ceiling)). The magic defense follows the reference
        /// to G like every other column ("follow the melee growth until 316"); the Threads freeze above the soften level applies only past
        /// G, in <see cref="Grow"/>. Never below the anchor, at most <see cref="int.MaxValue"/>.
        /// </summary>
        internal static long Bridge(Column column, long anchor, int from, int to, MuleCurveRow[] reference, Dials dials)
        {
            if (anchor <= 0 || to <= from)
                return anchor;

            var referenceAtFrom = column.Get(reference[from - 1]);
            var referenceAtTo = column.Get(reference[to - 1]);

            if (referenceAtFrom <= 0 || referenceAtTo <= referenceAtFrom)
                return anchor;

            var bridged = (long)Math.Min(Math.Round((decimal)anchor * referenceAtTo / referenceAtFrom, MidpointRounding.AwayFromZero), int.MaxValue);
            var ceiling = CeilingOf(column, dials);

            if (ceiling.HasValue)
                bridged = Math.Min(bridged, Math.Max(anchor, ceiling.Value));

            return Math.Max(anchor, bridged);
        }

        /// <summary>
        /// The value of <paramref name="column"/> at <paramref name="to"/> when it is <paramref name="anchor"/> at <paramref name="from"/>: the
        /// anchor scaled by the Threads curve's growth between the two levels, held at the column's ceiling (see the class summary), at
        /// least the anchor, at most <see cref="int.MaxValue"/>.
        /// </summary>
        internal static long Grow(Column column, long anchor, int from, int to, Dials dials)
        {
            if (anchor <= 0 || to <= from)
                return anchor;

            if (!column.Axis.HasValue)
                throw new ArgumentException("MaxHealth has no Threads axis: it follows DamageVal (ExtendHealth).", nameof(column));

            // damagePivot = the column's retail end: the softened damage slope starts where the data stops, the way the Threads pivot does
            var ratio = DungeonStatCurve.Ratio(column.Axis.Value, from, to, dials.DefenseRate, dials.MagicDefenseRate, dials.DamageRate, from,
                dials.WeaponAttackRate, dials.MeleeDefenseRate);

            var grown = (long)Math.Min(DungeonStatCurve.Scale((uint)Math.Min(anchor, uint.MaxValue), ratio), (uint)int.MaxValue);

            var ceiling = CeilingOf(column, dials);

            if (ceiling.HasValue)
                grown = Math.Min(grown, Math.Max(anchor, ceiling.Value));

            return Math.Max(anchor, grown);
        }

        /// <summary>
        /// MaxHealth above the later of its own retail end and DamageVal's: <c>MaxHealth(L) = MaxHealth(A) x DamageVal(L) / DamageVal(A)</c>,
        /// A = max(MaxHealth retail end, DamageVal retail end), with DamageVal already extended. So hits-to-kill (MaxHealth / DamageVal)
        /// stays at its value at the anchor level for every level up to the table's last (owner ruling 2026-12-19: keep hits-to-kill flat
        /// past retail, health following damage). Rows up to A keep the measured values; the ratio is 1 at A, so there is no step at the
        /// seam. Rounded like the other columns, held at <see cref="int.MaxValue"/>, never below the anchor. This is the curve under the
        /// balance layer: the shape (<see cref="MuleBalance.ApplyShape"/>) breaks the flat ratio for Melee and Missile below level 300.
        /// </summary>
        internal static void ExtendHealth(MuleCurveRow[] rows, Dictionary<string, int> ends)
        {
            if (!ends.TryGetValue("MaxHealth", out var healthEnd) || !ends.TryGetValue("DamageVal", out var damageEnd))
                return;

            var anchor = HealthAnchorLevel(healthEnd, damageEnd);

            if (anchor >= rows.Length)
                return;

            var health = (long)rows[anchor - 1].MaxHealth;
            var damage = (long)rows[anchor - 1].DamageVal;

            if (health <= 0 || damage <= 0)
                return;

            for (var level = anchor + 1; level <= rows.Length; level++)
                rows[level - 1] = rows[level - 1] with { MaxHealth = (int)GrowHealth(health, damage, rows[level - 1].DamageVal) };
        }

        /// <summary>
        /// Missile KillXp above its retail end: <c>Missile(L) = Missile(end) x Melee(L) / Melee(end)</c>, so the flat 1500000 tail grows with the
        /// Melee table's own KillXp column (owner ruling 2026-12-19, review finding F4). Melee and Caster KillXp keep derive.py's tail. No step at
        /// the seam; never below the anchor; held at <see cref="long.MaxValue"/>.
        /// </summary>
        internal static void ExtendMissileKillXp(Dictionary<MuleArchetype, MuleCurveRow[]> tables, Dictionary<MuleArchetype, Dictionary<string, int>> retailEnds)
        {
            if (!retailEnds.TryGetValue(MuleArchetype.Missile, out var ends) || !ends.TryGetValue(KillXpName, out var end)
                || !tables.TryGetValue(MuleArchetype.Missile, out var missile) || !tables.TryGetValue(MuleArchetype.Melee, out var melee)
                || end >= missile.Length || end >= melee.Length)
                return;

            var anchor = missile[end - 1].KillXp;
            var meleeAnchor = melee[end - 1].KillXp;

            if (anchor <= 0 || meleeAnchor <= 0)
                return;

            for (var level = end + 1; level <= missile.Length && level <= melee.Length; level++)
            {
                var grown = Math.Round((decimal)anchor * melee[level - 1].KillXp / meleeAnchor, MidpointRounding.AwayFromZero);

                missile[level - 1] = missile[level - 1] with { KillXp = (long)Math.Max(anchor, Math.Min(grown, long.MaxValue)) };
            }
        }

        /// <summary>The level the health extension anchors at: the later of the two columns' retail ends.</summary>
        internal static int HealthAnchorLevel(int healthEnd, int damageEnd) => Math.Max(healthEnd, damageEnd);

        /// <summary>The health that keeps the anchor's hits-to-kill when damage has gone from <paramref name="anchorDamage"/> to <paramref name="damage"/>.</summary>
        internal static long GrowHealth(long anchorHealth, long anchorDamage, long damage)
        {
            if (anchorHealth <= 0 || anchorDamage <= 0 || damage <= anchorDamage)
                return anchorHealth;

            var grown = Math.Min(DungeonStatCurve.Scale((uint)Math.Min(anchorHealth, uint.MaxValue), damage / (double)anchorDamage), (uint)int.MaxValue);

            return Math.Max(anchorHealth, grown);
        }

        /// <summary>The Threads runtime ceiling that applies to a column's extension, or null.</summary>
        internal static long? CeilingOf(Column column, Dials dials)
        {
            switch (column.Axis)
            {
                case DungeonStatAxis.MagicAttack:
                    return DungeonCombatNormalizer.MagicAttackCeilingFor(DungeonCombatNormalizer.SanitizeMagicAttackSkillCap(dials.MagicAttackCap));
                case DungeonStatAxis.MissileDefense:
                    return DungeonCombatNormalizer.MissileDefenseCeilingFor(DungeonCombatNormalizer.SanitizeMissileDefenseSkillCap(dials.MissileDefenseCap));
                default:
                    return null;
            }
        }

        /// <summary>
        /// Missile.Attack = MissileDefenseRef + (Melee.Attack - MeleeDefenseRef) at every level, from the tables as they stand (derive.py
        /// apply_missile_parity, the same rule): a missile mule's hit chance against the median missile defence equals a melee mule's
        /// against the median melee defence. At a level nothing was extended the result equals the committed value.
        /// </summary>
        internal static void ApplyMissileParity(Dictionary<MuleArchetype, MuleCurveRow[]> tables)
        {
            var melee = tables[MuleArchetype.Melee];
            var missile = tables[MuleArchetype.Missile];
            var caster = tables[MuleArchetype.Caster];

            for (var i = 0; i < missile.Length; i++)
            {
                var meleeRef = Median(melee[i].MeleeDefense, missile[i].MeleeDefense, caster[i].MeleeDefense);
                var missileRef = Median(melee[i].MissileDefense, missile[i].MissileDefense, caster[i].MissileDefense);

                missile[i] = missile[i] with { Attack = Math.Max(1, missileRef + melee[i].Attack - meleeRef) };
            }
        }

        private static int Median(int a, int b, int c) => Math.Max(Math.Min(a, b), Math.Min(Math.Max(a, b), c));
    }
}
