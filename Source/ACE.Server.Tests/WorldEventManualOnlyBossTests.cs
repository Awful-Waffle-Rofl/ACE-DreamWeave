using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Server.WorldEvents;
using ACE.Server.WorldEvents.Battle;
using ACE.Server.WorldEvents.Defs;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// A bosses.json row with manualOnly: true is never drawn by an automatic path, and a boss named explicitly brings its own
    /// minion families (minionFamilyIds) and reward profile (rewardId) unless the request pinned its own. Everything here is a
    /// hand-built fixture - none of it is shipped content - and a store built from it never touches the database.
    ///
    /// The automatic paths are the composer's "--boss auto" pick (the family-bound pool, then the all-named fallback), the
    /// scheduler's rolled composition (a random request: RandomCompositions), and a Battle's warlord draw. Each has a seed sweep
    /// and a positive control: the same boss without manualOnly IS drawn, so a sweep that finds nothing means the filter, not a
    /// pool the boss could never have been in.
    /// </summary>
    [TestClass]
    public class WorldEventManualOnlyBossTests
    {
        private const int Seeds = 200;

        // ---- fixture ----

        private const string Sources = @"{ ""sources"": [ {
            ""id"": ""ambush"", ""displayName"": ""Ambush"", ""geometry"": ""edges"",
            ""geometryRadius"": 45.0, ""geometryPoints"": 4, ""waveIntervalSeconds"": 40.0,
            ""maxAlive"": 20, ""waveCount"": { ""base"": 3, ""perParticipant"": 1.5, ""cap"": 16 },
            ""rewardRadius"": 60.0, ""compatibleGoals"": [ ""kill_count"", ""kill_boss"" ],
            ""startFlavour"": ""x near {anchor}"", ""waveFlavour"": ""y"" } ] }";

        private const string Families =
            @"{ ""families"": [ { ""id"": ""olthoi"", ""displayName"": ""Olthoi"" }, { ""id"": ""tusker"", ""displayName"": ""Tuskers"" }, " +
            @"{ ""id"": ""frostbound"", ""displayName"": ""the Frostbound"" }, { ""id"": ""snowmen"", ""displayName"": ""the Snowmen"" }, " +
            @"{ ""id"": ""lonely"", ""displayName"": ""Lonely"" } ] }";

        private const string Goals = @"{ ""goals"": [
            { ""id"": ""kill_count"", ""displayName"": ""Kill Count"", ""type"": ""KillCount"",
              ""count"": { ""base"": 20, ""perParticipant"": 6, ""cap"": 150 }, ""holdSeconds"": 0,
              ""mvpRule"": ""mostKills"", ""progressTemplate"": ""{killed} of {target} slain."" },
            { ""id"": ""kill_boss"", ""displayName"": ""Slay the Champion"", ""type"": ""KillBoss"",
              ""holdSeconds"": 0, ""mvpRule"": ""killingBlowAndTopDamage"",
              ""progressTemplate"": ""The champion still stands."" } ] }";

        private const string Rewards = @"{ ""rewards"": [
            { ""id"": ""standard"", ""displayName"": ""Hammer Crate"", ""successCrateWcid"": 1002600, ""consolationCrateWcid"": 1002601,
              ""cacheWcid"": 1002602, ""participantsPerCache"": 8, ""claimWindowSeconds"": 300 },
            { ""id"": ""xmas"", ""displayName"": ""Present"", ""successCrateWcid"": 1002700, ""consolationCrateWcid"": 1002701,
              ""cacheWcid"": 1002702, ""participantsPerCache"": 8, ""claimWindowSeconds"": 300 } ] }";

        /// <summary>
        /// xmas_boss is bound to olthoi (so the family-bound pool for an olthoi run contains it when it is eligible) and brings two
        /// minion families and the xmas reward. The other three give the pools something to draw instead.
        /// </summary>
        private static string Bosses(bool manualOnly) =>
            @"{ ""bosses"": [ " +
            @"{ ""id"": ""xmas_boss"", ""displayName"": ""Xmas Boss"", ""wcid"": 1002701, ""familyId"": ""olthoi"", ""manualOnly"": " + (manualOnly ? "true" : "false") +
            @", ""minionFamilyIds"": [ ""frostbound"", ""snowmen"" ], ""rewardId"": ""xmas"" }, " +
            @"{ ""id"": ""olthoi_boss"", ""displayName"": ""Olthoi Boss"", ""wcid"": 1002702, ""familyId"": ""olthoi"" }, " +
            @"{ ""id"": ""tusker_boss"", ""displayName"": ""Tusker Boss"", ""wcid"": 1002703, ""familyId"": ""tusker"" }, " +
            @"{ ""id"": ""free_boss"", ""displayName"": ""Free Boss"", ""wcid"": 1002704, ""familyId"": """" } ] }";

        private static WorldEventAxisStore Store(bool manualOnly = true, string bosses = null) =>
            WorldEventAxisStore.Parse(Sources, Families, Goals, Rewards, null, bosses ?? Bosses(manualOnly));

        private static WorldEventCatalog Catalog()
        {
            FamilyMember Member(uint wcid, int level) => new FamilyMember { Wcid = wcid, Name = "M" + wcid, Level = level, Role = 0 };

            var families = new Dictionary<string, IReadOnlyList<FamilyMember>>
            {
                ["olthoi"] = new List<FamilyMember> { Member(9001, 20) },
                ["tusker"] = new List<FamilyMember> { Member(9002, 30) },
                ["frostbound"] = new List<FamilyMember> { Member(9003, 40) },
                ["snowmen"] = new List<FamilyMember> { Member(9004, 50) },
                ["lonely"] = new List<FamilyMember> { Member(9005, 60) }
            };

            return new WorldEventCatalog(families, new List<string>());
        }

        private static WorldEventRequest Request(string goal = "kill_boss", string boss = null, string reward = null, string[] families = null)
        {
            return new WorldEventRequest
            {
                SourceId = "ambush",
                FamilyIds = (families ?? new string[0]).ToList(),
                GoalId = goal,
                BossId = boss,
                RewardId = reward,
                AnchorPosition = new ACE.Entity.Position(0x016C019E, 10f, 10f, 0f, 0f, 0f, 0f, 1f, 0),
                AnchorLabel = "the test anchor",
                Invoker = "test"
            };
        }

        private static WorldEventComposition Compose(WorldEventAxisStore store, WorldEventRequest request, int seed = 0)
        {
            Assert.IsTrue(WorldEventComposer.TryCompose(store, Catalog(), request, out var composition, out var error, new Random(seed)), error);
            return composition;
        }

        private static HashSet<string> BossesPicked(WorldEventAxisStore store, Func<WorldEventRequest> request)
        {
            var picked = new HashSet<string>();

            for (var seed = 0; seed < Seeds; seed++)
                picked.Add(Compose(store, request(), seed).Boss.Id);

            return picked;
        }

        [TestMethod]
        public void TheFixtureLoadsClean()
        {
            var store = Store();

            CollectionAssert.AreEqual(Array.Empty<string>(), store.Diagnostics.ToArray());

            var boss = store.Bosses["xmas_boss"];

            Assert.IsTrue(boss.ManualOnly);
            CollectionAssert.AreEqual(new[] { "frostbound", "snowmen" }, boss.MinionFamilyIds.ToArray());
            Assert.AreEqual("xmas", boss.RewardId);
            Assert.IsFalse(store.Bosses["olthoi_boss"].ManualOnly, "a row that omits manualOnly keeps the default");
        }

        // ---- automatic pools ----

        [TestMethod]
        public void AutoPick_FamilyBoundPool_NeverDrawsAManualOnlyBoss_AndDrawsItWhenNot()
        {
            // olthoi has two bound bosses (xmas_boss, olthoi_boss), so the bound pool is the pool.
            var manual = BossesPicked(Store(manualOnly: true), () => Request(boss: "auto", families: new[] { "olthoi" }));
            CollectionAssert.AreEqual(new[] { "olthoi_boss" }, manual.ToArray(), "only the non-manual bound boss is ever drawn");

            var control = BossesPicked(Store(manualOnly: false), () => Request(boss: "auto", families: new[] { "olthoi" }));
            CollectionAssert.AreEquivalent(new[] { "olthoi_boss", "xmas_boss" }, control.ToArray(), "positive control: without manualOnly it is drawn");
        }

        [TestMethod]
        public void AutoPick_AllNamedFallbackPool_NeverDrawsAManualOnlyBoss_AndDrawsItWhenNot()
        {
            // "lonely" has no bound boss, so auto falls back to every named boss.
            var manual = BossesPicked(Store(manualOnly: true), () => Request(boss: "auto", families: new[] { "lonely" }));
            CollectionAssert.AreEquivalent(new[] { "olthoi_boss", "tusker_boss", "free_boss" }, manual.ToArray());

            var control = BossesPicked(Store(manualOnly: false), () => Request(boss: "auto", families: new[] { "lonely" }));
            CollectionAssert.AreEquivalent(new[] { "olthoi_boss", "tusker_boss", "free_boss", "xmas_boss" }, control.ToArray(), "positive control");
        }

        [TestMethod]
        public void AutoPick_WhenEveryNamedBossIsManualOnly_RefusesWithTheManualOnlyReason()
        {
            const string onlyManual = @"{ ""bosses"": [ { ""id"": ""xmas_boss"", ""displayName"": ""Xmas Boss"", ""wcid"": 1002701, ""manualOnly"": true } ] }";

            Assert.IsFalse(WorldEventComposer.TryCompose(Store(bosses: onlyManual), Catalog(), Request(boss: "auto", families: new[] { "lonely" }),
                out _, out var error, new Random(1)));
            StringAssert.Contains(error, "not manualOnly");

            // and the original wording is untouched when the file has no named boss at all
            Assert.IsFalse(WorldEventComposer.TryCompose(Store(bosses: @"{ ""bosses"": [] }"), Catalog(), Request(boss: "auto", families: new[] { "lonely" }),
                out _, out error, new Random(1)));
            Assert.AreEqual("boss 'auto' needs at least one named boss in bosses.json", error);
        }

        [TestMethod]
        public void RandomComposition_TheSchedulersPath_NeverRollsAManualOnlyBoss_AndDoesWhenNot()
        {
            // The scheduler hands RandomCompositions a Random request with no boss, goal or reward pinned; a kill_boss draw there
            // is "auto". Pinning kill_boss makes every seed take that branch, which is what lets the control see the boss at all.
            Func<WorldEventRequest> random = () =>
            {
                var request = Request(goal: "kill_boss", boss: null);
                request.Random = true;
                return request;
            };

            var manual = BossesPicked(Store(manualOnly: true), random);
            CollectionAssert.DoesNotContain(manual.ToArray(), "xmas_boss");
            Assert.IsTrue(manual.Count > 1, "the sweep did draw named bosses: " + string.Join(",", manual));

            var control = BossesPicked(Store(manualOnly: false), random);
            CollectionAssert.Contains(control.ToArray(), "xmas_boss", "positive control: the same sweep draws it without manualOnly");
        }

        [TestMethod]
        public void RandomComposition_FullyUnpinned_NeverEndsWithAManualOnlyBoss()
        {
            var picked = new HashSet<string>();

            for (var seed = 0; seed < Seeds; seed++)
            {
                var request = new WorldEventRequest
                {
                    Random = true,
                    AnchorPosition = new ACE.Entity.Position(0x016C019E, 10f, 10f, 0f, 0f, 0f, 0f, 1f, 0),
                    AnchorLabel = "the test anchor",
                    Invoker = "test"
                };

                Assert.IsTrue(WorldEventComposer.TryCompose(Store(), Catalog(), request, out var composition, out var error, new Random(seed)), error);
                picked.Add(composition.Boss.Id);
            }

            CollectionAssert.DoesNotContain(picked.ToArray(), "xmas_boss");
            Assert.IsTrue(picked.Any(id => id != "none" && id != "family_champion"), "the sweep reached a named boss: " + string.Join(",", picked));
        }

        [TestMethod]
        public void BattleWarlords_NeverIncludeAManualOnlyBoss_AndDoWhenNot()
        {
            List<BossDef> Pool(bool manual) => new List<BossDef>
            {
                new BossDef { Id = "a", Kind = BossKind.Named, NamedWcid = 11, FamilyId = "f1" },
                new BossDef { Id = "b", Kind = BossKind.Named, NamedWcid = 12, FamilyId = "f2" },
                new BossDef { Id = "c", Kind = BossKind.Named, NamedWcid = 13, FamilyId = "f3" },
                new BossDef { Id = "xmas", Kind = BossKind.Named, NamedWcid = 14, FamilyId = "f4", ManualOnly = manual },
            };

            var withFilter = new HashSet<string>();
            var control = new HashSet<string>();

            for (var seed = 0; seed < Seeds; seed++)
            {
                foreach (var boss in WorldEventBattleWarlords.Pick(Pool(true), "k1", "k2", id => id, new Random(seed)))
                    withFilter.Add(boss.Id);

                foreach (var boss in WorldEventBattleWarlords.Pick(Pool(false), "k1", "k2", id => id, new Random(seed)))
                    control.Add(boss.Id);
            }

            CollectionAssert.AreEquivalent(new[] { "a", "b", "c" }, withFilter.ToArray());
            CollectionAssert.Contains(control.ToArray(), "xmas", "positive control");
        }

        [TestMethod]
        public void BattleWarlords_WithOnlyOneEligibleBossBesidesAManualOne_HaveTooFewToPick()
        {
            var pool = new List<BossDef>
            {
                new BossDef { Id = "a", Kind = BossKind.Named, NamedWcid = 11 },
                new BossDef { Id = "xmas", Kind = BossKind.Named, NamedWcid = 14, ManualOnly = true },
            };

            Assert.IsNull(WorldEventBattleWarlords.Pick(pool, "k1", "k2", id => id, new Random(1)));

            pool[1].ManualOnly = false;
            Assert.IsNotNull(WorldEventBattleWarlords.Pick(pool, "k1", "k2", id => id, new Random(1)));
        }

        [TestMethod]
        public void HoldFinaleBossSizing_LeavesAManualOnlyBossOutOfTheRotationsMedianHeight()
        {
            // The size measurement reads the weenie cache (world database), so it cannot run here; pin the skip in the loop that feeds the median.
            var src = ThreadDungeons.PooledLootSourceText.Read("Source/ACE.Server/WorldEvents/Hold/WorldEventHoldFinaleBoss.cs");

            StringAssert.Matches(src, new System.Text.RegularExpressions.Regex(@"boss\.NamedWcid == 0 \|\| boss\.ManualOnly\)\s*continue;"));
        }

        // ---- explicit start ----

        [TestMethod]
        public void ExplicitBoss_WithNoFamilyOrReward_ComposesWithItsMinionsAndItsReward()
        {
            var composition = Compose(Store(), Request(boss: "xmas_boss"));

            Assert.AreEqual("xmas_boss", composition.Boss.Id, "a manualOnly boss starts when it is named");
            CollectionAssert.AreEqual(new[] { "frostbound", "snowmen" }, composition.Families.Select(f => f.Id).ToArray());
            Assert.AreEqual("xmas", composition.Reward.Id);
        }

        [TestMethod]
        public void ExplicitBoss_AnAdminFamilyFlagWins_TheBossStillFillsTheReward()
        {
            var composition = Compose(Store(), Request(boss: "xmas_boss", families: new[] { "tusker" }));

            CollectionAssert.AreEqual(new[] { "tusker" }, composition.Families.Select(f => f.Id).ToArray());
            Assert.AreEqual("xmas", composition.Reward.Id);
        }

        [TestMethod]
        public void ExplicitBoss_AnAdminRewardFlagWins_TheBossStillFillsTheFamilies()
        {
            var composition = Compose(Store(), Request(boss: "xmas_boss", reward: "standard"));

            Assert.AreEqual("standard", composition.Reward.Id);
            CollectionAssert.AreEqual(new[] { "frostbound", "snowmen" }, composition.Families.Select(f => f.Id).ToArray());
        }

        [TestMethod]
        public void ExplicitBoss_BothAdminFlagsWin()
        {
            var composition = Compose(Store(), Request(boss: "xmas_boss", reward: "standard", families: new[] { "olthoi" }));

            Assert.AreEqual("standard", composition.Reward.Id);
            CollectionAssert.AreEqual(new[] { "olthoi" }, composition.Families.Select(f => f.Id).ToArray());
        }

        [TestMethod]
        public void ExplicitBoss_IdIsReadCaseAndSpaceInsensitively()
        {
            var composition = Compose(Store(), Request(boss: "  XMAS_Boss "));

            Assert.AreEqual("xmas", composition.Reward.Id);
        }

        [TestMethod]
        public void ExplicitBoss_ThatIsNotManualOnly_StillBringsItsMinionsAndReward()
        {
            // the fill is a property of naming a boss, not of manualOnly
            var composition = Compose(Store(manualOnly: false), Request(boss: "xmas_boss"));

            CollectionAssert.AreEqual(new[] { "frostbound", "snowmen" }, composition.Families.Select(f => f.Id).ToArray());
            Assert.AreEqual("xmas", composition.Reward.Id);
        }

        [TestMethod]
        public void ExplicitBoss_OnARandomRequest_PinsItsMinionsInsteadOfRollingAPair_AndFillsTheReward()
        {
            for (var seed = 0; seed < 50; seed++)
            {
                var request = Request(goal: "kill_boss", boss: "xmas_boss");
                request.Random = true;

                var composition = Compose(Store(), request, seed);

                Assert.AreEqual("xmas_boss", composition.Boss.Id, $"seed {seed}");
                CollectionAssert.AreEqual(new[] { "frostbound", "snowmen" }, composition.Families.Select(f => f.Id).ToArray(), $"seed {seed}");
                Assert.AreEqual("xmas", composition.Reward.Id, $"seed {seed}");
            }
        }

        [TestMethod]
        public void NamingNoBoss_OrAnAutoBoss_FillsNothing()
        {
            // "auto" can resolve to xmas_boss in the control store, but a boss the composer picked never rewrites the request
            var auto = Compose(Store(manualOnly: false), Request(boss: "auto", families: new[] { "olthoi" }), seed: 0);

            Assert.AreEqual("standard", auto.Reward.Id);
            CollectionAssert.AreEqual(new[] { "olthoi" }, auto.Families.Select(f => f.Id).ToArray());

            Assert.IsFalse(WorldEventComposer.TryCompose(Store(), Catalog(), Request(boss: null, goal: "kill_count"), out _, out var error, new Random(1)));
            Assert.AreEqual("missing --family", error);
        }

        [TestMethod]
        public void ApplyBossPins_NeverWritesTheCallersRequest()
        {
            var request = Request(boss: "xmas_boss");

            var pinned = WorldEventComposer.ApplyBossPins(Store(), request);

            Assert.AreNotSame(request, pinned);
            Assert.AreEqual(0, request.FamilyIds.Count);
            Assert.IsNull(request.RewardId);
            Assert.AreEqual(2, pinned.FamilyIds.Count);
            Assert.AreEqual("xmas", pinned.RewardId);
            Assert.AreEqual(request.AnchorLabel, pinned.AnchorLabel, "every other field rides along");

            var nothingToFill = Request(boss: "olthoi_boss", reward: "standard", families: new[] { "olthoi" });
            Assert.AreSame(nothingToFill, WorldEventComposer.ApplyBossPins(Store(), nothingToFill));
        }

        // ---- store validation ----

        private static string OneBoss(string extra) =>
            @"{ ""bosses"": [ { ""id"": ""b"", ""displayName"": ""B"", ""wcid"": 1002705" + extra + @" } ] }";

        [TestMethod]
        public void Store_AMinionFamilyOnlyTheCatalogKnows_KeepsTheBoss_AndTheComposerAgrees()
        {
            // The store cannot see the weenie catalog, so it cannot call a family unknown; the composer's own lookup decides, at start.
            var store = Store(bosses: OneBoss(@", ""minionFamilyIds"": [ ""catalog_only"" ]"));

            Assert.IsTrue(store.Bosses.ContainsKey("b"), string.Join("|", store.Diagnostics));

            var request = Request(boss: "b");

            // not in families.json and not in the catalog: the composer refuses with its own "unknown family"
            Assert.IsFalse(WorldEventComposer.TryCompose(store, Catalog(), request, out _, out var error));
            StringAssert.Contains(error, "unknown family 'catalog_only'");
            Assert.IsFalse(WorldEventComposer.FamilyKnown(store, Catalog(), "catalog_only"));

            // in the catalog only (no families.json row): the composer accepts it, and so does the shared predicate
            var withCatalogFamily = new WorldEventCatalog(new Dictionary<string, IReadOnlyList<FamilyMember>>
            {
                ["catalog_only"] = new List<FamilyMember> { new FamilyMember { Wcid = 9100, Name = "M", Level = 10, Role = 0 } }
            }, new List<string>());

            Assert.IsTrue(WorldEventComposer.FamilyKnown(store, withCatalogFamily, "catalog_only"));
            Assert.IsTrue(WorldEventComposer.TryCompose(store, withCatalogFamily, request, out var composition, out error), error);
            CollectionAssert.AreEqual(new[] { "catalog_only" }, composition.Families.Select(f => f.Id).ToArray());

            // and a family in families.json only is known too
            Assert.IsTrue(WorldEventComposer.FamilyKnown(store, null, "frostbound"));
        }

        [TestMethod]
        public void Store_UnknownRewardId_DropsTheBossWithADiagnostic()
        {
            var store = Store(bosses: OneBoss(@", ""rewardId"": ""no_such_reward"""));

            Assert.IsFalse(store.Bosses.ContainsKey("b"));
            Assert.IsTrue(store.Diagnostics.Any(d => d.Contains("'b'") && d.Contains("no_such_reward") && d.Contains("may itself have been dropped")), string.Join("|", store.Diagnostics));
        }

        [TestMethod]
        public void Store_ARewardDroppedForABadBonusGroup_TakesItsBossWithIt_AndBothDiagnosticsSayWhy()
        {
            const string rewards = @"{ ""rewards"": [
                { ""id"": ""standard"", ""displayName"": ""S"", ""successCrateWcid"": 1, ""consolationCrateWcid"": 2, ""cacheWcid"": 3, ""participantsPerCache"": 8, ""claimWindowSeconds"": 300 },
                { ""id"": ""xmas"", ""displayName"": ""X"", ""successCrateWcid"": 1, ""consolationCrateWcid"": 2, ""cacheWcid"": 3, ""participantsPerCache"": 8, ""claimWindowSeconds"": 300,
                  ""bonusPickGroups"": [ { ""name"": ""wearable"", ""entries"": [ { ""wcid"": 0, ""qty"": 1, ""weight"": 1, ""scale"": ""stack"" } ] } ] } ] }";

            var store = WorldEventAxisStore.Parse(Sources, Families, Goals, rewards, null, OneBoss(@", ""rewardId"": ""xmas"""));

            Assert.IsFalse(store.Rewards.ContainsKey("xmas"));
            Assert.IsFalse(store.Bosses.ContainsKey("b"));
            Assert.IsTrue(store.Diagnostics.Any(d => d.Contains("reward 'xmas'") && d.Contains("profile dropped")), string.Join("|", store.Diagnostics));
            Assert.IsTrue(store.Diagnostics.Any(d => d.Contains("boss 'b'") && d.Contains("may itself have been dropped") && d.Contains("'xmas'")), string.Join("|", store.Diagnostics));
        }

        [TestMethod]
        public void Store_ThreeMinionFamilies_OrADuplicate_OrABlank_DropTheBoss()
        {
            foreach (var list in new[]
            {
                @"[ ""olthoi"", ""tusker"", ""frostbound"" ]",
                @"[ ""olthoi"", ""olthoi"" ]",
                @"[ ""olthoi"", """" ]",
                @"[ ""Not A Valid Id"" ]"
            })
            {
                var store = Store(bosses: OneBoss(@", ""minionFamilyIds"": " + list));

                Assert.IsFalse(store.Bosses.ContainsKey("b"), list);
                Assert.IsTrue(store.Diagnostics.Any(d => d.Contains("'b'") && d.Contains("minionFamilyIds")), list + ": " + string.Join("|", store.Diagnostics));
            }
        }

        [TestMethod]
        public void Store_ValidLinks_AreKept_AndNormalised()
        {
            var store = Store(bosses: OneBoss(@", ""minionFamilyIds"": [ "" Olthoi "" ], ""rewardId"": ""XMAS"""));

            CollectionAssert.AreEqual(Array.Empty<string>(), store.Diagnostics.ToArray());
            CollectionAssert.AreEqual(new[] { "olthoi" }, store.Bosses["b"].MinionFamilyIds.ToArray());
            Assert.AreEqual("xmas", store.Bosses["b"].RewardId);
        }

        [TestMethod]
        public void Store_ABossWithNoLinks_IsUnchanged()
        {
            var store = Store(bosses: OneBoss(string.Empty));

            Assert.IsTrue(store.Bosses.ContainsKey("b"));
            Assert.IsFalse(store.Bosses["b"].ManualOnly);
            Assert.AreEqual(0, store.Bosses["b"].MinionFamilyIds.Count);
            Assert.IsNull(store.Bosses["b"].RewardId);
        }

        [TestMethod]
        public void ListLine_ShowsThePins_AndAnOrdinaryBossLineIsUnchanged()
        {
            var store = Store();

            Assert.AreEqual(" [manualOnly, minions=frostbound+snowmen, reward=xmas]",
                ACE.Server.Command.Handlers.WorldEventCommands.DescribeBossPins(store.Bosses["xmas_boss"]));
            Assert.AreEqual(string.Empty, ACE.Server.Command.Handlers.WorldEventCommands.DescribeBossPins(store.Bosses["olthoi_boss"]));
        }
    }
}
