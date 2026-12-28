using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using ACE.Common;
using ACE.Server.Managers.Analytics;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Pins the web client telemetry settings: off by default, retention 180 days, set on stage and prod.
    /// </summary>
    [TestClass]
    public class WebTelemetryConfigTests
    {
        [TestMethod]
        public void Defaults_FileEmpty_Retention180()
        {
            var s = new GameConfiguration();

            Assert.AreEqual(string.Empty, s.WebTelemetryFile);
            Assert.AreEqual(180u, s.AnalyticsWebClientRetentionDays);
        }

        [TestMethod]
        public void RetentionDays_ClampedToOneAndThirtySixFiveHundred()
        {
            Assert.AreEqual(36500, AnalyticsManager.WebClientRetentionDays(new GameConfiguration { AnalyticsWebClientRetentionDays = uint.MaxValue }));
            Assert.AreEqual(1, AnalyticsManager.WebClientRetentionDays(new GameConfiguration { AnalyticsWebClientRetentionDays = 0 }));
            Assert.AreEqual(180, AnalyticsManager.WebClientRetentionDays(new GameConfiguration()));
        }

        [TestMethod]
        public void ProdAndStageTemplates_SetWebTelemetryFile()
        {
            foreach (var template in new[] { "deploy/prod/Config.js.template", "deploy/stage/Config.js.template" })
            {
                var lines = SettingLines(template);

                Assert.AreEqual(1, lines.Count, template);
                StringAssert.Contains(lines[0], "\"WebTelemetryFile\": \"/telemetry/first-minute.ndjson\"");
            }
        }

        private static List<string> SettingLines(string relativePath)
        {
            var path = FindInSourceTree(relativePath);
            Assert.IsNotNull(path, $"Could not find {relativePath} by walking up from {AppContext.BaseDirectory}. This test pins a deployed config value and must never pass without reading the file.");

            return File.ReadAllLines(path)
                .Select(l => l.Trim())
                .Where(l => !l.StartsWith("//") && l.Contains("\"WebTelemetryFile\""))
                .ToList();
        }

        private static string FindInSourceTree(string relativePath)
        {
            var native = relativePath.Replace('/', Path.DirectorySeparatorChar);

            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            {
                var candidate = Path.Combine(dir.FullName, native);

                if (File.Exists(candidate) || Directory.Exists(candidate))
                    return candidate;
            }

            return null;
        }
    }
}
