using System.Linq;

using ACE.Entity.Enum;
using ACE.Server.QuestTracker.Portals;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Portals.Fx;

using LinkCandidate = ACE.Server.QuestTracker.Portals.WorldPortalGraphSource.LinkCandidate;

namespace ACE.Server.Tests.QuestTracker.Portals
{
    /// <summary>The pure half of the DB source: rows in, graph out. The SQL half is exercised by the portalgraph-census tool.</summary>
    [TestClass]
    public class WorldPortalGraphSourceTests
    {
        private static PortalWeenieRow Portal(uint wcid, string name, ushort destLb, int min = 0, int max = 0, bool quest = false) =>
            new PortalWeenieRow { Wcid = wcid, Name = name, DestCell = InCell(destLb), MinLevel = min, MaxLevel = max, QuestGated = quest };

        private static PlacementRow Place(uint wcid, ushort lb, ushort realm = 0, float x = 1f) =>
            new PlacementRow { Realm = realm, Wcid = wcid, Cell = IsDungeon(lb) ? InCell(lb) : OutCell(lb), X = x, Y = 2f, Z = 3f };

        [TestMethod]
        public void PlacedPortal_BecomesAnEdgeWithItsGates()
        {
            var rows = new PortalSourceRows();
            rows.Portals.Add(Portal(100, "Gated Portal", A, min: 40, max: 90, quest: true));
            rows.Placements.Add(Place(100, Holtburg, x: 42f));

            var g = WorldPortalGraphSource.BuildGraph(rows);
            var e = g.AllEdges.Single();

            Assert.AreEqual(Holtburg, e.SourceLandblock);
            Assert.AreEqual(A, e.DestLandblock);
            Assert.AreEqual(InCell(A), e.DestCell);
            Assert.AreEqual(42f, e.X);
            Assert.AreEqual(40, e.MinLevel);
            Assert.AreEqual(90, e.MaxLevel);
            Assert.IsTrue(e.QuestGated);
            Assert.AreEqual(PortalEdgeSource.Placed, e.Source);
            Assert.AreEqual("Gated Portal", e.Name);
            Assert.AreEqual(0, g.Unplaced.Count);
        }

        [TestMethod]
        public void PortalWithNoPlacement_IsUnplaced()
        {
            var rows = new PortalSourceRows();
            rows.Portals.Add(Portal(100, "Gem portal", C));

            var g = WorldPortalGraphSource.BuildGraph(rows);

            Assert.AreEqual(0, g.EdgeCount);
            Assert.AreEqual(C, g.Unplaced.Single().DestLandblock);
        }

        [TestMethod]
        public void PlacementOfAWeenieWithoutADestination_MakesNoEdge()
        {
            var rows = new PortalSourceRows();
            rows.Placements.Add(Place(999, Holtburg));
            Assert.AreEqual(0, WorldPortalGraphSource.BuildGraph(rows).EdgeCount);
        }

        [TestMethod]
        public void RealmOverlayPlacement_CarriesItsRealm()
        {
            var rows = new PortalSourceRows();
            rows.Portals.Add(Portal(100, "P", A));
            rows.Placements.Add(Place(100, Holtburg));
            rows.Placements.Add(Place(100, Shoushi, realm: 1));

            var g = WorldPortalGraphSource.BuildGraph(rows);

            Assert.AreEqual(2, g.EdgeCount);
            Assert.AreEqual(1, g.EdgesForRealm(0).Count);
            Assert.AreEqual(Holtburg, g.EdgesForRealm(0).Single().SourceLandblock);
        }

        [TestMethod]
        public void GeneratorSpawnedPortal_SitsAtTheGeneratorUnlessTheProfileIsSpecific()
        {
            var rows = new PortalSourceRows();
            rows.Portals.Add(Portal(100, "Spawned", A));
            rows.Placements.Add(Place(500, Holtburg, x: 7f));
            rows.GeneratorSpawns.Add(new GeneratorSpawnRow { GeneratorWcid = 500, PortalWcid = 100 });

            var e = WorldPortalGraphSource.BuildGraph(rows).AllEdges.Single();
            Assert.AreEqual(PortalEdgeSource.Generator, e.Source);
            Assert.AreEqual(7f, e.X);

            rows.GeneratorSpawns.Clear();
            rows.GeneratorSpawns.Add(new GeneratorSpawnRow { GeneratorWcid = 500, PortalWcid = 100, HasSpecificPosition = true, Cell = OutCell(Shoushi), X = 99f });
            var s = WorldPortalGraphSource.BuildGraph(rows).AllEdges.Single();
            Assert.AreEqual(Shoushi, s.SourceLandblock);
            Assert.AreEqual(99f, s.X);
        }

