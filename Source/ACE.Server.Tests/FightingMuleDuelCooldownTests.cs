using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity.Enum;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Managers;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Fighting Mules: the per-opponent duel cooldown (mule_duel_pair_cooldown_minutes). A duel kill between two accounts pays duel XP and
    /// counts a duel kill the first time; the same UNORDERED pair then pays nothing until the cooldown runs out. Monster XP, monster kills
    /// and other pairs are untouched. The clock is a seam, so no test sleeps.
    ///
    /// Seeds mule_duel_pair_cooldown_minutes, mule_duel_range and mule_xp_multiplier and restores all three: PropertyManager's caches are shared by every test class.
    /// </summary>
    [TestClass]
    public class FightingMuleDuelCooldownTests
    {
        private long savedMinutes;
        private double savedRange;
        private double savedXpMultiplier;
        private DateTime now;

        private readonly object gate = new object();
        private List<(Player Owner, uint Form, long Xp, bool MonsterKill)> xp;
        private List<(Player Owner, uint Form)> kills;
        private List<(Player Owner, string Text)> notices;

        private Player ann, bob, cat;

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            FightingMuleTestKit.EnsureReady();
            DefaultPropertyManager.LoadDefaultProperties();
        }

        [TestInitialize]
        public void Setup()
        {
            savedMinutes = PropertyManager.GetLong("mule_duel_pair_cooldown_minutes").Item;
            savedRange = PropertyManager.GetDouble("mule_duel_range").Item;
            PropertyManager.ModifyLong("mule_duel_pair_cooldown_minutes", 30);
            PropertyManager.ModifyDouble("mule_duel_range", 20.0);

            // these tests pin the raw XP of a payout, so they run at 1x; the 5x default is pinned in MuleXpMultiplierTests
            savedXpMultiplier = PropertyManager.GetDouble(MuleXpRate.Key, MuleXpRate.DefaultMultiplier).Item;
            PropertyManager.ModifyDouble(MuleXpRate.Key, 1.0);

            FightingMuleRegistry.ResetForTests();
            FightingMule.ResetSeams();
            Creature.ResetMuleXpSeams();
            // these tests are about XP and duel kills: mule kill Marks and the /mk window notice are pinned in MuleKillMarksAndProtectionTests
            Creature.MuleKillMarksPayout = owner => { };
            Creature.MuleKillProtectionNotice = (owner, text) => { };
            DuelKit.UseFlatWorld();

            now = new DateTime(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc);
            MuleDuelCooldown.UtcNow = () => now;

            xp = new List<(Player, uint, long, bool)>();
            kills = new List<(Player, uint)>();
            notices = new List<(Player, string)>();
            Creature.MuleXpPayout = (owner, form, amount, monsterKill) => { lock (gate) xp.Add((owner, form, amount, monsterKill)); };
            Creature.MuleDuelKillPayout = (owner, form) => { lock (gate) kills.Add((owner, form)); };
            Creature.MuleDuelWithheldNotice = (owner, text) => { lock (gate) notices.Add((owner, text)); };

            ann = FightingMuleTestKit.BarePlayer(9811, "Ann");
            bob = FightingMuleTestKit.BarePlayer(9812, "Bob");
            cat = FightingMuleTestKit.BarePlayer(9813, "Cat");
        }

        [TestCleanup]
        public void Cleanup()
        {
            PropertyManager.ModifyLong("mule_duel_pair_cooldown_minutes", savedMinutes);
            PropertyManager.ModifyDouble("mule_duel_range", savedRange);
            PropertyManager.ModifyDouble(MuleXpRate.Key, savedXpMultiplier);

            FightingMuleRegistry.ResetForTests();
            FightingMule.ResetSeams();
            Creature.ResetMuleXpSeams();
            MuleLevelStore.ResetForTests();
        }

        /// <summary>Winner's mule lands the whole of the damage and the killing blow on a fresh mule of the loser, and the kill is settled.</summary>
        private void Duel(Player winner, Player loser)
        {
            var killer = DuelKit.Mule(winner, "10.0.0." + winner.Account.AccountId % 200, 50f);
            var victim = DuelKit.Mule(loser, "10.0.0." + loser.Account.AccountId % 200, 55f);
            victim.ApplyLevel(3);
            victim.DamageHistory.Add(killer, DamageType.Slash, victim.Health.MaxValue);
            victim.OnDeath_GrantXP();
        }

        private void AssertPaid(Player winner, int expectedXpCount, int expectedKills, string why)
        {
            lock (gate)
            {
                Assert.AreEqual(expectedXpCount, xp.Count(p => p.Owner == winner), why + " (xp grants)");
                Assert.AreEqual(expectedKills, kills.Count(k => k.Owner == winner), why + " (duel kills)");
            }
        }

        [TestMethod]
        public void The_first_duel_between_two_accounts_pays_xp_and_counts_the_kill_and_says_nothing()
        {
            Duel(ann, bob);

            AssertPaid(ann, 1, 1, "first duel");
            Assert.IsTrue(xp[0].Xp > 0, "real XP");
            Assert.AreEqual(0, notices.Count);
        }

        [TestMethod]
        public void A_second_duel_inside_the_cooldown_pays_no_xp_counts_no_kill_and_tells_the_winner()
        {
            Duel(ann, bob);

            now = now.AddSeconds(90);

            Duel(ann, bob);

            AssertPaid(ann, 1, 1, "the second duel adds nothing: XP and the /top mulepvp counter are unchanged");
            Assert.AreEqual(1, notices.Count, "told once");
            Assert.AreSame(ann, notices[0].Owner);
            Assert.AreEqual("Your mule beat this opponent recently; no duel reward for 29 more minutes.", notices[0].Text, "28.5 minutes left rounds up to 29");
            Assert.IsTrue(notices[0].Text.All(c => c < 128), "ASCII only");
        }

        [TestMethod]
        public void The_reversed_pair_is_blocked_too()
        {
            Duel(ann, bob);

            now = now.AddMinutes(5);

            Duel(bob, ann);

            AssertPaid(bob, 0, 0, "Bob beating Ann is the same pair as Ann beating Bob");
            Assert.AreEqual(1, notices.Count);
            Assert.AreSame(bob, notices[0].Owner);
            StringAssert.Contains(notices[0].Text, "25 more minutes");
        }

        [TestMethod]
        public void A_third_account_pairing_is_unaffected()
        {
            Duel(ann, bob);

            Duel(cat, bob);
            Duel(ann, cat);

            AssertPaid(cat, 1, 1, "Cat beat Bob: a different pair");
            AssertPaid(ann, 2, 2, "Ann beat Bob, then Cat: two different pairs");
            Assert.AreEqual(0, notices.Count);
        }

        [TestMethod]
        public void After_the_cooldown_expires_the_pair_pays_again_and_a_new_cooldown_starts()
        {
            Duel(ann, bob);

            now = now.AddMinutes(30).AddSeconds(-1);
            Duel(ann, bob);
            AssertPaid(ann, 1, 1, "one second early is still blocked");

            now = now.AddSeconds(1);
            Duel(ann, bob);
            AssertPaid(ann, 2, 2, "at 30 minutes the pair pays again");

            Duel(ann, bob);
            AssertPaid(ann, 2, 2, "and that payout started a fresh cooldown");
        }

        [TestMethod]
        public void A_setting_of_zero_never_blocks_and_stores_nothing()
        {
            PropertyManager.ModifyLong("mule_duel_pair_cooldown_minutes", 0);

            Duel(ann, bob);
            Duel(ann, bob);
            Duel(bob, ann);

            AssertPaid(ann, 2, 2, "cooldown off");
            AssertPaid(bob, 1, 1, "cooldown off");
            Assert.AreEqual(0, notices.Count);

            PropertyManager.ModifyLong("mule_duel_pair_cooldown_minutes", 30);
            Duel(ann, bob);
            AssertPaid(ann, 3, 3, "turning it on afterwards does not count the earlier kills");
        }

        [TestMethod]
        public void An_assist_slice_of_a_pair_on_cooldown_is_withheld_and_the_killing_blow_of_a_free_pair_still_pays()
        {
            // Ann and Bob are on cooldown
            Duel(ann, bob);
            xp.Clear();
            kills.Clear();

            // Bob's mule dies to Ann (70 percent, earlier) and Cat (30 percent, killing blow)
            var annMule = DuelKit.Mule(ann, "10.0.0.1", 50f);
            var catMule = DuelKit.Mule(cat, "10.0.0.3", 51f);
            var victim = DuelKit.Mule(bob, "10.0.0.2", 55f);
            victim.ApplyLevel(3);
            var max = victim.Health.MaxValue;
            victim.DamageHistory.Add(annMule, DamageType.Slash, (uint)(max * 0.7));
            victim.DamageHistory.Add(catMule, DamageType.Slash, (uint)(max * 0.3));
            victim.OnDeath_GrantXP();

            AssertPaid(ann, 0, 0, "Ann's damage-share XP against Bob is withheld");
            AssertPaid(cat, 1, 1, "Cat and Bob are a free pair");
            Assert.AreEqual(1, notices.Count);
            Assert.AreSame(ann, notices[0].Owner);
        }

        [TestMethod]
        public void A_paid_assist_slice_starts_its_own_pair_cooldown_so_a_second_identical_kill_pays_neither()
        {
            for (var kill = 0; kill < 2; kill++)
            {
                // Bob's mule dies to Ann (70 percent, earlier) and Cat (30 percent, killing blow)
                var annMule = DuelKit.Mule(ann, "10.0.0.1", 50f);
                var catMule = DuelKit.Mule(cat, "10.0.0.3", 51f);
                var victim = DuelKit.Mule(bob, "10.0.0.2", 55f);
                victim.ApplyLevel(3);
                var max = victim.Health.MaxValue;
                victim.DamageHistory.Add(annMule, DamageType.Slash, (uint)(max * 0.7));
                victim.DamageHistory.Add(catMule, DamageType.Slash, (uint)(max * 0.3));
                victim.OnDeath_GrantXP();

                now = now.AddMinutes(1);
            }

            AssertPaid(ann, 1, 0, "Ann's assist was paid once, and her pair with Bob is on cooldown for the second kill");
            AssertPaid(cat, 1, 1, "Cat's killing blow was paid once and counted once");
            Assert.AreEqual(2, notices.Count, "both withheld on the second kill");
            CollectionAssert.AreEquivalent(new[] { ann, cat }, notices.Select(n => n.Owner).ToArray());
        }

        [TestMethod]
        public void A_withheld_slice_starts_no_cooldown_of_its_own()
        {
            Duel(ann, bob);

            // Cat assists, Ann (already on cooldown with Bob) lands the kill: Ann's slice is withheld, Cat's is paid
            now = now.AddMinutes(1);
            var catMule = DuelKit.Mule(cat, "10.0.0.3", 51f);
            var annMule = DuelKit.Mule(ann, "10.0.0.1", 50f);
            var victim = DuelKit.Mule(bob, "10.0.0.2", 55f);
            victim.ApplyLevel(3);
            var max = victim.Health.MaxValue;
            victim.DamageHistory.Add(catMule, DamageType.Slash, (uint)(max * 0.5));
            victim.DamageHistory.Add(annMule, DamageType.Slash, (uint)(max * 0.5));
            victim.OnDeath_GrantXP();

            AssertPaid(ann, 1, 1, "Ann's second slice withheld, her first stands");
            AssertPaid(cat, 1, 0, "Cat's assist was paid");

            // the withheld slice did not restart Ann's clock: 30 minutes after the FIRST payout she is paid again
            now = now.AddMinutes(29);
            Duel(ann, bob);
            AssertPaid(ann, 2, 2, "the cooldown ran from the first payout only");
        }

        [TestMethod]
        public void Two_forms_of_one_owner_in_one_kill_are_one_payout_and_both_are_paid()
        {
            var form1 = DuelKit.Mule(ann, "10.0.0.1", 50f);
            var form2 = DuelKit.Mule(ann, "10.0.0.1", 51f, form: 1003152);
            var victim = DuelKit.Mule(bob, "10.0.0.2", 55f);
            victim.ApplyLevel(3);
            var max = victim.Health.MaxValue;
            victim.DamageHistory.Add(form1, DamageType.Slash, (uint)(max * 0.5));
            victim.DamageHistory.Add(form2, DamageType.Slash, (uint)(max * 0.5));
            victim.OnDeath_GrantXP();

            AssertPaid(ann, 2, 1, "both slices ride on the one claim; the killing blow counts one kill");
            Assert.AreEqual(0, notices.Count);
        }

        [TestMethod]
        public void A_huge_setting_value_is_clamped_to_a_year_and_never_throws()
        {
            PropertyManager.ModifyLong("mule_duel_pair_cooldown_minutes", long.MaxValue);

            Assert.AreEqual(TimeSpan.FromDays(365), MuleDuelCooldown.Length());
            Assert.AreEqual(TimeSpan.Zero, MuleDuelCooldown.TryClaim(1, 2), "no throw, and the first claim wins");

            var left = MuleDuelCooldown.TryClaim(2, 1);
            Assert.IsTrue(left > TimeSpan.FromDays(364) && left <= TimeSpan.FromDays(365), "a year, not the raw value");

            Duel(ann, bob);
            AssertPaid(ann, 1, 1, "and a real kill settles normally with the huge value");
        }

        [TestMethod]
        public void Monster_xp_and_monster_kills_are_untouched_for_a_pair_on_cooldown()
        {
            Duel(ann, bob);
            xp.Clear();

            var drudge = DuelKit.Monster();
            drudge.XpOverride = 500;
            drudge.DamageHistory.Add(DuelKit.Mule(ann, "10.0.0.1", 50f), DamageType.Slash, 1000);
            drudge.OnDeath_GrantXP();

            Assert.AreEqual(1, xp.Count);
            Assert.AreEqual((ann, DuelKit.Lugian, 500L, true), xp[0], "the monster slice pays and counts its monster kill");
            Assert.AreEqual(0, notices.Count);
        }

        [TestMethod]
        public void The_pair_key_ignores_order()
        {
            Assert.AreEqual(MuleDuelCooldown.KeyOf(7, 9), MuleDuelCooldown.KeyOf(9, 7));
            Assert.AreNotEqual(MuleDuelCooldown.KeyOf(7, 9), MuleDuelCooldown.KeyOf(7, 10));
        }

        [TestMethod]
        public void Concurrent_claims_of_one_pair_start_exactly_one_cooldown()
        {
            for (var round = 0; round < 30; round++)
            {
                MuleDuelCooldown.ResetForTests();
                MuleDuelCooldown.UtcNow = () => now;

                var a = (uint)(100 + round);
                var b = (uint)(500 + round);
                var wins = 0;

                using var barrier = new Barrier(4);

                var tasks = Enumerable.Range(0, 4).Select(i => Task.Factory.StartNew(() =>
                {
                    barrier.SignalAndWait(TimeSpan.FromSeconds(10));

                    if (MuleDuelCooldown.TryClaim(i % 2 == 0 ? a : b, i % 2 == 0 ? b : a) == TimeSpan.Zero)
                        Interlocked.Increment(ref wins);
                }, TaskCreationOptions.LongRunning)).ToArray();

                Assert.IsTrue(Task.WaitAll(tasks, TimeSpan.FromSeconds(30)));
                Assert.AreEqual(1, wins, $"round {round}: one claim wins, in either order");
            }
        }
    }
}
