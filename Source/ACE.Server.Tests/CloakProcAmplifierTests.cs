using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.DatLoader;
using ACE.DatLoader.Entity;
using ACE.DatLoader.FileTypes;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity;
using ACE.Server.Pvp.Rules;
using ACE.Server.Tests.KnotLoot;
using ACE.Server.WorldObjects;

using DbSpell = ACE.Database.Models.World.Spell;

namespace ACE.Server.Tests
{
    /// <summary>
    /// CLOAK MANTLE Proc Amplifier: a cloak carrying PropertyFloat.CloakProcAmplifier multiplies its existing proc's
    /// magnitude. Covers the flat damage reduction (Cloak.GetDamageReductionAmount), the self-buff / Shroud
    /// StatModValue (Cloak.ProcStatModValue and its refresh), the longer duration of a multiplicative proc
    /// (Cloak.ProcDurationFactor, driven through the real EnchantmentManager), and pins the war/void projectile hook by
    /// source scan.
    /// </summary>
    [TestClass]
    public class CloakProcAmplifierTests
    {
        private const uint CloakedInSkill = (uint)SpellId.CloakAllSkill;

        private Func<PvpRuleDials> savedDialSource;
        private Func<Player, Player, bool> savedArenaScope;

        // a Player caster's class-ability lookup (Malediction, in the enchantment build) reads this key; Cleanup leaves
        // its shipped default behind
        private const string ClassAbilitiesKey = "class_abilities_enabled";

        [TestInitialize]
        public void Setup()
        {
            savedDialSource = PvpRuleTunables.DialSource;
            savedArenaScope = PvpClassifier.ArenaScopeSource;
        }

        [TestCleanup]
        public void Cleanup()
        {
            PvpRuleTunables.DialSource = savedDialSource;
            PvpClassifier.ArenaScopeSource = savedArenaScope;
            ACE.Server.Managers.PropertyManager.ModifyBool(ClassAbilitiesKey, true);
        }

        private static WorldObject Cloak(double? amplifier, int? reductionStamp = null, uint procSpell = CloakedInSkill, double? procStamp = null)
        {
            var cloak = UpgradedCloakTestItems.Item(cloak: true);
            cloak.ProcSpell = procSpell;

            if (amplifier != null)
                cloak.SetProperty(PropertyFloat.CloakProcAmplifier, amplifier.Value);

            if (reductionStamp != null)
                cloak.SetProperty(PropertyInt.CloakDamageReductionAmount, reductionStamp.Value);

            if (procStamp != null)
                cloak.SetProperty(PropertyFloat.CloakProcStatModValue, procStamp.Value);

            return cloak;
        }

        private static Creature WearerOf(WorldObject cloak)
        {
            var wearer = TestCreatures.CreateDefender();
            wearer.EquippedObjects[cloak.Guid] = cloak;
            return wearer;
        }

        [TestMethod]
        public void DamageReduction_Amplified_Pve()
        {
            var wearer = WearerOf(Cloak(0.25));

            Assert.AreEqual(250, ACE.Server.Entity.Cloak.GetDamageReductionAmount(TestCreatures.CreateAttacker(), wearer), "200 x 1.25");
        }

        [TestMethod]
        public void DamageReduction_NoAmplifier_IsRetail()
        {
            var wearer = WearerOf(Cloak(null));

            Assert.AreEqual(200, ACE.Server.Entity.Cloak.GetDamageReductionAmount(TestCreatures.CreateAttacker(), wearer));
        }

        [TestMethod]
        public void DamageReduction_KnotStampStacks()
        {
            var wearer = WearerOf(Cloak(0.25, reductionStamp: 400));

            Assert.AreEqual(500, ACE.Server.Entity.Cloak.GetDamageReductionAmount(TestCreatures.CreateAttacker(), wearer), "400 x 1.25");
        }

