using System;
using System.Numerics;

using ACE.Entity.Enum;
using ACE.Server.ClassAbilities;
using ACE.Server.Entity;
using ACE.Server.Entity.Actions;
using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.Physics.Animation;

namespace ACE.Server.WorldObjects
{
    partial class Creature
    {
        /// <summary>
        /// The delay between missile attacks (todo: find actual value)
        /// </summary>
        public const float MissileDelay = 1.0f;

        /// <summary>
        /// Returns TRUE if monster has physical ranged attacks
        /// </summary>
        public new bool IsRanged => GetEquippedMissileWeapon() != null;

        /// <summary>
        /// Starts a monster missile attack
        /// </summary>
        public void RangeAttack()
        {
            var target = AttackTarget as Creature;

            if (target == null || !target.IsAlive)
            {
                FindNextTarget();
                return;
            }

            var weapon = GetEquippedMissileWeapon();
            var ammo = GetEquippedAmmo();

            if (weapon == null || weapon.IsAmmoLauncher && ammo == null) return;

            // simulate accuracy bar / allow client rotate to fully complete
            var actionChain = new ActionChain();
            //IsTurning = true;
            //actionChain.AddDelaySeconds(0.5f);

            // do missile attack
            actionChain.AddAction(this, LaunchMissile);
            actionChain.EnqueueChain();
        }

