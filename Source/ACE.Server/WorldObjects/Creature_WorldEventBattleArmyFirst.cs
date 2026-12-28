using System.Collections.Generic;

using ACE.Server.Entity;
using ACE.Server.WorldEvents.Battle;

namespace ACE.Server.WorldObjects
{
    /// <summary>
    /// World Events Battle: the opening preference. For its first <c>battle.armyFirstSeconds</c> after it is placed, a wave
    /// creature goes only for the OTHER army whenever one is in range, and opens up to players afterwards. The creature carries
    /// its spawn time and the window length (plain fields, never weenie properties, never persisted); every decision is made by
    /// the pure rules in <see cref="WorldEventBattleRules"/>.
    ///
    /// Four places ask it: the march pass (<see cref="TryBattleMarch"/>, which also re-aims an AWAKE creature that a player woke
    /// before the first pass, see <see cref="MayBattleMarch"/>), FindNextTarget (<see cref="TrySelectArmyFirstTarget"/>, through
    /// WorldEventHooks) and the alert / attacked sites (<see cref="TryKeepArmyFirstLock"/>, through WorldEventHooks, beside the
    /// duel lock). After the window nothing here acts, and a creature that was never stamped (every non-Battle creature, and the
    /// warlords) reads one double and is done.
    /// </summary>
    partial class Creature
    {
        private double battleArmyFirstSpawnedAt;
        private double battleArmyFirstSeconds;

        /// <summary>The window length stamped at spawn; 0 for every creature that has no opening preference. Any thread.</summary>
        public double BattleArmyFirstSeconds => battleArmyFirstSeconds;

        /// <summary>Starts (or restarts) the opening window: <paramref name="seconds"/> from <paramref name="now"/> (server running time). Seconds of 0 or less stamps nothing.</summary>
        internal void StampBattleArmyFirst(double now, double seconds)
        {
            if (!(seconds > 0) || !double.IsFinite(seconds))
                return;

            battleArmyFirstSpawnedAt = now;
            battleArmyFirstSeconds = seconds;
        }

        /// <summary>True while this army creature is inside its opening window.</summary>
        internal bool InBattleArmyFirstWindow(double now)
            => battleArmyFirstSeconds > 0 && BattleSide != BattleSide.None && WorldEventBattleRules.ArmyFirstActive(now, battleArmyFirstSpawnedAt, battleArmyFirstSeconds);

        /// <summary>
        /// True when <paramref name="target"/> is a creature of the OTHER army that this creature should keep (alive, attackable,
        /// in no duel, inside the chase limit; see <see cref="WorldEventBattleRules.CanHoldArmyTarget"/>).
        /// </summary>
        internal bool HoldsEnemyArmyTarget(Creature target)
        {
            if (target == null || !WorldEventBattleRules.IsEnemyArmy(BattleSide, target.BattleSide))
                return false;

            var distanceSquared = PhysicsObj != null && target.PhysicsObj != null
                ? PhysicsObj.get_distance_sq_to_object(target.PhysicsObj, true)
                : double.PositiveInfinity;

            return WorldEventBattleRules.CanHoldArmyTarget(!target.IsDead && !target.IsDestroyed, target.Attackable,
                target.WorldEventBattleDuel != null, distanceSquared, MaxChaseRangeSq);
        }

        /// <summary>
        /// The march pass's eligibility for this creature (<see cref="WorldEventBattleRules.MayMarch(BattleSide, bool, bool, bool, bool)"/>):
        /// an idle army creature, or an awake one still inside its window that is not on a holdable enemy-army target. Never a
        /// creature in the warlord duel.
        /// </summary>
        internal bool MayBattleMarch()
            => WorldEventBattleRules.MayMarch(BattleSide, WorldEventBattleDuel != null, MonsterState == State.Awake,
                InBattleArmyFirstWindow(Timers.RunningTime), HoldsEnemyArmyTarget(AttackTarget as Creature));

