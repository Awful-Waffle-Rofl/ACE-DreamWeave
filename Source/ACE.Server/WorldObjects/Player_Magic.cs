using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Common;
using ACE.DatLoader;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Server.Entity;
using ACE.Server.Entity.Actions;
using ACE.Server.KnotLoot;
using ACE.Server.Managers;
using ACE.Server.Network.GameEvent.Events;
using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.Physics;
using ACE.Server.WeaponMods;
using ACE.Server.Pvp.Templates;

namespace ACE.Server.WorldObjects
{
    partial class Player
    {
        // TODO: get rid of this, only used for determining if TurnTo is required
        public enum TargetCategory
        {
            Undef,
            WorldObject,
            Wielded,
            Inventory,
            Self,
            Fellowship
        }

        public MagicState MagicState;

        /// <summary>
        /// The last spell projectile launched by this player
        /// to successfully collided with a target
        /// </summary>
        public Spell LastHitSpellProjectile;

        /// <summary>
        /// Limiter for switching between war and void magic
        /// </summary>
        public double LastSuccessCast_Time;
        public MagicSchool LastSuccessCast_School;

        public bool DebugSpell { get; set; }

        public string DebugDamageBuffer { get; set; }

        public RecordCast RecordCast { get; set; }

        /// <summary>
        /// Returns the magic skill associated with the magic school
        /// for the last collided spell projectile
        /// </summary>
        public Skill GetCurrentMagicSkill()
        {
            if (LastHitSpellProjectile == null)
                return Skill.WarMagic;  // this should never happen, but just in case

            switch (LastHitSpellProjectile.School)
            {
                case MagicSchool.WarMagic:
                default:
                    return Skill.WarMagic;
                case MagicSchool.LifeMagic:
                    return Skill.LifeMagic;
                case MagicSchool.CreatureEnchantment:
                    return Skill.CreatureEnchantment;
                case MagicSchool.ItemEnchantment:
                    return Skill.ItemEnchantment;
                case MagicSchool.VoidMagic:
                    return Skill.VoidMagic;
            }
        }

        /// <summary>
        /// Handles player targeted casting message
        /// </summary>
        /// <param name="builtInSpell">If TRUE, casting a built-in spell from a weapon</param>
        public void HandleActionCastTargetedSpell(uint targetGuid, uint spellId, WorldObject casterItem = null)
        {
            //Console.WriteLine($"{Name}.HandleActionCastTargetedSpell({targetGuid:X8}, {spellId}, {builtInSpell})");

            // Mule (WaffleACE): a mule never casts. SendUseDoneEvent releases the client's cast sequence,
            // matching the other refusal branches below.
            if (MuleBlocked(MuleAction.CastSpell))
            {
                SendUseDoneEvent();
                return;
            }

            // PvP battlegrounds (Docs/Pvp/BATTLEGROUNDS.md "Respawn" 7): no casting while dead or in the pen, so a
            // respawning player cannot heal or buff teammates through the seal.
            if (PvpCastRefusedWhileRespawning)
            {
                SendUseDoneEvent(WeenieError.YoureTooBusy);
                return;
            }

            // PvP template cast gate: while templated only a spell in the template's spellbook may be cast. Runs before
            // the combat-mode switch, the motion and the cast queue.
            var templateRefusal = PvpTemplateCastBlocked(spellId, casterItem);
            if (templateRefusal != null)
            {
                SendPvpTemplateRefusal(templateRefusal);
                SendUseDoneEvent();
                return;
            }

            if (CombatMode != CombatMode.Magic)
            {
                log.Warn($"{Name}.HandleActionCastTargetedSpell({targetGuid:X8}, {spellId}, {casterItem?.Name}) - CombatMode mismatch {CombatMode}, LastCombatMode: {LastCombatMode}");

                if (LastCombatMode == CombatMode.Magic)
                    CombatMode = CombatMode.Magic;
                else
                {
                    SendUseDoneEvent();
                    return;
                }
            }

            if (FastTick && PhysicsObj.MovementManager.MotionInterpreter.InterpretedState.CurrentStyle != (uint)MotionStance.Magic)
            {
                log.Warn($"{Name} CombatMode: {CombatMode}, CurrentMotionState: {CurrentMotionState.Stance}.{CurrentMotionState.MotionState.ForwardCommand}, Physics: {(MotionStance)PhysicsObj.MovementManager.MotionInterpreter.InterpretedState.CurrentStyle}.{(MotionCommand)PhysicsObj.MovementManager.MotionInterpreter.InterpretedState.ForwardCommand}");
                ApplyPhysicsMotion(new Motion(MotionStance.Magic));
                SendUseDoneEvent(WeenieError.YoureTooBusy);
                return;
            }

            if (IsJumping)
            {
                SendUseDoneEvent(WeenieError.YouCantDoThatWhileInTheAir);
                return;
            }

            if (PKLogout)
            {
                SendUseDoneEvent(WeenieError.YouHaveBeenInPKBattleTooRecently);
                return;
            }

            if (IsBusy && MagicState.CanQueue)
            {
                MagicState.CastQueue = new CastQueue(CastQueueType.Targeted, targetGuid, spellId, casterItem);
                MagicState.CanQueue = false;
                return;
            }

            if (!VerifyBusy())
                return;

            // verify spell is contained in player's spellbook,
            // or in the weapon's spellbook in the case of built-in spells
            if (!VerifySpell(spellId, casterItem))
            {
                SendUseDoneEvent(WeenieError.MagicInvalidSpellType);
                return;
            }

            var targetCategory = GetTargetCategory(targetGuid, spellId, out var target);

            if (target == null || target.Teleporting)
            {
                SendUseDoneEvent(WeenieError.TargetNotAcquired);
                return;
            }

            MagicState.OnCastStart();
            MagicState.SetWindupParams(targetGuid, spellId, casterItem);

            StartPos = new Physics.Common.Position(PhysicsObj.Position);

            if (RecordCast.Enabled)
                RecordCast.OnCastTargetedSpell(new Spell(spellId), target);

            if (targetCategory != TargetCategory.WorldObject && targetCategory != TargetCategory.Wielded)
            {
                if (!CreatePlayerSpell(target, targetCategory, spellId, casterItem))
                    MagicState.OnCastDone();

                return;
            }

            // start turning
            if (!FastTick)
            {
                var rotateTarget = target;
                if (rotateTarget.WielderId != null)
                    rotateTarget = CurrentLandblock?.GetObject(rotateTarget.WielderId.Value);

                var rotateTime = Rotate(rotateTarget);
                var actionChain = new ActionChain();
                actionChain.AddDelaySeconds(rotateTime);

                actionChain.AddAction(this, () =>
                {
                    // ensure target still exists
                    targetCategory = GetTargetCategory(targetGuid, spellId, out target);

                    if (target == null)
                    {
                        SendUseDoneEvent(WeenieError.TargetNotAcquired);
                        MagicState.OnCastDone();
                        return;
                    }

                    if (!CreatePlayerSpell(target, targetCategory, spellId, casterItem))
                        MagicState.OnCastDone();
                });

                actionChain.EnqueueChain();
            }
            else
                TurnTo_Magic(target);
        }

        public void DoWindup(WindupParams windupParams, bool checkAngle)
        {
            //Console.WriteLine($"{Name}.DoWindup()");

            // ensure target still exists
            var targetCategory = GetTargetCategory(windupParams.TargetGuid, windupParams.SpellId, out var target);

            if (target == null)
            {
                SendUseDoneEvent(WeenieError.TargetNotAcquired);
                MagicState.OnCastDone();
                return;
            }

            if (!checkAngle || IsWithinAngle(target))
            {
                // facing resolved: the windup starts, so this phase is no longer waiting on a turn
                MagicState.EndTurnWait();

                if (!CreatePlayerSpell(target, targetCategory, windupParams.SpellId, windupParams.CasterItem))
                    MagicState.OnCastDone();
            }
            else
            {
                // restart turn if required. The turn-wait clock keeps running across the re-issue (CastTurnTimeout).
                MagicState.BeginTurnWait(DateTime.UtcNow);

                if (PhysicsObj.MovementManager.MotionInterpreter.InterpretedState.TurnCommand == 0)
                    TurnTo_Magic(target);
                else
                    MagicState.PendingTurnRelease = true;
            }
        }

