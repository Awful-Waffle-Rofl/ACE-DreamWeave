using System;

using ACE.Common;
using ACE.Entity.Enum;
using ACE.Server.Entity;
using ACE.Server.Physics.Animation;

namespace ACE.Server.WorldObjects
{
    /// <summary>What a missile monster does at its current distance, or after a projectile hit the scenery.</summary>
    internal enum MissileRangeAction
    {
        /// <summary>Nothing is wrong: the stock tick attacks when ready.</summary>
        KeepShooting,

        /// <summary>A StubbornMissile creature that can walk: keep the launcher and close the distance (or step toward the target).</summary>
        Approach,

        /// <summary>The stock fallback for every other missile monster: destroy the launcher and fight in melee.</summary>
        SwitchToMelee,

        /// <summary>A StubbornMissile creature that never walks to its target (a pet that follows its owner, an immobile turret): stand, as before.</summary>
        HoldPosition
    }

    /// <summary>The two places a missile monster's range trouble shows up.</summary>
    internal enum MissileRangeTrigger
    {
        /// <summary>The monster tick: the target distance against MaxRange.</summary>
        Tick,

        /// <summary>A projectile of this monster hit the environment: the running count of those hits.</summary>
        EnvironmentHit
    }

    /// <summary>
    /// StubbornMissile (AiAllowedCombatStyle 524288): a ranged monster that keeps its launcher. Stock missile monsters destroy it and
    /// switch to melee when the target is past MaxRange or after three projectiles hit the scenery; a stubborn one used to do nothing
    /// instead (it stood facing a kiter, or shot a wall forever). It now walks toward the target until it is back in missile range, and
    /// steps toward the target (then counts again) after repeated scenery hits. A creature that follows an owner or cannot move still
    /// holds its position.
    /// </summary>
    partial class Creature
    {
        /// <summary>Projectiles that hit the environment before a missile monster reacts (the stock switch-to-melee threshold).</summary>
        internal const int EnvironmentHitLimit = 3;

        /// <summary>A walk-in to missile range ends this far inside MaxRange, so a target that steps back a hair does not restart it.</summary>
        internal const float ApproachStopMargin = 2.0f;

        /// <summary>The reposition step after repeated scenery hits: how long the monster walks toward its target.</summary>
        internal const double RepositionSeconds = 2.0;

        /// <summary>
        /// The one decision. Tick: the target distance against MaxRange (a NaN distance counts as out of range, as the old
        /// <c>targetDist &lt;= MaxRange</c> else-branch did). EnvironmentHit: the running hit count against <see cref="EnvironmentHitLimit"/>.
        /// A creature that is not in trouble keeps shooting; in trouble, a non-stubborn one switches to melee exactly as it always did, and a
        /// StubbornMissile one approaches when it may walk toward its target, else holds its position.
        /// </summary>
        internal static MissileRangeAction DecideMissileRangeAction(MissileRangeTrigger trigger, CombatStyle style, bool mayWalkTowardTarget, float targetDist, float maxRange, int environmentHits)
        {
            var inTrouble = trigger == MissileRangeTrigger.Tick ? !(targetDist <= maxRange) : environmentHits >= EnvironmentHitLimit;

            if (!inTrouble)
                return MissileRangeAction.KeepShooting;

            if (style != CombatStyle.StubbornMissile)
                return MissileRangeAction.SwitchToMelee;

            return mayWalkTowardTarget ? MissileRangeAction.Approach : MissileRangeAction.HoldPosition;
        }

        /// <summary>
        /// True when the walk-in has done its job. Closing a gap: back inside MaxRange by <see cref="ApproachStopMargin"/> (never below
        /// 1). A reposition after scenery hits: its time is up (the target is usually in range already, just not in the clear).
        /// </summary>
        internal static bool StubbornApproachIsDone(bool reposition, float targetDist, float maxRange, double now, double repositionEndsAt)
        {
            if (reposition)
                return now >= repositionEndsAt;

            return targetDist <= Math.Max(1.0f, maxRange - ApproachStopMargin);
        }

        /// <summary>
        /// True when a walk-in (or a reposition still waiting to start) no longer applies: it was recorded against another target, the
        /// monster has no target now, it is no longer Awake (Sleep, Return, a leash), or its attack is a spell or a melee swing now. A null
        /// attack is not a decision to leave: Attack() ends with ResetAttack(), so it is the state at the start of every tick after a shot
        /// and the next attack is only chosen later in that tick.
        /// </summary>
        internal static bool StubbornApproachShouldStop(uint recordedTarget, uint currentTarget, bool awake, CombatType? currentAttack)
        {
            var stillMissile = currentAttack == null || currentAttack == CombatType.Missile;

            return currentTarget == 0 || currentTarget != recordedTarget || !awake || !stillMissile;
        }

        /// <summary>
        /// True when the monster's move manager is running the walk-in this class started: the monster is Awake and its current move is a
        /// MoveToObject toward the recorded target. Anything else (the return-home MoveToPosition, a stock turn, a Hold approach, no
        /// move) belongs to someone else, and cancelling it would, for the return-home move, leave the monster asleep where it stands.
        /// </summary>
        internal static bool StubbornApproachOwnsMove(bool awake, MovementType moveType, uint soughtObjectId, uint recordedPhysicsId)
        {
            return awake && moveType == MovementType.MoveToObject && recordedPhysicsId != 0 && soughtObjectId == recordedPhysicsId;
        }

        /// <summary>A StubbornMissile creature that may walk toward its target: not a pet that follows its owner, not an immobile turret.</summary>
        internal bool MayWalkTowardTarget => !(this is CombatPet) && !AiImmobile;

