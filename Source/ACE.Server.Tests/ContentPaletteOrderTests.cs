using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Every weenie palette row set under Content must paint the same whether the client receives it in file order or in load order.
    /// Weenie palette rows reach the client in (sub_Palette_Id, offset, length) order, not insert order: the bulk load orders them
    /// explicitly (WorldDatabase.cs:242) and the single-weenie path is served from the covering unique index
    /// object_Id_subPaletteId_offset_length_uidx. The client applies sub-palettes in sequence, so a later row overwrites an earlier one
    /// on overlapping units, and a "broad base first, accents last" layout puts the base on top whenever an accent's palette id sorts
    /// lower. Real case (2026-12-02): the Drifted Curator's cyan blades and necklace were painted over by its base. Reads the committed
    /// Content files; no database, no dats.
    /// </summary>
    [TestClass]
    public class ContentPaletteOrderTests
    {
        // Comments are stripped first so a ';' or a statement keyword inside one cannot end or fake a match; the VALUES keyword may sit on the
        // INSERT line or the next one; sub_Palette_Id may be decimal or 0x hex.
        private static readonly Regex BlockComment = new Regex(@"/\*.*?\*/", RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex LineComment = new Regex(@"--[^\n]*", RegexOptions.Compiled);
        private static readonly Regex PaletteInsert = new Regex(@"INSERT INTO `weenie_properties_palette`\s*\([^)]*\)\s*VALUES(?<body>.*?);", RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex Group = new Regex(@"\([^()]*\)", RegexOptions.Compiled);
        private static readonly Regex Row = new Regex(@"\(\s*(?<obj>\d+)\s*,\s*(?<pal>0x[0-9A-Fa-f]+|\d+)\s*,\s*(?<off>\d+)\s*,\s*(?<len>\d+)\s*\)", RegexOptions.Compiled);

        internal static long ParseId(string s) => s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? Convert.ToInt64(s.Substring(2), 16) : long.Parse(s);

        internal static string StripComments(string sql) => LineComment.Replace(BlockComment.Replace(sql, ""), "");

        internal static string ContentDir()
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            {
                var candidate = Path.Combine(dir.FullName, "Content");

                if (Directory.Exists(Path.Combine(candidate, "sql", "weenies")))
                    return candidate;
            }

            Assert.Fail($"Could not find Content/sql/weenies by walking up from {AppContext.BaseDirectory}");
            return null;
        }

        /// <summary>Paints the rows in the order given; later rows overwrite earlier ones. Returns unit -> sub-palette id.</summary>
        internal static Dictionary<int, long> Paint(IEnumerable<(long Pal, int Off, int Len)> rows)
        {
            var units = new Dictionary<int, long>();

            foreach (var (pal, off, len) in rows)
                for (var i = off; i < off + len; i++)
                    units[i] = pal;

            return units;
        }

        /// <summary>Returns the first unit whose painted palette differs between the two maps, or null when they are identical.</summary>
        internal static (int Unit, long? A, long? B)? FirstDifference(Dictionary<int, long> a, Dictionary<int, long> b)
        {
            foreach (var unit in a.Keys.Union(b.Keys).OrderBy(u => u))
            {
                a.TryGetValue(unit, out var pa);
                b.TryGetValue(unit, out var pb);

                if (!a.ContainsKey(unit) || !b.ContainsKey(unit) || pa != pb)
                    return (unit, a.ContainsKey(unit) ? pa : null, b.ContainsKey(unit) ? pb : null);
            }

            return null;
        }

        [TestMethod]
        public void EveryWeeniePaletteRowSet_PaintsTheSame_InFileOrder_AsInLoadOrder()
        {
            var failures = new List<string>();
            var checkedSets = 0;
            var content = ContentDir();

            foreach (var file in Directory.EnumerateFiles(content, "*.sql", SearchOption.AllDirectories))
            {
                var text = File.ReadAllText(file);

                if (!text.Contains("weenie_properties_palette", StringComparison.Ordinal))
                    continue;

                var relative = Path.GetRelativePath(content, file);
                var preview = relative.Replace('\\', '/').StartsWith("preview/", StringComparison.Ordinal);

                foreach (Match insert in PaletteInsert.Matches(StripComments(text)))
                {
                    var body = insert.Groups["body"].Value;
                    var rows = Row.Matches(body)
                        .Select(m => (Obj: long.Parse(m.Groups["obj"].Value), Pal: ParseId(m.Groups["pal"].Value), Off: int.Parse(m.Groups["off"].Value), Len: int.Parse(m.Groups["len"].Value)))
                        .ToList();
                    var groups = Group.Matches(body).Count;

                    if (groups != rows.Count)
                        failures.Add($"{relative}: a palette insert has {groups} row groups but only {rows.Count} parsed (an id format or shape the scan does not read)");

                    foreach (var weenie in rows.GroupBy(r => r.Obj))
                    {
                        var inFileOrder = weenie.Select(r => (r.Pal, r.Off, r.Len)).ToList();
                        var inLoadOrder = inFileOrder.OrderBy(r => r.Pal).ThenBy(r => r.Off).ThenBy(r => r.Len).ToList();
                        var diff = FirstDifference(Paint(inFileOrder), Paint(inLoadOrder));

                        checkedSets++;

                        if (diff != null)
                            failures.Add($"{relative} wcid {weenie.Key}: first differing unit {diff.Value.Unit} (file order paints {diff.Value.A?.ToString() ?? "none"}, load order paints {diff.Value.B?.ToString() ?? "none"})");

                        // Only the upper bound is pinned: shipped weenies (1000300, 1007300, 1007303, 1007305) carry length-0 rows, so len >= 1 is not an invariant of the content.
                        if (!preview)
                            foreach (var r in weenie.Where(r => r.Off + r.Len > 256))
                                failures.Add($"{relative} wcid {weenie.Key}: row (pal {r.Pal}, offset {r.Off}, length {r.Len}) runs past unit 256");
                    }
                }
            }

            // Measured 2026-12-02: 304 weenie row sets (36 under Content/preview). A drop means the scan stopped seeing files, not that content shrank.
            Assert.IsTrue(checkedSets >= 300, $"the scan saw only {checkedSets} palette row sets (measured 304): it is not reading the content");
            Assert.AreEqual(0, failures.Count,
                "weenie palette rows load in (sub_Palette_Id, offset, length) order (WorldDatabase.cs:242), so overlapping rows must be authored in that order or split so none overlap:\n" + string.Join("\n", failures));
        }

        [TestMethod]
        public void TheCuratorsRows_DoNotOverlap_SoTheAccentsSurvive()
        {
            var text = StripComments(File.ReadAllText(Directory.GetFiles(Path.Combine(ContentDir(), "sql", "weenies"), "1008800 *.sql").Single()));
            var rows = Row.Matches(PaletteInsert.Match(text).Groups["body"].Value)
                .Select(m => (Pal: ParseId(m.Groups["pal"].Value), Off: int.Parse(m.Groups["off"].Value), Len: int.Parse(m.Groups["len"].Value))).ToList();
            var painted = Paint(rows);

            Assert.AreEqual(rows.Sum(r => r.Len), painted.Count, "no two rows share a unit");
            Assert.IsTrue(Enumerable.Range(176, 32).All(u => painted[u] == 67113857), "the blades keep the cyan accent");
            Assert.IsTrue(Enumerable.Range(32, 32).All(u => painted[u] == 67113857), "the necklace keeps the cyan accent");
            Assert.IsTrue(Enumerable.Range(240, 16).All(u => painted[u] == 67115958), "the robe units keep the base");
        }
    }
}
