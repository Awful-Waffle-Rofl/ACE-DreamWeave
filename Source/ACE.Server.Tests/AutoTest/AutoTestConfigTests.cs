using System;
using System.IO;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.AutoTest
{
    /// <summary>
    /// The /test family must never be armed on stage or prod: neither deploy Config template may set Server.AutoTestCommandsAllowed
    /// (the shard bool is not enough on its own, and a stage database dump carries shard rows).
    /// </summary>
    [TestClass]
    public class AutoTestConfigTests
    {
        [DataTestMethod]
        [DataRow("deploy/prod/Config.js.template")]
        [DataRow("deploy/stage/Config.js.template")]
        public void DeployTemplates_DoNotSetAutoTestCommandsAllowed(string template)
        {
            var path = FindInSourceTree(template);
            Assert.IsNotNull(path, $"Could not find {template} by walking up from {AppContext.BaseDirectory}. This test pins a deployed config value and must never pass without reading the file.");

            var lines = File.ReadAllLines(path).Select(l => l.Trim()).Where(l => !l.StartsWith("//")).ToList();

            Assert.IsTrue(lines.Count > 10, "the template was read");
            Assert.IsFalse(lines.Any(l => l.IndexOf("AutoTest", StringComparison.OrdinalIgnoreCase) >= 0), template + " must not mention AutoTest settings");
        }

        [TestMethod]
        public void ExampleConfig_ShipsTheKeyFalse()
        {
            var path = FindInSourceTree("Source/ACE.Server/Config.js.example") ?? FindInSourceTree("ACE.Server/Config.js.example");
            Assert.IsNotNull(path, "Config.js.example not found");

            var hits = File.ReadAllLines(path).Select(l => l.Trim()).Where(l => !l.StartsWith("//") && l.Contains("\"AutoTestCommandsAllowed\"")).ToList();

            Assert.AreEqual(1, hits.Count);
            StringAssert.Contains(hits[0], "false");
        }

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