        [TestMethod]
        public void DamageReduction_PvpSource_Unamplified()
        {
            // PvP rules master switch off: a PvP pair passes the base straight through, so the explicit pvp gate is
            // the only thing keeping the amplifier out of the result.
            var off = PvpRuleTunables.Defaults with { Enabled = false };
            PvpRuleTunables.DialSource = () => off;
            PvpClassifier.ArenaScopeSource = (x, y) => false;

            var amplified = PvpWearer(Cloak(0.25));
            var plain = PvpWearer(Cloak(null));

            var source = ACE.Server.Tests.Pvp.PvpTemplatePlayerTests.SeededPlayer();

            Assert.IsTrue(PvpClassifier.IsPvp(source, amplified), "control: the pair classifies as PvP");

            var withAmp = ACE.Server.Entity.Cloak.GetDamageReductionAmount(source, amplified);
            var without = ACE.Server.Entity.Cloak.GetDamageReductionAmount(source, plain);

            Assert.AreEqual(without, withAmp, "the amplifier does not reach a PvP hit");
            Assert.AreEqual(200, withAmp, "control: the base passed through the switched-off path unchanged");
        }

        private static Player PvpWearer(WorldObject cloak)
        {
            var player = ACE.Server.Tests.Pvp.PvpTemplatePlayerTests.SeededPlayer();
            player.EquippedObjects[cloak.Guid] = cloak;
            return player;
        }

        [TestMethod]
        public void ProcStatMod_CloakedInSkill_Amplified()
            => Assert.AreEqual(25f, ACE.Server.Entity.Cloak.ProcStatModValue(Cloak(0.25), CloakedInSkill, 20f));

        [TestMethod]
        public void ProcStatMod_StampedAndAmplified_Multiplies()
            => Assert.AreEqual(50f, ACE.Server.Entity.Cloak.ProcStatModValue(Cloak(0.25, procStamp: 40), CloakedInSkill, 20f), "40 x 1.25");

        [TestMethod]
        public void ProcStatMod_NoAmplifier_Unchanged()
            => Assert.AreEqual(20f, ACE.Server.Entity.Cloak.ProcStatModValue(Cloak(null), CloakedInSkill, 20f));

        [TestMethod]
        public void Refresh_CloakedInSkill_KeepsAmplified()
        {
            var cloak = Cloak(0.25);

            Assert.AreEqual(25f, ACE.Server.Entity.Cloak.RefreshedProcStatModValue(cloak, CloakedInSkill, 25f, 20f), "refresh of +20 base on a 0.25 cloak is 25");
            Assert.AreEqual(25f, ACE.Server.Entity.Cloak.RefreshedProcStatModValue(cloak, CloakedInSkill, 20f, 20f), "an unamplified existing entry rises to 25");

            // feed the refreshed result back in as the existing value: it must stay 25, never compound
            var refreshed = ACE.Server.Entity.Cloak.RefreshedProcStatModValue(cloak, CloakedInSkill, 20f, 20f);
            Assert.AreEqual(25f, ACE.Server.Entity.Cloak.RefreshedProcStatModValue(cloak, CloakedInSkill, refreshed, 20f), "a second refresh does not compound");
        }

        [TestMethod]
        public void ProcStatMod_Shroud_PvpTarget_Unamplified()
        {
            var shroud = (uint)SpellId.CloakMagicDLower;
            var cloak = Cloak(0.25, procSpell: shroud);

            Assert.AreEqual(30f, ACE.Server.Entity.Cloak.ProcStatModValue(cloak, shroud, 30f, pvp: true), "a Shroud landing on another player");
            Assert.AreEqual(37.5f, ACE.Server.Entity.Cloak.ProcStatModValue(cloak, shroud, 30f, pvp: false), "control: the same cloak amplifies in PvE");

            // the real Shroud is MULTIPLICATIVE: PvP still gets factor 1, so the value is untouched
            Assert.AreEqual(0.5f, ACE.Server.Entity.Cloak.ProcStatModValue(Cloak(1.0, procSpell: shroud), shroud, 0.5f, pvp: true, statModType: ShroudType));
        }

        // Shroud of Darkness (SpellId.CloakMagicDLower, 5754-5756): a 0.5 multiplicative skill debuff
        private const EnchantmentTypeFlags ShroudType = EnchantmentTypeFlags.Multiplicative | EnchantmentTypeFlags.Skill;

