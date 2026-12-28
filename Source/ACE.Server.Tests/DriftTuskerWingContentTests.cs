using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Content pins for the Drift north wing of the level 500 Tusker Den: the tallykeeper (1009288), the quartermaster
    /// (1009289), the entry portal (1009292) and their placement unit. Pure file + regex parsing of the committed SQL;
    /// no database or dat files.
    /// </summary>
    [TestClass]
    public class DriftTuskerWingContentTests
    {
        private const int Give = 3;
        private const int Tell = 10;
        private const int StampQuest = 22;
        private const int InqQuest = 21;
        private const int InqQuestSolves = 30;
        private const int EraseQuest = 31;
        private const int AwardNoShareXp = 62;
        private const int SetQuestCompletions = 70;
        private const int TakeItems = 74;
        private const int InqOwnsItems = 76;
        private const int InqPackSpace = 89;
        private const int InqQuestBitsOn = 102;
        private const int AwardLuminance = 113;

        private const int CategoryRefuse = 1;
        private const int CategoryGive = 6;
        private const int CategoryUse = 7;
        private const int CategoryQuestSuccess = 12;
        private const int CategoryQuestFailure = 13;
        private const int CategoryTestSuccess = 22;
        private const int CategoryTestFailure = 23;

        private const int IntMax = 2147483647;

        private const int Tallykeeper = 1009288;
        private const int Quartermaster = 1009289;
        private const int EntryPortal = 1009292;
        private const int Tusk = 1009287;
        private const int GreenJadeBag = 1008002;
        private const int AspectGem = 1008000;

        private const string Unit = "drift_tusker_wing.sql";

        // Tally name, kill threshold.
        private static readonly (string Tally, int Done)[] Tallies =
        {
            ("Fire", 375), ("Frost", 375), ("Boss", 1),
        };

        private const string NoSpace = "Clear four spaces in your main pack first, then speak to me again.";

        private sealed class Action
        {
            public int Order;
            public int Type;
            public string Message;
            public long? Min;
            public long? Max;
            public long? Amount;
            public long? Amount64;
            public long? WeenieClassId;
            public long? StackSize;
            public double Delay;
        }

        private sealed class Emote
        {
            public int Category;
            public string Quest;
            public long? ItemWcid;
            public List<Action> Actions = new List<Action>();
        }

        private sealed class Placement
        {
            public long Guid;
            public int Wcid;
            public long Cell;
            public double X, Y, Z;
        }

        // Fire and frost give a bag, so they pay behind a pack-space check; the boss pays straight from its done branch.
        private static List<Action> Paying(List<Emote> emotes, string tally) =>
            (tally == "Boss"
                ? Single(emotes, CategoryQuestSuccess, "DriftTuskerBossKills@done")
                : Single(emotes, CategoryTestSuccess, $"Pay-{tally}")).Actions;

        [TestMethod]
        public void Tallykeeper_ThresholdsAre375_375_1()
        {
            var emotes = LoadEmotes(Tallykeeper);

            foreach (var (tally, done) in Tallies)
            {
                var q = "DriftTusker" + tally;
                var high = Single(emotes, CategoryQuestFailure, q).Actions.Single();

                Assert.AreEqual(InqQuestSolves, high.Type, $"{tally}: not an InqQuestSolves.");
                Assert.AreEqual(q + "Kills@done", high.Message, tally);
                Assert.AreEqual((long)done, high.Min, $"{tally}: @done min.");
                Assert.AreEqual((long)IntMax, high.Max, $"{tally}: @done max.");

                var mid = Single(emotes, CategoryQuestFailure, q + "Kills@done").Actions.Single();

                // The boss counts to 1, so no solve range separates "opened, not dead" from "not opened"; see below.
                if (done == 1)
                    continue;

                Assert.AreEqual(InqQuestSolves, mid.Type, tally);
                Assert.AreEqual(q + "Kills@mid", mid.Message, tally);
                Assert.AreEqual(1L, mid.Min, $"{tally}: @mid min.");
                Assert.AreEqual((long)(done - 1), mid.Max, $"{tally}: @mid max stops one short of done.");
            }
        }

        /// <summary>
        /// An opened boss tally holds 0 completions, and so does a missing row as far as InqQuestSolves can tell. Only
        /// InqQuestBitsOn with 0 bits (QuestManager.HasQuestBits: false without a row, true with one) tells them apart,
        /// which is what makes the "still stands" line reachable.
        /// </summary>
        [TestMethod]
        public void Tallykeeper_BossStillStandsLine_IsReachableOnceTheTallyIsOpen()
        {
            var check = Single(LoadEmotes(Tallykeeper), CategoryQuestFailure, "DriftTuskerBossKills@done").Actions.Single();

            Assert.AreEqual(InqQuestBitsOn, check.Type, "the @mid route must test that the Kills row exists.");
            Assert.AreEqual("DriftTuskerBossKills@mid", check.Message);
            Assert.AreEqual(0L, check.Amount, "0 bits: true for any existing row.");
        }

        [TestMethod]
        public void Tallykeeper_PaysOnlyThroughAPackSpaceCheck()
        {
            var emotes = LoadEmotes(Tallykeeper);
            var payments = new[] { Give, StampQuest, EraseQuest, AwardNoShareXp, AwardLuminance };

            // Everything that stamps or pays sits in the fire and frost Pay-* sets or the boss done branch.
            var holders = emotes.Where(e => e.Actions.Any(a => payments.Contains(a.Type))).Select(e => (e.Category, e.Quest)).ToList();
            CollectionAssert.AreEquivalent(
                new[] { (CategoryTestSuccess, "Pay-Fire"), (CategoryTestSuccess, "Pay-Frost"), (CategoryQuestSuccess, "DriftTuskerBossKills@done") },
                holders);

            foreach (var tally in new[] { "Fire", "Frost" })
            {
                var gate = Single(emotes, CategoryQuestSuccess, $"DriftTusker{tally}Kills@done").Actions.Single();
                Assert.AreEqual(InqPackSpace, gate.Type, $"{tally}: @done must be a lone InqPackSpace.");
                Assert.AreEqual($"Pay-{tally}", gate.Message, $"{tally}: InqPackSpace message.");
                Assert.AreEqual(4L, gate.Amount, $"{tally}: InqPackSpace amount.");

                var fail = Single(emotes, CategoryTestFailure, $"Pay-{tally}").Actions.Single();
                Assert.AreEqual(Tell, fail.Type, $"{tally}: TestFailure must be a lone Tell.");
                Assert.AreEqual(NoSpace, fail.Message, tally);
            }
        }

        [TestMethod]
        public void Tallykeeper_Pays3BillionXp_750kLuminance_OneGreenJadeBag()
        {
            var emotes = LoadEmotes(Tallykeeper);

            foreach (var (tally, _) in Tallies)
            {
                var done = Paying(emotes, tally);

                Assert.AreEqual(3000000000L, done.Single(a => a.Type == AwardNoShareXp).Amount64, $"{tally}: AwardNoShareXP amount_64.");
                Assert.AreEqual(750000L, done.Single(a => a.Type == AwardLuminance).Amount64, $"{tally}: AwardLuminance amount_64.");

                if (tally == "Boss")
                    continue;

                var bag = done.Single(a => a.Type == Give);
                Assert.AreEqual((long)GreenJadeBag, bag.WeenieClassId, $"{tally}: Give wcid.");
                Assert.AreEqual(1L, bag.StackSize, $"{tally}: bag stack.");
            }
        }

        [TestMethod]
        public void Tallykeeper_BossTally_PaysXpAndLuminanceOnly()
        {
            var emotes = LoadEmotes(Tallykeeper);
            var boss = Paying(emotes, "Boss");

            Assert.IsFalse(boss.Any(a => a.Type == Give), "the boss tally gives no item.");
            Assert.IsFalse(boss.Any(a => a.Type == InqPackSpace), "no item, so no pack-space step.");
            Assert.AreEqual(3000000000L, boss.Single(a => a.Type == AwardNoShareXp).Amount64);
            Assert.AreEqual(750000L, boss.Single(a => a.Type == AwardLuminance).Amount64);
            Assert.IsFalse(emotes.Any(e => e.Quest == "Pay-Boss"), "no leftover pack-space branch.");
            Assert.IsFalse(File.ReadAllText(FindWeenieFile(Tallykeeper)).Contains(AspectGem.ToString()), "no Aspect Gem anywhere.");
        }

        [TestMethod]
        public void Tallykeeper_StampsTheCooldownAndErasesTheKillsRow()
        {
            var emotes = LoadEmotes(Tallykeeper);

            foreach (var (tally, _) in Tallies)
            {
                var q = "DriftTusker" + tally;
                var done = Paying(emotes, tally);

                var stamp = done.Single(a => a.Type == StampQuest);
                var erase = done.Single(a => a.Type == EraseQuest);
                Assert.AreEqual(q, stamp.Message, $"{tally}: StampQuest cooldown row.");
                Assert.AreEqual(q + "Kills", erase.Message, $"{tally}: EraseQuest Kills row.");

                var xp = done.Single(a => a.Type == AwardNoShareXp).Order;
                var lum = done.Single(a => a.Type == AwardLuminance).Order;
                Assert.IsTrue(xp < lum && lum < stamp.Order && stamp.Order < erase.Order, $"{tally}: order must be XP, luminance, stamp, erase.");
                Assert.IsTrue(done.Where(a => a.Type == Give).All(a => a.Order > erase.Order), $"{tally}: the bag comes last.");

                Single(emotes, CategoryQuestSuccess, q);
            }
        }

        // A delay yields the emote chain: a logout between the XP and the stamp would keep the XP and the full tally.
        [TestMethod]
        public void Tallykeeper_NoActionCarriesADelay()
        {
            foreach (var e in LoadEmotes(Tallykeeper))
                foreach (var a in e.Actions)
                    Assert.AreEqual(0.0, a.Delay, $"{e.Category}/{e.Quest}: action {a.Order} (type {a.Type}) must have delay 0.");
        }

        [TestMethod]
        public void Tallykeeper_ArmsWithZeroCompletions()
        {
            var emotes = LoadEmotes(Tallykeeper);

            foreach (var (tally, _) in Tallies)
            {
                var q = "DriftTusker" + tally;
                var arm = Single(emotes, CategoryQuestFailure, q + "Kills@mid").Actions;
                var set = arm.Single(a => a.Type == SetQuestCompletions);

                Assert.AreEqual(q + "Kills", set.Message, $"{tally}: SetQuestCompletions row.");
                Assert.AreEqual(0L, set.Amount, $"{tally}: SetQuestCompletions amount.");
                Assert.IsTrue(arm.Any(a => a.Type == Tell), $"{tally}: arming emote must also Tell.");
            }

            CollectionAssert.AreEqual(
                Tallies.Select(t => "DriftTusker" + t.Tally).ToList(),
                emotes.Single(e => e.Category == CategoryUse).Actions.Where(a => a.Type == InqQuest).Select(a => a.Message).ToList(),
                "Use must InqQuest the three cooldown rows in Fire, Frost, Boss order.");
        }

        [TestMethod]
        public void Tallykeeper_SaysTheApprovedLines()
        {
            var emotes = LoadEmotes(Tallykeeper);
            string Said(int category, string quest) => Single(emotes, category, quest).Actions.First(a => a.Type == Tell).Message;

            Assert.AreEqual("I keep the tally for the jadeback Tuskers of the Den. The door admits level 450 and up. A kill counts only once I have opened your tally for it, so check with me before you go in.",
                emotes.Single(e => e.Category == CategoryUse).Actions[0].Message);

            var lines = new (string Tally, string Open, string Mid, string Done, string Paid)[]
            {
                ("Fire", "Tally opened: 375 fire Tuskers. Emberfists and Emberhurlers both count. Come back when the count is full.",
                    "Your fire tally is not full yet. Come back at 375.",
                    "375 fire Tuskers. That is a full tally. Here is your pay.",
                    "You have been paid for the fire Tuskers. That tally opens again 20 hours after you were paid."),
                ("Frost", "Tally opened: 375 frost Tuskers. Frostfists and Frosthurlers both count. Come back when the count is full.",
                    "Your frost tally is not full yet. Come back at 375.",
                    "375 frost Tuskers. That is a full tally. Here is your pay.",
                    "You have been paid for the frost Tuskers. That tally opens again 20 hours after you were paid."),
                ("Boss", "Tally opened: Stormfist the Black. Come back when the beast is dead.",
                    "Stormfist still stands. Come back when the beast is dead.",
                    "Stormfist the Black is dead. Here is your pay.",
                    "You have been paid for Stormfist. That tally opens again 20 hours after you were paid."),
            };

            foreach (var l in lines)
            {
                var q = "DriftTusker" + l.Tally;
                Assert.AreEqual(l.Open, Said(CategoryQuestFailure, q + "Kills@mid"), $"{l.Tally}: open.");
                Assert.AreEqual(l.Mid, Said(CategoryQuestSuccess, q + "Kills@mid"), $"{l.Tally}: mid.");
                Assert.AreEqual(l.Done, Paying(emotes, l.Tally).First(a => a.Type == Tell).Message, $"{l.Tally}: done.");
                Assert.AreEqual(l.Paid, Said(CategoryQuestSuccess, q), $"{l.Tally}: paid.");
            }
        }

        // The two TestSuccess sets that exchange: the drag path and the use path.
        private static readonly string[] ExchangeKeys = { "OwnsItem-1009287", "UsePack-1009287" };

        [TestMethod]
        public void Quartermaster_ProvesTenThenTakesTenWithNothingYieldingBetween()
        {
            var emotes = LoadEmotes(Quartermaster);

            Assert.IsFalse(emotes.Any(e => e.Category == CategoryGive), "no Give-category emote may exist.");

            var refuse = emotes.Single(e => e.Category == CategoryRefuse);
            Assert.AreEqual((long)Tusk, refuse.ItemWcid, "the tusk is the only item taken in.");
            Assert.AreEqual(InqPackSpace, refuse.Actions[1].Type);
            Assert.AreEqual("DragPack-1009287", refuse.Actions[1].Message);
            Assert.AreEqual(1L, refuse.Actions[1].Amount, "drag path: with amount 0 the check always passes.");

            var drag = Single(emotes, CategoryTestSuccess, "DragPack-1009287").Actions.Single();
            Assert.AreEqual(InqOwnsItems, drag.Type);
            Assert.AreEqual("OwnsItem-1009287", drag.Message);
            Assert.AreEqual(10L, drag.StackSize);

            var has = Single(emotes, CategoryUse, null).Actions.Single(a => a.Type == InqOwnsItems);
            Assert.AreEqual("UseHas-1009287", has.Message);
            Assert.AreEqual(10L, has.StackSize);
            var usePack = Single(emotes, CategoryTestSuccess, "UseHas-1009287").Actions.Single();
            Assert.AreEqual(InqPackSpace, usePack.Type);
            Assert.AreEqual("UsePack-1009287", usePack.Message);
            Assert.AreEqual(1L, usePack.Amount, "use path: with amount 0 the check always passes.");

            foreach (var key in ExchangeKeys)
            {
                var first = Single(emotes, CategoryTestSuccess, key).Actions.First(a => a.Type != Tell);

                Assert.AreEqual(TakeItems, first.Type, $"{key}: first non-Tell action must be TakeItems.");
                Assert.AreEqual((long)Tusk, first.WeenieClassId, $"{key}: TakeItems wcid.");
                Assert.AreEqual(10L, first.StackSize, $"{key}: TakeItems stack.");
            }

            // A non-zero delay yields the emote chain.
            foreach (var e in emotes)
                foreach (var a in e.Actions)
                    Assert.AreEqual(0.0, a.Delay, $"{e.Category}/{e.Quest}: action {a.Order} must have delay 0.");

            foreach (var e in emotes.Where(e => e.Category == CategoryTestFailure))
                Assert.IsTrue(e.Actions.All(a => a.Type == Tell), $"{e.Quest}: TestFailure may only Tell.");
        }

        [TestMethod]
        public void Quartermaster_PaysOneFullGreenJadeBag()
        {
            var emotes = LoadEmotes(Quartermaster);

            foreach (var key in ExchangeKeys)
            {
                var set = Single(emotes, CategoryTestSuccess, key).Actions;
                var give = set.Single(a => a.Type == Give);

                Assert.AreEqual((long)GreenJadeBag, give.WeenieClassId, $"{key}: Give wcid.");
                Assert.AreEqual(1L, give.StackSize, $"{key}: Give stack.");
                Assert.IsTrue(set.First(a => a.Type == TakeItems).Order < give.Order, $"{key}: TakeItems must precede Give.");
                Assert.AreEqual("Ten tusks. Here is your bag of green jade.", set.First(a => a.Type == Tell).Message, key);
            }

            string Said(string key) => Single(emotes, CategoryTestFailure, key).Actions.Single().Message;
            Assert.AreEqual("I trade in tens. Come back when you are carrying ten Jade-Veined Tusks.", Said("OwnsItem-1009287"));
            Assert.AreEqual("Ten Jade-Veined Tusks buy one Full Bag of Green Jade Salvage. Hand them to me, or speak to me with ten in your pack.", Said("UseHas-1009287"));
            Assert.AreEqual("Clear a space in your main pack first, then hand them over again.", Said("DragPack-1009287"));
            Assert.AreEqual("Clear a space in your main pack first, then speak to me again.", Said("UsePack-1009287"));
        }

        [TestMethod]
        public void Wing_PlacesFourRowsInItsGuidBand()
        {
            var rows = LoadPlacements(Unit);

            CollectionAssert.AreEquivalent(
                new[]
                {
                    (0x70007E85L, EntryPortal, 0x00070122L, 53.5, -20.0, 0.005),
                    (0x70007E84L, 1001076, 0x00070122L, 55.0, -20.09, 0.005),
                    (0x70007E83L, Tallykeeper, 0x0007012FL, 55.46, -17.8575, 0.005),
                    (0x70007E82L, Quartermaster, 0x0007012FL, 55.46, -22.1425, 0.005),
                },
                rows.Select(r => (r.Guid, r.Wcid, r.Cell, r.X, r.Y, r.Z)).ToArray());

            var text = File.ReadAllText(FindRealmFile(Unit));
            StringAssert.Contains(text, "-- @owns: guid:1:0x70007E82-0x70007E85");
            StringAssert.Contains(text, "`realm_id` = 1 AND `guid` BETWEEN 0x70007E82 AND 0x70007E85;");
            Assert.AreEqual(1, Regex.Matches(text, @"DELETE FROM `").Count, "one DELETE.");
            Assert.AreEqual(4, Regex.Matches(text, @"0\.707107, 0, 0, -0\.707107, 0\)").Count, "all four face east.");
        }

        [TestMethod]
        public void EntryPortal_GatesAt450_IntoRealmOne_AtTheDrop()
        {
            var text = File.ReadAllText(FindWeenieFile(EntryPortal));
            var inv = System.Globalization.CultureInfo.InvariantCulture;

            Assert.AreEqual("450", Regex.Match(text, @"\(1009292,\s+86,\s+(\d+)\)").Groups[1].Value, "MinLevel.");
            Assert.AreEqual("1", Regex.Match(text, @"\(1009292,\s+9022,\s+(\d+)\)").Groups[1].Value, "PortalRealm.");
            Assert.AreEqual("1", Regex.Match(text, @"\(1009292,\s+111,\s+(\d+)\)").Groups[1].Value, "PortalBitmask.");

            var d = Regex.Match(text, @"VALUES \(1009292, 2 /\* Destination \*/, (0x[0-9A-Fa-f]+), (-?[\d.]+), (-?[\d.]+), (-?[\d.]+),");
            Assert.IsTrue(d.Success, "Destination position row missing.");
            Assert.AreEqual(0x586F029BL, Convert.ToInt64(d.Groups[1].Value, 16));
            Assert.AreEqual(260.0, double.Parse(d.Groups[2].Value, inv));
            Assert.AreEqual(-170.0, double.Parse(d.Groups[3].Value, inv));
            Assert.AreEqual(0.006, double.Parse(d.Groups[4].Value, inv));

            StringAssert.Contains(text, "'Drift Tusker Den') /* Name */");
            StringAssert.Contains(text, "'Requires level 450. Leads into the Tusker Den, held by jadeback Tuskers of fire and ice.') /* LongDesc */");
        }

        [TestMethod]
        public void LugianWing_KeepsItsBandAndRows()
        {
            var rows = LoadPlacements("drift_lugian_wing.sql");

            Assert.AreEqual(8, rows.Count, "lugian wing row count.");
            Assert.IsTrue(rows.All(r => r.Guid >= 0x70007E87 && r.Guid <= 0x70007E96));
            Assert.IsFalse(rows.Any(r => r.Wcid == 1001440 || r.Wcid == 1001013 || r.Wcid == 1001441), "lugian wing places no guards.");
        }

        [TestMethod]
        public void OnlyTheHeldUnit_PlacesTheDoorAndItsNpcs()
        {
            var content = Path.GetDirectoryName(Path.GetDirectoryName(FindRealmFile(Unit)));
            var wcids = new Regex($@"(?<![\w.])({Tallykeeper}|{Quartermaster}|{EntryPortal})(?![\w.])");

            // SQL that spawns something (instance rows, generator profiles, encounters), plus the JSON spawn definitions.
            var sql = Directory.EnumerateFiles(content, "*.sql", SearchOption.AllDirectories)
                .Select(f => (File: f, Text: Regex.Replace(Regex.Replace(File.ReadAllText(f), @"/\*.*?\*/", "", RegexOptions.Singleline), @"--[^\n]*", "")))
                .Where(f => Regex.IsMatch(f.Text, "landblock_instance|weenie_properties_generator|`encounter`"));
            var json = new[] { "dungeons", "events", "drift-tiers", "placements" }
                .Select(d => Path.Combine(content, d))
                .Where(Directory.Exists)
                .SelectMany(d => Directory.EnumerateFiles(d, "*.json", SearchOption.AllDirectories))
                .Select(f => (File: f, Text: File.ReadAllText(f)));

            var placing = sql.Concat(json)
                .Where(f => wcids.IsMatch(f.Text))
                .Select(f => Path.GetRelativePath(content, f.File).Replace('\\', '/'))
                .ToList();

            CollectionAssert.AreEqual(new[] { "realms/" + Unit }, placing, "placed by: " + string.Join(", ", placing));
        }

        [TestMethod]
        public void Unit_ShipsToProd()
        {
            var realms = Path.GetDirectoryName(FindRealmFile(Unit));
            var exclude = File.ReadAllLines(Path.Combine(Path.GetDirectoryName(realms), "prod-manifest-exclude.txt"));

            CollectionAssert.DoesNotContain(exclude, "Content/realms/" + Unit);
        }

        private static string FindRealmFile(string name)
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);

            while (dir != null)
            {
                var f = Path.Combine(dir.FullName, "Content", "realms", name);
                if (File.Exists(f)) return f;
                dir = dir.Parent;
            }

            Assert.Fail($"Could not locate Content/realms/{name} by walking up from {AppContext.BaseDirectory}.");
            return null;
        }

        private static List<Placement> LoadPlacements(string realmFile)
        {
            var text = File.ReadAllText(FindRealmFile(realmFile));
            // Strip comments so rows quoted inside prose never count.
            var noBlock = Regex.Replace(text, @"/\*.*?\*/", "", RegexOptions.Singleline);
            var rows = new List<Placement>();

            foreach (Match m in Regex.Matches(noBlock, @"^\s*\(1,\s*(0x[0-9A-Fa-f]+),\s*(\d+),\s*(0x[0-9A-Fa-f]+),\s*(-?[\d.]+),\s*(-?[\d.]+),\s*(-?[\d.]+),", RegexOptions.Multiline))
            {
                rows.Add(new Placement
                {
                    Guid = Convert.ToInt64(m.Groups[1].Value, 16),
                    Wcid = int.Parse(m.Groups[2].Value),
                    Cell = Convert.ToInt64(m.Groups[3].Value, 16),
                    X = double.Parse(m.Groups[4].Value, System.Globalization.CultureInfo.InvariantCulture),
                    Y = double.Parse(m.Groups[5].Value, System.Globalization.CultureInfo.InvariantCulture),
                    Z = double.Parse(m.Groups[6].Value, System.Globalization.CultureInfo.InvariantCulture),
                });
            }

            return rows;
        }

        private static Emote Single(List<Emote> emotes, int category, string quest)
        {
            var hits = emotes.Where(e => e.Category == category && e.Quest == quest).ToList();
            Assert.AreEqual(1, hits.Count, $"Expected exactly one emote (category {category}, quest '{quest}'), found {hits.Count}.");
            return hits[0];
        }

        private static List<Emote> LoadEmotes(int wcid)
        {
            var text = File.ReadAllText(FindWeenieFile(wcid)).Replace("\r\n", "\n");

            var actionCols = Regex.Match(text, @"weenie_properties_emote_action` \((.*?)\)\n").Groups[1].Value
                .Split(',').Select(c => c.Trim().Trim('`')).ToList();
            int Col(string n) => actionCols.IndexOf(n);

            var result = new List<Emote>();
            var blocks = text.Split(new[] { "INSERT INTO `weenie_properties_emote` (" }, StringSplitOptions.None).Skip(1);

            foreach (var block in blocks)
            {
                // The final block runs on into the create_list insert; cut it off.
                var cut = block.IndexOf("INSERT INTO `weenie_properties_create_list`", StringComparison.Ordinal);
                var body = cut >= 0 ? block.Substring(0, cut) : block;

                var emote = new Emote();
                var rows = body.Split('\n').Where(l => l.StartsWith("VALUES (") || l.StartsWith("     , (")).ToList();

                var headerFields = SplitFields(rows[0]);
                emote.Category = int.Parse(Regex.Match(headerFields[1], @"\d+").Value);
                emote.Quest = Unquote(headerFields[6]);
                emote.ItemWcid = Num(headerFields[3]);

                foreach (var line in rows.Skip(1))
                {
                    var f = SplitFields(line);
                    emote.Actions.Add(new Action
                    {
                        Order = int.Parse(f[Col("order")]),
                        Type = int.Parse(Regex.Match(f[Col("type")], @"\d+").Value),
                        Message = Unquote(f[Col("message")]),
                        Min = Num(f[Col("min")]),
                        Max = Num(f[Col("max")]),
                        Amount = Num(f[Col("amount")]),
                        Amount64 = Num(f[Col("amount_64")]),
                        WeenieClassId = Num(f[Col("weenie_Class_Id")]),
                        StackSize = Num(f[Col("stack_Size")]),
                        Delay = double.Parse(Regex.Replace(f[Col("delay")], @"/\*.*?\*/", "").Trim(), System.Globalization.CultureInfo.InvariantCulture),
                    });
                }

                result.Add(emote);
            }

            return result;
        }

        private static long? Num(string s)
        {
            s = Regex.Replace(s, @"/\*.*?\*/", "").Trim();
            return s == "NULL" || s.Length == 0 ? (long?)null : long.Parse(s);
        }

        private static string Unquote(string s)
        {
            s = Regex.Replace(s, @"/\*.*?\*/", "").Trim();
            if (s == "NULL") return null;
            return s.Substring(1, s.Length - 2).Replace("''", "'");
        }

        /// <summary>Splits one VALUES tuple row into raw field text, honouring quotes and comments.</summary>
        private static List<string> SplitFields(string row)
        {
            var start = row.IndexOf('(');
            var fields = new List<string>();
            var cur = new System.Text.StringBuilder();
            var inQuote = false;
            var depth = 0;

            for (var i = start + 1; i < row.Length; i++)
            {
                var c = row[i];

                if (inQuote)
                {
                    cur.Append(c);
                    if (c == '\'')
                    {
                        if (i + 1 < row.Length && row[i + 1] == '\'') { cur.Append('\''); i++; }
                        else inQuote = false;
                    }
                    continue;
                }

                if (c == '/' && i + 1 < row.Length && row[i + 1] == '*')
                {
                    var end = row.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    cur.Append(row, i, end + 2 - i);
                    i = end + 1;
                    continue;
                }

                if (c == '\'') { inQuote = true; cur.Append(c); continue; }
                if (c == '(') depth++;
                if (c == ')')
                {
                    if (depth == 0) { fields.Add(cur.ToString().Trim()); return fields; }
                    depth--;
                }

                if (c == ',' && depth == 0) { fields.Add(cur.ToString().Trim()); cur.Clear(); continue; }
                cur.Append(c);
            }

            fields.Add(cur.ToString().Trim());
            return fields;
        }

        private static string FindWeenieFile(int wcid)
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);

            while (dir != null)
            {
                var weenies = Path.Combine(dir.FullName, "Content", "sql", "weenies");

                if (Directory.Exists(weenies))
                {
                    var file = Directory.EnumerateFiles(weenies, wcid + " *.sql", SearchOption.TopDirectoryOnly)
                        .OrderBy(f => f, StringComparer.Ordinal).FirstOrDefault();
                    Assert.IsNotNull(file, $"{wcid}: no weenie file found in {weenies}.");
                    return file;
                }

                dir = dir.Parent;
            }

            Assert.Fail($"Could not locate Content/sql/weenies by walking up from {AppContext.BaseDirectory}.");
            return null;
        }
    }
}