        [TestMethod]
        public void GeneratorSpawnedPortal_IsNotUnplaced_AndDuplicateProfilesCollapse()
        {
            var rows = new PortalSourceRows();
            rows.Portals.Add(Portal(100, "Spawned", A));
            rows.Placements.Add(Place(500, Holtburg));
            rows.GeneratorSpawns.Add(new GeneratorSpawnRow { GeneratorWcid = 500, PortalWcid = 100 });
            rows.GeneratorSpawns.Add(new GeneratorSpawnRow { GeneratorWcid = 500, PortalWcid = 100 });

            var g = WorldPortalGraphSource.BuildGraph(rows);
            Assert.AreEqual(1, g.EdgeCount);
            Assert.AreEqual(0, g.Unplaced.Count);
        }

        [TestMethod]
        public void NpcTeleport_BecomesAnEdgeAtEachPlacementOfTheNpc()
        {
            var rows = new PortalSourceRows();
            rows.NpcTeleports.Add(new NpcTeleportRow { NpcWcid = 700, Name = "Magus", DestCell = InCell(B), Gated = true });
            rows.Placements.Add(Place(700, Holtburg));
            rows.Placements.Add(Place(700, Shoushi));

            var g = WorldPortalGraphSource.BuildGraph(rows);

            Assert.AreEqual(2, g.EdgeCount);
            Assert.IsTrue(g.AllEdges.All(e => e.Source == PortalEdgeSource.NpcEmote && e.QuestGated && e.DestLandblock == B && e.Name == "Magus"));
        }

        [TestMethod]
        public void Options_CanLeaveOutGeneratorsAndNpcTeleports()
        {
            var rows = new PortalSourceRows();
            rows.Portals.Add(Portal(100, "Spawned", A));
            rows.Placements.Add(Place(500, Holtburg));
            rows.GeneratorSpawns.Add(new GeneratorSpawnRow { GeneratorWcid = 500, PortalWcid = 100 });
            rows.NpcTeleports.Add(new NpcTeleportRow { NpcWcid = 700, Name = "Magus", DestCell = InCell(B) });
            rows.Placements.Add(Place(700, Holtburg));

            var g = WorldPortalGraphSource.BuildGraph(rows, new PortalSourceOptions { IncludeGenerators = false, IncludeNpcTeleports = false });

            Assert.AreEqual(0, g.EdgeCount);
            Assert.AreEqual(1, g.Unplaced.Count, "with generators left out the portal has no placement");
        }

        [TestMethod]
        public void StrippedStatics_FlowIntoTheRealmViews()
        {
            var rows = new PortalSourceRows();
            rows.Portals.Add(Portal(100, "P", A));
            rows.Placements.Add(Place(100, Holtburg));
            rows.RealmRules.Add((1, Holtburg, true));

            var g = WorldPortalGraphSource.BuildGraph(rows);
            Assert.AreEqual(1, g.EdgesForRealm(0).Count);
            Assert.AreEqual(0, g.EdgesForRealm(1).Count);
        }

        [TestMethod]
        public void EmoteTeleport_OnlyUseWithNoQuestIsOpen()
        {
            Assert.IsTrue(WorldPortalGraphSource.EmoteTeleportIncluded((uint)EmoteCategory.Use));
            Assert.IsFalse(WorldPortalGraphSource.EmoteTeleportGated((uint)EmoteCategory.Use, null));
            Assert.IsFalse(WorldPortalGraphSource.EmoteTeleportGated((uint)EmoteCategory.Use, ""));
            Assert.IsTrue(WorldPortalGraphSource.EmoteTeleportGated((uint)EmoteCategory.Use, "SomeQuest"));
            Assert.IsTrue(WorldPortalGraphSource.EmoteTeleportGated((uint)EmoteCategory.Give, null));
            Assert.IsTrue(WorldPortalGraphSource.EmoteTeleportGated((uint)EmoteCategory.QuestSuccess, "q"));
        }

