using System;

using ACE.Server.WorldEvents;
using ACE.Server.WorldEvents.Battle;
using ACE.Server.WorldEvents.Defs;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using Mode = ACE.Server.WorldEvents.Battle.WorldEventBattleWarlordSizing.Mode;

namespace ACE.Server.Tests
{
    /// <summary>
    /// World Events Battle: the warlord health sizing (WorldEventBattleWarlordSizing) against numbers worked by hand from the Kill Boss
    /// formulas. The boss under test: floor 100000, cap 6400000 (a x64 ceiling), 300 s target, calibration 1, perPlayer 0.15, cap 8.
    /// The live override seams are pinned to "no override" for the run and restored, so no other class's seeding can reach these.
    /// </summary>
    [TestClass]
    public class WorldEventBattleWarlordSizingTests
    {
        private Func<string, double> savedDouble;
        private Func<string, long> savedLong;

        [TestInitialize]
        public void Pin()
        {
            savedDouble = WorldEventOverrides.DoubleSource;
            savedLong = WorldEventOverrides.LongSource;
            WorldEventOverrides.DoubleSource = _ => 0;
            WorldEventOverrides.LongSource = _ => 0;
        }

        [TestCleanup]
        public void Restore()
        {
            WorldEventOverrides.DoubleSource = savedDouble;
            WorldEventOverrides.LongSource = savedLong;
        }

        private static BossDef Boss(uint floor = 100000, uint baseHealth = 0) => new BossDef
        {
            Id = "b", Kind = BossKind.Named, NamedWcid = 9, ThroughputFloorHealth = floor, ThroughputCapHealth = 6400000, TargetKillSeconds = 300,
            ThroughputCalibration = 1.0, PerPlayer = 0.15, HealthCap = 8.0, BaseHealth = baseHealth
        };

        // What a standard Kill Boss of the test boss gets from the same inputs, worked from the pure Kill Boss formulas (full
        // target kill seconds, the standard clamps), so the warlord is compared with the boss and not with its own code.
        private static double StandardThroughputHealth(double hps) =>
            100000.0 * WorldEventThroughput.ResolveBossMult(hps, 1.0, 300, 100000u, 6400000u);

        // Kill Boss in power mode (WorldEvent.cs: BossRebaseHealth = boss.BaseHealth; ApplyBaseHealthOverride does nothing at 0):
        // the base is the boss's BaseHealth when set, else the weenie's own health. Deliberately NOT the throughput floor.
        private static double StandardPowerHealth(double powerSum, uint weenieHealth, uint baseHealth = 0) =>
            (baseHealth != 0 ? baseHealth : weenieHealth) * BossDef.ResolveHealthMult(0.15, 8.0, powerSum);

        // A weenie health that is neither the 100000 floor nor a round multiple of it, so a power rebase to the floor cannot pass.
        private const uint Weenie = 70000;

        [TestMethod]
        public void Throughput_IsTheShareOfTheStandardBoss_OnTheFloorsRebase()
        {
            // Standard boss: 1000 hp/s x 1.0 x 300 s = 300000 hp; over the 100000 floor = x3.0. The warlord is x0.5 of that = x1.5.
            var r = WorldEventBattleWarlordSizing.Resolve(Boss(), throughputEnabled: true, hasSample: true, hps: 1000, powerSum: 99, killShare: 0.5);

            Assert.AreEqual(Mode.Throughput, r.Mode);
            Assert.AreEqual(1.5, r.Mult, 1e-9);
            Assert.AreEqual(100000u, r.Rebase);
            Assert.AreEqual(150000.0, r.Health(80000), 1e-6, "rebased, so the weenie's own health plays no part");
            Assert.AreEqual(0.5 * StandardThroughputHealth(1000), r.Health(80000), 1e-6);

            // The share is the dial: a whole boss at the same rate is the standard x3.
            Assert.AreEqual(3.0, WorldEventBattleWarlordSizing.Resolve(Boss(), true, true, 1000, 0, 1.0).Mult, 1e-9);
        }