        public TargetCategory GetTargetCategory(uint targetGuid, uint spellId, out WorldObject target)
        {
            // fellowship spell
            var spell = new Spell(spellId);
            if (spell.IsFellowshipSpell)
            {
                target = this;
                return TargetCategory.Fellowship;
            }

            // direct landblock object
            target = CurrentLandblock?.GetObject(targetGuid);

            if (target != null)
                return targetGuid == Guid.Full ? TargetCategory.Self : TargetCategory.WorldObject;

            // self-wielded
            target = GetEquippedItem(targetGuid);
            if (target != null)
                return TargetCategory.Inventory;

            // inventory item
            target = GetInventoryItem(targetGuid);
            if (target != null)
                return TargetCategory.Inventory;

            // other selectable wielded
            target = CurrentLandblock?.GetWieldedObject(targetGuid, true);
            if (target != null)
                return TargetCategory.Wielded;

            // known trade objects
            var tradePartner = GetKnownTradeObj(new ObjectGuid(targetGuid));
            if (tradePartner != null)
            {
                target = tradePartner.GetEquippedItem(targetGuid);
                if (target != null)
                    return TargetCategory.Wielded;

                target = tradePartner.GetInventoryItem(targetGuid);
                if (target != null)
                    return TargetCategory.Inventory;
            }

            return TargetCategory.Undef;
        }

        /// <summary>
        /// Handles player untargeted casting message
        /// </summary>
        public void HandleActionMagicCastUnTargetedSpell(uint spellId, WorldObject casterItem = null)
        {
            //Console.WriteLine($"{Name}.HandleActionCastUnTargetedSpell({spellId})");

            // Mule (WaffleACE): a mule never casts, targeted or untargeted.
            if (MuleBlocked(MuleAction.CastSpell))
            {
                SendUseDoneEvent();
                return;
            }

            // PvP battlegrounds (Docs/Pvp/BATTLEGROUNDS.md "Respawn" 7): no casting while dead or in the pen, so a
            // respawning player cannot heal or buff teammates through the seal.
            if (PvpCastRefusedWhileRespawning)
            {
                SendUseDoneEvent(WeenieError.YoureTooBusy);
                return;
            }

            // PvP template cast gate: see HandleActionCastTargetedSpell.
            var templateRefusal = PvpTemplateCastBlocked(spellId, casterItem);
            if (templateRefusal != null)
            {
                SendPvpTemplateRefusal(templateRefusal);
                SendUseDoneEvent();
                return;
            }

            if (CombatMode != CombatMode.Magic)
            {
                log.Warn($"{Name}.HandleActionMagicCastUnTargetedSpell({spellId}) - CombatMode mismatch {CombatMode}, LastCombatMode {LastCombatMode}");

                if (LastCombatMode == CombatMode.Magic)
                    CombatMode = CombatMode.Magic;
                else
                {
                    SendUseDoneEvent();
                    return;
                }
            }

            if (FastTick && PhysicsObj.MovementManager.MotionInterpreter.InterpretedState.CurrentStyle != (uint)MotionStance.Magic)
            {
                log.Warn($"{Name} CombatMode: {CombatMode}, CurrentMotionState: {CurrentMotionState.Stance}.{CurrentMotionState.MotionState.ForwardCommand}, Physics: {(MotionStance)PhysicsObj.MovementManager.MotionInterpreter.InterpretedState.CurrentStyle}.{(MotionCommand)PhysicsObj.MovementManager.MotionInterpreter.InterpretedState.ForwardCommand}");
                ApplyPhysicsMotion(new Motion(MotionStance.Magic));
                SendUseDoneEvent(WeenieError.YoureTooBusy);
                return;
            }

            if (IsJumping)
            {
                SendUseDoneEvent(WeenieError.YouCantDoThatWhileInTheAir);
                return;
            }

            if (PKLogout)
            {
                SendUseDoneEvent(WeenieError.YouHaveBeenInPKBattleTooRecently);
                return;
            }

            if (IsBusy && MagicState.CanQueue)
            {
                MagicState.CastQueue = new CastQueue(CastQueueType.Untargeted, 0, spellId, casterItem);
                MagicState.CanQueue = false;
                return;
            }

            if (!VerifyBusy())
                return;

            // verify spell is contained in player's spellbook,
            // or in the weapon's spellbook in the case of built-in spells
            if (!VerifySpell(spellId))
                return;

            if (RecordCast.Enabled)
                RecordCast.OnCastUntargetedSpell(new Spell(spellId));

            MagicState.OnCastStart();

            StartPos = new Physics.Common.Position(PhysicsObj.Position);

            if (!CreatePlayerSpell(spellId))
                MagicState.OnCastDone();
        }

        /// <summary>
        /// Verifies spell is contained in player's spellbook,
        /// or in the weapon's spellbook in the case of built-in spells
        /// </summary>
        /// <param name="builtInSpell">If TRUE, casting a built-in spell from a weapon</param>
        public bool VerifySpell(uint spellId, WorldObject casterItem = null)
        {
            if (casterItem != null)
                return IsWeaponSpell(spellId, casterItem);
            else
                return SpellIsKnown(spellId);

            // send error message?
        }

        /// <summary>
        /// Returns TRUE if the currently equipped casting implement
        /// has a built-in spell
        /// </summary>
        public bool IsWeaponSpell(uint spellId, WorldObject casterItem)
        {
            var caster = GetEquippedWand();

            if (casterItem != null)
                caster = casterItem;

            if (caster == null || caster.SpellDID == null)
                return false;

            return caster.SpellDID == spellId;
        }

        public enum CastingPreCheckStatus
        {
            CastFailed,
            InvalidPKStatus,
            Success
        }

        public static float Windup_MaxMove = 6.0f;
        public static float Windup_MaxMoveSq = Windup_MaxMove * Windup_MaxMove;

        public bool VerifyBusy()
        {
            if (IsBusy || Teleporting || suicideInProgress)
            {
                SendUseDoneEvent(WeenieError.YoureTooBusy);
                return false;
            }
            return true;
        }

        public Spell ValidateSpell(uint spellId, bool isWeaponSpell = false)
        {
            var spell = new Spell(spellId);

            if (spell.NotFound)
            {
                if (spell._spellBase == null)
                {
                    Session.Network.EnqueueSend(new GameEventCommunicationTransientString(Session, $"SpellId {spell.Id} Invalid."));
                    SendUseDoneEvent(WeenieError.None);
                }
                else
                {
                    Session.Network.EnqueueSend(new GameMessageSystemChat($"{spell.Name} spell not implemented, yet!", ChatMessageType.System));
                    SendUseDoneEvent(WeenieError.MagicInvalidSpellType);
                }
                return null;
            }
            if (!isWeaponSpell && !HasComponentsForSpell(spell))
            {
                SendUseDoneEvent(WeenieError.YouDontHaveAllTheComponents);
                return null;
            }

            return spell;
        }

        public bool VerifySpellTarget(Spell spell, WorldObject target)
        {
            if (IsInvalidTarget(spell, target))
            {
                Session.Network.EnqueueSend(new GameEventCommunicationTransientString(Session, $"{spell.Name} cannot be cast on {target.Name}."));
                SendUseDoneEvent(WeenieError.None);
                return false;
            }
            return true;
        }

