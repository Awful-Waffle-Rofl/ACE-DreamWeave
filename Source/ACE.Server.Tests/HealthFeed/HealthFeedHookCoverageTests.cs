using System;

using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.HealthFeed
{
    /// <summary>The per-creature health change counter rises on every write that can change a percent.</summary>
    [TestClass]
    public class HealthFeedHookCoverageTests
    {
        private static void AssertBumps(Creature c, string what, Action act)
        {
            var before = c.HealthFeedVersion;
            act();
            Assert.IsTrue(c.HealthFeedVersion > before, $"{what} did not bump HealthFeedVersion ({before} -> {c.HealthFeedVersion})");
        }

        [TestMethod]
        public void TheCurrentSetter_BumpsForHealth_NotForStaminaOrMana()
        {
            var c = HoldFixtures.MakeCreature();

            AssertBumps(c, "Health.Current", () => c.Health.Current = 10);
            AssertBumps(c, "UpdateVital", () => c.UpdateVital(c.Health, 5));
            AssertBumps(c, "UpdateVitalDelta", () => c.UpdateVitalDelta(c.Health, -1));
            AssertBumps(c, "SetMaxVitals", () => c.SetMaxVitals());

            var before = c.HealthFeedVersion;
            c.Stamina.Current = 1;
            c.Mana.Current = 1;
            Assert.AreEqual(before, c.HealthFeedVersion);
        }

        [TestMethod]
        public void EveryEnchantmentCacheClear_Bumps()
        {
            var c = HoldFixtures.MakeCreature();

            AssertBumps(c, "InvalidateCaches", () => c.EnchantmentManager.InvalidateCaches());
            AssertBumps(c, "RemoveAllEnchantments", () => c.EnchantmentManager.RemoveAllEnchantments());

            // the debuff counter's own test pins that every mutator reaches ClearCache; this pins that ClearCache marks both
            var source = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Managers/EnchantmentManagerWithCaching.cs");
            StringAssert.Contains(PooledLootSourceText.MethodBody(source, "private void ClearCache()"), "MarkHealthFeedDirty();");
        }

        [TestMethod]
        public void TheSurvivalRamp_WhichWritesAttributesOnly_Bumps()
        {
            ThornsCloseRangeTests.EnsurePlayerTypeInitializable(); // RaiseSurvivalCreaturePower is a Player static
            var c = HoldFixtures.MakeCreature();

            AssertBumps(c, "RaiseSurvivalCreaturePower", () => Player.RaiseSurvivalCreaturePower(c, 1.5, 0));
        }

        [TestMethod]
        public void ModifyAttribute_Marks()
        {
            var source = PooledLootSourceText.Read("Source/ACE.Server/Command/Handlers/AdminCommands.cs");

            StringAssert.Contains(PooledLootSourceText.MethodBody(source, "public static void HandleModifyAttribute("), "creature.MarkHealthFeedDirty();");
        }
    }
}
