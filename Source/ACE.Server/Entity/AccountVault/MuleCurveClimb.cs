using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace ACE.Server.Entity.AccountVault
{
    /// <summary>
    /// The climb over the mule level curve (owner ruling 2026-12-23: a stat climbs steadily to its next real increase instead of sitting
    /// flat). The curve's measured band values are made non-decreasing by a running maximum (tools/mule-level-curve/derive.py), which holds
    /// a column flat for up to 90 levels; a player sees a mule that levels and gains nothing. The table keeps the measured rows; this is a
    /// separate LAYER on top of them, and this layer never leaves a value lower than the table's (the balance shape on top of it,
    /// <see cref="MuleBalance.ApplyShape"/>, does).
    ///
    /// WHERE. derive.py names each held RUN in a <c>#@climb &lt;Archetype&gt; &lt;Column&gt;=&lt;from&gt;:&lt;to&gt;,...</c> header line.
    /// Over from &lt; L &lt; to the row becomes <c>max(value(L), the straight line from value(from) to value(to))</c>, rounded like the other
    /// columns, so the two end rows are unchanged and the column stays non-decreasing. Every value read is the UNCLIMBED one (the measured,
    /// bridged and Threads-extended tables <see cref="MuleCurveExtension"/> builds), the reference archetype's included.
    ///
    ///  - An OPEN run ('&lt;from&gt;:', no later band exceeds the held value) of an archetype whose retail end E is below the column's latest
    ///    retail end G ends at the first level of the form 10b+6, E &lt; level &lt;= G, whose value exceeds the value at from (the bridge
    ///    carries the archetype upward there). With no such level, or when E = G, the run stays flat.
    ///  - The bridge from E to G copies the reference archetype's (Melee's) flat runs, so each of the reference's closed runs that reaches
    ///    past E is also climbed on the bridged archetype, from max(from, E). MaxHealth above its anchor follows DamageVal, not MaxHealth
    ///    (<see cref="MuleCurveExtension.ExtendHealth"/>), so there it takes the reference's DamageVal runs.
    ///  - Nothing above G changes, so nothing above the latest retail end of a column moves.
    ///
    /// The climb runs before the Missile accuracy parity (<see cref="MuleCurveExtension.ApplyMissileParity"/>) and the balance layer
    /// (<see cref="MuleBalance"/>), so both hold on the final numbers. SpellTier, KillXp and DamageVariance are never climbed, and the
    /// Missile Attack is not either (parity generates it).
    /// </summary>
    internal static class MuleCurveClimb
    {
        /// <summary>The header-line prefix derive.py writes: <c>#@climb Melee Strength=46:76,266:316 MaxHealth=266:</c>.</summary>
        internal const string Prefix = "#@climb ";

        /// <summary>One held run of one column: the level it starts at and the level it ends at, null when it is open.</summary>
        internal readonly record struct Run(int From, int? To);

        /// <summary>
        /// The runs of every column, per archetype, from the '#@climb' lines of a mule-level-curve.tsv document (none: an empty result,
        /// nothing is climbed). Throws <see cref="FormatException"/> for an unknown archetype or column, the Missile Attack, an archetype or
        /// column named twice, a line with no pair, or a run that is not <c>from:to</c> with 1 &lt;= from &lt; to, in level order, without
        /// overlap, with only the last one open.
        /// </summary>
        internal static Dictionary<MuleArchetype, Dictionary<string, Run[]>> Parse(string text)
        {
            var result = new Dictionary<MuleArchetype, Dictionary<string, Run[]>>();

            foreach (var raw in (text ?? string.Empty).Replace("\r\n", "\n").Split('\n'))
            {
                if (!raw.StartsWith(Prefix, StringComparison.Ordinal))
                    continue;

                var parts = raw.Substring(Prefix.Length).Split(' ', StringSplitOptions.RemoveEmptyEntries);

                if (parts.Length < 2 || !Enum.TryParse<MuleArchetype>(parts[0], false, out var archetype) || !MuleArchetypeExtensions.TableArchetypes.Contains(archetype))
                    throw new FormatException($"mule-level-curve.tsv: '{raw}' names no table archetype, or no column.");

                if (result.ContainsKey(archetype))
                    throw new FormatException($"mule-level-curve.tsv: two #@climb lines for {archetype}.");

                var columns = new Dictionary<string, Run[]>();

                foreach (var pair in parts.Skip(1))
                {
                    var kv = pair.Split('=');

                    if (kv.Length != 2 || MuleCurveExtension.Columns.All(c => c.Name != kv[0]) || (archetype == MuleArchetype.Missile && kv[0] == "Attack"))
                        throw new FormatException($"mule-level-curve.tsv: '{pair}' on the {archetype} #@climb line names no climbable column.");

                    if (!columns.TryAdd(kv[0], ParseRuns(kv[1], pair)))
                        throw new FormatException($"mule-level-curve.tsv: {kv[0]} appears twice on the {archetype} #@climb line.");
                }

                result[archetype] = columns;
            }

            return result;
        }

        private static Run[] ParseRuns(string text, string pair)
        {
            var runs = new List<Run>();

            foreach (var item in text.Split(','))
            {
                var ends = item.Split(':');
                var to = 0;

                if (ends.Length != 2
                    || !int.TryParse(ends[0], NumberStyles.None, CultureInfo.InvariantCulture, out var from) || from < 1
                    || (ends[1].Length > 0 && (!int.TryParse(ends[1], NumberStyles.None, CultureInfo.InvariantCulture, out to) || to <= from))
                    || (runs.Count > 0 && (runs[^1].To == null || from < runs[^1].To)))
                    throw new FormatException($"mule-level-curve.tsv: '{pair}' is not <column>=<from>:<to>,... in level order with only the last run open.");

                runs.Add(new Run(from, ends[1].Length > 0 ? to : null));
            }

            return runs.ToArray();
        }

        /// <summary>
        /// The tables with every run climbed (see the class summary). <paramref name="tables"/> are the extended tables and are not modified:
        /// every value a line is drawn from is read from them.
        /// </summary>
        internal static Dictionary<MuleArchetype, MuleCurveRow[]> Apply(
            Dictionary<MuleArchetype, MuleCurveRow[]> tables, Dictionary<MuleArchetype, Dictionary<string, int>> retailEnds,
            Dictionary<MuleArchetype, Dictionary<string, Run[]>> climbs)
        {
            var result = tables.ToDictionary(kv => kv.Key, kv => (MuleCurveRow[])kv.Value.Clone());

            foreach (var column in MuleCurveExtension.Columns)
            {
                var latest = MuleCurveExtension.LatestEnd(retailEnds, column.Name, out var reference);

                foreach (var (archetype, source) in tables)
                {
                    // the Missile Attack is generated for parity at every level; a climb would only be overwritten
                    if (archetype == MuleArchetype.Missile && column.Name == "Attack")
                        continue;

                    var end = 0;
                    var hasEnd = retailEnds.TryGetValue(archetype, out var ends) && ends.TryGetValue(column.Name, out end);

                    foreach (var run in RunsOf(climbs, archetype, column.Name))
                    {
                        var to = run.To ?? (hasEnd && end < latest ? FirstHigher(column, source, run.From, end, latest) : null);

                        if (to.HasValue)
                            Raise(column, source, result[archetype], run.From, to.Value);
                    }

                    if (!hasEnd || end >= latest || archetype == reference)
                        continue;

                    var inherited = column.Name;
                    var bridgedFrom = end;

                    // above its anchor MaxHealth is DamageVal's growth, so the flat runs it carries there are the reference's damage runs
                    if (column.Name == "MaxHealth" && ends.TryGetValue("DamageVal", out var damageEnd))
                    {
                        inherited = "DamageVal";
                        bridgedFrom = MuleCurveExtension.HealthAnchorLevel(end, damageEnd);
                    }

                    foreach (var run in RunsOf(climbs, reference, inherited))
                    {
                        if (run.To is int to && to > bridgedFrom)
                            Raise(column, source, result[archetype], Math.Max(run.From, bridgedFrom), to);
                    }
                }
            }

            return result;
        }

        private static Run[] RunsOf(Dictionary<MuleArchetype, Dictionary<string, Run[]>> climbs, MuleArchetype archetype, string column) =>
            climbs.TryGetValue(archetype, out var columns) && columns.TryGetValue(column, out var runs) ? runs : Array.Empty<Run>();

        /// <summary>The first level 10b+6 with <paramref name="end"/> &lt; level &lt;= <paramref name="latest"/> whose value exceeds the value at <paramref name="from"/>, or null.</summary>
        private static int? FirstHigher(MuleCurveExtension.Column column, MuleCurveRow[] rows, int from, int end, int latest)
        {
            if (from > rows.Length)
                throw new FormatException($"mule-level-curve.tsv: the open {column.Name} climb {from}: starts past the table's last level {rows.Length}.");

            var held = column.Get(rows[from - 1]);

            for (var level = 6; level <= Math.Min(latest, rows.Length); level += 10)
            {
                if (level > end && column.Get(rows[level - 1]) > held)
                    return level;
            }

            return null;
        }

        /// <summary>Raises <paramref name="target"/> between the two levels to the line drawn through <paramref name="source"/>'s values at them, where that is higher.</summary>
        private static void Raise(MuleCurveExtension.Column column, MuleCurveRow[] source, MuleCurveRow[] target, int from, int to)
        {
            if (to > source.Length)
                throw new FormatException($"mule-level-curve.tsv: the {column.Name} climb {from}:{to} ends past the table's last level {source.Length}.");

            var atFrom = column.Get(source[from - 1]);
            var atTo = column.Get(source[to - 1]);

            for (var level = from + 1; level < to; level++)
            {
                var line = (long)Math.Round(atFrom + (decimal)(atTo - atFrom) * (level - from) / (to - from), MidpointRounding.AwayFromZero);

                if (line > column.Get(target[level - 1]))
                    target[level - 1] = column.With(target[level - 1], line);
            }
        }

        /// <summary>
        /// The same climb for a running maximum computed outside the table (MuleSpellDamage's casts floor): <paramref name="raw"/> is the
        /// value wanted at each level (index = level, index 0 unused); the result is its running maximum, and every stretch that maximum is
        /// held over climbs on a straight line from the level of the peak to the first later level 10b+6, up to
        /// <paramref name="lastLevel"/>, whose own raw value exceeds the peak. A stretch with no such level stays flat. Never below the
        /// running maximum, never decreasing.
        /// </summary>
        internal static double[] ClimbHeld(double[] raw, int lastLevel)
        {
            var running = new double[raw.Length];

            for (var level = 1; level < raw.Length; level++)
                running[level] = Math.Max(running[level - 1], raw[level]);

            var result = (double[])running.Clone();

            for (var peak = 1; peak < raw.Length - 1; peak++)
            {
                // a peak that is held: the maximum rose here and the next level does not pass it
                if (!(running[peak] > running[peak - 1]) || raw[peak + 1] > running[peak])
                    continue;

                var end = 0;

                for (var level = 6; level <= Math.Min(lastLevel, raw.Length - 1); level += 10)
                {
                    if (level > peak && raw[level] > running[peak])
                    {
                        end = level;
                        break;
                    }
                }

                for (var level = peak + 1; level < end; level++)
                    result[level] = Math.Max(result[level], running[peak] + (raw[end] - running[peak]) * (level - peak) / (end - peak));
            }

            return result;
        }
    }
}
