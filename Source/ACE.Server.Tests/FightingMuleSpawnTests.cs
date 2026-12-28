using System;
using System.Collections.Generic;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Database.Models.Shard;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Managers;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Fighting Mules: how a combat summon is planned (the look, the form the progress is keyed by, the level) and how a spawned mule is
    /// stamped. The world database is replaced by delegates and the level store by its seams.
    /// </summary>
    [TestClass]
    public class FightingMuleSpawnTests
    {
        private const uint Account = 9601;
        // not the Bokrok Lugian (35132), which shares the default form's progress: see MuleDefaultFormKeyTests
        private const uint Donor = 35133;

        private Func<uint, (bool, List<AccountMuleLevel>)> oldLoad;
        private Func<AccountMuleLevel, bool> oldSave;
        private List<AccountMuleLevel> stored;
        private MuleLinearCurve curve;

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            FightingMuleTestKit.EnsureReady();
            DefaultPropertyManager.LoadDefaultProperties();
        }

        [TestInitialize]
        public void Setup()
        {
            stored = new List<AccountMuleLevel>();

            oldLoad = MuleLevelStore.LoadSource;
            oldSave = MuleLevelStore.SaveSource;
            curve = new MuleLinearCurve();

            MuleLevelStore.LoadSource = id => (true, stored.Where(r => r.AccountId == id).ToList());
            MuleLevelStore.SaveSource = _ => true;
            MuleLevelStore.ResetForTests();
        }

        [TestCleanup]
        public void Cleanup()
        {
            MuleLevelStore.LoadSource = oldLoad;
            MuleLevelStore.SaveSource = oldSave;
            curve.Dispose();
            MuleLevelStore.ResetForTests();
            FightingMule.ResetSeams();
        }

        private static Weenie DonorWeenie() => new Weenie
        {
            WeenieClassId = Donor,
            WeenieType = WeenieType.Creature,
            PropertiesDID = new Dictionary<PropertyDataId, uint> { [PropertyDataId.Setup] = 0x02000999 },
            PropertiesBodyPart = new Dictionary<CombatBodyPart, PropertiesBodyPart> { [CombatBodyPart.Head] = FightingMuleTestKit.Part(80, 200) },
        };

        private static Func<uint, Weenie> World(bool donorPresent, bool basePresent = true) => wcid =>
        {
            if (wcid == FightingMule.CombatMuleWcid)
                return basePresent ? FightingMuleTestKit.MuleBase() : null;

            return wcid == Donor && donorPresent ? DonorWeenie() : null;
        };

        private static FightingMule.SummonPlan Plan(Func<uint, Weenie> world, MuleFormLook? form, Func<uint, uint, int> levelOf, bool formEnabled = true) =>
            FightingMule.Plan(Account, form, formEnabled, world, _ => 1.0f, _ => MuleArchetype.Melee, levelOf);

        [TestMethod]
        public void Missing_combat_weenie_refuses_cleanly()
        {
            Assert.IsNull(Plan(World(true, basePresent: false), null, (a, f) => 5), "no base weenie, no plan");

            var owner = FightingMuleTestKit.BarePlayer(Account);
            Assert.IsNull(FightingMule.Spawn(owner, null, MuleArchetype.Melee, 1003150, 1), "Spawn given no weenie returns null, never throws");
        }

        [TestMethod]
        public void Missing_donor_falls_back_to_default_form_level()
        {
            var asked = new List<(uint Account, uint Form)>();

            var plan = Plan(World(donorPresent: false), new MuleFormLook(Donor, "Bokrok Lugian"), (a, f) =>
            {
                asked.Add((a, f));
                return f == FightingMule.DefaultFormWcid ? 7 : 99;
            });

            Assert.IsNotNull(plan);
            Assert.AreEqual(1003150u, plan.FormWcid, "the default look is stored under the vault vendor's wcid");
            Assert.AreEqual(7, plan.Level, "the level is the default form's, not the vanished donor's");
            CollectionAssert.AreEqual(new[] { (Account, 1003150u) }, asked, "the donor's progress is never read");
        }

        [TestMethod]
        public void A_disabled_form_setting_wears_the_default_look_too()
        {
            var plan = Plan(World(donorPresent: true), new MuleFormLook(Donor, "x"), (a, f) => f == 1003150u ? 4 : 50, formEnabled: false);

            Assert.AreEqual(1003150u, plan.FormWcid);
            Assert.AreEqual(4, plan.Level);
        }

        [TestMethod]
        public void Level_comes_from_store_for_form()
        {
            stored.Add(new AccountMuleLevel { AccountId = Account, FormWcid = Donor, Level = 12, TotalXp = 1000 });
            stored.Add(new AccountMuleLevel { AccountId = Account, FormWcid = 1003150, Level = 23, TotalXp = 2200 });

            var plan = Plan(World(donorPresent: true), new MuleFormLook(Donor, "Bokrok Lugian"), (a, f) => MuleLevelStore.Get(a, f).Level);

            Assert.AreEqual(Donor, plan.FormWcid);
            Assert.AreEqual(12, plan.Level, "the earned form's own row");

            var asDefault = Plan(World(donorPresent: true), null, (a, f) => MuleLevelStore.Get(a, f).Level);
            Assert.AreEqual(1003150u, asDefault.FormWcid);
            Assert.AreEqual(23, asDefault.Level, "no earned look reads the default form's own stored row (above the floor, so it cannot be mistaken for the floor)");
        }

        [TestMethod]
        public void A_form_with_no_row_starts_at_the_floor_level_ten()
        {
            var plan = Plan(World(donorPresent: true), new MuleFormLook(Donor, "x"), (a, f) => MuleLevelStore.Get(a, f).Level);

            Assert.AreEqual(10, plan.Level);
        }

        [TestMethod]
        public void A_spawned_mule_for_a_new_form_is_stamped_from_the_level_ten_curve_row()
        {
            // Plan -> store (no rows) -> InitAsCombatMule -> ApplyLevel: the applied stats are the level-10 row's, not level 1's.
            var plan = Plan(World(donorPresent: true), new MuleFormLook(Donor, "x"), (a, f) => MuleLevelStore.Get(a, f).Level);

            var owner = FightingMuleTestKit.BarePlayer(Account, "Danie");
            var shaped = FightingMuleWeenie.Shape(FightingMuleTestKit.MuleBase(), null, MuleArchetype.Melee, null, null, Array.Empty<int>());

            FightingMule.EnterWorldSeam = _ => false;

            var mule = new ACE.Server.WorldObjects.FightingMule(shaped, new ACE.Entity.ObjectGuid(0x7E300030));
            mule.InitAsCombatMule(owner, MuleArchetype.Melee, plan.FormWcid, plan.Level);

            var row10 = MuleLevelCurve.Row(MuleArchetype.Melee, 10);
            var row1 = MuleLevelCurve.Row(MuleArchetype.Melee, 1);

            Assert.AreNotEqual(row1.Strength, row10.Strength, "the control: levels 1 and 10 differ on this curve");
            Assert.AreEqual(10, mule.MuleLevel);
            Assert.AreEqual(10, mule.Level);
            Assert.AreEqual((uint)row10.Strength, mule.Strength.StartingValue);
            Assert.AreEqual((uint)row10.MaxHealth, mule.Health.MaxValue);
            Assert.AreEqual((int)Math.Min(row10.KillXp, int.MaxValue), mule.XpOverride);
        }

        [TestMethod]
        public void The_plan_weenie_is_shaped_with_the_donors_body_and_never_touches_the_cached_base()
        {
            var cachedBase = FightingMuleTestKit.MuleBase();
            var partsBefore = cachedBase.PropertiesBodyPart;

            var plan = FightingMule.Plan(Account, new MuleFormLook(Donor, "x"), true,
                w => w == FightingMule.CombatMuleWcid ? cachedBase : DonorWeenie(), _ => 1.0f, _ => MuleArchetype.Melee, (a, f) => 1);

            Assert.AreSame(partsBefore, cachedBase.PropertiesBodyPart);
            Assert.AreEqual(450, cachedBase.PropertiesBodyPart[CombatBodyPart.Head].BaseArmor);
            Assert.AreEqual(200, plan.Shaped.PropertiesBodyPart[CombatBodyPart.Head].BaseArmor, "the donor's armour");
            Assert.IsTrue(plan.Shaped.PropertiesBool[PropertyBool.FightingMule]);
        }

        [TestMethod]
        public void The_factory_builds_a_FightingMule_from_the_shaped_weenie_and_a_plain_CombatPet_from_the_base_without_the_bool()
        {
            var shaped = FightingMuleWeenie.Shape(FightingMuleTestKit.MuleBase(), null, MuleArchetype.Melee, null, null, Array.Empty<int>());
            var built = ACE.Server.Factories.WorldObjectFactory.CreateWorldObject(shaped, new ACE.Entity.ObjectGuid(0x7E300010));

            Assert.IsInstanceOfType(built, typeof(FightingMule));

            var plain = FightingMuleTestKit.MuleBase();
            plain.PropertiesBool.Remove(PropertyBool.FightingMule);
            var other = ACE.Server.Factories.WorldObjectFactory.CreateWorldObject(plain, new ACE.Entity.ObjectGuid(0x7E300011));

            Assert.IsNotInstanceOfType(other, typeof(FightingMule));
        }

        [TestMethod]
        public void A_form_that_cannot_fight_has_no_archetype_and_CanFight_false()
        {
            var plan = FightingMule.Plan(Account, null, true, World(true), _ => 1.0f, _ => null, (a, f) => 1);
            Assert.IsNull(plan.Archetype);

            var owner = FightingMuleTestKit.BarePlayer(Account);
            var mule = FightingMuleTestKit.MuleOf(owner, null);
            Assert.IsFalse(mule.CanFight);
        }

        // ---- stamping --------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void Spawn_stamps_the_mule_before_it_enters_the_world_and_a_failed_placement_leaves_nothing()
        {
            var owner = FightingMuleTestKit.BarePlayer(Account, "Danie");
            var shaped = FightingMuleWeenie.Shape(FightingMuleTestKit.MuleBase(), null, MuleArchetype.Missile, null, null, Array.Empty<int>());

            FightingMule built = null;
            FightingMule.EnterWorldSeam = m => { built = m; return false; };

            var mule = new ACE.Server.WorldObjects.FightingMule(shaped, new ACE.Entity.ObjectGuid(0x7E300001));

            var placed = mule.InitAsCombatMule(owner, MuleArchetype.Missile, Donor, 14);

            Assert.IsFalse(placed, "both placement attempts failed");
            Assert.AreSame(mule, built);
            Assert.AreEqual(MuleArchetype.Missile, mule.Archetype);
            Assert.IsTrue(mule.CanFight);
            Assert.AreEqual(Account, mule.OwnerAccountId);
            Assert.AreEqual(Donor, mule.FormWcid);
            Assert.AreEqual(14, mule.MuleLevel);
            Assert.AreEqual(14, mule.Level);
            Assert.AreEqual("Danie's Mule", mule.Name);
            Assert.AreSame(owner, mule.P_PetOwner);
            Assert.IsNull(mule.OwnerIpKey, "no session, no address");
            Assert.IsTrue(mule.NoCorpse);
            Assert.AreEqual(-1.0, mule.TimeToRot);
            Assert.IsNull(mule.Lifespan);
            Assert.IsNull(owner.CurrentActivePet);
            Assert.IsNull(owner.SecondaryActivePet);
            Assert.IsNull(owner.CombatMule, "Spawn never assigns the owner's slot; the caller does");
        }

        [TestMethod]
        public void OwnerIpKey_comes_from_the_owners_household_key()
        {
            var owner = FightingMuleTestKit.BarePlayer(Account, "Danie");
            var shaped = FightingMuleWeenie.Shape(FightingMuleTestKit.MuleBase(), null, MuleArchetype.Melee, null, null, Array.Empty<int>());

            Player seen = null;
            FightingMule.EnterWorldSeam = _ => false;
            FightingMule.HouseholdKeyOf = p => { seen = p; return "cluster:test-house"; };

            var mule = new FightingMule(shaped, new ACE.Entity.ObjectGuid(0x7E300020));
            mule.InitAsCombatMule(owner, MuleArchetype.Melee, 1003150, 1);

            Assert.AreSame(owner, seen, "the key is asked of the mule's owner");
            Assert.AreEqual("cluster:test-house", mule.OwnerIpKey, "stamped from the household key, not from a raw address");

            // a null household key stays null: it means no duel (Task 8 treats a null key as not hostile)
            FightingMule.HouseholdKeyOf = p => null;
            var other = new FightingMule(shaped, new ACE.Entity.ObjectGuid(0x7E300021));
            other.InitAsCombatMule(owner, MuleArchetype.Melee, 1003150, 1);

            Assert.IsNull(other.OwnerIpKey);
        }

        [TestMethod]
        public void ApplyLevel_restamps_from_the_curve_and_keeps_the_health_fraction()
        {
            var owner = FightingMuleTestKit.BarePlayer(Account);
            var mule = FightingMuleTestKit.MuleOf(owner, MuleArchetype.Melee);

            mule.ApplyLevel(1);
            var row1 = MuleLevelCurve.Row(MuleArchetype.Melee, 1);

            Assert.AreEqual(1, mule.Level);
            Assert.AreEqual((uint)row1.MaxHealth, mule.Health.MaxValue, "max health lands on the row");
            Assert.AreEqual(mule.Health.MaxValue, mule.Health.Current, "a fresh mule is at full health");
            Assert.AreEqual((uint)row1.Strength, mule.Strength.StartingValue);
            Assert.AreEqual((uint)row1.Attack, mule.GetCreatureSkill(Skill.LightWeapons, false).Base, "the EFFECTIVE attack (formula + init) is the curve's Attack, not the raw InitLevel");
            Assert.AreEqual((uint)row1.MeleeDefense, mule.GetCreatureSkill(Skill.MeleeDefense, false).Base);
            Assert.AreEqual((int)Math.Min(row1.KillXp, int.MaxValue), mule.XpOverride);

            // half health, then a level-up: the same fraction of the larger maximum
            mule.Health.Current = mule.Health.MaxValue / 2;
            var fraction = mule.Health.Current / (double)mule.Health.MaxValue;

            mule.ApplyLevel(60);

            Assert.AreEqual(60, mule.Level);
            Assert.AreEqual(fraction, mule.Health.Current / (double)mule.Health.MaxValue, 0.01);
            Assert.AreEqual((int)Math.Min(MuleLevelCurve.Row(MuleArchetype.Melee, 60).KillXp, int.MaxValue), mule.XpOverride);
        }

        [TestMethod]
        public void KeptHealth_never_returns_zero_for_a_living_fraction()
        {
            Assert.AreEqual(1u, FightingMule.KeptHealth(1, 1000, 10));
            Assert.AreEqual(50u, FightingMule.KeptHealth(500, 1000, 100));
            Assert.AreEqual(100u, FightingMule.KeptHealth(5, 0, 100), "an unknown old maximum reads as full");
            Assert.AreEqual(0u, FightingMule.KeptHealth(0, 1000, 100));
        }
    }
}
