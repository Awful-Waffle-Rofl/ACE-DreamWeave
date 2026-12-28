using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text;

using ACE.Common;
using ACE.Database;
using ACE.DatLoader;
using ACE.DatLoader.FileTypes;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.ClassAbilities;
using ACE.Server.ClassAbilities.Abilities;
using ACE.Server.Entity;
using ACE.Server.EquipmentMods;
using ACE.Server.Factories;
using ACE.Server.Factories.Entity;
using ACE.Server.MonsterEffects.Effects;
using ACE.Server.Network.GameEvent.Events;
using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.Network.Structure;
using ACE.Server.Managers;
using ACE.Server.MonsterEffects;
using ACE.Server.Entity.Actions;
using ACE.Server.Physics;
using ACE.Server.Physics.Extensions;
using ACE.Server.WorldObjects.Managers;
using ACE.Server.Pvp.Rules;
using ACE.Server.Realms;

namespace ACE.Server.WorldObjects
{
    partial class WorldObject
    {
        /// <summary>
        /// Instantly casts a spell for a WorldObject (ie. spell traps)
        /// </summary>
        public void TryCastSpell(Spell spell, WorldObject target, WorldObject itemCaster = null, WorldObject weapon = null, bool isWeaponSpell = false, bool fromProc = false, bool tryResist = true)
        {
            // TODO: look into further normalizing this / caster / weapon

            // verify spell exists in database
            if (spell._spell == null)
            {
                if (target is Player targetPlayer)
                    targetPlayer.Session.Network.EnqueueSend(new GameMessageSystemChat($"{spell.Name} spell not implemented, yet!", ChatMessageType.System));

                return;
            }

            if (spell.IsFellowshipSpell)
            {
                if (target is not Player targetPlayer)
                    return;

                if (targetPlayer.Fellowship == null)
                {
                    // A fellowship spell from a consumable item (e.g. the Platinum Horn of Leadership, a Gem) used with no
                    // fellowship used to do nothing at all. Cast it on the user alone instead, so the item works solo.
                    // Procs, cloaks, emotes, traps and switches still require a fellowship (see ShouldCastFellowshipSolo).
                    if (ShouldCastFellowshipSolo(itemCaster))
                        TryCastSpell_Inner(spell, targetPlayer, itemCaster, weapon, isWeaponSpell, fromProc, tryResist);

                    return;
                }

                var fellows = targetPlayer.Fellowship.GetFellowshipMembers();

                foreach (var fellow in fellows.Values)
                    TryCastSpell_Inner(spell, fellow, itemCaster, weapon, isWeaponSpell, fromProc, tryResist);
            }
            else
                TryCastSpell_Inner(spell, target, itemCaster, weapon, isWeaponSpell, fromProc, tryResist);
        }

        /// <summary>
        /// True when a fellowship spell cast by <paramref name="itemCaster"/> may fall back to casting on the user alone
        /// because they have no fellowship: only the item-use paths (Gem, Food, Vendor). Narrower than "any item caster"
        /// on purpose - weapon/cloak procs, emotes and use-spells also pass an itemCaster, and fellowship spells include hostile ones.
        /// </summary>
        internal static bool ShouldCastFellowshipSolo(WorldObject itemCaster)
            => itemCaster is Gem or Food or Vendor;

        public void TryCastSpell_Inner(Spell spell, WorldObject target, WorldObject itemCaster = null, WorldObject weapon = null, bool isWeaponSpell = false, bool fromProc = false, bool tryResist = true)
        {
            // verify before resist, still consumes source item
            if (spell.MetaSpellType == SpellType.Dispel && !VerifyDispelPKStatus(itemCaster, target))
                return;

            // perform resistance check, if applicable
            if (tryResist && TryResistSpell(target, spell, itemCaster))
                return;

            // Allegiance Gauntlet: a member's beneficial spell on another member or the fighter counts toward a crate.
            ACE.Server.Avatars.Gauntlet.GauntletHooks.OnBeneficialAct(this, target, spell.IsBeneficial);

            // if not resisted, cast spell
            HandleCastSpell(spell, target, itemCaster, weapon, isWeaponSpell, fromProc);
        }

        /// <summary>
        /// Instantly casts a spell for a WorldObject, with optional redirects for item enchantments
        /// </summary>
        public bool TryCastSpell_WithRedirects(Spell spell, WorldObject target, WorldObject itemCaster = null, WorldObject weapon = null, bool isWeaponSpell = false, bool fromProc = false, bool tryResist = true)
        {
            if (target is Creature creatureTarget)
            {
                var targets = GetNonComponentTargetTypes(spell, creatureTarget);

                if (targets != null)
                {
                    foreach (var itemTarget in targets)
                        TryCastSpell(spell, itemTarget, itemCaster, weapon, isWeaponSpell, fromProc, tryResist);

                    return targets.Count > 0;
                }
            }

            TryCastSpell(spell, target, itemCaster, weapon, isWeaponSpell, fromProc, tryResist);

            return true;
        }

        /// <summary>
        /// Determines whether a spell will be resisted,
        /// based upon the caster's magic skill vs target's magic defense skill
        /// </summary>
        /// <returns>TRUE if spell is resisted</returns>
        public static bool MagicDefenseCheck(uint casterMagicSkill, uint targetMagicDefenseSkill, out float resistChance)
        {
            // uses regular 0.03 factor, and not magic casting 0.07 factor
            var chance = SkillCheck.GetSkillChance((int)casterMagicSkill, (int)targetMagicDefenseSkill);
            var rng = ThreadSafeRandom.Next(0.0f, 1.0f);

            resistChance = (float)(1.0f - chance);

            return chance <= rng;
        }

        /// <summary>
        /// If this spell has a chance to be resisted, rolls for a chance
        /// Returns TRUE if spell is resistable and was resisted for this attempt
        /// </summary>
        public bool TryResistSpell(WorldObject target, Spell spell, WorldObject itemCaster = null, bool projectileHit = false, Skill? casterSkillOverride = null)
        {
            // fix hermetic void?
            if (!spell.IsResistable && spell.Category != SpellCategory.ManaConversionModLowering || spell.IsSelfTargeted)
            //if (!spell.IsResistable || spell.IsSelfTargeted)
                return false;

            if (spell.MetaSpellType == SpellType.Dispel && spell.Align == DispelType.Negative && !PropertyManager.GetBool("allow_negative_dispel_resist").Item)
                return false;

            if (spell.NumProjectiles > 0 && !projectileHit)
                return false;

            if (itemCaster != null && Cloak.IsCloak(itemCaster))
                return false;

            // World Events Hold: a knight never resists its own run's monsters (its damage is a time-based slice, so a high
            // Magic Defense copied from its source NPC would only make it immune). One field read for every other target.
            if (ACE.Server.WorldEvents.WorldEventHooks.HoldKnightNeverResists(this, target))
                return false;

            uint magicSkill = 0;

            var caster = itemCaster ?? this;

            var casterCreature = caster as Creature;

            if (casterCreature != null)
            {
                // Retrieve caster's skill level in the Magic School, or in the explicit override skill
                // (a Spellsword class-ability proc rolls its resist on Item Enchantment, see SpellProjectile.CasterSkillOverride)
                magicSkill = (casterSkillOverride.HasValue ? casterCreature.GetCreatureSkill(casterSkillOverride.Value) : casterCreature.GetCreatureSkill(spell.School)).Current;

            }
            else if (caster.ItemSpellcraft != null)
            {
                // Retrieve casting item's spellcraft
                magicSkill = (uint)caster.ItemSpellcraft;
            }
            else if (caster.Wielder is Creature wielder)
            {
                // Receive wielder's skill level in the Magic School?
                magicSkill = wielder.GetCreatureSkill(spell.School).Current;
            }

            //Console.WriteLine($"Magic skill: {magicSkill}");

            // only creatures can resist spells?
            if (target is not Creature targetCreature)
                return false;

            // Retrieve target's Magic Defense Skill
            var difficulty = targetCreature.GetEffectiveMagicDefense();

            // PvP rules choke point DF2 (Docs/Pvp/DESIGN.md "PvP rules (levers)"): pvp_magic_defense_mod scales the target's
            // magic defense for this resist roll (and the debug dump of it) only. A no-op unless the caster and target are two players.
            difficulty = PvpRules.ApplyMagicDefenseMod(this, targetCreature, difficulty);

            // Knot trait Overpowering Intent (Matron hive batons): the caster's own War/Void/Life skill counts as (1 + X) times
            // its value for THIS resist roll only, for a damaging spell the player casts itself (not an item or cloak
            // caster) at a non-player. Only magicSkill moves: never difficulty, and never the damage skill mod.
            magicSkill = ACE.Server.KnotLoot.KnotTraitCombat.OverpoweringIntentResistSkill(magicSkill, this, caster, targetCreature,
                spell.School, spell.IsHarmful, spell.IsProjectile, spell.IsDamageOverTime);

            //Console.WriteLine($"{target.Name}.ResistSpell({Name}, {spell.Name}): magicSkill: {magicSkill}, difficulty: {difficulty}");
            bool resisted = MagicDefenseCheck(magicSkill, difficulty, out float resistChance);

            var player = this as Player;
            var targetPlayer = target as Player;

            if (targetPlayer != null)
            {
                if (targetPlayer.Invincible)
                    resisted = true;

                if (targetPlayer.UnderLifestoneProtection)
                {
                    targetPlayer.HandleLifestoneProtection();
                    resisted = true;
                }
            }

            if (caster == target)
                resisted = false;

            if (resisted)
            {
                // Balance Trials recorder: a trial creature resisted, or the trial player resisted a trial creature's spell.
                if (targetCreature.P_TrialRep != null || targetPlayer?.TrialActive == true)
                    ACE.Server.BalanceTrials.TrialHooks.OnSpellResisted(casterCreature, targetCreature, spell.Id);

                if (player != null)
                {
                    player.SendChatMessage(targetCreature, $"{targetCreature.Name} resists your spell", ChatMessageType.Magic);

                    player.Session.Network.EnqueueSend(new GameMessageSound(player.Guid, Sound.ResistSpell, 1.0f));
                }

                if (targetPlayer != null)
                {
                    targetPlayer.SendChatMessage(this, $"You resist the spell cast by {Name}", ChatMessageType.Magic);

                    targetPlayer.Session.Network.EnqueueSend(new GameMessageSound(targetPlayer.Guid, Sound.ResistSpell, 1.0f));

                    if (casterCreature != null)
                        targetPlayer.SetCurrentAttacker(casterCreature);

                    // Pocket Sand (Rogue T3): a resisted spell is an avoided attack, so it feeds the same
                    // proc an evade or a parry does. Monster casters only. The multi-projectile early return
                    // near the top of this method means a projectile spell reaches here once per projectile
                    // that actually connected and was resisted, which is the right granularity - each of
                    // those was an attack this player turned aside. Re-procs refresh rather than stack.
                    // Same guard as the OnEvade trigger: a "resist" that is really Invincible or lifestone
                    // immunity (forced true above) is not an attack this player turned aside, and must not
                    // be a risk-free proc farm.
                    if (casterCreature != null && casterCreature is not Player
                        && !targetPlayer.Invincible && !targetPlayer.UnderLifestoneProtection)
                        targetPlayer.TryPocketSand(casterCreature);

                    Proficiency.OnSuccessUse(targetPlayer, targetPlayer.GetCreatureSkill(Skill.MagicDefense), magicSkill);
                }

                if (this is Creature creature)
                    targetCreature.EmoteManager.OnResistSpell(creature);
            }

            if (player != null && player.DebugDamage.HasFlag(Creature.DebugDamageType.Attacker))
            {
                ShowResistInfo(player, this, target, spell, magicSkill, difficulty, resistChance, resisted);
            }
            if (targetCreature != null && targetCreature.DebugDamage.HasFlag(Creature.DebugDamageType.Defender))
            {
                ShowResistInfo(targetCreature, this, target, spell, magicSkill, difficulty, resistChance, resisted);
            }

            return resisted;
        }

        public static void ShowResistInfo(Creature observed, WorldObject attacker, WorldObject defender, Spell spell, uint attackSkill, uint defenseSkill, float resistChance, bool resisted)
        {
            var targetInfo = PlayerManager.GetOnlinePlayer(observed.DebugDamageTarget);

            if (targetInfo == null)
            {
                observed.DebugDamage = Creature.DebugDamageType.None;
                return;
            }

            // initial info / resist chance
            var info = $"Attacker: {attacker.Name} ({attacker.Guid})\n";
            info += $"Defender: {defender.Name} ({defender.Guid})\n";

            info += $"CombatType: Magic\n";

            info += $"Spell: {spell.Name} ({spell.Id})\n";

            info += $"EffectiveAttackSkill: {attackSkill}\n";
            info += $"EffectiveDefenseSkill: {defenseSkill}\n";

            info += $"ResistChance: {resistChance}\n";

            info += $"Resisted: {resisted}";

            if (resisted || spell.NumProjectiles == 0)
                targetInfo.Session.Network.EnqueueSend(new GameMessageSystemChat(info, ChatMessageType.Broadcast));
            else
                targetInfo.DebugDamageBuffer = $"{info}\n";
        }

        /// <summary>
        /// Creates a spell based on MetaSpellType
        /// </summary>
        protected bool HandleCastSpell(Spell spell, WorldObject target, WorldObject itemCaster = null, WorldObject weapon = null, bool isWeaponSpell = false, bool fromProc = false, bool equip = false, bool keepExplicitTarget = false)
        {
            var targetCreature = !spell.IsSelfTargeted || spell.IsFellowshipSpell ? target as Creature : this as Creature;

            // keepExplicitTarget: a Custom Summons caster pet aiming its Self spell at its owner (Creature.CastSpellAt)
            if (keepExplicitTarget || this is Gem || this is Food || this is Hook)
                targetCreature = target as Creature;

            // Fighting Mules: a harmful spell a mule casts DIRECTLY (a drain, a debuff, a dispel: nothing that flies, which SpellProjectile gates
            // through Creature.CanDamage) never lands on a player. The mule picks only monsters and hostile mules as targets, so this is the
            // backstop for a target it was somehow given; a beneficial spell on its owner is untouched.
            if (FightingMule.RefusesHarmfulCast(this, targetCreature ?? target, spell.IsHarmful))
                return false;

            // Fighting Mules (owner ruling 2026-12-17): a player, or a gem or proc of theirs, may cast only the buff and heal whitelist at a
            // mule (a beneficial PortalSending would teleport it away, a Dispel would strip its buffs). Held here for the paths that never
            // met Player.IsInvalidTarget.
            if (FightingMule.RefusesPlayerSpell(this, targetCreature ?? target, spell))
                return false;

            if (spell.School == MagicSchool.LifeMagic || spell.MetaSpellType == SpellType.Dispel)
            {
                // NonComponentTargetType should be 0 for untargeted spells.
                // Return if the spell type is targeted with no target defined or the target is already dead.
                if ((targetCreature == null || !targetCreature.IsAlive) && spell.NonComponentTargetType != ItemType.None
                    && spell.DispelSchool != MagicSchool.ItemEnchantment)
                {
                    return false;
                }
            }

            // Open World Threads R12: a harmful spell aimed at a run creature from a pet past R (judged at the pet's own
            // position) or a player past R does nothing. This sits before the switch, so it refuses EVERY cast type at
            // cast time, projectile casts included (no projectile is launched); a projectile launched from inside R is
            // judged again at impact (SpellProjectile.OnCollideObject). The P_OutdoorPerimeter check comes first so an
            // open-world cast pays one null check and nothing else.
            var perimeterTarget = targetCreature ?? target as Creature;
            if (perimeterTarget?.P_OutdoorPerimeter != null && Creature.RefusesOutdoorPerimeterSpell(perimeterTarget, this, spell.IsHarmful))
                return false;

            // Spellweave (Spellsword T1): arms/consumes its symmetric weapon-hit <-> spell-damage charge for
            // every spell this player successfully commits to through this method - ordinary casts and item
            // cast-on-strike procs (WorldObject.TryProcItem -> TryCastSpell -> here). The Spellsword war procs
            // (Spellblade/Runeblade/Spellstorm) do NOT come through here: they call CreateSpellProjectiles
            // directly, and Player.CastClassAbilityProc runs their cast side instead. The latch check keeps a
            // proc that ever does route through here from firing it a second time.
            //
            // MUST run BEFORE the switch below: the switch is what builds the projectiles that capture the
            // stamp (LaunchSpellProjectiles) and runs Harm's synchronous read (ApplyHarmClassAbilityDamage), so
            // stamping after the switch would apply this cast's charge to the NEXT cast instead of this one.
            // Placed after the early LifeMagic/Dispel target-validity return above, so a cast that bails out
            // before this point (no valid target) never stamps or arms anything.
            //
            // An Echo Cast wisp cast (Player.EchoWispCast) neither consumes nor arms the weave: one charge buys one
            // cast, and the wisp must not eat the charge the player meant for their own next cast.
            if (this is Player spellweavePlayer && !spellweavePlayer.ClassAbilityProcCastActive && spellweavePlayer.ActiveEchoWispCast == null)
                spellweavePlayer.OnSpellweaveCast();

            switch (spell.MetaSpellType)
            {
                case SpellType.Enchantment:
                case SpellType.FellowEnchantment:

                    // FORK: marks the entry as proc-applied (item cast-on-strike and cloak procs arrive with fromProc,
                    // a Spellsword proc with ClassAbilityProcCastActive) so a DoT tick can skip the Focus bonus.
                    // Deliberately NOT CreateEnchantment's fromProc, which means "cloak proc" there.
                    var enchantProcSourced = fromProc || (this is Player enchantProcPlayer && enchantProcPlayer.ClassAbilityProcCastActive);

                    // TODO: replace with some kind of 'rootOwner unless equip' concept?
                    if (itemCaster != null && (equip || itemCaster is Gem || itemCaster is Food))
                        CreateEnchantment(targetCreature ?? target, itemCaster, itemCaster, spell, equip, procSourced: enchantProcSourced);
                    else
                        CreateEnchantment(targetCreature ?? target, this, weapon, spell, equip, isWeaponSpell: isWeaponSpell, procSourced: enchantProcSourced);

                    // PvP conduct signals (Docs/Pvp/BATTLEGROUNDS.md "Conduct signals"): a beneficial enchantment cast on a teammate is activity
                    // for the caster (never a self-buff, never an equip buff).
                    if (!equip && spell.IsBeneficial && this is Player supportCaster)
                        Player.OnPvpSupportCast(supportCaster, targetCreature ?? target);

                    break;

                case SpellType.Boost:
                case SpellType.FellowBoost:

                    HandleCastSpell_Boost(spell, targetCreature, fromProc);
                    break;

                case SpellType.Transfer:

                    HandleCastSpell_Transfer(spell, targetCreature);
                    break;

                case SpellType.Projectile:
                case SpellType.LifeProjectile:
                case SpellType.EnchantmentProjectile:

                    HandleCastSpell_Projectile(spell, targetCreature, itemCaster, weapon, isWeaponSpell, fromProc);
                    break;

                case SpellType.PortalLink:

                    HandleCastSpell_PortalLink(spell, target);
                    break;

                case SpellType.PortalRecall:

                    HandleCastSpell_PortalRecall(spell, targetCreature);
                    break;

                case SpellType.PortalSummon:

                    HandleCastSpell_PortalSummon(spell, targetCreature, itemCaster);
                    break;

                case SpellType.PortalSending:

                    HandleCastSpell_PortalSending(spell, targetCreature, itemCaster);
                    break;

                case SpellType.FellowPortalSending:

                    HandleCastSpell_FellowPortalSending(spell, targetCreature, itemCaster);
                    break;

                case SpellType.Dispel:
                case SpellType.FellowDispel:

                    HandleCastSpell_Dispel(spell, targetCreature ?? target);
                    break;

                default:

                    if (this is Player player)
                        player.Session.Network.EnqueueSend(new GameMessageSystemChat("Spell not implemented, yet!", ChatMessageType.Magic));

                    return false;
            }

            // play spell effects - on the Echo Cast wisp for a wisp cast, so the cast visibly comes from it
            DoSpellEffects(spell, ProjectileGeometrySource, target);

            return true;
        }

        /// <summary>
        /// Plays the caster/target effects for a spell
        /// </summary>
        protected void DoSpellEffects(Spell spell, WorldObject caster, WorldObject target, bool projectileHit = false)
        {
            if (spell.CasterEffect != 0 && (!spell.IsProjectile || !projectileHit))
                caster.EnqueueBroadcast(new GameMessageScript(caster.Guid, spell.CasterEffect, spell.Formula.Scale));

            if (spell.TargetEffect != 0 && (!spell.IsProjectile || projectileHit) && target != null)
            {
                var targetBroadcaster = target.Wielder ?? target;

                targetBroadcaster.EnqueueBroadcast(new GameMessageScript(target.Guid, spell.TargetEffect, spell.Formula.Scale));
            }
        }

        /// <summary>
        /// Handles casting SpellType.Enchantment / FellowEnchantment spells
        /// this is also called if SpellType.EnchantmentProjectile successfully hits
        /// </summary>
        public void CreateEnchantment(WorldObject target, WorldObject caster, WorldObject weapon, Spell spell, bool equip = false, bool fromProc = false, bool isWeaponSpell = false, bool procSourced = false)
        {
            // weird itemCaster -> caster collapsing going on here -- fixme

            var player = this as Player;

            var aetheriaProc = false;
            var cloakProc = false;

            // technically unsafe, should be using fromProc
            if (caster.ProcSpell == spell.Id)
            {
                if (caster is Gem && Aetheria.IsAetheria(caster.WeenieClassId))
                {
                    caster = this;
                    aetheriaProc = true;
                }
                else if (Cloak.IsCloak(caster))
                {
                    caster = this;
                    cloakProc = true;
                }
            }
            else if (fromProc)
            {
                // fromProc is assumed to be cloakProc currently
                // todo: change fromProc from bool to WorldObject
                // do we need separate concepts for itemCaster and fromProc objects?
                caster = this;
                cloakProc = true;
            }

            // create enchantment
            var addResult = target.EnchantmentManager.Add(spell, caster, weapon, equip, isWeaponSpell, procSourced);

            // build message
            var suffix = "";
            switch (addResult.StackType)
            {
                case StackType.Surpass:
                    suffix = $", surpassing {addResult.SurpassSpell.Name}";
                    break;
                case StackType.Refresh:
                    suffix = $", refreshing {addResult.RefreshSpell.Name}";
                    break;
                case StackType.Surpassed:
                    suffix = $", but it is surpassed by {addResult.SurpassedSpell.Name}";
                    break;
            }

            if (aetheriaProc)
            {
                var message = new GameMessageSystemChat($"Aetheria surges on {target.Name} with the power of {spell.Name}!", ChatMessageType.Spellcasting);

                EnqueueBroadcast(message, LocalBroadcastRange, ChatMessageType.Spellcasting);
            }
            else if (player != null && !cloakProc)
            {
                // TODO: replace with some kind of 'rootOwner unless equip' concept?
                // for item casters where the message should be 'You cast', we still need pass the caster as item
                // down this far, to prevent using player's AugmentationIncreasedSpellDuration
                var casterCheck = caster == this || caster is Gem || caster is Food;

                if (casterCheck || target == this || caster != target)
                {
                    var casterName = casterCheck ? "You" : caster.Name;
                    var targetName = target.Name;
                    if (target == this)
                        targetName = casterCheck ? "yourself" : "you";

                    player.SendChatMessage(player, $"{casterName} cast {spell.Name} on {targetName}{suffix}", ChatMessageType.Magic);
                }
            }

            var playerTarget = target as Player;

            if (playerTarget != null)
            {
                playerTarget.Session.Network.EnqueueSend(new GameEventMagicUpdateEnchantment(playerTarget.Session, new Enchantment(playerTarget, addResult.Enchantment)));

                playerTarget.HandleSpellHooks(spell);

                if (!spell.IsBeneficial && this is Creature creatureCaster)
                    playerTarget.SetCurrentAttacker(creatureCaster);
            }

            if (playerTarget == null && target.Wielder is Player wielder)
                playerTarget = wielder;

            if (playerTarget != null && playerTarget != this && !cloakProc)
            {
                var targetName = target == playerTarget ? "you" : $"your {target.Name}";

                playerTarget.SendChatMessage(this, $"{caster.Name} cast {spell.Name} on {targetName}{suffix}", ChatMessageType.Magic);
            }
        }

