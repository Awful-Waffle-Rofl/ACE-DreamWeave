using System.Collections.Generic;
using System.Text.RegularExpressions;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Managers;
using ACE.Server.Physics;
using ACE.Server.Physics.Common;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Player report 2026-12-21 (prod): a fighting mule swung at its own owner instead of the monsters around it ("You evaded Billdozer's
    /// Mule!") until the owner cast on a monster. A combat pet's visible targets are monsters only (ObjectMaint.AddVisibleTarget), but
    /// ObjectMaint.AddRetaliateTarget wrote into the same list with no such filter, and three things then lined up:
    ///   1. the owner is in a society, and a pet carries its owner's faction;
    ///   2. a Human monster woke on the mule and "alerted" the owner as one of its own kind (AlertFriendly matches CreatureType, and a
    ///      player is Human too), which recorded the mule as a retaliate target of the owner;
    ///   3. the owner cast a buff on the mule, which ran Player.OnAttackMonster and recorded the owner as a retaliate target of the mule.
    /// The owner was then on the mule's target list AND passed the pet's same-faction rule, and stood closer than any monster.
    ///
    /// The objects carry bare PhysicsObjs (no cell, no dats), so the retaliate and visible target lists are the real ones.
    /// </summary>
    [TestClass]
    public class CombatPetNeverTargetsPlayerTests
    {
        [ClassInitialize]
        public static void Init(TestContext _)
        {
            FightingMuleTestKit.EnsureReady();
            DefaultPropertyManager.LoadDefaultProperties();
        }

        [TestInitialize]
        public void Setup()
        {
            FightingMuleRegistry.ResetForTests();
            FightingMule.ResetSeams();
            DuelKit.UseFlatWorld();
            FightingMule.SightTest = (mule, target) => true;
        }

        [TestCleanup]
        public void Cleanup()
        {
            FightingMuleRegistry.ResetForTests();
            FightingMule.ResetSeams();
        }

        private static T WithPhysics<T>(T wo) where T : WorldObject
        {
            var physicsObj = new PhysicsObj
            {
                ID = wo.Guid.Full,
                Position = new ACE.Server.Physics.Common.Position(wo.Location),
            };

            physicsObj.WeenieObj = new WeenieObject(wo);

            var prop = typeof(WorldObject).GetProperty("PhysicsObj");
            Assert.IsNotNull(prop, "WorldObject.PhysicsObj was not found by reflection - has it been renamed?");
            prop.SetValue(wo, physicsObj);

            return wo;
        }

        private static Player SocietyOwner(FactionBits? faction = FactionBits.RadiantBlood)
        {
            var owner = FightingMuleTestKit.BarePlayer(9990, "Bill");
            owner.SetProperty(PropertyBool.Attackable, true);
            owner.SetProperty(PropertyInt.CreatureType, (int)CreatureType.Human);
            owner.Faction1Bits = faction;
            return WithPhysics(owner);
        }

        private static FightingMule MuleOf(Player owner) => WithPhysics(DuelKit.Mule(owner, "10.0.0.1"));

        private static CombatPet PlainPetOf(Player owner)
        {
            var pet = FightingMuleTestKit.PetOf(owner);
            pet.Faction1Bits = owner.Faction1Bits;
            pet.Location = new ACE.Entity.Position(0x00900001, 50f, 50f, 0f, 0f, 0f, 0f, 1f, 0);
            pet.Health.Current = pet.Health.MaxValue;
            return WithPhysics(pet);
        }

        private static CombatPet PetOfKind(string kind, Player owner) => kind == "mule" ? MuleOf(owner) : PlainPetOf(owner);

        /// <summary>The whole reported sequence, minus the landblock: the alert's record on the owner, then the owner's buff on the pet. The plain-pet
        /// rows are defensive: production refuses a hand-cast buff on a plain pet (Player.IsInvalidTarget).</summary>
        private static void AlertThenBuff(Player owner, CombatPet pet)
        {
            owner.AddRetaliateTarget(pet);
            owner.OnAttackMonster(pet);
        }

        // ---- the report ----------------------------------------------------------------------------------------------------

        [DataTestMethod]
        [DataRow("mule")]
        [DataRow("pet")]
        public void A_society_owner_who_buffs_the_pet_is_never_its_target(string kind)
        {
            var owner = SocietyOwner();
            var pet = PetOfKind(kind, owner);

            Assert.IsTrue(owner.SameFaction(pet), "fixture: the pet carries its owner's society");

            AlertThenBuff(owner, pet);

            Assert.IsFalse(pet.IsVisibleTarget(owner), "the owner is not on the pet's target list");
            Assert.IsFalse(pet.GetNearbyMonsters().Contains(owner), "the owner is not a candidate");
            Assert.IsFalse(pet.FindNextTarget(), "nothing to fight");
            Assert.IsNull(pet.AttackTarget);
        }

        [DataTestMethod]
        [DataRow("mule")]
        [DataRow("pet")]
        public void The_pet_picks_the_monster_beside_an_owner_who_buffed_it(string kind)
        {
            var owner = SocietyOwner();
            var pet = PetOfKind(kind, owner);
            var monster = WithPhysics(DuelKit.Monster());

            AlertThenBuff(owner, pet);
            pet.PhysicsObj.ObjMaint.AddVisibleTargets(new[] { monster.PhysicsObj });

            CollectionAssert.AreEqual(new List<Creature> { monster }, pet.GetNearbyMonsters());
            Assert.IsTrue(pet.FindNextTarget());
            Assert.AreSame(monster, pet.AttackTarget, "the monster, not the owner standing closer");
        }

        [TestMethod]
        public void A_target_that_was_the_owner_is_dropped_on_the_next_think()
        {
            var owner = SocietyOwner();
            var mule = MuleOf(owner);

            AlertThenBuff(owner, mule);
            mule.AttackTarget = owner;

            mule.HandleFindTarget();

            Assert.IsNull(mule.AttackTarget, "the owner is no valid target to hold, whatever wrote it");
        }

        // ---- the retaliate list ----------------------------------------------------------------------------------------------

        [TestMethod]
        public void A_pets_retaliate_list_takes_monsters_only()
        {
            var owner = SocietyOwner();
            var mule = MuleOf(owner);
            var otherMule = MuleOf(FightingMuleTestKit.BarePlayer(9991, "Bob"));
            var monster = WithPhysics(DuelKit.Monster());

            mule.AddRetaliateTarget(owner);
            mule.AddRetaliateTarget(otherMule);
            mule.AddRetaliateTarget(monster);

            Assert.IsFalse(mule.HasRetaliateTarget(owner), "a player");
            Assert.IsFalse(mule.HasRetaliateTarget(otherMule), "another pet: a duel target is held by the registry rule, never by this list");
            Assert.IsTrue(mule.HasRetaliateTarget(monster), "CONTROL: a monster is still recorded");
            Assert.IsTrue(mule.IsVisibleTarget(monster), "CONTROL: and is a target");
        }

        [TestMethod]
        public void A_faction_monster_still_retaliates_on_a_player_of_its_own_faction()
        {
            var player = SocietyOwner();
            var monster = DuelKit.Monster("Society Guard");
            monster.Faction1Bits = FactionBits.RadiantBlood;
            monster.IsAwake = true;
            monster.MonsterState = Creature.State.Awake;
            WithPhysics(monster);

            player.OnAttackMonster(monster);

            Assert.IsTrue(monster.HasRetaliateTarget(player), "the retail rule the retaliate list exists for");
            Assert.IsTrue(monster.IsVisibleTarget(player));
        }

        // ---- a cast on a pet is no attack --------------------------------------------------------------------------------------

        [DataTestMethod]
        [DataRow("mule")]
        [DataRow("pet")]
        public void A_buff_on_a_pet_keeps_the_owners_assist_target(string kind)
        {
            var owner = SocietyOwner();
            var pet = PetOfKind(kind, owner);
            var monster = DuelKit.Monster();
            monster.IsAwake = true;
            monster.MonsterState = Creature.State.Awake;
            WithPhysics(monster);

            owner.OnAttackMonster(monster);
            Assert.AreSame(monster, owner.LastAttackedMonster, "CONTROL: an attacked monster is recorded");

            owner.OnAttackMonster(pet);
            Assert.AreSame(monster, owner.LastAttackedMonster, "a buff between two attacks does not take the pets off the monster");
        }

        // ---- the alert ---------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void A_monster_never_alerts_a_player_as_one_of_its_own_kind()
        {
            var monster = DuelKit.Monster("Highwayman");

            Assert.IsFalse(Creature.CanBeAlerted(SocietyOwner()), "a player is Human, but no Human monster's friend");
            Assert.IsFalse(Creature.CanBeAlerted(null));
            Assert.IsTrue(Creature.CanBeAlerted(monster), "CONTROL: an idle attackable monster is alerted");

            monster.IsAwake = true;
            Assert.IsFalse(Creature.CanBeAlerted(monster), "already awake");

            monster.IsAwake = false;
            monster.Tolerance = Tolerance.NoAttack;
            Assert.IsFalse(Creature.CanBeAlerted(monster), "never attacks");
        }

        [TestMethod]
        public void Pin_AlertFriendly_asks_CanBeAlerted_before_it_touches_the_creature()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Monster_Awareness.cs"), "public void AlertFriendly()");

            var gate = Regex.Match(body, @"if \(!CanBeAlerted\(nearbyCreature\)\)\s*continue;");
            var write = body.IndexOf("nearbyCreature.AddRetaliateTarget(", System.StringComparison.Ordinal);

            Assert.IsTrue(gate.Success, "AlertFriendly skips what CanBeAlerted refuses");
            Assert.IsTrue(write > gate.Index, "before it records a retaliate target on the creature");
        }
    }
}
