using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using ACE.Server.DriftTiers;
using ACE.Server.Tests.ThreadDungeons;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>
    /// The load-time guard <see cref="DriftTierStore.HoldMissingWeenies"/>: an ENABLED tier whose summoner-site boss or add wcid has no world
    /// weenie loads as NOT enabled (draft-equivalent, so it is never watched), with a reason and one warning, never an exception. Real case:
    /// tier files reach prod with the Content checkout while their weenie units are held by prod-manifest-exclude.txt.
    /// </summary>
    [TestClass]
    public class DriftTierMissingWeenieHoldTests
    {
        private static (string, string)[] Nexus(bool enabled = true)
            => new[] { ("nexus.json", PooledLootSourceText.ReadRaw("Content/drift-tiers/nexus.json").Replace("\"enabled\": true", enabled ? "\"enabled\": true" : "\"enabled\": false")) };

        private static Func<uint, bool> AllBut(params uint[] missing) => wcid => !missing.Contains(wcid);

        [TestMethod]
        public void AMissingBoss_LoadsTheTierNotEnabled_WithAReason_AndOneWarning()
        {
            var store = DriftTierStore.Parse(Nexus(), null, null, AllBut(1009200));
            var tier = store.Tiers.Single();

            Assert.IsFalse(tier.Enabled, "not watched: DriftSummoner only watches enabled tiers");
            Assert.AreEqual("held: weenie 1009200 missing", tier.HeldReason);
            Assert.AreEqual(1, store.Diagnostics.Count, "exactly one warning line");
            StringAssert.Contains(store.Diagnostics[0], "nexus");
            StringAssert.Contains(store.Diagnostics[0], "1009200");
        }

        [TestMethod]
        public void AMissingAddWcid_HoldsTheTier_Too()
        {
            var store = DriftTierStore.Parse(Nexus(), null, null, AllBut(1009202));
            var tier = store.Tiers.Single();

            Assert.IsFalse(tier.Enabled);
            Assert.AreEqual("held: weenie 1009202 missing", tier.HeldReason, "an add that only addWcids names is checked (AllAddWcids), not just addWcid");
            Assert.AreEqual(1, store.Diagnostics.Count);
            StringAssert.Contains(store.Diagnostics[0], "1009202");
        }

        [TestMethod]
        public void EveryWeeniePresent_LeavesTheTierEnabled_WithNoDiagnostic()
        {
            var store = DriftTierStore.Parse(Nexus(), null, null, _ => true);
            var tier = store.Tiers.Single();

            Assert.IsTrue(tier.Enabled);
            Assert.IsNull(tier.HeldReason);
            Assert.AreEqual(0, store.Diagnostics.Count);
        }

        [TestMethod]
        public void ADisabledTier_SkipsTheCheck_AndANullPredicateDoesToo()
        {
            var draft = DriftTierStore.Parse(Nexus(enabled: false), null, null, _ => false);

            Assert.IsFalse(draft.Tiers.Single().Enabled);
            Assert.IsNull(draft.Tiers.Single().HeldReason, "a draft is not 'held', it is simply a draft");
            Assert.AreEqual(0, draft.Diagnostics.Count);

            Assert.IsTrue(DriftTierStore.Parse(Nexus(), null, null, null).Tiers.Single().Enabled, "no predicate, no check");
        }

        [TestMethod]
        public void AThrowingPredicate_NeverThrows_AndCountsAsPresent()
        {
            var store = DriftTierStore.Parse(Nexus(), null, null, _ => throw new InvalidOperationException("db down"));

            Assert.IsTrue(store.Tiers.Single().Enabled);
        }

        [TestMethod]
        public void EveryShippedTier_StaysEnabled_WhenItsWeeniesAreTheContentFileSet()
        {
            // The predicate is the set of wcids that have a Content/sql/weenies file. Curator and Summoning (and the two new tiers) must not be held.
            var root = ClassAbilityAffinityDeclarationTests.RepoRoot();
            var present = Directory.GetFiles(Path.Combine(root, "Content", "sql", "weenies"), "*.sql")
                .Select(f => Regex.Match(Path.GetFileName(f), @"^(\d+) ")).Where(m => m.Success).Select(m => uint.Parse(m.Groups[1].Value)).ToHashSet();
            var files = Directory.GetFiles(Path.Combine(root, "Content", "drift-tiers"), "*.json").Select(f => (Path.GetFileName(f), File.ReadAllText(f))).ToList();

            Assert.IsTrue(files.Count >= 4, "curator, summoning, nexus and dravann are shipped");

            var store = DriftTierStore.Parse(files, null, null, present.Contains);

            Assert.AreEqual(files.Count, store.Tiers.Count, string.Join("; ", store.Diagnostics));
            Assert.AreEqual(0, store.Diagnostics.Count, string.Join("; ", store.Diagnostics));

            foreach (var t in store.Tiers.Where(t => t.Enabled || t.HeldReason != null))
                Assert.IsNull(t.HeldReason, t.Id);

            Assert.IsTrue(store.Tiers.Any(t => t.Id == "curator" && t.Enabled), "positive control: curator stays enabled");
            Assert.IsTrue(store.Tiers.Single(t => t.Id == "nexus").Enabled);
            Assert.IsTrue(store.Tiers.Single(t => t.Id == "dravann").Enabled);

            // Negative control on the same file set: take the nexus boss out of the set and the real file is held.
            var held = DriftTierStore.Parse(files, null, null, w => w != 1009200 && present.Contains(w));

            Assert.AreEqual("held: weenie 1009200 missing", held.Tiers.Single(t => t.Id == "nexus").HeldReason);
        }
    }
}