        /// <summary>
        /// Handles casting SpellType.Boost / FellowBoost spells
        /// typically for Life Magic, ie. Heal, Harm
        /// </summary>
        /// <param name="fromProc">True for a cast-on-strike / cloak proc (WorldObject_Weapon.TryProcItem). Carried only
        /// so the monster-effect filter below can tell a directly cast Harm from a proc riding another hit.</param>
        private void HandleCastSpell_Boost(Spell spell, Creature targetCreature, bool fromProc = false)
        {
            var player = this as Player;
            var creature = this as Creature;

            // prevent double deaths from indirect casts
            // caster is already checked in player/monster, and re-checking caster here would break death emotes such as bunny smite
            if (targetCreature != null && targetCreature.IsDead)
                return;

            // handle negatives?
            int minBoostValue = Math.Min(spell.Boost, spell.MaxBoost);
            int maxBoostValue = Math.Max(spell.Boost, spell.MaxBoost);

            var resistanceType = minBoostValue > 0 ? GetBoostResistanceType(spell.VitalDamageType) : GetDrainResistanceType(spell.VitalDamageType);

            // World Events contact credit after the vital write: was this spell harmful AS AUTHORED? Read from
            // the spell's range (the same idiom as isHarmfulLifeBoost below), never from the roll, so a harmful
            // roll that rounds to 0 - or that the cloak proc and absorbers zero - still counts as contact.
            var harmfulBoost = minBoostValue < 0;

            int tryBoost = ThreadSafeRandom.Next(minBoostValue, maxBoostValue);

            // FORK: a harmful life boost (Harm) now rides the caster's two weapon levers, the same way a war
            // bolt does at SpellProjectile.CalculateDamage. Retail applied ONLY the target's resistance here,
            // which is why Harm was the one nuke in the game that no weapon could improve.
            var isHarmfulLifeBoost = minBoostValue < 0 && spell.VitalDamageType == DamageType.Health;

            var lifeElementalMod = 1.0f;
            var lifeWeaponResistMod = 1.0f;

            if (isHarmfulLifeBoost)
                GetLifeCasterMods(targetCreature, spell, out lifeElementalMod, out lifeWeaponResistMod);

            // The Harm base-damage retune is DATA, not code - Content/sql/patches/harm_damage_retune.sql
            // raises spell.boost / boost_Variance directly, so it applies to monster casts too (accepted,
            // user 2026-08-02). Nothing to do here.

            // FORK: Harm can now CRITICALLY HIT. Retail never rolled a crit here at all - HandleCastSpell_Boost
            // resolves entirely outside SpellProjectile, so the crit branch that every war bolt and Martyr's
            // Hecatomb passes through was simply not on Harm's path. With CriticalStrike/CripplingBlow imbues
            // that is not a rounding error: a maxed magic imbue is 50% crit chance at 6.0x crit damage
            // (GetCriticalStrikeMod / GetCripplingBlowMod), so Harm was giving up roughly 150% expected damage
            // against a war bolt purely by which method resolved it.
            //
            // Applied to the ROLL, before the cloak proc below, so a cloak reduces the critted number - the
            // same order SpellProjectile uses.
            var lifeCritMultiplier = 1.0f;

            if (isHarmfulLifeBoost && TryLifeCriticalHit(targetCreature, spell, out var harmCritDamageMod))
                lifeCritMultiplier = 1.0f + 0.5f * harmCritDamageMod;

            // FORK: the Blood Mage life-strike package on Harm - Blood Price (paid at cast time) and the
            // Sanguine Reserve charge ramp. Harm still BUILDS the pool; it no longer spends it.
            //
            // HARM IS NOT EXSANGUINATE-ELIGIBLE (user ruling, live test 2026-08-03: "Exsanguinate should be
            // specifically for Hecatomb or Raven Fury"). This supersedes BLOOD-MAGE-DESIGN sec 3's "Harm or
            // Hecatomb" row. The burst belongs entirely to the two life projectiles now, and
            // ApplyHarmClassAbilityDamage is structurally unable to fire it - see that method.
            //
            // PLAYER-CAST AND PvE ONLY, the same gate as GetLifeCasterMods / TryLifeCriticalHit above.
            // The Weakened Blood mark this cast applies is deliberately NOT part of this multiplier: it
            // rides Creature.GetLifeVulnerabilityMod inside the GetResistanceMod call below, so it takes
            // MAX against weapon rending instead of multiplying with it.
            var lifeClassAbilityMod = 1.0f;

            if (isHarmfulLifeBoost && this is Player bloodMage && targetCreature is not Player)
                lifeClassAbilityMod = bloodMage.ApplyHarmClassAbilityDamage();

            // FORK: Focus spell damage (magic_damage_per_focus_point) on a player's own Harm: PvE only, and not
            // an item/cloak proc (fromProc) or a Spellsword class-ability proc - the same split drawn at the
            // Monster Effects origin below. Multiplied into the same product, never added (tryBoost is negative).
            if (isHarmfulLifeBoost && this is Player focusCaster
                && Player.QualifiesForFocusSpellDamage(true, targetCreature is Player, fromProc, focusCaster.ClassAbilityProcCastActive))
                lifeClassAbilityMod *= focusCaster.GetFocusSpellDamageMod();

            // FORK: the same on a caster summon's Harm, from the pet's own buffed Focus (a pet has no class-ability procs)
            else if (isHarmfulLifeBoost && this is CombatPet { IsCasterPet: true } focusPet
                && Player.QualifiesForFocusSpellDamage(true, targetCreature is Player, fromProc, false))
                lifeClassAbilityMod *= focusPet.GetFocusSpellDamageMod();

            // tryBoost is NEGATIVE for Harm, so this is a multiply rather than an add - a bonus added to a
            // negative roll would heal the target.
            // kept as the double GetResistanceMod returns, so every Harm without penetration does the same arithmetic as before
            var harmResistanceMod = targetCreature.GetResistanceMod(resistanceType, this, null, lifeWeaponResistMod);

            // Jewelry Aspects Penetration (Harm only: Drain is out of scope, ruling 3): a player's Harm against a non-player
            var harmPenetrationCaster = isHarmfulLifeBoost ? Player.GetPenetrationSource(this, targetCreature) : null;
            if (harmPenetrationCaster != null && targetCreature is not Player)
            {
                var harmPenetrationP = harmPenetrationCaster.GetPenetrationAgainst(targetCreature);
                harmResistanceMod = JewelryAspectMath.Penetrate((float)harmResistanceMod, harmPenetrationP, harmPenetrationP > 0 ? harmPenetrationCaster.GetPenetrationAmplify() : 0.0);
            }

            tryBoost = (int)Math.Round(tryBoost
                * harmResistanceMod
                * lifeElementalMod
                * lifeCritMultiplier
                * lifeClassAbilityMod);

            int boost = tryBoost;

            // Summoner casters (Docs/SummonerCasters/DESIGN.md): the live focus multiplier, read at the hit
            if (spell.VitalDamageType == DamageType.Health && tryBoost < 0)
            {
                var summonerMod = SummonerFocus.HitMod(this, targetCreature);

                if (summonerMod != 1.0f)
                    tryBoost = boost = -(int)Math.Round(-tryBoost * summonerMod);
            }

            // PvP rules choke point C3 (Docs/Pvp/DESIGN.md "PvP rules (levers)"): the per-hit damage cap on a
            // Harm's health damage, on the caster's final roll (resist, weapon levers, crit) and before the cloak
            // proc and the pre-write mitigations below, so those reduce the capped number and every line after
            // this reports it. tryBoost is NEGATIVE for damage. A self-Harm is not PvP, and neither is anything
            // with a non-player on either side, so this is a no-op for them.
            if (spell.VitalDamageType == DamageType.Health && tryBoost < 0)
            {
                var harmDamage = (float)-tryBoost;

                // PvP rules choke point N3: effective-HP normalization (pvp_health_floor / pvp_health_ceiling), pre-cap.
                var normalizedHarm = PvpRules.ApplyHealthNormalization(PvpChokePoint.N3, this, targetCreature, harmDamage);

                if (normalizedHarm != harmDamage)
                {
                    harmDamage = normalizedHarm;
                    tryBoost = boost = -(int)Math.Round(harmDamage);
                }

                var cappedHarm = PvpRules.ApplyDamageCap(PvpChokePoint.C3, this, targetCreature, harmDamage);

                if (cappedHarm < harmDamage)
                    tryBoost = boost = -(int)Math.Floor(cappedHarm);

                // Arena overtime damage ramp OT3 (Docs/Pvp/DESIGN.md "Overtime"): directly AFTER the C3 cap and
                // before the cloak proc below. A no-op outside an arena match in overtime with a ramp above 0.
                var rampedHarm = PvpRules.ApplyOvertimeRamp(PvpChokePoint.OT3, this, targetCreature, (float)-tryBoost);

                if (rampedHarm > -tryBoost)
                    tryBoost = boost = -(int)Math.Min(int.MaxValue, Math.Floor(rampedHarm));
            }

            // Pinning Shot damage reduction rider, read site 3 of 4 (PinReductionMath documents all four): a monster carrying
            // a live pin reduction deals less Harm damage to a player or a combat pet. Health damage only, applied ONCE, on the
            // final roll and BEFORE the cloak damage proc, the cloakProcPercent capture and the pre-write mitigations
            // below. tryBoost is NEGATIVE for damage; the int rounding is the site's own Math.Round, as the World
            // Events multiplier below uses it.
            if (spell.VitalDamageType == DamageType.Health && tryBoost < 0 && PinReductionMath.AppliesTo(creature, targetCreature))
            {
                var pinMod = creature.GetPinOutgoingDamageMod();

                if (pinMod != 1.0f)
                    tryBoost = boost = -(int)Math.Round(-tryBoost * pinMod);
            }

            // Hunter's Echo: a Harm on the Echo takes its owner-equivalent resistance and magic damage resist rating
            // snapshot (CombatPet_HuntersEcho), as a spell projectile does in SpellProjectile.DamageTarget. Health only.
            if (spell.VitalDamageType == DamageType.Health && tryBoost < 0 && targetCreature is CombatPet harmedEcho && harmedEcho.IsHuntersEcho)
                tryBoost = boost = -(int)Math.Round(-tryBoost * harmedEcho.HuntersEchoMagicMitigation(DamageType.Health));

            // handle cloak damage proc for harm other
            var equippedCloak = targetCreature?.EquippedCloak;

            if (targetCreature != this && spell.VitalDamageType == DamageType.Health && tryBoost < 0)
            {
                var percent = (float)-tryBoost / targetCreature.Health.MaxValue;

                if (equippedCloak != null && Cloak.HasDamageProc(equippedCloak) && Cloak.RollProc(equippedCloak, percent))
                {
                    var reduced = -Cloak.GetReducedAmount(this, targetCreature, -tryBoost);

                    Cloak.ShowMessage(targetCreature, this, -tryBoost, -reduced);

                    tryBoost = boost = reduced;
                }
            }

            // Pre-write class ability mitigation (Sanguine Ward, then Mana Barrier). A Harm writes the
            // victim's Health straight to the vital below and never reaches Player.TakeDamage, so a
            // mitigation wired only there does nothing against one - this is one of the five sites the hook
            // must be called from.
            //
            // A REDUCTION. tryBoost AND boost are both rewritten here (the same pairing the cloak proc
            // above uses), so the vital write, the caster's "you drain N points" line, the victim's line
            // and HandleBoostTransferDeath at the end of the method all see the post-mitigation number.
            // The absorb lines and the damage line therefore add up.
            //
            // IT USED TO SIT BELOW THE VITAL WRITE AS A REFUND, AND THAT WAS A BUG: UpdateVitalDelta clamps
            // at zero, so on a killing Harm the barrier was handed the victim's remaining health instead of
            // the damage thrown, refunded a share of that, and averted a death it had not paid for.
            //
            // Placed AFTER the cloak damage proc, matching the physical path's order, and gated to the
            // harmful Health direction only so a beneficial Heal can never consume a ward. Deliberately NOT
            // gated on `targetCreature != this`, unlike the cloak block above: the ward absorbs self-damage
            // on the physical path too, and the dispatch's own attacker filter is what keeps Mana Barrier
            // off PvP and self-damage without making the ward stricter here than it is there.
            //
            // THE CLOAK SPELL PROC (end of the method) IS THE EXCEPTION: it rolls on `cloakProcPercent`, the
            // hit going INTO this call as a fraction of max health, so a Harm that Ward or Barrier absorbed
            // still counts as a hit for proc chance (and still procs when absorbed to 0). Null for every
            // other target, where the proc keeps rolling on the applied `boost`.
            float? cloakProcPercent = null;

            if (spell.VitalDamageType == DamageType.Health && tryBoost < 0 && targetCreature is Player mitigationTarget)
            {
                cloakProcPercent = (float)-tryBoost / mitigationTarget.Health.MaxValue;

                var afterMitigation = (int)mitigationTarget.ApplyPreWriteDamageClassAbilities(this, DamageType.Health, (uint)-tryBoost, isSpell: true);

                tryBoost = boost = -afterMitigation;
            }

            // Monster combat effects: the non-player mirror of the Sanguine Ward call above, gated to the
            // harmful Health direction for the same reason, and rewriting tryBoost AND boost the same way so
            // the vital write, both combat lines and the death check see the filtered number.
            //
            // THIS IS THE THIRD independent path by which damage reaches a monster: life magic writes the
            // vital right here, so neither Creature.TakeDamage nor SpellProjectile.DamageTarget covers a
            // Harm landing on one. A filter wired at only two of the three is silently partial.
            var wardWasUp = false;

            // World Events Hold, life magic: the ward on a warded ranged wave monster (magic), a run monster's Harm on a
            // player (its multiplier), and a run monster's Harm on a knight (re-sized like its melee hits). Each is
            // unchanged after one field read for every creature with no Hold tag, and tryBoost / boost are rewritten
            // only when the hit changed.
            if (spell.VitalDamageType == DamageType.Health && tryBoost < 0)
            {
                var holdHarm = (float)-tryBoost;

                if (targetCreature is Player)
                {
                    var holdMult = ACE.Server.WorldEvents.WorldEventHooks.HoldPlayerDamageMult(creature);

                    if (holdMult != 1.0)
                        holdHarm = (float)(holdHarm * holdMult);

                    // Drift Tiers: a tier creature's Harm on a player takes its tier's damage dial (drift_tier_<tier>_damage_mult).
                    var driftMult = ACE.Server.DriftTiers.DriftDifficulty.PlayerDamageMult(creature);

                    if (driftMult != 1.0)
                        holdHarm = (float)(holdHarm * driftMult);
                }
                else
                {
                    holdHarm = ACE.Server.WorldEvents.WorldEventHooks.HoldWardDamage(targetCreature, ACE.Server.WorldEvents.Defs.WorldEventCombatKinds.Magic, holdHarm);
                    holdHarm = ACE.Server.WorldEvents.WorldEventHooks.ScaleHoldKnightHit(targetCreature, this, holdHarm);

                    // Allegiance Gauntlet: the Avatar fighter's cap on a Harm, which writes health directly.
                    holdHarm = ACE.Server.Avatars.Gauntlet.GauntletAvatarFighter.CapGauntletFighterHit(targetCreature, this, holdHarm);
                }

                if (holdHarm != -tryBoost)
                    tryBoost = boost = -(int)Math.Round(holdHarm);
            }

            if (spell.VitalDamageType == DamageType.Health && tryBoost < 0 && targetCreature is not Player)
            {
                // DirectHit for a Harm the caster cast; Secondary for an item/cloak proc (fromProc) or a
                // Spellsword class-ability proc (ClassAbilityProcCastActive), the same split SpellProjectile.
                // IncomingDamageOrigin draws for war bolts.
                var classAbilityProc = this is Player procPlayer && procPlayer.ClassAbilityProcCastActive;
                var boostOrigin = fromProc || classAbilityProc ? IncomingDamageOrigin.Secondary : IncomingDamageOrigin.DirectHit;

                // captured BEFORE the absorb call, which can zero the pool as a side effect of this very
                // hit - see the doc comment on TryGetMonsterWardRemaining for why the order matters
                wardWasUp = targetCreature.TryGetMonsterWardRemaining(out _);

                var afterMonsterEffects = (int)targetCreature.AbsorbMonsterEffectDamage(this, DamageType.Health, (uint)-tryBoost, boostOrigin);

                tryBoost = boost = -afterMonsterEffects;
            }

            // PvP rules choke point HL1 (Docs/Pvp/DESIGN.md "PvP rules (levers)"): pvp_healing_mod on a heal spell or
            // heal gem's POSITIVE Health boost received by a player bound to a Live arena match (arena only; self-heals
            // included - the gate is the healed player's binding, not a PvP pair), before the vital write so the
            // write and both chat lines see the scaled number. A no-op (and no setting read) for anyone else,
            // including an open-world PK whose PK timer is running.
            if (spell.VitalDamageType == DamageType.Health && tryBoost > 0 && targetCreature is Player boostHealedPlayer)
                tryBoost = boost = PvpRules.ApplyHealingMod(PvpChokePoint.HL1, boostHealedPlayer, tryBoost);

            string srcVital;

            // World Events Hold: a player's heal on a knight is queued on the knight's landblock, which writes it and sends
            // the caster its line, so the caster line below is skipped. False after one field read for every other target.
            var holdHealQueued = spell.VitalDamageType == DamageType.Health && tryBoost > 0 && player != null
                && ACE.Server.WorldEvents.WorldEventHooks.TryQueuePlayerHeal(player, targetCreature, tryBoost, false, null, ChatMessageType.Magic);

            // Allegiance Gauntlet: a player's heal spell on the Avatar fighter takes the kit heal's conversion and bucket, queued
            // on the fighter's landblock, which writes it and sends the caster its line. One type test otherwise.
            var gauntletHealQueued = !holdHealQueued && spell.VitalDamageType == DamageType.Health && tryBoost > 0 && player != null
                && ACE.Server.Avatars.Gauntlet.GauntletHooks.TryQueueFighterSpellHeal(player, targetCreature, tryBoost);

            // World Events Hold: only a player's heal reaches a knight, and only through that queue; any other caster's heal on
            // a knight (a monster's heal spell, an item proc) is refused here, before the vital write. One field read otherwise.
            if (spell.VitalDamageType == DamageType.Health && tryBoost > 0 && player == null && ACE.Server.WorldEvents.WorldEventHooks.IsHoldKnight(targetCreature))
                return;

            switch (spell.VitalDamageType)
            {
                case DamageType.Mana:
                    boost = targetCreature.UpdateVitalDelta(targetCreature.Mana, tryBoost);
                    srcVital = "mana";
                    break;
                case DamageType.Stamina:
                    boost = targetCreature.UpdateVitalDelta(targetCreature.Stamina, tryBoost);
                    srcVital = "stamina";
                    break;
                default:   // Health
                    if (holdHealQueued || gauntletHealQueued)
                    {
                        boost = 0;
                        srcVital = "health";
                        break;
                    }

                    boost = targetCreature.UpdateVitalDelta(targetCreature.Health, tryBoost);
                    srcVital = "health";

                    if (boost >= 0)
                    {
                        targetCreature.DamageHistory.OnHeal((uint)boost);

                        // class ability: Hemomancy - a heal spell/gem's APPLIED boost on a player
                        if (boost > 0 && targetCreature is Player hemomancyHealed)
                            hemomancyHealed.OnHealthRestored((uint)boost, false);

                        // PvP conduct signals (Docs/Pvp/BATTLEGROUNDS.md "Conduct signals"): `boost` is now what the write ADDED, so overheal is
                        // never credited. A teammate heal credits HealingDone and activity; a self-heal or an enemy nothing.
                        if (boost > 0 && this is Player conductHealer && targetCreature is Player conductHealed)
                            Player.OnPvpHealApplied(conductHealer, conductHealed, (uint)boost);
                    }
                    else
                    {
                        targetCreature.DamageHistory.Add(this, DamageType.Health, (uint)-boost, thrown: (uint)-tryBoost, kind: DamageAttackKind.Magic, isCritical: lifeCritMultiplier > 1.0f, spellId: spell.Id);

                        // World Events measured boss damage scaling (TECH-DESIGN 2.16). Life magic resolved
                        // without a projectile - Harm / drain health - reaches neither Player.TakeDamage nor
                        // SpellProjectile.DamageTarget, so it needs its own call to the same hook. Crit is
                        // false here: the life crit above is a FORK addition on the player-cast path only
                        // (it is gated on `this is Player`), so a monster's Harm never crits.
                        ACE.Server.WorldEvents.WorldEventHooks.NoteBossHit(this, targetCreature as Player, -boost, false);

                        // summon damage feed ("/summondamage"): the third route a pet's damage can take to a
                        // creature's health, alongside Creature.TakeDamage (melee, missile) and
                        // SpellProjectile.DamageTarget (spell projectiles). A Harm / drain-health resolves
                        // with no projectile at all and writes the vital right here, so it reaches neither.
                        //
                        // Umbral Siphon / Empowered Summons leech ride the same site, gated on
                        // targetCreature not being a Player - a Harm can land on a Player here, and a pet
                        // must never leech off damage dealt to a person.
                        if (this is Pet damagingPet)
                        {
                            damagingPet.NotifyOwnerOfDamage(targetCreature, -boost, lifeCritMultiplier > 1.0f);

                            if (targetCreature is not Player)
                            {
                                damagingPet.ApplyUmbralSiphonLeech(-boost);
                                damagingPet.ApplyEmpoweredSummonsLeech(-boost);
                            }
                        }
                    }

                    //if (targetPlayer != null && targetPlayer.Fellowship != null)
                        //targetPlayer.Fellowship.OnVitalUpdate(targetPlayer);

                    break;
            }

            // THE CLOAK SPELL PROC IS ROLLED JUST AHEAD OF THORNS (Vanguard pass 2026-11-06) and cast in the
            // deferred chain below: a successful roll opens Cloaked in Power's Critical Thorns window and this
            // Harm's own reflect must see it open. The gate is the one the cast has always had (a living,
            // other-than-caster target, Health vital, an applied or mitigated loss), evaluated here instead.
            var harmCloakProcRolled = targetCreature != this && targetCreature.IsAlive && spell.VitalDamageType == DamageType.Health
                && (boost < 0 || cloakProcPercent.HasValue)
                && equippedCloak != null && Cloak.HasProcSpell(equippedCloak)
                && Cloak.RollSpellProc(targetCreature, equippedCloak, cloakProcPercent ?? (float)-boost / targetCreature.Health.MaxValue);

            // Thorns on a direct Harm (user ruling 2026-10-07): after the health write, the same slot the
            // physical hook occupies in Player.TakeDamage, so it fires on a killing Harm and on one absorbed to
            // 0 (gated on the AUTHORED harmful direction, not on `boost`, for exactly that reason). `this` - the
            // caster - is the attacker. Same DirectHit/Secondary split as the monster-effect call above: an
            // item/cloak proc (fromProc) is Secondary and never triggers it. The attacker filter and the
            // close-range gate are inside.
            if (isHarmfulLifeBoost && targetCreature is Player thornsTarget)
                thornsTarget.ApplyThornsOnMagicHit(this, spell.DamageType, fromProc ? IncomingDamageOrigin.Secondary : IncomingDamageOrigin.DirectHit);

            // World Events combat contact (2026-10-04 follow-up ruling) for the two harmful outcomes that never
            // reach DamageHistory.Add above: a Harm whose every point was absorbed (boost ended at 0, which
            // the Health case files under OnHeal), and any harmful stamina or mana boost. The `boost >= 0`
            // term only avoids a redundant call for a Harm that took health; the ledger is idempotent, so it
            // is tidiness, not correctness.
            if (harmfulBoost && (srcVital != "health" || boost >= 0))
                ACE.Server.WorldEvents.WorldEventHooks.OnCombatContact(targetCreature, this);

            if (player != null && !holdHealQueued && !gauntletHealQueued)
            {
                string casterMessage;

                if (player != targetCreature)
                {
                    if (spell.IsBeneficial)
                        casterMessage = $"With {spell.Name} you restore {boost} points of {srcVital} to {targetCreature.Name}.";
                    else
                        casterMessage = $"With {spell.Name} you drain {Math.Abs(boost)} points of {srcVital} from {targetCreature.Name}.";
                }
                else
                {
                    var verb = spell.IsBeneficial ? "restore" : "drain";

                    casterMessage = $"You cast {spell.Name} and {verb} {Math.Abs(boost)} points of your {srcVital}.";
                }

                // the target had a live ward up before this Harm resolved - say so on the health-damage line
                // only (never the beneficial/restore line, never stamina/mana), matching the spell-projectile
                // attacker line's convention. targetCreature is guaranteed non-null here (wardWasUp is only
                // ever true when it was read off it above).
                if (wardWasUp && spell.VitalDamageType == DamageType.Health && !spell.IsBeneficial)
                    casterMessage += WardEffect.FormatHitSuffix(targetCreature.TryGetMonsterWardRemaining(out var wardRemaining) ? wardRemaining : 0);

                player.SendChatMessage(player, casterMessage, ChatMessageType.Magic);
            }

            if (targetCreature is Player targetPlayer && player != targetPlayer)
            {
                string targetMessage;

                if (spell.IsBeneficial)
                    targetMessage = $"{Name} casts {spell.Name} and restores {boost} points of your {srcVital}.";
                else
                {
                    targetMessage = $"{Name} casts {spell.Name} and drains {Math.Abs(boost)} points of your {srcVital}.";

                    if (creature != null)
                        targetPlayer.SetCurrentAttacker(creature);
                }

                targetPlayer.SendChatMessage(player, targetMessage, ChatMessageType.Magic);
            }

            // FORK: a LANDED Harm leaves Weakened Blood on the target (Blood Mage T2). Applied here, after
            // the damage has resolved, so the applying strike does not amplify itself - the mark is for
            // every life hit that follows, from any caster.
            if (isHarmfulLifeBoost && boost < 0 && targetCreature != this && !PvpClassifier.IsPvp(this, targetCreature) && this is Player weakeningCaster)
                weakeningCaster.TryApplyWeakenedBlood(targetCreature);

            // handle cloak spell proc. A Harm fully absorbed by a pre-write mitigation leaves boost at 0, so
            // the gate also admits the mitigated case (cloakProcPercent set) rather than requiring boost < 0.
            // (rolled above, ahead of Thorns - harmCloakProcRolled; only the cast is deferred here)
            if (harmCloakProcRolled)
            {
                // ensure message is sent after enchantment.Message
                var actionChain = new ActionChain();
                actionChain.AddDelayForOneTick();
                actionChain.AddAction(this, () => Cloak.CompleteSpellProc(targetCreature, this, equippedCloak));
                actionChain.EnqueueChain();
            }

            if (targetCreature != this && targetCreature.IsAlive && spell.VitalDamageType == DamageType.Health && boost < 0)
            {
                // ensure emote process occurs after damage msg
                var emoteChain = new ActionChain();
                emoteChain.AddDelayForOneTick();
                emoteChain.AddAction(targetCreature, () => targetCreature.EmoteManager.OnDamage(creature));
                //if (critical)
                //    emoteChain.AddAction(target, () => target.EmoteManager.OnReceiveCritical(creature));
                emoteChain.EnqueueChain();
            }

            HandleBoostTransferDeath(creature, targetCreature);
        }

