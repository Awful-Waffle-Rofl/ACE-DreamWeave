using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Server.WebChargen;

namespace ACE.Server.Tests
{
    /// <summary>
    /// The shipped Content/json/webclient/chargen-presets.json, checked WITHOUT the dat (the RequiresDatFiles
    /// twin is ChargenCatalogDatTests, which CI skips): the file is ASCII, parses, documents itself, and every
    /// preset validates against a rules object carrying the retail numbers for the skills those presets use.
    /// The retail numbers were read from client_portal.dat through ACE.DatLoader on 2026-11-28 (trained cost /
    /// upgrade cost: 6 10/10, 7 6/4, 14 0/2 (heritage override), 15 0/12, 16 6/6, 21 6/4, 22 0/4, 24 0/4,
    /// 34 16/12, 37 4/4, 44 6/6, 46 4/4, 47 6/6, 48 2/2, 49 2/2 (46 and 49 read 2026-11-30); attribute credits 330, skill credits 52, 7 templates, 5 start
    /// areas); ChargenCatalogDatTests re-derives them from the dat where dats exist.
    /// </summary>
    [TestClass]
    public class ChargenShippedPresetsTests
    {
        internal static string PresetsPath()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);

            while (dir != null)
            {
                var candidate = Path.Combine(dir.FullName, "Content", "json", "webclient", "chargen-presets.json");

                if (File.Exists(candidate))
                    return candidate;

                dir = dir.Parent;
            }

            Assert.Fail($"Could not find Content/json/webclient/chargen-presets.json by walking up from {AppContext.BaseDirectory}.");
            return null;
        }

        private static ChargenRules RetailLikeRules()
        {
            var rules = new ChargenRules { AttributeMin = 10, AttributeMax = 100, SkillSlots = 55 };
            var costs = new Dictionary<int, (int Trained, int Specialize)>
            {
                [6] = (10, 10), [7] = (6, 4), [14] = (0, 2), [15] = (0, 12), [16] = (6, 6), [21] = (6, 4), [22] = (0, 4),
                [24] = (0, 4), [31] = (8, 8), [32] = (8, 8), [33] = (12, 8), [34] = (16, 12), [37] = (4, 4), [41] = (8, 8),
                [43] = (16, 12), [44] = (6, 6), [46] = (4, 4), [47] = (6, 6), [48] = (2, 2), [49] = (2, 2),
            };

            for (var i = 0; i < 55; i++)
                rules.Skills.Add(new ChargenSkill { Id = i, Name = "Skill " + i, Trainable = costs.ContainsKey(i), Specializable = costs.ContainsKey(i) });

            for (var i = 0; i < 5; i++)
                rules.StartAreas.Add(new ChargenStartArea { Index = i, Name = "Area " + i });

            for (var id = 1; id <= 11; id++)
            {
                var heritage = new ChargenHeritage { Id = id, Name = "Heritage " + id, Enabled = true, AttributeCredits = 330, SkillCredits = 52 };
                heritage.PrimaryStartAreas.Add(0);
                heritage.SecondaryStartAreas.AddRange(new[] { 1, 2, 3 });


                for (var t = 0; t < 7; t++)
                    heritage.Templates.Add(new ChargenTemplate { Index = t, Name = "T" + t });

                heritage.Genders.Add(new ChargenGender { Id = 1, Name = "Male" });
                heritage.Genders.Add(new ChargenGender { Id = 2, Name = "Female" });

                foreach (var cost in costs)
                    heritage.SkillCosts.Add(new ChargenSkillCost { Skill = cost.Key, Trained = cost.Value.Trained, Specialize = cost.Value.Specialize });

                rules.Heritages.Add(heritage);
            }

            return rules;
        }

        [TestMethod]
        public void ShippedFile_IsAscii_AndDocumentsItself()
        {
            var bytes = File.ReadAllBytes(PresetsPath());

            Assert.IsFalse(bytes.Any(b => b > 0x7E || (b < 0x20 && b != (byte)'\n' && b != (byte)'\r' && b != (byte)'\t')), "the file must be plain ASCII (content-lint rule 4)");

            using var doc = JsonDocument.Parse(bytes);
            var doc2 = doc.RootElement.GetProperty("_doc").EnumerateArray().Select(l => l.GetString()).ToList();
            var text = string.Join("\n", doc2);

            foreach (var field in new[] { "id", "name", "description", "art_key", "order", "heritages", "genders", "template_option", "attributes", "skills", "editable", "start_area" })
                StringAssert.Contains(text, "  " + field, $"the _doc block must describe \"{field}\"");

            StringAssert.Contains(text, "MUST be sent as Inactive", "the header must tell the creator which skills are sent Inactive");
            StringAssert.Contains(text, "retired skills", "retired skills are non-trainable too");
            StringAssert.Contains(text, "never by name", "heritages are matched by id");
            StringAssert.Contains(text, "clothing colours are VALUES", "the clothing colour contract");
            StringAssert.Contains(text, "ACE.Server.WebChargen.WebClientChargenCatalog", "the namespace the code actually has");
            Assert.IsFalse(text.Contains("ACE.Server.WebClient."), "stale namespace");
        }

        [TestMethod]
        public void ShippedPresets_AllValidate_AgainstRetailNumbers()
        {
            var result = ChargenPresetValidator.Load(File.ReadAllText(PresetsPath()), RetailLikeRules());

            Assert.IsNull(result.FileError);
            Assert.AreEqual(0, result.Rejected.Count, string.Join("; ", result.Rejected.Select(r => r.Id + ": " + r.Reason)));
            CollectionAssert.AreEqual(new[] { "war-mage", "void-mage", "life-mage", "archer", "sword-and-shield", "two-hander", "dual-wield" }, result.Accepted.Select(p => p.Id).ToArray());
        }

        [TestMethod]
        public void ShippedPresets_GoldenSkillTotals()
        {
            // totals computed by hand from the retail costs above, not by the calculator under test
            var expected = new Dictionary<string, int>
            {
                ["war-mage"] = 46, ["void-mage"] = 46, ["life-mage"] = 48, ["archer"] = 46, ["sword-and-shield"] = 50, ["two-hander"] = 50, ["dual-wield"] = 46,
            };

            var rules = RetailLikeRules();
            var result = ChargenPresetValidator.Load(File.ReadAllText(PresetsPath()), rules);

            foreach (var preset in result.Accepted)
            {
                Assert.IsTrue(ChargenSkillCredits.TryTotal(rules, rules.Heritages[0], preset.Skills.Trained, preset.Skills.Specialized, out var total, out var error), error);
                Assert.AreEqual(expected[preset.Id], total, preset.Id);
                Assert.AreEqual(330, preset.Attributes.Total, preset.Id + " spends exactly the attribute pool");
            }
        }
    }
}
