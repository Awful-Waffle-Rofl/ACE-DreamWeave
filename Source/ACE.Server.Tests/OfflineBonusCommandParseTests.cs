using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Server.Command.Handlers;

namespace ACE.Server.Tests
{
    /// <summary>The /offlinebonus argument parsing: every branch of PlayerCommands.ParseOfflineBonusArgs.</summary>
    [TestClass]
    public class OfflineBonusCommandParseTests
    {
        private static PlayerCommands.OfflineBonusCommandAction Parse(params string[] args) => PlayerCommands.ParseOfflineBonusArgs(args);

        [TestMethod]
        public void NoArguments_IsStatus()
        {
            Assert.AreEqual(PlayerCommands.OfflineBonusCommandAction.Status, PlayerCommands.ParseOfflineBonusArgs(null));
            Assert.AreEqual(PlayerCommands.OfflineBonusCommandAction.Status, Parse());
            Assert.AreEqual(PlayerCommands.OfflineBonusCommandAction.Status, Parse(""));
        }

        [TestMethod]
        public void OnAndAuto_Enable_CaseInsensitively()
        {
            foreach (var a in new[] { "on", "auto", "ON", "Auto", "oN" })
                Assert.AreEqual(PlayerCommands.OfflineBonusCommandAction.Enable, Parse(a), a);
        }

        [TestMethod]
        public void Off_Disables_CaseInsensitively()
        {
            foreach (var a in new[] { "off", "OFF", "Off" })
                Assert.AreEqual(PlayerCommands.OfflineBonusCommandAction.Disable, Parse(a), a);
        }

        [TestMethod]
        public void Anything_Else_IsInvalid()
        {
            foreach (var a in new[] { "yes", "disable", "o", "on1", " on" })
                Assert.AreEqual(PlayerCommands.OfflineBonusCommandAction.Invalid, Parse(a), a);
        }

        [TestMethod]
        public void OnlyTheFirstArgumentIsRead()
        {
            Assert.AreEqual(PlayerCommands.OfflineBonusCommandAction.Disable, Parse("off", "junk"));
        }
    }
}
