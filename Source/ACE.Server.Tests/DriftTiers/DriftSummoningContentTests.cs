using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using ACE.Server.DriftTiers;
using ACE.Server.Tests.ThreadDungeons;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>
    /// Pins the shipped Summoning content (WP7) against the tier JSON that consumes it: every wcid summoning.json names is authored,
    /// every body it spawns is mobile and carries no retail counter link, the commanders drop their Drifted tome (and, since 2026-12-03,
    /// not the retail one), and each site's window egg stands inside the 15 m site rule on its pedestal. Reads the committed Content
    /// files; no database.
    /// </summary>
    [TestClass]
    public class DriftSummoningContentTests
    {
        private static string WeenieDir()
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            {
                var candidate = Path.Combine(dir.FullName, "Content", "sql", "weenies");

                if (Directory.Exists(candidate))
                    return candidate;
            }

            Assert.Fail($"Could not find Content/sql/weenies by walking up from {AppContext.BaseDirectory}");
            return null;
        }

        private static string WeenieSql(uint wcid)
        {
            var files = Directory.GetFiles(WeenieDir(), wcid + " *.sql");

            Assert.AreEqual(1, files.Length, $"exactly one weenie file for wcid {wcid}");
            return File.ReadAllText(files[0]).Replace("\r\n", "\n");
        }

        private static DriftTierDef Tier()
        {
            var tier = DriftTierStore.ParseFile("summoning.json", PooledLootSourceText.ReadRaw("Content/drift-tiers/summoning.json"), out var d);

            Assert.IsNotNull(tier, d);
            return tier;
        }

        private static string Block(string sql, string table)
        {
            var m = Regex.Match(sql, "INSERT INTO `weenie_properties_" + table + "`.*?;\n", RegexOptions.Singleline);

            return m.Success ? m.Value : string.Empty;
        }

        private static IEnumerable<uint> CreatureWcids(DriftTierDef t)
            => t.SummonerSites.SelectMany(s => s.AllAddWcids().Prepend(s.BossWcid))
                .Concat(t.DefenseDef.Waves.SelectMany(w => w.WcidPool))
                .Concat(t.DefenseDef.Finale.EscortWcidPool)
                .Concat(t.DefenseDef.Finale.BossWcids)
                .Distinct();

        [TestMethod]
        public void EveryWcidTheTierNames_HasExactlyOneAuthoredWeenie()
        {
            var t = Tier();
            var all = t.TurnIn.TomeWcids.Concat(CreatureWcids(t)).Append(t.DefenseDef.KnightWcid).Concat(t.DefenseDef.Portals.Select(p => p.Wcid)).Distinct().ToList();

            Assert.AreEqual(3 + 3 + 3 + 3 + 8 + 1 + 3, all.Count, "tomes, commanders, adds, finale bosses, trash, knight, portals");

            foreach (var wcid in all)
                StringAssert.Contains(WeenieSql(wcid), $"-- @owns: wcid:{wcid}\n", wcid.ToString());
        }

        [TestMethod]
        public void EverySpawnedBody_IsAMobileCreature_WithNoRetailCounterLink()
        {
            foreach (var wcid in CreatureWcids(Tier()))
            {
                var sql = Regex.Replace(WeenieSql(wcid), @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);   // header prose may name what was removed
                sql = Regex.Replace(sql, @"^[ \t]*--[^\n]*$", string.Empty, RegexOptions.Multiline);   // and a commented-out row must not fail a "must not carry" pin

                StringAssert.Contains(sql, $"VALUES ({wcid}, 'ace{wcid}-", wcid.ToString());
                Assert.IsTrue(Regex.IsMatch(sql, @"VALUES \(\d+, 'ace\d+-[a-z0-9]+', 10, "), $"{wcid} is a Creature");
                Assert.IsFalse(Regex.IsMatch(Block(sql, "bool"), @"\(\d+,\s+52,"), $"{wcid} must not set AiImmobile (PropertyBool 52): the runner refuses an immobile body");
                Assert.AreEqual(string.Empty, Block(sql, "i_i_d"), $"{wcid} must not carry an ActivationTarget (retail 39348/50/52 point at the Summoning boss counter)");
                Assert.IsFalse(Regex.IsMatch(sql, @"\(@parent_id, \d+, 15,"), $"{wcid} must not carry an Activate emote");
                Assert.IsFalse(sql.Contains("LocalSignal") || Regex.IsMatch(sql, @"\(@parent_id, \d+, 88,"), $"{wcid} must not signal a retail event");
            }
        }

        [TestMethod]
        public void EveryCommander_DropsItsDriftedTome_AndNotTheRetailTome()
        {
            var t = Tier();
            var retail = new Dictionary<uint, uint> { [1008759] = 40252, [1008760] = 40251, [1008761] = 40253 };
            var drifted = new Dictionary<uint, uint> { [1008759] = 1008755, [1008760] = 1008756, [1008761] = 1008757 };

            foreach (var site in t.SummonerSites)
            {
                var sql = WeenieSql(site.BossWcid);

                Assert.IsFalse(Regex.IsMatch(sql, $@"\({site.BossWcid}, \d+, {retail[site.BossWcid]}, "), $"{site.BossWcid} no longer drops the retail tome (owner 2026-12-03: only the Drift tome)");
                Assert.IsTrue(Regex.IsMatch(sql, $@"\({site.BossWcid}, 9, {drifted[site.BossWcid]}, \d+, \d+, 0, False\)"), $"{site.BossWcid} drops its Drifted tome, guaranteed (Treasure shade 0 = no roll)");
                Assert.IsTrue(t.TurnIn.TomeWcids.Contains(drifted[site.BossWcid]));
                Assert.IsTrue(Regex.IsMatch(sql, @"\(\d+, +39, 1\.8\)"), "commander ObjScale 1.8");
            }
        }

        [TestMethod]
        public void KillRewards_FollowTheContentCall_AndTheBossesAreTallerThanTheirEscorts()
        {
            var t = Tier();

            bool Int(uint wcid, int type, int value) => Regex.IsMatch(Block(WeenieSql(wcid), "int"), $@"\({wcid},\s+{type}, {value}\)");

            foreach (var wcid in t.DefenseDef.Waves.SelectMany(w => w.WcidPool).Concat(t.SummonerSites.SelectMany(s => s.AllAddWcids())).Distinct())
                Assert.IsTrue(Int(wcid, 146, 1000000) && Int(wcid, 332, 250), $"{wcid}: trash and Vanguard pay 1,000,000 XP / 250 luminance");

            foreach (var wcid in t.SummonerSites.Select(s => s.BossWcid))
                Assert.IsTrue(Int(wcid, 146, 2500000) && Int(wcid, 332, 600), $"{wcid}: commanders pay 2,500,000 / 600");

            foreach (var wcid in t.DefenseDef.Finale.BossWcids)
            {
                Assert.IsTrue(Int(wcid, 146, 5000000) && Int(wcid, 332, 1000), $"{wcid}: finale bosses pay 5,000,000 / 1,000");
                Assert.IsTrue(Regex.IsMatch(Block(WeenieSql(wcid), "float"), $@"\({wcid},\s+39, 2\.6\)"), $"{wcid}: ObjScale 2.6, above the 2.3 High Priest escort");
            }

            var sentinel = Block(WeenieSql(1008775), "create_list");

            Assert.IsTrue(sentinel.Contains("38928") && sentinel.Contains("40266") && !sentinel.Contains("38922"), "the Sentinel wields one shield (the T'thuun Aegis)");
            Assert.IsFalse(Regex.IsMatch(WeenieSql(1008771), @"VALUES \(1008771, 3, "), "the Blight-caller has no Death emote (a per-kill broadcast would spam ~10 lines per run)");
        }

        [TestMethod]
        public void AGraftedBody_RestatesItsHeadPart_BeforeItsPaletteRows()
        {
            // A creature with any anim_part/palette row ignores its ClothingBase (Creature_Networking.CalculateObjDesc), so the commanders,
            // adds and finale bosses must carry the head anim_part (index 16) as well as the palette rows.
            foreach (var wcid in new uint[] { 1008759, 1008760, 1008761, 1008762, 1008763, 1008764, 1008768, 1008769, 1008770, 1008778 })
            {
                var sql = WeenieSql(wcid);

                Assert.IsTrue(Regex.IsMatch(Block(sql, "anim_part"), $@"\({wcid}, 16, \d+\)"), $"{wcid} restates the head part");
                Assert.IsTrue(Regex.Matches(Block(sql, "palette"), @"\(\d+, \d+, \d+, \d+\)").Count >= 3, $"{wcid} carries the full palette row set");
            }
        }

        [TestMethod]
        public void EverySummonerEgg_StandsWithin15MetresOfItsSite_OnItsPedestal()
        {
            // Since 2026-12-03 the eggs are not placed: each site's pedestal window spawns its egg and pedestal (the old static points).
            foreach (var site in Tier().SummonerSites)
            {
                var egg = site.Window?.EggPosition;
                var pedestal = site.Window?.PedestalPosition;

                Assert.IsNotNull(egg, site.SiteId);
                Assert.IsNotNull(pedestal, site.SiteId);
                Assert.AreEqual(site.Position.Cell >> 16, egg.Cell >> 16, "same landblock");
                Assert.IsTrue(Math.Sqrt(Math.Pow(egg.X - site.Position.X, 2) + Math.Pow(egg.Y - site.Position.Y, 2) + Math.Pow(egg.Z - site.Position.Z, 2)) <= DriftSummonerLogic.SiteRadiusMetres, site.SiteId);
                Assert.AreEqual((pedestal.Cell, pedestal.X, pedestal.Y), (egg.Cell, egg.X, egg.Y), "the egg stands on its pedestal");
                Assert.IsTrue(egg.Z > pedestal.Z, "the egg sits above the pedestal base");
            }
        }
    }
}
