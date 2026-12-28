using System;
using System.Collections.Generic;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Server.Entity.AccountVault;
using ACE.Server.Managers;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Fighting Mules: mule_xp_multiplier (owner ruling 2026-12-18, 5x). The multiplier is applied once, in Creature.PayMuleSlices, to monster
    /// kills and duel payouts alike, before rounding; 0 means no mule XP; the setting clamps to 0..100.
    ///
    /// Seeds mule_xp_multiplier and mule_duel_pair_cooldown_minutes and restores both in TestCleanup (PropertyManager's caches are shared by
    /// every test class in the process), so the class passes alone.
    /// </summary>
    [TestClass]
    public class MuleXpMultiplierTests
    {
        private const uint Lugian = 1003151;

        private double savedMultiplier;
        private long savedCooldown;
        private readonly object gate = new object();
        private List<(Player Owner, uint Form, long Xp, bool MonsterKill)> paid;
        private Player ann;

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            FightingMuleTestKit.EnsureReady();
            DefaultPropertyManager.LoadDefaultProperties();
        }

        [TestInitialize]
        public void Setup()
        {
            savedMultiplier = PropertyManager.GetDouble(MuleXpRate.Key, MuleXpRate.DefaultMultiplier).Item;
            savedCooldown = PropertyManager.GetLong("mule_duel_pair_cooldown_minutes").Item;

            // the duel tests are about the multiplier, not the pair cooldown
            PropertyManager.ModifyLong("mule_duel_pair_cooldown_minutes", 0);

            Creature.ResetMuleXpSeams();
            paid = new List<(Player, uint, long, bool)>();
            Creature.MuleXpPayout = (owner, form, xp, kill) => { lock (gate) paid.Add((owner, form, xp, kill)); };

            ann = FightingMuleTestKit.BarePlayer(9961, "Ann");
        }

        [TestCleanup]
        public void Cleanup()
        {
            PropertyManager.ModifyDouble(MuleXpRate.Key, savedMultiplier);
            PropertyManager.ModifyLong("mule_duel_pair_cooldown_minutes", savedCooldown);
            Creature.ResetMuleXpSeams();
        }

        private static void SetMultiplier(double value) => Assert.IsTrue(PropertyManager.ModifyDouble(MuleXpRate.Key, value));

        private List<(Player Owner, uint Form, float Damage)> Slice(float damage) => new List<(Player, uint, float)> { (ann, Lugian, damage) };

        [TestMethod]
        public void The_shipped_default_is_five()
        {
            Assert.AreEqual(5.0, MuleXpRate.DefaultMultiplier);

            // the registered default (PropertyManager's table, and so config-defaults.tsv, which ConfigDefaultsCoverageTests pins to it)
            Assert.AreEqual(5.0, DefaultPropertyManager.DefaultDoubleProperties[MuleXpRate.Key].Item);
        }

        [TestMethod]
        public void A_monster_kill_pays_five_times_the_damage_share_XP()
        {
            SetMultiplier(5.0);

            // 1000 XP, the mule did 400 of the 1000 health: 400 raw, 2000 paid
            Creature.PayMuleSlices(Slice(400f), 1000, 1000f, false);

            Assert.AreEqual(1, paid.Count);
            Assert.AreEqual((ann, Lugian, 2000L, false), paid[0]);
        }

        [TestMethod]
        public void The_killing_blow_flag_is_untouched_by_the_multiplier()
        {
            SetMultiplier(5.0);

            // a monster victim and no killer: the monster-kill flag stays false, whatever the multiplier
            Creature.PayMuleSlices(Slice(1000f), 1000, 1000f, false);

            Assert.AreEqual((ann, Lugian, 5000L, false), paid[0]);
        }

        [TestMethod]
        public void A_duel_payout_pays_five_times_the_damage_share_XP_too()
        {
            SetMultiplier(5.0);

            // a mule victim (victimIsMule), another account's: 600 XP, 50 percent share: 300 raw, 1500 paid
            Creature.PayMuleSlices(Slice(500f), 600, 1000f, true, null, 9962);

            Assert.AreEqual(1, paid.Count);
            Assert.AreEqual((ann, Lugian, 1500L, false), paid[0], "no killing blow here, so no kill flag; the XP is scaled the same way");
        }

        [TestMethod]
        public void The_award_is_scaled_before_it_is_rounded_once()
        {
            SetMultiplier(5.0);

            // 7 XP at a 50 percent share is 3.5 raw. Scaling first gives 17.5 which rounds (to even) to 18. Rounding first would give 4 x 5 = 20.
            Creature.PayMuleSlices(Slice(500f), 7, 1000f, false);

            Assert.AreEqual(18L, paid[0].Xp);
        }

        [TestMethod]
        public void A_multiplier_of_one_is_the_old_rate()
        {
            SetMultiplier(1.0);

            Creature.PayMuleSlices(Slice(400f), 1000, 1000f, false);

            Assert.AreEqual(400L, paid[0].Xp);
        }

        [TestMethod]
        public void A_multiplier_of_zero_pays_no_XP_but_still_reports_the_slice()
        {
            SetMultiplier(0.0);

            Creature.PayMuleSlices(Slice(400f), 1000, 1000f, false);

            Assert.AreEqual(1, paid.Count, "the slice is still handed over so the kill counter works");
            Assert.AreEqual(0L, paid[0].Xp);
        }

        [TestMethod]
        public void The_setting_clamps_to_zero_through_one_hundred()
        {
            SetMultiplier(1000.0);
            Assert.AreEqual(100.0, MuleXpRate.Multiplier());

            Creature.PayMuleSlices(Slice(400f), 1000, 1000f, false);
            Assert.AreEqual(40000L, paid[0].Xp, "100 x 400");

            SetMultiplier(-3.0);
            Assert.AreEqual(0.0, MuleXpRate.Multiplier());

            SetMultiplier(double.NaN);
            Assert.AreEqual(MuleXpRate.DefaultMultiplier, MuleXpRate.Multiplier(), "an unreadable value falls back to the default, not to zero");

            SetMultiplier(2.5);
            Assert.AreEqual(2.5, MuleXpRate.Multiplier());
            Assert.AreEqual(1000L, MuleXpRate.Scale(400.0));
        }

        [TestMethod]
        public void Only_PayMuleSlices_applies_the_multiplier_so_players_own_XP_and_the_store_are_unscaled()
        {
            var deathText = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Creature_Death.cs");
            var pay = PooledLootSourceText.MethodBody(deathText, "internal static void PayMuleSlices(");

            Assert.IsTrue(pay.Contains("MuleXpRate.Scale(totalXP)"), "PayMuleSlices scales the award it hands to MuleXpPayout");
            Assert.AreEqual(1, System.Text.RegularExpressions.Regex.Matches(deathText, "MuleXpRate").Count, "the multiplier is named in exactly one place in Creature_Death.cs");

            var grant = PooledLootSourceText.MethodBody(deathText, "public void OnDeath_GrantXP()");
            Assert.IsFalse(grant.Contains("MuleXpRate"), "a player's own kill XP is never scaled");

            var store = PooledLootSourceText.Read("Source/ACE.Server/Entity/AccountVault/MuleLevelStore.cs");
            Assert.IsFalse(store.Contains("MuleXpRate"), "the store takes the award as given");

            var earn = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_FightingMule.cs"), "internal void EarnMuleXp(");
            Assert.IsFalse(earn.Contains("MuleXpRate"), "EarnMuleXp takes the award as given: scaling twice would be 25x");
        }
    }
}
