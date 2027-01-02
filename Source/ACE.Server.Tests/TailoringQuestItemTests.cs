using System.Collections.Generic;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Tailoring rules for quest items: society armor takes look kits only, melee weapons without a weapon type match on
    /// combat style and attack type, and a 'tough to master' weapon keeps the LongDesc line that WorldObject.IsMasterable reads.
    /// </summary>
    [TestClass]
    public class TailoringQuestItemTests
    {
        private const string ToughToMaster = "This weapon seems tough to master.";

        private static uint nextGuid = 0x7DFA0000;

        private static WorldObject Make(uint wcid, Dictionary<PropertyInt, int> ints = null, string longDesc = null)
        {
            var strings = new Dictionary<PropertyString, string> { { PropertyString.Name, "Test Item" } };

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

        private static WorldObject Melee(WeaponType type, AttackType attack, DamageType damage = DamageType.Fire, CombatStyle style = CombatStyle.OneHanded)
        {
            var ints = new Dictionary<PropertyInt, int>
            {
                { PropertyInt.AttackType, (int)attack },
                { PropertyInt.DamageType, (int)damage },
                { PropertyInt.DefaultCombatStyle, (int)style },
            };

            if (type != WeaponType.Undef)
                ints[PropertyInt.WeaponType] = (int)type;

            return Make(1, ints);
        }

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
        public void TypedWeapons_StillNeedTheSameTypeAndDamage()
        {
            var sword = Melee(WeaponType.Sword, AttackType.Slash);

            Assert.IsTrue(Tailoring.MeleeWeaponsMatch(sword, Melee(WeaponType.Sword, AttackType.Thrust)), "attack type is ignored when both have a type");
            Assert.IsFalse(Tailoring.MeleeWeaponsMatch(sword, Melee(WeaponType.Axe, AttackType.Slash)), "other type");
            Assert.IsFalse(Tailoring.MeleeWeaponsMatch(sword, Melee(WeaponType.Sword, AttackType.Slash, DamageType.Cold)), "other damage");
        }

        [TestMethod]
        public void UntypedWeapons_MatchOnStyleAttackAndDamage_BothWays()
        {
            var untyped = Melee(WeaponType.Undef, AttackType.Slash);
            var axe = Melee(WeaponType.Axe, AttackType.Slash);

            Assert.IsTrue(Tailoring.MeleeWeaponsMatch(untyped, axe));
            Assert.IsTrue(Tailoring.MeleeWeaponsMatch(axe, untyped));
            Assert.IsTrue(Tailoring.MeleeWeaponsMatch(untyped, Melee(WeaponType.Undef, AttackType.Slash)));

            Assert.IsFalse(Tailoring.MeleeWeaponsMatch(untyped, Melee(WeaponType.Spear, AttackType.Thrust)), "other attack type");
            Assert.IsFalse(Tailoring.MeleeWeaponsMatch(untyped, Melee(WeaponType.Axe, AttackType.Slash, DamageType.Cold)), "other damage");
            Assert.IsFalse(Tailoring.MeleeWeaponsMatch(untyped, Melee(WeaponType.TwoHanded, AttackType.Slash, style: CombatStyle.TwoHanded)), "other combat style");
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
