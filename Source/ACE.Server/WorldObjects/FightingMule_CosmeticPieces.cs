using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;

namespace ACE.Server.WorldObjects
{
    /// <summary>
    /// The armor and clothing a fighting mule wears from its donor, for the LOOK only (owner ruling 2026-12-20: "keep worn armor as cosmetic; if
    /// everything is already balanced, functionally 0 AL is fine as long as it retains the look"). Which rows reach the mule is
    /// <see cref="ACE.Server.Entity.AccountVault.MuleCosmeticPieces"/>; this file makes each piece inert.
    ///
    /// HOW. The pieces are NOT part of the weenie's create list. The Creature constructor wears every create-list Wield item itself (it
    /// casts a worn piece's spells that instant and broadcasts its look, which needs the client dats), so the pieces ride beside the weenie
    /// (<see cref="SummonPlan.WornRows"/>) and <see cref="WearCosmeticPieces"/> builds each one fresh in the spawn stamp, makes it inert,
    /// and wears it with TryEquipObject: no spell is activated, no pack is touched, nothing is broadcast (the same route Hunter's Echo
    /// takes for its look-only gear). The piece is the mule's own object, built from the cached weenie of its wcid, whose properties are
    /// copies made when the object was built (ACE.Entity/Adapter/WeenieConverter.cs): the cached weenie is never written.
    ///
    /// WHAT IS INERT. A piece keeps its model, ClothingBase, palette, shade, name and slots (the look, and what the creature needs to wear it)
    /// and loses everything a fight, a buff, a drop or an appraisal could read:
    ///   - armor: ArmorLevel is 0 and every ArmorModVs* is gone. The engine sums a creature's worn armor per body part in
    ///     Creature_BodyPart.GetEffectiveArmorVsType (base armor + every worn layer's (ArmorLevel + impen) x (resistance + bane)); a layer of
    ///     level 0 with nothing enchanted on it adds 0 to every body part and every damage type. Only the mule's own armor (BaseArmor, ApplyLevel)
    ///     is left;
    ///   - spells, procs, imbues, ratings, set bonuses, tinkering and weapon mods: the shared item strip (DungeonCreatureNormalizer.StripItemCombatTraits)
    ///     and the weapon neutralizer's property lists, so nothing is cast on the mule, cached as a gear rating or read as an item aura;
    ///   - resist-magic immunity: ResistMagic is removed, so the piece reads as enchantable and the appraisal does not mark the part with an
    ///     asterisk that a bare mule never had;
    ///   - value and burden: Value 0 and EncumbranceVal 0, so the mule's own Value and EncumbranceVal are what they were;
    ///   - emotes: the piece's emote table (a Wield or UnWield set runs on its wearer when the piece is worn);
    ///   - leaving the mule: Bonded Destroy, Attuned, not sellable, and no DestinationType, so the death path (Creature_Death.GenerateTreasure,
    ///     which only moves a wielded item that carries a Treasure or Wield destination and is not Bonded Destroy) never selects it. The mule has
    ///     no corpse either (NoCorpse), and WorldObject.Destroy destroys everything a creature wears when it ends.
    /// </summary>
    public sealed partial class FightingMule
    {
        /// <summary>
        /// Builds, neutralizes and wears each of <paramref name="rows"/> (the donor's worn pieces, <see cref="MuleCosmeticPieces.WornRows"/>), in the
        /// donor's own order. A piece whose body slot (by coverage) is already worn is destroyed instead, so the first piece listed for a slot is
        /// the one shown. Returns how many are worn. Null or empty rows wear nothing. Run once, at spawn, before the level stamp.
        /// </summary>
        internal int WearCosmeticPieces(IReadOnlyList<PropertiesCreateList> rows)
        {
            if (rows == null || rows.Count == 0)
                return 0;

            var worn = 0;

            foreach (var row in rows)
            {
                if (row == null)
                    continue;

                var piece = ACE.Server.Factories.WorldObjectFactory.CreateNewWorldObject(row);

                if (piece == null)
                    continue;

                var slots = (EquipMask)(piece.GetProperty(PropertyInt.ValidLocations) ?? 0);

                // before it is worn: the creature adds the piece's value and burden to its own the moment it wears it
                NeutralizeCosmeticPiece(piece);

                if (!(piece is Clothing) || slots == 0 || !TryEquipObject(piece, slots))
                {
                    piece.Destroy();
                    continue;
                }

                worn++;
            }

            return worn;
        }

