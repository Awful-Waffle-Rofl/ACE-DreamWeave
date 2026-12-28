using System;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Common;
using ACE.Entity.Enum.Properties;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Managers;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Fighting Mules: the mule's life with no summon slot. Everything here runs on a bare Player and an unplaced mule; the owner-thread hop
    /// (FightingMule.OnOwnerThread) runs inline. Seeds the keys it reads and restores them.
    /// </summary>
    [TestClass]
    public class FightingMuleLifecycleTests
    {
        private long savedBlockSeconds;
        private string savedAllowlist;
        private string savedDenylist;
        private string savedVaultDenylist;
        private bool savedCombatEnabled;

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            FightingMuleTestKit.EnsureReady();
            DefaultPropertyManager.LoadDefaultProperties();
        }

        [TestInitialize]
        public void Setup()
        {
            savedBlockSeconds = PropertyManager.GetLong("mule_combat_resummon_block_seconds").Item;
            savedAllowlist = PropertyManager.GetString("account_vault_allowlist").Item;
            savedVaultDenylist = PropertyManager.GetString("account_vault_denylist").Item;
            savedDenylist = PropertyManager.GetString("mule_combat_denylist").Item;
            savedCombatEnabled = PropertyManager.GetBool("mule_combat_enabled").Item;

            PropertyManager.ModifyLong("mule_combat_resummon_block_seconds", 120);
            PropertyManager.ModifyBool("mule_combat_enabled", true);
            PropertyManager.ModifyString("account_vault_allowlist", "0090");
            PropertyManager.ModifyString("account_vault_denylist", "");
            PropertyManager.ModifyString("mule_combat_denylist", "0066,0067,0069,00BC,586B");

            FightingMule.OnOwnerThread = (owner, action) => action();

            // progress writes go nowhere: the account has no rows
            MuleLevelStore.ResetForTests();
        }

        [TestCleanup]
        public void Cleanup()
        {
            PropertyManager.ModifyLong("mule_combat_resummon_block_seconds", savedBlockSeconds);
            PropertyManager.ModifyString("account_vault_allowlist", savedAllowlist);
            PropertyManager.ModifyString("account_vault_denylist", savedVaultDenylist);
            PropertyManager.ModifyString("mule_combat_denylist", savedDenylist);
            PropertyManager.ModifyBool("mule_combat_enabled", savedCombatEnabled);

            FightingMule.ResetSeams();
            MuleCombatArea.ResetSeams();
        }

        private static ACE.Entity.Position At(ushort landblock) => new ACE.Entity.Position
        {
            LandblockId = new ACE.Entity.LandblockId(landblock),
            PositionX = 50f,
            PositionY = 50f,
            PositionZ = 0f,
            RotationW = 1f,
        };

        private static FightingMule Held(Player owner)
        {
            var mule = FightingMuleTestKit.MuleOf(owner);
            owner.CombatMule = mule;
            return mule;
        }

        // ---- no pet slot ----------------------------------------------------------------------------------------------------

        [TestMethod]
        public void Summoning_pets_leaves_combat_mule_set()
        {
            var owner = FightingMuleTestKit.BarePlayer();
            var mule = Held(owner);

            // a full loadout: the primary slot, the Summon 2x second slot, and the mule, each in its own reference
            var primary = FightingMuleTestKit.PetOf(owner);
            var secondary = FightingMuleTestKit.PetOf(owner);
            owner.CurrentActivePet = primary;
            owner.SecondaryActivePet = secondary;

            Assert.AreSame(mule, owner.CombatMule);
            Assert.AreSame(primary, owner.CurrentActivePet);
            Assert.AreSame(secondary, owner.SecondaryActivePet);
            Assert.AreNotSame(mule, owner.CurrentActivePet);
            Assert.AreNotSame(mule, owner.SecondaryActivePet);
            Assert.IsFalse(mule.IsDestroyed);

            // the pet swap path (CombatPet retirement) destroys the old pets; the mule is untouched
            primary.RemovalReason = "swap";
            primary.Destroy();
            secondary.RemovalReason = "swap";
            secondary.Destroy();

            Assert.AreSame(mule, owner.CombatMule);
            Assert.IsFalse(mule.IsDestroyed);
        }

        [TestMethod]
        public void Dismissing_a_pet_never_ends_mule()
        {
            var owner = FightingMuleTestKit.BarePlayer();
            var mule = Held(owner);
            var pet = FightingMuleTestKit.PetOf(owner);
            owner.CurrentActivePet = pet;

            pet.RemovalReason = "dismiss";
            pet.Destroy();

            Assert.IsNull(owner.CurrentActivePet);
            Assert.AreSame(mule, owner.CombatMule);
            Assert.IsFalse(mule.IsDestroyed);
        }

        [TestMethod]
        public void Destroy_clears_only_CombatMule()
        {
            var owner = FightingMuleTestKit.BarePlayer();
            var mule = Held(owner);
            var primary = FightingMuleTestKit.PetOf(owner);
            var secondary = FightingMuleTestKit.PetOf(owner);
            owner.CurrentActivePet = primary;
            owner.SecondaryActivePet = secondary;

            mule.Destroy();

            Assert.IsNull(owner.CombatMule);
            Assert.AreSame(primary, owner.CurrentActivePet, "the primary pet slot is not the mule's");
            Assert.AreSame(secondary, owner.SecondaryActivePet, "nor is the Summon 2x slot");
        }

        [TestMethod]
        public void Destroying_a_stale_mule_does_not_drop_its_replacement()
        {
            var owner = FightingMuleTestKit.BarePlayer();
            var old = FightingMuleTestKit.MuleOf(owner);
            var current = Held(owner);

            old.Destroy();

            Assert.AreSame(current, owner.CombatMule);
        }

        // ---- the resummon block ---------------------------------------------------------------------------------------------

        [TestMethod]
        public void Mule_death_sets_block_for_setting_seconds()
        {
            var owner = FightingMuleTestKit.BarePlayer();
            var mule = Held(owner);

            var before = Time.GetUnixTime();
            mule.OnMuleDied();
            var after = Time.GetUnixTime();

            Assert.IsNull(owner.CombatMule, "a dead mule is not held");
            Assert.IsTrue(owner.MuleCombatBlockedUntil.HasValue);
            Assert.IsTrue(owner.MuleCombatBlockedUntil.Value >= (long)before + 120 && owner.MuleCombatBlockedUntil.Value <= (long)after + 121,
                $"blocked until {owner.MuleCombatBlockedUntil} for a start of {before}");

            PropertyManager.ModifyLong("mule_combat_resummon_block_seconds", 30);
            var other = FightingMuleTestKit.BarePlayer();
            Held(other).OnMuleDied();

            Assert.IsTrue(other.MuleCombatBlockedUntil.Value <= (long)Time.GetUnixTime() + 31, "the block follows the setting");
        }

        [TestMethod]
        public void Block_text_counts_down_in_whole_seconds()
        {
            Assert.AreEqual("Your mule is still recovering. Try again in 90 seconds.", MuleCombatText.StillRecovering(89.2));
            Assert.AreEqual("Your mule is still recovering. Try again in 1 seconds.", MuleCombatText.StillRecovering(0.1));
        }

        [DataTestMethod]
        [DataRow("leash")]
        [DataRow("ownerdeath")]
        [DataRow("ownerportal")]
        [DataRow("ownerlost")]
        [DataRow("dismiss")]
        [DataRow("replaced")]
        [DataRow("vendor")]
        public void Leash_and_owner_death_set_no_block(string reason)
        {
            var owner = FightingMuleTestKit.BarePlayer();
            var mule = Held(owner);

            mule.EndNow(reason);

            Assert.IsTrue(mule.IsDestroyed);
            Assert.IsNull(owner.CombatMule);
            Assert.IsNull(owner.MuleCombatBlockedUntil, $"{reason} must not block");
        }

        [TestMethod]
        public void QueueEndCombatMule_never_arms_the_block()
        {
            var owner = FightingMuleTestKit.BarePlayer();
            Held(owner);

            owner.QueueEndCombatMule("dismiss");

            Assert.IsNull(owner.MuleCombatBlockedUntil);
        }

        [TestMethod]
        public void A_zero_block_setting_is_no_block()
        {
            PropertyManager.ModifyLong("mule_combat_resummon_block_seconds", 0);

            var owner = FightingMuleTestKit.BarePlayer();
            Held(owner).OnMuleDied();

            Assert.IsNull(owner.MuleCombatBlockedUntil);
        }

        // ---- when the mule ends itself --------------------------------------------------------------------------------------

        private static FightingMule.MuleOwnerState Healthy() => new FightingMule.MuleOwnerState { HoldsMule = true, SameInstance = true, Distance = 5.0f };

        [TestMethod]
        public void EndReasonFor_names_every_reason_in_order()
        {
            var fight = MuleSummonRoute.Combat;

            Assert.IsNull(FightingMule.EndReasonFor(Healthy(), fight));

            var s = Healthy(); s.Lost = true; s.Dead = true;
            Assert.AreEqual("ownerlost", FightingMule.EndReasonFor(s, fight));

            s = Healthy(); s.Dead = true; s.Teleporting = true;
            Assert.AreEqual("ownerdeath", FightingMule.EndReasonFor(s, fight));

            s = Healthy(); s.Teleporting = true;
            Assert.AreEqual("ownerportal", FightingMule.EndReasonFor(s, fight));

            s = Healthy(); s.HoldsMule = false;
            Assert.AreEqual("superseded", FightingMule.EndReasonFor(s, fight));

            s = Healthy(); s.SameInstance = false;
            Assert.AreEqual("leash", FightingMule.EndReasonFor(s, fight));

            s = Healthy(); s.Distance = FightingMule.LeashDistance + 1;
            Assert.AreEqual("leash", FightingMule.EndReasonFor(s, fight));

            s = Healthy(); s.Distance = FightingMule.LeashDistance;
            Assert.IsNull(FightingMule.EndReasonFor(s, fight), "exactly at the leash is still in it");

            Assert.AreEqual("peaceful", FightingMule.EndReasonFor(Healthy(), MuleSummonRoute.Vendor));
            Assert.AreEqual("refusedarea", FightingMule.EndReasonFor(Healthy(), MuleSummonRoute.Refuse));
        }

        [TestMethod]
        public void Peaceful_area_entry_ends_mule_without_block()
        {
            var owner = FightingMuleTestKit.BarePlayer();
            var mule = Held(owner);

            // the allowlisted landblock (0090) is a peaceful area: the route a summon would take there is the vendor
            var route = FightingMule.AreaRoute(At(0x0090), _ => false);
            Assert.AreEqual(MuleSummonRoute.Vendor, route);

            var reason = FightingMule.EndReasonFor(Healthy(), route);
            Assert.AreEqual("peaceful", reason);
            Assert.AreEqual(MuleCombatText.ReturnsToVault, MuleCombatText.EndMessage(reason), "the owner is told, in the brief's words");

            mule.EndNow(reason);

            Assert.IsTrue(mule.IsDestroyed);
            Assert.IsNull(owner.CombatMule);
            Assert.IsNull(owner.MuleCombatBlockedUntil, "walking into the Marketplace never blocks a resummon");
        }

        [TestMethod]
        public void The_area_route_reads_fightable_open_ground_as_combat()
        {
            MuleCombatArea.ResetSeams();
            MuleCombatArea.GauntletRunInInstance = _ => null;
            MuleCombatArea.TrialInInstance = _ => false;
            MuleCombatArea.SpeedCourseInInstance = _ => false;
            MuleCombatArea.PvpMatchAt = _ => false;

            Assert.AreEqual(MuleSummonRoute.Combat, FightingMule.AreaRoute(At(0x0123), _ => false));
            Assert.AreEqual(MuleSummonRoute.Refuse, FightingMule.AreaRoute(At(0x0066), _ => false), "a combat-denylisted landblock");
            Assert.AreEqual(MuleSummonRoute.Vendor, FightingMule.AreaRoute(At(0x0123), _ => true), "a housing settlement is peaceful");

            PropertyManager.ModifyString("account_vault_denylist", "0123");
            Assert.AreEqual(MuleSummonRoute.Refuse, FightingMule.AreaRoute(At(0x0123), _ => false), "a vault-denylisted landblock");

            PropertyManager.ModifyString("account_vault_denylist", "");
            PropertyManager.ModifyBool("mule_combat_enabled", false);
            Assert.AreEqual(MuleSummonRoute.Refuse, FightingMule.AreaRoute(At(0x0123), _ => false), "combat switched off: a mule already out leaves");
        }

        [TestMethod]
        public void Refused_area_message_is_the_cannot_fight_line()
        {
            Assert.AreEqual("Your mule cannot fight here.", MuleCombatText.EndMessage("refusedarea"));
            Assert.IsNull(MuleCombatText.EndMessage("leash"));
            Assert.IsNull(MuleCombatText.EndMessage("dismiss"));
        }

        // ---- replacing --------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void Resummon_replaces_old_mule()
        {
            var owner = FightingMuleTestKit.BarePlayer();
            var old = Held(owner);

            owner.QueueEndCombatMule("replaced");

            Assert.IsTrue(old.IsDestroyed, "the old mule is gone (it has no landblock, so it ends in place)");
            Assert.IsNull(owner.CombatMule);

            var fresh = Held(owner);

            Assert.AreSame(fresh, owner.CombatMule);
            Assert.IsFalse(fresh.IsDestroyed);
            Assert.IsNull(owner.MuleCombatBlockedUntil);
        }

        [TestMethod]
        public void Vendor_summon_in_peaceful_area_ends_combat_mule()
        {
            var owner = FightingMuleTestKit.BarePlayer();
            var mule = Held(owner);

            owner.QueueEndCombatMule("vendor");

            Assert.IsTrue(mule.IsDestroyed);
            Assert.IsNull(owner.CombatMule);
            Assert.IsNull(owner.MuleCombatBlockedUntil);
        }

        [TestMethod]
        public void The_vendor_route_of_HandleActionSummonMule_ends_the_combat_mule_after_the_vendor_summon_succeeds()
        {
            var source = System.IO.File.ReadAllText(FindFile("Source/ACE.Server/WorldObjects/Player_Mule_Vendor.cs"));

            var summon = source.IndexOf("MuleSummonHandler.TrySummon(this, storeAccountId, out failReason, ownerName)", StringComparison.Ordinal);
            var ends = source.IndexOf("QueueEndCombatMule(\"vendor\")", StringComparison.Ordinal);

            Assert.IsTrue(summon > 0 && ends > summon, "QueueEndCombatMule(\"vendor\") must follow the vendor TrySummon in HandleActionSummonMule");
        }

        [TestMethod]
        public void The_tick_and_death_paths_reach_the_mule()
        {
            // Monster_Tick drives the lifetime check (nothing else calls SlowTick for a combat pet), and CombatPet.OnDeath hands the death to the mule.
            // Both are wiring a bare unit test cannot reach without a landblock, so they are pinned at the call site.
            var tick = System.IO.File.ReadAllText(FindFile("Source/ACE.Server/WorldObjects/Monster_Tick.cs"));
            StringAssert.Contains(tick, "this is FightingMule fightingMule && fightingMule.TickLifetime(currentUnixTime)");

            var pet = System.IO.File.ReadAllText(FindFile("Source/ACE.Server/WorldObjects/CombatPet.cs"));
            StringAssert.Contains(pet, "if (this is FightingMule mule)");
            StringAssert.Contains(pet, "mule.OnMuleDied();");
        }

        private static string FindFile(string relative)
        {
            var dir = new System.IO.DirectoryInfo(AppContext.BaseDirectory);

            while (dir != null)
            {
                var candidate = System.IO.Path.Combine(dir.FullName, relative.Replace('/', System.IO.Path.DirectorySeparatorChar));

                if (System.IO.File.Exists(candidate))
                    return candidate;

                dir = dir.Parent;
            }

            Assert.Fail($"Could not find {relative} by walking up from {AppContext.BaseDirectory}");
            return null;
        }
    }
}
