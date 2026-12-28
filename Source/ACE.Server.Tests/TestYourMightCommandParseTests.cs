using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Server.Command.Handlers;
using ACE.Server.TestYourMight;

namespace ACE.Server.Tests
{
    [TestClass]
    public class TestYourMightCommandParseTests
    {
        [TestMethod]
        public void Start_Power_Rewards()
        {
            Assert.IsTrue(TestYourMightCommands.TryParse(new[] { "start", "power", "--rewards" }, out var r, out var e), e);
            Assert.IsFalse(r.Stop);
            Assert.AreEqual(TymChallengeKind.Power, r.Kind);
            Assert.IsTrue(r.Rewards);
        }

        [TestMethod]
        public void Start_Random_DefaultsNoRewards()
        {
            Assert.IsTrue(TestYourMightCommands.TryParse(new[] { "START", "Random" }, out var r, out _));
            Assert.IsNull(r.Kind);
            Assert.IsFalse(r.Rewards);
        }

        [TestMethod]
        public void Start_EveryKind()
        {
            foreach (var k in new[] { "jump", "speed", "defense" })
            {
                Assert.IsTrue(TestYourMightCommands.TryParse(new[] { "start", k }, out var r, out _));
                Assert.AreEqual(k, r.Kind.ToString().ToLowerInvariant());
            }
        }

        [TestMethod]
        public void Start_UnknownKind_Error()
        {
            Assert.IsFalse(TestYourMightCommands.TryParse(new[] { "start", "bogus" }, out var r, out var e));
            Assert.IsNull(r);
            StringAssert.Contains(e, "Unknown kind");
            StringAssert.Contains(e, "/testyourmight start");
        }

        [TestMethod]
        public void Start_NumericKind_Error()
        {
            Assert.IsFalse(TestYourMightCommands.TryParse(new[] { "start", "2" }, out _, out _));
        }

        [TestMethod]
        public void Start_HereFlag_IsRejected()
        {
            Assert.IsFalse(TestYourMightCommands.TryParse(new[] { "start", "power", "--here" }, out _, out var e));
            StringAssert.Contains(e, "Unknown option");
        }

        [TestMethod]
        public void Start_MissingKind_Usage()
        {
            Assert.IsFalse(TestYourMightCommands.TryParse(new[] { "start" }, out _, out var e));
            Assert.AreEqual(TestYourMightCommands.Usage, e);
        }

        [TestMethod]
        public void Stop_Parses()
        {
            Assert.IsTrue(TestYourMightCommands.TryParse(new[] { "stop" }, out var r, out _));
            Assert.IsTrue(r.Stop);
            Assert.IsFalse(TestYourMightCommands.TryParse(new[] { "stop", "now" }, out _, out _));
        }

        [TestMethod]
        public void NoArgs_Usage()
        {
            Assert.IsFalse(TestYourMightCommands.TryParse(new string[0], out _, out var e));
            Assert.AreEqual(TestYourMightCommands.Usage, e);
            Assert.IsFalse(TestYourMightCommands.TryParse(null, out _, out _));
            Assert.IsFalse(TestYourMightCommands.TryParse(new[] { "frob" }, out _, out _));
        }

        [TestMethod]
        public void BuildHandoff_NoRewardsByDefault_EveryoneInRange_CopiesPosition()
        {
            TestYourMightCommands.TryParse(new[] { "start", "power" }, out var plain, out _);
            TestYourMightCommands.TryParse(new[] { "start", "power", "--rewards" }, out var paid, out _);
            var loc = new ACE.Entity.Position(0x7F7F0001u, 1f, 2f, 3f, 0f, 0f, 0f, 1f, 0u);

            var h = TestYourMightCommands.BuildHandoff(loc, 33f, plain.Rewards);
            Assert.IsFalse(h.Rewards);
            Assert.IsTrue(TestYourMightCommands.BuildHandoff(loc, 33f, paid.Rewards).Rewards);
            Assert.IsNull(h.Qualifiers);
            Assert.AreEqual(33f, h.Radius);
            Assert.AreEqual(TestYourMightCommands.AdminRunId, h.RunId);
            Assert.AreNotSame(loc, h.Anchor);
            Assert.AreEqual(loc.LandblockId.Raw, h.Anchor.LandblockId.Raw);

            loc.PositionX = 99f;
            Assert.AreEqual(1f, h.Anchor.PositionX, "the hand-off holds a copy");
        }
    }
}
