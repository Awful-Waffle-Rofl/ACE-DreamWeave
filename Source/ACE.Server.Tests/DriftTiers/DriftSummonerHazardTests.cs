using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

using ACE.Server.DriftTiers;
using ACE.Server.HazardMechanics;
using ACE.Server.Tests.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>
    /// The Curator driver (Drift difficulty step 9): DriftSummoner's hazard pass over a fake environment, a fake clock and a fake
    /// hazard port. Launches only for an engaged set with its boss standing, from the STANDING adds (random room points once none stands); stops on boss down, set
    /// gone and dial off; reads pct and interval at each launch; and is wired into TickLive as its own isolated pass.
    /// </summary>
    [TestClass]
    public class DriftSummonerHazardTests
    {
        private sealed class Member
        {
            public bool Dead;
            public bool Destroyed;
            public DateTime? LastHit;
            public Vector2? Point;
        }

        private sealed class Port : IDriftHazardPort
        {
            public readonly List<(HazardRegion Region, string Kind, HazardArgs Args, DriftHazardHost Host, int Id)> Started = new List<(HazardRegion, string, HazardArgs, DriftHazardHost, int)>();
            public readonly List<int> Stopped = new List<int>();
            private int next;

            /// <summary>Runs inside Start, after the run exists: a teardown landing mid-launch.</summary>
            public Action OnStart;

            public int Start(HazardRegion region, string kind, HazardArgs args, IHazardHost host, out string error)
            {
                error = null;
                Started.Add((region, kind, args, (DriftHazardHost)host, ++next));
                OnStart?.Invoke();
                return next;
            }

            public void Stop(int runId, string reason) => Stopped.Add(runId);

            /// <summary>The last run ends by itself (cycles=1 finished).</summary>
            public void EndLast() => Started[^1].Host.Ended(Started[^1].Id);
        }

        private DateTime now;
        private bool master;
        private DriftTierDials dials;
        private Port port;
        private DriftSummoner summoner;
        private List<Member> set;

        private static readonly Vector2[] TurretPoints = { new Vector2(30, -118), new Vector2(49, -98), new Vector2(10, -101), new Vector2(30, -81) };

        [TestInitialize]
        public void Setup()
        {
            now = new DateTime(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);
            dials = DriftTierDials.Defaults with { HazardPct = 0.25, HazardIntervalSeconds = 20 };
            port = new Port();
            master = true;
            summoner = new DriftSummoner(new DriftSummonerEnvironment
            {
                Now = () => now,
                Enabled = () => master,
                MemberDestroyed = h => h is not Member m || m.Destroyed,
                MemberDead = h => h is not Member m || m.Dead || m.Destroyed,
                LastDamagedAt = h => (h as Member)?.LastHit,
                MemberPoint = h => (h as Member)?.Point,
                Dials = _ => dials,
                HazardPort = port,
                HazardRng = new Random(1204),
            });
        }

        private static DriftSummonerSiteMatch Match(bool withHazard = true)
        {
            var site = new DriftTierSummonerSiteDef
            {
                SiteId = "sanctum",
                Position = new ACE.Server.ThreadDungeons.Defs.DungeonSpawnPointDef { Cell = 0x59540141, X = 28, Y = -100, Z = -42 },
                BossWcid = 1, BossLevel = 500, AddWcid = 2, AddCount = 4, AddLevel = 475,
                TetherRadius = 30, TtlSeconds = 900, RearmSeconds = 300, IdleDespawnSeconds = 120, AddsLingerSeconds = 60,
                AddPositions = TurretPoints.Select(p => new ACE.Server.ThreadDungeons.Defs.DungeonSpawnPointDef { Cell = 0x59540141, X = p.X, Y = p.Y, Z = -42 }).ToList(),
                Hazard = withHazard
                    ? new DriftSiteHazardDef
                    {
                        Kind = "wisps", Element = "lightning", From = "adds", PerOrigin = 1,
                        Area = new DriftHazardAreaDef { MinX = 5, MaxX = 55, MinY = -122, MaxY = -77, GroundZ = -42, CeilingZ = -30, BandBelow = 0.5f, BandAbove = 10 },
                    }
                    : null,
            };

            var tier = new DriftTierDef { Id = "curator", Enabled = true, MinPlayerTargetLevel = 250, SummonerSites = new List<DriftTierSummonerSiteDef> { site } };
            return new DriftSummonerSiteMatch(tier, site, 0);
        }

        private void Summon(DriftSummonerSiteMatch m)
        {
            Assert.AreEqual(DriftSummonDecision.Summon, summoner.TryReserve(m, summoner.PlanFor(m), out _, out var ticket));
            set = new List<Member> { new Member() };
            set.AddRange(TurretPoints.Select(p => new Member { Point = p }));
            Assert.IsTrue(summoner.Complete(m.Tier.Id, m.Site.SiteId, ticket, set.Cast<object>().ToList()));
        }

        /// <summary>One set pass then one hazard pass at <paramref name="seconds"/> later, as TickLive runs them.</summary>
        private void Advance(double seconds)
        {
            now = now.AddSeconds(seconds);
            summoner.TickAt(now);
            summoner.ApplyHazards(summoner.TickHazardsAt(now));
        }

        private void Engage() => set[0].LastHit = now.AddSeconds(1);

        [TestMethod]
        public void An_unengaged_set_never_launches_and_an_engaged_one_launches_one_interval_later_from_all_four_turrets()
        {
            Summon(Match());

            Advance(30);
            Assert.AreEqual(0, port.Started.Count, "nobody has hit the set yet");

            Engage();
            Advance(1);
            Assert.AreEqual(0, port.Started.Count, "the first launch waits one interval after the set is engaged");

            Advance(19);
            Assert.AreEqual(0, port.Started.Count);

            Advance(1);
            Assert.AreEqual(1, port.Started.Count);

            var (region, kind, args, host, _) = port.Started[0];

            Assert.AreEqual(HazardMechanicRegistry.Wisps, kind);
            Assert.AreEqual(0x5954, region.Landblock);
            Assert.AreEqual(4, args.GetInt("n", 0, 0, 99));
            Assert.AreEqual("30/-118,49/-98,10/-101,30/-81", args.GetString("origins"));
            Assert.AreEqual(0.25, args.GetDouble("pct", -1, -1, 9), "the pct dial, read at the launch");
            Assert.AreEqual(250, host.MinPlayerLevel, "the tier's level gate");
            Assert.IsTrue(host.PlayerFacing);
        }

        [TestMethod]
        public void Killing_turrets_1_and_2_launches_from_the_other_two_at_full_strength_and_all_dead_keeps_storming()
        {
            Summon(Match());
            Engage();
            Advance(1);
            Advance(20);
            Assert.AreEqual(1, port.Started.Count);

            set[1].Dead = true;
            set[2].Dead = true;
            port.EndLast();
            dials = dials with { HazardPct = 0.4, HazardIntervalSeconds = 30 };

            Advance(20);
            Assert.AreEqual(2, port.Started.Count, "the next launch, after the interval read at the previous launch (20 s)");
            Assert.AreEqual("10/-101,30/-81", port.Started[1].Args.GetString("origins"));
            Assert.AreEqual(4, port.Started[1].Args.GetInt("n", 0, 0, 99), "constant strength: perOrigin x ALL four adds, dealt round-robin over the two standing");
            Assert.AreEqual(2, WispSettings.From(port.Started[1].Args).Origins.Count);
            Assert.AreEqual(0.4, port.Started[1].Args.GetDouble("pct", -1, -1, 9), "pct read at each launch");

            port.EndLast();
            Advance(29);
            Assert.AreEqual(2, port.Started.Count, "the interval read at THAT launch is 30 s");
            Advance(1);
            Assert.AreEqual(3, port.Started.Count);

            set[3].Dead = true;
            set[4].Dead = true;
            port.EndLast();
            Advance(60);
            Assert.AreEqual(4, port.Started.Count, "every Warden down: the storm goes on (owner 2026-12-04), from random points");

            var args = port.Started[3].Args;
            var origins = WispSettings.From(args).Origins;

            Assert.AreEqual(4, args.GetInt("n", 0, 0, 99), "perOrigin x ALL the adds");
            Assert.AreEqual(4, origins.Count);
            Assert.IsTrue(origins.All(o => port.Started[3].Region.Contains(o.X, o.Y)), "every random origin is inside the site's area");
            Assert.IsFalse(origins.Select(o => (o.X, o.Y)).Intersect(TurretPoints.Select(p => (p.X, p.Y))).Any(), "not the dead Wardens' points");
        }

        [TestMethod]
        public void The_fallback_origins_come_from_the_injected_rng_and_follow_perOrigin()
        {
            var m = Match();
            m.Site.Hazard.PerOrigin = 3;
            Summon(m);
            foreach (var w in set.Skip(1))
                w.Dead = true;

            Engage();
            Advance(1);
            Advance(20);

            Assert.AreEqual(1, port.Started.Count);
            var args = port.Started[0].Args;
            var expected = DriftHazardRules.FallbackOrigins(port.Started[0].Region, 12, new Random(1204));

            Assert.AreEqual(12, args.GetInt("n", 0, 0, 99), "perOrigin 3 x 4 adds");
            CollectionAssert.AreEqual(expected.ToArray(), WispSettings.From(args).Origins.ToArray());
            Assert.AreEqual(0.25, args.GetDouble("pct", -1, -1, 9));
        }

        [TestMethod]
        public void Boss_standing_but_every_Warden_dead_still_needs_engaged_dial_on_and_the_interval()
        {
            Summon(Match());
            foreach (var w in set.Skip(1))
                w.Dead = true;

            Advance(60);
            Assert.AreEqual(0, port.Started.Count, "not engaged");

            Engage();
            dials = dials with { HazardsEnabled = false };
            Advance(60);
            Assert.AreEqual(0, port.Started.Count, "dial off");

            dials = dials with { HazardsEnabled = true };
            Advance(1);
            Assert.AreEqual(0, port.Started.Count, "the interval is counted from the engaged pass, not before it");
            Advance(20);
            Assert.AreEqual(1, port.Started.Count);
            Advance(60);
            Assert.AreEqual(1, port.Started.Count, "a live run blocks the next one");

            port.EndLast();
            set[0].Dead = true;
            Advance(60);
            Assert.AreEqual(1, port.Started.Count, "boss dead: the storm stops");
        }

        [TestMethod]
        public void The_shipped_curator_hands_the_port_twelve_wisps_at_every_standing_count_with_the_bias_key_and_keeps_storming_when_every_Warden_is_dead()
        {
            var shipped = DriftTierStore.ParseFile("curator.json", PooledLootSourceText.ReadRaw("Content/drift-tiers/curator.json"), out var diag);
            Assert.IsNotNull(shipped, diag);

            var m = Match();
            m.Site.Hazard = shipped.SummonerSites[0].Hazard;
            Summon(m);
            Engage();
            Advance(1);
            Advance(20);

            void AssertStorm(HazardArgs args, HazardRegion region, int n, int origins, string what)
            {
                var merged = HazardArgs.Merge(args, HazardArgs.Parse(HazardDefaults.Wisps));
                var s = WispSettings.From(merged);

                Assert.IsNull(WispRules.Validate(region, merged, merged.GetString("pattern")), what + ": the mechanic accepts it");
                Assert.AreEqual(n, s.Count, what + " n");
                Assert.AreEqual(origins, s.Origins.Count, what + " origins");
                Assert.AreEqual(3, s.Cycles, what + " cycles");
                Assert.AreEqual(0.5, s.ScatterBias, 1e-9, what + ": the scatter_bias key reaches the mechanic");
                Assert.AreEqual("scatter", merged.GetString("pattern"), what);
            }

            AssertStorm(port.Started[0].Args, port.Started[0].Region, 12, 4, "four Wardens");
            Assert.AreEqual("30/-118,49/-98,10/-101,30/-81", port.Started[0].Args.GetString("origins"));

            // two Wardens die: CONSTANT strength, the same 12 wisps dealt round-robin over the two survivors' points
            set[1].Dead = true;
            set[2].Dead = true;
            port.EndLast();
            Advance(20);
            AssertStorm(port.Started[1].Args, port.Started[1].Region, 12, 2, "two Wardens");
            Assert.AreEqual("10/-101,30/-81", port.Started[1].Args.GetString("origins"));

            // one survivor alone raises all twelve
            set[3].Dead = true;
            port.EndLast();
            Advance(20);
            AssertStorm(port.Started[2].Args, port.Started[2].Region, 12, 1, "one Warden");
            Assert.AreEqual("30/-81", port.Started[2].Args.GetString("origins"));

            // the last one dies: random room points, one per wisp, none of them a Warden's point
            set[4].Dead = true;
            port.EndLast();
            Advance(20);
            Assert.AreEqual(4, port.Started.Count, "the storm goes on with no Warden standing");
            AssertStorm(port.Started[3].Args, port.Started[3].Region, 12, 12, "no Warden");

            var rect = port.Started[3].Region;
            Assert.IsTrue(WispSettings.From(port.Started[3].Args).Origins.All(o => rect.Contains(o.X, o.Y) && rect.DistanceToEdge(o.X, o.Y) >= 2f - 1e-4f));

            // and the boss's death still ends it
            set[0].Dead = true;
            Advance(1);
            CollectionAssert.AreEqual(new[] { 4 }, port.Stopped.Skip(port.Stopped.Count - 1).ToArray());
        }

        [TestMethod]
        public void A_live_run_blocks_the_next_launch()
        {
            Summon(Match());
            Engage();
            Advance(1);
            Advance(20);
            Advance(60);
            Assert.AreEqual(1, port.Started.Count, "the first run never ended: no second launch over it");
        }

        [TestMethod]
        public void Boss_down_stops_the_live_run()
        {
            Summon(Match());
            Engage();
            Advance(1);
            Advance(20);

            set[0].Dead = true;
            Advance(1);

            CollectionAssert.AreEqual(new[] { 1 }, port.Stopped);
            Advance(60);
            Assert.AreEqual(1, port.Started.Count, "no launch after the boss is down");
        }

        [TestMethod]
        public void Dial_off_stops_the_live_run_and_on_again_resumes()
        {
            Summon(Match());
            Engage();
            Advance(1);
            Advance(20);

            dials = dials with { HazardsEnabled = false };
            Advance(1);
            CollectionAssert.AreEqual(new[] { 1 }, port.Stopped, "off stops within one tick");

            port.Started[0].Host.Ended(1);
            Advance(60);
            Assert.AreEqual(1, port.Started.Count, "nothing launches while off");

            dials = dials with { HazardsEnabled = true };
            Advance(1);
            Assert.AreEqual(2, port.Started.Count, "on again: the interval has long elapsed");
        }

        [TestMethod]
        public void The_set_gone_stops_the_live_run()
        {
            var m = Match();
            Summon(m);
            Engage();
            Advance(1);
            Advance(20);

            summoner.Reset(m.Tier.Id, m.Site.SiteId);
            Advance(1);

            CollectionAssert.AreEqual(new[] { 1 }, port.Stopped);
            Assert.AreEqual(0, summoner.HazardRuns().Count);
        }

        [TestMethod]
        public void The_master_switch_off_mid_run_leaves_the_hazards_to_the_dial()
        {
            Summon(Match());
            Engage();
            Advance(1);
            Advance(20);
            Assert.AreEqual(1, port.Started.Count);

            master = false;
            port.EndLast();
            Advance(20);

            Assert.AreEqual(0, port.Stopped.Count, "drift_tiers_enabled off stops no running set's hazards");
            Assert.AreEqual(2, port.Started.Count, "a standing set keeps launching while its dial is on: it finishes normally");

            dials = dials with { HazardsEnabled = false };
            Advance(1);
            CollectionAssert.AreEqual(new[] { 2 }, port.Stopped, "the tier's dial is the only hazard gate");
        }

        [TestMethod]
        public void A_reset_landing_during_the_launch_stops_the_run_it_started()
        {
            var m = Match();
            Summon(m);
            Engage();
            Advance(1);

            DriftHazardHost host = null;
            port.OnStart = () =>
            {
                host = port.Started[^1].Host;
                summoner.Reset(m.Tier.Id, m.Site.SiteId);
            };

            Advance(20);

            Assert.AreEqual(1, port.Started.Count);
            CollectionAssert.AreEqual(new[] { 1 }, port.Stopped, "stopped in the same pass, not left for the next one");
            Assert.AreEqual(0, host.LiveCount);
        }

        [TestMethod]
        public void A_warden_pulled_outside_the_area_is_left_out_and_the_other_three_launch()
        {
            Summon(Match());
            set[1].Point = new Vector2(100, -118);
            Engage();
            Advance(1);
            Advance(20);

            Assert.AreEqual(1, port.Started.Count, "one origin outside the area does not refuse the whole run");
            Assert.AreEqual("49/-98,10/-101,30/-81", port.Started[0].Args.GetString("origins"));
            Assert.AreEqual(4, port.Started[0].Args.GetInt("n", 0, 0, 99), "n stays perOrigin x 4 adds; the three Wardens inside the area are the origins");
            Assert.AreEqual(3, WispSettings.From(port.Started[0].Args).Origins.Count);

            foreach (var w in set.Skip(2))
                w.Point = new Vector2(100, -118);

            port.EndLast();
            Advance(20);
            Assert.AreEqual(2, port.Started.Count, "every Warden outside the area counts as none standing there: the random fallback launches");
            Assert.AreEqual(4, port.Started[1].Args.GetInt("n", 0, 0, 99));
        }

        [TestMethod]
        public void A_site_without_a_hazard_block_never_launches()
        {
            Summon(Match(withHazard: false));
            Engage();
            Advance(1);
            Advance(60);
            Assert.AreEqual(0, port.Started.Count);
        }

        [TestMethod]
        public void TickLive_runs_the_hazard_pass_isolated_and_the_live_environment_wires_the_port_and_points()
        {
            var src = PooledLootSourceText.Read("Source/ACE.Server/DriftTiers/DriftSummoner.cs");
            var tickLive = PooledLootSourceText.MethodBody(src, "public static void TickLive()");

            StringAssert.Contains(tickLive, "DriftTierManager.RunIsolated(\"summoner hazard tick\", () => Live.TickHazards());");
            StringAssert.Contains(src, "HazardPort = LiveDriftHazardPort.Instance,");
            StringAssert.Contains(src, "MemberPoint = h => h is WorldObject wo && !wo.IsDestroyed && wo.Location != null ? new Vector2(wo.Location.PositionX, wo.Location.PositionY) : null,");
        }
    }
}
