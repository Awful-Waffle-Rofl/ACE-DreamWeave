using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

using ACE.Server.Managers.Analytics;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Pins the web_client_first_minute DDL in ace_analytics.sql to the column map the parser, INSERT and ingester
    /// are built from. The table freezes on first deploy, so drift here fails every insert, only on stage.
    /// </summary>
    [TestClass]
    public class AnalyticsWebClientSchemaTests
    {
        private static readonly (string Name, string Type)[] Pinned =
        {
            ("id", "BIGINT UNSIGNED"),
            ("ts_utc", "DATETIME"),
            ("eid", "VARCHAR(32)"),
            ("entry_index", "INT UNSIGNED"),
            ("trace", "VARCHAR(32)"),
            ("build", "VARCHAR(64)"),
            ("era", "VARCHAR(32)"),
            ("exit", "VARCHAR(16)"),
            ("left_after_ms", "INT UNSIGNED"),
            ("resumed", "TINYINT(1)"),
            ("started_hidden", "TINYINT(1)"),
            ("frames", "INT UNSIGNED"),
            ("world_frames", "INT UNSIGNED"),
            ("frame_median_ms", "INT UNSIGNED"),
            ("frame_p95_ms", "INT UNSIGNED"),
            ("frame_max_ms", "INT UNSIGNED"),
            ("frame_mean_ms", "INT UNSIGNED"),
            ("work_median_ms", "INT UNSIGNED"),
            ("work_p95_ms", "INT UNSIGNED"),
            ("draw_calls", "INT UNSIGNED"),
            ("triangles", "INT UNSIGNED"),
            ("context_lost", "TINYINT(1)"),
            ("context_loss_count", "INT UNSIGNED"),
            ("gpu", "VARCHAR(16)"),
            ("gpu_name", "VARCHAR(96)"),
            ("browser", "VARCHAR(16)"),
            ("browser_major", "SMALLINT UNSIGNED"),
            ("os", "VARCHAR(16)"),
            ("cores", "SMALLINT UNSIGNED"),
            ("mem_gb", "DECIMAL(5,2)"),
            ("dpr", "DECIMAL(4,2)"),
            ("canvas_w", "SMALLINT UNSIGNED"),
            ("canvas_h", "SMALLINT UNSIGNED"),
            ("zoom_pct", "SMALLINT UNSIGNED"),
            ("render_scale_pct", "TINYINT UNSIGNED"),
            ("msaa_off", "TINYINT(1)"),
            ("draw_distance_steps", "TINYINT UNSIGNED"),
            ("world_drawn_ms", "INT UNSIGNED"),
            ("landblock", "VARCHAR(4)"),
            ("extra", "JSON"),
        };

        private static string RepoRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);

            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "ACE.Server", "Managers", "Analytics", "AnalyticsManager.cs")))
                dir = dir.Parent;

            Assert.IsNotNull(dir, $"Could not find ACE.Server/Managers/Analytics/AnalyticsManager.cs by walking up from {AppContext.BaseDirectory}");

            return dir.FullName;
        }

        private static string TableBody()
        {
            var sql = File.ReadAllText(Path.Combine(RepoRoot(), "ACE.Server", "Managers", "Analytics", "ace_analytics.sql"));
            var table = Regex.Match(sql, @"CREATE TABLE IF NOT EXISTS `web_client_first_minute` \((?<body>.*?)\n\) ENGINE=InnoDB", RegexOptions.Singleline);

            Assert.IsTrue(table.Success, "expected a CREATE TABLE IF NOT EXISTS `web_client_first_minute` block in ace_analytics.sql");

            return table.Groups["body"].Value;
        }

        [TestMethod]
        public void Ddl_ColumnsMatchPinnedMap()
        {
            var actual = new List<(string Name, string Type)>();

            foreach (var raw in TableBody().Split('\n'))
            {
                var m = Regex.Match(raw.Trim(), @"^`([a-z0-9_]+)`\s+(.+?)(?:\s+NOT NULL)?(?:\s+AUTO_INCREMENT)?(?:\s+NULL)?,(?:\s*--.*)?$");
                if (m.Success)
                    actual.Add((m.Groups[1].Value, m.Groups[2].Value));
            }

            Assert.AreEqual(Pinned.Length, actual.Count, "column count");
            CollectionAssert.AreEqual(Pinned.Select(p => $"{p.Name} {p.Type}").ToList(), actual.Select(p => $"{p.Name} {p.Type}").ToList());
        }

        [TestMethod]
        public void Ddl_HasPinnedNullabilityAndKeys()
        {
            var body = TableBody();

            StringAssert.Contains(body, "`id`                    BIGINT UNSIGNED NOT NULL AUTO_INCREMENT");
            StringAssert.Contains(body, "`ts_utc`                DATETIME NOT NULL");
            StringAssert.Contains(body, "`eid`                   VARCHAR(32) NOT NULL");
            Assert.AreEqual(37, Regex.Matches(body, @"(?<!NOT) NULL,").Count, "every other column is nullable");
            StringAssert.Contains(body, "PRIMARY KEY (`id`)");
            StringAssert.Contains(body, "UNIQUE KEY `ux_eid` (`eid`)");
            StringAssert.Contains(body, "KEY `ix_ts` (`ts_utc`)");
        }

        [TestMethod]
        public void WebClient_DdlInsertAndParserColumnsAgree()
        {
            var ddl = new List<string>();
            foreach (var raw in TableBody().Split('\n'))
            {
                var m = Regex.Match(raw.Trim(), @"^`([a-z0-9_]+)`\s+.+,(?:\s*--.*)?$");
                if (m.Success && m.Groups[1].Value != "id")
                    ddl.Add(m.Groups[1].Value);
            }

            var src = File.ReadAllText(Path.Combine(RepoRoot(), "ACE.Server", "Managers", "Analytics", "AnalyticsDatabase.cs"));
            var head = Regex.Match(src, "\"INSERT IGNORE INTO `web_client_first_minute` \\((?<cols>.*?)\\) VALUES ", RegexOptions.Singleline);
            Assert.IsTrue(head.Success, "expected an INSERT IGNORE INTO `web_client_first_minute` head in AnalyticsDatabase.cs");

            var joined = Regex.Replace(head.Groups["cols"].Value, "\"\\s*\\+\\s*\"", string.Empty);
            var insert = Regex.Matches(joined, "`([a-z0-9_]+)`").Select(m => m.Groups[1].Value).ToList();
            StringAssert.Contains(joined, "`exit`", "exit is a reserved word and must be backticked");

            var parser = WebTelemetryLine.MappedFields.Select(f => f.Column).Concat(new[] { "extra" }).ToList();

            Assert.AreEqual(39, ddl.Count, "DDL non-id columns");
            Assert.AreEqual(39, parser.Count, "parser columns plus extra");
            CollectionAssert.AreEqual(ddl, insert, "INSERT head vs DDL");
            CollectionAssert.AreEqual(ddl, parser, "parser MappedFields + extra vs DDL");
        }

        [TestMethod]
        public void InsertValues_BindEachFieldToItsNamedColumn()
        {
            var src = File.ReadAllText(Path.Combine(RepoRoot(), "ACE.Server", "Managers", "Analytics", "AnalyticsDatabase.cs"));
            var head = Regex.Match(src, "\"INSERT IGNORE INTO `web_client_first_minute` \\((?<cols>.*?)\\) VALUES ", RegexOptions.Singleline);
            Assert.IsTrue(head.Success);
            var joined = Regex.Replace(head.Groups["cols"].Value, "\"\\s*\\+\\s*\"", string.Empty);
            var columns = Regex.Matches(joined, "`([a-z0-9_]+)`").Select(m => m.Groups[1].Value).ToList();

            var ts = new DateTime(2026, 12, 9, 1, 2, 3, DateTimeKind.Utc);
            var row = new WebClientFirstMinuteRow
            {
                TsUtc = ts, Eid = "c_eid", EntryIndex = 101, Trace = "c_trace", Build = "c_build", Era = "c_era", Exit = "c_exit",
                LeftAfterMs = 102, Resumed = true, StartedHidden = false, Frames = 103, WorldFrames = 104,
                FrameMedianMs = 105, FrameP95Ms = 106, FrameMaxMs = 107, FrameMeanMs = 108, WorkMedianMs = 109, WorkP95Ms = 110,
                DrawCalls = 111, Triangles = 112, ContextLost = null, ContextLossCount = 113,
                Gpu = "c_gpu", GpuName = "c_gpuname", Browser = "c_browser", BrowserMajor = 114, Os = "c_os", Cores = 115,
                MemGb = 3.5m, Dpr = 1.75m, CanvasW = 116, CanvasH = 117, ZoomPct = 118, RenderScalePct = 119,
                MsaaOff = true, DrawDistanceSteps = 120, WorldDrawnMs = 121, Landblock = "c_lb", ExtraJson = "{\"c\":122}",
            };

            var expected = new Dictionary<string, object>
            {
                ["ts_utc"] = ts, ["eid"] = "c_eid", ["entry_index"] = 101, ["trace"] = "c_trace", ["build"] = "c_build",
                ["era"] = "c_era", ["exit"] = "c_exit", ["left_after_ms"] = 102, ["resumed"] = 1, ["started_hidden"] = 0,
                ["frames"] = 103, ["world_frames"] = 104, ["frame_median_ms"] = 105, ["frame_p95_ms"] = 106,
                ["frame_max_ms"] = 107, ["frame_mean_ms"] = 108, ["work_median_ms"] = 109, ["work_p95_ms"] = 110,
                ["draw_calls"] = 111, ["triangles"] = 112, ["context_lost"] = DBNull.Value, ["context_loss_count"] = 113,
                ["gpu"] = "c_gpu", ["gpu_name"] = "c_gpuname", ["browser"] = "c_browser", ["browser_major"] = 114,
                ["os"] = "c_os", ["cores"] = 115, ["mem_gb"] = 3.5m, ["dpr"] = 1.75m, ["canvas_w"] = 116, ["canvas_h"] = 117,
                ["zoom_pct"] = 118, ["render_scale_pct"] = 119, ["msaa_off"] = 1, ["draw_distance_steps"] = 120,
                ["world_drawn_ms"] = 121, ["landblock"] = "c_lb", ["extra"] = "{\"c\":122}",
            };

            var values = AnalyticsDatabase.WebClientFirstMinuteValues(row);

            Assert.AreEqual(39, expected.Count, "expected map covers every column");
            Assert.AreEqual(columns.Count, values.Length, "values vs INSERT head");
            for (int i = 0; i < columns.Count; i++)
            {
                Assert.IsTrue(expected.ContainsKey(columns[i]), $"no expectation for {columns[i]}");
                Assert.AreEqual(expected[columns[i]], values[i], $"column {columns[i]} (index {i}) is bound to the wrong field");
            }

            // Second bool row: with the first, every pair of bool columns differs in at least one row.
            var bools = AnalyticsDatabase.WebClientFirstMinuteValues(new WebClientFirstMinuteRow
            {
                TsUtc = ts, Eid = "c_eid2", Resumed = false, StartedHidden = true, ContextLost = true, MsaaOff = null,
            });
            var boolExpected = new Dictionary<string, object>
            {
                ["resumed"] = 0, ["started_hidden"] = 1, ["context_lost"] = 1, ["msaa_off"] = DBNull.Value,
            };
            foreach (var kv in boolExpected)
                Assert.AreEqual(kv.Value, bools[columns.IndexOf(kv.Key)], $"bool column {kv.Key} is bound to the wrong field");

            var nulls = AnalyticsDatabase.WebClientFirstMinuteValues(new WebClientFirstMinuteRow { TsUtc = ts, Eid = "c_eid" });
            Assert.AreEqual(39, nulls.Length);
            for (int i = 2; i < nulls.Length; i++)
                Assert.AreEqual(DBNull.Value, nulls[i], $"column {columns[i]} must bind DBNull when unset");
        }
    }
}