        /// <summary>
        /// FindNextTarget (after the duel hook): inside the window the creature takes the nearest creature of the other army among
        /// its attack targets and nothing else. False (ordinary targeting) outside the window, in a duel, and when no creature of
        /// the other army is a candidate. Pulls the next retarget up to the window's end so the creature opens up to players
        /// promptly. <paramref name="emote"/> false leaves the NewEnemy emote to the caller (WakeUp fires it).
        ///
        /// Reads the visible-target table through its read lock and writes only this creature's own fields (AttackTarget,
        /// NextFindTarget), the same writes AlertMonster makes from a player thread; it never calls AddVisibleTargets. So it is safe
        /// from FindNextTarget (its landblock thread) and from the alert / attacked sites (a player or pet thread).
        /// </summary>
        internal bool TrySelectArmyFirstTarget(bool emote = true)
        {
            var now = Timers.RunningTime;

            if (!InBattleArmyFirstWindow(now) || WorldEventBattleDuel != null || IsDead || IsDestroyed || PhysicsObj == null)
                return false;

            var targets = GetAttackTargets();
            var seen = new List<WorldEventBattleRules.MarchCandidate>(targets.Count);

            // A corpse still on the table is never a pick: the visible-target list is not pruned the instant a creature dies.
            targets.RemoveAll(t => t.IsDead || t.IsDestroyed);

            foreach (var target in targets)
            {
                seen.Add(new WorldEventBattleRules.MarchCandidate(target.BattleSide, target is Player, target.WorldEventBattleDuel != null,
                    PhysicsObj.get_distance_sq_to_object(target.PhysicsObj, true)));
            }

            var i = WorldEventBattleRules.PickArmyFirstTarget(BattleSide, seen, MaxChaseRangeSq);

            if (i < 0)
                return false;

            var best = targets[i];

            if (!ReferenceEquals(AttackTarget, best))
            {
                AttackTarget = best;

                if (emote)
                    EmoteManager.OnNewEnemy(best);
            }

            var end = WorldEventBattleRules.ArmyFirstEnd(battleArmyFirstSpawnedAt, battleArmyFirstSeconds);

            if (NextFindTarget > end)
                NextFindTarget = end;

            return true;
        }

        /// <summary>
        /// The alert / attacked sites (beside <see cref="TryKeepBattleDuelLock"/>): inside the window, a creature that would be
        /// pointed at <paramref name="newTarget"/> (a player, a pet, a creature of no army) stays on the enemy-army creature it
        /// already holds (alive, attackable, in no duel, inside the chase limit), or - when it holds none - takes the nearest
        /// enemy-army creature it can see, and the caller skips its own retarget when this returns true. False outside the
        /// window, in a duel, and when there is no enemy-army creature to hold; the caller then retargets as it always did, which
        /// is also how a held target that has died, left or become a warlord is released. Any thread that reaches those sites.
        /// </summary>
        internal bool TryKeepArmyFirstLock(WorldObject newTarget)
        {
            if (IsDead || IsDestroyed || PhysicsObj == null)
                return false;

            var now = Timers.RunningTime;

            if (!InBattleArmyFirstWindow(now))
                return false;

            var current = AttackTarget as Creature;
            var newSide = (newTarget as Creature)?.BattleSide ?? BattleSide.None;

            if (WorldEventBattleRules.KeepsArmyTarget(true, BattleSide, WorldEventBattleDuel != null,
                    HoldsEnemyArmyTarget(current), current?.BattleSide ?? BattleSide.None, newSide))
            {
                if (MonsterState != State.Awake)
                    WakeUp(alertNearby: false);

                return true;
            }

            // No holdable enemy-army target (an idle creature, or a released one): the newcomer is an army creature (ordinary), or
            // look for one to take. WakeUp fires the NewEnemy emote for an idle creature, so only an awake one emotes here.
            if (WorldEventBattleRules.IsEnemyArmy(BattleSide, newSide) || !TrySelectArmyFirstTarget(emote: MonsterState == State.Awake))
                return false;

            if (MonsterState != State.Awake)
                WakeUp(alertNearby: false);

            return true;
        }
    }
}
