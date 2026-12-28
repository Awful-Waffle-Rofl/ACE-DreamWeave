using System;

namespace ACE.Server.Entity.AccountVault
{
    /// <summary>
    /// The balance layer over the Fighting Mule level curve (owner ruling 2026-12-20, "at 300 things should even out a bit more. Missile in a
    /// 1v1 makes sense to lose as they do best at range not in direct combat. Similar with caster. They shouldnt lose that much against other
    /// archetypes though. Missile damage seems to be in a good place, but more health would help. Caster seems to do ok despite having a
    /// 42-hit-per-kill damage rate so their damage should go up"), and the shape of 2026-12-23 (owner ruling: smooth growth from about level
    /// 100 to 300 for every archetype; Missile hits much harder and is more fragile, at 300 and above too; the Caster's jump between levels 156
    /// and 166 becomes a steady climb; an uneven win rate is fine, Melee is expected to win head-to-head more often, but no matchup type
    /// should be hopeless; balance is measured every 25 levels).
    ///
    /// Compiled constants, not PropertyManager keys, for the reason the curve extension gives: the curve is a static table that a unit test
    /// builds without live admin state.
    ///
    ///  1. <see cref="MissileHealthFactor"/>: the Missile row's MaxHealth, so its hits-to-kill, is raised from level 150 on. The curve's rule is
    ///     "health follows damage past retail" (MuleCurveExtension.ExtendHealth), which holds hits-to-kill flat; this scales that hits-to-kill.
    ///     The factor stops growing at <see cref="RampEnd"/>. The shape (5) sits on top of it and leaves this dial with nothing a mule uses: from
    ///     level 75 the shape replaces Missile health, and above level 300 the ratio to the curve cancels the factor (to a point of rounding).
    ///  2. <see cref="MissileCasterHealthFactor"/>: a MissileCaster's body is the Caster row, so dial 1 never reaches it, and its physical half
    ///     is the slow Missile row. It takes its own, smaller factor on the Caster row's MaxHealth.
    ///  3. <see cref="CastsToKillCeiling"/>: a pure Caster's casts to kill an equal-level Caster-row mule (a cast's total damage over the
    ///     Caster row's MaxHealth) never exceed this, which rises from <see cref="CastsAtLevel50"/> through <see cref="CastsAtLevel150"/> to <see cref="CastsAtLevel200"/>. Applied as a
    ///     floor under a spell's total in MuleSpellDamage.
    ///  4. <see cref="HybridSpellFactor"/>: a MeleeCaster's or MissileCaster's spells (their physical half is on another table, so the pure
    ///     Caster's ceiling alone left them last) take this on top of the tier curve.
    ///  5. The shape (<see cref="ApplyShape"/>), applied last: straight lines between anchors, joined to the curve in one of three ways
    ///     (<see cref="ShapeJoin"/>).
    ///     Melee MaxHealth and DamageVal (<see cref="MeleeHealthShape"/>, <see cref="MeleeDamageShape"/>) are never below the curve.
    ///     Missile MaxHealth and DamageVal (<see cref="MissileHealthShape"/>, <see cref="MissileDamageShape"/>) REPLACE the curve from level
    ///     75: more damage at every level from 76, less health at 76 to 102 and from 142 up; above level 300 they are the curve times the ratio they end at,
    ///     so there is no step and the Missile rule "hits-to-kill stays flat past retail" (owner ruling 2026-12-19) holds from level 300.
    ///     Caster MaxHealth and MagicSkill (<see cref="CasterHealthShape"/>, <see cref="CasterSkillShape"/>) REPLACE the curve between levels
    ///     106 and 276 with one straight line each, so the Caster and both hybrids, which share that body, are stronger than the curve early
    ///     and weaker where the curve jumped. The casts floor (3) follows the shaped health.
    ///     A hybrid's PHYSICAL attack reads the Melee or Missile row WITHOUT the shape (MuleLevelCurve.PhysicalRow).
    ///
    /// Mean win share per archetype with all five (quick mule tourney, seed 1; seeds 2 and 3 sit within 0.03):
    /// <code>
    /// level  Melee  Missile  Caster  MeleeCaster  MissileCaster
    ///    50    .55      .61     .41          .43            .42
    ///    75    .43      .52     .54          .57            .47
    ///   100    .56      .51     .61          .47            .37
    ///   125    .70      .46     .68          .37            .28
    ///   150    .69      .47     .73          .38            .29
    ///   175    .62      .36     .64          .46            .34
    ///   200    .61      .33     .59          .48            .35
    ///   225    .57      .27     .65          .53            .38
    ///   236    .50      .26     .81          .59            .43
    ///   250    .53      .31     .68          .55            .45
    ///   275    .54      .36     .56          .52            .44
    ///   300    .54      .40     .37          .51            .44
    ///   350    .54      .41     .30          .50            .44
    ///   400    .55      .40     .29          .50            .43
    ///   500    .55      .41     .30          .50            .42
    /// </code>
    /// Head-to-head stays uneven in places (levels 100 to 300, all runs): a Missile takes .03 to .34 from a Caster and as little as .02 from a
    /// MissileCaster (.02 to .08 at levels 215 to 236), and a pure Caster takes up to .99 from a MissileCaster. Above 300, where the shape
    /// leaves Melee and Caster alone, Melee takes .97 to 1.00 from a Caster at levels 350 to 500.
    /// </summary>
    internal static class MuleBalance
    {
        /// <summary>The level the Missile health factor starts to rise from (1.0 up to here).</summary>
        internal const int MissileRampStart = 150;

