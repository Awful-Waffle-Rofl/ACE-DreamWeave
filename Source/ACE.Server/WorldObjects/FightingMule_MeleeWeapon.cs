using System;
using System.Threading;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

using ACE.Database;
using ACE.DatLoader;
using ACE.DatLoader.FileTypes;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity.AccountVault;
using ACE.Server.ThreadDungeons;

namespace ACE.Server.WorldObjects
{
    /// <summary>
    /// A melee mule's weapon and its per-hit damage (Fighting Mules, Docs/MuleVendor/2026-12-17-fighting-mules-design.md).
    ///
    /// THE WEAPON. A melee form whose donor wields a melee weapon wields a FRESH instance of it (FightingMuleWeenie.Shape names it as a Wield
    /// row; the Creature constructor builds the object from the cached weenie, so it is this mule's own and the cached weenie is never
    /// written). What the player is meant to see and feel from it is its LOOK and its DAMAGE TYPE, and nothing else: the weapon's power is
    /// taken off by <see cref="NeutralizeWeapon"/> once, at spawn, and its damage is restamped by <see cref="StampMeleeWeapon"/> on every
    /// level so the max hit equals what an unarmed mule of the same level and form would land.
    ///
    /// THE DAMAGE. The level curve's DamageVal is a per-HIT figure and says nothing of how often a form swings, so a melee mule's hit is
    /// scaled by its attack cycle against the cycle of the creatures the curve came from (<see cref="MuleAttackCycle"/>). Body parts and
    /// the weapon take the same figure, so armed and unarmed forms agree.
    /// </summary>
    public sealed partial class FightingMule
    {
        // ---- the speed factor ----------------------------------------------------------------------------------------------

        /// <summary>
        /// The mean attack cycle in seconds of a mule fighting at <paramref name="quickness"/> (its base attribute, never an enchanted
        /// one), or null when it cannot be computed (the caller uses a factor of 1.0 and logs once). Live: read from the dats. Tests
        /// replace it.
        /// </summary>
        internal static Func<FightingMule, uint, double?> AttackCycleOf = (mule, quickness) => mule.LiveAttackCycle(quickness);

        /// <summary>Takes back a spell the weapon had already cast on the mule or itself (production: <see cref="Creature.RemoveItemSpell"/>, which reads the spell dat).</summary>
        internal static Action<FightingMule, WorldObject, uint> RemoveWeaponSpell = (mule, weapon, spellId) => mule.RemoveItemSpell(weapon, spellId, silent: true);

        internal static void ResetMeleeSeams()
        {
            RemoveWeaponSpell = (mule, weapon, spellId) => mule.RemoveItemSpell(weapon, spellId, silent: true);
            AttackCycleOf = (mule, quickness) => mule.LiveAttackCycle(quickness);
        }

        private static readonly ConcurrentDictionary<uint, byte> loggedNoCycle = new ConcurrentDictionary<uint, byte>();

        private static readonly ConcurrentDictionary<(uint Motion, uint Combat, MotionStance Stance, uint Weapon, uint Quickness, double Powerup), double?> cycleCache =
            new ConcurrentDictionary<(uint, uint, MotionStance, uint, uint, double), double?>();

        /// <summary>
        /// The per-hit damage of this melee mule at <paramref name="row"/>: the curve's DamageVal times the form's attack-cycle factor
        /// (<see cref="MuleAttackCycle.Factor(double, int)"/>), never below 1. Recomputed on every ApplyLevel, because the level sets the
        /// quickness the swing speed comes from. A form whose cycle cannot be computed gets the curve's figure and one log line.
        /// </summary>
        internal int MeleeHitDamage(MuleCurveRow row)
        {
            if (row.DamageVal <= 0)
                return row.DamageVal;

            var cycle = AttackCycleOf(this, (uint)Math.Max(0, row.Quickness));

            if (cycle == null)
            {
                // an improvised strike has no combat table by design: its hits use the curve's figure without a log line
                if (!HasImprovisedAttack && loggedNoCycle.TryAdd(LookWcid, 0))
                    log.Warn($"[MULE COMBAT] form {LookWcid} has no computable melee attack cycle (missing combat table, motion table or maneuvers); its hits use the curve's damage unscaled");

                return row.DamageVal;
            }

            return Math.Max(1, (int)Math.Round(row.DamageVal * MuleAttackCycle.Factor(cycle.Value, row.Level), MidpointRounding.AwayFromZero));
        }

