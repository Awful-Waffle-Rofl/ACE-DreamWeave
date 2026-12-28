using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldEvents;
using ACE.Server.WorldEvents.Battle;
using ACE.Server.WorldEvents.Defs;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Battle World Event P4: the objective's phases, win and fail rules, per-side wave top-up and credit rule, driven by a fake host and a
    /// fake clock (no landblock, no spawner, no PropertyManager).
    /// </summary>
    [TestClass]
    public class WorldEventBattleObjectiveTests
    {
        private const double Start = 1000;
        private static uint nextWcid = 994000;
        private static uint nextGuid = 0x7D200000;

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
            ThornsCloseRangeTests.EnsurePlayerTypeInitializable();
        }

        private static Player BarePlayer()
        {
            var player = (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player));
            GuidField(player) = new ObjectGuid(0x50000800);
            BiotaField(player) = new ACE.Entity.Models.Biota
            {
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Tester" } },
            };
            BiotaLockField(player) = new ReaderWriterLockSlim();
            return player;
        }

        // ---- fixtures ------------------------------------------------------------------------------------------------

        private sealed class FakeHost : IBattleHost
        {
            public int Audience = 0;
            public double SourceInterval = 45;
            public readonly Dictionary<BattleSide, int> Live = new Dictionary<BattleSide, int> { [BattleSide.A] = 0, [BattleSide.B] = 0 };
            public readonly List<(BattleSide side, double at, string trigger, int maxAlive)> Waves = new List<(BattleSide, double, string, int)>();
            public readonly List<string> Announced = new List<string>();
            public readonly Dictionary<BattleSide, uint> Bosses = new Dictionary<BattleSide, uint>();
            public bool IssueResult = true;
            public bool RetryResult = true;
            public bool RetryPlaces = true;
            public int RetryCalls;
            public readonly HashSet<BattleSide> Gone = new HashSet<BattleSide>();
            public bool PlaceBossesOnIssue = true;
            public int IssueCalls;
            public int PortalCalls;
            public int DuelCalls;
            public TimeSpan DuelFor;
            public int MarchCalls;
            public uint NextBossGuid = 0x7D2F0001;

            public void PlacePortals() => PortalCalls++;

            public int LiveCount(BattleSide side) => Live[side];

            public int AudienceCount => Audience;

            public double SourceWaveIntervalSeconds => SourceInterval;

            public bool SendWave(BattleSide side, double now, bool initial, string trigger, int maxAlive)
            {
                Waves.Add((side, now, trigger, maxAlive));
                return true;
            }

            public bool RetryBosses(double now)
            {
                RetryCalls++;

                if (RetryResult && RetryPlaces)
                {
                    foreach (var side in new[] { BattleSide.A, BattleSide.B })
                        if (!Bosses.ContainsKey(side))
                            Bosses[side] = NextBossGuid++;
                }

                return RetryResult;
            }

            public bool BossGone(BattleSide side) => Gone.Contains(side);

            public bool IssueBosses(double now)
            {
                IssueCalls++;

                if (IssueResult && PlaceBossesOnIssue)
                {
                    Bosses[BattleSide.A] = NextBossGuid++;
                    Bosses[BattleSide.B] = NextBossGuid++;
                }

                return IssueResult;
            }

            public uint BossGuid(BattleSide side) => Bosses.TryGetValue(side, out var g) ? g : 0u;

            public BattleSide BossSideOf(uint guid) => Bosses.FirstOrDefault(kv => kv.Value == guid).Key;

            public bool BeginDuel(TimeSpan duration)
            {
                DuelCalls++;
                DuelFor = duration;
                return true;
            }

            public void March(double now) => MarchCalls++;

            public void Announce(string line) => Announced.Add(line);
        }

        private sealed class Rig
        {
            public FakeHost Host = new FakeHost();
            public BattleDef Def;
            public GoalDef Goal;
            public double ActiveAt = Start;
            public BattleObjective Objective;

            public Rig(Action<BattleDef> tweak = null)
            {
                Def = new BattleDef
                {
                    WavePhaseSeconds = 480,
                    DuelSeconds = 30,
                    BossPhaseSeconds = 600,
                    BossPhaseWaveRateMultiplier = 0.5,
                    WaveIntervalSeconds = 45,
                    FirstWaveDelaySeconds = 3,
                    WaveSize = new ScaledCount { Base = 3, PerParticipant = 0.5, Cap = 8 },
                    MaxAlivePerSide = new ScaledCount { Base = 8, PerParticipant = 2, Cap = 20 },
                    Radius = 27
                };

                tweak?.Invoke(Def);

                Goal = new GoalDef { Id = "battle", TypeKind = GoalType.Battle, Battle = Def };
                Objective = new BattleObjective(Goal, Host, () => ActiveAt, null);
            }

            public void TickTo(double secondsAfterActive) => Objective.Tick(ActiveAt + secondsAfterActive);
        }

        private static Creature Roster(BattleSide side, uint? guid = null)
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

            var creature = new Creature(weenie, new ObjectGuid(guid ?? nextGuid++));
            creature.Health.Current = creature.Health.MaxValue;
            SpawnedCreatureHostility.MakeHostileToPlayers(creature);
            SpawnedCreatureHostility.StampBattleSide(creature, side);

            return creature;
        }

        /// <summary>A creature of side A that died with no player damage at all (killed by the other army).</summary>
        private static Creature UnearnedVictim(uint guid)
        {
            var victim = Roster(BattleSide.A, guid);
            var attacker = Roster(BattleSide.B);
            var applied = (uint)-victim.UpdateVitalDelta(victim.Health, -5000);
            victim.DamageHistory.Add(attacker, DamageType.Pierce, applied);

            Assert.IsTrue(victim.IsBattleDeathUnearned, "fixture: the death is unearned");
            return victim;
        }

        private static Creature Dead(uint guid) => Roster(BattleSide.A, guid);

        /// <summary>Takes the rig to the moment both warlords stand and the duel has begun (tick at +480 places them, the next tick begins the duel).</summary>
        private static void ToDuel(Rig rig)
        {
            rig.TickTo(480);
            rig.TickTo(481);
        }

        // ---- the phases ------------------------------------------------------------------------------------------------

        [TestMethod]
        public void NothingHappensBeforeTheRunIsActive()
        {
            var rig = new Rig();
            rig.ActiveAt = 0;

            rig.Objective.Tick(5000);

            Assert.AreEqual(0, rig.Host.Waves.Count);
            Assert.AreEqual(0, rig.Host.MarchCalls);
            Assert.IsNull(rig.Objective.FailureOutcome);
            Assert.IsFalse(rig.Objective.IsComplete);
        }

        [TestMethod]
        public void Staged_PlacesThePortalsOnce()
        {
            var rig = new Rig();

            rig.Objective.OnStaged(Start - 30);

            Assert.AreEqual(1, rig.Host.PortalCalls);
        }

        [TestMethod]
        public void WavesPhase_RunsUntilTheWavePhaseElapses_ThenTheWarlordsAreSentExactlyOnce()
        {
            var rig = new Rig();

            rig.TickTo(10);
            rig.TickTo(479);

            Assert.AreEqual(BattlePhase.Waves, rig.Objective.Phase);
            Assert.AreEqual(0, rig.Host.IssueCalls, "the warlords wait for the wave phase");

            rig.TickTo(480);

            Assert.AreEqual(BattlePhase.Duel, rig.Objective.Phase);
            Assert.AreEqual(1, rig.Host.IssueCalls);

            rig.TickTo(481);
            rig.TickTo(500);
            rig.TickTo(520);

            Assert.AreEqual(1, rig.Host.IssueCalls, "sent exactly once");
        }

        [TestMethod]
        public void TheDuelBeginsWhenBothWarlordsStand_WithTheConfiguredWindow_AndTheArrivalLine()
        {
            var rig = new Rig();

            rig.TickTo(480);

            Assert.AreEqual(1, rig.Host.DuelCalls, "both bosses were placed on the issue tick, so the duel begins at once");
            Assert.AreEqual(TimeSpan.FromSeconds(30), rig.Host.DuelFor);
            Assert.AreEqual(1, rig.Host.Announced.Count);
            StringAssert.Contains(rig.Host.Announced[0], "The warlords step through. They settle their own feud first.");

            rig.TickTo(485);
            Assert.AreEqual(1, rig.Host.DuelCalls, "begun once");
        }

        [TestMethod]
        public void DuelEnds_AtTheWindow_WithTheTurnOnEveryoneLine_AndTheBossClockStartsThen()
        {
            var rig = new Rig();

            ToDuel(rig);
            rig.TickTo(509);
            Assert.AreEqual(BattlePhase.Duel, rig.Objective.Phase);

            rig.TickTo(510);

            Assert.AreEqual(BattlePhase.Boss, rig.Objective.Phase);
            Assert.AreEqual(2, rig.Host.Announced.Count);
            StringAssert.Contains(rig.Host.Announced[1], "The warlords turn on everyone else.");
        }

        [TestMethod]
        public void ABossDyingInTheDuel_EndsItEarly_AndTheTurnLineIsNotSaid()
        {
            var rig = new Rig();

            ToDuel(rig);
            var loser = rig.Host.Bosses[BattleSide.A];

            rig.Objective.OnCreatureDied(Dead(loser), null, null);
            rig.TickTo(490);

            Assert.AreEqual(BattlePhase.Boss, rig.Objective.Phase);
            Assert.AreEqual(1, rig.Host.Announced.Count, "only the arrival line: one warlord fell, so there is no pair left to turn on anyone");
        }

        // ---- win and fail -------------------------------------------------------------------------------------------------

        [TestMethod]
        public void BothWarlordsDead_IsComplete_WhateverKilledThem()
        {
            var rig = new Rig();

            ToDuel(rig);
            rig.Objective.OnCreatureDied(UnearnedVictim(rig.Host.Bosses[BattleSide.A]), null, null);

            Assert.IsFalse(rig.Objective.IsComplete, "one warlord down is not a win");

            rig.Objective.OnCreatureDied(Dead(rig.Host.Bosses[BattleSide.B]), null, null);

            Assert.IsTrue(rig.Objective.IsComplete, "the warlord killed by the other army counts like any other death");
            Assert.IsNull(rig.Objective.FailureOutcome);
        }

        [TestMethod]
        public void AnOrdinaryCreatureDying_NeverCountsTowardTheWin()
        {
            var rig = new Rig();

            ToDuel(rig);
            rig.Objective.OnCreatureDied(Dead(0x7D2FFFFF), null, null);
            rig.Objective.OnCreatureDied(Dead(0x7D2FFFFE), null, null);

            Assert.IsFalse(rig.Objective.IsComplete);
        }

        [TestMethod]
        public void NotCompleteWhileTheWarlordsAreNotPlaced()
        {
            var rig = new Rig();
            rig.Host.PlaceBossesOnIssue = false;

            rig.TickTo(480);

            Assert.IsFalse(rig.Objective.IsComplete, "no boss guids: nothing is dead, nothing is won");
        }

        [TestMethod]
        public void BossPhaseRunningOut_FailsWithATimeout_ButNotOnTheSameTickBothFall()
        {
            var rig = new Rig();

            ToDuel(rig);
            rig.TickTo(510);          // boss phase begins
            rig.TickTo(1109);
            Assert.IsNull(rig.Objective.FailureOutcome, "one second early");

            rig.TickTo(1110);
            Assert.AreEqual(WorldEventOutcome.FailedTimeout, rig.Objective.FailureOutcome);

            rig.Objective.OnCreatureDied(Dead(rig.Host.Bosses[BattleSide.A]), null, null);
            rig.Objective.OnCreatureDied(Dead(rig.Host.Bosses[BattleSide.B]), null, null);

            Assert.IsNull(rig.Objective.FailureOutcome, "both dead: the win is read first");
            Assert.IsTrue(rig.Objective.IsComplete);
        }

        [TestMethod]
        public void NoTimeoutBeforeTheBossPhase()
        {
            var rig = new Rig();

            rig.TickTo(470);
            Assert.IsNull(rig.Objective.FailureOutcome);

            ToDuel(rig);
            rig.TickTo(500);
            Assert.IsNull(rig.Objective.FailureOutcome, "the duel window is not on the boss clock");
        }

        [TestMethod]
        public void WarlordsThatCannotBeMade_FailTheRun_NeverAbortIt()
        {
            var rig = new Rig();
            rig.Host.IssueResult = false;

            rig.TickTo(480);

            Assert.AreEqual(WorldEventOutcome.FailedTimeout, rig.Objective.FailureOutcome, "the failure path pays the consolation cache; an abort pays nothing");
        }

        [TestMethod]
        public void WarlordsNeverPlaced_AreRetriedOnce_ThenTheRunFailsNormally()
        {
            var rig = new Rig();
            rig.Host.PlaceBossesOnIssue = false;
            rig.Host.RetryPlaces = false;

            var grace = WorldEventBattleRules.BossPlacementGraceSeconds;

            rig.TickTo(480);
            rig.TickTo(480 + grace - 1);
            Assert.IsNull(rig.Objective.FailureOutcome, "still inside the grace");
            Assert.AreEqual(0, rig.Host.RetryCalls);

            rig.TickTo(480 + grace);
            Assert.AreEqual(1, rig.Host.RetryCalls, "one retry when the grace runs out");
            Assert.IsNull(rig.Objective.FailureOutcome, "the retry has its own grace");

            rig.TickTo(480 + grace + grace - 1);
            Assert.IsNull(rig.Objective.FailureOutcome);

            rig.TickTo(480 + grace + grace);
            Assert.AreEqual(WorldEventOutcome.FailedTimeout, rig.Objective.FailureOutcome, "the normal failure (failure line, consolation cache), not an abort");
            Assert.AreEqual(1, rig.Host.RetryCalls, "retried once, never again");
            Assert.AreEqual(0, rig.Host.DuelCalls, "no duel with a missing warlord");
        }

        [TestMethod]
        public void ARetriedWarlordThatLands_StartsTheDuelAsUsual()
        {
            var rig = new Rig();
            rig.Host.PlaceBossesOnIssue = false;

            rig.TickTo(480);
            rig.TickTo(480 + WorldEventBattleRules.BossPlacementGraceSeconds);
            Assert.AreEqual(1, rig.Host.RetryCalls);

            rig.TickTo(480 + WorldEventBattleRules.BossPlacementGraceSeconds + 1);

            Assert.AreEqual(1, rig.Host.DuelCalls);
            Assert.IsNull(rig.Objective.FailureOutcome);
            Assert.AreEqual(BattlePhase.Duel, rig.Objective.Phase);
        }

        [TestMethod]
        public void ARetryThatCannotBeSent_FailsTheRunAtOnce()
        {
            var rig = new Rig();
            rig.Host.PlaceBossesOnIssue = false;
            rig.Host.RetryResult = false;

            rig.TickTo(480);
            rig.TickTo(480 + WorldEventBattleRules.BossPlacementGraceSeconds);

            Assert.AreEqual(WorldEventOutcome.FailedTimeout, rig.Objective.FailureOutcome);
        }

        // ---- the win is robust to threads and to a missed death event ---------------------------------------------------

        [TestMethod]
        public void WarlordsGone_IsAWin_EvenWhenNoDeathEventWasDelivered_OnceSeenGoneForTheDebounce()
        {
            var rig = new Rig();

            ToDuel(rig);
            rig.Host.Gone.Add(BattleSide.A);
            rig.TickTo(482);
            Assert.IsFalse(rig.Objective.IsComplete, "one warlord down is not a win");

            rig.Host.Gone.Add(BattleSide.B);
            rig.TickTo(483);
            rig.TickTo(484.9);
            Assert.IsFalse(rig.Objective.IsComplete, "side B has been gone for under the debounce");

            rig.TickTo(485);

            Assert.IsTrue(rig.Objective.IsComplete, "both creatures are dead: a death event that never reached the objective cannot leave the win undecided");
            Assert.IsNull(rig.Objective.FailureOutcome);
        }

        [TestMethod]
        public void TheGoneFallback_WaitsForTheDebounce_SoTheLastKillIsCreditedFirst()
        {
            var rig = new Rig();

            ToDuel(rig);
            rig.Host.Gone.Add(BattleSide.A);
            rig.Host.Gone.Add(BattleSide.B);

            rig.TickTo(490);
            Assert.IsFalse(rig.Objective.IsComplete, "the creatures read dead, but Die() has not forwarded the death yet: the run must not finish now");

            rig.TickTo(490 + WorldEventBattleRules.BossGoneDebounceSeconds - 0.1);
            Assert.IsFalse(rig.Objective.IsComplete);

            rig.TickTo(490 + WorldEventBattleRules.BossGoneDebounceSeconds);
            Assert.IsTrue(rig.Objective.IsComplete, "still gone after the debounce: count it");
        }

        [TestMethod]
        public void TheDeathEvent_IsNeverDebounced()
        {
            var rig = new Rig();

            ToDuel(rig);
            rig.Host.Gone.Add(BattleSide.A);
            rig.Host.Gone.Add(BattleSide.B);
            rig.TickTo(490);

            // fresh objective, same moment: the events themselves finish it at once
            var other = new Rig();
            ToDuel(other);
            other.Objective.OnCreatureDied(Dead(other.Host.Bosses[BattleSide.A]), null, null);
            other.Objective.OnCreatureDied(Dead(other.Host.Bosses[BattleSide.B]), null, null);

            Assert.IsTrue(other.Objective.IsComplete, "events count at once, with no tick in between");
        }

        [TestMethod]
        public void AWarlordSeenGoneAndThenNot_RestartsTheDebounce()
        {
            var rig = new Rig();

            ToDuel(rig);
            rig.Host.Gone.Add(BattleSide.A);
            rig.Host.Gone.Add(BattleSide.B);
            rig.TickTo(490);

            rig.Host.Gone.Remove(BattleSide.B);   // a flicker: it reads alive again
            rig.TickTo(491.5);
            rig.Host.Gone.Add(BattleSide.B);
            rig.TickTo(492);                      // gone again, but only just
            rig.TickTo(493);

            Assert.IsFalse(rig.Objective.IsComplete, "side B has only been gone since 492");

            rig.TickTo(494);
            Assert.IsTrue(rig.Objective.IsComplete);
        }

        [TestMethod]
        public void AWarlordGoneBeforeItWasPlaced_IsNotCounted()
        {
            var rig = new Rig();
            rig.Host.PlaceBossesOnIssue = false;
            rig.Host.Gone.Add(BattleSide.A);
            rig.Host.Gone.Add(BattleSide.B);

            rig.TickTo(480);
            rig.TickTo(520);

            Assert.IsFalse(rig.Objective.IsComplete, "nothing placed, nothing won");
        }

        [TestMethod]
        public void BothWarlordsDyingOnTwoThreadsAtOnce_IsAlwaysAWin()
        {
            var bossA = Dead(0x7D2F0001);
            var bossB = Dead(0x7D2F0002);

            for (var i = 0; i < 1000; i++)
            {
                var rig = new Rig();

                ToDuel(rig);
                Assert.AreEqual(0x7D2F0001u, rig.Host.Bosses[BattleSide.A]);
                Assert.AreEqual(0x7D2F0002u, rig.Host.Bosses[BattleSide.B]);

                using var barrier = new System.Threading.Barrier(2);
                var objective = rig.Objective;

                var first = System.Threading.Tasks.Task.Run(() => { barrier.SignalAndWait(); objective.OnCreatureDied(bossA, null, null); });
                var second = System.Threading.Tasks.Task.Run(() => { barrier.SignalAndWait(); objective.OnCreatureDied(bossB, null, null); });

                System.Threading.Tasks.Task.WaitAll(first, second);

                Assert.IsTrue(objective.IsComplete, $"iteration {i}: a death was lost");
            }
        }

        // ---- credit ----------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void CountsAsCredit_IsFalseOnlyForAnUnearnedBattleDeath()
        {
            var rig = new Rig();

            Assert.IsTrue(rig.Objective.CountsAsCredit(null), "a death the run cannot identify keeps the default");
            Assert.IsFalse(rig.Objective.CountsAsCredit(UnearnedVictim(0x7D2FF100)), "killed by the other army: no credit");

            var earned = Roster(BattleSide.A, 0x7D2FF101);
            var applied = (uint)-earned.UpdateVitalDelta(earned.Health, -5000);
            earned.DamageHistory.Add(BarePlayer(), DamageType.Pierce, applied);

            Assert.IsFalse(earned.IsBattleDeathUnearned, "fixture: a player dealt damage");
            Assert.IsTrue(rig.Objective.CountsAsCredit(earned), "a player's damage earns the death");

            var plain = Roster(BattleSide.None, 0x7D2FF102);
            Assert.IsTrue(rig.Objective.CountsAsCredit(plain), "a creature of no side is never unearned");
        }

        // ---- the waves ------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void TheNextWave_WaitsForTheCurrentOneToBeKilled_ThenComesAtOnce()
        {
            var rig = new Rig();

            rig.TickTo(3);
            Assert.AreEqual(2, rig.Host.Waves.Count, "one initial wave per side");

            rig.Host.Live[BattleSide.A] = 4;
            rig.Host.Live[BattleSide.B] = 4;
            rig.TickTo(4);

            // Long past the 45 s interval, the current waves still stand: no new wave for either side.
            rig.TickTo(200);
            Assert.AreEqual(2, rig.Host.Waves.Count, "nothing is sent while the current wave stands, whatever the interval");

            rig.Host.Live[BattleSide.A] = 0;   // side A's wave is killed
            rig.TickTo(201);
            Assert.AreEqual(3, rig.Host.Waves.Count, "the next wave comes on the first tick after the kill");
            Assert.AreEqual(BattleSide.A, rig.Host.Waves[2].side, "only the cleared side");
            Assert.AreEqual("cleared", rig.Host.Waves[2].trigger);
        }

        [TestMethod]
        public void EachSide_WaitsOnlyForItsOwnWave()
        {
            var rig = new Rig();

            rig.TickTo(3);
            rig.Host.Live[BattleSide.A] = 3;
            rig.Host.Live[BattleSide.B] = 3;
            rig.TickTo(4);

            rig.Host.Live[BattleSide.B] = 0;
            rig.TickTo(5);

            Assert.AreEqual(3, rig.Host.Waves.Count);
            Assert.AreEqual(BattleSide.B, rig.Host.Waves[2].side, "side B's clear never waits on side A's survivors");
        }

        [TestMethod]
        public void AWaveStillOnItsWayIn_IsNotTakenForKilled()
        {
            var rig = new Rig();

            rig.TickTo(3);
            Assert.AreEqual(2, rig.Host.Waves.Count);

            // The adopt runs on a landblock queue: for a few ticks the sent wave counts 0 though nothing was killed.
            rig.TickTo(4);
            rig.TickTo(10);
            Assert.AreEqual(2, rig.Host.Waves.Count, "a count of 0 before the wave was ever seen standing is not a kill");

            rig.Host.Live[BattleSide.A] = 5;
            rig.TickTo(11);
            rig.Host.Live[BattleSide.A] = 0;
            rig.TickTo(12);
            Assert.AreEqual(3, rig.Host.Waves.Count, "seen standing, then gone: the next wave goes");
        }

        [TestMethod]
        public void AWaveThatNeverArrives_IsResentAfterTheInterval_NotEveryTick()
        {
            var rig = new Rig();

            rig.TickTo(3);
            rig.TickTo(47);
            Assert.AreEqual(2, rig.Host.Waves.Count, "inside the 45 s interval");

            rig.TickTo(48);
            Assert.AreEqual(4, rig.Host.Waves.Count, "neither side's wave ever stood: both are resent at the interval");
            Assert.IsTrue(rig.Host.Waves.Skip(2).All(w => w.trigger == "retry"));
        }

        [TestMethod]
        public void TheCapScalesWithTheAudience_AndStopsAtItsCap()
        {
            var rig = new Rig();
            rig.Host.Audience = 4;     // 8 + ceil(2 * 4) = 16

            rig.TickTo(3);
            Assert.IsTrue(rig.Host.Waves.All(w => w.maxAlive == 16), "base 8 + 2 per participant");

            var big = new Rig();
            big.Host.Audience = 40;    // capped at 20

            big.TickTo(3);
            Assert.IsTrue(big.Host.Waves.All(w => w.maxAlive == 20), "never above the cap");
        }

        [TestMethod]
        public void TheFirstWave_WaitsForTheFirstWaveDelay()
        {
            var rig = new Rig();

            rig.TickTo(2);
            Assert.AreEqual(0, rig.Host.Waves.Count);

            rig.TickTo(3);
            Assert.AreEqual(2, rig.Host.Waves.Count);
            Assert.IsTrue(rig.Host.Waves.All(w => w.trigger == "initial"));
        }

        [TestMethod]
        public void BossPhase_StretchesTheResendInterval_ButAKilledWaveIsStillFollowedAtOnce()
        {
            var rig = new Rig();

            Assert.AreEqual(45, rig.Objective.CurrentWaveInterval(), 1e-9);

            ToDuel(rig);

            Assert.AreEqual(90, rig.Objective.CurrentWaveInterval(), 1e-9, "45 s / 0.5 once the warlords are out");

            rig.Host.Live[BattleSide.A] = 4;
            rig.Host.Live[BattleSide.B] = 4;
            rig.TickTo(600);
            rig.Host.Waves.Clear();

            rig.Host.Live[BattleSide.A] = 0;
            rig.TickTo(601);
            Assert.AreEqual(1, rig.Host.Waves.Count, "the duel/boss rate never holds back the wave after a kill");
            Assert.AreEqual(BattleSide.A, rig.Host.Waves[0].side);
        }

        [TestMethod]
        public void TheWaveIntervalFallsBackToTheSourcesWhenTheBattleSetsNone()
        {
            var rig = new Rig(d => d.WaveIntervalSeconds = 0);
            rig.Host.SourceInterval = 60;

            Assert.AreEqual(60, rig.Objective.CurrentWaveInterval(), 1e-9);
        }

        [TestMethod]
        public void TheMarchPassRunsOnItsOwnInterval_NotEveryTick()
        {
            var rig = new Rig();

            rig.TickTo(1);
            rig.TickTo(2);
            Assert.AreEqual(1, rig.Host.MarchCalls, "second tick is inside the 2 s march interval");

            rig.TickTo(3.5);
            Assert.AreEqual(2, rig.Host.MarchCalls);
        }

        // ---- the hooks ---------------------------------------------------------------------------------------------------

        [TestMethod]
        public void TheObjectiveTakesOverTheWaveCadence_HoldsTheNeighbours_AndHasNoKillTarget()
        {
            var rig = new Rig();

            Assert.IsTrue(rig.Objective.ReplacesWaveCadence);
            Assert.IsTrue(rig.Objective.HoldsAdjacentLandblocks);
            Assert.IsNull(rig.Objective.RemainingKills);
            Assert.AreEqual(47f, rig.Objective.ArenaRadius.Value, 1e-3, "the portal ring plus 20 m");
        }

        [TestMethod]
        public void ProgressText_NamesThePhase_InAscii()
        {
            var rig = new Rig();

            rig.TickTo(60);
            StringAssert.Contains(rig.Objective.ProgressText, "7:00");

            ToDuel(rig);
            StringAssert.Contains(rig.Objective.ProgressText, "duel");

            rig.TickTo(520);
            StringAssert.Contains(rig.Objective.ProgressText, "2 warlords");

            rig.Objective.OnCreatureDied(Dead(rig.Host.Bosses[BattleSide.A]), null, null);
            StringAssert.Contains(rig.Objective.ProgressText, "1 of 2 warlords");

            Assert.IsTrue(rig.Objective.ProgressText.All(c => c < 128), "ASCII only");
        }

        // ---- the Battle settings (world_events_battle_*) reach the objective -----------------------------------------------

        private static BattleObjective WithSettings(Rig rig, FakeHost host, Dictionary<string, string> stored)
            => new BattleObjective(rig.Goal, host, () => rig.ActiveAt, null,
                () => WorldEventBattleSettingsResolver.Effective(rig.Goal, p => stored.TryGetValue(p, out var v) ? v : null));

        private static string Prop(string key) => BattleKeys.PropertyPrefix + key;

        [TestMethod]
        public void Settings_WavePhaseSeconds_MovesWhenTheWarlordsArrive_AndTheControlRunDoesNot()
        {
            var rig = new Rig();
            var host = new FakeHost();
            var stored = new Dictionary<string, string> { [Prop(BattleKeys.WavePhaseSeconds)] = "100" };
            var objective = WithSettings(rig, host, stored);

            objective.Tick(Start + 99);
            Assert.AreEqual(0, host.IssueCalls, "the overridden 100 s wave phase has not ended at +99");

            objective.Tick(Start + 100);
            Assert.AreEqual(1, host.IssueCalls, "the warlords arrive at the overridden +100, not the goal's +480");

            rig.TickTo(100);
            Assert.AreEqual(0, rig.Host.IssueCalls, "control: the same tick on the objective with no settings seam sends nothing (goal value 480)");
        }

        [TestMethod]
        public void Settings_DuelSeconds_ReachesTheDuelWindow()
        {
            var rig = new Rig();
            var host = new FakeHost();
            var objective = WithSettings(rig, host, new Dictionary<string, string> { [Prop(BattleKeys.DuelSeconds)] = "20" });

            objective.Tick(Start + 480);

            Assert.AreEqual(TimeSpan.FromSeconds(20), host.DuelFor, "the duel window is the overridden 20 s (goal value 30)");
        }

        [TestMethod]
        public void Settings_BossPhaseSeconds_SetsWhenTheRunFails()
        {
            var rig = new Rig();
            var host = new FakeHost();
            var objective = WithSettings(rig, host, new Dictionary<string, string> { [Prop(BattleKeys.WavePhaseSeconds)] = "100", [Prop(BattleKeys.DuelSeconds)] = "10", [Prop(BattleKeys.BossPhaseSeconds)] = "60" });

            objective.Tick(Start + 100);
            objective.Tick(Start + 110);
            Assert.AreEqual(BattlePhase.Boss, objective.Phase);

            objective.Tick(Start + 169);
            Assert.IsNull(objective.FailureOutcome, "60 s after the duel has not run out at +59");

            objective.Tick(Start + 170);
            Assert.AreEqual(WorldEventOutcome.FailedTimeout, objective.FailureOutcome, "the overridden 60 s boss phase ends the run (goal value 600)");
        }

        [TestMethod]
        public void Settings_TheClockIsLatchedAtConstruction_ButTheWaveCapsAreReadEveryTick()
        {
            var rig = new Rig();
            var host = new FakeHost();
            var stored = new Dictionary<string, string>
            {
                [Prop(BattleKeys.WavePhaseSeconds)] = "100",
                [Prop(BattleKeys.ArmyMaxAliveBase)] = "5",
                [Prop(BattleKeys.ArmyMaxAliveCap)] = "5"
            };
            var objective = WithSettings(rig, host, stored);

            objective.Tick(Start + 3);
            Assert.AreEqual(5, host.Waves.First().maxAlive, "the overridden per-side cap reaches the wave step");

            stored[Prop(BattleKeys.ArmyMaxAliveBase)] = "9";
            stored[Prop(BattleKeys.ArmyMaxAliveCap)] = "9";
            stored[Prop(BattleKeys.WavePhaseSeconds)] = "20";
            host.Live[BattleSide.A] = 0;
            host.Live[BattleSide.B] = 0;

            objective.Tick(Start + 50);
            Assert.AreEqual(9, host.Waves.Last().maxAlive, "a cap changed mid-run is seen at the next wave");

            Assert.AreEqual(0, host.IssueCalls, "a clock change mid-run does not move the latched wave phase (+100)");
            objective.Tick(Start + 100);
            Assert.AreEqual(1, host.IssueCalls);
        }

        [TestMethod]
        public void Settings_AWaveIntervalSetting_IsReadLive()
        {
            var rig = new Rig();
            var host = new FakeHost();
            var stored = new Dictionary<string, string> { [Prop(BattleKeys.ArmyWaveIntervalSeconds)] = "10" };
            var objective = WithSettings(rig, host, stored);

            Assert.AreEqual(10.0, objective.CurrentWaveInterval(), 1e-9, "the overridden interval (goal value 45)");

            stored[Prop(BattleKeys.ArmyWaveIntervalSeconds)] = "20";
            objective.Tick(Start + 1);
            Assert.AreEqual(20.0, objective.CurrentWaveInterval(), 1e-9, "a change is seen at the next tick");
        }

        [TestMethod]
        public void AGoalWithNoBattleBlock_IsRefused()
        {
            Assert.ThrowsExactly<ArgumentException>(() => new BattleObjective(new GoalDef { Id = "x", TypeKind = GoalType.Battle }, new FakeHost(), () => 0, null));
        }
    }
}
