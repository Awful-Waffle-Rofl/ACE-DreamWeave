using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.DatLoader;
using ACE.DatLoader.FileTypes;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity.AccountVault;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// MEASURES the reference melee attack cycle (MuleAttackCycle.ReferenceAnchors): the median cycle of the creatures the level curve's Melee
    /// table was derived from. A Probe: it reports the measurement and ends Inconclusive when its setup succeeds, and CI never runs it.
    ///
    /// Inputs. The facts are the JSON tools/mule-level-curve/measure_melee_cycles.py wrote from ace_world_prod (the nightly prod backup;
    /// derive.py's candidate set and non-boss rule, Melee archetype), committed at tools/mule-level-curve/fixtures/melee-cycle-facts.json
    /// (MULE_CYCLE_FACTS overrides it); ACE_DAT_PATH names the client dat directory. Optional
    /// MULE_CYCLE_OUT names a file the report is also written to.
    ///
    /// Each creature's cycle is the PRODUCTION estimator (MuleAttackCycle.MeanCycle) at the creature's own motion table, combat table and
    /// authored base Quickness, in the stance it fights in: the stance of its first melee weapon candidate whose stance its tables can swing
    /// (the rule MuleFormCombat.FindMeleeWeapon applies to a donor), else unarmed HandCombat. A creature whose cycle cannot be computed is
    /// counted and left out.
    /// </summary>
    [TestClass]
    public class MuleAttackCycleReferenceProbe
    {
        private sealed class Facts
        {
            public List<Creature_> Creatures { get; set; }
        }

        private sealed class Creature_
        {
            public uint Wcid { get; set; }
            public string Name { get; set; }
            public int Level { get; set; }
            public uint Quickness { get; set; }
            public uint Motion { get; set; }
            public uint Combat { get; set; }
            public List<Weapon_> Weapons { get; set; }
        }

        private sealed class Weapon_
        {
            public uint Wcid { get; set; }
            public int AttackType { get; set; }
            public int Style { get; set; }
        }

        private static readonly JsonSerializerOptions Json = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        };

        /// <summary>The facts file committed beside derive.py, found by walking up from the test assembly to the repo root.</summary>
        private static string CommittedFacts()
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            {
                var candidate = Path.Combine(dir.FullName, "tools", "mule-level-curve", "fixtures", "melee-cycle-facts.json");

                if (File.Exists(candidate))
                    return candidate;
            }

            return null;
        }

        [TestMethod]
        [TestCategory("Probe")]
        public void Probe_measures_the_median_melee_attack_cycle_of_the_curves_melee_population()
        {
            var facts = System.Environment.GetEnvironmentVariable("MULE_CYCLE_FACTS");

            if (string.IsNullOrEmpty(facts))
                facts = CommittedFacts();

            if (string.IsNullOrEmpty(facts) || !File.Exists(facts))
                Assert.Inconclusive("no facts file (MULE_CYCLE_FACTS, or the committed tools/mule-level-curve/fixtures/melee-cycle-facts.json); the probe did not run.");

            var datDir = System.Environment.GetEnvironmentVariable("ACE_DAT_PATH");

            if (string.IsNullOrEmpty(datDir) || !File.Exists(Path.Combine(datDir, "client_portal.dat")))
                Assert.Inconclusive("ACE_DAT_PATH does not name a directory with client_portal.dat; the probe did not run.");

            if (DatManager.PortalDat == null)
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                DatManager.Initialize(datDir, true, false);
            }

            var data = JsonSerializer.Deserialize<Facts>(File.ReadAllText(facts), Json);
            var report = new StringBuilder();
            var cycles = new List<(int Level, double Cycle, bool Armed)>();
            var unreadable = 0;
            var guid = 0x7E700000u;

            foreach (var c in data.Creatures)
            {
                var motion = c.Motion == 0 ? null : DatManager.PortalDat.ReadFromDat<MotionTable>(c.Motion);
                var cmt = c.Combat == 0 ? null : DatManager.PortalDat.ReadFromDat<CombatManeuverTable>(c.Combat);

                if (motion?.Links == null || cmt?.Stances == null)
                {
                    unreadable++;
                    continue;
                }

                var stance = MotionStance.HandCombat;
                Func<AttackType> attack = null;
                var armed = false;

                foreach (var w in c.Weapons ?? new List<Weapon_>())
                {
                    var candidate = Creature.StanceOfStyle((CombatStyle?)w.Style) ?? MotionStance.HandCombat;
                    var key = (uint)candidate << 16 | ((uint)MotionCommand.Ready & 0xFFFFFF);

                    if (!cmt.Stances.ContainsKey(candidate) || !motion.Links.ContainsKey(key))
                        continue;

                    var weapon = new MeleeWeapon(new Weenie
                    {
                        WeenieClassId = w.Wcid,
                        WeenieType = WeenieType.MeleeWeapon,
                        PropertiesInt = new Dictionary<PropertyInt, int> { [PropertyInt.AttackType] = w.AttackType },
                    }, new ObjectGuid(guid++));

                    stance = candidate;
                    attack = () => weapon.GetAttackType(candidate, 0.5f, false);
                    armed = true;
                    break;
                }

                Func<MotionCommand, int> strikesOf = command => Math.Max(1, ACE.Server.Physics.Animation.MotionTable.GetAttackFrames(c.Motion, stance, command).Count);
                var animSpeed = Creature.BaseAnimSpeed(c.Quickness, WorldObject.defaultSpeed);
                var cycle = MuleAttackCycle.MeanCycle(cmt, motion, stance, attack, animSpeed, MuleAttackCycle.DefaultPowerupTime, null, strikesOf);

                if (cycle == null)
                {
                    unreadable++;
                    continue;
                }

                cycles.Add((c.Level, cycle.Value, armed));

                // what a MULE of this creature's form would do: the same tables and stance at the LEVEL's curve quickness (the stamped base
                // Quickness), against that level's reference cycle. One line per creature, for picking worked examples.
                var curveQuickness = (uint)MuleLevelCurve.Row(MuleArchetype.Melee, Math.Max(1, c.Level)).Quickness;
                var mule = MuleAttackCycle.MeanCycle(cmt, motion, stance, attack, Creature.BaseAnimSpeed(curveQuickness, WorldObject.defaultSpeed), MuleAttackCycle.DefaultPowerupTime, null, strikesOf);

                if (mule != null)
                    Console.WriteLine($"ROW|{c.Wcid}|{c.Name}|L{c.Level}|{(armed ? "armed" : "unarmed")}|own {cycle.Value:F3}|mule {mule.Value:F3}|ref {MuleAttackCycle.ReferenceCycle(c.Level):F2}|factor {MuleAttackCycle.Factor(mule.Value, c.Level):F3}");
            }

            double Median(IEnumerable<double> v)
            {
                var s = v.OrderBy(x => x).ToList();
                return s.Count == 0 ? double.NaN : s.Count % 2 == 1 ? s[s.Count / 2] : (s[s.Count / 2 - 1] + s[s.Count / 2]) / 2.0;
            }

            report.AppendLine($"creatures {data.Creatures.Count}, measured {cycles.Count}, unreadable {unreadable}, armed {cycles.Count(x => x.Armed)}");
            report.AppendLine($"ALL: median {Median(cycles.Select(x => x.Cycle)):F3} s, mean {cycles.Average(x => x.Cycle):F3} s, min {cycles.Min(x => x.Cycle):F3}, max {cycles.Max(x => x.Cycle):F3}");
            report.AppendLine($"ARMED: n {cycles.Count(x => x.Armed)} median {Median(cycles.Where(x => x.Armed).Select(x => x.Cycle)):F3}; UNARMED: n {cycles.Count(x => !x.Armed)} median {Median(cycles.Where(x => !x.Armed).Select(x => x.Cycle)):F3}");

            var p = cycles.Select(x => x.Cycle).OrderBy(x => x).ToList();
            report.AppendLine($"percentiles p10 {p[p.Count / 10]:F3} p25 {p[p.Count / 4]:F3} p50 {p[p.Count / 2]:F3} p75 {p[p.Count * 3 / 4]:F3} p90 {p[p.Count * 9 / 10]:F3}");

            foreach (var band in cycles.GroupBy(x => (x.Level - 1) / 10).OrderBy(g => g.Key))
                report.AppendLine($"levels {band.Key * 10 + 1}-{band.Key * 10 + 10}: n {band.Count()} median {Median(band.Select(x => x.Cycle)):F3} s");

            foreach (var span in new[] { (1, 50), (51, 100), (101, 150), (151, 200), (201, 400) })
            {
                var inSpan = cycles.Where(x => x.Level >= span.Item1 && x.Level <= span.Item2).Select(x => x.Cycle).ToList();
                report.AppendLine($"levels {span.Item1}-{span.Item2}: n {inSpan.Count} median {Median(inSpan):F3} s");
            }

            Console.WriteLine(report.ToString());

            var outPath = System.Environment.GetEnvironmentVariable("MULE_CYCLE_OUT");

            if (!string.IsNullOrEmpty(outPath))
                File.WriteAllText(outPath, report.ToString());

            Assert.Inconclusive("Measurement only:" + System.Environment.NewLine + report);
        }
    }
}