        /// <summary>
        /// Launches a missile attack from monster to target
        /// </summary>
        public void LaunchMissile()
        {
            //IsTurning = false;

            // Elemental Proficiency Bludgeon stun: no missile attack starts while stunned
            if (IsClassAbilityStunned) return;

            var weapon = GetEquippedMissileWeapon();
            if (weapon == null || AttackTarget == null) return;

            var ammo = weapon.IsAmmoLauncher ? GetEquippedAmmo() : weapon;
            if (ammo == null) return;

            var launcher = GetEquippedMissileLauncher();

            /*if (!IsDirectVisible(AttackTarget))
            {
                // ensure direct line of sight
                //NextAttackTime = Timers.RunningTime + 1.0f;
                SwitchToMeleeAttack();
                return;
            }*/
            if (SwitchWeaponsPending)
            {
                NextAttackTime = Timers.RunningTime + 1.0f;
                return;
            }

            // should this be called each launch?
            AttackHeight = ChooseAttackHeight();

            var dist = GetDistanceToTarget();
            //Console.WriteLine("RangeAttack: " + dist);

            if (DebugMove)
                Console.WriteLine($"[{Timers.RunningTime}] - {Name} ({Guid}) - LaunchMissile");

            var projectileSpeed = GetProjectileSpeed();

            // get z-angle for aim motion
            var aimVelocity = GetAimVelocity(AttackTarget, projectileSpeed);

            var aimLevel = GetAimLevel(aimVelocity);

            // calculate projectile spawn pos and velocity
            var localOrigin = GetProjectileSpawnOrigin(ammo.WeenieClassId, aimLevel);

            var velocity = CalculateProjectileVelocity(localOrigin, AttackTarget, projectileSpeed, out Vector3 origin, out Quaternion orientation, out _);

            //Console.WriteLine($"Velocity: {velocity}");

            // launch animation
            var actionChain = new ActionChain();
            var launchTime = EnqueueMotion(actionChain, aimLevel);
            //Console.WriteLine("LaunchTime: " + launchTime);

            // launch projectile
            actionChain.AddAction(this, () =>
            {
                // Elemental Proficiency Bludgeon stun: a shot winding up when the stun landed is never fired
                if (IsDead || IsClassAbilityStunned) return;

                // read once: the extra arrows below must fly at the same target as the real one
                var target = AttackTarget;

                // Custom Summons: a never-initiates pet holds fire when its target dropped out of combat during
                // the wind-up (went Return, fell asleep) - the arrow would wake it (CombatPet.MayLooseAt)
                if (this is CombatPet shooter && !shooter.MayLooseAt(target))
                    return;

                // Hunter's Echo (Archer T3): its volley is its OWNER's - the owner's launcher and ammo, the owner's
                // Multishot arrows, one Pinning Shot roll, every arrow resolved through the owner's DamageTarget
                // (CombatPet.FireHuntersEchoVolley). Taken BEFORE the self-procs below and returning: an Echo shot
                // rolls no item proc and spends no ammo.
                if (this is CombatPet echoShooter && echoShooter.IsHuntersEcho)
                {
                    if (target is Creature echoPrimary)
                    {
                        EnqueueBroadcast(new GameMessageSound(Guid, GetLaunchMissileSound(weapon), 1.0f));
                        echoShooter.FireHuntersEchoVolley(echoPrimary, projectileSpeed);
                    }

                    return;
                }

                // handle self-procs
                TryProcEquippedItems(this, this, true, weapon);

                var sound = GetLaunchMissileSound(weapon);
                EnqueueBroadcast(new GameMessageSound(Guid, sound, 1.0f));

                // TODO: monster stamina usage

                if (target != null)
                {
                    var projectile = LaunchProjectile(launcher, ammo, target, origin, orientation, velocity);
                    UpdateAmmoAfterLaunch(ammo);

                    // Custom Summons: a combat pet whose missile weapon carries MultiShot fires its extra arrows
                    // the way a player does (Creature.FireWeaponMultiShot). Pets only - a monster never shoots a
                    // fan of arrows, whatever its weapon says. A no-op for a weapon without the flag.
                    if (projectile != null && this is CombatPet && target is Creature primary)
                        FireWeaponMultiShot(launcher, ammo, weapon, primary, projectileSpeed);
                    // Any other monster: a weapon that carries MultiShot (a boss's thrown snowball) sends its extra balls as real
                    // projectiles of their own. A no-op for a weapon without the flag.
                    else if (projectile != null && !(this is CombatPet) && target is Creature monsterPrimary)
                        FireMonsterWeaponMultiShot(launcher, ammo, weapon, monsterPrimary, projectileSpeed);
                }
            });

            // will ammo be depleted?
            /*if (ammo.StackSize == null || ammo.StackSize <= 1)
            {
                // compare monsters: lugianmontokrenegade /  sclavusse / zombielichtowerarcher
                actionChain.EnqueueChain();
                NextMoveTime = NextAttackTime = Timers.RunningTime + launchTime + MissileDelay;
                return;
            }*/

            // Hunter's Echo: it reloads and cycles at its OWNER's shot (CombatPet.HuntersEchoShotStamp), not at its own
            // Quickness and the monster post-shot delay. Null for every other creature, which keeps both below.
            var echoShot = (this as CombatPet)?.HuntersEchoShotStamp;

            // reload animation
            var animSpeed = echoShot != null ? echoShot.AnimSpeed : GetAnimSpeed();
            var reloadTime = EnqueueMotion(actionChain, MotionCommand.Reload, animSpeed);
            //Console.WriteLine("ReloadTime: " + reloadTime);

            // reset for next projectile
            var readyTime = EnqueueMotion(actionChain, MotionCommand.Ready);

            var linkAnim = reloadTime > 0 ? MotionCommand.Reload : aimLevel;

            var linkTime = MotionTable.GetAnimationLength(MotionTableId, CurrentMotionState.Stance, linkAnim, MotionCommand.Ready);

            if (weapon.IsThrownWeapon)
            {
                if (reloadTime > 0)
                {
                    actionChain.EnqueueChain();
                    actionChain = new ActionChain();
                }

                actionChain.AddDelaySeconds(linkTime);
            }

            //log.Info($"{Name}.Reload time: launchTime({launchTime}) + reloadTime({reloadTime}) + linkTime({linkTime})");

            actionChain.AddAction(this, () => EnqueueBroadcast(new GameMessageParentEvent(this, ammo,
                ACE.Entity.Enum.ParentLocation.RightHand, ACE.Entity.Enum.Placement.RightHandCombat)));

            actionChain.EnqueueChain();

            PrevAttackTime = Timers.RunningTime;

            // Hunter's Echo: the player's repeat-attack cycle at the owner's bar (HuntersEchoMath.ShotCycleSeconds)
            if (echoShot != null)
            {
                NextMoveTime = NextAttackTime = PrevAttackTime + HuntersEchoMath.ShotCycleSeconds(launchTime, reloadTime, readyTime, linkTime, echoShot.AccuracyLevel);
                return;
            }

            var timeOffset = launchTime + reloadTime + linkTime;

            // Weakened Blood slow: the reload animation above is already slowed through GetAnimSpeed; the
            // fixed post-shot delay is a duration, so it stretches by the same factor (unchanged when unslowed)
            NextMoveTime = NextAttackTime = PrevAttackTime + timeOffset + ScaleWeakenedBloodSlowDuration(MissileDelay);
        }

        /// <summary>
        /// Returns missile base damage from a monster attack
        /// </summary>
        public BaseDamageMod GetMissileDamage()
        {
            // FIXME: use actual projectile, instead of currently equipped ammo
            var ammo = GetMissileAmmo();

            return ammo.GetDamageMod(this);
        }

        // reset between targets?
        public int MonsterProjectile_OnCollideEnvironment_Counter;