        /// <summary>
        /// Returns the boost resistance for a damage type
        /// </summary>
        private static ResistanceType GetBoostResistanceType(DamageType damageType)
        {
            switch (damageType)
            {
                case DamageType.Health:
                    return ResistanceType.HealthBoost;
                case DamageType.Stamina:
                    return ResistanceType.StaminaBoost;
                case DamageType.Mana:
                    return ResistanceType.ManaBoost;
                default:
                    return ResistanceType.Undef;
            }
        }

        /// <summary>
        /// FORK ADDITION - the two caster-weapon damage levers, for LIFE magic.
        ///
        /// A war caster gets both of these at SpellProjectile.CalculateDamage. Martyr's Hecatomb and Curse of
        /// Raven Fury go through SpellProjectile and pick them up there; HARM does not - it resolves entirely
        /// inside HandleCastSpell_Boost - so this method exists for Harm.
        ///
        /// DRAIN is deliberately NOT a caller: it is excluded from the life-vulnerability axis (user,
        /// 2026-08-02) because its TransferCap makes the multiplier misbehave. See the comment in
        /// HandleCastSpell_Transfer.
        ///
        /// The two levers are deliberately separate axes and DO multiply with each other:
        ///   - elementalMod    = "Damage bonus for Blood spells" (PropertyFloat.ElementalDamageMod), the
        ///                       conservative flat multiplier, halved against players by the caster helper.
        ///   - weaponResistMod = "Resistance Cleaving: Health" / Blood Rending, the large multiplier. This one
        ///                       is folded into the single life-vulnerability axis by
        ///                       Creature.GetLifeVulnerabilityMod, so it takes MAX against any other
        ///                       vulnerability rather than multiplying with it.
        ///
        /// Player-cast and PvE only, matching the class-ability and weapon-mod gates in SpellProjectile:
        /// monsters casting Harm at players must not start scaling off gear.
        /// </summary>
        private void GetLifeCasterMods(Creature targetCreature, Spell spell, out float elementalMod, out float weaponResistMod)
        {
            elementalMod = 1.0f;
            weaponResistMod = 1.0f;

            if (this is not Player player || targetCreature == null || targetCreature is Player)
                return;

            var wand = player.GetEquippedWand();

            if (wand == null)
                return;

            var attackSkill = player.GetCreatureSkill(spell.School);

            elementalMod = GetCasterElementalDamageModifier(wand, player, targetCreature, DamageType.Health);
            weaponResistMod = GetWeaponResistanceModifier(wand, player, attackSkill, DamageType.Health, targetCreature);
        }

        /// <summary>
        /// FORK ADDITION - critical hits for the two life spells that resolve OUTSIDE SpellProjectile.
        ///
        /// WHY THIS EXISTS. Every other damage source in the game can crit. War bolts, Martyr's Hecatomb and
        /// Curse of Raven Fury all roll one at SpellProjectile.CalculateDamage:468, which is computed BEFORE
        /// the life/war branch split and so is already shared - Hecatomb has always critted. Harm and Drain
        /// never reach that method, so they were the only damaging spells in the game that could not crit at
        /// all. That is a mechanism gap, not a balance decision.
        ///
        /// NOTE FOR ANYONE READING ace_world.spell: `crit_Freq` DOES NOT GATE THIS, and does not gate spell
        /// crits anywhere. Spell.CritFrequency (Entity/SpellProperties.cs) has ZERO consumers in the whole
        /// server - it is dead data, and its own definition carries the author's "// default: 0, 1, or 0.03?"
        /// hedge. Reading `crit_Freq = 0` off Hecatomb and concluding it cannot crit is a real and repeated
        /// mistake; the only thing that decides a spell crit is GetWeaponMagicCritFrequency.
        ///
        /// MAGNITUDE - and the two systems that feed it, which are easy to conflate:
        ///
        ///   - IMBUES (ImbuedEffectType.CriticalStrike 0x1 / CripplingBlow 0x2) are the strong versions:
        ///     GetCriticalStrikeMod = (baseSkill - 60) / 600 caps at 50% crit chance; GetCripplingBlowMod
        ///     = baseSkill / 60 caps at MaxCripplingBlowMod = 6.0x crit damage.
        ///   - "Biting Strike" and "Crushing Blow" are the WEAKER NON-IMBUE versions, and they are the plain
        ///     properties PropertyFloat.CriticalFrequency 147 and CriticalMultiplier 136 - obtained by
        ///     TINKERING, not imbuing. Both consumers combine property and imbue with Math.Max, so an item
        ///     never benefits from carrying both forms of the same effect.
        ///
        /// The two forms compete for the same weapon: an imbue slot spent on Critical Strike is a slot NOT
        /// spent on a rend, so the typical build imbues a REND and tinkers Crushing Blow / Biting Strike.
        /// A Sanguine caster wants Blood Rending in that slot, so it should be assumed to carry the TINKERED
        /// crit values, not the imbued ones. Do not model this at 50% / 6.0x.
        ///
        /// Expected damage multiplier is `1 + critChance * 0.5 * critDamageMod`. Measured against ace_world
        /// (WeenieType.Caster = 35): of 435 casters, **66 carry CriticalFrequency 147** (0.06 to 0.75) and
        /// **15 carry CriticalMultiplier 136** (1.7 to 3.5). So the values are NOT rare and a caster does not
        /// start from the 5% default - the ledger's own endgame reference caster, ace51989-rynthidtentaclewand,
        /// ships CriticalFrequency 0.30. At 0.30 crit and a 3.0 multiplier the expected damage multiplier is
        /// ~1.45, which is what Harm and Drain were giving up entirely before this change.
        ///
        /// PLAYER-CAST AND PvE ONLY, matching GetLifeCasterMods. 409 creature weenies cast Harm (315 on live
        /// landblocks) and monsters cast Drain too - letting them crit would silently retune a wide swathe of
        /// content that nobody asked to change. The PvE gate also means AugmentationCriticalDefense never
        /// needs consulting here: it only ever mitigates crits taken by a player.
        /// </summary>
        private bool TryLifeCriticalHit(Creature targetCreature, Spell spell, out float critDamageMod)
        {
            critDamageMod = 1.0f;

            if (this is not Player player || targetCreature == null || targetCreature is Player)
                return false;

            var wand = player.GetEquippedWand();
            var attackSkill = player.GetCreatureSkill(spell.School);

            var criticalChance = GetWeaponMagicCritFrequency(wand, player, attackSkill, targetCreature);

            if (ThreadSafeRandom.Next(0.0f, 1.0f) >= criticalChance)
                return false;

            critDamageMod = GetWeaponCritDamageMod(wand, player, attackSkill, targetCreature);

            return true;
        }

        /// <summary>
        /// FORK ADDITION - how far a fellow or summon may stand from a blood mage and still catch the Drain
        /// surplus. Deliberately short: this is a "stand with your healer" range, not a fellowship-wide aura.
        /// </summary>
        internal const float DrainSurplusRange = 10.0f;

        /// <summary>
        /// FORK ADDITION - the visual played on anyone a Drain Health returns health to: the CASTER, once
        /// per cast, and every fellow or summon who catches part of the surplus. Both read this one constant
        /// so the two can never drift to different scripts.
        ///
        /// VERIFIED AGAINST portal.dat, NOT INFERRED FROM THE ENUM NAME. Nothing in this repo plays any
        /// HealthUp* script - even Healer.cs's healing-kit path plays no effect at all - so there was no
        /// in-repo precedent to copy, and the Red/Blue/Yellow suffixes look like arbitrary colours.
        ///
        /// Probing DatManager.PortalDat.SpellTable settles it. All twelve retail Heal Self / Heal Other
        /// tiers (spellIds 5, 6, 1157-1166) carry SpellBase.TargetEffect = 0x1F, which is exactly
        /// PlayScript.HealthUpRed - so this is the script the client already plays for a heal.
        ///
        /// The same probe also shows the suffix is the VITAL, not a palette choice, which is why the
        /// neighbouring values would be wrong here:
        ///   0x1F HealthUpRed      Heal Self / Heal Other          (health up)   &lt;- this one
        ///   0x20 HealthDownRed    Harm and Drain Health Other     (health down)
        ///   0x21 HealthUpBlue     Infuse Mana Other               (mana up)
        ///   0x23 HealthUpYellow   Revitalize Self / Other         (stamina up)
        /// </summary>
        private const PlayScript DrainSurplusHealEffect = PlayScript.HealthUpRed;

        /// <summary>
        /// FORK ADDITION - the eligibility half of Drain Health's surplus cascade (user, 2026-08-03).
        /// See <see cref="DrainSurplusDistribution"/> for the allocation math, and the comment at the
        /// maxDestVitalChange site in HandleCastSpell_Transfer for why the surplus exists at all.
        ///
        /// RECIPIENTS ARE FELLOWS **AND THE CASTER'S OWN SUMMONS** (user, 2026-08-03: "Transfusion should
        /// also work on player summons in range"). That is why this returns List&lt;Creature&gt; rather than
        /// List&lt;Player&gt;: a Pet is a Creature, not a Player, and it has no session to send chat to - see
        /// the payout loop in HandleCastSpell_Transfer, which routes a summon's heal notice to its OWNER.
        /// A summon is subject to exactly the same per-recipient filters as a fellow (alive, caster's own
        /// landblock, within <see cref="DrainSurplusRange"/> of the caster, actually missing health).
        ///
        /// ONLY THE CASTER'S OWN SUMMONS, never a fellow's. The only reads are Player.CurrentActivePet and
        /// Player.SecondaryActivePet off the CASTER; SecondaryActivePet is usually null because it exists
        /// only for holders of the separate Summon 2x ability.
        ///
        /// THE CASCADE IS A CLASS ABILITY, NOT BASE BEHAVIOUR (user, 2026-08-03). It is gated on the Blood
        /// Mage skill "Transfusion" (<see cref="ClassAbilityId.Transfusion"/>), a T1 entry with 3 ranks at
        /// cost 1/1/1. Rank does NOT change the drain: it sets the DELIVERY FRACTION of the surplus
        /// (40/70/100%), plus an additive, deliberately uncapped Healing rider. See
        /// <see cref="DrainSurplusDistribution.ShareFraction"/> for why a share above 100% is safe.
        ///
        /// DO NOT "FIX" THE ZERO-DRAIN CASE FOR EVERYONE. Retail bounds the transfer by the caster's own
        /// missing health, so a life caster at full health drains for ZERO - the scalar in
        /// HandleCastSpell_Transfer is literally 0. That looks like a bug and it is not: it is retail, and
        /// as of this ruling it is the intended baseline. Transfusion is the Blood Mage's answer to it, and
        /// lifting the restriction school-wide would delete the entire reason the ability exists. If a
        /// future session wants full-value Drain for non-Blood-Mages, that is a design decision for the
        /// repo owner, not a cleanup.
        ///
        /// Returns null - meaning "behave exactly as retail" - unless ALL of the following hold. A caster
        /// without Transfusion, with neither a fellowship nor a summon, or with recipients present but none
        /// of them eligible, takes the null path and is byte-identical to the old behaviour.
        ///
        ///  - the spell is a Health drain whose destination is also Health. The Source check matches the
        ///    existing crit gate in this method; the Destination check is what makes it safe to add MISSING
        ///    HEALTH to maxDestVitalChange, which is otherwise a missing-mana or missing-stamina figure.
        ///    Stamina and Mana drains keep retail behaviour untouched.
        ///  - PLAYER-CAST AND PvE ONLY, the same gate as TryLifeCriticalHit / GetLifeCasterMods: the caster
        ///    is a Player, the caster is the transfer destination, and the drained target is NOT a Player.
        ///    Monsters casting Drain are completely unaffected, and this never becomes a PvP lever.
        ///  - the caster has learned Transfusion (rank >= 1). Rank 0 is the retail path; rank 1+ scales the
        ///    delivered share, never the drain, via the shareFraction out parameter.
        ///
        /// NOTE THAT THE CRIT WORK IS DELIBERATELY NOT GATED. TryLifeCriticalHit, the Harm crit and the
        /// crit-raised Drain TransferCap are SCHOOL-WIDE mechanism fixes for life magic - Harm and Drain
        /// were the only damaging spells in the game that could not crit at all - and they are not class
        /// abilities. Only the cascade is behind Transfusion.
        ///
        /// A recipient is eligible when they are in the caster's fellowship OR are one of the caster's own
        /// summons (either pet slot or their own fighting mule), are not the caster, are alive, are on the CASTER'S OWN LANDBLOCK, and are within
        /// <see cref="DrainSurplusRange"/> of the caster. Two more recipient kinds follow, each with its own scan: World Events Hold
        /// envoys, then the Allegiance Avatar's fighter (a Gauntlet run's or a private event's, any Blood Mage in reach; its share is
        /// raw heal points through the shared kit heal bucket).
        ///
        /// THE LANDBLOCK FILTER IS A DELIBERATE APPROXIMATION, NOT A BUG (user-accepted, 2026-08-03). A
        /// fellow standing 5m away but across a landblock boundary is excluded. It is filtered FIRST, before
        /// any distance math, so every Location read stays on this landblock's own tick thread. Do not
        /// "fix" it by widening the check - reading a position owned by another landblock's thread is the
        /// thing this is avoiding, and the lost edge case is worth far less than that.
        ///
        /// Cost: one pass over the fellowship roster per Drain cast, plus three direct property reads for the
        /// summons. Fellowship.MaxFellows defaults to 20 and is hard-clamped to 100 (Entity/Fellowship.cs),
        /// so the worst case is a 103-element scan on a spell that already does far more work than that.
        /// No caching, and none is wanted.
        ///
        /// NAMING: the out parameters stay fellowMissing / fellowMissingTotal, and the returned list is
        /// still the "fellows" list at the call site, because that accounting is what feeds
        /// <see cref="DrainSurplusDistribution.Distribute"/> unchanged. Read "fellow" throughout this
        /// mechanic as "surplus recipient" - a fellowship member or one of the caster's own summons.
        /// </summary>
        private List<Creature> GetDrainSurplusFellows(Spell spell, bool isDrain, Creature destination, Creature targetCreature, out List<uint> fellowMissing, out ulong fellowMissingTotal, out double shareFraction, out List<Creature> dryFighters, bool isSecondaryStrike = false)
        {
            dryFighters = null;
            fellowMissing = null;
            fellowMissingTotal = 0;
            shareFraction = 0.0;

            // spell shape first, so a non-drain transfer never pays for a class-ability or fellowship lookup
            if (!DrainSurplusEligibility.SpellQualifies(isDrain, spell.Source, spell.Destination))
                return null;

            var caster = this as Player;

            // THE CLASS GATE lives in here: transfusionRank. The cascade is the Blood Mage ability
            // "Transfusion", not base life magic. Rank 0 returns null and Drain behaves exactly as retail -
            // see the doc comment above for why that baseline is intended, not a bug to fix school-wide.
            //
            // A null caster (a monster) short-circuits both lookups below to their defaults, so a monster
            // casting Drain still touches neither the class-ability cache nor a fellowship.
            // A raw rank read (A5), so it takes the class ability mask itself: under the PK facet rule or the PvP
            // arena mask Transfusion reads as rank 0 and Drain behaves exactly as retail.
            var transfusionRank = caster == null || caster.ClassAbilitySuppressed ? 0 : caster.GetClassAbilityRank(ClassAbilityId.Transfusion);

            // World Events Hold: the protected envoys in reach (Transfusion feeds them too). Scanned only for a Blood Mage
            // who has the ability, so every other Drain pays nothing; null after the scan when no envoy qualifies.
            // The scan follows every scalar gate (caster is the destination, a PvE victim) and runs on the primary strike
            // only: Crimson Harvest re-enters here per secondary target and must not bid for envoys again.
            var holdKnights = !isSecondaryStrike && caster != null && destination == caster
                && targetCreature != null && targetCreature is not Player && transfusionRank >= 1
                ? ACE.Server.WorldEvents.WorldEventHooks.HoldTransfusionKnights(caster) : null;

            // The Allegiance Avatar's fighter (a Gauntlet run's or a private event's) in reach: fed like an envoy, through the kit heal
            // bucket (see GauntletHooks.TransfusionFighters). Same gates, same primary-strike-only rule.
            var avatarFighters = !isSecondaryStrike && caster != null && destination == caster
                && targetCreature != null && targetCreature is not Player && transfusionRank >= 1
                ? ACE.Server.Avatars.Gauntlet.GauntletHooks.TransfusionFighters(caster) : null;

            // hasFellowship OR hasSummon: a solo Blood Mage with a hurt pet beside them is a real cascade
            // target, so a fellowship is no longer required (user, 2026-08-03). Both are PRESENCE checks -
            // the alive/landblock/range/missing filters run below on fellows and summons alike.
            if (!DrainSurplusEligibility.CasterQualifies(
                    casterIsPlayer: caster != null,
                    casterIsTransferDestination: caster != null && destination == caster,
                    targetIsEligibleVictim: targetCreature != null && targetCreature is not Player,
                    transfusionRank: transfusionRank,
                    hasFellowship: caster?.Fellowship != null,
                    hasSummon: HasOwnDrainSummon(caster),
                    hasHoldKnight: holdKnights != null,
                    hasAvatarFighter: avatarFighters != null))
                return null;

            // How much of the surplus is DELIVERED. Rank sets the base fraction (40/70/100%); the Healing
            // rider is additive on top and uncapped, so a skilled healer passes on more than the drain
            // produced. This is delivery only - it never touches srcVitalChange, TransferCap or the caster's
            // own share, which is exactly why Drain damage is identical at every rank of Transfusion.
            shareFraction = TransfusionAbility.ShareFraction(caster, transfusionRank);

            var casterLandblock = caster.CurrentLandblock;
            var casterLocation = caster.Location;

            if (casterLandblock == null || casterLocation == null)
                return null;

            // fellows first, then the caster's own summons (see CollectDrainSurplusRecipients)
            var results = CollectDrainSurplusRecipients(caster, caster.Fellowship?.GetFellowshipMembers().Values,
                casterLandblock, casterLocation, out var missingByRecipient, out var missingTotal);

            // World Events Hold envoys, after the summons. Their "missing" is the raw player-heal points they ask for
            // (HoldTransfusionKnightDemand), so the split stays in one unit; the payout queues it as a player heal.
            if (holdKnights != null)
            {
                foreach (var knight in holdKnights)
                {
                    var demand = ACE.Server.WorldEvents.WorldEventHooks.HoldTransfusionKnightDemand(knight);

                    if (demand == 0 || (results != null && results.Contains(knight)))
                        continue;

                    results ??= new List<Creature>();
                    missingByRecipient ??= new List<uint>();

                    results.Add(knight);
                    missingByRecipient.Add(demand);

                    missingTotal += demand;
                }
            }

            // The Avatar fighter, last. Its "missing" is the raw heal points its kit bucket would accept right now
            // (TransfusionDemand), so the split stays in one unit and surplus is not spent on a heal the bucket refuses.
            if (avatarFighters != null)
            {
                var now = ACE.Common.Time.GetUnixTime();

                foreach (var fighter in avatarFighters)
                {
                    var demand = ACE.Server.Avatars.Gauntlet.GauntletHooks.TransfusionDemand(fighter, now);

                    // a hurt fighter whose heal budget is dry is skipped, and collected so the caster can be told once a
                    // surplus really is passed over (owner ruling 2026-12-03; sent at the payout, never from this scan)
                    if (demand == 0 && ACE.Server.Avatars.Gauntlet.GauntletHooks.IsTransfusionBudgetDry(fighter, demand))
                        (dryFighters ??= new List<Creature>()).Add(fighter);

                    if (demand == 0 || (results != null && results.Contains(fighter)))
                        continue;

                    results ??= new List<Creature>();
                    missingByRecipient ??= new List<uint>();

                    results.Add(fighter);
                    missingByRecipient.Add(demand);

                    missingTotal += demand;
                }
            }

            fellowMissing = missingByRecipient;
            fellowMissingTotal = missingTotal;

            return results;
        }

        /// <summary>
        /// Whether the caster has a summon of their own out for Drain Health's surplus: either pet slot, or their own fighting mule
        /// (<see cref="Player.CombatMule"/>, which holds no pet slot). A presence check only, the same granularity as the fellowship
        /// check beside it (DrainSurplusEligibility.CasterQualifies). False for a null caster (a monster).
        /// </summary>
        internal static bool HasOwnDrainSummon(Player caster) =>
            caster?.CurrentActivePet != null || caster?.SecondaryActivePet != null || caster?.CombatMule != null;

