using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Tests.ThreadDungeons;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Fighting Mules: a donor that rolls between equally likely weapons of different damage types (MuleFormCombat.FindMeleeWeapon).
    /// Humanoid wielded-treasure tables list their elemental variants at one probability, so taking the first row handed every such
    /// form the element the table lists first.
    /// </summary>
    [TestClass]
    public class MuleWeaponTieTests
    {
        private const uint DonorWcid = 910500;
        private const uint Table = 910501;
        private const uint Frost = 910510;
        private const uint Fire = 910511;
        private const uint Electric = 910512;
        private const uint Acid = 910513;
        private const uint Plain = 910514;
        private const uint PlainTwo = 910515;

        private static readonly uint[] Variants = { Frost, Fire, Electric, Acid, Plain };

        private Dictionary<uint, Weenie> weapons;
        private Func<uint, Weenie> oldWeenieOf;

        [TestInitialize]
        public void Setup()
        {
            weapons = new Dictionary<uint, Weenie>
            {
                [Frost] = Sword(Frost, DamageType.Cold),
                [Fire] = Sword(Fire, DamageType.Fire),
                [Electric] = Sword(Electric, DamageType.Electric),
                [Acid] = Sword(Acid, DamageType.Acid),
                [Plain] = Sword(Plain, DamageType.Slash | DamageType.Pierce),
                [PlainTwo] = Sword(PlainTwo, DamageType.Slash | DamageType.Pierce),
            };

            oldWeenieOf = MuleFormCombat.WeenieOf;
            MuleFormCombat.WeenieOf = wcid => weapons.TryGetValue(wcid, out var w) ? w : null;
        }

        [TestCleanup]
        public void Cleanup() => MuleFormCombat.WeenieOf = oldWeenieOf;

        private static Weenie Sword(uint wcid, DamageType type, AttackType attack = AttackType.Slash, Skill skill = Skill.Sword,
            CombatStyle style = CombatStyle.OneHanded) => new Weenie
        {
            WeenieClassId = wcid,
            WeenieType = WeenieType.MeleeWeapon,
            PropertiesInt = new Dictionary<PropertyInt, int>
            {
                [PropertyInt.Damage] = 10,
                [PropertyInt.DamageType] = (int)type,
                [PropertyInt.ValidLocations] = (int)EquipMask.MeleeWeapon,
                [PropertyInt.AttackType] = (int)attack,
                [PropertyInt.WeaponSkill] = (int)skill,
                [PropertyInt.DefaultCombatStyle] = (int)style,
            },
        };

        private static Weenie Donor(params PropertiesCreateList[] rows) => new Weenie
        {
            WeenieClassId = DonorWcid,
            PropertiesDID = new Dictionary<PropertyDataId, uint> { [PropertyDataId.WieldedTreasureType] = Table },
            PropertiesCreateList = rows.ToList(),
        };

        private static Func<uint, IEnumerable<(uint, double)>> Rows(params (uint, double)[] rows) => _ => rows;

        private static Func<uint, IEnumerable<(uint, double)>> FiveVariants => Rows(Variants.Select(w => (w, 0.22)).ToArray());

        private static uint? Pick(Weenie donor, Func<uint, IEnumerable<(uint, double)>> table, uint account) =>
            MuleFormCombat.FindMeleeWeapon(donor, table, null, MuleFormCombat.WeaponDraw(account, donor.WeenieClassId));

        private static int[] CountsOver1000Accounts(Weenie donor, Func<uint, IEnumerable<(uint, double)>> table, params uint[] wcids)
        {
            var counts = new int[wcids.Length];

            for (uint account = 1; account <= 1000; account++)
                counts[Array.IndexOf(wcids, Pick(donor, table, account).Value)]++;

            return counts;
        }

        [TestMethod]
        public void Equally_likely_elements_are_shared_out_between_accounts()
        {
            var counts = CountsOver1000Accounts(Donor(), FiveVariants, Variants);

            Assert.IsTrue(counts.All(c => c > 150 && c < 250), "each of five about a fifth: " + string.Join(",", counts));
        }

        [TestMethod]
        public void One_account_keeps_its_weapon_and_the_draw_is_fixed_for_all_time()
        {
            var donor = Donor();

            // computed by an independent SplitMix64: a change here changes the weapon every player's mule holds
            var expected = new[] { 3, 1, 0, 2, 3, 4, 1, 2, 3, 1, 3, 1 }.Select(i => Variants[i]).ToArray();
            var picked = Enumerable.Range(1, expected.Length).Select(a => Pick(donor, FiveVariants, (uint)a).Value).ToArray();

            CollectionAssert.AreEqual(expected, picked);
            CollectionAssert.AreEqual(expected, Enumerable.Range(1, expected.Length).Select(a => Pick(donor, FiveVariants, (uint)a).Value).ToArray());
        }

        [TestMethod]
        public void Only_the_most_likely_rows_are_drawn_from()
        {
            var table = Rows((Frost, 0.2), (Fire, 0.4), (Electric, 0.1), (Acid, 0.4));
            var counts = CountsOver1000Accounts(Donor(), table, Variants);

            Assert.AreEqual(0, counts[0] + counts[2] + counts[4], string.Join(",", counts));
            Assert.IsTrue(counts[1] > 400 && counts[3] > 400, string.Join(",", counts));
        }

        [TestMethod]
        public void Tied_weapons_of_one_damage_type_keep_the_first_and_so_does_a_call_with_no_draw()
        {
            var counts = CountsOver1000Accounts(Donor(), Rows((Plain, 0.5), (PlainTwo, 0.5)), Plain, PlainTwo);

            CollectionAssert.AreEqual(new[] { 1000, 0 }, counts, "no element to share out, so no weapon model changes");

            weapons[PlainTwo] = Sword(PlainTwo, DamageType.Pierce);
            CollectionAssert.AreEqual(new[] { 1000, 0 }, CountsOver1000Accounts(Donor(), Rows((Plain, 0.5), (PlainTwo, 0.5)), Plain, PlainTwo),
                "two physical types are no element either");

            var mixed = CountsOver1000Accounts(Donor(), Rows((Plain, 0.5), (Frost, 0.5)), Plain, Frost);
            Assert.IsTrue(mixed.All(c => c > 400), "a plain and an elemental weapon are drawn between: " + string.Join(",", mixed));
            Assert.AreEqual(Frost, MuleFormCombat.FindMeleeWeapon(Donor(), FiveVariants, null));
        }

        private static PropertiesCreateList Row(uint wcid, DestinationType destination, float shade = 0) =>
            new PropertiesCreateList { WeenieClassId = wcid, DestinationType = destination, Shade = shade };

        [TestMethod]
        public void Rolled_create_list_rows_are_shared_out_too_and_a_fixed_row_is_not()
        {
            var rolled = Donor(Row(Frost, DestinationType.WieldTreasure, 0.5f), Row(Fire, DestinationType.WieldTreasure, 0.5f),
                Row(Acid, DestinationType.WieldTreasure, 0.1f));
            var counts = CountsOver1000Accounts(rolled, null, Frost, Fire, Acid);

            Assert.IsTrue(counts[0] > 400 && counts[1] > 400 && counts[2] == 0, string.Join(",", counts));

            var carried = Donor(Row(Frost, DestinationType.Wield), Row(Fire, DestinationType.Wield));

            CollectionAssert.AreEqual(new[] { 1000, 0 }, CountsOver1000Accounts(carried, null, Frost, Fire), "a weapon the donor always carries");

            // Creature.CreateListSelect does not roll a Treasure row whose Shade is 0: the donor always carries it
            var unrolled = Donor(Row(Frost, DestinationType.WieldTreasure), Row(Fire, DestinationType.WieldTreasure));

            CollectionAssert.AreEqual(new[] { 1000, 0 }, CountsOver1000Accounts(unrolled, null, Frost, Fire), "a Shade 0 row is not rolled");
        }

        [TestMethod]
        public void The_draw_changes_the_element_and_never_the_kind_of_weapon()
        {
            // the first row is a one-handed single-slash sword; three of the others differ from it in exactly ONE thing
            weapons[Fire] = Sword(Fire, DamageType.Fire, attack: AttackType.Slash | AttackType.DoubleSlash);
            weapons[Electric] = Sword(Electric, DamageType.Electric, skill: Skill.Dagger);
            weapons[Acid] = Sword(Acid, DamageType.Acid, style: CombatStyle.OneHandedAndShield);

            var table = Rows((Plain, 0.2), (Fire, 0.2), (Electric, 0.2), (Acid, 0.2), (Frost, 0.2));
            var counts = CountsOver1000Accounts(Donor(), table, Plain, Fire, Electric, Acid, Frost);

            Assert.AreEqual(0, counts[1], "another attack type: " + string.Join(",", counts));
            Assert.AreEqual(0, counts[2], "another weapon skill: " + string.Join(",", counts));
            Assert.AreEqual(0, counts[3], "another stance: " + string.Join(",", counts));
            Assert.IsTrue(counts[0] > 400 && counts[4] > 400, "the two of the first row's kind share it: " + string.Join(",", counts));

            // nothing of the first row's kind differs in damage type: it is kept
            CollectionAssert.AreEqual(new[] { 1000, 0 }, CountsOver1000Accounts(Donor(), Rows((Plain, 0.5), (Fire, 0.5)), Plain, Fire));
        }

        [TestMethod]
        public void The_live_loadout_draws_by_the_summoning_account()
        {
            var combat = PooledLootSourceText.Read("Source/ACE.Server/Entity/AccountVault/MuleFormCombat.cs");

            StringAssert.Matches(combat, new Regex(@"FindMeleeWeapon\(donor,\s*LiveTreasureRows,[^;]*WeaponDraw\(accountId,\s*donor\.WeenieClassId\)\)"));

            var plan = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/FightingMule.cs");

            StringAssert.Matches(plan, new Regex(@"MuleFormCombat\.LoadoutFor\(donor,\s*archetype,\s*accountId\)"));
        }
    }
}
