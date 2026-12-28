using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Entity;
using ACE.Server.TestYourMight;
using ACE.Server.WorldEvents;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.TestYourMight
{
    /// <summary>
    /// The contest state machine through a fake world, a fake challenge and a scripted clock. No PropertyManager read (the run is
    /// pure); the static seams it touches (the protected zone registry, the manager) are cleared in setup and again in cleanup.
    /// </summary>
    [TestClass]
    public class TymRunTests
    {
        private const float Radius = 20f;

        [TestInitialize]
        public void Setup()
        {
            ProtectedZoneRegistry.ClearForTest();
            TestYourMightManager.ResetForTest();
        }

        [TestCleanup]
        public void Cleanup()
        {
            ProtectedZoneRegistry.ClearForTest();
            TestYourMightManager.ResetForTest();
        }

        private sealed class Rig
        {
            public readonly FakeTymWorld World = new FakeTymWorld();
            public readonly FakeChallenges Challenges = new FakeChallenges();
            public readonly TymTuning Tuning = TymTuning.Parse("{}", out _);
            public TymRun Run;

            public Rig(bool admin = false, bool rewards = true, int min = 2, IReadOnlyList<TymChallengeKind> kinds = null, params uint[] qualifiers)
            {
                var q = qualifiers.Select(g => new TymQualifier(g, 0, null)).ToList();
                var handoff = new TymHandoff(1, FakeTymWorld.Anchor(), Radius, q, rewards);

                Run = new TymRun(handoff, Tuning, World, ks => 0, admin, min, Challenges.Create, kinds);
            }

            /// <summary>One run tick at the current clock.</summary>
            public void Tick() => Run.Tick(World.Clock);

            /// <summary>Advances the clock in one-second steps, ticking each.</summary>
            public void Advance(double seconds)
            {
                for (var i = 0; i < (int)Math.Ceiling(seconds); i++)
                {
                    World.Clock += 1;
                    Tick();
                }
            }

            /// <summary>Pending, then the whole countdown, ending with the run Running.</summary>
            public void ToRunning()
            {
                Tick();
                Assert.AreEqual(TymState.Countdown, Run.State, "after the first tick");
                World.Clock += Tuning.CountdownSeconds;
                Tick();
                Assert.AreEqual(TymState.Running, Run.State, "after the countdown");
            }
        }

        // ---- Pending ---------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void AllLayoutsFail_CancelsQuietly_NoZone()
        {
            var rig = new Rig(qualifiers: new uint[] { 1, 2 });
            rig.World.Add(1); rig.World.Add(2);
            foreach (var c in rig.Challenges.ByKind.Values)
                c.PlanOk = false;

            rig.Tick();

            Assert.AreEqual(TymState.Cancelled, rig.Run.State);
            Assert.AreEqual(0, ProtectedZoneRegistry.Zones.Count, "no zone");
            Assert.AreEqual(0, rig.World.Locals.Count, "quiet: no local line");
            Assert.AreEqual(0, rig.World.Globals.Count, "quiet: no global line");
            Assert.AreEqual(0, rig.World.Grants.Count);
            Assert.AreEqual(0, rig.World.Binds.Count, "never bound");
            Assert.IsTrue(rig.Challenges.ByKind.Where(kv => TymChallenges.DrawableKinds.Contains(kv.Key)).All(kv => kv.Value.PlanCalls == 1 && kv.Value.StartCalls == 0), "every drawable layout probed once, none started");
            Assert.AreEqual(0, rig.Challenges[TymChallengeKind.Speed].PlanCalls, "withdrawn Speed is never probed");
        }

        [TestMethod]
        public void FailedLayout_LeavesTheDraw_NextKindIsTried()
        {
            var rig = new Rig(qualifiers: new uint[] { 1, 2 });
            rig.Challenges[TymChallengeKind.Power].PlanOk = false;

            rig.Tick();

            Assert.AreEqual(TymState.Countdown, rig.Run.State);
            Assert.AreEqual(TymChallengeKind.Jump, rig.Run.Kind, "the pick scripted index 0, so Power was tried first and dropped");
            Assert.AreEqual(1, rig.Challenges[TymChallengeKind.Power].PlanCalls);
            Assert.AreEqual(1, rig.Challenges[TymChallengeKind.Jump].PlanCalls);
            Assert.AreEqual(0, rig.Challenges[TymChallengeKind.Speed].PlanCalls, "the draw stops at the first that fits");
        }

        [TestMethod]
        public void DefaultDrawPool_ExcludesSpeed_AndEveryOtherKindStaysDrawable()
        {
            CollectionAssert.DoesNotContain(TymChallenges.DrawableKinds.ToList(), TymChallengeKind.Speed);
            CollectionAssert.AreEquivalent(
                new[] { TymChallengeKind.Power, TymChallengeKind.Jump, TymChallengeKind.Defense },
                TymChallenges.DrawableKinds.ToList());

            var rig = new Rig(qualifiers: new uint[] { 1, 2 });
            for (var i = 0; i < 3; i++)
                rig.Challenges[(TymChallengeKind)new[] { 0, 1, 3 }[i]].PlanOk = false;

            rig.Tick();

            Assert.AreEqual(0, rig.Challenges[TymChallengeKind.Speed].PlanCalls, "Speed is never tried by a default draw");
        }

        [TestMethod]
        public void AdminNamedKindThatCannotBePlaced_SaysSo_AndCancels()
        {
            var rig = new Rig(admin: true, rewards: false, min: 1, kinds: new[] { TymChallengeKind.Speed });
            rig.Challenges[TymChallengeKind.Speed].PlanOk = false;

            rig.Tick();

            Assert.AreEqual(TymState.Cancelled, rig.Run.State);
            Assert.IsTrue(rig.World.Locals.Any(l => l.Contains("cannot be placed here") && l.Contains("Speed")), "the admin hears why");
            Assert.AreEqual(0, rig.Challenges[TymChallengeKind.Power].PlanCalls, "only the named kind is tried");
        }

        [TestMethod]
        public void AnchorNotLoaded_CancelsQuietly()
        {
            var rig = new Rig(qualifiers: new uint[] { 1, 2 });
            rig.World.AnchorIsLoaded = false;

            rig.Tick();

            Assert.AreEqual(TymState.Cancelled, rig.Run.State);
            Assert.AreEqual(0, rig.Challenges.ByKind.Values.Sum(c => c.PlanCalls));
        }

        // ---- Countdown -------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void CountdownRegistersZone_DoneRemovesIt()
        {
            var rig = new Rig(qualifiers: new uint[] { 1, 2 });
            rig.World.Add(1); rig.World.Add(2);
            rig.Challenges[TymChallengeKind.Power].Places = _ => new[] { new TymPlace(1, 1) };
            rig.Challenges[TymChallengeKind.Power].NextTick = TymTickResult.Finished;

            rig.Tick();

            Assert.AreEqual(1, ProtectedZoneRegistry.Zones.Count, "registered at Countdown");
            Assert.AreEqual(Radius + rig.Tuning.ZoneExtraRadius, ProtectedZoneRegistry.Zones[0].Radius, 0.001, "event radius + zoneExtraRadius for a non-Jump kind");
            Assert.AreEqual(1, rig.World.Binds.Count);

            rig.World.Clock += rig.Tuning.CountdownSeconds;
            rig.Tick();
            Assert.AreEqual(1, ProtectedZoneRegistry.Zones.Count, "still registered while Running");

            rig.Advance(1);

            Assert.AreEqual(TymState.Done, rig.Run.State);
            Assert.AreEqual(0, ProtectedZoneRegistry.Zones.Count, "Done removes it");
        }

        [TestMethod]
        public void JumpZone_IsACylinder_AroundTheWholeCourse_NotAHugeSphere()
        {
            var t = TymTuning.Parse("{}", out _);
            var radius = TymRun.ZoneRadius(TymChallengeKind.Jump, Radius, t);
            var above = TymRun.ZoneAbove(TymChallengeKind.Jump, t);
            var below = (float)t.ZoneExtraRadius;
            var centre = FakeTymWorld.Anchor();
            var reach = (float)(Radius + t.ZoneExtraRadius);
            var tallest = t.Jump.MaxRounds * ACE.Server.ThreadDungeons.JumpConfig.MaxPlatforms * ACE.Server.TestYourMight.TymJumpLayout.RiseCeiling(new ACE.Server.ThreadDungeons.JumpConfig()) + (float)t.Jump.PlatformThickness;

            Assert.AreEqual(reach, radius, 0.001f, "horizontal: the event radius + zoneExtraRadius, the same number as the leave limit");
            Assert.AreEqual(tallest, above, 0.01f, "the tallest course Jump tuning allows");

            bool Protected(Position p) => ProtectedZoneRegistry.ProtectsCore(true, p, centre, radius, long.MaxValue, 0, above, below);

            Assert.IsTrue(Protected(FakeTymWorld.At(reach, 0, tallest - 0.1f)), "the top of the tallest course, at the leave limit");
            Assert.IsTrue(Protected(FakeTymWorld.At(0, 0, -below + 0.1f)), "a little below the anchor (ground falling away)");
            Assert.IsFalse(Protected(FakeTymWorld.At(reach + 1f, 0, 0)), "outside the horizontal reach");
            Assert.IsFalse(Protected(FakeTymWorld.At(reach, 0, tallest + 5f)), "above the course");
            Assert.IsFalse(Protected(FakeTymWorld.At(0, 0, -below - 5f)), "far below it");
            Assert.IsFalse(Protected(FakeTymWorld.At(0, 100f, 0)), "control: a stranger 100 m off the anchor is NOT covered (the old 3D sphere of about 220 m covered them)");
            Assert.AreEqual((float)t.ZoneExtraRadius, TymRun.ZoneAbove(TymChallengeKind.Power, t), "every other kind is a band of zoneExtraRadius above the anchor");
        }

        [TestMethod]
        public void JumpRun_RegistersTheCourseHeightCylinder()
        {
            var rig = new Rig(kinds: new[] { TymChallengeKind.Jump }, qualifiers: new uint[] { 1, 2 });
            rig.Tick();

            var zone = ProtectedZoneRegistry.Zones.Single();
            Assert.AreEqual(Radius + rig.Tuning.ZoneExtraRadius, zone.Radius, 0.001);
            Assert.AreEqual(TymRun.ZoneAbove(TymChallengeKind.Jump, rig.Tuning), zone.Above, 0.001);
            Assert.AreEqual(rig.Tuning.ZoneExtraRadius, zone.Below, 0.001);

            rig.Run.Cancel("x");
            Assert.AreEqual(0, ProtectedZoneRegistry.Zones.Count);
        }

        [TestMethod]
        public void EveryKindRegistersACylinder_ABandOfZoneExtraRadiusAboveAndBelow_OnTheGroundPlane()
        {
            foreach (var kind in new[] { TymChallengeKind.Power, TymChallengeKind.Speed, TymChallengeKind.Defense })
            {
                ProtectedZoneRegistry.ClearForTest();

                var rig = new Rig(kinds: new[] { kind }, qualifiers: new uint[] { 1, 2 });
                rig.Tick();

                var zone = ProtectedZoneRegistry.Zones.Single();
                var extra = rig.Tuning.ZoneExtraRadius;

                Assert.AreEqual(Radius + extra, zone.Radius, 0.001, kind.ToString());
                Assert.AreEqual(extra, zone.Above, 0.001, $"{kind}: a cylinder reaching zoneExtraRadius above the anchor");
                Assert.AreEqual(extra, zone.Below, 0.001, $"{kind}: and the same below it");

                bool Protected(Position p) => ProtectedZoneRegistry.ProtectsCore(true, p, zone.Centre, zone.Radius, long.MaxValue, 0, zone.Above, zone.Below);

                var reach = (float)zone.Radius;

                // 2D distance 29 m is inside the 30 m leave limit; with 9 m of height the 3D distance (30.36 m) is outside the old sphere.
                Assert.IsTrue(Protected(FakeTymWorld.At(reach - 1f, 0, 9f)), $"{kind}: on a ledge 9 m up at the edge of the contest area");
                Assert.IsTrue(Protected(FakeTymWorld.At(reach - 1f, 0, -9f)), $"{kind}: and 9 m down");
                Assert.IsFalse(Protected(FakeTymWorld.At(reach - 1f, 0, 11f)), $"{kind}: above the band");
                Assert.IsFalse(Protected(FakeTymWorld.At(reach - 1f, 0, -11f)), $"{kind}: below the band");
                Assert.IsFalse(Protected(FakeTymWorld.At(reach + 1f, 0, 0f)), $"{kind}: outside the horizontal reach");

                rig.Run.Cancel("x");
                Assert.AreEqual(0, ProtectedZoneRegistry.Zones.Count, $"{kind}: removed on the terminal path");
            }
        }

        [TestMethod]
        public void ZoneExpiry_NeverLapsUnderARunningContest()
        {
            var t = TymTuning.Parse("{}", out _);
            Assert.AreEqual(t.ZoneExpirySeconds, TymRun.ZoneExpirySeconds(TymChallengeKind.Power, t), "the tuned value when it is long enough");

            t.ZoneExpirySeconds = 10;
            var needed = t.CountdownSeconds + TymRun.HardCapSeconds(TymChallengeKind.Jump, t) + 60;
            Assert.AreEqual(needed, TymRun.ZoneExpirySeconds(TymChallengeKind.Jump, t), 0.001, "never less than countdown + hard cap + 60");

            var rig = new Rig(kinds: new[] { TymChallengeKind.Jump }, qualifiers: new uint[] { 1, 2 });
            rig.Tuning.ZoneExpirySeconds = 10;
            var before = DateTime.UtcNow.AddSeconds(needed - 1).Ticks;
            rig.Tick();
            Assert.IsTrue(ProtectedZoneRegistry.Zones.Single().ExpiresTicks > before, "the registered expiry honours the floor, not the 10 s tuning");
        }

        [TestMethod]
        public void CountdownMarks_AnnouncedOnceEach_AndNeverBeyondTheCountdown()
        {
            var rig = new Rig(qualifiers: new uint[] { 1, 2 });
            rig.World.Add(1); rig.World.Add(2);
            rig.Tuning.CountdownMarks = new[] { 45, 30, 10, 5 };

            rig.Tick();
            rig.Advance(rig.Tuning.CountdownSeconds - 1);

            Assert.AreEqual(1, rig.World.Locals.Count(l => l.Contains("begins in 30 seconds")));
            Assert.AreEqual(1, rig.World.Locals.Count(l => l.Contains("begins in 10 seconds")));
            Assert.AreEqual(1, rig.World.Locals.Count(l => l.Contains("begins in 5 seconds")));
            Assert.AreEqual(0, rig.World.Locals.Count(l => l.Contains("begins in 45 seconds")), "a mark longer than the countdown never fires");
            Assert.AreEqual(1, rig.World.Locals.Count(l => l.Contains("Rule of Power")), "the rule line is announced once, at Countdown");
        }

        [TestMethod]
        public void FewerThanTwo_Cancels_NoCrate()
        {
            var rig = new Rig(qualifiers: new uint[] { 1, 2 });
            rig.World.Add(1);
            rig.World.Add(2).Online = false;

            rig.Tick();
            rig.World.Clock += rig.Tuning.CountdownSeconds;
            rig.Tick();

            Assert.AreEqual(TymState.Cancelled, rig.Run.State);
            Assert.AreEqual(0, rig.World.Grants.Count);
            Assert.AreEqual(0, rig.Challenges[TymChallengeKind.Power].StartCalls);
            Assert.AreEqual(0, ProtectedZoneRegistry.Zones.Count);
            Assert.IsTrue(rig.World.Locals.Any(l => l.Contains("too few")), "a short message");
            Assert.AreEqual(1, rig.World.Locals.Count(l => l.Contains("too few") || l.Contains("called off")), "said once");
        }

        [TestMethod]
        public void QualifierOutsideRadius_IsNotAdmitted_AndNonQualifierInsideNever_Is()
        {
            var rig = new Rig(qualifiers: new uint[] { 1, 2, 3 });
            rig.World.Add(1);
            rig.World.Add(2, east: Radius + 5);
            rig.World.Add(3);
            rig.World.Add(9);

            rig.ToRunning();

            CollectionAssert.AreEqual(new uint[] { 1, 3 }, rig.Challenges[TymChallengeKind.Power].LastContext.Contestants.ToArray());
        }

        [TestMethod]
        public void PlanIsToldTheExpectedContestants_QualifiersPresentNow_NotOfflineNotOutOfRangeNotOtherInstance()
        {
            var rig = new Rig(qualifiers: new uint[] { 1, 2, 3, 4, 5 });
            rig.World.Add(1);
            rig.World.Add(2, east: Radius + 5);                     // outside the event radius: will not be admitted
            rig.World.Add(3);
            rig.World.Add(4).Location = FakeTymWorld.At(0, 0, 0, FakeTymWorld.Instance + 1);   // another instance
            // 5 is a qualifier who is not online at all; 9 is online and in range but was never a qualifier.
            rig.World.Add(9);

            rig.Tick();

            Assert.AreEqual(2, rig.Challenges[TymChallengeKind.Power].PlanContext.ExpectedContestants, "only 1 and 3 count");
        }

        [TestMethod]
        public void PlanWithNoQualifierOnline_ExpectsZero()
        {
            var rig = new Rig(qualifiers: new uint[] { 1, 2 });
            rig.World.Add(9);   // online and in range, but not a qualifier

            rig.Tick();

            Assert.AreEqual(0, rig.Challenges[TymChallengeKind.Power].PlanContext.ExpectedContestants);
        }

        [TestMethod]
        public void AdminPlanIsToldEveryoneInRange()
        {
            var rig = new Rig(admin: true, rewards: false, min: 1, kinds: new[] { TymChallengeKind.Speed });
            rig.World.Add(1);
            rig.World.Add(2);
            rig.World.Add(3, east: Radius + 5);

            rig.Tick();

            Assert.AreEqual(2, rig.Challenges[TymChallengeKind.Speed].PlanContext.ExpectedContestants);
        }

        [TestMethod]
        public void PlanExpectsOnlyTheQualifiersPresent_AndEveryKindTriedSeesTheSameEstimate()
        {
            var rig = new Rig(qualifiers: new uint[] { 1, 2 });
            rig.Challenges[TymChallengeKind.Power].PlanOk = false;
            rig.World.Add(1);

            rig.Tick();

            Assert.AreEqual(1, rig.Challenges[TymChallengeKind.Power].PlanContext.ExpectedContestants, "the failed kind saw it");
            Assert.AreEqual(1, rig.Challenges[TymChallengeKind.Jump].PlanContext.ExpectedContestants, "and so did the one that took over");
        }

        [TestMethod]
        public void SecondCharacterOnSameAccount_NotAdmitted_UsingTheLiveSessionIdentity()
        {
            // The hand-off qualifier carries AccountId 0 (presence-only); the run must read the live session, not trust that 0.
            var rig = new Rig(qualifiers: new uint[] { 1, 2, 3 });
            rig.World.Add(1, account: 50);
            rig.World.Add(2, account: 50);
            rig.World.Add(3, account: 51);

            rig.ToRunning();

            CollectionAssert.AreEqual(new uint[] { 1, 3 }, rig.Challenges[TymChallengeKind.Power].LastContext.Contestants.ToArray());
            Assert.IsTrue(rig.World.Tells.Any(t => t.Guid == 2), "the refused character is told why");
        }

        [TestMethod]
        public void AdminWithoutRewards_AppliesNoRosterGates()
        {
            var rig = new Rig(admin: true, rewards: false, min: 1);
            rig.World.Add(1, account: 50, ip: "1.1.1.1");
            rig.World.Add(2, account: 50, ip: "1.1.1.1");

            rig.ToRunning();

            Assert.AreEqual(2, rig.Challenges[TymChallengeKind.Power].LastContext.Contestants.Count);
        }

        [TestMethod]
        public void AdminSingleContestant_Runs()
        {
            var rig = new Rig(admin: true, rewards: false, min: 1);
            rig.World.Add(1);
            var power = rig.Challenges[TymChallengeKind.Power];
            power.Places = ctx => new[] { new TymPlace(1, 1) };

            rig.ToRunning();
            power.NextTick = TymTickResult.Finished;
            rig.Advance(1);

            Assert.AreEqual(1, power.StartCalls);
            Assert.AreEqual(TymState.Done, rig.Run.State);
            Assert.AreEqual(0, rig.World.Grants.Count, "an admin contest pays nothing without --rewards");
        }

        // ---- cancel, stop, shutdown ------------------------------------------------------------------------------------------

        [TestMethod]
        public void StopDuringCountdown_ReleasesZoneAndDestroysAll()
        {
            var rig = new Rig(qualifiers: new uint[] { 1, 2 });
            rig.World.Add(1); rig.World.Add(2);

            rig.Tick();
            Assert.AreEqual(1, ProtectedZoneRegistry.Zones.Count);
            Assert.IsTrue(rig.Run.IsValid(rig.Run.ContestId));

            rig.Run.Cancel("stopped by an admin");

            Assert.AreEqual(TymState.Cancelled, rig.Run.State);
            Assert.AreEqual(0, ProtectedZoneRegistry.Zones.Count, "zone released");
            Assert.AreEqual(1, rig.Challenges[TymChallengeKind.Power].CleanupCalls, "challenge cleaned up");
            CollectionAssert.AreEqual(new[] { rig.Run.ContestId }, rig.World.DestroyAlls, "every contest object destroyed through the world");
            Assert.IsFalse(rig.Run.IsValid(rig.Run.ContestId), "queued work that lands later does nothing");
            Assert.AreEqual(0, rig.Challenges[TymChallengeKind.Power].StartCalls);
            Assert.AreEqual(0, rig.World.Grants.Count);
        }

        [TestMethod]
        public void Cancel_IsIdempotent()
        {
            var rig = new Rig(qualifiers: new uint[] { 1, 2 });
            rig.World.Add(1); rig.World.Add(2);
            rig.Tick();

            rig.Run.Cancel("a");
            rig.Run.Cancel("b");
            rig.Tick();

            Assert.AreEqual(1, rig.Challenges[TymChallengeKind.Power].CleanupCalls);
            Assert.AreEqual(1, rig.World.DestroyAlls.Count);
            Assert.AreEqual("a", rig.Run.CancelReason);
        }

        [TestMethod]
        public void RequestCancel_TouchesNothing_UntilTheNextTick()
        {
            var rig = new Rig(qualifiers: new uint[] { 1, 2 });
            rig.World.Add(1); rig.World.Add(2);
            rig.ToRunning();

            rig.Run.RequestCancel("stop");
            Assert.AreEqual(TymState.Running, rig.Run.State, "nothing is touched off the world thread");

            rig.Advance(1);

            Assert.AreEqual(TymState.Cancelled, rig.Run.State);
            Assert.AreEqual(1, rig.Challenges[TymChallengeKind.Power].CleanupCalls);
            Assert.AreEqual(0, ProtectedZoneRegistry.Zones.Count);
        }

        [TestMethod]
        public void Shutdown_ReleasesEverything()
        {
            var world = new FakeTymWorld();
            var challenges = new FakeChallenges();
            var saved = TestYourMightManager.World;

            try
            {
                TestYourMightManager.World = world;
                TestYourMightManager.ChallengeFactory = challenges.Create;
                world.Add(1);

                var handoff = new TymHandoff(7, FakeTymWorld.Anchor(), Radius, Array.Empty<TymQualifier>(), true);
                Assert.IsTrue(TestYourMightManager.TryStartAdmin(handoff, null, out var error), error);

                var run = TestYourMightManager.CurrentRunForTest;

                world.Clock += 1;
                TestYourMightManager.Tick();
                world.Clock += 31;
                TestYourMightManager.Tick();
                Assert.AreEqual(TymState.Running, run.State);
                Assert.AreEqual(1, ProtectedZoneRegistry.Zones.Count);
                Assert.IsTrue(TestYourMightManager.ContestRunning);

                TestYourMightManager.OnShutdown();

                Assert.AreEqual(TymState.Cancelled, run.State);
                Assert.AreEqual(0, ProtectedZoneRegistry.Zones.Count, "zone released");
                Assert.AreEqual(1, challenges[run.Kind.Value].CleanupCalls, "the drawn challenge (the live pick is random)");
                CollectionAssert.AreEqual(new[] { run.ContestId }, world.DestroyAlls);
                Assert.AreEqual(0, world.Grants.Count, "no crates on shutdown");
                Assert.IsFalse(TestYourMightManager.ContestRunning);
            }
            finally
            {
                TestYourMightManager.World = saved;
                TestYourMightManager.ResetForTest();
            }
        }

        [TestMethod]
        public void CancelledContest_GrantsNothing()
        {
            var rig = new Rig(qualifiers: new uint[] { 1, 2 });
            rig.World.Add(1); rig.World.Add(2);
            // The challenge would place both of them; the cancel must still pay nothing.
            rig.Challenges[TymChallengeKind.Power].Places = _ => new[] { new TymPlace(1, 1), new TymPlace(2, 2) };

            rig.ToRunning();
            rig.Run.Cancel("admin stop");

            Assert.AreEqual(TymState.Cancelled, rig.Run.State);
            Assert.AreEqual(0, rig.World.Grants.Count);
            Assert.AreEqual(0, rig.Challenges[TymChallengeKind.Power].RankCalls, "a cancelled contest is never even ranked");
            Assert.AreEqual(0, rig.World.Globals.Count, "no result is announced");
        }

        [TestMethod]
        public void RankThrows_CancelsAndGrantsNothing_StillCleansUp()
        {
            var rig = new Rig(qualifiers: new uint[] { 1, 2 });
            rig.World.Add(1); rig.World.Add(2);
            var power = rig.Challenges[TymChallengeKind.Power];
            power.RankThrows = new InvalidOperationException("boom");
            power.NextTick = TymTickResult.Finished;

            rig.ToRunning();
            rig.Advance(1);

            Assert.AreEqual(TymState.Cancelled, rig.Run.State);
            Assert.AreEqual(0, rig.World.Grants.Count);
            Assert.AreEqual(1, power.CleanupCalls);
            Assert.AreEqual(0, ProtectedZoneRegistry.Zones.Count);
        }

        [TestMethod]
        public void ChallengeTickThrows_Cancels_AndReleasesEverything()
        {
            var rig = new Rig(qualifiers: new uint[] { 1, 2 });
            rig.World.Add(1); rig.World.Add(2);
            var power = rig.Challenges[TymChallengeKind.Power];
            power.OnTick = (c, n) => throw new InvalidOperationException("boom");

            rig.ToRunning();
            rig.Advance(1);

            Assert.AreEqual(TymState.Cancelled, rig.Run.State);
            Assert.AreEqual(1, power.CleanupCalls);
            Assert.AreEqual(1, rig.World.DestroyAlls.Count);
            Assert.AreEqual(0, ProtectedZoneRegistry.Zones.Count);
            Assert.AreEqual(0, rig.World.Grants.Count);
        }

        [TestMethod]
        public void StartThrows_Cancels_AndReleasesEverything()
        {
            var rig = new Rig(qualifiers: new uint[] { 1, 2 });
            rig.World.Add(1); rig.World.Add(2);
            rig.Challenges[TymChallengeKind.Power].StartThrows = new InvalidOperationException("boom");

            rig.Tick();
            rig.World.Clock += rig.Tuning.CountdownSeconds;
            rig.Tick();

            Assert.AreEqual(TymState.Cancelled, rig.Run.State);
            Assert.AreEqual(1, rig.Challenges[TymChallengeKind.Power].CleanupCalls);
            Assert.AreEqual(0, ProtectedZoneRegistry.Zones.Count);
        }

        [TestMethod]
        public void AnchorUnloadsMidRun_Cancels()
        {
            var rig = new Rig(qualifiers: new uint[] { 1, 2 });
            rig.World.Add(1); rig.World.Add(2);
            rig.ToRunning();

            rig.World.AnchorIsLoaded = false;
            rig.Advance(1);

            Assert.AreEqual(TymState.Cancelled, rig.Run.State);
            Assert.AreEqual(0, rig.World.Grants.Count);
        }

        // ---- resolve ---------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void Resolve_GrantsTwoThenOne()
        {
            var rig = new Rig(qualifiers: new uint[] { 1, 2, 3 });
            rig.World.Add(1); rig.World.Add(2); rig.World.Add(3);
            var power = rig.Challenges[TymChallengeKind.Power];
            power.Places = _ => new[] { new TymPlace(1, 1), new TymPlace(2, 2) };

            rig.ToRunning();
            power.NextTick = TymTickResult.Finished;
            rig.Advance(1);

            Assert.AreEqual(TymState.Done, rig.Run.State);
            CollectionAssert.AreEqual(new[] { (1u, "standard", 2.0), (2u, "standard", 1.0) }, rig.World.Grants, "1st x2.0, 2nd x1.0, in that order");
            Assert.AreEqual(1, power.CleanupCalls, "cleanup after the grants");
            Assert.AreEqual(1, rig.World.Globals.Count, "announced run-wide once");
            Assert.IsTrue(rig.World.Globals[0].Contains("Player1") && rig.World.Globals[0].Contains("Player2"));
            Assert.IsFalse(rig.World.Locals.Any(l => l.Contains("Player1") && l.Contains("first")), "the result is not repeated as a local line");
            Assert.AreEqual(0, ProtectedZoneRegistry.Zones.Count);
        }

        [TestMethod]
        public void Resolve_SaysTheChallengesResultNoteAfterTheWinners()
        {
            var rig = new Rig(qualifiers: new uint[] { 1, 2 });
            rig.World.Add(1); rig.World.Add(2);
            var power = rig.Challenges[TymChallengeKind.Power];
            power.Places = _ => new[] { new TymPlace(1, 1) };
            power.ResultNote = "Height counts, or so it says.";

            rig.ToRunning();
            power.NextTick = TymTickResult.Finished;
            rig.Advance(1);

            Assert.AreEqual("Test Your Might (Power): Player1 takes first place. Height counts, or so it says.", rig.World.Globals.Single());
        }

        [TestMethod]
        public void Resolve_WithWinners_AnnouncesTheResultExactlyOnce_AcrossTellsLocalsAndGlobals()
        {
            var rig = new Rig(qualifiers: new uint[] { 1, 2, 3 });
            rig.World.Add(1); rig.World.Add(2); rig.World.Add(3);
            var power = rig.Challenges[TymChallengeKind.Power];
            power.Places = _ => new[] { new TymPlace(1, 1), new TymPlace(2, 2) };

            rig.ToRunning();
            var tellsBefore = rig.World.Tells.Count;
            var localsBefore = rig.World.Locals.Count;
            var globalsBefore = rig.World.Globals.Count;
            power.NextTick = TymTickResult.Finished;
            rig.Advance(1);

            Assert.AreEqual(TymState.Done, rig.Run.State);

            bool IsResult(string l) => l.Contains("takes first place") || l.Contains("takes second place") || l.Contains("you take first place") || l.Contains("you take second place");

            var lines = rig.World.Tells.Skip(tellsBefore).Select(t => t.Line)
                .Concat(rig.World.Locals.Skip(localsBefore))
                .Concat(rig.World.Globals.Skip(globalsBefore))
                .Where(IsResult)
                .ToList();

            Assert.AreEqual(1, lines.Count, "one result line in total, however it is delivered: " + string.Join(" | ", lines));
            Assert.AreEqual(1, rig.World.Globals.Skip(globalsBefore).Count(IsResult), "and it is the global one");
            Assert.AreEqual("Test Your Might (Power): Player1 takes first place, Player2 takes second place.", lines[0]);
        }

        [TestMethod]
        public void Resolve_UsesTheTuningSnapshot_ForProfileAndMultipliers()
        {
            var rig = new Rig(qualifiers: new uint[] { 1, 2 });
            rig.World.Add(1); rig.World.Add(2);
            rig.Tuning.Reward.Profile = "other";
            rig.Tuning.Reward.FirstMultiplier = 1.5;
            rig.Tuning.Reward.SecondMultiplier = 0.5;
            var power = rig.Challenges[TymChallengeKind.Power];
            power.Places = _ => new[] { new TymPlace(2, 1), new TymPlace(1, 2) };

            rig.ToRunning();
            power.NextTick = TymTickResult.Finished;
            rig.Advance(1);

            CollectionAssert.AreEqual(new[] { (2u, "other", 1.5), (1u, "other", 0.5) }, rig.World.Grants);
        }

        [TestMethod]
        public void RewardsFalse_GrantsNothing()
        {
            var rig = new Rig(admin: true, rewards: false, min: 1);
            rig.World.Add(1); rig.World.Add(2);
            var power = rig.Challenges[TymChallengeKind.Power];
            power.Places = _ => new[] { new TymPlace(1, 1), new TymPlace(2, 2) };

            rig.ToRunning();
            power.NextTick = TymTickResult.Finished;
            rig.Advance(1);

            Assert.AreEqual(TymState.Done, rig.Run.State);
            Assert.AreEqual(0, rig.World.Grants.Count);
            Assert.AreEqual(1, rig.World.Globals.Count, "the result is still announced");
        }

        [TestMethod]
        public void Resolve_NoPlaces_AnnouncesNoWinner_GrantsNothing()
        {
            var rig = new Rig(qualifiers: new uint[] { 1, 2 });
            rig.World.Add(1); rig.World.Add(2);
            var power = rig.Challenges[TymChallengeKind.Power];

            rig.ToRunning();
            power.NextTick = TymTickResult.Finished;
            rig.Advance(1);

            Assert.AreEqual(TymState.Done, rig.Run.State);
            Assert.AreEqual(0, rig.World.Grants.Count);
            Assert.AreEqual(1, rig.World.Locals.Count(l => l.Contains("no winner")), "the no-winner line is said once (locally only), not duplicated");
            Assert.AreEqual(0, rig.World.Globals.Count(l => l.Contains("no winner")));
        }

        [TestMethod]
        public void Resolve_NeverPaysANonContestant_WhateverTheRankerReturns_AndRenumbers()
        {
            var rig = new Rig(qualifiers: new uint[] { 1, 2 });
            rig.World.Add(1); rig.World.Add(2); rig.World.Add(9);
            var power = rig.Challenges[TymChallengeKind.Power];
            // A ranker that ignored the eligibility predicate: the non-contestant first, a contestant second.
            power.Places = _ => new[] { new TymPlace(9, 1), new TymPlace(1, 2) };

            rig.ToRunning();
            power.NextTick = TymTickResult.Finished;
            rig.Advance(1);

            CollectionAssert.AreEqual(new[] { (1u, "standard", 2.0) }, rig.World.Grants.Select(g => (g.Guid, g.Profile, g.Multiplier)).ToArray(),
                "dropping the first renumbers: the survivor is FIRST and earns the first-place crate");
        }

        private static IReadOnlyList<TymPlace> RankThreePower(TymContext ctx, Func<uint, bool> online) =>
            TymRanking.RankPower(new[] { new PowerScore(1, 500, 5, 0), new PowerScore(2, 300, 6, 1), new PowerScore(3, 100, 7, 2) }, online);

        [TestMethod]
        public void LeftContestant_NeverPlaces_PlaceDropsToNext()
        {
            var rig = new Rig(qualifiers: new uint[] { 1, 2, 3 });
            rig.World.Add(1); rig.World.Add(2); rig.World.Add(3);
            var power = rig.Challenges[TymChallengeKind.Power];
            power.RankWith = RankThreePower;

            rig.ToRunning();

            // Player 1 has the top damage, then recalls away for longer than the grace.
            rig.World.Players[1].Location = FakeTymWorld.At((float)(Radius + rig.Tuning.ZoneExtraRadius) + 5f);
            rig.Advance(rig.Tuning.LeaveGraceSeconds + 2);
            Assert.IsTrue(power.LastContext.Left.Contains(1));

            power.NextTick = TymTickResult.Finished;
            rig.Advance(1);

            CollectionAssert.AreEqual(new[] { (2u, "standard", 2.0), (3u, "standard", 1.0) },
                rig.World.Grants.Select(g => (g.Guid, g.Profile, g.Multiplier)).ToArray(),
                "the leaver gets nothing; 2nd is promoted to the 2-roll crate and 3rd takes the 1-roll one");
        }

        [TestMethod]
        public void NobodyLeft_RealRanker_PaysTheTopTwo()
        {
            var rig = new Rig(qualifiers: new uint[] { 1, 2, 3 });
            rig.World.Add(1); rig.World.Add(2); rig.World.Add(3);
            var power = rig.Challenges[TymChallengeKind.Power];
            power.RankWith = RankThreePower;

            rig.ToRunning();
            power.NextTick = TymTickResult.Finished;
            rig.Advance(1);

            CollectionAssert.AreEqual(new[] { (1u, "standard", 2.0), (2u, "standard", 1.0) },
                rig.World.Grants.Select(g => (g.Guid, g.Profile, g.Multiplier)).ToArray());
        }

        [TestMethod]
        public void Defense_DepartedContestantStillPlaces_ButNeverAnOfflineOne()
        {
            // Defense places eliminated players by when they went out, so a player who walked off (Left) before the end can still place.
            var rig = new Rig(kinds: new[] { TymChallengeKind.Defense }, qualifiers: new uint[] { 1, 2, 3 });
            rig.World.Add(1); rig.World.Add(2); rig.World.Add(3);
            var defense = rig.Challenges[TymChallengeKind.Defense];
            defense.RankWith = (ctx, online) => new uint[] { 1, 2, 3 }.Where(online).Take(2).Select((g, i) => new TymPlace(g, i + 1)).ToList();

            rig.ToRunning();
            rig.World.Players[1].Location = FakeTymWorld.At((float)(Radius + rig.Tuning.ZoneExtraRadius) + 5f);
            rig.Advance(rig.Tuning.LeaveGraceSeconds + 2);
            Assert.IsTrue(defense.LastContext.Left.Contains(1));

            defense.NextTick = TymTickResult.Finished;
            rig.Advance(1);

            CollectionAssert.AreEqual(new[] { (1u, "standard", 2.0), (2u, "standard", 1.0) },
                rig.World.Grants.Select(g => (g.Guid, g.Profile, g.Multiplier)).ToArray());
        }

        [TestMethod]
        public void AnchorLoaded_IsAskedWithTheContestId_OnceBound()
        {
            var rig = new Rig(qualifiers: new uint[] { 1, 2 });
            rig.World.Add(1); rig.World.Add(2);
            rig.ToRunning();
            rig.Advance(1);

            Assert.AreEqual(rig.Run.ContestId, rig.World.AnchorLoadedIds.Last(), "so the live world can compare against the landblock captured at Bind");
        }

        [TestMethod]
        public void Resolve_PaysOnce_EvenIfTickedAgain()
        {
            var rig = new Rig(qualifiers: new uint[] { 1, 2 });
            rig.World.Add(1); rig.World.Add(2);
            var power = rig.Challenges[TymChallengeKind.Power];
            power.Places = _ => new[] { new TymPlace(1, 1) };

            rig.ToRunning();
            power.NextTick = TymTickResult.Finished;
            rig.Advance(5);

            Assert.AreEqual(1, rig.World.Grants.Count);
            Assert.AreEqual(1, power.RankCalls);
            Assert.AreEqual(1, power.CleanupCalls);
        }

        [TestMethod]
        public void HardCap_ResolvesAChallengeThatNeverFinishes_AtTheTunedDurationPlusSlack()
        {
            var rig = new Rig(qualifiers: new uint[] { 1, 2 });
            rig.World.Add(1); rig.World.Add(2);
            rig.ToRunning();
            var cap = TymRun.HardCapSeconds(TymChallengeKind.Power, rig.Tuning);

            Assert.AreEqual(rig.Tuning.Power.DurationSeconds + TymRun.HardCapSlackSeconds, cap, "from tuning");

            rig.Advance(cap - 1);
            Assert.AreEqual(TymState.Running, rig.Run.State, "not before the cap");

            rig.Advance(1);
            Assert.AreEqual(TymState.Done, rig.Run.State, "at the cap");
        }

        [TestMethod]
        public void EveryoneGone_ResolvesWithoutWaitingForTheCap()
        {
            var rig = new Rig(qualifiers: new uint[] { 1, 2 });
            rig.World.Add(1); rig.World.Add(2);
            rig.ToRunning();

            rig.World.Players[1].Online = false;
            rig.World.Players[2].Online = false;
            rig.Advance(rig.Tuning.LeaveGraceSeconds + 2);

            Assert.AreEqual(TymState.Done, rig.Run.State);
            Assert.AreEqual(0, rig.World.Grants.Count);
        }

        // ---- the leave rule --------------------------------------------------------------------------------------------------

        [TestMethod]
        public void LeftForMoreThanGrace_IsLeft()
        {
            var rig = new Rig(qualifiers: new uint[] { 1, 2 });
            rig.World.Add(1); rig.World.Add(2);
            rig.ToRunning();
            var ctx = rig.Challenges[TymChallengeKind.Power].LastContext;

            rig.World.Players[1].Location = FakeTymWorld.At((float)(Radius + rig.Tuning.ZoneExtraRadius) + 1f);
            rig.Tick();
            var since = rig.World.Clock;

            rig.World.Clock = since + rig.Tuning.LeaveGraceSeconds;
            rig.Tick();
            Assert.IsFalse(ctx.Left.Contains(1), "exactly the grace is not yet more than the grace");

            rig.World.Clock = since + rig.Tuning.LeaveGraceSeconds + 0.5;
            rig.Tick();

            Assert.IsTrue(ctx.Left.Contains(1), "away for more than the grace");
            Assert.IsFalse(ctx.IsActiveContestant(1), "a leaver never scores");
            Assert.IsTrue(ctx.IsActiveContestant(2), "the one who stayed is untouched");
        }

        [TestMethod]
        public void BackInsideWithinGrace_ClearsTheClock()
        {
            var rig = new Rig(qualifiers: new uint[] { 1, 2 });
            rig.World.Add(1); rig.World.Add(2);
            rig.ToRunning();
            var ctx = rig.Challenges[TymChallengeKind.Power].LastContext;
            var far = FakeTymWorld.At((float)(Radius + rig.Tuning.ZoneExtraRadius) + 1f);

            rig.World.Players[1].Location = far;
            rig.Tick();
            rig.Advance(rig.Tuning.LeaveGraceSeconds - 3);
            rig.World.Players[1].Location = FakeTymWorld.At(1);
            rig.Advance(1);
            rig.World.Players[1].Location = far;
            rig.Advance(rig.Tuning.LeaveGraceSeconds - 1);

            Assert.IsFalse(ctx.Left.Contains(1), "the second excursion started its own clock");
        }

        [TestMethod]
        public void OfflineAndDifferentInstance_CountAsAway()
        {
            var rig = new Rig(qualifiers: new uint[] { 1, 2, 3 });
            rig.World.Add(1); rig.World.Add(2); rig.World.Add(3);
            rig.ToRunning();
            var ctx = rig.Challenges[TymChallengeKind.Power].LastContext;

            rig.World.Players[1].Online = false;
            rig.World.Players[2].Location = FakeTymWorld.At(0, 0, 0, instance: 9);
            rig.Advance(rig.Tuning.LeaveGraceSeconds + 2);

            Assert.IsTrue(ctx.Left.Contains(1), "offline");
            Assert.IsTrue(ctx.Left.Contains(2), "a different instance");
            Assert.IsFalse(ctx.Left.Contains(3));
        }

        [TestMethod]
        public void HeightAboveTheAnchor_IsNotAway()
        {
            var rig = new Rig(qualifiers: new uint[] { 1, 2 });
            rig.World.Add(1); rig.World.Add(2);
            rig.ToRunning();
            var ctx = rig.Challenges[TymChallengeKind.Power].LastContext;

            rig.World.Players[1].Location = FakeTymWorld.At(2, 2, up: 150);
            rig.Advance(rig.Tuning.LeaveGraceSeconds * 3);

            Assert.IsFalse(ctx.Left.Contains(1), "the leave rule is on the ground plane, so the top of the Jump course never counts as leaving");
        }

        // ---- misc ------------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void IsValid_IsTrueOnlyForThisRunWhileItCanStillChangeTheWorld()
        {
            var rig = new Rig(qualifiers: new uint[] { 1, 2 });
            rig.World.Add(1); rig.World.Add(2);
            var id = rig.Run.ContestId;

            Assert.IsTrue(rig.Run.IsValid(id));
            Assert.IsFalse(rig.Run.IsValid(id + 1000));

            rig.ToRunning();
            Assert.IsTrue(rig.Run.IsValid(id));

            rig.Run.Cancel("x");
            Assert.IsFalse(rig.Run.IsValid(id));
        }

        [TestMethod]
        public void ContestIds_AreUnique()
        {
            var a = new Rig(qualifiers: new uint[] { 1 });
            var b = new Rig(qualifiers: new uint[] { 1 });

            Assert.AreNotEqual(a.Run.ContestId, b.Run.ContestId);
        }
    }
}
