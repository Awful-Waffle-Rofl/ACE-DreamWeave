using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

using ACE.Server.WorldEvents;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// The shipped Content/events/axes folder, loaded the way the server loads it: every boss row in bosses.json must survive into the
    /// store. A boss is dropped when its rewardId names a profile the store does not hold (a typo, or a profile that was itself dropped
    /// for a bad bonus group) or its minionFamilyIds are malformed, and a dropped boss is only an "unknown boss" at the admin command,
    /// so this is where such a content mistake fails CI instead of prod.
    /// </summary>
    [TestClass]
    public class WorldEventShippedBossLinksTests
    {
        private static string FindAxesDir()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);

            while (dir != null)
            {
                var candidate = Path.Combine(dir.FullName, "Content", "events", "axes");

                if (Directory.Exists(candidate) && File.Exists(Path.Combine(candidate, "bosses.json")))
                    return candidate;

                dir = dir.Parent;
            }

            return null;
        }

        /// <summary>The bosses.json ids missing from the store loaded from <paramref name="axesDir"/>, with the diagnostics that name them.</summary>
        internal static List<string> DroppedBosses(string axesDir)
        {
            var store = WorldEventAxisStore.Load(axesDir);

            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(axesDir, "bosses.json")));

            return doc.RootElement.GetProperty("bosses").EnumerateArray()
                .Select(b => b.GetProperty("id").GetString())
                .Where(id => !store.Bosses.ContainsKey(id))
                .Select(id => id + ": " + string.Join(" | ", store.Diagnostics.Where(d => d.Contains("'" + id + "'"))))
                .ToList();
        }

        [TestMethod]
        public void EveryShippedBoss_SurvivesLoading()
        {
            var dir = FindAxesDir();

            if (dir == null)
                Assert.Inconclusive("Could not locate Content/events/axes by walking up from the test assembly -- skipping.");

            CollectionAssert.AreEqual(Array.Empty<string>(), DroppedBosses(dir), "a boss in bosses.json was dropped by the store");
        }

        [TestMethod]
        public void TheCheck_FailsWhenABossLinksToAMissingReward_AndWhenItsRewardWasDropped()
        {
            var dir = FindAxesDir();

            if (dir == null)
                Assert.Inconclusive("Could not locate Content/events/axes by walking up from the test assembly -- skipping.");

            var copy = Path.Combine(Path.GetTempPath(), "we-boss-links-" + Guid.NewGuid().ToString("N"));

            try
            {
                CopyAxes(dir, copy);
                Assert.AreEqual(0, DroppedBosses(copy).Count, "control: the untouched copy loads every boss");

                // 1. a boss naming a reward that does not exist
                var bosses = JsonDocument.Parse(File.ReadAllText(Path.Combine(copy, "bosses.json"))).RootElement.GetProperty("bosses").EnumerateArray().Select(b => b.GetRawText()).ToList();
                bosses.Add(@"{ ""id"": ""linked_boss"", ""displayName"": ""Linked"", ""wcid"": 1999990, ""rewardId"": ""no_such_reward"" }");
                File.WriteAllText(Path.Combine(copy, "bosses.json"), @"{ ""bosses"": [ " + string.Join(", ", bosses) + " ] }");

                var dropped = DroppedBosses(copy);
                Assert.AreEqual(1, dropped.Count);
                StringAssert.StartsWith(dropped[0], "linked_boss");

                // 2. the same boss naming a real profile that the store dropped for a bad bonus group
                var rewards = File.ReadAllText(Path.Combine(copy, "rewards.json"));
                var broken = @"{ ""id"": ""broken_present"", ""displayName"": ""B"", ""successCrateWcid"": 1, ""consolationCrateWcid"": 2, ""cacheWcid"": 3, " +
                             @"""participantsPerCache"": 8, ""claimWindowSeconds"": 300, ""bonusPickGroups"": [ { ""name"": ""g"", ""entries"": [ { ""wcid"": 0, ""qty"": 1, ""weight"": 1, ""scale"": ""stack"" } ] } ] }, ";
                File.WriteAllText(Path.Combine(copy, "rewards.json"), rewards.Replace(@"""rewards"": [", @"""rewards"": [ " + broken, StringComparison.Ordinal));
                File.WriteAllText(Path.Combine(copy, "bosses.json"), File.ReadAllText(Path.Combine(copy, "bosses.json")).Replace("no_such_reward", "broken_present"));

                dropped = DroppedBosses(copy);
                Assert.AreEqual(1, dropped.Count, string.Join(";", dropped));
                StringAssert.Contains(dropped[0], "may itself have been dropped");
            }
            finally
            {
                if (Directory.Exists(copy))
                    Directory.Delete(copy, true);
            }
        }

        private static void CopyAxes(string from, string to)
        {
            Directory.CreateDirectory(to);

            foreach (var file in Directory.GetFiles(from))
                File.Copy(file, Path.Combine(to, Path.GetFileName(file)));

            foreach (var sub in Directory.GetDirectories(from))
                CopyAxes(sub, Path.Combine(to, Path.GetFileName(sub)));
        }
    }
}
