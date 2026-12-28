using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

using ACE.DatLoader;
using ACE.DatLoader.FileTypes;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// A creature with any anim_part, palette or texture_map row skips its ClothingBase (Creature_Networking.cs CalculateObjDesc), so
    /// a graft that restates a part's ClothingBase model must restate that part's texture swaps too, or the new model draws with the
    /// Setup's default texture. Real cases (2026-12-02): the Drifted Curator's face (part 9, texture 83890028 -> 83898250) and the
    /// Drifted Raid Commanders' part 16. Scope, on purpose: only parts the weenie restates with the SAME model id as the ClothingBase
    /// effect; older grafts drop whole parts deliberately, and a part with a different model owns its own textures.
    /// RequiresDatFiles: Inconclusive without ACE_DAT_PATH, skipped in CI.
    /// </summary>
    [TestClass]
    public class GraftedWeenieTextureDatTests
    {
        private static readonly Regex Start = new Regex(@"INSERT INTO `weenie` \(", RegexOptions.Compiled);
        private static readonly Regex Type = new Regex(@"INSERT INTO `weenie` \([^\n]*\)\s*VALUES \(\s*(?<id>\d+)\s*,\s*'[^']*'\s*,\s*(?<type>\d+)", RegexOptions.Compiled);
        private static readonly Regex Did = new Regex(@"\(\s*(?<id>\d+)\s*,\s*(?<key>\d+)\s*,\s*(?<val>0x[0-9A-Fa-f]+|\d+)\s*\)", RegexOptions.Compiled);
        private static readonly Regex Block = new Regex(@"INSERT INTO `weenie_properties_(?<table>d_i_d|anim_part|texture_map)`[^\n]*\nVALUES(?<body>.*?);", RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex Triple = new Regex(@"\(\s*(?<id>\d+)\s*,\s*(?<a>\d+)\s*,\s*(?<b>\d+)\s*\)", RegexOptions.Compiled);
        private static readonly Regex Quad = new Regex(@"\(\s*(?<id>\d+)\s*,\s*(?<a>\d+)\s*,\s*(?<b>\d+)\s*,\s*(?<c>\d+)\s*\)", RegexOptions.Compiled);

        private static uint Num(string s) => s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? Convert.ToUInt32(s.Substring(2), 16) : uint.Parse(s);

        [TestMethod]
        [TestCategory("RequiresDatFiles")]
        public void EveryGraftedCreature_RestatesTheTextureSwaps_OfEveryPartItRestatesWithTheSameModel()
        {
            var skipReason = Initialize();

            if (skipReason != null)
                Assert.Inconclusive(skipReason);

            var content = ContentPaletteOrderTests.ContentDir();
            var failures = new List<string>();
            var checkedWeenies = 0;
            var unreadable = 0;
            var noEffect = 0;

            foreach (var file in Directory.EnumerateFiles(content, "*.sql", SearchOption.AllDirectories))
            {
                var whole = File.ReadAllText(file);

                if (!whole.Contains("INSERT INTO `weenie` ", StringComparison.Ordinal))
                    continue;

                // One evaluation per weenie statement block, so a multi-weenie file never pools one weenie's rows into another's.
                var starts = Start.Matches(whole).Cast<Match>().Select(m => m.Index).ToList();

                for (var s = 0; s < starts.Count; s++)
                {
                    var text = ContentPaletteOrderTests.StripComments(whole.Substring(starts[s], (s + 1 < starts.Count ? starts[s + 1] : whole.Length) - starts[s]));
                    var t = Type.Match(text);

                    if (!t.Success || t.Groups["type"].Value != "10")
                        continue;

                    var id = t.Groups["id"].Value;
                    uint setup = 0, clothingBase = 0;
                    var animParts = new Dictionary<uint, uint>();
                    var textures = new HashSet<(uint Index, uint Old)>();
                    var grafted = false;

                    foreach (Match b in Block.Matches(text))
                    {
                        var table = b.Groups["table"].Value;

                        if (table == "d_i_d")
                        {
                            foreach (Match m in Did.Matches(b.Groups["body"].Value).Where(m => m.Groups["id"].Value == id))
                            {
                                if (m.Groups["key"].Value == "1") setup = Num(m.Groups["val"].Value);
                                else if (m.Groups["key"].Value == "7") clothingBase = Num(m.Groups["val"].Value);
                            }
                        }
                        else if (table == "anim_part")
                        {
                            grafted = true;

                            foreach (Match m in Triple.Matches(b.Groups["body"].Value).Where(m => m.Groups["id"].Value == id))
                                animParts[uint.Parse(m.Groups["a"].Value)] = uint.Parse(m.Groups["b"].Value);
                        }
                        else
                        {
                            grafted = true;

                            foreach (Match m in Quad.Matches(b.Groups["body"].Value).Where(m => m.Groups["id"].Value == id))
                                textures.Add((uint.Parse(m.Groups["a"].Value), uint.Parse(m.Groups["b"].Value)));
                        }
                    }

                    // a palette row alone also skips the ClothingBase (Creature_Networking.cs CalculateObjDesc)
                    grafted |= text.Contains("INSERT INTO `weenie_properties_palette`", StringComparison.Ordinal);

                    if (!grafted || setup == 0 || clothingBase == 0)
                        continue;

                    ClothingTable clothing;

                    try { clothing = DatManager.PortalDat.ReadFromDat<ClothingTable>(clothingBase); }
                    catch (Exception) { clothing = null; }

                    if (clothing == null)
                    {
                        unreadable++;
                        failures.Add($"{Path.GetRelativePath(content, file)} (wcid {id}): ClothingBase 0x{clothingBase:X8} could not be read from the dat");
                        continue;
                    }

                    if (!clothing.ClothingBaseEffects.TryGetValue(setup, out var effect))
                    {
                        noEffect++;
                        continue;
                    }

                    checkedWeenies++;

                    foreach (var part in effect.CloObjectEffects)
                    {
                        if (!animParts.TryGetValue(part.Index, out var model) || model != part.ModelId)
                            continue;

                        foreach (var tex in part.CloTextureEffects)
                            if (!textures.Contains((part.Index, tex.OldTexture)))
                                failures.Add($"{Path.GetRelativePath(content, file)} (wcid {id}): part {part.Index} restates model {part.ModelId} but not the ClothingBase texture swap {tex.OldTexture} -> {tex.NewTexture}");
                    }
                }
            }

            var counts = $"checked {checkedWeenies}, unreadable {unreadable}, no ClothingBase effect for the Setup {noEffect}";

            // Measured 2026-12-02: 59 grafted creatures with a ClothingBase effect for their Setup (8 more have none). A drop means the scan stopped seeing weenies.
            Assert.IsTrue(checkedWeenies >= 55, $"the scan is not reading the content ({counts})");
            Assert.AreEqual(0, failures.Count, $"a grafted creature skips its ClothingBase, so restate the texture swaps with the model ({counts}):\n" + string.Join("\n", failures));
        }

        private static string Initialize()
        {
            if (DatManager.PortalDat != null)
                return null;

            var candidates = new List<string>();
            var fromEnv = System.Environment.GetEnvironmentVariable("ACE_DAT_PATH");

            if (!string.IsNullOrWhiteSpace(fromEnv))
                candidates.Add(fromEnv);

            candidates.Add(@"C:\ACE\Dats\");
            candidates.Add(@"C:\Turbine\Asheron's Call\");

            var datDir = candidates.FirstOrDefault(c => File.Exists(Path.Combine(c, "client_portal.dat")));

            if (datDir == null)
                return $"Skipped: client_portal.dat not found in any of [{string.Join(", ", candidates)}]. Set ACE_DAT_PATH.";

            try
            {
                System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
                DatManager.Initialize(datDir, true, false);
            }
            catch (Exception ex)
            {
                return $"Skipped: DatManager.Initialize({datDir}) failed: {ex.Message}";
            }

            return DatManager.PortalDat == null ? $"Skipped: DatManager.Initialize({datDir}) did not produce a PortalDat." : null;
        }
    }
}
