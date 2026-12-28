using ACE.Entity.Enum;
using ACE.Server.Managers.Market;

namespace ACE.Server.QuestStatus
{
    /// <summary>Pure item -> <see cref="QuestRewardCategory"/> mask. No database, no player; the first matching rule per item wins.</summary>
    public static class QuestRewardClassifier
    {
        private const EquipMask ChestSlots = EquipMask.ChestArmor | EquipMask.AbdomenArmor;
        private const EquipMask ArmSlots = EquipMask.UpperArmArmor | EquipMask.LowerArmArmor;
        private const EquipMask LegSlots = EquipMask.UpperLegArmor | EquipMask.LowerLegArmor;

        /// <summary>The torso and limb underwear slots: an item that fills only these (and no armor or extremity slot) is plain clothing.</summary>
        private const EquipMask UnderwearSlots = EquipMask.ChestWear | EquipMask.AbdomenWear | EquipMask.UpperArmWear | EquipMask.LowerArmWear | EquipMask.UpperLegWear | EquipMask.LowerLegWear;

        /// <summary>True when the item's weapon mask came from its ItemType because MarketWeaponClass resolved no usable token. The one owner of that rule, for the review TSV.</summary>
        public static bool UsedItemTypeFallback(QuestRewardItem item)
            => item != null && !item.IsLootGenerator && ByWeaponToken(item) == null && ByItemType(item) != 0;

        private static uint? ByWeaponToken(QuestRewardItem item)
        {
            var weapon = MarketWeaponClass.Classify(item.WeenieType, item.WeaponSkill, item.AmmoType, item.WeaponType);

            switch (weapon)
            {
                case "heavy": return (uint)QuestRewardCategory.HeavyWeapon;
                case "light": return (uint)QuestRewardCategory.LightWeapon;
                case "finesse": return (uint)QuestRewardCategory.FinesseWeapon;
                case "two_handed": return (uint)QuestRewardCategory.TwoHandedWeapon;

                // A retired melee skill resolves to the wielder's best melee skill at wield time: any of the three.
                case "sword": case "axe": case "mace": case "spear": case "dagger": case "staff": case "unarmed":
                    return (uint)(QuestRewardCategory.HeavyWeapon | QuestRewardCategory.LightWeapon | QuestRewardCategory.FinesseWeapon);

                case "bow": case "crossbow": case "atlatl": case "thrown":
                    return (uint)QuestRewardCategory.MissileWeapon;

                case "caster": return (uint)QuestRewardCategory.Caster;
                case "ammunition": return (uint)QuestRewardCategory.Consumable;
            }

            return null;
        }

        private static uint ByItemType(QuestRewardItem item)
        {
            if ((item.ItemType & ItemType.MeleeWeapon) != 0)
                return (uint)(QuestRewardCategory.HeavyWeapon | QuestRewardCategory.LightWeapon | QuestRewardCategory.FinesseWeapon);

            if ((item.ItemType & ItemType.MissileWeapon) != 0)
                return (uint)QuestRewardCategory.MissileWeapon;

            if ((item.ItemType & ItemType.Caster) != 0)
                return (uint)QuestRewardCategory.Caster;

            return 0;
        }

        public static uint Classify(QuestRewardItem item)
        {
            if (item == null)
                return 0;

            if (item.IsLootGenerator)
                return (uint)QuestRewardCategory.RandomLoot;

            // Weapons first, and before the Shield slot test: retail dual-wield off-hand melee weapons carry the Shield slot (wcid 46373).
            // MarketWeaponClass owns the weapon vocabulary.
            var byWeapon = ByWeaponToken(item);

            if (byWeapon != null)
                return byWeapon.Value;

            // MarketWeaponClass resolves nothing for a weapon with no skill, weapon type or ammo type (the acid / lightning hatchets):
            // its ItemType still says what it is, so fall back to the same buckets as the retired melee skills.
            var byType = ByItemType(item);

            if (byType != 0)
                return byType;

            var loc = item.ValidLocations;

            if ((loc & EquipMask.Shield) != 0)
                return (uint)QuestRewardCategory.Shield;

            var mask = QuestRewardCategory.None;

            // Armor slots, and the three extremity slots clothing shares with armor (hats, gloves, boots set the slot bit too).
            if ((loc & EquipMask.HeadWear) != 0) mask |= QuestRewardCategory.Head;
            if ((loc & ChestSlots) != 0) mask |= QuestRewardCategory.Chest;
            if ((loc & ArmSlots) != 0) mask |= QuestRewardCategory.Arms;
            if ((loc & EquipMask.HandWear) != 0) mask |= QuestRewardCategory.Hands;
            if ((loc & LegSlots) != 0) mask |= QuestRewardCategory.Legs;
            if ((loc & EquipMask.FootWear) != 0) mask |= QuestRewardCategory.Feet;

            if (mask == QuestRewardCategory.None && (loc & UnderwearSlots) != 0)
                mask = QuestRewardCategory.Clothing;

            if (mask != QuestRewardCategory.None)
                return (uint)mask;

            if ((loc & EquipMask.Cloak) != 0) return (uint)QuestRewardCategory.Cloak;
            if ((loc & EquipMask.FingerWear) != 0) return (uint)QuestRewardCategory.Ring;
            if ((loc & EquipMask.WristWear) != 0) return (uint)QuestRewardCategory.Bracelet;
            if ((loc & EquipMask.NeckWear) != 0) return (uint)QuestRewardCategory.Necklace;
            if ((loc & EquipMask.TrinketOne) != 0) return (uint)QuestRewardCategory.Trinket;
            if ((loc & EquipMask.Sigil) != 0) return (uint)QuestRewardCategory.Sigil;

            var type = item.ItemType;

            if ((type & (ItemType.Money | ItemType.PromissoryNote)) != 0)
                return (uint)QuestRewardCategory.Currency;

            if ((type & ItemType.Key) != 0)
                return (uint)QuestRewardCategory.Key;

            if ((type & (ItemType.Food | ItemType.ManaStone | ItemType.SpellComponents)) != 0)
                return (uint)QuestRewardCategory.Consumable;

            return (uint)QuestRewardCategory.OtherItem;
        }
    }
}
