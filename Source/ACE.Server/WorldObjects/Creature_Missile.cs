using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

using ACE.Database;
using ACE.DatLoader;
using ACE.DatLoader.FileTypes;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Server.ClassAbilities;
using ACE.Server.Entity;
using ACE.Server.Entity.Actions;
using ACE.Server.Factories;
using ACE.Server.Managers;
using ACE.Server.MonsterEffects;
using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.Physics;
using ACE.Server.Physics.Extensions;

namespace ACE.Server.WorldObjects
{
    partial class Creature
    {
        public float ReloadMissileAmmo(ActionChain actionChain = null)
        {
            var weapon = GetEquippedMissileWeapon();
            var ammo = GetEquippedAmmo();

            if (weapon == null || ammo == null) return 0.0f;

            var newChain = actionChain == null;
            if (newChain)
                actionChain = new ActionChain();

            var animLength = 0.0f;
            if (weapon.IsAmmoLauncher)
            {
                var animSpeed = GetAnimSpeed();
                //Console.WriteLine($"AnimSpeed: {animSpeed}");

                animLength = EnqueueMotionPersist(actionChain, MotionCommand.Reload, animSpeed);   // start pulling out next arrow
                EnqueueMotionPersist(actionChain, MotionCommand.Ready);    // finish reloading
            }

            // ensure ammo visibility for players
            actionChain.AddAction(this, () =>
            {
                if (CombatMode != CombatMode.Missile)
                    return;

                EnqueueActionBroadcast(p => p.TrackEquippedObject(this, ammo));

                var delayChain = new ActionChain();
                delayChain.AddDelaySeconds(0.001f);     // ensuring this message gets sent after player broadcasts above...
                delayChain.AddAction(this, () =>
                {
                    EnqueueBroadcast(new GameMessageParentEvent(this, ammo, ACE.Entity.Enum.ParentLocation.RightHand, ACE.Entity.Enum.Placement.RightHandCombat));
                });
                delayChain.EnqueueChain();
            });

            if (newChain)
                actionChain.EnqueueChain();

            var animLength2 = Physics.Animation.MotionTable.GetAnimationLength(MotionTableId, CurrentMotionState.Stance, MotionCommand.Reload, MotionCommand.Ready);
            //Console.WriteLine($"AnimLength: {animLength} + {animLength2}");

            return animLength + animLength2;
        }

        // PROTOTYPE: count/damage/spread-angle come from dedicated MultiShot* properties (WorldObject_Weapon.cs),
        // independent of melee's Cleaving. Range is intentionally NOT independently tunable - it always matches
        // the shooter's own current missile range (GetMaxMissileRange), same as the primary shot. The base width
        // stays code-level for now, not per-weapon tunable.
        public const float MultiShotBaseWidth = 1.5f;      // flat radius of the 3D cone near the shooter, in units

        // PROTOTYPE: extra targets must also be within this distance of the PRIMARY target (not just within the
        // shooter's angular cone out to the weapon's own max range) - otherwise a point-blank primary shot could
        // still acquire a sibling clear out near the edge of the weapon's range, which read as a "high arc to the
        // end of range" from a shot that visually only travelled a few feet. This clusters extra hits near where
        // the primary arrow actually lands, while the cone's forward/lateral checks (still measured from the
        // shooter) continue to enforce "never behind the shooter, never outside the weapon's own arc."
        public const float MultiShotTargetProximityRange = 20.0f;   // max distance (units) from the primary target, in full 3D

        /// <summary>
        /// Returns true if a candidate's aim point (see GetAimVelocity for how that point is derived) falls
        /// inside the 3D cone extending from origin along aimDir - the same test GetMultiShotTargets applies
        /// per candidate, factored out so the pure geometry can be unit tested without constructing WorldObjects.
        /// </summary>
        public static bool IsInMultiShotCone(Vector3 origin, Vector3 aimDir, Vector3 candidateAimPoint, float maxRange, float spreadRate)
        {
            var toCandidate = candidateAimPoint - origin;

            // maxRange comes from GetMaxMissileRange, a horizontal-range formula, but here it is compared
            // against the projection onto a possibly tilted 3D aim line - deliberately slightly conservative
            // for elevated candidates. MultiShotTargetProximityRange bounds the practical exposure.
            var forwardDist = Vector3.Dot(toCandidate, aimDir);
            if (forwardDist < 0 || forwardDist > maxRange)
                return false;

            var lateralDist = (toCandidate - forwardDist * aimDir).Length();
            if (lateralDist > MultiShotBaseWidth + forwardDist * spreadRate)
                return false;

            return true;
        }

