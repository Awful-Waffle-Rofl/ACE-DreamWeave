using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity;
using ACE.Server.Entity.Actions;
using ACE.Server.Managers;
using ACE.Server.Managers.Market;
using ACE.Server.WorldEvents;
using ACE.Server.WorldEvents.Defs;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// WorldEventAdminService (Docs/AdminPanel/WORLD-EVENTS-START.md): the location rules, webStartable
    /// enforcement, the refusal mapping, the audit line, and a start with no Session or Player anywhere.
    ///
    /// The start/stop cases run the REAL WorldEventManager.TryStart and TryStopCurrent against a fixture
    /// store published through InitializeWith, with the announcer's broadcast and Discord sinks captured.
    /// Every run uses a positive teaser, so it stays in Idle: Stage (the landblock hold, the audience
    /// sample) only ever runs from a Tick, and no test here ticks.
    ///
    /// Each validation guard in WorldEventAdminService, and each layer of WorldEventComposer's source
    /// restriction, has a case here that fails when that guard alone is removed (mutation-checked
    /// 2026-10-04 against the guard list in the review of this change). Most pair it with a control that
    /// changes one input and passes.
    /// </summary>
    [TestClass]
    public class WorldEventAdminServiceTests
    {
        private const string EnabledKey = "world_events_enabled";
        private const string Account = "weft";
        private const uint ZaikhalCell = 0x8090000C;

        // ---- fixture: three sources at three geometry radii, ambush NOT web-startable ----

        private const string SourceTemplate = @"{{
            ""id"": ""{0}"", ""displayName"": ""{1}"", ""geometry"": ""{2}"",
            ""geometryRadius"": {3}, ""geometryPoints"": 4, ""waveIntervalSeconds"": 40.0,
            ""maxAlive"": 20, ""waveCount"": {{ ""base"": 3, ""perParticipant"": 1.5, ""cap"": 16 }},
            ""rewardRadius"": 60.0, ""compatibleGoals"": [ {4} ]{5},
            ""startFlavour"": ""x near {{anchor}}"", ""waveFlavour"": ""y"" }}";

        private static string Source(string id, string geometry, double radius, string goals, bool? webStartable) =>
            string.Format(System.Globalization.CultureInfo.InvariantCulture, SourceTemplate, id, id, geometry, radius.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture), goals,
                webStartable == null ? "" : $", \"webStartable\": {(webStartable.Value ? "true" : "false")}");

        private static string Sources(bool? ambushWebStartable = false) => "{ \"sources\": [ " + string.Join(", ",
            Source("ambush", "edges", 45.0, "\"kill_count\"", ambushWebStartable),
            Source("rift", "ring", 25.0, "\"kill_count\"", null),
            Source("element_portal_fire", "disc", 10.0, "\"kill_count\", \"kill_boss\"", null)) + " ] }";

        private const string Families =
            @"{ ""families"": [ { ""id"": ""emberwrought"", ""displayName"": ""the Emberwrought"" }, " +
            @"{ ""id"": ""frostbound"", ""displayName"": ""the Frostbound"" } ] }";

        private const string Goals = @"{ ""goals"": [
            { ""id"": ""kill_count"", ""displayName"": ""Kill Count"", ""type"": ""KillCount"",
              ""count"": { ""base"": 20, ""perParticipant"": 6, ""cap"": 150 }, ""holdSeconds"": 0,
              ""mvpRule"": ""mostKills"", ""progressTemplate"": ""{killed} of {target} slain."" },
            { ""id"": ""kill_boss"", ""displayName"": ""Slay the Champion"", ""type"": ""KillBoss"",
              ""holdSeconds"": 0, ""mvpRule"": ""killingBlowAndTopDamage"",
              ""progressTemplate"": ""The champion still stands."" } ] }";

        private const string Rewards = @"{ ""rewards"": [ {
            ""id"": ""standard"", ""displayName"": ""Hammer Crate"",
            ""successCrateWcid"": 1002600, ""consolationCrateWcid"": 1002601, ""cacheWcid"": 1002602,
            ""participantsPerCache"": 8, ""claimWindowSeconds"": 300 } ] }";

        private const string Bosses =
            @"{ ""bosses"": [ { ""id"": ""ember_boss"", ""displayName"": ""Ember Boss"", ""wcid"": 1002619 } ] }";

        // A manualOnly boss that brings its own minion family and reward profile (fixture, not shipped content).
        private const string XmasRewards = @"{ ""rewards"": [
            { ""id"": ""standard"", ""displayName"": ""Hammer Crate"", ""successCrateWcid"": 1002600, ""consolationCrateWcid"": 1002601,
              ""cacheWcid"": 1002602, ""participantsPerCache"": 8, ""claimWindowSeconds"": 300 },
            { ""id"": ""xmas"", ""displayName"": ""Present"", ""successCrateWcid"": 1002700, ""consolationCrateWcid"": 1002701,
              ""cacheWcid"": 1002702, ""participantsPerCache"": 8, ""claimWindowSeconds"": 300 } ] }";

        private const string XmasBosses =
            @"{ ""bosses"": [ { ""id"": ""ember_boss"", ""displayName"": ""Ember Boss"", ""wcid"": 1002619 }, " +
            @"{ ""id"": ""xmas_boss"", ""displayName"": ""Xmas Boss"", ""wcid"": 1002701, ""manualOnly"": true, " +
            @"""minionFamilyIds"": [ ""frostbound"" ], ""rewardId"": ""xmas"" } ] }";

        private static WorldEventAxisStore XmasStore() =>
            WorldEventAxisStore.Parse(Sources(false), Families, Goals, XmasRewards, null, XmasBosses);

        private static WorldEventAxisStore Store(bool? ambushWebStartable = false) =>
            WorldEventAxisStore.Parse(Sources(ambushWebStartable), Families, Goals, Rewards, null, Bosses);

        private static Weenie Member(uint wcid, string family, int level, bool caster)
        {
            var weenie = new Weenie
            {
                WeenieClassId = wcid,
                ClassName = "testcreature" + wcid,
                WeenieType = WeenieType.Creature,
                PropertiesBool = new Dictionary<PropertyBool, bool>
                {
                    [PropertyBool.WorldEventCreature] = true,
                    [PropertyBool.Attackable] = true
                },
                PropertiesInt = new Dictionary<PropertyInt, int>
                {
                    [PropertyInt.Level] = level,
                    [PropertyInt.WorldEventRole] = 0
                },
                PropertiesString = new Dictionary<PropertyString, string>
                {
                    [PropertyString.WorldEventFamily] = family,
                    [PropertyString.Name] = "Test Creature " + wcid
                }
            };

            if (caster)
                weenie.PropertiesSpellBook = new Dictionary<int, float> { [157] = 1.0f };

            return weenie;
        }

        private static WorldEventCatalog Catalog() => WorldEventCatalogBuilder.Build(new List<Weenie>
        {
            Member(1002604, "emberwrought", 20, true),
            Member(1002605, "frostbound", 30, false)
        }, out _);

        private static WorldEventLocationBody Location(double x = 96, double y = 96, uint cell = ZaikhalCell, long realm = 0, string label = "Zaikhal") =>
            new WorldEventLocationBody
            {
                Label = label, RealmId = realm, Cell = cell,
                X = x, Y = y, Z = 124, Qw = 1, Qx = 0, Qy = 0, Qz = 0
            };

        private static WorldEventStartBody Body(string source = "element_portal_fire", string goal = "kill_count",
            string boss = null, string family = "emberwrought", WorldEventLocationBody location = null, int? teaser = 60) =>
            new WorldEventStartBody
            {
                SourceId = source,
                GoalId = goal,
                BossId = boss,
                FamilyIds = family == null ? new List<string>() : new List<string> { family },
                TeaserSeconds = teaser,
                Location = location ?? Location()
            };

        private static bool RealmZeroOnly(ushort id) => id == 0;

        // ---- harness state ----

        private WorldEventAxisStore savedStore;
        private WorldEventCatalog savedCatalog;
        private Action<string> savedBroadcast;
        private Action<string> savedRelay;
        private List<string> broadcasts;
        private List<(string actor, string message)> audits;
        private int nearCount;

        [TestInitialize]
        public void Setup()
        {
            savedStore = WorldEventManager.Store;
            savedCatalog = WorldEventManager.Catalog;
            savedBroadcast = WorldEventAnnouncer.BroadcastSink;
            savedRelay = WorldEventAnnouncer.DiscordRelaySink;

            broadcasts = new List<string>();
            audits = new List<(string, string)>();
            nearCount = 0;

            WorldEventAnnouncer.BroadcastSink = broadcasts.Add;
            WorldEventAnnouncer.DiscordRelaySink = _ => { };

            WorldEventManager.InitializeWith(() => (Store(), Catalog()));
            PropertyManager.ModifyBool(EnabledKey, true);
        }

        [TestCleanup]
        public void Teardown()
        {
            try
            {
                WorldEventManager.StopCurrent(WorldEventOutcome.AbortedAdmin, "test cleanup");
            }
            finally
            {
                PropertyManager.ModifyBool(EnabledKey, false);
                WorldEventManager.InitializeWith(() => (savedStore, savedCatalog));
                WorldEventAnnouncer.BroadcastSink = savedBroadcast;
                WorldEventAnnouncer.DiscordRelaySink = savedRelay;
            }
        }

        private WorldEventAdminService Service(Action<IAction> enqueue = null, Func<ushort, bool> realms = null) =>
            new WorldEventAdminService(enqueue ?? (a => a.Act()), (actor, message) => audits.Add((actor, message)),
                TimeSpan.FromSeconds(5), realms ?? RealmZeroOnly, (_, _) => nearCount, () => 0, () => 180);

        private static string Json(object body) => JsonSerializer.Serialize(body, MarketApiHost.Json);

        private static JsonElement Parse(object body) => JsonDocument.Parse(Json(body)).RootElement.Clone();

        // ---- location validation (pure) ----

        private static bool Validate(WorldEventLocationBody location, Func<ushort, bool> realms, out Position position, out string reason) =>
            WorldEventAdminService.TryValidateLocation(location, realms, out position, out _, out reason);

        [TestMethod]
        public void Location_IndoorCell_IsRefused_OutdoorLowWordAccepted()
        {
            Assert.IsFalse(Validate(Location(cell: 0x80900100), RealmZeroOnly, out _, out var reason), "low word 0x0100 is an indoor cell");
            StringAssert.Contains(reason, "outdoor");

            Assert.IsTrue(Validate(Location(cell: 0x809000FF), RealmZeroOnly, out _, out _), "low word 0x00FF is below 0x0100 and must pass");
        }

        [TestMethod]
        public void Location_NaN_IsRefused_FiniteAccepted()
        {
            var location = Location();
            location.X = double.NaN;

            Assert.IsFalse(Validate(location, RealmZeroOnly, out _, out var reason));
            StringAssert.Contains(reason, "location.x");

            location.X = 96;
            Assert.IsTrue(Validate(location, RealmZeroOnly, out _, out _));
        }

        [TestMethod]
        public void Location_FloatOverflow_IsRefused()
        {
            var location = Location();
            location.Z = 1e39;  // finite as a double, infinity as the float a Position holds

            Assert.IsFalse(Validate(location, RealmZeroOnly, out _, out var reason));
            StringAssert.Contains(reason, "location.z");
        }

        [TestMethod]
        public void Location_X192_IsRefused_JustBelowAccepted()
        {
            Assert.IsFalse(Validate(Location(x: 192), RealmZeroOnly, out _, out var reason));
            StringAssert.Contains(reason, "[0, 192)");

            Assert.IsTrue(Validate(Location(x: 191.99), RealmZeroOnly, out _, out _));
        }

        [TestMethod]
        public void Location_UnknownRealm_IsRefused_KnownRealmAcceptedWithItsInstance()
        {
            Assert.IsFalse(Validate(Location(realm: 7), RealmZeroOnly, out _, out var reason));
            StringAssert.Contains(reason, "realm_id 7");

            Assert.IsTrue(Validate(Location(realm: 7), id => id == 0 || id == 7, out var position, out _));
            Assert.AreEqual(Position.InstanceIDFromVars(7, 0, false), position.Instance, "the instance is the realm's default instance");
            Assert.AreEqual(0x00070000u, position.Instance);

            Assert.IsTrue(Validate(Location(realm: 0), RealmZeroOnly, out var realm0, out _));
            Assert.AreEqual(0u, realm0.Instance, "realm 0 is instance 0");
        }

        [TestMethod]
        public void Location_Label_ControlCharacterOrTooLong_IsRefused()
        {
            Assert.IsFalse(Validate(Location(label: "Zai\u0007khal"), RealmZeroOnly, out _, out _), "a control character");
            Assert.IsFalse(Validate(Location(label: "Zai\u200Bkhal"), RealmZeroOnly, out _, out _), "an invisible formatting character");
            Assert.IsFalse(Validate(Location(label: new string('a', WorldEventAdminService.LabelMaxLength + 1)), RealmZeroOnly, out _, out _));

            Assert.IsTrue(Validate(Location(label: new string('a', WorldEventAdminService.LabelMaxLength)), RealmZeroOnly, out _, out _));
        }

        private static SourceThemeDef Def(string id) => Store().Sources[id];

        [TestMethod]
        public void EdgeMargin_IsRadiusPlus2ForDisc_PlusJitterForRingAndEdges()
        {
            Assert.AreEqual(10f + WorldEventAdminService.EdgeMarginMeters, WorldEventAdminService.EdgeMarginFor(Def("element_portal_fire")), "disc");
            Assert.AreEqual(25f + WorldEventAdminService.EdgeMarginMeters + WorldEventGeometry.DefaultJitterMetres,
                WorldEventAdminService.EdgeMarginFor(Def("rift")), "ring");
            Assert.AreEqual(45f + WorldEventAdminService.EdgeMarginMeters + WorldEventGeometry.DefaultJitterMetres,
                WorldEventAdminService.EdgeMarginFor(Def("ambush")), "edges");

            var single = Def("element_portal_fire");
            single.GeometryKind = SourceGeometry.Single;
            Assert.AreEqual(10f + WorldEventAdminService.EdgeMarginMeters, WorldEventAdminService.EdgeMarginFor(single), "single");
        }

        [TestMethod]
        public void FitsLandblock_EveryEdgeIsChecked_AndTheBoundaryIsInclusive()
        {
            // A disc of radius 10 needs 12 m of clearance.
            var margin = WorldEventAdminService.EdgeMarginFor(Def("element_portal_fire"));

            Assert.IsTrue(WorldEventAdminService.FitsLandblock(96, 96, margin), "control: the centre fits");

            Assert.IsTrue(WorldEventAdminService.FitsLandblock(12, 96, margin), "near x, exactly on the margin");
            Assert.IsFalse(WorldEventAdminService.FitsLandblock(11.99, 96, margin), "near x");
            Assert.IsTrue(WorldEventAdminService.FitsLandblock(180, 96, margin), "far x, exactly on the margin");
            Assert.IsFalse(WorldEventAdminService.FitsLandblock(180.5, 96, margin), "far x");
            Assert.IsTrue(WorldEventAdminService.FitsLandblock(96, 12, margin), "near y, exactly on the margin");
            Assert.IsFalse(WorldEventAdminService.FitsLandblock(96, 11.99, margin), "near y");
            Assert.IsTrue(WorldEventAdminService.FitsLandblock(96, 180, margin), "far y, exactly on the margin");
            Assert.IsFalse(WorldEventAdminService.FitsLandblock(96, 180.5, margin), "far y");
        }

        [TestMethod]
        public void Margin_RingSource_RefusedAtRadiusPlus3_AcceptedAtRadiusPlus4_01()
        {
            var store = Store();

            // rift is a ring of radius 25. radius + 3 clears the 2 m base but not the 2 m of jitter.
            var refused = WorldEventAdminService.TryBuildRequest(Body(source: "rift", location: Location(x: 28)), store,
                RealmZeroOnly, 180, "t", out _, out _);
            Assert.AreEqual(MarketError.InvalidLocation, refused?.Error);

            var accepted = WorldEventAdminService.TryBuildRequest(Body(source: "rift", location: Location(x: 29.01)), store,
                RealmZeroOnly, 180, "t", out _, out _);
            Assert.IsNull(accepted, accepted?.Reason);
        }

        [TestMethod]
        public void Margin_DiscSource_AcceptedAtRadiusPlus2_01()
        {
            var accepted = WorldEventAdminService.TryBuildRequest(Body(source: "element_portal_fire", location: Location(x: 12.01)), Store(),
                RealmZeroOnly, 180, "t", out _, out _);
            Assert.IsNull(accepted, accepted?.Reason);
        }

        [TestMethod]
        public void Catalog_PublishesEachSourcesEdgeMargin()
        {
            var sources = Parse(Service().Catalog().Body).GetProperty("sources").EnumerateArray()
                .ToDictionary(s => s.GetProperty("id").GetString(), s => s.GetProperty("edge_margin_meters").GetSingle());

            Assert.AreEqual(12f, sources["element_portal_fire"]);
            Assert.AreEqual(29f, sources["rift"]);
        }

        // A disc of geometry radius 25 that declares clearanceRadius 0 (the sky_rift shape).
        private static string OverheadSources() => "{ \"sources\": [ " + string.Join(", ",
            Source("sky", "disc", 25.0, "\"kill_count\"", null).Replace("\"geometryPoints\"", "\"clearanceRadius\": 0.0, \"geometryPoints\""),
            Source("rift", "ring", 25.0, "\"kill_count\"", null)) + " ] }";

        [TestMethod]
        public void EdgeMargin_UsesClearanceRadius_NotGeometryRadius()
        {
            var store = WorldEventAxisStore.Parse(OverheadSources(), Families, Goals, Rewards, null, Bosses);

            Assert.AreEqual(WorldEventAdminService.EdgeMarginMeters, WorldEventAdminService.EdgeMarginFor(store.Sources["sky"]), "clearance 0 leaves only the base margin");
            Assert.AreEqual(2f, WorldEventAdminService.EdgeMarginFor(store.Sources["sky"]));
            Assert.AreEqual(25f + WorldEventAdminService.EdgeMarginMeters + WorldEventGeometry.DefaultJitterMetres,
                WorldEventAdminService.EdgeMarginFor(store.Sources["rift"]), "a source with no clearanceRadius is unchanged");
        }

        [TestMethod]
        public void Margin_ZeroClearanceSource_AcceptedWhereSameSizedRingIsRefused()
        {
            var store = WorldEventAxisStore.Parse(OverheadSources(), Families, Goals, Rewards, null, Bosses);

            Assert.IsNull(WorldEventAdminService.TryBuildRequest(Body(source: "sky", location: Location(x: 3)), store,
                RealmZeroOnly, 180, "t", out _, out _), "sky: 3 m from the edge clears a 2 m margin");
            Assert.IsNotNull(WorldEventAdminService.TryBuildRequest(Body(source: "rift", location: Location(x: 3)), store,
                RealmZeroOnly, 180, "t", out _, out _), "control: the ring still needs its full radius");
        }

        [TestMethod]
        public void Catalog_PublishesClearanceRadiusBesideGeometryRadius()
        {
            WorldEventManager.InitializeWith(() => (WorldEventAxisStore.Parse(OverheadSources(), Families, Goals, Rewards, null, Bosses), Catalog()));

            var sources = Parse(Service().Catalog().Body).GetProperty("sources").EnumerateArray()
                .ToDictionary(s => s.GetProperty("id").GetString());

            Assert.AreEqual(0f, sources["sky"].GetProperty("clearance_radius").GetSingle());
            Assert.AreEqual(25f, sources["sky"].GetProperty("geometry_radius").GetSingle());
            Assert.AreEqual(2f, sources["sky"].GetProperty("edge_margin_meters").GetSingle());
            Assert.AreEqual(25f, sources["rift"].GetProperty("clearance_radius").GetSingle());
        }

        [TestMethod]
        public void Margin_PinnedSource_RefusedAtRadius25_AcceptedAtRadius10_SamePoint()
        {
            var store = Store();

            var refused = WorldEventAdminService.TryBuildRequest(Body(source: "rift", location: Location(x: 20)), store,
                RealmZeroOnly, 180, "t", out _, out _);

            Assert.IsNotNull(refused);
            Assert.AreEqual(MarketError.InvalidLocation, refused.Error);
            StringAssert.Contains(refused.Reason, "rift");

            var accepted = WorldEventAdminService.TryBuildRequest(Body(source: "element_portal_fire", location: Location(x: 20)), store,
                RealmZeroOnly, 180, "t", out var request, out _);

            Assert.IsNull(accepted, accepted?.Reason);
            Assert.AreEqual("element_portal_fire", request.SourceId);
        }

        // ---- webStartable ----

        [TestMethod]
        public void ShippedSources_AmbushIsTheOnlyNonWebStartableSource()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);

            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Content", "events", "axes", "sources.json")))
                dir = dir.Parent;

            Assert.IsNotNull(dir, $"could not find Content/events/axes/sources.json by walking up from {AppContext.BaseDirectory}");

            var json = File.ReadAllText(Path.Combine(dir.FullName, "Content", "events", "axes", "sources.json"));
            var store = WorldEventAxisStore.Parse(json, null, null, null, null);

            Assert.IsTrue(store.Sources.ContainsKey("ambush"));
            Assert.IsFalse(store.Sources["ambush"].WebStartable, "sources.json must ship ambush with webStartable false");

            // battlefield is NOT an opt-out any more: the Battle rolls like every other option, on the web panel too.
            Assert.IsTrue(store.Sources["battlefield"].WebStartable, "sources.json must ship battlefield web-startable");

            foreach (var source in store.Sources.Values.Where(s => s.Id != "ambush"))
                Assert.IsTrue(source.WebStartable, $"{source.Id} has no webStartable key and must default to true");
        }

        [TestMethod]
        public void Catalog_OmitsANonWebStartableSource_AndIncludesItWhenTheFlagIsAbsent()
        {
            var ids = SourceIds(Parse(Service().Catalog().Body));

            CollectionAssert.DoesNotContain(ids, "ambush");
            CollectionAssert.Contains(ids, "element_portal_fire");
            CollectionAssert.Contains(ids, "rift");

            // Same store with ambush's flag simply absent: the default (true) puts it back.
            WorldEventManager.InitializeWith(() => (Store(ambushWebStartable: null), Catalog()));

            CollectionAssert.Contains(SourceIds(Parse(Service().Catalog().Body)), "ambush");
        }

        private static List<string> SourceIds(JsonElement catalog) =>
            catalog.GetProperty("sources").EnumerateArray().Select(s => s.GetProperty("id").GetString()).ToList();

        private static List<string> GoalIds(JsonElement catalog) =>
            catalog.GetProperty("goals").EnumerateArray().Select(g => g.GetProperty("id").GetString()).ToList();

        private static WorldEventAxisStore ShippedStore()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);

            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Content", "events", "axes", "goals.json")))
                dir = dir.Parent;

            Assert.IsNotNull(dir, $"Could not find Content/events/axes/goals.json by walking up from {AppContext.BaseDirectory}");

            return WorldEventAxisStore.Load(Path.Combine(dir.FullName, "Content", "events", "axes"));
        }

        /// <summary>
        /// The web Admin panel offers World Events Hold through the shipped envoy_muster source, and only while
        /// world_events_hold_enabled is on: off, both the source (it offers nothing else) and defend_envoys are left out.
        /// </summary>
        [TestMethod]
        public void Catalog_OffersEnvoyMusterAndDefendEnvoys_OnlyWhileHoldIsOn()
        {
            var store = ShippedStore();
            var saved = WorldEventComposer.HoldEnabledReader;

            try
            {
                WorldEventManager.InitializeWith(() => (store, Catalog()));

                WorldEventComposer.HoldEnabledReader = _ => true;
                var on = Parse(Service().Catalog().Body);

                CollectionAssert.Contains(SourceIds(on), "envoy_muster");
                CollectionAssert.Contains(GoalIds(on), "defend_envoys");

                var muster = on.GetProperty("sources").EnumerateArray().Single(s => s.GetProperty("id").GetString() == "envoy_muster");
                CollectionAssert.AreEqual(new[] { "defend_envoys" },
                    muster.GetProperty("compatible_goals").EnumerateArray().Select(g => g.GetString()).ToArray());
                Assert.AreEqual(0.0, muster.GetProperty("clearance_radius").GetDouble(), "a Hold run places its own scene; the source claims no room");

                WorldEventComposer.HoldEnabledReader = _ => false;
                var off = Parse(Service().Catalog().Body);

                CollectionAssert.DoesNotContain(SourceIds(off), "envoy_muster");
                CollectionAssert.DoesNotContain(GoalIds(off), "defend_envoys");
                CollectionAssert.Contains(SourceIds(off), "rift", "the switch hides Hold only");
                CollectionAssert.Contains(GoalIds(off), "kill_count", "the switch hides Hold only");
            }
            finally
            {
                WorldEventComposer.HoldEnabledReader = saved;
            }
        }

        /// <summary>
        /// A source offering a Hold goal AND another goal stays in the catalog while the switch is off, listing only the
        /// other goal (no shipped web source is mixed; the shipped store is loaded fresh and rift given defend_envoys here).
        /// </summary>
        [TestMethod]
        public void Catalog_MixedSource_SwitchOff_KeepsTheSource_WithoutTheHoldGoal()
        {
            var store = ShippedStore();
            store.Sources["rift"].CompatibleGoals.Add("defend_envoys");
            var saved = WorldEventComposer.HoldEnabledReader;

            try
            {
                WorldEventManager.InitializeWith(() => (store, Catalog()));
                WorldEventComposer.HoldEnabledReader = _ => false;

                var rift = Parse(Service().Catalog().Body).GetProperty("sources").EnumerateArray()
                    .Single(s => s.GetProperty("id").GetString() == "rift");
                var goals = rift.GetProperty("compatible_goals").EnumerateArray().Select(g => g.GetString()).ToList();

                CollectionAssert.DoesNotContain(goals, "defend_envoys");
                CollectionAssert.Contains(goals, "destroy_source");
            }
            finally
            {
                WorldEventComposer.HoldEnabledReader = saved;
            }
        }

        /// <summary>A web start pinned to a Hold goal refuses a pinned boss (Hold brings its own finale boss); none or blank is accepted.</summary>
        [TestMethod]
        public void HoldGoal_RefusesAPinnedBoss_AcceptsNoneOrBlank()
        {
            var store = ShippedStore();

            foreach (var boss in new[] { "family_champion", "auto" })
            {
                var refused = WorldEventAdminService.TryBuildRequest(Body(source: "envoy_muster", goal: "defend_envoys", boss: boss), store,
                    RealmZeroOnly, 180, "t", out _, out _);

                Assert.AreEqual(MarketError.WorldEventRefused, refused?.Error, boss);
                StringAssert.Contains(refused.Reason, "finale boss", boss);
            }

            foreach (var boss in new[] { null, "none" })
            {
                var accepted = WorldEventAdminService.TryBuildRequest(Body(source: "envoy_muster", goal: "defend_envoys", boss: boss), store,
                    RealmZeroOnly, 180, "t", out _, out _);

                Assert.IsNull(accepted, $"{boss ?? "blank"}: {accepted?.Reason}");
            }
        }

        private static WorldEventStartBody BattleBody(string boss = null, params string[] families)
        {
            var body = Body(source: "battlefield", goal: "battle", boss: boss, family: null);
            body.FamilyIds = families.ToList();
            return body;
        }

        /// <summary>
        /// The Battle is web-startable now. A pinned web start names exactly two families and no boss, in web-field wording
        /// (the composer's own refusals say "--family a,b" and "--boss"); a random request is not refused here.
        /// </summary>
        [TestMethod]
        public void BattleGoal_WebStart_AcceptsTwoFamilies_RefusesOneFamily_AndAPinnedBoss_InWebWording()
        {
            var store = ShippedStore();

            Assert.IsNull(WorldEventAdminService.TryBuildRequest(BattleBody(null, "emberwrought", "frostbound"), store, RealmZeroOnly, 180, "t", out var request, out _));
            CollectionAssert.Contains(request.AllowedSourceIds.ToList(), "battlefield");
            Assert.IsNull(WorldEventAdminService.TryBuildRequest(BattleBody("none", "emberwrought", "frostbound"), store, RealmZeroOnly, 180, "t", out _, out _));

            var one = WorldEventAdminService.TryBuildRequest(BattleBody(null, "emberwrought"), store, RealmZeroOnly, 180, "t", out _, out _);
            Assert.AreEqual(MarketError.WorldEventRefused, one?.Error);
            StringAssert.Contains(one.Reason, "family_ids needs exactly two families");
            Assert.IsFalse(one.Reason.Contains("--"), one.Reason);

            foreach (var boss in new[] { "family_champion", "auto" })
            {
                var refused = WorldEventAdminService.TryBuildRequest(BattleBody(boss, "emberwrought", "frostbound"), store, RealmZeroOnly, 180, "t", out _, out _);

                Assert.AreEqual(MarketError.WorldEventRefused, refused?.Error, boss);
                StringAssert.Contains(refused.Reason, "warlords", boss);
                StringAssert.Contains(refused.Reason, "boss_id", boss);
                Assert.IsFalse(refused.Reason.Contains("--"), refused.Reason);
            }

            // A random request carrying a boss_id is not refused by the web guard (the composer skips the Battle for it).
            var random = BattleBody("family_champion", "emberwrought");
            random.Random = true;
            Assert.IsNull(WorldEventAdminService.TryBuildRequest(random, store, RealmZeroOnly, 180, "t", out _, out _));
        }

        [TestMethod]
        public void BattleGoal_WebPreview_OfATwoFamilyStart_ResolvesWithoutStagingARun()
        {
            WorldEventManager.InitializeWith(() => (ShippedStore(), Catalog()));

            var service = Service();
            var preview = service.Preview(BattleBody(null, "emberwrought", "frostbound"));

            Assert.AreEqual(MarketError.None, preview.Error, preview.Reason);
            Assert.IsNull(WorldEventManager.Current, "preview stages nothing");

            var json = Parse(preview.Body);
            Assert.AreEqual("battlefield", json.GetProperty("source_id").GetString());
            Assert.AreEqual(2, json.GetProperty("family_ids").GetArrayLength());

            var refused = service.Preview(BattleBody(null, "emberwrought"));
            Assert.AreEqual(MarketError.WorldEventRefused, refused.Error);
            StringAssert.Contains(refused.Reason, "family_ids needs exactly two families");
        }

        /// <summary>
        /// envoy_muster is web-startable and fits at a spot too close to the landblock edge for ambush (whose 45 m edges
        /// geometry is why ambush stays off the web): the Hold start-spot rule, not the source, picks where the run stands.
        /// </summary>
        [TestMethod]
        public void EnvoyMuster_IsWebStartable_AndFitsWhereAmbushDoesNot()
        {
            var store = ShippedStore();
            var muster = store.Sources["envoy_muster"];
            var x = WorldEventAdminService.EdgeMarginFor(muster) + 0.01;

            Assert.IsTrue(muster.WebStartable);
            Assert.IsFalse(store.Sources["ambush"].WebStartable, "ambush stays off the web");
            Assert.IsFalse(WorldEventAdminService.SourceFits(x, 96, store.Sources["ambush"]), "precondition: ambush cannot stand here");

            var accepted = WorldEventAdminService.TryBuildRequest(Body(source: "envoy_muster", goal: "defend_envoys", location: Location(x: x)), store,
                RealmZeroOnly, 180, "t", out var request, out _);

            Assert.IsNull(accepted, accepted?.Reason);
            CollectionAssert.Contains(request.AllowedSourceIds.ToList(), "envoy_muster");
        }

        /// <summary>
        /// World Events Hold H6: the catalog's goals are the goals its (web-startable) sources offer, so a goal listed only by
        /// a non-web source is never a dead choice in the panel.
        /// </summary>
        [TestMethod]
        public void Catalog_ListsOnlyTheGoalsItsSourcesOffer()
        {
            const string goals = @"{ ""goals"": [
                { ""id"": ""kill_count"", ""displayName"": ""Kill Count"", ""type"": ""KillCount"",
                  ""count"": { ""base"": 20, ""perParticipant"": 6, ""cap"": 150 }, ""holdSeconds"": 0,
                  ""mvpRule"": ""mostKills"", ""progressTemplate"": ""{killed} of {target} slain."" },
                { ""id"": ""lonely"", ""displayName"": ""Lonely"", ""type"": ""KillCount"",
                  ""count"": { ""base"": 20, ""perParticipant"": 6, ""cap"": 150 }, ""holdSeconds"": 0,
                  ""mvpRule"": ""mostKills"", ""progressTemplate"": ""{killed} of {target} slain."" },
                { ""id"": ""kill_boss"", ""displayName"": ""Slay the Champion"", ""type"": ""KillBoss"",
                  ""holdSeconds"": 0, ""mvpRule"": ""killingBlowAndTopDamage"",
                  ""progressTemplate"": ""The champion still stands."" } ] }";

            string SourcesWith(bool? ambushWeb) => "{ \"sources\": [ " + string.Join(", ",
                Source("ambush", "edges", 45.0, "\"kill_count\", \"lonely\"", ambushWeb),
                Source("element_portal_fire", "disc", 10.0, "\"kill_count\", \"kill_boss\"", null)) + " ] }";

            WorldEventManager.InitializeWith(() => (WorldEventAxisStore.Parse(SourcesWith(false), Families, goals, Rewards, null, Bosses), Catalog()));

            var ids = GoalIds(Parse(Service().Catalog().Body));
            CollectionAssert.AreEquivalent(new[] { "kill_count", "kill_boss" }, ids, "lonely is offered only by the non-web ambush");

            WorldEventManager.InitializeWith(() => (WorldEventAxisStore.Parse(SourcesWith(null), Families, goals, Rewards, null, Bosses), Catalog()));

            CollectionAssert.Contains(GoalIds(Parse(Service().Catalog().Body)), "lonely", "a web-startable source offering it puts it back");
        }

        [TestMethod]
        public void Catalog_CarriesLimitsFromTheSharedConstants_AndTheAutoBoss()
        {
            var catalog = Parse(Service().Catalog().Body);
            var limits = catalog.GetProperty("limits");

            Assert.AreEqual(WorldEvent.MaxTeaserLeadSeconds, limits.GetProperty("teaser_max_seconds").GetInt32());
            Assert.AreEqual(180, limits.GetProperty("teaser_default_seconds").GetInt32());
            Assert.AreEqual(WorldEvent.DefaultMinDurationSeconds, limits.GetProperty("min_duration_default_seconds").GetInt32());
            Assert.AreEqual(WorldEvent.DefaultMaxDurationSeconds, limits.GetProperty("max_duration_seconds").GetInt32());
            Assert.AreEqual(WorldEventComposer.MaxComposedFamilies, limits.GetProperty("max_families").GetInt32());

            var bossIds = catalog.GetProperty("bosses").EnumerateArray().Select(b => b.GetProperty("id").GetString()).ToList();
            CollectionAssert.Contains(bossIds, "auto");
            CollectionAssert.Contains(bossIds, "none");
            CollectionAssert.Contains(bossIds, "ember_boss");

            var familyIds = catalog.GetProperty("families").EnumerateArray().Select(f => f.GetProperty("id").GetString()).ToList();
            CollectionAssert.AreEquivalent(new[] { "emberwrought", "frostbound" }, familyIds);
        }

        [TestMethod]
        public void Start_PinnedAmbush_IsRefused_PinnedFireStarts()
        {
            var service = Service();

            var refused = service.Start(Body(source: "ambush"), Account);
            Assert.AreEqual(MarketError.SourceNotWebStartable, refused.Error);
            Assert.IsNull(WorldEventManager.Current, "a refused start stages nothing");

            var preview = service.Preview(Body(source: "ambush"));
            Assert.AreEqual(MarketError.SourceNotWebStartable, preview.Error, "preview refuses it too");

            var started = service.Start(Body(source: "element_portal_fire"), Account);
            Assert.AreEqual(MarketError.None, started.Error, started.Reason);
        }

        [TestMethod]
        public void Random_NeverResolvesToAmbush_ButCanWhenUnrestricted()
        {
            var store = Store();
            var catalog = Catalog();

            // The centre of the block: ambush's 45 m geometry FITS here, so only webStartable keeps it out.
            var body = Body(source: null, goal: null, family: null);
            body.Random = true;

            var refused = WorldEventAdminService.TryBuildRequest(body, store, RealmZeroOnly, 180, "t", out var request, out _);
            Assert.IsNull(refused, refused?.Reason);
            CollectionAssert.DoesNotContain(request.AllowedSourceIds.ToList(), "ambush");

            var restrictedSources = new HashSet<string>();
            var unrestrictedSources = new HashSet<string>();

            for (var seed = 0; seed < 300; seed++)
            {
                Assert.IsTrue(WorldEventComposer.TryCompose(store, catalog, request, out var composition, out var error, new Random(seed)), error);
                restrictedSources.Add(composition.Source.Id);

                request.AllowedSourceIds = null;
                Assert.IsTrue(WorldEventComposer.TryCompose(store, catalog, request, out var open, out error, new Random(seed)), error);
                unrestrictedSources.Add(open.Source.Id);

                WorldEventAdminService.TryBuildRequest(body, store, RealmZeroOnly, 180, "t", out request, out _);
            }

            CollectionAssert.DoesNotContain(restrictedSources.ToList(), "ambush");
            CollectionAssert.Contains(unrestrictedSources.ToList(), "ambush",
                "control: the same search with no restriction must be able to reach ambush, or the assertion above proves nothing");
        }

        [TestMethod]
        public void Random_OnlyPicksASourceThatFitsTheLocation()
        {
            var store = Store();
            var catalog = Catalog();

            var body = Body(source: null, goal: null, family: null, location: Location(x: 20));
            body.Random = true;

            Assert.IsNull(WorldEventAdminService.TryBuildRequest(body, store, RealmZeroOnly, 180, "t", out var request, out _));
            CollectionAssert.AreEqual(new[] { "element_portal_fire" }, request.AllowedSourceIds.ToList(), "rift (25 m) does not fit at x = 20");

            for (var seed = 0; seed < 100; seed++)
            {
                Assert.IsTrue(WorldEventComposer.TryCompose(store, catalog, request, out var composition, out var error, new Random(seed)), error);
                Assert.AreEqual("element_portal_fire", composition.Source.Id);
            }

            // At x = 10 nothing fits (even 10 m needs 12), so a random start is refused up front.
            var nothing = Body(source: null, goal: null, family: null, location: Location(x: 10));
            nothing.Random = true;

            var refused = WorldEventAdminService.TryBuildRequest(nothing, store, RealmZeroOnly, 180, "t", out _, out _);
            Assert.AreEqual(MarketError.InvalidLocation, refused?.Error);
        }

        // ---- the in-game path is unchanged ----

        [TestMethod]
        public void InGameRequest_KeepsAnchorHere_AndCanStillComposeAmbush()
        {
            var request = new WorldEventRequest
            {
                SourceId = "ambush",
                FamilyId = "emberwrought",
                GoalId = "kill_count",
                AnchorPosition = new Position(ZaikhalCell, 96, 96, 124, 0, 0, 0, 1, 0),
                AnchorLabel = "Zaikhal (13.6N, 0.8E)"
            };

            Assert.IsTrue(WorldEventComposer.TryCompose(Store(), Catalog(), request, out var composition, out var error), error);
            Assert.AreEqual(WorldEventComposer.HereAnchorId, composition.Anchor.Id);
            Assert.AreEqual("ambush", composition.Source.Id, "webStartable never gates an in-game start");
        }

        // ---- refusal mapping through the real manager ----

        [TestMethod]
        public void TryStart_ReportsRefusalsAsAnEnum()
        {
            var request = new WorldEventRequest
            {
                SourceId = "element_portal_fire", FamilyId = "emberwrought", GoalId = "kill_count",
                AnchorPosition = new Position(ZaikhalCell, 96, 96, 124, 0, 0, 0, 1, 0), TeaserLeadSeconds = 60
            };

            PropertyManager.ModifyBool(EnabledKey, false);
            Assert.IsFalse(WorldEventManager.TryStart(request, out _, out _, out var refusal));
            Assert.AreEqual(WorldEventStartRefusal.Disabled, refusal);

            PropertyManager.ModifyBool(EnabledKey, true);

            request.MinDurationSeconds = WorldEvent.DefaultMaxDurationSeconds;
            Assert.IsFalse(WorldEventManager.TryStart(request, out _, out _, out refusal));
            Assert.AreEqual(WorldEventStartRefusal.InvalidDurations, refusal);
            request.MinDurationSeconds = WorldEvent.DefaultMinDurationSeconds;

            request.FamilyId = "no_such_family";
            Assert.IsFalse(WorldEventManager.TryStart(request, out _, out _, out refusal));
            Assert.AreEqual(WorldEventStartRefusal.CompositionFailed, refusal);
            request.FamilyId = "emberwrought";

            Assert.IsTrue(WorldEventManager.TryStart(request, out var evt, out var error, out refusal), error);
            Assert.AreEqual(WorldEventStartRefusal.None, refusal);

            Assert.IsFalse(WorldEventManager.TryStart(request, out _, out _, out refusal, out var runningRunId));
            Assert.AreEqual(WorldEventStartRefusal.AlreadyRunning, refusal);
            Assert.AreEqual(evt.RunId, runningRunId);

            // The original three-out signature still answers exactly as before.
            Assert.IsFalse(WorldEventManager.TryStart(request, out _, out var legacyError));
            StringAssert.Contains(legacyError, "already running");
        }

        /// <summary>
        /// World Events Hold H0: TryStart applies the goal's start-spot rule after composing and before building the run. A
        /// rule that refuses ends the start as CompositionFailed with the rule's own error, and no run is current.
        /// </summary>
        [TestMethod]
        public void TryStart_StartSpotRuleRefuses_IsCompositionFailed_WithTheRulesError()
        {
            var request = new WorldEventRequest
            {
                SourceId = "element_portal_fire", FamilyId = "emberwrought", GoalId = "kill_count",
                AnchorPosition = new Position(ZaikhalCell, 96, 96, 124, 0, 0, 0, 1, 0), TeaserLeadSeconds = 60
            };

            var asked = new List<string>();
            var prior = ACE.Server.WorldEvents.Objectives.WorldEventObjectiveFactory.StartSpotRuleOverride;

            ACE.Server.WorldEvents.Objectives.WorldEventObjectiveFactory.StartSpotRuleOverride = goal =>
            {
                asked.Add(goal?.Id);
                return new RefusingStartSpotRule();
            };

            try
            {
                Assert.IsFalse(WorldEventManager.TryStart(request, out var evt, out var error, out var refusal));
                Assert.AreEqual(WorldEventStartRefusal.CompositionFailed, refusal);
                Assert.AreEqual(RefusingStartSpotRule.Error, error);
                Assert.IsNull(evt);
                Assert.IsNull(WorldEventManager.Current, "a refused start builds no run");
                CollectionAssert.AreEqual(new List<string> { "kill_count" }, asked, "asked once, for the composed goal");
            }
            finally
            {
                ACE.Server.WorldEvents.Objectives.WorldEventObjectiveFactory.StartSpotRuleOverride = prior;
            }

            // Control: with the seam restored, the same request starts.
            Assert.IsTrue(WorldEventManager.TryStart(request, out _, out var okError, out _), okError);
        }

        private sealed class RefusingStartSpotRule : ACE.Server.WorldEvents.Objectives.IWorldEventStartSpotRule
        {
            public const string Error = "no open ground near the anchor (test rule)";

            public bool TryResolve(WorldEventComposition composition, WorldEventRequest request, out string error)
            {
                error = Error;
                return false;
            }
        }

        [TestMethod]
        public void Start_Disabled_IsWorldEventsDisabled_EnabledStarts()
        {
            var service = Service();

            PropertyManager.ModifyBool(EnabledKey, false);
            Assert.AreEqual(MarketError.WorldEventsDisabled, service.Start(Body(), Account).Error);
            Assert.AreEqual(MarketError.WorldEventsDisabled, service.Preview(Body()).Error);

            PropertyManager.ModifyBool(EnabledKey, true);
            Assert.AreEqual(MarketError.None, service.Start(Body(), Account).Error);
        }

        [TestMethod]
        public void Start_WhileRunning_IsWorldEventRunning_CarryingTheRunId()
        {
            var service = Service();

            var first = Parse(service.Start(Body(), Account).Body);
            var runId = first.GetProperty("run_id").GetUInt32();

            var second = service.Start(Body(), Account);
            Assert.AreEqual(MarketError.WorldEventRunning, second.Error);
            Assert.AreEqual(runId, second.RunId);
        }

        [TestMethod]
        public void Start_KillBossWithBossNone_IsRefused_FamilyChampionStarts()
        {
            var service = Service();

            var refused = service.Start(Body(goal: "kill_boss", boss: "none"), Account);
            Assert.AreEqual(MarketError.WorldEventRefused, refused.Error);
            StringAssert.Contains(refused.Reason, "kill_boss");
            Assert.IsNull(WorldEventManager.Current);

            Assert.AreEqual(MarketError.None, service.Start(Body(goal: "kill_boss", boss: "family_champion"), Account).Error);
        }

        [TestMethod]
        public void Start_ExplicitManualOnlyBoss_NeedsNoFamily_AndRunsWithItsMinionsAndItsReward()
        {
            WorldEventManager.InitializeWith(() => (XmasStore(), Catalog()));

            var started = Service().Start(Body(goal: "kill_boss", boss: "xmas_boss", family: null), Account);
            Assert.AreEqual(MarketError.None, started.Error, started.Reason);

            // what the running event actually received, not what the body said
            var composition = WorldEventManager.Current.Composition;

            Assert.AreEqual("xmas_boss", composition.Boss.Id);
            CollectionAssert.AreEqual(new[] { "frostbound" }, composition.Families.Select(f => f.Id).ToArray());
            Assert.AreEqual("xmas", composition.Reward.Id);
        }

        [TestMethod]
        public void Start_ExplicitManualOnlyBoss_AnAdminFamilyAndRewardStillWin()
        {
            WorldEventManager.InitializeWith(() => (XmasStore(), Catalog()));

            var body = Body(goal: "kill_boss", boss: "xmas_boss", family: "emberwrought");
            body.RewardId = "standard";

            var started = Service().Start(body, Account);
            Assert.AreEqual(MarketError.None, started.Error, started.Reason);

            var composition = WorldEventManager.Current.Composition;

            CollectionAssert.AreEqual(new[] { "emberwrought" }, composition.Families.Select(f => f.Id).ToArray());
            Assert.AreEqual("standard", composition.Reward.Id);
        }

        [TestMethod]
        public void Start_NoFamily_AndNoBossThatBringsOne_IsStillRefused()
        {
            WorldEventManager.InitializeWith(() => (XmasStore(), Catalog()));

            var refused = Service().Start(Body(goal: "kill_boss", boss: "ember_boss", family: null), Account);

            Assert.AreEqual(MarketError.WorldEventRefused, refused.Error);
            StringAssert.Contains(refused.Reason, "family_ids");
            Assert.IsNull(WorldEventManager.Current);
        }

        [TestMethod]
        public void Start_ABossThatBringsItsReward_NeedsNoStandardProfileOrRewardId()
        {
            // a server with no "standard" profile: reward_id is required unless the named boss brings its own
            const string onlyXmas = @"{ ""rewards"": [ { ""id"": ""xmas"", ""displayName"": ""Present"", ""successCrateWcid"": 1002700,
                ""consolationCrateWcid"": 1002701, ""cacheWcid"": 1002702, ""participantsPerCache"": 8, ""claimWindowSeconds"": 300 } ] }";

            WorldEventManager.InitializeWith(() => (WorldEventAxisStore.Parse(Sources(false), Families, Goals, onlyXmas, null, XmasBosses), Catalog()));

            var refused = Service().Start(Body(goal: "kill_boss", boss: "ember_boss"), Account);
            Assert.AreEqual(MarketError.WorldEventRefused, refused.Error);
            StringAssert.Contains(refused.Reason, "reward_id is required");

            var started = Service().Start(Body(goal: "kill_boss", boss: "xmas_boss", family: null), Account);
            Assert.AreEqual(MarketError.None, started.Error, started.Reason);
            Assert.AreEqual("xmas", WorldEventManager.Current.Composition.Reward.Id);
        }

        [TestMethod]
        public void Catalog_ListsEachBossesManualOnlyMinionsAndReward()
        {
            WorldEventManager.InitializeWith(() => (XmasStore(), Catalog()));

            var bosses = Parse(Service().Catalog().Body).GetProperty("bosses").EnumerateArray().ToList();

            var xmas = bosses.Single(b => b.GetProperty("id").GetString() == "xmas_boss");
            Assert.IsTrue(xmas.GetProperty("manual_only").GetBoolean());
            Assert.AreEqual("frostbound", xmas.GetProperty("minion_family_ids")[0].GetString());
            Assert.AreEqual("xmas", xmas.GetProperty("reward_id").GetString());

            var ember = bosses.Single(b => b.GetProperty("id").GetString() == "ember_boss");
            Assert.IsFalse(ember.GetProperty("manual_only").GetBoolean());
            Assert.AreEqual(0, ember.GetProperty("minion_family_ids").GetArrayLength());
        }

        [TestMethod]
        public void Start_UnknownFamily_IsRefused_KnownFamilyStarts()
        {
            var service = Service();

            var refused = service.Start(Body(family: "no_such_family"), Account);
            Assert.AreEqual(MarketError.WorldEventRefused, refused.Error);
            StringAssert.Contains(refused.Reason, "unknown family");

            Assert.AreEqual(MarketError.None, service.Start(Body(family: "frostbound"), Account).Error);
        }

        [TestMethod]
        public void Start_TeaserOutOfRange_IsRefused_MaxIsAccepted()
        {
            var service = Service();

            var refused = service.Start(Body(teaser: WorldEvent.MaxTeaserLeadSeconds + 1), Account);
            Assert.AreEqual(MarketError.WorldEventRefused, refused.Error);
            StringAssert.Contains(refused.Reason, "teaser_seconds");

            var started = Parse(service.Start(Body(teaser: WorldEvent.MaxTeaserLeadSeconds), Account).Body);
            Assert.AreEqual(WorldEvent.MaxTeaserLeadSeconds, started.GetProperty("teaser_seconds").GetInt32());
        }

        [TestMethod]
        public void Start_AbsentTeaser_UsesTheTunableDefault()
        {
            var started = Parse(Service().Start(Body(teaser: null), Account).Body);
            Assert.AreEqual(180, started.GetProperty("teaser_seconds").GetInt32());
        }

        // ---- hazard (HAZARDS-PLAN B2) ----

        [TestMethod]
        public void Catalog_PublishesTheHazardWords()
        {
            var hazards = Parse(Service().Catalog().Body).GetProperty("hazards").EnumerateArray().Select(h => h.GetString()).ToList();

            CollectionAssert.AreEqual(new[] { "random", "none", "wisps", "balls", "rain" }, hazards);
        }

        [TestMethod]
        public void Hazard_Absent_MapsToNull_SourceDefault_BlankToo()
        {
            foreach (var raw in new string[] { null, "", "   " })
            {
                var body = Body();
                body.Hazard = raw;

                Assert.IsNull(WorldEventAdminService.TryBuildRequest(body, Store(), RealmZeroOnly, 180, "t", out var request, out _));
                Assert.IsNull(request.Hazard, $"'{raw}' is absent");
            }
        }

        [TestMethod]
        public void Hazard_EachWord_IsAccepted_CaseInsensitive_AndNormalizedToLower()
        {
            foreach (var word in new[] { "random", "none", "wisps", "balls", "rain" })
            {
                foreach (var spelled in new[] { word, word.ToUpperInvariant(), " " + word + " " })
                {
                    var body = Body();
                    body.Hazard = spelled;

                    Assert.IsNull(WorldEventAdminService.TryBuildRequest(body, Store(), RealmZeroOnly, 180, "t", out var request, out _), spelled);
                    Assert.AreEqual(word, request.Hazard);
                }
            }
        }

        [TestMethod]
        public void Hazard_Invalid_IsRefused_WithAReasonNamingTheAllowedValues()
        {
            var body = Body();
            body.Hazard = "lava";

            var refused = WorldEventAdminService.TryBuildRequest(body, Store(), RealmZeroOnly, 180, "t", out var request, out _);

            Assert.IsNotNull(refused);
            Assert.AreEqual(MarketError.WorldEventRefused, refused.Error);
            Assert.IsNull(request);

            foreach (var word in new[] { "random", "none", "wisps", "balls", "rain" })
                StringAssert.Contains(refused.Reason, word);

            var service = Service();
            Assert.AreEqual(MarketError.WorldEventRefused, service.Start(body, Account).Error);
            Assert.AreEqual(MarketError.WorldEventRefused, service.Preview(body).Error);
            Assert.IsNull(WorldEventManager.Current, "a refused hazard stages nothing");
        }

        [TestMethod]
        public void Hazard_OnTheWire_IsReadFromTheHazardJsonField()
        {
            var body = JsonSerializer.Deserialize<WorldEventStartBody>("{\"hazard\":\"Rain\"}", MarketApiHost.Json);

            Assert.AreEqual("Rain", body.Hazard);
        }

        [TestMethod]
        public void Start_WithAHazard_ReachesTheRun()
        {
            var body = Body();
            body.Hazard = "NONE";

            Assert.AreEqual(MarketError.None, Service().Start(body, Account).Error);
            Assert.AreEqual("none", WorldEventManager.Current.Request.Hazard);
        }

        [TestMethod]
        public void Stop_NothingRunning_IsNotRunning()
        {
            var outcome = Service().Stop(new WorldEventStopBody { Mode = "abort", ExpectedRunId = 1 }, Account);
            Assert.AreEqual(MarketError.WorldEventNotRunning, outcome.Error);
        }

        [TestMethod]
        public void Stop_RunIdMismatch_IsRunChanged_WithTheLiveRunId_MatchStops()
        {
            var service = Service();
            var runId = Parse(service.Start(Body(), Account).Body).GetProperty("run_id").GetUInt32();

            var mismatch = service.Stop(new WorldEventStopBody { Mode = "abort", ExpectedRunId = runId + 1 }, Account);
            Assert.AreEqual(MarketError.WorldEventRunChanged, mismatch.Error);
            Assert.AreEqual(runId, mismatch.RunId);
            Assert.IsNotNull(WorldEventManager.Current, "a mismatched stop leaves the run alone");

            var stopped = service.Stop(new WorldEventStopBody { Mode = "abort", ExpectedRunId = runId }, Account);
            Assert.AreEqual(MarketError.None, stopped.Error, stopped.Reason);
            Assert.IsNull(WorldEventManager.Current, "the matching stop ends the run");
            Assert.AreEqual("aborted_admin", Parse(stopped.Body).GetProperty("outcome").GetString());
        }

        [TestMethod]
        public void Stop_MissingExpectedRunIdOrBadMode_IsRefused()
        {
            var service = Service();
            service.Start(Body(), Account);

            Assert.AreEqual(MarketError.WorldEventRefused, service.Stop(new WorldEventStopBody { Mode = "abort" }, Account).Error);
            Assert.AreEqual(MarketError.WorldEventRefused, service.Stop(new WorldEventStopBody { Mode = "explode", ExpectedRunId = 1 }, Account).Error);
            Assert.AreEqual(MarketError.WorldEventRefused, service.Stop(null, Account).Error);
            Assert.IsNotNull(WorldEventManager.Current);
        }

        [TestMethod]
        public void Stop_ReportsTheOutcomeTheRunActuallyEndedAs()
        {
            var service = Service();
            var runId = Parse(service.Start(Body(), Account).Body).GetProperty("run_id").GetUInt32();
            var evt = WorldEventManager.Current;

            var stopped = Parse(service.Stop(new WorldEventStopBody { Mode = "fail", ExpectedRunId = runId }, Account).Body);

            Assert.AreEqual(WorldEventOutcome.FailedTimeout, evt.Outcome);
            Assert.AreEqual("failed_timeout", stopped.GetProperty("outcome").GetString());
            Assert.AreEqual(JsonNamingPolicy.SnakeCaseLower.ConvertName(evt.State.ToString()), stopped.GetProperty("state").GetString());
        }

        // ---- F1: a run that has already resolved is not stopped ----

        private (WorldEventAdminService service, WorldEvent evt, uint runId) RunInRewarding()
        {
            var service = Service();
            var runId = Parse(service.Start(Body(), Account).Body).GetProperty("run_id").GetUInt32();
            var evt = WorldEventManager.Current;

            // A Success resolves the run and opens its claim window (Rewarding) - the state a late web stop
            // would land in.
            evt.Finish(WorldEventOutcome.Success);

            Assert.AreEqual(WorldEventState.Rewarding, evt.State, "precondition: the claim window is open");
            Assert.AreSame(evt, WorldEventManager.Current);

            return (service, evt, runId);
        }

        [TestMethod]
        public void Stop_Fail_AfterTheRunResolved_IsRefused_AndAuditsNothing()
        {
            var (service, evt, runId) = RunInRewarding();
            var auditsBefore = audits.Count;

            var outcome = service.Stop(new WorldEventStopBody { Mode = "fail", ExpectedRunId = runId }, Account);

            Assert.AreEqual(MarketError.WorldEventNotRunning, outcome.Error);
            StringAssert.Contains(outcome.Reason, "already finished");
            Assert.AreEqual(auditsBefore, audits.Count, "a refused stop writes no audit line");
            Assert.AreEqual(WorldEventOutcome.Success, evt.Outcome);
        }

        [TestMethod]
        public void Stop_Abort_AfterTheRunResolved_IsRefused_AndLeavesTheClaimWindowOpen()
        {
            var (service, evt, runId) = RunInRewarding();
            var auditsBefore = audits.Count;

            var outcome = service.Stop(new WorldEventStopBody { Mode = "abort", ExpectedRunId = runId }, Account);

            Assert.AreEqual(MarketError.WorldEventNotRunning, outcome.Error);
            Assert.AreEqual(auditsBefore, audits.Count);

            // An abort that got through would have taken Finish's claim-window-cut-short branch: Outcome
            // becomes AbortedAdmin, DestroyCaches runs and the run goes to cleanup. None of that happened.
            Assert.AreEqual(WorldEventState.Rewarding, evt.State, "the claim window is still open");
            Assert.AreEqual(WorldEventOutcome.Success, evt.Outcome, "the caches were not cut short");
        }

        // ---- F3: guards that each need their own flipping case ----

        [TestMethod]
        public void Location_YOutOfRange_AndNegativeX_AreRefused()
        {
            Assert.IsFalse(Validate(Location(y: 192), RealmZeroOnly, out _, out _), "y = 192");
            Assert.IsFalse(Validate(Location(y: -1), RealmZeroOnly, out _, out _), "y = -1");
            Assert.IsFalse(Validate(Location(x: -1), RealmZeroOnly, out _, out _), "x = -1");

            Assert.IsTrue(Validate(Location(x: 0, y: 191.99), RealmZeroOnly, out _, out _), "control: 0 and 191.99 are inside");
        }

        [TestMethod]
        public void Location_RealmIdOutOfRange_IsRefused_NeverWrappedOrThrown()
        {
            // A probe that knows EVERY realm, so only the range check can refuse: 65536 would wrap to realm 0,
            // and 32768 would make InstanceIDFromVars throw.
            static bool Any(ushort _) => true;

            foreach (var realm in new long[] { 65536, 32768, -1 })
            {
                var body = Body(location: Location(realm: realm));
                var outcome = WorldEventAdminService.TryBuildRequest(body, Store(), Any, 180, "t", out _, out _);

                Assert.AreEqual(MarketError.InvalidLocation, outcome?.Error, $"realm {realm}");
                StringAssert.Contains(outcome.Reason, "realm_id");
            }

            Assert.IsNull(WorldEventAdminService.TryBuildRequest(Body(location: Location(realm: 32767)), Store(), Any, 180, "t", out _, out _),
                "control: the top realm id is accepted");
        }

        [TestMethod]
        public void Location_ZeroRotation_IsRefused_AnyNonZeroComponentAccepted()
        {
            var location = Location();
            location.Qw = 0;

            Assert.IsFalse(Validate(location, RealmZeroOnly, out _, out var reason));
            StringAssert.Contains(reason, "rotation");

            location.Qz = 1;
            Assert.IsTrue(Validate(location, RealmZeroOnly, out _, out _));
        }

        [TestMethod]
        public void Teaser_Negative_IsRefused_ZeroAccepted()
        {
            var refused = WorldEventAdminService.TryBuildRequest(Body(teaser: -1), Store(), RealmZeroOnly, 180, "t", out _, out _);
            Assert.AreEqual(MarketError.WorldEventRefused, refused?.Error);
            StringAssert.Contains(refused.Reason, "teaser_seconds");

            Assert.IsNull(WorldEventAdminService.TryBuildRequest(Body(teaser: 0), Store(), RealmZeroOnly, 180, "t", out _, out _));
        }

        [TestMethod]
        public void AdminWorldCall_WorkThrows_IsFaulted()
        {
            var status = AdminWorldCall.Run<int>(a => a.Act(), () => throw new InvalidOperationException("boom"),
                TimeSpan.FromSeconds(5), out var result);

            Assert.AreEqual(AdminWorldCall.Status.Faulted, status);
            Assert.AreEqual(0, result);

            Assert.AreEqual(AdminWorldCall.Status.Completed,
                AdminWorldCall.Run(a => a.Act(), () => 7, TimeSpan.FromSeconds(5), out result), "control");
            Assert.AreEqual(7, result);
        }

        [TestMethod]
        public void Service_WorkThrowsOnTheWorldThread_IsServerError()
        {
            // The realm probe runs inside the world action, so a throwing probe faults the work itself.
            var service = new WorldEventAdminService(a => a.Act(), (_, _) => { }, TimeSpan.FromSeconds(5),
                _ => throw new InvalidOperationException("realm registry down"), (_, _) => 0, () => 0, () => 180);

            Assert.AreEqual(MarketError.ServerError, service.Start(Body(), Account).Error);
            Assert.AreEqual(MarketError.ServerError, service.Preview(Body()).Error);
            Assert.IsNull(WorldEventManager.Current);
        }

        [TestMethod]
        public void PreChecks_DisabledAndRunning_AnswerBeforeTheBodyIsValidated()
        {
            var service = Service();
            var badLocation = Body(location: Location(x: double.NaN));

            PropertyManager.ModifyBool(EnabledKey, false);
            Assert.AreEqual(MarketError.WorldEventsDisabled, service.Start(badLocation, Account).Error);
            Assert.AreEqual(MarketError.WorldEventsDisabled, service.Preview(badLocation).Error);

            PropertyManager.ModifyBool(EnabledKey, true);
            Assert.AreEqual(MarketError.InvalidLocation, service.Start(badLocation, Account).Error, "control: enabled, the body is what refuses");

            var runId = Parse(service.Start(Body(), Account).Body).GetProperty("run_id").GetUInt32();
            var running = service.Start(badLocation, Account);
            Assert.AreEqual(MarketError.WorldEventRunning, running.Error);
            Assert.AreEqual(runId, running.RunId);
        }

        // ---- F3: the composer's source restriction, layer by layer ----

        private static WorldEventRequest ComposerRequest(bool random, string source, string goal, IReadOnlyCollection<string> allowed) =>
            new WorldEventRequest
            {
                Random = random,
                SourceId = source,
                FamilyIds = random ? new List<string>() : new List<string> { "emberwrought" },
                GoalId = goal,
                AnchorPosition = new Position(ZaikhalCell, 96, 96, 124, 0, 0, 0, 1, 0),
                PositionAnchorId = WorldEventComposer.WebAnchorId,
                AllowedSourceIds = allowed
            };

        [TestMethod]
        public void Composer_ExplicitSourceOutsideTheAllowedSet_IsRefused()
        {
            var request = ComposerRequest(false, "ambush", "kill_count", new[] { "rift" });

            Assert.IsFalse(WorldEventComposer.TryCompose(Store(), Catalog(), request, out _, out var error));
            StringAssert.Contains(error, "not allowed");

            request.AllowedSourceIds = null;
            Assert.IsTrue(WorldEventComposer.TryCompose(Store(), Catalog(), request, out _, out error), "control: " + error);
        }

        [TestMethod]
        public void Composer_RandomWithAPinnedDisallowedSource_IsRefusedAsNotAllowed()
        {
            // The pinned source is filtered out of the search, so the refusal comes from the probe compose -
            // which only knows the restriction because ClonePinned carries AllowedSourceIds across.
            var request = ComposerRequest(true, "ambush", null, new[] { "rift" });

            Assert.IsFalse(WorldEventComposer.TryCompose(Store(), Catalog(), request, out _, out var error, new Random(1)));
            StringAssert.Contains(error, "not allowed");
        }

        [TestMethod]
        public void Composer_RandomRoll_KeepsTheWebAnchorId()
        {
            // The composed run's anchor id comes from the CLONED request the search composes with.
            var request = ComposerRequest(true, null, null, new[] { "rift", "element_portal_fire" });

            Assert.IsTrue(WorldEventComposer.TryCompose(Store(), Catalog(), request, out var composition, out var error, new Random(1)), error);
            Assert.AreEqual(WorldEventComposer.WebAnchorId, composition.Anchor.Id);
        }

        [TestMethod]
        public void Composer_RandomWithNoCompatibleAllowedSource_NamesTheAllowedSource()
        {
            // Allowed: rift only, which has no kill_boss. With the random search restricted, nothing is
            // tried and the probe composes rift + kill_boss, so the reason names the real mismatch. An
            // unrestricted search would instead try element_portal_fire and report it as not allowed; a probe
            // that ignored the restriction would pick ambush (first by id) and report THAT as not allowed.
            var request = ComposerRequest(true, null, "kill_boss", new[] { "rift" });

            Assert.IsFalse(WorldEventComposer.TryCompose(Store(), Catalog(), request, out _, out var error, new Random(1)));
            StringAssert.Contains(error, "is not compatible with source 'rift'");
        }

        [TestMethod]
        public void Composer_RandomWithAnEmptyAllowedSet_SaysNoSourceIsAllowed()
        {
            var request = ComposerRequest(true, null, null, Array.Empty<string>());

            Assert.IsFalse(WorldEventComposer.TryCompose(Store(), Catalog(), request, out _, out var error, new Random(1)));
            StringAssert.Contains(error, "no loaded source is allowed");
        }

        // ---- F4: refusal reasons name the web body's fields, never an in-game flag ----

        private static string Reason(WorldEventStartBody body, WorldEventAxisStore store = null)
        {
            var outcome = WorldEventAdminService.TryBuildRequest(body, store ?? Store(), RealmZeroOnly, 180, "t", out _, out _);

            Assert.IsNotNull(outcome, "expected a refusal");
            Assert.AreEqual(MarketError.WorldEventRefused, outcome.Error);
            Assert.IsFalse(outcome.Reason.Contains("--"), $"an in-game flag leaked into a web reason: {outcome.Reason}");

            return outcome.Reason;
        }

        [TestMethod]
        public void Reasons_AreWebPhrased()
        {
            Assert.AreEqual("source_id is required unless random is true", Reason(Body(source: null)));
            Assert.AreEqual("goal_id is required unless random is true", Reason(Body(goal: null)));
            Assert.AreEqual("family_ids needs at least one family unless random is true", Reason(Body(family: null)));

            var blank = Body();
            blank.FamilyIds = new List<string> { "emberwrought", " " };
            Assert.AreEqual("family_ids cannot contain a blank id", Reason(blank));

            var three = Body();
            three.FamilyIds = new List<string> { "a", "b", "c" };
            StringAssert.Contains(Reason(three), "at most 2");

            StringAssert.Contains(Reason(Body(goal: "kill_boss", boss: null)), "needs boss_id");
            StringAssert.Contains(Reason(Body(goal: "kill_boss", boss: "none")), "needs boss_id");

            var minTooHigh = Body();
            minTooHigh.MinDurationSeconds = WorldEvent.DefaultMaxDurationSeconds;
            Assert.AreEqual($"min_duration_seconds must be between 0 and {WorldEvent.DefaultMaxDurationSeconds - 1}", Reason(minTooHigh));
        }

        [TestMethod]
        public void Reasons_MissingRewardOnAServerWithoutTheDefault_IsWebPhrased()
        {
            const string rewards = @"{ ""rewards"": [ {
                ""id"": ""special"", ""displayName"": ""Special"",
                ""successCrateWcid"": 1002600, ""consolationCrateWcid"": 1002601, ""cacheWcid"": 1002602,
                ""participantsPerCache"": 8, ""claimWindowSeconds"": 300 } ] }";

            var store = WorldEventAxisStore.Parse(Sources(), Families, Goals, rewards, null, Bosses);

            StringAssert.Contains(Reason(Body(), store), "reward_id is required");

            var withReward = Body();
            withReward.RewardId = "special";
            Assert.IsNull(WorldEventAdminService.TryBuildRequest(withReward, store, RealmZeroOnly, 180, "t", out _, out _), "control");
        }

        [TestMethod]
        public void Reasons_RandomRequest_DoesNotRequireTheAxes()
        {
            var body = Body(source: null, goal: "kill_boss", boss: null, family: null);
            body.Random = true;

            Assert.IsNull(WorldEventAdminService.TryBuildRequest(body, Store(), RealmZeroOnly, 180, "t", out _, out _),
                "random rolls the source, the families and (for kill_boss) an auto boss");
        }

        // ---- audit ----

        [TestMethod]
        public void Audit_ExactlyOneWebLineOnStartAndOnStop_NoneOnPreview()
        {
            var service = Service();

            Assert.AreEqual(MarketError.None, service.Preview(Body()).Error);
            Assert.AreEqual(0, audits.Count, "preview audits nothing");

            var runId = Parse(service.Start(Body(), Account).Body).GetProperty("run_id").GetUInt32();
            Assert.AreEqual(1, audits.Count, "one line per start");
            Assert.AreEqual("weft", audits[0].actor, "the bare web account, as the settings and announce routes");
            StringAssert.Contains(audits[0].message, $"run {runId}");

            service.Stop(new WorldEventStopBody { Mode = "fail", ExpectedRunId = runId }, Account);
            Assert.AreEqual(2, audits.Count, "one line per stop");
            Assert.AreEqual("weft", audits[1].actor);
            StringAssert.Contains(audits[1].message, "FailedTimeout");

            // A refused start writes nothing.
            service.Start(Body(source: "ambush"), Account);
            Assert.AreEqual(2, audits.Count);
        }

        // ---- no Session, no Player ----

        /// <summary>
        /// The in-game handler refuses a start without session.Player before it builds a request at all
        /// (WorldEventCommands.HandleStart). This harness has NO online player and NO session anywhere, and
        /// the web start still reaches Current - so nothing on the path needs one. The anchor, label and
        /// invoker all come from the body and the account name, which is also asserted.
        /// </summary>
        [TestMethod]
        public void Start_NeedsNoSessionOrPlayer()
        {
            Assert.AreEqual(0, PlayerManager.GetOnlineCount(), "precondition: no player is online in this harness");

            var outcome = Service().Start(Body(location: Location(x: 100, y: 90, label: "Zaikhal")), Account);
            Assert.AreEqual(MarketError.None, outcome.Error, outcome.Reason);

            var evt = WorldEventManager.Current;
            Assert.IsNotNull(evt);
            Assert.AreEqual(WorldEventState.Idle, evt.State, "teaser out, not yet staged");
            Assert.AreEqual("weft", evt.Request.Invoker);
            Assert.AreEqual(WorldEventComposer.WebAnchorId, evt.Composition.Anchor.Id);
            Assert.AreEqual(0u, evt.Composition.AnchorPosition.Instance);
            Assert.AreEqual(100f, evt.Composition.AnchorPosition.PositionX);

            var expectedLabel = $"Zaikhal ({evt.Composition.AnchorPosition.GetMapCoordStr()})";
            Assert.AreEqual(expectedLabel, evt.AnchorName);
            Assert.IsTrue(broadcasts.Any(b => b.Contains(expectedLabel)), "the teaser names the labelled spot");
        }

        // ---- preview ----

        [TestMethod]
        public void Preview_ResolvesRandom_ChangesNothing_AndWarnsOnTeaserZeroWithNobodyNear()
        {
            var service = Service();

            var body = Body(source: null, goal: null, family: null, teaser: 0);
            body.Random = true;

            var preview = service.Preview(body);
            Assert.AreEqual(MarketError.None, preview.Error, preview.Reason);
            Assert.IsNull(WorldEventManager.Current, "preview stages nothing");

            var json = Parse(preview.Body);
            Assert.IsFalse(string.IsNullOrEmpty(json.GetProperty("source_id").GetString()));
            Assert.AreNotEqual("ambush", json.GetProperty("source_id").GetString());
            Assert.IsTrue(json.GetProperty("family_ids").GetArrayLength() > 0);
            Assert.IsTrue(Warnings(json).Any(w => w.Contains("teaser is 0")));

            nearCount = 3;
            Assert.IsFalse(Warnings(Parse(service.Preview(body).Body)).Any(w => w.Contains("teaser is 0")),
                "with players near, the teaser-0 warning goes away");
        }

        [TestMethod]
        public void Preview_WhileRunning_WarnsInsteadOfRefusing()
        {
            var service = Service();
            service.Start(Body(), Account);

            var preview = service.Preview(Body());
            Assert.AreEqual(MarketError.None, preview.Error);
            Assert.IsTrue(Warnings(Parse(preview.Body)).Any(w => w.Contains("in progress")));
        }

        private static List<string> Warnings(JsonElement json) =>
            json.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()).ToList();

        // ---- status ----

        [TestMethod]
        public void Status_IdleThenTeasing()
        {
            var service = Service();

            var idle = Parse(service.Status().Body);
            Assert.IsFalse(idle.GetProperty("running").GetBoolean());
            Assert.AreEqual("none", idle.GetProperty("state").GetString());

            var runId = Parse(service.Start(Body(teaser: 600), Account).Body).GetProperty("run_id").GetUInt32();

            var live = Parse(service.Status().Body);
            Assert.IsTrue(live.GetProperty("running").GetBoolean());
            Assert.AreEqual(runId, live.GetProperty("run_id").GetUInt32());
            Assert.AreEqual("idle", live.GetProperty("state").GetString());
            Assert.IsTrue(live.GetProperty("teaser_remaining_seconds").GetInt32() > 500);
            StringAssert.StartsWith(live.GetProperty("location_label").GetString(), "Zaikhal (");
        }

        // ---- the world-thread marshal ----

        [TestMethod]
        public void WorldThread_NeverRun_IsTimeout_AndAThrowIsServerError()
        {
            var queued = new List<IAction>();
            var stalled = new WorldEventAdminService(queued.Add, (_, _) => { }, TimeSpan.FromMilliseconds(50),
                RealmZeroOnly, (_, _) => 0, () => 0, () => 180);

            Assert.AreEqual(MarketError.Timeout, stalled.Start(Body(), Account).Error);

            // The abandoned action, if the world thread reaches it late, must not start a run.
            queued[0].Act();
            Assert.IsNull(WorldEventManager.Current, "work not yet started when the waiter gave up is skipped");

            var throwing = new WorldEventAdminService(a => a.Act(), (_, _) => throw new InvalidOperationException("audit down"),
                TimeSpan.FromSeconds(5), RealmZeroOnly, (_, _) => 0, () => 0, () => 180);

            // The audit sink throwing AFTER a successful start is logged, not reported as a failure.
            Assert.AreEqual(MarketError.None, throwing.Start(Body(), Account).Error);
        }

        // ---- the label format ----

        [TestMethod]
        public void DescribeLabeled_IsLabelPlusCoords_AndFallsBackWhenBlank()
        {
            var position = new Position(ZaikhalCell, 36.86f, 79.69f, 124f, 0, 0, 0, 1, 0);

            Assert.AreEqual($"Zaikhal ({position.GetMapCoordStr()})", WorldEventTownIndex.DescribeLabeled("Zaikhal", position));
            Assert.AreEqual(WorldEventTownIndex.Describe(position), WorldEventTownIndex.DescribeLabeled("  ", position));
        }

        // ---- weighted random: the web filter renormalizes (TECH-DESIGN 5.3) ----

        [TestMethod]
        public void Random_WebFilter_RenormalizesTheWeightedShares()
        {
            // Web-startable sources are everything but ambush; rift weighs 0. envoy_muster (the panel's door to defend_envoys,
            // #2112) is its own bucket, so with Hold ON the web roll is 4 buckets at 25% each; with Hold OFF it has no
            // candidate (its only goal is Hold-gated) and the other three renormalize to a third each.
            var on = WebRollShares(holdEnabled: true);
            CollectionAssert.AreEquivalent(new[] { "portal", "sky_rift", "weave_spiral", "envoy_muster" }, on.Keys.ToList(), "hold on");

            foreach (var kv in on)
                Assert.AreEqual(0.25, kv.Value, 0.03, "hold on: " + kv.Key);

            var off = WebRollShares(holdEnabled: false);
            CollectionAssert.AreEquivalent(new[] { "portal", "sky_rift", "weave_spiral" }, off.Keys.ToList(), "hold off: envoy_muster has no candidate");

            foreach (var kv in off)
                Assert.AreEqual(1.0 / 3.0, kv.Value, 0.03, "hold off: " + kv.Key);
        }

        private static Dictionary<string, double> WebRollShares(bool holdEnabled)
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);

            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Content", "events", "axes", "goals.json")))
                dir = dir.Parent;

            Assert.IsNotNull(dir, $"could not find Content/events/axes by walking up from {AppContext.BaseDirectory}");

            var store = WorldEventAxisStore.Load(Path.Combine(dir.FullName, "Content", "events", "axes"));
            var catalog = WorldEventHoldComposerGateTests.CatalogFor(store.Families.Keys.OrderBy(k => k, StringComparer.Ordinal).First());
            var saved = WorldEventComposer.HoldEnabledReader;
            var counts = new Dictionary<string, int>();
            const int rolls = 4000;
            var rng = new Random(20261116);

            try
            {
                WorldEventComposer.HoldEnabledReader = _ => holdEnabled;

                // What the web path hands the composer: every web-startable source that fits (here: not ambush, not rift).
                var request = new WorldEventRequest
                {
                    Random = true,
                    AllowedSourceIds = store.Sources.Values.Where(s => s.WebStartable && s.Id != "rift").Select(s => s.Id).ToList(),
                    AnchorPosition = new ACE.Entity.Position(0x016C019E, 10f, 10f, 0f, 0f, 0f, 0f, 1f, 0),
                    AnchorLabel = "the test anchor",
                    Invoker = "test"
                };

                for (var i = 0; i < rolls; i++)
                {
                    Assert.IsTrue(WorldEventComposer.TryCompose(store, catalog, request, out var composition, out var error, rng), error);

                    var bucket = composition.Source.RandomGroup ?? composition.Source.Id;
                    counts[bucket] = counts.GetValueOrDefault(bucket) + 1;
                }
            }
            finally
            {
                WorldEventComposer.HoldEnabledReader = saved;
            }

            Console.WriteLine($"web roll shares (hold {holdEnabled}): " + string.Join(", ", counts.OrderBy(k => k.Key).Select(kv => $"{kv.Key}={kv.Value / (double)rolls:P1}")));

            return counts.ToDictionary(kv => kv.Key, kv => kv.Value / (double)rolls);
        }
    }
}
