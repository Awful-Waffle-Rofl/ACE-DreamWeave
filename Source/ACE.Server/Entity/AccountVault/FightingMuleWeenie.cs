using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;

namespace ACE.Server.Entity.AccountVault
{
    /// <summary>
    /// Shapes the in-memory weenie a fighting mule is created from (Fighting Mules, Docs/MuleVendor/2026-12-17-fighting-mules-design.md
    /// rules 14 to 17): the combat mule base weenie (1003160) already wearing the donor's body
    /// (<see cref="MuleFormBody.CloneWithDonorBody"/>), turned into a fighter of the form's archetype.
    ///
    /// Pure, and it NEVER writes into either input. Both come from WorldDatabaseWithEntityCache.GetCachedWeenie, which hands out
    /// the one shared instance per wcid for the life of the process (the same trap MuleFormBody documents), and the clone
    /// <see cref="MuleFormBody.CloneWithDonorBody"/> returns still SHARES five collections with the cached base weenie by
    /// reference. The five collections a fighter has to change are therefore each REPLACED with a fresh copy here, never written
    /// through: BodyPart (a deep clone of the donor's, because FightingMule.ApplyLevel re-tunes damage and armour), CreateList
    /// (fresh: the launcher and ammo Wield rows only), SpellBook (fresh), Skill and Attribute (fresh). The seven scalar
    /// dictionaries are copied too, since Shape writes into them.
    /// </summary>
    internal static class FightingMuleWeenie
    {
        /// <summary>The six primary attributes every fighting mule authors (<c>FightingMule.ApplyLevel</c> restamps them from the curve).</summary>
        private static readonly PropertyAttribute[] Attributes =
        {
            PropertyAttribute.Strength, PropertyAttribute.Endurance, PropertyAttribute.Coordination,
            PropertyAttribute.Quickness, PropertyAttribute.Focus, PropertyAttribute.Self,
        };

        /// <summary>The magic schools a caster mule authors, so ApplyLevel can raise whichever school its spells use.</summary>
        internal static readonly Skill[] MagicSchools =
        {
            Skill.WarMagic, Skill.LifeMagic, Skill.VoidMagic, Skill.CreatureEnchantment, Skill.ItemEnchantment,
        };

        /// <summary>The starting value of every authored attribute and skill: a floor that ApplyLevel replaces at spawn.</summary>
        private const uint PlaceholderLevel = 100;

