using System;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Server.Entity;
using ACE.Server.Managers;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;
using ACE.Server.WorldObjects.Entity;

using static ACE.Server.Tests.SummonerTransferFixtures;

namespace ACE.Server.Tests
{
    /// <summary>
    /// The creature slayer (SlayerCreatureType + SlayerDamageBonus) and Biting Strike (CriticalFrequency) on a Summoner
    /// focus reach the owner's combat pets (Discord triage 2026-12-16, threads 1581901176167858368 and 1581859400715337789).
    /// Each case asserts the value the hit consumes: the SlayerMod a live DamageEvent carries, and the crit chance
    /// GetWeaponCriticalChance / GetWeaponMagicCritFrequency return (the spell path's read). Negatives: a plain wand, a
    /// non-matching creature type, a Player target, an Echo, an owner in a PvP match, and the wielder's own reads.
    /// </summary>
    [TestClass]
    public class SummonerFocusSlayerBitingStrikeTests
    {
        private const float SlayerBonus = 1.6f;
        private const double BitingStrike = 0.3;

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            TestGameTables.EnsureInitialized();
            DefaultPropertyManager.LoadDefaultProperties();
        }

        [TestInitialize]
        public void SeedKeys() => Seed();

        [TestCleanup]
        public void RestoreKeys() => Restore();

        /// <summary>A wand (a focus unless told otherwise) carrying a Virindi slayer and, when given, Biting Strike.</summary>
        private static Caster SlayerWand(bool focus = true, double? bitingStrike = null, CreatureType slayer = CreatureType.Virindi, double bonus = SlayerBonus)
        {
            var wand = Wand(focus);
            wand.SlayerCreatureType = slayer;
            wand.SlayerDamageBonus = bonus;

            if (bitingStrike.HasValue)
                wand.CriticalFrequency = bitingStrike;

            return wand;
        }

        private static Creature TypedMonster(CreatureType type)
        {
            var monster = Monster();
            monster.SetProperty(PropertyInt.CreatureType, (int)type);
            return Placed(monster, 12f);
        }

        /// <summary>DamageEvent resolves a hit quadrant from both creatures' positions, so a live hit needs them placed.</summary>
        private static T Placed<T>(T creature, float x) where T : Creature
        {
            creature.Location = new Position(0x00010064, x, 50.0f, 0.0f, 0.0f, 0.0f, 0.0f, 1.0f, 0);
            return creature;
        }

        // ---------------- slayer ----------------

        [TestMethod]
        public void Pet_takes_the_focus_slayer_against_the_matching_creature_type_only()
        {
            var pet = Pet(Owner(SlayerWand()));

            Assert.AreEqual(SlayerBonus, WorldObject.GetWeaponCreatureSlayerModifier(null, pet, TypedMonster(CreatureType.Virindi)), 1e-6f, "matching type");
            Assert.AreEqual(1.0f, WorldObject.GetWeaponCreatureSlayerModifier(null, pet, TypedMonster(CreatureType.Human)), 0f, "non-matching type");
            Assert.AreEqual(1.0f, WorldObject.GetWeaponCreatureSlayerModifier(null, pet, null), 0f, "no target");
        }

        [TestMethod]
        public void Slayer_negatives()
        {
            var virindi = TypedMonster(CreatureType.Virindi);

            Assert.AreEqual(SlayerBonus, WorldObject.GetWeaponCreatureSlayerModifier(null, Pet(Owner(SlayerWand())), virindi), 1e-6f, "positive control");

            Assert.AreEqual(1.0f, WorldObject.GetWeaponCreatureSlayerModifier(null, Pet(Owner(SlayerWand(focus: false))), virindi), 0f, "a plain wand is not a focus");
            Assert.AreEqual(1.0f, WorldObject.GetWeaponCreatureSlayerModifier(null, Pet(Owner(SlayerWand()), echo: true), virindi), 0f, "Echo");

            var player = PlayerTarget();
            player.SetProperty(PropertyInt.CreatureType, (int)CreatureType.Virindi);
            Assert.AreEqual(1.0f, WorldObject.GetWeaponCreatureSlayerModifier(null, Pet(Owner(SlayerWand())), player), 0f, "Player target");

            var pvpOwner = Owner(SlayerWand());
            pvpOwner.SetPvpBindingForTests(SummonerFocusTests.LiveBinding());
            Assert.IsTrue(pvpOwner.IsInPvpMatch, "fixture: in-match");
            Assert.AreEqual(1.0f, WorldObject.GetWeaponCreatureSlayerModifier(null, Pet(pvpOwner), virindi), 0f, "owner in a PvP match");

            Assert.AreEqual(1.0f, WorldObject.GetWeaponCreatureSlayerModifier(null, Pet(Owner(null)), virindi), 0f, "owner wielding nothing");
        }

