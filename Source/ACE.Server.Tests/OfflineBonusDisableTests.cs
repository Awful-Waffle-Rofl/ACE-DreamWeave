using System;
using System.Runtime.CompilerServices;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Common;
using ACE.Entity.Enum.Properties;
using ACE.Server.Managers;
using ACE.Server.Tests.Pvp;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// The player opt-out for the offline experience bonus (/offlinebonus off, PropertyBool 9106 OfflineExperienceBonusDisabled),
    /// on a real (seeded) Player. While disabled the boost never applies and nothing drains, but the bank keeps accruing like idle time;
    /// re-enabling returns to the automatic clock. Every key the path reads is seeded and restored.
    /// </summary>
    [TestClass]
    public class OfflineBonusDisableTests
    {
        private const long Cap = 86400;

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "offlineBonusLastCheck")]
        private static extern ref double LastCheck(Player player);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "offlineBonusLastEarnUnix")]
        private static extern ref long LastEarn(Player player);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "offlineBonusWasActive")]
        private static extern ref bool WasActive(Player player);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "offlineBonusWasBanked")]
        private static extern ref bool WasBanked(Player player);

        [ClassInitialize]
        public static void ClassSetup(TestContext context) => ThornsCloseRangeTests.EnsurePlayerTypeInitializable();

        private static void WithOfflineKeys(Action body)
        {
            try
            {
                Assert.IsTrue(PropertyManager.ModifyBool("offline_bonus_enabled", true));
                Assert.IsTrue(PropertyManager.ModifyLong("offline_bonus_max_seconds", Cap));
                Assert.IsTrue(PropertyManager.ModifyLong("offline_bonus_idle_timeout_seconds", 300));
                Assert.IsTrue(PropertyManager.ModifyDouble("offline_bonus_idle_accrual_rate", 1.0, init: true));
                Assert.IsTrue(PropertyManager.ModifyDouble("offline_bonus_multiplier", 1.0, init: true));
                body();
            }
            finally
            {
                PropertyManager.ModifyBool("offline_bonus_enabled", DefaultPropertyManager.DefaultBooleanProperties["offline_bonus_enabled"].Item);
                foreach (var k in new[] { "offline_bonus_max_seconds", "offline_bonus_idle_timeout_seconds" })
                    PropertyManager.ModifyLong(k, DefaultPropertyManager.DefaultLongProperties[k].Item);
                foreach (var k in new[] { "offline_bonus_idle_accrual_rate", "offline_bonus_multiplier" })
                    PropertyManager.ModifyDouble(k, DefaultPropertyManager.DefaultDoubleProperties[k].Item, init: true);
            }
        }

        private static Player DisabledPlayerWithBank(double bank)
        {
            var p = PvpTemplatePlayerTests.SeededPlayer();
            p.OfflineExperienceBonusRemaining = bank;
            p.OfflineExperienceBonusDisabled = true;
            return p;
        }

        [TestMethod]
        public void Disabled_ApplyAndPreview_ReturnTheAmountUnchanged_ApplyStampsActivity_PreviewDoesNot() => WithOfflineKeys(() =>
        {
            var p = DisabledPlayerWithBank(3600);
            LastCheck(p) = Time.GetUnixTime() - 10;

            Assert.AreEqual(1000L, p.PreviewOfflineExperienceBonus(1000));
            Assert.AreEqual(0L, LastEarn(p), "preview never stamps");
            Assert.AreEqual(1000L, p.ApplyOfflineExperienceBonus(1000));
            Assert.AreNotEqual(0L, LastEarn(p), "a disabled combat grant still counts as activity (so fighting is not idle)");
            Assert.IsFalse(p.IsOfflineExperienceBonusActive);

            // Control: the same bank, not disabled, boosts and stamps.
            var q = PvpTemplatePlayerTests.SeededPlayer();
            q.OfflineExperienceBonusRemaining = 3600;
            LastCheck(q) = Time.GetUnixTime() - 10;
            Assert.AreEqual(2000L, q.ApplyOfflineExperienceBonus(1000));
            Assert.AreNotEqual(0L, LastEarn(q));
        });

        [TestMethod]
        public void Disabled_Reconcile_AccruesLikeAnOptedInIdlePlayer_AndNeverDrains() => WithOfflineKeys(() =>
        {
            // same ten idle minutes, opted out vs opted in: the bank grows by the same amount
            var optedOut = DisabledPlayerWithBank(3600);
            LastCheck(optedOut) = Time.GetUnixTime() - 600;
            var projected = optedOut.GetOfflineExperienceBonusRemaining();
            optedOut.UpdateOfflineBonus();

            var optedIn = PvpTemplatePlayerTests.SeededPlayer();
            optedIn.OfflineExperienceBonusRemaining = 3600;
            LastCheck(optedIn) = Time.GetUnixTime() - 600;
            optedIn.UpdateOfflineBonus();

            var gainOut = optedOut.OfflineExperienceBonusRemaining - 3600.0;
            var gainIn = optedIn.OfflineExperienceBonusRemaining - 3600.0;
            Assert.AreEqual(600.0, gainIn, 5.0, "control: idle interval accrues");
            Assert.AreEqual(gainIn, gainOut, 5.0, "opted-out accrual matches opted-in idle accrual");
            Assert.AreEqual(optedOut.OfflineExperienceBonusRemaining, projected, 5.0, "the read-side projection agrees");

            // no drain: an earn stamp (the active window) never lowers the bank
            var drain = DisabledPlayerWithBank(3600);
            LastEarn(drain) = (long)Time.GetUnixTime();
            LastCheck(drain) = Time.GetUnixTime() - 120;
            drain.UpdateOfflineBonus();
            Assert.IsTrue(drain.OfflineExperienceBonusRemaining >= 3600.0, "no drain while disabled");

            // control: opted in with the same stamp does drain
            var cd = PvpTemplatePlayerTests.SeededPlayer();
            cd.OfflineExperienceBonusRemaining = 3600;
            LastEarn(cd) = (long)Time.GetUnixTime();
            LastCheck(cd) = Time.GetUnixTime() - 120;
            cd.UpdateOfflineBonus();
            Assert.IsTrue(cd.OfflineExperienceBonusRemaining < 3600.0, "control: active interval drains");
        });

        [TestMethod]
        public void Disabled_ActivePlay_DoesNotAccrue() => WithOfflineKeys(() =>
        {
            // fighting while opted out: the grant stamps activity, so the span is active, not idle
            var p = DisabledPlayerWithBank(3600);
            LastCheck(p) = Time.GetUnixTime() - 120;
            Assert.AreEqual(1000L, p.ApplyOfflineExperienceBonus(1000));
            p.UpdateOfflineBonus();
            Assert.AreEqual(3600.0, p.OfflineExperienceBonusRemaining, 0.001, "active play must not fill the bank");
            Assert.AreEqual(3600.0, p.GetOfflineExperienceBonusRemaining(), 0.5, "projection agrees");

            // control: the same opted-out player idle (no stamp) for 600 s does accrue
            var idle = DisabledPlayerWithBank(3600);
            LastCheck(idle) = Time.GetUnixTime() - 600;
            idle.UpdateOfflineBonus();
            Assert.AreEqual(4200.0, idle.OfflineExperienceBonusRemaining, 5.0);
        });

        [TestMethod]
        public void Disabled_AccrualRespectsTheCap() => WithOfflineKeys(() =>
        {
            var p = DisabledPlayerWithBank(Cap - 100);
            LastCheck(p) = Time.GetUnixTime() - 600;
            p.UpdateOfflineBonus();
            Assert.AreEqual((double)Cap, p.OfflineExperienceBonusRemaining, 0.001, "capped like any accrual");
        });

        [TestMethod]
        public void OptOutThenIn_BankAccruedWhileOptedOut_IsUsable() => WithOfflineKeys(() =>
        {
            var p = DisabledPlayerWithBank(0);
            LastCheck(p) = Time.GetUnixTime() - 3600;
            Assert.AreEqual(1000L, p.PreviewOfflineExperienceBonus(1000), "no boost while opted out, even with a projected bank");

            p.SetOfflineExperienceBonusDisabled(false); // settles the hour of opted-out accrual first
            Assert.AreEqual(3600.0, p.OfflineExperienceBonusRemaining, 5.0);
            Assert.AreEqual(2000L, p.ApplyOfflineExperienceBonus(1000), "the accrued bank boosts after opting back in");
        });

        [TestMethod]
        public void Reenable_ReturnsToAuto_ClearsTheEarnStamp_AndRemovesTheProperty() => WithOfflineKeys(() =>
        {
            var p = PvpTemplatePlayerTests.SeededPlayer();
            p.OfflineExperienceBonusRemaining = 3600;
            LastCheck(p) = Time.GetUnixTime();

            p.SetOfflineExperienceBonusDisabled(true);
            Assert.IsTrue(p.OfflineExperienceBonusDisabled);
            Assert.AreEqual(true, p.GetProperty(PropertyBool.OfflineExperienceBonusDisabled), "persisted as PropertyBool 9106");
            Assert.AreEqual(9106, (int)PropertyBool.OfflineExperienceBonusDisabled);

            LastEarn(p) = 12345; // stale stamp must not survive the toggle
            WasActive(p) = true;
            WasBanked(p) = false; // deliberately stale: the bank is 3600
            p.SetOfflineExperienceBonusDisabled(false);

            Assert.IsFalse(WasActive(p), "tracking restarts idle");
            Assert.IsTrue(WasBanked(p), "tracking reflects the actual bank, so no spurious exhausted/active ping");

            Assert.IsFalse(p.OfflineExperienceBonusDisabled);
            Assert.IsNull(p.GetProperty(PropertyBool.OfflineExperienceBonusDisabled), "removed, not stored as false");
            Assert.AreEqual(0L, LastEarn(p), "auto mode restarts idle");
            Assert.AreEqual(2000L, p.ApplyOfflineExperienceBonus(1000), "bonus applies again after re-enable");
            Assert.AreNotEqual(0L, LastEarn(p));
        });

        [TestMethod]
        public void Toggle_IsIdempotent_AndSettlesUnderTheOldState() => WithOfflineKeys(() =>
        {
            var p = PvpTemplatePlayerTests.SeededPlayer();
            p.OfflineExperienceBonusRemaining = 3600;
            LastEarn(p) = (long)Time.GetUnixTime();
            LastCheck(p) = Time.GetUnixTime() - 120; // two active minutes not yet reconciled

            p.SetOfflineExperienceBonusDisabled(true);
            var settled = p.OfflineExperienceBonusRemaining;
            Assert.IsTrue(settled < 3600.0, "the pending active interval drained before the opt-out");

            p.SetOfflineExperienceBonusDisabled(true); // already disabled: no change
            Assert.AreEqual(settled, p.OfflineExperienceBonusRemaining);
            Assert.IsTrue(p.OfflineExperienceBonusDisabled);
        });

        [TestMethod]
        public void Disabled_ServerSideOff_ToggleChangesNothing()
        {
            var p = PvpTemplatePlayerTests.SeededPlayer();
            try
            {
                Assert.IsTrue(PropertyManager.ModifyBool("offline_bonus_enabled", false));
                p.SetOfflineExperienceBonusDisabled(true);
                Assert.IsFalse(p.OfflineExperienceBonusDisabled);
            }
            finally
            {
                PropertyManager.ModifyBool("offline_bonus_enabled", DefaultPropertyManager.DefaultBooleanProperties["offline_bonus_enabled"].Item);
            }
        }

        [TestMethod]
        public void Disabled_LoginAccrualAndGrantsStillBank() => WithOfflineKeys(() =>
        {
            var p = DisabledPlayerWithBank(1000);
            p.LogoffTimestamp = Time.GetUnixTime() - 7200;
            p.AccrueOfflineBonus();
            Assert.IsTrue(p.OfflineExperienceBonusRemaining >= 1000.0 + 7100, "offline time still banks while disabled");

            var before = p.OfflineExperienceBonusRemaining;
            Assert.AreEqual(before + 3600.0, p.AddOfflineBonusSeconds(3600), 1.0, "grants still land while disabled");
        });
    }
}
