using System;
using System.Collections.Generic;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Database.Models.Shard;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Managers;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Fighting Mules, Task 7: Player.EarnMuleXp, the owner-side half of a mule's XP: the level store, the restamp and LevelUp effect on the
    /// mule's own thread, the owner's message and the capacity refresh. The database is replaced through MuleLevelStore's seams and the
    /// mule's thread, the effect, the chat line and the capacity refresh through Player's; nothing here touches MySQL or a landblock.
    /// Modifies no PropertyManager key (it loads the defaults the mule's stamping reads; the level store's flush setting is only read by its tick, which never runs here).
    /// </summary>
    [TestClass]
    public class FightingMuleLevelUpTests
    {
        private const uint Account = 9801;
        private const uint Lugian = 1003151;
        private const uint Drudge = 1003150;

        private static uint nextGuid = 0x7F8D0000;

        private Func<uint, (bool, List<AccountMuleLevel>)> oldLoad;
        private Func<AccountMuleLevel, bool> oldSave;
        private Func<int, ulong> oldTotalFor;
        private Func<int> oldCeiling;
        private Action<Action> oldSchedule;

        private readonly List<(FightingMule Mule, PlayScript Script)> scripts = new List<(FightingMule, PlayScript)>();
        private readonly List<(uint Account, int MaxLevelAtCall)> refreshes = new List<(uint, int)>();
        private readonly List<string> chat = new List<string>();
        private int muleThreadHops;

        // The owner's level floor: every form starts at level 10, which is 900 XP on the linear curve below.
        private const int Floor = 10;
        private const ulong FloorXp = 900;

        // level L needs (L-1)*100 XP, so no dat file is needed
        private static ulong LinearTotal(int level) => level < 1 ? 0UL : (ulong)(level - 1) * 100UL;

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            FightingMuleTestKit.EnsureReady();
            DefaultPropertyManager.LoadDefaultProperties();
        }

        [TestInitialize]
        public void Setup()
        {
            oldLoad = MuleLevelStore.LoadSource;
            oldSave = MuleLevelStore.SaveSource;
            oldTotalFor = MuleLevelStore.TotalFor;
            oldCeiling = MuleLevelStore.Ceiling;
            oldSchedule = MuleLevelStore.Schedule;

            MuleLevelStore.ResetForTests();
            MuleLevelStore.LoadSource = _ => (true, new List<AccountMuleLevel>());
            MuleLevelStore.SaveSource = _ => true;
            MuleLevelStore.Schedule = work => work();
            MuleLevelStore.TotalFor = LinearTotal;
            MuleLevelStore.Ceiling = () => 300;

            scripts.Clear();
            refreshes.Clear();
            chat.Clear();
            muleThreadHops = 0;

            FightingMule.EnterWorldSeam = m => false;
            Player.MuleOnMuleThread = (mule, action) => { muleThreadHops++; action(); };
            Player.MulePlayScript = (mule, script) => scripts.Add((mule, script));
            Player.MuleRefreshVaultCaps = account => refreshes.Add((account, MuleLevelStore.AccountMaxLevel(account)));
            Player.MuleChatSeam = (player, text) => chat.Add(text);
        }

        [TestCleanup]
        public void Cleanup()
        {
            MuleLevelStore.LoadSource = oldLoad;
            MuleLevelStore.SaveSource = oldSave;
            MuleLevelStore.TotalFor = oldTotalFor;
            MuleLevelStore.Ceiling = oldCeiling;
            MuleLevelStore.Schedule = oldSchedule;
            MuleLevelStore.ResetForTests();

            Player.ResetMuleXpSeams();
            FightingMule.ResetSeams();
        }

        private static FightingMule MuleFor(Player owner, uint form = Lugian, Weenie baseWeenie = null)
        {
            var shaped = FightingMuleWeenie.Shape(baseWeenie ?? FightingMuleTestKit.MuleBase(), null, MuleArchetype.Melee, null, null, Array.Empty<int>());
            var mule = new FightingMule(shaped, new ObjectGuid(nextGuid++));
            // what the summon plan hands a new form: the mule level floor
            mule.InitAsCombatMule(owner, MuleArchetype.Melee, form, MuleLevelStore.MinLevel);
            return mule;
        }

        private static Player OwnerWithMule(out FightingMule mule, uint form = Lugian)
        {
            var owner = FightingMuleTestKit.BarePlayer(Account, "Ann");
            mule = MuleFor(owner, form);
            owner.CombatMule = mule;
            return owner;
        }

        [TestMethod]
        public void Level_up_plays_LevelUp_script_on_mule()
        {
            var owner = OwnerWithMule(out var mule);

            owner.EarnMuleXp(Lugian, 150);   // 900 + 150 = 1050 XP, level 11

            Assert.AreEqual(11, mule.MuleLevel, "restamped to the level the store reached");
            Assert.AreEqual(1, scripts.Count);
            Assert.AreSame(mule, scripts[0].Mule);
            Assert.AreEqual(PlayScript.LevelUp, scripts[0].Script);
            Assert.AreEqual(1, muleThreadHops, "the restamp and the effect ride the mule's own thread, one hop");
            CollectionAssert.AreEqual(new[] { "Your mule has reached level 11." }, chat);
            Assert.AreEqual(11, MuleLevelStore.Get(Account, Lugian).Level);
            Assert.AreEqual(FloorXp + 150, MuleLevelStore.Get(Account, Lugian).TotalXp);
        }

        [TestMethod]
        public void No_level_gain_is_silent()
        {
            var owner = OwnerWithMule(out var mule);

            owner.EarnMuleXp(Lugian, 50);

            Assert.AreEqual(Floor, mule.MuleLevel);
            Assert.AreEqual(0, scripts.Count);
            Assert.AreEqual(0, chat.Count);
            Assert.AreEqual(0, refreshes.Count);
            Assert.AreEqual(0, muleThreadHops);
            Assert.AreEqual(FloorXp + 50, MuleLevelStore.Get(Account, Lugian).TotalXp);
        }

        [TestMethod]
        public void Level_up_keeps_health_fraction()
        {
            var owner = OwnerWithMule(out var mule);

            mule.Health.Current = mule.Health.MaxValue / 2;
            var before = mule.Health.Current / (double)mule.Health.MaxValue;

            owner.EarnMuleXp(Lugian, 450);   // 1350 XP, level 14

            Assert.AreEqual(14, mule.MuleLevel);
            Assert.IsTrue(mule.Health.MaxValue > 0);
            var after = mule.Health.Current / (double)mule.Health.MaxValue;
            Assert.AreEqual(before, after, 1.5 / mule.Health.MaxValue, "the same fraction of the new maximum");
            Assert.IsTrue(mule.Health.Current > 0);
        }

        [TestMethod]
        public void A_multi_level_jump_plays_LevelUp_once_and_names_the_final_level()
        {
            var owner = OwnerWithMule(out var mule);

            owner.EarnMuleXp(Lugian, 450);   // level 10 to 14 in one award

            Assert.AreEqual(14, mule.MuleLevel);
            Assert.AreEqual(1, scripts.Count, "one script for the whole jump");
            Assert.AreEqual(PlayScript.LevelUp, scripts[0].Script);
            Assert.AreEqual(1, muleThreadHops);
            CollectionAssert.AreEqual(new[] { "Your mule has reached level 14." }, chat, "one line, the final level");
            Assert.AreEqual(1, refreshes.Count);
        }

        [TestMethod]
        public void Level_up_refreshes_vault_caps()
        {
            var owner = OwnerWithMule(out _);

            owner.EarnMuleXp(Lugian, 250);   // 1150 XP, level 12

            Assert.AreEqual(1, refreshes.Count);
            Assert.AreEqual(Account, refreshes[0].Account);
            Assert.AreEqual(12, refreshes[0].MaxLevelAtCall, "the refresh runs AFTER the store holds the new level, so it reads it");
        }

        [TestMethod]
        public void Level_up_of_a_form_with_no_live_mule_still_saves_and_refreshes_but_restamps_nothing()
        {
            var owner = OwnerWithMule(out var mule, Drudge);   // the live mule is a different form

            owner.EarnMuleXp(Lugian, 150);

            Assert.AreEqual(11, MuleLevelStore.Get(Account, Lugian).Level);
            Assert.AreEqual(Floor, mule.MuleLevel, "another form's mule is never restamped");
            Assert.AreEqual(0, scripts.Count);
            Assert.AreEqual(1, refreshes.Count);
            CollectionAssert.AreEqual(new[] { "Your mule has reached level 11." }, chat);

            var noMule = FightingMuleTestKit.BarePlayer(Account, "Ann");
            noMule.EarnMuleXp(Lugian, 100);
            Assert.AreEqual(12, MuleLevelStore.Get(Account, Lugian).Level);
        }

        [TestMethod]
        public void A_dead_mule_is_not_restamped_but_its_progress_is_kept()
        {
            var owner = OwnerWithMule(out var mule);

            mule.Health.Current = 0;
            Assert.IsTrue(mule.IsDead || mule.Health.Current == 0);

            owner.EarnMuleXp(Lugian, 150);

            Assert.AreEqual(11, MuleLevelStore.Get(Account, Lugian).Level);
            Assert.AreEqual(Floor, mule.MuleLevel);
            Assert.AreEqual(0, scripts.Count);
        }

        [TestMethod]
        public void A_monster_kill_is_counted_for_the_form()
        {
            var owner = OwnerWithMule(out _);

            owner.EarnMuleXp(Lugian, 0, monsterKill: true);
            owner.EarnMuleXp(Lugian, 10, monsterKill: true);
            owner.EarnMuleXp(Lugian, 10);

            var snapshot = MuleLevelStore.Get(Account, Lugian);
            Assert.AreEqual(2u, snapshot.MonsterKills);
            Assert.AreEqual(0u, snapshot.DuelKills);
            Assert.AreEqual(FloorXp + 20, snapshot.TotalXp);
        }

        [TestMethod]
        public void A_player_with_no_account_earns_nothing()
        {
            var owner = FightingMuleTestKit.BarePlayer(0, "Ann");

            owner.EarnMuleXp(Lugian, 500, true);

            Assert.AreEqual(0, chat.Count);
            Assert.AreEqual(Floor, MuleLevelStore.Get(Account, Lugian).Level, "an untouched form reads the floor");
        }

        [TestMethod]
        public void Body_parts_after_ApplyLevel_are_not_shared_with_weenie()
        {
            var donor = FightingMuleTestKit.MuleBase();
            var owner = FightingMuleTestKit.BarePlayer(Account, "Ann");
            var mule = MuleFor(owner, Lugian, donor);
            owner.CombatMule = mule;

            // what the cached weenie holds before any level-up
            var snapshot = donor.PropertiesBodyPart.ToDictionary(kvp => kvp.Key, kvp => (kvp.Value.DVal, kvp.Value.DVar, kvp.Value.BaseArmor));
            var donorParts = donor.PropertiesBodyPart.Values.ToList();

            owner.EarnMuleXp(Lugian, 250);   // 1150 XP, level 12: ApplyLevel stamps body-part damage and armour again
            owner.EarnMuleXp(Lugian, 750);   // 1900 XP, level 20

            Assert.AreEqual(20, mule.MuleLevel);

            foreach (var (part, expected) in snapshot)
            {
                var held = donor.PropertiesBodyPart[part];
                Assert.AreEqual(expected, (held.DVal, held.DVar, held.BaseArmor), $"the weenie's {part} was written through");
            }

            Assert.IsTrue(donorParts.SequenceEqual(donor.PropertiesBodyPart.Values), "the weenie still holds its own parts");

            foreach (var part in mule.Biota.PropertiesBodyPart.Values)
                Assert.IsFalse(donorParts.Any(d => ReferenceEquals(d, part)), "a mule part is the weenie's own object");
        }
    }
}
