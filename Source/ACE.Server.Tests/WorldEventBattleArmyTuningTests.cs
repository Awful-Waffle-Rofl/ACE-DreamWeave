using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity;
using ACE.Server.Managers;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldEvents;
using ACE.Server.WorldEvents.Battle;
using ACE.Server.WorldEvents.Defs;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Battle World Event tuning (2026-12-10): the army-wide awareness range, the opening preference for the other army, and the
    /// shorter run. The decisions are pure (WorldEventBattleRules) and pinned by truth tables; the stamp is pinned on what the
    /// creature reads (VisualAwarenessRangeSq) and on the spawner call site that feeds it.
    /// </summary>
    [TestClass]
    public class WorldEventBattleArmyTuningTests
    {
        private const double Max = 96.0 * 96.0;

        private static uint nextWcid = 996000;
        private static uint nextGuid = 0x7D400000;

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            TestGameTables.EnsureInitialized();

            // VisualAwarenessRangeSq multiplies by mob_awareness_range: seed it from the code default so the class passes alone and in any order.
            DefaultPropertyManager.LoadDefaultProperties();
            PropertyManager.ModifyDouble("mob_awareness_range", DefaultPropertyManager.DefaultDoubleProperties["mob_awareness_range"].Item);
        }

        [ClassCleanup]
        public static void Cleanup() => PropertyManager.ModifyDouble("mob_awareness_range", DefaultPropertyManager.DefaultDoubleProperties["mob_awareness_range"].Item);

        private static WorldEventBattleRules.MarchCandidate Army(BattleSide side, double d, bool inDuel = false)
            => new WorldEventBattleRules.MarchCandidate(side, isPlayer: false, inDuel, d);

        private static WorldEventBattleRules.MarchCandidate Player(double d)
            => new WorldEventBattleRules.MarchCandidate(BattleSide.None, isPlayer: true, inDuel: false, d);

        private static Creature Fighter(BattleSide side)
        {
            var weenie = new Weenie
            {
                WeenieClassId = nextWcid++,
                WeenieType = WeenieType.Creature,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Roster Monster" } },
                PropertiesBool = new Dictionary<PropertyBool, bool> { { PropertyBool.Attackable, true } },
                PropertiesInt = new Dictionary<PropertyInt, int> { { PropertyInt.CreatureType, (int)CreatureType.Shadow }, { PropertyInt.Faction1Bits, 8 } },
                PropertiesAttribute2nd = new Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd> { [PropertyAttribute2nd.MaxHealth] = new PropertiesAttribute2nd { InitLevel = 100 } },
            };

            var creature = new Creature(weenie, new ObjectGuid(nextGuid++));
            creature.Health.Current = creature.Health.MaxValue;
            SpawnedCreatureHostility.MakeHostileToPlayers(creature);
            SpawnedCreatureHostility.StampBattleSide(creature, side);

            return creature;
        }

        // ---- the window ---------------------------------------------------------------------------------------------------

        [TestMethod]
        public void ArmyFirstActive_HoldsForTheWindowFromSpawn_AndNotAfter()
        {
            Assert.IsTrue(WorldEventBattleRules.ArmyFirstActive(100, 100, 10), "the instant it spawns");
            Assert.IsTrue(WorldEventBattleRules.ArmyFirstActive(109.9, 100, 10));
            Assert.IsFalse(WorldEventBattleRules.ArmyFirstActive(110, 100, 10), "the window is half-open: at exactly 10 s it is over");
            Assert.IsFalse(WorldEventBattleRules.ArmyFirstActive(500, 100, 10));
            Assert.AreEqual(110.0, WorldEventBattleRules.ArmyFirstEnd(100, 10), 1e-9);
        }

        [TestMethod]
        public void ArmyFirstActive_IsOff_ForZeroNegativeOrNonFiniteInputs()
        {
            Assert.IsFalse(WorldEventBattleRules.ArmyFirstActive(100, 100, 0), "0 disables the preference");
            Assert.IsFalse(WorldEventBattleRules.ArmyFirstActive(100, 100, -5));
            Assert.IsFalse(WorldEventBattleRules.ArmyFirstActive(100, 100, double.NaN));
            Assert.IsFalse(WorldEventBattleRules.ArmyFirstActive(100, double.NaN, 10));
            Assert.IsFalse(WorldEventBattleRules.ArmyFirstActive(100, 100, double.PositiveInfinity));
        }

        // ---- the pure pick ------------------------------------------------------------------------------------------------

        [TestMethod]
        public void PickMarchTarget_InTheWindow_WithAnArmyCandidate_PicksTheArmyEvenWhenAPlayerIsNearer()
        {
            var list = new List<WorldEventBattleRules.MarchCandidate>
            {
                Player(4),                      // 0: a player right beside it
                Army(BattleSide.B, 900),        // 1: the other army, far
                Army(BattleSide.B, 400),        // 2: the other army, nearer
                Army(BattleSide.A, 1),          // 3: its own side, never
            };

            Assert.AreEqual(2, WorldEventBattleRules.PickMarchTarget(BattleSide.A, list, Max, preferArmy: true));
            Assert.AreEqual(0, WorldEventBattleRules.PickMarchTarget(BattleSide.A, list, Max, preferArmy: false), "after the window the nearer player wins");
            Assert.AreEqual(0, WorldEventBattleRules.PickMarchTarget(BattleSide.A, list, Max), "preferArmy defaults off: the old call shape is unchanged");
        }

        [TestMethod]
        public void PickMarchTarget_InTheWindow_WithNoArmyCandidate_FallsBackToThePlayer()
        {
            var list = new List<WorldEventBattleRules.MarchCandidate> { Player(100), Army(BattleSide.A, 1), Army(BattleSide.None, 2) };

            Assert.AreEqual(0, WorldEventBattleRules.PickMarchTarget(BattleSide.A, list, Max, preferArmy: true));
        }

        [TestMethod]
        public void PickMarchTarget_InTheWindow_IgnoresAnArmyCandidateOutOfRange_AndOneInTheDuel()
        {
            var list = new List<WorldEventBattleRules.MarchCandidate>
            {
                Player(2500),
                Army(BattleSide.B, Max + 1),               // out of range
                Army(BattleSide.B, 10, inDuel: true),      // a warlord in the duel
                Army(BattleSide.B, double.NaN),
                Army(BattleSide.B, -1),
            };

            Assert.AreEqual(0, WorldEventBattleRules.PickMarchTarget(BattleSide.A, list, Max, preferArmy: true), "no usable army candidate: the player stands");
            Assert.AreEqual(-1, WorldEventBattleRules.PickMarchTarget(BattleSide.A, list.Skip(1).ToList(), Max, preferArmy: true));
        }

        [TestMethod]
        public void PickMarchTarget_ForASideOfNone_PicksNothing_WhateverTheFlag()
        {
            var list = new List<WorldEventBattleRules.MarchCandidate> { Player(1), Army(BattleSide.B, 2) };

            Assert.AreEqual(-1, WorldEventBattleRules.PickMarchTarget(BattleSide.None, list, Max, preferArmy: true));
            Assert.AreEqual(-1, WorldEventBattleRules.PickMarchTarget(BattleSide.A, null, Max, preferArmy: true));
        }

        [TestMethod]
        public void PickArmyFirstTarget_PicksOnlyTheNearestUsableEnemyArmyCreature()
        {
            var list = new List<WorldEventBattleRules.MarchCandidate>
            {
                Player(1),
                Army(BattleSide.A, 2),
                Army(BattleSide.None, 3),
                Army(BattleSide.B, 50, inDuel: true),
                Army(BattleSide.B, 700),
                Army(BattleSide.B, 300),
            };

            Assert.AreEqual(5, WorldEventBattleRules.PickArmyFirstTarget(BattleSide.A, list, Max));
            Assert.AreEqual(1, WorldEventBattleRules.PickArmyFirstTarget(BattleSide.B, list, Max), "from side B the nearest enemy is the A creature");
            Assert.AreEqual(-1, WorldEventBattleRules.PickArmyFirstTarget(BattleSide.None, list, Max));
            Assert.AreEqual(-1, WorldEventBattleRules.PickArmyFirstTarget(BattleSide.A, new List<WorldEventBattleRules.MarchCandidate> { Player(1) }, Max), "a player is never an army pick");
        }

        // ---- the alert / attacked lock -------------------------------------------------------------------------------------

        [DataTestMethod]
        [DataRow(true, BattleSide.A, false, true, BattleSide.B, BattleSide.None, true, DisplayName = "in the window on an enemy-army target: a player does not pull it off")]
        [DataRow(true, BattleSide.A, false, true, BattleSide.B, BattleSide.B, false, DisplayName = "another enemy-army creature is an ordinary switch")]
        [DataRow(false, BattleSide.A, false, true, BattleSide.B, BattleSide.None, false, DisplayName = "after the window everything is ordinary")]
        [DataRow(true, BattleSide.A, false, false, BattleSide.B, BattleSide.None, false, DisplayName = "its enemy-army target is dead")]
        [DataRow(true, BattleSide.A, false, true, BattleSide.None, BattleSide.None, false, DisplayName = "it is on a player already: nothing to keep")]
        [DataRow(true, BattleSide.A, false, true, BattleSide.A, BattleSide.None, false, DisplayName = "a target of its own side is not an enemy-army target")]
        [DataRow(true, BattleSide.A, true, true, BattleSide.B, BattleSide.None, false, DisplayName = "a duelling warlord is the duel lock's, not this one")]
        [DataRow(true, BattleSide.None, false, true, BattleSide.B, BattleSide.None, false, DisplayName = "a creature of no army")]
        [DataRow(true, BattleSide.A, false, false, BattleSide.B, BattleSide.None, false, DisplayName = "its enemy-army target is not holdable (out of range, unattackable, a warlord in the duel)")]
        public void KeepsArmyTarget_TruthTable(bool window, BattleSide mine, bool inDuel, bool targetHoldable, BattleSide targetSide, BattleSide newSide, bool expected)
            => Assert.AreEqual(expected, WorldEventBattleRules.KeepsArmyTarget(window, mine, inDuel, targetHoldable, targetSide, newSide));

        [DataTestMethod]
        [DataRow(true, true, false, 100.0, true, DisplayName = "alive, attackable, near, no duel: held")]
        [DataRow(false, true, false, 100.0, false, DisplayName = "dead or destroyed")]
        [DataRow(true, false, false, 100.0, false, DisplayName = "not attackable")]
        [DataRow(true, true, true, 100.0, false, DisplayName = "a warlord in the duel")]
        [DataRow(true, true, false, Max, true, DisplayName = "exactly at the chase limit")]
        [DataRow(true, true, false, Max + 1, false, DisplayName = "past the chase limit")]
        [DataRow(true, true, false, double.NaN, false, DisplayName = "no usable distance")]
        [DataRow(true, true, false, double.PositiveInfinity, false, DisplayName = "no physics body to measure to")]
        public void CanHoldArmyTarget_TruthTable(bool alive, bool attackable, bool inDuel, double distanceSquared, bool expected)
            => Assert.AreEqual(expected, WorldEventBattleRules.CanHoldArmyTarget(alive, attackable, inDuel, distanceSquared, Max));

        [DataTestMethod]
        [DataRow(BattleSide.A, false, false, false, false, true, DisplayName = "idle: marched, as before")]
        [DataRow(BattleSide.A, false, true, true, false, true, DisplayName = "awake in its window on no enemy-army target: marched")]
        [DataRow(BattleSide.A, false, true, true, true, false, DisplayName = "awake in its window on an enemy-army target: nothing to do")]
        [DataRow(BattleSide.A, false, true, false, false, false, DisplayName = "awake past its window: never")]
        [DataRow(BattleSide.A, true, false, true, false, false, DisplayName = "in the warlord duel: never")]
        [DataRow(BattleSide.A, true, true, true, false, false, DisplayName = "in the duel and awake in a window: never")]
        [DataRow(BattleSide.None, false, false, false, false, false, DisplayName = "no side: never")]
        [DataRow(BattleSide.None, false, true, true, false, false, DisplayName = "no side, awake: never")]
        public void MayMarch_WithTheWindow_TruthTable(BattleSide side, bool inDuel, bool awake, bool inWindow, bool onEnemyArmy, bool expected)
            => Assert.AreEqual(expected, WorldEventBattleRules.MayMarch(side, inDuel, awake, inWindow, onEnemyArmy));

        // ---- the creature ---------------------------------------------------------------------------------------------------

        [TestMethod]
        public void AStampedWaveCreature_IsInItsWindow_ThenOutOfIt_AndAnUnstampedOneNever()
        {
            var now = Timers.RunningTime;
            var fresh = Fighter(BattleSide.A);
            fresh.StampBattleArmyFirst(now, 10);

            Assert.AreEqual(10.0, fresh.BattleArmyFirstSeconds, 1e-9);
            Assert.IsTrue(fresh.InBattleArmyFirstWindow(now + 1));
            Assert.IsFalse(fresh.InBattleArmyFirstWindow(now + 11));

            var plain = Fighter(BattleSide.A);
            Assert.AreEqual(0.0, plain.BattleArmyFirstSeconds, 1e-9);
            Assert.IsFalse(plain.InBattleArmyFirstWindow(now), "never stamped: no window");

            var none = Fighter(BattleSide.None);
            none.StampBattleArmyFirst(now, 10);
            Assert.IsFalse(none.InBattleArmyFirstWindow(now), "a creature of no army has no preference");

            var zero = Fighter(BattleSide.A);
            zero.StampBattleArmyFirst(now, 0);
            Assert.AreEqual(0.0, zero.BattleArmyFirstSeconds, 1e-9, "0 stamps nothing");
        }

        [TestMethod]
        public void TheHooks_AreOneFieldReadAndFalse_ForACreatureWithNoWindow_AndForAnUnplacedOne()
        {
            var plain = Fighter(BattleSide.A);

            Assert.IsFalse(WorldEventHooks.TrySelectBattleArmyFirstTarget(plain));
            Assert.IsFalse(WorldEventHooks.KeepsBattleArmyFirstLock(plain, Fighter(BattleSide.None)));

            var stamped = Fighter(BattleSide.A);
            stamped.StampBattleArmyFirst(Timers.RunningTime, 10);

            Assert.IsFalse(WorldEventHooks.TrySelectBattleArmyFirstTarget(stamped), "no physics body yet: ordinary targeting");
            Assert.IsFalse(WorldEventHooks.KeepsBattleArmyFirstLock(stamped, Fighter(BattleSide.None)));
        }

        // ---- the stamp: what the creature reads -------------------------------------------------------------------------------

        [TestMethod]
        public void StampBattleArmy_PutsTheConfiguredRangeInTheCachedAwarenessRangeSq()
        {
            var creature = Fighter(BattleSide.A);
            Assert.AreEqual(Creature.VisualAwarenessRange_Default, (float)(creature.VisualAwarenessRange ?? Creature.VisualAwarenessRange_Default), 1e-3, "sanity: the roster default");

            SpawnedCreatureHostility.StampBattleArmy(creature, 65.0, 10.0, Timers.RunningTime);

            Assert.AreEqual(65.0, creature.VisualAwarenessRange.Value, 1e-9);
            Assert.AreEqual(65.0f * 65.0f, creature.VisualAwarenessRangeSq, 0.5f, "the value every wake-up and target test reads");
            Assert.AreEqual(10.0, creature.BattleArmyFirstSeconds, 1e-9);
        }

        [TestMethod]
        public void StampBattleArmy_IsANoOp_ForNoSide_ZeroValues_AndNull()
        {
            var none = Fighter(BattleSide.None);
            SpawnedCreatureHostility.StampBattleArmy(none, 65.0, 10.0, 1.0);
            Assert.IsNull(none.VisualAwarenessRange, "a creature of no army keeps its own range");
            Assert.AreEqual(0.0, none.BattleArmyFirstSeconds, 1e-9);

            var warlord = Fighter(BattleSide.B);
            SpawnedCreatureHostility.StampBattleArmy(warlord, 0, 0, 1.0);
            Assert.IsNull(warlord.VisualAwarenessRange, "the warlords' entries carry no range");
            Assert.AreEqual(0.0, warlord.BattleArmyFirstSeconds, 1e-9);

            SpawnedCreatureHostility.StampBattleArmy(null, 65.0, 10.0, 1.0);
        }

        [TestMethod]
        public void TheRange_ReachesTheOtherArmy_AcrossTheWholeField()
        {
            var portalsApart = 2 * WorldEventBattleLayout.DefaultRadius;

            Assert.IsTrue(BattleDef.DefaultArmyAwarenessRange > portalsApart + 8.0, "the default range clears the nominal portal spread (2 x radius) with room for one portal's shift");
            Assert.IsTrue(BattleDef.DefaultArmyAwarenessRange <= Creature.MaxChaseRange, "and never exceeds the chase limit");
        }

        [TestMethod]
        public void BuildWaveEntries_CarriesTheRangeAndWindowOnEveryEntry_AndNothingByDefault()
        {
            var pick = new WavePick(new List<uint> { 11, 12 }, new List<uint> { 21 });
            var entryType = typeof(WorldEventSpawner).GetNestedType("SpawnEntry", System.Reflection.BindingFlags.NonPublic);
            var range = entryType.GetProperty("ArmyAwarenessRange");
            var first = entryType.GetProperty("ArmyFirstSeconds");

            var carried = WorldEventSpawner.BuildWaveEntries(pick, BattleSide.A, 65.0, 10.0);
            Assert.AreEqual(3, carried.Count);
            Assert.IsTrue(carried.All(e => (double)range.GetValue(e) == 65.0 && (double)first.GetValue(e) == 10.0));

            var plain = WorldEventSpawner.BuildWaveEntries(pick, BattleSide.None);
            Assert.IsTrue(plain.All(e => (double)range.GetValue(e) == 0 && (double)first.GetValue(e) == 0), "every other goal stamps nothing");

            var boss = WorldEventSpawner.BattleWarlordEntry(new BossDef { Id = "w", NamedWcid = 777 }, BattleSide.A);
            Assert.AreEqual(0.0, (double)range.GetValue(boss), "a warlord's entry carries no range");
            Assert.AreEqual(0.0, (double)first.GetValue(boss));
        }

        [TestMethod]
        public void TheSpawner_StampsTheEntrysValues_AfterTheSideAndBeforeAnyHealthWrite_AndTheHostPassesTheLiveDef()
        {
            var spawner = PooledLootSourceText.Read("Source/ACE.Server/WorldEvents/WorldEventSpawner.cs");
            var side = spawner.IndexOf("SpawnedCreatureHostility.StampBattleSide(creature, entry.Side);", StringComparison.Ordinal);
            var army = spawner.IndexOf("SpawnedCreatureHostility.StampBattleArmy(creature, entry.ArmyAwarenessRange, entry.ArmyFirstSeconds,", StringComparison.Ordinal);
            var release = spawner.IndexOf("SpawnedCreatureHostility.ReleaseImmobileWithoutRangedAttack(creature)", StringComparison.Ordinal);

            Assert.IsTrue(side > 0 && army > side && army < release, "the army stamp sits right after the side stamp, inside the same block");
            Assert.AreEqual(1, System.Text.RegularExpressions.Regex.Matches(spawner, @"StampBattleArmy\(").Count, "one stamp site");

            var host = PooledLootSourceText.Read("Source/ACE.Server/WorldEvents/Battle/BattleEventHost.cs");
            StringAssert.Contains(host, "pick.HealthMult, live.ArmyAwarenessRange, live.ArmyFirstSeconds)");

            var battleSpawner = PooledLootSourceText.Read("Source/ACE.Server/WorldEvents/WorldEventSpawner.Battle.cs");
            StringAssert.Contains(battleSpawner, "BuildWaveEntries(pick, side, armyAwarenessRange, armyFirstSeconds)");
        }

        [TestMethod]
        public void TheMarch_PassesItsWindowToThePick()
        {
            var march = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Creature_WorldEventBattleMarch.cs");

            StringAssert.Contains(march, "WorldEventBattleRules.PickMarchTarget(BattleSide, seen, MaxChaseRangeSq, preferArmy: InBattleArmyFirstWindow(");
        }

        // ---- the call sites -------------------------------------------------------------------------------------------------

        [DataTestMethod]
        [DataRow("WorldObjects/Creature_Combat.cs", "public bool AlertMonster(Creature monster)")]
        [DataRow("WorldObjects/Creature_Combat.cs", "public void MonsterOnAttackMonster(Creature monster)")]
        [DataRow("WorldObjects/Monster_Awareness.cs", "public void AlertFriendly()")]
        [DataRow("WorldObjects/Player_Monster.cs", "public void OnAttackMonster(Creature monster, bool primaryTarget = true)")]
        [DataRow("WorldObjects/Pet_Monster.cs", "private bool PetAlertMonster(Creature monster)")]
        [DataRow("WorldObjects/Pet_Monster.cs", "public void PetOnAttackMonster(Creature monster)")]
        [DataRow("WorldObjects/Player.cs", "public void OnAppraisal(WorldObject obj, bool success)")]
        public void RetargetSite_AsksTheArmyFirstLock_BeforeItWritesAnAttackTarget_AndAfterTheDuelLock(string file, string signature)
        {
            var text = PooledLootSourceText.Read("Source/ACE.Server/" + file);
            var start = text.IndexOf(signature, StringComparison.Ordinal);
            Assert.IsTrue(start >= 0, $"{signature} not found in {file}");

            var next = text.IndexOf("\n        public ", start + signature.Length, StringComparison.Ordinal);
            var next2 = text.IndexOf("\n        private ", start + signature.Length, StringComparison.Ordinal);
            var end = new[] { next, next2 }.Where(i => i > 0).DefaultIfEmpty(text.Length).Min();
            var body = text.Substring(start, end - start);

            var duel = body.IndexOf("WorldEventHooks.KeepsBattleDuelLock(", StringComparison.Ordinal);
            var army = body.IndexOf("WorldEventHooks.KeepsBattleArmyFirstLock(", StringComparison.Ordinal);

            Assert.IsTrue(duel > 0, $"{signature}: sanity, the duel lock is there");
            Assert.IsTrue(army > duel, $"{signature} must ask KeepsBattleArmyFirstLock after the duel lock");
            Assert.AreEqual(army, body.LastIndexOf("WorldEventHooks.KeepsBattleArmyFirstLock(", StringComparison.Ordinal), "asked once");

            var writes = System.Text.RegularExpressions.Regex.Matches(body, @"\.AttackTarget\s*=[^=]").Cast<System.Text.RegularExpressions.Match>().Select(m => m.Index).ToList();
            Assert.IsTrue(writes.Count > 0, "sanity: the site still writes an AttackTarget");
            Assert.IsTrue(writes.All(w => w > army), "every AttackTarget write in the site comes after the army lock check");
        }

        [TestMethod]
        public void EverySiteThatAsksTheDuelLock_AlsoAsksTheArmyFirstLock_InTheSameNumber()
        {
            var serverRoot = System.IO.Path.Combine(WorldEventHooksCallSiteTests.RepoRoot(), "Source", "ACE.Server");
            var sites = 0;

            foreach (var file in System.IO.Directory.GetFiles(serverRoot, "*.cs", System.IO.SearchOption.AllDirectories))
            {
                var relative = System.IO.Path.GetRelativePath(serverRoot, file).Replace('\\', '/');

                if (relative.StartsWith("WorldEvents/", StringComparison.Ordinal) || relative.Contains("/obj/") || relative.Contains("/bin/"))
                    continue;

                var code = WorldEventHooksCallSiteTests.StripComments(System.IO.File.ReadAllText(file));
                var duel = System.Text.RegularExpressions.Regex.Matches(code, @"KeepsBattleDuelLock\(").Count;
                var army = System.Text.RegularExpressions.Regex.Matches(code, @"KeepsBattleArmyFirstLock\(").Count;

                Assert.AreEqual(duel, army, $"{relative}: every KeepsBattleDuelLock site needs a KeepsBattleArmyFirstLock beside it ({duel} duel, {army} army)");
                sites += army;
            }

            Assert.AreEqual(7, sites, "the army lock sits at the same seven sites as the duel lock, and nowhere else");
        }

        [TestMethod]
        public void FindNextTarget_AsksTheArmyHook_RightAfterTheDuelHook_AndAboveTheTauntBlock()
        {
            var text = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Monster_Awareness.cs");
            var start = text.IndexOf("public virtual bool FindNextTarget()", StringComparison.Ordinal);
            var body = text.Substring(start);

            var duel = body.IndexOf("WorldEventHooks.TrySelectBattleTarget(this)", StringComparison.Ordinal);
            var army = body.IndexOf("WorldEventHooks.TrySelectBattleArmyFirstTarget(this)", StringComparison.Ordinal);
            var taunt = body.IndexOf("if (TauntTarget != null)", StringComparison.Ordinal);
            var setNext = body.IndexOf("SetNextTargetTime();", StringComparison.Ordinal);

            Assert.IsTrue(setNext > 0 && setNext < duel && duel < army && army < taunt,
                "after SetNextTargetTime (the hook pulls NextFindTarget up to the window's end), after the duel hook, above the taunt block");
            Assert.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(body.Substring(army), @"^WorldEventHooks\.TrySelectBattleArmyFirstTarget\(this\)\)\s*return true;"));
        }

        // ---- the def ------------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void Defaults_AreTheNewTimings_AndTheNewFields()
        {
            var def = new BattleDef();

            Assert.AreEqual(360, def.WavePhaseSeconds);
            Assert.AreEqual(30, def.DuelSeconds);
            Assert.AreEqual(330, def.BossPhaseSeconds);
            Assert.AreEqual(720, def.TotalSeconds, "12 minutes: warlords at 6, duel 30 s, boss phase 5:30");
            Assert.AreEqual(75.0, def.ArmyAwarenessRange, 1e-9);
            Assert.AreEqual(10.0, def.ArmyFirstSeconds, 1e-9);
        }
    }
}
