using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace ACE.Server.Entity.AccountVault
{
    /// <summary>
    /// The archetypes a fighting mule fights as (Fighting Mules spec rule 18). The first three are the enemy archetypes the level curve
    /// carries a table for; the two hybrids (a donor that casts AND physically attacks, the way a wild one does) have no table of their
    /// own and read TWO: the CASTER table for their body and spells (<see cref="MuleArchetypeExtensions.TableOf"/>, the population the
    /// curve derivation measured wild hybrids into), and the physical archetype's table for the physical attack
    /// (<see cref="MuleArchetypeExtensions.PhysicalTableOf"/>: Melee for a MeleeCaster, Missile for a MissileCaster; owner ruling 2026-12-19,
    /// "use the physical row for their attacks").
    /// </summary>
    public enum MuleArchetype
    {
        Melee,
        Missile,
        Caster,
        /// <summary>Offensive spells and a physical melee attack: a Caster's stats, a melee form's body, weapon and stance.</summary>
        MeleeCaster,
        /// <summary>Offensive spells and a launcher: a Caster's stats, a missile form's launcher, ammunition and stance.</summary>
        MissileCaster,
    }

    /// <summary>What an archetype is made of: which curve table it reads, and which halves (magic, melee, missile) it carries.</summary>
    public static class MuleArchetypeExtensions
    {
        /// <summary>The archetypes that carry a table in the curve file, in the order the file lists them.</summary>
        internal static readonly MuleArchetype[] TableArchetypes = { MuleArchetype.Melee, MuleArchetype.Missile, MuleArchetype.Caster };

        /// <summary>The archetype whose curve table supplies this one's numbers: itself, except a hybrid, which reads the Caster table.</summary>
        public static MuleArchetype TableOf(this MuleArchetype archetype) =>
            archetype == MuleArchetype.MeleeCaster || archetype == MuleArchetype.MissileCaster ? MuleArchetype.Caster : archetype;

        /// <summary>
        /// The archetype whose curve table supplies this one's PHYSICAL attack (its attack skill and per-hit damage): itself, except a
        /// MeleeCaster, which swings on the Melee table, and a MissileCaster, which shoots on the Missile table. Spells, body, defences and
        /// attributes stay on <see cref="TableOf"/>.
        /// </summary>
        public static MuleArchetype PhysicalTableOf(this MuleArchetype archetype) =>
            archetype == MuleArchetype.MeleeCaster ? MuleArchetype.Melee : archetype == MuleArchetype.MissileCaster ? MuleArchetype.Missile : archetype;

        /// <summary>True for MeleeCaster and MissileCaster.</summary>
        public static bool IsHybrid(this MuleArchetype archetype) => archetype == MuleArchetype.MeleeCaster || archetype == MuleArchetype.MissileCaster;

        /// <summary>True when the mule casts offensive spells: Caster and both hybrids.</summary>
        public static bool CastsSpells(this MuleArchetype archetype) => archetype == MuleArchetype.Caster || archetype.IsHybrid();

        /// <summary>True when the mule swings a melee weapon or its body parts: Melee and MeleeCaster.</summary>
        public static bool FightsMelee(this MuleArchetype archetype) => archetype == MuleArchetype.Melee || archetype == MuleArchetype.MeleeCaster;

        /// <summary>True when the mule shoots a launcher: Missile and MissileCaster.</summary>
        public static bool FightsMissile(this MuleArchetype archetype) => archetype == MuleArchetype.Missile || archetype == MuleArchetype.MissileCaster;
    }

    /// <summary>
    /// One row of the mule level curve: what a mule of this archetype carries at <see cref="Level"/> so that it is roughly as
    /// strong as the other (non-boss) enemies of that level. Every column is a per-level median (see the TSV header), raised where the climb
    /// applies (<see cref="MuleCurveClimb"/>); the Melee and Missile MaxHealth and DamageVal and the Caster MaxHealth and MagicSkill are then
    /// reshaped by the balance layer (<see cref="MuleBalance.ApplyShape"/>).
    /// </summary>
    /// <param name="Level">1 .. <see cref="MuleLevelCurve.MaxLevel"/>.</param>
    /// <param name="Strength">Primary attribute base (init + ranks, the enemy's authored CreatureAttribute.Base).</param>
    /// <param name="Endurance">Primary attribute base.</param>
    /// <param name="Coordination">Primary attribute base.</param>
    /// <param name="Quickness">Primary attribute base.</param>
    /// <param name="Focus">Primary attribute base.</param>
    /// <param name="Self">Primary attribute base.</param>
    /// <param name="Attack">The EFFECTIVE (attribute formula + init) weapon-skill value: the melee weapon skills for Melee and Caster (measured medians); MissileWeapons for Missile, whose rows carry the generated accuracy-parity value (MissileDefenseRef + the melee margin, tools/mule-level-curve/derive.py apply_missile_parity, recomputed at load after the Threads extension), not a measured median. A MissileCaster takes its missile skill from the Missile row (<see cref="MuleLevelCurve.PhysicalRow"/>).</param>
    /// <param name="MeleeDefense">Effective skill value.</param>
    /// <param name="MissileDefense">Effective skill value.</param>
    /// <param name="MagicDefense">Effective skill value.</param>
    /// <param name="MagicSkill">Effective War/Life/Void magic skill value. Caster rows only: 0 on every Melee and Missile row.</param>
    /// <param name="MaxHealth">Total max health: the vital's authored base plus its ranks plus Endurance / 2.</param>
    /// <param name="ArmorLevel">The enemy's best body-part base armor.</param>
    /// <param name="DamageVal">The enemy's effective max damage (best body part, wielded weapon or ammunition x launcher mod).</param>
    /// <param name="DamageVariance">The variance of whatever supplied <see cref="DamageVal"/>.</param>
    /// <param name="SpellTier">Highest spell tier (1..8) in the enemy's spellbook. Caster rows only: 0 on every Melee and Missile row.</param>
    /// <param name="KillXp">The median XpOverride of an enemy of this level: what killing it pays.</param>
    public readonly record struct MuleCurveRow(
        int Level, int Strength, int Endurance, int Coordination, int Quickness, int Focus, int Self,
        int Attack, int MeleeDefense, int MissileDefense, int MagicDefense, int MagicSkill,
        int MaxHealth, int ArmorLevel, int DamageVal, float DamageVariance, int SpellTier, long KillXp);

    /// <summary>
    /// The mule level curve (Docs/MuleVendor/2026-12-17-fighting-mules-design.md, rule 18): three tables, one per
    /// <see cref="MuleArchetype"/>, one row per level from 1 to the hard level ceiling. Generated by
    /// tools/mule-level-curve/derive.py from the prod world database and committed as
    /// Entity/AccountVault/mule-level-curve.tsv, an embedded resource (ACE.Server.csproj, the config-metadata.tsv pattern).
    /// Parsed once, on first use, then extended past each column's retail data with the Threads stat curve (<see cref="MuleCurveExtension"/>;
    /// the rows above a column's retail end in the TSV are placeholders for the columns that have a Threads axis), then climbed where the
    /// measured data holds a column flat (<see cref="MuleCurveClimb"/>, owner ruling 2026-12-23); the climb never lowers a row, and <see cref="UnclimbedRow"/> is the curve
    /// without it. Last, the balance shape (<see cref="MuleBalance.ApplyShape"/>) redraws Melee and Missile health and damage and Caster
    /// health and magic skill along straight lines between anchors, so <see cref="Row"/> CAN be below <see cref="UnshapedRow"/>, the curve
    /// without the shape: Missile health at levels 76 to 102 and from 142 up, Caster health at 162 to 245 and Caster magic skill at 159 to 275.
    ///
    /// <see cref="MaxLevel"/> is the number of rows the table carries. It equals EnlightenmentXpCurve.HardCeilingLevel, and
    /// MuleLevelCurveTests pins that, so clamping to the table's own last level is the same clamp the spec states - without
    /// making a pure table lookup depend on the client dat having been loaded.
    /// </summary>
    public static class MuleLevelCurve
    {
        public const string EmbeddedResourceName = "ACE.Server.mule-level-curve.tsv";

        /// <summary>The TSV column header, in the order <see cref="MuleCurveRow"/> declares them after Level.</summary>
        internal static readonly string[] Header =
        {
            "Archetype", "Level", "Strength", "Endurance", "Coordination", "Quickness", "Focus", "Self", "Attack",
            "MeleeDefense", "MissileDefense", "MagicDefense", "MagicSkill", "MaxHealth", "ArmorLevel", "DamageVal",
            "DamageVariance", "SpellTier", "KillXp",
        };

        private static readonly Lazy<Dictionary<MuleArchetype, MuleCurveRow[]>> table =
            new Lazy<Dictionary<MuleArchetype, MuleCurveRow[]>>(() => Load(EmbeddedText()), true);

        private static readonly Lazy<Dictionary<MuleArchetype, MuleCurveRow[]>> unshaped =
            new Lazy<Dictionary<MuleArchetype, MuleCurveRow[]>>(() => Load(EmbeddedText(), shape: false), true);

        private static readonly Lazy<Dictionary<MuleArchetype, MuleCurveRow[]>> unclimbed =
            new Lazy<Dictionary<MuleArchetype, MuleCurveRow[]>>(() => Load(EmbeddedText(), climb: false), true);

        private static readonly Lazy<int> latestRetailEnd = new Lazy<int>(() =>
            MuleCurveExtension.ParseRetailEnds(EmbeddedText()).Values.SelectMany(ends => ends.Values).DefaultIfEmpty(0).Max(), true);

        /// <summary>The latest level any column's retail data reaches (the '#@retail-end' lines): nothing above it is climbed.</summary>
        internal static int LatestRetailEnd => latestRetailEnd.Value;

        /// <summary>The highest level the table has a row for (the same for every archetype).</summary>
        public static int MaxLevel => table.Value[MuleArchetype.Melee].Length;

        /// <summary>The row for an archetype at a level (a hybrid reads the Caster table: body and spells, a MissileCaster's MaxHealth scaled by <see cref="MuleBalance.MissileCasterHealthFactor"/>); a level below 1 reads level 1, above <see cref="MaxLevel"/> reads the last row; an undefined archetype value throws ArgumentOutOfRangeException.</summary>
        public static MuleCurveRow Row(MuleArchetype archetype, int level) => RowOf(table.Value, archetype, level);

        /// <summary>
        /// <see cref="Row"/> without the climb layer (<see cref="MuleCurveClimb"/>) and without the balance shape (<see cref="MuleBalance.ApplyShape"/>):
        /// the measured, bridged and Threads-extended curve with parity and the health factors applied. MuleSpellDamage reads its spell anchors (Focus and DamageVal) and its unclimbed share here; nothing stamps it on a mule.
        /// </summary>
        internal static MuleCurveRow UnclimbedRow(MuleArchetype archetype, int level) => RowOf(unclimbed.Value, archetype, level);

        /// <summary>
        /// <see cref="Row"/> without the balance shape (<see cref="MuleBalance.ApplyShape"/>). It differs from Row only in the Melee and Missile
        /// MaxHealth and DamageVal and in the Caster table's (so both hybrids') MaxHealth and MagicSkill. A hybrid's physical attack reads it
        /// (<see cref="PhysicalRow"/>).
        /// </summary>
        internal static MuleCurveRow UnshapedRow(MuleArchetype archetype, int level) => RowOf(unshaped.Value, archetype, level);

        private static MuleCurveRow RowOf(Dictionary<MuleArchetype, MuleCurveRow[]> tables, MuleArchetype archetype, int level)
        {
            // a hybrid reads the Caster table (MuleArchetypeExtensions.TableOf); a value that is no archetype at all still throws
            if (!Enum.IsDefined(archetype) || !tables.TryGetValue(archetype.TableOf(), out var rows))
                throw new ArgumentOutOfRangeException(nameof(archetype), archetype, "MuleLevelCurve.Row: not a defined MuleArchetype.");

            var clamped = Math.Clamp(level, 1, rows.Length);
            var found = rows[clamped - 1];

            // a MissileCaster's body is the Caster row with the health factor of its missile half (MuleBalance, dial 2)
            return archetype == MuleArchetype.MissileCaster ? found with { MaxHealth = MuleBalance.Scaled(found.MaxHealth, MuleBalance.MissileCasterHealthFactor(clamped)) } : found;
        }

        /// <summary>
        /// The reference melee defence at a level: the median (middle value) over the Melee, Missile and Caster rows of MeleeDefense.
        /// The "median mule" every archetype's accuracy is balanced against (tools/mule-level-curve/derive.py MeleeDefenseRef).
        /// </summary>
        public static int MeleeDefenseRef(int level) => MedianOf(level, r => r.MeleeDefense);

        /// <summary>The reference missile defence at a level: the median over the three archetype rows of MissileDefense (derive.py MissileDefenseRef).</summary>
        public static int MissileDefenseRef(int level) => MedianOf(level, r => r.MissileDefense);

        /// <summary>The melee baseline margin at a level: what a melee mule's attack skill exceeds the reference melee defence by (negative when it falls short).</summary>
        public static int MeleeMargin(int level) => Row(MuleArchetype.Melee, level).Attack - MeleeDefenseRef(level);

        /// <summary>
        /// The row an archetype's PHYSICAL attack reads: its attack skill (<see cref="MuleCurveRow.Attack"/>) and per-hit damage
        /// (<see cref="MuleCurveRow.DamageVal"/>, <see cref="MuleCurveRow.DamageVariance"/>). The archetype's own row, except a MeleeCaster,
        /// which reads the Melee row, and a MissileCaster, which reads the Missile row (so the Missile row's parity Attack reaches it).
        /// Everything else about a hybrid, spells included, stays on <see cref="Row"/>. A hybrid reads the physical table WITHOUT the balance
        /// shape (<see cref="MuleBalance.ApplyShape"/>): the Melee and Missile shapes are for the pure archetypes, and the hybrids take the
        /// Caster's through their body.
        /// </summary>
        public static MuleCurveRow PhysicalRow(MuleArchetype archetype, int level) =>
            archetype.IsHybrid() ? UnshapedRow(archetype.PhysicalTableOf(), level) : Row(archetype.PhysicalTableOf(), level);

        private static int MedianOf(int level, Func<MuleCurveRow, int> column)
        {
            var a = column(Row(MuleArchetype.Melee, level));
            var b = column(Row(MuleArchetype.Missile, level));
            var c = column(Row(MuleArchetype.Caster, level));

            return Math.Max(Math.Min(a, b), Math.Min(Math.Max(a, b), c));
        }

        private static string EmbeddedText()
        {
            var assembly = typeof(MuleLevelCurve).Assembly;

            using var stream = assembly.GetManifestResourceStream(EmbeddedResourceName);

            if (stream == null)
                throw new InvalidOperationException($"MuleLevelCurve: embedded resource '{EmbeddedResourceName}' was not found in {assembly.FullName}.");

            using var reader = new StreamReader(stream, System.Text.Encoding.UTF8);
            return reader.ReadToEnd();
        }

        /// <summary>
        /// The curve a mule-level-curve.tsv document describes: <see cref="Parse"/> (the measured rows), then the Threads extension past
        /// each column's retail end (<see cref="MuleCurveExtension"/>, with the compiled-default dials), the climb over the '#@climb' runs
        /// (<see cref="MuleCurveClimb"/>; left out when <paramref name="climb"/> is false), then the balance layer (<see cref="MuleBalance"/>):
        /// the Missile health factor, then the shape (left out when <paramref name="shape"/> is false, and always without the climb: its anchors
        /// sit on the climbed curve).
        /// </summary>
        internal static Dictionary<MuleArchetype, MuleCurveRow[]> Load(string text, bool climb = true, bool shape = true)
        {
            var extended = MuleCurveExtension.Extend(Parse(text), MuleCurveExtension.ParseRetailEnds(text), MuleCurveExtension.Dials.Default,
                climb ? MuleCurveClimb.Parse(text) : null);

            // the balance layer (MuleBalance) sits on top of the extended curve: the Missile row's health follows the rule at a raised hits-to-kill
            extended[MuleArchetype.Missile] = MuleBalance.ApplyMissileHealth(extended[MuleArchetype.Missile]);

            // and the shape comes last, on the final numbers
            if (shape && climb)
            {
                extended[MuleArchetype.Melee] = MuleBalance.ApplyShape(extended[MuleArchetype.Melee], MuleArchetype.Melee, MuleBalance.MeleeHealthShape, MuleBalance.MeleeDamageShape);
                extended[MuleArchetype.Missile] = MuleBalance.ApplyShape(extended[MuleArchetype.Missile], MuleArchetype.Missile, MuleBalance.MissileHealthShape, MuleBalance.MissileDamageShape);
                extended[MuleArchetype.Caster] = MuleBalance.ApplyShape(extended[MuleArchetype.Caster], MuleArchetype.Caster, MuleBalance.CasterHealthShape, MuleBalance.CasterSkillShape);
            }

            return extended;
        }

        /// <summary>
        /// Parses the MEASURED rows of a mule-level-curve.tsv document, before the Threads extension (<see cref="Load"/> adds that):
        /// '#' lines (the '#@retail-end' and '#@climb' lines included, see <see cref="MuleCurveExtension.ParseRetailEnds"/> and <see cref="MuleCurveClimb.Parse"/>) and blank lines are comments, the first other line is the column
        /// header (checked against <see cref="Header"/>), every other line is Archetype, Level, then the 17 columns, invariant
        /// culture. Tolerates CRLF. Throws <see cref="FormatException"/> unless every archetype carries exactly the levels
        /// 1..N in order with the same N, so a hand edit that drops or reorders a row fails at load, not in a fight.
        /// </summary>
        internal static Dictionary<MuleArchetype, MuleCurveRow[]> Parse(string text)
        {
            var lists = new Dictionary<MuleArchetype, List<MuleCurveRow>>();
            var sawHeader = false;
            var lineNo = 0;

            foreach (var raw in (text ?? string.Empty).Replace("\r\n", "\n").Split('\n'))
            {
                lineNo++;

                if (raw.Length == 0 || raw[0] == '#')
                    continue;

                var f = raw.Split('\t');

                if (!sawHeader)
                {
                    if (!f.SequenceEqual(Header))
                        throw new FormatException($"mule-level-curve.tsv: line {lineNo} is not the expected header ({string.Join(" ", Header)}).");

                    sawHeader = true;
                    continue;
                }

                if (f.Length != Header.Length)
                    throw new FormatException($"mule-level-curve.tsv: line {lineNo} has {f.Length} field(s), expected {Header.Length}.");

                if (!Enum.TryParse<MuleArchetype>(f[0], false, out var archetype) || !MuleArchetypeExtensions.TableArchetypes.Contains(archetype))
                    throw new FormatException($"mule-level-curve.tsv: line {lineNo} has unknown archetype '{f[0]}'.");

                var inv = CultureInfo.InvariantCulture;
                var row = new MuleCurveRow(
                    int.Parse(f[1], inv), int.Parse(f[2], inv), int.Parse(f[3], inv), int.Parse(f[4], inv), int.Parse(f[5], inv),
                    int.Parse(f[6], inv), int.Parse(f[7], inv), int.Parse(f[8], inv), int.Parse(f[9], inv), int.Parse(f[10], inv),
                    int.Parse(f[11], inv), int.Parse(f[12], inv), int.Parse(f[13], inv), int.Parse(f[14], inv), int.Parse(f[15], inv),
                    float.Parse(f[16], inv), int.Parse(f[17], inv), long.Parse(f[18], inv));

                if (!lists.TryGetValue(archetype, out var list))
                    lists[archetype] = list = new List<MuleCurveRow>();

                if (row.Level != list.Count + 1)
                    throw new FormatException($"mule-level-curve.tsv: line {lineNo} is {archetype} level {row.Level}, expected {list.Count + 1}.");

                list.Add(row);
            }

            if (!sawHeader)
                throw new FormatException("mule-level-curve.tsv: no header line.");

            var result = new Dictionary<MuleArchetype, MuleCurveRow[]>();

            foreach (var archetype in MuleArchetypeExtensions.TableArchetypes)
            {
                if (!lists.TryGetValue(archetype, out var list) || list.Count == 0)
                    throw new FormatException($"mule-level-curve.tsv: no rows for {archetype}.");

                result[archetype] = list.ToArray();
            }

            var lengths = result.Values.Select(r => r.Length).Distinct().ToList();

            if (lengths.Count != 1)
                throw new FormatException("mule-level-curve.tsv: the archetypes do not all carry the same number of levels.");

            return result;
        }
    }
}
