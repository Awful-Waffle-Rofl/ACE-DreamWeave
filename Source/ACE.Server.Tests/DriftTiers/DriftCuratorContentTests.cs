using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.RegularExpressions;
using ACE.Server.DriftTiers;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.ThreadDungeons;
using ACE.Server.ThreadDungeons.Defs;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>
    /// Pins the shipped Drift Curator content (Content/drift-tiers/curator.json and weenies 1008800-1008802) against the tier JSON that
    /// consumes it: the spec values, one authored weenie per wcid, no link to the retail Curator's quest chain, the Drifted shard drop,
    /// the kill rewards (recomputed from the Threads kill-reward standard, never a literal), the cast-only turret, the shard's own pickup
    /// quest, and the egg and pedestal placement. Reads the committed Content files; no database.
    /// </summary>
    [TestClass]
    public class DriftCuratorContentTests
    {
        private const uint Curator = 1008800, Turret = 1008801, Shard = 1008802;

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

        private static string DynamicDir()
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            {
                var candidate = Path.Combine(dir.FullName, "Content", "dungeons", "dynamic");

                if (File.Exists(Path.Combine(candidate, "modifiers.json")))
                    return candidate;
            }

            Assert.Fail($"Could not find Content/dungeons/dynamic by walking up from {AppContext.BaseDirectory}");
            return null;
        }

        private static string WeenieSql(uint wcid)
        {
            var files = Directory.GetFiles(WeenieDir(), wcid + " *.sql");

            Assert.AreEqual(1, files.Length, $"exactly one weenie file for wcid {wcid}");
            return File.ReadAllText(files[0]).Replace("\r\n", "\n");
        }

        /// <summary>The weenie with its block comments and whole-line comments removed: header prose may name what was taken out.</summary>
        private static string Code(uint wcid)
        {
            var sql = Regex.Replace(WeenieSql(wcid), @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);

            return Regex.Replace(sql, @"^[ \t]*--[^\n]*$", string.Empty, RegexOptions.Multiline);
        }

        private static DriftTierDef Tier()
        {
            var tier = DriftTierStore.ParseFile("curator.json", PooledLootSourceText.ReadRaw("Content/drift-tiers/curator.json"), out var d);

            Assert.IsNotNull(tier, d);
            return tier;
        }

        private static string Block(string sql, string table)
        {
            var m = Regex.Match(sql, "INSERT INTO `weenie_properties_" + table + "`.*?;\n", RegexOptions.Singleline);

            return m.Success ? m.Value : string.Empty;
        }

        private static bool Int(uint wcid, int type, long value) => Regex.IsMatch(Block(Code(wcid), "int"), $@"\({wcid},\s+{type},\s+{value}\)");

        private static long IntValue(uint wcid, int type)
        {
            var m = Regex.Match(Block(Code(wcid), "int"), $@"\({wcid},\s+{type},\s+(?<v>-?\d+)\)");

            Assert.IsTrue(m.Success, $"{wcid} carries PropertyInt {type}");
            return long.Parse(m.Groups["v"].Value);
        }

        private static bool HasBool(uint wcid, int type, string value) => Regex.IsMatch(Block(Code(wcid), "bool"), $@"\({wcid},\s+{type}, {value}\s*\)");

        // ---- the tier file ----

        [TestMethod]
        public void AGraftedBody_RestatesItsHeadPart_BeforeItsPaletteRows()
        {
            // A creature with any anim_part/palette row ignores its ClothingBase (Creature_Networking.CalculateObjDesc), so the Curator must
            // restate the head part (index 9 -> 0x01000D9E = 16780702) and a FULL-range base palette before its accents. The robe sits in
            // palette units 240-255, so the base is split 0:128 + 128:128 (a 0:248 row leaves half the robe retail-coloured).
            var sql = Code(Curator);

            Assert.IsTrue(Regex.IsMatch(Block(sql, "anim_part"), @"\(1008800, 9, 16780702\)"), "the head part is restated");
            Assert.IsTrue(sql.IndexOf("weenie_properties_anim_part", StringComparison.Ordinal) < sql.IndexOf("weenie_properties_palette", StringComparison.Ordinal), "head part before palette rows");

            var rows = Regex.Matches(Block(sql, "palette"), @"\(1008800, (?<pal>\d+), (?<off>\d+), (?<len>\d+)\)")
                .Select(m => (pal: m.Groups["pal"].Value, off: int.Parse(m.Groups["off"].Value), len: int.Parse(m.Groups["len"].Value))).ToList();

            // Weenie palette rows load in (sub_Palette_Id, offset, length) order (WorldDatabase.cs:242), so the rows are non-overlapping and listed in that order:
            // neck accent, blade accent, then the base around them (ContentPaletteOrderTests proves file order equals load order for every weenie).
            CollectionAssert.AreEqual(new[] { ("67113857", 32, 32), ("67113857", 176, 32), ("67115958", 0, 32), ("67115958", 64, 112), ("67115958", 208, 48) }, rows, "accents, then the base split around them");
            Assert.AreEqual(256 - 64, rows.Where(r => r.pal == "67115958").Sum(r => r.len), "the base covers the whole palette minus the 64 accent units, robe units 240-255 included");
            Assert.IsTrue(Regex.IsMatch(Block(sql, "texture_map"), @"\(1008800, 9, 83890028, 83898250\)"), "the face texture swap of the ClothingBase is restated");
        }

        [TestMethod]
        public void CuratorJson_Loads_SummonerOnly_WithTheSpecValues()
        {
            var t = Tier();

            Assert.AreEqual("curator", t.Id);
            Assert.IsTrue(t.Enabled);
            Assert.IsTrue(t.IsSummonerOnly);
            Assert.IsNull(t.TurnIn);
            Assert.IsNull(t.DefenseDef);
            Assert.AreEqual(250, t.MinPlayerTargetLevel);
            Assert.AreEqual(1, t.SummonerSites.Count);

            var site = t.SummonerSites[0];

            Assert.AreEqual("sanctum", site.SiteId);
            Assert.AreEqual(1498677569u, site.Position.Cell);
            Assert.AreEqual(Curator, site.BossWcid);
            Assert.AreEqual(500, site.BossLevel);
            Assert.AreEqual(800, site.BossDisplayLevel);
            Assert.AreEqual(Turret, site.AddWcid);
            Assert.AreEqual(4, site.AddCount);
            Assert.AreEqual(475, site.AddLevel);
            CollectionAssert.AreEqual(new uint[] { 1498677571, 1498677588, 1498677537, 1498677567 }, site.AddPositions.Select(p => p.Cell).ToArray());
            Assert.AreEqual(30, site.TetherRadius);
            Assert.AreEqual(900, site.TtlSeconds);
            Assert.AreEqual(300, site.RearmSeconds);
            Assert.AreEqual(120, site.IdleDespawnSeconds);
            Assert.AreEqual(60, site.AddsLingerSeconds);
            Assert.AreEqual(51992u, site.Window.OpenOnDeathOfWcid);
            Assert.AreEqual(300, site.Window.OpenSeconds);
            CollectionAssert.AreEqual(new[] { "TormentWave1" }, site.Window.HoldEvents);
            CollectionAssert.AreEqual(new[] { "ClosePortalDoor" }, site.Window.HoldSignals);
        }

        [TestMethod]
        public void EveryWcidTheTierNames_HasExactlyOneAuthoredWeenie()
        {
            var t = Tier();
            var site = t.SummonerSites[0];
            var named = site.AllAddWcids().Prepend(site.BossWcid).Distinct().ToArray();

            CollectionAssert.AreEquivalent(new[] { Curator, Turret }, named);

            // The shard is named by the boss's create_list, not by the JSON.
            StringAssert.Contains(Code(Curator), $"(1008800, 9, {Shard}, ", "the boss drops the shard");

            foreach (var wcid in named.Append(Shard))
                StringAssert.Contains(WeenieSql(wcid), $"-- @owns: wcid:{wcid}\n", wcid.ToString());
        }

        [TestMethod]
        public void Egg_IsWithin15m_OfTheSite_OnItsPedestal_AndClearOfTheTurrets()
        {
            var site = Tier().SummonerSites[0];
            var w = site.Window;
            var egg = new Vector3(w.EggPosition.X, w.EggPosition.Y, w.EggPosition.Z);
            var ped = new Vector3(w.PedestalPosition.X, w.PedestalPosition.Y, w.PedestalPosition.Z);
            var pos = new Vector3(site.Position.X, site.Position.Y, site.Position.Z);

            Assert.AreEqual(site.Position.Cell >> 16, w.EggPosition.Cell >> 16, "same landblock");
            Assert.AreEqual(site.Position.Cell >> 16, w.PedestalPosition.Cell >> 16, "same landblock");
            Assert.IsTrue(Vector3.Distance(egg, pos) <= DriftSummonerLogic.SiteRadiusMetres, "the egg resolves to the site (15 m rule)");
            Assert.IsTrue(Vector3.Distance(egg, pos) <= 15f, "|egg - site| <= 15");

            var flat = Math.Sqrt(Math.Pow(egg.X - pos.X, 2) + Math.Pow(egg.Y - pos.Y, 2));

            Assert.IsTrue(flat >= 5 && flat <= 12, $"the pedestal stands 5-12 m from the site, got {flat:0.0}");
            Assert.AreEqual((w.PedestalPosition.X, w.PedestalPosition.Y), (w.EggPosition.X, w.EggPosition.Y), "the egg stands on its pedestal");
            Assert.IsTrue(Math.Abs(egg.Z - ped.Z - 0.9) < 0.3, $"the egg is about 0.9 m above the pedestal base, got {egg.Z - ped.Z:0.00}");

            foreach (var a in site.AddPositions)
                Assert.IsTrue(Math.Sqrt(Math.Pow(egg.X - a.X, 2) + Math.Pow(egg.Y - a.Y, 2)) >= 10, "the pedestal is not on a turret point");
        }

        // ---- the Drift Curator ----

        [TestMethod]
        public void DriftCurator_HasNoRetailLink()
        {
            var sql = Code(Curator);

            Assert.IsFalse(Regex.IsMatch(sql, @"\(@parent_id, \d+,\s+88\b"), "no LocalSignal (BossDead would close the retail chain)");
            Assert.IsFalse(Regex.IsMatch(sql, @"\(@parent_id, \d+,\s+15\b"), "no Activate emote");
            Assert.IsFalse(sql.Contains("LocalSignal") || sql.Contains("BossDead"), "no BossDead");
            Assert.AreEqual(string.Empty, Block(sql, "i_i_d"), "no ActivationTarget (trap 8) or any other instance-id row");
            Assert.AreEqual(string.Empty, Block(sql, "generator"), "no generator row (retail spawns 51762)");
            Assert.IsFalse(sql.Contains("51762"), "no retail generated child");
            Assert.IsFalse(sql.Contains("52008"), "the retail shard is never referenced");

            // The generator-only ints and floats retail 51992 carries.
            foreach (var type in new[] { 81, 82 })
                Assert.IsFalse(Regex.IsMatch(Block(sql, "int"), $@"\({Curator},\s+{type},"), $"PropertyInt {type} is generator-only");

            foreach (var type in new[] { 41, 43, 121 })
                Assert.IsFalse(Regex.IsMatch(Block(sql, "float"), $@"\({Curator},\s+{type},"), $"PropertyFloat {type} is generator-only");

            Assert.IsFalse(HasBool(Curator, 52, "True"), "mobile: the Curator is not AiImmobile");
            Assert.IsTrue(Regex.IsMatch(Block(sql, "float"), $@"\({Curator},\s+39,\s+1\.7\)"), "ObjScale 1.7 (Twilight Magenta look, 1.4x retail)");
            Assert.IsFalse(sql.Contains("forcing him again for a time into his prison"), "the Death broadcast is reworded, not retail's");
            Assert.IsTrue(Regex.IsMatch(sql, @"\(@parent_id,\s+0,\s+16\s+, 0, 1, NULL, '"), "the Death WorldBroadcast (emote type 16) is still present");
        }

        [TestMethod]
        public void DriftCurator_Drops20DriftedShardRows_LikeRetail()
        {
            var sql = Code(Curator);

            Assert.AreEqual(20, Regex.Matches(sql, @"\(1008800, 9, 1008802, 0, 0, 1, False\)").Count);
            Assert.AreEqual(20, Regex.Matches(Block(sql, "create_list"), @"\(1008800,").Count, "nothing else in the create list");
        }

        [TestMethod]
        public void DriftCurator_HasNoMonsterEffects()
        {
            Assert.IsFalse(Code(Curator).Contains("MonsterCombatEffects"));
            Assert.IsFalse(Code(Turret).Contains("MonsterCombatEffects"));
        }

        // ---- kill rewards: recomputed from the Threads standard ----

        /// <summary>
        /// The Threads kill-reward standard at one level and role: the creature has no authored XpOverride of its own to anchor on, so the
        /// base is the XP ladder rung at its level (the boss term, LadderXp at bossLevel, is the same rung for the Curator), priced by
        /// DungeonPopulationBuilder.XpFor at the plan defaults (XpScale 2.7, XpMultiplier 1.0, BossXpMultiplier 1.0, solo) and
        /// LuminanceFor (base XP / 4000 rounded half-up to 50, x RoleRate x LumScale 2.7 x LumMultiplier 1.0).
        /// </summary>
        private static (long Xp, int Lum) Standard(int level, DungeonRole role, int bossLevel)
        {
            var store = ThreadDungeonStore.Load(DynamicDir());
            var plan = new DungeonSpawnPlan();

            Assert.IsTrue(store.XpLadder.Count > 0, "the committed Threads XP ladder loaded");
            Assert.AreEqual(DungeonPopulationLimits.DefaultXpScale, plan.XpScale, "the plan carries the default XP scale");
            Assert.AreEqual(DungeonPopulationLimits.DefaultLumScale, plan.LumScale, "the plan carries the default luminance scale");
            Assert.AreEqual(1, plan.GroupRosterSize, "a solo plan");

            var baseXp = DungeonPopulationBuilder.BaseXp(store.XpLadder, null, level, role, bossLevel);

            return (DungeonPopulationBuilder.XpFor(plan, baseXp, role), DungeonPopulationBuilder.LuminanceFor(plan, baseXp, level, role));
        }

        [TestMethod]
        public void DriftCurator_KillReward_IsTheThreadsStandard_AtBossLevel500()
        {
            var site = Tier().SummonerSites[0];
            var (xp, lum) = Standard(site.BossLevel, DungeonRole.Boss, site.BossLevel);

            Assert.IsTrue(xp > 0 && lum > 0, $"positive control: the standard prices the boss ({xp} XP, {lum} luminance)");
            Assert.AreEqual(xp, IntValue(Curator, 146), "XpOverride (146) equals DungeonPopulationBuilder.XpFor at the ladder rung for level 500, Boss");
            Assert.AreEqual(lum, IntValue(Curator, 332), "LuminanceAward (332) equals DungeonPopulationBuilder.LuminanceFor for the same base");
        }

        [TestMethod]
        public void Turret_KillReward_IsTheThreadsStandard_AtAddLevel475()
        {
            var site = Tier().SummonerSites[0];
            var (xp, lum) = Standard(site.AddLevel, DungeonRole.Elite, 0);

            Assert.IsTrue(xp > 0 && lum > 0, $"positive control: the standard prices the turret ({xp} XP, {lum} luminance)");
            Assert.AreEqual(xp, IntValue(Turret, 146), "XpOverride (146) equals DungeonPopulationBuilder.XpFor at the ladder rung for level 475, Elite");
            Assert.AreEqual(lum, IntValue(Turret, 332), "LuminanceAward (332) equals DungeonPopulationBuilder.LuminanceFor for the same base");
        }

        // ---- the turret ----

        [TestMethod]
        public void Turret_IsImmobileCastOnly_WithNoWeaponsOrLoot()
        {
            var sql = Code(Turret);

            Assert.IsTrue(Regex.IsMatch(sql, @"VALUES \(1008801, 'ace1008801-[a-z0-9]+', 10, "), "a Creature");
            Assert.IsTrue(HasBool(Turret, 52, "True"), "AiImmobile (PropertyBool 52)");
            Assert.IsTrue(HasBool(Turret, 9105, "True"), "AiCastOnly (PropertyBool 9105)");
            Assert.AreEqual(string.Empty, Block(sql, "create_list"), "no wielded weapon, no ammunition, no loot");
            Assert.IsFalse(Regex.IsMatch(Block(sql, "d_i_d"), @"\(1008801,\s+35,"), "no DeathTreasureType (DID 35)");
            Assert.IsFalse(sql.Contains("weenie_properties_emote"), "no emotes");
            Assert.AreEqual(string.Empty, Block(sql, "i_i_d"));
            Assert.AreEqual(string.Empty, Block(sql, "generator"));

            var spells = Regex.Matches(Block(sql, "spell_book"), @"\(1008801,\s+(?<id>\d+),\s+(?<p>[\d.]+)\)").Select(m => int.Parse(m.Groups["id"].Value)).ToList();

            CollectionAssert.AreEquivalent(new[] { 4312, 4450, 4451, 4483 }, spells, "the Lothus Archmage's targeted spells, less 4643 (probability 0) and the 360-degree ring 1788");
        }

        [TestMethod]
        public void Turret_CastsOnEveryMagicInterval_InEveryTargetState()
        {
            // Owner 2026-12-03: the turret never skips a cast roll. The selector rolls Preferred then Neutral, each in row
            // order, skipping Redundant rows; the certain row must be a DAMAGE spell so a fresh target is not debuffed forever.
            var rows = Regex.Matches(Block(Code(Turret), "spell_book"), @"\(1008801,\s+(?<id>\d+),\s+(?<p>[\d.]+)\)")
                .Select(m => new KeyValuePair<int, float>(int.Parse(m.Groups["id"].Value), float.Parse(m.Groups["p"].Value, System.Globalization.CultureInfo.InvariantCulture)))
                .ToList();

            CollectionAssert.AreEqual(new[] { 4312, 4483, 4450, 4451 }, rows.Select(r => r.Key).ToList(), "roll order is row order");

            // ace_world spell rows (stat_Mod_Type / key / val, e_Type) with their DAT categories
            const ACE.Entity.Enum.EnchantmentTypeFlags imperilType = (ACE.Entity.Enum.EnchantmentTypeFlags)41088, vulnType = (ACE.Entity.Enum.EnchantmentTypeFlags)20488;
            ACE.Server.Entity.MonsterSpellShape Shape(int id) => id switch
            {
                4312 => ACE.Server.Entity.MonsterSpellShape.FromSpellFields(imperilType, 0, -225.0f, ACE.Entity.Enum.DamageType.Undef, ACE.Entity.Enum.SpellCategory.ArmorLowering),
                4483 => ACE.Server.Entity.MonsterSpellShape.FromSpellFields(vulnType, 70, 3.1f, ACE.Entity.Enum.DamageType.Undef, ACE.Entity.Enum.SpellCategory.ElectricVulnerability),
                4450 => ACE.Server.Entity.MonsterSpellShape.FromSpellFields(0, 0, 94.0f, ACE.Entity.Enum.DamageType.Electric),
                4451 => ACE.Server.Entity.MonsterSpellShape.FromSpellFields(0, 0, 204.0f, ACE.Entity.Enum.DamageType.Electric),
                _ => throw new InvalidOperationException($"unexpected spell {id}"),
            };

            var imperil = new KeyValuePair<ACE.Entity.Enum.SpellCategory, ACE.Server.Entity.CarriedEnchantment>(ACE.Entity.Enum.SpellCategory.ArmorLowering, new ACE.Server.Entity.CarriedEnchantment(imperilType, 0, -225.0f, 250));
            var vuln = new KeyValuePair<ACE.Entity.Enum.SpellCategory, ACE.Server.Entity.CarriedEnchantment>(ACE.Entity.Enum.SpellCategory.ElectricVulnerability, new ACE.Server.Entity.CarriedEnchantment(vulnType, 70, 3.1f, 250));
            ACE.Server.Entity.VulnerabilityProfile State(bool hasImperil, bool hasVuln)
            {
                var layers = new[] { imperil, vuln }.Where(l => (l.Key == imperil.Key && hasImperil) || (l.Key == vuln.Key && hasVuln)).ToDictionary(l => l.Key, l => l.Value);
                return new ACE.Server.Entity.VulnerabilityProfile(1.0f, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, hasVuln ? 3.1f : 1.0f, hasImperil ? -225 : 0, layers);
            }

            foreach (var (hasImperil, hasVuln) in new[] { (false, false), (true, false), (false, true), (true, true) })
            {
                var profile = State(hasImperil, hasVuln);
                var label = $"imperil={hasImperil} vuln={hasVuln}";

                foreach (var draw in new[] { 0.0, 0.999999 })
                    Assert.IsTrue(ACE.Server.Entity.MonsterSpellSelector.TrySelect(rows, Shape, profile, () => draw, out _), $"{label}: casts with every roll drawing {draw}");

                var rng = new Random(2026);
                var damage = 0;
                const int n = 20000;
                for (var i = 0; i < n; i++)
                {
                    Assert.IsTrue(ACE.Server.Entity.MonsterSpellSelector.TrySelect(rows, Shape, profile, () => rng.NextDouble(), out var id), $"{label}: a cast every interval");
                    if (id == 4450 || id == 4451) damage++;
                }

                Assert.IsTrue(damage > n / 3, $"{label}: damage spells get a real share ({damage} of {n})");
            }
        }

        // ---- the shard ----

        [TestMethod]
        public void Shard_CarriesItsOwnPickupQuest_NeverTheRetailOne()
        {
            var sql = Code(Shard);

            Assert.IsTrue(Int(Shard, 33, 1), "Bonded");
            Assert.IsTrue(Int(Shard, 114, 1), "Attuned");
            Assert.IsTrue(Regex.IsMatch(Block(sql, "string"), @"\(1008802,\s+33, 'DriftCuratorShardPickup'\)"), "PropertyString 33 (Quest) is the shard's own pickup quest");
            Assert.IsFalse(Code(Shard).Contains("TormentShardPickup"), "never the retail shard's quest string");
            Assert.IsTrue(Regex.IsMatch(Block(sql, "d_i_d"), @"\(1008802,\s+52, 0x060065FB\)"), "IconUnderlay 0x060065FB, as on the Drifted tomes");
            Assert.IsFalse(sql.Contains("52008"));

            var quest = PooledLootSourceText.ReadRaw("Content/sql/quests/DriftCuratorShardPickup.sql");

            Assert.IsTrue(Regex.IsMatch(quest, @"INSERT INTO `quest`[^;]*'DriftCuratorShardPickup', 72000, -1,"), "the pickup quest row: 20 h, unlimited");
        }

        // ---- every authored file ----

        [TestMethod]
        public void Files_AreAscii()
        {
            var files = new List<string> { "Content/drift-tiers/curator.json", "Content/sql/quests/DriftCuratorReward.sql", "Content/sql/quests/DriftCuratorShardPickup.sql",
                "Content/sql/patches/drift_curator_reward.sql" };

            foreach (var wcid in new[] { Curator, Turret, Shard })
                files.Add("Content/sql/weenies/" + Path.GetFileName(Directory.GetFiles(WeenieDir(), wcid + " *.sql").Single()));

            foreach (var f in files)
            {
                Assert.IsTrue(File.Exists(Path.Combine(ClassAbilityAffinityDeclarationTests.RepoRoot(), f)), $"{f} exists");

                var bytes = File.ReadAllBytes(Path.Combine(ClassAbilityAffinityDeclarationTests.RepoRoot(), f));

                Assert.IsFalse(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF, $"{f}: no BOM");
                Assert.IsTrue(bytes.All(b => b == 9 || b == 10 || b == 13 || (b >= 32 && b < 127)), $"{f}: ASCII only, no control bytes");
            }
        }
    }
}
