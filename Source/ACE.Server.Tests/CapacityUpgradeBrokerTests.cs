using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Server.Entity.AccountVault;
using ACE.Server.Managers;
using ACE.Server.Managers.Market;

using ACE.Server.Entity.CapacityUpgrades;

namespace ACE.Server.Tests
{
    /// <summary>
    /// CapacityUpgradeBroker.Decide: the PURE decision behind both /mule upgrade and /market upgrade -
    /// no PropertyManager, no Player, no live account state. Every refusal a player can see is driven
    /// from here.
    /// </summary>
    [TestClass]
    public class CapacityUpgradeBrokerTests
    {
        private const long BaseMmd = 500;
        private const long GrowthPct = 20;
        private const long MaxCount = 100;
        private const int CurrentCap = 500;
        private const int PerUpgradeAmount = 100;

        [TestMethod]
        public void Disabled_RefusesBeforeAnythingElse()
        {
            var result = CapacityUpgradeBroker.Decide(
                enabled: false, countOk: true, owned: 0, baseMmd: BaseMmd, growthPct: GrowthPct, maxCount: MaxCount,
                currentCap: CurrentCap, perUpgradeAmount: PerUpgradeAmount, bankedPyreals: long.MaxValue, out _);

            Assert.AreEqual(CapacityUpgradeBroker.CheckResult.Disabled, result);
        }

        [TestMethod]
        public void CountUnavailable_RefusesEvenWhenEnabledAndFunded()
        {
            var result = CapacityUpgradeBroker.Decide(
                enabled: true, countOk: false, owned: 0, baseMmd: BaseMmd, growthPct: GrowthPct, maxCount: MaxCount,
                currentCap: CurrentCap, perUpgradeAmount: PerUpgradeAmount, bankedPyreals: long.MaxValue, out _);

            Assert.AreEqual(CapacityUpgradeBroker.CheckResult.CountUnavailable, result);
        }

        [TestMethod]
        public void AtMax_WhenOwnedReachesTheConfiguredMax()
        {
            var result = CapacityUpgradeBroker.Decide(
                enabled: true, countOk: true, owned: 5, baseMmd: BaseMmd, growthPct: GrowthPct, maxCount: 5,
                currentCap: CurrentCap, perUpgradeAmount: PerUpgradeAmount, bankedPyreals: long.MaxValue, out _);

            Assert.AreEqual(CapacityUpgradeBroker.CheckResult.AtMax, result);
        }

        [TestMethod]
        public void AtMax_WhenOwnedReachesTheHardMax_EvenIfConfiguredHigher()
        {
            var result = CapacityUpgradeBroker.Decide(
                enabled: true, countOk: true, owned: CapacityUpgradePricing.HardMaxPurchases, baseMmd: BaseMmd, growthPct: GrowthPct,
                maxCount: CapacityUpgradePricing.HardMaxPurchases + 50,
                currentCap: CurrentCap, perUpgradeAmount: PerUpgradeAmount, bankedPyreals: long.MaxValue, out _);

            Assert.AreEqual(CapacityUpgradeBroker.CheckResult.AtMax, result);
        }

        [TestMethod]
        public void InsufficientFunds_WhenBankIsBelowTheQuotedPrice()
        {
            Assert.IsTrue(CapacityUpgradePricing.TryQuote(0, BaseMmd, GrowthPct, MaxCount, out var mmd, out var pyreals));

            var result = CapacityUpgradeBroker.Decide(
                enabled: true, countOk: true, owned: 0, baseMmd: BaseMmd, growthPct: GrowthPct, maxCount: MaxCount,
                currentCap: CurrentCap, perUpgradeAmount: PerUpgradeAmount, bankedPyreals: pyreals - 1, out var quote);

            Assert.AreEqual(CapacityUpgradeBroker.CheckResult.InsufficientFunds, result);
            Assert.AreEqual(mmd, quote.Mmd);
            Assert.AreEqual(pyreals, quote.Pyreals);
        }

