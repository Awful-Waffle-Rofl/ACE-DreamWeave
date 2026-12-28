using System;
using System.Linq;
using System.Text.Json;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Server.WebChargen;

namespace ACE.Server.Tests
{
    /// <summary>
    /// The catalog service and its JSON schema (v1) over a hand-built rules object: no dat, no
    /// PropertyManager (the olthoi_play_disabled value is a parameter here, as it is in the route's delegate).
    /// </summary>
    [TestClass]
    public class ChargenCatalogTests
    {
        private static WebClientChargenCatalog Catalog(string presets, out int buildCalls)
        {
            var calls = 0;

            var catalog = new WebClientChargenCatalog(olthoiDisabled =>
            {
                calls++;
                var rules = ChargenTestRules.Make();
                rules.Heritages.Single(h => h.Id == 12).Enabled = !olthoiDisabled;
                return rules;
            }, presets);

            buildCalls = calls;
            return catalog;
        }

        private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement;

        [TestMethod]
        public void Catalog_HasSchemaV1_WithRulesAndPresets()
        {
            var catalog = Catalog(ChargenTestRules.File(ChargenTestRules.GoodPreset()), out _);
            var root = Parse(catalog.GetJson(false));

            Assert.AreEqual(1, root.GetProperty("v").GetInt32());
            Assert.AreEqual(1, root.GetProperty("presets").GetArrayLength());

            var rules = root.GetProperty("rules");
            Assert.AreEqual(10, rules.GetProperty("attribute_min").GetInt32());
            Assert.AreEqual(100, rules.GetProperty("attribute_max").GetInt32());
            Assert.AreEqual(55, rules.GetProperty("skill_slots").GetInt32());
            Assert.AreEqual(55, rules.GetProperty("skills").GetArrayLength());
            Assert.AreEqual(2, rules.GetProperty("start_areas").GetArrayLength());

            var aluvian = rules.GetProperty("heritages")[0];
            Assert.AreEqual(1, aluvian.GetProperty("id").GetInt32());
            Assert.AreEqual("Aluvian", aluvian.GetProperty("name").GetString());
            Assert.AreEqual(330, aluvian.GetProperty("attribute_credits").GetInt32());
            Assert.AreEqual(52, aluvian.GetProperty("skill_credits").GetInt32());
            Assert.AreEqual(7, aluvian.GetProperty("templates").GetArrayLength());
            Assert.AreEqual(3, aluvian.GetProperty("templates")[3].GetProperty("index").GetInt32());
            Assert.AreEqual(7, aluvian.GetProperty("genders")[0].GetProperty("counts").GetProperty("noses").GetInt32());
            Assert.AreEqual(5, aluvian.GetProperty("skill_costs").GetArrayLength());
        }

        [TestMethod]
        public void PresetFields_SerializeUnderTheirSchemaNames()
        {
            var preset = Parse(Catalog(ChargenTestRules.File(ChargenTestRules.GoodPreset()), out _).GetJson(false)).GetProperty("presets")[0];

            var names = preset.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();

            CollectionAssert.AreEqual(
                new[] { "art_key", "attributes", "description", "editable", "genders", "heritages", "id", "name", "order", "skills", "start_area", "template_option" },
                names);

            Assert.AreEqual("art/good", preset.GetProperty("art_key").GetString());
            Assert.AreEqual(JsonValueKind.Number, preset.GetProperty("start_area").ValueKind);
            Assert.AreEqual(100, preset.GetProperty("attributes").GetProperty("strength").GetInt32());
            Assert.AreEqual(6, preset.GetProperty("skills").GetProperty("specialized")[0].GetInt32());
            Assert.AreEqual("add_trained", preset.GetProperty("editable").GetProperty("skills").GetString());
        }

        [TestMethod]
        public void StartAreaChoose_SerializesAsAString()
        {
            var good = ChargenTestRules.GoodPreset();
            good["start_area"] = "choose";

            var preset = Parse(Catalog(ChargenTestRules.File(good), out _).GetJson(false)).GetProperty("presets")[0];

            Assert.AreEqual(JsonValueKind.String, preset.GetProperty("start_area").ValueKind);
            Assert.AreEqual("choose", preset.GetProperty("start_area").GetString());
        }

        [TestMethod]
        public void OlthoiEnabled_FollowsTheFlag_AndEachValueIsBuiltOnceThenServedIdentically()
        {
            var calls = 0;

            var catalog = new WebClientChargenCatalog(disabled =>
            {
                calls++;
                var rules = ChargenTestRules.Make();
                rules.Heritages.Single(h => h.Id == 12).Enabled = !disabled;
                return rules;
            }, null);

            Assert.AreEqual(1, calls, "construction builds the rules once, to validate presets");

            bool Enabled(string json, int id) => Parse(json).GetProperty("rules").GetProperty("heritages").EnumerateArray().Single(h => h.GetProperty("id").GetInt32() == id).GetProperty("enabled").GetBoolean();

            var on = catalog.GetJson(false);
            var off = catalog.GetJson(true);

            Assert.IsTrue(Enabled(on, 12));
            Assert.IsFalse(Enabled(off, 12));
            Assert.IsTrue(Enabled(on, 1) && Enabled(off, 1));

            Assert.AreEqual(2, calls);
            Assert.AreSame(on, catalog.GetJson(false));
            Assert.AreSame(off, catalog.GetJson(true));
            Assert.AreEqual(2, calls, "repeat calls come from the cache");
        }

