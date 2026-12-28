using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Common;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity;
using ACE.Server.Managers;
using ACE.Server.WeaponMods;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Tourmaline (reroll) and Amethyst (swap) honouring a Drift Lock on a weapon special. The two golden tests pin the
    /// UNLOCKED path to values captured from the code before the lock was added (same RNG calls, same order).
    /// </summary>
    [TestClass]
    public class WeaponModDriftLockTests
    {
        private static uint nextGuid = 0x7EF00000;

        private static readonly string[] BoolKeys = { "weapon_mods_enabled", "weapon_mod_guarantee_damage_special" };
        private static readonly string[] DoubleKeys =
        {
            "weapon_mod_magnitude_scale", "weapon_mod_special_chance_1", "weapon_mod_special_chance_2",
            "weapon_mod_special_chance_3", "weapon_mod_special_chance_4",
        };

        [ClassInitialize]
        public static void ClassSetup(TestContext context)
        {
            DefaultPropertyManager.LoadDefaultProperties();
        }

        [TestInitialize]
        public void Setup() => RestoreDefaults();

        [TestCleanup]
        public void Cleanup() => RestoreDefaults();

        private static void RestoreDefaults()
        {
            foreach (var key in BoolKeys)
                PropertyManager.ModifyBool(key, DefaultPropertyManager.DefaultBooleanProperties[key].Item);

            PropertyManager.ModifyBool("weapon_mods_enabled", true);

            foreach (var key in DoubleKeys)
                PropertyManager.ModifyDouble(key, DefaultPropertyManager.DefaultDoubleProperties[key].Item);
        }

        private static void SetChances(double c1, double c2, double c3, double c4)
        {
            PropertyManager.ModifyDouble("weapon_mod_special_chance_1", c1);
            PropertyManager.ModifyDouble("weapon_mod_special_chance_2", c2);
            PropertyManager.ModifyDouble("weapon_mod_special_chance_3", c3);
            PropertyManager.ModifyDouble("weapon_mod_special_chance_4", c4);
        }

        private static WorldObject Sword() => new MeleeWeapon(new Weenie
        {
            WeenieClassId = 1001930,
            WeenieType = WeenieType.MeleeWeapon,
            PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Lock Sword" } },
            PropertiesInt = new Dictionary<PropertyInt, int>
            {
                { PropertyInt.ItemType, (int)ItemType.MeleeWeapon },
                { PropertyInt.WeaponSkill, (int)Skill.HeavyWeapons },
                { PropertyInt.ItemWorkmanship, 10 },
                { PropertyInt.EncumbranceVal, 100 },
                { PropertyInt.Value, 500 },
            },
        }, new ObjectGuid(nextGuid++));

        private static void Lock(WorldObject item, WeaponModId id) =>
            DriftLock.Write(item, new DriftLockCandidate(DriftLockFamily.WeaponSpecial, (int)id, 1.0, WeaponModRegistry.Get(id).DisplayName));

        private static string Snapshot(WorldObject sword) =>
            string.Join(";", WeaponModRegistry.AllMods
                .Where(d => sword.GetProperty(d.Record) != null)
                .Select(d => d.Id + "=" + sword.GetProperty(d.Record).Value.ToString("R", CultureInfo.InvariantCulture)));

        private static string RunFive(Func<WorldObject, List<string>> apply)
        {
            ThreadSafeRandom.Reseed(777);

            var sword = Sword();
            WeaponModTinkerSet.ApplySpecial(sword, WeaponModRegistry.Get(WeaponModId.Devastation), 3);
            sword.SetProperty(WeaponModRegistry.Get(WeaponModId.Ambush).Record, 0.5);

            var parts = new List<string>();

            for (var i = 0; i < 5; i++)
            {
                Assert.IsNotNull(apply(sword));
                parts.Add(Snapshot(sword));
            }

            return string.Join(" | ", parts);
        }

        // ---------------- golden: unlocked path unchanged ----------------

        [TestMethod]
        public void ApplyReroll_Unlocked_Seed777_MatchesPreChangeGolden()
        {
            // the golden string was captured at these odds, the code defaults until 2026-12-24
            SetChances(1.00, 0.60, 0.30, 0.10);

            var observed = RunFive(s => WeaponModManager.ApplyReroll(s, WeaponClass.Melee, 10.0));
            Assert.AreEqual("Focus=0.761327302531026 | Devastation=5;Bloodthirst=5;Ambush=0.632975441977836;Heft=0.9173229302825978 | Focus=0.7132413643008291 | Leverage=0.6691141682067486;Recovery=0.6229264428945847 | Bloodthirst=6;Leverage=0.7117933093159429", observed);
        }

        [TestMethod]
        public void ApplySwap_Unlocked_Seed777_MatchesPreChangeGolden()
        {
            var observed = RunFive(s => WeaponModManager.ApplySwap(s, WeaponClass.Melee, 10.0));
            Assert.AreEqual("Devastation=3;Siphon=0.761327302531026 | Focus=0.6184324368920328;Siphon=0.761327302531026 | WeakPoint=3;Siphon=0.761327302531026 | WeakPoint=3;Bloodthirst=5 | WeakPoint=3;Cleanse=0.7132413643008291", observed);
        }

        // ---------------- lock behaviour ----------------

        private static void AssertDistinctAndBounded(WorldObject sword)
        {
            var specials = WeaponModTinkerSet.ReadSpecials(sword);
            Assert.IsTrue(specials.Count >= 1 && specials.Count <= WeaponModRegistry.MaxSpecials, "count " + specials.Count);
            Assert.AreEqual(specials.Count, specials.Select(s => s.Definition.Id).Distinct().Count(), "an id appears twice");
        }

        [TestMethod]
        public void ApplyReroll_LockedTierA_SurvivesOneThousandRerollsUnchanged()
        {
            ThreadSafeRandom.Reseed(20261206);

            var devastation = WeaponModRegistry.Get(WeaponModId.Devastation);
            var sword = Sword();
            WeaponModTinkerSet.ApplySpecial(sword, devastation, 4.0);
            sword.SetProperty(WeaponModRegistry.Get(WeaponModId.Ambush).Record, 0.4);
            Lock(sword, WeaponModId.Devastation);

            var nativeBefore = devastation.ReadNative(sword);

            for (var i = 0; i < 1000; i++)
            {
                Assert.IsNotNull(WeaponModManager.ApplyReroll(sword, WeaponClass.Melee, 10.0));
                Assert.AreEqual(4.0, WeaponModTinkerSet.ReadRecord(sword, devastation), "reroll " + i);
                Assert.AreEqual(nativeBefore, devastation.ReadNative(sword), "native, reroll " + i);
                AssertDistinctAndBounded(sword);
            }
        }

        [TestMethod]
        public void ApplyReroll_LockedTierB_SurvivesOneThousandRerollsUnchanged()
        {
            ThreadSafeRandom.Reseed(20261207);

            var ambush = WeaponModRegistry.Get(WeaponModId.Ambush);
            var sword = Sword();
            sword.SetProperty(ambush.Record, 0.73);
            Lock(sword, WeaponModId.Ambush);

            for (var i = 0; i < 1000; i++)
            {
                Assert.IsNotNull(WeaponModManager.ApplyReroll(sword, WeaponClass.Melee, 10.0));
                Assert.AreEqual(0.73, WeaponModTinkerSet.ReadRecord(sword, ambush), "reroll " + i);
                AssertDistinctAndBounded(sword);
            }
        }

        [TestMethod]
        public void ApplyReroll_LockedAndCountRollsZero_KeepsExactlyTheLockedSpecial()
        {
            SetChances(0, 0, 0, 0);
            ThreadSafeRandom.Reseed(5);

            var sword = Sword();
            WeaponModTinkerSet.ApplySpecial(sword, WeaponModRegistry.Get(WeaponModId.Devastation), 3.0);
            sword.SetProperty(WeaponModRegistry.Get(WeaponModId.Ambush).Record, 0.5);
            Lock(sword, WeaponModId.Ambush);

            var lines = WeaponModManager.ApplyReroll(sword, WeaponClass.Melee, 10.0);

            Assert.IsNotNull(lines);
            Assert.AreEqual(1, WeaponModTinkerSet.SpecialCount(sword));
            Assert.AreEqual(0.5, WeaponModTinkerSet.ReadRecord(sword, WeaponModRegistry.Get(WeaponModId.Ambush)));
        }

        [TestMethod]
        public void ApplyReroll_LockedAndCountRollsFour_HoldsFourIncludingTheLock()
        {
            SetChances(1, 1, 1, 1);
            ThreadSafeRandom.Reseed(6);

            var sword = Sword();
            sword.SetProperty(WeaponModRegistry.Get(WeaponModId.Ambush).Record, 0.5);
            Lock(sword, WeaponModId.Ambush);

            for (var i = 0; i < 50; i++)
            {
                Assert.IsNotNull(WeaponModManager.ApplyReroll(sword, WeaponClass.Melee, 10.0));
                Assert.AreEqual(4, WeaponModTinkerSet.SpecialCount(sword), "reroll " + i);
                Assert.AreEqual(0.5, WeaponModTinkerSet.ReadRecord(sword, WeaponModRegistry.Get(WeaponModId.Ambush)));
            }
        }

        [TestMethod]
        public void ApplyReroll_Locked_FirstLineNamesTheKeptSpecial()
        {
            ThreadSafeRandom.Reseed(8);

            var sword = Sword();
            sword.SetProperty(WeaponModRegistry.Get(WeaponModId.Ambush).Record, 0.5);
            Lock(sword, WeaponModId.Ambush);

            var lines = WeaponModManager.ApplyReroll(sword, WeaponClass.Melee, 10.0);

            Assert.AreEqual("The Drift Lock holds Ambush in place.", lines[0]);
        }

        [TestMethod]
        public void ApplySwap_Locked_NeverRemovesTheLockedSpecialInOneThousandSwaps()
        {
            ThreadSafeRandom.Reseed(20261208);

            var ambush = WeaponModRegistry.Get(WeaponModId.Ambush);
            var sword = Sword();
            WeaponModTinkerSet.ApplySpecial(sword, WeaponModRegistry.Get(WeaponModId.Devastation), 3.0);
            WeaponModTinkerSet.ApplySpecial(sword, WeaponModRegistry.Get(WeaponModId.WeakPoint), 3.0);
            sword.SetProperty(ambush.Record, 0.61);
            Lock(sword, WeaponModId.Ambush);

            Assert.AreEqual(3, WeaponModTinkerSet.SpecialCount(sword));

            for (var i = 0; i < 1000; i++)
            {
                Assert.IsNotNull(WeaponModManager.ApplySwap(sword, WeaponClass.Melee, 10.0));
                Assert.AreEqual(0.61, WeaponModTinkerSet.ReadRecord(sword, ambush), "swap " + i);
                Assert.AreEqual(3, WeaponModTinkerSet.SpecialCount(sword), "swap " + i);
            }
        }

        [TestMethod]
        public void Swap_OnlyTheLockedSpecialHeld_RefusesBeforeAnyChange()
        {
            var sword = Sword();
            sword.SetProperty(WeaponModRegistry.Get(WeaponModId.Ambush).Record, 0.5);
            Lock(sword, WeaponModId.Ambush);

            var before = Snapshot(sword);

            Assert.IsTrue(WeaponModManager.IsOnlyLockedSpecial(sword));
            Assert.AreEqual(WeaponModManager.WeaponModRefusal.OnlyLockedSpecial, WeaponModManager.ResolveRefusal(WeaponModManager.WeaponModAction.Swap, sword));
            Assert.IsFalse(WeaponModManager.CanApply(sword, WeaponClass.Melee, WeaponModManager.WeaponModAction.Swap));
            Assert.AreEqual("The only modifier on your Lock Sword is locked. The Amethyst has nothing to change.",
                WeaponModManager.TargetStateRefusal("Amethyst", sword, WeaponModManager.WeaponModAction.Swap));

            Assert.AreEqual(WeaponModManager.WeaponModRefusal.None, WeaponModManager.ResolveRefusal(WeaponModManager.WeaponModAction.Reroll, sword));
            Assert.IsTrue(WeaponModManager.CanApply(sword, WeaponClass.Melee, WeaponModManager.WeaponModAction.Reroll));
            Assert.AreEqual(before, Snapshot(sword));
        }

        [TestMethod]
        public void Swap_LockedWithAnotherSpecialHeld_IsAllowed()
        {
            var sword = Sword();
            WeaponModTinkerSet.ApplySpecial(sword, WeaponModRegistry.Get(WeaponModId.Devastation), 3.0);
            sword.SetProperty(WeaponModRegistry.Get(WeaponModId.Ambush).Record, 0.5);
            Lock(sword, WeaponModId.Ambush);

            Assert.IsFalse(WeaponModManager.IsOnlyLockedSpecial(sword));
            Assert.AreEqual(WeaponModManager.WeaponModRefusal.None, WeaponModManager.ResolveRefusal(WeaponModManager.WeaponModAction.Swap, sword));
        }

        // ---------------- Paragon isolation ----------------

        [TestMethod]
        public void RerollAndSwap_LockedSpecialWithParagonGems_LeaveTheParagonStateAndTheLockUntouched()
        {
            ThreadSafeRandom.Reseed(99);

            var devastation = WeaponModRegistry.Get(WeaponModId.Devastation);
            var sword = Sword();
            WeaponModTinkerSet.ApplySpecial(sword, devastation, 4.0);
            WeaponModTinkerSet.ApplySpecial(sword, WeaponModRegistry.Get(WeaponModId.WeakPoint), 3.0);
            Lock(sword, WeaponModId.Devastation);

            var gems = new[] { WeaponModId.Devastation, WeaponModId.Ambush };

            for (var i = 0; i < gems.Length; i++)
                sword.SetProperty(ParagonModRegistry.Slots[i], (int)gems[i]);

            sword.SetProperty(PropertyInt.ParagonModTokensSpent, 120);

            void AssertParagonUnchanged(string after)
            {
                for (var i = 0; i < gems.Length; i++)
                    Assert.AreEqual((int)gems[i], sword.GetProperty(ParagonModRegistry.Slots[i]), after + " slot " + i);

                for (var i = gems.Length; i < ParagonModRegistry.Slots.Length; i++)
                    Assert.IsNull(sword.GetProperty(ParagonModRegistry.Slots[i]), after + " slot " + i);

                Assert.AreEqual(120, sword.GetProperty(PropertyInt.ParagonModTokensSpent), after + " tokens");
                Assert.AreEqual(4.0, WeaponModTinkerSet.ReadRecord(sword, devastation), after + " locked record");
            }

            Assert.IsNotNull(WeaponModManager.ApplyReroll(sword, WeaponClass.Melee, 10.0));
            AssertParagonUnchanged("reroll");

            Assert.IsNotNull(WeaponModManager.ApplySwap(sword, WeaponClass.Melee, 10.0));
            AssertParagonUnchanged("swap");
        }

        // ---------------- damage guarantee ----------------

        private static int NonLockedDamageFirstDrawCount(WeaponModId lockedId, bool guarantee)
        {
            PropertyManager.ModifyBool("weapon_mod_guarantee_damage_special", guarantee);
            SetChances(1, 0, 0, 0);

            var locked = WeaponModRegistry.Get(lockedId);
            var utilityDrawn = 0;
            ThreadSafeRandom.Reseed(31337);

            for (var i = 0; i < 400; i++)
            {
                var sword = Sword();
                sword.SetProperty(locked.Record, 0.5);
                Lock(sword, lockedId);

                // chance_1 = 1, chance_2 = 0: count is 1, so the lock is the whole set
                // raise to 2 so exactly one non-locked draw happens
                PropertyManager.ModifyDouble("weapon_mod_special_chance_2", 1.0);

                Assert.IsNotNull(WeaponModManager.ApplyReroll(sword, WeaponClass.Melee, 10.0));

                var other = WeaponModTinkerSet.ReadSpecials(sword).Single(s => s.Definition.Id != lockedId).Definition;

                if (!other.AffectsSingleTargetDamage)
                    utilityDrawn++;

                PropertyManager.ModifyDouble("weapon_mod_special_chance_2", 0.0);
            }

            return utilityDrawn;
        }

        [TestMethod]
        public void ApplyReroll_LockedDamageSpecial_SatisfiesTheGuarantee_SoTheOtherDrawIsNotForcedToDamage()
        {
            Assert.IsTrue(WeaponModRegistry.Get(WeaponModId.Devastation).AffectsSingleTargetDamage);

            Assert.IsTrue(NonLockedDamageFirstDrawCount(WeaponModId.Devastation, true) > 0,
                "with a locked damage special the guarantee must not force the other draw to damage");
        }

        [TestMethod]
        public void ApplyReroll_LockedUtilitySpecial_KeepsForcingTheFirstDrawToDamage()
        {
            Assert.IsFalse(WeaponModRegistry.Get(WeaponModId.Siphon).AffectsSingleTargetDamage);

            Assert.AreEqual(0, NonLockedDamageFirstDrawCount(WeaponModId.Siphon, true),
                "with a locked utility special the first non-locked draw is still a damage special");
            Assert.IsTrue(NonLockedDamageFirstDrawCount(WeaponModId.Siphon, false) > 0, "control: guarantee off draws utility specials");
        }
    }
}
