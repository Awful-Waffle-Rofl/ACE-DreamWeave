using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Server.Managers;

namespace ACE.Server.Tests
{
    /// <summary>
    /// The loom_opening_scene setting (default OFF since 2026-12-06) gates the first-login Loom routing.
    /// WorldManager.ShouldRouteToLoom is the pure decision DoPlayerEnterWorld calls; a live Player cannot be
    /// constructed in this project, so the call site itself is left to in-game verification.
    /// The default is read from DefaultPropertyManager directly, so no PropertyManager cache is touched.
    /// </summary>
    [TestClass]
    public class LoomOpeningSceneRoutingTests
    {
        [TestMethod]
        public void SettingDefaultsOff()
        {
            Assert.IsFalse(DefaultPropertyManager.DefaultBooleanProperties["loom_opening_scene"].Item);
        }

        [TestMethod]
        public void Disabled_FirstLogin_DoesNotRoute()
            => Assert.IsFalse(WorldManager.ShouldRouteToLoom(false, 0, false, false, true, true));

        [TestMethod]
        public void Disabled_ResumeInLoom_DoesNotRoute()
            => Assert.IsFalse(WorldManager.ShouldRouteToLoom(false, 3, true, false, true, true));

        [TestMethod]
        public void Enabled_FirstLogin_Routes()
            => Assert.IsTrue(WorldManager.ShouldRouteToLoom(true, 0, false, false, true, true));

        [TestMethod]
        public void Enabled_ResumeInLoom_Routes()
            => Assert.IsTrue(WorldManager.ShouldRouteToLoom(true, 3, true, false, true, true));

        [TestMethod]
        public void Enabled_ReturningPlayerNotInLoom_DoesNotRoute()
            => Assert.IsFalse(WorldManager.ShouldRouteToLoom(true, 5, false, false, true, true));

        [TestMethod]
        public void Enabled_Olthoi_DoesNotRoute()
            => Assert.IsFalse(WorldManager.ShouldRouteToLoom(true, 0, false, true, true, true));

        [TestMethod]
        public void Enabled_RealmNotRegistered_DoesNotRoute()
            => Assert.IsFalse(WorldManager.ShouldRouteToLoom(true, 0, false, false, true, false));

        [TestMethod]
        public void Welcome_RoutedAndInLoom_Defers()
            => Assert.AreEqual(WorldManager.WelcomePopupKind.Defer, WorldManager.DecideWelcomePopup(true, 0, false));

        [TestMethod]
        public void Welcome_FirstLoginNotRouted_SendsWelcome()
            => Assert.AreEqual(WorldManager.WelcomePopupKind.SendWelcome, WorldManager.DecideWelcomePopup(false, 0, false));

        [TestMethod]
        public void Welcome_ResumedFromLoomNotRouted_SendsWelcome()
            => Assert.AreEqual(WorldManager.WelcomePopupKind.SendWelcome, WorldManager.DecideWelcomePopup(false, 4, true));

        [TestMethod]
        public void Welcome_ReturningPlayer_MotdOnly()
            => Assert.AreEqual(WorldManager.WelcomePopupKind.MotdOnly, WorldManager.DecideWelcomePopup(false, 4, false));

        [TestMethod]
        public void Enabled_NoLocation_DoesNotRoute()
            => Assert.IsFalse(WorldManager.ShouldRouteToLoom(true, 0, false, false, false, true));
    }
}
