using System;
using System.Linq;

using ACE.Server.Managers;
using ACE.Server.Network.Handlers;
using ACE.Server.Pins;
using ACE.Server.QuestTracker.Portals.Nav;
using ACE.Server.Tests.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.Nav
{
    [TestClass]
    public class NavSettingsTests
    {
        [TestMethod]
        public void Settings_are_registered_with_their_defaults()
        {
            Assert.IsTrue(DefaultPropertyManager.DefaultBooleanProperties["nav_route_enabled"].Item, "new settings default ON");
            Assert.IsTrue(DefaultPropertyManager.DefaultBooleanProperties["nav_personal_travel_enabled"].Item, "new settings default ON");
            Assert.IsTrue(DefaultPropertyManager.DefaultBooleanProperties["nav_dungeon_components_enabled"].Item, "new settings default ON");
            Assert.AreEqual(250L, DefaultPropertyManager.DefaultLongProperties["nav_walk_break_even_m"].Item, "recalls are fast: a nav longer than 250 m takes one");
            Assert.AreEqual(50L, DefaultPropertyManager.DefaultLongProperties["nav_portal_hop_m"].Item);

            Assert.AreEqual(NavCostModel.DefaultBreakEvenMetres, DefaultPropertyManager.DefaultLongProperties["nav_walk_break_even_m"].Item);
            Assert.AreEqual(NavCostModel.DefaultPortalHopMetres, DefaultPropertyManager.DefaultLongProperties["nav_portal_hop_m"].Item);
        }

        [TestMethod]
        public void Snapshot_and_metadata_files_carry_the_three_keys()
        {
            var defaults = PooledLootSourceText.Read("Source/config-defaults.tsv");
            StringAssert.Contains(defaults, "nav_route_enabled\tbool\ttrue\ttrue\t");
            StringAssert.Contains(defaults, "nav_personal_travel_enabled\tbool\ttrue\ttrue\t");
            StringAssert.Contains(defaults, "nav_dungeon_components_enabled\tbool\ttrue\ttrue\t");
            StringAssert.Contains(defaults, "nav_walk_break_even_m\tlong\t250\t1500\t2026-12-20-00-Nav-Recall-Break-Even-250.sql");
            StringAssert.Contains(defaults, "nav_portal_hop_m\tlong\t50\t150\t2026-12-20-00-Nav-Recall-Break-Even-250.sql");

            var metadata = PooledLootSourceText.Read("Source/ACE.Server/config-metadata.tsv");
            StringAssert.Contains(metadata, "nav_route_enabled\tserver\tWeb\tfork\tno");
            StringAssert.Contains(metadata, "nav_personal_travel_enabled\tserver\tWeb\tfork\tno");
            StringAssert.Contains(metadata, "nav_dungeon_components_enabled\tserver\tWeb\tfork\tno");
            StringAssert.Contains(metadata, "nav_walk_break_even_m\tserver\tWeb\tfork\tno");
            StringAssert.Contains(metadata, "nav_portal_hop_m\tserver\tWeb\tfork\tno");
        }

        [TestMethod]
        public void FromSettings_reads_the_seeded_values()
        {
            try
            {
                PropertyManager.ModifyLong("nav_walk_break_even_m", 2400);
                PropertyManager.ModifyLong("nav_portal_hop_m", 200);

                var model = NavCostModel.FromSettings();

                Assert.AreEqual(2400.0, model.BreakEvenMetres);
                Assert.AreEqual(200.0, model.PortalHopMetres);
                Assert.AreEqual(200.0 + (2400.0 - 400.0) * 14 / 14, model.RecallCost(14f), 1e-9);
            }
            finally
            {
                PropertyManager.ModifyLong("nav_walk_break_even_m", 250);
                PropertyManager.ModifyLong("nav_portal_hop_m", 50);
            }

            var restored = NavCostModel.FromSettings();
            Assert.AreEqual(250.0, restored.BreakEvenMetres);
            Assert.AreEqual(50.0, restored.PortalHopMetres);
        }

        [TestMethod]
        public void Snapshot_resolves_portal_drops_like_the_server()
        {
            var player = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_Nav.cs");
            StringAssert.Contains(player, "PropertyManager.GetBool(\"nav_personal_travel_enabled\").Item");
            StringAssert.Contains(player, "Portal.ResolvePortalDestination(portal, this, new Position(portal.Destination))");
            StringAssert.Contains(player, "Portal.ResolvePortalDestination(gem, this, new Position(gem.Destination))");
            StringAssert.Contains(player, "NavRecallAllowed(");
            StringAssert.Contains(player, "GetInventoryItemsOfTypeWeenieType(WeenieType.Gem)");
            Assert.IsFalse(player.Contains("CheckUseRequirements("), "CheckUseRequirements sends chat and stamps timestamps; a snapshot must not call it");
        }

        [TestMethod]
        public void Snapshot_order_caches_and_skill_read_are_pinned()
        {
            var player = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_Nav.cs");
            var body = player.Substring(player.IndexOf("NavPersonalOptions(bool personalTravel)", StringComparison.Ordinal));

            Assert.IsTrue(body.IndexOf("NavPersonalSource.DestinationGem", StringComparison.Ordinal) < body.IndexOf("NavPersonalSource.SendingSpell", StringComparison.Ordinal),
                "gems come before sending spells so the cap never drops a Destination gem");
            StringAssert.Contains(player, "GetCreatureSkill(Skill.ArcaneLore, false)?.Current ?? 0u");
            StringAssert.Contains(player, "PropertyInt.ClassAbilityTokenId");
            StringAssert.Contains(player, "PropertyString.PickupBoonKey");
            StringAssert.Contains(player, "internal static void ClearNavSpellCaches()");
            StringAssert.Contains(player, "sendingDropBySpell.Clear();");
            StringAssert.Contains(player, "spellAnimSecondsBy.Clear();");

            var dev = PooledLootSourceText.Read("Source/ACE.Server/Command/Handlers/DeveloperContentCommands.cs");
            StringAssert.Contains(dev, "WorldObject.ClearSpellCache();");
            Assert.IsTrue(dev.Replace("\r\n", "\n").Contains("WorldObject.ClearSpellCache();\n            Player.ClearNavSpellCaches();"), "ImportSQLSpell clears the nav spell caches");
        }

        [TestMethod]
        public void Player_reads_the_kill_switch_and_never_ticks_nav()
        {
            var player = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_Nav.cs");
            StringAssert.Contains(player, "PropertyManager.GetBool(\"nav_route_enabled\").Item");
            StringAssert.Contains(player, "NavCostModel.FromSettings");

            var tick = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_Tick.cs");
            StringAssert.Contains(tick, "PinTick(currentUnixTime);", "positive control: this is the tick");
            Assert.IsFalse(tick.Contains("Nav"), "the server does no per-tick work for a route");
        }

        [TestMethod]
        public void The_handler_passes_the_request_id_to_every_answer()
        {
            var handler = PooledLootSourceText.Read("Source/ACE.Server/Network/Handlers/DreamWeaveNavHandler.cs");
            StringAssert.Contains(handler, "var requestId = request.RequestId;");
            StringAssert.Contains(handler, "player.NavRefuseTooSoon(indicator, requestId)");
            StringAssert.Contains(handler, "player.NavFeedOn(requestId)");
            StringAssert.Contains(handler, "player.NavAskWeb(indicator, requestId)");
            StringAssert.Contains(handler, "player.NavStopRequest(indicator, requestId)");
            StringAssert.Contains(handler, "var guideId = request.GuideId;");
            StringAssert.Contains(handler, "player.NavAskGuide(guideId, requestId)");
        }

        // ---- the handler ----------------------------------------------------------------------------------------------------

        private static readonly byte[] Subscribe = Convert.FromHexString("0100000000000000");
        private static readonly byte[] StartQuest = Convert.FromHexString("0100000001000000");
        private static readonly byte[] Stop = Convert.FromHexString("0100000002000000");
        private const long T0 = 1_000_000_000;

        [TestMethod]
        public void Handler_accepts_the_three_golden_requests()
        {
            var sub = new WebSummaryRateGate();
            var req = new PinRequestGate();

            Assert.IsTrue(DreamWeaveNavHandler.TryAccept(Subscribe, sub, req, T0, out var a, out _));
            Assert.AreEqual(NavOp.Subscribe, a.Op);
            Assert.IsTrue(DreamWeaveNavHandler.TryAccept(StartQuest, sub, req, T0, out var b, out _));
            Assert.AreEqual(NavOp.Start, b.Op);
            Assert.AreEqual((byte)0, b.Indicator);
            Assert.IsTrue(DreamWeaveNavHandler.TryAccept(Stop, sub, req, T0, out var c, out _));
            Assert.AreEqual(NavOp.Stop, c.Op);
        }

        [TestMethod]
        public void Handler_ignores_garbage_without_spending_a_gate()
        {
            var sub = new WebSummaryRateGate();
            var req = new PinRequestGate();

            Assert.IsFalse(DreamWeaveNavHandler.TryAccept(new byte[] { 1, 0, 0, 0, 0 }, sub, req, T0, out _, out _), "short");
            Assert.IsFalse(DreamWeaveNavHandler.TryAccept(Convert.FromHexString("0000000000000000"), sub, req, T0, out _, out _), "version 0");
            Assert.IsFalse(DreamWeaveNavHandler.TryAccept(Convert.FromHexString("0100000004000000"), sub, req, T0, out _, out _), "op 4");
            Assert.IsFalse(DreamWeaveNavHandler.TryAccept(Convert.FromHexString("0100000001060000"), sub, req, T0, out _, out _), "indicator 6");

            Assert.IsTrue(sub.TryPass(T0), "the subscribe gate was never spent");
            for (var i = 0; i < PinRequestGate.Limit; i++)
                Assert.IsTrue(req.TryPass(T0), "the request gate was never spent");
        }

        [TestMethod]
        public void Handler_rate_gates_subscribe_to_one_per_2s_and_start_stop_to_eight()
        {
            var sub = new WebSummaryRateGate();
            var req = new PinRequestGate();

            Assert.IsTrue(DreamWeaveNavHandler.TryAccept(Subscribe, sub, req, T0, out _, out _));
            Assert.IsFalse(DreamWeaveNavHandler.TryAccept(Subscribe, sub, req, T0 + TimeSpan.FromMilliseconds(1999).Ticks, out _, out _));
            Assert.IsTrue(DreamWeaveNavHandler.TryAccept(Subscribe, sub, req, T0 + TimeSpan.FromSeconds(2).Ticks, out _, out _));

            var passed = 0;
            var owedAnAnswer = 0;

            for (var i = 0; i < 12; i++)
            {
                if (DreamWeaveNavHandler.TryAccept(Start(i % 6), sub, req, T0 + i, out var request, out var tooSoon))
                    passed++;
                else if (tooSoon && request.Indicator == i % 6)
                    owedAnAnswer++;
            }

            Assert.AreEqual(PinRequestGate.Limit, passed);
            Assert.AreEqual(12 - PinRequestGate.Limit, owedAnAnswer, "every Start over the limit is answered TooSoon, for its own indicator");

            Assert.IsFalse(DreamWeaveNavHandler.TryAccept(Subscribe, sub, req, T0 + TimeSpan.FromSeconds(2).Ticks + 1, out _, out var subscribeTooSoon));
            Assert.IsFalse(subscribeTooSoon, "a Subscribe over its limit is dropped: it is not a route request");
        }

        private static readonly byte[] StartGuide = Convert.FromHexString(NavRouteWireTests.GoldenReqStartGuideHex);

        [TestMethod]
        public void Handler_gates_a_StartGuide_with_the_gate_a_Start_spends()
        {
            var sub = new WebSummaryRateGate();
            var req = new PinRequestGate();

            for (var i = 0; i < PinRequestGate.Limit; i++)
            {
                Assert.IsTrue(DreamWeaveNavHandler.TryAccept(StartGuide, sub, req, T0 + i, out var accepted, out _), "request " + i);
                Assert.AreEqual(NavOp.StartGuide, accepted.Op);
                Assert.AreEqual("SampleHunt", accepted.GuideId);
            }

            Assert.IsFalse(DreamWeaveNavHandler.TryAccept(Start(1), sub, req, T0 + 20, out _, out var startTooSoon), "eight StartGuides leave no Start");
            Assert.IsTrue(startTooSoon);
            Assert.IsFalse(DreamWeaveNavHandler.TryAccept(StartGuide, sub, req, T0 + 21, out var over, out var guideTooSoon));
            Assert.IsTrue(guideTooSoon, "and one over the limit is owed an answer");
            Assert.AreEqual(NavRouteWire.GuideIndicator, over.Indicator);
            Assert.IsTrue(sub.TryPass(T0), "the subscribe gate was never spent");

            var spent = new PinRequestGate();
            for (var i = 0; i < PinRequestGate.Limit; i++)
                Assert.IsTrue(DreamWeaveNavHandler.TryAccept(Start(1), sub, spent, T0 + i, out _, out _));
            Assert.IsFalse(DreamWeaveNavHandler.TryAccept(StartGuide, sub, spent, T0 + 20, out _, out var afterStarts), "eight Starts leave no StartGuide");
            Assert.IsTrue(afterStarts);
        }

        [TestMethod]
        public void Handler_ignores_a_bad_StartGuide_without_spending_a_gate()
        {
            var sub = new WebSummaryRateGate();
            var req = new PinRequestGate();

            Assert.IsFalse(DreamWeaveNavHandler.TryAccept(Convert.FromHexString("0100000003063412"), sub, req, T0, out _, out var tooSoon), "no id");
            Assert.IsFalse(tooSoon);

            for (var i = 0; i < PinRequestGate.Limit; i++)
                Assert.IsTrue(req.TryPass(T0), "the request gate was never spent");
        }

        [TestMethod]
        [DataRow(NavOp.StartGuide, false, true, NavHandling.TooSoon, DisplayName = "a StartGuide over the limit is still answered")]
        [DataRow(NavOp.StartGuide, true, false, NavHandling.StartGuide)]
        [DataRow(NavOp.StartGuide, false, false, NavHandling.Drop, DisplayName = "a StartGuide that did not parse is dropped")]
        [DataRow(NavOp.Start, false, true, NavHandling.TooSoon, DisplayName = "a Start over the limit is still answered")]
        [DataRow(NavOp.Stop, false, true, NavHandling.Stop, DisplayName = "a Stop over the limit is answered like any Stop")]
        [DataRow(NavOp.Subscribe, false, false, NavHandling.Drop, DisplayName = "a Subscribe over its limit is dropped")]
        [DataRow(NavOp.Start, false, false, NavHandling.Drop, DisplayName = "an unparsed request is dropped")]
        [DataRow(NavOp.Subscribe, true, false, NavHandling.Subscribe)]
        [DataRow(NavOp.Start, true, false, NavHandling.Start)]
        [DataRow(NavOp.Stop, true, false, NavHandling.Stop)]
        public void Handler_chooses_what_to_do_with_a_judged_request(NavOp op, bool accepted, bool tooSoon, NavHandling expected) =>
            Assert.AreEqual(expected, DreamWeaveNavHandler.Choose(op, accepted, tooSoon));

        [TestMethod]
        public void Handler_hands_every_judged_request_to_that_choice()
        {
            var source = PooledLootSourceText.Read("Source/ACE.Server/Network/Handlers/DreamWeaveNavHandler.cs");

            // nothing may sit between the judgement and the choice (an early return on !accepted would leave a request unanswered)
            StringAssert.Matches(source, new System.Text.RegularExpressions.Regex(
                @"out var tooSoon\);\s*var indicator = request\.Indicator;\s*var requestId = request\.RequestId;\s*switch \(Choose\(request\.Op, accepted, tooSoon\)\)"));
        }

        private static byte[] Start(int indicator) => Convert.FromHexString("01000000" + "01" + indicator.ToString("X2") + "0000");

        [TestMethod]
        public void Handler_is_registered_for_the_nav_opcode()
        {
            var source = PooledLootSourceText.Read("Source/ACE.Server/Network/Handlers/DreamWeaveNavHandler.cs");
            StringAssert.Contains(source, "[GameMessage(GameMessageOpcode.NavRequest, SessionState.WorldConnected)]");
            StringAssert.Contains(source, "player.EnqueueAction(");
        }
    }
}
