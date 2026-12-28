using ACE.Server.TestYourMight;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>Defense rules: pure, no world, no PropertyManager.</summary>
    [TestClass]
    public class TymDefenseRulesTests
    {
        [TestMethod]
        public void EnemyCount_Scales_AndCaps()
        {
            Assert.AreEqual(4, TymDefenseRules.EnemyCount(2, 2, 1, 12));
            Assert.AreEqual(12, TymDefenseRules.EnemyCount(20, 2, 1, 12));
        }

        [TestMethod]
        public void EnemyCount_NeverNegative()
        {
            Assert.AreEqual(0, TymDefenseRules.EnemyCount(0, 0, 1, 12));
            Assert.AreEqual(0, TymDefenseRules.EnemyCount(3, 2, 1, 0));
            Assert.AreEqual(0, TymDefenseRules.EnemyCount(3, -5, 1, 12));
            Assert.AreEqual(2, TymDefenseRules.EnemyCount(-2, 2, 1, 12));
        }

        [TestMethod]
        public void Step_GraceThenOut()
        {
            double? since = null;
            bool o;
            (since, o) = TymDefenseRules.Step(since, 9.0, 8f, 0.0, 2.0);
            Assert.AreEqual(0.0, since);
            Assert.IsFalse(o);
            (since, o) = TymDefenseRules.Step(since, 9.0, 8f, 1.9, 2.0);
            Assert.AreEqual(0.0, since);
            Assert.IsFalse(o);
            (since, o) = TymDefenseRules.Step(since, 9.0, 8f, 2.0, 2.0);
            Assert.IsTrue(o);
        }

        [TestMethod]
        public void Step_BackInside_ResetsGrace()
        {
            double? since = null;
            bool o;
            (since, o) = TymDefenseRules.Step(since, 9.0, 8f, 0.0, 2.0);
            (since, o) = TymDefenseRules.Step(since, 7.0, 8f, 1.5, 2.0);
            Assert.IsNull(since);
            Assert.IsFalse(o);
            (since, o) = TymDefenseRules.Step(since, 9.0, 8f, 3.0, 2.0);
            Assert.AreEqual(3.0, since);
            Assert.IsFalse(o);
            (since, o) = TymDefenseRules.Step(since, 9.0, 8f, 4.9, 2.0);
            Assert.IsFalse(o);
        }

        [TestMethod]
        public void Step_ExactlyOnEdge_IsInside()
        {
            var (since, o) = TymDefenseRules.Step(null, 8.0, 8f, 0.0, 2.0);
            Assert.IsNull(since);
            Assert.IsFalse(o);
        }
    }
}
