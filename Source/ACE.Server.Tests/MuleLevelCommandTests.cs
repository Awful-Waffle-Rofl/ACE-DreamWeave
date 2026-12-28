using System;
using System.Collections.Generic;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Database.Models.Shard;
using ACE.Server.Command.Handlers;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Managers;
using ACE.Server.Tests.ThreadDungeons;

namespace ACE.Server.Tests
{
    /// <summary>
    /// The Developer command @mulelevel: argument parsing, the XP award that reaches a target level, the lower path
    /// (MuleLevelStore.SetLevel) and the replies. The store's database, clock, curve and cap are seams; no Player is built.
    /// Seeds mule_level_flush_seconds and restores everything in TestCleanup, so the class passes run alone.
    /// </summary>
    [TestClass]
    public class MuleLevelCommandTests
    {
        private const uint Account = 9301;
        private const uint Drudge = 1003150;
        private const uint Guid = 0x50000B01;

        private List<AccountMuleLevel> stored;
        private List<AccountMuleLevel> saves;
        private int best;

        private Func<uint, (bool, List<AccountMuleLevel>)> oldLoad;
        private Func<AccountMuleLevel, bool> oldSave;
        private Func<int, ulong> oldTotalFor;
        private Func<int> oldCeiling;
        private Action<Action> oldSchedule;
        private Func<uint, int> oldCap;

        private static ulong LinearTotal(int level) => level < 1 ? 0UL : (ulong)(level - 1) * 100UL;

        [TestInitialize]
        public void Setup()
        {
            Assert.IsTrue(PropertyManager.ModifyLong("mule_level_flush_seconds", 60));

            stored = new List<AccountMuleLevel>();
            saves = new List<AccountMuleLevel>();
            best = 300;

            oldLoad = MuleLevelStore.LoadSource;
            oldSave = MuleLevelStore.SaveSource;
            oldTotalFor = MuleLevelStore.TotalFor;
            oldCeiling = MuleLevelStore.Ceiling;
            oldSchedule = MuleLevelStore.Schedule;
            oldCap = MuleLevelStore.AccountCharacterMaxLevel;

            MuleLevelStore.Schedule = work => work();
            MuleLevelStore.TotalFor = LinearTotal;
            MuleLevelStore.Ceiling = () => 300;
            MuleLevelStore.AccountCharacterMaxLevel = id => best;
            MuleLevelStore.LoadSource = id => (true, stored.Where(r => r.AccountId == id).ToList());
            MuleLevelStore.SaveSource = row => { saves.Add(new AccountMuleLevel { AccountId = row.AccountId, FormWcid = row.FormWcid, Level = row.Level, TotalXp = row.TotalXp }); return true; };
            MuleLevelStore.ResetForTests();
        }

        [TestCleanup]
        public void Cleanup()
        {
            MuleLevelStore.LoadSource = oldLoad;
            MuleLevelStore.SaveSource = oldSave;
            MuleLevelStore.TotalFor = oldTotalFor;
            MuleLevelStore.Ceiling = oldCeiling;
            MuleLevelStore.Schedule = oldSchedule;
            MuleLevelStore.AccountCharacterMaxLevel = oldCap;
            MuleLevelStore.ResetForTests();

            PropertyManager.ModifyLong("mule_level_flush_seconds", DefaultPropertyManager.DefaultLongProperties["mule_level_flush_seconds"].Item);
        }

        private readonly List<(uint Form, long Award)> earns = new List<(uint, long)>();
        private readonly List<uint> refreshes = new List<uint>();
        private readonly List<(uint Form, int Level)> restamps = new List<(uint, int)>();

        private string Run(params string[] args)
        {
            earns.Clear();
            restamps.Clear();
            refreshes.Clear();

            return MuleLevelCommand.Run(args, Account, Guid, "Dev",
                (form, award) => { earns.Add((form, award)); MuleLevelStore.AddXp(Account, form, award, Guid, "Dev"); },
                (form, level) => restamps.Add((form, level)),
                id => refreshes.Add(id));
        }

        [TestMethod]
        public void Parse_accepts_two_valid_arguments()
        {
            Assert.IsTrue(MuleLevelCommand.TryParse(new[] { "1003150", "300" }, 300, out var wcid, out var level, out var error));
            Assert.AreEqual(1003150u, wcid);
            Assert.AreEqual(300, level);
            Assert.IsNull(error);
        }