        /// <summary>
        /// The fellowship members and the caster's own summons that Drain Health's surplus may reach, in recipient order, with each
        /// one's missing health. World Events envoys and Avatar fighters are appended by the caller, after these. Null lists when
        /// nobody qualifies.
        /// </summary>
        internal static List<Creature> CollectDrainSurplusRecipients(Player caster, IEnumerable<Creature> fellows, Landblock casterLandblock,
            Position casterLocation, out List<uint> missingByRecipient, out ulong total)
        {
            List<Creature> results = null;
            List<uint> missingAmounts = null;
            ulong missingTotal = 0;

            // The per-recipient filter, identical for fellows and summons. A local function rather than a
            // method because it closes over the caster's landblock and location, which the caller reads exactly
            // once; note it cannot capture the out parameters directly (C# forbids that), so the totals are
            // accumulated into locals and handed to the out parameters at the end.
            void TryAddRecipient(Creature recipient)
            {
                if (recipient == null || recipient == caster || recipient.IsDestroyed || !recipient.IsAlive)
                    return;

                // landblock first - see the approximation note on GetDrainSurplusFellows
                if (recipient.CurrentLandblock != casterLandblock)
                    return;

                if (recipient.Location == null || casterLocation.DistanceTo(recipient.Location) > DrainSurplusRange)
                    return;

                var missing = recipient.Health.Missing;

                if (missing == 0)
                    return;

                // a recipient must never appear twice, or Distribute would hand them two shares against one
                // pool of missing health. Fellowship members are unique by construction; the summon slots are
                // the case this actually guards, since nothing structurally forbids the same Pet object
                // sitting in both CurrentActivePet and SecondaryActivePet.
                if (results != null && results.Contains(recipient))
                    return;

                results ??= new List<Creature>();
                missingAmounts ??= new List<uint>();

                results.Add(recipient);
                missingAmounts.Add(missing);

                missingTotal += missing;
            }

            // fellows first, then summons. The order is what Distribute's largest-remainder tie-break reads,
            // so it must stay deterministic - it is index order, not an arbitrary enumeration.
            if (fellows != null)
            {
                foreach (var fellow in fellows)
                    TryAddRecipient(fellow);
            }

            // THE CASTER'S OWN SUMMONS ONLY. Never a fellow's pet or mule - these three properties are read off the
            // caster and nowhere else. SecondaryActivePet is null unless the caster holds Summon 2x. CombatMule is
            // the caster's own fighting mule; it is healed like a pet, in a mule duel too, as any player heal is.
            TryAddRecipient(caster.CurrentActivePet);
            TryAddRecipient(caster.SecondaryActivePet);
            TryAddRecipient(caster.CombatMule);

            missingByRecipient = missingAmounts;
            total = missingTotal;

            return results;
        }

        /// <summary>
        /// Returns the drain resistance for a damage type
        /// </summary>
        private static ResistanceType GetDrainResistanceType(DamageType damageType)
        {
            switch (damageType)
            {
                case DamageType.Health:
                    return ResistanceType.HealthDrain;
                case DamageType.Stamina:
                    return ResistanceType.StaminaDrain;
                case DamageType.Mana:
                    return ResistanceType.ManaDrain;
                default:
                    return ResistanceType.Undef;
            }
        }

        /// <summary>
        /// Returns the boost resistance type for a vital
        /// </summary>
        private static ResistanceType GetBoostResistanceType(PropertyAttribute2nd vital)
        {
            switch (vital)
            {
                case PropertyAttribute2nd.Health:
                    return ResistanceType.HealthBoost;
                case PropertyAttribute2nd.Stamina:
                    return ResistanceType.StaminaBoost;
                case PropertyAttribute2nd.Mana:
                    return ResistanceType.ManaBoost;
                default:
                    return ResistanceType.Undef;
            }
        }

        /// <summary>
        /// Returns the drain resistance type for a vital
        /// </summary>
        private static ResistanceType GetDrainResistanceType(PropertyAttribute2nd vital)
        {
            switch (vital)
            {
                case PropertyAttribute2nd.Health:
                    return ResistanceType.HealthDrain;
                case PropertyAttribute2nd.Stamina:
                    return ResistanceType.StaminaDrain;
                case PropertyAttribute2nd.Mana:
                    return ResistanceType.ManaDrain;
                default:
                    return ResistanceType.Undef;
            }
        }

        /// <summary>
        /// Checks for death from a boost / transfer spell
        /// </summary>
        private void HandleBoostTransferDeath(Creature caster, Creature target)
        {
            if (caster != null && caster.IsDead)
            {
                caster.OnDeath(caster.DamageHistory.LastDamager, DamageType.Health, false);
                caster.Die();
            }

            if (target != null && target.IsDead && target != caster)
            {
                target.OnDeath(target.DamageHistory.LastDamager, DamageType.Health, false);
                target.Die();
            }
        }

        /// <summary>
        /// A Health transfer's loss after the MONSTER victim's combat effects (an immune or warded monster), and the
        /// caster's gain scaled to match: the gain the transfer would have paid for the absorbed loss
        /// (PvpRules.RecomputeDrainGain: never raised, so the missing-health and TransferCap bounds already on
        /// <paramref name="gain"/> stand). An unchanged loss leaves the gain untouched. No free heal from a monster
        /// that took nothing (orchestrator ruling 2026-10-19).
        /// </summary>
        internal static (uint Loss, uint Gain) MonsterDrainAfterAbsorb(Creature victim, WorldObject caster, uint loss, uint gain, float lossPercent, float boostMod)
        {
            var absorbed = victim.AbsorbMonsterEffectDamage(caster, DamageType.Health, loss, IncomingDamageOrigin.DirectHit);

            if (absorbed >= loss)
                return (loss, gain);

            return (absorbed, PvpRules.RecomputeDrainGain(absorbed, gain, lossPercent, boostMod));
        }

