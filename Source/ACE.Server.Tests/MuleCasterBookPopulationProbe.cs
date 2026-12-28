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
using ACE.Entity.Models;
using ACE.Server.Entity.AccountVault;
using ACE.Server.ThreadDungeons;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Caster and hybrid mule books, over the real creature population of a world database: for every spawned donor the real classifier
    /// and the real Shape and stamp, reporting that no archetype moved, that every hybrid's whole-book cast chance is its donor's, the primary
    /// elements chosen, how many books carry a Vulnerability, and five example books before and after (at the curve's tier of levels 50, 150
    /// and 300). Also reports what the hybrid physical-attack share would have been had the Vulnerability simply been added with no
    /// scaling (the rule NOT taken).
    ///
    /// A Probe: env-gated, never in CI; the env is MuleHybridPopulationProbe's (ACE_MULE_PROBE_USER read-only account, ACE_DAT_PATH,
    /// ACE_MULE_PROBE_DB, ...). It only ever SELECTs. The spell facts the ordering prices (element, damage, projectiles) are read from the
    /// database's spell table and the dat, the same fields Spell.MinDamage, MaxDamage and NumProjectiles read.
    /// </summary>
    [TestClass]
    public class MuleCasterBookPopulationProbe
    {
        public TestContext TestContext { get; set; }

        [TestMethod]
        [TestCategory("Probe")]
        public void Probe_shapes_every_caster_and_hybrid_donor_and_checks_the_book_invariants()
        {
            var user = System.Environment.GetEnvironmentVariable("ACE_MULE_PROBE_USER");

            if (string.IsNullOrEmpty(user))
                Assert.Inconclusive("ACE_MULE_PROBE_USER is not set; the book probe did not run.");

            var datDir = System.Environment.GetEnvironmentVariable("ACE_DAT_PATH");

            if (string.IsNullOrEmpty(datDir) || !File.Exists(Path.Combine(datDir, "client_portal.dat")))
                Assert.Inconclusive("ACE_DAT_PATH does not name a directory with client_portal.dat; the book probe did not run.");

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

            var weenies = MuleHybridPopulationProbe.LoadWeenies(conn, out var names, out var spawned, out var treasure);

            // the spell rows the ordering prices: element, base intensity, variance, projectile count
            var rows = new Dictionary<int, (int EType, int Base, int Variance, int Projectiles)>();

            foreach (var r in MuleHybridPopulationProbe.Query(conn, "SELECT id, e_Type, base_Intensity, variance, num_Projectiles FROM spell WHERE num_Projectiles > 0"))
                rows[Convert.ToInt32(r[0])] = (r[1] == DBNull.Value ? 0 : Convert.ToInt32(r[1]), r[2] == DBNull.Value ? 0 : Convert.ToInt32(r[2]), r[3] == DBNull.Value ? 0 : Convert.ToInt32(r[3]), Convert.ToInt32(r[4]));

            var motionCache = new Dictionary<uint, MotionTable>();
            var combatCache = new Dictionary<uint, CombatManeuverTable>();

            MotionTable Motion(uint id) => motionCache.TryGetValue(id, out var m) ? m : motionCache[id] = DatManager.PortalDat.ReadFromDat<MotionTable>(id);
            CombatManeuverTable Combat(uint id) => combatCache.TryGetValue(id, out var c) ? c : combatCache[id] = DatManager.PortalDat.ReadFromDat<CombatManeuverTable>(id);
            IEnumerable<uint> Treasure(uint type) => treasure.TryGetValue(type, out var list) ? list.Select(r => r.Wcid) : Enumerable.Empty<uint>();

            string NameOf(int id) => DatManager.PortalDat.SpellTable.Spells.TryGetValue((uint)id, out var spell) ? spell.Name : "#" + id;

            var lines = new List<string>();
            var examples = new List<(string Label, Weenie Donor, MuleArchetype Archetype)>();
            var violations = 0;
            var counts = new Dictionary<string, int>();
            var elements = new Dictionary<string, int>();
            double altPhysicalLoss = 0.0;
            var hybrids = 0;
            var oldWeenieOf = MuleFormCombat.WeenieOf;

            try
            {
                MuleFormCombat.ResetSeams();
                MuleFormCombat.WeenieOf = wcid => weenies.TryGetValue(wcid, out var w) ? w : null;

                MuleCasterBook.DamageFactsOf = id =>
                {
                    if (!rows.TryGetValue(id, out var row) || !DatManager.PortalDat.SpellTable.Spells.TryGetValue((uint)id, out var spell))
                        return null;

                    if (((SpellFlags)spell.Bitfield).HasFlag(SpellFlags.Beneficial))
                        return null;

                    if (spell.School != MagicSchool.WarMagic && spell.School != MagicSchool.VoidMagic && spell.School != MagicSchool.LifeMagic)
                        return null;

                    return new MuleCasterBook.DamageFacts(MuleCasterBook.SingleElement((DamageType)row.EType), row.Base + row.Variance / 2.0, row.Projectiles);
                };

                foreach (var donor in weenies.Values.Where(w => w.WeenieType == WeenieType.Creature && spawned.Contains(w.WeenieClassId)).OrderBy(w => w.WeenieClassId))
                {
                    if ((donor.GetProperty(ACE.Entity.Enum.Properties.PropertyInt.Level) ?? 0) <= 0)
                        continue;

                    MuleArchetype? archetype;

                    try
                    {
                        archetype = MuleFormCombat.Classify(donor, Motion, Combat, Treasure);
                    }
                    catch (Exception)
                    {
                        continue;
                    }

                    // the archetype with the Vulnerability logic OFF: the seam answers nothing
                    var live = MuleCasterBook.DamageFactsOf;
                    MuleCasterBook.DamageFactsOf = _ => null;
                    var without = MuleFormCombat.Classify(donor, Motion, Combat, Treasure);
                    MuleCasterBook.DamageFactsOf = live;

                    if (without != archetype)
                    {
                        violations++;
                        lines.Add($"VIOLATION wcid {donor.WeenieClassId}: archetype {without} became {archetype}");
                    }

                    if (archetype == null || !archetype.Value.CastsSpells())
                        continue;

                    var spells = MuleFormCombat.OffensiveSpells(donor);
                    var hybrid = archetype.Value.IsHybrid();
                    var shaped = FightingMuleWeenie.Shape(MuleWeaponKit.BaseWeenie(), donor, archetype, null, null, spells);
                    var donorChance = MuleFormCombat.CastChance(donor);

                    var key = archetype.Value.ToString();
                    counts[key] = counts.GetValueOrDefault(key) + 1;

                    var vulnerability = shaped.PropertiesSpellBook.Keys.Where(k => MuleCasterBook.IsVulnerability(k, out _)).ToList();

                    if (vulnerability.Count > 1)
                    {
                        violations++;
                        lines.Add($"VIOLATION wcid {donor.WeenieClassId}: {vulnerability.Count} Vulnerabilities");
                    }

                    var primary = vulnerability.Count == 1 ? (MuleCasterBook.IsVulnerability(vulnerability[0], out var e) ? e.ToString() : "?") : "none";
                    elements[key + "/" + primary] = elements.GetValueOrDefault(key + "/" + primary) + 1;

                    if (hybrid)
                    {
                        hybrids++;
                        var total = MuleCasterBook.Total(shaped.PropertiesSpellBook.Values);

                        if (Math.Abs(total - donorChance) > 2e-5)
                        {
                            violations++;
                            lines.Add($"VIOLATION wcid {donor.WeenieClassId}: whole-book cast chance {total:P3} against the donor's {donorChance:P3}");
                        }

                        // the rule not taken: the Vulnerability added at the highest single chance with nothing scaled, which lowers the physical share to (1 - v)(1 - Pd)
                        var highest = spells.Select(s => MuleSpellBook.ChanceOf(donor.PropertiesSpellBook[s])).DefaultIfEmpty(0.0).Max();
                        altPhysicalLoss += (1.0 - donorChance) - (1.0 - highest) * (1.0 - donorChance);
                    }

                    if (vulnerability.Count == 1 && examples.Count(x => x.Archetype == archetype.Value) < 2 && spells.Count >= 3)
                        examples.Add(($"wcid {donor.WeenieClassId} {(names.TryGetValue(donor.WeenieClassId, out var n) ? n : "")}", donor, archetype.Value));
                }

                lines.Add($"archetypes of the spawned caster population: {string.Join(", ", counts.OrderBy(c => c.Key).Select(c => $"{c.Key} {c.Value}"))}");
                lines.Add($"primary element (the Vulnerability carried): {string.Join(", ", elements.OrderBy(c => c.Key).Select(c => $"{c.Key} {c.Value}"))}");
                lines.Add($"hybrids: {hybrids}; mean physical-share LOSS had the Vulnerability been added unscaled: {(hybrids == 0 ? 0.0 : altPhysicalLoss / hybrids):P2} of attacks (this rule: 0)");
                lines.Add($"violations: {violations}");

                foreach (var (label, donor, archetype) in examples.Take(5))
                {
                    var before = FormatBook(donor.PropertiesSpellBook, NameOf, MuleFormCombat.OffensiveSpells(donor));

                    lines.Add($"EXAMPLE {archetype} {label}");
                    lines.Add($"   donor book (damage spells): {before}");

                    foreach (var level in new[] { 50, 150, 300 })
                    {
                        var tier = Math.Min(8, MuleLevelCurve.Row(MuleArchetype.Caster, level).SpellTier);
                        var shaped = FightingMuleWeenie.Shape(MuleWeaponKit.BaseWeenie(), donor, archetype, null, null, MuleFormCombat.OffensiveSpells(donor));
                        var book = shaped.PropertiesSpellBook;

                        if (archetype.IsHybrid())
                            DungeonSpellTier.SetTier(book, tier, MuleSpellBook.Union);
                        else
                            DungeonSpellTier.SetTier(book, tier);

                        MuleCasterBook.Arrange(book, tier, archetype.IsHybrid());
                        lines.Add($"   level {level} (tier {tier}): {FormatBook(book, NameOf, null)}   [whole book casts {MuleCasterBook.Total(book.Values):P1}, donor {MuleFormCombat.CastChance(donor):P1}]");
                    }
                }
            }
            finally
            {
                MuleFormCombat.WeenieOf = oldWeenieOf;
                MuleFormCombat.ResetSeams();
                MuleCasterBook.ResetSeams();
            }

            foreach (var line in lines)
                TestContext.WriteLine("PROBE " + line);

            Assert.AreEqual(0, violations, string.Join("; ", lines.Where(l => l.StartsWith("VIOLATION")).Take(5)));
        }

        [TestMethod]
        [TestCategory("Probe")]
        public void Probe_spell_damage_per_cast_before_and_after_the_level_multiplier()
        {
            var user = System.Environment.GetEnvironmentVariable("ACE_MULE_PROBE_USER");

            if (string.IsNullOrEmpty(user))
                Assert.Inconclusive("ACE_MULE_PROBE_USER is not set; the damage probe did not run.");

            var host = System.Environment.GetEnvironmentVariable("ACE_MULE_PROBE_HOST");
            var port = System.Environment.GetEnvironmentVariable("ACE_MULE_PROBE_PORT");
            var db = System.Environment.GetEnvironmentVariable("ACE_MULE_PROBE_DB");
            var connString = $"server={(string.IsNullOrEmpty(host) ? "127.0.0.1" : host)};port={(string.IsNullOrEmpty(port) ? "3306" : port)};" +
                $"database={(string.IsNullOrEmpty(db) ? "ace_world" : db)};user={user};password={System.Environment.GetEnvironmentVariable("ACE_MULE_PROBE_PASSWORD") ?? ""}";

            using var conn = new MySqlConnection(connString);
            conn.Open();

            var means = new Dictionary<int, double>();

            foreach (var r in MuleHybridPopulationProbe.Query(conn, "SELECT id, base_Intensity, variance FROM spell WHERE num_Projectiles > 0"))
                means[Convert.ToInt32(r[0])] = (r[1] == DBNull.Value ? 0 : Convert.ToInt32(r[1])) + (r[2] == DBNull.Value ? 0 : Convert.ToInt32(r[2])) / 2.0;

            var oldMean = MuleSpellDamage.MeanOf;
            var oldPer = MuleSpellDamage.PerFocusPoint;

            try
            {
                MuleSpellDamage.MeanOf = id => means.TryGetValue(id, out var m) ? m : (double?)null;

                foreach (var perPoint in new[] { 0.0015, 0.001 })
                {
                    MuleSpellDamage.PerFocusPoint = () => perPoint;

                    TestContext.WriteLine($"PROBE spell damage per cast, a Flame Bolt line caster, magic_damage_per_focus_point {perPoint}");
                    TestContext.WriteLine("PROBE level | tier | bolt mean | Focus | Focus mod | DamageVal | multiplier | BEFORE (bolt x Focus mod) | AFTER (x multiplier) | after/before");

                    foreach (var level in new[] { 1, 50, 100, 125, 150, 200, 225, 226, 250, 300, 500, 1000, 1445 })
                    {
                        var row = MuleLevelCurve.Row(MuleArchetype.Caster, level);
                        var id = (int)ACE.Server.Factories.Tables.SpellLevelProgression.FlameBolt[row.SpellTier - 1];
                        var bolt = means[id];
                        var mod = MuleSpellDamage.FocusMod(level, perPoint);
                        var m = MuleSpellDamage.Multiplier(id, level, perPoint);

                        TestContext.WriteLine($"PROBE L{level} | tier {row.SpellTier} | {bolt:0.0} | {row.Focus} | {mod:0.000} | {row.DamageVal} | {m:0.000} | {bolt * mod:0.0} | {bolt * mod * m:0.0} | {m:0.000}x");
                    }
                }
            }
            finally
            {
                MuleSpellDamage.MeanOf = oldMean;
                MuleSpellDamage.PerFocusPoint = oldPer;
            }
        }

        private static string FormatBook(IDictionary<int, float> book, Func<int, string> name, IReadOnlyCollection<int> only)
        {
            return string.Join(" > ", book.Where(b => only == null || only.Contains(b.Key)).Select(b => $"{name(b.Key)} {MuleSpellBook.ChanceOf(b.Value):P1}"));
        }
    }
}
