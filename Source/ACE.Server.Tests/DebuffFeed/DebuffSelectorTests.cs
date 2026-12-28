using System.Collections.Generic;
using System.Linq;
using ACE.Entity.Enum;
using ACE.Entity.Models;
using ACE.Server.DebuffFeed;
using ACE.Server.WorldObjects.Managers;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DebuffFeed
{
    [TestClass]
    public class DebuffSelectorTests
    {
        private const EnchantmentTypeFlags Harmful = EnchantmentTypeFlags.Float | EnchantmentTypeFlags.SingleStat;

        private static PropertiesEnchantmentRegistry Entry(int spell, ushort category, uint power = 1, ushort layer = 1,
            double start = -15, double duration = 60, EnchantmentTypeFlags type = Harmful, uint caster = 1)
        {
            return new PropertiesEnchantmentRegistry
            {
                SpellId = spell,
                SpellCategory = (SpellCategory)category,
                PowerLevel = power,
                LayerId = layer,
                StartTime = start,
                Duration = duration,
                StatModType = type,
                CasterObjectId = caster,
            };
        }

        private static List<DebuffSpell> Run(params PropertiesEnchantmentRegistry[] entries)
            => DebuffSelector.Select(entries.ToList(), new HashSet<int>());

        [TestMethod]
        public void HarmfulRetailEntry_IsIncluded()
        {
            var r = Run(Entry(100, 10));
            Assert.AreEqual(1, r.Count);
            Assert.AreEqual(100u, r[0].SpellId);
            Assert.AreEqual(45f, r[0].RemainingSeconds);
        }

        [TestMethod]
        public void Beneficial_IsExcluded()
            => Assert.AreEqual(0, Run(Entry(100, 10, type: Harmful | EnchantmentTypeFlags.Beneficial)).Count);

        [TestMethod]
        public void Cooldown_IsExcluded()
            => Assert.AreEqual(0, Run(Entry(100, DebuffSelector.CooldownCategory, type: EnchantmentTypeFlags.Cooldown)).Count);

        [TestMethod]
        public void ClassAbilityWrite_WithBeneficialFlag_IsExcluded()
            => Assert.AreEqual(0, Run(Entry(100, 10, type: Harmful | EnchantmentTypeFlags.Beneficial)).Count);

        [TestMethod]
        public void ClassAbilityDebuff_WithBeneficialIdentitySpell_IsIncluded()
        {
            var r = Run(Entry(200, 0x4002));
            Assert.AreEqual(1, r.Count);
            Assert.AreEqual(200u, r[0].SpellId);
        }

        [TestMethod]
        public void ClassAbilityBand_SendsEveryEntry()
        {
            var r = Run(Entry(200, 0x4002, layer: 1, caster: 11), Entry(201, 0x4002, layer: 2, caster: 12));
            CollectionAssert.AreEqual(new uint[] { 200, 201 }, r.Select(s => s.SpellId).ToArray());
        }

        [TestMethod]
        public void RetailCategory_SendsOnlyTopLayer()
        {
            var r = Run(Entry(100, 10, power: 4), Entry(101, 10, power: 6));
            Assert.AreEqual(1, r.Count);
            Assert.AreEqual(101u, r[0].SpellId);
        }

        [TestMethod]
        public void NoExpiry_IsMinusOne()
            => Assert.AreEqual(-1f, Run(Entry(100, 10, duration: -1))[0].RemainingSeconds);

        [TestMethod]
        public void Expired_ClampsToZero()
            => Assert.AreEqual(0f, Run(Entry(100, 10, start: -12, duration: 10))[0].RemainingSeconds);

        [TestMethod]
        public void Vitae_IsExcluded()
            => Assert.AreEqual(0, Run(Entry((int)SpellId.Vitae, 10)).Count);

        [TestMethod]
        public void Order_IsRegistryOrder()
        {
            var r = Run(Entry(103, 13), Entry(101, 11), Entry(102, 12));
            CollectionAssert.AreEqual(new uint[] { 103, 101, 102 }, r.Select(s => s.SpellId).ToArray());
        }

        [TestMethod]
        public void BandStart_MatchesEnchantmentManagerConstant()
            => Assert.AreEqual(EnchantmentManager.SpellCategory_ClassAbility_Base, DebuffSelector.ClassAbilityBandStart);

        [TestMethod]
        public void CooldownCategory_MatchesEnchantmentManagerConstant()
            => Assert.AreEqual(EnchantmentManager.SpellCategory_Cooldown, DebuffSelector.CooldownCategory);

        [TestMethod]
        public void ClassAbilityBand_WithBeneficialFlag_IsExcluded()
            => Assert.AreEqual(0, Run(Entry(100, 0x4002, type: EnchantmentTypeFlags.Float | EnchantmentTypeFlags.SingleStat | EnchantmentTypeFlags.Beneficial)).Count);
    }
}