        [TestMethod]
        public void The_wielder_and_other_creatures_read_no_pet_slayer()
        {
            var virindi = TypedMonster(CreatureType.Virindi);
            var owner = Owner(SlayerWand());

            // the owner swinging with NO weapon gets nothing from the wand it holds: the pet read is for pets only
            Assert.AreEqual(1.0f, WorldObject.GetWeaponCreatureSlayerModifier(null, owner, virindi), 0f, "player hit with no weapon");
            Assert.AreEqual(1.0f, WorldObject.GetWeaponCreatureSlayerModifier(null, Monster(), virindi), 0f, "an ordinary monster");

            // the wielder's own cast still reads the wand's slayer through the weapon argument, as before
            Assert.AreEqual(SlayerBonus, WorldObject.GetWeaponCreatureSlayerModifier(SlayerWand(), owner, virindi), 1e-6f, "wielder cast");
            Assert.AreEqual(1.0f, SummonerFocus.PetFocusSlayerMod(owner, virindi), 0f, "PetFocusSlayerMod is 1.0 for a Player");
        }

        [TestMethod]
        public void The_larger_of_the_pets_own_weapon_slayer_and_the_focus_slayer_wins()
        {
            var virindi = TypedMonster(CreatureType.Virindi);
            var pet = Pet(Owner(SlayerWand(bonus: 1.6)));

            Assert.AreEqual(1.6f, WorldObject.GetWeaponCreatureSlayerModifier(SlayerWand(bonus: 1.3), pet, virindi), 1e-6f, "focus is larger");
            Assert.AreEqual(2.0f, WorldObject.GetWeaponCreatureSlayerModifier(SlayerWand(bonus: 2.0), pet, virindi), 1e-6f, "the pet's own weapon is larger: never weakened");
        }

        [TestMethod]
        public void A_live_pet_hit_carries_the_focus_slayer_in_its_DamageEvent()
        {
            var virindi = TypedMonster(CreatureType.Virindi);
            var human = TypedMonster(CreatureType.Human);

            var withFocus = Placed(Pet(Owner(SlayerWand())), 10f);
            var noFocus = Placed(Pet(Owner(SlayerWand(focus: false))), 10f);

            var hit = DamageEvent.CalculateDamage(withFocus, virindi, null);
            Assert.IsFalse(hit.GeneralFailure, "fixture: the hit resolves");
            Assert.AreEqual(SlayerBonus, hit.SlayerMod, 1e-6f, "the slayer the hit multiplies by");

            Assert.AreEqual(1.0f, DamageEvent.CalculateDamage(withFocus, human, null).SlayerMod, 0f, "non-matching type");
            Assert.AreEqual(1.0f, DamageEvent.CalculateDamage(noFocus, virindi, null).SlayerMod, 0f, "plain wand");
        }

        [TestMethod]
        public void Both_hit_sites_hand_the_attacker_to_the_slayer_helper()
        {
            // SpellProjectile.CalculateDamage cannot run live without a landblock-free route: it needs a Spell, which reads the
            // client dat, a resist roll and a crit roll, so the spell-path wiring is pinned as text, scoped to the method body
            // and exactly once. The helper only sees a pet if the hit passes the CASTER (sourceCreature), not the launcher's wielder.
            const string spellSig = "public float? CalculateDamage(WorldObject source, Creature target, ref bool criticalHit, ref bool critDefended, ref bool overpower)";
            var spell = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/SpellProjectile.cs"), spellSig);
            Assert.AreEqual(1, CountOf(spell, "var slayerMod = GetWeaponCreatureSlayerModifier(weapon, sourceCreature, target);"));
            Assert.AreEqual(1, CountOf(spell, "var criticalChance = GetWeaponMagicCritFrequency(weapon, sourceCreature, attackSkill, target);"));

            const string meleeSig = "private float DoCalculateDamage(Creature attacker, Creature defender, WorldObject damageSource)";
            var melee = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/Entity/DamageEvent.cs"), meleeSig);
            Assert.AreEqual(1, CountOf(melee, "SlayerMod = WorldObject.GetWeaponCreatureSlayerModifier(Weapon, attacker, defender);"));
            Assert.AreEqual(1, CountOf(melee, "CriticalChance = WorldObject.GetWeaponCriticalChance(Weapon, attacker, attackSkill, defender);"));
        }

