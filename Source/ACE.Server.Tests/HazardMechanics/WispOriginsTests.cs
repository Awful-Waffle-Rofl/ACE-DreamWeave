using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

using ACE.Server.HazardMechanics;
using ACE.Server.Tests.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.HazardMechanics
{
    /// <summary>
    /// The wisps' opt-in origins arg (origins=x/y,x/y,...): parsing and Validate's refusals, the round-robin spawn points
    /// (WispFormations.SpawnPointsFrom), the mechanic's branch, and that a run WITHOUT origins spawns exactly where it did: golden
    /// SpawnPoints output computed on this branch, where SpawnPoints is byte-identical to origin/master 1e2c641e5 (git diff shows no removed line in WispFormations.cs), mutation-proven.
    /// </summary>
    [TestClass]
    public class WispOriginsTests
    {
        private static HazardRegion Room() => HazardRegionPresets.Harbinger(0);

        [TestMethod]
        public void Origins_parse_as_landblock_local_points_and_absent_reads_null()
        {
            var s = WispSettings.From(HazardArgs.Parse("origins=10/-20,30.5/-6"));

            CollectionAssert.AreEqual(new[] { new Vector2(10f, -20f), new Vector2(30.5f, -6f) }, s.Origins.ToArray());
            Assert.IsNull(WispSettings.From(HazardArgs.Empty).Origins, "no origins: the region edge, as before");
            Assert.AreSame(s.Origins, s.ForCycle(3).Origins, "a ramped cycle keeps the origins");
        }

        [TestMethod]
        public void Validate_refuses_a_malformed_list_and_an_origin_outside_the_region()
        {
            Assert.IsNull(WispRules.Validate(Room(), HazardArgs.Parse("origins=10/-20,30/-6"), WispRules.Scatter));

            StringAssert.Contains(WispRules.Validate(Room(), HazardArgs.Parse("origins=10;-20"), WispRules.Scatter), "is not a point x/y");
            StringAssert.Contains(WispRules.Validate(Room(), HazardArgs.Parse("origins=10/abc"), WispRules.Scatter), "is not a point x/y");
            StringAssert.Contains(WispRules.Validate(Room(), HazardArgs.Parse("origins=,"), WispRules.Scatter), "names no point");
            StringAssert.Contains(WispRules.Validate(Room(), HazardArgs.Parse("origins=10/-20,90/-6"), WispRules.Scatter), "is outside the region");
        }

        [TestMethod]
        public void SpawnPointsFrom_deals_round_robin_and_skips_a_closed_origin()
        {
            var origins = new[] { new Vector2(1, 1), new Vector2(2, 2), new Vector2(3, 3) };

            CollectionAssert.AreEqual(
                new[] { origins[0], origins[1], origins[2], origins[0], origins[1], origins[2], origins[0] },
                WispFormations.SpawnPointsFrom(origins, 7, _ => true).ToArray());

            CollectionAssert.AreEqual(
                new[] { origins[0], origins[2], origins[0], origins[2] },
                WispFormations.SpawnPointsFrom(origins, 6, p => p != origins[1]).ToArray(), "a closed origin is skipped, not replaced");

            Assert.AreEqual(0, WispFormations.SpawnPointsFrom(new Vector2[0], 4, _ => true).Count);
            Assert.AreEqual(0, WispFormations.SpawnPointsFrom(null, 4, _ => true).Count);
        }

        /// <summary>Golden: WispFormations.SpawnPoints for these exact inputs, whose body is unchanged from origin/master 1e2c641e5 (computed by a probe, pasted here).</summary>
        [TestMethod]
        public void Without_origins_SpawnPoints_is_unchanged_golden_from_origin_master()
        {
            var a = WispFormations.SpawnPoints(Room(), 8, 2f, new Random(42), _ => true);
            var b = WispFormations.SpawnPoints(Room(), 6, 2f, new Random(7), p => p.X < 25f);

            CollectionAssert.AreEqual(new[]
            {
                new Vector2(12.5f, -33f), new Vector2(27.5f, -33f), new Vector2(33f, -27.5f), new Vector2(33f, -12.5f),
                new Vector2(27.5f, -7f), new Vector2(12.5f, -7f), new Vector2(7f, -12.5f), new Vector2(7f, -27.5f),
            }, a.ToArray(), "the edge spread");

            CollectionAssert.AreEqual(new[]
            {
                new Vector2(15f, -33f), new Vector2(16.496613f, -8.8623295f), new Vector2(15.993f, -14.714916f),
                new Vector2(18.4706f, -7.030525f), new Vector2(7f, -7f), new Vector2(7f, -25f),
            }, b.ToArray(), "refused edge points re-drawn from the seeded rng");
        }

        [TestMethod]
        public void The_mechanic_spawns_at_the_origins_only_when_given_and_otherwise_round_the_edge()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/HazardMechanics/WispSquadMechanic.cs"), "public void Start(HazardContext ctx)");

            StringAssert.Contains(body, "var spots = settings.Origins != null");
            StringAssert.Contains(body, "? WispFormations.SpawnPointsFrom(settings.Origins, settings.Count, open)");
            StringAssert.Contains(body, ": WispFormations.SpawnPoints(ctx.Region, settings.Count, ctx.EdgeInset, ctx.Rng, open);");
        }
    }
}
