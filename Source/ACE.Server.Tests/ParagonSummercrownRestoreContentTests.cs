using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Content pins for Content/sql/patches/paragon_summercrown_restore.sql, which replaces the Summercrown hold
    /// and restores the retail Paragon chain (levels 1-50) on wcid 53451 with three owner-ruled fixes: step 46's
    /// essence TakeItems, steps 37/47 no longer erasing LegendaryQuestCounter_0913, and the price named by two
    /// Luminance refusals. Pure file parsing of the
    /// committed SQL (an emote-aware statement scanner) against quest-audit/data/emote_quest_graph.tsv.
    /// </summary>
    [TestClass]
    public class ParagonSummercrownRestoreContentTests
    {
        private const int Summercrown = 53451;
        private const string CounterQuest = "LegendaryQuestCounter_0913";
        private const int EmoteTakeItems = 74;
        private const int EmoteEraseQuest = 31;
        private const int EmoteSetQuestCompletions = 70;
        private const int EmoteInqQuestSolves = 30;

        private sealed class EmoteSet
        {
            public int Category;
            public string Quest;       // null when NULL
            public int? Wcid;
            public List<Dictionary<string, string>> Actions = new List<Dictionary<string, string>>();
        }

        // ---- the retail graph rows (quest-audit/data/emote_quest_graph.tsv, wcid 53451) ----

        // The flattened graph omits the action at order 1 of Refuse sets 38352 and 38353 (the CorruptedAmber26 and
        // CheckStart GotoSets) and the Tell at order 1 of Give set 38354. They are in the retail rows (checked
        // against ace_world_loadtest) and in the restore unit, so they are added to the expectation here.
        private static readonly string[] GraphOmissions =
        {
            "1||67|CorruptedAmber26|0|0",
            "1||67|CheckStart|0|0",
            "6||10|Very well, you may start my challenges over from scratch.|0|0",
        };

        private static string Key(string category, string quest, string type, string a, string b, string c)
            => string.Join("|", category, quest, type, a, b, c);

        [TestMethod]
        public void Restore_matches_retail_except_the_three_fixes()
        {
            var root = RepoRoot();
            var expected = new List<string>();
            foreach (var line in File.ReadAllLines(Path.Combine(root, "quest-audit", "data", "emote_quest_graph.tsv"), Encoding.Unicode))
            {
                var f = line.Split('\t');
                if (f.Length != 7 || f[0] != Summercrown.ToString()) continue;
                expected.Add(Key(f[1], f[2], f[3], f[4], f[5], f[6]));
            }
            Assert.AreEqual(599, expected.Count, "retail graph rows for 53451");
            expected.AddRange(GraphOmissions);

            // Fix 2: three erase actions of LegendaryQuestCounter_0913 are gone.
            foreach (var quest in new[] { "LegendaryQuestCounter_0913@30-999", "LegendaryQuestCounter_0913@40-999", "LegendaryQuestsB" })
                Assert.IsTrue(expected.Remove(Key("12", quest, "31", CounterQuest, "0", "0")), $"graph lacks the retail erase in {quest}");
            // Fix 1: three TakeItems rows now name their own essence.
            foreach (var (branch, essence) in new[] { ("_3", "53366"), ("_4", "53362"), ("_5", "53364") })
            {
                var q = "ParagonWeapons@45-45" + branch;
                Assert.IsTrue(expected.Remove(Key("12", q, "74", "", "53360", "1")), $"graph lacks the retail 53360 take in {q}");
                expected.Add(Key("12", q, "74", "", essence, "1"));
            }
            // Fix 3: two Luminance refusals name the price of their own step.
            foreach (var (quest, retail, price) in new[] { ("AvailableLuminance_100000-1500000_2", "200,000", "100,000"), ("AvailableLuminance_200000-1500000_2", "300,000", "200,000") })
            {
                string Refusal(string amount) => Key("23", quest, "10", $"As you do not carry enough Luminance within you to empower the gems, return to me when you have at least {amount} Luminance.", "0", "0");
                Assert.IsTrue(expected.Remove(Refusal(retail)), $"graph lacks the retail refusal in {quest}");
                expected.Add(Refusal(price));
            }

            var sets = ParseSets();
            var actual = new List<string>();
            foreach (var s in sets)
                foreach (var a in s.Actions)
                {
                    var type = int.Parse(a["type"]);
                    if (type == 12 || type == 36) continue; // not in the flattened graph; pinned by count below
                    var msg = Str(a, "message");
                    string x, y, z;
                    switch (type)
                    {
                        case 3: case 74: case 76:
                            x = type == 76 ? msg : ""; y = a["weenie_Class_Id"]; z = a["stack_Size"]; break;
                        case 112:
                            x = ""; y = "0"; z = "0"; break;
                        default:
                            x = msg; y = "0"; z = "0"; break;
                    }
                    actual.Add(Key(s.Category.ToString(), s.Quest ?? "", type.ToString(), x, y, z));
                }

            var missing = expected.Except(actual).Take(5).ToList();
            var extra = actual.Except(expected).Take(5).ToList();
            Assert.AreEqual(expected.Count, actual.Count, $"row count; missing {string.Join(" ## ", missing)}; extra {string.Join(" ## ", extra)}");
            Assert.IsTrue(expected.OrderBy(k => k, StringComparer.Ordinal).SequenceEqual(actual.OrderBy(k => k, StringComparer.Ordinal)),
                $"rows differ; missing {string.Join(" ## ", missing)}; extra {string.Join(" ## ", extra)}");

            // Counts taken from the retail rows in ace_world_loadtest (the hold's header records the same 364 sets).
            Assert.AreEqual(364, sets.Count);
            Assert.AreEqual(630, sets.Sum(s => s.Actions.Count), "633 retail actions minus the three removed erases");
            var byCategory = sets.GroupBy(s => s.Category).ToDictionary(g => g.Key, g => g.Count());
            CollectionAssert.AreEquivalent(
                new Dictionary<int, int> { [1] = 28, [6] = 1, [7] = 1, [12] = 96, [13] = 96, [22] = 39, [23] = 39, [32] = 64 },
                byCategory);
            Assert.AreEqual(30, sets.SelectMany(s => s.Actions).Count(a => a["type"] == "12"), "TurnToTarget actions");
            Assert.AreEqual(1, sets.SelectMany(s => s.Actions).Count(a => a["type"] == "36"), "level-gate action");
        }

        [TestMethod]
        public void Step_46_takes_each_named_essence()
        {
            var sets = ParseSets();
            // The branch is entered through a Refuse set (category 1) for one essence wcid; that set's
            // InqQuestSolves names the QuestSuccess set the hand-in runs.
            var branchEssence = new Dictionary<string, int>();
            foreach (var s in sets.Where(s => s.Category == 1))
                foreach (var a in s.Actions.Where(a => a["type"] == EmoteInqQuestSolves.ToString()))
                {
                    var q = Str(a, "message");
                    if (q.StartsWith("ParagonWeapons@45-45_", StringComparison.Ordinal))
                        branchEssence[q] = s.Wcid.Value;
                }
            CollectionAssert.AreEquivalent(
                new Dictionary<string, int>
                {
                    ["ParagonWeapons@45-45_2"] = 53360, // Essence of Zerzelikyr
                    ["ParagonWeapons@45-45_3"] = 53366, // Essence of Wind Fury
                    ["ParagonWeapons@45-45_4"] = 53362, // Essence of Norshuntyr
                    ["ParagonWeapons@45-45_5"] = 53364, // Essence of Night Brier
                }, branchEssence);

            foreach (var kv in branchEssence)
            {
                var success = sets.Single(s => s.Category == 12 && s.Quest == kv.Key);
                var takes = success.Actions.Where(a => a["type"] == EmoteTakeItems.ToString()).ToList();
                Assert.AreEqual(1, takes.Count, kv.Key);
                Assert.AreEqual(kv.Value.ToString(), takes[0]["weenie_Class_Id"], $"{kv.Key} must take the essence its branch names");
            }
            Assert.AreEqual(4, sets.Where(s => s.Category == 12 && s.Quest != null && s.Quest.StartsWith("ParagonWeapons@45-45_", StringComparison.Ordinal))
                .Select(s => s.Actions.Single(a => a["type"] == EmoteTakeItems.ToString())["weenie_Class_Id"]).Distinct().Count(),
                "four branches, four different essences");
        }

        [TestMethod]
        public void No_action_erases_LegendaryQuestCounter_0913()
        {
            var actions = ParseSets().SelectMany(s => s.Actions).ToList();
            var offenders = actions.Where(a =>
                (a["type"] == EmoteEraseQuest.ToString() || a["type"] == EmoteSetQuestCompletions.ToString())
                && string.Equals(Str(a, "message"), CounterQuest, StringComparison.OrdinalIgnoreCase)).ToList();
            Assert.AreEqual(0, offenders.Count, "John's (51962) counter must not be erased or reset by the Paragon chain");
            // Positive control: the chain's own LegendaryQuestsA/B erases are still there, so the scan sees erases.
            Assert.AreEqual(8, actions.Count(a => a["type"] == EmoteEraseQuest.ToString()), "retail had 11 erases, 3 removed");
            Assert.IsTrue(actions.Any(a => a["type"] == EmoteEraseQuest.ToString() && Str(a, "message") == "LegendaryQuestsA"));
        }

        [TestMethod]
        public void Every_luminance_step_checks_quotes_spends_and_refuses_the_same_price()
        {
            const string inqInt64Stat = "114", inqYesNo = "75", spendLuminance = "112", tell = "10";
            var sets = ParseSets();
            var steps = 0;

            foreach (var check in sets.SelectMany(s => s.Actions).Where(a => a["type"] == inqInt64Stat))
            {
                var key = Str(check, "message");
                var price = long.Parse(check["min_64"]);
                var quoted = price.ToString("N0", System.Globalization.CultureInfo.InvariantCulture) + " Luminance";

                var prompt = sets.Single(s => s.Category == 22 && s.Quest == key).Actions.Single(a => a["type"] == inqYesNo);
                StringAssert.Contains(Str(prompt, "test_String"), " " + quoted, $"{key} prompt");

                var spend = sets.Single(s => s.Category == 22 && s.Quest == Str(prompt, "message")).Actions.Single(a => a["type"] == spendLuminance);
                Assert.AreEqual(price, long.Parse(spend["amount_64"]), $"{key} spend");

                var refusal = sets.Single(s => s.Category == 23 && s.Quest == key).Actions.Single(a => a["type"] == tell);
                StringAssert.Contains(Str(refusal, "message"), " " + quoted, $"{key} refusal");

                steps++;
            }

            Assert.AreEqual(10, steps, "Luminance steps");
        }

        // Slow: scans every file under Content/ (thousands, growing with content), 4-7 s on CI runners.
        [TestMethod]
        [TestCategory("Slow")]
        public void Hold_unit_is_gone()
        {
            var root = RepoRoot();
            Assert.IsFalse(File.Exists(Path.Combine(root, "Content", "sql", "patches", "paragon_summercrown_hold.sql")));
            Assert.IsTrue(File.Exists(Path.Combine(root, "Content", "sql", "patches", "paragon_summercrown_restore.sql")));
            // prod-manifest-exclude.txt is skipped: its Paragon 51-55 block (#2090) is held by owner ruling and
            // carries a prose pointer to the old file name that the owner has not asked to be edited.
            var refs = Directory.EnumerateFiles(Path.Combine(root, "Content"), "*", SearchOption.AllDirectories)
                .Where(p => Path.GetFileName(p) != "prod-manifest-exclude.txt")
                .Where(p => File.ReadAllText(p).Contains("patches/paragon_summercrown_hold"))
                .ToList();
            CollectionAssert.AreEqual(new List<string>(), refs);
        }

        // ---- SQL scanning ----

        private static string Str(Dictionary<string, string> a, string col) => a.TryGetValue(col, out var v) && v != null && v != "NULL" ? Unquote(v) : null;

        private static string Unquote(string v) => v.StartsWith("'", StringComparison.Ordinal) ? v.Substring(1, v.Length - 2).Replace("''", "'") : v;

        private static List<EmoteSet> ParseSets()
        {
            var sql = File.ReadAllText(Path.Combine(RepoRoot(), "Content", "sql", "patches", "paragon_summercrown_restore.sql"));
            var sets = new List<EmoteSet>();
            foreach (var stmt in Statements(sql))
            {
                if (stmt.StartsWith("INSERT INTO `weenie_properties_emote`", StringComparison.Ordinal))
                {
                    var (cols, rows) = ParseInsert(stmt);
                    foreach (var r in rows)
                    {
                        Assert.AreEqual("53451", r["object_Id"]);
                        sets.Add(new EmoteSet
                        {
                            Category = int.Parse(r["category"]),
                            Quest = Str(r, "quest"),
                            Wcid = r["weenie_Class_Id"] == "NULL" ? (int?)null : int.Parse(r["weenie_Class_Id"]),
                        });
                    }
                }
                else if (stmt.StartsWith("INSERT INTO `weenie_properties_emote_action`", StringComparison.Ordinal))
                {
                    var (cols, rows) = ParseInsert(stmt);
                    foreach (var r in rows)
                    {
                        Assert.AreEqual("@e", r["emote_Id"]);
                        sets[sets.Count - 1].Actions.Add(r.Where(kv => kv.Value != "NULL").ToDictionary(kv => kv.Key, kv => kv.Value));
                    }
                }
            }
            return sets;
        }

        /// <summary>Statements of the file with comments removed, split on top-level semicolons.</summary>
        private static List<string> Statements(string sql)
        {
            var result = new List<string>();
            var sb = new StringBuilder();
            for (int i = 0; i < sql.Length; i++)
            {
                char c = sql[i];
                if (c == '\'')
                {
                    sb.Append(c);
                    for (i++; i < sql.Length; i++)
                    {
                        sb.Append(sql[i]);
                        if (sql[i] == '\'')
                        {
                            if (i + 1 < sql.Length && sql[i + 1] == '\'') { sb.Append('\''); i++; }
                            else break;
                        }
                    }
                }
                else if (c == '/' && i + 1 < sql.Length && sql[i + 1] == '*') i = sql.IndexOf("*/", i + 2, StringComparison.Ordinal) + 1;
                else if (c == '-' && i + 1 < sql.Length && sql[i + 1] == '-') { while (i < sql.Length && sql[i] != '\n') i++; }
                else if (c == ';') { result.Add(sb.ToString().Trim()); sb.Clear(); }
                else sb.Append(c);
            }
            return result.Where(s => s.Length > 0).ToList();
        }

        private static (List<string> cols, List<Dictionary<string, string>> rows) ParseInsert(string stmt)
        {
            int open = stmt.IndexOf('(');
            int close = stmt.IndexOf(')', open);
            var cols = stmt.Substring(open + 1, close - open - 1).Split(',').Select(c => c.Trim().Trim('`')).ToList();
            int valuesAt = stmt.IndexOf("VALUES", close, StringComparison.Ordinal);
            var rows = new List<Dictionary<string, string>>();
            for (int i = valuesAt + 6; i < stmt.Length; i++)
            {
                if (stmt[i] != '(') continue;
                var vals = new List<string>();
                var cur = new StringBuilder();
                for (i++; i < stmt.Length; i++)
                {
                    char c = stmt[i];
                    if (c == '\'')
                    {
                        cur.Append(c);
                        for (i++; i < stmt.Length; i++)
                        {
                            cur.Append(stmt[i]);
                            if (stmt[i] == '\'')
                            {
                                if (i + 1 < stmt.Length && stmt[i + 1] == '\'') { cur.Append('\''); i++; }
                                else break;
                            }
                        }
                    }
                    else if (c == ',') { vals.Add(cur.ToString().Trim()); cur.Clear(); }
                    else if (c == ')') { vals.Add(cur.ToString().Trim()); break; }
                    else cur.Append(c);
                }
                Assert.AreEqual(cols.Count, vals.Count, "column/value count in: " + string.Join(",", vals));
                rows.Add(cols.Zip(vals, (k, v) => (k, v)).ToDictionary(t => t.k, t => t.v));
            }
            return (cols, rows);
        }

        private static string RepoRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                if (Directory.Exists(Path.Combine(dir.FullName, "Content")) && Directory.Exists(Path.Combine(dir.FullName, "quest-audit")))
                    return dir.FullName;
                dir = dir.Parent;
            }
            Assert.Fail($"Could not locate the repo root (Content/ and quest-audit/) from {AppContext.BaseDirectory}.");
            return null;
        }
    }
}