        [TestMethod]
        public void EmoteTeleport_HeartbeatAndDeathEmotesAreNotAWayToTeleport()
        {
            Assert.IsFalse(WorldPortalGraphSource.EmoteTeleportIncluded((uint)EmoteCategory.HeartBeat));
            Assert.IsFalse(WorldPortalGraphSource.EmoteTeleportIncluded((uint)EmoteCategory.Death));
            Assert.IsFalse(WorldPortalGraphSource.EmoteTeleportIncluded((uint)EmoteCategory.Refuse));
        }

        // A generator's Specific spawn cell can be in another landblock than the generator. The server strips or keeps the
        // generator's own landblock_instance row, so that landblock (not the spawn cell's) decides the realm view
        // (Spawn_Specific only positions the spawned object; it never re-reads the realm rules for the spawn cell).
        private static PortalSourceRows GeneratorAcrossLandblocks()
        {
            var rows = new PortalSourceRows();
            rows.Portals.Add(Portal(100, "Spawned Portal", A));
            rows.Placements.Add(Place(200, Holtburg)); // the generator sits in Holtburg
            rows.GeneratorSpawns.Add(new GeneratorSpawnRow
            {
                GeneratorWcid = 200, PortalWcid = 100, HasSpecificPosition = true, Cell = OutCell(Shoushi), X = 7f, Y = 8f, Z = 9f
            });
            return rows;
        }

        [TestMethod]
        public void GeneratorEdge_RoutesFromTheSpawnCell_ButFollowsTheGeneratorsLandblockForRealmRules()
        {
            var rows = GeneratorAcrossLandblocks();
            var e = WorldPortalGraphSource.BuildGraph(rows).AllEdges.Single();

            Assert.AreEqual(Shoushi, e.SourceLandblock, "the portal stands in the spawn cell");
            Assert.AreEqual(Holtburg, e.RealmKeyLandblock, "but it exists only while its generator's row does");
            Assert.AreEqual(PortalEdgeSource.Generator, e.Source);
        }

        [TestMethod]
        public void GeneratorEdge_RealmStrippingTheGeneratorsLandblock_DropsTheSpawnedPortal()
        {
            var rows = GeneratorAcrossLandblocks();
            rows.RealmRules.Add((1, Holtburg, true)); // realm 1 strips the generator's landblock only

            var g = WorldPortalGraphSource.BuildGraph(rows);

            Assert.AreEqual(0, g.EdgesForRealm(1).Count, "no generator, no portal");
            Assert.AreEqual(1, g.EdgesForRealm(0).Count);
        }

        [TestMethod]
        public void GeneratorEdge_RealmStrippingOnlyTheSpawnCellsLandblock_KeepsTheSpawnedPortal()
        {
            var rows = GeneratorAcrossLandblocks();
            rows.RealmRules.Add((1, Shoushi, true)); // the generator survives, so it still spawns its portal

            var g = WorldPortalGraphSource.BuildGraph(rows);

            Assert.AreEqual(1, g.EdgesForRealm(1).Count);
        }

        // ---- linked portals: a placement lands at its linkspot child, not at the weenie's own Destination ----

        private static PortalWeenieRow LinkOnly(uint wcid, string name, string quest = null) =>
            new PortalWeenieRow { Wcid = wcid, Name = name, DestCell = 0, QuestGated = quest != null, QuestName = quest };

        private static PlacementRow PlaceGuid(uint wcid, uint guid, uint cell, ushort realm = 0, float x = 1f) =>
            new PlacementRow { Realm = realm, Guid = guid, Wcid = wcid, Cell = cell, X = x, Y = 2f, Z = 3f };

        private static LinkedDestinationRow LinkTo(uint parentGuid, uint cell, ushort realm = 0, float x = 7f) =>
            new LinkedDestinationRow { Realm = realm, ParentGuid = parentGuid, DestCell = cell, X = x, Y = 8f, Z = 9f };

