using System;
using System.Collections.Generic;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Common;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Managers;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Fighting Mules, hybrid archetypes (MeleeCaster, MissileCaster): a donor that casts AND physically attacks keeps both halves.
    /// The shaped weenie (the donor's own spell probabilities, both skill sets), the one-row stamp (both halves from the CASTER curve
    /// row), the attack pick through the real Creature.GetNextAttackType (the spell roll at the donor's rate, else the physical
    /// attack), the tick wiring (a hybrid never runs the caster brain) and every switch that reads the archetype. The classifier's own
    /// cases are in MuleFormCombatTests.
    /// </summary>
    [TestClass]
    public class FightingMuleHybridTests
    {
        private const uint Account = 9721;
        private const uint Donor = 35134;

        private static uint nextGuid = 0x7E520000;
        private static uint nextWcid = 881000;

        private static readonly int FireBolt = (int)SpellId.FlameBolt3;
        private static readonly int Streak = (int)SpellId.FrostBolt3;

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            FightingMuleTestKit.EnsureReady();
            DefaultPropertyManager.LoadDefaultProperties();
        }

        private const string ConditionalSelectionKey = "monster_conditional_spell_selection";

        [TestInitialize]
        public void Setup()
        {
            // the spell roll (Creature.TryRollSpell) reads this key; a cache miss would reach the shard config database, which a unit test has none of.
            // Seeded with the shipped default, and put back to it in Cleanup
            PropertyManager.ModifyBool(ConditionalSelectionKey, DefaultPropertyManager.DefaultBooleanProperties[ConditionalSelectionKey].Item);

            // a hybrid's book reads its physical element from the weapon weenie (no world database in a unit test)
            MuleFormCombat.WeenieOf = _ => null;

            // the roll is the real one; only the Spell object it hands back is a stand-in, because building a real one needs the dats and the world database
            Creature.SpellOfRoll = id => (ACE.Server.Entity.Spell)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(ACE.Server.Entity.Spell));
        }

        [TestCleanup]
        public void Cleanup()
        {
            FightingMule.ResetSeams();
            MuleFormCombat.ResetSeams();
            Creature.SpellShapeOf = ACE.Server.Entity.MonsterSpellShapeCache.Get;
            Creature.SpellOfRoll = id => new ACE.Server.Entity.Spell(id);
            ThreadSafeRandom.Reseed(Environment.TickCount);
            PropertyManager.ModifyBool(ConditionalSelectionKey, DefaultPropertyManager.DefaultBooleanProperties[ConditionalSelectionKey].Item);
        }

        // ---- fixtures -------------------------------------------------------------------------------------------------------------

        /// <summary>The donor a hybrid is shaped from: its book carries the spells at the probabilities the wild creature rolls them at.</summary>
        private static Weenie DonorWithBook(params (int Spell, float Probability)[] book) => new Weenie
        {
            WeenieClassId = Donor,
            WeenieType = WeenieType.Creature,
            PropertiesSpellBook = book.ToDictionary(b => b.Spell, b => b.Probability),
            PropertiesBodyPart = null,
        };

        private static FightingMule Build(Player owner, MuleArchetype? archetype, Weenie donor, uint? launcher = null, uint? ammo = null, uint? weapon = null)
        {
            var spells = donor?.PropertiesSpellBook?.Keys.ToArray() ?? Array.Empty<int>();
            var shaped = FightingMuleWeenie.Shape(MuleWeaponKit.BaseWeenie(), donor, archetype, launcher, ammo, archetype?.CastsSpells() == true ? spells : Array.Empty<int>(), weapon);

            // no Wield rows: the test wields its own launcher, so no world cache is needed
            if (launcher.HasValue)
                shaped.PropertiesCreateList = new List<PropertiesCreateList>();

            return new FightingMule(shaped, new ObjectGuid(nextGuid++)) { P_PetOwner = owner };
        }

        private static void Start(FightingMule mule, Player owner, MuleArchetype? archetype, int level)
        {
            FightingMule.EnterWorldSeam = _ => false;
            mule.InitAsCombatMule(owner, archetype, Donor, level);
        }

        private static void Wield(Creature owner, WorldObject item)
        {
            owner.EquippedObjects[item.Guid] = item;
            item.Wielder = owner;
        }

        private static MissileLauncher GiveBow(Creature owner, double damageMod)
        {
            var bow = new MissileLauncher(new Weenie
            {
                WeenieClassId = nextWcid++,
                WeenieType = WeenieType.MissileLauncher,
                PropertiesInt = new Dictionary<PropertyInt, int>
                {
                    { PropertyInt.CurrentWieldedLocation, (int)EquipMask.MissileWeapon },
                    { PropertyInt.DefaultCombatStyle, (int)CombatStyle.Bow },
                    { PropertyInt.AmmoType, (int)AmmoType.Arrow },
                },
                PropertiesFloat = new Dictionary<PropertyFloat, double> { { PropertyFloat.DamageMod, damageMod } },
            }, new ObjectGuid(nextGuid++));

            Wield(owner, bow);
            return bow;
        }

        private static Ammunition GiveArrows(Creature owner, int damage)
        {
            var arrows = new Ammunition(new Weenie
            {
                WeenieClassId = nextWcid++,
                WeenieType = WeenieType.Ammunition,
                PropertiesInt = new Dictionary<PropertyInt, int>
                {
                    { PropertyInt.CurrentWieldedLocation, (int)EquipMask.MissileAmmo },
                    { PropertyInt.Damage, damage },
                    { PropertyInt.StackSize, 40 },
                    { PropertyInt.MaxStackSize, 1000 },
                    { PropertyInt.AmmoType, (int)AmmoType.Arrow },
                },
                PropertiesFloat = new Dictionary<PropertyFloat, double> { { PropertyFloat.DamageVariance, 0.4 } },
            }, new ObjectGuid(nextGuid++));

            Wield(owner, arrows);
            return arrows;
        }

        // ---- the shaped weenie -----------------------------------------------------------------------------------------------------

        [TestMethod]
        public void A_hybrid_keeps_the_donors_own_spell_probabilities_and_a_pure_caster_keeps_its_flat_book()
        {
            var donor = DonorWithBook((FireBolt, 2.30f), (Streak, 1.5f));

            foreach (var archetype in new[] { MuleArchetype.MeleeCaster, MuleArchetype.MissileCaster })
            {
                var hybrid = FightingMuleWeenie.Shape(MuleWeaponKit.BaseWeenie(), donor, archetype, null, null, new[] { FireBolt, Streak });

                Assert.AreEqual(2.30f, hybrid.PropertiesSpellBook[FireBolt], $"{archetype}: the monster encoding (2.30 is 30 percent) survives verbatim");
                Assert.AreEqual(1.5f, hybrid.PropertiesSpellBook[Streak], $"{archetype}: and a plain percentage too");
            }

            var caster = FightingMuleWeenie.Shape(MuleWeaponKit.BaseWeenie(), donor, MuleArchetype.Caster, null, null, new[] { FireBolt, Streak });
            Assert.AreEqual(1.0f, caster.PropertiesSpellBook[FireBolt], "control: a pure caster's brain picks the spell, the book's number stays 1.0");
            Assert.AreEqual(1.0f, caster.PropertiesSpellBook[Streak]);

            Assert.AreEqual(2.30f, donor.PropertiesSpellBook[FireBolt], "the donor's own book is never written");
        }

        [TestMethod]
        public void A_hybrid_is_shaped_with_both_skill_sets_and_the_physical_halfs_gear()
        {
            var donor = DonorWithBook((FireBolt, 2.30f));

            var meleeCaster = FightingMuleWeenie.Shape(MuleWeaponKit.BaseWeenie(), donor, MuleArchetype.MeleeCaster, null, null, new[] { FireBolt }, MuleWeaponKit.WeaponWcid);
            CollectionAssert.AreEquivalent(
                new[] { Skill.MeleeDefense, Skill.MissileDefense, Skill.MagicDefense, Skill.LightWeapons }.Concat(FightingMuleWeenie.MagicSchools).ToArray(),
                meleeCaster.PropertiesSkill.Keys.ToArray(), "melee skill plus every magic school");
            CollectionAssert.AreEqual(new[] { MuleWeaponKit.WeaponWcid }, meleeCaster.PropertiesCreateList.Select(r => r.WeenieClassId).ToArray(), "the donor's weapon is the one Wield row");
            Assert.IsTrue(meleeCaster.PropertiesBool[PropertyBool.ScaleWieldedToBody]);
            Assert.IsFalse(meleeCaster.PropertiesInt.ContainsKey(PropertyInt.AiAllowedCombatStyle));

            var missileCaster = FightingMuleWeenie.Shape(MuleWeaponKit.BaseWeenie(), donor, MuleArchetype.MissileCaster, 306, 300, new[] { FireBolt });
            CollectionAssert.AreEquivalent(
                new[] { Skill.MeleeDefense, Skill.MissileDefense, Skill.MagicDefense, Skill.MissileWeapons }.Concat(FightingMuleWeenie.MagicSchools).ToArray(),
                missileCaster.PropertiesSkill.Keys.ToArray(), "missile skill plus every magic school");
            CollectionAssert.AreEqual(new uint[] { 306, 300 }, missileCaster.PropertiesCreateList.Select(r => r.WeenieClassId).ToArray(), "the launcher and its ammunition");
            Assert.AreEqual((int)CombatStyle.StubbornMissile, missileCaster.PropertiesInt[PropertyInt.AiAllowedCombatStyle], "it never loses its launcher either");

            // controls: the pure archetypes' skill sets are exactly what they were
            CollectionAssert.AreEquivalent(new[] { Skill.MeleeDefense, Skill.MissileDefense, Skill.MagicDefense, Skill.LightWeapons },
                FightingMuleWeenie.Shape(MuleWeaponKit.BaseWeenie(), donor, MuleArchetype.Melee, null, null, Array.Empty<int>()).PropertiesSkill.Keys.ToArray());
            CollectionAssert.AreEquivalent(new[] { Skill.MeleeDefense, Skill.MissileDefense, Skill.MagicDefense, Skill.MissileWeapons },
                FightingMuleWeenie.Shape(MuleWeaponKit.BaseWeenie(), donor, MuleArchetype.Missile, 306, 300, Array.Empty<int>()).PropertiesSkill.Keys.ToArray());
            CollectionAssert.AreEquivalent(new[] { Skill.MeleeDefense, Skill.MissileDefense, Skill.MagicDefense }.Concat(FightingMuleWeenie.MagicSchools).ToArray(),
                FightingMuleWeenie.Shape(MuleWeaponKit.BaseWeenie(), donor, MuleArchetype.Caster, null, null, new[] { FireBolt }).PropertiesSkill.Keys.ToArray());
        }

        // ---- the stamp: the body and spells from the Caster row, the physical attack from the physical row ---------------------------

        [TestMethod]
        public void A_MeleeCaster_is_stamped_with_its_body_and_spells_from_the_Caster_row_and_its_attack_from_the_Melee_row_and_the_cached_weenies_stay_untouched()
        {
            using var kit = new MuleWeaponKit();
            var cycle = MuleAttackCycle.ReferenceCycle(60) * 1.5;
            FightingMule.AttackCycleOf = (_, _) => cycle;

            var owner = MuleWeaponKit.Owner();
            var donor = DonorWithBook((FireBolt, 2.30f));
            var mule = Build(owner, MuleArchetype.MeleeCaster, donor, weapon: MuleWeaponKit.WeaponWcid);
            var shapedBook = mule.Biota.PropertiesSpellBook.ToDictionary(k => k.Key, k => k.Value);
            var weaponBefore = kit.Weapon.PropertiesInt[PropertyInt.Damage];

            Start(mule, owner, MuleArchetype.MeleeCaster, 60);

            var row = MuleLevelCurve.Row(MuleArchetype.Caster, 60);
            var melee = MuleLevelCurve.Row(MuleArchetype.Melee, 60);
            Assert.AreNotEqual(melee.MaxHealth, row.MaxHealth, "fixture check: the Melee and Caster rows differ at this level, so the assertions below discriminate");

            // the Caster row's numbers: the body
            Assert.AreEqual((uint)row.Strength, mule.Strength.StartingValue);
            Assert.AreEqual((uint)row.MaxHealth, mule.Health.MaxValue, "the Caster row's max health");
            Assert.AreEqual((int)row.KillXp, mule.XpOverride);
            Assert.AreEqual(60, mule.MuleLevel);

            // both halves: the physical one from the Melee row (owner ruling 2026-12-19)
            Assert.AreNotEqual(melee.Attack, row.Attack, "fixture check: the Melee and Caster Attack differ at this level, so the assertion below discriminates");
            Assert.AreEqual((uint)melee.Attack, mule.GetCreatureSkill(Skill.LightWeapons).Base, "the physical half: the Melee row's Attack, as the effective value");

            foreach (var school in FightingMuleWeenie.MagicSchools)
                Assert.AreEqual((uint)row.MagicSkill, mule.GetCreatureSkill(school).Base, school.ToString());

            Assert.AreEqual(row.SpellTier, ACE.Server.ThreadDungeons.DungeonSpellTier.TierOf(mule.Biota.PropertiesSpellBook.Keys.Single()), "the magic half: the row's spell tier");
            Assert.AreEqual(2.30f, mule.Biota.PropertiesSpellBook.Values.Single(), "re-tiering keeps the donor's probability");

            // the physical half's damage: the MELEE row's DamageVal through the #2735 speed factor, on the body and on the donor weapon
            Assert.AreNotEqual(melee.DamageVal, row.DamageVal, "fixture check: the Melee and Caster DamageVal differ at this level, so the assertion below discriminates");
            var expected = Math.Max(1, (int)Math.Round(melee.DamageVal * MuleAttackCycle.Factor(cycle, 60), MidpointRounding.AwayFromZero));
            Assert.AreNotEqual(melee.DamageVal, expected, "fixture check: the slow form's factor moves the hit, so the speed factor is observable");
            Assert.AreEqual(expected, MuleWeaponKit.Hand(mule).DVal, "body part");

            var weapon = mule.GetEquippedMeleeWeapon(true);
            Assert.IsNotNull(weapon, "it wields the donor weapon like a Melee mule");
            Assert.AreEqual(expected, weapon.GetProperty(PropertyInt.Damage), "weapon, from the same figure");

            // the cached weenies are never written
            Assert.AreEqual(weaponBefore, kit.Weapon.PropertiesInt[PropertyInt.Damage]);
            Assert.AreEqual(2.30f, donor.PropertiesSpellBook[FireBolt]);
            CollectionAssert.AreEqual(shapedBook.Keys.ToArray(), new[] { FireBolt }, "fixture: the shaped book started at the donor's tier");
        }

        [TestMethod]
        public void A_MissileCaster_is_stamped_with_its_body_and_spells_from_the_Caster_row_and_its_missile_attack_from_the_Missile_row()
        {
            var owner = FightingMuleTestKit.BarePlayer(Account);
            var donor = DonorWithBook((FireBolt, 2.30f));
            var mule = Build(owner, MuleArchetype.MissileCaster, donor, 306, 300);
            GiveBow(mule, damageMod: 2.0);
            var arrows = GiveArrows(mule, damage: 30);

            Start(mule, owner, MuleArchetype.MissileCaster, 50);

            var row = MuleLevelCurve.Row(MuleArchetype.Caster, 50);
            var missile = MuleLevelCurve.Row(MuleArchetype.Missile, 50);
            Assert.AreNotEqual(missile.DamageVal, row.DamageVal, "fixture check: the Missile and Caster rows differ at this level");
            Assert.AreNotEqual(missile.Attack, row.Attack, "fixture check: the Missile and Caster Attack differ at this level");

            Assert.AreEqual((uint)missile.Attack, mule.GetCreatureSkill(Skill.MissileWeapons).Base, "the physical half: the Missile row's parity Attack, as the effective value");
            Assert.AreEqual(missile.DamageVal, (int)Math.Round(arrows.GetProperty(PropertyInt.Damage).Value * 2.0), 1, "damage x the launcher's DamageMod is the Missile row's DamageVal");
            Assert.AreEqual(missile.DamageVariance, (float)arrows.GetProperty(PropertyFloat.DamageVariance).Value, 0.0001f);

            foreach (var school in FightingMuleWeenie.MagicSchools)
                Assert.AreEqual((uint)row.MagicSkill, mule.GetCreatureSkill(school).Base, school.ToString());

            Assert.AreEqual(row.SpellTier, ACE.Server.ThreadDungeons.DungeonSpellTier.TierOf(mule.Biota.PropertiesSpellBook.Keys.Single()));
            Assert.AreEqual((uint)row.Strength, mule.Strength.StartingValue);
            Assert.AreEqual((int)row.KillXp, mule.XpOverride);

            // re-stamped at another level: the new level's numbers, not the old ones compounded
            mule.ApplyLevel(100);
            var next = MuleLevelCurve.Row(MuleArchetype.Caster, 100);
            Assert.AreEqual((uint)MuleLevelCurve.Row(MuleArchetype.Missile, 100).Attack, mule.GetCreatureSkill(Skill.MissileWeapons).Base);
            Assert.AreEqual(next.SpellTier, ACE.Server.ThreadDungeons.DungeonSpellTier.TierOf(mule.Biota.PropertiesSpellBook.Keys.Single()));
        }

        [TestMethod]
        public void Every_archetype_stamps_without_error_and_pays_the_kill_XP_of_its_table()
        {
            var owner = FightingMuleTestKit.BarePlayer(Account);
            var donor = DonorWithBook((FireBolt, 2.30f));

            foreach (var archetype in Enum.GetValues<MuleArchetype>())
            {
                var mule = Build(owner, archetype, donor);
                Start(mule, owner, archetype, 80);

                Assert.AreEqual((int)MuleLevelCurve.Row(archetype.TableOf(), 80).KillXp, mule.XpOverride, archetype.ToString());
                Assert.AreEqual(archetype, mule.Archetype);
                Assert.IsTrue(mule.CanFight);
            }
        }

        // ---- the brain and the attack pick -------------------------------------------------------------------------------------------

        [TestMethod]
        public void A_hybrid_is_a_caster_for_the_damage_rules_but_never_runs_the_caster_brain()
        {
            var owner = FightingMuleTestKit.BarePlayer(Account);
            var donor = DonorWithBook((FireBolt, 2.30f));
            FightingMule.EnterWorldSeam = _ => false;

            foreach (var archetype in new[] { MuleArchetype.MeleeCaster, MuleArchetype.MissileCaster })
            {
                var mule = Build(owner, archetype, donor, archetype == MuleArchetype.MissileCaster ? 306u : (uint?)null, archetype == MuleArchetype.MissileCaster ? 300u : (uint?)null);
                mule.InitAsCombatMule(owner, archetype, Donor, 10);

                Assert.IsTrue(mule.IsCasterPet, $"{archetype}: Focus spell damage reaches its spells like a Caster mule's");
                Assert.IsTrue(mule.IsHybridPet, archetype.ToString());
                Assert.IsFalse(mule.RunsCasterBrain, $"{archetype}: the brain only casts, so the tick must not hand it over");
                Assert.IsFalse(mule.NeverInitiates, $"{archetype}: it starts its own fights");
            }

            // controls: the pure caster is on the brain, melee and missile are on neither
            var caster = Build(owner, MuleArchetype.Caster, donor);
            caster.InitAsCombatMule(owner, MuleArchetype.Caster, Donor, 10);
            Assert.IsTrue(caster.RunsCasterBrain);
            Assert.IsFalse(caster.IsHybridPet);

            foreach (var archetype in new MuleArchetype?[] { MuleArchetype.Melee, MuleArchetype.Missile })
            {
                var plain = Build(owner, archetype, donor);
                plain.InitAsCombatMule(owner, archetype, Donor, 10);
                Assert.IsFalse(plain.IsCasterPet, archetype.ToString());
                Assert.IsFalse(plain.RunsCasterBrain, archetype.ToString());
            }
        }

        [TestMethod]
        public void The_monster_tick_and_the_target_hold_hand_only_a_brain_caster_to_TickCaster()
        {
            var tick = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Monster_Tick.cs");
            Assert.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(tick, @"this is CombatPet casterPet\s*&&\s*casterPet\.RunsCasterBrain\s*&&\s*MonsterState != State\.Return"),
                "Monster_Tick must gate TickCaster on RunsCasterBrain, not IsCasterPet: a hybrid is a caster pet that stays on the ordinary attack path");

            var pet = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/CombatPet.cs");
            Assert.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(pet, @"AttackTarget != null\s*&&\s*!RunsCasterBrain"), "a hybrid ends its owner-follow when it takes a target, as a melee mule does");

            var mule = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/FightingMule.cs");
            StringAssert.Contains(mule, "MarkHybridPet()");
        }

        [TestMethod]
        public void A_hybrid_stands_in_its_physical_stance_and_a_pure_caster_in_Magic()
        {
            Assert.AreEqual(CombatMode.Melee, FightingMule.StanceFor(MuleArchetype.MeleeCaster));
            Assert.AreEqual(CombatMode.Missile, FightingMule.StanceFor(MuleArchetype.MissileCaster));

            Assert.AreEqual(CombatMode.Magic, FightingMule.StanceFor(MuleArchetype.Caster));
            Assert.AreEqual(CombatMode.Melee, FightingMule.StanceFor(MuleArchetype.Melee));
            Assert.AreEqual(CombatMode.Missile, FightingMule.StanceFor(MuleArchetype.Missile));
            Assert.AreEqual(CombatMode.NonCombat, FightingMule.StanceFor(null));
        }

        /// <summary>One thousand attack picks through the real selection path (Creature.GetNextAttackType), seeded.</summary>
        private static Dictionary<CombatType, int> Picks(FightingMule mule, int count, int seed)
        {
            ThreadSafeRandom.Reseed(seed);
            var counts = new Dictionary<CombatType, int>();

            for (var i = 0; i < count; i++)
            {
                var type = mule.GetNextAttackType();
                counts[type] = counts.TryGetValue(type, out var n) ? n + 1 : 1;
            }

            return counts;
        }

        [TestMethod]
        public void A_MeleeCaster_casts_at_its_donors_spell_probability_and_swings_otherwise()
        {
            var owner = FightingMuleTestKit.BarePlayer(Account);
            var donor = DonorWithBook((FireBolt, 2.30f));
            var mule = Build(owner, MuleArchetype.MeleeCaster, donor);
            Start(mule, owner, MuleArchetype.MeleeCaster, 40);

            const int n = 20000;
            var counts = Picks(mule, n, seed: 20261219);

            Assert.AreEqual(0.30, counts.GetValueOrDefault(CombatType.Magic) / (double)n, 0.015, "casts at the donor's 30 percent");
            Assert.AreEqual(n, counts.GetValueOrDefault(CombatType.Magic) + counts.GetValueOrDefault(CombatType.Melee), "and every other pick is a melee swing");
            Assert.AreEqual(0, counts.GetValueOrDefault(CombatType.Missile));
        }

        [TestMethod]
        public void A_MeleeCaster_with_two_spells_rolls_them_in_book_order_like_the_wild_creature()
        {
            var owner = FightingMuleTestKit.BarePlayer(Account);
            var donor = DonorWithBook((FireBolt, 2.20f), (Streak, 2.50f));
            var mule = Build(owner, MuleArchetype.MeleeCaster, donor);
            Start(mule, owner, MuleArchetype.MeleeCaster, 40);

            const int n = 20000;
            var counts = Picks(mule, n, seed: 7);

            // one flat pass, first success wins: 1 - 0.8 x 0.5 = 0.6
            Assert.AreEqual(0.60, counts.GetValueOrDefault(CombatType.Magic) / (double)n, 0.015);
        }

        [TestMethod]
        public void A_MissileCaster_casts_at_its_donors_spell_probability_and_shoots_otherwise()
        {
            var owner = FightingMuleTestKit.BarePlayer(Account);
            var donor = DonorWithBook((FireBolt, 2.30f));
            var mule = Build(owner, MuleArchetype.MissileCaster, donor, 306, 300);
            GiveBow(mule, 1.0);
            GiveArrows(mule, 30);
            Start(mule, owner, MuleArchetype.MissileCaster, 40);

            Assert.IsTrue(mule.IsRanged, "fixture: the wielded launcher makes it a ranged attacker");

            const int n = 20000;
            var counts = Picks(mule, n, seed: 11);

            Assert.AreEqual(0.30, counts.GetValueOrDefault(CombatType.Magic) / (double)n, 0.015);
            Assert.AreEqual(n, counts.GetValueOrDefault(CombatType.Magic) + counts.GetValueOrDefault(CombatType.Missile), "and every other pick is a shot");
            Assert.AreEqual(0, counts.GetValueOrDefault(CombatType.Melee));
        }

        [TestMethod]
        public void A_hybrid_flattened_to_the_pure_casters_book_would_almost_never_cast_so_the_donors_number_is_what_the_test_pins()
        {
            // the discriminating control for the two tests above: the same mule with the pure caster's flat 1.0 book casts about one pick in a hundred
            var owner = FightingMuleTestKit.BarePlayer(Account);
            var flat = FightingMuleWeenie.Shape(MuleWeaponKit.BaseWeenie(), null, MuleArchetype.Caster, null, null, new[] { FireBolt });
            var mule = new FightingMule(flat, new ObjectGuid(nextGuid++)) { P_PetOwner = owner };
            Start(mule, owner, MuleArchetype.MeleeCaster, 40);

            const int n = 20000;
            var counts = Picks(mule, n, seed: 5);

            Assert.IsTrue(counts.GetValueOrDefault(CombatType.Magic) / (double)n < 0.03);
        }

        // ---- every switch on the archetype ----------------------------------------------------------------------------------------

        [TestMethod]
        public void A_hybrid_reads_the_Caster_table_and_every_other_archetype_reads_its_own()
        {
            Assert.AreEqual(MuleArchetype.Caster, MuleArchetype.MeleeCaster.TableOf());
            Assert.AreEqual(MuleArchetype.Caster, MuleArchetype.MissileCaster.TableOf());
            Assert.AreEqual(MuleArchetype.Melee, MuleArchetype.Melee.TableOf());
            Assert.AreEqual(MuleArchetype.Missile, MuleArchetype.Missile.TableOf());
            Assert.AreEqual(MuleArchetype.Caster, MuleArchetype.Caster.TableOf());

            for (var level = 1; level <= MuleLevelCurve.MaxLevel; level++)
            {
                Assert.AreEqual(MuleLevelCurve.Row(MuleArchetype.Caster, level), MuleLevelCurve.Row(MuleArchetype.MeleeCaster, level), $"MeleeCaster level {level}");

                // a MissileCaster reads the Caster row with the balance layer's health factor on its MaxHealth (MuleBalance; pinned in MuleBalanceTests)
                var caster = MuleLevelCurve.Row(MuleArchetype.Caster, level);

                Assert.AreEqual(caster with { MaxHealth = MuleBalance.Scaled(caster.MaxHealth, MuleBalance.MissileCasterHealthFactor(level)) }, MuleLevelCurve.Row(MuleArchetype.MissileCaster, level), $"MissileCaster level {level}");
            }
        }

        [TestMethod]
        public void A_hybrids_physical_row_is_its_physical_archetypes_and_every_other_archetypes_physical_row_is_its_own()
        {
            Assert.AreEqual(MuleArchetype.Melee, MuleArchetype.MeleeCaster.PhysicalTableOf());
            Assert.AreEqual(MuleArchetype.Missile, MuleArchetype.MissileCaster.PhysicalTableOf());

            foreach (var archetype in new[] { MuleArchetype.Melee, MuleArchetype.Missile, MuleArchetype.Caster })
                Assert.AreEqual(archetype, archetype.PhysicalTableOf(), archetype.ToString());

            for (var level = 1; level <= MuleLevelCurve.MaxLevel; level++)
            {
                // a hybrid reads the physical table WITHOUT the balance shape (MuleBalance.ApplyShape); a pure archetype's two rows agree
                Assert.AreEqual(MuleLevelCurve.UnshapedRow(MuleArchetype.Melee, level), MuleLevelCurve.PhysicalRow(MuleArchetype.MeleeCaster, level), $"MeleeCaster level {level}");
                Assert.AreEqual(MuleLevelCurve.UnshapedRow(MuleArchetype.Missile, level), MuleLevelCurve.PhysicalRow(MuleArchetype.MissileCaster, level), $"MissileCaster level {level}");
                Assert.AreEqual(MuleLevelCurve.Row(MuleArchetype.Melee, level), MuleLevelCurve.PhysicalRow(MuleArchetype.Melee, level), $"Melee level {level}");
                Assert.AreEqual(MuleLevelCurve.Row(MuleArchetype.Missile, level), MuleLevelCurve.PhysicalRow(MuleArchetype.Missile, level), $"Missile level {level}");
                Assert.AreEqual(MuleLevelCurve.Row(MuleArchetype.Caster, level), MuleLevelCurve.PhysicalRow(MuleArchetype.Caster, level), $"Caster level {level}");
            }
        }

        [TestMethod]
        public void The_curve_file_carries_no_hybrid_table_and_refuses_one()
        {
            Assert.IsFalse(MuleLevelCurve.Parse(MuleCurveText()).ContainsKey(MuleArchetype.MeleeCaster));

            var withHybrid = MuleCurveText() + "MeleeCaster\t1\t" + string.Join("\t", Enumerable.Repeat("0", 17)) + "\n";
            Assert.ThrowsExactly<FormatException>(() => MuleLevelCurve.Parse(withHybrid), "a hand-added hybrid table would be silently ignored, so it fails at load");
        }

        private static string MuleCurveText()
        {
            using var stream = typeof(MuleLevelCurve).Assembly.GetManifestResourceStream(MuleLevelCurve.EmbeddedResourceName);
            using var reader = new System.IO.StreamReader(stream);
            return reader.ReadToEnd();
        }

        [TestMethod]
        public void The_archetype_halves_are_complete_for_every_defined_archetype()
        {
            var expected = new Dictionary<MuleArchetype, (bool Spells, bool Melee, bool Missile)>
            {
                [MuleArchetype.Melee] = (false, true, false),
                [MuleArchetype.Missile] = (false, false, true),
                [MuleArchetype.Caster] = (true, false, false),
                [MuleArchetype.MeleeCaster] = (true, true, false),
                [MuleArchetype.MissileCaster] = (true, false, true),
            };

            CollectionAssert.AreEquivalent(expected.Keys.ToArray(), Enum.GetValues<MuleArchetype>(), "a new archetype needs a row here and a decision at every switch");

            foreach (var (archetype, e) in expected)
            {
                Assert.AreEqual(e.Spells, archetype.CastsSpells(), archetype.ToString());
                Assert.AreEqual(e.Melee, archetype.FightsMelee(), archetype.ToString());
                Assert.AreEqual(e.Missile, archetype.FightsMissile(), archetype.ToString());
                Assert.AreEqual(archetype == MuleArchetype.MeleeCaster || archetype == MuleArchetype.MissileCaster, archetype.IsHybrid());
            }
        }

        [TestMethod]
        public void A_MeleeCaster_sees_by_contact_for_its_swings_and_by_ray_for_everything_else()
        {
            var rayAsked = 0;
            Func<bool> ray = () => { rayAsked++; return false; };

            Assert.IsTrue(FightingMule.SeenByContactOrRay(MuleArchetype.MeleeCaster, () => 0.2, ray), "in contact range: seen without a ray, like a Melee mule");
            Assert.AreEqual(0, rayAsked);
            Assert.IsFalse(FightingMule.SeenByContactOrRay(MuleArchetype.MeleeCaster, () => 5.0, ray), "beyond contact the ray decides (its spells need a clear line)");
            Assert.AreEqual(1, rayAsked);

            var gapAsked = 0;
            Assert.IsFalse(FightingMule.SeenByContactOrRay(MuleArchetype.MissileCaster, () => { gapAsked++; return 0.2; }, ray), "a MissileCaster never bypasses the ray");
            Assert.AreEqual(0, gapAsked);
        }

        [TestMethod]
        public void A_MeleeCaster_neutralizes_the_donor_weapon_like_a_Melee_mule()
        {
            using var kit = new MuleWeaponKit();
            FightingMule.AttackCycleOf = (_, _) => 2.0;
            var owner = MuleWeaponKit.Owner();

            var meleeCaster = Build(owner, MuleArchetype.MeleeCaster, DonorWithBook((FireBolt, 2.30f)), weapon: MuleWeaponKit.WeaponWcid);
            Start(meleeCaster, owner, MuleArchetype.MeleeCaster, 40);

            var weapon = meleeCaster.GetEquippedMeleeWeapon(true);
            Assert.IsNotNull(weapon);
            Assert.AreEqual(1.0, weapon.GetProperty(PropertyFloat.DamageMod) ?? 1.0, "the donor's power (its DamageMod of 1.25) is taken off, as for a Melee mule");
            Assert.IsNull(weapon.GetProperty(PropertyDataId.ProcSpell), "and so are its procs");
            CollectionAssert.AreEqual(new uint[] { 2001 }, kit.TakenBackSpells, "its item spell is taken back");
        }

        // ---- the spellbook merge, the magic delay, the pinned Caster row, the conditional selector -----------------------------------

        private static readonly int FlameLow = (int)SpellId.FlameBolt3;
        private static readonly int FlameHigh = (int)SpellId.FlameBolt5;

        [TestMethod]
        public void The_spellbook_encoding_round_trips_and_the_union_is_the_chance_of_either_firing()
        {
            Assert.AreEqual(0.05, MuleSpellBook.ChanceOf(2.05f), 1e-6);
            Assert.AreEqual(0.015, MuleSpellBook.ChanceOf(1.5f), 1e-6);
            Assert.AreEqual(1.0, MuleSpellBook.ChanceOf(3.0f), 1e-9, "past certain is clamped, as the selector does");

            foreach (var chance in new[] { 0.004, 0.015, 0.02, 0.021, 0.05, 0.3, 0.77, 1.0 })
                Assert.AreEqual(chance, MuleSpellBook.ChanceOf(MuleSpellBook.RawOf(chance)), 1e-6, chance.ToString());

            // 1 - 0.7 x 0.8
            Assert.AreEqual(0.44, MuleSpellBook.ChanceOf(MuleSpellBook.Union(2.30f, 2.20f)), 1e-6);
            Assert.AreEqual(MuleSpellBook.Union(2.30f, 2.20f), MuleSpellBook.Union(2.20f, 2.30f), 1e-6f, "order does not matter");

            // the plain-percentage form: two 1 percent entries are 1.99 percent, not 1
            Assert.AreEqual(0.0199, MuleSpellBook.ChanceOf(MuleSpellBook.Union(1.0f, 1.0f)), 1e-6);
        }

        [TestMethod]
        public void Two_tiers_of_one_spell_family_merge_by_union_so_a_hybrid_casts_as_often_as_its_donor()
        {
            MuleFormCombat.IsOffensiveSpell = _ => true;

            Assert.AreEqual(ACE.Server.ThreadDungeons.DungeonSpellTier.TierOf(FlameLow) > 0, true, "fixture: a real ladder");
            Assert.AreNotEqual(FlameLow, FlameHigh);

            var donor = DonorWithBook((FlameLow, 2.30f), (FlameHigh, 2.20f));
            var donorChance = MuleFormCombat.CastChance(donor);
            Assert.AreEqual(0.44, donorChance, 1e-6, "the donor rolls both: 1 - 0.7 x 0.8");

            foreach (var archetype in new[] { MuleArchetype.MeleeCaster, MuleArchetype.MissileCaster })
            {
                var owner = FightingMuleTestKit.BarePlayer(Account);
                var mule = Build(owner, archetype, donor, archetype == MuleArchetype.MissileCaster ? 306u : (uint?)null, archetype == MuleArchetype.MissileCaster ? 300u : (uint?)null);

                if (archetype == MuleArchetype.MissileCaster)
                {
                    GiveBow(mule, 1.0);
                    GiveArrows(mule, 30);
                }

                Start(mule, owner, archetype, 40);

                var book = mule.Biota.PropertiesSpellBook;
                Assert.AreEqual(1, book.Count, $"{archetype}: both tiers collapse to the level's one spell");

                var rolled = MuleSpellBook.ChanceOf(book.Values.Single());
                Assert.AreEqual(donorChance, rolled, 1e-5, $"{archetype}: the merged entry casts exactly as often as the donor's two did, and CastChance agrees");
                Assert.IsTrue(rolled > 0.30 + 0.05, $"{archetype}: not the larger of the two (the dungeon rule's 30 percent)");

                const int n = 20000;
                var counts = Picks(mule, n, seed: 424);
                Assert.AreEqual(donorChance, counts.GetValueOrDefault(CombatType.Magic) / (double)n, 0.015, $"{archetype}: and it really rolls that often");
            }

            Assert.AreEqual(2, donor.PropertiesSpellBook.Count, "the donor's own book is never written");
        }

        [TestMethod]
        public void The_shared_dungeon_retier_still_keeps_the_maximum_and_a_pure_Caster_keeps_its_own_rule()
        {
            var book = new Dictionary<int, float> { [FlameLow] = 2.30f, [FlameHigh] = 2.20f };
            ACE.Server.ThreadDungeons.DungeonSpellTier.SetTier(book, 6);
            Assert.AreEqual(1, book.Count);
            Assert.AreEqual(2.30f, book.Values.Single(), "SetTier is unchanged: the dungeons keep the larger of two colliding entries");

            var raised = new Dictionary<int, float> { [FlameLow] = 2.30f, [FlameHigh] = 2.20f };
            ACE.Server.ThreadDungeons.DungeonSpellTier.Raise(raised, 6);
            Assert.AreEqual(2.30f, raised.Values.Single(), "Raise too");

            // a pure Caster's book numbers are weights its brain ignores, so it still goes through the maximum
            MuleFormCombat.IsOffensiveSpell = _ => true;
            var owner = FightingMuleTestKit.BarePlayer(Account);
            var donor = DonorWithBook((FlameLow, 2.30f), (FlameHigh, 2.20f));
            var shaped = FightingMuleWeenie.Shape(MuleWeaponKit.BaseWeenie(), donor, MuleArchetype.Caster, null, null, new[] { FlameLow, FlameHigh });
            var mule = new FightingMule(shaped, new ObjectGuid(nextGuid++)) { P_PetOwner = owner };
            Start(mule, owner, MuleArchetype.Caster, 40);

            Assert.AreEqual(1, mule.Biota.PropertiesSpellBook.Count);
            Assert.AreEqual(1.0f, mule.Biota.PropertiesSpellBook.Values.Single(), "the flat 1.0 weight, as before");
        }

        [TestMethod]
        public void A_hybrid_takes_the_donors_magic_delay_when_it_authors_one()
        {
            var donor = DonorWithBook((FireBolt, 2.30f));
            donor.PropertiesFloat = new Dictionary<PropertyFloat, double> { [PropertyFloat.AiUseMagicDelay] = 7.5 };

            foreach (var archetype in new[] { MuleArchetype.MeleeCaster, MuleArchetype.MissileCaster })
            {
                var shaped = FightingMuleWeenie.Shape(MuleWeaponKit.BaseWeenie(), donor, archetype, null, null, new[] { FireBolt });
                Assert.AreEqual(7.5, shaped.PropertiesFloat[PropertyFloat.AiUseMagicDelay], archetype.ToString());
            }

            var owner = FightingMuleTestKit.BarePlayer(Account);
            var mule = Build(owner, MuleArchetype.MeleeCaster, donor);
            Start(mule, owner, MuleArchetype.MeleeCaster, 40);
            Assert.AreEqual(7.5, mule.GetProperty(PropertyFloat.AiUseMagicDelay), "and the live mule carries it");

            // a donor that authors none leaves the base weenie's own (nothing written), and a pure Caster never copies one
            var plain = DonorWithBook((FireBolt, 2.30f));
            var baseDelay = MuleWeaponKit.BaseWeenie().PropertiesFloat != null && MuleWeaponKit.BaseWeenie().PropertiesFloat.TryGetValue(PropertyFloat.AiUseMagicDelay, out var own) ? own : (double?)null;
            var unset = FightingMuleWeenie.Shape(MuleWeaponKit.BaseWeenie(), plain, MuleArchetype.MeleeCaster, null, null, new[] { FireBolt });
            Assert.AreEqual(baseDelay, unset.PropertiesFloat.TryGetValue(PropertyFloat.AiUseMagicDelay, out var v) ? v : (double?)null);

            var caster = FightingMuleWeenie.Shape(MuleWeaponKit.BaseWeenie(), donor, MuleArchetype.Caster, null, null, new[] { FireBolt });
            Assert.AreEqual(baseDelay, caster.PropertiesFloat.TryGetValue(PropertyFloat.AiUseMagicDelay, out var w) ? w : (double?)null, "a pure Caster's brain has its own cadence");
        }

        [TestMethod]
        public void A_MissileCasters_missile_skill_is_the_Missile_rows_parity_attack_not_the_Casters_melee_margin()
        {
            // Owner ruling 2026-12-19, "use the physical row for their attacks": a MissileCaster shoots on the Missile row, whose Attack is
            // the accuracy-parity value (MissileDefenseRef + the melee margin). Until then it took the Caster row's melee margin over the
            // reference missile defence (MissileCasterAttack, 468 at level 100, removed). At level 100: Missile 440, Caster 425.
            var caster = MuleLevelCurve.Row(MuleArchetype.Caster, 100);
            var missile = MuleLevelCurve.Row(MuleArchetype.Missile, 100);
            Assert.AreEqual(425, caster.Attack);
            Assert.AreEqual(440, missile.Attack, "the Missile table carries its own parity attack");
            Assert.AreEqual(MuleLevelCurve.UnshapedRow(MuleArchetype.Missile, 100), MuleLevelCurve.PhysicalRow(MuleArchetype.MissileCaster, 100));
            Assert.AreEqual(416, MuleLevelCurve.MeleeDefenseRef(100));
            Assert.AreEqual(459, MuleLevelCurve.MissileDefenseRef(100));
            Assert.AreEqual(459 + (397 - 416), missile.Attack, "parity: MissileDefenseRef + (Melee.Attack - MeleeDefenseRef)");

            var owner = FightingMuleTestKit.BarePlayer(Account);
            var mule = Build(owner, MuleArchetype.MissileCaster, DonorWithBook((FireBolt, 2.30f)), 306, 300);
            GiveBow(mule, 1.0);
            GiveArrows(mule, 30);
            Start(mule, owner, MuleArchetype.MissileCaster, 100);

            Assert.AreEqual(440u, mule.GetCreatureSkill(Skill.MissileWeapons).Base, "effective: the Missile row's 440, not the Caster row's 425 or the old margin's 468");
        }

        [TestMethod]
        public void A_stamped_MissileCaster_shoots_the_unshaped_Missile_damage_and_a_pure_Missile_the_shaped_one()
        {
            // level 150: the Missile row holds 133 without the balance shape and 640 with it (MuleBalance.MissileDamageShape)
            foreach (var (archetype, expected) in new[] { (MuleArchetype.MissileCaster, 133), (MuleArchetype.Missile, 640) })
            {
                var owner = FightingMuleTestKit.BarePlayer(Account);
                var mule = Build(owner, archetype, DonorWithBook((FireBolt, 2.30f)), 306, 300);
                GiveBow(mule, 1.0);
                GiveArrows(mule, 30);
                Start(mule, owner, archetype, 150);

                Assert.AreEqual(expected, mule.GetMissileAmmo().GetProperty(PropertyInt.Damage), archetype.ToString());
            }
        }

        [TestMethod]
        public void A_hybrid_never_holds_a_brain_target_and_a_pure_Caster_does()
        {
            var owner = FightingMuleTestKit.BarePlayer(Account);
            var donor = DonorWithBook((FireBolt, 2.30f));
            var enemy = new Creature(new Weenie { WeenieClassId = nextWcid++, WeenieType = WeenieType.Creature }, new ObjectGuid(nextGuid++));

            var hybrid = Build(owner, MuleArchetype.MeleeCaster, donor);
            Start(hybrid, owner, MuleArchetype.MeleeCaster, 40);
            hybrid.SetLastCasterEnemyForTest(enemy);
            Assert.IsFalse(hybrid.CasterHoldsTarget(enemy, true), "only the brain records a last caster enemy and only it holds");

            var shaped = FightingMuleWeenie.Shape(MuleWeaponKit.BaseWeenie(), donor, MuleArchetype.Caster, null, null, new[] { FireBolt });
            var caster = new FightingMule(shaped, new ObjectGuid(nextGuid++)) { P_PetOwner = owner };
            Start(caster, owner, MuleArchetype.Caster, 40);
            caster.SetLastCasterEnemyForTest(enemy);
            Assert.IsTrue(caster.CasterHoldsTarget(enemy, true), "control: the pure Caster holds its enemy");
        }

        private static readonly ACE.Server.Entity.Landblock SharedLandblock = MakeLandblock();

        private static ACE.Server.Entity.Landblock MakeLandblock()
        {
            var landblock = (ACE.Server.Entity.Landblock)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(ACE.Server.Entity.Landblock));
            landblock.CurrentLandblockGroup = (ACE.Server.Entity.LandblockGroup)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(ACE.Server.Entity.LandblockGroup));
            return landblock;
        }

        private static Creature LiveTarget()
        {
            var target = new Creature(new Weenie
            {
                WeenieClassId = nextWcid++,
                WeenieType = WeenieType.Creature,
                PropertiesAttribute2nd = new Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd> { [PropertyAttribute2nd.MaxHealth] = new PropertiesAttribute2nd { InitLevel = 100 } },
            }, new ObjectGuid(nextGuid++));

            target.CurrentLandblock = SharedLandblock;
            target.Health.Current = 100;
            return target;
        }

        [TestMethod]
        public void A_hybrid_casts_at_its_donors_rate_on_the_conditional_spell_selector_path_too()
        {
            var shapeAsks = 0;
            Creature.SpellShapeOf = _ => { shapeAsks++; return default; };

            PropertyManager.ModifyBool(ConditionalSelectionKey, true);

            var owner = FightingMuleTestKit.BarePlayer(Account);
            var target = LiveTarget();
            Assert.IsTrue(target.IsAlive, "fixture: a live target");

            var mule = Build(owner, MuleArchetype.MeleeCaster, DonorWithBook((FireBolt, 2.30f)));
            Start(mule, owner, MuleArchetype.MeleeCaster, 40);
            mule.CurrentLandblock = SharedLandblock;
            mule.AttackTarget = target;
            Assert.AreSame(target, mule.AttackTarget, "fixture: the target stuck");

            const int n = 20000;
            var counts = Picks(mule, n, seed: 99);

            Assert.IsTrue(shapeAsks > 0, "the CONDITIONAL selector ran (it asked for the spell's shape), not the unconditional pass");
            Assert.AreEqual(0.30, counts.GetValueOrDefault(CombatType.Magic) / (double)n, 0.015, "a neutral target leaves the donor's 30 percent unchanged");
            Assert.AreEqual(n, counts.GetValueOrDefault(CombatType.Magic) + counts.GetValueOrDefault(CombatType.Melee));

            // control: the same mule with the tunable off takes the flat pass and never asks
            shapeAsks = 0;
            PropertyManager.ModifyBool(ConditionalSelectionKey, false);
            var off = Picks(mule, n, seed: 99);
            Assert.AreEqual(0, shapeAsks, "control: with the key off the selector is not used");
            Assert.AreEqual(0.30, off.GetValueOrDefault(CombatType.Magic) / (double)n, 0.015);

            // and a two-spell book on the conditional path
            PropertyManager.ModifyBool(ConditionalSelectionKey, true);
            var two = Build(owner, MuleArchetype.MeleeCaster, DonorWithBook((FireBolt, 2.20f), (Streak, 2.50f)));
            Start(two, owner, MuleArchetype.MeleeCaster, 40);
            two.CurrentLandblock = SharedLandblock;
            two.AttackTarget = target;
            var both = Picks(two, n, seed: 5);
            Assert.AreEqual(0.60, both.GetValueOrDefault(CombatType.Magic) / (double)n, 0.015, "1 - 0.8 x 0.5 on the selector path as well");
        }
    }
}
