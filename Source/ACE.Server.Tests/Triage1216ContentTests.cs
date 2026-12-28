using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Discord triage 2026-12-16 content fixes. Each shipped weenie SQL is parsed into a runtime Weenie and wrapped in a real
    /// GenericObject, so the assertions read the same properties the server does: RecipeManager_New reads
    /// GetProperty(PropertyBool.Ivoryable) on the target before it admits Ivory (suggestion thread 1557833934631608430), and
    /// WorldObject.UiHidden is what UpdateObjectDescriptionFlags turns into ObjectDescriptionFlag.UiHidden on the create
    /// packet (bug thread 1582442209792233775).
    /// </summary>
    [TestClass]
    public class Triage1216ContentTests
    {
        /// <summary>Meridian Sigil of the Six, Bulwark Signet, Warder's Band, Ring of the Line, Collar of Seven Arts, Keystone.</summary>
        private static readonly uint[] MeridianJewelry = { 1001100, 1001101, 1001102, 1001103, 1001104, 1001105 };

        /// <summary>Stormcell Canopy, Sealed Flow, Siege Barrier, Hunter's Tent, Hunter's Pavilion, Hunter's Lean-to.</summary>
        private static readonly uint[] UnselectableProps = { 1000309, 1002580, 1003552, 1008180, 1008181, 1008182 };

        private static uint nextGuid = 0x7F200000;

        private static string FindRepoFile(string relativeDir, string pattern)
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);

            while (dir != null)
            {
                var candidate = Path.Combine(dir.FullName, relativeDir);

                if (Directory.Exists(candidate))
                {
                    var file = Directory.EnumerateFiles(candidate, pattern).OrderBy(f => f, StringComparer.Ordinal).FirstOrDefault();
                    Assert.IsNotNull(file, $"no file {pattern} under {relativeDir}");
                    return file;
                }

                dir = dir.Parent;
            }

            Assert.Fail($"Could not locate {relativeDir} by walking up from {AppContext.BaseDirectory}.");
            return null;
        }

        private static string Block(string sql, string table)
        {
            // Block comments first: the unit headers and row comments carry semicolons that would cut the statement short.
            var m = Regex.Match(Regex.Replace(sql, @"/\*.*?\*/", "", RegexOptions.Singleline), @"INSERT INTO `" + table + @"`[^;]*;");
            return m.Success ? m.Value : "";
        }

        /// <summary>The weenie unit's bool and int rows, as the runtime Weenie the server would load from them.</summary>
        private static WorldObject LoadWeenie(uint wcid)
        {
            var sql = File.ReadAllText(FindRepoFile(Path.Combine("Content", "sql", "weenies"), wcid + " *.sql")).Replace("\r\n", "\n");

            var bools = new Dictionary<PropertyBool, bool>();

            foreach (Match m in Regex.Matches(Block(sql, "weenie_properties_bool"), $@"\(\s*{wcid}\s*,\s*(\d+)\s*,\s*(True|False)\s*\)"))
                bools[(PropertyBool)int.Parse(m.Groups[1].Value)] = m.Groups[2].Value == "True";

            var ints = new Dictionary<PropertyInt, int>();

            foreach (Match m in Regex.Matches(Block(sql, "weenie_properties_int"), $@"\(\s*{wcid}\s*,\s*(\d+)\s*,\s*(-?\d+)\s*\)"))
                ints[(PropertyInt)int.Parse(m.Groups[1].Value)] = int.Parse(m.Groups[2].Value);

            var weenie = new Weenie
            {
                WeenieClassId = wcid,
                ClassName = "triage1216test" + wcid,
                WeenieType = WeenieType.Generic,
                PropertiesInt = ints,
                PropertiesBool = bools,
                PropertiesString = new Dictionary<PropertyString, string> { [PropertyString.Name] = "Triage Test" },
            };

            return new GenericObject(weenie, new ObjectGuid(nextGuid++));
        }

        [TestMethod]
        public void MeridianJewelry_IsIvoryable_AndStillAttuned()
        {
            foreach (var wcid in MeridianJewelry)
            {
                var wo = LoadWeenie(wcid);

                // The exact read RecipeManager_New.GetRecipe makes before it admits Ivory 21055 / Rare Eternal Ivory 30092.
                Assert.AreEqual(true, wo.GetProperty(PropertyBool.Ivoryable), $"{wcid} must carry PropertyBool 99 Ivoryable = True");

                // Recipes 3977 / 9069 require Attuned = 1 on the target (recipe_requirements_int stat 114), so Ivoryable alone is not enough.
                Assert.AreEqual(1, wo.GetProperty(PropertyInt.Attuned), $"{wcid} must stay Attuned = 1 or Ivory still refuses it");
                Assert.AreEqual((int)ItemType.Jewelry, wo.GetProperty(PropertyInt.ItemType), $"{wcid} is jewelry");
            }
        }

        [TestMethod]
        public void MeridianJewelry_IsNotTinkerLocked_SoIvoryableAloneIsTheGate()
        {
            // TinkerLock only has to admit Ivory on a TinkerLocked / Drift Atlan / ModSalvageAllowMask target (#2568). If a Meridian piece ever
            // gains one of those, Ivoryable still works because IvoryAdmits stands down every rule, but this pin says the premise changed.
            foreach (var wcid in MeridianJewelry)
            {
                var wo = LoadWeenie(wcid);

                Assert.IsNull(wo.GetProperty(PropertyBool.TinkerLocked), $"{wcid} TinkerLocked");
                Assert.IsNull(wo.GetProperty(PropertyBool.DriftAtlanWeapon), $"{wcid} DriftAtlanWeapon");
                Assert.IsNull(wo.GetProperty(PropertyInt.ModSalvageAllowMask), $"{wcid} ModSalvageAllowMask");
            }
        }

        [TestMethod]
        public void MeridianJewelryMigration_BackfillsExactlyTheSixWcids_WithoutOverwriting()
        {
            var sql = File.ReadAllText(FindRepoFile(Path.Combine("Database", "Updates", "Shard"), "2026-12-16-00-Ivoryable-Meridian-Jewelry-Existing-Items.sql")).Replace("\r\n", "\n");
            var statement = sql.Substring(sql.IndexOf("INSERT INTO", StringComparison.Ordinal));

            StringAssert.Contains(statement, "INSERT INTO `biota_properties_bool` (`object_Id`, `type`, `value`)");
            StringAssert.Contains(statement, "SELECT b.`id`, 99, b'1'");
            StringAssert.Contains(statement, "NOT EXISTS (SELECT 1 FROM `biota_properties_bool` iv WHERE iv.`object_Id` = b.`id` AND iv.`type` = 99)");

            var inList = Regex.Match(statement, @"`weenie_Class_Id` IN \(([^)]*)\)");
            Assert.IsTrue(inList.Success, "the migration filters on weenie_Class_Id IN (...)");

            var wcids = inList.Groups[1].Value.Split(',').Select(s => uint.Parse(s.Trim())).OrderBy(x => x).ToArray();
            CollectionAssert.AreEqual(MeridianJewelry, wcids);
        }

        [TestMethod]
        public void DressingProps_ReadUiHiddenAtRuntime_AndCarryNoSafeSpellComponentsRow()
        {
            foreach (var wcid in UnselectableProps)
            {
                var wo = LoadWeenie(wcid);

                // WorldObject.UiHidden is what UpdateObjectDescriptionFlags turns into ObjectDescriptionFlag.UiHidden (0x80) on the create packet.
                Assert.IsTrue(wo.UiHidden, $"{wcid} must carry PropertyBool 24 UiHidden = True");

                // 20 is SafeSpellComponents, the id the Weave Cache units once set under a "UiHidden" comment (#1519).
                Assert.IsNull(wo.GetProperty(PropertyBool.SafeSpellComponents), $"{wcid} carries PropertyBool 20");
            }
        }
    }
}
