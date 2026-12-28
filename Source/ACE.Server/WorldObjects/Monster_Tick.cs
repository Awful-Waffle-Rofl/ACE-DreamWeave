using System;
using System.Diagnostics;

using ACE.Entity.Enum;
using ACE.Server.WorldEvents;

namespace ACE.Server.WorldObjects
{
    partial class Creature
    {
        protected const double monsterTickInterval = 0.2;

        public double NextMonsterTickTime;

        private bool firstUpdate = true;

        /// <summary>
        /// Primary dispatch for monster think
        /// </summary>
        public void Monster_Tick(double currentUnixTime)
        {
            if (IsChessPiece && this is GamePiece gamePiece)
            {
                // faster than vtable?
                gamePiece.Tick(currentUnixTime);
                return;
            }

            if (IsPassivePet && this is Pet pet)
            {
                pet.Tick(currentUnixTime);
                return;
            }

            NextMonsterTickTime = currentUnixTime + monsterTickInterval;

            // Pinning Shot's post-pin movement slow (WaffleACE): restore full speed the moment the window
            // closes. BEFORE the !IsAwake return on purpose - a creature that went to sleep mid-slow must still
            // clear the state, or it would wake up slowed with no timer left to end it.
            //
            // HOT PATH: every creature in every non-dormant landblock, every 0.2s. The guard is one double
            // compare for the overwhelmingly common unslowed case, and nothing else belongs inside it - in
            // particular no PropertyManager read; the factor was resolved once, at pin time.
            if (ClassAbilityMoveSlowUntil != 0.0)
                TickClassAbilityMoveSlow();

            // Balance Trials start grace (Creature_Trial.cs): when a wave-0 hold runs out, a creature still asleep runs the spawn
            // scan again (CheckTargets_Inner, without its 0.75 s spawn delay), so it acquires exactly as it would have at spawn.
            // While held it falls through to the !IsAwake return below, since WakeUp refused every wake. One double compare
            // for every creature that is not held.
            if (P_TrialHoldUntil != 0.0 && TrialHoldExpired(ACE.Server.BalanceTrials.TrialManager.Now()) && !IsAwake && !IsDead && MonsterState == State.Idle && !SpawnScanExcluded)
                CheckTargets_Inner();

            // Hunter's Echo (Archer T3, CombatPet_HuntersEcho): its whole think is its own, and it is taken BEFORE the
            // !IsAwake return so the Echo's end-of-life and owner checks run whatever its awake state. It never reaches
            // HandleFindTarget, the pet follow/assist branches or the movement below: it stands where it was placed,
            // turns to face its target and shoots. One type test for every other creature.
            if (this is CombatPet huntersEcho && huntersEcho.IsHuntersEcho)
            {
                if (IsDead) return;

                if (firstUpdate)
                {
                    if (CurrentMotionState.Stance == MotionStance.NonCombat)
                        DoAttackStance();

                    if (IsAnimating)
                    {
                        PhysicsObj.update_object(Location.Instance);
                        return;
                    }

                    firstUpdate = false;
                }

                huntersEcho.TickHuntersEcho();
                return;
            }

            // Fighting Mules: the combat mule has no Lifespan and is not in a pet slot, so its own end-of-life check (owner gone, dead
            // or portaling, out of leash, in a peaceful or refused area) runs here, once a second, ahead of everything else. It then
            // thinks as an ordinary combat pet. One type test for every other creature.
            if (this is FightingMule fightingMule && fightingMule.TickLifetime(currentUnixTime))
                return;

            // StubbornMissile: a walk-in or pending reposition that no longer applies (new target, Sleep, Return, a spell) ends here, before
            // any early return below; two bool reads for every other creature
            if (stubbornApproaching || StubbornMissileRepositionPending)
                ExpireStubbornMissileState();

            if (!IsAwake)
            {
                if (MonsterState == State.Return)
                    MonsterState = State.Idle;

                if (IsFactionMob || HasFoeType)
                    FactionMob_CheckMonsters();

                return;
            }

            if (IsDead) return;

            // WaffleACE World Events: an objective creature (Rift, Element Portal pillar - PropertyBool 9026
            // WorldEventObjective) is a stationary HP sink. It is Attackable so players can hit it, which makes
            // IsMonster true and lets an attack wake it, but it must never think: no target search, no movement,
            // no attack, no emote-driven turn. TargetingTactic None does NOT achieve that (Monster_Awareness
            // substitutes Random|TopDamager for None), so this is the single place the rule is enforced.
            if (WorldEventHooks.SkipsMonsterTick(this)) return;

            // World events sky-drop (WaffleACE, WP-17): a creature still falling in from a world-event sky
            // spawn does nothing at all - no target search, no movement, no attack. Returning HERE rather
            // than later is deliberate: the Sleep() below would clear IsAwake and, without
            // WorldObject_Tick's matching rule, park the creature in mid-air. Creature.OnSkyDropLanded
            // clears the flag once it is down, and the next tick proceeds normally.
            //
            // A dropping creature is normally still ASLEEP and has already returned at the !IsAwake block
            // above; this covers the case where a player woke it by attacking it in the air.
            if (WorldEventHooks.IsSkyDropping(this)) return;

            // WP-17: the first tick after a landing. The physics tick that landed it woke it and raised
            // this flag but deliberately did NOT acquire a target there - see Creature.CompleteSkyDropAcquire
            // for why that call cannot be made from inside UpdateObjectPhysics. From here on this creature
            // is an ordinary monster.
            WorldEventHooks.CompleteSkyDropAcquire(this);

            if (EmoteManager.IsBusy) return;

            // Elemental Proficiency Bludgeon stun (Creature_ClassAbilityStun): a stunned monster does no normal
            // AI at all this tick - no target search, no movement, no turn, no attack start. Placed AFTER every
            // non-AI step above (the slow restore, faction checks, world-event hooks) so none of those stop,
            // and scripted abilities are not driven from here at all. One double compare when not stunned.
            if (IsClassAbilityStunned) return;

            HandleFindTarget();

            CheckMissHome();    // tickrate?

            // Custom Summons caster pet: its own branch, taken whether or not it holds a target (it heals and buffs
            // its owner with no enemy in sight). It never reaches the attack branch below, so it never melees and
            // never takes GetNextAttackType's melee fallback, and it skips PetCombatTick (by design,
            // unless the owner has /summonaggro on, casters start fights only by casting; they do not wake monsters,
            // and they have no taunt pulse).
            if (this is CombatPet casterPet && casterPet.RunsCasterBrain && MonsterState != State.Return)
            {
                if (firstUpdate)
                {
                    if (CurrentMotionState.Stance == MotionStance.NonCombat)
                        DoAttackStance();

                    if (IsAnimating)
                    {
                        PhysicsObj.update_object(Location.Instance);
                        return;
                    }

                    firstUpdate = false;
                }

                casterPet.TickCaster();
                return;
            }

            if (AttackTarget == null && MonsterState != State.Return)
            {
                // a combat pet with nothing to fight runs back to its owner (CombatPet_Follow) instead of standing
                // where its last fight ended - CombatPet.Sleep() is a no-op, so this branch used to do nothing for
                // pets. Every other creature goes to sleep as before.
                if (this is CombatPet idlePet)
                    idlePet.TickFollowOwner();
                else
                    Sleep();

                return;
            }

            if (MonsterState == State.Return)
            {
                Movement();
                return;
            }

            var combatPet = this as CombatPet;

            var creatureTarget = AttackTarget as Creature;

            // Drift Tier level gate backstop: a target the gate refuses (possible only after MinPlayerTargetLevel is raised on a
            // live creature) is dropped before the next swing, the same as a dead or lost one. False for every ungated creature.
            if (creatureTarget != null && (creatureTarget.IsDead || (combatPet == null && !IsVisibleTarget(creatureTarget)) || LevelGateDropsCurrentTarget()))
            {
                FindNextTarget();
                return;
            }

            if (firstUpdate)
            {
                if (CurrentMotionState.Stance == MotionStance.NonCombat && !StaysInPeace)
                    DoAttackStance();

                if (IsAnimating)
                {
                    //PhysicsObj.ShowPendingMotions();
                    PhysicsObj.update_object(Location.Instance);
                    return;
                }

                firstUpdate = false;
            }

            // select a new weapon if missile launcher is out of ammo
            var weapon = GetEquippedWeapon();
            /*if (weapon != null && weapon.IsAmmoLauncher)
            {
                var ammo = GetEquippedAmmo();
                if (ammo == null)
                    SwitchToMeleeAttack();
            }*/

            if (weapon == null && CurrentAttack != null && CurrentAttack == CombatType.Missile)
            {
                EquipInventoryItems(true);
                DoAttackStance();
                CurrentAttack = null;
            }

            // decide current type of attack
            // (Monster_Combat.TrySelectNextAttack: false only for an AiCastOnly monster with no cast this tick)
            if (CurrentAttack == null)
            {
                if (!TrySelectNextAttack())
                    return;

                //if (CurrentAttack == AttackType.Magic)
                //MaxRange = MaxMeleeRange;   // FIXME: server position sync
            }

            if (PhysicsObj.IsSticky)
                UpdatePosition(false);

            // get distance to target
            var targetDist = GetDistanceToTarget();

            // World Events Hold: a ranged wave monster keeps its hold distance and attacks from there. One field read for
            // every other creature.
            if (ACE.Server.WorldEvents.WorldEventHooks.TickHoldRangedKeepDistance(this, targetDist))
                return;
            //Console.WriteLine($"{Name} ({Guid}) - Dist: {targetDist}");

            if (CurrentAttack != CombatType.Missile)
            {
                if (targetDist > MaxRange || (!IsFacing(AttackTarget) && !IsSelfCast()))
                {
                    // turn / move towards
                    if (!IsTurning && !IsMoving)
                        StartTurn();
                    else
                        Movement();
                }
                else
                {
                    // perform attack
                    if (AttackReady())
                    {
                        Attack();

                        // the unreachable-target rule: a pet attacking its target has reached it
                        combatPet?.NotifyAttackOnTarget();
                    }
                }
            }
            else
            {
                // StubbornMissile: a walk-in that is under way (target past MaxRange, or the reposition after repeated scenery hits)
                // runs to its end first; one field read for every other creature
                if (TickStubbornMissileApproach(targetDist))
                    return;

                if (IsTurning || IsMoving)
                {
                    Movement();
                    return;
                }

                if (!IsFacing(AttackTarget))
                {
                    StartTurn();
                }
                else
                {
                    // what a missile monster does at this distance is decided in Monster_StubbornMissile.DecideMissileRangeAction
                    var style = AiAllowedCombatStyle;

                    // mobility is only read for a StubbornMissile creature
                    switch (DecideMissileRangeAction(MissileRangeTrigger.Tick, style, style == CombatStyle.StubbornMissile && MayWalkTowardTarget, targetDist, MaxRange, 0))
                    {
                        case MissileRangeAction.KeepShooting:
                            // perform attack
                            if (AttackReady())
                            {
                                Attack();

                                // the unreachable-target rule: a pet attacking its target has reached it
                                combatPet?.NotifyAttackOnTarget();
                            }
                            break;

                        case MissileRangeAction.Approach:
                            StartStubbornMissileApproach(false);
                            break;

                        case MissileRangeAction.SwitchToMelee:
                            // monster switches to melee combat immediately,
                            // if target is beyond max range?

                            // should ranged mobs only get CurrentTargets within MaxRange?
                            //Console.WriteLine($"{Name}.MissileAttack({AttackTarget.Name}): targetDist={targetDist}, MaxRange={MaxRange}, switching to melee");
                            TrySwitchToMeleeAttack();
                            break;

                        // HoldPosition: a StubbornMissile creature that never walks to its target (a pet, an immobile turret) stands,
                        // as it always did
                    }
                }
            }

            // pets drawing aggro (skipped by a never-initiates pet), and a Tank pet's taunt pulse
            if (combatPet != null)
                combatPet.PetCombatTick();
        }
    }
}
