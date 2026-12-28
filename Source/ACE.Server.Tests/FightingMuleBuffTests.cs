using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Managers;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;

using static ACE.Server.Tests.Avatars.Gauntlet.GauntletFighterFixtures;

using DatSpellBase = ACE.DatLoader.Entity.SpellBase;
using DbSpell = ACE.Database.Models.World.Spell;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Fighting Mules, owner ruling 2026-12-17 part 1: any player may buff and heal a combat mule (their own or another account's), and
    /// healing kits work on it. Dat-free: the spells are built field by field (the AvatarFighterHealsTests pattern). What blocked it before
    /// was Player.IsInvalidTarget (a beneficial spell on any non-player creature, and the CanDamage test on every creature-targeted spell,
    /// which refuses a combat pet) and Healer, which only accepted a Player.
    /// </summary>
    [TestClass]
    public class FightingMuleSupportSpellTests
    {
        [ClassInitialize]
        public static void Init(TestContext _)
        {
            FightingMuleTestKit.EnsureReady();
            DefaultPropertyManager.LoadDefaultProperties();
        }

        [TestInitialize]
        public void Setup()
        {
            FightingMuleRegistry.ResetForTests();
            DuelKit.UseFlatWorld();
            FightingMule.OnOwnerThread = (owner, action) => action();
        }

        [TestCleanup]
        public void Cleanup()
        {
            FightingMuleRegistry.ResetForTests();
            FightingMule.ResetSeams();
            Player.ResetMuleXpSeams();
        }

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "IsInvalidTarget")]
        private static extern bool IsInvalidTarget(Player player, Spell spell, WorldObject target);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "classAbilityCache")]
        private static extern ref Dictionary<ACE.Server.ClassAbilities.ClassAbilityId, int> AbilityCache(Player player);

        /// <summary>A bare player has no character row for the class-ability reads an enchantment add makes: give it an empty ability set.</summary>
        private static Player Caster(uint account, string name)
        {
            var player = FightingMuleTestKit.BarePlayer(account, name);
            AbilityCache(player) = new Dictionary<ACE.Server.ClassAbilities.ClassAbilityId, int>();
            return player;
        }

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "HandleCastSpell")]
        private static extern bool HandleCastSpell(WorldObject caster, Spell spell, WorldObject target, WorldObject itemCaster, WorldObject weapon, bool isWeaponSpell, bool fromProc, bool equip, bool keepExplicitTarget);

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "HandleCastSpell_Boost")]
        private static extern void HandleCastSpell_Boost(WorldObject caster, Spell spell, Creature targetCreature, bool fromProc);

        private static void SetBackingField(object target, string propertyName, object value)
        {
            var field = target.GetType().GetField($"<{propertyName}>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.IsNotNull(field, $"{target.GetType().Name}.<{propertyName}>k__BackingField was not found by reflection");
            field.SetValue(target, value);
        }

        /// <summary>A spell with the dat fields every reader below needs; <paramref name="school"/> and <paramref name="type"/> pick its shape.</summary>
        internal static Spell FakeSpell(SpellType type, bool beneficial, string name, MagicSchool school = MagicSchool.LifeMagic, uint id = 9999)
        {
            var spellBase = (DatSpellBase)RuntimeHelpers.GetUninitializedObject(typeof(DatSpellBase));

            SetBackingField(spellBase, "Name", name);
            SetBackingField(spellBase, "School", school);
            SetBackingField(spellBase, "Category", (SpellCategory)id);
            SetBackingField(spellBase, "MetaSpellId", id);
            SetBackingField(spellBase, "MetaSpellType", type);
            SetBackingField(spellBase, "Bitfield", beneficial ? (uint)SpellFlags.Beneficial : 0u);
            SetBackingField(spellBase, "NonComponentTargetType", (uint)ItemType.Creature);
            SetBackingField(spellBase, "Power", 100u);
            SetBackingField(spellBase, "Duration", 1800.0);

            var spell = (Spell)RuntimeHelpers.GetUninitializedObject(typeof(Spell));
            spell._spellBase = spellBase;
            spell._spell = new DbSpell();
            return spell;
        }

        private static Spell HealSpell(bool beneficial = true, int amount = 50)
        {
            var spell = FakeSpell(SpellType.Boost, beneficial, beneficial ? "Test Heal Other" : "Test Harm Other");
            spell._spell = new DbSpell { Boost = beneficial ? amount : -amount, BoostVariance = 0, DamageType = (int)DamageType.Health };
            return spell;
        }

        private static Spell BuffSpell(uint id = 4321)
        {
            var spell = FakeSpell(SpellType.Enchantment, true, "Test Strength Other", MagicSchool.CreatureEnchantment, id);
            spell._spell = new DbSpell { StatModType = (uint)(EnchantmentTypeFlags.Attribute | EnchantmentTypeFlags.Additive | EnchantmentTypeFlags.Beneficial), StatModKey = (uint)PropertyAttribute.Strength, StatModVal = 10f };
            return spell;
        }

        private static Spell DebuffSpell()
        {
            var spell = FakeSpell(SpellType.Enchantment, false, "Test Weakness Other", MagicSchool.CreatureEnchantment, 4322);
            spell._spell = new DbSpell { StatModType = (uint)(EnchantmentTypeFlags.Attribute | EnchantmentTypeFlags.Additive), StatModKey = (uint)PropertyAttribute.Strength, StatModVal = -10f };
            return spell;
        }

        private static Spell TransferSpell(TransferFlags flags, bool beneficial = true, MagicSchool school = MagicSchool.LifeMagic)
        {
            var spell = FakeSpell(SpellType.Transfer, beneficial, "Test Transfer", school, 4600);
            spell._spell = new DbSpell { TransferBitfield = (uint)flags, Source = (int)PropertyAttribute2nd.Health, Destination = (int)PropertyAttribute2nd.Health, Proportion = 0.5f };
            return spell;
        }

        /// <summary>The spells the beneficial flag alone would have let through, each shaped the way its dat rows are.</summary>
        private static IEnumerable<(string Name, Spell Spell)> BeneficialButNotABuffOrHeal()
        {
            yield return ("PortalSending (beneficial in the dat: it would teleport the mule away)", FakeSpell(SpellType.PortalSending, true, "Test Portal Sending", MagicSchool.CreatureEnchantment, 4601));
            yield return ("Dispel (any alignment: it strips the buffs the persistence keeps)", FakeSpell(SpellType.Dispel, true, "Test Cleanse Other", MagicSchool.CreatureEnchantment, 4602));
            yield return ("PortalRecall", FakeSpell(SpellType.PortalRecall, true, "Test Recall", MagicSchool.CreatureEnchantment, 4603));
            yield return ("PortalSummon", FakeSpell(SpellType.PortalSummon, true, "Test Summon", MagicSchool.CreatureEnchantment, 4604));
            yield return ("FellowEnchantment", FakeSpell(SpellType.FellowEnchantment, true, "Test Fellow Buff", MagicSchool.CreatureEnchantment, 4605));
            yield return ("FellowBoost", FakeSpell(SpellType.FellowBoost, true, "Test Fellow Heal", MagicSchool.LifeMagic, 4606));
            yield return ("Projectile", FakeSpell(SpellType.Projectile, true, "Test Bolt", MagicSchool.WarMagic, 4607));
            yield return ("a transfer that TAKES from the mule (target is the source)", TransferSpell(TransferFlags.TargetSource | TransferFlags.CasterDestination));
            yield return ("a transfer that both takes and gives", TransferSpell(TransferFlags.CasterSource | TransferFlags.TargetSource | TransferFlags.TargetDestination));
            yield return ("a self transfer", TransferSpell(TransferFlags.CasterSource | TransferFlags.CasterDestination));
            yield return ("a harmful give-shaped transfer", TransferSpell(TransferFlags.CasterSource | TransferFlags.TargetDestination, beneficial: false));
            yield return ("an item-enchantment school Dispel", FakeSpell(SpellType.Dispel, true, "Test Item Dispel", MagicSchool.ItemEnchantment, 4608));
        }

        // ---- spell target validation ---------------------------------------------------------------------------------------------

        [TestMethod]
        public void A_player_may_buff_and_heal_their_own_and_another_players_mule()
        {
            var ann = FightingMuleTestKit.BarePlayer(9801, "Ann");
            var bob = FightingMuleTestKit.BarePlayer(9802, "Bob");
            var anns = DuelKit.Mule(ann, "10.0.0.1");

            foreach (var caster in new[] { ann, bob })
            {
                var who = caster == ann ? "the owner" : "another account's player";

                Assert.IsFalse(IsInvalidTarget(caster, BuffSpell(), anns), $"{who}: a buff is a valid target");
                Assert.IsFalse(IsInvalidTarget(caster, HealSpell(), anns), $"{who}: a heal is a valid target");
            }
        }

        [TestMethod]
        public void The_same_beneficial_spells_stay_refused_on_every_other_creature()
        {
            // CONTROL: the rule is the mule's alone - a plain monster and a plain pet still refuse a beneficial spell, a player still takes one
            var ann = FightingMuleTestKit.BarePlayer(9801, "Ann");
            var bob = FightingMuleTestKit.BarePlayer(9802, "Bob");

            Assert.IsTrue(IsInvalidTarget(ann, BuffSpell(), DuelKit.Monster()), "a buff on a monster is refused as before");
            Assert.IsTrue(IsInvalidTarget(ann, HealSpell(), DuelKit.Monster()), "a heal on a monster");
            Assert.IsTrue(IsInvalidTarget(ann, BuffSpell(), FightingMuleTestKit.PetOf(ann)), "a buff on a plain pet");
            Assert.IsTrue(IsInvalidTarget(ann, HealSpell(), FightingMuleTestKit.PetOf(bob)), "a heal on a plain pet");
            Assert.IsFalse(IsInvalidTarget(ann, BuffSpell(), bob), "a buff on a player is valid as before");
        }

        [TestMethod]
        public void A_harmful_spell_at_a_mule_is_refused_before_the_cast()
        {
            var ann = FightingMuleTestKit.BarePlayer(9801, "Ann");
            var bob = FightingMuleTestKit.BarePlayer(9802, "Bob");
            var anns = DuelKit.Mule(ann, "10.0.0.1");

            foreach (var caster in new[] { ann, bob })
            {
                Assert.IsTrue(IsInvalidTarget(caster, HealSpell(beneficial: false), anns), "a Harm");
                Assert.IsTrue(IsInvalidTarget(caster, DebuffSpell(), anns), "a debuff");
            }

            // CONTROL: a harmful spell on a plain monster is a valid target (the refusal is the mule's)
            Assert.IsFalse(IsInvalidTarget(bob, HealSpell(beneficial: false), DuelKit.Monster()), "a Harm on a monster is valid");
        }

        // ---- the whitelist (review I1, M1) -------------------------------------------------------------------------------------

        [TestMethod]
        public void Only_a_buff_a_heal_or_a_give_transfer_is_accepted_and_the_rest_is_refused_whatever_its_flag()
        {
            var ann = FightingMuleTestKit.BarePlayer(9801, "Ann");
            var bob = FightingMuleTestKit.BarePlayer(9802, "Bob");
            var mule = DuelKit.Mule(ann, "10.0.0.1");

            // accepted: the three shapes, from the owner and from a stranger
            var allowed = new (string, Spell)[]
            {
                ("a buff", BuffSpell()),
                ("a heal", HealSpell()),
                ("an Infuse-shaped transfer (the caster gives)", TransferSpell(TransferFlags.CasterSource | TransferFlags.TargetDestination)),
            };

            foreach (var caster in new[] { ann, bob })
                foreach (var (name, spell) in allowed)
                {
                    Assert.IsFalse(IsInvalidTarget(caster, spell, mule), $"{name}: a valid target");
                    Assert.IsFalse(FightingMule.RefusesPlayerSpell(caster, mule, spell), $"{name}: the cast-time backstop lets it through");
                    Assert.IsTrue(FightingMule.AcceptsPlayerSpell(spell, mule), name);
                }

            // refused before the cast and again at cast time, owner or not
            foreach (var caster in new[] { ann, bob })
                foreach (var (name, spell) in BeneficialButNotABuffOrHeal())
                {
                    Assert.IsTrue(spell.IsBeneficial || spell.MetaSpellType == SpellType.Transfer, "fixture: the flag alone would not have stopped it: " + name);
                    Assert.IsTrue(IsInvalidTarget(caster, spell, mule), $"{name}: refused before the cast");
                    Assert.IsTrue(FightingMule.RefusesPlayerSpell(caster, mule, spell), $"{name}: refused by the backstop");
                    Assert.IsFalse(HandleCastSpell(caster, spell, mule, null, null, false, false, false, false), $"{name}: HandleCastSpell returns before anything lands");
                }
        }

        [TestMethod]
        public void A_beneficial_spell_whose_target_type_does_not_fit_a_creature_is_refused()
        {
            // M1: the mule branch used to return before VerifyNonComponentTargetType, which turns away an item-targeted spell on a creature
            var ann = FightingMuleTestKit.BarePlayer(9801, "Ann");
            var mule = DuelKit.Mule(ann, "10.0.0.1");

            var buff = BuffSpell();
            Assert.IsFalse(IsInvalidTarget(ann, buff, mule), "fixture: the same spell with a creature target type is fine");

            SetBackingField(buff._spellBase, "NonComponentTargetType", (uint)ItemType.Item);

            Assert.IsTrue(IsInvalidTarget(ann, buff, mule), "an Item-targeted spell is refused on a mule as on any creature");
            Assert.IsTrue(FightingMule.RefusesPlayerSpell(ann, mule, buff));
        }

        [TestMethod]
        public void The_whitelist_binds_players_only_and_mules_only()
        {
            var ann = FightingMuleTestKit.BarePlayer(9801, "Ann");
            var mule = DuelKit.Mule(ann, "10.0.0.1");
            var monster = DuelKit.Monster();
            var portal = FakeSpell(SpellType.PortalSending, true, "Test Portal Sending", MagicSchool.CreatureEnchantment, 4601);

            // a monster or another mule casting at a mule is not a player cast: decided as before
            Assert.IsFalse(FightingMule.RefusesPlayerSpell(monster, mule, portal), "a monster caster");
            Assert.IsFalse(FightingMule.RefusesPlayerSpell(DuelKit.Mule(FightingMuleTestKit.BarePlayer(9802, "Bob"), "10.0.0.2", 55f), mule, portal), "a mule caster");

            // a player's gem or proc (a projectile or item the player launched) is a player cast
            Assert.IsTrue(FightingMule.RefusesPlayerSpell(ann, mule, portal));

            // and the same spell at any other target is not the mule rule's business
            Assert.IsFalse(FightingMule.RefusesPlayerSpell(ann, monster, portal), "a monster target");
            Assert.IsFalse(FightingMule.RefusesPlayerSpell(ann, ann, portal), "a player target");
            Assert.IsFalse(FightingMule.RefusesPlayerSpell(ann, FightingMuleTestKit.PetOf(ann), portal), "a plain pet target");
        }

        [TestMethod]
        public void The_whitelist_is_wired_into_the_pre_cast_check_and_the_cast_time_backstop()
        {
            var invalid = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_Magic.cs"), "protected bool IsInvalidTarget(Spell spell, WorldObject target)");
            var gate = invalid.IndexOf("if (targetCreature is FightingMule)", StringComparison.Ordinal);
            Assert.IsTrue(gate >= 0);
            StringAssert.Contains(invalid.Substring(gate, 160), "FightingMule.AcceptsPlayerSpell(spell, target)", "IsInvalidTarget asks the whitelist");
            Assert.IsFalse(invalid.Substring(gate, 160).Contains("IsBeneficial"), "and not the bare beneficial flag");

            var cast = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/WorldObject_Magic.cs"), "protected bool HandleCastSpell(Spell spell, WorldObject target, WorldObject itemCaster = null");
            var backstop = cast.IndexOf("FightingMule.RefusesPlayerSpell(this, targetCreature ?? target, spell)", StringComparison.Ordinal);
            Assert.IsTrue(backstop >= 0, "HandleCastSpell asks the same whitelist");
            Assert.IsTrue(backstop < cast.IndexOf("switch (spell.MetaSpellType)", StringComparison.Ordinal), "before any spell type does anything");
        }

        // ---- the effects land -----------------------------------------------------------------------------------------------------

        [TestMethod]
        public void A_buff_a_player_casts_lands_on_a_mule_and_stays_there()
        {
            var ann = Caster(9801, "Ann");
            var bob = Caster(9802, "Bob");
            var anns = DuelKit.Mule(ann, "10.0.0.1");
            var bobs = DuelKit.Mule(bob, "10.0.0.2", 55f);

            // the owner's buff on its own mule, and a stranger's on it: both land, each recording the player who cast it
            var own = anns.EnchantmentManager.Add(BuffSpell(), ann, null);
            var other = anns.EnchantmentManager.Add(BuffSpell(4323), bob, null);

            Assert.AreEqual(ann.Guid.Full, own.Enchantment.CasterObjectId);
            Assert.AreEqual(bob.Guid.Full, other.Enchantment.CasterObjectId, "another player's buff lands on a mule that is not theirs");
            Assert.AreEqual(1800.0, own.Enchantment.Duration);
            Assert.IsTrue(HasEnchantment(anns, 4321) && HasEnchantment(anns, 4323), "the registry holds both");

            // and on the stranger's own mule, from the owner of the first
            Assert.IsNotNull(bobs.EnchantmentManager.Add(BuffSpell(), ann, null).Enchantment);
            Assert.IsTrue(HasEnchantment(bobs, 4321));
        }

        [TestMethod]
        public void A_heal_spell_restores_a_mules_health_and_never_overheals()
        {
            // The effect path (HandleCastSpell_Boost) does not look at who casts: a Player caster's chat line needs a session a bare test player
            // lacks, so a monster casts here, and the player-specific half (the target gate) is the IsInvalidTarget tests above.
            var ann = FightingMuleTestKit.BarePlayer(9801, "Ann");
            var mule = DuelKit.Mule(ann, "10.0.0.1");
            var max = mule.Health.MaxValue;
            Assert.IsTrue(max > 2, "fixture: a mule with room to be healed");

            mule.Health.Current = 1;
            HandleCastSpell_Boost(DuelKit.Monster(), HealSpell(), mule, false);
            Assert.AreEqual(Math.Min(max, 51u), mule.Health.Current, "+50 from a heal spell");

            mule.Health.Current = max - 1;
            HandleCastSpell_Boost(DuelKit.Monster(), HealSpell(), mule, false);
            Assert.AreEqual(max, mule.Health.Current, "clamped at the maximum");

            // CONTROL: the same spell, harmful, takes health away through the same path (so the restore above is the spell, not a no-op)
            HandleCastSpell_Boost(DuelKit.Monster(), HealSpell(beneficial: false, amount: 1), mule, false);
            Assert.IsTrue(mule.Health.Current < max, "CONTROL: a Harm from a monster still hurts a mule");
        }

        [TestMethod]
        public void A_healing_kit_restores_a_mules_vitals_and_credits_the_heal()
        {
            var ann = FightingMuleTestKit.BarePlayer(9801, "Ann");
            var mule = DuelKit.Mule(ann, "10.0.0.1");
            var max = mule.Health.MaxValue;
            Assert.IsTrue(max > 4, "fixture: a mule with room to be healed");

            mule.Health.Current = 1;
            Assert.AreEqual(2u, Healer.ApplyMuleHeal(mule, PropertyAttribute2nd.Health, 2));
            Assert.AreEqual(3u, mule.Health.Current);

            Assert.AreEqual(max - 3u, Healer.ApplyMuleHeal(mule, PropertyAttribute2nd.Health, 1_000_000), "clamped at what is missing");
            Assert.AreEqual(max, mule.Health.Current);

            mule.Stamina.Current = 1;
            Assert.IsTrue(Healer.ApplyMuleHeal(mule, PropertyAttribute2nd.Stamina, 30) > 0, "a stamina kit restores stamina");
            Assert.AreEqual(Math.Min(mule.Stamina.MaxValue, 31u), mule.Stamina.Current);

            // a dead mule takes nothing, and a zero heal does nothing
            mule.Health.Current = 0;
            Assert.AreEqual(0u, Healer.ApplyMuleHeal(mule, PropertyAttribute2nd.Health, 50), "dead");
            Assert.AreEqual(0u, mule.Health.Current);
        }

        [TestMethod]
        public void A_healing_kit_has_a_path_for_a_mule_and_for_no_other_creature()
        {
            // the kit's use path needs a session and a motion table, so the routing is pinned: a FightingMule is sent to its own path BEFORE the
            // Player-only refusal that every other creature still meets
            var use = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Healer.cs"), "public override void HandleActionUseOnTarget(Player healer, WorldObject target)");
            var route = use.IndexOf("if (target is FightingMule fightingMule)", StringComparison.Ordinal);
            var refusal = use.IndexOf("if (!(target is Player targetPlayer) || targetPlayer.Teleporting)", StringComparison.Ordinal);

            Assert.IsTrue(route >= 0, "a mule has a kit path");
            Assert.IsTrue(refusal > route, "ahead of the Player-only refusal, which stays for every other creature");
            StringAssert.Contains(use, "WeenieError.YouCantHealThat", "and a monster or plain pet is still refused");
        }

        [TestMethod]
        public void Owner_class_ability_buffs_still_never_reach_a_mule()
        {
            // rule 12 is untouched: the exclusions live in the class-ability code and none of them was edited (the full proofs are FightingMuleBuffExclusionTests)
            var ann = FightingMuleTestKit.BarePlayer(9801, "Ann");
            var mule = DuelKit.Mule(ann, "10.0.0.1");

            Assert.IsNull(Player.GetPenetrationSource(mule, DuelKit.Monster()));
            Assert.IsNull(SummonerFocus.ResolvePetFocus(mule, DuelKit.Monster()));
        }
    }

    /// <summary>
    /// Fighting Mules, owner ruling 2026-12-17 part 3: a mule's buffs wait, in memory, for the same account's next summon of the same form,
    /// with the duration they have left on the WALL CLOCK (MuleBuffStore.Now, injected here; nothing sleeps).
    /// </summary>
    [TestClass]
    public class FightingMuleBuffPersistenceTests
    {
        private const int SpellA = 4321;
        private const int SpellB = 4400;
        private const uint Drudge = 1003152;

        private double clock;

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            FightingMuleTestKit.EnsureReady();
            DefaultPropertyManager.LoadDefaultProperties();
        }

        [TestInitialize]
        public void Setup()
        {
            clock = 1_800_000_000.0;
            MuleBuffStore.ResetForTests();
            MuleBuffStore.Now = () => clock;

            FightingMuleRegistry.ResetForTests();
            DuelKit.UseFlatWorld();
            FightingMule.OnOwnerThread = (owner, action) => action();
            MuleLevelStore.ResetForTests();
        }

        [TestCleanup]
        public void Cleanup()
        {
            MuleBuffStore.ResetForTests();
            FightingMuleRegistry.ResetForTests();
            FightingMule.ResetSeams();
        }

        /// <summary>A mule for <paramref name="owner"/> in <paramref name="form"/>, with <c>duration - elapsed</c> seconds left on spell <paramref name="spell"/>.</summary>
        private static FightingMule BuffedMule(Player owner, int spell, double duration, double elapsed, uint form = DuelKit.Lugian, uint caster = 0)
        {
            var mule = DuelKit.Mule(owner, "10.0.0.1", form: form);
            Buff(mule, spell, caster == 0 ? owner.Guid.Full : caster, duration, elapsed);
            return mule;
        }

        private static FightingMule Resummon(Player owner, uint form = DuelKit.Lugian) => DuelKit.Mule(owner, "10.0.0.1", form: form);

        [TestMethod]
        public void A_buff_with_600_seconds_left_returns_with_about_400_after_200_dismissed()
        {
            var owner = FightingMuleTestKit.BarePlayer(9901, "Ann");
            var first = BuffedMule(owner, SpellA, 1800, 1200);
            Assert.AreEqual(600.0, Remaining(first, SpellA), 0.001, "fixture: 600 s left");

            first.EndNow("dismiss");
            Assert.IsTrue(first.IsDestroyed);

            clock += 200;
            var again = Resummon(owner);

            Assert.IsTrue(HasEnchantment(again, SpellA), "the buff came back");
            Assert.AreEqual(400.0, Remaining(again, SpellA), 0.001, "with what was left of it: 600 - 200 wall-clock seconds");
            Assert.AreEqual(1800.0, Rows(again, SpellA)[0].Duration, "the spell's own duration is kept");
            Assert.AreEqual(owner.Guid.Full, Rows(again, SpellA)[0].CasterObjectId, "and the caster stays the player who cast it");
        }

        [TestMethod]
        public void Time_runs_while_dismissed_and_an_expired_buff_is_dropped()
        {
            var owner = FightingMuleTestKit.BarePlayer(9901, "Ann");
            var first = BuffedMule(owner, SpellA, 1800, 1200);   // 600 left
            Buff(first, SpellB, owner.Guid.Full, 300, 100);       // 200 left

            first.EndNow("dismiss");
            clock += 300;                                         // B (200) is gone, A (600) has 300 left

            var again = Resummon(owner);

            Assert.IsFalse(HasEnchantment(again, SpellB), "the buff that ran out while dismissed is not re-applied");
            Assert.AreEqual(300.0, Remaining(again, SpellA), 0.001);

            // and one that ran out at exactly the resummon second is dropped too (remaining must be above 0)
            again.EndNow("dismiss");
            clock += 300;
            Assert.IsFalse(HasEnchantment(Resummon(owner), SpellA), "expired exactly at the resummon");
        }

        [TestMethod]
        public void A_different_form_of_the_same_account_does_not_get_them()
        {
            var owner = FightingMuleTestKit.BarePlayer(9901, "Ann");
            BuffedMule(owner, SpellA, 1800, 1200).EndNow("dismiss");

            var otherForm = Resummon(owner, Drudge);
            Assert.IsFalse(HasEnchantment(otherForm, SpellA), "another form starts clean");

            // CONTROL: the original form still gets them (the other form's summon did not consume them)
            Assert.IsTrue(HasEnchantment(Resummon(owner), SpellA), "CONTROL: the same form does");
        }

        [TestMethod]
        public void A_different_account_does_not_get_them()
        {
            var ann = FightingMuleTestKit.BarePlayer(9901, "Ann");
            var bob = FightingMuleTestKit.BarePlayer(9902, "Bob");
            BuffedMule(ann, SpellA, 1800, 1200).EndNow("dismiss");

            Assert.IsFalse(HasEnchantment(Resummon(bob), SpellA), "another account's mule of the same form starts clean");
            Assert.IsTrue(HasEnchantment(Resummon(ann), SpellA), "CONTROL: the owner's does");
        }

        [TestMethod]
        public void A_buff_survives_a_death_and_vitals_do_not()
        {
            var owner = FightingMuleTestKit.BarePlayer(9901, "Ann");
            var first = BuffedMule(owner, SpellA, 1800, 1200);

            // a death: the combat-pet death hook (CombatPet.OnDeath -> OnMuleDied) and then the NoCorpse creature leaves the world. ACE clears a
            // creature's enchantments on no death (only Player_Death calls RemoveAllEnchantments), so the registry is still whole at Destroy.
            first.Health.Current = 0;
            first.OnMuleDied();
            Assert.IsTrue(HasEnchantment(first, SpellA), "fixture: the dead mule still carries it");
            first.Destroy();

            clock += 100;
            var again = Resummon(owner);

            Assert.IsTrue(HasEnchantment(again, SpellA), "a death does not clear the buffs");
            Assert.AreEqual(500.0, Remaining(again, SpellA), 0.001);
            Assert.AreEqual(again.Health.MaxValue, again.Health.Current, "heal state is NOT kept: it spawns at full health");
        }

        [TestMethod]
        public void Only_running_beneficial_buffs_cast_by_someone_else_are_kept()
        {
            var owner = FightingMuleTestKit.BarePlayer(9901, "Ann");
            var mule = DuelKit.Mule(owner, "10.0.0.1");

            Buff(mule, 4501, owner.Guid.Full, 1800, 0);                              // kept
            Buff(mule, 4502, mule.Guid.Full, 1800, 0);                               // cast by the mule on itself: re-cast on spawn, not kept
            Buff(mule, 4503, owner.Guid.Full, -1, 0);                                // permanent (an equip effect): not kept
            Buff(mule, 4504, owner.Guid.Full, 1800, 0, beneficial: false);           // a debuff: not kept
            Buff(mule, 4505, owner.Guid.Full, 100, 100);                             // already expired: not kept
            Buff(mule, 40000, owner.Guid.Full, 1800, 0);                             // a cooldown / item entry id: not kept

            var kept = MuleBuffStore.Select(mule.Biota.PropertiesEnchantmentRegistry, mule.Guid.Full).Select(r => r.SpellId).ToList();

            CollectionAssert.AreEqual(new[] { 4501 }, kept);
        }

        [TestMethod]
        public void Layers_are_reassigned_without_a_clash_when_the_fresh_mule_already_has_the_spell()
        {
            var owner = FightingMuleTestKit.BarePlayer(9901, "Ann");
            var bob = FightingMuleTestKit.BarePlayer(9902, "Bob");

            // the fresh mule is up first, already holding layer 1 of the same spell (a self-cast from its own book)
            var fresh = Resummon(owner);
            Buff(fresh, SpellA, fresh.Guid.Full, 1800, 0, layer: 1);

            var first = DuelKit.Mule(owner, "10.0.0.1");
            Buff(first, SpellA, owner.Guid.Full, 1800, 600, layer: 1);
            Buff(first, SpellA, bob.Guid.Full, 1800, 300, layer: 2);
            first.EndNow("dismiss");

            Assert.AreEqual(2, fresh.RestoreSavedBuffs(), "both casters' buffs came back");

            var rows = Rows(fresh, SpellA);
            Assert.AreEqual(3, rows.Count, "the self-cast and the two restored");
            Assert.AreEqual(3, rows.Select(r => (int)r.LayerId).Distinct().Count(), "no two share a (spell, layer) key, which the shard table cannot store");
            Assert.AreEqual(3, rows.Select(r => r.CasterObjectId).Distinct().Count(), "and every caster is kept");
        }

        private static PropertiesEnchantmentRegistry Row(int spell, ushort layer, uint caster, double duration, double startTime) => new PropertiesEnchantmentRegistry
        {
            SpellId = spell,
            LayerId = layer,
            CasterObjectId = caster,
            Duration = duration,
            StartTime = startTime,
            StatModType = EnchantmentTypeFlags.Beneficial | EnchantmentTypeFlags.Skill,
            StatModKey = (uint)Skill.MeleeDefense,
            StatModValue = 20,
        };

        [TestMethod]
        public void Concurrent_summons_take_each_saved_buff_exactly_once()
        {
            // a summon (owner's thread) and a despawn (mule's thread) race on one key: the saved set goes to exactly one taker
            for (var round = 0; round < 50; round++)
            {
                MuleBuffStore.Save(9901, DuelKit.Lugian, new[] { Row(SpellA, 1, 0x50000001, 1800, -100) }, 0);

                var taken = 0;
                using var barrier = new Barrier(8);
                var threads = Enumerable.Range(0, 8).Select(_ => new Thread(() =>
                {
                    barrier.SignalAndWait();
                    if (MuleBuffStore.Take(9901, DuelKit.Lugian).Count > 0)
                        Interlocked.Increment(ref taken);
                })).ToList();

                threads.ForEach(t => t.Start());
                threads.ForEach(t => t.Join());

                Assert.AreEqual(1, taken, $"round {round}: one taker");
            }
        }

        // ---- review M2: a late end of the OLD mule never re-saves --------------------------------------------------------------

        [TestMethod]
        public void An_old_mules_late_destroy_does_not_overwrite_the_replacements_buffs()
        {
            var owner = FightingMuleTestKit.BarePlayer(9901, "Ann");

            // the old mule A: its buffs are saved the moment its end is queued (QueueEndCombatMule), on the owner's thread
            var oldMule = BuffedMule(owner, SpellA, 1800, 1200);
            oldMule.SaveBuffsForResummon();

            // the replacement B spawns at once, takes them, is buffed with something new, and itself ends (so its buffs are saved)
            var replacement = Resummon(owner);
            Assert.IsTrue(HasEnchantment(replacement, SpellA), "fixture: the replacement took the old mule's buff");
            Buff(replacement, SpellB, owner.Guid.Full, 1800, 0);
            replacement.EndNow("dismiss");

            // only now does the old mule's queued end run (its landblock was slow): it must not put its stale rows over B's
            oldMule.Destroy();

            var third = Resummon(owner);
            Assert.IsTrue(HasEnchantment(third, SpellB), "the replacement's newer buff survived the old mule's late destroy");
            Assert.IsTrue(HasEnchantment(third, SpellA), "and so did the buff it carried over");
        }

        [TestMethod]
        public void A_mule_that_was_never_saved_ahead_still_saves_once_in_its_destroy()
        {
            // CONTROL: the flag only stops a SECOND save - the ordinary end (no QueueEndCombatMule ahead of it) still keeps the buffs
            var owner = FightingMuleTestKit.BarePlayer(9901, "Ann");
            var mule = BuffedMule(owner, SpellA, 1800, 1200);

            mule.Destroy();

            Assert.IsTrue(HasEnchantment(Resummon(owner), SpellA), "a lone Destroy saved");
        }

        // ---- review M3: the store does not hoard dead rows -------------------------------------------------------------------

        [TestMethod]
        public void A_save_sweeps_every_expired_key_and_drops_an_empty_one()
        {
            var ann = FightingMuleTestKit.BarePlayer(9901, "Ann");
            var bob = FightingMuleTestKit.BarePlayer(9902, "Bob");

            // Ann's mule ends with 100 s of buff left, and she never summons it again
            BuffedMule(ann, SpellA, 1800, 1700).EndNow("dismiss");
            Assert.AreEqual(1, MuleBuffStore.SavedCount(9901, DuelKit.Lugian), "fixture: kept while it runs");

            clock += 500;

            // another account's mule ends: its save sweeps Ann's dead key out (nobody asked for it)
            BuffedMule(bob, SpellA, 1800, 0).EndNow("dismiss");

            Assert.AreEqual(0, MuleBuffStore.SavedCount(9901, DuelKit.Lugian), "Ann's expired key is gone");
            Assert.AreEqual(1, MuleBuffStore.SavedCount(9902, DuelKit.Lugian), "CONTROL: Bob's live buff is kept");

            // and a mule that ends with nothing worth keeping leaves no key (and clears its old one)
            var again = Resummon(bob);
            Assert.IsTrue(HasEnchantment(again, SpellA));
            again.Biota.PropertiesEnchantmentRegistry.Clear();
            again.EndNow("dismiss");
            Assert.AreEqual(0, MuleBuffStore.SavedCount(9902, DuelKit.Lugian), "an empty list is never stored");
        }

        // ---- review M5: a restored max-health buff is in the restamp -----------------------------------------------------------

        private static FightingMule SpawnPlain(Player owner)
        {
            // as DuelKit.Mule builds one, but WITHOUT its trailing "Health.Current = MaxValue", which would hide the restamp's own result
            FightingMule.EnterWorldSeam = m => false;
            FightingMule.HouseholdKeyOf = o => "10.0.0.1";

            var shaped = FightingMuleWeenie.Shape(FightingMuleTestKit.MuleBase(), null, MuleArchetype.Melee, null, null, Array.Empty<int>());
            var mule = new FightingMule(shaped, new ObjectGuid(0x7E3F0000 + nextSpawn++));
            mule.InitAsCombatMule(owner, MuleArchetype.Melee, DuelKit.Lugian, 1);
            return mule;
        }

        private static uint nextSpawn;

        [TestMethod]
        public void A_restored_max_health_buff_is_in_effect_after_the_spawn_restamp()
        {
            var owner = FightingMuleTestKit.BarePlayer(9901, "Ann");

            var plain = SpawnPlain(owner);
            var plainMax = plain.Health.MaxValue;
            Assert.AreEqual(plainMax, plain.Health.Current, "fixture: a fresh mule spawns at full health");
            plain.EndNow("dismiss");

            // 100 extra max health, 600 s left, saved for the account's next Lugian
            var row = new PropertiesEnchantmentRegistry
            {
                SpellId = SpellA,
                LayerId = 1,
                Duration = 1800,
                StartTime = -1200,
                CasterObjectId = owner.Guid.Full,
                StatModType = EnchantmentTypeFlags.SecondAtt | EnchantmentTypeFlags.Additive | EnchantmentTypeFlags.SingleStat | EnchantmentTypeFlags.Beneficial,
                StatModKey = (uint)PropertyAttribute2nd.MaxHealth,
                StatModValue = 100,
            };
            MuleBuffStore.Save(9901, DuelKit.Lugian, new[] { row }, 0);

            var buffed = SpawnPlain(owner);

            Assert.AreEqual(plainMax + 100, buffed.Health.MaxValue, "the buff is in effect: the restamp did not overwrite it, nor count it twice");
            Assert.AreEqual(buffed.Health.MaxValue, buffed.Health.Current, "and the mule spawns at FULL health of the buffed maximum (restored before ApplyLevel, so the restamp sizes health against it)");
            Assert.AreEqual(600.0, Remaining(buffed, SpellA), 0.001, "with what was left of it");
        }

        [TestMethod]
        public void A_restore_goes_through_the_enchantment_manager_and_runs_its_hooks()
        {
            var owner = FightingMuleTestKit.BarePlayer(9901, "Ann");
            var mule = SpawnPlain(owner);
            var before = mule.DebuffFeedVersion;
            mule.ChangesDetected = false;

            MuleBuffStore.Save(9901, DuelKit.Lugian, new[] { Row(SpellA, 1, owner.Guid.Full, 1800, -1200) }, 0);

            Assert.AreEqual(1, mule.RestoreSavedBuffs());

            Assert.IsTrue(mule.DebuffFeedVersion > before, "the debuff feed was told (the manager's cache invalidation ran)");
            Assert.IsTrue(mule.ChangesDetected, "the object is flagged as changed (A_restored_max_health_buff_... proves the stat effect is live at once)");

            // the production call is the manager's, and FightingMule writes no registry row itself (DebuffFeedHookCoverageTests scans the same)
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/FightingMule.cs"), "internal int RestoreSavedBuffs()");
            StringAssert.Contains(body, "EnchantmentManager.AddRestoredEnchantments(rows)");
            Assert.IsFalse(body.Contains("AddEnchantmentAtFreeLayer"));
        }

        [TestMethod]
        public void Every_end_saves_and_every_spawn_restores_before_the_restamp()
        {
            // Destroy is the one place every despawn passes (dismiss, death, logout, portal, leash, refused area, replacement, failed placement)
            var destroy = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/WorldObject.cs"), "public void Destroy(bool raiseNotifyOfDestructionEvent = true, bool fromLandblockUnload = false)");
            var mule = destroy.IndexOf("if (this is FightingMule dyingMule)", StringComparison.Ordinal);
            Assert.IsTrue(mule >= 0);
            Assert.IsTrue(destroy.IndexOf("dyingMule.SaveBuffsForResummon();", StringComparison.Ordinal) > mule, "Destroy saves the mule's buffs");

            // the owner's thread saves ahead of the queued end, so a replacement summon that follows at once still finds them
            var queue = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_FightingMule.cs"), "internal void QueueEndCombatMule(string reason)");
            var save = queue.IndexOf("mule.SaveBuffsForResummon();", StringComparison.Ordinal);
            Assert.IsTrue(save >= 0, "QueueEndCombatMule saves");
            Assert.IsTrue(queue.IndexOf("mule.EnqueueAction(", StringComparison.Ordinal) > save, "before the end is queued");

            // the restore is in the spawn, ahead of ApplyLevel so a max-health buff is in the size the restamp works from
            var init = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/FightingMule.cs"), "internal bool InitAsCombatMule(Player owner, MuleArchetype? archetype, uint formWcid, int level, IReadOnlyList<PropertiesCreateList> wornRows = null)");
            // the restore and the level stamp live in StampForCombat (shared with the offline mule build), which stamps the owner's key first and the spawn calls
            var stamp = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/FightingMule.cs"), "internal void StampForCombat(MuleArchetype? archetype, uint formWcid, int level, Player owner = null, IReadOnlyList<PropertiesCreateList> wornRows = null)");
            var restore = stamp.IndexOf("RestoreSavedBuffs();", StringComparison.Ordinal);
            Assert.IsTrue(restore >= 0, "the spawn restores");
            Assert.IsTrue(stamp.IndexOf("ApplyLevel(level);", StringComparison.Ordinal) > restore);
            Assert.IsTrue(stamp.IndexOf("FormWcid = MuleFormKey.Of(formWcid);", StringComparison.Ordinal) >= 0 && stamp.IndexOf("FormWcid = MuleFormKey.Of(formWcid);", StringComparison.Ordinal) < restore, "the form is stamped before the restore reads it");
            Assert.IsTrue(init.Contains("StampForCombat(archetype, formWcid, level, owner, wornRows);"), "the spawn runs the combat stamp with its owner");
            var key = stamp.IndexOf("OwnerAccountId = owner.Account", StringComparison.Ordinal);
            Assert.IsTrue(key >= 0 && key < restore, "the (account, form) key is stamped before the saved buffs are read");
        }
    }
}
