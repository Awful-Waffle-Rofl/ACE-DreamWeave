using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Server.ThreadDungeons;

using static ACE.Server.Tests.ThreadDungeons.ThreadEncounterTestFixtures;

namespace ACE.Server.Tests.ThreadDungeons
{
    /// <summary>
    /// Golden pins for the Encounter Lures work: an UNLURED press and an UNLURED encounter pick must behave exactly as
    /// origin/master did before any lure code landed. Every expected string below was computed by running these same
    /// fingerprint builders against origin/master (a2eab3885) in a separate worktree, never by calling the code under
    /// test here, so a later change that shifts one rng draw fails these tests.
    ///
    /// Pure: no world, no database, no PropertyManager read (ComposeLimits is the tunable-free half of BuildLimits).
    /// </summary>
    [TestClass]
    public class LureUnluredGoldenTests
    {
        private const string BaseSpec = "v2|dg=any|lvl=325|tier=8|fam=any|seed=0|mods=|press=0|lock=|load=";

        private static readonly int[] PressSeeds = { 1, 7, 42, 1234, 99991 };

        private static readonly (uint Wcid, int Doses)[][] PressLoads =
        {
            new (uint, int)[0],
            new (uint, int)[] { (1650, 2), (746, 1), (687, 1) },
            new (uint, int)[] { (625, 1), (782, 1), (753, 1) },
        };

        internal static List<string> PressFingerprints(ThreadDungeonStore store)
        {
            Assert.IsTrue(DungeonGemSpec.TryParse(BaseSpec, out var baseSpec, out var error), error);
            var limits = FragmentPressStation.ComposeLimits(4, 0.5);
            var lines = new List<string>();

            foreach (var load in PressLoads)
            {
                foreach (var seed in PressSeeds)
                {
                    var spec = baseSpec.WithLoad(load);
                    var result = RawFragmentRules.Resolve(new PressState(spec, 3), store.Attunement, store.Modifiers, limits,
                        new Random(seed), out _);
                    lines.Add(result.Spec.Serialize() + "#" + result.Entries.ToString(CultureInfo.InvariantCulture));
                }
            }

            return lines;
        }

        internal static List<string> PickFingerprints(ThreadDungeonStore store, bool dungeon)
        {
            List<ThreadEncounterCandidate> candidates;

            if (dungeon)
            {
                candidates = Enumerable.Range(0, 12)
                    .Select(i => Candidate(Point(DungeonCell(), i * 31f, 0f, clearance: 4f, depth: 3)))
                    .ToList();
            }
            else
            {
                var coords = new[] { 30f, 70f, 110f, 150f };
                candidates = new List<ThreadEncounterCandidate>();
                foreach (var x in coords)
                    foreach (var y in coords)
                        candidates.Add(Candidate(Point(OutdoorCell(0xA9B4, x, y), x, y, kind: "outdoor"), outdoor: true));
            }

            var inv = CultureInfo.InvariantCulture;
            var lines = new List<string>();

            for (var seed = 0; seed <= 24; seed++)
            {
                var plan = ThreadEncounterPicker.Pick(new ThreadEncounterPickRequest
                {
                    Types = store.Encounters.Types,
                    CountWeights = store.Encounters.CountWeights,
                    MaxPerRun = 5,
                    Enabled = true,
                    KindRegistered = _ => true,
                    TypeFilter = null,
                    RunFilter = null,
                    GroundProbe = null,
                    Candidates = candidates,
                    IsOutdoor = !dungeon,
                    RunSeed = seed,
                });

                var picks = string.Join(",", plan.Picks.Select(p => string.Format(inv, "{0}:{1}:{2}:{3}:{4}",
                    p.Slot, p.Def.Id, p.Point.Point.X, p.Point.Point.Y, p.Seed)));

                var fallbacks = string.Join(";", plan.Fallbacks.OrderBy(kv => kv.Key).Select(kv =>
                    kv.Key.ToString(inv) + "=" + string.Join(",", kv.Value.Select(f => string.Format(inv, "{0}>{1}:{2}:{3}",
                        f.Slot, f.Def.Id, f.Point.Point.X, f.Seed)))));

                lines.Add(seed.ToString(inv) + "|" + picks + "|" + fallbacks);
            }

            return lines;
        }