        /// <summary>
        /// Acquires up to totalTargets additional creatures for a multi-shot missile attack, using a 3D cone
        /// in front of the shooter, aimed along the real 3D aim line to the original target - the same line
        /// GetAimVelocity computes for the cosmetic arrow - rather than the shooter's facing or a flattened
        /// 2D direction. The widened base at the cone's apex avoids the standard cone-apex problem where an
        /// enemy standing close to the shooter but off to the side would otherwise register a large angular
        /// deviation and get incorrectly excluded.
        ///
        /// Unlike GetCleaveTarget, this does not spawn a real flying projectile per extra target - hits are
        /// resolved instantly (same as melee cleave calling DamageTarget directly), specifically so that one
        /// acquired creature standing in front of another can never "block" the other from being hit the way a
        /// physically-simulated projectile could (ProjectileCollisionHelper.OnCollideObject treats a collision
        /// with anything other than a projectile's assigned ProjectileTarget as a miss).
        ///
        /// PROTOTYPE: multi-shot never targets players (PvP exclusion) - see also the primary-target-is-a-player
        /// check in Player_Missile.LaunchMissile, which skips calling this at all in that case.
        /// </summary>
        public List<Creature> GetMultiShotTargets(Creature target, WorldObject weapon, int totalTargets)
        {
            var multiShotTargets = new List<Creature>();

            // the caller decides how many extra arrows there are (weapon count + Multishot class ability
            // rank, stacking); the weapon still shapes the cone via MultiShotSpreadAngle
            if (totalTargets <= 0)
                return multiShotTargets;

            var player = this as Player;

            // same aim origin/destination GetAimVelocity uses for the cosmetic arrow, so the acquisition cone
            // follows the real 3D aim line instead of a flattened 2D direction (this is what let a target far
            // above or below the shooter, with similar XY, slip into a "2D fan" and then visibly get shot
            // straight up by the cosmetic arrow)
            var origin = Location.Pos;
            origin.Z += Height * ProjSpawnHeight;

            var dest = target.Location.Pos;
            dest.Z += target.Height / GetAimHeight(target);

            var aimVector = dest - origin;
            if (aimVector.LengthSquared() < float.Epsilon)
                return multiShotTargets;

            var aimDir = Vector3.Normalize(aimVector);

            var maxRange = GetMultiShotMaxRange();
            var spreadRate = (float)Math.Tan(weapon.MultiShotSpreadAngle * Math.PI / 180.0);

            // sort the shooter's candidates by ascending distance (GetMultiShotCandidates: what this shooter can see)
            var visible = GetMultiShotCandidates();
            visible.Sort(DistanceComparator);

            foreach (var obj in visible)
            {
                // multi-shot skips the original (player-selected) target - it already has its own real projectile
                if (obj.ID == target.PhysicsObj.ID)
                    continue;

                var creature = obj.WeenieObj.WorldObject as Creature;
                if (creature == null || creature.Teleporting || creature.IsDead)
                    continue;

                // PvP exclusion: multi-shot's extra hits never target players
                if (creature is Player)
                    continue;

                if (player != null && player.IsBattlegroundObjectiveRefused(creature))
                    continue;

                if (player != null && player.CheckPKStatusVsTarget(creature, null) != null)
                    continue;

                if (!creature.Attackable && creature.TargetingTactic == TargetingTactic.None || creature.Teleporting)
                    continue;

                if (creature is CombatPet && (player != null || this is CombatPet))
                    continue;

                // Fighting Mules (owner ruling 2026-12-17): a player's extra arrow never goes to a combat mule (see GetCleaveTarget).
                if (FightingMule.RefusesPlayerHarm(this, creature))
                    continue;

                // the shooter's own extra-target rule: a no-op for every creature except a combat pet, which
                // holds its extra arrows to its own target filter (and, for a never-initiates pet, to monsters
                // already engaged with its owner - CombatPet.AcceptsMultiShotExtraTarget)
                if (!AcceptsMultiShotExtraTarget(creature))
                    continue;

                var candidateAimPoint = creature.Location.Pos;
                candidateAimPoint.Z += creature.Height / GetAimHeight(creature);

                if (!IsInMultiShotCone(origin, aimDir, candidateAimPoint, maxRange, spreadRate))
                    continue;

                // must also be near where the primary arrow actually lands, not just somewhere in the cone out
                // to the weapon's full range - see MultiShotTargetProximityRange. Full 3D distance, so a target
                // stacked directly above/below the primary target no longer slips past this check.
                var toPrimaryTarget = creature.Location.Pos - target.Location.Pos;
                if (toPrimaryTarget.Length() > MultiShotTargetProximityRange)
                    continue;

                // Terrain/walls should block a multi-shot hit; other creatures should not (2 enemies in a line
                // should each still get hit). NOT YET VERIFIED: whether IsDirectVisible's underlying physics
                // raycast treats intervening creatures as obstacles the same way it treats geometry - test this
                // explicitly (two enemies in a direct line) once this is running.
                if (!IsDirectVisible(creature))
                    continue;

                multiShotTargets.Add(creature);
                if (multiShotTargets.Count == totalTargets)
                    break;
            }

            return multiShotTargets;
        }

        /// <summary>
        /// Whether <paramref name="creature"/> may take one of this shooter's multi-shot EXTRA arrows, on top of
        /// GetMultiShotTargets' shared filters. True for every creature (so the player path is unchanged);
        /// CombatPet overrides it.
        /// </summary>
        public virtual bool AcceptsMultiShotExtraTarget(Creature creature) => true;

        /// <summary>
        /// The objects GetMultiShotTargets picks extra targets from, before its filters. For a player this is
        /// ObjMaint's VisibleObjects, the same source GetCleaveTarget uses. ObjectMaint maintains VisibleObjects
        /// for players only (PhysicsObj.enter_cell_server runs handle_visible_cells only when IsPlayer), so any
        /// other shooter reads an empty list here. CombatPet overrides this with the list it already targets from.
        /// </summary>
        internal virtual List<PhysicsObj> GetMultiShotCandidates() =>
            PhysicsObj.ObjMaint.GetVisibleObjectsValuesWhere(o => o.WeenieObj.WorldObject != null);

        /// <summary>
        /// One damage multiplier per extra arrow the weapon itself grants: MultiShotCount entries at the
        /// weapon's MultiShotDamageMultiplier, none without the MultiShot flag (MultiShotCount is 0 then).
        /// A player adds its class-ability arrows to this list (Player.AddClassAbilityMissileShots); a pet
        /// fires exactly this.
        /// </summary>
        public static List<float> WeaponMultiShotMultipliers(WorldObject weapon)
        {
            var shotMultipliers = new List<float>();

            if (weapon == null)
                return shotMultipliers;

            for (var i = 0; i < weapon.MultiShotCount; i++)
                shotMultipliers.Add(weapon.MultiShotDamageMultiplier);

            return shotMultipliers;
        }

