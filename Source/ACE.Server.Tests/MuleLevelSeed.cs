using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Database.Models.Shard;
using ACE.Server.Entity.AccountVault;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Test helper: replaces the store's XP curve and ceiling with a hand-checkable one (level L needs (L-1) x 100 XP, ceiling 300) so a
    /// test needs no dat files, and puts them back. Needed by every test that READS the store, because the level floor
    /// (MuleLevelStore.MinLevel) takes the curve's XP for level 10 for an absent or low row; unseeded, that reaches the client dat.
    /// </summary>
    internal sealed class MuleLinearCurve : IDisposable
    {
        private readonly Func<int, ulong> oldTotalFor;
        private readonly Func<int> oldCeiling;

        public MuleLinearCurve()
        {
            oldTotalFor = MuleLevelStore.TotalFor;
            oldCeiling = MuleLevelStore.Ceiling;
            MuleLevelStore.TotalFor = Total;
            MuleLevelStore.Ceiling = () => 300;
        }

        public static ulong Total(int level) => level < 1 ? 0UL : (ulong)(level - 1) * 100UL;

        public void Dispose()
        {
            MuleLevelStore.TotalFor = oldTotalFor;
            MuleLevelStore.Ceiling = oldCeiling;
        }
    }

    /// <summary>Test helper: puts account_mule_level rows behind MuleLevelStore without a database, and puts the seams back.</summary>
    internal sealed class MuleLevelSeed : IDisposable
    {
        private readonly Func<uint, (bool, List<AccountMuleLevel>)> oldLoad;
        private readonly MuleLinearCurve curve = new MuleLinearCurve();
        private readonly List<AccountMuleLevel> rows = new List<AccountMuleLevel>();

        public MuleLevelSeed()
        {
            oldLoad = MuleLevelStore.LoadSource;
            MuleLevelStore.LoadSource = id => (true, rows.Where(r => r.AccountId == id).ToList());
            MuleLevelStore.ResetForTests();
        }

        public MuleLevelSeed Add(uint accountId, uint formWcid, int level)
        {
            rows.Add(new AccountMuleLevel { AccountId = accountId, FormWcid = formWcid, Level = level });
            MuleLevelStore.ResetForTests();
            return this;
        }

        public MuleLevelSeed AddRow(AccountMuleLevel row)
        {
            rows.Add(row);
            MuleLevelStore.ResetForTests();
            return this;
        }

        public void Dispose()
        {
            MuleLevelStore.LoadSource = oldLoad;
            curve.Dispose();
            MuleLevelStore.ResetForTests();
        }
    }
}
