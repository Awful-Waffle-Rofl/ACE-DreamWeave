using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

using ACE.Server.Managers;
using ACE.Server.QuestTracker;
using ACE.Server.Tests.DriftTiers;
using ACE.Server.Tests.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Content/sql/patches/bloodstone_factory_flag_permanent.sql: the Bloodstone Factory flag is permanent. The patch's statements are applied, in file order,
    /// to an in-memory copy of retail Sir Donovan's (43804) emote rows, and the resulting sets are then run for a fake character.
    /// </summary>
    [TestClass]
    public class BloodstoneFactoryFlagTests
    {
        private const uint Donovan = 43804, FinalShard = 43826;
        private const int Give = 6, Use = 7, QuestSuccess = 12, QuestFailure = 13;
        private const int Tell = 10, InqQuest = 21, StampQuest = 22, InqQuestSolves = 30, EraseQuest = 31;

        private const string Started = "BloodstoneFactoryStarted_0211";
        private const string Completed = "BloodstoneFactoryCompleted_0211";
        private const string Lab = "CanEnterLordKastellarsLab";

        private const string FlagBackTell = "You have been through those wards before, and Kuyiza's enchantment still holds on you. The pillar to the Bloodstone Factory will answer you whenever you need it.";

        private static readonly string[] Greeting = { "Greetings.", "My name is Sir Donovan.", "If you find any information" };

        private sealed class Row
        {
            public int Order, Type;
            public string Message;
            public long? Min;

            public override string ToString() => $"#{Order} t{Type} '{Message}' min {Min}";
        }

        private sealed class Emote
        {
            public uint Object;
            public int Category;
            public long? Wcid;
            public string Quest;
            public List<Row> Actions = new List<Row>();
        }

        private static string Root() => ClassAbilityAffinityDeclarationTests.RepoRoot();

        private static string PatchText() => File.ReadAllText(Path.Combine(Root(), "Content", "sql", "patches", "bloodstone_factory_flag_permanent.sql")).Replace("\r\n", "\n");

        private static Emote Set(uint obj, int category, long? wcid, params (int Type, string Message)[] actions)
            => new Emote { Object = obj, Category = category, Wcid = wcid, Actions = actions.Select((a, i) => new Row { Order = i, Type = a.Type, Message = a.Message }).ToList() };

        /// <summary>Retail rows (ace_world_prod, 2026-12-23), plus two decoys carrying the same erase that the patch must not reach.</summary>
        private static List<Emote> Retail() => new List<Emote>
        {
            Set(Donovan, Give, FinalShard,
                (12, null), (Tell, "successful"), (Tell, "done well"), (Tell, "put that power to work"), (18, "salvaged supplies"), (49, null), (113, null), (34, null),
                (EraseQuest, Lab), (EraseQuest, Started), (StampQuest, Completed),
                (3, null), (3, null), (3, null), (3, null), (Tell, "not specialized"), (Tell, "other than the wand"), (102, "LegendaryQuestsA")),
            Set(Donovan, Use, null, (5, null), (12, null), (Tell, Greeting[0]), (Tell, Greeting[1]), (Tell, Greeting[2])),
            Set(Donovan, Give, 70363, (EraseQuest, Started)),
            Set(1, Give, FinalShard, (EraseQuest, Started)),
        };

        // ------------------------------------------------------------------ applying the patch

        private static void Apply(List<Emote> db)
        {
            var sql = Regex.Replace(PatchText(), @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);
            sql = Regex.Replace(sql, @"(^|(?<=;))[ \t]*--[^\n]*$", string.Empty, RegexOptions.Multiline);

            string header = null;
            Emote inserted = null;

            foreach (var st in sql.Split(';').Select(s => s.Trim()).Where(s => s.Length > 0))
            {
                if (st.StartsWith("DELETE a FROM `weenie_properties_emote_action`", StringComparison.Ordinal))
                {
                    var where = Where(st);

                    foreach (var e in db.Where(e => where.Set("e.object_Id", e.Object.ToString()) && where.Set("e.category", e.Category.ToString()) && where.Set("e.weenie_Class_Id", e.Wcid?.ToString())))
                        e.Actions.RemoveAll(a => where.Set("a.type", a.Type.ToString()) && where.Set("a.message", a.Message));

                    where.AssertColumns("e.object_Id", "e.category", "e.weenie_Class_Id", "a.type", "a.message");
                }
                else if (st.StartsWith("DELETE FROM `weenie_properties_emote_action`", StringComparison.Ordinal))
                {
                    var where = Where(st);
                    Assert.IsTrue(where.Set("emote_Id", "@use"), "the action delete is on the Use set");

                    foreach (var e in db.Where(e => e.Object == Donovan && e.Category == Use))
                        e.Actions.RemoveAll(a => where.Set("type", a.Type.ToString()) && where.Set("message", a.Message));

                    where.AssertColumns("emote_Id", "type", "message");
                }
                else if (st.StartsWith("DELETE FROM `weenie_properties_emote`", StringComparison.Ordinal))
                {
                    var where = Where(st);

                    db.RemoveAll(e => where.Set("object_Id", e.Object.ToString()) && where.Set("category", e.Category.ToString()) && where.Set("quest", e.Quest));
                    where.AssertColumns("object_Id", "category", "quest");
                }
                else if (st.StartsWith("INSERT INTO `weenie_properties_emote` (", StringComparison.Ordinal))
                {
                    StringAssert.Matches(st, new Regex($@"VALUES \({Donovan}, "), "every set is on Sir Donovan");
                    header = st;

                    var parsed = DriftTierClaimChainTests.Parse(st + ";").Single();
                    inserted = new Emote { Object = Donovan, Category = parsed.Category, Wcid = parsed.Wcid, Quest = parsed.Quest };
                    db.Add(inserted);
                }
                else if (st.StartsWith("INSERT INTO `weenie_properties_emote_action` (", StringComparison.Ordinal))
                {
                    var toUse = st.Contains("SELECT @use,");
                    var parsed = toUse
                        ? DriftTierClaimChainTests.Parse(st + ";").Single()
                        : DriftTierClaimChainTests.Parse(header + ";\n" + st + ";").Single();
                    var target = toUse ? db.Single(e => e.Object == Donovan && e.Category == Use) : inserted;

                    target.Actions.AddRange(parsed.Actions.Select(a => new Row
                    {
                        Order = a.Order, Type = a.Type, Message = a.Message, Min = a.Min,
                    }));
                }
                else
                    Assert.IsTrue(st.StartsWith("SET @", StringComparison.Ordinal) || st.StartsWith("UPDATE `weenie` SET `last_Modified`", StringComparison.Ordinal), "a statement this test does not model: " + st);
            }
        }

        /// <summary>The AND-joined equality / IN conditions of one DELETE. A column the statement does not name matches every row.</summary>
        private sealed class Conditions
        {
            private readonly Dictionary<string, List<string>> wanted = new Dictionary<string, List<string>>();

            public void Add(string column, IEnumerable<string> values) => wanted.Add(column, values.ToList());

            public bool Set(string column, string value)
            {
                return !wanted.TryGetValue(column, out var values) || (value != null && values.Contains(value, StringComparer.OrdinalIgnoreCase));
            }

            /// <summary>The statement matches on exactly these columns: a dropped one widens it, a new one is not modelled.</summary>
            public void AssertColumns(params string[] columns) => CollectionAssert.AreEquivalent(columns, wanted.Keys.ToArray(), string.Join(", ", wanted.Keys));
        }

        private static Conditions Where(string statement)
        {
            var conditions = new Conditions();
            var clause = Regex.Split(statement, @"\bWHERE\b").Last();

            foreach (var part in Regex.Split(clause, @"\bAND\b").Select(p => p.Trim()))
            {
                var m = Regex.Match(part, @"^(?:(\w)\.)?`(\w+)` (?:= (.+)|IN \((.+)\))$");
                Assert.IsTrue(m.Success, "a condition this test cannot read: " + part);

                var column = (m.Groups[1].Success ? m.Groups[1].Value + "." : "") + m.Groups[2].Value;
                var values = m.Groups[3].Success ? new[] { m.Groups[3].Value } : m.Groups[4].Value.Split(',');

                conditions.Add(column, values.Select(v => v.Trim().Trim('\'')));
            }

            return conditions;
        }

        private static List<Emote> Patched()
        {
            var db = Retail();
            Apply(db);
            return db;
        }

        // ------------------------------------------------------------------ running a set for a character

        /// <summary>Quest name to number of solves. Returns the lines told.</summary>
        private static List<string> Run(List<Emote> db, int category, long? wcid, Dictionary<string, int> quests)
        {
            var told = new List<string>();
            Run(db, db.Single(e => e.Object == Donovan && e.Category == category && e.Wcid == wcid), quests, told);
            return told;
        }

        private static void Run(List<Emote> db, Emote set, Dictionary<string, int> quests, List<string> told)
        {
            // EmoteManager runs a set by list position over the actions sorted by order, so a gap in the numbers is not a stop.
            foreach (var a in set.Actions.OrderBy(a => a.Order))
            {
                var name = a.Message == null ? null : QuestManager.GetQuestName(a.Message);
                var solves = name != null && quests.TryGetValue(name, out var n) ? n : 0;

                void Branch(bool success)
                {
                    // The set lookup compares the whole message, @comment included; no set means silence.
                    var next = db.SingleOrDefault(e => e.Object == Donovan && e.Category == (success ? QuestSuccess : QuestFailure)
                                                       && string.Equals(e.Quest, a.Message, StringComparison.OrdinalIgnoreCase));
                    if (next != null)
                        Run(db, next, quests, told);
                }

                switch (a.Type)
                {
                    case Tell:
                        told.Add(a.Message);
                        break;
                    case StampQuest:
                        quests[name] = solves + 1;
                        break;
                    case EraseQuest:
                        quests.Remove(name);
                        break;
                    case InqQuestSolves:
                        Branch(solves >= (a.Min ?? int.MinValue));
                        break;
                    case InqQuest:
                        Assert.AreEqual(Started, name, "only the max_Solves 1 flag is modelled here: a held one cannot be solved again, so it reads as success");
                        Branch(solves > 0);
                        break;
                }
            }
        }

        private static Dictionary<string, int> Quests(params (string Name, int Solves)[] held)
            => held.ToDictionary(h => h.Name, h => h.Solves, StringComparer.OrdinalIgnoreCase);

        // ------------------------------------------------------------------ the shard hand-in

        [TestMethod]
        public void ShardHandIn_KeepsTheFactoryFlag()
        {
            var quests = Quests((Lab, 1), (Started, 1));

            Run(Patched(), Give, FinalShard, quests);

            CollectionAssert.AreEquivalent(new[] { Started, Completed }, quests.Keys.ToArray(), "the factory flag stays, the lab flag is still erased, the completion is stamped");
        }

        [TestMethod]
        public void ShardHandIn_OnlyTheOneEraseIsRemoved()
        {
            var expected = Retail();
            Assert.AreEqual(1, expected[0].Actions.RemoveAll(a => a.Type == EraseQuest && a.Message == Started), "fixture");

            var patched = Patched();

            for (var i = 0; i < expected.Count; i++)
            {
                if (expected[i].Category == Use)
                    continue;

                CollectionAssert.AreEqual(expected[i].Actions.Select(a => a.ToString()).ToArray(), patched[i].Actions.Select(a => a.ToString()).ToArray(), $"set {i}");
            }
        }

        // ------------------------------------------------------------------ talking to him

        private static void AssertGreetingThen(List<string> told, params string[] extra)
        {
            Assert.AreEqual(Greeting.Length + extra.Length, told.Count, string.Join(" | ", told));
            CollectionAssert.AreEqual(Greeting.Concat(extra).ToArray(), told.ToArray());
        }

        [TestMethod]
        public void Veteran_WithoutTheFlag_GetsItOnce_WithTheTell()
        {
            var db = Patched();
            var quests = Quests((Completed, 3));

            AssertGreetingThen(Run(db, Use, null, quests), FlagBackTell);
            Assert.AreEqual(1, quests[Started]);
            CollectionAssert.AreEquivalent(new[] { Started, Completed }, quests.Keys.ToArray());

            AssertGreetingThen(Run(db, Use, null, quests));
            Assert.AreEqual(1, quests[Started], "stamped once");
        }

        [TestMethod]
        public void PlayerHoldingTheFlag_GetsNoExtraLine()
        {
            var quests = Quests((Started, 1), (Completed, 1));

            AssertGreetingThen(Run(Patched(), Use, null, quests));
            Assert.AreEqual(1, quests[Started]);
        }

        [TestMethod]
        public void PlayerWhoNeverFinished_GetsNoFlagAndNoExtraLine()
        {
            var db = Patched();
            var fresh = Quests();
            var midQuest = Quests((Lab, 1));

            AssertGreetingThen(Run(db, Use, null, fresh));
            AssertGreetingThen(Run(db, Use, null, midQuest));

            Assert.AreEqual(0, fresh.Count);
            CollectionAssert.AreEquivalent(new[] { Lab }, midQuest.Keys.ToArray());
        }

        // ------------------------------------------------------------------ the patch itself

        [TestMethod]
        public void ApplyingTwice_Converges()
        {
            string[] Dump(List<Emote> db) => db.Select(e => $"{e.Object} c{e.Category} w{e.Wcid} {e.Quest}: {string.Join("; ", e.Actions)}").ToArray();

            var once = Patched();
            var twice = Patched();
            Apply(twice);

            CollectionAssert.AreEqual(Dump(once), Dump(twice));
        }

        [TestMethod]
        public void Header_InvalidatesDonovan_AndTheFileIsAscii()
        {
            var text = PatchText();

            StringAssert.Contains(text, $"-- @invalidate: weenie:{Donovan}\n");
            Assert.IsTrue(text.All(c => c < 128), "ASCII only");
        }

        // ------------------------------------------------------------------ the quest guide

        [TestMethod]
        public void QuestGuide_RepeatPlayer_IsNotSentBackToStepOne()
        {
            var catalog = QuestGuideCatalog.Load(Path.Combine(Root(), "Content", QuestGuideCatalog.FolderName));
            var guide = catalog.Get("BloodstoneInvestigation");
            Assert.IsNotNull(guide, string.Join("\n", catalog.Diagnostics));

            // The character as the patched hand-in leaves it: factory flag held, lab flag erased.
            var quests = Quests((Lab, 1), (Started, 1));
            Run(Patched(), Give, FinalShard, quests);

            var facts = new FakeTrackerFacts();
            foreach (var quest in quests)
                facts.Stamp(quest.Key, quest.Value);

            var finished = QuestTrackerEvaluator.Evaluate(guide, facts);
            Assert.IsTrue(finished.Complete);
            Assert.AreEqual(-1, finished.CurrentIndex);

            // Even without the completion stamp, the held factory flag carries every earlier step (the erased lab flag included).
            var next = QuestTrackerEvaluator.Evaluate(guide, facts.Erase(Completed));
            Assert.AreEqual("stockpile", next.CurrentStep?.Id);
        }
    }
}
