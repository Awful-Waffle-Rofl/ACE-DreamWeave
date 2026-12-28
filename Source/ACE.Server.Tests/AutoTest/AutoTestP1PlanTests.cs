using System.Collections.Generic;
using System.Linq;

using ACE.Entity.Enum;
using ACE.Server.AutoTest;
using ACE.Server.QuestTracker;
using ACE.Server.Tests.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.AutoTest
{
    /// <summary>The pure halves of track, assert tracked, goto set and the name= key.</summary>
    [TestClass]
    public class AutoTestP1PlanTests
    {
        // ---- the track decision: the SAME rule /quest track makes, as a code

        private static QuestGuide Locked() => Guide("L", new[] { Step("s", Stamp("LDone")) }, requires: new QuestCondition[] { Stamp("PreReq") });

        private static QuestGuide Seasonal() => Guide("S", new[] { Step("s", Stamp("SDone")) }, season: new QuestGuideSeason("SomeEvent", null));

        private static QuestGuide Area() => Guide("A", new[] { Step("s", Stamp("ADone")) }, untrackOnLeave: "zone",
            sets: new Dictionary<string, IReadOnlyList<ushort>> { ["zone"] = new ushort[] { 0x1234 } });

        [TestMethod]
        public void CheckTrackable_ReportsEachRefusalKind_AndNoneForAPlainGuide()
        {
            var plain = Guide("P", new[] { Step("s", Stamp("PDone")) });
            var facts = new FakeTrackerFacts();

            Assert.AreEqual(TrackRefusalKind.None, QuestTrackerCommandService.CheckTrackable(plain, Catalog(plain), facts, null, 0xA9B4).Kind);
            Assert.IsNull(QuestTrackerCommandService.CheckTrackable(plain, Catalog(plain), facts, null, 0xA9B4).Line);

            var locked = Locked();
            Assert.AreEqual(TrackRefusalKind.Locked, QuestTrackerCommandService.CheckTrackable(locked, Catalog(locked), facts, null, null).Kind);

            var seasonal = Seasonal();
            Assert.AreEqual(TrackRefusalKind.OutOfSeason, QuestTrackerCommandService.CheckTrackable(seasonal, Catalog(seasonal), facts, null, null).Kind);
            Assert.AreEqual(TrackRefusalKind.None, QuestTrackerCommandService.CheckTrackable(seasonal, Catalog(seasonal), new FakeTrackerFacts().EventOn("SomeEvent"), null, null).Kind, "in season");

            var area = Area();
            Assert.AreEqual(TrackRefusalKind.NotInArea, QuestTrackerCommandService.CheckTrackable(area, Catalog(area), facts, null, 0xA9B4).Kind);
            Assert.AreEqual(TrackRefusalKind.None, QuestTrackerCommandService.CheckTrackable(area, Catalog(area), facts, null, 0x1234).Kind, "inside the area");
            Assert.AreEqual(TrackRefusalKind.None, QuestTrackerCommandService.CheckTrackable(area, Catalog(area), facts, null, null).Kind, "an unknown landblock refuses nothing, as /quest track does");
        }

        [TestMethod]
        public void CheckTrackable_KeepsTheOrder_AreaThenLockedThenSeason()
        {
            var g = Guide("X", new[] { Step("s", Stamp("XDone")) }, requires: new QuestCondition[] { Stamp("PreReq") }, season: new QuestGuideSeason("SomeEvent", null),
                untrackOnLeave: "zone", sets: new Dictionary<string, IReadOnlyList<ushort>> { ["zone"] = new ushort[] { 0x1234 } });
            var cat = Catalog(g);
            var facts = new FakeTrackerFacts();

            Assert.AreEqual(TrackRefusalKind.NotInArea, QuestTrackerCommandService.CheckTrackable(g, cat, facts, null, 0xA9B4).Kind);
            Assert.AreEqual(TrackRefusalKind.Locked, QuestTrackerCommandService.CheckTrackable(g, cat, facts, null, 0x1234).Kind);
            Assert.AreEqual(TrackRefusalKind.OutOfSeason, QuestTrackerCommandService.CheckTrackable(g, cat, facts.Stamp("PreReq"), null, 0x1234).Kind);
        }

        [TestMethod]
        public void ChatTrack_SaysTheLineCheckTrackableReturns_AndWritesNothingOnARefusal()
        {
            foreach (var g in new[] { Locked(), Seasonal(), Area() })
            {
                var said = new List<string>();
                string written = "untouched";
                var facts = new FakeTrackerFacts();

                QuestTrackerCommandService.Track(new QuestTrackerCommandEnvironment
                {
                    Facts = facts,
                    Catalog = () => Catalog(g),
                    ReadPrimary = () => null,
                    WritePrimary = v => written = v,
                    Say = said.Add,
                    Landblock = () => 0xA9B4,
                }, g.Id);

                var check = QuestTrackerCommandService.CheckTrackable(g, Catalog(g), facts, null, 0xA9B4);

                Assert.AreNotEqual(TrackRefusalKind.None, check.Kind, g.Id);
                CollectionAssert.AreEqual(new[] { check.Line }, said, g.Id);
                Assert.AreEqual("untouched", written, g.Id);
            }
        }

        [TestMethod]
        public void ChatTrack_StillWritesThePrimary_ForAnAllowedGuide()
        {
            var g = Guide("P", new[] { Step("s", Stamp("PDone")) });
            var said = new List<string>();
            string written = null;

            QuestTrackerCommandService.Track(new QuestTrackerCommandEnvironment
            {
                Facts = new FakeTrackerFacts(), Catalog = () => Catalog(g), ReadPrimary = () => null, WritePrimary = v => written = v, Say = said.Add,
            }, "P");

            Assert.AreEqual("v1|P", written);
            Assert.AreEqual("Tracking: Title of P. /quest next shows your steps.", said.Single());
        }

        [TestMethod]
        public void ReasonOf_MapsEachKindToItsReplyCode()
        {
            Assert.AreEqual("locked", AutoTestTrackPlan.ReasonOf(TrackRefusalKind.Locked));
            Assert.AreEqual("outofseason", AutoTestTrackPlan.ReasonOf(TrackRefusalKind.OutOfSeason));
            Assert.AreEqual("notinarea", AutoTestTrackPlan.ReasonOf(TrackRefusalKind.NotInArea));
            Assert.IsNull(AutoTestTrackPlan.ReasonOf(TrackRefusalKind.None));
        }

        [TestMethod]
        public void TrackedId_ReadsTheStoredPrimary_LatchedOrNot_AndNoneOtherwise()
        {
            Assert.AreEqual("G", AutoTestTrackPlan.TrackedId("v1|G"));
            Assert.AreEqual("G", AutoTestTrackPlan.TrackedId("v1|G|done"));
            Assert.AreEqual("none", AutoTestTrackPlan.TrackedId(null));
            Assert.AreEqual("none", AutoTestTrackPlan.TrackedId(""));
            Assert.AreEqual("none", AutoTestTrackPlan.TrackedId("v2|G"));

            Assert.IsTrue(AutoTestTrackPlan.IsTracked("v1|Gee", "gee"), "ignoring case");
            Assert.IsFalse(AutoTestTrackPlan.IsTracked("v1|Gee", "Other"));
            Assert.IsTrue(AutoTestTrackPlan.IsTracked(null, "none"));
            Assert.IsFalse(AutoTestTrackPlan.IsTracked("v1|Gee", "none"));
        }

        // ---- goto set: which landblock, which spot

        private static QuestGuide SetGuide(int realm = 0)
            => Guide("G", new[] { Step("enter", EnterDet("zone")) }, sets: new Dictionary<string, IReadOnlyList<ushort>> { ["zone"] = new ushort[] { 0x1234, 0x5678 } }, realm: realm);

        private static AutoTestSetResult Resolve(QuestGuide guide, string setKey, int index, System.Func<ushort, int, IReadOnlyList<AutoTestSpot>> spotsFor)
            => AutoTestSetPlan.Resolve(guide, setKey, index, AutoTestSetPlan.Immediate(spotsFor));

        [TestMethod]
        public void Resolve_IsPending_WhileTheLandblocksSpotsAreStillLoading_AndAsksTheSetsIthLandblockOnly()
        {
            var asked = new List<ushort>();
            var ready = false;
            AutoTestSpotLookup lookup = (ushort lb, int realm, out IReadOnlyList<AutoTestSpot> spots) => { asked.Add(lb); spots = ready ? Spots(lb, realm) : null; return ready; };

            var cold = AutoTestSetPlan.Resolve(SetGuide(), "zone", 1, lookup);
            Assert.AreEqual(AutoTestSetStatus.Pending, cold.Status);
            Assert.AreEqual((ushort)0x5678, cold.Landblock);

            ready = true;
            Assert.AreEqual(AutoTestSetStatus.Ok, AutoTestSetPlan.Resolve(SetGuide(), "zone", 1, lookup).Status);
            CollectionAssert.AreEqual(new ushort[] { 0x5678, 0x5678 }, asked);
        }

        [TestMethod]
        public void SpotCache_AnswersNotYetFirst_ThenTheLoadedSpots_ThenReloadsAfterItsTtl()
        {
            var gate = new System.Threading.ManualResetEventSlim(false);
            var loads = 0;
            long now = 1000;
            var cache = new AutoTestSpotCache((lb, realm) => { gate.Wait(5000); loads++; return Spots(lb, realm); }, () => now);

            Assert.IsFalse(cache.TryGet(0x1234, 0, out _), "cold: a load starts and the caller is told to retry");
            Assert.IsFalse(cache.TryGet(0x1234, 0, out _), "still loading");

            gate.Set();
            IReadOnlyList<AutoTestSpot> spots = null;
            var ok = false;

            for (var i = 0; i < 500 && !ok; i++)
            {
                ok = cache.TryGet(0x1234, 0, out spots);

                if (!ok)
                    System.Threading.Thread.Sleep(10);
            }

            Assert.IsTrue(ok, "the load finished");
            Assert.AreEqual(5, spots.Count);
            Assert.AreEqual(1, loads, "one load served both asks");

            Assert.IsTrue(cache.TryGet(0x1234, 0, out _));
            Assert.AreEqual(1, loads, "cached: no second load");

            now += AutoTestSpotCache.TtlMs + 1;
            Assert.IsFalse(cache.TryGet(0x1234, 0, out _), "expired: reloads");

            Assert.IsFalse(cache.TryGet(0x1234, 7, out _), "another realm is its own entry");
        }

        [TestMethod]
        public void SpotCache_ALoadThatThrows_AnswersNoSpots_NotAnEndlessPend()
        {
            var cache = new AutoTestSpotCache((lb, realm) => throw new System.InvalidOperationException("db down"));
            Assert.IsFalse(cache.TryGet(0x1234, 0, out _));

            IReadOnlyList<AutoTestSpot> spots = null;
            var ok = false;

            for (var i = 0; i < 500 && !ok; i++)
            {
                ok = cache.TryGet(0x1234, 0, out spots);

                if (!ok)
                    System.Threading.Thread.Sleep(10);
            }

            Assert.IsTrue(ok);
            Assert.AreEqual(0, spots.Count);
        }

        private static IReadOnlyList<AutoTestSpot> Spots(ushort lb, int realm) => new[]
        {
            new AutoTestSpot((uint)lb << 16 | 0x0101, 50, 60, 70, 2),
            new AutoTestSpot((uint)lb << 16 | 0x0100, 10, 20, 30, 1),
            new AutoTestSpot((uint)lb << 16 | 0x0102, 11, 21, 31, 1),
            new AutoTestSpot(0x9999u << 16 | 0x0001, 1, 1, 1, 0),   // a link child with a neighbour's cell: never used
            new AutoTestSpot((uint)lb << 16 | 0x0103, 1, 1, 1, -1), // a portal or other skipped type: never used
        };

        [TestMethod]
        public void Resolve_PicksTheIthLandblock_AndItsBestStandingPlace()
        {
            var r0 = Resolve(SetGuide(), "zone", 0, Spots);
            var r1 = Resolve(SetGuide(), "zone", 1, Spots);

            Assert.AreEqual(AutoTestSetStatus.Ok, r0.Status);
            Assert.AreEqual((ushort)0x1234, r0.Landblock);
            Assert.AreEqual(2, r0.Count);
            Assert.AreEqual(0x12340100u, r0.Spot.Cell, "lowest tier, then lowest cell");
            Assert.AreEqual((ushort)0x5678, r1.Landblock);
            Assert.AreEqual(0x56780100u, r1.Spot.Cell);
        }

        [TestMethod]
        public void Resolve_PassesTheGuidesRealmToTheSpotSource()
        {
            var seen = new List<(ushort, int)>();
            Resolve(SetGuide(realm: 7), "zone", 1, (lb, realm) => { seen.Add((lb, realm)); return Spots(lb, realm); });

            CollectionAssert.AreEqual(new[] { ((ushort)0x5678, 7) }, seen);
        }

        [TestMethod]
        public void Resolve_Refusals()
        {
            Assert.AreEqual(AutoTestSetStatus.UnknownSet, Resolve(SetGuide(), "nope", 0, Spots).Status);
            Assert.AreEqual(AutoTestSetStatus.UnknownSet, Resolve(SetGuide(), null, 0, Spots).Status);

            var bad = Resolve(SetGuide(), "zone", 2, Spots);
            Assert.AreEqual(AutoTestSetStatus.BadIndex, bad.Status);
            Assert.AreEqual(2, bad.Count);

            var none = Resolve(SetGuide(), "zone", 1, (lb, r) => new[] { new AutoTestSpot(0x9999u << 16, 0, 0, 0, 0), new AutoTestSpot((uint)lb << 16, 0, 0, 0, -1) });
            Assert.AreEqual(AutoTestSetStatus.NoPlacement, none.Status);
            Assert.AreEqual((ushort)0x5678, none.Landblock);

            Assert.AreEqual(AutoTestSetStatus.NoPlacement, Resolve(SetGuide(), "zone", 0, (lb, r) => null).Status);
        }

        [TestMethod]
        public void Resolve_MatchesTheSetKeyIgnoringCase()
        {
            Assert.AreEqual(AutoTestSetStatus.Ok, Resolve(SetGuide(), "ZONE", 0, Spots).Status);
        }

        [TestMethod]
        public void TierOf_PrefersSafeStandingPlaces_AndSkipsPortalsAndFixtures()
        {
            Assert.AreEqual(0, AutoTestSetPlan.TierOf(WeenieType.LifeStone, false));
            Assert.AreEqual(0, AutoTestSetPlan.TierOf(WeenieType.Vendor, false));
            Assert.AreEqual(1, AutoTestSetPlan.TierOf(WeenieType.Creature, false));
            Assert.AreEqual(2, AutoTestSetPlan.TierOf(WeenieType.Creature, true));
            Assert.AreEqual(3, AutoTestSetPlan.TierOf(WeenieType.Chest, true));

            foreach (var skipped in new[] { WeenieType.Portal, WeenieType.HotSpot, WeenieType.PressurePlate, WeenieType.Switch, WeenieType.Door, WeenieType.Generic, WeenieType.Corpse })
                Assert.AreEqual(-1, AutoTestSetPlan.TierOf(skipped, false), skipped.ToString());
        }

        // ---- the name= key

        [TestMethod]
        public void WithName_AppendsNameLast_AndNothingWhenTheWeenieHasNone()
        {
            var pairs = new[] { ("wcid", "5"), ("n", "1") };

            CollectionAssert.AreEqual(new[] { ("wcid", "5"), ("n", "1"), ("name", "Academy Greeter") }, AutoTestNames.WithName(pairs, "Academy Greeter"));
            CollectionAssert.AreEqual(pairs, AutoTestNames.WithName(pairs, null));
            CollectionAssert.AreEqual(pairs, AutoTestNames.WithName(pairs, ""));
        }

        [TestMethod]
        public void NameKey_IsPercentEncoded_AndLastOnTheLine()
        {
            var line = AutoTestReply.Line("3", "goto-npc", AutoTestReply.Ok, null,
                AutoTestNames.WithName(new[] { ("cell", "01AD0001"), ("n", "1"), ("i", "0") }, "Academy Greeter, Esq: 100%"));

            Assert.AreEqual("@@T1 3 goto-npc OK cell=01AD0001 n=1 i=0 name=Academy%20Greeter%2C%20Esq%3A%20100%25", line);
        }

        [TestMethod]
        public void SpawnReply_CarriesNameBetweenNAndTheGuidList()
        {
            var lines = AutoTestReply.Paged("1", "spawn", AutoTestReply.Ok,
                AutoTestNames.WithName(new[] { ("wcid", "9"), ("n", "2") }, "Drudge Skulker"), "guids", new[] { "7F000001", "7F000002" });

            Assert.AreEqual("@@T1 1 spawn OK wcid=9 n=2 name=Drudge%20Skulker guids=7F000001,7F000002", lines.Single());
        }

        [TestMethod]
        public void PinnedWcid_IsTheWeenieAStepsEffectivePinPointsAt_AndZeroForAnyOtherPin()
        {
            Assert.AreEqual(30991u, AutoTestNames.PinnedWcid(Step("a", Manual(), npc: 30991)), "the npc with no authored pin");
            Assert.AreEqual(55u, AutoTestNames.PinnedWcid(Step("b", Manual(), pin: new ByWcidLocation(55))), "a {wcid} pin");
            Assert.AreEqual(55u, AutoTestNames.PinnedWcid(Step("b", Manual(), npc: 30991, pin: new ByWcidLocation(55))), "the authored pin wins over the npc");
            Assert.AreEqual(0u, AutoTestNames.PinnedWcid(Step("c", Manual(), npc: 30991, pin: new AbsoluteLocation(0x01AD0001, 1, 2, 3, null))), "an authored absolute pin names no object");
            Assert.AreEqual(0u, AutoTestNames.PinnedWcid(Step("d", Manual(), npc: 30991, pin: new RelativeLocation("zone", 0x01AD, 1, 2, 3))));
            Assert.AreEqual(0u, AutoTestNames.PinnedWcid(Step("e", Manual())));
            Assert.AreEqual(0u, AutoTestNames.PinnedWcid(null));
        }
    }
}
