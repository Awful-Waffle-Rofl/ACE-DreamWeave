using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity.Enum.Properties;
using ACE.Server.Tests.DriftTiers;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Bloomfire Exarch (1002578) is a lava boss: no fire damage, full cold damage. This departs from its retail donor,
    /// Guardian of the Monolith 32938 (ResistFire 1, ResistCold 0), on purpose, so a re-import must not restore them.
    /// </summary>
    [TestClass]
    public class BloomfireExarchResistTests
    {
        private const uint Exarch = 1002578;

        [TestMethod]
        public void TakesColdAndNotFire()
        {
            Assert.AreEqual(0.0, DriftBossRoomContentTestKit.FloatValue(Exarch, (int)PropertyFloat.ResistFire), "ResistFire");
            Assert.AreEqual(1.0, DriftBossRoomContentTestKit.FloatValue(Exarch, (int)PropertyFloat.ResistCold), "ResistCold");
        }
    }
}
