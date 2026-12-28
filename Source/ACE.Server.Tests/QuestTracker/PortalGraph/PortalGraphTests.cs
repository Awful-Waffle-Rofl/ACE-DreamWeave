using System;
using System.Linq;

using ACE.Server.QuestTracker.Portals;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Portals.Fx;

namespace ACE.Server.Tests.QuestTracker.Portals
{
    [TestClass]
    public class PortalGraphTests
    {
        [TestMethod]
        public void OutdoorToOneHopDungeon_FindsTheEntrance()
        {
            var edge = Edge(Holtburg, A, "Mine Entrance");
            var r = Find(Graph(edge), A, Out);

            Assert.IsTrue(r.Found);
            Assert.AreEqual(1, r.Route.Hops);
            Assert.AreSame(edge, r.Route.FirstHops.Single());
            Assert.IsFalse(r.Route.AnyGated);
        }

        [TestMethod]
        public void AnyOutdoorLandblockStartsTheRoute()
        {
            // the edge sits in Shoushi; the player is "outdoors" anywhere, so it still applies
            var r = Find(Graph(Edge(Shoushi, A)), A, Out);
            Assert.IsTrue(r.Found);
        }

        [TestMethod]
        public void DungeonReachedOnlyThroughAnotherDungeon_PlayerInA_TargetC_ViaB()
        {
            var ab = Edge(A, B, "A to B");
            var bc = Edge(B, C, "B to C");
            var r = Find(Graph(ab, bc), C, In(A));

            Assert.IsTrue(r.Found);
            Assert.AreEqual(2, r.Route.Hops);
            Assert.AreSame(ab, r.Route.FirstHops.Single(), "the pin goes on the first portal in the player's own dungeon");
        }

        [TestMethod]
        public void ChainFromOutdoorsThroughTwoDungeons_ThreeHops()
        {
            var r = Find(Graph(Edge(Holtburg, A), Edge(A, B), Edge(B, C)), C, Out);
            Assert.IsTrue(r.Found);
            Assert.AreEqual(3, r.Route.Hops);
            Assert.AreEqual(A, r.Route.FirstHops.Single().DestLandblock);
        }

        [TestMethod]
        public void DepthCap_FourHopsFound_FiveHopsNot()
        {
            var g = Graph(Edge(Holtburg, A), Edge(A, B), Edge(B, C), Edge(C, D), Edge(D, E));

            var four = Find(g, D, Out);
            Assert.IsTrue(four.Found);
            Assert.AreEqual(4, four.Route.Hops);

            var five = Find(g, E, Out);
            Assert.IsFalse(five.Found, "a fifth hop is past the cap");
            Assert.AreEqual(UnreachableReason.NoRoute, five.Reason);
        }

        [TestMethod]
        public void DepthCap_IsExactlyFour()
        {
            Assert.AreEqual(4, RouteFinder.MaxDepth);
        }

        [TestMethod]
        public void OneWayPortal_NoReturnRoute()
        {
            var g = Graph(Edge(Holtburg, A));

            Assert.IsTrue(Find(g, A, Out).Found, "outdoors to A exists");
            var back = Find(g, Holtburg, In(A));
            Assert.IsFalse(back.Found, "no edge leads from A back out, so there is no route");
        }

        [TestMethod]
        public void OneWayPortal_ReturnEdgeMakesItFindable()
        {
            var back = Edge(A, Holtburg, "Exit");
            var r = Find(Graph(Edge(Holtburg, A), back), Holtburg, In(A));
            Assert.IsTrue(r.Found);
            Assert.AreSame(back, r.Route.FirstHops.Single());
        }

        [TestMethod]
        public void EdgesBetweenOutdoorLandblocksAndDungeonSelfLoopsAreIgnored()
        {
            var g = Graph(Edge(Holtburg, Shoushi), Edge(A, A));
            Assert.IsFalse(Find(g, A, Out).Found);
            Assert.IsFalse(Find(g, B, In(A)).Found);
        }

        [TestMethod]
        public void Gated_UngatedParallelEdgeWins()
        {
            var gated = Edge(Holtburg, A, "Gated door", minLevel: 50);
            var open = Edge(Shoushi, A, "Open door");
            var r = Find(Graph(gated, open), A, Out);

            Assert.IsFalse(r.Route.AnyGated);
            Assert.AreSame(open, r.Route.FirstHops.Single());
        }

        [TestMethod]
        public void Gated_UngatedLongerRouteBeatsGatedShorterRoute()
        {
            // Outdoors -> A (level 50+) -> C is 2 hops but gated; Outdoors -> B -> D -> C is 3 hops and open.
            var g = Graph(Edge(Holtburg, A, "Gated", minLevel: 50), Edge(A, C),
                Edge(Holtburg, B, "Open B"), Edge(B, D), Edge(D, C));
            var r = Find(g, C, Out);

            Assert.IsTrue(r.Found);
            Assert.IsFalse(r.Route.AnyGated);
            Assert.AreEqual(3, r.Route.Hops);
            Assert.AreEqual(B, r.Route.FirstHops.Single().DestLandblock);
            Assert.AreEqual(2, r.Route.ShortestHops, "the shortest hop count ignores gates");
        }

