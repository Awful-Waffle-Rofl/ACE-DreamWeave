using System;

using ACE.Common;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Server.ClassAbilities;
using ACE.Server.ClassAbilities.Abilities;
using ACE.Server.Entity;
using ACE.Server.Entity.Actions;
using ACE.Server.EquipmentMods;
using ACE.Server.KnotLoot;
using ACE.Server.Managers;
using ACE.Server.MonsterEffects;
using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.Pvp.Rules;
using ACE.Server.WeaponMods;
using ACE.Server.WorldObjects.Managers;

namespace ACE.Server.WorldObjects
{
    partial class Player
    {
        // The class-ability avoidance tier (Shield Block + Parry) and the Thorns reflect it can trigger.
        // The roll is resolved in DamageEvent.DoCalculateDamage BEFORE the normal evade roll, so a
        // blocked or parried hit can proc its synergy (Thorns on a block or a parry, Riposte on a parry) while an evaded
        // hit procs nothing - the Vanguard-vs-Rogue fork the design turns on. See ClassAbilityAvoidance for
        // the pure pooling math and SKILL-TABLES-PREVIEW for the trigger matrix.

        /// <summary>
        /// Rolls the pooled Shield Block + Parry avoidance for an incoming attack (players only; call site
        /// gates on class_abilities_enabled). Block needs an equipped shield and applies to any hit type;
        /// Parry applies to melee only. Returns the outcome; None means the attack proceeds to the normal
        /// evade roll.
        /// </summary>
        public ClassAbilityAvoidanceOutcome RollClassAbilityAvoidance(Creature attacker, CombatType combatType)
        {
            if (!PropertyManager.GetBool("class_abilities_enabled").Item)
                return ClassAbilityAvoidanceOutcome.None;

            // hot path (every incoming hit): a player with no class abilities at all pays only a cheap
            // dictionary-count check, never an equipped-item scan
            if (GetClassAbilityCache().Count == 0)
                return ClassAbilityAvoidanceOutcome.None;

            double blockChance = 0.0;
            // check the (O(1)) learned-skill lookup before the equipped-item scan
            if (TryGetClassAbility(ClassAbilityId.ShieldBlock, out var blockRank) && GetEquippedShield() != null)
            {
                // Armor Tinkering is MULTIPLICATIVE on Shield Block's own rank bonus (2026-09-12 overhaul),
                // not an additive rider beside it - so the skill is worth more the more ranks are bought and
                // exactly nothing at rank 0. At zero effective Armor Tinkering the factor is exactly 1.0 and
                // the block chance is bit-identical to rank alone.
                var armorTink = GetClassAbilityAffinityMultiplier(Skill.ArmorTinkering);

                // What class_ability_affinity_chance_cap bounds is the AMOUNT the multiply adds, and the
                // Shield Wall equipment mod is added OUTSIDE that cap - see ShieldBlockAbility.BlockChance
                // for why the placement is load-bearing. Shield Wall is MACHINERY, and ownership is already
                // proven by the TryGetClassAbility(ShieldBlock) gate on this branch, so the plain read is
                // correct here and no GetMachineryEquipmentModValue gate is needed.
                blockChance = ShieldBlockAbility.BlockChance(blockRank,
                    PropertyManager.GetDouble("class_ability_shieldblock_base").Item,
                    PropertyManager.GetDouble("class_ability_shieldblock_step").Item,
                    armorTink,
                    PropertyManager.GetDouble("class_ability_affinity_chance_cap").Item,
                    GetEquippedModValue(EquipmentModId.ShieldWall));
            }

            double parryChance = 0.0;
            if (combatType == CombatType.Melee)
            {
                if (TryGetClassAbility(ClassAbilityId.Parry, out var parryRank))
                {
                    // Deception is MULTIPLICATIVE on Parry's own rank bonus (2026-09-12 overhaul), not an
                    // additive rider beside it. At zero effective Deception the factor is exactly 1.0 and
                    // the parry chance is bit-identical to rank alone. No affinity cap: Parry is not one of
                    // the abilities class_ability_affinity_chance_cap covers, and the pooled avoidance cap
                    // below is its ceiling.
                    var deception = GetClassAbilityAffinityMultiplier(Skill.Deception);

                    parryChance = ParryAbility.ParryChance(parryRank,
                        PropertyManager.GetDouble("class_ability_parry_percent_per_rank").Item,
                        deception);
                }

                // Surefooted fed this same parryChance term until it was retired on 2026-09-12 (class
                // ability overhaul) - its stacking avoidance overlapped Parry inside the same pooled cap.
            }

            if (blockChance <= 0.0 && parryChance <= 0.0)
                return ClassAbilityAvoidanceOutcome.None;

            var cap = PropertyManager.GetDouble("class_ability_avoidance_cap").Item;
            var roll = ThreadSafeRandom.Next(0.0f, 1.0f);

            return ClassAbilityAvoidance.Resolve(blockChance, parryChance, cap, roll);
        }

