using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Managers;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Foolproof Wool (wcid 1009000, Content/sql/weenies/1009000 Foolproof Wool.sql), sold by the Colosseum Coin
    /// Collector (36519). Pins the consumer side: the success chance the tinker path computes, the target gate the
    /// recipe dispatch applies, the dispatch guard itself, and the shipped content text.
    /// GetNewRecipe reads DatabaseManager.World, which this project cannot reach, so the guard is pinned as
    /// comment-stripped source text (pattern: RabbitsFootRecipeDispatchTests).
    /// </summary>
    [TestClass]
    public class FoolproofWoolTests
    {
        private const uint Wcid = 1009000;
        private static uint nextGuid = 0x7D300000;

        private static WorldObject MakeTarget(ItemType type, int? workmanship, int? armorLevel, EquipMask? validLocations = null)
        {
            var weenie = new Weenie
            {
                WeenieClassId = 3000,
                WeenieType = WeenieType.Clothing,
                PropertiesInt = new Dictionary<PropertyInt, int> { { PropertyInt.ItemType, (int)type } },
            };

            if (workmanship != null)
                weenie.PropertiesInt[PropertyInt.ItemWorkmanship] = workmanship.Value;
            if (armorLevel != null)
                weenie.PropertiesInt[PropertyInt.ArmorLevel] = armorLevel.Value;
            if (validLocations != null)
                weenie.PropertiesInt[PropertyInt.ValidLocations] = (int)validLocations.Value;

            return new Clothing(weenie, new ObjectGuid(nextGuid++));
        }

        [TestMethod]
        public void FoolproofWool_IsAFoolproofTinker_AndStandardWoolIsNot()
        {
            Assert.IsTrue(RecipeManager.IsFoolproofTinker(Wcid));
            Assert.IsFalse(RecipeManager.IsFoolproofTinker(20995), "the standard Salvaged Wool bag must stay a rolled-chance bag");
        }

        [TestMethod]
        public void ApplyFoolproof_FoolproofWoolAlwaysSucceeds_StandardWoolKeepsItsRoll()
        {
            Assert.AreEqual(1.0, RecipeManager.ApplyFoolproof(Wcid, 0.05), "Foolproof Wool must be forced to certain success");
            Assert.AreEqual(1.0, RecipeManager.ApplyFoolproof(Wcid, 0.0));
            Assert.AreEqual(0.05, RecipeManager.ApplyFoolproof(20995, 0.05), 1e-9, "standard Wool keeps the computed chance");
        }

        [TestMethod]
        public void IsArmorTinkerTarget_AcceptsWhatSalvagedWoolAccepts()
        {
            Assert.IsTrue(RecipeManager.IsArmorTinkerTarget(MakeTarget(ItemType.Armor, 7, 100)), "loot armor with an armor level");
            Assert.IsTrue(RecipeManager.IsArmorTinkerTarget(MakeTarget(ItemType.Clothing, 7, 50, EquipMask.HeadWear)), "extremity-only clothing");
        }

        [TestMethod]
        public void IsArmorTinkerTarget_RefusesWhatSalvagedWoolRefuses()
        {
            Assert.IsFalse(RecipeManager.IsArmorTinkerTarget(MakeTarget(ItemType.Armor, null, 100)), "no workmanship = not loot-generated");
            Assert.IsFalse(RecipeManager.IsArmorTinkerTarget(MakeTarget(ItemType.Armor, 7, null)), "no armor level");
            Assert.IsFalse(RecipeManager.IsArmorTinkerTarget(MakeTarget(ItemType.Clothing, 7, 50, EquipMask.ChestWear)), "body clothing");
            Assert.IsFalse(RecipeManager.IsArmorTinkerTarget(MakeTarget(ItemType.MeleeWeapon, 7, 100)), "a weapon");
        }

        [TestMethod]
        public void GetNewRecipe_RoutesFoolproofWoolThroughTheWoolRecipe()
        {
            var source = RabbitsFootRecipeDispatchTests.StripComments(File.ReadAllText(FindInSourceTree("Source/ACE.Server/Managers/RecipeManager_New.cs")));
            var squashed = Squash(source);

            Assert.IsTrue(squashed.Contains(Squash("FoolproofWoolWcid = 1009000")), "FoolproofWoolWcid must be 1009000");

            var at = source.IndexOf("sourceWcid == FoolproofWoolWcid", StringComparison.Ordinal);
            Assert.IsTrue(at >= 0, "GetNewRecipe needs a raw-wcid guard for 1009000 ahead of the WeenieClassName switch (it truncates fork wcids)");

            var body = Squash(source.Substring(at, source.IndexOf("switch", at, StringComparison.Ordinal) - at));
            Assert.IsTrue(body.Contains(Squash("!IsArmorTinkerTarget(target)")), "the guard must apply the shared armor target gate");
            Assert.IsTrue(body.Contains(Squash("SourceToRecipe[WeenieClassName.W_MATERIALWOOL_CLASS]")), "the guard must use the Wool recipe");

            // the standard bags' switch case must use the same shared gate, or the two drift apart
            Assert.IsTrue(Regex.IsMatch(squashed, Regex.Escape(Squash("case WeenieClassName.W_MATERIALWOOL_CLASS:")) + ".*?" + Regex.Escape(Squash("IsArmorTinkerTarget(target)"))));
        }

        [TestMethod]
        public void GetTinkerChance_ReturnsTheFoolproofAdjustedChance()
        {
            // GetTinkerChance needs a live Player, so pin the consumer as comment-stripped source text
            var source = RabbitsFootRecipeDispatchTests.StripComments(File.ReadAllText(FindInSourceTree("Source/ACE.Server/Managers/RecipeManager.cs")));
            var start = source.IndexOf("double? GetTinkerChance(", StringComparison.Ordinal);
            Assert.IsTrue(start >= 0, "GetTinkerChance not found");
            var end = source.IndexOf("public static float GetMaterialMod", start, StringComparison.Ordinal);
            var body = Squash(source.Substring(start, end - start));

            Assert.IsTrue(body.Contains(Squash("returnApplyFoolproof(tool.WeenieClassId,successChance);")),
                "GetTinkerChance must return ApplyFoolproof(tool.WeenieClassId, successChance), or foolproof bags lose their guaranteed success");
        }

        [TestMethod]
        public void WoolRecipeId_IsTheRetailWoolRecipe()
        {
            Assert.AreEqual(3862u, RecipeManager.SourceToRecipe[WeenieClassName.W_MATERIALWOOL_CLASS]);
        }

        // ---- shipped content ----

        private static string Read(string rel) => File.ReadAllText(FindInSourceTree(rel));

        [TestMethod]
        public void Weenie_HasPinnedTextAndWoolMaterial()
        {
            var sql = Read("Content/sql/weenies/1009000 Foolproof Wool.sql");

            StringAssert.Contains(sql, "'Apply this material to treasure-generated armor to increase the armor''s protection against cold by 0.4. Using this material is guaranteed to succeed.'");
            StringAssert.Contains(sql, "'A bolt of wool material of such exquisite quality that using it to tinker an item is guaranteed to succeed.'");
            StringAssert.Contains(sql, "(1009000, 131,          8) /* MaterialType - Wool */");
            StringAssert.Contains(sql, "(1009000,   1,        128) /* ItemType - Misc */");
            StringAssert.Contains(sql, "(1009000,  19,         30) /* Value");
            StringAssert.Contains(sql, "(1009000,  94,          6) /* TargetType");
            StringAssert.Contains(sql, "'Foolproof') /* Name");

            foreach (var c in sql)
                Assert.IsTrue(c < 128, "weenie SQL must be ASCII only");
        }

        [TestMethod]
        public void VendorPatch_SellsFoolproofWoolAtTheSamePriceAsTheOtherFoolproofs()
        {
            var patch = Read("Content/sql/patches/colosseum_foolproof_wool.sql");
            StringAssert.Contains(patch, "36519");
            StringAssert.Contains(patch, "1009000 /* Foolproof Wool */, -1");

            // the price the vendor charges is the item Value: it must equal White Quartz's
            var wool = Regex.Match(Read("Content/sql/weenies/1009000 Foolproof Wool.sql"), @"\(1009000,\s+19,\s+(\d+)\)");
            var quartz = Regex.Match(Read("Content/sql/weenies/1002700 Foolproof White Quartz.sql"), @"\(1002700,\s+19,\s+(\d+)\)");
            Assert.IsTrue(wool.Success && quartz.Success);
            Assert.AreEqual(quartz.Groups[1].Value, wool.Groups[1].Value);
            Assert.AreEqual("30", wool.Groups[1].Value);
        }

        [TestMethod]
        public void Registry_ReservesTheWcid()
        {
            StringAssert.StartsWith(Read("Content/wcid-registry.d/wcid-1009000.tsv"), "wcid\t1009000\t1009049\t-\tfoolproof-wool\t");
        }

        private static string Squash(string text) => Regex.Replace(text, @"\s+", "");

        private static string FindInSourceTree(string relativePath)
        {
            var native = relativePath.Replace('/', Path.DirectorySeparatorChar);

            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            {
                var candidate = Path.Combine(dir.FullName, native);
                if (File.Exists(candidate))
                    return candidate;
            }

            Assert.Fail($"Could not find {relativePath} by walking up from {AppContext.BaseDirectory}.");
            return null;
        }
    }
}
