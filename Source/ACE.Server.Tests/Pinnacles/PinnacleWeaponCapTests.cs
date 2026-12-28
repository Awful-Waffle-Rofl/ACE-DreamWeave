using System.Collections.Generic;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Pinnacles;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.ThreadDungeons;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests.Pinnacles
{
    /// <summary>
    /// Owner ruling 2026-12-01 (WP9 power pass, lever L2): a scaled wielded weapon never exceeds the band standard's max hit,
    /// never lowers an authored value already above it, and below the cap still rises by the body ratio exactly as before.
    /// Shared code: every PinnacleScaling caller, Pinnacles included. The "was" figures are origin/master ef816a983's own
    /// output for the same fixtures (scratch run, 2026-12-01).
    /// </summary>
    [TestClass]
    public class PinnacleWeaponCapTests
    {
        private static readonly (double Low, double High, long Top) Dials = (DungeonHealthCurve.DefaultAnchorLow, DungeonHealthCurve.DefaultAnchorHigh, DungeonHealthCurve.DefaultTopLevel);

        private static uint nextGuid = 0x7E7E0000;
        private static uint nextWcid = 997900;

        private static int WeaponDamage(Creature c) => c.EquippedObjects.Values.OfType<MeleeWeapon>().Single().GetProperty(PropertyInt.Damage) ?? 0;

        // ---- goldens: the Drifted Vanguard / Patriarch's Champion Khopesh (fists of 5, Khopesh Damage 40) ----

        [TestMethod]
        public void VanguardKhopesh_At375_LandsOnTheStandardMaxHit_NotX169()
        {
            var c = PinnacleScalingGoldenFixture.Creature(fist: 5, weaponDamage: 40);

            PinnacleScaling.ApplyScaled(c, 375, PinnacleTier.Elite, DungeonBandStandard.ForTest(null, 844, 590), 0, Dials, 1.0, null);

            Assert.AreEqual(844, WeaponDamage(c), "the standard's max hit (origin/master: 6752, x168.8)");
            Assert.AreEqual(6752, PinnacleScaling.ScaledWeaponDamage(40, 844 / 5.0), "control: the uncapped figure origin/master wrote");
        }

        [TestMethod]
        public void ChampionKhopesh_At350_LandsOnTheStandardMaxHit_NotX134()
        {
            var c = PinnacleScalingGoldenFixture.Creature(fist: 5, weaponDamage: 40);

            PinnacleScaling.ApplyScaled(c, 350, PinnacleTier.Elite, DungeonBandStandard.ForTest(null, 672, 510), 0, Dials, 1.0, null);

            Assert.AreEqual(672, WeaponDamage(c), "origin/master: 5376, x134.4");
        }

        [TestMethod]
        public void OrdinaryWeapon_BelowTheStandard_StillRisesByTheBodyRatio()
        {
            // Drifted Sclavus Sentinel: best body part 250, T'thuun Sword 60, standard 672: ratio 2.688 -> 161, under the cap
            var c = PinnacleScalingGoldenFixture.Creature(fist: 250, weaponDamage: 60);

            PinnacleScaling.ApplyScaled(c, 350, PinnacleTier.Elite, DungeonBandStandard.ForTest(null, 672, 510), 0, Dials, 1.0, null);

            Assert.AreEqual(161, WeaponDamage(c));
            Assert.AreEqual(PinnacleScaling.ScaledWeaponDamage(60, 672 / 250.0), WeaponDamage(c), "identical to the uncapped rule");
        }

        [TestMethod]
        public void PinnacleGraelVariant_At200_IsCappedAtTheStandard()
        {
            // Crimson Grael 1006905 (Elite): best body part 4, Flaming Weeping Sword 1006911 Damage 61; Pinnacle band at 200 = 220
            var c = PinnacleScalingGoldenFixture.Creature(fist: 4, weaponDamage: 61);

            PinnacleScaling.ApplyScaled(c, 200, PinnacleTier.Elite, DungeonBandStandard.ForTest(null, 220, 150), 0, Dials, 1.0, null);

            Assert.AreEqual(220, WeaponDamage(c), "origin/master: 3355 (x55)");
        }

        [TestMethod]
        public void AnAuthoredWeaponAboveTheCap_IsKept()
        {
            // the same sword at a knot whose standard (30) is below its authored 61: the ratio raises nothing, the cap lowers nothing
            var c = PinnacleScalingGoldenFixture.Creature(fist: 4, weaponDamage: 61);

            PinnacleScaling.ApplyScaled(c, 50, PinnacleTier.Elite, DungeonBandStandard.ForTest(null, 30, 40), 0, Dials, 1.0, null);

            Assert.AreEqual(61, WeaponDamage(c));
        }

        // ---- the pure rule ----

        [TestMethod]
        public void ScaledWeaponDamage_CapsTheScaledValue_NeverLowersTheAuthored()
        {
            Assert.AreEqual(844, PinnacleScaling.ScaledWeaponDamage(40, 168.8, 844), "scaled past the cap: lands on it");
            Assert.AreEqual(40, PinnacleScaling.ScaledWeaponDamage(20, 2.0, 100), "under the cap: the ratio as before");
            Assert.AreEqual(100, PinnacleScaling.ScaledWeaponDamage(50, 2.0, 100), "exactly on the cap");
            Assert.AreEqual(61, PinnacleScaling.ScaledWeaponDamage(61, 7.5, 30), "authored above the cap: kept");
            Assert.AreEqual(61, PinnacleScaling.ScaledWeaponDamage(61, 1.0, 30), "no ratio: kept");
            Assert.AreEqual(400, PinnacleScaling.ScaledWeaponDamage(40, 10.0, 0), "cap 0 = no cap");
            Assert.AreEqual(0, PinnacleScaling.ScaledWeaponDamage(0, 10.0, 100), "no Damage stays zero");
            Assert.AreEqual(PinnacleScaling.ScaledWeaponDamage(40, 10.0, 0), PinnacleScaling.ScaledWeaponDamage(40, 10.0), "the two-argument form is uncapped");
        }

        [TestMethod]
        public void WeaponDamageCap_IsTheBossWeaponTarget_AtRatioOne()
        {
            foreach (var mod in new[] { 1.0, 1.3, 2.0, 0.75 })
                foreach (var std in new uint[] { 1, 220, 672, 844, 3162 })
                    Assert.AreEqual(DungeonCombatNormalizer.WeaponDamageTarget(5, mod, std, 1.0), PinnacleScaling.WeaponDamageCap(std, mod), $"std {std} mod {mod}");

            Assert.AreEqual(844, PinnacleScaling.WeaponDamageCap(844, 0.0), "a zero mod reads as 1.0");
            Assert.AreEqual(844, PinnacleScaling.WeaponDamageCap(844, double.NaN), "NaN reads as 1.0");
            Assert.AreEqual(0, PinnacleScaling.WeaponDamageCap(0, 1.0), "no standard: no cap");
        }

        [TestMethod]
        public void Ammunition_IsCappedThroughItsLaunchersDamageMod_LauncherUntouched()
        {
            var c = PinnacleScalingGoldenFixture.Creature(fist: 5, weaponDamage: 10);
            var launcher = new MissileLauncher(Item(WeenieType.MissileLauncher, 0, 2.0), new ObjectGuid(nextGuid++));
            var ammo = new Ammunition(Item(WeenieType.Ammunition, 40, null), new ObjectGuid(nextGuid++));
            c.EquippedObjects[launcher.Guid] = launcher;
            c.EquippedObjects[ammo.Guid] = ammo;

            var scaled = PinnacleScaling.ScaleWieldedWeapons(c, 844 / 5.0, 844);

            Assert.AreEqual(422, ammo.GetProperty(PropertyInt.Damage), "844 over the launcher's x2.0");
            Assert.AreEqual(0, launcher.GetProperty(PropertyInt.Damage) ?? 0, "the launcher is never scaled");
            Assert.AreEqual(844, WeaponDamage(c), "the melee weapon reads its own mod (none)");
            Assert.AreEqual(2, scaled);
        }

        [TestMethod]
        public void ScaleWieldedWeapons_NoRatio_TouchesNothing()
        {
            var c = PinnacleScalingGoldenFixture.Creature(fist: 5, weaponDamage: 4000);

            Assert.AreEqual(0, PinnacleScaling.ScaleWieldedWeapons(c, 1.0, 844));
            Assert.AreEqual(4000, WeaponDamage(c), "an authored hit above the standard with no ratio is never lowered");
        }

        [TestMethod]
        public void ApplyScaled_PassesTheStandardsMaxHitToTheWeaponStep()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/Pinnacles/PinnacleScaling.cs"), "internal static string ApplyScaled(");

            StringAssert.Contains(body, "ScaleWieldedWeapons(creature, damageRatio, standard == null || standard.IsEmpty ? 0u : standard.MaxBodyDamage)");
        }

        private static Weenie Item(WeenieType type, int damage, double? mod)
        {
            var w = new Weenie
            {
                WeenieClassId = nextWcid++,
                WeenieType = type,
                PropertiesInt = new Dictionary<PropertyInt, int>(),
                PropertiesFloat = new Dictionary<PropertyFloat, double>(),
            };

            if (damage > 0)
                w.PropertiesInt[PropertyInt.Damage] = damage;

            if (mod.HasValue)
                w.PropertiesFloat[PropertyFloat.DamageMod] = mod.Value;

            return w;
        }
    }
}
