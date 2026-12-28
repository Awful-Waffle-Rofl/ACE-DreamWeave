using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Server.WebChargen;

namespace ACE.Server.Tests
{
    /// <summary>
    /// The preset validator against a hand-built rules object: no dat, no PropertyManager, no database.
    /// Every reject case mutates ONE field of a preset that is accepted unchanged (the positive control),
    /// so a reject can only come from the mutation.
    /// </summary>
    [TestClass]
    public class ChargenPresetValidatorTests
    {
        private static ChargenPresetLoadResult Load(params JsonObject[] presets) => ChargenPresetValidator.Load(ChargenTestRules.File(presets), ChargenTestRules.Make());

        private static void AssertRejected(JsonObject preset, string reasonFragment)
        {
            var result = Load(preset);

            Assert.IsNull(result.FileError, result.FileError);
            Assert.AreEqual(0, result.Accepted.Count, "a bad preset must not reach the catalog");
            Assert.AreEqual(1, result.Rejected.Count);
            StringAssert.Contains(result.Rejected[0].Reason, reasonFragment);
        }

        private static JsonObject Mutate(Action<JsonObject> edit)
        {
            var preset = ChargenTestRules.GoodPreset();
            edit(preset);
            return preset;
        }

        [TestMethod]
        public void GoodPreset_IsAccepted_AndEchoedFaithfully()
        {
            var result = Load(ChargenTestRules.GoodPreset());

            Assert.AreEqual(0, result.Rejected.Count, string.Join("; ", result.Rejected.Select(r => r.Reason)));
            Assert.AreEqual(1, result.Accepted.Count);

            var p = result.Accepted[0];
            Assert.AreEqual("good", p.Id);
            Assert.AreEqual("art/good", p.ArtKey);
            Assert.AreEqual(5, p.Order);
            CollectionAssert.AreEqual(new[] { 1 }, p.Heritages);
            CollectionAssert.AreEqual(new[] { 1, 2 }, p.Genders);
            Assert.AreEqual(3, p.TemplateOption);
            Assert.AreEqual(330, p.Attributes.Total);
            CollectionAssert.AreEqual(new[] { 6, 14 }, p.Skills.Specialized);
            CollectionAssert.AreEqual(new[] { 7, 22 }, p.Skills.Trained);
            Assert.AreEqual("add_trained", p.Editable.Skills);
            Assert.AreEqual(0, p.StartArea);
        }

        [TestMethod]
        public void StartArea_Choose_IsAccepted()
        {
            var result = Load(Mutate(p => p["start_area"] = "choose"));

            Assert.AreEqual(1, result.Accepted.Count);
            Assert.AreEqual("choose", result.Accepted[0].StartArea);
        }

        [TestMethod]
        public void Overspent_Attributes_AreRejected()
        {
            // 100+100+100+100+100+100 = 600 against 330; every value is in 10-100, so only the total is wrong
            AssertRejected(Mutate(p => p["attributes"] = JsonNode.Parse("""{ "strength": 100, "endurance": 100, "coordination": 100, "quickness": 100, "focus": 100, "self": 100 }""")), "attributes total 600");
        }

        [TestMethod]
        public void AttributeAtExactCredits_IsAccepted_OneOverIsRejected()
        {
            // 330 is the Aluvian pool; 331 must fail through PlayerFactory.ValidateAttributeCredits
            var exact = Mutate(p => p["attributes"] = JsonNode.Parse("""{ "strength": 100, "endurance": 90, "coordination": 60, "quickness": 40, "focus": 20, "self": 20 }"""));
            Assert.AreEqual(1, Load(exact).Accepted.Count);

            AssertRejected(Mutate(p => p["attributes"] = JsonNode.Parse("""{ "strength": 100, "endurance": 90, "coordination": 60, "quickness": 40, "focus": 21, "self": 20 }""")), "attributes total 331");
        }