        [TestMethod]
        public void Gated_FewerHopsBreaksTheTieBetweenUngatedRoutes()
        {
            var g = Graph(Edge(Holtburg, A), Edge(A, C), Edge(Holtburg, B, "long"), Edge(B, D), Edge(D, C));
            var r = Find(g, C, Out);

            Assert.AreEqual(2, r.Route.Hops);
            Assert.AreEqual(A, r.Route.FirstHops.Single().DestLandblock);
        }

        [TestMethod]
        public void Gated_OnlyGatedRouteIsStillReturnedAndFlagged()
        {
            var r = Find(Graph(Edge(Holtburg, A, "Locked", quest: true)), A, Out);

            Assert.IsTrue(r.Found, "routes are never hidden because of a gate");
            Assert.IsTrue(r.Route.AnyGated);
        }

        [TestMethod]
        public void Gated_ALaterGatedHopFlagsTheRoute()
        {
            var r = Find(Graph(Edge(Holtburg, A), Edge(A, B, "Late gate", maxLevel: 10)), B, Out);
            Assert.IsTrue(r.Route.AnyGated);
            Assert.IsFalse(r.Route.FirstHops.Single().Gated);
        }

        [TestMethod]
        public void GemFallback_UnplacedPortalToTheTarget()
        {
            var g = GraphWith(new[] { Edge(Holtburg, A) }, new UnplacedPortal(7, "Portal to C", C));
            var r = Find(g, C, Out);

            Assert.IsFalse(r.Found);
            Assert.AreEqual(UnreachableReason.GemOrRecall, r.Reason);
        }

        [TestMethod]
        public void GemFallback_UnplacedPortalToAnotherLandblockDoesNotCount()
        {
            var g = GraphWith(new[] { Edge(Holtburg, A) }, new UnplacedPortal(7, "Portal to D", D));
            Assert.AreEqual(UnreachableReason.NoRoute, Find(g, C, Out).Reason);
        }

        [TestMethod]
        public void PlacedRouteBeatsTheGemFallback()
        {
            var g = GraphWith(new[] { Edge(Holtburg, C) }, new UnplacedPortal(7, "Portal to C", C));
            Assert.IsTrue(Find(g, C, Out).Found);
        }

        [TestMethod]
        public void BackwardsSearchSeesOnlyTheTargetsInboundEdges()
        {
            // B has an inbound edge, but nothing leads from the player's space into B's side of the graph.
            var r = Find(Graph(Edge(Holtburg, A), Edge(C, B)), B, In(A));
            Assert.IsFalse(r.Found);
        }

        [TestMethod]
        public void RealmOverlay_ReplacesBaseEdgesFromTheSameLandblock()
        {
            var baseEdge = Edge(Holtburg, A, "Base door");
            var overlay = Edge(Holtburg, B, "Realm door", realm: 1);
            var g = Graph(baseEdge, overlay);

            Assert.IsTrue(Find(g, A, Out, realm: 0).Found, "realm 0 sees the base edge");
            Assert.IsFalse(Find(g, A, Out, realm: 1).Found, "realm 1 replaced that landblock's base content");
            Assert.IsTrue(Find(g, B, Out, realm: 1).Found);
            Assert.IsFalse(Find(g, B, Out, realm: 0).Found, "realm 0 never sees an overlay edge");
        }

        [TestMethod]
        public void RealmOverlay_InheritsBaseEdgesFromOtherLandblocks()
        {
            var g = Graph(Edge(Shoushi, A, "Base door"), Edge(Holtburg, B, "Realm door", realm: 1));
            Assert.IsTrue(Find(g, A, Out, realm: 1).Found, "Shoushi has no realm rows, so the base edge still applies");
        }

        [TestMethod]
        public void RealmStrip_RemovesBaseEdgesFromTheLandblock()
        {
            var rules = new RealmContentRules(null, new[] { ((ushort)1, Holtburg, true) }, null);
            var g = PortalGraph.Build(new[] { Edge(Holtburg, A) }, Array.Empty<UnplacedPortal>(), rules);
            Assert.IsTrue(Find(g, A, Out, realm: 0).Found);
            Assert.IsFalse(Find(g, A, Out, realm: 1).Found);
        }

        [TestMethod]
        public void PlayerAlreadyInTargetSpace_ZeroHopRoute()
        {
            var r = Find(Graph(Edge(Holtburg, A)), A, In(A));
            Assert.IsTrue(r.Found);
            Assert.AreEqual(0, r.Route.Hops);
        }

        [TestMethod]
        public void Cache_SecondLookupIsAHit()
        {
            var cache = new RouteCache();
            var g = Graph(Edge(Holtburg, A));

            var first = cache.GetOrFind(g, A, 0, Out, IsDungeon);
            var second = cache.GetOrFind(g, A, 0, Out, IsDungeon);

            Assert.AreSame(first, second);
            Assert.AreEqual(1, cache.SearchCount);
            Assert.AreEqual(1, cache.Count);
        }