        /// <summary>The level every health ramp reaches its full value at (and holds past).</summary>
        internal const int RampEnd = 300;

        /// <summary>
        /// The Missile row's hits-to-kill multiplier once the ramp has finished (level 300 and above). The balance shape
        /// (<see cref="MissileHealthShape"/>) replaces that health from level 75 and cancels the factor above 300 (to a point of rounding), so
        /// this no longer changes anything a mule uses; it still shapes MuleLevelCurve.UnshapedRow and UnclimbedRow.
        /// </summary>
        internal const double MissileHealthGain = 3.2;

        /// <summary>The MissileCaster's health multiplier once its ramp (level 0 to <see cref="RampEnd"/>) has finished.</summary>
        internal const double MissileCasterHealthGain = 2.0;

        /// <summary>The multiplier on a hybrid's (MeleeCaster, MissileCaster) spell damage.</summary>
        internal const double HybridSpellFactor = 1.6;

        /// <summary>The most casts a pure Caster needs to kill an equal-level Caster-row mule at level 50 (the ceiling rises linearly from here to level 150).</summary>
        internal const double CastsAtLevel50 = 2.5;

        /// <summary>The same at level 150 (14.3: the value a straight line from 2.5 at level 50 to 32 at level 300 has there).</summary>
        internal const double CastsAtLevel150 = 14.3;

        /// <summary>The same at level 200 and above (the ceiling rises linearly from level 150 to here, then holds).</summary>
        internal const double CastsAtLevel200 = 32.0;

        /// <summary>One point of a shape: the value wanted at a level.</summary>
        internal readonly record struct Anchor(int Level, int Value);

        /// <summary>A column of the curve a shape may change.</summary>
        internal enum ShapedColumn
        {
            MaxHealth,
            DamageVal,
            MagicSkill,
        }

        /// <summary>How a shape's line joins the curve under it.</summary>
        internal enum ShapeJoin
        {
            /// <summary>The higher of the curve and the line. The first and last anchor sit on the curve.</summary>
            Floor,

            /// <summary>The line itself, lower than the curve included. The first and last anchor sit on the curve.</summary>
            Replace,

            /// <summary>The line itself, and above the last anchor the curve times (last anchor's value / the curve's value there), held at <see cref="int.MaxValue"/>. Only the first anchor sits on the curve.</summary>
            ReplaceAndScaleAbove,
        }

        /// <summary>One column's shape: straight lines between <paramref name="Anchors"/>, joined to the curve as <paramref name="Join"/> says.</summary>
        internal readonly record struct Shape(ShapedColumn Column, ShapeJoin Join, Anchor[] Anchors);

        /// <summary>The Melee row's MaxHealth shape (dial 5).</summary>
        internal static readonly Shape MeleeHealthShape = new(ShapedColumn.MaxHealth, ShapeJoin.Floor, new Anchor[]
        {
            new(75, 274), new(100, 700), new(125, 3200), new(150, 6400), new(175, 8600), new(200, 10600), new(225, 16300), new(236, 19300), new(250, 21300), new(266, 22000),
        });