        // Five seeds per load, loads in PressLoads order: empty, then (1650 x2, 746, 687), then (625, 782, 753). Spec#Entries.
        private static readonly List<string> PressGolden = new List<string>
        {
            "v2|dg=any|lvl=330|tier=8|fam=any|seed=585887566|mods=bounteous:1.46,affinity_serpentine:24.85,stalwart:31.05,savage:40,champions:0.45,swift:1.17|press=1|lock=|load=#4",
            "v2|dg=any|lvl=325|tier=8|fam=any|seed=325335682|mods=bounteous:1.24,affinity_green_garnet:21.1,boss_enraged:49.88,boss_guarded:3,savage:38.57,precise:14.95|press=1|lock=|load=#3",
            "v2|dg=any|lvl=345|tier=8|fam=any|seed=8492999|mods=bounteous:1.43,affinity_iron:10.2,champions:0.45,teeming:1.73,swift:1.26,boss_guarded:2.86|press=1|lock=|load=#5",
            "v2|dg=any|lvl=325|tier=8|fam=any|seed=1434513699|mods=enlightened:1.37,affinity_mahogany:23.81,boss_guarded:3,swift:1.27,stalwart:24.92|press=1|lock=|load=#3",
            "v2|dg=any|lvl=315|tier=8|fam=any|seed=1086341877|mods=radiant:1.31,affinity_tourmaline:24.72,precise:30,shield_hollow:0.59,champions:0.46|press=1|lock=|load=#3",
            "v2|dg=any|lvl=335|tier=8|fam=any|seed=2130037697|mods=enlightened:1.48,affinity_green_jade:22.17,shield_hollow:0.6,stalwart:40,champions:0.48|press=1|lock=|load=#4",
            "v2|dg=any|lvl=335|tier=8|fam=any|seed=186719060|mods=enlightened:1.39,affinity_iron:17.72,savage:40,boss_enraged:49.88,precise:29.05|press=1|lock=|load=#4",
            "v2|dg=any|lvl=335|tier=8|fam=any|seed=89141974|mods=enlightened:1.35,affinity_green_jade:15.11,savage:40,teeming:1.65,swift:1.26|press=1|lock=|load=#4",
            "v2|dg=any|lvl=335|tier=8|fam=any|seed=1987910979|mods=enlightened:1.37,affinity_tourmaline:14.29,shield_hollow:0.57,savage:40,boss_guarded:2.46,teeming:1.39|press=1|lock=|load=#4",
            "v2|dg=any|lvl=335|tier=8|fam=any|seed=1772229785|mods=radiant:1.5,affinity_tourmaline:16.03,precise:29.72,savage:24.65,stalwart:40,champions:0.48|press=1|lock=|load=#4",
            "v2|dg=any|lvl=330|tier=8|fam=any|seed=29236707|mods=enlightened:1.47,affinity_green_jade:11.4,savage:40,stalwart:38.49,shield_hollow:0.58|press=1|lock=|load=#4",
            "v2|dg=any|lvl=325|tier=8|fam=any|seed=240603275|mods=radiant:1.73,affinity_mahogany:7.23,swift:1.31,boss_enraged:49.88,precise:19.56,boss_guarded:3|press=1|lock=|load=#3",
            "v2|dg=any|lvl=345|tier=8|fam=any|seed=89141974|mods=enlightened:1.3,affinity_green_jade:15.11,teeming:1.75,champions:0.45,stalwart:26.2|press=1|lock=|load=#5",
            "v2|dg=any|lvl=325|tier=8|fam=any|seed=1987910979|mods=bounteous:1.2,affinity_tourmaline:14.29,savage:40,stalwart:40,precise:12.51|press=1|lock=|load=#3",
            "v2|dg=any|lvl=315|tier=8|fam=any|seed=160417721|mods=bounteous:1.23,affinity_mahogany:11.28,precise:29.72,stalwart:19.54,champions:0.49,shield_hollow:0.6|press=1|lock=|load=#3",
        };

