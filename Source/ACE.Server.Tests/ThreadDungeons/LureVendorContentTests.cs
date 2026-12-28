using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

using ACE.Entity.Enum;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.ThreadDungeons
{
    /// <summary>
    /// Content pin for the Lure-Steward vendor (wcid 1008711): the weenie SQL and its realm placement.
    /// Pure file parsing plus <see cref="Vendor.CalcSellCost"/>, no database. The price is computed
    /// from the vendor's own SellPrice and each Lure's own Value as read from SQL, so a change to
    /// either side shows up here; the vendor must also buy nothing and take Promissory Notes.
    /// </summary>
    [TestClass]
    public class LureVendorContentTests
    {
        private const uint VendorWcid = 1008711;
        private const uint FirstLureWcid = 1008700;
        private const int LureCount = 11;
        private const uint PromissoryNoteWcid = 43901;

        private const int IntMerchandiseItemTypes = 74;
        private const int IntMerchandiseMinValue = 75;
        private const int IntMerchandiseMaxValue = 76;
        private const int IntValue = 19;
        private const int FloatBuyPrice = 37;
        private const int FloatSellPrice = 38;
        private const int DidAlternateCurrency = 57;

        private static string FindRepoRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                if (Directory.Exists(Path.Combine(dir.FullName, "Content", "sql", "weenies"))) return dir.FullName;
                dir = dir.Parent;
            }
            return null;
        }

        /// <summary>Reads a unit with CRLF folded to LF: a Windows autocrlf checkout turns every .sql into CRLF.</summary>
        private static string ReadSql(string file) => File.ReadAllText(file).Replace("\r\n", "\n");

        private static string Root()
        {
            var root = FindRepoRoot();
            Assert.IsNotNull(root, $"Could not find Content/sql/weenies by walking up from {AppContext.BaseDirectory}.");
            return root;
        }

        private static string WeenieSql(uint wcid)
        {
            var matches = Directory.GetFiles(Path.Combine(Root(), "Content", "sql", "weenies"), wcid + " *.sql");
            Assert.AreEqual(1, matches.Length, $"expected exactly one weenie file for wcid {wcid}");
            return ReadSql(matches[0]);
        }

        private static string RealmSql() =>
            ReadSql(Path.Combine(Root(), "Content", "realms", "driftnetwork_lures.sql"));

        /// <summary>Rows of one weenie_properties_X INSERT as (type, rawValue), by its table name.</summary>
        private static Dictionary<int, string> Rows(string sql, string table, uint wcid)
        {
            var m = Regex.Match(sql, @"INSERT INTO `" + table + @"`.*?\*/;", RegexOptions.Singleline); // a row comment may itself contain ';', so end at the closing comment plus ';'
            var result = new Dictionary<int, string>();
            if (!m.Success) return result;
            foreach (Match r in Regex.Matches(m.Value, @"\(" + wcid + @",\s*(\d+),\s*([^)]*?)\)"))
                result[int.Parse(r.Groups[1].Value)] = r.Groups[2].Value.Trim();
            return result;
        }

        private static List<uint> ShopWcids(string sql) =>
            Regex.Matches(sql, @"\(" + VendorWcid + @",\s*4,\s*(\d+),\s*-1,")
                .Cast<Match>().Select(m => uint.Parse(m.Groups[1].Value)).ToList();

        [TestMethod]
        public void The_vendor_prices_each_lure_at_2_4_8_notes()
        {
            var vendor = WeenieSql(VendorWcid);
            var floats = Rows(vendor, "weenie_properties_float", VendorWcid);
            var sellPrice = double.Parse(floats[FloatSellPrice], CultureInfo.InvariantCulture);

            var shop = ShopWcids(vendor);
            var expectedOrder = Enumerable.Range(0, LureCount).Select(i => FirstLureWcid + (uint)i).ToList();
            CollectionAssert.AreEqual(expectedOrder, shop, "the Shop rows are the eleven Lures in catalog (wcid) order");

            // Catalog: 1 Wayward at 2, five typed at 4, five Taut at 8.
            var expectedPrice = new uint[] { 2, 4, 4, 4, 4, 4, 8, 8, 8, 8, 8 };
            for (var i = 0; i < LureCount; i++)
            {
                var lure = WeenieSql(shop[i]);
                var value = int.Parse(Rows(lure, "weenie_properties_int", shop[i])[IntValue], CultureInfo.InvariantCulture);
                var price = Vendor.CalcSellCost(sellPrice, value, ItemType.Misc, 1);
                Assert.AreEqual(expectedPrice[i], price, $"lure {shop[i]} (Value {value}) at SellPrice {sellPrice}");
            }
        }

        [TestMethod]
        public void The_vendor_buys_nothing_and_takes_promissory_notes()
        {
            var vendor = WeenieSql(VendorWcid);
            StringAssert.Contains(vendor, $"VALUES ({VendorWcid}, 'ace{VendorWcid}-lurestewardteodricvane', 12,", "WeenieType 12 Vendor");
            StringAssert.Contains(vendor, "-- @owner: thread-lures\n");
            StringAssert.Contains(vendor, $"-- @owns: wcid:{VendorWcid}\n");

            var ints = Rows(vendor, "weenie_properties_int", VendorWcid);
            Assert.AreEqual("0", ints[IntMerchandiseItemTypes], "MerchandiseItemTypes 0: he buys nothing");
            Assert.AreEqual("0", ints[IntMerchandiseMinValue], "MerchandiseMinValue present (a NULL disables the vendor)");
            Assert.AreEqual("0", ints[IntMerchandiseMaxValue], "MerchandiseMaxValue present (a NULL disables the vendor)");

            var floats = Rows(vendor, "weenie_properties_float", VendorWcid);
            Assert.AreEqual(0.0, double.Parse(floats[FloatBuyPrice], CultureInfo.InvariantCulture), "BuyPrice 0");
            Assert.AreEqual(1.0, double.Parse(floats[FloatSellPrice], CultureInfo.InvariantCulture), "SellPrice 1.0");

            var dids = Rows(vendor, "weenie_properties_d_i_d", VendorWcid);
            Assert.AreEqual(PromissoryNoteWcid.ToString(), dids[DidAlternateCurrency], "AlternateCurrency is the Promissory Note");
        }

        [TestMethod]
        public void The_vendor_is_an_aluvian_male_with_the_texts_md_lines()
        {
            var vendor = WeenieSql(VendorWcid);
            var ints = Rows(vendor, "weenie_properties_int", VendorWcid);
            Assert.AreEqual("1", ints[113], "Gender Male");
            Assert.AreEqual("1", ints[188], "HeritageGroup Aluvian");
            var strings = Rows(vendor, "weenie_properties_string", VendorWcid);
            Assert.AreEqual("'Lure-Steward Teodric Vane'", strings[1]);
            Assert.AreEqual("'Male'", strings[3]);
            Assert.AreEqual("'Aluvian'", strings[4]);

            foreach (var line in new[]
            {
                "Every thread holds more than it shows. A Lure calls one more trial out of it, if you have the notes.",
                "Load a Lure onto a Raw Fragment before the press takes it. A Taut Lure calls something harder, and it pays for the trouble.",
                "I sell Lures. I do not buy.",
                "Mind the thread.",
            })
                StringAssert.Contains(vendor, "'" + line + "'", "emote line from texts.md");
            Assert.IsFalse(vendor.Contains("ORCHESTRATOR WRITES"), "no placeholder emote text left");
        }

        [TestMethod]
        public void The_vendor_is_placed_once_in_realm_1_on_the_hub_rim_one_below_the_low_water_mark()
        {
            var realm = RealmSql();
            StringAssert.Contains(realm, "-- @owner: thread-lures\n");
            StringAssert.Contains(realm, "-- @owns: guid:1:0x70007E86-0x70007E86\n");
            StringAssert.Contains(realm, "DELETE FROM `landblock_instance_realm` WHERE `realm_id` = 1 AND `guid` IN (0x70007E86);");

            var rows = Regex.Matches(realm,
                @"^\s*\(1, (0x[0-9A-F]+), (\d+), (0x[0-9A-F]+), ([-\d.]+), ([-\d.]+), ([-\d.]+), ([-\d.]+), 0, 0, ([-\d.]+), 0\);",
                RegexOptions.Multiline).Cast<Match>().ToList();
            Assert.AreEqual(1, rows.Count, "exactly one placement row");
            var r = rows[0];
            Assert.AreEqual("0x70007E86", r.Groups[1].Value, "guid");
            Assert.AreEqual(VendorWcid.ToString(), r.Groups[2].Value, "wcid");
            Assert.AreEqual("0x00070133", r.Groups[3].Value, "cell the cells tool rewrote the point into");
            Assert.AreEqual(55.8, double.Parse(r.Groups[4].Value, CultureInfo.InvariantCulture), 1e-9, "x");
            Assert.AreEqual(-74.2, double.Parse(r.Groups[5].Value, CultureInfo.InvariantCulture), 1e-9, "y");
            // Same rotation as Aya (realms/driftnetwork_reagents.sql) so the row faces one way.
            Assert.AreEqual(0.910363, double.Parse(r.Groups[7].Value, CultureInfo.InvariantCulture), 1e-9, "angles_W");
            Assert.AreEqual(-0.413810, double.Parse(r.Groups[8].Value, CultureInfo.InvariantCulture), 1e-9, "angles_Z");

            // One below the lowest guid any other realm-1 unit on the block claims (the Lugian wing).
            var wing = ReadSql(Path.Combine(Root(), "Content", "realms", "drift_lugian_wing.sql"));
            StringAssert.Contains(wing, "-- @owns: guid:1:0x70007E87-0x70007E96");

            var fragment = File.ReadAllText(Path.Combine(Root(), "Content", "wcid-registry.d", "guid-0x70007E86-r1.tsv"));
            StringAssert.StartsWith(fragment, "guid\t0x70007E86\t0x70007E86\t1\tthread-lures\t");
        }
    }
}