        private static int CountOf(string haystack, string needle)
        {
            var count = 0;

            for (var i = haystack.IndexOf(needle, StringComparison.Ordinal); i >= 0; i = haystack.IndexOf(needle, i + needle.Length, StringComparison.Ordinal))
                count++;

            return count;
        }

        [TestMethod]
        public void Caster_pet_slayer_negatives_match_the_melee_pet()
        {
            // the spell path reads the same helper with the same guards; a caster pet (magic skill) is the one that reaches it
            var virindi = TypedMonster(CreatureType.Virindi);
            CombatPet Caster(Player owner, bool echo = false) => Pet(owner, Skill.WarMagic, 360, echo);

            Assert.AreEqual(SlayerBonus, WorldObject.GetWeaponCreatureSlayerModifier(null, Caster(Owner(SlayerWand())), virindi), 1e-6f, "positive control");
            Assert.AreEqual(1.0f, WorldObject.GetWeaponCreatureSlayerModifier(null, Caster(Owner(SlayerWand()), echo: true), virindi), 0f, "Echo");

            var player = PlayerTarget();
            player.SetProperty(PropertyInt.CreatureType, (int)CreatureType.Virindi);
            Assert.AreEqual(1.0f, WorldObject.GetWeaponCreatureSlayerModifier(null, Caster(Owner(SlayerWand())), player), 0f, "Player target");

            var pvpOwner = Owner(SlayerWand());
            pvpOwner.SetPvpBindingForTests(SummonerFocusTests.LiveBinding());
            Assert.AreEqual(1.0f, WorldObject.GetWeaponCreatureSlayerModifier(null, Caster(pvpOwner), virindi), 0f, "owner in a PvP match");
            Assert.AreEqual(1.0f, WorldObject.GetWeaponCreatureSlayerModifier(null, Caster(Owner(SlayerWand(focus: false))), virindi), 0f, "plain wand");
        }

        // ---------------- Biting Strike ----------------

        [TestMethod]
        public void Melee_pet_crit_chance_takes_the_focus_Biting_Strike()
        {
            var monster = Monster();
            var bare = Pet(Owner(SlayerWand(bitingStrike: null)));
            var baseline = WorldObject.GetWeaponCriticalChancePreResist(null, bare, bare.GetCreatureSkill(Skill.UnarmedCombat), monster);

            var pet = Placed(Pet(Owner(SlayerWand(bitingStrike: BitingStrike))), 10f);
            Placed(monster, 12f);
            var pre = WorldObject.GetWeaponCriticalChancePreResist(null, pet, pet.GetCreatureSkill(Skill.UnarmedCombat), monster);

            Assert.AreEqual(0, pet.GetCritRating(), "fixture: no crit rating, so the chance is the base alone");
            Assert.AreEqual(0.1f, baseline, 1e-6f, "positive control: the pet's default is 10 percent");
            Assert.AreEqual((float)BitingStrike, pre, 1e-6f, "Biting Strike replaces the default");
            Assert.AreEqual(WorldObject.ApplyCritResist(pre, monster.GetCritResistRating()), WorldObject.GetWeaponCriticalChance(null, pet, pet.GetCreatureSkill(Skill.UnarmedCombat), monster), 1e-6f, "the DamageEvent read");

            var hit = DamageEvent.CalculateDamage(pet, monster, null);
            Assert.AreEqual(WorldObject.ApplyCritResist(pre, monster.GetCritResistRating()), hit.CriticalChance, 1e-6f, "the chance a live hit rolls against");
        }

