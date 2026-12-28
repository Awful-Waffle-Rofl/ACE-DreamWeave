using System;
using System.IO;
using System.Linq;
using System.Threading;

using ACE.Server.Managers;
using ACE.Server.QuestTracker;
using ACE.Server.QuestTracker.Portals;
using ACE.Server.Tests.QuestTracker.Portals;
using ACE.Server.Tests.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    [TestClass]
    public class QuestTrackerReloadTests
    {
        [ClassInitialize]
        public static void ClassInit(TestContext _) => DefaultPropertyManager.LoadDefaultProperties();

        private static PortalGraphService Service(Action onLoad) => new PortalGraphService(
            () =>
            {
                onLoad();
                return Fx.Graph(Fx.Edge(Fx.Holtburg, Fx.A, "Door"));
            },
            dungeonRule: Fx.IsDungeon,
            datAvailable: () => true);

        private static void Await(PortalGraphService s) => Assert.IsTrue(s.Ready.Wait(TimeSpan.FromSeconds(20)), "the graph build did not finish");

        [TestMethod]
        public void OnCatalogReloaded_InvalidatesTheGraph_ClearsTheRouteCache_AndTheWcidPlacements_AndBumpsTheEpoch()
        {
            var builds = 0;
            var service = Service(() => Interlocked.Increment(ref builds));
            var graph = service.Graph;
            Await(service);
            Assert.AreEqual(1, builds);
            graph = service.Graph;
            Assert.IsNotNull(graph);

            var routes = new RouteCache();
            routes.GetOrFind(graph, Fx.A, 0, Fx.Out, Fx.IsDungeon);
            Assert.AreEqual(1, routes.Count);

            var placementLoads = 0;
            var placements = new WorldWcidPlacements(_ => { Interlocked.Increment(ref placementLoads); return Array.Empty<WcidPlacement>(); });
            placements.TryGet(7, out _);
            SpinUntil(() => placements.TryGet(7, out _));
            Assert.AreEqual(1, placementLoads);

            var epoch = QuestTrackerReload.Epoch;

            QuestTrackerReload.OnCatalogReloaded(service, routes, placements);

            Assert.AreEqual(0, routes.Count, "cached routes are dropped");
            Assert.AreEqual(epoch + 1, QuestTrackerReload.Epoch);
            Await(service);
            SpinUntil(() => Volatile.Read(ref builds) == 2);
            Assert.AreEqual(2, builds, "the graph is rebuilt, so new portal content is seen without a restart");

            placements.TryGet(7, out _);
            SpinUntil(() => Volatile.Read(ref placementLoads) == 2);
            Assert.AreEqual(2, placementLoads, "the wcid placements are asked for again");
        }

        [TestMethod]
        public void EveryPortalInvalidation_NotJustTheGuideReload_BumpsTheEpoch_AndClearsTheSharedWcidPlacements()
        {
            var service = Service(() => { });
            var epoch = QuestTrackerReload.Epoch; // touches QuestTrackerReload, as the first live feed does

            // An entry in the process-wide placements (the load fails in a unit test: there is no world database, which does not matter here).
            WorldWcidPlacements.Instance.TryGet(990_001, out _);
            Assert.IsTrue(WorldWcidPlacements.Instance.CachedCount > 0);

            // What @clearcache and /reload-realms call (through the parameterless overload, with the live graph and route cache).
            PortalGraphCaches.InvalidateAll(service, new RouteCache());

            Assert.AreEqual(epoch + 1, QuestTrackerReload.Epoch, "live trackers must look again after a content change, not only after a guide reload");
            Assert.AreEqual(0, WorldWcidPlacements.Instance.CachedCount, "and the cached wcid placements are dropped");
            Await(service);
        }

        [TestMethod]
        public void AReload_MarksEveryLiveFeedDirty_ThroughTheProcessEpoch()
        {
            var service = Service(() => { });
            var rig = new FeedRig { Catalog = Catalog(Academy()), Primary = "v1|TrainingAcademy" };

            // A feed on the live epoch source, exactly as Player_QuestTracker builds it (no ReloadEpoch override).
            var sent = 0;
            var feed = new QuestTrackerFeed(new QuestTrackerFeedEnvironment
            {
                Facts = rig.Facts,
                ReadPrimary = () => rig.Primary,
                WritePrimary = _ => { },
                Location = () => rig.Where,
                Send = _ => sent++,
                Catalog = () => rig.Catalog,
                Pins = new QuestPinPlanner(new QuestPinResolver(() => null), Fx.IsDungeon),
                NowMs = () => rig.Ms,
            });

            feed.Flush();
            Assert.AreEqual(1, feed.EvaluationCount);

            rig.Ms += 1000;
            feed.Flush();
            Assert.AreEqual(1, feed.EvaluationCount, "nothing changed");

            QuestTrackerReload.OnCatalogReloaded(service, new RouteCache(), new WorldWcidPlacements(_ => Array.Empty<WcidPlacement>()));
            Await(service);

            rig.Ms += 1000;
            feed.Flush();
            Assert.AreEqual(2, feed.EvaluationCount, "the reload alone made the feed look again");
        }

        [TestMethod]
        public void TheReloadCommand_CallsTheReloadHookRightAfterSwappingTheCatalog()
        {
            var src = PooledLootSourceText.Read("Source/ACE.Server/Command/Handlers/QuestGuideAdminCommands.cs");
            var body = PooledLootSourceText.MethodBody(src, "public static void HandleQuestGuides(");

            var reload = body.IndexOf("QuestGuideCatalog.Reload();", StringComparison.Ordinal);
            var hook = body.IndexOf("QuestTrackerReload.OnCatalogReloaded();", StringComparison.Ordinal);

            Assert.IsTrue(reload >= 0 && hook > reload, "@questguides reload must invalidate the portal graph, clear RouteCache.Shared and mark every tracker dirty");

            var reloadSrc = PooledLootSourceText.Read("Source/ACE.Server/QuestTracker/QuestTrackerReload.cs");
            StringAssert.Contains(reloadSrc, "PortalGraphCaches.InvalidateAll(graph ?? PortalGraphService.Instance, routes ?? RouteCache.Shared);");
        }

        private static void SpinUntil(Func<bool> cond)
        {
            var until = DateTime.UtcNow.AddSeconds(15);

            while (!cond() && DateTime.UtcNow < until)
                Thread.Sleep(5);
        }
    }
}
