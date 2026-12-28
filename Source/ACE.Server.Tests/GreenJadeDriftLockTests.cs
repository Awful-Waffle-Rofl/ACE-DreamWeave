using System;
using System.Collections.Generic;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Server.Entity;
using ACE.Server.Managers;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>Task 6: Green Jade honours a Drift Lock. A locked aspect type can gain slots but never loses one.</summary>
    [TestClass]
    public class GreenJadeDriftLockTests
    {
        [ClassInitialize]
        public static void TestSetup(TestContext context)
        {
            DefaultPropertyManager.LoadDefaultProperties();
        }

        [TestInitialize]
        public void SeedTunables() => JewelryAspectTestKit.Seed();

        [TestCleanup]
        public void RestoreTunables() => JewelryAspectTestKit.Restore();

        private static WorldObject Piece(int a, int d, int u, AspectType? locked)
        {
            var ring = JewelryAspectApplicatorTests.Jewelry("Test Ring", EquipMask.FingerWearLeft | EquipMask.FingerWearRight, a, d, u);

            if (locked.HasValue)
            {
                ring.SetProperty(PropertyInt.DriftLockFamily, (int)DriftLockFamily.JewelryAspect);
                ring.SetProperty(PropertyInt.DriftLockModId, (int)locked.Value);
            }

            return ring;
        }

        [TestMethod]
        public void Swap_NullLock_MatchesTheLegacySwapForOneThousandScriptedDraws()
        {
            var legacyRng = new Random(5);
            var newRng = new Random(5);
            var legacy = new AspectCounts(4, 3, 3);
            var current = legacy;

            for (var i = 0; i < 1000; i++)
            {
                legacy = JewelryAspectMath.Swap(legacy, legacyRng.Next, out var f1, out var t1);
                current = JewelryAspectMath.Swap(current, newRng.Next, null, out var f2, out var t2);

                Assert.AreEqual(f1, f2, $"from at step {i}");
                Assert.AreEqual(t1, t2, $"to at step {i}");
                Assert.AreEqual(legacy.Attack, current.Attack);
                Assert.AreEqual(legacy.Defense, current.Defense);
                Assert.AreEqual(legacy.Utility, current.Utility);
            }
        }

        [TestMethod]
        public void ApplyStep_LockedAttack_AttackCountNeverFallsInOneThousandSteps()
        {
            var piece = Piece(6, 2, 2, AspectType.Attack);
            var rng = new Random(11);
            var previous = 6;
            var realSwaps = 0;

            for (var i = 0; i < 1000; i++)
            {
                var counts = GreenJadeManager.ApplyStep(piece, rng.Next, out _, out var from, out var to);

                if (from != to)
                    realSwaps++;

                Assert.IsTrue(counts.Attack >= previous, $"Attack fell at step {i}");
                Assert.AreEqual(10, counts.Total);
                previous = counts.Attack;

                if (counts.Attack == 10)
                {
                    piece = Piece(6, 2, 2, AspectType.Attack);
                    previous = 6;
                }
            }

            Assert.IsTrue(realSwaps >= 900, $"only {realSwaps} real swaps ran");
        }

        [TestMethod]
        public void Swap_LockedType_ScriptedDrawsPinTheWeightingAndTheDestination()
        {
            var cases = new[]
            {
                (pick: 0, other: 0, from: AspectType.Defense, to: AspectType.Attack),
                (pick: 1, other: 1, from: AspectType.Defense, to: AspectType.Utility),
                (pick: 2, other: 0, from: AspectType.Defense, to: AspectType.Attack),
                (pick: 3, other: 1, from: AspectType.Utility, to: AspectType.Defense),
                (pick: 4, other: 0, from: AspectType.Utility, to: AspectType.Attack),
                (pick: 5, other: 1, from: AspectType.Utility, to: AspectType.Defense),
            };

            foreach (var c in cases)
            {
                var spans = new List<int>();
                var script = new Queue<int>(new[] { c.pick, c.other });

                var counts = JewelryAspectMath.Swap(new AspectCounts(4, 3, 3), n => { spans.Add(n); return script.Dequeue(); }, AspectType.Attack, out var from, out var to);

                CollectionAssert.AreEqual(new[] { 6, 2 }, spans);
                Assert.AreEqual(c.from, from, $"pick {c.pick}");
                Assert.AreEqual(c.to, to, $"pick {c.pick} other {c.other}");
                Assert.AreEqual(10, counts.Total);
            }
        }

        [TestMethod]
        public void Swap_LockedType_NeverIsTheFromType()
        {
            var rng = new Random(3);

            for (var i = 0; i < 10000; i++)
            {
                JewelryAspectMath.Swap(new AspectCounts(4, 3, 3), rng.Next, AspectType.Attack, out var from, out _);

                Assert.AreNotEqual(AspectType.Attack, from);
            }
        }

        [TestMethod]
        public void Swap_LockedType_CanBeTheToType()
        {
            var rng = new Random(3);
            var seen = false;

            for (var i = 0; i < 1000 && !seen; i++)
            {
                JewelryAspectMath.Swap(new AspectCounts(4, 3, 3), rng.Next, AspectType.Attack, out _, out var to);
                seen = to == AspectType.Attack;
            }

            Assert.IsTrue(seen);
        }

        [TestMethod]
        public void Swap_AllTenLocked_Throws()
        {
            Assert.ThrowsExactly<ArgumentException>(() => JewelryAspectMath.Swap(new AspectCounts(10, 0, 0), n => 0, AspectType.Attack, out _, out _));
        }

        [TestMethod]
        public void TargetStateRefusal_AllTenOfTheLockedType_Refuses()
        {
            var ring = Piece(10, 0, 0, AspectType.Attack);

            Assert.AreEqual("Every aspect on your Test Ring is locked. The Green Jade has nothing to change.", GreenJadeManager.TargetStateRefusal(ring));
        }

        [TestMethod]
        public void TargetStateRefusal_LockedButMixed_DoesNotRefuse()
        {
            Assert.IsNull(GreenJadeManager.TargetStateRefusal(Piece(9, 1, 0, AspectType.Attack)));
            Assert.IsNull(GreenJadeManager.TargetStateRefusal(Piece(10, 0, 0, null)));
            Assert.IsNull(GreenJadeManager.TargetStateRefusal(Piece(10, 0, 0, AspectType.Defense)));
        }

        [TestMethod]
        public void ApplyStep_AllTenLocked_IsANoOpWithNoWrite()
        {
            var piece = Piece(10, 0, 0, AspectType.Attack);
            var draws = 0;

            var counts = GreenJadeManager.ApplyStep(piece, n => { draws++; return 0; }, out var added, out var from, out var to);

            Assert.IsFalse(added);
            Assert.AreEqual(AspectType.Attack, from);
            Assert.AreEqual(AspectType.Attack, to);
            Assert.AreEqual(10, counts.Attack);
            Assert.AreEqual(0, draws);

            var read = JewelryAspectMath.ReadCounts(piece);
            Assert.AreEqual(10, read.Attack);
            Assert.AreEqual(0, read.Defense);
        }

        [TestMethod]
        public void ApplyStep_BelowTen_AddsAsBefore()
        {
            var piece = Piece(3, 1, 1, AspectType.Attack);
            var rng = new Random(7);

            for (var i = 0; i < 5; i++)
            {
                GreenJadeManager.ApplyStep(piece, rng.Next, out var added, out var from, out var to);

                Assert.IsTrue(added);
                Assert.AreEqual(from, to);
            }

            var counts = JewelryAspectMath.ReadCounts(piece);
            Assert.AreEqual(10, counts.Total);
            Assert.IsTrue(counts.Attack >= 3);
        }
    }
}
