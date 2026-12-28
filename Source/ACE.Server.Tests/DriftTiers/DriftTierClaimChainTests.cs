using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>
    /// The Drifted Summoning reward claim as emote content: Defense Captain Tulmada (weenies/1008758) and the late claim on the retail start
    /// Tulmada (patches/drift_summoning_late_claim.sql). Pins the chain's order (owed check, timer, pack room, erase BEFORE the rewards), the
    /// stamp names against summoning.json, the quest row, the TEXT.md lines, and that the two NPCs carry the SAME claim sets.
    /// </summary>
    [TestClass]
    public class DriftTierClaimChainTests
    {
        // EmoteType / EmoteCategory ids, verified against ACE.Entity/Enum/EmoteType.cs and EmoteCategory.cs.
        private const int TakeItems = 74, Tell = 10, TurnToTarget = 12, InqQuest = 21, StampQuest = 22, EraseQuest = 31, AwardDecayingLevelXP = 9007,
            InqEvent = 51, InqPackSpace = 89, AwardLuminance = 113, GiveFiber = 9005;
        private const int CatRefuse = 1, CatUse = 7, CatQuestSuccess = 12, CatQuestFailure = 13, CatTestSuccess = 22, CatTestFailure = 23;

        private const string Owed = "DriftTier_summoning_RewardOwed";
        private const string Timer = "DriftSummoningReward";
        private const string Room = "DriftSummoningRewardRoom";

        // TEXT.md (drift-tier-summoning, 2026-12-01), verbatim.
        private const string AlreadyText = "You have already been rewarded for this. Rest while you can.";
        private const string NotEligibleText = "I did not see you on the field. The reward goes to those who held the line.";
        private const string GivenText = "You held the line against the Drift itself. Take this, and my thanks.";

        internal sealed class Act
        {
            public int Order, Type;
            public double Delay;
            public string Message;
            public long? Amount, Amount64, Min, Min64, Max64, Wcid, Stack;
            public double? Percent, MaxDbl;

            public override string ToString() => $"#{Order} t{Type} d{Delay} '{Message}' a{Amount} a64:{Amount64} p{Percent} d{MaxDbl} [{Min64},{Max64}]";
        }

        internal sealed class Set
        {
            public int Category;
            public string Quest;
            public long? Wcid;
            public List<Act> Actions = new List<Act>();
        }

        private static string Root() => ClassAbilityAffinityDeclarationTests.RepoRoot();

        private static string WeenieFile() => Path.Combine(Root(), "Content", "sql", "weenies", "1008758 Defense Captain Tulmada.sql");

        private static string PatchFile() => Path.Combine(Root(), "Content", "sql", "patches", "drift_summoning_late_claim.sql");

        private static string QuestFile() => Path.Combine(Root(), "Content", "sql", "quests", "DriftSummoningReward.sql");

        private static Set Find(List<Set> sets, int category, string quest)
        {
            var found = sets.Where(s => s.Category == category && s.Quest == quest).ToList();
            Assert.AreEqual(1, found.Count, $"exactly one set (category {category}, quest {quest ?? "NULL"})");
            return found[0];
        }

        private static void AssertSeq(Set set, params (int Type, string Message)[] expected)
        {
            var got = set.Actions.OrderBy(a => a.Order).ToList();
            Assert.AreEqual(expected.Length, got.Count, $"cat {set.Category} {set.Quest}: {string.Join("; ", got)}");

            for (var i = 0; i < expected.Length; i++)
            {
                Assert.AreEqual(i, got[i].Order, $"cat {set.Category} {set.Quest}: orders run 0..n");
                Assert.AreEqual(expected[i].Type, got[i].Type, $"cat {set.Category} {set.Quest} #{i}");
                Assert.AreEqual(expected[i].Message, got[i].Message, $"cat {set.Category} {set.Quest} #{i}");
            }
        }

        private static List<(int, string)> ClaimKeys() => new List<(int, string)>
        {
            (CatQuestSuccess, Owed), (CatQuestSuccess, Timer), (CatQuestFailure, Timer), (CatTestSuccess, Room), (CatTestFailure, Room),
        };

        [TestMethod]
        public void DefenseTulmada_Use_ChecksTheOwedStamp()
        {
            var sets = Parse(File.ReadAllText(WeenieFile()));

            Assert.AreEqual(1, sets.Count(s => s.Category == CatUse), "one Use emote set per NPC");
            AssertSeq(Find(sets, CatUse, null), (TurnToTarget, null), (InqQuest, Owed));
            AssertSeq(Find(sets, CatQuestFailure, Owed), (Tell, NotEligibleText));
            Assert.AreEqual(7, sets.Count, "Use, not-owed, and the five claim sets");
        }

        [TestMethod]
        public void ClaimChain_Order_EraseFirst_ThenRewards()
        {
            var sets = Parse(File.ReadAllText(WeenieFile()));

            AssertSeq(Find(sets, CatQuestSuccess, Owed), (InqQuest, Timer));
            AssertSeq(Find(sets, CatQuestSuccess, Timer), (Tell, AlreadyText));

            var room = Find(sets, CatQuestFailure, Timer);
            AssertSeq(room, (InqPackSpace, Room));
            Assert.AreEqual(1, room.Actions[0].Amount, "one free main-pack slot for the Fiber");

            var pay = Find(sets, CatTestSuccess, Room);
            AssertSeq(pay, (EraseQuest, Owed), (GiveFiber, null), (AwardDecayingLevelXP, null), (StampQuest, Timer), (Tell, GivenText));

            var full = Find(sets, CatTestFailure, Room);
            Assert.AreEqual(1, full.Actions.Count);
            Assert.AreEqual(Tell, full.Actions[0].Type);
            Assert.IsFalse(full.Actions.Any(a => a.Type == EraseQuest), "a full pack keeps the owed stamp");
        }

        [TestMethod]
        public void ClaimChain_PlaceholderAmounts()
        {
            var pay = Find(Parse(File.ReadAllText(WeenieFile())), CatTestSuccess, Room).Actions;

            var xp = pay.Single(a => a.Type == AwardDecayingLevelXP);
            Assert.AreEqual(300L, xp.Min, "anchor level");
            Assert.AreEqual(1.008307, xp.Percent, "growth per level above the anchor");
            Assert.IsNull(xp.Min64);
            Assert.IsNull(xp.Max64, "uncapped");

            // Luminance is the 9007 row's own opt-in (max_Dbl = 0.0002 = 0.02% of the XP credited; Player.GrantDecayingLevelXp), not a flat
            // AwardLuminance row (owner ruling 2026-12-04). The flat row is gone from the chain.
            Assert.AreEqual(0.0002, xp.MaxDbl, "luminance opt-in: 0.02% of the XP credited");
            Assert.IsFalse(pay.Any(a => a.Type == AwardLuminance), "no flat AwardLuminance row in the claim chain");
        }

        [TestMethod]
        public void OwedStamp_IsTheOneSummoningJsonStampsAtTheWin()
        {
            var json = File.ReadAllText(Path.Combine(Root(), "Content", "drift-tiers", "summoning.json"));
            var node = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });

            Assert.AreEqual(Owed, (string)node["stamps"]["rewardOwed"]);
            Assert.AreEqual(39387u, (uint)node["turnIn"]["npcWcid"], "sanity: this is the summoning tier");
        }

        [TestMethod]
        public void TimerQuest_IsTheRetail20HourShape()
        {
            var text = File.ReadAllText(QuestFile());
            var m = Regex.Match(text, @"VALUES \('DriftSummoningReward', (?<delta>-?\d+), (?<solves>-?\d+), '");

            Assert.IsTrue(m.Success, "quest row present");
            Assert.AreEqual("72000", m.Groups["delta"].Value, "20 h, like DefeatedTthuunReward");
            Assert.AreEqual("-1", m.Groups["solves"].Value, "unlimited solves");
        }

        [TestMethod]
        public void LateClaim_StartTulmada_SameClaimSets()
        {
            var weenie = Parse(File.ReadAllText(WeenieFile()));
            var patch = Parse(File.ReadAllText(PatchFile()));

            foreach (var (cat, quest) in ClaimKeys())
            {
                var a = Find(weenie, cat, quest).Actions.OrderBy(x => x.Order).Select(x => x.ToString()).ToList();
                var b = Find(patch, cat, quest).Actions.OrderBy(x => x.Order).Select(x => x.ToString()).ToList();

                CollectionAssert.AreEqual(a, b, $"cat {cat} {quest}: 39420's claim set must equal 1008758's");
            }

            Assert.AreEqual(ClaimKeys().Count + 2 + 3, patch.Count, "the patch adds only the claim sets, its not-owed set, the Use edit and the three Drifted-tome Refuse sets");
        }

        [TestMethod]
        public void LateClaim_OwedCheckReplacesTheRetailInqEvent()
        {
            var text = File.ReadAllText(PatchFile());
            var patch = Parse(text);

            var use = Find(patch, CatUse, null);
            Assert.AreEqual(1, use.Actions.Count);
            Assert.AreEqual(1, use.Actions[0].Order, "order 1, after retail's TurnToTarget");
            Assert.AreEqual(InqQuest, use.Actions[0].Type);
            Assert.AreEqual(Owed, use.Actions[0].Message);

            AssertSeq(Find(patch, CatQuestFailure, Owed), (InqEvent, "SummoningTthuunStarted"));

            StringAssert.Contains(text, "DELETE FROM `weenie_properties_emote_action` WHERE `emote_Id` = @use AND `order` = 1 AND `type` IN (21, 51);",
                "the patch converges: retail's InqEvent and a prior run's InqQuest are both removed before the insert");
            StringAssert.Contains(text, "-- @invalidate: weenie:39420");
            Assert.AreEqual(1, Regex.Matches(text, @"WHERE @use IS NOT NULL").Count, "the Use edit is guarded on @use");
        }

        private const string DriftedTomeRefuseText = "These are not the books I asked for. Break the ritual first - then find me in the valley and show me these.";

        [TestMethod]
        public void LateClaim_StartTulmada_RefusesEachDriftedTome_TakingNothing()
        {
            var text = File.ReadAllText(PatchFile());
            var refuse = Parse(text).Where(s => s.Category == CatRefuse).ToList();

            CollectionAssert.AreEquivalent(new long?[] { 1008755, 1008756, 1008757 }, refuse.Select(s => s.Wcid).ToList(), "one Refuse set per Drifted tome, no others");

            foreach (var set in refuse)
            {
                AssertSeq(set, (TurnToTarget, null), (Tell, DriftedTomeRefuseText));
                Assert.IsFalse(set.Actions.Any(a => a.Type == TakeItems), "a Refuse set here never consumes the tome");
            }

            StringAssert.Contains(text, "DELETE FROM `weenie_properties_emote`\n WHERE `object_Id` = 39420 AND `category` = 1 AND `weenie_Class_Id` IN (1008755, 1008756, 1008757);",
                "the Refuse sets are deleted before they are re-added (idempotent)");

            var json = File.ReadAllText(Path.Combine(Root(), "Content", "drift-tiers", "summoning.json"));
            StringAssert.Contains(json, "\"npcWcid\": 39387", "the turn-in is the reward Tulmada, not 39420");
        }

        [TestMethod]
        public void DefenseTulmada_IsNamedCaptainTulmada_AndHasTheHumanEffectTable()
        {
            var text = File.ReadAllText(WeenieFile());

            StringAssert.Contains(text, "VALUES (1008758,   1, 'Captain Tulmada') /* Name");
            StringAssert.Contains(text, "(1008758,  22, 0x34000004) /* PhysicsEffectTable", "a heal on him needs a PhysicsEffectTable to show its visual");
        }

        /// <summary>
        /// The owed check is an InqQuest on a stamp with NO quest row: QuestManager.CanSolve is then false (GetNextSolveTime returns MaxValue
        /// for an unknown quest), so InqQuest reads "has it" as QuestSuccess. A quest row for any DriftTier_ name would give it a timer
        /// and could flip a held stamp to QuestFailure, silently refusing an owed reward.
        /// </summary>
        [TestMethod]
        public void NoQuestRow_DefinesADriftTierStamp()
        {
            var offenders = Directory.EnumerateFiles(Path.Combine(Root(), "Content", "sql"), "*.sql", SearchOption.AllDirectories)
                .Where(f => Regex.IsMatch(File.ReadAllText(f), @"INSERT INTO `quest`[^;]*'DriftTier_", RegexOptions.IgnoreCase))
                .Select(Path.GetFileName)
                .ToList();

            Assert.AreEqual(0, offenders.Count, "quest rows for DriftTier_ stamps: " + string.Join(", ", offenders));
            Assert.IsTrue(File.Exists(QuestFile()), "positive control: the scan sees Content/sql/quests");
            Assert.IsTrue(Regex.IsMatch(File.ReadAllText(QuestFile()), @"INSERT INTO `quest`[^;]*'DriftSummoningReward'"), "positive control: the pattern matches a real quest row");
        }

        [TestMethod]
        public void Files_AreAscii()
        {
            foreach (var f in new[] { WeenieFile(), PatchFile(), QuestFile() })
            {
                var bytes = File.ReadAllBytes(f);
                Assert.IsTrue(bytes.All(b => b == 9 || b == 10 || b == 13 || (b >= 32 && b < 127)), $"{Path.GetFileName(f)}: ASCII only");
            }
        }

        // ---- a small emote SQL reader: VALUES rows (weenie files) and guarded SELECT ... FROM DUAL rows (patches) ----

        internal static List<Set> Parse(string sql)
        {
            var sets = new List<Set>();
            Set current = null;
            Set use = null;

            foreach (var st in Statements(sql))
            {
                if (st.StartsWith("INSERT INTO `weenie_properties_emote` (", StringComparison.Ordinal))
                {
                    var (cols, rows) = Rows(st);
                    var r = rows.Single();
                    current = new Set { Category = int.Parse(Leading(r[cols.IndexOf("category")])), Quest = Str(r[cols.IndexOf("quest")]), Wcid = Long(r[cols.IndexOf("weenie_Class_Id")]) };
                    sets.Add(current);
                }
                else if (st.StartsWith("INSERT INTO `weenie_properties_emote_action` (", StringComparison.Ordinal))
                {
                    var (cols, rows) = Rows(st);

                    foreach (var r in rows)
                    {
                        string V(string c) => r[cols.IndexOf(c)];

                        Set target;

                        if (V("emote_Id") == "@use")
                        {
                            if (use == null)
                                sets.Add(use = new Set { Category = CatUse });

                            target = use;
                        }
                        else
                        {
                            Assert.IsNotNull(current, "action rows with no preceding emote header");
                            target = current;
                        }

                        Assert.AreEqual(40, cols.Count, "an emote action insert names all 40 columns (extent is NOT NULL)");
                        Assert.AreEqual("1", V("extent"), "extent 1");

                        target.Actions.Add(new Act
                        {
                            Order = int.Parse(V("order")),
                            Type = int.Parse(V("type")),
                            Delay = double.Parse(V("delay"), CultureInfo.InvariantCulture),
                            Message = Str(V("message")),
                            Amount = Long(V("amount")),
                            Amount64 = Long(V("amount_64")),
                            Min = Long(V("min")),
                            Min64 = Long(V("min_64")),
                            Max64 = Long(V("max_64")),
                            Wcid = Long(V("weenie_Class_Id")),
                            Stack = Long(V("stack_Size")),
                            Percent = V("percent") == "NULL" ? null : double.Parse(V("percent"), CultureInfo.InvariantCulture),
                            MaxDbl = V("max_Dbl") == "NULL" ? null : double.Parse(V("max_Dbl"), CultureInfo.InvariantCulture),
                        });
                    }
                }
            }

            return sets;
        }

        private static string Leading(string v) => v.Trim();

        private static long? Long(string v) => v == "NULL" ? null : long.Parse(v);

        private static string Str(string v)
        {
            if (v == "NULL")
                return null;

            Assert.IsTrue(v.Length >= 2 && v[0] == '\'' && v[v.Length - 1] == '\'', $"expected a quoted string, got {v}");
            return v.Substring(1, v.Length - 2).Replace("''", "'");
        }

        /// <summary>The column list and every row of one INSERT, as raw value strings.</summary>
        private static (List<string> Cols, List<List<string>> Rows) Rows(string st)
        {
            var open = st.IndexOf('(');
            var close = st.IndexOf(')', open);
            var cols = st.Substring(open + 1, close - open - 1).Split(',').Select(c => c.Trim().Trim('`')).ToList();
            var rest = st.Substring(close + 1).Trim();
            var rows = new List<List<string>>();

            if (rest.StartsWith("VALUES", StringComparison.Ordinal))
            {
                foreach (var tuple in TopLevelGroups(rest.Substring(6)))
                    rows.Add(SplitTop(tuple));
            }
            else
            {
                foreach (var part in SplitOutsideQuotes(rest, "UNION ALL"))
                {
                    var p = part.Trim();
                    Assert.IsTrue(p.StartsWith("SELECT ", StringComparison.Ordinal), $"a row is SELECT ...: {p}");
                    var from = LastIndexOutsideQuotes(p, " FROM DUAL");
                    Assert.IsTrue(from > 0, $"a row ends FROM DUAL: {p}");
                    rows.Add(SplitTop(p.Substring(7, from - 7)));
                }
            }

            foreach (var r in rows)
                Assert.AreEqual(cols.Count, r.Count, $"row width: {string.Join(", ", r)}");

            return (cols, rows);
        }

        private static IEnumerable<string> TopLevelGroups(string s)
        {
            var depth = 0;
            var inStr = false;
            var start = -1;

            for (var i = 0; i < s.Length; i++)
            {
                var ch = s[i];

                if (inStr)
                {
                    if (ch == '\'') { if (i + 1 < s.Length && s[i + 1] == '\'') i++; else inStr = false; }
                    continue;
                }

                if (ch == '\'') inStr = true;
                else if (ch == '(') { if (depth++ == 0) start = i + 1; }
                else if (ch == ')') { if (--depth == 0) yield return s.Substring(start, i - start); }
            }
        }

        private static List<string> SplitTop(string s)
        {
            var parts = new List<string>();
            var sb = new StringBuilder();
            var inStr = false;
            var depth = 0;

            for (var i = 0; i < s.Length; i++)
            {
                var ch = s[i];

                if (inStr)
                {
                    sb.Append(ch);
                    if (ch == '\'') { if (i + 1 < s.Length && s[i + 1] == '\'') { sb.Append('\''); i++; } else inStr = false; }
                    continue;
                }

                if (ch == '\'') inStr = true;
                if (ch == '(') depth++;
                if (ch == ')') depth--;

                if (ch == ',' && depth == 0) { parts.Add(sb.ToString().Trim()); sb.Clear(); }
                else sb.Append(ch);
            }

            parts.Add(sb.ToString().Trim());

            // "12 /* Use */" style comments are already stripped by Statements; the category column keeps only its number.
            return parts;
        }

        private static List<string> SplitOutsideQuotes(string s, string sep)
        {
            var parts = new List<string>();
            var inStr = false;
            var last = 0;

            for (var i = 0; i < s.Length; i++)
            {
                if (s[i] == '\'') { if (inStr && i + 1 < s.Length && s[i + 1] == '\'') { i++; continue; } inStr = !inStr; continue; }

                if (!inStr && string.CompareOrdinal(s, i, sep, 0, sep.Length) == 0)
                {
                    parts.Add(s.Substring(last, i - last));
                    last = i + sep.Length;
                    i = last - 1;
                }
            }

            parts.Add(s.Substring(last));
            return parts;
        }

        private static int LastIndexOutsideQuotes(string s, string needle)
        {
            var inStr = false;
            var found = -1;

            for (var i = 0; i < s.Length; i++)
            {
                if (s[i] == '\'') { if (inStr && i + 1 < s.Length && s[i + 1] == '\'') { i++; continue; } inStr = !inStr; continue; }

                if (!inStr && string.CompareOrdinal(s, i, needle, 0, needle.Length) == 0)
                    found = i;
            }

            return found;
        }

        /// <summary>Removes /* */ and -- comments outside strings and splits on ';' outside strings, collapsing whitespace.</summary>
        private static List<string> Statements(string sql)
        {
            var result = new List<string>();
            var sb = new StringBuilder();
            var inStr = false;

            for (var i = 0; i < sql.Length; i++)
            {
                var ch = sql[i];

                if (inStr)
                {
                    sb.Append(ch);
                    if (ch == '\'') { if (i + 1 < sql.Length && sql[i + 1] == '\'') { sb.Append('\''); i++; } else inStr = false; }
                    continue;
                }

                if (ch == '\'') { inStr = true; sb.Append(ch); continue; }

                if (ch == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
                {
                    var end = sql.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    i = end < 0 ? sql.Length : end + 1;
                    sb.Append(' ');
                    continue;
                }

                if (ch == '-' && i + 1 < sql.Length && sql[i + 1] == '-')
                {
                    var end = sql.IndexOf('\n', i);
                    i = end < 0 ? sql.Length : end;
                    sb.Append(' ');
                    continue;
                }

                if (ch == ';')
                {
                    var stmt = Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
                    if (stmt.Length > 0) result.Add(stmt);
                    sb.Clear();
                    continue;
                }

                sb.Append(ch);
            }

            return result;
        }
    }
}