        /// <summary>
        /// Determines whether the target for the spell being cast is invalid
        /// </summary>
        protected bool IsInvalidTarget(Spell spell, WorldObject target)
        {
            var targetPlayer = target as Player;
            var targetCreature = target as Creature;

            // ensure target is enchantable
            if (!target.IsEnchantable) return true;

            // Self targeted spells should have a target of self
            if (spell.Flags.HasFlag(SpellFlags.SelfTargeted) && target != this)
                return true;

            // Invalidate non Item Enchantment spells cast against non Creatures or Players
            if (spell.School != MagicSchool.ItemEnchantment && targetCreature == null)
                return true;

            // Allegiance Gauntlet: a member held by the death hold may not heal or buff anyone inside the fight circle.
            if (ACE.Server.Avatars.Gauntlet.GauntletHooks.RefusesHeldSupport(this, target, ACE.Server.Avatars.Gauntlet.GauntletHooks.IsSupportSpellOn(target, spell)))
                return true;

            // World Events Hold: on a knight the valid spells are a health heal (while it accepts player heals) and a whitelisted buff,
            // decided here (ahead of the beneficial-on-creature and CanDamage rules below). After the death-hold refusal above, so a
            // held Gauntlet member cannot buff a knight. One field read for every other target.
            if (ACE.Server.WorldEvents.WorldEventHooks.IsInvalidHoldSpellTarget(targetCreature, spell, out var holdInvalid))
                return holdInvalid;

            // Allegiance Gauntlet (owner rulings 2026-11-21, 2026-12-03): members may heal and buff the Avatar fighter, and feed it
            // a heal transfer (Infuse / Stamina / Mana to Health Other), but only while its run's copy is live; every other spell
            // on it is refused. One type test for every other target.
            if (ACE.Server.Avatars.Gauntlet.GauntletAvatarFighter.IsInvalidFighterSpellTarget(targetCreature, spell, out var fighterInvalid))
                return fighterInvalid;

            // Fighting Mules (owner ruling 2026-12-17): any player may buff and heal a combat mule - their own or another account's - but
            // never harm or move one. A combat mule takes only the whitelist in FightingMule.AcceptsPlayerSpell (a beneficial buff, heal or
            // give-only transfer whose target type fits a creature; the plain-creature refusal below is for every other creature, and is
            // unchanged) and refuses every other spell here, before the cast spends anything (the cast-time backstop is
            // FightingMule.RefusesPlayerSpell in HandleCastSpell).
            if (targetCreature is FightingMule)
                return !FightingMule.AcceptsPlayerSpell(spell, target);

            // Invalidate beneficial spells against Creature/Non-player targets
            if (targetCreature != null && targetPlayer == null && spell.IsBeneficial)
                return true;

            // check item spells
            if (targetCreature == null && target.WielderId != null)
            {
                var parent = CurrentLandblock.GetObject(target.WielderId.Value) as Player;

                // Invalidate beneficial spells against monster wielded items
                if (parent == null && spell.IsBeneficial)
                    return true;

                // Invalidate harmful spells against player wielded items, depending on pk status
                if (parent != null && spell.IsHarmful && CheckPKStatusVsTarget(parent, spell) != null)
                    return true;
            }

            // verify target type for item enchantment
            if (spell.School == MagicSchool.ItemEnchantment && !VerifyNonComponentTargetType(spell, target))
            {
                if (spell.DispelSchool != MagicSchool.ItemEnchantment || !PropertyManager.GetBool("item_dispel").Item)
                    return true;
            }

            // brittlemail / lure / other negative item spells cannot be cast with player as target

            // TODO: by end of retail, players couldn't cast any negative spells on themselves
            // this feature is currently in ace for dev testing...
            if (target == this && spell.IsNegativeRedirectable)
                return true;

            if (targetCreature != null && targetCreature != this && spell.NonComponentTargetType == ItemType.Creature && !CanDamage(targetCreature))
                return true;

            return false;
        }

        /// <summary>
        /// A player spell's range at a magic skill: BaseRangeConstant + skill x BaseRangeMod, capped at the outdoor radar
        /// range (<see cref="MaxRadarRange_Outdoors"/>). The formula VerifySpellRange checks a hand cast against, and the one
        /// an Echo Cast wisp measures from its own position (EchoWisp.PickTarget).
        /// </summary>
        public static float MaxSpellRange(float baseRangeConstant, float baseRangeMod, uint magicSkill)
        {
            return Math.Min(baseRangeConstant + magicSkill * baseRangeMod, MaxRadarRange_Outdoors);
        }

        public bool VerifySpellRange(WorldObject target, TargetCategory targetCategory, Spell spell, WorldObject casterItem, uint magicSkill)
        {
            if (targetCategory != TargetCategory.WorldObject && targetCategory != TargetCategory.Wielded || target.Guid == Guid)
                return true;

            var targetLoc = target;
            if (targetLoc.WielderId != null)
                targetLoc = CurrentLandblock?.GetObject(targetLoc.WielderId.Value);

            float distanceTo = Location.Distance2D(targetLoc.Location);

            if (casterItem == null)
            {
                // use init + ranks, same as acclient DetermineSpellRange -> InqSkillLevel
                // this is much lower than base, and omits things like attribute formula + base augs + enlightenment
                var playerSkill = GetCreatureSkill(spell.School);
                magicSkill = playerSkill.InitLevel + playerSkill.Ranks;
            }

            var maxRange = MaxSpellRange(spell.BaseRangeConstant, spell.BaseRangeMod, magicSkill);

            if (distanceTo > maxRange)
            {
                SendUseDoneEvent(WeenieError.MissileOutOfRange);
                return false;
            }

            // bootstrapping this function for indoor/outdoor check, since it is called both before and after windup
            if (spell.Flags.HasFlag(SpellFlags.NotIndoor))
            {
                if (Location.Indoors || target != null && target.Location.Indoors)
                {
                    SendUseDoneEvent(WeenieError.YourSpellCannotBeCastInside);
                    return false;
                }
            }
            if (spell.Flags.HasFlag(SpellFlags.NotOutdoor))
            {
                if (!Location.Indoors || target != null && !target.Location.Indoors)
                {
                    SendUseDoneEvent(WeenieError.YourSpellCannotBeCastOutside);
                    return false;
                }
            }
            return true;
        }

        public CastingPreCheckStatus GetCastingPreCheckStatus(Spell spell, uint magicSkill, bool isWeaponSpell)
        {
            var difficulty = spell.Power;

            var castingPreCheckStatus = CastingPreCheckStatus.CastFailed;

            if (magicSkill > 0 && magicSkill >= (int)difficulty - 50)
            {
                var chance = SkillCheck.GetMagicSkillChance((int)magicSkill, (int)difficulty);
                var rng = ThreadSafeRandom.Next(0.0f, 1.0f);
                if (chance > rng)
                    castingPreCheckStatus = CastingPreCheckStatus.Success;
            }

            // build-in spells never fizzle
            if (isWeaponSpell)
                castingPreCheckStatus = CastingPreCheckStatus.Success;

            // limit casting time between war and void
            if (spell.School == MagicSchool.VoidMagic && LastSuccessCast_School == MagicSchool.WarMagic ||
                spell.School == MagicSchool.WarMagic && LastSuccessCast_School == MagicSchool.VoidMagic)
            {
                // roll each time?
                var timeLimit = ThreadSafeRandom.Next(3.0f, 5.0f);

                if (Time.GetUnixTime() - LastSuccessCast_Time < timeLimit)
                {
                    var curType = spell.School == MagicSchool.WarMagic ? "War" : "Void";
                    var prevType = LastSuccessCast_School == MagicSchool.VoidMagic ? "Nether" : "Elemental";

                    Session.Network.EnqueueSend(new GameMessageSystemChat($"The {prevType} energies permeating your blood cause this {curType} magic to fail.", ChatMessageType.Magic));

                    castingPreCheckStatus = CastingPreCheckStatus.CastFailed;
                }
            }
            return castingPreCheckStatus;
        }

        public bool CalculateManaUsage(CastingPreCheckStatus castingPreCheckStatus, Spell spell, WorldObject target, WorldObject casterItem, out uint manaUsed)
        {
            manaUsed = 0;
            if (castingPreCheckStatus == CastingPreCheckStatus.Success)
            {
                manaUsed = CalculateManaUsage(this, spell, target);

                // class abilities: Overchannel / Spell AOE mana surcharge on the player's own war casts
                // (never weapon-spell procs, which draw from item mana). Surcharging here means an
                // unaffordable surcharge fails the affordability check below - the intended mana brake.
                if (casterItem == null)
                {
                    manaUsed = (uint)Math.Round(manaUsed * GetClassAbilityManaSurcharge(spell));

                    // Efficiency (WeaponModId.Efficiency): reduces spell mana cost on the player's own casts
                    // (never weapon-spell procs, which draw from item mana above). Read off the equipped
                    // WAND, not the melee/missile weapon - see Player_WeaponMods.cs for why the two accessors
                    // are separate.
                    var preEfficiency = manaUsed;

                    // Knot loot: Frugal Hand (summed over equipped items) adds to Efficiency before the single cost multiplier.
                    manaUsed = (uint)Math.Round(manaUsed * WeaponModCombat.CostMultiplier(KnotTraitCombat.CostFraction(GetCasterOnlyModValue(WeaponModId.Efficiency), GetKnotFrugalFraction())));

                    if (preEfficiency >= 1 && manaUsed < 1)
                        manaUsed = 1;
                }
            }
            else if (castingPreCheckStatus == CastingPreCheckStatus.CastFailed)
                manaUsed = 5;   // todo: verify with retail

            var currentMana = Mana.Current;
            if (casterItem != null)
            {
                //var caster = GetEquippedWand();
                currentMana = (uint)(casterItem.ItemCurMana ?? 0);
            }

            if (manaUsed > currentMana)
            {
                SendUseDoneEvent(WeenieError.YouDontHaveEnoughManaToCast);
                return false;
            }

            Proficiency.OnSuccessUse(this, GetCreatureSkill(Skill.ManaConversion), spell.PowerMod);

            return true;
        }

