using ACE.Server.HealthFeed;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.HealthFeed
{
    [TestClass]
    public class HealthPercentTests
    {
        [TestMethod]
        [DataRow(0u, 100u, (byte)0)]
        [DataRow(0u, 0u, (byte)0)]
        [DataRow(100u, 100u, (byte)100)]
        [DataRow(101u, 100u, (byte)100)]
        [DataRow(5u, 0u, (byte)100)]
        [DataRow(99u, 100u, (byte)99)]
        [DataRow(999u, 1000u, (byte)99)]
        [DataRow(1u, 100u, (byte)1)]
        [DataRow(1u, 1000000u, (byte)1)]
        [DataRow(749u, 1000u, (byte)74)]
        [DataRow(750u, 1000u, (byte)75)]
        [DataRow(2u, 3u, (byte)66)]
        public void Of_FollowsTheContract(uint current, uint max, byte expected)
            => Assert.AreEqual(expected, HealthPercent.Of(current, max));

        [TestMethod]
        [DataRow(2_000_000_000u, 4_000_000_000u, (byte)50)]
        [DataRow(4_294_967_294u, 4_294_967_295u, (byte)99)]
        [DataRow(1u, 4_294_967_295u, (byte)1)]
        [DataRow(3_000_000_000u, 4_000_000_000u, (byte)75)]
        public void Of_DoesNotOverflow_ForMaximaInTheBillions(uint current, uint max, byte expected)
            => Assert.AreEqual(expected, HealthPercent.Of(current, max));
    }
}