        // seed|slot:id:x:y:seed,...|slot=slot>id:x:seed,...;... for 12 dungeon points at x = i*31.
        private static readonly List<string> DungeonPickGolden = new List<string>
        {
            "0|0:golem:0:0:1093617098,1:gamble:62:0:837293927|0=0>golem:310:1844545420,0>golem:93:1585477190,0>peddler:217:1381819034,0>defense:279:1332437279;1=1>gamble:31:1473753031,1>gamble:341:478220447,1>golem:248:325213065,1>shrine:31:417238205",
            "1||",
            "2|0:defense:341:0:2131103085,1:peddler:279:0:662304807,2:shrine:31:0:1277040549|0=0>defense:0:991462639,0>defense:217:267379412,0>shrine:62:1507123987,0>gamble:186:1288280721;1=1>peddler:124:447062282,1>peddler:93:127866257,1>golem:248:1882103255,1>defense:124:1437380378;2=2>shrine:310:1080172684,2>shrine:155:1680385207,2>golem:155:2087493236,2>defense:155:805214923",
            "3|0:golem:155:0:919177294,1:golem:124:0:1150407729|0=0>golem:279:1329793942,0>golem:217:483453691,0>shrine:62:1174829642,0>gamble:341:772721208;1=1>golem:248:903756742,1>golem:0:1920569261,1>peddler:186:288272052,1>shrine:93:1752998216",
            "4|0:gamble:62:0:1310912549,1:shrine:93:0:1067041442|0=0>gamble:155:329370594,0>gamble:248:696121899,0>peddler:217:1518724459,0>defense:155:600767086;1=1>shrine:31:1896224315,1>shrine:124:1980274886,1>defense:186:2097141848,1>golem:124:1803833456",
            "5|0:gamble:31:0:1041200605,1:defense:93:0:339075262|0=0>gamble:62:1919526180,0>gamble:155:1931360212,0>golem:186:1300560643,0>shrine:217:2050334126;1=1>defense:0:35318663,1>defense:124:712702210,1>golem:310:1522898764,1>peddler:279:572351323",
            "6||",
            "7|0:golem:186:0:2069453997,1:defense:155:0:233505588|0=0>golem:0:708727637,0>golem:248:347690288,0>peddler:31:1232147277,0>shrine:279:1481219872;1=1>defense:310:221418840,1>defense:217:1143359618,1>shrine:341:735240702,1>golem:217:1990576336",
            "8|0:defense:186:0:726247224|0=0>defense:310:1521127382,0>defense:217:2083671145,0>gamble:62:22953954,0>golem:93:514545736",
            "9|0:shrine:217:0:2038346386|0=0>shrine:0:850218295,0>shrine:93:295641190,0>peddler:124:1427878597,0>gamble:31:1235386445",
            "10|0:golem:124:0:2130036047,1:golem:217:0:1587299161,2:golem:93:0:423488572,3:defense:0:0:620317415|0=0>golem:248:2005207180,0>golem:155:2053261042,0>peddler:279:372612357,0>defense:279:480856735;1=1>golem:62:1601273970,1>golem:186:148055979,1>defense:62:53337895,1>gamble:310:432655237;2=2>golem:341:1713199104,2>golem:31:1496705543,2>shrine:341:1060394627,2>defense:31:558893152",
            "11|0:defense:0:0:257173723,1:defense:248:0:1518678487|0=0>defense:155:1618795167,0>defense:186:601650927,0>gamble:341:1572389134,0>peddler:217:2109545391;1=1>defense:93:323744560,1>defense:31:947995134,1>shrine:93:83746717,1>golem:279:491035824",
            "12||",
            "13|0:golem:279:0:495443297|0=0>golem:310:398332722,0>golem:124:1409592276,0>defense:124:696615924,0>gamble:124:326268458",
            "14||",
            "15||",
            "16|0:shrine:0:0:850804993,1:gamble:124:0:1787866400|0=0>shrine:310:1803368917,0>shrine:62:1463979097,0>golem:93:1309382883,0>peddler:155:1016595577;1=1>gamble:248:158181180,1>gamble:279:785394322,1>golem:279:1590125303,1>defense:341:54520640",
            "17|0:defense:310:0:885390196,1:peddler:155:0:681456388,2:shrine:186:0:1535049359,3:golem:31:0:784743542|0=0>defense:341:1077100610,0>defense:279:6867052,0>shrine:62:2025922665,0>golem:62:1461188657;1=1>peddler:0:303230552,1>peddler:93:1271102551,1>shrine:217:2138890506,1>defense:0:839812368;2=2>shrine:248:73008595,2>shrine:124:361668975,2>golem:124:2019089872,2>defense:124:1197058811",
            "18|0:defense:310:0:1120079866|0=0>defense:186:1997185329,0>defense:93:1358152924,0>shrine:341:1036949865,0>golem:186:1937104171",
            "19|0:golem:341:0:1443953986|0=0>golem:93:1143755394,0>golem:62:1863889446,0>defense:124:1651897891,0>shrine:0:238145070",
            "20|0:shrine:279:0:675693283,1:defense:217:0:320631794,2:shrine:31:0:1641479196|0=0>shrine:341:568355735,0>shrine:248:1515702527,0>golem:341:332690372,0>gamble:341:1458744786;1=1>defense:62:1149438545,1>defense:310:2092495587,1>shrine:124:716537538,1>golem:93:1401768063;2=2>shrine:186:219062576,2>shrine:0:833062254,2>golem:0:141336839,2>peddler:0:741105995",
            "21||",
            "22|0:golem:248:0:287338695|0=0>golem:124:1508974344,0>golem:155:1054031210,0>defense:31:198382439,0>peddler:155:383890431",
            "23|0:golem:124:0:1430102454|0=0>golem:279:1961554052,0>golem:31:2052103371,0>peddler:31:1398208727,0>shrine:0:645616913",
            "24|0:shrine:31:0:323381111,1:gamble:341:0:413284889,2:golem:217:0:736185431,3:defense:310:0:2020877975|0=0>shrine:62:673670089,0>shrine:279:49100957,0>defense:124:1002717866,0>golem:62:1426808347;1=1>gamble:248:1966781137,1>gamble:93:25438125,1>shrine:93:891467515,1>defense:155:585266335;2=2>golem:0:1853245575,2>golem:186:1893962583,2>peddler:186:1237747279,2>shrine:186:834019418",
        };