        [DataTestMethod]
        [DataRow(new string[0])]
        [DataRow(new[] { "1003150" })]
        [DataRow(new[] { "1003150", "300", "x" })]
        [DataRow(new[] { "abc", "300" })]
        [DataRow(new[] { "-5", "300" })]
        [DataRow(new[] { "0", "300" })]
        [DataRow(new[] { "1003150", "abc" })]
        [DataRow(new[] { "1003150", "0" })]
        [DataRow(new[] { "1003150", "301" })]
        public void Parse_rejects_bad_arguments_with_usage(string[] args)
        {
            Assert.IsFalse(MuleLevelCommand.TryParse(args, 300, out _, out _, out var error));
            StringAssert.StartsWith(error, MuleLevelCommand.Usage);
        }

        [TestMethod]
        public void Award_is_the_exact_curve_difference_and_never_negative()
        {
            Assert.AreEqual(29000L, MuleLevelCommand.AwardFor(LinearTotal(10), 300, LinearTotal));
            Assert.AreEqual(100L, MuleLevelCommand.AwardFor(LinearTotal(50), 51, LinearTotal));
            Assert.AreEqual(0L, MuleLevelCommand.AwardFor(LinearTotal(50), 40, LinearTotal));
        }

        [TestMethod]
        public void Raising_awards_the_difference_through_the_earn_path_and_lands_on_the_target()
        {
            var reply = Run(Drudge.ToString(), "300");

            Assert.AreEqual(1, earns.Count);
            Assert.AreEqual(LinearTotal(300) - LinearTotal(10), (ulong)earns[0].Award, "a new form starts at the floor (level 10)");
            Assert.AreEqual(300, MuleLevelStore.Get(Account, Drudge).Level);
            StringAssert.Contains(reply, "level 10 -> 300");
            Assert.AreEqual(0, restamps.Count, "the raise path restamps through EarnMuleXp, not the lower path");
        }

        [TestMethod]
        public void Raising_from_a_mid_row_awards_from_its_current_xp()
        {
            stored.Add(new AccountMuleLevel { AccountId = Account, FormWcid = Drudge, Level = 50, TotalXp = LinearTotal(50) + 40 });

            Run(Drudge.ToString(), "60");

            Assert.AreEqual(LinearTotal(60) - (LinearTotal(50) + 40), (ulong)earns[0].Award);
            Assert.AreEqual(new MuleLevelSnapshot(60, LinearTotal(60), 0, 0), MuleLevelStore.Get(Account, Drudge));
        }

        [TestMethod]
        public void A_raise_the_cap_stops_short_says_why()
        {
            best = 120;

            var reply = Run(Drudge.ToString(), "300");

            Assert.AreEqual(120, MuleLevelStore.Get(Account, Drudge).Level);
            StringAssert.Contains(reply, "level 10 -> 120");
            StringAssert.Contains(reply, "Capped at 120: your highest character is level 120");
        }

        [TestMethod]
        public void Lowering_writes_the_row_at_the_target_and_restamps_the_live_mule()
        {
            stored.Add(new AccountMuleLevel { AccountId = Account, FormWcid = Drudge, Level = 300, TotalXp = LinearTotal(300), MonsterKills = 7 });

            var reply = Run(Drudge.ToString(), "299");

            Assert.AreEqual(0, earns.Count);
            CollectionAssert.AreEqual(new[] { (Drudge, 299) }, restamps);
            Assert.AreEqual(new MuleLevelSnapshot(299, LinearTotal(299), 7, 0), MuleLevelStore.Get(Account, Drudge), "kills are kept");
            Assert.AreEqual(299, saves.Last().Level, "the lowered row is flushed with absolute values");
            Assert.AreEqual(LinearTotal(299), saves.Last().TotalXp);
            StringAssert.Contains(reply, "level 300 -> 299");
            StringAssert.Contains(reply, "stamp is not erased");
        }

        [TestMethod]
        public void Equal_target_resets_progress_toward_the_next_level()
        {
            stored.Add(new AccountMuleLevel { AccountId = Account, FormWcid = Drudge, Level = 50, TotalXp = LinearTotal(50) + 40 });

            Run(Drudge.ToString(), "50");

            Assert.AreEqual(LinearTotal(50), MuleLevelStore.Get(Account, Drudge).TotalXp);
        }

