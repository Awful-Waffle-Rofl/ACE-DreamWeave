using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.DriftTiers;
using ACE.Server.Managers;
using ACE.Server.Pinnacles;
using ACE.Server.WorldEvents.Hold;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>
    /// The runner's testable seams: the pre-EnterWorld creature writes (PrepareCreature), the knight's static Hold tuning, the
    /// arena suppression rule, and the manager lifecycle the runner relies on (B2: a won run holds the retail lock until its
    /// End; an Abort after a win is a Success, no refund).
    /// </summary>
    [TestClass]
    public class DriftDefenseRunnerTests
    {
        private static uint nextGuid = 0x7F6B0000;
        private static uint nextWcid = 996500;

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            TestGameTables.EnsureInitialized();
            DefaultPropertyManager.LoadDefaultProperties();
        }

        private static Creature Monster()
        {
            var weenie = new Weenie
            {
                WeenieClassId = nextWcid++,
                WeenieType = WeenieType.Creature,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Drift Placeholder" } },
                PropertiesBool = new Dictionary<PropertyBool, bool> { { PropertyBool.Attackable, true } },
                PropertiesInt = new Dictionary<PropertyInt, int> { { PropertyInt.Level, 425 } },
                PropertiesIID = new Dictionary<PropertyInstanceId, uint> { { PropertyInstanceId.ActivationTarget, 1999409155 } },
                PropertiesAttribute2nd = new Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd> { [PropertyAttribute2nd.MaxHealth] = new PropertiesAttribute2nd { InitLevel = 1000 } },
            };

            return new Creature(weenie, new ObjectGuid(nextGuid++));
        }

        // ---- PrepareCreature ---------------------------------------------------------------------------------------

        [TestMethod]
        public void PrepareCreature_StampsGateTransientRotActivation_ThenScales_ThenSetsTheExactLevel()
        {
            var calls = new List<(int Level, PinnacleTier Tier)>();
            var options = new ACE.Server.DriftTiers.DriftTierScalingDef { BossOffenseBandRatio = 1.25 }.ToOptions();
            var saved = DriftDefenseRunner.Scale;
            var tierKeys = DriftTierTunables.KeysFor("summoning");

            try
            {
                DriftDefenseRunner.Scale = (c, level, tier, mult, opts) =>
                {
                    Assert.AreSame(options, opts, "the tier's scaling options reach the scaling step");
                    // the gate is already on when the scaling runs (it is stamped first)
                    Assert.AreEqual(250, c.MinPlayerTargetLevel, "the level gate is stamped before anything else");
                    calls.Add((level, tier));
                    c.Level = tier == PinnacleTier.Boss ? (int)Math.Ceiling(level * 1.1) : level; // what Pinnacle's tier step does
                    return true;
                };

                var boss = Monster();
                Assert.AreEqual(1999409155u, boss.ActivationTarget, "fixture: the retail boss counter target");

                DriftDefenseRunner.PrepareCreature(boss, 250, new DriftPlannedSpawn(0, boss.WeenieClassId, 500, false, DriftSpawnKind.Boss), options, tierKeys);

                Assert.AreEqual(250, boss.MinPlayerTargetLevel);
                Assert.IsTrue(boss.IsTransientSpawn);
                Assert.AreEqual(-1.0, boss.TimeToRot);
                Assert.AreEqual(0u, boss.ActivationTarget, "a tier spawn never signals the retail Summoning counter");
                Assert.AreEqual(500, boss.Level, "SET after the Boss tier's ceil(L x 1.10)");
                Assert.AreSame(tierKeys, boss.DriftTier, "every defense creature carries its tier's dial keys (the damage dial)");

                var trash = Monster();
                DriftDefenseRunner.PrepareCreature(trash, 250, new DriftPlannedSpawn(1, trash.WeenieClassId, 377, true, DriftSpawnKind.Trash), options, tierKeys);
                Assert.AreEqual(377, trash.Level);
                Assert.AreSame(tierKeys, trash.DriftTier);

                var escort = Monster();
                DriftDefenseRunner.PrepareCreature(escort, 250, new DriftPlannedSpawn(1, escort.WeenieClassId, 450, false, DriftSpawnKind.Escort), options, tierKeys);
                Assert.AreSame(tierKeys, escort.DriftTier);

                CollectionAssert.AreEqual(new[] { (500, PinnacleTier.Boss), (377, PinnacleTier.Elite), (450, PinnacleTier.Elite) }, calls,
                    "bosses scale as Pinnacle Boss, everything else as Elite, at the planned level");
            }
            finally
            {
                DriftDefenseRunner.Scale = saved;
            }
        }

        // ---- the admin verb ---------------------------------------------------------------------------------------

        [TestMethod]
        public void AdminParse_DefenseHere()
        {
            var ok = ACE.Server.Command.Handlers.DriftTierAdminCommands.Parse(new[] { "defense", "summoning", "here" });
            Assert.IsNull(ok.Error);
            Assert.AreEqual("summoning", ok.TierId);
            Assert.AreEqual("Defense", ok.Verb.ToString());

            Assert.IsNotNull(ACE.Server.Command.Handlers.DriftTierAdminCommands.Parse(new[] { "defense", "summoning" }).Error, "needs 'here'");
            Assert.IsNotNull(ACE.Server.Command.Handlers.DriftTierAdminCommands.Parse(new[] { "defense", "summoning", "there" }).Error);
            Assert.IsNull(ACE.Server.Command.Handlers.DriftTierAdminCommands.Parse(new[] { "DEFENSE", "summoning", "HERE" }).Error, "case-insensitive");
        }

        // ---- the knight's tuning ---------------------------------------------------------------------------------

        /// <summary>B3: the defense knight's Hold tuning is static (no per-participant knob) and player healing is capped at 10% per 10 s.</summary>
        [TestMethod]
        public void KnightTuning_IsStatic_WithTheHealCap()
        {
            var t = ThreadDefenseHoldView.BuildTuning(90, 30, 0.10);

            Assert.AreEqual(90.0, t.UndefendedSeconds);
            Assert.AreEqual(90.0, t.UndefendedSecondsBase);
            Assert.AreEqual(0.0, t.UndefendedSecondsPerParticipant);
            Assert.AreEqual(0.0, t.UndefendedSecondsFloor);
            Assert.AreEqual(1.0, t.KnightDurability, "no group durability");
            Assert.AreEqual(1, t.Participants);
            Assert.AreEqual(30.0, t.MinDeathSeconds);
            Assert.IsTrue(t.PlayerHealEnabled);
            Assert.AreEqual(0.10, t.PlayerHealCap);
            Assert.IsFalse(t.ShrineEnabled);
            Assert.AreEqual(0.0, t.RegenPerSecond);

            var view = new ThreadDefenseHoldView(t);
            Assert.AreEqual(1, view.ParticipantCount, "the view never reports a headcount");
        }

        [TestMethod]
        public void KnightTuning_MultipliesBothKnightSeconds_AndKeepsTheHealCap()
        {
            var def = new DriftDefenseDef { KnightUndefendedSeconds = 450, KnightMinDeathSeconds = 150, KnightPlayerHealCap = 0.10 };

            var k = DriftDefenseRules.KnightTuning(def, 2.0);

            Assert.AreEqual(900.0, k.UndefendedSeconds);
            Assert.AreEqual(300.0, k.MinDeathSeconds);
            Assert.AreEqual(0.10, k.PlayerHealCap, "the heal cap is not scaled");

            // What the runner hands the Hold view (DriftDefenseRunner.Start, pinned in DriftDefenseWiringPinTests).
            var t = ThreadDefenseHoldView.BuildTuning(k.UndefendedSeconds, k.MinDeathSeconds, k.PlayerHealCap);
            Assert.AreEqual(900.0, t.UndefendedSeconds);
            Assert.AreEqual(900.0, t.UndefendedSecondsBase);
            Assert.AreEqual(300.0, t.MinDeathSeconds);
            Assert.IsTrue(t.PlayerHealEnabled);
            Assert.AreEqual(0.10, t.PlayerHealCap);

            var one = DriftDefenseRules.KnightTuning(def, 1.0);
            Assert.AreEqual(450.0, one.UndefendedSeconds, "dial 1: the block's numbers exactly");
            Assert.AreEqual(150.0, one.MinDeathSeconds);

            Assert.AreEqual(450.0, DriftDefenseRules.KnightTuning(def, double.NaN).UndefendedSeconds, "a non-finite dial reads as 1");
            Assert.AreEqual(150.0, DriftDefenseRules.KnightTuning(def, 0.0).MinDeathSeconds, "a non-positive dial reads as 1");
        }

        [TestMethod]
        public void KnightTuning_ZeroCap_KeepsHealingOff_AsThreadDefense()
        {
            Assert.IsFalse(ThreadDefenseHoldView.BuildTuning(90, 30, 0).PlayerHealEnabled);
            Assert.IsFalse(ThreadDefenseHoldView.BuildTuning(90, 30, double.NaN).PlayerHealEnabled);
            Assert.IsFalse(ThreadDefenseHoldView.BuildTuning(90, 30).PlayerHealEnabled, "Thread Defense's two-argument form is unchanged");
        }

        // ---- arena suppression -----------------------------------------------------------------------------------

        [TestMethod]
        public void Arena_SuppressesOnlyDynamicEncounterGeneratorsOfAHeldBlock_AndIsCounted()
        {
            DriftTierArena.ResetForTests();

            try
            {
                Assert.IsFalse(DriftTierArena.Suppresses(0x72C9, 0, true, 2002), "nothing held");

                DriftTierArena.Suppress(0x72C9, 0, new uint[] { 2002 });

                Assert.IsTrue(DriftTierArena.Suppresses(0x72C9, 0, true, 2002), "the drudge encounter generator");
                Assert.IsFalse(DriftTierArena.Suppresses(0x72C9, 0, false, 2002), "a static (landblock_instance) generator is never touched");
                Assert.IsFalse(DriftTierArena.Suppresses(0x72C9, 0, true, 72813), "not an encounter wcid of this block");
                Assert.IsFalse(DriftTierArena.Suppresses(0x72C8, 0, true, 2002), "another block");
                Assert.IsFalse(DriftTierArena.Suppresses(0x72C9, 5, true, 2002), "another instance");

                DriftTierArena.Suppress(0x72C9, 0, new uint[] { 2002 });
                DriftTierArena.Release(0x72C9, 0);
                Assert.IsTrue(DriftTierArena.Suppresses(0x72C9, 0, true, 2002), "still held by the second holder");

                DriftTierArena.Release(0x72C9, 0);
                Assert.IsFalse(DriftTierArena.Suppresses(0x72C9, 0, true, 2002), "the last release lifts it");
                Assert.IsFalse(DriftTierArena.Any);

                DriftTierArena.Release(0x72C9, 0);
                Assert.IsFalse(DriftTierArena.Any, "an extra release is a no-op");
            }
            finally
            {
                DriftTierArena.ResetForTests();
            }
        }

        [TestMethod]
        public void Arena_NullOrUnplacedGenerator_IsNeverSuppressed()
        {
            DriftTierArena.ResetForTests();

            try
            {
                DriftTierArena.Suppress(0x72C9, 0, new uint[] { 2002 });
                Assert.IsFalse(DriftTierArena.SuppressesEncounterSpawn(null));
                Assert.IsFalse(DriftTierArena.SuppressesEncounterSpawn(Monster()), "no landblock");
            }
            finally
            {
                DriftTierArena.ResetForTests();
            }
        }

        // ---- the manager lifecycle the runner relies on -----------------------------------------------------------

        private sealed class FakeRunner : IDriftDefenseRunner, IDriftTierRefund
        {
            public bool Won;
            public readonly List<string> Calls = new List<string>();

            public void Start(DriftTierDef tier, Position position, DriftTierStarter starter) => Calls.Add("start");
            public void Stop(DriftTierDef tier, DriftTierEndReason reason) => Calls.Add("stop " + reason);
            public bool HasWon(string tierId) => Won;
            public void Refund(DriftTierDef tier, DriftTierStarter starter, IReadOnlyList<uint> tomeWcids, string reason) => Calls.Add("refund");
        }

        private const string Ready = "SummoningTthuunReady";

        private static (DriftTierManager Manager, FakeRunner Runner, DriftTierEventLock Lock, List<string> Events) Active()
        {
            var runner = new FakeRunner();
            var eventLock = new DriftTierEventLock();
            var events = runner.Calls;   // one ordered log: the runner's calls and the retail event's, interleaved as they happen
            var now = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

            var env = new DriftTierEnvironment
            {
                Enabled = () => true,
                Now = () => now,
                IsEventOn = n => n == Ready,
                Defense = runner,
                Refund = runner,
                EventLock = eventLock,
                StopEvent = n => events.Add("stop " + n),
                StartEvent = n => events.Add(eventLock.TryRefuseStart(n) ? "start-refused " + n : "start " + n),
            };

            var o = DriftTierTestData.Good();
            var store = DriftTierStore.Parse(new[] { ("testtier.json", o.ToJsonString()) });
            Assert.AreEqual(1, store.Tiers.Count, string.Join("; ", store.Diagnostics));

            var manager = new DriftTierManager(env, store);
            var request = new DriftTierArmRequest { Position = new Position(0x72C9001D, 95.9f, 98.9f, 79.8f, 0, 0, 0, 1, 0), Starter = new DriftTierStarter(1, "Tester") };

            Assert.AreEqual(DriftTierArmRefusal.None, manager.Arm("testtier", request, out _, ignoreMasterSwitch: true));
            manager.TickAt(now);
            Assert.AreEqual(DriftTierState.Active, manager.StateOf("testtier"));
            CollectionAssert.Contains(runner.Calls, "start");

            return (manager, runner, eventLock, events);
        }

        /// <summary>B2: after a win the run stays Active and Ready stays locked until the runner's End (the claim NPC gone).</summary>
        [TestMethod]
        public void Won_RunHoldsTheRetailLockUntilItsEnd()
        {
            var (manager, runner, eventLock, events) = Active();

            runner.Won = true;   // the runner's Win: no End is called

            for (var i = 0; i < 5; i++)
                manager.TickAt(new DateTime(2026, 12, 1, 12, 5, i, DateTimeKind.Utc));

            Assert.AreEqual(DriftTierState.Active, manager.StateOf("testtier"));
            Assert.IsTrue(eventLock.IsLocked(Ready), "Ready held while Defense Tulmada lingers");
            Assert.AreEqual("start-refused " + Ready, Refuse(eventLock), "a retail re-arm is refused meanwhile");

            Assert.IsTrue(manager.End("testtier", DriftTierEndReason.Success, "claim window ended"));
            Assert.IsFalse(eventLock.IsLocked(Ready));
            CollectionAssert.Contains(events, "start " + Ready, "released and restarted at End");
        }

        private static string Refuse(DriftTierEventLock l) => l.TryRefuseStart(Ready) ? "start-refused " + Ready : "started";

        [TestMethod]
        public void AbortAfterAWin_EndsAsSuccess_WithNoRefund()
        {
            var (manager, runner, _, _) = Active();
            runner.Won = true;

            Assert.IsTrue(manager.End("testtier", DriftTierEndReason.Abort, "server shutdown"));
            CollectionAssert.Contains(runner.Calls, "stop Success");
            CollectionAssert.DoesNotContain(runner.Calls, "refund");
        }

        /// <summary>Review item 4: a manager-initiated end (admin end, shutdown) tears the defense down BEFORE the retail event restarts.</summary>
        [TestMethod]
        public void ManagerEnd_StopsTheDefense_BeforeTheRetailEventRestarts()
        {
            var (manager, runner, eventLock, _) = Active();

            Assert.IsTrue(manager.End("testtier", DriftTierEndReason.Abort, "admin end"));

            var stop = runner.Calls.IndexOf("stop Abort");
            var restart = runner.Calls.IndexOf("start " + Ready);

            Assert.IsTrue(stop >= 0, string.Join(", ", runner.Calls));
            Assert.IsTrue(restart >= 0, string.Join(", ", runner.Calls));
            Assert.IsTrue(stop < restart, "defense stop before the restart: " + string.Join(", ", runner.Calls));
            Assert.IsFalse(eventLock.IsLocked(Ready));
        }

        [TestMethod]
        public void AbortBeforeAWin_StillRefunds()
        {
            var (manager, runner, _, _) = Active();

            Assert.IsTrue(manager.End("testtier", DriftTierEndReason.Abort, "server shutdown"));
            CollectionAssert.Contains(runner.Calls, "stop Abort");
            CollectionAssert.Contains(runner.Calls, "refund");
        }
    }
}