        /// <summary>
        /// The weenie to build a fighting mule from. <paramref name="clone"/> is the combat mule base weenie wearing the donor's
        /// body; <paramref name="donor"/> supplies the BodyPart rows (null, or a donor with none, keeps the clone's own, which is
        /// the default look's). <paramref name="archetype"/> null is a form that cannot fight: it gets the melee skill set (so the
        /// level restamp has every row it writes) and no launcher, ammo or spells. <paramref name="meleeWeaponWcid"/> is the donor weapon a
        /// Melee form wields (MuleFormCombat.FindMeleeWeapon): ONE Wield row, so the constructor builds a fresh instance of it. Its power is
        /// taken off and its damage stamped on the live mule (FightingMule.NeutralizeDonorWeapon, StampMeleeWeapon), never here: this
        /// weenie only names it.
        /// </summary>
        internal static Weenie Shape(Weenie clone, Weenie donor, MuleArchetype? archetype, uint? launcherWcid, uint? ammoWcid, IReadOnlyCollection<int> offensiveSpells, uint? meleeWeaponWcid = null)
        {
            if (clone == null)
                throw new ArgumentNullException(nameof(clone));

            var bodyParts = MeleeBodyParts(archetype, CloneBodyParts(donor?.PropertiesBodyPart, clone.PropertiesBodyPart), clone.PropertiesBodyPart);

            var shaped = new Weenie
            {
                WeenieClassId = clone.WeenieClassId,
                ClassName = clone.ClassName,
                WeenieType = clone.WeenieType,

                // written below, so copied
                PropertiesBool = Copy(clone.PropertiesBool),
                PropertiesDID = Copy(clone.PropertiesDID),
                PropertiesFloat = Copy(clone.PropertiesFloat),
                PropertiesIID = Copy(clone.PropertiesIID),
                PropertiesInt = Copy(clone.PropertiesInt),
                PropertiesInt64 = Copy(clone.PropertiesInt64),
                PropertiesString = Copy(clone.PropertiesString),

                // by reference and never written (see MuleFormBody.CloneWithDonorBody for why that is safe): the donor's appearance
                // lists ride with the body, the rest are the base weenie's own
                PropertiesPosition = clone.PropertiesPosition,
                PropertiesAnimPart = clone.PropertiesAnimPart,
                PropertiesPalette = clone.PropertiesPalette,
                PropertiesTextureMap = clone.PropertiesTextureMap,
                PropertiesAttribute2nd = clone.PropertiesAttribute2nd,
                PropertiesEventFilter = clone.PropertiesEventFilter,
                PropertiesBook = null,
                PropertiesBookPageData = null,

                // a death emote can hand items or XP to the last damager, and a generator has no place on a mule
                PropertiesEmote = null,
                PropertiesGenerator = null,

                // the five replaced collections
                PropertiesBodyPart = bodyParts,
                PropertiesCreateList = BuildCreateList(archetype, launcherWcid, ammoWcid, meleeWeaponWcid),
                PropertiesSpellBook = BuildSpellBook(archetype, offensiveSpells, donor, launcherWcid, ammoWcid, meleeWeaponWcid, bodyParts),
                PropertiesSkill = BuildSkills(archetype),
                PropertiesAttribute = BuildAttributes(),
            };

            shaped.PropertiesBool.Remove(PropertyBool.PersonalVendor);
            shaped.PropertiesBool.Remove(PropertyBool.SummonNeverInitiates);
            shaped.PropertiesBool.Remove(PropertyBool.SummonCasterBrain);

            // a hybrid casts through the ordinary monster path, whose cadence is the magic-delay gate (Creature.AiUseMagicDelay, 3 seconds when
            // unset): take the donor's own when it authors one, so the mule casts as often as the wild creature. A pure Caster's brain has its own cadence.
            if (archetype?.IsHybrid() == true && donor?.PropertiesFloat != null && donor.PropertiesFloat.TryGetValue(PropertyFloat.AiUseMagicDelay, out var magicDelay))
                shaped.PropertiesFloat[PropertyFloat.AiUseMagicDelay] = magicDelay;

            shaped.PropertiesBool[PropertyBool.FightingMule] = true;
            shaped.PropertiesBool[PropertyBool.Attackable] = true;
            shaped.PropertiesBool[PropertyBool.NoCorpse] = true;

            // A missile mule never gives up its launcher: Monster_Missile.TrySwitchToMeleeAttack destroys the launcher AND the ammo after
            // three projectile-environment hits unless the creature is StubbornMissile, and a mule that shoots around a corner would
            // otherwise spend the rest of its summon as an unarmed melee fighter with no skill authored for it.
            if (archetype?.FightsMissile() == true)
                shaped.PropertiesInt[PropertyInt.AiAllowedCombatStyle] = (int)CombatStyle.StubbornMissile;

            // the weapon is its own object at its own scale: scale it with the body, as a create-list item of a scaled boss is (Creature.ApplyWieldScale),
            // or a donor shrunk to the mule's height would hold a full-size sword
            if (archetype?.FightsMelee() == true && meleeWeaponWcid.HasValue)
                shaped.PropertiesBool[PropertyBool.ScaleWieldedToBody] = true;

            // no Lifespan: the mule lives until it dies, is dismissed or its owner leaves it
            shaped.PropertiesInt.Remove(PropertyInt.Lifespan);

            shaped.PropertiesDID.Remove(PropertyDataId.WieldedTreasureType);
            shaped.PropertiesDID.Remove(PropertyDataId.DeathTreasureType);

            shaped.PropertiesFloat.Remove(PropertyFloat.SummonTauntInterval);

            return shaped;
        }

