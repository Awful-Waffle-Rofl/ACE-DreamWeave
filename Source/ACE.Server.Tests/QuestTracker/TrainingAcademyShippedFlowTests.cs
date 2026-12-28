using System;
using System.IO;
using System.Linq;

using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>Walks the SHIPPED TrainingAcademy.json through the real evaluator, feed, latch and leave check (integration review F1, F2).</summary>
    [TestClass]
    public class TrainingAcademyShippedFlowTests
    {
        private static QuestGuideCatalog Shipped()
        {
            var dir = new DirectoryInfo(ShippedGuides.RepoRoot());

            Assert.IsNotNull(dir, "Content/quest-guides not found walking up from the test directory");
            var c = QuestGuideCatalog.Load(Path.Combine(dir.FullName, "Content", QuestGuideCatalog.FolderName));
            Assert.IsNotNull(c.Get("TrainingAcademy"), string.Join("\n", c.Diagnostics));
            return c;
        }

        private static string Current(QuestGuide g, FakeTrackerFacts f)
        {
            var ev = QuestTrackerEvaluator.Evaluate(g, f);
            return ev.CurrentIndex < 0 ? "none" : g.Steps[ev.CurrentIndex].Id;
        }

        [TestMethod]
        public void EachStepBecomesCurrentInOrder()
        {
            var g = Shipped().Get("TrainingAcademy");
            var f = new FakeTrackerFacts();

            CollectionAssert.AreEqual(new[] { "greet", "armor", "training", "wasps", "bellows", "hive", "sentry" }, g.Steps.Select(s => s.Id).ToArray());

            Assert.AreEqual("greet", Current(g, f));
            f.Stamp("CallingStoneGiven");
            Assert.AreEqual("armor", Current(g, f));
            f.Stamp("CapAcademyPickup").Stamp("LeggingsAcademyPickUp").Stamp("GauntletsAcademyPickUp");
            // Portal 31061 (the way to the Foreman and Blacksmith) carries QuestRestriction AcademyTokenGiven, so training comes first.
            Assert.AreEqual("training", Current(g, f));
            f.Stamp("AcademyTokenGiven");
            Assert.AreEqual("wasps", Current(g, f), "wasps is guided right after training");
            f.Stamp("WaspWingDone");
            Assert.AreEqual("bellows", Current(g, f), "bellows is required: the key it pays opens the Library");
            f.Stamp("BellowsNewbieTurnedIn");
            Assert.AreEqual("hive", Current(g, f));
            f.Items(29336, 1);
            Assert.AreEqual("sentry", Current(g, f));
            f.Items(29336, 0).Stamp("SentryTaskComplete");
            Assert.AreEqual("none", Current(g, f));
            Assert.IsTrue(QuestTrackerEvaluator.Evaluate(g, f).Complete);
        }

        private static QuestStepState StateOf(QuestGuide g, FakeTrackerFacts f, string id)
        {
            var ev = QuestTrackerEvaluator.Evaluate(g, f);
            return ev.Steps[g.Steps.Select((s, i) => (s, i)).First(x => x.s.Id == id).i].State;
        }

        private static FakeTrackerFacts ThroughTraining()
            => new FakeTrackerFacts().Stamp("CallingStoneGiven").Stamp("CapAcademyPickup").Stamp("LeggingsAcademyPickUp")
                .Stamp("GauntletsAcademyPickUp").Stamp("AcademyTokenGiven");

        [TestMethod]
        public void Wasps_IsAnOptionalGuidedStep_BellowsIsRequired()
        {
            var g = Shipped().Get("TrainingAcademy");
            var wasps = g.Steps.Single(s => s.Id == "wasps");
            var bellows = g.Steps.Single(s => s.Id == "bellows");

            Assert.IsTrue(wasps.Optional, "wasps is optional: a skipped wasps reads skipped, never done");
            Assert.AreEqual(true, wasps.Guided, "...and guided (the Foreman pays XP), so it is the current step in its turn rather than silently skipped");
            Assert.IsFalse(wasps.Bypassable, "no workaround encoding: the owner prefers honest states");
            Assert.IsFalse(bellows.Optional, "a step whose reward gates access is never optional (it pays the Academy Library Key)");
            Assert.IsFalse(bellows.Bypassable);
            Assert.AreEqual(1, g.Steps.Count(s => s.Optional), "wasps is the only optional step in the Academy guide");
            Assert.IsTrue(g.IsMarkable(g.Steps.ToList().IndexOf(wasps)));
            Assert.IsFalse(g.IsMarkable(g.Steps.ToList().IndexOf(bellows)));
            Assert.AreEqual("Give Thrungus Bellows to the Blacksmith for the Library Key.", bellows.Text, "the step says why it matters");
            Assert.IsTrue(System.Text.Encoding.UTF8.GetByteCount(bellows.Text) <= 64, "the pin label is the whole text");
            Assert.AreEqual("Side task: give a Carpenter Wasp Wing to the Academy Foreman.", wasps.Text);
        }

        [TestMethod]
        public void NoStepReadsTheExitTokenStamp_SoTheShortcutIsNeverGuided()
        {
            var g = Shipped().Get("TrainingAcademy");

            Assert.IsFalse(g.Steps.Any(s => s.Id == "exit-token"));
            Assert.IsFalse(g.ReferencedStamps.Contains("AcademeyExitTokenGiven"));
            Assert.IsFalse(g.Steps.Any(s => s.Text.Contains("Exit Token", StringComparison.OrdinalIgnoreCase)));
        }

        [TestMethod]
        public void TheOrbInThePack_CarriesBellowsToDone_ButNeverWasps()
        {
            var g = Shipped().Get("TrainingAcademy");
            var f = ThroughTraining().Items(29336, 1);

            // The orb in the pack is the hive step's own condition, which carries every earlier REQUIRED step to done: this is the
            // "player went past both" shape. The optional wasps step never carries to done: it reads skipped (Todo, not Current).
            Assert.AreEqual("sentry", Current(g, f));
            Assert.AreEqual(QuestStepState.Done, StateOf(g, f, "bellows"));
            Assert.AreEqual(QuestStepState.Todo, StateOf(g, f, "wasps"));
        }

        [TestMethod]
        public void BellowsDoneWithoutWasps_ReadsWaspsSkippedNotDone()
        {
            var g = Shipped().Get("TrainingAcademy");
            var f = ThroughTraining().Stamp("BellowsNewbieTurnedIn");

            Assert.AreEqual(QuestStepState.Done, StateOf(g, f, "bellows"));
            // wasps is an optional guided step: a later required step passes it over, but it never carries to done, so a wasps the player
            // walked past reads Todo (skipped), not Done.
            Assert.AreEqual(QuestStepState.Todo, StateOf(g, f, "wasps"), "a walked-past wasps is skipped, not done");
            Assert.AreEqual("hive", Current(g, f));
        }

        [TestMethod]
        public void WaspsDoneWithoutBellows_LeavesBellowsCurrent()
        {
            var g = Shipped().Get("TrainingAcademy");
            var f = ThroughTraining().Stamp("WaspWingDone");

            Assert.AreEqual(QuestStepState.Done, StateOf(g, f, "wasps"));
            Assert.AreEqual(QuestStepState.Current, StateOf(g, f, "bellows"));
            Assert.AreEqual("bellows", Current(g, f), "the key is required: bellows blocks the current step");
        }

        [TestMethod]
        public void SkippingWasps_MovesTheCurrentStepToBellows_WaspsStaysNotDone()
        {
            var g = Shipped().Get("TrainingAcademy");
            var f = ThroughTraining();

            Assert.AreEqual("wasps", Current(g, f));
            Assert.AreEqual(QuestStepState.Current, StateOf(g, f, "wasps"));

            // the player skips the step by hand (/quest mark): a mark row in the current run, which on a guided step means skipped
            var index = g.Steps.ToList().FindIndex(s => s.Id == "wasps");
            f.Stamp(g.MarkStamp(index));

            Assert.AreEqual("bellows", Current(g, f), "a skipped wasps no longer holds the pointer");
            Assert.AreEqual(QuestStepState.Todo, StateOf(g, f, "wasps"), "skipped is not done");
            var flags = QuestTrackerEvaluator.Evaluate(g, f).Steps[index].Flags;
            Assert.IsTrue(flags.HasFlag(QuestStepFlags.Marked) && flags.HasFlag(QuestStepFlags.Guided), "the client can offer unskip");

            // doing it for real afterwards still reads done
            f.Stamp("WaspWingDone");
            Assert.AreEqual(QuestStepState.Done, StateOf(g, f, "wasps"));
        }

        [TestMethod]
        public void AnUndoneWaspsStep_NeverBlocksTheDetectorsBehindIt()
        {
            var g = Shipped().Get("TrainingAcademy");
            var ev = QuestTrackerEvaluator.Evaluate(g, ThroughTraining());
            var bellows = g.Steps.ToList().FindIndex(s => s.Id == "bellows");

            Assert.IsTrue(QuestTrackerDetectors.Reachable(g, ev, bellows), "bellows is reachable while wasps is undone (a guided optional step does not block)");
        }

        [TestMethod]
        public void CompletionSurvivesTheExitPortalErase_ThroughTheLatch()
        {
            var rig = new FeedRig { Catalog = Shipped(), Primary = "v1|TrainingAcademy" };
            rig.Facts.Stamp("SentryTaskComplete");
            rig.Tick();
            Assert.AreEqual("v1|TrainingAcademy|done", rig.Primary);

            // The retail exit portals erase these stamps (world DB: portal emotes 29337-29340, category 4, type 31).
            foreach (var s in new[] { "SentryTaskComplete", "AcademyTokenGiven", "WaspWingDone", "CapAcademyPickup", "LeggingsAcademyPickUp", "GauntletsAcademyPickUp" })
                rig.Facts.Erase(s);

            rig.Feed.Resync();
            rig.Tick(1000);

            Assert.IsTrue(rig.Decode().Flags.HasFlag(QuestBlockFlags.Complete));
            Assert.AreEqual(0xFF, rig.Decode().Current);
        }

        [TestMethod]
        public void LeavingTheAcademy_Untracks_AndInsideNever()
        {
            var catalog = Shipped();
            var primary = "v1|TrainingAcademy";
            var said = 0;
            var watch = new QuestTrackerLeave();

            bool Tick(ushort lb) => watch.Tick(lb, new QuestTrackerLeave.Environment
            {
                ReadPrimary = () => primary,
                ClearPrimary = () => primary = null,
                Say = _ => said++,
                Catalog = () => catalog,
                Enabled = () => true,
            });

            var set = catalog.Get("TrainingAcademy").LandblockSets["academy"];
            Assert.IsFalse(Tick(set[0]), "first tick inside");

            foreach (var lb in set)
                Assert.IsFalse(Tick(lb), "inside copy 0x" + lb.ToString("X4"));

            Assert.AreEqual("v1|TrainingAcademy", primary);

            Assert.IsTrue(Tick(0xA9B4), "teleported out (Jonathan skip)");
            Assert.IsNull(primary);
            Assert.AreEqual(1, said);
        }

        // ---------------------------------------------------------------- the Quest Log after leaving (completion row)

        /// <summary>Applies the pure half of Player.WriteQuestTrackerPrimary (RetrackErase, then CompletionWrites) to fake facts.</summary>
        private sealed class PrimaryWriter
        {
            public readonly FakeTrackerFacts Facts = new();
            public readonly QuestGuideCatalog Catalog;
            public string Primary;
            public bool WithCompletionRow = true;

            public PrimaryWriter(QuestGuideCatalog catalog) => Catalog = catalog;

            private void Apply(System.Collections.Generic.IEnumerable<DetectorWrite> writes)
            {
                foreach (var w in writes)
                {
                    if (w.EraseFirst)
                        Facts.Erase(w.Stamp);

                    if (w.Update)
                        Facts.Stamp(w.Stamp);
                }
            }

            public void Write(string value)
            {
                Apply(QuestTrackerDetectors.RetrackErase(Primary, value, Catalog, Facts));

                if (WithCompletionRow)
                    Apply(QuestTrackerDetectors.CompletionWrites(Primary, value, Catalog, Facts));

                Primary = value;
            }
        }

        private static bool LogReadsComplete(QuestGuideCatalog catalog, FakeTrackerFacts facts, string primary)
        {
            QuestTrackerPrimary.Parse(primary, out var id, out var done);
            return QuestTrackerLog.Entry(catalog.Get("TrainingAcademy"), facts, id, done).Flags.HasFlag(QuestLogFlags.Complete);
        }

        private static readonly string[] PortalErases = { "SentryTaskComplete", "AcademyTokenGiven", "WaspWingDone", "CapAcademyPickup", "LeggingsAcademyPickUp", "GauntletsAcademyPickUp" };

        [TestMethod]
        public void SentryRoute_AfterTheLeave_TheQuestLogStillReadsComplete()
        {
            var catalog = Shipped();
            var w = new PrimaryWriter(catalog) { Primary = "v1|TrainingAcademy" };
            w.Facts.Stamp("SentryTaskComplete");

            w.Write("v1|TrainingAcademy|done"); // the feed or the desktop latch saw it complete
            Assert.IsTrue(w.Facts.HasQuest("QuestTracker:TrainingAcademy"), "the latch transition wrote the completion row");

            foreach (var s in PortalErases)
                w.Facts.Erase(s); // the retail exit portal erases the stamps, then teleports

            w.Write(null); // the leave check clears the primary

            Assert.IsFalse(w.Facts.HasQuest("SentryTaskComplete"));
            Assert.IsTrue(LogReadsComplete(catalog, w.Facts, w.Primary), "Complete is read from the completion row, not from the erased stamp");
        }

        [TestMethod]
        public void SentryRoute_WithoutTheCompletionRow_TheLogLosesTheFinish_ControlForTheFix()
        {
            var catalog = Shipped();
            var w = new PrimaryWriter(catalog) { Primary = "v1|TrainingAcademy", WithCompletionRow = false };
            w.Facts.Stamp("SentryTaskComplete");
            w.Write("v1|TrainingAcademy|done");

            foreach (var s in PortalErases)
                w.Facts.Erase(s);

            w.Write(null);

            Assert.IsFalse(LogReadsComplete(catalog, w.Facts, w.Primary), "the latch-loss this PR fixes: the log honours the latch for the primary only");
        }

        [TestMethod]
        public void JonathanRoute_AfterTheLeave_TheQuestLogDoesNotReadComplete()
        {
            var catalog = Shipped();
            var w = new PrimaryWriter(catalog) { Primary = "v1|TrainingAcademy" };
            w.Facts.Stamp("CallingStoneGiven").Stamp("CapAcademyPickup").Stamp("LeggingsAcademyPickUp").Stamp("GauntletsAcademyPickUp");

            // Jonathan's hand-back teleports out with the Academy unfinished (no Sentry stamp, so never latched)
            w.Write(null);

            Assert.IsFalse(w.Facts.HasQuest("QuestTracker:TrainingAcademy"), "no completion row for an unfinished guide");
            Assert.IsFalse(LogReadsComplete(catalog, w.Facts, w.Primary));
        }

        [TestMethod]
        public void ReTrackingTheFinishedAcademy_StartsAFreshRun()
        {
            var catalog = Shipped();
            var w = new PrimaryWriter(catalog) { Primary = "v1|TrainingAcademy" };
            w.Facts.Stamp("SentryTaskComplete");
            w.Write("v1|TrainingAcademy|done");
            w.Facts.Erase("SentryTaskComplete");
            w.Write(null);
            Assert.IsTrue(LogReadsComplete(catalog, w.Facts, w.Primary));

            w.Write("v1|TrainingAcademy"); // /quest track TrainingAcademy

            Assert.IsFalse(w.Facts.HasQuest("QuestTracker:TrainingAcademy"), "a re-track of a finished guide erases the row");
            Assert.IsFalse(LogReadsComplete(catalog, w.Facts, w.Primary));
        }
    }
}
