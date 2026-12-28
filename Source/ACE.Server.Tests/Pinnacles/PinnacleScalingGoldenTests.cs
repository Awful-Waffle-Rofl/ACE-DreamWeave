using System;
using System.Collections.Generic;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Pinnacles;
using ACE.Server.ThreadDungeons;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests.Pinnacles
{
    /// <summary>
    /// The Pinnacle scaling path (options null) is byte-identical to origin/master ef816a983 wherever the new weapon cap does
    /// not bite. Every expected snapshot below was produced by running origin/master's own Apply body (LootGateFor,
    /// BodyDamageRatio, BandUplift.Apply, the private ScaleWieldedWeapons, the median health floor, ApplyTier on explicit
    /// dials) over these exact fixtures, in a scratch copy of origin/master (2026-12-01, WP9). A change to the Pinnacle path
    /// fails here; two mutations in ApplyScaled (skip BandUplift.Apply; raise Elite attributes without the options) were
    /// confirmed to fail it.
    /// </summary>
    [TestClass]
    public class PinnacleScalingGoldenTests
    {
        private static readonly (double Low, double High, long Top) Dials = (DungeonHealthCurve.DefaultAnchorLow, DungeonHealthCurve.DefaultAnchorHigh, DungeonHealthCurve.DefaultTopLevel);

        [TestMethod]
        public void PinnacleElite_L200_MatchesOriginMaster()
            => Assert.AreEqual(
                "L200 hp1651 gate150 dr- drr- rate0.5 | attrs Str=180/0 End=120/0 Qui=140/0 Coo=160/0 Foc=90/0 Sel=90/0 | skills MeleeDefense=300 MagicDefense=200 HeavyWeapons=280 WarMagic=250 | parts Chest=40/150 Hand=80/150 | weapons 60",
                Run(PinnacleScalingGoldenFixture.Creature(), 200, PinnacleTier.Elite, PinnacleScalingGoldenFixture.Standard200(), 900));

        [TestMethod]
        public void PinnacleBoss_L200_MatchesOriginMaster()
            => Assert.AreEqual(
                "L220 hp3302 gate150 dr30 drr15 rate0.9 | attrs Str=200/0 End=200/0 Qui=200/0 Coo=200/0 Foc=200/0 Sel=200/0 | skills MeleeDefense=300 MagicDefense=200 HeavyWeapons=280 WarMagic=250 | parts Chest=40/150 Hand=80/150 | weapons 80",
                Run(PinnacleScalingGoldenFixture.Creature(), 200, PinnacleTier.Boss, PinnacleScalingGoldenFixture.Standard200(), 900));

        [TestMethod]
        public void PinnacleElite_L350_MatchesOriginMaster()
            => Assert.AreEqual(
                "L350 hp13794 gate150 dr- drr- rate0.5 | attrs Str=180/0 End=120/0 Qui=140/0 Coo=160/0 Foc=90/0 Sel=90/0 | skills MeleeDefense=550 MagicDefense=464 HeavyWeapons=530 WarMagic=390 | parts Chest=336/510 Hand=672/510 | weapons 504",
                Run(PinnacleScalingGoldenFixture.Creature(), 350, PinnacleTier.Elite, PinnacleScalingGoldenFixture.Standard350(), 11250));

        [TestMethod]
        public void PinnacleHead_L350_MatchesOriginMaster()
            => Assert.AreEqual(
                "L385 hp41382 gate150 dr30 drr15 rate0.7 | attrs Str=390/0 End=390/0 Qui=360/0 Coo=390/0 Foc=580/0 Sel=580/0 | skills MeleeDefense=550 MagicDefense=464 HeavyWeapons=530 WarMagic=390 | parts Chest=336/510 Hand=672/510 | weapons 672",
                Run(PinnacleScalingGoldenFixture.Creature(), 350, PinnacleTier.Head, PinnacleScalingGoldenFixture.Standard350(), 11250));

        [TestMethod]
        public void PinnacleElite_EmptyStandard_L450_MatchesOriginMaster()
            => Assert.AreEqual(
                "L450 hp56803 gate150 dr- drr- rate0.5 | attrs Str=180/0 End=120/0 Qui=140/0 Coo=160/0 Foc=90/0 Sel=90/0 | skills MeleeDefense=200 MagicDefense=150 HeavyWeapons=220 WarMagic=180 | parts Chest=10/60 Hand=20/60 | weapons 15",
                Run(PinnacleScalingGoldenFixture.Creature(), 450, PinnacleTier.Elite, DungeonBandStandard.Empty, 0));

        [TestMethod]
        public void PinnacleLogLine_IsOriginMastersText()
        {
            // origin/master ef816a983 PinnacleScaling.cs:254-257: "... as {tier} (authored {authoredLevel}): {skillsRaised} skill(s)
            // raised, {partsScaled} body part(s) scaled, {weaponsScaled} weapon(s) scaled x{damageRatio:0.###}, health floor {..}; {tierNotes}"
            var src = ACE.Server.Tests.ThreadDungeons.PooledLootSourceText.Read("Source/ACE.Server/Pinnacles/PinnacleScaling.cs");
            StringAssert.Contains(src, "log.Info($\"[PINNACLE] scaled wcid {creature.WeenieClassId} to knot level {knotLevel} as {tier} (authored {authoredLevel}): {notes}\" +");

            var notes = PinnacleScaling.ApplyScaled(PinnacleScalingGoldenFixture.Creature(), 200, PinnacleTier.Elite, PinnacleScalingGoldenFixture.Standard200(), 900, Dials, 1.0, null);
            Assert.AreEqual("4 skill(s) raised, 2 body part(s) scaled, 1 weapon(s) scaled x4, health floor 900; level 200, health 1651", notes);

            var boss = PinnacleScaling.ApplyScaled(PinnacleScalingGoldenFixture.Creature(), 200, PinnacleTier.Boss, PinnacleScalingGoldenFixture.Standard200(), 900, Dials, 1.0, null);
            Assert.AreEqual("4 skill(s) raised, 2 body part(s) scaled, 1 weapon(s) scaled x4, health floor 900; boss normalize 6 attribute(s) 0 skill(s) 0 part(s) 1 weapon(s) regen set, 0 rating(s) zeroed, dr 30 drr 15; level 220, health 3302", boss);
        }

        private static string Run(Creature creature, int level, PinnacleTier tier, DungeonBandStandard standard, uint median)
        {
            PinnacleScaling.ApplyScaled(creature, level, tier, standard, median, Dials, 1.0, null);
            return PinnacleScalingGoldenFixture.Snapshot(creature);
        }
    }

    /// <summary>
    /// The fixtures shared by the Pinnacle golden and the Drift option tests: a creature built in memory (no database, no dat:
    /// TestGameTables supplies the formula tables), with a melee weapon whose scaled damage stays BELOW the standard's max hit,
    /// so the weapon cap never bites on these goldens.
    /// </summary>
    internal static class PinnacleScalingGoldenFixture
    {
        private static uint nextGuid = 0x7E7D0000;
        private static uint nextWcid = 997700;

        static PinnacleScalingGoldenFixture()
        {
            TestGameTables.EnsureInitialized();
        }

        internal static Creature Creature(int fist = 20, int weaponDamage = 15)
        {
            var weenie = new Weenie
            {
                WeenieClassId = nextWcid++,
                WeenieType = WeenieType.Creature,
                PropertiesInt = new Dictionary<PropertyInt, int> { { PropertyInt.Level, 150 } },
                PropertiesFloat = new Dictionary<PropertyFloat, double> { { PropertyFloat.HealthRate, 0.5 } },
                PropertiesAttribute = new Dictionary<PropertyAttribute, PropertiesAttribute>
                {
                    { PropertyAttribute.Strength, new PropertiesAttribute { InitLevel = 180 } },
                    { PropertyAttribute.Endurance, new PropertiesAttribute { InitLevel = 120 } },
                    { PropertyAttribute.Quickness, new PropertiesAttribute { InitLevel = 140 } },
                    { PropertyAttribute.Coordination, new PropertiesAttribute { InitLevel = 160 } },
                    { PropertyAttribute.Focus, new PropertiesAttribute { InitLevel = 90 } },
                    { PropertyAttribute.Self, new PropertiesAttribute { InitLevel = 90 } },
                },
                PropertiesAttribute2nd = new Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd>
                {
                    { PropertyAttribute2nd.MaxHealth, new PropertiesAttribute2nd { InitLevel = 500 } },
                },
                PropertiesSkill = new Dictionary<Skill, PropertiesSkill>
                {
                    { Skill.MeleeDefense, new PropertiesSkill { InitLevel = 200, SAC = SkillAdvancementClass.Trained } },
                    { Skill.MagicDefense, new PropertiesSkill { InitLevel = 150, SAC = SkillAdvancementClass.Trained } },
                    { Skill.HeavyWeapons, new PropertiesSkill { InitLevel = 220, SAC = SkillAdvancementClass.Trained } },
                    { Skill.WarMagic, new PropertiesSkill { InitLevel = 180, SAC = SkillAdvancementClass.Trained } },
                },
                PropertiesBodyPart = new Dictionary<CombatBodyPart, PropertiesBodyPart>
                {
                    { CombatBodyPart.Hand, new PropertiesBodyPart { DType = DamageType.Slash, DVal = fist, DVar = 0.5f, BaseArmor = 60 } },
                    { CombatBodyPart.Chest, new PropertiesBodyPart { DType = DamageType.Bludgeon, DVal = fist / 2, DVar = 0.5f, BaseArmor = 60 } },
                },
            };

            var creature = new Creature(weenie, new ObjectGuid(nextGuid++));
            var weapon = Weapon(weaponDamage);
            creature.EquippedObjects[weapon.Guid] = weapon;

            return creature;
        }

        internal static MeleeWeapon Weapon(int damage, double? damageMod = null)
        {
            var weenie = new Weenie
            {
                WeenieClassId = nextWcid++,
                WeenieType = WeenieType.MeleeWeapon,
                PropertiesInt = new Dictionary<PropertyInt, int> { { PropertyInt.ItemType, (int)ItemType.MeleeWeapon }, { PropertyInt.Damage, damage } },
                PropertiesFloat = new Dictionary<PropertyFloat, double>(),
            };

            if (damageMod.HasValue)
                weenie.PropertiesFloat[PropertyFloat.DamageMod] = damageMod.Value;

            return new MeleeWeapon(weenie, new ObjectGuid(nextGuid++));
        }

        private static Dictionary<PropertyAttribute, uint> Attrs(uint str, uint end, uint qui, uint coo, uint foc, uint self)
            => new Dictionary<PropertyAttribute, uint>
            {
                { PropertyAttribute.Strength, str }, { PropertyAttribute.Endurance, end }, { PropertyAttribute.Quickness, qui },
                { PropertyAttribute.Coordination, coo }, { PropertyAttribute.Focus, foc }, { PropertyAttribute.Self, self },
            };

        internal static DungeonBandStandard Standard200()
            => DungeonBandStandard.ForTest(
                new Dictionary<Skill, uint> { { Skill.MeleeDefense, 300 }, { Skill.MagicDefense, 200 }, { Skill.HeavyWeapons, 280 }, { Skill.WarMagic, 250 } },
                80, 150, healthRate: 0.9, attributeMedians: Attrs(200, 200, 200, 200, 200, 200));

        internal static DungeonBandStandard Standard350()
            => DungeonBandStandard.ForTest(
                new Dictionary<Skill, uint> { { Skill.MeleeDefense, 550 }, { Skill.MagicDefense, 464 }, { Skill.HeavyWeapons, 530 }, { Skill.WarMagic, 390 } },
                672, 510, healthRate: 0.7, attributeMedians: Attrs(390, 390, 360, 390, 580, 580));

        internal static string Snapshot(Creature c)
        {
            static string Abbr(PropertyAttribute a) => a.ToString().Substring(0, 3);

            var attrs = string.Join(" ", new[] { PropertyAttribute.Strength, PropertyAttribute.Endurance, PropertyAttribute.Quickness, PropertyAttribute.Coordination, PropertyAttribute.Focus, PropertyAttribute.Self }
                .Select(a => $"{Abbr(a)}={c.Attributes[a].StartingValue}/{c.Attributes[a].Ranks}"));
            var skills = string.Join(" ", new[] { Skill.MeleeDefense, Skill.MagicDefense, Skill.HeavyWeapons, Skill.WarMagic }
                .Select(s => $"{s}={c.GetCreatureSkill(s, false)?.InitLevel}"));
            var parts = string.Join(" ", c.Biota.PropertiesBodyPart.OrderBy(k => k.Key).Select(k => $"{k.Key}={k.Value.DVal}/{k.Value.BaseArmor}"));
            var weapons = string.Join(",", c.EquippedObjects.Values.Select(w => w.GetProperty(PropertyInt.Damage) ?? 0));

            return $"L{c.Level} hp{c.Health.MaxValue} gate{c.LootGateLevel?.ToString() ?? "-"} dr{c.DamageRating?.ToString() ?? "-"} drr{c.DamageResistRating?.ToString() ?? "-"} rate{c.HealthRate?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "-"}" +
                   $" | attrs {attrs} | skills {skills} | parts {parts} | weapons {weapons}";
        }
    }
}
