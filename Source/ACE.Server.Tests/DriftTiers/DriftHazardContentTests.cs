using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Numerics;

using ACE.Entity.Enum;
using ACE.Server.DriftTiers;
using ACE.Server.HazardMechanics;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldEvents;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>
    /// The shipped hazard blocks (Drift difficulty step 11): curator.json's site hazard is lightning wisps from the four Wardens over the
    /// measured chamber, summoning.json's finale hazard is fire balls from the portals; and the mechanics' own Validate accepts the
    /// args each driver would hand HazardManager (caller args over the shipped hazard_mech_&lt;kind&gt; default row), on the real
    /// regions, for every number of standing Wardens and for each portal. Dat-free (the geometry is DriftHazardGeometryTests).
    /// </summary>
    [TestClass]
    public class DriftHazardContentTests
    {
        private static DriftTierDef Shipped(string id)
        {
            var tier = DriftTierStore.ParseFile(id + ".json", PooledLootSourceText.ReadRaw($"Content/drift-tiers/{id}.json"), out var d);

            Assert.IsNotNull(tier, d);
            return tier;
        }

        [TestMethod]
        public void Curator_ships_lightning_wisps_from_its_four_Wardens_over_the_measured_chamber()
        {
            var site = Shipped("curator").SummonerSites[0];
            var h = site.Hazard;

            Assert.IsNotNull(h);
            Assert.AreEqual(WorldEventHazardElement.Lightning, h.ElementValue);
            Assert.AreEqual(3, h.PerOrigin, "tuning placeholder: 3 per Warden = 12 wisps at full strength");
            Assert.AreEqual((5f, 55f, -124f, -76f, -42f, -32f), (h.Area.MinX, h.Area.MaxX, h.Area.MinY, h.Area.MaxY, h.Area.GroundZ, h.Area.CeilingZ.Value));
            Assert.IsTrue(site.AddPositions.All(p => h.Area.Contains(p.X, p.Y)));
        }

        [TestMethod]
        public void Summoning_ships_a_fire_fallback_and_balls_from_its_portals_in_a_75_m_arena()
        {
            var h = Shipped("summoning").DefenseDef.FinaleHazard;

            Assert.IsNotNull(h);
            Assert.AreEqual(WorldEventHazardElement.Fire, h.ElementValue);
            Assert.AreEqual(75.0, h.Radius);
            Assert.AreEqual(15.0, h.HalfHeight);
            Assert.AreEqual("fan", h.Args["pattern"]);
        }

        [TestMethod]
        public void WispRules_Validate_accepts_the_curator_run_for_every_standing_count_and_the_all_dead_fallback()
        {
            var tier = Shipped("curator");
            var site = tier.SummonerSites[0];
            var region = DriftHazardRules.SiteRegion(site.Hazard, "drift-curator-sanctum", (ushort)(site.Position.Cell >> 16), 0);
            var points = site.AddPositions.Select(p => new Vector2(p.X, p.Y)).ToList();

            Assert.IsNull(region.Validate(), "the region");

            for (var standing = 1; standing <= points.Count; standing++)
            {
                var args = DriftHazardRules.WispArgs(site.Hazard, points.Take(standing).ToList(), DriftTierTunables.DefaultHazardPct, null, points.Count);
                var merged = HazardArgs.Merge(args, HazardArgs.Parse(HazardDefaults.Wisps));

                Assert.IsNull(WispRules.Validate(region, merged, merged.GetString("pattern")), $"{standing} Warden(s) standing");

                var settings = WispSettings.From(merged);
                Assert.AreEqual(12, settings.Count, "constant strength: perOrigin x all four adds, whatever stands");
                Assert.AreEqual(standing, settings.Origins.Count);
                AssertTheStormsShape(region, merged, settings);
            }

            // no Warden standing: the storm goes on from random points of the area, perOrigin x ALL the adds
            var fallback = DriftHazardRules.FallbackOrigins(region, site.Hazard.PerOrigin * points.Count, new Random(2026));
            var storm = HazardArgs.Merge(DriftHazardRules.WispArgs(site.Hazard, new List<Vector2>(), DriftTierTunables.DefaultHazardPct, fallback, points.Count), HazardArgs.Parse(HazardDefaults.Wisps));

            Assert.IsNull(WispRules.Validate(region, storm, storm.GetString("pattern")), "every Warden dead: the fallback run");
            Assert.AreEqual(12, WispSettings.From(storm).Count);
            Assert.AreEqual(12, WispSettings.From(storm).Origins.Count);
            AssertTheStormsShape(region, storm, WispSettings.From(storm));

            var run = new HazardRun(1, HazardMechanicRegistry.Wisps, null, region,
                HazardArgs.Merge(DriftHazardRules.WispArgs(site.Hazard, points, 0.2), HazardArgs.Parse(HazardDefaults.Wisps)), 1, null, null, null, DateTime.UtcNow);
            Assert.AreEqual(DamageType.Electric, run.Context.DamageType, "the shipped element reaches the run");
        }

        /// <summary>
        /// What the Curator's run hands the mechanic (the merged args, as HazardManager reads them): three scatter cycles with a moderate
        /// player lean, short enough that the default 20 s interval is the pacing dial. Pinned at the consumer (WispSettings), not on the JSON.
        /// </summary>
        private static void AssertTheStormsShape(HazardRegion region, HazardArgs merged, WispSettings settings)
        {
            Assert.AreEqual("scatter", merged.GetString("pattern"), "scatter over the whole area, whatever the origins");
            Assert.AreEqual(3, settings.Cycles, "several cycles per launch");
            Assert.AreEqual(0.5, settings.ScatterBias, 1e-9, "a moderate lean toward players");
            Assert.AreEqual(0.5, settings.Rest, 1e-9);
            Assert.IsTrue(settings.Hold >= settings.EscapeHoldFloor, "the full telegraph");

            var run = settings.Cycles * (settings.Move + settings.Hold + settings.Burst + settings.Rest);

            Assert.IsTrue(run <= WispSettings.MaxRunSeconds, "within the mechanic's cap");
            Assert.IsTrue(run < DriftTierTunables.DefaultHazardIntervalSeconds, $"a {run:0.#} s storm is shorter than the {DriftTierTunables.DefaultHazardIntervalSeconds} s default interval, so the interval still paces it");
            Assert.IsTrue(run > 0.5 * DriftTierTunables.DefaultHazardIntervalSeconds, "and it is most of it: a storm, not a sprinkle");
            Assert.AreEqual(Math.Min(settings.Count, WispRules.ScatterLimit(region, settings)), settings.Count, "scatter_cover leaves room for every wisp");
        }

        [TestMethod]
        public void BallRules_Validate_accepts_the_summoning_run_from_each_portal()
        {
            var tier = Shipped("summoning");
            var def = tier.DefenseDef;
            var anchor = new Vector3(95.9f, 98.9f, 79.75f);   // Tulmada's spot (DriftDefensePortalDatTests), terrain z from the dat
            var region = DriftHazardRules.FinaleRegion(def.FinaleHazard, "drift-summoning-finale", 0x72C9, 0, anchor);

            Assert.IsNull(region.Validate(), "the region");

            foreach (var p in def.Portals)
            {
                var element = DriftHazardRules.PortalElement(def.FinaleHazard, p.HazardElement);

                foreach (var distance in new[] { def.PortalSearchMin, p.Distance, def.PortalSearchMax })
                {
                    var rad = p.BearingDegrees * Math.PI / 180.0;
                    var centre = new Vector2(anchor.X + (float)(distance * Math.Sin(rad)), anchor.Y + (float)(distance * Math.Cos(rad)));
                    var merged = HazardArgs.Merge(DriftHazardRules.BallArgs(def.FinaleHazard, centre, DriftTierTunables.DefaultHazardPct, element), HazardArgs.Parse(HazardDefaults.Balls));

                    Assert.IsNull(BallRules.Validate(region, merged, merged.GetString("pattern")), $"portal at {p.BearingDegrees} degrees, {distance} m");
                    Assert.AreEqual(1, merged.GetInt("waves", 0, 0, 99), "one wave per launch");
                }
            }

            var run = new HazardRun(1, HazardMechanicRegistry.Balls, null, region,
                HazardArgs.Merge(DriftHazardRules.BallArgs(def.FinaleHazard, new Vector2(120f, 120f), 0.2), HazardArgs.Parse(HazardDefaults.Balls)), 1, null, null, null, DateTime.UtcNow);
            Assert.AreEqual(DamageType.Fire, run.Context.DamageType, "the block's fallback element reaches a run");
        }

        [TestMethod]
        public void Summoning_balls_roll_at_6_ms_twice_the_default_and_the_telegraph_is_unchanged()
        {
            var def = Shipped("summoning").DefenseDef;
            var h = def.FinaleHazard;
            var anchor = new Vector3(95.9f, 98.9f, 79.75f);
            var region = DriftHazardRules.FinaleRegion(h, "drift-summoning-finale", 0x72C9, 0, anchor);

            Assert.AreEqual("6", h.Args["speed"], "the shipped arg (owner 2026-12-04: the balls should shoot faster)");

            foreach (var p in def.Portals)
            {
                var centre = new Vector2(anchor.X + (float)(p.Distance * Math.Sin(p.BearingDegrees * Math.PI / 180.0)), anchor.Y + (float)(p.Distance * Math.Cos(p.BearingDegrees * Math.PI / 180.0)));
                var merged = HazardArgs.Merge(DriftHazardRules.BallArgs(h, centre, DriftTierTunables.DefaultHazardPct, DriftHazardRules.PortalElement(h, p.HazardElement)), HazardArgs.Parse(HazardDefaults.Balls));
                var fast = BallRules.Read(merged, merged.GetString("pattern"));

                Assert.AreEqual(6f, fast.Speed, $"portal {p.BearingDegrees}: the run receives 6 m/s, not the default {HazardDefaults.BallsSpeed}");
                Assert.AreEqual(2.0 * HazardDefaults.BallsSpeed, fast.Speed, "twice the default");
                Assert.IsNull(BallRules.Validate(region, merged, merged.GetString("pattern")), $"portal {p.BearingDegrees}: the run still validates at 6 m/s");

                // Control: the same run at the default speed. The fan's lead (the player's time to sidestep) is sized by the assumed
                // escape speed, not the ball speed, so faster balls shorten nothing the player gets to react in.
                var slowArgs = HazardArgs.Merge(HazardArgs.FromTokens(new[] { "speed=3" }), merged);
                var slow = BallRules.Read(slowArgs, slowArgs.GetString("pattern"));

                Assert.AreEqual(3f, slow.Speed, "control: the override takes effect");
                Assert.AreEqual(BallRules.EffectiveLead(region, "fan", slow), BallRules.EffectiveLead(region, "fan", fast), 1e-9, $"portal {p.BearingDegrees}: the effective lead is the same at 3 and 6 m/s");
                Assert.AreEqual(BallRules.LeadFor(region, "fan", slow, 40.0), BallRules.LeadFor(region, "fan", fast, 40.0), 1e-9, "and so is a fan's lead at a real target distance");
            }
        }

        /// <summary>Each finale boss's trim colour (weenie_properties_palette offset 48, length 74), its portal's swirl quad and its balls.</summary>
        private static readonly Dictionary<uint, (uint Trim, uint Quad, string Element)> BossLook = new Dictionary<uint, (uint, uint, string)>
        {
            { 1008768, (0x04001381, 0x010028C0, "frost") },       // Kazyk Ri: cyan trim, blue swirl
            { 1008769, (0x040015F1, 0x01001CED, "fire") },        // Minik Ra: gold trim, yellow swirl
            { 1008770, (0x040015F3, 0x01001BD5, "lightning") },   // Nivinizk: purple trim, purple swirl
        };

        private static string WeenieSql(uint wcid)
        {
            var dir = System.IO.Path.GetDirectoryName(PooledLootSourceText.ReadPath("Content/sql/weenies/1008768 Drifted Kazyk Ri, Rift-Sovereign.sql"));
            var files = System.IO.Directory.GetFiles(dir, wcid + " *.sql");

            Assert.AreEqual(1, files.Length, $"{wcid}: exactly one weenie file");
            return System.IO.File.ReadAllText(files[0]);
        }

        [TestMethod]
        public void Each_portal_matches_the_boss_it_sends_in_swirl_colour_and_ball_element()
        {
            var def = Shipped("summoning").DefenseDef;
            var plan = DriftDefenseRules.PlanFinale(def.Finale, def.Portals.Count, new Random(1));

            Assert.AreEqual(3, def.Portals.Count);

            for (var i = 0; i < def.Portals.Count; i++)
            {
                var boss = plan.Single(s => s.Portal == i && s.Kind == DriftSpawnKind.Boss).Wcid;
                var look = BossLook[boss];
                var portal = def.Portals[i];

                StringAssert.Matches(WeenieSql(boss), new Regex($@"\({boss}, {look.Trim}, 48, 74\)"), $"control: {boss}'s trim palette is the one this table names");
                Assert.AreEqual(look.Element, portal.HazardElement, $"portals[{i}].hazardElement matches boss {boss}");
                StringAssert.Matches(WeenieSql(portal.Wcid), new Regex($@"VALUES \({portal.Wcid}, 0, 0x{look.Quad:X8}\) /\* part 0 ->"), $"portals[{i}] ({portal.Wcid}) part 0 is the swirl matching boss {boss}");
            }
        }
    }
}
