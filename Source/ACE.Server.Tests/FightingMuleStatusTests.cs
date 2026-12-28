using System;
using System.Collections.Generic;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Common;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Managers;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Fighting Mules: /mule status built from a live mule (BuildMuleStatusLines). The level store is replaced through its seams (a
    /// linear curve of 100 XP per level, ceiling 300) and put back; the two capacity settings are seeded and restored.
    /// </summary>
    [TestClass]
    public class FightingMuleStatusTests
    {
        private const uint Account = 9801;
        private const uint Form = 1003151;

        private long savedVault;
        private long savedListings;
        private Func<int, ulong> oldTotalFor;
        private Func<int> oldCeiling;

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            FightingMuleTestKit.EnsureReady();
            DefaultPropertyManager.LoadDefaultProperties();
        }

        [TestInitialize]
        public void Setup()
        {
            // ResetSeams (every cleanup) restores the real plan reader, which answers a plan whenever an earlier class left the dats loaded
            FightingMule.ImprovisedPlanReader = _ => null;
            savedVault = PropertyManager.GetLong(MuleLevelCapacity.VaultKey).Item;
            savedListings = PropertyManager.GetLong(MuleLevelCapacity.ListingsKey).Item;
            Assert.IsTrue(PropertyManager.ModifyLong(MuleLevelCapacity.VaultKey, 5));
            Assert.IsTrue(PropertyManager.ModifyLong(MuleLevelCapacity.ListingsKey, 1));

            oldTotalFor = MuleLevelStore.TotalFor;
            oldCeiling = MuleLevelStore.Ceiling;
            MuleLevelStore.TotalFor = level => level < 1 ? 0UL : (ulong)(level - 1) * 100UL;
            MuleLevelStore.Ceiling = () => 300;
        }

        [TestCleanup]
        public void Cleanup()
        {
            PropertyManager.ModifyLong(MuleLevelCapacity.VaultKey, savedVault);
            PropertyManager.ModifyLong(MuleLevelCapacity.ListingsKey, savedListings);
            MuleLevelStore.TotalFor = oldTotalFor;
            MuleLevelStore.Ceiling = oldCeiling;
            FightingMule.ResetSeams();
        }

        private static string Name(uint wcid) => wcid == Form ? "Lugian" : "Drudge";

        private static Player OwnerWithMule(MuleArchetype? archetype, uint form = Form)
        {
            var owner = FightingMuleTestKit.BarePlayer(Account, "Danie");
            var shaped = ACE.Server.Entity.AccountVault.FightingMuleWeenie.Shape(FightingMuleTestKit.MuleBase(), null, archetype, null, null, Array.Empty<int>());
            var mule = new FightingMule(shaped, new ACE.Entity.ObjectGuid(0x7E380001));

            FightingMule.EnterWorldSeam = _ => true;
            mule.InitAsCombatMule(owner, archetype, form, 12);
            owner.CombatMule = mule;
            return owner;
        }

        private static ACE.Database.Models.Shard.AccountMuleLevel Row(uint form, int level, ulong xp, uint kills, uint duels)
            => new ACE.Database.Models.Shard.AccountMuleLevel { AccountId = Account, FormWcid = form, Level = level, TotalXp = xp, MonsterKills = kills, DuelKills = duels };

        [TestMethod]
        public void Live_mule_shows_form_level_xp_bonus_and_kills()
        {
            using (var seed = new MuleLevelSeed())
            {
                seed.AddRow(Row(Form, 12, 1150, 40, 3)).AddRow(Row(1003150, 30, 2900, 0, 0));

                var owner = OwnerWithMule(MuleArchetype.Melee);

                var lines = owner.BuildMuleStatusLines(Name);

                CollectionAssert.AreEqual(new[]
                {
                    "Your Lugian mule is level 12 (50 XP to level 13).",
                    "Mule bonus for your account: +145 vault entries, +29 market listings (highest mule level 30).",
                    "Monster kills: 40. Mule duel wins: 3.",
                }, new List<string>(lines));
            }
        }

        [TestMethod]
        public void Live_mule_with_no_attacks_adds_the_cannot_fight_line()
        {
            using (var seed = new MuleLevelSeed())
            {
                seed.AddRow(Row(Form, 1, 0, 0, 0));

                var owner = OwnerWithMule(null);

                var lines = owner.BuildMuleStatusLines(Name);

                Assert.AreEqual("Your mule's form has no attacks, so it cannot fight or earn XP.", lines[lines.Count - 1]);
            }
        }

        [TestMethod]
        public void Resummon_block_shows_the_seconds_left()
        {
            using (var seed = new MuleLevelSeed())
            {
                seed.AddRow(Row(Form, 1, 0, 0, 0));

                var owner = OwnerWithMule(MuleArchetype.Melee);
                owner.MuleCombatBlockedUntil = (long)Math.Ceiling(Time.GetUnixTime()) + 90;

                var last = owner.BuildMuleStatusLines(Name);

                StringAssert.Matches(last[last.Count - 1], new System.Text.RegularExpressions.Regex(@"^Your mule can fight again in (89|90|91) seconds\.$"));
            }
        }

        [TestMethod]
        public void At_the_ceiling_says_highest_level()
        {
            using (var seed = new MuleLevelSeed())
            {
                seed.AddRow(Row(Form, 300, 29900, 5, 0));

                var owner = OwnerWithMule(MuleArchetype.Melee);

                Assert.AreEqual("Your Lugian mule is level 300, its highest level.", owner.BuildMuleStatusLines(Name)[0]);
            }
        }

        [TestMethod]
        public void Unreadable_progress_says_so_instead_of_claiming_level_one()
        {
            var oldLoad = MuleLevelStore.LoadSource;
            MuleLevelStore.LoadSource = _ => (false, null);
            MuleLevelStore.ResetForTests();

            try
            {
                var lines = OwnerWithMule(MuleArchetype.Melee).BuildMuleStatusLines(Name);

                Assert.AreEqual(1, lines.Count);
                StringAssert.Contains(lines[0], "unavailable");
            }
            finally
            {
                MuleLevelStore.LoadSource = oldLoad;
                MuleLevelStore.ResetForTests();
            }
        }

        [TestMethod]
        public void No_live_mule_shows_the_account_form_and_every_trained_form()
        {
            using (var seed = new MuleLevelSeed())
            {
                seed.AddRow(Row(1003150, 7, 600, 2, 0)).AddRow(Row(Form, 12, 1150, 40, 3));

                var owner = FightingMuleTestKit.BarePlayer(Account, "Danie");

                try
                {
                    var lines = owner.BuildMuleStatusLines(Name);

                    // the Drudge row is stored at level 7, which reads as the floor (10); Lugian is above it and unchanged
                    StringAssert.StartsWith(lines[0], "Your Drudge mule is level 10");
                    Assert.AreEqual("Your mule levels by form: Lugian 12, Drudge 10", lines[lines.Count - 1]);
                }
                finally
                {
                    AccountVaultManager.ForgetStoreForTest(Account);
                }
            }
        }

        [TestMethod]
        public void Thirty_forms_with_long_names_make_one_line_under_the_limit_ending_with_the_count_that_did_not_fit()
        {
            var forms = new List<KeyValuePair<string, int>>();
            for (var i = 0; i < 30; i++)
                forms.Add(new KeyValuePair<string, int>($"Extraordinarily Long Donor Name {i:00}", 100 - i));

            var line = MuleStatusText.FormsLine(forms);

            Assert.IsTrue(line.Length < 255, $"line is {line.Length} chars");
            Assert.IsFalse(line.Contains("\n"));

            // highest level first, and the count that did not fit is exact
            StringAssert.StartsWith(line, "Your mule levels by form: Extraordinarily Long Donor Name 00 100, Extraordinarily Long Donor Name 01 99");
            var shown = System.Text.RegularExpressions.Regex.Matches(line, @"Extraordinarily Long Donor Name \d\d \d+").Count;
            Assert.IsTrue(shown > 0 && shown < 30);
            Assert.IsTrue(line.EndsWith($", and {30 - shown} more"), line);
        }

        [TestMethod]
        public void Forms_that_all_fit_have_no_more_suffix_and_sort_by_level_then_name()
        {
            var line = MuleStatusText.FormsLine(new List<KeyValuePair<string, int>>
            {
                new KeyValuePair<string, int>("Zed", 5),
                new KeyValuePair<string, int>("Amy", 5),
                new KeyValuePair<string, int>("Top", 9),
            });

            Assert.AreEqual("Your mule levels by form: Top 9, Amy 5, Zed 5", line);
        }

        [TestMethod]
        public void Status_never_loads_a_weenie_and_names_an_uncached_form_by_wcid()
        {
            const uint uncached = 4_000_000_123;
            var missesBefore = ACE.Database.WorldDatabaseWithEntityCache.WeenieCacheMissesOnCurrentThread;

            using (var seed = new MuleLevelSeed())
            {
                seed.AddRow(Row(uncached, 4, 300, 1, 0));

                var owner = FightingMuleTestKit.BarePlayer(Account, "Danie");

                try
                {
                    // the production lookup: cache only
                    var lines = owner.BuildMuleStatusLines(Player.MuleFormCacheLookup);

                    Assert.IsTrue(lines[lines.Count - 1].Contains($"form {uncached} 10"), string.Join(" | ", lines));
                }
                finally
                {
                    AccountVaultManager.ForgetStoreForTest(Account);
                }
            }

            Assert.AreEqual(missesBefore, ACE.Database.WorldDatabaseWithEntityCache.WeenieCacheMissesOnCurrentThread, "no loading read was attempted");
        }

        [TestMethod]
        public void A_borrower_sees_only_their_own_accounts_levels()
        {
            const uint lender = 9802;

            using (var seed = new MuleLevelSeed())
            {
                seed.AddRow(new ACE.Database.Models.Shard.AccountMuleLevel { AccountId = lender, FormWcid = Form, Level = 90, TotalXp = 8900, MonsterKills = 500 });

                var borrower = FightingMuleTestKit.BarePlayer(Account, "Danie");

                try
                {
                    var lines = borrower.BuildMuleStatusLines(Name);

                    var all = string.Join(" | ", lines);
                    // an account with no rows of its own reads the floor: level 10 and its +45 / +9
                    StringAssert.Contains(all, "level 10");
                    StringAssert.Contains(all, "+45 vault entries, +9 market listings (highest mule level 10)");
                    Assert.IsFalse(all.Contains("90") || all.Contains("500"), "no lender numbers: " + all);
                    Assert.IsFalse(all.Contains("levels by form"));
                }
                finally
                {
                    AccountVaultManager.ForgetStoreForTest(Account);
                }
            }
        }
    }
}
