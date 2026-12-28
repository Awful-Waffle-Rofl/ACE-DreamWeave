using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using ACE.DatLoader;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Factories.Tables;
using ACE.Server.Managers;
using ACE.Server.ThreadDungeons;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// A casting fighting mule's mana pool (Discord bug 1585695405721518140, "caster mules run out of mana"): the unenchanted maximum
    /// holds FightingMule.ManaPoolCasts casts of the costliest spell it was just stamped with, and it never learns a spell that spends its
    /// caster's mana. The spell costs, spell rows and damage facts come from seams, so CI runs all of it but the one test of the live cost.
    /// </summary>
    [TestClass]
    public class FightingMuleManaPoolTests
    {
        private const uint Account = 9747;
        private const uint Form = 35135;

        /// <summary>The weenie's own mana starting value (FightingMuleTestKit.MuleBase).</summary>
        private const uint BaseStarting = 100;

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            FightingMuleTestKit.EnsureReady();
            DefaultPropertyManager.LoadDefaultProperties();
        }

        [TestInitialize]
        public void Setup()
        {
            MuleCasterBook.DamageFactsOf = Facts;
            // a spell costs 10 mana a tier: the pool follows the tier the restamp moved the book to
            FightingMule.ManaCostOfSpell = id => (uint)(10 * DungeonSpellTier.TierOf(id));
        }

        [TestCleanup]
        public void Cleanup()
        {
            MuleCasterBook.ResetSeams();
            MuleFormCombat.ResetSeams();
            FightingMule.ResetSeams();
        }

        private static MuleCasterBook.DamageFacts? Facts(int id)
        {
            var levels = SpellLevelProgression.GetSpellLevels((SpellId)id);

            if (levels == null || !ReferenceEquals(levels, SpellLevelProgression.FlameBolt))
                return null;

            return new MuleCasterBook.DamageFacts(DamageType.Fire, 100.0 * (levels.IndexOf((SpellId)id) + 1), 1);
        }

        /// <summary>A mule spawned as production spawns one (InitAsCombatMule stamps it at <paramref name="level"/>), its book holding one tier 1 bolt.</summary>
        private static FightingMule Spawned(MuleArchetype archetype, int level, uint baseStarting = BaseStarting)
        {
            var owner = FightingMuleTestKit.BarePlayer(Account);
            var mule = FightingMuleTestKit.MuleOf(owner, archetype);
            mule.Biota.PropertiesSpellBook ??= new Dictionary<int, float>();
            mule.Biota.PropertiesSpellBook[(int)SpellId.FlameBolt1] = 1.0f;
            mule.Mana.StartingValue = baseStarting;

            FightingMule.EnterWorldSeam = _ => false;
            mule.InitAsCombatMule(owner, archetype, Form, level);
            return mule;
        }

        private static uint CostliestCast(FightingMule mule) => mule.Biota.PropertiesSpellBook.Keys.Max(FightingMule.ManaCostOfSpell);

        // ---- the pure rule ----------------------------------------------------------------------------------------------------------

        private static uint Stamped(uint baseStarting, uint ranks, uint formula, int[] book, Func<int, uint> costOf = null) =>
            FightingMule.StampedManaStartingValue(baseStarting, ranks, formula, book, costOf ?? (id => (uint)id));

        [TestMethod]
        public void The_costliest_spell_sizes_the_pool_less_what_ranks_and_attributes_already_give()
        {
            Assert.AreEqual(1000, FightingMule.ManaPoolCasts, "owner ruling");
            Assert.AreEqual(70_000u - 7 - 300, Stamped(100, 7, 300, new[] { 20, 70, 35 }), "the highest cost, not the first or the sum");
            Assert.AreEqual(70_000u - 7 - 300, Stamped(100, 7, 300, new[] { 70, 35, 20 }), "in any order");
        }

        [TestMethod]
        public void A_weenie_pool_that_already_holds_the_casts_is_kept()
        {
            Assert.AreEqual(500_000u, Stamped(500_000, 0, 300, new[] { 70 }));
        }

        [TestMethod]
        public void An_empty_or_unloadable_book_changes_nothing()
        {
            Assert.AreEqual(100u, Stamped(100, 0, 300, null));
            Assert.AreEqual(100u, Stamped(100, 0, 300, Array.Empty<int>()));
            Assert.AreEqual(100u, Stamped(100, 0, 300, new[] { 70 }, _ => 0u), "no spell loads");
            Assert.AreEqual(100u, FightingMule.StampedManaStartingValue(100, 0, 300, new[] { 70 }, null));

            // the live cost of an id no spell table carries (and of any id with no dat loaded)
            FightingMule.ResetSeams();
            Assert.AreEqual(0u, FightingMule.ManaCostOfSpell(int.MaxValue));
        }

        [TestMethod]
        public void A_huge_cost_holds_the_maximum_at_int_MaxValue()
        {
            var starting = Stamped(100, 7, 300, new[] { 1 }, _ => uint.MaxValue);

            Assert.AreEqual((uint)int.MaxValue - 7 - 300, starting);
        }

        // ---- the live spell cost ----------------------------------------------------------------------------------------------------

        [TestMethod]
        public void The_live_cost_is_what_the_cast_charges_a_mule_for_a_plain_and_a_fellowship_spell()
        {
            var candidates = new[] { Environment.GetEnvironmentVariable("ACE_DAT_PATH"), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "ace-dats") };
            var datDir = candidates.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c) && File.Exists(Path.Combine(c, "client_portal.dat")));

            if (datDir == null && DatManager.PortalDat == null)
                Assert.Inconclusive("Skipped: client_portal.dat not found; set ACE_DAT_PATH.");

            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);

            if (DatManager.PortalDat == null)
                DatManager.Initialize(datDir, true, false);

            FightingMule.ResetSeams();
            var mule = Spawned(MuleArchetype.Caster, 10);

            var plain = new Spell((uint)SpellId.FlameBolt1, loadDB: false);
            var fellowship = new Spell((uint)SpellId.HealFellow1, loadDB: false);
            Assert.IsFalse(plain.IsFellowshipSpell, "fixture check");
            Assert.IsTrue(fellowship.IsFellowshipSpell && fellowship.ManaMod > 0, "fixture check: a fellowship spell with a per-member cost");

            Assert.AreEqual(PlainCost, FightingMule.ManaCostOfSpell((int)SpellId.FlameBolt1), "Flame Bolt I");
            Assert.AreEqual(FellowshipCost, FightingMule.ManaCostOfSpell((int)SpellId.HealFellow1), "Heal Fellow I: base plus one member");
            Assert.AreEqual(mule.CalculateManaUsage(mule, plain), FightingMule.ManaCostOfSpell((int)SpellId.FlameBolt1));
            Assert.AreEqual(mule.CalculateManaUsage(mule, fellowship), FightingMule.ManaCostOfSpell((int)SpellId.HealFellow1));
        }

        /// <summary>The portal dat's costs, as the live dat had them on 2026-12-24.</summary>
        private const uint PlainCost = 5;
        private const uint FellowshipCost = 15;

        // ---- spells that spend the caster's mana ------------------------------------------------------------------------------------

        private const int Blight = (int)SpellId.ManaBolt8;
        private const int Bolt = (int)SpellId.FlameBolt3;

        /// <summary>Spell rows as ace_world_prod has them: Martyr's Blight carries e_Type Mana, Martyr's Hecatomb Health, a fire bolt Fire.</summary>
        private static void SeedSpellRows()
        {
            MuleFormCombat.IsOffensiveSpell = _ => true;
            MuleFormCombat.DebuffShapeOf = _ => null;
            MuleFormCombat.WeenieOf = _ => null;
            MuleFormCombat.WorldSpellOf = id => new ACE.Database.Models.World.Spell
            {
                EType = (uint)(id == Blight ? DamageType.Mana : id == (int)SpellId.HealthBolt8 ? DamageType.Health : DamageType.Fire),
            };
        }

        private static Weenie DonorWithBook(bool castOnly, params int[] spells) => new Weenie
        {
            WeenieClassId = Form,
            WeenieType = WeenieType.Creature,
            PropertiesBool = new Dictionary<PropertyBool, bool> { [PropertyBool.AiCastOnly] = castOnly },
            PropertiesSpellBook = spells.ToDictionary(id => id, _ => 2.5f),
        };

        private static MuleArchetype? ClassifyOf(Weenie donor) => MuleFormCombat.Classify(donor, _ => null, _ => null, _ => Array.Empty<uint>());

        [TestMethod]
        public void A_mule_never_learns_a_spell_that_spends_its_casters_mana()
        {
            SeedSpellRows();

            Assert.AreEqual(8, DungeonSpellTier.TierOf(Blight), "fixture check: the Blight has a tier ladder, so nothing else drops it");

            var donor = DonorWithBook(true, Blight, Bolt, (int)SpellId.HealthBolt8);

            CollectionAssert.AreEqual(new[] { Bolt, (int)SpellId.HealthBolt8 }, MuleFormCombat.OffensiveSpells(donor).ToArray(), "a health-paid life projectile stays");
            Assert.AreEqual(MuleArchetype.Caster, ClassifyOf(donor));
        }

        [TestMethod]
        public void A_donor_whose_only_damaging_spell_spends_mana_is_still_a_working_melee_mule()
        {
            SeedSpellRows();

            foreach (var castOnly in new[] { true, false })
            {
                var donor = DonorWithBook(castOnly, Blight);

                Assert.AreEqual(0, MuleFormCombat.OffensiveSpells(donor).Count, "no offensive spell left");
                var archetype = ClassifyOf(donor);
                Assert.AreEqual(MuleArchetype.Melee, archetype, $"cast only {castOnly}");

                var shaped = FightingMuleWeenie.Shape(FightingMuleTestKit.MuleBase(), donor, archetype, null, null, MuleFormCombat.OffensiveSpells(donor));
                var owner = FightingMuleTestKit.BarePlayer(Account);
                var mule = new FightingMule(shaped, new ObjectGuid(0x7E7A0001)) { P_PetOwner = owner };
                FightingMule.EnterWorldSeam = _ => false;
                mule.InitAsCombatMule(owner, archetype, Form, 200);

                Assert.IsTrue(mule.CanFight, $"cast only {castOnly}");
                Assert.IsFalse(mule.Biota.PropertiesSpellBook?.ContainsKey(Blight) ?? false, "the book");
                Assert.IsTrue(mule.Biota.PropertiesBodyPart.Values.Any(p => p.DVal > 0), "a part that deals damage");
            }
        }

        [TestMethod]
        public void A_spell_with_no_row_to_read_spends_no_mana()
        {
            // live seam, no databases in a unit test
            MuleFormCombat.ResetSeams();

            Assert.IsFalse(MuleFormCombat.SpendsCasterMana(Blight));
        }

        // ---- what the mule receives -------------------------------------------------------------------------------------------------

        [TestMethod]
        public void A_level_up_refills_a_drained_pool()
        {
            var mule = Spawned(MuleArchetype.Caster, 10);
            var before = mule.Mana.MaxValue;
            mule.Mana.Current = 0;

            mule.ApplyLevel(400);

            Assert.IsTrue(mule.Mana.MaxValue > before, "fixture check: the level up raised the pool");
            Assert.AreEqual(mule.Mana.MaxValue, mule.Mana.Current, "full at the new maximum, not at the old one");
        }

        [TestMethod]
        public void A_caster_and_a_hybrid_end_ApplyLevel_with_a_full_pool_of_a_thousand_casts()
        {
            foreach (var archetype in new[] { MuleArchetype.Caster, MuleArchetype.MeleeCaster, MuleArchetype.MissileCaster })
            {
                var mule = Spawned(archetype, 200);

                var tier = MuleLevelCurve.Row(MuleArchetype.Caster, 200).SpellTier;
                Assert.IsTrue(tier > 1, "fixture check: the restamp moves the tier 1 spell");
                Assert.AreEqual((uint)(10 * tier), CostliestCast(mule), $"{archetype}: fixture check, the book was re-tiered");

                var unenchanted = mule.Mana.GetMaxValue(false);
                Assert.AreEqual(CostliestCast(mule) * (uint)FightingMule.ManaPoolCasts, unenchanted, $"{archetype}: sized at the tier just stamped");
                Assert.AreEqual(mule.Mana.MaxValue, mule.Mana.Current, $"{archetype}: filled");
            }
        }

        [TestMethod]
        public void A_melee_and_a_missile_mule_keep_the_weenie_pool()
        {
            foreach (var archetype in new[] { MuleArchetype.Melee, MuleArchetype.Missile })
            {
                // a spell in the book must not matter: the archetype does not cast
                var mule = Spawned(archetype, 200);

                Assert.AreEqual(BaseStarting, mule.Mana.StartingValue, archetype.ToString());
            }
        }

        [TestMethod]
        public void Restamping_gives_the_same_maximum_at_the_same_level_up_or_down()
        {
            var mule = Spawned(MuleArchetype.Caster, 10);
            var low = mule.Mana.GetMaxValue(false);

            mule.ApplyLevel(10);
            Assert.AreEqual(low, mule.Mana.GetMaxValue(false), "twice at one level");

            mule.ApplyLevel(400);
            var high = mule.Mana.GetMaxValue(false);
            Assert.IsTrue(high > low, "fixture check: the higher level throws a costlier tier");

            mule.ApplyLevel(10);
            Assert.AreEqual(low, mule.Mana.GetMaxValue(false), "a lowered level gives the raise back");

            mule.ApplyLevel(400);
            Assert.AreEqual(high, mule.Mana.GetMaxValue(false));
        }

        [TestMethod]
        public void A_weenie_pool_above_the_thousand_casts_survives_the_restamp()
        {
            var mule = Spawned(MuleArchetype.Caster, 200, baseStarting: 5_000_000);
            mule.ApplyLevel(10);

            Assert.AreEqual(5_000_000u, mule.Mana.StartingValue);
        }
    }
}
