using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

using ACE.Server.ThreadDungeons;
using ACE.Server.ThreadDungeons.Defs;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.ThreadDungeons
{
    /// <summary>
    /// Content pin for the eleven Encounter Lure reagents: the weenie SQL units and their attunement.json
    /// rows. Pure file parsing plus the shipped store, no database. The brief's invariants are pinned here
    /// in one place: WeenieType 51 (Stackable), ItemType 128 (Misc: the retail client crashes on login for any fork wcid with the 0x1000 SpellComponents bit, ComponentTracker::AddComponent @ 00586a20; the Raw Fragment's
    /// 0x1090 TargetType still offers it), Value == StackUnitValue == the price (2 Wayward, 4 typed, 8 Taut),
    /// neither Retained nor Bonded, StackSize 1 when present, and the thread-lures owner header.
    /// </summary>
    [TestClass]
    public class LureCatalogContentTests
    {
        private const int WeenieTypeStackable = 51;
        private const int ItemTypeMisc = 128;

        private const int IntItemType = 1;
        private const int IntMaxStackSize = 11;
        private const int IntStackSize = 12;
        private const int IntStackUnitValue = 15;
        private const int IntValue = 19;
        private const int IntBonded = 33;
        private const int IntAttuned = 114;
        private const int BoolRetained = 91;

        private static readonly string[] Kinds = { "shrine", "defense", "jump", "golem", "gamble" };

        /// <summary>wcid, kind (null = Wayward), taut, price. Catalog order, which is wcid order.</summary>
        private static readonly (uint Wcid, string Kind, bool Taut, int Price)[] Catalog =
            new[] { (1008700u, (string)null, false, 2) }
                .Concat(Kinds.Select((k, i) => (1008701u + (uint)i, k, false, 4)))
                .Concat(Kinds.Select((k, i) => (1008706u + (uint)i, k, true, 8)))
                .ToArray();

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

        private static string WeenieFile(uint wcid)
        {
            var root = FindRepoRoot();
            Assert.IsNotNull(root, $"Could not find Content/sql/weenies by walking up from {AppContext.BaseDirectory}.");
            var matches = Directory.GetFiles(Path.Combine(root, "Content", "sql", "weenies"), wcid + " *.sql");
            Assert.AreEqual(1, matches.Length, $"expected exactly one weenie file for wcid {wcid}");
            return matches[0];
        }

        /// <summary>Rows of one `weenie_properties_X` INSERT as (type, rawValue), by its table name.</summary>
        private static Dictionary<int, string> Rows(string sql, string table, uint wcid)
        {
            var m = Regex.Match(sql, @"INSERT INTO `" + table + @"`[^;]*;", RegexOptions.Singleline);
            var result = new Dictionary<int, string>();
            if (!m.Success) return result;
            foreach (Match r in Regex.Matches(m.Value, @"\(" + wcid + @",\s*(\d+),\s*([^)]*?)\)"))
                result[int.Parse(r.Groups[1].Value)] = r.Groups[2].Value.Trim();
            return result;
        }

        /// <summary>
        /// The 17 Raw Fragment weenies must target SpellComponents | Misc | Creature (0x1090 = 4240): Misc so a
        /// lure (ItemType 128) is targetable, SpellComponents so retail components still load, Creature for the press.
        /// </summary>
        [TestMethod]
        public void Every_Raw_Fragment_targets_SpellComponents_Misc_and_Creature()
        {
            var root = FindRepoRoot();
            Assert.IsNotNull(root, $"Could not find Content/sql/weenies by walking up from {AppContext.BaseDirectory}.");
            var files = Directory.GetFiles(Path.Combine(root, "Content", "sql", "weenies"), "*Raw Fragment*.sql");
            Assert.AreEqual(17, files.Length, "expected exactly 17 Raw Fragment weenies");

            const int IntTargetType = 94;
            const int Required = 0x1000 | 0x80 | 0x10;
            foreach (var file in files)
            {
                var wcid = uint.Parse(Path.GetFileName(file).Split(' ')[0]);
                // Not Rows(): a fragment carries a semicolon inside a comment, which ends Rows()'s INSERT match early.
                var m = Regex.Match(ReadSql(file), @"\(" + wcid + @",\s*" + IntTargetType + @",\s*(\d+)\)\s*/\* TargetType");
                Assert.IsTrue(m.Success, $"{Path.GetFileName(file)}: no TargetType row");
                var target = int.Parse(m.Groups[1].Value);
                Assert.AreEqual(Required, target & Required,
                    $"{Path.GetFileName(file)}: TargetType {target} must have the SpellComponents, Misc and Creature bits (4240)");
            }
        }

        [TestMethod]
        public void Every_lure_wcid_has_a_weenie_with_ItemType_Misc_and_its_price_value()
        {
            foreach (var entry in Catalog)
            {
                var file = WeenieFile(entry.Wcid);
                var sql = ReadSql(file);
                var label = $"{entry.Wcid} ({Path.GetFileName(file)})";

                StringAssert.Contains(sql, $"VALUES ({entry.Wcid}, 'ace{entry.Wcid}-", label);
                Assert.IsTrue(Regex.IsMatch(sql, @"VALUES \(" + entry.Wcid + @", 'ace\d+-[a-z0-9]+', " + WeenieTypeStackable + @", "),
                    $"{label}: WeenieType must be {WeenieTypeStackable} (Stackable)");
                StringAssert.Contains(sql, "-- @owner: thread-lures\n", label);
                StringAssert.Contains(sql, $"-- @owns: wcid:{entry.Wcid}\n", label);

                var ints = Rows(sql, "weenie_properties_int", entry.Wcid);
                Assert.AreEqual(ItemTypeMisc.ToString(), ints[IntItemType], $"{label}: ItemType");
                Assert.AreEqual(entry.Price.ToString(), ints[IntValue], $"{label}: Value");
                Assert.AreEqual(entry.Price.ToString(), ints[IntStackUnitValue], $"{label}: StackUnitValue");
                Assert.AreEqual("100", ints[IntMaxStackSize], $"{label}: MaxStackSize");
                if (ints.TryGetValue(IntStackSize, out var stackSize))
                    Assert.AreEqual("1", stackSize, $"{label}: StackSize must be 1 when set");
                Assert.IsFalse(ints.ContainsKey(IntBonded), $"{label}: must not be Bonded");
                Assert.IsFalse(ints.ContainsKey(IntAttuned), $"{label}: must not be Attuned");

                var bools = Rows(sql, "weenie_properties_bool", entry.Wcid);
                Assert.IsFalse(bools.ContainsKey(BoolRetained), $"{label}: must not be Retained");
            }
        }

        [TestMethod]
        public void Each_lure_weenie_is_named_and_described_from_the_catalog()
        {
            var names = new[]
            {
                "Lure of the Wayward Path", "Lure of the Wayfarer's Shrine", "Lure of the Elemental Pillar",
                "Lure of the Skyward Trial", "Lure of the Craftwork Golem", "Lure of the Gambler's Cache",
                "Taut Lure of the Wayfarer's Shrine", "Taut Lure of the Elemental Pillar", "Taut Lure of the Skyward Trial",
                "Taut Lure of the Craftwork Golem", "Taut Lure of the Gambler's Cache",
            };
            var store = ThreadDungeonStoreTests.LoadShipped();

            for (int i = 0; i < Catalog.Length; i++)
            {
                var entry = Catalog[i];
                var file = WeenieFile(entry.Wcid);
                Assert.AreEqual($"{entry.Wcid} {names[i]}.sql", Path.GetFileName(file));
                StringAssert.Contains(ReadSql(file), "'" + names[i].Replace("'", "''") + "') /* Name */");
                var plural = names[i].Replace("Lure of the", "Lures of the");
                StringAssert.Contains(ReadSql(file), "'" + plural.Replace("'", "''") + "') /* PluralName */");
                Assert.AreEqual(names[i], store.Attunement.Components[entry.Wcid].Name, "attunement row name");
            }
        }

        [TestMethod]
        public void The_shipped_lures_cover_wayward_five_typed_five_taut_and_no_peddler()
        {
            var store = ThreadDungeonStoreTests.LoadShipped();
            Assert.AreEqual(0, store.Diagnostics.Count, string.Join("\n", store.Diagnostics));

            var lures = store.Attunement.Components.Values.Where(c => c.Type == RawFragmentRules.LureType).ToList();
            Assert.AreEqual(11, lures.Count);
            CollectionAssert.AreEqual(Catalog.Select(e => e.Wcid).ToArray(), lures.Select(c => c.Wcid).OrderBy(w => w).ToArray());

            foreach (var c in lures)
            {
                Assert.AreEqual(1, c.Dose, $"{c.Wcid} dose");
                Assert.AreEqual(1, c.Limit, $"{c.Wcid} limit");
                Assert.AreEqual(1, c.Ops.Count, $"{c.Wcid} ops");
                Assert.AreEqual(AttunementOps.Lure, c.Ops[0].Op, $"{c.Wcid} op");
            }

            Assert.AreEqual(1, lures.Count(c => c.Ops[0].Kind == null && !c.Ops[0].Taut), "one Wayward");
            Assert.AreEqual(0, lures.Count(c => c.Ops[0].Kind == null && c.Ops[0].Taut), "no Taut Wayward");
            CollectionAssert.AreEquivalent(Kinds, lures.Where(c => c.Ops[0].Kind != null && !c.Ops[0].Taut).Select(c => c.Ops[0].Kind).ToArray());
            CollectionAssert.AreEquivalent(Kinds, lures.Where(c => c.Ops[0].Kind != null && c.Ops[0].Taut).Select(c => c.Ops[0].Kind).ToArray());
            Assert.IsFalse(lures.Any(c => c.Ops[0].Kind == "peddler"), "no Peddler Lure");
        }

        /// <summary>
        /// The refund table (ThreadLureRefund.Prices) is what a lost or bank-returned Lure credits: it must cover exactly
        /// the shipped lure components, and each entry must equal its weenie's Value (int 19) read straight from the SQL.
        /// </summary>
        [TestMethod]
        public void The_refund_price_table_matches_every_lure_weenies_value()
        {
            var store = ThreadDungeonStoreTests.LoadShipped();
            var shipped = store.Attunement.Components.Values.Where(c => c.Type == RawFragmentRules.LureType).Select(c => c.Wcid).OrderBy(w => w).ToArray();

            CollectionAssert.AreEqual(shipped, ThreadLureRefund.Prices.Keys.OrderBy(w => w).ToArray(), "one refund price per shipped Lure, and no other");

            foreach (var wcid in shipped)
            {
                var value = Rows(ReadSql(WeenieFile(wcid)), "weenie_properties_int", wcid)[IntValue];
                Assert.AreEqual(value, ThreadLureRefund.Prices[wcid].ToString(), $"{wcid}: refund price must equal the weenie Value");
                Assert.AreEqual(int.Parse(value), ThreadLureRefund.PriceOf(wcid));
            }

            Assert.IsNull(ThreadLureRefund.PriceOf(43901u), "a non-Lure wcid has no refund price");
        }

        [TestMethod]
        public void Each_lure_component_resolves_to_its_own_tag()
        {
            var store = ThreadDungeonStoreTests.LoadShipped();

            foreach (var entry in Catalog)
            {
                var tag = RawFragmentRules.ResolveLure(new List<(uint, int)> { (entry.Wcid, 1) }, store.Attunement);
                Assert.IsNotNull(tag, $"{entry.Wcid} must resolve");
                Assert.AreEqual(entry.Kind, tag.Kind, $"{entry.Wcid} kind");
                Assert.AreEqual(entry.Taut, tag.Taut, $"{entry.Wcid} taut");
                Assert.AreEqual(entry.Wcid, tag.Wcid, $"{entry.Wcid} wcid");
            }
        }

        [TestMethod]
        public void Every_lure_has_its_pinned_Icon_and_IconUnderlay_rows()
        {
            // wcid -> (Icon, IconUnderlay or null for no DID 52 row)
            var expected = new (uint Wcid, string Icon, string Underlay)[]
            {
                (1008700, "0x06002C9B", "0x0600335A"),
                (1008701, "0x06006B36", null),
                (1008702, "0x06006B38", null),
                (1008703, "0x06006B37", null),
                (1008704, "0x06006B08", null),
                (1008705, "0x06006B39", null),
                (1008706, "0x06006B36", "0x060067E8"),
                (1008707, "0x06006B38", "0x060067E8"),
                (1008708, "0x06006B37", "0x060067E8"),
                (1008709, "0x06006B08", "0x060067E8"),
                (1008710, "0x06006B39", "0x060067E8"),
            };
            foreach (var e in expected)
            {
                var dids = Rows(ReadSql(WeenieFile(e.Wcid)), "weenie_properties_d_i_d", e.Wcid);
                Assert.AreEqual(e.Icon, dids[8], $"{e.Wcid}: Icon");
                if (e.Underlay == null)
                    Assert.IsFalse(dids.ContainsKey(52), $"{e.Wcid}: must have no IconUnderlay row");
                else
                {
                    Assert.IsTrue(dids.ContainsKey(52), $"{e.Wcid}: missing IconUnderlay row");
                    Assert.AreEqual(e.Underlay, dids[52], $"{e.Wcid}: IconUnderlay");
                }
            }
        }
    }
}
