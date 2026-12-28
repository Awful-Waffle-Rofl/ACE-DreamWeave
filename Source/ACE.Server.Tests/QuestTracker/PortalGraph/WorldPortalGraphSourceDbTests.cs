using System;
using System.Linq;

using Microsoft.EntityFrameworkCore;

using ACE.Database;
using ACE.Server.QuestTracker.Portals;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestTracker.Portals
{
    /// <summary>
    /// The SQL half of the source, against a real ace_world. Inconclusive (a skip) when no world database is reachable
    /// with the configured Config.js, so a regression in a column or table name shows up wherever a DB exists.
    /// </summary>
    [TestClass]
    public class WorldPortalGraphSourceDbTests
    {
        private static void RequireWorldDatabase()
        {
            TestEnvironment.InitializeConfig();

            bool reachable;
            try
            {
                reachable = new WorldDatabase().Exists(false);
            }
            catch
            {
                reachable = false;
            }

            if (!reachable)
                Assert.Inconclusive("Skipped: the world database is not reachable with the configured Config.js.");
        }

        [TestMethod]
        public void ReadRows_AgainstARealWorldDatabase_ReturnsPortalsPlacementsAndRealmConfig()
        {
            RequireWorldDatabase();

            var rows = new WorldPortalGraphSource().ReadRows();

            Assert.IsTrue(rows.Portals.Count > 100, "portal weenies with a destination");
            Assert.IsTrue(rows.Portals.Count(p => p.DestCell != 0) > 100, "portal weenies with a destination");
            Assert.IsTrue(rows.Portals.Where(p => p.DestCell == 0).All(p => rows.LinkedDestinations.Any(l => rows.Placements.Any(pl => pl.Wcid == p.Wcid && pl.Realm == l.Realm && pl.Guid == l.ParentGuid))),
                "a portal row without a destination exists only because a placement of it is linked to a linkspot");
            Assert.IsTrue(rows.Placements.Any(p => p.Realm == 0), "base placements");

            // The realm configuration is compared with an independent read through a second context, so a column that maps
            // to false for every realm, or a dropped table read, fails here instead of passing as "not null".
            using var ctx = new ACE.Database.Models.World.WorldDbContext();

            var expectedDefaults = ctx.Realm.AsNoTracking().Where(r => r.Id != 0).ToList()
                .Select(r => (r.Id, r.DefaultStripStatics)).OrderBy(x => x.Id).ToList();
            CollectionAssert.AreEqual(expectedDefaults, rows.RealmDefaults.OrderBy(x => x.Realm).ToList(), "realm default_strip_statics, per realm");

            var expectedRules = ctx.RealmLandblockRule.AsNoTracking().ToList()
                .Select(r => (r.RealmId, r.Landblock, r.StripStatics)).OrderBy(x => x.RealmId).ThenBy(x => x.Landblock).ToList();
            CollectionAssert.AreEqual(expectedRules, rows.RealmRules.OrderBy(x => x.Realm).ThenBy(x => x.Landblock).ToList(), "realm_landblock_rule rows");

            var expectedOverlays = ctx.LandblockInstanceRealm.AsNoTracking().Select(r => new { r.RealmId, r.ObjCellId }).ToList()
                .Select(r => (r.RealmId, (ushort)(r.ObjCellId >> 16))).Distinct().OrderBy(x => x.RealmId).ThenBy(x => x.Item2).ToList();
            CollectionAssert.AreEqual(expectedOverlays, rows.OverlayLandblocks.OrderBy(x => x.Realm).ThenBy(x => x.Landblock).ToList(), "realm overlay landblocks");

            // Placements: the row counts per realm for the wcids the source asked about must match a direct count.
            var portalWcids = rows.Portals.Select(p => p.Wcid).ToHashSet();
            var baseCount = ctx.LandblockInstance.AsNoTracking().Count(li => portalWcids.Contains(li.WeenieClassId));
            Assert.AreEqual(baseCount, rows.Placements.Count(p => p.Realm == 0 && portalWcids.Contains(p.Wcid)), "base placements of portal weenies");

            var graph = WorldPortalGraphSource.BuildGraph(rows);
            Assert.IsTrue(graph.EdgeCount > 100);
            Assert.IsTrue(graph.AllEdges.All(e => e.DestCell != 0));
        }

        // Both tests below are tagged Probe: they need the fork's Academy content in a local ace_world, and CI's Server.Tests has no MySQL, so
        // untagged they would be two new silent skips in the CI test budget (the filter there is TestCategory!=Probe). Run them by class name.

        /// <summary>
        /// The Training Academy's Central Courtyard portal (wcid 31061) has no Destination of its own: each of its placements is linked to a
        /// Portal Linkspot (wcid 10762). The one in the Training Master's hall, 0x72020273 (70, -40), lands at the linkspot 0x7202021E (50, -54, 1),
        /// and is gated on AcademyTokenGiven.
        /// </summary>
        [TestMethod]
        [TestCategory("Probe")]
        public void TheAcademyCourtyardPortal_IsAnEdgeToItsLinkspot_WithItsQuestName()
        {
            RequireWorldDatabase();

            var graph = new WorldPortalGraphSource().Load();
            var edge = graph.EdgesForRealm(0).SingleOrDefault(e => e.Wcid == 31061 && e.CellId == 0x72020273);

            Assert.IsNotNull(edge, "an edge for the courtyard portal in the master's hall");
            Assert.AreEqual(0x7202021Eu, edge.DestCell);
            Assert.AreEqual((ushort)0x7202, edge.DestLandblock);
            Assert.AreEqual(50f, edge.DestX, 0.01f);
            Assert.AreEqual(-54f, edge.DestY, 0.01f);
            Assert.AreEqual(1f, edge.DestZ, 0.01f);
            Assert.IsTrue(edge.QuestGated);
            Assert.AreEqual("AcademyTokenGiven", edge.QuestName);
        }

        /// <summary>The linked-placement count equals an independent read: base links whose parent is a portal weenie placement and whose child is a linkspot in the parent's landblock.</summary>
        [TestMethod]
        [TestCategory("Probe")]
        public void LinkedDestinations_MatchAnIndependentCountOfLinkedPortalPlacements()
        {
            RequireWorldDatabase();

            var rows = new WorldPortalGraphSource().ReadRows();

            using var ctx = new ACE.Database.Models.World.WorldDbContext();

            // Raw SQL on purpose: independent of the production query, and the five-way entity join does not translate in EF.
            // weenie.type 7 = Portal, 1 = Generic (WeenieType).
            var expected = ctx.Database.SqlQueryRaw<long>(
                "SELECT COUNT(DISTINCT p.guid) AS Value FROM landblock_instance_link l " +
                "JOIN landblock_instance p ON p.guid = l.parent_guid JOIN weenie pw ON pw.class_Id = p.weenie_Class_Id " +
                "JOIN landblock_instance c ON c.guid = l.child_guid JOIN weenie cw ON cw.class_Id = c.weenie_Class_Id " +
                "WHERE pw.type = 7 AND cw.type = 1 AND cw.class_Name = 'portaldestination' " +
                "AND (p.obj_Cell_Id >> 16) = (c.obj_Cell_Id >> 16)").AsEnumerable().Single();

            Assert.IsTrue(expected > 0, "the world database has linked portals");
            Assert.AreEqual(expected, (long)rows.LinkedDestinations.Count(l => l.Realm == 0), "one linked destination per linked base portal placement");
        }

        /// <summary>
        /// The realm half of the linkspot read joins landblock_instance_link_realm to landblock_instance_realm on the COMPOSITE (realm_id, guid), because guids
        /// repeat across realms. No realm of the local world database links a portal to a linkspot today, so the independent count is 0 there and what this
        /// pins is that the composite-key query translates and runs against the real schema (the realm query runs only when a realm has a portal
        /// placement, so without this a broken join would ship unseen) and that it agrees with raw SQL wherever a realm does link one.
        /// </summary>
        [TestMethod]
        [TestCategory("Probe")]
        public void RealmLinkedDestinations_RunTheCompositeKeyJoin_AndMatchAnIndependentCount()
        {
            RequireWorldDatabase();

            using var ctx = new ACE.Database.Models.World.WorldDbContext();

            var realmPortalPlacements = ctx.Database.SqlQueryRaw<long>(
                "SELECT COUNT(*) AS Value FROM landblock_instance_realm p JOIN weenie pw ON pw.class_Id = p.weenie_Class_Id WHERE pw.type = 7").AsEnumerable().Single();
            Assert.IsTrue(realmPortalPlacements > 0, "a realm has portal placements, so ReadRows runs the realm link query");

            var rows = new WorldPortalGraphSource().ReadRows();

            var expected = ctx.Database.SqlQueryRaw<long>(
                "SELECT COUNT(*) AS Value FROM (SELECT DISTINCT l.realm_id, l.parent_GUID FROM landblock_instance_link_realm l " +
                "JOIN landblock_instance_realm p ON p.realm_id = l.realm_id AND p.guid = l.parent_GUID JOIN weenie pw ON pw.class_Id = p.weenie_Class_Id " +
                "JOIN landblock_instance_realm c ON c.realm_id = l.realm_id AND c.guid = l.child_GUID JOIN weenie cw ON cw.class_Id = c.weenie_Class_Id " +
                "WHERE pw.type = 7 AND cw.type = 1 AND cw.class_Name = 'portaldestination' AND (p.obj_Cell_Id >> 16) = (c.obj_Cell_Id >> 16)) x").AsEnumerable().Single();

            Assert.AreEqual(expected, (long)rows.LinkedDestinations.Count(l => l.Realm != 0), "one linked destination per linked realm portal placement");
        }
    }
}
