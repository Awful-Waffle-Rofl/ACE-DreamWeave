using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.DriftTiers;
using ACE.Server.Entity;
using ACE.Server.Pinnacles;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>
    /// The Drift Summoner's spawn: the stamps PrepareSpawn puts on a real Creature from the plan, and comment-stripped source pins
    /// on the live wiring this harness cannot run (the ActOnUse dispatch, the landblock enqueue, the scale -> stamp -> EnterWorld
    /// order, the world tick, the live MemberGone, the admin verbs). Each pin fails when its call is removed.
    /// </summary>
    [TestClass]
    public class DriftSummonerSpawnTests
    {
        private static uint nextGuid = 0x7F6B0000;
        private static uint nextWcid = 996400;

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            TestGameTables.EnsureInitialized();
        }

        private static Creature NewCreature()
        {
            var weenie = new Weenie
            {
                WeenieClassId = nextWcid++,
                WeenieType = WeenieType.Creature,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Drift Raid Commander" } },
                PropertiesBool = new Dictionary<PropertyBool, bool> { { PropertyBool.Attackable, true } },
                PropertiesInt = new Dictionary<PropertyInt, int>(),
                PropertiesAttribute2nd = new Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd>
                {
                    [PropertyAttribute2nd.MaxHealth] = new PropertiesAttribute2nd { InitLevel = 1000 },
                },
            };

            return new Creature(weenie, new ObjectGuid(nextGuid++));
        }

        private static DriftSummonPlan Plan(int gate = 250, double tether = 40, int ttl = 900)
        {
            var site = new DriftTierSummonerSiteDef
            {
                SiteId = "s",
                Position = new ACE.Server.ThreadDungeons.Defs.DungeonSpawnPointDef { Cell = 0x00CB04B0, X = 1, Y = 2, Z = 3 },
                BossWcid = 1, BossLevel = 400, AddWcid = 2, AddCount = 2, AddLevel = 375,
                TetherRadius = tether, TtlSeconds = ttl, RearmSeconds = 300,
            };

            return DriftSummonerLogic.BuildPlan(new DriftTierDef { Id = "t", MinPlayerTargetLevel = gate }, site);
        }

        [TestMethod]
        public void PrepareSpawn_StampsGateTransientTtlAndTether()
        {
            var c = NewCreature();

            DriftSummoner.PrepareSpawn(c, Plan(gate: 275, tether: 35, ttl: 600));

            Assert.AreEqual(275, c.MinPlayerTargetLevel);
            Assert.IsTrue(c.IsTransientSpawn);
            Assert.AreEqual(600.0, c.TimeToRot);
            Assert.AreEqual(35.0, c.TetherRadius);
            Assert.AreEqual(70.0, c.HomeRadius);
            Assert.IsTrue(c.DisableSticky);
        }

        [TestMethod]
        public void PrepareSpawn_SameStampsOnEveryMemberOfTheSet()
        {
            var plan = Plan();
            var set = plan.Spawns.Select(_ => NewCreature()).ToList();

            foreach (var c in set)
                DriftSummoner.PrepareSpawn(c, plan);

            Assert.AreEqual(3, set.Count);
            Assert.IsTrue(set.All(c => c.MinPlayerTargetLevel == 250 && c.IsTransientSpawn && c.TimeToRot == 900.0 && c.TetherRadius == 40.0));
            Assert.IsTrue(set.All(c => ReferenceEquals(c.DriftTier, DriftTierTunables.KeysFor("t"))), "every member carries its tier's dial keys (the damage dial)");
        }

        // ---- the idle clock's damage reader (live LastDamagedAt) ---------------------------------------------------

        private static readonly DateTime T0 = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

        private static void Log(Creature c, int amount, DateTime at)
        {
            var entry = new DamageHistoryEntry(c, new ObjectGuid(0x50000001), DamageType.Slash, amount);
            entry.Time = at;
            c.DamageHistory.Log.Add(entry);
        }

        [TestMethod]
        public void LastDamageTime_IsTheNewestDamageEntry_NotTheOldest()
        {
            var c = NewCreature();
            Log(c, -40, T0);                    // damage
            Log(c, 25, T0.AddSeconds(10));      // heal
            Log(c, -15, T0.AddSeconds(20));     // damage, newest

            Assert.AreEqual(T0.AddSeconds(20), DriftSummoner.LastDamageTime(c));
        }

        [TestMethod]
        public void LastDamageTime_SkipsANewerHeal()
        {
            var c = NewCreature();
            Log(c, -40, T0);                    // damage
            Log(c, -10, T0.AddSeconds(10));     // damage, newest damage
            Log(c, 25, T0.AddSeconds(20));      // heal, newest entry

            Assert.AreEqual(T0.AddSeconds(10), DriftSummoner.LastDamageTime(c), "a heal is not damage, so it never resets the idle clock");
        }

        [TestMethod]
        public void LastDamageTime_EmptyOrHealOnlyLog_IsNull()
        {
            var c = NewCreature();
            Assert.IsNull(DriftSummoner.LastDamageTime(c));

            Log(c, 25, T0);
            Assert.IsNull(DriftSummoner.LastDamageTime(c));

            Assert.IsNull(DriftSummoner.LastDamageTime(null));
        }

        // ---- level warm-up ---------------------------------------------------------------------------------------

        [TestMethod]
        public void LevelsToWarm_DistinctBossAndAddLevels_AcrossTiers_SkippingAddsWhenNone()
        {
            DriftTierSummonerSiteDef Site(string id, int boss, int add, int addCount)
                => new DriftTierSummonerSiteDef { SiteId = id, BossLevel = boss, AddLevel = add, AddCount = addCount };

            var a = new DriftTierDef { Id = "a", SummonerSites = new List<DriftTierSummonerSiteDef> { Site("x", 400, 375, 2), Site("y", 400, 375, 2) } };
            var b = new DriftTierDef { Id = "b", SummonerSites = new List<DriftTierSummonerSiteDef> { Site("z", 450, 999, 0) } };

            var store = DriftTierStore.Parse(Array.Empty<(string, string)>());
            CollectionAssert.AreEqual(new int[0], DriftSummoner.LevelsToWarm(store).ToList());

            CollectionAssert.AreEqual(new[] { 375, 400, 450 }, DriftSummoner.LevelsToWarmOf(new[] { a, b }).ToList(), "999 is an add level with addCount 0");
        }

        [TestMethod]
        public void StoreLoadAndReload_WarmTheSummonerLevels()
        {
            Has(Body("Source/ACE.Server/DriftTiers/DriftTierManager.cs", "public static void Initialize()"),
                @"Live\s*=\s*new\s+DriftTierManager\(.*DriftSummoner\.WarmLevels\(\s*Live\.Store\s*\)\s*;", "startup warms after loading the store");
            Has(Body("Source/ACE.Server/DriftTiers/DriftTierManager.cs", "public static DriftTierStore ReloadLive()"),
                @"Live\?\.ReplaceStore\(\s*store\s*\)\s*;\s*DriftSummoner\.WarmLevels\(\s*store\s*\)\s*;", "reload warms the new store");
            Has(Body(Summoner, "public static void WarmLevels(DriftTierStore store)"),
                @"foreach\s*\(\s*var\s+tier\s+in\s+\(\s*store\s*\?\?\s*DriftTierStore\.Empty\s*\)\.Tiers\s*\)\s*foreach\s*\(\s*var\s+level\s+in\s+LevelsToWarmOf\(\s*new\[\]\s*\{\s*tier\s*\}\s*\)\s*\)\s*PinnacleScaling\.Warm\(\s*level\s*,\s*tier\.ScalingOptions\s*\)\s*;",
                "every level of every tier is warmed with that tier's scaling options");
        }

        [TestMethod]
        public void EggWeenie_CarriesAPhysicsEffectTableThatMapsTheFlare()
        {
            var sql = PooledLootSourceText.ReadRaw("Content/sql/weenies/1008750 Drift Summon Stone.sql");

            Assert.IsTrue(Regex.IsMatch(sql, @"\(1008750,\s*22,\s*872415275\)"), "DID 22 PhysicsEffectTable 0x3400002B, which maps EnchantUpPurple (67)");
            Has(Body(Summoner, "private static void SpawnSet(DriftSummonerSiteMatch match, DriftSummonPlan plan, long ticket, uint instance, WorldObject summoner, Player player)"),
                @"PlayScript\.EnchantUpPurple", "the flare the table maps");
        }

        // ---- source pins -----------------------------------------------------------------------------------------

        private const string Summoner = "Source/ACE.Server/DriftTiers/DriftSummoner.cs";

        private static string Body(string path, string signature)
            => PooledLootSourceText.MethodBody(PooledLootSourceText.Read(path), signature);

        private static void Has(string body, string pattern, string what)
            => Assert.IsTrue(Regex.IsMatch(body, pattern, RegexOptions.Singleline), what);

        [TestMethod]
        public void GenericObjectActOnUse_DispatchesToTheSummoner()
            => Has(Body("Source/ACE.Server/WorldObjects/GenericObject.cs", "public override void ActOnUse(WorldObject activator)"),
                @"if\s*\(\s*DriftTiers\.DriftSummoner\.TryHandleUse\(\s*this\s*,\s*player\s*\)\s*\)\s*return\s*;",
                "GenericObject.ActOnUse hands the Drift Summoner to DriftSummoner.TryHandleUse");

        [TestMethod]
        public void TryHandleUse_KeysOnTheSummonerWcid()
            => Has(Body(Summoner, "public static bool TryHandleUse(WorldObject summoner, Player player)"),
                @"summoner\.WeenieClassId\s*!=\s*SummonerWcid\)\s*return\s+false\s*;.*HandleUse\(\s*summoner\s*,\s*player\s*\)",
                "only the summoner wcid is handled");

        [TestMethod]
        public void HandleUse_SpawnsOnTheSummonersLandblockQueue()
        {
            var body = Body(Summoner, "private static void HandleUse(WorldObject summoner, Player player)");
            Has(body, @"var\s+landblock\s*=\s*summoner\.CurrentLandblock\s*;", "the landblock is the summoner's");
            Has(body, @"landblock\.EnqueueAction\(\s*new\s+ActionEventDelegate\(\s*\(\)\s*=>\s*SpawnSet\(", "SpawnSet runs on that landblock's queue");
            Has(body, @"Live\.TryReserve\(.*landblock\.EnqueueAction", "the site is reserved before the spawn is queued");
        }

        [TestMethod]
        public void HandleUse_ResolvesTheSiteFromTheSummonersPosition_AndBuildsThePlan()
        {
            var body = Body(Summoner, "private static void HandleUse(WorldObject summoner, Player player)");
            Has(body, @"DriftSummonerLogic\.ResolveSite\(\s*store\.Tiers\s*,\s*loc\.Cell\s*,\s*loc\.Pos\s*\)", "nearest site in the summoner's landblock");
            Has(body, @"var plan = Live\.PlanFor\(\s*match\s*\);", "the plan comes from the JSON, with the live boss health dial (PlanFor -> DriftSummonerLogic.BuildPlan)");
        }

        [TestMethod]
        public void ScaleToSpawnLevel_BossTierKeepsThePlannedLevel_NotTheStampedMargin()
        {
            var original = DriftSummoner.Scale;
            var calls = new List<(int Level, PinnacleTier Tier, double Mult)>();
            var options = new PinnacleScalingOptions { ThreadsCurveAboveBandEdge = true, EliteRaiseAttributes = true };
            var seen = new List<PinnacleScalingOptions>();

            try
            {
                // Stands in for PinnacleScaling.Apply, which stamps TierLevel (ceil(L x 1.10) for Boss) on success.
                DriftSummoner.Scale = (c, level, tier, mult, o) => { calls.Add((level, tier, mult)); seen.Add(o); c.Level = PinnacleScaling.TierLevel(tier, level); return true; };

                var boss = NewCreature();
                var add = NewCreature();
                var plan = Plan();

                Assert.IsTrue(DriftSummoner.ScaleToSpawnLevel(boss, plan.Spawns.Single(s => s.IsBoss), options));
                Assert.IsTrue(DriftSummoner.ScaleToSpawnLevel(add, plan.Spawns.First(s => !s.IsBoss), options));

                CollectionAssert.AreEqual(new[] { (400, PinnacleTier.Boss, 1.0), (375, PinnacleTier.Elite, 1.0) }, calls,
                    "the boss scales as Pinnacle Boss and an add as Elite, at the planned levels, with no health multiplier");
                Assert.AreEqual(2, seen.Count);
                Assert.IsTrue(seen.All(o => ReferenceEquals(o, options)), "the tier's scaling options reach PinnacleScaling.Apply");
                Assert.AreEqual(400, boss.Level, "bossLevel, not the Boss tier's ceil(400 x 1.10) = 440");
                Assert.AreEqual(375, add.Level);
                Assert.AreEqual(440, PinnacleScaling.TierLevel(PinnacleTier.Boss, 400), "the premise: the tier alone would stamp 440");

                DriftSummoner.Scale = (c, level, tier, _, _) => false;

                var untouched = NewCreature();
                untouched.Level = 7;

                Assert.IsFalse(DriftSummoner.ScaleToSpawnLevel(untouched, plan.Spawns.First(), options));
                Assert.AreEqual(7, untouched.Level, "a scaling that did not run leaves the creature as authored");
            }
            finally
            {
                DriftSummoner.Scale = original;
            }
        }

        [TestMethod]
        public void Create_ScalesThenStampsThenEntersTheWorld()
        {
            var body = Body(Summoner, "private static Creature Create(DriftSummonerSiteMatch match, DriftSummonSpawn spawn, DriftSummonPlan plan, Position at)");
            Has(body,
                @"creature\.Location\s*=\s*at\s*;\s*if\s*\(\s*!ScaleToSpawnLevel\(\s*creature\s*,\s*spawn\s*,\s*match\.Tier\.ScalingOptions\s*\)\s*\)\s*log\.Warn\([^;]*spawn\.Wcid[^;]*spawn\.Level[^;]*\)\s*;\s*PrepareSpawn\(\s*creature\s*,\s*plan\s*\)\s*;\s*if\s*\(\s*!creature\.EnterWorld\(\)\s*\)",
                "placed, scaled as the spawn's tier (a scaling that did not run is warned with wcid and level), stamped, and only then entered");
        }

        [TestMethod]
        public void SpawnSet_NoBoss_NoAdds()
            => Has(Body(Summoner, "private static void SpawnSet(DriftSummonerSiteMatch match, DriftSummonPlan plan, long ticket, uint instance, WorldObject summoner, Player player)"),
                @"if\s*\(\s*creature\s*==\s*null\s*&&\s*spawn\.IsBoss\s*\)\s*break\s*;",
                "a boss that fails to spawn stops the set");

        [TestMethod]
        public void SpawnOne_FixedAdd_StandsAtItsPoint()
        {
            var tierJson = DriftSummonerWindowTests.Curator();
            var siteJson = tierJson["summonerSites"].AsArray()[0].AsObject();
            siteJson["addPositions"] = new System.Text.Json.Nodes.JsonArray(Enumerable.Range(0, 4)
                .Select(i => (System.Text.Json.Nodes.JsonNode)DriftSummonerWindowTests.Point(DriftSummonerWindowTests.SiteCell, 20 + i, 30 + 2 * i, 0))
                .ToArray());

            var tier = DriftSummonerWindowTests.StoreOf(tierJson).Get("curator");
            var site = tier.SummonerSites[0];
            var plan = DriftSummonerLogic.BuildPlan(tier, site);
            const uint instance = 0x00010007;

            Assert.AreEqual(5, plan.Spawns.Count, "boss + 4 adds");

            var boss = DriftSummoner.FirstPositionOf(site, plan.Spawns[0], instance);
            Assert.AreEqual(site.Position.Cell, boss.Cell);
            Assert.AreEqual(site.Position.X, boss.PositionX);
            Assert.AreEqual(site.Position.Y, boss.PositionY);
            Assert.AreEqual(instance, boss.Instance);

            for (var i = 0; i < 4; i++)
            {
                var add = DriftSummoner.FirstPositionOf(site, plan.Spawns[1 + i], instance);
                Assert.AreEqual(site.AddPositions[i].Cell, add.Cell, $"add {i} cell");
                Assert.AreEqual(site.AddPositions[i].X, add.PositionX, $"add {i} X");
                Assert.AreEqual(site.AddPositions[i].Y, add.PositionY, $"add {i} Y");
                Assert.AreEqual(instance, add.Instance, $"add {i} instance");
                Assert.AreNotEqual(boss.PositionX, add.PositionX, $"add {i} is not on the boss");
            }

            Has(Body(Summoner, "private static Creature SpawnOne(DriftSummonerSiteMatch match, DriftSummonSpawn spawn, DriftSummonPlan plan, uint instance)"),
                @"var\s+first\s*=\s*FirstPositionOf\(\s*match\.Site\s*,\s*spawn\s*,\s*instance\s*\)\s*;\s*var\s+creature\s*=\s*Create\(\s*match\s*,\s*spawn\s*,\s*plan\s*,\s*first\s*\)",
                "SpawnOne's first try is FirstPositionOf");
        }

        [TestMethod]
        public void SpawnSet_ReportsBack_AndDespawnsWhenStale()
            => Has(Body(Summoner, "private static void SpawnSet(DriftSummonerSiteMatch match, DriftSummonPlan plan, long ticket, uint instance, WorldObject summoner, Player player)"),
                @"if\s*\(\s*!Live\.Complete\(\s*match\.Tier\.Id\s*,\s*match\.Site\.SiteId\s*,\s*ticket\s*,\s*members\s*,\s*instance\s*,\s*out\s+var\s+fixtures\s*\)\s*\)\s*\{.*Despawn\(\s*m\s*\)",
                "the set is recorded, or despawned if the site was reset meanwhile");

        [TestMethod]
        public void SpawnSet_TellsSummonedAndFlares_OnlyAfterARecordedNonEmptySet()
        {
            var body = Body(Summoner, "private static void SpawnSet(DriftSummonerSiteMatch match, DriftSummonPlan plan, long ticket, uint instance, WorldObject summoner, Player player)");
            Has(body,
                @"!Live\.Complete\(.*if\s*\(\s*members\.Count\s*==\s*0\s*\)\s*\{.*?Tell\(\s*player\s*,\s*FailedLine\s*\)\s*;\s*return\s*;\s*\}\s*Tell\(\s*player\s*,\s*DriftSummonerLogic\.ReplyFor\(\s*DriftSummonDecision\.Summon\s*,.*EnchantUpPurple",
                "nothing spawned -> the failure line; else the summoned line, then the flare, after Complete");
        }

        [TestMethod]
        public void HandleUse_TellsOnlyRefusals_AndPassesTheInstance()
        {
            var body = Body(Summoner, "private static void HandleUse(WorldObject summoner, Player player)");
            Has(body, @"if\s*\(\s*decision\s*!=\s*DriftSummonDecision\.Summon\s*\)\s*\{\s*Tell\(\s*player\s*,\s*DriftSummonerLogic\.ReplyFor\(", "the refusal is told at use");
            Assert.IsFalse(Regex.IsMatch(body, @"EnchantUpPurple"), "the flare is not played at use");
            Assert.AreEqual(1, Regex.Matches(body, @"DriftSummonerLogic\.ReplyFor\(").Count, "the summoned line is not told at use");
            Has(body, @"Live\.TryReserve\(\s*match\s*,\s*plan\s*,\s*out\s+var\s+remaining\s*,\s*out\s+var\s+ticket\s*,\s*instance\s*\)", "the state is per landblock instance");
            Has(body, @"var\s+instance\s*=\s*loc\.Instance\s*;", "the instance is the summoner's");
        }

        [TestMethod]
        public void WorldTick_TicksTheSummoner()
            => Has(Body("Source/ACE.Server/DriftTiers/DriftTierManager.cs", "public static void TickLive()"),
                @"DriftSummoner\.TickLive\(\)", "DriftTierManager.TickLive (the world tick) ticks the summoner");

        [TestMethod]
        public void TickLive_DespawnsWhatTheTickReturns()
            => Has(Body(Summoner, "public static void TickLive()"),
                @"foreach\s*\(\s*var\s+m\s+in\s+Live\.Tick\(\)\s*\)\s*Despawn\(\s*m\s*\)\s*;", "TTL-expired members are despawned");

        private static string LiveEnv()
            => PooledLootSourceText.ExpressionBody(PooledLootSourceText.Read(Summoner), "public static DriftSummonerEnvironment LiveEnvironment()");

        [TestMethod]
        public void LiveEnvironment_LivenessIsNotDestroyed()
            => Has(LiveEnv(), @"MemberDestroyed\s*=\s*h\s*=>\s*h\s+is\s+not\s+WorldObject\s+wo\s*\|\|\s*wo\.IsDestroyed\s*,",
                "liveness is IsDestroyed alone, so an unload frees the site");

        [TestMethod]
        public void LiveEnvironment_BossDownIsDeadOrDestroyed()
            => Has(LiveEnv(), @"MemberDead\s*=\s*h\s*=>\s*h\s+is\s+not\s+WorldObject\s+wo\s*\|\|\s*wo\.IsDestroyed\s*\|\|\s*\(\s*wo\s+is\s+Creature\s+c\s*&&\s*c\.IsDead\s*\)",
                "the boss counts as down once dead or destroyed");

        [TestMethod]
        public void LiveEnvironment_LastDamageReadsTheDamageHistory()
        {
            Has(LiveEnv(), @"LastDamagedAt\s*=\s*h\s*=>\s*h\s+is\s+Creature\s+c\s*\?\s*LastDamageTime\(\s*c\s*\)", "the idle clock reads LastDamageTime");
            Has(Body(Summoner, "internal static DateTime? LastDamageTime(Creature creature)"), @"creature\?\.DamageHistory\?\.Log.*entry\.Amount\s*<\s*0.*return\s+entry\.Time", "the newest damage entry's time");
        }

        [TestMethod]
        public void LiveEnvironment_ReadsTheTierMasterSwitch()
            => Has(LiveEnv(),
                @"Enabled\s*=\s*\(\)\s*=>\s*DriftTierManager\.Live\?\.MasterSwitch\(\)\s*\?\?\s*false", "drift_tiers_enabled, through the tier manager");

        [TestMethod]
        public void Admin_SummonersAndResetSite()
        {
            var body = Body("Source/ACE.Server/Command/Handlers/DriftTierAdminCommands.cs", "public static void HandleDriftTier(Session session, params string[] parameters)");
            Has(body, @"DriftSummoner\.Live\.SiteLines\(\s*manager\.Store\s*\)", "summoners lists the live site states");
            Has(body, @"DriftSummoner\.ResetLive\(\s*siteTier\.Id\s*,\s*siteId\s*,\s*out\s+var\s+replayed\s*\)", "resetsite resets the named site");
        }

        [TestMethod]
        public void AdminParse_SummonersAndResetSite()
        {
            Assert.AreEqual(ACE.Server.Command.Handlers.DriftTierAdminVerb.Summoners, ACE.Server.Command.Handlers.DriftTierAdminCommands.Parse(new[] { "summoners" }).Verb);
            Assert.IsNull(ACE.Server.Command.Handlers.DriftTierAdminCommands.Parse(new[] { "SUMMONERS" }).Error);

            var r = ACE.Server.Command.Handlers.DriftTierAdminCommands.Parse(new[] { "resetsite", "summoning", "kazyk-ri" });
            Assert.AreEqual((ACE.Server.Command.Handlers.DriftTierAdminVerb.ResetSite, "summoning", "kazyk-ri"), (r.Verb, r.TierId, r.SiteId));
            Assert.IsNull(r.Error);

            foreach (var bad in new[] { new[] { "summoners", "x" }, new[] { "resetsite", "summoning" }, new[] { "resetsite" } })
                Assert.AreEqual(ACE.Server.Command.Handlers.DriftTierAdminCommands.UsageText, ACE.Server.Command.Handlers.DriftTierAdminCommands.Parse(bad).Error, string.Join(" ", bad));
        }
    }
}
