using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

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

namespace ACE.Server.Tests
{
    /// <summary>
    /// Fighting Mules, Task 8: the gates that keep a mule from ever hurting a player, and the pet-buff exclusions.
    ///
    /// WHAT IS ASSERTED. Player.TakeDamage is the sink every route to a player ends in, so the backstop tests call it directly with each
    /// kind of source a mule produces (the mule itself for melee and missiles, a projectile it launched for bolts and arrows) and assert
    /// on what it returns and on the player's health. The routes ahead of the sink are asserted on the gates they ask: Creature.CanDamage
    /// (every projectile and area spell: SpellProjectile.OnCollideObject and the splash loops ask it) and the direct-cast gate in
    /// HandleCastSpell. A plain monster is the CONTROL for the backstop: it is not swallowed by an early return, so the mule's refusal is
    /// the backstop and not something earlier in TakeDamage.
    /// </summary>
    [TestClass]
    public class FightingMuleDamageGateTests
    {
        private const string MagicFile = "Source/ACE.Server/WorldObjects/WorldObject_Magic.cs";
        private const string DeathFile = "Source/ACE.Server/WorldObjects/Creature_Death.cs";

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
        }

        [TestCleanup]
        public void Cleanup()
        {
            FightingMuleRegistry.ResetForTests();
            FightingMule.ResetSeams();
        }

        /// <summary>The bare test player's health (FightingMuleTestKit.BarePlayer: 100); its MaxValue needs attribute formulas a bare player lacks.</summary>
        private const uint FullHealth = 100;

        private static (int Returned, bool Threw, uint Health) Hit(Player player, WorldObject source)
        {
            player.Health.Current = FullHealth;

            try
            {
                var returned = player.TakeDamage(source, DamageType.Slash, 50f, BodyPart.Chest);
                return (returned, false, player.Health.Current);
            }
            catch (Exception)
            {
                return (0, true, player.Health.Current);
            }
        }

        private static WorldObject Projectile(WorldObject source)
        {
            var weenie = new Weenie
            {
                WeenieClassId = 996990,
                WeenieType = WeenieType.Ammunition,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Arrow" } },
            };

            return new Ammunition(weenie, new ObjectGuid(0x7E3F0000)) { ProjectileSource = source };
        }

        [TestMethod]
        public void Mule_melee_never_damages_player()
        {
            var ann = FightingMuleTestKit.BarePlayer(9801, "Ann");
            var target = FightingMuleTestKit.BarePlayer(9802, "Bob");
            var mule = DuelKit.Mule(ann, "10.0.0.1");

            // CONTROL: a plain monster's hit is not turned away by anything before the backstop (it applies, or it reaches deep enough that
            // a bare test player cannot take it). If this ever returned 0 untouched, the mule cases below would prove nothing.
            var control = Hit(target, DuelKit.Monster());
            Assert.IsTrue(control.Threw || control.Returned != 0 || control.Health < FullHealth, "the control hit got past the early returns");

            foreach (var victim in new[] { ann, target })
            {
                var result = Hit(victim, mule);

                Assert.IsFalse(result.Threw, "refused at the gate, before anything else runs");
                Assert.AreEqual(0, result.Returned, "the mule's melee reaches the owner and a stranger alike and does nothing");
                Assert.AreEqual(FullHealth, result.Health, "health untouched");
            }
        }

        [TestMethod]
        public void Mule_missile_never_damages_player()
        {
            var ann = FightingMuleTestKit.BarePlayer(9801, "Ann");
            var target = FightingMuleTestKit.BarePlayer(9802, "Bob");
            var mule = DuelKit.Mule(ann, "10.0.0.1", archetype: MuleArchetype.Missile);

            // an arrow that stray-collides with a player is the projectile, whose ProjectileSource is the mule
            var arrow = Projectile(mule);

            foreach (var victim in new[] { ann, target })
            {
                var result = Hit(victim, arrow);

                Assert.IsFalse(result.Threw);
                Assert.AreEqual(0, result.Returned);
                Assert.AreEqual(FullHealth, result.Health);
            }

            // CONTROL: the same projectile fired by a plain monster is not refused early
            var control = Hit(target, Projectile(DuelKit.Monster()));
            Assert.IsTrue(control.Threw || control.Returned != 0 || control.Health < FullHealth);
        }

