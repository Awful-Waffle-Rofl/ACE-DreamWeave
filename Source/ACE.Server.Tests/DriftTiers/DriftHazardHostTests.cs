using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

using ACE.Entity.Enum;
using ACE.Server.DriftTiers;
using ACE.Server.HazardMechanics;
using ACE.Server.WorldEvents;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>
    /// The Drift hazard host and its pure rules (Drift difficulty step 8). The element wiring is pinned at the CONSUMER: a real
    /// HazardRun built from the args the rules produce resolves its damage type (Electric for the Curator's lightning wisps, Fire for
    /// the Summoning's fire balls) and its level gate (the host's 250). Also: only standing adds are origins, pct is the value handed
    /// in and no file arg overrides a host-owned key, and the host's run bookkeeping across stop and early ends.
    /// </summary>
    [TestClass]
    public class DriftHazardHostTests
    {
        private static DriftSiteHazardDef SiteHazard(string element = "lightning", int perOrigin = 1, Dictionary<string, string> args = null) => new DriftSiteHazardDef
        {
            Kind = "wisps", Element = element, From = "adds", PerOrigin = perOrigin, Args = args,
            Area = new DriftHazardAreaDef { MinX = 0, MaxX = 40, MinY = -40, MaxY = 0, GroundZ = -42, CeilingZ = -30, BandBelow = 0.5f, BandAbove = 10 },
        };

        private static DriftFinaleHazardDef FinaleHazard(string element = "fire", Dictionary<string, string> args = null) => new DriftFinaleHazardDef
        {
            Kind = "balls", Element = element, From = "portals", Radius = 75, HalfHeight = 15, Args = args,
        };

        private static readonly DriftHazardOrigin[] FourTurrets =
        {
            new DriftHazardOrigin(true, 10, -30), new DriftHazardOrigin(false, 30, -30), new DriftHazardOrigin(true, 30, -10), new DriftHazardOrigin(false, 10, -10),
        };

        private static HazardRun Run(string kind, HazardRegion region, HazardArgs args, IHazardHost host)
        {
            Assert.IsTrue(HazardMechanicRegistry.TryCreate(kind, out var mechanic));
            return new HazardRun(1, kind, null, region, args, 1, host, mechanic, null, DateTime.UtcNow);
        }

        [TestMethod]
        public void Curator_lightning_wisps_resolve_Electric_and_the_host_gate_at_the_consumer()
        {
            var h = SiteHazard();
            var host = new DriftHazardHost("curator", 250);
            var args = DriftHazardRules.WispArgs(h, DriftHazardRules.StandingOrigins(FourTurrets), 0.2);
            var run = Run(HazardMechanicRegistry.Wisps, DriftHazardRules.SiteRegion(h, "drift-curator", 0x5954, 0), args, host);

            Assert.AreEqual(DamageType.Electric, run.Context.DamageType);
            Assert.AreEqual(250, run.Context.MinPlayerLevel, "the run gates at the host's level");
            Assert.IsTrue(host.PlayerFacing);

            var v = WorldEventHazardElements.For(WorldEventHazardElement.Lightning);
            Assert.AreEqual((int)v.WispWcid, args.GetInt("wisp_wcid", 0, 0, int.MaxValue));
            Assert.AreEqual("jolts", args.GetString(HazardDefaults.HitVerbKey));
        }

        [TestMethod]
        public void Summoning_fire_balls_resolve_Fire_and_the_fire_ball_at_the_consumer()
        {
            var h = FinaleHazard();
            var region = DriftHazardRules.FinaleRegion(h, "drift-summoning", 0x7F7F, 0, new Vector3(96, 96, 10));
            var args = DriftHazardRules.BallArgs(h, new Vector2(121, 139.3f), 0.2);
            var run = Run(HazardMechanicRegistry.Balls, region, args, new DriftHazardHost("summoning", 250));

            Assert.AreEqual(DamageType.Fire, run.Context.DamageType);
            Assert.AreEqual(250, run.Context.MinPlayerLevel);
            Assert.AreEqual(1006966, args.GetInt("ball_wcid", 0, 0, int.MaxValue), "the fire ball");
            Assert.AreEqual("sears", args.GetString(HazardDefaults.HitVerbKey));

            // and a frost block resolves Cold: the element really comes from the block
            Assert.AreEqual(DamageType.Cold, Run(HazardMechanicRegistry.Balls, region, DriftHazardRules.BallArgs(FinaleHazard("frost"), new Vector2(121, 139.3f), 0.2), null).Context.DamageType);
        }

        [TestMethod]
        public void Only_standing_adds_are_origins_and_n_is_perOrigin_times_them()
        {
            var args = DriftHazardRules.WispArgs(SiteHazard(perOrigin: 3), DriftHazardRules.StandingOrigins(FourTurrets), 0.2);

            Assert.AreEqual("10/-30,30/-10", args.GetString("origins"));
            Assert.AreEqual(6, args.GetInt("n", 0, 0, 99), "without addCount: perOrigin x the origins handed in");

            var parsed = WispSettings.From(args).Origins;
            CollectionAssert.AreEqual(new[] { new Vector2(10, -30), new Vector2(30, -10) }, parsed.ToArray(), "the mechanic reads them back exactly");

            Assert.IsNull(DriftHazardRules.WispArgs(SiteHazard(), DriftHazardRules.StandingOrigins(FourTurrets.Select(o => o with { Standing = false })), 0.2),
                "every Warden down and no fallback point handed in: nothing to launch from");
        }

        [TestMethod]
        public void With_no_Warden_standing_the_storm_goes_on_from_the_fallback_points_and_n_is_perOrigin_times_ALL_the_adds()
        {
            var h = SiteHazard(perOrigin: 3);
            var region = DriftHazardRules.SiteRegion(h, "drift-curator", 0x5954, 0);
            var none = DriftHazardRules.StandingOrigins(FourTurrets.Select(o => o with { Standing = false }));
            var fallback = DriftHazardRules.FallbackOrigins(region, h.PerOrigin * FourTurrets.Length, new Random(99));

            Assert.AreEqual(12, fallback.Count);
            Assert.IsTrue(fallback.All(p => region.Contains(p.X, p.Y) && region.DistanceToEdge(p.X, p.Y) >= HazardDefaults.EdgeInset - 1e-4), "inside the area and the edge inset");

            var args = DriftHazardRules.WispArgs(h, none, 0.2, fallback, FourTurrets.Length);

            Assert.AreEqual(12, args.GetInt("n", 0, 0, 99), "perOrigin x addPositions");
            CollectionAssert.AreEqual(fallback.ToArray(), WispSettings.From(args).Origins.ToArray(), "the mechanic reads the random points back exactly");
            Assert.AreEqual("electric", args.GetString(HazardDefaults.DamageTypeKey).ToLowerInvariant());

            var merged = HazardArgs.Merge(args, HazardArgs.Parse(HazardDefaults.Wisps));
            Assert.IsNull(WispRules.Validate(region, merged, merged.GetString("pattern")), "WispRules accepts the fallback run");

            // standing Wardens win over the fallback: their own points, and n stays perOrigin x ALL the adds (constant strength, dealt round-robin)
            var two = DriftHazardRules.WispArgs(h, DriftHazardRules.StandingOrigins(FourTurrets), 0.2, fallback, FourTurrets.Length);
            Assert.AreEqual("10/-30,30/-10", two.GetString("origins"));
            Assert.AreEqual(12, two.GetInt("n", 0, 0, 99));

            var oneOnly = DriftHazardRules.WispArgs(h, new[] { new Vector2(10, -30) }, 0.2, fallback, FourTurrets.Length);
            Assert.AreEqual(12, oneOnly.GetInt("n", 0, 0, 99), "a lone Warden raises all twelve");
            Assert.AreEqual(1, WispSettings.From(oneOnly).Origins.Count);

            // the mechanic deals them round-robin: wisp i at origin i mod 2
            var spots = WispFormations.SpawnPointsFrom(WispSettings.From(two).Origins, WispSettings.From(two).Count, _ => true);
            Assert.AreEqual(12, spots.Count);
            Assert.AreEqual(new Vector2(10, -30), spots[0]);
            Assert.AreEqual(new Vector2(30, -10), spots[1]);
            Assert.AreEqual(new Vector2(10, -30), spots[10]);
        }

        [TestMethod]
        public void FallbackOrigins_is_reproducible_per_seed_and_spreads_over_the_whole_area()
        {
            var h = SiteHazard();
            var region = DriftHazardRules.SiteRegion(h, "drift-curator", 0x5954, 0);
            var a = DriftHazardRules.FallbackOrigins(region, 40, new Random(5));
            var b = DriftHazardRules.FallbackOrigins(region, 40, new Random(5));

            CollectionAssert.AreEqual(a.ToArray(), b.ToArray());
            CollectionAssert.AreNotEqual(a.ToArray(), DriftHazardRules.FallbackOrigins(region, 40, new Random(6)).ToArray());
            Assert.IsTrue(a.Any(p => p.X < 10) && a.Any(p => p.X > 30) && a.Any(p => p.Y < -30) && a.Any(p => p.Y > -10), "not clustered: every quarter of the 40 x 40 area is hit");
        }

        [TestMethod]
        public void Pct_is_the_value_handed_in_and_host_owned_keys_beat_the_file_args_while_structural_ones_do_not()
        {
            // a file block that slipped past the lint (built in code) still cannot move the host-owned keys
            var file = new Dictionary<string, string> { ["pct"] = "5", ["damage_type"] = "fire", ["n"] = "30", ["cycles"] = "3" };
            var args = DriftHazardRules.WispArgs(SiteHazard(args: file), DriftHazardRules.StandingOrigins(FourTurrets), 0.35);

            Assert.AreEqual(0.35, args.GetDouble(HazardDefaults.PctKey, -1, -1, 10));
            Assert.AreEqual("electric", args.GetString(HazardDefaults.DamageTypeKey).ToLowerInvariant());
            Assert.AreEqual(2, args.GetInt("n", 0, 0, 99));
            Assert.AreEqual(3, args.GetInt("cycles", 0, 0, 99), "a structural key: the file overrides the host default");
            Assert.AreEqual("scatter", args.GetString("pattern"), "the host default stands where the file says nothing");

            var balls = DriftHazardRules.BallArgs(FinaleHazard(args: new Dictionary<string, string> { ["cx"] = "1", ["pattern"] = "ring-out" }), new Vector2(50, 60), 0.0);

            Assert.AreEqual(50.0, balls.GetDouble("cx", 0, -999, 999));
            Assert.AreEqual(60.0, balls.GetDouble("cy", 0, -999, 999));
            Assert.AreEqual(0.0, balls.GetDouble(HazardDefaults.PctKey, -1, -1, 10), "pct 0: visual only");
            Assert.AreEqual("ring-out", balls.GetString("pattern"));
            Assert.AreEqual(1, balls.GetInt("waves", 0, 0, 99));
        }

        [TestMethod]
        public void The_regions_are_the_area_rect_and_the_anchor_arena()
        {
            var site = DriftHazardRules.SiteRegion(SiteHazard(), "drift-curator", 0x5954, 7);

            Assert.IsNull(site.Validate(), "the rect validates");
            Assert.AreEqual(0x5954, site.Landblock);
            Assert.AreEqual(7u, site.Instance);
            Assert.IsTrue(site.Contains(20, -20));
            Assert.IsFalse(site.Contains(41, -20));

            var arena = DriftHazardRules.FinaleRegion(FinaleHazard(), "drift-summoning", 0x7F7F, 0, new Vector3(96, 96, 10));

            Assert.IsTrue(arena.Contains(96 + 74, 96));
            Assert.IsFalse(arena.Contains(96 + 76, 96));
        }

        [TestMethod]
        public void The_host_tracks_its_runs_through_stop_and_an_early_end()
        {
            var host = new DriftHazardHost("curator", 250);
            var port = new FakePort();

            host.TrackRun(port.Start(null, "wisps", HazardArgs.Empty, host, out _));
            host.TrackRun(port.Start(null, "wisps", HazardArgs.Empty, host, out _));
            Assert.AreEqual(2, host.LiveCount);

            host.Ended(1);
            Assert.AreEqual(1, host.LiveCount, "a run that ended leaves the live set");

            // an end that beats the Track: the late Track ignores it
            host.Ended(9);
            host.TrackRun(9);
            Assert.AreEqual(1, host.LiveCount);
            Assert.AreEqual((0, 0), host.Pending);

            Assert.AreEqual(1, host.StopAll(port, "test"));
            CollectionAssert.AreEqual(new[] { 2 }, port.Stopped);
            Assert.AreEqual(0, host.LiveCount);

            host.Ended(2);
            Assert.AreEqual((0, 0), host.Pending, "the stopped run's end is expected, not remembered as early");

            host.TrackRun(0);
            Assert.AreEqual(0, host.LiveCount, "a refused start (id 0) is never tracked");
        }

        [TestMethod]
        public void The_decisions()
        {
            var now = new DateTime(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);

            Assert.IsTrue(DriftHazardRules.SiteShouldLaunch(true, true, true, 0, now, now), "no Warden gate any more: the storm goes on until the boss dies");
            Assert.IsFalse(DriftHazardRules.SiteShouldLaunch(false, true, true, 0, now, now), "boss down");
            Assert.IsFalse(DriftHazardRules.SiteShouldLaunch(true, false, true, 0, now, now), "not engaged");
            Assert.IsFalse(DriftHazardRules.SiteShouldLaunch(true, true, false, 0, now, now), "dial off");
            Assert.IsFalse(DriftHazardRules.SiteShouldLaunch(true, true, true, 1, now, now), "a run is live");
            Assert.IsFalse(DriftHazardRules.SiteShouldLaunch(true, true, true, 0, now, now.AddSeconds(1)), "interval not elapsed");

            Assert.IsFalse(DriftHazardRules.SiteShouldStop(true, true, true));
            Assert.IsTrue(DriftHazardRules.SiteShouldStop(false, true, true));
            Assert.IsTrue(DriftHazardRules.SiteShouldStop(true, false, true));
            Assert.IsTrue(DriftHazardRules.SiteShouldStop(true, true, false));

            Assert.IsTrue(DriftHazardRules.FinaleShouldLaunch(true, true, true, true, 0, now, now));
            Assert.IsFalse(DriftHazardRules.FinaleShouldLaunch(false, true, true, true, 0, now, now), "not the finale");
            Assert.IsFalse(DriftHazardRules.FinaleShouldLaunch(true, false, true, true, 0, now, now), "no finale boss standing");
            Assert.IsFalse(DriftHazardRules.FinaleShouldLaunch(true, true, false, true, 0, now, now), "knight down");
            Assert.IsFalse(DriftHazardRules.FinaleShouldLaunch(true, true, true, false, 0, now, now), "dial off");
            Assert.IsFalse(DriftHazardRules.FinaleShouldLaunch(true, true, true, true, 3, now, now), "runs live");

            Assert.IsTrue(DriftHazardRules.FinaleShouldStop(false, true));
            Assert.IsTrue(DriftHazardRules.FinaleShouldStop(true, false));
            Assert.IsFalse(DriftHazardRules.FinaleShouldStop(true, true));
        }

        internal sealed class FakePort : IDriftHazardPort
        {
            public readonly List<(HazardRegion Region, string Kind, HazardArgs Args)> Started = new List<(HazardRegion, string, HazardArgs)>();
            public readonly List<int> Stopped = new List<int>();
            public string Refuse;
            private int next;

            public int Start(HazardRegion region, string kind, HazardArgs args, IHazardHost host, out string error)
            {
                error = Refuse;

                if (Refuse != null)
                    return 0;

                Started.Add((region, kind, args));
                return ++next;
            }

            public void Stop(int runId, string reason) => Stopped.Add(runId);
        }
    }
}