        /// <summary>
        /// Handles casting SpellType.Transfer spells
        /// usually for Life Magic, ie. Stamina to Mana, Drain
        /// </summary>
        /// <param name="isSecondaryStrike">
        /// TRUE for one of Crimson Harvest's extra targets. It is the RE-ENTRY GUARD as well as a flag: a
        /// secondary strike never fans out again (so a pack cannot chain into an unbounded harvest) and
        /// never grants a second Blood Charge, which is what makes "at most one charge per cast" true no
        /// matter how many creatures the drain touches. Everything else about a secondary strike - its own
        /// TransferCap, its own resistance roll, its own heal back to the caster, its own Weakened Blood
        /// mark - is deliberately identical to a primary one.
        /// </param>
        private void HandleCastSpell_Transfer(Spell spell, Creature targetCreature, bool isSecondaryStrike = false)
        {
            var player = this as Player;
            var creature = this as Creature;

            var targetPlayer = targetCreature as Player;

            // prevent double deaths from indirect casts
            // caster is already checked in player/monster, and re-checking caster here would break death emotes such as bunny smite
            if (targetCreature != null && targetCreature.IsDead)
                return;

            // source and destination can be the same creature, or different creatures
            var caster = this as Creature;
            var transferSource = spell.TransferFlags.HasFlag(TransferFlags.CasterSource) ? caster : targetCreature;
            var destination = spell.TransferFlags.HasFlag(TransferFlags.CasterDestination) ? caster : targetCreature;

            // Calculate vital changes
            uint srcVitalChange, destVitalChange;

            // Drain Resistances - allows one to partially resist drain health/stamina/mana and harm attacks (not including other life transfer spells).
            var isDrain = spell.TransferFlags.HasFlag(TransferFlags.TargetSource | TransferFlags.CasterDestination);

            // DELIBERATELY RETAIL - Drain is EXCLUDED from the life-vulnerability axis (user, 2026-08-02):
            // "Lets exclude drains from the blood rend/vuln. I have thoughts for making drains better, but I
            // think the multiplier is too much. Blood rend/vuln should apply to harm, heca, raven."
            //
            // Blood Rending, "Resistance Cleaving: Health" and Weakened Blood's vulnerability reach Harm and
            // every other Health-damage spell that is not a Drain (Martyr's Hecatomb, Curse of Raven Fury,
            // Bloodstone Bolt and the like). Drain is left alone because its TransferCap makes the
            // multiplier behave unlike every other spell: the cap binds against anything worth draining, so
            // scaling the roll alone is invisible and scaling the CAP turns a 200-point filler into a
            // 775-point primary nuke that also heals. Modelling put a cap-scaled Drain slightly AHEAD of a
            // war bolt per cast while still returning 35% of itself as health - the wrong shape for the
            // builder spell in the kit. Drain gets its own treatment separately.
            //
            // A LANDED DRAIN CAN STILL APPLY THE MARK (it is a proc like any damaging Life Magic spell) - see
            // the Weakened Blood block at the end of this method. The ruling is about who the multiplier
            // reaches, not about who can apply it, so a blood mage's Drain can still set up every Harm and
            // Hecatomb that follows, including a fellow's.
            //
            // THE WEAPON HALF NEEDS NO GATE, THE CAST HALF DOES. GetLifeVulnerabilityMod defaults its
            // weaponResistanceMod to 1.0, so simply not passing one leaves Blood Rending out - that much was
            // always true. Weakened Blood lives INSIDE that method and would therefore arrive uninvited, so
            // the Health branch reads GetHealthDrainResistanceOnly() instead: the same
            // ResistHealthDrain * natural * LifeResistRating product, with the vulnerability term left off.
            // That is byte-identical to what GetResistanceMod(HealthDrain) returned before the mark existed.
            // Mana and Stamina drains never touch the axis at all, so they keep the plain call.
            var drainMod = 1.0f;

            if (isDrain)
            {
                drainMod = !WeakenedBloodMath.DamageBenefits(spell.MetaSpellType) && spell.Source == PropertyAttribute2nd.Health
                    ? (float)transferSource.GetHealthDrainResistanceOnly()
                    : (float)transferSource.GetResistanceMod(GetDrainResistanceType(spell.Source));
            }

            srcVitalChange = (uint)Math.Round(transferSource.GetCreatureVital(spell.Source).Current * spell.Proportion * drainMod);

            // FORK: Drain can now CRITICALLY HIT, and a crit RAISES ITS CAP (user, 2026-08-03).
            //
            // The cap is the whole mechanism for Drain - the proportional roll binds against it on anything
            // worth draining, so a crit that scaled only the roll would be invisible. Scaling the cap is what
            // a Drain crit has to mean.
            //
            // The multiplier matches the Harm/Hecatomb crit formula exactly (1 + 0.5 * critDamageMod), so all
            // four life spells crit by the same rule.
            //
            // NOTE THIS IS NOT THE 2026-08-02 RULING BEING REVERSED. That ruling excluded Drain from the
            // life-VULNERABILITY axis - an always-on multiplier from Blood Rending / Weakened Blood - because a
            // permanently cap-scaled Drain becomes a primary nuke that also heals. A crit is probabilistic and
            // costs the player nothing to build around, so the sustained value moves by the crit RATE, not by
            // the full multiplier. Drain remains off the vulnerability axis: drainMod above is still retail.
            var drainCritCapMod = 1.0f;

            if (isDrain && spell.Source == PropertyAttribute2nd.Health
                && TryLifeCriticalHit(targetCreature, spell, out var drainCritDamageMod))
            {
                drainCritCapMod = 1.0f + 0.5f * drainCritDamageMod;
            }

            // TransferCap caps both srcVitalChange and destVitalChange
            // https://asheron.fandom.com/wiki/Announcements_-_2003/01_-_The_Slumbering_Giant#Letter_to_the_Players
            //
            // The crit-raised cap MUST be used at BOTH cap sites. The destination cap below feeds an overflow
            // rescale that drags srcVitalChange back down with it, so raising only the source cap would be
            // silently undone by that rescale on any target worth critting. The heal is still bounded by the
            // caster's ACTUAL missing health (maxDestVitalChange takes the min), so a healthy blood mage gains
            // damage from the crit without gaining a windfall heal. (Hemomancy no longer touches Drain: its
            // heal-armed damage buff deliberately excludes it.)
            var effectiveTransferCap = spell.TransferCap != 0
                ? (int)Math.Round(spell.TransferCap * drainCritCapMod)
                : 0;

            if (effectiveTransferCap != 0 && srcVitalChange > effectiveTransferCap)
                srcVitalChange = (uint)effectiveTransferCap;

            // should healing resistances be applied here?
            var boostMod = isDrain ? (float)destination.GetResistanceMod(GetBoostResistanceType(spell.Destination)) : 1.0f;

            destVitalChange = (uint)Math.Round(srcVitalChange * (1.0f - spell.LossPercent) * boostMod);

            // scale srcVitalChange to destVitalChange?
            var missingDest = destination.GetCreatureVital(spell.Destination).Missing;

            // Allegiance Gauntlet: a player's heal transfer on the Avatar fighter may heal only what its ten-second budget
            // accepts now (HealTransferDemand: raw heal points, the unit destVitalChange is in, no 250-point ceiling), so the overflow rescale below
            // scales the source cost down with it and a dry budget costs the source nothing. One type test otherwise.
            // May run from a neighbouring landblock's thread (the caster's); it reads only the fighter's Health, its volatile Owner / IsDead, and the lock-protected kitTokens.
            if (this is Player && ACE.Server.Avatars.Gauntlet.GauntletHooks.IsHealTransferOnFighter(destination, spell))
                missingDest = Math.Min(missingDest, ACE.Server.Avatars.Gauntlet.GauntletHooks.HealTransferDemand(destination, ACE.Common.Time.GetUnixTime()));

            // FORK: a Health drain's SURPLUS now flows to nearby fellows AND to the caster's own summons
            // instead of being thrown away (user, 2026-08-03).
            //
            // Retail bounds maxDestVitalChange by the caster's OWN missing health, and the overflow branch
            // below scales srcVitalChange down by the same ratio - so a caster at full health has
            // missingDest == 0, the scalar is 0, and DRAIN DEALS ZERO DAMAGE. That is the bug: the spell is
            // dead weight exactly when the blood mage is healthy.
            //
            // The fix widens the RECEIVING capacity to the caster plus their eligible fellows and summons, so
            // the drain stops being scaled away. A SOLO caster at full health with one hurt pet in range is
            // the case this must reach: fellowMissingTotal carries the summon's missing health exactly as it
            // carries a fellow's, or the transfer would still be capped to zero and the drain would do
            // nothing. It does NOT widen the ceiling: effectiveTransferCap still clamps
            // maxDestVitalChange immediately below, so the most a single cast can ever move is unchanged.
            // The drain simply reaches that cap more often.
            var drainFellows = GetDrainSurplusFellows(spell, isDrain, destination, targetCreature, out var fellowMissing, out var fellowMissingTotal, out var drainShareFraction, out var dryFighters, isSecondaryStrike);

            // Allegiance Gauntlet: the surplus this cast offers past the caster's own missing health, BEFORE the recipient cap
            // below (a dry fighter adds no missing health, so with no other recipient the cap would hide the surplus it passed
            // over), bounded by the transfer cap and with the Transfusion share applied, as the payout applies it. Read only
            // when a dry fighter was found (the dry-budget line); 0 otherwise.
            var offeredSurplus = dryFighters != null
                ? ACE.Server.Avatars.Gauntlet.GauntletHooks.OfferedDrainSurplus(destVitalChange, effectiveTransferCap, missingDest, drainShareFraction) : 0u;

            var maxDestVitalChange = missingDest;

            if (fellowMissingTotal > 0)
                maxDestVitalChange = (uint)Math.Min(uint.MaxValue, (ulong)missingDest + fellowMissingTotal);

            if (effectiveTransferCap != 0 && maxDestVitalChange > effectiveTransferCap)
                maxDestVitalChange = (uint)effectiveTransferCap;

            if (destVitalChange > maxDestVitalChange)
            {
                var scalar = (float)maxDestVitalChange / destVitalChange;

                srcVitalChange = (uint)Math.Round(srcVitalChange * scalar);
                destVitalChange = maxDestVitalChange;
            }

            // Summoner casters (Docs/SummonerCasters/DESIGN.md): the live focus multiplier, read at the hit
            if (isDrain && spell.Source == PropertyAttribute2nd.Health && srcVitalChange > 0)
            {
                // the wielder cut is deliberately not applied to drains (damage or recoup): pet halves only
                var summonerMod = SummonerFocus.PetHitMod(this, transferSource);

                if (summonerMod != 1.0f)
                {
                    srcVitalChange = (uint)Math.Round(srcVitalChange * summonerMod);

                    destVitalChange = PvpRules.RecomputeDrainGain(srcVitalChange, destVitalChange, spell.LossPercent, boostMod: boostMod);
                }
            }

            // PvP rules choke point C4 (Docs/Pvp/DESIGN.md "PvP rules (levers)"): the per-hit damage cap on a Drain
            // Health's source loss, after every TransferCap / overflow bound above and before the cloak proc and
            // the pre-write mitigations below. The caster's gain is recomputed from the CAPPED loss (never raised),
            // so a capped drain cannot still heal the caster for the uncapped amount. Each Crimson Harvest strike
            // re-enters this method, so each is capped on its own. A no-op unless the caster and the drained
            // target are two distinct players.
            if (isDrain && spell.Source == PropertyAttribute2nd.Health)
            {
                // PvP rules choke point N4: effective-HP normalization of the source's loss, pre-cap. A lowered loss
                // lowers the caster's gain the same way the cap does (never raised); a raised loss leaves the gain as is.
                var normalizedDrain = PvpRules.ApplyHealthNormalization(PvpChokePoint.N4, this, transferSource, srcVitalChange);

                if (normalizedDrain != srcVitalChange)
                {
                    srcVitalChange = normalizedDrain;
                    destVitalChange = PvpRules.RecomputeDrainGain(normalizedDrain, destVitalChange, spell.LossPercent, boostMod);
                }

                var cappedDrain = PvpRules.ApplyDamageCap(PvpChokePoint.C4, this, transferSource, srcVitalChange);

                if (cappedDrain < srcVitalChange)
                {
                    srcVitalChange = cappedDrain;
                    destVitalChange = PvpRules.RecomputeDrainGain(srcVitalChange, destVitalChange, spell.LossPercent, boostMod);
                }
            }

            // Pinning Shot damage reduction rider, read site 4 of 4 (PinReductionMath documents all four): a monster carrying
            // a live pin reduction drains a player or a combat pet for less. Drain HEALTH only, applied ONCE, on the final
            // loss and BEFORE the cloak damage proc and the cloakProcPercent capture below. The caster's gain is
            // recomputed from the reduced loss through PvpRules.RecomputeDrainGain, which only ever LOWERS it (the C4 cap's
            // recompute), so a pinned drainer also heals less. The uint rounding is the site's own Math.Round.
            if (isDrain && spell.Source == PropertyAttribute2nd.Health && srcVitalChange > 0 && PinReductionMath.AppliesTo(caster, transferSource))
            {
                var pinMod = caster.GetPinOutgoingDamageMod();

                if (pinMod != 1.0f)
                {
                    srcVitalChange = (uint)Math.Round(srcVitalChange * pinMod);

                    destVitalChange = PvpRules.RecomputeDrainGain(srcVitalChange, destVitalChange, spell.LossPercent, boostMod: boostMod);
                }
            }

            // Drift Tiers: a tier creature's Health drain on a player takes its tier's damage dial (drift_tier_<tier>_damage_mult),
            // on the final loss, before the cloak proc and its percent capture (the pin rider's place). The caster's gain is
            // recomputed through PvpRules.RecomputeDrainGain, which never raises it, so a raised drain does not also heal more.
            if (isDrain && spell.Source == PropertyAttribute2nd.Health && srcVitalChange > 0 && transferSource is Player)
            {
                var driftMult = ACE.Server.DriftTiers.DriftDifficulty.PlayerDamageMult(caster);

                if (driftMult != 1.0)
                {
                    srcVitalChange = (uint)Math.Round(srcVitalChange * driftMult);

                    destVitalChange = PvpRules.RecomputeDrainGain(srcVitalChange, destVitalChange, spell.LossPercent, boostMod: boostMod);
                }
            }

            // handle cloak damage procs for drain health other
            var equippedCloak = targetCreature?.EquippedCloak;

            if (isDrain && spell.Source == PropertyAttribute2nd.Health)
            {
                var percent = (float)srcVitalChange / targetCreature.Health.MaxValue;

                if (equippedCloak != null && Cloak.HasDamageProc(equippedCloak) && Cloak.RollProc(equippedCloak, percent))
                {
                    var reduced = Cloak.GetReducedAmount(this, targetCreature, srcVitalChange);

                    Cloak.ShowMessage(targetCreature, this, srcVitalChange, reduced);

                    srcVitalChange = reduced;
                    destVitalChange = PvpRules.DrainGainFromLoss(srcVitalChange, spell.LossPercent, boostMod);
                }
            }

            // Monster combat effects on a Health transfer's victim (Pinnacle review C5), the FOURTH path by which damage
            // reaches a monster (Creature.AbsorbMonsterEffectDamage's doc comment lists the other three). It sits HERE,
            // ahead of the fellow split, and not at the Health write: an immune or warded MONSTER that loses less must
            // also feed less (orchestrator ruling 2026-10-19, no free heal), so the caster's pool - and therefore the
            // fellow and summon surplus split just below - is rescaled to what was really drained. A PLAYER victim's
            // wards still run at the Health write and deliberately leave the gain whole (see the comment there).
            // Only a drain of SOMEONE ELSE: a caster-source transfer drains the caster itself and is no attack. A
            // Transfer has no proc flag, so a drain that lands is a DirectHit. A creature with no incoming-damage
            // effect returns the amount unchanged, and the gain is then untouched.
            if (spell.Source == PropertyAttribute2nd.Health && transferSource is not Player && !ReferenceEquals(transferSource, caster) && srcVitalChange > 0)
                (srcVitalChange, destVitalChange) = MonsterDrainAfterAbsorb(transferSource, this, srcVitalChange, destVitalChange, spell.LossPercent, boostMod);

            // FORK: split the (already capped) destination transfer between the caster and their recipients
            // (fellows and their own summons).
            //
            // This sits AFTER the cloak proc block on purpose - that block can recompute destVitalChange
            // downward, and the caster must be paid out of the FINAL number. The caster is served first, up
            // to their own missing health; only what they cannot absorb is offered to the fellows.
            //
            // The Transfusion share fraction is applied HERE and nowhere else - after effectiveTransferCap,
            // after the destination cap, after the overflow rescale and after the cloak proc. Every cap has
            // already run against the full surplus, so the caster's own share and srcVitalChange (the actual
            // drain damage) are byte-identical at every rank of the ability. The rank changes only how much
            // of what the caster COULD NOT USE gets passed on.
            uint[] fellowShares = null;

            // Allegiance Gauntlet: a dry fighter in reach is reported only when this cast really offered a surplus (computed
            // above, before the recipient cap): once per cast, primary strike only (the scan is), throttled per caster.
            if (dryFighters != null)
                ACE.Server.Avatars.Gauntlet.GauntletHooks.TryTellTransfusionBudgetDry(this as Player, dryFighters, offeredSurplus, ACE.Common.Time.GetUnixTime());

            if (drainFellows != null && destVitalChange > missingDest)
            {
                var deliveredSurplus = DrainSurplusDistribution.ApplyShare(destVitalChange - missingDest, drainShareFraction);

                fellowShares = DrainSurplusDistribution.Distribute(deliveredSurplus, fellowMissing);

                destVitalChange = missingDest;
            }

            // PvP rules choke point HL5 (Docs/Pvp/DESIGN.md "PvP rules (levers)"): pvp_healing_mod on the CASTER's own
            // share of a Drain / Transfer's HEALTH GAIN, keyed on the caster (destination) alone. Only
            // destVitalChange is scaled - srcVitalChange (the drained source's loss) is untouched. Placed AFTER C4
            // and the cloak proc above (both recompute destVitalChange from the loss and would undo an earlier
            // scale) and AFTER the fellow split, which runs on the UNSCALED pool so the missing-health math is
            // unchanged. Each fellow's share is scaled separately, keyed on THAT fellow, at HL5F in the payout loop
            // below - so an arena-bound fellow of an unbound caster is scaled and an unbound fellow of an
            // arena-bound caster is not (and reads no setting).
            if (PvpRules.HealsHealth(spell.Destination))
                destVitalChange = PvpRules.ApplyHealingModToRecipient(PvpChokePoint.HL5, destination, destVitalChange);

            string srcVital, destVital;

            // set only by the Health case below: the player a Drain Health landed on, answered by Thorns after
            // the destination write
            Player thornsDrainTarget = null;

            // set only by the Health case below, for a PLAYER victim: the loss going INTO the pre-write
            // mitigation as a fraction of max health, which the cloak spell proc rolls on so an absorbed drain
            // still counts as a hit for proc chance. Null otherwise; the proc then rolls on srcVitalChange.
            float? cloakProcPercent = null;

            // Apply the change in vitals to the source
            switch (spell.Source)
            {
                case PropertyAttribute2nd.Mana:
                    srcVital = "mana";
                    srcVitalChange = (uint)-transferSource.UpdateVitalDelta(transferSource.Mana, -(int)srcVitalChange);

                    // World Events combat contact (2026-10-04 follow-up): Drain Mana writes no health, so it
                    // never reaches DamageHistory.Add. A caster-source transfer is self (victim == attacker);
                    // OnCombatContact refuses that explicitly with its ReferenceEquals check.
                    ACE.Server.WorldEvents.WorldEventHooks.OnCombatContact(transferSource, this);
                    break;
                case PropertyAttribute2nd.Stamina:
                    srcVital = "stamina";
                    srcVitalChange = (uint)-transferSource.UpdateVitalDelta(transferSource.Stamina, -(int)srcVitalChange);

                    // World Events combat contact, as above, for Drain Stamina.
                    ACE.Server.WorldEvents.WorldEventHooks.OnCombatContact(transferSource, this);
                    break;
                default:   // Health
                    srcVital = "health";

                    // Pre-write class ability mitigation (Sanguine Ward, then Mana Barrier). A Drain Health
                    // writes the victim's Health straight to the vital just below and never reaches
                    // Player.TakeDamage, so a mitigation wired only there does nothing against a drain -
                    // this is one of the five sites the hook must be called from. A REDUCTION applied ahead
                    // of the vital write, so the write, DamageHistory, the summon damage feed and
                    // HandleBoostTransferDeath at the end of the method all see the post-mitigation number.
                    //
                    // IT USED TO SIT BELOW THE VITAL WRITE AS A REFUND, AND THAT WAS A BUG: UpdateVitalDelta
                    // clamps at zero, so on a killing drain the barrier was handed the victim's remaining
                    // health instead of the amount drained, refunded a share of that, and averted a death it
                    // had not paid for.
                    //
                    // The cloak spell proc is the one reader that does NOT see the reduced loss: it rolls on
                    // cloakProcPercent, captured just below from the loss going INTO the hook.
                    //
                    // ONLY THE VICTIM'S LOSS IS REDUCED. destVitalChange - what the caster gains - was
                    // computed well upstream, before the fellowship surplus distribution, and is left at the
                    // pre-mitigation amount on purpose: the drain still feeds the caster in full. Looks like
                    // a bug and is not. Netting the absorb out of the transfer would make a warded victim a
                    // debuff on the caster, and would mean restructuring the surplus distribution to
                    // re-derive a number that has already been capped, rescaled and split.
                    // Arena overtime damage ramp OT4 (Docs/Pvp/DESIGN.md "Overtime"): on the drained player's LOSS
                    // only, here at the Health write, AFTER every line that derives the caster's gain from the loss
                    // (the C4 recompute, the cloak recompute, the fellow split and HL5 above), so the ramp can never
                    // re-enter destVitalChange. It is therefore after the cloak proc for a Drain (the cloak reduces
                    // the unramped loss, and the ramp multiplies what is left), unlike OT1-OT3; it stays before the
                    // pre-write mitigations below, which still reduce the ramped number. A no-op outside an arena
                    // match in overtime with a ramp above 0. Gated on isDrain here in the Health case: the same scope as C4.
                    if (isDrain)
                        srcVitalChange = PvpRules.ApplyOvertimeRamp(PvpChokePoint.OT4, this, transferSource, srcVitalChange);

                    if (transferSource is Player mitigationTarget)
                    {
                        cloakProcPercent = (float)srcVitalChange / mitigationTarget.Health.MaxValue;
                        srcVitalChange = mitigationTarget.ApplyPreWriteDamageClassAbilities(this, DamageType.Health, srcVitalChange, isSpell: true);
                    }

                    // A MONSTER victim's combat effects already ran, ahead of the fellow split (MonsterDrainAfterAbsorb):
                    // unlike the player wards above, they also scale the caster's gain.
                    var drainThrown = srcVitalChange;

                    srcVitalChange = (uint)-transferSource.UpdateVitalDelta(transferSource.Health, -(int)srcVitalChange);

                    transferSource.DamageHistory.Add(this, DamageType.Health, srcVitalChange, thrown: drainThrown, kind: DamageAttackKind.Magic, isCritical: drainCritCapMod > 1.0f, spellId: spell.Id);

                    // Thorns is answered BELOW the destination write, not here - see the comment there
                    thornsDrainTarget = transferSource as Player;

                    // summon damage feed ("/summondamage"): the fourth and last route a pet's damage takes to
                    // a creature's health. A Drain Health is a Transfer, not a Boost, so the hook in
                    // HandleCastSpell_Boost does not cover it - the same reason Mana Barrier and Sanguine
                    // Ward each need a call at both sites. Reports the post-ward, post-barrier loss the
                    // victim actually took, which is what srcVitalChange holds by this point.
                    //
                    // Umbral Siphon / Empowered Summons leech ride the same site, gated on transferSource not
                    // being a Player - a Drain Health can land on a Player here, and a pet must never leech
                    // off damage dealt to a person.
                    if (this is Pet drainingPet)
                    {
                        drainingPet.NotifyOwnerOfDamage(transferSource, (int)srcVitalChange, drainCritCapMod > 1.0f);

                        if (transferSource is not Player)
                        {
                            drainingPet.ApplyUmbralSiphonLeech((int)srcVitalChange);
                            drainingPet.ApplyEmpoweredSummonsLeech((int)srcVitalChange);
                        }
                    }

                    //var sourcePlayer = source as Player;
                    //if (sourcePlayer != null && sourcePlayer.Fellowship != null)
                        //sourcePlayer.Fellowship.OnVitalUpdate(sourcePlayer);

                    break;
            }

            // Apply the scaled change in vitals to the caster
            switch (spell.Destination)
            {
                case PropertyAttribute2nd.Mana:
                    destVital = "mana";
                    destVitalChange = (uint)destination.UpdateVitalDelta(destination.Mana, destVitalChange);
                    break;
                case PropertyAttribute2nd.Stamina:
                    destVital = "stamina";
                    destVitalChange = (uint)destination.UpdateVitalDelta(destination.Stamina, destVitalChange);
                    break;
                default:   // Health
                    destVital = "health";

                    // Allegiance Gauntlet (owner ruling 2026-12-03): a player's heal transfer on the Avatar fighter (Infuse /
                    // Stamina / Mana to Health Other) goes through the kit heal's conversion and ten-second bucket, queued on
                    // the fighter's landblock, which writes it and sends the caster the result line. The source above was paid
                    // as the spell always pays it. One type test for every other destination.
                    if (player != null && destVitalChange > 0
                        && ACE.Server.Avatars.Gauntlet.GauntletHooks.IsHealTransferOnFighter(destination, spell)
                        && ACE.Server.Avatars.Gauntlet.GauntletHooks.TryQueueFighterSpellHeal(player, destination, destVitalChange))
                    {
                        destVitalChange = 0;
                        break;
                    }

                    destVitalChange = (uint)destination.UpdateVitalDelta(destination.Health, destVitalChange);

                    destination.DamageHistory.OnHeal(destVitalChange);

                    // class ability: Hemomancy - only a DRAIN's return is a leech (a self-transfer such as
                    // Stamina to Health is a plain heal); the APPLIED delta counts either way.
                    if (destVitalChange > 0 && destination is Player hemomancyDestPlayer)
                        hemomancyDestPlayer.OnHealthRestored(destVitalChange, isDrain);

                    //var destPlayer = destination as Player;
                    //if (destPlayer != null && destPlayer.Fellowship != null)
                        //destPlayer.Fellowship.OnVitalUpdate(destPlayer);

                    break;
            }

            // Thorns on a Drain Health (user ruling 2026-10-07). AFTER BOTH VITAL WRITES, not straight after
            // the victim's: a drain heals its caster in the destination switch above, and the caster is the
            // monster Thorns reflects at. Reflecting first let a Thorns kill (OnDeath + Die, corpse and XP
            // already paid) be followed by the heal-back, and UpdateVitalDelta has no dead guard, so Health
            // went back above 0 and the "dead" monster resumed ticking. Still before the death check at the
            // end of the method, so it fires on a killing drain, and on one absorbed to 0. `this` - the caster -
            // is the attacker; a caster-source transfer drains the caster itself and the self filter inside
            // drops it. A Transfer has no proc flag, so every drain that lands is a DirectHit. The attacker
            // filter and close-range gate are inside.
            //
            // THE CLOAK SPELL PROC IS ROLLED JUST AHEAD OF THAT REFLECT (Vanguard pass 2026-11-06) and cast in the
            // deferred chain at the bottom: a successful roll opens Cloaked in Power's Critical Thorns window and
            // this drain's own reflect must see it open. Same gate the cast has always had, evaluated here: after
            // both vital writes, so it is the same state the deferred check saw (Thorns cannot change the victim).
            var drainCloakProcRolled = isDrain && targetCreature.IsAlive && spell.Source == PropertyAttribute2nd.Health
                && equippedCloak != null && Cloak.HasProcSpell(equippedCloak)
                && Cloak.RollSpellProc(targetCreature, equippedCloak, cloakProcPercent ?? (float)srcVitalChange / targetCreature.Health.MaxValue);

            if (thornsDrainTarget != null)
                thornsDrainTarget.ApplyThornsOnMagicHit(this, spell.DamageType, IncomingDamageOrigin.DirectHit);

            // FORK: the caster sees the health a Drain returned to them (user, 2026-08-03: "Heal visual on
            // caster and allies"). Retail plays nothing here - the drain's own CasterEffect fires once at
            // the cast and says nothing about whether it fed you - so this is the caster-side half of the
            // same feedback gap the per-fellow broadcast below already closes.
            //
            // SAME SCRIPT AS THE FELLOWS GET, deliberately the shared DrainSurplusHealEffect constant rather
            // than a second reference to PlayScript.HealthUpRed: the suffix on those PlayScript values is
            // the VITAL, not a colour (0x1F HealthUpRed is health UP, 0x20 HealthDownRed is what this very
            // spell plays on its victim), so the two must never be able to drift to different values.
            //
            // ONCE PER CAST, NOT ONCE PER STRIKE. Crimson Harvest re-enters this method for every secondary
            // target, and each of those strikes heals the caster too - so without the isSecondaryStrike
            // guard a four-target harvest would flash the caster four times in a fraction of a second. The
            // primary strike is the one that reports.
            //
            // ZERO HEALS PLAY NOTHING. destVitalChange is the amount UpdateVitalDelta ACTUALLY applied by
            // this point, so a caster already at full health (missingDest == 0, the retail case the
            // Transfusion cascade exists to answer) gets no flash rather than a misleading one.
            if (isDrain && !isSecondaryStrike && spell.Destination == PropertyAttribute2nd.Health
                && destVitalChange > 0 && destination is Player)
            {
                destination.EnqueueBroadcast(new GameMessageScript(destination.Guid, DrainSurplusHealEffect, spell.Formula.Scale));
            }

            // FORK: pay the surplus out to the recipients - fellows and the caster's own summons - weighted
            // to the most hurt.
            //
            // A recipient with a zero share is skipped entirely - no vital change, no visual, no message. The
            // only way to be in this list at all is to have been missing health at the top of the method, so
            // a zero share means the surplus was too small to reach them, and a silent skip is correct.
            if (fellowShares != null)
            {
                for (var i = 0; i < fellowShares.Length; i++)
                {
                    if (fellowShares[i] == 0)
                        continue;

                    var fellow = drainFellows[i];

                    // World Events Hold envoy: the share is raw heal points, queued on the knight's landblock as a Player heal
                    // from the caster (conversion, caps and the result line happen there). Never written here.
                    if (ACE.Server.WorldEvents.WorldEventHooks.IsHoldKnight(fellow))
                    {
                        ACE.Server.WorldEvents.WorldEventHooks.TryQueuePlayerHeal(this as Player, fellow, fellowShares[i], false, null, ChatMessageType.Magic);
                        continue;
                    }

                    // Allegiance Avatar fighter: the share is raw heal points, queued on the fighter's landblock through the kit heal
                    // (the shared bucket, the ledger and the caster's result line). Never written here.
                    if (ACE.Server.Avatars.Gauntlet.GauntletHooks.IsAvatarFighter(fellow))
                    {
                        ACE.Server.Avatars.Gauntlet.GauntletHooks.TryQueueTransfusionShare(this as Player, fellow, fellowShares[i]);
                        continue;
                    }

                    // PvP rules choke point HL5F: pvp_healing_mod on THIS recipient's share, keyed on this recipient
                    // alone (a summon is never a Player, so its share is untouched). fellowGain below - and so the
                    // recipient's chat line - is the scaled amount actually applied.
                    var fellowShare = PvpRules.ApplyHealingModToRecipient(PvpChokePoint.HL5F, fellow, fellowShares[i]);

                    var fellowGain = (uint)fellow.UpdateVitalDelta(fellow.Health, fellowShare);

                    if (fellowGain == 0)
                        continue;

                    fellow.DamageHistory.OnHeal(fellowGain);

                    // class ability: Hemomancy - a Transfusion share is a leech heal credited to the
                    // RECIPIENT player (a summon is never a Player and arms nothing).
                    if (fellow is Player hemomancyFellow)
                        hemomancyFellow.OnHealthRestored(fellowGain, true);

                    // BROADCAST, not a direct send: everyone nearby should see that the blood mage's drain
                    // fed this recipient. The Wielder indirection DoSpellEffects uses at the TargetEffect
                    // site is for WIELDED targets and is vacuous here - neither a Player nor a Pet is ever
                    // wielded - so the recipient broadcasts for itself. This is the half that works
                    // unchanged for a summon: EnqueueBroadcast is a WorldObject concern, not a session one.
                    fellow.EnqueueBroadcast(new GameMessageScript(fellow.Guid, DrainSurplusHealEffect, spell.Formula.Scale));

                    // CHAT IS THE HALF THAT DOES NOT. SendChatMessage is a Player method backed by a session,
                    // and a summon has neither - calling it on a Pet would not compile, and reaching for the
                    // Pet's own "session" would be a null dereference at runtime. A summon's notice therefore
                    // goes to its OWNER, which is always this caster (only the caster's own summons are ever
                    // in this list), worded so the owner can tell it apart from their own heal line.
                    if (fellow is Player fellowPlayer)
                        fellowPlayer.SendChatMessage(this, $"You gain {fellowGain} points of health due to {Name} casting {spell.Name} on {targetCreature.Name}", ChatMessageType.Magic);
                    else if (fellow is Pet summon && summon.P_PetOwner != null)
                        summon.P_PetOwner.SendChatMessage(this, $"Your {summon.Name} gains {fellowGain} points of health due to your {spell.Name} on {targetCreature.Name}", ChatMessageType.Magic);
                }
            }

            // You gain 52 points of health due to casting Drain Health Other I on Olthoi Warrior
            // You lose 22 points of mana due to casting Incantation of Infuse Mana Other on High-Voltage VI
            // You lose 12 points of mana due to Zofrit Zefir casting Drain Mana Other II on you

            // You cast Stamina to Mana Self I on yourself and lose 50 points of stamina and also gain 45 points of mana
            // You cast Stamina to Health Self VI on yourself and fail to affect your  stamina and also gain 1 point of health

            // unverified:
            // You gain X points of vital due to caster casting spell on you
            // You lose X points of vital due to caster casting spell on you

            var playerSource = transferSource as Player;
            var playerDestination = destination as Player;

            string sourceMsg = null, targetMsg = null;

            if (playerSource != null && playerDestination != null && transferSource.Guid == destination.Guid)
            {
                sourceMsg = $"You cast {spell.Name} on yourself and lose {srcVitalChange} points of {srcVital} and also gain {destVitalChange} points of {destVital}";
            }
            else
            {
                if (playerSource != null)
                {
                    if (transferSource == this)
                        sourceMsg = $"You lose {srcVitalChange} points of {srcVital} due to casting {spell.Name} on {targetCreature.Name}";
                    else
                        targetMsg = $"You lose {srcVitalChange} points of {srcVital} due to {caster.Name} casting {spell.Name} on you";

                    if (destination is Creature creatureDestination)
                        playerSource.SetCurrentAttacker(creatureDestination);
                }

                if (playerDestination != null)
                {
                    if (destination == this)
                        sourceMsg = $"You gain {destVitalChange} points of {destVital} due to casting {spell.Name} on {targetCreature.Name}";
                    else
                        targetMsg = $"You gain {destVitalChange} points of {destVital} due to {caster.Name} casting {spell.Name} on you";
                }
            }

            if (player != null && sourceMsg != null)
                player.SendChatMessage(player, sourceMsg, ChatMessageType.Magic);

            if (targetPlayer != null && targetMsg != null)
                targetPlayer.SendChatMessage(caster, targetMsg, ChatMessageType.Magic);


            if (isDrain && targetCreature.IsAlive && spell.Source == PropertyAttribute2nd.Health)
            {
                // handle cloak spell proc (rolled above, ahead of Thorns - drainCloakProcRolled; only the cast is deferred)
                if (drainCloakProcRolled)
                {
                    // ensure message is sent after enchantment.Message
                    var actionChain = new ActionChain();
                    actionChain.AddDelayForOneTick();
                    actionChain.AddAction(this, () => Cloak.CompleteSpellProc(targetCreature, this, equippedCloak));
                    actionChain.EnqueueChain();
                }

                // ensure emote process occurs after damage msg
                var emoteChain = new ActionChain();
                emoteChain.AddDelayForOneTick();
                emoteChain.AddAction(targetCreature, () => targetCreature.EmoteManager.OnDamage(creature));
                //if (critical)
                //    emoteChain.AddAction(targetCreature, () => targetCreature.EmoteManager.OnReceiveCritical(creature));
                emoteChain.EnqueueChain();
            }

            // FORK: the Blood Mage's three Drain-side entries. PLAYER-CAST AND PvE ONLY, the same gate as
            // GetLifeCasterMods / TryLifeCriticalHit, and only on a Health drain that actually took health.
            //
            // Drain deliberately takes NO damage multiplier from Sanguine Reserve or Blood Price - it grants
            // a charge without spending one. Its damage is bounded by effectiveTransferCap, so a multiplier
            // on its roll is invisible against anything worth draining, and a multiplier on its cap is the
            // exact shape the drainMod comment above rejects. What Drain contributes to the kit is the ramp
            // and the mark, not its own damage.
            if (isDrain && spell.Source == PropertyAttribute2nd.Health && srcVitalChange > 0
                && this is Player drainCaster && targetCreature is not Player)
            {
                // Sanguine Reserve: one charge per CAST. A Crimson Harvest secondary strike is part of the
                // same cast, so it is skipped here rather than granting a fifth charge from one drain. An Echo
                // Cast wisp cast grants none at all (wisp casts never build the pool).
                if (!isSecondaryStrike && drainCaster.ActiveEchoWispCast == null)
                    drainCaster.TryGrantBloodCharge();

                // Weakened Blood: applied by EVERY strike, primary and secondary alike, which is what
                // "applies Weakened Blood to every target it lands on" means for Crimson Harvest.
                drainCaster.TryApplyWeakenedBlood(targetCreature);

                if (!isSecondaryStrike)
                    TryCrimsonHarvest(drainCaster, spell, targetCreature);
            }

            HandleBoostTransferDeath(creature, targetCreature);
        }

        /// <summary>
        /// FORK ADDITION - CRIMSON HARVEST (Blood Mage T2): the caster's Drain spells strike up to 4 more
        /// creatures within 8m of the primary target.
        ///
        /// Each secondary target is drained by RE-ENTERING <see cref="HandleCastSpell_Transfer"/> with
        /// isSecondaryStrike set, rather than by copying a reduced-damage version of the transfer math.
        /// That is the whole design: every secondary drain resolves independently - its own proportional
        /// roll, its own resistance, its own TransferCap clamp, its own crit, its own Transfusion cascade -
        /// and the healing from all of them returns to the caster. Nothing is scaled down for being
        /// secondary; the target count IS the effect (BLOOD-MAGE-DESIGN sec 3 / 4c).
        ///
        /// THE RECOUP IS DELIBERATELY UNCAPPED (user, 2026-08-03): four independent drains can return four
        /// full heals to a caster who is missing enough health to absorb them. That is to be observed in
        /// play before it is tuned. Do NOT add a limiter here without a ruling - the per-cast ceiling that
        /// does exist is each individual strike's own TransferCap, which is untouched.
        ///
        /// Selection mirrors Spell AOE's radiated blasts: the same visible-objects source, the same
        /// hostile-creature filters, and the radius measured from the PRIMARY TARGET rather than the
        /// caster. The only addition is the cap, applied nearest-first by
        /// <see cref="CrimsonHarvestMath.SelectSecondaryTargets"/>.
        ///
        /// The candidate list is materialised before any strike is resolved, because a drain can kill and
        /// a death mutates the landblock's object collections mid-enumeration.
        /// </summary>
        private void TryCrimsonHarvest(Player caster, Spell spell, Creature primaryTarget)
        {
            if (!caster.TryGetClassAbility(ClassAbilityId.CrimsonHarvest, out var harvestRank))
                return;

            // BLOODLETTING (EquipmentModId.Bloodletting) extends the RADIUS only, additively, inside the
            // ability's own reach figure. The TryGetClassAbility early return directly above is what makes
            // this machinery mod inert without Crimson Harvest, so the plain equipped-value read is correct
            // here rather than the ownership-testing GetMachineryEquipmentModValue.
            //
            // THE TARGET COUNT DELIBERATELY TAKES NO GEAR TERM. maxTargets is an integer cap and a
            // fractional addition to it would round away to nothing (DESIGN.md 2.3, "two discrete numbers
            // are deliberately NOT moddable"); the radius is the continuous half, and widening it only
            // helps a caster reach a cap that still binds.
            var radius = PropertyManager.GetDouble("class_ability_crimsonharvest_radius").Item
                + caster.GetEquippedModValue(EquipmentModId.Bloodletting);

            // the EXTRA creatures beyond the primary, by rank (2/3/4 at the defaults); rank 3 == the old flat cap
            var maxTargets = CrimsonHarvestMath.SecondaryTargetCap(ClassAbilityText.Live, harvestRank);

            if (radius <= 0.0 || maxTargets <= 0)
                return;

            // the primary may have just died from the drain; its WorldObject lingers (removal is deferred)
            // but guard against a torn-down Location/PhysicsObj before reading them
            if (caster.PhysicsObj == null || primaryTarget.Location == null)
                return;

            var visible = caster.PhysicsObj.ObjMaint.GetVisibleObjectsValuesWhere(o => o.WeenieObj.WorldObject != null);

            var candidates = new List<Creature>();
            var distances = new List<double>();

            foreach (var obj in visible)
            {
                if (obj.WeenieObj.WorldObject is not Creature creature)
                    continue;

                if (creature == primaryTarget || creature == caster)
                    continue;

                if (creature.IsDead || creature.Teleporting || creature.Location == null)
                    continue;

                // PvE exclusion: the harvest never spreads to players or to the caster's own pets
                if (creature is Player || creature is CombatPet)
                    continue;

                if (Player.IsObjectiveProbeRefused(caster, creature))
                    continue;

                if (!caster.CanDamage(creature) || caster.CheckPKStatusVsTarget(creature, null) != null)
                    continue;

                candidates.Add(creature);
                distances.Add(primaryTarget.Location.DistanceTo(creature.Location));
            }

            if (candidates.Count == 0)
                return;

            foreach (var index in CrimsonHarvestMath.SelectSecondaryTargets(distances, radius, maxTargets))
            {
                var secondary = candidates[index];

                if (secondary.IsDead)
                    continue;

                HandleCastSpell_Transfer(spell, secondary, isSecondaryStrike: true);

                // FORK: play the drain visual on every harvested target, not just the primary (user, live
                // test 2026-08-03: "should show the same health drain animation on all of the enemies it
                // applies to").
                //
                // The primary gets this from DoSpellEffects, which runs once per CAST at the end of
                // HandleCastSpell and therefore never sees a secondary. Re-broadcasting the SPELL'S OWN
                // TargetEffect is what makes "the same animation" literally true - for Drain Health Other
                // that is HealthDownRed, read from portal.dat rather than named here, so the two can never
                // drift apart. Only the target half is replayed: the caster effect belongs to the cast and
                // has already played once.
                //
                // Ordered after the strike, matching DoSpellEffects running after the handler.
                if (spell.TargetEffect != 0)
                    secondary.EnqueueBroadcast(new GameMessageScript(secondary.Guid, spell.TargetEffect, spell.Formula.Scale));
            }
        }

