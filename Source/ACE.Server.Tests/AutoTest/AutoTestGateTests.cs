using ACE.Common;
using ACE.Entity.Enum;
using ACE.Server.AutoTest;
using ACE.Server.Managers;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.AutoTest
{
    [TestClass]
    public class AutoTestGateTests
    {
        [DataTestMethod]
        [DataRow(AccessLevel.Developer, true, true, true)]
        [DataRow(AccessLevel.Admin, true, true, true)]
        [DataRow(AccessLevel.Envoy, true, true, false)]
        [DataRow(AccessLevel.Player, true, true, false)]
        [DataRow(AccessLevel.Developer, false, true, false)]
        [DataRow(AccessLevel.Developer, true, false, false)]
        [DataRow(AccessLevel.Developer, false, false, false)]
        [DataRow(AccessLevel.Player, false, false, false)]
        public void IsOpen_NeedsAllThree(AccessLevel level, bool shard, bool config, bool expected)
            => Assert.AreEqual(expected, AutoTestGate.IsOpen(level, shard, config));

        [TestMethod]
        public void DisabledReply_IsTheDocumentedLine()
        {
            Assert.AreEqual("@@T1 - gate ERR disabled", AutoTestReply.Disabled(AutoTestArgs.PeekSeq(new[] { "ping" })));
            Assert.AreEqual("@@T1 12 gate ERR disabled", AutoTestReply.Disabled(AutoTestArgs.PeekSeq(new[] { "#12", "ping" })));
        }

        /// <summary>Each of the three conditions false in turn, through the real PropertyManager and ConfigManager reads.</summary>
        [TestMethod]
        public void IsOpenLive_EachConditionFalse_IsDisabled()
        {
            DefaultPropertyManager.LoadDefaultProperties();

            var priorShard = PropertyManager.GetBool(AutoTestGate.ShardKey).Item;

            // ConfigManager.Config is null until something initializes it, which run alone nothing does.
            var priorMaster = ConfigManager.Config;

            if (priorMaster == null)
                ConfigManager.Initialize(new MasterConfiguration());

            var priorConfig = ConfigManager.Config.Server.AutoTestCommandsAllowed;

            try
            {
                SetBoth(true, true);
                Assert.IsTrue(AutoTestGate.IsOpenLive(AccessLevel.Developer), "all three hold");
                Assert.IsFalse(AutoTestGate.IsOpenLive(AccessLevel.Envoy), "access level too low");

                SetBoth(false, true);
                Assert.IsFalse(AutoTestGate.IsOpenLive(AccessLevel.Developer), "shard bool off");

                SetBoth(true, false);
                Assert.IsFalse(AutoTestGate.IsOpenLive(AccessLevel.Developer), "Config.js flag off");

                SetBoth(false, false);
                Assert.IsFalse(AutoTestGate.IsOpenLive(AccessLevel.Admin));
            }
            finally
            {
                PropertyManager.ModifyBool(AutoTestGate.ShardKey, priorShard);
                ConfigManager.Config.Server.AutoTestCommandsAllowed = priorConfig;

                if (priorMaster == null)
                    ConfigManager.Initialize((MasterConfiguration)null);
            }
        }

        [TestMethod]
        public void ShippedDefaults_AreClosed()
        {
            DefaultPropertyManager.LoadDefaultProperties();

            Assert.IsFalse(DefaultPropertyManager.DefaultBooleanProperties[AutoTestGate.ShardKey].Item, "the shard bool ships false");
            Assert.IsFalse(new GameConfiguration().AutoTestCommandsAllowed, "the Config.js flag ships false");
        }

        private static void SetBoth(bool shard, bool config)
        {
            PropertyManager.ModifyBool(AutoTestGate.ShardKey, shard);
            ConfigManager.Config.Server.AutoTestCommandsAllowed = config;
        }
    }
}