        public void MonsterProjectile_OnCollideEnvironment()
        {
            //Console.WriteLine($"{Name}.MonsterProjectile_OnCollideEnvironment()");
            MonsterProjectile_OnCollideEnvironment_Counter++;

            // chance of switching to melee, or static counter in retail?
            /*var rng = ThreadSafeRandom.Next(1, 3);
            if (rng == 3)
                SwitchToMeleeAttack();*/

            var style = AiAllowedCombatStyle;

            // mobility is only read for a StubbornMissile creature
            switch (DecideMissileRangeAction(MissileRangeTrigger.EnvironmentHit, style, style == CombatStyle.StubbornMissile && MayWalkTowardTarget, 0f, 0f, MonsterProjectile_OnCollideEnvironment_Counter))
            {
                case MissileRangeAction.SwitchToMelee:
                    TrySwitchToMeleeAttack();
                    break;

                case MissileRangeAction.Approach:
                    // StubbornMissile never switches: it steps toward its target instead (the tick starts the walk) and starts
                    // counting again
                    MonsterProjectile_OnCollideEnvironment_Counter = 0;
                    StubbornMissileRepositionTarget = AttackTarget?.Guid.Full ?? 0u;
                    StubbornMissileRepositionPending = true;
                    break;
            }
        }

        public bool SwitchWeaponsPending;

        public void TrySwitchToMeleeAttack()
        {
            // 24139 - Invisible Assailant never switches to melee?
            if (AiAllowedCombatStyle == CombatStyle.StubbornMissile || Visibility) return;

            SwitchWeaponsPending = true;

            if (NextMoveTime > Timers.RunningTime)
            {
                var actionChain = new ActionChain();
                actionChain.AddDelaySeconds(NextMoveTime - Timers.RunningTime);
                actionChain.AddAction(this, () => SwitchToMeleeAttack());
                actionChain.EnqueueChain();
            }
            else
                SwitchToMeleeAttack();
        }

        public void SwitchToMeleeAttack()
        {
            if (IsDead) return;

            var weapon = GetEquippedMissileWeapon();
            var ammo = GetEquippedAmmo();

            if (weapon == null && ammo == null)
                return;

            var actionChain = new ActionChain();

            EnqueueMotion_Force(actionChain, MotionStance.NonCombat, MotionCommand.Ready, (MotionCommand)CurrentMotionState.Stance);

            EnqueueMotion_Force(actionChain, MotionStance.HandCombat, MotionCommand.Ready, MotionCommand.NonCombat);

            actionChain.AddAction(this, () =>
            {
                if (IsDead) return;

                // actually destroys the missile weapon + ammo here,
                // to ensure they can't be re-selected from inventory
                if (weapon != null)
                {
                    TryUnwieldObjectWithBroadcasting(weapon.Guid, out _, out _);
                    weapon.Destroy();
                }

                if (ammo != null)
                {
                    TryUnwieldObjectWithBroadcasting(ammo.Guid, out _, out _);
                    ammo.Destroy();
                }

                EquipInventoryItems(true);

                var innerChain = new ActionChain();

                EnqueueMotion_Force(innerChain, MotionStance.NonCombat, MotionCommand.Ready, (MotionCommand)CurrentMotionState.Stance);

                innerChain.AddAction(this, () =>
                {
                    if (IsDead) return;

                    //DoAttackStance();

                    // inlined DoAttackStance() / slightly modified -- do not rely on SetCombatMode() for stance swapping time in 1 action,
                    // as it doesn't support that anymore

                    var newStanceTime = SetCombatMode(CombatMode.Melee);

                    NextMoveTime = NextAttackTime = Timers.RunningTime + newStanceTime;

                    // the same (Weakened Blood slow-scaled) delay NextMagicAttackTime adds back, so the magic
                    // gate still opens exactly at NextMoveTime
                    PrevAttackTime = NextMoveTime - GetWeakenedBloodScaledMagicDelay();

                    PhysicsObj.StartTimer();

                    // end inline

                    ResetAttack();

                    SwitchWeaponsPending = false;

                    // this is an unfortunate hack to fix the following scenario:

                    // since this function can be called at any point in time now,
                    // including when LaunchMissile -> EnqueueMotion is in the middle of an action queue,
                    // CurrentMotionState.Stance can get reset to the previous combat stance if that happens

                    var newStance = CurrentMotionState.Stance;

                    var swapChain = new ActionChain();
                    swapChain.AddDelaySeconds(2.0f);
                    swapChain.AddAction(this, () => CurrentMotionState.Stance = newStance);
                    swapChain.EnqueueChain();

                });
                innerChain.EnqueueChain();
            });
            actionChain.EnqueueChain();
        }
    }
}
