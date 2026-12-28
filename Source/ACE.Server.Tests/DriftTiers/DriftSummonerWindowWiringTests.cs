using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

using log4net;
using log4net.Appender;
using log4net.Core;
using log4net.Repository.Hierarchy;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.DriftTiers;
using ACE.Server.Managers;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using Position = ACE.Entity.Position;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>
    /// The pedestal window's live wiring (Task 6): the death hook in Creature.Die, the watched-wcid fast path, the fixture stamps,
    /// the live environment (the shared event lock and signal hold, EventManager, the anchor), the tick, the store reload, the
    /// replay on the landblock queue, the admin reset, and the window line in /drifttier summoners. What this harness cannot run
    /// is pinned on comment-stripped source; each pin fails when its call is removed.
    /// </summary>
    [TestClass]
    public class DriftSummonerWindowWiringTests
    {
        private const string Summoner = "Source/ACE.Server/DriftTiers/DriftSummoner.cs";
        private const string Manager = "Source/ACE.Server/DriftTiers/DriftTierManager.cs";
        private const string Admin = "Source/ACE.Server/Command/Handlers/DriftTierAdminCommands.cs";
        private const string Death = "Source/ACE.Server/WorldObjects/Creature_Death.cs";

        private static uint nextGuid = 0x7F6C0000;
        private static uint nextWcid = 996500;

        private static string Body(string path, string signature)
            => PooledLootSourceText.MethodBody(PooledLootSourceText.Read(path), signature);

        private static void Has(string body, string pattern, string what)
            => Assert.IsTrue(Regex.IsMatch(body, pattern, RegexOptions.Singleline), what);

        private static string LiveEnv()
            => PooledLootSourceText.ExpressionBody(PooledLootSourceText.Read(Summoner), "public static DriftSummonerEnvironment LiveEnvironment()");

        private MemoryAppender appender;
        private Hierarchy hierarchy;
        private Level priorLevel;
        private bool priorConfigured;

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            TestGameTables.EnsureInitialized();
        }

        [TestInitialize]
        public void Setup()
        {
            appender = new MemoryAppender();
            hierarchy = (Hierarchy)LogManager.GetRepository(typeof(PropertyManager).Assembly);
            priorLevel = hierarchy.Root.Level;
            priorConfigured = hierarchy.Configured;
            hierarchy.Root.AddAppender(appender);
            hierarchy.Root.Level = Level.All;
            hierarchy.Configured = true;
        }

        [TestCleanup]
        public void Cleanup()
        {
            hierarchy.Root.RemoveAppender(appender);
            hierarchy.Root.Level = priorLevel;
            hierarchy.Configured = priorConfigured;
        }

        private List<string> Warnings()
            => appender.GetEvents().Where(e => e.Level == Level.Warn).Select(e => e.RenderedMessage).ToList();

        // ---- the death hook ------------------------------------------------------------------------------------------

        [TestMethod]
        public void Die_CallsTheWindowHook_AfterTheWorldEventHook_BeforeTheDeathEmote()
        {
            var body = Body(Death, "protected virtual void Die(DamageHistoryInfo lastDamager, DamageHistoryInfo topDamager)");

            var guard = body.IndexOf("dieEntered = true", StringComparison.Ordinal);
            var worldEvent = body.IndexOf("WorldEventHooks.OnCreatureDied(this, lastDamager, topDamager)", StringComparison.Ordinal);
            var window = body.IndexOf("ACE.Server.DriftTiers.DriftSummoner.OnCreatureDiedLive(this)", StringComparison.Ordinal);
            var emote = body.IndexOf("EmoteManager.OnDeath(lastDamager)", StringComparison.Ordinal);

            Assert.IsTrue(guard >= 0 && worldEvent >= 0 && window >= 0 && emote >= 0, $"guard {guard}, world event {worldEvent}, window {window}, emote {emote}");
            Assert.IsTrue(guard < window, "the hook sits after the exactly-once dieEntered guard");
            Assert.IsTrue(worldEvent < window, "after the world event hook");
            Assert.IsTrue(window < emote, "before the death emote, so the hold exists before BossDead is signalled");
            Assert.AreEqual(1, Regex.Matches(body, @"DriftSummoner\.OnCreatureDiedLive\(").Count, "called once");
        }

        [TestMethod]
        public void OnCreatureDiedLive_FastPathFirst_NeverThrows()
        {
            var body = Body(Summoner, "public static void OnCreatureDiedLive(Creature c)");

            var watches = body.IndexOf("Watches(c.WeenieClassId)", StringComparison.Ordinal);
            var open = body.IndexOf("Live.OnRetailDeath(", StringComparison.Ordinal);

            Assert.IsTrue(watches >= 0 && open > watches, "the lock-free Watches check runs before anything that takes the summoner lock");
            Has(body, @"if\s*\(\s*c\s*==\s*null\s*\|\|\s*!Watches\(\s*c\.WeenieClassId\s*\)\s*\)\s*return\s*;", "a non-matching death returns at once");
            Has(body, @"try\s*\{.*Live\.OnRetailDeath\(.*\}\s*catch\s*\(\s*Exception\s+ex\s*\)", "everything after the fast path is inside a catch-all");
            Has(body, @"EnqueueAction\(\s*new\s+ActionEventDelegate\(\s*\(\s*\)\s*=>\s*SpawnFixtures\(", "the egg and pedestal spawn on the landblock queue");

            // Behaviour: null and an unwatched creature return quietly.
            DriftSummoner.OnCreatureDiedLive(null);
            DriftSummoner.OnCreatureDiedLive(NewCreature());
        }

        [TestMethod]
        public void OnCreatureDiedLive_WatchedButNotInAWorld_DoesNotThrow()
        {
            try
            {
                DriftSummoner.WarmLevels(DriftSummonerWindowTests.StoreOf(DriftSummonerWindowTests.Curator()));

                var c = NewCreature(DriftSummonerWindowTests.CuratorWcid);
                DriftSummoner.OnCreatureDiedLive(c);

                Assert.AreEqual(DriftWindowState.Closed, DriftSummoner.Live.WindowStateOf("curator", "sanctum"), "no landblock: nothing opens");
            }
            finally
            {
                DriftSummoner.WarmLevels(DriftTierStore.Empty);
            }
        }

        [TestMethod]
        public void Watches_OnlyLoadedWindowWcids()
        {
            try
            {
                DriftSummoner.WarmLevels(DriftSummonerWindowTests.StoreOf(DriftSummonerWindowTests.Curator()));
                Assert.IsTrue(DriftSummoner.Watches(51992), "the window's openOnDeathOfWcid");
                Assert.IsFalse(DriftSummoner.Watches(51986), "any other wcid");
                Assert.IsFalse(DriftSummoner.Watches(0));

                DriftSummoner.WarmLevels(DriftTierStore.Empty);
                Assert.IsFalse(DriftSummoner.Watches(51992), "a reload without the window stops watching");
            }
            finally
            {
                DriftSummoner.WarmLevels(DriftTierStore.Empty);
            }
        }

        [TestMethod]
        public void Watches_IgnoresADisabledTier()
        {
            try
            {
                DriftSummoner.WarmLevels(DriftSummonerWindowTests.StoreOf(DriftSummonerWindowTests.Curator(enabled: false)));
                Assert.IsFalse(DriftSummoner.Watches(51992), "a draft tier's window does not watch, though it keeps openOnDeathOfWcid 51992");

                // Positive control: the same window, enabled, watches.
                DriftSummoner.WarmLevels(DriftSummonerWindowTests.StoreOf(DriftSummonerWindowTests.Curator()));
                Assert.IsTrue(DriftSummoner.Watches(51992));
            }
            finally
            {
                DriftSummoner.WarmLevels(DriftTierStore.Empty);
            }
        }

        // ---- the fixtures --------------------------------------------------------------------------------------------

        private static Creature NewCreature(uint? wcid = null)
        {
            var weenie = new Weenie
            {
                WeenieClassId = wcid ?? nextWcid++,
                WeenieType = WeenieType.Creature,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Curator Stand-in" } },
                PropertiesBool = new Dictionary<PropertyBool, bool> { { PropertyBool.Attackable, true } },
                PropertiesInt = new Dictionary<PropertyInt, int>(),
            };

            return new Creature(weenie, new ObjectGuid(nextGuid++));
        }

        [TestMethod]
        public void PrepareFixture_StampsNoRotAndTransient()
        {
            var weenie = new Weenie
            {
                WeenieClassId = nextWcid++,
                WeenieType = WeenieType.Generic,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Drift Egg Stand-in" } },
                PropertiesBool = new Dictionary<PropertyBool, bool>(),
                PropertiesInt = new Dictionary<PropertyInt, int>(),
            };

            var wo = new GenericObject(weenie, new ObjectGuid(nextGuid++));
            var at = new Position(0x59540141, 12, 10, 0, 0, 0, 0, 1, 7);

            DriftSummoner.PrepareFixture(wo, at);

            Assert.AreEqual(-1.0, wo.TimeToRot);
            Assert.IsTrue(wo.IsTransientSpawn);
            Assert.AreEqual(0x59540141u, wo.Location.Cell);
            Assert.AreEqual(7u, wo.Location.Instance);
        }

        [TestMethod]
        public void SpawnFixtures_CreateStampEnterAttach_OrDestroy()
        {
            var body = Body(Summoner, "private static void SpawnFixtures(Landblock landblock, DriftWindowOpening o)");

            Has(body, @"CreateFixture\(\s*o\s*,\s*SummonerWcid\s*,\s*o\.EggPosition", "the egg is the Drift Summoner wcid");
            Has(body, @"CreateFixture\(\s*o\s*,\s*PedestalWcid\s*,\s*o\.PedestalPosition", "the pedestal");
            Has(body, @"egg\s*=\s*CreateFixture\([^;]*;\s*if\s*\(\s*egg\s*==\s*null\s*\)\s*\{.*?ApplyWindowEffects\(\s*Live\.AbandonWindow\(\s*o\.TierId\s*,\s*o\.SiteId\s*,\s*o\.Instance\s*,\s*o\.Generation\s*\)\s*\)\s*;\s*return\s*;", "no egg abandons the window at once");
            Has(body, @"catch\s*\(\s*Exception\s+ex\s*\).*ApplyWindowEffects\(\s*Live\.AbandonWindow\(", "a throw abandons the window too");
            Has(body, @"if\s*\(\s*!Live\.AttachAndAnnounce\(\s*o\s*,\s*egg\s*,\s*pedestal\s*\)\s*\)\s*\{.*Destroy", "a refused attach destroys both");

            var create = Body(Summoner, "private static WorldObject CreateFixture(DriftWindowOpening o, uint wcid, ThreadDungeons.Defs.DungeonSpawnPointDef p, string what)");
            Has(create, @"WorldObjectFactory\.CreateNewWorldObject\(\s*wcid\s*\).*PrepareFixture\(\s*wo\s*,\s*PositionFor\(\s*p\s*,\s*Vector2\.Zero\s*,\s*o\.Instance\s*\)\s*\)\s*;.*if\s*\(\s*!wo\.EnterWorld\(\)\s*\)\s*\{.*wo\.Destroy\(\)\s*;.*return\s+null\s*;",
                "create, stamp, then EnterWorld; a refused entry is destroyed");

            Assert.AreEqual(1008751u, DriftSummoner.PedestalWcid);
        }

        // ---- the summon: the fixtures go after the flare ---------------------------------------------------------

        [TestMethod]
        public void SpawnSet_DespawnsTheFixtures_AfterTheFlare()
        {
            var body = Body(Summoner, "private static void SpawnSet(DriftSummonerSiteMatch match, DriftSummonPlan plan, long ticket, uint instance, WorldObject summoner, Player player)");

            Has(body, @"!Live\.Complete\(\s*match\.Tier\.Id\s*,\s*match\.Site\.SiteId\s*,\s*ticket\s*,\s*members\s*,\s*instance\s*,\s*out\s+var\s+fixtures\s*\)", "the window overload of Complete");
            Has(body, @"EnchantUpPurple.*DespawnAfter\(\s*fixtures\s*,\s*FixtureDespawnDelaySeconds\s*\)", "the fixtures despawn after the flare");

            var after = Body(Summoner, "private static void DespawnAfter(IReadOnlyList<object> fixtures, double seconds)");
            Has(after, @"AddDelaySeconds\(\s*seconds\s*\).*foreach\s*\(\s*var\s+f\s+in\s+fixtures\s*\)\s*Despawn\(\s*f\s*\)", "a delayed chain, then Despawn on each fixture's landblock");
            Assert.IsTrue(DriftSummoner.FixtureDespawnDelaySeconds >= 1.0 && DriftSummoner.FixtureDespawnDelaySeconds <= 5.0, "long enough to see the flare");
        }

        // ---- the live environment ------------------------------------------------------------------------------------

        [TestMethod]
        public void LiveEnvironment_WiresTheLiveLockHoldEventManagerAndAnchor()
        {
            var env = LiveEnv();

            Has(env, @"EventLock\s*=\s*DriftTierEventLock\.Live\s*,", "the lock EventManager reads");
            Has(env, @"SignalHold\s*=\s*DriftSignalHold\.Live\s*,", "the hold Landblock.EmitSignal reads");
            Has(env, @"IsEventOn\s*=\s*name\s*=>\s*EventManager\.GetEventStatus\(\s*name\s*\)\s*==\s*ACE\.Entity\.Enum\.GameEventState\.On", "IsEventOn reads EventManager");
            Has(env, @"StopEvent\s*=\s*name\s*=>\s*EventManager\.StopEvent\(\s*name\s*,\s*null\s*,\s*null\s*\)", "StopEvent is EventManager.StopEvent");
            Has(env, @"StartEvent\s*=\s*name\s*=>\s*EventManager\.StartEvent\(\s*name\s*,\s*null\s*,\s*null\s*\)", "StartEvent is EventManager.StartEvent");
            Has(env, @"AnchorLoaded\s*=\s*h\s*=>\s*h\s+is\s+Landblock\s+lb\s*&&\s*LandblockManager\.IsCurrentInstance\(\s*lb\s*\)", "the anchor is the loaded landblock instance");
            Assert.IsFalse(Regex.IsMatch(env, @"new\s+Drift(TierEventLock|SignalHold)\s*\("), "no private lock or hold");
        }

        // ---- the tick, the reload, the reset -----------------------------------------------------------------------

        [TestMethod]
        public void TickLive_RunsTheWindowTick()
        {
            var body = Body(Summoner, "public static void TickLive()");

            Has(body, @"foreach\s*\(\s*var\s+m\s+in\s+Live\.Tick\(\)\s*\)\s*Despawn\(\s*m\s*\)\s*;.*ApplyWindowEffects\(\s*Live\.TickWindowsAt\(\s*now\s*\)", "the set tick, then the window tick and its effects");

            // Fault isolation: the set pass and the window pass are separate RunIsolated blocks, so a throwing set pass never
            // skips the window pass (which is what releases retail's door and wave 1).
            Has(body, @"^\{\s*DriftTierManager\.RunIsolated\(\s*""[^""]+""\s*,\s*\(\s*\)\s*=>\s*\{\s*foreach\s*\(\s*var\s+m\s+in\s+Live\.Tick\(\)\s*\)\s*Despawn\(\s*m\s*\)\s*;\s*\}\s*\)\s*;\s*DriftTierManager\.RunIsolated\(\s*""[^""]+""\s*,\s*\(\s*\)\s*=>\s*\{[^{}]*ApplyWindowEffects\(\s*Live\.TickWindowsAt\(\s*now\s*\)\s*\)\s*;\s*\}\s*\)\s*;\s*DriftTierManager\.RunIsolated\(\s*""[^""]+""\s*,\s*\(\s*\)\s*=>\s*Live\.TickHazards\(\)\s*\)\s*;\s*DriftTierManager\.RunIsolated\(\s*""[^""]+""\s*,\s*\(\s*\)\s*=>\s*Live\.TickReinforcements\(\)\s*\)\s*;\s*DriftTierManager\.RunIsolated\(\s*""[^""]+""\s*,\s*\(\s*\)\s*=>\s*Live\.ApplyExitDoors\(\)\s*\)\s*;\s*\}$",
                "TickLive is exactly five isolated passes: set tick, window pass, site hazard pass (Drift difficulty step 9), reinforcement waves, exit doors");

            var manager = Body(Manager, "public static void TickLive()");
            Has(manager, @"^\{\s*RunIsolated\(\s*""[^""]+""\s*,\s*\(\s*\)\s*=>\s*Live\?\.Tick\(\)\s*\)\s*;\s*RunIsolated\(\s*""[^""]+""\s*,\s*\(\s*\)\s*=>\s*DriftSummoner\.TickLive\(\)\s*\)\s*;\s*\}$",
                "the manager's tier tick is isolated from the summoner tick");

            var apply = Body(Summoner, "internal static void ApplyWindowEffects(DriftWindowTick tick)");
            Has(apply, @"foreach\s*\(\s*var\s+m\s+in\s+tick\.Despawn\s*\)\s*Despawn\(\s*m\s*\)\s*;", "despawns");
            Has(apply, @"foreach\s*\(\s*var\s+r\s+in\s+tick\.Replays\s*\)\s*Replay\(\s*r\s*\)\s*;", "replays");
        }

        [TestMethod]
        public void RunIsolated_SwallowsAThrow_SoTheNextPassRuns()
        {
            var ran = new List<string>();

            DriftTierManager.RunIsolated("first", () => { ran.Add("first"); throw new InvalidOperationException("boom"); });
            DriftTierManager.RunIsolated("second", () => ran.Add("second"));
            DriftTierManager.RunIsolated("null", null);

            CollectionAssert.AreEqual(new[] { "first", "second" }, ran);
            Assert.IsTrue(appender.GetEvents().Any(e => e.Level == Level.Error && e.RenderedMessage.Contains("first threw")), "the throw is logged");
        }

        [TestMethod]
        public void ReloadLive_AppliesTheStoreToTheWindows()
        {
            Has(Body(Manager, "public static DriftTierStore ReloadLive()"),
                @"Live\?\.ReplaceStore\(\s*store\s*\)\s*;\s*DriftSummoner\.WarmLevels\(\s*store\s*\)\s*;\s*DriftSummoner\.ApplyStoreReplacedLive\(\s*store\s*\)\s*;", "reload releases windows the new store dropped");
            Has(Body(Summoner, "public static void ApplyStoreReplacedLive(DriftTierStore store)"),
                @"ApplyWindowEffects\(\s*Live\.OnStoreReplaced\(\s*store\s*\)\s*\)", "OnStoreReplaced, then its effects");
            Has(Body(Summoner, "public static void WarmLevels(DriftTierStore store)"), @"RebuildWatches\(\s*store\s*\)\s*;", "the watched wcids follow the store");
        }

        [TestMethod]
        public void ResetLive_ReleasesAndReplays()
        {
            var body = Body(Summoner, "public static int ResetLive(string tierId, string siteId, out int replayed)");

            Has(body, @"Live\.Reset\(\s*tierId\s*,\s*siteId\s*,\s*out\s+var\s+replays\s*\)", "the window overload of Reset");
            Has(body, @"foreach\s*\(\s*var\s+m\s+in\s+alive\s*\)\s*Despawn\(\s*m\s*\)\s*;", "despawns the set and fixtures");
            Has(body, @"foreach\s*\(\s*var\s+r\s+in\s+replays\s*\)\s*Replay\(\s*r\s*\)\s*;", "replays the held signals");

            var admin = Body(Admin, "public static void HandleDriftTier(Session session, params string[] parameters)");
            Has(admin, @"DriftSummoner\.ResetLive\(\s*siteTier\.Id\s*,\s*siteId\s*,\s*out\s+var\s+replayed\s*\)", "resetsite uses the replaying reset");
            Has(admin, @"\{replayed\}", "resetsite reports the window release");
        }

        [TestMethod]
        public void Replay_EmitsFromTheRecordedEmitter_OnTheLandblockQueue()
        {
            var body = Body(Summoner, "internal static void Replay(DriftSignalReplay r)");

            Has(body, @"EnqueueAction\(\s*new\s+ActionEventDelegate\(\s*\(\s*\)\s*=>\s*\{\s*var\s+e\s*=\s*lb\.GetObject\(\s*r\.EmitterGuid\s*\)\s*;.*if\s*\(\s*e\s*!=\s*null\s*\)\s*lb\.EmitSignal\(\s*e\s*,\s*r\.Signal\s*\)\s*;\s*else\s+log\.Warn\(",
                "the recorded emitter is looked up and the signal emitted on the anchor landblock's queue");

            // Behaviour: a replay whose anchor is not a landblock is dropped with a warning, never a throw.
            DriftSummoner.Replay(new DriftSignalReplay(0x5954, 0, 0x7595418A, "ClosePortalDoor", new object()));
            DriftSummoner.Replay(null);
            Assert.IsTrue(Warnings().Any(w => w.Contains("ClosePortalDoor")), "the dropped replay is logged");
        }

        // ---- the legacy forwarders warn when they discard ----------------------------------------------------------

        private sealed class Handle
        {
            public bool Destroyed;
        }

        private static DriftSummoner NewSummoner(Func<DateTime> now)
            => new DriftSummoner(new DriftSummonerEnvironment
            {
                Now = now,
                Enabled = () => true,
                MemberDestroyed = h => h is not Handle x || x.Destroyed,
                MemberDead = h => h is not Handle x || x.Destroyed,
                EventLock = new DriftTierEventLock(),
                SignalHold = new DriftSignalHold(),
                AnchorLoaded = _ => true,
            });

        [TestMethod]
        public void LegacyComplete_WarnsWhenItDropsFixtures()
        {
            var t0 = new DateTime(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc);
            var s = NewSummoner(() => t0);
            var store = DriftSummonerWindowTests.StoreOf(DriftSummonerWindowTests.Curator());
            var tier = store.Get("curator");
            var match = new DriftSummonerSiteMatch(tier, tier.SummonerSites[0], 0);

            var o = s.OnRetailDeath(store, DriftSummonerWindowTests.CuratorWcid, DriftSummonerWindowTests.SiteCell, 0, new object()).Single();
            Assert.IsTrue(s.AttachFixtures("curator", "sanctum", 0, o.Generation, new Handle(), new Handle()));
            Assert.AreEqual(DriftSummonDecision.Summon, s.TryReserve(match, null, out _, out var ticket));

            Assert.AreEqual(0, Warnings().Count(w => w.Contains("legacy")), "control: no warning yet");
            Assert.IsTrue(s.Complete("curator", "sanctum", ticket, new object[] { new Handle() }));

            StringAssert.Contains(Warnings().Single(w => w.Contains("legacy")), "2 fixture(s)");
        }

        [TestMethod]
        public void LegacyComplete_NoFixtures_NoWarning()
        {
            var t0 = new DateTime(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc);
            var s = NewSummoner(() => t0);
            var store = DriftTierStore.Parse(new[] { ("testtier.json", DriftTierTestData.GoodJson) });
            var match = new DriftSummonerSiteMatch(store.Tiers[0], store.Tiers[0].SummonerSites[0], 0);

            Assert.AreEqual(DriftSummonDecision.Summon, s.TryReserve(match, null, out _, out var ticket));
            Assert.IsTrue(s.Complete(store.Tiers[0].Id, store.Tiers[0].SummonerSites[0].SiteId, ticket, new object[] { new Handle() }));

            Assert.AreEqual(0, Warnings().Count(w => w.Contains("legacy")));
        }

        [TestMethod]
        public void LegacyReset_WarnsWhenItDropsReplays()
        {
            var t0 = new DateTime(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc);
            var hold = new DriftSignalHold();
            var s = new DriftSummoner(new DriftSummonerEnvironment
            {
                Now = () => t0,
                Enabled = () => true,
                EventLock = new DriftTierEventLock(),
                SignalHold = hold,
                AnchorLoaded = _ => true,
            });
            var store = DriftSummonerWindowTests.StoreOf(DriftSummonerWindowTests.Curator());

            s.OnRetailDeath(store, DriftSummonerWindowTests.CuratorWcid, DriftSummonerWindowTests.SiteCell, 0, new object());

            // Control: a reset with nothing held does not warn.
            s.Reset("curator", "other-site");
            Assert.AreEqual(0, Warnings().Count(w => w.Contains("legacy")));

            Assert.IsTrue(hold.TryDrop(DriftSummonerWindowTests.SiteLandblock, 0, DriftSummonerWindowTests.Watcher, DriftSummonerWindowTests.Door));
            s.Reset("curator", "sanctum");

            StringAssert.Contains(Warnings().Single(w => w.Contains("legacy")), "1 held signal(s)");
        }

        // ---- /drifttier summoners ------------------------------------------------------------------------------------

        [TestMethod]
        public void SiteLines_ShowTheWindowState()
        {
            var t0 = new DateTime(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc);
            var now = t0;
            var s = NewSummoner(() => now);
            var store = DriftSummonerWindowTests.StoreOf(DriftSummonerWindowTests.Curator());
            var tier = store.Get("curator");
            var match = new DriftSummonerSiteMatch(tier, tier.SummonerSites[0], 0);

            Assert.IsFalse(s.SiteLines(store).Single().Contains("window"), "control: a closed window adds nothing");

            var o = s.OnRetailDeath(store, DriftSummonerWindowTests.CuratorWcid, DriftSummonerWindowTests.SiteCell, 0, new object()).Single();
            s.AttachFixtures("curator", "sanctum", 0, o.Generation, new Handle(), new Handle());
            StringAssert.Contains(s.SiteLines(store).Single(), "window open, closes in 5m 00s");

            Assert.AreEqual(DriftSummonDecision.Summon, s.TryReserve(match, null, out _, out var ticket));
            var boss = new Handle();
            Assert.IsTrue(s.Complete("curator", "sanctum", ticket, new object[] { boss }, 0, out _));
            StringAssert.Contains(s.SiteLines(store).Single(), "window fighting");

            now = t0.AddSeconds(10);
            boss.Destroyed = true;
            StringAssert.Contains(s.SiteLines(store).Single(), "window afterglow, closes in 5m 00s");
        }
    }
}
