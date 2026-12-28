using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Common;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.CombatSimulator;
using ACE.Server.Entity;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Factories.Tables;
using ACE.Server.Managers;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Caster and hybrid fighting mules carry one Vulnerability Other of the element they attack with, first in the book, then their damage
    /// spells by descending expected DPS (owner ruling 2026-12-19; <see cref="MuleCasterBook"/>). Dat-free: the damage facts come from a seam
    /// that prices the real spell ladders, so the ids, tiers and ladders are the real ones. The consumers are real too: the brain's
    /// Decide, the monster selector's TrySelect and Creature.GetNextAttackType on a stamped mule.
    /// </summary>
    [TestClass]
    public class MuleCasterBookTests
    {
        private const uint Account = 9731;
        private const uint Donor = 35135;
        private const string ConditionalSelectionKey = "monster_conditional_spell_selection";
        private const EnchantmentTypeFlags VulnType = EnchantmentTypeFlags.Float | EnchantmentTypeFlags.SingleStat | EnchantmentTypeFlags.Multiplicative;

        private static uint nextGuid = 0x7E5A0000;

        // the damage one projectile of a family does at a tier, replaceable per test
        private static Func<int, double> flameMean = t => 100.0 * t;
        private static Func<int, double> frostMean = t => 90.0 * t;

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            FightingMuleTestKit.EnsureReady();
            DefaultPropertyManager.LoadDefaultProperties();
        }

        [TestInitialize]
        public void Setup()
        {
            flameMean = t => 100.0 * t;
            frostMean = t => 90.0 * t;

            MuleCasterBook.DamageFactsOf = Facts;
            // a hybrid's book reads its physical element from the weapon weenie (no world database in a unit test): none readable here, so the body's default
            MuleFormCombat.WeenieOf = _ => null;
            MuleFormCombat.IsOffensiveSpell = id => Facts(id).HasValue;
            Creature.SpellShapeOf = ShapeOf;
            Creature.SpellOfRoll = id => (ACE.Server.Entity.Spell)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(ACE.Server.Entity.Spell));
            PropertyManager.ModifyBool(ConditionalSelectionKey, DefaultPropertyManager.DefaultBooleanProperties[ConditionalSelectionKey].Item);
        }

        [TestCleanup]
        public void Cleanup()
        {
            MuleCasterBook.ResetSeams();
            MuleSpellDamage.ResetSeams();
            MuleFormCombat.ResetSeams();
            FightingMule.ResetSeams();
            Creature.SpellShapeOf = ACE.Server.Entity.MonsterSpellShapeCache.Get;
            Creature.SpellOfRoll = id => new ACE.Server.Entity.Spell(id);
            ThreadSafeRandom.Reseed(Environment.TickCount);
        }

        // ---- fixtures: the real ladders, priced by a seam ---------------------------------------------------------------------------

        private static int TierIn(int id) => ACE.Server.ThreadDungeons.DungeonSpellTier.TierOf(id);

        private static MuleCasterBook.DamageFacts? Facts(int id)
        {
            var levels = SpellLevelProgression.GetSpellLevels((SpellId)id);

            if (levels == null || MuleCasterBook.IsVulnerability(id, out _))
                return null;

            var tier = levels.IndexOf((SpellId)id) + 1;

            if (ReferenceEquals(levels, SpellLevelProgression.FlameBolt)) return new MuleCasterBook.DamageFacts(DamageType.Fire, flameMean(tier), 1);
            if (ReferenceEquals(levels, SpellLevelProgression.FrostBolt)) return new MuleCasterBook.DamageFacts(DamageType.Cold, frostMean(tier), 1);
            if (ReferenceEquals(levels, SpellLevelProgression.LightningBolt)) return new MuleCasterBook.DamageFacts(DamageType.Electric, 80.0 * tier, 1);
            if (ReferenceEquals(levels, SpellLevelProgression.AcidStream)) return new MuleCasterBook.DamageFacts(DamageType.Acid, 40.0 * tier, 1);
            if (ReferenceEquals(levels, SpellLevelProgression.ForceBolt)) return new MuleCasterBook.DamageFacts(DamageType.Bludgeon, 70.0 * tier, 1);
            if (ReferenceEquals(levels, SpellLevelProgression.WhirlingBlade)) return new MuleCasterBook.DamageFacts(DamageType.Slash, 60.0 * tier, 1);
            if (ReferenceEquals(levels, SpellLevelProgression.NetherBolt)) return new MuleCasterBook.DamageFacts(DamageType.Nether, 200.0 * tier, 1);
            if (ReferenceEquals(levels, SpellLevelProgression.HarmOther)) return new MuleCasterBook.DamageFacts(DamageType.Health, 150.0 * tier, 1);

            // a blast: five projectiles of a third of a bolt's damage each
            if (ReferenceEquals(levels, SpellLevelProgression.FlameBlast)) return new MuleCasterBook.DamageFacts(DamageType.Fire, 60.0 * tier, 5);

            return null;
        }

        private static uint ResistKey(DamageType element)
        {
            switch (element)
            {
                case DamageType.Slash: return (uint)PropertyFloat.ResistSlash;
                case DamageType.Pierce: return (uint)PropertyFloat.ResistPierce;
                case DamageType.Bludgeon: return (uint)PropertyFloat.ResistBludgeon;
                case DamageType.Fire: return (uint)PropertyFloat.ResistFire;
                case DamageType.Cold: return (uint)PropertyFloat.ResistCold;
                case DamageType.Acid: return (uint)PropertyFloat.ResistAcid;
                default: return (uint)PropertyFloat.ResistElectric;
            }
        }

        private static SpellCategory CategoryOf(DamageType element)
        {
            switch (element)
            {
                case DamageType.Slash: return SpellCategory.SlashVulnerability;
                case DamageType.Pierce: return SpellCategory.PierceVulnerability;
                case DamageType.Bludgeon: return SpellCategory.BludgeonVulnerability;
                case DamageType.Fire: return SpellCategory.FireVulnerability;
                case DamageType.Cold: return SpellCategory.ColdVulnerability;
                case DamageType.Acid: return SpellCategory.AcidVulnerability;
                default: return SpellCategory.ElectricVulnerability;
            }
        }

        /// <summary>The shape the monster selector and the brain read: the Vulnerabilities as 2.5 resistance mods of their element, the bolts as damage of theirs.</summary>
        private static MonsterSpellShape ShapeOf(int id)
        {
            if (MuleCasterBook.IsVulnerability(id, out var element))
                return MonsterSpellShape.FromSpellFields(VulnType, ResistKey(element), 2.5f, DamageType.Undef, CategoryOf(element));

            var facts = Facts(id);

            return facts.HasValue ? MonsterSpellShape.FromSpellFields(0, 0, 0.0f, facts.Value.Element) : default;
        }

        /// <summary>A target carrying a Vulnerability of <paramref name="element"/> at 2.5 in its own category.</summary>
        private static VulnerabilityProfile Vulned(DamageType element)
        {
            float R(DamageType e) => e == element ? 2.5f : 1.0f;

            return new VulnerabilityProfile(R(DamageType.Slash), R(DamageType.Pierce), R(DamageType.Bludgeon), R(DamageType.Cold), R(DamageType.Fire), R(DamageType.Acid), R(DamageType.Electric), 0,
                new Dictionary<SpellCategory, CarriedEnchantment> { [CategoryOf(element)] = new CarriedEnchantment(VulnType, ResistKey(element), 2.5f, 300) });
        }

        private static readonly int Flame3 = (int)SpellId.FlameBolt3;
        private static readonly int Frost3 = (int)SpellId.FrostBolt3;
        private static readonly int Lightning3 = (int)SpellId.LightningBolt3;
        private static readonly int Acid3 = (int)SpellId.AcidStream3;
        private static readonly int Nether3 = (int)SpellId.NetherBolt3;

        private static int Rung(List<SpellId> ladder, int tier) => (int)ladder[tier - 1];

        private static Weenie DonorWithBook(params (int Spell, float Probability)[] book) => new Weenie
        {
            WeenieClassId = Donor,
            WeenieType = WeenieType.Creature,
            PropertiesSpellBook = book.ToDictionary(b => b.Spell, b => b.Probability),
            PropertiesBodyPart = null,
        };

        private static FightingMule Stamp(MuleArchetype archetype, Weenie donor, int level)
        {
            var owner = FightingMuleTestKit.BarePlayer(Account);
            var spells = MuleFormCombat.OffensiveSpells(donor);
            var shaped = FightingMuleWeenie.Shape(MuleWeaponKit.BaseWeenie(), donor, archetype, null, null, spells);
            var mule = new FightingMule(shaped, new ObjectGuid(nextGuid++)) { P_PetOwner = owner };

            FightingMule.EnterWorldSeam = _ => false;
            mule.InitAsCombatMule(owner, archetype, Donor, level);
            return mule;
        }

        // ---- the primary element ---------------------------------------------------------------------------------------------------

        [TestMethod]
        public void The_primary_element_is_the_element_of_the_highest_expected_dps_spell()
        {
            var spells = new List<(int, MuleCasterBook.DamageFacts)>
            {
                (1, new MuleCasterBook.DamageFacts(DamageType.Cold, 270, 1)),
                (2, new MuleCasterBook.DamageFacts(DamageType.Fire, 300, 1)),
                (3, new MuleCasterBook.DamageFacts(DamageType.Acid, 10, 1)),
            };

            Assert.AreEqual(DamageType.Fire, MuleCasterBook.PrimaryElement(spells, 2.0));

            // the order the spells are listed in does not matter
            spells.Reverse();
            Assert.AreEqual(DamageType.Fire, MuleCasterBook.PrimaryElement(spells, 2.0));

            Assert.AreEqual(DamageType.Undef, MuleCasterBook.PrimaryElement(new List<(int, MuleCasterBook.DamageFacts)>(), 2.0), "nothing to choose from");
        }

        [TestMethod]
        public void The_projectile_count_multiplies_the_damage_and_the_cast_cycle_divides_it()
        {
            var bolt = new MuleCasterBook.DamageFacts(DamageType.Fire, 300, 1);
            var blast = new MuleCasterBook.DamageFacts(DamageType.Cold, 80, 5);

            Assert.AreEqual(150.0, MuleCasterBook.ExpectedDps(bolt, 2.0), 1e-9, "300 damage over a 2 second cycle");
            Assert.AreEqual(200.0, MuleCasterBook.ExpectedDps(blast, 2.0), 1e-9, "five projectiles of 80");

            Assert.AreEqual(DamageType.Cold, MuleCasterBook.PrimaryElement(new List<(int, MuleCasterBook.DamageFacts)> { (1, bolt), (2, blast) }, 2.0), "the blast out-damages the bolt");
        }

        [TestMethod]
        public void A_tie_goes_to_the_element_with_the_most_damage_spells_then_to_the_lower_element()
        {
            // 100 against 100: Cold has two spells to Fire's one
            var tie = new List<(int, MuleCasterBook.DamageFacts)>
            {
                (1, new MuleCasterBook.DamageFacts(DamageType.Fire, 100, 1)),
                (2, new MuleCasterBook.DamageFacts(DamageType.Cold, 100, 1)),
                (3, new MuleCasterBook.DamageFacts(DamageType.Cold, 40, 1)),
            };

            Assert.AreEqual(DamageType.Cold, MuleCasterBook.PrimaryElement(tie, 1.0));

            // one spell each: the lower DamageType value (Cold 8 below Fire 16)
            var oneEach = tie.Take(2).ToList();
            Assert.AreEqual(DamageType.Cold, MuleCasterBook.PrimaryElement(oneEach, 1.0));
            oneEach.Reverse();
            Assert.AreEqual(DamageType.Cold, MuleCasterBook.PrimaryElement(oneEach, 1.0), "not the listing order");
        }

        // ---- the vulnerability: presence, tier, the element's ladder ------------------------------------------------------------------

        [TestMethod]
        public void Every_vulnerability_ladder_is_eight_long_and_each_rung_is_recognised_with_its_element()
        {
            foreach (var element in MuleCasterBook.VulnerableElements)
            {
                var ladder = MuleCasterBook.VulnerabilityLadder(element);

                Assert.AreEqual(ACE.Server.ThreadDungeons.DungeonSpellTier.TierableFamilyLength, ladder.Count, element.ToString());

                for (var tier = 1; tier <= 8; tier++)
                {
                    var id = (int)ladder[tier - 1];

                    Assert.AreEqual(tier, TierIn(id), $"{element} tier {tier}: DungeonSpellTier finds the rung");
                    Assert.IsTrue(MuleCasterBook.IsVulnerability(id, out var found), $"{element} tier {tier}");
                    Assert.AreEqual(element, found);
                    Assert.AreEqual(id, MuleCasterBook.VulnerabilityAt(element, tier));
                }
            }

            Assert.IsNull(MuleCasterBook.VulnerabilityLadder(DamageType.Nether), "the retail ladder has no Nether Vulnerability");
            Assert.IsNull(MuleCasterBook.VulnerabilityLadder(DamageType.Health));
            Assert.IsNull(MuleCasterBook.VulnerabilityAt(DamageType.Undef, 5));
        }

        [TestMethod]
        public void A_pure_Caster_carries_the_vulnerability_of_its_primary_element_first_at_the_books_tier()
        {
            var families = new (List<SpellId> Ladder, DamageType Element)[]
            {
                (SpellLevelProgression.FlameBolt, DamageType.Fire), (SpellLevelProgression.FrostBolt, DamageType.Cold),
                (SpellLevelProgression.LightningBolt, DamageType.Electric), (SpellLevelProgression.AcidStream, DamageType.Acid),
                (SpellLevelProgression.ForceBolt, DamageType.Bludgeon), (SpellLevelProgression.WhirlingBlade, DamageType.Slash),
            };

            foreach (var (ladder, element) in families)
            {
                var book = new Dictionary<int, float> { [Rung(ladder, 5)] = 1.0f };

                Assert.IsTrue(MuleCasterBook.Arrange(book, 5, hybrid: false), element.ToString());

                var expected = MuleCasterBook.VulnerabilityAt(element, 5).Value;
                CollectionAssert.AreEqual(new[] { expected, Rung(ladder, 5) }, book.Keys.ToArray(), $"{element}: the Vulnerability, then the bolt");
                Assert.AreEqual(1.0f, book[expected], "a pure Caster's brain only needs it in the book: the weight is 1.0");
            }
        }

        [TestMethod]
        public void A_Void_or_Harm_primary_carries_no_vulnerability_and_an_unrelated_Fire_bolt_does_not_buy_one()
        {
            var nether = new Dictionary<int, float> { [Nether3] = 1.0f, [Flame3] = 1.0f };
            Assert.IsFalse(MuleCasterBook.Arrange(nether, 3, hybrid: false), "Nether out-damages Fire here, and has no ladder");
            CollectionAssert.AreEqual(new[] { Nether3, Flame3 }, nether.Keys.ToArray(), "the order is still by DPS");
            Assert.IsFalse(nether.Keys.Any(k => MuleCasterBook.IsVulnerability(k, out _)));

            var harm = new Dictionary<int, float> { [(int)SpellId.HarmOther3] = 1.0f };
            Assert.IsFalse(MuleCasterBook.Arrange(harm, 3, hybrid: false));
            Assert.AreEqual(1, harm.Count);

            // flip the numbers: Fire out-damages Nether, so Fire is primary and the Vulnerability is Fire's
            flameMean = t => 900.0 * t;
            var fire = new Dictionary<int, float> { [Nether3] = 1.0f, [Flame3] = 1.0f };
            Assert.IsTrue(MuleCasterBook.Arrange(fire, 3, hybrid: false));
            Assert.AreEqual(MuleCasterBook.VulnerabilityAt(DamageType.Fire, 3), fire.Keys.First());
        }

        [TestMethod]
        public void A_book_with_no_priced_damage_spell_is_left_exactly_as_it_was()
        {
            var cantrip = (int)SpellId.CantripHermeticLink1;
            var book = new Dictionary<int, float> { [cantrip] = 1.0f, [(int)SpellId.StrengthOther1] = 1.0f };

            Assert.IsFalse(MuleCasterBook.Arrange(book, 5, hybrid: false));
            CollectionAssert.AreEqual(new[] { cantrip, (int)SpellId.StrengthOther1 }, book.Keys.ToArray());
        }

        // ---- the order ---------------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void The_book_order_is_the_vulnerability_then_the_primary_element_by_dps_then_the_other_elements_by_dps()
        {
            var cantrip = (int)SpellId.CantripHermeticLink1;
            var flameLow = (int)SpellId.FlameBolt2;
            var flameHigh = (int)SpellId.FlameBolt5;

            // authored in the worst order: weak Cold first, a cantrip in the middle, the strong Fire last
            var book = new Dictionary<int, float>
            {
                [(int)SpellId.FrostBolt1] = 1.0f, [cantrip] = 1.0f, [flameLow] = 1.0f, [Acid3] = 1.0f, [flameHigh] = 1.0f, [Frost3] = 1.0f,
            };

            Assert.IsTrue(MuleCasterBook.Arrange(book, 0, hybrid: false));

            var vuln = MuleCasterBook.VulnerabilityAt(DamageType.Fire, 5).Value;

            // Fire is primary (FlameBolt5 is 500); ALL Fire first by DPS (5 then 2, which is 200), even though Frost3 (270) out-damages Flame2; then the rest by DPS:
            // Frost3 (270), Acid (120), Frost1 (90); the cantrip, which is no damage spell, last
            CollectionAssert.AreEqual(new[] { vuln, flameHigh, flameLow, Frost3, Acid3, (int)SpellId.FrostBolt1, cantrip }, book.Keys.ToArray());
        }

        [TestMethod]
        public void Equal_dps_goes_to_the_lower_element_and_then_to_the_authored_order()
        {
            var book = new Dictionary<int, float> { [Frost3] = 1.0f, [Flame3] = 1.0f };
            frostMean = t => 100.0 * t;

            Assert.IsTrue(MuleCasterBook.Arrange(book, 3, hybrid: false));

            // equal DPS, one spell each: Cold is the lower element value, so Cold is primary; each element's own spell leads its group
            CollectionAssert.AreEqual(new[] { MuleCasterBook.VulnerabilityAt(DamageType.Cold, 3).Value, Frost3, Flame3 }, book.Keys.ToArray());
        }

        [TestMethod]
        public void Arrange_is_idempotent_and_a_second_run_changes_neither_the_order_nor_a_single_value()
        {
            var donor = DonorWithBook((Flame3, 2.10f), (Frost3, 2.06f), (Acid3, 1.5f));

            foreach (var archetype in new[] { MuleArchetype.Caster, MuleArchetype.MeleeCaster })
            {
                var shaped = FightingMuleWeenie.Shape(MuleWeaponKit.BaseWeenie(), donor, archetype, null, null, new[] { Flame3, Frost3, Acid3 });
                var once = shaped.PropertiesSpellBook.ToList();

                MuleCasterBook.Arrange(shaped.PropertiesSpellBook, 0, archetype.IsHybrid());

                CollectionAssert.AreEqual(once, shaped.PropertiesSpellBook.ToList(), archetype.ToString());

                MuleCasterBook.Arrange(shaped.PropertiesSpellBook, 3, archetype.IsHybrid());
                var tiered = shaped.PropertiesSpellBook.ToList();
                MuleCasterBook.Arrange(shaped.PropertiesSpellBook, 3, archetype.IsHybrid());

                CollectionAssert.AreEqual(tiered, shaped.PropertiesSpellBook.ToList(), $"{archetype}: at a tier too");
            }
        }

        [TestMethod]
        public void The_vulnerability_and_the_order_survive_the_restamp_at_every_tier_and_follow_a_primary_that_flips()
        {
            // at tier 1 Fire out-damages Cold (100 against 80), from tier 3 Cold does (200 against 180): the primary element flips with the level
            flameMean = t => 60.0 + 40.0 * t;
            frostMean = t => 20.0 + 60.0 * t;

            var donor = DonorWithBook((Flame3, 2.10f), (Frost3, 2.10f), (Acid3, 2.10f));

            foreach (var archetype in new[] { MuleArchetype.Caster, MuleArchetype.MeleeCaster })
            {
                var mule = Stamp(archetype, donor, 1);

                foreach (var level in new[] { 1, 60, 130, 230, 700, 1445, 5, 130, 1 })
                {
                    mule.ApplyLevel(level);

                    var tier = MuleLevelCurve.Row(MuleArchetype.Caster, level).SpellTier;
                    var keys = mule.Biota.PropertiesSpellBook.Keys.ToArray();
                    var primary = tier >= 3 ? DamageType.Cold : DamageType.Fire;

                    // a hybrid's Vulnerability is of its PHYSICAL element (Bludgeon here: no weapon is readable, so the body's default) and does not flip; a Caster's follows the primary
                    var vulnElement = archetype.IsHybrid() ? DamageType.Bludgeon : primary;

                    Assert.AreEqual(MuleCasterBook.VulnerabilityAt(vulnElement, tier), keys[0], $"{archetype} level {level} (tier {tier}): the Vulnerability of {vulnElement}, at the tier, first");
                    Assert.AreEqual(1, keys.Count(k => MuleCasterBook.IsVulnerability(k, out _)), $"{archetype} level {level}: exactly one");

                    var damage = keys.Skip(1).ToArray();

                    Assert.IsTrue(damage.All(k => TierIn(k) == tier), $"{archetype} level {level}: every spell at the tier");
                    Assert.AreEqual(primary, Facts(damage[0]).Value.Element, $"{archetype} level {level}: the primary element's spell leads the damage spells");

                    var dps = damage.Select(k => MuleCasterBook.ExpectedDps(Facts(k).Value, 1.0)).ToArray();
                    var rest = Enumerable.Range(0, damage.Length).Where(i => Facts(damage[i]).Value.Element != primary).Select(i => dps[i]).ToArray();

                    CollectionAssert.AreEqual(rest.OrderByDescending(d => d).ToArray(), rest, $"{archetype} level {level}: the other elements by descending DPS");
                }
            }
        }

        // ---- the hybrid: the whole-book cast chance is the donor's -----------------------------------------------------------------------

        [TestMethod]
        public void A_hybrids_whole_book_cast_chance_is_the_donors_at_every_level_for_every_kind_of_donor()
        {
            var donors = new (string Label, Weenie Donor)[]
            {
                ("one bolt at 10 percent", DonorWithBook((Flame3, 2.10f))),
                ("three bolts", DonorWithBook((Flame3, 2.30f), (Frost3, 2.06f), (Acid3, 1.5f))),
                ("a certain bolt", DonorWithBook((Flame3, 3.0f), (Frost3, 2.10f))),
                ("a donor with its own Fire Vulnerability at 20 percent", DonorWithBook((Flame3, 2.10f), (Frost3, 2.05f), (Rung(SpellLevelProgression.FireVulnerabilityOther, 4), 2.20f))),
                ("a donor with its own Cold Vulnerability (the other element)", DonorWithBook((Flame3, 2.10f), (Frost3, 2.05f), (Rung(SpellLevelProgression.ColdVulnerabilityOther, 4), 2.20f))),
                ("two tiers of one family", DonorWithBook((Flame3, 2.30f), ((int)SpellId.FlameBolt5, 2.20f))),
            };

            foreach (var (label, donor) in donors)
            {
                var expected = MuleFormCombat.CastChance(donor);

                foreach (var archetype in new[] { MuleArchetype.MeleeCaster, MuleArchetype.MissileCaster })
                {
                    var shaped = FightingMuleWeenie.Shape(MuleWeaponKit.BaseWeenie(), donor, archetype, null, null, MuleFormCombat.OffensiveSpells(donor));

                    Assert.AreEqual(expected, MuleCasterBook.Total(shaped.PropertiesSpellBook.Values), 2e-5, $"{label}, {archetype}: shaped");
                }

                foreach (var level in new[] { 1, 40, 80, 150, 275 })
                {
                    var mule = Stamp(MuleArchetype.MeleeCaster, donor, level);
                    var book = mule.Biota.PropertiesSpellBook;

                    Assert.AreEqual(expected, MuleCasterBook.Total(book.Values), 2e-5, $"{label}, level {level}: the stamped book");

                    var vulnerabilities = book.Keys.Count(k => MuleCasterBook.IsVulnerability(k, out _));
                    Assert.IsTrue(vulnerabilities <= 1, $"{label}, level {level}: at most one Vulnerability");

                    if (vulnerabilities == 1)
                    {
                        Assert.IsTrue(MuleCasterBook.IsVulnerability(book.Keys.First(), out _), $"{label}, level {level}: first");
                        Assert.IsTrue(MuleSpellBook.ChanceOf(book.Values.First()) <= expected * MuleCasterBook.MaxVulnerabilityShare + 1e-5, $"{label}, level {level}: never more than half of the casts");
                    }
                }
            }
        }

        [TestMethod]
        public void A_hybrid_mule_really_casts_as_often_as_its_donor_through_the_real_attack_pick()
        {
            var donor = DonorWithBook((Flame3, 2.10f), (Frost3, 2.06f), (Acid3, 2.12f));
            var expected = MuleFormCombat.CastChance(donor);

            Assert.AreEqual(1.0 - 0.90 * 0.94 * 0.88, expected, 1e-5, "fixture");

            var mule = Stamp(MuleArchetype.MeleeCaster, donor, 60);
            Assert.IsTrue(MuleCasterBook.IsVulnerability(mule.Biota.PropertiesSpellBook.Keys.First(), out _), "fixture: the book carries the Vulnerability");

            const int n = 40000;
            ThreadSafeRandom.Reseed(20261220);
            var magic = 0;

            for (var i = 0; i < n; i++)
            {
                if (mule.GetNextAttackType() == CombatType.Magic)
                    magic++;
            }

            Assert.AreEqual(expected, magic / (double)n, 0.01, "the physical share is exactly what it was without the Vulnerability");
        }

        [TestMethod]
        public void The_vulnerabilitys_chance_is_the_donors_own_when_it_carried_one_else_the_highest_single_damage_chance_capped_at_half()
        {
            // no Vulnerability in the donor: the highest single chance (10 percent), within the cap (T = 1 - 0.9 x 0.95 = 14.5 percent, half 7.25: the cap binds)
            var plain = new Dictionary<int, float> { [Flame3] = 2.10f, [Frost3] = 2.05f };
            MuleCasterBook.Arrange(plain, 3, hybrid: true);
            Assert.AreEqual(0.0725, MuleSpellBook.ChanceOf(plain.Values.First()), 1e-4, "capped at half of the whole-book chance");

            // a book with room: five 5 percent bolts (T = 22.6 percent), so the highest single chance, 5 percent, is kept
            var wide = new Dictionary<int, float>
            {
                [Flame3] = 2.05f, [Frost3] = 2.05f, [Acid3] = 2.05f, [Lightning3] = 2.05f, [(int)SpellId.ForceBolt3] = 2.05f,
            };
            MuleCasterBook.Arrange(wide, 3, hybrid: true);
            Assert.AreEqual(0.05, MuleSpellBook.ChanceOf(wide.Values.First()), 1e-5, "the highest single damage chance");

            // the donor's own Fire Vulnerability (8 percent) next to a 30 and a 5 percent bolt: kept at 8
            var fireVuln = Rung(SpellLevelProgression.FireVulnerabilityOther, 3);
            var own = new Dictionary<int, float> { [Flame3] = 2.30f, [Frost3] = 2.05f, [fireVuln] = 2.08f };
            var total = MuleCasterBook.Total(new[] { 2.30f, 2.05f });
            MuleCasterBook.Arrange(own, 3, hybrid: true, fixTotalToDamage: true);

            Assert.AreEqual(fireVuln, own.Keys.First());
            Assert.AreEqual(0.08, MuleSpellBook.ChanceOf(own.Values.First()), 1e-5, "the donor's own chance");
            Assert.AreEqual(total, MuleCasterBook.Total(own.Values), 2e-5, "and the whole book still casts as often as the donor's damage spells did");
        }

        // ---- the consumers: the selector, the brain ----------------------------------------------------------------------------------------

        [TestMethod]
        public void The_monster_selector_casts_the_vulnerability_first_and_keeps_the_donors_cast_rate_with_it_up_or_down()
        {
            var donor = DonorWithBook((Flame3, 2.10f), (Frost3, 2.06f), (Acid3, 2.12f));
            var expected = MuleFormCombat.CastChance(donor);
            var mule = Stamp(MuleArchetype.MeleeCaster, donor, 60);
            var book = mule.Biota.PropertiesSpellBook.ToList();
            var vulnId = book[0].Key;

            Assert.IsTrue(MuleCasterBook.IsVulnerability(vulnId, out var element));
            Assert.AreEqual(DamageType.Bludgeon, element, "a hybrid carries the Vulnerability of its PHYSICAL element (the body's, with no weapon readable here), not Fire, its spells' primary");

            const int n = 100000;

            foreach (var (label, profile, vulnerabilityUp) in new[] { ("fresh target", VulnerabilityProfile.None, false), ("already vulnerable", Vulned(element), true) })
            {
                var rng = new Random(7);
                int cast = 0, vuln = 0, fire = 0;

                for (var i = 0; i < n; i++)
                {
                    if (!MonsterSpellSelector.TrySelect(book, ShapeOf, profile, rng.NextDouble, out var id))
                        continue;

                    cast++;

                    if (id == vulnId)
                        vuln++;
                    else if (Facts(id).Value.Element == DamageType.Fire)
                        fire++;
                }

                Assert.AreEqual(expected, cast / (double)n, 0.006, $"{label}: the whole-book cast rate is the donor's");

                if (vulnerabilityUp)
                {
                    Assert.AreEqual(0, vuln, "a Vulnerability the target carries is Redundant: never cast again");
                    Assert.IsTrue(fire > 0, "and the Fire bolt, Preferred now, is cast");
                }
                else
                {
                    Assert.AreEqual(MuleSpellBook.ChanceOf(book[0].Value), vuln / (double)n, 0.004, $"{label}: the Vulnerability is rolled first, at its own chance");
                }
            }
        }

        [TestMethod]
        public void The_brain_casts_the_vulnerability_on_a_fresh_target_then_the_primary_elements_best_bolt()
        {
            var donor = DonorWithBook((Frost3, 1.0f), (Flame3, 1.0f), (Acid3, 1.0f), ((int)SpellId.FlameBolt2, 1.0f));
            var mule = Stamp(MuleArchetype.Caster, donor, 60);
            var keys = mule.Biota.PropertiesSpellBook.Keys.ToArray();
            var tier = MuleLevelCurve.Row(MuleArchetype.Caster, 60).SpellTier;

            // the book: Fire Vulnerability, Flame Bolt (the one tier-collapsed Fire bolt), then Cold and Acid by DPS
            Assert.AreEqual(MuleCasterBook.VulnerabilityAt(DamageType.Fire, tier), keys[0]);
            Assert.AreEqual(Rung(SpellLevelProgression.FlameBolt, tier), keys[1]);

            var spells = keys.Select(id => new CasterSpell(id, CasterSpellKind.Harmful, shape: ShapeOf(id), range: 30.0f)).ToList();

            CasterContext Ctx(VulnerabilityProfile profile) => new CasterContext
            {
                OwnerAvailable = true,
                Owner = new CasterAlly(new CasterVitals(1.0f, 1.0f, 1.0f), 3.0f),
                Spells = spells,
                Siblings = new List<CasterAlly>(),
                EnemyDistances = new List<float> { 10.0f },
                EnemyProfile = _ => profile,
            };

            Assert.AreEqual(CasterDecision.Cast(keys[0], CasterTargetKind.Enemy, 0), PetCasterBrain.Decide(Ctx(VulnerabilityProfile.None)), "a fresh target: the Vulnerability first");
            Assert.AreEqual(CasterDecision.Cast(keys[1], CasterTargetKind.Enemy, 0), PetCasterBrain.Decide(Ctx(Vulned(DamageType.Fire))), "vulnerable to Fire: the Fire bolt, not the Vulnerability again");
            Assert.AreEqual(CasterDecision.Cast(keys[0], CasterTargetKind.Enemy, 0), PetCasterBrain.Decide(Ctx(Vulned(DamageType.Cold))), "vulnerable to the wrong element: still the Fire Vulnerability");
        }

        // ---- archetypes are untouched ------------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void A_vulnerability_in_a_donors_book_is_no_offensive_spell_and_changes_no_archetype_or_cast_chance()
        {
            var fireVuln = Rung(SpellLevelProgression.FireVulnerabilityOther, 4);
            var bare = DonorWithBook((Flame3, 2.10f), (Frost3, 2.06f));
            var withVuln = DonorWithBook((Flame3, 2.10f), (Frost3, 2.06f), (fireVuln, 2.40f));

            CollectionAssert.AreEqual(MuleFormCombat.OffensiveSpells(bare).ToArray(), MuleFormCombat.OffensiveSpells(withVuln).ToArray(), "the Vulnerability is not offensive");
            Assert.AreEqual(MuleFormCombat.CastChance(bare), MuleFormCombat.CastChance(withVuln), 1e-12, "and adds nothing to the donor's cast chance");

            // the live test makes the same call: ArchetypeFacts.DamagingSpellSkill takes the projectile family only
            Assert.IsFalse(MuleFormCombat.IsOffensiveSpell(fireVuln));

            // a mule's own book is never read back as a donor: what a form is classified as is decided on the donor before any book is built
            var plan = FightingMuleWeenie.Shape(MuleWeaponKit.BaseWeenie(), withVuln, MuleArchetype.MeleeCaster, null, null, MuleFormCombat.OffensiveSpells(withVuln));
            Assert.AreEqual(2, MuleFormCombat.OffensiveSpells(new Weenie { PropertiesSpellBook = plan.PropertiesSpellBook.ToDictionary(k => k.Key, k => k.Value) }).Count, "the stamped book carries two offensive spells and one Vulnerability");
        }

        // ---- the level multiplier on a mule's own spell damage (MuleSpellDamage) ----------------------------------------------------------

        // the mean damage of one Flame Bolt projectile at tiers 1..8 (the shape of the real ladder: I 23 ... VII 152, Incantation 173)
        private static readonly double[] RealisticFlame = { 23, 39, 63, 79, 102, 126, 152, 173 };

        private static void UseRealisticFlame(double perPoint)
        {
            MuleSpellDamage.PerFocusPoint = () => perPoint;
            MuleSpellDamage.MeanOf = id =>
            {
                var ladder = SpellLevelProgression.GetSpellLevels((SpellId)id);

                return ladder != null && ReferenceEquals(ladder, SpellLevelProgression.FlameBolt) ? RealisticFlame[ladder.IndexOf((SpellId)id)] : (double?)null;
            };
        }

        /// <summary>What one Flame Bolt cast at the curve's tier for <paramref name="level"/> deals, all in: the bolt x the Focus mod x the multiplier.</summary>
        private static double TotalAt(int level, double perPoint)
        {
            var tier = MuleLevelCurve.Row(MuleArchetype.Caster, level).SpellTier;
            var id = Rung(SpellLevelProgression.FlameBolt, tier);

            return RealisticFlame[tier - 1] * MuleSpellDamage.FocusMod(level, perPoint) * MuleSpellDamage.Multiplier(id, level, perPoint);
        }

        [TestMethod]
        public void A_casts_total_damage_rises_with_the_level_from_1_to_1445_and_steps_at_a_tier_boundary_only_by_the_tiers_own_jump()
        {
            foreach (var perPoint in new[] { 0.001, 0.0015 })
            {
                UseRealisticFlame(perPoint);

                var previous = TotalAt(1, perPoint);
                var steps = 0;

                for (var level = 2; level <= MuleLevelCurve.MaxLevel; level++)
                {
                    var total = TotalAt(level, perPoint);

                    Assert.IsTrue(total >= previous - 1e-9, $"level {level} at {perPoint}: the total {total:0.###} fell below level {level - 1}'s {previous:0.###}");

                    var tier = MuleLevelCurve.Row(MuleArchetype.Caster, level).SpellTier;
                    var lastTier = MuleLevelCurve.Row(MuleArchetype.Caster, level - 1).SpellTier;

                    if (tier != lastTier)
                    {
                        steps++;

                        // the tier's own jump: the new bolt over the old, and the Focus a level gains
                        var ownJump = RealisticFlame[tier - 1] / RealisticFlame[lastTier - 1] * MuleSpellDamage.FocusMod(level, perPoint) / MuleSpellDamage.FocusMod(level - 1, perPoint);

                        Assert.IsTrue(total / previous <= ownJump + 1e-9, $"level {level} (tier {lastTier} to {tier}) at {perPoint}: the total stepped {total / previous:0.####}x, the tier's own jump is {ownJump:0.####}x");
                    }

                    previous = total;
                }

                Assert.AreEqual(7, steps, "tiers 1 to 8 meet at seven boundaries");
            }
        }

        [TestMethod]
        public void The_multiplier_at_a_tiers_first_level_is_the_tiers_own_bolt_plus_only_what_the_climb_added()
        {
            UseRealisticFlame(0.0015);

            for (var tier = 1; tier <= 8; tier++)
            {
                var start = MuleSpellDamage.TierStart(tier);

                Assert.IsTrue(start > 0, $"tier {tier} begins somewhere");
                // the tier's anchor is its own bolt at the UNCLIMBED Focus of the tier's first level, and the bolt is dealt at the climbed Focus,
                // so below tier 8 the multiplier is 1 unless the balance layer's casts-to-kill floor binds. Tier 8 also grows with the climbed
                // DamageVal over the unclimbed one.
                var id = Rung(SpellLevelProgression.FlameBolt, tier);
                var own = RealisticFlame[tier - 1] * MuleSpellDamage.FocusMod(start, 0.0015);
                var unclimbed = MuleLevelCurve.UnclimbedRow(MuleArchetype.Caster, start);
                var anchor = RealisticFlame[tier - 1] * (1.0 + unclimbed.Focus * 0.0015);
                var target = tier == 8 ? anchor * MuleLevelCurve.Row(MuleArchetype.Caster, start).DamageVal / unclimbed.DamageVal : anchor;

                Assert.AreEqual(Math.Max(1.0, Math.Max(target, MuleSpellDamage.CastsFloor(start)) / own), MuleSpellDamage.Multiplier(id, start, 0.0015), 1e-9, $"tier {tier} begins at level {start}");
            }

            for (var level = 1; level <= MuleLevelCurve.MaxLevel; level += 7)
            {
                var tier = MuleLevelCurve.Row(MuleArchetype.Caster, level).SpellTier;

                Assert.IsTrue(MuleSpellDamage.Multiplier(Rung(SpellLevelProgression.FlameBolt, tier), level, 0.0015) >= 1.0, $"level {level}");
            }
        }

        [TestMethod]
        public void Past_the_last_tier_the_total_follows_the_casters_damage_val_exactly_whatever_the_focus_key_holds()
        {
            var ratios = new List<double>();

            foreach (var perPoint in new[] { 0.001, 0.0015, 0.0 })
            {
                UseRealisticFlame(perPoint);

                // from the last retail level: below it the Caster's health and damage climb separate runs (MuleCurveClimb), so their ratio moves
                var from = MuleLevelCurve.Row(MuleArchetype.Caster, 316).DamageVal;

                foreach (var level in new[] { 500, 1000, 1445 })
                {
                    var curve = (double)MuleLevelCurve.Row(MuleArchetype.Caster, level).DamageVal / from;

                    // the casts-to-kill floor (MuleBalance) binds on this bolt from level 300 and follows the Caster row's health, which follows DamageVal to a whole health point
                    Assert.AreEqual(curve, TotalAt(level, perPoint) / TotalAt(316, perPoint), curve * 1e-4, $"level {level} at {perPoint}: the total grows as DamageVal does");
                }

                ratios.Add(TotalAt(1000, perPoint) / TotalAt(316, perPoint));
            }

            Assert.AreEqual(ratios[0], ratios[1], ratios[0] * 1e-4, "changing the Focus key moves the total by the Focus mod alone, never off the curve");
            Assert.AreEqual(ratios[0], ratios[2], ratios[0] * 1e-4);
            Assert.IsTrue(ratios[0] > 1.5, $"and the curve does keep growing: {ratios[0]:0.##}x from level 316 to 1000");
        }

        [TestMethod]
        public void A_caster_and_both_hybrids_read_their_multiplier_and_a_non_caster_or_another_source_gets_none()
        {
            UseRealisticFlame(0.0015);

            var donor = DonorWithBook((Flame3, 2.10f), (Frost3, 2.10f));

            foreach (var level in new[] { 50, 226, 700 })
            {
                var tier = MuleLevelCurve.Row(MuleArchetype.Caster, level).SpellTier;
                var id = Rung(SpellLevelProgression.FlameBolt, tier);
                var expected = MuleSpellDamage.Multiplier(id, level, 0.0015);
                var expectedHybrid = MuleSpellDamage.Multiplier(id, level, 0.0015, hybrid: true);

                // the two hybrids share one multiplier (their spells read the Caster row; MuleBalance gives both the same factor), the pure Caster has its own
                foreach (var archetype in new[] { MuleArchetype.Caster, MuleArchetype.MeleeCaster, MuleArchetype.MissileCaster })
                {
                    var mule = Stamp(archetype, donor, level);

                    Assert.AreEqual(archetype.IsHybrid() ? expectedHybrid : expected, mule.SpellDamageMultiplier(id), 1e-12, $"{archetype} at level {level}");
                }

                Assert.IsTrue(expected >= 1.0 && expectedHybrid >= expected);
            }

            // the stamp rebuilds it: a mule re-levelled reads the new level's multiplier, not a cached one
            var relevel = Stamp(MuleArchetype.Caster, donor, 50);
            var flame = Rung(SpellLevelProgression.FlameBolt, MuleLevelCurve.Row(MuleArchetype.Caster, 1000).SpellTier);
            var before = relevel.SpellDamageMultiplier(flame);

            relevel.ApplyLevel(1000);
            Assert.AreEqual(MuleSpellDamage.Multiplier(flame, 1000, 0.0015), relevel.SpellDamageMultiplier(flame), 1e-12);
            Assert.AreNotEqual(before, relevel.SpellDamageMultiplier(flame));

            // a changed Focus key is read at once
            MuleSpellDamage.PerFocusPoint = () => 0.001;
            Assert.AreEqual(MuleSpellDamage.Multiplier(flame, 1000, 0.001), relevel.SpellDamageMultiplier(flame), 1e-12);

            // only the mule's own casts: another source, or no source, takes exactly 1
            Assert.AreEqual(1.0f, FightingMule.SpellDamageModFor(null, flame, true, false, false, false));
            Assert.AreEqual((float)relevel.SpellDamageMultiplier(flame), FightingMule.SpellDamageModFor(relevel, flame, true, false, false, false));

            var melee = Stamp(MuleArchetype.Melee, DonorWithBook(), 300);
            Assert.AreEqual(1.0, melee.SpellDamageMultiplier(flame), "a melee mule casts nothing and takes no multiplier");
        }

        [TestMethod]
        public void The_hit_applies_the_multiplier_in_both_projectile_branches_behind_the_focus_gate_and_the_kit_reads_it_off_the_stamped_mule()
        {
            var projectile = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/SpellProjectile.cs");
            var kit = PooledLootSourceText.Read("Source/ACE.Server/CombatSimulator/MuleKit.cs");
            var spellDamage = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/FightingMule_SpellDamage.cs");

            Assert.AreEqual(1, Regex.Matches(projectile, @"finalDamage \*= FightingMule\.SpellDamageModFor\(sourceCreature,\s*\(int\)Spell\.Id,\s*IncomingDamageOrigin == IncomingDamageOrigin\.DirectHit,\s*targetPlayer != null,\s*FromProc,\s*IsClassAbilityProc\);").Count, "the life branch");
            Assert.AreEqual(1, Regex.Matches(projectile, @"finalDamage \*= FightingMule\.SpellDamageModFor\(sourceCreature,\s*\(int\)Spell\.Id,\s*IncomingDamageOrigin == IncomingDamageOrigin\.DirectHit,\s*target is Player,\s*FromProc,\s*IsClassAbilityProc\);").Count, "the war and void branch");
            Assert.IsTrue(Regex.IsMatch(spellDamage, @"!Player\.QualifiesForFocusSpellDamage\(directHit,\s*targetIsPlayer,\s*fromProc,\s*classAbilityProc\)"), "the gate is the Focus gate itself");

            // the kit carries the multiplier ONLY: the spec's PreMitigationMod already holds the Focus mod (CreatureAttackerSpecs.SpellFromValues)
            Assert.IsTrue(Regex.IsMatch(kit, @"SpellDamageScale\(FightingMule mule, uint spellId\)\s*=>\s*mule\.SpellDamageMultiplier\(\(int\)spellId\);"), "the sim's scale is the mule's own multiplier");
            Assert.IsFalse(Regex.IsMatch(kit, @"SpellDamageScale\([^)]*\)\s*=>[^;]*FocusSpellDamageModFor"), "and never the Focus mod a second time");
            Assert.AreEqual(2, Regex.Matches(kit, @"DamageScale = SpellDamageScale\(mule,").Count, "the hybrid's priced casts and the pure Caster's bolt");
            Assert.IsTrue(Regex.IsMatch(kit, @"mode\.NormalDamage \*= DamageScale;\s*mode\.CritDamage \*= DamageScale;"), "and the realised mode carries it");
        }

        private static MonsterDefenderProfile NeutralMagicTarget() => new MonsterDefenderProfile
        {
            Label = "dummy",
            MaxHealth = 1000,
            DefenseSkills = new Dictionary<CombatType, uint> { { CombatType.Magic, 0u } },
            Resistance = new Dictionary<DamageType, MonsterResistanceRow>(),
        };

        private static MuleModeTemplate BoltMode(FightingMule mule, int id, double scale)
        {
            var spec = CreatureAttackerSpecs.SpellFromValues(mule, "bolt", MagicSchool.WarMagic, DamageType.Fire, 30, 60, 300, null);

            return new MuleModeTemplate { Kind = MuleModeKind.Caster, Name = "bolt", Mix = 1.0, Spec = spec, DamageScale = scale, Cycles = new[] { new DuelAttackCycle() } };
        }

        [TestMethod]
        public void The_sims_damage_per_cast_is_the_bolt_times_the_focus_mod_once_times_the_multiplier_the_live_formula()
        {
            UseRealisticFlame(0.0015);

            var donor = DonorWithBook((Flame3, 2.10f));
            var oldKey = PropertyManager.GetDouble("magic_damage_per_focus_point").Item;

            try
            {
                foreach (var archetype in new[] { MuleArchetype.Caster, MuleArchetype.MeleeCaster })
                {
                    var mule = Stamp(archetype, donor, 800);
                    var id = Rung(SpellLevelProgression.FlameBolt, MuleLevelCurve.Row(MuleArchetype.Caster, 800).SpellTier);
                    var target = NeutralMagicTarget();

                    // the bolt alone: the Focus key at 0 makes the live Focus mod exactly 1
                    PropertyManager.ModifyDouble("magic_damage_per_focus_point", 0.0);
                    var bare = BoltMode(mule, id, 1.0).Realize(target).NormalDamage;

                    PropertyManager.ModifyDouble("magic_damage_per_focus_point", 0.0015);

                    var focus = CombatPet.FocusSpellDamageModFor(mule);
                    var multiplier = mule.SpellDamageMultiplier(id);
                    var scale = MuleKitBuilder.SpellDamageScale(mule, (uint)id);

                    Assert.IsTrue(focus > 1.5, $"{archetype}: a level 800 mule's Focus mod is large ({focus:0.###}), so a double count shows");
                    Assert.IsTrue(multiplier > 1.0);
                    Assert.AreEqual(multiplier, scale, 1e-12, "the scale carries the level multiplier only");

                    var live = bare * focus * multiplier;

                    Assert.AreEqual(live, BoltMode(mule, id, scale).Realize(target).NormalDamage, live * 1e-5, $"{archetype}: sim damage per cast = bolt x Focus x multiplier, the same product SpellProjectile takes");
                    Assert.AreEqual(bare * focus, BoltMode(mule, id, 1.0).Realize(target).NormalDamage, bare * focus * 1e-5, "and the spec alone already holds the Focus mod once");
                }
            }
            finally
            {
                PropertyManager.ModifyDouble("magic_damage_per_focus_point", oldKey);
            }
        }

        [TestMethod]
        public void The_multiplier_takes_the_focus_gate_direct_casts_of_a_mule_on_a_non_player_only()
        {
            ThornsCloseRangeTests.EnsurePlayerTypeInitializable();
            UseRealisticFlame(0.0015);

            var mule = Stamp(MuleArchetype.MeleeCaster, DonorWithBook((Flame3, 2.10f)), 700);
            var id = Rung(SpellLevelProgression.FlameBolt, 8);
            var multiplier = (float)mule.SpellDamageMultiplier(id);

            Assert.IsTrue(multiplier > 1.0f);

            // (directHit, targetIsPlayer, fromProc, classAbilityProc): the same table as FocusSpellDamageTests
            Assert.AreEqual(multiplier, FightingMule.SpellDamageModFor(mule, id, true, false, false, false), "a direct cast on a monster");
            Assert.AreEqual(1.0f, FightingMule.SpellDamageModFor(mule, id, false, false, false, false), "a cascade or AOE child");
            Assert.AreEqual(1.0f, FightingMule.SpellDamageModFor(mule, id, true, true, false, false), "a player target");
            Assert.AreEqual(1.0f, FightingMule.SpellDamageModFor(mule, id, true, false, true, false), "a proc");
            Assert.AreEqual(1.0f, FightingMule.SpellDamageModFor(mule, id, true, false, false, true), "a class-ability proc");
            Assert.AreEqual(1.0f, FightingMule.SpellDamageModFor(null, id, true, false, false, false), "no source");
        }

        [TestMethod]
        public void Reading_spell_facts_with_no_world_database_is_counted_and_not_silent()
        {
            if (ACE.Database.DatabaseManager.Shard != null)
                Assert.Inconclusive("another test class left the shard database open in this process");

            MuleCasterBook.ResetSeams();
            MuleCasterBook.ResetFactsUnavailable();

            Assert.IsNull(MuleCasterBook.DamageFactsOf(Flame3));
            Assert.AreEqual(1, MuleCasterBook.FactsUnavailable, "the unreadable fact is counted, which the tourney refuses to report over, and warned once");

            MuleCasterBook.ResetFactsUnavailable();
        }

        [TestMethod]
        public void A_vulnerability_cast_rolls_its_hit_with_the_creature_enchantment_skill()
        {
            var mule = Stamp(MuleArchetype.Caster, DonorWithBook((Flame3, 2.10f)), 300);

            // give the schools different values, so the school the spec reads shows
            var creature = mule.GetCreatureSkill(Skill.CreatureEnchantment);
            var war = mule.GetCreatureSkill(Skill.WarMagic);

            creature.InitLevel = 111;
            war.InitLevel = 999;

            var spec = MuleKitBuilder.VulnerabilitySpec(mule, "vuln", DamageType.Fire, 0);

            Assert.AreEqual(mule.GetCreatureSkill(Skill.CreatureEnchantment).Current, spec.AttackSkill);
            Assert.AreNotEqual(mule.GetCreatureSkill(Skill.WarMagic).Current, spec.AttackSkill, "not the first bolt's War skill");
        }

        // ---- the wiring --------------------------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void The_shape_and_the_restamp_both_call_the_arrange()
        {
            var weenie = PooledLootSourceText.Read("Source/ACE.Server/Entity/AccountVault/FightingMuleWeenie.cs");
            var mule = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/FightingMule.cs");

            Assert.IsTrue(Regex.IsMatch(weenie, @"MuleCasterBook\.Arrange\(book,\s*0,\s*keep,\s*fixTotalToDamage:\s*true,\s*physicalElement:[^;]*\);\s*return book;"), "the shaped book is arranged last, holding the damage spells' total");
            Assert.IsTrue(Regex.IsMatch(mule, @"DungeonSpellTier\.SetTier\(Biota\.PropertiesSpellBook,\s*row\.SpellTier\);\s*MuleCasterBook\.Arrange\(Biota\.PropertiesSpellBook,\s*row\.SpellTier,\s*Archetype\?\.IsHybrid\(\) == true\);"), "the restamp arranges at the row's tier after the retier");
        }
    }
}