        [TestMethod]
        public void AttributeOutOfBounds_IsRejected()
        {
            AssertRejected(Mutate(p => p["attributes"]["self"] = 9), "outside 10-100");
            AssertRejected(Mutate(p => p["attributes"]["self"] = 101), "outside 10-100");
            AssertRejected(Mutate(p => p["attributes"]["self"] = -5), "outside 10-100");
        }

        [TestMethod]
        public void Overspent_Skills_AreRejected()
        {
            // the good preset costs 28 on heritage 1 (6 specialized 10+10, 14 specialized 0+2, 7 trained 6, 22 trained 0)
            var rules = ChargenTestRules.Make();
            rules.Heritages[0].SkillCredits = 25;

            var result = ChargenPresetValidator.Load(ChargenTestRules.File(ChargenTestRules.GoodPreset()), rules);

            Assert.AreEqual(0, result.Accepted.Count);
            StringAssert.Contains(result.Rejected[0].Reason, "skills cost 28 credits against 25");
        }

        [TestMethod]
        public void SkillCosts_UseTheHeritageSpecificCost()
        {
            // raising skill 6's upgrade cost on the heritage to 30 makes the same preset cost 10+30 + 2 + 6 = 48
            var rules = ChargenTestRules.Make();
            rules.Heritages[0].SkillCredits = 47;
            rules.Heritages[0].SkillCosts.Single(c => c.Skill == 6).Specialize = 30;

            var result = ChargenPresetValidator.Load(ChargenTestRules.File(ChargenTestRules.GoodPreset()), rules);

            Assert.AreEqual(0, result.Accepted.Count);
            StringAssert.Contains(result.Rejected[0].Reason, "skills cost 48 credits against 47");
        }

        [TestMethod]
        public void SkillCreditsAtExactPool_AreAccepted()
        {
            var rules = ChargenTestRules.Make();
            rules.Heritages[0].SkillCredits = 28;

            Assert.AreEqual(1, ChargenPresetValidator.Load(ChargenTestRules.File(ChargenTestRules.GoodPreset()), rules).Accepted.Count);

            rules.Heritages[0].SkillCredits = 27;

            Assert.AreEqual(0, ChargenPresetValidator.Load(ChargenTestRules.File(ChargenTestRules.GoodPreset()), rules).Accepted.Count);
        }

        [TestMethod]
        public void Preset_IsHeldToTheTightestHeritageItAllows()
        {
            // heritage 12 has 60 attribute credits: a 330-credit build is fine for 1 and an overspend for 12
            AssertRejected(Mutate(p => { p["heritages"] = JsonNode.Parse("[1, 12]"); p["template_option"] = 0; }), "heritage 12 (Olthoi)");
        }

        [TestMethod]
        public void UntrainableSkill_IsRejected()
        {
            AssertRejected(Mutate(p => p["skills"]["trained"] = JsonNode.Parse("[7, 3]")), "skill 3 (Skill 3) cannot be trained");
        }

        [TestMethod]
        public void UnspecializableSkill_IsRejectedAsSpecialized_AcceptedAsTrained()
        {
            AssertRejected(Mutate(p => p["skills"]["specialized"] = JsonNode.Parse("[6, 40]")), "skill 40 (Skill 40) cannot be specialized");

            Assert.AreEqual(1, Load(Mutate(p => p["skills"]["trained"] = JsonNode.Parse("[7, 40]"))).Accepted.Count);
        }

        [TestMethod]
        public void SkillIndexOutOfRange_IsRejected()
        {
            AssertRejected(Mutate(p => p["skills"]["trained"] = JsonNode.Parse("[55]")), "outside the skill index space");
            AssertRejected(Mutate(p => p["skills"]["trained"] = JsonNode.Parse("[-1]")), "outside the skill index space");
        }

        [TestMethod]
        public void SkillListedTwice_IsRejected()
        {
            AssertRejected(Mutate(p => p["skills"]["trained"] = JsonNode.Parse("[6, 7]")), "listed twice");
            AssertRejected(Mutate(p => p["skills"]["trained"] = JsonNode.Parse("[7, 7]")), "listed twice");
        }