        [TestMethod]
        public void Lowering_below_the_floor_is_held_at_the_floor_and_says_so()
        {
            stored.Add(new AccountMuleLevel { AccountId = Account, FormWcid = Drudge, Level = 80, TotalXp = LinearTotal(80) });

            var reply = Run(Drudge.ToString(), "3");

            Assert.AreEqual(10, MuleLevelStore.Get(Account, Drudge).Level);
            StringAssert.Contains(reply, "Held to 10");
        }

        [TestMethod]
        public void A_form_with_no_row_gets_one_on_the_lower_path()
        {
            var reply = Run(Drudge.ToString(), "10");

            Assert.IsTrue(MuleLevelStore.TryGetForms(Account, out var forms));
            Assert.AreEqual(Drudge, forms.Single().Key);
            StringAssert.Contains(reply, "level 10 -> 10");
        }

        [TestMethod]
        public void A_bad_command_changes_nothing()
        {
            var reply = Run(Drudge.ToString());

            Assert.AreEqual(MuleLevelCommand.Usage, reply);
            Assert.AreEqual(0, earns.Count + restamps.Count + saves.Count);
        }

        [TestMethod]
        public void Lowering_refreshes_capacity_once_and_a_raise_never_does()
        {
            stored.Add(new AccountMuleLevel { AccountId = Account, FormWcid = Drudge, Level = 300, TotalXp = LinearTotal(300) });

            Run(Drudge.ToString(), "299");
            CollectionAssert.AreEqual(new[] { Account }, refreshes);

            Run(Drudge.ToString(), "299");
            Assert.AreEqual(0, refreshes.Count, "an equal target changes no level, so no refresh");

            Run(Drudge.ToString(), "300");
            Assert.AreEqual(0, refreshes.Count, "a raise goes through EarnMuleXp, which refreshes itself");
        }

        [TestMethod]
        public void An_unreadable_account_writes_nothing_restamps_nothing_and_says_so()
        {
            stored.Add(new AccountMuleLevel { AccountId = Account, FormWcid = Drudge, Level = 300, TotalXp = LinearTotal(300) });
            MuleLevelStore.LoadSource = id => (false, null);
            MuleLevelStore.ResetForTests();

            Assert.IsFalse(MuleLevelStore.SetLevel(Account, Drudge, 100, Guid, "Dev", out _));

            var reply = Run(Drudge.ToString(), "100");

            StringAssert.Contains(reply, "could not be read");
            Assert.AreEqual(0, restamps.Count + refreshes.Count + saves.Count);
            Assert.IsFalse(reply.Contains("Capped"));
        }

        [TestMethod]
        public void A_raise_that_changes_nothing_without_a_cap_is_not_called_capped()
        {
            stored.Add(new AccountMuleLevel { AccountId = Account, FormWcid = Drudge, Level = 20, TotalXp = LinearTotal(40) });

            var reply = Run(Drudge.ToString(), "30");

            Assert.IsFalse(reply.Contains("Capped"), reply);
            StringAssert.Contains(reply, "No change");
        }

        [TestMethod]
        public void A_dropped_award_is_not_called_capped()
        {
            var reply = MuleLevelCommand.Run(new[] { Drudge.ToString(), "50" }, Account, Guid, "Dev", (f, a) => { }, (f, l) => { }, id => { });

            Assert.IsFalse(reply.Contains("Capped"), reply);
            StringAssert.Contains(reply, "No change");
        }

        [TestMethod]
        public void Handler_is_developer_only_and_keeps_the_pvp_template_guard()
        {
            var source = PooledLootSourceText.Read("Source/ACE.Server/Command/Handlers/MuleCommands.cs");
            var body = PooledLootSourceText.MethodBody(source, "public static void HandleMuleLevel(Session session, params string[] parameters)");

            Assert.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(PooledLootSourceText.ReadRaw("Source/ACE.Server/Command/Handlers/MuleCommands.cs"), @"CommandHandler\(""mulelevel"",\s*AccessLevel\.Developer"));
            StringAssert.Contains(body, "PvpTemplateRefuses(ACE.Server.Pvp.Templates.PvpTemplateAction.Mule)");
            StringAssert.Contains(body, "MuleLevelCommand.Run(");
            Assert.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(body, @"player\.EarnMuleXp\(form,\s*award,\s*monsterKill:\s*false\)"));
            Assert.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(body, @"player\.RestampLiveMule\(form,\s*level\)"));
            Assert.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(body, @"player\.RestampLiveMule\(form,\s*level\),\s*Player\.MuleRefreshVaultCaps\)"));
        }
    }
}
