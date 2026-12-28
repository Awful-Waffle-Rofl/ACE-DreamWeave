using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Managers;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Fighting Mules: where a mule may not fight. Each activity is refused through its own live-run seam, and a Threads or Knots
    /// instance (an ephemeral instance no seam claims) is NOT refused (owner ruling).
    /// </summary>
    [TestClass]
    public class MuleCombatAreaTests
    {
        private string savedDenylist;

        [TestInitialize]
        public void Setup()
        {
            DefaultPropertyManager.LoadDefaultProperties();

            savedDenylist = PropertyManager.GetString(MuleCombatArea.DenylistConfigKey).Item;
            Assert.IsTrue(PropertyManager.ModifyString(MuleCombatArea.DenylistConfigKey, "0066,0067,0069,00BC,586B"));

            MuleCombatArea.ResetSeams();
            AllSeamsQuiet();
        }

        [TestCleanup]
        public void Cleanup()
        {
            PropertyManager.ModifyString(MuleCombatArea.DenylistConfigKey, savedDenylist);
            MuleCombatArea.ResetSeams();
        }

        /// <summary>Every live-run lookup answers "no run here", so only the denylist can refuse.</summary>
        private static void AllSeamsQuiet()
        {
            MuleCombatArea.GauntletRunInInstance = _ => null;
            MuleCombatArea.TrialInInstance = _ => false;
            MuleCombatArea.SpeedCourseInInstance = _ => false;
            MuleCombatArea.PvpMatchAt = _ => false;
        }

        private static Position At(ushort landblock, uint instance = 0) => new Position
        {
            LandblockId = new LandblockId(landblock),
            PositionX = 50f,
            PositionY = 50f,
            PositionZ = 0f,
            RotationW = 1f,
            Instance = instance,
        };

        [DataTestMethod]
        [DataRow((ushort)0x0066)]
        [DataRow((ushort)0x0067)]
        [DataRow((ushort)0x0069)]
        [DataRow((ushort)0x00BC)]
        [DataRow((ushort)0x586B)]
        public void Each_default_denylisted_landblock_is_refused(ushort landblock)
        {
            Assert.IsTrue(MuleCombatArea.IsRefused(At(landblock)));
        }

        [TestMethod]
        public void An_ordinary_landblock_is_not_refused()
        {
            Assert.IsFalse(MuleCombatArea.IsRefused(At(0x0090)));
        }

        [TestMethod]
        public void A_null_position_is_not_refused()
        {
            Assert.IsFalse(MuleCombatArea.IsRefused(null));
        }

        [TestMethod]
        public void A_Threads_or_Knots_instance_is_not_refused()
        {
            // an ephemeral instance on an ordinary landblock that no activity claims: the instance id is non-zero and nothing refuses it
            var ephemeral = At(0x0090, instance: 0x80010005);

            Assert.IsFalse(MuleCombatArea.IsRefused(ephemeral));
        }

        [TestMethod]
        public void A_live_arena_or_battleground_match_is_refused_through_the_pvp_seam()
        {
            MuleCombatArea.PvpMatchAt = p => p.Instance == 0x80010005;

            Assert.IsTrue(MuleCombatArea.IsRefused(At(0x0090, instance: 0x80010005)));
            Assert.IsFalse(MuleCombatArea.IsRefused(At(0x0090, instance: 0x80010006)), "another instance");
        }

        [TestMethod]
        public void The_default_pvp_seam_refuses_an_ephemeral_instance_of_a_pvp_map_only()
        {
            MuleCombatArea.ResetSeams();
            MuleCombatArea.GauntletRunInInstance = _ => null;
            MuleCombatArea.TrialInInstance = _ => false;
            MuleCombatArea.SpeedCourseInInstance = _ => false;
            PropertyManager.ModifyString(MuleCombatArea.DenylistConfigKey, "");

            var arena = ACE.Server.Pvp.ArenaMapCatalog.All[0].LandblockId;

            Assert.IsTrue(MuleCombatArea.IsRefused(At((ushort)arena, instance: 0x80010005)), "an arena match instance");
            Assert.IsFalse(MuleCombatArea.IsRefused(At(0x0090, instance: 0x80010005)), "a Threads-style instance on an ordinary landblock");
        }

        [TestMethod]
        public void A_live_balance_trial_is_refused_through_the_trial_seam()
        {
            MuleCombatArea.TrialInInstance = i => i == 0x80010007;

            Assert.IsTrue(MuleCombatArea.IsRefused(At(0x0090, instance: 0x80010007)));
            Assert.IsFalse(MuleCombatArea.IsRefused(At(0x0090, instance: 0x80010008)));
        }

        [TestMethod]
        public void A_live_speed_course_is_refused_through_the_course_seam()
        {
            MuleCombatArea.SpeedCourseInInstance = i => i == 0x80010009;

            Assert.IsTrue(MuleCombatArea.IsRefused(At(0x0090, instance: 0x80010009)));
            Assert.IsFalse(MuleCombatArea.IsRefused(At(0x0090, instance: 0x8001000A)));
        }

        [TestMethod]
        public void A_live_gauntlet_arena_is_refused_and_instance_zero_never_matches()
        {
            var calls = 0;
            MuleCombatArea.GauntletRunInInstance = i => { calls++; return null; };

            Assert.IsFalse(MuleCombatArea.IsRefused(At(0x0090, instance: 0)));
            Assert.AreEqual(0, calls, "instance 0 is never looked up");

            Assert.IsFalse(MuleCombatArea.IsRefused(At(0x0090, instance: 0x8001000B)));
            Assert.AreEqual(1, calls);
        }

        [TestMethod]
        public void The_denylist_is_read_from_the_setting_not_a_constant()
        {
            PropertyManager.ModifyString(MuleCombatArea.DenylistConfigKey, "0090");

            Assert.IsTrue(MuleCombatArea.IsRefused(At(0x0090)));
            Assert.IsFalse(MuleCombatArea.IsRefused(At(0x0066)));
        }

        [TestMethod]
        public void A_realm_scoped_entry_refuses_only_that_realm()
        {
            PropertyManager.ModifyString(MuleCombatArea.DenylistConfigKey, "0090@1");

            Assert.IsTrue(MuleCombatArea.IsRefused(At(0x0090, instance: ((uint)1 << 16) | 0)), "realm 1");
            Assert.IsFalse(MuleCombatArea.IsRefused(At(0x0090, instance: 0)), "realm 0 (the default)");
        }
    }
}