        private double? LiveAttackCycle(uint quickness)
        {
            var motionId = MotionTableId;
            var combatId = CombatTableDID ?? 0;

            // an improvised swing has no combat table to walk: its cycle is the plan's own length, so a fast twitch does not out-damage the curve per second
            if (improvisedPlan != null)
                return MuleImprovisedAttack.CycleFor(improvisedPlan, BaseAnimSpeed(quickness, defaultSpeed), PowerupTime ?? MuleAttackCycle.DefaultPowerupTime);

            if (motionId == 0 || combatId == 0)
                return null;

            var stance = GetCombatStance();
            var weapon = GetEquippedMeleeWeapon(true);
            var powerup = PowerupTime ?? MuleAttackCycle.DefaultPowerupTime;

            return cycleCache.GetOrAdd((motionId, combatId, stance, weapon?.WeenieClassId ?? 0, quickness, powerup), _ =>
            {
                var motion = DatManager.PortalDat.ReadFromDat<MotionTable>(motionId);
                var cmt = DatManager.PortalDat.ReadFromDat<CombatManeuverTable>(combatId);
                var animSpeed = BaseAnimSpeed(quickness, defaultSpeed);

                return MuleAttackCycle.MeanCycle(cmt, motion, stance, weapon == null ? null : (Func<AttackType>)(() => weapon.GetAttackType(stance, 0.5f, false)), animSpeed, powerup,
                    strikes: command => ACE.Server.Physics.Animation.MotionTable.GetAttackFrames(motionId, stance, command).Count);
            });
        }

        /// <summary>
        /// Puts the buffs the previous mule's weapon carried (<see cref="MuleBuffStore"/>) onto this mule's weapon, each with its remaining
        /// duration, through the weapon's own enchantment manager. Returns how many came back (0 when unarmed or nothing was saved).
        /// </summary>
        internal int RestoreSavedWeaponBuffs()
        {
            var rows = pendingWeaponBuffs;
            pendingWeaponBuffs = null;

            if (rows == null || rows.Count == 0)
                return 0;

            var weapon = Volatile.Read(ref muleWeapon);

            return weapon == null ? 0 : weapon.EnchantmentManager.AddRestoredEnchantments(rows);
        }

        // ---- the weapon --------------------------------------------------------------------------------------------------------

        /// <summary>
        /// Takes the donor weapon's power off, once, at spawn (see the class comment); a no-op for any other archetype or an unarmed form.
        /// Also destroys anything the constructor left in a PACK instead of a hand (a weapon that did not equip), because a mule holds no
        /// pack and nothing it carried may reach a corpse or the ground.
        /// </summary>
        internal void NeutralizeDonorWeapon()
        {
            if (Archetype?.FightsMelee() != true)
                return;

            foreach (var stray in Inventory.Values.ToList())
            {
                if (TryRemoveFromInventory(stray.Guid))
                    stray.Destroy();
            }

            var weapon = GetEquippedMeleeWeapon(true);

            if (weapon == null)
                return;

            var had = weapon.Value ?? 0;

            NeutralizeWeapon(weapon, this, spellId => RemoveWeaponSpell(this, weapon, (uint)spellId));

            // the creature's own Value was raised by what the weapon was worth when it was wielded (Creature.TryEquipObject)
            if (had > 0)
                Value = Math.Max(0, (Value ?? 0) - had);
        }

