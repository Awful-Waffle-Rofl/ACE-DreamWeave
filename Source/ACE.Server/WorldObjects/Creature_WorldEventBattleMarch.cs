using System.Collections.Generic;

using ACE.Server.WorldEvents.Battle;

namespace ACE.Server.WorldObjects
{
    /// <summary>
    /// World Events Battle P4: the march pass. A monster with no target walks home (Monster_Awareness.FindNextTarget), and the
    /// engine only wakes one when a PLAYER comes into range, so an army standing at its portals would idle until somebody
    /// walked up to it, never meeting the other army. The run's march pass hands each idle army creature the enemies in the
    /// arena, and this aims it at the nearest.
    /// </summary>
    partial class Creature
    {
        /// <summary>
        /// Aims an idle (not Awake) Battle army creature at the nearest of <paramref name="candidates"/> within chase range and
        /// wakes it (alertNearby false: an army never recruits its pack, the pass wakes every idle creature itself). True when it
        /// took a target.
        ///
        /// WORLD THREAD ONLY, outside the parallel landblock tick: ObjectMaint.AddVisibleTargets also writes the inverse entry
        /// into the TARGET's visible-target table, unlocked, so two landblock threads must never do it at once (the same rule the
        /// duel's seeding follows, WorldEventBattleDuel.QueueSeeding). The objective's tick is such a thread.
        /// </summary>
        internal bool TryBattleMarch(IReadOnlyList<Creature> candidates)
        {
            // A creature in the warlord duel is never marched: the duel owns its target (WorldEventBattleDuel.TrySelectBattleDuelTarget).
            // An idle creature, or an awake one still inside its opening window that a player woke before this pass reached it
            // (MayBattleMarch, Creature_WorldEventBattleArmyFirst.cs): the latter is only ever re-aimed at the other army.
            if (candidates == null || candidates.Count == 0 || IsDead || IsDestroyed || PhysicsObj == null || !MayBattleMarch())
                return false;

            var wasAwake = MonsterState == State.Awake;

            var usable = new List<Creature>();
            var seen = new List<WorldEventBattleRules.MarchCandidate>();

            foreach (var target in candidates)
            {
                if (target == null || ReferenceEquals(target, this) || target.IsDead || target.IsDestroyed || target.PhysicsObj == null
                    || target.Teleporting || !target.Attackable || RefusesTarget(target))
                    continue;

                usable.Add(target);
                seen.Add(new WorldEventBattleRules.MarchCandidate(target.BattleSide, target is Player, target.WorldEventBattleDuel != null,
                    PhysicsObj.get_distance_sq_to_object(target.PhysicsObj, true)));
            }

            // The nearest eligible candidate inside chase range (WorldEventBattleRules.PickMarchTarget carries the rule).
            // Inside its opening window the creature prefers the other army (WorldEventBattleRules.PickMarchTarget's preferArmy).
            // An awake creature only ever moves onto the other army (it already has the player it was woken on).
            var i = wasAwake
                ? WorldEventBattleRules.PickArmyFirstTarget(BattleSide, seen, MaxChaseRangeSq)
                : WorldEventBattleRules.PickMarchTarget(BattleSide, seen, MaxChaseRangeSq, preferArmy: InBattleArmyFirstWindow(ACE.Server.Entity.Timers.RunningTime));

            if (i < 0)
                return false;

            var best = usable[i];

            if (!IsVisibleTarget(best))
                PhysicsObj.ObjMaint.AddVisibleTargets(new List<ACE.Server.Physics.PhysicsObj> { best.PhysicsObj });

            if (!IsVisibleTarget(best))
                return false;

            AttackTarget = best;

            if (wasAwake)
            {
                // Already awake: no second wake-up, just the new enemy, and the next retarget no later than the window's end.
                EmoteManager.OnNewEnemy(best);

                var end = WorldEventBattleRules.ArmyFirstEnd(battleArmyFirstSpawnedAt, battleArmyFirstSeconds);

                if (NextFindTarget > end)
                    NextFindTarget = end;

                return true;
            }

            WakeUp(alertNearby: false);

            return true;
        }
    }
}
