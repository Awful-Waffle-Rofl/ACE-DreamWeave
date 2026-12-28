using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using MySqlConnector;

using ACE.Common;
using ACE.Server.Managers.Analytics;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Live MySQL probe for the web client first-minute pipeline: the writer, the prune and every Grafana panel's SQL
    /// meet a real MySQL here, which nothing else in the test suite does. Env-gated and in the Probe category, so CI's
    /// TestCategory!=Probe filter skips it. It creates ONLY its own throwaway ace_analytics_probe_xxxxxxxx database and
    /// drops it in a finally; it never names ace_analytics or any ACE database.
    ///
    /// Env: ACE_ANALYTICS_PROBE_USER (required, must be able to CREATE and DROP a database; Inconclusive when absent),
    /// ACE_ANALYTICS_PROBE_PASSWORD, ACE_ANALYTICS_PROBE_HOST (default 127.0.0.1), ACE_ANALYTICS_PROBE_PORT (default 3306).
    /// </summary>
    [TestClass]
    [TestCategory("Probe")]
    public class WebClientFirstMinuteDbProbeTests
    {
        public TestContext TestContext { get; set; }

        private sealed class ProbeDb
        {
            public MySqlConfiguration Cfg;
            public string ConnString;
        }

        private static ProbeDb CreateProbeConfig()
        {
            var user = Environment.GetEnvironmentVariable("ACE_ANALYTICS_PROBE_USER");
            if (string.IsNullOrEmpty(user))
                Assert.Inconclusive("ACE_ANALYTICS_PROBE_USER is not set; the live MySQL probe did not run.");

            var host = Environment.GetEnvironmentVariable("ACE_ANALYTICS_PROBE_HOST");
            var portText = Environment.GetEnvironmentVariable("ACE_ANALYTICS_PROBE_PORT");
            var cfg = new MySqlConfiguration
            {
                Host = string.IsNullOrEmpty(host) ? "127.0.0.1" : host,
                Port = uint.TryParse(portText, out var port) ? port : 3306,
                Database = "ace_analytics_probe_" + Guid.NewGuid().ToString("N").Substring(0, 8),
                Username = user,
                Password = Environment.GetEnvironmentVariable("ACE_ANALYTICS_PROBE_PASSWORD") ?? "",
            };

            return new ProbeDb
            {
                Cfg = cfg,
                ConnString = $"server={cfg.Host};port={cfg.Port};database={cfg.Database};user={cfg.Username};password={cfg.Password};{cfg.ConnectionOptions}",
            };
        }

        private static readonly Regex ProbeDbName = new Regex("^ace_analytics_probe_[0-9a-f]{8}$", RegexOptions.CultureInvariant);

        private static void DropDatabase(MySqlConfiguration cfg)
        {
            // Defence in depth: only ever drop a database this class named itself.
            if (!ProbeDbName.IsMatch(cfg.Database))
                throw new InvalidOperationException("Refusing to drop a database that is not a probe database.");

            var serverConn = $"server={cfg.Host};port={cfg.Port};user={cfg.Username};password={cfg.Password};{cfg.ConnectionOptions}";
            using var conn = new MySqlConnection(serverConn);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"DROP DATABASE IF EXISTS `{cfg.Database}`;";
            cmd.ExecuteNonQuery();
        }

        /// <summary>
        /// Drops the probe database and reports the number of probe databases still present. A drop failure is written to
        /// TestContext as a warning and never thrown, so it cannot replace the real failure of the test body.
        /// </summary>
        private void DropAndCountLeftovers(MySqlConfiguration cfg)
        {
            try
            {
                DropDatabase(cfg);
            }
            catch (Exception ex)
            {
                TestContext.WriteLine($"WARNING: dropping probe database {cfg.Database} failed: {ex.GetType().Name}: {ex.Message}");
            }

            try
            {
                var serverConn = $"server={cfg.Host};port={cfg.Port};user={cfg.Username};password={cfg.Password};{cfg.ConnectionOptions}";
                using var conn = new MySqlConnection(serverConn);
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SHOW DATABASES LIKE 'ace\\_analytics\\_probe\\_%';";
                int count = 0;
                using (var reader = cmd.ExecuteReader())
                    while (reader.Read())
                        count++;
                TestContext.WriteLine($"leftover probe databases (SHOW DATABASES LIKE 'ace_analytics_probe_%'): {count}");
            }
            catch (Exception ex)
            {
                TestContext.WriteLine($"WARNING: leftover probe database check failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        private static string Line(string eid, DateTime tsUtc, string rest) =>
            "{\"outcome\":\"first_minute\",\"eid\":\"" + eid + "\",\"t\":\"" + tsUtc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'") + "\"" +
            (string.IsNullOrEmpty(rest) ? "" : "," + rest) + "}";

        private static WebClientFirstMinuteRow Parse(string line)
        {
            var result = WebTelemetryLine.TryParse(Encoding.UTF8.GetBytes(line), out var row);
            Assert.AreEqual(WebTelemetryLineResult.Ok, result, "seed line did not parse: " + line);
            return row;
        }

        /// <summary>
        /// Seed rows covering the paths the dashboard branches on: a plain row, a hidden start, a null gpu, an extra,
        /// a context loss, a null canvas and zoom, and a second entry of the same trace.
        /// </summary>
        private static List<WebClientFirstMinuteRow> SeedRows(DateTime now)
        {
            return new List<WebClientFirstMinuteRow>
            {
                // 0: ordinary desktop row with an unmapped key (-> extra)
                Parse(Line("aaaaaaaa01", now.AddMinutes(-5),
                    "\"entryIndex\":1,\"trace\":\"t1\",\"build\":\"b100\",\"era\":\"eor\",\"exit\":\"closed_tab\",\"leftAfterMs\":60000,\"resumed\":false,\"startedHidden\":false," +
                    "\"frames\":900,\"worldFrames\":880,\"frameMedianMs\":16,\"frameP95Ms\":24,\"frameMaxMs\":120,\"frameMeanMs\":17,\"workMedianMs\":8,\"workP95Ms\":12," +
                    "\"drawCalls\":420,\"triangles\":210000,\"contextLost\":false,\"contextLossCount\":0,\"gpu\":\"discrete\",\"gpuName\":\"NVIDIA RTX 3060\"," +
                    "\"browser\":\"chrome\",\"browserMajor\":131,\"os\":\"windows\",\"cores\":12,\"memGb\":8,\"dpr\":1,\"canvasW\":1920,\"canvasH\":1080,\"zoomPct\":100," +
                    "\"renderScalePct\":100,\"msaaOff\":false,\"drawDistanceSteps\":0,\"worldDrawnMs\":1800,\"landblock\":\"A9B4\",\"somethingNew\":{\"k\":[1,2]}")),
                // 1: hidden start (the dashboard excludes these from fps panels), null gpu, 3 days old
                Parse(Line("aaaaaaaa02", now.AddDays(-3),
                    "\"entryIndex\":2,\"trace\":\"t1\",\"build\":\"b100\",\"exit\":\"hidden\",\"startedHidden\":true,\"frameMedianMs\":200,\"frameP95Ms\":400," +
                    "\"browser\":\"firefox\",\"os\":\"linux\",\"dpr\":1.25,\"zoomPct\":110")),
                // 2: integrated gpu, slow, stepped-down quality
                Parse(Line("aaaaaaaa03", now.AddMinutes(-4),
                    "\"entryIndex\":1,\"build\":\"b101\",\"exit\":\"closed_tab\",\"startedHidden\":false,\"frameMedianMs\":40,\"frameP95Ms\":90,\"gpu\":\"integrated\"," +
                    "\"gpuName\":\"Intel UHD 620\",\"browser\":\"edge\",\"os\":\"windows\",\"dpr\":2,\"canvasW\":2560,\"canvasH\":1440,\"zoomPct\":125," +
                    "\"renderScalePct\":75,\"drawDistanceSteps\":2")),
                // 3: context lost, no canvas, no zoom, no frame data worth a fps band
                Parse(Line("aaaaaaaa04", now.AddMinutes(-3),
                    "\"entryIndex\":1,\"build\":\"b101\",\"exit\":\"disconnected\",\"contextLost\":true,\"contextLossCount\":2,\"frameMedianMs\":0,\"gpu\":\"discrete\"," +
                    "\"browser\":\"chrome\",\"os\":\"mac\"")),
                // 4: very slow
                Parse(Line("aaaaaaaa05", now.AddMinutes(-2),
                    "\"entryIndex\":1,\"build\":\"b101\",\"exit\":\"closed_tab\",\"startedHidden\":false,\"frameMedianMs\":80,\"frameP95Ms\":160,\"gpu\":\"integrated\"," +
                    "\"gpuName\":\"Intel UHD 620\",\"browser\":\"chrome\",\"os\":\"windows\",\"dpr\":1,\"canvasW\":800,\"canvasH\":600,\"zoomPct\":100")),
                // 5: a re-entry (entry_index 2) of trace t1 that the default Entries filter drops
                Parse(Line("aaaaaaaa06", now.AddMinutes(-1),
                    "\"entryIndex\":2,\"trace\":\"t1\",\"build\":\"b100\",\"exit\":\"closed_tab\",\"startedHidden\":false,\"frameMedianMs\":20,\"frameP95Ms\":30,\"gpu\":\"discrete\"," +
                    "\"browser\":\"chrome\",\"os\":\"windows\"")),
            };
        }

        private static long Scalar(MySqlConnection conn, string sql)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            return Convert.ToInt64(cmd.ExecuteScalar());
        }

        [TestMethod]
        public void Roundtrip_InsertIgnoreDedupes_PruneHonoursCutoff()
        {
            var probe = CreateProbeConfig();
            try
            {
                AnalyticsDatabase.Initialize(probe.Cfg);

                var now = DateTime.UtcNow;
                var seed = SeedRows(now);
                var rows = new List<WebClientFirstMinuteRow> { seed[0], seed[1] };

                Assert.AreEqual(2, AnalyticsDatabase.WriteWebClientFirstMinutes(rows), "first write inserts both rows");
                Assert.AreEqual(0, AnalyticsDatabase.WriteWebClientFirstMinutes(rows), "the same eids again are ignored");

                using var conn = new MySqlConnection(probe.ConnString);
                conn.Open();
                Assert.AreEqual(2, Scalar(conn, "SELECT COUNT(*) FROM `web_client_first_minute`;"), "no duplicate rows after the retry");
                Assert.AreEqual(1, Scalar(conn, "SELECT JSON_VALID(`extra`) FROM `web_client_first_minute` WHERE `eid` = 'aaaaaaaa01';"), "extra is valid JSON");
                Assert.AreEqual(1, Scalar(conn, "SELECT COUNT(*) FROM `web_client_first_minute` WHERE `extra` IS NOT NULL;"), "only the row with an unmapped key has an extra");
                Assert.AreEqual(1, Scalar(conn, "SELECT `started_hidden` FROM `web_client_first_minute` WHERE `eid` = 'aaaaaaaa02';"));
                Assert.AreEqual(1, Scalar(conn, "SELECT COUNT(*) FROM `web_client_first_minute` WHERE `gpu` IS NULL;"), "the null-gpu row stored NULL");

                AnalyticsDatabase.PruneWebClientFirstMinutes(1);

                Assert.AreEqual(1, Scalar(conn, "SELECT COUNT(*) FROM `web_client_first_minute`;"), "prune(1) drops the 3-day-old row only");
                Assert.AreEqual(1, Scalar(conn, "SELECT COUNT(*) FROM `web_client_first_minute` WHERE `eid` = 'aaaaaaaa01';"), "the fresh row survives");
            }
            finally
            {
                DropAndCountLeftovers(probe.Cfg);
            }
        }

        [TestMethod]
        public void DashboardSql_EveryPanelExecutes()
        {
            var probe = CreateProbeConfig();
            try
            {
                AnalyticsDatabase.Initialize(probe.Cfg);

                var seed = SeedRows(DateTime.UtcNow);
                Assert.AreEqual(seed.Count, AnalyticsDatabase.WriteWebClientFirstMinutes(seed));

                // ACE_ANALYTICS_PROBE_DASHBOARD overrides the file under test; it exists only to prove the walker fails
                // loudly on a panel without SQL (point it at a scratch copy, never edit the real dashboard).
                var dashboardPath = Environment.GetEnvironmentVariable("ACE_ANALYTICS_PROBE_DASHBOARD");
                if (string.IsNullOrEmpty(dashboardPath))
                    dashboardPath = Path.Combine(RepoRoot(), "deploy", "monitoring", "grafana", "dashboards", "ace-web-client.json");
                using var doc = JsonDocument.Parse(File.ReadAllText(dashboardPath));
                var root = doc.RootElement;

                var allValues = new Dictionary<string, string>();
                var variableQueries = new List<(string Name, string Sql)>();
                foreach (var v in root.GetProperty("templating").GetProperty("list").EnumerateArray())
                {
                    var name = v.GetProperty("name").GetString();
                    if (v.TryGetProperty("allValue", out var av) && av.ValueKind == JsonValueKind.String)
                        allValues[name] = av.GetString();
                    if (v.GetProperty("type").GetString() == "query")
                        variableQueries.Add((name, v.GetProperty("query").GetString()));
                }

                foreach (var name in new[] { "browser", "os", "gpu" })
                    Assert.IsTrue(allValues.ContainsKey(name), $"variable {name} has no allValue");

                using var conn = new MySqlConnection(probe.ConnString);
                conn.Open();

                var failures = new List<string>();

                // The template variables' own queries.
                Assert.IsTrue(variableQueries.Count >= 3, "expected the browser, os and gpu query variables");
                foreach (var (name, sql) in variableQueries)
                {
                    var n = RunQuery(conn, sql, "variable " + name, failures);
                    TestContext.WriteLine($"variable {name} query: {n} rows");
                    if (n == 0)
                        failures.Add($"variable {name} query returned no rows against the seeded data");
                }

                // Every panel target, with the Grafana macros substituted as the brief pins them. Every panel that is not
                // text or row must execute at least one rawSql target; one that does not is a failure, never a silent skip.
                int expectedPanels = 0, executedPanels = 0;
                foreach (var panel in WalkPanels(root.GetProperty("panels")))
                {
                    var type = panel.GetProperty("type").GetString();
                    if (type == "text" || type == "row")
                        continue;

                    var id = panel.GetProperty("id").GetInt32();
                    if (panel.TryGetProperty("targets", out var targets) && targets.ValueKind == JsonValueKind.Array)
                        expectedPanels++;

                    int executedHere = 0;
                    if (targets.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var t in targets.EnumerateArray())
                        {
                            if (!t.TryGetProperty("rawSql", out var rs) || rs.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(rs.GetString()))
                                continue;
                            var sql = rs.GetString()
                                .Replace("$__timeFilter(ts_utc)", "ts_utc >= '2000-01-01' AND ts_utc < '2100-01-01'")
                                .Replace("${browser}", allValues["browser"])
                                .Replace("${os}", allValues["os"])
                                .Replace("${gpu}", allValues["gpu"])
                                .Replace("${entries}", "1")
                                .Replace("${topn}", "10");

                            if (sql.Contains('$'))
                            {
                                failures.Add($"panel {id} ({type}): unsubstituted '$' remains in: {sql}");
                                continue;
                            }

                            var n = RunQuery(conn, sql, "panel " + id, failures);
                            executedHere++;
                            TestContext.WriteLine($"panel {id} ({type}): {n} rows");
                        }
                    }

                    if (executedHere == 0)
                        failures.Add($"panel {id} ({type}) has no executed rawSql target");
                    else
                        executedPanels++;
                }

                TestContext.WriteLine($"panels with SQL executed: {executedPanels} of {expectedPanels} expected");
                Assert.AreEqual(0, failures.Count, string.Join(Environment.NewLine + "----" + Environment.NewLine, failures));
                Assert.AreEqual(expectedPanels, executedPanels, "every non-text, non-row panel with targets must execute SQL");
            }
            finally
            {
                DropAndCountLeftovers(probe.Cfg);
            }
        }

        private static int RunQuery(MySqlConnection conn, string sql, string label, List<string> failures)
        {
            try
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = sql;
                using var reader = cmd.ExecuteReader();
                int rows = 0;
                while (reader.Read())
                    rows++;
                return rows;
            }
            catch (Exception ex)
            {
                failures.Add($"{label} FAILED: {ex.GetType().Name}: {ex.Message}{Environment.NewLine}SQL: {sql}");
                return -1;
            }
        }

        private static IEnumerable<JsonElement> WalkPanels(JsonElement panels)
        {
            foreach (var p in panels.EnumerateArray())
            {
                yield return p;
                if (p.TryGetProperty("panels", out var nested) && nested.ValueKind == JsonValueKind.Array)
                    foreach (var n in WalkPanels(nested))
                        yield return n;
            }
        }

        private static string RepoRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);

            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "deploy", "monitoring", "grafana", "dashboards", "ace-web-client.json")))
                dir = dir.Parent;

            Assert.IsNotNull(dir, $"Could not find deploy/monitoring/grafana/dashboards/ace-web-client.json by walking up from {AppContext.BaseDirectory}");

            return dir.FullName;
        }
    }
}