        /// <summary>
        /// Fires the synergy effects of a blocked or parried hit: Blocked -> Thorns at full strength (the
        /// enemy hit the shield); Parried -> Thorns at full strength AND a Riposte counter (owner decision
        /// 2026-12-17: a parry procs Thorns the same as a block). Sends the player-facing avoidance notice.
        /// A parry used to trigger Thorns scaled while Shield Check existed; that ability was retired on
        /// 2026-09-12 and a parry reflected nothing until the 2026-12-17 ruling. Thorns still needs a shield
        /// (ApplyThornsReflect returns early without one), so a parry with no shield held reflects nothing.
        /// </summary>
        public void OnClassAbilityAttackAvoided(Creature attacker, ClassAbilityAvoidanceOutcome outcome, CombatType combatType)
        {
            if (attacker == null)
                return;

            // a blocked/parried hit skips the normal evade path (OnEvade), so register the attacker here
            // the way OnEvade would have (aggro/retaliation UI)
            SetCurrentAttacker(attacker);

            var damageType = attacker.GetDamageType(false, combatType);
            if (damageType == DamageType.Undef)
                damageType = DamageType.Bludgeon;

            if (outcome == ClassAbilityAvoidanceOutcome.Block)
            {
                SendClassAbilityCombatMessage($"You block {attacker.Name}'s attack with your shield!");

                // A blocked hit is a hit for the cloak spell proc. FLOOR ONLY, by owner ruling: the block
                // returns from the damage calculation before any damage figure exists, so there is no
                // damage_percent to roll on and 0f is passed on purpose. TryProcSpell's chance is therefore
                // max(cloak_min_proc, Cloaked in Power floor) - 0 at the shipped defaults, so only Cloaked in
                // Power wearers (or a raised cloak_min_proc) ever proc off a block. Parry is deliberately
                // excluded.
                //
                // THREE STEPS, IN THIS ORDER (Vanguard pass 2026-11-06): roll the proc, reflect, THEN cast it. A
                // successful roll opens Cloaked in Power's Critical Thorns window and the reflect of this very
                // block must see it open; the cast stays behind the reflect so the proc spell can neither land
                // ahead of Thorns nor kill the attacker before it.
                var blockCloak = EquippedCloak;

                var blockProcRolled = blockCloak != null && Cloak.HasProcSpell(blockCloak)
                    && Cloak.RollSpellProc(this, blockCloak, 0f);

                // blocked hits trigger Thorns at full strength (base behaviour - the enemy hit the shield)
                ApplyThornsReflect(attacker, damageType, 1.0);

                if (blockProcRolled)
                    Cloak.CompleteSpellProc(this, attacker, blockCloak);
            }
            else if (outcome == ClassAbilityAvoidanceOutcome.Parry)
            {
                SendClassAbilityCombatMessage($"You parry {attacker.Name}'s attack!");

                // A parried hit triggers Thorns at full strength, exactly like a block (owner ruling 2026-12-17).
                // Shield Check turned a parry into a SCALED reflect here until it was retired on 2026-09-12; the
                // new call is not that: strength 1.0, same close-range gate, same PvE-only reach (the avoidance
                // roll itself is skipped for a player attacker in DamageEvent), same rounding. The shield
                // requirement inside ApplyThornsReflect is untouched, so a parrier with no shield reflects nothing.
                // Reflect first, then Riposte. A reflect that kills the attacker skips the counter (TriggerRiposte
                // returns for a dead attacker); the counter itself is deferred 0.1 s onto an action chain.
                ApplyThornsReflect(attacker, damageType, 1.0);

                // Riposte turns a parry into a free counter-strike
                TriggerRiposte(attacker);
            }

            // Kinetic Charge (Vanguard T2) counts every attack that REACHED the Vanguard, which by its own
            // description includes one that was blocked or parried. An avoided attack never reaches any of
            // the five damage sites, so this is the ONLY feed for those - the damaging case is counted from
            // the pre-write hook instead, and the two paths are disjoint by construction.
            //
            // Outside the block/parry fork for the same reason Pocket Sand below is: both avoidance kinds
            // count, and neither is worth more than the other here.
            TryBuildKineticChargeFromAvoidedAttack(attacker);

            // Pocket Sand (Rogue T3) fires on ANY avoidance kind, so it sits outside the block/parry fork -
            // a Vanguard-built Rogue gets it off blocks exactly as a dodge-built one gets it off evades.
            TryPocketSand(attacker);
        }