        [TestMethod]
        public void Caster_pet_spell_crit_takes_the_focus_Biting_Strike_with_and_without_a_launcher()
        {
            var monster = Monster();
            var pet = Pet(Owner(SlayerWand(bitingStrike: BitingStrike)), Skill.WarMagic, 360);
            var skill = pet.GetCreatureSkill(Skill.WarMagic);

            var bare = Pet(Owner(SlayerWand()), Skill.WarMagic, 360);
            Assert.AreEqual(0.05f, WorldObject.GetWeaponMagicCritFrequencyPreResist(null, bare, bare.GetCreatureSkill(Skill.WarMagic), monster), 1e-6f, "positive control: the 5 percent default");

            Assert.AreEqual((float)BitingStrike, WorldObject.GetWeaponMagicCritFrequencyPreResist(null, pet, skill, monster), 1e-6f, "no launcher, PreResist");
            Assert.AreEqual((float)BitingStrike, WorldObject.GetWeaponMagicCritFrequency(null, pet, skill, monster), 1e-6f, "no launcher, the SpellProjectile read");

            var launcher = Wand(false);
            Assert.AreEqual((float)BitingStrike, WorldObject.GetWeaponMagicCritFrequencyPreResist(launcher, pet, skill, monster) , 1e-6f, "a launcher with no frequency of its own (default 5 percent) is raised too");
        }

        [TestMethod]
        public void Biting_Strike_negatives_and_the_pets_own_weapon_is_never_weakened()
        {
            var monster = Monster();

            float Read(CombatPet p, Creature t) => WorldObject.GetWeaponCriticalChancePreResist(null, p, p.GetCreatureSkill(Skill.UnarmedCombat), t);

            Assert.AreEqual((float)BitingStrike, Read(Pet(Owner(SlayerWand(bitingStrike: BitingStrike))), monster), 1e-6f, "positive control");

            Assert.AreEqual(0.1f, Read(Pet(Owner(SlayerWand(focus: false, bitingStrike: BitingStrike))), monster), 1e-6f, "a plain wand is not a focus");
            Assert.AreEqual(0.1f, Read(Pet(Owner(SlayerWand(bitingStrike: BitingStrike)), echo: true), monster), 1e-6f, "Echo");
            Assert.AreEqual(0.1f, Read(Pet(Owner(SlayerWand(bitingStrike: BitingStrike))), PlayerTarget()), 1e-6f, "Player target");

            var pvpOwner = Owner(SlayerWand(bitingStrike: BitingStrike));
            pvpOwner.SetPvpBindingForTests(SummonerFocusTests.LiveBinding());
            Assert.AreEqual(0.1f, Read(Pet(pvpOwner), monster), 1e-6f, "owner in a PvP match");

            // a focus whose frequency is below the pet's default never lowers it
            Assert.AreEqual(0.1f, Read(Pet(Owner(SlayerWand(bitingStrike: 0.02))), monster), 1e-6f, "a lower frequency is ignored");
            Assert.AreEqual(0.1f, Read(Pet(Owner(SlayerWand(bitingStrike: double.NaN))), monster), 1e-6f, "NaN is ignored");

            // the wielder's own crit chance is not touched: the owner reads no pet term
            var owner = Owner(SlayerWand(bitingStrike: BitingStrike));
            var plainOwner = Owner(SlayerWand(focus: false));
            Assert.AreEqual(WorldObject.GetWeaponCriticalChancePreResist(null, plainOwner, null, monster), WorldObject.GetWeaponCriticalChancePreResist(null, owner, null, monster), 1e-6f, "player with no weapon: the wand it holds changes nothing");
            Assert.AreEqual(0.0f, SummonerFocus.PetFocusCritFrequency(owner, monster), 0f, "PetFocusCritFrequency is 0 for a Player");
        }

        // ---------------- magic path negatives and the imbue baseline ----------------

