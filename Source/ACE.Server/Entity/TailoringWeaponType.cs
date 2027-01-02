using System;
using System.Collections.Generic;

using ACE.Database;
using ACE.Entity.Enum;
using ACE.Entity.Models;
using ACE.Server.WorldObjects;

namespace ACE.Server.Entity
{
    /// <summary>
    /// The weapon type tailoring compares on a melee weapon. Many quest weapons ('difficult to master', all Atlan weapons) have
    /// no PropertyInt.WeaponType, so theirs is worked out from the weapon itself. The result is used by tailoring only and is
    /// never written to the weapon: WeaponType is also read by other systems (PvP tuning, market), which must not change.
    /// </summary>
    public static class TailoringWeaponType
    {
        /// <summary>
        /// Words that name a weapon type. A word is listed only if nearly every typed melee weapon with it in the world
        /// database has that type. Ambiguous words (fang, baton, cane) are left out on purpose.
        /// </summary>
        private static readonly Dictionary<string, WeaponType> NameWords = new Dictionary<string, WeaponType>(StringComparer.OrdinalIgnoreCase);

        static TailoringWeaponType()
        {
            Add(WeaponType.Sword, "sword blade tachi rapier sabra simi yaoji ken shamshir flamberge kaskara scimitar takuba epee schlager katana longsword");
            Add(WeaponType.Axe, "axe silifi hammer ono tungi hatchet cleaver");
            Add(WeaponType.Mace, "mace club dabus jitte scepter kasrullah tofun");
            Add(WeaponType.Spear, "spear trident partizan budiaq yari lance pike");
            Add(WeaponType.Dagger, "dagger dirk knife khanjar jambiya poniard stiletto lancet");
            Add(WeaponType.Staff, "staff jo bastone nabut stick stave quarterstaff");
        }

        private static void Add(WeaponType type, string words)
        {
            foreach (var word in words.Split(' '))
                NameWords.Add(word, type);
        }

        /// <summary>
        /// The name the weapon was made with. Its current name can come from a look tailored onto it. Test seam: production
        /// reads the world database.
        /// </summary>
        internal static Func<WorldObject, string> OriginalName = weapon =>
            DatabaseManager.World.GetCachedWeenie(weapon.WeenieClassId)?.GetName() ?? weapon.Name;

        /// <summary>The weapon's own type, or the inferred one when it has none. Undef when it cannot be worked out.</summary>
        public static WeaponType Resolve(WorldObject weapon)
        {
            if (weapon.W_WeaponType != WeaponType.Undef)
                return weapon.W_WeaponType;

            return Infer(weapon.WeaponSkill, weapon.DefaultCombatStyle, OriginalName(weapon));
        }

        /// <summary>
        /// Pure: two-handed by skill, unarmed by combat style, then the last type word in the name ("Atlan Axe"), then the
        /// retired weapon skills, which each name one type.
        /// </summary>
        public static WeaponType Infer(Skill skill, CombatStyle? style, string name)
        {
            if (skill == Skill.TwoHandedCombat)
                return WeaponType.TwoHanded;

            if (style == CombatStyle.Unarmed)
                return WeaponType.Unarmed;

            var fromName = FromName(name);

            if (fromName != WeaponType.Undef)
                return fromName;

            switch (skill)
            {
                case Skill.Axe: return WeaponType.Axe;
                case Skill.Dagger: return WeaponType.Dagger;
                case Skill.Mace: return WeaponType.Mace;
                case Skill.Spear: return WeaponType.Spear;
                case Skill.Staff: return WeaponType.Staff;
                case Skill.Sword: return WeaponType.Sword;
                case Skill.UnarmedCombat: return WeaponType.Unarmed;
                default: return WeaponType.Undef;
            }
        }

        private static WeaponType FromName(string name)
        {
            if (string.IsNullOrEmpty(name))
                return WeaponType.Undef;

            var words = name.Split(new[] { ' ', '-', '\'', '(', ')', ',' }, StringSplitOptions.RemoveEmptyEntries);

            for (var i = words.Length - 1; i >= 0; i--)
            {
                if (NameWords.TryGetValue(words[i], out var type))
                    return type;
            }

            return WeaponType.Undef;
        }
    }
}