        /// <summary>
        /// Removes every property of <paramref name="weapon"/> that is POWER rather than LOOK or DAMAGE TYPE, and makes it unable to leave the
        /// mule. Returns what it changed, by name. The damage type (W_DamageType, so a multi-type weapon keeps every type), the model, the
        /// animation stance, the attack type and the scale are all left alone; Damage is restamped on every level
        /// (<see cref="StampMeleeWeapon"/>).
        ///
        /// Taken off:
        ///   - spells and procs: the whole spellbook (a wield-activated buff would give the mule power; <paramref name="removeAppliedSpell"/>
        ///     takes back one already cast), ProcSpell and its rate;
        ///   - imbues: every ImbuedEffect slot, the stacking bits and the defence-imbue caches;
        ///   - hit bonuses: WeaponOffense (Heart Seeker style innate attack mod) and the three weapon defence mods, so the weapon adds nothing a
        ///     bare-handed mule lacks and the Heart Seeker or Defender aura the mule itself wears still adds to the neutral 1.0;
        ///   - damage shaping: DamageMod (the multiplier on Damage; the stamp divides by whatever is left), elemental mod and bonus, slayer type
        ///     and bonus, resistance-cleave type and modifier, Cleaving, IgnoreArmor, IgnoreShield, absorb, hollow;
        ///   - crits: CriticalFrequency, CriticalMultiplier, the Execution record, every crit imbue (the shared item strip,
        ///     DungeonCreatureNormalizer.StripItemCombatTraits, covers the bypass flags, crit amplifiers, slayer, cleave, gear ratings and proc);
        ///   - ratings: every damage, crit and gear rating on the weapon (they are summed into the WIELDER's ratings through its equip-time
        ///     cache, which is taken out and put back around the strip), and the tinkering records WeaponMod* and GearMod*;
        ///   - the skill: WeaponSkill becomes LightWeapons, the one attack skill every melee mule authors. Skills differ by attribute formula
        ///     (Finesse reads Quickness and Coordination, the rest Strength and Coordination) and a Finesse weapon would also draw its damage
        ///     bonus from Coordination (Creature.GetAttributeMod), so reading LightWeapons here is what makes an armed mule's attack skill and
        ///     attribute damage term EQUAL to an unarmed one's; ResolveNonPlayerWeaponSkill would otherwise fall back to it only by accident;
        ///   - resist-magic immunity: ResistMagic, so the mule's own item auras still read through the weapon (WorldObject.IsEnchantable).
        ///
        /// Made unable to leave: Value 0, Bonded Destroy, Attuned, not sellable, and no DestinationType, so the corpse's wielded-treasure
        /// filter never selects it (Creature_Death.GenerateTreasure). The mule has no corpse anyway (NoCorpse) and destroys what it wields
        /// when it ends.
        /// </summary>
        internal static List<string> NeutralizeWeapon(WorldObject weapon, Creature wielder, Action<int> removeAppliedSpell)
        {
            var changes = new List<string>();

            if (weapon == null)
                return changes;

            // an EQUIPPED item's gear ratings already sit in the wielder's equip-time rating cache: out before the strip, back in after
            var equipped = wielder != null && wielder.EquippedObjects.ContainsKey(weapon.Guid);

            if (equipped)
                wielder.RemoveItemFromEquippedItemsRatingCache(weapon);

            foreach (var spellId in weapon.Biota.GetKnownSpellsIds(weapon.BiotaDatabaseLock))
            {
                removeAppliedSpell?.Invoke(spellId);
                weapon.Biota.TryRemoveKnownSpell(spellId, weapon.BiotaDatabaseLock);
                changes.Add($"Spell:{spellId}");
            }

            changes.AddRange(DungeonCreatureNormalizer.StripItemCombatTraits(weapon));

            foreach (var property in StrippedFloats.Value)
            {
                if (weapon.GetProperty(property).HasValue)
                {
                    weapon.RemoveProperty(property);
                    changes.Add(property.ToString());
                }
            }

            foreach (var property in StrippedInts.Value)
            {
                if (weapon.GetProperty(property).HasValue)
                {
                    weapon.RemoveProperty(property);
                    changes.Add(property.ToString());
                }
            }

            weapon.WeaponSkill = Skill.LightWeapons;

            weapon.SetProperty(PropertyInt.Value, 0);
            weapon.SetProperty(PropertyInt.Bonded, (int)BondedStatus.Destroy);
            weapon.SetProperty(PropertyInt.Attuned, (int)AttunedStatus.Attuned);
            weapon.SetProperty(PropertyBool.IsSellable, false);
            weapon.DestinationType = DestinationType.Undef;

            if (equipped)
                wielder.AddItemToEquippedItemsRatingCache(weapon);

            return changes;
        }

