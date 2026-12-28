using System;

using ACE.Entity;
using ACE.Server.QuestTracker.Portals;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Portals.Fx;

namespace ACE.Server.Tests.QuestTracker.Portals
{
    [TestClass]
    public class QuestPinResolverTests
    {
        private static QuestPinResolver ResolverFor(PortalGraph g, RouteCache cache = null) =>
            new QuestPinResolver(() => g, cache ?? new RouteCache());

        private static QuestPinResult Resolve(PortalGraph g, Position target, Position player, RouteCache cache = null) =>
            ResolverFor(g, cache).Resolve(target, player, IsDungeon);

        [TestMethod]
        public void SameSpace_Outdoors_BeamAtTarget()
        {
            var target = Pos(OutCell(Holtburg), 11f, 22f, 33f);
            var r = Resolve(Graph(), target, Pos(OutCell(Shoushi)));

            Assert.AreEqual(QuestPinMode.Beam, r.Mode);
            Assert.AreEqual(target.Cell, r.CellId);
            Assert.AreEqual(11f, r.X);
            Assert.AreEqual(22f, r.Y);
            Assert.AreEqual(33f, r.Z);
            Assert.AreEqual(QuestPinFlags.None, r.Flags);
            Assert.AreEqual(UnreachableReason.None, r.Reason);
        }

        [TestMethod]
        public void SameSpace_BuildingInteriorOnOutdoorLandblock_StillABeam()
        {
            var r = Resolve(Graph(), Pos(InCell(Holtburg)), Pos(OutCell(Holtburg)));
            Assert.AreEqual(QuestPinMode.Beam, r.Mode);
        }

        [TestMethod]
        public void SameSpace_SameDungeon_IndoorMarkerAtTarget()
        {
            var target = Pos(InCell(A), 7f, 8f, 9f);
            var r = Resolve(Graph(), target, Pos(InCell(A), 1f, 2f, 3f));

            Assert.AreEqual(QuestPinMode.IndoorMarker, r.Mode);
            Assert.AreEqual(7f, r.X);
            Assert.AreEqual(QuestPinFlags.None, r.Flags);
        }

        [TestMethod]
        public void SameSpace_TargetLabelPassesThrough()
        {
            var r = ResolverFor(Graph()).Resolve(Pos(OutCell(Holtburg)), Pos(OutCell(Shoushi)), IsDungeon, "Speak to the Sentry");
            Assert.AreEqual("Speak to the Sentry", r.Label);
        }

        [TestMethod]
        public void Different_space_pins_target_not_portal()
        {
            var portal = Edge(Holtburg, A, "Mine Entrance", x: 100f, y: 110f, z: 12f);
            var target = Pos(InCell(A), 50f, 60f, 7f);
            var r = Resolve(Graph(portal), target, Pos(OutCell(Shoushi)));

            Assert.AreEqual(target.Cell, r.CellId, "the pin is on the target, not on the entrance portal");
            Assert.AreEqual(50f, r.X);
            Assert.AreEqual(60f, r.Y);
            Assert.AreEqual(7f, r.Z);
            Assert.AreEqual(QuestPinFlags.None, r.Flags);
            Assert.IsFalse(r.IsRouteWaypoint);
            Assert.IsNull(r.Waypoint);
            Assert.AreEqual(0, r.Hops);
            Assert.AreEqual("", r.Label, "no portal label: the caller labels a direct pin");
        }

        [TestMethod]
        public void Dungeon_target_from_outdoors_is_IndoorMarker()
        {
            var r = Resolve(Graph(Edge(Holtburg, A)), Pos(InCell(A)), Pos(OutCell(Shoushi)));

            Assert.AreEqual(QuestPinMode.IndoorMarker, r.Mode, "the mode comes from the target's space, not the player's");
        }

        [TestMethod]
        public void Outdoor_target_from_a_dungeon_is_Beam()
        {
            var target = Pos(OutCell(Holtburg));
            var r = Resolve(Graph(Edge(A, Holtburg, "Way out", x: 3f, y: 4f)), target, Pos(InCell(A)));

            Assert.AreEqual(QuestPinMode.Beam, r.Mode);
            Assert.AreEqual(target.Cell, r.CellId);
            Assert.AreEqual(QuestPinFlags.None, r.Flags);
        }

        [TestMethod]
        public void Target_in_a_far_dungeon_is_pinned_where_it_is()
        {
            var target = Pos(InCell(C), 4f, 5f, 6f);
            var g = Graph(Edge(Holtburg, A, "Front"), Edge(A, B, "Deeper"), Edge(B, C, "Deepest"));
            var r = Resolve(g, target, Pos(InCell(A)));

            Assert.AreEqual(QuestPinMode.IndoorMarker, r.Mode);
            Assert.AreEqual(target.Cell, r.CellId);
            Assert.AreEqual(4f, r.X);
            Assert.AreEqual(QuestPinFlags.None, r.Flags, "no route portal, so nothing gated to flag");
        }

        [TestMethod]
        public void A_target_the_graph_cannot_reach_is_still_pinned_not_an_X()
        {
            var target = Pos(InCell(C), 4f, 5f, 6f);
            var r = Resolve(Graph(Edge(Holtburg, A)), target, Pos(OutCell(Shoushi)));

            Assert.AreEqual(QuestPinMode.IndoorMarker, r.Mode);
            Assert.AreEqual(target.Cell, r.CellId);
            Assert.AreEqual(QuestPinFlags.None, r.Flags);
            Assert.AreEqual(UnreachableReason.None, r.Reason);
        }

