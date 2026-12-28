using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.RegularExpressions;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.DriftTiers;
using ACE.Server.Entity;
using ACE.Server.Factories;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.ThreadDungeons;
using ACE.Server.ThreadDungeons.Defs;
using ACE.Server.WorldObjects;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>
    /// Shared readers and assertions for the boss-room Drift Tier content tests (Nexus Crawl, Virindi Rescue): the Curator's
    /// DriftCuratorContentTests helpers lifted out so the two newer tiers pin the same things the same way. Reads the committed Content files;
    /// no database.
    /// </summary>
    internal static class DriftBossRoomContentTestKit
    {
        internal static string WeenieDir()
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

        internal static string DynamicDir()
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

        internal static string WeenieSql(uint wcid)
        {
            var files = Directory.GetFiles(WeenieDir(), wcid + " *.sql");

            Assert.AreEqual(1, files.Length, $"exactly one weenie file for wcid {wcid}");
            return File.ReadAllText(files[0]).Replace("\r\n", "\n");
        }

        /// <summary>The weenie with its block comments and whole-line comments removed: header prose may name what was taken out.</summary>
        internal static string Code(uint wcid)
        {
            var sql = Regex.Replace(WeenieSql(wcid), @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);

            return Regex.Replace(sql, @"^[ \t]*--[^\n]*$", string.Empty, RegexOptions.Multiline);
        }

        internal static DriftTierDef Tier(string id)
        {
            var tier = DriftTierStore.ParseFile(id + ".json", PooledLootSourceText.ReadRaw("Content/drift-tiers/" + id + ".json"), out var d);

            Assert.IsNotNull(tier, d);
            return tier;
        }

        internal static string Block(string sql, string table)
        {
            var m = Regex.Match(sql, "INSERT INTO `weenie_properties_" + table + "`.*?;\n", RegexOptions.Singleline);

            return m.Success ? m.Value : string.Empty;
        }

        internal static long IntValue(uint wcid, int type)
        {
            var m = Regex.Match(Block(Code(wcid), "int"), $@"\({wcid},\s+{type},\s+(?<v>-?\d+)\)");

            Assert.IsTrue(m.Success, $"{wcid} carries PropertyInt {type}");
            return long.Parse(m.Groups["v"].Value);
        }

        internal static bool Int(uint wcid, int type, long value) => Regex.IsMatch(Block(Code(wcid), "int"), $@"\({wcid},\s+{type},\s+{value}\)");

        internal static bool HasBool(uint wcid, int type, string value) => Regex.IsMatch(Block(Code(wcid), "bool"), $@"\({wcid},\s+{type}, {value}\s*\)");

        internal static double FloatValue(uint wcid, int type)
        {
            var m = Regex.Match(Block(Code(wcid), "float"), $@"\({wcid},\s+{type},\s+(?<v>-?[\d.]+)\)");

            Assert.IsTrue(m.Success, $"{wcid} carries PropertyFloat {type}");
            return double.Parse(m.Groups["v"].Value, System.Globalization.CultureInfo.InvariantCulture);
        }

        internal static string RepoFile(string relative) => Path.Combine(ClassAbilityAffinityDeclarationTests.RepoRoot(), relative);

        /// <summary>
        /// The Threads kill-reward standard at one level and role: the creature has no authored XpOverride to anchor on, so the base is the XP
        /// ladder rung at its level (the boss term is the same rung), priced by DungeonPopulationBuilder.XpFor at the plan defaults (XpScale
        /// 2.7, XpMultiplier 1.0, BossXpMultiplier 1.0, solo) and LuminanceFor.
        /// </summary>
        internal static (long Xp, int Lum) Standard(int level, DungeonRole role, int bossLevel)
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

        /// <summary>The kill XP and luminance of <paramref name="wcid"/> equal the Threads standard at its level and role.</summary>
        internal static void AssertKillReward(uint wcid, int level, DungeonRole role, int bossLevel)
        {
            var (xp, lum) = Standard(level, role, bossLevel);

            Assert.IsTrue(xp > 0 && lum > 0, $"positive control: the standard prices {wcid} ({xp} XP, {lum} luminance)");
            Assert.AreEqual(xp, IntValue(wcid, 146), $"{wcid} XpOverride (146) equals DungeonPopulationBuilder.XpFor at level {level}, {role}");
            Assert.AreEqual(lum, IntValue(wcid, 332), $"{wcid} LuminanceAward (332) equals DungeonPopulationBuilder.LuminanceFor for the same base");
        }

        /// <summary>
        /// A spawned body is a mobile creature with no link to the retail quest chain (drift_tiers.md traps 4 and 8): no LocalSignal, no Activate,
        /// no ActivationTarget or any other instance-id row, no generator row, no AiImmobile, no MonsterCombatEffects. Its only emote sets are
        /// HeartBeat Motion sets, unless <paramref name="screamShout"/> names one Scream set of a single LocalBroadcast with that text.
        /// </summary>
        internal static void AssertMobileWithNoRetailLink(uint wcid, string screamShout = null)
        {
            var sql = Code(wcid);

            if (screamShout != null)
                sql = WithoutTheScreamSet(sql, screamShout);

            Assert.IsTrue(Regex.IsMatch(sql, $@"VALUES \({wcid}, 'ace{wcid}-[a-z0-9]+', 10, "), "a Creature");
            Assert.IsFalse(Regex.IsMatch(sql, @"\(@parent_id, \d+,\s+88\b"), "no LocalSignal action");
            Assert.IsFalse(Regex.IsMatch(sql, @"\(@parent_id, \d+,\s+15\b"), "no Activate action");
            Assert.IsFalse(sql.Contains("LocalSignal"));
            Assert.AreEqual(string.Empty, Block(sql, "i_i_d"), "no ActivationTarget (trap 8) or any other instance-id row");
            Assert.AreEqual(string.Empty, Block(sql, "generator"), "no generator row");
            Assert.IsFalse(HasBool(wcid, 52, "True"), "mobile: not AiImmobile (trap 4)");
            Assert.IsFalse(sql.Contains("MonsterCombatEffects"));

            foreach (var type in new[] { 81, 82 })
                Assert.IsFalse(Regex.IsMatch(Block(sql, "int"), $@"\({wcid},\s+{type},"), $"PropertyInt {type} is generator-only");

            foreach (var type in new[] { 41, 43, 121 })
                Assert.IsFalse(Regex.IsMatch(Block(sql, "float"), $@"\({wcid},\s+{type},"), $"PropertyFloat {type} is generator-only");

            // Every emote set the weenie keeps is a HeartBeat (category 5) of Motion actions, never a Death, Give or quest emote.
            foreach (Match m in Regex.Matches(sql, @"INSERT INTO `weenie_properties_emote` \(.*?\nVALUES \(\d+,\s+(?<cat>\d+)", RegexOptions.Singleline))
                Assert.AreEqual("5", m.Groups["cat"].Value, "only HeartBeat emote sets");

            Assert.IsFalse(Regex.IsMatch(sql, @"\(@parent_id,\s+\d+,\s+(?!5,)\d+,"), "every emote action is a Motion (type 5)");
        }

        /// <summary>Asserts exactly one Scream set (category 18) holding one LocalBroadcast (type 17) of <paramref name="shout"/>, and returns the SQL without it.</summary>
        private static string WithoutTheScreamSet(string sql, string shout)
        {
            var screams = Regex.Matches(sql, @"INSERT INTO `weenie_properties_emote` \([^\n]*\nVALUES \(\d+,\s+18\b.*?(?=INSERT INTO `weenie_properties_(?!emote_action)|\z)", RegexOptions.Singleline);

            Assert.AreEqual(1, screams.Count, "exactly one Scream set");

            var set = DriftTierClaimChainTests.Parse(screams[0].Value).Single();

            Assert.AreEqual(18, set.Category, "Scream");
            Assert.AreEqual(1, set.Actions.Count, "one action");
            Assert.AreEqual(17, set.Actions[0].Type, "LocalBroadcast only");
            Assert.AreEqual(shout, set.Actions[0].Message);
            return sql.Remove(screams[0].Index, screams[0].Length);
        }

        /// <summary>A wielded-weapon create_list row: destination 2 (Wield), stack 1, shade 0.</summary>
        private static string WieldRow(uint owner, uint weapon) => $@"\({owner}, 2, {weapon}, 1, 0, 0, False\)";

        /// <summary>No loot: no create_list beyond the <paramref name="wielded"/> weapon rows, and no DeathTreasureType (DID 35).</summary>
        internal static void AssertNoLoot(uint wcid, params uint[] wielded)
        {
            var sql = Code(wcid);

            if (wielded.Length == 0)
                Assert.AreEqual(string.Empty, Block(sql, "create_list"), "no wielded weapon, no ammunition, no loot");
            else
            {
                Assert.AreEqual(wielded.Length, Regex.Matches(Block(sql, "create_list"), $@"\({wcid},").Count, "only the wielded weapon rows");

                foreach (var weapon in wielded)
                    Assert.AreEqual(1, Regex.Matches(Block(sql, "create_list"), WieldRow(wcid, weapon)).Count, $"wields {weapon}");
            }
            Assert.IsFalse(Regex.IsMatch(Block(sql, "d_i_d"), $@"\({wcid},\s+35,"), "no DeathTreasureType (DID 35)");
        }

        /// <summary>The boss drops exactly <paramref name="count"/> guaranteed rows of its trophy (a non-stackable trophy takes one row per copy): destination 9 (Treasure), shade 0 (trap 2), nothing else, and no generic treasure.</summary>
        internal static void AssertDropsOnlyTheTrophy(uint boss, uint trophy, int count, params uint[] retailItems) =>
            AssertDropsOnlyTheTrophy(boss, trophy, count, Array.Empty<uint>(), retailItems);

        /// <summary>The same, for a boss that also wields <paramref name="wielded"/> (one destination 2 row each, not loot).</summary>
        internal static void AssertDropsOnlyTheTrophy(uint boss, uint trophy, int count, uint[] wielded, params uint[] retailItems)
        {
            var sql = Code(boss);
            var rows = Regex.Matches(Block(sql, "create_list"), $@"\({boss}, (?<dest>\d+), (?<wcid>\d+), (?<stack>\d+), (?<pal>\d+), (?<shade>-?[\d.]+), False\)").Cast<Match>().ToList();

            foreach (var weapon in wielded)
                Assert.AreEqual(1, rows.RemoveAll(r => Regex.IsMatch(r.Value, WieldRow(boss, weapon))), $"wields {weapon}");

            Assert.AreEqual(count, rows.Count, $"exactly {count} create_list row(s)");
            Assert.AreEqual(count + wielded.Length, Regex.Matches(Block(sql, "create_list"), $@"\({boss},").Count, "nothing else in the create list");
            foreach (var row in rows)
            {
                Assert.AreEqual("9", row.Groups["dest"].Value, "destination 9 = Contain | Treasure");
                Assert.AreEqual(trophy.ToString(), row.Groups["wcid"].Value, "the Drifted trophy");
                Assert.AreEqual("0", row.Groups["shade"].Value, "shade 0 = a guaranteed drop (trap 2: a non-zero shade is rolled as a probability and scaled by trophy_drop_rate)");
            }
            Assert.IsFalse(Regex.IsMatch(Block(sql, "d_i_d"), $@"\({boss},\s+35,"), "no generic DeathTreasureType");

            foreach (var retail in retailItems)
                Assert.IsFalse(sql.Contains(retail.ToString()), $"the retail item {retail} is never referenced");
        }

        /// <summary>
        /// The egg stands on its pedestal, in the site's landblock, within the 15 m rule of the site (the same check the runtime makes), the
        /// pedestal 5-12 m (flat) from the site and at least 10 m (flat) from every add point; the egg is 0.9 m above the pedestal.
        /// </summary>
        internal static void AssertEggOnPedestalWithinRule(DriftTierSummonerSiteDef site)
        {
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
            Assert.AreEqual(w.PedestalPosition.Cell, w.EggPosition.Cell, "the egg and its pedestal share a cell");
            Assert.IsTrue(Math.Abs(egg.Z - ped.Z - 0.9) < 0.3, $"the egg is about 0.9 m above the pedestal base, got {egg.Z - ped.Z:0.00}");

            foreach (var a in site.AddPositions ?? new List<DungeonSpawnPointDef>())
                Assert.IsTrue(Math.Sqrt(Math.Pow(egg.X - a.X, 2) + Math.Pow(egg.Y - a.Y, 2)) >= 10, "the pedestal is not on an add point");
        }

        /// <summary>No placement or realm unit places the shared egg or pedestal anywhere: the window spawns them.</summary>
        internal static void AssertNoPlacementUnitPlacesTheEggOrPedestal(string tierId)
        {
            var root = ClassAbilityAffinityDeclarationTests.RepoRoot();
            var offenders = new List<string>();

            foreach (var sub in new[] { "placements", "realms", "outdoor", "dungeons" })
            {
                var dir = Path.Combine(root, "Content", sub);

                if (!Directory.Exists(dir))
                    continue;

                foreach (var file in Directory.EnumerateFiles(dir, "*.sql", SearchOption.AllDirectories))
                {
                    var text = File.ReadAllText(file);

                    if (!text.Contains("landblock_instance", StringComparison.Ordinal))
                        continue;

                    // A landblock_instance row is (guid, weenie_Class_Id, obj_Cell_Id, ...): the egg or pedestal in the tier's landblock is an offender.
                    foreach (Match m in Regex.Matches(text, @"\(\s*\d+\s*,\s*(?:1008750|1008751)\s*,\s*(?<cell>\d+)\s*,"))
                        if (Tier(tierId).SummonerSites.Any(s => (uint.Parse(m.Groups["cell"].Value) >> 16) == (s.Position.Cell >> 16)))
                            offenders.Add(Path.GetRelativePath(root, file));
                }
            }

            Assert.AreEqual(0, offenders.Count, "a placed egg/pedestal in the tier's landblock would read Dormant whenever the window is closed: " + string.Join(", ", offenders));
        }

        /// <summary>The trophy: Bonded, Attuned, its own pickup quest (never the retail one), the rare underlay 0x06005B0C, and a pickup quest row of 20 h, unlimited.</summary>
        internal static void AssertTrophy(uint wcid, string pickupQuest, string retailQuest, uint retailWcid, string questFile)
        {
            var sql = Code(wcid);

            Assert.IsTrue(Int(wcid, 33, 1), "Bonded");
            Assert.IsTrue(Int(wcid, 114, 1), "Attuned");
            Assert.IsTrue(Regex.IsMatch(Block(sql, "string"), $@"\({wcid},\s+33, '{pickupQuest}'\)"), "PropertyString 33 (Quest) is the trophy's own pickup quest");
            Assert.IsFalse(sql.Contains(retailQuest), "never the retail item's quest string");
            Assert.IsFalse(sql.Contains(retailWcid.ToString()), "the retail item is never referenced");
            Assert.IsTrue(Regex.IsMatch(Block(sql, "d_i_d"), $@"\({wcid},\s+52, 0x06005B0C\)"), "IconUnderlay 0x06005B0C, the retail rare purple background");

            var quest = PooledLootSourceText.ReadRaw("Content/sql/quests/" + questFile);

            Assert.IsTrue(Regex.IsMatch(quest, $@"INSERT INTO `quest`[^;]*'{pickupQuest}', 72000, -1,"), "the pickup quest row: 20 h, unlimited");
        }

        internal static void AssertFilesAreAscii(IEnumerable<string> relatives)
        {
            foreach (var f in relatives)
            {
                Assert.IsTrue(File.Exists(RepoFile(f)), $"{f} exists");

                var bytes = File.ReadAllBytes(RepoFile(f));

                Assert.IsFalse(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF, $"{f}: no BOM");
                Assert.IsTrue(bytes.All(b => b == 9 || b == 10 || b == 13 || (b >= 32 && b < 127)), $"{f}: ASCII only, no control bytes");
            }
        }

        private static uint nextContentGuid = 0x70000A00;

        /// <summary>The world object the engine builds from a committed weenie's int, bool, float and string rows (plus a max health for a creature).</summary>
        internal static WorldObject BuildFromContent(uint wcid)
        {
            TestGameTables.EnsureInitialized();

            var sql = Code(wcid);
            var type = int.Parse(Regex.Match(sql, $@"VALUES \({wcid}, '[^']+', (?<t>\d+), ").Groups["t"].Value);

            Dictionary<int, string> Rows(string table) => Regex.Matches(Block(sql, table), $@"\({wcid},\s+(?<k>\d+),\s+(?<v>'(?:[^']|'')*'|[^\s)]+)\s*\)")
                .ToDictionary(m => int.Parse(m.Groups["k"].Value), m => m.Groups["v"].Value);

            var weenie = new Weenie
            {
                WeenieClassId = wcid,
                WeenieType = (WeenieType)type,
                PropertiesInt = Rows("int").ToDictionary(kv => (PropertyInt)kv.Key, kv => int.Parse(kv.Value, CultureInfo.InvariantCulture)),
                PropertiesBool = Rows("bool").ToDictionary(kv => (PropertyBool)kv.Key, kv => bool.Parse(kv.Value)),
                PropertiesFloat = Rows("float").ToDictionary(kv => (PropertyFloat)kv.Key, kv => double.Parse(kv.Value, CultureInfo.InvariantCulture)),
                PropertiesString = Rows("string").ToDictionary(kv => (PropertyString)kv.Key, kv => kv.Value.Trim('\'').Replace("''", "'")),
                PropertiesAttribute2nd = new Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd> { [PropertyAttribute2nd.MaxHealth] = new PropertiesAttribute2nd { InitLevel = 100 } },
            };

            var wo = WorldObjectFactory.CreateWorldObject(weenie, new ObjectGuid(nextContentGuid++));

            Assert.IsNotNull(wo, $"{wcid}: WorldObjectFactory returned null");
            return wo;
        }

        /// <summary>What a hit by <paramref name="attacker"/> with <paramref name="weapon"/> resolves for both hollow flags: exactly one half.</summary>
        internal static void AssertResolvesHalfHollow(WorldObject weapon, WorldObject attacker)
        {
            Assert.AreEqual(0.5, HollowMath.Resolve(weapon, attacker, PropertyBool.IgnoreMagicArmor), "IgnoreMagicArmor");
            Assert.AreEqual(0.5, HollowMath.Resolve(weapon, attacker, PropertyBool.IgnoreMagicResist), "IgnoreMagicResist");
        }

        internal static string WeenieRelative(uint wcid) => "Content/sql/weenies/" + Path.GetFileName(Directory.GetFiles(WeenieDir(), wcid + " *.sql").Single());
    }
}
