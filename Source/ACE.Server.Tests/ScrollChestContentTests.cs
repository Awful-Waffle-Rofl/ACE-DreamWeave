using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

using ACE.Common;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// The Marketplace Scroll Chest (wcid 1009360, a copy of retail 8999). The 1 in 3 is pinned by drawing through the generator's own
    /// selection code (<see cref="WorldObject.SelectAProfile"/>) on a chest built from the shipped SQL rows, not by adding up the rows.
    /// </summary>
    [TestClass]
    public class ScrollChestContentTests
    {
        private const uint Wcid = 1009360;

        private static readonly uint[] ListedScrolls =
        {
            7509, 7510, 7511, 7512, 7513, 7514, 7515, 7516, 7517, 7518, 7519, 7520, 7521, 7522,
            20430, 20435, 20439, 20444, 20449, 20454, 20459,
            20434, 20437, 20443, 20448, 20453, 20458, 20438,
            43319,
        };

        [TestMethod]
        public void NameUseTextAndLockArePinned()
        {
            var strings = Strings(WeenieSql());

            Assert.AreEqual("Scroll Chest", strings[(int)PropertyString.Name]);
            Assert.AreEqual("Use this item to open it and see its contents. It always holds a spell scroll or two, and about one time in three a ring, wall, blast or volley scroll as well.",
                strings[(int)PropertyString.Use]);
            Assert.AreEqual("keychesthigh", strings[(int)PropertyString.LockCode]);
        }

        [TestMethod]
        public void ItRelocksWhenClosed()
        {
            var chest = MakeChest();

            Assert.AreEqual(true, chest.GetProperty(PropertyBool.DefaultLocked));
            Assert.IsTrue(chest.ChestRegenOnClose);
        }

        [TestMethod]
        public void EveryOpenHasTheTreasureRowTheSuperbChargeAndOneRolledItem_AListedScrollOneTimeInThree()
        {
            const int opens = 87000;

            var chest = MakeChest();
            var profiles = chest.GeneratorProfiles;
            var rolled = new Dictionary<uint, int>();
            var wrongShape = 0;

            Assert.AreEqual(3, chest.InitCreate, "InitGeneratedObjects");
            Assert.AreEqual(3, chest.MaxCreate, "MaxGeneratedObjects");

            ThreadSafeRandom.Reseed(1009360);
            try
            {
                for (var open = 0; open < opens; open++)
                {
                    chest.ResetGenerator();
                    foreach (var profile in profiles)
                        profile.NextAvailable = DateTime.MinValue;

                    // the refill path of Chest.Reset: powering up, then Generator_Generate selects until the stop conditions
                    chest.CurrentlyPoweringUp = true;
                    for (var pass = 0; pass < 10 && !chest.GenStopSelectProfileConditions; pass++)
                        chest.SelectAProfile();

                    var picked = profiles.Where(p => p.SpawnQueue.Count > 0).ToList();
                    var fixedRows = picked.Where(p => p.Biota.Probability == -1).Select(p => p.WeenieClassId).ToList();
                    var rolledRows = picked.Where(p => p.Biota.Probability != -1).ToList();

                    if (!fixedRows.SequenceEqual(new uint[] { 338, 20179 }) || rolledRows.Count != 1 || picked.Any(p => p.SpawnQueue.Count != 1))
                    {
                        wrongShape++;
                        continue;
                    }

                    var wcid = rolledRows[0].WeenieClassId;
                    rolled[wcid] = rolled.GetValueOrDefault(wcid) + 1;
                }
            }
            finally
            {
                ThreadSafeRandom.Reseed(Environment.TickCount);
            }

            Assert.AreEqual(0, wrongShape, "an open did not yield treasure row 338, the Superb Mana Charge and exactly one rolled item");
            CollectionAssert.AreEquivalent(ListedScrolls.Concat(new uint[] { 20179, 9060 }).ToList(), rolled.Keys.ToList());

            double Share(uint wcid) => rolled[wcid] / (double)opens;

            Assert.AreEqual(1.0 / 3, ListedScrolls.Sum(Share), 0.008, "a listed scroll on one open in three");
            foreach (var scroll in ListedScrolls)
                Assert.AreEqual(1.0 / 87, Share(scroll), 0.002, $"equal share for scroll {scroll}");

            // the two charges keep retail's 69.5 : 16
            Assert.AreEqual(2.0 / 3 * 139 / 171, Share(20179), 0.008);
            Assert.AreEqual(2.0 / 3 * 32 / 171, Share(9060), 0.008);
        }

        [TestMethod]
        public void ItIsALockedUnpickableChestAndEveryListedScrollGoesInside()
        {
            var sql = WeenieSql();
            var ints = Rows(sql, "weenie_properties_int", @"-?\d+").ToDictionary(r => r.Key, r => r.Value);
            var bools = Rows(sql, "weenie_properties_bool", "True|False").ToDictionary(r => r.Key, r => bool.Parse(r.Value));
            var dids = Rows(sql, "weenie_properties_d_i_d", "0x[0-9A-Fa-f]+").ToDictionary(r => r.Key, r => Convert.ToUInt32(r.Value, 16));

            Assert.AreEqual(WeenieType.Chest, SqlWeenieType(sql));
            Assert.IsTrue(bools[(int)PropertyBool.Locked], "Locked");
            Assert.IsTrue(bools[(int)PropertyBool.DefaultLocked], "DefaultLocked");
            Assert.AreEqual("5000", ints[(int)PropertyInt.ResistLockpick]);
            Assert.AreEqual(0x0200007Cu, dids[(int)PropertyDataId.Setup]);

            var listed = GeneratorRows(sql).Where(r => ListedScrolls.Contains(r.WeenieClassId)).ToList();

            Assert.AreEqual(ListedScrolls.Length, listed.Count);
            foreach (var row in listed)
                Assert.AreEqual(RegenLocationType.Contain, row.WhereCreate, $"scroll {row.WeenieClassId}");
        }

        [TestMethod]
        public void TreasureRow338IsContainedTreasureSpawnedEveryOpen()
        {
            var row = GeneratorRows(WeenieSql()).Single(r => r.WeenieClassId == 338);

            Assert.AreEqual(-1f, row.Probability);
            Assert.AreEqual(RegenLocationType.ContainTreasure, row.WhereCreate);
        }

        [TestMethod]
        public void ItStandsOnTheNorthLedgeWhereTheSecondSturdyIronChestStood()
        {
            var sql = Regex.Replace(File.ReadAllText(ContentFile("placements", "marketplace_treasure_chests.sql")), @"/\*.*?\*/", "", RegexOptions.Singleline);

            StringAssert.Matches(sql, new Regex($@"\(1,\s*0x701F5E23,\s*{Wcid},\s*0x01F5028C,\s*83\.0,\s*-116\.2525,\s*7\.105,\s*0\.707107,\s*0\.0,\s*0\.0,\s*-0\.707107,"));
            Assert.AreEqual(1, Regex.Matches(sql, @",\s*1006597,\s*0x01F5").Count, "one Sturdy Iron chest remains");
            StringAssert.Matches(sql, new Regex($@"@depends-on:[^\n]*weenies/{Wcid}\b"));
        }

        private static Chest MakeChest()
        {
            var sql = WeenieSql();

            var weenie = new Weenie
            {
                WeenieClassId = Wcid,
                WeenieType = SqlWeenieType(sql),
                PropertiesInt = Rows(sql, "weenie_properties_int", @"-?\d+").ToDictionary(r => (PropertyInt)r.Key, r => int.Parse(r.Value, CultureInfo.InvariantCulture)),
                PropertiesBool = Rows(sql, "weenie_properties_bool", "True|False").ToDictionary(r => (PropertyBool)r.Key, r => bool.Parse(r.Value)),
                PropertiesString = Strings(sql).ToDictionary(r => (PropertyString)r.Key, r => r.Value),
                PropertiesGenerator = GeneratorRows(sql),
            };

            return new Chest(weenie, new ObjectGuid(0x7F009360));
        }

        private static string WeenieSql() => File.ReadAllText(ContentFile("sql", "weenies", $"{Wcid} Scroll Chest.sql"));

        private static WeenieType SqlWeenieType(string sql)
        {
            var m = Regex.Match(Block(sql, "weenie"), $@"\(\s*{Wcid},\s*'[^']*',\s*(\d+),");
            Assert.IsTrue(m.Success, "no weenie row");

            return (WeenieType)int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        }

        /// <summary>The value rows of one table's INSERT, keyed by property type.</summary>
        private static IEnumerable<(int Key, string Value)> Rows(string sql, string table, string value)
        {
            var block = Block(sql, table);

            return Regex.Matches(block, $@"\(\s*{Wcid},\s*(\d+),\s*({value})\s*\)")
                .Select(m => (int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), m.Groups[2].Value));
        }

        private static Dictionary<int, string> Strings(string sql) =>
            Rows(sql, "weenie_properties_string", "'[^']*'").ToDictionary(r => r.Key, r => r.Value.Trim('\''));

        private static List<PropertiesGenerator> GeneratorRows(string sql)
        {
            var rows = new List<PropertiesGenerator>();

            foreach (Match m in Regex.Matches(Block(sql, "weenie_properties_generator"), $@"\(\s*{Wcid},([^()]*)\)"))
            {
                var f = m.Groups[1].Value.Split(',').Select(v => v.Trim()).ToArray();
                Assert.AreEqual(18, f.Length, "generator row width: " + m.Value);

                rows.Add(new PropertiesGenerator
                {
                    Probability = float.Parse(f[0], CultureInfo.InvariantCulture),
                    WeenieClassId = uint.Parse(f[1], CultureInfo.InvariantCulture),
                    Delay = float.Parse(f[2], CultureInfo.InvariantCulture),
                    InitCreate = int.Parse(f[3], CultureInfo.InvariantCulture),
                    MaxCreate = int.Parse(f[4], CultureInfo.InvariantCulture),
                    WhenCreate = (RegenerationType)uint.Parse(f[5], CultureInfo.InvariantCulture),
                    WhereCreate = (RegenLocationType)uint.Parse(f[6], CultureInfo.InvariantCulture),
                });
            }

            return rows;
        }

        /// <summary>One INSERT statement with the block comments removed (a row's comment may hold parentheses or quotes).</summary>
        private static string Block(string sql, string table)
        {
            var code = Regex.Replace(sql, @"/\*.*?\*/", "", RegexOptions.Singleline);
            var start = code.IndexOf($"INSERT INTO `{table}` (", StringComparison.Ordinal);
            Assert.IsTrue(start >= 0, "no INSERT for " + table);

            var values = code.IndexOf("VALUES", start, StringComparison.Ordinal);
            var next = code.IndexOf("INSERT INTO", values, StringComparison.Ordinal);

            return next < 0 ? code.Substring(values) : code.Substring(values, next - values);
        }

        private static string ContentFile(params string[] parts)
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);

            while (dir != null)
            {
                var file = Path.Combine(new[] { dir.FullName, "Content" }.Concat(parts).ToArray());
                if (File.Exists(file))
                    return file;
                dir = dir.Parent;
            }

            Assert.Fail("could not find Content/" + string.Join("/", parts));
            return null;
        }
    }
}