        /// <summary>
        /// Takes every property of <paramref name="piece"/> that is POWER rather than LOOK off it, and makes it unable to leave the mule. Returns what
        /// it changed, by name. Run on a piece that is not yet wielded; see the class comment for the list.
        /// </summary>
        internal static List<string> NeutralizeCosmeticPiece(WorldObject piece)
        {
            var changes = new List<string>();

            if (piece == null)
                return changes;

            foreach (var spellId in piece.Biota.GetKnownSpellsIds(piece.BiotaDatabaseLock))
            {
                piece.Biota.TryRemoveKnownSpell(spellId, piece.BiotaDatabaseLock);
                changes.Add($"Spell:{spellId}");
            }

            changes.AddRange(ACE.Server.ThreadDungeons.DungeonCreatureNormalizer.StripItemCombatTraits(piece));

            foreach (var property in CosmeticStrippedFloats.Value)
            {
                if (piece.GetProperty(property).HasValue)
                {
                    piece.RemoveProperty(property);
                    changes.Add(property.ToString());
                }
            }

            foreach (var property in StrippedInts.Value.Concat(CosmeticStrippedInts))
            {
                if (piece.GetProperty(property).HasValue)
                {
                    piece.RemoveProperty(property);
                    changes.Add(property.ToString());
                }
            }

            foreach (var property in CosmeticStrippedBools)
            {
                if (piece.GetProperty(property).HasValue)
                {
                    piece.RemoveProperty(property);
                    changes.Add(property.ToString());
                }
            }

            // a piece's Wield (and UnWield) emote set runs on its wearer the moment TryEquipObject calls OnWield (EmoteManager.OnWield), so the whole
            // table goes. The reference is replaced, never cleared: the biota may share its collection with the cached weenie
            // (the write lock every biota-collection writer takes, and the one the spell strip above reads under: the piece is private to this
            // thread and not in the world yet, so nothing contends, but a Monitor on the lock object would not be that lock)
            piece.BiotaDatabaseLock.EnterWriteLock();
            try
            {
                if (piece.Biota.PropertiesEmote != null && piece.Biota.PropertiesEmote.Count > 0)
                {
                    piece.Biota.PropertiesEmote = null;
                    changes.Add("Emote");
                }
            }
            finally
            {
                piece.BiotaDatabaseLock.ExitWriteLock();
            }

            // zero, not removed: the piece stays "armor" to a reader that only asks for the level
            if ((piece.GetProperty(PropertyInt.ArmorLevel) ?? 0) != 0)
            {
                piece.SetProperty(PropertyInt.ArmorLevel, 0);
                changes.Add(PropertyInt.ArmorLevel.ToString());
            }

            piece.SetProperty(PropertyInt.Value, 0);
            piece.SetProperty(PropertyInt.EncumbranceVal, 0);
            piece.SetProperty(PropertyInt.Bonded, (int)BondedStatus.Destroy);
            piece.SetProperty(PropertyInt.Attuned, (int)AttunedStatus.Attuned);
            piece.SetProperty(PropertyBool.IsSellable, false);
            piece.DestinationType = DestinationType.Undef;

            return changes;
        }

        /// <summary>The resistance mods (a piece's own resistance is read as (ArmorLevel + impen) x (resistance + bane), so the resistance goes with the level), the mana drain and the nether row.</summary>
        private static readonly Lazy<PropertyFloat[]> CosmeticStrippedFloats = new Lazy<PropertyFloat[]>(() =>
            Enum.GetValues(typeof(PropertyFloat)).Cast<PropertyFloat>()
                .Where(p => p.ToString().StartsWith("ArmorModVs", StringComparison.Ordinal) || p == PropertyFloat.ManaRate)
                .Distinct().ToArray());

        /// <summary>The item-magic and set-bonus rows an armor piece carries beyond what the weapon strip lists.</summary>
        private static readonly PropertyInt[] CosmeticStrippedInts =
        {
            PropertyInt.ItemSpellcraft, PropertyInt.ItemCurMana, PropertyInt.ItemMaxMana, PropertyInt.ItemDifficulty,
            PropertyInt.EquipmentSetId, PropertyInt.EquipmentSetExtra, PropertyInt.ItemMaxLevel, PropertyInt.ItemXpStyle,
        };

        private static readonly PropertyBool[] CosmeticStrippedBools =
        {
            PropertyBool.EquipmentSetTriggerPiece, PropertyBool.EquipmentSetAddLevel,
        };

        /// <summary>The pieces this mule is wearing for the look (every equipped Clothing), for tests and offline tools.</summary>
        internal List<WorldObject> WornPieces => EquippedObjects.Values.Where(i => i is Clothing).ToList();
    }
}
