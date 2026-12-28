using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Server.Entity.AccountVault;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Pins Database/Updates/Shard/2026-12-18-00-Beast-Effigy-50-Kills-Existing-Items.sql to the C# composers and to the
    /// shipped content. The migration rewrites stored Name/LongDesc text with hard-coded literals, because nothing recomposes
    /// a held token's strings on read; if MuleFormToken's wording changes, or an effigy weenie is added or dropped, an edit to
    /// one side without the other fails here instead of leaving held and fresh tokens disagreeing.
    /// Pure file parsing, no database, no PropertyManager.
    /// </summary>
    [TestClass]
    public class EffigyKillTargetMigrationTests
    {
        private const string MigrationFile = "2026-12-18-00-Beast-Effigy-50-Kills-Existing-Items.sql";

        private static readonly int[] Effigies = { 1003152, 1003154, 1003155, 1003156, 1003903 };

        private static string Migration => File.ReadAllText(Path.Combine(RepoDir("Database", "Updates", "Shard"), MigrationFile));

        [TestMethod]
        public void Completed_text_matches_ComposeLongDesc_for_a_complete_token()
        {
            var sql = Migration;

            // the migration builds: 'Attuned to ' + donor + '. Complete. Use in ...'
            var prefix = Regex.Match(sql, @"CONCAT\('(Attuned to )',\s*SUBSTRING").Groups[1].Value;
            var suffix = Regex.Match(sql, @"'(\. Complete\. Use in the Marketplace[^']*)'\)").Groups[1].Value;

            Assert.AreNotEqual("", prefix, "prefix literal not found in the migration");
            Assert.AreNotEqual("", suffix, "suffix literal not found in the migration");
            Assert.AreEqual(MuleFormToken.ComposeLongDesc("X", 50, 50), prefix + "X" + suffix);
            Assert.AreEqual(MuleFormToken.ComposeStatus("X", 50, 50) + " Use in the Marketplace to change the look of your /mule.", prefix + "X" + suffix);
        }

        [TestMethod]
        public void Old_count_phrases_match_what_a_filling_token_stored_at_100()
        {
            var sql = Migration;

            // the status line the migration searches for, built from CONCAT('. ', <n>, ' of 100 slain.')
            var tail = Regex.Match(sql, @"CONCAT\('\. ', st\.`value`, '( of 100 slain\.)'\)").Groups[1].Value;
            Assert.AreNotEqual("", tail, "status tail literal not found in the migration");

            var status = MuleFormToken.ComposeStatus("X", 63, 100);
            StringAssert.Contains(status, ". 63" + tail);
            StringAssert.StartsWith(status, "Attuned to X");

            // step 2's REPLACE pair: ' of 100 slain.' -> ' of 50 slain.', and the instructions' count
            StringAssert.Contains(sql, "REPLACE(REPLACE(ld.`value`, ' of 100 slain.', ' of 50 slain.')");
            Assert.AreEqual(MuleFormToken.ComposeStatus("X", 7, 50), MuleFormToken.ComposeStatus("X", 7, 100).Replace(" of 100 slain.", " of 50 slain."));

            var lead = Regex.Match(sql, @"'(Strike the killing blow on )100 of ', 'Strike the killing blow on 50 of '").Groups[1].Value;
            Assert.AreNotEqual("", lead, "instruction literals not found in the migration");
            StringAssert.StartsWith(MuleFormToken.ComposeFillingInstructions(100), lead + "100 of ");
            Assert.AreEqual(MuleFormToken.ComposeFillingInstructions(50), MuleFormToken.ComposeFillingInstructions(100).Replace(lead + "100 of ", lead + "50 of "));
        }

        [TestMethod]
        public void Rename_matches_ComposeName_in_both_states()
        {
            var sql = Migration;

            Assert.IsTrue(sql.Contains("SUBSTRING_INDEX(nm.`value`, ' (', 1), ' of the ',"), "rename expression changed");
            Assert.AreEqual("Beast Effigy (X)", MuleFormToken.ComposeName("Beast Effigy", "X", complete: false));
            Assert.AreEqual("Beast Effigy of the X", MuleFormToken.ComposeName("Beast Effigy", "X", complete: true));
        }

        [TestMethod]
        public void Wcid_list_in_every_statement_equals_the_effigy_list()
        {
            var lists = Regex.Matches(Migration, @"weenie_Class_Id`\s+IN\s*\(([^)]*)\)").Cast<Match>()
                .Select(m => m.Groups[1].Value.Split(',').Select(s => int.Parse(s.Trim())).OrderBy(i => i).ToArray())
                .ToList();

            Assert.IsTrue(lists.Count >= 5, "expected a wcid list in each statement");

            foreach (var l in lists)
                CollectionAssert.AreEqual(Effigies.OrderBy(i => i).ToArray(), l);
        }

        [TestMethod]
        public void Wcid_list_equals_the_weenies_carrying_the_MuleFormToken_bool()
        {
            var dir = RepoDir("Content", "sql", "weenies");
            var rx = new Regex(@"\(\s*(\d+),\s*9053,\s*True\s*\)");

            var carriers = Directory.EnumerateFiles(dir, "*.sql")
                .SelectMany(f => rx.Matches(File.ReadAllText(f)).Cast<Match>().Select(m => int.Parse(m.Groups[1].Value)))
                .Distinct().OrderBy(i => i).ToArray();

            CollectionAssert.AreEqual(Effigies.OrderBy(i => i).ToArray(), carriers,
                "a weenie carrying MuleFormToken (9053) is missing from, or extra in, the migration's wcid list");
        }

        [TestMethod]
        public void Step_two_only_touches_tokens_under_the_new_target()
        {
            var sql = Migration;
            var i = sql.IndexOf("/* 2. Every", StringComparison.Ordinal);
            var j = sql.IndexOf("/* 3. Cap", StringComparison.Ordinal);
            var step2 = sql.Substring(i, j - i);

            StringAssert.Contains(step2, "`type` = 92");
            StringAssert.Contains(step2, "st.`value` < 50");
        }

        private static string RepoDir(params string[] parts)
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);

            while (dir != null)
            {
                var candidate = Path.Combine(new[] { dir.FullName }.Concat(parts).ToArray());

                if (Directory.Exists(candidate))
                    return candidate;

                dir = dir.Parent;
            }

            Assert.Fail($"Could not locate {string.Join("/", parts)} by walking up from {AppContext.BaseDirectory}.");
            return null;
        }
    }
}
