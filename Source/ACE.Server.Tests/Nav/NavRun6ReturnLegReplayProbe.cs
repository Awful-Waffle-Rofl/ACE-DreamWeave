using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using ACE.DatLoader;
using ACE.DatLoader.FileTypes;
using ACE.Database.Models.World;
using ACE.Entity;
using ACE.Server.QuestTracker.Portals;
using ACE.Server.QuestTracker.Portals.Nav;
using ACE.Server.ThreadDungeons;

using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.Nav.NavPlannerTestKit;

namespace ACE.Server.Tests.Nav
{
    /// <summary>
    /// Replay of playtest run 6 (Facility Hub, Castle of Baron Nuvillus): the return leg "navto npc 42110" started in the castle
    /// (cell 0xDF610120) and the plan walked 2.4 km to the placed "Portal to Town Network" instead of taking /tn. Runs the real planner on
    /// the real portal graph (world database) with the real cell dat components, and prints what each recall and walk costs. Finding
    /// (2026-12-20): with /tn offered the planner takes it at both 1500/150 (cost 1500 vs 2738) and 250/50 (250 vs 2538); the "no recalls" rows
    /// reproduce the run's route exactly, because +Simb Five carries RecallsDisabled (the Training Academy flag), which makes NavRecalls.For
    /// offer nothing. Probe: it reports, it does not assert a verdict. Needs the world database (read-only account) and the cell and portal dats; Inconclusive without.
    /// Set the connection in ACE_NAV_PROBE_CS and the dat directory with ACE_DAT_PATH.
    /// </summary>
    [TestClass]
    public class NavRun6ReturnLegReplayProbe
    {
        private static string FindDatDir()
        {
            var candidates = new List<string>();
            var fromEnv = System.Environment.GetEnvironmentVariable("ACE_DAT_PATH");
            if (!string.IsNullOrWhiteSpace(fromEnv))
                candidates.Add(fromEnv);
            candidates.Add(@"C:\ACE\Dats\");
            candidates.Add(@"C:\Turbine\Asheron's Call\");
            return candidates.FirstOrDefault(c => File.Exists(Path.Combine(c, "client_cell_1.dat")) && File.Exists(Path.Combine(c, "client_portal.dat")));
        }

        private static Func<ushort, bool> DungeonRule(CellDatDatabase cellDat)
        {
            var cache = new Dictionary<ushort, bool>();
            return lb =>
            {
                if (cache.TryGetValue(lb, out var known))
                    return known;

                bool Compute()
                {
                    var id = (uint)lb << 16;
                    if (!cellDat.AllFiles.ContainsKey(id | 0xFFFF))
                        return false;
                    var cl = cellDat.ReadFromDat<CellLandblock>(id | 0xFFFF);
                    var info = cellDat.AllFiles.ContainsKey(id | 0xFFFE) ? cellDat.ReadFromDat<LandblockInfo>(id | 0xFFFE) : null;
                    return info?.Buildings != null
                        && ACE.Server.Pins.PinPlaceRule.HasDungeonShape(new ACE.Server.Pins.PinPlaceRule.LandblockFacts(cl.Height, info.NumCells, info.Buildings.Count));
                }

                return cache[lb] = Compute();
            };
        }

        private static string Describe(NavPlan plan) =>
            plan.Outcome != NavClearReason.None
                ? plan.Outcome.ToString()
                : $"cost {plan.Cost:F1}: " + string.Join(" > ", plan.Steps.Select(s => $"{s.Kind}[{s.Name}]{(s.Distance > 0 ? s.Distance.ToString(" 0") + "m" : "")}"));

        [TestMethod]
        [TestCategory("Probe")]
        [TestCategory("RequiresMySql")]
        public void Replay_run6_return_leg_to_the_Facility_Hub_Warden()
        {
            var connection = System.Environment.GetEnvironmentVariable("ACE_NAV_PROBE_CS");
            if (string.IsNullOrWhiteSpace(connection))
                Assert.Inconclusive("ACE_NAV_PROBE_CS is not set");

            try
            {
                using var probe = new MySqlConnector.MySqlConnection(connection);
                probe.Open();
            }
            catch (Exception ex)
            {
                Assert.Inconclusive("Skipped: the world database is not reachable with the read-only probe account: " + ex.Message);
            }

            var datDir = FindDatDir();
            if (datDir == null)
                Assert.Inconclusive("Skipped: client_cell_1.dat and client_portal.dat not found. Set ACE_DAT_PATH.");

            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
            if (DatManager.PortalDat == null)
                DatManager.Initialize(datDir, true, false);
            var cellDat = new CellDatDatabase(Path.Combine(datDir, "client_cell_1.dat"), true);
            var isDungeon = DungeonRule(cellDat);

            var options = new DbContextOptionsBuilder<WorldDbContext>().UseMySql(connection, ServerVersion.AutoDetect(connection)).Options;
            var portalGraph = new WorldPortalGraphSource(() => new WorldDbContext(options)).Load();

            foreach (var e in portalGraph.AllEdges)
            {
                isDungeon(e.SourceLandblock);
                isDungeon(e.DestLandblock);
            }

            var componentMaps = new Dictionary<ushort, IReadOnlyDictionary<uint, int>>();
            IReadOnlyDictionary<uint, int> Components(ushort lb)
            {
                if (!componentMaps.TryGetValue(lb, out var map))
                {
                    var g = DungeonWalkGraphSource.Build(lb, cellDat, DatManager.PortalDat, out _);
                    componentMaps[lb] = map = g?.Components();
                }

                return map;
            }

            var log = new List<string>();
            log.Add($"edges {portalGraph.EdgeCount}; IsDungeon(0xDF61)={isDungeon(0xDF61)} IsDungeon(0xDF60)={isDungeon(0xDF60)} IsDungeon(0x0007)={isDungeon(0x0007)} IsDungeon(0xDA55)={isDungeon(0xDA55)} IsDungeon(0x8A02)={isDungeon(0x8A02)}");

            var hub = Components(0x0007);
            if (hub != null)
            {
                int C(uint cell) => hub.TryGetValue(cell, out var c) ? c : -1;
                log.Add($"hub 0x0007 components: {hub.Values.Distinct().Count()}; recall drop cell 0x00070145 -> {C(0x00070145)}, portal landing 0x00070156 -> {C(0x00070156)}, Facility Hub portal cell 0x00070126 -> {C(0x00070126)}");
            }
            else
                log.Add("hub 0x0007 components: unavailable");

            // the Warden (wcid 42110) placement, from the same world database
            using var ctx = new WorldDbContext(options);
            var wardens = ctx.LandblockInstance.Where(i => i.WeenieClassId == 42110).ToList();
            log.Add($"Warden 42110 placements: {string.Join("; ", wardens.Select(w => $"0x{w.ObjCellId:X8} ({w.OriginX:F2},{w.OriginY:F2},{w.OriginZ:F2})"))}");
            Assert.IsTrue(wardens.Count > 0, "the Warden is placed");
            var w0 = wardens[0];
            var target = new Position(w0.ObjCellId, (float)w0.OriginX, (float)w0.OriginY, (float)w0.OriginZ, 0, 0, 0, 1, 0);

            // the start, from the travel trace: cell 0xDF610120, world (42908.4, 18642.1, 28) = local (92.4, 18.1)
            var start = new Position(0xDF610120, 92.4f, 18.1f, 28f, 0, 0, 0, 1, 0);

            var townNetwork = Recall("Town Network", NavRecalls.TownNetworkDrop, 0, NavRecalls.HubCastSeconds);
            var models = new[] { ("old 1500/150", new NavCostModel(1500, 150)), ("new 250/50", new NavCostModel(250, 50)) };

            foreach (var withComponents in new[] { true, false })
            {
                var nav = withComponents ? NavGraph.For(portalGraph, isDungeon, Components) : NavGraph.For(portalGraph, isDungeon);
                log.Add($"-- components {(withComponents ? "ON (production default)" : "OFF")}; StartIsUnmapped={(withComponents ? nav.StartIsUnmapped(start.Cell).ToString() : "n/a")}");
                foreach (var (label, model) in models)
                {
                    var noRecall = NavPlanner.Plan(nav, Player(start), target, 0, "Warden", model);
                    var withTn = NavPlanner.Plan(nav, Player(start, recalls: townNetwork), target, 0, "Warden", model);
                    log.Add($"   {label}: no recalls -> {Describe(noRecall)}");
                    log.Add($"   {label}: /tn offered -> {Describe(withTn)}");
                }
            }

            // the same two legs priced by hand, for the report
            var dx = 42908.4 - 41922.18;
            var dy = 18642.1 - 16412.27;
            log.Add($"straight line start -> placed Portal to Town Network: {Math.Sqrt(dx * dx + dy * dy):F0} m");

            foreach (var line in log)
                Console.WriteLine("RUN6 " + line);

            Assert.Inconclusive("Probe: measurements only.\n" + string.Join("\n", log));
        }
    }
}
