using System.Linq;
using System.Text.RegularExpressions;

using ACE.Server.DriftTiers;
using ACE.Server.Tests.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>
    /// GiveFiber's level rule, plus source pins on the WP6 wiring this harness cannot run (the emote dispatch, the Fiber stamp, the live
    /// escrow, the login hook, the manager's escrow calls). Each pin reads comment-stripped code and checks one call site.
    /// </summary>
    [TestClass]
    public class DriftTierRewardWiringPinTests
    {
        private static string Body(string path, string signature)
            => PooledLootSourceText.MethodBody(PooledLootSourceText.Read(path), signature);

        private static string Expr(string path, string signature)
            => PooledLootSourceText.ExpressionBody(PooledLootSourceText.Read(path), signature);

        private static void Has(string body, string pattern, string what)
            => Assert.IsTrue(Regex.IsMatch(body, pattern), what);

        private const string Rewards = "Source/ACE.Server/DriftTiers/DriftTierRewards.cs";
        private const string Manager = "Source/ACE.Server/DriftTiers/DriftTierManager.cs";
        private const string Refund = "Source/ACE.Server/DriftTiers/DriftTierRefund.cs";

        [TestMethod]
        public void FiberLevel_IsThePlayersCurrentLevel_NeverBelowOne()
        {
            Assert.AreEqual(275, DriftTierRewards.FiberLevel(275));
            Assert.AreEqual(1, DriftTierRewards.FiberLevel(1));
            Assert.AreEqual(512, DriftTierRewards.FiberLevel(512));
            Assert.AreEqual(1, DriftTierRewards.FiberLevel(null));
            Assert.AreEqual(1, DriftTierRewards.FiberLevel(0));
            Assert.AreEqual(1, DriftTierRewards.FiberLevel(-5));
        }

        [TestMethod]
        public void GiveFiber_StampsTheFiberAtFiberLevelOfThePlayer_AndGivesLikeGive()
        {
            var body = Body(Rewards, "public static void GiveFiber(WorldObject emoter, Player player)");
            Has(body, @"WorldObjectFactory\.CreateNewWorldObject\(KnotItems\.FiberWcid\)", "creates the Knots Fiber wcid");
            Has(body, @"var\s+level\s*=\s*FiberLevel\(player\.Level\)\s*;", "level is the player's current level");
            Has(body, @"KnotDrops\.StampFiber\(fiber,\s*level\)", "stamped through the shared Fiber stamp");
            Has(body, @"player\.PvpTemplateBlocked\(PvpTemplateAction\.ReceiveGive,\s*fiber\)", "the PvP template gate EmoteType.Give applies");
            Has(body, @"player\.TryCreateInInventoryWithNetworking\(fiber\)", "the normal pack add first");
            Has(body, @"player\.TryCreateInInventoryWithNetworking\(fiber,\s*out\s+_,\s*burdenCheck:\s*false\)", "then the pack without the burden check");
            Has(body, @"Creature\.DropLootInWorld\(new\[\]\s*\{\s*fiber\s*\},\s*player\.Location,\s*player\.Guid\)", "then the player's feet");
            Has(body, @"case\s+DriftFiberDelivery\.Ground\s*:\s*player\.Session\?\.Network\.EnqueueSend\(new\s+GameMessageSystemChat\(string\.Format\(GroundText", "a ground delivery is told");
        }

        [TestMethod]
        public void DeliverFiber_BurdenRefusal_StillEndsInThePack()
        {
            var calls = new System.Collections.Generic.List<string>();

            var outcome = DriftTierRewards.Deliver(() => null, () => { calls.Add("pack"); return false; }, () => { calls.Add("nobur"); return true; }, () => { calls.Add("ground"); return true; });

            Assert.AreEqual(DriftFiberDelivery.Pack, outcome, "a 3x-burden refusal is retried without the burden check");
            CollectionAssert.AreEqual(new[] { "pack", "nobur" }, calls);
        }

        [TestMethod]
        public void DeliverFiber_NoPackRoomAtAll_EndsAtTheFeet()
        {
            Assert.AreEqual(DriftFiberDelivery.Ground, DriftTierRewards.Deliver(() => null, () => false, () => false, () => true));
            Assert.AreEqual(DriftFiberDelivery.Lost, DriftTierRewards.Deliver(() => null, () => false, () => false, () => false));
            Assert.AreEqual(DriftFiberDelivery.Pack, DriftTierRewards.Deliver(() => null, () => true, () => throw new System.InvalidOperationException("not reached"), () => throw new System.InvalidOperationException("not reached")));
        }

        [TestMethod]
        public void DeliverFiber_TemplateRefusal_GivesNothing()
        {
            var tried = false;
            Assert.AreEqual(DriftFiberDelivery.Refused, DriftTierRewards.Deliver(() => "templated", () => tried = true, () => tried = true, () => tried = true));
            Assert.IsFalse(tried, "a templated player gets nothing, as with EmoteType.Give");

            var text = string.Format(DriftTierRewards.GroundText, "Captain Tulmada", "Fiber (Level 275)");
            Assert.IsTrue(text.Length <= 255 && text.All(c => c < 128), text);
        }

        [TestMethod]
        public void EmoteManager_DispatchesGiveFiber()
        {
            var src = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Managers/EmoteManager.cs");
            Has(src, @"case\s+EmoteType\.GiveFiber\s*:\s*if\s*\(player\s*!=\s*null\)\s*ACE\.Server\.DriftTiers\.DriftTierRewards\.GiveFiber\(WorldObject,\s*player\)\s*;\s*break\s*;",
                "EmoteType.GiveFiber runs DriftTierRewards.GiveFiber for the target player");
        }

        [TestMethod]
        public void EmoteManager_DispatchesAwardDecayingLevelXP_WithMinPercentMax64()
        {
            // The runtime path: the emote's Min (anchor), Percent (growth) and Max64 (cap) are what reach the grant. No harness here runs
            // an emote against a Player, so this pins the call site, as EmoteManager_DispatchesGiveFiber does.
            var src = Body("Source/ACE.Server/WorldObjects/Managers/EmoteManager.cs", "public float ExecuteEmote(");
            Has(src, @"case\s+EmoteType\.AwardDecayingLevelXP\s*:\s*if\s*\(player\s*!=\s*null\)\s*player\.GrantDecayingLevelXp\(emote\.Min\s*\?\?\s*0,\s*emote\.Percent\s*\?\?\s*0,\s*emote\.Max64\s*\?\?\s*0,\s*emote\.MaxDbl\s*\?\?\s*0\)\s*;\s*break\s*;",
                "EmoteType.AwardDecayingLevelXP passes Min, Percent, Max64 and MaxDbl (the luminance opt-in) to Player.GrantDecayingLevelXp");

            var grant = Body("Source/ACE.Server/WorldObjects/Player_Xp.cs", "public long GrantDecayingLevelXp(int anchorLevel, double growth, long max, double luminanceFraction = 0, double fraction = 1.0)");
            Has(grant, @"EnlightenmentXpCurve\.ProratedDecayingLevelXp\(EnlightenmentXpCurve\.ExtendedTotals,\s*Level\.Value,\s*anchorLevel,\s*growth,\s*max,\s*fraction\)", "the grant reads the extended chart at the player's level");
            Has(grant, @"EarnXPGranted\(a,\s*XpType\.Quest,\s*ShareType\.Allegiance\)", "paid as quest XP with allegiance sharing, like GrantLevelProportionalXp");
        }

        [TestMethod]
        public void AwardDecayingLevelXP_IsAnAward_At9007()
        {
            Assert.IsTrue(ACE.Server.QuestStatus.QuestStatusEvaluator.IsAward(ACE.Entity.Enum.EmoteType.AwardDecayingLevelXP));
            Assert.AreEqual(9007, (int)ACE.Entity.Enum.EmoteType.AwardDecayingLevelXP);
        }

        [TestMethod]
        public void GiveFiber_IsAnAward_ForQuestIndicators()
        {
            Assert.IsTrue(ACE.Server.QuestStatus.QuestStatusEvaluator.IsAward(ACE.Entity.Enum.EmoteType.GiveFiber));
            Assert.AreEqual(9005, (int)ACE.Entity.Enum.EmoteType.GiveFiber);
        }

        [TestMethod]
        public void LiveEnvironment_UsesTheLiveEscrow()
            => Has(Expr(Manager, "public static DriftTierEnvironment LiveEnvironment()"), @"Refund\s*=\s*DriftTierRefund\.Live\s*,", "the live manager refunds through DriftTierRefund");

        [TestMethod]
        public void Manager_NoteTomesTaken_StampsPendingInsideTheLock()
        {
            var body = Body(Manager, "public bool NoteTomesTaken(string tierId, long runId, IReadOnlyList<uint> taken)");
            Has(body, @"lock\s*\(slot\.Sync\)\s*\{[\s\S]*env\.Refund\.OnTomesTaken\(run\.Tier,\s*run\.Starter\)[\s\S]*return\s+true\s*;\s*\}", "OnTomesTaken runs inside the slot lock");
        }

        [TestMethod]
        public void Manager_End_SettlesEveryNonAbort()
        {
            var body = Body(Manager, "public bool End(string tierId, DriftTierEndReason reason, string why = null, long? runId = null)");
            Has(body, @"if\s*\(reason\s*==\s*DriftTierEndReason\.Abort\)\s*Call\(\(\)\s*=>\s*env\.Refund\.Refund\([^;]*;\s*else\s*Call\(\(\)\s*=>\s*env\.Refund\.OnSettled\(ended\.Tier,\s*ended\.Starter,\s*reason\)", "Abort refunds, anything else settles");
        }

        [TestMethod]
        public void Login_RunsTheEscrowPass()
            => Has(PooledLootSourceText.Read("Source/ACE.Server/Managers/WorldManager.cs"), @"ACE\.Server\.DriftTiers\.DriftTierRefund\.ScheduleOnLogin\(session\.Player\)\s*;", "PlayerEnterWorld schedules the login refund pass");

        [TestMethod]
        public void LoginPass_AppliesTheLiveStoreToTheLivePlayer()
            => Has(Body(Refund, "public static void ScheduleOnLogin(Player player)"), @"escrow\.ApplyAtLogin\(manager\.Store,\s*LivePlayer\(player\)\)", "the login pass settles every loaded tier for this player");

        [TestMethod]
        public void LiveOnline_TreatsLogoutAndShutdownAsOffline()
            => Has(Body(Refund, "private static DriftRefundPlayer LiveOnline(uint characterId)"), @"player\s*==\s*null\s*\|\|\s*player\.IsLoggingOut\s*\|\|\s*ServerManager\.ShutdownInProgress", "no write to a character whose queue may never run");

        [TestMethod]
        public void DurableSettle_WritesTheOfflineRecord_ThenTheLoadedPlayer()
        {
            var body = Body(Refund, "private static bool LiveMarkSettledDurable(uint characterId, string tierId)");
            Has(body, @"var\s+offline\s*=\s*PlayerManager\.GetOfflinePlayer\(characterId\)[\s\S]*offline\.SetProperty\(PropertyString\.DriftTierSettled,[\s\S]*offline\.SaveBiotaToDatabase\(\)", "the stored record, as GrantArenaBloodOffline does");
            Has(body, @"var\s+online\s*=\s*PlayerManager\.GetOnlinePlayer\(characterId\)[\s\S]*online\.SetProperty\(PropertyString\.DriftTierSettled,[\s\S]*online\.SaveBiotaToDatabase\(\)", "a still-loaded player (logging out or shutdown)");
            Assert.AreEqual(9038, (int)ACE.Entity.Enum.Properties.PropertyString.DriftTierSettled);
        }

        [TestMethod]
        public void LivePlayer_ReadsAndWritesTheSettledMarker()
        {
            var body = Expr(Refund, "internal static DriftRefundPlayer LivePlayer(Player player)");
            Has(body, @"SettledMarker\s*=\s*\(\)\s*=>\s*player\.GetProperty\(PropertyString\.DriftTierSettled\)", "reads the marker");
            Has(body, @"player\.RemoveProperty\(PropertyString\.DriftTierSettled\)", "clears the marker");
        }

        [TestMethod]
        public void LivePlayer_PackSkipsTheBurdenCheck_GroundUsesDropLootInWorld()
        {
            Has(Body(Refund, "private static bool MakeInPack(Player player, uint wcid)"), @"TryCreateInInventoryWithNetworking\(item,\s*out\s+_,\s*burdenCheck:\s*false\)", "pack without a burden check");
            Has(Body(Refund, "private static bool MakeAtFeet(Player player, uint wcid)"), @"Creature\.DropLootInWorld\(new\[\]\s*\{\s*item\s*\},\s*player\.Location,\s*player\.Guid\)", "ground at the player's feet");
        }
    }
}