        /// <summary>
        /// Fires a volley's extra arrows - the shared half of a multi-shot, used by Player.LaunchMissile and
        /// by a combat pet's FireWeaponMultiShot. Acquires up to one secondary target per arrow
        /// (GetMultiShotTargets), then executes MultiShotOverflow's plan: an arrow with a secondary target
        /// flies at it, an arrow with none overflows onto the primary at a third of its multiplier, and every
        /// overflow arrow is dropped when the primary is out of sight (<paramref name="primaryInSight"/>, lazy
        /// so an ordinary shot with no cleave arrows never pays for the sight test).
        ///
        /// Returns the arrows fired, (target, multiplier, isPrimary), so a Double Volley re-fire can repeat
        /// the exact same spread. Fires nothing for an empty multiplier list.
        /// </summary>
        internal List<(Creature target, float mult, bool isPrimary)> FireMultiShotVolley(WorldObject launcher, WorldObject ammo, WorldObject weapon, Creature primary, float projectileSpeed, List<float> shotMultipliers, Func<bool> primaryInSight, bool? volleyPinRoll = null)
        {
            var volleyExtraShots = new List<(Creature target, float mult, bool isPrimary)>();

            if (shotMultipliers == null || shotMultipliers.Count == 0)
                return volleyExtraShots;

            var multiShotTargets = GetMultiShotTargets(primary, weapon, shotMultipliers.Count);

            // An arrow with no secondary target left overflows onto the PRIMARY at one third of its
            // own multiplier, as its own hit (owner ruling; see MultiShotOverflow) - unless the
            // primary is out of sight, when the overflow arrows are dropped.
            foreach (var shot in MultiShotOverflow.Plan(shotMultipliers, multiShotTargets.Count, multiShotTargets.Count >= shotMultipliers.Count || primaryInSight()))
            {
                if (shot.IsOverflow)
                {
                    // the overflow arrow is aimed at the shooter's real target, so it records normally
                    FireMultiShotArrow(launcher, ammo, primary, projectileSpeed, shot.DamageMultiplier, primaryTarget: true, volleyPinRoll: volleyPinRoll);
                    volleyExtraShots.Add((primary, shot.DamageMultiplier, true));
                }
                else
                {
                    var extraTarget = multiShotTargets[shot.ExtraTargetIndex];

                    // extra-target spread is secondary - the shooter aimed at primary, not extraTarget,
                    // so it must not steal the pet's assist target off the real shot target.
                    FireMultiShotArrow(launcher, ammo, extraTarget, projectileSpeed, shot.DamageMultiplier, primaryTarget: false, volleyPinRoll: volleyPinRoll);
                    volleyExtraShots.Add((extraTarget, shot.DamageMultiplier, false));
                }
            }

            return volleyExtraShots;
        }

        /// <summary>
        /// Custom Summons: a combat pet's weapon multi-shot, called from Monster_Missile.LaunchMissile right
        /// after its real arrow. The extra arrows come from the weapon alone (WeaponMultiShotMultipliers - a pet
        /// has no class abilities) and follow the player's overflow rule through FireMultiShotVolley. Never at a
        /// player primary (the same PvP exclusion Player.LaunchMissile applies). No Pinning Shot roll: that is a
        /// player class ability.
        /// </summary>
        internal void FireWeaponMultiShot(WorldObject launcher, WorldObject ammo, WorldObject weapon, Creature primary, float projectileSpeed)
        {
            if (primary == null || primary is Player || !primary.IsAlive)
                return;

            var shotMultipliers = WeaponMultiShotMultipliers(weapon);

            // arrows this shooter grants on top of its weapon's (a mastered fighting mule's one extra arrow); none for every other creature
            AddExtraMultiShotMultipliers(shotMultipliers);

            if (shotMultipliers.Count == 0)
                return;

            bool? primaryInSightCache = null;
            bool PrimaryInSight() => primaryInSightCache ??= IsDirectVisible(primary);

            FireMultiShotVolley(launcher, ammo, weapon, primary, projectileSpeed, shotMultipliers, PrimaryInSight);
        }

        /// <summary>
        /// Extra arrows a combat-pet shooter fires beyond its weapon's MultiShot ones, added to <paramref name="multipliers"/> before the volley
        /// is planned. Nothing for every creature; FightingMule overrides it (mastery, MuleMastery.AddExtraArrows).
        /// </summary>
        internal virtual void AddExtraMultiShotMultipliers(List<float> multipliers) { }

        /// <summary>
        /// Fires one cleave-style multi-shot arrow at a target: spawns the cosmetic projectile and schedules
        /// its delayed DamageTarget so damage lands when the (visual) arrow arrives. Shared by the normal
        /// multi-shot spread and the Double Volley class-ability re-fire. No-op if the projectile can't spawn.
        /// Lifted from Player_Missile (Custom Summons) so a combat pet fires the same arrows; how the arrow's
        /// damage resolves on arrival is ResolveMultiShotArrowImpact, which Player overrides.
        /// </summary>
        protected void FireMultiShotArrow(WorldObject launcher, WorldObject ammo, Creature target, float projectileSpeed, float damageMultiplier, bool primaryTarget = true, bool? volleyPinRoll = null)
        {
            // The cosmetic projectile must be spawned BEFORE damage is calculated, and used as the
            // damageSource - DamageEvent.CalculateDamage classifies CombatType.Missile (and resolves
            // Weapon) purely from damageSource.ProjectileSource/ProjectileLauncher being set, which only
            // a real (even if visual-only) projectile object carries.
            var cosmeticProjectile = LaunchCosmeticMultiShotProjectile(launcher, ammo, target, projectileSpeed, out var flightTime, volleyPinRoll);

            if (cosmeticProjectile == null)
                return;

            var impactChain = new ActionChain();
            impactChain.AddDelaySeconds(flightTime);
            // DamageTarget scales the procs by damageMultiplier too: an extra-target arrow carries its own
            // fraction, while the Double Volley re-fire at the primary target passes 1.0 and so is unscaled.
            impactChain.AddAction(MultiShotImpactActor, () => ResolveMultiShotArrowImpact(target, cosmeticProjectile, damageMultiplier, primaryTarget));
            impactChain.EnqueueChain();
        }

        /// <summary>
        /// Whose action queue a multishot arrow's impact runs on: this shooter, for every creature and player. The
        /// Hunter's Echo overrides it with its owner (CombatPet_HuntersEcho), so its arrows outlive it.
        /// </summary>
        protected virtual IActor MultiShotImpactActor => this;

        /// <summary>
        /// How far a multishot volley looks for extra targets: the shooter's own missile range for every creature and
        /// player. The Hunter's Echo overrides it with its full-radar engage range (CombatPet_HuntersEcho).
        /// </summary>
        protected virtual float GetMultiShotMaxRange() => GetMaxMissileRange();

