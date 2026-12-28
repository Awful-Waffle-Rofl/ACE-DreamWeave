using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.WorldEvents;
using ACE.Server.WorldEvents.Battle;
using ACE.Server.WorldEvents.Defs;
using ACE.Server.WorldEvents.Objectives;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Battle World Event P4: the shipped content (the real Content/events/axes folder), the loader's validation of a Battle goal, the
    /// composer's two-army rules (pairing floor, family count, no boss), and the factory and start-spot wiring. Files only; the family floor
    /// goes through its test seam, restored in a finally.
    /// </summary>
    [TestClass]
    public class WorldEventBattleContentTests
    {
        private const string GoalId = "battle";
        private const string SourceId = "battlefield";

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

        private static WorldEventRequest Request(bool random, params string[] families)
        {
            var request = new WorldEventRequest
            {
                Random = random,
                SourceId = SourceId,
                GoalId = GoalId,
                AnchorPosition = new Position(0x016C019E, 10f, 10f, 0f, 0f, 0f, 0f, 1f, 0),
                AnchorLabel = "the test anchor",
                Invoker = "test"
            };

            request.FamilyIds = families.ToList();

            return request;
        }

        private static void WithFloor(int floor, Action body)
        {
            var saved = WorldEventFamilyPairing.FloorLevelSource;
            WorldEventFamilyPairing.FloorLevelSource = () => floor;

            try
            {
                body();
            }
            finally
            {
                WorldEventFamilyPairing.FloorLevelSource = saved;
            }
        }

        // ---- the shipped content ----------------------------------------------------------------------------------------

        [TestMethod]
        public void TheBattleGoal_LoadsCleanly_WithTheExactPlayerLines()
        {
            var store = RealStore();

            var mine = store.Diagnostics.Where(d => d.Contains("battle", StringComparison.OrdinalIgnoreCase)).ToList();
            Assert.AreEqual(0, mine.Count, "battle raised load diagnostics: " + string.Join(" | ", mine));

            Assert.IsTrue(store.Goals.TryGetValue(GoalId, out var goal), "goals.json did not yield battle (rejected at load?)");
            Assert.AreEqual(GoalType.Battle, goal.TypeKind);
            Assert.AreEqual(1.0, goal.RandomWeight, 1e-9, "the Battle rolls with the default weight, like every other option");
            Assert.AreEqual("Both warlords have fallen near {anchor}.", goal.SuccessTemplate);
            Assert.AreEqual("The warlords withdraw through their portals. The battle is lost.", goal.FailTemplate);
            Assert.AreEqual("The warlords step through. They settle their own feud first.", goal.Battle.BossesArriveLine);
            Assert.AreEqual("The warlords turn on everyone else.", goal.Battle.DuelEndLine);
            Assert.AreEqual(0.5, goal.Battle.WarlordKillShare, 1e-9, "the shipped kill share");
        }

        [TestMethod]
        public void TheBattlefieldSource_IsAnOrdinaryRandomOption()
        {
            var store = RealStore();

            Assert.IsTrue(store.Sources.TryGetValue(SourceId, out var source));
            CollectionAssert.AreEqual(new[] { GoalId }, source.CompatibleGoals.ToArray());
            Assert.IsTrue(source.InGameRandom, "the in-game random roll may pick it");
            Assert.IsTrue(source.WebStartable, "the web Admin panel offers it");
            Assert.AreEqual(1.0, source.RandomWeight, 1e-9, "the default weight: same likelihood as every other option");
            Assert.IsNull(source.RandomGroup, "an ungrouped source is its own bucket");
            Assert.AreEqual("Two warbands have torn portals open near {anchor}. Neither side will spare you.", source.StartFlavour);

            var listing = store.Sources.Values.Where(s => s.CompatibleGoals != null && s.CompatibleGoals.Contains(GoalId)).Select(s => s.Id).ToList();
            CollectionAssert.AreEqual(new[] { SourceId }, listing, "no other source offers the Battle");
        }

        [TestMethod]
        public void AnUnrestrictedRandomRoll_CanLandOnTheBattle()
        {
            var store = RealStore();
            var request = new WorldEventRequest { Random = true, Invoker = "test" };

            var pairs = WorldEventComposer.RandomCandidatePairs(store, request, null, null);

            Assert.IsTrue(pairs.Any(p => p.goalId == GoalId && p.sourceId == SourceId), "an unpinned in-game roll crosses the Battle");
        }

        [TestMethod]
        public void TheShippedTimers_RunLengthEqualsThePhaseTotal_WithNoMargin()
        {
            var goal = RealStore().Goals[GoalId];
            var def = goal.Battle;

            // 2026-12-10 owner request: 12 minutes in all, the warlords at 6.
            Assert.AreEqual(360, def.WavePhaseSeconds);
            Assert.AreEqual(30, def.DuelSeconds);
            Assert.AreEqual(330, def.BossPhaseSeconds);
            Assert.AreEqual(720, def.TotalSeconds);
            Assert.AreEqual(720, goal.MaxDurationSeconds, "the run's ceiling is the 12 minutes");
            Assert.AreEqual(75.0, def.ArmyAwarenessRange, 1e-9, "reaches the far army across the ~54-70 m between the portals");
            Assert.AreEqual(10.0, def.ArmyFirstSeconds, 1e-9);
            Assert.AreEqual(0.5, def.BossPhaseWaveRateMultiplier, 1e-9);
            // The rule (owner request 2026-12-10: 12 minutes in all): the engine ceiling IS the phase total. The warlords are placed one
            // tick after the wave phase and the duel starts a tick after that, so the boss phase runs a few seconds short of its 330 and
            // the engine's timeout ends the run first; the outcome and its fail text are the same either way. Validate only demands >=.
            Assert.AreEqual(def.TotalSeconds, goal.MaxDurationSeconds, "the engine ceiling equals wave + duel + boss phase: 12 minutes, no margin");
            Assert.AreEqual(8, def.MaxAlivePerSide.Base);
            Assert.AreEqual(2.0, def.MaxAlivePerSide.PerParticipant, 1e-9);
            Assert.AreEqual(20, def.MaxAlivePerSide.Cap);
            Assert.IsNull(BattleDef.Validate(def, goal.MaxDurationSeconds));
        }

        [TestMethod]
        public void ThePortalColours_AreTwoDistinctSkyRiftWcids()
        {
            var portals = RealStore().Goals[GoalId].Battle.Portals;

            Assert.AreNotEqual(portals.SideAWcid, portals.SideBWcid);

            foreach (var wcid in new[] { portals.SideAWcid, portals.SideBWcid })
                Assert.IsTrue(wcid >= 1002642 && wcid <= 1002649, $"{wcid} is a Sky Rift decor wcid (1002642-1002649)");

            Assert.AreNotEqual(1002648u, portals.SideAWcid, "White is retired from lineups");
            Assert.AreNotEqual(1002648u, portals.SideBWcid, "White is retired from lineups");
        }

        // ---- the loader -------------------------------------------------------------------------------------------------

        [TestMethod]
        public void TheLoader_DropsABattleWhoseRunLengthCannotReachTheBossPhaseEnd()
        {
            var dir = Path.Combine(Path.GetTempPath(), "battle-axes-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);

            try
            {
                foreach (var file in Directory.GetFiles(AxesFolder()))
                    File.Copy(file, Path.Combine(dir, Path.GetFileName(file)));

                CopyDirectory(Path.Combine(AxesFolder(), "species"), Path.Combine(dir, "species"));

                var goals = Path.Combine(dir, "goals.json");
                var text = File.ReadAllText(goals);
                Assert.IsTrue(text.Contains("\"maxDurationSeconds\": 720"), "fixture: the shipped value is where this test expects it");
                File.WriteAllText(goals, text.Replace("\"maxDurationSeconds\": 720", "\"maxDurationSeconds\": 700"));

                var store = WorldEventAxisStore.Load(dir);

                Assert.IsFalse(store.Goals.ContainsKey(GoalId), "a Battle whose ceiling is below its own phases is dropped");
                Assert.IsTrue(store.Diagnostics.Any(d => d.Contains("'battle'") && d.Contains("maxDurationSeconds")), string.Join(" | ", store.Diagnostics));
                Assert.IsTrue(store.Goals.ContainsKey("defend_envoys"), "the other goals are untouched");
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }

        [TestMethod]
        public void ABattle_IsRefusedWhenTheStoreHasFewerThanTwoNamedBosses_AndComposesWithTwo()
        {
            string Compose(int keep)
            {
                var dir = Path.Combine(Path.GetTempPath(), "battle-axes-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(dir);

                try
                {
                    foreach (var file in Directory.GetFiles(AxesFolder()))
                        File.Copy(file, Path.Combine(dir, Path.GetFileName(file)));

                    CopyDirectory(Path.Combine(AxesFolder(), "species"), Path.Combine(dir, "species"));

                    var path = Path.Combine(dir, "bosses.json");
                    var root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path));
                    var bosses = root["bosses"].AsArray();

                    while (bosses.Count > keep)
                        bosses.RemoveAt(bosses.Count - 1);

                    File.WriteAllText(path, root.ToJsonString());

                    var store = WorldEventAxisStore.Load(dir);
                    var catalog = Catalog(("alpha", 20), ("bravo", 40));

                    return WorldEventComposer.TryCompose(store, catalog, Request(false, "alpha", "bravo"), out var composition, out var error, new Random(1))
                        ? "ok:" + string.Join(",", composition.BattleWarlords.Select(b => b.Id))
                        : "error:" + error;
                }
                finally
                {
                    Directory.Delete(dir, true);
                }
            }

            var one = Compose(1);
            StringAssert.StartsWith(one, "error:");
            StringAssert.Contains(one, "at least two named bosses");

            var two = Compose(2);
            StringAssert.StartsWith(two, "ok:", two);
            Assert.AreEqual(2, two.Substring(3).Split(',').Distinct().Count());
        }

        private static void CopyDirectory(string from, string to)
        {
            if (!Directory.Exists(from))
                return;

            Directory.CreateDirectory(to);

            foreach (var file in Directory.GetFiles(from))
                File.Copy(file, Path.Combine(to, Path.GetFileName(file)));

            foreach (var sub in Directory.GetDirectories(from))
                CopyDirectory(sub, Path.Combine(to, Path.GetFileName(sub)));
        }

        private static BattleDef Good() => RealStore().Goals[GoalId].Battle;

        [TestMethod]
        public void Validate_RefusesEachBrokenField()
        {
            Assert.IsNull(BattleDef.Validate(Good(), 720));

            var cases = new List<(string what, Action<BattleDef> break_, int duration)>
            {
                ("no block", d => { }, 720),
                ("radius", d => d.Radius = 5, 720),
                ("phase", d => d.DuelSeconds = 0, 720),
                ("rate zero", d => d.BossPhaseWaveRateMultiplier = 0, 720),
                ("rate above one", d => d.BossPhaseWaveRateMultiplier = 1.5, 720),
                ("wave size", d => d.WaveSize = null, 720),
                ("cap below base", d => d.MaxAlivePerSide = new ScaledCount { Base = 8, PerParticipant = 2, Cap = 4 }, 720),
                ("kill share below range", d => d.WarlordKillShare = 0.05, 720),
                ("kill share above range", d => d.WarlordKillShare = 1.5, 720),
                ("kill share not finite", d => d.WarlordKillShare = double.NaN, 720),
                ("blank line", d => d.DuelEndLine = " ", 720),
                ("same colour", d => d.Portals.SideBWcid = d.Portals.SideAWcid, 720),
                ("no wcid", d => d.Portals.SideAWcid = 0, 720),
                ("medium above large", d => d.Portals.MediumScale = d.Portals.LargeScale + 0.1, 720),
                ("no layers", d => d.Portals.Layers = new List<BattlePortalLayerDef>(), 720),
                ("clear area", d => d.ClearArea = new ClearAreaDef { TargetClearance = 99 }, 720),
                ("run too short", d => { }, 719),
                ("awareness zero", d => d.ArmyAwarenessRange = 0, 720),
                ("awareness negative", d => d.ArmyAwarenessRange = -5, 720),
                ("awareness past the chase limit", d => d.ArmyAwarenessRange = Creature.MaxChaseRange + 1, 720),
                ("awareness not finite", d => d.ArmyAwarenessRange = double.NaN, 720),
                ("army first negative", d => d.ArmyFirstSeconds = -1, 720),
                ("army first not finite", d => d.ArmyFirstSeconds = double.PositiveInfinity, 720),
            };

            foreach (var (what, break_, duration) in cases)
            {
                var def = what == "no block" ? null : Good();

                if (def != null)
                    break_(def);

                Assert.IsNotNull(BattleDef.Validate(def, duration), $"'{what}' must be refused");
            }
        }

        [TestMethod]
        public void Validate_AcceptsTheBoundaryValues_OfTheArmyFields_AndTheExactRunLength()
        {
            var def = Good();
            def.ArmyFirstSeconds = 0;
            def.ArmyAwarenessRange = Creature.MaxChaseRange;

            Assert.IsNull(BattleDef.Validate(def, def.TotalSeconds), "armyFirstSeconds 0 turns the preference off; the chase limit is allowed; a ceiling equal to the total fits");
            Assert.IsNotNull(BattleDef.Validate(def, def.TotalSeconds - 1));
        }

        [TestMethod]
        public void TheShippedBlock_CarriesTheArmyFields_InTheJson()
        {
            var text = File.ReadAllText(Path.Combine(AxesFolder(), "goals.json"));

            StringAssert.Contains(text, "\"armyAwarenessRange\": 75.0");
            StringAssert.Contains(text, "\"armyFirstSeconds\": 10.0");
        }

        [TestMethod]
        public void BossPhaseInterval_IsTheIntervalOverTheRate()
        {
            Assert.AreEqual(90, BattleDef.BossPhaseInterval(45, 0.5), 1e-9);
            Assert.AreEqual(45, BattleDef.BossPhaseInterval(45, 1.0), 1e-9);
            Assert.AreEqual(45, BattleDef.BossPhaseInterval(45, 0), 1e-9, "a bad rate never divides by zero");
        }

        // ---- pairing and composing --------------------------------------------------------------------------------------

        [TestMethod]
        public void BattlePairs_NeedBothFamiliesAtOrBelowTheFloor()
        {
            var catalog = Catalog(("alpha", 20), ("bravo", 40), ("charlie", 120));

            var pairs = WorldEventFamilyPairing.CandidateBattlePairs(catalog, 50);

            CollectionAssert.AreEquivalent(new[] { ("alpha", "bravo"), ("bravo", "alpha") }, pairs, "charlie starts above the floor, so it is in no pair");
            Assert.AreEqual(0, WorldEventFamilyPairing.CandidateBattlePairs(Catalog(("alpha", 20), ("charlie", 120)), 50).Count, "one army at the floor is not enough");
            Assert.AreEqual(0, WorldEventFamilyPairing.CandidateBattlePairs(Catalog(("alpha", 20)), 50).Count, "one family cannot field two armies");
            Assert.AreEqual(0, WorldEventFamilyPairing.CandidateBattlePairs(null, 50).Count);
        }

        [TestMethod]
        public void BattlePairs_SkipSameKinPairs_InBothOrders_AndKeepTheRest()
        {
            var catalog = Catalog(("lugian", 20), ("gotrok_lugian", 30), ("drudge", 25));
            Func<string, string> kinOf = id => id == "gotrok_lugian" ? "lugian" : id;

            var pairs = WorldEventFamilyPairing.CandidateBattlePairs(catalog, 50, kinOf);

            CollectionAssert.AreEquivalent(
                new[] { ("drudge", "gotrok_lugian"), ("drudge", "lugian"), ("gotrok_lugian", "drudge"), ("lugian", "drudge") },
                pairs, "a kind never meets its own variant, in either order");
            Assert.AreEqual(6, WorldEventFamilyPairing.CandidateBattlePairs(catalog, 50).Count, "no kinOf is the id-only rule");
            Assert.AreEqual(0, WorldEventFamilyPairing.CandidateBattlePairs(Catalog(("lugian", 20), ("gotrok_lugian", 30)), 50, kinOf).Count);
        }

        [TestMethod]
        public void TheShippedKinGroups_ResolveTogether_AndBaseIdsResolveToThemselves()
        {
            var store = RealStore();

            var groups = new Dictionary<string, string[]>
            {
                ["lugian"] = new[] { "gotrok_lugian" },
                ["tumerok"] = new[] { "aun_tumerok", "hea_tumerok" },
                ["moarsman"] = new[] { "blighted_moarsman" },
                ["olthoi"] = new[] { "olthoi_larvae" },
                ["elemental"] = new[] { "acid_elemental", "fire_elemental", "frost_elemental", "lightning_elemental" },
                ["shark"] = new[] { "reedshark", "shallows_shark" },
                ["undead"] = new[] { "skeleton", "ghost" },
                ["human"] = new[] { "viamontian_knight" }
            };

            foreach (var (kin, members) in groups)
            {
                foreach (var id in members)
                    Assert.AreEqual(kin, store.KinOf(id), $"{id} is kin {kin}");

                if (store.Families.ContainsKey(kin))
                    Assert.AreEqual(kin, store.KinOf(kin), $"base id {kin} is its own kin");
            }

            Assert.AreEqual(store.KinOf("lugian"), store.KinOf("gotrok_lugian"));
            Assert.AreEqual("drudge", store.KinOf("drudge"), "an ungrouped family is its own kin");
            Assert.AreEqual("unknown_family", store.KinOf("Unknown_Family"), "lower-cased, and an unknown id falls back to itself");
        }

        [TestMethod]
        public void KinOf_PrefersTheSpeciesTable_ThenFamiliesJson_ThenTheId()
        {
            const string families = "{\"families\":[{\"id\":\"f_only\",\"displayName\":\"F\",\"kin\":\"Wolf\"},{\"id\":\"both\",\"displayName\":\"B\",\"kin\":\"fromfile\"},{\"id\":\"plain\",\"displayName\":\"P\"}]}";
            const string table = "{\"id\":\"both\",\"displayName\":\"B\",\"kin\":\"fromtable\",\"members\":[{\"wcid\":7,\"name\":\"M\",\"level\":8,\"role\":0}]}";

            var store = WorldEventAxisStore.Parse(null, families, null, null, null, null, null, new[] { ("both.json", table) });

            Assert.AreEqual("fromtable", store.KinOf("both"));
            Assert.AreEqual("plain", store.KinOf("plain"));
            Assert.AreEqual("f_only", store.KinOf("f_only"), "an invalid (upper-case) families.json kin is ignored");
            Assert.IsTrue(store.Diagnostics.Any(d => d.Contains("families.json") && d.Contains("kin")));
        }

        [TestMethod]
        [DataRow("Lugian")]
        [DataRow("")]
        [DataRow("   ")]
        [DataRow("lu gian")]
        [DataRow("lugi\u00e1n")]
        public void AnInvalidKin_IsIgnoredWithADiagnostic(string kin)
        {
            var json = "{\"id\":\"t\",\"displayName\":\"T\",\"kin\":\"" + kin + "\",\"members\":[{\"wcid\":7,\"name\":\"M\",\"level\":8,\"role\":0}]}";

            var store = WorldEventAxisStore.Parse(null, null, null, null, null, null, null, new[] { ("t.json", json) });

            Assert.AreEqual("t", store.KinOf("t"), "the bad kin falls back to the id");
            Assert.IsTrue(store.Diagnostics.Any(d => d.StartsWith("species/t.json: kin ")), string.Join(" | ", store.Diagnostics));
        }

        [TestMethod]
        public void ARandomBattle_NeverPitsAKindAgainstItsOwnVariant()
        {
            WithFloor(50, () =>
            {
                var catalog = Catalog(("lugian", 20), ("gotrok_lugian", 30), ("drudge", 25));

                for (var seed = 0; seed < 40; seed++)
                {
                    Assert.IsTrue(WorldEventComposer.TryCompose(RealStore(), catalog, Request(true), out var composition, out var error, new Random(seed)), error);

                    var ids = composition.Families.Select(f => f.Id).ToArray();
                    CollectionAssert.Contains(ids, "drudge", $"seed {seed}: the only different-kin pairs include drudge");
                    Assert.IsNull(composition.BattleSameKinWarning());
                }
            });
        }

        [TestMethod]
        public void APinnedSameKinBattle_IsStarted_WithAWarning()
        {
            WithFloor(50, () =>
            {
                var catalog = Catalog(("lugian", 20), ("gotrok_lugian", 30), ("drudge", 25));

                Assert.IsTrue(WorldEventComposer.TryCompose(RealStore(), catalog, Request(false, "lugian", "gotrok_lugian"), out var same, out var error), error);
                StringAssert.Contains(same.BattleSameKinWarning(), "kin 'lugian'");
                StringAssert.Contains(same.BattleSameKinWarning(), "gotrok_lugian");

                Assert.IsTrue(WorldEventComposer.TryCompose(RealStore(), catalog, Request(false, "lugian", "drudge"), out var different, out error), error);
                Assert.IsNull(different.BattleSameKinWarning());
            });
        }

        [TestMethod]
        public void ADryRun_ShowsTheSameKinWarning_AndOnlyForASameKinPair()
        {
            WithFloor(50, () =>
            {
                var catalog = Catalog(("lugian", 20), ("gotrok_lugian", 30), ("drudge", 25));

                Assert.IsTrue(WorldEventComposer.TryCompose(RealStore(), catalog, Request(false, "lugian", "gotrok_lugian"), out var same, out var error), error);
                var sameLines = ACE.Server.Command.Handlers.WorldEventCommands.DryRunLines("[random] ", same).ToList();

                Assert.AreEqual(2, sameLines.Count);
                StringAssert.StartsWith(sameLines[0], "[random] ");
                StringAssert.EndsWith(sameLines[0], ", dry run, nothing started");
                Assert.AreEqual(same.BattleSameKinWarning(), sameLines[1], "the very warning a live start shows");

                Assert.IsTrue(WorldEventComposer.TryCompose(RealStore(), catalog, Request(false, "lugian", "drudge"), out var different, out error), error);
                var differentLines = ACE.Server.Command.Handlers.WorldEventCommands.DryRunLines(string.Empty, different).ToList();

                Assert.AreEqual(1, differentLines.Count, "no warning for a different-kin pair");
            });
        }

        [TestMethod]
        public void ARandomBattle_ComposesTwoFamilies_BothAtTheFloor_WithNoBoss()
        {
            WithFloor(50, () =>
            {
                var catalog = Catalog(("alpha", 20), ("bravo", 40), ("charlie", 120));

                for (var seed = 0; seed < 20; seed++)
                {
                    Assert.IsTrue(WorldEventComposer.TryCompose(RealStore(), catalog, Request(true), out var composition, out var error, new Random(seed)), error);

                    Assert.AreEqual(2, composition.Families.Count);
                    CollectionAssert.AreEquivalent(new[] { "alpha", "bravo" }, composition.Families.Select(f => f.Id).ToArray(), $"seed {seed}: a family above the floor must never field an army");
                    Assert.AreEqual(BossKind.None, composition.Boss.Kind);
                    Assert.AreEqual(GoalId, composition.Goal.Id);

                    Assert.IsNotNull(composition.BattleWarlords, $"seed {seed}: a Battle composes its two warlords");
                    Assert.AreEqual(2, composition.BattleWarlords.Count);
                    Assert.AreNotEqual(composition.BattleWarlords[0].Id, composition.BattleWarlords[1].Id, "two different bosses");
                    Assert.IsTrue(composition.BattleWarlords.All(b => b.Kind == BossKind.Named && b.NamedWcid != 0));
                }
            });
        }

        [TestMethod]
        public void ARandomBattle_WithNoPairAtTheFloor_IsRefusedWithTheReason()
        {
            WithFloor(50, () =>
            {
                var catalog = Catalog(("alpha", 20), ("charlie", 120));

                Assert.IsFalse(WorldEventComposer.TryCompose(RealStore(), catalog, Request(true), out var composition, out var error, new Random(1)));
                Assert.IsNull(composition);
                StringAssert.Contains(error, "both have a member at or below level 50");
            });
        }

        // ---- the Battle in the unpinned random rotation (same likelihood as every other option) ----------------------------

        /// <summary>An unpinned roll: neither source nor goal pinned, only the web-style source restriction when given.</summary>
        private static WorldEventRequest UnpinnedRoll(params string[] allowedSources)
        {
            return new WorldEventRequest
            {
                Random = true,
                AllowedSourceIds = allowedSources.Length == 0 ? null : allowedSources,
                AnchorPosition = new Position(0x016C019E, 10f, 10f, 0f, 0f, 0f, 0f, 1f, 0),
                AnchorLabel = "the test anchor",
                Invoker = "test"
            };
        }

        private static void WithHoldOff(Action body)
        {
            var saved = WorldEventComposer.HoldEnabledReader;
            WorldEventComposer.HoldEnabledReader = _ => false;

            try
            {
                body();
            }
            finally
            {
                WorldEventComposer.HoldEnabledReader = saved;
            }
        }

        [TestMethod]
        public void AnUnpinnedRoll_ThatLandsOnTheBattle_ComposesTwoDifferentKinArmies_BothAtTheFloor_TierFloorOnly()
        {
            WithHoldOff(() => WithFloor(50, () =>
            {
                // lugian and gotrok_lugian are one kin; charlie is above the floor. The ordinary pairing would happily cross
                // charlie or a single family with the Battle, and TryCompose would refuse that; the Battle pairing must not.
                var catalog = Catalog(("lugian", 20), ("gotrok_lugian", 30), ("drudge", 25), ("charlie", 120));
                var store = RealStore();
                var battles = 0;

                for (var seed = 0; seed < 60; seed++)
                {
                    // Only the Battle is allowed, so the unpinned draw (goal NOT pinned) lands on the (battlefield, battle) pair.
                    Assert.IsTrue(WorldEventComposer.TryCompose(store, catalog, UnpinnedRoll(SourceId), out var composition, out var error, new Random(seed)), $"seed {seed}: {error}");

                    battles++;
                    Assert.AreEqual(GoalId, composition.Goal.Id);
                    Assert.AreEqual(2, composition.Families.Count, $"seed {seed}");

                    var ids = composition.Families.Select(f => f.Id).ToArray();
                    CollectionAssert.Contains(ids, "drudge", $"seed {seed}: the only different-kin pairs at the floor include drudge");
                    CollectionAssert.DoesNotContain(ids, "charlie", $"seed {seed}: a family above the floor never fields an army");
                    Assert.AreNotEqual(store.KinOf(ids[0]), store.KinOf(ids[1]), $"seed {seed}: different kin");
                    Assert.AreEqual(WorldEventFamilyPairing.PairTier.FloorOnly, composition.PairingTier, $"seed {seed}");
                    Assert.AreEqual(50, composition.PairingFloorLevel);
                    Assert.AreEqual(BossKind.None, composition.Boss.Kind);
                }

                Assert.AreEqual(60, battles);
            }));
        }

        [TestMethod]
        public void AFullUnrestrictedRoll_ReachesTheBattle_AndEveryBattleItComposesIsAProperTwoArmyPair()
        {
            WithHoldOff(() => WithFloor(50, () =>
            {
                var catalog = Catalog(("lugian", 20), ("gotrok_lugian", 30), ("drudge", 25), ("charlie", 120));
                var store = RealStore();
                var battles = 0;
                var others = 0;

                for (var seed = 0; seed < 150; seed++)
                {
                    if (!WorldEventComposer.TryCompose(store, catalog, UnpinnedRoll(), out var composition, out _, new Random(seed)))
                        continue;

                    if (composition.Goal.Id != GoalId)
                    {
                        others++;
                        Assert.AreNotEqual(SourceId, composition.Source.Id, $"seed {seed}");
                        continue;
                    }

                    battles++;
                    var ids = composition.Families.Select(f => f.Id).ToArray();
                    Assert.AreEqual(2, ids.Length, $"seed {seed}");
                    Assert.AreNotEqual(store.KinOf(ids[0]), store.KinOf(ids[1]), $"seed {seed}");
                    CollectionAssert.DoesNotContain(ids, "charlie", $"seed {seed}");
                    Assert.AreEqual(WorldEventFamilyPairing.PairTier.FloorOnly, composition.PairingTier, $"seed {seed}");
                }

                Assert.IsTrue(battles > 0, "an unrestricted roll over 150 seeds never landed on the Battle: it is not in the rotation");
                Assert.IsTrue(others > 0, "an unrestricted roll over 150 seeds never landed on anything but the Battle");
            }));
        }

        [TestMethod]
        public void WhenNoBattlePairExists_ARollThatDrawsTheBattleFirst_FallsThroughToAnotherPair_AndStillComposes()
        {
            WithHoldOff(() => WithFloor(50, () =>
            {
                // Only one family reaches the floor: no Battle pair (it needs two), but the ordinary pairing still composes.
                var catalog = Catalog(("alpha", 20), ("charlie", 120));
                var store = RealStore();
                var request = UnpinnedRoll(SourceId, "sky_rift");
                var pairs = WorldEventComposer.RandomCandidatePairs(store, request, null, null);
                var battleFirst = 0;

                for (var seed = 0; seed < 40; seed++)
                {
                    var order = WorldEventComposer.WeightedPairOrder(store, pairs, false, false, new Random(seed));

                    if (order[0].goalId == GoalId)
                        battleFirst++;

                    Assert.IsTrue(WorldEventComposer.TryCompose(store, catalog, request, out var composition, out var error, new Random(seed)), $"seed {seed}: {error}");
                    Assert.AreNotEqual(GoalId, composition.Goal.Id, $"seed {seed}: there is no Battle pair, so no Battle may compose");
                    Assert.AreEqual("sky_rift", composition.Source.Id);
                }

                Assert.IsTrue(battleFirst > 0, "the probe never drew the Battle first, so it proved nothing about the fall-through");
            }));
        }

        [TestMethod]
        public void WhenNoBattlePairExists_ARollThatCanOnlyBeTheBattle_IsRefusedWithTheReason()
        {
            WithHoldOff(() => WithFloor(50, () =>
            {
                var catalog = Catalog(("alpha", 20), ("charlie", 120));

                Assert.IsFalse(WorldEventComposer.TryCompose(RealStore(), catalog, UnpinnedRoll(SourceId), out var composition, out var error, new Random(3)));
                Assert.IsNull(composition);
                StringAssert.Contains(error, "both have a member at or below level 50");
            }));
        }

        [TestMethod]
        public void ANonBattleRoll_IsDeterministic_AndKeepsTheOrdinaryTier()
        {
            WithHoldOff(() => WithFloor(50, () =>
            {
                var catalog = Catalog(("alpha", 20), ("bravo", 40), ("charlie", 120));
                var store = RealStore();

                WorldEventFamilyPairing.CandidatePairs(catalog, 50, out var ordinaryTier);

                // Pinning a source that is not the Battle's never sees the Battle pair, and the same seed gives the same run twice.
                for (var seed = 0; seed < 20; seed++)
                {
                    var request = UnpinnedRoll("sky_rift");

                    Assert.IsTrue(WorldEventComposer.TryCompose(store, catalog, request, out var first, out var error, new Random(seed)), error);
                    Assert.IsTrue(WorldEventComposer.TryCompose(store, catalog, request, out var second, out error, new Random(seed)), error);

                    Assert.AreNotEqual(GoalId, first.Goal.Id);
                    Assert.AreEqual(first.Goal.Id, second.Goal.Id);
                    CollectionAssert.AreEqual(first.Families.Select(f => f.Id).ToArray(), second.Families.Select(f => f.Id).ToArray(), $"seed {seed}");
                    Assert.AreEqual(first.PairingTier, second.PairingTier);
                    Assert.AreEqual(ordinaryTier, first.PairingTier, $"seed {seed}: a non-Battle result keeps the ordinary pairing tier");
                    Assert.IsTrue(first.Families.Count >= 1 && first.Families.Count <= 2, $"seed {seed}");
                }
            }));
        }

        [TestMethod]
        public void APinnedPairOfFamilies_IsTrustedVerbatim_EvenAboveTheFloor()
        {
            WithFloor(50, () =>
            {
                var catalog = Catalog(("alpha", 20), ("charlie", 120));

                Assert.IsTrue(WorldEventComposer.TryCompose(RealStore(), catalog, Request(false, "alpha", "charlie"), out var composition, out var error), error);
                CollectionAssert.AreEqual(new[] { "alpha", "charlie" }, composition.Families.Select(f => f.Id).ToArray(), "slot A is the first named family");
            });
        }

        [TestMethod]
        public void ABattleWithOneFamily_IsRefused_ByTheComposer()
        {
            var catalog = Catalog(("alpha", 20), ("bravo", 40));

            Assert.IsFalse(WorldEventComposer.TryCompose(RealStore(), catalog, Request(false, "alpha"), out _, out var error));
            Assert.AreEqual(WorldEventObjectiveFactory.BattleNeedsTwoFamilies(GoalId), error);
        }

        [TestMethod]
        public void ABattleWithAPinnedBoss_IsRefused()
        {
            var catalog = Catalog(("alpha", 20), ("bravo", 40));
            var request = Request(false, "alpha", "bravo");
            request.BossId = "family_champion";

            Assert.IsFalse(WorldEventComposer.TryCompose(RealStore(), catalog, request, out _, out var error));
            StringAssert.Contains(error, "warlords");
        }

        // ---- the factory and the start-spot rule ------------------------------------------------------------------------

        private static WorldEvent BuildEvent(GoalDef goal, int families)
        {
            var source = new SourceThemeDef
            {
                Id = SourceId,
                DisplayName = "Battlefield",
                Geometry = "single",
                GeometryKind = SourceGeometry.Single,
                GeometryRadius = 30f,
                GeometryPoints = 1,
                WaveIntervalSeconds = 45,
                MaxAlive = 40,
                WaveCount = new ScaledCount { Base = 4, PerParticipant = 1.5, Cap = 18 },
                RewardRadius = 60f,
                CompatibleGoals = new List<string> { goal.Id }
            };

            var list = new List<FamilyDef>();

            for (var i = 0; i < families; i++)
                list.Add(new FamilyDef
                {
                    Id = "family" + i,
                    DisplayName = "family " + i,
                    HueKey = "ember",
                    BiomeTags = new List<string>(),
                    Members = new List<FamilyMember> { new FamilyMember { Wcid = (uint)(1002604 + i), Name = "Thrall " + i, Level = 20, Role = 0 } }
                });

            var reward = new RewardDef { Id = "standard", DisplayName = "Hammer Crate", SuccessCrateWcid = 1002600, ConsolationCrateWcid = 1002601, CacheWcid = 1002602, ParticipantsPerCache = 8, ClaimWindowSeconds = 300 };
            var anchor = new AnchorDef { Id = "here", DisplayName = "the test anchor", CellId = 0x016C019E, BiomeTags = new List<string>() };

            var composition = new WorldEventComposition(source, list, BossDef.None, goal, reward, anchor,
                new Position(0x016C019E, 10f, 10f, 0f, 0f, 0f, 0f, 1f, 0), WorldEventAxisStore.Empty);

            var request = new WorldEventRequest { SourceId = SourceId, GoalId = goal.Id, Invoker = "test" };

            return new WorldEvent(9, composition, request, null, () => new AudienceEstimate(3, 100, 150), () => 1000);
        }

        private static GoalDef BattleGoal() => new GoalDef { Id = GoalId, TypeKind = GoalType.Battle, Battle = Good(), MaxDurationSeconds = 720 };

        [TestMethod]
        public void TheFactory_BuildsTheBattleObjective_ForTwoFamilies()
        {
            var objective = WorldEventObjectiveFactory.Create(BuildEvent(BattleGoal(), 2), out var error);

            Assert.IsNull(error);
            Assert.IsInstanceOfType(objective, typeof(BattleObjective));
            Assert.IsTrue(objective.ReplacesWaveCadence);
        }

        [TestMethod]
        public void TheRunLimit_IsLatchedWithTheObjective_ASettingsChangeDuringTheTeaserCannotSplitThem()
        {
            var seeded = new Dictionary<string, string>();
            WorldEventBattleSettingsResolver.LookupOverride = p => seeded.TryGetValue(p, out var v) ? v : null;

            try
            {
                // Staged with a longer clock: 600 + 30 + 330 = 960, so the objective latches 960 and so does the run limit.
                seeded["world_events_battle_wave_phase_seconds"] = "600";
                var evt = BuildEvent(BattleGoal(), 2);
                var objective = (BattleObjective)WorldEventObjectiveFactory.Create(evt, out var error);
                Assert.IsNull(error);
                Assert.AreEqual(960, objective.RunDef.TotalSeconds);

                // During the teaser an admin shrinks the whole clock and the limit.
                seeded["world_events_battle_wave_phase_seconds"] = "10";
                seeded["world_events_battle_duel_seconds"] = "5";
                seeded["world_events_battle_boss_phase_seconds"] = "30";
                seeded["world_events_battle_run_max_seconds"] = "600";

                Assert.AreEqual(960, evt.EffectiveMaxDurationSeconds, "the engine's limit is the staging-time 960 that matches the clock the objective latched");
                Assert.AreEqual(600, WorldEvent.GoalMaxSeconds(evt.Composition.Goal), "control: a read made now would give 600, which would cut the latched clock short");
            }
            finally
            {
                WorldEventBattleSettingsResolver.LookupOverride = null;
            }
        }

        [TestMethod]
        public void TheRunLimit_OfARunNoFactoryLatched_IsReadOnceOnFirstUse()
        {
            var seeded = new Dictionary<string, string> { ["world_events_battle_run_max_seconds"] = "1500" };
            WorldEventBattleSettingsResolver.LookupOverride = p => seeded.TryGetValue(p, out var v) ? v : null;

            try
            {
                var evt = BuildEvent(BattleGoal(), 2);

                Assert.AreEqual(1500, evt.EffectiveMaxDurationSeconds);

                seeded["world_events_battle_run_max_seconds"] = "2000";
                Assert.AreEqual(1500, evt.EffectiveMaxDurationSeconds, "latched on first read");
            }
            finally
            {
                WorldEventBattleSettingsResolver.LookupOverride = null;
            }
        }

        [TestMethod]
        public void TheFactory_RefusesABattleWithoutExactlyTwoFamilies_OrWithoutItsBlock()
        {
            foreach (var count in new[] { 1, 3 })
            {
                Assert.IsNull(WorldEventObjectiveFactory.Create(BuildEvent(BattleGoal(), count), out var error), $"{count} families");
                Assert.AreEqual(WorldEventObjectiveFactory.BattleNeedsTwoFamilies(GoalId), error);
            }

            var noBlock = BattleGoal();
            noBlock.Battle = null;

            Assert.IsNull(WorldEventObjectiveFactory.Create(BuildEvent(noBlock, 2), out var blockError));
            StringAssert.Contains(blockError, "battle block");
        }

        [TestMethod]
        public void TheStartSpotRule_IsTheBattleRule_OnlyForABattleGoal()
        {
            Assert.IsInstanceOfType(WorldEventObjectiveFactory.StartSpotRuleFor(BattleGoal()), typeof(WorldEventBattleStartSpotRule));
            Assert.IsInstanceOfType(WorldEventObjectiveFactory.StartSpotRuleFor(new GoalDef { Id = "kill_count", TypeKind = GoalType.KillCount }), typeof(WorldEventNoStartSpotRule));
            Assert.IsInstanceOfType(WorldEventObjectiveFactory.StartSpotRuleFor(new GoalDef { Id = "defend_envoys", TypeKind = GoalType.Hold }), typeof(ACE.Server.WorldEvents.Hold.WorldEventHoldStartSpotRule));
            Assert.IsInstanceOfType(WorldEventObjectiveFactory.StartSpotRuleFor(new GoalDef { Id = GoalId, TypeKind = GoalType.Battle }), typeof(WorldEventNoStartSpotRule),
                "a Battle goal with no block has no radius to check; the factory refuses it later");
        }
    }
}
