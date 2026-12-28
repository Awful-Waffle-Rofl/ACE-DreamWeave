using System.Collections.Generic;
using System.Text.RegularExpressions;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// StubbornMissile (524288) monsters keep their launcher and close the distance: Monster_StubbornMissile.DecideMissileRangeAction is
    /// the one decision, Monster_Tick and Monster_Missile.MonsterProjectile_OnCollideEnvironment call it. Every other style behaves as it
    /// always did (switch to melee past MaxRange, or after three scenery hits).
    /// </summary>
    [TestClass]
    public class StubbornMissileApproachTests
    {
        private const float Max = 40.0f;

        private static uint nextGuid = 0x7C100000;

        private static MissileRangeAction Tick(CombatStyle style, float dist, bool mayWalk = true) =>
            Creature.DecideMissileRangeAction(MissileRangeTrigger.Tick, style, mayWalk, dist, Max, 0);

        private static MissileRangeAction Hit(CombatStyle style, int hits, bool mayWalk = true) =>
            Creature.DecideMissileRangeAction(MissileRangeTrigger.EnvironmentHit, style, mayWalk, 0f, 0f, hits);

        // ---- the decision: tick, distance against MaxRange ------------------------------------------------------------

        [TestMethod]
        public void StubbornMissile_InRange_KeepsShooting_IncludingExactlyAtMaxRange()
        {
            Assert.AreEqual(MissileRangeAction.KeepShooting, Tick(CombatStyle.StubbornMissile, 0f));
            Assert.AreEqual(MissileRangeAction.KeepShooting, Tick(CombatStyle.StubbornMissile, Max - 0.01f));
            Assert.AreEqual(MissileRangeAction.KeepShooting, Tick(CombatStyle.StubbornMissile, Max), "dist == MaxRange is in range");
        }

        [TestMethod]
        public void StubbornMissile_BeyondMaxRange_ApproachesAndNeverSwitchesToMelee()
        {
            Assert.AreEqual(MissileRangeAction.Approach, Tick(CombatStyle.StubbornMissile, Max + 0.01f));
            Assert.AreEqual(MissileRangeAction.Approach, Tick(CombatStyle.StubbornMissile, 500f));
            Assert.AreEqual(MissileRangeAction.Approach, Tick(CombatStyle.StubbornMissile, float.MaxValue), "no usable distance reading counts as out of range");
        }

        [TestMethod]
        public void StubbornMissile_ThatCannotWalk_HoldsItsPosition_AsItAlwaysDid()
        {
            // a pet that follows its owner, an immobile turret: still never melee, still not walking
            Assert.AreEqual(MissileRangeAction.HoldPosition, Tick(CombatStyle.StubbornMissile, Max + 0.01f, mayWalk: false));
            Assert.AreEqual(MissileRangeAction.KeepShooting, Tick(CombatStyle.StubbornMissile, Max, mayWalk: false));
            Assert.AreEqual(MissileRangeAction.HoldPosition, Hit(CombatStyle.StubbornMissile, 3, mayWalk: false));
            Assert.AreEqual(MissileRangeAction.KeepShooting, Hit(CombatStyle.StubbornMissile, 2, mayWalk: false));
        }

        [TestMethod]
        public void EveryOtherStyle_BeyondMaxRange_SwitchesToMelee_ExactlyAsBefore()
        {
            // 183 is the old Ssethaun value; the others are the styles a stock monster carries; OR'd flags are NOT stubborn
            foreach (var style in new[] { (CombatStyle)0, (CombatStyle)183, CombatStyle.Melee, CombatStyle.Magic, CombatStyle.StubbornMelee,
                CombatStyle.StubbornMagic, CombatStyle.StubbornProjectile, CombatStyle.StubbornMissile | CombatStyle.Magic })
            {
                Assert.AreEqual(MissileRangeAction.KeepShooting, Tick(style, Max), $"{style} at MaxRange");
                Assert.AreEqual(MissileRangeAction.SwitchToMelee, Tick(style, Max + 0.01f), $"{style} past MaxRange");
                Assert.AreEqual(MissileRangeAction.SwitchToMelee, Tick(style, float.MaxValue), $"{style} no distance reading");
                Assert.AreEqual(MissileRangeAction.SwitchToMelee, Tick(style, Max + 0.01f, mayWalk: false), $"{style}: a non-stubborn style never reads mobility");
            }
        }

        [TestMethod]
        public void ANaNDistance_IsOutOfRange_LikeTheOldElseBranch()
        {
            // the old tick was `if (dist <= MaxRange) attack; else switch`, and NaN <= x is false
            Assert.AreEqual(MissileRangeAction.SwitchToMelee, Tick((CombatStyle)183, float.NaN));
            Assert.AreEqual(MissileRangeAction.Approach, Tick(CombatStyle.StubbornMissile, float.NaN));
        }

        // ---- the decision: scenery hits ---------------------------------------------------------------------------------

        [TestMethod]
        public void ThreeSceneryHits_AreTheThreshold_TwoAreNot()
        {
            Assert.AreEqual(3, Creature.EnvironmentHitLimit);

            foreach (var style in new[] { (CombatStyle)183, CombatStyle.StubbornMissile })
            {
                Assert.AreEqual(MissileRangeAction.KeepShooting, Hit(style, 1), $"{style} 1");
                Assert.AreEqual(MissileRangeAction.KeepShooting, Hit(style, 2), $"{style} 2");
            }

            Assert.AreEqual(MissileRangeAction.SwitchToMelee, Hit((CombatStyle)183, 3));
            Assert.AreEqual(MissileRangeAction.SwitchToMelee, Hit((CombatStyle)183, 4), "a counter that kept growing still switches");
            Assert.AreEqual(MissileRangeAction.Approach, Hit(CombatStyle.StubbornMissile, 3));
            Assert.AreEqual(MissileRangeAction.Approach, Hit(CombatStyle.StubbornMissile, 4));
        }

        // ---- the walk-in stops --------------------------------------------------------------------------------------------

        [TestMethod]
        public void TheWalkIn_StopsInsideMaxRange_WithAMargin_AndNeverBelowOne()
        {
            Assert.IsFalse(Creature.StubbornApproachIsDone(false, Max + 5f, Max, 0, 0), "still out of range");
            Assert.IsFalse(Creature.StubbornApproachIsDone(false, Max, Max, 0, 0), "at MaxRange is not far enough in: a target stepping back would restart it");
            Assert.IsFalse(Creature.StubbornApproachIsDone(false, Max - Creature.ApproachStopMargin + 0.01f, Max, 0, 0));
            Assert.IsTrue(Creature.StubbornApproachIsDone(false, Max - Creature.ApproachStopMargin, Max, 0, 0));
            Assert.IsTrue(Creature.StubbornApproachIsDone(false, 1.0f, 1.5f, 0, 0), "a tiny MaxRange stops at 1, not at a negative distance");
        }

        [TestMethod]
        public void TheReposition_RunsItsTime_NotADistance()
        {
            // the target is already in range (it is the scenery in the way), so distance cannot end the step
            Assert.IsFalse(Creature.StubbornApproachIsDone(true, 5f, Max, 10.0, 12.0));
            Assert.IsFalse(Creature.StubbornApproachIsDone(true, 5f, Max, 11.99, 12.0));
            Assert.IsTrue(Creature.StubbornApproachIsDone(true, 5f, Max, 12.0, 12.0));
        }

        // ---- the collision path on a real creature: counter reset, reposition armed, no switch -------------------

        private static Creature Monster(int? style, bool immobile = false)
        {
            // a Creature constructor reads the vital formulas; the synthetic tables make this class independent of run order
            TestGameTables.EnsureInitialized();

            var weenie = new Weenie { WeenieClassId = 999961, WeenieType = WeenieType.Creature, PropertiesInt = new Dictionary<PropertyInt, int>(), PropertiesBool = new Dictionary<PropertyBool, bool>(),
                // a Creature constructor reads its max health
                PropertiesAttribute2nd = new Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd> { [PropertyAttribute2nd.MaxHealth] = new PropertiesAttribute2nd { InitLevel = 100 } } };

            if (style.HasValue)
                weenie.PropertiesInt[PropertyInt.AiAllowedCombatStyle] = style.Value;

            if (immobile)
                weenie.PropertiesBool[PropertyBool.AiImmobile] = true;

            return new Creature(weenie, new ObjectGuid(nextGuid++));
        }

        [TestMethod]
        public void AStubbornMissileMonster_OnItsThirdSceneryHit_ResetsTheCounter_AndArmsARepositionInsteadOfMelee()
        {
            var monster = Monster((int)CombatStyle.StubbornMissile);

            monster.MonsterProjectile_OnCollideEnvironment();
            monster.MonsterProjectile_OnCollideEnvironment();

            Assert.AreEqual(2, monster.MonsterProjectile_OnCollideEnvironment_Counter);
            Assert.IsFalse(monster.StubbornMissileRepositionPending, "two hits do nothing");

            monster.MonsterProjectile_OnCollideEnvironment();

            Assert.AreEqual(0, monster.MonsterProjectile_OnCollideEnvironment_Counter, "the counter restarts, so it does not shoot the wall forever");
            Assert.IsTrue(monster.StubbornMissileRepositionPending);
            Assert.IsFalse(monster.SwitchWeaponsPending, "the launcher is kept");

            // and the next three hits do it again
            monster.MonsterProjectile_OnCollideEnvironment();
            monster.MonsterProjectile_OnCollideEnvironment();
            Assert.AreEqual(2, monster.MonsterProjectile_OnCollideEnvironment_Counter);
        }

        [TestMethod]
        public void AnImmobileStubbornMissileMonster_OnItsThirdSceneryHit_ChangesNothing()
        {
            var monster = Monster((int)CombatStyle.StubbornMissile, immobile: true);

            for (var i = 0; i < 3; i++)
                monster.MonsterProjectile_OnCollideEnvironment();

            Assert.AreEqual(3, monster.MonsterProjectile_OnCollideEnvironment_Counter, "as before: no reset, no walk, no switch");
            Assert.IsFalse(monster.StubbornMissileRepositionPending);
            Assert.IsFalse(monster.SwitchWeaponsPending);
        }

        [TestMethod]
        public void AStockMissileMonster_OnItsThirdSceneryHit_ArmsTheSwitchToMelee_AsBefore()
        {
            foreach (var style in new int?[] { 183, null })
            {
                var monster = Monster(style);

                for (var i = 0; i < 2; i++)
                    monster.MonsterProjectile_OnCollideEnvironment();

                Assert.IsFalse(monster.SwitchWeaponsPending, $"{style}: two hits");

                monster.MonsterProjectile_OnCollideEnvironment();

                Assert.AreEqual(3, monster.MonsterProjectile_OnCollideEnvironment_Counter, $"{style}: the stock counter is not reset");
                Assert.IsTrue(monster.SwitchWeaponsPending, $"{style}: the third hit arms the switch");
                Assert.IsFalse(monster.StubbornMissileRepositionPending, $"{style}: no reposition");
            }
        }

        // ---- the callers: the tick path and the collision path really go through the decision --------------------------

        [TestMethod]
        public void TheTick_AsksTheDecision_AndRoutesEachAnswer()
        {
            var tick = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Monster_Tick.cs");

            StringAssert.Matches(tick, new Regex(@"DecideMissileRangeAction\(\s*MissileRangeTrigger\.Tick\s*,\s*style\s*,\s*style\s*==\s*CombatStyle\.StubbornMissile\s*&&\s*MayWalkTowardTarget\s*,\s*targetDist\s*,\s*MaxRange\s*,"));
            StringAssert.Matches(tick, new Regex(@"case\s+MissileRangeAction\.KeepShooting\s*:[^}]*?Attack\(\);"));
            StringAssert.Matches(tick, new Regex(@"case\s+MissileRangeAction\.Approach\s*:\s*StartStubbornMissileApproach\(false\);"));
            StringAssert.Matches(tick, new Regex(@"case\s+MissileRangeAction\.SwitchToMelee\s*:[^}]*?TrySwitchToMeleeAttack\(\);"));
            StringAssert.Matches(tick, new Regex(@"if\s*\(\s*TickStubbornMissileApproach\(targetDist\)\s*\)\s*return;"));

            // the approach tick runs BEFORE the IsTurning || IsMoving early return, or the stock Movement() would win and the walk never stops
            StringAssert.Matches(tick, new Regex(@"TickStubbornMissileApproach\(targetDist\)\s*\)\s*return;\s*if\s*\(\s*IsTurning\s*\|\|\s*IsMoving\s*\)"));

            // stale approach state is expired at the top of the tick, before the !IsAwake early return
            StringAssert.Matches(tick, new Regex(@"if\s*\(\s*stubbornApproaching\s*\|\|\s*StubbornMissileRepositionPending\s*\)\s*ExpireStubbornMissileState\(\);\s*if\s*\(\s*!IsAwake\s*\)"));

            // the old inline range gate is gone: the missile branch must not decide by itself
            Assert.IsFalse(Regex.IsMatch(tick, @"targetDist\s*<=\s*MaxRange"), "the missile branch must not decide by itself");
        }

        [TestMethod]
        public void TheCollisionCallback_AsksTheDecision_AndResetsTheCounterOnApproach()
        {
            var missile = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Monster_Missile.cs");

            StringAssert.Matches(missile, new Regex(@"DecideMissileRangeAction\(\s*MissileRangeTrigger\.EnvironmentHit\s*,\s*style\s*,\s*style\s*==\s*CombatStyle\.StubbornMissile\s*&&\s*MayWalkTowardTarget\s*,\s*0f\s*,\s*0f\s*,\s*MonsterProjectile_OnCollideEnvironment_Counter\s*\)"));
            StringAssert.Matches(missile, new Regex(@"case\s+MissileRangeAction\.Approach\s*:[^}]*?MonsterProjectile_OnCollideEnvironment_Counter\s*=\s*0\s*;[^}]*?StubbornMissileRepositionPending\s*=\s*true\s*;"));
            Assert.IsFalse(Regex.IsMatch(missile, @"MonsterProjectile_OnCollideEnvironment_Counter\s*>=\s*3"), "the threshold lives in EnvironmentHitLimit");
        }

        // ---- N2: the walk ends when it no longer applies ---------------------------------------------------------------

        [TestMethod]
        public void TheWalk_StopsOnATargetChange_ANonAwakeMonster_OrANonMissileAttack()
        {
            const uint Target = 0x50000001;
            const uint Other = 0x50000002;

            Assert.IsFalse(Creature.StubbornApproachShouldStop(Target, Target, awake: true, CombatType.Missile), "nothing changed");
            Assert.IsFalse(Creature.StubbornApproachShouldStop(Target, Target, awake: true, null), "no attack chosen yet (the state after every shot) is not a decision to leave");
            Assert.IsTrue(Creature.StubbornApproachShouldStop(Target, Other, awake: true, CombatType.Missile), "retargeted");
            Assert.IsTrue(Creature.StubbornApproachShouldStop(Target, 0, awake: true, CombatType.Missile), "target lost");
            Assert.IsTrue(Creature.StubbornApproachShouldStop(Target, Target, awake: false, CombatType.Missile), "Sleep, Return or a leash");
            Assert.IsTrue(Creature.StubbornApproachShouldStop(Target, Target, awake: true, CombatType.Magic), "switched to a spell");
            Assert.IsTrue(Creature.StubbornApproachShouldStop(Target, Target, awake: true, CombatType.Melee), "switched to melee");
            Assert.IsTrue(Creature.StubbornApproachShouldStop(0, 0, awake: true, CombatType.Missile), "a reposition armed with no target never fires");
        }

        [TestMethod]
        public void APendingReposition_IsDropped_WhenItsTargetChangesOrTheMonsterStopsBeingAMissileAwakeMonster()
        {
            var monster = Monster((int)CombatStyle.StubbornMissile);
            var targetA = Monster(null);
            var targetB = Monster(null);

            void Arm(WorldObject target)
            {
                monster.AttackTarget = target;
                monster.MonsterState = Creature.State.Awake;
                monster.CurrentAttack = CombatType.Missile;
                monster.StubbornMissileRepositionTarget = targetA.Guid.Full;
                monster.StubbornMissileRepositionPending = true;
            }

            Arm(targetA);
            monster.ExpireStubbornMissileState();
            Assert.IsTrue(monster.StubbornMissileRepositionPending, "control: same target, awake, missile");

            Arm(targetB);
            monster.ExpireStubbornMissileState();
            Assert.IsFalse(monster.StubbornMissileRepositionPending, "the target changed");

            Arm(targetA);
            monster.CurrentAttack = null;
            monster.ExpireStubbornMissileState();
            Assert.IsTrue(monster.StubbornMissileRepositionPending, "control: a null attack (ResetAttack after a shot) keeps the reposition pending");

            Arm(targetA);
            monster.CurrentAttack = CombatType.Magic;
            monster.ExpireStubbornMissileState();
            Assert.IsFalse(monster.StubbornMissileRepositionPending, "the attack is a spell now");

            Arm(targetA);
            monster.MonsterState = Creature.State.Return;
            monster.ExpireStubbornMissileState();
            Assert.IsFalse(monster.StubbornMissileRepositionPending, "no longer Awake");
        }

        [TestMethod]
        public void TheCollisionCallback_RecordsTheTargetTheRepositionIsFor()
        {
            var monster = Monster((int)CombatStyle.StubbornMissile);
            var target = Monster(null);
            monster.AttackTarget = target;

            for (var i = 0; i < 3; i++)
                monster.MonsterProjectile_OnCollideEnvironment();

            Assert.IsTrue(monster.StubbornMissileRepositionPending);
            Assert.AreEqual(target.Guid.Full, monster.StubbornMissileRepositionTarget);
        }

        [TestMethod]
        public void TheExpiry_IsANoOp_OnADeadMonster()
        {
            var monster = Monster((int)CombatStyle.StubbornMissile);
            var other = Monster(null);

            monster.AttackTarget = other;
            monster.MonsterState = Creature.State.Awake;
            monster.CurrentAttack = CombatType.Missile;
            monster.StubbornMissileRepositionTarget = 0x50000099;   // a stale target: it would be dropped on a live monster
            monster.StubbornMissileRepositionPending = true;
            monster.StubbornApproachActive = true;

            monster.ExpireStubbornMissileState();
            Assert.IsFalse(monster.StubbornMissileRepositionPending, "control: a live monster drops it");

            monster.StubbornMissileRepositionPending = true;
            monster.StubbornApproachActive = true;
            monster.Health.Current = 0;
            Assert.IsTrue(monster.IsDead, "setup: the monster is dead");

            monster.ExpireStubbornMissileState();
            Assert.IsTrue(monster.StubbornMissileRepositionPending, "a dead monster is left alone");
            Assert.IsTrue(monster.StubbornApproachActive, "a dead monster makes no physics call");
        }

        // ---- B1: the walk cancels only its own move ------------------------------------------------------------------

        [TestMethod]
        public void TheWalk_OwnsTheMove_OnlyWhileAwakeAndMovingToItsOwnTarget()
        {
            const uint Mine = 0x50000010;
            const uint Theirs = 0x50000011;

            Assert.IsTrue(Creature.StubbornApproachOwnsMove(true, MovementType.MoveToObject, Mine, Mine));

            Assert.IsFalse(Creature.StubbornApproachOwnsMove(false, MovementType.MoveToObject, Mine, Mine), "Return or asleep: the move is not ours");
            Assert.IsFalse(Creature.StubbornApproachOwnsMove(true, MovementType.MoveToPosition, 0, Mine), "the return-home move is a MoveToPosition");
            Assert.IsFalse(Creature.StubbornApproachOwnsMove(false, MovementType.MoveToPosition, 0, Mine), "Return state with a home move active");
            Assert.IsFalse(Creature.StubbornApproachOwnsMove(true, MovementType.TurnToObject, Mine, Mine), "a stock turn toward the same object");
            Assert.IsFalse(Creature.StubbornApproachOwnsMove(true, MovementType.MoveToObject, Theirs, Mine), "a move toward another object");
            Assert.IsFalse(Creature.StubbornApproachOwnsMove(true, MovementType.Invalid, 0, Mine), "no move at all");
            Assert.IsFalse(Creature.StubbornApproachOwnsMove(true, MovementType.MoveToObject, 0, 0), "no recorded target");
        }

        [TestMethod]
        public void InTheReturnState_TheStop_ClearsTheFlags_AndNeverCancelsTheHomeMove()
        {
            // the creature under test has no physics object, so the cancel itself cannot run here: the behaviour is the pure ownership
            // predicate above plus these pins on the stop's body (a cancel anywhere outside the ownership branch fails them)
            var monster = Monster((int)CombatStyle.StubbornMissile);
            monster.MonsterState = Creature.State.Return;
            monster.AttackTarget = null;
            monster.CurrentAttack = CombatType.Missile;
            monster.StubbornApproachActive = true;
            monster.StubbornMissileRepositionTarget = 0x50000001;
            monster.StubbornMissileRepositionPending = true;

            monster.ExpireStubbornMissileState();

            Assert.IsFalse(monster.StubbornApproachActive, "the walk flag is cleared");
            Assert.IsFalse(monster.StubbornMissileRepositionPending, "the pending reposition is cleared");

            var source = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Monster_StubbornMissile.cs");
            var stop = PooledLootSourceText.MethodBody(source, "private void StopStubbornMissileApproach()");

            StringAssert.Matches(stop, new Regex(@"ownsMove\s*=\s*moveToManager\s*!=\s*null\s*&&\s*StubbornApproachOwnsMove\(\s*MonsterState\s*==\s*State\.Awake\s*,\s*moveToManager\.MovementType\s*,\s*moveToManager\.SoughtObjectID\s*,\s*stubbornApproachPhysicsId\s*\)"));
            Assert.AreEqual(1, Regex.Matches(stop, @"CancelMoveTo\(").Count, "exactly one cancel");
            StringAssert.Matches(stop, new Regex(@"if\s*\(\s*ownsMove\s*\)\s*\{[^}]*CancelMoveTo\("));
            StringAssert.Matches(stop, new Regex(@"unstick_from_object\(\)\s*;\s*if\s*\(\s*!ownsMove\s*\)\s*return;"));
        }

        [TestMethod]
        public void TheWalkRecordsThePhysicsIdOfItsTarget_AtStart()
        {
            var source = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Monster_StubbornMissile.cs");
            var start = PooledLootSourceText.MethodBody(source, "private bool StartStubbornMissileApproach(bool reposition)");

            StringAssert.Matches(start, new Regex(@"stubbornApproachPhysicsId\s*=\s*AttackTarget\.PhysicsObj\?\.ID\s*\?\?\s*0\s*;"));
        }

        // ---- N1: the walk is never sticky, and stopping it unsticks -----------------------------------------------------

        [TestMethod]
        public void TheStubbornWalk_IsNeverSticky_AndItsStopUnsticks()
        {
            // the flag set the starter requests, with Sticky disabled (and the rest of the chase flags intact)
            var flags = Creature.GetMonsterMoveToFlags(false, true);
            Assert.IsFalse(flags.HasFlag(ACE.Server.Physics.Animation.MovementParamFlags.Sticky));
            Assert.IsTrue(flags.HasFlag(ACE.Server.Physics.Animation.MovementParamFlags.MoveAway));
            Assert.IsTrue(Creature.GetMonsterMoveToFlags(false, false).HasFlag(ACE.Server.Physics.Animation.MovementParamFlags.Sticky), "control: the stock chase is sticky");

            var source = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Monster_StubbornMissile.cs");

            var start = PooledLootSourceText.MethodBody(source, "private bool StartStubbornMissileApproach(bool reposition)");
            StringAssert.Matches(start, new Regex(@"GetMonsterMoveToFlags\(\s*false\s*,\s*true\s*\)"));
            Assert.IsFalse(Regex.IsMatch(start, @"DisableSticky"), "the approach never reads the per-weenie sticky opt-out");

            var stop = PooledLootSourceText.MethodBody(source, "private void StopStubbornMissileApproach()");
            StringAssert.Matches(stop, new Regex(@"CancelMoveTo\([^;]*;[\s\S]*unstick_from_object\(\)\s*;"), "the stop unsticks after its cancel");
        }

        [TestMethod]
        public void TheWalkRecordsItsTarget_AtStart()
        {
            var source = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Monster_StubbornMissile.cs");
            var start = PooledLootSourceText.MethodBody(source, "private bool StartStubbornMissileApproach(bool reposition)");

            StringAssert.Matches(start, new Regex(@"stubbornApproachTarget\s*=\s*AttackTarget\.Guid\.Full\s*;"));
        }

        // ---- N6: every weenie that carries StubbornMissile is held, or is a known walker --------------------------------

        /// <summary>
        /// Weenies that carry exactly StubbornMissile, can walk, and are on purpose: each one needs a decision, so a new walker cannot
        /// arrive unnoticed. The retail 47218 Ensorcelled Weapon also walks now but has no row under Content/sql (accepted as ordinary
        /// monster chase, PR 2772).
        /// </summary>
        private static readonly Dictionary<uint, string> KnownWalkers = new Dictionary<uint, string>
        {
            [1002624] = "Ssethaun, World Events archer boss: closes distance and keeps his bow (this PR)",
            [1006906] = "Pinnacle Grael Green, dagger thrower: walks after 3 scenery hits; accepted as ordinary monster chase (owner, PR 2772)",
            [1009250] = "Christmas World Event ranged boss; approaches out-of-range targets",
        };

        [TestMethod]
        public void EveryContentWeenieWithStubbornMissile_IsAPet_Immobile_OrAKnownWalker()
        {
            var anchor = PooledLootSourceText.ReadPath("Content/sql/weenies/1002624 Ssethaun, Pale Hierophant of the Correction.sql");
            var files = System.IO.Directory.GetFiles(System.IO.Path.GetDirectoryName(anchor), "*.sql");

            var found = 0;
            var problems = new List<string>();

            foreach (var file in files)
            {
                var sql = System.IO.File.ReadAllText(file);
                var rows = Regex.Matches(sql, @"\(\s*(\d+)\s*,\s*101\s*,\s*524288\s*\)");

                if (rows.Count == 0)
                    continue;

                found++;
                var wcid = uint.Parse(rows[0].Groups[1].Value);
                var name = System.IO.Path.GetFileName(file);

                var type = Regex.Match(sql, @"VALUES\s*\(\s*" + wcid + @"\s*,\s*'[^']*'\s*,\s*(\d+)\s*,");
                var isPet = type.Success && type.Groups[1].Value == "71";
                var isImmobile = Regex.IsMatch(sql, @"\(\s*" + wcid + @"\s*,\s*52\s*,\s*True\s*\)", RegexOptions.IgnoreCase);

                if (!isPet && !isImmobile && !KnownWalkers.ContainsKey(wcid))
                    problems.Add($"{name}: carries StubbornMissile, is not a CombatPet (type 71) or AiImmobile (prop 52 True), and is not in KnownWalkers - it will now walk toward its target");
            }

            Assert.IsTrue(found >= 10, $"expected the shipped StubbornMissile weenies, found {found}");
            Assert.AreEqual(0, problems.Count, string.Join(System.Environment.NewLine, problems));
        }

        // ---- content: Ssethaun carries the bare value -------------------------------------------------------------------

        [TestMethod]
        public void Ssethaun_CarriesExactlyStubbornMissile_NotAnOredFlagSet()
        {
            // the check is equality (Monster_Missile.TrySwitchToMeleeAttack, DecideMissileRangeAction): Bow|StubbornMissile would silently fail
            var sql = PooledLootSourceText.ReadRaw("Content/sql/weenies/1002624 Ssethaun, Pale Hierophant of the Correction.sql");

            var rows = Regex.Matches(sql, @"\(\s*1002624\s*,\s*101\s*,\s*(\d+)\s*\)");

            Assert.AreEqual(1, rows.Count, "exactly one AiAllowedCombatStyle row");
            Assert.AreEqual((int)CombatStyle.StubbornMissile, int.Parse(rows[0].Groups[1].Value));
            Assert.AreEqual(524288, (int)CombatStyle.StubbornMissile);
        }
    }
}
