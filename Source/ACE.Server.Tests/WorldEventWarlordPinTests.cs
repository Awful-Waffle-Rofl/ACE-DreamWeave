using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Command.Handlers;
using ACE.Server.WorldEvents;
using ACE.Server.WorldEvents.Battle;
using ACE.Server.WorldEvents.Defs;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// "/worldevent start --warlords a,b": the flag parse, the pure pin rules (split, resolve, reward fill), the composer's Battle
    /// handling (pinned order, manualOnly allowed, refusals, random), the dry-run lines and the web body check. The golden pins an
    /// UNPINNED Battle composition to values captured from origin/master before this change.
    /// </summary>
    [TestClass]
    public class WorldEventWarlordPinTests
    {
        private static string AxesFolder()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);

            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Content", "events", "axes", "goals.json")))
                dir = dir.Parent;

            Assert.IsNotNull(dir, $"Could not find Content/events/axes/goals.json by walking up from {AppContext.BaseDirectory}");

            return Path.Combine(dir.FullName, "Content", "events", "axes");
        }

        private static WorldEventAxisStore RealStore() => WorldEventAxisStore.Load(AxesFolder());

        private static WorldEventCatalog Catalog(params (string family, int level)[] families)
        {
            var weenies = new List<Weenie>();
            uint wcid = 1002604;

            foreach (var (family, level) in families)
            {
                weenies.Add(new Weenie
                {
                    WeenieClassId = wcid,
                    ClassName = "testcreature" + wcid,
                    WeenieType = WeenieType.Creature,
                    PropertiesBool = new Dictionary<PropertyBool, bool> { [PropertyBool.WorldEventCreature] = true, [PropertyBool.Attackable] = true },
                    PropertiesInt = new Dictionary<PropertyInt, int> { [PropertyInt.Level] = level, [PropertyInt.WorldEventRole] = 0 },
                    PropertiesString = new Dictionary<PropertyString, string> { [PropertyString.WorldEventFamily] = family, [PropertyString.Name] = family + " creature" }
                });
                wcid++;
            }

            return WorldEventCatalogBuilder.Build(weenies, out _);
        }

        private static WorldEventRequest BattleRequest(string goal = "battle", List<string> warlords = null, string reward = null, bool random = false, string[] families = null)
        {
            return new WorldEventRequest
            {
                Random = random,
                SourceId = "battlefield",
                GoalId = goal,
                FamilyIds = families != null && families.Length > 0 ? families.ToList() : new List<string> { "alpha", "bravo" },
                WarlordIds = warlords,
                RewardId = reward,
                AnchorPosition = new Position(0x016C019E, 10f, 10f, 0f, 0f, 0f, 0f, 1f, 0),
                AnchorLabel = "the test anchor",
                Invoker = "test"
            };
        }

        private static readonly WorldEventCatalog Alpha = Catalog(("alpha", 20), ("bravo", 40));

        private static BossDef Named(string id, uint wcid = 1, bool manual = false, string reward = null) =>
            new BossDef { Id = id, Kind = BossKind.Named, NamedWcid = wcid, ManualOnly = manual, RewardId = reward };

        private static Dictionary<string, BossDef> Pool(params BossDef[] bosses) => bosses.ToDictionary(b => b.Id);

        // ---- parse ----

        [TestMethod]
        public void TheFlagParses_TrimmedLowercased_SideAFirst()
        {
            Assert.IsTrue(WorldEventCommands.TryParseStartArgs(
                new[] { "random", "--here", "--warlords", "Sclavus_Claws, gladwick_glumwick" }, out var parsed, out var error), error);

            CollectionAssert.AreEqual(new[] { "sclavus_claws", "gladwick_glumwick" }, parsed.WarlordIds);
        }

        [TestMethod]
        public void NoFlag_LeavesWarlordsNull()
        {
            Assert.IsTrue(WorldEventCommands.TryParseStartArgs(new[] { "--here" }, out var parsed, out _));
            Assert.IsNull(parsed.WarlordIds);
        }

        [TestMethod]
        [DataRow("a")]
        [DataRow("a,b,c")]
        [DataRow("a,")]
        [DataRow(",b")]
        [DataRow("a,a")]
        [DataRow("A,a")]
        public void AnyOtherCount_OrADuplicate_OrABlank_IsRefusedAtParse(string value)
        {
            Assert.IsFalse(WorldEventCommands.TryParseStartArgs(new[] { "--here", "--warlords", value }, out _, out var error));
            StringAssert.StartsWith(error, "--warlords");
        }

        [TestMethod]
        public void AMissingValue_IsRefused()
        {
            Assert.IsFalse(WorldEventCommands.TryParseStartArgs(new[] { "--here", "--warlords" }, out _, out _));
        }

        [TestMethod]
        public void TheUsageNamesTheFlag()
        {
            var usage = typeof(WorldEventCommands).GetField("Usage", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
                ?.GetRawConstantValue() as string;

            StringAssert.Contains(usage, "--warlords");
        }

        // ---- the pure rules ----

        [TestMethod]
        public void Resolve_KeepsTheGivenOrder_AndAllowsManualOnly()
        {
            var pool = Pool(Named("a"), Named("b", manual: true), Named("c"));

            var picks = WorldEventWarlordPin.Resolve(pool, new[] { "b", "a" }, out var error);

            Assert.IsNull(error);
            CollectionAssert.AreEqual(new[] { "b", "a" }, picks.Select(p => p.Id).ToArray());
        }

        [TestMethod]
        public void TheRandomDraw_NeverReturnsAManualOnlyBoss_ButAPinDoes()
        {
            var bosses = new List<BossDef> { Named("a"), Named("b"), Named("m", manual: true) };

            for (var seed = 0; seed < 100; seed++)
            {
                var picks = WorldEventBattleWarlords.Pick(bosses, "x", "y", id => id, new Random(seed));
                CollectionAssert.DoesNotContain(picks.Select(p => p.Id).ToArray(), "m");
            }

            var pinned = WorldEventWarlordPin.Resolve(Pool(bosses.ToArray()), new[] { "m", "a" }, out _);
            Assert.AreEqual("m", pinned[0].Id);
        }

        [TestMethod]
        public void Resolve_RefusesUnknown_NonNamed_AndNoWcid_ListingTheValidIds()
        {
            var pool = Pool(Named("a"), Named("m", manual: true), new BossDef { Id = "champ", Kind = BossKind.FamilyChampion, NamedWcid = 5 },
                Named("nowcid", wcid: 0));

            foreach (var bad in new[] { "ghost", "champ", "nowcid" })
            {
                var picks = WorldEventWarlordPin.Resolve(pool, new[] { "a", bad }, out var error);

                Assert.IsNull(picks, bad);
                StringAssert.Contains(error, $"'{bad}'");
                StringAssert.Contains(error, "valid ids: a, m");
                Assert.IsFalse(error.Contains("champ,"), "only named bosses are listed");
            }
        }

        [TestMethod]
        public void Resolve_RefusesTheSameBossTwice_AndAWrongCount()
        {
            var pool = Pool(Named("a"), Named("b"));

            Assert.IsNull(WorldEventWarlordPin.Resolve(pool, new[] { "a", "a" }, out var error));
            StringAssert.Contains(error, "different");
            Assert.IsNull(WorldEventWarlordPin.Resolve(pool, new[] { "a" }, out error));
            Assert.IsNull(WorldEventWarlordPin.Resolve(pool, null, out error));
        }

        [TestMethod]
        public void FillReward_UsesAnyWarlordsReward_SideAWinsADisagreement_AndSaysSo()
        {
            string Fill(string a, string b, out string note) =>
                WorldEventWarlordPin.FillReward(new[] { Named("a", reward: a), Named("b", reward: b) }, out note);

            Assert.AreEqual("xmas", Fill("xmas", "xmas", out var note));
            Assert.IsNull(note, "same reward on both: nothing to say");

            Assert.AreEqual("xmas", Fill(null, "xmas", out note));
            Assert.IsNull(note);

            Assert.AreEqual("xmas", Fill("xmas", null, out note));
            Assert.IsNull(note);

            Assert.IsNull(Fill(null, null, out note));
            Assert.IsNull(note);

            Assert.AreEqual("one", Fill("one", "two", out note));
            StringAssert.Contains(note, "'one'");
            StringAssert.Contains(note, "'two'");
        }

        // ---- the composer ----

        [TestMethod]
        public void APinnedBattle_ComposesThePinnedWarlordsInOrder_WithTheirReward_ForEverySeed()
        {
            var store = RealStore();

            foreach (var order in new[] { new[] { "sclavus_claws", "gladwick_glumwick" }, new[] { "gladwick_glumwick", "sclavus_claws" } })
            {
                for (var seed = 0; seed < 25; seed++)
                {
                    Assert.IsTrue(WorldEventComposer.TryCompose(store, Alpha, BattleRequest(warlords: order.ToList()), out var c, out var error, new Random(seed)), error);

                    CollectionAssert.AreEqual(order, c.BattleWarlords.Select(b => b.Id).ToArray(), $"seed {seed}");
                    Assert.AreEqual("christmas", c.Reward.Id, "neither --reward nor a default: the warlords' own reward");
                    Assert.IsTrue(c.WarlordsPinned);
                }
            }
        }

        [TestMethod]
        public void AnExplicitReward_BeatsTheWarlordsReward()
        {
            Assert.IsTrue(WorldEventComposer.TryCompose(RealStore(), Alpha,
                BattleRequest(warlords: new List<string> { "sclavus_claws", "gladwick_glumwick" }, reward: "standard"), out var c, out var error, new Random(1)), error);

            Assert.AreEqual("standard", c.Reward.Id);
            Assert.IsNull(c.WarlordRewardNote);
        }

        [TestMethod]
        public void APinThatHasNoReward_KeepsTheOrdinaryDefault()
        {
            var store = RealStore();
            var other = store.Bosses.Values.First(b => b.Kind == BossKind.Named && !b.ManualOnly && string.IsNullOrEmpty(b.RewardId)).Id;

            Assert.IsTrue(WorldEventComposer.TryCompose(store, Alpha,
                BattleRequest(warlords: new List<string> { other, "sclavus_claws" }), out var c, out var error, new Random(1)), error);

            Assert.AreEqual("christmas", c.Reward.Id, "side B's rewardId fills in when side A has none");

            var plain = store.Bosses.Values.Where(b => b.Kind == BossKind.Named && !b.ManualOnly && string.IsNullOrEmpty(b.RewardId)).Select(b => b.Id).Take(2).ToList();

            if (plain.Count == 2)
            {
                Assert.IsTrue(WorldEventComposer.TryCompose(store, Alpha, BattleRequest(warlords: plain), out c, out error, new Random(1)), error);
                Assert.AreEqual(WorldEventComposer.DefaultRewardId, c.Reward.Id);
            }
        }

        [TestMethod]
        public void TheRefusals_AreCleanAndListTheValidIds()
        {
            var store = RealStore();

            bool Refused(List<string> warlords, string goal, out string error) =>
                !WorldEventComposer.TryCompose(store, Alpha, BattleRequest(goal, warlords), out _, out error, new Random(1));

            Assert.IsTrue(Refused(new List<string> { "sclavus_claws", "ghost" }, "battle", out var e1));
            StringAssert.Contains(e1, "'ghost'");
            StringAssert.Contains(e1, "sclavus_claws");

            Assert.IsTrue(Refused(new List<string> { "sclavus_claws", "sclavus_claws" }, "battle", out var e2));
            StringAssert.Contains(e2, "different");

            Assert.IsTrue(Refused(new List<string> { "sclavus_claws" }, "battle", out var e3));
            StringAssert.Contains(e3, "exactly two");

            Assert.IsTrue(Refused(new List<string> { "sclavus_claws", "gladwick_glumwick" }, "kill_count", out var e4));
            StringAssert.Contains(e4, "not a Battle");
        }

        [TestMethod]
        public void ARandomStart_WithAPinnedNonBattleGoal_IsRefused()
        {
            var request = BattleRequest("kill_count", new List<string> { "sclavus_claws", "gladwick_glumwick" }, random: true);
            request.FamilyIds = new List<string>();

            Assert.IsFalse(WorldEventComposer.TryCompose(RealStore(), Alpha, request, out _, out var error, new Random(2)));
            StringAssert.Contains(error, "not a Battle");
        }

        [TestMethod]
        public void ARandomStart_WithNoGoal_ResolvesToABattle_AndKeepsThePin()
        {
            var saved = WorldEventFamilyPairing.FloorLevelSource;
            WorldEventFamilyPairing.FloorLevelSource = () => 50;

            try
            {
                var catalog = Catalog(("lugian", 20), ("drudge", 25));

                for (var seed = 0; seed < 15; seed++)
                {
                    var request = BattleRequest(null, new List<string> { "sclavus_claws", "gladwick_glumwick" }, random: true);
                    request.FamilyIds = new List<string>();

                    Assert.IsTrue(WorldEventComposer.TryCompose(RealStore(), catalog, request, out var c, out var error, new Random(seed)), $"seed {seed}: {error}");
                    Assert.AreEqual(GoalType.Battle, c.Goal.TypeKind);
                    CollectionAssert.AreEqual(new[] { "sclavus_claws", "gladwick_glumwick" }, c.BattleWarlords.Select(b => b.Id).ToArray());
                }
            }
            finally
            {
                WorldEventFamilyPairing.FloorLevelSource = saved;
            }
        }

        [TestMethod]
        public void TheRequestCopyAndAnApplyBossPinsCopy_KeepTheWarlords()
        {
            var request = BattleRequest(warlords: new List<string> { "a", "b" });
            var copy = request.Copy();

            CollectionAssert.AreEqual(new[] { "a", "b" }, copy.WarlordIds);
            Assert.AreNotSame(request.WarlordIds, copy.WarlordIds, "a copy never shares the caller's list");
        }

        // ---- dry run ----

        [TestMethod]
        public void TheDryRun_ShowsPinnedWarlords_AndTheRewardNote_ButNotForAnUnpinnedBattle()
        {
            Assert.IsTrue(WorldEventComposer.TryCompose(RealStore(), Alpha,
                BattleRequest(warlords: new List<string> { "sclavus_claws", "gladwick_glumwick" }), out var pinned, out var error, new Random(1)), error);

            var lines = WorldEventCommands.DryRunLines(string.Empty, pinned).ToList();
            Assert.IsTrue(lines.Any(l => l.Contains("pinned battle warlords A=sclavus_claws") && l.Contains("B=gladwick_glumwick")), string.Join(" | ", lines));

            pinned.WarlordRewardNote = "warlords carry different rewards";
            Assert.IsTrue(WorldEventCommands.DryRunLines(string.Empty, pinned).Any(l => l.Contains("different rewards")));
            Assert.IsFalse(WorldEventCommands.DryRunLines(string.Empty, pinned, null, "standard").Any(l => l.Contains("different rewards")), "an explicit --reward wins, so no note");

            Assert.IsTrue(WorldEventComposer.TryCompose(RealStore(), Alpha, BattleRequest(), out var plain, out error, new Random(1)), error);
            Assert.IsFalse(WorldEventCommands.DryRunLines(string.Empty, plain).Any(l => l.Contains("pinned")));
        }

        // ---- the web body ----

        [TestMethod]
        public void TheWebBody_ValidatesTheSameWay()
        {
            var store = RealStore();

            string Check(List<string> w, string goal = "battle") =>
                WorldEventAdminService.CheckWarlords(new WorldEventStartBody { Warlords = w, GoalId = goal }, store, out _);

            Assert.IsNull(WorldEventAdminService.CheckWarlords(new WorldEventStartBody(), store, out var none));
            Assert.IsNull(none);

            Assert.IsNull(Check(new List<string> { "Sclavus_Claws", "gladwick_glumwick" }));
            WorldEventAdminService.CheckWarlords(new WorldEventStartBody { Warlords = new List<string> { "Sclavus_Claws", "gladwick_glumwick" }, GoalId = "battle" }, store, out var ids);
            CollectionAssert.AreEqual(new[] { "sclavus_claws", "gladwick_glumwick" }, ids);

            StringAssert.Contains(Check(new List<string> { "sclavus_claws" }), "exactly two");
            StringAssert.Contains(Check(new List<string> { "sclavus_claws", "sclavus_claws" }), "different");
            StringAssert.Contains(Check(new List<string> { "sclavus_claws", "ghost" }), "valid ids");
            StringAssert.Contains(Check(new List<string> { "sclavus_claws", "gladwick_glumwick" }, "kill_count"), "not a Battle");
        }

        // ---- request forwarding (the lines that hand the pin to the composer) ----

        [TestMethod]
        public void TheInGameStart_ForwardsEveryParsedFlagIntoTheRequest()
        {
            Assert.IsTrue(WorldEventCommands.TryParseStartArgs(new[]
            {
                "--here", "--source", "battlefield", "--goal", "battle", "--family", "snowman_winter,snow_tusker",
                "--warlords", "sclavus_claws,gladwick_glumwick", "--reward", "christmas",
                "--hazard", "rain", "--element", "frost", "--teaser", "90", "--min-duration", "45", "--dry"
            }, out var parsed, out var error), error);

            var request = WorldEventCommands.BuildStartRequest(parsed, null, null, "the spot", "Admin");

            CollectionAssert.AreEqual(new[] { "sclavus_claws", "gladwick_glumwick" }, request.WarlordIds, "the pin reaches the request");
            Assert.AreEqual("battlefield", request.SourceId);
            Assert.AreEqual("battle", request.GoalId);
            Assert.AreEqual("christmas", request.RewardId);
            CollectionAssert.AreEqual(new[] { "snowman_winter", "snow_tusker" }, request.FamilyIds);
            Assert.AreEqual("Admin", request.Invoker);
            Assert.AreEqual("the spot", request.AnchorLabel);
            Assert.AreEqual("rain", request.Hazard);
            Assert.AreEqual("frost", request.Element);
            Assert.AreEqual(90, request.TeaserLeadSeconds);
            Assert.AreEqual(45, request.MinDurationSeconds);
            Assert.IsTrue(request.DryRun);
            Assert.IsFalse(request.Random);

            Assert.IsTrue(WorldEventCommands.TryParseStartArgs(new[] { "--here" }, out var plain, out _));
            Assert.IsNull(WorldEventCommands.BuildStartRequest(plain, null, null, null, "Admin").WarlordIds, "no flag, no pin");
        }

        [TestMethod]
        public void TheWebStart_ForwardsTheWarlordsIntoTheRequest()
        {
            var body = new WorldEventStartBody
            {
                SourceId = "battlefield",
                GoalId = "battle",
                FamilyIds = new List<string> { "snowman_winter", "snow_tusker" },
                Warlords = new List<string> { "Sclavus_Claws", "gladwick_glumwick" },
                Location = new WorldEventLocationBody { Label = "Zaikhal", RealmId = 0, Cell = 0x8090000C, X = 96, Y = 96, Z = 124, Qw = 1, Qx = 0, Qy = 0, Qz = 0 }
            };

            var refused = WorldEventAdminService.TryBuildRequest(body, RealStore(), id => id == 0, 60, "t", out var request, out _);

            Assert.IsNull(refused, refused?.Reason);
            CollectionAssert.AreEqual(new[] { "sclavus_claws", "gladwick_glumwick" }, request.WarlordIds);

            body.Warlords = null;
            Assert.IsNull(WorldEventAdminService.TryBuildRequest(body, RealStore(), id => id == 0, 60, "t", out request, out _));
            Assert.IsNull(request.WarlordIds);
        }

        [TestMethod]
        public void TheLiveStartReply_CarriesTheRewardConflictNote_UnlessARewardWasGiven()
        {
            Assert.IsTrue(WorldEventComposer.TryCompose(RealStore(), Alpha,
                BattleRequest(warlords: new List<string> { "sclavus_claws", "gladwick_glumwick" }), out var c, out var error, new Random(1)), error);

            c.WarlordRewardNote = "warlords carry different rewards";

            var lines = WorldEventCommands.PinnedWarlordLines(c, null).ToList();
            Assert.AreEqual(2, lines.Count);
            StringAssert.StartsWith(lines[0], "pinned battle warlords");
            Assert.AreEqual("warlords carry different rewards", lines[1]);

            Assert.AreEqual(1, WorldEventCommands.PinnedWarlordLines(c, "standard").Count(), "an explicit --reward drops the note");
        }

        [TestMethod]
        public void TheChristmasBattle_ComposesOnTheRealSnowFamilies()
        {
            var catalog = Catalog(("snowman_winter", 20), ("snow_tusker", 40));
            var request = BattleRequest(warlords: new List<string> { "sclavus_claws", "gladwick_glumwick" }, families: new[] { "snowman_winter", "snow_tusker" });

            Assert.IsTrue(WorldEventComposer.TryCompose(RealStore(), catalog, request, out var c, out var error, new Random(1)), error);

            CollectionAssert.AreEqual(new[] { "snowman_winter", "snow_tusker" }, c.Families.Select(f => f.Id).ToArray());
            CollectionAssert.AreEqual(new[] { "sclavus_claws", "gladwick_glumwick" }, c.BattleWarlords.Select(b => b.Id).ToArray());
            Assert.AreEqual("christmas", c.Reward.Id);
        }

        // ---- golden: the unpinned Battle is exactly what origin/master composed ----

        [TestMethod]
        public void AnUnpinnedBattle_ComposesExactlyWhatOriginMasterDid()
        {
            var store = RealStore();
            var lines = new List<string>();

            for (var seed = 0; seed < 8; seed++)
            {
                var ok = WorldEventComposer.TryCompose(store, Alpha, BattleRequest(), out var c, out var e, new Random(seed));
                lines.Add($"{seed}|{ok}|{(ok ? c.BattleWarlords[0].Id + "," + c.BattleWarlords[1].Id + "|" + c.Reward.Id : e)}");
            }

            // Captured by composing the same eight requests on origin/master (723461c27) before this change. The shipped bosses.json
            // is part of the input: a new named boss that is not manualOnly moves this pool, and the golden is then re-captured.
            Assert.AreEqual("0|True|vessaryn,vhaleth|standard ;; 1|True|blackwing_eclipse,aurex|standard ;; 2|True|vessaryn,ghurrak|standard ;; 3|True|blackwing_eclipse,vessaryn|standard ;; 4|True|vhaleth,violet_wake|standard ;; 5|True|ghurrak,blackwing_eclipse|standard ;; 6|True|vhaleth,red_reaping|standard ;; 7|True|ghurrak,vhaleth|standard", string.Join(" ;; ", lines));
        }
    }
}
