using System.Collections.Generic;

namespace ACE.Server.WorldObjects
{
    /// <summary>
    /// Drift Tier level gate, the per-creature half (the rule itself is TargetLevelGate). Chokepoint A lives here: AttackTarget
    /// is a property whose setter is the only writer of its backing field, so every one of the ~47 call sites that assign a
    /// target, and every future one, passes through the gate without being edited.
    /// </summary>
    partial class Creature
    {
        private WorldObject levelGatedAttackTarget;

        /// <summary>
        /// The current attack target for the monster.
        ///
        /// Level gate: on a creature with <see cref="MinPlayerTargetLevel"/> above 0, a write of a refused target (a player
        /// below the level, or a low owner's combat pet) is a NO-OP that keeps the current target. When there is no current target it
        /// also schedules a retarget for the next tick (NextFindTarget = 0), so the creature goes for an eligible player or
        /// goes home instead of idling; with a valid current target the retarget throttle is left alone. A
        /// no-op rather than a null write because most writers run on an awake creature that already has a valid target
        /// (an AlertFriendly copy, a hold pick, a tactic pick), and dropping that target would put it to sleep on the next tick.
        /// The current target is never refused (the setter is its only writer), except right after MinPlayerTargetLevel is
        /// raised, which the monster tick's backstop then corrects.
        ///
        /// Ungated creatures (MinPlayerTargetLevel 0, every creature in the game but a Drift Tier spawn, and every Player) take
        /// the plain assignment: one int compare.
        /// </summary>
        public WorldObject AttackTarget
        {
            get => levelGatedAttackTarget;
            set
            {
                if (RefusesTarget(value))
                {
                    // Only a creature left with NO target needs the immediate retarget. A refused write on a creature that
                    // keeps a valid target must not touch the throttle: FindNextTarget sets NextFindTarget and then writes
                    // its TopDamager/LastDamager pick, so wiping it there would rerun FindNextTarget every tick of the fight.
                    if (levelGatedAttackTarget == null)
                        NextFindTarget = 0;

                    return;
                }

                levelGatedAttackTarget = value;
            }
        }

        private int minPlayerTargetLevel;

        /// <summary>
        /// Drift Tier: this creature never targets or damages a player below this level, nor a combat pet whose owner is below
        /// it (TargetLevelGate). 0 (the default) is off. Purely in-memory and never persisted: tier creatures are transient
        /// spawns, stamped by their spawner before EnterWorld. Raising it on a live creature (the @mintargetlevel command)
        /// drops a now-refused taunt hold and schedules a retarget; the monster tick drops a now-refused AttackTarget.
        /// </summary>
        public int MinPlayerTargetLevel
        {
            get => minPlayerTargetLevel;
            set
            {
                minPlayerTargetLevel = value > 0 ? value : 0;

                if (minPlayerTargetLevel == 0)
                    return;

                if (TauntTarget != null && RefusesTarget(TauntTarget))
                    TauntTarget = null;

                if (levelGatedAttackTarget != null && RefusesTarget(levelGatedAttackTarget))
                    NextFindTarget = 0;
            }
        }

        /// <summary>
        /// WaffleACE fork, Test Your Might Defense: set on a contest enemy by its spawn callback, never persisted. A flagged creature
        /// refuses every taunt (Monster_Awareness.ApplyTaunt) and never targets, wakes for, retaliates against or splash-damages a
        /// combat pet (<see cref="RefusesTarget"/>, and the <see cref="AttackTarget"/> setter that every target write passes through).
        /// It can still be damaged by pets. False for every other creature in the game.
        /// </summary>
        internal bool TymContestEnemy;

        /// <summary>
        /// True when this creature's level gate refuses <paramref name="candidate"/> as a target or a damage victim, or when it is a
        /// Test Your Might contest enemy and the candidate is a combat pet. False for an ungated, unflagged creature.
        /// </summary>
        public bool RefusesTarget(WorldObject candidate)
        {
            if (TymContestEnemy && candidate is CombatPet)
                return true;

            return minPlayerTargetLevel > 0 && TargetLevelGate.Refuses(minPlayerTargetLevel, candidate);
        }

        /// <summary>
        /// FindNextTarget's snap for a gated creature: true when the target a tactic left in place is not among the
        /// (gate-filtered) visible candidates, so the creature takes the nearest eligible one instead. LastDamager and
        /// TopDamager read DamageHistory directly and Focused/None keep the old target, so those are the picks this catches
        /// (the same shape as the tether and outdoor-perimeter snaps). Always false for an ungated creature.
        /// </summary>
        internal bool LevelGateNeedsSnap(List<Creature> visibleTargets)
        {
            return (minPlayerTargetLevel > 0 || TymContestEnemy) && visibleTargets != null && visibleTargets.Count > 0 && !visibleTargets.Contains(levelGatedAttackTarget as Creature);
        }

        /// <summary>
        /// The monster tick's backstop: true when the creature's current target is one its gate refuses (possible only after
        /// MinPlayerTargetLevel was raised on a live creature), so the tick retargets before the next swing.
        /// </summary>
        internal bool LevelGateDropsCurrentTarget()
        {
            return minPlayerTargetLevel > 0 && levelGatedAttackTarget != null && RefusesTarget(levelGatedAttackTarget);
        }

        /// <summary>
        /// WakeUp's gate: true when a gated creature is being woken with no target, which is what a refused attacker leaves
        /// (its AttackTarget write was a no-op). WakeUp then skips the wake emotes and the friendly alert (both read the
        /// target, and AlertFriendly dereferences it) and leaves the retarget, already scheduled, to the next tick.
        /// </summary>
        internal bool LevelGateWakesWithoutTarget()
        {
            return (minPlayerTargetLevel > 0 || TymContestEnemy) && levelGatedAttackTarget == null;
        }
    }
}
