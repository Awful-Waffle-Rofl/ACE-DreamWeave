using System;
using System.Linq;

using ACE.Entity.Enum;
using ACE.Entity.Models;
using ACE.Server.DebuffFeed;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DebuffFeed
{
    /// <summary>A real creature, the real enchantment manager hook, and the real tracker, from a write to the bytes sent.</summary>
    [TestClass]
    public class DebuffFeedEndToEndTests
    {
        private const EnchantmentTypeFlags Harmful = EnchantmentTypeFlags.Float | EnchantmentTypeFlags.SingleStat;

        private static WorldObject Caster()
            => new GenericObject(new Biota { Id = 0x70000b01, WeenieClassId = 1, WeenieType = WeenieType.Generic });

        [TestMethod]
        public void AddThenDispel_ProducesTheRightDeltas()
        {
            var creature = TestCreatures.CreateAttacker();
            var rig = new TrackerRig(creature);

            var first = rig.Flush();
            Assert.AreEqual(1, first.Count);
            Assert.AreEqual((byte)DebuffFeedKind.Snapshot, first[0].Kind);
            Assert.AreEqual(0u, first[0].Count);

            var entry = creature.EnchantmentManager.AddClassAbilityDebuff(1234, 1, Caster(), (SpellCategory)0x4002, Harmful, 0, 1.2f, 30.0);

            var second = rig.Flush();
            Assert.AreEqual(1, second.Count);
            Assert.AreEqual((byte)DebuffFeedKind.Delta, second[0].Kind);
            Assert.AreEqual(1, second[0].Entries.Count);
            Assert.AreEqual(creature.Guid.Full, second[0].Entries[0].Guid);
            Assert.AreEqual(1, second[0].Entries[0].Spells.Count);
            Assert.AreEqual(1234u, second[0].Entries[0].Spells[0].SpellId);
            Assert.AreEqual(30f, second[0].Entries[0].Spells[0].RemainingSeconds);

            creature.EnchantmentManager.Dispel(entry);

            var third = rig.Flush();
            Assert.AreEqual(1, third.Count);
            Assert.AreEqual((byte)DebuffFeedKind.Delta, third[0].Kind);
            Assert.AreEqual(creature.Guid.Full, third[0].Entries[0].Guid);
            Assert.AreEqual(0, third[0].Entries[0].Spells.Count);
        }

        [TestMethod]
        public void BeneficialWrite_IsNeverSent()
        {
            var creature = TestCreatures.CreateAttacker();
            var rig = new TrackerRig(creature);
            rig.Flush();

            // The Tinkerer's Inspiration shape: written through AddClassAbilityDebuff but flagged Beneficial.
            creature.EnchantmentManager.AddClassAbilityDebuff(1235, 1, Caster(), (SpellCategory)0x4002, Harmful | EnchantmentTypeFlags.Beneficial, 0, 1.2f, 30.0);

            Assert.AreEqual(0, rig.Flush().Count, "no Delta for a beneficial entry");
        }

        [TestMethod]
        public void KillSwitch_SendsDisabled()
        {
            var creature = TestCreatures.CreateAttacker();
            var rig = new TrackerRig(creature);
            rig.Enabled = false;

            creature.EnchantmentManager.AddClassAbilityDebuff(1234, 1, Caster(), (SpellCategory)0x4002, Harmful, 0, 1.2f, 30.0);
            rig.Flush();

            Assert.AreEqual(1, rig.Sent.Count);
            Assert.AreEqual("010000000200000000000000", Convert.ToHexString(rig.Sent[0]).ToLowerInvariant());
        }
    }
}