        [TestMethod]
        public void TwoPlacementsOfOneWeenie_WithDifferentLinks_GiveTwoEdgesToDifferentCells()
        {
            var rows = new PortalSourceRows();
            rows.Portals.Add(LinkOnly(31061, "Central Courtyard", "AcademyTokenGiven"));
            rows.Placements.Add(PlaceGuid(31061, 0x7001, InCell(A)));
            rows.Placements.Add(PlaceGuid(31061, 0x7002, InCell(B)));
            rows.LinkedDestinations.Add(LinkTo(0x7001, InCell(A) + 1));
            rows.LinkedDestinations.Add(LinkTo(0x7002, InCell(B) + 2, x: 11f));

            var g = WorldPortalGraphSource.BuildGraph(rows);

            Assert.AreEqual(2, g.EdgeCount);
            var a = g.AllEdges.Single(e => e.SourceLandblock == A);
            var b = g.AllEdges.Single(e => e.SourceLandblock == B);
            Assert.AreEqual(InCell(A) + 1, a.DestCell, "each placement uses ITS OWN link");
            Assert.AreEqual(A, a.DestLandblock);
            Assert.AreEqual(InCell(B) + 2, b.DestCell);
            Assert.AreEqual(11f, b.DestX);
            Assert.AreEqual("AcademyTokenGiven", a.QuestName);
            Assert.IsTrue(a.QuestGated);
            Assert.AreEqual(0, g.Unplaced.Count, "a portal with no destination of its own is never an unplaced gem portal");
        }

        [TestMethod]
        public void ALink_BeatsTheWeeniesOwnDestination_AndAnUnlinkedPlacementKeepsIt()
        {
            var rows = new PortalSourceRows();
            rows.Portals.Add(Portal(100, "P", C));
            rows.Placements.Add(PlaceGuid(100, 1, InCell(A)));
            rows.Placements.Add(PlaceGuid(100, 2, InCell(B)));
            rows.LinkedDestinations.Add(LinkTo(1, InCell(D)));

            var g = WorldPortalGraphSource.BuildGraph(rows);

            Assert.AreEqual(D, g.AllEdges.Single(e => e.SourceLandblock == A).DestLandblock, "the linked placement lands at its linkspot");
            Assert.AreEqual(C, g.AllEdges.Single(e => e.SourceLandblock == B).DestLandblock, "the unlinked placement keeps the weenie's Destination");
        }

        [TestMethod]
        public void ADestinationLessPlacement_WithNoLink_MakesNoEdge()
        {
            var rows = new PortalSourceRows();
            rows.Portals.Add(LinkOnly(100, "P"));
            rows.Placements.Add(PlaceGuid(100, 1, InCell(A)));
            rows.LinkedDestinations.Add(LinkTo(2, InCell(B))); // someone else's link

            Assert.AreEqual(0, WorldPortalGraphSource.BuildGraph(rows).EdgeCount);
        }

        [TestMethod]
        public void ARealmLink_AppliesOnlyToItsOwnRealmsPlacement()
        {
            var rows = new PortalSourceRows();
            rows.Portals.Add(LinkOnly(100, "P"));
            rows.Placements.Add(PlaceGuid(100, 5, InCell(A)));
            rows.Placements.Add(PlaceGuid(100, 5, InCell(A), realm: 1)); // the same guid in realm 1
            rows.LinkedDestinations.Add(LinkTo(5, InCell(B), realm: 0));
            rows.LinkedDestinations.Add(LinkTo(5, InCell(C), realm: 1));

            var g = WorldPortalGraphSource.BuildGraph(rows);

            Assert.AreEqual(B, g.AllEdges.Single(e => e.Realm == 0).DestLandblock);
            Assert.AreEqual(C, g.AllEdges.Single(e => e.Realm == 1).DestLandblock, "guids repeat across realms, so the realm is part of the key");
        }

