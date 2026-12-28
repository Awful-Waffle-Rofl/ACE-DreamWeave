using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

using ACE.Server.Managers;
using ACE.Server.QuestTracker;
using ACE.Server.Tests.QuestTracker.Portals;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>
    /// The v2 "Quest started" offer (kind 3): none while the tracked primary is a guide of the new-player series (rule 1), and when one stamp starts
    /// several guides at once, only those whose giver stands on the player's landblock (rule 2). Every case asserts on what was SENT.
    /// </summary>
    [TestClass]
    public class QuestTrackerStartedOffersTests
    {
        private const ushort Here = 0xA9B4;
        private const ushort There = 0x1234;
        private const int GiverHere = 1001;
        private const int GiverThere = 1002;

        [ClassInitialize]
        public static void ClassInit(TestContext _) => DefaultPropertyManager.LoadDefaultProperties();

        private static QuestGuideNext Then(params string[] ids)
            => new(QuestGuideNextOn.Complete, ids.Select(i => new QuestGuideNextCandidate(i, null)).ToArray());

        /// <summary>A guide whose first step reads <paramref name="stamp"/>, so that one stamp starts every guide made with it.</summary>
        private static QuestGuide Sibling(string id, string stamp, int giverWcid = 0, QuestGuideNext next = null)
            => Guide(id, new[] { Step("a", Stamp(stamp)), Step("b", Stamp(id + "B")) }, title: id + " Quest",
                giver: giverWcid > 0 ? new QuestGuideGiver(giverWcid, id + " giver") : null, next: next);

        private static QuestGuide Plain(string id) => Guide(id, new[] { Step("a", Stamp(id + "A")) }, title: id + " Quest");

        private static ACE.Entity.Position At(ushort landblock) => Fx.Pos((uint)landblock << 16 | 0x0021);

        private static WcidPlacement On(ushort landblock, ushort? realm = null) => new((uint)landblock << 16 | 0x0021, 1, 2, 3, realm);

        private static FakePlacements Givers()
        {
            var p = new FakePlacements();
            p.Map[GiverHere] = new List<WcidPlacement> { On(Here) };
            p.Map[GiverThere] = new List<WcidPlacement> { On(There) };
            return p;
        }

        private static FeedRig Rig(string primary, FakePlacements givers, params QuestGuide[] guides)
        {
            var rig = new FeedRig(where: At(Here), giverPlacements: givers) { Catalog = Catalog(guides), Primary = primary };
            rig.Feed.SetClientVersion(2);
            rig.Tick();
            return rig;
        }

        private static void Start(FeedRig rig, string stamp)
        {
            rig.Facts.Stamp(stamp);
            rig.Feed.OnQuestChanged(stamp);
            rig.Tick(300);
        }

        /// <summary>The guide ids of every kind 3 sent, in order.</summary>
        private static List<string> StartedIds(FeedRig rig)
            => rig.Sent.Where(b => b[4] == (byte)QuestTrackerKind.QuestStarted)
                .Select(b => System.Text.Encoding.UTF8.GetString(b, 16, BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(14)))).ToList();

        // ------------------------------------------------------------------ rule 1: the new-player series

        [TestMethod]
        public void Series_TrackedSeriesGuide_OneStampStartingThreeSiblings_SendsNothing()
        {
            var rig = Rig("v1|PathA", Givers(),
                Sibling("TrainingAcademy", "AcademyDone", next: Then("PathA")),
                Sibling("PathA", "Shared", GiverHere),
                Sibling("PathB", "Shared", GiverHere),
                Sibling("PathC", "Shared", GiverThere),
                Sibling("PathD", "Shared", GiverHere));

            Start(rig, "Shared");

            Assert.AreEqual(0, rig.Feed.StartedSendCount);
            Assert.AreEqual(0, StartedIds(rig).Count);
        }

        [TestMethod]
        public void Series_TheGuideTwoHopsDownTheChain_AlsoSuppresses()
        {
            var rig = Rig("v1|Deep", Givers(),
                Sibling("TrainingAcademy", "AcademyDone", next: Then("Mid")),
                Sibling("Mid", "MidDone", next: Then("Deep")),
                Sibling("Deep", "DeepStart"),
                Sibling("Other1", "Shared", GiverHere));

            Start(rig, "Shared");

            Assert.AreEqual(0, rig.Feed.StartedSendCount, "Other1 is not announced while the player tracks a guide two hops down the series");
        }

        [TestMethod]
        public void Series_ALatchedDoneSeriesPrimary_StillCountsAsTrackingTheSeries()
        {
            var rig = Rig("v1|PathA|done", Givers(),
                Sibling("TrainingAcademy", "AcademyDone", next: Then("PathA")),
                Sibling("PathA", "Shared", GiverHere),
                Sibling("PathB", "Shared", GiverHere));

            Start(rig, "Shared");

            Assert.AreEqual(0, rig.Feed.StartedSendCount);
        }

        [TestMethod]
        public void Series_Derive_FollowsNextLinksTransitively_AndSkipsUnrelatedGuides()
        {
            var catalog = Catalog(
                Sibling("TrainingAcademy", "S0", next: Then("One", "Fork")),
                Sibling("One", "S1", next: Then("Two")),
                Sibling("Two", "S2", next: Then("TrainingAcademy")), // a cycle back must not loop
                Sibling("Fork", "S3"),
                Sibling("Unrelated", "S4", next: Then("One")));       // points INTO the series, is not reachable FROM it

            var ids = QuestTrackerSeries.Derive(catalog);

            CollectionAssert.AreEquivalent(new[] { "TrainingAcademy", "One", "Two", "Fork" }, ids.ToArray());
            Assert.IsFalse(ids.Contains("Unrelated"));
            Assert.AreEqual(0, QuestTrackerSeries.Derive(Catalog(Sibling("One", "S1"))).Count, "no Training Academy guide, no series");
        }

        // ------------------------------------------------------------------ rule 2: the player's own town

        [TestMethod]
        public void Location_SeveralStarted_OnlyTheGuideWhoseGiverIsOnThePlayersLandblockIsSent()
        {
            var rig = Rig("v1|Tracked", Givers(),
                Plain("Tracked"),
                Sibling("TownA", "Shared", GiverHere),
                Sibling("TownB", "Shared", GiverThere));

            Start(rig, "Shared");

            CollectionAssert.AreEqual(new[] { "TownA" }, StartedIds(rig));
            Assert.AreEqual(1, rig.Feed.StartedSendCount);
        }

        [TestMethod]
        public void Location_SeveralStarted_NoneOnTheLandblock_SendsNothing()
        {
            var rig = Rig("v1|Tracked", Givers(),
                Plain("Tracked"),
                Sibling("TownA", "Shared", GiverThere),
                Sibling("TownB", "Shared", GiverThere),
                Sibling("NoGiver", "Shared"));

            Start(rig, "Shared");

            Assert.AreEqual(0, rig.Feed.StartedSendCount);
        }

        [TestMethod]
        public void Location_ThePlacementsRealmIsIgnored()
        {
            var givers = Givers();
            givers.Map[GiverHere] = new List<WcidPlacement> { On(Here, realm: 2) };
            var rig = Rig("v1|Tracked", givers,
                Plain("Tracked"),
                Sibling("TownA", "Shared", GiverHere),
                Sibling("TownB", "Shared", GiverThere));

            Start(rig, "Shared");

            CollectionAssert.AreEqual(new[] { "TownA" }, StartedIds(rig));
        }

        [TestMethod]
        public void Location_ExactlyOneStarted_IsSentWhereverItsGiverStands()
        {
            var rig = Rig("v1|Tracked", Givers(), Plain("Tracked"), Sibling("Far", "Shared", GiverThere));

            Start(rig, "Shared");

            CollectionAssert.AreEqual(new[] { "Far" }, StartedIds(rig));
        }

        [TestMethod]
        public void Location_NothingTracked_ASingleStartedGuideWithAFarGiver_IsSent()
        {
            var rig = Rig(null, Givers(), Sibling("Far", "Shared", GiverThere));

            Start(rig, "Shared");

            CollectionAssert.AreEqual(new[] { "Far" }, StartedIds(rig));
        }

        [TestMethod]
        public void Location_PlacementsLoading_ThenResolvedWithinTheGiveUp_SendsTheRightOne()
        {
            var givers = Givers();
            givers.Loading.Add(GiverHere);
            givers.Loading.Add(GiverThere);
            var rig = Rig("v1|Tracked", givers,
                Plain("Tracked"),
                Sibling("TownA", "Shared", GiverHere),
                Sibling("TownB", "Shared", GiverThere));

            Start(rig, "Shared");
            Assert.AreEqual(0, rig.Feed.StartedSendCount, "waits while the placements load");

            rig.Tick(QuestTrackerFeed.WorldQuestWarmRetryMs);
            Assert.AreEqual(0, rig.Feed.StartedSendCount, "still loading, still waiting");

            givers.Loading.Clear();
            rig.Tick(QuestTrackerFeed.WorldQuestWarmRetryMs);

            CollectionAssert.AreEqual(new[] { "TownA" }, StartedIds(rig));

            rig.Tick(QuestTrackerFeed.LogWarmGiveUpMs + 1000);
            Assert.AreEqual(1, rig.Feed.StartedSendCount, "sent once");
        }

        [TestMethod]
        public void Location_PlacementsStillLoadingAtTheGiveUp_SendsNothing()
        {
            var givers = Givers();
            givers.Loading.Add(GiverHere);
            givers.Loading.Add(GiverThere);
            var rig = Rig("v1|Tracked", givers,
                Plain("Tracked"),
                Sibling("TownA", "Shared", GiverHere),
                Sibling("TownB", "Shared", GiverThere));

            Start(rig, "Shared");

            for (var i = 0; i < 20; i++)
                rig.Tick(QuestTrackerFeed.WorldQuestWarmRetryMs);

            Assert.IsTrue(20 * QuestTrackerFeed.WorldQuestWarmRetryMs > QuestTrackerFeed.LogWarmGiveUpMs, "the loop outlasts the give-up");

            givers.Loading.Clear(); // arriving after the give-up changes nothing: the group was dropped
            rig.Tick(QuestTrackerFeed.LogWarmGiveUpMs);

            Assert.AreEqual(0, rig.Feed.StartedSendCount);
        }

        // ------------------------------------------------------------------ a suppressed guide stays suppressed

        [TestMethod]
        public void Suppressed_ByTheSeries_IsNeverAnnouncedLater()
        {
            var rig = Rig("v1|PathA", Givers(),
                Sibling("TrainingAcademy", "AcademyDone", next: Then("PathA")),
                Sibling("PathA", "Shared", GiverHere),
                Sibling("PathB", "Shared", GiverHere),
                Plain("Tracked"));

            Start(rig, "Shared");
            Assert.AreEqual(0, rig.Feed.StartedSendCount);

            // The player moves off the series, loses the stamp and gets it back: PathB was recorded as announced, so no offer now.
            rig.Primary = "v1|Tracked";
            rig.Facts.Erase("Shared");
            rig.Feed.OnQuestChanged("Shared");
            rig.Tick(300);
            Start(rig, "Shared");
            Start(rig, "PathBB");

            Assert.AreEqual(0, rig.Feed.StartedSendCount);
        }

        [TestMethod]
        public void Suppressed_ByLocation_IsNeverAnnouncedLater()
        {
            var rig = Rig("v1|Tracked", Givers(),
                Plain("Tracked"),
                Sibling("TownA", "Shared", GiverHere),
                Sibling("TownB", "Shared", GiverThere));

            Start(rig, "Shared");
            CollectionAssert.AreEqual(new[] { "TownA" }, StartedIds(rig));

            rig.Facts.Erase("Shared");
            rig.Feed.OnQuestChanged("Shared");
            rig.Tick(300);
            rig.Where = At(There); // now standing where TownB's giver is
            Start(rig, "Shared");
            Start(rig, "TownBB");

            CollectionAssert.AreEqual(new[] { "TownA" }, StartedIds(rig), "TownB was recorded as announced when it was passed over; TownA is not offered twice");
        }

        // ------------------------------------------------------------------ the pending group, and the production wiring

        [TestMethod]
        public void Location_PartialAnswerAtTheGiveUp_AnnouncesTheResolvedGuideOnTheLandblock_AndSilencesTheUnresolved()
        {
            var givers = Givers();
            givers.Loading.Add(GiverThere); // B's query never finishes
            var rig = Rig("v1|Tracked", givers,
                Plain("Tracked"),
                Sibling("TownA", "Shared", GiverHere),
                Sibling("TownB", "Shared", GiverThere));

            Start(rig, "Shared");
            Assert.AreEqual(0, rig.Feed.StartedSendCount, "A's answer is in, but the group waits for B until the give-up");

            for (var i = 0; i < 20; i++)
                rig.Tick(QuestTrackerFeed.WorldQuestWarmRetryMs);

            CollectionAssert.AreEqual(new[] { "TownA" }, StartedIds(rig), "deliberate: the resolved guide on the landblock is announced at the give-up, the unresolved one stays silent");
        }

        [TestMethod]
        public void Location_TrackingAGuideOfTheGroupWhileItWaits_DoesNotSendThatGuide()
        {
            var givers = Givers();
            givers.Loading.Add(GiverHere);
            var rig = Rig("v1|Tracked", givers,
                Plain("Tracked"),
                Sibling("TownA", "Shared", GiverHere),
                Sibling("TownB", "Shared", GiverThere));

            Start(rig, "Shared");
            Assert.AreEqual(0, rig.Feed.StartedSendCount);

            rig.Primary = "v1|TownA"; // the player tracks TownA while its giver's placements load
            givers.Loading.Clear();
            rig.Tick(QuestTrackerFeed.WorldQuestWarmRetryMs);
            rig.Tick(QuestTrackerFeed.WorldQuestWarmRetryMs);

            Assert.AreEqual(0, rig.Feed.StartedSendCount, "TownA is tracked now (never offered); TownB's giver is elsewhere");
        }

        [TestMethod]
        public void Location_ACatalogChangeWhileAGroupWaits_SendsNothingStale()
        {
            var givers = Givers();
            givers.Loading.Add(GiverHere);
            var rig = Rig("v1|Tracked", givers,
                Plain("Tracked"),
                Sibling("TownA", "Shared", GiverHere),
                Sibling("TownB", "Shared", GiverThere));

            Start(rig, "Shared");

            rig.Catalog = Catalog(Plain("Tracked"), Sibling("TownA", "Shared", GiverHere), Sibling("TownB", "Shared", GiverThere)); // a reload: a new catalog instance
            givers.Loading.Clear();
            rig.Tick(QuestTrackerFeed.WorldQuestWarmRetryMs);
            rig.Tick(QuestTrackerFeed.WorldQuestWarmRetryMs);

            Assert.AreEqual(0, rig.Feed.StartedSendCount, "the old catalog's group is dropped; the rebuilt baseline treats both guides as already started");
        }

        /// <summary>
        /// The feed's null Placements means "no location filter", so a Player that stops wiring it silently brings the sibling offers back and every
        /// FeedRig test stays green. Pin the production wiring (a source scan, like SummonDamageFeedTests).
        /// </summary>
        [TestMethod]
        public void Wiring_PlayerQuestTracker_SetsPlacementsToTheWorldPlacements()
        {
            var path = Path.Combine(FindRepoRoot(), "Source", "ACE.Server", "WorldObjects", "Player_QuestTracker.cs");
            var code = string.Join("\n", File.ReadAllLines(path).Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)));

            Assert.IsTrue(Regex.IsMatch(code, @"new QuestTrackerFeedEnvironment\s*\{[^}]*\bPlacements\s*=\s*WorldWcidPlacements\.Instance\s*,", RegexOptions.Singleline),
                "Player_QuestTracker.cs must set Placements = WorldWcidPlacements.Instance inside the QuestTrackerFeedEnvironment initializer");
        }

        private static string FindRepoRoot()
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);

            while (directory != null)
            {
                if (File.Exists(Path.Combine(directory.FullName, "Source", "property-registry.tsv")))
                    return directory.FullName;

                directory = directory.Parent;
            }

            throw new AssertFailedException($"Could not find the repo root by walking up from {AppContext.BaseDirectory}.");
        }
    }
}