        /// <summary>
        /// PROTOTYPE: spawns a purely visual arrow flying at an extra multi-shot target, and returns it so the
        /// caller can also use it as the damageSource for DamageTarget (it carries ProjectileSource/ProjectileLauncher/
        /// ProjectileAmmo from LaunchProjectile, which DamageEvent.CalculateDamage requires to correctly resolve
        /// missile combat/weapon - see the call site in LaunchMissile). Damage is NOT resolved by this projectile
        /// colliding - ProjectileTarget is cleared (and IsCosmeticProjectile set) right after creation so
        /// ProjectileCollisionHelper never applies a second, redundant hit or a hit/miss message for it, no matter
        /// what it physically collides with (or fails to). Instead the caller delays its own DamageTarget call by
        /// flightTime, so the extra target takes damage when the (visual) arrow actually arrives, not the instant
        /// it's fired. The physics engine's own homing/target tracking (set inside LaunchProjectile, independent of
        /// the WorldObject-level ProjectileTarget field) still points at the real extraTarget, so the flight itself
        /// looks correct.
        /// </summary>
        private WorldObject LaunchCosmeticMultiShotProjectile(WorldObject launcher, WorldObject ammo, WorldObject extraTarget, float projectileSpeed, out float flightTime, bool? volleyPinRoll = null)
        {
            var aimVelocity = GetAimVelocity(extraTarget, projectileSpeed);
            var aimLevel = GetAimLevel(aimVelocity);

            var localOrigin = GetProjectileSpawnOrigin(ammo.WeenieClassId, aimLevel);

            var velocity = CalculateProjectileVelocity(localOrigin, extraTarget, projectileSpeed, out Vector3 origin, out Quaternion orientation, out flightTime);

            if (velocity == Vector3.Zero)
                return null;

            // volleyPinRoll is this arrow's share of the volley's single Pinning Shot roll; it is passed INTO
            // LaunchProjectile so it is stamped before AddObject, and read at DamageTarget time from
            // DamageEvent.DamageSource (this projectile)
            var cosmeticProjectile = LaunchProjectile(launcher, ammo, extraTarget, origin, orientation, velocity, volleyPinRoll: volleyPinRoll);

            if (cosmeticProjectile == null)
                return null;

            cosmeticProjectile.IsCosmeticProjectile = true;
            cosmeticProjectile.ProjectileTarget = null;

            return cosmeticProjectile;
        }

        /// <summary>
        /// Resolves one multi-shot arrow when its cosmetic projectile arrives. Player overrides this with its
        /// own DamageTarget (PK checks, class abilities, equipment and weapon mods), so the player path is the
        /// call it always was. This default is the non-player shooter - a combat pet - and mirrors what a pet's
        /// real arrow does on collision (ProjectileCollisionHelper's creature-source branch): the damage roll
        /// against the struck creature, scaled by the arrow's fraction (procs take the same fraction, as on the
        /// player path), Dirty Fighting, the faction/foe retaliation hook, and the projectile's on-hit procs.
        ///
        /// THREADING: runs from this shooter's own action queue. The target is written (TakeDamage, procs), so
        /// a target that has moved to another landblock group since the arrow left is skipped - the same guard
        /// ProjectileCollisionHelper applies to procs, applied here to the whole hit.
        /// </summary>
        protected virtual void ResolveMultiShotArrowImpact(Creature target, WorldObject cosmeticProjectile, float damageMultiplier, bool primaryTarget)
        {
            if (IsDead || target == null || !target.IsAlive)
                return;

            if (CurrentLandblock == null || target.CurrentLandblock == null || CurrentLandblock.CurrentLandblockGroup != target.CurrentLandblock.CurrentLandblockGroup)
                return;

            var damageEvent = DamageEvent.CalculateDamage(this, target, cosmeticProjectile);

            if (damageEvent.HasDamage && damageMultiplier != 1.0f)
                damageEvent.Damage *= damageMultiplier;

            damageEvent.StrikeFractionProcMultiplier = damageMultiplier;

            if (damageEvent.HasDamage)
            {
                target.TakeDamage(this, damageEvent.DamageType, damageEvent.Damage, damageEvent.IsCritical, IncomingDamageOrigin.DirectHit);

                if (GetCreatureSkill(Skill.DirtyFighting).AdvancementClass >= SkillAdvancementClass.Trained)
                    FightDirty(target, damageEvent.Weapon);

                cosmeticProjectile.TryProcEquippedItems(this, target, false, cosmeticProjectile.ProjectileLauncher);
            }

            if (!(target is CombatPet))
                MonsterOnAttackMonster(target);
        }

        /// <summary>
        /// Set by ThreadDungeons.CombatTraitGuard.Apply (Threads and World Events run creatures, while their
        /// strip_combat_traits tunable is on): every projectile this creature fires gets the same per-item special-modifier
        /// strip its equipped ammo got at spawn. Runtime only, never persisted; false for every other creature.
        /// </summary>
        public bool StripProjectileCombatTraits { get; set; }