        /// <summary>
        /// Handles casting SpellType.Projectile / LifeProjectile / EnchantmentProjectile spells
        /// </summary>
        private void HandleCastSpell_Projectile(Spell spell, WorldObject target, WorldObject itemCaster, WorldObject weapon, bool isWeaponSpell, bool fromProc)
        {
            // Echo Cast wisp cast: the Life damage basis is the ORIGINAL cast's, snapshotted on the scope, so the
            // wisp drains no vital, grants no Sanguine Ward, records no self damage history, never re-resolves the
            // Blood Charge pool (ApplyLifeProjectileBloodCharge) and cannot kill its caster. Everything below is
            // the player's own hand cast and is untouched by this branch.
            var echoWispCast = (this as Player)?.ActiveEchoWispCast;
            if (echoWispCast != null)
            {
                CreateSpellProjectiles(spell, target, weapon, isWeaponSpell, fromProc, echoWispCast.LifeProjectileDamage);
                return;
            }

            uint damage = 0;
            var caster = this as Creature;
            var damageType = DamageType.Undef;

            if (spell.School == MagicSchool.LifeMagic)
            {
                if (spell.DamageType.HasFlag(DamageType.Mana))
                {
                    var tryDamage = (int)Math.Round(caster.GetCreatureVital(PropertyAttribute2nd.Mana).Current * spell.DrainPercentage);
                    damage = (uint)-caster.UpdateVitalDelta(caster.Mana, -tryDamage);
                    damageType = DamageType.Mana;
                }
                else if (spell.DamageType.HasFlag(DamageType.Stamina))
                {
                    var tryDamage = (int)Math.Round(caster.GetCreatureVital(PropertyAttribute2nd.Stamina).Current * spell.DrainPercentage);
                    damage = (uint)-caster.UpdateVitalDelta(caster.Stamina, -tryDamage);
                    damageType = DamageType.Stamina;
                }
                else if (spell.DamageType.HasFlag(DamageType.Health))
                {
                    var healthBefore = caster.GetCreatureVital(PropertyAttribute2nd.Health).Current;
                    var tryDamage = (int)Math.Round(healthBefore * spell.DrainPercentage);

                    // Sanguine Ward (Blood Mage T3) decouples what the caster PAYS from what the spell is
                    // WORTH: the damage basis stays the full amount, only the health deduction shrinks, to
                    // 80/65/50% by rank. GetSanguineWardSelfCostFraction returns 1.0 for anyone without the
                    // ability, so this applies unconditionally and is retail-identical when unlearned.
                    //
                    // CLAMP THE BASIS - this is the one way the split can go silently wrong. Before it,
                    // `damage` was whatever UpdateVital actually removed, and UpdateVital clamps to
                    // [0, MaxValue] (Creature_Vitals.cs:53), so a basis larger than the caster's pool was
                    // impossible by construction. Paying only a fraction removes that guard: a rank 3 caster
                    // whose pool is short of tryDamage would otherwise bill damage against health that was
                    // never there. min(tryDamage, healthBefore) reproduces the old implicit clamp exactly.
                    damage = (uint)Math.Min(Math.Max(tryDamage, 0), (long)healthBefore);

                    var casterPlayer = caster as Player;

                    var selfCost = SanguineWardAbility.SelfCost(casterPlayer, damage);

                    var paid = (uint)-caster.UpdateVitalDelta(caster.Health, -(int)selfCost);

                    casterPlayer?.GrantSanguineWard(paid);

                    // self-attribution tracks the health the caster ACTUALLY lost, which is what this line
                    // recorded before the split; the damage basis is not what was taken out of the pool
                    caster.DamageHistory.Add(this, DamageType.Health, paid);
                    damageType = DamageType.Health;

                    //if (player != null && player.Fellowship != null)
                    //player.Fellowship.OnVitalUpdate(player);
                }
                else if(spell.DamageType != DamageType.Undef)
                {
                    // Handle rare case where some of these "Life Magic" spells do physical damage e.g. Hunter's Lash 2970 and Thorn Valley 6159
                    damageType = spell.DamageType;
                }
                else
                {
                    log.Warn($"Unknown DamageType ({spell.DamageType}) for LifeProjectile {spell.Name} - {spell.Id}");
                    return;
                }
            }

            // FORK: resolve the Blood Mage's Blood Charge pool for this cast BEFORE its projectiles exist.
            //
            // Curse of Raven Fury launches eight projectiles from one cast and Exsanguinate spends the pool
            // when it fires (leaving only the kept charges, always short of full), so the read has to happen
            // here, once, rather than at each projectile's own collision - otherwise the first projectile to
            // land takes the burst and the other seven find a pool that no longer bursts. The whole ring carries it (user, 2026-08-03: "whole ring on raven fury +
            // exsanguinate"); see Player.ApplyLifeProjectileBloodCharge for the ledger warning that
            // decision carries. Self-gating and self-resetting, so it is safe to call for every projectile
            // cast including war and void ones. Also resolves the (never-bursting) Blood Charge ramp for a
            // life health bolt - Bloodstone Bolt, a MetaSpellType Projectile life spell - since 2026-10-01.
            (this as Player)?.ApplyLifeProjectileBloodCharge(spell, target);

            // Echo Cast: the basis this hand cast drained, for a wisp it may spawn (armed only around a committed hand
            // cast in DoCastSpell_Inner; first write wins). Never reached by a wisp cast, which returned above.
            (this as Player)?.EchoWispBasis.Note(damage);

            CreateSpellProjectiles(spell, target, weapon, isWeaponSpell, fromProc, damage);

            if (spell.School == MagicSchool.LifeMagic)
            {
                if (caster.Health.Current <= 0)
                {
                    // should this be possible?
                    var lastDamager = caster != null ? new DamageHistoryInfo(caster) : null;

                    caster.OnDeath(lastDamager, damageType, false);
                    caster.Die();
                }
            }
        }

        /// <summary>
        /// Handles casting SpellType.PortalLink spells
        /// </summary>
        private void HandleCastSpell_PortalLink(Spell spell, WorldObject target)
        {
            var player = this as Player;

            if (player == null) return;

            if (player.IsOlthoiPlayer)
            {
                player.Session.Network.EnqueueSend(new GameEventWeenieError(player.Session, WeenieError.OlthoiCanOnlyRecallToLifestone));
                return;
            }

            switch ((SpellId)spell.Id)
            {
                case SpellId.LifestoneTie1:  // Lifestone Tie

                    if (target.WeenieType == WeenieType.LifeStone)
                    {
                        player.SendChatMessage(this, "You have successfully linked with the life stone.", ChatMessageType.Magic);
                        player.LinkedLifestone = target.Location;
                    }
                    else
                        player.SendChatMessage(this, "You cannot link that.", ChatMessageType.Magic);

                    break;

                case SpellId.PortalTie1:    // Primary Portal Tie
                case SpellId.PortalTie2:    // Secondary Portal Tie

                    if (target.WeenieType != WeenieType.Portal)
                    {
                        player.SendChatMessage(this, "You cannot link that.", ChatMessageType.Magic);
                        break;
                    }

                    var targetPortal = target as Portal;

                    var summoned = targetPortal.OriginalPortal != null;

                    var targetDID = summoned ? targetPortal.OriginalPortal : targetPortal.WeenieClassId;

                    var tiePortal = GetPortal(targetDID.Value);

                    if (tiePortal == null || tiePortal.Destination == null)
                    {
                        player.Session.Network.EnqueueSend(new GameEventWeenieError(player.Session, WeenieError.YouCannotLinkToThatPortal));
                        break;
                    }

                    var result = tiePortal.CheckUseRequirements(player);

                    if (!result.Success && result.Message != null)
                        player.Session.Network.EnqueueSend(result.Message);

                    // also check the live target: /portal-instancing flags only the live object, never its
                    // weenie, so the rebuilt tiePortal alone would miss it. The tie stores the WEENIE id and
                    // recall re-resolves from the weenie's own PortalRealm, so a live-only /portal-realm override
                    // (which would also exempt an allowlisted wcid from IsRecallLockedByRealmRouting on the live
                    // object alone) is refused by SamePortalRealm rather than tied into the wrong realm copy.
                    if (tiePortal.NoTie || targetPortal.IsRecallLockedByRealmRouting || !Portal.SamePortalRealm(targetPortal, tiePortal) || !result.Success)
                    {
                        player.Session.Network.EnqueueSend(new GameEventWeenieError(player.Session, WeenieError.YouCannotLinkToThatPortal));
                        break;
                    }

                    var isPrimary = spell.Id == (int)SpellId.PortalTie1;

                    if (isPrimary)
                    {
                        player.LinkedPortalOneDID = targetDID;
                        player.SetProperty(PropertyBool.LinkedPortalOneSummon, summoned);
                    }
                    else
                    {
                        player.LinkedPortalTwoDID = targetDID;
                        player.SetProperty(PropertyBool.LinkedPortalTwoSummon, summoned);
                    }

                    player.SendChatMessage(this, "You have successfully linked with the portal.", ChatMessageType.Magic);
                    break;
            }
        }

        /// <summary>
        /// Returns a Portal object for a WCID
        /// </summary>
        internal static Portal GetPortal(uint wcid)
        {
            var weenie = DatabaseManager.World.GetCachedWeenie(wcid);

            return WorldObjectFactory.CreateWorldObject(weenie, new ObjectGuid(wcid)) as Portal;
        }

        /// <summary>
        /// Handles casting SpellType.PortalRecall spells
        /// </summary>
        private void HandleCastSpell_PortalRecall(Spell spell, Creature targetCreature)
        {
            var player = this as Player;

            if (player != null && player.IsOlthoiPlayer)
            {
                player.Session.Network.EnqueueSend(new GameEventWeenieError(player.Session, WeenieError.OlthoiCanOnlyRecallToLifestone));
                return;
            }

            var creature = this as Creature;

            var targetPlayer = targetCreature as Player;

            if (player != null && player.PKTimerActive)
            {
                player.Session.Network.EnqueueSend(new GameEventWeenieError(player.Session, WeenieError.YouHaveBeenInPKBattleTooRecently));
                return;
            }

            PositionType recall = PositionType.Undef;
            uint? recallDID = null;

            // verify pre-requirements for recalls

            switch ((SpellId)spell.Id)
            {
                case SpellId.PortalRecall:       // portal recall

                    if (targetPlayer.LastPortalDID == null)
                    {
                        // You must link to a portal to recall it!
                        targetPlayer.Session.Network.EnqueueSend(new GameEventWeenieError(targetPlayer.Session, WeenieError.YouMustLinkToPortalToRecall));
                    }
                    else
                    {
                        recall = PositionType.LastPortal;
                        recallDID = targetPlayer.LastPortalDID;
                    }
                    break;

                case SpellId.LifestoneRecall1:   // lifestone recall

                    if (targetPlayer.GetPosition(PositionType.LinkedLifestone) == null)
                    {
                        // You must link to a lifestone to recall it!
                        targetPlayer.Session.Network.EnqueueSend(new GameEventWeenieError(targetPlayer.Session, WeenieError.YouMustLinkToLifestoneToRecall));
                    }
                    else
                        recall = PositionType.LinkedLifestone;
                    break;

                case SpellId.LifestoneSending1:

                    if (player != null && player.GetPosition(PositionType.Sanctuary) != null)
                        recall = PositionType.Sanctuary;
                    else if (targetPlayer != null && targetPlayer.GetPosition(PositionType.Sanctuary) != null)
                        recall = PositionType.Sanctuary;

                    break;

                case SpellId.PortalTieRecall1:   // primary portal tie recall

                    if (targetPlayer.LinkedPortalOneDID == null)
                    {
                        // You must link to a portal to recall it!
                        targetPlayer.Session.Network.EnqueueSend(new GameEventWeenieError(targetPlayer.Session, WeenieError.YouMustLinkToPortalToRecall));
                    }
                    else
                    {
                        recall = PositionType.LinkedPortalOne;
                        recallDID = targetPlayer.LinkedPortalOneDID;
                    }
                    break;

                case SpellId.PortalTieRecall2:   // secondary portal tie recall

                    if (targetPlayer.LinkedPortalTwoDID == null)
                    {
                        // You must link to a portal to recall it!
                        targetPlayer.Session.Network.EnqueueSend(new GameEventWeenieError(targetPlayer.Session, WeenieError.YouMustLinkToPortalToRecall));
                    }
                    else
                    {
                        recall = PositionType.LinkedPortalTwo;
                        recallDID = targetPlayer.LinkedPortalTwoDID;
                    }
                    break;
            }

            if (recall != PositionType.Undef)
            {
                if (recallDID == null)
                {
                    // A lifestone bound in another realm copy of the landblock the target stands in would be a
                    // same-landblock cross-instance hop (renders as a blend of both copies) - refuse it. See
                    // InstanceRouting.IsPersistentSameLandblockRealmHop.
                    if (targetPlayer != null && InstanceRouting.IsPersistentSameLandblockRealmHop(targetPlayer.Location, targetPlayer.GetPosition(recall)))
                    {
                        targetPlayer.Session?.Network.EnqueueSend(new GameMessageSystemChat(InstanceRouting.SameLandblockRealmHopRefusal, ChatMessageType.Broadcast));
                        return;
                    }

                    // Threads pooled loot (spec section 7): a recall out of a Cleared run with loot still pooled asks
                    // first. Yes re-runs this handler once with a bypass; the spell's mana is already spent (ruled acceptable).
                    if (this is Player && targetPlayer != null && ACE.Server.ThreadDungeons.ThreadExitGuard.TryHoldExit(targetPlayer, () => HandleCastSpell_PortalRecall(spell, targetCreature)))
                        return;

                    // lifestone recall
                    ActionChain lifestoneRecall = new ActionChain();
                    lifestoneRecall.AddAction(targetPlayer, () => targetPlayer.DoPreTeleportHide());
                    lifestoneRecall.AddDelaySeconds(2.0f);  // 2 second delay
                    lifestoneRecall.AddAction(targetPlayer, () => targetPlayer.TeleToPosition(recall));
                    lifestoneRecall.EnqueueChain();
                }
                else
                {
                    // portal recall
                    var portal = GetPortal(recallDID.Value);
                    // A weenie with no Destination position row leaves Portal.Destination null;
                    // new Position(null) below would throw. Refuse the recall instead of crashing.
                    if (portal == null || portal.NoRecall || portal.Destination == null)
                    {
                        // You cannot recall that portal!
                        player.Session.Network.EnqueueSend(new GameEventWeenieError(player.Session, WeenieError.YouCannotRecallPortal));
                        return;
                    }

                    var result = portal.CheckUseRequirements(targetPlayer);
                    if (!result.Success)
                    {
                        if (result.Message != null)
                            targetPlayer.Session.Network.EnqueueSend(result.Message);

                        return;
                    }

                    // Same-landblock realm hop guard, checked up front against the same resolution the teleport
                    // below uses (AdjustDungeon can only move the cell within its landblock, never the landblock
                    // or the instance, so skipping it here does not change the answer).
                    if (InstanceRouting.IsPersistentSameLandblockRealmHop(targetPlayer.Location, Portal.ResolvePortalDestination(portal, targetPlayer, new Position(portal.Destination))))
                    {
                        targetPlayer.Session?.Network.EnqueueSend(new GameMessageSystemChat(InstanceRouting.SameLandblockRealmHopRefusal, ChatMessageType.Broadcast));
                        return;
                    }

                    if (this is Player && targetPlayer != null && ACE.Server.ThreadDungeons.ThreadExitGuard.TryHoldExit(targetPlayer, () => HandleCastSpell_PortalRecall(spell, targetCreature)))
                        return;

                    ActionChain portalRecall = new ActionChain();
                    portalRecall.AddAction(targetPlayer, () => targetPlayer.DoPreTeleportHide());
                    portalRecall.AddDelaySeconds(2.0f);  // 2 second delay
                    portalRecall.AddAction(targetPlayer, () =>
                    {
                        // The portal above was rebuilt from its weenie, and a weenie-derived position is
                        // always instance 0 (Weenie.GetPosition hardcodes it), so recalling would land the
                        // player in the base realm even for a realm-attuned portal. Route the destination
                        // through the same resolution that walking through the portal uses - home-realm
                        // default instance, overridden by an explicit PortalRealm - and only THEN AdjustDungeon
                        // it: adjusting the raw instance-0 position activated the realm-0 copy of the
                        // destination landblock (see Portal.ResolveArrivalDestination).
                        var teleportDest = Portal.ResolveArrivalDestination(portal.Destination, raw => Portal.ResolvePortalDestination(portal, targetPlayer, raw));

                        targetPlayer.Teleport(teleportDest, source: TeleportSource.Spell);
                    });
                    portalRecall.EnqueueChain();
                }
            }
        }

        /// <summary>
        /// Handles casting SpellType.PortalSummon spells
        /// </summary>
        private void HandleCastSpell_PortalSummon(Spell spell, Creature targetCreature, WorldObject itemCaster)
        {
            var player = this as Player;

            if (player != null && player.IsOlthoiPlayer)
            {
                player.Session.Network.EnqueueSend(new GameEventWeenieError(player.Session, WeenieError.OlthoiCanOnlyRecallToLifestone));
                return;
            }

            if (player != null && player.PKTimerActive)
            {
                player.Session.Network.EnqueueSend(new GameEventWeenieError(player.Session, WeenieError.YouHaveBeenInPKBattleTooRecently));
                return;
            }

            var source = player ?? itemCaster;

            uint portalId = 0;
            bool linkSummoned;

            // spell.link = 1 = LinkedPortalOneDID
            // spell.link = 2 = LinkedPortalTwoDID

            if (spell.Link <= 1)
            {
                portalId = source.LinkedPortalOneDID ?? 0;
                linkSummoned = source.GetProperty(PropertyBool.LinkedPortalOneSummon) ?? false;
            }
            else
            {
                portalId = source.LinkedPortalTwoDID ?? 0;
                linkSummoned = source.GetProperty(PropertyBool.LinkedPortalTwoSummon) ?? false;
            }

            Position summonLoc = null;

            if (player != null)
            {
                if (portalId == 0)
                {
                    // You must link to a portal to summon it!
                    player.Session.Network.EnqueueSend(new GameEventWeenieError(player.Session, WeenieError.YouMustLinkToPortalToSummonIt));
                    return;
                }

                var summonPortal = GetPortal(portalId);
                if (summonPortal == null || summonPortal.NoSummon || (linkSummoned && !PropertyManager.GetBool("gateway_ties_summonable").Item))
                {
                    // You cannot summon that portal!
                    player.Session.Network.EnqueueSend(new GameEventWeenieError(player.Session, WeenieError.YouCannotSummonPortal));
                    return;
                }

                var result = summonPortal.CheckUseRequirements(player);
                if (!result.Success)
                {
                    if (result.Message != null)
                        player.Session.Network.EnqueueSend(result.Message);

                    return;
                }

                summonLoc = player.Location.InFrontOf(3.0f);
            }
            else if (itemCaster != null)
            {
                if (itemCaster.PortalSummonLoc != null)
                    summonLoc = new Position(PortalSummonLoc);
                else
                {
                    if (itemCaster.Location != null)
                        summonLoc = itemCaster.Location.InFrontOf(3.0f);
                    else if (targetCreature != null && targetCreature.Location != null)
                        summonLoc = targetCreature.Location.InFrontOf(3.0f);
                }
            }

            if (summonLoc != null)
                summonLoc.LandblockId = new LandblockId(summonLoc.GetCell());

            var success = SummonPortal(portalId, summonLoc, spell.PortalLifetime);

            if (!success && player != null)
                player.Session.Network.EnqueueSend(new GameEventWeenieError(player.Session, WeenieError.YouFailToSummonPortal));
        }

        /// <summary>
        /// Spawns a portal for SpellType.PortalSummon spells
        /// </summary>
        protected static bool SummonPortal(uint portalId, Position location, double portalLifetime)
        {
            var gateway = BuildSummonedGateway(portalId, location, portalLifetime);

            if (gateway == null)
                return false;

            gateway.EnterWorld();

            return true;
        }

        /// <summary>
        /// Builds, but does not place, the gateway SummonPortal puts into the world: everything
        /// SummonPortal does before EnterWorld. Returns null when the summon must be refused.
        ///
        /// Split out of SummonPortal only so ACE.Server.Tests can inspect the gateway a summon really
        /// produces (SummonPortal itself returns a bool and hands the gateway straight to EnterWorld).
        /// SummonGatewayPropertyCopyTests drives this with a rung portal to pin that the gateway
        /// carries BluespireLadderRung - a test of CopyForkGatewayProperties alone would still pass
        /// if the call below were deleted. Internal for InternalsVisibleTo, not for other callers.
        /// </summary>
        internal static Portal BuildSummonedGateway(uint portalId, Position location, double portalLifetime)
        {
            var portal = GetPortal(portalId);

            // A weenie with no Destination position row leaves Portal.Destination null;
            // new Position(null) below would throw. Refuse the summon instead of crashing.
            if (portal == null || location == null || portal.Destination == null)
                return null;

            var gateway = WorldObjectFactory.CreateNewWorldObject("portalgateway") as Portal;

            if (gateway == null)
                return null;

            gateway.Location = new Position(location);
            gateway.OriginalPortal = portalId;

            gateway.UpdatePortalDestination(new Position(portal.Destination));

            gateway.TimeToRot = portalLifetime;

            gateway.MinLevel = portal.MinLevel;
            gateway.MaxLevel = portal.MaxLevel;
            gateway.PortalRestrictions = portal.PortalRestrictions;
            gateway.AccountRequirements = portal.AccountRequirements;
            gateway.AdvocateQuest = portal.AdvocateQuest;

            gateway.Quest = portal.Quest;
            gateway.QuestRestriction = portal.QuestRestriction;

            gateway.Biota.PropertiesEmote = portal.Biota.PropertiesEmote;

            CopyForkGatewayProperties(portal, gateway);

            gateway.PortalRestrictions |= PortalBitmask.NoSummon; // all gateways are marked NoSummon but by default ruleset, the OriginalPortal is the one that is checked against

            return gateway;
        }

        /// <summary>
        /// WaffleACE fork: the fork properties a summoned gateway must carry over from the portal it was
        /// summoned from. Both are read off the object the player actually walks through - the gateway -
        /// never off OriginalPortal, so a property left uncopied here silently stops applying to every
        /// summoned copy of that portal.
        ///
        ///   * PortalRealm (9022): ApplyPortalRealm reads it, so without it a summoned realm-attuned
        ///     portal drops the player into the base realm (instance 0) instead of the realm copy.
        ///   * BluespireLadderRung (9069): Portal.CheckUseRequirements applies the ladder's level and
        ///     prerequisite gate only when the portal carries it, so without it a summoned rung portal
        ///     skipped that gate entirely (tie/recall/summon bypass, found on the D2 rung 2026-09-18).
        ///
        /// Internal rather than private only so ACE.Server.Tests can pin it (InternalsVisibleTo).
        /// </summary>
        internal static void CopyForkGatewayProperties(WorldObject portal, WorldObject gateway)
        {
            var portalRealm = portal.GetProperty(PropertyInt.PortalRealm);
            if (portalRealm != null)
                gateway.SetProperty(PropertyInt.PortalRealm, portalRealm.Value);

            var bluespireRung = portal.GetProperty(PropertyInt.BluespireLadderRung);
            if (bluespireRung != null)
                gateway.SetProperty(PropertyInt.BluespireLadderRung, bluespireRung.Value);
        }