        /// <summary>
        /// A melee form always has one body part that deals damage. A donor whose parts all author DVal 0 fights with a weapon or spells in the
        /// wild, so ApplyLevel (SetBossBodyParts) leaves its zero parts at zero, and a melee mule built from it (an improvised fighter, rule 14,
        /// or an armed one) would swing for nothing and log GetAttackPart's warning on every swing. So when no part deals damage, the base
        /// mule's own damaging part is grafted onto the donor's body: the donor's part at the same key keeps its armour and hit zones and takes
        /// the base part's damage, damage type and variance; a key the donor lacks gets a copy of the base part. ApplyLevel then stamps the
        /// curve's damage onto it like any other. <paramref name="parts"/> is already this mule's own deep clone.
        /// </summary>
        internal static IDictionary<CombatBodyPart, PropertiesBodyPart> MeleeBodyParts(MuleArchetype? archetype, IDictionary<CombatBodyPart, PropertiesBodyPart> parts, IDictionary<CombatBodyPart, PropertiesBodyPart> baseParts)
        {
            if (archetype?.FightsMelee() != true || parts == null || baseParts == null)
                return parts;

            // GetAttackPart picks among every part whose DVal is not 0, so a part that authors negative damage would be chosen to swing: zero it
            foreach (var part in parts.Values)
            {
                if (part != null && part.DVal < 0)
                    part.DVal = 0;
            }

            if (parts.Any(p => p.Key != CombatBodyPart.Breath && p.Value != null && p.Value.DVal > 0))
                return parts;

            foreach (var kvp in baseParts.Where(p => p.Key != CombatBodyPart.Breath && p.Value != null && p.Value.DVal > 0).OrderBy(p => (int)p.Key))
            {
                if (parts.TryGetValue(kvp.Key, out var own) && own != null)
                {
                    own.DVal = kvp.Value.DVal;
                    own.DVar = kvp.Value.DVar;
                    own.DType = kvp.Value.DType;
                }
                else
                {
                    // the copy wears the donor's own armour, not the base part's: ApplyLevel keeps each part's share of the body's MAXIMUM armour,
                    // so a base part with more armour than any donor part would pull every other part down to a fraction of the target
                    var copy = kvp.Value.Clone();
                    var others = parts.Values.Where(v => v != null).ToList();

                    copy.BaseArmor = others.Select(v => v.BaseArmor).DefaultIfEmpty(0).Max();
                    copy.ArmorVsSlash = others.Select(v => v.ArmorVsSlash).DefaultIfEmpty(0).Max();
                    copy.ArmorVsPierce = others.Select(v => v.ArmorVsPierce).DefaultIfEmpty(0).Max();
                    copy.ArmorVsBludgeon = others.Select(v => v.ArmorVsBludgeon).DefaultIfEmpty(0).Max();
                    copy.ArmorVsCold = others.Select(v => v.ArmorVsCold).DefaultIfEmpty(0).Max();
                    copy.ArmorVsFire = others.Select(v => v.ArmorVsFire).DefaultIfEmpty(0).Max();
                    copy.ArmorVsAcid = others.Select(v => v.ArmorVsAcid).DefaultIfEmpty(0).Max();
                    copy.ArmorVsElectric = others.Select(v => v.ArmorVsElectric).DefaultIfEmpty(0).Max();
                    copy.ArmorVsNether = others.Select(v => v.ArmorVsNether).DefaultIfEmpty(0).Max();

                    parts[kvp.Key] = copy;
                }

                break;
            }

            return parts;
        }

        /// <summary>A deep clone of the donor's body parts, or of the base weenie's when the donor has none. Never the same instance, never a shared part.</summary>
        private static IDictionary<CombatBodyPart, PropertiesBodyPart> CloneBodyParts(IDictionary<CombatBodyPart, PropertiesBodyPart> donor, IDictionary<CombatBodyPart, PropertiesBodyPart> fallback)
        {
            var source = donor != null && donor.Count > 0 ? donor : fallback;
            var result = new Dictionary<CombatBodyPart, PropertiesBodyPart>(source?.Count ?? 0);

            if (source == null)
                return result;

            foreach (var kvp in source)
                result[kvp.Key] = kvp.Value?.Clone();

            return result;
        }

        /// <summary>The launcher and ammo (Missile) or the donor's melee weapon (Melee) as Wield rows, and nothing else: a fighting mule holds no loot and drops none.</summary>
        private static ICollection<PropertiesCreateList> BuildCreateList(MuleArchetype? archetype, uint? launcherWcid, uint? ammoWcid, uint? meleeWeaponWcid)
        {
            var rows = new List<PropertiesCreateList>();

            if (archetype?.FightsMelee() == true)
            {
                if (meleeWeaponWcid.HasValue)
                    rows.Add(WieldRow(meleeWeaponWcid.Value));

                return rows;
            }

            if (archetype?.FightsMissile() != true)
                return rows;

            if (launcherWcid.HasValue)
                rows.Add(WieldRow(launcherWcid.Value));

            if (ammoWcid.HasValue)
                rows.Add(WieldRow(ammoWcid.Value));

            return rows;
        }

        private static PropertiesCreateList WieldRow(uint wcid) => new PropertiesCreateList
        {
            DestinationType = DestinationType.Wield,
            WeenieClassId = wcid,
            StackSize = -1,
            Palette = 0,
            Shade = 0,
            TryToBond = false,
        };