        /// <summary>
        /// Launches a projectile from player to target
        ///
        /// <paramref name="cosmetic"/>: a purely visual projectile (a Reflect return arrow). It is flagged
        /// IsCosmeticProjectile and given no ProjectileTarget BEFORE it is added to the world - a spawn that
        /// overlaps something collides during AddObject itself, so flagging it afterwards leaves a window in
        /// which it is a live, damaging projectile. The physics homing still points at
        /// <paramref name="target"/>, so the flight looks right. The misfire and hit-the-environment chat is
        /// suppressed: the player never fired it.
        /// </summary>
        public WorldObject LaunchProjectile(WorldObject weapon, WorldObject ammo, WorldObject target, Vector3 origin, Quaternion orientation, Vector3 velocity, bool cosmetic = false, bool? volleyPinRoll = null, float damageFraction = 1.0f, bool extraVolleyBall = false)
        {
            var player = this as Player;

            // who hears about a misfire or an environment hit: nobody, for a projectile they did not fire
            var chatPlayer = cosmetic ? null : player;

            if (!velocity.IsValid())
            {
                if (chatPlayer != null)
                    chatPlayer.SendWeenieError(WeenieError.YourAttackMisfired);

                return null;
            }

            var proj = WorldObjectFactory.CreateNewWorldObject(ammo.WeenieClassId);

            // Threads / World Events combat-trait strip (CombatTraitGuard.Apply sets the flag): the projectile is a FRESH copy
            // of the ammo wcid, so the strip on the equipped ammo never reaches it, and ProjectileCollisionHelper fires the
            // projectile's own ProcSpell on impact. Same per-item strip, before the projectile can collide with anything.
            if (StripProjectileCombatTraits)
            {
                ACE.Server.ThreadDungeons.DungeonCreatureNormalizer.StripItemCombatTraits(proj);

                // its damage spells too; a projectile casts nothing, so there is no applied enchantment to take back
                ACE.Server.ThreadDungeons.DungeonCreatureNormalizer.StripItemDamageSpells(proj, ACE.Server.ThreadDungeons.DungeonCreatureNormalizer.LiveSpellStat, null);
            }

            // a monster's thrown weapon in flight is the size of the one in its hand (see ResolveThrownProjectileScale); stamped
            // before AddObject, which builds the physics object from ObjScale
            var matchedScale = ResolveThrownProjectileScale(player != null, ammo.IsThrownWeapon, ammo.ThrownProjectileMatchesHeldScale, ammo.ObjScale);

            if (matchedScale.HasValue)
                proj.ObjScale = matchedScale;

            // one ball of a monster's multishot volley carries its share of the weapon's damage (default 1.0 = unchanged)
            proj.MultiShotDamageFraction = damageFraction;

            // an extra ball's scenery hits are not the shooter's misses (stamped before AddObject, which can collide at once)
            proj.CountsTowardMissileMisses = !extraVolleyBall;

            proj.ProjectileSource = this;
            proj.IsCosmeticProjectile = cosmetic;
            proj.ProjectileTarget = cosmetic ? null : target;

            // stamped before AddObject, for the same reason as the flags above: a spawn that overlaps its
            // target can resolve during the add itself
            proj.ClassAbilityVolleyPinRoll = volleyPinRoll;

            // Hunter's Echo: its owner's shot (hit-line name, accuracy bar) rides every arrow it fires; null for
            // every other shooter, so nothing else reads differently
            proj.HuntersEchoShot = (this as CombatPet)?.HuntersEchoShotStamp;
            proj.HuntersEchoLaunchOrigin = (this as CombatPet)?.HuntersEchoLaunchOriginStamp;

            proj.ProjectileLauncher = weapon;
            proj.ProjectileAmmo = ammo;

            proj.Location = new Position(Location);
            proj.Location.Pos = origin;
            proj.Location.Rotation = orientation;

            SetProjectilePhysicsState(proj, target, velocity);

            var success = LandblockManager.AddObject(proj);

            if (!success || proj.PhysicsObj == null)
            {
                if (!proj.HitMsg)
                {
                    if (chatPlayer != null)
                        chatPlayer.Session.Network.EnqueueSend(new GameMessageSystemChat("Your missile attack hit the environment.", ChatMessageType.Broadcast));
                }

                proj.Destroy();
                return null;
            }

            if (!IsProjectileVisible(proj))
            {
                proj.OnCollideEnvironment();

                proj.Destroy();
                return null;
            }

            var pkStatus = player?.PlayerKillerStatus ?? PlayerKillerStatus.Creature;

            proj.EnqueueBroadcast(new GameMessagePublicUpdatePropertyInt(proj, PropertyInt.PlayerKillerStatus, (int)pkStatus));
            proj.EnqueueBroadcast(new GameMessageScript(proj.Guid, PlayScript.Launch, 0f));

            // detonate point-blank projectiles immediately
            /*var radsum = target.PhysicsObj.GetRadius() + proj.PhysicsObj.GetRadius();
            var dist = Vector3.Distance(origin, dest);
            if (dist < radsum)
            {
                Console.WriteLine($"Point blank");
                proj.OnCollideObject(target);
            }*/

            return proj;
        }

        /// <summary>
        /// The ObjScale a launched projectile is stamped with so a monster's thrown weapon flies at the size it was held at, or null
        /// to leave the projectile at its weenie's own scale (every player shot, every bow or crossbow arrow, every monster whose
        /// held weapon has no scale of its own).
        ///
        /// A projectile is a FRESH copy of the ammo's wcid (LaunchProjectile), so it never inherits what happened to the equipped
        /// copy: World Events multiplies a boss's held items by world_events_boss_scale_multiplier (0.67 by default), and
        /// ScaleWieldedToBody scales them to the body. A thrown weapon is both the held object and the missile, so the ball left the
        /// hand at 0.67 of its own size and flew at 1.0 - the Christmas boss's snowball visibly grew when thrown.
        ///
        /// OPT-IN per weapon (<paramref name="weaponOptsIn"/>, PropertyBool 9111 ThrownProjectileMatchesHeldScale on the ball): the
        /// stamp also changes the projectile's physics sphere, and other scaled throwers (a Hold wave's corrupted creatures, a finale
        /// boss) keep the weenie's own projectile. Pure.
        /// </summary>
        internal static float? ResolveThrownProjectileScale(bool shooterIsPlayer, bool ammoIsThrownWeapon, bool weaponOptsIn, float? heldScale)
        {
            if (shooterIsPlayer || !ammoIsThrownWeapon || !weaponOptsIn || !heldScale.HasValue)
                return null;

            return heldScale;
        }

        /// <summary>One ball of a monster's multishot volley: who it flies at, how far to the side it leaves the hand, how much of the damage it carries.</summary>
        internal readonly struct MonsterMultiShotBall
        {
            /// <summary>Index into the extra-target list, or -1 for the primary target.</summary>
            public readonly int TargetIndex;

            /// <summary>Lateral slot beside the main ball: 0 is the centre, +1 / -1 / +2 / -2 step out to either side.</summary>
            public readonly int LateralSlot;

            public readonly float DamageMultiplier;

            public MonsterMultiShotBall(int targetIndex, int lateralSlot, float damageMultiplier)
            {
                TargetIndex = targetIndex;
                LateralSlot = lateralSlot;
                DamageMultiplier = damageMultiplier;
            }
        }

