using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using MySqlConnector;

using ACE.DatLoader;
using ACE.DatLoader.Entity;
using ACE.DatLoader.FileTypes;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity.AccountVault;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Fighting Mules task 6: which archetype a form fights as. Every outcome (Melee, Missile, Caster, null), the precedence between
    /// them, the stand-in path, the launcher table and the offensive-spell filter, over fake motion and combat tables so no dat
    /// file is needed. The one dat-and-database test is the Probe at the end.
    /// </summary>
    [TestClass]
    public class MuleFormCombatTests
    {
        private const uint DonorWcid = 99001;
        private const uint DonorMotion = 0x09000F01;
        private const uint DonorCombat = 0x30000F01;
        private const uint BowWcid = 41001;
        private const uint CrossbowWcid = 41002;
        private const uint AtlatlWcid = 41003;
        private const uint ThrownWcid = 41004;
        private const uint SlingWcid = 41005;
        private const uint SwordWcid = 41006;
        private const uint UsableSwordWcid = 41007;
        private const uint TreasureType = 7001;

        private const int FireBolt = 1001;
        private const int Streak = 1002;
        private const int UnladderedBolt = 1003;
        private const int Buff = 2001;
        private const int Debuff = 2002;

        private static readonly uint ReadyKey = (uint)MotionCommand.Ready & 0xFFFFFF;

        private Func<uint, Weenie> oldWeenieOf;
        private Func<int, bool> oldOffensive;
        private Func<int, int> oldTierOf;

        [TestInitialize]
        public void Setup()
        {
            oldWeenieOf = MuleFormCombat.WeenieOf;
            oldOffensive = MuleFormCombat.IsOffensiveSpell;
            oldTierOf = MuleFormCombat.TierOfSpell;

            MuleFormCombat.WeenieOf = wcid => Items.TryGetValue(wcid, out var w) ? w : null;
            MuleFormCombat.IsOffensiveSpell = id => id == FireBolt || id == Streak || id == UnladderedBolt;

            // every fake spell sits on a ladder (tier 1) except the unladdered one, which the real DungeonSpellTier.TierOf would answer 0 for
            MuleFormCombat.TierOfSpell = id => id == UnladderedBolt ? 0 : 1;
        }

        [TestCleanup]
        public void Cleanup()
        {
            MuleFormCombat.WeenieOf = oldWeenieOf;
            MuleFormCombat.IsOffensiveSpell = oldOffensive;
            MuleFormCombat.TierOfSpell = oldTierOf;
        }

        // ---- fakes --------------------------------------------------------------------------------------------------------------

        private static Weenie Item(WeenieType type, CombatStyle style = CombatStyle.Undef) => new Weenie
        {
            WeenieType = type,
            PropertiesInt = new Dictionary<PropertyInt, int> { [PropertyInt.DefaultCombatStyle] = (int)style },
        };

        private static readonly Dictionary<uint, Weenie> Items = new Dictionary<uint, Weenie>
        {
            [BowWcid] = Item(WeenieType.MissileLauncher, CombatStyle.Bow),
            [CrossbowWcid] = Item(WeenieType.MissileLauncher, CombatStyle.Crossbow),
            [AtlatlWcid] = Item(WeenieType.MissileLauncher, CombatStyle.Atlatl),
            [ThrownWcid] = Item(WeenieType.Missile, CombatStyle.ThrownWeapon),
            [SlingWcid] = Item(WeenieType.MissileLauncher, CombatStyle.Sling),
            [SwordWcid] = Item(WeenieType.MeleeWeapon, CombatStyle.OneHanded),

            // a melee weapon a form can really swing: a Damage, a melee slot and the one-handed (sword) stance
            [UsableSwordWcid] = Item(WeenieType.MeleeWeapon, CombatStyle.OneHanded).With(w =>
            {
                w.PropertiesInt[PropertyInt.Damage] = 20;
                w.PropertiesInt[PropertyInt.ValidLocations] = (int)EquipMask.MeleeWeapon;
            }),

            // the fixed launchers and ammo the mule is handed (LauncherFor): they must exist in the world cache for a form to be Missile
            [306] = Item(WeenieType.MissileLauncher, CombatStyle.Bow),
            [300] = Item(WeenieType.Ammunition),
            [312] = Item(WeenieType.MissileLauncher, CombatStyle.Crossbow),
            [305] = Item(WeenieType.Ammunition),
            [12463] = Item(WeenieType.MissileLauncher, CombatStyle.Atlatl),
            [12464] = Item(WeenieType.Ammunition),
            [316] = Item(WeenieType.Missile, CombatStyle.ThrownWeapon),
        };

        private static Weenie Donor(uint wcid = DonorWcid, uint? motion = DonorMotion, uint? combat = DonorCombat) => new Weenie
        {
            WeenieClassId = wcid,
            WeenieType = WeenieType.Creature,
            PropertiesDID = new Dictionary<PropertyDataId, uint>(),
            PropertiesCreateList = new List<PropertiesCreateList>(),
            PropertiesSpellBook = new Dictionary<int, float>(),
        }.With(w =>
        {
            if (motion.HasValue)
                w.PropertiesDID[PropertyDataId.MotionTable] = motion.Value;

            if (combat.HasValue)
                w.PropertiesDID[PropertyDataId.CombatTable] = combat.Value;
        });

        private static MotionTable MotionWith(params MotionStance[] stances)
        {
            var table = new MotionTable();

            foreach (var stance in stances)
                table.Links[(uint)stance << 16 | ReadyKey] = new Dictionary<uint, MotionData>();

            return table;
        }

        private static CombatManeuverTable CombatWith(params MotionStance[] stances)
        {
            var table = new CombatManeuverTable { Stances = new Dictionary<MotionStance, CombatManeuverTable.AttackHeights>() };

            foreach (var stance in stances)
                table.Stances[stance] = new CombatManeuverTable.AttackHeights();

            return table;
        }

        private static readonly Func<uint, IEnumerable<uint>> NoTreasure = _ => Array.Empty<uint>();

        private static MuleArchetype? Classify(Weenie donor, MotionTable motion = null, CombatManeuverTable combat = null, Func<uint, IEnumerable<uint>> treasure = null) =>
            MuleFormCombat.Classify(donor, id => id == DonorMotion ? motion : null, id => id == DonorCombat ? combat : null, treasure ?? NoTreasure);

        private static PropertiesCreateList Row(uint wcid, DestinationType destination) => new PropertiesCreateList
        {
            WeenieClassId = wcid,
            DestinationType = destination,
        };

        // ---- melee ------------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void A_combat_stance_with_a_ready_link_is_Melee()
        {
            var result = Classify(Donor(), MotionWith(MotionStance.HandCombat), CombatWith(MotionStance.HandCombat));

            Assert.AreEqual(MuleArchetype.Melee, result);
        }

        [TestMethod]
        public void Any_one_linked_stance_is_enough_and_unlinked_stances_do_not_count()
        {
            Assert.AreEqual(MuleArchetype.Melee, Classify(Donor(), MotionWith(MotionStance.SwordCombat), CombatWith(MotionStance.HandCombat, MotionStance.SwordCombat)));
            // the motion table links only a stance the combat table does not list: no stock swing, so the form is Melee by improvisation (rule 14)
            Assert.AreEqual(MuleArchetype.Melee, Classify(Donor(), MotionWith(MotionStance.NonCombat), CombatWith(MotionStance.HandCombat, MotionStance.SwordCombat)));
        }

        [TestMethod]
        public void A_form_with_no_attack_motions_is_still_Melee_never_null()
        {
            // the combat table lists a stance, the motion table has no Ready link for it: nothing to swing from, so it improvises (rule 14)
            Assert.AreEqual(MuleArchetype.Melee, Classify(Donor(), MotionWith(), CombatWith(MotionStance.HandCombat)), "no link");
            Assert.AreEqual(MuleArchetype.Melee, Classify(Donor(), MotionWith(MotionStance.HandCombat), CombatWith()), "no stance listed");
            Assert.AreEqual(MuleArchetype.Melee, Classify(Donor(), null, CombatWith(MotionStance.HandCombat)), "no motion table in the dat");
            Assert.AreEqual(MuleArchetype.Melee, Classify(Donor(), MotionWith(MotionStance.HandCombat), null), "no combat table in the dat");
            Assert.AreEqual(MuleArchetype.Melee, Classify(Donor(combat: null), MotionWith(MotionStance.HandCombat), CombatWith(MotionStance.HandCombat)), "the donor names no combat table");
            Assert.AreEqual(MuleArchetype.Melee, Classify(Donor(motion: null), MotionWith(MotionStance.HandCombat), CombatWith(MotionStance.HandCombat)), "the donor names no motion table");
        }

        // ---- missile ----------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void A_launcher_in_a_Wield_row_is_Missile_even_with_no_attack_motions()
        {
            var donor = Donor();
            donor.PropertiesCreateList.Add(Row(BowWcid, DestinationType.Wield));

            Assert.AreEqual(MuleArchetype.Missile, Classify(donor));
            Assert.AreEqual(BowWcid, MuleFormCombat.FindLauncher(donor, NoTreasure));
        }

        [TestMethod]
        public void A_thrown_weapon_in_a_Wield_row_is_Missile_too()
        {
            var donor = Donor();
            donor.PropertiesCreateList.Add(Row(ThrownWcid, DestinationType.Wield));

            Assert.AreEqual(MuleArchetype.Missile, Classify(donor));
        }

        [TestMethod]
        public void A_launcher_in_the_WieldedTreasureType_rows_is_Missile()
        {
            var donor = Donor();
            donor.PropertiesDID[PropertyDataId.WieldedTreasureType] = TreasureType;

            var asked = new List<uint>();
            Func<uint, IEnumerable<uint>> treasure = type =>
            {
                asked.Add(type);
                return type == TreasureType ? new uint[] { SwordWcid, CrossbowWcid } : Array.Empty<uint>();
            };

            Assert.AreEqual(MuleArchetype.Missile, Classify(donor, treasure: treasure));
            Assert.AreEqual(CrossbowWcid, MuleFormCombat.FindLauncher(donor, treasure), "the first launcher among the rows");
            CollectionAssert.Contains(asked, TreasureType);
        }

        [TestMethod]
        public void A_launcher_that_is_not_wielded_or_a_sword_is_not_Missile()
        {
            var donor = Donor();
            donor.PropertiesCreateList.Add(Row(BowWcid, DestinationType.Contain));
            donor.PropertiesCreateList.Add(Row(SwordWcid, DestinationType.Wield));
            donor.PropertiesCreateList.Add(Row(123456, DestinationType.Wield));

            Assert.IsNull(MuleFormCombat.FindLauncher(donor, NoTreasure));
            Assert.AreEqual(MuleArchetype.Melee, Classify(donor), "no motions either, so it fights as Melee with an improvised strike");
        }

        [TestMethod]
        public void A_launcher_the_world_cannot_supply_is_no_launcher_so_the_form_falls_back_to_Melee()
        {
            var motion = MotionWith(MotionStance.HandCombat);
            var combat = CombatWith(MotionStance.HandCombat);

            // (donor launcher, the fixed weenie that goes missing): the atlatl's dart, the crossbow itself, the thrown dart
            foreach (var (donorLauncher, missing) in new[] { (AtlatlWcid, 12464u), (CrossbowWcid, 312u), (ThrownWcid, 316u), (BowWcid, 306u), (BowWcid, 300u) })
            {
                var donor = Donor();
                donor.PropertiesCreateList.Add(Row(donorLauncher, DestinationType.Wield));

                Assert.AreEqual(MuleArchetype.Missile, Classify(donor, motion, combat), $"control, nothing missing ({donorLauncher})");

                var present = MuleFormCombat.WeenieOf;
                MuleFormCombat.WeenieOf = wcid => wcid == missing ? null : present(wcid);

                Assert.AreEqual(MuleArchetype.Melee, Classify(donor, motion, combat), $"{missing} missing: a donor that can melee fights as Melee");
                Assert.AreEqual(MuleArchetype.Melee, Classify(donor), $"{missing} missing: a donor with no attack motions still fights as Melee, improvised");
                Assert.AreSame(MuleFormCombat.Loadout.None, MuleFormCombat.LoadoutFor(donor, MuleArchetype.Missile), $"{missing} missing: never a loadout holding nothing");

                MuleFormCombat.WeenieOf = present;
            }
        }

        [TestMethod]
        public void A_thrown_weapon_needs_no_ammo_weenie()
        {
            var donor = Donor();
            donor.PropertiesCreateList.Add(Row(ThrownWcid, DestinationType.Wield));

            Assert.IsTrue(MuleFormCombat.FixedLoadoutExists(ThrownWcid));
            Assert.AreEqual(MuleArchetype.Missile, Classify(donor));
        }

        // ---- caster -----------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void Offensive_spells_in_the_spellbook_make_a_Caster()
        {
            var donor = Donor();
            donor.PropertiesSpellBook[FireBolt] = 1.0f;

            Assert.AreEqual(MuleArchetype.Caster, Classify(donor));
        }

        [TestMethod]
        public void A_spellbook_of_buffs_and_debuffs_is_not_a_Caster()
        {
            var donor = Donor();
            donor.PropertiesSpellBook[Buff] = 1.0f;
            donor.PropertiesSpellBook[Debuff] = 1.0f;

            Assert.AreEqual(MuleArchetype.Melee, Classify(donor, MotionWith(MotionStance.HandCombat), CombatWith(MotionStance.HandCombat)));
            Assert.AreEqual(0, MuleFormCombat.OffensiveSpells(donor).Count);
        }

        [TestMethod]
        public void A_cast_only_spell_based_ranged_donor_is_a_Caster_not_a_Missile_fighter()
        {
            // a ranged attacker that throws spells AND carries a launcher, but is AiCastOnly (it never attacks physically in the wild):
            // the spell makes it a pure caster. (Without the flag it is now a MissileCaster: Offensive_spells_and_a_launcher_are_a_MissileCaster.)
            var donor = Donor();
            donor.PropertiesCreateList.Add(Row(BowWcid, DestinationType.Wield));
            donor.PropertiesSpellBook[FireBolt] = 1.0f;
            donor.PropertiesBool = new Dictionary<PropertyBool, bool> { [PropertyBool.AiCastOnly] = true };

            Assert.AreEqual(MuleArchetype.Caster, Classify(donor, MotionWith(MotionStance.HandCombat), CombatWith(MotionStance.HandCombat)));
        }

        [TestMethod]
        public void Precedence_is_MissileCaster_then_MeleeCaster_then_Caster_then_Missile_then_Melee()
        {
            var motion = MotionWith(MotionStance.HandCombat);
            var combat = CombatWith(MotionStance.HandCombat);

            var all = Donor();
            all.PropertiesCreateList.Add(Row(BowWcid, DestinationType.Wield));
            all.PropertiesSpellBook[Streak] = 2.50f;
            all.PropertiesBodyPart = Parts(10);
            Assert.AreEqual(MuleArchetype.MissileCaster, Classify(all, motion, combat), "spells, a launcher and a hitting body part");

            all.PropertiesCreateList.Clear();
            Assert.AreEqual(MuleArchetype.MeleeCaster, Classify(all, motion, combat), "without the launcher: spells and a hitting body part");

            all.PropertiesBodyPart = Parts(0);
            Assert.AreEqual(MuleArchetype.Caster, Classify(all, motion, combat), "without anything that hits: spells alone");

            var launcherAndMelee = Donor();
            launcherAndMelee.PropertiesCreateList.Add(Row(BowWcid, DestinationType.Wield));
            launcherAndMelee.PropertiesBodyPart = Parts(10);
            Assert.AreEqual(MuleArchetype.Missile, Classify(launcherAndMelee, motion, combat), "no spells: a launcher beats a melee body");

            var melee = Donor();
            melee.PropertiesBodyPart = Parts(10);
            Assert.AreEqual(MuleArchetype.Melee, Classify(melee, motion, combat), "no spells and no launcher");
        }

        // ---- hybrids -----------------------------------------------------------------------------------------------------------

        private static IDictionary<CombatBodyPart, PropertiesBodyPart> Parts(params int[] dvals)
        {
            var result = new Dictionary<CombatBodyPart, PropertiesBodyPart>();
            var keys = new[] { CombatBodyPart.Head, CombatBodyPart.Hand, CombatBodyPart.Chest };

            for (var i = 0; i < dvals.Length; i++)
                result[keys[i]] = new PropertiesBodyPart { DType = DamageType.Bludgeon, DVal = dvals[i], DVar = 0.4f, BaseArmor = 10 };

            return result;
        }

        private static readonly MotionTable HandMotion = MotionWith(MotionStance.HandCombat);
        private static readonly CombatManeuverTable HandCombat = CombatWith(MotionStance.HandCombat);

        // 2.50 is the monster encoding of a 50 percent roll (above 2.0 is the percentage over 2.0); a plain 1.0 would be one percent
        private static Weenie Caster(float probability = 2.50f)
        {
            var donor = Donor();
            donor.PropertiesSpellBook[FireBolt] = probability;
            return donor;
        }

        [TestMethod]
        public void Offensive_spells_and_a_launcher_are_a_MissileCaster()
        {
            var donor = Caster();
            donor.PropertiesCreateList.Add(Row(BowWcid, DestinationType.Wield));

            Assert.AreEqual(MuleArchetype.MissileCaster, Classify(donor), "no combat stance is needed: the launcher is the physical half");
            Assert.AreEqual(MuleArchetype.MissileCaster, Classify(donor, HandMotion, HandCombat), "and it beats a melee body");

            var thrown = Caster();
            thrown.PropertiesCreateList.Add(Row(ThrownWcid, DestinationType.Wield));
            Assert.AreEqual(MuleArchetype.MissileCaster, Classify(thrown), "a thrown weapon is a launcher too");

            var treasure = Caster();
            treasure.PropertiesDID[PropertyDataId.WieldedTreasureType] = TreasureType;
            Assert.AreEqual(MuleArchetype.MissileCaster, Classify(treasure, treasure: type => type == TreasureType ? new[] { CrossbowWcid } : Array.Empty<uint>()));
        }

        [TestMethod]
        public void Offensive_spells_and_a_hitting_body_part_are_a_MeleeCaster()
        {
            var donor = Caster();
            donor.PropertiesBodyPart = Parts(0, 12);

            Assert.AreEqual(MuleArchetype.MeleeCaster, Classify(donor, HandMotion, HandCombat));
        }

        [TestMethod]
        public void Offensive_spells_and_a_usable_melee_weapon_are_a_MeleeCaster_even_with_a_harmless_body()
        {
            var motion = MotionWith(MotionStance.SwordCombat);
            var combat = CombatWith(MotionStance.SwordCombat);

            var wielded = Caster();
            wielded.PropertiesBodyPart = Parts(0, 0);
            wielded.PropertiesCreateList.Add(Row(UsableSwordWcid, DestinationType.Wield));
            Assert.AreEqual(MuleArchetype.MeleeCaster, Classify(wielded, motion, combat), "a Wield row");

            var treasured = Caster();
            treasured.PropertiesBodyPart = Parts(0);
            treasured.PropertiesDID[PropertyDataId.WieldedTreasureType] = TreasureType;
            Assert.AreEqual(MuleArchetype.MeleeCaster, Classify(treasured, motion, combat, type => type == TreasureType ? new[] { UsableSwordWcid } : Array.Empty<uint>()), "a WieldedTreasureType row");

            // controls: a sword that does no damage, one that goes in the wrong slot, and one whose stance the form cannot play
            var damageless = Caster();
            damageless.PropertiesBodyPart = Parts(0);
            damageless.PropertiesCreateList.Add(Row(SwordWcid, DestinationType.Wield));
            Assert.AreEqual(MuleArchetype.Caster, Classify(damageless, motion, combat), "the plain sword has no Damage");

            Assert.AreEqual(MuleArchetype.Caster, Classify(wielded, HandMotion, HandCombat), "the form cannot play the sword stance");
        }

        [TestMethod]
        public void A_caster_whose_melee_has_no_damaging_part_and_no_weapon_stays_a_Caster()
        {
            var noParts = Caster();
            Assert.AreEqual(MuleArchetype.Caster, Classify(noParts, HandMotion, HandCombat), "a motion table that stands in a stance and nothing that hits");

            var zeroParts = Caster();
            zeroParts.PropertiesBodyPart = Parts(0, 0, 0);
            Assert.AreEqual(MuleArchetype.Caster, Classify(zeroParts, HandMotion, HandCombat), "every body part has a damage value of 0");

            var noStance = Caster();
            noStance.PropertiesBodyPart = Parts(10);
            Assert.AreEqual(MuleArchetype.Caster, Classify(noStance, MotionWith(), HandCombat), "a hitting part, but the motion table has no stance to hit in");
            Assert.AreEqual(MuleArchetype.Caster, Classify(noStance), "and no tables at all");
        }

        [TestMethod]
        public void A_cast_only_donor_stays_a_Caster_whatever_else_it_carries()
        {
            var donor = Caster();
            donor.PropertiesBodyPart = Parts(10);
            donor.PropertiesCreateList.Add(Row(BowWcid, DestinationType.Wield));
            donor.PropertiesBool = new Dictionary<PropertyBool, bool> { [PropertyBool.AiCastOnly] = true };

            Assert.AreEqual(MuleArchetype.Caster, Classify(donor, HandMotion, HandCombat));

            donor.PropertiesCreateList.Clear();
            Assert.AreEqual(MuleArchetype.Caster, Classify(donor, HandMotion, HandCombat), "the same donor without the launcher");

            donor.PropertiesBool[PropertyBool.AiCastOnly] = false;
            Assert.AreEqual(MuleArchetype.MeleeCaster, Classify(donor, HandMotion, HandCombat), "control: the flag is the only difference");
        }

        [TestMethod]
        public void Unladdered_spells_never_make_a_hybrid()
        {
            var donor = Donor();
            donor.PropertiesSpellBook[UnladderedBolt] = 1.0f;
            donor.PropertiesBodyPart = Parts(10);
            donor.PropertiesCreateList.Add(Row(BowWcid, DestinationType.Wield));

            Assert.AreEqual(MuleArchetype.Missile, Classify(donor, HandMotion, HandCombat), "no offensive spell left: the launcher decides");

            donor.PropertiesCreateList.Clear();
            Assert.AreEqual(MuleArchetype.Melee, Classify(donor, HandMotion, HandCombat), "and the body after it");
        }

        [TestMethod]
        public void A_launcher_the_world_cannot_supply_leaves_a_caster_its_melee_half_or_nothing()
        {
            var donor = Caster();
            donor.PropertiesCreateList.Add(Row(BowWcid, DestinationType.Wield));
            donor.PropertiesBodyPart = Parts(10);

            var oldBow = Items[306];
            Items.Remove(306);

            try
            {
                Assert.AreEqual(MuleArchetype.MeleeCaster, Classify(donor, HandMotion, HandCombat), "the fixed bow is missing: the melee half it can still do");
                Assert.AreEqual(MuleArchetype.Caster, Classify(donor), "and a pure caster when it cannot melee either");
            }
            finally
            {
                Items[306] = oldBow;
            }
        }

        [TestMethod]
        public void A_donor_that_almost_never_casts_is_classified_by_its_physical_attack_alone()
        {
            // the monster encoding: above 2.0 is the percentage over 2.0 (2.03 is 3 percent, 2.06 is 6), up to 2.0 itself a plain percentage (so at most 2 percent)
            var launcher = Caster(2.03f);
            launcher.PropertiesCreateList.Add(Row(BowWcid, DestinationType.Wield));
            Assert.AreEqual(MuleArchetype.Missile, Classify(launcher), "3 percent: the launcher is all it is");

            launcher.PropertiesSpellBook[FireBolt] = 2.06f;
            Assert.AreEqual(MuleArchetype.MissileCaster, Classify(launcher), "6 percent: a real caster half");

            var melee = Caster(1.5f);
            melee.PropertiesBodyPart = Parts(40);
            Assert.AreEqual(MuleArchetype.Melee, Classify(melee, HandMotion, HandCombat), "1.5 percent in the plain encoding: a melee fighter with a trinket spell");

            melee.PropertiesSpellBook[FireBolt] = 2.07f;
            Assert.AreEqual(MuleArchetype.MeleeCaster, Classify(melee, HandMotion, HandCombat), "7 percent");

            // the chance is the whole offensive book: two 3 percent spells fire 5.9 percent of the time
            melee.PropertiesSpellBook[FireBolt] = 2.03f;
            melee.PropertiesSpellBook[Streak] = 2.03f;
            Assert.AreEqual(MuleArchetype.MeleeCaster, Classify(melee, HandMotion, HandCombat));

            // a spell that fires seldom, and nothing physical behind it: still the pure caster it was
            var stationary = Caster(2.01f);
            Assert.AreEqual(MuleArchetype.Caster, Classify(stationary, HandMotion, HandCombat), "no hitting part");
            Assert.AreEqual(MuleArchetype.Caster, Classify(stationary), "no stance at all");

            // a cast-only donor never swings, so its low number changes nothing
            var castOnly = Caster(2.01f);
            castOnly.PropertiesBodyPart = Parts(40);
            castOnly.PropertiesBool = new Dictionary<PropertyBool, bool> { [PropertyBool.AiCastOnly] = true };
            Assert.AreEqual(MuleArchetype.Caster, Classify(castOnly, HandMotion, HandCombat));
        }

        [TestMethod]
        public void A_donor_authored_at_exactly_five_percent_is_a_hybrid_despite_the_float_rounding()
        {
            // 2.05f minus 2.0f is 0.0499999 in single precision: 494 prod weenies carry one spell, 11 of them a single 2.05
            var launcher = Caster(2.05f);
            launcher.PropertiesCreateList.Add(Row(BowWcid, DestinationType.Wield));

            Assert.IsTrue(MuleFormCombat.CastChance(launcher) < MuleFormCombat.MinimumCastChance, "fixture: the raw chance really does read just under the cut");
            Assert.AreEqual(MuleArchetype.MissileCaster, Classify(launcher), "a 5 percent donor is a caster half");

            var melee = Caster(2.05f);
            melee.PropertiesBodyPart = Parts(40);
            Assert.AreEqual(MuleArchetype.MeleeCaster, Classify(melee, HandMotion, HandCombat));

            // the slack is float noise, not a lower cut: 4.9 percent is still below it
            melee.PropertiesSpellBook[FireBolt] = 2.049f;
            Assert.AreEqual(MuleArchetype.Melee, Classify(melee, HandMotion, HandCombat));
        }

        [TestMethod]
        public void CastChance_is_the_chance_one_roll_of_the_offensive_book_fires()
        {
            Assert.AreEqual(0.30, MuleFormCombat.CastChance(Caster(2.30f)), 1e-6, "above 2.0 is the percentage over 2.0");
            Assert.AreEqual(0.015, MuleFormCombat.CastChance(Caster(1.5f)), 1e-6, "up to 2.0 a plain percentage");
            Assert.AreEqual(1.0, MuleFormCombat.CastChance(Caster(7.0f)), 1e-6, "a value past 3.0 is clamped to certain, as the monster roll treats it");
            Assert.AreEqual(0.01, MuleFormCombat.CastChance(Caster(1.0f)), 1e-6, "which is why a flat 1.0 book almost never casts");

            var two = Caster(2.20f);
            two.PropertiesSpellBook[Streak] = 2.50f;
            Assert.AreEqual(0.60, MuleFormCombat.CastChance(two), 1e-6, "1 - 0.8 x 0.5");

            two.PropertiesSpellBook[Buff] = 2.90f;
            two.PropertiesSpellBook[UnladderedBolt] = 2.90f;
            Assert.AreEqual(0.60, MuleFormCombat.CastChance(two), 1e-6, "a buff and an unladdered spell are not on the mule's book, so they do not count");

            Assert.AreEqual(0.0, MuleFormCombat.CastChance(Donor()), 1e-9);
            Assert.AreEqual(0.0, MuleFormCombat.CastChance(null), 1e-9);
        }

        [TestMethod]
        public void A_body_part_must_hit_for_at_least_the_curves_lowest_damage_to_count_as_an_attack()
        {
            var floor = MuleLevelCurve.Row(MuleArchetype.Caster, 1).DamageVal;
            Assert.AreEqual(floor, MuleFormCombat.MinimumBodyPartDamage);
            Assert.AreEqual(5, floor, "pins the table's level 1 figure the constant follows");

            var touch = Caster();
            touch.PropertiesBodyPart = Parts(floor - 1, 1);
            Assert.AreEqual(MuleArchetype.Caster, Classify(touch, HandMotion, HandCombat), "a part that hits for less than the floor is a touch");

            var bite = Caster();
            bite.PropertiesBodyPart = Parts(floor - 1, floor);
            Assert.AreEqual(MuleArchetype.MeleeCaster, Classify(bite, HandMotion, HandCombat), "one part at the floor is enough");
        }

        [TestMethod]
        public void LoadoutFor_a_hybrid_brings_both_halves()
        {
            var donor = Caster();
            donor.PropertiesCreateList.Add(Row(CrossbowWcid, DestinationType.Wield));
            donor.PropertiesSpellBook[Buff] = 1.0f;

            var missileCaster = MuleFormCombat.LoadoutFor(donor, MuleArchetype.MissileCaster);
            Assert.AreEqual(312u, missileCaster.Launcher);
            Assert.AreEqual(305u, missileCaster.Ammo);
            CollectionAssert.AreEqual(new[] { FireBolt }, missileCaster.Spells.ToArray(), "its offensive spells ride with the launcher");

            var plain = MuleFormCombat.LoadoutFor(donor, MuleArchetype.Missile);
            Assert.AreEqual(0, plain.Spells.Count, "control: a pure Missile mule still carries no spells");

            var meleeCaster = MuleFormCombat.LoadoutFor(Caster(), MuleArchetype.MeleeCaster);
            Assert.IsNull(meleeCaster.Launcher);
            CollectionAssert.AreEqual(new[] { FireBolt }, meleeCaster.Spells.ToArray());
            Assert.IsNull(meleeCaster.MeleeWeapon, "a donor with no weapon brings none");
        }

        [TestMethod]
        public void OffensiveSpells_keeps_the_book_order_and_only_the_offensive_ids()
        {
            var donor = Donor();
            donor.PropertiesSpellBook[Streak] = 1.0f;
            donor.PropertiesSpellBook[Buff] = 1.0f;
            donor.PropertiesSpellBook[FireBolt] = 0.5f;
            donor.PropertiesSpellBook[Debuff] = 1.0f;

            CollectionAssert.AreEqual(new[] { Streak, FireBolt }, MuleFormCombat.OffensiveSpells(donor).ToArray());
            Assert.AreEqual(0, MuleFormCombat.OffensiveSpells(Donor()).Count);
            Assert.AreEqual(0, MuleFormCombat.OffensiveSpells(null).Count);
        }

        // ---- the stand-in path --------------------------------------------------------------------------------------------------

        [TestMethod]
        public void A_stand_in_donor_is_improvised_from_the_stand_in_motion_table_not_its_own()
        {
            Assert.IsTrue(MuleFormStandIn.TryGet(MuleFormStandIn.DarkSarcophagusWcid, out var standIn), "the Dark Sarcophagus has a stand-in");

            var combat = CombatWith(MotionStance.HandCombat);
            var ownTableLinks = MotionWith(MotionStance.HandCombat);
            var emptyTable = MotionWith();
            var donor = Donor(MuleFormStandIn.DarkSarcophagusWcid);

            // classification no longer depends on the table (rule 14: the overall fallback is Melee) ...
            Func<uint, MotionTable> tables = id => id == standIn.MotionTable ? emptyTable : id == DonorMotion ? ownTableLinks : null;
            Assert.AreEqual(MuleArchetype.Melee, MuleFormCombat.Classify(donor, tables, _ => combat, NoTreasure));

            // ... which table the form SWINGS from does: the mule wears the stand-in's table and has no combat table (MuleFormBody removes the donor's),
            // so the coffin improvises, where the donor's own table (links, and a combat table) would have handed it the stock path
            Func<uint, CombatManeuverTable> combatTables = _ => combat;
            Assert.IsNotNull(ACE.Server.WorldObjects.FightingMule.ReadPlan(standIn.MotionTable, 0, MotionStance.HandCombat, tables, combatTables, _ => 1.0f, _ => false), "the stand-in's coffin table cannot swing, so it improvises");
            Assert.IsNull(ACE.Server.WorldObjects.FightingMule.ReadPlan(DonorMotion, DonorCombat, MotionStance.HandCombat, tables, combatTables, _ => 1.0f, _ => false), "control: the donor's own table and combat table swing the stock way");
        }

        [TestMethod]
        public void A_stand_in_donor_with_spells_or_a_launcher_still_follows_the_precedence()
        {
            var donor = Donor(MuleFormStandIn.DarkSarcophagusWcid);
            donor.PropertiesSpellBook[FireBolt] = 1.0f;

            Assert.AreEqual(MuleArchetype.Caster, MuleFormCombat.Classify(donor, _ => null, _ => null, NoTreasure));
        }

        [TestMethod]
        public void A_null_donor_is_refused_by_Classify_and_is_Melee_in_the_live_wrapper()
        {
            Assert.ThrowsExactly<ArgumentNullException>(() => MuleFormCombat.Classify(null, _ => null, _ => null, NoTreasure));
            Assert.AreEqual(MuleArchetype.Melee, MuleFormCombat.ClassifyLive(null), "the default look is the Lugian body, which melees");
        }

        // ---- the launcher table --------------------------------------------------------------------------------------------------

        [TestMethod]
        public void LauncherFor_returns_one_fixed_launcher_and_ammo_per_launcher_type()
        {
            // golden wcids, verified against ace_world: 306 Longbow, 300 Arrow, 312 Light Crossbow, 305 Quarrel, 12463 Atlatl,
            // 12464 Atlatl Dart, 316 Throwing Dart
            Assert.AreEqual((306u, 300u), MuleFormCombat.LauncherFor(BowWcid));
            Assert.AreEqual((312u, 305u), MuleFormCombat.LauncherFor(CrossbowWcid));
            Assert.AreEqual((12463u, 12464u), MuleFormCombat.LauncherFor(AtlatlWcid));
            Assert.AreEqual((316u, 0u), MuleFormCombat.LauncherFor(ThrownWcid), "a thrown weapon is its own ammunition");
        }

        [TestMethod]
        public void LauncherFor_gives_a_sling_or_an_unreadable_launcher_the_bow()
        {
            Assert.AreEqual((306u, 300u), MuleFormCombat.LauncherFor(SlingWcid));
            Assert.AreEqual((306u, 300u), MuleFormCombat.LauncherFor(888888), "no such weenie");
        }

        [TestMethod]
        public void LauncherFor_is_the_same_whichever_donor_launcher_of_a_type_asks()
        {
            Items[50001] = Item(WeenieType.MissileLauncher, CombatStyle.Crossbow);

            try
            {
                Assert.AreEqual(MuleFormCombat.LauncherFor(CrossbowWcid), MuleFormCombat.LauncherFor(50001));
            }
            finally
            {
                Items.Remove(50001);
            }
        }

        [TestMethod]
        public void A_spell_with_no_tier_ladder_is_not_an_offensive_spell_for_a_mule()
        {
            // I1 (final review, rules 16-18): the curve can only move a laddered spell, so an unladdered damaging spell would be cast at its authored strength
            var donor = Donor();
            donor.PropertiesSpellBook[UnladderedBolt] = 1.0f;
            donor.PropertiesSpellBook[FireBolt] = 1.0f;

            CollectionAssert.AreEqual(new[] { FireBolt }, MuleFormCombat.OffensiveSpells(donor).ToArray());
            CollectionAssert.AreEqual(new[] { FireBolt }, MuleFormCombat.LoadoutFor(donor, MuleArchetype.Caster).Spells.ToArray());
            Assert.AreEqual(MuleArchetype.Caster, Classify(donor));
        }

        [TestMethod]
        public void A_donor_whose_only_damaging_spells_have_no_ladder_falls_back_as_if_it_had_no_spells()
        {
            var motion = MotionWith(MotionStance.HandCombat);
            var combat = CombatWith(MotionStance.HandCombat);

            var unladdered = Donor();
            unladdered.PropertiesSpellBook[UnladderedBolt] = 1.0f;

            Assert.AreEqual(0, MuleFormCombat.OffensiveSpells(unladdered).Count);
            Assert.AreEqual(MuleArchetype.Melee, Classify(unladdered, motion, combat), "falls through to Melee like a donor with no spells");

            var withLauncher = Donor();
            withLauncher.PropertiesCreateList.Add(Row(BowWcid, DestinationType.Wield));
            withLauncher.PropertiesSpellBook[UnladderedBolt] = 1.0f;

            Assert.AreEqual(MuleArchetype.Missile, Classify(withLauncher, motion, combat), "falls through to Missile when it carries a launcher");

            Assert.AreEqual(MuleArchetype.Melee, Classify(unladdered), "and to Melee (improvised) with no attack motions");
        }

        [TestMethod]
        public void LoadoutFor_carries_the_launcher_and_ammo_for_Missile_and_the_spells_for_Caster_and_nothing_else()
        {
            var donor = Donor();
            donor.PropertiesCreateList.Add(Row(CrossbowWcid, DestinationType.Wield));
            donor.PropertiesSpellBook[FireBolt] = 1.0f;
            donor.PropertiesSpellBook[Buff] = 1.0f;

            var missile = MuleFormCombat.LoadoutFor(donor, MuleArchetype.Missile);
            Assert.AreEqual(312u, missile.Launcher);
            Assert.AreEqual(305u, missile.Ammo);
            Assert.AreEqual(0, missile.Spells.Count);

            var thrown = Donor();
            thrown.PropertiesCreateList.Add(Row(ThrownWcid, DestinationType.Wield));
            var dart = MuleFormCombat.LoadoutFor(thrown, MuleArchetype.Missile);
            Assert.AreEqual(316u, dart.Launcher);
            Assert.IsNull(dart.Ammo, "a thrown weapon has no separate ammunition row");

            var caster = MuleFormCombat.LoadoutFor(donor, MuleArchetype.Caster);
            Assert.IsNull(caster.Launcher);
            CollectionAssert.AreEqual(new[] { FireBolt }, caster.Spells.ToArray());

            Assert.AreSame(MuleFormCombat.Loadout.None, MuleFormCombat.LoadoutFor(donor, MuleArchetype.Melee));
            Assert.AreSame(MuleFormCombat.Loadout.None, MuleFormCombat.LoadoutFor(donor, null));
            Assert.AreSame(MuleFormCombat.Loadout.None, MuleFormCombat.LoadoutFor(null, MuleArchetype.Missile));
        }

        // ---- the Probe -----------------------------------------------------------------------------------------------------------

        public TestContext TestContext { get; set; }

        /// <summary>
        /// Classifies the three shipped effigy donors (35132, 192, 2612) against the real dats and a real world database, and prints
        /// the result. Env-gated and in the Probe category, so CI's TestCategory!=Probe filter skips it. Env:
        /// ACE_DAT_PATH (a directory with client_portal.dat), ACE_MULE_PROBE_USER (a READ-ONLY account on the world database;
        /// Inconclusive when absent), ACE_MULE_PROBE_PASSWORD, ACE_MULE_PROBE_HOST (default 127.0.0.1), ACE_MULE_PROBE_PORT
        /// (default 3306), ACE_MULE_PROBE_DB (default ace_world). It only ever SELECTs.
        /// </summary>
        [TestMethod]
        [TestCategory("Probe")]
        public void Probe_classifies_the_three_shipped_effigy_donors_from_the_real_dats_and_world_database()
        {
            var user = System.Environment.GetEnvironmentVariable("ACE_MULE_PROBE_USER");

            if (string.IsNullOrEmpty(user))
                Assert.Inconclusive("ACE_MULE_PROBE_USER is not set; the live probe did not run.");

            var datDir = System.Environment.GetEnvironmentVariable("ACE_DAT_PATH");

            if (string.IsNullOrEmpty(datDir) || !File.Exists(Path.Combine(datDir, "client_portal.dat")))
                Assert.Inconclusive("ACE_DAT_PATH does not name a directory with client_portal.dat; the live probe did not run.");

            if (DatManager.PortalDat == null)
            {
                System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
                DatManager.Initialize(datDir, true, false);
            }

            var host = System.Environment.GetEnvironmentVariable("ACE_MULE_PROBE_HOST");
            var port = System.Environment.GetEnvironmentVariable("ACE_MULE_PROBE_PORT");
            var db = System.Environment.GetEnvironmentVariable("ACE_MULE_PROBE_DB");
            var connString = $"server={(string.IsNullOrEmpty(host) ? "127.0.0.1" : host)};port={(string.IsNullOrEmpty(port) ? "3306" : port)};" +
                $"database={(string.IsNullOrEmpty(db) ? "ace_world" : db)};user={user};password={System.Environment.GetEnvironmentVariable("ACE_MULE_PROBE_PASSWORD") ?? ""}";

            using var conn = new MySqlConnection(connString);
            conn.Open();

            var cache = new Dictionary<uint, Weenie>();

            Weenie Load(uint wcid)
            {
                if (cache.TryGetValue(wcid, out var cached))
                    return cached;

                var weenie = ReadWeenie(conn, wcid);
                cache[wcid] = weenie;
                return weenie;
            }

            try
            {
                // the live spell test (the portal dat's spell table) and the world database behind this connection; Cleanup restores
                // the seams this class's Setup replaced
                MuleFormCombat.ResetSeams();
                MuleFormCombat.WeenieOf = Load;

                foreach (var wcid in new uint[] { 35132, 192, 2612 })
                {
                    var donor = Load(wcid);
                    Assert.IsNotNull(donor, $"weenie {wcid} is in the world database");

                    var archetype = MuleFormCombat.Classify(donor,
                        id => DatManager.PortalDat.ReadFromDat<MotionTable>(id),
                        id => DatManager.PortalDat.ReadFromDat<CombatManeuverTable>(id),
                        type => ReadTreasure(conn, type));

                    TestContext.WriteLine($"PROBE donor {wcid}: archetype = {(archetype.HasValue ? archetype.Value.ToString() : "null (cannot fight)")}, " +
                        $"offensive spells = {MuleFormCombat.OffensiveSpells(donor).Count}, launcher = {MuleFormCombat.FindLauncher(donor, type => ReadTreasure(conn, type))?.ToString() ?? "none"}");
                }
            }
            finally
            {
                MuleFormCombat.ResetSeams();
            }
        }

        private static IEnumerable<uint> ReadTreasure(MySqlConnection conn, uint treasureType)
        {
            var result = new List<uint>();

            using var cmd = new MySqlCommand("SELECT weenie_Class_Id FROM treasure_wielded WHERE treasure_Type = @t", conn);
            cmd.Parameters.AddWithValue("@t", treasureType);

            using var reader = cmd.ExecuteReader();

            while (reader.Read())
                result.Add(Convert.ToUInt32(reader.GetValue(0)));

            return result;
        }

        private static Weenie ReadWeenie(MySqlConnection conn, uint wcid)
        {
            Weenie weenie = null;

            using (var cmd = new MySqlCommand("SELECT type FROM weenie WHERE class_Id = @w", conn))
            {
                cmd.Parameters.AddWithValue("@w", wcid);
                var type = cmd.ExecuteScalar();

                if (type == null)
                    return null;

                weenie = new Weenie
                {
                    WeenieClassId = wcid,
                    WeenieType = (WeenieType)Convert.ToInt32(type),
                    PropertiesDID = new Dictionary<PropertyDataId, uint>(),
                    PropertiesInt = new Dictionary<PropertyInt, int>(),
                    PropertiesCreateList = new List<PropertiesCreateList>(),
                    PropertiesSpellBook = new Dictionary<int, float>(),
                };
            }

            using (var cmd = new MySqlCommand("SELECT type, value FROM weenie_properties_d_i_d WHERE object_Id = @w", conn))
            {
                cmd.Parameters.AddWithValue("@w", wcid);
                using var reader = cmd.ExecuteReader();

                while (reader.Read())
                    weenie.PropertiesDID[(PropertyDataId)Convert.ToInt32(reader.GetValue(0))] = Convert.ToUInt32(reader.GetValue(1));
            }

            using (var cmd = new MySqlCommand("SELECT type, value FROM weenie_properties_int WHERE object_Id = @w AND type = 46", conn))
            {
                cmd.Parameters.AddWithValue("@w", wcid);
                using var reader = cmd.ExecuteReader();

                while (reader.Read())
                    weenie.PropertiesInt[PropertyInt.DefaultCombatStyle] = Convert.ToInt32(reader.GetValue(1));
            }

            using (var cmd = new MySqlCommand("SELECT weenie_Class_Id, destination_Type FROM weenie_properties_create_list WHERE object_Id = @w", conn))
            {
                cmd.Parameters.AddWithValue("@w", wcid);
                using var reader = cmd.ExecuteReader();

                while (reader.Read())
                    weenie.PropertiesCreateList.Add(new PropertiesCreateList { WeenieClassId = Convert.ToUInt32(reader.GetValue(0)), DestinationType = (DestinationType)Convert.ToInt32(reader.GetValue(1)) });
            }

            using (var cmd = new MySqlCommand("SELECT spell, probability FROM weenie_properties_spell_book WHERE object_Id = @w", conn))
            {
                cmd.Parameters.AddWithValue("@w", wcid);
                using var reader = cmd.ExecuteReader();

                while (reader.Read())
                    weenie.PropertiesSpellBook[Convert.ToInt32(reader.GetValue(0))] = Convert.ToSingle(reader.GetValue(1));
            }

            return weenie;
        }
    }

    internal static class WeenieTestExtensions
    {
        /// <summary>Applies <paramref name="init"/> to the weenie and returns it, so a fixture can finish a weenie inside an expression.</summary>
        internal static Weenie With(this Weenie weenie, Action<Weenie> init)
        {
            init(weenie);
            return weenie;
        }
    }
}
