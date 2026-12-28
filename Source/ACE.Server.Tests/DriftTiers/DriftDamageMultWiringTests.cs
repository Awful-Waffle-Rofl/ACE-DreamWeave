using System.Collections.Generic;
using System.Text.RegularExpressions;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.DriftTiers;
using ACE.Server.Managers;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>
    /// The Drift damage dial (drift_tier_&lt;tier&gt;_damage_mult): DriftDifficulty.PlayerDamageMult reads the tagged creature's
    /// tier dial and exactly 1.0 for an untagged one; and comment-stripped source pins on the four hit sites this harness cannot
    /// run (melee/missile, projectiles, Harm, Health drain), each pinned to its player-only branch. Every pin was proven to fail
    /// with its site's call removed.
    /// </summary>
    [TestClass]
    public class DriftDamageMultWiringTests
    {
        private static uint nextGuid = 0x7F6D0000;
        private static uint nextWcid = 996600;

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            TestGameTables.EnsureInitialized();
            DefaultPropertyManager.LoadDefaultProperties();
        }

        private static Creature NewCreature()
        {
            var weenie = new Weenie
            {
                WeenieClassId = nextWcid++,
                WeenieType = WeenieType.Creature,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Drifted Thing" } },
                PropertiesBool = new Dictionary<PropertyBool, bool> { { PropertyBool.Attackable, true } },
                PropertiesInt = new Dictionary<PropertyInt, int>(),
            };

            return new Creature(weenie, new ObjectGuid(nextGuid++));
        }

        [TestMethod]
        public void A_tagged_creature_reads_its_tiers_dial_and_an_untagged_one_exactly_1()
        {
            var keys = DriftTierTunables.KeysFor("curator");
            var other = DriftTierTunables.KeysFor("summoning");

            try
            {
                PropertyManager.ModifyDouble(keys.DamageMult, 1.75);
                PropertyManager.ModifyDouble(other.DamageMult, 0.5);

                var tagged = NewCreature();
                tagged.DriftTier = keys;

                var summoning = NewCreature();
                summoning.DriftTier = other;

                Assert.AreEqual(1.75, DriftDifficulty.PlayerDamageMult(tagged));
                Assert.AreEqual(0.5, DriftDifficulty.PlayerDamageMult(summoning), "each tier its own dial");
                Assert.AreEqual(1.0, DriftDifficulty.PlayerDamageMult(NewCreature()), "untagged: exactly 1");
                Assert.AreEqual(1.0, DriftDifficulty.PlayerDamageMult(null));

                PropertyManager.ModifyDouble(keys.DamageMult, 99.0);
                Assert.AreEqual(10.0, DriftDifficulty.PlayerDamageMult(tagged), "read live on each hit, clamped");
            }
            finally
            {
                PropertyManager.ModifyDouble(keys.DamageMult, DriftTierTunables.DefaultDamageMult);
                PropertyManager.ModifyDouble(other.DamageMult, DriftTierTunables.DefaultDamageMult);
            }
        }

        private static string Body(string file, string signature)
            => PooledLootSourceText.MethodBody(PooledLootSourceText.Read(file), signature);

        private static void AssertMatch(string body, string pattern, string what)
            => Assert.IsTrue(Regex.IsMatch(body, pattern, RegexOptions.Singleline), what);

        [TestMethod]
        public void Site1_DamageEvent_scales_a_hit_on_a_player_only()
        {
            var body = Body("Source/ACE.Server/Entity/DamageEvent.cs", "private float ResolveDefenderHalf(");

            AssertMatch(body,
                @"if \(playerDefender != null\)\s*\{[^{}]*HoldPlayerDamageMult\(attacker\);[^{}]*var driftMult = ACE\.Server\.DriftTiers\.DriftDifficulty\.PlayerDamageMult\(attacker\);\s*if \(driftMult != 1\.0\)\s*held = \(float\)\(held \* driftMult\);\s*\}",
                "melee and missile: the Drift dial multiplies the held damage inside the player-defender branch, after the Hold multiplier");
        }

        [TestMethod]
        public void Site2_SpellProjectile_scales_a_bolt_on_a_player_only()
        {
            var body = Body("Source/ACE.Server/WorldObjects/SpellProjectile.cs", "public void DamageTarget(Creature target, float damage");

            AssertMatch(body,
                @"if \(targetPlayer != null\)\s*\{\s*var holdMult = [^;]*;\s*if \(holdMult != 1\.0\)\s*\{[^{}]*\}\s*var driftMult = ACE\.Server\.DriftTiers\.DriftDifficulty\.PlayerDamageMult\(sourceCreature\);\s*if \(driftMult != 1\.0\)\s*\{\s*damage = \(float\)\(damage \* driftMult\);\s*percent = damage / target\.Health\.MaxValue;\s*\}\s*\}",
                "projectiles: the Drift dial multiplies the damage (and its percent) inside the target-player branch");
        }

        [TestMethod]
        public void Site3_Harm_scales_a_harm_on_a_player_only()
        {
            var body = Body("Source/ACE.Server/WorldObjects/WorldObject_Magic.cs", "private void HandleCastSpell_Boost(");

            AssertMatch(body,
                @"if \(targetCreature is Player\)\s*\{[^{}]*HoldPlayerDamageMult\(creature\);[^{}]*var driftMult = ACE\.Server\.DriftTiers\.DriftDifficulty\.PlayerDamageMult\(creature\);\s*if \(driftMult != 1\.0\)\s*holdHarm = \(float\)\(holdHarm \* driftMult\);\s*\}",
                "Harm: the Drift dial multiplies the harm inside the target-is-player branch");
        }

        [TestMethod]
        public void Site4_Drain_scales_a_health_drain_of_a_player_before_the_cloak_proc()
        {
            var body = Body("Source/ACE.Server/WorldObjects/WorldObject_Magic.cs", "private void HandleCastSpell_Transfer(");

            AssertMatch(body,
                @"if \(isDrain && spell\.Source == PropertyAttribute2nd\.Health && srcVitalChange > 0 && transferSource is Player\)\s*\{\s*var driftMult = ACE\.Server\.DriftTiers\.DriftDifficulty\.PlayerDamageMult\(caster\);\s*if \(driftMult != 1\.0\)\s*\{\s*srcVitalChange = \(uint\)Math\.Round\(srcVitalChange \* driftMult\);\s*destVitalChange = PvpRules\.RecomputeDrainGain\(",
                "drain: the Drift dial multiplies a Health drain's loss when the drained target is a player, and the gain is recomputed (never raised)");

            var drift = body.IndexOf("DriftDifficulty.PlayerDamageMult(caster)", System.StringComparison.Ordinal);
            var cloak = body.IndexOf("Cloak.RollProc(", System.StringComparison.Ordinal);

            Assert.IsTrue(drift >= 0 && cloak > drift, "the drain dial runs before the cloak proc and its percent capture");
        }

        [TestMethod]
        public void Every_site_reads_the_dial_exactly_once()
        {
            Assert.AreEqual(1, Count("Source/ACE.Server/Entity/DamageEvent.cs"));
            Assert.AreEqual(1, Count("Source/ACE.Server/WorldObjects/SpellProjectile.cs"));
            Assert.AreEqual(2, Count("Source/ACE.Server/WorldObjects/WorldObject_Magic.cs"), "Harm and drain");
        }

        [TestMethod]
        public void The_defended_knight_is_never_tagged()
        {
            var body = Body("Source/ACE.Server/DriftTiers/DriftDefenseRunner.cs", "private void PlaceKnight(DriftDefenseSession s)");

            Assert.IsFalse(body.Contains("DriftTier", System.StringComparison.Ordinal), "the knight is no tier creature: he never carries the damage dial");
            Assert.IsFalse(body.Contains("PrepareCreature(", System.StringComparison.Ordinal), "the knight is not prepared as a tier creature");
        }

        private static int Count(string file)
            => Regex.Matches(PooledLootSourceText.Read(file), @"DriftDifficulty\.PlayerDamageMult\(").Count;
    }
}
