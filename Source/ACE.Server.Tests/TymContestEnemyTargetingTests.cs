using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity;
using ACE.Server.Managers;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;
using ACE.Server.WorldObjects.Entity;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Test Your Might Defense: a contest enemy (Creature.TymContestEnemy) refuses every taunt and never targets, wakes for or retaliates against
    /// a combat pet, while every other creature behaves exactly as before. Fixtures are the ones TargetLevelGateTests drives the same paths with.
    /// </summary>
    [TestClass]
    public class TymContestEnemyTargetingTests
    {
        private static uint nextGuid = 0x7F6B0000;
        private static uint nextWcid = 996800;
        private static uint nextPlayerGuid = 0x50000A00;

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Guid>k__BackingField")]
        private static extern ref ObjectGuid GuidField(WorldObject wo);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Biota>k__BackingField")]
        private static extern ref ACE.Entity.Models.Biota BiotaField(WorldObject wo);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "BiotaDatabaseLock")]
        private static extern ref ReaderWriterLockSlim BiotaLockField(WorldObject wo);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "Vitals")]
        private static extern ref Dictionary<PropertyAttribute2nd, CreatureVital> VitalsField(Creature creature);

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            TestGameTables.EnsureInitialized();
            DefaultPropertyManager.LoadDefaultProperties();
            ThornsCloseRangeTests.EnsurePlayerTypeInitializable();
        }

        private static Player BarePlayer(int level)
        {
            var player = (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player));
            GuidField(player) = new ObjectGuid(nextPlayerGuid++);
            BiotaField(player) = new ACE.Entity.Models.Biota
            {
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Level" + level } },
                PropertiesInt = new Dictionary<PropertyInt, int> { { PropertyInt.Level, level } },
                PropertiesAttribute2nd = new Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd>
                {
                    [PropertyAttribute2nd.MaxHealth] = new PropertiesAttribute2nd { InitLevel = 1000, CurrentLevel = 1000 },
                },
            };
            BiotaLockField(player) = new ReaderWriterLockSlim();

            // a Health vital only, so Player.TakeDamage's IsDead check can run; nothing past the level gate is reachable
            VitalsField(player) = new Dictionary<PropertyAttribute2nd, CreatureVital>
            {
                [PropertyAttribute2nd.MaxHealth] = new CreatureVital(player, PropertyAttribute2nd.MaxHealth),
            };
            return player;
        }

        private static Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd> Vitals() =>
            new Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd> { [PropertyAttribute2nd.MaxHealth] = new PropertiesAttribute2nd { InitLevel = 1000 } };

        private static CombatPet Pet(Player owner)
        {
            var weenie = new Weenie
            {
                WeenieClassId = nextWcid++,
                WeenieType = WeenieType.CombatPet,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Test Pet" } },
                PropertiesBool = new Dictionary<PropertyBool, bool> { { PropertyBool.Attackable, true } },
                PropertiesInt = new Dictionary<PropertyInt, int>(),
                PropertiesAttribute2nd = Vitals(),
            };

            var pet = new CombatPet(weenie, new ObjectGuid(nextGuid++));
            pet.P_PetOwner = owner;
            return pet;
        }

        /// <summary>An idle monster (the state every wake path requires), optionally gated.</summary>
        private static Creature Monster(int minLevel = 0, bool contestEnemy = false)
        {
            var weenie = new Weenie
            {
                WeenieClassId = nextWcid++,
                WeenieType = WeenieType.Creature,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Drift Monster" } },
                PropertiesBool = new Dictionary<PropertyBool, bool> { { PropertyBool.Attackable, true } },
                PropertiesInt = new Dictionary<PropertyInt, int>(),
                PropertiesAttribute2nd = Vitals(),
            };

            var c = new Creature(weenie, new ObjectGuid(nextGuid++));
            c.Location = new Position(0x00010064, 50.0f, 50.0f, 0.0f, 0.0f, 0.0f, 0.0f, 1.0f, 0);
            c.MonsterState = Creature.State.Idle;
            c.MinPlayerTargetLevel = minLevel;
            c.TymContestEnemy = contestEnemy;
            return c;
        }

        private static Creature Awake(Creature c)
        {
            c.MonsterState = Creature.State.Awake;
            c.IsAwake = true;
            return c;
        }

        // ---------------- taunt immunity ----------------

        [TestMethod]
        public void ApplyTaunt_ContestEnemy_RefusesEveryTaunter_AndTakesNoHold()
        {
            var enemy = Awake(Monster(contestEnemy: true));
            var player = BarePlayer(300);
            var pet = Pet(BarePlayer(300));

            Assert.IsFalse(enemy.ApplyTaunt(player, 10.0), "a player taunt");
            Assert.IsFalse(enemy.ApplyTaunt(player, 10.0, extendOnly: true, onHit: true), "the on-hit taunt");
            Assert.IsFalse(enemy.ApplyTaunt(pet, 10.0), "a Tank pet pulse");
            Assert.IsNull(enemy.TauntTarget);
            Assert.AreEqual(0.0, enemy.TauntExpiry);
            Assert.IsNull(enemy.AttackTarget);
        }

        [TestMethod]
        public void ApplyTaunt_OrdinaryCreature_StillHolds_PositiveControl()
        {
            var monster = Awake(Monster());
            var taunter = BarePlayer(300);
            monster.AttackTarget = taunter; // already on it, so no new-enemy emote (no EmoteManager in this harness)

            Assert.IsTrue(monster.ApplyTaunt(taunter, 10.0));
            Assert.AreSame(taunter, monster.TauntTarget);
        }

        // ---------------- never attacks a summon ----------------

        [TestMethod]
        public void RefusesTarget_ContestEnemy_RefusesCombatPetsOnly()
        {
            var enemy = Monster(contestEnemy: true);

            Assert.IsTrue(enemy.RefusesTarget(Pet(BarePlayer(300))), "a high owner's pet too: it is the pet, not the level");
            Assert.IsTrue(enemy.RefusesTarget(Pet(null)));
            Assert.IsFalse(enemy.RefusesTarget(BarePlayer(1)), "players are still its targets");
            Assert.IsFalse(enemy.RefusesTarget(Monster()));
            Assert.IsFalse(enemy.RefusesTarget(null));
        }

        [TestMethod]
        public void RefusesTarget_OrdinaryCreature_NeverRefusesAPet_PositiveControl()
        {
            Assert.IsFalse(Monster().RefusesTarget(Pet(BarePlayer(300))));
            Assert.IsFalse(Monster().RefusesTarget(Pet(null)));
            Assert.IsFalse(Monster(Gate).RefusesTarget(Pet(BarePlayer(300))), "a gated creature still takes a pet at or above the level");
            Assert.IsTrue(Monster(Gate).RefusesTarget(Pet(BarePlayer(100))), "and refuses a low owner's, as before");
        }

        private const int Gate = 250;

        [TestMethod]
        public void TargetPick_GetAttackTargetsAndCheckTargets_PassEveryCandidateThroughRefusesTarget()
        {
            // GetAttackTargets and CheckTargets_Inner read the live physics world, so the filter is pinned by text: both call
            // RefusesTarget on every candidate before it can be added or picked, and RefusesTarget is what excludes the pet above.
            var awareness = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Monster_Awareness.cs");

            var targets = PooledLootSourceText.MethodBody(awareness, "public List<Creature> GetAttackTargets()");
            Assert.IsTrue(Regex.Match(targets, @"if \(RefusesTarget\(creature\)\) continue;").Index < targets.IndexOf("visibleTargets.Add(creature);", StringComparison.Ordinal));

            var scan = PooledLootSourceText.MethodBody(awareness, "public void CheckTargets_Inner()");
            Assert.IsTrue(Regex.Match(scan, @"if \(RefusesTarget\(creature\)\)\s*continue;").Index < scan.IndexOf("closestTarget = creature;", StringComparison.Ordinal));
        }

        [TestMethod]
        public void AttackTargetSetter_ContestEnemy_NeverTakesAPet_ButTakesAPlayer()
        {
            var enemy = Monster(contestEnemy: true);
            var pet = Pet(BarePlayer(300));
            var player = BarePlayer(1);
            enemy.NextFindTarget = 999999.0;

            enemy.AttackTarget = pet;
            Assert.IsNull(enemy.AttackTarget);
            Assert.AreEqual(0.0, enemy.NextFindTarget, "with no target, a refused write schedules the retarget");

            enemy.AttackTarget = player;
            Assert.AreSame(player, enemy.AttackTarget);

            enemy.NextFindTarget = 999999.0;
            enemy.AttackTarget = pet;
            Assert.AreSame(player, enemy.AttackTarget, "a pet cannot pull it off a player");
            Assert.AreEqual(999999.0, enemy.NextFindTarget, "and the retarget throttle is left alone");
        }

        [TestMethod]
        public void AttackTargetSetter_OrdinaryCreature_TakesAPet_PositiveControl()
        {
            var monster = Monster();
            var pet = Pet(BarePlayer(300));

            monster.AttackTarget = pet;

            Assert.AreSame(pet, monster.AttackTarget);
        }

        [TestMethod]
        public void APetHittingAContestEnemy_NeverMakesItTargetThePet_ThroughEveryRetaliationPath()
        {
            foreach (var hit in new Action<CombatPet, Creature>[]
            {
                (pet, enemy) => pet.PetOnAttackMonster(enemy),
                (pet, enemy) => pet.MonsterOnAttackMonster(enemy),
            })
            {
                var enemy = Monster(contestEnemy: true);
                var pet = Pet(BarePlayer(300));

                hit(pet, enemy);

                Assert.IsNull(enemy.AttackTarget, "the pet is not its target");
                Assert.AreEqual(Creature.State.Awake, enemy.MonsterState, "it still wakes: it was damaged");
                Assert.AreEqual(0.0, enemy.NextFindTarget, "and looks for a player on its next tick");
            }
        }

        [TestMethod]
        public void APetHittingAnOrdinaryCreature_StillTargetsIt_PositiveControl()
        {
            var monster = Monster();
            var pet = Pet(BarePlayer(300));

            try
            {
                pet.PetOnAttackMonster(monster);
            }
            catch (NullReferenceException)
            {
                // The wake that follows the target write reaches AlertFriendly, which needs a live physics object this harness has none of.
            }

            Assert.AreSame(pet, monster.AttackTarget, "the target write precedes the wake, so it is the control for the flagged creature's no-op");
        }

        [TestMethod]
        public void APetWalkingPastAContestEnemy_NeverWakesIt()
        {
            var enemy = Monster(contestEnemy: true);

            Assert.IsFalse(Pet(BarePlayer(300)).AlertMonster(enemy));
            Assert.AreEqual(Creature.State.Idle, enemy.MonsterState);
        }

        [TestMethod]
        public void LevelGateHelpers_AreOffForAnOrdinaryCreature_AndOnForAContestEnemy()
        {
            var ordinary = Monster();
            var enemy = Monster(contestEnemy: true);
            var other = Monster();

            Assert.IsFalse(ordinary.LevelGateWakesWithoutTarget());
            Assert.IsFalse(ordinary.LevelGateNeedsSnap(new List<Creature> { other }));
            Assert.IsTrue(enemy.LevelGateWakesWithoutTarget(), "a wake whose pet target was refused leaves no target");
            Assert.IsTrue(enemy.LevelGateNeedsSnap(new List<Creature> { other }));
        }

        [TestMethod]
        public void TheFlag_IsRuntimeOnly_AFieldNotABiotaProperty()
        {
            var field = typeof(Creature).GetField("TymContestEnemy", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

            Assert.IsNotNull(field);
            Assert.IsNull(typeof(Creature).GetProperty("TymContestEnemy", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public), "a property would be a candidate for the biota save path");
            Assert.IsFalse(Monster().TymContestEnemy, "off by default");
        }
    }
}
