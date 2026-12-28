using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

using ACE.Server.Entity;
using ACE.Server.Tests.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>
    /// The Drift Tier claim luminance (owner ruling 2026-12-04): luminance is 0.02% (0.0002) of the XP the player was actually credited by the
    /// AwardDecayingLevelXP (9007) grant, an opt-in on that emote row (max_Dbl), replacing the flat 500,000 AwardLuminance row. Pins the CONSUMER
    /// path: what Player.GrantDecayingLevelXp feeds the two grants (EnlightenmentXpCurve.PayXpAndLuminance, run here with fake grants because no
    /// harness runs an emote against a Player), the call site that hands the row's max_Dbl to it, and the content rows that set it.
    /// Pure arithmetic: no PropertyManager key is read, so there is nothing to seed. Goldens are hand-computed from the XP goldens in
    /// DecayingLevelXpTests (L300 4,922,035,298; L600 58,881,570,960; L1445 63,955,862,528,711) x 0.0002.
    /// </summary>
    [TestClass]
    public class DecayingXpLuminanceTests
    {
        private const double Fraction = 0.0002;

        [TestMethod]
        public void LuminanceFromXp_Goldens_AtTheClaimLevels()
        {
            Assert.AreEqual(984_407L, EnlightenmentXpCurve.LuminanceFromXp(4_922_035_298L, Fraction), "L300: 984,407.0596");
            Assert.AreEqual(11_776_314L, EnlightenmentXpCurve.LuminanceFromXp(58_881_570_960L, Fraction), "L600: 11,776,314.192");
            Assert.AreEqual(12_791_172_506L, EnlightenmentXpCurve.LuminanceFromXp(63_955_862_528_711L, Fraction), "L1445: 12,791,172,505.7422 rounds up");
        }

        [TestMethod]
        public void LuminanceFromXp_RoundsHalfAwayFromZero_OnExactTies()
        {
            // 2,500 x 0.0002 = 0.5 and 7,500 x 0.0002 = 1.5: a tie must go up, not to even and not down on a double's representation error.
            Assert.AreEqual(1L, EnlightenmentXpCurve.LuminanceFromXp(2_500, Fraction));
            Assert.AreEqual(2L, EnlightenmentXpCurve.LuminanceFromXp(7_500, Fraction));
            Assert.AreEqual(0L, EnlightenmentXpCurve.LuminanceFromXp(2_499, Fraction), "0.4998 rounds down");
            Assert.AreEqual(1L, EnlightenmentXpCurve.LuminanceFromXp(7_499, Fraction), "1.4998 rounds down");
        }

        [TestMethod]
        public void LuminanceFromXp_InvalidInput_PaysNothing()
        {
            Assert.AreEqual(0L, EnlightenmentXpCurve.LuminanceFromXp(0, Fraction));
            Assert.AreEqual(0L, EnlightenmentXpCurve.LuminanceFromXp(-5_000_000, Fraction));
            Assert.AreEqual(0L, EnlightenmentXpCurve.LuminanceFromXp(5_000_000, 0));
            Assert.AreEqual(0L, EnlightenmentXpCurve.LuminanceFromXp(5_000_000, -0.0002));
            Assert.AreEqual(0L, EnlightenmentXpCurve.LuminanceFromXp(5_000_000, double.NaN));
            Assert.AreEqual(0L, EnlightenmentXpCurve.LuminanceFromXp(5_000_000, double.PositiveInfinity));
            Assert.AreEqual(0L, EnlightenmentXpCurve.LuminanceFromXp(5_000_000, 1.5), "a fraction above 1 is a content error, not a payout");
            Assert.AreEqual(5_000_000L, EnlightenmentXpCurve.LuminanceFromXp(5_000_000, 1.0), "positive control: 1.0 is the largest allowed fraction");
            Assert.AreEqual(long.MaxValue / 2, EnlightenmentXpCurve.LuminanceFromXp(long.MaxValue / 2, 1.0), "the biggest XP the curve clamps to still converts");
        }

        [TestMethod]
        public void Pay_OptedIn_GrantsFractionOfTheXpActuallyCredited_NotOfTheInput()
        {
            var earned = new List<long>();
            var lum = new List<long>();

            // The fake earn returns what EarnXPGranted would after modifiers: here 2.5x the 4,000,000 input.
            EnlightenmentXpCurve.PayXpAndLuminance(4_000_000, Fraction, a => { earned.Add(a); return 10_000_000; }, l => lum.Add(l));

            CollectionAssert.AreEqual(new long[] { 4_000_000 }, earned, "the XP grant receives the curve amount");
            CollectionAssert.AreEqual(new long[] { 2_000 }, lum, "luminance = 0.0002 x the CREDITED 10,000,000, not x the input 4,000,000 (which would be 800)");
        }

        [TestMethod]
        public void Pay_XpGrantsBeforeLuminance()
        {
            var order = new List<string>();

            EnlightenmentXpCurve.PayXpAndLuminance(1_000_000, Fraction, a => { order.Add("xp"); return a; }, l => order.Add("lum"));

            CollectionAssert.AreEqual(new[] { "xp", "lum" }, order);
        }

        [TestMethod]
        public void Pay_RowThatDoesNotOptIn_GrantsNoLuminance()
        {
            var xpCalls = 0;
            var lumCalls = 0;

            EnlightenmentXpCurve.PayXpAndLuminance(4_000_000, 0, a => { xpCalls++; return a; }, l => lumCalls++);
            EnlightenmentXpCurve.PayXpAndLuminance(4_000_000, -1, a => { xpCalls++; return a; }, l => lumCalls++);

            Assert.AreEqual(2, xpCalls, "the XP is still paid, as before the opt-in existed");
            Assert.AreEqual(0, lumCalls, "no opt-in, no luminance");
        }

        [TestMethod]
        public void Pay_RefusedOrTinyXp_GrantsNoLuminance()
        {
            var lumCalls = 0;

            EnlightenmentXpCurve.PayXpAndLuminance(4_000_000, Fraction, a => 0, l => lumCalls++);          // EarnXPGranted refused (out of range / negative)
            EnlightenmentXpCurve.PayXpAndLuminance(4_000_000, Fraction, a => 2_000, l => lumCalls++);      // 0.4 rounds to 0: nothing to grant

            Assert.AreEqual(0, lumCalls);
        }

        // ---- the call sites this harness cannot execute: pinned as source, comment-stripped ----

        private static string Body(string path, string signature) => PooledLootSourceText.MethodBody(PooledLootSourceText.Read(path), signature);

        [TestMethod]
        public void GrantDecayingLevelXp_PaysLuminanceFromTheCreditedXp_ThroughThePlainQuestPath()
        {
            var body = Body("Source/ACE.Server/WorldObjects/Player_Xp.cs", "public long GrantDecayingLevelXp(int anchorLevel, double growth, long max, double luminanceFraction = 0, double fraction = 1.0)");

            Assert.IsTrue(Regex.IsMatch(body, @"EnlightenmentXpCurve\.PayXpAndLuminance\(\s*amount,\s*luminanceFraction,\s*a\s*=>\s*granted\s*=\s*EarnXPGranted\(a,\s*XpType\.Quest,\s*ShareType\.Allegiance\),\s*lum\s*=>\s*GrantLuminance\(lum,\s*XpType\.Quest,\s*ShareType\.None\)\s*\)\s*;"),
                "the XP is EarnXPGranted (modifiers applied, returns the credited amount); the luminance is GrantLuminance with the fraction from the emote row");
            Assert.IsFalse(body.Contains("EarnLuminance"), "never EarnLuminance: luminance_modifier / quest_lum_modifier / the enchantment bonus would scale an amount that already carries the XP modifiers");
        }

        [TestMethod]
        public void EarnXPGranted_ReturnsTheAmountItHandedToGrantXp_AndEarnXpDelegates()
        {
            var granted = Body("Source/ACE.Server/WorldObjects/Player_Xp.cs", "public long EarnXPGranted(long amount, XpType xpType, ShareType shareType = ShareType.All)");

            Assert.IsTrue(Regex.IsMatch(granted, @"GrantXP\(m_amount,\s*xpType,\s*shareType\)\s*;\s*return\s+m_amount\s*;\s*\}?\s*$"), "returns the same m_amount it passed to GrantXP");
            Assert.AreEqual(2, Regex.Matches(granted, @"return\s+0\s*;").Count, "both refusals (out of range, negative) return 0 and grant nothing");
            Assert.IsTrue(granted.Contains("quest_xp_modifier") && granted.Contains("xp_modifier") && granted.Contains("GetXPAndLuminanceModifier"), "the modifiers apply before the amount that is returned");

            var wrapper = Body("Source/ACE.Server/WorldObjects/Player_Xp.cs", "public void EarnXP(long amount, XpType xpType, ShareType shareType = ShareType.All)");
            Assert.IsTrue(Regex.IsMatch(wrapper, @"^\s*\{?\s*EarnXPGranted\(amount,\s*xpType,\s*shareType\)\s*;\s*\}?\s*$"), "EarnXP is the same grant, result discarded");
        }

        // ---- content: every 9007 row opts in at 0.0002, and the flat row is gone ----

        private static readonly string[] ClaimFiles =
        {
            Path.Combine("Content", "sql", "patches", "drift_bloodstone_reward.sql"),
            Path.Combine("Content", "sql", "patches", "drift_curator_reward.sql"),
            Path.Combine("Content", "sql", "patches", "drift_dravann_reward.sql"),
            Path.Combine("Content", "sql", "patches", "drift_keeson_reward.sql"),
            Path.Combine("Content", "sql", "patches", "drift_nexus_reward.sql"),
            Path.Combine("Content", "sql", "patches", "drift_summoning_late_claim.sql"),
            Path.Combine("Content", "sql", "weenies", "1008758 Defense Captain Tulmada.sql"),
            // Drift Viridian Rise kill-task NPCs: the 9007 row is hand-spliced into the clone (copied column for column from the curator's row).
            Path.Combine("Content", "sql", "weenies", "1009155 Drift Brellegia.sql"),
            Path.Combine("Content", "sql", "weenies", "1009156 Drift Aangesilus.sql"),
            Path.Combine("Content", "sql", "weenies", "1009157 Drift Swift.sql"),
        };

        [TestMethod]
        public void EveryDecayingXpRowInContent_IsADriftClaim_AndOptsInAtTwoHundredthsOfAPercent()
        {
            var root = ClassAbilityAffinityDeclarationTests.RepoRoot();
            var found = new List<string>();

            foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "Content"), "*.sql", SearchOption.AllDirectories))
            {
                if (Regex.IsMatch(File.ReadAllText(file), @"\(@parent_id,\s*\d+,\s*9007,\s*"))
                    found.Add(Path.GetRelativePath(root, file));
            }

            CollectionAssert.AreEquivalent(ClaimFiles, found.ToArray(), "a new 9007 row elsewhere must decide its luminance opt-in on purpose, then be added here");

            foreach (var rel in ClaimFiles)
            {
                var sets = DriftTierClaimChainTests.Parse(File.ReadAllText(Path.Combine(root, rel)));
                var xp = sets.SelectMany(s => s.Actions).Where(a => a.Type == 9007).ToList();

                Assert.IsTrue(xp.Count > 0, $"{rel}: positive control, the parser found a 9007 row");
                Assert.IsTrue(xp.All(a => a.MaxDbl == 0.0002), $"{rel}: every 9007 row sets max_Dbl 0.0002");
                Assert.IsFalse(sets.SelectMany(s => s.Actions).Any(a => a.Type == 113), $"{rel}: no flat AwardLuminance (113) row");
            }
        }
    }
}
