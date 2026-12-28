using System.Collections.Generic;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity.AccountVault;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Fighting Mules: <see cref="FightingMuleWeenie.Shape"/>. Both inputs are SHARED cached weenies in production, so the property under
    /// test is that nothing is ever written through them, and that the five replaced collections are fresh instances.
    /// </summary>
    [TestClass]
    public class FightingMuleWeenieTests
    {
        private static PropertiesBodyPart Part(int dval, int armor) => new PropertiesBodyPart { DType = DamageType.Bludgeon, DVal = dval, DVar = 0.4f, BaseArmor = armor, ArmorVsSlash = armor - 10 };

        private static Weenie MuleBase() => new Weenie
        {
            WeenieClassId = 1003160,
            ClassName = "ace1003160-combatmule",
            WeenieType = WeenieType.CombatPet,
            PropertiesBool = new Dictionary<PropertyBool, bool> { [PropertyBool.FightingMule] = true, [PropertyBool.PersonalVendor] = true },
            PropertiesInt = new Dictionary<PropertyInt, int> { [PropertyInt.Lifespan] = 43, [PropertyInt.Level] = 1 },
            PropertiesDID = new Dictionary<PropertyDataId, uint>
            {
                [PropertyDataId.Setup] = 0x02000A0B,
                [PropertyDataId.WieldedTreasureType] = 77,
                [PropertyDataId.DeathTreasureType] = 78,
            },
            PropertiesFloat = new Dictionary<PropertyFloat, double> { [PropertyFloat.SummonTauntInterval] = 5.0 },
            PropertiesBodyPart = new Dictionary<CombatBodyPart, PropertiesBodyPart>
            {
                [CombatBodyPart.Head] = Part(0, 450),
                [CombatBodyPart.Hand] = Part(150, 450),
            },
            PropertiesCreateList = new List<PropertiesCreateList>
            {
                new PropertiesCreateList { DestinationType = DestinationType.Contain, WeenieClassId = 5, StackSize = 1 },
                new PropertiesCreateList { DestinationType = DestinationType.Wield, WeenieClassId = 6, StackSize = -1 },
            },
            PropertiesSpellBook = new Dictionary<int, float> { [100] = 2.0f },
            PropertiesSkill = new Dictionary<Skill, PropertiesSkill> { [Skill.LightWeapons] = new PropertiesSkill { InitLevel = 7, SAC = SkillAdvancementClass.Trained } },
            PropertiesAttribute = new Dictionary<PropertyAttribute, PropertiesAttribute> { [PropertyAttribute.Strength] = new PropertiesAttribute { InitLevel = 7 } },
            PropertiesAttribute2nd = new Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd> { [PropertyAttribute2nd.MaxHealth] = new PropertiesAttribute2nd { InitLevel = 100 } },
            PropertiesEmote = new List<PropertiesEmote> { new PropertiesEmote() },
            PropertiesGenerator = new List<PropertiesGenerator> { new PropertiesGenerator() },
        };

        private static Weenie Donor() => new Weenie
        {
            WeenieClassId = 35132,
            WeenieType = WeenieType.Creature,
            PropertiesBodyPart = new Dictionary<CombatBodyPart, PropertiesBodyPart>
            {
                [CombatBodyPart.Head] = Part(0, 300),
                [CombatBodyPart.Foot] = Part(90, 300),
                [CombatBodyPart.Hand] = Part(90, 300),
            },
            PropertiesCreateList = new List<PropertiesCreateList> { new PropertiesCreateList { DestinationType = DestinationType.Wield, WeenieClassId = 99, StackSize = 1 } },
            PropertiesSpellBook = new Dictionary<int, float> { [200] = 1.0f },
            PropertiesSkill = new Dictionary<Skill, PropertiesSkill> { [Skill.MissileWeapons] = new PropertiesSkill { InitLevel = 9 } },
            PropertiesAttribute = new Dictionary<PropertyAttribute, PropertiesAttribute> { [PropertyAttribute.Focus] = new PropertiesAttribute { InitLevel = 9 } },
        };

        /// <summary>The five collections, as a value snapshot (so a write through any of them shows up).</summary>
        private static string Fingerprint(Weenie w) => string.Join("|",
            "body:" + string.Join(",", (w.PropertiesBodyPart ?? new Dictionary<CombatBodyPart, PropertiesBodyPart>()).OrderBy(k => k.Key).Select(k => $"{k.Key}={k.Value?.DVal}/{k.Value?.DVar}/{k.Value?.BaseArmor}/{k.Value?.ArmorVsSlash}")),
            "create:" + string.Join(",", (w.PropertiesCreateList ?? new List<PropertiesCreateList>()).Select(c => $"{c.DestinationType}/{c.WeenieClassId}/{c.StackSize}")),
            "spells:" + string.Join(",", (w.PropertiesSpellBook ?? new Dictionary<int, float>()).OrderBy(k => k.Key).Select(k => $"{k.Key}={k.Value}")),
            "skills:" + string.Join(",", (w.PropertiesSkill ?? new Dictionary<Skill, PropertiesSkill>()).OrderBy(k => k.Key).Select(k => $"{k.Key}={k.Value.InitLevel}/{k.Value.SAC}")),
            "attrs:" + string.Join(",", (w.PropertiesAttribute ?? new Dictionary<PropertyAttribute, PropertiesAttribute>()).OrderBy(k => k.Key).Select(k => $"{k.Key}={k.Value.InitLevel}")));

        [TestMethod]
        public void Shape_never_mutates_cached_inputs()
        {
            var baseWeenie = MuleBase();
            var donor = Donor();

            var baseBefore = Fingerprint(baseWeenie);
            var donorBefore = Fingerprint(donor);
            var baseBool = baseWeenie.PropertiesBool.ToDictionary(k => k.Key, k => k.Value);
            var baseInt = baseWeenie.PropertiesInt.ToDictionary(k => k.Key, k => k.Value);
            var baseDid = baseWeenie.PropertiesDID.ToDictionary(k => k.Key, k => k.Value);

            var baseRefs = (baseWeenie.PropertiesBodyPart, baseWeenie.PropertiesCreateList, baseWeenie.PropertiesSpellBook, baseWeenie.PropertiesSkill, baseWeenie.PropertiesAttribute);
            var donorRefs = (donor.PropertiesBodyPart, donor.PropertiesCreateList, donor.PropertiesSpellBook, donor.PropertiesSkill, donor.PropertiesAttribute);

            var shaped = FightingMuleWeenie.Shape(baseWeenie, donor, MuleArchetype.Missile, 111, 222, new[] { 300 });

            // value equality: nothing was written through either input
            Assert.AreEqual(baseBefore, Fingerprint(baseWeenie));
            Assert.AreEqual(donorBefore, Fingerprint(donor));
            CollectionAssert.AreEquivalent(baseBool, baseWeenie.PropertiesBool.ToDictionary(k => k.Key, k => k.Value));
            CollectionAssert.AreEquivalent(baseInt, baseWeenie.PropertiesInt.ToDictionary(k => k.Key, k => k.Value));
            CollectionAssert.AreEquivalent(baseDid, baseWeenie.PropertiesDID.ToDictionary(k => k.Key, k => k.Value));

            // the inputs keep their own collections
            Assert.AreSame(baseRefs.PropertiesBodyPart, baseWeenie.PropertiesBodyPart);
            Assert.AreSame(donorRefs.PropertiesBodyPart, donor.PropertiesBodyPart);

            // reference inequality: every one of the five is a fresh instance, against the base AND the donor
            foreach (var input in new[] { baseWeenie, donor })
            {
                Assert.AreNotSame(input.PropertiesBodyPart, shaped.PropertiesBodyPart);
                Assert.AreNotSame(input.PropertiesCreateList, shaped.PropertiesCreateList);
                Assert.AreNotSame(input.PropertiesSpellBook, shaped.PropertiesSpellBook);
                Assert.AreNotSame(input.PropertiesSkill, shaped.PropertiesSkill);
                Assert.AreNotSame(input.PropertiesAttribute, shaped.PropertiesAttribute);
            }

            // the body parts are DEEP clones: writing one of the shaped parts must not reach either input's part
            foreach (var kvp in shaped.PropertiesBodyPart)
            {
                foreach (var input in new[] { baseWeenie, donor })
                {
                    if (input.PropertiesBodyPart.TryGetValue(kvp.Key, out var theirs))
                        Assert.AreNotSame(theirs, kvp.Value, $"part {kvp.Key} shared");
                }
            }

            shaped.PropertiesBodyPart[CombatBodyPart.Foot].DVal = 12345;
            Assert.AreEqual(donorBefore, Fingerprint(donor), "a write to a shaped part reached the donor");

            // the scalar dictionaries are copies as well
            Assert.AreNotSame(baseWeenie.PropertiesBool, shaped.PropertiesBool);
            Assert.AreNotSame(baseWeenie.PropertiesInt, shaped.PropertiesInt);
            Assert.AreNotSame(baseWeenie.PropertiesDID, shaped.PropertiesDID);
        }

        [TestMethod]
        public void Shape_removes_vendor_and_treasure_properties()
        {
            var shaped = FightingMuleWeenie.Shape(MuleBase(), Donor(), MuleArchetype.Melee, null, null, System.Array.Empty<int>());

            Assert.IsFalse(shaped.PropertiesBool.ContainsKey(PropertyBool.PersonalVendor), "no vendor bool");
            Assert.IsFalse(shaped.PropertiesInt.ContainsKey(PropertyInt.Lifespan), "no Lifespan");
            Assert.IsFalse(shaped.PropertiesDID.ContainsKey(PropertyDataId.WieldedTreasureType), "no wielded treasure");
            Assert.IsFalse(shaped.PropertiesDID.ContainsKey(PropertyDataId.DeathTreasureType), "no death treasure");
            Assert.IsFalse(shaped.PropertiesFloat.ContainsKey(PropertyFloat.SummonTauntInterval));
            Assert.IsNull(shaped.PropertiesEmote, "no emotes");
            Assert.IsNull(shaped.PropertiesGenerator, "no generators");

            Assert.IsTrue(shaped.PropertiesBool[PropertyBool.FightingMule]);
            Assert.IsTrue(shaped.PropertiesBool[PropertyBool.Attackable]);
            Assert.IsTrue(shaped.PropertiesBool[PropertyBool.NoCorpse]);
        }

        [TestMethod]
        public void Shape_takes_the_donors_body_parts_and_the_bases_when_there_is_no_donor()
        {
            var fromDonor = FightingMuleWeenie.Shape(MuleBase(), Donor(), MuleArchetype.Melee, null, null, System.Array.Empty<int>());
            CollectionAssert.AreEquivalent(new[] { CombatBodyPart.Head, CombatBodyPart.Foot, CombatBodyPart.Hand }, fromDonor.PropertiesBodyPart.Keys.ToArray());
            Assert.AreEqual(300, fromDonor.PropertiesBodyPart[CombatBodyPart.Head].BaseArmor);

            var fromBase = FightingMuleWeenie.Shape(MuleBase(), null, MuleArchetype.Melee, null, null, System.Array.Empty<int>());
            CollectionAssert.AreEquivalent(new[] { CombatBodyPart.Head, CombatBodyPart.Hand }, fromBase.PropertiesBodyPart.Keys.ToArray());
            Assert.AreEqual(450, fromBase.PropertiesBodyPart[CombatBodyPart.Head].BaseArmor);
        }

        [TestMethod]
        public void Create_list_holds_only_the_launcher_and_ammo_wield_rows_for_a_missile_mule()
        {
            var shaped = FightingMuleWeenie.Shape(MuleBase(), Donor(), MuleArchetype.Missile, 111, 222, System.Array.Empty<int>());

            CollectionAssert.AreEqual(new uint[] { 111, 222 }, shaped.PropertiesCreateList.Select(c => c.WeenieClassId).ToArray());
            Assert.IsTrue(shaped.PropertiesCreateList.All(c => c.DestinationType == DestinationType.Wield));

            foreach (var other in new MuleArchetype?[] { MuleArchetype.Melee, MuleArchetype.Caster, null })
                Assert.AreEqual(0, FightingMuleWeenie.Shape(MuleBase(), Donor(), other, 111, 222, new[] { 1 }).PropertiesCreateList.Count, $"{other}");
        }

        [TestMethod]
        public void Spell_book_is_the_casters_offensive_spells_only()
        {
            var caster = FightingMuleWeenie.Shape(MuleBase(), Donor(), MuleArchetype.Caster, null, null, new[] { 11, 12 });
            CollectionAssert.AreEquivalent(new[] { 11, 12 }, caster.PropertiesSpellBook.Keys.ToArray());

            Assert.AreEqual(0, FightingMuleWeenie.Shape(MuleBase(), Donor(), MuleArchetype.Melee, null, null, new[] { 11 }).PropertiesSpellBook.Count);
        }

        [TestMethod]
        public void Every_row_ApplyLevel_writes_is_authored_for_each_archetype()
        {
            var melee = FightingMuleWeenie.Shape(MuleBase(), Donor(), MuleArchetype.Melee, null, null, System.Array.Empty<int>());
            var missile = FightingMuleWeenie.Shape(MuleBase(), Donor(), MuleArchetype.Missile, null, null, System.Array.Empty<int>());
            var caster = FightingMuleWeenie.Shape(MuleBase(), Donor(), MuleArchetype.Caster, null, null, new[] { 1 });
            var cannotFight = FightingMuleWeenie.Shape(MuleBase(), Donor(), null, null, null, System.Array.Empty<int>());

            foreach (var w in new[] { melee, missile, caster, cannotFight })
            {
                Assert.AreEqual(6, w.PropertiesAttribute.Count, "all six attributes");

                foreach (var defence in new[] { Skill.MeleeDefense, Skill.MissileDefense, Skill.MagicDefense })
                    Assert.IsTrue(w.PropertiesSkill.ContainsKey(defence), $"{defence}");
            }

            Assert.IsTrue(melee.PropertiesSkill.ContainsKey(Skill.LightWeapons));
            Assert.IsTrue(cannotFight.PropertiesSkill.ContainsKey(Skill.LightWeapons), "a form that cannot fight is restatted from the melee rows");
            Assert.IsTrue(missile.PropertiesSkill.ContainsKey(Skill.MissileWeapons));
            Assert.IsFalse(missile.PropertiesSkill.ContainsKey(Skill.LightWeapons));

            foreach (var school in FightingMuleWeenie.MagicSchools)
                Assert.IsTrue(caster.PropertiesSkill.ContainsKey(school), $"{school}");
        }
    }
}