        /// <summary>
        /// The offensive spells of a caster or hybrid; empty for every other archetype. A pure Caster rolls each with probability 1.0 (its
        /// brain picks the spell itself, and the book's number is only a weight). A HYBRID keeps the DONOR's own number for each spell,
        /// verbatim (the monster encoding: above 2.0 is the percentage over 2.0, otherwise a percentage), because it attacks through the
        /// ordinary monster spell roll: that number is how often it casts instead of swinging or shooting, as the wild creature does.
        /// A hybrid spell the donor's book does not carry (only a seam can produce one) falls back to 1.0.
        ///
        /// The book is then ARRANGED (<see cref="MuleCasterBook.Arrange"/>): one Vulnerability Other first (a Caster's of its primary spell element, a hybrid's of its PHYSICAL element),
        /// then its damage spells by descending expected DPS. The Vulnerability is never counted as an offensive spell (OffensiveSpells, CastChance
        /// and the archetype read the donor, not this book); a hybrid's damage entries are scaled so its whole-book cast chance stays the donor's.
        /// </summary>
        private static IDictionary<int, float> BuildSpellBook(MuleArchetype? archetype, IReadOnlyCollection<int> offensiveSpells, Weenie donor,
            uint? launcherWcid = null, uint? ammoWcid = null, uint? meleeWeaponWcid = null, IDictionary<CombatBodyPart, PropertiesBodyPart> bodyParts = null)
        {
            var book = new Dictionary<int, float>();

            if (archetype?.CastsSpells() != true || offensiveSpells == null)
                return book;

            var keep = archetype.Value.IsHybrid();

            // the element a hybrid strikes with: the Vulnerability it carries, a debuff-only hybrid's and a damage hybrid's alike (owner ruling 2026-12-20)
            DamageType PhysicalElement() => archetype.Value.FightsMissile()
                ? (launcherWcid.HasValue ? MuleFormCombat.MissileElementOf(launcherWcid.Value, ammoWcid) : MuleFormCombat.MissileElement(MuleFormCombat.BowWcid))
                : MuleFormCombat.MeleeElement(meleeWeaponWcid, bodyParts, meleeWeaponWcid.HasValue ? null : MuleFormCombat.BodySwingsOf(donor));

            // a hybrid with no damaging spell is a debuff-only one (MuleFormCombat.DebuffHybrid): the Vulnerability of the element it STRIKES
            // with and the Imperil, each at the donor's own chance
            if (keep && offensiveSpells.Count == 0)
            {
                // no debuff to carry: nothing to read, and no element to look up (a weapon's damage type is a weenie read)
                var (vulnerabilities, imperils) = MuleCasterBook.DonorDebuffs(donor?.PropertiesSpellBook);

                if (vulnerabilities.Count + imperils.Count == 0)
                    return book;

                return MuleCasterBook.BuildDebuffBook(donor?.PropertiesSpellBook, PhysicalElement());
            }

            foreach (var spell in offensiveSpells)
                book[spell] = keep && donor?.PropertiesSpellBook != null && donor.PropertiesSpellBook.TryGetValue(spell, out var probability) ? probability : 1.0f;

            // the donor's own elemental Vulnerabilities ride along only so the arrange can keep the one of the primary element at the donor's chance
            if (keep)
            {
                foreach (var vulnerability in MuleCasterBook.DonorVulnerabilities(donor?.PropertiesSpellBook))
                    book.TryAdd(vulnerability.Key, vulnerability.Value);
            }

            // the Vulnerability of the element it attacks with first, then the damage spells by descending DPS (MuleCasterBook); a hybrid's
            // whole-book chance of casting stays the donor's damage-spell chance
            MuleCasterBook.Arrange(book, 0, keep, fixTotalToDamage: true, physicalElement: keep ? PhysicalElement() : (DamageType?)null);

            return book;
        }

        /// <summary>
        /// The three defences, plus the archetype's attack skill: LightWeapons for melee (the unarmed fallback a weaponless
        /// creature rolls, Creature.ResolveNonPlayerWeaponSkill), MissileWeapons for missile, every magic school for a caster.
        /// All Specialized at a placeholder level; the restamp writes the real values and never adds a row.
        /// </summary>
        private static IDictionary<Skill, PropertiesSkill> BuildSkills(MuleArchetype? archetype)
        {
            var skills = new Dictionary<Skill, PropertiesSkill>
            {
                [Skill.MeleeDefense] = Specialized(),
                [Skill.MissileDefense] = Specialized(),
                [Skill.MagicDefense] = Specialized(),
            };

            // each half a hybrid carries gets its own skill: the magic schools for the spells, and the physical half's attack skill
            if (archetype?.CastsSpells() == true)
            {
                foreach (var school in MagicSchools)
                    skills[school] = Specialized();
            }

            if (archetype?.FightsMissile() == true)
                skills[Skill.MissileWeapons] = Specialized();
            else if (archetype != MuleArchetype.Caster)
                skills[Skill.LightWeapons] = Specialized();

            return skills;
        }

        private static PropertiesSkill Specialized() => new PropertiesSkill { SAC = SkillAdvancementClass.Specialized, InitLevel = PlaceholderLevel };

        private static IDictionary<PropertyAttribute, PropertiesAttribute> BuildAttributes()
        {
            var attributes = new Dictionary<PropertyAttribute, PropertiesAttribute>();

            foreach (var attribute in Attributes)
                attributes[attribute] = new PropertiesAttribute { InitLevel = PlaceholderLevel };

            return attributes;
        }

        private static Dictionary<TKey, TValue> Copy<TKey, TValue>(IDictionary<TKey, TValue> source) =>
            source == null ? new Dictionary<TKey, TValue>() : new Dictionary<TKey, TValue>(source);
    }
}
