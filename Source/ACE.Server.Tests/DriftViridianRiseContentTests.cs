using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Content pins for the Drift Viridian Rise (realm 1 copy of the Viridian Rise dungeon). Pure file and regex parsing of the committed
    /// SQL under Content/, same idiom as DriftRynthidContentTests. Later tasks add their own methods here and reuse <see cref="LoadWeenieSql"/>,
    /// <see cref="LoadQuestSql"/> and <see cref="ParseEmoteSets"/>.
    /// </summary>
    [TestClass]
    public class DriftViridianRiseContentTests
    {
        private const int ArrivalPlate = 1009051;
        private const int RecallScroll = 53302;
        private const string ArrivalQuest = "DriftViridianHubArrival";

        // ---- reusable helpers ----

        private static string FindContentDir()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);

            while (dir != null)
            {
                var candidate = Path.Combine(dir.FullName, "Content");

                if (Directory.Exists(candidate) && Directory.Exists(Path.Combine(candidate, "sql", "weenies")))
                    return candidate;

                dir = dir.Parent;
            }

            Assert.Fail($"Could not locate the repo's Content/ directory by walking up from {AppContext.BaseDirectory}.");
            return null;
        }

        /// <summary>Reads Content/sql/weenies/&lt;wcid&gt; *.sql with CRLF normalised, block comments (the enum-name annotations) stripped.</summary>
        internal static string LoadWeenieSql(int wcid)
        {
            var dir = Path.Combine(FindContentDir(), "sql", "weenies");
            var file = Directory.EnumerateFiles(dir, wcid + " *.sql").OrderBy(f => f, StringComparer.Ordinal).FirstOrDefault();
            Assert.IsNotNull(file, $"no weenie SQL file for wcid {wcid}");
            return StripBlockComments(File.ReadAllText(file).Replace("\r\n", "\n"));
        }

        /// <summary>Reads Content/sql/quests/&lt;name&gt;.sql, same normalisation as <see cref="LoadWeenieSql"/>.</summary>
        internal static string LoadQuestSql(string name)
        {
            var file = Path.Combine(FindContentDir(), "sql", "quests", name + ".sql");
            Assert.IsTrue(File.Exists(file), $"no quest SQL file for {name}");
            return StripBlockComments(File.ReadAllText(file).Replace("\r\n", "\n"));
        }

        private static string StripBlockComments(string sql) => Regex.Replace(sql, @"/\*.*?\*/", "", RegexOptions.Singleline);

        /// <summary>One emote action row: type id, message (quest name for quest emotes), item wcid and stack size where present.</summary>
        internal sealed record EmoteAction(int Order, int Type, string Message, int? Wcid, int? StackSize);

        /// <summary>One emote set: category id, its quest string (QuestSuccess/QuestFailure sets), and its actions in order.</summary>
        internal sealed record EmoteSet(int Category, string Quest, List<EmoteAction> Actions);

        /// <summary>Parses every weenie_properties_emote set (and its actions) out of a comment-stripped weenie SQL.</summary>
        internal static List<EmoteSet> ParseEmoteSets(string sql)
        {
            var sets = new List<EmoteSet>();
            var setRx = new Regex(@"INSERT INTO `weenie_properties_emote` \([^)]*\)\s*VALUES\s*(\([^;]*\));", RegexOptions.Singleline);
            var actionRx = new Regex(@"INSERT INTO `weenie_properties_emote_action` \([^)]*\)\s*VALUES\s*([^;]*);", RegexOptions.Singleline);

            foreach (Match m in setRx.Matches(sql))
            {
                var f = Fields(m.Groups[1].Value);
                var set = new EmoteSet(int.Parse(f[1]), Unquote(f[6]), new List<EmoteAction>());

                // The action INSERT that belongs to this set is the first one after it and before the next set INSERT.
                var start = m.Index + m.Length;
                var next = setRx.Match(sql, start);
                var end = next.Success ? next.Index : sql.Length;
                var am = actionRx.Match(sql, start);

                if (am.Success && am.Index < end)
                {
                    foreach (var row in Regex.Matches(am.Groups[1].Value, @"\(@parent_id,[^\n]*\)").Cast<Match>())
                    {
                        var a = Fields(row.Value);
                        set.Actions.Add(new EmoteAction(
                            int.Parse(a[1]), int.Parse(a[2]), Unquote(a[6]),
                            a[27] == "NULL" ? null : int.Parse(a[27]),
                            a[28] == "NULL" ? null : int.Parse(a[28])));
                    }
                }

                sets.Add(set);
            }

            return sets;
        }

        private static string Unquote(string s) => s == "NULL" ? null : s.Trim('\'').Replace("''", "'");

        /// <summary>Splits one SQL tuple "(a, 'b, c', NULL)" into trimmed fields, respecting single-quoted strings.</summary>
        private static List<string> Fields(string tuple)
        {
            var body = tuple.Trim().TrimEnd(',', ';').Trim();
            body = body.Substring(1, body.LastIndexOf(')') - 1);
            var fields = new List<string>();
            var sb = new StringBuilder();
            var inQuote = false;

            for (var i = 0; i < body.Length; i++)
            {
                var c = body[i];
                if (c == '\'') inQuote = !inQuote;
                if (c == ',' && !inQuote) { fields.Add(sb.ToString().Trim()); sb.Clear(); continue; }
                sb.Append(c);
            }

            fields.Add(sb.ToString().Trim());
            return fields;
        }

        private static int IntProp(string weenieSql, int wcid, int type)
        {
            var m = Regex.Match(weenieSql, $@"\({wcid},\s+{type},\s+(-?\d+)\)");
            Assert.IsTrue(m.Success, $"weenie {wcid} has no int property {type}");
            return int.Parse(m.Groups[1].Value);
        }

        // ---- Task 7: first-visit recall scroll ----

        [TestMethod]
        public void Arrival_grant_is_stamp_guarded()
        {
            var sql = LoadWeenieSql(ArrivalPlate);

            // A PressurePlate (weenie type 24) whose activation response is exactly Emote (0x800): PressurePlate.OnActivate -> base
            // WorldObject.OnActivate -> OnEmote -> EmoteManager.OnActivation runs the Activation (category 8) set for the stepping player.
            StringAssert.Contains(sql, "VALUES (1009051, 'ace1009051-driftviridianrisearrivalplate', 24,");
            Assert.AreEqual(0x800, IntProp(sql, ArrivalPlate, 83), "ActivationResponse must be Emote only");

            var sets = ParseEmoteSets(sql);

            // PressurePlate keeps one ResetTimestamp per plate, shared by every player: a nonzero ResetInterval (float 11) would make the
            // plate refuse a second player for that long (no scroll, no stamp). The quest is the per-character guard, so the plate has no float 11.
            Assert.IsFalse(sql.Contains("weenie_properties_float"), "plate must not carry a ResetInterval (its only float would be 11)");

            // Activation set: tests the quest first and does nothing else.
            var activation = sets.Single(s => s.Category == 8);
            Assert.AreEqual(1, activation.Actions.Count);
            Assert.AreEqual(21, activation.Actions[0].Type, "first action must be InqQuest");
            Assert.AreEqual(ArrivalQuest, activation.Actions[0].Message);

            // Not-done branch (InqQuest -> QuestFailure when the character has not stamped it): Give 53302 x1, then StampQuest.
            var notDone = sets.Single(s => s.Category == 13);
            Assert.AreEqual(ArrivalQuest, notDone.Quest);
            Assert.AreEqual(2, notDone.Actions.Count);
            Assert.AreEqual(3, notDone.Actions[0].Type, "Give");
            Assert.AreEqual(RecallScroll, notDone.Actions[0].Wcid);
            Assert.AreEqual(1, notDone.Actions[0].StackSize);
            Assert.AreEqual(22, notDone.Actions[1].Type, "StampQuest");
            Assert.AreEqual(ArrivalQuest, notDone.Actions[1].Message);

            // Done branch is silent: a QuestSuccess (12) set exists only because content-lint requires the pair, and it holds NO actions.
            var done = sets.Single(s => s.Category == 12);
            Assert.AreEqual(ArrivalQuest, done.Quest);
            Assert.AreEqual(0, done.Actions.Count, "the done branch must give and stamp nothing");
            Assert.AreEqual(3, sets.Count);

            // Quest row: once per character.
            var quest = LoadQuestSql(ArrivalQuest);
            StringAssert.Contains(quest, "VALUES ('" + ArrivalQuest + "', 0, 1,");
        }

        // ---- Task 6: drift kill tasks ----
        #region Task 6 kill tasks

        private static readonly (int Wcid, string Name, string Family)[] KillTaskNpcs =
        {
            (1009155, "Drift Brellegia", "Anek"),
            (1009156, "Drift Aangesilus", "Wasp"),
            (1009157, "Drift Swift", "Zefir"),
        };

        // Retail weenies whose KillQuest (string 45) is a KilltaskViridian* quest, read from ace_world_prod.
        private static readonly (int Wcid, string Family)[] RetailCounted =
        {
            (52583, "Anek"), (52585, "Anek"), (52587, "Anek"), (52589, "Anek"), (72189, "Anek"), (72190, "Anek"), (72194, "Anek"), (72195, "Anek"),
            (52616, "Wasp"), (52617, "Wasp"), (52618, "Wasp"), (52619, "Wasp"), (52620, "Wasp"),
            (52519, "Zefir"), (52573, "Zefir"), (52574, "Zefir"), (52575, "Zefir"),
        };

        private static string RepoRoot() => Directory.GetParent(FindContentDir()).FullName;

        private static List<string[]> ReadTsv(string relPath)
        {
            var file = Path.Combine(RepoRoot(), relPath.Replace('/', Path.DirectorySeparatorChar));
            Assert.IsTrue(File.Exists(file), $"missing {relPath}");
            return File.ReadAllLines(file).Skip(1).Where(l => l.Trim().Length > 0).Select(l => l.Split('\t')).ToList();
        }

        private static string StringProp(string weenieSql, int wcid, int type)
        {
            var m = Regex.Match(weenieSql, $@"\({wcid},\s+{type},\s+'((?:[^']|'')*)'\)");
            return m.Success ? m.Groups[1].Value : null;
        }

        [TestMethod]
        public void KillQuest_strings_are_disjoint()
        {
            var map = ReadTsv("tools/drift-viridian-rise/wcid-map.tsv").Where(r => r[0] != "0").ToDictionary(r => int.Parse(r[0]), r => int.Parse(r[1]));
            var drift = ReadTsv("tools/drift-viridian-rise/killquest.tsv").ToDictionary(r => int.Parse(r[0]), r => r[1]);

            // Drift side: every retail counted wcid's drift clone is listed with the matching drift string, and nothing else is listed.
            foreach (var (retail, family) in RetailCounted)
            {
                var clone = map[retail];
                Assert.IsTrue(drift.TryGetValue(clone, out var q), $"drift clone {clone} of retail {retail} missing from killquest.tsv");
                Assert.AreEqual("DriftKilltaskViridian" + family, q, $"drift clone {clone} of retail {retail}");
            }

            Assert.AreEqual(RetailCounted.Length, drift.Count, "killquest.tsv lists a wcid that is not a retail counted monster's clone");

            // Once a monster weenie exists its KillQuest must be the TSV string, never a retail one.
            var weenieDir = Path.Combine(FindContentDir(), "sql", "weenies");
            foreach (var (wcid, q) in drift)
            {
                var file = Directory.EnumerateFiles(weenieDir, wcid + " *.sql").FirstOrDefault();
                if (file == null) continue;
                var sql = StripBlockComments(File.ReadAllText(file).Replace("\r\n", "\n"));
                var ks = StringProp(sql, wcid, 45);
                Assert.IsTrue(ks == null || ks == q, $"weenie {wcid} KillQuest is '{ks}', expected '{q}'");
            }

            // No drift-block weenie names a retail KilltaskViridian* string anywhere (KillQuest, emotes).
            // Retail side: no weenie outside the drift wcid block names a drift one.
            foreach (var file in Directory.EnumerateFiles(weenieDir, "*.sql"))
            {
                var name = Path.GetFileName(file);
                var idm = Regex.Match(name, @"^(\d+)");
                if (!idm.Success) continue;
                var wcid = int.Parse(idm.Groups[1].Value);
                var sql = File.ReadAllText(file);
                var inBlock = wcid >= 1009050 && wcid <= 1009199;
                if (inBlock)
                    Assert.IsFalse(Regex.IsMatch(sql, "(?<!Drift)KilltaskViridian"), $"{name} names a retail KilltaskViridian* string");
                else
                    Assert.IsFalse(sql.Contains("DriftKilltaskViridian"), $"{name} (retail or other) names a drift kill quest");
            }
        }

        [TestMethod]
        public void Quest_rows_match()
        {
            foreach (var fam in new[] { "Anek", "Wasp", "Zefir" })
            {
                var counter = LoadQuestSql("DriftKilltaskViridian" + fam);
                StringAssert.Contains(counter, $"VALUES ('DriftKilltaskViridian{fam}', 0, 10,");
                var wait = LoadQuestSql("DriftKilltaskViridian" + fam + "Wait");
                StringAssert.Contains(wait, $"VALUES ('DriftKilltaskViridian{fam}Wait', 72000, -1,");
            }
        }

        [TestMethod]
        public void Drift_killtask_rewards_are_exact()
        {
            // The curator's reward row, copied column for column: every field except the action order.
            var curatorLine = File.ReadAllLines(Path.Combine(FindContentDir(), "sql", "patches", "drift_curator_reward.sql"))
                .Single(l => Regex.IsMatch(l, @"^\s*,\s*\(@parent_id,\s*\d+,\s*9007,"));
            var curatorFields = Fields(Regex.Match(StripBlockComments(curatorLine), @"\(@parent_id,.*\)").Value);

            foreach (var (wcid, name, family) in KillTaskNpcs)
            {
                var sql = LoadWeenieSql(wcid);
                StringAssert.Contains(sql, $"VALUES ({wcid}, 'ace{wcid}-", $"{name} class row");
                Assert.IsFalse(Regex.IsMatch(sql, "(?<!Drift)Killtask"), $"{name} still names a retail Killtask quest");

                var sets = ParseEmoteSets(sql);

                // Every quest string the emotes touch is a drift one (or the Level check).
                foreach (var s in sets)
                {
                    if (s.Quest != null) Assert.IsTrue(s.Quest.StartsWith("DriftKilltaskViridian" + family) || s.Quest.StartsWith("Level_200-999"), $"{name}: set quest {s.Quest}");
                    foreach (var a in s.Actions.Where(a => new[] { 21, 22, 30, 31, 70 }.Contains(a.Type)))
                        Assert.IsTrue(a.Message.StartsWith("DriftKilltaskViridian" + family), $"{name}: quest action {a.Type} names {a.Message}");
                }

                // No XP/luminance award types other than the single 9007 row.
                Assert.IsFalse(sets.SelectMany(s => s.Actions).Any(a => a.Type == 62 || a.Type == 113), $"{name} carries an AwardNoShareXP/AwardLuminance row");

                var done = sets.Where(s => s.Category == 12 && s.Quest == $"DriftKilltaskViridian{family}@KillTaskCompleted").ToList();
                Assert.AreEqual(1, done.Count, $"{name} completion branch");
                var acts = done[0].Actions;

                Assert.AreEqual(1, acts.Count(a => a.Type == 9007), $"{name}: exactly one 9007 row");
                var rawRow = Regex.Matches(sql, @"\(@parent_id,\s*\d+,\s*9007,[^\n]*\)").Single().Value;
                var fields = Fields(rawRow);
                Assert.AreEqual(curatorFields.Count, fields.Count);
                for (var i = 2; i < fields.Count; i++)
                    Assert.AreEqual(curatorFields[i], fields[i], $"{name}: 9007 column {i}");

                int Total(int itemWcid) => acts.Where(a => a.Type == 3 && a.Wcid == itemWcid).Sum(a => a.StackSize ?? 0);
                Assert.AreEqual(20, Total(52968), $"{name} Infused Amber Shard");
                Assert.AreEqual(5, Total(48746), $"{name} Aged Legendary Key");
                Assert.AreEqual(1, Total(20630), $"{name} trade note");
                Assert.AreEqual(3, acts.Where(a => a.Type == 3).Select(a => a.Wcid).Distinct().Count(), $"{name}: unexpected extra Give");

                // The retail level check is kept (Brellegia's retail row is Level_200-999_2).
                var check = sets.Single(s => s.Category == 7);
                Assert.IsTrue(check.Actions.Any(a => a.Type == 36 && a.Message.StartsWith("Level_200-999")), $"{name} level check");
            }
        }

        #endregion

        #region Task 5: generator, statue and portal clones

        private static readonly int[] CopiedLandblocks =
        {
            0xB34A, 0xB448, 0xB449, 0xB44A, 0xB44B, 0xB548, 0xB549, 0xB54A, 0xB54B, 0xB54C,
            0xB648, 0xB649, 0xB64A, 0xB64B, 0xB64C, 0xB749, 0xB74A, 0xB74B, 0x5966,
        };

        private const int PortalRealmKey = 9022;
        private const int TeleportTargetType = 99;

        /// <summary>Retail children a drift generator keeps on purpose: the linkable placeholder 3666 and the non-attackable props
        /// (Blossoming Nightbloom 52986, Amber Crystal 53011, Fiery Remains 53026 - every statue's own effect child -,
        /// Corrupted Amber Crystal 53217).</summary>
        private static readonly HashSet<int> RetailKeptGeneratorChildren = new() { 3666, 52986, 53011, 53026, 53217 };

        /// <summary>Landblocks a drift teleport may land in besides the 19 copied ones: 0xB34B is the first section start of the climb
        /// (retail portal 53061 and statue 53130 land at 0xB34B0031). It has no base rows, so the realm-1 player lands on empty terrain
        /// and walks on; it is not an exit.</summary>
        private const int ClimbStartLandblock = 0xB34B;

        private sealed record MapRow(int Retail, int Drift, string Class);

        private static string FindToolsDir()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);

            while (dir != null)
            {
                var candidate = Path.Combine(dir.FullName, "tools", "drift-viridian-rise");

                if (File.Exists(Path.Combine(candidate, "wcid-map.tsv")))
                    return candidate;

                dir = dir.Parent;
            }

            Assert.Fail($"Could not locate tools/drift-viridian-rise by walking up from {AppContext.BaseDirectory}.");
            return null;
        }

        private static List<string[]> ReadToolsTsv(string name) =>
            File.ReadAllLines(Path.Combine(FindToolsDir(), name)).Skip(1).Where(l => l.Length > 0).Select(l => l.Split('\t')).ToList();

        private static List<MapRow> LoadMap() =>
            ReadToolsTsv("wcid-map.tsv").Select(r => new MapRow(int.Parse(r[0]), int.Parse(r[1]), r[2])).ToList();

        private static List<MapRow> Clones(params string[] classes) => LoadMap().Where(r => classes.Contains(r.Class)).ToList();

        /// <summary>weenie_Class_Id of every weenie_properties_generator row of a comment-stripped weenie SQL.</summary>
        private static List<int> GeneratorChildren(string sql)
        {
            var m = Regex.Match(sql, @"INSERT INTO `weenie_properties_generator` \([^)]*\)\s*VALUES\s*([^;]*);", RegexOptions.Singleline);
            if (!m.Success)
                return new List<int>();

            return Regex.Matches(m.Groups[1].Value, @"\(\d+,\s*-?[\d.]+,\s*(\d+),").Cast<Match>().Select(x => int.Parse(x.Groups[1].Value)).ToList();
        }

        /// <summary>obj_Cell_Id (0 when NULL, i.e. a relative teleport) of every TeleportTarget emote action of a weenie SQL.</summary>
        private static List<long> TeleportCells(string sql)
        {
            var cells = new List<long>();

            foreach (Match row in Regex.Matches(sql, @"\(@parent_id,\s*\d+,\s*" + TeleportTargetType + @"\s*,[^\n]*\)"))
            {
                var f = Fields(row.Value);
                cells.Add(f[32] == "NULL" ? 0 : f[32].StartsWith("0x") ? Convert.ToInt64(f[32], 16) : long.Parse(f[32]));
            }

            return cells;
        }

        /// <summary>Must match emote_digest() in tools/drift-viridian-rise/gen_clones.py.</summary>
        private static string EmoteDigest(string sql, int wcid)
        {
            var i = sql.IndexOf("INSERT INTO `weenie_properties_emote`", StringComparison.Ordinal);
            var section = i >= 0 ? sql.Substring(i) : "";

            // The section ends where the generator table starts: those rows are remapped to drift wcids and pinned separately (retail_gen_children).
            var g = section.IndexOf("INSERT INTO `weenie_properties_generator`", StringComparison.Ordinal);
            if (g >= 0)
                section = section.Substring(0, g);

            section = section.Replace("(" + wcid + ",", "(OBJ,");
            // LoadWeenieSql strips the enum-name block comments; the digest is taken over the raw file text, so reload it raw.
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(section))).ToLowerInvariant();
        }

        /// <summary>Must match props_digest() in tools/drift-viridian-rise/gen_clones.py: every non-emote property row, wcid masked,
        /// minus the rows a clone may differ in (header, DELETE, weenie row, Name, PortalRealm).</summary>
        private static string PropsDigest(string sql, int wcid)
        {
            var i = sql.IndexOf("INSERT INTO `weenie_properties_emote`", StringComparison.Ordinal);
            var head = i < 0 ? sql : sql.Substring(0, i);
            var keep = new List<string>();

            foreach (var line in head.Split('\n'))
            {
                var t = line.Trim();

                if (t.Length == 0 || t.StartsWith("--") || t.StartsWith("DELETE FROM") || t.StartsWith("INSERT INTO `weenie` ")
                    || Regex.IsMatch(t, @"^VALUES \(\d+, 'ace") || t.Contains("/* Name */") || t.Contains("/* PortalRealm */"))
                    continue;

                t = t.TrimStart(',').Trim();
                if (t.StartsWith("VALUES")) t = t.Substring("VALUES".Length).Trim();
                t = t.TrimEnd(';').Trim();
                keep.Add(t.Replace("(" + wcid + ",", "(OBJ,"));
            }

            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", keep)))).ToLowerInvariant();
        }

        private static string LoadRawWeenieSql(int wcid)
        {
            var dir = Path.Combine(FindContentDir(), "sql", "weenies");
            var file = Directory.EnumerateFiles(dir, wcid + " *.sql").OrderBy(f => f, StringComparer.Ordinal).First();
            return File.ReadAllText(file).Replace("\r\n", "\n");
        }

        [TestMethod]
        public void Task5_class_counts_are_pinned()
        {
            Assert.AreEqual(12, Clones("monster_gen").Count);
            Assert.AreEqual(34, Clones("statue").Count);
            Assert.AreEqual(13, Clones("portal").Count);
            Assert.AreEqual(13, Clones("portal_gen").Count);

            foreach (var r in Clones("monster_gen", "statue", "portal", "portal_gen"))
                Assert.IsNotNull(Directory.EnumerateFiles(Path.Combine(FindContentDir(), "sql", "weenies"), r.Drift + " *.sql").FirstOrDefault(), $"no SQL for drift wcid {r.Drift}");
        }

        [TestMethod]
        public void Drift_generators_spawn_only_drift_wcids()
        {
            var map = LoadMap();
            var retailMapped = map.Where(r => r.Retail != 0).Select(r => r.Retail).ToHashSet();
            var driftWcids = map.Select(r => r.Drift).ToHashSet();

            // Statues are generators too (each spawns its portal generator and an effect prop): a retail 7082x child would spawn a retail
            // portal with no PortalRealm and drop the player into realm 0 (final review C1).
            foreach (var gen in Clones("monster_gen", "portal_gen", "statue"))
            {
                var children = GeneratorChildren(LoadWeenieSql(gen.Drift));

                // Not every statue is a generator (the corrupted statue and the portal-out statues carry no profile rows).
                if (gen.Class != "statue")
                    Assert.IsTrue(children.Count > 0, $"generator {gen.Drift} has no generator profile rows");

                foreach (var child in children)
                {
                    Assert.IsFalse(retailMapped.Contains(child), $"generator {gen.Drift} still spawns retail wcid {child}, which has a drift clone");
                    Assert.IsTrue(driftWcids.Contains(child) || RetailKeptGeneratorChildren.Contains(child),
                        $"generator {gen.Drift} spawns {child}, neither a drift wcid nor an intentionally retail-kept prop");
                }
            }

            // Golden profile rows (retail 70842 spawned 52587/52589/52583/52585 -> the four Anekshen drift monsters), and a portal gen.
            CollectionAssert.AreEquivalent(new[] { 1009058, 1009059, 1009056, 1009057 }, GeneratorChildren(LoadWeenieSql(1009087)));
            CollectionAssert.AreEqual(new[] { 1009131 }, GeneratorChildren(LoadWeenieSql(1009143)));

            // Statue 1009102 (retail 53034) spawned 53026 and portal gen 70823; the portal gen is now drift 1009143. Statue 1009097 spawned 70822,
            // the climb-start portal gen, now drift 1009158, which spawns the drift clone 1009159 of retail portal 53061.
            CollectionAssert.AreEquivalent(new[] { 53026, 1009143 }, GeneratorChildren(LoadWeenieSql(1009102)));
            CollectionAssert.AreEquivalent(new[] { 53026, 1009158 }, GeneratorChildren(LoadWeenieSql(1009097)));
            CollectionAssert.AreEqual(new[] { 1009159 }, GeneratorChildren(LoadWeenieSql(1009158)));
        }

        [TestMethod]
        public void Drift_monsters_own_generator_tables_spawn_only_drift_wcids()
        {
            var map = LoadMap();
            var retailMapped = map.Where(r => r.Retail != 0).Select(r => r.Retail).ToHashSet();
            var driftWcids = map.Select(r => r.Drift).ToHashSet();
            var withTables = 0;

            // A monster that carries its own generator table (the hive, the Sath'tik Eyestalk, Zerzelikyr) must spawn drift wcids: a retail wasp
            // carries the retail KillQuest and would leak into the retail kill task.
            foreach (var (retail, drift, name) in BuiltDriftMonsters())
            {
                var children = GeneratorChildren(LoadWeenieSql(drift));

                if (children.Count > 0)
                    withTables++;

                foreach (var child in children)
                {
                    Assert.IsFalse(retailMapped.Contains(child), $"{name} ({drift}) generator still spawns retail wcid {child}, which has a drift clone");
                    Assert.IsTrue(driftWcids.Contains(child) || !retailMapped.Contains(child), $"{name} ({drift}) spawns {child}");
                }
            }

            Assert.IsTrue(withTables >= 3, $"expected the hive, Sath'tik Eyestalk and Zerzelikyr to carry generator tables, found {withTables}");
            CollectionAssert.AreEquivalent(new[] { 1009060, 1009061, 1009063, 1009064 }, GeneratorChildren(LoadWeenieSql(1009062)));
        }

        [TestMethod]
        public void Every_teleport_bearing_object_in_the_copy_is_a_drift_clone()
        {
            var allowed = CopiedLandblocks.Select(l => (long)l).ToHashSet();
            allowed.Add(ClimbStartLandblock);

            // 0xB44C is not copied: the sidecar marks those statue destinations empty_landblock (the retail "fail" teleport into an empty block).
            foreach (var r in ReadToolsTsv("statue-teleports.tsv").Where(r => r[4] == "empty_landblock"))
                allowed.Add(Convert.ToInt64(r[3], 16) >> 16);

            Assert.IsFalse(ReadToolsTsv("statue-teleports.tsv").Any(r => r[4] == "exit"), "a statue with an exit teleport must not be cloned");

            var cellCounts = new Dictionary<string, int> { ["statue"] = 0, ["portal"] = 0, ["portal_gen"] = 0 };

            foreach (var r in Clones("statue", "portal", "portal_gen"))
            {
                var sql = LoadWeenieSql(r.Drift);
                Assert.AreEqual(1, IntProp(sql, r.Drift, PortalRealmKey), $"clone {r.Drift} ({r.Class}) must carry PortalRealm 9022 = 1");

                var cells = TeleportCells(sql);
                cellCounts[r.Class] += cells.Count;

                foreach (var cell in cells.Where(c => c != 0))
                    Assert.IsTrue(allowed.Contains(cell >> 16), $"clone {r.Drift} teleports to 0x{cell:X8}, outside the copied landblocks");
            }

            // Non-vacuity: the TeleportTarget rows the parser must find (counted from the committed SQL; retail statues carry 59, portals 14).
            Assert.AreEqual(59, cellCounts["statue"], "TeleportTarget rows found on statue clones");
            Assert.AreEqual(15, cellCounts["portal"], "TeleportTarget rows found on portal clones");
            Assert.AreEqual(0, cellCounts["portal_gen"], "portal generators carry no teleports");

            // Portal gens spawn only portal clones, which carry 9022 themselves.
            var portals = Clones("portal").Select(r => r.Drift).ToHashSet();
            foreach (var gen in Clones("portal_gen"))
                Assert.IsTrue(GeneratorChildren(LoadWeenieSql(gen.Drift)).All(portals.Contains), $"portal gen {gen.Drift} spawns a non-clone portal");
        }

        private sealed record KeptFact(int WeenieType, int Attackable, int HasTeleport, List<int> Children, string Name);

        private static Dictionary<int, KeptFact> LoadKeptFacts() =>
            ReadToolsTsv("kept-facts.tsv").ToDictionary(r => int.Parse(r[0]),
                r => new KeptFact(int.Parse(r[1]), int.Parse(r[2]), int.Parse(r[3]),
                    r[4] == "-" ? new List<int>() : r[4].Split(',').Select(int.Parse).ToList(), r[5]));

        private const int WeenieTypeCreature = 10;
        private const int WeenieTypePortal = 7;

        /// <summary>The only retail wcid a realm-1 spawn chain may reach that is a portal: the Temple of the Font exit to 0x596B.</summary>
        private static readonly HashSet<int> AllowedRetailExits = new() { 53477 };

        /// <summary>Walks the generator closure of every placed realm-1 row: realm row -> its generator profile children -> theirs,
        /// recursively. A drift wcid reads its children from its own committed SQL; a retail wcid reads them from kept-facts.tsv (the
        /// retail-side facts inventory.py measured). Nothing reachable may be a retail portal or teleporter other than the allowed exit,
        /// and no retail attackable creature; every drift teleporter must carry PortalRealm 9022 = 1.</summary>
        private static (HashSet<int> Visited, Dictionary<int, int> FirstParent) WalkRealmSpawnClosure(Func<int, List<int>> childrenOfDrift)
        {
            var map = LoadMap();
            var driftClass = map.ToDictionary(r => r.Drift, r => r.Class);
            var retailMapped = map.Where(r => r.Retail != 0).Select(r => r.Retail).ToHashSet();
            var facts = LoadKeptFacts();
            var visited = new HashSet<int>();
            var parent = new Dictionary<int, int>();
            var queue = new Queue<int>();

            foreach (var lb in CopiedLandblocks)
                foreach (var row in LoadRealmUnit(lb).Rows)
                    if (visited.Add(row.Wcid))
                        queue.Enqueue(row.Wcid);

            while (queue.Count > 0)
            {
                var w = queue.Dequeue();
                var via = parent.TryGetValue(w, out var p) ? $" (spawned via {p})" : " (placed row)";
                List<int> children;

                if (driftClass.TryGetValue(w, out var cls))
                {
                    if (cls == "statue" || cls == "portal" || cls == "portal_gen")
                        Assert.AreEqual(1, IntProp(LoadWeenieSql(w), w, PortalRealmKey), $"drift teleporter {w}{via} must carry PortalRealm 9022 = 1");

                    children = childrenOfDrift(w);
                }
                else
                {
                    Assert.IsFalse(retailMapped.Contains(w), $"retail wcid {w}{via} has a drift clone but is reachable as retail");
                    Assert.IsTrue(facts.TryGetValue(w, out var fact), $"retail wcid {w}{via} is not in kept-facts.tsv: a retail object the climb copy was never audited for");
                    Assert.IsFalse(fact.WeenieType == WeenieTypePortal && !AllowedRetailExits.Contains(w), $"retail portal {w} ({fact.Name}){via} would drop a realm-1 player into realm 0");
                    Assert.IsFalse(fact.HasTeleport != 0 && !AllowedRetailExits.Contains(w), $"retail wcid {w} ({fact.Name}){via} carries a TeleportTarget emote and no PortalRealm");
                    Assert.IsFalse(fact.WeenieType == WeenieTypeCreature && fact.Attackable != 0, $"retail attackable monster {w} ({fact.Name}){via} would carry the retail KillQuest");
                    children = fact.Children;
                }

                foreach (var c in children)
                    if (visited.Add(c))
                    {
                        parent[c] = w;
                        queue.Enqueue(c);
                    }
            }

            return (visited, parent);
        }

        [TestMethod]
        public void Realm_spawn_closure_reaches_no_retail_portal_and_no_retail_monster()
        {
            var (visited, _) = WalkRealmSpawnClosure(w => GeneratorChildren(LoadWeenieSql(w)));

            // Non-vacuity: the walk really crossed the statue -> portal gen -> portal chain and ended at the kept exit and props.
            foreach (var w in new[] { 1009097, 1009102, 1009143, 1009131, 1009158, 1009159, 53026, 53477 })
                Assert.IsTrue(visited.Contains(w), $"closure never reached {w}");

            // Every portal and portal gen clone is reachable from a placed row (a dead clone means a statue still spawns something else).
            foreach (var r in Clones("portal", "portal_gen"))
                Assert.IsTrue(visited.Contains(r.Drift), $"{r.Class} clone {r.Drift} is spawned by nothing the realm places");

            // The only retail portal in the closure is the allowed exit.
            var facts = LoadKeptFacts();
            CollectionAssert.AreEquivalent(AllowedRetailExits.ToList(), visited.Where(w => facts.TryGetValue(w, out var f) && f.WeenieType == WeenieTypePortal).ToList());
        }

        [TestMethod]
        public void Exit_portals_stay_retail()
        {
            var inventory = ReadToolsTsv("inventory.tsv");
            var cloned = LoadMap().Where(r => r.Retail != 0).Select(r => r.Retail).ToHashSet();

            // The retail exit portal (Temple of the Font, 53477, Destination outside the 19 landblocks) is placed in the copy and has no clone.
            Assert.IsTrue(inventory.Any(r => r[2] == "53477" && r[3] == "keep"), "the Temple of the Font exit portal 53477 must be placed as a kept retail object");
            Assert.IsFalse(cloned.Contains(53477), "exit portal 53477 must not be cloned");

            // No object the inventory classed as keep may have a clone, and no clone class may be missing from the inventory classes.
            foreach (var row in inventory.Where(r => r[3] == "keep"))
                Assert.IsFalse(cloned.Contains(int.Parse(row[2])), $"kept retail wcid {row[2]} has a drift clone");

            // The other way out of the hub is the recall scroll the arrival plate grants (see Arrival_grant_is_stamp_guarded).
            StringAssert.Contains(LoadWeenieSql(ArrivalPlate), RecallScroll.ToString());
        }

        [TestMethod]
        public void Drift_statues_keep_retail_mechanics()
        {
            var sidecar = ReadToolsTsv("statue-teleports.tsv");
            var digests = ReadToolsTsv("emote-digests.tsv").ToDictionary(r => int.Parse(r[0]), r => (Retail: int.Parse(r[1]), Digest: r[2], Props: r[3], Gen: r[4] == "-" ? new List<int>() : r[4].Split(',').Select(int.Parse).ToList()));
            var driftOf = LoadMap().Where(m => m.Retail != 0).ToDictionary(m => m.Retail, m => m.Drift);

            foreach (var r in Clones("statue", "portal"))
            {
                var sql = LoadWeenieSql(r.Drift);

                // Row for row: the emote section of the clone, wcid masked, hashes to what the retail source produces.
                Assert.IsTrue(digests.TryGetValue(r.Drift, out var golden), $"no emote digest for clone {r.Drift}");
                Assert.AreEqual(r.Retail, golden.Retail);
                Assert.AreEqual(golden.Digest, EmoteDigest(LoadRawWeenieSql(r.Drift), r.Drift), $"clone {r.Drift} emote table differs from retail {r.Retail}");

                // Every other property (Attackable, Setup, use radius, ...) equals retail; only Name and PortalRealm may differ.
                Assert.AreEqual(golden.Props, PropsDigest(LoadRawWeenieSql(r.Drift), r.Drift), $"clone {r.Drift} non-emote properties differ from retail {r.Retail}");

                // The generator table is the retail source's, child for child, with every child that has a drift clone replaced by it
                // (a statue's portal generator 7082x must be its drift clone: a retail one spawns a retail portal with no PortalRealm).
                CollectionAssert.AreEqual(golden.Gen.Select(c => driftOf.TryGetValue(c, out var d) ? d : c).ToList(), GeneratorChildren(sql),
                    $"clone {r.Drift} generator table is not retail {r.Retail}'s with the drift remap");

                // The teleport cells equal the committed retail statue-teleports sidecar (relative teleports are NULL cells there too).
                var expected = sidecar.Where(x => x[0] == r.Retail.ToString()).Select(x => Convert.ToInt64(x[3], 16)).OrderBy(x => x).ToList();
                if (r.Class == "statue")
                    CollectionAssert.AreEqual(expected, TeleportCells(sql).OrderBy(x => x).ToList(), $"clone {r.Drift} teleport cells differ from retail {r.Retail}");

                // Statues that run the essence/Lockpick check keep it intact: retail 53033 is the reference shape.
                if (r.Retail == 53033)
                {
                    var sets = ParseEmoteSets(sql);
                    var counts = sets.SelectMany(x => x.Actions).Where(a => a.Type == 76 && a.Wcid == 52970).Select(a => a.StackSize).ToList();
                    CollectionAssert.AreEquivalent(new int?[] { 3, 4, 5, 6, 7, 10 }, counts, "Viridian Essence counts 3..7 and the 10 fallback");
                    foreach (var bound in new[] { 500, 550, 565, 570, 575 })
                        StringAssert.Contains(sql, "Lockpick_" + bound + "-99999");
                }
            }
        }

        #endregion

        // ---- Task 8: drift stone and realm-1 placement rows ----
        #region Task 8 stone and realm rows

        private const int DriftStone = 1009050;

        /// <summary>Retail statue 53130's five TeleportTarget cells, read from ace_world_prod 2026-12-15 (weenie_properties_emote_action type 99).</summary>
        private static readonly string[] StoneDestinations = { "0xB34B0031", "0xB54B0001", "0xB64B0002", "0xB6490035", "0xB549003E" };

        private static string RawWeenieSql(int wcid)
        {
            var dir = Path.Combine(FindContentDir(), "sql", "weenies");
            var file = Directory.EnumerateFiles(dir, wcid + " *.sql").OrderBy(f => f, StringComparer.Ordinal).FirstOrDefault();
            Assert.IsNotNull(file, $"no weenie SQL file for wcid {wcid}");
            return File.ReadAllText(file).Replace("\r\n", "\n");
        }

        /// <summary>Must match emote_digest() in tools/drift-viridian-rise/gen_clones.py: sha256 of the emote section with the owning wcid masked.</summary>

        /// <summary>One landblock_instance_realm row of a drift_viridian_rise_* unit.</summary>
        private sealed record RealmRow(long Guid, int Wcid, string Cell, string[] Pos, string IsChild);

        private static string RealmUnitPath(int lb) =>
            Path.Combine(FindContentDir(), "realms", "drift_viridian_rise_" + lb.ToString("x4") + ".sql");

        private static (string Text, List<RealmRow> Rows, List<(long Parent, long Child)> Links) LoadRealmUnit(int lb)
        {
            var path = RealmUnitPath(lb);
            Assert.IsTrue(File.Exists(path), $"missing realm unit for 0x{lb:X4}");
            var text = File.ReadAllText(path).Replace("\r\n", "\n");
            var split = text.Split(new[] { "INSERT INTO `landblock_instance_link_realm`" }, StringSplitOptions.None);
            var rows = new List<RealmRow>();

            foreach (Match m in Regex.Matches(StripBlockComments(split[0]), @"^  \(1, (0x[0-9A-F]{8}), (\d+), (0x[0-9A-F]{8}), ([^,]+), ([^,]+), ([^,]+), ([^,]+), ([^,]+), ([^,]+), ([^,]+), (\d)\)", RegexOptions.Multiline))
            {
                var g = m.Groups;
                rows.Add(new RealmRow(Convert.ToInt64(g[1].Value, 16), int.Parse(g[2].Value), g[3].Value,
                    new[] { g[4].Value, g[5].Value, g[6].Value, g[7].Value, g[8].Value, g[9].Value, g[10].Value }, g[11].Value));
            }

            var links = new List<(long, long)>();

            if (split.Length > 1)
                foreach (Match m in Regex.Matches(split[1], @"^  \(1, (0x[0-9A-F]{8}), (0x[0-9A-F]{8})\)", RegexOptions.Multiline))
                    links.Add((Convert.ToInt64(m.Groups[1].Value, 16), Convert.ToInt64(m.Groups[2].Value, 16)));

            return (text, rows, links);
        }

        private static List<Dictionary<string, string>> ReadNamedTsv(string relPath)
        {
            var file = Path.Combine(RepoRoot(), relPath.Replace('/', Path.DirectorySeparatorChar));
            Assert.IsTrue(File.Exists(file), $"missing {relPath}");
            var lines = File.ReadAllLines(file).Where(l => l.Trim().Length > 0).ToList();
            var head = lines[0].Split('\t');
            return lines.Skip(1).Select(l => { var c = l.Split('\t'); return head.Select((h, i) => (h, v: c[i])).ToDictionary(x => x.h, x => x.v); }).ToList();
        }

        /// <summary>Every TeleportTarget (emote action 99) cell and every action type found in a comment-stripped weenie SQL.</summary>
        private static List<(string Set, int Type, string Cell)> StoneTeleportCells(string sql)
        {
            var list = new List<(string, int, string)>();
            foreach (Match row in Regex.Matches(sql, @"\(@parent_id,[^\n]*\)"))
            {
                var a = Fields(row.Value);
                if (int.Parse(a[2]) == 99)
                    list.Add((Unquote(a[6]), 99, a[32]));
            }
            return list;
        }

        [TestMethod]
        public void Drift_stone_is_a_53130_twin()
        {
            var raw = RawWeenieSql(DriftStone);
            var sql = LoadWeenieSql(DriftStone);

            // Portal-type behaviour is the retail statue's own: a Creature (type 10), same use radius, same item flags.
            StringAssert.Contains(sql, "VALUES (1009050, 'ace1009050-driftstoneoftheviridianrise', 10,");
            Assert.AreEqual(1, IntProp(sql, DriftStone, 9022), "PortalRealm must be 1");
            Assert.AreEqual(32, IntProp(sql, DriftStone, 16), "ItemUseable - Remote, as 53130");
            Assert.AreEqual("Drift Stone of the Viridian Rise", StringProp(sql, DriftStone, 1));

            // Row for row: the emote section equals the retail 53130 emote section, whose digest was taken by cloning 53130 onto itself
            // (tools/drift-viridian-rise/stone-emote-digest.tsv), so a refusal or a reworded test added to the stone fails here.
            var golden = ReadNamedTsv("tools/drift-viridian-rise/stone-emote-digest.tsv").Single();
            Assert.AreEqual("1009050", golden["drift_wcid"]);
            Assert.AreEqual("53130", golden["retail_wcid"]);
            Assert.AreEqual(golden["emote_sha256"], EmoteDigest(raw, DriftStone), "stone emote tables differ from retail statue 53130");

            // The use test and the five destinations, pinned directly as well so the digest cannot be regenerated over a regression.
            var sets = ParseEmoteSets(sql);
            Assert.AreEqual("viridianFlag", sets.Single(s => s.Category == 7).Actions.Single().Message);

            for (var n = 1; n <= 5; n++)
            {
                var quest = n == 1 ? "OwnsItem-52970" : "OwnsItem-52970_" + n;
                var success = sets.Single(s => s.Category == 22 && s.Quest == quest);
                Assert.IsTrue(success.Actions.Any(a => a.Type == 74), $"{quest} takes the essence");
                Assert.AreEqual(99, success.Actions.Last().Type, $"{quest} ends in TeleportTarget");
            }

            var cells = StoneTeleportCells(sql).Select(t => t.Cell).Distinct().OrderBy(c => c, StringComparer.Ordinal).ToList();
            CollectionAssert.AreEqual(StoneDestinations.OrderBy(c => c, StringComparer.Ordinal).ToList(), cells);

            // Nothing added: no weenie_properties_position (a fixed Destination), no extra quest names outside 53130's own vocabulary.
            Assert.IsFalse(sql.Contains("weenie_properties_position"));
            foreach (var q in sets.Select(s => s.Quest).Concat(sets.SelectMany(s => s.Actions).Select(a => a.Message)).Where(m => m != null && m.StartsWith("Drift")))
                Assert.Fail($"stone carries a drift quest string {q}");
        }

        [TestMethod]
        public void Drift_stone_stands_beside_53130_and_never_hops_into_its_own_landblock()
        {
            var path = Path.Combine(FindContentDir(), "placements", "drift_viridian_rise_stone.sql");
            Assert.IsTrue(File.Exists(path));
            var text = StripBlockComments(File.ReadAllText(path).Replace("\r\n", "\n"));
            var m = Regex.Match(text, @"\((0x[0-9A-F]{8}), (\d+), (0x[0-9A-F]{8}), ([^,]+), ([^,]+), ([^,]+), ([^,]+), ([^,]+), ([^,]+), ([^,]+), (\d), NOW\(\)\)");
            Assert.IsTrue(m.Success, "stone placement row");
            Assert.AreEqual(1, Regex.Matches(text, @"\(0x[0-9A-F]{8}, \d+, 0x").Count, "exactly one placement row");
            Assert.AreEqual(DriftStone, int.Parse(m.Groups[2].Value));

            // Realm 0 base row at 0xB349, same cell as retail statue 53130 (guid 0x7B349078, 0xB349001C, 83, 76.6, 63.2), 1 to 6 m away.
            Assert.AreEqual("0xB349001C", m.Groups[3].Value);
            var dx = double.Parse(m.Groups[4].Value, System.Globalization.CultureInfo.InvariantCulture) - 83.0;
            var dy = double.Parse(m.Groups[5].Value, System.Globalization.CultureInfo.InvariantCulture) - 76.6;
            var dist = Math.Sqrt(dx * dx + dy * dy);
            Assert.IsTrue(dist >= 1.0 && dist <= 6.0, $"stone is {dist:F1} m from statue 53130");

            // Guid: bottom-up next free slot, not one of the 16 retail 0xB349 rows read from ace_world_prod, and named nowhere else in Content.
            var guid = Convert.ToInt64(m.Groups[1].Value, 16);
            var retail = new long[] { 0x7B349032, 0x7B349033, 0x7B349043, 0x7B349044, 0x7B349045, 0x7B349046, 0x7B349047, 0x7B349048,
                                      0x7B349049, 0x7B34904A, 0x7B34904B, 0x7B34904C, 0x7B349077, 0x7B349078, 0x7B34907A, 0x7B34907B };
            Assert.AreEqual(0x7B34907CL, guid);
            CollectionAssert.DoesNotContain(retail, guid);
            var users = Directory.EnumerateFiles(FindContentDir(), "*.sql", SearchOption.AllDirectories)
                .Where(f => Regex.IsMatch(File.ReadAllText(f), "0x7B349[0-9A-Fa-f]{3}\\b") && !f.EndsWith("drift_viridian_rise_stone.sql")).ToList();
            CollectionAssert.AreEqual(new string[0], users, "another unit names a 0x7B349xxx guid");

            // The realm-0 -> realm-1 hop: none of the stone's destinations is the landblock it stands in (0xB349), which
            // InstanceRouting.IsPersistentSameLandblockRealmHop would refuse. The stone is the only realm-0 drift object carrying PortalRealm 1.
            foreach (var c in StoneDestinations)
                Assert.AreNotEqual(0xB349, Convert.ToInt32(c, 16) >> 16, c);
            foreach (var c in StoneTeleportCells(LoadWeenieSql(DriftStone)))
                Assert.AreNotEqual(0xB349, Convert.ToInt32(c.Cell, 16) >> 16, c.Cell);

            // And 0xB349 stays uncopied: no realm unit exists for it.
            Assert.IsFalse(File.Exists(RealmUnitPath(0xB349)));
        }

        /// <summary>Retail `encounter` rows of the copied landblocks (ace_world_prod 2026-12-16: four rows of 70846 "Viridian Outer Camp Gen"),
        /// with the cell and x/y Landblock.SpawnEncounter derives: x = clamp(cell_X * 24, 0.5, 191.5), outdoor cell 1 + 8 * floor(x / 24) + floor(y / 24).</summary>
        private static readonly (int Landblock, string Cell, string X, string Y)[] RetailEncounterCamps =
        {
            (0xB54C, "0xB54C003A", "168", "24"), (0xB54C, "0xB54C001A", "72", "24"), (0xB54C, "0xB54C0002", "0.5", "24"), (0xB74B, "0xB74B0009", "24", "0.5"),
        };

        [TestMethod]
        public void Realm_one_strips_encounters_so_each_retail_encounter_camp_is_a_drift_generator_row()
        {
            const int driftCampGen = 1009091; // clone of retail 70846 per wcid-map.tsv

            Assert.AreEqual(70846, LoadMap().Single(m => m.Drift == driftCampGen).Retail);
            StringAssert.Contains(File.ReadAllText(Path.Combine(FindContentDir(), "realms", "realm1_strip_default.sql")), "default_strip_encounters");

            // The tool's sidecar lists the same four rows the retail table has.
            var sidecar = ReadNamedTsv("tools/drift-viridian-rise/encounters.tsv");
            CollectionAssert.AreEquivalent(RetailEncounterCamps.Select(e => $"0x{e.Landblock:X4} {e.Cell} {e.X} {e.Y}").ToList(),
                sidecar.Select(e => $"{e["landblock"]} {e["obj_Cell_Id"]} {e["origin_X"]} {e["origin_Y"]}").ToList());

            foreach (var e in RetailEncounterCamps)
            {
                var hits = LoadRealmUnit(e.Landblock).Rows.Where(r => r.Cell == e.Cell && r.Pos[0] == e.X && r.Pos[1] == e.Y).ToList();
                Assert.AreEqual(1, hits.Count, $"0x{e.Landblock:X4} encounter camp at {e.Cell} ({e.X}, {e.Y})");
                Assert.AreEqual(driftCampGen, hits[0].Wcid, "the encounter camp is the DRIFT camp generator, never retail 70846");
                CollectionAssert.AreEqual(new[] { "1", "0", "0", "0" }, hits[0].Pos.Skip(3).ToArray(), "identity rotation, as SpawnEncounter places it");
            }

            // No realm row anywhere places the retail 70846.
            foreach (var lb in CopiedLandblocks)
                Assert.IsFalse(LoadRealmUnit(lb).Rows.Any(r => r.Wcid == 70846), $"0x{lb:X4} places retail 70846");
        }

        [TestMethod]
        public void Realm_rows_cover_every_inventory_row()
        {
            var inv = ReadNamedTsv("tools/drift-viridian-rise/inventory.tsv");
            var map = ReadNamedTsv("tools/drift-viridian-rise/wcid-map.tsv");
            var drift = map.Where(r => r["retail_wcid"] != "0").ToDictionary(r => int.Parse(r["retail_wcid"]), r => int.Parse(r["drift_wcid"]));
            var retailMonsters = map.Where(r => r["class"] == "monster").Select(r => int.Parse(r["retail_wcid"])).ToHashSet();

            CollectionAssert.AreEquivalent(CopiedLandblocks, inv.Select(r => Convert.ToInt32(r["landblock"], 16)).Distinct().ToList());

            var allGuids = new HashSet<long>();
            var newGuid = new Dictionary<long, long>();
            var rowsOf = new Dictionary<int, List<RealmRow>>();
            var totalLinks = 0;

            foreach (var lb in CopiedLandblocks)
            {
                var (text, rows, links) = LoadRealmUnit(lb);
                rowsOf[lb] = rows;
                var baseRows = inv.Where(r => Convert.ToInt32(r["landblock"], 16) == lb).ToList();
                var plate = lb == 0xB54A ? 1 : 0;
                var encounters = ReadNamedTsv("tools/drift-viridian-rise/encounters.tsv").Count(e => Convert.ToInt32(e["landblock"], 16) == lb);

                // Exact reconciliation: realm rows == base rows + the retail encounter camps re-placed as rows + the plate in its landblock.
                Assert.AreEqual(baseRows.Count + encounters + plate, rows.Count, $"0x{lb:X4} row count");

                StringAssert.Contains(text, $"-- @owns: block:1:0x{lb:X4}\n");
                StringAssert.Contains(text, "-- @owner: drift-viridian-rise\n");
                StringAssert.Contains(text, $"DELETE FROM `landblock_instance_realm` WHERE `realm_id` = 1 AND `obj_Cell_Id` >> 16 = 0x{lb:X4};");

                for (var i = 0; i < baseRows.Count; i++)
                {
                    var b = baseRows[i];
                    var r = rows[i];
                    var retail = int.Parse(b["weenie_Class_Id"]);
                    var expected = b["class"] == "keep" ? retail : drift[retail];
                    Assert.AreEqual(expected, r.Wcid, $"0x{lb:X4} retail guid {b["guid"]} class {b["class"]}");
                    Assert.AreEqual(b["obj_Cell_Id"], r.Cell);
                    CollectionAssert.AreEqual(new[] { b["origin_X"], b["origin_Y"], b["origin_Z"], b["angles_W"], b["angles_X"], b["angles_Y"], b["angles_Z"] }, r.Pos);
                    Assert.AreEqual(b["is_Link_Child"], r.IsChild);
                    newGuid[long.Parse(b["guid"])] = r.Guid;
                }

                // Guids: top-down inside 0x7LLLLFFF..0x7LLLL800, unique across the whole copy, never a retail base guid, never paragon-mods' 0x7B54AFFE/FFFF.
                for (var i = 0; i < rows.Count; i++)
                {
                    Assert.AreEqual((long)lb, (rows[i].Guid >> 12) & 0xFFFF, "guid is in its own landblock band");
                    Assert.AreEqual(0x7L, rows[i].Guid >> 28);
                    Assert.IsTrue((rows[i].Guid & 0xFFF) >= 0x800, "stays in the top band");
                    Assert.IsTrue(allGuids.Add(rows[i].Guid), "duplicate realm guid");
                    if (i > 0)
                        Assert.IsTrue(rows[i].Guid < rows[i - 1].Guid, "guids descend");
                }

                totalLinks += links.Count;
            }

            Assert.AreEqual(inv.Count + RetailEncounterCamps.Length + 1, allGuids.Count);
            Assert.IsFalse(allGuids.Overlaps(inv.Select(r => long.Parse(r["guid"]))), "a realm guid equals a retail base guid");
            Assert.IsFalse(allGuids.Contains(0x7B54AFFE) || allGuids.Contains(0x7B54AFFF), "paragon-mods guids");

            // No other unit places at a guid this copy uses (realm 0 shares shard state by bare guid).
            var mine = new HashSet<string>(CopiedLandblocks.Select(lb => "drift_viridian_rise_" + lb.ToString("x4") + ".sql"));
            var rx = new Regex("0x(7(?:" + string.Join("|", CopiedLandblocks.Select(l => l.ToString("X4"))) + ")[0-9A-Fa-f]{3})\\b");

            foreach (var f in Directory.EnumerateFiles(FindContentDir(), "*.sql", SearchOption.AllDirectories).Where(f => !mine.Contains(Path.GetFileName(f))))
                foreach (Match m in rx.Matches(File.ReadAllText(f)))
                    Assert.IsFalse(allGuids.Contains(Convert.ToInt64(m.Groups[1].Value, 16)), $"{Path.GetFileName(f)} names realm guid {m.Value}");

            // Links: every retail link is carried on remapped guids, parent unit holds the row, children are link-child rows.
            Assert.AreEqual(inv.Count(r => r["is_Link_Child"] == "1"), totalLinks);
            var wcidOfGuid = rowsOf.Values.SelectMany(r => r).ToDictionary(r => r.Guid, r => r);

            foreach (var lb in CopiedLandblocks)
            {
                var want = inv.Where(r => r["is_Link_Child"] == "1" && Convert.ToInt32(inv.First(p => p["guid"] == r["link_parent_guid"])["landblock"], 16) == lb)
                    .Select(r => (newGuid[long.Parse(r["link_parent_guid"])], newGuid[long.Parse(r["guid"])])).OrderBy(x => x).ToList();
                var got = LoadRealmUnit(lb).Links.OrderBy(x => x).ToList();
                CollectionAssert.AreEqual(want, got, $"0x{lb:X4} link rows");

                foreach (var (_, child) in got)
                {
                    var row = wcidOfGuid[child];
                    Assert.AreEqual("1", row.IsChild);
                    Assert.IsFalse(retailMonsters.Contains(row.Wcid), $"link child {child:X8} is a retail attackable monster wcid {row.Wcid}");
                }
            }

            // No realm row anywhere is a retail attackable monster (a clone class is never left on its retail wcid).
            Assert.IsFalse(wcidOfGuid.Values.Any(r => retailMonsters.Contains(r.Wcid)));
            // The stone is a realm-0 row, never a realm-1 row.
            Assert.IsFalse(wcidOfGuid.Values.Any(r => r.Wcid == DriftStone));
        }

        [TestMethod]
        public void Arrival_plate_is_placed_in_the_drift_hub()
        {
            var hits = new List<(int Lb, RealmRow Row)>();

            foreach (var lb in CopiedLandblocks)
                hits.AddRange(LoadRealmUnit(lb).Rows.Where(r => r.Wcid == ArrivalPlate).Select(r => (lb, r)));

            Assert.AreEqual(1, hits.Count, "exactly one arrival plate row across the 19 units");
            Assert.AreEqual(0xB54A, hits[0].Lb);
            Assert.AreEqual("0xB54A001D", hits[0].Row.Cell);
            Assert.AreEqual(hits[0].Row.Guid, LoadRealmUnit(0xB54A).Rows.Last().Guid, "the plate is the last row of the hub unit");
            Assert.AreEqual("0", hits[0].Row.IsChild);
        }

        #endregion

        #region Task 4 drift monsters
        // ---- Task 4: drift monsters ----

        private const int DriftMonsterLevel = 500;

        private static string RepoRootOf(string contentDir) => Path.GetDirectoryName(contentDir);

        /// <summary>The monster rows of tools/drift-viridian-rise/wcid-map.tsv that already have a drift weenie SQL file (the look batch first, the full batch later).</summary>
        private static List<(int Retail, int Drift, string Name)> BuiltDriftMonsters()
        {
            var content = FindContentDir();
            var map = Path.Combine(RepoRootOf(content), "tools", "drift-viridian-rise", "wcid-map.tsv");
            Assert.IsTrue(File.Exists(map), "wcid-map.tsv missing");
            var dir = Path.Combine(content, "sql", "weenies");

            var rows = File.ReadAllLines(map).Skip(1).Select(l => l.Split('\t')).Where(f => f.Length >= 5 && f[2] == "monster")
                .Select(f => (Retail: int.Parse(f[0]), Drift: int.Parse(f[1]), Name: f[4]))
                .Where(r => Directory.EnumerateFiles(dir, r.Drift + " *.sql").Any()).ToList();

            Assert.AreEqual(33, rows.Count, "every class=monster row of wcid-map.tsv must have a drift weenie SQL");
            return rows;
        }

        /// <summary>The retail source weenie as exported next to the drift clones (tools/drift-viridian-rise/retail/&lt;wcid&gt;.json).</summary>
        private static System.Text.Json.JsonElement LoadRetailExport(int retailWcid)
        {
            var file = Path.Combine(RepoRootOf(FindContentDir()), "tools", "drift-viridian-rise", "retail", retailWcid + ".json");
            Assert.IsTrue(File.Exists(file), $"no retail export for {retailWcid} at {file}");
            return System.Text.Json.JsonDocument.Parse(File.ReadAllText(file)).RootElement.Clone();
        }

        private static double? FloatProp(string weenieSql, int wcid, int type)
        {
            var m = Regex.Match(weenieSql, $@"\({wcid},\s+{type},\s+(-?[0-9.]+)\)");
            return m.Success ? double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : (double?)null;
        }

        private static List<(int Dest, int Wcid, int Stack, int Palette, double Shade)> SqlCreateList(string weenieSql, int wcid)
        {
            var block = Regex.Match(weenieSql, @"INSERT INTO `weenie_properties_create_list` \([^)]*\)\s*VALUES\s*([^;]*);", RegexOptions.Singleline);
            Assert.IsTrue(block.Success, $"weenie {wcid} has no create_list");

            return Regex.Matches(block.Groups[1].Value, @"\(\d+,\s*(\d+),\s*(\d+),\s*(\d+),\s*(\d+),\s*([0-9.]+),\s*\w+\)")
                .Select(m => (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value), int.Parse(m.Groups[4].Value),
                    double.Parse(m.Groups[5].Value, System.Globalization.CultureInfo.InvariantCulture))).ToList();
        }

        private static long RewardCurveXp(int level)
        {
            var tsv = Path.Combine(RepoRootOf(FindContentDir()), "Source", ".claude", "skills", "weenie-generator", "references", "wiki", "monster_reward_curve.tsv");
            Assert.IsTrue(File.Exists(tsv), "monster_reward_curve.tsv missing");
            var row = File.ReadAllLines(tsv).Skip(1).Select(l => l.Split('\t')).First(f => int.Parse(f[0]) == level);
            return long.Parse(row[1]);
        }

        [TestMethod]
        public void Every_drift_monster_is_level_500_with_xp_override()
        {
            var expectedXp = RewardCurveXp(DriftMonsterLevel);

            foreach (var (retail, drift, name) in BuiltDriftMonsters())
            {
                var sql = LoadWeenieSql(drift);
                Assert.AreEqual(DriftMonsterLevel, IntProp(sql, drift, 25), $"{name} ({drift}) Level");
                Assert.AreEqual(expectedXp, IntProp(sql, drift, 146), $"{name} ({drift}) XpOverride must equal the reward curve at level {DriftMonsterLevel}");
            }
        }

        [TestMethod]
        public void Every_drift_monster_is_larger_than_its_source()
        {
            foreach (var (retail, drift, name) in BuiltDriftMonsters())
            {
                var source = LoadRetailExport(retail);
                var sourceScale = 1.0;

                foreach (var f in source.GetProperty("floatStats").EnumerateArray())
                    if (f.GetProperty("key").GetInt32() == 39)
                        sourceScale = f.GetProperty("value").GetDouble();

                var scale = FloatProp(LoadWeenieSql(drift), drift, 39);
                Assert.IsNotNull(scale, $"{name} ({drift}) has no DefaultScale (39)");
                Assert.IsTrue(scale.Value > sourceScale, $"{name} ({drift}) DefaultScale {scale} must exceed the source's {sourceScale}");
            }
        }

        [TestMethod]
        public void Every_drift_monster_keeps_its_source_drops()
        {
            foreach (var (retail, drift, name) in BuiltDriftMonsters())
            {
                var source = LoadRetailExport(retail);
                var expected = source.GetProperty("createList").EnumerateArray()
                    .Select(c => (Dest: c.GetProperty("destination").GetInt32(), Wcid: c.GetProperty("wcid").GetInt32(), Stack: c.GetProperty("stack_size").GetInt32(),
                        Palette: c.GetProperty("palette").GetInt32(), Shade: c.GetProperty("shade").GetDouble()))
                    // The DROPS are compared row for row. A Wield row (destination bit 2) is not a drop: the Threads bake repoints it at a drift weapon clone as a plain
                    // Wield, and drops a lost-roll alternative, pinned by Every_wield_row_on_a_drift_monster_is_a_plain_wield_of_a_drift_weapon_clone.
                    .Where(c => (c.Dest & 2) == 0).ToList();
                var actual = SqlCreateList(LoadWeenieSql(drift), drift).Where(a => (a.Dest & 2) == 0).ToList();

                Assert.AreEqual(expected.Count, actual.Count, $"{name} ({drift}) create_list row count");

                for (var i = 0; i < expected.Count; i++)
                {
                    Assert.AreEqual(expected[i].Dest, actual[i].Dest, $"{name} row {i} destination");
                    Assert.AreEqual(expected[i].Wcid, actual[i].Wcid, $"{name} row {i} wcid");
                    Assert.AreEqual(expected[i].Stack, actual[i].Stack, $"{name} row {i} stack");
                    Assert.AreEqual(expected[i].Palette, actual[i].Palette, $"{name} row {i} palette");
                    Assert.AreEqual(expected[i].Shade, actual[i].Shade, 1e-3, $"{name} row {i} shade");
                }

                // Viridian Essence (52970) is part of the retail drop for every source that has it; the drift clone must not lose it.
                Assert.AreEqual(expected.Any(e => e.Wcid == 52970), actual.Any(a => a.Wcid == 52970), $"{name} Viridian Essence 52970 presence");
            }
        }

        #endregion

        #region Task 9 spawn-fit

        [TestMethod]
        public void Hub_landblock_keeps_the_retail_exit_portal()
        {
            // 53477 is the retail exit statue/portal of the drift hub. It is a keep row (its retail wcid, not a clone), placed in the
            // 0xB54A realm unit, so the hub still lets a player out.
            var (_, rows, _) = LoadRealmUnit(0xB54A);
            Assert.AreEqual(1, rows.Count(r => r.Wcid == 53477), "retail exit 53477 must be exactly one row of the 0xB54A realm unit");
        }

        [TestMethod]
        public void Position_overrides_each_match_an_emitted_row()
        {
            var overrides = ReadNamedTsv("tools/drift-viridian-rise/position-overrides.tsv");
            var head = File.ReadLines(Path.Combine(RepoRoot(), "tools", "drift-viridian-rise", "position-overrides.tsv")).First().Split('\t');
            CollectionAssert.AreEqual(new[] { "retail_guid", "obj_Cell_Id", "origin_X", "origin_Y", "origin_Z", "reason" }, head);
            var inv = ReadNamedTsv("tools/drift-viridian-rise/inventory.tsv");
            var seen = new HashSet<string>();

            foreach (var o in overrides)
            {
                Assert.IsTrue(seen.Add(o["retail_guid"]), $"duplicate override for retail guid {o["retail_guid"]}");
                Assert.IsFalse(string.IsNullOrWhiteSpace(o["reason"]), $"override {o["retail_guid"]} needs a reason");
                var src = inv.SingleOrDefault(r => r["guid"] == o["retail_guid"]);
                Assert.IsNotNull(src, $"override names retail guid {o["retail_guid"]} which is not in inventory.tsv");

                var lb = Convert.ToInt32(src["landblock"], 16);
                var (text, rows, _) = LoadRealmUnit(lb);
                var tag = "(retail guid 0x" + long.Parse(o["retail_guid"]).ToString("X8") + ")";
                var line = text.Split('\n').Single(l => l.Contains(tag));
                StringAssert.Contains(line, "position override");
                var row = rows.Single(r => line.Contains("0x" + r.Guid.ToString("X8") + ","));
                Assert.AreEqual(o["obj_Cell_Id"], row.Cell);
                CollectionAssert.AreEqual(new[] { o["origin_X"], o["origin_Y"], o["origin_Z"] }, row.Pos.Take(3).ToArray());
            }
        }

        // ---- drift weapon clones (Threads-basis monsters carry Threads-damage weapons) ----

        /// <summary>The Damage (PropertyInt 44) each drift weapon clone carries, as bakelevel --basis=threads computed it at level 500 (its "Item clone" lines):
        /// retail 52635/52636 Thorn Dagger, 52631 A'nekshen Stormwood Sword, 52633 A'nekshen Stormwood Spear, 33459 Shadow Bolt. The computation itself
        /// (PrepareForPlacement on the wielded item) is pinned offline by ThreadsBakeTests; this pins that the shipped SQL carries its output.</summary>
        private static readonly Dictionary<int, int> ThreadsWeaponDamage = new()
        {
            [1009161] = 3162, [1009162] = 3162, [1009163] = 3162, [1009164] = 437, [1009165] = 3449,
        };

        /// <summary>The weenie_properties_create_list rows of a comment-stripped weenie SQL: (destination type, wcid).</summary>
        private static List<(int Dest, int Wcid)> CreateListRows(string sql, int wcid)
        {
            var rows = new List<(int, int)>();

            foreach (Match m in Regex.Matches(sql, $@"\({wcid},\s+(\d+),\s+(\d+),"))
                rows.Add((int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value)));

            return rows;
        }

        [TestMethod]
        public void Every_wield_row_on_a_drift_monster_is_a_plain_wield_of_a_drift_weapon_clone()
        {
            var weapons = Clones("weapon").Select(r => r.Drift).ToHashSet();
            CollectionAssert.AreEquivalent(ThreadsWeaponDamage.Keys.ToList(), weapons.ToList(), "wcid-map.tsv lists exactly the weapon clones the damage pin knows");

            var wielded = new HashSet<int>();

            foreach (var monster in Clones("monster", "monster_gen"))
            {
                var sql = LoadWeenieSql(monster.Drift);
                var rows = Regex.Matches(sql, $@"INSERT INTO `weenie_properties_create_list`.*?;", RegexOptions.Singleline).Cast<Match>().Select(m => m.Value).FirstOrDefault();

                foreach (var (dest, wcid) in CreateListRows(rows ?? "", monster.Drift).Where(r => (r.Dest & 2) != 0))
                {
                    Assert.IsTrue(weapons.Contains(wcid), $"drift {monster.Drift} wields wcid {wcid}, which is not a drift weapon clone");
                    Assert.AreEqual(2, dest, $"drift {monster.Drift} wield row for {wcid} must be a plain Wield (the Treasure bit drops the item on death)");
                    wielded.Add(wcid);
                }
            }

            Assert.AreEqual(weapons.Count, wielded.Count, "every drift weapon clone is wielded by some monster (no orphan clone)");
        }

        /// <summary>
        /// Which drift weapon clones each drift monster wields (drift wcid -> sorted clone wcids), written out by hand from the retail wield rows
        /// (the tool's inventory.py keeps them): 1009059, 1009077 and 1009082 carry two weapons; 1009057 and 1009083 a sword/spear; 1009073 the Shadow Bolt
        /// wand; 1009074-1009076 the A'nekshen spear clone. Every monster not listed wields nothing.
        /// </summary>
        private static readonly Dictionary<int, int[]> ExpectedWieldedClones = new()
        {
            [1009059] = new[] { 1009161, 1009162 },
            [1009077] = new[] { 1009161, 1009162 },
            [1009082] = new[] { 1009161, 1009162 },
            [1009057] = new[] { 1009163 },
            [1009083] = new[] { 1009163 },
            [1009073] = new[] { 1009164 },
            [1009074] = new[] { 1009165 },
            [1009075] = new[] { 1009165 },
            [1009076] = new[] { 1009165 },
        };

        [TestMethod]
        public void Each_drift_monster_wields_exactly_the_weapon_clones_the_table_names_and_the_unlisted_wield_nothing()
        {
            var monsters = Clones("monster", "monster_gen").Select(r => r.Drift).ToList();

            foreach (var listed in ExpectedWieldedClones.Keys)
                CollectionAssert.Contains(monsters, listed, $"the expected-wield table names drift monster {listed}, which wcid-map.tsv does not list");

            var armed = 0;

            foreach (var drift in monsters)
            {
                var sql = LoadWeenieSql(drift);
                var rows = Regex.Matches(sql, @"INSERT INTO `weenie_properties_create_list`.*?;", RegexOptions.Singleline).Cast<Match>().Select(m => m.Value).FirstOrDefault();

                var wielded = CreateListRows(rows ?? "", drift).Where(r => (r.Dest & 2) != 0).Select(r => r.Wcid).OrderBy(w => w).ToArray();
                var expected = ExpectedWieldedClones.TryGetValue(drift, out var e) ? e.OrderBy(w => w).ToArray() : Array.Empty<int>();

                CollectionAssert.AreEqual(expected, wielded, $"drift {drift} Wield rows (wielded clone wcids)");

                if (wielded.Length > 0)
                    armed++;
            }

            Assert.AreEqual(ExpectedWieldedClones.Count, armed, "the table's armed monsters are exactly the monsters that wield");
        }

        [TestMethod]
        public void Drift_weapon_clones_carry_the_threads_damage_and_can_never_drop()
        {
            foreach (var (wcid, damage) in ThreadsWeaponDamage)
            {
                var sql = LoadWeenieSql(wcid);

                Assert.AreEqual(damage, IntProp(sql, wcid, 44), $"drift weapon {wcid} Damage");
                Assert.AreEqual(-2, IntProp(sql, wcid, 33), $"drift weapon {wcid} must be Bonded Destroy, which Creature_Death skips when it moves wielded treasure to a corpse");
                StringAssert.Contains(sql, "'Drift ", $"drift weapon {wcid} is named Drift ...");
            }
        }

        #endregion

    }
}
