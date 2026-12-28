using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json.Serialization;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Command.Handlers;
using ACE.Server.Managers;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldEvents;
using ACE.Server.WorldEvents.Battle;
using ACE.Server.WorldEvents.Defs;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using B = ACE.Server.WorldEvents.BattleKeys;

namespace ACE.Server.Tests
{
    /// <summary>
    /// The Battle goal's settings rows (WorldEventSettingsRegistry.Battle.cs), their resolver over the goals.json "battle" block, and what the
    /// runtime consumers receive from them. No PropertyManager value is read (those reads throw in a unit test): the resolver takes a lookup, so
    /// nothing is seeded or needs restoring here.
    /// </summary>
    [TestClass]
    public class WorldEventBattleSettingsTests
    {
        private static uint nextWcid = 993000;
        private static uint nextGuid = 0x7D100000;

        [ClassInitialize]
        public static void Init(TestContext _) => TestGameTables.EnsureInitialized();

        // VisualAwarenessRangeSq multiplies by mob_awareness_range; the test that reads it seeds the code default and this puts it back.
        [ClassCleanup]
        public static void Cleanup()
        {
            DefaultPropertyManager.LoadDefaultProperties();
            PropertyManager.ModifyDouble("mob_awareness_range", DefaultPropertyManager.DefaultDoubleProperties["mob_awareness_range"].Item);
        }

        private static IReadOnlyList<WorldEventSettingRow> BattleRows =>
            WorldEventSettingsRegistry.Default.Rows.Where(r => r.Scope.Equals(WorldEventSettingsRegistry.BattleScope)).ToList();

        private static string Prop(string key) => B.PropertyPrefix + key;

        private static Func<string, string> Stored(params (string key, string value)[] set)
        {
            var map = set.ToDictionary(s => Prop(s.key), s => s.value);
            return p => map.TryGetValue(p, out var v) ? v : null;
        }

        private static string AxesFolder()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);

            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Content", "events", "axes", "goals.json")))
                dir = dir.Parent;

            Assert.IsNotNull(dir, $"Could not find Content/events/axes/goals.json by walking up from {AppContext.BaseDirectory}");

