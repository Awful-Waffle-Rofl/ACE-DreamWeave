using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.DatLoader.Entity;
using ACE.DatLoader.FileTypes;
using ACE.Entity.Enum;
using ACE.Server.Factories;
using ACE.Server.WebChargen;

namespace ACE.Server.Tests
{
    /// <summary>
    /// The dat-derived pieces of the catalog, without a dat: SkillBase and SkillCG instances are made through
    /// their own Unpack from a hand-written byte stream (their setters are private), so the cost precedence
    /// (PlayerFactory.ResolveSkillCosts, shared with PlayerFactory.Create's skill loop) and the trainable /
    /// specializable flags run against the real parsing code. The same precedence is pinned against the real dat,
    /// with values taken from the loop's pre-extraction code, by ChargenCatalogDatTests.
    /// </summary>
    [TestClass]
    public class ChargenRulesBuilderTests
    {
        private static void WritePString(BinaryWriter w, string text)
        {
            w.Write((ushort)text.Length);
            w.Write(Encoding.ASCII.GetBytes(text));

            while (w.BaseStream.Position % 4 != 0)
                w.Write((byte)0);
        }

        /// <summary>A SkillBase as client_portal.dat lays it out (SkillBase.Unpack): total cost INCLUDES the trained cost.</summary>
        private static SkillBase Skill(string name, int trainedCost, int specializedCost, uint chargenUse = 1)
        {
            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms);

            WritePString(w, "");
            WritePString(w, name);
            w.Write(0u);                // icon
            w.Write(trainedCost);
            w.Write(specializedCost);
            w.Write(1u);                // category
            w.Write(chargenUse);
            w.Write(1u);                // min level

            for (var i = 0; i < 6; i++)
                w.Write(0u);            // formula

            w.Write(0d); w.Write(0d); w.Write(0d);
            w.Flush();

            ms.Position = 0;
            var skill = new SkillBase();
            skill.Unpack(new BinaryReader(ms));
            return skill;
        }

        private static SkillCG Override(uint skill, int normalCost, int primaryCost)
        {
            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms);

            w.Write(skill);
            w.Write(normalCost);
            w.Write(primaryCost);
            w.Flush();

