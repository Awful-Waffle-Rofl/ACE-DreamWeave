using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Server.TestYourMight;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.TestYourMight
{
    /// <summary>The pure parts of <see cref="LiveTymWorld"/>: where a contest object may spawn, and what every contest object is stamped with.</summary>
    [TestClass]
    public class TymWorldTests
    {
        [TestMethod]
        public void OnAnchorBlock_SameBlockAndInstance_IsTrue_EvenInAnotherCell()
        {
            var anchor = FakeTymWorld.Anchor();

            Assert.IsTrue(LiveTymWorld.OnAnchorBlock(anchor, FakeTymWorld.At(20, 20)));
            Assert.IsTrue(LiveTymWorld.OnAnchorBlock(anchor, new Position(0x016C0026, 10f, 10f, 42f, 0f, 0f, 0f, 1f, FakeTymWorld.Instance)), "another cell of the same landblock");
        }

        [TestMethod]
        public void OnAnchorBlock_OtherLandblockOrInstanceOrNull_IsFalse()
        {
            var anchor = FakeTymWorld.Anchor();

            Assert.IsFalse(LiveTymWorld.OnAnchorBlock(anchor, new Position(0x016D0025, 96f, 96f, 42f, 0f, 0f, 0f, 1f, FakeTymWorld.Instance)), "the neighbouring landblock");
            Assert.IsFalse(LiveTymWorld.OnAnchorBlock(anchor, FakeTymWorld.At(0, 0, 0, instance: FakeTymWorld.Instance + 1)), "another instance");
            Assert.IsFalse(LiveTymWorld.OnAnchorBlock(anchor, null));
            Assert.IsFalse(LiveTymWorld.OnAnchorBlock(null, anchor));
        }

        [TestMethod]
        public void StampContestObject_SetsTransientAndNoRot()
        {
            var weenie = new ACE.Entity.Models.Weenie { WeenieClassId = 1008950, ClassName = "tymstamptest", WeenieType = WeenieType.Generic };
            var wo = new GenericObject(weenie, new ObjectGuid(0x7FFF0001));

            Assert.IsFalse(wo.IsTransientSpawn, "control: not transient before the stamp");
            Assert.AreNotEqual((double?)-1.0, wo.TimeToRot, "control: it would rot before the stamp");

            LiveTymWorld.StampContestObject(wo);

            Assert.IsTrue(wo.IsTransientSpawn);
            Assert.AreEqual((double?)-1.0, wo.TimeToRot);
        }
    }
}
