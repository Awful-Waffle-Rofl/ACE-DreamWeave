using System.Collections.Generic;
using System.Linq;

using ACE.Server.Managers;
using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>
    /// The seasonal gate (QuestSeason, design 4.1-4.2): the one rule, and every call site that must go through it - eligibility, the random picker, the chain,
    /// the chat Track, /quest log and /quest next. The web Track op and the v5 wire are in QuestTrackerFeedV5Tests.
    /// </summary>
    [TestClass]
    public class QuestSeasonTests
    {
        private const string Holly = "HollyJollyHelperEvent";

        [ClassInitialize]
        public static void ClassInit(TestContext _) => DefaultPropertyManager.LoadDefaultProperties();

        private static QuestGuide Seasonal(string id = "HollyQuest", string title = "Holly Jolly Helper", string ev = Holly, IReadOnlyList<QuestCondition> requires = null, string untrack = null,
            Dictionary<string, IReadOnlyList<ushort>> sets = null)
            => Guide(id, new[] { Step("a", Stamp(id + "A")) }, title: title, levelMin: 1, requires: requires, untrackOnLeave: untrack, sets: sets,
                season: new QuestGuideSeason(ev, null), levelRec: 10);

        private static FakeTrackerFacts Character() => new FakeTrackerFacts { Level = 10, NowUnix = 1_000_000 }.WorldQuest("HollyQuestDone");

        [TestMethod]
        public void TheWindowGenerator_IsLintedAsAWcid_ButIsNeverARewardCandidate()
        {
            var g = Guide("HollyQuest", new[] { Step("a", Stamp("HollyQuestA")) }, title: "Holly Jolly Helper", levelMin: 1, giver: new QuestGuideGiver(1000, "Santa"),
                season: new QuestGuideSeason(Holly, 80018));

            Assert.IsTrue(g.AllWcids().Contains(80018), "the lint's wcid-exists check covers the generator");
            Assert.IsFalse(g.ParticipantWcids().Contains(80018));
            CollectionAssert.AreEqual(new uint[] { 1000 }, ACE.Server.QuestStatus.QuestRewardSummary.Candidates(g).ToArray(), "the reward walk never scans it");
        }

        // ---- the rule ---------------------------------------------------------------------------------------------------

        [TestMethod]
        public void OutOfSeason_IsClosedAndNotInProgress_ForEveryCombination()
        {
            foreach (var closed in new[] { false, true })
                foreach (var started in new[] { false, true })
                    foreach (var complete in new[] { false, true })
                        Assert.AreEqual(closed && (!started || complete), QuestSeason.OutOfSeason(closed, started, complete), $"closed={closed} started={started} complete={complete}");
        }

        [TestMethod]
        public void Closed_ReadsTheEvent_AnUnknownOrUnnamedEventIsClosed_AnAllYearGuideNever()
        {
            var g = Seasonal();

            Assert.IsTrue(QuestSeason.Closed(g, new FakeTrackerFacts()), "event never named: unknown reads closed");
            Assert.IsFalse(QuestSeason.Closed(g, new FakeTrackerFacts().EventOn(Holly)));
            Assert.IsFalse(QuestSeason.Closed(g, new FakeTrackerFacts().EventOn("holly" + "jollyhelperevent")), "the event name is case-insensitive (as EventManager's is)");
            Assert.IsTrue(QuestSeason.Closed(g, new FakeTrackerFacts().EventOn("SomeOtherEvent")));
            Assert.IsFalse(QuestSeason.Closed(Guide("Plain", new[] { Step("a", Stamp("PlainA")) }), new FakeTrackerFacts()), "a guide with no season is never closed");
        }

        [TestMethod]
        public void OutOfSeason_OverTheFacts_AnInProgressRunIsNeverGated_ACompleteRunIsGatedForItsNextRun()
        {
            var g = Seasonal();

            Assert.IsTrue(QuestSeason.OutOfSeason(g, Character()), "not started, event Off");
            Assert.IsFalse(QuestSeason.OutOfSeason(g, Character().EventOn(Holly)), "event On");
            Assert.IsFalse(QuestSeason.OutOfSeason(g, Character().Stamp("HollyQuestA")), "started: an in-progress run is never gated, whatever the event does");

            var done = Seasonal();
            Assert.IsTrue(QuestSeason.OutOfSeason(done, Character().Stamp("HollyQuestDone")), "complete and the event Off: the next run is gated");
            Assert.IsTrue(QuestSeason.OutOfSeason(done, Character().Stamp("HollyQuestA"), latchedDone: true), "a latched-done primary counts Complete");
        }

        // ---- eligibility (the random picker, the log and status Eligible bit) --------------------------------------------

        [TestMethod]
        public void IsEligible_AClosedSeasonalGuide_IsNot_AnOpenOneIs_AnInProgressOneStillIs()
        {
            var g = Seasonal();

            Assert.IsFalse(QuestTrackerLog.IsEligible(g, Character()), "the control for the next lines: this character could otherwise take the guide");
            Assert.IsTrue(QuestTrackerLog.IsEligible(g, Character().EventOn(Holly)));
            Assert.IsTrue(QuestTrackerLog.IsEligible(g, Character().Stamp("HollyQuestA")), "in progress while the event is Off");
            Assert.IsTrue(QuestTrackerLog.IsEligible(Guide("Plain", new[] { Step("a", Stamp("PlainA")) }, levelMin: 1), new FakeTrackerFacts { Level = 10 }.WorldQuest("PlainDone")));
        }

        [TestMethod]
        public void TheRandomPicker_SkipsAClosedSeasonalGuide_AndOffersItOnceTheEventIsOn()
        {
            var guides = new[] { Seasonal(), Guide("Plain", new[] { Step("a", Stamp("PlainA")) }, levelMin: 1, levelRec: 10) };
            var f = Character().WorldQuest("PlainDone");

            CollectionAssert.AreEqual(new[] { "Plain" }, QuestRandomPicker.Candidates(guides, f, null, null).Select(g => g.Id).ToArray());
            CollectionAssert.AreEqual(new[] { "HollyQuest", "Plain" }, QuestRandomPicker.Candidates(guides, f.EventOn(Holly), null, null).Select(g => g.Id).ToArray());
        }

        // ---- the chain --------------------------------------------------------------------------------------------------

        private static QuestGuide From(params QuestGuideNextCandidate[] candidates)
            => Guide("Ac", new[] { Step("s", Stamp("AcStep")) }, complete: Stamp("AcDone"), title: "Training Academy",
                next: new QuestGuideNext(QuestGuideNextOn.Complete, candidates));

        [TestMethod]
        public void TheChain_SkipsAClosedSeasonalCandidate_LikeALockedOne_ButNotAStartedRun()
        {
            var from = From(new QuestGuideNextCandidate("HollyQuest", null), new QuestGuideNextCandidate("Plain", null));
            var holly = Seasonal();
            var plain = Guide("Plain", new[] { Step("s", Stamp("PlainStep")) }, levelMin: 1);
            var catalog = Catalog(from, holly, plain);

            Assert.AreEqual("Plain", QuestTrackerChain.NextGuide(from, QuestGuideNextOn.Complete, 0x1234, catalog, new FakeTrackerFacts()).Id, "event Off: skipped");
            Assert.AreEqual("HollyQuest", QuestTrackerChain.NextGuide(from, QuestGuideNextOn.Complete, 0x1234, catalog, new FakeTrackerFacts().EventOn(Holly)).Id, "event On: first in file order");
            Assert.AreEqual("HollyQuest", QuestTrackerChain.NextGuide(from, QuestGuideNextOn.Complete, 0x1234, catalog, new FakeTrackerFacts().Stamp("HollyQuestA")).Id, "in progress: never gated");
        }

        // ---- the chat Track ----------------------------------------------------------------------------------------------

        private sealed class Rig
        {
            public readonly List<string> Said = new();
            public readonly FakeTrackerFacts Facts = Character();
            public string Primary;
            public int Resyncs;
            public QuestGuideCatalog Catalog = QuestGuideCatalog.Empty;
            public ushort? Landblock;

            public void Run(string sub, string arg = "")
                => QuestTrackerCommandService.Run(new QuestTrackerCommandEnvironment
                {
                    Facts = Facts,
                    ReadPrimary = () => Primary,
                    WritePrimary = v => Primary = v,
                    Say = Said.Add,
                    ResyncFeed = () => Resyncs++,
                    Enabled = () => true,
                    Catalog = () => Catalog,
                    NowUnix = () => (uint)Facts.NowUnix,
                    Landblock = () => Landblock,
                }, sub, arg);
        }

        [TestMethod]
        public void Track_AClosedSeasonalGuide_IsRefused_WithTheSeasonLine_AndWritesNothing()
        {
            var r = new Rig { Primary = "v1|Keep", Catalog = Catalog(Seasonal()) };

            r.Run("track", "HollyQuest");

            Assert.AreEqual("v1|Keep", r.Primary);
            Assert.AreEqual(0, r.Resyncs);
            Assert.AreEqual("Holly Jolly Helper is a seasonal quest and is out of season (not scheduled this year).", r.Said.Single());
        }

        [TestMethod]
        public void Track_ASeasonalGuide_TracksWhileTheEventIsOn_AndForAnInProgressRun()
        {
            var open = new Rig { Catalog = Catalog(Seasonal()) };
            open.Facts.EventOn(Holly);
            open.Run("track", "HollyQuest");
            Assert.AreEqual("v1|HollyQuest", open.Primary);

            var running = new Rig { Catalog = Catalog(Seasonal()) };
            running.Facts.Stamp("HollyQuestA");
            running.Run("track", "HollyQuest");
            Assert.AreEqual("v1|HollyQuest", running.Primary, "in progress with the event Off");
        }

        [TestMethod]
        public void Track_TheOrderIsAreaThenLockedThenSeason()
        {
            var sets = new Dictionary<string, IReadOnlyList<ushort>> { ["here"] = new ushort[] { 0x7202 } };
            var gate = new QuestCondition[] { Stamp("Flag") };

            // Locked and closed: the Locked line wins.
            var locked = new Rig { Catalog = Catalog(Seasonal(requires: gate)) };
            locked.Run("track", "HollyQuest");
            Assert.AreEqual("Holly Jolly Helper needs an earlier quest first.", locked.Said.Single());

            // Area and closed: the area line wins.
            var area = new Rig { Catalog = Catalog(Seasonal(untrack: "here", sets: sets)), Landblock = 0x1234 };
            area.Run("track", "HollyQuest");
            Assert.AreEqual("Holly Jolly Helper can only be tracked inside its area.", area.Said.Single());

            // Unlocked: now the season line shows.
            var season = new Rig { Catalog = Catalog(Seasonal(requires: gate)) };
            season.Facts.Stamp("Flag");
            season.Run("track", "HollyQuest");
            StringAssert.Contains(season.Said.Single(), "out of season");
        }

        // ---- /quest log and /quest next -----------------------------------------------------------------------------------

        [TestMethod]
        public void Log_ShowsTheSeasonStateWord_LockedWinsDoneWins_AndAnOpenOrStartedGuideIsUnchanged()
        {
            var gate = new QuestCondition[] { Stamp("Flag") };
            var r = new Rig
            {
                Catalog = Catalog(
                    Seasonal("Closed", "Closed One"),
                    Seasonal("LockedToo", "Locked Too", requires: gate),
                    Seasonal("Running", "Running One"),
                    Seasonal("Finished", "Finished One"),
                    Seasonal("OnNow", "On Now", ev: "OtherEvent")),
            };
            r.Facts.Stamp("RunningA").Stamp("FinishedDone").EventOn("OtherEvent");

            r.Run("log");

            string Line(string id) => r.Said.Single(l => l.Contains($"[{id}]"));
            StringAssert.EndsWith(Line("Closed"), "out of season (not scheduled)");
            StringAssert.EndsWith(Line("LockedToo"), "locked (needs an earlier quest)");
            StringAssert.EndsWith(Line("Running"), "started");
            StringAssert.EndsWith(Line("Finished"), "done");
            Assert.IsFalse(Line("OnNow").Contains("out of season"), "event On");
        }

        [TestMethod]
        public void Next_ANotStartedTrackedGuideOutOfSeason_AndAnInProgressRunWhoseEventStopped_GetTheirNotes()
        {
            var notStarted = new Rig { Primary = "v1|HollyQuest", Catalog = Catalog(Seasonal()) };
            notStarted.Run("next");
            Assert.AreEqual("Holly Jolly Helper", notStarted.Said[0]);
            Assert.AreEqual("Not open yet: out of season (not scheduled).", notStarted.Said[1]);

            var running = new Rig { Primary = "v1|HollyQuest", Catalog = Catalog(Seasonal()) };
            running.Facts.Stamp("HollyQuestA");
            running.Run("next");
            Assert.AreEqual(QuestSeason.InProgressNote, running.Said[1]);
            Assert.AreEqual("Out of season: this quest's NPCs are gone until the event returns.", QuestSeason.InProgressNote);

            var open = new Rig { Primary = "v1|HollyQuest", Catalog = Catalog(Seasonal()) };
            open.Facts.EventOn(Holly).Stamp("HollyQuestA");
            open.Run("next");
            Assert.IsFalse(open.Said.Any(l => l.Contains("season")), "in season: no note");
        }

        // ---- the boot diagnostic -----------------------------------------------------------------------------------------

        [TestMethod]
        public void SeasonFindings_NamesEveryGuideWhoseEventIsNotInTheWorld_AndNothingElse()
        {
            var guides = new[] { Seasonal("Known", ev: Holly), Seasonal("Typo", ev: "HollyJollyHelperEvnt"), Guide("Plain", new[] { Step("a", Stamp("PlainA")) }) };

            var found = QuestGuideCatalog.SeasonFindings(guides, name => name == Holly);

            Assert.AreEqual(1, found.Count);
            StringAssert.StartsWith(found[0], "Typo: $.season.event 'HollyJollyHelperEvnt' is not an event");
            Assert.AreEqual(0, QuestGuideCatalog.SeasonFindings(guides, _ => true).Count);
        }
    }
}
