using System;
using System.Collections.Generic;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity.Enum;
using ACE.Entity.Models;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Managers;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// A buff a player casts on an armed melee mule lands on the mule's wielded weapon (the Blood Drinker / Heart Seeker / Defender weapon
    /// redirect, WorldObject_Magic.ItemEnchantmentLandingItem), not on the mule. The mule's saved buffs (MuleBuffStore) must carry the weapon's
    /// registry too, or every resummon (the /mule macro replaces the mule on a timer) loses them: SaveBuffsForResummon saves it, and
    /// InitAsCombatMule puts it back on the NEW weapon after the neutralizer, with what is left of its duration.
    /// </summary>
    [TestClass]
    public class MuleWeaponBuffResummonTests
    {
        private const int SpellA = 4321;
        private double clock;

        [TestInitialize]
        public void Setup()
        {
            clock = 1_800_000_000.0;
            MuleBuffStore.ResetForTests();
            MuleBuffStore.Now = () => clock;
            FightingMuleRegistry.ResetForTests();
            FightingMule.OnOwnerThread = (owner, action) => action();
        }

        [TestCleanup]
        public void Cleanup()
        {
            MuleBuffStore.ResetForTests();
            FightingMuleRegistry.ResetForTests();
            FightingMule.ResetSeams();
        }

        private static void OnWeapon(WorldObject weapon, int spell, uint caster, double duration, double elapsed, bool beneficial = true, uint layer = 1)
        {
            weapon.Biota.PropertiesEnchantmentRegistry ??= new List<PropertiesEnchantmentRegistry>();
            weapon.Biota.PropertiesEnchantmentRegistry.Add(new PropertiesEnchantmentRegistry
            {
                SpellId = spell,
                LayerId = (ushort)layer,
                CasterObjectId = caster,
                Duration = duration,
                StartTime = -elapsed,
                StatModType = beneficial ? EnchantmentTypeFlags.Beneficial | EnchantmentTypeFlags.Multiplicative : EnchantmentTypeFlags.Multiplicative,
                StatModKey = 1,
                StatModValue = 1.2f,
            });
        }

        private static List<PropertiesEnchantmentRegistry> Rows(WorldObject wo) =>
            wo.Biota.PropertiesEnchantmentRegistry?.Where(r => true).ToList() ?? new List<PropertiesEnchantmentRegistry>();

        private static FightingMule Armed(Player owner)
        {
            FightingMule.AttackCycleOf = (_, _) => 2.0;
            return MuleWeaponKit.Mule(owner, MuleWeaponKit.WeaponWcid, 50);
        }

        [TestMethod]
        public void A_buff_on_the_weapon_survives_a_resummon_with_its_remaining_duration()
        {
            using var kit = new MuleWeaponKit();
            var owner = MuleWeaponKit.Owner();

            var first = Armed(owner);
            var weapon = first.GetEquippedMeleeWeapon(true);
            OnWeapon(weapon, SpellA, owner.Guid.Full, 1800, 1200);                              // 600 s left: kept
            OnWeapon(weapon, 4322, first.Guid.Full, 1800, 0, layer: 2);                         // cast by the mule on itself: not kept
            OnWeapon(weapon, 4323, owner.Guid.Full, -1, 0, layer: 3);                           // permanent: not kept
            OnWeapon(weapon, 4324, owner.Guid.Full, 1800, 0, beneficial: false, layer: 4);      // a debuff: not kept
            OnWeapon(weapon, 4325, owner.Guid.Full, 100, 100, layer: 5);                        // already expired: not kept

            first.SaveBuffsForResummon();
            clock += 200;

            var again = Armed(owner);
            var newWeapon = again.GetEquippedMeleeWeapon(true);

            Assert.AreNotSame(weapon, newWeapon);

            var rows = Rows(newWeapon);

            CollectionAssert.AreEqual(new[] { SpellA }, rows.Select(r => r.SpellId).ToArray(), "only the kept buff came back, on the new weapon");
            Assert.AreEqual(400.0, rows[0].Duration + rows[0].StartTime, 0.001, "with what was left of it: 600 - 200 wall-clock seconds");
            Assert.AreEqual(1800.0, rows[0].Duration, "the spell's own duration is kept");
            Assert.AreEqual(owner.Guid.Full, rows[0].CasterObjectId, "and the caster stays the player who cast it");
            Assert.AreEqual(0, Rows(again).Count(r => r.SpellId == SpellA), "it is on the weapon, not the mule");
        }

        [TestMethod]
        public void A_weapon_buff_that_ran_out_while_dismissed_is_dropped_and_a_buff_is_restored_only_once()
        {
            using var kit = new MuleWeaponKit();
            var owner = MuleWeaponKit.Owner();

            var first = Armed(owner);
            OnWeapon(first.GetEquippedMeleeWeapon(true), SpellA, owner.Guid.Full, 300, 100);    // 200 s left

            first.SaveBuffsForResummon();
            clock += 250;

            Assert.AreEqual(0, Rows(Armed(owner).GetEquippedMeleeWeapon(true)).Count, "expired while dismissed");

            // the entry was taken by that summon; a later one finds nothing
            OnWeapon(first.GetEquippedMeleeWeapon(true), SpellA, owner.Guid.Full, 300, 0);
            Assert.AreEqual(0, Rows(Armed(owner).GetEquippedMeleeWeapon(true)).Count);
        }

        [TestMethod]
        public void The_mules_own_buffs_and_its_weapons_come_back_each_to_where_they_were()
        {
            using var kit = new MuleWeaponKit();
            var owner = MuleWeaponKit.Owner();

            var first = Armed(owner);
            OnWeapon(first.GetEquippedMeleeWeapon(true), SpellA, owner.Guid.Full, 1800, 0);
            OnWeapon(first, 4400, owner.Guid.Full, 1800, 0);

            first.SaveBuffsForResummon();
            var again = Armed(owner);

            CollectionAssert.AreEqual(new[] { SpellA }, Rows(again.GetEquippedMeleeWeapon(true)).Select(r => r.SpellId).ToArray());
            CollectionAssert.AreEqual(new[] { 4400 }, Rows(again).Select(r => r.SpellId).ToArray());
        }

        [TestMethod]
        public void The_buff_does_not_reach_another_account_or_an_unarmed_summon()
        {
            using var kit = new MuleWeaponKit();
            var owner = MuleWeaponKit.Owner();

            var first = Armed(owner);
            OnWeapon(first.GetEquippedMeleeWeapon(true), SpellA, owner.Guid.Full, 1800, 0);
            first.SaveBuffsForResummon();

            var other = FightingMuleTestKit.BarePlayer(9812, "Other");
            Assert.AreEqual(0, Rows(MuleWeaponKit.Mule(other, MuleWeaponKit.WeaponWcid, 50).GetEquippedMeleeWeapon(true)).Count, "another account");

            // an unarmed summon of the same form (the donor weapon is gone) takes the entry and has no weapon to put it on
            var bare = MuleWeaponKit.Mule(owner, null, 50);
            Assert.IsNull(bare.GetEquippedMeleeWeapon(true));
            Assert.AreEqual(0, Rows(bare).Count);
        }

        [TestMethod]
        public void A_weapon_buff_adds_to_the_hit_after_the_restamp_and_is_not_compensated()
        {
            using var kit = new MuleWeaponKit();
            var owner = MuleWeaponKit.Owner();

            var first = Armed(owner);
            var weapon = first.GetEquippedMeleeWeapon(true);
            var before = weapon.GetProperty(ACE.Entity.Enum.Properties.PropertyInt.Damage);

            OnWeapon(weapon, SpellA, owner.Guid.Full, 1800, 0);
            first.ApplyLevel(50);

            Assert.AreEqual(before, weapon.GetProperty(ACE.Entity.Enum.Properties.PropertyInt.Damage), "the restamp reads the weapon's own damage, not its buffs");
        }

        [TestMethod]
        public void A_weapon_buff_survives_the_real_end_path_and_a_resummon()
        {
            using var kit = new MuleWeaponKit();
            var owner = MuleWeaponKit.Owner();

            var first = Armed(owner);
            var weapon = first.GetEquippedMeleeWeapon(true);
            OnWeapon(weapon, SpellA, owner.Guid.Full, 1800, 1200);      // 600 s left

            // the real end: EndNow -> Destroy, which is what saves the buffs (nothing here calls SaveBuffsForResummon)
            first.EndNow("dismiss");
            Assert.IsTrue(first.IsDestroyed);

            clock += 200;
            var again = Armed(owner);
            var rows = Rows(again.GetEquippedMeleeWeapon(true));

            CollectionAssert.AreEqual(new[] { SpellA }, rows.Select(r => r.SpellId).ToArray());
            Assert.AreEqual(400.0, rows[0].Duration + rows[0].StartTime, 0.001, "600 s left minus the 200 s it was dismissed");
        }

        [TestMethod]
        public void The_save_reads_the_weapon_captured_at_spawn_and_never_walks_the_equipped_list()
        {
            var save = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/FightingMule.cs"), "internal void SaveBuffsForResummon()");

            Assert.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(save, @"Volatile\.Read\(ref muleWeapon\)"));
            Assert.IsFalse(save.Contains("GetEquippedMeleeWeapon") || save.Contains("EquippedObjects"), "SaveBuffsForResummon runs on the owner's thread too");
        }
    }
}
