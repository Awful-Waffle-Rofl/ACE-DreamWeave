using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Database.Models.Shard;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Managers;
using ACE.Server.Tests.QuestStatus;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Fighting Mules: the default look (1003150) and the Bokrok Lugian (35132, what the pre-filled Lugian effigy 1003154 is
    /// attuned to) share their progress (MuleFormKey), while the look itself, saved buffs included, keeps its own wcid. The store
    /// is an in-memory table behind its seams, with a linear curve of 100 XP per level.
    /// </summary>
    [TestClass]
    public class MuleDefaultFormKeyTests
    {
        private const uint Account = 9831;
        private const uint Default = 1003150;
        private const uint Bokrok = 35132;
        private const uint Other = 1003151;

        private Dictionary<(uint, uint), AccountMuleLevel> table;
        private List<AccountMuleLevel> saves;
        private bool readFails;

        private MuleLinearCurve curve;
        private Func<uint, (bool, List<AccountMuleLevel>)> oldLoad;
        private Func<AccountMuleLevel, bool> oldSave;
        private Action<Action> oldSchedule;
        private Func<DateTime> oldNow;
        private DateTime now;
        private long savedVault;
        private long savedListings;

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            FightingMuleTestKit.EnsureReady();
            DefaultPropertyManager.LoadDefaultProperties();
        }

        [TestInitialize]
        public void Setup()
        {
            FightingMule.ImprovisedPlanReader = _ => null;
            savedVault = PropertyManager.GetLong(MuleLevelCapacity.VaultKey).Item;
            savedListings = PropertyManager.GetLong(MuleLevelCapacity.ListingsKey).Item;
            PropertyManager.ModifyLong(MuleLevelCapacity.VaultKey, 5);
            PropertyManager.ModifyLong(MuleLevelCapacity.ListingsKey, 1);

            table = new Dictionary<(uint, uint), AccountMuleLevel>();
            saves = new List<AccountMuleLevel>();
            readFails = false;
            now = new DateTime(2026, 12, 27, 0, 0, 0, DateTimeKind.Utc);

            oldLoad = MuleLevelStore.LoadSource;
            oldSave = MuleLevelStore.SaveSource;
            oldSchedule = MuleLevelStore.Schedule;
            oldNow = MuleLevelStore.Now;
            curve = new MuleLinearCurve();

            MuleLevelStore.LoadSource = id => readFails ? (false, null) : (true, table.Values.Where(r => r.AccountId == id).OrderBy(r => r.FormWcid).ToList());
            MuleLevelStore.SaveSource = row => { saves.Add(row); table[(row.AccountId, row.FormWcid)] = row; return true; };
            MuleLevelStore.Schedule = work => work();
            MuleLevelStore.Now = () => now;
            MuleLevelStore.ResetForTests();
            MuleBuffStore.ResetForTests();
        }

        [TestCleanup]
        public void Cleanup()
        {
            PropertyManager.ModifyLong(MuleLevelCapacity.VaultKey, savedVault);
            PropertyManager.ModifyLong(MuleLevelCapacity.ListingsKey, savedListings);
            MuleLevelStore.LoadSource = oldLoad;
            MuleLevelStore.SaveSource = oldSave;
            MuleLevelStore.Schedule = oldSchedule;
            MuleLevelStore.Now = oldNow;
            curve.Dispose();
            MuleLevelStore.ResetForTests();
            MuleBuffStore.ResetForTests();
            Player.ResetMuleXpSeams();
            FightingMule.ResetSeams();
        }

        private void Store(uint form, int level, uint monster = 0, uint duel = 0, string name = "Ann", double updated = 0) =>
            table[(Account, form)] = new AccountMuleLevel
            {
                AccountId = Account,
                FormWcid = form,
                Level = level,
                TotalXp = MuleLinearCurve.Total(level),
                MonsterKills = monster,
                DuelKills = duel,
                LastCharacterName = name,
                UpdatedUnixTime = updated,
            };

        private static void AssertRow(AccountMuleLevel row, int level, uint monster, uint duel)
        {
            Assert.AreEqual(level, row.Level);
            Assert.AreEqual(MuleLinearCurve.Total(level), row.TotalXp);
            Assert.AreEqual(monster, row.MonsterKills);
            Assert.AreEqual(duel, row.DuelKills);
        }

        // ---- the key ----------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void Only_the_Bokrok_Lugian_shares_the_default_key()
        {
            Assert.AreEqual(Default, MuleFormKey.Of(Bokrok));
            Assert.AreEqual(Default, MuleFormKey.Of(Default));
            Assert.AreEqual(Other, MuleFormKey.Of(Other));
            CollectionAssert.AreEqual(new[] { Default, Bokrok }, MuleFormKey.AliasesOf(Bokrok).ToArray());
            CollectionAssert.AreEqual(new[] { Default, Bokrok }, MuleFormKey.AliasesOf(Default).ToArray());
            CollectionAssert.AreEqual(new[] { Other }, MuleFormKey.AliasesOf(Other).ToArray());
        }

        [TestMethod]
        public void The_Lugian_effigy_content_is_attuned_to_a_wcid_that_shares_the_default_key()
        {
            var sql = PooledLootSourceText.ReadRaw("Content/sql/weenies/1003154 Beast Effigy of the Bokrok Lugian.sql");
            var row = Regex.Match(sql, @"\(1003154,\s*9059,\s*(\d+)\)");

            Assert.IsTrue(row.Success, "the MuleFormWcid row of 1003154");
            Assert.AreEqual(Default, MuleFormKey.Of(uint.Parse(row.Groups[1].Value)), "the look bought back must keep the default form's progress");
        }

        // ---- the store --------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void Two_stored_rows_read_as_one_form_with_the_higher_of_each_value_and_reading_writes_nothing()
        {
            Store(Default, 40, monster: 9, duel: 1);
            Store(Bokrok, 25, monster: 3, duel: 4);

            foreach (var form in new[] { Default, Bokrok })
                Assert.AreEqual(new MuleLevelSnapshot(40, MuleLinearCurve.Total(40), 9, 4), MuleLevelStore.Get(Account, form), $"form {form}");

            Assert.IsTrue(MuleLevelStore.TryGetForms(Account, out var forms));
            CollectionAssert.AreEqual(new[] { Default }, forms.Select(f => f.Key).ToArray(), "listed once");

            MuleLevelStore.Flush(Account);
            Assert.AreEqual(0, saves.Count, "a read never writes");
        }

        [TestMethod]
        public void A_bought_back_look_with_the_higher_row_keeps_it()
        {
            Store(Default, 10);
            Store(Bokrok, 77);

            Assert.AreEqual(77, MuleLevelStore.Get(Account, Default).Level);
        }

        [TestMethod]
        public void Awards_and_kills_under_either_wcid_land_on_the_default_row_and_folding_again_changes_nothing()
        {
            Store(Bokrok, 30, monster: 5, duel: 2);
            Store(Default, 20, monster: 7, duel: 1);

            MuleLevelStore.AddKill(Account, Bokrok, false, 1, "Ann");
            MuleLevelStore.AddKill(Account, Default, true, 1, "Ann");
            MuleLevelStore.AddXp(Account, Bokrok, 100, 1, "Ann");
            MuleLevelStore.Flush(Account);

            AssertRow(table[(Account, Default)], 31, 8, 3);
            AssertRow(table[(Account, Bokrok)], 30, 5, 2);
            Assert.IsTrue(saves.Count > 0 && saves.All(r => r.FormWcid == Default), "nothing is written under the Bokrok wcid again");

            // a restart: both rows are read and folded again
            for (var i = 0; i < 2; i++)
            {
                MuleLevelStore.ResetForTests();
                Assert.AreEqual(new MuleLevelSnapshot(31, MuleLinearCurve.Total(31), 8, 3), MuleLevelStore.Get(Account, Bokrok));
            }
        }

        [TestMethod]
        public void A_failed_read_writes_nothing_and_the_next_one_folds_both_rows()
        {
            Store(Default, 40);
            Store(Bokrok, 60);
            readFails = true;

            MuleLevelStore.AddXp(Account, Bokrok, 100, 1, "Ann");
            MuleLevelStore.AddKill(Account, Default, false, 1, "Ann");
            MuleLevelStore.Flush(Account);

            Assert.AreEqual(0, saves.Count, "an unreadable account is never written back as level 10");

            readFails = false;
            now += MuleLevelStore.LoadRetryCooldown;

            Assert.AreEqual(60, MuleLevelStore.Get(Account, Default).Level);
        }

        [TestMethod]
        public void Lowering_the_form_lowers_the_row_stored_under_the_Bokrok_wcid_too()
        {
            Store(Default, 20);
            Store(Bokrok, 50);

            Assert.IsTrue(MuleLevelStore.SetLevel(Account, Bokrok, 15, 1, "Ann", out var change));
            Assert.AreEqual(new MuleLevelChange(50, 15), change);

            AssertRow(table[(Account, Default)], 15, 0, 0);
            AssertRow(table[(Account, Bokrok)], 15, 0, 0);

            MuleLevelStore.ResetForTests();
            Assert.AreEqual(15, MuleLevelStore.Get(Account, Default).Level, "a restart does not fold the old level back");
        }

        [TestMethod]
        public void The_fold_takes_the_character_stamp_from_the_row_written_last()
        {
            var rows = new List<AccountMuleLevel>
            {
                new AccountMuleLevel { AccountId = 1, FormWcid = Bokrok, Level = 90, LastCharacterName = "Old", LastCharacterGuid = 5, UpdatedUnixTime = 100 },
                new AccountMuleLevel { AccountId = 1, FormWcid = Default, Level = 10, LastCharacterName = "New", LastCharacterGuid = 6, UpdatedUnixTime = 200 },
                new AccountMuleLevel { AccountId = 2, FormWcid = Bokrok, Level = 12, LastCharacterName = "Bo" },
                new AccountMuleLevel { AccountId = 1, FormWcid = Other, Level = 33, LastCharacterName = "Old" },
            };

            var merged = MuleLevelStore.MergeForms(rows);

            CollectionAssert.AreEqual(new[] { (1u, Default, 90, "New"), (2u, Default, 12, "Bo"), (1u, Other, 33, "Old") },
                merged.Select(r => (r.AccountId, r.FormWcid, r.Level, r.LastCharacterName)).ToArray());
            Assert.AreEqual(6u, merged[0].LastCharacterGuid);
            Assert.AreEqual(Bokrok, rows[0].FormWcid, "the rows passed in are not edited");
        }

        // ---- the leaderboard ---------------------------------------------------------------------------------------------------

        [TestMethod]
        public void The_boards_list_the_two_rows_once_with_the_higher_values()
        {
            var rows = new List<AccountMuleLevel>
            {
                new AccountMuleLevel { AccountId = 1, FormWcid = Bokrok, Level = 80, TotalXp = 8000, DuelKills = 3, LastCharacterName = "Ann" },
                new AccountMuleLevel { AccountId = 1, FormWcid = Default, Level = 40, TotalXp = 4000, DuelKills = 9, LastCharacterName = "Ann" },
                new AccountMuleLevel { AccountId = 2, FormWcid = Default, Level = 60, TotalXp = 6000, DuelKills = 5, LastCharacterName = "Bo" },
            };

            var priorRows = LeaderboardRanking.MuleRowsSource;
            var priorName = LeaderboardRanking.MuleFormNameSource;
            var priorCap = LeaderboardRanking.MuleCapSource;
            var asked = new List<int>();

            try
            {
                LeaderboardRanking.MuleRowsSource = (board, limit) => { asked.Add(limit); return (true, rows); };
                LeaderboardRanking.MuleFormNameSource = _ => "Mule Vendor";
                LeaderboardRanking.MuleCapSource = _ => 275;

                var level = LeaderboardRanking.BuildMuleBoard(LeaderboardRanking.MuleBoards.Single(b => b.Key == "mule")).Entries;
                var duel = LeaderboardRanking.BuildMuleBoard(LeaderboardRanking.MuleBoards.Single(b => b.Key == "mulepvp")).Entries;

                CollectionAssert.AreEqual(new[] { new LeaderboardRanking.MuleBoardEntry("Ann's Lugian", 80), new LeaderboardRanking.MuleBoardEntry("Bo's Lugian", 60) }, level.ToArray());
                CollectionAssert.AreEqual(new[] { new LeaderboardRanking.MuleBoardEntry("Ann's Lugian", 9), new LeaderboardRanking.MuleBoardEntry("Bo's Lugian", 5) }, duel.ToArray());
                CollectionAssert.AreEqual(new[] { LeaderboardRanking.LeaderboardSize * 6, LeaderboardRanking.LeaderboardSize * 2 }, asked.ToArray(),
                    "one form can be two stored rows, so both boards read twice as many");
            }
            finally
            {
                LeaderboardRanking.MuleRowsSource = priorRows;
                LeaderboardRanking.MuleFormNameSource = priorName;
                LeaderboardRanking.MuleCapSource = priorCap;
            }
        }

        // ---- saved buffs -------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void Saved_buffs_belong_to_the_look_and_neither_Lugian_look_gets_the_others()
        {
            // an item buff lands on the weapon of an armed look and on the body of a bare one, and both count: sharing them would add
            // Blood Drinker, Heart Seeker or Defender to itself
            using var kit = new MuleWeaponKit();
            FightingMule.AttackCycleOf = (_, _) => 2.0;
            var clock = 1_800_000_000.0;
            MuleBuffStore.Now = () => clock;

            var owner = MuleWeaponKit.Owner();

            FightingMule Armed() => MuleWeaponKit.Mule(owner, MuleWeaponKit.WeaponWcid, 50, form: Default);
            FightingMule Bare() => MuleWeaponKit.Mule(owner, null, 50, form: Bokrok);

            var bare = Bare();
            Assert.IsNull(bare.CapturedWeapon, "fixture: this look wields nothing");
            Assert.AreEqual(bare.FormWcid, Default, "fixture: the two looks share the progress key");
            bare.EnchantmentManager.AddRestoredEnchantments(new List<PropertiesEnchantmentRegistry> { Drinker(owner, 600) });
            bare.SaveBuffsForResummon();

            var armed = Armed();
            Assert.IsNotNull(armed.CapturedWeapon, "fixture: this look wields a weapon");
            Assert.AreEqual(0, Left(armed).Count + Left(armed.CapturedWeapon).Count, "the bare look's buff does not reach the armed look");
            armed.CapturedWeapon.EnchantmentManager.AddRestoredEnchantments(new List<PropertiesEnchantmentRegistry> { Drinker(owner, 900) });
            armed.SaveBuffsForResummon();

            var bareAgain = Bare();
            CollectionAssert.AreEqual(new[] { 600.0 }, Left(bareAgain), "the bare look has its own buff back, once, and not the armed look's");
            bareAgain.SaveBuffsForResummon();

            var armedAgain = Armed();
            Assert.AreEqual(0, Left(armedAgain).Count, "nothing from the bare look on the body");
            CollectionAssert.AreEqual(new[] { 900.0 }, Left(armedAgain.CapturedWeapon), "and the weapon has its own back");
        }

        private const int BloodDrinker = 1616;

        private static PropertiesEnchantmentRegistry Drinker(Player caster, double seconds) => new PropertiesEnchantmentRegistry
        {
            SpellId = BloodDrinker,
            LayerId = 1,
            CasterObjectId = caster.Guid.Full,
            Duration = seconds,
            StartTime = 0,
            StatModType = EnchantmentTypeFlags.Beneficial,
        };

        /// <summary>The seconds left on each Blood Drinker row of <paramref name="target"/>.</summary>
        private static List<double> Left(WorldObject target) =>
            target.Biota.PropertiesEnchantmentRegistry?.Where(r => r.SpellId == BloodDrinker).Select(r => r.Duration + r.StartTime).ToList()
            ?? new List<double>();

        // ---- mastery -----------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void A_mastery_held_under_either_name_is_not_owed_again()
        {
            var forms = new[] { new KeyValuePair<uint, int>(Default, 300), new KeyValuePair<uint, int>(Bokrok, 305) };

            CollectionAssert.AreEqual(new[] { "MuleMastery_1003150" }, MuleMastery.BackfillNames(forms, _ => false), "one stamp, under the default key");
            Assert.AreEqual(0, MuleMastery.BackfillNames(forms, name => name == "MuleMastery_35132").Count);
            Assert.AreEqual(0, MuleMastery.BackfillNames(forms, name => name == "MuleMastery_1003150").Count);
        }

        [TestMethod]
        public void Crossing_300_on_a_bought_back_look_does_not_stamp_a_second_time()
        {
            Store(Default, 299);

            var held = new HashSet<string> { "MuleMastery_35132" };
            var stamps = new List<uint>();
            Player.MuleMasteryHeld = (owner, name) => held.Contains(name);
            Player.MuleMasteryStamp = (owner, form, requireMissing) => { stamps.Add(form); return true; };
            Player.MuleRefreshVaultCaps = _ => { };
            Player.MuleChatSeam = (p, text) => { };

            var oldCeiling = MuleLevelStore.Ceiling;
            var oldCap = MuleLevelStore.AccountCharacterMaxLevel;
            try
            {
                MuleLevelStore.Ceiling = () => 400;
                MuleLevelStore.AccountCharacterMaxLevel = _ => 400;

                var owner = FightingMuleTestKit.BarePlayer(Account, "Ann");

                owner.EarnMuleXp(Bokrok, 100);
                Assert.AreEqual(300, MuleLevelStore.Get(Account, Default).Level);
                Assert.AreEqual(0, stamps.Count);

                // the positive control: with neither name held the same crossing stamps, under the default key
                held.Clear();
                table.Clear();
                Store(Default, 299);
                MuleLevelStore.ResetForTests();

                owner.EarnMuleXp(Bokrok, 100);
                CollectionAssert.AreEqual(new[] { Default }, stamps);
            }
            finally
            {
                MuleLevelStore.Ceiling = oldCeiling;
                MuleLevelStore.AccountCharacterMaxLevel = oldCap;
            }
        }

        [TestMethod]
        public void Mastery_is_stamped_under_the_shared_name_and_a_stamp_held_under_the_other_name_counts()
        {
            var stampsWere = PropertyManager.GetBool("quest_stamps_enabled").Item;
            PropertyManager.ModifyBool("quest_stamps_enabled", true);

            try
            {
                // the positive control: nothing held, so it stamps, under the default name
                var fresh = QuestStatusPlayerKit.BarePlayer();

                Assert.IsTrue(fresh.TryStampMuleMastery(Bokrok, requireAccountMissing: false));
                Assert.IsTrue(HasRow(fresh, "MuleMastery_1003150"));
                Assert.IsFalse(HasRow(fresh, "MuleMastery_35132"), "never the other name");

                // this character holds it under the bought-back look's name
                var held = QuestStatusPlayerKit.BarePlayer();
                QuestStatusPlayerKit.AddRow(held, "MuleMastery_35132", 1, 1_000_000);

                Assert.IsFalse(held.TryStampMuleMastery(Bokrok, requireAccountMissing: false));
                Assert.IsFalse(held.TryStampMuleMastery(Default, requireAccountMissing: false));
                Assert.IsFalse(HasRow(held, "MuleMastery_1003150"));

                // another character on the account holds it under that name
                var alt = QuestStatusPlayerKit.BarePlayer();
                AccountStampedQuests(alt) = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "MuleMastery_35132" };

                Assert.IsFalse(alt.TryStampMuleMastery(Default, requireAccountMissing: true));
                Assert.IsFalse(HasRow(alt, "MuleMastery_1003150"));
                Assert.IsTrue(alt.TryStampMuleMastery(Default, requireAccountMissing: false), "CONTROL: only the account rule refused it");
            }
            finally
            {
                PropertyManager.ModifyBool("quest_stamps_enabled", stampsWere);
            }
        }

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "accountStampedQuests")]
        private static extern ref HashSet<string> AccountStampedQuests(Player player);

        private static bool HasRow(Player player, string quest) =>
            player.Character.CharacterPropertiesQuestRegistry.Any(r => r.QuestName.Equals(quest, StringComparison.OrdinalIgnoreCase));

        // ---- the summon: progress by key, look by wcid ------------------------------------------------------------------------

        private static Func<uint, Weenie> World() => wcid =>
        {
            if (wcid == FightingMule.CombatMuleWcid)
                return FightingMuleTestKit.MuleBase();

            return wcid != Bokrok ? null : new Weenie
            {
                WeenieClassId = Bokrok,
                WeenieType = WeenieType.Creature,
                PropertiesDID = new Dictionary<PropertyDataId, uint> { [PropertyDataId.Setup] = 0x02000999 },
                PropertiesBodyPart = new Dictionary<CombatBodyPart, PropertiesBodyPart> { [CombatBodyPart.Head] = FightingMuleTestKit.Part(80, 200) },
            };
        };

        [TestMethod]
        public void The_bought_back_look_is_built_from_the_Bokrok_donor_at_the_default_forms_level()
        {
            Store(Default, 44);

            var plan = FightingMule.Plan(Account, new MuleFormLook(Bokrok, "Bokrok Lugian"), true, World(), _ => 1.0f, _ => MuleArchetype.Melee,
                (a, f) => MuleLevelStore.Get(a, f).Level);

            Assert.AreEqual(44, plan.Level);
            Assert.AreEqual(Default, plan.FormWcid);
            Assert.AreEqual(Bokrok, plan.LookWcid);
            Assert.AreEqual(0x02000999u, plan.Shaped.PropertiesDID[PropertyDataId.Setup], "the body on screen is still the donor's");

            var asDefault = FightingMule.Plan(Account, null, true, World(), _ => 1.0f, _ => MuleArchetype.Melee, (a, f) => 44);
            Assert.AreEqual(Default, asDefault.LookWcid);
        }

        [TestMethod]
        public void Status_names_the_bought_back_look_and_shows_the_shared_level_once()
        {
            Store(Default, 30);
            Store(Other, 12);

            var owner = FightingMuleTestKit.BarePlayer(Account, "Danie");
            var shaped = FightingMuleWeenie.Shape(FightingMuleTestKit.MuleBase(), null, MuleArchetype.Melee, null, null, Array.Empty<int>());
            var mule = new FightingMule(shaped, new ACE.Entity.ObjectGuid(0x7E3A0001));

            FightingMule.EnterWorldSeam = _ => true;
            mule.InitAsCombatMule(owner, MuleArchetype.Melee, Bokrok, 30);
            owner.CombatMule = mule;

            Assert.AreEqual(Default, mule.FormWcid);
            Assert.AreEqual(Bokrok, mule.LookWcid);

            var lines = owner.BuildMuleStatusLines(wcid => wcid == Bokrok ? "Bokrok Lugian" : wcid == Default ? "Mule Vendor" : "Drudge");

            StringAssert.StartsWith(lines[0], "Your Bokrok Lugian mule is level 30 ");
        }

        [TestMethod]
        public void Status_with_no_mule_out_lists_the_shared_level_once_under_the_bought_back_looks_name()
        {
            Store(Default, 30);
            Store(Other, 12);

            var backend = new FakeVaultBackend();
            backend.MuleForms[Account] = new AccountMuleForm { AccountId = Account, FormWcid = Bokrok, FormName = "Bokrok Lugian" };

            var stores = (ConcurrentDictionary<uint, AccountVaultStore>)typeof(AccountVaultManager)
                .GetField("stores", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
            stores[Account] = new AccountVaultStore(Account, backend, new FakeVaultWorld());

            try
            {
                var lines = FightingMuleTestKit.BarePlayer(Account, "Danie").BuildMuleStatusLines(wcid => wcid == Bokrok ? "Bokrok Lugian" : wcid == Default ? "Mule Vendor" : "Drudge");

                StringAssert.StartsWith(lines[0], "Your Bokrok Lugian mule is level 30");
                Assert.AreEqual("Your mule levels by form: Bokrok Lugian 30, Drudge 12", lines[lines.Count - 1]);
            }
            finally
            {
                AccountVaultManager.ForgetStoreForTest(Account);
            }
        }

        [TestMethod]
        public void A_level_earned_under_the_bought_back_looks_wcid_restamps_the_live_mule()
        {
            var owner = FightingMuleTestKit.BarePlayer(Account, "Danie");
            var shaped = FightingMuleWeenie.Shape(FightingMuleTestKit.MuleBase(), null, MuleArchetype.Melee, null, null, Array.Empty<int>());
            var mule = new FightingMule(shaped, new ACE.Entity.ObjectGuid(0x7E3A0002));

            FightingMule.EnterWorldSeam = _ => true;
            mule.InitAsCombatMule(owner, MuleArchetype.Melee, Default, 30);
            owner.CombatMule = mule;
            Player.MuleOnMuleThread = (_, action) => action();

            owner.RestampLiveMule(Other, 50);
            Assert.AreEqual(30, mule.Level, "CONTROL: another form's level never touches this mule");

            owner.RestampLiveMule(Bokrok, 60);
            Assert.AreEqual(60, mule.Level);
        }

        [TestMethod]
        public void The_bought_back_look_keeps_its_own_rolled_outfit()
        {
            using var kit = new CosmeticPieceKit();

            var donor = CosmeticPieceKit.RollingDonor(CosmeticPieceKit.Rolled(CosmeticPieceKit.Breastplate, 0.5f, 3), CosmeticPieceKit.Rolled(CosmeticPieceKit.LooseCoat, 0.5f, 4));
            donor.WeenieClassId = Bokrok;
            var table = new List<ACE.Database.Models.World.TreasureWielded>
            {
                CosmeticPieceKit.Loot(CosmeticPieceKit.Leggings, 0.5f, true),
                CosmeticPieceKit.Loot(CosmeticPieceKit.Kilt, 0.5f, false),
            };

            var seedMatters = false;

            for (uint account = 1; account <= 40; account++)
            {
                var plan = FightingMule.Plan(account, new MuleFormLook(Bokrok, "Bokrok Lugian"), true, kit.World(donor), _ => 1.0f, _ => MuleArchetype.Melee,
                    (a, f) => 10, (d, a) => MuleFormCombat.Loadout.None, _ => table);

                string Worn(uint seedWcid) => string.Join(",", MuleCosmeticPieces.WornRows(donor, kit.World(donor), account, seedWcid, _ => table).Select(r => r.WeenieClassId));

                Assert.AreEqual(Worn(Bokrok), string.Join(",", plan.WornRows.Select(r => r.WeenieClassId)), $"account {account}: the outfit is rolled by the look's wcid");
                seedMatters |= Worn(Bokrok) != Worn(Default);
            }

            Assert.IsTrue(seedMatters, "rolling by the progress key would dress some account differently");
        }

        [TestMethod]
        public void The_live_summon_spawns_the_look_not_the_progress_key()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_FightingMule.cs"),
                "internal bool TrySummonCombatMule(uint storeAccountId, out string failReason)");

            StringAssert.Matches(body, new Regex(@"FightingMule\.Spawn\(this,\s*plan\.Shaped,\s*plan\.Archetype,\s*plan\.LookWcid,"));
        }
    }
}
