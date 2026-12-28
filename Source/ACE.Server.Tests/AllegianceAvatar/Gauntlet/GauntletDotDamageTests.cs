using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Models;
using ACE.Server.Avatars.Gauntlet;
using ACE.Server.Entity;
using ACE.Server.Entity.Actions;
using ACE.Server.Managers;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.Avatars.Gauntlet
{
    /// <summary>
    /// The damage a DoT tick adds to a Gauntlet run's totals is the health the creature lost. Every test drives the real
    /// EnchantmentManager.ApplyDamageTick (the damagers stand on a bare landblock) against the real ward and mana barrier
    /// effects, down to the vital write in Creature.TakeDamage.
    /// </summary>
    [TestClass]
    public class GauntletDotDamageTests
    {
        private sealed class Sink : IGauntletCreatureOwner, IGauntletContactSink
        {
            public bool IsLive => true;
            public int CurrentWave => 3;
            public double CentreGx => 0;
            public double CentreGy => 0;
            public double Radius => 60;
            public readonly Dictionary<uint, long> Damage = new Dictionary<uint, long>();
            public readonly HashSet<uint> Active = new HashSet<uint>();

            public IEnumerable<Player> OnlineMembersInside() => new List<Player>();
            public void OnGauntletCreatureDied(Creature creature) { }

            public void OnMemberContact(Player member, int wave, bool active, uint damage)
            {
                if (active)
                    Active.Add(member.Guid.Full);

                Damage[member.Guid.Full] = (Damage.TryGetValue(member.Guid.Full, out var sum) ? sum : 0) + damage;
            }

            public long Of(Player p) => Damage.TryGetValue(p.Guid.Full, out var sum) ? sum : 0;
        }

        private bool savedEffects;

        [TestInitialize]
        public void SeedKeys()
        {
            DefaultPropertyManager.LoadDefaultProperties();
            savedEffects = PropertyManager.GetBool("monster_effects_enabled").Item;
            Assert.IsTrue(PropertyManager.ModifyBool("monster_effects_enabled", true));
        }

        [TestCleanup]
        public void RestoreKeys() => PropertyManager.ModifyBool("monster_effects_enabled", savedEffects);

        private static Creature GauntletCreature(Sink sink, string effects)
        {
            var creature = TestCreatures.CreateDefender(maxHealth: 500);
            creature.Health.Current = creature.Health.MaxValue;
            creature.P_Gauntlet = sink;
            creature.P_GauntletWave = 3;

            if (effects != null)
            {
                Assert.IsTrue(creature.ApplyMonsterEffectOverlay(effects), "fixture: the effect attached");
                creature.MonsterEffectHeartbeat();   // arms an on=spawn ward
            }

            return creature;
        }

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "actionQueue")]
        private static extern ref ActionQueue ActionQueueOf(Player player);

        /// <summary>A summoner and their pet; the pet casts the DoT, so no player-only caster maths runs.</summary>
        private static (Player Owner, CombatPet Pet) Summoner(string name)
        {
            var owner = GauntletContactTests.MakeBare<Player>(name);

            // a kill by the pet queues the owner's on-kill effects onto the owner's action queue, which a bare Player lacks.
            // Written through UnsafeAccessor: a reflection write would run Player's type initializer, which needs a server.
            ActionQueueOf(owner) = new ActionQueue();

            var pet = GauntletContactTests.MakeBare<CombatPet>(name + " pet");
            pet.P_PetOwner = owner;
            return (owner, pet);
        }

        /// <summary>One real tick: each caster stands on the creature's landblock with one DoT of the given size.</summary>
        private static void Tick(Creature creature, params (WorldObject Caster, float Amount)[] dots)
        {
            var landblock = (ACE.Server.Entity.Landblock)RuntimeHelpers.GetUninitializedObject(typeof(ACE.Server.Entity.Landblock));
            landblock.Adjacents = new List<ACE.Server.Entity.Landblock>();

            foreach (var name in new[] { "worldObjects", "pendingAdditions", "pendingRemovals" })
            {
                var field = typeof(ACE.Server.Entity.Landblock).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance);
                Assert.IsNotNull(field, $"Landblock.{name} was not found by reflection");
                var set = Activator.CreateInstance(field.FieldType);
                field.SetValue(landblock, set);

                if (name == "worldObjects")
                {
                    var objects = (IDictionary<ObjectGuid, WorldObject>)set;
                    foreach (var (caster, _) in dots)
                        objects[caster.Guid] = caster;
                }
            }

            creature.CurrentLandblock = landblock;

            creature.EnchantmentManager.ApplyDamageTick(
                dots.Select(d => new PropertiesEnchantmentRegistry { CasterObjectId = d.Caster.Guid.Full, StatModValue = d.Amount }).ToList(),
                DamageType.Undef);
        }

        [TestMethod]
        public void PlainCreature_TickCountsTheHealthRemoved_Once()
        {
            var sink = new Sink();
            var creature = GauntletCreature(sink, null);
            var (ann, pet) = Summoner("Ann");
            var before = creature.Health.Current;

            Tick(creature, (pet, 100f));

            var lost = before - creature.Health.Current;
            Assert.IsTrue(lost > 0, "fixture: the tick landed");
            Assert.AreEqual((long)lost, sink.Of(ann), "counted once, not from both the record and the write");
            Assert.IsNull(creature.P_PendingGauntletDotTick);
        }

        [TestMethod]
        public void WardedCreature_TickCountsOnlyWhatGotThroughTheWard()
        {
            var sink = new Sink();
            var creature = GauntletCreature(sink, "ward amount=60 secs=300 on=spawn");
            var (ann, pet) = Summoner("Ann");
            var before = creature.Health.Current;

            Tick(creature, (pet, 40f));

            Assert.AreEqual(before, creature.Health.Current, "fixture: the ward ate the whole first tick");
            Assert.AreEqual(0L, sink.Of(ann), "a fully warded tick adds nothing");
            CollectionAssert.Contains(sink.Active.ToList(), ann.Guid.Full, "and still counts toward a crate");

            Tick(creature, (pet, 40f));

            var lost = before - creature.Health.Current;
            Assert.IsTrue(lost > 0 && lost < 40, $"fixture: the second tick broke the ward part way (lost {lost})");
            Assert.AreEqual((long)lost, sink.Of(ann));
            Assert.IsNull(creature.P_PendingGauntletDotTick);
        }

        [TestMethod]
        public void ManaBarrierCreature_TickCountsTheHealthRemoved()
        {
            var sink = new Sink();
            var creature = GauntletCreature(sink, "manabarrier pct=0.40 silent=true");
            creature.Mana.StartingValue = 1000;
            creature.Mana.Current = 1000;
            var (ann, pet) = Summoner("Ann");
            var before = creature.Health.Current;

            Tick(creature, (pet, 100f));

            var lost = before - creature.Health.Current;
            Assert.IsTrue(creature.Mana.Current < 1000, "fixture: the barrier took part of the tick");
            Assert.IsTrue(lost > 0, "fixture: and the rest landed");
            Assert.AreEqual((long)lost, sink.Of(ann));
        }

        [TestMethod]
        public void TwoDamagers_ShareOneWardedTick_ByRawContribution()
        {
            var sink = new Sink();
            var creature = GauntletCreature(sink, "ward amount=20 secs=300 on=spawn");
            var (ann, annPet) = Summoner("Ann");
            var (bo, boPet) = Summoner("Bo");
            var before = creature.Health.Current;

            Tick(creature, (annPet, 60f), (boPet, 20f));

            var lost = (long)(before - creature.Health.Current);
            Assert.IsTrue(lost > 0 && lost < 80, $"fixture: the ward took part of the shared tick (lost {lost})");
            Assert.AreEqual(lost, sink.Of(ann) + sink.Of(bo), "the shares add up to the health removed");
            Assert.AreEqual(3.0 * sink.Of(bo), sink.Of(ann), 3.0, "split 60 to 20");
        }

        [TestMethod]
        public void KillingTick_IsClampedToTheHealthLeft()
        {
            var sink = new Sink();
            var creature = GauntletCreature(sink, null);
            var (ann, pet) = Summoner("Ann");
            creature.Health.Current = 25;

            // a kill pays XP to every damager's owner, which needs a whole Player: die where kills pay none
            var noXp = (uint)Creature.NoDeathXP_Landblocks.First() << 16 | 0x0001;
            creature.Location = new ACE.Entity.Position(noXp, 50, 50, 0, 0, 0, 0, 1, 0);

            // the death sequence needs physics and a motion table; its re-entry latch stands in for "already dying"
            var latch = typeof(Creature).GetField("dieEntered", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.IsNotNull(latch, "Creature.dieEntered was not found by reflection");
            latch.SetValue(creature, true);

            Tick(creature, (pet, 1000f));

            Assert.AreEqual(0u, creature.Health.Current, "fixture: the tick killed it");
            Assert.AreEqual(25L, sink.Of(ann), "the health that was left, and the killing tick still counts");
            Assert.IsNull(creature.P_PendingGauntletDotTick);
        }

        [TestMethod]
        public void Staging_OnlyForAGauntletCreature_AndOnlyOnItsOwnThread()
        {
            var sink = new Sink();
            var (ann, pet) = Summoner("Ann");
            var stranger = TestCreatures.CreateDefender();

            GauntletHooks.BeginDotTick(stranger, new WorldObject[] { pet }, new[] { 1f });
            Assert.IsNull(stranger.P_PendingGauntletDotTick);

            var creature = GauntletCreature(sink, null);
            GauntletHooks.BeginDotTick(creature, new WorldObject[] { pet }, new[] { 1f });

            try
            {
                GauntletHooks.OnContact(creature, pet, 10);
                Assert.AreEqual(0L, sink.Of(ann), "the staging thread's records add no damage");

                var other = new System.Threading.Thread(() =>
                {
                    GauntletHooks.OnContact(creature, pet, 7);
                    GauntletHooks.OnDotTickApplied(creature, 99);
                    GauntletHooks.EndDotTick(creature);
                });
                other.Start();
                Assert.IsTrue(other.Join(TimeSpan.FromSeconds(10)), "the second thread did not finish");

                Assert.AreEqual(7L, sink.Of(ann), "another thread's hit counts, and it cannot apply the staged tick");
                Assert.IsNotNull(creature.P_PendingGauntletDotTick, "nor clear it");
            }
            finally
            {
                GauntletHooks.EndDotTick(creature);
            }

            Assert.IsNull(creature.P_PendingGauntletDotTick);
        }

        [TestMethod]
        public void ApplyDamageTick_ClearsTheStagingInAFinally()
        {
            var body = ACE.Server.Tests.ThreadDungeons.PooledLootSourceText.MethodBody(
                ACE.Server.Tests.ThreadDungeons.PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Managers/EnchantmentManager.cs"),
                "public void ApplyDamageTick(List<PropertiesEnchantmentRegistry> enchantments, DamageType damageType, bool aetheria = false)");

            StringAssert.Matches(body, new System.Text.RegularExpressions.Regex(
                @"finally\s*\{\s*ACE\.Server\.ThreadDungeons\.ThreadContributionHook\.EndDotTick\(creature\);\s*ACE\.Server\.Avatars\.Gauntlet\.GauntletHooks\.EndDotTick\(creature\);\s*\}"));
        }
    }
}