        /// <summary>The Melee row's DamageVal shape (dial 5).</summary>
        internal static readonly Shape MeleeDamageShape = new(ShapedColumn.DamageVal, ShapeJoin.Floor, new Anchor[]
        {
            new(90, 73), new(100, 95), new(125, 205), new(150, 328), new(175, 385), new(200, 440), new(225, 600), new(236, 700), new(250, 765), new(275, 840), new(300, 928),
        });

        /// <summary>The Missile row's MaxHealth shape (dial 5), over the health <see cref="ApplyMissileHealth"/> gives.</summary>
        internal static readonly Shape MissileHealthShape = new(ShapedColumn.MaxHealth, ShapeJoin.ReplaceAndScaleAbove, new Anchor[]
        {
            new(75, 307), new(100, 400), new(125, 850), new(150, 1650), new(175, 3050), new(200, 5000), new(225, 7400), new(250, 10200), new(275, 13300), new(300, 16500),
        });

        /// <summary>The Missile row's DamageVal shape (dial 5).</summary>
        internal static readonly Shape MissileDamageShape = new(ShapedColumn.DamageVal, ShapeJoin.ReplaceAndScaleAbove, new Anchor[]
        {
            new(75, 50), new(100, 190), new(125, 420), new(150, 640), new(175, 800), new(200, 925), new(225, 1237), new(250, 1365), new(275, 1418), new(300, 1450),
        });

        /// <summary>The Caster row's MaxHealth shape (dial 5): one line, both ends on the curve.</summary>
        internal static readonly Shape CasterHealthShape = new(ShapedColumn.MaxHealth, ShapeJoin.Replace, new Anchor[] { new(106, 720), new(246, 10154) });

        /// <summary>The Caster row's MagicSkill shape (dial 5): one line, both ends on the curve.</summary>
        internal static readonly Shape CasterSkillShape = new(ShapedColumn.MagicSkill, ShapeJoin.Replace, new Anchor[] { new(106, 325), new(276, 635) });

        /// <summary>
        /// <paramref name="rows"/> (the <paramref name="table"/> table) with each of <paramref name="shapes"/> applied to its column (a new
        /// array; the input is not modified). Throws <see cref="InvalidOperationException"/>, naming the table and column, unless a shape has at
        /// least two anchors with ascending levels inside the table, values that never fall, and the ends its <see cref="ShapeJoin"/> puts on
        /// the curve equal to the input's values there, so a list that no longer fits the curve fails at load, not in a fight.
        /// </summary>
        internal static MuleCurveRow[] ApplyShape(MuleCurveRow[] rows, MuleArchetype table, params Shape[] shapes)
        {
            var result = (MuleCurveRow[])rows.Clone();

            foreach (var shape in shapes)
                ApplyColumn(rows, result, table, shape);

            return result;
        }

        private static void ApplyColumn(MuleCurveRow[] rows, MuleCurveRow[] result, MuleArchetype table, Shape shape)
        {
            var anchors = shape.Anchors;
            var name = $"MuleBalance: the {table} {shape.Column} shape";

            if (anchors.Length < 2 || anchors[0].Level < 1 || anchors[^1].Level > rows.Length)
                throw new InvalidOperationException($"{name} needs two or more anchors inside the table.");

            for (var k = 1; k < anchors.Length; k++)
            {
                if (anchors[k].Level <= anchors[k - 1].Level || anchors[k].Value < anchors[k - 1].Value)
                    throw new InvalidOperationException($"{name} is not ascending at level {anchors[k].Level}.");
            }

            var scaled = shape.Join == ShapeJoin.ReplaceAndScaleAbove;

            foreach (var end in scaled ? new[] { anchors[0] } : new[] { anchors[0], anchors[^1] })
            {
                if (Get(rows[end.Level - 1], shape.Column) != end.Value)
                    throw new InvalidOperationException($"{name} ends at {end.Value} at level {end.Level}, but the curve holds {Get(rows[end.Level - 1], shape.Column)} there.");
            }

            for (var k = 1; k < anchors.Length; k++)
            {
                var (from, to) = (anchors[k - 1], anchors[k]);

                for (var level = from.Level; level <= to.Level; level++)
                {
                    var line = (int)Math.Round(from.Value + (decimal)(to.Value - from.Value) * (level - from.Level) / (to.Level - from.Level), MidpointRounding.AwayFromZero);

                    if (shape.Join != ShapeJoin.Floor || line > Get(rows[level - 1], shape.Column))
                        result[level - 1] = With(result[level - 1], shape.Column, line);
                }
            }

            if (!scaled)
                return;

            var last = anchors[^1];
            var curveAtLast = Get(rows[last.Level - 1], shape.Column);

            if (curveAtLast <= 0)
                throw new InvalidOperationException($"{name} cannot scale above level {last.Level}: the curve holds {curveAtLast} there.");

            for (var level = last.Level + 1; level <= rows.Length; level++)
            {
                var value = Math.Round((decimal)Get(rows[level - 1], shape.Column) * last.Value / curveAtLast, MidpointRounding.AwayFromZero);

                result[level - 1] = With(result[level - 1], shape.Column, (int)Math.Min(int.MaxValue, value));
            }
        }

