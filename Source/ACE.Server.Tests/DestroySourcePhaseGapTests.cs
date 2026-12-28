using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Server.WorldEvents;
using ACE.Server.WorldEvents.Defs;
using ACE.Server.WorldEvents.Objectives;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// The minimum gap between Destroy the Source phases (world_events_destroy_source_min_phase_seconds), driven through the machine's
    /// port with no engine object. Every expected time is written out, not computed from the settings under test. The machine reads its
    /// settings from the object handed to it (no PropertyManager), so these tests share no static state.
    /// </summary>
    [TestClass]
    public class DestroySourcePhaseGapTests
    {
        private const uint Src = 500;

        private sealed class FakePort : IDestroySourcePhasePort
        {
            public readonly Dictionary<uint, (uint Cur, uint Max)> Health = new Dictionary<uint, (uint, uint)>();
            public readonly List<string> Lines = new List<string>();

            public void SetGuard(uint guid, bool immune, uint floorHp) { }

            public bool TryGetHealth(uint guid, out uint current, out uint max)
            {
                if (Health.TryGetValue(guid, out var h))
                {
                    current = h.Cur;
                    max = h.Max;
                    return true;
                }

                current = 0;
                max = 0;
                return false;
            }

            public void Announce(string line) => Lines.Add(line);
        }

        /// <summary>waveCount 4 gives quota 3 (ceil(4 x 0.75)); bank 5 lets three earned phases wait at once.</summary>
        private static DestroySourcePhases Build(FakePort port, double gap, int phases = 10, double soft = 90, double hard = 180, int bank = 5)
        {
            var m = new DestroySourcePhases(new DestroySourcePhaseSettings
            {
                Enabled = true, PhaseCount = phases, QuotaFraction = 0.75, SoftTimeoutSeconds = soft, HardTimeoutSeconds = hard,
                BankMax = bank, MinPhaseSeconds = gap
            }, port, () => 4);

            port.Health[Src] = (10000, 10000);
            m.RegisterSource(Src, guardApplied: true);

            return m;
        }

        private static void Kill(DestroySourcePhases m, int count)
        {
            for (var i = 0; i < count; i++)
                m.OnDeath((uint)(1000 + i), wasEventCreature: true, isSource: false, isBoss: false);
        }

        // ---- the gap ------------------------------------------------------------------------------------

        [TestMethod]
        public void Gap_ThreeEarnedPhasesInFiveSeconds_OpenOneAtATime_ThirtySecondsApart()
        {
            var port = new FakePort();
            var m = Build(port, gap: 30);

            m.Tick(0);
            Kill(m, 9);
            Assert.AreEqual(3, m.PendingPhases, "9 kills at quota 3 earn three phases");

            m.Tick(5);
            Assert.AreEqual(0, m.Phase, "phase 1 is measured from the first tick (t=0), so nothing opens at t=5");

            m.Tick(29.9);
            Assert.AreEqual(0, m.Phase);

            m.Tick(30);
            Assert.AreEqual(1, m.Phase, "the first opens exactly 30 s after the first tick");
            Assert.AreEqual(2, m.PendingPhases, "the other two earned phases are kept, not discarded");

            m.Tick(35);
            Assert.AreEqual(1, m.Phase, "five seconds later the second is still held");

            m.Tick(59.9);
            Assert.AreEqual(1, m.Phase);

            m.Tick(60);
            Assert.AreEqual(2, m.Phase, "the next opens 30 s after the previous");

            m.Tick(89.9);
            Assert.AreEqual(2, m.Phase);

            m.Tick(90);
            Assert.AreEqual(3, m.Phase);
            Assert.AreEqual(0, m.PendingPhases);
        }

        [TestMethod]
        public void Gap_FirstPhaseIsMeasuredFromTheFirstTick_NotFromTimeZero()
        {
            var port = new FakePort();
            var m = Build(port, gap: 30);

            m.Tick(1000);
            Kill(m, 3);

            m.Tick(1029);
            Assert.AreEqual(0, m.Phase);

            m.Tick(1030);
            Assert.AreEqual(1, m.Phase);
        }

        [TestMethod]
        public void Gap_Zero_IsTheOldBehaviour_AllEarnedPhasesOpenOnTheSameTick()
        {
            var port = new FakePort();
            var m = Build(port, gap: 0);

            m.Tick(0);
            Kill(m, 9);
            m.Tick(0);

            Assert.AreEqual(3, m.Phase, "no gap: every earned phase opens on the next tick, as before the setting existed");
            Assert.AreEqual(0, m.PendingPhases);
        }

        [TestMethod]
        public void Gap_SoftAndHardTimeoutsCannotBypassIt()
        {
            var port = new FakePort();
            var m = Build(port, gap: 60, soft: 10, hard: 20);

            m.Tick(0);
            Kill(m, 1);

            m.Tick(10);
            Assert.AreEqual(1, m.PendingPhases, "the soft timeout (10 s, one kill made) earns a phase");
            Assert.AreEqual(0, m.Phase, "but the 60 s gap since the first tick still holds it");

            m.Tick(59.9);
            Assert.AreEqual(0, m.Phase);

            m.Tick(60);
            Assert.AreEqual(1, m.Phase);

            // The hard timeout (20 s with no phase earned, no kills at all) earns the next one at t=80; it opens at 60 + 60.
            m.Tick(80);
            Assert.AreEqual(1, m.PendingPhases, "the hard timeout earns a phase");
            Assert.AreEqual(1, m.Phase, "only 20 s since phase 1 opened");

            m.Tick(119.9);
            Assert.AreEqual(1, m.Phase);

            m.Tick(120);
            Assert.AreEqual(2, m.Phase);
        }

        [TestMethod]
        public void Gap_BossCredit_IsGatedToo()
        {
            var port = new FakePort();
            var m = Build(port, gap: 30);

            m.Tick(0);
            m.OnDeath(900, wasEventCreature: true, isSource: false, isBoss: true);

            m.Tick(10);
            Assert.AreEqual(0, m.Phase, "a boss earns a phase but not a skip of the gap");
            Assert.AreEqual(1, m.PendingPhases);

            m.Tick(30);
            Assert.AreEqual(1, m.Phase);
        }

        [TestMethod]
        public void Gap_TheFinalPhaseIsGatedLikeTheRest()
        {
            var port = new FakePort();
            var m = Build(port, gap: 30, phases: 2);

            m.Tick(0);
            Kill(m, 6);

            m.Tick(30);
            Assert.AreEqual(1, m.Phase);
            Assert.IsFalse(m.IsFinalPhase);

            m.Tick(59.9);
            Assert.AreEqual(1, m.Phase);
            Assert.IsFalse(m.IsFinalPhase, "the ward must not break before the gap has passed");

            m.Tick(60);
            Assert.AreEqual(2, m.Phase);
            Assert.IsTrue(m.IsFinalPhase);
            Assert.AreEqual(DestroySourcePhaseRules.FinalPhaseText, port.Lines.Last());
        }

        [TestMethod]
        public void Gap_KillsMadeWhileTheGapAloneHoldsACredit_CarryOver_CappedAtOneQuota()
        {
            // The shipped defaults: bank_max 1, gap 30, waveCount 4 -> quota 3.
            var port = new FakePort();
            var m = Build(port, gap: 30, bank: 1);

            m.Tick(0);
            Kill(m, 6);

            Assert.AreEqual(1, m.PendingPhases, "the first three kills earn the one banked phase");
            Assert.AreEqual(3, m.KillsInPhase, "the next three are not wasted while the gap holds the credit; capped at one quota");

            m.Tick(30);
            Assert.AreEqual(1, m.Phase, "phase 1 opens 30 s after the first tick");
            Assert.AreEqual(3, m.KillsInPhase, "the carried quota is still there");

            m.Tick(31);
            Assert.AreEqual(1, m.PendingPhases, "and it has become the next credit, with no fresh kills needed");

            m.Tick(59.9);
            Assert.AreEqual(1, m.Phase);

            m.Tick(60);
            Assert.AreEqual(2, m.Phase, "phase 2 opens exactly 30 s after phase 1");
        }

        [TestMethod]
        public void Gap_CarriedKillsAreNeverBankedPastOneQuota_SoThereIsNoBurstAfterTheGap()
        {
            var port = new FakePort();
            var m = Build(port, gap: 30, bank: 1);

            m.Tick(0);
            Kill(m, 30);

            Assert.AreEqual(1, m.PendingPhases);
            Assert.AreEqual(3, m.KillsInPhase, "30 kills hold one credit plus one quota, not nine credits");

            m.Tick(30);
            Assert.AreEqual(1, m.Phase);

            m.Tick(31);
            Kill(m, 30);
            Assert.AreEqual(1, m.PendingPhases, "bank_max still caps the credits");
            Assert.AreEqual(3, m.KillsInPhase);

            m.Tick(59.9);
            Assert.AreEqual(1, m.Phase, "a strong group still gets one phase per gap, never two at once");

            m.Tick(60);
            Assert.AreEqual(2, m.Phase);
            Assert.AreEqual(0, m.PendingPhases);
        }

        [TestMethod]
        public void Gap_KillsDroppedAsBeforeWhenTheBankHoldsTheCredit_NotTheGap()
        {
            // gap 10, bank 1: phases open at 10 and 20 with no source drained, so at t=20 the BANK also holds the next credit.
            var port = new FakePort();
            var m = Build(port, gap: 10, bank: 1);

            m.Tick(0);
            Kill(m, 3);
            m.Tick(10);
            Assert.AreEqual(1, m.Phase);

            Kill(m, 3);
            m.Tick(20);
            Assert.AreEqual(2, m.Phase);

            Kill(m, 3);
            Assert.AreEqual(1, m.PendingPhases, "a credit is waiting; the gap has not passed and the bank is shut as well");

            Kill(m, 5);
            Assert.AreEqual(0, m.KillsInPhase, "master behaviour: kills past the bank cap earn nothing when the bank, not the gap, holds the credit");
        }

        // ---- text ---------------------------------------------------------------------------------------

        [TestMethod]
        public void Gap_AHeldPhase_SaysTheWardIsWeakeningOnce_AndNeverAskForMoreKills()
        {
            var port = new FakePort();
            var m = Build(port, gap: 30);

            m.Tick(0);
            Kill(m, 3);

            m.Tick(5);
            m.Tick(10);
            m.Tick(20);

            Assert.AreEqual(1, port.Lines.Count(l => l == DestroySourcePhaseRules.WeakeningText), "one line for the held phase, not one per tick");
            Assert.IsFalse(port.Lines.Any(l => l.Contains("Slay")), "a quota line would be false: the quota is already met");

            m.Tick(30);
            Assert.AreEqual(1, m.Phase);
            Assert.IsTrue(port.Lines.Last().StartsWith("The ward falters (1 of 10)"), port.Lines.Last());
        }

        [TestMethod]
        public void Gap_NothingEarned_SaysNothingAboutAHeldPhase()
        {
            var port = new FakePort();
            var m = Build(port, gap: 30);

            m.Tick(0);
            Kill(m, 1);
            m.Tick(10);
            m.Tick(29);

            Assert.AreEqual(0, port.Lines.Count, "no phase is earned, so there is nothing held to talk about");
        }

        // ---- waves --------------------------------------------------------------------------------------

        [TestMethod]
        public void Contract_GapHeldPhase_LeavesTheObjectiveWithNoOpinion_SoTheWaveDecisionIsUnaffected()
        {
            // A contract pin, not a TickWaves run: WorldEvent.TickWaves needs a live AnchorLandblock and Spawner, which no unit test can
            // build here. What this pins is the whole interface between the phase machine and the wave path: while a phase is held by the
            // gap, DestroySourceObjective.RemainingKills stays null (the only objective value TickWaves reads for suppression) and the
            // pure ShouldSpawnNextWave then says yes on a cleared field and on the interval. If the machine ever started publishing a
            // remaining-kills number, the first assert fails.
            var port = new FakePort();
            var m = Build(port, gap: 30);
            var sources = new List<uint> { Src };
            var objective = new DestroySourceObjective(new GoalDef
            {
                Id = "destroy_source",
                Type = "DestroySource",
                TypeKind = GoalType.DestroySource,
                MvpRule = "killingBlowAndTopDamage",
                RuleKind = MvpRule.KillingBlowAndTopDamage,
                ProgressTemplate = "{remaining} of {total} rifts remain."
            }, () => sources);
            objective.AttachPhases(m, () => 0);

            m.Tick(0);
            Kill(m, 3);
            m.Tick(5);

            Assert.AreEqual(1, m.PendingPhases, "an earned phase is held by the gap");
            Assert.IsNull(objective.RemainingKills, "the held phase leaves the objective with no opinion, which never suppresses a wave");

            // A cleared field (liveCount 0) with the gap held: the next wave goes once the minimum wave gap has passed.
            Assert.IsTrue(WorldEvent.ShouldSpawnNextWave(active: true, objectiveComplete: objective.IsComplete, waveIndexSpawned: 0,
                liveCount: 0, now: 100, lastWaveAt: 90, interval: 30, minGap: 5, remainingKills: objective.RemainingKills));

            // A field with live adds still gets its wave on the interval.
            Assert.IsTrue(WorldEvent.ShouldSpawnNextWave(active: true, objectiveComplete: objective.IsComplete, waveIndexSpawned: 0,
                liveCount: 40, now: 120, lastWaveAt: 90, interval: 30, minGap: 5, remainingKills: objective.RemainingKills));
        }

        // ---- settings -----------------------------------------------------------------------------------

        [TestMethod]
        public void Settings_MinPhaseSeconds_DefaultsToThirty_AndIsClampedToZeroToSixHundred()
        {
            Assert.AreEqual(30.0, DestroySourcePhaseSettings.Defaults.MinPhaseSeconds);

            Assert.AreEqual(0.0, DestroySourcePhaseSettings.Sanitize(new DestroySourcePhaseSettings { MinPhaseSeconds = -5 }).MinPhaseSeconds);
            Assert.AreEqual(600.0, DestroySourcePhaseSettings.Sanitize(new DestroySourcePhaseSettings { MinPhaseSeconds = 9999 }).MinPhaseSeconds);
            Assert.AreEqual(45.0, DestroySourcePhaseSettings.Sanitize(new DestroySourcePhaseSettings { MinPhaseSeconds = 45 }).MinPhaseSeconds);
            Assert.AreEqual(30.0, DestroySourcePhaseSettings.Sanitize(new DestroySourcePhaseSettings { MinPhaseSeconds = double.NaN }).MinPhaseSeconds,
                "a non-finite number reads as the default");
        }

        [TestMethod]
        public void Registry_HasTheMinPhaseSecondsRow_WithTheShippedDefaultAndRange()
        {
            var row = WorldEventSettingsRegistry.Default.Rows
                .Single(r => r.PropertyName == "world_events_destroy_source_min_phase_seconds");

            Assert.AreEqual(WorldEventSettingsRegistry.DestroySourceScope, row.Scope);
            Assert.AreEqual(WorldEventSettingsRegistry.GroupPhases, row.Group);
            Assert.AreEqual(SettingKind.Double, row.Kind);
            Assert.AreEqual("30", row.CodeDefault);
            Assert.AreEqual(0.0, row.Min);
            Assert.AreEqual(600.0, row.Max);
        }
    }
}
