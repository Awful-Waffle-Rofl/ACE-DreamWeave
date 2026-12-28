using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Server.Knots;
using ACE.Server.Pinnacles;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.Pinnacles
{
    /// <summary>
    /// The Pinnacle half of the World Event shelter (PinnacleShelterSample, PinnacleFightRules.HoldExpired / EffectiveHeldAt, PinnacleFight.ShelteredHold,
    /// PinnacleFightManager.ResumeKind): the hold counts from the shelter's close, the copy is kept while it stands, and a return to a held fight is
    /// free. The fight reads the shelter through IPinnacleWorld.SampleShelter, which FakePinnacleWorld.Shelter drives, so no PropertyManager key is
    /// read and nothing is seeded.
    /// </summary>
    [TestClass]
    public class PinnacleShelterTests
    {
        private const uint HeadWcid = 900;
        private const uint SealWcid = 800;

        private static PinnacleShelterSample Open => new PinnacleShelterSample(true, true, null);

        private static PinnacleShelterSample ClosedSecondsAgo(double seconds) => new PinnacleShelterSample(true, false, seconds);

        private static PinnacleShelterSample NotCovered => new PinnacleShelterSample(false, true, null);

        // ================= the pure rules =================

        [TestMethod]
        public void EffectiveHeldAt_IsTheLaterOfTheHoldAndTheClose_OnTheFightClock()
        {
            // unsheltered, or never covered: the hold's own start
            Assert.AreEqual(100d, PinnacleFightRules.EffectiveHeldAt(100, 500, PinnacleShelterSample.None, out var shifted));
            Assert.IsFalse(shifted);
            Assert.AreEqual(100d, PinnacleFightRules.EffectiveHeldAt(100, 500, NotCovered, out shifted), "a shelter that does not cover the owner changes nothing");
            Assert.IsFalse(shifted);

            // open: the hold does not run
            Assert.AreEqual(double.PositiveInfinity, PinnacleFightRules.EffectiveHeldAt(100, 500, Open, out shifted));
            Assert.IsTrue(shifted);

            // closed after the hold began: the close, converted once as now minus the seconds since it closed
            Assert.AreEqual(450d, PinnacleFightRules.EffectiveHeldAt(100, 500, ClosedSecondsAgo(50), out shifted));
            Assert.IsTrue(shifted);

            // closed BEFORE the hold began: the hold's own start
            Assert.AreEqual(100d, PinnacleFightRules.EffectiveHeldAt(100, 500, ClosedSecondsAgo(1000), out shifted));
            Assert.IsFalse(shifted);
        }

        [TestMethod]
        public void HoldExpired_CountsFromTheClose_NotFromTheHold()
        {
            // held at 100, hold 600. Unsheltered it is over at 700.
            Assert.IsTrue(PinnacleFightRules.HoldExpired(100, 700, 600));
            Assert.IsTrue(PinnacleFightRules.HoldExpired(100, 700, 600, PinnacleShelterSample.None), "no shelter: the three-argument rule");

            Assert.IsFalse(PinnacleFightRules.HoldExpired(100, 1e9, 600, Open), "open: never");

            // closed at monotonic 5000: expires at 5600, whatever the original hold said
            Assert.IsFalse(PinnacleFightRules.HoldExpired(100, 5000, 600, ClosedSecondsAgo(0)));
            Assert.IsFalse(PinnacleFightRules.HoldExpired(100, 5599.9, 600, ClosedSecondsAgo(599.9)));
            Assert.IsTrue(PinnacleFightRules.HoldExpired(100, 5600, 600, ClosedSecondsAgo(600)));

            // a hold begun after the close is unaffected by it
            Assert.IsTrue(PinnacleFightRules.HoldExpired(6000, 6600, 600, ClosedSecondsAgo(1600)));
        }

        [TestMethod]
        public void UnloadOverride_AddsTheTimeTheOwnerHasBeenAway_WhenTheShelterShiftedTheHold()
        {
            Assert.AreEqual(TimeSpan.FromSeconds(660), PinnacleFightRules.UnloadOverride(PinnacleFightState.Held, false, 600, 0));
            Assert.AreEqual(TimeSpan.FromSeconds(960), PinnacleFightRules.UnloadOverride(PinnacleFightState.Held, false, 600, 300));
            Assert.AreEqual(TimeSpan.FromSeconds(160 + 40), PinnacleFightRules.UnloadOverride(PinnacleFightState.Won, true, 100, 40));
            Assert.AreEqual(TimeSpan.FromSeconds(660), PinnacleFightRules.UnloadOverride(PinnacleFightState.Held, false, 600, -5), "never negative");
            Assert.IsNull(PinnacleFightRules.UnloadOverride(PinnacleFightState.Running, false, 600, 300), "Running holds nothing");
            Assert.AreEqual(PinnacleFightRules.UnloadOverride(PinnacleFightState.Held, false, 600), PinnacleFightRules.UnloadOverride(PinnacleFightState.Held, false, 600, 0));
        }

        [TestMethod]
        public void ResumeKind_AShelteredHeldFight_IsFree_EverythingElseIsAsBefore()
        {
            Assert.AreEqual(KnotResume.SparedHold, PinnacleFightManager.ResumeKind(PinnacleFightState.Held, false, false, shelteredHold: true));
            Assert.AreEqual(KnotResume.Paid, PinnacleFightManager.ResumeKind(PinnacleFightState.Held, false, false, shelteredHold: false), "not sheltered: paid");
            Assert.AreEqual(KnotResume.Paid, PinnacleFightManager.ResumeKind(PinnacleFightState.Running, false, false, shelteredHold: true), "a fight nobody has left stays paid");
            Assert.AreEqual(KnotResume.Free, PinnacleFightManager.ResumeKind(PinnacleFightState.Won, false, true, shelteredHold: true));
            Assert.AreEqual(KnotResume.Owed, PinnacleFightManager.ResumeKind(PinnacleFightState.Won, true, false, shelteredHold: true));
            Assert.AreEqual(KnotResume.None, PinnacleFightManager.ResumeKind(PinnacleFightState.Lost, false, false, shelteredHold: true));

            foreach (PinnacleFightState s in Enum.GetValues(typeof(PinnacleFightState)))
            {
                foreach (var awaiting in new[] { false, true })
                {
                    foreach (var collecting in new[] { false, true })
                        Assert.AreEqual(PinnacleFightManager.ResumeKind(s, awaiting, collecting, shelteredHold: false), PinnacleFightManager.ResumeKind(s, awaiting, collecting), $"{s} {awaiting} {collecting}");
                }
            }
        }

        // ================= a fight against the fake world =================

        private sealed class Script : IPinnacleBossScript
        {
            public string Kind => "shelter-test";

            public PinnacleScriptData Data { get; } = new PinnacleScriptData
            {
                Landblock = 0x0069,
                SealWcid = SealWcid,
                SealPoints = new[] { new PinnaclePoint(0x00690113, 34f, -18f, -47f) },
                HeadWcid = HeadWcid,
                HeadPoint = new PinnaclePoint(0x00690113, 10.6544f, -20.161f, -47.1039f),
                HazardRegionPreset = "pinnacle",
                HeadTier = PinnacleTier.Boss,
            };

            public int PhaseCount => 3;

            public void OnStart(IPinnacleFightPort port) { }

            public void EnterPhase(int phase, IPinnacleFightPort port) { }

            public void OnEvent(PinnacleEvent e, IPinnacleFightPort port)
            {
                if (e.Kind == PinnacleEventKind.AddDied && e.Tag == PinnacleEvent.HeadTag)
                    port.Win();
            }

            public void RestartPhase(IPinnacleFightPort port) { }

            public string Describe() => "shelter test script";
        }

        private static PinnacleFight Begun(FakePinnacleWorld world)
        {
            var fight = new PinnacleFight(new Script(), world, new PinnacleFightConfig { HoldSeconds = 600, ResumeGraceSeconds = 5 },
                ownerGuid: 0x50000001, knotGuid: 0x80000002, instance: 7, knotLevel: 250, seed: 42);
            fight.Tick(0);
            Assert.IsTrue(fight.TryBegin(0));
            return fight;
        }

        /// <summary>Held by the owner DYING in the copy: the shelter stops the hold's clock, but never makes the return free.</summary>
        private static void HoldAt(PinnacleFight fight, FakePinnacleWorld world, double at)
        {
            fight.OwnerDied(at);
            world.OwnerPresent = false;
            Assert.AreEqual(PinnacleFightState.Held, fight.State);
        }

        /// <summary>Held by the owner WALKING OUT of the copy (to join the event): the only hold a shelter can make free.</summary>
        private static void LeaveAt(PinnacleFight fight, FakePinnacleWorld world, double at)
        {
            world.OwnerPresent = false;
            fight.Tick(at);
            Assert.AreEqual(PinnacleFightState.Held, fight.State);
        }

        [TestMethod]
        public void AHeldFight_IsShelteredWhileTheShelterIsOpen_AndNeverExpires()
        {
            var world = new FakePinnacleWorld { Shelter = Open };
            var fight = Begun(world);

            LeaveAt(fight, world, 100);
            Assert.IsTrue(fight.ShelteredHold, "held (the owner left) while a covering shelter is open");
            Assert.AreEqual(KnotResume.SparedHold, PinnacleFightManager.ResumeKind(fight.State, fight.AwaitingDelivery, fight.Collecting, fight.ShelteredHold));

            fight.Tick(100_000);
            Assert.AreEqual(PinnacleFightState.Held, fight.State, "far past the hold, the shelter is still open");
            Assert.IsFalse(fight.IsEnded);
        }

        [TestMethod]
        public void TheHold_IsMeasuredFromTheShelterClose()
        {
            var world = new FakePinnacleWorld { Shelter = Open };
            var fight = Begun(world);
            HoldAt(fight, world, 100);

            fight.Tick(5000);                                    // the shelter closes at monotonic 5000
            world.Shelter = ClosedSecondsAgo(0);
            fight.Tick(5000);
            Assert.IsFalse(fight.IsEnded, "closed just now: the whole hold is still ahead");

            world.Shelter = ClosedSecondsAgo(599);
            fight.Tick(5599);
            Assert.IsFalse(fight.IsEnded, "599 s after the close");

            world.Shelter = ClosedSecondsAgo(600);
            fight.Tick(5600);
            Assert.IsTrue(fight.IsEnded, "the hold ran out 600 s after the CLOSE, not after the hold began");
            Assert.AreEqual(PinnacleFightState.Lost, fight.State);
        }

        [TestMethod]
        public void WithoutAShelter_TheHoldExpiresWhereItAlwaysDid()
        {
            var world = new FakePinnacleWorld();
            var fight = Begun(world);
            HoldAt(fight, world, 100);

            Assert.IsFalse(fight.ShelteredHold);
            fight.Tick(699.9);
            Assert.IsFalse(fight.IsEnded);
            fight.Tick(700);
            Assert.IsTrue(fight.IsEnded, "positive control: 600 s after the hold began");
        }

        [TestMethod]
        public void AShelterThatDoesNotCoverTheOwner_ChangesNothing()
        {
            var world = new FakePinnacleWorld { Shelter = NotCovered };
            var fight = Begun(world);
            HoldAt(fight, world, 100);

            Assert.IsFalse(fight.ShelteredHold);
            fight.Tick(700);
            Assert.IsTrue(fight.IsEnded, "an Avatar event outside the owner's allegiance does not hold their trial");
        }

        [TestMethod]
        public void AFightAlreadyHeld_WhenTheShelterOpens_BecomesSheltered()
        {
            var world = new FakePinnacleWorld();
            var fight = Begun(world);
            LeaveAt(fight, world, 100);
            Assert.IsFalse(fight.ShelteredHold, "held before any shelter");

            world.Shelter = Open;
            fight.Tick(200);

            Assert.IsTrue(fight.ShelteredHold);
            fight.Tick(900);
            Assert.IsFalse(fight.IsEnded, "and its hold no longer runs");
        }

        [TestMethod]
        public void TheShelteredFlag_ClearsOnResume()
        {
            var world = new FakePinnacleWorld { Shelter = Open };
            var fight = Begun(world);
            LeaveAt(fight, world, 100);
            Assert.IsTrue(fight.ShelteredHold);

            fight.ArmResume();
            world.OwnerPresent = true;
            fight.Tick(500);
            fight.Tick(505);

            Assert.AreEqual(PinnacleFightState.Running, fight.State, "resumed");
            Assert.IsFalse(fight.ShelteredHold, "the flag is gone");
            Assert.AreEqual(KnotResume.Paid, PinnacleFightManager.ResumeKind(fight.State, fight.AwaitingDelivery, fight.Collecting, fight.ShelteredHold));

            // a later hold (the shelter is closed by then) is an ordinary one
            world.Shelter = ClosedSecondsAgo(10_000);
            HoldAt(fight, world, 20_000);
            Assert.IsFalse(fight.ShelteredHold, "a hold begun with no shelter open is not sheltered");
            Assert.AreEqual(KnotResume.Paid, PinnacleFightManager.ResumeKind(fight.State, fight.AwaitingDelivery, fight.Collecting, fight.ShelteredHold));
        }

        [TestMethod]
        public void ARunningFight_IsNotSheltered_UntilItIsHeld()
        {
            var world = new FakePinnacleWorld { Shelter = Open };
            var fight = Begun(world);

            fight.Tick(10);

            Assert.AreEqual(PinnacleFightState.Running, fight.State);
            Assert.IsFalse(fight.ShelteredHold);
            Assert.AreEqual(KnotResume.Paid, PinnacleFightManager.ResumeKind(fight.State, false, false, fight.ShelteredHold));
        }

        [TestMethod]
        public void TheCopy_IsKeptLoadedWhileTheShelterStands_AndTheWindowGrowsWithTheTimeAway()
        {
            var world = new FakePinnacleWorld();
            var fight = Begun(world);
            HoldAt(fight, world, 100);
            fight.Tick(100);
            Assert.AreEqual(TimeSpan.FromSeconds(660), fight.UnloadIntervalOverride, "no shelter: the hold plus the margin");

            world.Shelter = Open;
            fight.Tick(1100);
            Assert.AreEqual(TimeSpan.FromSeconds(660 + 1000), fight.UnloadIntervalOverride, "the owner has been away 1000 s: the window covers that plus the hold");

            fight.Tick(4100);
            Assert.AreEqual(TimeSpan.FromSeconds(660 + 4000), fight.UnloadIntervalOverride, "it keeps pace with the idle clock while the shelter is open");

            world.Shelter = ClosedSecondsAgo(100);
            fight.Tick(4200);
            Assert.AreEqual(TimeSpan.FromSeconds(660 + 4100), fight.UnloadIntervalOverride, "and after the close, until the hold counted from it runs out");

            world.Shelter = ClosedSecondsAgo(600);
            fight.Tick(4800);
            Assert.IsTrue(fight.IsEnded);
            Assert.IsNull(fight.UnloadIntervalOverride, "an ended fight holds nothing");
        }

        [TestMethod]
        public void TheCopyWindow_DoesNotGrow_ForAHoldTheShelterNeverTouched()
        {
            var world = new FakePinnacleWorld { Shelter = NotCovered };
            var fight = Begun(world);
            HoldAt(fight, world, 100);
            fight.Tick(500);

            Assert.AreEqual(TimeSpan.FromSeconds(660), fight.UnloadIntervalOverride);
        }

        [TestMethod]
        public void AnUndeliveredCache_ExpiresFromTheClose()
        {
            var world = new FakePinnacleWorld { DeliverDefault = false };
            var fight = Begun(world);

            world.Kill(fight.Head);
            fight.Tick(1);
            Assert.IsTrue(fight.AwaitingDelivery, "fixture: won, the cache is owed");

            world.Shelter = Open;
            fight.Tick(700);
            Assert.IsFalse(fight.IsEnded, "unsheltered it would have ended at 601: the shelter holds it");

            world.Shelter = ClosedSecondsAgo(599);
            fight.Tick(5599);
            Assert.IsFalse(fight.IsEnded);

            world.Shelter = ClosedSecondsAgo(600);
            fight.Tick(5600);
            Assert.IsTrue(fight.IsEnded);
            Assert.AreEqual(PinnacleFightState.Lost, fight.State, "reward never collected, as before, but 600 s after the close");
        }

        [TestMethod]
        public void ACollectingFight_ClosesFromTheClose()
        {
            var world = new FakePinnacleWorld();
            var fight = Begun(world);

            world.Kill(fight.Head);
            fight.Tick(1);
            Assert.IsTrue(fight.Collecting, "fixture: the cache was delivered at once");

            world.Shelter = Open;
            fight.Tick(700);
            Assert.IsFalse(fight.IsEnded, "unsheltered, collecting would have closed at 601");

            world.Shelter = ClosedSecondsAgo(100);
            fight.Tick(1100);
            Assert.IsFalse(fight.IsEnded, "100 s after the close");

            world.Shelter = ClosedSecondsAgo(600);
            fight.Tick(1600);
            Assert.IsTrue(fight.IsEnded);
            Assert.AreEqual(PinnacleFightState.Won, fight.State, "collecting closes at hold expiry, counted from the close");
        }

        // ================= the free return is once, and only for walking out =================

        [TestMethod]
        public void ADeathDuringAnOpenShelter_IsHeldButNotFree()
        {
            var world = new FakePinnacleWorld { Shelter = Open };
            var fight = Begun(world);

            HoldAt(fight, world, 100);   // the owner died in the copy

            Assert.IsFalse(fight.ShelteredHold, "a death is not leaving for the event");
            Assert.AreEqual(KnotResume.Paid, PinnacleFightManager.ResumeKind(fight.State, fight.AwaitingDelivery, fight.Collecting, fight.ShelteredHold));
            Assert.IsFalse(fight.ConsumeShelteredHold(), "there is no pass to take");

            fight.Tick(100_000);
            Assert.IsFalse(fight.IsEnded, "the shelter still stops its clock: the trial is not lost to the event");
            Assert.IsFalse(fight.ShelteredHold, "and ticking under the open shelter does not turn a death into a free return");
        }

        [TestMethod]
        public void ADeathHoldAlreadyStanding_WhenTheShelterOpens_StaysPaid()
        {
            var world = new FakePinnacleWorld();
            var fight = Begun(world);
            HoldAt(fight, world, 100);

            world.Shelter = Open;
            fight.Tick(200);

            Assert.IsFalse(fight.ShelteredHold);
        }

        [TestMethod]
        public void TheFreeReturn_IsOneShot_TheSecondReturnToTheSameHoldIsPaid()
        {
            var world = new FakePinnacleWorld { Shelter = Open };
            var fight = Begun(world);
            LeaveAt(fight, world, 100);
            Assert.IsTrue(fight.ShelteredHold);

            Assert.IsTrue(fight.ConsumeShelteredHold(), "the first return takes the pass");
            Assert.IsFalse(fight.ShelteredHold, "taken");
            Assert.AreEqual(KnotResume.Paid, PinnacleFightManager.ResumeKind(fight.State, fight.AwaitingDelivery, fight.Collecting, fight.ShelteredHold), "the next return is paid");
            Assert.IsFalse(fight.ConsumeShelteredHold(), "the second return finds nothing to take");

            // the owner leaves again before the resume grace passed: still the same Held, still under the open shelter
            fight.Tick(150);
            fight.Tick(300);
            Assert.AreEqual(PinnacleFightState.Held, fight.State);
            Assert.IsFalse(fight.ShelteredHold, "ticking under the open shelter does not hand the pass back");
            Assert.IsFalse(fight.ConsumeShelteredHold());
        }

        [TestMethod]
        public void TheFreeReturn_IsGoneOnceTheShelterWindowHasClosed()
        {
            var world = new FakePinnacleWorld { Shelter = Open };
            var fight = Begun(world);
            LeaveAt(fight, world, 100);
            Assert.IsTrue(fight.ShelteredHold);

            world.Shelter = ClosedSecondsAgo(1);
            fight.Tick(5001);

            Assert.IsFalse(fight.ShelteredHold, "the sampled window closed: the free pass does not outlive the shelter");
            Assert.IsFalse(fight.ConsumeShelteredHold());
            Assert.AreEqual(KnotResume.Paid, PinnacleFightManager.ResumeKind(fight.State, fight.AwaitingDelivery, fight.Collecting, fight.ShelteredHold));
        }

        [TestMethod]
        public void TheFreeReturn_AShelterThatDoesNotCoverTheOwnerNeverOffersIt()
        {
            var world = new FakePinnacleWorld { Shelter = NotCovered };
            var fight = Begun(world);
            LeaveAt(fight, world, 100);
            fight.Tick(200);

            Assert.IsFalse(fight.ShelteredHold);
            Assert.IsFalse(fight.ConsumeShelteredHold());
        }

        [TestMethod]
        public void AZeroEntryReturn_WithNoPassTaken_IsRefused_EvenWhenTheSeamAdmittedItAsSpared()
        {
            Assert.IsTrue(PinnacleEncounter.RefusesResumeAtZero(freePassTaken: false, noEntriesLeft: true));
            Assert.IsFalse(PinnacleEncounter.RefusesResumeAtZero(freePassTaken: true, noEntriesLeft: true), "the pass taken: admitted at zero entries");
            Assert.IsFalse(PinnacleEncounter.RefusesResumeAtZero(freePassTaken: false, noEntriesLeft: false), "entries left: the ordinary paid return");
            Assert.IsFalse(PinnacleEncounter.RefusesResumeAtZero(freePassTaken: true, noEntriesLeft: false));

            // the race the rule exists for: the seam read SparedHold, then the shelter closed and the tick withdrew the pass
            var world = new FakePinnacleWorld { Shelter = Open };
            var fight = Begun(world);
            LeaveAt(fight, world, 100);
            Assert.AreEqual(KnotResume.SparedHold, PinnacleFightManager.ResumeKind(fight.State, fight.AwaitingDelivery, fight.Collecting, fight.ShelteredHold), "the seam's read");

            world.Shelter = ClosedSecondsAgo(1);
            fight.Tick(5001);

            var freePass = fight.State == PinnacleFightState.Held && fight.ConsumeShelteredHold();
            Assert.IsFalse(freePass, "the pass was withdrawn between the decision and the entry");
            Assert.IsTrue(PinnacleEncounter.RefusesResumeAtZero(freePass, PinnacleEncounter.NoEntriesLeft(0)), "so a zero-entry Knot is refused, never teleported free");
        }

        [TestMethod]
        public void AFailedTeleport_HandsThePassBack_OnlyAUsedPassGoesBack()
        {
            var world = new FakePinnacleWorld { Shelter = Open };
            var fight = Begun(world);
            LeaveAt(fight, world, 100);

            fight.RestoreShelteredHold();
            Assert.IsTrue(fight.ShelteredHold, "restoring an available pass changes nothing");

            Assert.IsTrue(fight.ConsumeShelteredHold());
            Assert.IsFalse(fight.ShelteredHold);

            fight.RestoreShelteredHold();
            Assert.IsTrue(fight.ShelteredHold, "the teleport failed: the owner keeps the pass");
            Assert.IsTrue(fight.ConsumeShelteredHold());
            Assert.IsFalse(fight.ConsumeShelteredHold());
        }

        [TestMethod]
        public void CanBeSpared_IsTrueOnlyForAnAbsenceHold_NotADeath_AndNotOnceUsed()
        {
            var world = new FakePinnacleWorld { Shelter = Open };
            var fight = Begun(world);
            Assert.IsFalse(fight.CanBeSpared, "a Running fight");

            HoldAt(fight, world, 100);
            Assert.IsFalse(fight.CanBeSpared, "a death hold");

            var leftWorld = new FakePinnacleWorld { Shelter = Open };
            var left = Begun(leftWorld);
            LeaveAt(left, leftWorld, 100);
            Assert.IsTrue(left.CanBeSpared, "walked out, even before the tick granted the pass");

            Assert.IsTrue(left.ConsumeShelteredHold());
            Assert.IsFalse(left.CanBeSpared, "the pass was used");
        }

        [TestMethod]
        public void TheOneShotPass_NeverHasTwoWinners_WhenTheConsumerRacesTheHeldTick()
        {
            // The consumer thread takes the pass in a loop while the world thread keeps ticking under the open shelter (which keeps
            // trying to grant it). Exactly one take may ever succeed for the hold: Used is never granted again.
            for (var round = 0; round < 40; round++)
            {
                var world = new FakePinnacleWorld { Shelter = Open };
                var fight = Begun(world);
                LeaveAt(fight, world, 100);

                var taken = 0;
                var ticking = true;

                var consumer = new System.Threading.Thread(() =>
                {
                    while (System.Threading.Volatile.Read(ref ticking))
                    {
                        if (fight.ConsumeShelteredHold())
                            System.Threading.Interlocked.Increment(ref taken);
                    }
                });

                consumer.Start();

                // tick until the consumer has taken the pass (bounded), then keep ticking: that is when a re-grant would show
                var clock = 200;
                var deadline = DateTime.UtcNow.AddSeconds(10);

                while (System.Threading.Volatile.Read(ref taken) == 0 && DateTime.UtcNow < deadline)
                    fight.Tick(clock++);

                Assert.AreEqual(1, System.Threading.Volatile.Read(ref taken), $"round {round}: the consumer got the pass");

                for (var i = 0; i < 400; i++)
                    fight.Tick(clock++);

                System.Threading.Volatile.Write(ref ticking, false);
                consumer.Join();

                Assert.AreEqual(1, taken, $"round {round}: the pass is taken exactly once");
                Assert.IsFalse(fight.ShelteredHold, $"round {round}: and is not offered again");
            }
        }

        [TestMethod]
        public void SpendsEntryOnResume_OnlyTheTakenPassOfAHeldFightIsFree()
        {
            Assert.IsFalse(PinnacleEncounter.SpendsEntryOnResume(PinnacleFightState.Held, freePassTaken: true), "the pass was taken: nothing spent");
            Assert.IsTrue(PinnacleEncounter.SpendsEntryOnResume(PinnacleFightState.Held, freePassTaken: false), "no pass: R1, one entry");
            Assert.IsTrue(PinnacleEncounter.SpendsEntryOnResume(PinnacleFightState.Running, freePassTaken: false));
            Assert.IsTrue(PinnacleEncounter.SpendsEntryOnResume(PinnacleFightState.Running, freePassTaken: true), "a pass only ever applies to a Held fight");
        }

        [TestMethod]
        public void TheSparedHoldReturn_AdmitsAtZeroEntries_AndHasItsOwnLine()
        {
            var def = new PinnacleDef { Key = "a", Name = "a name", Destination = new PinnacleDestinationDef { Kind = "test" }, Entries = 3, Enabled = true };

            var spared = KnotUse.Decide("a", 0, def, new List<PinnacleDef> { def }, n => 0, k => true, resume: KnotResume.SparedHold);
            Assert.IsTrue(spared.Allowed, "a held trial the event spared is admitted with no entries left");
            Assert.AreEqual(KnotResume.SparedHold, spared.Resume);

            var paid = KnotUse.Decide("a", 0, def, new List<PinnacleDef> { def }, n => 0, k => true, resume: KnotResume.Paid);
            Assert.IsFalse(paid.Allowed, "positive control: an ordinary paid return at zero entries is still refused");

            Assert.AreEqual("Your Knot pulls you back to your held trial. The World Event spared this entry.", KnotItems.KnotResumeHeldSpared);
            Assert.AreEqual(KnotItems.KnotResumeHeldSpared, KnotItems.EncounterEntryLine(KnotResume.SparedHold, spent: false, entriesLeft: 0));
            Assert.AreNotEqual(KnotItems.KnotReturnToCache, KnotItems.EncounterEntryLine(KnotResume.SparedHold, false, 0), "it no longer says reward");
            Assert.AreEqual(KnotItems.KnotReturnToCache, KnotItems.EncounterEntryLine(KnotResume.Free, false, 0), "the won-collecting line is unchanged");
            Assert.IsTrue(KnotItems.KnotResumeHeldSpared.All(c => c < 128), "ASCII only");
        }

        // ================= consumer pins: the live wiring, not just the pure rules =================

        private static string Src(string file)
            => ACE.Server.Tests.ThreadDungeons.PooledLootSourceText.Read("Source/ACE.Server/Pinnacles/" + file);

        [TestMethod]
        public void TryEnter_TakesThePassBeforeItDecidesToSpend()
        {
            var body = ACE.Server.Tests.ThreadDungeons.PooledLootSourceText.MethodBody(Src("PinnacleEncounter.cs"), "public bool TryEnter(");

            var resume = body.IndexOf("case PinnacleEntryAction.ResumeHeld:", StringComparison.Ordinal);
            var reenter = body.IndexOf("Reenter(player, lf, lf.Fight.Script.Data.FightEntryPoint, arm: true, out refusal)", resume, StringComparison.Ordinal);
            var take = body.IndexOf("var freePass = lf.Fight.State == PinnacleFightState.Held && lf.Fight.ConsumeShelteredHold();", resume, StringComparison.Ordinal);
            var refuse = body.IndexOf("if (RefusesResumeAtZero(freePass, NoEntriesLeft(knot.GetProperty(PropertyInt.Structure))))", resume, StringComparison.Ordinal);
            var restore = body.IndexOf("lf.Fight.RestoreShelteredHold();", resume, StringComparison.Ordinal);
            var decide = body.IndexOf("if (!SpendsEntryOnResume(lf.Fight.State, freePass))", resume, StringComparison.Ordinal);
            var spend = body.IndexOf("KnotEncounterEvents.SpendEntry(player, knot.Guid.Full)", resume, StringComparison.Ordinal);

            Assert.IsTrue(resume >= 0 && take > resume && refuse > take && reenter > refuse && restore > reenter && decide > restore && spend > decide,
                "the pass is taken BEFORE the teleport, a pass-less zero-entry return is refused before it, a failed teleport hands the pass back, then the pure rule decides, then the paid spend");
        }

        [TestMethod]
        public void LivePinnacleWorld_OverridesSampleShelter_ThroughTheShelterForItsOwner()
        {
            var src = Src("LivePinnacleWorld.cs");

            StringAssert.Contains(src, "public PinnacleShelterSample SampleShelter() => ACE.Server.WorldEvents.WorldEventShelter.SampleForOwner(ownerGuid, DateTime.UtcNow);");

            var iface = Src("IPinnacleWorld.cs");
            StringAssert.Contains(iface, "PinnacleShelterSample SampleShelter()");
        }

        [TestMethod]
        public void OnlyTheOwnerAbsentHold_CanBeFree()
        {
            var src = Src("PinnacleFight.cs");

            StringAssert.Contains(src, "Hold(now, \"owner absent\", keepArm: true, leftForEvent: true);");
            StringAssert.Contains(src, "Hold(now, \"owner died\");", "a death hold passes no leftForEvent");
        }

        [TestMethod]
        public void AShelterSampleThatThrows_ReadsAsNoShelter_AndDoesNotEndTheFight()
        {
            var world = new FakePinnacleWorld { ThrowOnShelter = true };
            var fight = Begun(world);

            fight.Tick(10);

            Assert.AreEqual(PinnacleFightState.Running, fight.State);
            Assert.IsFalse(fight.IsEnded);

            HoldAt(fight, world, 20);
            Assert.IsFalse(fight.ShelteredHold, "a failed read is no shelter");
            fight.Tick(620);
            Assert.IsTrue(fight.IsEnded, "and the hold runs as it always did");
        }
    }
}
