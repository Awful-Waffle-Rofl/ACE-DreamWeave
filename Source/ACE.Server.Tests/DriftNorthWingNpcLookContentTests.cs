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
    /// Content pins for the six quest NPCs of the Drift north wing (a tallykeeper and a quartermaster at each of the
    /// Citadel, Excavations and Den doors): each is a person of their own in an outfit of their own, and the Lugian
    /// wing unit places no guards. Pure file + regex parsing of the committed SQL; no database and no client dats,
    /// so whether a PaletteTemplate exists in an item's ClothingTable is NOT covered here.
    /// </summary>
    [TestClass]
    public class DriftNorthWingNpcLookContentTests
    {
        // In the order they stand along the wall, seen from the room.
        private static readonly int[] Npcs = { 1008471, 1008470, 1008474, 1008472, 1009289, 1009288 };

        // PropertyDataId rows that fix the face and hair. A missing one is rolled at random on every spawn
        // (Creature.GenerateNewFace): eyes/nose/mouth textures (9-11) and their defaults (12-14), hair, eye and
        // skin palettes (15-17), head model (18).
        private static readonly int[] FaceDids = { 9, 10, 11, 12, 13, 14, 15, 16, 17, 18 };

        // PropertyInt.ClothingPriority of every retail item these six wear, as read from ace_world. Two pieces whose
        // bits overlap cannot both be equipped (Creature_Equipment.WieldedLocationIsAvailable).
        private static readonly Dictionary<int, int> ClothingPriority = new Dictionary<int, int>
        {
            { 53, 3072 },     // Studded Leather Cuirass
            { 59, 32768 },    // Studded Leather Gauntlets
            { 84, 768 },      // Studded Leather Leggings
            { 87, 4096 },     // Platemail Pauldrons
            { 115, 65536 },   // Leather Boots
            { 130, 104 },     // Shirt (underwear)
            { 135, 16384 },   // Turban
            { 2598, 22 },     // Baggy Pants (underwear)
            { 4224, 15360 },  // Armoredillo Hide Coat
            { 4231, 15360 },  // Mattekar Hide Coat
            { 5588, 16384 },  // Scribe Hat
            { 5854, 81664 },  // Suikan Robe
            { 5901, 16384 },  // Kasa
            { 8372, 81664 },  // Yifan Dress
            { 8373, 81664 },  // Kiyafa Robe
            { 24260, 16384 }, // Miner's Hat
            { 28621, 768 },   // Diforsa Leggings
        };

        // The monster AI equips at most one underwear shirt and one pair of underwear pants
        // (Monster_Inventory.SelectWieldedClothing), so a second of either is silently not worn.
        private static readonly int[] UnderwearShirts = { 130 };
        private static readonly int[] UnderwearPants = { 2598 };

        private sealed class Look
        {
            public int Wcid;
            public string Sex;
            public string Heritage;
            public Dictionary<int, long> Dids;
            public List<(int Wcid, int Palette, double Shade)> Worn;
        }

        [TestMethod]
        public void NoTwoOfTheSix_ShareAnOutfit()
        {
            var looks = Npcs.Select(Load).ToList();

            Assert.IsTrue(looks.All(l => l.Worn.Count > 0), "every NPC wears something.");

            // By item set, not by dye: the six must differ in outline, so a recolour of the same pieces is not enough.
            var outfits = looks.Select(l => string.Join(",", l.Worn.Select(w => w.Wcid).OrderBy(w => w))).ToList();
            Assert.AreEqual(outfits.Count, outfits.Distinct().Count(), "two NPCs wear the same pieces: " + string.Join(" | ", outfits));
        }

        [TestMethod]
        public void NoTwoOfTheSix_ShareABodyAndFace()
        {
            var faces = new List<string>();

            foreach (var look in Npcs.Select(Load))
            {
                foreach (var did in FaceDids)
                    Assert.IsTrue(look.Dids.ContainsKey(did), $"{look.Wcid}: DID {did} is missing, so the face is rolled at random on every spawn.");

                // Setup and skin are the body; head model, eyes, nose and mouth are the face.
                faces.Add(string.Join(",", new[] { 1, 17, 18, 9, 10, 11 }.Select(d => look.Dids[d].ToString("X8"))));
            }

            Assert.AreEqual(faces.Count, faces.Distinct().Count(), "two NPCs share a body and face: " + string.Join(" | ", faces));
        }

        [TestMethod]
        public void SexHeritageBodyAndSound_Agree_ThreeMenAndThreeWomen()
        {
            var looks = Npcs.Select(Load).ToList();

            foreach (var look in looks)
            {
                Assert.IsTrue(look.Sex == "Male" || look.Sex == "Female", $"{look.Wcid}: Sex '{look.Sex}'.");
                var female = look.Sex == "Female";

                Assert.IsTrue(new[] { "Aluvian", "Gharu'ndim", "Sho", "Viamontian" }.Contains(look.Heritage), $"{look.Wcid}: HeritageGroup '{look.Heritage}'.");
                Assert.AreEqual(female ? 0x0200004EL : 0x02000001L, look.Dids[1], $"{look.Wcid}: Setup.");
                Assert.AreEqual(0x09000001L, look.Dids[2], $"{look.Wcid}: MotionTable.");
                Assert.AreEqual(female ? 0x20000002L : 0x20000001L, look.Dids[3], $"{look.Wcid}: SoundTable.");
                Assert.AreEqual(0x30000000L, look.Dids[4], $"{look.Wcid}: CombatTable.");
            }

            Assert.AreEqual(3, looks.Count(l => l.Sex == "Male"), "three men.");
            Assert.AreEqual(3, looks.Count(l => l.Sex == "Female"), "three women.");
            Assert.IsTrue(looks.Select(l => l.Heritage).Distinct().Count() >= 3, "at least three heritages.");
        }

        [TestMethod]
        public void EveryListedPiece_IsWorn_NoneRefused()
        {
            foreach (var look in Npcs.Select(Load))
            {
                var covered = 0;

                foreach (var (wcid, palette, shade) in look.Worn)
                {
                    Assert.IsTrue(ClothingPriority.TryGetValue(wcid, out var priority), $"{look.Wcid}: add {wcid}'s ClothingPriority to this test.");
                    Assert.AreEqual(0, covered & priority, $"{look.Wcid}: {wcid} overlaps an earlier piece and would not be worn.");
                    covered |= priority;

                    Assert.IsTrue(palette > 0, $"{look.Wcid}: {wcid} has no palette template.");
                    Assert.IsTrue(shade >= 0 && shade <= 1, $"{look.Wcid}: {wcid} shade {shade}.");
                }

                Assert.IsTrue(look.Worn.Count(w => UnderwearShirts.Contains(w.Wcid)) <= 1, $"{look.Wcid}: one underwear shirt at most.");
                Assert.IsTrue(look.Worn.Count(w => UnderwearPants.Contains(w.Wcid)) <= 1, $"{look.Wcid}: one pair of underwear pants at most.");
            }
        }

        [TestMethod]
        public void LugianWingUnit_PlacesNoGuards_AndStillSweepsTheirGuids()
        {
            var text = File.ReadAllText(FindContentFile("realms", "drift_lugian_wing.sql"));
            var noBlock = Regex.Replace(text, @"/\*.*?\*/", "", RegexOptions.Singleline);
            var rows = Regex.Matches(noBlock, @"^\s*\(1,\s*(0x[0-9A-Fa-f]+),\s*(\d+),", RegexOptions.Multiline)
                .Select(m => (Guid: Convert.ToInt64(m.Groups[1].Value, 16), Wcid: int.Parse(m.Groups[2].Value)))
                .ToList();

            Assert.AreEqual(1, rows.Count(r => r.Wcid == 1008466), "positive control: the Citadel portal row parses.");

            var guards = rows.Where(r => r.Wcid == 1001013 || r.Wcid == 1001440 || r.Wcid == 1001441).ToList();
            Assert.AreEqual(0, guards.Count, "the wing unit places no guard weenie.");
            Assert.IsFalse(rows.Any(r => r.Guid >= 0x70007E87 && r.Guid <= 0x70007E8E), "the eight removed guard guids are not reused.");

            StringAssert.Contains(text, "-- @owns: guid:1:0x70007E87-0x70007E96");
            StringAssert.Contains(text, "`guid` BETWEEN 0x70007E87 AND 0x70007E96", "the DELETE keeps sweeping the removed guards.");
        }

        private static Look Load(int wcid)
        {
            var text = File.ReadAllText(FindContentFile(Path.Combine("sql", "weenies"), $"{wcid} *.sql"));
            var inv = CultureInfo.InvariantCulture;

            string Str(int type) => Regex.Match(text, $@"\({wcid},\s+{type}, '((?:[^']|'')*)'\)").Groups[1].Value.Replace("''", "'");

            var didBlock = Regex.Match(text, @"INSERT INTO `weenie_properties_d_i_d`.*?;", RegexOptions.Singleline).Value;
            var worn = Regex.Matches(text, $@"\({wcid},\s+2,\s+(\d+),\s+\d+,\s+(\d+),\s+([\d.]+),\s+False\)");

            return new Look
            {
                Wcid = wcid,
                Sex = Str(3),
                Heritage = Str(4),
                Dids = Regex.Matches(didBlock, $@"\({wcid},\s+(\d+),\s+(0x[0-9A-Fa-f]+)\)")
                    .ToDictionary(m => int.Parse(m.Groups[1].Value), m => Convert.ToInt64(m.Groups[2].Value, 16)),
                Worn = worn.Select(m => (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), double.Parse(m.Groups[3].Value, inv))).ToList(),
            };
        }

        private static string FindContentFile(string subdir, string pattern)
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);

            while (dir != null)
            {
                var folder = Path.Combine(dir.FullName, "Content", subdir);
                if (Directory.Exists(folder))
                {
                    var hits = Directory.GetFiles(folder, pattern);
                    if (hits.Length == 1)
                        return hits[0];
                }
                dir = dir.Parent;
            }

            Assert.Fail($"Could not locate exactly one Content/{subdir}/{pattern} by walking up from {AppContext.BaseDirectory}.");
            return null;
        }
    }
}