        [TestMethod]
        public void ProcStatMod_MultiplicativeShroud_KeepsTheSpellsValueAtAnyAmplifier()
        {
            var shroud = (uint)SpellId.CloakMagicDLower;

            foreach (var amp in new[] { 0.5, 1.0, 2.0, 5.0 })
                Assert.AreEqual(0.5f, ACE.Server.Entity.Cloak.ProcStatModValue(Cloak(amp, procSpell: shroud), shroud, 0.5f, statModType: ShroudType), $"amp {amp}");

            Assert.AreEqual(3f, ACE.Server.Entity.Cloak.ProcStatModValue(Cloak(1.0, procSpell: shroud), shroud, 3f, statModType: EnchantmentTypeFlags.Multiplicative), "a multiplicative value above 1 too");

            // control: the additive rule applied to the same 0.5 gives 1.0, so the stat-mod type is what holds it
            Assert.AreEqual(1.0f, ACE.Server.Entity.Cloak.ProcStatModValue(Cloak(1.0, procSpell: shroud), shroud, 0.5f), 1e-6f, "no stat-mod type passed = additive rule");
        }

        [TestMethod]
        public void ProcDurationFactor_OnlyACloaksOwnMultiplicativeProc_InPve()
        {
            var shroud = (uint)SpellId.CloakMagicDLower;
            var cloak = Cloak(0.5, procSpell: shroud);

            Assert.AreEqual(1.5, ACE.Server.Entity.Cloak.ProcDurationFactor(cloak, shroud, false, ShroudType), 1e-9);
            Assert.AreEqual(2.0, ACE.Server.Entity.Cloak.ProcDurationFactor(Cloak(1.0, procSpell: shroud), shroud, false, ShroudType), 1e-9);

            Assert.AreEqual(1.0, ACE.Server.Entity.Cloak.ProcDurationFactor(cloak, shroud, true, ShroudType), "PvP");
            Assert.AreEqual(1.0, ACE.Server.Entity.Cloak.ProcDurationFactor(cloak, shroud, false, EnchantmentTypeFlags.Skill), "additive");
            Assert.AreEqual(1.0, ACE.Server.Entity.Cloak.ProcDurationFactor(cloak, (uint)SpellId.CloakMeleeDLower, false, ShroudType), "not this cloak's ProcSpell");
            Assert.AreEqual(1.0, ACE.Server.Entity.Cloak.ProcDurationFactor(Cloak(null, procSpell: shroud), shroud, false, ShroudType), "no amplifier");
            Assert.AreEqual(1.0, ACE.Server.Entity.Cloak.ProcDurationFactor(null, shroud, false, ShroudType), "no item");
            Assert.AreEqual(1.0, ACE.Server.Entity.Cloak.ProcDurationFactor(NonCloak(shroud, 0.5), shroud, false, ShroudType), "not a cloak");
        }

        private static WorldObject NonCloak(uint procSpell, double amplifier)
        {
            var item = UpgradedCloakTestItems.Item(cloak: false);
            item.ProcSpell = procSpell;
            item.SetProperty(PropertyFloat.CloakProcAmplifier, amplifier);
            return item;
        }

        // ---- what the target actually receives: the real EnchantmentManager, both duration sites ----------------

        [TestMethod]
        public void Shroud_ProcLandsAtSpellStrength_AndLastsLonger()
        {
            WithSpell(ShroudSpell(), spell =>
            {
                foreach (var (amp, seconds) in new[] { (0.5, 30.0), (1.0, 40.0), (2.0, 60.0) })
                {
                    var wearer = TestCreatures.CreateDefender();
                    var target = TestCreatures.CreateDefender();

                    // the path a landing Shroud projectile takes (SpellProjectile.OnCollideObject)
                    wearer.CreateEnchantment(target, wearer, Cloak(amp, procSpell: spell.Id), spell, false, true);

                    var entry = Only(target, spell);
                    Assert.AreEqual(0.5f, entry.StatModValue, $"amp {amp}");
                    Assert.AreEqual(seconds, entry.Duration, 1e-9, $"amp {amp}");
                }
            });
        }