        [TestMethod]
        public void UnknownHeritageGenderTemplateAndStartArea_AreRejected()
        {
            AssertRejected(Mutate(p => p["heritages"] = JsonNode.Parse("[99]")), "unknown heritage 99");
            AssertRejected(Mutate(p => p["genders"] = JsonNode.Parse("[3]")), "has no gender 3");
            AssertRejected(Mutate(p => p["template_option"] = 7), "template_option 7");
            AssertRejected(Mutate(p => p["template_option"] = -1), "template_option -1");
            AssertRejected(Mutate(p => p["start_area"] = 2), "start_area 2");
            AssertRejected(Mutate(p => p["start_area"] = "anywhere"), "start_area");
        }

        [TestMethod]
        public void StartArea_MustBeOfferedByEveryAllowedHeritage_ChooseAlwaysPasses()
        {
            // heritage 12 offers only area 1; heritage 1 offers 0 and 1
            var rules = ChargenTestRules.Make();
            rules.Heritages[1].PrimaryStartAreas = new System.Collections.Generic.List<int> { 1 };
            rules.Heritages[1].SecondaryStartAreas = new System.Collections.Generic.List<int>();

            JsonObject Both(object startArea) => Mutate(p =>
            {
                p["heritages"] = JsonNode.Parse("[1, 12]");
                p["template_option"] = 0;
                p["attributes"] = JsonNode.Parse("""{ "strength": 10, "endurance": 10, "coordination": 10, "quickness": 10, "focus": 10, "self": 10 }""");
                p["start_area"] = JsonValue.Create(startArea);
            });

            var rejected = ChargenPresetValidator.Load(ChargenTestRules.File(Both(0)), rules);
            Assert.AreEqual(0, rejected.Accepted.Count);
            StringAssert.Contains(rejected.Rejected[0].Reason, "start_area 0 is not offered to heritage 12 (Olthoi)");

            Assert.AreEqual(1, ChargenPresetValidator.Load(ChargenTestRules.File(Both(1)), rules).Accepted.Count, "area 1 is offered by both");
            Assert.AreEqual(1, ChargenPresetValidator.Load(ChargenTestRules.File(Both("choose")), rules).Accepted.Count);

            // the same area-0 preset is fine when only heritage 1 is allowed
            Assert.AreEqual(1, ChargenPresetValidator.Load(ChargenTestRules.File(ChargenTestRules.GoodPreset()), rules).Accepted.Count);
        }

        [TestMethod]
        public void StartArea_OfferedAsSecondary_IsAccepted()
        {
            var rules = ChargenTestRules.Make();
            rules.Heritages[0].PrimaryStartAreas = new System.Collections.Generic.List<int> { 0 };
            rules.Heritages[0].SecondaryStartAreas = new System.Collections.Generic.List<int> { 1 };

            var preset = ChargenTestRules.GoodPreset();
            preset["start_area"] = 1;

            Assert.AreEqual(1, ChargenPresetValidator.Load(ChargenTestRules.File(preset.DeepClone().AsObject()), rules).Accepted.Count);

            rules.Heritages[0].SecondaryStartAreas = new System.Collections.Generic.List<int>();

            Assert.AreEqual(0, ChargenPresetValidator.Load(ChargenTestRules.File(preset), rules).Accepted.Count);
        }

        [TestMethod]
        public void EmptyOrDuplicatedLists_AreRejected()
        {
            AssertRejected(Mutate(p => p["heritages"] = JsonNode.Parse("[]")), "\"heritages\" is empty");
            AssertRejected(Mutate(p => p["genders"] = JsonNode.Parse("[]")), "\"genders\" is empty");
            AssertRejected(Mutate(p => p["heritages"] = JsonNode.Parse("[1, 1]")), "lists a heritage twice");
        }