        /// <summary>
        /// The extra balls of a monster's multishot volley, one per entry of <paramref name="extraMultipliers"/> (the weapon's
        /// MultiShotCount, via WeaponMultiShotMultipliers - the count is ADDITIONAL, the main ball is not in the list). Ball i goes
        /// to the i-th extra target while there are any; a ball with none left is a spread at the primary target, leaving the hand
        /// +1, -1, +2, -2 ... to the side of the main ball so the volley reads as several balls and not one. Every ball is aimed at
        /// its target from its own spawn point, so a spread ball still lands on the primary. Pure.
        /// </summary>
        internal static List<MonsterMultiShotBall> PlanMonsterMultiShot(IReadOnlyList<float> extraMultipliers, int extraTargetsAvailable)
        {
            var balls = new List<MonsterMultiShotBall>();

            if (extraMultipliers == null)
                return balls;

            var spreadIndex = 0;

            for (var i = 0; i < extraMultipliers.Count; i++)
            {
                if (i < extraTargetsAvailable)
                {
                    balls.Add(new MonsterMultiShotBall(i, 0, extraMultipliers[i]));
                    continue;
                }

                // 0 -> +1, 1 -> -1, 2 -> +2, 3 -> -2
                var slot = spreadIndex % 2 == 0 ? spreadIndex / 2 + 1 : -(spreadIndex / 2 + 1);
                spreadIndex++;

                balls.Add(new MonsterMultiShotBall(-1, slot, extraMultipliers[i]));
            }

            return balls;
        }

        /// <summary>
        /// Whether a creature is near enough to take one of a monster volley's extra balls: within MultiShotTargetProximityRange of the
        /// primary target and within the shooter's missile range. Both distances are global (Position.DistanceTo). Pure.
        /// </summary>
        internal static bool IsMonsterMultiShotCandidateInReach(float distanceToPrimary, float distanceFromShooter, float maxRange)
            => distanceToPrimary <= MultiShotTargetProximityRange && distanceFromShooter <= maxRange;

        /// <summary>Metres between neighbouring balls of a volley, in projectile diameters (a ball and a bit of air).</summary>
        internal const float MonsterMultiShotSpacingDiameters = 1.2f;

        /// <summary>
        /// A non-pet monster's weapon multishot (a boss whose thrown weapon carries MultiShot / MultiShotCount, the Christmas boss's
        /// snowball): the extra balls after the real one, from Monster_Missile.LaunchMissile. Each is a REAL projectile at its own target, so
        /// it resolves through ProjectileCollisionHelper like the main ball (evade, reflect, shields, the hit message) and scales to
        /// the weapon's MultiShotDamageMultiplier through the projectile's damage fraction. Extra targets are the monster's own attack
        /// targets near the primary (GetAttackTargets, within MultiShotTargetProximityRange of it and the shooter's missile range, in
        /// the clear); a ball with none left spreads at the primary (PlanMonsterMultiShot). The held ammo is never touched: the volley
        /// makes new projectiles, so the equipped weapon is neither spent nor hidden again (the caller's UpdateAmmoAfterLaunch ran once).
        /// A weapon without the MultiShot flag has no extra balls, so every other monster is unchanged.
        /// </summary>
        internal void FireMonsterWeaponMultiShot(WorldObject launcher, WorldObject ammo, WorldObject weapon, Creature primary, float projectileSpeed)
        {
            if (primary == null || !primary.IsAlive)
                return;

            var extraMultipliers = WeaponMultiShotMultipliers(weapon);

            if (extraMultipliers.Count == 0)
                return;

            var extraTargets = new List<Creature>();
            var maxRange = GetMultiShotMaxRange();

            // the same candidate set the monster's own targeting picks from (Monster_Awareness: tether, then outdoor perimeter)
            var candidates = FilterOutdoorPerimeterTargets(FilterTetheredTargets(GetAttackTargets()));

            // GLOBAL distances (Position.DistanceTo crosses landblocks), nearest to the primary first
            foreach (var candidate in candidates.OrderBy(c => c.Location.DistanceTo(primary.Location)))
            {
                if (extraTargets.Count >= extraMultipliers.Count)
                    break;

                if (candidate == primary || candidate == this || !candidate.IsAlive || candidate.Teleporting)
                    continue;

                if (!IsMonsterMultiShotCandidateInReach(candidate.Location.DistanceTo(primary.Location), candidate.Location.DistanceTo(Location), maxRange))
                    continue;

                if (!IsDirectVisible(candidate))
                    continue;

                extraTargets.Add(candidate);
            }

            var spacing = GetProjectileRadius(ammo.WeenieClassId) * 2.0f * MonsterMultiShotSpacingDiameters;

            foreach (var ball in PlanMonsterMultiShot(extraMultipliers, extraTargets.Count))
            {
                var ballTarget = ball.TargetIndex < 0 ? primary : extraTargets[ball.TargetIndex];

                var aimLevel = GetAimLevel(GetAimVelocity(ballTarget, projectileSpeed));

                var localOrigin = GetProjectileSpawnOrigin(ammo.WeenieClassId, aimLevel);
                localOrigin.X += ball.LateralSlot * spacing;

                var velocity = CalculateProjectileVelocity(localOrigin, ballTarget, projectileSpeed, out var origin, out var orientation, out _);

                LaunchProjectile(launcher, ammo, ballTarget, origin, orientation, velocity, damageFraction: ball.DamageMultiplier, extraVolleyBall: true);
            }
        }

        public const float ProjSpawnHeight = 0.8454f;