        [TestMethod]
        public void Shroud_Refresh_SetsTheAmplifiedDurationOnce()
        {
            WithSpell(ShroudSpell(), spell =>
            {
                var wearer = TestCreatures.CreateDefender();
                var target = TestCreatures.CreateDefender();
                var cloak = Cloak(1.0, procSpell: spell.Id);

                wearer.CreateEnchantment(target, wearer, cloak, spell, false, true);
                Only(target, spell).StartTime = -30;   // 30 of the 40 seconds have passed

                for (var i = 0; i < 3; i++)
                {
                    wearer.CreateEnchantment(target, wearer, cloak, spell, false, true);

                    var entry = Only(target, spell);
                    Assert.AreEqual(0.0, entry.StartTime, $"refresh {i}: restarted");
                    Assert.AreEqual(40.0, entry.Duration, 1e-9, $"refresh {i}: amplified once, never compounded");
                    Assert.AreEqual(0.5f, entry.StatModValue, $"refresh {i}");
                }
            });
        }

        [TestMethod]
        public void Shroud_Refresh_DoesNotKeepADeeperValue()
        {
            WithSpell(ShroudSpell(), spell =>
            {
                var wearer = TestCreatures.CreateDefender();
                var target = TestCreatures.CreateDefender();
                var cloak = Cloak(1.0, procSpell: spell.Id);

                wearer.CreateEnchantment(target, wearer, cloak, spell, false, true);
                Only(target, spell).StatModValue = 0.25f;   // as the v ^ factor rule left it

                wearer.CreateEnchantment(target, wearer, cloak, spell, false, true);

                Assert.AreEqual(0.5f, Only(target, spell).StatModValue);
            });
        }

        [TestMethod]
        public void Shroud_PvpPair_KeepsSpellStrengthAndDuration_OnBuildAndRefresh()
        {
            PvpClassifier.ArenaScopeSource = (x, y) => false;

            // the seeded players carry no quest registry, so keep the class-ability lookup from reading one
            ACE.Server.Managers.PropertyManager.ModifyBool(ClassAbilitiesKey, false);

            WithSpell(ShroudSpell(), spell =>
            {
                var wearer = ACE.Server.Tests.Pvp.PvpTemplatePlayerTests.SeededPlayer();
                var target = ACE.Server.Tests.Pvp.PvpTemplatePlayerTests.SeededPlayer();
                var cloak = Cloak(1.0, procSpell: spell.Id);

                Assert.IsTrue(PvpClassifier.IsPvp(wearer, target), "control: the pair classifies as PvP");

                var built = target.EnchantmentManager.Add(spell, wearer, cloak).Enchantment;
                Assert.AreEqual(0.5f, built.StatModValue);
                Assert.AreEqual(20.0, built.Duration, 1e-9);

                Only(target, spell).StartTime = -15;
                target.EnchantmentManager.Add(spell, wearer, cloak);

                var refreshed = Only(target, spell);
                Assert.AreEqual(0.0, refreshed.StartTime);
                Assert.AreEqual(20.0, refreshed.Duration, 1e-9);
            });
        }

        [TestMethod]
        public void Shroud_FromAnythingButTheCloaksOwnProc_KeepsItsDuration()
        {
            WithSpell(ShroudSpell(), spell =>
            {
                var sources = new (string Name, WorldObject Item)[]
                {
                    ("no item at all", null),
                    ("a non-cloak with the same ProcSpell and an amplifier", NonCloak(spell.Id, 1.0)),
                    ("an amplified cloak whose ProcSpell is another Shroud", Cloak(1.0, procSpell: (uint)SpellId.CloakMeleeDLower)),
                };

                foreach (var source in sources)
                {
                    var wearer = TestCreatures.CreateDefender();
                    var target = TestCreatures.CreateDefender();

                    var built = target.EnchantmentManager.Add(spell, wearer, source.Item).Enchantment;
                    Assert.AreEqual(20.0, built.Duration, 1e-9, "build: " + source.Name);

                    Only(target, spell).StartTime = -15;
                    target.EnchantmentManager.Add(spell, wearer, source.Item);
                    Assert.AreEqual(20.0, Only(target, spell).Duration, 1e-9, "refresh: " + source.Name);
                }
            });
        }

