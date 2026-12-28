using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.RegularExpressions;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Common;
using ACE.DatLoader;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Physics;
using ACE.Server.Physics.Common;
using ACE.Server.Physics.Managers;
using ACE.Server.WorldObjects;

using Position = ACE.Entity.Position;

namespace ACE.Server.Tests
{
    /// <summary>
    /// First spawn of the Drift Tusker Den generators, through the server's own placement code on the client dats:
    /// WorldObject.InitPhysicsObj and AddPhysicsObj (the two calls Landblock.AddWorldObject makes). The scatter setup in
    /// Load is a copy of GeneratorProfile.Spawn_Scatter, not a call to it, without the profile's X/Y/Z offsets (Load
    /// asserts that they are zero), so a change to that method has to be copied here. It matters because a first spawn that fails is never retried until the
    /// landblock reloads (GeneratorProfile.Spawn). Bodies of one load stay in the world while the next one is placed, so
    /// pack members collide with each other. Not modelled: the heartbeat that queues the spawns, and anything already
    /// standing in a live landblock.
    /// </summary>
    [TestClass]
    [TestCategory("RequiresDatFiles")]
    [TestCategory("Slow")]
    public class DriftTuskerSpawnDatTests
    {
        private const int ClusterGen = 1009290, BossGen = 1009291, Boss = 1009284;
        private const uint Block = 0x586FFFFF;

        private static readonly object initLock = new object();
        private static bool initialized;
        private static string skipReason;
        private static uint nextGuid = 0x7F1E0001;

        private sealed class Row
        {
            public long Guid;
            public int Wcid;
            public uint Cell;
            public float X, Y, Z, Qw, Qx, Qy, Qz;
        }