        /// <summary>
        /// Pocket Sand (Rogue T3): on any avoided attack, a chance to blind the attacker - a flat -30 to all
        /// of its attack skills for 20 seconds.
        ///
        /// CALLED FROM THREE PLACES, because "avoidance" has no single choke point in this engine:
        /// Player.OnEvade (the normal evade roll, melee and missile),
        /// <see cref="OnClassAbilityAttackAvoided"/> (a class-ability block or parry, which skips OnEvade
        /// entirely), and WorldObject.TryResistSpell (a resisted spell, which is not a physical attack at
        /// all). Each call site owns its own "was this actually avoided" decision; this method owns
        /// ownership, the roll, and the application, so no site can get the mechanic subtly different.
        ///
        /// THE DEBUFF IS WRITTEN OUTSIDE THE SPELL SYSTEM, through EnchantmentManager.AddClassAbilityDebuff
        /// in a fork-reserved synthetic SpellCategory. That is what makes it stack additively with retail
        /// Dirty Fighting's attack debuff instead of duelling it for one slot - see the ability's doc
        /// comment and SpellCategory_ClassAbility_Base. It borrows DF's spell id purely as the client-facing
        /// identity; no Spell object is constructed and nothing is cast, so it does not depend on the DF
        /// patch dat being installed (FightDirty_ApplyHighAttack, which does cast, bails when it is not).
        ///
        /// Re-proccing REFRESHES the existing entry rather than adding a layer (the primitive keys on
        /// category + spell id), which is why there is no cooldown here.
        /// </summary>
        public void TryPocketSand(Creature attacker)
        {
            if (!PropertyManager.GetBool("class_abilities_enabled").Item)
                return;

            // hot path (every avoided attack): a player with no class abilities at all pays only a cheap
            // dictionary-count check
            if (GetClassAbilityCache().Count == 0)
                return;

            if (attacker == null || attacker is Player || attacker.IsDead)
                return;

            if (!TryGetClassAbility(ClassAbilityId.PocketSand, out var rank))
                return;

            // Deception is MULTIPLICATIVE on Pocket Sand's own rank bonus (2026-09-12 overhaul), not an
            // additive rider beside it. At zero effective Deception the factor is exactly 1.0 and the proc
            // chance is bit-identical to rank alone. class_ability_affinity_chance_cap, passed below, now
            // bounds the AMOUNT the multiply adds rather than a raw skill quotient.
            var deception = GetClassAbilityAffinityMultiplier(Skill.Deception);

            var chance = PocketSandAbility.Chance(rank,
                PropertyManager.GetDouble("class_ability_pocketsand_chance_base").Item,
                PropertyManager.GetDouble("class_ability_pocketsand_chance_step").Item,
                deception,
                PropertyManager.GetDouble("class_ability_affinity_chance_cap").Item);

            if (ThreadSafeRandom.Next(0.0f, 1.0f) > chance)
                return;

            var magnitude = (float)Math.Max(0.0, PropertyManager.GetDouble("class_ability_pocketsand_magnitude").Item);

            if (magnitude <= 0.0f)
                return;

            attacker.EnchantmentManager.AddClassAbilityDebuff(
                (uint)SpellId.DF_Specialized_AttackDebuff,
                PocketSandPowerLevel,
                this,
                // FULLY QUALIFIED on purpose: inside Player, the bare name EnchantmentManager binds to
                // WorldObject's FIELD of that name, not to the type, and the compiler rejects a const read
                // through an instance reference.
                (SpellCategory)Managers.EnchantmentManager.SpellCategory_ClassAbility_PocketSand,
                EnchantmentTypeFlags.Skill | EnchantmentTypeFlags.Additive | EnchantmentTypeFlags.AttackSkills,
                0,
                -magnitude,
                PropertyManager.GetDouble("class_ability_pocketsand_duration_seconds").Item);

            attacker.EnqueueBroadcast(new GameMessageScript(attacker.Guid, PlayScript.DirtyFightingAttackDebuff));

            // The sand puff itself: a raw 0x33 PhysicsScript sent by DataID (opcode 0xF754), which reaches every
            // creature regardless of its own script table. Default 0x330008B2 (a brown two-emitter Splatter
            // burst, 2 x 25 particles at the torso for ~0.6 s) was the owner's pick from the rendered contact
            // sheets in Content/preview/pocket_sand_vfx/ (2026-08-17); 0x33000038 (gold cloud) is the runner-up.
            // Tunable so it can be swapped live; 0 disables the puff and leaves only the DF head marker above.
            var puffScript = (uint)Math.Max(0, PropertyManager.GetLong("class_ability_pocketsand_puff_script").Item);
            if (puffScript != 0)
                attacker.EnqueueBroadcast(new GameMessagePlayScriptId(attacker.Guid, puffScript));

            SendClassAbilityCombatMessage($"You fling sand in {attacker.Name}'s eyes! (-{magnitude:N0} attack skills)");
        }

