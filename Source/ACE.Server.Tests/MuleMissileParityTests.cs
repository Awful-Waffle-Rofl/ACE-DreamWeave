using System;
using System.Text.RegularExpressions;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Managers;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Fighting Mules, missile accuracy parity and the effective-value stamp.
    ///
    /// Two bugs lived here. (1) FightingMule.StampSkill wrote the curve column into InitLevel, but the columns are EFFECTIVE values
    /// (attribute formula + init), so every stamped skill carried the formula twice. (2) The Missile table's Attack was measured from wild
    /// archers that never shoot at monsters, so a missile mule landed about 1% of its shots on a median mule. The fixes: the stamp
    /// writes InitLevel = value - formula (tests 1-2), and derive.py rewrites the Missile Attack as MissileDefenseRef + the melee margin,
    /// and a MissileCaster shooting on that same Missile row (MuleLevelCurve.PhysicalRow, owner ruling 2026-12-19; it used to take the Caster
    /// row's melee margin through a MissileCasterAttack helper, removed). The Threads extension of the curve (MuleCurveExtension) recomputes
    /// the parity at load, so these tests hold past retail data too (tests 3-6).
    ///
    /// Every test here builds REAL stamped mules (FightingMuleTestKit.MuleOf -> ApplyLevel) and reads the live skill values and the live
    /// hit-chance function (SkillCheck.GetSkillChance, the call DamageEvent.GetEvadeChance and WorldObject.MagicDefenseCheck make).
    /// </summary>
    [TestClass]
    public class MuleMissileParityTests
    {
        private static readonly int FireBolt = (int)SpellId.FlameBolt3;

        private static readonly MuleArchetype[] All =
        {
            MuleArchetype.Melee, MuleArchetype.Missile, MuleArchetype.Caster, MuleArchetype.MeleeCaster, MuleArchetype.MissileCaster,
        };

        // TestGameTables carries a formula only for MeleeDefense, MissileDefense and LightWeapons (plus the retired skills), so the
        // stamp's subtraction would never be exercised for the rest. These are the live client_portal.dat SkillTable values (X=1),
        // the same ones derive.py SKILL_FORMULAS records (read from the dat 2026-12-17): MissileWeapons Coord/2, MagicDefense
        // (Self+Focus)/7, War/Life/Void Magic (Focus+Self)/4; Creature and Item Enchantment (Focus+Self)/4 is checked against the dat by
        // Probe_the_registered_formulas_match_the_live_dat. Registered for this class only and removed again in ClassCleanup.
        private static readonly (Skill Skill, PropertyAttribute Attr1, PropertyAttribute Attr2, uint Divisor)[] DatFormulas =
        {
            (Skill.MissileWeapons, PropertyAttribute.Coordination, PropertyAttribute.Undef, 2),
            (Skill.MagicDefense, PropertyAttribute.Self, PropertyAttribute.Focus, 7),
            (Skill.WarMagic, PropertyAttribute.Focus, PropertyAttribute.Self, 4),
            (Skill.LifeMagic, PropertyAttribute.Focus, PropertyAttribute.Self, 4),
            (Skill.VoidMagic, PropertyAttribute.Focus, PropertyAttribute.Self, 4),
            (Skill.CreatureEnchantment, PropertyAttribute.Focus, PropertyAttribute.Self, 4),
            (Skill.ItemEnchantment, PropertyAttribute.Focus, PropertyAttribute.Self, 4),
        };

        private static readonly List<uint> addedFormulas = new List<uint>();

        [TestInitialize]
        public void SetupWeenieSeam() => MuleFormCombat.WeenieOf = _ => null; // a hybrid's book reads its physical element from a weenie (no world database in a unit test)

        [TestCleanup]
        public void CleanupWeenieSeam() => MuleFormCombat.ResetSeams();

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            FightingMuleTestKit.EnsureReady();
            DefaultPropertyManager.LoadDefaultProperties();

            var hash = ACE.Server.Entity.GameTables.SkillTable.SkillBaseHash;

            foreach (var (skill, attr1, attr2, divisor) in DatFormulas)
            {
                // never overwrite a formula another fixture installed: only add the missing ones, and remember which
                if (hash.ContainsKey((uint)skill))
                    continue;

                hash[(uint)skill] = new ACE.DatLoader.Entity.SkillBase(new ACE.DatLoader.Entity.SkillFormula(attr1, attr2, divisor));
                addedFormulas.Add((uint)skill);
            }
        }

        [ClassCleanup]
        public static void Cleanup()
        {
            try
            {
                var hash = ACE.Server.Entity.GameTables.SkillTable.SkillBaseHash;

                foreach (var id in addedFormulas)
                    hash.Remove(id);
            }
            finally
            {
                addedFormulas.Clear();
            }
        }

        // ApplyLevel reads FightingMule.Archetype, which InitAsCombatMule sets (and needs a wielded launcher and ammunition to finish);
        // the stamp itself needs neither, so the tests set the archetype directly and call the real ApplyLevel
        [System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.Field, Name = "<Archetype>k__BackingField")]
        private static extern ref MuleArchetype? ArchetypeField(FightingMule mule);

        private static FightingMule Mule(MuleArchetype archetype)
        {
            var mule = BuildMule(archetype);
            ArchetypeField(mule) = archetype;
            return mule;
        }

        private static FightingMule BuildMule(MuleArchetype archetype)
        {
            var owner = FightingMuleTestKit.BarePlayer(9731);

            if (!archetype.CastsSpells())
                return FightingMuleTestKit.MuleOf(owner, archetype);

            // a caster's magic schools are authored by the shape when the donor carries spells
            var donor = new Weenie
            {
                WeenieClassId = 35134,
                WeenieType = WeenieType.Creature,
                PropertiesSpellBook = new Dictionary<int, float> { { FireBolt, 2.3f } },
                PropertiesBodyPart = null,
            };

            var shaped = FightingMuleWeenie.Shape(FightingMuleTestKit.MuleBase(), donor, archetype, null, null, new[] { FireBolt });
            var mule = new FightingMule(shaped, new ACE.Entity.ObjectGuid(0x7E5A0000u + (uint)archetype));
            mule.P_PetOwner = owner;
            return mule;
        }

        /// <summary>The physical attack skill an archetype's stamp writes, and what its effective value must be at a level (null: it carries none).</summary>
        private static (Skill Skill, int Expected)? AttackSkillOf(MuleArchetype archetype, int level)
        {
            if (archetype == MuleArchetype.Caster)
                return null;

            return archetype.FightsMissile()
                ? (Skill.MissileWeapons, MuleLevelCurve.PhysicalRow(archetype, level).Attack)
                : (Skill.LightWeapons, MuleLevelCurve.PhysicalRow(archetype, level).Attack);
        }

        private static uint AttributeFormulaOf(FightingMule mule, ACE.Server.WorldObjects.Entity.CreatureSkill skill) =>
            ACE.Server.Entity.AttributeFormula.GetFormula(mule, skill.Skill, false);

        private static uint Effective(FightingMule mule, Skill skill)
        {
            var creatureSkill = mule.GetCreatureSkill(skill, false);
            Assert.IsNotNull(creatureSkill, $"{skill} must be authored on the mule (a skill it does not author is never stamped, and would pass vacuously)");
            Assert.IsTrue(creatureSkill.IsUsable, $"{skill} must be usable so its attribute formula counts");
            Assert.AreEqual(creatureSkill.Base, creatureSkill.Current, $"{skill}: with no buffs Current is the base");
            return creatureSkill.Current;
        }

        // ---- the per-skill ceiling, directly ---------------------------------------------------------------------------------------

        [TestMethod]
        public void StampSkill_holds_a_skill_the_attribute_formula_exceeds_at_the_column_and_clears_the_ceiling_when_the_restamp_no_longer_needs_it()
        {
            var mule = Mule(MuleArchetype.Melee);
            mule.ApplyLevel(MuleLevelCurve.MaxLevel);

            var column = MuleLevelCurve.PhysicalRow(MuleArchetype.Melee, MuleLevelCurve.MaxLevel).Attack;
            var skill = mule.GetCreatureSkill(Skill.LightWeapons, false);

            // positive control: at the top level the attributes alone are above the column, so the ceiling is what holds the skill there
            Assert.IsTrue(AttributeFormulaOf(mule, skill) + skill.Ranks > column, "fixture: the formula exceeds the column at the ceiling level");
            Assert.AreEqual((uint)column, mule.DefenseSkillCeilings[Skill.LightWeapons]);
            Assert.AreEqual((uint)column, Effective(mule, Skill.LightWeapons));
            Assert.AreEqual(0u, skill.InitLevel, "the formula already exceeds the value: nothing is added");

            // the same mule restamped at a low level: the formula is below the column again, so no ceiling is left behind
            mule.ApplyLevel(10);

            Assert.IsFalse(mule.DefenseSkillCeilings?.ContainsKey(Skill.LightWeapons) ?? false, "a ceiling the new level does not need is cleared");
            Assert.AreEqual((uint)MuleLevelCurve.PhysicalRow(MuleArchetype.Melee, 10).Attack, Effective(mule, Skill.LightWeapons));
        }

        [TestMethod]
        public void A_saturated_health_row_with_a_positive_health_enchantment_still_restamps()
        {
            // the (int) casts this replaces wrapped: an enchanted maximum above int.MaxValue became a huge negative bonus
            var bonus = FightingMule.HealthBonusOf(2_500_000_000u, int.MaxValue);

            Assert.AreEqual(352_516_353L, bonus);
            Assert.AreEqual(2_999_999_900L, FightingMule.HealthBonusOf(3_000_000_000u, 100u), "a bonus no int cast can hold");
            Assert.AreEqual(int.MaxValue, FightingMule.StampedMaxHealth(int.MaxValue, bonus), "held at int.MaxValue, not skipped");
            Assert.AreEqual(1_000_100, FightingMule.StampedMaxHealth(1_000_000, 100L));
            Assert.AreEqual(0, FightingMule.StampedMaxHealth(1_000, -5_000L), "a debuff that cancels the whole maximum skips the restamp");
            Assert.AreEqual(-100L, FightingMule.HealthBonusOf(900u, 1000u));

            var apply = ThreadDungeons.PooledLootSourceText.MethodBody(ThreadDungeons.PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/FightingMule.cs"), "internal void ApplyLevel(int level)");
            StringAssert.Matches(apply, new Regex(@"StampedMaxHealth\(row\.MaxHealth,\s*EnchantmentHealthBonus\(\)\)"));

            var source = ThreadDungeons.PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/FightingMule.cs");
            StringAssert.Matches(source, new Regex(@"long EnchantmentHealthBonus\(\)\s*=>\s*HealthBonusOf\(Health\.MaxValue,\s*Health\.GetMaxValue\(false\)\)"));
        }

        // ---- 1. the effective value is the curve column --------------------------------------------------------------------------

        [TestMethod]
        public void A_stamped_mules_effective_skills_equal_the_curve_columns_for_every_authored_skill_at_every_archetype_and_level()
        {
            foreach (var archetype in All)
            {
                var mule = Mule(archetype);

                foreach (var level in new[] { 1, 2, 10, 25, 50, 75, 100, 150, 200, 300, 500, 1000, MuleLevelCurve.MaxLevel })
                {
                    mule.ApplyLevel(level);
                    var row = MuleLevelCurve.Row(archetype, level);
                    var where = $"{archetype} L{level}";

                    // positive control: the attribute formula really contributes for every skill the stamp writes, so the
                    // subtraction is exercised (a missing formula would leave InitLevel equal to the column and pass vacuously)
                    if (level >= 10)
                    {
                        var skillsWritten = new List<Skill> { Skill.MeleeDefense, Skill.MissileDefense, Skill.MagicDefense };
                        skillsWritten.AddRange(archetype.CastsSpells() ? FightingMuleWeenie.MagicSchools : Array.Empty<Skill>());

                        if (AttackSkillOf(archetype, level) is { } writtenAttack)
                            skillsWritten.Add(writtenAttack.Skill);

                        foreach (var written in skillsWritten)
                        {
                            var cs = mule.GetCreatureSkill(written, false);
                            Assert.IsTrue(AttributeFormulaOf(mule, cs) > 0, $"{where} {written}: its attribute formula is registered and non-zero");
                            Assert.IsTrue(cs.InitLevel < cs.Base, $"{where} {written}: InitLevel is the column less the formula");
                        }
                    }

                    Assert.AreEqual((uint)row.MeleeDefense, Effective(mule, Skill.MeleeDefense), where + " MeleeDefense");
                    Assert.AreEqual((uint)row.MissileDefense, Effective(mule, Skill.MissileDefense), where + " MissileDefense");
                    Assert.AreEqual((uint)row.MagicDefense, Effective(mule, Skill.MagicDefense), where + " MagicDefense");

                    var attack = AttackSkillOf(archetype, level);

                    if (attack.HasValue)
                        Assert.AreEqual((uint)attack.Value.Expected, Effective(mule, attack.Value.Skill), where + " " + attack.Value.Skill);

                    if (archetype.CastsSpells())
                    {
                        foreach (var school in FightingMuleWeenie.MagicSchools)
                            Assert.AreEqual((uint)row.MagicSkill, Effective(mule, school), where + " " + school);
                    }
                }
            }
        }

        [TestMethod]
        public void InitLevelFor_subtracts_the_formula_and_the_ranks_and_never_goes_below_zero()
        {
            Assert.AreEqual(300u, FightingMule.InitLevelFor(400, 100, 0));
            Assert.AreEqual(290u, FightingMule.InitLevelFor(400, 100, 10));
            Assert.AreEqual(0u, FightingMule.InitLevelFor(50, 100, 0), "a formula above the value leaves InitLevel at 0, never a wrapped uint");
            Assert.AreEqual(0u, FightingMule.InitLevelFor(100, 100, 0));
        }

        // ---- 2. a restamp does not compound --------------------------------------------------------------------------------------

        [TestMethod]
        public void Restamping_a_mule_to_the_same_level_changes_nothing_and_going_down_lands_on_the_lower_row()
        {
            foreach (var archetype in All)
            {
                var mule = Mule(archetype);
                mule.ApplyLevel(100);
                var first = Snapshot(mule);
                mule.ApplyLevel(100);
                CollectionAssert.AreEqual(first, Snapshot(mule), archetype + ": the second stamp is the first");

                mule.ApplyLevel(10);
                var fresh = Mule(archetype);
                fresh.ApplyLevel(10);
                CollectionAssert.AreEqual(Snapshot(fresh), Snapshot(mule), archetype + ": 100 then 10 equals a fresh 10");
            }
        }

        private static uint[] Snapshot(FightingMule mule) =>
            new[] { Skill.MeleeDefense, Skill.MissileDefense, Skill.MagicDefense, Skill.LightWeapons, Skill.MissileWeapons, Skill.WarMagic, Skill.LifeMagic, Skill.VoidMagic }
                .Select(s => mule.GetCreatureSkill(s, false)?.Current ?? 0u).ToArray();

        // ---- 3. the table: parity, shape ----------------------------------------------------------------------------------------

        [TestMethod]
        public void The_committed_table_carries_the_missile_parity_attack_at_every_level()
        {
            for (var level = 1; level <= MuleLevelCurve.MaxLevel; level++)
            {
                var expected = MuleLevelCurve.MissileDefenseRef(level) + MuleLevelCurve.MeleeMargin(level);
                Assert.AreEqual(expected, MuleLevelCurve.Row(MuleArchetype.Missile, level).Attack, $"Missile.Attack at L{level} = MissileDefenseRef + (Melee.Attack - MeleeDefenseRef)");
            }
        }

        [TestMethod]
        public void The_reference_defences_are_the_median_over_the_three_archetype_rows()
        {
            foreach (var level in new[] { 1, 10, 50, 100, 159, 200, 300, 1445 })
            {
                var melee = new[] { MuleArchetype.Melee, MuleArchetype.Missile, MuleArchetype.Caster }.Select(a => MuleLevelCurve.Row(a, level).MeleeDefense).OrderBy(x => x).ToArray();
                var missile = new[] { MuleArchetype.Melee, MuleArchetype.Missile, MuleArchetype.Caster }.Select(a => MuleLevelCurve.Row(a, level).MissileDefense).OrderBy(x => x).ToArray();

                Assert.AreEqual(melee[1], MuleLevelCurve.MeleeDefenseRef(level), $"L{level} melee");
                Assert.AreEqual(missile[1], MuleLevelCurve.MissileDefenseRef(level), $"L{level} missile");
            }

            // the hand-traced level-100 numbers from the brief: 416 / 417 / 407 and 459 / 468 / 445
            Assert.AreEqual(416, MuleLevelCurve.MeleeDefenseRef(100));
            Assert.AreEqual(459, MuleLevelCurve.MissileDefenseRef(100));
            Assert.AreEqual(-19, MuleLevelCurve.MeleeMargin(100), "the melee baseline itself falls 19 short of the median melee defence at L100");
            Assert.AreEqual(440, MuleLevelCurve.Row(MuleArchetype.Missile, 100).Attack);
        }

        [TestMethod]
        public void The_regenerated_table_parses_with_the_same_level_count_for_every_archetype()
        {
            var text = File.ReadAllText(TsvPath());
            var parsed = MuleLevelCurve.Parse(text);

            foreach (var archetype in MuleArchetypeExtensions.TableArchetypes)
                Assert.AreEqual(1445, parsed[archetype].Length, archetype.ToString());

            Assert.AreEqual(MuleLevelCurve.MaxLevel, parsed[MuleArchetype.Missile].Length);
            StringAssert.Contains(text, "accuracy parity", "the header records that the Missile Attack is not a measured median");
            StringAssert.Contains(text, "MuleLevelCurve.PhysicalRow", "and names the rule for the MissileCaster: it reads the Missile row");
            Assert.IsFalse(text.Contains("MissileCasterAttack"), "the retired stamp-time helper is gone from the header");
        }

        private static string TsvPath()
        {
            var dir = AppContext.BaseDirectory;

            while (dir != null)
            {
                var candidate = Path.Combine(dir, "Source", "ACE.Server", "Entity", "AccountVault", "mule-level-curve.tsv");

                if (File.Exists(candidate))
                    return candidate;

                dir = Path.GetDirectoryName(dir);
            }

            throw new FileNotFoundException("mule-level-curve.tsv was not found by walking up from " + AppContext.BaseDirectory);
        }

        // ---- 4. the parity property, through real stamped mules and the live hit-chance function ----------------------------------

        [TestMethod]
        public void A_missile_mules_hit_chance_on_a_median_mules_missile_defence_equals_a_melee_mules_on_its_melee_defence()
        {
            var melee = Mule(MuleArchetype.Melee);
            var missile = Mule(MuleArchetype.Missile);
            var caster = Mule(MuleArchetype.Caster);
            var levels = Enumerable.Range(0, 145).Select(i => 1 + i * 10).Append(MuleLevelCurve.MaxLevel).ToArray();
            var worst = 0.0;

            foreach (var level in levels)
            {
                foreach (var m in new[] { melee, missile, caster })
                    m.ApplyLevel(level);

                // the median mule's defences, read off the three stamped mules
                var medianMeleeDefence = Median(Effective(melee, Skill.MeleeDefense), Effective(missile, Skill.MeleeDefense), Effective(caster, Skill.MeleeDefense));
                var medianMissileDefence = Median(Effective(melee, Skill.MissileDefense), Effective(missile, Skill.MissileDefense), Effective(caster, Skill.MissileDefense));

                var meleeChance = SkillCheck.GetSkillChance(Effective(melee, Skill.LightWeapons), medianMeleeDefence);
                var missileChance = SkillCheck.GetSkillChance(Effective(missile, Skill.MissileWeapons), medianMissileDefence);

                worst = Math.Max(worst, Math.Abs(meleeChance - missileChance));
                Assert.AreEqual(meleeChance, missileChance, 0.01, $"L{level}: melee {meleeChance:P1} vs missile {missileChance:P1}");
            }

            Console.WriteLine($"worst melee-vs-missile hit chance gap over {levels.Length} levels: {worst:P3}");
        }

        [TestMethod]
        public void A_MissileCaster_shoots_with_the_Missile_rows_parity_attack_and_the_same_hit_chance_as_a_Missile_mule()
        {
            var missile = Mule(MuleArchetype.Missile);
            var missileCaster = Mule(MuleArchetype.MissileCaster);

            foreach (var level in Enumerable.Range(0, 145).Select(i => 1 + i * 10).Append(MuleLevelCurve.MaxLevel))
            {
                missile.ApplyLevel(level);
                missileCaster.ApplyLevel(level);

                var missileRef = MuleLevelCurve.MissileDefenseRef(level);
                var shot = (int)Effective(missileCaster, Skill.MissileWeapons);

                Assert.AreEqual(MuleLevelCurve.Row(MuleArchetype.Missile, level).Attack, shot, $"L{level}: the Missile row's Attack, not the Caster row's");
                Assert.AreEqual(Effective(missile, Skill.MissileWeapons), (uint)shot, $"L{level}: the same skill as a Missile mule");
                Assert.AreEqual(MuleLevelCurve.MeleeMargin(level), shot - missileRef, $"L{level}: the melee margin over the reference missile defence");
                Assert.AreEqual(SkillCheck.GetSkillChance(MuleLevelCurve.Row(MuleArchetype.Melee, level).Attack, MuleLevelCurve.MeleeDefenseRef(level)),
                    SkillCheck.GetSkillChance((uint)shot, (uint)missileRef), 0.01, $"L{level} hit chance");
            }
        }

        [TestMethod]
        public void The_MissileCaster_stamp_helpers_are_gone_and_the_physical_row_replaces_them()
        {
            var methods = typeof(MuleLevelCurve).GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic
                | System.Reflection.BindingFlags.Static).Select(m => m.Name).ToList();

            CollectionAssert.DoesNotContain(methods, "MissileCasterAttack");
            CollectionAssert.DoesNotContain(methods, "AttackOf");
            CollectionAssert.Contains(methods, "PhysicalRow");
        }

        // ---- 5. the wiring: the stamp reads the helper ---------------------------------------------------------------------------

        [TestMethod]
        public void ApplyLevel_call_sites_stamp_the_attack_skills_and_damage_from_the_physical_row()
        {
            var text = ThreadDungeons.PooledLootSourceText.MethodBody(
                ThreadDungeons.PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/FightingMule.cs"), "internal void ApplyLevel(int level)");

            var regex = (string pattern) => new System.Text.RegularExpressions.Regex(pattern);

            StringAssert.Matches(text, regex(@"var physical = MuleLevelCurve\.PhysicalRow\(Archetype \?\? MuleArchetype\.Melee,\s*MuleLevel\);"));
            StringAssert.Matches(text, regex(@"var attackRow = row with \{\s*Attack = physical\.Attack,\s*DamageVal = physical\.DamageVal,\s*DamageVariance = physical\.DamageVariance\s*\};"));
            StringAssert.Matches(text, regex(@"StampSkill\(Skill\.MissileWeapons,\s*attackRow\.Attack\)"));
            StringAssert.Matches(text, regex(@"StampMissileDamage\(attackRow\)"));
            StringAssert.Matches(text, regex(@"StampSkill\(Skill\.LightWeapons,\s*attackRow\.Attack\)"));
            StringAssert.Matches(text, regex(@"MeleeHitDamage\(attackRow\)"));
            StringAssert.Matches(text, regex(@"StampBodyParts\(attackRow,\s*damageVal\)"));

            // the spells and the body stay on the Caster row: nothing but the attack reads attackRow
            StringAssert.Matches(text, regex(@"StampSkill\(school,\s*row\.MagicSkill\)"));
            StringAssert.Matches(text, regex(@"StampSpellTier\(row\)"));
            StringAssert.Matches(text, regex(@"StampAttribute\(PropertyAttribute\.Strength,\s*row\.Strength\)"));
        }

        [TestMethod]
        [TestCategory("Probe")]
        public void Probe_the_registered_formulas_match_the_live_dat()
        {
            var candidates = new[] { Environment.GetEnvironmentVariable("ACE_DAT_PATH"), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "ace-dats") };
            var datDir = candidates.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c) && File.Exists(Path.Combine(c, "client_portal.dat")));

            if (datDir == null)
                Assert.Inconclusive("Skipped: client_portal.dat not found; set ACE_DAT_PATH.");

            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);

            if (ACE.DatLoader.DatManager.PortalDat == null)
                ACE.DatLoader.DatManager.Initialize(datDir, true, false);

            var dat = ACE.DatLoader.DatManager.PortalDat.SkillTable.SkillBaseHash;

            foreach (var (skill, attr1, attr2, divisor) in DatFormulas)
            {
                var f = dat[(uint)skill].Formula;
                Console.WriteLine($"{skill}: dat X={f.X} attr1={(PropertyAttribute)f.Attr1} attr2={(PropertyAttribute)f.Attr2} Z={f.Z}");
                Assert.AreEqual(1u, f.X, skill.ToString());
                Assert.AreEqual((uint)attr1, f.Attr1, skill + " attr1");
                Assert.AreEqual((uint)attr2, f.Attr2, skill + " attr2");
                Assert.AreEqual(divisor, f.Z, skill + " divisor");
            }

            Assert.Inconclusive("Probe: the registered formulas equal the dat's; reports, never gates.");
        }

        // ---- 6. the report: before/after table (a Probe, run by name) ------------------------------------------------------------

        [TestMethod]
        [TestCategory("Probe")]
        public void Probe_prints_the_effective_attack_and_hit_chances_per_archetype()
        {
            var melee = Mule(MuleArchetype.Melee);
            var missile = Mule(MuleArchetype.Missile);
            var caster = Mule(MuleArchetype.Caster);
            var meleeCaster = Mule(MuleArchetype.MeleeCaster);
            var missileCaster = Mule(MuleArchetype.MissileCaster);
            var all = new[] { melee, missile, caster, meleeCaster, missileCaster };
            var sb = new StringBuilder();

            sb.AppendLine("AFTER archetype level effAttack skill medianDef hitChance spellMagicSkill medianMagicDef landChance");

            foreach (var level in new[] { 10, 50, 100, 200, 300 })
            {
                foreach (var m in all)
                    m.ApplyLevel(level);

                var trio = new[] { melee, missile, caster };
                var medMelee = Median(trio.Select(m => Effective(m, Skill.MeleeDefense)).ToArray());
                var medMissile = Median(trio.Select(m => Effective(m, Skill.MissileDefense)).ToArray());
                var medMagic = Median(trio.Select(m => Effective(m, Skill.MagicDefense)).ToArray());

                foreach (var archetype in All)
                {
                    var mule = all[Array.IndexOf(All, archetype)];
                    var attack = AttackOf(archetype, mule);
                    var defence = attack.Skill == Skill.MissileWeapons ? medMissile : medMelee;
                    var hit = attack.Skill == null ? "-" : $"{SkillCheck.GetSkillChance(attack.Value, defence):P1}";
                    var magic = archetype.CastsSpells() ? Effective(mule, Skill.WarMagic) : 0u;
                    var land = archetype.CastsSpells() ? $"{SkillCheck.GetSkillChance(magic, medMagic):P1}" : "-";

                    sb.AppendLine($"AFTER {archetype} L{level} attack={(attack.Skill == null ? "-" : attack.Value.ToString())} ({attack.Skill}) vsDef={(attack.Skill == null ? "-" : defence.ToString())} hit={hit} magic={(archetype.CastsSpells() ? magic.ToString() : "-")} vsMagicDef={medMagic} land={land}");
                }
            }

            Console.WriteLine(sb.ToString());
            Assert.Inconclusive("Probe: reports measurements, asserts nothing.");
        }

        private static (Skill? Skill, uint Value) AttackOf(MuleArchetype archetype, FightingMule mule)
        {
            if (archetype == MuleArchetype.Caster)
                return (null, 0);

            var skill = archetype.FightsMissile() ? Skill.MissileWeapons : Skill.LightWeapons;
            return (skill, Effective(mule, skill));
        }

        private static uint Median(params uint[] values) => values.OrderBy(v => v).ElementAt(values.Length / 2);
    }
}
