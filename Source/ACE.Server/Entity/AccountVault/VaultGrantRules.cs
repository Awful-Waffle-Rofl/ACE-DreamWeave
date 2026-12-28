using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Database.Models.Shard;

namespace ACE.Server.Entity.AccountVault
{
    /// <summary>
    /// Who a vault grant covers. The row names ONE character, the one the owner typed, and the grant covers
    /// every character on that character's account. The one definition, shared by the access authority
    /// (AccountVaultStore.TryGetAccess), grant and revoke, and every "shared with me" listing.
    ///
    /// FAILS CLOSED. A grantee account that cannot be resolved (deleted character, failed read) leaves only
    /// the exact character guid match, and account id 0 never matches anything.
    ///
    /// <c>accountOf</c> answers a character guid's account id from memory, or 0 when it is not known
    /// (IAccountVaultWorldSource.ResolveCharacterAccountId in the store). It is called once per row, so it
    /// must never be a database read.
    /// </summary>
    internal static class VaultGrantRules
    {
        /// <summary>True when <paramref name="grant"/> covers the character, on this owner's vault.</summary>
        internal static bool AppliesTo(AccountVaultGrant grant, uint characterGuid, uint accountId, Func<uint, uint> accountOf)
        {
            if (grant == null)
                return false;

            if (characterGuid != 0 && grant.GranteeCharacterGuid == characterGuid)
                return true;

            if (accountId == 0 || accountOf == null)
                return false;

            var granteeAccountId = accountOf(grant.GranteeCharacterGuid);

            return granteeAccountId != 0 && granteeAccountId == accountId;
        }

        /// <summary>
        /// The access one owner's grant rows give this character. Where two rows cover one account with
        /// different rights, the more permissive one wins. <paramref name="grants"/> must not be null: a
        /// failed read is the caller's to report, and is never "no rows".
        /// </summary>
        internal static VaultAccess AccessFor(IEnumerable<AccountVaultGrant> grants, uint characterGuid, uint accountId, Func<uint, uint> accountOf)
        {
            var access = VaultAccess.None;

            foreach (var grant in grants)
            {
                if (!AppliesTo(grant, characterGuid, accountId, accountOf))
                    continue;

                if (grant.CanWithdraw)
                    return VaultAccess.DepositWithdraw;

                access = VaultAccess.Deposit;
            }

            return access;
        }

        /// <summary>
        /// One owner's grant list with each grantee account once, for /mule access. The row kept is one with
        /// withdraw rights when the account has any, so its CanWithdraw is the account's effective right. A
        /// row whose account cannot be resolved stays on its own line, so it can still be seen and revoked.
        /// </summary>
        internal static List<AccountVaultGrant> OnePerGranteeAccount(IReadOnlyList<AccountVaultGrant> grants, Func<uint, uint> accountOf)
        {
            var result = new List<AccountVaultGrant>();
            var seen = new Dictionary<uint, int>();

            foreach (var grant in grants)
            {
                var accountId = accountOf(grant.GranteeCharacterGuid);

                if (accountId == 0)
                {
                    result.Add(grant);
                    continue;
                }

                if (!seen.TryGetValue(accountId, out var index))
                {
                    seen[accountId] = result.Count;
                    result.Add(grant);
                }
                else if (grant.CanWithdraw && !result[index].CanWithdraw)
                {
                    result[index] = grant;
                }
            }

            return result;
        }

        /// <summary>
        /// A grantee-keyed read with each owner once, in owner order. The row kept is a withdraw row when
        /// there is one, else the oldest, so every "shared with me" surface names the same mule the same way.
        /// </summary>
        internal static List<AccountVaultGrant> OnePerOwner(IEnumerable<AccountVaultGrant> grants)
        {
            return grants
                .GroupBy(g => g.OwnerAccountId)
                .OrderBy(g => g.Key)
                .Select(g => g.OrderByDescending(r => r.CanWithdraw).ThenBy(r => r.Id).First())
                .ToList();
        }

        /// <summary>
        /// The character guids a grantee-keyed read asks for: every character on the account, plus the asking
        /// character itself. An unresolved account (0) asks for the character alone.
        /// </summary>
        internal static List<uint> GranteeGuids(uint accountId, uint characterGuid, Func<uint, IEnumerable<uint>> charactersOnAccount)
        {
            var guids = new HashSet<uint>();

            if (characterGuid != 0)
                guids.Add(characterGuid);

            if (accountId != 0)
            {
                foreach (var guid in charactersOnAccount(accountId))
                {
                    if (guid != 0)
                        guids.Add(guid);
                }
            }

            return guids.ToList();
        }
    }
}