        [TestMethod]
        public void CloakedInSkill_Additive_IsStrongerAndKeepsItsDuration()
        {
            var additive = FakeSpell(CloakedInSkill, EnchantmentTypeFlags.Skill | EnchantmentTypeFlags.Additive, 20f);

            WithSpell(additive, spell =>
            {
                var wearer = TestCreatures.CreateDefender();
                var cloak = Cloak(1.0);

                var built = wearer.EnchantmentManager.Add(spell, wearer, cloak).Enchantment;
                Assert.AreEqual(40f, built.StatModValue);
                Assert.AreEqual(20.0, built.Duration, 1e-9);

                Only(wearer, spell).StartTime = -15;
                wearer.EnchantmentManager.Add(spell, wearer, cloak);

                var refreshed = Only(wearer, spell);
                Assert.AreEqual(40f, refreshed.StatModValue);
                Assert.AreEqual(20.0, refreshed.Duration, 1e-9);
            });
        }

        private static PropertiesEnchantmentRegistry Only(WorldObject target, Spell spell)
            => target.Biota.PropertiesEnchantmentRegistry.Single(e => e.SpellId == (int)spell.Id);

        /// <summary>Shroud of Darkness (Magic) as the dat and world database ship it: 0.5 multiplicative, 20 s.</summary>
        private static Spell ShroudSpell()
            => FakeSpell((uint)SpellId.CloakMagicDLower, ShroudType | EnchantmentTypeFlags.SingleStat, 0.5f);

        private static Spell FakeSpell(uint id, EnchantmentTypeFlags type, float value)
        {
            var spellBase = (SpellBase)RuntimeHelpers.GetUninitializedObject(typeof(SpellBase));

            SetBackingField(spellBase, "Name", "Test Cloak Proc");
            SetBackingField(spellBase, "School", MagicSchool.CreatureEnchantment);
            SetBackingField(spellBase, "Category", (SpellCategory)id);
            SetBackingField(spellBase, "MetaSpellId", id);
            SetBackingField(spellBase, "MetaSpellType", SpellType.EnchantmentProjectile);
            SetBackingField(spellBase, "Power", 1u);

            var spell = (Spell)RuntimeHelpers.GetUninitializedObject(typeof(Spell));
            spell._spellBase = spellBase;
            spell._spell = new DbSpell { StatModType = (uint)type, StatModKey = (uint)Skill.MagicDefense, StatModVal = value, DotDuration = 20 };
            return spell;
        }

        /// <summary>
        /// A refresh builds the existing entry's Spell by id from the dat spell table, which this process has not loaded
        /// (CI has no dats). Stand in a table holding just this spell, and put back whatever was there.
        /// </summary>
        private static void WithSpell(Spell spell, Action<Spell> body)
        {
            var table = new SpellTable();
            table.Spells[spell.Id] = spell._spellBase;

            var stub = (PortalDatDatabase)RuntimeHelpers.GetUninitializedObject(typeof(PortalDatDatabase));
            SetBackingField(stub, "SpellTable", table);

            var portalDat = typeof(DatManager).GetProperty(nameof(DatManager.PortalDat), BindingFlags.Public | BindingFlags.Static);
            var previous = DatManager.PortalDat;
            portalDat.SetValue(null, stub);
            try
            {
                body(spell);
            }
            finally
            {
                portalDat.SetValue(null, previous);
            }
        }