        /// <summary>
        /// Returns the origin to spawn the projectile in the attacker local space
        /// </summary>
        public Vector3 GetProjectileSpawnOrigin(uint projectileWcid, MotionCommand motion)
        {
            var attackerRadius = PhysicsObj.GetPhysicsRadius();
            var projectileRadius = GetProjectileRadius(projectileWcid);

            //Console.WriteLine($"{Name} radius: {attackerRadius}");
            //Console.WriteLine($"Projectile {projectileWcid} radius: {projectileRadius}");

            var radsum = attackerRadius * 2.0f + projectileRadius * 2.0f + PhysicsGlobals.EPSILON;

            var origin = new Vector3(0, radsum, 0);

            // rotate by aim angle
            var angle = motion.GetAimAngle().ToRadians();
            var zRotation = Quaternion.CreateFromAxisAngle(Vector3.UnitX, angle);

            origin = Vector3.Transform(origin, zRotation);

            origin.Z += Height * ProjSpawnHeight;

            return origin;
        }

        /// <summary>
        /// Returns the cached physics radius for a projectile wcid
        /// </summary>
        private static float GetProjectileRadius(uint projectileWcid)
        {
            if (ProjectileRadiusCache.TryGetValue(projectileWcid, out var radius))
                return radius;

            var weenie = DatabaseManager.World.GetCachedWeenie(projectileWcid);

            if (weenie == null)
            {
                log.Error($"Creature_Missile.GetProjectileRadius(): couldn't find projectile weenie {projectileWcid}");
                return 0.0f;
            }

            if (!weenie.PropertiesDID.TryGetValue(PropertyDataId.Setup, out var setupId))
            {
                log.Error($"Creature_Missile.GetProjectileRadius(): couldn't find SetupId for {weenie.WeenieClassId} - {weenie.ClassName}");
                return 0.0f;
            }

            var setup = DatManager.PortalDat.ReadFromDat<SetupModel>(setupId);

            if (!weenie.PropertiesFloat.TryGetValue(PropertyFloat.DefaultScale, out var scale))
                scale = 1.0f;

            var result = (float)(setup.Spheres[0].Radius * scale);

            ProjectileRadiusCache.TryAdd(projectileWcid, result);

            return result;
        }

        // lowest value found in data / for starter bows
        public const float DefaultProjectileSpeed = 20.0f;

        public float GetProjectileSpeed()
        {
            var missileLauncher = GetEquippedMissileWeapon();

            var maxVelocity = missileLauncher?.MaximumVelocity ?? DefaultProjectileSpeed;

            if (maxVelocity == 0.0f)
            {
                log.Warn($"{Name}.GetMissileSpeed() - {missileLauncher.Name} ({missileLauncher.Guid}) has speed 0");

                maxVelocity = DefaultProjectileSpeed;
            }

            if (this is Player player && player.GetCharacterOption(CharacterOption.UseFastMissiles))
            {
                maxVelocity *= PropertyManager.GetDouble("fast_missile_modifier").Item;
            }

            // hard cap in physics engine
            maxVelocity = Math.Min(maxVelocity, PhysicsGlobals.MaxVelocity);

            //Console.WriteLine($"MaxVelocity: {maxVelocity}");

            return (float)maxVelocity;
        }

        public Vector3 GetAimVelocity(WorldObject target, float projectileSpeed)
        {
            var crossLandblock = Location.InstancedLandblock != target.Location.InstancedLandblock;

            // eye level -> target point
            var origin = crossLandblock ? Location.ToGlobal(false) : Location.Pos;
            origin.Z += Height * ProjSpawnHeight;

            var dest = crossLandblock ? target.Location.ToGlobal(false) : target.Location.Pos;
            dest.Z += target.Height / GetAimHeight(target);

            var dir = Vector3.Normalize(dest - origin);

            var velocity = GetProjectileVelocity(target, origin, dir, dest, projectileSpeed, out float time);

            return velocity;
        }

        public Vector3 CalculateProjectileVelocity(Vector3 localOrigin, WorldObject target, float projectileSpeed, out Vector3 origin, out Quaternion rotation, out float time)
        {
            var sourceLoc = PhysicsObj.Position.ACEPosition(PhysicsObj.CurInstance);
            var targetLoc = target.PhysicsObj.Position.ACEPosition(target.PhysicsObj.CurInstance);

            var crossLandblock = sourceLoc.InstancedLandblock != targetLoc.InstancedLandblock;

            var startPos = crossLandblock ? sourceLoc.ToGlobal(false) : sourceLoc.Pos;
            var endPos = crossLandblock ? targetLoc.ToGlobal(false) : targetLoc.Pos;

            var dir = Vector3.Normalize(endPos - startPos);

            var angle = Math.Atan2(-dir.X, dir.Y);

            rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, (float)angle);

            origin = sourceLoc.Pos + Vector3.Transform(localOrigin, rotation);

            startPos += Vector3.Transform(localOrigin, rotation);
            endPos.Z += target.Height / GetAimHeight(target);

            var velocity = GetProjectileVelocity(target, startPos, dir, endPos, projectileSpeed, out time);

            return velocity;
        }

        /// <summary>
        /// Updates the ammo count or destroys the ammo after launching the projectile.
        /// </summary>
        /// <param name="ammo">The equipped missile ammo object</param>
        public virtual void UpdateAmmoAfterLaunch(WorldObject ammo)
        {
            // hide previously held ammo
            EnqueueBroadcast(new GameMessagePickupEvent(ammo));

            // monsters have infinite ammo?

            /*if (ammo.StackSize == null || ammo.StackSize <= 1)
            {
                TryUnwieldObjectWithBroadcasting(ammo.Guid, out _, out _);
                ammo.Destroy();
            }
            else
            {
                ammo.SetStackSize(ammo.StackSize - 1);
                EnqueueBroadcast(new GameMessageSetStackSize(ammo));
            }*/
        }

