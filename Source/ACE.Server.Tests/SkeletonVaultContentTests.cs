using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Content pins for the Skeleton Vault (wcid 1008900), the Drift Lock (wcid 1008901) and the vault's Marketplace
    /// placement (docs/superpowers/specs/2026-12-06-skeleton-vault-drift-lock-design.md). Pure file + regex parsing,
    /// same idiom as RareReissueContentTests.
    /// </summary>
    [TestClass]
    public class SkeletonVaultContentTests
    {
        private const string LockCode = "skeletonvault-1008900";

        [TestMethod]
        public void Vault_Sql_PinsChestTypeLockAndLookRows()
        {
            var text = Sql(1008900);

            StringAssert.Matches(text, new Regex(@"VALUES\s*\(\s*1008900\s*,\s*'[^']*'\s*,\s*20\s*,"), "weenie type must be 20 (Chest)");

            var ints = Rows(1008900, "weenie_properties_int");
            Assert.AreEqual("9999", Get(ints, 38), "ResistLockpick");
            Assert.AreEqual("48", Get(ints, 16), "ItemUseable (ViewedRemote)");
            Assert.IsFalse(ints.ContainsKey(81) || ints.ContainsKey(82) || ints.ContainsKey(83), "no generator ints 81-83");

            var bools = Rows(1008900, "weenie_properties_bool");
            Assert.AreEqual("True", Get(bools, 3), "Locked");
            Assert.AreEqual("True", Get(bools, 35), "DefaultLocked");
            Assert.AreEqual("True", Get(bools, 9108), "SkeletonVault");

            Assert.AreEqual(LockCode, Get(Rows(1008900, "weenie_properties_string"), 12), "LockCode");

            var textNoComments = StripComments(text);
            foreach (var (part, oldId, newId) in new[] { (0, "05002753", "05002712"), (0, "05002857", "05002713"), (1, "05002753", "05002712"), (1, "05002857", "05002713") })
                StringAssert.Matches(textNoComments, new Regex($@"\(\s*1008900\s*,\s*{part}\s*,\s*0x{oldId}\s*,\s*0x{newId}\s*\)", RegexOptions.IgnoreCase));

            Assert.AreEqual(4, Regex.Matches(textNoComments, @"\(\s*1008900\s*,\s*\d+\s*,\s*0x[0-9A-Fa-f]+\s*,\s*0x[0-9A-Fa-f]+\s*\)").Count, "exactly four texture rows");
            Assert.AreEqual("300", Get(Rows(1008900, "weenie_properties_float"), 11), "ResetInterval (five minutes)");
            Assert.IsFalse(textNoComments.Contains("weenie_properties_create_list"), "the vault carries no create list");
        }

        [TestMethod]
        public void Vault_LockCode_IsUniqueAcrossContent()
        {
            var root = ContentDir();
            var hits = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .Where(f => !f.Contains(Path.DirectorySeparatorChar + "node_modules" + Path.DirectorySeparatorChar))
                .Where(f => IsText(Path.GetExtension(f)))
                .Where(f => File.ReadAllText(f).Contains(LockCode))
                .ToList();

            Assert.AreEqual(1, hits.Count, "files containing the lock code: " + string.Join("; ", hits));
        }

        [TestMethod]
        public void VaultDyePool_EveryForkWcidIsAPerennialDye()
        {
            for (var wcid = ACE.Server.Entity.SkeletonVaultPayout.FirstForkDyeWcid; wcid <= ACE.Server.Entity.SkeletonVaultPayout.LastForkDyeWcid; wcid++)
            {
                StringAssert.Contains(Sql(wcid), "Perennial", $"wcid {wcid} name");
                var kind = Get(Rows(wcid, "weenie_properties_int"), 9111);
                Assert.IsTrue(kind == "1" || kind == "2", $"wcid {wcid} PerennialDyeKind {kind}");
            }
        }

        [TestMethod]
        public void DriftLock_Sql_PinsGemShape()
        {
            var text = Sql(1008901);
            StringAssert.Matches(text, new Regex(@"VALUES\s*\(\s*1008901\s*,\s*'[^']*'\s*,\s*38\s*,"), "weenie type must be 38 (Gem)");

            var ints = Rows(1008901, "weenie_properties_int");
            Assert.AreEqual("524296", Get(ints, 16), "ItemUseable");
            Assert.AreEqual("33039", Get(ints, 94), "TargetType");

            Assert.AreEqual("True", Get(Rows(1008901, "weenie_properties_bool"), 9107), "DriftLockItem");
            var dids = Rows(1008901, "weenie_properties_d_i_d");
            Assert.IsFalse(dids.ContainsKey(28), "no SpellDID: a spell would make the gem cast on use");
            Assert.IsFalse(dids.ContainsKey(38), "no UseCreateItem");
            Assert.AreEqual("0x06005A56", Get(dids, 8).ToUpperInvariant().Replace("0X", "0x"), "Icon: owner pick, retail Essence Lock");
            Assert.AreEqual("0x020018C6", Get(dids, 1).ToUpperInvariant().Replace("0X", "0x"), "Setup: retail Essence Lock");
            Assert.IsFalse(Sql(1008901).Contains("weenie_properties_position"), "no Destination position");
            Assert.AreEqual("0x06005B0C", Get(Rows(1008901, "weenie_properties_d_i_d"), 52).ToUpperInvariant().Replace("0X", "0x"), "IconUnderlay");
        }

        [TestMethod]
        public void Placement_Sql_PinsCellAndPosition()
        {
            var file = Path.Combine(ContentDir(), "placements", "marketplace_skeleton_vault.sql");
            Assert.IsTrue(File.Exists(file), "missing " + file);

            var text = StripComments(File.ReadAllText(file));
            StringAssert.Matches(text, new Regex(
                @"\(\s*1\s*,\s*0x701F5C20\s*,\s*1008900\s*,\s*0x01F50262\s*,\s*40\.059277\s*,\s*-117\.094505\s*,\s*6\.005\s*,\s*1\.0\s*,\s*0\.0\s*,\s*0\.0\s*,\s*0\.0\s*,\s*0\s*\)",
                RegexOptions.IgnoreCase));
        }

        // ---- helpers (same idiom as RareReissueContentTests) ----

        private static bool IsText(string ext) =>
            new[] { ".sql", ".json", ".tsv", ".md", ".txt", ".yml", ".yaml", ".js" }.Contains(ext.ToLowerInvariant());

        private static string StripComments(string text)
        {
            text = Regex.Replace(text, @"/\*.*?\*/", " ", RegexOptions.Singleline);
            return Regex.Replace(text, @"^\s*--.*$", " ", RegexOptions.Multiline);
        }

        private static string Get(Dictionary<int, string> rows, int prop)
        {
            Assert.IsTrue(rows.TryGetValue(prop, out var value), $"missing property {prop}");
            return value;
        }

        private static string Sql(uint wcid)
        {
            var dir = Path.Combine(ContentDir(), "sql", "weenies");
            var file = Directory.EnumerateFiles(dir, wcid + " *.sql", SearchOption.TopDirectoryOnly).FirstOrDefault();
            Assert.IsNotNull(file, $"no weenie SQL starting '{wcid} ' under {dir}");
            return StripComments(File.ReadAllText(file));
        }

        /// <summary>Rows of one table's INSERT blocks as type -> value text (strings unquoted; comments removed).</summary>
        private static Dictionary<int, string> Rows(uint wcid, string table)
        {
            var result = new Dictionary<int, string>();
            var text = Sql(wcid);

            foreach (Match block in Regex.Matches(text, @"INSERT\s+INTO\s+`" + table + @"`.*?;\s*$", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Multiline))
            {
                foreach (Match row in Regex.Matches(block.Value, @"\(\s*" + wcid + @"\s*,\s*(\d+)\s*,\s*('(?:[^']|'')*'|[^)]*?)\s*\)"))
                {
                    var value = row.Groups[2].Value.Trim();
                    if (value.StartsWith("'") && value.EndsWith("'") && value.Length >= 2)
                        value = value.Substring(1, value.Length - 2);
                    result[int.Parse(row.Groups[1].Value)] = value;
                }
            }

            return result;
        }

        private static string ContentDir()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);

            while (dir != null)
            {
                var candidate = Path.Combine(dir.FullName, "Content");

                if (Directory.Exists(Path.Combine(candidate, "sql", "weenies")))
                    return candidate;

                dir = dir.Parent;
            }

            Assert.Fail($"Could not find Content/sql/weenies by walking up from {AppContext.BaseDirectory}.");
            return null;
        }
    }
}
