using System.Collections.Generic;

using ACE.Server.DriftTiers;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>The wave director's outcome table (DriftDefenseDirector), driven tick by tick with hand-built observations.</summary>
    [TestClass]
    public class DriftDefenseDirectorTests
    {
        // 3 waves, interval 75, onCleared, timeout 1500, minWave 40, linger 300
        private static DriftDefenseDirector New(bool onCleared = true, int waves = 3) => new DriftDefenseDirector(waves, 75, onCleared, 1500, 40, 300);

        private static DriftDefenseObservation At(double t, int pending = 0, int trash = 5, bool knight = true, bool removed = false,
            bool finaleResolved = false, int bossesPlaced = 0, int bossesStanding = 0)
            => new DriftDefenseObservation(t, knight, removed, pending, trash, finaleResolved, bossesPlaced, bossesStanding);

        [TestMethod]
        public void FirstTick_SpawnsWaveOne()
        {
            var d = New();
            var s = d.Step(At(0));

            Assert.AreEqual(DriftDefenseStepKind.SpawnWave, s.Kind);
            Assert.AreEqual(0, s.Wave);
            Assert.AreEqual(DriftDefensePhase.Waves, d.Phase);
        }

        [TestMethod]
        public void NoWaves_GoesStraightToTheFinale()
        {
            var d = New(waves: 0);
            Assert.AreEqual(DriftDefenseStepKind.SpawnFinale, d.Step(At(0)).Kind);
        }

        /// <summary>The golden sequence on the interval alone (nothing ever cleared): waves at 0, 75, 150, the finale at 225.</summary>
        [TestMethod]
        public void Interval_AdvancesEvery75Seconds_ThenTheFinale()
        {
            var d = New();
            var log = new List<string>();

            for (var t = 0; t <= 300; t++)
            {
                var s = d.Step(At(t, trash: 3));

                if (s.Kind != DriftDefenseStepKind.None)
                    log.Add($"{t}:{s.Kind}:{s.Wave}");
            }

            CollectionAssert.AreEqual(new[] { "0:SpawnWave:0", "75:SpawnWave:1", "150:SpawnWave:2", "225:SpawnFinale:-1" }, log);
        }

        /// <summary>I4: a wave cleared at 10 s still lasts until 40 s; one cleared at 50 s advances at 50 s.</summary>
        [TestMethod]
        public void Cleared_AdvancesNoEarlierThanMinWaveSeconds()
        {
            var d = New();
            d.Step(At(0));

            for (var t = 1; t < 40; t++)
                Assert.AreEqual(DriftDefenseStepKind.None, d.Step(At(t, trash: 0)).Kind, $"t={t}: cleared but under 40 s");

            var s = d.Step(At(40, trash: 0));
            Assert.AreEqual(DriftDefenseStepKind.SpawnWave, s.Kind);
            Assert.AreEqual(1, s.Wave);

            // wave 2 began at 40; cleared at 95 (55 s in) advances immediately
            Assert.AreEqual(DriftDefenseStepKind.None, d.Step(At(94, trash: 1)).Kind);
            Assert.AreEqual(DriftDefenseStepKind.SpawnWave, d.Step(At(95, trash: 0)).Kind);
        }

        [TestMethod]
        public void PendingSpawns_AreNeverCleared()
        {
            var d = New();
            d.Step(At(0));

            Assert.AreEqual(DriftDefenseStepKind.None, d.Step(At(50, pending: 2, trash: 0)).Kind, "spawns still queued");
            Assert.AreEqual(DriftDefenseStepKind.SpawnWave, d.Step(At(51, pending: 0, trash: 0)).Kind);
        }

        [TestMethod]
        public void OnClearedOff_WaitsForTheInterval()
        {
            var d = New(onCleared: false);
            d.Step(At(0));

            Assert.AreEqual(DriftDefenseStepKind.None, d.Step(At(74, trash: 0)).Kind);
            Assert.AreEqual(DriftDefenseStepKind.SpawnWave, d.Step(At(75, trash: 0)).Kind);
        }

        private static DriftDefenseDirector AtFinale(out double t)
        {
            var d = New(waves: 1);
            d.Step(At(0));
            Assert.AreEqual(DriftDefenseStepKind.SpawnFinale, d.Step(At(75)).Kind);
            t = 75;
            return d;
        }

        [TestMethod]
        public void Finale_NotResolved_NeverWins()
        {
            var d = AtFinale(out _);
            Assert.AreEqual(DriftDefenseStepKind.None, d.Step(At(80, finaleResolved: false, bossesPlaced: 0, bossesStanding: 0)).Kind);
            Assert.AreEqual(DriftDefenseStepKind.None, d.Step(At(81, finaleResolved: true, bossesPlaced: 3, bossesStanding: 1)).Kind);
        }

        [TestMethod]
        public void Finale_AllBossesDown_Wins_ThenLingers_ThenEndsSuccess()
        {
            var d = AtFinale(out _);

            var win = d.Step(At(100, trash: 4, finaleResolved: true, bossesPlaced: 3, bossesStanding: 0));
            Assert.AreEqual(DriftDefenseStepKind.Win, win.Kind, "escorts and leftover trash do not matter");
            Assert.AreEqual(DriftDefensePhase.Lingering, d.Phase);

            // B2: nothing ends during the claim window - not the timeout, not the knight's state
            Assert.AreEqual(DriftDefenseStepKind.None, d.Step(At(399, finaleResolved: true, bossesPlaced: 3)).Kind);
            Assert.AreEqual(DriftDefenseStepKind.EndSuccess, d.Step(At(400, finaleResolved: true, bossesPlaced: 3)).Kind, "300 s after the win");
            Assert.AreEqual(DriftDefensePhase.Over, d.Phase);
            Assert.AreEqual(DriftDefenseStepKind.None, d.Step(At(401)).Kind);
        }

        [TestMethod]
        public void Lingering_KnightGone_EndsSuccessEarly()
        {
            var d = AtFinale(out _);
            d.Step(At(100, finaleResolved: true, bossesPlaced: 3, bossesStanding: 0));

            Assert.AreEqual(DriftDefenseStepKind.EndSuccess, d.Step(At(150, knight: false, removed: true)).Kind);
        }

        [TestMethod]
        public void Lingering_IgnoresTheTimeout()
        {
            var d = new DriftDefenseDirector(1, 75, true, 200, 40, 300);
            d.Step(At(0));
            d.Step(At(75));
            Assert.AreEqual(DriftDefenseStepKind.Win, d.Step(At(190, finaleResolved: true, bossesPlaced: 1, bossesStanding: 0)).Kind);
            Assert.AreEqual(DriftDefenseStepKind.None, d.Step(At(250, finaleResolved: true, bossesPlaced: 1)).Kind, "past the timeout, still lingering");
        }

        [TestMethod]
        public void Finale_PlacingNoBoss_Aborts()
        {
            var d = AtFinale(out _);
            Assert.AreEqual(DriftDefenseStepKind.Abort, d.Step(At(80, finaleResolved: true, bossesPlaced: 0, bossesStanding: 0)).Kind);
        }

        /// <summary>Review item 6: a finale that places 2 of its 3 planned bosses aborts (refund), it is never won short-handed.</summary>
        [TestMethod]
        public void Finale_TwoOfThreeBossesPlaced_Aborts_NotWins()
        {
            var d = new DriftDefenseDirector(1, 75, true, 1500, 40, 300, plannedFinaleBosses: 3);
            d.Step(At(0));
            Assert.AreEqual(DriftDefenseStepKind.SpawnFinale, d.Step(At(75)).Kind);

            var s = d.Step(At(80, finaleResolved: true, bossesPlaced: 2, bossesStanding: 0));
            Assert.AreEqual(DriftDefenseStepKind.Abort, s.Kind);
            Assert.AreEqual("the finale placed only 2 of 3 boss(es)", s.Why);
            Assert.AreEqual(DriftDefensePhase.Over, d.Phase);
        }

        [TestMethod]
        public void Finale_AllPlannedBossesPlaced_CanWin()
        {
            var d = new DriftDefenseDirector(1, 75, true, 1500, 40, 300, plannedFinaleBosses: 3);
            d.Step(At(0));
            d.Step(At(75));
            Assert.AreEqual(DriftDefenseStepKind.None, d.Step(At(80, finaleResolved: true, bossesPlaced: 3, bossesStanding: 1)).Kind);
            Assert.AreEqual(DriftDefenseStepKind.Win, d.Step(At(90, finaleResolved: true, bossesPlaced: 3, bossesStanding: 0)).Kind);
        }

        [TestMethod]
        public void For_PlannedBosses_DefaultsToThePortalCount()
        {
            var def = new DriftDefenseDef { Portals = DriftDefenseSchema.DefaultPortals(), Waves = new List<DriftDefenseWaveDef>(), WaveAdvance = new DriftDefenseWaveAdvanceDef(), TimeoutSeconds = 100 };
            Assert.AreEqual(3, DriftDefenseDirector.For(def).PlannedFinaleBosses);
            Assert.AreEqual(2, DriftDefenseDirector.For(def, 2).PlannedFinaleBosses);
        }

        [TestMethod]
        public void KnightDown_Loses_EvenWhenTheBossesAreDown()
        {
            var d = AtFinale(out _);
            Assert.AreEqual(DriftDefenseStepKind.LoseKnight, d.Step(At(100, knight: false, finaleResolved: true, bossesPlaced: 3, bossesStanding: 0)).Kind);
            Assert.AreEqual(DriftDefensePhase.Over, d.Phase);
        }

        [TestMethod]
        public void KnightRemovedWithoutDying_Aborts()
        {
            var d = New();
            d.Step(At(0));
            Assert.AreEqual(DriftDefenseStepKind.Abort, d.Step(At(10, knight: false, removed: true)).Kind);
        }

        [TestMethod]
        public void Timeout_Loses()
        {
            var d = New(waves: 30);
            d.Step(At(0));

            DriftDefenseStep last = default;

            for (var t = 1; t <= 1500 && last.Kind != DriftDefenseStepKind.LoseTimeout; t++)
                last = d.Step(At(t, trash: 2));

            Assert.AreEqual(DriftDefenseStepKind.LoseTimeout, last.Kind);
        }

        [TestMethod]
        public void Over_StepsNothing()
        {
            var d = New();
            d.Step(At(0));
            d.Step(At(1, knight: false));
            Assert.AreEqual(DriftDefenseStepKind.None, d.Step(At(2)).Kind);
            Assert.AreEqual(DriftDefenseStepKind.None, d.Step(At(2000)).Kind);
        }

        [TestMethod]
        public void For_ReadsTheDef()
        {
            var def = new DriftDefenseDef
            {
                Waves = new List<DriftDefenseWaveDef> { new DriftDefenseWaveDef(), new DriftDefenseWaveDef() },
                WaveAdvance = new DriftDefenseWaveAdvanceDef { IntervalSeconds = 20, OnCleared = false, MinWaveSeconds = 5 },
                TimeoutSeconds = 100,
                KnightLingerSeconds = 7,
            };

            var d = DriftDefenseDirector.For(def);
            Assert.AreEqual(DriftDefenseStepKind.SpawnWave, d.Step(At(0)).Kind);
            Assert.AreEqual(DriftDefenseStepKind.None, d.Step(At(19, trash: 0)).Kind, "onCleared off");
            Assert.AreEqual(DriftDefenseStepKind.SpawnWave, d.Step(At(20)).Kind, "interval 20");
            Assert.AreEqual(DriftDefenseStepKind.SpawnFinale, d.Step(At(40)).Kind);
            Assert.AreEqual(DriftDefenseStepKind.Win, d.Step(At(41, finaleResolved: true, bossesPlaced: 1, bossesStanding: 0)).Kind);
            Assert.AreEqual(DriftDefenseStepKind.None, d.Step(At(47)).Kind);
            Assert.AreEqual(DriftDefenseStepKind.EndSuccess, d.Step(At(48)).Kind, "linger 7");
        }
    }
}
