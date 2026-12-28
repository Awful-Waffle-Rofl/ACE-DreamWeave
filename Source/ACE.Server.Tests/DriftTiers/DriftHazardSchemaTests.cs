using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

using ACE.Server.DriftTiers;
using ACE.Server.WorldEvents;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>
    /// The two hazard blocks of a tier file (Drift difficulty step 7): summonerSites[].hazard (wisps from the standing adds, random room points once none stands) through
    /// the store's lint, and defense.finaleHazard (balls from the portals) through DriftDefenseSchema. Every refusal, the shared
    /// host-owned key list, and that an absent block loads as null.
    /// </summary>
    [TestClass]
    public class DriftHazardSchemaTests
    {
        // ---- summonerSites[].hazard ---------------------------------------------------------------------------------------

        /// <summary>The test tier with two addPositions (inside x 0..20, y 0..20) and a valid wisps hazard on its site.</summary>
        private static JsonObject WithSiteHazard()
        {
            var o = DriftTierTestData.Good();
            var site = o["summonerSites"][0].AsObject();

            site["addPositions"] = JsonNode.Parse(@"[ { ""cell"": 13305008, ""x"": 5, ""y"": 5, ""z"": 3 }, { ""cell"": 13305008, ""x"": 15, ""y"": 15, ""z"": 3 } ]");
            site["hazard"] = JsonNode.Parse(@"{ ""kind"": ""wisps"", ""element"": ""lightning"", ""from"": ""adds"", ""perOrigin"": 2,
                ""area"": { ""minX"": 0, ""maxX"": 20, ""minY"": 0, ""maxY"": 20, ""groundZ"": 3, ""ceilingZ"": 12, ""bandBelow"": 0.5, ""bandAbove"": 8 },
                ""args"": { ""cycles"": ""1"" } }");
            return o;
        }

        private static JsonObject Hazard(JsonObject o) => o["summonerSites"][0]["hazard"].AsObject();

        private static DriftTierDef Load(JsonObject o, out string d) => DriftTierStore.ParseFile("testtier.json", o.ToJsonString(), out d);

        private static void SiteRefused(JsonObject o, string field)
        {
            Assert.IsNull(Load(o, out var d), "should be refused for " + field);
            StringAssert.Contains(d, DriftTierStore.BadField);
            StringAssert.Contains(d, field);
        }

        [TestMethod]
        public void A_site_hazard_loads_with_every_field()
        {
            var tier = Load(WithSiteHazard(), out var d);

            Assert.IsNotNull(tier, d);

            var h = tier.SummonerSites[0].Hazard;

            Assert.AreEqual("wisps", h.Kind);
            Assert.AreEqual(WorldEventHazardElement.Lightning, h.ElementValue);
            Assert.AreEqual(2, h.PerOrigin);
            Assert.AreEqual(12f, h.Area.CeilingZ);
            Assert.AreEqual("1", h.Args["cycles"]);
        }

        [TestMethod]
        public void A_site_without_a_hazard_reads_null()
        {
            var tier = Load(DriftTierTestData.Good(), out var d);

            Assert.IsNotNull(tier, d);
            Assert.IsNull(tier.SummonerSites[0].Hazard);
        }

        [TestMethod]
        public void Site_hazard_refusals()
        {
            var o = WithSiteHazard(); Hazard(o)["kind"] = "balls"; SiteRefused(o, "summonerSites[0].hazard.kind");
            o = WithSiteHazard(); Hazard(o)["element"] = "plasma"; SiteRefused(o, "summonerSites[0].hazard.element");
            o = WithSiteHazard(); Hazard(o)["from"] = "boss"; SiteRefused(o, "summonerSites[0].hazard.from");
            o = WithSiteHazard(); o["summonerSites"][0].AsObject().Remove("addPositions"); SiteRefused(o, "needs the site's addPositions");
            o = WithSiteHazard(); Hazard(o)["perOrigin"] = 0; SiteRefused(o, "perOrigin 0");
            o = WithSiteHazard(); Hazard(o)["perOrigin"] = 5; SiteRefused(o, "perOrigin 5");
            o = WithSiteHazard(); Hazard(o).Remove("area"); SiteRefused(o, "hazard.area is required");
            o = WithSiteHazard(); Hazard(o)["area"]["minX"] = 30; SiteRefused(o, "minX < maxX");
            o = WithSiteHazard(); Hazard(o)["area"]["ceilingZ"] = 2; SiteRefused(o, "ceilingZ 2 must be above groundZ 3");
            o = WithSiteHazard(); Hazard(o)["area"]["bandAbove"] = 0; SiteRefused(o, "band");
            o = WithSiteHazard(); Hazard(o)["area"]["maxX"] = 10; SiteRefused(o, "does not contain addPositions[1]");
            o = WithSiteHazard(); Hazard(o)["args"]["cycles"] = "1 n=4"; SiteRefused(o, "without spaces or '='");
        }

        [TestMethod]
        public void Site_hazard_refuses_every_host_owned_key()
        {
            foreach (var key in DriftHazardSchema.HostOwnedKeys)
            {
                var o = WithSiteHazard();
                Hazard(o)["args"][key] = "1";
                SiteRefused(o, $"hazard.args.{key} is set by the host");
            }
        }

        [TestMethod]
        public void The_host_owned_keys_are_exactly_the_plans_twelve()
        {
            CollectionAssert.AreEquivalent(
                new[] { "pct", "damage_type", "hit_verb", "wisp_wcid", "ball_wcid", "script", "mark_script", "marker_script", "origins", "n", "cx", "cy" },
                DriftHazardSchema.HostOwnedKeys.ToArray());
            Assert.IsTrue(DriftHazardSchema.HostOwnedKeys.Contains("PCT"), "case-insensitive, as HazardArgs is");
        }

        // ---- defense.finaleHazard -----------------------------------------------------------------------------------------

        private static JsonObject DefenseWithFinaleHazard()
        {
            var d = (JsonObject)DriftTierTestData.Good()["defense"].DeepClone();
            d["finaleHazard"] = JsonNode.Parse(@"{ ""kind"": ""balls"", ""element"": ""fire"", ""from"": ""portals"", ""radius"": 75, ""halfHeight"": 15, ""args"": { ""pattern"": ""fan"" } }");
            return d;
        }

        private static DriftDefenseDef ParseDefense(JsonNode o, out string refusal)
            => DriftDefenseSchema.Parse(JsonDocument.Parse(o.ToJsonString()).RootElement, true, out refusal);

        private static void DefenseRefused(JsonObject o, string field)
        {
            Assert.IsNull(ParseDefense(o, out var r), "should be refused for " + field);
            StringAssert.Contains(r, field);
        }

        [TestMethod]
        public void A_finale_hazard_loads_and_an_absent_one_reads_null()
        {
            var d = ParseDefense(DefenseWithFinaleHazard(), out var r);

            Assert.IsNotNull(d, r);
            Assert.AreEqual(WorldEventHazardElement.Fire, d.FinaleHazard.ElementValue);
            Assert.AreEqual(75.0, d.FinaleHazard.Radius);
            Assert.AreEqual(15.0, d.FinaleHazard.HalfHeight);

            Assert.IsNull(ParseDefense(DriftTierTestData.Good()["defense"], out r).FinaleHazard, r);
        }

        [TestMethod]
        public void Finale_hazard_refusals()
        {
            JsonObject H(JsonObject d) => d["finaleHazard"].AsObject();

            var o = DefenseWithFinaleHazard(); H(o)["kind"] = "wisps"; DefenseRefused(o, "finaleHazard.kind");
            o = DefenseWithFinaleHazard(); H(o)["element"] = "void"; DefenseRefused(o, "finaleHazard.element");
            o = DefenseWithFinaleHazard(); H(o)["from"] = "knight"; DefenseRefused(o, "finaleHazard.from");
            o = DefenseWithFinaleHazard(); H(o)["radius"] = 91; DefenseRefused(o, "finaleHazard.radius 91");
            o = DefenseWithFinaleHazard(); H(o)["radius"] = 0; DefenseRefused(o, "finaleHazard.radius 0");
            o = DefenseWithFinaleHazard(); H(o)["halfHeight"] = 0; DefenseRefused(o, "finaleHazard.halfHeight");
            o = DefenseWithFinaleHazard(); H(o)["args"]["pattern"] = "row"; DefenseRefused(o, "finaleHazard.args.pattern 'row'");

            o = DefenseWithFinaleHazard(); H(o)["args"]["pattern"] = "ring-out";
            Assert.IsNotNull(ParseDefense(o, out var r), r);

            foreach (var key in DriftHazardSchema.HostOwnedKeys)
            {
                o = DefenseWithFinaleHazard();
                H(o)["args"][key] = "1";
                DefenseRefused(o, $"finaleHazard.args.{key} is set by the host");
            }
        }
    }
}