        /// <summary>
        /// PowerLevel stamped on the Pocket Sand entry. It orders layers WITHIN a spell category, and this
        /// ability is alone in its own synthetic category by construction, so the value never competes with
        /// anything - 1 rather than 0 only so a hand-inspected registry row is obviously not a defaulted
        /// struct.
        /// </summary>
        private const uint PocketSandPowerLevel = 1;

        /// <summary>
        /// Reflects a fraction of the equipped shield's effective armor level (plus the Defensive Weapon weapon
        /// mod's level, since 2026-10-25), plus the shield's Heft, back at the attacker via the
        /// Thorns class ability (and/or the Thorns equipment mod), at strengthMultiplier of full (1.0 for
        /// every trigger today; Shield Check's SCALED parry reflect was retired on 2026-09-12, and a parry has reflected at full strength since 2026-12-17). No-op without
        /// Thorns learned or the mod equipped, without a shield equipped, or when the attacker is out of
        /// range.
        ///
        /// THIS IS THE SINGLE PLACE A THORNS REFLECT HAPPENS, and every trigger reaches it: the physical
        /// incoming-damage hook (ThornsAbility.OnDamageTaken, from Player.TakeDamage - melee, missile), the
        /// rank-0 equipment-mod path (ApplyEquipmentModIncomingDamage), the shield-BLOCK avoidance path
        /// (OnClassAbilityAttackAvoided), the three direct magic sites (ApplyThornsOnMagicHit, from
        /// SpellProjectile.DamageTarget, HandleCastSpell_Boost and HandleCastSpell_Transfer), and a projectile
        /// Reflect bounced (TryReflectProjectile), which never reaches any of the others. A spell hit Reflect's
        /// immunity window blocks to 0 needs no site of its own: the magic sites run after the write either way.
        ///
        /// THE FORMULA (shield weapon mods, Docs/WeaponMods/SHIELDS-DESIGN.md, 2026-11-25). A reflect is an attack made
        /// with the shield: base = ComputeReflectDamage(...) + Heft on the shield; reflect = round(base x strength x the
        /// total Damage Rating mod (Thread Shrine blessing taken out) x the crit multiplier x the Damage Resist Rating
        /// multiplier). It crits while Cloaked in Power's window is open, or on a weapon crit roll with the shield as the
        /// weapon and the Shield skill (10% base, Critical Strike, Crit Rating, Precision, the attacker's crit resist);
        /// a crit multiplies by (1 + the shield's crit damage mod, Crippling Blow raising it) x (1 + Execution), and on a
        /// crit the Damage Rating and Crit Damage Rating mods combine additively (Creature.AdditiveCombine) the way a
        /// weapon crit combines them. The rank-0 equipment-mod path gets every term, since it reaches this same method.
        ///
        /// CLOSE-RANGE PUNISH (user ruling 2026-10-07, mirroring the monster reflect effect's on=hit ruling):
        /// the attacker must be within class_ability_thorns_max_range metres of this player when the hit
        /// lands, measured edge to edge with WorldObject.GetCylinderDistance via the shared
        /// Entity.CloseRangeReflect gate, so a larger monster effectively reaches further. Either side lacking
        /// a PhysicsObj fails closed. The gate sits HERE rather than at each caller so that no trigger - the
        /// block path included - can bypass it; a long-range archer or caster is never answered.
        /// </summary>
        public void ApplyThornsReflect(Creature attacker, DamageType damageType, double strengthMultiplier)
        {
            if (attacker == null || attacker.IsDead || strengthMultiplier <= 0.0)
                return;

            // Thorns equipment mod (STANDALONE): the reflect now runs when the ability is owned OR the mod is
            // present, and the mod is an additive term on the same reflect percentage. The shield requirement
            // is the ability's own condition and is kept for the mod - reflecting a fraction of a shield you
            // are not carrying is meaningless. Every trigger-matrix rule is untouched: this method is still
            // the single place a reflect happens, so blocked and parried hits both reflect at full strength.
            var gearMod = GetEquippedModValue(EquipmentModId.Thorns);

            var owned = TryGetClassAbility(ClassAbilityId.Thorns, out var rank);

            if (!owned && gearMod <= 0.0)
                return;

            // the close-range gate - see the summary. After the ownership checks so a player with neither
            // the ability nor the mod pays nothing for it.
            if (!CloseRangeReflect.IsWithinRange(this, attacker, PropertyManager.GetDouble("class_ability_thorns_max_range").Item))
                return;

            var shield = GetEquippedShield();
            if (shield == null)
                return;

            // Knot loot: Shield of the Rose's armor bonus counts as base shield AL, so Thorns scales off it too.
            var shieldArmorLevel = (shield.GetProperty(PropertyInt.ArmorLevel) ?? 0) + KnotTraitCombat.ShieldArmorBonus(shield, this) + shield.EnchantmentManager.GetArmorMod();

            var percentPerRank = PropertyManager.GetDouble("class_ability_thorns_percent_per_rank").Item;

            var shieldScale = owned
                ? GetClassAbilityScaling(Skill.Shield,
                    PropertyManager.GetDouble("class_ability_thorns_shield_per_trained").Item,
                    PropertyManager.GetDouble("class_ability_thorns_shield_per_spec").Item) * 0.01
                : 0.0;

            // Defensive Weapon (owner ruling 2026-10-25) adds its armor level to the shield's for Thorns, the same
            // level GetShieldMod adds after the Shield-skill cap. Only here, past the shield check above: with no
            // shield equipped Defensive Weapon does NOT enable Thorns. Stance-bound (0 in NonCombat).
            // A standing Runic or Sanguine Ward adds its shield level too (owner ruling 2026-11-05), read here for the
            // same reason: past the shield check, so a ward never enables shieldless Thorns. The pool is read now; a
            // hit whose absorb already drained it reflects without the bonus (accepted).
            var reflectArmorLevel = DefensiveWeaponMath.ThornsArmorLevel(shieldArmorLevel, GetDefensiveWeaponShieldLevel(), GetWardThornsLevel(attacker));

            var baseReflect = ThornsAbility.ComputeReflectDamage(reflectArmorLevel, rank, percentPerRank, shieldScale, gearMod);

            // Heft on the shield (shield weapon mods, 2026-11-25): flat damage added to the base before every multiplier,
            // the way Heft enters a weapon's base damage. Suppression and the master switch zero it inside the read.
            var heft = WeaponModCombat.ReadWeaponOnlyWieldedBy(shield, WeaponModId.Heft, this);

            if (baseReflect == 0 && heft <= 0.0)
                return;

            // the player's TOTAL Damage Rating, from all gear, augs and grants, read WITHOUT the Thread Shrine damage blessing
            // and the Gauntlet Avatar's aura (one blessing-free read, on the Damage Resist Rating precedent below): a blessing
            // is not a rating the player built.
            var damageRatingMod = GetPositiveRatingMod(GetDamageRatingWithoutBlessings());

            // Damage Resist Rating (Vanguard, 2026-11-06): the reflect is scaled by 1 + fraction x the player's
            // TOTAL Damage Resist Rating / 100, the fraction coming from the rank recovered off the granted
            // rating (so suppression, which zeroes the grant, leaves 1.0). This is the single reflect site, so
            // every trigger gets it. GetDamageResistRating() is called with its defaults: no combat type (so no
            // spec-defense bonus, which depends on an attack type this site does not carry) and directDamage
            // true (so a nether DoT's negative term is included, like the plain panel figure). Only read when
            // there is a grant to convert with, so a player without the rating pays one cached read.
            //
            // Thread Shrine mitigation blessing: GetDamageResistRating now carries it too (+25 at 1.25), but it is a
            // damage-taken blessing, not Damage Resist Rating the player built, so it is left out here and never
            // grows the reflect. The Gauntlet Avatar's aura resist rating is left out the same way. Both are skipped inside
            // ONE blessing-free read, never subtracted after it, so the reflect cannot catch a blessing that changed between
            // two reads.
            var drrGrant = GetClassAbilityRating(ClassAbilityId.DamageResistRating);
            var drrMultiplier = drrGrant > 0
                ? RatingAbility.DamageResistRatingThornsMultiplier(drrGrant, GetDamageResistRatingWithoutBlessings())
                : 1.0;

            // A Thorns reflect is an attack made with the shield. It crits when Cloaked in Power's Critical Thorns window
            // is open (opened by the cloak spell proc roll BEFORE the reflect of the very hit that triggered it - see
            // Cloak.RollSpellProc and the call sites), or when the weapon crit roll succeeds: the physical crit pipeline
            // with the SHIELD as the weapon, the Shield skill as the skill and the attacker as the target, so it starts
            // from the 10% default frequency and takes Critical Strike, Crit Rating, Precision and the attacker's crit
            // resist. The window short-circuits, so no draw is taken while it is open. A Thorns crit fires no on-crit
            // procs or class-ability hooks; it only scales this reflect and picks the chat line below.
            var shieldSkill = GetCreatureSkill(Skill.Shield);

            var critical = IsCriticalThornsWindowOpen(Time.GetUnixTime())
                || ThornsAbility.RollsCritical(WorldObject.GetWeaponCriticalChance(shield, this, shieldSkill, attacker), ThornsAbility.CritDraw());

            // on a crit: (1 + the shield's crit damage mod, Crippling Blow raising it) x (1 + Execution on the shield), and
            // the Damage Rating and Crit Damage Rating combine additively (Creature.AdditiveCombine), exactly as a weapon
            // crit combines them in DamageEvent (owner ruling 2026-11-25). Without a crit the Damage Rating mod stands alone.
            var damageRatingMultiplier = ThornsAbility.DamageRatingMultiplier(damageRatingMod, critical, critical ? GetCritDamageRating() : 0);

            var critMultiplier = critical
                ? ThornsAbility.CritDamageMultiplier(WorldObject.GetWeaponCritDamageMod(shield, this, shieldSkill, attacker),
                    WeaponModCombat.ReadWeaponOnlyWieldedBy(shield, WeaponModId.Execution, this))
                : 1.0;

            var reflect = ThornsAbility.ScaleReflect(baseReflect, heft, strengthMultiplier, damageRatingMultiplier, critMultiplier, drrMultiplier);

            if (reflect == 0)
                return;

            attacker.TakeDamage(this, damageType, reflect);

            // null-tolerant only so a session-less player (the unit-test harness) can drive the real reflect;
            // a logged-in player always has both
            if (Session != null && SquelchManager != null && !SquelchManager.Squelches.Contains(attacker, ChatMessageType.CombatSelf))
                Session.Network.EnqueueSend(new GameMessageSystemChat(
                    critical
                        ? $"Your thorns reflect {reflect:N0} points of critical damage back at {attacker.Name}!"
                        : $"Your thorns reflect {reflect:N0} points of damage back at {attacker.Name}!", ChatMessageType.CombatSelf));
        }

