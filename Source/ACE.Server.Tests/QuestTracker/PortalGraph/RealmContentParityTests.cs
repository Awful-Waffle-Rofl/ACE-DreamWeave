using System.Collections.Generic;
using System.Linq;

using ACE.Database;
using ACE.Database.Models.World;
using ACE.Server.QuestTracker.Portals;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Portals.Fx;

namespace ACE.Server.Tests.QuestTracker.Portals
{
    /// <summary>
    /// The graph's per-realm edge list must match the portals the server's own loader would place, for every (realm,
    /// landblock). The loader is the real WorldDatabaseWithEntityCache.GetCachedInstancesByLandblock(landblock, realm), run
    /// over a fake database that serves the same rows the graph is built from.
    /// </summary>
    [TestClass]
    public class RealmContentParityTests
    {
        private const ushort L1 = 0x1111, L2 = 0x2222, L3 = 0x3333, L4 = 0x4444, L5 = 0x5555;
        private static readonly ushort[] Landblocks = { L1, L2, L3, L4, L5 };

        /// <summary>wcids 101..105 are portal weenies placed once in each base landblock (L1..L5); 900 is a plain object; 201 is a portal used only in overlays.</summary>
        private static uint BasePortal(ushort lb) => 100u + (uint)(System.Array.IndexOf(Landblocks, lb) + 1);

        private sealed class FakeLoader : WorldDatabaseWithEntityCache
        {
            public readonly List<RealmLandblockRule> Rules = new();
            public readonly List<Realm> Realms = new();
            public readonly Dictionary<ushort, List<LandblockInstance>> Base = new();
            public readonly Dictionary<uint, List<LandblockInstance>> Overlay = new();

            public override List<RealmLandblockRule> GetAllRealmLandblockRules() => new(Rules);
            public override List<Realm> GetAllRealms() => new(Realms);
            public override List<LandblockInstance> GetCachedInstancesByLandblock(ushort landblock) => Base.TryGetValue(landblock, out var v) ? v : new();
            public override List<LandblockInstance> GetRealmInstancesByLandblock(ushort landblock, ushort realmId) =>
                Overlay.TryGetValue(((uint)realmId << 16) | landblock, out var v) ? v : new();
        }

        private sealed class Scenario
        {
            public FakeLoader Loader = new();
            public PortalGraph Graph;
            public HashSet<uint> PortalWcids = new();
        }

        private static LandblockInstance Inst(uint guid, uint wcid, ushort lb) =>
            new() { Guid = guid, WeenieClassId = wcid, ObjCellId = ((uint)lb << 16) | 0x21 };

        private static Scenario Build()
        {
            var sc = new Scenario();
            var rows = new PortalSourceRows();
            uint guid = 0x70000000;

            // base: every landblock holds one portal weenie
            foreach (var lb in Landblocks)
            {
                var wcid = BasePortal(lb);
                rows.Portals.Add(new PortalWeenieRow { Wcid = wcid, Name = "P" + wcid, DestCell = InCell(A) });
                sc.PortalWcids.Add(wcid);
                sc.Loader.Base[lb] = new List<LandblockInstance> { Inst(guid++, wcid, lb) };
                rows.Placements.Add(new PlacementRow { Realm = 0, Wcid = wcid, Cell = OutCell(lb) });
            }

            rows.Portals.Add(new PortalWeenieRow { Wcid = 201, Name = "Overlay portal", DestCell = InCell(B) });
            sc.PortalWcids.Add(201);

            void RealmRow(ushort realm, ushort lb, uint wcid, uint g)
            {
                var key = ((uint)realm << 16) | lb;
                if (!sc.Loader.Overlay.TryGetValue(key, out var list))
                    sc.Loader.Overlay[key] = list = new List<LandblockInstance>();
                list.Add(Inst(g, wcid, lb));
                rows.OverlayLandblocks.Add((realm, lb));
                if (sc.PortalWcids.Contains(wcid))
                    rows.Placements.Add(new PlacementRow { Realm = realm, Wcid = wcid, Cell = OutCell(lb) });
            }

            // realm 1: strips by default
            sc.Loader.Realms.Add(new Realm { Id = 1, Name = "r1", DefaultStripStatics = true });
            rows.RealmDefaults.Add((1, true));
            RealmRow(1, L2, 900, guid++);     // overlay of a NON-portal object still replaces the base rows of L2
            RealmRow(1, L3, 201, guid++);     // overlay with a portal
            sc.Loader.Rules.Add(new RealmLandblockRule { RealmId = 1, Landblock = L4, StripStatics = false });  // restores base on a default-strip realm
            rows.RealmRules.Add((1, L4, false));
            sc.Loader.Rules.Add(new RealmLandblockRule { RealmId = 1, Landblock = L5, StripStatics = true });
            rows.RealmRules.Add((1, L5, true));
            // L1 for realm 1: no rows at all, default only

            // realm 2: inherits by default, one explicit strip
            sc.Loader.Realms.Add(new Realm { Id = 2, Name = "r2", DefaultStripStatics = false });
            rows.RealmDefaults.Add((2, false));
            sc.Loader.Rules.Add(new RealmLandblockRule { RealmId = 2, Landblock = L1, StripStatics = true });
            rows.RealmRules.Add((2, L1, true));

            // realm 3: no realm row at all

            sc.Graph = WorldPortalGraphSource.BuildGraph(rows);
            return sc;
        }