            ms.Position = 0;
            var cg = new SkillCG();
            cg.Unpack(new BinaryReader(ms));
            return cg;
        }

        private static SkillTable Table(params (uint Id, SkillBase Skill)[] skills)
        {
            var table = new SkillTable();

            foreach (var (id, skill) in skills)
                table.SkillBaseHash[id] = skill;

            return table;
        }

        [TestMethod]
        public void Fixture_RoundTripsThroughTheRealUnpack()
        {
            var skill = Skill("Arcane Lore", 4, 6);

            Assert.AreEqual("Arcane Lore", skill.Name);
            Assert.AreEqual(4, skill.TrainedCost);
            Assert.AreEqual(6, skill.SpecializedCost);
            Assert.AreEqual(2, skill.UpgradeCostFromTrainedToSpecialized);
            Assert.AreEqual(1u, skill.ChargenUse);

            var cg = Override(14, 0, 2);
            Assert.AreEqual(14u, cg.SkillNum);
            Assert.AreEqual(0, cg.NormalCost);
            Assert.AreEqual(2, cg.PrimaryCost);
        }

        [TestMethod]
        public void ResolveSkillCosts_HeritageOverrideWinsOverTheTable()
        {
            var (trained, specialize) = PlayerFactory.ResolveSkillCosts(Skill("Arcane Lore", 4, 6), new[] { Override(14, 0, 5) }, 14);

            Assert.AreEqual(0, trained, "NormalCost replaces the table's trained cost");
            Assert.AreEqual(5, specialize, "PrimaryCost replaces the table's UPGRADE cost, not its total");
        }

        [TestMethod]
        public void ResolveSkillCosts_FallsBackToTheTable_WhenNoOverrideNamesTheSkill()
        {
            var table = Skill("War Magic", 16, 28);

            Assert.AreEqual((16, 12), PlayerFactory.ResolveSkillCosts(table, Array.Empty<SkillCG>(), 34));
            Assert.AreEqual((16, 12), PlayerFactory.ResolveSkillCosts(table, new[] { Override(14, 0, 2) }, 34), "an override for another skill must not apply");
        }

        [TestMethod]
        public void ResolveSkillCosts_FirstMatchingOverrideWins()
        {
            var (trained, specialize) = PlayerFactory.ResolveSkillCosts(Skill("X", 4, 6), new[] { Override(14, 1, 2), Override(14, 3, 4) }, 14);

            Assert.AreEqual((1, 2), (trained, specialize));
        }

        [TestMethod]
        public void BuildSkill_ChargenUseZero_IsNotTrainable_EvenWithCosts()
        {
            // the AddRetiredSkills shape: in the table, ChargenUse 0
            var built = ChargenRulesBuilder.BuildSkill(Table((1, Skill("", 4, 8, chargenUse: 0))), 1);

            Assert.IsFalse(built.Trainable);
            Assert.IsFalse(built.Specializable);
        }

        [TestMethod]
        public void BuildSkill_AbsentFromTheTable_IsNotTrainable_AndGetsTheEnumName()
        {
            var built = ChargenRulesBuilder.BuildSkill(Table(), (int)Skill_WarMagic);

            Assert.IsFalse(built.Trainable);
            Assert.AreEqual(((Skill)Skill_WarMagic).ToSentence(), built.Name);
        }

        private const int Skill_WarMagic = (int)ACE.Entity.Enum.Skill.WarMagic;

        [TestMethod]
        public void BuildSkill_UpgradeCost999_IsTrainableButNotSpecializable()
        {
            // Salvaging / the tinkering skills: the dat's 999 upgrade marks "cannot specialize at creation"
            var built = ChargenRulesBuilder.BuildSkill(Table((40, Skill("Salvaging", 0, 999))), 40);

            Assert.IsTrue(built.Trainable);
            Assert.IsFalse(built.Specializable);
            Assert.AreEqual("Salvaging", built.Name);
        }

        [TestMethod]
        public void BuildSkill_Specializable_IsDerivedFromTheTableUpgradeCost_AtItsBoundaries()
        {
            bool Specializable(int trained, int total) => ChargenRulesBuilder.BuildSkill(Table((6, Skill("S", trained, total))), 6).Specializable;

            Assert.IsFalse(Specializable(4, 4), "an upgrade cost of 0 is not specializable");
            Assert.IsTrue(Specializable(4, 5), "an upgrade cost of 1");
            Assert.IsTrue(Specializable(0, 998), "the largest accepted upgrade cost");
            Assert.IsFalse(Specializable(0, 999), "the 999 mark");
            Assert.IsFalse(Specializable(4, 1003), "tinkering: 1003 - 4 = 999");
        }

        [TestMethod]
        public void BuildSkill_SpecializableIgnoresHeritageOverrides_ByConstruction()
        {
            // F7: BuildSkill takes no heritage, so an override cannot make an unspecializable table skill specializable.
            // A table skill with upgrade cost 0 stays unspecializable even though a heritage could price it at 2 credits.
            var table = Table((14, Skill("Arcane Lore", 4, 4)));

            Assert.IsFalse(ChargenRulesBuilder.BuildSkill(table, 14).Specializable);
            Assert.AreEqual((0, 2), PlayerFactory.ResolveSkillCosts(table.SkillBaseHash[14], new[] { Override(14, 0, 2) }, 14), "the override still prices it for the heritage");
        }

        [TestMethod]
        public void ClothingIgnored_IsGearKnightsAndBothOlthoi_Only()
        {
            var ignored = Enumerable.Range(0, 20).Where(i => ChargenRulesBuilder.ClothingIgnored((uint)i)).ToArray();

            CollectionAssert.AreEqual(new[] { (int)HeritageGroup.Gearknight, (int)HeritageGroup.Olthoi, (int)HeritageGroup.OlthoiAcid }, ignored);
        }

        // ---- N1: PlayerFactory.Create must keep using the shared helper ----

        [TestMethod]
        public void PlayerFactoryCreate_PricesSkillsThroughResolveSkillCosts()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            string path = null;

            while (dir != null && path == null)
            {
                var candidate = Path.Combine(dir.FullName, "Source", "ACE.Server", "Factories", "PlayerFactory.cs");
                path = File.Exists(candidate) ? candidate : null;
                dir = dir.Parent;
            }

            Assert.IsNotNull(path, "could not find PlayerFactory.cs by walking up from " + AppContext.BaseDirectory);

            var source = System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(path), @"\s+", " ");

            StringAssert.Contains(source, "var (trainedCost, specializedCost) = ResolveSkillCosts(skill, heritageGroup.Skills, i);",
                "Create's skill loop must price through the helper the catalog shares; an inline copy would let the two drift");
            Assert.AreEqual(1, System.Text.RegularExpressions.Regex.Matches(source, "skillGroup.NormalCost").Count, "exactly one place (ResolveSkillCosts' own body) applies the SkillCG override");
        }

        // ---- F5: the olthoi_play_disabled wiring ----

        [TestMethod]
        public void JsonForSettings_ReadsTheOlthoiKey_AndServesThatFlagsCatalog()
        {
            var previous = WebClientChargenCatalog.Instance;

            try
            {
                WebClientChargenCatalog.Instance = new WebClientChargenCatalog(disabled =>
                {
                    var rules = ChargenTestRules.Make();
                    rules.Heritages[1].Enabled = !disabled;
                    return rules;
                }, null);

                var keysRead = new List<string>();

                var on = WebClientChargenCatalog.JsonForSettings(key => { keysRead.Add(key); return false; });
                var off = WebClientChargenCatalog.JsonForSettings(key => { keysRead.Add(key); return true; });

                CollectionAssert.AreEqual(new[] { "olthoi_play_disabled", "olthoi_play_disabled" }, keysRead);
                Assert.AreEqual("olthoi_play_disabled", WebClientChargenCatalog.OlthoiPlayDisabledKey);
                Assert.AreEqual(WebClientChargenCatalog.Instance.GetJson(false), on);
                Assert.AreEqual(WebClientChargenCatalog.Instance.GetJson(true), off);
                Assert.AreNotEqual(on, off);
            }
            finally
            {
                WebClientChargenCatalog.Instance = previous;
            }
        }

        [TestMethod]
        public void JsonForSettings_WithNoCatalog_IsNull_AndNeverReadsASetting()
        {
            var previous = WebClientChargenCatalog.Instance;

            try
            {
                WebClientChargenCatalog.Instance = null;

                Assert.IsNull(WebClientChargenCatalog.JsonForSettings(key => throw new InvalidOperationException("must not read " + key)));
            }
            finally
            {
                WebClientChargenCatalog.Instance = previous;
            }
        }
    }
}