        [TestMethod]
        public void Throughput_TheShareFollowsTheStandardClamp_SoATinyCrowdGivesHalfTheFloor_AndACappedOneHalfTheCap()
        {
            // 100 hp/s -> 30000 hp wanted: the STANDARD boss is clamped up to the floor (x1.0); the warlord is half of that.
            var low = WorldEventBattleWarlordSizing.Resolve(Boss(), true, true, 100, 0, 0.5);
            Assert.AreEqual(0.5, low.Mult, 1e-9);
            Assert.AreEqual(50000.0, low.Health(1), 1e-6, "half the floor, not the floor");
            Assert.AreEqual(0.5 * StandardThroughputHealth(100), low.Health(1), 1e-6);
            Assert.AreEqual(100000.0, StandardThroughputHealth(100), 1e-6, "the standard boss it halves is exactly the floor");

            // 1e6 hp/s -> 3e8 wanted: the standard boss is capped at 6400000 / 100000 = x64; the warlord is half of that.
            var high = WorldEventBattleWarlordSizing.Resolve(Boss(), true, true, 1e6, 0, 0.5);
            Assert.AreEqual(32.0, high.Mult, 1e-9);
            Assert.AreEqual(3200000.0, high.Health(1), 1e-3);
            Assert.AreEqual(0.5 * StandardThroughputHealth(1e6), high.Health(1), 1e-3);
            Assert.AreEqual(6400000.0, StandardThroughputHealth(1e6), 1e-3, "the standard boss it halves is exactly the cap");
        }

        [TestMethod]
        public void NoSample_PowerMode_IsTheShareOfTheStandardBoss_OnTheWeenieOwnHealth()
        {
            // Standard boss (Kill Boss power mode, BaseHealth 0): 1 + 0.15 x 10 = 2.5 on the weenie's own 70000. The warlord is x0.5 = x1.25.
            // The 100000 throughput floor plays no part: the rebase is 0 (leave the weenie's health), exactly as Kill Boss's.
            var r = WorldEventBattleWarlordSizing.Resolve(Boss(), throughputEnabled: true, hasSample: false, hps: 5000, powerSum: 10, killShare: 0.5);

            Assert.AreEqual(Mode.Power, r.Mode);
            Assert.AreEqual(1.25, r.Mult, 1e-9);
            Assert.AreEqual(0u, r.Rebase, "the same rebase as Kill Boss's power mode, not the throughput floor");
            Assert.AreEqual(87500.0, r.Health(Weenie), 1e-6);
            Assert.AreEqual(0.5 * StandardPowerHealth(10, Weenie), r.Health(Weenie), 1e-6);

            // A boss that does author a BaseHealth rebases to it in both Kill Boss and the warlord.
            var based = WorldEventBattleWarlordSizing.Resolve(Boss(baseHealth: 80000), true, false, 0, 10, 0.5);
            Assert.AreEqual(80000u, based.Rebase);
            Assert.AreEqual(0.5 * StandardPowerHealth(10, Weenie, 80000), based.Health(Weenie), 1e-6);

            // The flag off is the same path even with a sample.
            Assert.AreEqual(Mode.Power, WorldEventBattleWarlordSizing.Resolve(Boss(), false, true, 5000, 10, 0.5).Mode);
        }

        [TestMethod]
        public void PowerMode_TheShareFollowsTheStandardClamp_SoATinyCrowdGivesHalfTheWeenie_AndACappedOneHalfTheCurveCap()
        {
            // Nobody there: the standard boss is x1.0 (max(1, curve)); the warlord is half of it, NOT floored back up to 1.0.
            foreach (var powerSum in new[] { 0.0, 1.0 })
            {
                var r = WorldEventBattleWarlordSizing.Resolve(Boss(), throughputEnabled: true, hasSample: false, hps: 0, powerSum: powerSum, killShare: 0.5);

                Assert.AreEqual(Mode.Power, r.Mode);
                Assert.AreEqual(0.5 * StandardPowerHealth(powerSum, Weenie), r.Health(Weenie), 1e-6, "power " + powerSum);
            }

            Assert.AreEqual(0.5 * 1.0, WorldEventBattleWarlordSizing.Resolve(Boss(), true, false, 0, 0, 0.5).Mult, 1e-9, "x1.0 standard, half of it");
            Assert.AreEqual(35000.0, WorldEventBattleWarlordSizing.Resolve(Boss(), true, false, 0, 0, 0.5).Health(Weenie), 1e-6, "half the weenie's 70000, not half the 100000 floor");

            // A huge crowd: the standard boss stops at the power curve's own cap (8); the warlord is half of that (x4).
            var high = WorldEventBattleWarlordSizing.Resolve(Boss(), true, false, 0, 1000, 0.5);
            Assert.AreEqual(4.0, high.Mult, 1e-9);
            Assert.AreEqual(560000.0, StandardPowerHealth(1000, Weenie), 1e-6);
            Assert.AreEqual(0.5 * StandardPowerHealth(1000, Weenie), high.Health(Weenie), 1e-6);
        }