        [TestMethod]
        public void Cache_KeyIsTargetRealmAndSpace()
        {
            var cache = new RouteCache();
            var g = Graph(Edge(Holtburg, A), Edge(A, B));

            cache.GetOrFind(g, A, 0, Out, IsDungeon);
            cache.GetOrFind(g, B, 0, Out, IsDungeon);   // other target
            cache.GetOrFind(g, A, 1, Out, IsDungeon);   // other realm
            cache.GetOrFind(g, A, 0, In(B), IsDungeon); // other space
            cache.GetOrFind(g, A, 0, SpaceKey.ForOutdoor(0x10000), IsDungeon); // other instance

            Assert.AreEqual(5, cache.SearchCount);
            Assert.AreEqual(5, cache.Count);
        }

        [TestMethod]
        public void Cache_MissesAreCachedToo()
        {
            var cache = new RouteCache();
            var g = Graph();
            cache.GetOrFind(g, A, 0, Out, IsDungeon);
            var again = cache.GetOrFind(g, A, 0, Out, IsDungeon);

            Assert.IsFalse(again.Found);
            Assert.AreEqual(1, cache.SearchCount);
        }

        [TestMethod]
        public void Cache_ClearForcesANewSearch()
        {
            var cache = new RouteCache();
            var g = Graph(Edge(Holtburg, A));
            cache.GetOrFind(g, A, 0, Out, IsDungeon);

            cache.Clear();
            Assert.AreEqual(0, cache.Count);

            cache.GetOrFind(g, A, 0, Out, IsDungeon);
            Assert.AreEqual(2, cache.SearchCount);
        }

        [TestMethod]
        public void Cache_ConcurrentGetAndClear_NeverReturnsAWrongOrMixedResult()
        {
            var g = Graph(Edge(Holtburg, A), Edge(A, B));
            var targets = new[] { A, B, C }; // C has no route

            for (var round = 0; round < 20; round++)
            {
                var cache = new RouteCache();
                var wrong = new System.Collections.Concurrent.ConcurrentBag<string>();

                System.Threading.Tasks.Parallel.For(0, 600, new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = 8 }, i =>
                {
                    if (i % 11 == 0)
                        cache.Clear();

                    var t = targets[i % 3];
                    var r = cache.GetOrFind(g, t, 0, Out, IsDungeon);

                    if (!ReferenceEquals(r.Graph, g))
                        wrong.Add($"result built from another graph for 0x{t:X4}");
                    if (r.Found != (t != C))
                        wrong.Add($"0x{t:X4}: found={r.Found}");
                    if (r.Found && r.Route.Hops != (t == A ? 1 : 2))
                        wrong.Add($"0x{t:X4}: hops={r.Route.Hops}");
                });

                Assert.AreEqual(0, wrong.Count, string.Join("; ", wrong.Take(3)));
            }
        }

        [TestMethod]
        public void Cache_ANewGraphInstanceNeverServesStaleRoutes()
        {
            var cache = new RouteCache();
            var before = cache.GetOrFind(Graph(), A, 0, Out, IsDungeon);
            var after = cache.GetOrFind(Graph(Edge(Holtburg, A)), A, 0, Out, IsDungeon);

            Assert.IsFalse(before.Found);
            Assert.IsTrue(after.Found);
        }

        [TestMethod]
        public void SpaceKey_BuildingInteriorOnAnOutdoorLandblockIsOutdoor()
        {
            var interior = SpaceKey.Of(InCell(Holtburg), 0, IsDungeon);
            Assert.IsTrue(interior.Outdoor);
            Assert.AreEqual(Out, interior);
        }

        [TestMethod]
        public void SpaceKey_DungeonAndInstanceDistinguishSpaces()
        {
            Assert.AreNotEqual(In(A), In(B));
            Assert.AreNotEqual(SpaceKey.ForDungeon(A, 0), SpaceKey.ForDungeon(A, 1u << 16));
            Assert.AreNotEqual(SpaceKey.ForOutdoor(0), SpaceKey.ForOutdoor(1u << 16));
            Assert.AreEqual(SpaceKey.ForDungeon(A, 5), SpaceKey.ForDungeon(A, 5));
        }

        [TestMethod]
        public void Graph_CountsAndUnplacedLookup()
        {
            var g = GraphWith(new[] { Edge(Holtburg, A), Edge(A, B) }, new UnplacedPortal(1, "x", C));
            Assert.AreEqual(2, g.EdgeCount);
            Assert.AreEqual(3, g.LandblockCount);
            Assert.AreEqual(1, g.UnplacedTo(C).Count);
            Assert.AreEqual(0, g.UnplacedTo(D).Count);
        }

        private static PortalGraph GraphWith(PortalEdge[] edges, params UnplacedPortal[] unplaced) => GraphWithUnplaced(edges, unplaced);
    }
}
