using System;
using System.Collections.Generic;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Server.Entity;
using ACE.Server.Managers;
using ACE.Server.Physics;
using ACE.Server.Physics.Common;
using ACE.Server.WorldEvents;
using ACE.Server.WorldEvents.Battle;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Battle World Event tuning: the opening preference on live (never-evented) creatures with a dat-free PhysicsObj each, so
    /// the visible-target tables are real, the way WorldEventBattleDuelHookTests drives the duel. The decisions are asserted on
    /// what the creature ends up targeting, through the real FindNextTarget, the real hooks and the real march entry point.
    /// </summary>
    [TestClass]
    public class WorldEventBattleArmyFirstCreatureTests
    {
        private const uint CellId = 0x00010064;
        private const uint Instance = 0x0001_0064;
        private const double Window = 10.0;

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            TestGameTables.EnsureInitialized();

            // VisualAwarenessRangeSq multiplies by mob_awareness_range: seeded from the code default so the class passes alone and in any order.
            DefaultPropertyManager.LoadDefaultProperties();
            PropertyManager.ModifyDouble("mob_awareness_range", DefaultPropertyManager.DefaultDoubleProperties["mob_awareness_range"].Item);
        }

        [ClassCleanup]
        public static void Cleanup() => PropertyManager.ModifyDouble("mob_awareness_range", DefaultPropertyManager.DefaultDoubleProperties["mob_awareness_range"].Item);

        private static T WithPhysics<T>(T wo) where T : WorldObject
        {
            var physicsObj = new PhysicsObj
            {
                ID = wo.Guid.Full,
                Position = new ACE.Server.Physics.Common.Position(wo.Location),
                KnownInstance = Instance,
            };

            physicsObj.WeenieObj = new WeenieObject(wo);

            var prop = typeof(WorldObject).GetProperty("PhysicsObj");
            Assert.IsNotNull(prop, "WorldObject.PhysicsObj was not found by reflection - has it been renamed?");
            prop.SetValue(wo, physicsObj);
            return wo;
        }

        /// <summary>A wave creature of <paramref name="side"/> with a physics body, awareness 65 and its window <paramref name="age"/> seconds old (null = never stamped).</summary>
        private static Creature Army(BattleSide side, float x, double? age = 0.0, string name = "Army")
        {
            var creature = HoldFixtures.MakeCreature(name);
            creature.IsMonster = true;
            creature.Faction1Bits = (FactionBits)BattleSides.FactionBitsFor(side);
            creature.VisualAwarenessRange = 65.0;   // before the first read: VisualAwarenessRangeSq caches
            creature.Location = new ACE.Entity.Position(CellId, x, 50.0f, 0.0f, 0.0f, 0.0f, 0.0f, 1.0f, Instance);

            if (age.HasValue)
                creature.StampBattleArmyFirst(Timers.RunningTime - age.Value, Window);

            return WithPhysics(creature);
        }

        /// <summary>
        /// The stand-in for a player: a creature of no army. ObjectMaint admits it to a faction mob's visible-target list exactly as it
        /// admits a player (any monster of another faction), and the army-first picks treat a player and a creature of no side alike
        /// (neither is ever an army pick), so the decisions under test see the same thing. A bare Player cannot be given a physics body here.
        /// </summary>
        private static Creature Human(float x)
        {
            var creature = HoldFixtures.MakeCreature("Army Test Human");
            creature.IsMonster = true;
            creature.Location = new ACE.Entity.Position(CellId, x, 50.0f, 0.0f, 0.0f, 0.0f, 0.0f, 1.0f, Instance);

            return WithPhysics(creature);
        }

        private static void See(Creature viewer, params WorldObject[] others)
        {
            var list = new List<PhysicsObj>();

            foreach (var o in others)
                list.Add(o.PhysicsObj);

            viewer.PhysicsObj.ObjMaint.AddVisibleTargets(list);
        }

        // ---- FindNextTarget -----------------------------------------------------------------------------------------------

        [TestMethod]
        public void FindNextTarget_InTheWindow_TakesTheOtherArmy_EvenWithANearerPlayer_AndPullsTheRetargetToTheWindowsEnd()
        {
            var mine = Army(BattleSide.A, 50f, age: 2.0);
            var enemy = Army(BattleSide.B, 70f);
            var player = Human(52f);
            See(mine, enemy, player);
            Assert.IsTrue(mine.IsVisibleTarget(enemy) && mine.IsVisibleTarget(player), "fixture: both are on the visible-target list");

            mine.AttackTarget = player;

            Assert.IsTrue(mine.FindNextTarget());
            Assert.AreSame(enemy, mine.AttackTarget, "the other army, not the player standing right beside it");

            mine.NextFindTarget = Timers.RunningTime + 1.0e6;
            Assert.IsTrue(WorldEventHooks.TrySelectBattleArmyFirstTarget(mine));
            Assert.IsTrue(mine.NextFindTarget <= Timers.RunningTime + Window - 2.0 + 0.01, "the next retarget is pulled up to the window's end (spawned 2 s ago, 10 s window)");
            Assert.IsTrue(mine.NextFindTarget > Timers.RunningTime + 5.0, "and not earlier than that");
        }

        [TestMethod]
        public void TheHook_InTheWindow_WithOnlyAPlayerInRange_FallsThrough_ToOrdinaryTargeting()
        {
            var mine = Army(BattleSide.A, 50f, age: 2.0);
            var player = Human(52f);
            See(mine, player);
            Assert.IsTrue(mine.IsVisibleTarget(player));

            Assert.IsFalse(WorldEventHooks.TrySelectBattleArmyFirstTarget(mine), "no enemy-army candidate: the hook declines");
            Assert.IsNull(mine.AttackTarget, "and writes nothing");
        }

        [TestMethod]
        public void TheHook_AfterTheWindow_DeclinesEvenWithTheOtherArmyInRange()
        {
            var mine = Army(BattleSide.A, 50f, age: Window + 1);
            var enemy = Army(BattleSide.B, 70f);
            See(mine, enemy);

            Assert.IsFalse(WorldEventHooks.TrySelectBattleArmyFirstTarget(mine));
            Assert.IsNull(mine.AttackTarget);
        }

        [TestMethod]
        public void TheHook_NeverTouchesACreatureWithNoWindow_OrAWarlordInTheDuel()
        {
            var plain = Army(BattleSide.A, 50f, age: null);
            var enemy = Army(BattleSide.B, 70f);
            See(plain, enemy);
            Assert.IsFalse(WorldEventHooks.TrySelectBattleArmyFirstTarget(plain), "never stamped");

            var warlord = Army(BattleSide.A, 50f, age: 1.0);
            var rival = Army(BattleSide.B, 60f, age: null);
            Assert.IsTrue(WorldEventBattleDuel.Begin(warlord, rival, TimeSpan.FromSeconds(30)));
            Assert.IsFalse(WorldEventHooks.TrySelectBattleArmyFirstTarget(warlord), "a duelling creature is the duel's");
            Assert.AreSame(rival, warlord.AttackTarget, "and stays on its rival");
        }

        // ---- the alert / attacked lock --------------------------------------------------------------------------------------

        [TestMethod]
        public void TheLock_HoldsALiveEnemyArmyTarget_AgainstAPlayer_AndReleasesInAnyOtherCase()
        {
            var player = Human(52f);

            Creature Fresh(out Creature enemy)
            {
                var mine = Army(BattleSide.A, 50f, age: 1.0);
                enemy = Army(BattleSide.B, 70f);
                See(mine, enemy, player);
                mine.AttackTarget = enemy;
                mine.WakeUp(alertNearby: false);
                return mine;
            }

            var held = Fresh(out var e1);
            Assert.IsTrue(WorldEventHooks.KeepsBattleArmyFirstLock(held, player), "positive control: a live, near, attackable enemy-army target is held");
            Assert.AreSame(e1, held.AttackTarget);

            var dead = Fresh(out var e2);
            e2.Health.Current = 0;
            Assert.IsTrue(e2.IsDead, "fixture: dead");
            Assert.IsFalse(WorldEventHooks.KeepsBattleArmyFirstLock(dead, player), "a dead target is released");

            var far = Fresh(out var e3);
            e3.Location = new ACE.Entity.Position(CellId, 50f + 150f, 50.0f, 0.0f, 0.0f, 0.0f, 0.0f, 1.0f, Instance);
            e3.PhysicsObj.Position = new ACE.Server.Physics.Common.Position(e3.Location);
            Assert.IsFalse(WorldEventHooks.KeepsBattleArmyFirstLock(far, player), "a target past the chase limit is released");

            var unattackable = Fresh(out var e4);
            e4.Attackable = false;
            Assert.IsFalse(WorldEventHooks.KeepsBattleArmyFirstLock(unattackable, player), "a target that cannot be attacked is released");

            var duelling = Fresh(out var e5);
            Assert.IsTrue(WorldEventBattleDuel.Begin(e5, Army(BattleSide.A, 80f, age: null), TimeSpan.FromSeconds(30)));
            Assert.IsFalse(WorldEventHooks.KeepsBattleArmyFirstLock(duelling, player), "a target that has become a duelling warlord is released");

            var late = Army(BattleSide.A, 50f, age: Window + 1);
            var e6 = Army(BattleSide.B, 70f);
            See(late, e6, player);
            late.AttackTarget = e6;
            late.WakeUp(alertNearby: false);
            Assert.IsFalse(WorldEventHooks.KeepsBattleArmyFirstLock(late, player), "after the window everything is ordinary");
        }

        [TestMethod]
        public void TheLock_OnAnIdleCreature_TakesTheNearestEnemyArmyCreature_InsteadOfThePlayerWhoWokeIt()
        {
            var mine = Army(BattleSide.A, 50f, age: 1.0);
            var enemy = Army(BattleSide.B, 70f);
            var player = Human(52f);
            See(mine, enemy, player);

            Assert.AreEqual(Creature.State.Idle, mine.MonsterState, "fixture: idle");
            Assert.IsTrue(WorldEventHooks.KeepsBattleArmyFirstLock(mine, player), "the caller skips its own retarget");
            Assert.AreSame(enemy, mine.AttackTarget, "the other army, not the player");
            Assert.AreEqual(Creature.State.Awake, mine.MonsterState, "and it is woken on it");
        }

        [TestMethod]
        public void TheLock_OnAnIdleCreature_WithNoEnemyArmyInSight_DeclinesSoThePlayerWakesItAsAlways()
        {
            var mine = Army(BattleSide.A, 50f, age: 1.0);
            var player = Human(52f);
            See(mine, player);

            Assert.IsFalse(WorldEventHooks.KeepsBattleArmyFirstLock(mine, player));
            Assert.IsNull(mine.AttackTarget);
            Assert.AreEqual(Creature.State.Idle, mine.MonsterState);
        }

        [TestMethod]
        public void TheLock_DoesNotBlockAnotherEnemyArmyCreature_AsTheNewTarget()
        {
            var mine = Army(BattleSide.A, 50f, age: 1.0);
            var first = Army(BattleSide.B, 70f);
            var second = Army(BattleSide.B, 72f);
            See(mine, first, second);
            mine.AttackTarget = first;
            mine.WakeUp(alertNearby: false);

            Assert.IsFalse(WorldEventHooks.KeepsBattleArmyFirstLock(mine, second), "an army-to-army switch is ordinary");
        }

        // ---- the march pass -----------------------------------------------------------------------------------------------

        [TestMethod]
        public void TheMarch_ReaimsAnAwakeCreatureInItsWindow_ThatAPlayerWokeFirst()
        {
            var mine = Army(BattleSide.A, 50f, age: 1.0);
            var enemy = Army(BattleSide.B, 70f);
            var player = Human(52f);
            See(mine, player);                       // the enemy is NOT on its visible-target list yet (the table may be empty)
            mine.AttackTarget = player;
            mine.WakeUp(alertNearby: false);

            Assert.IsFalse(mine.IsVisibleTarget(enemy), "fixture: the visible-target table does not hold the other army");
            Assert.IsTrue(mine.MayBattleMarch(), "awake, in its window, on a player: the pass takes it");
            Assert.IsTrue(mine.TryBattleMarch(new List<Creature> { enemy, player }));
            Assert.AreSame(enemy, mine.AttackTarget, "re-aimed at the other army (the world-thread pass adds it to the table)");
            Assert.IsTrue(mine.IsVisibleTarget(enemy));
            Assert.IsFalse(mine.MayBattleMarch(), "now on a holdable enemy-army target: nothing more to do");
        }

        [TestMethod]
        public void TheMarch_LeavesAnAwakeCreature_OutsideItsWindow_OrWithNoEnemyArmy_OrInTheDuel_Alone()
        {
            var player = Human(52f);
            var enemy = Army(BattleSide.B, 70f);

            var late = Army(BattleSide.A, 50f, age: Window + 1);
            See(late, player);
            late.AttackTarget = player;
            late.WakeUp(alertNearby: false);
            Assert.IsFalse(late.MayBattleMarch(), "awake and past the window");
            Assert.IsFalse(late.TryBattleMarch(new List<Creature> { enemy }));
            Assert.AreSame(player, late.AttackTarget);

            var noArmy = Army(BattleSide.A, 50f, age: 1.0);
            See(noArmy, player);
            noArmy.AttackTarget = player;
            noArmy.WakeUp(alertNearby: false);
            Assert.IsTrue(noArmy.MayBattleMarch());
            Assert.IsFalse(noArmy.TryBattleMarch(new List<Creature> { player }), "an awake creature is only ever moved onto the other army, never onto a player");
            Assert.AreSame(player, noArmy.AttackTarget);

            var warlord = Army(BattleSide.A, 50f, age: 1.0);
            Assert.IsTrue(WorldEventBattleDuel.Begin(warlord, Army(BattleSide.B, 60f, age: null), TimeSpan.FromSeconds(30)));
            Assert.IsFalse(warlord.MayBattleMarch(), "a creature in the duel is never marched");
        }

        [TestMethod]
        public void TheMarch_StillTakesAnIdleCreature_AsBefore()
        {
            var mine = Army(BattleSide.A, 50f, age: 1.0);
            var enemy = Army(BattleSide.B, 70f);
            var player = Human(52f);

            Assert.IsTrue(mine.MayBattleMarch());
            Assert.IsTrue(mine.TryBattleMarch(new List<Creature> { enemy, player }));
            Assert.AreSame(enemy, mine.AttackTarget, "in its window the other army beats the nearer player");
            Assert.AreEqual(Creature.State.Awake, mine.MonsterState);
        }
    }
}
