using System;

using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.HealthFeed;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.HealthFeed
{
    /// <summary>A real creature, the real hooks, and the real tracker, from a write to the bytes sent.</summary>
    [TestClass]
    public class HealthFeedEndToEndTests
    {
        private static WorldObject Caster()
            => new GenericObject(new Biota { Id = 0x70000c01, WeenieClassId = 1, WeenieType = WeenieType.Generic });

        private static void AssertDelta(TrackerRig rig, Creature creature, byte percent)
        {
            var msgs = rig.Flush();
            Assert.AreEqual(1, msgs.Count);
            Assert.AreEqual((byte)HealthFeedKind.Delta, msgs[0].Kind);
            Assert.AreEqual(1, msgs[0].Entries.Count);
            Assert.AreEqual(creature.Guid.Full, msgs[0].Entries[0].Guid);
            Assert.AreEqual(percent, msgs[0].Entries[0].Percent);
        }

        [TestMethod]
        public void HurtThenHealed_ProducesTheRightDeltas()
        {
            var creature = HoldFixtures.MakeCreature();
            var max = creature.Health.MaxValue;
            var rig = new TrackerRig(creature);

            var first = rig.Flush();
            Assert.AreEqual((byte)HealthFeedKind.Snapshot, first[0].Kind);
            Assert.AreEqual(0u, first[0].Count);

            creature.UpdateVital(creature.Health, max / 4);
            AssertDelta(rig, creature, HealthPercent.Of(max / 4, max));

            creature.UpdateVital(creature.Health, max);
            AssertDelta(rig, creature, 100);
        }

        [TestMethod]
        public void AMaximumHealthEnchantment_MovesThePercent_WithoutAHealthWrite()
        {
            var creature = HoldFixtures.MakeCreature();
            var rig = new TrackerRig(creature);
            rig.Flush();
            var current = creature.Health.Current;

            var entry = creature.EnchantmentManager.AddClassAbilityDebuff(1234, 1, Caster(), (SpellCategory)0x4002,
                EnchantmentTypeFlags.SecondAtt | EnchantmentTypeFlags.Multiplicative | EnchantmentTypeFlags.SingleStat,
                (uint)PropertyAttribute2nd.MaxHealth, 2.0f, 30.0);

            Assert.AreEqual(current, creature.Health.Current, "nothing wrote current health");
            AssertDelta(rig, creature, 50);

            creature.EnchantmentManager.Dispel(entry);
            AssertDelta(rig, creature, 100);
        }

        [TestMethod]
        public void KillSwitch_SendsDisabled()
        {
            var creature = HoldFixtures.MakeCreature();
            var rig = new TrackerRig(creature) { Enabled = false };
            creature.UpdateVital(creature.Health, 1);

            rig.Flush();

            Assert.AreEqual(1, rig.Sent.Count);
            Assert.AreEqual("010000000200000000000000", rig.LastHex);
        }
    }
}