        [TestMethod]
        public void Ok_WhenEverythingClears_QuotesTheExactPriceAndCaps()
        {
            Assert.IsTrue(CapacityUpgradePricing.TryQuote(3, BaseMmd, GrowthPct, MaxCount, out var mmd, out var pyreals));

            var result = CapacityUpgradeBroker.Decide(
                enabled: true, countOk: true, owned: 3, baseMmd: BaseMmd, growthPct: GrowthPct, maxCount: MaxCount,
                currentCap: 800, perUpgradeAmount: PerUpgradeAmount, bankedPyreals: pyreals, out var quote);

            Assert.AreEqual(CapacityUpgradeBroker.CheckResult.Ok, result);
            Assert.AreEqual(3, quote.Owned);
            Assert.AreEqual(mmd, quote.Mmd);
            Assert.AreEqual(pyreals, quote.Pyreals);
            Assert.AreEqual(800, quote.CurrentCap);
            Assert.AreEqual(900, quote.NewCap, "NewCap must be CurrentCap plus exactly perUpgradeAmount");
        }

        [TestMethod]
        public void Ok_WhenBankedExactlyEqualsThePrice()
        {
            Assert.IsTrue(CapacityUpgradePricing.TryQuote(0, BaseMmd, GrowthPct, MaxCount, out _, out var pyreals));

            var result = CapacityUpgradeBroker.Decide(
                enabled: true, countOk: true, owned: 0, baseMmd: BaseMmd, growthPct: GrowthPct, maxCount: MaxCount,
                currentCap: CurrentCap, perUpgradeAmount: PerUpgradeAmount, bankedPyreals: pyreals, out _);

            Assert.AreEqual(CapacityUpgradeBroker.CheckResult.Ok, result, "exactly enough must not be treated as short");
        }

        [TestMethod]
        public void PricingUnavailable_WhenBaseCostIsMisconfiguredToZero_NeverReportsAtMax()
        {
            var result = CapacityUpgradeBroker.Decide(
                enabled: true, countOk: true, owned: 0, baseMmd: 0, growthPct: GrowthPct, maxCount: MaxCount,
                currentCap: CurrentCap, perUpgradeAmount: PerUpgradeAmount, bankedPyreals: long.MaxValue, out _);

            Assert.AreEqual(CapacityUpgradeBroker.CheckResult.PricingUnavailable, result,
                "a misconfigured price must never be reported to a player as having bought every upgrade");
        }

        [TestMethod]
        public void PricingUnavailable_WhenTheQuoteOverflows()
        {
            Assert.IsFalse(CapacityUpgradePricing.TryQuote(50, long.MaxValue, 1_000_000, MaxCount, out _, out _),
                "test setup assumption: this combination must actually overflow CostMmd");

            var result = CapacityUpgradeBroker.Decide(
                enabled: true, countOk: true, owned: 50, baseMmd: long.MaxValue, growthPct: 1_000_000, maxCount: MaxCount,
                currentCap: CurrentCap, perUpgradeAmount: PerUpgradeAmount, bankedPyreals: long.MaxValue, out _);

            Assert.AreEqual(CapacityUpgradeBroker.CheckResult.PricingUnavailable, result);
        }

        [TestMethod]
        public void AtMax_StillWinsOverPricingUnavailable_WhenOwnedIsGenuinelyAtTheMax()
        {
            // Even with a misconfigured baseMmd, an account that has already reached the max must see
            // AtMax, not PricingUnavailable - the max check runs before TryQuote is ever called.
            var result = CapacityUpgradeBroker.Decide(
                enabled: true, countOk: true, owned: 5, baseMmd: 0, growthPct: GrowthPct, maxCount: 5,
                currentCap: CurrentCap, perUpgradeAmount: PerUpgradeAmount, bankedPyreals: long.MaxValue, out _);

            Assert.AreEqual(CapacityUpgradeBroker.CheckResult.AtMax, result);
        }