        /// <summary>
        /// Calculates the velocity to launch the projectile from origin to dest
        /// </summary>
        public Vector3 GetProjectileVelocity(WorldObject target, Vector3 origin, Vector3 dir, Vector3 dest, float speed, out float time, bool useGravity = true)
        {
            time = 0.0f;
            Vector3 s0;
            float t0;

            var gravity = useGravity ? -PhysicsGlobals.Gravity : 0.00001f;

            var targetVelocity = target.PhysicsObj.CachedVelocity;

            if (!targetVelocity.Equals(Vector3.Zero))
            {
                if (this is Player player && !player.GetCharacterOption(CharacterOption.LeadMissileTargets))
                {
                    // fall through
                }
                else
                {
                    // use movement quartic solver
                    if (!PropertyManager.GetBool("trajectory_alt_solver").Item)
                    {
                        var numSolutions = Trajectory.solve_ballistic_arc(origin, speed, dest, targetVelocity, gravity, out s0, out _, out time);

                        if (numSolutions > 0)
                            return s0;
                    }
                    else
                        return Trajectory2.CalculateTrajectory(origin, dest, targetVelocity, speed, useGravity);
                }
            }

            // use stationary solver
            if (!PropertyManager.GetBool("trajectory_alt_solver").Item)
            {
                Trajectory.solve_ballistic_arc(origin, speed, dest, gravity, out s0, out _, out t0, out _);

                time = t0;
                return s0;
            }
            else
                return Trajectory2.CalculateTrajectory(origin, dest, Vector3.Zero, speed, useGravity);
        }

        /// <summary>
        /// Sets the physics state for a launched projectile
        /// </summary>
        public void SetProjectilePhysicsState(WorldObject obj, WorldObject target, Vector3 velocity)
        {
            obj.InitPhysicsObj();

            obj.ReportCollisions = true;
            obj.Missile = true;
            obj.AlignPath = true;
            obj.PathClipped = true;
            obj.Ethereal = false;
            obj.IgnoreCollisions = false;

            var pos = obj.Location.Pos;
            var rotation = obj.Location.Rotation;
            obj.PhysicsObj.Position.Frame.Origin = pos;
            obj.PhysicsObj.Position.Frame.Orientation = rotation;

            if (obj.HasMissileFlightPlacement)
                obj.Placement = ACE.Entity.Enum.Placement.MissileFlight;
            else
                obj.Placement = null;

            obj.CurrentMotionState = null;

            obj.PhysicsObj.Velocity = velocity;
            obj.PhysicsObj.ProjectileTarget = target.PhysicsObj;

            // Projectiles with RotationSpeed get omega values and "align path" turned off which
            // creates the nice swirling animation
            if ((obj.RotationSpeed ?? 0) != 0)
            {
                obj.AlignPath = false;
                obj.PhysicsObj.Omega = new Vector3((float)(Math.PI * 2 * obj.RotationSpeed), 0, 0);
            }

            obj.PhysicsObj.set_active(true);
        }

        public Sound GetLaunchMissileSound(WorldObject weapon)
        {
            switch (weapon.DefaultCombatStyle)
            {
                case CombatStyle.Bow:
                    return Sound.BowRelease;
                case CombatStyle.Crossbow:
                    return Sound.CrossbowRelease;
                default:
                    return Sound.ThrownWeaponRelease1;
            }
        }

        public const float MetersToYards = 1.094f;    // 1.09361
        public const float MissileRangeCap = 85.0f / MetersToYards;   // 85 yards = ~77.697 meters w/ ac formula
        public const float DefaultMaxVelocity = 20.0f;    // ?

        public float GetMaxMissileRange()
        {
            var weapon = GetEquippedMissileWeapon();
            var maxVelocity = weapon?.MaximumVelocity ?? DefaultMaxVelocity;

            var missileRange = (float)Math.Pow(maxVelocity, 2.0f) * 0.1020408163265306f;
            //var missileRange = (float)Math.Pow(maxVelocity, 2.0f) * 0.0682547266398198f;

            //var strengthMod = SkillFormula.GetAttributeMod((int)Strength.Current);
            //var maxRange = Math.Min(missileRange * strengthMod, MissileRangeCap);
            var maxRange = Math.Min(missileRange, MissileRangeCap);

            // any kind of other caps for monsters specifically?
            // throwing lugian rocks @ 85 yards seems a bit far...

            //Console.WriteLine($"{Name}.GetMaxMissileRange(): maxVelocity={maxVelocity}, strengthMod={strengthMod}, maxRange={maxRange}");

            // for client display
            /*var maxRangeYards = maxRange * MetersToYards;
            if (maxRangeYards >= 10.0f)
                maxRangeYards -= maxRangeYards % 5.0f;
            else
                maxRangeYards = (float)Math.Ceiling(maxRangeYards);

            Console.WriteLine($"Max range: {maxRange} ({maxRangeYards} yds.)");*/

            return maxRange;
        }

        public static MotionCommand GetAimLevel(Vector3 velocity)
        {
            // get z-angle?
            var zAngle = Vector3.Normalize(velocity).Z * 90.0f;

            var aimLevel = MotionCommand.AimLevel;

            if (zAngle >= 82.5f)
                aimLevel = MotionCommand.AimHigh90;
            else if (zAngle >= 67.5f)
                aimLevel = MotionCommand.AimHigh75;
            else if (zAngle >= 52.5f)
                aimLevel = MotionCommand.AimHigh60;
            else if (zAngle >= 37.5f)
                aimLevel = MotionCommand.AimHigh45;
            else if (zAngle >= 22.5f)
                aimLevel = MotionCommand.AimHigh30;
            else if (zAngle >= 7.5f)
                aimLevel = MotionCommand.AimHigh15;
            else if (zAngle > -7.5f)
                aimLevel = MotionCommand.AimLevel;
            else if (zAngle > -22.5f)
                aimLevel = MotionCommand.AimLow15;
            else if (zAngle > -37.5f)
                aimLevel = MotionCommand.AimLow30;
            else if (zAngle > -52.5f)
                aimLevel = MotionCommand.AimLow45;
            else if (zAngle > -67.5f)
                aimLevel = MotionCommand.AimLow60;
            else if (zAngle > -82.5f)
                aimLevel = MotionCommand.AimLow75;
            else
                aimLevel = MotionCommand.AimLow90;

            //Console.WriteLine($"Z Angle: {aimLevel.GetAimAngle()}");

            return aimLevel;
        }
    }
}