        /// <summary>
        /// Thorns on a landed DIRECT magic hit. Called from the three direct magic health-loss sites -
        /// SpellProjectile.DamageTarget, WorldObject_Magic.HandleCastSpell_Boost (Harm) and
        /// HandleCastSpell_Transfer (Drain Health) - each AFTER its health write, the same slot the physical
        /// hook occupies in Player.TakeDamage, so it fires on a killing blow and on a hit mitigated to 0. The
        /// fifth health-loss site, EnchantmentManager.ApplyDamageTick, is a DoT tick with no attacker and is
        /// deliberately not wired: a DoT never triggers Thorns.
        ///
        /// WHY THORNS IS WIRED BY NAME HERE INSTEAD OF THROUGH ApplyIncomingDamageClassAbilities. That
        /// dispatch reaches every IIncomingDamageAbility, and any future handler on it inherits physical-only
        /// tracking (Vengeance rode it until its 2026-10-24 retirement); calling the whole dispatch from a magic
        /// site would silently widen every handler on it.
        /// This method reaches Thorns and nothing else.
        ///
        /// Mirrors the physical path's two calls in Player.TakeDamage: the attacker filter is the one
        /// ApplyIncomingDamageClassAbilities and ApplyEquipmentModIncomingDamage both apply (a live monster
        /// attacker only - never PvP, never self), and the kill switches come with the reads ApplyThornsReflect
        /// already makes (TryGetClassAbility honours class_abilities_enabled, GetEquippedModValue honours
        /// equipment_mods_enabled), so the ability and the rank-0 equipment mod answer a spell exactly as they
        /// answer a sword. The close-range gate is inside ApplyThornsReflect.
        ///
        /// Only a DirectHit origin qualifies - the same split the monster reflect effect draws: an item or
        /// cloak proc, a Cascade hop, a Spell AOE splash and an Echo Cast wisp cast are Secondary and never
        /// trigger Thorns.
        /// </summary>
        public void ApplyThornsOnMagicHit(WorldObject source, DamageType spellDamageType, IncomingDamageOrigin origin)
        {
            if (origin != IncomingDamageOrigin.DirectHit)
                return;

            var attacker = ClassAbilityAttackerFilter.EnemyCreature(source, this);

            if (attacker == null)
                return;

            ApplyThornsReflect(attacker, GetThornsMagicReflectDamageType(spellDamageType), 1.0);
        }