        public void DoSpellWords(Spell spell, bool isWeaponSpell)
        {
            spell.Formula.GetPlayerFormula(this);

            var spellWords = spell._spellBase.GetSpellWords(DatManager.PortalDat.SpellComponentsTable);
            if (!string.IsNullOrWhiteSpace(spellWords) && !isWeaponSpell)
                EnqueueBroadcast(new GameMessageHearSpeech(spellWords, GetNameWithSuffix(), Guid.Full, ChatMessageType.Spellcasting), LocalBroadcastRange);

            OnTalk(spellWords);
        }

        public static float CastSpeed = 2.0f;       // from retail pcaps, player animation speed for windup / first half of cast gesture

        // Per-cast multiplier on CastSpeed for the cast currently being enqueued. 1.0 normally; the
        // Mana Rush class ability (internal name netherrush) sets it above 1.0 at the two cast entry points, just
        // before DoWindupGestures/DoCastGesture. Reset each cast (ApplyNetherRushCastSpeed returns 1.0 when
        // unlearned, with no stacks, or for a harmful spell aimed at another player - every school counts), so it
        // never leaks into a later cast.
        private float castSpeedMultiplier = 1.0f;

        private float EffectiveCastSpeed => CastSpeed * castSpeedMultiplier;

        public void DoWindupGestures(Spell spell, bool isWeaponSpell, ActionChain castChain)
        {
            if (spell.Flags.HasFlag(SpellFlags.FastCast) || isWeaponSpell)
                return;

            if (FastTick)
            {
                castChain.AddAction(this, () =>
                {
                    PhysicsObj.StopCompletely(false);

                    MagicState.TurnStarted = false;
                    MagicState.IsTurning = false;
                });
            }

            var windupTime = 0.0f;

            foreach (var windupGesture in spell.Formula.WindupGestures)
            {
                if (RecordCast.Enabled)
                {
                    castChain.AddAction(this, () =>
                    {
                        var animLength = Physics.Animation.MotionTable.GetAnimationLength(MotionTableId, CurrentMotionState.Stance, windupGesture, EffectiveCastSpeed);
                        RecordCast.Log($"Windup Gesture: {windupGesture}, Windup Time: {animLength}");
                    });
                }

                // don't mess with CurrentMotionState here?
                if (!FastTick)
                    windupTime = EnqueueMotionMagic(castChain, windupGesture, EffectiveCastSpeed);

                /*Console.WriteLine($"{spell.Name}");
                Console.WriteLine($"Windup Gesture: " + windupGesture);
                Console.WriteLine($"Windup time: " + windupTime);
                Console.WriteLine("-------");*/
            }

            if (FastTick)
                windupTime = EnqueueMotionAction(castChain, spell.Formula.WindupGestures, EffectiveCastSpeed, MotionStance.Magic, checkCasting: true);
        }

        public void DoCastGesture(Spell spell, WorldObject casterItem, ActionChain castChain)
        {
            MagicState.CastGesture = spell.Formula.CastGesture;

            if (casterItem != null)
            {
                //var caster = GetEquippedWand();
                if (casterItem.UseUserAnimation != 0)
                    MagicState.CastGesture = casterItem.UseUserAnimation;
            }

            if (RecordCast.Enabled)
            {
                castChain.AddAction(this, () =>
                {
                    var animLength = Physics.Animation.MotionTable.GetAnimationLength(MotionTableId, CurrentMotionState.Stance, MagicState.CastGesture, EffectiveCastSpeed);
                    RecordCast.Log($"Cast Gesture: {MagicState.CastGesture}, Cast Time: {animLength}");
                });
            }

            castChain.AddAction(this, () =>
            {
                if (!MagicState.IsCasting) return;

                MagicState.CastGestureStartTime = DateTime.UtcNow;

                if (FastTick)
                    PhysicsObj.StopCompletely(false);
            });

            if (MagicState.CastGesture == MotionCommand.Invalid)
                MagicState.CastGesture = MotionCommand.Ready;

            var castTime = 0.0f;
            if (FastTick)
                castTime = EnqueueMotion(castChain, MagicState.CastGesture, EffectiveCastSpeed, true, null, true);
            else
                castTime = EnqueueMotionMagic(castChain, MagicState.CastGesture, EffectiveCastSpeed);

            //Console.WriteLine($"Cast Gesture: " + MagicState.CastGesture);
            //Console.WriteLine($"Cast time: " + castTime);
        }

        // 20 from MoveToManager threshold?
        public const float MaxAngle = 5;

        public void DoCastSpell(MagicState _state, bool checkAngle = true)
        {
            //Console.WriteLine("DoCastSpell");

            if (!MagicState.IsCasting)
                return;

            var state = _state?.CastSpellParams;

            if (state == null)
            {
                log.Warn($"{Name}.DoCastSpell(): null state detected");
                log.Warn(_state);

                // send UseDone?
                SendUseDoneEvent(WeenieError.BadCast);

                return;
            }

            DoCastSpell(state.Spell, state.CasterItem, state.MagicSkill, state.ManaUsed, state.Target, state.Status, checkAngle);
        }

        public bool IsWithinAngle(WorldObject target)
        {
            // TODO: investigate this more, difference for GetAngle() between ACE and ac physics engine
            var angle = 0.0f;
            if (target != this)
            {
                if (target.CurrentLandblock == null)
                {
                    FindObject(target.Guid.Full, SearchLocations.Everywhere, out _, out var rootOwner, out _);

                    if (rootOwner == null)
                        log.Error($"{Name}.IsWithinAngle({target.Name} ({target.Guid})) - couldn't find rootOwner");

                    else if (rootOwner != this)
                        angle = GetAngle(rootOwner);
                }
                else
                    angle = GetAngle(target);
            }

            //Console.WriteLine($"Angle: " + angle);
            var maxAngle = PropertyManager.GetDouble("spellcast_max_angle").Item;

            if (RecordCast.Enabled)
                RecordCast.Log($"DoCastSpell(angle={angle} vs. {maxAngle})");

            return angle <= maxAngle;
        }

        public void DoCastSpell(Spell spell, WorldObject casterItem, uint magicSkill, uint manaUsed, WorldObject target, CastingPreCheckStatus castingPreCheckStatus, bool checkAngle = true)
        {
            if (target != null)
            {
                // verify target still exists
                var targetCategory = GetTargetCategory(target.Guid.Full, spell.Id, out target);

                if (target == null)
                {
                    SendWeenieError(WeenieError.TargetNotAcquired);
                    FinishCast();
                    return;
                }

                // do second rotate, if applicable
                // TODO: investigate this more, difference for GetAngle() between ACE and ac physics engine
                if (checkAngle && !IsWithinAngle(target))
                {
                    if (!FastTick)
                    {
                        var rotateTime = Rotate(target);

                        var actionChain = new ActionChain();
                        actionChain.AddDelaySeconds(rotateTime);
                        actionChain.AddAction(this, () => DoCastSpell(spell, casterItem, magicSkill, manaUsed, target, castingPreCheckStatus, false));
                        actionChain.EnqueueChain();
                    }
                    else
                    {
                        // the turn-wait clock keeps running across the re-issue (CastTurnTimeout)
                        MagicState.BeginTurnWait(DateTime.UtcNow);

                        if (PhysicsObj.MovementManager.MotionInterpreter.InterpretedState.TurnCommand == 0)
                            TurnTo_Magic(target);
                        else
                            MagicState.PendingTurnRelease = true;
                    }

                    return;
                }

                // verify spell range
                if (!VerifySpellRange(target, targetCategory, spell, casterItem, magicSkill))
                {
                    FinishCast();
                    return;
                }
            }

            if (IsDead)
            {
                FinishCast();
                return;
            }

            // facing resolved: the spell releases now, so this phase is no longer waiting on a turn
            MagicState.EndTurnWait();

            DoCastSpell_Inner(spell, casterItem, manaUsed, target, castingPreCheckStatus);
        }

