using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Server.WorldEvents;
using ACE.Server.WorldEvents.Defs;
using ACE.Server.WorldEvents.Hold;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Golden pins for WorldEventSpawnArea.Plan / CheckAt / TrySearch, taken from the code BEFORE the Battle P3 refactor
    /// (explicit portal-spot list). The expected strings are literals recorded from that old code, so a refactor that
    /// changes any Hold output (portal order, shifts, notes, skips, search moves) fails here.
    /// </summary>
    [TestClass]
    public class WorldEventSpawnAreaGoldenTests
    {
        private sealed class FakeLand : IWorldEventLandscape
        {
            public Func<double, double, bool> Ok = (x, y) => true;
            public List<AreaObstacle> Obstacles = new List<AreaObstacle>();

            public IReadOnlyList<AreaObstacle> ObstaclesNear(double globalX, double globalY, double radius, double ignoreRadius) =>
                Obstacles.Where(o => o.Radius > ignoreRadius).Select(o => new AreaObstacle(o.X - globalX, o.Y - globalY, o.Radius, o.Kind)).ToList();

            public bool GroundOk(double globalX, double globalY) => Ok(globalX, globalY);
            public float? TerrainZ(double globalX, double globalY) => 50f;
        }

        private static string F(double d) => d.ToString("0.####", CultureInfo.InvariantCulture);

        private static string Show(WorldEventAreaPlan p)
        {
            var spots = string.Join(",", p.Portals.Select(s => $"{F(s.Bearing)}@{F(s.Radius)}<{F(s.AskedBearing)}@{F(s.AskedRadius)}>{(s.Moved ? "M" : "-")}"));
            var offsets = string.Join(",", WorldEventSpawnArea.SpotOffsets(p.Portals).Select(o => $"{F(o.Dx)}/{F(o.Dy)}/{F(o.YawDegrees)}"));

            return $"ok={p.Ok}|why={p.Why}|skipped={p.Skipped}|obst={p.Obstacles}|portals=[{spots}]|offsets=[{offsets}]|notes=[{string.Join(" ; ", p.Notes)}]";
        }

        private static PortalsDef Portals(int count, double radius = 30, double rotation = 45, double inset = 2) =>
            new PortalsDef { Count = count, Radius = radius, RotationDegrees = rotation, Inset = inset };

        private static IReadOnlyList<WorldEventHoldRules.RingOffset> Knights(int n = 4, double r = 6) => WorldEventHoldRules.RingOffsets(n, r);

        private static string Cases()
        {
            var lines = new List<string>();
            var def = new ClearAreaDef();

            // open ground, every ring size 1..8
            for (var n = 1; n <= 8; n++)
                lines.Add($"open{n}: " + Show(WorldEventSpawnArea.Plan(Knights(), Portals(n), def, new List<AreaObstacle>(), null)));

            // open ground, other rotation / radius / knights
            lines.Add("rot0r24: " + Show(WorldEventSpawnArea.Plan(Knights(6, 8), Portals(5, 24, 0), def, new List<AreaObstacle>(), (x, y) => true)));
            lines.Add("noKnights: " + Show(WorldEventSpawnArea.Plan(Array.Empty<WorldEventHoldRules.RingOffset>(), Portals(3, 20, 10), def, null, null)));
            lines.Add("noPortals: " + Show(WorldEventSpawnArea.Plan(Knights(), null, def, null, null)));

            // a tree sitting on the first portal (45 deg, 30 m): shifts
            var p1 = WorldEventSpawnArea.At(45, 30);
            lines.Add("treeOnP1: " + Show(WorldEventSpawnArea.Plan(Knights(), Portals(4), def,
                new List<AreaObstacle> { new AreaObstacle(p1.X, p1.Y, 1.5, "tree") }, null)));

            // a building across the path of portal 2 (135 deg), off the spot
            var mid = WorldEventSpawnArea.At(135, 18);
            lines.Add("wallOnP2Path: " + Show(WorldEventSpawnArea.Plan(Knights(), Portals(4), def,
                new List<AreaObstacle> { new AreaObstacle(mid.X, mid.Y, 2.5, "building") }, null)));

            // water east of x = 20: portals 1 and 2 (east) wade
            lines.Add("waterEast: " + Show(WorldEventSpawnArea.Plan(Knights(), Portals(4), def, new List<AreaObstacle>(), (x, y) => x < 20)));

            // water everywhere past 12 m: every portal skipped, too few
            lines.Add("allWater: " + Show(WorldEventSpawnArea.Plan(Knights(), Portals(4), def, new List<AreaObstacle>(), (x, y) => Math.Sqrt(x * x + y * y) < 12)));

            // MinPortals above what stands
            var strict = new ClearAreaDef { MinPortals = 4 };
            lines.Add("strict: " + Show(WorldEventSpawnArea.Plan(Knights(), Portals(4), strict,
                new List<AreaObstacle> { new AreaObstacle(p1.X, p1.Y, 1.5, "rock") }, (x, y) => y < 25)));

            // a boulder on a knight's spot
            lines.Add("knightBlocked: " + Show(WorldEventSpawnArea.Plan(Knights(), Portals(4), def,
                new List<AreaObstacle> { new AreaObstacle(0, 6, 2, "static object") }, null)));

            // water under a knight
            lines.Add("knightWater: " + Show(WorldEventSpawnArea.Plan(Knights(), Portals(4), def, new List<AreaObstacle>(), (x, y) => y < 3)));

            // a scatter of obstacles ringing the area: neighbours collide, shifts compete for the 25 degree rule
            var scatter = new List<AreaObstacle>();
            for (var b = 0; b < 360; b += 20)
            {
                var (x, y) = WorldEventSpawnArea.At(b + 7, 29 + (b / 20 % 3) * 2);
                scatter.Add(new AreaObstacle(x, y, 1.0 + (b / 20 % 4) * 0.5, b % 40 == 0 ? "tree" : "rock"));
            }

            lines.Add("scatter8: " + Show(WorldEventSpawnArea.Plan(Knights(), Portals(8), def, scatter, null)));
            lines.Add("scatter3: " + Show(WorldEventSpawnArea.Plan(Knights(), Portals(3, 30, 0), def, scatter, null)));

            // CheckAt over a fake landscape (obstacles are global; the anchor is 1000, 2000)
            var land = new FakeLand { Ok = (x, y) => x < 1022 };
            var q = WorldEventSpawnArea.At(225, 30);
            land.Obstacles.Add(new AreaObstacle(1000 + q.X, 2000 + q.Y, 2, "tree"));
            land.Obstacles.Add(new AreaObstacle(1000.5, 2000.5, 0.2, "grass"));
            var knights = Knights();
            var portals = Portals(4);
            var reach = WorldEventSpawnArea.Reach(portals, 6, def);
            lines.Add("reach=" + F(reach));
            lines.Add("checkAt: " + Show(WorldEventSpawnArea.CheckAt(land, 1000, 2000, knights, portals, def, reach)));

            // TrySearch: the asked spot has a boulder on the campfire, so the search moves it
            var blocked = new FakeLand();
            blocked.Obstacles.Add(new AreaObstacle(1000, 2000, 3, "building"));
            var ok = WorldEventSpawnArea.TrySearch(blocked, 1000, 2000, knights, portals, def, out var plan, out var ax, out var ay, out var why);
            lines.Add($"search: ok={ok} at={F(ax)},{F(ay)} why={why} :: " + Show(plan));

            // TrySearch that never finds room
            var nowhere = new FakeLand { Ok = (x, y) => false };
            ok = WorldEventSpawnArea.TrySearch(nowhere, 1000, 2000, knights, portals, def, out plan, out ax, out ay, out why);
            lines.Add($"searchNone: ok={ok} at={F(ax)},{F(ay)} why={why} :: " + Show(plan));

            // TrySearch with a vetoing accept: only candidates east of the asked spot
            ok = WorldEventSpawnArea.TrySearch(blocked, 1000, 2000, knights, portals, def, out plan, out ax, out ay, out why, (x, y) => x > 1010);
            lines.Add($"searchAccept: ok={ok} at={F(ax)},{F(ay)} why={why} :: " + Show(plan));


            // --- inputs the refactor plumbs: inset, shift limits, Count = 0, null portals in the search, the "no room" note ---
            var beside = new List<AreaObstacle>
            {
                new AreaObstacle(WorldEventSpawnArea.At(45, 24).X + 1.2, WorldEventSpawnArea.At(45, 24).Y - 1.2, 0.8, "rock"),
                new AreaObstacle(WorldEventSpawnArea.At(225, 14).X, WorldEventSpawnArea.At(225, 14).Y + 1.0, 0.9, "tree"),
                new AreaObstacle(WorldEventSpawnArea.At(135, 29).X, WorldEventSpawnArea.At(135, 29).Y, 1.5, "tree")
            };

            lines.Add("inset0: " + Show(WorldEventSpawnArea.Plan(Knights(), Portals(4, 30, 45, 0), def, beside, null)));
            lines.Add("inset2: " + Show(WorldEventSpawnArea.Plan(Knights(), Portals(4, 30, 45, 2), def, beside, null)));
            lines.Add("inset6: " + Show(WorldEventSpawnArea.Plan(Knights(), Portals(4, 30, 45, 6), def, beside, null)));
            lines.Add("inset12: " + Show(WorldEventSpawnArea.Plan(Knights(), Portals(4, 30, 45, 12), def, beside, null)));

            var tight = new ClearAreaDef { MaxPortalShiftDegrees = 10, MaxPortalShiftMetres = 4 };
            lines.Add("shiftTight: " + Show(WorldEventSpawnArea.Plan(Knights(), Portals(4), tight, scatter, null)));
            lines.Add("shiftTightTree: " + Show(WorldEventSpawnArea.Plan(Knights(), Portals(4), tight, new List<AreaObstacle> { new AreaObstacle(p1.X, p1.Y, 1.5, "tree") }, null)));

            var wide = new ClearAreaDef { MaxPortalShiftDegrees = 60, MaxPortalShiftMetres = 0 };
            lines.Add("shiftWideDegOnly: " + Show(WorldEventSpawnArea.Plan(Knights(), Portals(6), wide, scatter, null)));

            var noShift = new ClearAreaDef { MaxPortalShiftDegrees = 0, MaxPortalShiftMetres = 0 };
            lines.Add("shiftNone: " + Show(WorldEventSpawnArea.Plan(Knights(), Portals(4), noShift, scatter, null)));

            lines.Add("count0: " + Show(WorldEventSpawnArea.Plan(Knights(), Portals(0), def, new List<AreaObstacle>(), null)));
            lines.Add("countNegative: " + Show(WorldEventSpawnArea.Plan(Knights(), Portals(-3), def, new List<AreaObstacle>(), null)));

            ok = WorldEventSpawnArea.TrySearch(blocked, 1000, 2000, knights, null, def, out plan, out ax, out ay, out why);
            lines.Add($"searchNullPortals: ok={ok} at={F(ax)},{F(ay)} why={why} :: " + Show(plan));

            ok = WorldEventSpawnArea.TrySearch(new FakeLand(), 1000, 2000, knights, null, def, out plan, out ax, out ay, out why);
            lines.Add($"searchNullPortalsOpen: ok={ok} at={F(ax)},{F(ay)} why={why} :: " + Show(plan));

            // every candidate radius is under the ring's minimum (6 + 4 + 3 = 13) and the shift is capped at 2 m: no room, no block reason
            var cramped = new ClearAreaDef { MaxPortalShiftMetres = 2 };
            lines.Add("noRoom: " + Show(WorldEventSpawnArea.Plan(Knights(), Portals(3, 10), cramped, new List<AreaObstacle>(), null)));

            // a ring too dense for the 25 degree rule: the later portals find every candidate too close
            lines.Add("tooDense: " + Show(WorldEventSpawnArea.Plan(Knights(), Portals(8, 30, 0), noShift, new List<AreaObstacle>(), null)));
            lines.Add("tooDense16: " + Show(WorldEventSpawnArea.Plan(Knights(), Portals(16, 30, 0), noShift, new List<AreaObstacle>(), null)));

            return string.Join("\n", lines);
        }

        [TestMethod]
        public void Plan_CheckAt_TrySearch_MatchThePreRefactorGoldenOutputs()
        {
            var actual = Cases();

            var expected = Expected.Replace("\r\n", "\n");
            var a = actual.Split('\n');
            var e = expected.Split('\n');

            for (var i = 0; i < Math.Max(a.Length, e.Length); i++)
                Assert.AreEqual(i < e.Length ? e[i] : "<missing>", i < a.Length ? a[i] : "<missing>", $"golden line {i + 1}");
        }

        private const string Expected = """
open1: ok=True|why=|skipped=0|obst=0|portals=[45@30<45@30>-]|offsets=[21.2132/21.2132/315]|notes=[]
open2: ok=True|why=|skipped=0|obst=0|portals=[45@30<45@30>-,225@30<225@30>-]|offsets=[21.2132/21.2132/315,-21.2132/-21.2132/135]|notes=[]
open3: ok=True|why=|skipped=0|obst=0|portals=[45@30<45@30>-,165@30<165@30>-,285@30<285@30>-]|offsets=[21.2132/21.2132/315,7.7646/-28.9778/195,-28.9778/7.7646/75]|notes=[]
open4: ok=True|why=|skipped=0|obst=0|portals=[45@30<45@30>-,135@30<135@30>-,225@30<225@30>-,315@30<315@30>-]|offsets=[21.2132/21.2132/315,21.2132/-21.2132/225,-21.2132/-21.2132/135,-21.2132/21.2132/45]|notes=[]
open5: ok=True|why=|skipped=0|obst=0|portals=[45@30<45@30>-,117@30<117@30>-,189@30<189@30>-,261@30<261@30>-,333@30<333@30>-]|offsets=[21.2132/21.2132/315,26.7302/-13.6197/243,-4.693/-29.6306/171,-29.6306/-4.693/99,-13.6197/26.7302/27]|notes=[]
open6: ok=True|why=|skipped=0|obst=0|portals=[45@30<45@30>-,105@30<105@30>-,165@30<165@30>-,225@30<225@30>-,285@30<285@30>-,345@30<345@30>-]|offsets=[21.2132/21.2132/315,28.9778/-7.7646/255,7.7646/-28.9778/195,-21.2132/-21.2132/135,-28.9778/7.7646/75,-7.7646/28.9778/15]|notes=[]
open7: ok=True|why=|skipped=0|obst=0|portals=[45@30<45@30>-,96.4286@30<96.4286@30>-,147.8571@30<147.8571@30>-,199.2857@30<199.2857@30>-,250.7143@30<250.7143@30>-,302.1429@30<302.1429@30>-,353.5714@30<353.5714@30>-]|offsets=[21.2132/21.2132/315,29.8114/-3.3589/263.5714,15.961/-25.4017/212.1429,-9.9084/-28.3165/160.7143,-28.3165/-9.9084/109.2857,-25.4017/15.961/57.8571,-3.3589/29.8114/6.4286]|notes=[]
open8: ok=True|why=|skipped=0|obst=0|portals=[45@30<45@30>-,90@30<90@30>-,135@30<135@30>-,180@30<180@30>-,225@30<225@30>-,270@30<270@30>-,315@30<315@30>-,0@30<0@30>-]|offsets=[21.2132/21.2132/315,30/0/270,21.2132/-21.2132/225,0/-30/180,-21.2132/-21.2132/135,-30/-0/90,-21.2132/21.2132/45,0/30/-0]|notes=[]
rot0r24: ok=True|why=|skipped=0|obst=0|portals=[0@24<0@24>-,72@24<72@24>-,144@24<144@24>-,216@24<216@24>-,288@24<288@24>-]|offsets=[0/24/-0,22.8254/7.4164/288,14.1068/-19.4164/216,-14.1068/-19.4164/144,-22.8254/7.4164/72]|notes=[]
noKnights: ok=True|why=|skipped=0|obst=0|portals=[10@20<10@20>-,130@20<130@20>-,250@20<250@20>-]|offsets=[3.473/19.6962/350,15.3209/-12.8558/230,-18.7939/-6.8404/110]|notes=[]
noPortals: ok=True|why=|skipped=0|obst=0|portals=[]|offsets=[]|notes=[]
treeOnP1: ok=True|why=|skipped=0|obst=1|portals=[55@30<45@30>M,135@30<135@30>-,225@30<225@30>-,315@30<315@30>-]|offsets=[24.5746/17.2073/305,21.2132/-21.2132/225,-21.2132/-21.2132/135,-21.2132/21.2132/45]|notes=[portal 1 (45 deg, 30 m): a tree 0.0 m away; moved to 55 deg, 30 m]
wallOnP2Path: ok=True|why=|skipped=0|obst=1|portals=[45@30<45@30>-,160@30<135@30>M,225@30<225@30>-,315@30<315@30>-]|offsets=[21.2132/21.2132/315,10.2606/-28.1908/200,-21.2132/-21.2132/135,-21.2132/21.2132/45]|notes=[portal 2 (135 deg, 30 m): a building on its path to the knights; moved to 160 deg, 30 m]
waterEast: ok=True|why=|skipped=0|obst=0|portals=[45@28<45@30>M,135@28<135@30>M,225@30<225@30>-,315@30<315@30>-]|offsets=[19.799/19.799/315,19.799/-19.799/225,-21.2132/-21.2132/135,-21.2132/21.2132/45]|notes=[portal 1 (45 deg, 30 m): water or a steep slope under it; moved to 45 deg, 28 m ; portal 2 (135 deg, 30 m): water or a steep slope under it; moved to 135 deg, 28 m]
allWater: ok=False|why=only 0 of 4 portals have a clear path to the knights (at least 2 needed)|skipped=4|obst=0|portals=[]|offsets=[]|notes=[portal 1 (45 deg, 30 m): water or a steep slope under it, and no clear spot within 30 deg or 8 m; skipped ; portal 2 (135 deg, 30 m): water or a steep slope under it, and no clear spot within 30 deg or 8 m; skipped ; portal 3 (225 deg, 30 m): water or a steep slope under it, and no clear spot within 30 deg or 8 m; skipped ; portal 4 (315 deg, 30 m): water or a steep slope under it, and no clear spot within 30 deg or 8 m; skipped]
strict: ok=True|why=|skipped=0|obst=1|portals=[55@30<45@30>M,135@30<135@30>-,225@30<225@30>-,315@30<315@30>-]|offsets=[24.5746/17.2073/305,21.2132/-21.2132/225,-21.2132/-21.2132/135,-21.2132/21.2132/45]|notes=[portal 1 (45 deg, 30 m): a rock 0.0 m away; moved to 55 deg, 30 m]
knightBlocked: ok=False|why=a static object stands 0.0 m from a knight's spot (0, 6)|skipped=0|obst=1|portals=[]|offsets=[]|notes=[]
knightWater: ok=False|why=the ground at a knight's spot (0, 6) is water or too steep|skipped=0|obst=0|portals=[]|offsets=[]|notes=[]
scatter8: ok=True|why=|skipped=0|obst=18|portals=[45@28<45@30>M,95@30<90@30>M,135@32<135@30>M,180@32<180@30>M,225@26<225@30>M,270@26<270@30>M,320@28<315@30>M,0@32<0@30>M]|offsets=[19.799/19.799/315,29.8858/-2.6147/265,22.6274/-22.6274/225,0/-32/180,-18.3848/-18.3848/135,-26/-0/90,-17.9981/21.4492/40,0/32/-0]|notes=[portal 1 (45 deg, 30 m): a tree 3.2 m away; moved to 45 deg, 28 m ; portal 2 (90 deg, 30 m): a tree 1.9 m away; moved to 95 deg, 30 m ; portal 3 (135 deg, 30 m): a tree 4.2 m away; moved to 135 deg, 32 m ; portal 4 (180 deg, 30 m): a rock 3.7 m away; moved to 180 deg, 32 m ; portal 5 (225 deg, 30 m): a rock 3.2 m away; moved to 225 deg, 26 m ; portal 6 (270 deg, 30 m): a rock 1.9 m away; moved to 270 deg, 26 m ; portal 7 (315 deg, 30 m): a rock 4.2 m away; moved to 320 deg, 28 m ; portal 8 (0 deg, 30 m): a tree 3.7 m away; moved to 0 deg, 32 m]
scatter3: ok=True|why=|skipped=0|obst=18|portals=[0@32<0@30>M,115@30<120@30>M,240@32<240@30>M]|offsets=[0/32/-0,27.1892/-12.6785/245,-27.7128/-16/120]|notes=[portal 1 (0 deg, 30 m): a tree 3.7 m away; moved to 0 deg, 32 m ; portal 2 (120 deg, 30 m): a tree 3.7 m away; moved to 115 deg, 30 m ; portal 3 (240 deg, 30 m): a tree 3.7 m away; moved to 240 deg, 32 m]
reach=51
checkAt: ok=True|why=|skipped=0|obst=1|portals=[45@30<45@30>-,135@30<135@30>-,235@30<225@30>M,315@30<315@30>-]|offsets=[21.2132/21.2132/315,21.2132/-21.2132/225,-24.5746/-17.2073/125,-21.2132/21.2132/45]|notes=[portal 3 (225 deg, 30 m): a tree 0.0 m away; moved to 235 deg, 30 m]
search: ok=True at=1007.0711,2007.0711 why= :: ok=True|why=|skipped=1|obst=1|portals=[45@30<45@30>-,135@30<135@30>-,315@30<315@30>-]|offsets=[21.2132/21.2132/315,21.2132/-21.2132/225,-21.2132/21.2132/45]|notes=[the asked spot failed (a building stands 6.0 m from a knight's spot (0, 6)); moved 10 m northeast ; portal 3 (225 deg, 30 m): a building on its path to the knights, and no clear spot within 30 deg or 8 m; skipped]
searchNone: ok=False at=1000,2000 why=the ground at a knight's spot (0, 6) is water or too steep, and no open spot within 40 m :: ok=False|why=the ground at a knight's spot (0, 6) is water or too steep|skipped=0|obst=0|portals=[]|offsets=[]|notes=[]
searchAccept: ok=True at=1012.9904,2007.5 why= :: ok=True|why=|skipped=0|obst=1|portals=[45@30<45@30>-,135@30<135@30>-,205@30<225@30>M,315@30<315@30>-]|offsets=[21.2132/21.2132/315,21.2132/-21.2132/225,-12.6785/-27.1892/155,-21.2132/21.2132/45]|notes=[the asked spot failed (a building stands 6.0 m from a knight's spot (0, 6)); moved 15 m northeast ; portal 3 (225 deg, 30 m): a building on its path to the knights; moved to 205 deg, 30 m]
inset0: ok=True|why=|skipped=0|obst=3|portals=[40@30<45@30>M,145@30<135@30>M,230@30<225@30>M,315@30<315@30>-]|offsets=[19.2836/22.9813/320,17.2073/-24.5746/215,-22.9813/-19.2836/130,-21.2132/21.2132/45]|notes=[portal 1 (45 deg, 30 m): a rock on its path to the knights; moved to 40 deg, 30 m ; portal 2 (135 deg, 30 m): a tree 1.0 m away; moved to 145 deg, 30 m ; portal 3 (225 deg, 30 m): a tree on its path to the knights; moved to 230 deg, 30 m]
inset2: ok=True|why=|skipped=0|obst=3|portals=[40@30<45@30>M,145@30<135@30>M,230@32<225@30>M,315@30<315@30>-]|offsets=[19.2836/22.9813/320,17.2073/-24.5746/215,-24.5134/-20.5692/130,-21.2132/21.2132/45]|notes=[portal 1 (45 deg, 30 m): a rock on its path to the knights; moved to 40 deg, 30 m ; portal 2 (135 deg, 30 m): a tree 1.0 m away; moved to 145 deg, 30 m ; portal 3 (225 deg, 30 m): a tree on its path to the knights; moved to 230 deg, 32 m]
inset6: ok=True|why=|skipped=0|obst=3|portals=[45@28<45@30>M,145@30<135@30>M,230@36<225@30>M,315@30<315@30>-]|offsets=[19.799/19.799/315,17.2073/-24.5746/215,-27.5776/-23.1404/130,-21.2132/21.2132/45]|notes=[portal 1 (45 deg, 30 m): a rock on its path to the knights; moved to 45 deg, 28 m ; portal 2 (135 deg, 30 m): a tree 1.0 m away; moved to 145 deg, 30 m ; portal 3 (225 deg, 30 m): a tree on its path to the knights; moved to 230 deg, 36 m]
inset12: ok=True|why=|skipped=0|obst=3|portals=[45@30<45@30>-,135@34<135@30>M,225@22<225@30>M,315@30<315@30>-]|offsets=[21.2132/21.2132/315,24.0416/-24.0416/225,-15.5563/-15.5563/135,-21.2132/21.2132/45]|notes=[portal 2 (135 deg, 30 m): a tree 1.0 m away; moved to 135 deg, 34 m ; portal 3 (225 deg, 30 m): a tree on its path to the knights; moved to 225 deg, 22 m]
shiftTight: ok=True|why=|skipped=0|obst=18|portals=[45@28<45@30>M,135@32<135@30>M,225@26<225@30>M,320@28<315@30>M]|offsets=[19.799/19.799/315,22.6274/-22.6274/225,-18.3848/-18.3848/135,-17.9981/21.4492/40]|notes=[portal 1 (45 deg, 30 m): a tree 3.2 m away; moved to 45 deg, 28 m ; portal 2 (135 deg, 30 m): a tree 4.2 m away; moved to 135 deg, 32 m ; portal 3 (225 deg, 30 m): a rock 3.2 m away; moved to 225 deg, 26 m ; portal 4 (315 deg, 30 m): a rock 4.2 m away; moved to 320 deg, 28 m]
shiftTightTree: ok=True|why=|skipped=0|obst=1|portals=[55@30<45@30>M,135@30<135@30>-,225@30<225@30>-,315@30<315@30>-]|offsets=[24.5746/17.2073/305,21.2132/-21.2132/225,-21.2132/-21.2132/135,-21.2132/21.2132/45]|notes=[portal 1 (45 deg, 30 m): a tree 0.0 m away; moved to 55 deg, 30 m]
shiftWideDegOnly: ok=True|why=|skipped=0|obst=18|portals=[55@30<45@30>M,100@30<105@30>M,160@30<165@30>M,255@30<225@30>M,295@30<285@30>M,340@30<345@30>M]|offsets=[24.5746/17.2073/305,29.5442/-5.2094/260,10.2606/-28.1908/200,-28.9778/-7.7646/105,-27.1892/12.6785/65,-10.2606/28.1908/20]|notes=[portal 1 (45 deg, 30 m): a tree 3.2 m away; moved to 55 deg, 30 m ; portal 2 (105 deg, 30 m): a rock 3.2 m away; moved to 100 deg, 30 m ; portal 3 (165 deg, 30 m): a tree 3.2 m away; moved to 160 deg, 30 m ; portal 4 (225 deg, 30 m): a rock 3.2 m away; moved to 255 deg, 30 m ; portal 5 (285 deg, 30 m): a tree 3.2 m away; moved to 295 deg, 30 m ; portal 6 (345 deg, 30 m): a rock 3.2 m away; moved to 340 deg, 30 m]
shiftNone: ok=False|why=only 0 of 4 portals have a clear path to the knights (at least 2 needed)|skipped=4|obst=18|portals=[]|offsets=[]|notes=[portal 1 (45 deg, 30 m): a tree 3.2 m away, and no clear spot within 0 deg or 0 m; skipped ; portal 2 (135 deg, 30 m): a tree 4.2 m away, and no clear spot within 0 deg or 0 m; skipped ; portal 3 (225 deg, 30 m): a rock 3.2 m away, and no clear spot within 0 deg or 0 m; skipped ; portal 4 (315 deg, 30 m): a rock 4.2 m away, and no clear spot within 0 deg or 0 m; skipped]
count0: ok=True|why=|skipped=0|obst=0|portals=[45@30<45@30>-]|offsets=[21.2132/21.2132/315]|notes=[]
countNegative: ok=True|why=|skipped=0|obst=0|portals=[45@30<45@30>-]|offsets=[21.2132/21.2132/315]|notes=[]
searchNullPortals: ok=True at=1007.0711,2007.0711 why= :: ok=True|why=|skipped=0|obst=1|portals=[]|offsets=[]|notes=[the asked spot failed (a building stands 6.0 m from a knight's spot (0, 6)); moved 10 m northeast]
searchNullPortalsOpen: ok=True at=1000,2000 why= :: ok=True|why=|skipped=0|obst=0|portals=[]|offsets=[]|notes=[]
noRoom: ok=False|why=only 0 of 3 portals have a clear path to the knights (at least 2 needed)|skipped=3|obst=0|portals=[]|offsets=[]|notes=[portal 1 (45 deg, 10 m): no room, and no clear spot within 30 deg or 2 m; skipped ; portal 2 (165 deg, 10 m): no room, and no clear spot within 30 deg or 2 m; skipped ; portal 3 (285 deg, 10 m): no room, and no clear spot within 30 deg or 2 m; skipped]
tooDense: ok=True|why=|skipped=0|obst=0|portals=[0@30<0@30>-,45@30<45@30>-,90@30<90@30>-,135@30<135@30>-,180@30<180@30>-,225@30<225@30>-,270@30<270@30>-,315@30<315@30>-]|offsets=[0/30/-0,21.2132/21.2132/315,30/0/270,21.2132/-21.2132/225,0/-30/180,-21.2132/-21.2132/135,-30/-0/90,-21.2132/21.2132/45]|notes=[]
tooDense16: ok=True|why=|skipped=8|obst=0|portals=[0@30<0@30>-,45@30<45@30>-,90@30<90@30>-,135@30<135@30>-,180@30<180@30>-,225@30<225@30>-,270@30<270@30>-,315@30<315@30>-]|offsets=[0/30/-0,21.2132/21.2132/315,30/0/270,21.2132/-21.2132/225,0/-30/180,-21.2132/-21.2132/135,-30/-0/90,-21.2132/21.2132/45]|notes=[portal 2 (23 deg, 30 m): no room, and no clear spot within 0 deg or 0 m; skipped ; portal 4 (68 deg, 30 m): no room, and no clear spot within 0 deg or 0 m; skipped ; portal 6 (113 deg, 30 m): no room, and no clear spot within 0 deg or 0 m; skipped ; portal 8 (158 deg, 30 m): no room, and no clear spot within 0 deg or 0 m; skipped ; portal 10 (203 deg, 30 m): no room, and no clear spot within 0 deg or 0 m; skipped ; portal 12 (248 deg, 30 m): no room, and no clear spot within 0 deg or 0 m; skipped ; portal 14 (293 deg, 30 m): no room, and no clear spot within 0 deg or 0 m; skipped ; portal 16 (338 deg, 30 m): no room, and no clear spot within 0 deg or 0 m; skipped]
""";
    }
}
