using System.Collections.Generic;
using ACE.Server.WorldEvents;

namespace ACE.Server.TestYourMight
{
    /// <summary>
    /// A character offered for the contest roster, with the identity the claim gates read. AccountId 0 and an
    /// empty Ip/HouseholdKey bypass the account and IP gates, so callers must supply real session values.
    /// </summary>
    public readonly record struct TymCandidate(uint Guid, uint AccountId, string Ip, string HouseholdKey);

    /// <summary>
    /// Roster filter: event qualifiers only, one contestant per account and per household. Reuses
    /// <see cref="WorldEventClaimRules"/> so the contest gates are exactly the Weave Cache claim gates.
    /// </summary>
    public static class TymRoster
    {
        /// <param name="qualifiers">The characters allowed in; null means an admin contest where everyone is.</param>
        public static IReadOnlyList<uint> Admit(IEnumerable<TymCandidate> inArrivalOrder, ISet<uint> qualifiers,
            ISet<string> exemptIps, bool gateByAccount, bool gateByIp,
            out IReadOnlyList<(uint Guid, ClaimDenial Why)> refused)
        {
            var admitted = new List<uint>();
            var refusedList = new List<(uint Guid, ClaimDenial Why)>();
            var chars = new HashSet<uint>();
            var accounts = new HashSet<uint>();
            var ips = new HashSet<string>();

            foreach (var c in inArrivalOrder)
            {
                if (qualifiers != null && !qualifiers.Contains(c.Guid))
                    continue;

                var why = WorldEventClaimRules.Evaluate(c.Guid, c.AccountId, c.Ip, c.HouseholdKey,
                    chars, accounts, ips, exemptIps, true, gateByAccount, gateByIp);
                if (why != ClaimDenial.None)
                {
                    refusedList.Add((c.Guid, why));
                    continue;
                }

                admitted.Add(c.Guid);
                chars.Add(c.Guid);
                if (c.AccountId != 0)
                    accounts.Add(c.AccountId);
                var key = WorldEventClaimRules.NormalizeIp(c.HouseholdKey);
                if (!string.IsNullOrEmpty(key))
                    ips.Add(key);
            }

            refused = refusedList;
            return admitted;
        }
    }
}