        [TestMethod]
        public void Mule_spell_never_damages_player()
        {
            var ann = FightingMuleTestKit.BarePlayer(9801, "Ann");
            var stranger = FightingMuleTestKit.BarePlayer(9802, "Bob");
            var mule = DuelKit.Mule(ann, "10.0.0.1", archetype: MuleArchetype.Caster);

            // 1. a bolt, ring or wall launched by the mule: SpellProjectile.OnCollideObject asks the caster's CanDamage before anything lands
            Assert.IsFalse(mule.CanDamage(ann), "its owner");
            Assert.IsFalse(mule.CanDamage(stranger), "another player, including a PK one");

            // and the sink behind it, for the projectile as the source
            var bolt = Projectile(mule);
            Assert.AreEqual(0, Hit(ann, bolt).Returned);

            // 2. a spell that does not fly (drain, debuff, dispel) goes through HandleCastSpell's gate
            Assert.IsTrue(FightingMule.RefusesHarmfulCast(mule, ann, true), "a harmful direct cast at the owner");
            Assert.IsTrue(FightingMule.RefusesHarmfulCast(mule, stranger, true), "at a stranger");
            Assert.IsFalse(FightingMule.RefusesHarmfulCast(mule, ann, false), "its own heals and buffs on the owner are untouched");
            Assert.IsFalse(FightingMule.RefusesHarmfulCast(mule, DuelKit.Monster(), true), "a harmful cast at a monster is the point of the mule");
            Assert.IsFalse(FightingMule.RefusesHarmfulCast(DuelKit.Monster(), ann, true), "the gate is the mule's: any other caster is unchanged");

            // 2b. the projectile gate itself: SpellProjectile.OnCollideObject is the ONLY thing between a mule's bolt and a player (spell damage
            // is written straight to the vital, never through Player.TakeDamage), so the CanDamage ask is pinned ahead of the damage maths
            var collide = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/SpellProjectile.cs"), "public override void OnCollideObject(WorldObject target)");
            var flat = string.Join(" ", collide.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)).Replace("  ", " ");
            while (flat.Contains("  "))
                flat = flat.Replace("  ", " ");

            var canDamage = flat.IndexOf("if (sourceCreature != null && !sourceCreature.CanDamage(creatureTarget)) return;", StringComparison.Ordinal);
            var maths = flat.IndexOf("CalculateDamage(ProjectileSource, creatureTarget", StringComparison.Ordinal);
            var apply = flat.IndexOf("DamageTarget(creatureTarget", StringComparison.Ordinal);
            Assert.IsTrue(canDamage >= 0, "OnCollideObject asks the source's CanDamage and returns when it refuses");
            Assert.IsTrue(maths > canDamage && apply > canDamage, "and it asks before any damage is worked out or applied");

