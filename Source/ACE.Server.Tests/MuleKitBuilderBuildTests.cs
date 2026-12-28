using System;
using System.Collections.Generic;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Server.CombatSimulator;
using ACE.Server.Entity;
using ACE.Server.Entity.AccountVault;
using ACE.Entity.Models;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// MuleKitBuilder.Build, the kit mule-tourney fights with, built from a real FightingMule through the production stamp: the skip
    /// reasons (dat-free) and the modes of a melee mule with the Lugian's combat table (RequiresDatFiles, skips without client dats).
    /// </summary>
    [TestClass]
    public class MuleKitBuilderBuildTests
    {
        private static uint nextGuid = 0x7E6E0000;

        [ClassInitialize]
        public static void Init(TestContext _) => FightingMuleTestKit.EnsureReady();

        [TestCleanup]
        public void Cleanup()
        {
            FightingMule.ResetSeams();
            MuleFormCombat.ResetSeams();
            MuleKitBuilder.SpellFactsOf = oldFacts;
            MuleKitBuilder.SpellSpecOf = oldSpec;
            MuleKitBuilder.VulnerabilityFactsOf = oldVulnerability;
            MuleKitBuilder.VulnerabilitySpecOf = oldVulnerabilitySpec;
            MuleKitBuilder.PetCastCycleOf = oldPetCast;
            MuleCasterBook.ResetSeams();
        }

        private static readonly Func<int, (DamageType Element, double Multiplier, double Seconds, string Name)?> oldVulnerability = MuleKitBuilder.VulnerabilityFactsOf;

        private static readonly Func<FightingMule, uint, DamageType, ACE.Server.CombatSimulator.AttackerSpec> oldVulnerabilitySpec = MuleKitBuilder.VulnerabilitySpecOf;
        private static readonly Func<FightingMule, (DuelAttackCycle Cycle, double Post, double MagicDelay, double Recovery)?> oldPetCast = MuleKitBuilder.PetCastCycleOf;

        private static readonly Func<int, (string, bool)> oldFacts = MuleKitBuilder.SpellFactsOf;
        private static readonly Func<FightingMule, uint, ACE.Server.CombatSimulator.AttackerSpec> oldSpec = MuleKitBuilder.SpellSpecOf;

        private static FightingMule.SummonPlan MeleePlan(bool lugianMotion, int level, bool fights = true)
        {
            var baseWeenie = MuleWeaponKit.BaseWeenie();

            if (lugianMotion)
            {
                // the combat mule base weenie's own motion and combat tables (Content/sql/weenies/1003160 Combat Mule.sql)
                baseWeenie.PropertiesDID ??= new System.Collections.Generic.Dictionary<PropertyDataId, uint>();
                baseWeenie.PropertiesDID[PropertyDataId.MotionTable] = 0x09000006;
                baseWeenie.PropertiesDID[PropertyDataId.CombatTable] = 0x30000003;
            }

            return new FightingMule.SummonPlan
            {
                Shaped = FightingMuleWeenie.Shape(baseWeenie, null, MuleArchetype.Melee, null, null, Array.Empty<int>(), MuleWeaponKit.WeaponWcid),
                Archetype = fights ? MuleArchetype.Melee : (MuleArchetype?)null,
                FormWcid = MuleWeaponKit.FormWcid,
                Level = level,
            };
        }

        [TestMethod]
        public void A_plan_with_no_archetype_is_skipped_with_the_reason_it_cannot_fight()
        {
            using (new MuleWeaponKit())
            {
                var plan = MeleePlan(false, 50, fights: false);

                var ex = Assert.ThrowsExactly<MuleSkipException>(() => MuleKitBuilder.Build(plan, "Peaceful", 50, new ObjectGuid(nextGuid++)));

                StringAssert.Contains(ex.Message, "cannot fight");
            }
        }

        [TestMethod]
        public void A_melee_form_with_no_combat_table_is_skipped_not_built_with_a_guess()
        {
            using (new MuleWeaponKit())
            {
                FightingMule.AttackCycleOf = (_, _) => null;

                var ex = Assert.ThrowsExactly<MuleSkipException>(() => MuleKitBuilder.Build(MeleePlan(false, 50), "No table", 50, new ObjectGuid(nextGuid++)));

                StringAssert.Contains(ex.Message, "no attack mode could be built");
                StringAssert.Contains(ex.Message, "no melee cycle");
            }
        }

        [TestMethod]
        [TestCategory("RequiresDatFiles")]
        public void A_melee_mule_with_a_two_type_donor_sword_builds_its_modes_from_the_swings_the_real_table_plays()
        {
            DecayingLevelXpTests.RequireDats();

            using (new MuleWeaponKit())
            {
                FightingMule.AttackCycleOf = (_, _) => MuleAttackCycle.ReferenceCycle(80);

                // the defender profile reads the body part table of the base weenie's wcid, which the world cache would supply live
                Creature.SetBodyPartTable(FightingMule.CombatMuleWcid, new BodyPartTable(MuleWeaponKit.BaseWeenie()));

                MuleKit kit;

                try
                {
                    kit = MuleKitBuilder.Build(MeleePlan(true, 80), "Lugian test", 80, new ObjectGuid(nextGuid++));
                }
                finally
                {
                    var cache = (System.Collections.Concurrent.ConcurrentDictionary<uint, BodyPartTable>)typeof(Creature)
                        .GetField("BPTableCache", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static).GetValue(null);

                    cache.TryRemove(FightingMule.CombatMuleWcid, out _);
                }

                Assert.AreEqual(MuleWeaponKit.FormWcid, kit.Wcid);
                Assert.AreEqual("Melee", kit.Archetype);
                Assert.AreEqual(80, kit.Level);
                Assert.AreEqual(MuleLevelCurve.Row(MuleArchetype.Melee, 80).MaxHealth, (int)kit.MaxHealth, "the kit carries the stamped mule's health");
                Assert.IsNotNull(kit.Profile, "the defender profile is built from the same mule");
                Assert.AreEqual(kit.MaxHealth, kit.Profile.MaxHealth);
                Assert.IsTrue(kit.Modes.Count >= 1);
                Assert.AreEqual(1.0, kit.Modes.Sum(m => m.Mix), 1e-9, "a melee mule's one kind takes the whole share, split across its damage types");

                foreach (var mode in kit.Modes)
                {
                    Assert.AreEqual(MuleModeKind.Melee, mode.Kind);
                    Assert.IsTrue(mode.Cycles.Length > 0 && mode.Cycles.All(c => c.Command.HasValue && c.AnimSeconds > 0), "every cycle is a real swing with its motion");
                    Assert.IsTrue(mode.Spec.AttackSkill > 0 && mode.Spec.BaseDamageMax > 0, "the spec reads the stamped mule's skill and damage");
                    Assert.IsTrue((mode.Spec.DamageType & ~(DamageType.Slash | DamageType.Pierce)) == 0, $"only the donor's types: {mode.Spec.DamageType}");
                }

                // the donor sword is Slash|Pierce; the engine deals Pierce only while the swing's motion is a Thrust (Creature.GetDamageType),
                // and the Lugian's table plays AttackHigh1 / AttackMed1 / AttackLow1, none of them a thrust: so every swing deals Slash and the
                // two-type weapon is ONE mode holding all three swings (MuleKitBuilder.SplitByDamageType splits it where a table does thrust)
                Assert.AreEqual(1, kit.Modes.Count);
                Assert.AreEqual(DamageType.Slash, kit.Modes[0].Spec.DamageType);
                CollectionAssert.AreEquivalent(new[] { MotionCommand.AttackHigh1, MotionCommand.AttackMed1, MotionCommand.AttackLow1 }, kit.Modes[0].Cycles.Select(c => c.Command.Value).ToArray());
                Assert.IsTrue(kit.Modes.All(m => !m.Cycles.Any(c => c.Command.ToString().Contains("Thrust"))));

                Console.WriteLine("MODES " + string.Join("; ", kit.Modes.Select(m => $"{m.Name} mix={m.Mix:0.000} cycles={string.Join(",", m.Cycles.Select(c => c.Command))} type={m.Spec.DamageType}")));
            }
        }

        private static readonly int FlameBolt = (int)SpellId.FlameBolt3;
        private static readonly int FrostBolt = (int)SpellId.FrostBolt3;

        /// <summary>A MeleeCaster plan shaped from a donor whose book rolls 30 percent and 1.5 percent, wearing the Lugian's tables (RequiresDatFiles).</summary>
        private static FightingMule.SummonPlan HybridPlan(int level, float? magicDelay = null, Dictionary<int, float> book = null)
        {
            var baseWeenie = MuleWeaponKit.BaseWeenie();
            baseWeenie.PropertiesDID ??= new Dictionary<PropertyDataId, uint>();
            baseWeenie.PropertiesDID[PropertyDataId.MotionTable] = 0x09000006;
            baseWeenie.PropertiesDID[PropertyDataId.CombatTable] = 0x30000003;

            var donor = new Weenie
            {
                WeenieClassId = MuleWeaponKit.FormWcid,
                WeenieType = WeenieType.Creature,
                PropertiesSpellBook = book ?? new Dictionary<int, float> { [FlameBolt] = 2.30f, [FrostBolt] = 1.5f },
                PropertiesFloat = magicDelay.HasValue ? new Dictionary<PropertyFloat, double> { [PropertyFloat.AiUseMagicDelay] = magicDelay.Value } : new Dictionary<PropertyFloat, double>(),
            };

            return new FightingMule.SummonPlan
            {
                Shaped = FightingMuleWeenie.Shape(baseWeenie, donor, MuleArchetype.MeleeCaster, null, null, donor.PropertiesSpellBook.Keys.ToArray(), MuleWeaponKit.WeaponWcid),
                Archetype = MuleArchetype.MeleeCaster,
                FormWcid = MuleWeaponKit.FormWcid,
                Level = level,
            };
        }

        private static MuleKit BuildHybridKit(FightingMule.SummonPlan plan, int level, bool keepFacts = false)
        {
            // the spell object a real spec needs reads the world database, which a unit test has none of: the two seams stand in for it
            if (!keepFacts)
                MuleKitBuilder.SpellFactsOf = id => ("Bolt " + id, true);

            MuleKitBuilder.SpellSpecOf = (mule, id) => CreatureAttackerSpecs.SpellFromValues(mule, "bolt " + id, MagicSchool.WarMagic, DamageType.Fire, 30, 60, 300, null);

            FightingMule.AttackCycleOf = (_, _) => MuleAttackCycle.ReferenceCycle(80);
            MuleFormCombat.IsOffensiveSpell = _ => true;

            Creature.SetBodyPartTable(FightingMule.CombatMuleWcid, new BodyPartTable(MuleWeaponKit.BaseWeenie()));

            try
            {
                return MuleKitBuilder.Build(plan, "Hybrid test", level, new ObjectGuid(nextGuid++));
            }
            finally
            {
                var cache = (System.Collections.Concurrent.ConcurrentDictionary<uint, BodyPartTable>)typeof(Creature)
                    .GetField("BPTableCache", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static).GetValue(null);

                cache.TryRemove(FightingMule.CombatMuleWcid, out _);
            }
        }

        [TestMethod]
        [TestCategory("RequiresDatFiles")]
        public void A_hybrid_casts_the_share_its_stamped_book_rolls_and_swings_for_the_rest()
        {
            DecayingLevelXpTests.RequireDats();

            using (new MuleWeaponKit())
            {
                var plan = HybridPlan(80);
                var kit = BuildHybridKit(plan, 80);

                var cast = kit.Modes.Where(m => m.Kind == MuleModeKind.Caster).ToList();
                var melee = kit.Modes.Where(m => m.Kind == MuleModeKind.Melee).ToList();

                Assert.IsTrue(cast.Count >= 1 && melee.Count >= 1, string.Join("; ", kit.Notes));

                // the book the mule carries after the level's tier merge is what is rolled, and it equals the donor's chance
                var donor = new Weenie { PropertiesSpellBook = new Dictionary<int, float> { [FlameBolt] = 2.30f, [FrostBolt] = 1.5f } };
                var castChance = MuleFormCombat.CastChance(donor);
                Assert.AreEqual(1.0 - 0.70 * 0.985, castChance, 1e-6, "fixture: 1 - 0.7 x 0.985");

                Assert.AreEqual(castChance, cast.Sum(m => m.Mix), 1e-6, "the casts' total share is the chance one roll of the book fires");
                Assert.AreEqual(1.0 - castChance, melee.Sum(m => m.Mix), 1e-6, "and the physical attack takes the rest");
                Assert.IsTrue(cast.All(m => m.MagicGateSeconds == 3.0), "AiUseMagicDelay unset: the 3 second default");
                Assert.IsTrue(melee.All(m => m.MagicGateSeconds == 0.0), "the physical attack never waits on the magic gate");
                Assert.IsTrue(cast.All(m => m.CastMagicDelay == 0.0), "a hybrid is an ordinary monster: not the caster brain's gated pet cast");

                // played out: the share of swings that are casts matches the chance, drawn per attack
                var side = kit.Realize(kit.Profile);
                var summary = SymmetricDuel.Run(side, kit.Realize(kit.Profile), 600, 4242);
                var castSwings = summary.SwingsA.Where((_, i) => side.Modes[i].Name.StartsWith("magic")).Sum();
                var swings = summary.SwingsA.Sum();

                Assert.IsTrue(swings > 3000, $"enough swings to measure: {swings}");
                Assert.AreEqual(castChance, castSwings / (double)swings, 0.02);

                // a book with one bolt at 5 percent and one spell the model cannot price at 15 percent: the unpriced cast spends a cast cycle and
                // deals nothing instead of handing its share to the bolt
                var bolt = (int)SpellId.FlameBolt3;
                var debuff = (int)SpellId.FrostBolt3;

                var unpricedPlan = HybridPlan(80, book: new Dictionary<int, float> { [bolt] = 2.05f, [debuff] = 2.15f });
                MuleKitBuilder.SpellFactsOf = id => (((SpellId)id).ToString(), ((SpellId)id).ToString().StartsWith("FlameBolt"));

                var unpricedKit = BuildHybridKit(unpricedPlan, 80, keepFacts: true);
                var casts = unpricedKit.Modes.Where(m => m.Kind == MuleModeKind.Caster).ToList();
                var noDamage = casts.Single(m => m.NoDamage);
                var bolts = casts.Where(m => !m.NoDamage).ToList();

                Assert.AreEqual(1, bolts.Count);
                Assert.AreEqual(0.95 * 0.15, noDamage.Mix, 1e-4, "the debuff is chosen with 0.95 x 0.15 of the attacks");
                Assert.AreEqual(0.05, bolts[0].Mix, 1e-4, "and the bolt keeps its own 5 percent instead of the debuff's share");
                Assert.AreEqual(noDamage.MagicGateSeconds, bolts[0].MagicGateSeconds, "the same gate");
                CollectionAssert.AreEqual(bolts[0].Cycles.Select(c => c.AnimSeconds).ToArray(), noDamage.Cycles.Select(c => c.AnimSeconds).ToArray(), "and the same cast cycle");
                Assert.AreEqual(0.95 * 0.15, unpricedKit.UnpricedShare, 1e-4);
                Assert.AreEqual(1.0 - 0.95 * 0.85, unpricedKit.CastShare, 1e-4);
                Assert.AreEqual(1.0, unpricedKit.Modes.Sum(m => m.Mix), 1e-9);

                // the gate: with the donor's own delay the mule waits that long between a cast and the attack before it
                var slow = BuildHybridKit(HybridPlan(80, magicDelay: 7.0f), 80);
                Assert.IsTrue(slow.Modes.Where(m => m.Kind == MuleModeKind.Caster).All(m => m.MagicGateSeconds == 7.0), "the donor's AiUseMagicDelay is copied and read");
            }
        }

        /// <summary>The seams a Vulnerability kit needs with no world database: bolts priced by family, the Vulnerability read as 2.5 for a minute.</summary>
        private static void SeamVulnerabilityWorld()
        {
            MuleCasterBook.DamageFactsOf = id =>
            {
                var levels = ACE.Server.Factories.Tables.SpellLevelProgression.GetSpellLevels((SpellId)id);

                if (levels == null || MuleCasterBook.IsVulnerability(id, out _))
                    return null;

                var tier = levels.IndexOf((SpellId)id) + 1;

                if (ReferenceEquals(levels, ACE.Server.Factories.Tables.SpellLevelProgression.FlameBolt))
                    return new MuleCasterBook.DamageFacts(DamageType.Fire, 100.0 * tier, 1);

                if (ReferenceEquals(levels, ACE.Server.Factories.Tables.SpellLevelProgression.FrostBolt))
                    return new MuleCasterBook.DamageFacts(DamageType.Cold, 90.0 * tier, 1);

                return null;
            };

            MuleKitBuilder.SpellFactsOf = id => (((SpellId)id).ToString(), MuleCasterBook.DamageFactsOf(id).HasValue);
            MuleKitBuilder.VulnerabilitySpecOf = (mule, id, element) => MuleKitBuilder.VulnerabilitySpec(mule, "vulnerability", element, 0);
            MuleKitBuilder.PetCastCycleOf = _ => (new DuelAttackCycle { AnimSeconds = 2.0, StrikeFractions = new[] { 0.5 } }, 1.0, 0.5, 0.2);
            MuleKitBuilder.VulnerabilityFactsOf = id => MuleCasterBook.IsVulnerability(id, out var element) ? (element, 2.5, 60.0, ((SpellId)id).ToString()) : ((DamageType, double, double, string)?)null;
            MuleFormCombat.IsOffensiveSpell = id => MuleCasterBook.DamageFactsOf(id).HasValue;
        }

        [TestMethod]
        [TestCategory("RequiresDatFiles")]
        public void A_hybrids_kit_carries_the_vulnerability_as_a_cast_with_no_damage_and_leaves_the_physical_share_alone()
        {
            DecayingLevelXpTests.RequireDats();

            using (new MuleWeaponKit())
            {
                SeamVulnerabilityWorld();

                var plan = HybridPlan(80);
                var kit = BuildHybridKit(plan, 80, keepFacts: true);

                var donor = new Weenie { PropertiesSpellBook = new Dictionary<int, float> { [FlameBolt] = 2.30f, [FrostBolt] = 1.5f } };
                var castChance = MuleFormCombat.CastChance(donor);

                var cast = kit.Modes.Where(m => m.Kind == MuleModeKind.Caster).ToList();
                var melee = kit.Modes.Where(m => m.Kind == MuleModeKind.Melee).ToList();
                var vulnerability = cast.Where(m => m.VulnerabilityMultiplier > 1.0).ToList();

                Assert.AreEqual(1, vulnerability.Count, string.Join("; ", kit.Notes));
                Assert.AreSame(vulnerability[0], cast[0], "first, as the book lists it");
                Assert.IsTrue(vulnerability[0].NoDamage);
                Assert.AreEqual(DamageType.Slash, vulnerability[0].VulnerabilityElement, "a hybrid's Vulnerability is of its PHYSICAL element: the fixture's sword reads Slash (a Slash and Pierce sword that slashes), not Fire, the primary of its spells");
                Assert.AreEqual(2.5, vulnerability[0].VulnerabilityMultiplier);
                Assert.AreEqual(60.0, vulnerability[0].VulnerabilitySeconds);
                Assert.AreEqual(0.0, kit.UnpricedShare, "a Vulnerability is modelled, not an unpriced cast");

                Assert.AreEqual(castChance, cast.Sum(m => m.Mix), 1e-4, "the casts, the Vulnerability included, are the donor's cast chance");
                Assert.AreEqual(1.0 - castChance, melee.Sum(m => m.Mix), 1e-4, "so the physical attack keeps the share it had");
                Assert.AreEqual(1.0, kit.Modes.Sum(m => m.Mix), 1e-9);
                Assert.IsTrue(cast.All(m => m.MagicGateSeconds == 3.0), "the same gate");

                var realized = kit.Realize(kit.Profile);
                var vulnMode = realized.Modes[kit.Modes.IndexOf(vulnerability[0])];

                Assert.IsTrue(vulnMode.IsVulnerabilityCast);
                Assert.IsTrue(vulnMode.HitChance > 0.0, "it keeps the resist roll of its spell");
                Assert.AreEqual(0.0, vulnMode.NormalDamage);
                Assert.IsTrue(realized.Modes.Where(m => !m.IsVulnerabilityCast && m.MagicGateSeconds > 0.0).All(m => m.DamageElement != DamageType.Undef), "the bolts name their element, so the Vulnerability can multiply them");
            }
        }

        [TestMethod]
        [TestCategory("RequiresDatFiles")]
        public void A_pure_Casters_kit_picks_by_the_brain_and_carries_the_vulnerability_with_no_mix()
        {
            DecayingLevelXpTests.RequireDats();

            using (new MuleWeaponKit())
            {
                SeamVulnerabilityWorld();
                MuleKitBuilder.SpellSpecOf = (mule, id) => CreatureAttackerSpecs.SpellFromValues(mule, "bolt " + id, MagicSchool.WarMagic, DamageType.Fire, 30, 60, 300, null);
                FightingMule.AttackCycleOf = (_, _) => MuleAttackCycle.ReferenceCycle(80);

                var baseWeenie = MuleWeaponKit.BaseWeenie();
                baseWeenie.PropertiesDID ??= new Dictionary<PropertyDataId, uint>();
                baseWeenie.PropertiesDID[PropertyDataId.MotionTable] = 0x09000006;
                baseWeenie.PropertiesDID[PropertyDataId.CombatTable] = 0x30000003;

                var donor = new Weenie { WeenieClassId = MuleWeaponKit.FormWcid, WeenieType = WeenieType.Creature, PropertiesSpellBook = new Dictionary<int, float> { [FrostBolt] = 1.0f, [FlameBolt] = 1.0f } };
                var plan = new FightingMule.SummonPlan
                {
                    Shaped = FightingMuleWeenie.Shape(baseWeenie, donor, MuleArchetype.Caster, null, null, donor.PropertiesSpellBook.Keys.ToArray()),
                    Archetype = MuleArchetype.Caster,
                    FormWcid = MuleWeaponKit.FormWcid,
                    Level = 80,
                };

                Creature.SetBodyPartTable(FightingMule.CombatMuleWcid, new BodyPartTable(MuleWeaponKit.BaseWeenie()));

                MuleKit kit;

                try
                {
                    kit = MuleKitBuilder.Build(plan, "Caster test", 80, new ObjectGuid(nextGuid++));
                }
                finally
                {
                    var cache = (System.Collections.Concurrent.ConcurrentDictionary<uint, BodyPartTable>)typeof(Creature)
                        .GetField("BPTableCache", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static).GetValue(null);

                    cache.TryRemove(FightingMule.CombatMuleWcid, out _);
                }

                // never Inconclusive: the cast cycle is seamed, so a Lugian's motion table cannot skip the brain branch
                Assert.IsTrue(kit.CasterBrain);
                Assert.AreEqual(2, kit.Modes.Count, string.Join("; ", kit.Notes));
                Assert.IsTrue(kit.Modes[0].NoDamage && kit.Modes[0].VulnerabilityElement == DamageType.Fire, "the Vulnerability first");
                Assert.AreEqual(0.0, kit.Modes[0].Mix, "the brain picks it; it takes no share of a draw");
                Assert.IsFalse(kit.Modes[1].NoDamage);
                Assert.AreEqual(kit.Modes[1].CastMagicDelay, kit.Modes[0].CastMagicDelay, "the same gated cast cycle");

                var side = kit.Realize(kit.Profile);
                Assert.IsTrue(side.CasterBrain);
            }
        }

        [TestMethod]
        public void The_stamped_books_cast_chance_equals_the_donors_for_every_level_the_tier_merge_runs_at()
        {
            using (new MuleWeaponKit())
            {
                MuleFormCombat.IsOffensiveSpell = _ => true;

                var donor = new Weenie { WeenieClassId = MuleWeaponKit.FormWcid, WeenieType = WeenieType.Creature, PropertiesSpellBook = new Dictionary<int, float> { [(int)SpellId.FlameBolt3] = 2.30f, [(int)SpellId.FlameBolt5] = 2.20f, [FrostBolt] = 1.5f } };
                var expected = MuleFormCombat.CastChance(donor);

                foreach (var level in new[] { 1, 40, 80, 150, 275 })
                {
                    var shaped = FightingMuleWeenie.Shape(MuleWeaponKit.BaseWeenie(), donor, MuleArchetype.MeleeCaster, null, null, donor.PropertiesSpellBook.Keys.ToArray(), MuleWeaponKit.WeaponWcid);
                    var plan = new FightingMule.SummonPlan { Shaped = shaped, Archetype = MuleArchetype.MeleeCaster, FormWcid = MuleWeaponKit.FormWcid, Level = level };
                    var mule = FightingMule.BuildOffline(plan, new ObjectGuid(nextGuid++));

                    Assert.AreEqual(expected, MuleKitBuilder.CastChanceOf(mule), 2e-5, $"level {level}: the merged book rolls what the donor's did");
                }
            }
        }

        [TestMethod]
        public void A_missile_hybrids_kit_seeds_the_magic_gate_with_the_missile_delay()
        {
            var body = ACE.Server.Tests.ThreadDungeons.PooledLootSourceText.Read("Source/ACE.Server/CombatSimulator/MuleKit.cs");

            Assert.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(body, @"if \(hybrid && plan\.Archetype\.Value\.FightsMissile\(\)\)\s*kit\.MagicGateOpensAt = SummonDuelBuilder\.MissileFixedDelay;"), "the seed sits behind the missile hybrid test");
            Assert.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(body, @"MagicGateOpensAt = MagicGateOpensAt,"), "and Realize carries it to the combatant");
        }
    }
}
