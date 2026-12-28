using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity.Enum;
using ACE.Server.Entity;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Managers;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Fighting Mules, owner rulings 2026-12-18: the Beast Effigy summons through /mule's routing (item 3), the mule runs at its owner's
    /// speed (item 4), and no combat summon while the mule is fighting (item 5).
    /// </summary>
    [TestClass]
    public class FightingMuleSummonRulesTests
    {
        private long savedLockout;

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            FightingMuleTestKit.EnsureReady();
            DefaultPropertyManager.LoadDefaultProperties();
        }

        [TestInitialize]
        public void Setup()
        {
            savedLockout = PropertyManager.GetLong("mule_resummon_combat_lockout_seconds").Item;
            PropertyManager.ModifyLong("mule_resummon_combat_lockout_seconds", 10);
            FightingMuleRegistry.ResetForTests();
            FightingMule.ResetSeams();
            DuelKit.UseFlatWorld();
            FightingMule.OnOwnerThread = (owner, action) => { };
        }

        [TestCleanup]
        public void Cleanup()
        {
            PropertyManager.ModifyLong("mule_resummon_combat_lockout_seconds", savedLockout);
            FightingMuleRegistry.ResetForTests();
            FightingMule.ResetSeams();
        }

        // ---- item 3: the effigy summons through /mule's routing ---------------------------------------------------------------------

        [TestMethod]
        public void The_effigy_and_a_bare_mule_command_take_the_one_routing_path()
        {
            var gem = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Gem.cs"), "private bool TryHandleMuleFormTokenUse(Player player)");
            StringAssert.Contains(gem, "player.TrySummonMuleRouted(null,");
            Assert.IsFalse(gem.Contains("MuleSummonHandler.TrySummon("), "the vault vendor's summon is no longer called directly");
            StringAssert.Contains(gem, "MuleFormToken.LookSavedSuffix", "a refused summon still says the look was kept");
            Assert.IsTrue(gem.IndexOf("TrySetMuleForm(", StringComparison.Ordinal) < gem.IndexOf("TrySummonMuleRouted(", StringComparison.Ordinal), "the look is saved first");

            var vendor = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_Mule_Vendor.cs");
            StringAssert.Contains(PooledLootSourceText.MethodBody(vendor, "public void HandleActionSummonMule(string playerName)"), "TrySummonMuleRouted(playerName");

            var routed = PooledLootSourceText.MethodBody(vendor, "internal bool TrySummonMuleRouted(string playerName, out string failReason)");
            Assert.AreEqual(1, System.Text.RegularExpressions.Regex.Matches(routed, "TrySummonMuleCore\\(").Count, "the shared vault-command window is taken exactly once");
            StringAssert.Contains(routed, "DecideMuleRoute(");
            StringAssert.Contains(routed, "TrySummonCombatMule(");
            StringAssert.Contains(routed, "MuleSummonHandler.TrySummon(", "and the peaceful-area vault vendor is still the other branch");
        }

        [TestMethod]
        public void The_routing_decision_the_effigy_gets_is_the_one_a_bare_mule_gets()
        {
            // outside the peaceful areas, own vault, combat on: the fighting mule; inside: the vendor; another account's vault: refused
            var outside = MuleSummonHandler.SummonAreaVerdict.OutsideAllowlist;
            var permitted = MuleSummonHandler.SummonAreaVerdict.Permitted;

            Assert.AreEqual(MuleSummonRoute.Combat, MuleSummonRouting.Decide(outside, true, false, true, true));
            Assert.AreEqual(MuleSummonRoute.Vendor, MuleSummonRouting.Decide(permitted, true, false, true, true));
            Assert.AreEqual(MuleSummonRoute.Refuse, MuleSummonRouting.Decide(outside, true, false, true, false));
            Assert.AreEqual(MuleSummonRoute.Refuse, MuleSummonRouting.Decide(outside, true, true, true, true), "a combat-refused area");
        }

        // ---- item 4: the owner's run speed ------------------------------------------------------------------------------------------

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "ownerRunRate")]
        private static extern ref float OwnerRunRateField(FightingMule mule);

        [TestMethod]
        public void The_match_factor_makes_the_mules_ground_speed_the_owners()
        {
            // a player runs at 4 m/s x run rate; the mule at its cached MoveSpeed x the factor
            Assert.AreEqual(1.0f, FightingMule.MatchOwnerSpeedFactor(2.0f, 8.0f), 0.0001f);
            Assert.AreEqual(1.5f, FightingMule.MatchOwnerSpeedFactor(3.0f, 8.0f), 0.0001f, "a faster owner: the mule speeds up");
            Assert.AreEqual(0.5f, FightingMule.MatchOwnerSpeedFactor(1.0f, 8.0f), 0.0001f, "a slower (burdened, exhausted) owner: the mule slows down");
            Assert.AreEqual(1.0f, FightingMule.MatchOwnerSpeedFactor(0.0f, 8.0f), "no owner read yet: unchanged");
            Assert.AreEqual(1.0f, FightingMule.MatchOwnerSpeedFactor(2.0f, 0.0f), "no mule speed yet: unchanged");
            Assert.AreEqual(10.0f, FightingMule.MatchOwnerSpeedFactor(100.0f, 1.0f), "clamped");
        }

        [TestMethod]
        public void The_mules_move_speed_factor_follows_the_owners_published_run_rate_and_a_plain_pet_is_untouched()
        {
            var owner = FightingMuleTestKit.BarePlayer(9971, "Gus");
            var mule = FightingMuleTestKit.MuleOf(owner);
            mule.MoveSpeed = 8.0f;

            var saved = PetSpeedFloor.ReferenceSpeedSource;

            try
            {
                PetSpeedFloor.ReferenceSpeedSource = () => 0.0f;

                var before = mule.MovementSpeedFactor;
                Assert.AreEqual(1.0f, before, "no owner read yet: the combat pet's own value (the floor is off here)");

                OwnerRunRateField(mule) = 3.0f;
                Assert.AreEqual(1.5f, mule.MovementSpeedFactor, 0.0001f, "the owner's run rate, as published");

                OwnerRunRateField(mule) = 1.0f;
                Assert.AreEqual(0.5f, mule.MovementSpeedFactor, 0.0001f, "re-synced as the owner's speed changes");

                // CONTROL: a plain pet never reads the mule's field
                var pet = FightingMuleTestKit.PetOf(owner);
                pet.MoveSpeed = 8.0f;
                Assert.AreEqual(1.0f, pet.MovementSpeedFactor, 0.0001f);
            }
            finally
            {
                PetSpeedFloor.ReferenceSpeedSource = saved;
            }
        }

        [TestMethod]
        public void The_owners_run_rate_is_only_ever_read_on_the_owners_thread()
        {
            var owner = FightingMuleTestKit.BarePlayer(9972, "Hal");
            var mule = FightingMuleTestKit.MuleOf(owner);
            var queued = new List<Action>();
            FightingMule.OnOwnerThread = (o, action) => queued.Add(action);

            mule.RequestOwnerRunRate(owner);

            Assert.AreEqual(1, queued.Count, "one action handed to the owner's queue");
            Assert.AreEqual(0.0f, mule.OwnerRunRate, "and nothing read from the owner on the mule's thread");

            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/FightingMule.cs"), "internal bool TickLifetime(double currentUnixTime)");
            StringAssert.Contains(body, "RequestOwnerRunRate(P_PetOwner)", "re-requested once a second from the mule's tick");
            var sync = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/FightingMule.cs"), "internal void RequestOwnerRunRate(Player owner)");
            StringAssert.Contains(sync, "SyncOwnerRunRate(owner)", "the read happens inside the action queued to the owner");
        }

        // ---- item 5: no resummon while fighting ------------------------------------------------------------------------------------

        [TestMethod]
        public void The_lockout_rule_counts_down_from_the_last_combat_and_a_setting_of_zero_turns_it_off()
        {
            Assert.AreEqual(0.0, MuleCombatLockout.SecondsLeft(0.0, 1000.0, 10), "never fought");
            Assert.AreEqual(10.0, MuleCombatLockout.SecondsLeft(1000.0, 1000.0, 10), 1e-9);
            Assert.AreEqual(4.0, MuleCombatLockout.SecondsLeft(1000.0, 1006.0, 10), 1e-9);
            Assert.AreEqual(0.0, MuleCombatLockout.SecondsLeft(1000.0, 1010.0, 10), "exactly over");
            Assert.AreEqual(0.0, MuleCombatLockout.SecondsLeft(1000.0, 1500.0, 10));
            Assert.AreEqual(0.0, MuleCombatLockout.SecondsLeft(1000.0, 1001.0, 0), "0 = off");
            Assert.AreEqual(0.0, MuleCombatLockout.SecondsLeft(1000.0, 1001.0, -5), "negative = off");
        }

        [TestMethod]
        public void The_refusal_text_is_whole_seconds_rounded_up_and_singular_at_one()
        {
            Assert.AreEqual("Your mule is in combat. You can summon it again 10 seconds after the fight ends.", MuleCombatText.InCombat(10.0));
            Assert.AreEqual("Your mule is in combat. You can summon it again 5 seconds after the fight ends.", MuleCombatText.InCombat(4.2));
            Assert.AreEqual("Your mule is in combat. You can summon it again 1 second after the fight ends.", MuleCombatText.InCombat(1.0));
            Assert.AreEqual("Your mule is in combat. You can summon it again 1 second after the fight ends.", MuleCombatText.InCombat(0.01));
        }

        [TestMethod]
        public void A_combat_summon_is_refused_while_the_mule_is_fighting_and_the_existing_mule_is_kept()
        {
            var owner = FightingMuleTestKit.BarePlayer(9973, "Ivy");
            var existing = FightingMuleTestKit.MuleOf(owner);
            owner.CombatMule = existing;
            owner.StampMuleCombat(ACE.Common.Time.GetUnixTime() - 2.0);

            Assert.IsFalse(owner.TrySummonCombatMule(9973, out var reason));

            StringAssert.Matches(reason, new System.Text.RegularExpressions.Regex(@"^Your mule is in combat\. You can summon it again (7|8|9) seconds after the fight ends\.$"));
            Assert.AreSame(existing, owner.CombatMule, "a refused summon replaces nothing: no fresh-health swap");
            Assert.IsFalse(existing.IsDestroyed);
        }

        [TestMethod]
        public void Dismissing_the_mule_mid_fight_does_not_clear_the_lock()
        {
            var owner = FightingMuleTestKit.BarePlayer(9974, "Jo");
            owner.CombatMule = FightingMuleTestKit.MuleOf(owner);
            owner.StampMuleCombat(ACE.Common.Time.GetUnixTime());

            owner.QueueEndCombatMule("dismiss");
            Assert.IsNull(owner.CombatMule, "fixture: dismissed");

            Assert.IsFalse(owner.TrySummonCombatMule(9974, out var reason), "the lock is on the owner");
            StringAssert.StartsWith(reason, "Your mule is in combat.");
        }

        [TestMethod]
        public void The_lock_lapses_after_the_setting_and_a_setting_of_zero_never_locks()
        {
            var owner = FightingMuleTestKit.BarePlayer(9975, "Kit");
            var now = ACE.Common.Time.GetUnixTime();

            owner.StampMuleCombat(now - 11.0);
            Assert.AreEqual(0.0, owner.MuleCombatLockoutLeft(now), "10 s after the fight ended: free");

            owner.StampMuleCombat(now - 9.0);
            Assert.IsTrue(owner.MuleCombatLockoutLeft(now) > 0.0, "CONTROL: 9 s after: still locked");

            PropertyManager.ModifyLong("mule_resummon_combat_lockout_seconds", 0);
            Assert.AreEqual(0.0, owner.MuleCombatLockoutLeft(now), "0 turns it off");

            owner.ClearMuleCombatStamp();
            PropertyManager.ModifyLong("mule_resummon_combat_lockout_seconds", 10);
            Assert.AreEqual(0.0, owner.MuleCombatLockoutLeft(now), "never fought");
        }

        [TestMethod]
        public void A_mule_that_deals_or_takes_damage_stamps_its_owner_and_nothing_else_does()
        {
            var owner = FightingMuleTestKit.BarePlayer(9976, "Lu");
            var mule = DuelKit.Mule(owner, "10.0.0.1");
            var monster = DuelKit.Monster();

            Assert.AreEqual(0.0, owner.MuleLastCombatUnix, "fixture: nothing yet");

            mule.NotifyOwnerOfDamage(monster, 25, false);
            Assert.IsTrue(owner.MuleLastCombatUnix > 0.0, "dealt");

            owner.ClearMuleCombatStamp();
            mule.TakeDamage(monster, DamageType.Slash, 10f);
            Assert.IsTrue(owner.MuleLastCombatUnix > 0.0, "took");

            // CONTROLS: a hit of 0 and a plain pet's hit stamp nothing, and a player's refused harm is no combat
            owner.ClearMuleCombatStamp();
            mule.NotifyOwnerOfDamage(monster, 0, false);
            FightingMuleTestKit.PetOf(owner).NotifyOwnerOfDamage(monster, 25, false);
            mule.TakeDamage(owner, DamageType.Slash, 10f);
            Assert.AreEqual(0.0, owner.MuleLastCombatUnix);
        }

        [TestMethod]
        public void The_lockout_is_only_asked_on_the_combat_path_so_the_vendor_is_never_blocked()
        {
            var vendor = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_Mule_Vendor.cs");
            var routed = PooledLootSourceText.MethodBody(vendor, "internal bool TrySummonMuleRouted(string playerName, out string failReason)");
            Assert.IsFalse(routed.Contains("Lockout"), "the vendor branch never reads the lockout");

            var fight = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_FightingMule.cs"), "internal bool TrySummonCombatMule(uint storeAccountId, out string failReason)");
            var lockout = fight.IndexOf("MuleCombatLockoutLeft(", StringComparison.Ordinal);
            Assert.IsTrue(lockout >= 0);
            Assert.IsTrue(lockout < fight.IndexOf("QueueEndCombatMule(\"replaced\")", StringComparison.Ordinal), "the replace path is behind it");

            // the vendor decision for a peaceful area, while locked, is still the vendor
            var owner = FightingMuleTestKit.BarePlayer(9977, "Max");
            owner.StampMuleCombat(ACE.Common.Time.GetUnixTime());
            Assert.IsTrue(owner.MuleCombatLockoutLeft(ACE.Common.Time.GetUnixTime()) > 0.0);
            Assert.AreEqual(MuleSummonRoute.Vendor, MuleSummonRouting.Decide(MuleSummonHandler.SummonAreaVerdict.Permitted, true, false, true, true));
        }

        [TestMethod]
        public void The_lockout_setting_is_defined_and_defaults_to_ten_seconds()
        {
            Assert.AreEqual(10L, DefaultPropertyManager.DefaultLongProperties["mule_resummon_combat_lockout_seconds"].Item);
            Assert.AreEqual(60L, DefaultPropertyManager.DefaultLongProperties["mule_combat_resummon_block_seconds"].Item, "the death penalty is a minute");
        }
    }
}
