using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Server.Managers;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Source/config-defaults.tsv vs the live DefaultPropertyManager default dictionaries (bool/long/double/string).
    /// ACE.Content.Tools.Tests.ConfigDefaultsSnapshotTests.Snapshot_Matches_Reflection enforces the same thing,
    /// but builders only run ACE.Server.Tests locally, so a new setting without a TSV row used to reach CI
    /// before anyone saw it (WaffleACE #2570). This is the local twin, modelled on ConfigMetadataCoverageTests.
    /// Pure file + reflection - no database. The parse is deliberately minimal and independent of ACE.Content.Tools.
    /// </summary>
    [TestClass]
    public class ConfigDefaultsCoverageTests
    {
        private const string SnapshotRelativePath = "Source/config-defaults.tsv";

        [TestMethod]
        public void EveryDefaultPropertyHasMatchingConfigDefaultsRow()
        {
            var path = FindInSourceTree(SnapshotRelativePath);
            Assert.IsNotNull(path, $"Could not find {SnapshotRelativePath} by walking up from {AppContext.BaseDirectory}.");

            var live = new Dictionary<string, (string type, string value)>(StringComparer.Ordinal);
            void AddLive(string key, string type, string value)
            {
                Assert.IsFalse(live.ContainsKey(key), $"key '{key}' appears in more than one PropertyManager default dictionary.");
                live.Add(key, (type, value));
            }

            foreach (var i in DefaultPropertyManager.DefaultBooleanProperties)
                AddLive(i.Key, "bool", i.Value.Item ? "true" : "false");
            foreach (var i in DefaultPropertyManager.DefaultLongProperties)
                AddLive(i.Key, "long", i.Value.Item.ToString(CultureInfo.InvariantCulture));
            foreach (var i in DefaultPropertyManager.DefaultDoubleProperties)
                AddLive(i.Key, "double", i.Value.Item.ToString("R", CultureInfo.InvariantCulture));
            foreach (var i in DefaultPropertyManager.DefaultStringProperties)
                AddLive(i.Key, "string", Escape(i.Value.Item));

            var tsv = new Dictionary<string, (string type, string value)>(StringComparer.Ordinal);
            var lines = File.ReadAllText(path).Replace("\r\n", "\n").Split('\n');
            for (var n = 1; n < lines.Length; n++)
            {
                if (lines[n].Length == 0)
                    continue;
                var f = lines[n].Split('\t');
                Assert.IsTrue(f.Length >= 3, $"config-defaults.tsv line {n + 1} has {f.Length} field(s), expected at least 3.");
                Assert.IsFalse(tsv.ContainsKey(f[0]), $"config-defaults.tsv has a duplicate row for key '{f[0]}' at line {n + 1}.");
                tsv.Add(f[0], (f[1], f[2]));
            }

            var missing = live.Keys.Except(tsv.Keys).OrderBy(k => k, StringComparer.Ordinal).ToList();
            var extra = tsv.Keys.Except(live.Keys).OrderBy(k => k, StringComparer.Ordinal).ToList();
            var changed = live.Keys.Intersect(tsv.Keys).OrderBy(k => k, StringComparer.Ordinal)
                .Where(k => live[k] != tsv[k])
                .Select(k => $"{k} (code {live[k].type}={live[k].value}, tsv {tsv[k].type}={tsv[k].value})")
                .ToList();

            if (missing.Count == 0 && extra.Count == 0 && changed.Count == 0)
                return;

            var msg = new List<string>();
            if (missing.Count > 0) msg.Add($"missing from config-defaults.tsv ({missing.Count}): {string.Join(", ", missing)}");
            if (extra.Count > 0) msg.Add($"in config-defaults.tsv but no longer in code ({extra.Count}): {string.Join(", ", extra)}");
            if (changed.Count > 0) msg.Add($"default value/type differs ({changed.Count}): {string.Join("; ", changed)}");

            Assert.Fail("Source/config-defaults.tsv is out of sync with PropertyManager defaults:\n" + string.Join("\n", msg) +
                "\nFix: run `ACE.Content.Tools configdefaults --write` (add `--migration-name=<YYYY-MM-DD-NN-Name>` if a default CHANGED) " +
                "and `ACE.Content.Tools configmetadata --write`, then commit both TSVs.");
        }

        // Mirrors ConfigDefaultsGenerator.FormatString (backslash first, then tab, LF, CR).
        private static string Escape(string value) => value == null
            ? string.Empty
            : value.Replace("\\", "\\\\").Replace("\t", "\\t").Replace("\n", "\\n").Replace("\r", "\\r");

        private static string FindInSourceTree(string relativePath)
        {
            var native = relativePath.Replace('/', Path.DirectorySeparatorChar);

            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            {
                var candidate = Path.Combine(dir.FullName, native);

                if (File.Exists(candidate))
                    return candidate;
            }

            return null;
        }
    }
}
