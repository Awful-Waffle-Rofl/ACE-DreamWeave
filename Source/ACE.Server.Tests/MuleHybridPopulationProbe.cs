using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using MySqlConnector;

using ACE.DatLoader;
using ACE.DatLoader.FileTypes;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity.AccountVault;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Fighting Mules, hybrid archetypes: runs the REAL classifier (MuleFormCombat.Classify over the real dats' motion and combat tables
    /// and the real offensive-spell test) over every creature weenie of a world database and reports how many land in each archetype
    /// before and after the MeleeCaster / MissileCaster rule, with examples and the weak hybrids the rule still catches.
    ///
    /// A Probe: env-gated, never in CI. Env: ACE_DAT_PATH (a directory with client_portal.dat), ACE_MULE_PROBE_USER (a READ-ONLY account;
    /// Inconclusive when absent), ACE_MULE_PROBE_PASSWORD, ACE_MULE_PROBE_HOST (default 127.0.0.1), ACE_MULE_PROBE_PORT (default 3306),
    /// ACE_MULE_PROBE_DB (default ace_world; point it at ace_world_prod for the prod population), ACE_MULE_HYBRID_REPORT (a file path
    /// to write the full TSV to). It only ever SELECTs. "Before" is the old precedence (any offensive spell = Caster), computed from
    /// the same pass: a donor with offensive spells was a Caster, every other result is unchanged.
    /// </summary>
    [TestClass]
    public class MuleHybridPopulationProbe
    {
        public TestContext TestContext { get; set; }

        private sealed class Facts
        {
            public uint Wcid;
            public string Name;
            public int Level;
            public bool Spawned;
            public MuleArchetype? After;
            public MuleArchetype? Before;
            public int Spells;
            public double CastChance;
            public int MaxBodyDVal;
            public bool HasWeapon;
            public bool HasLauncher;
            public bool CastOnly;
        }

        [TestMethod]
        [TestCategory("Probe")]
        public void Probe_classifies_every_creature_weenie_with_the_hybrid_rule()
        {
            var user = System.Environment.GetEnvironmentVariable("ACE_MULE_PROBE_USER");

            if (string.IsNullOrEmpty(user))
                Assert.Inconclusive("ACE_MULE_PROBE_USER is not set; the population probe did not run.");

            var datDir = System.Environment.GetEnvironmentVariable("ACE_DAT_PATH");

            if (string.IsNullOrEmpty(datDir) || !File.Exists(Path.Combine(datDir, "client_portal.dat")))
                Assert.Inconclusive("ACE_DAT_PATH does not name a directory with client_portal.dat; the population probe did not run.");

            if (DatManager.PortalDat == null)
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                DatManager.Initialize(datDir, true, false);
            }

            var host = System.Environment.GetEnvironmentVariable("ACE_MULE_PROBE_HOST");
            var port = System.Environment.GetEnvironmentVariable("ACE_MULE_PROBE_PORT");
            var db = System.Environment.GetEnvironmentVariable("ACE_MULE_PROBE_DB");
            var connString = $"server={(string.IsNullOrEmpty(host) ? "127.0.0.1" : host)};port={(string.IsNullOrEmpty(port) ? "3306" : port)};" +
                $"database={(string.IsNullOrEmpty(db) ? "ace_world" : db)};user={user};password={System.Environment.GetEnvironmentVariable("ACE_MULE_PROBE_PASSWORD") ?? ""}";

            using var conn = new MySqlConnection(connString);
            conn.Open();

            var weenies = LoadWeenies(conn, out var names, out var spawned, out var treasure);

            var motionCache = new Dictionary<uint, MotionTable>();
            var combatCache = new Dictionary<uint, CombatManeuverTable>();

            MotionTable Motion(uint id) => motionCache.TryGetValue(id, out var m) ? m : motionCache[id] = DatManager.PortalDat.ReadFromDat<MotionTable>(id);
            CombatManeuverTable Combat(uint id) => combatCache.TryGetValue(id, out var c) ? c : combatCache[id] = DatManager.PortalDat.ReadFromDat<CombatManeuverTable>(id);
            IEnumerable<uint> Treasure(uint type) => treasure.TryGetValue(type, out var rows) ? rows.Select(r => r.Wcid) : Enumerable.Empty<uint>();

            var oldWeenieOf = MuleFormCombat.WeenieOf;

            var results = new List<Facts>();

            try
            {
                // the live spell tests (the portal dat's spell table, the real tier ladders); the world cache is this connection's weenies
                MuleFormCombat.ResetSeams();
                MuleFormCombat.WeenieOf = wcid => weenies.TryGetValue(wcid, out var w) ? w : null;

                foreach (var weenie in weenies.Values.Where(w => w.WeenieType == WeenieType.Creature).OrderBy(w => w.WeenieClassId))
                {
                    var level = weenie.GetProperty(PropertyInt.Level) ?? 0;

                    if (level <= 0)
                        continue;

                    MuleArchetype? after;

                    try
                    {
                        after = MuleFormCombat.Classify(weenie, Motion, Combat, Treasure);
                    }
                    catch (Exception ex)
                    {
                        TestContext.WriteLine($"PROBE wcid {weenie.WeenieClassId}: classify threw {ex.GetType().Name}: {ex.Message}");
                        continue;
                    }

                    var spells = MuleFormCombat.OffensiveSpells(weenie);
                    var launcher = MuleFormCombat.FindLauncher(weenie, Treasure);

                    // the chance one spell roll fires: 1 - product of (1 - p) over the offensive spells, with the monster encoding's p
                    var miss = 1.0;

                    foreach (var id in spells)
                    {
                        var raw = weenie.PropertiesSpellBook[id];
                        miss *= 1.0 - Math.Clamp(raw > 2.0f ? raw - 2.0f : raw / 100.0f, 0.0, 1.0);
                    }

                    results.Add(new Facts
                    {
                        Wcid = weenie.WeenieClassId,
                        Name = names.TryGetValue(weenie.WeenieClassId, out var name) ? name : "",
                        Level = level,
                        Spawned = spawned.Contains(weenie.WeenieClassId),
                        After = after,
                        Before = spells.Count > 0 ? MuleArchetype.Caster : after,
                        Spells = spells.Count,
                        CastChance = spells.Count == 0 ? 0.0 : 1.0 - miss,
                        MaxBodyDVal = weenie.PropertiesBodyPart?.Values.Where(p => p != null).Select(p => p.DVal).DefaultIfEmpty(0).Max() ?? 0,
                        HasLauncher = launcher.HasValue,
                        CastOnly = MuleFormCombat.IsCastOnly(weenie),
                        HasWeapon = MuleFormCombat.FindMeleeWeapon(weenie, t => Treasure(t).Select(w => (w, 1.0)), (d, w) => MuleFormCombat.StanceFits(d, w, Motion, Combat)).HasValue,
                    });
                }
            }
            finally
            {
                MuleFormCombat.WeenieOf = oldWeenieOf;
                MuleFormCombat.ResetSeams();
            }

            var report = System.Environment.GetEnvironmentVariable("ACE_MULE_HYBRID_REPORT");

            if (!string.IsNullOrEmpty(report))
            {
                var sb = new StringBuilder("wcid\tname\tlevel\tspawned\tbefore\tafter\tspells\tcastChance\tmaxBodyDVal\thasWeapon\thasLauncher\tcastOnly\n");

                foreach (var f in results)
                    sb.Append($"{f.Wcid}\t{f.Name}\t{f.Level}\t{f.Spawned}\t{Label(f.Before)}\t{Label(f.After)}\t{f.Spells}\t{f.CastChance:0.####}\t{f.MaxBodyDVal}\t{f.HasWeapon}\t{f.HasLauncher}\t{f.CastOnly}\n");

                File.WriteAllText(report, sb.ToString());
            }

            foreach (var (title, set) in new[] { ("ALL creature weenies with a level", results), ("SPAWNED (generator or landblock_instance)", results.Where(r => r.Spawned).ToList()) })
            {
                TestContext.WriteLine($"PROBE {title}: {set.Count}");

                foreach (var archetype in new MuleArchetype?[] { MuleArchetype.Melee, MuleArchetype.Missile, MuleArchetype.Caster, MuleArchetype.MeleeCaster, MuleArchetype.MissileCaster, null })
                {
                    TestContext.WriteLine($"PROBE   {Label(archetype),-15} before {set.Count(r => r.Before == archetype),5}   after {set.Count(r => r.After == archetype),5}");
                }
            }

            foreach (var hybrid in new[] { MuleArchetype.MeleeCaster, MuleArchetype.MissileCaster })
            {
                var all = results.Where(r => r.After == hybrid && r.Spawned).OrderBy(r => r.Level).ToList();
                TestContext.WriteLine($"PROBE {hybrid} (spawned, {all.Count}); cast-chance quartiles {Quartiles(all.Select(r => r.CastChance))}");

                foreach (var f in Spread(all, 8))
                    TestContext.WriteLine($"PROBE   {hybrid} wcid {f.Wcid} L{f.Level} {f.Name}: spells {f.Spells}, cast chance {f.CastChance:P1}, body DVal max {f.MaxBodyDVal}, weapon {f.HasWeapon}, launcher {f.HasLauncher}");
            }

            // what the cast-chance threshold turned back into a plain fighter: it has offensive spells, is not cast-only, and casts below the minimum
            var demoted = results.Where(r => r.Spawned && r.Spells > 0 && !r.CastOnly && r.After.HasValue && (r.After.Value == MuleArchetype.Melee || r.After.Value == MuleArchetype.Missile)).ToList();
            TestContext.WriteLine($"PROBE below the {MuleFormCombat.MinimumCastChance:P0} cast-chance cut (spells dropped, classified by the physical attack): {demoted.Count} spawned; " +
                $"{demoted.Count(r => r.After == MuleArchetype.Melee)} to Melee, {demoted.Count(r => r.After == MuleArchetype.Missile)} to Missile");

            foreach (var f in Spread(demoted.OrderBy(r => r.Level).ToList(), 6))
                TestContext.WriteLine($"PROBE   DEMOTED to {f.After} wcid {f.Wcid} L{f.Level} {f.Name}: cast chance {f.CastChance:P1}, body DVal max {f.MaxBodyDVal}");

            // hybrid counts at other cut points, for retuning (spawned, offensive spells, not cast-only, a physical attack)
            foreach (var cut in new[] { 0.01, 0.02, 0.05, 0.10, 0.20 })
                TestContext.WriteLine($"PROBE   cut {cut:P0}: {results.Count(r => r.Spawned && r.Spells > 0 && !r.CastOnly && (r.After?.IsHybrid() == true || demoted.Contains(r)) && r.CastChance + MuleFormCombat.CastChanceTolerance >= cut)} hybrids");

            // the weakest hybrids that remain: a barely-hitting body and no weapon, or a cast chance just over the cut
            foreach (var f in results.Where(r => r.After?.IsHybrid() == true && r.Spawned && (r.CastChance < 0.10 || (r.After == MuleArchetype.MeleeCaster && !r.HasWeapon && r.MaxBodyDVal <= 10))).OrderBy(r => r.MaxBodyDVal).Take(15))
                TestContext.WriteLine($"PROBE   WEAK {f.After} wcid {f.Wcid} L{f.Level} {f.Name}: cast chance {f.CastChance:P1}, body DVal max {f.MaxBodyDVal}, weapon {f.HasWeapon}");
        }

        private static string Label(MuleArchetype? archetype) => archetype.HasValue ? archetype.Value.ToString() : "null";

        private static string Quartiles(IEnumerable<double> values)
        {
            var sorted = values.OrderBy(v => v).ToList();

            if (sorted.Count == 0)
                return "(none)";

            double At(double q) => sorted[(int)Math.Min(sorted.Count - 1, Math.Floor(q * (sorted.Count - 1)))];

            return $"min {sorted[0]:P1}, p25 {At(0.25):P1}, median {At(0.5):P1}, p75 {At(0.75):P1}, max {sorted[^1]:P1}";
        }

        private static IEnumerable<Facts> Spread(List<Facts> sorted, int count)
        {
            if (sorted.Count <= count)
                return sorted;

            return Enumerable.Range(0, count).Select(i => sorted[i * (sorted.Count - 1) / (count - 1)]).ToList();
        }

        // ---- the world database -----------------------------------------------------------------------------------------------

        private static readonly WeenieType[] Types =
        {
            WeenieType.Creature, WeenieType.MeleeWeapon, WeenieType.MissileLauncher, WeenieType.Missile, WeenieType.Ammunition,
        };

        internal static Dictionary<uint, Weenie> LoadWeenies(MySqlConnection conn, out Dictionary<uint, string> names, out HashSet<uint> spawned,
            out Dictionary<uint, List<(uint Wcid, double Probability)>> treasure)
        {
            var typeList = string.Join(",", Types.Select(t => (int)t));
            var ids = $"SELECT class_Id FROM weenie WHERE type IN ({typeList})";
            var weenies = new Dictionary<uint, Weenie>();

            foreach (var row in Query(conn, $"SELECT class_Id, type FROM weenie WHERE type IN ({typeList})"))
            {
                var wcid = Convert.ToUInt32(row[0]);

                weenies[wcid] = new Weenie
                {
                    WeenieClassId = wcid,
                    WeenieType = (WeenieType)Convert.ToInt32(row[1]),
                    PropertiesDID = new Dictionary<PropertyDataId, uint>(),
                    PropertiesInt = new Dictionary<PropertyInt, int>(),
                    PropertiesBool = new Dictionary<PropertyBool, bool>(),
                    PropertiesCreateList = new List<PropertiesCreateList>(),
                    PropertiesSpellBook = new Dictionary<int, float>(),
                    PropertiesBodyPart = new Dictionary<CombatBodyPart, PropertiesBodyPart>(),
                };
            }

            foreach (var row in Query(conn, $"SELECT object_Id, type, value FROM weenie_properties_d_i_d WHERE type IN ({(int)PropertyDataId.MotionTable},{(int)PropertyDataId.CombatTable},{(int)PropertyDataId.WieldedTreasureType}) AND object_Id IN ({ids})"))
            {
                if (weenies.TryGetValue(Convert.ToUInt32(row[0]), out var w))
                    w.PropertiesDID[(PropertyDataId)Convert.ToInt32(row[1])] = Convert.ToUInt32(row[2]);
            }

            foreach (var row in Query(conn, $"SELECT object_Id, type, value FROM weenie_properties_int WHERE type IN ({(int)PropertyInt.Level},{(int)PropertyInt.Damage},{(int)PropertyInt.ValidLocations},{(int)PropertyInt.DefaultCombatStyle},{(int)PropertyInt.DamageType},{(int)PropertyInt.AttackType}) AND object_Id IN ({ids})"))
            {
                if (weenies.TryGetValue(Convert.ToUInt32(row[0]), out var w))
                    w.PropertiesInt[(PropertyInt)Convert.ToInt32(row[1])] = Convert.ToInt32(row[2]);
            }

            foreach (var row in Query(conn, $"SELECT object_Id, type, value FROM weenie_properties_bool WHERE type = {(int)PropertyBool.AiCastOnly} AND object_Id IN ({ids})"))
            {
                if (weenies.TryGetValue(Convert.ToUInt32(row[0]), out var w))
                    w.PropertiesBool[PropertyBool.AiCastOnly] = Convert.ToInt32(row[2]) != 0;
            }

            foreach (var row in Query(conn, $"SELECT object_Id, weenie_Class_Id, destination_Type FROM weenie_properties_create_list WHERE object_Id IN ({ids})"))
            {
                if (weenies.TryGetValue(Convert.ToUInt32(row[0]), out var w))
                    w.PropertiesCreateList.Add(new PropertiesCreateList { WeenieClassId = Convert.ToUInt32(row[1]), DestinationType = (DestinationType)Convert.ToInt32(row[2]) });
            }

            foreach (var row in Query(conn, $"SELECT object_Id, spell, probability FROM weenie_properties_spell_book WHERE object_Id IN ({ids})"))
            {
                if (weenies.TryGetValue(Convert.ToUInt32(row[0]), out var w))
                    w.PropertiesSpellBook[Convert.ToInt32(row[1])] = Convert.ToSingle(row[2]);
            }

            foreach (var row in Query(conn, $"SELECT object_Id, `key`, d_Type, d_Val, d_Var, base_Armor FROM weenie_properties_body_part WHERE object_Id IN ({ids})"))
            {
                if (weenies.TryGetValue(Convert.ToUInt32(row[0]), out var w))
                {
                    w.PropertiesBodyPart[(CombatBodyPart)Convert.ToInt32(row[1])] = new PropertiesBodyPart
                    {
                        DType = (DamageType)Convert.ToInt32(row[2]),
                        DVal = Convert.ToInt32(row[3]),
                        DVar = Convert.ToSingle(row[4]),
                        BaseArmor = Convert.ToInt32(row[5]),
                    };
                }
            }

            names = new Dictionary<uint, string>();

            foreach (var row in Query(conn, $"SELECT object_Id, value FROM weenie_properties_string WHERE type = {(int)PropertyString.Name} AND object_Id IN (SELECT class_Id FROM weenie WHERE type = {(int)WeenieType.Creature})"))
                names[Convert.ToUInt32(row[0])] = Convert.ToString(row[1]);

            spawned = new HashSet<uint>();

            foreach (var row in Query(conn, "SELECT DISTINCT weenie_Class_Id FROM weenie_properties_generator"))
                spawned.Add(Convert.ToUInt32(row[0]));

            foreach (var row in Query(conn, "SELECT DISTINCT weenie_Class_Id FROM landblock_instance"))
                spawned.Add(Convert.ToUInt32(row[0]));

            treasure = new Dictionary<uint, List<(uint Wcid, double Probability)>>();

            foreach (var row in Query(conn, "SELECT treasure_Type, weenie_Class_Id, probability FROM treasure_wielded"))
            {
                var type = Convert.ToUInt32(row[0]);

                if (!treasure.TryGetValue(type, out var list))
                    treasure[type] = list = new List<(uint, double)>();

                list.Add((Convert.ToUInt32(row[1]), Convert.ToDouble(row[2])));
            }

            return weenies;
        }

        internal static List<object[]> Query(MySqlConnection conn, string sql)
        {
            var rows = new List<object[]>();

            using var cmd = new MySqlCommand(sql, conn) { CommandTimeout = 300 };
            using var reader = cmd.ExecuteReader();

            while (reader.Read())
            {
                var row = new object[reader.FieldCount];
                reader.GetValues(row);
                rows.Add(row);
            }

            return rows;
        }
    }
}