        // Same shape, for the 4x4 outdoor grid on landblock 0xA9B4.
        private static readonly List<string> OutdoorPickGolden = new List<string>
        {
            "0|0:golem:30:30:1093617098,1:golem:150:70:837293927|0=0>golem:150:1844545420,0>golem:150:1585477190,0>peddler:70:1381819034,0>jump:70:1332437279;1=1>golem:150:1473753031,1>golem:70:478220447,1>gamble:70:325213065,1>defense:30:417238205",
            "1||",
            "2|0:defense:70:150:2131103085,1:peddler:110:30:662304807,2:shrine:150:150:1277040549|0=0>defense:30:991462639,0>defense:30:267379412,0>shrine:70:1507123987,0>gamble:110:1288280721;1=1>peddler:110:447062282,1>peddler:30:127866257,1>golem:150:1882103255,1>jump:150:1437380378;2=2>shrine:70:1080172684,2>shrine:70:1680385207,2>golem:70:2087493236,2>defense:70:805214923",
            "3|0:golem:30:70:919177294,1:jump:150:150:1150407729|0=0>golem:150:1329793942,0>golem:70:483453691,0>shrine:70:1174829642,0>gamble:30:772721208;1=1>jump:110:903756742,1>jump:110:1920569261,1>golem:30:288272052,1>defense:110:1752998216",
            "4|0:gamble:110:110:1310912549,1:shrine:30:150:1067041442|0=0>gamble:110:329370594,0>gamble:150:696121899,0>peddler:70:1518724459,0>jump:70:600767086;1=1>shrine:150:1896224315,1>shrine:70:1980274886,1>defense:70:2097141848,1>golem:150:1803833456",
            "5|0:gamble:110:70:1041200605,1:defense:110:110:339075262|0=0>gamble:150:1919526180,0>gamble:30:1931360212,0>jump:110:1300560643,0>shrine:70:2050334126;1=1>defense:30:35318663,1>defense:70:712702210,1>jump:30:1522898764,1>peddler:30:572351323",
            "6||",
            "7|0:golem:150:110:2069453997,1:defense:70:110:233505588|0=0>golem:70:708727637,0>golem:110:347690288,0>peddler:110:1232147277,0>shrine:150:1481219872;1=1>defense:30:221418840,1>defense:150:1143359618,1>shrine:150:735240702,1>jump:30:1990576336",
            "8|0:defense:70:110:726247224|0=0>defense:150:1521127382,0>defense:30:2083671145,0>golem:30:22953954,0>gamble:70:514545736",
            "9|0:defense:70:150:2038346386|0=0>defense:110:850218295,0>defense:70:295641190,0>gamble:150:1427878597,0>peddler:70:1235386445",
            "10|0:golem:110:30:2130036047,1:golem:110:110:1587299161,2:golem:150:70:423488572,3:defense:70:30:620317415|0=0>golem:70:2005207180,0>golem:30:2053261042,0>peddler:30:372612357,0>jump:70:480856735;1=1>golem:150:1601273970,1>golem:150:148055979,1>defense:110:53337895,1>jump:110:432655237;2=2>golem:70:1713199104,2>golem:110:1496705543,2>defense:110:1060394627,2>shrine:70:558893152;3=3>defense:30:1907545444,3>defense:150:1719697340,3>jump:150:1436782674,3>gamble:150:1038055377",
            "11|0:defense:150:30:257173723,1:defense:70:150:1518678487|0=0>defense:70:1618795167,0>defense:150:601650927,0>golem:150:1572389134,0>peddler:110:2109545391;1=1>defense:30:323744560,1>defense:30:947995134,1>shrine:70:83746717,1>gamble:30:491035824",
            "12||",
            "13|0:jump:70:70:495443297|0=0>jump:110:398332722,0>jump:150:1409592276,0>golem:110:696615924,0>gamble:150:326268458",
            "14||",
            "15||",
            "16|0:defense:70:30:850804993,1:golem:110:150:1787866400|0=0>defense:70:1803368917,0>defense:110:1463979097,0>jump:70:1309382883,0>gamble:70:1016595577;1=1>golem:30:158181180,1>golem:150:785394322,1>peddler:150:1590125303,1>jump:150:54520640",
            "17|0:defense:30:110:885390196,1:peddler:110:150:681456388,2:shrine:70:110:1535049359,3:jump:110:70:784743542|0=0>defense:110:1077100610,0>defense:30:6867052,0>shrine:70:2025922665,0>jump:30:1461188657;1=1>peddler:150:303230552,1>peddler:150:1271102551,1>shrine:70:2138890506,1>defense:70:839812368;2=2>shrine:110:73008595,2>shrine:30:361668975,2>jump:150:2019089872,2>defense:150:1197058811;3=3>jump:150:803225274,3>shrine:150:115915115,3>defense:150:612976730",
            "18|0:jump:110:110:1120079866|0=0>jump:30:1997185329,0>jump:150:1358152924,0>shrine:70:1036949865,0>defense:110:1937104171",
            "19|0:golem:150:150:1443953986|0=0>golem:110:1143755394,0>golem:150:1863889446,0>defense:70:1651897891,0>jump:70:238145070",
            "20|0:shrine:30:70:675693283,1:jump:110:30:320631794,2:defense:150:150:1641479196|0=0>shrine:110:568355735,0>shrine:150:1515702527,0>jump:110:332690372,0>gamble:110:1458744786;1=1>jump:30:1149438545,1>jump:70:2092495587,1>shrine:70:716537538,1>defense:30:1401768063;2=2>defense:150:219062576,2>defense:110:833062254,2>jump:30:141336839,2>golem:110:741105995",
            "21||",
            "22|0:jump:110:30:287338695|0=0>jump:70:1508974344,0>jump:150:1054031210,0>golem:150:198382439,0>peddler:30:383890431",
            "23|0:jump:150:30:1430102454|0=0>jump:150:1961554052,0>jump:110:2052103371,0>peddler:30:1398208727,0>shrine:70:645616913",
            "24|0:shrine:110:70:323381111,1:gamble:110:110:413284889,2:golem:30:110:736185431,3:defense:30:150:2020877975|0=0>shrine:70:673670089,0>shrine:70:49100957,0>defense:150:1002717866,0>jump:70:1426808347;1=1>gamble:150:1966781137,1>gamble:30:25438125,1>shrine:30:891467515,1>defense:110:585266335;2=2>golem:150:1853245575,2>golem:70:1893962583,2>peddler:150:1237747279,2>shrine:70:834019418;3=3>defense:150:422822054,3>defense:110:141541400,3>jump:150:430175251,3>shrine:150:136138502",
        };

