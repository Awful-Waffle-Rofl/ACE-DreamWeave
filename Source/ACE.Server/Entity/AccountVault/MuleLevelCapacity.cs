using System;

using ACE.Server.Managers;

namespace ACE.Server.Entity.AccountVault
{
    /// <summary>
    /// Fighting Mules: the vault and market capacity an account earns from its highest mule level
    /// (Docs/MuleVendor/2026-12-17-fighting-mules-design.md). Capacity bonus = per-level setting x (max level - 1),
    /// floored at 0. Pure arithmetic over two settings; the caller supplies the account's max level
    /// (<see cref="MuleLevelStore.AccountMaxLevel"/>, which is never below <see cref="MuleLevelStore.MinLevel"/>, so every
    /// account gets at least 5 x 9 = 45 vault entries and 1 x 9 = 9 market listings at the default settings).
    /// </summary>
    internal static class MuleLevelCapacity
    {
        internal const string VaultKey = "mule_level_vault_entries_per_level";
        internal const string ListingsKey = "mule_level_market_listings_per_level";

        internal const long DefaultVaultPerLevel = 5;
        internal const long DefaultListingsPerLevel = 1;

        /// <summary>Extra vault entries for an account whose highest mule level is <paramref name="maxLevel"/>.</summary>
        internal static int VaultEntries(int maxLevel)
            => maxLevel <= 1 ? 0 : Term(PropertyManager.GetLong(VaultKey, DefaultVaultPerLevel).Item, maxLevel);

        /// <summary>Extra market listings for an account whose highest mule level is <paramref name="maxLevel"/>.</summary>
        internal static int Listings(int maxLevel)
            => maxLevel <= 1 ? 0 : Term(PropertyManager.GetLong(ListingsKey, DefaultListingsPerLevel).Item, maxLevel);

        // A level of 1 or below returns before the setting is read. Since the mule level floor (MuleLevelStore.MinLevel, 10) the
        // store never reports a level that low, so every account reaches the settings read: it runs on every listing-cap read, but
        // PropertyManager serves a cached key from memory.
        private static int Term(long perLevel, int maxLevel)
        {
            if (perLevel <= 0 || maxLevel <= 1)
                return 0;

            if (perLevel > int.MaxValue)
                return int.MaxValue;

            var total = perLevel * (maxLevel - 1L);

            return total > int.MaxValue ? int.MaxValue : (int)total;
        }
    }
}
