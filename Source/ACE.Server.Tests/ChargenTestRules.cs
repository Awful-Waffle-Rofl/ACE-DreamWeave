using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

using ACE.Server.WebChargen;

namespace ACE.Server.Tests
{
    /// <summary>
    /// A hand-built <see cref="ChargenRules"/> and a known-good preset, shared by the dat-free chargen tests.
    /// Two heritages: 1 (330 attribute / 52 skill credits, 7 templates, two genders) and 12 (60 / 68, ONE
    /// template, like the dat's Olthoi). Skill costs: 6 trains for 10 and upgrades for 10; 14 is the
    /// heritage-override shape (trained 0, upgrade 2); 22 trains for 0 and upgrades for 4; 40 trains for 0 and
    /// cannot be specialized; 7 trains for 6 and upgrades for 4; every other index is not offered.
    /// </summary>
    internal static class ChargenTestRules
    {
        public static ChargenRules Make()
        {
            var rules = new ChargenRules { AttributeMin = 10, AttributeMax = 100, SkillSlots = 55 };

            for (var i = 0; i < 55; i++)
            {
                var offered = i == 6 || i == 7 || i == 14 || i == 22 || i == 40;
                rules.Skills.Add(new ChargenSkill { Id = i, Name = "Skill " + i, Trainable = offered, Specializable = offered && i != 40 });
            }

            rules.StartAreas.Add(new ChargenStartArea { Index = 0, Name = "Holtburg" });
            rules.StartAreas.Add(new ChargenStartArea { Index = 1, Name = "Shoushi" });

            rules.Heritages.Add(Heritage(1, "Aluvian", enabled: true, attribute_credits: 330, skill_credits: 52, templates: 7));
            rules.Heritages.Add(Heritage(12, "Olthoi", enabled: true, attribute_credits: 60, skill_credits: 68, templates: 1));

            return rules;
        }

        private static ChargenHeritage Heritage(int id, string name, bool enabled, int attribute_credits, int skill_credits, int templates)
        {
            var heritage = new ChargenHeritage
            {
                Id = id,
                Name = name,
                Enabled = enabled,
                AttributeCredits = attribute_credits,
                SkillCredits = skill_credits,
                PrimaryStartAreas = new List<int> { 0 },
                SecondaryStartAreas = new List<int> { 1 },
            };

            for (var i = 0; i < templates; i++)
                heritage.Templates.Add(new ChargenTemplate { Index = i, Name = "Template " + i });

            foreach (var gender in new[] { (1, "Male"), (2, "Female") })
                heritage.Genders.Add(new ChargenGender { Id = gender.Item1, Name = gender.Item2, Counts = new ChargenAppearanceCounts { HairStyles = 5, HairColors = 4, EyeColors = 3, Eyes = 6, Noses = 7, Mouths = 8, SkinShades = 9, Headgear = 2, Shirts = 3, Pants = 4, Footwear = 5 }, ClothingColorIds = new ChargenClothingColorIds { Headgear = new List<List<int>> { new List<int> { 1, 2 } }, Shirts = new List<List<int>> { new List<int> { 3 }, new List<int>() }, Pants = new List<List<int>>(), Footwear = new List<List<int>> { new List<int> { 4, 5, 6 } } } });

            heritage.SkillCosts.Add(new ChargenSkillCost { Skill = 6, Trained = 10, Specialize = 10 });
            heritage.SkillCosts.Add(new ChargenSkillCost { Skill = 7, Trained = 6, Specialize = 4 });
            heritage.SkillCosts.Add(new ChargenSkillCost { Skill = 14, Trained = 0, Specialize = 2 });
            heritage.SkillCosts.Add(new ChargenSkillCost { Skill = 22, Trained = 0, Specialize = 4 });
            heritage.SkillCosts.Add(new ChargenSkillCost { Skill = 40, Trained = 0, Specialize = 999 });

            return heritage;
        }

        /// <summary>A preset that validates against <see cref="Make"/>: costs 20 (6 specialized) + 2 (14 specialized) + 6 (7 trained) + 0 (22 trained) = 28 skill credits, 330 attribute credits.</summary>
        public static JsonObject GoodPreset()
        {
            return JsonNode.Parse("""
            {
              "id": "good",
              "name": "Good",
              "description": "A good preset.",
              "art_key": "art/good",
              "order": 5,
              "heritages": [1],
              "genders": [1, 2],
              "template_option": 3,
              "attributes": { "strength": 100, "endurance": 90, "coordination": 60, "quickness": 40, "focus": 20, "self": 20 },
              "skills": { "specialized": [6, 14], "trained": [7, 22] },
              "editable": { "attributes": false, "skills": "add_trained", "appearance": true },
              "start_area": 0
            }
            """).AsObject();
        }

        public static string File(params JsonObject[] presets)
        {
            var array = new JsonArray();

            foreach (var preset in presets)
                array.Add(preset);

            return new JsonObject { ["v"] = 1, ["presets"] = array }.ToJsonString();
        }
    }
}
