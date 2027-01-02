using System;
using System.Collections.Generic;

using ACE.Database;
using ACE.Entity.Enum;
using ACE.Entity.Models;
using ACE.Server.WorldObjects;

namespace ACE.Server.Entity
{
    /// <summary>
    /// The weapon type tailoring compares on a melee weapon, and the combat style it compares on a missile launcher. Many quest weapons ('difficult to master', all Atlan weapons) have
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

        /// <summary>
        /// Pure: light, heavy and finesse looks stay within their own skill. A weapon with no skill or a retired one (Axe, Mace)
        /// does not say which of the three it is, so it is not held to this; its weapon type still has to match.
        /// </summary>
        public static bool SkillsFit(Skill a, Skill b)
        {
            return !IsOneHandedSkill(a) || !IsOneHandedSkill(b) || a == b;
        }

        private static bool IsOneHandedSkill(Skill skill)
        {
            return skill == Skill.LightWeapons || skill == Skill.HeavyWeapons || skill == Skill.FinesseWeapons;
        }

        /// <summary>
        /// The combat style tailoring compares on a missile launcher, so bows, crossbows and atlatls stay apart. Some launchers
        /// have no DefaultCombatStyle; theirs comes from the weapon type, or else from the ammunition. Never written to the weapon.
        /// </summary>
        public static CombatStyle? ResolveMissileStyle(WorldObject launcher)
        {
            if (launcher.DefaultCombatStyle.HasValue && launcher.DefaultCombatStyle.Value != CombatStyle.Undef)
                return launcher.DefaultCombatStyle;

            switch (launcher.W_WeaponType)
            {
                case WeaponType.Bow: return CombatStyle.Bow;
                case WeaponType.Crossbow: return CombatStyle.Crossbow;
                case WeaponType.Thrown: return CombatStyle.Atlatl;
            }

            var ammo = launcher.AmmoType ?? AmmoType.None;

            if ((ammo & (AmmoType.Arrow | AmmoType.ArrowCrystal | AmmoType.ArrowChorizite)) != 0)
                return CombatStyle.Bow;

            if ((ammo & (AmmoType.Bolt | AmmoType.BoltCrystal | AmmoType.BoltChorizite)) != 0)
                return CombatStyle.Crossbow;

            if ((ammo & (AmmoType.Atlatl | AmmoType.AtlatlCrystal | AmmoType.AtlatlChorizite)) != 0)
                return CombatStyle.Atlatl;

            return launcher.DefaultCombatStyle;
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
