using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Guard: no fork weenie (class id >= 1000000, the custom range governed by Content/wcid-registry.d) may carry
    /// ItemType bit 0x1000 (SpellComponents). The retail client, for any owned item with that bit, runs
    /// ComponentTracker::AddComponent @ 00586a20 -> DetermineComponentCategory @ 00585f50 ->
    /// SpellComponentTable::WCIDtoSCID @ 005bc240; a wcid its dat map does not know yields
    /// Undef_SpellComponentCategory (8), which indexes the 7-entry componentLists out of bounds and crashes the
    /// client on every login while the item is held. Real case (2026-12-04): the Encounter Lures (1008700-1008710).
    /// Pure file parsing of Content/sql/weenies, no database.
    /// </summary>
    [TestClass]
    public class ClientCrashItemTypeContentTests
    {
        private const int CustomWcidFloor = 1000000;
        private const int IntItemType = 1;
        private const int SpellComponentsBit = 0x1000;

        [TestMethod]
        public void No_fork_weenie_carries_the_SpellComponents_ItemType_bit()
        {
            var weenies = FindWeeniesDir();
            Assert.IsNotNull(weenies, "Could not find Content/sql/weenies by walking up from " + AppContext.BaseDirectory);

            var intBlock = new Regex(@"INSERT INTO `weenie_properties_int`.*?;[ \t]*(\r?\n|$)", RegexOptions.Singleline);
            var row = new Regex(@"\(\s*(\d+)\s*,\s*(\d+)\s*,\s*(-?\d+)\s*\)");

            var dirs = new List<string> { weenies };
            var patches = Path.Combine(Path.GetDirectoryName(weenies), "patches");
            if (Directory.Exists(patches)) dirs.Add(patches);

            var offenders = new List<string>();
            var scanned = 0;
            foreach (var file in dirs.SelectMany(d => Directory.EnumerateFiles(d, "*.sql")))
            {
                var sql = File.ReadAllText(file);
                foreach (Match block in intBlock.Matches(sql))
                {
                    foreach (Match r in row.Matches(block.Value))
                    {
                        if (long.Parse(r.Groups[1].Value) < CustomWcidFloor) continue;
                        if (int.Parse(r.Groups[2].Value) != IntItemType) continue;
                        scanned++;
                        var itemType = long.Parse(r.Groups[3].Value);
                        if ((itemType & SpellComponentsBit) != 0)
                            offenders.Add($"wcid {r.Groups[1].Value} ({Path.GetFileName(file)}): ItemType {itemType} has the 0x1000 SpellComponents bit");
                    }
                }
            }

            Assert.IsTrue(scanned > 100, $"Sanity: expected to scan many fork weenies, scanned {scanned}");
            Assert.AreEqual(0, offenders.Count,
                "The retail client crashes on login when a player holds a fork wcid with ItemType bit 0x1000 " +
                "(ComponentTracker::AddComponent @ 00586a20 indexes componentLists out of bounds for an unknown " +
                "spell-component wcid). Use ItemType Misc (128) and widen any TargetType instead:\n" +
                string.Join("\n", offenders));
        }

        private static string FindWeeniesDir()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                var candidate = Path.Combine(dir.FullName, "Content", "sql", "weenies");
                if (Directory.Exists(candidate) && Directory.EnumerateFiles(candidate, "*.sql").Any())
                    return candidate;
                dir = dir.Parent;
            }
            return null;
        }
    }
}