        private static List<uint> LoaderPortals(Scenario sc, ushort realm, ushort lb) =>
            sc.Loader.GetCachedInstancesByLandblock(lb, realm).Select(i => i.WeenieClassId).Where(sc.PortalWcids.Contains).OrderBy(w => w).ToList();

        private static List<uint> GraphPortals(Scenario sc, ushort realm, ushort lb) =>
            sc.Graph.EdgesForRealm(realm).Where(e => e.SourceLandblock == lb && e.Source == PortalEdgeSource.Placed).Select(e => e.Wcid).OrderBy(w => w).ToList();

        [TestMethod]
        public void EveryRealmAndLandblock_MatchesTheLoader()
        {
            var sc = Build();

            foreach (ushort realm in new ushort[] { 0, 1, 2, 3 })
                foreach (var lb in Landblocks)
                    CollectionAssert.AreEqual(LoaderPortals(sc, realm, lb), GraphPortals(sc, realm, lb), $"realm {realm}, landblock 0x{lb:X4}");
        }

        [TestMethod]
        public void TheCasesAreReallyDifferent_NotAllTheSameAnswer()
        {
            // guards the parity test against a degenerate fixture: each rule branch is exercised and gives its own answer
            var sc = Build();

            Assert.AreEqual(0, LoaderPortals(sc, 1, L1).Count, "default-only strip: no base portal");
            Assert.AreEqual(0, LoaderPortals(sc, 1, L2).Count, "overlay of a non-portal replaces the base portal");
            CollectionAssert.AreEqual(new uint[] { 201 }, LoaderPortals(sc, 1, L3), "overlay portal only");
            CollectionAssert.AreEqual(new[] { BasePortal(L4) }, LoaderPortals(sc, 1, L4), "rule 0 restores base on a default-strip realm");
            Assert.AreEqual(0, LoaderPortals(sc, 1, L5).Count, "rule 1");
            Assert.AreEqual(0, LoaderPortals(sc, 2, L1).Count, "rule 1 on an inheriting realm");
            CollectionAssert.AreEqual(new[] { BasePortal(L2) }, LoaderPortals(sc, 2, L2), "inherits");
            CollectionAssert.AreEqual(new[] { BasePortal(L3) }, LoaderPortals(sc, 3, L3), "no realm row inherits");
        }

        [TestMethod]
        public void RealmWithOnlyADefault_StillGetsItsOwnEdgeList()
        {
            var rules = new RealmContentRules(null, null, new[] { ((ushort)7, true) });
            var g = PortalGraph.Build(new[] { Edge(Holtburg, A) }, System.Array.Empty<UnplacedPortal>(), rules);

            Assert.AreEqual(1, g.EdgesForRealm(0).Count);
            Assert.AreEqual(0, g.EdgesForRealm(7).Count, "a default-strip realm with no rows inherits no base portals");
            Assert.AreEqual(1, g.EdgesForRealm(8).Count, "a realm nothing is known about inherits the base");
        }
    }
}