        [TestMethod]
        public void TheWarlordIsExactlyTheShareOfAStandardBoss_AcrossBothModes_AndEveryShare()
        {
            foreach (var share in new[] { 0.1, 0.3, 0.5, 1.0 })
            {
                foreach (var hps in new[] { 0.0, 100, 1000, 40000, 1e6 })
                    Assert.AreEqual(share * StandardThroughputHealth(hps),
                        WorldEventBattleWarlordSizing.Resolve(Boss(), true, true, hps, 0, share).Health(1), 1e-3, $"throughput share={share} hps={hps}");

                foreach (var powerSum in new[] { 0.0, 1, 10, 100, 1000 })
                    Assert.AreEqual(share * StandardPowerHealth(powerSum, Weenie),
                        WorldEventBattleWarlordSizing.Resolve(Boss(), true, false, 0, powerSum, share).Health(Weenie), 1e-3, $"power share={share} powerSum={powerSum}");
            }
        }

        [TestMethod]
        public void ABossWithNoFloor_NeverTakesThroughput_AndRebasesToItsBaseHealth_OrLeavesTheWeenie()
        {
            var r = WorldEventBattleWarlordSizing.Resolve(Boss(floor: 0, baseHealth: 80000), true, true, 5000, 10, 0.5);

            Assert.AreEqual(Mode.Power, r.Mode);
            Assert.AreEqual(80000u, r.Rebase);
            Assert.AreEqual(1.25, r.Mult, 1e-9);

            var none = WorldEventBattleWarlordSizing.Resolve(Boss(floor: 0), true, true, 5000, 10, 0.5);
            Assert.AreEqual(0u, none.Rebase, "no floor and no base: the weenie's own health is the base");
            Assert.AreEqual(2.5 * 0.5 * 777, none.Health(777), 1e-6);
        }

        [TestMethod]
        public void TheBudgetDials_AreIgnored()
        {
            var plain = Boss();
            var budgeted = Boss();
            budgeted.BudgetHealthPerPower = 600000;
            budgeted.BudgetFloorHealth = 750000;
            budgeted.BudgetCapHealth = 1000000000;
            budgeted.BudgetExponent = 1.0;

            foreach (var hasSample in new[] { true, false })
            {
                var a = WorldEventBattleWarlordSizing.Resolve(plain, true, hasSample, 1000, 10, 0.5);
                var b = WorldEventBattleWarlordSizing.Resolve(budgeted, true, hasSample, 1000, 10, 0.5);

                Assert.AreEqual(a.Mult, b.Mult, 1e-12, $"sample={hasSample}");
                Assert.AreEqual(a.Rebase, b.Rebase, $"sample={hasSample}");
                Assert.AreNotEqual(750000u, b.Rebase, "the budget floor is never the rebase");
            }
        }

        [TestMethod]
        public void TheKillShare_IsSanitised()
        {
            Assert.AreEqual(0.5, WorldEventBattleWarlordSizing.SanitizeKillShare(double.NaN));
            Assert.AreEqual(0.5, WorldEventBattleWarlordSizing.SanitizeKillShare(0));
            Assert.AreEqual(0.5, WorldEventBattleWarlordSizing.SanitizeKillShare(2));
            Assert.AreEqual(0.1, WorldEventBattleWarlordSizing.SanitizeKillShare(0.1));
            Assert.AreEqual(1.0, WorldEventBattleWarlordSizing.SanitizeKillShare(1.0));
            Assert.AreEqual(0.3, WorldEventBattleWarlordSizing.SanitizeKillShare(0.3));

            Assert.AreEqual(1.0, WorldEventBattleWarlordSizing.Resolve(null, true, true, 1, 1, 0.5).Mult);
        }
    }
}
