using System.Collections.Generic;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Tailoring rules for quest items: society armor takes look kits only, melee weapons without a weapon type get
    /// one from their skill and name, and a 'tough to master' weapon keeps the LongDesc line that WorldObject.IsMasterable reads.
    /// </summary>
    [TestClass]
    public class TailoringQuestItemTests
    {
        private const string ToughToMaster = "This weapon seems tough to master.";

        private static uint nextGuid = 0x7DFA0000;

        private static WorldObject Make(uint wcid, Dictionary<PropertyInt, int> ints = null, string longDesc = null, string name = "Test Item")
        {
            var strings = new Dictionary<PropertyString, string> { { PropertyString.Name, name } };

            if (longDesc != null)
                strings[PropertyString.LongDesc] = longDesc;

            var weenie = new Weenie
            {
                WeenieClassId = wcid,
                WeenieType = WeenieType.Generic,
                PropertiesInt = ints ?? new Dictionary<PropertyInt, int>(),
                PropertiesBool = new Dictionary<PropertyBool, bool>(),
                PropertiesString = strings,
            };

            return ACE.Server.Factories.WorldObjectFactory.CreateWorldObject(weenie, new ObjectGuid(nextGuid++));
        }

        private static WorldObject Melee(WeaponType type, string name = "Test Item", Skill skill = Skill.HeavyWeapons, AttackType attack = AttackType.Slash,
            DamageType damage = DamageType.Fire, CombatStyle style = CombatStyle.OneHanded)
        {
            var ints = new Dictionary<PropertyInt, int>
            {
                { PropertyInt.AttackType, (int)attack },
                { PropertyInt.DamageType, (int)damage },
                { PropertyInt.DefaultCombatStyle, (int)style },
                { PropertyInt.WeaponSkill, (int)skill },
            };

            if (type != WeaponType.Undef)
                ints[PropertyInt.WeaponType] = (int)type;

            return Make(1, ints, name: name);
        }

        private System.Func<WorldObject, string> savedOriginalName;

        [TestInitialize]
        public void Init()
        {
            savedOriginalName = TailoringWeaponType.OriginalName;
            TailoringWeaponType.OriginalName = weapon => weapon.Name;
        }

        [TestCleanup]
        public void Cleanup() => TailoringWeaponType.OriginalName = savedOriginalName;

        [TestMethod]
        public void SocietyArmor_TakesLookKits_ButNoReductionOrLayeringTools()
        {
            foreach (var rank in new[] { PropertyInt.SocietyRankCelhan, PropertyInt.SocietyRankEldweb, PropertyInt.SocietyRankRadblo })
            {
                var armor = Make(1, new Dictionary<PropertyInt, int> { { PropertyInt.WieldSkillType, (int)rank } });
                Assert.IsTrue(armor.IsSocietyArmor);

                foreach (var kit in new[] { Tailoring.ArmorTailoringKit, 1004315u, Tailoring.LeatherVest, Tailoring.Heaume })
                    Assert.IsFalse(Tailoring.RefusesSocietyArmor(Make(kit), armor), $"{rank} {kit}");

                foreach (var tool in new[] { Tailoring.ArmorMainReductionTool, Tailoring.ArmorLowerReductionTool, Tailoring.ArmorMiddleReductionTool, Tailoring.ArmorLayeringToolTop, 1004313u })
                    Assert.IsTrue(Tailoring.RefusesSocietyArmor(Make(tool), armor), $"{rank} {tool}");
            }

            Assert.IsFalse(Tailoring.RefusesSocietyArmor(Make(Tailoring.ArmorMainReductionTool), Make(1)), "other armor is not affected");
        }

        [TestMethod]
        [DataRow(Skill.HeavyWeapons, CombatStyle.OneHanded, "Drift Stinging Atlan Sword", WeaponType.Sword)]
        [DataRow(Skill.LightWeapons, CombatStyle.OneHanded, "Drift Stinging Atlan Mace", WeaponType.Mace)]
        [DataRow(Skill.FinesseWeapons, CombatStyle.OneHanded, "Drift Stinging Atlan Axe", WeaponType.Axe)]
        [DataRow(Skill.TwoHandedCombat, CombatStyle.TwoHanded, "Atlan Two Handed Sword", WeaponType.TwoHanded)]
        [DataRow(Skill.FinesseWeapons, CombatStyle.Unarmed, "Weeping Claw", WeaponType.Unarmed)]
        [DataRow(Skill.Axe, CombatStyle.OneHanded, "Bone Sword", WeaponType.Sword)]
        [DataRow(Skill.Spear, CombatStyle.OneHanded, "Thorn of the Deep", WeaponType.Spear)]
        [DataRow(Skill.HeavyWeapons, CombatStyle.OneHanded, "Khopesh", WeaponType.Undef)]
        [DataRow(Skill.HeavyWeapons, CombatStyle.OneHanded, "Broken Swordfish", WeaponType.Undef)]
        [DataRow(Skill.HeavyWeapons, CombatStyle.OneHanded, null, WeaponType.Undef)]
        public void Infer_SkillAndStyleFirst_ThenName_ThenRetiredSkill(Skill skill, CombatStyle style, string name, WeaponType expected)
        {
            Assert.AreEqual(expected, TailoringWeaponType.Infer(skill, style, name));
        }

        [TestMethod]
        public void TypedWeapons_StillNeedTheSameTypeAndDamage()
        {
            var sword = Melee(WeaponType.Sword);

            Assert.IsTrue(Tailoring.MeleeWeaponsMatch(sword, Melee(WeaponType.Sword, attack: AttackType.Thrust)), "attack type is ignored");
            Assert.IsTrue(Tailoring.MeleeWeaponsMatch(sword, Melee(WeaponType.Sword, name: "Mace of Testing")), "a weapon's own type wins over its name");
            Assert.IsFalse(Tailoring.MeleeWeaponsMatch(sword, Melee(WeaponType.Axe)), "other type");
            Assert.IsFalse(Tailoring.MeleeWeaponsMatch(sword, Melee(WeaponType.Sword, damage: DamageType.Cold)), "other damage");
        }

        [TestMethod]
        public void UntypedTarget_MatchesOnItsInferredType()
        {
            var atlanAxe = Melee(WeaponType.Undef, "Atlan Axe");

            Assert.IsTrue(Tailoring.MeleeWeaponsMatch(Melee(WeaponType.Axe), atlanAxe));
            Assert.IsFalse(Tailoring.MeleeWeaponsMatch(Melee(WeaponType.Mace), atlanAxe), "a mace look does not fit an axe");
            Assert.IsFalse(Tailoring.MeleeWeaponsMatch(Melee(WeaponType.Axe, damage: DamageType.Cold), atlanAxe), "other damage");
        }

        [TestMethod]
        public void LightHeavyAndFinesse_DoNotMix()
        {
            var modern = new[] { Skill.LightWeapons, Skill.HeavyWeapons, Skill.FinesseWeapons };

            foreach (var look in modern)
            foreach (var skill in modern)
                Assert.AreEqual(look == skill, Tailoring.MeleeWeaponsMatch(Melee(WeaponType.Sword, skill: look), Melee(WeaponType.Sword, skill: skill)), $"{look} on {skill}");

            // no skill, or a retired one: only the weapon type and damage type count
            foreach (var unknown in new[] { Skill.None, Skill.Sword })
            foreach (var skill in modern)
            {
                Assert.IsTrue(Tailoring.MeleeWeaponsMatch(Melee(WeaponType.Sword, skill: unknown), Melee(WeaponType.Sword, skill: skill)), $"{unknown} on {skill}");
                Assert.IsTrue(Tailoring.MeleeWeaponsMatch(Melee(WeaponType.Sword, skill: skill), Melee(WeaponType.Sword, skill: unknown)), $"{skill} on {unknown}");
            }
        }

        [TestMethod]
        public void UnknownType_FallsBackToSkillStyleAndAttack()
        {
            var khopesh = Melee(WeaponType.Undef, "Khopesh", Skill.LightWeapons);

            Assert.IsTrue(Tailoring.MeleeWeaponsMatch(Melee(WeaponType.Sword, skill: Skill.LightWeapons), khopesh));
            Assert.IsFalse(Tailoring.MeleeWeaponsMatch(Melee(WeaponType.Sword), khopesh), "other skill");
            Assert.IsFalse(Tailoring.MeleeWeaponsMatch(Melee(WeaponType.Sword, skill: Skill.LightWeapons, attack: AttackType.Thrust), khopesh), "other attack type");
            Assert.IsFalse(Tailoring.MeleeWeaponsMatch(Melee(WeaponType.Sword, skill: Skill.LightWeapons, style: CombatStyle.TwoHanded), khopesh), "other combat style");
        }

        [TestMethod]
        public void Kit_StoresTheInferredType()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/Entity/Tailoring.cs"),
                "public static void SetWeaponProperties(WorldObject source, WorldObject target)");

            StringAssert.Contains(body, "target.W_WeaponType = TailoringWeaponType.Resolve(source);");
            StringAssert.Contains(body, "target.WeaponSkill = source.WeaponSkill;");
        }

        [TestMethod]
        [DataRow(CombatStyle.Bow, WeaponType.Undef, AmmoType.None, CombatStyle.Bow)]
        [DataRow(CombatStyle.Crossbow, WeaponType.Bow, AmmoType.Arrow, CombatStyle.Crossbow)]
        [DataRow(null, WeaponType.Bow, AmmoType.Arrow, CombatStyle.Bow)]
        [DataRow(null, WeaponType.Crossbow, AmmoType.Bolt, CombatStyle.Crossbow)]
        [DataRow(null, WeaponType.Thrown, AmmoType.Atlatl, CombatStyle.Atlatl)]
        [DataRow(null, WeaponType.Undef, AmmoType.ArrowCrystal, CombatStyle.Bow)]
        [DataRow(null, WeaponType.Undef, AmmoType.BoltChorizite, CombatStyle.Crossbow)]
        [DataRow(null, WeaponType.Undef, AmmoType.None, null)]
        public void MissileStyle_OwnStyleFirst_ThenType_ThenAmmo(CombatStyle? style, WeaponType type, AmmoType ammo, CombatStyle? expected)
        {
            var ints = new Dictionary<PropertyInt, int> { { PropertyInt.AmmoType, (int)ammo } };

            if (style.HasValue) ints[PropertyInt.DefaultCombatStyle] = (int)style.Value;
            if (type != WeaponType.Undef) ints[PropertyInt.WeaponType] = (int)type;

            Assert.AreEqual(expected, TailoringWeaponType.ResolveMissileStyle(Make(1, ints)));
        }

        [TestMethod]
        public void MissileStyle_IsUsedOnBothSides()
        {
            var src = PooledLootSourceText.Read("Source/ACE.Server/Entity/Tailoring.cs");

            StringAssert.Contains(PooledLootSourceText.MethodBody(src, "public static void SetWeaponProperties(WorldObject source, WorldObject target)"),
                "target.DefaultCombatStyle = TailoringWeaponType.ResolveMissileStyle(source);");
            StringAssert.Contains(PooledLootSourceText.MethodBody(src, "public static void WeaponApply(Player player, WorldObject source, WorldObject target)"),
                "if (source.DefaultCombatStyle != TailoringWeaponType.ResolveMissileStyle(target) ||");
        }

        [TestMethod]
        public void ToughToMasterWeapon_KeepsItsLongDesc_OthersTakeTheLooks()
        {
            var kit = Make(Tailoring.DarkHeart, longDesc: "Silver Sword");

            Assert.AreEqual(ToughToMaster, Tailoring.ResolveTailoredLongDesc(kit, Make(1, longDesc: ToughToMaster)));
            Assert.AreEqual("Silver Sword", Tailoring.ResolveTailoredLongDesc(kit, Make(1, longDesc: "An old blade.")));
            Assert.AreEqual("Silver Sword", Tailoring.ResolveTailoredLongDesc(kit, Make(1)));
        }
    }
}