        // Seeds and restores every key the mule-term tests read, including the two VaultClassTestConfig.Seed writes.
        private sealed class CapKeys : System.IDisposable
        {
            private readonly (string Key, long Value)[] longs;
            private readonly bool classStorage;
            private readonly bool salvageCombine;

            public CapKeys(long vaultCap, long listingCap, long vaultPerLevel, long listingsPerLevel)
            {
                DefaultPropertyManager.LoadDefaultProperties();

                longs = new[]
                {
                    ("account_vault_entry_cap", PropertyManager.GetLong("account_vault_entry_cap").Item),
                    ("market_max_listings_per_account", PropertyManager.GetLong("market_max_listings_per_account").Item),
                    ("mule_level_vault_entries_per_level", PropertyManager.GetLong("mule_level_vault_entries_per_level").Item),
                    ("mule_level_market_listings_per_level", PropertyManager.GetLong("mule_level_market_listings_per_level").Item),
                };
                classStorage = PropertyManager.GetBool("account_vault_class_storage").Item;
                salvageCombine = PropertyManager.GetBool("account_vault_salvage_combine").Item;

                Assert.IsTrue(PropertyManager.ModifyLong("account_vault_entry_cap", vaultCap));
                Assert.IsTrue(PropertyManager.ModifyLong("market_max_listings_per_account", listingCap));
                Assert.IsTrue(PropertyManager.ModifyLong("mule_level_vault_entries_per_level", vaultPerLevel));
                Assert.IsTrue(PropertyManager.ModifyLong("mule_level_market_listings_per_level", listingsPerLevel));
                VaultClassTestConfig.Seed();
            }

            public void Dispose()
            {
                foreach (var (key, value) in longs)
                    PropertyManager.ModifyLong(key, value);

                PropertyManager.ModifyBool("account_vault_class_storage", classStorage);
                PropertyManager.ModifyBool("account_vault_salvage_combine", salvageCombine);
            }
        }

        [TestMethod]
        public void Quote_cap_equals_enforced_cap_with_mule_term()
        {
            const uint account = 7101;

            using (new CapKeys(500, 100, 5, 1))
            using (new MuleLevelSeed().Add(account, 1003150, 10).Add(account, 1003151, 21))
            {
                try
                {
                    var store = new AccountVaultStore(account, new FakeVaultBackend(), new FakeVaultWorld());
                    store.SetCapacityUpgradeBonusEntries(2);

                    var quoted = CapacityUpgradeBroker.OtherCapFor(ACE.Database.CapacityUpgradeKind.MuleVault, account)
                        + 2 * CapacityUpgradePricing.MuleEntriesPerUpgrade;

                    Assert.AreEqual(500 + 5 * 20 + 2 * CapacityUpgradePricing.MuleEntriesPerUpgrade, store.EffectiveEntryCap, "highest level 21 gives 20 levels of bonus");
                    Assert.AreEqual(store.EffectiveEntryCap, quoted);
                }
                finally
                {
                    AccountVaultManager.ForgetStoreForTest(account);
                }
            }
        }

        [TestMethod]
        public void Market_listing_cap_includes_the_mule_level_term_once_and_the_quote_shows_it()
        {
            const uint account = 7102;

            using (new CapKeys(500, 100, 5, 1))
            using (new MuleLevelSeed().Add(account, 1003150, 11).Add(account, 1003151, 4))
            {
                // base 100 + 1 per level x (11 - 1) = 110, from literals; max across forms, not the sum
                Assert.AreEqual(110L, MarketManager.BaseListingCap(account));
                Assert.AreEqual(110, CapacityUpgradeBroker.OtherCapFor(ACE.Database.CapacityUpgradeKind.MarketListings, account));
            }

            using (new CapKeys(500, 100, 5, 1))
            using (new MuleLevelSeed())
            {
                // the mule level floor (10): an account with no rows still reads level 10, so +9 listings (1 x (10 - 1))
                Assert.AreEqual(109L, MarketManager.BaseListingCap(7103), "no mule progress: the base plus the floor level's term");
            }
        }