        public WorldObject TurnTarget;

        public void TurnTo_Magic(WorldObject target)
        {
            //Console.WriteLine($"{Name}.TurnTo_Magic()");
            TurnTarget = target;

            MagicState.TurnStarted = true;
            MagicState.IsTurning = true;

            if (FastTick)
            {
                // the cast now waits on this turn; bounded by spellcast_turn_timeout_seconds (CheckCastTurnTimeout).
                // A no-op when the clock is already running, so a re-issued turn does not restart it.
                MagicState.BeginTurnWait(DateTime.UtcNow);

                if (PropertyManager.GetDouble("spellcast_max_angle").Item > 5.0f && IsWithinAngle(target))
                {
                    // emulate current gdle TurnTo - doesn't match retail, but some players may prefer this
                    OnMoveComplete_Magic(WeenieError.None);
                    return;
                }

                // verify cast radius before every automatic TurnTo after windup
                if (!VerifyCastRadius())
                    return;

                var stopCompletely = !MagicState.CastMotionDone;
                //var stopCompletely = true;

                CreateTurnToChain2(target, null, null, stopCompletely, MagicState.AlwaysTurn);

                MagicState.AlwaysTurn = false;
            }
        }

        public Physics.Common.Position StartPos { get; set; }

        public void DoCastSpell_Inner(Spell spell, WorldObject casterItem, uint manaUsed, WorldObject target, CastingPreCheckStatus castingPreCheckStatus, bool finishCast = true)
        {
            if (RecordCast.Enabled)
                RecordCast.Log($"DoCastSpell_Inner()");

            if (MagicState.CastMeter)
            {
                var gestureTime = Physics.Animation.MotionTable.GetAnimationLength(MotionTableId, CurrentMotionState.Stance, MagicState.CastGesture, EffectiveCastSpeed);
                var castTime = DateTime.UtcNow - MagicState.CastGestureStartTime;
                var efficiency = 1.0f - (float)castTime.TotalSeconds / gestureTime;
                var msg = $"Cast efficiency: {efficiency * 100}%";
                Session.Network.EnqueueSend(new GameMessageSystemChat(msg, ChatMessageType.Broadcast));
            }

            // consume mana
            var caster = casterItem ?? GetEquippedWand();  // TODO: persist this from the beginning, since this is done with delay

            var isWeaponSpell = casterItem != null;

            var itemCaster = isWeaponSpell ? caster : null;

            if (!isWeaponSpell)
                UpdateVitalDelta(Mana, -(int)manaUsed);
            else
            {
                if (itemCaster != null)
                    itemCaster.ItemCurMana -= (int)manaUsed;
                else
                    castingPreCheckStatus = CastingPreCheckStatus.CastFailed;
            }

            // consume spell components
            if (!isWeaponSpell)
                TryBurnComponents(spell);

            // check windup move distance cap
            var dist = StartPos.Distance(PhysicsObj.Position);

            // only PKs affected by these caps?
            if (dist > Windup_MaxMove && PlayerKillerStatus != PlayerKillerStatus.NPK)
            {
                //player.Session.Network.EnqueueSend(new GameEventWeenieError(player.Session, WeenieError.YouHaveMovedTooFar));
                Session.Network.EnqueueSend(new GameMessageSystemChat("Your movement disrupted spell casting!", ChatMessageType.Magic));

                EnqueueBroadcast(new GameMessageScript(Guid, PlayScript.Fizzle, 0.5f));

                if (finishCast)
                    FinishCast();

                return;
            }

            var pk_error = CheckPKStatusVsTarget(target, spell);
            if (pk_error != null)
                castingPreCheckStatus = CastingPreCheckStatus.InvalidPKStatus;

            switch (castingPreCheckStatus)
            {
                case CastingPreCheckStatus.Success:

                    // FORK: Blood Price (Blood Mage T3) - a damaging spell of any school also costs health.
                    // Charged HERE and only here: on a committed, successful cast, after mana, and once per
                    // cast rather than once per projectile or per target. A fizzle takes the default branch
                    // below and never reaches this, so it is billed no health.
                    ApplyBloodPriceCost(spell, target);

                    if (!spell.IsFellowshipSpell)
                    {
                        // Echo Cast (Archmage T3): the committed hand cast rolls for a wisp once, after the cast itself,
                        // with the Life basis HandleCastSpell_Projectile noted for it (first write wins). A wisp's own
                        // casts never come through here (Player.CastAsEchoWisp calls HandleCastSpell directly).
                        EchoWispBasis.Arm();
                        CreatePlayerSpell(target, spell, isWeaponSpell);
                        TryTriggerEchoWisp(spell, target, EchoWispBasis.Take(), inheritsProcCasterSkill: false);
                    }
                    else
                    {
                        var fellows = GetFellowshipTargets();
                        foreach (var fellow in fellows)
                            CreatePlayerSpell(fellow, spell, isWeaponSpell);
                    }

                    // handle self procs (never for a heal transfer on the Allegiance Avatar fighter: it heals, it is no attack)
                    if (spell.IsHarmful && target != this && !ACE.Server.Avatars.Gauntlet.GauntletHooks.IsHealTransferOnFighter(target, spell))
                        TryProcEquippedItems(this, this, true, caster);

                    break;

                case CastingPreCheckStatus.InvalidPKStatus:

                    if (spell.NumProjectiles > 0)
                        HandleCastSpell(spell, target, itemCaster, caster, isWeaponSpell);
                    break;

                default:
                    EnqueueBroadcast(new GameMessageScript(Guid, PlayScript.Fizzle, 0.5f));
                    SendWeenieError(WeenieError.YourSpellFizzled);
                    break;
            }


            if (pk_error != null && spell.NumProjectiles == 0 && !ACE.Server.Pvp.PvpArenaHookSettings.IsSpawnProtectedRefusal(pk_error))
            {
                Session.Network.EnqueueSend(new GameEventWeenieErrorWithString(Session, pk_error[0], target.Name));

                if (target is Player targetPlayer)
                    targetPlayer.Session.Network.EnqueueSend(new GameEventWeenieErrorWithString(targetPlayer.Session, pk_error[1], Name));
            }

            if (finishCast)
                FinishCast();
        }

        public void FinishCast()
        {
            var hasWindupGestures = MagicState.CastSpellParams?.HasWindupGestures ?? true;
            var castGesture = MagicState.CastGesture;

            if (FastTick)
                castGesture = hasWindupGestures ? CurrentMotionState.MotionState.ForwardCommand : MagicState.CastGesture;

            var selfTarget = !hasWindupGestures && MagicState.CastSpellParams.Target == this;

            MagicState.OnCastDone();

            IsBusy = true;

            var queue = PropertyManager.GetBool("spellcast_recoil_queue").Item;

            if (queue)
                MagicState.CanQueue = true;

            if (FastTick)
            {
                var fastbuff = selfTarget && PropertyManager.GetBool("fastbuff").Item;

                // return to magic ready stance
                var actionChain = new ActionChain();
                EnqueueMotion(actionChain, MotionCommand.Ready, 1.0f, true, castGesture, false, fastbuff);
                actionChain.AddAction(this, () =>
                {
                    IsBusy = false;
                    SendUseDoneEvent();

                    if (queue)
                        HandleCastQueue();

                    //Console.WriteLine("====================================");
                });
                actionChain.EnqueueChain();
            }
            else
            {
                // temporarily old version:

                // return to magic combat stance
                var returnStance = new Motion(MotionStance.Magic, MotionCommand.Ready, 1.0f);
                EnqueueBroadcastMotion(returnStance);

                var actionChain = new ActionChain();
                actionChain.AddDelaySeconds(1.0f);   // TODO: get actual recoil timing
                actionChain.AddAction(this, () => {

                    IsBusy = false;
                    SendUseDoneEvent();

                    if (queue)
                        HandleCastQueue();
                });
                actionChain.EnqueueChain();
            }

        }

