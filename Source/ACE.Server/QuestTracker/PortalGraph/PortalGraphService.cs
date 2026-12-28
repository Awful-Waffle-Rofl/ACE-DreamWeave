using System;
using System.Linq;
using System.Threading.Tasks;

using ACE.DatLoader;
using ACE.Server.Pins;
using ACE.Server.QuestTracker.Portals.Nav;

using log4net;

namespace ACE.Server.QuestTracker.Portals
{
    /// <summary>
    /// Owns the one process-wide portal graph. It builds lazily: the first caller that asks for <see cref="Graph"/>
    /// starts the build on a background task and gets null until it finishes (the resolver reports GraphPending for
    /// that window). The published graph is immutable, so readers never lock.
    ///
    /// The build runs the whole dungeon classifier over every landblock on an edge BEFORE publishing, on the background
    /// task, so the first player to resolve a pin never pays for it. It refuses to publish while the cell dat is
    /// unavailable: PinPlaceRule caches a failed or missing dat read as "not a dungeon" for good, and a graph classified
    /// that way would see every edge as outdoor-to-outdoor and turn every pin into an X.
    ///
    /// A failed build (database down, dat missing) is logged, sets <see cref="LastBuildFailed"/> and is retried after
    /// <see cref="RetryAfter"/>; it is never published as an empty graph. <see cref="Invalidate"/> forces a rebuild (the
    /// PortalGraphCaches.InvalidateAll calls it from @clearcache and /reload-realms, because new portal content or realm rules do not otherwise reach a built graph until restart; the quest guide reload calls it too, through QuestTrackerReload).
    /// </summary>
    public sealed class PortalGraphService
    {
        private static readonly ILog log = LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        public static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(5);

        private readonly Func<PortalGraph> loader;
        private readonly Func<DateTime> clock;
        private readonly Func<ushort, bool> dungeonRule;
        private readonly Func<bool> datAvailable;
        private readonly Action<ushort> warmComponents;
        private readonly object gate = new();
        private volatile PortalGraph graph;
        private volatile bool lastBuildFailed;
        private Task building;
        private bool buildInFlight; // set and cleared under gate, so it flips in the same lock that publishes
        private DateTime retryNotBefore = DateTime.MinValue;
        private int generation;

        /// <summary>Test seam: runs on the build task right after it has ended (published or failed), outside the lock.</summary>
        internal Action AfterBuildEnds;

        /// <param name="loader">Builds the graph (production: the world database source).</param>
        /// <param name="clock">UTC clock, for the retry cool-down.</param>
        /// <param name="dungeonRule">The classifier the quest pin will use; warmed over every edge landblock before publishing.</param>
        /// <param name="datAvailable">False while the cell dat is not loaded; the build then fails instead of publishing.</param>
        /// <param name="warmComponents">Reads one dungeon landblock's cell components so the first route does not (production: <see cref="NavCellComponents.FromDat"/>, only while nav_dungeon_components_enabled is on). Called for every dungeon landblock with an edge that both departs from and lands in it.</param>
        public PortalGraphService(Func<PortalGraph> loader, Func<DateTime> clock = null, Func<ushort, bool> dungeonRule = null, Func<bool> datAvailable = null,
            Action<ushort> warmComponents = null)
        {
            this.loader = loader ?? throw new ArgumentNullException(nameof(loader));
            this.clock = clock ?? (() => DateTime.UtcNow);
            this.dungeonRule = dungeonRule ?? PinPlaceRule.IsDungeonFromDat;
            this.datAvailable = datAvailable ?? (() => DatManager.CellDat != null);
            this.warmComponents = warmComponents ?? DefaultWarmComponents;
        }

        private static void DefaultWarmComponents(ushort landblock)
        {
            if (ACE.Server.Managers.PropertyManager.GetBool("nav_dungeon_components_enabled").Item)
                NavCellComponents.FromDat(landblock);
        }

        /// <summary>The production service, loading from the world database.</summary>
        public static PortalGraphService Instance { get; } = new PortalGraphService(() => new WorldPortalGraphSource().Load());

        /// <summary>The built graph, or null while it is still building (or after a failed build). Never blocks.</summary>
        public PortalGraph Graph
        {
            get
            {
                var g = graph;
                if (g != null)
                    return g;

                EnsureStarted();
                return graph;
            }
        }

        /// <summary>
        /// The last build attempt failed and no graph is published. Distinct from pending: nothing is building until the
        /// retry cool-down ends, so the pin layer shows an X rather than "working out the route". Cleared the moment the
        /// retry build starts, so a build in flight reads as pending.
        /// </summary>
        public bool LastBuildFailed => lastBuildFailed && graph == null;

        /// <summary>Completes when the build in flight (if any) ends, successfully or not.</summary>
        public Task Ready
        {
            get
            {
                EnsureStarted();
                return building ?? Task.CompletedTask;
            }
        }

        public void EnsureStarted()
        {
            if (graph != null)
                return;

            lock (gate)
            {
                if (graph != null || buildInFlight || clock() < retryNotBefore)
                    return;

                // A retry build is pending, not failed: the resolver must show "working out the route", not an X.
                lastBuildFailed = false;
                buildInFlight = true;
                building = Task.Run(Build);
            }
        }

        /// <summary>
        /// Drops the published graph and rebuilds it, at once (no cool-down). A build already in flight is superseded:
        /// its result is discarded and it runs again, so a graph read before the invalidation can never be published
        /// after it.
        /// </summary>
        public void Invalidate()
        {
            lock (gate)
            {
                generation++;
                graph = null;
                lastBuildFailed = false;
                retryNotBefore = DateTime.MinValue;
            }

            EnsureStarted();
        }

        private void Build()
        {
            while (true)
            {
                int gen;
                lock (gate)
                    gen = generation;

                PortalGraph built = null;
                Exception failure = null;
                try
                {
                    if (!datAvailable())
                        throw new InvalidOperationException("the cell dat is not loaded, so landblocks cannot be classified as dungeons");

                    built = loader();

                    // warm the classifier here, on the background task
                    foreach (var lb in built.AllEdges.SelectMany(e => new[] { e.SourceLandblock, e.DestLandblock }).Distinct())
                        dungeonRule(lb);

                    // and the cell components of every dungeon the planner may split (an edge that departs from and lands in it). A failure here
                    // only means that landblock stays one space, so it never fails the build.
                    foreach (var lb in built.AllEdges.Where(e => e.SourceLandblock == e.DestLandblock).Select(e => e.SourceLandblock).Distinct().Where(dungeonRule))
                    {
                        try
                        {
                            warmComponents(lb);
                        }
                        catch (Exception ex)
                        {
                            log.Warn($"PortalGraphService: warming the cell components of landblock 0x{lb:X4} failed: {ex.Message}");
                        }
                    }
                }
                catch (Exception ex)
                {
                    failure = ex;
                }

                lock (gate)
                {
                    if (gen != generation)
                        continue; // invalidated while building: whatever this produced is stale

                    if (failure == null)
                    {
                        graph = built;
                        lastBuildFailed = false;
                    }
                    else
                    {
                        lastBuildFailed = true;
                        retryNotBefore = clock() + RetryAfter;
                    }

                    // The build ends in the same lock that decided its result. An Invalidate that lands after this
                    // sees no build in flight and starts a new one; one that landed before it bumped the generation
                    // and sent this loop round again.
                    buildInFlight = false;
                }

                AfterBuildEnds?.Invoke();

                if (failure != null)
                    log.Error($"PortalGraphService: building the portal graph failed, will retry in {RetryAfter.TotalMinutes} minutes: {failure}");

                return;
            }
        }
    }
}