        [TestMethod]
        public void A_gated_portal_does_not_flag_the_pin()
        {
            var r = Resolve(Graph(Edge(Holtburg, A, "Deep Door", minLevel: 50)), Pos(InCell(A)), Pos(OutCell(Shoushi)));

            Assert.AreEqual(QuestPinFlags.None, r.Flags);
        }

        [TestMethod]
        public void No_graph_call()
        {
            var calls = 0;
            var resolver = new QuestPinResolver(() => { calls++; throw new InvalidOperationException("the resolver must not ask for the graph"); },
                new RouteCache(), () => { calls++; throw new InvalidOperationException("the resolver must not ask whether the build failed"); });

            var different = resolver.Resolve(Pos(InCell(A)), Pos(OutCell(Holtburg)), IsDungeon);
            var other = resolver.Resolve(Pos(InCell(A), realm: 1), Pos(OutCell(Holtburg), realm: 0), IsDungeon);
            var instance = resolver.Resolve(Pos(InCell(A)), Pos(OutCell(Holtburg), instanceOverride: Position.InstanceIDFromVars(0, 5, true)), IsDungeon);

            Assert.AreEqual(0, calls);
            Assert.AreEqual(QuestPinMode.IndoorMarker, different.Mode);
            Assert.AreEqual(UnreachableReason.OtherRealm, other.Reason, "the realm check does not need the graph either");
            Assert.AreEqual(UnreachableReason.NoRoute, instance.Reason);
        }

        [TestMethod]
        public void OtherRealm_UnreachableWithTheFlag()
        {
            var g = Graph(Edge(Holtburg, A));
            var r = Resolve(g, Pos(InCell(A), realm: 1), Pos(OutCell(Holtburg), realm: 0));

            Assert.AreEqual(QuestPinMode.Unreachable, r.Mode);
            Assert.AreEqual(QuestPinFlags.OtherRealm, r.Flags);
            Assert.AreEqual(UnreachableReason.OtherRealm, r.Reason);
            Assert.AreEqual((ushort)1, r.RealmId);
        }

        [TestMethod]
        public void SameRealmOne_PinsTheTargetInRealmOne()
        {
            var g = Graph(Edge(Holtburg, B, "Realm door", realm: 1, x: 1f), Edge(Holtburg, A, "Base door"));
            var target = Pos(InCell(B), realm: 1);
            var r = Resolve(g, target, Pos(OutCell(Holtburg), realm: 1));

            Assert.AreEqual(target.Cell, r.CellId);
            Assert.AreEqual(QuestPinFlags.None, r.Flags);
            Assert.AreEqual((ushort)1, r.RealmId);
        }

        [TestMethod]
        public void SameRealmDifferentInstance_Unreachable()
        {
            var g = Graph(Edge(Holtburg, A));
            var inEphemeral = Pos(OutCell(Holtburg), instanceOverride: Position.InstanceIDFromVars(0, 5, true));
            var r = Resolve(g, Pos(InCell(A)), inEphemeral);

            Assert.AreEqual(QuestPinMode.Unreachable, r.Mode);
            Assert.AreEqual(UnreachableReason.NoRoute, r.Reason);
        }

        [TestMethod]
        public void PlayerSharingTheTargetsEphemeralInstance_IsSameSpace()
        {
            var inst = Position.InstanceIDFromVars(0, 5, true);
            var r = Resolve(Graph(), Pos(InCell(A), instanceOverride: inst), Pos(InCell(A), instanceOverride: inst));
            Assert.AreEqual(QuestPinMode.IndoorMarker, r.Mode);
        }

        [TestMethod]
        public void GraphStillBuilding_PinsTheTargetNotPending()
        {
            var resolver = new QuestPinResolver(() => null, new RouteCache());
            var r = resolver.Resolve(Pos(InCell(A)), Pos(OutCell(Holtburg)), IsDungeon);

            Assert.IsFalse(r.IsPending, "the resolver no longer waits on the graph");
            Assert.AreEqual(QuestPinMode.IndoorMarker, r.Mode);
        }

        [TestMethod]
        public void GraphStillBuilding_SameSpaceNeedsNoGraph()
        {
            var resolver = new QuestPinResolver(() => null, new RouteCache());
            var r = resolver.Resolve(Pos(OutCell(Holtburg)), Pos(OutCell(Shoushi)), IsDungeon);
            Assert.AreEqual(QuestPinMode.Beam, r.Mode);
        }

        [TestMethod]
        public void Resolving_never_searches_the_route_cache()
        {
            var cache = new RouteCache();
            var resolver = ResolverFor(Graph(Edge(Holtburg, A)), cache);

            for (var i = 0; i < 5; i++)
                resolver.Resolve(Pos(InCell(A)), Pos(OutCell(Shoushi), 10f + i), IsDungeon);

            Assert.AreEqual(0, cache.SearchCount);
        }

        [TestMethod]
        public void ResultModeAndFlagValuesMatchTheWire()
        {
            Assert.AreEqual(1, (int)QuestPinMode.Beam);
            Assert.AreEqual(2, (int)QuestPinMode.IndoorMarker);
            Assert.AreEqual(3, (int)QuestPinMode.Unreachable);
            Assert.AreEqual(1, (int)QuestPinFlags.Gated);
            Assert.AreEqual(2, (int)QuestPinFlags.RouteWaypoint);
            Assert.AreEqual(4, (int)QuestPinFlags.OtherRealm);
        }
    }
}
