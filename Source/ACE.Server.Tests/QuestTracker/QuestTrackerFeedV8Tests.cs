using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using ACE.Server.QuestTracker;
using ACE.Server.QuestTracker.Portals.Nav;
using ACE.Server.Tests.QuestTracker.Portals;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>The kill task list of a v8 session (Docs/WebClient/quest-tracker-v8.md): what is sent, when, and what a request does with it.</summary>
    [TestClass]
    public class QuestTrackerFeedV8Tests
    {
        private const int Delta = 72000;

        private sealed record Msg(int Part, int Parts, List<Row> Rows)
        {
            public Row One => Rows.Single();
            public Row Of(string id) => Rows.Single(r => r.Id == id);
        }

        private sealed record Row(KillTaskState State, KillTaskRowFlags Flags, uint Touched, uint TurnedIn, uint Available, string Id, string Title,
            string Npc, string Text, List<(int Have, int Need, string Label)> Counters);

        private static Msg Parse(byte[] b)
        {
            Assert.AreEqual(8, b[4], "a kind 8");
            var rows = new List<Row>();
            var p = 14;

            for (var n = 0; n < BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(6)); n++)
            {
                var end = p + 2 + BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(p));
                p += 2;
                var state = (KillTaskState)b[p];
                var flags = (KillTaskRowFlags)b[p + 1];
                var touched = BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(p + 2));
                var turnedIn = BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(p + 6));
                var available = BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(p + 10));
                int counterCount = b[p + 14];
                p += 16;

                string Str()
                {
                    var length = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(p));
                    var s = Encoding.UTF8.GetString(b, p + 2, length);
                    p += 2 + length;
                    return s;
                }

                var id = Str();
                var title = Str();
                var npc = Str();
                var text = Str();
                var counters = new List<(int, int, string)>();

                for (var i = 0; i < counterCount; i++)
                {
                    int have = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(p));
                    int need = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(p + 2));
                    p += 4;
                    counters.Add((have, need, Str()));
                }

                Assert.AreEqual(end, p);
                rows.Add(new Row(state, flags, touched, turnedIn, available, id, title, npc, text, counters));
            }

            Assert.AreEqual(b.Length, p);
            return new Msg(b[12], b[13], rows);
        }

        private sealed class Names : IKillTaskNames
        {
            public bool Ready { get; set; }
            public string Creature(string stamp) => Ready ? "Creature of " + stamp : null;
            public string Npc(int wcid) => Ready ? "Npc " + wcid : null;
        }

        private static QuestGuide Hunt(string id = "Hunt", QuestLocation pin = null)
            => Guide(id, new[]
            {
                Step("start", Stamp(id + "Count"), npc: 5),
                Step("kill", Count(id + "Count", 50), pin: pin),
                Step("return", Stamp(id + "Wait"), npc: 6),
            }, Stamp(id + "Wait"), title: id + " title", giver: new QuestGuideGiver(5, "Hunter"), levelRec: 10);

        private static QuestGuide Plain(string id = "Plain", QuestGuideNext next = null, string untrackOnLeave = null)
            => Guide(id, new[] { Step("talk", Stamp(id + "Talked")), Step("end", Stamp(id + "Done")) }, title: id + " title", next: next, untrackOnLeave: untrackOnLeave, levelRec: 10,
                sets: untrackOnLeave == null ? null : new Dictionary<string, IReadOnlyList<ushort>> { [untrackOnLeave] = new ushort[] { (ushort)(Fx.Holtburg) } });

        private static QuestGuide Golem()
            => Guide("Golem", new[] { Step("start", Stamp("OnGolem")), Step("kill", Count("GolemDead", 10)), Step("return", Item(27271)) }, AllSteps(), killTask: true);

        private static void Rows(FakeTrackerFacts f, string id)
            => f.WorldRow(id + "Count", 50, 0).WorldQuest(id + "Count").WorldRow(id + "Wait", -1, Delta).WorldQuest(id + "Wait");

        private static FeedRig Rig(params QuestGuide[] guides)
        {
            var rig = new FeedRig { Catalog = Catalog(guides) };

            foreach (var g in guides)
                Rows(rig.Facts, g.Id);

            rig.Feed.SetClientVersion(8);
            return rig;
        }

        private static List<Msg> Sent8(FeedRig rig) => rig.Sent.Where(b => b[4] == 8).Select(Parse).ToList();

        private static Msg One8(FeedRig rig)
        {
            var sent = Sent8(rig);
            Assert.AreEqual(1, sent.Count, "one kind 8");
            return sent[0];
        }

        /// <summary>A stamp write as QuestManager makes it: the row, then the hook.</summary>
        private static void Write(FeedRig rig, string stamp, int solves)
        {
            rig.Facts.Stamp(stamp, solves);
            rig.Feed.OnQuestChanged(stamp);
        }

        private static void Ask(FeedRig rig, QuestTrackerOp op, string id = "", uint mask = 0)
        {
            rig.Feed.HandleRequest(new QuestTrackerRequest(op, 0, id, 0, mask));
            rig.Tick(250);
        }

        private static void Started(FeedRig rig)
        {
            rig.Tick();
            rig.Sent.Clear();
        }

        // ---- the list and the changes ------------------------------------------------------------------------------------

        [TestMethod]
        public void Subscribe_SendsTheTrackerThenTheList()
        {
            var rig = Rig(Hunt(), Plain());
            rig.Facts.Stamp("HuntCount", 3);
            rig.Tick();

            Assert.AreEqual(0, rig.Sent[0][4], "tracker first");
            Assert.AreEqual(8, rig.Sent[1][4], "then the list");
            var list = One8(rig);
            Assert.AreEqual((0, 1), (list.Part, list.Parts));
            Assert.AreEqual(KillTaskState.InProgress, list.One.State);
            Assert.AreEqual("Hunt title", list.One.Title);
            CollectionAssert.AreEqual(new[] { (3, 50, "") }, list.One.Counters);
            Assert.AreEqual(8u, BinaryPrimitives.ReadUInt32LittleEndian(rig.Sent[1]));

            // A second Subscribe sends the whole list again.
            rig.Sent.Clear();
            rig.Feed.SetClientVersion(8);
            rig.Tick(10);
            Assert.AreEqual(1, One8(rig).Parts);
        }

        [TestMethod]
        public void NothingTaken_IsAnEmptyList()
        {
            var rig = Rig(Hunt());
            rig.Tick();

            var list = One8(rig);
            Assert.AreEqual((0, 1, 0), (list.Part, list.Parts, list.Rows.Count));
        }

        [TestMethod]
        public void AHookOnlyMarks_AndAKillSendsOneChangedRow()
        {
            var rig = Rig(Hunt(), Hunt("Other"));
            rig.Facts.Stamp("HuntCount", 3).Stamp("OtherCount", 1);
            Started(rig);
            var evaluations = rig.Feed.KillTasks.EvaluationCount;

            Write(rig, "HuntCount", 4);
            Assert.AreEqual(evaluations, rig.Feed.KillTasks.EvaluationCount, "the hook evaluates nothing");
            Assert.AreEqual(0, rig.Sent.Count, "and sends nothing");

            rig.Tick(250);

            var change = One8(rig);
            Assert.AreEqual((0, 0), (change.Part, change.Parts));
            Assert.AreEqual(("Hunt", 4), (change.One.Id, change.One.Counters[0].Have));
            Assert.AreEqual(evaluations + 1, rig.Feed.KillTasks.EvaluationCount, "only the task that reads the stamp");
        }

        [TestMethod]
        public void NothingMarked_NothingIsEvaluated()
        {
            var rig = Rig(Hunt(), Hunt("Other"));
            rig.Facts.Stamp("HuntCount", 3);
            Started(rig);
            var evaluations = rig.Feed.KillTasks.EvaluationCount;

            for (var i = 0; i < 100; i++)
                rig.Tick(250);

            rig.Feed.OnQuestChanged("SomethingElse");
            rig.Tick(250);

            Assert.AreEqual(evaluations, rig.Feed.KillTasks.EvaluationCount);
            Assert.AreEqual(0, Sent8(rig).Count);
        }

        [TestMethod]
        public void FiveKillsInsideTheWindow_AreOneMessage_WithTheLastCount()
        {
            var rig = Rig(Hunt());
            rig.Facts.Stamp("HuntCount", 0);
            Started(rig);

            for (var i = 1; i <= 5; i++)
            {
                Write(rig, "HuntCount", i);
                rig.Tick(40);
            }

            Assert.AreEqual(0, Sent8(rig).Count, "inside the window");
            rig.Tick(100);
            Assert.AreEqual(5, One8(rig).One.Counters[0].Have);
        }

        [TestMethod]
        public void OneKillCreditingThreeTasks_IsOneChange()
        {
            var rig = Rig(Hunt("A"), Hunt("B"), Hunt("C"));
            rig.Facts.Stamp("ACount", 1).Stamp("BCount", 1).Stamp("CCount", 1);
            Started(rig);

            Write(rig, "ACount", 2);
            Write(rig, "BCount", 2);
            Write(rig, "CCount", 2);
            rig.Tick(250);

            CollectionAssert.AreEquivalent(new[] { "A", "B", "C" }, One8(rig).Rows.Select(r => r.Id).ToArray());
        }

        [TestMethod]
        public void AnUnchangedRow_IsNotSentAgain_ButTrackSendsIt_AndWritesNothing()
        {
            var rig = Rig(Hunt());
            rig.Facts.Stamp("HuntCount", 3);
            Started(rig);

            rig.Feed.OnQuestChanged("HuntCount");
            rig.Tick(250);
            Assert.AreEqual(0, Sent8(rig).Count);

            Ask(rig, QuestTrackerOp.Track, "Hunt");

            Assert.AreEqual(3, One8(rig).One.Counters[0].Have);
            Assert.IsNull(rig.Primary, "a kill task is not tracked as the quest");
            Assert.AreEqual(0, rig.Writes.Count);
            Assert.AreEqual(1, rig.Sent.Count(b => b[4] == 0), "the usual tracker update follows");
        }

        [TestMethod]
        public void TrackOfATaskNotTaken_ShowsItForTheSession()
        {
            var rig = Rig(Hunt());
            Started(rig);

            Ask(rig, QuestTrackerOp.Track, "Hunt");

            var row = One8(rig).One;
            Assert.AreEqual(KillTaskState.NotTaken, row.State);
            Assert.AreEqual("Hunter", row.Npc);
            Assert.IsNull(rig.Primary);

            rig.Sent.Clear();
            rig.Feed.SetClientVersion(8);
            rig.Tick(10);
            Assert.AreEqual(KillTaskState.NotTaken, One8(rig).One.State, "a later list still holds it");

            // Taken, then abandoned: it stays on the list for the session rather than being dropped.
            rig.Sent.Clear();
            Write(rig, "HuntCount", 0);
            rig.Tick(250);
            Assert.AreEqual(KillTaskState.InProgress, One8(rig).One.State);
            rig.Sent.Clear();
            rig.Facts.Erase("HuntCount");
            rig.Feed.OnQuestChanged("HuntCount");
            rig.Tick(250);
            Assert.AreEqual(KillTaskState.NotTaken, One8(rig).One.State);
        }

        // ---- the clock ---------------------------------------------------------------------------------------------------

        [TestMethod]
        public void TurnedInOnCooldownReadyAgainAndGone_ArriveOnTheClockAlone()
        {
            var rig = Rig(Hunt());
            var f = rig.Facts;
            f.Stamp("HuntCount", 50);
            Started(rig);

            var turnedInAt = f.NowUnix;
            f.WorldQuest("HuntWait", turnedInAt + Delta);
            Write(rig, "HuntWait", 1);
            rig.Tick(250);
            var row = One8(rig).One;
            Assert.AreEqual((KillTaskState.TurnedIn, (uint)turnedInAt, (uint)(turnedInAt + Delta)), (row.State, row.TurnedIn, row.Available));

            void After(long unix, KillTaskState state)
            {
                rig.Sent.Clear();
                f.NowUnix = unix - 1;
                rig.Tick(250);
                Assert.AreEqual(0, Sent8(rig).Count, "nothing a second early, before " + state);
                f.NowUnix = unix;
                rig.Tick(250);
                Assert.AreEqual(state, One8(rig).One.State);
            }

            After(turnedInAt + KillTaskEvaluator.TurnedInSeconds, KillTaskState.OnCooldown);
            After(turnedInAt + Delta, KillTaskState.ReadyAgain);
            After(turnedInAt + Delta + KillTaskEvaluator.ReadyAgainSeconds, KillTaskState.Gone);

            var gone = One8(rig).One;
            Assert.AreEqual(("Hunt", "", "", 0u, 0u, 0), (gone.Id, gone.Title, gone.Npc, gone.Touched, gone.TurnedIn, gone.Counters.Count));
        }

        [TestMethod]
        public void APartTurnIn_DropsItsCounterWhenTheDoneStampsTimerEnds()
        {
            var guide = Guide("Gurog", new[]
            {
                Step("start", All(Stamp("A"), Stamp("B"))),
                Step("hunt", All(Any(Count("A", 20), Stamp("ADone")), Any(Count("B", 20), Stamp("BDone")))),
                Step("return", All(Stamp("ADone"), Stamp("BDone"))),
            }, All(Stamp("ADone"), Stamp("BDone")), cooldownStamp: "BDone", killTask: true);
            var rig = Rig(guide);
            var f = rig.Facts;
            f.WorldRow("ADone", -1, Delta).WorldQuest("ADone", f.NowUnix + Delta).Stamp("ADone", 1).Stamp("B", 3);
            rig.Tick();
            Assert.AreEqual(20, One8(rig).One.Counters[0].Have);
            rig.Sent.Clear();

            f.NowUnix += Delta;
            rig.Tick(250);

            Assert.AreEqual(0, One8(rig).One.Counters[0].Have);
        }

        [TestMethod]
        public void CounterCleared_AReadyTaskWhoseCounterGoes_ReadsTurnedIn_AndRemembersWhen()
        {
            var rig = Rig(Golem());
            var f = rig.Facts;
            f.Stamp("OnGolem").Stamp("GolemDead", 10).Items(27271, 1);
            rig.Tick();
            Assert.AreEqual(KillTaskState.Ready, One8(rig).One.State);
            rig.Sent.Clear();

            var at = f.NowUnix;
            f.Erase("GolemDead").Items(27271, 0);
            rig.Feed.OnQuestChanged("GolemDead");
            rig.Feed.OnItemChanged(27271u);
            rig.Tick(250);

            var row = One8(rig).One;
            Assert.AreEqual((KillTaskState.TurnedIn, (uint)at), (row.State, row.TurnedIn));

            // Taken again: the last turn-in is still sent.
            rig.Sent.Clear();
            f.NowUnix += 120;
            f.Stamp("GolemDead", 0);
            rig.Feed.OnQuestChanged("GolemDead");
            rig.Tick(250);
            var again = One8(rig).One;
            Assert.AreEqual((KillTaskState.InProgress, (uint)at), (again.State, again.TurnedIn));
        }

        [TestMethod]
        public void CounterCleared_AnAbandonedTask_IsNotATurnIn()
        {
            var rig = Rig(Golem());
            rig.Facts.Stamp("OnGolem").Stamp("GolemDead", 4);
            Started(rig);

            rig.Facts.Erase("GolemDead").Erase("OnGolem");
            rig.Feed.OnQuestsChanged(new[] { "GolemDead", "OnGolem" });
            rig.Tick(250);

            Assert.AreEqual(KillTaskState.Gone, One8(rig).One.State);
        }

        // ---- npc, text, names --------------------------------------------------------------------------------------------

        private static FakePlacements Placed(params uint[] wcids)
        {
            var placements = new FakePlacements();

            foreach (var wcid in wcids)
                placements.Map[wcid] = new List<WcidPlacement> { new(Fx.OutCell(Fx.Holtburg), 10f, 10f, 0f) };

            return placements;
        }

        private static FeedRig Rig(FakePlacements placements, params QuestGuide[] guides)
        {
            var rig = new FeedRig(placements: placements) { Catalog = Catalog(guides) };

            foreach (var g in guides)
                Rows(rig.Facts, g.Id);

            rig.Feed.SetClientVersion(8);
            return rig;
        }

        /// <summary>Whether op 3 finds a route for this row's task right now: the other half of the Directions flag.</summary>
        private static bool Routes(FeedRig rig, string id)
            => NavTargets.ForKillTask(KillTaskCatalog.Of(rig.Catalog).Get(id), rig.Facts, rig.Where, rig.Planner).State == NavLookupState.Found;

        private static void AssertDirections(FeedRig rig, Row row, bool expected, string why)
        {
            Assert.AreEqual(expected, (row.Flags & KillTaskRowFlags.Directions) != 0, why);
            Assert.AreEqual(expected, Routes(rig, row.Id), why + " (op 3 agrees)");
        }

        [TestMethod]
        public void AnNpcWithNoPlacement_HasNoDirections_ButTheGiverStandsInForTheTake()
        {
            var rig = Rig(Placed(5), Hunt());
            rig.Facts.Stamp("HuntCount", 10);
            rig.Tick();
            AssertDirections(rig, One8(rig).One, false, "the kill step has no place");

            rig.Sent.Clear();
            Write(rig, "HuntCount", 50);
            rig.Tick(250);
            AssertDirections(rig, One8(rig).One, false, "npc 6 is placed nowhere, and the giver does not stand in for a turn-in");

            // The taking step names an npc placed nowhere; the giver is placed.
            var guide = Guide("Away", new[] { Step("start", Stamp("AwayCount"), npc: 7), Step("kill", Count("AwayCount", 5)), Step("return", Stamp("AwayWait"), npc: 7) },
                Stamp("AwayWait"), giver: new QuestGuideGiver(5, "Hunter"), levelRec: 10);
            var away = Rig(Placed(5), guide);
            Started(away);
            Ask(away, QuestTrackerOp.Track, "Away");
            AssertDirections(away, One8(away).One, true, "the giver stands in");
        }

        [TestMethod]
        public void AStepPlacedOnlyByCoordinates_HasDirections()
        {
            var turnIn = new QuestGuideStep("return", "Report at 30.7N, 27.8E.", Stamp("HuntWait"), null, null, Array.Empty<QuestLocation>(), false);
            var guide = Guide("Hunt", new[] { Step("start", Stamp("HuntCount"), npc: 5), Step("kill", Count("HuntCount", 50)), turnIn }, Stamp("HuntWait"),
                giver: new QuestGuideGiver(5, "Hunter"), levelRec: 10);
            var rig = Rig(Placed(), guide);
            rig.Facts.Stamp("HuntCount", 50);
            rig.Tick();

            var row = One8(rig).One;
            AssertDirections(rig, row, true, "coordinates are a place");
            Assert.AreEqual(("", "Report at 30.7N, 27.8E."), (row.Npc, row.Text));
        }

        // ---- finding P1: a tracked task that can be done again --------------------------------------------------------------

        [TestMethod]
        public void ATrackedTaskWithNoTimerTurnedIn_ShowsNotTaken_WithDirections_UnlessOnceOnly()
        {
            foreach (var once in new[] { false, true })
            {
                var guide = Guide("Hunt", new[] { Step("start", Stamp("HuntCount"), npc: 5), Step("kill", Count("HuntCount", 50)), Step("return", Stamp("HuntWait"), npc: 6) },
                    Stamp("HuntWait"), giver: new QuestGuideGiver(5, "Hunter"), levelRec: 10, kind: once ? QuestGuideRepeat.Once : null);
                var rig = Rig(Placed(5, 6), guide);
                rig.Facts.WorldRow("HuntWait", -1, 0).Stamp("HuntWait", 1, rig.Facts.NowUnix - 120);
                Started(rig);

                Ask(rig, QuestTrackerOp.Track, "Hunt");

                var row = One8(rig).One;
                Assert.AreEqual(once ? KillTaskState.Gone : KillTaskState.NotTaken, row.State, $"once {once}");

                if (!once)
                    AssertDirections(rig, row, true, "it can be taken again");
                else
                    Assert.IsFalse(Routes(rig, "Hunt"), "a once-only task stays gone");
            }
        }

        // ---- finding P2/P3: one grouped load, then each npc on its own --------------------------------------------------------

        private static QuestGuide Other()
            => Guide("Other", new[] { Step("start", Stamp("OtherCount"), npc: 7), Step("kill", Count("OtherCount", 5)), Step("return", Stamp("OtherWait"), npc: 7) },
                Stamp("OtherWait"), levelRec: 10);

        [TestMethod]
        public void TheNpcsAreLoadedInOneGo_AndRowsAlreadySentGetTheirFlagInOneChange()
        {
            var placements = Placed(5, 6, 7);
            var work = new List<Action>();
            var rig = Rig(placements, Hunt(), Other());
            rig.Background = work.Add;
            rig.Facts.Stamp("HuntCount", 50).Stamp("OtherCount", 5);
            rig.Tick();

            Assert.IsTrue(One8(rig).Rows.All(r => r.Flags == 0), "the load has not run yet");
            Assert.AreEqual(0, placements.Asked.Count, "and no npc is asked about on its own before it");
            rig.Sent.Clear();
            rig.Tick(250);
            Assert.AreEqual(1, work.Count, "asked for once, not per tick");

            work[0]();
            rig.Tick(250);

            var change = One8(rig);
            Assert.AreEqual((0, 0), (change.Part, change.Parts), "a change of the rows, not a new list");
            CollectionAssert.AreEquivalent(new[] { "Hunt", "Other" }, change.Rows.Select(r => r.Id).ToArray());
            Assert.IsTrue(change.Rows.All(r => (r.Flags & KillTaskRowFlags.Directions) != 0));
            CollectionAssert.AreEquivalent(new uint[] { 5, 6, 7 }, placements.Primed.Single().ToArray());

            rig.Sent.Clear();

            for (var i = 0; i < 20; i++)
                rig.Tick(250);

            Assert.AreEqual(0, Sent8(rig).Count, "once");
        }

        [TestMethod]
        public void OneNpcThatNeverLoads_HoldsUpNoOtherRow_AndArrivesAloneIfItDoes()
        {
            var placements = Placed(5, 6, 7);
            placements.Loading.Add(6);
            var rig = Rig(placements, Hunt(), Other());
            rig.Facts.Stamp("HuntCount", 50).Stamp("OtherCount", 5);
            rig.Tick();

            var list = One8(rig);
            Assert.AreEqual((KillTaskRowFlags)0, list.Of("Hunt").Flags, "npc 6 is not in");
            AssertDirections(rig, list.Of("Other"), true, "the others are not held up");
            rig.Sent.Clear();

            for (var i = 0; i < 40; i++)
                rig.Tick(250);

            Assert.AreEqual(0, Sent8(rig).Count, "nothing is sent again while it stays out");

            placements.Loading.Clear();
            rig.Tick(250);

            var change = One8(rig);
            Assert.AreEqual(("Hunt", 0), (change.One.Id, change.Parts));
            AssertDirections(rig, change.One, true, "now in");
        }

        [TestMethod]
        public void AFailingGroupedLoad_IsTriedAgainWithABackOff_NotEveryTick()
        {
            var placements = Placed(5, 6);
            placements.PrimeFails = true;
            var rig = Rig(placements, Hunt());
            rig.Facts.Stamp("HuntCount", 50);
            rig.Tick();
            Assert.AreEqual((KillTaskRowFlags)0, One8(rig).One.Flags);

            for (var i = 0; i < 240; i++)
                rig.Tick(250);

            Assert.IsTrue(placements.Primed.Count is >= 3 and <= 6, $"{placements.Primed.Count} tries in a minute");

            rig.Sent.Clear();
            placements.PrimeFails = false;
            rig.Tick(QuestTrackerFeed.KillTaskPlacesMaxRetryMs);
            rig.Tick(250);

            AssertDirections(rig, One8(rig).One, true, "the retry got it");
        }

        [TestMethod]
        public void TheShippedCatalogsNpcs_AreOneLoad()
        {
            var catalog = QuestGuideCatalog.Load(ShippedGuides.Folder());
            var placements = Placed();
            var rig = new FeedRig(placements: placements) { Catalog = catalog };
            rig.Feed.SetClientVersion(8);

            for (var i = 0; i < 4; i++)
                rig.Tick(250);

            var wcids = KillTaskCatalog.Of(catalog).Tasks
                .SelectMany(t => t.Guide.Steps.Where(x => !x.Optional).Select(x => x.Npc ?? 0).Append(t.Guide.Giver?.Wcid ?? 0))
                .Where(w => w > 0).Select(w => (uint)w).Distinct().ToArray();
            Assert.AreEqual(1, placements.Primed.Count);
            CollectionAssert.IsSubsetOf(wcids, placements.Primed[0]);
            Assert.IsTrue(wcids.Length > 100, "the control: there is plenty to load");
        }

        // ---- finding Q2: the chat commands of a v8 web session ----------------------------------------------------------------

        private static QuestTrackerCommandEnvironment Commands(FeedRig rig, List<string> said, bool web = true) => new()
        {
            Facts = rig.Facts,
            ReadPrimary = () => rig.Primary,
            WritePrimary = v => rig.Primary = v,
            Say = said.Add,
            ResyncFeed = rig.Feed.Resync,
            Enabled = () => true,
            Catalog = () => rig.Catalog,
            Rng = () => 0.0,
            Web = web ? rig.Feed : null,
        };

        [TestMethod]
        public void QuestTrackOfAKillTask_InAV8Session_ShowsItsRow_AndLeavesTheQuestAlone()
        {
            var said = new List<string>();
            var rig = Rig(Hunt(), Plain());
            rig.Primary = "v1|Plain";
            Started(rig);

            QuestTrackerCommandService.Run(Commands(rig, said), "track", "Hunt");
            rig.Tick(250);

            Assert.AreEqual("v1|Plain", rig.Primary);
            Assert.AreEqual(KillTaskState.NotTaken, One8(rig).One.State);
            Assert.AreEqual("Tracking: Hunt title. It is a kill task, shown in your Kill Tasks window.", said.Single());

            // A quest that is not a kill task is tracked as ever.
            said.Clear();
            QuestTrackerCommandService.Run(Commands(rig, said), "track", "Plain");
            Assert.AreEqual("v1|Plain", rig.Primary);
            Assert.AreEqual("Tracking: Plain title. /quest next shows your steps.", said.Single());
        }

        [TestMethod]
        public void TheCommands_WithoutAV8Session_AreAsBefore()
        {
            foreach (var version in new uint?[] { null, 7 })
            {
                var said = new List<string>();
                var rig = Rig(Hunt());
                rig.Feed.SetClientVersion(version ?? 8);
                Started(rig);

                QuestTrackerCommandService.Run(Commands(rig, said, web: version != null), "track", "Hunt");
                Assert.AreEqual("v1|Hunt", rig.Primary, $"{version}");
                Assert.AreEqual("Tracking: Hunt title. /quest next shows your steps.", said.Single());

                rig.Primary = null;
                said.Clear();
                QuestTrackerCommandService.Run(Commands(rig, said, web: version != null), "random", "");
                Assert.AreEqual("v1|Hunt", rig.Primary, $"{version}");
            }
        }

        // ---- finding Q5: a reload that gives a counter a guide ----------------------------------------------------------------

        [TestMethod]
        public void AfterAReload_ACounterThatNowHasAGuide_HasOneRow()
        {
            var rig = Rig(Hunt());
            Rows(rig.Facts, "New");
            Started(rig);
            rig.Facts.Stamp("NewCount", 3);
            rig.Feed.OnLooseKillCount("NewCount", "Sample Drudge", 3, 50);
            rig.Tick(250);
            Assert.AreEqual("#NewCount", One8(rig).One.Id);

            rig.Sent.Clear();
            rig.Catalog = Catalog(Hunt(), Hunt("New"));
            rig.Tick(250);

            Assert.AreEqual("New", One8(rig).One.Id);
        }

        /// <summary>
        /// Every shipped task, driven through its states over placements that leave about a third of the NPCs placed nowhere: no row offers a
        /// route that op 3 answers with "nowhere", and none that op 3 can route lacks the flag.
        /// </summary>
        [TestMethod]
        public void ForEveryShippedTaskAndState_TheFlagAndOp3Agree()
        {
            var catalog = QuestGuideCatalog.Load(ShippedGuides.Folder());
            var tasks = KillTaskCatalog.Of(catalog).Tasks;
            var placements = Placed(tasks.SelectMany(t => t.Guide.Steps.Select(s => s.Npc ?? 0).Append(t.Guide.Giver?.Wcid ?? 0))
                .Where(w => w > 0 && w % 3 != 0).Select(w => (uint)w).Distinct().ToArray());
            var seen = new HashSet<KillTaskState>();
            var flagged = 0;
            var unflagged = 0;

            foreach (var state in new[] { "untouched", "taken", "counted", "finished", "cooling", "ready-again", "long-ago" })
            {
                var rig = new FeedRig(placements: placements) { Catalog = catalog };
                var f = rig.Facts;

                foreach (var task in tasks)
                {
                    foreach (var counter in task.Counters)
                        if (state is "taken" or "counted")
                            f.Stamp(counter.Stamp, state == "taken" ? 0 : counter.Need);

                    if (task.Guide.Complete is not StampCondition finish || state is "untouched" or "taken" or "counted")
                        continue;

                    var at = f.NowUnix - (state == "finished" ? 0 : state == "cooling" ? 100 : state == "ready-again" ? Delta + 100 : 10L * Delta);
                    f.Stamp(finish.Stamp, 1, at).WorldRow(finish.Stamp, -1, Delta).WorldQuest(finish.Stamp, at + Delta);

                    if (QuestTrackerEvaluator.CooldownStamp(task.Guide) is string cooldown && cooldown != finish.Stamp)
                        f.Stamp(cooldown, 1, at).WorldRow(cooldown, -1, Delta).WorldQuest(cooldown, at + Delta);
                }

                rig.Feed.SetClientVersion(8);
                rig.Tick();
                rig.Sent.Clear();

                foreach (var task in tasks)
                    rig.Feed.KillTasks.ShowTracked(task);

                rig.Tick(250);

                var rows = Sent8(rig).SelectMany(m => m.Rows).ToList();
                Assert.AreEqual(tasks.Count, rows.Count, state);

                foreach (var row in rows)
                {
                    seen.Add(row.State);

                    if (row.State == KillTaskState.Gone)
                        continue;

                    var flag = (row.Flags & KillTaskRowFlags.Directions) != 0;
                    Assert.AreEqual(Routes(rig, row.Id), flag, $"{state}: {row.Id} ({row.State})");

                    var guide = catalog.Get(row.Id);
                    var take = guide.Steps.First(x => !x.Optional);

                    if (row.State == KillTaskState.NotTaken && take.Npc is int npc && placements.Map.ContainsKey((uint)npc))
                        Assert.IsTrue(flag, $"{state}: {row.Id} has a placed npc to take it from");

                    if (flag)
                        flagged++;
                    else
                        unflagged++;
                }
            }

            CollectionAssert.IsSubsetOf(new[] { KillTaskState.NotTaken, KillTaskState.InProgress, KillTaskState.Ready, KillTaskState.TurnedIn,
                KillTaskState.OnCooldown, KillTaskState.ReadyAgain }, seen.ToArray(), string.Join(" ", seen));
            Assert.IsTrue(flagged > 100 && unflagged > 100, $"both answers occur: {flagged} with, {unflagged} without");
        }

        [TestMethod]
        public void NpcTextAndDirections_FollowTheState()
        {
            var rig = Rig(Placed(5, 6), Hunt());
            rig.Names = new Names { Ready = true };
            var f = rig.Facts;
            f.Stamp("HuntCount", 10);
            rig.Tick();

            var progress = One8(rig).One;
            Assert.AreEqual("Npc 6", progress.Npc, "in progress: who takes the turn-in");
            Assert.AreEqual("", progress.Text, "a kill");
            Assert.AreEqual((KillTaskRowFlags)0, progress.Flags, "the kill step has no pin");

            rig.Sent.Clear();
            Write(rig, "HuntCount", 50);
            rig.Tick(250);
            var ready = One8(rig).One;
            Assert.AreEqual(("Npc 6", "", KillTaskRowFlags.Directions), (ready.Npc, ready.Text, ready.Flags));
        }

        [TestMethod]
        public void NamesArriving_SendTheListAgain()
        {
            var rig = Rig(Hunt());
            var names = new Names();
            rig.Names = names;
            rig.Facts.Stamp("HuntCount", 10);
            rig.Tick();

            var bare = One8(rig).One;
            Assert.AreEqual(("", ""), (bare.Npc, bare.Counters[0].Label));
            rig.Sent.Clear();
            rig.Tick(250);
            Assert.AreEqual(0, Sent8(rig).Count);

            names.Ready = true;
            rig.Tick(250);

            var list = One8(rig);
            Assert.AreEqual(1, list.Parts, "a whole list, not a change");
            Assert.AreEqual(("Npc 6", "Creature of HuntCount"), (list.One.Npc, list.One.Counters[0].Label));
            rig.Sent.Clear();
            rig.Tick(250);
            Assert.AreEqual(0, Sent8(rig).Count, "once");
        }

        // ---- loading, mule, kill switch, reload ----------------------------------------------------------------------------

        [TestMethod]
        public void TheList_WaitsForTheWorldQuestRows()
        {
            var rig = Rig(Hunt());
            rig.Facts.Stamp("HuntCount", 3);
            rig.WarmReady = false;
            rig.Tick();
            rig.Tick(500);
            rig.Tick(500);

            Assert.AreEqual(0, Sent8(rig).Count, "no list built on rows still loading");
            CollectionAssert.IsSubsetOf(new[] { "HuntCount", "HuntWait" }, rig.Warmed);

            // Past the give-up time it asks less often, and still sends nothing until the rows are there.
            rig.Tick(QuestTrackerFeed.LogWarmGiveUpMs);
            rig.Warmed.Clear();
            rig.Tick(QuestTrackerFeed.WorldQuestWarmRetryMs);
            Assert.AreEqual(0, rig.Warmed.Count, "not every half second for ever");

            rig.WarmReady = true;
            rig.Tick(QuestTrackerFeed.FailureRetryMs);
            Assert.AreEqual(1, One8(rig).Rows.Count);
        }

        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public void AMuleOrTemplatedCharacter_GetsAnEmptyList(bool mule)
        {
            var rig = Rig(Hunt());
            rig.Facts.Stamp("HuntCount", 3);

            void Blocked(bool on)
            {
                if (mule)
                    rig.Facts.IsMule = on;
                else
                    rig.Facts.IsPvpTemplate = on;
            }

            Blocked(true);
            rig.Tick();

            var list = One8(rig);
            Assert.AreEqual((1, 0), (list.Parts, list.Rows.Count));
            rig.Sent.Clear();
            Write(rig, "HuntCount", 4);
            rig.Tick(250);
            Assert.AreEqual(0, Sent8(rig).Count);

            Blocked(false);
            rig.Tick(250);
            Assert.AreEqual(4, One8(rig).One.Counters[0].Have);
        }

        [TestMethod]
        public void TheKillSwitch_StopsTheRows_AndTheListFollowsItBackOn()
        {
            var rig = Rig(Hunt());
            rig.Facts.Stamp("HuntCount", 3);
            Started(rig);

            rig.Enabled = false;
            rig.Tick(250);
            Write(rig, "HuntCount", 4);
            rig.Tick(250);
            Assert.AreEqual(2, rig.Sent.Single()[4], "Disabled and nothing else");

            rig.Sent.Clear();
            rig.Enabled = true;
            rig.Tick(250);
            var list = One8(rig);
            Assert.AreEqual((1, 4), (list.Parts, list.One.Counters[0].Have));
        }

        [TestMethod]
        public void AGuideReload_SendsANewList()
        {
            var rig = Rig(Hunt());
            Rows(rig.Facts, "New");
            rig.Facts.Stamp("HuntCount", 3).Stamp("NewCount", 7);
            Started(rig);

            rig.Epoch++;
            rig.Tick(250);
            Assert.AreEqual(1, One8(rig).Parts);

            rig.Sent.Clear();
            rig.Catalog = Catalog(Hunt(), Hunt("New"));
            rig.Tick(250);

            var list = One8(rig);
            Assert.AreEqual(1, list.Parts);
            CollectionAssert.AreEquivalent(new[] { "Hunt", "New" }, list.Rows.Select(r => r.Id).ToArray());

            rig.Sent.Clear();
            Write(rig, "NewCount", 8);
            rig.Tick(250);
            Assert.AreEqual(8, One8(rig).One.Counters[0].Have, "the new catalog's hooks mark");
        }

        // ---- a kill task is never the quest in v8 --------------------------------------------------------------------------

        [TestMethod]
        public void AStoredKillTaskPrimary_ReadsNoQuestInV8_AndItselfInV7()
        {
            var empty = QuestTrackerWire.EncodeTracker(QuestTrackerWireTests.Now, QuestTrackerView.Empty, 8);

            var rig = Rig(Hunt());
            rig.Primary = "v1|Hunt";
            rig.Facts.Stamp("HuntCount", 50).Stamp("HuntWait", 1);
            rig.Tick();

            CollectionAssert.AreEqual(empty, rig.Sent.Single(b => b[4] == 0));
            Assert.AreEqual("v1|Hunt", rig.Primary, "not even the done latch is written");

            var v7 = Rig(Hunt());
            v7.Feed.SetClientVersion(7);
            v7.Primary = "v1|Hunt";
            v7.Facts.Stamp("HuntCount", 3);
            v7.Tick();

            Assert.IsTrue(v7.Sent.Single(b => b[4] == 0).Length > empty.Length);
            Assert.IsNull(v7.Feed.KillTasks);
        }

        // ---- Random offers kill tasks ----------------------------------------------------------------------------------------

        private const string PickLine = "Random quest: Hunt title. It is in the Kill Tasks window.";

        private static (FeedRig Rig, List<string> Said) Randoms(params QuestGuide[] guides)
        {
            var said = new List<string>();
            var rig = new FeedRig(say: said.Add) { Catalog = Catalog(guides) };

            foreach (var g in guides)
                Rows(rig.Facts, g.Id);

            rig.Feed.SetClientVersion(8);
            Started(rig);
            return (rig, said);
        }

        private static KillTaskRowFlags Asked(Row row) => row.Flags & KillTaskRowFlags.Asked;

        private static List<Row> Listed(FeedRig rig)
        {
            rig.Sent.Clear();
            rig.Feed.Resync();
            rig.Feed.SetClientVersion(8);
            rig.Tick(250);
            return Sent8(rig).Where(m => m.Parts > 0).SelectMany(m => m.Rows).ToList();
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void Random_InAV8Session_PicksAKillTask_AndLeavesTheMainQuest(bool filtered)
        {
            var (rig, said) = Randoms(Hunt());
            rig.Primary = "v1|Elsewhere";

            Ask(rig, filtered ? QuestTrackerOp.RandomFiltered : QuestTrackerOp.Random, filtered ? "Hunt" : "");

            var change = One8(rig);
            Assert.AreEqual(("Hunt", KillTaskState.NotTaken, 0), (change.One.Id, change.One.State, change.Parts));
            Assert.AreEqual(KillTaskRowFlags.Asked, Asked(change.One));
            Assert.AreEqual("v1|Elsewhere", rig.Primary);
            Assert.AreEqual(PickLine, said.Single());
        }

        // ---- "any one counter": the row names the species the NPC picked --------------------------------------------------

        /// <summary>A hunt as content shapes it: the task stamp dates the run, one of three counters is stamped at 0, needs differ.</summary>
        private static QuestGuide Species()
            => Guide("Species", new[]
            {
                Step("start", Stamp("SpeciesTask"), npc: 5),
                Step("kill", Any(Count("SpeciesA", 20), Count("SpeciesB", 30), Count("SpeciesC", 40))),
                Step("return", Stamp("SpeciesWait"), npc: 6),
            }, Stamp("SpeciesWait"), resetOn: "SpeciesTask", cooldownStamp: "SpeciesWait", levelRec: 10);

        private static FeedRig SpeciesRig()
        {
            var rig = new FeedRig { Catalog = Catalog(Species()) };
            rig.Names = new Names { Ready = true };
            rig.Facts.WorldRow("SpeciesWait", -1, Delta).WorldQuest("SpeciesWait").WorldRow("SpeciesTask", -1, 0).WorldQuest("SpeciesTask");

            foreach (var species in new[] { "SpeciesA", "SpeciesB", "SpeciesC" })
                rig.Facts.WorldRow(species, -1, 0).WorldQuest(species);

            rig.Feed.SetClientVersion(8);
            return rig;
        }

        private static (int, int, string) Of(string species, int have, int need) => (have, need, "Creature of " + species);

        [TestMethod]
        public void AnyCounter_HoldingOneSpecies_ListsThatOneOnly()
        {
            var rig = SpeciesRig();
            var now = rig.Facts.NowUnix;
            // SpeciesA is left over from an earlier hunt: older than this run's task stamp.
            rig.Facts.Stamp("SpeciesA", 5, now - 100_000).Stamp("SpeciesTask", 1, now - 10).Stamp("SpeciesB", 0, now - 10);
            rig.Tick();

            var row = One8(rig).One;
            CollectionAssert.AreEqual(new[] { Of("SpeciesB", 0, 30) }, row.Counters);
            Assert.IsTrue(row.Flags.HasFlag(KillTaskRowFlags.AnyCounter), "the flag stays with one counter");
            rig.Sent.Clear();

            Write(rig, "SpeciesB", 1);
            rig.Tick(250);
            var after = One8(rig).One;
            CollectionAssert.AreEqual(new[] { Of("SpeciesB", 1, 30) }, after.Counters);
            Assert.AreEqual((row.State, row.Flags, row.Npc), (after.State, after.Flags, after.Npc), "the first kill changes only the count");
            rig.Sent.Clear();

            Write(rig, "SpeciesC", 0);
            rig.Tick(250);
            CollectionAssert.AreEqual(new[] { Of("SpeciesB", 1, 30), Of("SpeciesC", 0, 40) }, One8(rig).One.Counters, "two held, in the task's order");
        }

        [TestMethod]
        public void AnyCounter_HoldingNoSpecies_ListsThemAll()
        {
            var rig = SpeciesRig();
            Started(rig);

            Ask(rig, QuestTrackerOp.Track, "Species");

            var row = One8(rig).One;
            Assert.AreEqual(KillTaskState.NotTaken, row.State);
            CollectionAssert.AreEqual(new[] { Of("SpeciesA", 0, 20), Of("SpeciesB", 0, 30), Of("SpeciesC", 0, 40) }, row.Counters);
        }

        [TestMethod]
        public void EveryShippedAnyCounterTask_HeldAtZero_NamesThatSpeciesAlone()
        {
            var tasks = KillTaskCatalog.Of(QuestGuideCatalog.Load(ShippedGuides.Folder())).Tasks.Where(t => t.AnyCounter).ToList();
            var names = new Names { Ready = true };
            Assert.IsTrue(tasks.Count > 0, "the control: there are such tasks");

            foreach (var task in tasks)
                foreach (var counter in task.Counters)
                {
                    var facts = new FakeTrackerFacts { NowUnix = 2_000_000 };

                    if (task.Guide.Repeat?.ResetOn is string task_stamp)
                        facts.Stamp(task_stamp, 1, facts.NowUnix - 10);

                    facts.Stamp(counter.Stamp, 0, facts.NowUnix - 10);

                    var status = KillTaskEvaluator.Evaluate(task, facts);
                    var view = KillTaskFeed.View(task, status, 0, names, hasPlace: false);
                    var what = $"{task.Guide.Id} holding {counter.Stamp}";

                    Assert.AreEqual(KillTaskState.InProgress, view.State, what);
                    CollectionAssert.AreEqual(new[] { Of(counter.Stamp, 0, counter.Need) },
                        view.Counters.Select(c => ((int)c.Have, (int)c.Need, c.Label)).ToArray(), what);
                }
        }

        // ---- a character that makes no quest progress has no kill tasks ----------------------------------------------------

        private static void Block(FeedRig rig, bool mule)
        {
            if (mule)
                rig.Facts.IsMule = true;
            else
                rig.Facts.IsPvpTemplate = true;
        }

        private static string BlockedLine(bool mule)
            => mule ? "A mule cannot make quest progress." : "[Arena] You cannot gain or spend progression while wearing an arena template.";

        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public void Random_ForAMuleOrTemplate_LeavesKillTasksOut_InAV8Session(bool mule)
        {
            var (rig, said) = Randoms(Hunt());
            Block(rig, mule);
            rig.Tick(250);
            rig.Sent.Clear();

            Ask(rig, QuestTrackerOp.Random);
            Ask(rig, QuestTrackerOp.RandomFiltered, "Hunt");
            QuestTrackerCommandService.Run(Commands(rig, said), "random", "");

            CollectionAssert.AreEqual(new[] { QuestTrackerCommandService.NoEligibleLine, QuestTrackerCommandService.NoFilteredLine, QuestTrackerCommandService.NoEligibleLine }, said);
            Assert.IsNull(rig.Primary);
            Assert.IsFalse(Sent8(rig).SelectMany(m => m.Rows).Any());

            // A quest that is not a kill task is still offered.
            var (other, _) = Randoms(Hunt(), Plain());
            Block(other, mule);
            other.Facts.WorldQuest("PlainDone");
            Ask(other, QuestTrackerOp.Random);
            Assert.AreEqual("v1|Plain", other.Primary);
        }

        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public void TrackOfAKillTask_ForAMuleOrTemplate_SaysWhy_AndWritesNothing(bool mule)
        {
            var (rig, said) = Randoms(Hunt());
            rig.Primary = "v1|Elsewhere";
            Block(rig, mule);
            rig.Tick(250);
            rig.Sent.Clear();

            Ask(rig, QuestTrackerOp.Track, "Hunt");
            QuestTrackerCommandService.Run(Commands(rig, said), "track", "Hunt");
            rig.Tick(250);

            CollectionAssert.AreEqual(new[] { BlockedLine(mule), BlockedLine(mule) }, said);
            Assert.AreEqual("v1|Elsewhere", rig.Primary);
            Assert.IsFalse(Sent8(rig).SelectMany(m => m.Rows).Any());
        }

        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public void BelowV8_AMuleOrTemplate_IsAsBefore(bool mule)
        {
            foreach (var version in new uint?[] { null, 7 })
            {
                var said = new List<string>();
                var rig = Rig(Hunt());
                rig.Feed.SetClientVersion(version ?? 8);
                Block(rig, mule);
                Started(rig);

                QuestTrackerCommandService.Run(Commands(rig, said, web: version != null), "random", "");
                Assert.AreEqual("v1|Hunt", rig.Primary, $"{version}");

                rig.Primary = null;
                said.Clear();
                QuestTrackerCommandService.Run(Commands(rig, said, web: version != null), "track", "Hunt");
                Assert.AreEqual("v1|Hunt", rig.Primary, $"{version}");
                Assert.AreEqual("Tracking: Hunt title. /quest next shows your steps.", said.Single());
            }
        }

        /// <summary>The same pool rule for a player with no web session (null), a v7 session and a v8 one.</summary>
        [TestMethod]
        [DataRow(null)]
        [DataRow(7)]
        [DataRow(8)]
        public void NoRandom_ProposesAKillTaskAlreadyStarted(int? version)
        {
            var said = new List<string>();
            var rig = new FeedRig(say: said.Add) { Catalog = Catalog(Hunt()) };
            Rows(rig.Facts, "Hunt");
            rig.Feed.SetClientVersion((uint)(version ?? 8));
            Started(rig);

            void Roll()
            {
                rig.Primary = null;
                said.Clear();

                if (version == null)
                    QuestTrackerCommandService.Run(Commands(rig, said, web: false), "random", "");
                else
                    Ask(rig, QuestTrackerOp.Random);
            }

            foreach (var kills in new[] { 3, 50 })
            {
                rig.Facts.Stamp("HuntCount", kills);
                Roll();
                Assert.IsNull(rig.Primary, $"{kills} kills");
                Assert.AreEqual(QuestTrackerCommandService.NoEligibleLine, said.Single(), $"{kills} kills");
            }

            // Turned in, and its timer long over: offered again.
            rig.Facts.Erase("HuntCount");
            rig.Facts.Stamp("HuntWait", 1, rig.Facts.NowUnix - 10 * 86400);
            Roll();

            if (version == 8)
                Assert.AreEqual(PickLine, said.Single());
            else
                StringAssert.StartsWith(rig.Primary, "v1|Hunt", "tracked; the feed may latch the finished run at once");
        }

        [TestMethod]
        public void WithTheStartedTaskOut_TheLevelFallbackFindsTheNext()
        {
            var low = Guide("Low", new[] { Step("start", Stamp("LowCount"), npc: 7), Step("kill", Count("LowCount", 5)), Step("return", Stamp("LowWait"), npc: 7) },
                Stamp("LowWait"), levelRec: 2);
            var said = new List<string>();
            var rig = Rig(Hunt(), low);
            rig.Facts.Level = 10;

            QuestTrackerCommandService.Run(Commands(rig, said, web: false), "random", "");
            Assert.AreEqual("v1|Hunt", rig.Primary, "the control: the one that fits is taken first");

            rig.Primary = null;
            rig.Facts.Stamp("HuntCount", 3);
            QuestTrackerCommandService.Run(Commands(rig, said, web: false), "random", "");
            Assert.AreEqual("v1|Low", rig.Primary);
        }

        [TestMethod]
        public void Random_DoesNotOfferAKillTaskAlreadyTaken()
        {
            var (rig, said) = Randoms(Hunt(), Other(), Plain());
            rig.Facts.Stamp("HuntCount", 3).Stamp("OtherCount", 5).WorldQuest("PlainDone");

            for (var i = 0; i < 20; i++)
            {
                rig.Primary = null;
                Ask(rig, QuestTrackerOp.Random);
                Assert.AreEqual("v1|Plain", rig.Primary, "neither the one in progress nor the one ready to turn in");
            }
        }

        [TestMethod]
        public void Rerolls_LeaveAtMostOnePickNotTaken()
        {
            var (rig, _) = Randoms(Hunt(), Other());
            Ask(rig, QuestTrackerOp.Random);
            var first = One8(rig).One.Id;
            rig.Sent.Clear();

            Ask(rig, QuestTrackerOp.Random);

            var rows = One8(rig).Rows;
            Assert.AreEqual(KillTaskState.Gone, rows.Single(r => r.Id == first).State, "the first pick goes");
            Assert.AreEqual(KillTaskRowFlags.Asked, Asked(rows.Single(r => r.Id != first)));
            Assert.AreEqual(2, rows.Count);

            for (var i = 0; i < 6; i++)
            {
                Ask(rig, QuestTrackerOp.Random);
                Assert.AreEqual(1, Listed(rig).Count, $"reroll {i}");
            }
        }

        [TestMethod]
        [DataRow("taken")]
        [DataRow("tracked")]
        public void APickThatWasTakenOrTracked_SurvivesTheNextRandom(string how)
        {
            var (rig, _) = Randoms(Hunt(), Other());
            Ask(rig, QuestTrackerOp.Random);
            var first = One8(rig).One.Id;

            if (how == "taken")
                Write(rig, first + "Count", 0);
            else
                Ask(rig, QuestTrackerOp.Track, first);

            rig.Tick(250);
            Ask(rig, QuestTrackerOp.Random);

            var listed = Listed(rig);
            Assert.AreEqual(2, listed.Count);
            Assert.AreEqual(how == "taken" ? KillTaskState.InProgress : KillTaskState.NotTaken, listed.Single(r => r.Id == first).State);
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void TheAskedFlag_IsOnTheAnswerOnly(bool random)
        {
            var (rig, _) = Randoms(Hunt());
            Ask(rig, random ? QuestTrackerOp.Random : QuestTrackerOp.Track, random ? "" : "Hunt");
            Assert.AreEqual(KillTaskRowFlags.Asked, Asked(One8(rig).One));
            rig.Sent.Clear();

            for (var i = 0; i < 8; i++)
                rig.Tick(250);

            Assert.AreEqual(0, Sent8(rig).Count, "losing the flag is no change");

            rig.Feed.OnQuestChanged("HuntCount");
            rig.Tick(250);
            Assert.AreEqual(0, Sent8(rig).Count, "nor is it when the task is read again");

            Write(rig, "HuntCount", 3);
            rig.Tick(250);
            Assert.AreEqual((KillTaskRowFlags)0, Asked(One8(rig).One), "a later change");
            Assert.AreEqual((KillTaskRowFlags)0, Asked(Listed(rig).Single()), "a full list");
        }

        [TestMethod]
        public void AnAnswerThatGoesOutAsTheFirstList_IsFollowedByAChangeWithTheFlag()
        {
            var rig = Rig(Hunt());
            Ask(rig, QuestTrackerOp.Track, "Hunt");

            var sent = Sent8(rig);
            Assert.AreEqual(2, sent.Count, "the list, then the answer");
            Assert.IsTrue(sent[0].Parts > 0);
            Assert.AreEqual((KillTaskRowFlags)0, Asked(sent[0].One));
            Assert.AreEqual(0, sent[1].Parts);
            Assert.AreEqual(KillTaskRowFlags.Asked, Asked(sent[1].One));
        }

        [TestMethod]
        public void QuestRandom_InAV8Session_PicksAKillTask_WithoutWriting()
        {
            var said = new List<string>();
            var rig = Rig(Hunt());
            Started(rig);

            QuestTrackerCommandService.Run(Commands(rig, said), "random", "");
            rig.Tick(250);

            Assert.IsNull(rig.Primary);
            Assert.AreEqual(PickLine, said.Single());
            Assert.AreEqual(KillTaskRowFlags.Asked, Asked(One8(rig).One));

            // Taken meanwhile: not offered again.
            said.Clear();
            Write(rig, "HuntCount", 3);
            QuestTrackerCommandService.Run(Commands(rig, said), "random", "");
            Assert.AreEqual(QuestTrackerCommandService.NoEligibleLine, said.Single());
        }

        [TestMethod]
        public void NoQuestStarted_ForAKillTask_InV8()
        {
            foreach (var version in new[] { 7u, 8u })
            {
                var rig = Rig(Hunt());
                rig.Feed.SetClientVersion(version);
                Started(rig);

                Write(rig, "HuntCount", 0);
                rig.Tick(250);

                Assert.AreEqual(version == 7 ? 1 : 0, rig.Sent.Count(b => b[4] == 3), $"v{version}");
            }
        }

        // ---- counters no guide knows ---------------------------------------------------------------------------------------

        [TestMethod]
        public void ALooseCounter_IsInProgress_ThenReady_ThenGone()
        {
            var rig = Rig(Hunt());
            Started(rig);

            rig.Facts.Stamp("LooseCount", 3);
            rig.Feed.OnLooseKillCount("LooseCount", "Sample Drudge", 3, 25);
            rig.Tick(250);
            var row = One8(rig).One;
            Assert.AreEqual(("#LooseCount", KillTaskState.InProgress, KillTaskRowFlags.NoGuide, "Sample Drudge", ""),
                (row.Id, row.State, row.Flags, row.Title, row.Npc));
            CollectionAssert.AreEqual(new[] { (3, 25, "Sample Drudge") }, row.Counters);

            rig.Sent.Clear();
            rig.Facts.Stamp("LooseCount", 25);
            rig.Feed.OnLooseKillCount("LooseCount", "Sample Drudge", 25, 25);
            rig.Tick(250);
            Assert.AreEqual(KillTaskState.Ready, One8(rig).One.State);

            rig.Sent.Clear();
            rig.Feed.SetClientVersion(8);
            rig.Tick(250);
            Assert.AreEqual("#LooseCount", One8(rig).One.Id, "a list holds it");

            rig.Sent.Clear();
            rig.Facts.Erase("LooseCount");
            rig.Feed.OnQuestChanged("LooseCount");
            rig.Tick(250);
            Assert.AreEqual(("#LooseCount", KillTaskState.Gone), (One8(rig).One.Id, One8(rig).One.State));

            rig.Sent.Clear();
            rig.Feed.SetClientVersion(8);
            rig.Tick(250);
            Assert.AreEqual(0, One8(rig).Rows.Count);
        }

        [TestMethod]
        public void ALooseKill_IsIgnoredForAGuidesStamp_AndForAQuestWithNoLimit()
        {
            var rig = Rig(Hunt());
            Started(rig);

            rig.Facts.Stamp("Endless", 3).Stamp("HuntCount", 3);
            rig.Feed.OnLooseKillCount("Endless", "Sample Drudge", 3, -1);
            rig.Feed.OnLooseKillCount("HuntCount", "Sample Drudge", 3, 50);
            rig.Tick(250);

            Assert.AreEqual(0, Sent8(rig).Count);
        }

        // ---- Untrack by id -------------------------------------------------------------------------------------------------

        private static FeedRig Finished(uint version, params QuestGuide[] guides)
        {
            var rig = Rig(guides);
            rig.Feed.SetClientVersion(version);
            rig.Primary = "v1|Plain";
            rig.Facts.Stamp("PlainDone");
            Started(rig);
            return rig;
        }

        [TestMethod]
        public void UntrackById_DropsTheFinishedQuestItNames()
        {
            var rig = Finished(8, Plain(), Plain("Second"));

            Ask(rig, QuestTrackerOp.Untrack, "Second");
            StringAssert.StartsWith(rig.Primary, "v1|Plain", "another quest's id clears nothing");
            Assert.AreEqual(1, rig.Sent.Count(b => b[4] == 0), "a tracker update follows");

            Ask(rig, QuestTrackerOp.Untrack, "Plain");
            Assert.IsNull(rig.Primary);
        }

        [TestMethod]
        public void UntrackById_KeepsAQuestThatIsNotComplete()
        {
            var rig = Rig(Plain());
            rig.Primary = "v1|Plain";
            Started(rig);

            Ask(rig, QuestTrackerOp.Untrack, "Plain");

            Assert.AreEqual("v1|Plain", rig.Primary);
            Assert.AreEqual(1, rig.Sent.Count(b => b[4] == 0));
        }

        [TestMethod]
        public void UntrackById_KeepsAQuestThatHandsOn()
        {
            var next = new QuestGuideNext(QuestGuideNextOn.Complete, new[] { new QuestGuideNextCandidate("Second", null) });
            var rig = Finished(8, Plain(next: next), Plain("Second"));

            Ask(rig, QuestTrackerOp.Untrack, "Plain");
            StringAssert.StartsWith(rig.Primary, "v1|Plain", "a next quest qualifies");

            // With chaining off the server moves on from nothing, so it may go.
            rig.Chain = false;
            Ask(rig, QuestTrackerOp.Untrack, "Plain");
            Assert.IsNull(rig.Primary);

            // Nothing left to hand on to.
            var done = Finished(8, Plain(next: next), Plain("Second"));
            done.Facts.Stamp("SecondDone");
            Ask(done, QuestTrackerOp.Untrack, "Plain");
            Assert.IsNull(done.Primary);
        }

        [TestMethod]
        public void UntrackById_KeepsAQuestLeftByItsArea()
        {
            var area = Finished(8, Plain(untrackOnLeave: "town"));
            Ask(area, QuestTrackerOp.Untrack, "Plain");
            StringAssert.StartsWith(area.Primary, "v1|Plain");

            var onLeave = Finished(8, Plain(next: new QuestGuideNext(QuestGuideNextOn.Leave, new[] { new QuestGuideNextCandidate("Second", null) })), Plain("Second"));
            Ask(onLeave, QuestTrackerOp.Untrack, "Plain");
            StringAssert.StartsWith(onLeave.Primary, "v1|Plain");
        }

        [TestMethod]
        public void Untrack_ClearsAsBefore_ForAnEmptyId_AndBelowV8()
        {
            var v8 = Rig(Plain(), Plain("Second"));
            v8.Primary = "v1|Plain";
            Ask(v8, QuestTrackerOp.Untrack);
            Assert.IsNull(v8.Primary);

            var v7 = Rig(Plain(), Plain("Second"));
            v7.Feed.SetClientVersion(7);
            v7.Primary = "v1|Plain";
            Ask(v7, QuestTrackerOp.Untrack, "Second");
            Assert.IsNull(v7.Primary);
        }

        // ---- threads and cost ----------------------------------------------------------------------------------------------

        [TestMethod]
        public void HooksFromManyThreads_LoseNothing()
        {
            var ids = Enumerable.Range(0, 40).Select(i => "T" + i.ToString("D2")).ToArray();
            var rig = Rig(ids.Select(id => Hunt(id)).ToArray());

            foreach (var id in ids)
                rig.Facts.Stamp(id + "Count", 1);

            Started(rig);

            foreach (var id in ids)
                rig.Facts.Stamp(id + "Count", 2);

            // The rows are written before any thread starts; the hooks then race the flushes.
            using var go = new ManualResetEventSlim();
            var writers = Enumerable.Range(0, 4).Select(w => Task.Factory.StartNew(() =>
            {
                go.Wait();

                for (var i = w; i < ids.Length; i += 4)
                {
                    rig.Feed.OnQuestChanged(ids[i] + "Count");
                    rig.Feed.OnLooseKillCount("Loose" + i, "Drudge", 1, 5);
                }
            }, TaskCreationOptions.LongRunning)).ToArray();

            foreach (var i in Enumerable.Range(0, ids.Length))
                rig.Facts.Stamp("Loose" + i, 1);

            go.Set();

            while (!writers.All(t => t.IsCompleted))
                rig.Tick(250);

            Task.WaitAll(writers);
            rig.Tick(250);
            rig.Tick(250);

            var rows = Sent8(rig).SelectMany(m => m.Rows).ToList();
            CollectionAssert.AreEquivalent(ids, rows.Where(r => r.Counters[0].Have == 2).Select(r => r.Id).Distinct().ToArray());
            Assert.AreEqual(ids.Length, rows.Where(r => r.Id.StartsWith("#", StringComparison.Ordinal)).Select(r => r.Id).Distinct().Count());
        }

        private static FeedRig EveryShippedTask(out List<KillTask> tasks)
        {
            var catalog = QuestGuideCatalog.Load(ShippedGuides.Folder());
            tasks = KillTaskCatalog.Of(catalog).Tasks.ToList();
            var rig = new FeedRig { Catalog = catalog };

            foreach (var task in tasks)
                foreach (var counter in task.Counters)
                    rig.Facts.Stamp(counter.Stamp, 1);

            rig.Feed.SetClientVersion(8);
            return rig;
        }

        [TestMethod]
        public void WithEveryShippedTaskHeld_TheListSplits_AndAKillEvaluatesOnlyItsReaders()
        {
            var rig = EveryShippedTask(out var tasks);
            rig.Tick();

            var list = Sent8(rig);
            Assert.AreEqual(tasks.Count, list.Sum(m => m.Rows.Count));
            CollectionAssert.AreEqual(Enumerable.Range(0, list.Count).ToArray(), list.Select(m => m.Part).ToArray());
            Assert.IsTrue(list.All(m => m.Parts == list.Count));
            Assert.IsTrue(rig.Sent.Where(b => b[4] == 8).All(b => b.Length <= QuestTrackerWire.MaxKillTaskMessageBytes));

            var stamp = tasks[0].Counters[0].Stamp;
            var readers = KillTaskCatalog.Of(rig.Catalog).ReadersOfStamp(stamp).Count;
            var evaluations = rig.Feed.KillTasks.EvaluationCount;
            Write(rig, stamp, 2);
            rig.Tick(250);

            Assert.AreEqual(evaluations + readers, rig.Feed.KillTasks.EvaluationCount);
        }

        [TestMethod]
        [TestCategory("Probe")]
        public void Probe_CostWithEveryShippedTaskHeld()
        {
            var rig = EveryShippedTask(out var tasks);
            var watch = Stopwatch.StartNew();
            rig.Tick();
            var first = watch.Elapsed.TotalMilliseconds;

            watch.Restart();

            for (var i = 0; i < 1000; i++)
                rig.Tick(250);

            var idle = watch.Elapsed.TotalMilliseconds / 1000;
            var stamp = tasks[0].Counters[0].Stamp;
            watch.Restart();

            for (var i = 0; i < 1000; i++)
            {
                Write(rig, stamp, 2 + i % 3);
                rig.Tick(250);
            }

            var kill = watch.Elapsed.TotalMilliseconds / 1000;
            var bytes = GC.GetAllocatedBytesForCurrentThread();

            for (var i = 0; i < 100_000; i++)
                rig.Feed.KillTasks.NoteQuest(stamp);

            var marking = (GC.GetAllocatedBytesForCurrentThread() - bytes) / 100_000.0;

            Assert.Inconclusive($"{tasks.Count} tasks: list {first:F1} ms; idle flush {idle * 1000:F2} us; kill flush (tracker and kill tasks) {kill * 1000:F1} us; "
                + $"a hook allocates {marking:F2} bytes");
        }
    }
}
