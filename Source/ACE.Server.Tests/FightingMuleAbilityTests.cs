using System;
using System.Collections.Generic;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Managers;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Fighting Mules task 6: what each archetype brings into the fight. The launcher and ammo rows and the ammo that never runs out
    /// (Missile), the brain that starts its own fights and the spell tier that steps with the level band (Caster), and the form with
    /// no attacks that keeps its own look (null).
    /// </summary>
    [TestClass]
    public class FightingMuleAbilityTests
    {
        private const uint Account = 9701;
        private const uint Donor = 35135;

        private static uint nextGuid = 0x7E500000;
        private static uint nextWcid = 880000;

        private Func<uint, Weenie> oldWeenieOf;
        private Func<int, bool> oldOffensive;

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            FightingMuleTestKit.EnsureReady();
            DefaultPropertyManager.LoadDefaultProperties();
        }

        [TestInitialize]
        public void Setup()
        {
            oldWeenieOf = MuleFormCombat.WeenieOf;
            oldOffensive = MuleFormCombat.IsOffensiveSpell;
        }

        [TestCleanup]
        public void Cleanup()
        {
            MuleFormCombat.WeenieOf = oldWeenieOf;
            MuleFormCombat.IsOffensiveSpell = oldOffensive;
            FightingMule.ResetSeams();
        }

        // ---- fixtures -------------------------------------------------------------------------------------------------------------

        /// <summary>A mule built as production builds one (Shape, then the constructor), carrying <paramref name="spells"/> when it is a caster.</summary>
        private static FightingMule Build(Player owner, MuleArchetype? archetype, IReadOnlyCollection<int> spells = null)
        {
            var shaped = FightingMuleWeenie.Shape(FightingMuleTestKit.MuleBase(), null, archetype, null, null, spells ?? Array.Empty<int>());

            var mule = new FightingMule(shaped, new ObjectGuid(nextGuid++));
            mule.P_PetOwner = owner;
            return mule;
        }

        /// <summary>Sets the archetype and stamps the level the way a spawn does (a failed placement is enough: nothing here needs a world).</summary>
        private static void Init(FightingMule mule, Player owner, MuleArchetype? archetype, int level)
        {
            FightingMule.EnterWorldSeam = _ => false;
            mule.InitAsCombatMule(owner, archetype, Donor, level);
        }

        /// <summary>The shaped weenie without its Wield rows, so the constructor builds no launcher (the test wields its own).</summary>
        private static Weenie NoRows(Weenie shaped)
        {
            shaped.PropertiesCreateList = new List<PropertiesCreateList>();
            return shaped;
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

        private static Ammunition GiveArrows(Creature owner, int stack, int damage)
        {
            var arrows = new Ammunition(new Weenie
            {
                WeenieClassId = nextWcid++,
                WeenieType = WeenieType.Ammunition,
                PropertiesInt = new Dictionary<PropertyInt, int>
                {
                    { PropertyInt.CurrentWieldedLocation, (int)EquipMask.MissileAmmo },
                    { PropertyInt.Damage, damage },
                    { PropertyInt.StackSize, stack },
                    { PropertyInt.MaxStackSize, 1000 },
                    { PropertyInt.AmmoType, (int)AmmoType.Arrow },
                },
                PropertiesFloat = new Dictionary<PropertyFloat, double> { { PropertyFloat.DamageVariance, 0.4 } },
            }, new ObjectGuid(nextGuid++));

            Wield(owner, arrows);
            return arrows;
        }

        private static Weenie DonorWeenie(params (uint Wcid, DestinationType Destination)[] rows) => new Weenie
        {
            WeenieClassId = Donor,
            WeenieType = WeenieType.Creature,
            PropertiesDID = new Dictionary<PropertyDataId, uint> { [PropertyDataId.Setup] = 0x02000999 },
            PropertiesBodyPart = new Dictionary<CombatBodyPart, PropertiesBodyPart> { [CombatBodyPart.Head] = FightingMuleTestKit.Part(80, 200) },
            PropertiesCreateList = rows.Select(r => new PropertiesCreateList { WeenieClassId = r.Wcid, DestinationType = r.Destination }).ToList(),
        };

        private static Func<uint, Weenie> World(Weenie donor) => wcid =>
            wcid == FightingMule.CombatMuleWcid ? FightingMuleTestKit.MuleBase() : wcid == Donor ? donor : null;

        // ---- missile ----------------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void Missile_mule_has_launcher_row_and_ammo_never_decrements()
        {
            // the weenie a missile mule is built from carries exactly the launcher and the ammo, as Wield rows
            var shaped = FightingMuleWeenie.Shape(FightingMuleTestKit.MuleBase(), null, MuleArchetype.Missile, 306, 300, Array.Empty<int>());

            CollectionAssert.AreEqual(new uint[] { 306, 300 }, shaped.PropertiesCreateList.Select(r => r.WeenieClassId).ToArray());
            Assert.IsTrue(shaped.PropertiesCreateList.All(r => r.DestinationType == DestinationType.Wield));

            // creature ammo is infinite (Creature_Missile.UpdateAmmoAfterLaunch): a launch leaves the stack as it was
            var owner = FightingMuleTestKit.BarePlayer(Account);
            var mule = Build(owner, MuleArchetype.Missile);
            GiveBow(mule, 1.0);
            var arrows = GiveArrows(mule, stack: 40, damage: 30);

            Assert.AreSame(arrows, mule.GetEquippedAmmo(), "the control: the arrows are the mule's equipped ammunition");

            mule.UpdateAmmoAfterLaunch(arrows);
            mule.UpdateAmmoAfterLaunch(arrows);

            Assert.AreEqual(40, arrows.StackSize, "two launches, the stack is unchanged");
            Assert.IsFalse(arrows.IsDestroyed);
            Assert.AreSame(arrows, mule.GetEquippedAmmo(), "still equipped");
        }

        [TestMethod]
        public void Plan_gives_a_missile_form_the_fixed_launcher_and_ammo_of_its_donors_launcher_type()
        {
            var donor = DonorWeenie((7001, DestinationType.Wield));

            MuleFormCombat.WeenieOf = wcid => wcid == 7001
                ? new Weenie { WeenieClassId = 7001, WeenieType = WeenieType.MissileLauncher, PropertiesInt = new Dictionary<PropertyInt, int> { [PropertyInt.DefaultCombatStyle] = (int)CombatStyle.Crossbow } }
                : wcid == 312 || wcid == 305 ? new Weenie { WeenieClassId = wcid } : null;

            // the production loadout (no delegate): the plan reads MuleFormCombat.LoadoutFor
            var plan = FightingMule.Plan(Account, new MuleFormLook(Donor, "x"), true, World(donor), _ => 1.0f, _ => MuleArchetype.Missile, (a, f) => 1);

            Assert.AreEqual(MuleArchetype.Missile, plan.Archetype);
            CollectionAssert.AreEqual(new uint[] { 312, 305 }, plan.Shaped.PropertiesCreateList.Select(r => r.WeenieClassId).ToArray(),
                "a crossbow donor gets the Light Crossbow and Quarrels");
            Assert.IsTrue(plan.Shaped.PropertiesCreateList.All(r => r.DestinationType == DestinationType.Wield));
            Assert.AreEqual(0, donor.PropertiesCreateList.Count(r => r.WeenieClassId == 312), "the donor's own rows are never written");
        }

        [TestMethod]
        public void A_missile_mules_shot_lands_on_the_curve_damage_through_the_launcher_mod()
        {
            var owner = FightingMuleTestKit.BarePlayer(Account);
            var mule = Build(owner, MuleArchetype.Missile);
            var bow = GiveBow(mule, damageMod: 2.0);
            var arrows = GiveArrows(mule, stack: 40, damage: 30);

            Init(mule, owner, MuleArchetype.Missile, 50);

            var row = MuleLevelCurve.Row(MuleArchetype.Missile, 50);

            Assert.AreEqual((int)Math.Round(row.DamageVal / 2.0), arrows.GetProperty(PropertyInt.Damage), "damage x the launcher's DamageMod is the curve's DamageVal");
            Assert.AreEqual(row.DamageVariance, (float)arrows.GetProperty(PropertyFloat.DamageVariance).Value, 0.0001f);
            Assert.AreEqual(2.0, bow.GetProperty(PropertyFloat.DamageMod), "the launcher is not touched");

            // re-stamped at another level: the new level's damage, not the old one compounded
            mule.ApplyLevel(100);
            Assert.AreEqual((int)Math.Round(MuleLevelCurve.Row(MuleArchetype.Missile, 100).DamageVal / 2.0), arrows.GetProperty(PropertyInt.Damage));
        }

        [TestMethod]
        public void A_missile_mule_is_StubbornMissile_so_three_environment_hits_never_cost_it_its_launcher()
        {
            // the weenie a missile mule is built from carries the property (and no other archetype's does)
            foreach (var archetype in new MuleArchetype?[] { MuleArchetype.Melee, MuleArchetype.Caster, null })
            {
                var other = FightingMuleWeenie.Shape(FightingMuleTestKit.MuleBase(), null, archetype, null, null, Array.Empty<int>());
                Assert.IsFalse(other.PropertiesInt.ContainsKey(PropertyInt.AiAllowedCombatStyle), $"{archetype}: control");
            }

            var shaped = FightingMuleWeenie.Shape(FightingMuleTestKit.MuleBase(), null, MuleArchetype.Missile, 306, 300, Array.Empty<int>());
            Assert.AreEqual((int)CombatStyle.StubbornMissile, shaped.PropertiesInt[PropertyInt.AiAllowedCombatStyle]);

            // and the stock monster fallback (Monster_Missile.MonsterProjectile_OnCollideEnvironment) honours it: the third hit does not
            // arm the switch, and the launcher and ammo stay equipped
            var owner = FightingMuleTestKit.BarePlayer(Account);
            var mule = new FightingMule(NoRows(shaped), new ObjectGuid(nextGuid++)) { P_PetOwner = owner };
            var bow = GiveBow(mule, 1.0);
            var arrows = GiveArrows(mule, 40, 30);

            Assert.AreEqual(CombatStyle.StubbornMissile, mule.AiAllowedCombatStyle);

            mule.MonsterProjectile_OnCollideEnvironment_Counter = 2;
            mule.MonsterProjectile_OnCollideEnvironment();

            Assert.AreEqual(3, mule.MonsterProjectile_OnCollideEnvironment_Counter);
            Assert.IsFalse(mule.SwitchWeaponsPending, "no switch to melee was armed");
            Assert.AreSame(bow, mule.GetEquippedMissileLauncher());
            Assert.AreSame(arrows, mule.GetEquippedAmmo());
            Assert.IsFalse(bow.IsDestroyed);
            Assert.IsFalse(arrows.IsDestroyed);
        }

        [TestMethod]
        public void A_mule_built_from_Shape_output_wields_the_launcher_and_equips_the_ammo()
        {
            // the world cache holds real-shaped launcher and ammo weenies for the two wcids (seeded by reflection, restored in finally),
            // so the Creature constructor's own GenerateWieldList and EquipInventoryItems run on the Shape rows
            var bow = new Weenie
            {
                WeenieClassId = 306,
                ClassName = "t6bow",
                WeenieType = WeenieType.MissileLauncher,
                PropertiesInt = new Dictionary<PropertyInt, int>
                {
                    [PropertyInt.ValidLocations] = (int)EquipMask.MissileWeapon,
                    [PropertyInt.DefaultCombatStyle] = (int)CombatStyle.Bow,
                    [PropertyInt.AmmoType] = (int)AmmoType.Arrow,
                },
                PropertiesString = new Dictionary<PropertyString, string> { [PropertyString.Name] = "Longbow" },
            };

            var arrow = new Weenie
            {
                WeenieClassId = 300,
                ClassName = "t6arrow",
                WeenieType = WeenieType.Ammunition,
                PropertiesInt = new Dictionary<PropertyInt, int>
                {
                    [PropertyInt.ValidLocations] = (int)EquipMask.MissileAmmo,
                    [PropertyInt.Damage] = 9,
                    [PropertyInt.MaxStackSize] = 1000,
                    [PropertyInt.AmmoType] = (int)AmmoType.Arrow,
                },
                PropertiesString = new Dictionary<PropertyString, string> { [PropertyString.Name] = "Arrow" },
            };

            var cache = (System.Collections.Concurrent.ConcurrentDictionary<uint, Weenie>)typeof(ACE.Database.WorldDatabaseWithEntityCache)
                .GetField("weenieCache", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                .GetValue(ACE.Database.DatabaseManager.World);

            cache.TryGetValue(306, out var oldBow);
            cache.TryGetValue(300, out var oldArrow);

            try
            {
                PerennialDyeHarness.EnsureGuidManagerConstructible();
                cache[306] = bow;
                cache[300] = arrow;

                // the content weenie (1003160) authors ItemsCapacity 10 and ContainersCapacity -1, or create-list items are destroyed instead of held
                var baseWeenie = FightingMuleTestKit.MuleBase();
                baseWeenie.PropertiesInt[PropertyInt.ItemsCapacity] = 10;
                baseWeenie.PropertiesInt[PropertyInt.ContainersCapacity] = -1;

                var shaped = FightingMuleWeenie.Shape(baseWeenie, null, MuleArchetype.Missile, 306, 300, Array.Empty<int>());
                var mule = new FightingMule(shaped, new ObjectGuid(nextGuid++));

                var launcher = mule.GetEquippedMissileLauncher();
                var ammo = mule.GetEquippedAmmo();

                Assert.IsNotNull(launcher, "the launcher is wielded");
                Assert.AreEqual(306u, launcher.WeenieClassId);
                Assert.IsNotNull(ammo, "the ammo is equipped");
                Assert.AreEqual(300u, ammo.WeenieClassId);
                Assert.IsTrue(mule.IsRanged, "a wielded launcher makes the mule a ranged attacker");
                Assert.AreSame(ammo, mule.GetMissileAmmo());
            }
            finally
            {
                if (oldBow != null) cache[306] = oldBow; else cache.TryRemove(306, out _);
                if (oldArrow != null) cache[300] = oldArrow; else cache.TryRemove(300, out _);
            }
        }

        [TestMethod]
        public void A_melee_mule_never_rewrites_ammunition()
        {
            var owner = FightingMuleTestKit.BarePlayer(Account);
            var mule = Build(owner, MuleArchetype.Melee);
            GiveBow(mule, damageMod: 1.0);
            var arrows = GiveArrows(mule, stack: 40, damage: 30);

            Init(mule, owner, MuleArchetype.Melee, 50);

            Assert.AreEqual(30, arrows.GetProperty(PropertyInt.Damage), "the control: only a missile mule normalizes ammunition");
        }

        // ---- caster -----------------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void Caster_mule_initiates_combat()
        {
            var owner = FightingMuleTestKit.BarePlayer(Account);
            var mule = Build(owner, MuleArchetype.Caster, new[] { (int)SpellId.FlameBolt1 });

            Assert.IsFalse(mule.IsCasterPet, "before it is summoned it is nothing yet");

            // a failed placement is enough: the brain is set before the mule enters the world
            FightingMule.EnterWorldSeam = _ => false;
            mule.InitAsCombatMule(owner, MuleArchetype.Caster, Donor, 10);

            Assert.IsTrue(mule.IsCasterPet, "it runs the caster brain");
            Assert.IsFalse(mule.NeverInitiatesByDesign, "and starts its own fights");
            Assert.IsFalse(mule.NeverInitiates);

            // the control: every other caster pet is never-initiates by design
            var ordinary = new CombatPet(new Weenie
            {
                WeenieClassId = nextWcid++,
                WeenieType = WeenieType.CombatPet,
                PropertiesBool = new Dictionary<PropertyBool, bool> { [PropertyBool.SummonCasterBrain] = true },
            }, new ObjectGuid(nextGuid++));

            Assert.IsTrue(ordinary.IsCasterPet);
            Assert.IsTrue(ordinary.NeverInitiatesByDesign, "the control: an ordinary caster summon never initiates");
        }

        [TestMethod]
        public void Melee_and_missile_mules_do_not_run_the_caster_brain()
        {
            var owner = FightingMuleTestKit.BarePlayer(Account);
            FightingMule.EnterWorldSeam = _ => false;

            foreach (var archetype in new MuleArchetype?[] { MuleArchetype.Melee, MuleArchetype.Missile, null })
            {
                var mule = Build(owner, archetype);
                mule.InitAsCombatMule(owner, archetype, Donor, 10);

                Assert.IsFalse(mule.IsCasterPet, $"{archetype}");
            }
        }

        [TestMethod]
        public void Spell_tier_steps_at_band_edges()
        {
            // the curve's own band edges: the highest tier in the book changes at level 11, 21, 51, 86, 101, 126 and 226
            var edges = new (int Level, int Tier)[]
            {
                (1, 1), (10, 1), (11, 2), (20, 2), (21, 3), (50, 3), (51, 4), (85, 4), (86, 5), (100, 5), (101, 6), (125, 6), (126, 7), (225, 7), (226, 8), (275, 8),
            };

            foreach (var (level, tier) in edges)
            {
                var owner = FightingMuleTestKit.BarePlayer(Account);
                var mule = Build(owner, MuleArchetype.Caster, new[] { (int)SpellId.FlameBolt1 });

                Init(mule, owner, MuleArchetype.Caster, level);

                Assert.AreEqual(tier, MuleLevelCurve.Row(MuleArchetype.Caster, level).SpellTier, $"level {level}: the curve row");
                Assert.AreEqual(tier, ACE.Server.ThreadDungeons.DungeonSpellTier.TierOf(mule.Biota.PropertiesSpellBook.Keys.Single()), $"level {level}: the mule's book");
            }
        }

        [TestMethod]
        public void Spell_tier_follows_a_level_change_down_as_well_as_up_and_leaves_the_cached_weenie_alone()
        {
            var owner = FightingMuleTestKit.BarePlayer(Account);
            var shaped = FightingMuleWeenie.Shape(FightingMuleTestKit.MuleBase(), null, MuleArchetype.Caster, null, null, new[] { (int)SpellId.FlameBolt3, (int)SpellId.CantripHermeticLink1 });
            var authored = shaped.PropertiesSpellBook.Keys.ToArray();
            var mule = new FightingMule(shaped, new ObjectGuid(nextGuid++)) { P_PetOwner = owner };
            Init(mule, owner, MuleArchetype.Caster, 1);

            mule.ApplyLevel(130);
            CollectionAssert.AreEqual(new[] { (int)SpellId.FlameBolt7, (int)SpellId.CantripHermeticLink1 }, mule.Biota.PropertiesSpellBook.Keys.ToArray(), "raised to tier 7, the cantrip left alone");

            mule.ApplyLevel(5);
            CollectionAssert.AreEqual(new[] { (int)SpellId.FlameBolt1, (int)SpellId.CantripHermeticLink1 }, mule.Biota.PropertiesSpellBook.Keys.ToArray(), "and lowered again");

            CollectionAssert.AreEqual(authored, shaped.PropertiesSpellBook.Keys.ToArray(), "the shaped weenie's own book is never written");
        }

        [TestMethod]
        public void A_donor_spell_with_no_tier_ladder_never_reaches_the_mules_book_at_the_curves_tier()
        {
            // I1 (final review): a damaging spell the level curve cannot tier must not ride along, or a level-1 mule casts it at full strength.
            // Real SpellLevelProgression: FlameBolt3 sits on an 8-long ladder, the Hermetic Link cantrip is on a 4-long one (TierOf 0).
            var unladdered = (int)SpellId.CantripHermeticLink1;
            Assert.AreEqual(0, ACE.Server.ThreadDungeons.DungeonSpellTier.TierOf(unladdered), "the fixture spell has no tier ladder");
            Assert.AreEqual(3, ACE.Server.ThreadDungeons.DungeonSpellTier.TierOf((int)SpellId.FlameBolt3));

            var donor = DonorWeenie();
            donor.PropertiesSpellBook = new Dictionary<int, float> { [unladdered] = 1.0f, [(int)SpellId.FlameBolt3] = 1.0f };

            MuleFormCombat.IsOffensiveSpell = _ => true;

            var plan = FightingMule.Plan(Account, new MuleFormLook(Donor, "x"), true, World(donor), _ => 1.0f,
                d => d == null ? MuleArchetype.Melee : MuleFormCombat.Classify(d, _ => null, _ => null, _ => Array.Empty<uint>()), (a, f) => 130);

            Assert.AreEqual(MuleArchetype.Caster, plan.Archetype);
            CollectionAssert.AreEqual(new[] { (int)SpellId.FlameBolt3 }, plan.Shaped.PropertiesSpellBook.Keys.ToArray(), "only the laddered spell is carried");

            var owner = FightingMuleTestKit.BarePlayer(Account);
            var mule = new FightingMule(plan.Shaped, new ObjectGuid(nextGuid++)) { P_PetOwner = owner };
            Init(mule, owner, plan.Archetype, plan.Level);

            Assert.AreEqual(7, MuleLevelCurve.Row(MuleArchetype.Caster, 130).SpellTier, "the curve's tier at level 130");
            CollectionAssert.AreEqual(new[] { (int)SpellId.FlameBolt7 }, mule.Biota.PropertiesSpellBook.Keys.ToArray(), "stamped at the curve's tier, nothing else in the book");
        }

        [TestMethod]
        public void A_non_caster_mules_spellbook_is_never_tiered()
        {
            var owner = FightingMuleTestKit.BarePlayer(Account);
            var mule = Build(owner, MuleArchetype.Melee);

            Init(mule, owner, MuleArchetype.Melee, 200);

            Assert.IsTrue(mule.Biota.PropertiesSpellBook == null || mule.Biota.PropertiesSpellBook.Count == 0);
        }

        // ---- the form that cannot fight ----------------------------------------------------------------------------------------------

        [TestMethod]
        public void Form_without_attacks_spawns_with_CanFight_false_and_same_look()
        {
            var donor = DonorWeenie();

            var plan = FightingMule.Plan(Account, new MuleFormLook(Donor, "x"), true, World(donor), _ => 1.0f, _ => null, (a, f) => 12);

            Assert.IsNull(plan.Archetype, "no attack motions, no archetype");
            Assert.AreEqual(Donor, plan.FormWcid, "it keeps the form's own progress key");
            Assert.AreEqual(donor.PropertiesDID[PropertyDataId.Setup], plan.Shaped.PropertiesDID[PropertyDataId.Setup],
                "the SAME look: the donor's Setup, never a swapped body");
            Assert.AreEqual(0, plan.Shaped.PropertiesCreateList.Count, "no launcher, no loot");
            Assert.AreEqual(0, plan.Shaped.PropertiesSpellBook.Count, "no spells");
            Assert.AreEqual(80, plan.Shaped.PropertiesBodyPart[CombatBodyPart.Head].DVal, "the donor's own body parts ride along");

            var owner = FightingMuleTestKit.BarePlayer(Account);
            var mule = new FightingMule(plan.Shaped, new ObjectGuid(nextGuid++)) { P_PetOwner = owner };
            FightingMule.EnterWorldSeam = _ => false;
            mule.InitAsCombatMule(owner, plan.Archetype, plan.FormWcid, plan.Level);

            Assert.IsFalse(mule.CanFight);
            Assert.IsFalse(mule.IsCasterPet);
            Assert.AreEqual(0x02000999u, mule.GetProperty(PropertyDataId.Setup).Value, "the mule object wears the donor's Setup");
        }

        [TestMethod]
        public void A_form_that_cannot_fight_stands_in_peace_and_every_fighter_takes_its_stance()
        {
            Assert.AreEqual(CombatMode.NonCombat, FightingMule.StanceFor(null));
            Assert.AreEqual(CombatMode.Melee, FightingMule.StanceFor(MuleArchetype.Melee));
            Assert.AreEqual(CombatMode.Missile, FightingMule.StanceFor(MuleArchetype.Missile));
            Assert.AreEqual(CombatMode.Magic, FightingMule.StanceFor(MuleArchetype.Caster));
        }

        [TestMethod]
        public void A_form_that_cannot_fight_never_looks_for_a_target()
        {
            var owner = FightingMuleTestKit.BarePlayer(Account);
            var mule = Build(owner, null);

            mule.HandleFindTarget();

            Assert.IsNull(mule.AttackTarget);
            Assert.IsFalse(mule.CanFight);
        }
    }
}
