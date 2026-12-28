using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity;
using ACE.Entity.Enum.Properties;
using ACE.Database.Models.Auth;
using ACE.Server.Entity;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Entity.CapacityUpgrades;
using ACE.Server.Managers;
using ACE.Server.Managers.Market;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// What the quest stamp milestone ladder DOES (PR A4b): the mule vault cap, the market listing cap, the buff duration term and the
    /// pick-up speed cap, all a pure function of the ladder and the account's high-water mark, all zero when the kill switch is off or
    /// no rung is reached. The Player-free halves are driven directly; the account's characters come through the
    /// QuestStampMilestones.SnapshotSource seam (PlayerManager holds no characters in this process).
    ///
    /// Reads account_vault_entry_cap, market_max_listings_per_account, quest_stamp_milestones_enabled and the vault class keys. Every
    /// key is seeded in TestInitialize and restored in TestCleanup, and the ladder and the snapshot source are put back too.
    /// </summary>
    [TestClass]
    public class QuestStampMilestoneEffectsTests
    {
        private const uint Account = 4977;

        private IReadOnlyList<MilestoneRow> savedRows;
        private Func<uint, IEnumerable<IPlayer>> savedSource;
        private long savedVaultCap;
        private long savedListingCap;
        private bool savedEnabled;

        private long mark;

        [ClassInitialize]
        public static void ClassInit(TestContext _) => DefaultPropertyManager.LoadDefaultProperties();

        [TestInitialize]
        public void Setup()
        {
            savedRows = QuestStampMilestones.Rows;
            savedSource = QuestStampMilestones.SnapshotSource;
            savedVaultCap = PropertyManager.GetLong("account_vault_entry_cap").Item;
            savedListingCap = PropertyManager.GetLong("market_max_listings_per_account").Item;
            savedEnabled = PropertyManager.GetBool("quest_stamp_milestones_enabled").Item;

            Assert.IsTrue(PropertyManager.ModifyLong("account_vault_entry_cap", 500));
            Assert.IsTrue(PropertyManager.ModifyLong("market_max_listings_per_account", 100));
            Assert.IsTrue(PropertyManager.ModifyBool("quest_stamp_milestones_enabled", true));
            VaultClassTestConfig.Seed();

            AccountCapacityUpgradeManager.ResetForTesting(null);

            mark = 0;
            QuestStampMilestones.SetRows(Ladder());
            QuestStampMilestones.SnapshotSource = _ => new List<IPlayer> { new FakeChar(() => mark), new FakeChar(() => 0) };
        }

        [TestCleanup]
        public void Cleanup()
        {
            QuestStampMilestones.SetRows(savedRows);
            QuestStampMilestones.SnapshotSource = savedSource;
            PropertyManager.ModifyLong("account_vault_entry_cap", savedVaultCap);
            PropertyManager.ModifyLong("market_max_listings_per_account", savedListingCap);
            PropertyManager.ModifyBool("quest_stamp_milestones_enabled", savedEnabled);
            AccountCapacityUpgradeManager.ResetForTesting(null);
            AccountVaultManager.ForgetStoreForTest(Account);
        }

        private static MilestoneRow Row(uint at, params (string kind, double amount)[] effects)
            => new MilestoneRow(at, effects.Select(e => new MilestoneEffect(e.kind, e.amount)).ToList(), null, $"row {at}");

        /// <summary>A short ladder with every kind: mule 400 and 1250, market 600, buff 900, pickup 1500 and 3000.</summary>
        private static IReadOnlyList<MilestoneRow> Ladder() => new[]
        {
            Row(400, (QuestStampMilestones.KindMule, 100)),
            Row(600, (QuestStampMilestones.KindMarket, 5)),
            Row(900, (QuestStampMilestones.KindBuffDuration, 0.05)),
            Row(1250, (QuestStampMilestones.KindMule, 100)),
            Row(1500, (QuestStampMilestones.KindPickupCap, 0.25)),
            Row(3000, (QuestStampMilestones.KindPickupCap, 0.25), (QuestStampMilestones.KindBuffDuration, 0.05)),
        };

        private static void SetEnabled(bool on) => Assert.IsTrue(PropertyManager.ModifyBool("quest_stamp_milestones_enabled", on));

        private AccountVaultStore NewStore() => new AccountVaultStore(Account, new FakeVaultBackend(), new FakeVaultWorld());

        // ---------------- mule vault ----------------

        [TestMethod]
        public void Vault_Cap_IsBasePlusAugsPlusUpgradesPlusMilestone()
        {
            var store = NewStore();

            store.SetMuleSpaceBonusEntries(3);
            store.SetCapacityUpgradeBonusEntries(2);
            store.SetQuestStampMilestoneEntries(200);

            Assert.AreEqual(500 + 3 * CustomAugBroker.MuleSpaceEntriesPerAug + 2 * CapacityUpgradePricing.MuleEntriesPerUpgrade + 200, store.EffectiveEntryCap);
        }

        [TestMethod]
        public void Vault_Cap_AtZeroMilestones_IsExactlyWhatItWasBefore()
        {
            // the ladder is loaded and the switch is on, but the account has reached no rung
            mark = 399;
            var store = NewStore();
            store.RefreshCapacityBonuses();

            Assert.AreEqual(AccountVaultStore.BaseEntryCap, store.EffectiveEntryCap);

            store.SetMuleSpaceBonusEntries(3);
            store.SetCapacityUpgradeBonusEntries(2);
            Assert.AreEqual(500 + 300 + 200, store.EffectiveEntryCap, "augs and upgrades alone are unchanged");

            QuestStampMilestones.SetRows(Array.Empty<MilestoneRow>());
            mark = 5000;
            store.RefreshCapacityBonuses();
            store.SetMuleSpaceBonusEntries(3);
            store.SetCapacityUpgradeBonusEntries(2);
            Assert.AreEqual(500 + 300 + 200, store.EffectiveEntryCap, "an empty ladder grants nothing at any mark");
        }

        [TestMethod]
        public void Vault_Refresh_ReadsTheAccountsHighWaterThroughTheLadder()
        {
            mark = 1250;
            var store = NewStore();

            Assert.AreEqual(500 + 200, store.EffectiveEntryCap, "the constructor already refreshes");

            mark = 400;
            store.RefreshCapacityBonuses();
            Assert.AreEqual(500 + 100, store.EffectiveEntryCap, "a refresh re-derives from the current mark");
        }

        [TestMethod]
        public void Vault_KillSwitch_AppliesAtTheNextCapRead_WithoutARefresh()
        {
            mark = 1250;
            var store = NewStore();
            Assert.AreEqual(700, store.EffectiveEntryCap);

            SetEnabled(false);
            Assert.AreEqual(500, store.EffectiveEntryCap, "off: the cached total is ignored");

            SetEnabled(true);
            Assert.AreEqual(700, store.EffectiveEntryCap, "on again: nothing was lost");
        }

        [TestMethod]
        public void Vault_ACrossing_RefreshesTheLiveStoreWithoutARelog()
        {
            var store = AccountVaultManager.GetStore(Account);
            Assert.AreEqual(500, store.EffectiveEntryCap);

            // what RaiseQuestStampHighWater does: write the stored mark, then run the hook
            mark = 400;
            Assert.AreEqual(500, store.EffectiveEntryCap, "no refresh yet, no change");

            QuestStampMilestones.RefreshAccountEffects(Account);

            Assert.AreEqual(600, store.EffectiveEntryCap);
        }

        [TestMethod]
        public void Hooks_BothCallTheRefresh_AndTheRefreshReachesTheVaultManager()
        {
            var player = ReadRepo("Source/ACE.Server/WorldObjects/Player_QuestStamps.cs");
            var entity = ReadRepo("Source/ACE.Server/Entity/QuestStampMilestones.cs");

            StringAssert.Contains(player, "OnQuestStampMilestoneCrossed(MilestoneRow row) => RefreshQuestStampMilestoneEffects();");
            StringAssert.Contains(player, "OnQuestStampMilestonesRefreshed() => RefreshQuestStampMilestoneEffects();");
            StringAssert.Contains(player, "QuestStampMilestones.RefreshAccountEffects(Account?.AccountId ?? 0);");
            StringAssert.Contains(entity, "RefreshAccountEffects(uint accountId) => AccountVaultManager.RefreshCapacityBonuses(accountId);");
        }

        // ---------------- /mule upgrade quote ----------------

        [TestMethod]
        public void MuleUpgradeQuote_OtherCapPlusUpgrades_EqualsTheEnforcedCap_WithAMilestoneBonus()
        {
            mark = 1250;
            var store = NewStore();
            // augmentations come from PlayerManager, which is empty here, so only the upgrade count is set by hand
            store.SetCapacityUpgradeBonusEntries(3);

            var quoted = CapacityUpgradeBroker.OtherCapFor(ACE.Database.CapacityUpgradeKind.MuleVault, Account)
                + 3 * CapacityUpgradePricing.MuleEntriesPerUpgrade;

            Assert.AreEqual(store.EffectiveEntryCap, quoted);
        }

        [TestMethod]
        public void MuleUpgradeQuote_StillMatches_WithTheKillSwitchOffAndAtZero()
        {
            var store = NewStore();
            Assert.AreEqual(store.EffectiveEntryCap, CapacityUpgradeBroker.OtherCapFor(ACE.Database.CapacityUpgradeKind.MuleVault, Account), "no rung reached");

            mark = 1250;
            store.RefreshCapacityBonuses();
            SetEnabled(false);
            Assert.AreEqual(500, store.EffectiveEntryCap);
            Assert.AreEqual(500, CapacityUpgradeBroker.OtherCapFor(ACE.Database.CapacityUpgradeKind.MuleVault, Account));
        }

        // ---------------- market listings ----------------

        [TestMethod]
        public void Market_Cap_AddsTheMilestoneTerm_ToBaseAndUpgrades()
        {
            mark = 600;
            Assert.AreEqual(105, MarketManager.EffectiveListingCap(Account));

            var bank = new FakeAccountBankBackend();
            var storage = new FakeCapacityUpgradeStorage(bank);
            storage.Counts[(Account, ACE.Database.CapacityUpgradeKind.MarketListings)] = 3;
            AccountBankManager.ResetForTesting(bank);
            AccountCapacityUpgradeManager.ResetForTesting(storage);

            try
            {
                Assert.AreEqual(100 + 5 + 3 * CapacityUpgradePricing.ListingsPerUpgrade, MarketManager.EffectiveListingCap(Account));
                Assert.AreEqual(MarketManager.EffectiveListingCap(Account),
                    CapacityUpgradeBroker.OtherCapFor(ACE.Database.CapacityUpgradeKind.MarketListings, Account) + 3 * CapacityUpgradePricing.ListingsPerUpgrade,
                    "the upgrade quote and the enforced cap agree");
            }
            finally
            {
                AccountCapacityUpgradeManager.ResetForTesting(null);
                AccountBankManager.ResetForTesting(null);
            }
        }

        [TestMethod]
        public void Market_Cap_AtZeroOrWithTheSwitchOff_IsTheOldCap()
        {
            mark = 599;
            Assert.AreEqual(100, MarketManager.EffectiveListingCap(Account));

            mark = 5000;
            SetEnabled(false);
            Assert.AreEqual(100, MarketManager.EffectiveListingCap(Account));
            Assert.AreEqual(100, CapacityUpgradeBroker.OtherCapFor(ACE.Database.CapacityUpgradeKind.MarketListings, Account));

            SetEnabled(true);
            Assert.AreEqual(105, MarketManager.EffectiveListingCap(Account), "the market reads live, so a crossing needs no refresh");
        }

        // ---------------- buff duration ----------------

        [TestMethod]
        public void Duration_MilestoneTerm_JoinsTheSameAdditiveTerm()
        {
            const double perCustom = 0.10;

            Assert.AreEqual(1.05f, CustomAugmentations.SpellDurationMultiplier(0, 0, perCustom, 0.05), 1e-6);
            // 1 + 1 retail (0.2) + 2 custom (0.2) + 0.15 milestone, all in one sum, not a product
            Assert.AreEqual(1.55f, CustomAugmentations.SpellDurationMultiplier(1, 2, perCustom, 0.15), 1e-6);
            Assert.AreNotEqual(CustomAugmentations.SpellDurationMultiplier(1, 2, perCustom) * 1.15f, CustomAugmentations.SpellDurationMultiplier(1, 2, perCustom, 0.15), 1e-4);
        }

        [TestMethod]
        public void Duration_AtZeroMilestone_IsBitForBitTheOldMultiplier()
        {
            foreach (var retail in new[] { 0, 1, 3, 5 })
            foreach (var custom in new[] { 0, 1, 4, 20 })
            foreach (var per in new[] { 0.0, 0.05, 0.10, 0.3333333 })
            {
                var old = CustomAugmentations.SpellDurationMultiplier(retail, custom, per);

                Assert.AreEqual(old, CustomAugmentations.SpellDurationMultiplier(retail, custom, per, 0), $"{retail}/{custom}/{per}");
                Assert.AreEqual(CustomAugmentations.HasSpellDurationAug(retail, custom), CustomAugmentations.HasSpellDurationAug(retail, custom, 0));
            }
        }

        [TestMethod]
        public void Duration_BadMilestoneBonus_CanNeverShortenASpell()
        {
            Assert.AreEqual(1.0f, CustomAugmentations.SpellDurationMultiplier(0, 0, 0.1, -0.5));
            Assert.AreEqual(1.0f, CustomAugmentations.SpellDurationMultiplier(0, 0, 0.1, double.NaN));
            Assert.AreEqual(1.0f, CustomAugmentations.SpellDurationMultiplier(0, 0, 0.1, double.PositiveInfinity));
            Assert.IsFalse(CustomAugmentations.HasSpellDurationAug(0, 0, double.NaN));
        }

        [TestMethod]
        public void Duration_AMilestoneOnlyCaster_PassesTheGuard()
        {
            Assert.IsFalse(CustomAugmentations.HasSpellDurationAug(0, 0), "the old guard would skip the whole term");
            Assert.IsTrue(CustomAugmentations.HasSpellDurationAug(0, 0, 0.05));
        }

        [TestMethod]
        public void Duration_BonusFollowsTheLadderAndTheKillSwitch()
        {
            mark = 899;
            Assert.AreEqual(0.0, QuestStampMilestones.ActiveAccountTotals(Account).BuffDuration);

            mark = 900;
            Assert.AreEqual(1.05f, CustomAugmentations.SpellDurationMultiplier(0, 0, 0.1, QuestStampMilestones.ActiveAccountTotals(Account).BuffDuration), 1e-6);

            mark = 3000;
            Assert.AreEqual(1.10f, CustomAugmentations.SpellDurationMultiplier(0, 0, 0.1, QuestStampMilestones.ActiveAccountTotals(Account).BuffDuration), 1e-6);

            SetEnabled(false);
            var off = QuestStampMilestones.ActiveAccountTotals(Account).BuffDuration;
            Assert.AreEqual(0.0, off);
            Assert.AreEqual(1.0f, CustomAugmentations.SpellDurationMultiplier(0, 0, 0.1, off));
            Assert.IsFalse(CustomAugmentations.HasSpellDurationAug(0, 0, off));
        }

        [TestMethod]
        public void Duration_AllThreeSites_PassThePlayersMilestoneBonus()
        {
            foreach (var file in new[] { "Source/ACE.Server/WorldObjects/Managers/EnchantmentManager.cs", "Source/ACE.Server/Entity/AddEnchantmentResult.cs" })
            {
                var text = ReadRepo(file);
                var guards = text.Split("CustomAugmentations.HasSpellDurationAug(").Length - 1;
                var withBonus = text.Split("player.AugmentationSpellDurationCustom, player.QuestStampBuffDurationBonus)").Length - 1;
                var terms = text.Split("CustomAugmentations.SpellDurationMultiplier(").Length - 1;
                var termsWithBonus = text.Split("CustomAugBroker.SpellDurationBonus, player.QuestStampBuffDurationBonus)").Length - 1;

                Assert.AreEqual(guards, withBonus, file + " guards");
                Assert.AreEqual(terms, termsWithBonus, file + " terms");
                Assert.IsTrue(terms > 0);
            }
        }

        // ---------------- pick-up speed ----------------

        [TestMethod]
        public void Pickup_Max_RisesByTheCapPerRung_AndIsStillHardClamped()
        {
            Assert.AreEqual(3.0, PickupSpeed.RaiseMax(3.0, QuestStampMilestones.TotalsAt(Ladder(), 1499).PickupCap));
            Assert.AreEqual(3.25, PickupSpeed.RaiseMax(3.0, QuestStampMilestones.TotalsAt(Ladder(), 1500).PickupCap), 1e-9);
            Assert.AreEqual(3.5, PickupSpeed.RaiseMax(3.0, QuestStampMilestones.TotalsAt(Ladder(), 3000).PickupCap), 1e-9);

            Assert.AreEqual(10.0, PickupSpeed.RaiseMax(9.9, 0.5), "never past the hard 10 clamp");
            Assert.AreEqual(10.0, PickupSpeed.RaiseMax(12.0, 0.25), "a mis-set max clamps first, then the raise cannot pass 10");
            Assert.AreEqual(1.25, PickupSpeed.RaiseMax(0.5, 0.25), "a max below 1 is read as 1, then raised");
            Assert.AreEqual(1.25, PickupSpeed.RaiseMax(double.NaN, 0.25), "a non-finite max is read as 1, then raised");
        }

        [TestMethod]
        public void Pickup_ZeroRaise_ReturnsTheConfiguredMaxUnchanged()
        {
            foreach (var max in new[] { 3.0, 0.5, 12.0, double.NaN, double.PositiveInfinity })
            {
                Assert.AreEqual(max, PickupSpeed.RaiseMax(max, 0.0));
                Assert.AreEqual(max, PickupSpeed.RaiseMax(max, -1.0));
                Assert.AreEqual(max, PickupSpeed.RaiseMax(max, double.NaN));
            }
        }

        [TestMethod]
        public void Pickup_RaisedMax_LiftsTheComposedSpeedCeiling()
        {
            // five boons at 0.5 would compose 3.5x; the default 3.0 cap holds it, one rung lifts it to 3.25
            var capped = PickupSpeed.Compute(1.0, 5, 0.5, 0, 0, PickupSpeed.RaiseMax(3.0, 0));
            var raised = PickupSpeed.Compute(1.0, 5, 0.5, 0, 0, PickupSpeed.RaiseMax(3.0, 0.25));

            Assert.AreEqual(3.0, capped, 1e-9);
            Assert.AreEqual(3.25, raised, 1e-9);
            Assert.AreEqual(10.0, PickupSpeed.Compute(1.0, 100, 0.5, 0, 0, PickupSpeed.RaiseMax(9.9, 5)), 1e-9);
        }

        [TestMethod]
        public void Pickup_StatusLine_NamesTheRaisedCap_OnlyWhenRaised()
        {
            Assert.IsNull(PickupSpeed.FormatMilestoneCapLine(3.0, 0));
            StringAssert.Contains(PickupSpeed.FormatMilestoneCapLine(3.0, 0.5), "cap 3.50x");
        }

        [TestMethod]
        public void Pickup_AllFourMaxReads_GoThroughTheRaisedMax()
        {
            var text = ReadRepo("Source/ACE.Server/WorldObjects/Player_PickupBoons.cs");

            Assert.AreEqual(4, text.Split("var max = PickupSpeedMax();").Length - 1);
            Assert.AreEqual(2, text.Split("PropertyManager.GetDouble(\"pickup_animation_speed_max\")").Length - 1, "the helper and the status line's configured-cap read");
        }

        // ---------------- per-character decisions (kill switch and PvP suppression) ----------------

        private static MilestoneTotals All() => QuestStampMilestones.TotalsAt(Ladder(), 3000);

        [TestMethod]
        public void BuffBonusFor_IsZeroWhenSwitchedOffOrSuppressed()
        {
            Assert.AreEqual(0.10, QuestStampMilestones.BuffBonusFor(All(), enabled: true, suppressed: false), 1e-9);
            Assert.AreEqual(0.0, QuestStampMilestones.BuffBonusFor(All(), enabled: false, suppressed: false), "kill switch off");
            Assert.AreEqual(0.0, QuestStampMilestones.BuffBonusFor(All(), enabled: true, suppressed: true), "PvP-templated, PK facet or arena pick-up mask");
            Assert.AreEqual(0.0, QuestStampMilestones.BuffBonusFor(All(), enabled: false, suppressed: true));
        }

        [TestMethod]
        public void PickupCapRaiseFor_IsZeroWhenSwitchedOffOrSuppressed()
        {
            Assert.AreEqual(0.50, QuestStampMilestones.PickupCapRaiseFor(All(), enabled: true, suppressed: false), 1e-9);
            Assert.AreEqual(0.0, QuestStampMilestones.PickupCapRaiseFor(All(), enabled: false, suppressed: false));
            Assert.AreEqual(0.0, QuestStampMilestones.PickupCapRaiseFor(All(), enabled: true, suppressed: true));
        }

        [TestMethod]
        public void PickupMaxFor_AndTheStatusLine_FollowTheSameRule()
        {
            Assert.AreEqual(3.5, QuestStampMilestones.PickupMaxFor(3.0, All(), true, false), 1e-9);
            Assert.AreEqual(3.0, QuestStampMilestones.PickupMaxFor(3.0, All(), true, true), "suppressed: exactly the configured max");
            Assert.AreEqual(3.0, QuestStampMilestones.PickupMaxFor(3.0, All(), false, false), "switched off: exactly the configured max");
            Assert.AreEqual(12.0, QuestStampMilestones.PickupMaxFor(12.0, All(), true, true), "an untouched max is returned unchanged, even a mis-set one");
            Assert.AreEqual(3.0, QuestStampMilestones.PickupMaxFor(3.0, QuestStampMilestones.ZeroTotals, true, false));

            StringAssert.Contains(QuestStampMilestones.PickupCapStatusLine(3.0, All(), true, false), "cap 3.50x");
            Assert.IsNull(QuestStampMilestones.PickupCapStatusLine(3.0, All(), true, true), "no milestone line on the facet or in the arena");
            Assert.IsNull(QuestStampMilestones.PickupCapStatusLine(3.0, All(), false, false));
            Assert.IsNull(QuestStampMilestones.PickupCapStatusLine(3.0, QuestStampMilestones.ZeroTotals, true, false));
        }

        [TestMethod]
        public void PlayerConsumers_PassTheSharedSuppressionPredicate_ToTheDecisions()
        {
            var player = ReadRepo("Source/ACE.Server/WorldObjects/Player_QuestStamps.cs");
            var boons = ReadRepo("Source/ACE.Server/WorldObjects/Player_PickupBoons.cs");

            StringAssert.Contains(player, "QuestStampPowerSuppressed => IsPvpTemplated || PickupBoonSuppressed;");
            StringAssert.Contains(player, "QuestStampMilestones.BuffBonusFor(raw, QuestStampMilestones.Enabled, QuestStampPowerSuppressed)");
            StringAssert.Contains(boons, "QuestStampMilestones.PickupMaxFor(configured, raw, QuestStampMilestones.Enabled, QuestStampPowerSuppressed)");
            StringAssert.Contains(boons, "QuestStampMilestones.PickupCapStatusLine(");
            Assert.AreEqual(2, boons.Split("QuestStampPowerSuppressed").Length - 1, "the cap and the status line both pass it");
        }

        // ---------------- ladder reload and the snapshot short-circuit ----------------

        [TestMethod]
        public void LadderReload_RefreshesLoadedStores_SoTheQuoteAndTheEnforcedCapAgree()
        {
            mark = 1250;
            var store = AccountVaultManager.GetStore(Account);
            Assert.AreEqual(700, store.EffectiveEntryCap);

            // an @questguides reload retunes the mule rungs to +200 each; the quote reads the ladder live
            QuestStampMilestones.SetRows(new[]
            {
                Row(400, (QuestStampMilestones.KindMule, 200)),
                Row(1250, (QuestStampMilestones.KindMule, 200)),
            });

            var quoted = CapacityUpgradeBroker.OtherCapFor(ACE.Database.CapacityUpgradeKind.MuleVault, Account);
            Assert.AreEqual(900, quoted);
            Assert.AreEqual(700, store.EffectiveEntryCap, "stale until the reload hook runs");

            AccountVaultManager.RefreshAllCapacityBonuses();

            Assert.AreEqual(quoted, store.EffectiveEntryCap);
        }

        [TestMethod]
        public void LadderReload_CallsTheRefresh_AfterReleasingTheReloadLock()
        {
            var text = ReadRepo("Source/ACE.Server/Entity/QuestStampMilestones.cs");
            var reload = text.Substring(text.IndexOf("public static int Reload(", StringComparison.Ordinal));

            var call = reload.IndexOf("AccountVaultManager.RefreshAllCapacityBonuses();", StringComparison.Ordinal);
            Assert.IsTrue(call > 0, "Reload refreshes the loaded vault stores");
            Assert.IsTrue(call > reload.IndexOf("SetRows(fresh);", StringComparison.Ordinal), "after the new ladder is live");
            Assert.IsTrue(call > reload.IndexOf("count = fresh.Count;", StringComparison.Ordinal) && reload.IndexOf("lock (reloadLock)", StringComparison.Ordinal) < reload.IndexOf("count = fresh.Count;", StringComparison.Ordinal));
            Assert.IsTrue(reload.Substring(0, call).Split('}').Length > 3, "outside the lock block");
        }

        [TestMethod]
        public void LiveAccountTotals_DoNotTouchPlayerManager_WhenOffOrTheLadderIsEmpty()
        {
            var calls = 0;
            QuestStampMilestones.SnapshotSource = _ => { calls++; return new List<IPlayer> { new FakeChar(() => mark) }; };
            mark = 600;

            Assert.AreEqual(5, QuestStampMilestones.ActiveAccountTotals(Account).Market);
            Assert.AreEqual(1, calls, "control: the snapshot is read when it has to be");

            calls = 0;
            SetEnabled(false);
            Assert.AreEqual(QuestStampMilestones.ZeroTotals, QuestStampMilestones.ActiveAccountTotals(Account));
            Assert.AreEqual(0, calls, "kill switch off");

            SetEnabled(true);
            QuestStampMilestones.SetRows(Array.Empty<MilestoneRow>());
            Assert.AreEqual(QuestStampMilestones.ZeroTotals, QuestStampMilestones.ActiveAccountTotals(Account));
            Assert.AreEqual(QuestStampMilestones.ZeroTotals, QuestStampMilestones.AccountTotals(Account));
            Assert.AreEqual(0, calls, "empty ladder");
        }

        // ---------------- helpers ----------------

        private static string ReadRepo(string relative)
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);

            while (dir != null)
            {
                var candidate = Path.Combine(dir.FullName, relative.Replace('/', Path.DirectorySeparatorChar));

                if (File.Exists(candidate))
                    return File.ReadAllText(candidate);

                dir = dir.Parent;
            }

            Assert.Fail($"Could not find {relative} by walking up from {AppContext.BaseDirectory}.");
            return null;
        }

        private sealed class FakeChar : IPlayer
        {
            private readonly Func<long> storedMark;

            public FakeChar(Func<long> storedMark) => this.storedMark = storedMark;

            public ObjectGuid Guid => new ObjectGuid(1);
            public Account Account => null;
            public string Name => "fake";
            public int? Level => 1;
            public int? Heritage => null;
            public int? Gender => null;
            public bool IsDeleted => false;
            public bool IsPendingDeletion => false;
            public uint? MonarchId { get; set; }
            public uint? PatronId { get; set; }
            public ulong AllegianceXPCached { get; set; }
            public ulong AllegianceXPGenerated { get; set; }
            public int? AllegianceRank { get; set; }
            public int? AllegianceOfficerRank { get; set; }
            public bool ExistedBeforeAllegianceXpChanges { get; set; }
            public uint? HouseId { get; set; }
            public uint? HouseInstance { get; set; }
            public int? HousePurchaseTimestamp { get; set; }
            public int? HouseRentTimestamp { get; set; }
            public Allegiance Allegiance { get; set; }
            public AllegianceNode AllegianceNode { get; set; }

            public bool? GetProperty(PropertyBool property) => null;
            public uint? GetProperty(PropertyDataId property) => null;
            public double? GetProperty(PropertyFloat property) => null;
            public uint? GetProperty(PropertyInstanceId property) => null;
            public int? GetProperty(PropertyInt property) => null;
            public long? GetProperty(PropertyInt64 property) => property == PropertyInt64.AccountQuestStampHighWater ? storedMark() : (long?)null;
            public string GetProperty(PropertyString property) => null;

            public void SetProperty(PropertyBool property, bool value) { }
            public void SetProperty(PropertyDataId property, uint value) { }
            public void SetProperty(PropertyFloat property, double value) { }
            public void SetProperty(PropertyInstanceId property, uint value) { }
            public void SetProperty(PropertyInt property, int value) { }
            public void SetProperty(PropertyInt64 property, long value) { }
            public void SetProperty(PropertyString property, string value) { }

            public void RemoveProperty(PropertyBool property) { }
            public void RemoveProperty(PropertyDataId property) { }
            public void RemoveProperty(PropertyFloat property) { }
            public void RemoveProperty(PropertyInstanceId property) { }
            public void RemoveProperty(PropertyInt property) { }
            public void RemoveProperty(PropertyInt64 property) { }
            public void RemoveProperty(PropertyString property) { }

            public uint GetCurrentLoyalty() => 0;
            public uint GetCurrentLeadership() => 0;

            public void SaveBiotaToDatabase(bool enqueueSave = true) { }
            public void UpdateProperty(PropertyInstanceId prop, uint? value, bool broadcast = false) { }
        }
    }
}