        private static int Get(MuleCurveRow row, ShapedColumn column) => column switch
        {
            ShapedColumn.MaxHealth => row.MaxHealth,
            ShapedColumn.DamageVal => row.DamageVal,
            ShapedColumn.MagicSkill => row.MagicSkill,
            _ => throw new ArgumentOutOfRangeException(nameof(column), column, null),
        };

        private static MuleCurveRow With(MuleCurveRow row, ShapedColumn column, int value) => column switch
        {
            ShapedColumn.MaxHealth => row with { MaxHealth = value },
            ShapedColumn.DamageVal => row with { DamageVal = value },
            ShapedColumn.MagicSkill => row with { MagicSkill = value },
            _ => throw new ArgumentOutOfRangeException(nameof(column), column, null),
        };

        /// <summary>0 at or below <paramref name="start"/>, 1 at or above <see cref="RampEnd"/>, linear between.</summary>
        internal static double Ramp(int level, int start) => Ramp(level, start, RampEnd);

        /// <summary>0 at or below <paramref name="start"/>, 1 at or above <paramref name="end"/>, linear between.</summary>
        internal static double Ramp(int level, int start, int end) => Math.Max(0.0, Math.Min(1.0, (level - start) / (double)(end - start)));

        /// <summary>The factor on the Missile row's MaxHealth at <paramref name="level"/>: 1.0 to level 150, <see cref="MissileHealthGain"/> from level 300.</summary>
        internal static double MissileHealthFactor(int level) => 1.0 + (MissileHealthGain - 1.0) * Ramp(level, MissileRampStart);

        /// <summary>The factor on a MissileCaster's MaxHealth (the Caster row's) at <paramref name="level"/>: from 1.0 at level 0 to <see cref="MissileCasterHealthGain"/> at level 300.</summary>
        internal static double MissileCasterHealthFactor(int level) => 1.0 + (MissileCasterHealthGain - 1.0) * Ramp(level, 0);

        /// <summary>The casts-to-kill ceiling of a caster at <paramref name="level"/>: <see cref="CastsAtLevel50"/> at level 50 and below, <see cref="CastsAtLevel150"/> at 150, <see cref="CastsAtLevel200"/> from 200 on.</summary>
        internal static double CastsToKillCeiling(int level) =>
            level <= 150
                ? CastsAtLevel50 + (CastsAtLevel150 - CastsAtLevel50) * Ramp(level, 50, 150)
                : CastsAtLevel150 + (CastsAtLevel200 - CastsAtLevel150) * Ramp(level, 150, 200);

        /// <summary>The Missile table with every row's MaxHealth scaled by <see cref="MissileHealthFactor"/> (a new array; the input is not modified).</summary>
        internal static MuleCurveRow[] ApplyMissileHealth(MuleCurveRow[] missile)
        {
            var result = (MuleCurveRow[])missile.Clone();

            for (var i = 0; i < result.Length; i++)
                result[i] = result[i] with { MaxHealth = Scaled(result[i].MaxHealth, MissileHealthFactor(result[i].Level)) };

            return result;
        }

        internal static int Scaled(int value, double factor) => (int)Math.Min(int.MaxValue, Math.Round(value * factor, MidpointRounding.AwayFromZero));
    }
}
