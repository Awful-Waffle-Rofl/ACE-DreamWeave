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
using ACE.Server.Entity;
using ACE.Server.Entity.AccountVault;
using ACE.Server.ThreadDungeons;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Debuff-only hybrids over the real creature population of a world database: how many forms change archetype when a donor that swings
    /// or shoots and casts only a Vulnerability or an Imperil becomes a hybrid (by from to), four example donors with their old and new book,
    /// the invariants (every new book casts the donor's whole debuff chance, a Vulnerability of the element it strikes with), and how many
    /// existing damage hybrids carry a Vulnerability of an element other than the one they strike with.
    ///
    /// A Probe: env-gated, never in CI; the env is MuleHybridPopulationProbe's (ACE_MULE_PROBE_USER read-only account, ACE_DAT_PATH,
    /// ACE_MULE_PROBE_DB, ...). It only ever SELECTs. The spell shapes are built from the database's spell table with
    /// MonsterSpellShape.FromSpellFields, the same predicates the live seam reads.
    /// </summary>
    [TestClass]
    public class MuleDebuffHybridPopulationProbe
    {
        public TestContext TestContext { get; set; }

        [TestMethod]
        [TestCategory("Probe")]
        public void Probe_counts_the_forms_a_debuff_only_hybrid_moves_and_checks_the_book_invariants()
        {
            var user = System.Environment.GetEnvironmentVariable("ACE_MULE_PROBE_USER");

            if (string.IsNullOrEmpty(user))
                Assert.Inconclusive("ACE_MULE_PROBE_USER is not set; the debuff probe did not run.");

            var datDir = System.Environment.GetEnvironmentVariable("ACE_DAT_PATH");

            if (string.IsNullOrEmpty(datDir) || !File.Exists(Path.Combine(datDir, "client_portal.dat")))
                Assert.Inconclusive("ACE_DAT_PATH does not name a directory with client_portal.dat; the debuff probe did not run.");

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

            var shapes = new Dictionary<int, MonsterSpellShape>();
            var rows = new Dictionary<int, (int EType, int Base, int Variance, int Projectiles)>();

            foreach (var r in MuleHybridPopulationProbe.Query(conn, "SELECT id, stat_Mod_Type, stat_Mod_Key, stat_Mod_Val, e_Type, base_Intensity, variance, num_Projectiles FROM spell"))
            {
                var id = Convert.ToInt32(r[0]);
                var eType = r[4] == DBNull.Value ? 0 : Convert.ToInt32(r[4]);

                if (r[1] != DBNull.Value && r[2] != DBNull.Value && r[3] != DBNull.Value)
                    shapes[id] = MonsterSpellShape.FromSpellFields((EnchantmentTypeFlags)Convert.ToUInt32(r[1]), Convert.ToUInt32(r[2]), Convert.ToSingle(r[3]), (DamageType)eType);

                if (r[7] != DBNull.Value && Convert.ToInt32(r[7]) > 0)
                    rows[id] = (eType, r[5] == DBNull.Value ? 0 : Convert.ToInt32(r[5]), r[6] == DBNull.Value ? 0 : Convert.ToInt32(r[6]), Convert.ToInt32(r[7]));
            }

            var motionCache = new Dictionary<uint, MotionTable>();
            var combatCache = new Dictionary<uint, CombatManeuverTable>();

            MotionTable Motion(uint id) => motionCache.TryGetValue(id, out var m) ? m : motionCache[id] = DatManager.PortalDat.ReadFromDat<MotionTable>(id);
            CombatManeuverTable Combat(uint id) => combatCache.TryGetValue(id, out var c) ? c : combatCache[id] = DatManager.PortalDat.ReadFromDat<CombatManeuverTable>(id);
            IEnumerable<uint> Treasure(uint type) => treasure.TryGetValue(type, out var list) ? list.Select(r => r.Wcid) : Enumerable.Empty<uint>();
            string NameOf(int id) => DatManager.PortalDat.SpellTable.Spells.TryGetValue((uint)id, out var spell) ? spell.Name : "#" + id;

            MonsterSpellShape? Shape(int id)
            {
                if (!DatManager.PortalDat.SpellTable.Spells.TryGetValue((uint)id, out var spell) || ((SpellFlags)spell.Bitfield).HasFlag(SpellFlags.Beneficial))
                    return null;

                return shapes.TryGetValue(id, out var shape) ? shape : (MonsterSpellShape?)null;
            }

            var lines = new List<string>();
            var changes = new Dictionary<string, int>();
            var changesAll = new Dictionary<string, int>();
            var changed = new List<(Weenie Donor, MuleArchetype? Before, MuleArchetype After)>();
            var violations = 0;
            var mismatch = 0;
            var damageHybrids = 0;
            var withVuln = 0;
            var mismatchByPair = new Dictionary<string, int>();
            int weaponlessMelee = 0, mixedBody = 0, mixedDiffers = 0, mixedDiffersHybrid = 0;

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

                foreach (var donor in weenies.Values.Where(w => w.WeenieType == WeenieType.Creature).OrderBy(w => w.WeenieClassId))
                {
                    if ((donor.GetProperty(PropertyInt.Level) ?? 0) <= 0)
                        continue;

                    MuleArchetype? before;
                    MuleArchetype? after;

                    try
                    {
                        MuleFormCombat.DebuffShapeOf = _ => null;
                        before = MuleFormCombat.Classify(donor, Motion, Combat, Treasure);

                        MuleFormCombat.DebuffShapeOf = Shape;
                        after = MuleFormCombat.Classify(donor, Motion, Combat, Treasure);
                    }
                    catch (Exception)
                    {
                        continue;
                    }

                    var isSpawned = spawned.Contains(donor.WeenieClassId);

                    if (before != after)
                    {
                        var key = $"{before} -> {after}";

                        changesAll[key] = changesAll.GetValueOrDefault(key) + 1;

                        if (isSpawned)
                        {
                            changes[key] = changes.GetValueOrDefault(key) + 1;
                            changed.Add((donor, before, after.Value));
                        }

                        // a donor with a damaging spell never changes
                        if (MuleFormCombat.OffensiveSpells(donor).Count > 0)
                        {
                            violations++;
                            lines.Add($"VIOLATION wcid {donor.WeenieClassId}: a donor with damaging spells moved {before} -> {after}");
                        }
                    }

                    // the sim prices a weaponless swing as the FIRST single flag of the union of its parts' types; the book's element is the hook-weighted majority.
                    // Count the spawned weaponless melee fighters whose body mixes types and whose book element is not that first flag
                    if (isSpawned && after != null && after.Value.FightsMelee() && donor.PropertiesBodyPart != null
                        && !MuleFormCombat.FindMeleeWeapon(donor, t => Treasure(t).Select(w => (w, 1.0)), (d, w) => MuleFormCombat.StanceFits(d, w, Motion, Combat)).HasValue)
                    {
                        var damaging = donor.PropertiesBodyPart.Where(p => p.Key != CombatBodyPart.Breath && p.Value != null && p.Value.DVal != 0).Select(p => p.Value).ToList();
                        var union = damaging.Aggregate(DamageType.Undef, (acc, part) => acc | part.DType);
                        var singles = Enum.GetValues(typeof(DamageType)).Cast<DamageType>().Where(t => t != DamageType.Undef && !t.IsMultiDamage() && (union & t) == t).ToList();

                        weaponlessMelee++;

                        if (singles.Count > 1)
                        {
                            mixedBody++;

                            var simElement = ACE.Server.CombatSimulator.CreatureAttackerSpecs.FirstSingleDamageType(union);
                            var bookElement = MuleFormCombat.MeleeElement(null, donor.PropertiesBodyPart, MuleFormCombat.BodySwings(donor, Motion, Combat));

                            if (simElement != bookElement)
                            {
                                mixedDiffers++;

                                if (after.Value.IsHybrid())
                                    mixedDiffersHybrid++;
                            }
                        }
                    }

                    if (!isSpawned || after == null || !after.Value.IsHybrid())
                        continue;

                    var spells = MuleFormCombat.OffensiveSpells(donor);
                    var launcher = MuleFormCombat.FindLauncher(donor, Treasure);
                    var fixedLauncher = launcher.HasValue ? MuleFormCombat.LauncherFor(launcher.Value).Launcher : (uint?)null;
                    uint? weapon = after.Value.FightsMelee()
                        ? MuleFormCombat.FindMeleeWeapon(donor, t => Treasure(t).Select(w => (w, 1.0)), (d, w) => MuleFormCombat.StanceFits(d, w, Motion, Combat))
                        : null;

                    var shaped = FightingMuleWeenie.Shape(MuleWeaponKit.BaseWeenie(), donor, after, fixedLauncher, fixedLauncher.HasValue ? MuleFormCombat.LauncherFor(launcher.Value).Ammo : (uint?)null, spells, weapon);
                    var book = shaped.PropertiesSpellBook;
                    var strike = after.Value.FightsMissile() ? (fixedLauncher.HasValue ? MuleFormCombat.MissileElementOf(fixedLauncher.Value, MuleFormCombat.LauncherFor(launcher.Value).Ammo == 0 ? (uint?)null : MuleFormCombat.LauncherFor(launcher.Value).Ammo) : MuleFormCombat.MissileElement(MuleFormCombat.BowWcid)) : MuleFormCombat.MeleeElement(weapon, shaped.PropertiesBodyPart, weapon.HasValue ? null : MuleFormCombat.BodySwings(donor, Motion, Combat));
                    var vulnerabilities = book.Keys.Where(k => MuleCasterBook.IsVulnerability(k, out _)).ToList();

                    if (spells.Count > 0)
                    {
                        // an existing damage hybrid: the Vulnerability of its primary SPELL element against the element it strikes with
                        damageHybrids++;

                        if (vulnerabilities.Count == 1 && MuleCasterBook.IsVulnerability(vulnerabilities[0], out var spellElement))
                        {
                            withVuln++;

                            if (spellElement != strike)
                            {
                                mismatch++;
                                var pair = $"{spellElement} spell / {strike} strike";
                                mismatchByPair[pair] = mismatchByPair.GetValueOrDefault(pair) + 1;
                            }
                        }

                        continue;
                    }

                    // a debuff-only hybrid: the book is the Vulnerability of the strike element and the Imperil, at the donor's whole debuff chance
                    var donorTotal = 1.0 - donor.PropertiesSpellBook.Keys
                        .Where(k => Shape(k).HasValue && (Shape(k).Value.IsVulnerability || Shape(k).Value.IsBodyArmorDebuff))
                        .Aggregate(1.0, (miss, k) => miss * (1.0 - MuleSpellBook.ChanceOf(donor.PropertiesSpellBook[k])));

                    var total = MuleCasterBook.Total(book.Values);

                    if (Math.Abs(total - donorTotal) > 2e-5)
                    {
                        violations++;
                        lines.Add($"VIOLATION wcid {donor.WeenieClassId}: book chance {total:P3} against the donor's debuff chance {donorTotal:P3}");
                    }

                    foreach (var v in vulnerabilities)
                    {
                        if (!MuleCasterBook.IsVulnerability(v, out var element) || element != strike)
                        {
                            violations++;
                            lines.Add($"VIOLATION wcid {donor.WeenieClassId}: Vulnerability element is not the strike element {strike}");
                        }
                    }

                    if (book.Count == 0)
                    {
                        violations++;
                        lines.Add($"VIOLATION wcid {donor.WeenieClassId}: a hybrid with an empty book");
                    }
                }

                lines.Add($"archetype changes, SPAWNED: {(changes.Count == 0 ? "none" : string.Join("; ", changes.OrderBy(c => c.Key).Select(c => $"{c.Key} {c.Value}")))}");
                lines.Add($"archetype changes, ALL creature weenies with a level: {(changesAll.Count == 0 ? "none" : string.Join("; ", changesAll.OrderBy(c => c.Key).Select(c => $"{c.Key} {c.Value}")))}");
                lines.Add($"existing damage hybrids (spawned): {damageHybrids}; with a Vulnerability: {withVuln}; of those, the spell element differs from the strike element: {mismatch} ({string.Join(", ", mismatchByPair.OrderByDescending(p => p.Value).Select(p => $"{p.Key} {p.Value}"))})");
                lines.Add($"spawned weaponless melee fighters: {weaponlessMelee}; with a mixed-type body: {mixedBody}; of those, the hook-weighted element is not the union's first flag (the sim's): {mixedDiffers}, of which hybrids: {mixedDiffersHybrid}");
                lines.Add($"violations: {violations}");

                // four example donors: one of each physical half where there are, with the old (none: the donor's debuffs were dropped) and new book
                var examples = new List<(Weenie Donor, MuleArchetype? Before, MuleArchetype After)>();

                foreach (var group in changed.GroupBy(c => $"{c.Before} -> {c.After}").OrderByDescending(g => g.Count()))
                {
                    foreach (var c in group.OrderBy(x => x.Donor.WeenieClassId % 7).ThenBy(x => x.Donor.WeenieClassId).Take(2))
                        examples.Add(c);
                }

                foreach (var (donor, before, after) in examples.Take(6))
                {
                    var launcher = MuleFormCombat.FindLauncher(donor, Treasure);
                    var fixedLauncher = launcher.HasValue ? MuleFormCombat.LauncherFor(launcher.Value).Launcher : (uint?)null;
                    uint? weapon = after.FightsMelee()
                        ? MuleFormCombat.FindMeleeWeapon(donor, t => Treasure(t).Select(w => (w, 1.0)), (d, w) => MuleFormCombat.StanceFits(d, w, Motion, Combat))
                        : null;

                    var shaped = FightingMuleWeenie.Shape(MuleWeaponKit.BaseWeenie(), donor, after, fixedLauncher, fixedLauncher.HasValue ? MuleFormCombat.LauncherFor(launcher.Value).Ammo : (uint?)null, Array.Empty<int>(), weapon);
                    var strike = after.FightsMissile() ? (fixedLauncher.HasValue ? MuleFormCombat.MissileElementOf(fixedLauncher.Value, MuleFormCombat.LauncherFor(launcher.Value).Ammo == 0 ? (uint?)null : MuleFormCombat.LauncherFor(launcher.Value).Ammo) : MuleFormCombat.MissileElement(MuleFormCombat.BowWcid)) : MuleFormCombat.MeleeElement(weapon, shaped.PropertiesBodyPart, weapon.HasValue ? null : MuleFormCombat.BodySwings(donor, Motion, Combat));

                    string Format(IEnumerable<KeyValuePair<int, float>> book) => string.Join(", ", book.Select(b => $"{NameOf(b.Key)} {MuleSpellBook.ChanceOf(b.Value):P1}"));

                    lines.Add($"EXAMPLE {before} -> {after}: wcid {donor.WeenieClassId} {(names.TryGetValue(donor.WeenieClassId, out var n) ? n : "")} L{donor.GetProperty(PropertyInt.Level)}, strikes {strike}");
                    lines.Add($"   donor book (debuffs): {Format(donor.PropertiesSpellBook.Where(b => Shape(b.Key).HasValue && (Shape(b.Key).Value.IsVulnerability || Shape(b.Key).Value.IsBodyArmorDebuff)))}");
                    lines.Add($"   old mule book: (none, a plain {before} mule)");
                    lines.Add($"   new mule book: {Format(shaped.PropertiesSpellBook)}");

                    foreach (var level in new[] { 50, 300 })
                    {
                        var tier = Math.Min(8, MuleLevelCurve.Row(MuleArchetype.Caster, level).SpellTier);
                        var stamped = new Dictionary<int, float>(shaped.PropertiesSpellBook);

                        DungeonSpellTier.SetTier(stamped, tier, MuleSpellBook.Union);
                        lines.Add($"   level {level} (tier {tier}): {Format(stamped)}");
                    }
                }
            }
            finally
            {
                MuleFormCombat.ResetSeams();
                MuleCasterBook.ResetSeams();
            }

            foreach (var line in lines)
                TestContext.WriteLine("PROBE " + line);

            var report = System.Environment.GetEnvironmentVariable("ACE_MULE_DEBUFF_REPORT");

            if (!string.IsNullOrEmpty(report))
                File.WriteAllLines(report, lines);

            Assert.Inconclusive("probe: measurements only; see the PROBE lines");
        }
    }
}
