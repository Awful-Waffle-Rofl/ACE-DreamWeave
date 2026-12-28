using System;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Server.WorldEvents.Battle;

namespace ACE.Server.Tests
{
    /// <summary>
    /// World Events Battle P2: the pure clock-and-flag half of the boss duel. Time is a hand-stepped fake clock; no creature,
    /// physics or PropertyManager key is touched.
    /// </summary>
    [TestClass]
    public class WorldEventBattleDuelStateTests
    {
        private sealed class FakeClock
        {
            public double Now = 1000.0;
            public double Read() => Now;
        }

        [TestMethod]
        public void Active_WhileTheWindowIsOpenAndTheRivalStands()
        {
            var clock = new FakeClock();
            var state = new WorldEventBattleDuelState(clock.Read, 30.0);

            Assert.AreEqual(1030.0, state.EndsAt, 1e-9);
            Assert.IsTrue(state.IsActive());
            Assert.AreEqual(BattleDuelStatus.Active, state.Evaluate(rivalAlive: true));

            clock.Now = 1029.999;
            Assert.IsTrue(state.IsActive(), "still inside the window");
            Assert.AreEqual(BattleDuelStatus.Active, state.Evaluate(true));
        }

        [TestMethod]
        public void Expired_AtTheWindowsEnd_NotBefore()
        {
            var clock = new FakeClock();
            var state = new WorldEventBattleDuelState(clock.Read, 30.0);

            clock.Now = 1030.0;
            Assert.IsFalse(state.IsActive(), "the window is half-open: it is over AT EndsAt");
            Assert.AreEqual(BattleDuelStatus.Expired, state.Evaluate(true));

            clock.Now = 5000.0;
            Assert.AreEqual(BattleDuelStatus.Expired, state.Evaluate(true));
        }

        [TestMethod]
        public void RivalDead_EndsItBeforeTheWindowDoes()
        {
            var clock = new FakeClock();
            var state = new WorldEventBattleDuelState(clock.Read, 30.0);

            clock.Now = 1005.0;
            Assert.AreEqual(BattleDuelStatus.RivalDead, state.Evaluate(rivalAlive: false), "the survivor's duel ends the moment the rival is gone");
            Assert.AreEqual(BattleDuelStatus.Active, state.Evaluate(true), "positive control: same instant, rival standing");
        }

        [TestMethod]
        public void Expiry_WinsOverRivalDeath_ForTheReason()
        {
            var clock = new FakeClock();
            var state = new WorldEventBattleDuelState(clock.Read, 30.0);

            clock.Now = 1031.0;
            Assert.AreEqual(BattleDuelStatus.Expired, state.Evaluate(rivalAlive: false));
        }

        [TestMethod]
        public void End_IsOnce_AndStopsTheDuel()
        {
            var clock = new FakeClock();
            var state = new WorldEventBattleDuelState(clock.Read, 30.0);

            Assert.IsFalse(state.Ended);
            Assert.IsTrue(state.End(), "the first call ends it");
            Assert.IsFalse(state.End(), "later calls report they did nothing");
            Assert.IsTrue(state.Ended);
            Assert.IsFalse(state.IsActive());
            Assert.AreEqual(BattleDuelStatus.Ended, state.Evaluate(true));
        }

        [DataTestMethod]
        [DataRow(0.0)]
        [DataRow(-5.0)]
        [DataRow(double.NaN)]
        [DataRow(double.NegativeInfinity)]
        [DataRow(double.PositiveInfinity)]
        public void ABadDuration_IsNoWindow(double seconds)
        {
            var clock = new FakeClock();
            var state = new WorldEventBattleDuelState(clock.Read, seconds);

            Assert.AreEqual(0.0, WorldEventBattleDuelState.ClampDuration(seconds));
            Assert.AreEqual(clock.Now, state.EndsAt, "EndsAt is now: over at once");
            Assert.IsFalse(state.IsActive());
        }

        [TestMethod]
        public void TheDuration_IsAParameter_NotAConstant()
        {
            var clock = new FakeClock();
            var short15 = new WorldEventBattleDuelState(clock.Read, 15.0);
            var long90 = new WorldEventBattleDuelState(clock.Read, 90.0);

            clock.Now += 20.0;
            Assert.IsFalse(short15.IsActive());
            Assert.IsTrue(long90.IsActive());
        }

        [TestMethod]
        public void ANullClock_Throws()
        {
            Assert.ThrowsExactly<ArgumentNullException>(() => new WorldEventBattleDuelState(null, 30.0));
        }
    }
}