        [TestMethod]
        public void RejectedPreset_IsLeftOutOfTheServedCatalog()
        {
            var bad = ChargenTestRules.GoodPreset();
            bad["id"] = "bad";
            bad["template_option"] = 99;

            var catalog = Catalog(ChargenTestRules.File(bad, ChargenTestRules.GoodPreset()), out _);

            Assert.AreEqual(1, catalog.LoadResult.Rejected.Count);
            CollectionAssert.AreEqual(new[] { "good" }, Parse(catalog.GetJson(false)).GetProperty("presets").EnumerateArray().Select(p => p.GetProperty("id").GetString()).ToArray());
        }

        [TestMethod]
        public void NoPresetsFile_ServesRulesAndAnEmptyPresetList()
        {
            var root = Parse(Catalog(null, out _).GetJson(false));

            Assert.AreEqual(0, root.GetProperty("presets").GetArrayLength());
            Assert.AreEqual(2, root.GetProperty("rules").GetProperty("heritages").GetArrayLength());
        }

        [TestMethod]
        public void UnusableFile_ServesRulesAndAnEmptyPresetList_WithTheFileError()
        {
            var catalog = Catalog("{ nope", out _);

            Assert.IsNotNull(catalog.LoadResult.FileError);
            Assert.AreEqual(0, Parse(catalog.GetJson(false)).GetProperty("presets").GetArrayLength());
        }

        [TestMethod]
        public void ClothingColorIds_SerializeAsValueListsPerGarmentStyle()
        {
            var male = Parse(Catalog(null, out _).GetJson(false)).GetProperty("rules").GetProperty("heritages")[0].GetProperty("genders")[0];
            var ids = male.GetProperty("clothing_color_ids");

            Assert.IsFalse(male.GetProperty("counts").TryGetProperty("clothing_colors", out _), "the count was replaced by the ids");
            Assert.AreEqual("[[1,2]]", ids.GetProperty("headgear").GetRawText());
            Assert.AreEqual("[[3],[]]", ids.GetProperty("shirts").GetRawText());
            Assert.AreEqual("[]", ids.GetProperty("pants").GetRawText());
            Assert.AreEqual("[[4,5,6]]", ids.GetProperty("footwear").GetRawText());
        }

        [TestMethod]
        public void SkillCostSchema_IsTrainedPlusSpecialize()
        {
            var costs = Parse(Catalog(null, out _).GetJson(false)).GetProperty("rules").GetProperty("heritages")[0].GetProperty("skill_costs");
            var skill14 = costs.EnumerateArray().Single(c => c.GetProperty("skill").GetInt32() == 14);

            Assert.AreEqual(0, skill14.GetProperty("trained").GetInt32());
            Assert.AreEqual(2, skill14.GetProperty("specialize").GetInt32());
        }

        [TestMethod]
        public void EveryJsonKey_IsAKnownSchemaName_SoNoDatBytesCanLeakIn()
        {
            // names and counts only: no icon, palette, setup, texture or RGB key may appear under any object
            var allowed = new System.Collections.Generic.HashSet<string>
            {
                "v", "rules", "presets",
                "attribute_min", "attribute_max", "skill_slots", "heritages", "skills", "start_areas",
                "id", "name", "enabled", "attribute_credits", "skill_credits", "primary_start_areas", "secondary_start_areas", "templates", "genders", "skill_costs",
                "index", "counts", "hair_styles", "hair_colors", "eye_colors", "eyes", "noses", "mouths", "skin_shades", "headgear", "shirts", "pants", "footwear", "clothing_color_ids",
                "trainable", "specializable", "skill", "trained", "specialize",
                "description", "art_key", "order", "template_option", "attributes", "editable", "start_area",
                "strength", "endurance", "coordination", "quickness", "focus", "self", "specialized", "appearance",
            };

            var unknown = new System.Collections.Generic.List<string>();

            void Walk(JsonElement e)
            {
                if (e.ValueKind == JsonValueKind.Object)
                {
                    foreach (var p in e.EnumerateObject())
                    {
                        if (!allowed.Contains(p.Name))
                            unknown.Add(p.Name);

                        Walk(p.Value);
                    }
                }
                else if (e.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in e.EnumerateArray())
                        Walk(item);
                }
            }

            Walk(Parse(Catalog(ChargenTestRules.File(ChargenTestRules.GoodPreset()), out _).GetJson(false)));

            Assert.AreEqual(0, unknown.Count, "unexpected keys: " + string.Join(", ", unknown.Distinct()));
        }
    }
}