        /// <summary>
        /// Method used for handling player targeted spell casts
        /// </summary>
        /// <param name="builtInSpell">If TRUE, casting a built-in spell from a weapon</param>
        public bool CreatePlayerSpell(WorldObject target, TargetCategory targetCategory, uint spellId, WorldObject casterItem)
        {
            var creatureTarget = target as Creature;

            var spell = ValidateSpell(spellId, casterItem != null);
            if (spell == null)
                return false;

            if (!VerifySpellTarget(spell, target))
                return false;

            // if casting implement has spell built in,
            // use spellcraft from the item, instead of player's magic skill?
            var caster = casterItem ?? GetEquippedWand();
            var isWeaponSpell = casterItem != null && IsWeaponSpell(spell.Id, casterItem);

            // Grab player's skill level in the spell's Magic School
            var magicSkill = GetCreatureSkill(spell.School).Current;
            if (isWeaponSpell && caster.ItemSpellcraft != null)
                magicSkill = (uint)caster.ItemSpellcraft;

            // verify spell range
            if (!VerifySpellRange(target, targetCategory, spell, casterItem, magicSkill))
                return false;

            // get casting pre-check status
            var castingPreCheckStatus = GetCastingPreCheckStatus(spell, magicSkill, isWeaponSpell);

            // calculate mana usage
            if (!CalculateManaUsage(castingPreCheckStatus, spell, target, casterItem, out var manaUsed))
                return false;

            // spell words
            DoSpellWords(spell, isWeaponSpell);

            var spellChain = new ActionChain();
            //StartPos = new Physics.Common.Position(PhysicsObj.Position);

            // class abilities: Mana Rush (every school, PvE only - hence the target) scales cast speed; once per
            // committed cast. Quick Refresh (WeaponModId.QuickRefresh) composes multiplicatively here, see
            // Player_WeaponMods_Casting.cs.
            castSpeedMultiplier = ApplyClassAbilityCastSpeed(spell, target) * GetWeaponModCastSpeedMod(spell, target) * GetKnotCelerityCastSpeedMod();

            // do wind-up gestures: fastcast has no windup (creature enchantments)
            DoWindupGestures(spell, isWeaponSpell, spellChain);

            // cast spell
            DoCastGesture(spell, casterItem, spellChain);

            MagicState.SetCastParams(spell, casterItem, magicSkill, manaUsed, target, castingPreCheckStatus);

            if (!FastTick)
                spellChain.AddAction(this, () => DoCastSpell(MagicState));

            spellChain.EnqueueChain();

            return true;
        }

        public List<Player> GetFellowshipTargets()
        {
            if (Fellowship != null)
                return Fellowship.GetFellowshipMembers().Values.ToList();
            else
                return new List<Player>() { this };
        }

        private void CreatePlayerSpell(WorldObject target, Spell spell, bool isWeaponSpell)
        {
            var targetCreature = target as Creature;
            var targetPlayer = target as Player;

            LastSuccessCast_School = spell.School;
            LastSuccessCast_Time = Time.GetUnixTime();

            var caster = GetEquippedWand();

            var itemCaster = isWeaponSpell ? caster : null;

            // verify after windup, still consumes mana
            if (spell.MetaSpellType == SpellType.Dispel && !VerifyDispelPKStatus(this, target))
                return;

            switch (spell.School)
            {
                case MagicSchool.ItemEnchantment:

                    TryCastItemEnchantment_WithRedirects(spell, target, itemCaster);

                    // use target resistance?
                    Proficiency.OnSuccessUse(this, GetCreatureSkill(Skill.ItemEnchantment), spell.PowerMod);

                    if (spell.IsHarmful)
                    {
                        var playerRedirect = targetPlayer;
                        if (playerRedirect == null && target?.WielderId != null)
                            playerRedirect = CurrentLandblock?.GetObject(target.WielderId.Value) as Player;

                        if (playerRedirect != null)
                            UpdatePKTimers(this, playerRedirect);
                    }
                    break;

                default:

                    if (!spell.IsProjectile)
                    {
                        if (targetPlayer == null)
                            OnAttackMonster(targetCreature);

                        if (TryResistSpell(target, spell, itemCaster))
                            break;

                        if (targetCreature != null && targetCreature.NonProjectileMagicImmune)
                        {
                            Session.Network.EnqueueSend(new GameMessageSystemChat($"You fail to affect {targetCreature.Name} with {spell.Name}", ChatMessageType.Magic));
                            break;
                        }

                        // Allegiance Gauntlet: a hand-cast heal or buff on a member, or a heal / heal transfer on the fighter,
                        // counts toward the caster's crate. The hand cast never reaches TryCastSpell_Inner (whose call covers
                        // item, gem and proc casts), so it reports here, once, after the resist and immunity checks. A harmful
                        // spell returns after one bool test.
                        ACE.Server.Avatars.Gauntlet.GauntletHooks.OnBeneficialAct(this, target, spell.IsBeneficial || ACE.Server.Avatars.Gauntlet.GauntletHooks.IsHealTransferOnFighter(target, spell));
                    }

                    HandleCastSpell(spell, target, itemCaster, caster, isWeaponSpell);

                    if (!spell.IsProjectile)
                    {
                        // a heal transfer on the Allegiance Avatar fighter is support, not an attack: no target procs, the
                        // beneficial proficiency path (one type test for every other target)
                        if (spell.IsHarmful && !ACE.Server.Avatars.Gauntlet.GauntletHooks.IsHealTransferOnFighter(targetCreature, spell))
                        {
                            if (targetCreature != null)
                                Proficiency.OnSuccessUse(this, GetCreatureSkill(spell.School), targetCreature.GetCreatureSkill(Skill.MagicDefense).Current);

                            // handle target procs
                            if (targetCreature != null && targetCreature != this)
                                TryProcEquippedItems(this, targetCreature, false, caster);

                            if (targetPlayer != null)
                                UpdatePKTimers(this, targetPlayer);
                        }
                        else
                            Proficiency.OnSuccessUse(this, GetCreatureSkill(spell.School), spell.PowerMod);
                    }

                    break;
            }
        }

        /// <summary>
        /// Method used for handling player untargeted spell casts
        /// </summary>
        public bool CreatePlayerSpell(uint spellId)
        {
            var spell = ValidateSpell(spellId);
            if (spell == null)
                return false;

            // get player's current magic skill
            var magicSkill = GetCreatureSkill(spell.School).Current;

            var castingPreCheckStatus = GetCastingPreCheckStatus(spell, magicSkill, false);

            // calculate mana usage
            if (!CalculateManaUsage(castingPreCheckStatus, spell, null, null, out var manaUsed))
                return false;

            // begin spellcasting
            DoSpellWords(spell, false);

            var spellChain = new ActionChain();

            //StartPos = new Physics.Common.Position(PhysicsObj.Position);

            // class abilities: Mana Rush (every school) scales cast speed; once per committed cast
            // Quick Refresh (WeaponModId.QuickRefresh) composes multiplicatively here, see
            // Player_WeaponMods_Casting.cs. This is an untargeted (self) cast, so target is null.
            castSpeedMultiplier = ApplyClassAbilityCastSpeed(spell) * GetWeaponModCastSpeedMod(spell, null) * GetKnotCelerityCastSpeedMod();

            // do wind-up gestures: fastcast has no windup (creature enchantments)
            DoWindupGestures(spell, false, spellChain);

            // do cast gesture
            DoCastGesture(spell, null, spellChain);

            // cast untargeted spell
            MagicState.SetCastParams(spell, null, magicSkill, manaUsed, null, castingPreCheckStatus);

            if (!FastTick)
                spellChain.AddAction(this, () => DoCastSpell(MagicState));

            spellChain.EnqueueChain();

            return true;
        }