        [TestMethod]
        public void An_account_with_no_mule_rows_or_only_low_levels_gets_the_floor_capacity_in_vault_and_market()
        {
            const uint empty = 7106;
            const uint low = 7107;

            using (new CapKeys(500, 100, 5, 1))
            using (new MuleLevelSeed().Add(low, 1003150, 3).Add(low, 1003151, 1))
            {
                try
                {
                    // 5 x (10 - 1) = 45 vault entries and 1 x (10 - 1) = 9 listings, from literals
                    foreach (var account in new[] { empty, low })
                    {
                        Assert.AreEqual(10, MuleLevelStore.AccountMaxLevel(account), $"account {account}");
                        Assert.AreEqual(500 + 45, AccountVaultManager.GetStore(account).EffectiveEntryCap, $"vault, account {account}");
                        Assert.AreEqual(100L + 9, MarketManager.BaseListingCap(account), $"market, account {account}");
                        Assert.AreEqual(500 + 45, CapacityUpgradeBroker.OtherCapFor(ACE.Database.CapacityUpgradeKind.MuleVault, account), $"quote, account {account}");
                    }
                }
                finally
                {
                    AccountVaultManager.ForgetStoreForTest(empty);
                    AccountVaultManager.ForgetStoreForTest(low);
                }
            }
        }

        [TestMethod]
        public void Vault_quote_sum_clamps_instead_of_wrapping_with_an_absurd_per_level_setting()
        {
            const uint account = 7104;

            using (new CapKeys(500, 100, long.MaxValue / 2, 1))
            using (new MuleLevelSeed().Add(account, 1003150, 50))
            {
                Assert.AreEqual(int.MaxValue, CapacityUpgradeBroker.OtherCapFor(ACE.Database.CapacityUpgradeKind.MuleVault, account));
            }
        }

        [TestMethod]
        public void Vault_cached_term_recovers_when_the_first_mule_level_read_failed()
        {
            const uint account = 7105;

            // every store read now bounds the level by the cap, which asks the XP chart's ceiling: a hand-checkable curve keeps this test off the dats
            using (new MuleLinearCurve())
            using (new CapKeys(500, 100, 5, 1))
            {
                var oldLoad = MuleLevelStore.LoadSource;
                var oldNow = MuleLevelStore.Now;
                var clock = new System.DateTime(2026, 12, 17, 12, 0, 0, System.DateTimeKind.Utc);
                var healthy = false;

                MuleLevelStore.Now = () => clock;
                MuleLevelStore.LoadSource = id => healthy
                    ? (true, new System.Collections.Generic.List<ACE.Database.Models.Shard.AccountMuleLevel>
                        { new ACE.Database.Models.Shard.AccountMuleLevel { AccountId = id, FormWcid = 1003150, Level = 100 } })
                    : (false, null);
                MuleLevelStore.ResetForTests();

                try
                {
                    var store = AccountVaultManager.GetStore(account);
                    Assert.AreEqual(500, store.EffectiveEntryCap, "the read failed: no level term yet");

                    healthy = true;
                    clock = clock.AddSeconds(30); // past the retry cooldown

                    // any later successful read of the account (a market check, a quote) recovers the vault's term
                    Assert.AreEqual(100, MuleLevelStore.AccountMaxLevel(account));

                    Assert.AreEqual(500 + 5 * 99, store.EffectiveEntryCap);
                }
                finally
                {
                    MuleLevelStore.LoadSource = oldLoad;
                    MuleLevelStore.Now = oldNow;
                    MuleLevelStore.ResetForTests();
                    AccountVaultManager.ForgetStoreForTest(account);
                }
            }
        }
    }
}