        /// <summary>
        /// Names the first differing line in full (CollectionAssert alone reports a character index inside it), then
        /// asserts the whole list so a count change still fails.
        /// </summary>
        private static void AssertGolden(List<string> expected, List<string> actual)
        {
            for (var i = 0; i < Math.Min(expected.Count, actual.Count); i++)
                Assert.AreEqual(expected[i], actual[i], $"golden line {i} differs from origin/master");

            Assert.AreEqual(expected.Count, actual.Count, "golden line count differs from origin/master");
            CollectionAssert.AreEqual(expected, actual);
        }

        [TestMethod]
        public void An_unlured_board_presses_byte_identically_to_origin_master()
        {
            var store = ThreadDungeonStoreTests.LoadShipped();
            AssertGolden(PressGolden, PressFingerprints(store));
        }

        [TestMethod]
        public void Unlured_encounter_picks_and_fallbacks_match_origin_master_dungeon()
        {
            AssertGolden(DungeonPickGolden, PickFingerprints(ThreadDungeonStoreTests.LoadShipped(), dungeon: true));
        }

        [TestMethod]
        public void Unlured_encounter_picks_and_fallbacks_match_origin_master_outdoor()
        {
            AssertGolden(OutdoorPickGolden, PickFingerprints(ThreadDungeonStoreTests.LoadShipped(), dungeon: false));
        }
    }
}