        public void TryBurnComponents(Spell spell)
        {
            if (PvpMatchComponentsWaived || SafeSpellComponents || PropertyManager.GetBool("safe_spell_comps").Item)
                return;

            var burned = spell.TryBurnComponents(this);
            if (burned.Count == 0) return;

            // decrement components
            for (var i = burned.Count - 1; i >= 0; i--)
            {
                var component = burned[i];

                if (!SpellFormula.SpellComponentsTable.SpellComponents.TryGetValue(component, out var spellComponent))
                {
                    log.Error($"{Name}.TryBurnComponents(): Couldn't find SpellComponent {component}");
                    continue;
                }

                var wcid = Spell.GetComponentWCID(component);
                if (wcid == 0) continue;

                // PvP template: only a component the gate lets count (an issued one while templated) is burned
                var item = GetSpellComponentItems(wcid).FirstOrDefault();
                if (item == null)
                {
                    if (SpellComponentsRequired && PropertyManager.GetBool("require_spell_comps").Item)
                        log.Warn($"{Name}.TryBurnComponents({spellComponent.Name}): not found in inventory");
                    else
                        burned.RemoveAt(i);

                    continue;
                }
                TryConsumeFromInventoryWithNetworking(item, 1);
            }

            if (burned.Count == 0)
                return;

            // send message to player
            var msg = Spell.GetConsumeString(burned);
            Session.Network.EnqueueSend(new GameMessageSystemChat(msg, ChatMessageType.Magic));
        }

        /// <summary>
        /// Returns TRUE if the player has the required number of components to cast spell
        /// </summary>
        public bool HasComponentsForSpell(Spell spell)
        {
            spell.Formula.GetPlayerFormula(this);

            if (PvpMatchComponentsWaived || !SpellComponentsRequired || !PropertyManager.GetBool("require_spell_comps").Item)
                return true;

            var requiredComps = spell.Formula.GetRequiredComps();

            foreach (var kvp in requiredComps)
            {
                var wcid = kvp.Key;
                var required = kvp.Value;

                // PvP template: only a component the gate lets count (an issued one while templated) is available
                var available = GetNumSpellComponents(wcid);

                if (required > available)
                    return false;
            }
            return true;
        }

        public void HandleMotionDone_Magic(uint motionID, bool success)
        {
            //Console.WriteLine($"HandleMotionDone_Magic({(MotionCommand)motionID}, {success})");

            if (!FastTick || !MagicState.IsCasting) return;

            if (motionID == (uint)MagicState.CastGesture)
            {
                if (RecordCast.Enabled)
                    RecordCast.Log($"{Name}.HandleMotionDone_Magic({(MotionCommand)motionID}, {success}) - cast gesture done");

                MagicState.CastMotionDone = true;

                // bind the follow-up to THIS cast: a forced drain (motion-stall clear, cast_timeout Fail, a jump) can
                // complete the gesture of a cast that then ends in the same call; if a new cast starts within the
                // tick, the stale follow-up must not cast the new spell before its own gesture
                var castNum = MagicState.CastNum;

                var actionChain = new ActionChain();
                actionChain.AddDelayForOneTick();
                actionChain.AddAction(this, () =>
                {
                    if (!MagicState.IsCasting || MagicState.CastNum != castNum) return;

                    MagicState.AlwaysTurn = true;

                    DoCastSpell(MagicState);
                });
                actionChain.EnqueueChain();
            }
        }

        public void OnMoveComplete_Magic(WeenieError status)
        {
            //Console.WriteLine($"OnMoveComplete_Magic({status})");

            if (!FastTick || !MagicState.IsCasting || !MagicState.TurnStarted)
                return;

            // this occurs after the player is done turning
            // before the windup, or after the first half of the cast motion
            // either completed or cancelled

            if (RecordCast.Enabled)
                RecordCast.Log($"{Name}.OnMoveComplete_Magic({status}) - DoCastSpell");

            MagicState.IsTurning = false;

            var checkAngle = status != WeenieError.None;

            // bind the follow-up to THIS cast: if it ends (timeout, FailCast) and a new one starts within the tick,
            // the stale continuation must not drive the new cast
            var castNum = MagicState.CastNum;

            var actionChain = new ActionChain();
            actionChain.AddDelayForOneTick();
            actionChain.AddAction(this, () =>
            {
                if (!MagicState.IsCasting || MagicState.CastNum != castNum) return;

                if (!MagicState.CastMotionDone)
                    DoWindup(MagicState.WindupParams, checkAngle);
                else
                    DoCastSpell(MagicState, checkAngle);
            });
            actionChain.EnqueueChain();
        }

        public void FailCast(bool tryFizzle = true)
        {
            var parms = MagicState.CastSpellParams;

            var werror = WeenieError.None;

            if (parms != null && tryFizzle)
            {
                DoCastSpell_Inner(parms.Spell, parms.CasterItem, parms.ManaUsed, parms.Target, CastingPreCheckStatus.CastFailed, false);

                werror = WeenieError.YourSpellFizzled;
            }
            SendUseDoneEvent(werror);

            MagicState.OnCastDone();
        }

        public void OnTurnRelease()
        {
            MagicState.PendingTurnRelease = false;

            if (!MagicState.CastMotionDone)
                DoWindup(MagicState.WindupParams, true);
            else
                DoCastSpell(MagicState, true);
        }

        public bool VerifyCastRadius()
        {
            if (MagicState.CastGestureStartTime != DateTime.MinValue)
            {
                var dist = StartPos.Distance(PhysicsObj.Position);

                if (dist > Windup_MaxMove && PlayerKillerStatus != PlayerKillerStatus.NPK)
                {
                    FailCast();
                    return false;
                }
            }
            return true;
        }

        public void CheckTurn()
        {
            // verify cast radius while manually moving after windup
            if (!VerifyCastRadius())
                return;

            if (TurnTarget != null && IsWithinAngle(TurnTarget))
            {
                if (MagicState.PendingTurnRelease)
                    OnTurnRelease();
                else
                    PhysicsObj.StopCompletely(false);
            }
        }

        private readonly MotionStallWatchdog.LogGate castTurnTimeoutLogGate = new MotionStallWatchdog.LogGate();