        /// <summary>Set by a projectile hitting the environment; the next tick starts the reposition (a collision callback must not start a move).</summary>
        internal bool StubbornMissileRepositionPending;

        /// <summary>The guid of the target a pending reposition was armed against (0 when none).</summary>
        internal uint StubbornMissileRepositionTarget;

        private bool stubbornApproaching;

        /// <summary>Whether a walk-in is recorded as under way (tests).</summary>
        internal bool StubbornApproachActive { get => stubbornApproaching; set => stubbornApproaching = value; }

        private bool stubbornApproachIsReposition;
        private double stubbornRepositionEndsAt;
        private uint stubbornApproachTarget;
        private uint stubbornApproachPhysicsId;

        /// <summary>
        /// From the top of the monster tick, only while a walk-in or a pending reposition exists: ends them when
        /// <see cref="StubbornApproachShouldStop"/> says they no longer apply, so a retarget, a Sleep or Return, or a switch to a spell
        /// cannot leave the monster walking at a stale target or fire a reposition minutes late.
        /// </summary>
        internal void ExpireStubbornMissileState()
        {
            // a dead monster does no more AI (the tick returns for it) and is on its way out: nothing to stop, and no physics call on a
            // creature that is being removed. Leaving its flags set is harmless.
            if (IsDead)
                return;

            var awake = MonsterState == State.Awake;
            var target = AttackTarget?.Guid.Full ?? 0u;

            if (stubbornApproaching && StubbornApproachShouldStop(stubbornApproachTarget, target, awake, CurrentAttack))
                StopStubbornMissileApproach();

            if (StubbornMissileRepositionPending && StubbornApproachShouldStop(StubbornMissileRepositionTarget, target, awake, CurrentAttack))
                StubbornMissileRepositionPending = false;
        }

        /// <summary>
        /// From the missile branch of the monster tick. Starts a pending reposition, then, while a walk-in is under way, stops it when it
        /// is done or lets the stock Movement() carry it. Returns true when the tick is spent on the walk. One field read for a creature
        /// that never approaches.
        /// </summary>
        private bool TickStubbornMissileApproach(float targetDist)
        {
            if (StubbornMissileRepositionPending)
            {
                // kept pending while the monster cannot move yet (an attack animation, a pin), dropped when it cannot walk at all
                if (stubbornApproaching || !MayWalkTowardTarget || AttackTarget == null || IsDead || StartStubbornMissileApproach(true))
                    StubbornMissileRepositionPending = false;
            }

            if (!stubbornApproaching)
                return false;

            // the move ended by itself (arrived, blocked, or Movement() dropped the target): the walk is over
            if (!IsMoving || AttackTarget == null || StubbornApproachIsDone(stubbornApproachIsReposition, targetDist, MaxRange, Timers.RunningTime, stubbornRepositionEndsAt))
            {
                StopStubbornMissileApproach();
                return false;
            }

            Movement();
            return true;
        }

        /// <summary>The stock chase move, as a ranged monster never starts one (it only turns): walk toward the target, the tick stops it.</summary>
        private bool StartStubbornMissileApproach(bool reposition)
        {
            if (AttackTarget == null || PhysicsObj == null || !MoveReady())
                return false;

            if (MoveSpeed == 0.0f)
                GetMovementSpeed();

            stubbornApproaching = true;
            stubbornApproachTarget = AttackTarget.Guid.Full;
            stubbornApproachPhysicsId = AttackTarget.PhysicsObj?.ID ?? 0;
            stubbornApproachIsReposition = reposition;
            stubbornRepositionEndsAt = Timers.RunningTime + RepositionSeconds;

            MoveTo(AttackTarget, RunRate);

            IsTurning = false;
            IsMoving = true;
            LastMoveTime = Timers.RunningTime;
            NextCancelTime = LastMoveTime + ThreadSafeRandom.Next(2, 4);

            var mvp = new MovementParameters();
            mvp.Flags &= ~MovementParamFlags.CanWalk;
            // never Sticky: a completed sticky move glues the archer to its target (StickTo), and an archer wants to stay at range
            mvp.Flags |= GetMonsterMoveToFlags(false, true);
            mvp.Speed = MovementSpeedFactor;

            PhysicsObj.MoveToObject(AttackTarget.PhysicsObj, mvp);
            PhysicsObj.UpdateTime = ACE.Server.Physics.Common.PhysicsTimer.CurrentTime;

            return true;
        }

        /// <summary>
        /// Ends the walk. It cancels the move only when the move manager is still running THIS walk (<see cref="StubbornApproachOwnsMove"/>),
        /// without dropping the target (the stock CancelMoveTo would re-target). When the monster went home, slept or turned to something
        /// else, the move is not ours: only the flags are cleared, never the move (a cancelled return-home move leaves the boss asleep
        /// where it stands).
        /// </summary>
        private void StopStubbornMissileApproach()
        {
            stubbornApproaching = false;

            if (PhysicsObj == null)
                return;

            var moveToManager = PhysicsObj.MovementManager?.MoveToManager;
            var ownsMove = moveToManager != null && StubbornApproachOwnsMove(MonsterState == State.Awake, moveToManager.MovementType, moveToManager.SoughtObjectID, stubbornApproachPhysicsId);

            if (ownsMove)
            {
                moveToManager.CancelMoveTo(WeenieError.ActionCancelled);
                moveToManager.FailProgressCount = 0;
            }

            // CancelMoveTo does not unstick, and a ranged monster only issues its next MoveTo (which does) on a later StartTurn
            PhysicsObj.unstick_from_object();

            if (!ownsMove)
                return;

            EnqueueBroadcastMotion(new Motion(CurrentMotionState.Stance, MotionCommand.Ready));

            IsMoving = false;
        }
    }
}
