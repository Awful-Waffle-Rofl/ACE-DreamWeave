using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using ACE.Server.Managers;
using ACE.Server.TestYourMight;
using ACE.Server.WorldEvents;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.TestYourMight
{
    /// <summary>
    /// The manager over a fake world: the hand-off pickup rules, the throttle, the admin start and stop. Static state (the inbox,
    /// the zone registry, the manager's run, the world seam) is reset in setup and cleanup; the one setting it reads is seeded and restored.
    /// </summary>
    [TestClass]
    public class TestYourMightManagerTests
    {
        private const string EnabledKey = "test_your_might_enabled";
        private const float Radius = 20f;

        private FakeTymWorld world;
        private FakeChallenges challenges;
        private ITymWorld savedWorld;
        private bool savedEnabled;

        [ClassInitialize]
        public static void TestSetup(TestContext context)
        {
            // GetBool otherwise falls through to the (absent) shard config database.
            DefaultPropertyManager.LoadDefaultProperties();
        }

        [TestInitialize]
        public void Setup()
        {
            savedEnabled = PropertyManager.GetBool(EnabledKey, true).Item;
            PropertyManager.ModifyBool(EnabledKey, true);

            TymInbox.ClearForTest();
            ProtectedZoneRegistry.ClearForTest();
            TestYourMightManager.ResetForTest();

            savedWorld = TestYourMightManager.World;
            world = new FakeTymWorld();
            challenges = new FakeChallenges();
            TestYourMightManager.World = world;
            TestYourMightManager.ChallengeFactory = challenges.Create;
            TestYourMightManager.UtcNow = () => DateTime.UtcNow;
        }

        [TestCleanup]
        public void Cleanup()
        {
            try
            {
                TestYourMightManager.OnShutdown();
            }
            finally
            {
                TestYourMightManager.World = savedWorld;
                TestYourMightManager.ResetForTest();
                TymInbox.ClearForTest();
                ProtectedZoneRegistry.ClearForTest();
                PropertyManager.ModifyBool(EnabledKey, savedEnabled);
            }
        }

        private static TymHandoff Offer(uint runId, params uint[] qualifiers)
            => new TymHandoff(runId, FakeTymWorld.Anchor(), Radius, qualifiers.Select(g => new TymQualifier(g, 0, null)).ToList(), true);

        private void TickAfter(double seconds)
        {
            world.Clock += seconds;
            TestYourMightManager.Tick();
        }

        [TestMethod]
        public void Tick_NoContest_TakesTheOffer_AndStartsARun()
        {
            world.Add(1); world.Add(2);
            TymInbox.Offer(Offer(5, 1, 2));

            Assert.IsFalse(TestYourMightManager.ContestRunning);
            TickAfter(1);

            Assert.IsTrue(TestYourMightManager.ContestRunning);
            Assert.AreEqual("Test Your Might", TestYourMightManager.RunningLabel, "no kind drawn yet");
            Assert.IsFalse(TymInbox.TryTake(out _), "the offer was taken");

            TickAfter(1);

            Assert.AreEqual(TymState.Countdown, TestYourMightManager.CurrentRunForTest.State);
            StringAssert.Contains(TestYourMightManager.RunningLabel, "Test Your Might (");
        }

        [TestMethod]
        public void Tick_OfferWhileAContestRuns_IsDropped_NotQueued()
        {
            world.Add(1); world.Add(2);
            TymInbox.Offer(Offer(5, 1, 2));
            TickAfter(1);
            var first = TestYourMightManager.CurrentRunForTest;

            TymInbox.Offer(Offer(6, 1, 2));
            TickAfter(1);

            Assert.AreSame(first, TestYourMightManager.CurrentRunForTest, "the running contest is untouched");
            Assert.IsFalse(TymInbox.TryTake(out _), "the late offer was dropped");

            // Finish the first; the dropped one must not come back.
            first.Cancel("test");
            TickAfter(1);
            TickAfter(1);

            Assert.IsFalse(TestYourMightManager.ContestRunning, "nothing was queued behind it");
        }

        [TestMethod]
        public void Tick_SettingOff_DropsTheOffer()
        {
            world.Add(1); world.Add(2);
            PropertyManager.ModifyBool(EnabledKey, false);
            TymInbox.Offer(Offer(5, 1, 2));

            TickAfter(1);

            Assert.IsFalse(TestYourMightManager.ContestRunning);
            Assert.IsFalse(TymInbox.TryTake(out _), "taken and dropped, not left to start later");
        }

        [TestMethod]
        public void Tick_StaleOffer_NeverStartsAContest()
        {
            world.Add(1); world.Add(2);
            TymInbox.Offer(Offer(5, 1, 2));
            TestYourMightManager.UtcNow = () => DateTime.UtcNow.AddSeconds(TestYourMightManager.MaxOfferAgeSeconds + 5);

            TickAfter(1);

            Assert.IsFalse(TestYourMightManager.ContestRunning);
        }

        [TestMethod]
        public void Tick_FreshOfferJustInsideTheAgeLimit_Starts()
        {
            world.Add(1); world.Add(2);
            TymInbox.Offer(Offer(5, 1, 2));
            TestYourMightManager.UtcNow = () => DateTime.UtcNow.AddSeconds(TestYourMightManager.MaxOfferAgeSeconds - 20);

            TickAfter(1);

            Assert.IsTrue(TestYourMightManager.ContestRunning);
        }

        [TestMethod]
        public void Tick_IsThrottledToTickSeconds()
        {
            world.Add(1);
            var h = new TymHandoff(0, FakeTymWorld.Anchor(), Radius, Array.Empty<TymQualifier>(), false);
            Assert.IsTrue(TestYourMightManager.TryStartAdmin(h, TymChallengeKind.Power, out var error), error);
            TickAfter(1);                       // Pending -> Countdown
            TickAfter(31);                      // countdown over -> Running
            Assert.AreEqual(TymState.Running, TestYourMightManager.CurrentRunForTest.State);

            var power = challenges[TymChallengeKind.Power];
            var step = TymTuning.Current.TickSeconds;

            TickAfter(step);
            Assert.AreEqual(1, power.TickCalls, "a full interval passed: the run ticks");

            TickAfter(step / 4);
            TickAfter(step / 4);
            Assert.AreEqual(1, power.TickCalls, "half an interval: throttled");

            TickAfter(step / 2);
            Assert.AreEqual(2, power.TickCalls, "a full interval since the last run tick");
        }

        // ---- tuning.json is loaded (F1) ---------------------------------------------------------------------------------

        private static string FindInRepo(string relativePath)
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);

            while (dir != null)
            {
                var candidate = Path.Combine(dir.FullName, relativePath.Replace('/', Path.DirectorySeparatorChar));

                if (File.Exists(candidate))
                    return candidate;

                dir = dir.Parent;
            }

            return null;
        }

        /// <summary>Runs <paramref name="body"/> with a tuning folder holding <paramref name="json"/>; the live tuning is restored afterwards.</summary>
        private static void WithTuningFile(string json, Action<string> body)
        {
            var saved = TymTuning.Current;
            var dir = Path.Combine(Path.GetTempPath(), "tym-manager-tuning-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);

            try
            {
                TymTuning.SetCurrentForTest(null);
                File.WriteAllText(Path.Combine(dir, TymTuning.FileName), json);
                body(dir);
            }
            finally
            {
                TymTuning.SetCurrentForTest(saved);
                Directory.Delete(dir, true);
            }
        }

        /// <summary>Starts an admin Power contest and returns how many seconds after the Pending tick it took to reach Running.</summary>
        private double SecondsFromCountdownToRunning()
        {
            world.Add(1);
            var h = new TymHandoff(0, FakeTymWorld.Anchor(), Radius, Array.Empty<TymQualifier>(), false);
            Assert.IsTrue(TestYourMightManager.TryStartAdmin(h, TymChallengeKind.Power, out var error), error);

            TickAfter(1);   // Pending -> Countdown
            Assert.AreEqual(TymState.Countdown, TestYourMightManager.CurrentRunForTest.State);

            var seconds = 0.0;

            while (TestYourMightManager.CurrentRunForTest.State == TymState.Countdown && seconds < 60)
            {
                TickAfter(0.5);
                seconds += 0.5;
            }

            Assert.AreEqual(TymState.Running, TestYourMightManager.CurrentRunForTest.State);
            return seconds;
        }

        [TestMethod]
        public void LoadTuning_AFileCountdown_IsTheCountdownTheNextContestRuns()
        {
            WithTuningFile("{ \"countdownSeconds\": 12 }", dir =>
            {
                TestYourMightManager.TuningLoader = (out List<string> errors) => TymTuning.ReloadFrom(dir, out errors);

                var summary = TestYourMightManager.LoadTuning();

                StringAssert.Contains(summary, "loaded");
                Assert.AreEqual(12.0, SecondsFromCountdownToRunning(), 0.51, "12 s of countdown, not the 30 s default");
            });
        }

        [TestMethod]
        public void Control_WithoutLoadTuning_TheContestRunsTheCompiledDefaultCountdown()
        {
            WithTuningFile("{ \"countdownSeconds\": 12 }", dir =>
            {
                TestYourMightManager.TuningLoader = (out List<string> errors) => TymTuning.ReloadFrom(dir, out errors);

                // The file exists and the loader is wired, but nobody called LoadTuning: the contest cannot know about the file.
                Assert.AreEqual(30.0, SecondsFromCountdownToRunning(), 0.51);
            });
        }

        [TestMethod]
        public void LoadTuning_ABadValue_IsReportedAndKeepsThePrevious_NeverThrows()
        {
            WithTuningFile("{ \"countdownSeconds\": 12 }", dir =>
            {
                TestYourMightManager.TuningLoader = (out List<string> errors) => TymTuning.ReloadFrom(dir, out errors);
                TestYourMightManager.LoadTuning();

                File.WriteAllText(Path.Combine(dir, TymTuning.FileName), "{ \"countdownSeconds\": -5, \"jump\": { \"maxRounds\": 3 } }");
                var summary = TestYourMightManager.LoadTuning();

                StringAssert.Contains(summary, "1 error");
                Assert.AreEqual(12.0, TymTuning.Current.CountdownSeconds, "the bad value keeps the previous one");
                Assert.AreEqual(3, TymTuning.Current.Jump.MaxRounds);

                TestYourMightManager.TuningLoader = (out List<string> errors) => throw new InvalidOperationException("boom");
                StringAssert.Contains(TestYourMightManager.LoadTuning(), "failed");
            });
        }

        [TestMethod]
        public void StartupAndWorldEventReload_BothCallLoadTuning()
        {
            // The two production call sites cannot be driven from a unit test (server startup, a command session), so the wiring is pinned by text.
            var missing = new List<string>();

            foreach (var (file, anchor) in new[]
            {
                ("Source/ACE.Server/Program.cs", "WorldEventHooks.Initialize();"),
                ("Source/ACE.Server/Command/Handlers/WorldEventCommands.cs", "var summary = WorldEventManager.Reload();"),
            })
            {
                var path = FindInRepo(file);
                Assert.IsNotNull(path, $"Could not find {file} by walking up from {AppContext.BaseDirectory}.");

                var text = File.ReadAllText(path);
                var at = text.IndexOf(anchor, StringComparison.Ordinal);

                Assert.IsTrue(at >= 0, $"{file}: anchor not found");

                if (!text.Substring(at, Math.Min(500, text.Length - at)).Contains("TestYourMightManager.LoadTuning()"))
                    missing.Add(file);
            }

            Assert.AreEqual(0, missing.Count, "the tuning file must be loaded right after the world event setup in: " + string.Join(", ", missing));
        }

        [TestMethod]
        public void Stop_RequestsACancel_TheNextTickCleansUp()
        {
            world.Add(1); world.Add(2);
            Assert.IsFalse(TestYourMightManager.Stop("nothing running"), "nothing to stop");

            TymInbox.Offer(Offer(5, 1, 2));
            TickAfter(1);
            TickAfter(1);
            var run = TestYourMightManager.CurrentRunForTest;
            Assert.AreEqual(1, ProtectedZoneRegistry.Zones.Count);

            Assert.IsTrue(TestYourMightManager.Stop("admin stop"));
            Assert.AreEqual(TymState.Countdown, run.State, "the command thread touched nothing");
            Assert.IsTrue(TestYourMightManager.ContestRunning);

            TestYourMightManager.Tick();

            Assert.AreEqual(TymState.Cancelled, run.State);
            Assert.AreEqual(0, ProtectedZoneRegistry.Zones.Count);
            Assert.AreEqual(1, world.DestroyAlls.Count);
            Assert.AreEqual(0, world.Grants.Count);
            Assert.IsFalse(TestYourMightManager.ContestRunning, "the cancelled run is retired in the same tick");
            Assert.IsFalse(TestYourMightManager.Stop("again"));
        }

        [TestMethod]
        public void TryStartAdmin_RefusesWhileRunning_AndWhenNoLandblock()
        {
            world.Add(1);
            var h = new TymHandoff(0, FakeTymWorld.Anchor(), Radius, Array.Empty<TymQualifier>(), false);

            world.AnchorIsLoaded = false;
            Assert.IsFalse(TestYourMightManager.TryStartAdmin(h, null, out var error));
            StringAssert.Contains(error, "no landblock");

            world.AnchorIsLoaded = true;
            Assert.IsTrue(TestYourMightManager.TryStartAdmin(h, TymChallengeKind.Power, out error), error);
            Assert.IsTrue(TestYourMightManager.ContestRunning);

            Assert.IsFalse(TestYourMightManager.TryStartAdmin(h, null, out error));
            StringAssert.Contains(error, "already running");
        }

        [TestMethod]
        public void TryStartAdmin_NamedSpeed_IsRefused_AndStartsNothing()
        {
            world.Add(1);
            var h = new TymHandoff(0, FakeTymWorld.Anchor(), Radius, Array.Empty<TymQualifier>(), false);

            Assert.IsFalse(TestYourMightManager.TryStartAdmin(h, TymChallengeKind.Speed, out var error));
            StringAssert.Contains(error, "withdrawn for rework");
            Assert.IsFalse(TestYourMightManager.ContestRunning);
        }

        [TestMethod]
        public void TryStartAdmin_NamedKind_DrawsOnlyThatKind_AndOneContestantIsEnough()
        {
            world.Add(1);
            var h = new TymHandoff(0, FakeTymWorld.Anchor(), Radius, Array.Empty<TymQualifier>(), false);

            Assert.IsTrue(TestYourMightManager.TryStartAdmin(h, TymChallengeKind.Defense, out var error), error);
            TickAfter(1);
            TickAfter(1);

            Assert.AreEqual(TymChallengeKind.Defense, TestYourMightManager.CurrentRunForTest.Kind);
            Assert.AreEqual(0, challenges[TymChallengeKind.Power].PlanCalls);
            StringAssert.Contains(TestYourMightManager.RunningLabel, "(Defense)");

            TickAfter(31);

            Assert.AreEqual(TymState.Running, TestYourMightManager.CurrentRunForTest.State, "a lone admin contestant runs");
        }

        [TestMethod]
        public void ContestRunning_IsFalseOnceTheRunIsTerminal_EvenBeforeItIsRetired()
        {
            world.Add(1);
            var h = new TymHandoff(0, FakeTymWorld.Anchor(), Radius, Array.Empty<TymQualifier>(), false);
            Assert.IsTrue(TestYourMightManager.TryStartAdmin(h, null, out _));

            TestYourMightManager.CurrentRunForTest.Cancel("x");

            Assert.IsFalse(TestYourMightManager.ContestRunning);
            Assert.IsTrue(TestYourMightManager.TryStartAdmin(h, null, out var error), "a finished run does not block the next: " + error);
        }

        [TestMethod]
        public void Tick_NeverThrows_WhenTheWorldDoes()
        {
            TymInbox.Offer(Offer(5, 1, 2));
            TestYourMightManager.World = new ThrowingWorld();

            TestYourMightManager.Tick();
            TestYourMightManager.OnShutdown();

            Assert.IsFalse(TestYourMightManager.ContestRunning);
        }

        private sealed class ThrowingWorld : ITymWorld
        {
            public double Now => throw new InvalidOperationException("boom");
            public void Bind(uint contestId, ACE.Entity.Position anchor, Func<bool> isLive) => throw new InvalidOperationException();
            public bool IsOnline(uint guid) => throw new InvalidOperationException();
            public ACE.Entity.Position LocationOf(uint guid) => throw new InvalidOperationException();
            public StoodReport StoodOf(uint guid) => throw new InvalidOperationException();
            public string NameOf(uint guid) => throw new InvalidOperationException();
            public void Tell(uint guid, string line) => throw new InvalidOperationException();
            public void Local(ACE.Entity.Position at, float radius, string line) => throw new InvalidOperationException();
            public void Global(string line) => throw new InvalidOperationException();
            public bool AnchorLoaded(uint contestId, ACE.Entity.Position anchor) => throw new InvalidOperationException();
            public ACE.Server.Entity.Landblock AnchorLandblock(ACE.Entity.Position anchor) => throw new InvalidOperationException();
            public IReadOnlyList<uint> PlayersNear(ACE.Entity.Position at, float radius) => throw new InvalidOperationException();
            public TymGates RosterGates() => throw new InvalidOperationException();
            public TymCandidate? CandidateOf(uint guid) => throw new InvalidOperationException();
            public void OnAnchorQueue(uint contestId, Action work) => throw new InvalidOperationException();
            public bool Spawn(uint contestId, uint wcid, ACE.Entity.Position at, Action<ACE.Server.WorldObjects.WorldObject> beforeEnter, Action<ACE.Server.WorldObjects.WorldObject> afterEnter = null) => throw new InvalidOperationException();
            public void DestroyAll(uint contestId) => throw new InvalidOperationException();
            public void GrantCrate(uint guid, string profile, double multiplier) => throw new InvalidOperationException();
            public void PlayEffectFor(uint playerGuid, uint objectGuid, ACE.Entity.Enum.PlayScript script) => throw new InvalidOperationException();
        }
    }
}
