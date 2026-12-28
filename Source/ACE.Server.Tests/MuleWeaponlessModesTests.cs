using System;
using System.Collections.Generic;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity.Enum;
using ACE.Entity.Models;
using ACE.Server.CombatSimulator;
using ACE.Server.Entity.AccountVault;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// MuleKitBuilder.WeaponlessModes: a weaponless mule whose body parts deal more than one damage type is priced as one melee mode per type, each
    /// weighted by the share of hits that draw it (MuleFormCombat.BodyTypeShares, the draw the book's element reads too), so a Vulnerability of the type
    /// the mule really strikes with multiplies those hits in the sim.
    /// </summary>
    [TestClass]
    public class MuleWeaponlessModesTests
    {
        private const uint Account = 9741;
        private const MotionCommand HookedPunch = MotionCommand.AttackHigh1;
        private const MotionCommand UnhookedKick = MotionCommand.AttackLow1;

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            FightingMuleTestKit.EnsureReady();
            ACE.Server.Managers.DefaultPropertyManager.LoadDefaultProperties();
        }

        private Func<FightingMule, MotionCommand, uint?> oldHook;

        [TestInitialize]
        public void Setup()
        {
            oldHook = MuleKitBuilder.HookPartOf;

            // the punch is hooked to the head; the kick has no hook (a uniform draw)
            MuleKitBuilder.HookPartOf = (_, command) => command == HookedPunch ? (uint?)(uint)CombatBodyPart.Head : null;
        }

        [TestCleanup]
        public void Cleanup()
        {
            MuleKitBuilder.HookPartOf = oldHook;
            FightingMule.ResetSeams();
        }

        private static IDictionary<CombatBodyPart, PropertiesBodyPart> Body(DamageType head, DamageType rest) => new Dictionary<CombatBodyPart, PropertiesBodyPart>
        {
            [CombatBodyPart.Head] = new PropertiesBodyPart { DType = head, DVal = 10, DVar = 0.5f },
            [CombatBodyPart.Chest] = new PropertiesBodyPart { DType = rest, DVal = 30, DVar = 0.5f },
            [CombatBodyPart.UpperArm] = new PropertiesBodyPart { DType = rest, DVal = 30, DVar = 0.5f },
            [CombatBodyPart.UpperLeg] = new PropertiesBodyPart { DType = rest, DVal = 30, DVar = 0.5f },
        };

        private static FightingMule MuleWith(IDictionary<CombatBodyPart, PropertiesBodyPart> parts)
        {
            var mule = FightingMuleTestKit.MuleOf(FightingMuleTestKit.BarePlayer(Account));
            mule.Biota.PropertiesBodyPart = parts;
            return mule;
        }

        private static DuelAttackCycle Cycle(MotionCommand command, double weight) => new DuelAttackCycle
        {
            Command = command,
            Weight = weight,
            AnimSeconds = 1.5,
            StrikeFractions = new[] { 0.4 },
        };

        [TestMethod]
        public void A_mixed_type_body_splits_into_one_mode_per_type_weighted_by_the_hook_draw()
        {
            var parts = Body(DamageType.Pierce, DamageType.Bludgeon);
            var mule = MuleWith(parts);
            var cycles = new[] { Cycle(HookedPunch, 1.0), Cycle(UnhookedKick, 1.0) };

            var modes = MuleKitBuilder.WeaponlessModes(mule, MuleModeKind.Melee, 0.8, cycles, 1.0);

            Assert.IsNotNull(modes);
            CollectionAssert.AreEqual(new[] { DamageType.Pierce, DamageType.Bludgeon }, modes.Select(m => m.Spec.DamageType).ToArray(), "one mode per type, in the enum order (Pierce 2, Bludgeon 4)");
            Assert.AreEqual(0.8, modes.Sum(m => m.Mix), 1e-9, "the shares of the mode add up to the mode's share");

            // the punch is hooked to the Pierce head: Pierce 1.0 + a quarter of the kick's uniform draw; Bludgeon the other three quarters of it
            var expected = MuleFormCombat.BodyTypeShares(new[] { (1.0, (uint?)(uint)CombatBodyPart.Head), (1.0, (uint?)null) }, parts);
            var total = expected.Values.Sum(v => v.Weight);

            Assert.AreEqual(1.0, total / 2.0, 1e-9);

            foreach (var mode in modes)
            {
                Assert.AreEqual(expected[mode.Spec.DamageType].Weight / total, mode.Mix / 0.8, 1e-9, $"{mode.Name} follows BodyTypeShares");
                Assert.AreEqual(expected[mode.Spec.DamageType].Weight, mode.Cycles.Sum(c => c.Weight), 1e-9, $"{mode.Name}: the cycles carry the type's weight");
                Assert.AreEqual(MuleModeKind.Melee, mode.Kind);
                Assert.AreEqual(1.0, mode.RecoveryMax);
            }

            var pierce = modes.Single(m => m.Spec.DamageType == DamageType.Pierce);
            var bludgeon = modes.Single(m => m.Spec.DamageType == DamageType.Bludgeon);

            Assert.AreEqual(0.5, pierce.Mix, 1e-9, "(1.0 + 0.25) of 2.0 swings, of 0.8");
            Assert.AreEqual(0.3, bludgeon.Mix, 1e-9);
            Assert.AreEqual(10.0, pierce.Spec.BaseDamageMax, 1e-4, "priced from the parts that deal Pierce: the head");
            Assert.AreEqual(30.0, bludgeon.Spec.BaseDamageMax, 1e-4, "and from the three Bludgeon parts");
            Assert.AreEqual(15.0, bludgeon.Spec.BaseDamageMin, 1e-4, "the variance of the same parts");
        }

        [TestMethod]
        public void A_body_of_one_type_keeps_its_single_mode_and_a_part_of_two_types_splits_in_half()
        {
            var plain = MuleWith(Body(DamageType.Bludgeon, DamageType.Bludgeon));

            Assert.IsNull(MuleKitBuilder.WeaponlessModes(plain, MuleModeKind.Melee, 1.0, new[] { Cycle(HookedPunch, 1.0) }, 1.0));

            var twin = MuleWith(new Dictionary<CombatBodyPart, PropertiesBodyPart>
            {
                [CombatBodyPart.Head] = new PropertiesBodyPart { DType = DamageType.Slash | DamageType.Fire, DVal = 20, DVar = 0.5f },
            });

            var modes = MuleKitBuilder.WeaponlessModes(twin, MuleModeKind.Melee, 1.0, new[] { Cycle(UnhookedKick, 1.0) }, 1.0);

            Assert.IsNotNull(modes);
            Assert.AreEqual(2, modes.Count);
            Assert.IsTrue(modes.All(m => Math.Abs(m.Mix - 0.5) < 1e-9), "the engine rolls one of the part's types for each hit");
        }
    }
}