        [TestMethod]
        public void LinkRules_AChildThatIsNotALinkspotIsIgnored_AChildInAnotherLandblockIsIgnored_TheLastLinkWins()
        {
            LinkCandidate Cand(uint childGuid, string className, uint cell, uint linkId = 0, ushort realm = 0) =>
                new LinkCandidate { Realm = realm, LinkId = linkId, ParentGuid = 1, ChildGuid = childGuid, ChildClassName = className, ChildCell = cell, X = childGuid };

            var parents = new System.Collections.Generic.Dictionary<(ushort, uint), uint> { { (0, 1u), InCell(A) } };

            Assert.AreEqual(0, WorldPortalGraphSource.ResolveLinkedDestinations(new[] { Cand(10, "door", InCell(A)) }, parents).Count, "a non-linkspot child");
            Assert.AreEqual(0, WorldPortalGraphSource.ResolveLinkedDestinations(new[] { Cand(10, "portaldestination", InCell(B)) }, parents).Count, "the server resolves links only inside the parent's landblock");
            Assert.AreEqual(0, WorldPortalGraphSource.ResolveLinkedDestinations(new[] { Cand(10, "PortalDestination", InCell(A)) }, parents).Count, "the class name match is exact, as WorldObject.IsLinkSpot's is");

            var rows = WorldPortalGraphSource.ResolveLinkedDestinations(new[]
            {
                Cand(20, "portaldestination", InCell(A) + 3, linkId: 9),
                Cand(10, "portaldestination", InCell(A) + 4, linkId: 4),
                Cand(30, "door", InCell(A) + 5, linkId: 12),
            }, parents);

            Assert.AreEqual(1, rows.Count);
            Assert.AreEqual(InCell(A) + 3, rows[0].DestCell, "the highest link id is walked last and overwrites the Destination");
            Assert.AreEqual(20f, rows[0].X);
        }

        [TestMethod]
        public void RealmLinkRows_ThroughTheRealmLoadersConverter_ResolveToTheSameLinkspotTheGraphUses()
        {
            // The server's realm path: landblock_instance_realm rows (with their landblock_instance_link_realm rows) become base-shaped
            // LandblockInstance rows (RealmContentConverter), and WorldObjectFactory.CreateNewWorldObjects finds each parent's children
            // among those SAME rows: link.ChildGuid == a row's Guid. This walks that resolution and feeds the child it finds to the source.
            var parent = new ACE.Database.Models.World.LandblockInstanceRealm { RealmId = 3, Guid = 0x100, WeenieClassId = 31061, ObjCellId = InCell(A) + 0x10, OriginX = 70, OriginY = -40, OriginZ = 0 };
            var spot = new ACE.Database.Models.World.LandblockInstanceRealm { RealmId = 3, Guid = 0x101, WeenieClassId = 10762, ObjCellId = InCell(A) + 0x20, OriginX = 50, OriginY = -54, OriginZ = 1, IsLinkChild = true };
            parent.LandblockInstanceLinkRealm.Add(new ACE.Database.Models.World.LandblockInstanceLinkRealm { RealmId = 3, ParentGuid = 0x100, ChildGuid = 0x101 });

            var instances = ACE.Database.Adapter.RealmContentConverter.ConvertToLandblockInstances(new[] { parent, spot });
            var converted = instances.Single(i => i.Guid == 0x100);
            var child = converted.LandblockInstanceLink.Select(l => instances.FirstOrDefault(x => x.Guid == l.ChildGuid)).Single();

            Assert.IsFalse(instances.Single(i => i.Guid == 0x100).IsLinkChild, "the parent is a top-level object");
            Assert.IsTrue(child.IsLinkChild);

            var candidates = new[] { new LinkCandidate { Realm = 3, ParentGuid = converted.Guid, ChildGuid = child.Guid, ChildClassName = "portaldestination", ChildCell = child.ObjCellId, X = child.OriginX, Y = child.OriginY, Z = child.OriginZ } };
            var links = WorldPortalGraphSource.ResolveLinkedDestinations(candidates, new System.Collections.Generic.Dictionary<(ushort, uint), uint> { { (3, 0x100u), converted.ObjCellId } });

            var rows = new PortalSourceRows();
            rows.Portals.Add(LinkOnly(31061, "Courtyard"));
            rows.Placements.Add(PlaceGuid(31061, 0x100, converted.ObjCellId, realm: 3, x: 70f));
            rows.LinkedDestinations.AddRange(links);

            var edge = WorldPortalGraphSource.BuildGraph(rows).AllEdges.Single();
            Assert.AreEqual((ushort)3, edge.Realm);
            Assert.AreEqual(child.ObjCellId, edge.DestCell);
            Assert.AreEqual(50f, edge.DestX);
            Assert.AreEqual(1f, edge.DestZ);
        }
    }
}
