using System.Collections.Generic;
using System.Linq;

using ACE.Entity;
using S3 = ACE.Server.QuestTracker.Portals;
using ACE.Server.QuestTracker;
using ACE.Server.QuestTracker.Portals;
using ACE.Server.Tests.QuestTracker.Portals;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>The planner and the S3-to-wire mapping: how the portal graph's answer becomes the pin block.</summary>
    [TestClass]
    public class QuestPinPlannerTests
    {
        private static AbsoluteLocation At(uint cell, double x = 10, double y = 20, double z = 0, int? realm = null) => new(cell, x, y, z, realm);

        private static QuestPinPlanner Planner(PortalGraph g, bool failed = false, IWcidPlacements placements = null, System.Func<ushort, bool> dungeon = null)
            => new(new QuestPinResolver(() => g, new RouteCache(), () => failed), dungeon ?? Fx.IsDungeon, placements);

        private static QuestGuide One(QuestLocation pin, params QuestLocation[] via)
            => Guide("G", new[] { Step("s", Manual(), npc: 30991, pin: pin, via: via) }, giver: new QuestGuideGiver(30991, "Academy Greeter"),
                sets: new Dictionary<string, IReadOnlyList<ushort>> { ["academy"] = new ushort[] { 0x7202, 0x7203, 0x7204, 0x7302 } });

        private static QuestPinPlan Plan(QuestPinPlanner p, QuestGuide g, Position player, PortalEdge previous = null) => p.Plan(g, g.Steps[0], player, previous);

        // ------------------------------------------------------------------ mapping

        [TestMethod]
        public void Mapper_CopiesEveryFieldAndTheEnumsAgreeOnTheirValues()
        {
            var r = new S3.QuestPinResult(S3.QuestPinMode.IndoorMarker, 0x01020304, 1.5f, -2.5f, 3.5f, 7, "label",
                S3.QuestPinFlags.Gated | S3.QuestPinFlags.RouteWaypoint | S3.QuestPinFlags.OtherRealm);
            var w = QuestPinMapper.ToWire(r, "Somewhere");

            Assert.AreEqual(ACE.Server.QuestTracker.QuestPinMode.IndoorMarker, w.Mode);
            Assert.AreEqual((ACE.Server.QuestTracker.QuestPinFlags)7, w.Flags);
            Assert.AreEqual(0x01020304u, w.CellId);
            Assert.AreEqual(1.5f, w.X);
            Assert.AreEqual(-2.5f, w.Y);
            Assert.AreEqual(3.5f, w.Z);
            Assert.AreEqual((ushort)7, w.RealmId);
            Assert.AreEqual("label", w.Label);
            Assert.AreEqual("Somewhere", w.Place);

            // The two enums must agree on every member, compared by NAME (a cast of a value to the other enum and back proves nothing).
            foreach (var m in System.Enum.GetValues<S3.QuestPinMode>())
            {
                var wire = System.Enum.Parse<ACE.Server.QuestTracker.QuestPinMode>(m.ToString());
                Assert.AreEqual((byte)wire, (byte)m, "the wire mode " + m + " has the same value as the portal graph's");
                Assert.AreEqual(wire, QuestPinMapper.ModeToWire(m), "the mapper maps " + m + " to the wire member of that name");
            }

            foreach (var f in System.Enum.GetValues<S3.QuestPinFlags>().Where(f => f != S3.QuestPinFlags.None))
            {
                var wire = System.Enum.Parse<ACE.Server.QuestTracker.QuestPinFlags>(f.ToString());
                Assert.AreEqual((byte)wire, (byte)f, "the wire flag " + f + " has the same bit as the portal graph's");
                Assert.AreEqual(wire, QuestPinMapper.FlagsToWire(f), "the mapper maps " + f + " to the wire flag of that name");
            }

            Assert.AreEqual(System.Enum.GetValues<S3.QuestPinMode>().Length, System.Enum.GetValues<ACE.Server.QuestTracker.QuestPinMode>().Length, "no member on one side only");
            Assert.AreEqual(System.Enum.GetValues<S3.QuestPinFlags>().Length - 1, System.Enum.GetValues<ACE.Server.QuestTracker.QuestPinFlags>().Length, "no flag on one side only (None is not on the wire)");
        }

        [TestMethod]
        public void Mapper_AValueTheWireDoesNotKnow_IsStillAValidPin()
        {
            // A future mode (7) and flag bits the wire has no name for (0x88): they must not reach the encoder as they are.
            var odd = new S3.QuestPinResult((S3.QuestPinMode)7, 0x01020304, 1, 2, 3, 0, "odd", (S3.QuestPinFlags)0x88 | S3.QuestPinFlags.Gated);
            var w = QuestPinMapper.ToWire(odd);

            Assert.AreEqual(ACE.Server.QuestTracker.QuestPinMode.Unreachable, w.Mode, "an unknown mode is the X");
            Assert.AreEqual(ACE.Server.QuestTracker.QuestPinFlags.Gated, w.Flags, "unknown bits are dropped, known ones kept");

            var view = new QuestTrackerView(QuestBlockFlags.HasQuest, QuestTier.A, 0, 0, "q", "t", "w", "", System.Array.Empty<QuestTrackerStepView>(), w);
            var body = QuestTrackerWire.EncodeTracker(1, view);
            Assert.IsTrue(body.Length > 0, "the wire encodes it without throwing");
        }

        [TestMethod]
        public void Mapper_PendingAndNull_MapToNoPinYet()
        {
            Assert.IsNull(QuestPinMapper.ToWire(null));

            var pending = new S3.QuestPinResult(S3.QuestPinMode.Unreachable, 1, 0, 0, 0, 0, "Working out the route", S3.QuestPinFlags.None, UnreachableReason.GraphPending);
            Assert.IsTrue(pending.IsPending);
            Assert.IsNull(QuestPinMapper.ToWire(pending), "pending is an absent pin block, never an X");
        }

        [TestMethod]
        public void Mapper_GraphFailed_IsTheNotReachableX_NotNull()
        {
            var failed = new S3.QuestPinResult(S3.QuestPinMode.Unreachable, 0x01000105, 1, 2, 3, 0, "Not reachable from here", S3.QuestPinFlags.None, UnreachableReason.GraphFailed);
            var w = QuestPinMapper.ToWire(failed);

            Assert.AreEqual(ACE.Server.QuestTracker.QuestPinMode.Unreachable, w.Mode);
            Assert.AreEqual("Not reachable from here", w.Label);
        }

        // ------------------------------------------------------------------ the five outcomes

        [TestMethod]
        public void GraphStillBuilding_IsNoLongerPending_ThePinIsOnTheTarget()
        {
            var plan = Plan(Planner(null), One(At(Fx.InCell(Fx.A), 4, 5, 6)), Fx.Pos(Fx.OutCell(Fx.Holtburg)));

            Assert.IsFalse(plan.Pending);
            Assert.AreEqual(ACE.Server.QuestTracker.QuestPinMode.IndoorMarker, plan.View.Mode);
            Assert.AreEqual(4f, plan.View.X);
        }

        [TestMethod]
        public void GraphFailed_IsNoLongerAnX_ThePinIsOnTheTarget()
        {
            var plan = Plan(Planner(null, failed: true), One(At(Fx.InCell(Fx.A), 4, 5, 6)), Fx.Pos(Fx.OutCell(Fx.Holtburg)));

            Assert.IsFalse(plan.Pending);
            Assert.AreEqual(ACE.Server.QuestTracker.QuestPinMode.IndoorMarker, plan.View.Mode);
            Assert.AreEqual(4f, plan.View.X);
            Assert.AreEqual(UnreachableReason.None, plan.Result.Reason);
        }

        [TestMethod]
        public void NoGraphCall_WhenThePinIsInAnotherSpace()
        {
            var resolver = new QuestPinResolver(() => throw new System.InvalidOperationException("graph asked"), new RouteCache(), () => throw new System.InvalidOperationException("failed asked"));
            var planner = new QuestPinPlanner(resolver, Fx.IsDungeon);
            var plan = Plan(planner, One(At(Fx.InCell(Fx.A), 4, 5, 6)), Fx.Pos(Fx.OutCell(Fx.Holtburg)));

            Assert.AreEqual(4f, plan.View.X);
        }

        [TestMethod]
        public void NoRoute_NoLongerMakesAnX_ThePinIsOnTheTarget()
        {
            var target = At(Fx.InCell(Fx.A), 50, 50);
            var none = Plan(Planner(Fx.Graph()), One(target), Fx.Pos(Fx.OutCell(Fx.Holtburg)));
            Assert.AreEqual(ACE.Server.QuestTracker.QuestPinMode.IndoorMarker, none.View.Mode);
            Assert.AreEqual(Fx.InCell(Fx.A), none.View.CellId);
            Assert.AreEqual(50f, none.View.X);

            var gem = Plan(Planner(Fx.GraphWithUnplaced(new PortalEdge[0], new UnplacedPortal(7777, "Gem", Fx.A))), One(target), Fx.Pos(Fx.OutCell(Fx.Holtburg)));
            Assert.AreEqual(ACE.Server.QuestTracker.QuestPinMode.IndoorMarker, gem.View.Mode);
            Assert.AreEqual("Academy Greeter", gem.View.Label, "the giver label, not 'Use a portal gem or recall'");
        }

        [TestMethod]
        public void ADungeonTarget_FromOutdoors_PinsTheTargetNotTheEntrancePortal()
        {
            var portal = Fx.Edge(Fx.Holtburg, Fx.A, "Mine Entrance", x: 100f, y: 110f, z: 12f);
            var g = One(At(Fx.InCell(Fx.A), 50, 50));
            var plan = Plan(Planner(Fx.Graph(portal)), g, Fx.Pos(Fx.OutCell(Fx.Holtburg), 5f, 5f));

            Assert.AreEqual(ACE.Server.QuestTracker.QuestPinMode.IndoorMarker, plan.View.Mode, "the target's space, not the player's");
            Assert.AreEqual((ACE.Server.QuestTracker.QuestPinFlags)0, plan.View.Flags);
            Assert.AreEqual(Fx.InCell(Fx.A), plan.View.CellId);
            Assert.AreEqual(50f, plan.View.X);
            Assert.AreEqual("Academy Greeter", plan.View.Label);
            Assert.IsNull(plan.Waypoint);
        }

        [TestMethod]
        public void TheSameSpace_IsADirectPin_LabelledWithTheGiversNameForTheGiversStep()
        {
            var plan = Plan(Planner(Fx.Graph()), One(At(Fx.OutCell(Fx.Shoushi), 7, 8)), Fx.Pos(Fx.OutCell(Fx.Holtburg)));

            Assert.AreEqual(ACE.Server.QuestTracker.QuestPinMode.Beam, plan.View.Mode);
            Assert.AreEqual((ACE.Server.QuestTracker.QuestPinFlags)0, plan.View.Flags);
            Assert.AreEqual("Academy Greeter", plan.View.Label);
            Assert.AreEqual(7f, plan.View.X);
        }

        [TestMethod]
        public void ANonGiverStep_IsLabelledWithTheStepText()
        {
            var g = Guide("G", new[] { Step("s", Manual(), npc: 111, pin: At(Fx.OutCell(Fx.Shoushi))) }, giver: new QuestGuideGiver(30991, "Academy Greeter"));
            var plan = Plan(Planner(Fx.Graph()), g, Fx.Pos(Fx.OutCell(Fx.Holtburg)));

            Assert.AreEqual("Step s", plan.View.Label);
        }

        [TestMethod]
        public void AStepWithNoPin_HasNoPlan()
        {
            var g = Guide("G", new[] { Step("s", Manual()) });
            var plan = Plan(Planner(Fx.Graph()), g, Fx.Pos(Fx.OutCell(Fx.Holtburg)));

            Assert.IsNull(plan.View);
            Assert.IsFalse(plan.Pending);
        }

        // ------------------------------------------------------------------ relative pins (the Academy copies)

        [TestMethod]
        public void PickSetLandblock_ThePlayersOwnCopy_ElseTheNearest_TiesInFileOrder()
        {
            var set = new ushort[] { 0x7202, 0x7203, 0x7204, 0x7302 };

            Assert.AreEqual((ushort)0x7203, QuestPinPlanner.PickSetLandblock(set, 0x7203));
            Assert.AreEqual((ushort)0x7204, QuestPinPlanner.PickSetLandblock(set, 0x7305 - 0x0100 + 0x0100), "0x7305 is one east and one north of 0x7204: nearest");
            Assert.AreEqual((ushort)0x7302, QuestPinPlanner.PickSetLandblock(set, 0x7400), "far to the east: the 0x73 copy");
            Assert.AreEqual((ushort)0x7202, QuestPinPlanner.PickSetLandblock(new ushort[] { 0x7202, 0x7204 }, 0x7203), "equidistant: the first in file order");
            Assert.IsNull(QuestPinPlanner.PickSetLandblock(new ushort[0], 0x7203));
            Assert.IsNull(QuestPinPlanner.PickSetLandblock(null, 0x7203));
        }

        [TestMethod]
        public void ARelativePin_InADungeonCopy_IsThePlayersCopy()
        {
            // Every landblock of the academy set is a dungeon in this world, as the real Academy interiors are.
            var academy = new HashSet<ushort> { 0x7202, 0x7203, 0x7204, 0x7302 };
            var p = Planner(Fx.Graph(), dungeon: lb => academy.Contains(lb) || Fx.IsDungeon(lb));
            var g = One(new RelativeLocation("academy", 0x01AD, 9.84, -31.73, 0));

            foreach (var lb in academy)
            {
                var plan = Plan(p, g, Fx.Pos(((uint)lb << 16) | 0x0105, 1, 1));

                Assert.AreEqual(ACE.Server.QuestTracker.QuestPinMode.IndoorMarker, plan.View.Mode, lb.ToString("X4"));
                Assert.AreEqual(((uint)lb << 16) | 0x01AD, plan.View.CellId, "the pin is in the copy the player stands in");
                Assert.AreEqual(9.84f, plan.View.X, 0.001f);
            }
        }

        [TestMethod]
        public void ARelativePin_ForAPlayerOutsideEveryCopy_PinsTheNearestCopy()
        {
            var academy = new HashSet<ushort> { 0x7202, 0x7203, 0x7204, 0x7302 };
            var p = Planner(Fx.Graph(), dungeon: lb => academy.Contains(lb) || Fx.IsDungeon(lb));
            var g = One(new RelativeLocation("academy", 0x01AD, 1, 2, 3));

            // Standing in 0x7305 (outdoors): the nearest copy is 0x7204 (one east, one north of it). The pin sits in that copy itself,
            // with no portal and no graph, so the cell proves which copy was chosen.
            var plan = Plan(p, g, Fx.Pos(((uint)0x7305 << 16) | 0x0021));

            Assert.AreEqual(ACE.Server.QuestTracker.QuestPinMode.IndoorMarker, plan.View.Mode);
            Assert.AreEqual((ACE.Server.QuestTracker.QuestPinFlags)0, plan.View.Flags);
            Assert.AreEqual(((uint)0x7204 << 16) | 0x01AD, plan.View.CellId);
            Assert.AreEqual(1f, plan.View.X);
        }

        [TestMethod]
        public void ARelativePin_TakesThePlayersRealm_AnAbsoluteOneNamesItsOwn()
        {
            var inRealm1 = Fx.Pos(Fx.OutCell(Fx.Holtburg), realm: 1);
            var rel = Plan(Planner(Fx.Graph()), One(new RelativeLocation("academy", 0x0021, 1, 2, 3)), inRealm1);
            Assert.AreEqual((ushort)1, rel.View.RealmId, "no realm named: the player's own");
            Assert.AreEqual(ACE.Server.QuestTracker.QuestPinMode.Beam, rel.View.Mode);

            var other = Plan(Planner(Fx.Graph()), One(At(Fx.OutCell(Fx.Shoushi), realm: 2)), inRealm1);
            Assert.AreEqual(ACE.Server.QuestTracker.QuestPinMode.Unreachable, other.View.Mode);
            Assert.AreEqual(ACE.Server.QuestTracker.QuestPinFlags.OtherRealm, other.View.Flags, "an explicit realm the player is not in");
        }

        // ------------------------------------------------------------------ via

        [TestMethod]
        public void Via_PinsTheWaypointInThePlayersSpace_ThenTheTargetOnceThere()
        {
            // The hive step: the pin is in dungeon C, the author's via is the portal in the courtyard (dungeon B).
            var g = One(At(Fx.InCell(Fx.C), 7, 7), At(Fx.InCell(Fx.B), 90, 60, 11.94));
            var p = Planner(Fx.Graph());

            var inCourtyard = Plan(p, g, Fx.Pos(Fx.InCell(Fx.B), 1, 1));
            Assert.AreEqual(ACE.Server.QuestTracker.QuestPinMode.IndoorMarker, inCourtyard.View.Mode);
            Assert.AreEqual(Fx.InCell(Fx.B), inCourtyard.View.CellId);
            Assert.AreEqual(90f, inCourtyard.View.X, "the via portal, not the hive");

            var inHive = Plan(p, g, Fx.Pos(Fx.InCell(Fx.C), 1, 1));
            Assert.AreEqual(Fx.InCell(Fx.C), inHive.View.CellId);
            Assert.AreEqual(7f, inHive.View.X, "now the target itself");
        }

        [TestMethod]
        public void Via_WhenThePlayerIsInNoChainSpace_PinsTheRealTargetNotTheFirstWaypoint()
        {
            var entrance = Fx.Edge(Fx.Holtburg, Fx.B, "Courtyard Door", x: 33f, y: 44f);
            var g = One(At(Fx.InCell(Fx.C), 7, 7), At(Fx.InCell(Fx.B), 90, 60));
            var plan = Plan(Planner(Fx.Graph(entrance)), g, Fx.Pos(Fx.OutCell(Fx.Holtburg)));

            Assert.AreEqual((ACE.Server.QuestTracker.QuestPinFlags)0, plan.View.Flags);
            Assert.AreEqual(ACE.Server.QuestTracker.QuestPinMode.IndoorMarker, plan.View.Mode);
            Assert.AreEqual(Fx.InCell(Fx.C), plan.View.CellId, "the final target, whatever the graph says about the courtyard");
            Assert.AreEqual(7f, plan.View.X);
        }

        [TestMethod]
        public void Via_WithNoRouteAnywhere_StillPinsTheRealTarget()
        {
            var g = One(At(Fx.InCell(Fx.C), 7, 7), At(Fx.InCell(Fx.B), 90, 60));
            var plan = Plan(Planner(Fx.Graph()), g, Fx.Pos(Fx.OutCell(Fx.Holtburg)));

            Assert.AreEqual(ACE.Server.QuestTracker.QuestPinMode.IndoorMarker, plan.View.Mode);
            Assert.AreEqual(Fx.InCell(Fx.C), plan.View.CellId);
            Assert.AreEqual(7f, plan.View.X);
        }

        // ------------------------------------------------------------------ by wcid

        [TestMethod]
        public void ByWcid_WhileThePlacementsLoad_IsPending()
        {
            var placements = new FakePlacements();
            placements.Loading.Add(555);
            var plan = Plan(Planner(Fx.Graph(), placements: placements), One(new ByWcidLocation(555)), Fx.Pos(Fx.OutCell(Fx.Holtburg)));

            Assert.IsTrue(plan.Pending);
        }

        [TestMethod]
        public void ByWcid_PicksThePlacementInThePlayersLandblock_ElseHerSpace_ElseTheFirst()
        {
            var placements = new FakePlacements();
            placements.Map[555] = new List<WcidPlacement>
            {
                new(Fx.InCell(Fx.A), 1, 1, 1),
                new(Fx.OutCell(Fx.Shoushi), 2, 2, 2),
                new(Fx.OutCell(Fx.Holtburg), 3, 3, 3),
            };
            var p = Planner(Fx.Graph(), placements: placements);
            var g = One(new ByWcidLocation(555));

            Assert.AreEqual(3f, Plan(p, g, Fx.Pos(Fx.OutCell(Fx.Holtburg))).View.X, "the player's landblock");
            Assert.AreEqual(2f, Plan(p, g, Fx.Pos(Fx.OutCell(0x1234))).View.X, "no copy in her landblock: the first one in her space (outdoors)");
            Assert.AreEqual(1f, Plan(p, g, Fx.Pos(Fx.InCell(Fx.A))).View.X, "inside A: the one in A");

            var elsewhere = Plan(p, g, Fx.Pos(Fx.InCell(Fx.D), 0, 0)).View;
            Assert.AreEqual(ACE.Server.QuestTracker.QuestPinMode.IndoorMarker, elsewhere.Mode, "no copy in her space: the pin goes on the first placement, in its own space");
            Assert.AreEqual(1f, elsewhere.X, "on the first placement");
        }

        [TestMethod]
        public void ByWcid_AGeneratorSpawnedCopyInThePlayersLandblock_IsPinned_NotTheOwnRowFarAway()
        {
            // The wcid's own placed row is elsewhere; the copy a generator creates is in the player's landblock (Via = the generator's wcid).
            var placements = new FakePlacements();
            placements.Map[555] = new List<WcidPlacement>
            {
                new(Fx.OutCell(Fx.Shoushi), 2, 2, 2),
                new(Fx.OutCell(Fx.Holtburg), 3, 3, 3, null, 1471),
            };

            Assert.AreEqual(3f, Plan(Planner(Fx.Graph(), placements: placements), One(new ByWcidLocation(555)), Fx.Pos(Fx.OutCell(Fx.Holtburg))).View.X);
        }

        [TestMethod]
        public void ByWcid_WithNoCopyInHerLandblock_TheWcidsOwnRowOutranksAGeneratorCopy_SoExistingPinsHoldStill()
        {
            // The generator copy has the smaller cell, so a pure cell order would put it first; the wcid's own row stays the fallback.
            var placements = new FakePlacements();
            placements.Map[555] = new List<WcidPlacement>
            {
                new(Fx.OutCell(Fx.Shoushi), 3, 3, 3, null, 1471),
                new(Fx.OutCell(Fx.Holtburg), 2, 2, 2),
            };

            Assert.AreEqual(2f, Plan(Planner(Fx.Graph(), placements: placements), One(new ByWcidLocation(555)), Fx.Pos(Fx.OutCell(0x1234))).View.X);
        }

        [TestMethod]
        public void ByWcid_PlacedNowhere_HasNoPin()
        {
            var plan = Plan(Planner(Fx.Graph(), placements: new FakePlacements()), One(new ByWcidLocation(555)), Fx.Pos(Fx.OutCell(Fx.Holtburg)));

            Assert.IsNull(plan.View);
            Assert.IsFalse(plan.Pending);
        }

        [TestMethod]
        public void WorldWcidPlacements_AnswersLoading_ThenTheResult()
        {
            var gate = new System.Threading.ManualResetEventSlim(false);
            var placements = new WorldWcidPlacements(w =>
            {
                gate.Wait(System.TimeSpan.FromSeconds(30));
                return new List<WcidPlacement> { new(0x01020304, 1, 2, 3) };
            });

            Assert.IsFalse(placements.TryGet(5, out var none), "first ask: loading");
            Assert.IsNull(none);
            Assert.IsFalse(placements.TryGet(5, out _));

            gate.Set();
            Assert.IsTrue(SpinWait(() => placements.TryGet(5, out _)));
            placements.TryGet(5, out var got);
            Assert.AreEqual(1, got.Count);

            placements.Clear();
            Assert.AreEqual(0, placements.CachedCount, "Clear forgets everything");
        }

        [TestMethod]
        public void WorldWcidPlacements_AFailedQuery_IsLogged_ReadsAsLoading_AndIsAskedAgainAfterTheRetryWindow()
        {
            long now = 5_000;
            var calls = 0;
            var fail = true;

            // The second query is held on a gate: a query that finishes before the very next ask would already be answered, and the
            // "the next ask is still loading" assertion would then fail one run in ~70 (measured: 301 of 20000 first asks come back
            // answered when the loader returns at once).
            var secondQuery = new System.Threading.ManualResetEventSlim(false);
            var placements = new WorldWcidPlacements(w =>
            {
                System.Threading.Interlocked.Increment(ref calls);

                if (fail)
                    throw new System.InvalidOperationException("db down");

                secondQuery.Wait(System.TimeSpan.FromSeconds(30));
                return new List<WcidPlacement> { new(0x01020304, 1, 2, 3) };
            }, () => System.Threading.Interlocked.Read(ref now));

            using (var capture = new MarketLogCapture())
            {
                Assert.IsTrue(SpinWait(() => { placements.TryGet(9, out _); return placements.FailuresObserved == 1; }), "the failure is seen");

                var warnings = capture.Events.Where(e => e.RenderedMessage.Contains("placement query for wcid 9 failed")).ToList();
                Assert.AreEqual(1, warnings.Count, "logged once, with the wcid");
                Assert.IsNotNull(warnings[0].ExceptionObject, "and with the exception");

                for (var i = 0; i < 5; i++)
                    placements.TryGet(9, out _);

                Assert.AreEqual(1, capture.Events.Count(e => e.RenderedMessage.Contains("placement query for wcid 9 failed")), "not logged again on every ask");
            }

            Assert.IsFalse(placements.TryGet(9, out var during), "a failure is not an answer of 'placed nowhere'");
            Assert.IsNull(during);

            System.Threading.Interlocked.Add(ref now, (long)WorldWcidPlacements.FailureRetry.TotalMilliseconds - 1);
            placements.TryGet(9, out _);
            Assert.AreEqual(1, calls, "inside the window it is not asked again");

            fail = false;
            System.Threading.Interlocked.Add(ref now, 1);
            Assert.IsFalse(placements.TryGet(9, out _), "the window passed: the entry is dropped");
            Assert.IsFalse(placements.TryGet(9, out _), "and the next ask queries again, which is still loading");
            Assert.IsTrue(SpinWait(() => System.Threading.Volatile.Read(ref calls) == 2), "the second query started");
            Assert.IsFalse(placements.TryGet(9, out _), "held on the gate: still loading");

            secondQuery.Set();
            Assert.IsTrue(SpinWait(() => placements.TryGet(9, out _)), "the second query succeeds");
            Assert.AreEqual(2, calls);
            placements.TryGet(9, out var got);
            Assert.AreEqual(1, got.Count);
        }

        [TestMethod]
        public void WorldWcidPlacements_TwoAsksForOneWcid_RunOneQuery()
        {
            var calls = 0;
            var gate = new System.Threading.ManualResetEventSlim(false);
            var placements = new WorldWcidPlacements(w =>
            {
                System.Threading.Interlocked.Increment(ref calls);
                gate.Wait(System.TimeSpan.FromSeconds(30));
                return new List<WcidPlacement>();
            });

            System.Threading.Tasks.Parallel.For(0, 16, i => placements.TryGet(3, out var ignored));
            gate.Set();

            Assert.IsTrue(SpinWait(() => placements.TryGet(3, out _)));
            Assert.AreEqual(1, calls);
        }

        // ------------------------------------------------------------------ ephemeral instances (design 4.4)

        private static Position Ephemeral(uint cell) => Fx.Pos(cell, instanceOverride: Position.InstanceIDFromVars(0, 5, true));

        [TestMethod]
        public void AnEphemeralInstance_ATargetOutsideIt_IsTheX_NotAPinOnTheTarget()
        {
            var graph = Fx.Graph(Fx.Edge(Fx.A, Fx.Holtburg, "Exit"));

            var normal = Plan(Planner(graph), One(At(Fx.OutCell(Fx.Holtburg))), Fx.Pos(Fx.InCell(Fx.A)));
            Assert.AreEqual(ACE.Server.QuestTracker.QuestPinMode.Beam, normal.View.Mode, "control: from the persistent copy the pin goes on the outdoor target (a Beam, the target's space)");
            Assert.AreEqual(0, (int)(normal.View.Flags & ACE.Server.QuestTracker.QuestPinFlags.RouteWaypoint));

            var ephemeral = Plan(Planner(graph), One(At(Fx.OutCell(Fx.Holtburg))), Ephemeral(Fx.InCell(Fx.A)));
            Assert.AreEqual(ACE.Server.QuestTracker.QuestPinMode.Unreachable, ephemeral.View.Mode, "from an ephemeral instance the same target is the X");
            Assert.AreEqual(QuestPinResolver.NotReachableLabel, ephemeral.View.Label);
            Assert.AreEqual(UnreachableReason.NoRoute, ephemeral.Result.Reason);
        }

        [TestMethod]
        public void AnEphemeralInstance_ATargetInsideIt_IsStillADirectPin_AndAnAbsoluteRealmIsAnsweredAsBefore()
        {
            var graph = Fx.Graph(Fx.Edge(Fx.A, Fx.Holtburg, "Exit"));

            var inside = Plan(Planner(graph), One(At(Fx.InCell(Fx.A), 7, 8)), Ephemeral(Fx.InCell(Fx.A)));
            Assert.AreEqual(ACE.Server.QuestTracker.QuestPinMode.IndoorMarker, inside.View.Mode);
            Assert.AreEqual(0, (int)(inside.View.Flags & ACE.Server.QuestTracker.QuestPinFlags.RouteWaypoint), "the target itself");
            Assert.AreEqual(7f, inside.View.X);

            var otherRealm = Plan(Planner(graph), One(At(Fx.OutCell(Fx.Holtburg), realm: 2)), Ephemeral(Fx.InCell(Fx.A)));
            Assert.AreEqual(ACE.Server.QuestTracker.QuestPinMode.Unreachable, otherRealm.View.Mode);
            Assert.AreEqual(UnreachableReason.OtherRealm, otherRealm.Result.Reason, "a location that names its own realm keeps the resolver's own answer");
        }

        [TestMethod]
        public void DependsOnPlayerLandblock_IsTrueOnlyForRelativeAndByWcidPins()
        {
            Assert.IsFalse(QuestPinPlanner.DependsOnPlayerLandblock(null));
            Assert.IsFalse(QuestPinPlanner.DependsOnPlayerLandblock(Step("a", Manual())));
            Assert.IsFalse(QuestPinPlanner.DependsOnPlayerLandblock(Step("a", Manual(), pin: At(Fx.InCell(Fx.A)))));
            Assert.IsTrue(QuestPinPlanner.DependsOnPlayerLandblock(Step("a", Manual(), pin: new RelativeLocation("academy", 0x01AD, 1, 2, 3))));
            Assert.IsTrue(QuestPinPlanner.DependsOnPlayerLandblock(Step("a", Manual(), pin: new ByWcidLocation(5))));
            Assert.IsTrue(QuestPinPlanner.DependsOnPlayerLandblock(Step("a", Manual(), pin: At(Fx.InCell(Fx.A)), via: new QuestLocation[] { new ByWcidLocation(5) })));
        }

        // ------------------------------------------------------------------ npc fallback

        private static QuestGuide NpcStep(QuestLocation pin, int? npc)
            => Guide("G", new[] { Step("s", Manual(), npc: npc, pin: pin) }, giver: new QuestGuideGiver(30991, "Academy Greeter"));

        [TestMethod]
        public void ANpcOnlyStep_PinsTheNpcPlacement()
        {
            var placements = new FakePlacements();
            placements.Map[555] = new List<WcidPlacement> { new(Fx.OutCell(Fx.Holtburg), 3, 3, 3) };

            var plan = Plan(Planner(Fx.Graph(), placements: placements), NpcStep(null, 555), Fx.Pos(Fx.OutCell(Fx.Holtburg)));

            Assert.IsNotNull(plan.View);
            Assert.AreEqual(ACE.Server.QuestTracker.QuestPinMode.Beam, plan.View.Mode);
            Assert.AreEqual(3f, plan.View.X);
        }

        [TestMethod]
        public void ANpcOnlyStep_KeepsTheMultiPlacementRule()
        {
            var placements = new FakePlacements();
            placements.Map[555] = new List<WcidPlacement>
            {
                new(Fx.InCell(Fx.A), 1, 1, 1),
                new(Fx.OutCell(Fx.Shoushi), 2, 2, 2),
                new(Fx.OutCell(Fx.Holtburg), 3, 3, 3),
            };
            var p = Planner(Fx.Graph(), placements: placements);
            var g = NpcStep(null, 555);

            Assert.AreEqual(3f, Plan(p, g, Fx.Pos(Fx.OutCell(Fx.Holtburg))).View.X, "the player's landblock");
            Assert.AreEqual(2f, Plan(p, g, Fx.Pos(Fx.OutCell(0x1234))).View.X, "else the first in her space");
        }

        [TestMethod]
        public void ANpcPlacementPick_IsStableWhateverOrderTheDatabaseReturns()
        {
            var a = new WcidPlacement(Fx.OutCell(Fx.Shoushi), 2, 2, 2);
            var b = new WcidPlacement(Fx.OutCell(Fx.Holtburg), 3, 3, 3);
            var c = new WcidPlacement(Fx.OutCell(0x1234), 4, 4, 4);
            var player = Fx.Pos(Fx.OutCell(0x4321)); // no copy in her landblock: the first in her space

            var xs = new List<float>();

            foreach (var order in new[] { new[] { a, b, c }, new[] { c, b, a }, new[] { b, c, a }, new[] { a, c, b } })
            {
                var placements = new FakePlacements();
                placements.Map[555] = new List<WcidPlacement>(order);
                xs.Add(Plan(Planner(Fx.Graph(), placements: placements), NpcStep(null, 555), player).View.X);
            }

            Assert.AreEqual(1, xs.Distinct().Count(), "one answer for every input order: " + string.Join(",", xs));
        }

        [TestMethod]
        public void AnAuthoredPin_WinsOverTheNpc()
        {
            var placements = new FakePlacements();
            placements.Map[555] = new List<WcidPlacement> { new(Fx.OutCell(Fx.Holtburg), 3, 3, 3) };

            var plan = Plan(Planner(Fx.Graph(), placements: placements), NpcStep(At(Fx.OutCell(Fx.Shoushi), 7, 8), 555), Fx.Pos(Fx.OutCell(Fx.Holtburg)));

            Assert.AreEqual(7f, plan.View.X, "the authored pin, not the npc placement");
        }

        [TestMethod]
        public void ANpcWithNoPlacement_HasNoPin()
        {
            var plan = Plan(Planner(Fx.Graph(), placements: new FakePlacements()), NpcStep(null, 555), Fx.Pos(Fx.OutCell(Fx.Holtburg)));

            Assert.IsNull(plan.View);
            Assert.IsFalse(plan.Pending);
        }

        [TestMethod]
        public void AStepWithNeitherPinNorNpc_HasNoPin()
        {
            var plan = Plan(Planner(Fx.Graph(), placements: new FakePlacements()), NpcStep(null, null), Fx.Pos(Fx.OutCell(Fx.Holtburg)));

            Assert.IsNull(plan.View);
            Assert.IsFalse(plan.Pending);
        }

        [TestMethod]
        public void ANpcOnlyStep_WhileThePlacementsLoad_IsPending()
        {
            var placements = new FakePlacements();
            placements.Loading.Add(555);

            Assert.IsTrue(Plan(Planner(Fx.Graph(), placements: placements), NpcStep(null, 555), Fx.Pos(Fx.OutCell(Fx.Holtburg))).Pending);
        }

        // ------------------------------------------------------------------ npcs placed in a realm (landblock_instance_realm)

        private static QuestGuide RealmNpcStep(int guideRealm = 0)
            => Guide("G", new[] { Step("s", Manual(), npc: 555) }, giver: new QuestGuideGiver(30991, "Academy Greeter"), realm: guideRealm);

        private static FakePlacements Placed(params WcidPlacement[] rows)
        {
            var placements = new FakePlacements();
            placements.Map[555] = new List<WcidPlacement>(rows);
            return placements;
        }

        [TestMethod]
        public void ARealmOnlyNpc_ForAPlayerInThatRealmElsewhere_IsPinnedInThatRealm()
        {
            var placements = Placed(new WcidPlacement(Fx.OutCell(Fx.Shoushi), 7, 8, 9, 1));

            var plan = Plan(Planner(Fx.Graph(), placements: placements), RealmNpcStep(), Fx.Pos(Fx.OutCell(Fx.Holtburg), realm: 1));

            Assert.IsNotNull(plan.View, "a realm-only npc is no longer \"No marker for this step\"");
            Assert.AreEqual(ACE.Server.QuestTracker.QuestPinMode.Beam, plan.View.Mode);
            Assert.AreEqual((ushort)1, plan.View.RealmId);
            Assert.AreEqual(Fx.Shoushi, (ushort)(plan.View.CellId >> 16), "the npc's landblock");
            Assert.AreEqual(7f, plan.View.X);
            Assert.AreEqual((ACE.Server.QuestTracker.QuestPinFlags)0, plan.View.Flags);
        }

        [TestMethod]
        public void ARealmOnlyNpc_ForAPlayerInRealmZero_IsTheOtherRealmX_OnThatRealm()
        {
            var placements = Placed(new WcidPlacement(Fx.OutCell(Fx.Shoushi), 7, 8, 9, 1));

            var plan = Plan(Planner(Fx.Graph(), placements: placements), RealmNpcStep(), Fx.Pos(Fx.OutCell(Fx.Holtburg)));

            Assert.IsNotNull(plan.View);
            Assert.AreEqual(ACE.Server.QuestTracker.QuestPinMode.Unreachable, plan.View.Mode);
            Assert.AreEqual(ACE.Server.QuestTracker.QuestPinFlags.OtherRealm, plan.View.Flags);
            Assert.AreEqual((ushort)1, plan.View.RealmId, "the pin is on the npc's realm, not the player's");
            Assert.AreEqual(UnreachableReason.OtherRealm, plan.Result.Reason);
        }

        [TestMethod]
        public void ARealmOnlyNpc_ForAPlayerInAnotherRealm_IsTheOtherRealmX()
        {
            var placements = Placed(new WcidPlacement(Fx.OutCell(Fx.Shoushi), 7, 8, 9, 1));

            var plan = Plan(Planner(Fx.Graph(), placements: placements), RealmNpcStep(), Fx.Pos(Fx.OutCell(Fx.Holtburg), realm: 2));

            Assert.AreEqual((ushort)1, plan.View.RealmId);
            Assert.AreEqual(ACE.Server.QuestTracker.QuestPinFlags.OtherRealm, plan.View.Flags);
        }

        [TestMethod]
        public void ARealmOnlyNpc_ForAPlayerInAnEphemeralInstanceOfThatRealm_IsAnXNotAPinInsideTheInstance()
        {
            var placements = Placed(new WcidPlacement(Fx.OutCell(Fx.Shoushi), 7, 8, 9, 1));
            var player = Fx.Pos(Fx.OutCell(Fx.Holtburg), instanceOverride: Position.InstanceIDFromVars(1, 5, true));

            var plan = Plan(Planner(Fx.Graph(), placements: placements), RealmNpcStep(), player);

            Assert.IsNotNull(plan.View);
            Assert.AreEqual(ACE.Server.QuestTracker.QuestPinMode.Unreachable, plan.View.Mode, "a target outside the ephemeral instance is the X");
            Assert.AreEqual((ushort)1, plan.View.RealmId);
        }

        [TestMethod]
        public void ABaseAndARealmRow_ThePlayerInTheRealmPicksTheRealmRow_RealmZeroPicksTheBaseRow()
        {
            var baseRow = new WcidPlacement(Fx.OutCell(Fx.Holtburg), 3, 3, 3);
            var realmRow = new WcidPlacement(Fx.OutCell(Fx.Holtburg), 4, 4, 4, 1);

            foreach (var order in new[] { new[] { baseRow, realmRow }, new[] { realmRow, baseRow } })
            {
                var p = Planner(Fx.Graph(), placements: Placed(order));

                Assert.AreEqual(4f, Plan(p, RealmNpcStep(), Fx.Pos(Fx.OutCell(Fx.Holtburg), realm: 1)).View.X, "realm 1: the realm row");
                Assert.AreEqual(3f, Plan(p, RealmNpcStep(), Fx.Pos(Fx.OutCell(Fx.Holtburg))).View.X, "realm 0: the base row");
            }
        }

        [TestMethod]
        public void ABaseAndARealmRow_InOtherSpaces_StillPickTheRowOfThePlayersRealm()
        {
            var baseRow = new WcidPlacement(Fx.InCell(Fx.A), 3, 3, 3);
            var realmRow = new WcidPlacement(Fx.InCell(Fx.B), 4, 4, 4, 1);
            var p = Planner(Fx.Graph(), placements: Placed(baseRow, realmRow));

            Assert.AreEqual(4f, Plan(p, RealmNpcStep(), Fx.Pos(Fx.OutCell(Fx.Holtburg), realm: 1)).View.X, "realm 1: tier (c), her realm's row");
            Assert.AreEqual(3f, Plan(p, RealmNpcStep(), Fx.Pos(Fx.OutCell(Fx.Holtburg))).View.X, "realm 0: tier (c), the base row");
        }

        [TestMethod]
        public void RealmRows_OfTwoRealms_ThePlayerInNeither_TakesTheGuidesRealm_ElseTheLowestRealm()
        {
            var one = new WcidPlacement(Fx.OutCell(Fx.Shoushi), 1, 1, 1, 1);
            var two = new WcidPlacement(Fx.OutCell(Fx.Shoushi), 2, 2, 2, 2);
            var player = Fx.Pos(Fx.OutCell(Fx.Holtburg), realm: 3);

            foreach (var order in new[] { new[] { one, two }, new[] { two, one } })
            {
                var p = Planner(Fx.Graph(), placements: Placed(order));

                Assert.AreEqual((ushort)2, Plan(p, RealmNpcStep(guideRealm: 2), player).View.RealmId, "the guide's realm 2");
                Assert.AreEqual((ushort)1, Plan(p, RealmNpcStep(guideRealm: 1), player).View.RealmId, "the guide's realm 1");
                Assert.AreEqual((ushort)1, Plan(p, RealmNpcStep(guideRealm: 0), player).View.RealmId, "no guide realm: first in stable order");
                Assert.AreEqual((ushort)1, Plan(p, RealmNpcStep(guideRealm: 9), player).View.RealmId, "a guide realm with no row: first in stable order");
            }
        }

        [TestMethod]
        public void LocateTarget_ForARealmOnlyNpc_ReturnsThePositionInThatRealmsInstance()
        {
            var placements = Placed(new WcidPlacement(Fx.OutCell(Fx.Shoushi), 7, 8, 9, 1));
            var g = RealmNpcStep();

            var at = Planner(Fx.Graph(), placements: placements).LocateTarget(g, g.Steps[0], Fx.Pos(Fx.OutCell(Fx.Holtburg)), out var pending);

            Assert.IsFalse(pending);
            Assert.IsNotNull(at);
            Assert.AreEqual(Position.InstanceIDFromVars(1, 0, false), at.Instance);
            Assert.AreEqual((ushort)1, at.RealmID);
            Assert.AreEqual(7f, at.PositionX);
        }

        [TestMethod]
        public void LocateTarget_ForABaseRow_StillTakesThePlayersOwnInstance()
        {
            var placements = Placed(new WcidPlacement(Fx.OutCell(Fx.Shoushi), 7, 8, 9));
            var g = RealmNpcStep();
            var player = Fx.Pos(Fx.OutCell(Fx.Holtburg), realm: 2);

            var at = Planner(Fx.Graph(), placements: placements).LocateTarget(g, g.Steps[0], player, out _);

            Assert.AreEqual(player.Instance, at.Instance);
        }

        [TestMethod]
        public void TheLoaderMerge_KeepsBaseRowsAsRealmNull_AndRealmRowsWithTheirRealm()
        {
            var baseRows = new[] { new ACE.Database.Models.World.LandblockInstance { ObjCellId = 0x21B70027, OriginX = 1, OriginY = 2, OriginZ = 3 } };
            var realmRows = new[]
            {
                new ACE.Database.Models.World.LandblockInstanceRealm { RealmId = 1, ObjCellId = 0x21B70028, OriginX = 4, OriginY = 5, OriginZ = 6 },
                new ACE.Database.Models.World.LandblockInstanceRealm { RealmId = 2, ObjCellId = 0x21B70029, OriginX = 7, OriginY = 8, OriginZ = 9 },
            };

            var merged = WorldWcidPlacements.Merge(baseRows, realmRows);

            CollectionAssert.AreEqual(new[]
            {
                new WcidPlacement(0x21B70027, 1, 2, 3, null),
                new WcidPlacement(0x21B70028, 4, 5, 6, (ushort)1),
                new WcidPlacement(0x21B70029, 7, 8, 9, (ushort)2),
            }, merged.ToList());

            Assert.AreEqual(0, WorldWcidPlacements.Merge(null, null).Count, "no rows at all");
            Assert.AreEqual(1, WorldWcidPlacements.Merge(null, realmRows.Take(1)).Count, "a realm-only weenie is not dropped");
        }

        [TestMethod]
        public void ARealmOnlyNpc_ThroughTheProductionSourceAndMerge_HasAPin()
        {
            // The load func is what production runs minus the two database reads: a wcid with NO base row and one realm row.
            var source = new WorldWcidPlacements(w => WorldWcidPlacements.Merge(
                System.Array.Empty<ACE.Database.Models.World.LandblockInstance>(),
                new[] { new ACE.Database.Models.World.LandblockInstanceRealm { RealmId = 1, WeenieClassId = w, ObjCellId = Fx.OutCell(Fx.Shoushi), OriginX = 7, OriginY = 8, OriginZ = 9 } }));
            var p = Planner(Fx.Graph(), placements: source);
            var player = Fx.Pos(Fx.OutCell(Fx.Holtburg), realm: 1);

            Assert.IsTrue(SpinWait(() => !Plan(p, RealmNpcStep(), player).Pending), "the placement load finishes");

            var plan = Plan(p, RealmNpcStep(), player);

            Assert.IsNotNull(plan.View, "a realm-only npc has a pin (the realm rows were never read before)");
            Assert.AreEqual((ushort)1, plan.View.RealmId);
        }

        private static QuestPinPlanner PlannerKeeping(IWcidPlacements placements, System.Func<ushort, ushort, bool> keepsBase)
            => new(new QuestPinResolver(() => Fx.Graph(), new RouteCache(), () => false), Fx.IsDungeon, placements, null, keepsBase);

        [TestMethod]
        public void TheLoaderMerge_DropsARealmRowWhoseRealmIdCannotNameAnInstance()
        {
            var rows = new[]
            {
                new ACE.Database.Models.World.LandblockInstanceRealm { RealmId = 0x7FFF, ObjCellId = 0x21B70027 },
                new ACE.Database.Models.World.LandblockInstanceRealm { RealmId = 0x8000, ObjCellId = 0x21B70028 },
                new ACE.Database.Models.World.LandblockInstanceRealm { RealmId = 0xFFFF, ObjCellId = 0x21B70029 },
            };

            var merged = WorldWcidPlacements.Merge(null, rows);

            Assert.AreEqual(1, merged.Count, "only the in-range realm survives");
            Assert.AreEqual((ushort?)0x7FFF, merged[0].Realm);

            // And what survives can be turned into a position without throwing.
            var placements = Placed(merged.ToArray());
            Assert.IsNotNull(Plan(Planner(Fx.Graph(), placements: placements), RealmNpcStep(), Fx.Pos(Fx.OutCell(Fx.Holtburg))).View);
        }

        [TestMethod]
        public void ABaseRowThePlayersRealmKeeps_BeatsAnotherRealmsRow_ButNotHerOwnRealmsRow()
        {
            var baseRow = new WcidPlacement(Fx.InCell(Fx.A), 3, 3, 3);
            var realm1 = new WcidPlacement(Fx.InCell(Fx.B), 4, 4, 4, 1);
            var realm2 = new WcidPlacement(Fx.InCell(Fx.C), 5, 5, 5, 2);
            var player2 = Fx.Pos(Fx.OutCell(Fx.Holtburg), realm: 2);

            foreach (var order in new[] { new[] { baseRow, realm1 }, new[] { realm1, baseRow } })
            {
                var kept = PlannerKeeping(Placed(order), (realm, lb) => true);
                var plan = Plan(kept, RealmNpcStep(guideRealm: 1), player2);
                Assert.AreEqual(3f, plan.View.X, "realm 2 inherits the base copy: not sent to the realm 1 camp (an OtherRealm X)");
                Assert.AreEqual((ushort)2, plan.View.RealmId);
                Assert.AreEqual((ACE.Server.QuestTracker.QuestPinFlags)0, plan.View.Flags);

                var stripped = PlannerKeeping(Placed(order), (realm, lb) => false);
                Assert.AreEqual((ushort)1, Plan(stripped, RealmNpcStep(guideRealm: 1), player2).View.RealmId, "realm 2 replaces the base landblock: the base copy is not there, so the guide's realm");

                // With no keepsBase at all, base rows are inherited by every realm.
                Assert.AreEqual(3f, Plan(Planner(Fx.Graph(), placements: Placed(order)), RealmNpcStep(guideRealm: 1), player2).View.X);
            }

            var own = PlannerKeeping(Placed(baseRow, realm1, realm2), (realm, lb) => true);
            Assert.AreEqual(5f, Plan(own, RealmNpcStep(guideRealm: 1), player2).View.X, "her own realm's row still outranks the inherited base row");
        }

        [TestMethod]
        public void TheSharedKeepsBaseRule_ReadsTheGraphsRealmRules_AndKeepsEverythingWhileThereIsNoGraph()
        {
            var rules = new RealmContentRules(new[] { ((ushort)1, Fx.Holtburg) }, new[] { ((ushort)2, Fx.Shoushi, true) }, new[] { ((ushort)3, true) });
            var graph = PortalGraph.Build(System.Array.Empty<PortalEdge>(), System.Array.Empty<UnplacedPortal>(), rules);

            Assert.IsFalse(QuestPinPlanner.KeepsBaseIn(graph, 1, Fx.Holtburg), "realm 1 authors its own rows there");
            Assert.IsFalse(QuestPinPlanner.KeepsBaseIn(graph, 2, Fx.Shoushi), "a strip rule");
            Assert.IsFalse(QuestPinPlanner.KeepsBaseIn(graph, 3, 0x1234), "the realm's default strips");
            Assert.IsTrue(QuestPinPlanner.KeepsBaseIn(graph, 4, Fx.Holtburg), "an unconfigured realm inherits");
            Assert.IsTrue(QuestPinPlanner.KeepsBaseIn(graph, 0, Fx.Holtburg), "realm 0 keeps everything");
            Assert.IsTrue(QuestPinPlanner.KeepsBaseIn(null, 1, Fx.Holtburg), "no graph yet: nothing is known, the base row stays");
        }

        [TestMethod]
        public void ABaseRow_InALandblockTheRealmReplaces_IsNotPickedForAPlayerInThatRealm()
        {
            var baseRow = new WcidPlacement(Fx.OutCell(Fx.Holtburg), 3, 3, 3);
            var elsewhere = new WcidPlacement(Fx.OutCell(Fx.Shoushi), 5, 5, 5);
            var placements = Placed(baseRow, elsewhere);
            var p = PlannerKeeping(placements, (realm, lb) => !(realm == 1 && lb == Fx.Holtburg)); // realm 1 replaces Holtburg

            Assert.AreEqual(5f, Plan(p, RealmNpcStep(), Fx.Pos(Fx.OutCell(Fx.Holtburg), realm: 1)).View.X, "realm 1: the Holtburg copy is not there");
            Assert.AreEqual(3f, Plan(p, RealmNpcStep(), Fx.Pos(Fx.OutCell(Fx.Holtburg), realm: 2)).View.X, "realm 2 keeps it");
            Assert.AreEqual(3f, Plan(p, RealmNpcStep(), Fx.Pos(Fx.OutCell(Fx.Holtburg))).View.X, "realm 0 keeps everything");
        }

        [TestMethod]
        public void ABaseRow_InAReplacedLandblock_IsStillThePinWhenItIsTheOnlyRow()
        {
            var placements = Placed(new WcidPlacement(Fx.OutCell(Fx.Holtburg), 3, 3, 3));
            var p = PlannerKeeping(placements, (realm, lb) => false);

            Assert.AreEqual(3f, Plan(p, RealmNpcStep(), Fx.Pos(Fx.OutCell(Fx.Holtburg), realm: 1)).View.X, "nothing else to pin: the base copy, as before realm rows were read");
        }

        [TestMethod]
        public void EffectivePin_IsTheAuthoredPin_ElseTheNpcByWcid_ElseNull()
        {
            var authored = At(Fx.InCell(Fx.A));

            Assert.AreSame(authored, Step("a", Manual(), npc: 5, pin: authored).EffectivePin);
            Assert.AreEqual(new ByWcidLocation(5), Step("a", Manual(), npc: 5).EffectivePin);
            Assert.IsNull(Step("a", Manual()).EffectivePin);
        }

        [TestMethod]
        public void DependsOnPlayerLandblock_IsTrueForAnNpcDerivedPin_ButNotWhenAnAbsolutePinIsAuthored()
        {
            Assert.IsTrue(QuestPinPlanner.DependsOnPlayerLandblock(Step("a", Manual(), npc: 5)));
            Assert.IsFalse(QuestPinPlanner.DependsOnPlayerLandblock(Step("a", Manual(), npc: 5, pin: At(Fx.InCell(Fx.A)))));
        }

        private static bool SpinWait(System.Func<bool> cond)
        {
            var until = System.DateTime.UtcNow.AddSeconds(10);

            while (System.DateTime.UtcNow < until)
            {
                if (cond())
                    return true;

                System.Threading.Thread.Sleep(5);
            }

            return false;
        }

        [TestMethod]
        public void DirectLabel_LongAsciiStepText_IsCutAtAWordWithAnEllipsis_Within64Bytes()
        {
            const string text = "Defeat Sparring Golems in the Training Area, then give the Academy Foreman the token";
            var g = Gd.Guide("G", new[] { Gd.Step("s", Gd.Manual()) });
            var label = QuestPinPlanner.DirectLabel(g, new QuestGuideStep("s", text, Gd.Manual(), null, null, System.Array.Empty<QuestLocation>(), false));

            Assert.IsTrue(System.Text.Encoding.UTF8.GetByteCount(label) <= 64, label);
            Assert.AreEqual("Defeat Sparring Golems in the Training Area, then give the...", label);
            StringAssert.EndsWith(label, "...");
        }

        [TestMethod]
        public void DirectLabel_ShortText_IsUnchanged_AndMultibyteIsCutOnACodePoint()
        {
            var g = Gd.Guide("G", new[] { Gd.Step("s", Gd.Manual()) });
            QuestGuideStep S(string t) => new("s", t, Gd.Manual(), null, null, System.Array.Empty<QuestLocation>(), false);

            Assert.AreEqual("Talk to the Greeter", QuestPinPlanner.DirectLabel(g, S("Talk to the Greeter")));

            // 40 two-byte characters (80 bytes), no spaces: no word boundary, so a code-point cut, and valid UTF-8 within 64 bytes.
            var multibyte = QuestPinPlanner.DirectLabel(g, S(new string((char)0x00E9, 40)));
            Assert.IsTrue(System.Text.Encoding.UTF8.GetByteCount(multibyte) <= 64, multibyte);
            Assert.AreEqual(new string((char)0x00E9, 30) + "...", multibyte);

            // Three-byte characters with spaces between words: cut at a space, never mid-character.
            var words = string.Join(" ", System.Linq.Enumerable.Repeat(new string((char)0x20AC, 4), 12));
            var cut = QuestPinPlanner.DirectLabel(g, S(words));
            Assert.IsTrue(System.Text.Encoding.UTF8.GetByteCount(cut) <= 64, cut);
            StringAssert.EndsWith(cut, new string((char)0x20AC, 4) + "...");
            Assert.IsFalse(cut.Contains('\uFFFD'));
        }
    }
}