        private static string Content(params string[] parts)
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "Content", "sql", "weenies")))
                dir = dir.Parent;
            Assert.IsNotNull(dir, "Content not found");
            return Path.Combine(new[] { dir.FullName, "Content" }.Concat(parts).ToArray());
        }

        private static string Strip(string sql) => Regex.Replace(sql, @"/\*.*?\*/|--[^\r\n]*", "", RegexOptions.Singleline);

        private static string WeenieSql(int wcid) => Strip(File.ReadAllText(Directory.GetFiles(Content("sql", "weenies"), wcid + " *.sql").Single()));

        private static float F(string s) => float.Parse(s, CultureInfo.InvariantCulture);

        private static List<string[]> Rows(string sql, string table)
        {
            var m = Regex.Match(sql, "INSERT INTO `" + table + "`[^;]*?VALUES(.*?);", RegexOptions.Singleline);
            if (!m.Success) return new List<string[]>();
            return Regex.Matches(m.Groups[1].Value, @"\(((?:'(?:[^']|'')*'|[^()'])*)\)")
                .Select(r => r.Groups[1].Value.Split(',').Select(v => v.Trim()).ToArray()).ToList();
        }

        private static uint U(string s) => s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? Convert.ToUInt32(s.Substring(2), 16) : uint.Parse(s, CultureInfo.InvariantCulture);

        private static readonly Dictionary<int, Weenie> weenies = new Dictionary<int, Weenie>();

        /// <summary>The rows placement reads: type, ints, bools, floats and data ids, from the committed weenie SQL.</summary>
        private static Weenie LoadWeenie(int wcid)
        {
            if (weenies.TryGetValue(wcid, out var cached)) return cached;

            var sql = WeenieSql(wcid);
            var type = Regex.Match(sql, $@"VALUES \({wcid}, '[^']*', (\d+),");
            Assert.IsTrue(type.Success, "no weenie row for " + wcid);

            var weenie = new Weenie
            {
                WeenieClassId = (uint)wcid,
                ClassName = "drifttusker" + wcid,
                WeenieType = (WeenieType)int.Parse(type.Groups[1].Value),
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "w" + wcid } },
                PropertiesInt = Rows(sql, "weenie_properties_int").ToDictionary(r => (PropertyInt)int.Parse(r[1]), r => int.Parse(r[2])),
                PropertiesBool = Rows(sql, "weenie_properties_bool").ToDictionary(r => (PropertyBool)int.Parse(r[1]), r => r[2] == "True"),
                PropertiesFloat = Rows(sql, "weenie_properties_float").ToDictionary(r => (PropertyFloat)int.Parse(r[1]), r => (double)F(r[2])),
                PropertiesDID = Rows(sql, "weenie_properties_d_i_d").Where(r => r[1] == "1" || r[1] == "2").ToDictionary(r => (PropertyDataId)int.Parse(r[1]), r => U(r[2])),
            };
            return weenies[wcid] = weenie;
        }

        private static WorldObject Make(int wcid)
        {
            var weenie = LoadWeenie(wcid);
            TestGameTables.EnsureInitialized();
            var guid = new ObjectGuid(nextGuid++);
            return weenie.WeenieType == WeenieType.Creature ? new Creature(weenie, guid) : new GenericObject(weenie, guid);
        }

        private static List<Row> UnitRows()
        {
            var sql = Strip(File.ReadAllText(Content("realms", "drift_tusker_den.sql")));
            return Regex.Matches(sql, @"VALUES \(1, 0x([0-9A-Fa-f]{8}), (\d+), 0x([0-9A-Fa-f]{8}), ([^)]*)\)")
                .Select(m =>
                {
                    var v = m.Groups[4].Value.Split(',').Select(s => s.Trim()).ToArray();
                    return new Row
                    {
                        Guid = Convert.ToInt64(m.Groups[1].Value, 16),
                        Wcid = int.Parse(m.Groups[2].Value),
                        Cell = Convert.ToUInt32(m.Groups[3].Value, 16),
                        X = F(v[0]), Y = F(v[1]), Z = F(v[2]), Qw = F(v[3]), Qx = F(v[4]), Qy = F(v[5]), Qz = F(v[6]),
                    };
                }).ToList();
        }

        private static Position At(uint cell, float x, float y, float z, float qw, float qz) => new Position(cell, x, y, z, 0, 0, qz, qw, 0);

        private static Position At(Row r) => new Position(r.Cell, r.X, r.Y, r.Z, r.Qx, r.Qy, r.Qz, r.Qw, 0);

        private static bool Spawn(WorldObject wo)
        {
            wo.InitPhysicsObj();
            return wo.AddPhysicsObj();
        }

        private sealed class Trial
        {
            public bool GeneratorLoaded;
            public int Children, Failed;
            public Position GeneratorAt;
            public List<Position> Spawned = new List<Position>();
        }

        /// <summary>
        /// One landblock load of one generator: the generator enters the world at its row, then every init_Create slot of
        /// every profile spawns once through GeneratorProfile.Spawn_Scatter's own steps (generator position, +0.05 m,
        /// RandomScatter with GeneratorRadius) and the server's AddPhysicsObj. Bodies stay until the trial ends.
        /// </summary>
        private static Trial Load(int generatorWcid, Position row)
        {
            var trial = new Trial();
            var live = new List<WorldObject>();
            try
            {
                var generator = Make(generatorWcid);
                generator.Location = new Position(row);
                if (!Spawn(generator)) return trial;
                live.Add(generator);
                trial.GeneratorLoaded = true;
                trial.GeneratorAt = new Position(generator.Location);

                var radius = (float)(generator.GetProperty(PropertyFloat.GeneratorRadius) ?? 0);

                foreach (var p in Rows(WeenieSql(generatorWcid), "weenie_properties_generator"))
                {
                    Assert.AreEqual("2", p[7], "only Scatter profiles are modelled");
                    CollectionAssert.AreEqual(new[] { "0", "0", "0", "0" }, p.Skip(11).Take(4).ToArray(), "profile cell and X/Y/Z offsets, which this copy of Spawn_Scatter ignores");
                    for (var i = 0; i < int.Parse(p[4]); i++)
                    {
                        var child = Make(int.Parse(p[2]));
                        child.Location = new Position(generator.Location);
                        child.Location.PositionZ += 0.05f;
                        child.ScatterPos = new SetPosition(new ACE.Server.Physics.Common.Position(child.Location), SetPositionFlags.RandomScatter, radius, 0);
                        trial.Children++;
                        if (Spawn(child))
                        {
                            live.Add(child);
                            trial.Spawned.Add(new Position(child.Location));
                        }
                        else
                            trial.Failed++;
                        child.ScatterPos = null;
                    }
                }
                return trial;
            }
            finally
            {
                foreach (var wo in live)
                    wo.PhysicsObj?.DestroyObject();
            }
        }

        /// <summary>Loads of the generator at <paramref name="row"/> in which at least one first spawn failed.</summary>
        private static int LoadsWithAHole(int generatorWcid, Position row, int attempts, Action<Trial> check = null)
        {
            var holes = 0;
            for (var i = 0; i < attempts; i++)
            {
                var trial = Load(generatorWcid, row);
                Assert.IsTrue(trial.GeneratorLoaded, "the generator itself did not enter the world at " + row.ToLOCString());
                Assert.IsTrue(trial.Children > 0, "the generator has no profiles to spawn");
                if (trial.Failed > 0) holes++;
                check?.Invoke(trial);
            }
            return holes;
        }

        private static Position ControlSpot => At(0x586F02B7, 30, -50, 6, 1, 0);

        [TestMethod]
        public void Boss_SpawnsOnEveryFirstAttempt_OnTheRowItself()
        {
            RequireDats();
            var row = At(UnitRows().Single(r => r.Wcid == BossGen));

            var holes = LoadsWithAHole(BossGen, row, 1000, trial =>
            {
                foreach (var boss in trial.Spawned)
                {
                    Assert.AreEqual(row.PositionX, boss.PositionX, 0.001f, "boss x");
                    Assert.AreEqual(row.PositionY, boss.PositionY, 0.001f, "boss y");
                    Assert.AreEqual(row.Cell, boss.Cell, "boss cell");
                    Assert.AreEqual(row.RotationW, boss.RotationW, 0.001f, "boss facing w");
                    Assert.AreEqual(row.RotationZ, boss.RotationZ, 0.001f, "boss facing z");
                }
            });

            Assert.AreEqual(0, holes, "loads out of 1000 with no boss");
        }

        /// <summary>
        /// Control for the test above: the same harness does lose the boss. The upper floor at (30, -50, 6) loads
        /// the generator but refuses his body every time. Failed spawns must leave nothing in the server-wide object table:
        /// AddPhysicsObj destroys a refused body and Load destroys the placed ones, and DestroyObject unregisters both.
        /// </summary>
        [TestMethod]
        public void Boss_WhereHeDoesNotFit_LosesFirstSpawns()
        {
            RequireDats();
            var before = ServerObjectManager.ServerObjects.Count;

            Assert.AreEqual(200, LoadsWithAHole(BossGen, ControlSpot, 200),
                "the harness spawned the boss at a spot that refuses him; it proves nothing about his row");

            Assert.AreEqual(before, ServerObjectManager.ServerObjects.Count, "bodies left in ServerObjectManager");
        }

        [TestMethod]
        public void EveryPack_SpawnsAllSixOnTheFirstAttempt()
        {
            RequireDats();
            var packs = UnitRows().Where(r => r.Wcid == ClusterGen).ToList();
            Assert.AreEqual(64, packs.Count, "packs parsed");

            var short_ = packs.Select(r => (r.Guid, Holes: LoadsWithAHole(ClusterGen, At(r), 300)))
                .Where(p => p.Holes > 0)
                .Select(p => p.Guid.ToString("X8") + ": " + p.Holes)
                .ToList();

            Assert.AreEqual(0, short_.Count, "packs with a missing creature, loads out of 300 - " + string.Join(", ", short_));
        }

        private static void RequireDats()
        {
            lock (initLock)
            {
                if (!initialized)
                {
                    initialized = true;
                    skipReason = InitializeDats();
                }
            }

            if (skipReason != null)
                Assert.Inconclusive(skipReason);

            ThreadSafeRandom.Reseed(586);   // the scatter draws; the same every run
            previousCellDat = DatManager.CellDat;
            cellDatProperty.SetValue(null, ownCellDat);
            cellDatSwapped = true;
            previousServer = PhysicsEngine.Instance.Server;
            PhysicsEngine.Instance.Server = false;
        }

        // Other classes in this project depend on DatManager.CellDat being null, so the cell dat is held privately and
        // swapped in only while a test of this class runs (as ExactPlacementTests).
        private static CellDatDatabase ownCellDat;
        private static bool cellDatSwapped;
        private static CellDatDatabase previousCellDat;
        private static bool previousServer;

        private static readonly System.Reflection.PropertyInfo cellDatProperty = typeof(DatManager).GetProperty(nameof(DatManager.CellDat));

        [TestCleanup]
        public void RestoreGlobalState()
        {
            if (!cellDatSwapped)
                return;

            try
            {
                ThreadSafeRandom.Reseed(Environment.TickCount);
                LScape.unload_landblock(Block, 0);
            }
            finally
            {
                PhysicsEngine.Instance.Server = previousServer;
                cellDatProperty.SetValue(null, previousCellDat);
                previousCellDat = null;
                cellDatSwapped = false;
            }
        }

        private static string InitializeDats()
        {
            if (PhysicsEngine.Instance == null)
            {
                var engine = new PhysicsEngine(new ACE.Server.Physics.Common.ObjectMaint(), new ACE.Server.Physics.Common.SmartBox());
                engine.Server = true;
            }

            var candidates = new[] { System.Environment.GetEnvironmentVariable("ACE_DAT_PATH"), @"C:\ACE\Dats\", @"C:\Turbine\Asheron's Call\" };
            var datDir = candidates.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c) && File.Exists(Path.Combine(c, "client_portal.dat")) && File.Exists(Path.Combine(c, "client_cell_1.dat")));

            if (datDir == null)
                return "Skipped: client_portal.dat + client_cell_1.dat not found. Set ACE_DAT_PATH.";

            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);

            if (DatManager.PortalDat == null)
                DatManager.Initialize(datDir, true, false);

            ownCellDat = new CellDatDatabase(Path.Combine(datDir, "client_cell_1.dat"), true);
            return null;
        }
    }
}