        private static readonly Lazy<PropertyFloat[]> StrippedFloats = new Lazy<PropertyFloat[]>(() =>
            new[]
            {
                PropertyFloat.WeaponOffense, PropertyFloat.WeaponDefense, PropertyFloat.WeaponMissileDefense, PropertyFloat.WeaponMagicDefense,
                PropertyFloat.DamageMod, PropertyFloat.CriticalFrequency, PropertyFloat.CriticalMultiplier, PropertyFloat.ManaConversionMod,
                PropertyFloat.ElementalDamageMod, PropertyFloat.SlayerDamageBonus, PropertyFloat.ResistanceModifier, PropertyFloat.ProcSpellRate,
                PropertyFloat.IgnoreArmor, PropertyFloat.IgnoreShield, PropertyFloat.AbsorbMagicDamage, PropertyFloat.HollowIntensity,
            }
            .Concat(Enum.GetValues(typeof(PropertyFloat)).Cast<PropertyFloat>().Where(p => p.ToString().StartsWith("WeaponMod", StringComparison.Ordinal) || p.ToString().StartsWith("GearMod", StringComparison.Ordinal)))
            .Distinct().ToArray());

        private static readonly Lazy<PropertyInt[]> StrippedInts = new Lazy<PropertyInt[]>(() =>
            new[]
            {
                PropertyInt.ImbuedEffect, PropertyInt.ImbuedEffect2, PropertyInt.ImbuedEffect3, PropertyInt.ImbuedEffect4, PropertyInt.ImbuedEffect5,
                PropertyInt.ImbueStackingBits, PropertyInt.MeleeDefenseImbuedEffectTypeCache, PropertyInt.MissileDefenseImbuedEffectTypeCache,
                PropertyInt.MagicDefenseImbuedEffectTypeCache, PropertyInt.Cleaving, PropertyInt.ElementalDamageBonus, PropertyInt.ResistMagic,
                PropertyInt.SlayerCreatureType, PropertyInt.ResistanceModifierType, PropertyInt.Overpower,
                PropertyInt.DamageRating, PropertyInt.DamageResistRating, PropertyInt.CritRating, PropertyInt.CritDamageRating,
                PropertyInt.CritResistRating, PropertyInt.CritDamageResistRating, PropertyInt.PKDamageRating, PropertyInt.PKDamageResistRating,
                PropertyInt.GearPKDamageRating,
            }
            .Concat(Enum.GetValues(typeof(PropertyInt)).Cast<PropertyInt>().Where(p => p.ToString().StartsWith("Gear", StringComparison.Ordinal) && p != PropertyInt.GearModCapacity))
            .Distinct().ToArray());

        /// <summary>
        /// Lands this mule's wielded donor weapon on <paramref name="damageVal"/> and the curve's variance, on every ApplyLevel. A no-op for
        /// a mule with no melee weapon (an unarmed form, or any other archetype).
        /// </summary>
        private void StampMeleeWeapon(MuleCurveRow row, int damageVal)
        {
            if (Archetype?.FightsMelee() != true)
                return;

            StampWeaponDamage(GetEquippedMeleeWeapon(true), damageVal, row.DamageVariance);
        }

        /// <summary>
        /// Sets the weapon's Damage so its max hit is <paramref name="target"/>, and its DamageVariance. A non-player melee hit is
        /// (Damage + enchantment bonus) x DamageMod (BaseDamageMod.MaxDamage, Monster_Melee.GetBaseDamage), linear in Damage, so Damage is the
        /// target over the weapon's DamageMod: the same arithmetic boss normalization uses (DungeonCombatNormalizer.WeaponDamageTarget). After
        /// <see cref="NeutralizeWeapon"/> the mod is the default 1.0, so Damage is the target itself.
        /// </summary>
        internal static void StampWeaponDamage(WorldObject weapon, int target, float variance)
        {
            if (weapon == null || target <= 0)
                return;

            var mod = weapon.GetProperty(PropertyFloat.DamageMod) ?? 1.0;

            // the placeholder 1 only says "this item has a Damage to set": WeaponDamageTarget leaves a Damage of 0 alone
            weapon.SetProperty(PropertyInt.Damage, DungeonCombatNormalizer.WeaponDamageTarget(1, mod, (uint)target, 1.0));
            weapon.SetProperty(PropertyFloat.DamageVariance, variance);
        }
    }
}
