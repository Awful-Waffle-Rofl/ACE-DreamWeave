using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Common;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity;
using ACE.Server.EquipmentMods;
using ACE.Server.Managers;
using ACE.Server.SalvageRoller;
using ACE.Server.WeaponMods;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// The Salvage Roller honouring a Drift Lock (Task 7). The invariant under test: no candidate the roller produces
    /// changes the locked modifier or clears PropertyInt 9112/9113, and writing a candidate back with ApplyDiff (the take
    /// step) leaves the lock intact. A chain that reaches the lock part-way repeats the unchanged state rather than
    /// throwing the whole batch away.
    /// </summary>
    [TestClass]
    public class SalvageRollerDriftLockTests
    {
        private static uint nextGuid = 0x7D4D0000;   // static guid range, clear of the other Salvage Roller test classes
        private static uint nextWcid = 993700;

        private Func<int, int> savedGreenJadeNext;

        [ClassInitialize]
        public static void ClassSetup(TestContext context)
        {
            DefaultPropertyManager.LoadDefaultProperties();
        }

        private static readonly string[] DoubleKeys =
        {
            "weapon_mod_special_chance_1",
            "weapon_mod_special_chance_2",
            "weapon_mod_special_chance_3",
            "weapon_mod_special_chance_4",
            "weapon_mod_magnitude_scale",
            "equipment_mod_potency_scale",
        };

        private static readonly string[] BoolKeys =
        {
            "weapon_mod_guarantee_damage_special",
            "allow_combat_mode_crafting",
            "serpentine_reroll_enabled",
        };

        [TestInitialize]
        public void Setup()
        {
            JewelryAspectTestKit.Seed();

            Assert.IsTrue(PropertyManager.ModifyBool("weapon_mods_enabled", true));
            Assert.IsTrue(PropertyManager.ModifyBool("equipment_mods_enabled", true));

            foreach (var key in DoubleKeys)
                Assert.IsTrue(PropertyManager.ModifyDouble(key, DefaultPropertyManager.DefaultDoubleProperties[key].Item), key);

            foreach (var key in BoolKeys)
                Assert.IsTrue(PropertyManager.ModifyBool(key, DefaultPropertyManager.DefaultBooleanProperties[key].Item), key);

            savedGreenJadeNext = SalvageRollerEngine.GreenJadeNext;
        }

        [TestCleanup]
        public void Cleanup()
        {
            SalvageRollerEngine.GreenJadeNext = savedGreenJadeNext;

            foreach (var key in new[] { "weapon_mods_enabled", "equipment_mods_enabled" }.Concat(BoolKeys))
                PropertyManager.ModifyBool(key, DefaultPropertyManager.DefaultBooleanProperties[key].Item);

            foreach (var key in DoubleKeys)
                PropertyManager.ModifyDouble(key, DefaultPropertyManager.DefaultDoubleProperties[key].Item);

            JewelryAspectTestKit.Restore();
        }

        // ---------------- fixtures ----------------

        private static WorldObject Weapon()
        {
            var weenie = new Weenie
            {
                WeenieClassId = nextWcid++,
                WeenieType = WeenieType.Clothing,
                PropertiesInt = new Dictionary<PropertyInt, int>
                {
                    { PropertyInt.ItemType, (int)ItemType.MeleeWeapon },
                    { PropertyInt.CombatUse, (int)CombatUse.Melee },
                    { PropertyInt.ItemWorkmanship, 10 },
                },
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Locked Sword" } },
            };

            return new Clothing(weenie, new ObjectGuid(nextGuid++));
        }

        /// <summary>A weapon holding the given specials at a fixed fraction, the first of which carries the Drift Lock.</summary>
        private static WorldObject LockedWeapon(WeaponModId locked, params WeaponModId[] others)
        {
            var sword = Weapon();

            WeaponModTinkerSet.ApplySpecialAtFraction(sword, WeaponModRegistry.Get(locked), 0.8, 1.0);

            foreach (var id in others)
                WeaponModTinkerSet.ApplySpecialAtFraction(sword, WeaponModRegistry.Get(id), 0.5, 1.0);

            DriftLock.Write(sword, new DriftLockCandidate(DriftLockFamily.WeaponSpecial, (int)locked, 1.0, WeaponModRegistry.Get(locked).DisplayName));

            Assert.IsNotNull(DriftLock.LockedWeaponSpecial(sword), "precondition: the lock is on a held special");

            return sword;
        }

        private static WorldObject LockedArmor(EquipmentModId locked, int capacity, params EquipmentModId[] others)
        {
            var weenie = new Weenie
            {
                WeenieClassId = nextWcid++,
                WeenieType = WeenieType.Clothing,
                PropertiesInt = new Dictionary<PropertyInt, int>
                {
                    { PropertyInt.ValidLocations, (int)EquipMask.ChestArmor },
                    { PropertyInt.ItemType, (int)ItemType.Armor },
                    { PropertyInt.ItemWorkmanship, 10 },
                    { PropertyInt.GearModCapacity, capacity },
                },
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Locked Hauberk" } },
            };

            var plate = new Clothing(weenie, new ObjectGuid(nextGuid++));

            EquipmentModManager.StampOriginalGearRatings(plate);

            plate.SetProperty(EquipmentModRegistry.Get(locked).Property, 0.9);

            foreach (var id in others)
                plate.SetProperty(EquipmentModRegistry.Get(id).Property, 0.4);

            plate.SetProperty(PropertyInt.DriftLockFamily, (int)DriftLockFamily.ArmorMod);
            plate.SetProperty(PropertyInt.DriftLockModId, (int)locked);

            Assert.IsNotNull(DriftLock.LockedArmorMod(plate), "precondition: the lock is on a held armor mod");

            return plate;
        }

        private static WorldObject LockedRing(int attack, int defense, int utility, AspectType locked)
        {
            var ring = JewelryAspectApplicatorTests.Jewelry("Locked Ring", EquipMask.FingerWearLeft | EquipMask.FingerWearRight, attack, defense, utility);

            ring.SetProperty(PropertyInt.DriftLockFamily, (int)DriftLockFamily.JewelryAspect);
            ring.SetProperty(PropertyInt.DriftLockModId, (int)locked);

            return ring;
        }

        private static string Json(SalvageRollerDiff diff) => JsonSerializer.Serialize(diff, SalvageRollerPayload.Options);

        private static void AssertLockKeysNeverInDiff(SalvageRollerCandidate candidate, params int[] lockedFloatKeys)
        {
            Assert.IsFalse(candidate.Diff.Ints.ContainsKey((int)PropertyInt.DriftLockFamily), $"candidate {candidate.Seq}: diff touches DriftLockFamily (9112)");
            Assert.IsFalse(candidate.Diff.Ints.ContainsKey((int)PropertyInt.DriftLockModId), $"candidate {candidate.Seq}: diff touches DriftLockModId (9113)");

            foreach (var key in lockedFloatKeys)
                Assert.IsFalse(candidate.Diff.Floats.ContainsKey(key), $"candidate {candidate.Seq}: diff touches the locked record {key}");
        }

        /// <summary>
        /// The write-back the take step runs: the diff onto a fresh scratch copy of the original. The lock ints must
        /// survive with their original values, and the locked record must read back exactly as it was.
        /// </summary>
        private static WorldObject WriteBack(WorldObject original, SalvageRollerCandidate candidate)
        {
            var copy = SalvageRollerEngine.NewScratchCopy(DuoGemSnapshot.Capture(original));
            SalvageRollerEngine.ApplyDiff(copy, candidate.Diff);

            Assert.IsTrue(DriftLock.HasLock(copy), $"candidate {candidate.Seq}: the write-back lost the lock");
            Assert.AreEqual(original.GetProperty(PropertyInt.DriftLockFamily), copy.GetProperty(PropertyInt.DriftLockFamily), $"candidate {candidate.Seq}: 9112");
            Assert.AreEqual(original.GetProperty(PropertyInt.DriftLockModId), copy.GetProperty(PropertyInt.DriftLockModId), $"candidate {candidate.Seq}: 9113");

            return copy;
        }

        // ---------------- Tourmaline ----------------

        [TestMethod]
        public void Tourmaline_LockedWeapon_EveryOneOfOneHundredCandidatesKeepsTheLock()
        {
            ThreadSafeRandom.Reseed(20261206);

            var sword = LockedWeapon(WeaponModId.Devastation, WeaponModId.Ambush);
            var lockedDef = DriftLock.LockedWeaponSpecial(sword);
            var lockedRecord = sword.GetProperty(lockedDef.Record).Value;

            var candidates = SalvageRollerEngine.Roll(sword, SalvageRollerAction.TourmalineReroll, 100);

            Assert.AreEqual(100, candidates.Count);
            Assert.IsTrue(candidates.Any(c => !c.Diff.IsEmpty), "precondition: the rolls changed something, so the assertions below discriminate");

            foreach (var candidate in candidates)
            {
                AssertLockKeysNeverInDiff(candidate, (int)lockedDef.Record);

                var written = WriteBack(sword, candidate);

                Assert.AreEqual(lockedRecord, written.GetProperty(lockedDef.Record), $"candidate {candidate.Seq}: the locked record changed");
                Assert.AreEqual(lockedDef.Id, DriftLock.LockedWeaponSpecial(written)?.Id, $"candidate {candidate.Seq}: the lock no longer resolves to the same special");
            }
        }

        // ---------------- Amethyst ----------------

        [TestMethod]
        public void Amethyst_LockedWeapon_ChainOfOneHundredKeepsTheLock()
        {
            ThreadSafeRandom.Reseed(20261206);

            var sword = LockedWeapon(WeaponModId.Ambush, WeaponModId.Quickening);
            var lockedDef = DriftLock.LockedWeaponSpecial(sword);
            var lockedRecord = sword.GetProperty(lockedDef.Record).Value;

            var candidates = SalvageRollerEngine.Roll(sword, SalvageRollerAction.AmethystSwap, 100);

            Assert.AreEqual(100, candidates.Count);

            foreach (var candidate in candidates)
            {
                AssertLockKeysNeverInDiff(candidate, (int)lockedDef.Record);

                var written = WriteBack(sword, candidate);

                Assert.AreEqual(lockedRecord, written.GetProperty(lockedDef.Record), $"candidate {candidate.Seq}: the locked record changed");
                Assert.AreEqual(lockedDef.Id, DriftLock.LockedWeaponSpecial(written)?.Id, $"candidate {candidate.Seq}: the lock no longer resolves to the same special");
            }
        }

        [TestMethod]
        public void AmethystChain_ReachingOnlyTheLockedSpecial_RepeatsTheUnchangedStateAndWritesBackTheSameWeapon()
        {
            // Muting the magnitude scale to 0 makes every Tier A draw dead, so the single removable special is swapped
            // away on swap 1 and nothing replaces it: from swap 2 on the weapon holds only the locked special.
            PropertyManager.ModifyDouble("weapon_mod_magnitude_scale", 0.0);
            ThreadSafeRandom.Reseed(20261206);

            var sword = LockedWeapon(WeaponModId.Ambush, WeaponModId.Devastation);
            var lockedDef = DriftLock.LockedWeaponSpecial(sword);

            var states = new Dictionary<int, bool>();
            var candidates = SalvageRollerEngine.Roll(sword, SalvageRollerAction.AmethystSwap, 10, (seq, copy) => states[seq] = WeaponModManager.IsOnlyLockedSpecial(copy));

            Assert.AreEqual(10, candidates.Count);

            var firstOnlyLocked = states.Where(kvp => kvp.Value).Select(kvp => kvp.Key).DefaultIfEmpty(0).Min();
            Assert.IsTrue(firstOnlyLocked > 0 && firstOnlyLocked < 10, $"precondition: the chain must reach the lock part-way (first only-locked state at {firstOnlyLocked})");

            for (var seq = firstOnlyLocked + 1; seq <= 10; seq++)
                Assert.AreEqual(Json(candidates[firstOnlyLocked - 1].Diff), Json(candidates[seq - 1].Diff), $"candidate {seq} repeats the unchanged state of candidate {firstOnlyLocked}");

            foreach (var candidate in candidates)
            {
                AssertLockKeysNeverInDiff(candidate, (int)lockedDef.Record);
                WriteBack(sword, candidate);
            }
        }

        [TestMethod]
        public void AmethystChain_WithAMutedScale_NeverThrowsOnALockedWeapon()
        {
            PropertyManager.ModifyDouble("weapon_mod_magnitude_scale", 0.0);
            ThreadSafeRandom.Reseed(20261206);

            var sword = LockedWeapon(WeaponModId.Ambush, WeaponModId.Quickening);

            var candidates = SalvageRollerEngine.Roll(sword, SalvageRollerAction.AmethystSwap, 20);

            Assert.AreEqual(20, candidates.Count);
            Assert.IsTrue(candidates.All(c => !c.Diff.Ints.ContainsKey((int)PropertyInt.DriftLockFamily) && !c.Diff.Ints.ContainsKey((int)PropertyInt.DriftLockModId)));
        }

        [TestMethod]
        public void AmethystChain_StartingOnTheOnlyLockedSpecial_StillThrowsAtSwapOne()
        {
            // The part-way repeat starts after swap 1: a batch that starts at swap 1 in a state CanApply refuses is
            // still an abort, because eligibility should never have accepted it.
            var sword = LockedWeapon(WeaponModId.Ambush);

            Assert.ThrowsExactly<InvalidOperationException>(() => SalvageRollerEngine.Roll(sword, SalvageRollerAction.AmethystSwap, 3));
        }

        // ---------------- Obsidian ----------------

        [TestMethod]
        public void Obsidian_LockedArmor_EveryCandidateKeepsTheLockedMod()
        {
            ThreadSafeRandom.Reseed(20261206);

            var plate = LockedArmor(EquipmentModId.Deadeye, 3, EquipmentModId.EagleEye);
            var lockedDef = DriftLock.LockedArmorMod(plate);
            var lockedValue = plate.GetProperty(lockedDef.Property).Value;

            var candidates = SalvageRollerEngine.Roll(plate, SalvageRollerAction.ObsidianReroll, 50);

            Assert.AreEqual(50, candidates.Count);
            Assert.IsTrue(candidates.Any(c => !c.Diff.IsEmpty), "precondition: the rolls changed something");

            foreach (var candidate in candidates)
            {
                AssertLockKeysNeverInDiff(candidate, (int)lockedDef.Property);

                var written = WriteBack(plate, candidate);

                Assert.AreEqual(lockedValue, written.GetProperty(lockedDef.Property), $"candidate {candidate.Seq}: the locked mod changed");
                Assert.AreEqual(lockedDef.Id, DriftLock.LockedArmorMod(written)?.Id, $"candidate {candidate.Seq}: the lock no longer resolves to the same mod");
                Assert.AreEqual(3, EquipmentModManager.GetModCount(written), $"candidate {candidate.Seq}: the mod count");
            }
        }

        // ---------------- Green Jade ----------------

        [TestMethod]
        public void GreenJadeChain_ReachingTenOfTheLockedType_RepeatsTheFinalStateInsteadOfThrowing()
        {
            // A9 D1 U0, Attack locked. Draw 0 throughout: step 1 takes the only non-locked slot (Defense) and the
            // second draw lands it on Attack, so the piece is A10 after one step; steps 2-5 have nothing to move.
            SalvageRollerEngine.GreenJadeNext = n => 0;

            var ring = LockedRing(9, 1, 0, AspectType.Attack);

            var candidates = SalvageRollerEngine.Roll(ring, SalvageRollerAction.GreenJadeSwap, 5);

            Assert.AreEqual(5, candidates.Count);

            var counts = JewelryAspectMath.ReadCounts(WriteBack(ring, candidates[0]));
            Assert.AreEqual(new AspectCounts(10, 0, 0), counts, "step 1 moved Defense to Attack");

            for (var i = 1; i < 5; i++)
                Assert.AreEqual(Json(candidates[0].Diff), Json(candidates[i].Diff), $"candidate {i + 1} repeats the final state");

            foreach (var candidate in candidates)
            {
                AssertLockKeysNeverInDiff(candidate);
                Assert.AreEqual(new AspectCounts(10, 0, 0), JewelryAspectMath.ReadCounts(WriteBack(ring, candidate)));
                Assert.AreEqual(AspectType.Attack, DriftLock.LockedAspect(WriteBack(ring, candidate)));
            }
        }

        [TestMethod]
        public void GreenJadeChain_LockedType_NeverLosesASlotInOneHundredStepsOnARandomDraw()
        {
            ThreadSafeRandom.Reseed(20261206);

            var ring = LockedRing(5, 3, 2, AspectType.Attack);

            var candidates = SalvageRollerEngine.Roll(ring, SalvageRollerAction.GreenJadeSwap, 100);

            var previous = 5;

            foreach (var candidate in candidates)
            {
                AssertLockKeysNeverInDiff(candidate);

                var attack = JewelryAspectMath.ReadCounts(WriteBack(ring, candidate)).Attack;

                Assert.IsTrue(attack >= previous, $"candidate {candidate.Seq}: the locked type fell from {previous} to {attack}");
                previous = attack;
            }
        }

        // ---------------- eligibility ----------------

        [TestMethod]
        public void Eligibility_AmethystOnOnlyTheLockedSpecial_Refuses()
        {
            var sword = LockedWeapon(WeaponModId.Ambush);

            var refusal = SalvageRollerEligibility.TargetStateRefusal(SalvageRollerAction.AmethystSwap, "Amethyst Hammer", sword, out _);

            Assert.IsNotNull(refusal);
            StringAssert.Contains(refusal, "locked");
        }

        [TestMethod]
        public void Eligibility_AmethystWithAnotherSpecialBesideTheLock_Accepts()
        {
            var sword = LockedWeapon(WeaponModId.Ambush, WeaponModId.Quickening);

            Assert.IsNull(SalvageRollerEligibility.TargetStateRefusal(SalvageRollerAction.AmethystSwap, "Amethyst Hammer", sword, out _));
        }

        [TestMethod]
        public void Eligibility_GreenJadeAllTenLocked_Refuses()
        {
            var ring = LockedRing(10, 0, 0, AspectType.Attack);

            Assert.IsNotNull(SalvageRollerEligibility.TargetStateRefusal(SalvageRollerAction.GreenJadeSwap, "Green Jade Hammer", ring, out _));
        }

        [TestMethod]
        public void Eligibility_ObsidianCapacityOneLocked_Refuses()
        {
            var plate = LockedArmor(EquipmentModId.Deadeye, 1);

            Assert.IsNotNull(SalvageRollerEligibility.TargetStateRefusal(SalvageRollerAction.ObsidianReroll, "Obsidian Hammer", plate, out _));
        }
    }
}