        [TestMethod]
        public void MalformedPreset_IsRejected_NamingTheField()
        {
            AssertRejected(Mutate(p => p.Remove("attributes")), "\"attributes\" must be an object");
            AssertRejected(Mutate(p => p.Remove("art_key")), "art_key");
            AssertRejected(Mutate(p => p["order"] = "first"), "\"order\" must be an integer");
            AssertRejected(Mutate(p => p["order"] = 1.5), "\"order\" must be an integer");
            AssertRejected(Mutate(p => p["attributes"]["focus"] = "high"), "focus");
            AssertRejected(Mutate(p => p["editable"]["skills"] = "everything"), "none");
            AssertRejected(Mutate(p => p["editable"].AsObject().Remove("appearance")), "appearance");
            AssertRejected(Mutate(p => p["id"] = "Bad Id"), "\"id\"");
            AssertRejected(Mutate(p => p["art_key"] = "../escape"), "art_key");
            AssertRejected(Mutate(p => p["name"] = ""), "\"name\"");
            AssertRejected(Mutate(p => p.Remove("start_area")), "start_area");
        }

        [TestMethod]
        public void UnknownKeys_AreRejected_SoATypoCannotHideAField()
        {
            AssertRejected(Mutate(p => p["artkey"] = "x"), "unknown preset key \"artkey\"");
            AssertRejected(Mutate(p => p["skills"]["expert"] = JsonNode.Parse("[1]")), "unknown skills key");
            AssertRejected(Mutate(p => p["attributes"]["luck"] = 10), "unknown attributes key");
        }

        [TestMethod]
        public void BadPreset_DoesNotTakeTheGoodOneWithIt_AndDuplicateIdsKeepTheFirst()
        {
            var bad = Mutate(p => { p["id"] = "bad"; p["template_option"] = 99; });
            var dup = Mutate(p => p["name"] = "Second Good");

            var result = Load(bad, ChargenTestRules.GoodPreset(), dup);

            Assert.AreEqual(1, result.Accepted.Count);
            Assert.AreEqual("Good", result.Accepted[0].Name);
            CollectionAssert.AreEqual(new[] { "bad", "good" }, result.Rejected.Select(r => r.Id).ToArray());
            StringAssert.Contains(result.Rejected[1].Reason, "duplicate preset id");
        }

        [TestMethod]
        public void Accepted_AreSortedByOrderThenId()
        {
            var result = Load(
                Mutate(p => { p["id"] = "c"; p["order"] = 2; }),
                Mutate(p => { p["id"] = "b"; p["order"] = 1; }),
                Mutate(p => { p["id"] = "a"; p["order"] = 2; }));

            CollectionAssert.AreEqual(new[] { "b", "a", "c" }, result.Accepted.Select(p => p.Id).ToArray());
        }

        [TestMethod]
        public void MalformedFile_IsAFileError_NotAnException()
        {
            var rules = ChargenTestRules.Make();

            foreach (var text in new[] { "", "{ not json", "[]", "{\"presets\": {}}", "{\"v\": 2, \"presets\": []}", "{\"presets\": [], \"stray\": 1}", "{\"presets\": [], }" })
            {
                var result = ChargenPresetValidator.Load(text, rules);

                Assert.IsNotNull(result.FileError, "file text: " + text);
                Assert.AreEqual(0, result.Accepted.Count);
            }
        }

        [TestMethod]
        public void NonObjectPresetEntry_IsRejected_NotFatal()
        {
            var result = ChargenPresetValidator.Load("{\"presets\": [42, null, " + ChargenTestRules.GoodPreset().ToJsonString() + "]}", ChargenTestRules.Make());

            Assert.IsNull(result.FileError);
            Assert.AreEqual(1, result.Accepted.Count);
            Assert.AreEqual(2, result.Rejected.Count);
            Assert.AreEqual("presets[0]", result.Rejected[0].Id);
        }

        [TestMethod]
        public void DocKey_IsIgnored_AndAnEmptyPresetListIsFine()
        {
            var result = ChargenPresetValidator.Load("{\"_doc\": [\"notes\"], \"v\": 1, \"presets\": []}", ChargenTestRules.Make());

            Assert.IsNull(result.FileError);
            Assert.AreEqual(0, result.Accepted.Count);
            Assert.AreEqual(0, result.Rejected.Count);
        }
    }
}
