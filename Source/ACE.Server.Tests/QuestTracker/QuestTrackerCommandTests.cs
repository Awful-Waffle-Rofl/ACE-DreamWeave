using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Server.Managers;
using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    [TestClass]
    public class QuestTrackerCommandTests
    {
        [ClassInitialize]
        public static void ClassInit(TestContext _) => DefaultPropertyManager.LoadDefaultProperties();

        /// <summary>A /quest environment over fakes. Resyncs counts the web feed nudges; a desktop player has none.</summary>
        private sealed class Rig
        {
            public readonly List<string> Said = new();
            public readonly FakeTrackerFacts Facts = new() { Level = 10, NowUnix = 1_000_000 };
            public string Primary;
            public int Resyncs;
            public bool On = true;
            public bool Web = true;
            public bool WarmReady = true;
            public double Draw;
            public QuestGuideCatalog Catalog = QuestGuideCatalog.Empty;
            public readonly QuestRerollHistory Rerolls = new();

            public void Run(string sub, string arg = "")
                => QuestTrackerCommandService.Run(new QuestTrackerCommandEnvironment
                {
                    Facts = Facts,
                    ReadPrimary = () => Primary,
                    WritePrimary = v => Primary = v,
                    Say = Said.Add,
                    ResyncFeed = Web ? () => Resyncs++ : null,
                    Enabled = () => On,
                    Catalog = () => Catalog,
                    EnsureWorldQuests = _ => WarmReady,
                    NowUnix = () => (uint)Facts.NowUnix,
                    Rerolls = Rerolls,
                    Rng = () => Draw,
                }, sub, arg);
        }

        private static QuestGuide G(string id, string title = null, int min = 1, int? max = null, bool exclusive = false)
            => Guide(id, new[] { Step("a", Stamp(id + "A")) }, title: title ?? id, levelMin: min, levelMax: max, exclusive: exclusive, levelRec: 10);

        [TestMethod]
        public void Track_ById_SetsPrimary_AndNudgesTheFeed()
        {
            var r = new Rig { Catalog = Catalog(G("Alpha", "Alpha Hunt")) };

            r.Run("track", "alpha");

            Assert.AreEqual("v1|Alpha", r.Primary);
            Assert.AreEqual(1, r.Resyncs);
            StringAssert.Contains(r.Said.Single(), "Alpha Hunt");
        }


        // ---- prerequisites (design 4.5) -------------------------------------------------------------------------------

        /// <summary>Mornings (open), Harvests needs Mornings, Hoshino needs Harvests: each gate is the previous guide's own Done stamp.</summary>
        private static QuestGuide[] Chain3()
            => new[]
            {
                G("BulbOfMornings", "Harvesting the Bulb of Mornings"),
                Guide("Harvests", new[] { Step("a", Stamp("HarvestsA")) }, title: "Harvesting the Bulb of Twilight",
                    requires: new QuestCondition[] { Stamp("BulbOfMorningsDone") }, requiresGuides: new[] { "BulbOfMornings" }),
                Guide("Hoshino", new[] { Step("a", Stamp("HoshinoA")) }, title: "Defeat Hoshino Kei",
                    requires: new QuestCondition[] { Stamp("HarvestsDone") }, requiresGuides: new[] { "Harvests" }),
            };

        [TestMethod]
        public void Track_ALockedGuide_IsRefused_WithThePointerToTheFirstOpenLink()
        {
            var r = new Rig { Primary = "v1|Keep", Catalog = Catalog(Chain3()) };

            r.Run("track", "Hoshino");

            Assert.AreEqual("v1|Keep", r.Primary, "primary unchanged");
            Assert.AreEqual(0, r.Resyncs);
            Assert.AreEqual("Defeat Hoshino Kei needs Harvesting the Bulb of Twilight first. Start with Harvesting the Bulb of Mornings: /quest track BulbOfMornings.", r.Said.Single());
        }

        [TestMethod]
        public void Track_ALockedGuide_WhoseDirectLinkIsOpen_PointsAtTheDirectLink()
        {
            var r = new Rig { Catalog = Catalog(Chain3()) };

            r.Run("track", "Harvests");

            Assert.IsNull(r.Primary);
            Assert.AreEqual("Harvesting the Bulb of Twilight needs Harvesting the Bulb of Mornings first: /quest track BulbOfMornings.", r.Said.Single());
        }

        [TestMethod]
        public void Track_ALockedGuide_WithNoLinkInTheCatalog_IsToldGenerically()
        {
            var g = Guide("Gated", new[] { Step("a", Stamp("GatedA")) }, title: "Gated Quest", requires: new QuestCondition[] { Stamp("SomeFlag") });
            var r = new Rig { Catalog = Catalog(g) };

            r.Run("track", "Gated");

            Assert.IsNull(r.Primary);
            Assert.AreEqual("Gated Quest needs an earlier quest first.", r.Said.Single());
        }

        [TestMethod]
        public void Track_AnInProgressGuide_IsNeverLocked_AndAnUnlockedOneTracks()
        {
            var r = new Rig { Catalog = Catalog(Chain3()) };
            r.Facts.Stamp("HoshinoA");

            r.Run("track", "Hoshino");
            Assert.AreEqual("v1|Hoshino", r.Primary, "Started and not Complete: tracks although the gate fails");
            StringAssert.StartsWith(r.Said.Single(), "Tracking:");

            r.Said.Clear();
            r.Primary = null;
            r.Facts.Stamp("BulbOfMorningsDone");
            r.Run("track", "Harvests");
            Assert.AreEqual("v1|Harvests", r.Primary);
        }

        [TestMethod]
        public void Log_ALockedGuide_ShowsTheStateWordWithTheDirectPrerequisite()
        {
            var r = new Rig { Catalog = Catalog(Chain3()) };
            r.Facts.WorldQuest("BulbOfMorningsDone");

            r.Run("log");

            Assert.IsTrue(r.Said.Contains("- Defeat Hoshino Kei [Hoshino] L1+ locked (needs Harvesting the Bulb of Twilight)"), string.Join(" | ", r.Said));
            Assert.IsTrue(r.Said.Contains("- Harvesting the Bulb of Mornings [BulbOfMornings] L1+ available"), string.Join(" | ", r.Said));
        }

        [TestMethod]
        public void CompleteGuideWhosePrerequisiteIsGone_LogsDone_ButTrackingItAgainIsRefused()
        {
            var r = new Rig { Catalog = Catalog(Chain3()) };
            r.Facts.Stamp("HoshinoDone");   // Hoshino is complete, and its gate (HarvestsDone) is not held

            r.Run("log");
            Assert.IsTrue(r.Said.Contains("- Defeat Hoshino Kei [Hoshino] L1+ done"), string.Join(" | ", r.Said));

            r.Said.Clear();
            r.Run("track", "Hoshino");
            Assert.IsNull(r.Primary);
            StringAssert.Contains(r.Said.Single(), "Defeat Hoshino Kei needs Harvesting the Bulb of Twilight first");
        }

        [TestMethod]
        public void Next_ATrackedGuideThatIsLocked_GetsTheNotOpenYetNote()
        {
            var r = new Rig { Primary = "v1|Hoshino", Catalog = Catalog(Chain3()) };

            r.Run("next");

            Assert.AreEqual("Defeat Hoshino Kei", r.Said[0]);
            Assert.AreEqual("Not open yet: needs Harvesting the Bulb of Twilight first.", r.Said[1]);

            r.Said.Clear();
            r.Primary = "v1|BulbOfMornings";
            r.Run("next");
            Assert.IsFalse(r.Said.Any(l => l.StartsWith("Not open yet")), "an open guide gets no note");
        }

        [TestMethod]
        public void Next_ACompleteGuide_GetsNoNotOpenYetNote_ByItsOwnStamps_OrByTheDoneLatch()
        {
            // Complete by its own stamp, its gate (HarvestsDone) not held.
            var r = new Rig { Primary = "v1|Hoshino", Catalog = Catalog(Chain3()) };
            r.Facts.Stamp("HoshinoDone");
            r.Run("next");
            Assert.AreEqual("Defeat Hoshino Kei (complete)", r.Said[0]);
            Assert.IsFalse(r.Said.Any(l => l.StartsWith("Not open yet")), string.Join(" | ", r.Said));

            // Complete only by the latch (the stamps were erased), gate not held.
            var latched = new Rig { Primary = "v1|Hoshino|done", Catalog = Catalog(Chain3()) };
            latched.Run("next");
            Assert.AreEqual("Defeat Hoshino Kei (complete)", latched.Said[0]);
            Assert.IsFalse(latched.Said.Any(l => l.StartsWith("Not open yet")), string.Join(" | ", latched.Said));
        }

        [TestMethod]
        public void TheWalk_TreatsTheLatchedDoneGuide_AsComplete_SoTheRefusalNamesWhatTheClientWillName()
        {
            // Harvests is the tracked primary, latched done, its own stamp erased; its prerequisite (BulbOfMorningsDone) is not held, so by its stamps alone it reads Locked
            // and the walk would send the player to Mornings. The status record says Complete (the latch), so the client skips Harvests: the server must too.
            var r = new Rig { Primary = "v1|Harvests|done", Catalog = Catalog(Chain3()) };

            r.Run("track", "Hoshino");
            Assert.AreEqual("Defeat Hoshino Kei needs Harvesting the Bulb of Twilight first.", r.Said.Single(), "no 'Start with': the linked guide is done");

            // The control: the same character without the latch is sent to the first open link.
            var control = new Rig { Primary = "v1|Keep", Catalog = Catalog(Chain3()) };
            control.Run("track", "Hoshino");
            StringAssert.Contains(control.Said.Single(), "Start with Harvesting the Bulb of Mornings");

            // /quest log reads the latch the same way.
            var log = new Rig { Primary = "v1|Harvests|done", Catalog = Catalog(Chain3()) };
            log.Facts.WorldQuest("BulbOfMorningsDone");
            log.Run("log");
            Assert.IsTrue(log.Said.Contains("- Defeat Hoshino Kei [Hoshino] L1+ locked (needs Harvesting the Bulb of Twilight)"), string.Join(" | ", log.Said));
        }

        [TestMethod]
        public void Track_ByTitlePrefix_Works()
        {
            var r = new Rig { Catalog = Catalog(G("A1", "Hive Cleanup"), G("B1", "Other")) };

            r.Run("track", "hive c");

            Assert.AreEqual("v1|A1", r.Primary);
        }

        [TestMethod]
        public void Track_AmbiguousPrefix_ListsAtMostFive_AndChangesNothing()
        {
            var r = new Rig { Primary = "v1|Keep", Catalog = Catalog(Enumerable.Range(1, 7).Select(i => G("Mine" + i, "Mine " + i)).ToArray()) };

            r.Run("track", "Mine");

            Assert.AreEqual("v1|Keep", r.Primary);
            Assert.AreEqual(0, r.Resyncs);
            var line = r.Said.Single();
            StringAssert.Contains(line, "7 quests match");
            StringAssert.Contains(line, "and 2 more");
            StringAssert.Contains(line, "Mine 5 [Mine5]");
            Assert.IsFalse(line.Contains("Mine 6"), line);
        }

        [TestMethod]
        public void Track_NoMatch_OrBlank_SaysSo()
        {
            var r = new Rig { Catalog = Catalog(G("Alpha")) };

            r.Run("track", "zzz");
            r.Run("track", "");

            Assert.IsNull(r.Primary);
            StringAssert.Contains(r.Said[0], "No quest matches 'zzz'");
            StringAssert.StartsWith(r.Said[1], "Usage");
        }

        [TestMethod]
        public void Untrack_ClearsPrimary()
        {
            var r = new Rig { Primary = "v1|Alpha", Catalog = Catalog(G("Alpha")) };

            r.Run("untrack");

            Assert.IsNull(r.Primary);
            Assert.AreEqual(1, r.Resyncs);
        }

        [TestMethod]
        public void Next_ListsTitleCooldownAndMarkedSteps_WithCounters()
        {
            var guide = Guide("Hunt", new[]
            {
                Step("one", Stamp("S1")),
                Step("kill", Count("Kills", 10)),
                Step("opt", Stamp("Opt"), optional: true),
                Step("last", Stamp("S3")),
            }, complete: Stamp("HuntDone"), title: "Wasp Hunt");

            var r = new Rig { Primary = "v1|Hunt", Catalog = Catalog(guide) };
            r.Facts.Stamp("S1").Stamp("Kills", 4).WorldQuest("HuntDone", r.Facts.NowUnix + 2 * 3600 + 5 * 60 + 10);

            r.Run("next");

            CollectionAssert.AreEqual(new[]
            {
                "Wasp Hunt - available again in 2h 5m",
                "[x] Step one",
                "[>] Step kill (4/10)",
                "[ ] Step opt (optional)",
                "[ ] Step last",
            }, r.Said);
        }

        [TestMethod]
        public void Next_ShowsBothStepsAsCurrent_WhenTheCurrentStepIsManual()
        {
            var guide = Guide("Shared", new[] { Step("a", Stamp("A")), Step("m", Manual()), Step("n", Stamp("N")), Step("z", Stamp("Z")) });
            var r = new Rig { Primary = "v1|Shared", Catalog = Catalog(guide) };
            r.Facts.Stamp("A");

            r.Run("next");

            CollectionAssert.AreEqual(new[] { "Title of Shared", "[x] Step a", "[>] Step m", "[>] Step n", "[ ] Step z" }, r.Said);
        }

        [TestMethod]
        public void Next_MarksAStampStepThatWouldStillPay_AndNothingElse()
        {
            var guide = Guide("Pay", new[]
            {
                Step("talk", Stamp("OpeningTalk"), optional: true),
                Step("paid", Stamp("PaidQuest")),
                Step("unpaid", Stamp("LedgeredQuest")),
                Step("plain", Count("Kills", 3)),
            });
            var r = new Rig { Primary = "v1|Pay", Catalog = Catalog(guide) };
            r.Facts.Pays("OpeningTalk", "PaidQuest");

            r.Run("next");

            CollectionAssert.AreEqual(new[]
            {
                "Title of Pay",
                "[ ] Step talk (optional) (stamp) (mark with /quest mark 1)",
                "[>] Step paid (stamp)",
                "[ ] Step unpaid",
                "[ ] Step plain (0/3)",
            }, r.Said);
        }

        [TestMethod]
        public void Next_HidesFutureStepsOfAHideFutureGuide()
        {
            var guide = Guide("Hide", new[] { Step("a", Stamp("A")), Step("b", Stamp("B")), Step("c", Stamp("C")) }, spoilers: QuestGuideSpoilers.HideFuture);
            var r = new Rig { Primary = "v1|Hide", Catalog = Catalog(guide) };

            r.Run("next");

            CollectionAssert.AreEqual(new[] { "Title of Hide", "[>] Step a" }, r.Said);
        }

        [TestMethod]
        public void Next_WithoutAPrimary_OrWithAMissingGuide_SaysSo()
        {
            var r = new Rig { Catalog = Catalog(G("Alpha")) };

            r.Run("next");
            r.Primary = "v1|Gone";
            r.Run("next");
            r.Primary = "garbage";
            r.Run("next");

            StringAssert.Contains(r.Said[0], "not tracking");
            StringAssert.Contains(r.Said[1], "no longer in the quest guides");
            StringAssert.Contains(r.Said[2], "no longer in the quest guides");
        }

        [TestMethod]
        public void Log_Pages_TenPerPage_OneBased_AndClamps()
        {
            var r = new Rig { Primary = "v1|G03", Catalog = Catalog(Enumerable.Range(1, 12).Select(i => G("G" + i.ToString("00"), min: 1, max: 20)).ToArray()) };
            r.Facts.WorldQuest("G01Done").WorldQuest("G02Done").Stamp("G02A");

            r.Run("log");
            Assert.AreEqual("Quest log, page 1 of 2:", r.Said[0]);
            Assert.AreEqual(11, r.Said.Count);
            Assert.AreEqual("- G01 [G01] L1-20 available", r.Said[1]);
            Assert.AreEqual("- G02 [G02] L1-20 started", r.Said[2]);
            Assert.AreEqual("* G03 [G03] L1-20 locked", r.Said[3]);

            r.Said.Clear();
            r.Run("log", "2");
            Assert.AreEqual("Quest log, page 2 of 2:", r.Said[0]);
            Assert.AreEqual(3, r.Said.Count);

            r.Said.Clear();
            r.Run("log", "9");
            Assert.AreEqual("Quest log, page 2 of 2:", r.Said[0], "past the end shows the last page");

            r.Said.Clear();
            r.Run("log", "x");
            StringAssert.StartsWith(r.Said.Single(), "Usage");
        }

        [TestMethod]
        public void RandomNote_ShowsTheRecommendedLevel_AndMarksAGroupQuest()
        {
            QuestGuide N(int? rec = null, int? recMax = null, int? min = 1, int? max = null, bool group = false)
                => Guide("N", new[] { Step("a", Stamp("NA")) }, levelMin: min, levelMax: max, levelRec: rec, levelRecMax: recMax, needsGroup: group);

            Assert.AreEqual(" (recommended level 45)", QuestTrackerCommandService.RandomNote(N(rec: 45)));
            Assert.AreEqual(" (recommended levels 60-100)", QuestTrackerCommandService.RandomNote(N(rec: 60, recMax: 100)));
            Assert.AreEqual(" (recommended level 45, group quest)", QuestTrackerCommandService.RandomNote(N(rec: 45, group: true)));
            Assert.AreEqual(" (level 1+)", QuestTrackerCommandService.RandomNote(N()), "no recommended level: the gate, as before");
            Assert.AreEqual(" (level 5-20)", QuestTrackerCommandService.RandomNote(N(min: 5, max: 20)));
            Assert.AreEqual("", QuestTrackerCommandService.RandomNote(N(min: null)));
        }

        [TestMethod]
        public void Random_PicksAnEligibleQuest_RecordsIt_AndRerollMovesOn()
        {
            var r = new Rig { Catalog = Catalog(G("A"), G("B")) };
            r.Facts.WorldQuest("ADone").WorldQuest("BDone");

            r.Run("random");
            Assert.AreEqual("v1|A", r.Primary);
            StringAssert.Contains(r.Said[0], "Random quest: A (recommended level 10)");

            r.Run("random");
            Assert.AreEqual("v1|B", r.Primary, "A is the primary and in the skip list");

            r.Run("random");
            Assert.AreEqual("v1|A", r.Primary, "A is the only other quest, so it is offered again");
            Assert.AreEqual(3, r.Resyncs);
        }

        [TestMethod]
        public void Random_NeverOffersTheCurrentQuest_AndSaysSoWhenItIsTheOnlyOne()
        {
            var r = new Rig { Primary = "v1|A", Catalog = Catalog(G("A")) };
            r.Facts.WorldQuest("ADone");

            r.Run("random");
            StringAssert.Contains(r.Said.Single(), "No eligible quest");
            Assert.AreEqual("v1|A", r.Primary);
            Assert.AreEqual(0, r.Resyncs);
        }

        [TestMethod]
        public void Log_AndNext_SayWhenQuestDataIsStillLoading()
        {
            var r = new Rig { Primary = "v1|Alpha", WarmReady = false, Catalog = Catalog(G("Alpha")) };

            r.Run("log");
            Assert.AreEqual("Quest log, page 1 of 1: (quest data still loading)", r.Said[0]);

            r.Said.Clear();
            r.Run("next");
            Assert.AreEqual("(quest data still loading)", r.Said.Last());

            r.Said.Clear();
            r.WarmReady = true;
            r.Run("log");
            r.Run("next");
            Assert.IsFalse(r.Said.Any(l => l.Contains("still loading")));
        }

        [TestMethod]
        public void Random_WhileWorldQuestsLoad_AsksToRetry()
        {
            var r = new Rig { Catalog = Catalog(G("A")), WarmReady = false };
            r.Facts.WorldQuest("ADone");

            r.Run("random");

            StringAssert.Contains(r.Said.Single(), "still loading");
            Assert.IsNull(r.Primary);
        }

        [TestMethod]
        public void Disabled_AnswersOneLine_AndDoesNothing()
        {
            var r = new Rig { On = false, Primary = "v1|Alpha", Catalog = Catalog(G("Alpha")) };
            r.Facts.WorldQuest("AlphaDone");

            foreach (var sub in new[] { "track", "untrack", "next", "random", "log" })
                r.Run(sub, "Alpha");

            Assert.AreEqual(5, r.Said.Count);
            Assert.IsTrue(r.Said.All(l => l == "The quest tracker is turned off."));
            Assert.AreEqual("v1|Alpha", r.Primary);
            Assert.AreEqual(0, r.Resyncs);
        }

        [TestMethod]
        public void Disabled_ReadsTheLiveSetting_ByDefault()
        {
            var prior = PropertyManager.GetBool("quest_tracker_enabled").Item;

            try
            {
                PropertyManager.ModifyBool("quest_tracker_enabled", false);
                Assert.IsFalse(QuestTrackerReplies.IsEnabled());
                PropertyManager.ModifyBool("quest_tracker_enabled", true);
                Assert.IsTrue(QuestTrackerReplies.IsEnabled());
            }
            finally
            {
                PropertyManager.ModifyBool("quest_tracker_enabled", prior);
            }
        }

        [TestMethod]
        public void Desktop_NoFeed_StillWorks_AndWeb_NudgesTheFeed()
        {
            var desktop = new Rig { Web = false, Catalog = Catalog(G("Alpha")) };
            desktop.Run("track", "Alpha");
            desktop.Run("untrack");
            Assert.AreEqual(0, desktop.Resyncs);
            Assert.AreEqual(2, desktop.Said.Count);

            var web = new Rig { Catalog = Catalog(G("Alpha")) };
            web.Run("track", "Alpha");
            web.Run("untrack");
            Assert.AreEqual(2, web.Resyncs);
        }

        [TestMethod]
        public void UnknownSubcommand_PrintsUsage_AndEveryLineStaysUnder255()
        {
            var long64 = new string('W', 64);
            var r = new Rig { Primary = "v1|Big", Catalog = Catalog(Guide("Big", Enumerable.Range(0, 10).Select(i => Step("s" + i, Manual())).ToArray(), title: long64)) };

            r.Run("bogus");
            r.Run("");
            r.Run("next");
            r.Run("log");
            r.Run("track", new string('x', 400));

            Assert.IsTrue(r.Said.All(l => l.Length < 255), string.Join("\n", r.Said.Where(l => l.Length >= 255)));
            StringAssert.StartsWith(r.Said[0], "Usage");
            Assert.AreEqual(250, QuestTrackerCommandService.Clip(new string('a', 300)).Length);
        }

        [TestMethod]
        public void Remaining_Formats()
        {
            Assert.AreEqual("under a minute", QuestTrackerCommandService.Remaining(130, 100));
            Assert.AreEqual("5m", QuestTrackerCommandService.Remaining(1300, 1000));
            Assert.AreEqual("1h 1m", QuestTrackerCommandService.Remaining(1000 + 3660, 1000));
            Assert.AreEqual("2d 3h", QuestTrackerCommandService.Remaining(1000 + 2 * 86400 + 3 * 3600 + 59, 1000));
        }
    }
}
