using System.Text.RegularExpressions;

using ACE.Server.Tests.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>
    /// Source pins on the Drift Tier runtime wiring that cannot run under this harness (the world loop, startup, the live
    /// environment, the admin handler, the turn-in's live body). Each pin reads comment-stripped code and checks one call site,
    /// so deleting that call fails exactly that test.
    /// </summary>
    [TestClass]
    public class DriftTierWiringPinTests
    {
        private static string Body(string path, string signature)
            => PooledLootSourceText.MethodBody(PooledLootSourceText.Read(path), signature);

        private static string Expr(string path, string signature)
            => PooledLootSourceText.ExpressionBody(PooledLootSourceText.Read(path), signature);

        private static void Has(string body, string pattern, string what)
            => Assert.IsTrue(Regex.IsMatch(body, pattern), what);

        private const string WorldManager = "Source/ACE.Server/Managers/WorldManager.cs";
        private const string Manager = "Source/ACE.Server/DriftTiers/DriftTierManager.cs";
        private const string Admin = "Source/ACE.Server/Command/Handlers/DriftTierAdminCommands.cs";
        private const string TurnIn = "Source/ACE.Server/DriftTiers/DriftTierTurnIn.cs";

        [TestMethod]
        public void WorldTick_CallsTickLive()
            => Has(Body(WorldManager, "public static bool UpdateGameWorld()"), @"DriftTierManager\.TickLive\(\)\s*;", "UpdateGameWorld ticks the manager");

        [TestMethod]
        public void WorldLoopShutdown_CallsOnShutdown()
            => Has(Body(WorldManager, "private static void UpdateWorld()"), @"DriftTierManager\.OnShutdown\(\)\s*;", "the world loop's shutdown aborts live tiers");

        [TestMethod]
        public void Startup_CallsInitialize()
            => Has(Body("Source/ACE.Server/Program.cs", "public static void Main(string[] args)"), @"DriftTierManager\.Initialize\(\)\s*;", "Program.Main initializes the manager");

        [TestMethod]
        public void LiveEnvironment_ReadsTheTunable()
            => Has(Expr(Manager, "public static DriftTierEnvironment LiveEnvironment()"), @"Enabled\s*=\s*\(\)\s*=>\s*PropertyManager\.GetBool\(""drift_tiers_enabled""\)\.Item", "the switch reads drift_tiers_enabled");

        [TestMethod]
        public void LiveEnvironment_NpcGoneReadsIsDestroyed()
            => Has(Expr(Manager, "public static DriftTierEnvironment LiveEnvironment()"), @"NpcGone\s*=\s*h\s*=>\s*h\s+is\s+not\s+WorldObject\s+wo\s*\|\|\s*wo\.IsDestroyed", "NpcGone is the NPC's IsDestroyed");

        [TestMethod]
        public void LiveEnvironment_AnchorLoadedIsTheCurrentLandblockInstance()
            => Has(Expr(Manager, "public static DriftTierEnvironment LiveEnvironment()"), @"AnchorLoaded\s*=\s*h\s*=>\s*h\s+is\s+Landblock\s+lb\s*&&\s*LandblockManager\.IsCurrentInstance\(lb\)", "AnchorLoaded asks whether the arm landblock is still the loaded one");

        [TestMethod]
        public void LiveEnvironment_StopEventCallsEventManager()
            => Has(Expr(Manager, "public static DriftTierEnvironment LiveEnvironment()"), @"StopEvent\s*=\s*name\s*=>\s*EventManager\.StopEvent\(name,", "StopEvent is EventManager.StopEvent");

        [TestMethod]
        public void LiveEnvironment_StartEventCallsEventManager()
            => Has(Expr(Manager, "public static DriftTierEnvironment LiveEnvironment()"), @"StartEvent\s*=\s*name\s*=>\s*EventManager\.StartEvent\(name,", "StartEvent is EventManager.StartEvent");

        [TestMethod]
        public void LiveEnvironment_IsEventOnReadsEventStatus()
            => Has(Expr(Manager, "public static DriftTierEnvironment LiveEnvironment()"), @"IsEventOn\s*=\s*name\s*=>\s*EventManager\.GetEventStatus\(name\)\s*==", "IsEventOn reads EventManager.GetEventStatus");

        [TestMethod]
        public void LiveEnvironment_UsesTheLiveEventLock()
            => Has(Expr(Manager, "public static DriftTierEnvironment LiveEnvironment()"), @"EventLock\s*=\s*DriftTierEventLock\.Live\s*,", "the manager locks the same lock EventManager reads");

        private static string AdminBody()
            => Body(Admin, "public static void HandleDriftTier(Session session, params string[] parameters)");

        [TestMethod]
        public void Admin_StatusListsLines()
            => Has(AdminBody(), @"manager\.StatusLines\(\)", "status prints StatusLines");

        [TestMethod]
        public void Admin_ReloadReloadsTheLiveStore()
            => Has(AdminBody(), @"DriftTierManager\.ReloadLive\(\)", "reload calls ReloadLive");

        [TestMethod]
        public void Admin_ArmArmsIgnoringTheSwitch()
            => Has(AdminBody(), @"manager\.Arm\(\s*tierId\s*,\s*request\s*,\s*out\s+var\s+run\s*,\s*ignoreMasterSwitch:\s*true\s*(,\s*allowDraft:\s*verb\s*==\s*DriftTierAdminVerb\.Defense\s*)?\)", "arm calls manager.Arm with ignoreMasterSwitch (and allowDraft only for the defense verb)");

        [TestMethod]
        public void Admin_EndEndsWithTheParsedReason()
            => Has(AdminBody(), @"manager\.End\(\s*tierId\s*,\s*reason\s*,", "end calls manager.End(tierId, reason, ...)");

        private const string RunArmSig = "internal static DriftTurnInDecision RunArm(DriftTierManager manager, DriftTierDef tier, WorldObject npc, DriftTurnInPlayer p)";

        [TestMethod]
        public void TurnIn_TakesThroughTakeTomes_WithThePlayersConsume()
        {
            Has(Body(TurnIn, RunArmSig), @"TakeTomes\(\s*manager\s*,\s*tier\s*,\s*run\s*,\s*p\.Consume\s*\)", "RunArm takes tomes through TakeTomes");
            Has(Expr(TurnIn, "public static DriftTurnInPlayer Of(WorldObject npc, Player player)"),
                @"Consume\s*=\s*wcid\s*=>\s*player\.TryConsumeFromInventoryWithNetworking\(\s*wcid\s*,\s*1\s*\)", "the live consume is the player's inventory");
        }

        [TestMethod]
        public void TurnIn_BothEntryPointsRunRunArm()
        {
            Has(Body(TurnIn, "private static void ExecuteCore(DriftTierManager manager, WorldObject npc, Player player, string message)"),
                @"RunArm\(\s*manager\s*,\s*tier\s*,\s*npc\s*,\s*DriftTurnInPlayer\.Of\(npc,\s*player\)\s*\)", "the emote verb runs RunArm");
            Has(Body(TurnIn, "public static void HandleGive(Player player, WorldObject npc, WorldObject item)"),
                @"HandleGiveCore\(\s*DriftTierManager\.Live\s*,\s*npc\s*,\s*item\.WeenieClassId\s*,\s*DriftTurnInPlayer\.Of\(npc,\s*player\)\s*\)", "the give intercept runs the live manager");
        }

        [TestMethod]
        public void TurnIn_RecordsTheNpcsExpiryAndLandblock()
        {
            var body = Body(TurnIn, RunArmSig);
            Has(body, @"NpcExpiresAt\s*=\s*ExpiryOf\(npc\)", "the arm records the NPC's lifespan end");
            Has(body, @"AnchorHandle\s*=\s*npc\.CurrentLandblock", "the arm records the NPC's landblock");
        }

        [TestMethod]
        public void TurnIn_ExpiryFallsBackToTheGenerator()
            => Has(Expr(TurnIn, "internal static DateTime? ExpiryOf(WorldObject npc)"),
                @"LifespanEnd\(npc\?\.CreationTimestamp,\s*npc\?\.Lifespan\)\s*\?\?\s*LifespanEnd\(npc\?\.Generator\?\.CreationTimestamp,\s*npc\?\.Generator\?\.Lifespan\)",
                "own lifespan first, then the generator's");
    }
}