        /// <summary>
        /// WaffleACE: per-tick bound on a FastTick cast waiting to face its target (see CastTurnTimeout). Called from
        /// UpdateObjectPhysics only while MagicState.TurnWaitStart is set. Time the turn spends held behind a healthy
        /// (not yet stale) animation queue is not counted. On expiry (CastTurnTimeout.Decide):
        /// - before the windup the cast fails (FailCast: a bare UseDone, nothing spent yet);
        /// - after the launch gesture the spell is released (one tick later, in an action chain bound to the cast by
        ///   CastNum) without the angle check, the way the non-FastTick path
        ///   releases after its timed Rotate (DoCastSpell(..., checkAngle: false)), after VerifyCastRadius, so a PK who
        ///   moved too far still fails.
        /// A turn blocked behind a stale queue has that queue cleared first (ClearMotionStall, the cast clock having
        /// served as the watchdog's dwell), and the leftover turn-to is dropped. No timer is scheduled, so nothing can
        /// fire after the cast ends. UpdateObjectPhysics has no catch of its own, so this method never throws: on an
        /// exception the cast is ended and released with a UseDone.
        /// </summary>
        public void CheckCastTurnTimeout()
        {
            try
            {
                var now = DateTime.UtcNow;

                var physicsObj = PhysicsObj;
                var moveToManager = physicsObj?.MovementManager?.MoveToManager;
                var minterp = physicsObj?.MovementManager?.MotionInterpreter;

                var turnBlockedOnAnimation = physicsObj != null && physicsObj.IsAnimating && MotionStallWatchdog.IsTurnBlockedOnAnimation(moveToManager);

                // staleness exactly as the motion-stall watchdog judges it; only read while the turn is blocked
                var queueStaleSeconds = 0.0;
                var staleThresholdSeconds = MotionStallWatchdog.DefaultThresholdSeconds;
                if (turnBlockedOnAnimation && minterp?.PendingMotions != null)
                {
                    queueStaleSeconds = MotionStallWatchdog.StaleSeconds(minterp.PendingMotions.Count, ACE.Server.Physics.Common.PhysicsTimer.CurrentTime, minterp.PendingMotionsNonEmptySince);
                    staleThresholdSeconds = MotionStallWatchdog.ThresholdSeconds();
                }

                var timeoutSeconds = CastTurnTimeout.TimeoutSeconds();
                var maxPauseSeconds = CastTurnTimeout.MaxPauseSeconds(timeoutSeconds, staleThresholdSeconds);

                var held = CastTurnTimeout.IsHeldByHealthyAnimation(turnBlockedOnAnimation, queueStaleSeconds, staleThresholdSeconds);
                MagicState.TickTurnWait(now, held, maxPauseSeconds);

                var pauseExhausted = MagicState.TurnWaitPausedSeconds >= maxPauseSeconds;

                var decision = CastTurnTimeout.Decide(FastTick, MagicState.IsCasting, MagicState.TurnWaitStart, now, timeoutSeconds,
                    MagicState.CastMotionDone, turnBlockedOnAnimation, queueStaleSeconds, staleThresholdSeconds, MotionStallWatchdog.Enabled(),
                    pauseExhausted);

                if (decision.Outcome == CastTurnTimeout.Outcome.Wait)
                    return;

                if (castTurnTimeoutLogGate.TryPass(now, out var suppressed))
                {
                    var interpretedTurn = minterp?.InterpretedState?.TurnCommand ?? 0;

                    log.Warn($"[CAST_TURN_TIMEOUT] {Name} (0x{Guid.Full:X8}) cast waited {(now - MagicState.TurnWaitStart).TotalSeconds:0.0}s on its turn (limit {timeoutSeconds:0.0}s), outcome={decision.Outcome} clearQueue={decision.ClearQueue}: " +
                        $"phase={(MagicState.CastMotionDone ? "post-gesture" : "pre-windup")} pendingTurnRelease={MagicState.PendingTurnRelease} isPlayerMovingTo2={IsPlayerMovingTo2} " +
                        $"moveToType={moveToManager?.MovementType} isAnimating={physicsObj?.IsAnimating} turnBlockedOnAnimation={turnBlockedOnAnimation} queueStale={queueStaleSeconds:0.0}s " +
                        $"interpretedTurn={(ACE.Entity.Enum.MotionCommand)interpretedTurn} turnTarget={TurnTarget?.Guid.Full:X8}" +
                        (suppressed > 0 ? $" suppressedSinceLast={suppressed}" : ""));
                }

                // a dead queue is cleared deterministically here, not left to CheckMotionStall's gates. On Fail the twin
                // queue is drained too: FailCast below clears IsCasting before the one-tick DoCastSpell chain that a
                // drained cast gesture schedules (HandleMotionDone_Magic), and that chain re-checks IsCasting and CastNum. Release
                // keeps the MotionInterp-only clear, because its own deferred DoCastSpell is what resolves the cast.
                if (decision.ClearQueue)
                    ClearMotionStall("cast_timeout", allowTwinDrainWhileCasting: decision.Outcome == CastTurnTimeout.Outcome.Fail);

                if (decision.Outcome == CastTurnTimeout.Outcome.Fail)
                {
                    FailCast();

                    // drop the leftover turn-to. IsCasting is already false, so its OnMoveComplete_Magic returns at once.
                    if (IsPlayerMovingTo2)
                        StopExistingMoveToChains2();

                    return;
                }

                // Outcome.Release: drop the leftover turn-to first. TurnStarted false makes its OnMoveComplete_Magic
                // return at once, so the cancel cannot schedule a second release.
                MagicState.TurnStarted = false;
                MagicState.PendingTurnRelease = false;

                if (IsPlayerMovingTo2)
                    StopExistingMoveToChains2();

                // Resolve the spell one tick later in an action chain, like every other release path, not here inside
                // UpdateObjectPhysics (InUpdate == true, see Player_Tick). EndTurnWait stops this check firing again in
                // the meantime; CastNum binds the release to this cast.
                var castNum = MagicState.CastNum;
                MagicState.EndTurnWait();

                var releaseChain = new ActionChain();
                releaseChain.AddDelayForOneTick();
                releaseChain.AddAction(this, () =>
                {
                    if (!MagicState.IsCasting || MagicState.CastNum != castNum) return;

                    // PK move-distance check still applies (FailCast inside on failure)
                    if (!VerifyCastRadius())
                        return;

                    DoCastSpell(MagicState, false);

                    // every DoCastSpell path ends the cast (DoCastSpell_Inner -> FinishCast, or FinishCast on a lost
                    // target or range). The one that does not is a null CastSpellParams, which has already sent its
                    // UseDone; close that one here, after the release ran, never before.
                    if (MagicState.IsCasting && MagicState.CastNum == castNum)
                        MagicState.OnCastDone();
                });
                releaseChain.EnqueueChain();
            }
            catch (Exception ex)
            {
                // Known residual, not recovered here: this catch covers the check and the FailCast path only. The
                // deferred release runs in its own action chain, and an exception thrown inside FinishCast after it set
                // IsBusy = true (before its recoil chain clears it) would leave the player busy; that path is not
                // reached from this catch.
                if (castTurnTimeoutErrorGate.TryPass(DateTime.UtcNow, out var suppressed))
                    log.Error($"[CAST_TURN_TIMEOUT] {Name} (0x{Guid.Full:X8}) check failed, ending the cast (suppressedSinceLast={suppressed})", ex);

                try
                {
                    if (MagicState.IsCasting)
                    {
                        MagicState.OnCastDone();
                        SendUseDoneEvent();
                    }
                    else
                        MagicState.EndTurnWait();
                }
                catch (Exception)
                {
                    // never let the physics tick throw from here
                }
            }
        }

        private readonly MotionStallWatchdog.LogGate castTurnTimeoutErrorGate = new MotionStallWatchdog.LogGate();

        public void HandleCastQueue()
        {
            MagicState.CanQueue = false;

            if (MagicState.CastQueue != null)
            {
                if (MagicState.CastQueue.Type == CastQueueType.Targeted)
                    HandleActionCastTargetedSpell(MagicState.CastQueue.TargetGuid, MagicState.CastQueue.SpellId, MagicState.CastQueue.CasterItem);
                else
                    HandleActionMagicCastUnTargetedSpell(MagicState.CastQueue.SpellId, MagicState.CastQueue.CasterItem);
            }
        }

        public static bool VerifyNonComponentTargetType(Spell spell, WorldObject target)
        {
            // untargeted spell projectiles
            if (target == null)
                return spell.NonComponentTargetType == ItemType.None;

            switch (spell.NonComponentTargetType)
            {
                case ItemType.Creature:
                    return target is Creature;

                // banes / lures
                case ItemType.Vestements:
                    //return target is Clothing || target.IsShield;
                    return target is Creature || target is Clothing || target.IsShield;

                case ItemType.Weapon:
                    //return target is MeleeWeapon || target is MissileLauncher;
                    return target is Creature || target is MeleeWeapon || target is MissileLauncher;

                case ItemType.Caster:
                    //return target is Caster;
                    return target is Creature || target is Caster;

                case ItemType.WeaponOrCaster:
                    //return target is MeleeWeapon || target is MissileLauncher || target is Caster;
                    return target is Creature || target is MeleeWeapon || target is MissileLauncher || target is Caster;

                case ItemType.Portal:

                    if (spell.MetaSpellType == SpellType.PortalRecall || spell.MetaSpellType == SpellType.PortalSummon)
                        return target is Creature;
                    else
                        return target is Portal;

                case ItemType.LockableMagicTarget:
                    return target is Door || target is Chest;

                // Essence Lull?
                case ItemType.Item:
                    return !(target is Creature);

                case ItemType.LifeStone:
                    return target is Lifestone;
            }

            log.Error($"VerifyNonComponentTargetType({spell.Id} - {spell.Name}, {target.Name}) - unexpected NonComponentTargetType {spell.NonComponentTargetType}");
            return false;
        }

        /// <summary>
        /// Sends a chat message with respect to SquelchManager
        /// </summary>
        public void SendChatMessage(WorldObject source, string msg, ChatMessageType msgType)
        {
            if (!SquelchManager.Squelches.Contains(source, msgType))
                Session.Network.EnqueueSend(new GameMessageSystemChat(msg, msgType));
        }
    }
}
