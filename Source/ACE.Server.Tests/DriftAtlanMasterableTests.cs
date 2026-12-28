using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Managers;
using ACE.Server.Tests.Pvp;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Owner decision 2026-12-17: the Drift Atlan weapons are masterable. WorldObject.IsMasterable is false when LongDesc contains
    /// "This weapon seems tough to master.", and Player.GetHeritageBonus(weapon) returns false for such a weapon, which is the +5
    /// damage rating that DamageEvent (x1.05), SpellProjectile and AppraiseInfo read. Each shipped weenie SQL is parsed into a runtime
    /// weenie and wrapped in a real object, so the assertions read what the server reads.
    /// </summary>
    [TestClass]
    public class DriftAtlanMasterableTests
    {
        private const string ToughSentence = "This weapon seems tough to master.";

        /// <summary>Atlan swords/maces/axes/two handed/bows/wands 1007403-1007426 plus the Isparian crossbows 1007429-1007432. The Isparian wands 1007427/8 never carried the sentence.</summary>
        private static readonly uint[] MasterableWcids =
            Enumerable.Range(1007403, 24).Concat(Enumerable.Range(1007429, 4)).Select(i => (uint)i).ToArray();

        private static uint nextGuid = 0x7F300000;
        private bool savedUniversal;

        [TestInitialize]
        public void Setup()
        {
            DefaultPropertyManager.LoadDefaultProperties();
            savedUniversal = PropertyManager.GetBool("universal_masteries").Item;
            PropertyManager.ModifyBool("universal_masteries", true);
        }

        [TestCleanup]
        public void Cleanup() => PropertyManager.ModifyBool("universal_masteries", savedUniversal);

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

        private static string StringBlock(string sql)
        {
            var m = Regex.Match(Regex.Replace(sql, @"/\*.*?\*/", "", RegexOptions.Singleline), @"INSERT INTO `weenie_properties_string`[^;]*;");
            return m.Success ? m.Value : "";
        }

        /// <summary>The shipped weenie's string rows (Name, LongDesc) as a runtime object, optionally with extra text appended to its LongDesc.</summary>
        private static WorldObject LoadWeapon(uint wcid, string appendLongDesc = null)
        {
            var sql = File.ReadAllText(FindRepoFile(Path.Combine("Content", "sql", "weenies"), wcid + " *.sql")).Replace("\r\n", "\n");

            var strings = new Dictionary<PropertyString, string>();

            foreach (Match m in Regex.Matches(StringBlock(sql), $@"\(\s*{wcid}\s*,\s*(\d+)\s*,\s*'([^']*)'\s*\)"))
                strings[(PropertyString)int.Parse(m.Groups[1].Value)] = m.Groups[2].Value;

            if (appendLongDesc != null)
                strings[PropertyString.LongDesc] = (strings.TryGetValue(PropertyString.LongDesc, out var d) ? d + " " : "") + appendLongDesc;

            var weenie = new Weenie
            {
                WeenieClassId = wcid,
                ClassName = "driftmasterabletest" + wcid,
                WeenieType = WeenieType.Generic,
                PropertiesString = strings,
            };

            return new GenericObject(weenie, new ObjectGuid(nextGuid++));
        }

        [TestMethod]
        public void EveryShippedDriftAtlanWeapon_IsMasterable_AndGivesThePlayerTheHeritageBonus()
        {
            var player = PvpTemplatePlayerTests.SeededPlayer();

            foreach (var wcid in MasterableWcids)
            {
                var weapon = LoadWeapon(wcid);

                Assert.IsFalse((weapon.LongDesc ?? "").Contains(ToughSentence), $"{wcid} still carries the tough-to-master line");
                Assert.IsTrue(weapon.IsMasterable, $"{wcid} must be masterable");
                Assert.IsTrue(player.GetHeritageBonus(weapon), $"{wcid}: a player wielding it must get the universal-mastery +5 (DamageEvent reads this)");
            }
        }

        [TestMethod]
        public void PositiveControl_AWeaponWithTheSentence_IsNotMasterable_AndGetsNoBonus()
        {
            var player = PvpTemplatePlayerTests.SeededPlayer();
            var weapon = LoadWeapon(1007403, ToughSentence);

            Assert.IsFalse(weapon.IsMasterable);
            Assert.IsFalse(player.GetHeritageBonus(weapon), "the same pipeline must withhold the bonus when the sentence is present");
        }

        [TestMethod]
        public void NoShippedDriftWeenie_CarriesTheSentence()
        {
            var dir = Path.GetDirectoryName(FindRepoFile(Path.Combine("Content", "sql", "weenies"), "1007403 *.sql"));

            foreach (var file in Directory.EnumerateFiles(dir, "10074*.sql"))
                Assert.IsFalse(File.ReadAllText(file).Contains(ToughSentence), $"{Path.GetFileName(file)} carries the sentence");
        }

        [TestMethod]
        public void Migration_TargetsExactlyTheShippedWcids_AndOnlyRowsHoldingTheSentence()
        {
            var sql = File.ReadAllText(FindRepoFile(Path.Combine("Database", "Updates", "Shard"), "2026-12-17-00-Drift-Atlan-Weapons-Masterable-Existing-Items.sql")).Replace("\r\n", "\n");
            var statements = Regex.Replace(sql, @"/\*.*?\*/", "", RegexOptions.Singleline);

            var lists = Regex.Matches(statements, @"`weenie_Class_Id` IN \(([^)]*)\)").Cast<Match>().ToList();
            Assert.AreEqual(2, lists.Count, "a DELETE and an UPDATE");

            foreach (var m in lists)
                CollectionAssert.AreEqual(MasterableWcids, m.Groups[1].Value.Split(',').Select(s => uint.Parse(s.Trim())).OrderBy(x => x).ToArray());

            StringAssert.Contains(statements, "DELETE s\nFROM `biota_properties_string` s");
            StringAssert.Contains(statements, "AND s.`value` = '" + ToughSentence + "'");
            StringAssert.Contains(statements, "SET s.`value` = TRIM(REPLACE(s.`value`, '" + ToughSentence + "', ''))");
            StringAssert.Contains(statements, "AND s.`value` LIKE '%" + ToughSentence + "%'");
            Assert.AreEqual(2, Regex.Matches(statements, @"s\.`type` = 16").Count, "both statements are scoped to LongDesc (PropertyString 16)");
        }
    }
}
