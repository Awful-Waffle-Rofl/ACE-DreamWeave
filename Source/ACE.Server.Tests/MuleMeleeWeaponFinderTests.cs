using System;
using System.Collections.Generic;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.DatLoader.Entity;
using ACE.DatLoader.FileTypes;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity.AccountVault;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Which melee weapon a Melee form wields (MuleFormCombat.FindMeleeWeapon): the first usable Wield row of the donor's create list, else
    /// the most probable usable row of its WieldedTreasureType table; and what makes a weapon usable. Over fake weenies and tables.
    /// </summary>
    [TestClass]
    public class MuleMeleeWeaponFinderTests
    {
        private const uint DonorWcid = 99101;
        private const uint DonorMotion = 0x09000F11;
        private const uint DonorCombat = 0x30000F11;
        private const uint TreasureType = 7101;
        private static readonly uint ReadyKey = (uint)MotionCommand.Ready & 0xFFFFFF;

        private Func<uint, Weenie> oldWeenieOf;

        [TestInitialize]
        public void Setup()
        {
            oldWeenieOf = MuleFormCombat.WeenieOf;
            MuleFormCombat.WeenieOf = wcid => Items.TryGetValue(wcid, out var w) ? w : null;
        }

        [TestCleanup]
        public void Cleanup() => MuleFormCombat.WeenieOf = oldWeenieOf;

        private static Weenie Weapon(WeenieType type = WeenieType.MeleeWeapon, int damage = 30, EquipMask slot = EquipMask.MeleeWeapon, CombatStyle style = CombatStyle.OneHanded) => new Weenie
        {
            WeenieType = type,
            PropertiesInt = new Dictionary<PropertyInt, int>
            {
                [PropertyInt.Damage] = damage,
                [PropertyInt.ValidLocations] = (int)slot,
                [PropertyInt.DefaultCombatStyle] = (int)style,
            },
        };

        private static readonly Dictionary<uint, Weenie> Items = new Dictionary<uint, Weenie>
        {
            [100] = Weapon(),
            [101] = Weapon(),
            [102] = Weapon(),
            [110] = Weapon(damage: 0),
            [111] = Weapon(WeenieType.MissileLauncher),
            [112] = Weapon(slot: EquipMask.Shield),
            [113] = Weapon(slot: EquipMask.TwoHanded, style: CombatStyle.TwoHanded),
            [114] = Weapon(style: CombatStyle.Unarmed),
        };

        private static Weenie Donor(params uint[] wieldRows) => new Weenie
        {
            WeenieClassId = DonorWcid,
            WeenieType = WeenieType.Creature,
            PropertiesDID = new Dictionary<PropertyDataId, uint>(),
            PropertiesCreateList = wieldRows.Select(w => new PropertiesCreateList { WeenieClassId = w, DestinationType = DestinationType.Wield }).ToList(),
        };

        private static Weenie DonorWithTreasure(params uint[] wieldRows)
        {
            var donor = Donor(wieldRows);
            donor.PropertiesDID[PropertyDataId.WieldedTreasureType] = TreasureType;
            return donor;
        }

        private static IEnumerable<(uint, double)> Rows(params (uint, double)[] rows) => rows;

        [TestMethod]
        public void The_first_usable_Wield_row_of_the_create_list_wins()
        {
            Assert.AreEqual(101u, MuleFormCombat.FindMeleeWeapon(Donor(101, 100), _ => Rows(), null));
        }

        [TestMethod]
        public void A_create_list_row_beats_a_treasure_table_whatever_its_probability()
        {
            var donor = DonorWithTreasure(101);

            Assert.AreEqual(101u, MuleFormCombat.FindMeleeWeapon(donor, _ => Rows((100, 1.0)), null));
        }

        [TestMethod]
        public void A_treasure_table_that_rolls_among_weapons_gives_its_most_probable_and_a_tie_keeps_the_first_listed()
        {
            var donor = DonorWithTreasure();

            Assert.AreEqual(102u, MuleFormCombat.FindMeleeWeapon(donor, _ => Rows((100, 0.2), (102, 0.7), (101, 0.1)), null), "most probable");
            Assert.AreEqual(100u, MuleFormCombat.FindMeleeWeapon(donor, _ => Rows((100, 0.5), (101, 0.5), (102, 0.5)), null), "a tie keeps table order");
        }

        [TestMethod]
        public void Only_a_Wield_row_counts_in_the_create_list()
        {
            var donor = Donor();
            donor.PropertiesCreateList.Add(new PropertiesCreateList { WeenieClassId = 100, DestinationType = DestinationType.Contain });
            donor.PropertiesCreateList.Add(new PropertiesCreateList { WeenieClassId = 101, DestinationType = DestinationType.Treasure });

            Assert.IsNull(MuleFormCombat.FindMeleeWeapon(donor, _ => Rows(), null));
        }

        [TestMethod]
        public void An_unusable_item_is_skipped_for_the_next_row_never_wielded()
        {
            // a weapon with no Damage, a launcher, a shield-slot item and a missing weenie are each skipped
            Assert.AreEqual(100u, MuleFormCombat.FindMeleeWeapon(Donor(110, 111, 112, 9999, 100), _ => Rows(), null));
            Assert.IsNull(MuleFormCombat.FindMeleeWeapon(Donor(110, 111, 112, 9999), _ => Rows(), null));
        }

        [TestMethod]
        public void A_two_handed_weapon_is_usable()
        {
            Assert.AreEqual(113u, MuleFormCombat.FindMeleeWeapon(Donor(113), _ => Rows(), null));
        }

        [TestMethod]
        public void A_donor_with_no_weapon_gets_none()
        {
            Assert.IsNull(MuleFormCombat.FindMeleeWeapon(Donor(), _ => Rows(), null));
            Assert.IsNull(MuleFormCombat.FindMeleeWeapon(null, _ => Rows(), null));
            Assert.IsNull(MuleFormCombat.FindMeleeWeapon(DonorWithTreasure(), null, null));
        }

        [TestMethod]
        public void A_weapon_whose_stance_the_form_cannot_swing_is_skipped()
        {
            // 100 swings in sword stance, 114 unarmed (hand) stance; the form's tables only offer hand combat
            var donor = Donor(100, 114);
            Func<Weenie, Weenie, bool> fits = (d, w) => MuleFormCombat.StanceFits(d, w, id => Motion(MotionStance.HandCombat), id => Combat(MotionStance.HandCombat));

            donor.PropertiesDID[PropertyDataId.MotionTable] = DonorMotion;
            donor.PropertiesDID[PropertyDataId.CombatTable] = DonorCombat;

            Assert.AreEqual(114u, MuleFormCombat.FindMeleeWeapon(donor, _ => Rows(), fits), "the sword stance is not in the form's combat table");
        }

        [TestMethod]
        public void StanceFits_needs_the_stance_in_both_the_combat_table_and_the_motion_table()
        {
            var donor = Donor();
            donor.PropertiesDID[PropertyDataId.MotionTable] = DonorMotion;
            donor.PropertiesDID[PropertyDataId.CombatTable] = DonorCombat;
            var sword = Items[100];

            Assert.IsTrue(MuleFormCombat.StanceFits(donor, sword, id => Motion(MotionStance.SwordCombat), id => Combat(MotionStance.SwordCombat)));
            Assert.IsFalse(MuleFormCombat.StanceFits(donor, sword, id => Motion(MotionStance.HandCombat), id => Combat(MotionStance.SwordCombat)), "no Ready link in the motion table");
            Assert.IsFalse(MuleFormCombat.StanceFits(donor, sword, id => Motion(MotionStance.SwordCombat), id => Combat(MotionStance.HandCombat)), "no stance in the combat table");
            Assert.IsFalse(MuleFormCombat.StanceFits(donor, sword, id => null, id => null), "tables that do not read");

            var noTables = Donor();
            Assert.IsFalse(MuleFormCombat.StanceFits(noTables, sword, id => Motion(MotionStance.SwordCombat), id => Combat(MotionStance.SwordCombat)), "a donor with no table ids");
        }

        private static MotionTable Motion(MotionStance stance)
        {
            var table = new MotionTable();
            table.Links[(uint)stance << 16 | ReadyKey] = new Dictionary<uint, MotionData>();
            return table;
        }

        private static CombatManeuverTable Combat(MotionStance stance) => new CombatManeuverTable
        {
            Stances = new Dictionary<MotionStance, CombatManeuverTable.AttackHeights> { [stance] = new CombatManeuverTable.AttackHeights() },
        };

        [TestMethod]
        public void The_loadout_of_a_non_melee_archetype_never_carries_a_weapon()
        {
            Assert.IsNull(MuleFormCombat.Loadout.None.MeleeWeapon);
            Assert.AreEqual(100u, new MuleFormCombat.Loadout(null, null, Array.Empty<int>(), 100u).MeleeWeapon);
            Assert.IsNull(new MuleFormCombat.Loadout(306u, 300u, Array.Empty<int>()).MeleeWeapon);
        }
    }
}
