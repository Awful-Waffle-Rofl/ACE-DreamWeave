using System.Collections.Generic;
using System.Text.RegularExpressions;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Server.Entity.AccountVault;
using ACE.Server.Tests.ThreadDungeons;

using Verdict = ACE.Server.Entity.AccountVault.MuleSummonHandler.SummonAreaVerdict;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Fighting Mules: the whole truth table of <see cref="MuleSummonRouting.Decide"/>. The expected column is written out by hand,
    /// row by row, NOT computed by a second implementation of the rule, so a change to the rule moves exactly the rows it should.
    /// </summary>
    [TestClass]
    public class MuleSummonRoutingTests
    {
        private const MuleSummonRoute V = MuleSummonRoute.Vendor;
        private const MuleSummonRoute C = MuleSummonRoute.Combat;
        private const MuleSummonRoute R = MuleSummonRoute.Refuse;

        // verdict, allowlistConfigured, combatAreaRefused, combatEnabled, ownAccount -> route
        private static readonly (Verdict Verdict, bool Allowlist, bool AreaRefused, bool Enabled, bool Own, MuleSummonRoute Expected)[] Table =
        {
            // a vault-denylisted landblock is refused whatever else is true (existing behaviour, kept)
            (Verdict.Denylisted, true,  false, true,  true,  R),
            (Verdict.Denylisted, true,  false, true,  false, R),
            (Verdict.Denylisted, true,  true,  true,  true,  R),
            (Verdict.Denylisted, true,  false, false, true,  R),
            (Verdict.Denylisted, false, false, true,  true,  R),
            (Verdict.Denylisted, false, true,  false, false, R),

            // allowlisted or housing (Permitted) is the vendor, for anyone, combat on or off
            (Verdict.Permitted,  true,  false, true,  true,  V),
            (Verdict.Permitted,  true,  false, true,  false, V),
            (Verdict.Permitted,  true,  true,  true,  true,  V),
            (Verdict.Permitted,  true,  false, false, true,  V),
            (Verdict.Permitted,  true,  true,  false, false, V),

            // no allowlist configured: the vendor everywhere, today's behaviour (an empty allowlist is not "nothing allowed")
            (Verdict.Permitted,  false, false, true,  true,  V),
            (Verdict.Permitted,  false, false, true,  false, V),
            (Verdict.Permitted,  false, true,  true,  true,  V),
            (Verdict.Permitted,  false, false, false, true,  V),
            (Verdict.OutsideAllowlist, false, false, true, true, V),

            // outside a configured allowlist: the combat mule for the summoner's own account only, with combat on, in a fightable area
            (Verdict.OutsideAllowlist, true, false, true,  true,  C),
            (Verdict.OutsideAllowlist, true, false, true,  false, R),
            (Verdict.OutsideAllowlist, true, true,  true,  true,  R),
            (Verdict.OutsideAllowlist, true, true,  true,  false, R),
            (Verdict.OutsideAllowlist, true, false, false, true,  R),
            (Verdict.OutsideAllowlist, true, false, false, false, R),
            (Verdict.OutsideAllowlist, true, true,  false, true,  R),
            (Verdict.OutsideAllowlist, true, true,  false, false, R),
        };

        [TestMethod]
        public void Decide_matches_the_hand_written_truth_table()
        {
            var failures = new List<string>();

            foreach (var row in Table)
            {
                var actual = MuleSummonRouting.Decide(row.Verdict, row.Allowlist, row.AreaRefused, row.Enabled, row.Own);

                if (actual != row.Expected)
                    failures.Add($"{row.Verdict} allowlist={row.Allowlist} areaRefused={row.AreaRefused} enabled={row.Enabled} own={row.Own}: expected {row.Expected}, got {actual}");
            }

            Assert.AreEqual(0, failures.Count, string.Join("\n", failures));
        }

        [TestMethod]
        public void Vault_denylisted_is_Refuse_even_when_combat_is_enabled_and_it_is_the_own_account()
        {
            Assert.AreEqual(R, MuleSummonRouting.Decide(Verdict.Denylisted, true, false, true, true));
        }

        [TestMethod]
        public void Empty_allowlist_is_Vendor_not_Refuse()
        {
            Assert.AreEqual(V, MuleSummonRouting.Decide(Verdict.OutsideAllowlist, false, false, true, true));
            Assert.AreEqual(V, MuleSummonRouting.Decide(Verdict.Permitted, false, false, true, true));
        }

        [TestMethod]
        public void A_shared_vault_is_never_the_combat_mule()
        {
            Assert.AreEqual(R, MuleSummonRouting.Decide(Verdict.OutsideAllowlist, true, false, true, false));
        }

        // bare, ownAccount, combatEnabled, verdict, verdict without the housing rule -> say housing is why
        [TestMethod]
        public void The_housing_notice_truth_table()
        {
            var failures = new List<string>();
            var rows = 0;

            foreach (var bare in new[] { true, false })
            foreach (var own in new[] { true, false })
            foreach (var enabled in new[] { true, false })
            foreach (var verdict in new[] { Verdict.Permitted, Verdict.OutsideAllowlist, Verdict.Denylisted })
            foreach (var without in new[] { Verdict.Permitted, Verdict.OutsideAllowlist, Verdict.Denylisted })
            {
                // exactly one of the 72 rows speaks: a bare /mule, own account, combat on, permitted, and only by housing
                var expected = bare && own && enabled && verdict == Verdict.Permitted && without == Verdict.OutsideAllowlist;
                var actual = MuleSummonRouting.OpenedOnlyBecauseOfHousing(bare, own, enabled, verdict, without);
                rows++;

                if (actual != expected)
                    failures.Add($"bare={bare} own={own} enabled={enabled} verdict={verdict} without={without}: got {actual}");
            }

            Assert.AreEqual(72, rows);
            Assert.AreEqual(0, failures.Count, string.Join("\n", failures));
        }

        [TestMethod]
        public void The_housing_notice_says_nothing_where_the_allowlist_or_no_allowlist_permits_the_vendor()
        {
            // Marketplace, Town Network and Drift are allowlisted, and an unconfigured allowlist permits everywhere: asked without the
            // housing rule they still read Permitted
            Assert.IsFalse(MuleSummonRouting.OpenedOnlyBecauseOfHousing(true, true, true, Verdict.Permitted, Verdict.Permitted));
            Assert.IsTrue(MuleSummonRouting.OpenedOnlyBecauseOfHousing(true, true, true, Verdict.Permitted, Verdict.OutsideAllowlist));
        }

        [TestMethod]
        public void A_bare_mule_that_opens_the_vault_asks_the_rule_without_housing_and_sends_the_line()
        {
            // secondary pin: TrySummonMuleRouted cannot open a vendor in a unit test host (no live landblock)
            var body = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_Mule_Vendor.cs");

            Assert.IsTrue(Regex.IsMatch(body,
                @"QueueEndCombatMule\(""vendor""\);\s*if \(MuleSummonRouting\.OpenedOnlyBecauseOfHousing\(string\.IsNullOrWhiteSpace\(playerName\), ownAccount, combatEnabled, verdict,\s*MuleSummonHandler\.CheckSummonArea\(Location, _ => false\)\)\)\s*SendMuleChat\(MuleCombatText\.VaultOpenedNearHousing\);"),
                "the line follows a SUCCESSFUL vendor summon, with the routing's own facts");
            Assert.AreEqual("You are near housing, so your mule opened its vault here. Away from houses it will fight beside you.", MuleCombatText.VaultOpenedNearHousing);
        }

        [TestMethod]
        public void Combat_requires_every_one_of_its_conditions()
        {
            Assert.AreEqual(C, MuleSummonRouting.Decide(Verdict.OutsideAllowlist, true, false, true, true));
            Assert.AreEqual(R, MuleSummonRouting.Decide(Verdict.OutsideAllowlist, true, true, true, true), "area refused");
            Assert.AreEqual(R, MuleSummonRouting.Decide(Verdict.OutsideAllowlist, true, false, false, true), "combat switched off");
            Assert.AreEqual(R, MuleSummonRouting.Decide(Verdict.OutsideAllowlist, true, false, true, false), "not the own account");
        }
    }
}
