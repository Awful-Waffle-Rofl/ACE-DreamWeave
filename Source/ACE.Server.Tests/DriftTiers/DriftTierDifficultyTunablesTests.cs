using System;
using System.IO;
using System.Linq;

using ACE.Server.DriftTiers;
using ACE.Server.Managers;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>
    /// The per-tier Drift difficulty dials (DriftTierTunables): the key format, the clamps and non-finite fallbacks, the live read
    /// through PropertyManager, and that every shipped tier file has its rows (the common five; the knight row on a tier with a
    /// defense). Every key this class seeds is restored in a finally.
    /// </summary>
    [TestClass]
    public class DriftTierDifficultyTunablesTests
    {
        [ClassInitialize]
        public static void Init(TestContext _) => DefaultPropertyManager.LoadDefaultProperties();

        [TestMethod]
        public void Keys_follow_the_drift_tier_id_dial_pattern_and_are_built_once()
        {
            var k = DriftTierTunables.KeysFor("Curator");

            Assert.AreEqual("curator", k.TierId);
            Assert.AreEqual("drift_tier_curator_boss_health_mult", k.BossHealthMult);
            Assert.AreEqual("drift_tier_curator_damage_mult", k.DamageMult);
            Assert.AreEqual("drift_tier_curator_hazards_enabled", k.HazardsEnabled);
            Assert.AreEqual("drift_tier_curator_hazard_pct", k.HazardPct);
            Assert.AreEqual("drift_tier_curator_hazard_interval_seconds", k.HazardIntervalSeconds);
            Assert.AreEqual("drift_tier_curator_knight_health_mult", k.KnightHealthMult);
            Assert.AreSame(k, DriftTierTunables.KeysFor("curator"), "one key object per tier id");
            Assert.IsNull(DriftTierTunables.KeysFor(" "));
        }

        [TestMethod]
        public void Multipliers_clamp_to_0_1_through_10_and_non_finite_reads_the_default()
        {
            Assert.AreEqual(0.1, DriftTierTunables.SanitizeMult(0.0, 1.0));
            Assert.AreEqual(0.1, DriftTierTunables.SanitizeMult(-5.0, 1.0));
            Assert.AreEqual(10.0, DriftTierTunables.SanitizeMult(50.0, 1.0));
            Assert.AreEqual(2.5, DriftTierTunables.SanitizeMult(2.5, 1.0));
            Assert.AreEqual(1.0, DriftTierTunables.SanitizeMult(double.NaN, 1.0));
            Assert.AreEqual(1.0, DriftTierTunables.SanitizeMult(double.PositiveInfinity, 1.0));
        }

        [TestMethod]
        public void Hazard_pct_clamps_to_0_through_1_and_interval_to_5_through_600()
        {
            Assert.AreEqual(0.0, DriftTierTunables.SanitizeHazardPct(-1.0));
            Assert.AreEqual(1.0, DriftTierTunables.SanitizeHazardPct(3.0));
            Assert.AreEqual(0.35, DriftTierTunables.SanitizeHazardPct(0.35));
            Assert.AreEqual(DriftTierTunables.DefaultHazardPct, DriftTierTunables.SanitizeHazardPct(double.NaN));

            Assert.AreEqual(5L, DriftTierTunables.SanitizeHazardInterval(0));
            Assert.AreEqual(600L, DriftTierTunables.SanitizeHazardInterval(100000));
            Assert.AreEqual(45L, DriftTierTunables.SanitizeHazardInterval(45));
        }

        [TestMethod]
        public void ScaleHealth_multiplies_rounds_and_clamps_to_1_through_MaxBossMaxHealth()
        {
            Assert.AreEqual(3_000_000, DriftTierTunables.ScaleHealth(1_500_000, 2.0));
            Assert.AreEqual(200_000, DriftTierTunables.ScaleHealth(400_000, 0.5));
            Assert.AreEqual(DriftTierStore.MaxBossMaxHealth, DriftTierTunables.ScaleHealth(DriftTierStore.MaxBossMaxHealth, 10.0));
            Assert.AreEqual(1, DriftTierTunables.ScaleHealth(0.2, 1.0));
            Assert.AreEqual(500, DriftTierTunables.ScaleHealth(500, double.NaN), "a non-finite multiplier reads as 1");
        }

        [TestMethod]
        public void Live_reads_take_the_seeded_value_through_the_sanitizer()
        {
            var k = DriftTierTunables.KeysFor("summoning");

            try
            {
                PropertyManager.ModifyDouble(k.BossHealthMult, 2.0);
                PropertyManager.ModifyDouble(k.DamageMult, 40.0);
                PropertyManager.ModifyDouble(k.HazardPct, 0.5);
                PropertyManager.ModifyDouble(k.KnightHealthMult, double.NaN);
                PropertyManager.ModifyLong(k.HazardIntervalSeconds, 2);
                PropertyManager.ModifyBool(k.HazardsEnabled, false);

                Assert.AreEqual(2.0, DriftTierTunables.BossHealthMult(k));
                Assert.AreEqual(10.0, DriftTierTunables.DamageMult(k), "clamped to 10");
                Assert.AreEqual(0.5, DriftTierTunables.HazardPct(k));
                Assert.AreEqual(1.0, DriftTierTunables.KnightHealthMult(k), "NaN reads the default");
                Assert.AreEqual(5L, DriftTierTunables.HazardIntervalSeconds(k), "clamped to 5");
                Assert.IsFalse(DriftTierTunables.HazardsEnabled(k));
            }
            finally
            {
                PropertyManager.ModifyDouble(k.BossHealthMult, DriftTierTunables.DefaultBossHealthMult);
                PropertyManager.ModifyDouble(k.DamageMult, DriftTierTunables.DefaultDamageMult);
                PropertyManager.ModifyDouble(k.HazardPct, DriftTierTunables.DefaultHazardPct);
                PropertyManager.ModifyDouble(k.KnightHealthMult, DriftTierTunables.DefaultKnightHealthMult);
                PropertyManager.ModifyLong(k.HazardIntervalSeconds, DriftTierTunables.DefaultHazardIntervalSeconds);
                PropertyManager.ModifyBool(k.HazardsEnabled, DriftTierTunables.DefaultHazardsEnabled);
            }
        }

        [TestMethod]
        public void Null_keys_read_every_default()
        {
            Assert.AreEqual(DriftTierTunables.DefaultBossHealthMult, DriftTierTunables.BossHealthMult(null));
            Assert.AreEqual(DriftTierTunables.DefaultDamageMult, DriftTierTunables.DamageMult(null));
            Assert.AreEqual(DriftTierTunables.DefaultHazardsEnabled, DriftTierTunables.HazardsEnabled(null));
            Assert.AreEqual(DriftTierTunables.DefaultHazardPct, DriftTierTunables.HazardPct(null));
            Assert.AreEqual(DriftTierTunables.DefaultHazardIntervalSeconds, DriftTierTunables.HazardIntervalSeconds(null));
            Assert.AreEqual(DriftTierTunables.DefaultKnightHealthMult, DriftTierTunables.KnightHealthMult(null));
        }

        [TestMethod]
        public void Every_shipped_tier_has_its_dial_rows_and_a_tier_with_a_defense_has_the_knight_row()
        {
            var folder = FindTierFolder();
            var files = Directory.GetFiles(folder, "*.json").OrderBy(f => f, StringComparer.Ordinal).ToList();

            Assert.IsTrue(files.Count >= 2, $"expected the shipped tier files in {folder}");

            foreach (var file in files)
            {
                var tier = DriftTierStore.ParseFile(Path.GetFileName(file), File.ReadAllText(file), out var d);

                Assert.IsNotNull(tier, d);

                var k = DriftTierTunables.KeysFor(tier.Id);

                Assert.IsTrue(DefaultPropertyManager.DefaultDoubleProperties.ContainsKey(k.BossHealthMult), k.BossHealthMult);
                Assert.IsTrue(DefaultPropertyManager.DefaultDoubleProperties.ContainsKey(k.DamageMult), k.DamageMult);
                Assert.IsTrue(DefaultPropertyManager.DefaultBooleanProperties.ContainsKey(k.HazardsEnabled), k.HazardsEnabled);
                Assert.IsTrue(DefaultPropertyManager.DefaultDoubleProperties.ContainsKey(k.HazardPct), k.HazardPct);
                Assert.IsTrue(DefaultPropertyManager.DefaultLongProperties.ContainsKey(k.HazardIntervalSeconds), k.HazardIntervalSeconds);

                if (!tier.IsSummonerOnly && tier.Defense.ValueKind == System.Text.Json.JsonValueKind.Object)
                    Assert.IsTrue(DefaultPropertyManager.DefaultDoubleProperties.ContainsKey(k.KnightHealthMult), k.KnightHealthMult);
            }
        }

        private static string FindTierFolder()
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            {
                var candidate = Path.Combine(dir.FullName, "Content", "drift-tiers");

                if (Directory.Exists(candidate))
                    return candidate;
            }

            Assert.Fail($"Could not find Content/drift-tiers by walking up from {AppContext.BaseDirectory}");
            return null;
        }
    }
}
