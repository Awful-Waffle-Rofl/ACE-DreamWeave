using ACE.Entity.Enum;

namespace ACE.Server.WorldObjects
{
    /// <summary>
    /// Handles pets waking up monsters
    /// </summary>
    partial class CombatPet
    {
        /// <summary>
        /// Wakes up any monsters within the applicable range. A never-initiates pet (CombatPet.NeverInitiates,
        /// Custom Summons: by design, unless the owner has /summonaggro on) wakes nothing: it only joins fights
        /// already in progress. Casters never reach here (Monster_Tick sends them to TickCaster), so a caster starts a
        /// fight only by casting, never by waking.
        /// </summary>
        public void PetCheckMonsters()
        {
            //if (!Attackable) return;

            if (NeverInitiates)
                return;

            var creatures = PhysicsObj.ObjMaint.GetVisibleTargetsValuesOfTypeCreature();

            foreach (var monster in creatures)
            {
                if (monster.IsDead) continue;

                //if (Location.SquaredDistanceTo(monster.Location) <= monster.VisualAwarenessRangeSq)
                if (PhysicsObj.get_distance_sq_to_object(monster.PhysicsObj, true) <= monster.VisualAwarenessRangeSq)
                    PetAlertMonster(monster);
            }
        }

        /// <summary>
        /// Wakes up a monster if it can be alerted
        /// </summary>
        private bool PetAlertMonster(Creature monster)
        {
            if (!monster.Attackable || monster.MonsterState != State.Idle || (monster.Tolerance & PlayerCombatPet_MoveExclude) != 0)
                return false;

            // Drift Tier level gate: a pet whose owner is below a gated creature's level never wakes it by walking past.
            if (monster.RefusesTarget(this))
                return false;

            // if the combat pet's owner belongs to a faction,
            // and the monster also belongs to the same faction, don't aggro the monster?
            if (SameFaction(monster))
            {
                // unless the pet owner or the pet is being retaliated against?
                if (!monster.HasRetaliateTarget(P_PetOwner) && !monster.HasRetaliateTarget(this))
                    return false;

                monster.AddRetaliateTarget(this);
            }

            // WaffleACE fork, World Events Battle: a boss in its opening duel stays on its rival, whoever walks past.
            if (ACE.Server.WorldEvents.WorldEventHooks.KeepsBattleDuelLock(monster, this))
                return true;

            // WaffleACE fork, World Events Battle: an army creature in its opening seconds stays on the other army.
            if (ACE.Server.WorldEvents.WorldEventHooks.KeepsBattleArmyFirstLock(monster, this))
                return true;

            monster.AttackTarget = this;
            monster.WakeUp();

            return true;
        }

        /// <summary>
        /// Called when a combat pet attacks a monster
        /// </summary>
        public void PetOnAttackMonster(Creature monster)
        {
            /*Console.WriteLine($"{Name}.PetOnAttackMonster({monster.Name})");
            Console.WriteLine($"Attackable: {monster.Attackable}");
            Console.WriteLine($"Tolerance: {monster.Tolerance}");*/

            // faction mobs will retaliate against combat pets belonging to the same faction
            if (monster.SameFaction(this))
                monster.AddRetaliateTarget(this);

            // Balance Trials start grace: the creature the pet attacked (only it) wakes now through the retaliation below.
            if (monster.P_TrialHoldUntil != 0.0)
                monster.BreakTrialHold();

            // WaffleACE fork, World Events Battle: a boss in its opening duel stays on its rival, whoever hits it.
            if (ACE.Server.WorldEvents.WorldEventHooks.KeepsBattleDuelLock(monster, this))
                return;

            // WaffleACE fork, World Events Battle: an army creature in its opening seconds stays on the other army.
            if (ACE.Server.WorldEvents.WorldEventHooks.KeepsBattleArmyFirstLock(monster, this))
                return;

            if (monster.MonsterState == State.Idle && (monster.Tolerance & PlayerCombatPet_RetaliateExclude) == 0)
            {
                monster.AttackTarget = this;
                monster.WakeUp();
            }
        }
    }
}