        [TestMethod]
        public void Magic_Biting_Strike_negatives_on_every_magic_read()
        {
            var monster = Monster();
            var wand = Wand(false);
            var skillOf = new Func<CombatPet, CreatureSkill>(p => p.GetCreatureSkill(Skill.WarMagic));

            // the three magic reads a pet cast can take: no launcher (SpellProjectile) and PreResist with and without a launcher
            float[] Reads(CombatPet p, Creature t) => new[]
            {
                WorldObject.GetWeaponMagicCritFrequency(null, p, skillOf(p), t),
                WorldObject.GetWeaponMagicCritFrequencyPreResist(null, p, skillOf(p), t),
                WorldObject.GetWeaponMagicCritFrequencyPreResist(wand, p, skillOf(p), t),
            };

            CollectionAssert.AreEqual(new[] { (float)BitingStrike, (float)BitingStrike, (float)BitingStrike },
                Reads(Pet(Owner(SlayerWand(bitingStrike: BitingStrike)), Skill.WarMagic, 360), monster), "positive control: all three reads take it");

            void AssertDefault(float[] reads, string because)
            {
                foreach (var read in reads)
                    Assert.AreEqual(0.05f, read, 1e-6f, because);
            }

            AssertDefault(Reads(Pet(Owner(SlayerWand(focus: false, bitingStrike: BitingStrike)), Skill.WarMagic, 360), monster), "a plain wand is not a focus");
            AssertDefault(Reads(Pet(Owner(SlayerWand(bitingStrike: BitingStrike)), Skill.WarMagic, 360, echo: true), monster), "Echo");
            AssertDefault(Reads(Pet(Owner(SlayerWand(bitingStrike: BitingStrike)), Skill.WarMagic, 360), PlayerTarget()), "Player target");

            var pvpOwner = Owner(SlayerWand(bitingStrike: BitingStrike));
            pvpOwner.SetPvpBindingForTests(SummonerFocusTests.LiveBinding());
            AssertDefault(Reads(Pet(pvpOwner, Skill.WarMagic, 360), monster), "owner in a PvP match");

            AssertDefault(Reads(Pet(Owner(SlayerWand(bitingStrike: 0.02)), Skill.WarMagic, 360), monster), "a lower frequency is ignored");
            AssertDefault(Reads(Pet(Owner(SlayerWand(bitingStrike: double.NaN)), Skill.WarMagic, 360), monster), "NaN is ignored");
        }

        [TestMethod]
        public void The_imbue_transfer_scales_above_the_Biting_Strike_rate_on_the_physical_and_magic_paths_alike()
        {
            var monster = Monster();

            try
            {
                PropertyManager.ModifyDouble(SummonerFocus.PetImbueTransferPercentKey, 0.5);

                // a Critical Strike imbue AND Biting Strike on one focus; each pet's own skill sizes the imbue (owner ruling Q1)
                var physical = Pet(Owner(ImbuedWand()), Skill.UnarmedCombat, 400);
                var magic = Pet(Owner(ImbuedWand()), Skill.WarMagic, 360);

                var physicalCs = WorldObject.GetCriticalStrikeMod(physical.GetCreatureSkill(Skill.UnarmedCombat));
                var magicCs = WorldObject.GetCriticalStrikeMod(magic.GetCreatureSkill(Skill.WarMagic));
                Assert.IsTrue(physicalCs > BitingStrike + 0.1 && magicCs > BitingStrike + 0.1, $"positive control: both imbues beat Biting Strike (physical {physicalCs}, magic {magicCs})");

                // half the imbue's bonus ABOVE the Biting-adjusted rate, not above the raw default: baseline + (cs - baseline) * 0.5
                var expectedPhysical = (float)BitingStrike + (physicalCs - (float)BitingStrike) * 0.5f;
                var expectedMagic = (float)BitingStrike + (magicCs - (float)BitingStrike) * 0.5f;

                Assert.AreEqual(expectedPhysical, WorldObject.GetWeaponCriticalChancePreResist(null, physical, physical.GetCreatureSkill(Skill.UnarmedCombat), monster), 1e-5f, "physical, no weapon");
                Assert.AreEqual(expectedMagic, WorldObject.GetWeaponMagicCritFrequency(null, magic, magic.GetCreatureSkill(Skill.WarMagic), monster), 1e-5f, "magic, no launcher (the SpellProjectile read)");
                Assert.AreEqual(expectedMagic, WorldObject.GetWeaponMagicCritFrequencyPreResist(null, magic, magic.GetCreatureSkill(Skill.WarMagic), monster), 1e-5f, "magic PreResist, no launcher");
                Assert.AreEqual(expectedMagic, WorldObject.GetWeaponMagicCritFrequencyPreResist(Wand(false), magic, magic.GetCreatureSkill(Skill.WarMagic), monster), 1e-5f, "magic PreResist, with a launcher of no frequency");
            }
            finally
            {
                // TestCleanup restores every transfer key from the defaults too; this keeps the test self-contained
                PropertyManager.ModifyDouble(SummonerFocus.PetImbueTransferPercentKey, DefaultPropertyManager.DefaultDoubleProperties[SummonerFocus.PetImbueTransferPercentKey].Item);
            }
        }

        private static Caster ImbuedWand()
        {
            var wand = SlayerWand(bitingStrike: BitingStrike);
            wand.ImbuedEffect = ImbuedEffectType.CriticalStrike;
            return wand;
        }
    }
}