        private static void SetBackingField(object target, string property, object value)
        {
            var field = target.GetType().GetField($"<{property}>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.IsNotNull(field, $"{target.GetType().Name}.<{property}>k__BackingField was not found by reflection");
            field.SetValue(target, value);
        }

        [TestMethod]
        public void ProcStatMod_AdditiveCloakedInSkill_AtOneHundredPercent_Doubles()
        {
            Assert.AreEqual(40f, ACE.Server.Entity.Cloak.ProcStatModValue(Cloak(1.0), CloakedInSkill, 20f, statModType: EnchantmentTypeFlags.Skill), "additive 20 x 2");
            Assert.AreEqual(60f, ACE.Server.Entity.Cloak.ProcStatModValue(Cloak(2.0), CloakedInSkill, 20f, statModType: EnchantmentTypeFlags.Skill), "additive 20 x 3");
        }

        [TestMethod]
        public void Refresh_UsesTheSameRuleAsBuild_NeverResetsNorDoubleApplies()
        {
            // additive (Cloaked in Skill): the refresh of a built 40 stays 40 whether it starts from 40 or from the raw 20
            var cloak = Cloak(1.0);
            Assert.AreEqual(40f, ACE.Server.Entity.Cloak.RefreshedProcStatModValue(cloak, CloakedInSkill, 40f, 20f, statModType: EnchantmentTypeFlags.Skill));
            Assert.AreEqual(40f, ACE.Server.Entity.Cloak.RefreshedProcStatModValue(cloak, CloakedInSkill, 20f, 20f, statModType: EnchantmentTypeFlags.Skill));

            // a Shroud (multiplicative) refresh goes back to the spell's value, never keeping a deeper one
            var shroud = (uint)SpellId.CloakMagicDLower;
            Assert.AreEqual(0.5f, ACE.Server.Entity.Cloak.RefreshedProcStatModValue(Cloak(2.0, procSpell: shroud), shroud, 0.125f, 0.5f, statModType: ShroudType));

            // control: a multiplicative spell that is not this cloak's proc keeps what it has
            Assert.AreEqual(0.125f, ACE.Server.Entity.Cloak.RefreshedProcStatModValue(Cloak(2.0), shroud, 0.125f, 0.5f, statModType: ShroudType));
        }

        [TestMethod]
        public void ProcStatMod_SelfBuff_PvpFalse_Amplified()
            => Assert.AreEqual(25f, ACE.Server.Entity.Cloak.ProcStatModValue(Cloak(0.25), CloakedInSkill, 20f, pvp: false), "a self-cast is never IsPvp, so it amplifies");

        [TestMethod]
        public void Refresh_PvpTarget_Unamplified()
            => Assert.AreEqual(20f, ACE.Server.Entity.Cloak.RefreshedProcStatModValue(Cloak(0.25), CloakedInSkill, 25f, 20f, pvp: true));

        [TestMethod]
        public void ProcStatMod_NotCloaksProcSpell_Unchanged()
        {
            var cloak = Cloak(0.25);

            Assert.AreEqual(10f, ACE.Server.Entity.Cloak.ProcStatModValue(cloak, 5697, 10f), "a spell that is not the cloak's ProcSpell");

            var amulet = UpgradedCloakTestItems.Item(cloak: false);
            amulet.ProcSpell = CloakedInSkill;
            amulet.SetProperty(PropertyFloat.CloakProcAmplifier, 0.25);

            Assert.IsFalse(ACE.Server.Entity.Cloak.IsCloak(amulet), "control: the fixture is not a cloak");
            Assert.AreEqual(20f, ACE.Server.Entity.Cloak.ProcStatModValue(amulet, CloakedInSkill, 20f), "a non-cloak carrying the property");
            Assert.AreEqual(20f, ACE.Server.Entity.Cloak.ProcStatModValue(null, CloakedInSkill, 20f), "null weapon");
        }

        [TestMethod]
        public void SpellProjectile_AmplifiesTheProcDamageRightAfterProcDamageScale()
        {
            var text = CloakProcMagnitudeTests.Source("Source/ACE.Server/WorldObjects/SpellProjectile.cs");

            StringAssert.Matches(text,
                new Regex(@"finalDamage \*= ProcDamageScale;\n\s*if \(FromProc && weapon != null && Cloak\.IsCloak\(weapon\) && weapon\.ProcSpell == Spell\.Id\) finalDamage \*= \(float\)CloakMantleMath\.AmplifierFactor\(weapon, isPVP\);"),
                "the war/void hook must follow the ProcDamageScale line directly");
        }
    }
}
