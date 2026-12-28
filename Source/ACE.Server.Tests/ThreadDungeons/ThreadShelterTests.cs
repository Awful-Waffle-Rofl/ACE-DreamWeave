using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Server.Managers;
using ACE.Server.ThreadDungeons;
using ACE.Server.ThreadDungeons.Defs;
using ACE.Server.WorldEvents;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.ThreadDungeons
{
    /// <summary>
    /// The Thread half of the World Event shelter: a sheltered run is not expired (ThreadDungeonManager.ShouldEnd) and its copy is not
    /// idled out (ThreadDungeonRun.ResolveUnloadInterval), the shelter's close credits the run with the time it was sheltered (once), the
    /// warning ladder counts to the close, and the shelter covers a run whose owner or any roster member is in its audience.
    ///
    /// <para/>
    /// The shelter is process-static and its max and return windows come from PropertyManager, so every test starts and ends with the
    /// shelter forgotten and the shipped defaults seeded for the keys it reads.
    /// </summary>
    [TestClass]
    public class ThreadShelterTests
    {
        private const uint Owner = 0x50000010u;
        private const uint MemberA = 0x50000020u;
        private const uint MemberB = 0x50000030u;
        private const uint Stranger = 0x50000999u;

        private static readonly DateTime T = new DateTime(2026, 12, 9, 18, 0, 0, DateTimeKind.Utc);

        [ClassInitialize]
        public static void ClassInit(TestContext _) => DefaultPropertyManager.LoadDefaultProperties();

        [TestInitialize]
        public void Setup() => SeedDefaults();

        [TestCleanup]
        public void Cleanup()
        {
            WorldEventShelter.ResetForTests();
            SeedDefaults();
        }

        private static void SeedDefaults()
        {
            WorldEventShelter.ResetForTests();
            PropertyManager.ModifyBool("world_events_shelter_enabled", DefaultPropertyManager.DefaultBooleanProperties["world_events_shelter_enabled"].Item);
            PropertyManager.ModifyLong("world_events_shelter_return_minutes", DefaultPropertyManager.DefaultLongProperties["world_events_shelter_return_minutes"].Item);
            PropertyManager.ModifyLong("world_events_shelter_max_minutes", DefaultPropertyManager.DefaultLongProperties["world_events_shelter_max_minutes"].Item);
        }

        private static TimeSpan M(double minutes) => TimeSpan.FromMinutes(minutes);

        private static ThreadDungeonRun NewRun(DateTime started)
        {
            var spec = new DungeonGemSpec("filos_doom", 100, 6, "any", 1, new (string, double)[0], 0, 0);
            var dungeon = new DungeonEntryDef { Id = "filos_doom", Name = "Filos's Doom", Landblock = 0x0150, ExitPortalWcid = 1003601 };
            return new ThreadDungeonRun(0x80001234u, Owner, "Tester", 7, 0x80000099u, spec, dungeon, started, M(180));
        }

        private static ThreadDungeonRun NewGroupRun(DateTime started, params uint[] others)
        {
            var seats = new List<RosterSeat> { new RosterSeat(Owner, "Owner", 7, 150) };
            seats.AddRange(others.Select(g => new RosterSeat(g, $"P{g:X}", 8, 120)));

            var group = GroupScaling.Compute(seats.Count, GroupScaling.DefaultEffortPerMember, GroupScaling.DefaultCountShare, GroupScaling.DefaultGroupMaxMonsters,
                GroupScaling.DefaultDamageRatingPerMember, GroupScaling.DefaultDamageRatingCap, GroupScaling.DefaultRewardBonusPerMember,
                GroupScaling.DefaultRewardBonusCap, 2.7);

            var spec = new DungeonGemSpec("filos_doom", 200, 6, "any", 1, new (string, double)[0], 0, 0);
            var dungeon = new DungeonEntryDef { Id = "filos_doom", Name = "Filos Doom", Landblock = 0x0150, ExitPortalWcid = 1003601 };
            return new ThreadDungeonRun(0x80001235u, seats, 0x80000099u, spec, dungeon, started, M(180), group);
        }

        // ================= ShouldEnd =================

        private static bool End(ThreadDungeonRunState state, bool sheltered, DateTime now, DateTime expires, out string why, bool landblockPresent = true,
            bool playerPresent = false, double sinceClearedMinutes = 0)
            => ThreadDungeonManager.ShouldEnd(state, landblockPresent, createCompleted: true, createFaulted: false, playerEverObserved: true, playerPresent: playerPresent,
                lootHeld: false, pvpHeld: false, sheltered: sheltered, sinceStart: M(40), sinceCleared: M(sinceClearedMinutes), now: now, expiresUtc: expires, out why);

        [TestMethod]
        public void AShelteredRunPastItsExpiry_IsKept()
        {
            var expires = T.AddMinutes(-1);

            Assert.IsTrue(End(ThreadDungeonRunState.Active, sheltered: false, T, expires, out var why), "fixture: unsheltered, it expires");
            Assert.AreEqual(DungeonRunTelemetry.EndReasons.Expired, why);

            Assert.IsFalse(End(ThreadDungeonRunState.Active, sheltered: true, T, expires, out why), "sheltered, the TTL is skipped");
            Assert.IsNull(why);
        }

        [TestMethod]
        public void AShelteredRun_EndsAtItsExpiryPlusTheCredit_OnceTheShelterIsGone()
        {
            var run = NewRun(T.AddMinutes(-30));                     // original expiry: T+150
            Assert.IsTrue(run.TryApplyShelterCredit(1, M(55)));       // credited when the shelter closed

            var effective = run.EffectiveExpiresUtc;
            Assert.AreEqual(run.ExpiresUtc.AddMinutes(55), effective);

            Assert.IsFalse(End(ThreadDungeonRunState.Active, sheltered: false, run.ExpiresUtc.AddMinutes(1), effective, out _), "past the ORIGINAL expiry but inside the credit: kept");
            Assert.IsFalse(End(ThreadDungeonRunState.Active, sheltered: false, effective.AddSeconds(-1), effective, out _));
            Assert.IsTrue(End(ThreadDungeonRunState.Active, sheltered: false, effective, effective, out var why), "ends at expiry + credit");
            Assert.AreEqual(DungeonRunTelemetry.EndReasons.Expired, why);
        }

        [TestMethod]
        public void AShelteredClearedAndEmptyRun_IsNotReaped()
        {
            Assert.IsTrue(End(ThreadDungeonRunState.Cleared, sheltered: false, T, T.AddHours(1), out var why, sinceClearedMinutes: 5), "fixture: unsheltered, a cleared empty copy is reaped");
            Assert.AreEqual(DungeonRunTelemetry.EndReasons.ClearedAndEmpty, why);

            Assert.IsFalse(End(ThreadDungeonRunState.Cleared, sheltered: true, T, T.AddHours(1), out why, sinceClearedMinutes: 5));
            Assert.IsNull(why);
        }

        [TestMethod]
        public void TheShelter_DoesNotKeepARunWhoseCopyIsGone()
        {
            Assert.IsTrue(End(ThreadDungeonRunState.Active, sheltered: true, T, T.AddHours(1), out var why, landblockPresent: false));
            Assert.AreEqual(DungeonRunTelemetry.EndReasons.LandblockUnloaded, why, "the shelter holds the copy loaded; one that is gone is gone");
        }

        [TestMethod]
        public void Unsheltered_TheNewOverloadIsTheOldDecision_ForEveryState()
        {
            foreach (ThreadDungeonRunState state in Enum.GetValues(typeof(ThreadDungeonRunState)))
            {
                foreach (var expires in new[] { T.AddMinutes(-1), T.AddHours(3) })
                {
                    foreach (var present in new[] { true, false })
                    {
                        var oldForm = ThreadDungeonManager.ShouldEnd(state, present, true, false, true, false, false, false, M(40), M(5), T, expires, out var oldWhy);
                        var newForm = ThreadDungeonManager.ShouldEnd(state, present, true, false, true, false, false, false, sheltered: false, M(40), M(5), T, expires, out var newWhy);

                        Assert.AreEqual(oldForm, newForm, $"{state} present={present}");
                        Assert.AreEqual(oldWhy, newWhy, $"{state} present={present}");
                    }
                }
            }
        }

        // ================= ResolveUnloadInterval =================

        [DataTestMethod]
        // state, grace, lootHeld, lootHold, pvpHeld, pvpHold, shelterHeld, shelterHold, expected minutes (-1 = null)
        [DataRow(ThreadDungeonRunState.Active, 10, false, 0, false, 0, false, 0, 10, DisplayName = "Active, no shelter: the grace")]
        [DataRow(ThreadDungeonRunState.Active, 10, false, 0, false, 0, true, 245, 245, DisplayName = "Active, sheltered: the shelter's window, not the grace")]
        [DataRow(ThreadDungeonRunState.Starting, 10, false, 0, false, 0, true, 245, 245, DisplayName = "Starting, sheltered: the window")]
        [DataRow(ThreadDungeonRunState.Cleared, 10, false, 0, false, 0, false, 0, -1, DisplayName = "Cleared, nothing held: the landblock default")]
        [DataRow(ThreadDungeonRunState.Cleared, 10, false, 0, false, 0, true, 245, 245, DisplayName = "Cleared, sheltered: the window")]
        [DataRow(ThreadDungeonRunState.Cleared, 10, true, 45, true, 30, true, 245, 245, DisplayName = "the shelter longer than the loot and PvP holds: the shelter")]
        [DataRow(ThreadDungeonRunState.Cleared, 10, true, 400, false, 0, true, 245, 400, DisplayName = "a longer loot hold still wins")]
        [DataRow(ThreadDungeonRunState.Active, 10, false, 0, false, 0, true, 0, 10, DisplayName = "a zero shelter window is no hold")]
        [DataRow(ThreadDungeonRunState.Active, 10, false, 0, false, 0, true, 1, 10, DisplayName = "a short shelter window below the grace changes nothing")]
        [DataRow(ThreadDungeonRunState.Cleared, 10, false, 0, false, 0, true, 1, 5, DisplayName = "a short shelter window is raised to the floor")]
        [DataRow(ThreadDungeonRunState.Ended, 10, true, 45, true, 30, true, 245, -1, DisplayName = "Ended: never held")]
        public void ResolveUnloadInterval_FoldsTheShelterIn(ThreadDungeonRunState state, int grace, bool lootHeld, int lootHold, bool pvpHeld, int pvpHold, bool shelterHeld, int shelterHold, int expected)
        {
            Assert.AreEqual(5, (int)ThreadDungeonRun.EmptyWindowFloor.TotalMinutes, "fixture: the floor the table assumes");

            var window = ThreadDungeonRun.ResolveUnloadInterval(state, M(grace), lootHeld, M(lootHold), pvpHeld, M(pvpHold), shelterHeld, M(shelterHold));

            if (expected < 0)
                Assert.IsNull(window);
            else
                Assert.AreEqual(M(expected), window);
        }

        [TestMethod]
        public void TheSixArgumentForm_IsTheEightArgumentFormWithoutAShelter()
        {
            foreach (ThreadDungeonRunState state in Enum.GetValues(typeof(ThreadDungeonRunState)))
            {
                foreach (var loot in new[] { false, true })
                {
                    foreach (var pvp in new[] { false, true })
                    {
                        Assert.AreEqual(ThreadDungeonRun.ResolveUnloadInterval(state, M(10), loot, M(20), pvp, M(30), false, TimeSpan.Zero),
                            ThreadDungeonRun.ResolveUnloadInterval(state, M(10), loot, M(20), pvp, M(30)), $"{state} loot={loot} pvp={pvp}");
                    }
                }
            }
        }

        [TestMethod]
        public void TheHeartbeatOverride_ReadsTheShelterTheTickStored()
        {
            var run = NewRun(T);
            run.EmptyGrace = M(10);

            Assert.IsNull(run.ShelterHeldWindow);
            Assert.AreEqual(M(10), run.UnloadIntervalOverride);

            run.SetShelterHeld(M(245), T.AddMinutes(135));
            Assert.IsTrue(run.IsShelterHeld);
            Assert.AreEqual(M(245), run.UnloadIntervalOverride, "the copy is held while the shelter stands");
            Assert.AreEqual(T.AddMinutes(135), run.ShelterCloseUtc);

            run.SetShelterHeld(null, null);
            Assert.IsFalse(run.IsShelterHeld);
            Assert.AreEqual(M(10), run.UnloadIntervalOverride, "back on the ordinary grace when the shelter closes (a copy idle past it may unload at once)");
            Assert.IsNull(run.ShelterCloseUtc);
        }

        // ================= the credit =================

        [TestMethod]
        public void TheCredit_IsAppliedOnce_PerShelter()
        {
            var run = NewRun(T);

            Assert.IsTrue(run.TryApplyShelterCredit(100, M(55)));
            Assert.IsFalse(run.TryApplyShelterCredit(100, M(55)), "the same shelter again changes nothing");
            Assert.AreEqual(M(55), run.ShelterCredit);

            Assert.IsFalse(run.TryApplyShelterCredit(90, M(10)), "an older shelter is not taken");
            Assert.IsTrue(run.TryApplyShelterCredit(200, M(20)), "a later shelter adds");
            Assert.AreEqual(M(75), run.ShelterCredit);

            Assert.IsFalse(run.TryApplyShelterCredit(0, M(5)), "no shelter id, no credit");
            Assert.AreEqual(T.AddMinutes(180 + 75), run.EffectiveExpiresUtc);
            Assert.AreEqual(T.AddMinutes(180), run.ExpiresUtc, "ExpiresUtc itself stays write-once");
        }

        [TestMethod]
        public void IsExpired_ReadsTheEffectiveExpiry()
        {
            var run = NewRun(T);
            run.TryApplyShelterCredit(1, M(60));

            Assert.IsFalse(run.IsExpired(T.AddMinutes(181)), "past the original, inside the credit");
            Assert.IsTrue(run.IsExpired(T.AddMinutes(240)));
        }

        private static void OpenShelter(HashSet<uint> audience, DateTime open, DateTime? done = null, uint runId = 1)
        {
            WorldEventShelter.Open(open, audience, runId, "the test anchor");

            if (done.HasValue)
                Assert.IsTrue(WorldEventShelter.MarkOver(done.Value, runId, out _));
        }

        [TestMethod]
        public void ThreadCredit_IsTheOverlap_AfterTheClose_AndZeroBefore()
        {
            OpenShelter(null, T, done: T.AddMinutes(40));           // closes T+55

            var roster = new[] { MemberA };

            Assert.AreEqual(TimeSpan.Zero, WorldEventShelter.ThreadCredit(Owner, roster, T.AddMinutes(-30), T.AddMinutes(54), out var id), "still returning: nothing yet");
            Assert.AreEqual(0L, id);

            Assert.AreEqual(M(55), WorldEventShelter.ThreadCredit(Owner, roster, T.AddMinutes(-30), T.AddMinutes(56), out id), "a run alive the whole shelter");
            Assert.AreEqual(T.Ticks, id, "the shelter's identity is its open instant");

            Assert.AreEqual(M(45), WorldEventShelter.ThreadCredit(Owner, roster, T.AddMinutes(10), T.AddMinutes(90), out _), "a run that started inside it");
            Assert.AreEqual(M(55), WorldEventShelter.ThreadCredit(Owner, roster, T.AddMinutes(-30), T.AddMinutes(600), out _), "asked much later: still just the shelter");
        }

        [TestMethod]
        public void ThreadCredit_IsBoundedByTheCap_WhenTheEventNeverEnds()
        {
            OpenShelter(null, T);                                    // no Done: closes at the 120 minute cap

            Assert.AreEqual(M(120), WorldEventShelter.ThreadCredit(Owner, null, T.AddMinutes(-10), T.AddMinutes(130), out _));
        }

        [TestMethod]
        public void ARunThatStartedAfterTheClose_GetsNoShelterIdAndNoCredit()
        {
            OpenShelter(null, T, done: T.AddMinutes(40));           // closes T+55

            var credit = WorldEventShelter.ThreadCredit(Owner, null, T.AddMinutes(70), T.AddMinutes(90), out var id);

            Assert.AreEqual(TimeSpan.Zero, credit);
            Assert.AreEqual(0L, id, "no overlap: nothing to latch");

            var run = NewRun(T.AddMinutes(70));
            Assert.IsFalse(ThreadDungeonManager.ApplyShelter(run, T.AddMinutes(90)));
            Assert.AreEqual(TimeSpan.Zero, run.ShelterCredit);
            Assert.IsFalse(run.TryApplyShelterCredit(0, M(5)), "id 0 is never a credit");
        }

        [TestMethod]
        public void ThePendingCredit_IsSettledBeforeANewShelterReplacesTheClosedOne()
        {
            var run = NewRun(T.AddMinutes(-30));
            var saved = WorldEventShelter.ThreadRunSource;
            WorldEventShelter.ThreadRunSource = () => new[] { run };

            try
            {
                OpenShelter(null, T, done: T.AddMinutes(40));       // shelter A closes at T+55; the run's tick never saw it

                var second = T.AddMinutes(100);
                var a = WorldEventShelter.Current;
                WorldEventShelter.ApplyPendingCredits(a, second);   // what the next Announced does before it opens shelter B

                Assert.AreEqual(M(55), run.ShelterCredit, "shelter A's credit was taken, not lost");

                WorldEventShelter.Open(second, null, 2, "second");
                Assert.AreNotSame(a, WorldEventShelter.Current);

                WorldEventShelter.ApplyPendingCredits(a, second.AddSeconds(1));
                Assert.AreEqual(M(55), run.ShelterCredit, "settling twice credits once");
            }
            finally
            {
                WorldEventShelter.ThreadRunSource = saved;
            }
        }

        [TestMethod]
        public void TheAnnouncedHandler_SettlesTheClosedShelterBeforeOpeningTheNext()
        {
            var src = PooledLootSourceText.Read("Source/ACE.Server/WorldEvents/WorldEventShelter.Messages.cs");
            var announced = src.IndexOf("ApplyPendingCredits(previous, now);", StringComparison.Ordinal);
            var open = src.IndexOf("var window = Open(now,", StringComparison.Ordinal);

            Assert.IsTrue(announced > 0 && open > announced, "the closed shelter's credit is settled first");
        }

        [TestMethod]
        public void ThePeddlerShopCap_FollowsTheCredit()
        {
            var run = NewRun(T.AddMinutes(-30));
            var before = ThreadPeddlerVendor.ExpiryCapUnix(run);

            Assert.IsTrue(run.TryApplyShelterCredit(1, M(55)));

            Assert.AreEqual(before + M(55).TotalSeconds, ThreadPeddlerVendor.ExpiryCapUnix(run), 0.001, "a run sheltered past its original expiry still opens a shop");
        }

        [TestMethod]
        public void ThePeddlerShopCap_IncludesTheCreditAnOpenShelterHasEarnedSoFar()
        {
            var run = NewRun(T.AddMinutes(-30));
            OpenShelter(null, T, done: T.AddMinutes(40));            // closes T+55

            double Unix(DateTime d) => (d - DateTime.UnixEpoch).TotalSeconds;

            var rawCap = Unix(run.ExpiresUtc) - ThreadPeddlerVendor.ExpiryMarginSeconds;

            Assert.AreEqual(rawCap, ThreadPeddlerVendor.ExpiryCapUnix(run, Unix(T.AddMinutes(-5))), 0.001, "before the shelter: the plain cap");
            Assert.AreEqual(rawCap + M(20).TotalSeconds, ThreadPeddlerVendor.ExpiryCapUnix(run, Unix(T.AddMinutes(20))), 0.001, "20 minutes in: the credit earned so far is already in the cap");

            // positive control: the same run after the tick took the credit at the close does not count it twice
            ThreadDungeonManager.ApplyShelter(run, T.AddMinutes(56));
            Assert.AreEqual(rawCap + M(55).TotalSeconds, ThreadPeddlerVendor.ExpiryCapUnix(run, Unix(T.AddMinutes(56))), 0.001);
        }

        [TestMethod]
        public void TheDisplayedExpiry_MovesWhileTheShelterIsOpen_AndMatchesTheCreditAfterTheClose()
        {
            var run = NewRun(T.AddMinutes(-30));
            OpenShelter(null, T, done: T.AddMinutes(40));            // closes T+55

            Assert.AreEqual(run.ExpiresUtc, run.EffectiveExpiresUtc);
            Assert.AreEqual(run.ExpiresUtc.AddMinutes(20), run.DisplayExpiresUtc(T.AddMinutes(20)), "20 minutes into the shelter: 20 minutes added already");
            Assert.AreEqual(run.ExpiresUtc, run.DisplayExpiresUtc(T.AddMinutes(-5)), "before it opened: the plain expiry");

            ThreadDungeonManager.ApplyShelter(run, T.AddMinutes(56));
            Assert.AreEqual(run.EffectiveExpiresUtc, run.DisplayExpiresUtc(T.AddMinutes(56)), "after the close the credit is in the effective expiry and nothing is added twice");
            Assert.AreEqual(run.ExpiresUtc.AddMinutes(55), run.DisplayExpiresUtc(T.AddMinutes(56)));
        }

        // ================= consumer pins: Tick, not just the pure helpers =================

        private const string ManagerPath = "Source/ACE.Server/ThreadDungeons/ThreadDungeonManager.cs";

        [TestMethod]
        public void Tick_AppliesTheShelter_BeforeTheReapDecision_AndPassesItAsTheShelteredArgument()
        {
            var tick = PooledLootSourceText.MethodBody(PooledLootSourceText.Read(ManagerPath), "public static void Tick()");

            var apply = tick.IndexOf("var sheltered = ApplyShelter(run, now);", StringComparison.Ordinal);
            var shouldEnd = tick.IndexOf("ShouldEnd(state, !RunGroupGone(", StringComparison.Ordinal);
            var arg = tick.IndexOf("pvpHeldWindow.HasValue, sheltered: sheltered, now - run.StartedUtc, sinceCleared, now, run.EffectiveExpiresUtc, out var why)", StringComparison.Ordinal);
            var window = tick.IndexOf("shelterWindow.HasValue, shelterWindow ?? TimeSpan.Zero)", StringComparison.Ordinal);

            Assert.IsTrue(apply > 0, "Tick calls ApplyShelter");
            Assert.IsTrue(shouldEnd > apply, "before the reap decision");
            Assert.IsTrue(arg > shouldEnd, "the result is the named sheltered argument, and the expiry is the EFFECTIVE one");
            Assert.IsTrue(window > 0, "and the same shelter reaches the idle window");
        }

        // ================= who is covered =================

        [TestMethod]
        public void ARunIsCovered_WhenItsOwnerOrAnyRosterMemberIsInTheAudience()
        {
            OpenShelter(new HashSet<uint> { MemberB }, T);

            var now = T.AddMinutes(10);
            var grace = M(10);

            Assert.IsNull(WorldEventShelter.ThreadHold(Owner, new[] { MemberA }, grace, now), "neither the owner nor anyone on the roster is in the audience");
            Assert.IsNotNull(WorldEventShelter.ThreadHold(Owner, new[] { MemberA, MemberB }, grace, now), "a roster member is");
            Assert.IsNotNull(WorldEventShelter.ThreadHold(MemberB, new uint[0], grace, now), "the owner is");
            Assert.IsNull(WorldEventShelter.ThreadHold(Stranger, null, grace, now));
        }

        [TestMethod]
        public void AGroupRun_IsCoveredThroughItsRoster()
        {
            OpenShelter(new HashSet<uint> { MemberB }, T);

            var run = NewGroupRun(T, MemberA, MemberB);
            var window = WorldEventShelter.Current;

            Assert.IsTrue(WorldEventShelter.CoversRun(window, run), "MemberB is on the roster");
            Assert.IsFalse(WorldEventShelter.CoversRun(window, NewGroupRun(T, MemberA)));
            Assert.IsFalse(WorldEventShelter.CoversRun(window, NewRun(T)), "a solo run of a character outside the audience");

            run.MarkEnded("test");
            Assert.IsFalse(WorldEventShelter.CoversRun(window, run), "an ended run is not covered");
        }

        [TestMethod]
        public void ThreadHold_IsTheGracePlusTheLongestTheShelterCanStand_AndItsClose()
        {
            OpenShelter(null, T);                                    // returns 15, cap 120

            var hold = WorldEventShelter.ThreadHold(Owner, null, M(10), T.AddMinutes(30));

            Assert.IsNotNull(hold);
            Assert.AreEqual(M(10 + 120 + 15), hold.Value.Hold, "the grace, the cap and the return window: an idle clock that stopped before the shelter opened never reaches it");
            Assert.AreEqual(T.AddMinutes(120), hold.Value.CloseUtc, "no Done yet: the close is the cap");

            Assert.IsNull(WorldEventShelter.ThreadHold(Owner, null, M(10), T.AddMinutes(121)), "closed");
            Assert.IsNull(WorldEventShelter.ThreadHold(Owner, null, M(10), T.AddMinutes(-1)), "not yet open");
        }

        // ================= the warning ladder =================

        [TestMethod]
        public void GraceRemaining_CountsToTheShelterClose_WhileItIsOpenOrReturning()
        {
            var lastActive = T;                                       // idle since T
            var close = T.AddMinutes(90);

            // unsheltered: the idle deadline (10 min) is what counts
            Assert.AreEqual(M(7), ThreadDungeonRun.GraceRemaining(lastActive, M(10), T.AddHours(3), T.AddMinutes(3)));

            // sheltered: neither the idle deadline nor the expiry counts, only the close
            Assert.AreEqual(M(87), ThreadDungeonRun.GraceRemaining(lastActive, M(10), T.AddMinutes(5), T.AddMinutes(3), close));
            Assert.AreEqual(M(2), ThreadDungeonRun.GraceRemaining(lastActive, M(10), T.AddHours(3), close.AddMinutes(-2), close));
        }

        [TestMethod]
        public void TheLadder_CountsDownToTheClose_OneWarningPerThreshold()
        {
            var close = T.AddMinutes(90);
            var fired = 0;
            var sent = new List<string>();

            foreach (var secondsBefore in new[] { 4000, 600, 299, 200, 119, 100, 59, 31, 29, 5 })
            {
                var remaining = ThreadDungeonRun.GraceRemaining(T, M(10), T.AddHours(3), close.AddSeconds(-secondsBefore), close);

                if (ThreadDungeonRun.GraceWarningDue(remaining, fired, out var next))
                    sent.Add(ThreadDungeonRun.FormatRemaining(remaining));

                fired = next;
            }

            CollectionAssert.AreEqual(new[] { "4 minutes", "1 minute", "59 seconds", "29 seconds" }, sent);
        }

        // ================= the manager's per-tick answer =================

        [TestMethod]
        public void TheManagersTick_CreditsOnceAfterTheClose_AndHoldsWhileOpen()
        {
            var run = NewRun(T.AddMinutes(-30));
            OpenShelter(null, T, done: T.AddMinutes(40));            // closes T+55

            var during = T.AddMinutes(20);
            var sheltered = ThreadDungeonManager.ApplyShelter(run, during);
            Assert.IsTrue(sheltered, "open: the run is sheltered");
            Assert.IsTrue(run.IsShelterHeld);
            Assert.AreEqual(TimeSpan.Zero, run.ShelterCredit, "the credit is given when the shelter closes, not before");
            Assert.AreEqual(T.AddMinutes(55), run.ShelterCloseUtc);

            var after = T.AddMinutes(56);
            Assert.IsFalse(ThreadDungeonManager.ApplyShelter(run, after), "closed: no longer sheltered");
            Assert.IsFalse(run.IsShelterHeld);
            Assert.AreEqual(M(55), run.ShelterCredit);

            ThreadDungeonManager.ApplyShelter(run, after.AddMinutes(1));
            ThreadDungeonManager.ApplyShelter(run, after.AddMinutes(2));
            Assert.AreEqual(M(55), run.ShelterCredit, "ticking every second after the close credits it once");
        }

        [TestMethod]
        public void TheManagersTick_LeavesARunTheAudienceDoesNotCover_Alone()
        {
            var run = NewRun(T.AddMinutes(-30));
            OpenShelter(new HashSet<uint> { Stranger }, T, done: T.AddMinutes(40));

            Assert.IsFalse(ThreadDungeonManager.ApplyShelter(run, T.AddMinutes(20)));
            Assert.IsFalse(ThreadDungeonManager.ApplyShelter(run, T.AddMinutes(60)));
            Assert.AreEqual(TimeSpan.Zero, run.ShelterCredit);
            Assert.AreEqual(run.ExpiresUtc, run.EffectiveExpiresUtc);
        }
    }
}
