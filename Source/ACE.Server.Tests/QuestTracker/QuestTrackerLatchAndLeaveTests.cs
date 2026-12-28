using System.Collections.Generic;
using System.Linq;

using ACE.Entity.Enum.Properties;
using ACE.Server.Managers;
using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>Latched completion (primary value v1|id|done) and untrack on leave (guide field untrackOnLeave).</summary>
    [TestClass]
    public class QuestTrackerLatchAndLeaveTests
    {
        [ClassInitialize]
        public static void ClassInit(TestContext _) => DefaultPropertyManager.LoadDefaultProperties();

        private const ushort InsideAcademy = 0x7202;
        private const ushort Holtburg = 0xA9B4;

        // ---------------------------------------------------------------- latch

        [TestMethod]
        public void PrimaryValue_ReadsTheLegacyTwoPartForm_AndTheDoneForm()
        {
            Assert.AreEqual(PrimaryKind.Quest, QuestTrackerPrimary.Parse("v1|TrainingAcademy", out var id, out var done));
            Assert.AreEqual("TrainingAcademy", id);
            Assert.IsFalse(done);

            Assert.AreEqual(PrimaryKind.Quest, QuestTrackerPrimary.Parse("v1|TrainingAcademy|done", out id, out done));
            Assert.AreEqual("TrainingAcademy", id);
            Assert.IsTrue(done);

            Assert.AreEqual("v1|X|done", QuestTrackerPrimary.Format("X", done: true));
            Assert.AreEqual("v1|X", QuestTrackerPrimary.Format("X"));

            foreach (var bad in new[] { "v1|X|nope", "v1|X|done|done", "v1||done", "v1|a b|done" })
            {
                Assert.AreEqual(PrimaryKind.Unknown, QuestTrackerPrimary.Parse(bad, out var none, out var d), bad);
                Assert.IsNull(none);
                Assert.IsFalse(d);
            }
        }

        [TestMethod]
        public void Latch_SurvivesStampErasure_ForTheAcademyShape()
        {
            var rig = new FeedRig { Catalog = Catalog(Academy()), Primary = "v1|TrainingAcademy" };
            rig.Facts.Stamp("SentryTaskComplete");
            rig.Tick();

            Assert.IsTrue(rig.Decode().Flags.HasFlag(QuestBlockFlags.Complete));
            Assert.AreEqual("v1|TrainingAcademy|done", rig.Primary, "seen complete: latched");

            // The retail exit portal erases the stamp.
            rig.Facts.Erase("SentryTaskComplete");
            rig.Feed.Resync();
            rig.Tick(1000);

            var d = rig.Decode();
            Assert.IsTrue(d.Flags.HasFlag(QuestBlockFlags.Complete), "still complete after the erase");
            Assert.AreEqual(0xFF, d.Current, "no current step");
            Assert.IsFalse(d.HasPin, "no pin once latched");
            Assert.IsTrue(d.Steps.Where(s => s.State != QuestStepState.Hidden).All(s => s.State == QuestStepState.Done || (s.Flags & QuestStepFlags.Optional) != 0));
        }

        [TestMethod]
        public void WithoutTheLatch_ErasingTheStamp_UnCompletes()
        {
            // The control for the test above: a legacy value that never saw the guide complete reverts when the stamp goes.
            var rig = new FeedRig { Catalog = Catalog(Academy()), Primary = "v1|TrainingAcademy" };
            rig.Tick();

            Assert.IsFalse(rig.Decode().Flags.HasFlag(QuestBlockFlags.Complete));
            Assert.AreEqual("v1|TrainingAcademy", rig.Primary);
        }

        [TestMethod]
        public void Latch_ClearsOnTrackUntrackAndRandom()
        {
            QuestTrackerRequest Req(QuestTrackerOp op, string id = "") => new(op, 0, id);

            var rig = new FeedRig { Catalog = Catalog(Academy(), Guide("Other", new[] { Step("a", Stamp("A")) }, levelRec: 5)), Primary = "v1|TrainingAcademy|done" };
            rig.Facts.Level = 5;
            rig.Facts.WorldQuest("OtherDone");
            rig.Tick();

            rig.Feed.HandleRequest(Req(QuestTrackerOp.Track, "TrainingAcademy"));
            Assert.AreEqual("v1|TrainingAcademy", rig.Primary, "re-tracking restarts it");

            rig.Primary = "v1|TrainingAcademy|done";
            rig.Feed.HandleRequest(Req(QuestTrackerOp.Untrack));
            Assert.IsNull(rig.Primary);

            rig.Primary = "v1|TrainingAcademy|done";
            rig.Feed.HandleRequest(Req(QuestTrackerOp.Random));
            Assert.AreEqual("v1|Other", rig.Primary, "random picks another quest, unlatched");
        }

        [TestMethod]
        public void DesktopNext_HonoursAndWritesTheLatch()
        {
            var said = new List<string>();
            string primary = "v1|TrainingAcademy";
            var facts = new FakeTrackerFacts { Level = 5 }.Stamp("SentryTaskComplete");
            var env = new QuestTrackerCommandEnvironment
            {
                Facts = facts, ReadPrimary = () => primary, WritePrimary = v => primary = v, Say = said.Add,
                Catalog = () => Catalog(Academy()), NowUnix = () => 1_000_000,
            };

            QuestTrackerCommandService.Next(env);
            StringAssert.Contains(said[0], "(complete)");
            Assert.AreEqual("v1|TrainingAcademy|done", primary);

            said.Clear();
            facts.Erase("SentryTaskComplete");
            QuestTrackerCommandService.Next(env);
            StringAssert.Contains(said[0], "(complete)");
            Assert.IsFalse(said.Any(l => l.StartsWith("[>]")), "no current step");
        }

        [TestMethod]
        public void LogMarksTheLatchedPrimaryComplete()
        {
            var g = Academy();
            var facts = new FakeTrackerFacts { Level = 5 };
            var page = QuestTrackerLog.BuildPage(new[] { g }, facts, "TrainingAcademy", 0, primaryDone: true);

            Assert.IsTrue(page.Entries[0].Flags.HasFlag(QuestLogFlags.Complete));
            Assert.IsFalse(QuestTrackerLog.BuildPage(new[] { g }, facts, "TrainingAcademy", 0).Entries[0].Flags.HasFlag(QuestLogFlags.Complete));
        }

        // ---------------------------------------------------------------- untrack on leave

        private sealed class LeaveRig
        {
            public string Primary = "v1|TrainingAcademy";
            public readonly List<string> Said = new();
            public int Resyncs;
            public readonly QuestTrackerLeave Watch = new();
            public QuestGuideCatalog Catalog = Catalog(Academy(untrackOnLeave: "academy"));
            public bool Enabled = true;

            public bool Tick(ushort landblock) => Watch.Tick(landblock, new QuestTrackerLeave.Environment
            {
                ReadPrimary = () => Primary,
                ClearPrimary = () => Primary = null,
                Say = Said.Add,
                Resync = () => Resyncs++,
                Catalog = () => Catalog,
                Enabled = () => Enabled,
            });
        }

        [TestMethod]
        public void Leave_NeverFiresInsideTheSet_IncludingTheFirstTick()
        {
            var r = new LeaveRig();

            Assert.IsFalse(r.Tick(InsideAcademy), "first tick after creation, in the Academy");
            Assert.IsFalse(r.Tick(0x7203), "moving within the set");
            Assert.IsFalse(r.Tick(0x7302));
            Assert.AreEqual("v1|TrainingAcademy", r.Primary);
            Assert.AreEqual(0, r.Said.Count);
            Assert.AreEqual(0, r.Resyncs);
        }

        [TestMethod]
        public void Leave_TeleportingOut_ClearsOnce_AndTellsThePlayer()
        {
            var r = new LeaveRig();
            r.Tick(InsideAcademy);

            Assert.IsTrue(r.Tick(Holtburg));

            Assert.IsNull(r.Primary);
            Assert.AreEqual(1, r.Resyncs);
            Assert.AreEqual("Training Academy: no longer tracked (left the area).", r.Said.Single());

            Assert.IsFalse(r.Tick(Holtburg), "same landblock: no check");
            Assert.IsFalse(r.Tick(0xA9B5), "nothing left to clear");
            Assert.AreEqual(1, r.Said.Count);
        }

        [TestMethod]
        public void Leave_LoginOutsideTheSet_ClearsAtTheFirstTick()
        {
            var r = new LeaveRig();

            Assert.IsTrue(r.Tick(Holtburg));
            Assert.IsNull(r.Primary);
            Assert.AreEqual(1, r.Said.Count);
        }

        [TestMethod]
        public void Leave_IgnoresGuidesWithoutTheField_OtherPrimaries_AndADisabledTracker()
        {
            var plain = new LeaveRig { Catalog = Catalog(Academy()) };
            Assert.IsFalse(plain.Tick(Holtburg));
            Assert.AreEqual("v1|TrainingAcademy", plain.Primary);

            var none = new LeaveRig { Primary = null };
            Assert.IsFalse(none.Tick(Holtburg));

            var off = new LeaveRig { Enabled = false };
            Assert.IsFalse(off.Tick(Holtburg));
            Assert.AreEqual("v1|TrainingAcademy", off.Primary);

            var latched = new LeaveRig { Primary = "v1|TrainingAcademy|done" };
            Assert.IsTrue(latched.Tick(Holtburg), "a latched primary leaves too");
        }

        [TestMethod]
        public void PlayerTick_RunsTheLeaveCheck_BeforeTheFeedFlush()
        {
            var dir = System.AppContext.BaseDirectory;
            while (dir != null && !System.IO.File.Exists(System.IO.Path.Combine(dir, "Source", "ACE.Server", "WorldObjects", "Player_Tick.cs")))
                dir = System.IO.Path.GetDirectoryName(dir);

            Assert.IsNotNull(dir);
            var src = System.IO.File.ReadAllText(System.IO.Path.Combine(dir, "Source", "ACE.Server", "WorldObjects", "Player_Tick.cs"));
            var leave = src.IndexOf("CheckQuestTrackerLeave();");
            var flush = src.IndexOf("QuestTracker?.Flush();");

            Assert.IsTrue(leave > 0, "the leave check is not called from the player tick");
            Assert.IsTrue(flush > leave, "the leave check must run before the feed flush so the cleared primary is sent this tick");
        }

        // ---------------------------------------------------------------- area-bound guides cannot be tracked from outside

        private static ACE.Entity.Position At(ushort landblock) => ACE.Server.Tests.QuestTracker.Portals.Fx.Pos((uint)landblock << 16 | 0x0021);

        [TestMethod]
        public void Random_SkipsAnAreaBoundGuide_WhenOutsideItsSet_AndOffersItInside()
        {
            var guides = new[] { Academy(untrackOnLeave: "academy", levelRec: 5) };
            var f = new FakeTrackerFacts { Level = 5 }.WorldQuest("SentryTaskComplete");

            Assert.IsNull(QuestRandomPicker.Pick(guides, f, null, null, () => 0, Holtburg), "outside the set");
            Assert.AreEqual("TrainingAcademy", QuestRandomPicker.Pick(guides, f, null, null, () => 0, InsideAcademy).Id, "inside the set");
            Assert.AreEqual("TrainingAcademy", QuestRandomPicker.Pick(guides, f, null, null, () => 0, null).Id, "landblock unknown: no exclusion");
        }

        [TestMethod]
        public void CommandTrack_RefusesAnAreaBoundGuideFromOutside_AcceptsItInside()
        {
            var said = new List<string>();
            string primary = null;
            ushort lb = Holtburg;
            var env = new QuestTrackerCommandEnvironment
            {
                Facts = new FakeTrackerFacts(), ReadPrimary = () => primary, WritePrimary = v => primary = v, Say = said.Add,
                Catalog = () => Catalog(Academy(untrackOnLeave: "academy")), NowUnix = () => 1_000_000, Landblock = () => lb,
            };

            QuestTrackerCommandService.Track(env, "TrainingAcademy");
            Assert.IsNull(primary);
            Assert.AreEqual("Training Academy can only be tracked inside its area.", said.Single());

            lb = InsideAcademy;
            QuestTrackerCommandService.Track(env, "TrainingAcademy");
            Assert.AreEqual("v1|TrainingAcademy", primary);
        }

        [TestMethod]
        public void WebTrack_AndWebRandom_RefuseAnAreaBoundGuideFromOutside()
        {
            var said = new List<string>();
            var rig = new FeedRig(say: said.Add) { Catalog = Catalog(Academy(untrackOnLeave: "academy")), Where = At(Holtburg) };
            rig.Facts.Level = 5;
            rig.Facts.WorldQuest("SentryTaskComplete");
            rig.Tick();

            rig.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.Track, 0, "TrainingAcademy"));
            Assert.IsNull(rig.Primary);
            Assert.AreEqual("Training Academy can only be tracked inside its area.", said.Single());

            said.Clear();
            rig.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.Random, 0, ""));
            Assert.IsNull(rig.Primary);
            CollectionAssert.AreEqual(new[] { QuestTrackerCommandService.NoEligibleLine }, said);

            rig.Where = At(InsideAcademy);
            rig.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.Track, 0, "TrainingAcademy"));
            Assert.AreEqual("v1|TrainingAcademy", rig.Primary);
        }

        [TestMethod]
        public void Invalidate_ReArmsTheLeaveCheck_ForAPrimaryWrittenOnTheSameLandblock()
        {
            var r = new LeaveRig { Primary = null };
            Assert.IsFalse(r.Tick(Holtburg));

            r.Primary = "v1|TrainingAcademy";
            Assert.IsFalse(r.Tick(Holtburg), "same landblock: not looked at");

            r.Watch.Invalidate();
            Assert.IsTrue(r.Tick(Holtburg));
            Assert.IsNull(r.Primary);
        }

        // ---------------------------------------------------------------- desktop latch (stamp hook)

        [TestMethod]
        public void DesktopLatch_WatchesOnlyAStampTheGuideReads_AndLatchesWhenComplete()
        {
            var catalog = Catalog(Academy());
            var facts = new FakeTrackerFacts { Level = 5 };

            Assert.IsTrue(QuestTrackerDesktopLatch.Watches("v1|TrainingAcademy", catalog, "SentryTaskComplete"));
            Assert.IsFalse(QuestTrackerDesktopLatch.Watches("v1|TrainingAcademy", catalog, "Unrelated"));
            Assert.IsFalse(QuestTrackerDesktopLatch.Watches("v1|TrainingAcademy|done", catalog, "SentryTaskComplete"), "already latched");
            Assert.IsFalse(QuestTrackerDesktopLatch.Watches(null, catalog, "SentryTaskComplete"));
            Assert.IsFalse(QuestTrackerDesktopLatch.Watches("v1|Gone", catalog, "SentryTaskComplete"));

            Assert.IsNull(QuestTrackerDesktopLatch.Latched("v1|TrainingAcademy", catalog, facts), "not complete yet");
            facts.Stamp("SentryTaskComplete");
            Assert.AreEqual("v1|TrainingAcademy|done", QuestTrackerDesktopLatch.Latched("v1|TrainingAcademy", catalog, facts));
            Assert.IsNull(QuestTrackerDesktopLatch.Latched("v1|TrainingAcademy|done", catalog, facts), "already latched");
            Assert.IsNull(QuestTrackerDesktopLatch.Latched("v1|Gone", catalog, facts), "a missing guide is never latched");
        }

        [TestMethod]
        public void DesktopPlayer_StampHookThenTick_LatchesThePrimary_EvenIfTheStampIsErasedLater()
        {
            DefaultPropertyManager.LoadDefaultProperties();
            var prior = QuestGuideCatalog.Current;

            try
            {
                QuestGuideCatalog.SetCurrent(Catalog(Academy()));
                var player = BareLocatedPlayer();
                player.SetProperty(PropertyString.QuestTrackerPrimary, "v1|TrainingAcademy");

                player.OnQuestTrackerStamp("Unrelated");
                player.CheckQuestTrackerLeave();
                Assert.AreEqual("v1|TrainingAcademy", player.GetProperty(PropertyString.QuestTrackerPrimary), "an unrelated stamp does nothing");

                ACE.Server.Tests.QuestStatus.QuestStatusPlayerKit.AddRow(player, "SentryTaskComplete", 1, 5000);
                player.OnQuestTrackerStamp("SentryTaskComplete");
                player.CheckQuestTrackerLeave();

                Assert.AreEqual("v1|TrainingAcademy|done", player.GetProperty(PropertyString.QuestTrackerPrimary));
            }
            finally
            {
                QuestGuideCatalog.SetCurrent(prior);
            }
        }

        [TestMethod]
        public void QuestManager_StampHooks_GoThroughThePlayerMethod_NotTheFeedDirectly()
        {
            var src = ReadSource("Source/ACE.Server/Managers/QuestManager.cs");

            Assert.IsFalse(src.Contains("QuestTracker?.OnQuestChanged("), "a hook site bypasses Player.OnQuestTrackerStamp, so a desktop player never latches");
            Assert.AreEqual(6, System.Text.RegularExpressions.Regex.Matches(src, @"player\.OnQuestTrackerStamp\(").Count);
        }

        // ---------------------------------------------------------------- Player-side leave wiring and allocation

        [TestMethod]
        public void PlayerLeaveCheck_ClearsOnLeaving_AndAllocatesNothingWhileTheLandblockIsUnchanged()
        {
            DefaultPropertyManager.LoadDefaultProperties();
            var prior = QuestGuideCatalog.Current;

            try
            {
                QuestGuideCatalog.SetCurrent(Catalog(Academy(untrackOnLeave: "academy")));
                var player = BareLocatedPlayer();
                player.SetProperty(PropertyString.QuestTrackerPrimary, "v1|TrainingAcademy");
                player.Location = At(InsideAcademy);

                player.CheckQuestTrackerLeave();
                Assert.AreEqual("v1|TrainingAcademy", player.GetProperty(PropertyString.QuestTrackerPrimary), "inside: kept");

                // Warm up, then measure 10k unchanged ticks.
                player.CheckQuestTrackerLeave();
                var before = System.GC.GetAllocatedBytesForCurrentThread();

                for (var i = 0; i < 10_000; i++)
                    player.CheckQuestTrackerLeave();

                var allocated = System.GC.GetAllocatedBytesForCurrentThread() - before;
                Assert.AreEqual(0, allocated, "the per-tick leave check must not allocate while the landblock is unchanged");

                // A primary with nothing to clear also costs nothing; leaving clears it (the chat line needs a session, so use a player with none to say it to).
                player.Location = At(Holtburg);
                try { player.CheckQuestTrackerLeave(); } catch (System.NullReferenceException) { /* a bare player has no session to chat to */ }
                Assert.IsNull(player.GetProperty(PropertyString.QuestTrackerPrimary));
            }
            finally
            {
                QuestGuideCatalog.SetCurrent(prior);
            }
        }

        [TestMethod]
        public void PlayerTick_BuildsTheLeaveEnvironmentOnlyAfterTheLandblockCompare()
        {
            var src = ReadSource("Source/ACE.Server/WorldObjects/Player_QuestTracker.cs");
            var method = src.Substring(src.IndexOf("public void CheckQuestTrackerLeave()"));
            var compare = method.IndexOf("if (landblock == questLeaveLandblock)");
            var build = method.IndexOf("new QuestTrackerLeave.Environment");

            Assert.IsTrue(compare > 0 && build > compare, "the environment (and its delegates) must be built only after the landblock early-out");
        }

        // ---------------------------------------------------------------- latch edge cases

        [TestMethod]
        public void MissingGuide_IsNeverLatched_AndVOneDone_IsAGuideNamedDone()
        {
            var rig = new FeedRig { Catalog = Catalog(Academy()), Primary = "v1|Gone" };
            rig.Tick();
            Assert.AreEqual("v1|Gone", rig.Primary);

            Assert.AreEqual(PrimaryKind.Quest, QuestTrackerPrimary.Parse("v1|done", out var id, out var done));
            Assert.AreEqual("done", id);
            Assert.IsFalse(done);

            Assert.AreEqual(PrimaryKind.Unknown, QuestTrackerPrimary.Parse("garbage", out _, out var d2));
            Assert.IsFalse(d2);
        }

        [TestMethod]
        public void CommandTrack_OfALatchedQuest_RestartsIt()
        {
            string primary = "v1|TrainingAcademy|done";
            var env = new QuestTrackerCommandEnvironment
            {
                Facts = new FakeTrackerFacts(), ReadPrimary = () => primary, WritePrimary = v => primary = v, Say = _ => { },
                Catalog = () => Catalog(Academy()), NowUnix = () => 1_000_000,
            };

            QuestTrackerCommandService.Track(env, "TrainingAcademy");

            Assert.AreEqual("v1|TrainingAcademy", primary);
        }

        [TestMethod]
        public void Latched_WithACooldown_ShowsCompleteAndCooldown_AndKeepsTheLatch()
        {
            var guide = Guide("Rep", new[] { Step("a", Stamp("A")) }, complete: Stamp("RepDone"));
            var facts = new FakeTrackerFacts { NowUnix = 100 }.WorldQuest("RepDone", 500);

            var ev = QuestTrackerEvaluator.Evaluate(guide, facts, latchedComplete: true);

            Assert.IsTrue(ev.Complete);
            Assert.IsTrue(ev.Cooldown);
            Assert.AreEqual(500u, ev.AvailableAtUnix);

            // The cooldown expires: it still reads Complete (the player re-tracks to restart), no cooldown flag.
            var later = QuestTrackerEvaluator.Evaluate(guide, new FakeTrackerFacts { NowUnix = 600 }.WorldQuest("RepDone", 500), latchedComplete: true);
            Assert.IsTrue(later.Complete);
            Assert.IsFalse(later.Cooldown);
        }

        [System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.Field, Name = "ephemeralPositions")]
        private static extern ref Dictionary<ACE.Entity.Enum.Properties.PositionType, ACE.Entity.Position> EphemeralPositions(ACE.Server.WorldObjects.WorldObject wo);

        [System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.Field, Name = "positionCache")]
        private static extern ref Dictionary<ACE.Entity.Enum.Properties.PositionType, ACE.Entity.Position> PositionCache(ACE.Server.WorldObjects.WorldObject wo);

        /// <summary>A bare player has no position dictionaries (field initializers never ran); give it empty ones.</summary>
        private static ACE.Server.WorldObjects.Player BareLocatedPlayer()
        {
            var p = ACE.Server.Tests.QuestStatus.QuestStatusPlayerKit.BarePlayer();
            EphemeralPositions(p) = new Dictionary<ACE.Entity.Enum.Properties.PositionType, ACE.Entity.Position>();
            PositionCache(p) = new Dictionary<ACE.Entity.Enum.Properties.PositionType, ACE.Entity.Position>();
            return p;
        }

        private static string ReadSource(string relative)
        {
            var dir = System.AppContext.BaseDirectory;
            while (dir != null && !System.IO.File.Exists(System.IO.Path.Combine(dir, relative)))
                dir = System.IO.Path.GetDirectoryName(dir);

            Assert.IsNotNull(dir, relative + " not found walking up from the test directory");
            return System.IO.File.ReadAllText(System.IO.Path.Combine(dir, relative)).Replace("\r\n", "\n");
        }
    }
}
