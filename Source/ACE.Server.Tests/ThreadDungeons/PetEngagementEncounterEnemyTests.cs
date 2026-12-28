using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity;
using ACE.Server.Managers;
using ACE.Server.ThreadDungeons;
using ACE.Server.ThreadDungeons.Defs;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.ThreadDungeons
{
    /// <summary>
    /// Discord bug report 1577186849166860359 ("Summons in threads"): a never-initiates caster pet (every caster, and the Archer)
    /// fights only monsters already engaged with its owner's side (AttackTarget = owner or one of the owner's pets). A Thread
    /// encounter wakes its own enemies (Defense, Gambler's Cache) at the nearest roster member, and a Defense enemy turns on the
    /// pillar, so the casters stood by. An awake enemy of an encounter of the owner's own run now counts as fighting the owner's
    /// side for the pet's own target picks (PetEngagement.IsFightingOwnersSide).
    ///
    /// The consumer tests go through the real pet entry points (AcceptsPetTarget, HoldsCurrentTarget, CollectCasterEnemies),
    /// not only the predicate. Owners are uninitialized Players with a seeded biota (SummonAggro off) and guid.
    /// </summary>
    [TestClass]
    public class PetEngagementEncounterEnemyTests
    {
        private static uint nextGuid = 0x7F5D0000;
        private static uint nextWcid = 996100;

        private const uint OwnerGuid = 0x50000A01u;
        private const uint StrangerGuid = 0x50000A02u;

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            TestGameTables.EnsureInitialized();

            // VisualAwarenessRangeSq reads mob_awareness_range: seeded from the code default so the class passes alone and in any order
            DefaultPropertyManager.LoadDefaultProperties();
            PropertyManager.ModifyDouble("mob_awareness_range", DefaultPropertyManager.DefaultDoubleProperties["mob_awareness_range"].Item);
        }

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Biota>k__BackingField")]
        private static extern ref Biota BiotaField(WorldObject wo);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "BiotaDatabaseLock")]
        private static extern ref ReaderWriterLockSlim BiotaLockField(WorldObject wo);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Guid>k__BackingField")]
        private static extern ref ObjectGuid GuidField(WorldObject wo);

        private static Player Owner(uint guid)
        {
            var owner = (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player));

            BiotaField(owner) = new Biota { PropertiesBool = new Dictionary<PropertyBool, bool> { [PropertyBool.SummonAggro] = false } };
            BiotaLockField(owner) = new ReaderWriterLockSlim();
            GuidField(owner) = new ObjectGuid(guid);
            return owner;
        }

        private static Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd> Vitals() =>
            new Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd> { [PropertyAttribute2nd.MaxHealth] = new PropertiesAttribute2nd { InitLevel = 100 } };

        private static Position At(float x) => new Position(0x00010064, x, 50.0f, 0.0f, 0.0f, 0.0f, 0.0f, 1.0f, 0);

        private static readonly Landblock SpawnedLandblock = (Landblock)RuntimeHelpers.GetUninitializedObject(typeof(Landblock));

        /// <summary>A never-initiates caster (the stored flag), the way every caster and the Archer is built.</summary>
        private static CombatPet Caster(Player owner)
        {
            var weenie = new Weenie
            {
                WeenieClassId = nextWcid++,
                WeenieType = WeenieType.CombatPet,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Test Caster" } },
                PropertiesBool = new Dictionary<PropertyBool, bool> { [PropertyBool.SummonNeverInitiates] = true },
                PropertiesFloat = new Dictionary<PropertyFloat, double>(),
                PropertiesAttribute2nd = Vitals(),
            };

            var pet = new CombatPet(weenie, new ObjectGuid(nextGuid++));
            pet.P_PetOwner = owner;
            pet.Location = At(50.0f);
            pet.CurrentLandblock = SpawnedLandblock;
            pet.VisualAwarenessRange = 20.0;   // before the first read: VisualAwarenessRangeSq caches
            return pet;
        }

        private static ThreadDungeonRun Run(params uint[] guids)
        {
            var spec = new DungeonGemSpec("filos_doom", 100, 6, "any", 1, new (string, double)[0], 0, 0);
            var dungeon = new DungeonEntryDef { Id = "filos_doom", Name = "Filos's Doom", Landblock = 0x0150, ExitPortalWcid = 1003601 };
            var seats = new List<RosterSeat>();

            foreach (var g in guids)
                seats.Add(new RosterSeat(g, "Member" + g, 7, 0));

            var group = guids.Length == 1 ? GroupScaling.Solo : GroupScaling.Compute(guids.Length, GroupScaling.DefaultEffortPerMember, GroupScaling.DefaultCountShare, GroupScaling.DefaultGroupMaxMonsters,
                GroupScaling.DefaultDamageRatingPerMember, GroupScaling.DefaultDamageRatingCap, GroupScaling.DefaultRewardBonusPerMember,
                GroupScaling.DefaultRewardBonusCap, 2.7);
            return new ThreadDungeonRun(0x80001234u, seats, 0x80000099u, spec, dungeon, DateTime.UtcNow, TimeSpan.FromMinutes(180), group);
        }

        private static Creature Monster(WorldObject attackTarget, Creature.State state, ThreadDungeonRun run, bool inEncounter)
        {
            var weenie = new Weenie
            {
                WeenieClassId = nextWcid++,
                WeenieType = WeenieType.Creature,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Test Enemy" } },
                PropertiesBool = new Dictionary<PropertyBool, bool> { { PropertyBool.Attackable, true } },
                PropertiesAttribute2nd = Vitals(),
            };

            var monster = new Creature(weenie, new ObjectGuid(nextGuid++));
            monster.Location = At(55.0f);
            monster.CurrentLandblock = SpawnedLandblock;
            monster.AttackTarget = attackTarget;
            monster.MonsterState = state;
            monster.IsAwake = state == Creature.State.Awake;
            monster.P_DungeonRun = run;

            if (inEncounter)
                monster.P_ThreadEncounter = new ThreadEncounterInstance(1, run ?? Run(StrangerGuid), default, null);

            return monster;
        }

        // ---- the predicate -------------------------------------------------------------------------------

        [TestMethod]
        public void AwakeEncounterEnemy_OfARunTheOwnerIsRosteredOn_Counts()
        {
            var run = Run(OwnerGuid);
            var seeker = Monster(null, Creature.State.Awake, run, inEncounter: true);   // no target at all, as on its way to the pillar

            Assert.IsTrue(PetEngagement.IsEncounterEnemyOf(seeker, OwnerGuid));
        }

        [TestMethod]
        public void IdleEncounterEnemy_DoesNotCount()
        {
            var run = Run(OwnerGuid);

            Assert.IsFalse(PetEngagement.IsEncounterEnemyOf(Monster(null, Creature.State.Idle, run, true), OwnerGuid), "a guardian waiting to be pulled is not started on");
            Assert.IsFalse(PetEngagement.IsEncounterEnemyOf(Monster(null, Creature.State.Return, run, true), OwnerGuid), "one walking home is not engaged");
        }

        [TestMethod]
        public void OrdinaryRunCreature_DoesNotCount_ItKeepsTheAttackTargetRule()
        {
            var run = Run(OwnerGuid);

            Assert.IsFalse(PetEngagement.IsEncounterEnemyOf(Monster(null, Creature.State.Awake, run, inEncounter: false), OwnerGuid));
        }

        [TestMethod]
        public void EncounterEnemy_OfSomeoneElsesRun_DoesNotCount()
        {
            var run = Run(StrangerGuid);

            Assert.IsFalse(PetEngagement.IsEncounterEnemyOf(Monster(null, Creature.State.Awake, run, true), OwnerGuid), "another thread's event is not this owner's fight");
            Assert.IsFalse(PetEngagement.IsEncounterEnemyOf(Monster(null, Creature.State.Awake, null, true), OwnerGuid), "an enemy carrying no run");
        }

        [TestMethod]
        public void GroupRun_EveryRosterMemberIsOnTheSameSide()
        {
            var run = Run(OwnerGuid, StrangerGuid);
            var enemy = Monster(Owner(StrangerGuid), Creature.State.Awake, run, true);   // fighting the other member

            Assert.IsTrue(PetEngagement.IsEncounterEnemyOf(enemy, OwnerGuid));
            Assert.IsTrue(PetEngagement.IsEncounterEnemyOf(enemy, StrangerGuid));
        }

        // ---- the consumers: what the pet's own target picks receive ---------------------------------------

        [TestMethod]
        public void NeverInitiatesCaster_AcceptsAnEncounterEnemyThatFightsSomeoneElse()
        {
            var owner = Owner(OwnerGuid);
            var stranger = Owner(StrangerGuid);
            var run = Run(OwnerGuid, StrangerGuid);
            var caster = Caster(owner);

            Assert.IsTrue(caster.NeverInitiates, "precondition: the by-design hold is in force (SummonAggro off)");

            // a Defense wave enemy woken at the OTHER member, and a seeker aimed at the pillar (no member, no pet)
            var atOtherMember = Monster(stranger, Creature.State.Awake, run, true);
            var seeker = Monster(null, Creature.State.Awake, run, true);

            Assert.IsTrue(caster.AcceptsPetTarget(atOtherMember, caster.NeverInitiates), "enemy fighting another roster member");
            Assert.IsTrue(caster.AcceptsPetTarget(seeker, caster.NeverInitiates), "seeker turned on the pillar");
        }

        [TestMethod]
        public void NeverInitiatesCaster_StillRefusesWhatItAlwaysRefused()
        {
            var owner = Owner(OwnerGuid);
            var stranger = Owner(StrangerGuid);
            var caster = Caster(owner);

            var ordinaryAtStranger = Monster(stranger, Creature.State.Awake, Run(OwnerGuid), inEncounter: false);
            var otherRunsEnemy = Monster(null, Creature.State.Awake, Run(StrangerGuid), true);
            var idleGuardian = Monster(null, Creature.State.Idle, Run(OwnerGuid), true);

            Assert.IsFalse(caster.AcceptsPetTarget(ordinaryAtStranger, caster.NeverInitiates), "an ordinary monster fighting someone else");
            Assert.IsFalse(caster.AcceptsPetTarget(otherRunsEnemy, caster.NeverInitiates), "another thread's event enemy");
            Assert.IsFalse(caster.AcceptsPetTarget(idleGuardian, caster.NeverInitiates), "an idle encounter creature is never started on");
        }

        [TestMethod]
        public void HoldsCurrentTarget_KeepsAnEncounterEnemyThatTurnedOnThePillar()
        {
            var owner = Owner(OwnerGuid);
            var run = Run(OwnerGuid);
            var seeker = Monster(null, Creature.State.Awake, run, true);
            var ordinary = Monster(null, Creature.State.Awake, run, false);

            Assert.IsTrue(PetEngagement.HoldsCurrentTarget(true, seeker, owner), "the caster keeps casting at the seeker");
            Assert.IsFalse(PetEngagement.HoldsCurrentTarget(true, ordinary, owner), "positive control: an ordinary monster not on the owner's side is let go");
        }

        [TestMethod]
        public void CollectCasterEnemies_ListsTheEncounterEnemyAMemberIsFighting()
        {
            var owner = Owner(OwnerGuid);
            var stranger = Owner(StrangerGuid);
            var run = Run(OwnerGuid, StrangerGuid);
            var caster = Caster(owner);

            var event1 = Monster(stranger, Creature.State.Awake, run, true);
            var seeker = Monster(null, Creature.State.Awake, run, true);
            var ordinary = Monster(stranger, Creature.State.Awake, run, false);

            var distances = new Dictionary<Creature, float> { [event1] = 5f, [seeker] = 8f, [ordinary] = 3f };
            var enemies = new List<Creature>();

            caster.CollectCasterEnemies(new[] { event1, seeker, ordinary }, wo => distances[(Creature)wo], enemies, new List<float>());

            CollectionAssert.AreEqual(new[] { event1, seeker }, enemies, "event enemies listed nearest first; the ordinary monster fighting the stranger stays out");
        }

        [TestMethod]
        public void MayLooseAt_AllowsAShotAtAPillarAimedSeeker_ButNotAtAnOrdinaryMonsterFightingAStranger()
        {
            var owner = Owner(OwnerGuid);
            var stranger = Owner(StrangerGuid);
            var run = Run(OwnerGuid);
            var caster = Caster(owner);

            var seeker = Monster(null, Creature.State.Awake, run, true);
            var ordinaryAtStranger = Monster(stranger, Creature.State.Awake, run, false);

            Assert.IsTrue(caster.MayLooseAt(seeker), "a seeker on the pillar is an encounter enemy of the owner's run");
            Assert.IsFalse(caster.MayLooseAt(ordinaryAtStranger), "positive control: an unengaged ordinary monster still holds the pet's fire");
        }

        [TestMethod]
        public void TankTauntPulse_KeepsThePlainAttackTargetRule()
        {
            // the encounter rule is the pet's own target picks only: a taunt pulse still needs a monster on the owner's side by AttackTarget
            var owner = Owner(OwnerGuid);
            var seeker = Monster(null, Creature.State.Awake, Run(OwnerGuid), true);

            Assert.IsFalse(PetEngagement.IsEngagedWithOwner(seeker, owner));
            Assert.IsFalse(PetEngagement.IsTauntPulseCandidate(seeker, owner, 5.0, CombatPet.TauntPulseRadius));
        }
    }
}
