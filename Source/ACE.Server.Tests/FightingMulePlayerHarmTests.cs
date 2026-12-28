using System;
using System.Collections.Generic;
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
using ACE.Server.MonsterEffects;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;

using DatSpellBase = ACE.DatLoader.Entity.SpellBase;
using DbSpell = ACE.Database.Models.World.Spell;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Fighting Mules, owner ruling 2026-12-17 part 2: NO player ever damages a combat mule (their own, another player's, PK or not), by any
    /// route; monster and other-mule damage to a mule is unchanged.
    ///
    /// HOW EACH ROUTE IS PROVED. The routes that end in Creature.TakeDamage (melee, a cleave's secondary swing, a missile and a multi-shot
    /// arrow, a damage rider, a thorns or reflect return, a class-ability proc, a player's projectile as the source) are driven through
    /// the real CombatPet.TakeDamage with the source each one passes. The routes that write a vital directly are driven through their own
    /// sink: SpellProjectile.DamageTarget (bolt, arc, blast, ring, wall, volley and streak all end there), and the direct-cast gate
    /// (Harm, drains, debuffs, dispels, DoT enchantments cast straight at the mule). The target COLLECTIONS (cleave, multi-shot, every AoE
    /// loop) and the per-caster DoT tick need a physics world or a landblock that a unit test cannot build, so they are pinned on source
    /// text, with the refusal each one asks driven directly. A plain monster is the CONTROL on every route: the same call still lands.
    /// </summary>
    [TestClass]
    public class FightingMulePlayerHarmTests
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

            // a mule that dies hands its end to its owner's thread; a bare test owner has no action queue
            FightingMule.OnOwnerThread = (owner, action) => action();
        }

        [TestCleanup]
        public void Cleanup()
        {
            FightingMuleRegistry.ResetForTests();
            FightingMule.ResetSeams();
        }

        // ---- fixtures ------------------------------------------------------------------------------------------------------------

        private static WorldObject Projectile(WorldObject source)
        {
            var weenie = new Weenie
            {
                WeenieClassId = 996980,
                WeenieType = WeenieType.Ammunition,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Arrow" } },
            };

            return new Ammunition(weenie, new ObjectGuid(0x7E3F0100)) { ProjectileSource = source };
        }

        private static Creature FreshMonster() => DuelKit.Monster();

        /// <summary>What a route landed on <paramref name="victim"/>: the returned damage and the health left.</summary>
        private static (uint Returned, uint Health) Hit(Creature victim, WorldObject source, DamageType type, IncomingDamageOrigin origin)
        {
            var before = victim.Health.Current;
            var returned = ((Creature)victim).TakeDamage(source, type, 50f, false, origin);
            Assert.IsTrue(victim.Health.Current <= before);
            return (returned, victim.Health.Current);
        }

        private static void AssertRefusedOnMuleButLandsOnMonster(Player attacker, WorldObject source, string route, DamageType type = DamageType.Slash, IncomingDamageOrigin origin = IncomingDamageOrigin.DirectHit)
        {
            var owner = FightingMuleTestKit.BarePlayer(9811, "Owner");
            var mule = DuelKit.Mule(owner, "10.0.0.1");
            var full = mule.Health.Current;

            var onMule = Hit(mule, source, type, origin);
            Assert.AreEqual(0u, onMule.Returned, $"{route}: nothing lands on a mule");
            Assert.AreEqual(full, onMule.Health, $"{route}: the mule's health is untouched");
            Assert.IsFalse(mule.DamageHistory.TotalDamage.ContainsKey(attacker.Guid), $"{route}: no damage record, so no kill credit");

            // CONTROL: the same call, with the same source, on a plain monster lands (so the zero above is the mule rule, not an early return)
            var monster = FreshMonster();
            var onMonster = Hit(monster, source, type, origin);
            Assert.AreEqual(50u, onMonster.Returned, $"{route}: CONTROL - the same hit lands on a monster");
            Assert.AreEqual(monster.Health.MaxValue - 50u, onMonster.Health, $"{route}: CONTROL - and costs it health");
        }

        // ---- the rule --------------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void The_rule_names_a_player_or_a_players_projectile_against_a_mule_and_nothing_else()
        {
            var ann = FightingMuleTestKit.BarePlayer(9801, "Ann");
            var bob = FightingMuleTestKit.BarePlayer(9802, "Bob");
            var mule = DuelKit.Mule(ann, "10.0.0.1");
            var enemy = DuelKit.Mule(bob, "10.0.0.2", 55f);
            var monster = FreshMonster();

            Assert.IsTrue(FightingMule.RefusesPlayerHarm(ann, mule), "its owner");
            Assert.IsTrue(FightingMule.RefusesPlayerHarm(bob, mule), "another account's player");
            Assert.IsTrue(FightingMule.RefusesPlayerHarm(Projectile(bob), mule), "an arrow or bolt a player launched");

            Assert.IsFalse(FightingMule.RefusesPlayerHarm(monster, mule), "a monster hurts a mule as before");
            Assert.IsFalse(FightingMule.RefusesPlayerHarm(Projectile(monster), mule), "a monster's arrow");
            Assert.IsFalse(FightingMule.RefusesPlayerHarm(enemy, mule), "a hostile mule's duel hit");
            Assert.IsFalse(FightingMule.RefusesPlayerHarm(Projectile(enemy), mule), "a hostile mule's bolt");
            Assert.IsFalse(FightingMule.RefusesPlayerHarm(null, mule), "an anonymous DoT tick is judged per caster elsewhere");

            // the victim decides: every other victim is untouched by this rule
            Assert.IsFalse(FightingMule.RefusesPlayerHarm(ann, monster));
            Assert.IsFalse(FightingMule.RefusesPlayerHarm(ann, bob));
            Assert.IsFalse(FightingMule.RefusesPlayerHarm(ann, FightingMuleTestKit.PetOf(ann)), "a plain pet is decided by CanDamage, not this rule");
        }

        // ---- the damage intake: every route that ends in Creature.TakeDamage ---------------------------------------------------------

        [TestMethod]
        public void Player_melee_deals_nothing_to_a_mule_and_lands_on_a_monster()
        {
            var attacker = FightingMuleTestKit.BarePlayer(9802, "Bob");
            AssertRefusedOnMuleButLandsOnMonster(attacker, attacker, "melee (Player.DamageTarget -> TakeDamage DirectHit)");
        }

        [TestMethod]
        public void The_owner_cannot_damage_its_own_mule_either()
        {
            var owner = FightingMuleTestKit.BarePlayer(9811, "Owner");
            var mule = DuelKit.Mule(owner, "10.0.0.1");
            var full = mule.Health.Current;

            Assert.AreEqual(0u, mule.TakeDamage(owner, DamageType.Slash, 50f, false, IncomingDamageOrigin.DirectHit));
            Assert.AreEqual(full, mule.Health.Current);
        }

        [TestMethod]
        public void Cleave_secondary_swing_deals_nothing_to_a_mule()
        {
            // a cleave's extra targets are each hit through Player.DamageTarget -> TakeDamage with the same source as the primary swing
            var attacker = FightingMuleTestKit.BarePlayer(9802, "Bob");
            AssertRefusedOnMuleButLandsOnMonster(attacker, attacker, "cleave secondary (TakeDamage DirectHit from the swinging player)");
        }

        [TestMethod]
        public void Missile_and_multishot_arrows_deal_nothing_to_a_mule()
        {
            var attacker = FightingMuleTestKit.BarePlayer(9802, "Bob");

            // the primary arrow: the projectile is the source and carries the player
            AssertRefusedOnMuleButLandsOnMonster(attacker, Projectile(attacker), "missile (the arrow as source)", DamageType.Pierce);

            // a multi-shot secondary resolves through the shooting player's own DamageTarget (Player.ResolveMultiShotArrowImpact), source = the player
            AssertRefusedOnMuleButLandsOnMonster(attacker, attacker, "multi-shot / multislayer / split-arrow secondary", DamageType.Pierce);
        }

        [TestMethod]
        public void Riders_procs_thorns_and_reflect_returns_deal_nothing_to_a_mule()
        {
            // poison weapon, elemental proficiency, dirty fighting and every class-ability proc call TakeDamage(player, Base, x, false, Secondary);
            // a thorns or reflect return calls attacker.TakeDamage(player, type, x): the same shape. Both orders of the optional arguments are asserted.
            var attacker = FightingMuleTestKit.BarePlayer(9802, "Bob");

            AssertRefusedOnMuleButLandsOnMonster(attacker, attacker, "damage rider / class-ability proc (Secondary)", DamageType.Base, IncomingDamageOrigin.Secondary);
            AssertRefusedOnMuleButLandsOnMonster(attacker, attacker, "thorns / reflect return (default origin)", DamageType.Bludgeon, IncomingDamageOrigin.Secondary);
        }

        [TestMethod]
        public void Dot_credited_to_a_player_applies_nothing_to_a_mule_per_caster()
        {
            // the combined DoT tick reaches TakeDamage with NO source, so the per-caster refusal is the gate: the rule it asks, driven directly
            var ann = FightingMuleTestKit.BarePlayer(9801, "Ann");
            var bob = FightingMuleTestKit.BarePlayer(9802, "Bob");
            var mule = DuelKit.Mule(ann, "10.0.0.1");

            Assert.IsTrue(FightingMule.RefusesPlayerHarm(ann, mule), "the owner's DoT");
            Assert.IsTrue(FightingMule.RefusesPlayerHarm(bob, mule), "a stranger's DoT");
            Assert.IsFalse(FightingMule.RefusesPlayerHarm(bob, FreshMonster()), "CONTROL: the same caster's DoT still counts on a monster");

            // and the loop really asks it, per contribution, before any damage maths
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Managers/EnchantmentManager.cs"),
                "public void ApplyDamageTick(List<PropertiesEnchantmentRegistry> enchantments, DamageType damageType, bool aetheria = false)");
            var gate = Regex.Match(body, @"if \(FightingMule\.RefusesPlayerHarm\(damager, creature\)\)\s*continue;");
            Assert.IsTrue(gate.Success, "ApplyDamageTick skips a player caster's contribution to a mule");
            Assert.IsTrue(body.IndexOf("var resistanceMod = creature.GetResistanceMod(damageType, damager, null);", StringComparison.Ordinal) > gate.Index, "ahead of the damage maths");
            Assert.IsTrue(body.IndexOf("contributions.Add", StringComparison.Ordinal) > gate.Index, "and ahead of the contribution being recorded");
        }

        // ---- the vital writes that bypass TakeDamage -------------------------------------------------------------------------------

        private static void SetInherited(WorldObject wo, string name, object value)
        {
            var field = typeof(WorldObject).GetField(name, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
            Assert.IsNotNull(field, $"WorldObject.{name} was not found by reflection - has it been renamed?");
            field.SetValue(wo, value);
        }

        private static void SetBackingField(object target, string propertyName, object value)
        {
            var field = target.GetType().GetField($"<{propertyName}>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.IsNotNull(field, $"{target.GetType().Name}.<{propertyName}>k__BackingField was not found by reflection");
            field.SetValue(target, value);
        }

        private static Spell WarBolt()
        {
            var spellBase = (DatSpellBase)RuntimeHelpers.GetUninitializedObject(typeof(DatSpellBase));
            SetBackingField(spellBase, "Name", "Test Flame Bolt");
            SetBackingField(spellBase, "School", MagicSchool.WarMagic);
            SetBackingField(spellBase, "Category", SpellCategory.Undef);
            SetBackingField(spellBase, "MetaSpellId", 9998u);
            SetBackingField(spellBase, "MetaSpellType", SpellType.Projectile);
            SetBackingField(spellBase, "Bitfield", 0u);
            SetBackingField(spellBase, "NonComponentTargetType", (uint)ItemType.Creature);

            var spell = (Spell)RuntimeHelpers.GetUninitializedObject(typeof(Spell));
            spell._spellBase = spellBase;
            spell._spell = new DbSpell { EType = (uint)DamageType.Fire };
            return spell;
        }

        private static void DriveProjectile(WorldObject source, Creature target, float damage)
        {
            var projectile = (SpellProjectile)RuntimeHelpers.GetUninitializedObject(typeof(SpellProjectile));
            SetInherited(projectile, "<Biota>k__BackingField", new Biota());
            SetInherited(projectile, "BiotaDatabaseLock", new ReaderWriterLockSlim());
            SetInherited(projectile, "positionCache", new Dictionary<PositionType, Position>());
            SetInherited(projectile, "ephemeralPositions", new Dictionary<PositionType, Position>());

            projectile.ProjectileSource = source;
            projectile.Spell = WarBolt();
            projectile.SpellType = ProjectileSpellType.Bolt;

            using (PropertyCacheSeed.Bool("allow_negative_rating_curve", true))
                projectile.DamageTarget(target, damage, false, false, false);
        }

        [TestMethod]
        public void Spell_projectiles_AoE_and_splash_deal_nothing_to_a_mule_from_a_player()
        {
            // bolt, arc, blast, ring, wall, volley and streak all write the vital in SpellProjectile.DamageTarget and never reach TakeDamage
            var ann = FightingMuleTestKit.BarePlayer(9801, "Ann");
            var bob = FightingMuleTestKit.BarePlayer(9802, "Bob");
            var mule = DuelKit.Mule(ann, "10.0.0.1");
            var full = mule.Health.Current;

            DriveProjectile(bob, mule, 500f);
            Assert.AreEqual(full, mule.Health.Current, "another player's bolt: nothing");

            DriveProjectile(ann, mule, 500f);
            Assert.AreEqual(full, mule.Health.Current, "the owner's own splash: nothing");

            // CONTROL: the same sink with a non-player source lands - on a plain monster and on the mule (monster -> mule is unchanged)
            var monster = FreshMonster();
            DriveProjectile(FreshMonster(), monster, 100f);
            Assert.AreEqual(monster.Health.MaxValue - 100u, monster.Health.Current, "CONTROL: a monster's bolt lands on a monster");

            var step = Math.Max(1u, full / 10);
            DriveProjectile(FreshMonster(), mule, step);
            Assert.IsTrue(mule.Health.Current < full, "a monster's bolt still lands on a mule");
        }

        [TestMethod]
        public void A_player_cannot_damage_a_mule_through_the_AoE_and_collection_gates()
        {
            // SpellAoeAbility, CascadeAbility, NetherBloomAbility and Crimson Harvest build their candidate lists with caster.CanDamage(creature)
            var ann = FightingMuleTestKit.BarePlayer(9801, "Ann");
            var bob = FightingMuleTestKit.BarePlayer(9802, "Bob");
            var mule = DuelKit.Mule(ann, "10.0.0.1");
            var monster = FreshMonster();

            Assert.IsFalse(bob.CanDamage(mule), "a stranger's AoE skips the mule");
            Assert.IsFalse(ann.CanDamage(mule), "the owner's AoE skips it too");
            Assert.IsTrue(bob.CanDamage(monster), "CONTROL: the same caster's AoE still collects a monster");

            foreach (var file in new[] { "WorldObject_Magic.cs" })
                StringAssert.Contains(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/" + file), "!caster.CanDamage(creature)");

            foreach (var file in new[] { "SpellAoeAbility.cs", "CascadeAbility.cs" })
                StringAssert.Contains(PooledLootSourceText.Read("Source/ACE.Server/ClassAbilities/Abilities/" + file), "!caster.CanDamage(creature)");

            StringAssert.Contains(PooledLootSourceText.Read("Source/ACE.Server/ClassAbilities/Abilities/NetherBloomAbility.cs"), "!killer.CanDamage(creature)");

            // the mule rule is named in Player.CanDamage itself, not only inherited from the combat-pet test
            var canDamage = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_Combat.cs"), "public override bool CanDamage(Creature target)");
            StringAssert.Contains(canDamage, "!FightingMule.RefusesPlayerHarm(this, target)");
        }

        [TestMethod]
        public void Cleave_and_multishot_target_collections_skip_mules_before_spending_a_swing_or_arrow()
        {
            // both collections walk the shooter's visible objects through a physics world, so the skip is pinned where it sits in each loop
            var melee = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Creature_Melee.cs"), "public List<Creature> GetCleaveTarget(Creature target, WorldObject weapon)");
            var skipMelee = melee.IndexOf("if (FightingMule.RefusesPlayerHarm(this, creature))", StringComparison.Ordinal);
            Assert.IsTrue(skipMelee >= 0, "GetCleaveTarget skips a mule for a player's swing");
            Assert.IsTrue(melee.IndexOf("cleaveTargets.Add(creature)", StringComparison.Ordinal) > skipMelee, "before the creature is added as a cleave target");
            Assert.IsTrue(melee.IndexOf("GetCylinderDistance(creature)", StringComparison.Ordinal) > skipMelee, "and before the range check that would end the walk");

            var missile = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Creature_Missile.cs"), "public List<Creature> GetMultiShotTargets(Creature target, WorldObject weapon, int totalTargets)");
            var skipMissile = missile.IndexOf("if (FightingMule.RefusesPlayerHarm(this, creature))", StringComparison.Ordinal);
            Assert.IsTrue(skipMissile >= 0, "GetMultiShotTargets skips a mule for a player's volley");
            Assert.IsTrue(missile.IndexOf("multiShotTargets.Add(creature)", StringComparison.Ordinal) > skipMissile, "before the creature is added as an extra target");

            // the rule itself, driven: a player's collection skips a mule, a monster's does not, and a monster is never skipped
            var ann = FightingMuleTestKit.BarePlayer(9801, "Ann");
            var mule = DuelKit.Mule(ann, "10.0.0.1");
            Assert.IsTrue(FightingMule.RefusesPlayerHarm(FightingMuleTestKit.BarePlayer(9802, "Bob"), mule));
            Assert.IsFalse(FightingMule.RefusesPlayerHarm(FightingMuleTestKit.BarePlayer(9802, "Bob"), FreshMonster()), "CONTROL: a monster stays collectable");
        }

        // ---- casts -----------------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void A_harmful_direct_cast_by_a_player_at_a_mule_is_refused_before_it_lands()
        {
            var ann = FightingMuleTestKit.BarePlayer(9801, "Ann");
            var bob = FightingMuleTestKit.BarePlayer(9802, "Bob");
            var mule = DuelKit.Mule(ann, "10.0.0.1");
            var monster = FreshMonster();

            Assert.IsTrue(FightingMule.RefusesHarmfulCast(bob, mule, true), "a stranger's Harm, drain, debuff or dispel");
            Assert.IsTrue(FightingMule.RefusesHarmfulCast(ann, mule, true), "the owner's");
            Assert.IsFalse(FightingMule.RefusesHarmfulCast(bob, mule, false), "a buff or heal is not refused");
            Assert.IsFalse(FightingMule.RefusesHarmfulCast(bob, monster, true), "CONTROL: a harmful cast at a monster is not this gate's business");

            // the mule's own rule is intact: a mule never harms a player directly
            Assert.IsTrue(FightingMule.RefusesHarmfulCast(mule, ann, true));
            Assert.IsFalse(FightingMule.RefusesHarmfulCast(mule, monster, true));
        }

        // ---- what is unchanged: monster -> mule and mule -> mule ------------------------------------------------------------------------

        [TestMethod]
        public void Monster_and_other_mule_damage_to_a_mule_still_lands()
        {
            var ann = FightingMuleTestKit.BarePlayer(9801, "Ann");
            var bob = FightingMuleTestKit.BarePlayer(9802, "Bob");
            var mule = DuelKit.Mule(ann, "10.0.0.1");
            var enemy = DuelKit.Mule(bob, "10.0.0.2", 55f);
            var full = mule.Health.Current;

            // four blows of a tenth of its health each: it lives through all of them
            var step = Math.Max(1u, full / 10);
            Assert.IsTrue(full >= 10, "fixture: a mule with room for four blows");

            Assert.AreEqual(step, mule.TakeDamage(FreshMonster(), DamageType.Slash, step, false, IncomingDamageOrigin.DirectHit), "a monster's blow");
            Assert.AreEqual(step, mule.TakeDamage(Projectile(FreshMonster()), DamageType.Pierce, step), "a monster's arrow");

            // a hostile mule: the duel gate says yes, and the blow lands
            Assert.IsTrue(enemy.CanDamage(mule));
            Assert.AreEqual(step, mule.TakeDamage(enemy, DamageType.Slash, step, false, IncomingDamageOrigin.DirectHit), "the other account's mule");
            Assert.AreEqual(step, mule.TakeDamage(Projectile(enemy), DamageType.Slash, step), "and its arrow");
            Assert.AreEqual(full - 4 * step, mule.Health.Current);
        }

        [TestMethod]
        public void The_chokepoint_runs_before_anything_is_recorded()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/CombatPet.cs"),
                "public override uint TakeDamage(WorldObject source, DamageType damageType, float amount, bool crit = false, IncomingDamageOrigin origin = IncomingDamageOrigin.Secondary)");
            var gate = body.IndexOf("if (FightingMule.RefusesPlayerHarm(source, this))", StringComparison.Ordinal);
            Assert.IsTrue(gate >= 0, "CombatPet.TakeDamage asks the mule rule");
            Assert.IsTrue(body.IndexOf("base.TakeDamage(", StringComparison.Ordinal) > gate, "ahead of every base.TakeDamage call");

            var projectile = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/SpellProjectile.cs"),
                "public void DamageTarget(Creature target, float damage, bool critical, bool critDefended, bool overpower)");
            var vitalGate = projectile.IndexOf("if (FightingMule.RefusesPlayerHarm(ProjectileSource, target))", StringComparison.Ordinal);
            Assert.IsTrue(vitalGate >= 0, "DamageTarget asks the mule rule");
            Assert.IsTrue(projectile.IndexOf("UpdateVitalDelta", StringComparison.Ordinal) > vitalGate, "ahead of the vital write");

            var collide = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/SpellProjectile.cs"), "public override void OnCollideObject(WorldObject target)");
            var collideGate = collide.IndexOf("if (FightingMule.RefusesPlayerHarm(ProjectileSource, creatureTarget))", StringComparison.Ordinal);
            Assert.IsTrue(collideGate >= 0, "OnCollideObject asks the mule rule");
            Assert.IsTrue(collide.IndexOf("CalculateDamage(ProjectileSource, creatureTarget", StringComparison.Ordinal) > collideGate, "before any damage is worked out");
        }
    }
}