            return Path.Combine(dir.FullName, "Content", "events", "axes");
        }

        /// <summary>The shipped Battle goal, loaded by the real axis store.</summary>
        private static GoalDef RealGoal() => WorldEventAxisStore.Load(AxesFolder()).Goals["battle"];

        /// <summary>A hand-built goal whose values are all different from the shipped ones, so a wrong field is never masked.</summary>
        private static GoalDef OddGoal() => new GoalDef
        {
            Id = "battle",
            TypeKind = GoalType.Battle,
            MaxDurationSeconds = 900,
            Battle = new BattleDef
            {
                WavePhaseSeconds = 400, DuelSeconds = 40, BossPhaseSeconds = 300, WarlordKillShare = 0.75,
                ArmyAwarenessRange = 50, ArmyFirstSeconds = 7, WaveIntervalSeconds = 33, FirstWaveDelaySeconds = 6, BossPhaseWaveRateMultiplier = 0.4,
                WaveSize = new ScaledCount { Base = 4, PerParticipant = 0.75, Cap = 9 },
                MaxAlivePerSide = new ScaledCount { Base = 10, PerParticipant = 1.5, Cap = 25 },
                Radius = 27
            }
        };

        // ---- the rows ------------------------------------------------------------------------------------------------------

        private static readonly (string Key, SettingKind Kind, SettingUnsetRule Unset, double Min, double Max, SettingApplies Applies, string Group, string Json)[] Golden =
        {
            (B.WarlordKillShare, SettingKind.Double, SettingUnsetRule.NonPositiveIsUnset, 0.1, 1, SettingApplies.Live, "battle_warlords", "battle.warlordKillShare"),
            (B.WarlordHealth, SettingKind.Long, SettingUnsetRule.NonPositiveIsUnset, 1000, 10000000, SettingApplies.Live, "battle_warlords", null),
            (B.WavePhaseSeconds, SettingKind.Long, SettingUnsetRule.NonPositiveIsUnset, 10, 3600, SettingApplies.NextRun, "battle_timers", "battle.wavePhaseSeconds"),
            (B.DuelSeconds, SettingKind.Long, SettingUnsetRule.NonPositiveIsUnset, 5, 600, SettingApplies.NextRun, "battle_timers", "battle.duelSeconds"),
            (B.BossPhaseSeconds, SettingKind.Long, SettingUnsetRule.NonPositiveIsUnset, 30, 3600, SettingApplies.NextRun, "battle_timers", "battle.bossPhaseSeconds"),
            (B.RunMaxSeconds, SettingKind.Long, SettingUnsetRule.NonPositiveIsUnset, 600, 7200, SettingApplies.NextRun, "battle_timers", "maxDurationSeconds"),
            (B.ArmyAwarenessRange, SettingKind.Double, SettingUnsetRule.NonPositiveIsUnset, 1, 96, SettingApplies.Live, "battle_armies", "battle.armyAwarenessRange"),
            (B.ArmyFirstSeconds, SettingKind.Double, SettingUnsetRule.NegativeIsUnset, 0, 600, SettingApplies.Live, "battle_armies", "battle.armyFirstSeconds"),
            (B.ArmyWaveIntervalSeconds, SettingKind.Double, SettingUnsetRule.NegativeIsUnset, 0, 600, SettingApplies.Live, "battle_armies", "battle.waveIntervalSeconds"),
            (B.ArmyFirstWaveDelaySeconds, SettingKind.Double, SettingUnsetRule.NegativeIsUnset, 0, 120, SettingApplies.Live, "battle_armies", "battle.firstWaveDelaySeconds"),
            (B.BossPhaseWaveRate, SettingKind.Double, SettingUnsetRule.NonPositiveIsUnset, 0.05, 1, SettingApplies.Live, "battle_armies", "battle.bossPhaseWaveRateMultiplier"),
            (B.ArmyWaveSizeBase, SettingKind.Long, SettingUnsetRule.NonPositiveIsUnset, 1, 40, SettingApplies.Live, "battle_armies", "battle.waveSize.base"),
            (B.ArmyWaveSizePerPlayer, SettingKind.Double, SettingUnsetRule.NegativeIsUnset, 0, 20, SettingApplies.Live, "battle_armies", "battle.waveSize.perParticipant"),
            (B.ArmyWaveSizeCap, SettingKind.Long, SettingUnsetRule.NonPositiveIsUnset, 1, 40, SettingApplies.Live, "battle_armies", "battle.waveSize.cap"),
            (B.ArmyMaxAliveBase, SettingKind.Long, SettingUnsetRule.NonPositiveIsUnset, 1, 100, SettingApplies.Live, "battle_armies", "battle.maxAlivePerSide.base"),
            (B.ArmyMaxAlivePerPlayer, SettingKind.Double, SettingUnsetRule.NegativeIsUnset, 0, 50, SettingApplies.Live, "battle_armies", "battle.maxAlivePerSide.perParticipant"),
            (B.ArmyMaxAliveCap, SettingKind.Long, SettingUnsetRule.NonPositiveIsUnset, 1, 100, SettingApplies.Live, "battle_armies", "battle.maxAlivePerSide.cap")
        };

        [TestMethod]
        public void EveryBattleKey_IsARegisteredRow_AndEveryRowIsAKey()
        {
            var constants = typeof(B).GetFields(BindingFlags.Public | BindingFlags.Static)
                .Where(f => f.IsLiteral && f.Name != nameof(B.PropertyPrefix))
                .Select(f => (string)f.GetRawConstantValue())
                .ToList();

            CollectionAssert.AreEquivalent(constants, BattleRows.Select(r => r.Key).ToList());
            Assert.AreEqual(Golden.Length, BattleRows.Count);
        }

        [TestMethod]
        public void EveryBattleRow_IsScopedToTheBattleGoal_WithItsOwnPropertyAndGroup()
        {
            var others = WorldEventSettingsRegistry.Default.Rows.Where(r => !r.Scope.Equals(WorldEventSettingsRegistry.BattleScope)).ToList();

            foreach (var row in BattleRows)
            {
                Assert.AreEqual(SettingScope.Goal("battle"), row.Scope, row.Key);
                Assert.AreEqual("world_events_battle_" + row.Key, row.PropertyName, row.Key);
                StringAssert.StartsWith(row.Group, "battle_", row.Key);
                Assert.IsFalse(others.Any(o => string.Equals(o.Key, row.Key, StringComparison.OrdinalIgnoreCase) || o.PropertyName == row.PropertyName), row.Key + " collides with another row");
                Assert.IsFalse(others.Any(o => o.Group == row.Group), row.Group + " is shared with another scope");
            }
        }

        [TestMethod]
        public void EveryBattleRow_MatchesTheGoldenTable_BothWays()
        {
            foreach (var (key, kind, unset, min, max, applies, group, json) in Golden)
            {
                Assert.IsTrue(WorldEventSettingsRegistry.Default.TryFind(key, out var row), key);
                Assert.AreEqual(kind, row.Kind, key);
                Assert.AreEqual(unset, row.Unset, key);
                Assert.AreEqual(min, row.Min, key + " min");
                Assert.AreEqual(max, row.Max, key + " max");
                Assert.AreEqual(group, row.Group, key);
                Assert.AreEqual(json, row.JsonPath, key + " json path");
                Assert.AreEqual(unset == SettingUnsetRule.NegativeIsUnset ? "-1" : "0", row.CodeDefault, key + " ships as its not-set marker");
            }
        }

        [TestMethod]
        public void TheWhenOfEachRow_FollowsWhereItsValueIsRead()
        {
            // Timers are latched when the run is staged; every other row is re-read by a wave, a tick or a warlord spawn.
            var nextRun = new[] { B.WavePhaseSeconds, B.DuelSeconds, B.BossPhaseSeconds, B.RunMaxSeconds };

            foreach (var row in BattleRows)
            {
                Assert.AreEqual(nextRun.Contains(row.Key) ? SettingApplies.NextRun : SettingApplies.Live, row.Applies, row.Key);
                Assert.IsTrue(row.Description.Length > 20, row.Key);
            }

            StringAssert.EndsWith(Row(B.WarlordKillShare).Description, "(next spawn)");
            StringAssert.EndsWith(Row(B.WarlordHealth).Description, "(next spawn)");
            StringAssert.EndsWith(Row(B.ArmyAwarenessRange).Description, "(next wave)");
            StringAssert.EndsWith(Row(B.ArmyWaveSizeBase).Description, "(next wave)");
        }

        private static WorldEventSettingRow Row(string key)
        {
            Assert.IsTrue(WorldEventSettingsRegistry.Default.TryFind(key, out var row), key);
            return row;
        }

        [TestMethod]
        public void EveryJsonPath_NamesARealJsonField_OfGoalsJson()
        {
            foreach (var row in BattleRows.Where(r => r.JsonPath != null))
            {
                var type = typeof(GoalDef);

                foreach (var segment in row.JsonPath.Split('.'))
                {
                    var property = type.GetProperties().FirstOrDefault(p => p.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name == segment);
                    Assert.IsNotNull(property, $"{row.Key}: '{segment}' of {row.JsonPath} is not a JSON field of {type.Name}");
                    type = property.PropertyType;
                }
            }
        }

        [TestMethod]
        public void EveryJsonPathRow_HasAGoalReader_AndNoOtherRowDoes()
        {
            CollectionAssert.AreEquivalent(
                BattleRows.Where(r => r.JsonPath != null).Select(r => r.Key).ToList(),
                WorldEventBattleSettingsResolver.GoalValues.Keys.ToList());
        }

        [TestMethod]
        public void EveryBattleRow_HasItsTypedPropertyWithTheShippedDefault()
        {
            foreach (var row in BattleRows)
            {
                Assert.IsTrue(PropertyAdminService.TryResolveType(row.PropertyName, out var type), $"{row.PropertyName} is not a registered property");
                Assert.AreEqual(WorldEventSettingsService.TypeFor(row), type, row.PropertyName);

                string description;

                if (row.Kind == SettingKind.Long)
                {
                    Assert.AreEqual(long.Parse(row.CodeDefault, CultureInfo.InvariantCulture), DefaultPropertyManager.DefaultLongProperties[row.PropertyName].Item, row.PropertyName);
                    description = DefaultPropertyManager.DefaultLongProperties[row.PropertyName].Description;
                }
                else
                {
                    Assert.AreEqual(double.Parse(row.CodeDefault, CultureInfo.InvariantCulture), DefaultPropertyManager.DefaultDoubleProperties[row.PropertyName].Item, row.PropertyName);
                    description = DefaultPropertyManager.DefaultDoubleProperties[row.PropertyName].Description;
                }

                StringAssert.StartsWith(description, "(non-retail function) World Events battle goal", row.PropertyName);
            }
        }

        [TestMethod]
        public void EveryRowRange_KeepsTheEffectiveBlockInsideBattleDefValidate_AtBothEnds()
        {
            var goal = RealGoal();

            foreach (var row in BattleRows.Where(r => r.JsonPath != null || r.Key == B.WarlordHealth))
            {
                foreach (var value in new[] { row.Min, row.Max })
                {
                    var text = value.ToString("R", CultureInfo.InvariantCulture);
                    var lookup = Stored((row.Key, text));
                    var def = WorldEventBattleSettingsResolver.Effective(goal, lookup);
                    var max = WorldEventBattleSettingsResolver.GoalMaxSeconds(goal, lookup);

                    Assert.IsNull(BattleDef.Validate(def, max), $"{row.Key}={text} gives a block BattleDef.Validate refuses");
                }
            }
        }

        [TestMethod]
        public void TheArmyAwarenessRange_CeilingIsTheChaseRange()
        {
            Assert.AreEqual(Creature.MaxChaseRange, Row(B.ArmyAwarenessRange).Max);
        }

        // ---- the resolver --------------------------------------------------------------------------------------------------

        [TestMethod]
        public void NothingSet_TheEffectiveBlockEqualsTheGoalsJsonBlock_FieldByField()
        {
            foreach (var goal in new[] { RealGoal(), OddGoal() })
            {
                var json = goal.Battle;
                var def = WorldEventBattleSettingsResolver.Effective(goal, _ => null);

                Assert.AreNotSame(json, def, "the shared goal def is never handed out for writing");
                Assert.AreEqual(json.WarlordKillShare, def.WarlordKillShare);
                Assert.AreEqual(0L, def.BossHealth);
                Assert.AreEqual(json.WavePhaseSeconds, def.WavePhaseSeconds);
                Assert.AreEqual(json.DuelSeconds, def.DuelSeconds);
                Assert.AreEqual(json.BossPhaseSeconds, def.BossPhaseSeconds);
                Assert.AreEqual(json.ArmyAwarenessRange, def.ArmyAwarenessRange);
                Assert.AreEqual(json.ArmyFirstSeconds, def.ArmyFirstSeconds);
                Assert.AreEqual(json.WaveIntervalSeconds, def.WaveIntervalSeconds);
                Assert.AreEqual(json.FirstWaveDelaySeconds, def.FirstWaveDelaySeconds);
                Assert.AreEqual(json.BossPhaseWaveRateMultiplier, def.BossPhaseWaveRateMultiplier);
                Assert.AreEqual((json.WaveSize.Base, json.WaveSize.PerParticipant, json.WaveSize.Cap), (def.WaveSize.Base, def.WaveSize.PerParticipant, def.WaveSize.Cap));
                Assert.AreEqual((json.MaxAlivePerSide.Base, json.MaxAlivePerSide.PerParticipant, json.MaxAlivePerSide.Cap),
                    (def.MaxAlivePerSide.Base, def.MaxAlivePerSide.PerParticipant, def.MaxAlivePerSide.Cap));
                Assert.AreEqual(goal.MaxDurationSeconds, WorldEventBattleSettingsResolver.GoalMaxSeconds(goal, _ => null));
            }
        }

        [TestMethod]
        public void EverySetting_ReachesItsBattleDefField_AndLeavesTheGoalsBlockUntouched()
        {
            var goal = OddGoal();
            var before = (goal.Battle.WarlordKillShare, goal.Battle.WavePhaseSeconds, goal.Battle.WaveSize.Base, goal.Battle.MaxAlivePerSide.Cap);

            var def = WorldEventBattleSettingsResolver.Effective(goal, Stored(
                (B.WarlordKillShare, "0.35"), (B.WarlordHealth, "250000"),
                (B.WavePhaseSeconds, "200"), (B.DuelSeconds, "15"), (B.BossPhaseSeconds, "120"),
                (B.ArmyAwarenessRange, "88"), (B.ArmyFirstSeconds, "0"), (B.ArmyWaveIntervalSeconds, "12"), (B.ArmyFirstWaveDelaySeconds, "0"),
                (B.BossPhaseWaveRate, "0.8"),
                (B.ArmyWaveSizeBase, "5"), (B.ArmyWaveSizePerPlayer, "1.25"), (B.ArmyWaveSizeCap, "14"),
                (B.ArmyMaxAliveBase, "12"), (B.ArmyMaxAlivePerPlayer, "0"), (B.ArmyMaxAliveCap, "30")));

            Assert.AreEqual(0.35, def.WarlordKillShare);
            Assert.AreEqual(250000L, def.BossHealth);
            Assert.AreEqual(200, def.WavePhaseSeconds);
            Assert.AreEqual(15, def.DuelSeconds);
            Assert.AreEqual(120, def.BossPhaseSeconds);
            Assert.AreEqual(88.0, def.ArmyAwarenessRange);
            Assert.AreEqual(0.0, def.ArmyFirstSeconds, "0 is a real value (the preference off), not 'not set'");
            Assert.AreEqual(12.0, def.WaveIntervalSeconds);
            Assert.AreEqual(0.0, def.FirstWaveDelaySeconds, "0 is a real value, not 'not set'");
            Assert.AreEqual(0.8, def.BossPhaseWaveRateMultiplier);
            Assert.AreEqual((5, 1.25, 14), (def.WaveSize.Base, def.WaveSize.PerParticipant, def.WaveSize.Cap));
            Assert.AreEqual((12, 0.0, 30), (def.MaxAlivePerSide.Base, def.MaxAlivePerSide.PerParticipant, def.MaxAlivePerSide.Cap));

            Assert.AreEqual(before, (goal.Battle.WarlordKillShare, goal.Battle.WavePhaseSeconds, goal.Battle.WaveSize.Base, goal.Battle.MaxAlivePerSide.Cap),
                "the goals.json block the store shares is never written");
        }

        [TestMethod]
        public void ASetValue_IsClamped_ToTheRowRange_AndANotSetMarkerFallsToTheJsonValue()
        {
            var goal = OddGoal();

            var def = WorldEventBattleSettingsResolver.Effective(goal, Stored((B.WarlordKillShare, "99"), (B.ArmyAwarenessRange, "500"), (B.WavePhaseSeconds, "1"), (B.BossPhaseWaveRate, "7")));
            Assert.AreEqual(1.0, def.WarlordKillShare);
            Assert.AreEqual(96.0, def.ArmyAwarenessRange, "never past the chase range");
            Assert.AreEqual(10, def.WavePhaseSeconds);
            Assert.AreEqual(1.0, def.BossPhaseWaveRateMultiplier);

            def = WorldEventBattleSettingsResolver.Effective(goal, Stored((B.WarlordKillShare, "0"), (B.ArmyFirstSeconds, "-1"), (B.WarlordHealth, "-5"), (B.WavePhaseSeconds, "-3")));
            Assert.AreEqual(0.75, def.WarlordKillShare, "0 on a Pos row is not set");
            Assert.AreEqual(7.0, def.ArmyFirstSeconds, "-1 on a Neg row is not set");
            Assert.AreEqual(0L, def.BossHealth);
            Assert.AreEqual(400, def.WavePhaseSeconds);
        }

        [TestMethod]
        public void ABaseRaisedPastTheFilesCap_LiftsTheCapWithIt()
        {
            var def = WorldEventBattleSettingsResolver.Effective(OddGoal(), Stored((B.ArmyWaveSizeBase, "20"), (B.ArmyMaxAliveBase, "60")));

            Assert.AreEqual((20, 20), (def.WaveSize.Base, def.WaveSize.Cap), "the file's cap was 9");
            Assert.AreEqual((60, 60), (def.MaxAlivePerSide.Base, def.MaxAlivePerSide.Cap), "the file's cap was 25");
        }

        [TestMethod]
        public void TheRunLength_IsTheSetting_NeverBelowThePhaseTotal()
        {
            var goal = RealGoal();

            Assert.AreEqual(720, WorldEventBattleSettingsResolver.GoalMaxSeconds(goal, _ => null), "the shipped limit equals the shipped total");
            Assert.AreEqual(1500, WorldEventBattleSettingsResolver.GoalMaxSeconds(goal, Stored((B.RunMaxSeconds, "1500"))));
            Assert.AreEqual(720, WorldEventBattleSettingsResolver.GoalMaxSeconds(goal, Stored((B.RunMaxSeconds, "100"))), "a shorter limit is raised to the total");
            Assert.AreEqual(720, WorldEventBattleSettingsResolver.Effective(goal, Stored((B.RunMaxSeconds, "100"))).RunMaxSeconds, "the limit rides on the same snapshot as the clock");
            Assert.AreEqual(720, WorldEventBattleSettingsResolver.Effective(goal, Stored((B.RunMaxSeconds, "100"))).TotalSeconds);

            var longer = Stored((B.WavePhaseSeconds, "600"));
            Assert.AreEqual(960, WorldEventBattleSettingsResolver.GoalMaxSeconds(goal, longer), "longer phases lift the limit with them (600 + 30 + 330)");
            Assert.IsNull(BattleDef.Validate(WorldEventBattleSettingsResolver.Effective(goal, longer), WorldEventBattleSettingsResolver.GoalMaxSeconds(goal, longer)));

            Assert.AreEqual(500, WorldEventBattleSettingsResolver.GoalMaxSeconds(new GoalDef { Id = "x", TypeKind = GoalType.KillCount, MaxDurationSeconds = 500 }, longer),
                "a goal with no battle block is not touched");
            Assert.AreEqual(0, WorldEventBattleSettingsResolver.GoalMaxSeconds(null, longer));
        }

        [TestMethod]
        public void TheEventsRunLimit_ForABattleGoal_FollowsTheSettings_ButNotForOtherGoals()
        {
            Assert.AreEqual(900, WorldEvent.GoalMaxSeconds(new GoalDef { Id = "x", TypeKind = GoalType.KillCount, MaxDurationSeconds = 900 }));
            Assert.AreEqual(0, WorldEvent.GoalMaxSeconds(null));

            foreach (var file in new[] { "WorldEventManager.cs", "WorldEventAdminService.cs" })
            {
                var other = PooledLootSourceText.Read("Source/ACE.Server/WorldEvents/" + file);
                StringAssert.Contains(other, "WorldEvent.GoalMaxSeconds(", file);
                Assert.IsFalse(other.Contains("composition.Goal?.MaxDurationSeconds"), file + " still reads the goal's raw limit");
            }
        }

        [TestMethod]
        public void TheRunMaxSetting_HasTheEnginesFloorAsItsMinimum_AndSaysSo()
        {
            var row = Row(B.RunMaxSeconds);

            Assert.AreEqual((double)WorldEvent.DefaultMaxDurationSeconds, row.Min, "a limit below the engine's 600 s floor would do nothing");
            StringAssert.Contains(row.Description, "600");

            var clamped = WorldEventBattleSettingsResolver.Effective(RealGoal(), Stored((B.RunMaxSeconds, "300")));
            Assert.AreEqual(720, clamped.RunMaxSeconds, "300 clamps to 600, then is raised to the 720 total");
        }

        // ---- the listing tells the truth ---------------------------------------------------------------------------------

        [TestMethod]
        public void TheListing_ShowsTheTrueWhen_OnEveryBattleRow()
        {
            using var rig = NewRig();

            var lines = WorldEventCommands.BattleReplies(rig.Service, new[] { "settings", "all" }, null).Skip(1).ToList();
            Assert.AreEqual(BattleRows.Count, lines.Count);

            foreach (var row in BattleRows)
            {
                var line = lines.Single(l => l.TrimStart().StartsWith(row.Key + " =", StringComparison.Ordinal));
                var expected = row.Key.StartsWith("warlord_", StringComparison.Ordinal) ? "next spawn"
                    : new[] { B.ArmyAwarenessRange, B.ArmyFirstSeconds, B.ArmyWaveSizeBase, B.ArmyWaveSizePerPlayer, B.ArmyWaveSizeCap }.Contains(row.Key) ? "next wave"
                    : row.Applies == SettingApplies.NextRun ? "next run" : "live";

                StringAssert.Contains(line, "  " + expected + "  <", row.Key);
            }
        }

        [TestMethod]
        public void TheListing_ShowsTheTrueWhen_OnHoldRowsToo_WithoutChangingTheirApplies()
        {
            using var rig = NewRig();

            var wave = WorldEventCommands.HoldReplies(rig.Service, new[] { "settings", "wave_size_base" }, null).Last();
            StringAssert.Contains(wave, "  next wave  <");
            Assert.AreEqual(SettingApplies.Live, Row("wave_size_base").Applies, "the framework field keeps its two values");

            var spawn = WorldEventCommands.HoldReplies(rig.Service, new[] { "settings", "finale_health" }, null).Last();
            StringAssert.Contains(spawn, "  next spawn  <");

            var run = WorldEventCommands.HoldReplies(rig.Service, new[] { "settings", "knight_count" }, null).Last();
            StringAssert.Contains(run, "  next run  <");
        }

        [TestMethod]
        public void TheListing_ShowsTheGoalsJsonValue_NotTheNotSetMarker()
        {
            using var rig = NewRig();
            rig.Json["battle.warlordKillShare"] = "0.5";
            rig.Json["battle.armyFirstSeconds"] = "10";

            var mult = WorldEventCommands.BattleReplies(rig.Service, new[] { "settings", B.WarlordKillShare }, null).Last();
            StringAssert.Contains(mult, B.WarlordKillShare + " = 0.5  (json battle.warlordKillShare)");

            var first = WorldEventCommands.BattleReplies(rig.Service, new[] { "settings", B.ArmyFirstSeconds }, null).Last();
            StringAssert.Contains(first, B.ArmyFirstSeconds + " = 10  (json battle.armyFirstSeconds)");
            Assert.IsFalse(first.Contains("not set"));

            rig.Writes.Clear();
            var export = WorldEventCommands.BattleReplies(rig.Service, new[] { "export", "t", "--all" }, null);
            Assert.AreEqual(0, rig.Writes.Count);
            Assert.IsFalse(export.Any(l => l.Contains("Not exported")), string.Join(" | ", export));
            var preset = rig.Service.BuildPreset(WorldEventSettingsRegistry.BattleScope, "t", true);
            Assert.AreEqual("0", preset.Settings[B.WarlordKillShare], "an export of an unset row stays its unset marker, never the JSON value");
            Assert.AreEqual("-1", preset.Settings[B.ArmyFirstSeconds]);
        }

        [TestMethod]
        public void TheDefaultServiceReadsTheJsonValue_FromTheLoadedBattleGoal()
        {
            var store = WorldEventAxisStore.Load(AxesFolder());

            Assert.AreEqual("0.5", WorldEventSettingsIo.BattleJsonValue("battle.warlordKillShare", store));
            Assert.AreEqual("75", WorldEventSettingsIo.BattleJsonValue("battle.armyAwarenessRange", store));
            Assert.AreEqual("720", WorldEventSettingsIo.BattleJsonValue("maxDurationSeconds", store));
            Assert.AreEqual("20", WorldEventSettingsIo.BattleJsonValue("battle.waveSize.cap", store));
            Assert.IsNull(WorldEventSettingsIo.BattleJsonValue("protect.count.base", store), "a Hold row has no single goal to read");
            Assert.IsNull(WorldEventSettingsIo.BattleJsonValue("bosses.perPlayer", store));
            Assert.IsNull(WorldEventSettingsIo.BattleJsonValue("battle.warlordKillShare", WorldEventAxisStore.Empty), "no Battle goal loaded");
            Assert.IsNull(WorldEventSettingsIo.BattleJsonValue("battle.warlordKillShare", null));

            var io = PooledLootSourceText.Read("Source/ACE.Server/WorldEvents/WorldEventSettingsService.cs");
            StringAssert.Contains(io, "JsonValue = path => BattleJsonValue(path, WorldEventManager.Store),");
        }

        [TestMethod]
        public void AKeyThatIsNotABattleSetting_Throws()
        {
            Assert.ThrowsExactly<ArgumentException>(() => WorldEventBattleSettingsResolver.ResolveRow(OddGoal(), "max_alive", _ => null));
            Assert.ThrowsExactly<ArgumentException>(() => WorldEventBattleSettingsResolver.ResolveRow(OddGoal(), null, _ => null));
        }

        // ---- the consumers: what the runtime path actually receives -------------------------------------------------------

        private static Creature Fighter()
        {
            var weenie = new Weenie
            {
                WeenieClassId = nextWcid++,
                WeenieType = WeenieType.Creature,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Roster Monster" } },
                PropertiesBool = new Dictionary<PropertyBool, bool> { { PropertyBool.Attackable, true } },
                PropertiesInt = new Dictionary<PropertyInt, int> { { PropertyInt.CreatureType, (int)CreatureType.Shadow }, { PropertyInt.Faction1Bits, 8 } },
                PropertiesAttribute2nd = new Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd> { [PropertyAttribute2nd.MaxHealth] = new PropertiesAttribute2nd { InitLevel = 100 } },
            };

            var creature = new Creature(weenie, new ObjectGuid(nextGuid++));
            creature.Health.Current = creature.Health.MaxValue;
            SpawnedCreatureHostility.MakeHostileToPlayers(creature);

            return creature;
        }

        [TestMethod]
        public void AnOverriddenWarlordKillShare_ReachesTheSizingTheWarlordIsMadeWith()
        {
            // The host reads def.WarlordKillShare and hands it to the sizing: the live row changes the health the warlord gets.
            var boss = new BossDef { Id = "b", NamedWcid = 5, ThroughputFloorHealth = 100000, ThroughputCapHealth = 6400000, TargetKillSeconds = 300 };

            var control = WorldEventBattleSettingsResolver.Effective(OddGoal(), _ => null);
            var set = WorldEventBattleSettingsResolver.Effective(OddGoal(), Stored((B.WarlordKillShare, "0.25")));

            Assert.AreEqual(0.75, control.WarlordKillShare, "control: nothing set uses the file's share");

            // The boss's own dials are read through the override seams; pin them to "no override" and put them back.
            var savedDouble = WorldEventOverrides.DoubleSource;
            var savedLong = WorldEventOverrides.LongSource;
            WorldEventOverrides.DoubleSource = _ => 0;
            WorldEventOverrides.LongSource = _ => 0;

            try
            {
                // 4000 hp/s x 300 s x share, over the 100000 floor.
                var a = WorldEventBattleWarlordSizing.Resolve(boss, true, true, 4000, 0, control.WarlordKillShare);
                var b = WorldEventBattleWarlordSizing.Resolve(boss, true, true, 4000, 0, set.WarlordKillShare);

                Assert.AreEqual(4000.0 * 300 * 0.75 / 100000, a.Mult, 1e-9);
                Assert.AreEqual(4000.0 * 300 * 0.25 / 100000, b.Mult, 1e-9);
                Assert.AreNotEqual(a.Mult, b.Mult);
            }
            finally
            {
                WorldEventOverrides.DoubleSource = savedDouble;
                WorldEventOverrides.LongSource = savedLong;
            }
        }

        [TestMethod]
        public void AFlatWarlordHealth_ReplacesTheSizing()
        {
            var boss = Fighter();

            var def = WorldEventBattleSettingsResolver.Effective(OddGoal(), Stored((B.WarlordHealth, "50000"), (B.WarlordKillShare, "0.9")));
            var sizing = new WorldEventBattleWarlordSizing.Result(WorldEventBattleWarlordSizing.Mode.Power, 3.0, 20000);

            WorldEventSpawner.ApplyBattleWarlordWrites(boss, sizing, def.BossHealth, 1.0f);

            Assert.AreEqual(50000u, boss.Health.MaxValue, "the flat value is the warlord's max health; the sizing is not applied on top");
            Assert.AreEqual(50000u, boss.Health.Current);
        }

        [TestMethod]
        public void AnOverriddenArmyAwarenessRange_ReachesTheEntryAndTheCreatesAwarenessRange()
        {
            DefaultPropertyManager.LoadDefaultProperties();
            var multiplier = DefaultPropertyManager.DefaultDoubleProperties["mob_awareness_range"].Item;
            PropertyManager.ModifyDouble("mob_awareness_range", multiplier);

            var def = WorldEventBattleSettingsResolver.Effective(OddGoal(), Stored((B.ArmyAwarenessRange, "60"), (B.ArmyFirstSeconds, "4")));

            var pick = new WavePick(new List<uint> { 11, 12 }, new List<uint> { 21 });
            var entries = WorldEventSpawner.BuildWaveEntries(pick, BattleSide.A, def.ArmyAwarenessRange, def.ArmyFirstSeconds);
            var entryType = typeof(WorldEventSpawner).GetNestedType("SpawnEntry", BindingFlags.NonPublic);

            Assert.IsTrue(entries.All(e => (double)entryType.GetProperty("ArmyAwarenessRange").GetValue(e) == 60.0 && (double)entryType.GetProperty("ArmyFirstSeconds").GetValue(e) == 4.0));

            var creature = Fighter();
            SpawnedCreatureHostility.StampBattleSide(creature, BattleSide.A);
            SpawnedCreatureHostility.StampBattleArmy(creature, def.ArmyAwarenessRange, def.ArmyFirstSeconds, ACE.Server.Entity.Timers.RunningTime);

            Assert.AreEqual(60.0, creature.VisualAwarenessRange.Value, 1e-9);
            Assert.AreEqual(60.0f * 60.0f, creature.VisualAwarenessRangeSq, 0.5f, "the value every wake-up and target test reads");
            Assert.AreEqual(4.0, creature.BattleArmyFirstSeconds, 1e-9);
        }

        [TestMethod]
        public void AnOverriddenWaveSize_ReachesTheSizingThemeTheWaveStepUses()
        {
            var def = WorldEventBattleSettingsResolver.Effective(OddGoal(), Stored((B.ArmyWaveSizeBase, "6"), (B.ArmyWaveSizePerPlayer, "0"), (B.ArmyWaveSizeCap, "6")));

            // The wave step sizes a pick with WithHoldSizing(def.WaveSize, maxAlive): at any audience the overridden count is what Resolve gives.
            Assert.AreEqual(6, def.WaveSize.Resolve(0));
            Assert.AreEqual(6, def.WaveSize.Resolve(30));
            Assert.AreEqual(4, OddGoal().Battle.WaveSize.Resolve(0), "control: the file's base 4");
        }

        // ---- the wiring (source pins on what needs a live world) --------------------------------------------------------

        [TestMethod]
        public void TheFactory_HandsTheResolverToBothTheObjectiveAndTheHost()
        {
            var factory = PooledLootSourceText.Read("Source/ACE.Server/WorldEvents/Objectives/WorldEventObjectiveFactory.cs");

            Assert.AreEqual(2, System.Text.RegularExpressions.Regex.Matches(factory, @"\(\) => WorldEventBattleSettingsResolver\.Effective\(goal\)").Count);
        }

        [TestMethod]
        public void TheHost_ReadsWaveAndWarlordValuesFromTheLiveDef_NeverTheShippedBlock()
        {
            var host = PooledLootSourceText.Read("Source/ACE.Server/WorldEvents/Battle/BattleEventHost.cs");

            StringAssert.Contains(host, "pick.HealthMult, live.ArmyAwarenessRange, live.ArmyFirstSeconds)");
            StringAssert.Contains(host, "theme?.WithHoldSizing(OwnedWaveSize(live.WaveSize), maxAlive)");
            StringAssert.Contains(host, "Spawner.SpawnBattleWarlord(evt, side, boss, anchor, live, sizing);");
            StringAssert.Contains(host, "evt.ResolveBattleWarlordSizing(boss, live.WarlordKillShare)");
            Assert.IsFalse(host.Contains("def.ArmyAwarenessRange"), "a wave must not read the latched block");
            Assert.IsFalse(host.Contains("def.WaveSize"));
        }

        [TestMethod]
        public void TheObjective_LatchesTheClock_AndReadsTheWaveValuesPerTick()
        {
            var objective = PooledLootSourceText.Read("Source/ACE.Server/WorldEvents/Battle/BattleObjective.cs");

            StringAssert.Contains(objective, "def = liveDef() ?? goal.Battle;");
            StringAssert.Contains(objective, "LiveDef().MaxAlivePerSide.Resolve(");
            StringAssert.Contains(objective, "LiveDef().FirstWaveDelaySeconds");
            StringAssert.Contains(objective, "live.WaveIntervalSeconds");
            StringAssert.Contains(objective, "live.BossPhaseWaveRateMultiplier");
        }

        // ---- the command ---------------------------------------------------------------------------------------------------

        private static WorldEventSettingsTestRig NewRig() => new WorldEventSettingsTestRig(WorldEventSettingsRegistry.Default.Rows);

        [TestMethod]
        public void TheBattleCommand_ListsOnlyBattleRows_InTheirOwnGroups()
        {
            using var rig = NewRig();

            var head = WorldEventCommands.BattleReplies(rig.Service, new string[0], null);
            StringAssert.Contains(head[0], "World Events battle settings");
            foreach (var group in new[] { "battle_warlords", "battle_timers", "battle_armies" })
                StringAssert.Contains(head[0], group);
            Assert.IsFalse(head[0].Contains("knights"), "no Hold group appears in the Battle listing");
            StringAssert.Contains(head.Last(), "/worldevent battle settings");

            var all = WorldEventCommands.BattleReplies(rig.Service, new[] { "settings", "all" }, null);
            Assert.AreEqual(BattleRows.Count + 1, all.Count, "a title and one line per Battle row");
            Assert.IsFalse(all.Any(l => l.Contains("world_events_hold_")));

            var group1 = WorldEventCommands.BattleReplies(rig.Service, new[] { "settings", "battle_timers" }, null);
            Assert.AreEqual(5, group1.Count);
        }

        [TestMethod]
        public void TheBattleCommand_SetsABattleKey_AndRefusesEveryGlobalAndHoldKey()
        {
            using var rig = NewRig();

            var ok = WorldEventCommands.BattleReplies(rig.Service, new[] { "set", B.DuelSeconds, "20" }, null);
            StringAssert.Contains(ok[0], B.DuelSeconds);
            Assert.AreEqual("20", rig.Values[Prop(B.DuelSeconds)]);

            rig.Writes.Clear();
            var global = WorldEventCommands.BattleReplies(rig.Service, new[] { "set", "max_alive", "5" }, null);
            StringAssert.Contains(global[0], "Not set");
            var hold = WorldEventCommands.BattleReplies(rig.Service, new[] { "set", "knight_count", "2" }, null);
            StringAssert.Contains(hold[0], "Not set");
            Assert.AreEqual(0, rig.Writes.Count, "a refused key writes nothing");

            var reverse = WorldEventCommands.SettingsReplies(rig.Service, SettingScope.Global, new[] { "set", B.DuelSeconds, "25" }, null);
            StringAssert.Contains(reverse[0], "Not set");
            var holdReverse = WorldEventCommands.HoldReplies(rig.Service, new[] { "set", B.DuelSeconds, "25" }, null);
            StringAssert.Contains(holdReverse[0], "Not set");
            Assert.AreEqual(0, rig.Writes.Count, "the global and Hold writers refuse a Battle key");
            Assert.AreEqual("20", rig.Values[Prop(B.DuelSeconds)]);
        }

        [TestMethod]
        public void TheBattleCommand_ClampsAndResets()
        {
            using var rig = NewRig();

            var clamped = WorldEventCommands.BattleReplies(rig.Service, new[] { "set", B.WarlordKillShare, "50" }, null);
            Assert.AreEqual("1", rig.Values[Prop(B.WarlordKillShare)], string.Join(" | ", clamped));

            var reset = WorldEventCommands.BattleReplies(rig.Service, new[] { "reset", B.WarlordKillShare }, null);
            Assert.AreEqual("0", rig.Values[Prop(B.WarlordKillShare)], string.Join(" | ", reset));
        }

        [TestMethod]
        public void TheWorldeventUsage_NamesTheBattleCommand()
        {
            var text = PooledLootSourceText.Read("Source/ACE.Server/Command/Handlers/WorldEventCommands.cs");

            StringAssert.Contains(text, "battle settings [group|all|set|<key>] | battle check <key> <value> | battle set <key> <value>");
            StringAssert.Contains(text, "case \"battle\":");
        }
    }
}
