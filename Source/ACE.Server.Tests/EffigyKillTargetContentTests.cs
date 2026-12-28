using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Pins the Beast Effigy kill target (owner ruling 2026-12-18: 50 kills, was 100) on the SHIPPED weenie rows.
    /// The server reads the target off the token's MaxStructure (PropertyInt 91), so the number lives only in
    /// content. Pure file parsing of the committed SQL: no database, no PropertyManager, order independent.
    /// </summary>
    [TestClass]
    public class EffigyKillTargetContentTests
    {
        private const int KillTarget = 50;

        private static readonly int[] Effigies = { 1003152, 1003154, 1003155, 1003156, 1003903 };

        // pre-filled variants ship complete: Structure == MaxStructure
        private static readonly int[] PreFilled = { 1003154, 1003155, 1003156, 1003903 };

        [TestMethod]
        public void Every_effigy_weenie_requires_50_kills()
        {
            foreach (var wcid in Effigies)
                Assert.AreEqual(KillTarget, IntRow(wcid, 91), $"{wcid} MaxStructure");
        }

        [TestMethod]
        public void The_blank_effigy_starts_empty()
            => Assert.AreEqual(0, IntRow(1003152, 92), "1003152 Structure");

        [TestMethod]
        public void Prefilled_effigies_ship_complete_at_the_new_target()
        {
            foreach (var wcid in PreFilled)
                Assert.AreEqual(KillTarget, IntRow(wcid, 92), $"{wcid} Structure");
        }

        [TestMethod]
        public void The_blank_effigy_text_and_Vardo_do_not_promise_a_hundred()
        {
            var blank = File.ReadAllText(FindWeenieFile(1003152));
            StringAssert.Contains(blank, "killing blow on 50 of that creature");
            Assert.IsFalse(blank.Contains("blow on 100"), "1003152 LongDesc still says 100");

            var vardo = File.ReadAllText(FindWeenieFile(1003153));
            Assert.IsFalse(Regex.IsMatch(vardo, "[Hh]undred"), "Vardo still speaks of a hundred");
        }

        private static int IntRow(int wcid, int type)
        {
            var text = File.ReadAllText(FindWeenieFile(wcid));
            var m = Regex.Match(text, @"\(\s*" + wcid + @",\s*" + type + @",\s*(-?\d+)\)");

            Assert.IsTrue(m.Success, $"{wcid} has no PropertyInt {type} row");
            return int.Parse(m.Groups[1].Value);
        }

        private static string FindWeenieFile(int wcid)
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);

            while (dir != null)
            {
                var weenies = Path.Combine(dir.FullName, "Content", "sql", "weenies");

                if (Directory.Exists(weenies))
                {
                    var file = Directory.EnumerateFiles(weenies, wcid + " *.sql").OrderBy(f => f, StringComparer.Ordinal).FirstOrDefault();
                    Assert.IsNotNull(file, $"No unit under {weenies} starts with '{wcid} '.");
                    return file;
                }

                dir = dir.Parent;
            }

            Assert.Fail($"Could not locate Content/sql/weenies by walking up from {AppContext.BaseDirectory}.");
            return null;
        }
    }
}