        /// <summary>
        /// Handles casting SpellType.PortalSending spells
        /// </summary>
        private void HandleCastSpell_PortalSending(Spell spell, Creature targetCreature, WorldObject itemCaster)
        {
            if (targetCreature is Player targetPlayer)
            {
                if (targetPlayer.PKTimerActive)
                {
                    targetPlayer.Session.Network.EnqueueSend(new GameEventWeenieError(targetPlayer.Session, WeenieError.YouHaveBeenInPKBattleTooRecently));
                    return;
                }

                if (this is Player && ACE.Server.ThreadDungeons.ThreadExitGuard.TryHoldExit(targetPlayer, () => HandleCastSpell_PortalSending(spell, targetCreature, itemCaster)))
                    return;

                ActionChain portalSendingChain = new ActionChain();
                //portalSendingChain.AddDelaySeconds(2.0f);  // 2 second delay
                portalSendingChain.AddAction(targetPlayer, () => targetPlayer.DoPreTeleportHide());
                portalSendingChain.AddAction(targetPlayer, () =>
                {
                    var teleportDest = new Position(spell.Position);
                    AdjustDungeon(teleportDest);

                    targetPlayer.Teleport(teleportDest, source: TeleportSource.Spell);

                    targetPlayer.SendTeleportedViaMagicMessage(itemCaster, spell);
                });
                portalSendingChain.EnqueueChain();
            }
            else if (targetCreature != null)
            {
                // monsters can cast some portal spells on themselves too, possibly?
                // under certain circumstances, such as ensuring the destination is the same landblock
                var teleportDest = new Position(spell.Position);
                AdjustDungeon(teleportDest);

                targetCreature.FakeTeleport(teleportDest);
            }
        }

        /// <summary>
        /// Handles casting SpellType.FellowPortalSending spells
        /// </summary>
        private bool HandleCastSpell_FellowPortalSending(Spell spell, Creature targetCreature, WorldObject itemCaster)
        {
            var creature = this as Creature;

            var targetPlayer = targetCreature as Player;

            if (targetPlayer == null || targetPlayer.Fellowship == null)
                return false;

            if (targetPlayer.PKTimerActive)
            {
                targetPlayer.Session.Network.EnqueueSend(new GameEventWeenieError(targetPlayer.Session, WeenieError.YouHaveBeenInPKBattleTooRecently));
                return false;
            }

            var distanceToTarget = creature.GetDistance(targetPlayer);
            var skill = creature.GetCreatureSkill(spell.School);
            var magicSkill = skill.InitLevel + skill.Ranks;     // synced with acclient DetermineSpellRange -> InqSkillLevel

            var maxRange = spell.BaseRangeConstant + magicSkill * spell.BaseRangeMod;
            if (maxRange == 0.0f)
                maxRange = float.PositiveInfinity;

            if (distanceToTarget > maxRange)
                return false;

            if (this is Player && ACE.Server.ThreadDungeons.ThreadExitGuard.TryHoldExit(targetPlayer, () => HandleCastSpell_FellowPortalSending(spell, targetCreature, itemCaster)))
                return false;

            var portalSendingChain = new ActionChain();
            portalSendingChain.AddAction(targetPlayer, () => targetPlayer.DoPreTeleportHide());
            portalSendingChain.AddAction(targetPlayer, () =>
            {
                var teleportDest = new Position(spell.Position);
                AdjustDungeon(teleportDest);

                targetPlayer.Teleport(teleportDest, source: TeleportSource.Spell);

                targetPlayer.SendTeleportedViaMagicMessage(itemCaster, spell);
            });
            portalSendingChain.EnqueueChain();

            return true;
        }

        /// <summary>
        /// Handles casting SpellType.Dispel / FellowDispel spells
        /// </summary>
        private void HandleCastSpell_Dispel(Spell spell, WorldObject target)
        {
            var player = this as Player;
            var creature = this as Creature;

            var removeSpells = target.EnchantmentManager.SelectDispel(spell, this);

            // dispel on server and client
            target.EnchantmentManager.Dispel(removeSpells.Select(s => s.Enchantment).ToList());

            var spellList = BuildSpellList(removeSpells);
            var suffix = "";
            if (removeSpells.Count > 0)
                suffix = $" and dispel: {spellList}.";
            else
                suffix = ", but the dispel fails.";

            if (player != null)
            {
                string casterMsg;

                if (player == target)
                    casterMsg = $"You cast {spell.Name} on yourself{suffix}";
                else
                    casterMsg = $"You cast {spell.Name} on {target.Name}{suffix}";

                player.SendChatMessage(player, casterMsg, ChatMessageType.Magic);
            }

            if (target is Player targetPlayer && targetPlayer != player)
            {
                var targetMsg = $"{Name} casts {spell.Name} on you{suffix.Replace("and dispel", "and dispels")}";

                targetPlayer.SendChatMessage(this, targetMsg, ChatMessageType.Magic);

                // all dispels appear to be listed as non-beneficial, even the ones that only dispel negative spells
                // we filter here to positive or all
                if (creature != null && spell.Align != DispelType.Negative)
                    targetPlayer.SetCurrentAttacker(creature);
            }
        }

        public static bool VerifyDispelPKStatus(WorldObject caster, WorldObject target)
        {
            // https://asheron.fandom.com/wiki/Announcements_-_2004/04_-_A_New_Threat
            // https://asheron.fandom.com/wiki/Dispel_Spells

            // Dispel spells and potions have been revised. All dispels are also now tied to the PK/L timer.

            // The feedback on the suggested dispel timer for PK/L was very mixed. There was no clear majority either for or against.
            // With that in mind, we've gone ahead with the changes that we feel best improve majority of PK/L combat:
            // we've decided to implement the PK/L timer on dispels.

            // If you have been in a PK/L action within the last 20 seconds, you will not be able to:

            // - Use a dispel gem.
            // - Use a dispel potion.
            // - Use the Awakener or Attenuated Awakener on someone else.
            // - Cast any dispel spell on yourself.
            // - Cast any dispel spell on someone else.

            var casterPlayer = caster as Player;

            if (casterPlayer != null && casterPlayer.PKTimerActive)
            {
                casterPlayer.SendWeenieError(WeenieError.YouHaveBeenInPKBattleTooRecently);
                return false;
            }

            if ((target.Wielder ?? target) is Player targetPlayer && targetPlayer.PKTimerActive)
            {
                if (/* casterPlayer != null || */ caster is Gem || caster is Food)
                {
                    if (casterPlayer != null)
                        casterPlayer.Session.Network.EnqueueSend(new GameMessageSystemChat($"{targetPlayer.Name} has been involved in a player killer battle too recently to do that!", ChatMessageType.Magic));
                    else
                        targetPlayer.SendWeenieError(WeenieError.YouHaveBeenInPKBattleTooRecently);

                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Returns a string with the spell list format as:
        /// Spell Name 1, Spell Name 2, and Spell Name 3
        /// </summary>
        private static string BuildSpellList(List<SpellEnchantment> spells)
        {
            var sb = new StringBuilder();
            for (var i = 0; i < spells.Count; i++)
            {
                var spell = spells[i];

                if (i > 0)
                {
                    sb.Append(", ");
                    if (i == spells.Count - 1)
                        sb.Append("and ");
                }

                sb.Append(spell.Spell.Name);
            }
            return sb.ToString();
        }

        /// <summary>
        /// Creates and launches the projectiles for a spell
        /// </summary>
        public List<SpellProjectile> CreateSpellProjectiles(Spell spell, WorldObject target, WorldObject weapon, bool isWeaponSpell = false, bool fromProc = false, uint lifeProjectileDamage = 0, bool suppressPetAssist = false)
        {
            if (spell.NumProjectiles == 0)
            {
                log.Error($"{Name} ({Guid}).CreateSpellProjectiles({spell.Id} - {spell.Name}) - spell.NumProjectiles == 0");
                return new List<SpellProjectile>();
            }

            var spellType = SpellProjectile.GetProjectileSpellType(spell.Id);

            // the launch geometry is the Echo Cast wisp's during a wisp cast, this object's otherwise
            var geometrySource = ProjectileGeometrySource;

            var origins = geometrySource.CalculateProjectileOrigins(spell, spellType, target);

            var velocity = geometrySource.CalculateProjectileVelocity(spell, target, spellType, origins[0]);

            return LaunchSpellProjectiles(spell, target, spellType, weapon, isWeaponSpell, fromProc, origins, velocity, lifeProjectileDamage, suppressPetAssist);
        }

        public const float ProjHeight = 2.0f / 3.0f;

        /// <summary>
        /// The object a spell cast's projectiles are launched FROM - their origins, heading, velocity and the
        /// line-of-sight check - and the one its caster effect plays on. This object, except during a player's
        /// Echo Cast wisp cast (Player.EchoWispCast), when it is the wisp. The caster is unchanged either way:
        /// LaunchSpellProjectiles still stamps ProjectileSource = this, so damage, credit and procs stay the
        /// player's.
        /// </summary>
        internal WorldObject ProjectileGeometrySource => (this as Player)?.ActiveEchoWispCast?.Origin ?? this;

        /// <summary>
        /// The Spellsword proc stamps a projectile captures at launch (SpellProjectile.ProcDamageScale and
        /// RendSourceDamageType): the live proc latch for every ordinary cast, the wisp scope's copy for an Echo Cast
        /// wisp cast (a proc wisp repeats its proc; any other wisp carries 1.0 and null). Pure so it is unit-testable.
        /// </summary>
        public static (float Scale, DamageType? RendSource) ResolveProcStamps(EchoWispCastScope echoWispCast, float liveScale, DamageType? liveRendSource)
        {
            return echoWispCast != null ? (echoWispCast.ProcDamageScale, echoWispCast.RendSourceDamageType) : (liveScale, liveRendSource);
        }

        /// <summary>
        /// The per-cast stamps a projectile captures at launch: Spellweave's damage mod and the Blood Mage
        /// life-projectile stamp. The live values for every ordinary cast; neutral (1.0 and
        /// LifeProjectileCastStamp.None) for an Echo Cast wisp cast, which neither consumes nor receives a
        /// one-shot, paid-for burst. Pure so the rule is unit-testable.
        /// </summary>
        public static (float Spellweave, LifeProjectileCastStamp Stamp) ResolveLaunchStamps(bool echoWispCast, float live, LifeProjectileCastStamp liveStamp)
        {
            return echoWispCast ? (1.0f, LifeProjectileCastStamp.None) : (live, liveStamp);
        }

        /// <summary>
        /// Runtime only, never persisted: the height this object's spell projectiles are launched from and its line of
        /// sight to them is checked at (<see cref="CalculatePreOffset"/>, <see cref="IsProjectileVisible"/>), in place of
        /// its collision Height. Null (every object unless code sets it) keeps the retail behaviour. A caster whose
        /// collision column is taller than the room it stands in sets it: the Pinnacle head (6.87 m in a 5.05 m room)
        /// launched its bolts against the ceiling and its arcs above it.
        /// </summary>
        public float? ProjectileCastHeight { get; set; }

        /// <summary><see cref="ProjectileCastHeight"/> when set, else the collision Height.</summary>
        public float CastHeight => ProjectileCastHeight ?? Height;

        public Vector3 CalculatePreOffset(Spell spell, ProjectileSpellType spellType, WorldObject target)
        {
            var startFactor = spellType == ProjectileSpellType.Arc ? 1.0f : ProjHeight;

            var preOffset = new Vector3(0, 0, CastHeight * startFactor);

            if (target == null)
                return preOffset;

            var startPos = new Physics.Common.Position(PhysicsObj.Position);
            startPos.Frame.Origin.Z += CastHeight * startFactor;

            var endFactor = spellType == ProjectileSpellType.Arc ? ProjHeightArc : ProjHeight;

            var endPos = new Physics.Common.Position(target.PhysicsObj.Position);
            endPos.Frame.Origin.Z += target.Height * endFactor;

            var globOffset = startPos.GetOffset(endPos);

            // align in x
            var rotate = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, (float)Math.Atan2(globOffset.X, globOffset.Y));

            var offset = Vector3.Transform(globOffset, rotate);

            var localDir = Vector3.Normalize(offset);

            var radsum = PhysicsObj.GetPhysicsRadius() + GetProjectileRadius(spell);

            var defaultSpawnPos = Vector3.UnitY * radsum;

            var spawnPos = localDir * radsum;

            var spawnOffset = spawnPos - defaultSpawnPos;

            return preOffset + spawnOffset;
        }

        /// <summary>
        /// Returns a list of positions to spawn projectiles for a spell,
        /// in local space relative to the caster
        /// </summary>
        public List<Vector3> CalculateProjectileOrigins(Spell spell, ProjectileSpellType spellType, WorldObject target)
        {
            var origins = new List<Vector3>();

            var radius = GetProjectileRadius(spell);
            //Console.WriteLine($"Radius: {radius}");

            var vRadius = Vector3.One * radius;

            var baseOffset = spell.CreateOffset;

            var radsum = PhysicsObj.GetPhysicsRadius() * 2.0f + radius * 2.0f;

            var heightOffset = CalculatePreOffset(spell, spellType, target);

            if (target != null)
            {
                var cylDist = GetCylinderDistance(target);
                //Console.WriteLine($"CylDist: {cylDist}");
                if (cylDist < 0.6f)
                    radsum = PhysicsObj.GetPhysicsRadius() + radius;
            }

            if (spell.SpreadAngle == 360)
                radsum *= 0.6f;

            baseOffset.Y += radsum;

            baseOffset += heightOffset;

            var anglePerStep = GetSpreadAnglePerStep(spell);

            // TODO: normalize data
            var dims = new Vector3(spell._spell.DimsOriginX ?? spell.NumProjectiles, spell._spell.DimsOriginY ?? 1, spell._spell.DimsOriginZ ?? 1);

            var i = 0;
            for (var z = 0; z < dims.Z; z++)
            {
                for (var y = 0; y < dims.Y; y++)
                {
                    var oddRow = (int)Math.Min(dims.X, spell.NumProjectiles - i) % 2 == 1;

                    for (var x = 0; x < dims.X; x++)
                    {
                        if (i >= spell.NumProjectiles)
                            break;

                        var curOffset = baseOffset;

                        if (spell.Peturbation != Vector3.Zero)
                        {
                            var rng = new Vector3((float)ThreadSafeRandom.Next(-1.0f, 1.0f), (float)ThreadSafeRandom.Next(-1.0f, 1.0f), (float)ThreadSafeRandom.Next(-1.0f, 1.0f));

                            curOffset += rng * spell.Peturbation * spell.Padding;
                        }

                        if (!oddRow && spell.SpreadAngle == 0)
                            curOffset.X += spell.Padding.X * 0.5f + radius;

                        var xFactor = spell.SpreadAngle == 0 ? oddRow ? (float)Math.Ceiling(x * 0.5f) : (float)Math.Floor(x * 0.5f) : 0;

                        var origin = curOffset + (vRadius * 2.0f + spell.Padding) * new Vector3(xFactor, y, z);

                        if (spell.SpreadAngle == 0)
                        {
                            if (x % 2 == (oddRow ? 1 : 0))
                                origin.X *= -1.0f;
                        }
                        else
                        {
                            // get the rotation matrix to apply to x
                            var numSteps = (x + 1) / 2;
                            if (x % 2 == 0)
                                numSteps *= -1;

                            //Console.WriteLine($"NumSteps: {numSteps}");

                            var curAngle = anglePerStep * numSteps;
                            var rads = curAngle.ToRadians();

                            var rot = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, rads);
                            origin = Vector3.Transform(origin, rot);
                        }

                        origins.Add(origin);
                        i++;
                    }

                    if (i >= spell.NumProjectiles)
                        break;
                }

                if (i >= spell.NumProjectiles)
                    break;
            }

            /*foreach (var origin in origins)
                Console.WriteLine(origin);*/

            return origins;
        }

        /// <summary>
        /// Returns the angle in degrees between projectiles
        /// for spells with SpreadAngle
        /// </summary>
        public static float GetSpreadAnglePerStep(Spell spell)
        {
            if (spell.SpreadAngle == 0.0f || spell.NumProjectiles == 1)
                return 0.0f;

            var numProjectiles = spell.NumProjectiles;

            if (numProjectiles % 2 == 1)
                numProjectiles--;

            return spell.SpreadAngle / numProjectiles;
        }

        public static readonly Quaternion OneEighty = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, (float)Math.PI);

        public const float ProjHeightArc = 5.0f / 6.0f;

        /// <summary>
        /// Calculates the spell projectile velocity in global space
        /// </summary>
        public Vector3 CalculateProjectileVelocity(Spell spell, WorldObject target, ProjectileSpellType spellType, Vector3 origin)
        {
            var casterLoc = PhysicsObj.Position.ACEPosition(PhysicsObj.CurInstance);

            var speed = GetProjectileSpeed(spell);

            if (target == null && this is Creature creature && !(this is Player))
                target = creature.AttackTarget;

            if (target == null)
            {
                // launch along forward vector
                return Vector3.Transform(Vector3.UnitY, casterLoc.Rotation) * speed;
            }

            var targetLoc = target.PhysicsObj.Position.ACEPosition(target.PhysicsObj.CurInstance);

            var strikeSpell = spellType == ProjectileSpellType.Strike;

            var crossLandblock = !strikeSpell && casterLoc.InstancedLandblock != targetLoc.InstancedLandblock;

            var qDir = PhysicsObj.Position.GetOffset(target.PhysicsObj.Position);
            var rotate = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, (float)Math.Atan2(-qDir.X, qDir.Y));

            var startPos = strikeSpell ? targetLoc.Pos : crossLandblock ? casterLoc.ToGlobal(false) : casterLoc.Pos;
            startPos += Vector3.Transform(origin, strikeSpell ? rotate * OneEighty : rotate);

            var endPos = crossLandblock ? targetLoc.ToGlobal(false) : targetLoc.Pos;

            endPos.Z += target.Height * (spellType == ProjectileSpellType.Arc ? ProjHeightArc : ProjHeight);

            var dir = Vector3.Normalize(endPos - startPos);

            var targetVelocity = spell.IsTracking ? target.PhysicsObj.CachedVelocity : Vector3.Zero;

            var useGravity = spellType == ProjectileSpellType.Arc;

            var velocity = Vector3.Zero;

            if (useGravity || targetVelocity != Vector3.Zero)
            {
                var gravity = useGravity ? PhysicsGlobals.Gravity : 0.0f;

                if (!PropertyManager.GetBool("trajectory_alt_solver").Item)
                    Trajectory.solve_ballistic_arc_lateral(startPos, speed, endPos, targetVelocity, gravity, out velocity, out var time, out var impactPoint);
                else
                    velocity = Trajectory2.CalculateTrajectory(startPos, endPos, targetVelocity, speed, useGravity);

                if (velocity == Vector3.Zero && useGravity && targetVelocity != Vector3.Zero)
                {
                    // intractable?
                    // try to solve w/ zero velocity
                    if (!PropertyManager.GetBool("trajectory_alt_solver").Item)
                        Trajectory.solve_ballistic_arc_lateral(startPos, speed, endPos, Vector3.Zero, gravity, out velocity, out var time, out var impactPoint);
                    else
                        velocity = Trajectory2.CalculateTrajectory(startPos, endPos, Vector3.Zero, speed, useGravity);
                }
                if (velocity != Vector3.Zero)
                    return velocity;
            }

            return dir * speed;
        }

        public List<SpellProjectile> LaunchSpellProjectiles(Spell spell, WorldObject target, ProjectileSpellType spellType, WorldObject weapon, bool isWeaponSpell, bool fromProc, List<Vector3> origins, Vector3 velocity, uint lifeProjectileDamage = 0, bool suppressPetAssist = false)
        {
            var useGravity = spellType == ProjectileSpellType.Arc;

            var strikeSpell = target != null && spellType == ProjectileSpellType.Strike;

            var spellProjectiles = new List<SpellProjectile>();

            // Echo Cast wisp cast: the projectiles leave the wisp (geometrySource), the caster stays this player.
            var echoWispCast = (this as Player)?.ActiveEchoWispCast;
            var geometrySource = ProjectileGeometrySource;

            var casterLoc = geometrySource.PhysicsObj.Position.ACEPosition(geometrySource.PhysicsObj.CurInstance);
            var targetLoc = target?.PhysicsObj.Position.ACEPosition(target.PhysicsObj.CurInstance);

            // Volatile Wall (Archmage T3): ONE landed-hit counter per player wall cast, shared by every projectile
            // this launch creates (an Echo Cast wisp cast is its own launch, so it gets its own). Created whether or
            // not the caster owns the ability; Player.ApplyVolatileWall decides the bonus at impact.
            var volatileWallCounter = spellType == ProjectileSpellType.Wall && this is Player ? new VolatileWallAbility.CastCounter() : null;

            for (var i = 0; i < origins.Count; i++)
            {
                var origin = origins[i];

                var sp = WorldObjectFactory.CreateNewWorldObject(spell.Wcid) as SpellProjectile;

                if (sp == null)
                {
                    log.Error($"{Name} ({Guid}).LaunchSpellProjectiles({spell.Id} - {spell.Name}) - failed to create spell projectile from wcid {spell.Wcid}");
                    break;
                }

                sp.Setup(spell, spellType);

                var rotate = casterLoc.Rotation;
                if (target != null)
                {
                    var qDir = geometrySource.PhysicsObj.Position.GetOffset(target.PhysicsObj.Position);
                    rotate = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, (float)Math.Atan2(-qDir.X, qDir.Y));
                }

                sp.Location = strikeSpell ? new Position(targetLoc) : new Position(casterLoc);
                sp.Location.Pos += Vector3.Transform(origin, strikeSpell ? rotate * OneEighty : rotate);

                sp.PhysicsObj.Velocity = velocity;

                if (spell.SpreadAngle > 0)
                {
                    var n = Vector3.Normalize(origin);
                    var angle = Math.Atan2(-n.X, n.Y);
                    var q = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, (float)angle);
                    sp.PhysicsObj.Velocity = Vector3.Transform(velocity, q);
                }

                // set orientation
                var dir = Vector3.Normalize(sp.Velocity);
                sp.PhysicsObj.Position.Frame.set_vector_heading(dir);
                sp.Location.Rotation = sp.PhysicsObj.Position.Frame.Orientation;

                sp.ProjectileSource = this;
                sp.FromProc = fromProc;
                sp.IsClassAbilityProc = (this as Player)?.ClassAbilityProcCastActive ?? false;

                // Echo Cast wisp cast: stamped here, BEFORE AddObject below, because a spawn that overlaps
                // something collides inside AddObject itself. IsEchoWispCast carries the wisp rules to impact
                // time (no Blood Charge grant, Blood Price and Adrenaline neutral, never lands on a player);
                // InheritsProcCasterSkill is set for a wisp spawned off a Spellsword proc.
                sp.IsEchoWispCast = echoWispCast != null;
                sp.InheritsProcCasterSkill = echoWispCast?.InheritsProcCasterSkill ?? false;

                // Spellweave (Spellsword T1) and the Blood Mage stamp (below): neutral for a wisp cast.
                var launchStamps = ResolveLaunchStamps(sp.IsEchoWispCast, (this as Player)?.GetSpellweaveSpellDamageMod() ?? 1.0f, (this as Player)?.GetLifeProjectileCastStamp() ?? LifeProjectileCastStamp.None);

                // Spellweave (Spellsword T1): capture the launching cast's stamp NOW, while this synchronous
                // cast still owns it, so a later cast re-stamping the player cannot change this projectile's
                // bonus in flight. See SpellProjectile.SpellweaveDamageMod.
                sp.SpellweaveDamageMod = launchStamps.Spellweave;
                // Spellsword Nether parity: the proc cast's damage scale, armed by
                // Player.CastClassAbilityProc(cast, scale) for exactly this synchronous cast and 1.0 otherwise.
                // See SpellProjectile.ProcDamageScale.
                // Volatile Elements: the re-typed weapon hit's ORIGINAL type, armed by
                // Player.CastClassAbilityProc(cast, scale, rendSourceDamageType) for exactly this synchronous proc
                // cast and null otherwise. See SpellProjectile.RendSourceDamageType.
                // An Echo Cast wisp spawned off a proc carries both on its scope instead (ResolveProcStamps).
                var procStamps = ResolveProcStamps(echoWispCast, (this as Player)?.ClassAbilityProcDamageScale ?? 1.0f, (this as Player)?.ClassAbilityProcRendSourceDamageType);
                sp.ProcDamageScale = procStamps.Scale;
                sp.RendSourceDamageType = procStamps.RendSource;
                // Blood Mage per-cast terms (Blood Price, Blood Charge ramp or Exsanguinate burst): the same
                // capture-at-launch, for the same reason. ApplyBloodPriceCost and ApplyLifeProjectileBloodCharge
                // both resolve before this synchronous cast reaches here. An Echo Cast wisp cast takes the neutral
                // stamp (ResolveLaunchStamps). See SpellProjectile.LifeProjectileStamp.
                sp.LifeProjectileStamp = launchStamps.Stamp;
                sp.SuppressPetAssist = suppressPetAssist;
                sp.VolatileWallCounter = volatileWallCounter;