        /// <summary>
        /// The damage type a magic-triggered Thorns reflect deals: the incoming spell's own type when it is a
        /// single physical, elemental or nether type; otherwise (Health, Stamina, Mana, Undef, Base, or a
        /// multi-type mask) Bludgeon, the same Undef fallback OnClassAbilityAttackAvoided uses for a block.
        /// </summary>
        public static DamageType GetThornsMagicReflectDamageType(DamageType spellDamageType)
        {
            var reflectable = spellDamageType & (DamageType.Physical | DamageType.Elemental | DamageType.Nether);

            if (reflectable == spellDamageType && reflectable != DamageType.Undef && !reflectable.IsMultiDamage())
                return reflectable;

            return DamageType.Bludgeon;
        }

        /// <summary>
        /// Riposte: when a hit is parried, counter with a free weapon strike at the rank's damage fraction.
        /// Deferred onto a short action chain so it doesn't re-enter the attacker's in-progress combat
        /// frame; routed through the normal DamageTarget path so Poison Weapon / Acid Proc apply.
        /// </summary>
        private void TriggerRiposte(Creature attacker)
        {
            if (attacker == null || attacker.IsDead)
                return;

            if (!TryGetClassAbility(ClassAbilityId.Riposte, out var rank))
                return;

            // Riposte equipment mod (MACHINERY): +pp on the counter's weapon-damage fraction, unreachable
            // without the ability - the gate above returned. The counter still routes through DamageTarget,
            // so it carries the standalone outgoing mods (Venom, Heavy Blows, ...) exactly like the
            // ability's own counter does.
            var fraction = (float)RiposteAbility.CounterFraction(rank,
                PropertyManager.GetDouble("class_ability_riposte_fraction_base").Item,
                PropertyManager.GetDouble("class_ability_riposte_fraction_step").Item,
                GetEquippedModValue(EquipmentModId.Riposte));

            if (fraction <= 0.0f)
                return;

            var weapon = GetEquippedMeleeWeapon();

            var chain = new ActionChain();
            chain.AddDelaySeconds(0.1);
            chain.AddAction(this, () =>
            {
                if (IsDead || attacker.IsDead)
                    return;

                SendClassAbilityCombatMessage($"You riposte {attacker.Name}!");

                // the counter's swing cost is free (it's a reflex, not a paid swing). The Savage Blows
                // surcharge it used to pay, and the flag save/restore around it, went with that ability's
                // retirement (2026-10-24, Berserker pass).
                //
                // a riposte is a reflex against whoever hit YOU, not a target the player chose, so it must
                // not steal the pet off the player's target.
                //
                // powerBarSwing: false - a counter is not a swing, so the player's bar (stale from the last
                // swing, or the 0.5 default) must not trip the Spellsword full-power upgrade or multiplier.
                DamageTarget(attacker, weapon, fraction, primaryTarget: false, powerBarSwing: false);
            });

            chain.EnqueueChain();
        }

        private void SendClassAbilityCombatMessage(string text)
        {
            Session?.Network.EnqueueSend(new GameMessageSystemChat(text, ChatMessageType.CombatSelf));
        }
    }
}
