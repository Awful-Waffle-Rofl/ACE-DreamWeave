using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

using ACE.DatLoader;
using ACE.Entity.Enum;
using ACE.DatLoader.Entity;
using ACE.Server.Tests.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>
    /// The damage dial does not scale damage-over-time ticks (DriftDifficulty's doc comment), so no tier creature may carry a DoT
    /// spell while that stays true. This reads every fork weenie the tier files name (any key ending in wcid/wcids, ids of 1000000 and
    /// up), takes each one's weenie_properties_spell_book rows from Content/sql/weenies, and checks every spell against the real
    /// portal dat: the DamageOverTime spell flag and every damage-over-time category Spell.IsDamageOverTime names, plus DFBleedDamage
    /// (heal-over-time categories excluded). Spell.IsDamageOverTime's third branch (StatModKey = DamageOverTime) reads ace_world.spell
    /// and is NOT checked here. Skips (Inconclusive) when the dats are absent.
    /// </summary>
    [TestClass]
    public class DriftTierDotSpellTests
    {
        internal static IReadOnlyList<uint> TierForkWcids()
        {
            var ids = new SortedSet<uint>();

            foreach (var name in new[] { "curator.json", "summoning.json" })
            {
                var text = PooledLootSourceText.ReadRaw("Content/drift-tiers/" + name);

                foreach (Match m in Regex.Matches(text, @"""[A-Za-z]*[Ww]cid(?:s|Pool)?""\s*:\s*\[?([\d,\s]+)"))
                    foreach (Match n in Regex.Matches(m.Groups[1].Value, @"\d+"))
                        if (uint.TryParse(n.Value, out var id) && id >= 1000000)
                            ids.Add(id);
            }

            return ids.ToList();
        }

        /// <summary>wcid -> the spell ids of its spell_book rows (empty when it has none).</summary>
        internal static Dictionary<uint, List<uint>> SpellBooks(IEnumerable<uint> wcids)
        {
            var dir = Path.GetDirectoryName(PooledLootSourceText.ReadPath("Content/sql/weenies/1008768 Drifted Kazyk Ri, Rift-Sovereign.sql"));
            var books = new Dictionary<uint, List<uint>>();

            foreach (var wcid in wcids)
            {
                var files = Directory.GetFiles(dir, wcid + " *.sql");

                Assert.AreEqual(1, files.Length, $"{wcid}: exactly one weenie file");

                var sql = File.ReadAllText(files[0]);
                var block = Regex.Match(sql, @"INSERT INTO `weenie_properties_spell_book`[^;]*;");

                books[wcid] = block.Success
                    ? Regex.Matches(block.Value, @"\(\s*\d+\s*,\s*(\d+)\s*,").Select(x => uint.Parse(x.Groups[1].Value)).ToList()
                    : new List<uint>();
            }

            return books;
        }

        [TestMethod]
        public void The_tier_files_name_the_fork_creatures_and_their_spell_books_parse()
        {
            var wcids = TierForkWcids();

            CollectionAssert.IsSubsetOf(new uint[] { 1008758, 1008768, 1008769, 1008770, 1008771, 1008774, 1008778, 1008800, 1008801 }, wcids.ToList(), "control: the bosses, adds, knight and wave/escort pool creatures are found");

            var books = SpellBooks(wcids);

            Assert.IsTrue(books[1008768].Count > 0 && books[1008800].Count > 0, "control: the bosses' spell books parse");
        }

        [TestMethod]
        [TestCategory("RequiresDatFiles")]
        public void No_tier_creature_casts_a_damage_over_time_spell()
        {
            var datDir = new[] { Environment.GetEnvironmentVariable("ACE_DAT_PATH"), @"C:\ACE\Dats\", @"C:\Turbine\Asheron's Call\" }
                .FirstOrDefault(c => !string.IsNullOrWhiteSpace(c) && File.Exists(Path.Combine(c, "client_portal.dat")));

            if (datDir == null)
                Assert.Inconclusive("Skipped: client_portal.dat not found (set ACE_DAT_PATH).");

            if (DatManager.PortalDat == null)
            {
                System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
                DatManager.Initialize(datDir, true, false);
            }

            var table = DatManager.PortalDat.SpellTable.Spells;

            // Control: the check recognises real DoTs, found by category in the dat rather than by a remembered id.
            var knownDot = table.FirstOrDefault(kv => kv.Value.Category == SpellCategory.NetherDamageOverTimeRaising);

            Assert.IsNotNull(knownDot.Value, "control: the dat has a nether DoT spell");
            Assert.IsTrue(IsDot(knownDot.Value), $"control: {knownDot.Key} {knownDot.Value.Name} reads as a DoT");

            var offenders = new List<string>();
            var checkedSpells = 0;

            foreach (var (wcid, spells) in SpellBooks(TierForkWcids()))
            {
                foreach (var id in spells)
                {
                    Assert.IsTrue(table.TryGetValue(id, out var spell), $"{wcid}: spell {id} is in the dat");
                    checkedSpells++;

                    if (IsDot(spell))
                        offenders.Add($"{wcid}: {id} {spell.Name} ({spell.Category})");
                }
            }

            Assert.IsTrue(checkedSpells > 50, $"control: {checkedSpells} spell rows checked");
            Assert.AreEqual(0, offenders.Count, "a tier creature casts a DoT the damage dial does not scale:\n" + string.Join("\n", offenders));
        }

        private static bool IsDot(SpellBase s)
        {
            switch (s.Category)
            {
                case SpellCategory.DamageOverTimeRaising:
                case SpellCategory.AetheriaProcDamageOverTimeRaising:
                case SpellCategory.NetherDamageOverTimeRaising:
                case SpellCategory.NetherDamageOverTimeRaising2:
                case SpellCategory.NetherDamageOverTimeRaising3:
                case SpellCategory.DFBleedDamage:
                    return true;
                case SpellCategory.HealOverTimeRaising:
                case SpellCategory.AetheriaProcHealthOverTimeRaising:
                    return false;
            }

            return ((SpellFlags)s.Bitfield).HasFlag(SpellFlags.DamageOverTime);
        }
    }
}