                // side projectiles always untargeted?
                if (i == 0)
                    sp.ProjectileTarget = target;

                sp.ProjectileLauncher = weapon;
                sp.IsWeaponSpell = isWeaponSpell;

                sp.SetProjectilePhysicsState(sp.ProjectileTarget, useGravity);
                sp.SpawnPos = new Position(sp.Location);

                sp.LifeProjectileDamage = lifeProjectileDamage;

                // Echo Cast wisp cast: the latch is SUSPENDED across AddObject, because an overlapping spawn (a Strike
                // spawns on its target) resolves its whole impact in here, and that impact's procs must launch from
                // the player exactly as at a flown projectile's impact. The locals above already hold the wisp. The
                // lambda is static and takes sp as its argument, so an ordinary cast's loop body captures nothing.
                var added = echoWispCast != null
                    ? ((Player)this).RunWithEchoWispSuspended(sp, static projectile => LandblockManager.AddObject(projectile))
                    : LandblockManager.AddObject(sp);

                if (!added)
                {
                    sp.Destroy();
                    continue;
                }

                // Echo Cast wisp cast: diagnostics for the wisp's per-cast DEBUG line, read by nothing else
                if (echoWispCast != null)
                    echoWispCast.ProjectilesLaunched++;

                if (sp.WorldEntryCollision)
                    continue;

                sp.EnqueueBroadcast(new GameMessageScript(sp.Guid, PlayScript.Launch, sp.GetProjectileScriptIntensity(spellType)));

                if (!geometrySource.IsProjectileVisible(sp))
                {
                    if (echoWispCast != null)
                        echoWispCast.ProjectilesBlocked++;

                    sp.OnCollideEnvironment();
                    continue;
                }

                spellProjectiles.Add(sp);
            }

            return spellProjectiles;
        }

        /// <summary>
        /// Reflect (Vanguard T3): launches ONE purely visual copy of <paramref name="spell"/>'s projectile from
        /// this object at <paramref name="target"/> - the bolt a player bounced flying back at its caster - and
        /// returns it, with <paramref name="flightTime"/> the estimated seconds to arrival. Null (flight time 0)
        /// when nothing could be launched; the caller then lands the bounce at once.
        ///
        /// DELIBERATELY NOT LaunchSpellProjectiles: that reads the caster's live cast-state stamps (Spellweave,
        /// Blood Mage, the class-ability proc latch) and fans a ring or wall out into many projectiles. This
        /// copies only the physics and visual steps, from a single origin - a ring, wall, volley or blast comes
        /// back as one bolt, an arc keeps its gravity.
        ///
        /// The projectile can never damage anything: IsCosmeticProjectile is set BEFORE AddObject (a spawn
        /// overlapping something collides during AddObject itself) and SpellProjectile.OnCollideObject returns
        /// straight after the impact visuals for it. It is also flagged FromProc so it can never reach an item
        /// proc either.
        /// </summary>
        public SpellProjectile LaunchCosmeticSpellProjectile(Spell spell, Creature target, out float flightTime)
        {
            flightTime = 0.0f;

            if (spell == null || target?.PhysicsObj == null || PhysicsObj == null || spell.Wcid == 0)
                return null;

            var spellType = SpellProjectile.GetProjectileSpellType(spell.Id);

            if (spellType != ProjectileSpellType.Arc && spellType != ProjectileSpellType.Streak)
                spellType = ProjectileSpellType.Bolt;

            var radius = GetProjectileRadius(spell);

            var radsum = PhysicsObj.GetPhysicsRadius() * 2.0f + radius * 2.0f;

            if (GetCylinderDistance(target) < 0.6f)
                radsum = PhysicsObj.GetPhysicsRadius() + radius;

            var origin = new Vector3(0.0f, radsum, 0.0f) + CalculatePreOffset(spell, spellType, target);

            var velocity = CalculateProjectileVelocity(spell, target, spellType, origin);

            var speed = velocity.Length();

            if (speed <= 0.0f || !velocity.IsValid())
                return null;

            var sp = WorldObjectFactory.CreateNewWorldObject(spell.Wcid) as SpellProjectile;

            if (sp == null)
                return null;

            sp.Setup(spell, spellType);

            var casterLoc = PhysicsObj.Position.ACEPosition(PhysicsObj.CurInstance);

            var qDir = PhysicsObj.Position.GetOffset(target.PhysicsObj.Position);
            var rotate = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, (float)Math.Atan2(-qDir.X, qDir.Y));

            sp.Location = new Position(casterLoc);
            sp.Location.Pos += Vector3.Transform(origin, rotate);

            sp.PhysicsObj.Velocity = velocity;

            var dir = Vector3.Normalize(velocity);
            sp.PhysicsObj.Position.Frame.set_vector_heading(dir);
            sp.Location.Rotation = sp.PhysicsObj.Position.Frame.Orientation;

            sp.ProjectileSource = this;
            sp.FromProc = true;
            sp.SuppressPetAssist = true;

            // the flag BEFORE AddObject - see the summary
            sp.IsCosmeticProjectile = true;

            sp.SetProjectilePhysicsState(target, spellType == ProjectileSpellType.Arc);
            sp.SpawnPos = new Position(sp.Location);

            if (!LandblockManager.AddObject(sp))
            {
                sp.Destroy();
                return null;
            }

            if (sp.WorldEntryCollision)
                return null;

            sp.EnqueueBroadcast(new GameMessageScript(sp.Guid, PlayScript.Launch, sp.GetProjectileScriptIntensity(spellType)));

            if (!IsProjectileVisible(sp))
            {
                sp.OnCollideEnvironment();
                return null;
            }

            flightTime = qDir.Length() / speed;

            return sp;
        }

        public static void ClearSpellCache()
        {
            ProjectileRadiusCache.Clear();
            ProjectileSpeedCache.Clear();
        }

        public static readonly ConcurrentDictionary<uint, float> ProjectileRadiusCache = new ConcurrentDictionary<uint, float>();

        private float GetProjectileRadius(Spell spell)
        {
            var projectileWcid = spell.WeenieClassId;

            if (ProjectileRadiusCache.TryGetValue(projectileWcid, out var radius))
                return radius;

            var weenie = DatabaseManager.World.GetCachedWeenie(projectileWcid);

            if (weenie == null)
            {
                log.Error($"{Name} ({Guid}).GetSetupRadius({spell.Id} - {spell.Name}): couldn't find weenie {projectileWcid}");
                return 0.0f;
            }

            if (!weenie.PropertiesDID.TryGetValue(PropertyDataId.Setup, out var setupId))
            {
                log.Error($"{Name} ({Guid}).GetSetupRadius({spell.Id} - {spell.Name}): couldn't find setup ID for {weenie.WeenieClassId} - {weenie.ClassName}");
                return 0.0f;
            }

            var setup = DatManager.PortalDat.ReadFromDat<SetupModel>(setupId);

            if (!weenie.PropertiesFloat.TryGetValue(PropertyFloat.DefaultScale, out var scale))
                scale = 1.0f;

            var result = (float)(setup.Spheres[0].Radius * scale);

            ProjectileRadiusCache.TryAdd(projectileWcid, result);

            return result;
        }

        /// <summary>
        /// This is a temporary structure
        /// GetSpellProjectileSpeed() can easily be moved to SpellProjectile.CalculateSpeed()
        /// however the current calling pattern for Rings and Walls needs some work still..
        /// </summary>
        private static readonly ConcurrentDictionary<uint, float> ProjectileSpeedCache = new ConcurrentDictionary<uint, float>();

        /// <summary>
        /// Gets the speed of a projectile based on the distance to the target.
        /// </summary>
        private float GetProjectileSpeed(Spell spell, float? distance = null)
        {
            var projectileWcid = spell.WeenieClassId;

            if (!ProjectileSpeedCache.TryGetValue(projectileWcid, out var baseSpeed))
            {
                var weenie = DatabaseManager.World.GetCachedWeenie(projectileWcid);

                if (weenie == null)
                {
                    log.Error($"{Name} ({Guid}).GetSpellProjectileSpeed({spell.Id} - {spell.Name}, {distance}): couldn't find weenie {projectileWcid}");
                    return 0.0f;
                }

                if (!weenie.PropertiesFloat.TryGetValue(PropertyFloat.MaximumVelocity, out var maxVelocity))
                {
                    log.Error($"{Name} ({Guid}).GetSpellProjectileSpeed({spell.Id} - {spell.Name}, {distance}): couldn't find MaxVelocity for {weenie.WeenieClassId} - {weenie.ClassName}");
                    return 0.0f;
                }

                baseSpeed = (float)maxVelocity;

                ProjectileSpeedCache.TryAdd(projectileWcid, baseSpeed);
            }

            // TODO:
            // Speed seems to increase when target is moving away from the caster and decrease when
            // the target is moving toward the caster. This still needs more research.
            if (distance == null)
                return baseSpeed;

            var speed = (float)((baseSpeed * .9998363f) - (baseSpeed * .62034f) / distance +
                                   (baseSpeed * .44868f) / Math.Pow(distance.Value, 2f) - (baseSpeed * .25256f)
                                   / Math.Pow(distance.Value, 3f));

            speed = Math.Clamp(speed, 1, 50);

            return speed;
        }

        /// <summary>
        /// Returns the epic cantrips from this item's spellbook
        /// </summary>
        public Dictionary<int, float /* probability */> EpicCantrips => Biota.GetMatchingSpells(LootTables.EpicCantrips, BiotaDatabaseLock);

        /// <summary>
        /// Returns the legendary cantrips from this item's spellbook
        /// </summary>
        public Dictionary<int, float /* probability */> LegendaryCantrips => Biota.GetMatchingSpells(LootTables.LegendaryCantrips, BiotaDatabaseLock);

        private int? _maxSpellLevel;

        public int GetMaxSpellLevel()
        {
            if (_maxSpellLevel == null)
            {
                _maxSpellLevel = Biota.PropertiesSpellBook != null && Biota.PropertiesSpellBook.Count > 0 ?
                    Biota.PropertiesSpellBook.Keys.Max(i => SpellLevelCache.GetSpellLevel(i)) : 0;
            }
            return _maxSpellLevel.Value;
        }

        /// <summary>
        /// Calculates the StatModVal x buffs to enter into the enchantment registry
        /// </summary>
        /// <param name="spell">A spell with a DotDuration</param>
        /// <param name="netherWielderCut">The Summoner wielder cut baked into a void curse (nether DoT) value, 1.0 for every
        /// other DoT: EnchantmentManager.BuildEntry records it (NetherDotWielderCuts) so the curse's debuff can divide it back out.</param>
        public float CalculateDotEnchantment_StatModValue(Spell spell, WorldObject target, WorldObject weapon, float statModVal, out float netherWielderCut)
        {
            netherWielderCut = 1.0f;

            // here are all the dots with current content:

            // - 3 void dots (2 projectiles, 1 direct enchantment)
            // - surge of affliction (target loses health over time)
            // - surge of regeneration (caster gains health over time)
            // - dirty fighting bleed

            if (spell.DotDuration == 0)
                return statModVal;

            var enchantment_statModVal = statModVal;

            var creatureTarget = target as Creature;

            // Summoner casters (Docs/SummonerCasters/DESIGN.md): the live focus multiplier, read at the hit
            var summonerWielderMod = SummonerFocus.WielderDamageMod(this, creatureTarget);

            if (spell.Category == SpellCategory.AetheriaProcHealthOverTimeRaising)
            {
                // no healing boost rating modifier found in retail pcaps on apply,
                // could there have been one on tick?
                //if (creatureTarget != null)
                //enchantment_statModVal *= creatureTarget.GetHealingRatingMod();

                return enchantment_statModVal;
            }

            if (spell.Category == SpellCategory.AetheriaProcDamageOverTimeRaising)
            {
                // no mods found in retail pcaps
                return enchantment_statModVal * summonerWielderMod;
            }

            var player = this as Player;
            var creatureSource = this as Creature;

            var damageRatingMod = 1.0f;

            if (creatureSource != null)
            {
                // damage rating mod
                var damageRating = creatureSource.GetDamageRating();

                if (player != null)
                {
                    // TODO: merge this with damage rating
                    var equippedWeapon = player.GetEquippedWeapon() ?? player.GetEquippedWand();
                    if (player.GetHeritageBonus(equippedWeapon))
                        damageRating += 5;

                    if (PvpClassifier.IsPlayerPairIncludingSelf(player, target))
                        damageRating += player.GetPKDamageRating();
                }
                damageRatingMod = Creature.GetPositiveRatingMod(damageRating);
            }

            if (spell.Category == SpellCategory.DFBleedDamage)
            {
                // retail pcaps have modifiers in the range of 1.1x - 1.7x
                return enchantment_statModVal * damageRatingMod * summonerWielderMod;
            }

            if (spell.Category != SpellCategory.NetherDamageOverTimeRaising && spell.Category != SpellCategory.NetherDamageOverTimeRaising2 && spell.Category != SpellCategory.NetherDamageOverTimeRaising3)
            {
                log.Error($"{Name}.CalculateDamageOverTimeBase({spell.Id} - {spell.Name}, {target?.Name}) - unknown dot spell category {spell.Category}");
                return enchantment_statModVal;
            }

            // factors:
            // - damage rating
            // - heritage bonus (universal masteries at end of retail, TODO: merge this with damage rating)
            // - caster damage type bonus (pvm, half for pvp)
            // - skill in magic school vs. spell difficulty (for projectiles)

            // thanks to Xenocide for figuring this part out!

            var elementalDamageMod = 1.0f;
            var skillMod = 1.0f;

            if (creatureSource != null)
            {
                // elemental damage mod
                elementalDamageMod = GetCasterElementalDamageModifier(weapon, creatureSource, creatureTarget, spell.DamageType);

                // skillMod only applied to projectiles -- no destructive curse
                if (player != null && spell.NumProjectiles > 0)
                {
                    // from SpellProjectile, slightly modified
                    // convert this to common function
                    var magicSkill = player.GetCreatureSkill(spell.School).Current;

                    if (magicSkill > spell.Power)
                    {
                        var percentageBonus = (magicSkill - spell.Power) / 1000.0f;

                        skillMod = 1.0f + percentageBonus;
                    }
                }
            }
            enchantment_statModVal *= skillMod * elementalDamageMod * damageRatingMod * summonerWielderMod;

            // the cut stays in the damage; the nether debuff (GetNetherDotDamageRating) divides it back out
            netherWielderCut = summonerWielderMod;

            return enchantment_statModVal;
        }

        /// <summary>
        /// Where an Item Enchantment cast aimed at ANOTHER creature (not the caster) lands: the redirect half of
        /// <see cref="TryCastItemEnchantment_WithRedirects"/>, shared with the Echo Cast wisp (EchoWisp), which judges
        /// "already carries this debuff" on the same object the cast would write to, so the two cannot diverge.
        ///  - impen / bane / brittlemail / lure: the creature's first enchantable equipped shield, else null;
        ///  - blood loather, spirit loather, lure blade, turn blade, leaden weapon, hermetic void: the equipped item the
        ///    spell's NonComponentTargetType names, when enchantable, else null;
        ///  - every other item spell: the creature itself (it is cast directly on the target).
        /// Null means the cast fails to affect that creature.
        /// </summary>
        public static WorldObject ItemEnchantmentLandingItem(Spell spell, Creature targetCreature) =>
            ItemEnchantmentLandingItem(spell.IsImpenBaneType, spell.IsOtherNegativeRedirectable || spell.IsItemRedirectableType, spell.NonComponentTargetType, targetCreature, spell.IsBeneficial);

        /// <summary>The rule behind <see cref="ItemEnchantmentLandingItem(Spell, Creature)"/> over the spell's flags (unit-testable without a dat).</summary>
        public static WorldObject ItemEnchantmentLandingItem(bool impenBaneType, bool weaponRedirectType, ItemType nonComponentTargetType, Creature targetCreature) =>
            ItemEnchantmentLandingItem(impenBaneType, weaponRedirectType, nonComponentTargetType, targetCreature, beneficial: false);

        /// <summary>
        /// The full rule. <paramref name="beneficial"/> is the spell's Beneficial flag: only a BENEFICIAL spell may land on a FightingMule itself
        /// (owner ruling 2026-12-18, a player buffing its mule). A monster's or enemy mule's impen/bane/redirect DEBUFF keeps the old
        /// "fails to affect", because the mule's own readers (FightingMule.ApplyOwnAuras / OwnArmorVsType) would otherwise turn it into a real
        /// debuff that the retail rule never allowed on a creature without that gear.
        /// </summary>
        public static WorldObject ItemEnchantmentLandingItem(bool impenBaneType, bool weaponRedirectType, ItemType nonComponentTargetType, Creature targetCreature, bool beneficial)
        {
            if (targetCreature == null)
                return null;

            // a FightingMule that lacks the gear the spell would redirect to takes a BENEFICIAL spell itself (owner ruling 2026-12-18): its
            // combat reads these mods from its own enchantment manager (FightingMule.ApplyOwnAuras). Every other creature is decided as before.
            if (impenBaneType)
                return targetCreature.EquippedObjects.Values.FirstOrDefault(i => i.IsShield && i.IsEnchantable) ?? MuleItself(targetCreature, beneficial);

            if (weaponRedirectType)
            {
                var weapon = nonComponentTargetType switch
                {
                    ItemType.Weapon => targetCreature.GetEquippedWeapon(),
                    ItemType.Caster => targetCreature.GetEquippedWand(),
                    ItemType.WeaponOrCaster => targetCreature.GetEquippedWeapon() ?? targetCreature.GetEquippedWand(),
                    ItemType.MeleeWeapon => targetCreature.GetEquippedMeleeWeapon(),
                    ItemType.MissileWeapon => targetCreature.GetEquippedMissileWeapon(),
                    _ => null
                };

                // a mule takes it only with the weapon slot EMPTY: a non-enchantable weapon it holds keeps the old "fails to affect", because
                // the mule's readers look at wielder auras only for an enchantable weapon, so a buff landed on the mule would do nothing
                if (weapon == null)
                    return MuleItself(targetCreature, beneficial);

                return weapon.IsEnchantable ? weapon : null;
            }

            return targetCreature;
        }

        /// <summary>The mule itself when <paramref name="targetCreature"/> is a FightingMule and the spell is beneficial, else null (the redirect fails as before).</summary>
        private static WorldObject MuleItself(Creature targetCreature, bool beneficial) => beneficial && targetCreature is FightingMule ? targetCreature : null;

        public void TryCastItemEnchantment_WithRedirects(Spell spell, WorldObject target, WorldObject itemCaster = null)
        {
            var caster = itemCaster ?? this;

            var creature = this as Creature;
            var player = this as Player;

            var targetCreature = target as Creature;
            var targetPlayer = target as Player;

            // if negative item spell, can be resisted by the wielder
            if (spell.IsHarmful)
            {
                var targetResist = targetCreature;

                if (targetResist == null && target?.WielderId != null)
                    targetResist = CurrentLandblock?.GetObject(target.WielderId.Value) as Creature;

                // skip TryResistSpell() for non-player casters, they already performed it previously
                if (player != null && targetResist != null)
                {
                    if (TryResistSpell(targetResist, spell, caster))
                        return;
                }
                // should this be set if the spell is invalid / 'fails to affect' below?
                if (creature != null && targetResist is Player playerTargetResist)
                    playerTargetResist.SetCurrentAttacker(creature);
            }

            if (spell.IsImpenBaneType)
            {
                // impen / bane / brittlemail / lure

                // a lot of these will already be filtered out by IsInvalidTarget()
                if (targetCreature == null)
                {
                    // targeting an individual item / wo
                    HandleCastSpell(spell, target);
                }
                else
                {
                    // targeting a creature
                    if (targetPlayer == this)
                    {
                        // targeting self
                        if (creature != null)
                        {
                            var items = creature.EquippedObjects.Values.Where(i => (i.WeenieType == WeenieType.Clothing || i.IsShield) && i.IsEnchantable).ToList();

                            foreach (var item in items)
                                HandleCastSpell(spell, item);

                            if (items.Count > 0)
                                DoSpellEffects(spell, this, creature);
                        }
                    }
                    else
                    {
                        // targeting another player or monster
                        var item = ItemEnchantmentLandingItem(spell, targetCreature);

                        if (item != null)
                        {
                            HandleCastSpell(spell, item);
                        }
                        else
                        {
                            // 'fails to affect'?
                            if (player != null && targetCreature != null)
                                player.Session.Network.EnqueueSend(new GameMessageSystemChat($"You fail to affect {targetCreature.Name} with {spell.Name}", ChatMessageType.Magic));

                            if (targetPlayer != null && !targetPlayer.SquelchManager.Squelches.Contains(this, ChatMessageType.Magic))
                                targetPlayer.Session.Network.EnqueueSend(new GameMessageSystemChat($"{Name} fails to affect you with {spell.Name}", ChatMessageType.Magic));
                        }
                    }
                }
            }
            else if (spell.IsOtherNegativeRedirectable || spell.IsItemRedirectableType)
            {
                // blood loather, spirit loather, lure blade, turn blade, leaden weapon, hermetic void
                if (targetCreature == null)
                {
                    // targeting an individual item / wo
                    HandleCastSpell(spell, target);
                }
                else
                {
                    // targeting a creature, try to redirect to primary weapon
                    var weapon = ItemEnchantmentLandingItem(spell, targetCreature);

                    if (weapon != null)
                    {
                        HandleCastSpell(spell, weapon);
                    }
                    else
                    {
                        // 'fails to affect'?
                        if (player != null)
                            player.Session.Network.EnqueueSend(new GameMessageSystemChat($"You fail to affect {targetCreature.Name} with {spell.Name}", ChatMessageType.Magic));

                        if (targetPlayer != null && !targetPlayer.SquelchManager.Squelches.Contains(this, ChatMessageType.Magic))
                            targetPlayer.Session.Network.EnqueueSend(new GameMessageSystemChat($"{Name} fails to affect you with {spell.Name}", ChatMessageType.Magic));
                    }
                }
            }
            else
            {
                // all other item spells, cast directly on target
                HandleCastSpell(spell, target);
            }
        }

        public float ItemManaRateAccumulator { get; set; }

        public bool ItemManaDepletionMessage { get; set; }

        public void OnSpellsActivated()
        {
            IsAffecting = true;
            ItemManaRateAccumulator = 0;
            ItemManaDepletionMessage = false;
        }

        public void OnSpellsDeactivated()
        {
            IsAffecting = false;
        }

        private const double defaultIgnoreSomeMagicProjectileDamage = 0.25;

        public double? GetAbsorbMagicDamage()
        {
            var absorbMagicDamage = AbsorbMagicDamage;

            if (absorbMagicDamage == null && HasImbuedEffect(ImbuedEffectType.IgnoreSomeMagicProjectileDamage))
                absorbMagicDamage = defaultIgnoreSomeMagicProjectileDamage;

            return absorbMagicDamage;
        }

        /// <summary>
        /// For spells with NonComponentTargetType, returns the list of equipped items matching the target type
        /// </summary>
        private static List<WorldObject> GetNonComponentTargetTypes(Spell spell, Creature target)
        {
            switch (spell.NonComponentTargetType)
            {
                case ItemType.Vestements:               // impen / bane
                case ItemType.Weapon:                   // blood drinker
                case ItemType.LockableMagicTarget:      // strengthen lock
                case ItemType.Caster:                   // hermetic void
                case ItemType.WeaponOrCaster:           // lure blade, defender cantrip, hermetic link cantrip, mukkir sense
                case ItemType.Item:                     // essence lull

                    return target.EquippedObjects.Values.Where(i => (i.ItemType & spell.NonComponentTargetType) != 0 && (i.ValidLocations & EquipMask.Selectable) != 0 && i.IsEnchantable).ToList();
            }
            return null;
        }
    }
}
