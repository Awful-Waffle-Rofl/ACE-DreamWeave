using System;
using System.Collections.Generic;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.Managers;
using ACE.Server.WorldObjects;
using ACE.Server.Entity.AccountVault;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Fighting Mules, Task 7: how a kill's XP is split between the players and the fighting mules in the damage history.
    ///
    /// GOLDEN PIN. <see cref="Non_mule_kills_match_origin_master"/> holds literal per-player awards. They are proven against
    /// <see cref="MasterGrant"/>, a line-for-line copy of origin/master's OnDeath_GrantXP aggregation (the loop and the award
    /// expression, EarnXP replaced by a recording), and that copy is NOT the code under test, so the pin cannot compare a function
    /// with itself. It must pass on the unextracted code first and keep passing after.
    /// Seeds mule_xp_multiplier to 1 per test and restores it; it only loads the defaults the mule's stamping reads otherwise.
    /// </summary>
    [TestClass]
    public class MuleKillXpSplitTests
    {
        private static uint nextGuid = 0x7F7D0000;
        private static uint nextWcid = 996700;

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            FightingMuleTestKit.EnsureReady();
            DefaultPropertyManager.LoadDefaultProperties();
        }

        private static Creature NewCreature(string name, uint maxHealth = 1000, int? xp = 1000)
        {
            var weenie = new Weenie
            {
                WeenieClassId = nextWcid++,
                WeenieType = WeenieType.Creature,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, name } },
                PropertiesAttribute2nd = new Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd>
                {
                    [PropertyAttribute2nd.MaxHealth] = new PropertiesAttribute2nd { InitLevel = maxHealth },
                },
            };

            var creature = new Creature(weenie, new ObjectGuid(nextGuid++));
            creature.Location = new Position(0x00900001, 10f, 10f, 100f, 0f, 0f, 0f, 1f, 0);
            creature.XpOverride = xp;
            return creature;
        }

        /// <summary>
        /// origin/master's OnDeath_GrantXP, verbatim apart from EarnXP becoming a recording: aggregate per awarded player, folding a
        /// pet into its owner, then pay (XpOverride ?? 0) x the clamped share of the credited damage, rounded.
        /// </summary>
        private static Dictionary<Player, long> MasterGrant(Creature victim)
        {
            var paid = new Dictionary<Player, long>();

            var totalHealth = victim.DamageHistory.CreditedHealth;

            if (totalHealth == 0)
                return paid;

            var damageByPlayer = new Dictionary<Player, float>();

            foreach (var kvp in victim.DamageHistory.TotalDamage)
            {
                var damager = kvp.Value.TryGetAttacker();

                var playerDamager = damager as Player;

                if (playerDamager == null && kvp.Value.PetOwner != null)
                    playerDamager = kvp.Value.TryGetPetOwner();

                if (playerDamager == null)
                    continue;

                if (damageByPlayer.TryGetValue(playerDamager, out var existing))
                    damageByPlayer[playerDamager] = existing + kvp.Value.TotalDamage;
                else
                    damageByPlayer[playerDamager] = kvp.Value.TotalDamage;
            }

            foreach (var kvp in damageByPlayer)
            {
                var playerDamager = kvp.Key;

                var damagePercent = Creature.KillSharePercent(kvp.Value, totalHealth);

                var totalXP = (victim.XpOverride ?? 0) * damagePercent;

                paid[playerDamager] = (long)Math.Round(totalXP);
            }

            return paid;
        }

        private static Dictionary<string, long> ByName(Dictionary<Player, long> paid) => paid.ToDictionary(kvp => kvp.Key.Name, kvp => kvp.Value);

        private static void AssertAwards(string scenario, Dictionary<string, long> expected, Creature victim)
        {
            // 1. the literals are origin/master's own numbers
            CollectionAssert.AreEquivalent(expected, ByName(MasterGrant(victim)), scenario + ": literals vs the origin/master copy");

            // 2. the PRODUCTION split pays the same literals: the real SplitKillXp, then the award expression OnDeath_GrantXP applies to each
            // player's total (the player payout itself is EarnXP, which a bare test Player cannot take, so it is not run here)
            var split = Creature.SplitKillXp(victim.DamageHistory.TotalDamage.Values);
            var credited = victim.DamageHistory.CreditedHealth;

            var actual = split.Players.ToDictionary(kvp => kvp.Key.Name, kvp => (long)Math.Round((victim.XpOverride ?? 0) * Creature.KillSharePercent(kvp.Value, credited)));

            CollectionAssert.AreEquivalent(expected, actual, scenario + ": literals vs SplitKillXp");
            Assert.AreEqual(0, split.Mules.Count, scenario + ": no mule in a non-mule kill");

            // and the mule payout path, through its recording seam, pays nobody
            var paid = new List<(Player, uint, long, bool)>();
            Creature.MuleXpPayout = (owner, form, xp, kill) => paid.Add((owner, form, xp, kill));
            Creature.PayMuleSlices(split.Mules, victim.XpOverride ?? 0, credited, false, victim.DamageHistory.LastDamager);
            Assert.AreEqual(0, paid.Count, scenario + ": the mule payout pays nobody");
        }

        [TestMethod]
        public void Non_mule_kills_match_origin_master()
        {
            // solo player: the whole kill
            var solo = NewCreature("Drudge");
            var a1 = FightingMuleTestKit.BarePlayer(9701, "Ann");
            solo.DamageHistory.Add(a1, DamageType.Slash, 250);
            AssertAwards("solo", new Dictionary<string, long> { ["Ann"] = 1000 }, solo);

            // a player and their pet fold into one contributor (30 + 20 of 100 = 500), the other player has 500
            var petKill = NewCreature("Drudge");
            var a2 = FightingMuleTestKit.BarePlayer(9702, "Ann");
            var b2 = FightingMuleTestKit.BarePlayer(9703, "Bob");
            var pet = FightingMuleTestKit.PetOf(a2);
            petKill.DamageHistory.Add(a2, DamageType.Slash, 30);
            petKill.DamageHistory.Add(pet, DamageType.Slash, 20);
            petKill.DamageHistory.Add(b2, DamageType.Slash, 50);
            AssertAwards("player and pet", new Dictionary<string, long> { ["Ann"] = 500, ["Bob"] = 500 }, petKill);

            // two players, 100 and 300: 250 and 750
            var two = NewCreature("Drudge");
            var a3 = FightingMuleTestKit.BarePlayer(9704, "Ann");
            var b3 = FightingMuleTestKit.BarePlayer(9705, "Bob");
            two.DamageHistory.Add(a3, DamageType.Slash, 100);
            two.DamageHistory.Add(b3, DamageType.Slash, 300);
            AssertAwards("two players", new Dictionary<string, long> { ["Ann"] = 250, ["Bob"] = 750 }, two);

            // a NoKillCredit ally's 500 never cuts the players' shares
            var ally = NewCreature("Drudge");
            var knight = NewCreature("Knight");
            knight.NoKillCredit = true;
            var a4 = FightingMuleTestKit.BarePlayer(9706, "Ann");
            var b4 = FightingMuleTestKit.BarePlayer(9707, "Bob");
            ally.DamageHistory.Add(knight, DamageType.Slash, 500);
            ally.DamageHistory.Add(a4, DamageType.Slash, 100);
            ally.DamageHistory.Add(b4, DamageType.Slash, 300);
            AssertAwards("NoKillCredit ally", new Dictionary<string, long> { ["Ann"] = 250, ["Bob"] = 750 }, ally);

            // rounding: 1 and 2 of 3
            var thirds = NewCreature("Drudge");
            var a5 = FightingMuleTestKit.BarePlayer(9708, "Ann");
            var b5 = FightingMuleTestKit.BarePlayer(9709, "Bob");
            thirds.DamageHistory.Add(a5, DamageType.Slash, 1);
            thirds.DamageHistory.Add(b5, DamageType.Slash, 2);
            AssertAwards("thirds", new Dictionary<string, long> { ["Ann"] = 333, ["Bob"] = 667 }, thirds);
        }

        // ================================================================ the mule's slice

        private const uint Lugian = 1003151;

        private double savedXpMultiplier;

        // These tests pin the raw damage-share award, so they run at 1x; the 5x default is pinned in MuleXpMultiplierTests.
        [TestInitialize]
        public void Setup()
        {
            savedXpMultiplier = PropertyManager.GetDouble(MuleXpRate.Key, MuleXpRate.DefaultMultiplier).Item;
            PropertyManager.ModifyDouble(MuleXpRate.Key, 1.0);

            FightingMule.ResetSeams();
            Creature.ResetMuleXpSeams();
            // these tests are about XP and duel kills: mule kill Marks and the /mk window notice are pinned in MuleKillMarksAndProtectionTests
            Creature.MuleKillMarksPayout = owner => { };
            Creature.MuleKillProtectionNotice = (owner, text) => { };
        }

        [TestCleanup]
        public void Cleanup()
        {
            PropertyManager.ModifyDouble(MuleXpRate.Key, savedXpMultiplier);

            FightingMule.ResetSeams();
            Creature.ResetMuleXpSeams();
        }

        private static FightingMule MuleFor(Player owner, uint form = Lugian, MuleArchetype? archetype = MuleArchetype.Melee)
        {
            FightingMule.EnterWorldSeam = m => false;

            var shaped = FightingMuleWeenie.Shape(FightingMuleTestKit.MuleBase(), null, archetype, null, null, Array.Empty<int>());
            var mule = new FightingMule(shaped, new ObjectGuid(nextGuid++));
            mule.InitAsCombatMule(owner, archetype, form, 1);
            return mule;
        }

        private static List<(Player Owner, uint Form, long Xp, bool Kill)> RecordPayouts()
        {
            var paid = new List<(Player, uint, long, bool)>();
            Creature.MuleXpPayout = (owner, form, xp, kill) => paid.Add((owner, form, xp, kill));

            // Task 8: a duel kill rides its own recorder; these tests only watch the XP, so it records and is not asserted here
            Creature.MuleDuelKillPayout = (owner, form) => { };
            return paid;
        }

        [TestMethod]
        public void Owner_30_mule_70_pays_owner_30_only_and_mule_70()
        {
            var victim = NewCreature("Drudge");
            var owner = FightingMuleTestKit.BarePlayer(9711, "Ann");
            var mule = MuleFor(owner);

            victim.DamageHistory.Add(owner, DamageType.Slash, 30);
            victim.DamageHistory.Add(mule, DamageType.Slash, 70);

            var split = Creature.SplitKillXp(victim.DamageHistory.TotalDamage.Values);

            Assert.AreEqual(1, split.Players.Count);
            Assert.AreEqual(30f, split.Players[owner], "the owner's slice is the owner's own damage only, the mule is not folded in");

            var credited = victim.DamageHistory.CreditedHealth;
            Assert.AreEqual(300L, (long)Math.Round(victim.XpOverride.Value * Creature.KillSharePercent(split.Players[owner], credited)));

            Assert.AreEqual(1, split.Mules.Count);
            Assert.AreSame(owner, split.Mules[0].Owner);
            Assert.AreEqual(Lugian, split.Mules[0].FormWcid);
            Assert.AreEqual(70f, split.Mules[0].Damage);

            var paid = RecordPayouts();
            Creature.PayMuleSlices(split.Mules, victim.XpOverride.Value, credited, false, victim.DamageHistory.LastDamager);

            Assert.AreEqual(1, paid.Count);
            Assert.AreEqual((owner, Lugian, 700L, true), paid[0], "the mule's slice: 70 percent of 1000, and it landed the last blow so one monster kill");
        }

        [TestMethod]
        public void Plain_pet_still_folds_into_owner()
        {
            var victim = NewCreature("Drudge");
            var owner = FightingMuleTestKit.BarePlayer(9712, "Ann");
            var pet = FightingMuleTestKit.PetOf(owner);

            victim.DamageHistory.Add(owner, DamageType.Slash, 30);
            victim.DamageHistory.Add(pet, DamageType.Slash, 20);

            var split = Creature.SplitKillXp(victim.DamageHistory.TotalDamage.Values);

            Assert.AreEqual(1, split.Players.Count);
            Assert.AreEqual(50f, split.Players[owner]);
            Assert.AreEqual(0, split.Mules.Count);
            Assert.IsFalse(new DamageHistoryInfo(pet).IsFightingMule);
        }

        [TestMethod]
        public void Mule_slice_never_reaches_EarnXP()
        {
            // The victim's only damager is the mule. The real OnDeath_GrantXP runs: were the slice paid through the owner's EarnXP, a bare
            // test Player (no session, no enchantment registry) would throw there. It must reach the mule payout seam alone.
            var victim = NewCreature("Drudge");
            var owner = FightingMuleTestKit.BarePlayer(9713, "Ann");
            var mule = MuleFor(owner);

            victim.DamageHistory.Add(mule, DamageType.Slash, 250);

            var paid = RecordPayouts();

            victim.OnDeath_GrantXP();

            Assert.AreEqual(1, paid.Count);
            Assert.AreEqual((owner, Lugian, 1000L, true), paid[0]);

            // and structurally: the payout and the earning side name no player-XP path
            var forbidden = new[] { "EarnXP", "EarnLuminance", "Fellowship", "Allegiance", "UpdateXpAndLevel", "GrantXP", "GrantLuminance", "RaiseSkill", "AddXp(" };
            var pay = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Creature_Death.cs"), "internal static void PayMuleSlices(");
            var earn = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_FightingMule.cs"), "internal void EarnMuleXp(");

            foreach (var token in forbidden.Where(t => t != "AddXp("))
            {
                Assert.IsFalse(pay.Contains(token), "PayMuleSlices names " + token);
                Assert.IsFalse(earn.Contains(token), "EarnMuleXp names " + token);
            }

            Assert.IsTrue(earn.Contains("MuleLevelStore.AddXp("), "the mule's XP goes to the level store");
        }

        [TestMethod]
        public void OnDeath_GrantXP_splits_before_it_pays()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Creature_Death.cs"), "public void OnDeath_GrantXP()");

            StringAssert.Contains(body, "SplitKillXp(DamageHistory.TotalDamage.Values)");
            StringAssert.Contains(body, "var damageByPlayer = split.Players;");
            StringAssert.Contains(body, "PayMuleSlices(split.Mules, XpOverride ?? 0, totalHealth, this is FightingMule, DamageHistory.LastDamager, (this as FightingMule)?.OwnerAccountId ?? 0, (this as FightingMule)?.P_PetOwner)");
            Assert.IsFalse(body.Contains("EarnMuleXp"), "the loop never earns for the mule directly; the payout seam hands it to the owner's thread");
        }

        [TestMethod]
        public void Passive_mule_earns_nothing()
        {
            var victim = NewCreature("Drudge");
            var owner = FightingMuleTestKit.BarePlayer(9714, "Ann");
            var passive = MuleFor(owner, Lugian, null);

            Assert.IsFalse(passive.CanFight);

            victim.DamageHistory.Add(owner, DamageType.Slash, 30);
            victim.DamageHistory.Add(passive, DamageType.Slash, 70);

            var split = Creature.SplitKillXp(victim.DamageHistory.TotalDamage.Values);

            Assert.AreEqual(0, split.Mules.Count, "a form that cannot fight is paid nothing");
            Assert.AreEqual(30f, split.Players[owner], "and its damage is not folded into the owner either");

            var paid = RecordPayouts();
            Creature.PayMuleSlices(split.Mules, 1000, victim.DamageHistory.CreditedHealth, false);
            Assert.AreEqual(0, paid.Count);
        }

        [TestMethod]
        public void A_mule_whose_owner_is_gone_earns_nothing()
        {
            var victim = NewCreature("Drudge");
            var owner = FightingMuleTestKit.BarePlayer(9715, "Ann");
            var mule = MuleFor(owner);
            var info = new DamageHistoryInfo(mule, 70);

            mule.P_PetOwner = null;

            var gone = new DamageHistoryInfo(mule, 70);
            Assert.IsTrue(gone.IsFightingMule);
            Assert.AreEqual(0, Creature.SplitKillXp(new[] { gone }).Mules.Count);
            Assert.AreEqual(1, Creature.SplitKillXp(new[] { info }).Mules.Count, "the first entry kept its owner");
        }

        [TestMethod]
        public void A_mule_killing_a_mule_pays_xp_but_counts_no_monster_kill()
        {
            var owner = FightingMuleTestKit.BarePlayer(9716, "Ann");
            var enemyOwner = FightingMuleTestKit.BarePlayer(9717, "Bob");
            var victim = MuleFor(enemyOwner);
            victim.XpOverride = 400;
            var attacker = MuleFor(owner);

            victim.DamageHistory.Add(attacker, DamageType.Slash, 100);

            var paid = RecordPayouts();
            victim.OnDeath_GrantXP();

            Assert.AreEqual(1, paid.Count);
            Assert.AreEqual((owner, Lugian, 400L, false), paid[0], "damage-share XP the same way (design rule 20); the duel kill is counted by PayMuleSlices through MuleDuelKillPayout (FightingMuleDuelTests)");
        }

        [TestMethod]
        public void Monster_kill_counts_only_for_the_mule_that_landed_the_killing_blow()
        {
            // two mules of different owners, no player damage (so the real OnDeath_GrantXP runs): Ann's mule deals 70 first, Cat's mule lands the last 30
            var victim = NewCreature("Drudge");
            var ann = FightingMuleTestKit.BarePlayer(9719, "Ann");
            var cat = FightingMuleTestKit.BarePlayer(9720, "Cat");
            var annMule = MuleFor(ann);
            var catMule = MuleFor(cat);

            victim.DamageHistory.Add(annMule, DamageType.Slash, 70);
            victim.DamageHistory.Add(catMule, DamageType.Slash, 30);

            var paid = RecordPayouts();
            victim.OnDeath_GrantXP();

            Assert.AreEqual(2, paid.Count);
            Assert.AreEqual((ann, Lugian, 700L, false), paid.Single(p => p.Owner == ann), "70 percent of the XP, but not the killing blow: no kill");
            Assert.AreEqual((cat, Lugian, 300L, true), paid.Single(p => p.Owner == cat), "the killing blow: one kill");
        }

        [TestMethod]
        public void A_mule_with_70_percent_whose_owner_lands_the_killing_blow_earns_xp_and_no_kill()
        {
            var victim = NewCreature("Drudge");
            var owner = FightingMuleTestKit.BarePlayer(9721, "Ann");
            var mule = MuleFor(owner);

            victim.DamageHistory.Add(mule, DamageType.Slash, 70);
            victim.DamageHistory.Add(owner, DamageType.Slash, 30);   // the owner lands the killing blow

            Assert.AreSame(owner, victim.DamageHistory.LastDamager.TryGetAttacker());

            var split = Creature.SplitKillXp(victim.DamageHistory.TotalDamage.Values);
            var paid = RecordPayouts();
            Creature.PayMuleSlices(split.Mules, victim.XpOverride.Value, victim.DamageHistory.CreditedHealth, false, victim.DamageHistory.LastDamager);

            Assert.AreEqual(1, paid.Count);
            Assert.AreEqual((owner, Lugian, 700L, false), paid[0]);

            // and when the mule lands it instead, the same slice counts one kill
            var other = NewCreature("Drudge");
            other.DamageHistory.Add(owner, DamageType.Slash, 30);
            other.DamageHistory.Add(mule, DamageType.Slash, 70);

            var split2 = Creature.SplitKillXp(other.DamageHistory.TotalDamage.Values);
            paid.Clear();
            Creature.PayMuleSlices(split2.Mules, other.XpOverride.Value, other.DamageHistory.CreditedHealth, false, other.DamageHistory.LastDamager);
            Assert.AreEqual((owner, Lugian, 700L, true), paid.Single());
        }

        [TestMethod]
        public void A_mules_kill_credit_still_reaches_its_owner()
        {
            // effigy fill, kill tasks, quest counters and pet-kill weapon effects all resolve the killer through the pet owner
            var owner = FightingMuleTestKit.BarePlayer(9718, "Ann");
            var mule = MuleFor(owner);

            var killer = new DamageHistoryInfo(mule, 10);

            Assert.IsTrue(killer.IsFightingMule);
            Assert.AreSame(owner, killer.TryGetPetOwner());
            Assert.AreEqual(owner.Guid, DamageHistoryInfo.ResolvePetOwnerAsKiller(killer).Guid);
            Assert.AreSame(owner, killer.TryGetPetOwnerOrAttacker());
        }
    }
}