            // 3. the gate is actually asked, ahead of the spell switch (a direct cast needs a real spell and a world, so this is the source pin)
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read(MagicFile), "protected bool HandleCastSpell(");
            var gate = body.IndexOf("FightingMule.RefusesHarmfulCast(this, targetCreature ?? target, spell.IsHarmful)", StringComparison.Ordinal);
            var sw = body.IndexOf("switch (spell.MetaSpellType)", StringComparison.Ordinal);
            Assert.IsTrue(gate >= 0, "HandleCastSpell asks the mule gate");
            Assert.IsTrue(sw > gate, "and before it builds any effect");
        }

        [TestMethod]
        public void Plain_pet_cannot_damage_mule()
        {
            var ann = FightingMuleTestKit.BarePlayer(9801, "Ann");
            var bob = FightingMuleTestKit.BarePlayer(9802, "Bob");
            var mule = DuelKit.Mule(ann, "10.0.0.1");
            var plain = FightingMuleTestKit.PetOf(bob);

            Assert.IsFalse(plain.CanDamage(mule), "a plain pet never hurts a mule");
            Assert.IsFalse(mule.CanDamage(plain), "nor a mule a plain pet");

            // CONTROL: the same two creatures are not simply refusing everything; a mule may damage a monster, and a hostile mule another mule
            Assert.IsTrue(mule.CanDamage(DuelKit.Monster()));

            var enemy = DuelKit.Mule(bob, "10.0.0.2", 55f);
            Assert.IsTrue(mule.CanDamage(enemy), "the one pet-vs-pet exception: a hostile mule");
            Assert.IsTrue(enemy.CanDamage(mule));

            // not every pair of mules: same account, same address, a form that cannot fight, another instance
            Assert.IsFalse(mule.CanDamage(DuelKit.Mule(FightingMuleTestKit.BarePlayer(9801, "Ann2"), "10.0.0.9", 55f)), "same account");
            Assert.IsFalse(mule.CanDamage(DuelKit.Mule(FightingMuleTestKit.BarePlayer(9803, "Cat"), "10.0.0.1", 55f)), "same address");
            Assert.IsFalse(mule.CanDamage(DuelKit.Mule(FightingMuleTestKit.BarePlayer(9804, "Dee"), "10.0.0.4", 55f, archetype: null)), "passive");
            Assert.IsFalse(mule.CanDamage(DuelKit.Mule(FightingMuleTestKit.BarePlayer(9805, "Eve"), "10.0.0.5", 55f, instance: 3)), "other instance");
        }

        [TestMethod]
        public void Player_cannot_damage_other_players_mule()
        {
            var ann = FightingMuleTestKit.BarePlayer(9801, "Ann");
            var bob = FightingMuleTestKit.BarePlayer(9802, "Bob");
            var mule = DuelKit.Mule(ann, "10.0.0.1");

            Assert.IsFalse(bob.CanDamage(mule), "a stranger cannot attack it");
            Assert.IsFalse(ann.CanDamage(mule), "nor can its owner");

            // CONTROL: a player may still damage a monster
            Assert.IsTrue(bob.CanDamage(DuelKit.Monster()));
        }

        [TestMethod]
        public void Mule_kill_fills_owner_effigy()
        {
            // the kept credit (owner ruling): a mule's killing blow on a monster still resolves to its owner for the pet-kill effects
            // (the three utility weapon mods and the mule-form token, "Beast Effigy", fill) exactly as any combat pet's does
            var ann = FightingMuleTestKit.BarePlayer(9801, "Ann");
            var mule = DuelKit.Mule(ann, "10.0.0.1");
            var plain = FightingMuleTestKit.PetOf(ann);

            var drudge = DuelKit.Monster();
            drudge.DamageHistory.Add(mule, DamageType.Slash, 1000);

            Assert.AreSame(ann, drudge.ResolveWeaponModPetOwner(drudge.DamageHistory.LastDamager), "the mule's kill pays its owner");

            var control = DuelKit.Monster();
            control.DamageHistory.Add(plain, DamageType.Slash, 1000);
            Assert.AreSame(ann, control.ResolveWeaponModPetOwner(control.DamageHistory.LastDamager), "the same as a plain pet's");

            // and the death hook still passes the effigy to the owner: the pet branch of OnDeath is untouched and carries no mule exclusion
            var onDeath = PooledLootSourceText.MethodBody(PooledLootSourceText.Read(DeathFile), "public virtual DeathMessage OnDeath(DamageHistoryInfo lastDamager, DamageType damageType, bool criticalHit = false)");
            StringAssert.Contains(onDeath, "petOwner.ApplyMuleFormTokenCreatureDeath(this)");
            Assert.IsFalse(onDeath.Contains("FightingMule"), "no mule exclusion crept into the owner effects block");

            // a duel kill pays no effigy and no weapon mod: the victim is a pet, which the rule has always excluded
            var bob = FightingMuleTestKit.BarePlayer(9802, "Bob");
            var victim = DuelKit.Mule(bob, "10.0.0.2", 55f);
            victim.DamageHistory.Add(mule, DamageType.Slash, 100);
            Assert.IsNull(victim.ResolveWeaponModPetOwner(victim.DamageHistory.LastDamager));
        }
    }

    /// <summary>
    /// Fighting Mules final review I2 (design rules 2 and 26) and M4. A mule's level comes from the ACCOUNT, so a low-level alt can field a
    /// high-level mule beside a Drift Tier creature that refuses the alt's pets. The mule must not damage, or target, a gated creature its
    /// OWNER is below (the mirror of TargetLevelGate.RefusesHit), through every sink: CanDamage (spells, rings, volleys), the target pick,
    /// and the creature's own damage intake (melee and missiles). Each test is two-directional: owner below the gate refused, owner at or
    /// above normal, and an ungated creature is the control.
    /// </summary>
    [TestClass]
    public class FightingMuleTargetLevelGateTests
    {
        private const int Gate = 100;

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
        }

        [TestCleanup]
        public void Cleanup()
        {
            FightingMuleRegistry.ResetForTests();
            FightingMule.ResetSeams();
        }

        private static Player OwnerAtLevel(int level, uint account = 9811)
        {
            var owner = FightingMuleTestKit.BarePlayer(account, "Alt" + level);
            owner.Biota.PropertiesInt = new Dictionary<PropertyInt, int> { [PropertyInt.Level] = level };
            return owner;
        }

        private static Creature GatedMonster(int minLevel = Gate)
        {
            var monster = DuelKit.Monster();
            monster.MinPlayerTargetLevel = minLevel;
            return monster;
        }

        private static WorldObject Projectile(WorldObject source)
        {
            var weenie = new Weenie
            {
                WeenieClassId = 996991,
                WeenieType = WeenieType.Ammunition,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Arrow" } },
            };

            return new Ammunition(weenie, new ObjectGuid(0x7E3F0001)) { ProjectileSource = source };
        }

        [TestMethod]
        public void Rule_refuses_a_mule_only_when_its_owner_is_below_the_gate()
        {
            var low = DuelKit.Mule(OwnerAtLevel(20), "10.0.0.1");
            var high = DuelKit.Mule(OwnerAtLevel(150), "10.0.0.2");
            var gated = GatedMonster();

            Assert.IsTrue(TargetLevelGate.RefusesMuleHit(low, gated), "the mule itself");
            Assert.IsTrue(TargetLevelGate.RefusesMuleHit(Projectile(low), gated), "a projectile it launched");
            Assert.IsFalse(TargetLevelGate.RefusesMuleHit(high, gated), "owner above the gate");
            Assert.IsFalse(TargetLevelGate.RefusesMuleHit(low, GatedMonster(0)), "ungated creature");
            Assert.IsFalse(TargetLevelGate.RefusesMuleHit(FightingMuleTestKit.PetOf(OwnerAtLevel(20)), gated), "a plain pet is not this rule's business");
        }

        [TestMethod]
        public void CanDamage_refuses_a_gated_creature_when_the_mules_owner_is_below_it()
        {
            var low = DuelKit.Mule(OwnerAtLevel(20), "10.0.0.1");
            var high = DuelKit.Mule(OwnerAtLevel(150), "10.0.0.2");
            var gated = GatedMonster();

            Assert.IsFalse(low.CanDamage(gated), "owner below: spells, rings and volleys land nothing");
            Assert.IsTrue(high.CanDamage(gated), "owner at or above: normal");
            Assert.IsTrue(low.CanDamage(DuelKit.Monster()), "CONTROL: an ungated creature is damageable by the same low-owner mule");
        }

        [TestMethod]
        public void The_creatures_damage_intake_refuses_a_low_owners_mule_and_its_projectile_and_takes_a_high_owners()
        {
            var low = DuelKit.Mule(OwnerAtLevel(20), "10.0.0.1");
            var high = DuelKit.Mule(OwnerAtLevel(150), "10.0.0.2");

            var gated = GatedMonster();
            var before = gated.Health.Current;

            Assert.AreEqual(0u, gated.TakeDamage(low, DamageType.Slash, 50f, false, IncomingDamageOrigin.DirectHit), "melee");
            Assert.AreEqual(0u, gated.TakeDamage(Projectile(low), DamageType.Pierce, 50f), "missile");
            Assert.AreEqual(before, gated.Health.Current, "nothing was written");
            Assert.IsFalse(gated.DamageHistory.TotalDamage.ContainsKey(low.Guid), "and no kill credit for the refused mule");

            Assert.AreEqual(50u, gated.TakeDamage(high, DamageType.Slash, 50f, false, IncomingDamageOrigin.DirectHit), "owner above the gate: lands");
            Assert.AreEqual(before - 50, gated.Health.Current);

            var control = DuelKit.Monster();
            Assert.AreEqual(50u, control.TakeDamage(low, DamageType.Slash, 50f, false, IncomingDamageOrigin.DirectHit), "CONTROL: ungated, the low-owner mule hits normally");
        }

        [TestMethod]
        public void A_mule_never_picks_a_gated_creature_that_refuses_its_owner_as_a_target()
        {
            var low = DuelKit.Mule(OwnerAtLevel(20), "10.0.0.1");
            var high = DuelKit.Mule(OwnerAtLevel(150), "10.0.0.2");
            var gated = GatedMonster();

            Assert.IsFalse(low.AcceptsPetTarget(gated, false));
            Assert.IsFalse(low.AcceptsPetTarget(gated, true), "never-initiates reaches the same refusal first");
            Assert.IsTrue(high.AcceptsPetTarget(gated, false));
            Assert.IsTrue(low.AcceptsPetTarget(DuelKit.Monster(), false), "CONTROL: an ungated creature is a fine target");
        }

        [TestMethod]
        public void The_projectile_paths_that_do_not_run_through_CanDamage_or_TakeDamage_carry_the_mule_gate()
        {
            // a spell's direct vital write and a missile's collision branch cannot be driven without a world: pin their wiring
            var spell = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/SpellProjectile.cs"),
                "public void DamageTarget(Creature target, float damage, bool critical, bool critDefended, bool overpower)");
            var gate = System.Text.RegularExpressions.Regex.Match(spell, @"if \(TargetLevelGate\.RefusesMuleHit\(ProjectileSource, target\)\)\s*return;");

            Assert.IsTrue(gate.Success, "DamageTarget refuses a low owner's mule spell");
            Assert.IsTrue(spell.IndexOf("UpdateVitalDelta", StringComparison.Ordinal) > gate.Index, "before every vital write");

            StringAssert.Contains(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/ProjectileCollisionHelper.cs"), "TargetLevelGate.RefusesMuleHit(sourceCreature, targetCreature)");
        }

        // ---- M4: a mule's hit through a real damage sink records the MULE, not its owner ---------------------------------------------

        [TestMethod]
        public void A_mules_hit_through_the_real_damage_intake_records_the_mule_as_the_damager_not_the_owner()
        {
            var owner = OwnerAtLevel(150);
            var mule = DuelKit.Mule(owner, "10.0.0.1");
            var monster = DuelKit.Monster();

            Assert.AreEqual(50u, monster.TakeDamage(mule, DamageType.Slash, 50f, false, IncomingDamageOrigin.DirectHit));

            Assert.IsTrue(monster.DamageHistory.TotalDamage.TryGetValue(mule.Guid, out var info), "the mule is the damager");
            Assert.IsFalse(monster.DamageHistory.TotalDamage.ContainsKey(owner.Guid), "the owner is not");
            Assert.IsTrue(info.IsFightingMule);
            Assert.AreEqual(DuelKit.Lugian, info.MuleFormWcid);
            Assert.AreEqual(50u, info.TotalDamage);

            // a second hit accumulates on the same mule entry
            Assert.AreEqual(25u, monster.TakeDamage(mule, DamageType.Pierce, 25f, false, IncomingDamageOrigin.DirectHit));
            Assert.AreEqual(75u, monster.DamageHistory.TotalDamage[mule.Guid].TotalDamage);
            Assert.AreEqual(1, monster.DamageHistory.TotalDamage.Count);
        }
    }

    /// <summary>
    /// Fighting Mules, Task 8: pet-buff class abilities never apply to the mule (design rule 12). Each buff site answers "no" for a mule
    /// and, as the control, "yes" for a plain pet, so the exclusion is the only difference.
    /// </summary>
    [TestClass]
    public class FightingMuleBuffExclusionTests
    {
        [TestCleanup]
        public void Cleanup() => FightingMule.ResetSeams();

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            FightingMuleTestKit.EnsureReady();
            DefaultPropertyManager.LoadDefaultProperties();
        }

        [TestMethod]
        public void Jewelry_penetration_does_not_reach_a_mule_but_reaches_a_plain_pet()
        {
            var ann = FightingMuleTestKit.BarePlayer(9801, "Ann");
            var monster = DuelKit.Monster();

            Assert.IsNull(Player.GetPenetrationSource(DuelKit.Mule(ann, "10.0.0.1"), monster));
            Assert.AreSame(ann, Player.GetPenetrationSource(FightingMuleTestKit.PetOf(ann), monster), "control: a plain pet uses its owner's jewelry");
        }

        [TestMethod]
        public void Summoner_focus_does_not_resolve_for_a_mule_but_does_reach_for_a_plain_pet()
        {
            var ann = FightingMuleTestKit.BarePlayer(9801, "Ann");
            var monster = DuelKit.Monster();

            Assert.IsNull(SummonerFocus.ResolvePetFocus(DuelKit.Mule(ann, "10.0.0.1"), monster), "a mule has no focus");

            // CONTROL: a plain pet goes on to read its owner's wielded items, which a bare test player cannot answer; so reaching that read
            // (a throw, or a focus) is what the mule's early return skipped
            object focus = null;
            var reached = false;

            try { focus = SummonerFocus.ResolvePetFocus(FightingMuleTestKit.PetOf(ann), monster); reached = true; }
            catch (Exception) { reached = true; }

            Assert.IsTrue(reached);
        }

        private bool savedAbilitiesEnabled;

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "classAbilityCache")]
        private static extern ref Dictionary<ACE.Server.ClassAbilities.ClassAbilityId, int> AbilityCache(Player player);

        [TestMethod]
        public void Rallying_presence_does_not_reach_a_mule_but_reaches_a_plain_pet()
        {
            savedAbilitiesEnabled = PropertyManager.GetBool("class_abilities_enabled").Item;

            try
            {
                PropertyManager.ModifyBool("class_abilities_enabled", true);

                // a Vanguard owner: Rallying Presence rank 5, standing with its pets
                var ann = FightingMuleTestKit.BarePlayer(9801, "Ann");
                AbilityCache(ann) = new Dictionary<ACE.Server.ClassAbilities.ClassAbilityId, int> { [ACE.Server.ClassAbilities.ClassAbilityId.RallyingPresence] = 5 };
                ann.Location = new Position(0x00900001, 50f, 50f, 0f, 0f, 0f, 0f, 1f, 0);

                var attacker = DuelKit.Monster();
                var plain = FightingMuleTestKit.PetOf(ann);
                plain.Location = new Position(0x00900001, 52f, 50f, 0f, 0f, 0f, 0f, 1f, 0);
                var mule = DuelKit.Mule(ann, "10.0.0.1");

                // CONTROL: the ability is live for this owner, and a plain pet beside it gets the reduction
                var control = ACE.Server.ClassAbilities.Abilities.RallyingPresenceProvider.GetIncomingDamageMod(plain, attacker);
                Assert.IsTrue(control < 1.0f, "control: a plain pet of a Vanguard takes less damage");

                // the mule, in the same spot, against a monster and against another mule: no reduction
                Assert.AreEqual(1.0f, ACE.Server.ClassAbilities.Abilities.RallyingPresenceProvider.GetIncomingDamageMod(mule, attacker));

                var enemy = DuelKit.Mule(FightingMuleTestKit.BarePlayer(9802, "Bob"), "10.0.0.2", 55f);
                Assert.AreEqual(1.0f, ACE.Server.ClassAbilities.Abilities.RallyingPresenceProvider.GetIncomingDamageMod(mule, enemy), "so a duel is never tilted by the owner's ability");
            }
            finally
            {
                PropertyManager.ModifyBool("class_abilities_enabled", savedAbilitiesEnabled);
            }
        }

        [TestMethod]
        public void Pin_reduction_does_not_reach_a_mule_but_reaches_a_plain_pet()
        {
            var ann = FightingMuleTestKit.BarePlayer(9801, "Ann");
            var monster = DuelKit.Monster();
            var mule = DuelKit.Mule(ann, "10.0.0.1");

            // CONTROL: the shared pin gate is live for a plain pet and a player defender
            Assert.IsTrue(ACE.Server.ClassAbilities.PinReductionMath.AppliesTo(monster, FightingMuleTestKit.PetOf(ann)), "control: a pinned monster is cut toward a plain pet");
            Assert.IsTrue(ACE.Server.ClassAbilities.PinReductionMath.AppliesTo(monster, ann), "control: and toward a player");

            Assert.IsFalse(ACE.Server.ClassAbilities.PinReductionMath.AppliesTo(monster, mule), "a pinned monster deals full damage to a mule");
        }

        [TestMethod]
        public void Umbral_siphon_and_empowered_summons_leech_never_heal_a_mule()
        {
            var ann = FightingMuleTestKit.BarePlayer(9801, "Ann");
            var mule = DuelKit.Mule(ann, "10.0.0.1");
            mule.Health.Current = 10;

            mule.ApplyUmbralSiphonLeech(500);
            mule.ApplyEmpoweredSummonsLeech(500);

            Assert.AreEqual(10u, mule.Health.Current, "nothing leeched, and the owner's ability was never even read");

            // CONTROL: a plain pet reads its owner's ability on the same call (a bare owner cannot answer it)
            var plain = FightingMuleTestKit.PetOf(ann);
            var read = false;

            try { plain.ApplyUmbralSiphonLeech(500); read = plain.Health.Current != 0; }
            catch (Exception) { read = true; }

            Assert.IsTrue(read, "the plain pet got past the early return");
        }

        [TestMethod]
        public void Rallying_presence_and_pinning_shot_player_text_says_mules_are_excluded()
        {
            // F2 (final review): the two descriptions name combat pets, which a mule is not for these abilities (rule 12), so they say so
            StringAssert.Contains(PooledLootSourceText.Read("Source/ACE.Server/ClassAbilities/Abilities/RallyingPresenceAbility.cs"), "\"Fellows and combat pets (not mules) within {v:class_ability_rallyingpresence_radius|num} metres take less \"");
            StringAssert.Contains(PooledLootSourceText.Read("Source/ACE.Server/ClassAbilities/Abilities/PinningShotAbility.cs"), "on players and combat pets (not mules) deal {v:class_ability_pinningshot_damage_reduction|pct}% ");
        }

        [TestMethod]
        public void Soul_tether_spell_site_excludes_a_mule()
        {
            // the spell-damage site cannot be driven without a world; its guard is pinned in source (the melee site is CombatPet.TakeDamage)
            var source = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/SpellProjectile.cs");
            StringAssert.Contains(source, "if (target is CombatPet soulTetherPet && !soulTetherPet.IsHuntersEcho && !(soulTetherPet is FightingMule))");
        }
    }
}
