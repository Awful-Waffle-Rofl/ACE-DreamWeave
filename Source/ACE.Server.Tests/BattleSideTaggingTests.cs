using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity;
using ACE.Server.Physics;
using ACE.Server.Physics.Common;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldEvents;
using ACE.Server.WorldEvents.Battle;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Battle World Event P1: the two armies' faction tag, and the unearned-death rule.
    ///
    /// The tag is pinned where it matters: on the physics WeenieObject, which is what ObjectMaint.ApplyFilter and
    /// WeenieObject.SameFaction actually read, built the same way Landblock.AddWorldObjectInternal builds it during
    /// EnterWorld. The record-level facts (the enum, the constants) are only the inputs.
    /// </summary>
    [TestClass]
    public class BattleSideTaggingTests
    {
        private const string SpawnerFile = "Source/ACE.Server/WorldEvents/WorldEventSpawner.cs";
        private const string DeathFile = "Source/ACE.Server/WorldObjects/Creature_Death.cs";

        private static uint nextWcid = 993000;
        private static uint nextGuid = 0x7D100000;
        private static uint nextPlayerGuid = 0x50000700;

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Guid>k__BackingField")]
        private static extern ref ObjectGuid GuidField(WorldObject wo);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Biota>k__BackingField")]
        private static extern ref ACE.Entity.Models.Biota BiotaField(WorldObject wo);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "BiotaDatabaseLock")]
        private static extern ref ReaderWriterLockSlim BiotaLockField(WorldObject wo);

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            TestGameTables.EnsureInitialized();

            // a bare Player is created below, and DamageHistory.Add reaches Player statics (OnPvpDamageRecorded)
            ThornsCloseRangeTests.EnsurePlayerTypeInitializable();
        }

        // ---- fixtures ---------------------------------------------------------------------------------------

        private static Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd> Vitals() =>
            new Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd> { [PropertyAttribute2nd.MaxHealth] = new PropertiesAttribute2nd { InitLevel = 100 } };

        /// <summary>A roster-shaped monster; <paramref name="faction1"/> is the retail Faction1Bits it carries (8 is a live roster value).</summary>
        private static Creature RosterCreature(int? faction1 = 8)
        {
            var weenie = new Weenie
            {
                WeenieClassId = nextWcid++,
                WeenieType = WeenieType.Creature,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Roster Monster" } },
                PropertiesBool = new Dictionary<PropertyBool, bool> { { PropertyBool.Attackable, true } },
                PropertiesInt = new Dictionary<PropertyInt, int> { { PropertyInt.CreatureType, (int)CreatureType.Shadow } },
                PropertiesAttribute2nd = Vitals(),
            };

            if (faction1 != null)
                weenie.PropertiesInt[PropertyInt.Faction1Bits] = faction1.Value;

            var creature = new Creature(weenie, new ObjectGuid(nextGuid++));
            creature.Health.Current = creature.Health.MaxValue;
            creature.Location = new ACE.Entity.Position(0x00010064, 50.0f, 50.0f, 0.0f, 0.0f, 0.0f, 0.0f, 1.0f, 0);
            return creature;
        }

        /// <summary>
        /// The two construction steps WorldEventSpawner.Spawn runs, in its order, for a Wave/Boss entry
        /// (<see cref="Spawn_StampsTheEntrysSide_RightAfterTheHostilityNormalization"/> pins that the spawner does run them).
        /// </summary>
        private static Creature SpawnerConstructed(BattleSide side, int? faction1 = 8)
        {
            var creature = RosterCreature(faction1);

            SpawnedCreatureHostility.MakeHostileToPlayers(creature);
            SpawnedCreatureHostility.StampBattleSide(creature, side);

            return creature;
        }

        /// <summary>The physics object the way EnterWorld builds it (Landblock.AddWorldObjectInternal), wired so SameFaction can read the other's.</summary>
        private static PhysicsObj PhysicsOf(Creature creature) => new PhysicsObj { WeenieObj = new WeenieObject(creature) };

        private static Player BarePlayer()
        {
            var player = (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player));
            GuidField(player) = new ObjectGuid(nextPlayerGuid++);
            BiotaField(player) = new ACE.Entity.Models.Biota
            {
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Danie" } },
            };
            BiotaLockField(player) = new ReaderWriterLockSlim();
            return player;
        }

        private static CombatPet PetOf(Player owner)
        {
            var weenie = new Weenie
            {
                WeenieClassId = nextWcid++,
                WeenieType = WeenieType.CombatPet,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Danie's Pet" } },
                PropertiesBool = new Dictionary<PropertyBool, bool>(),
                PropertiesAttribute2nd = Vitals(),
            };

            var pet = new CombatPet(weenie, new ObjectGuid(nextGuid++));
            pet.P_PetOwner = owner;
            return pet;
        }

        /// <summary>A hit in the order every damage sink uses: write the vital, then record the applied figure.</summary>
        private static void Hit(Creature victim, WorldObject attacker, uint amount)
        {
            var applied = (uint)-victim.UpdateVitalDelta(victim.Health, -(int)amount);
            victim.DamageHistory.Add(attacker, DamageType.Pierce, applied);
        }

        // ---- the enum, the constants, the lookups --------------------------------------------------------------

        [TestMethod]
        public void Constants_AreTheTwoBitsOutsideEveryShippedFactionValue()
        {
            Assert.AreEqual(0x10000, BattleSides.SideAFactionBits);
            Assert.AreEqual(0x20000, BattleSides.SideBFactionBits);

            // Every Faction1Bits on a shipped weenie is 1..1024 (ace_world, measured 2026-12-06).
            Assert.IsTrue(BattleSides.SideAFactionBits > 1024 && BattleSides.SideBFactionBits > 1024);
            Assert.AreEqual(0, BattleSides.SideAFactionBits & BattleSides.SideBFactionBits, "the two sides can never share a bit");
            Assert.AreEqual(0, (BattleSides.SideAFactionBits | BattleSides.SideBFactionBits) & (int)FactionBits.ValidFactions, "clear of the society bits");
        }

        [TestMethod]
        public void FactionBitsFor_And_SideOf_RoundTrip()
        {
            Assert.AreEqual(0x10000, BattleSides.FactionBitsFor(BattleSide.A));
            Assert.AreEqual(0x20000, BattleSides.FactionBitsFor(BattleSide.B));
            Assert.AreEqual(0, BattleSides.FactionBitsFor(BattleSide.None));

            Assert.AreEqual(BattleSide.A, BattleSides.SideOf(0x10000));
            Assert.AreEqual(BattleSide.B, BattleSides.SideOf(0x20000));
            Assert.AreEqual(BattleSide.A, BattleSides.SideOf((FactionBits?)0x10000));
        }

        [TestMethod]
        [DataRow(null)]
        [DataRow(0)]
        [DataRow(1)]
        [DataRow(8)]
        [DataRow(1024)]
        [DataRow(0x30000)]
        [DataRow(0x10001)]
        public void SideOf_IsNoneForEverythingElse(int? bits)
        {
            Assert.AreEqual(BattleSide.None, BattleSides.SideOf(bits));
        }

        [TestMethod]
        public void BattleFactionBitsFor_IsNullOnlyForNone()
        {
            Assert.IsNull(SpawnedCreatureHostility.BattleFactionBitsFor(BattleSide.None));
            Assert.AreEqual(0x10000, SpawnedCreatureHostility.BattleFactionBitsFor(BattleSide.A));
            Assert.AreEqual(0x20000, SpawnedCreatureHostility.BattleFactionBitsFor(BattleSide.B));
        }

        // ---- what the runtime receives -------------------------------------------------------------------------

        [TestMethod]
        public void SideA_ReachesThePhysicsLayer_AsAFactionMobOfExactlySideABits()
        {
            var creature = SpawnerConstructed(BattleSide.A, faction1: 8);

            Assert.IsTrue(creature.IsFactionMob, "the Creature-level cache was refreshed by SetMonsterState");

            var physics = new WeenieObject(creature);

            Assert.IsTrue(physics.IsFactionMob, "ObjectMaint.ApplyFilter routes on this flag");
            Assert.AreEqual((FactionBits)0x10000, physics.Faction1Bits, "the retail 8 was replaced, not OR-ed into");
            Assert.AreEqual(BattleSide.A, creature.BattleSide);
        }

        [TestMethod]
        public void SideB_ReachesThePhysicsLayer_AsAFactionMobOfExactlySideBBits()
        {
            var physics = new WeenieObject(SpawnerConstructed(BattleSide.B, faction1: null));

            Assert.IsTrue(physics.IsFactionMob, "a creature with no retail faction is still stamped");
            Assert.AreEqual((FactionBits)0x20000, physics.Faction1Bits);
        }

        [TestMethod]
        public void TheTwoArmiesAreNotSameFaction_ButEachArmyIs()
        {
            var a1 = PhysicsOf(SpawnerConstructed(BattleSide.A));
            var a2 = PhysicsOf(SpawnerConstructed(BattleSide.A, faction1: null));
            var b1 = PhysicsOf(SpawnerConstructed(BattleSide.B));

            Assert.IsFalse(a1.WeenieObj.SameFaction(b1), "A vs B: not the same faction, so ObjectMaint hands each to the other as a target");
            Assert.IsFalse(b1.WeenieObj.SameFaction(a1), "and symmetrically");
            Assert.IsTrue(a1.WeenieObj.SameFaction(a2), "A vs A: the same faction, so they never target each other");
        }

        [TestMethod]
        public void SideNone_EndsWithNoFaction_TheOldFixStillHolds()
        {
            var creature = SpawnerConstructed(BattleSide.None, faction1: 8);

            Assert.IsNull(creature.Faction1Bits, "Faction1Bits must still be REMOVED for an ordinary wave creature");
            Assert.IsFalse(creature.IsFactionMob);
            Assert.IsFalse(new WeenieObject(creature).IsFactionMob);
            Assert.AreEqual(BattleSide.None, creature.BattleSide);
        }

        [TestMethod]
        public void StampBattleSide_IsANoOp_ForNoneAndNull()
        {
            var creature = RosterCreature(faction1: 8);

            SpawnedCreatureHostility.StampBattleSide(creature, BattleSide.None);
            Assert.AreEqual((FactionBits)8, creature.Faction1Bits, "None writes nothing, not even a clear");

            SpawnedCreatureHostility.StampBattleSide(null, BattleSide.A);
        }

        [TestMethod]
        public void StampBattleSide_KeepsTheCreatureHostileToPlayers()
        {
            var creature = RosterCreature(faction1: 8);
            creature.Tolerance = Tolerance.Monster | Tolerance.Retaliate;

            SpawnedCreatureHostility.MakeHostileToPlayers(creature);
            SpawnedCreatureHostility.StampBattleSide(creature, BattleSide.A);

            Assert.AreEqual(Tolerance.Retaliate, creature.Tolerance, "the banned tolerance stays stripped");
            Assert.IsNull(creature.Faction2Bits);
            Assert.IsNull(creature.Faction3Bits);
            Assert.IsNull(creature.FoeType);
        }

        [TestMethod]
        public void Spawn_StampsTheEntrysSide_RightAfterTheHostilityNormalization()
        {
            var body = PooledLootSourceText.Read(SpawnerFile);

            var hostility = body.IndexOf("SpawnedCreatureHostility.MakeHostileToPlayers(creature);", StringComparison.Ordinal);
            var stamp = System.Text.RegularExpressions.Regex.Match(body, @"SpawnedCreatureHostility\.StampBattleSide\(creature,\s*entry\.Side\);");
            var release = body.IndexOf("SpawnedCreatureHostility.ReleaseImmobileWithoutRangedAttack(creature)", StringComparison.Ordinal);

            Assert.IsTrue(hostility >= 0 && stamp.Success && release >= 0, "all three calls exist");
            Assert.IsTrue(stamp.Index > hostility && stamp.Index < release, "stamp after the faction strip and inside the same normalization block");
            Assert.AreEqual(1, System.Text.RegularExpressions.Regex.Matches(body, @"StampBattleSide\(").Count, "one stamp site");

            // the gate is the existing Wave/Boss one, so the stamp is before EnterWorld like the strip
            var gate = body.LastIndexOf("if (SpawnedCreatureHostility.NormalizesHostility(kind))", hostility, StringComparison.Ordinal);
            Assert.IsTrue(gate >= 0 && stamp.Index - gate < 600, "the stamp sits inside the NormalizesHostility block");
        }

        [TestMethod]
        public void SpawnEntry_SideDefaultsToNone_SoEveryExistingGoalStampsNothing()
        {
            var entry = typeof(WorldEventSpawner).GetNestedType("SpawnEntry", BindingFlags.NonPublic);
            Assert.IsNotNull(entry, "SpawnEntry");

            var side = entry.GetProperty("Side");
            Assert.IsNotNull(side, "SpawnEntry.Side");
            Assert.AreEqual(typeof(BattleSide), side.PropertyType);

            var made = Activator.CreateInstance(entry, 1234u, false);
            Assert.AreEqual(BattleSide.None, side.GetValue(made), "the (wcid, overflowChampion) constructor every goal uses leaves Side None");

            var full = Activator.CreateInstance(entry, 1234u, false, WorldEventWaveEntryKind.Trash, false, 0, 0);
            Assert.AreEqual(BattleSide.None, side.GetValue(full), "so does the full constructor");
        }

        // ---- the unearned-death rule ---------------------------------------------------------------------------

        [TestMethod]
        [DataRow(true, 0f, true)]
        [DataRow(true, -1f, true)]
        [DataRow(true, float.NaN, true)]
        [DataRow(true, 0.01f, false)]
        [DataRow(true, 500f, false)]
        [DataRow(false, 0f, false)]
        [DataRow(false, 500f, false)]
        public void IsUnearned_TruthTable(bool isBattle, float playerDamage, bool expected)
        {
            Assert.AreEqual(expected, WorldEventBattleRules.IsUnearned(isBattle, playerDamage));
        }

        [TestMethod]
        public void PlayerDamageDealt_CountsPlayersAndTheirPets_NotMonsters()
        {
            var victim = SpawnerConstructed(BattleSide.A);
            var monster = SpawnerConstructed(BattleSide.B);

            Hit(victim, monster, 30);
            Assert.AreEqual(0f, victim.DamageHistory.PlayerDamageDealt, "another army's damage is not a player's");

            var player = BarePlayer();
            Hit(victim, player, 20);
            Assert.AreEqual(20f, victim.DamageHistory.PlayerDamageDealt);

            var pet = PetOf(player);
            Hit(victim, pet, 10);
            Assert.AreEqual(30f, victim.DamageHistory.PlayerDamageDealt, "a combat pet's damage counts");
        }

        [TestMethod]
        public void PlayerDamageDealt_SurvivesAHealThatZeroesTheTotals()
        {
            var victim = SpawnerConstructed(BattleSide.A);

            Hit(victim, BarePlayer(), 25);
            victim.UpdateVitalDelta(victim.Health, 25);
            victim.DamageHistory.OnHeal(25);

            Assert.AreEqual(0f, victim.DamageHistory.TotalHealth, 0.001f, "fixture: the heal scaled the totals to zero");
            Assert.AreEqual(25f, victim.DamageHistory.PlayerDamageDealt, "but the player did hit it");
        }

        [TestMethod]
        public void PlayerDamageDealt_SurvivesThePruneThatDropsTheLogEntry()
        {
            // Creature_Tick runs DamageHistory.TryPrune every heartbeat; Prune drops entries older than three minutes.
            var victim = SpawnerConstructed(BattleSide.A);

            Hit(victim, BarePlayer(), 10);
            victim.DamageHistory.Log[0].Time = DateTime.UtcNow.AddMinutes(-4);
            victim.DamageHistory.Prune();

            Assert.AreEqual(0, victim.DamageHistory.Log.Count, "fixture: the player's entry was pruned out of the log");
            Assert.AreEqual(0, victim.DamageHistory.Damagers.Count, "fixture: and out of the totals");
            Assert.AreEqual(10f, victim.DamageHistory.PlayerDamageDealt, "the latch still remembers the hit");
        }

        [TestMethod]
        public void BattleCreature_AHitFromBeforeThePruneWindow_StillEarnsTheKill()
        {
            var victim = SpawnerConstructed(BattleSide.A);

            Hit(victim, BarePlayer(), 10);
            victim.DamageHistory.Log[0].Time = DateTime.UtcNow.AddMinutes(-4);
            victim.DamageHistory.Prune();

            // the other army lands the kill after the player's entry has aged out
            Hit(victim, SpawnerConstructed(BattleSide.B), 5000);

            Assert.IsFalse(victim.IsAlive, "fixture: the army's hit killed it");
            Assert.IsFalse(victim.IsBattleDeathUnearned, "a player did damage it: the death is earned however long ago");
        }

        [TestMethod]
        public void PlayerDamageDealt_IsClearedByReset_AndIgnoresAbsorbedHits()
        {
            var victim = SpawnerConstructed(BattleSide.A);

            victim.DamageHistory.Add(BarePlayer(), DamageType.Pierce, 0);
            Assert.AreEqual(0f, victim.DamageHistory.PlayerDamageDealt, "a hit absorbed to 0 is not damage");

            Hit(victim, BarePlayer(), 7);
            Assert.AreEqual(7f, victim.DamageHistory.PlayerDamageDealt);

            victim.DamageHistory.Reset();
            Assert.AreEqual(0f, victim.DamageHistory.PlayerDamageDealt);
        }

        [TestMethod]
        public void BattleCreatureKilledByTheOtherArmy_IsUnearned_AndRewardless()
        {
            var victim = SpawnerConstructed(BattleSide.A);
            Hit(victim, SpawnerConstructed(BattleSide.B), 5000);

            Assert.IsFalse(victim.IsAlive, "fixture: it died");
            Assert.IsTrue(victim.IsBattleDeathUnearned);
            Assert.IsTrue(Creature.IsRewardlessDeath(victim.IsPuzzleAmbush, victim.IsBattleDeathUnearned), "the reward block closes");
        }

        [TestMethod]
        public void BattleCreature_AnyPlayerDamageEarnsTheKill_EvenWhenTheOtherArmyStruckLast()
        {
            var victim = SpawnerConstructed(BattleSide.A);

            Hit(victim, BarePlayer(), 1);
            Hit(victim, SpawnerConstructed(BattleSide.B), 5000);

            Assert.IsFalse(victim.IsBattleDeathUnearned);
            Assert.IsFalse(Creature.IsRewardlessDeath(false, victim.IsBattleDeathUnearned));
        }

        [TestMethod]
        public void BattleCreature_APetsDamageEarnsTheKill()
        {
            var victim = SpawnerConstructed(BattleSide.B);

            Hit(victim, PetOf(BarePlayer()), 1);
            Hit(victim, SpawnerConstructed(BattleSide.A), 5000);

            Assert.IsFalse(victim.IsBattleDeathUnearned);
        }

        [TestMethod]
        public void NonBattleCreature_IsNeverUnearned_WhateverKilledIt()
        {
            var victim = SpawnerConstructed(BattleSide.None);
            Hit(victim, SpawnerConstructed(BattleSide.None), 5000);

            Assert.IsFalse(victim.IsBattleDeathUnearned, "a creature of every other goal still pays out for a monster-on-monster kill");
        }

        [TestMethod]
        public void TheVerdictIsDecidedOnce_SoOnDeathAndDieAgree()
        {
            var victim = SpawnerConstructed(BattleSide.A);
            Hit(victim, SpawnerConstructed(BattleSide.B), 5000);

            Assert.IsTrue(victim.IsBattleDeathUnearned, "first read, as OnDeath makes it");

            // damage that lands after the first read (or a pruned history) must not flip it for Die
            victim.DamageHistory.Log.Clear();
            victim.DamageHistory.TotalDamage.Clear();
            Hit(victim, BarePlayer(), 1);

            Assert.IsTrue(victim.IsBattleDeathUnearned, "cached");
        }

        // ---- the death-path wiring (OnDeath and Die need a live world) -------------------------------------------

        [TestMethod]
        public void DeathPath_ReadsTheUnearnedVerdict_AndGatesTheBank()
        {
            var body = PooledLootSourceText.Read(DeathFile);

            Assert.AreEqual(2, System.Text.RegularExpressions.Regex.Matches(body, @"IsRewardlessDeath\(IsPuzzleAmbush,\s*IsBattleDeathUnearned\)").Count,
                "OnDeath and Die both read the one predicate with the Battle verdict");

            StringAssert.Matches(body, new System.Text.RegularExpressions.Regex(@"if \(eventPooledLoot && !rewardless\)\s*\{\s*try\s*\{\s*ACE\.Server\.WorldEvents\.WorldEventHooks\.BankPooledKill\("),
                "an unearned kill banks nothing");
        }

        // ---- warlord sizing's measured rate: only a death the players earned counts -------------------------------

        /// <summary>The smallest host the real BattleObjective needs; nothing here is driven.</summary>
        private sealed class NoopBattleHost : IBattleHost
        {
            public void PlacePortals() { }
            public int LiveCount(BattleSide side) => 0;
            public int AudienceCount => 0;
            public double SourceWaveIntervalSeconds => 45;
            public bool SendWave(BattleSide side, double now, bool initial, string trigger, int maxAlive) => false;
            public bool IssueBosses(double now) => false;
            public bool RetryBosses(double now) => false;
            public bool BossGone(BattleSide side) => false;
            public uint BossGuid(BattleSide side) => 0;
            public BattleSide BossSideOf(uint guid) => BattleSide.None;
            public bool BeginDuel(TimeSpan duration) => false;
            public void March(double now) { }
            public void Announce(string line) { }
        }

        private static WorldEvent BattleRun()
        {
            var def = new ACE.Server.WorldEvents.Defs.BattleDef
            {
                WaveSize = new ACE.Server.WorldEvents.Defs.ScaledCount { Base = 3, PerParticipant = 0.5, Cap = 8 },
                MaxAlivePerSide = new ACE.Server.WorldEvents.Defs.ScaledCount { Base = 8, PerParticipant = 2, Cap = 20 },
            };
            var goal = new ACE.Server.WorldEvents.Defs.GoalDef { Id = "battle", TypeKind = ACE.Server.WorldEvents.Defs.GoalType.Battle, Battle = def };

            return new WorldEvent(31, null, null, new BattleObjective(goal, new NoopBattleHost(), () => 0, null));
        }

        [TestMethod]
        public void BattleThroughput_ADeathNoPlayerDamaged_IsNotCounted_APlayerDamagedOneIs()
        {
            var run = BattleRun();

            var armyKill = SpawnerConstructed(BattleSide.A);
            Hit(armyKill, SpawnerConstructed(BattleSide.B), 5000);
            run.OnCreatureDied(armyKill, null, null);

            Assert.AreEqual(0.0, run.Throughput.TotalHealthCleared, "army against army: nothing the group cleared");
            Assert.AreEqual(0, run.Throughput.ClearedCount);

            var earned = SpawnerConstructed(BattleSide.B);
            var maxAtDeath = earned.Health.MaxValue;
            Hit(earned, BarePlayer(), 10);
            Hit(earned, SpawnerConstructed(BattleSide.A), 5000);
            run.OnCreatureDied(earned, null, null);

            Assert.AreEqual((double)maxAtDeath, run.Throughput.TotalHealthCleared, "a player damaged it: its health counts, once");
            Assert.AreEqual(1, run.Throughput.ClearedCount);
        }

        [TestMethod]
        public void NonBattleThroughput_CountsEveryDeathAsBefore()
        {
            var run = new WorldEvent(32, null, null, null);

            var plain = SpawnerConstructed(BattleSide.None);
            var maxAtDeath = plain.Health.MaxValue;
            Hit(plain, SpawnerConstructed(BattleSide.None), 5000);
            run.OnCreatureDied(plain, null, null);

            Assert.AreEqual((double)maxAtDeath, run.Throughput.TotalHealthCleared, "no Battle objective: no filter, no player damage needed");
            Assert.AreEqual(1, run.Throughput.ClearedCount);
        }
    }
}
