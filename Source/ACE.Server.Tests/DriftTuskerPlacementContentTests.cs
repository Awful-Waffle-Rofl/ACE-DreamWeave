using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Content guards for the Drift Tusker Den placement (drift-tusker-den). Reads the generator weenies, the
    /// exit portal, the clusterplan-generated realm-1 unit and the prod exclude list straight from Content/,
    /// so no database, dat or world is needed. Modelled on <see cref="LugianDungeonPlacementContentTests"/>.
    /// </summary>
    [TestClass]
    public class DriftTuskerPlacementContentTests
    {
        private const int Emberfist = 1009280, Frostfist = 1009281, Emberhurler = 1009282, Frosthurler = 1009283, Boss = 1009284;
        private const int ClusterGen = 1009290, BossGen = 1009291, ExitWcid = 1009293;
        private const string Unit = "realms/drift_tusker_den.sql";
        private const long GuidLow = 0x7586F079, GuidHigh = 0x7586FFFF;
        private const double DropX = 260, DropY = -170, DropZ = 0.006;

        private static string RepoRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);

            while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "Content", "sql", "weenies")))
                dir = dir.Parent;

            Assert.IsNotNull(dir, $"Could not find Content/sql/weenies by walking up from {AppContext.BaseDirectory}");

            return dir.FullName;
        }

        private static string WeenieText(int wcid)
        {
            var dir = Path.Combine(RepoRoot(), "Content", "sql", "weenies");
            var files = Directory.GetFiles(dir, wcid + " *.sql");
            Assert.AreEqual(1, files.Length, $"expected exactly one weenie file for wcid {wcid} in {dir}");
            return File.ReadAllText(files[0]);
        }

        private static string UnitText() => File.ReadAllText(Path.Combine(RepoRoot(), "Content", Unit));

        /// <summary>The text of one INSERT block (from its table name to its terminating semicolon).</summary>
        private static string Block(string sql, string table)
        {
            var m = Regex.Match(sql, "INSERT INTO `" + table + "`.*?;\\s*(?:\\r?\\n|$)", RegexOptions.Singleline);
            return m.Success ? m.Value : "";
        }

        /// <summary>(type, value) pairs of a weenie_properties_{int,float,bool,...} block.</summary>
        private static Dictionary<int, string> Props(string sql, string table)
        {
            var map = new Dictionary<int, string>();
            foreach (Match m in Regex.Matches(Block(sql, table), @"\(\d+,\s*(\d+),\s*([^\s)]+(?: [^)\s]+)?)\s*\)"))
                map[int.Parse(m.Groups[1].Value)] = m.Groups[2].Value.Trim();
            return map;
        }

        private sealed class Profile
        {
            public int ObjectId, Probability, Wcid, Delay, Init, Max, When, Where;
            public string Tail;
        }

        private static List<Profile> Profiles(string sql)
        {
            var rows = new List<Profile>();
            foreach (Match m in Regex.Matches(Block(sql, "weenie_properties_generator"),
                @"\((\d+),\s*(-?\d+),\s*(\d+),\s*(\d+),\s*(\d+),\s*(\d+),\s*(\d+),\s*(\d+),([^)]*)\)"))
            {
                rows.Add(new Profile
                {
                    ObjectId = int.Parse(m.Groups[1].Value),
                    Probability = int.Parse(m.Groups[2].Value),
                    Wcid = int.Parse(m.Groups[3].Value),
                    Delay = int.Parse(m.Groups[4].Value),
                    Init = int.Parse(m.Groups[5].Value),
                    Max = int.Parse(m.Groups[6].Value),
                    When = int.Parse(m.Groups[7].Value),
                    Where = int.Parse(m.Groups[8].Value),
                    Tail = Regex.Replace(m.Groups[9].Value, @"\s+", ""),
                });
            }
            return rows;
        }

        /// <summary>stack_Size, palette, shade, cell, origin and angles: scatter at the generator, no offset.</summary>
        private const string ProfileTail = "-1,0,0,0,0,0,0,1,0,0,0";

        private static string WeenieType(string sql)
        {
            var m = Regex.Match(sql, @"VALUES \(\d+, '[^']*', (\d+),");
            Assert.IsTrue(m.Success, "no weenie row");
            return m.Groups[1].Value;
        }

        /// <summary>The clone carries the same value as its source for each listed property type, and no row for another wcid.</summary>
        private static void AssertSameAsSource(int wcid, int source, string table, params int[] types)
        {
            var clone = Props(WeenieText(wcid), table);
            var original = Props(WeenieText(source), table);

            foreach (var type in types)
            {
                Assert.IsTrue(original.ContainsKey(type), source + " has no " + table + " " + type);
                Assert.AreEqual(original[type], clone.GetValueOrDefault(type), wcid + ": " + table + " " + type);
            }
        }

        private static void AssertSameBools(int wcid, int source)
        {
            var original = Props(WeenieText(source), "weenie_properties_bool");
            Assert.IsTrue(original.Count > 0, "no bools parsed from " + source);
            CollectionAssert.AreEquivalent(original.ToList(), Props(WeenieText(wcid), "weenie_properties_bool").ToList(), wcid + ": bools");
        }

        private static void AssertOwnRows(int wcid)
        {
            var ids = Regex.Matches(WeenieText(wcid), @"^\s*(?:VALUES|,)\s*\((\d+),", RegexOptions.Multiline).Select(m => m.Groups[1].Value).ToList();
            Assert.IsTrue(ids.Count > 0, "no rows parsed from " + wcid);
            Assert.IsTrue(ids.All(i => i == wcid.ToString(CultureInfo.InvariantCulture)), wcid + ": a row belongs to another wcid");
        }

        private static void AssertGeneratorClone(int wcid, int source)
        {
            Assert.AreEqual(WeenieType(WeenieText(source)), WeenieType(WeenieText(wcid)), wcid + ": weenie type");
            AssertSameAsSource(wcid, source, "weenie_properties_int", 93);
            AssertSameAsSource(wcid, source, "weenie_properties_d_i_d", 1);
            AssertSameBools(wcid, source);
            AssertOwnRows(wcid);
        }

        private sealed class Row
        {
            public int Realm, Wcid;
            public long Guid, Cell;
            public double X, Y, Z;

            public double DistanceTo(double x, double y, double z) => Math.Sqrt((X - x) * (X - x) + (Y - y) * (Y - y) + (Z - z) * (Z - z));
        }

        private static List<Row> UnitRows()
        {
            var rows = new List<Row>();
            foreach (Match m in Regex.Matches(UnitText(),
                @"^\s*(?:VALUES\s*)?\((\d+),\s*0x([0-9A-Fa-f]{8}),\s*(\d+),\s*0x([0-9A-Fa-f]{8}),\s*(-?[\d.]+),\s*(-?[\d.]+),\s*(-?[\d.]+),", RegexOptions.Multiline))
            {
                rows.Add(new Row
                {
                    Realm = int.Parse(m.Groups[1].Value),
                    Guid = long.Parse(m.Groups[2].Value, NumberStyles.HexNumber),
                    Wcid = int.Parse(m.Groups[3].Value),
                    Cell = long.Parse(m.Groups[4].Value, NumberStyles.HexNumber),
                    X = double.Parse(m.Groups[5].Value, CultureInfo.InvariantCulture),
                    Y = double.Parse(m.Groups[6].Value, CultureInfo.InvariantCulture),
                    Z = double.Parse(m.Groups[7].Value, CultureInfo.InvariantCulture),
                });
            }
            Assert.IsTrue(rows.Count > 0, "parsed no rows from " + Unit);
            return rows;
        }

        private static void AssertGeneratorShape(string sql, string max, string radius)
        {
            var ints = Props(sql, "weenie_properties_int");
            var floats = Props(sql, "weenie_properties_float");

            Assert.AreEqual(max, ints.GetValueOrDefault(81), "MaxGeneratedObjects (81)");
            Assert.AreEqual(max, ints.GetValueOrDefault(82), "InitGeneratedObjects (82)");
            Assert.IsFalse(ints.ContainsKey(142), "GeneratorTimeType (142) must be absent");
            Assert.AreEqual("60", floats.GetValueOrDefault(41), "RegenerationInterval (41)");
            Assert.AreEqual("30", floats.GetValueOrDefault(121), "GeneratorInitialDelay (121)");
            Assert.AreEqual(radius, floats.GetValueOrDefault(43), "GeneratorRadius (43)");
            Assert.IsFalse(Props(sql, "weenie_properties_string").ContainsKey(34), "GeneratorEvent (34) must be absent");
            Assert.IsTrue(Props(sql, "weenie_properties_d_i_d").ContainsKey(1), "a generator with no Setup never enters the world");
        }

        [TestMethod]
        public void ClusterGenerator_IsTwoTwoOneOne()
        {
            var sql = WeenieText(ClusterGen);
            AssertGeneratorShape(sql, "6", "3");
            AssertGeneratorClone(ClusterGen, 1008464);

            var profiles = Profiles(sql);
            CollectionAssert.AreEqual(new[] { Emberfist, Frostfist, Emberhurler, Frosthurler }, profiles.Select(p => p.Wcid).ToArray(), "profile wcids");
            CollectionAssert.AreEqual(new[] { 2, 2, 1, 1 }, profiles.Select(p => p.Init).ToArray(), "initCreate");
            CollectionAssert.AreEqual(new[] { 2, 2, 1, 1 }, profiles.Select(p => p.Max).ToArray(), "maxCreate");

            foreach (var p in profiles)
            {
                Assert.AreEqual(-1, p.Probability, "every profile probability -1 (all spawn)");
                Assert.AreEqual(300, p.Delay, "delay 300");
                Assert.AreEqual(1, p.When, "whenCreate 1 (Destruction)");
                Assert.AreEqual(2, p.Where, "whereCreate 2 (Scatter)");
                Assert.AreEqual(ClusterGen, p.ObjectId);
                Assert.AreEqual(ProfileTail, p.Tail, "profile row tail");
            }
        }

        [TestMethod]
        public void BossGenerator_IsOneSlotFifteenMinutes_Radius0()
        {
            var sql = WeenieText(BossGen);
            AssertGeneratorShape(sql, "1", "0");   // radius 0: the boss stands on the placed spot
            AssertGeneratorClone(BossGen, 1008465);

            var p = Profiles(sql).Single();
            Assert.AreEqual(Boss, p.Wcid);
            Assert.AreEqual(-1, p.Probability);
            Assert.AreEqual(1, p.Init);
            Assert.AreEqual(1, p.Max);
            Assert.AreEqual(900, p.Delay, "15 minute respawn");
            Assert.AreEqual(1, p.When);
            Assert.AreEqual(2, p.Where);
            Assert.AreEqual(BossGen, p.ObjectId);
            Assert.AreEqual(ProfileTail, p.Tail, "profile row tail");
        }

        [TestMethod]
        public void ExitPortal_ReturnsToTheDriftInRealmOne()
        {
            var sql = WeenieText(ExitWcid);
            var ints = Props(sql, "weenie_properties_int");

            Assert.AreEqual("7", WeenieType(sql), "exit is a Portal weenie (type 7)");
            Assert.AreEqual(WeenieType(WeenieText(1008469)), WeenieType(sql), "weenie type");
            AssertSameAsSource(ExitWcid, 1008469, "weenie_properties_int", 16, 93, 111);
            AssertSameAsSource(ExitWcid, 1008469, "weenie_properties_d_i_d", 1);
            AssertSameBools(ExitWcid, 1008469);
            AssertOwnRows(ExitWcid);
            Assert.AreEqual("1", ints.GetValueOrDefault(9022), "PortalRealm (9022)");
            Assert.IsFalse(ints.ContainsKey(86), "exit has no MinLevel gate");
            Assert.IsFalse(ints.ContainsKey(87), "exit has no MaxLevel gate");
            StringAssert.Matches(Block(sql, "weenie_properties_position"),
                new Regex(@"\(1009293,\s*2,\s*0x0007012F,\s*58,\s*-20,\s*0\.005,\s*0\.707107,\s*0,\s*0,\s*-0\.707107\)"),
                "Destination 0x0007012F [58 -20 0.005] facing east");
        }

        [TestMethod]
        public void Unit_IsRealmOneBlockScopedWithGuidsInTheReservation()
        {
            var sql = UnitText();

            StringAssert.Contains(sql, "-- @owner: drift-tusker-den");
            StringAssert.Contains(sql, "-- @owns: block:1:0x586F");

            var code = Regex.Replace(sql, @"/\*.*?\*/|--[^\r\n]*", "", RegexOptions.Singleline);
            var statements = code.Split(';').Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
            CollectionAssert.AreEqual(new[]
            {
                "DELETE FROM `landblock_instance_link_realm` WHERE `realm_id` = 1 AND `parent_GUID` IN (SELECT `guid` FROM `landblock_instance_realm` WHERE `realm_id` = 1 AND (`obj_Cell_Id` >> 16) = 0x586F)",
                "DELETE FROM `landblock_instance_realm` WHERE `realm_id` = 1 AND (`obj_Cell_Id` >> 16) = 0x586F",
            }, statements.Take(2).ToArray(), "link rows then instance rows, both scoped to realm 1 and the block");
            Assert.IsTrue(statements.Skip(2).All(s => s.StartsWith("INSERT INTO `landblock_instance_realm`", StringComparison.Ordinal)),
                "every other statement is a realm instance insert");
            Assert.AreEqual(UnitRows().Count, statements.Count - 2, "one parsed row per insert");

            var rows = UnitRows();

            foreach (var r in rows)
            {
                Assert.AreEqual(1, r.Realm, "realm 1 only (guid " + r.Guid.ToString("X8") + ")");
                Assert.IsTrue(r.Guid >= GuidLow && r.Guid <= GuidHigh, "guid " + r.Guid.ToString("X8") + " outside the reservation");
                Assert.AreEqual(0x586FL, r.Cell >> 16, "cell " + r.Cell.ToString("X8") + " outside the block");
            }

            Assert.AreEqual(rows.Count, rows.Select(r => r.Guid).Distinct().Count(), "guids unique");
        }

        [TestMethod]
        public void Unit_Places64Packs_1Boss_2Exits_NoEscorts()
        {
            var rows = UnitRows();

            Assert.AreEqual(64, rows.Count(r => r.Wcid == ClusterGen), "packs");
            Assert.AreEqual(1, rows.Count(r => r.Wcid == BossGen), "boss rows");
            Assert.AreEqual(2, rows.Count(r => r.Wcid == ExitWcid), "exit rows");
            Assert.AreEqual(67, rows.Count, "no other rows in the unit");

            var boss = rows.Single(r => r.Wcid == BossGen);
            Assert.AreEqual(0, rows.Count(r => r.Wcid == ClusterGen && r.DistanceTo(boss.X, boss.Y, boss.Z) <= 10.0), "no escort packs beside the boss");
        }

        [TestMethod]
        public void Packs_AreAtLeast15Point5MetresApartInAStraightLine()
        {
            var packs = UnitRows().Where(r => r.Wcid == ClusterGen).ToList();
            Assert.IsTrue(packs.Count > 1, "no packs parsed");

            for (var i = 0; i < packs.Count; i++)
                for (var j = i + 1; j < packs.Count; j++)
                    Assert.IsTrue(packs[i].DistanceTo(packs[j].X, packs[j].Y, packs[j].Z) >= 15.5,
                        "packs " + packs[i].Guid.ToString("X8") + " and " + packs[j].Guid.ToString("X8") + " are closer than 15.5 m");
        }

        [TestMethod]
        public void Exits_AreSixMetresFromTheDrop_AndFifteenFromEveryPack()
        {
            var rows = UnitRows();
            var packs = rows.Where(r => r.Wcid == ClusterGen).ToList();
            var exits = rows.Where(r => r.Wcid == ExitWcid).ToList();
            Assert.IsTrue(packs.Count > 0 && exits.Count > 0, "parsed no packs or no exits");

            foreach (var e in exits)
            {
                Assert.IsTrue(e.DistanceTo(DropX, DropY, DropZ) >= 6.0, "exit " + e.Guid.ToString("X8") + " is within 6 m of the drop");
                foreach (var p in packs)
                    Assert.IsTrue(e.DistanceTo(p.X, p.Y, p.Z) >= 15.0,
                        "exit " + e.Guid.ToString("X8") + " is within 15 m of pack " + p.Guid.ToString("X8"));
            }
        }

        private static void AssertRow(List<Row> rows, long guid, int wcid, long cell, double x, double y, double z)
        {
            var row = rows.Single(r => r.Guid == guid);
            var name = guid.ToString("X8");

            Assert.AreEqual(wcid, row.Wcid, name + ": wcid");
            Assert.AreEqual(cell, row.Cell, name + ": cell");
            Assert.AreEqual(x, row.X, 0.0001, name + ": x");
            Assert.AreEqual(y, row.Y, 0.0001, name + ": y");
            Assert.AreEqual(z, row.Z, 0.0001, name + ": z");
        }

        [TestMethod]
        public void BossAndExits_SitWhereTheyWerePlaced()
        {
            var rows = UnitRows();

            AssertRow(rows, 0x7586FFFF, BossGen, 0x586F0101, 224.628998, -238.972916, -17.995);
            // the owner's facing: angles W X Y Z on the boss row, which the scattered boss inherits
            StringAssert.Contains(UnitText(), "-17.995, -0.7142, 0, 0, -0.699942, 0); /* BOSS boss generator 1009291 */");
            AssertRow(rows, 0x7586FFBC, ExitWcid, 0x586F017D, 80, -66.7141, -0.063);
            AssertRow(rows, 0x7586FFBB, ExitWcid, 0x586F02AA, 266.5, -170, 0.005);
        }

        [TestMethod]
        public void FirstPack_SitsAtTheBossSpotTheToolChose()
        {
            // owner, 2026-12-24: C01 and the boss swapped rooms
            AssertRow(UnitRows(), 0x7586FFFE, ClusterGen, 0x586F01B2, 121, -11, 0.01);
        }

        [TestMethod]
        public void MovedPacks_SitWhereAllSixSpawn()
        {
            // moved 1 to 2 m off spots where one creature could fail its first spawn; C60 is also in the raised list below
            var rows = UnitRows();

            AssertRow(rows, 0x7586FFE8, ClusterGen, 0x586F01F5, 161.62, -147, 1.705);   // C23
            AssertRow(rows, 0x7586FFDE, ClusterGen, 0x586F027F, 252.62, -91, 1.705);    // C33
            AssertRow(rows, 0x7586FFD7, ClusterGen, 0x586F01E4, 141.62, -203, 1.705);   // C40
            AssertRow(rows, 0x7586FFCF, ClusterGen, 0x586F0253, 217.62, -67, 2.005);    // C48
            AssertRow(rows, 0x7586FFCD, ClusterGen, 0x586F0197, 102.62, -119, 1.705);   // C50
            AssertRow(rows, 0x7586FFC8, ClusterGen, 0x586F019A, 101.62, -143, 1.705);   // C55
            AssertRow(rows, 0x7586FFC4, ClusterGen, 0x586F018B, 91.62, -177, 1.705);    // C59
            AssertRow(rows, 0x7586FFC3, ClusterGen, 0x586F021F, 193.62, -108, 1.705);   // C60
        }

        [TestMethod]
        public void RaisedPacks_SitAtTheHeightsWhereTheGeneratorSpawns()
        {
            // The planner's floor height fails the server's placement check in these eight cells; see the unit header.
            var rows = UnitRows();

            AssertRow(rows, 0x7586FFF7, ClusterGen, 0x586F0182, 82.62, -193, 1.705);    // C08
            AssertRow(rows, 0x7586FFE6, ClusterGen, 0x586F01E5, 142.62, -223, 1.205);   // C25
            AssertRow(rows, 0x7586FFD9, ClusterGen, 0x586F018F, 100.62, 3, 1.705);      // C38
            AssertRow(rows, 0x7586FFD8, ClusterGen, 0x586F0191, 100.62, -23, 1.705);    // C39
            AssertRow(rows, 0x7586FFD4, ClusterGen, 0x586F0248, 208.62, -133, 1.705);   // C43
            AssertRow(rows, 0x7586FFC3, ClusterGen, 0x586F021F, 193.62, -108, 1.705);   // C60
            AssertRow(rows, 0x7586FFC2, ClusterGen, 0x586F013C, 40.62, -77, 1.705);     // C61
            AssertRow(rows, 0x7586FFBD, ClusterGen, 0x586F0139, 40.62, -47, 1.705);     // C66
        }

        [TestMethod]
        public void Unit_ShipsToProd()
        {
            var lines = File.ReadAllLines(Path.Combine(RepoRoot(), "Content", "prod-manifest-exclude.txt")).Select(l => l.Trim()).ToList();
            CollectionAssert.DoesNotContain(lines, "Content/" + Unit);
        }
    }
}
