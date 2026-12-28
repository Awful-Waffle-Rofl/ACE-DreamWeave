using System;
using System.Buffers.Binary;

using ACE.Entity;
using ACE.Server.Managers;
using ACE.Server.Network.Handlers;
using ACE.Server.Pins;
using ACE.Server.Tests.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.Pins
{
    /// <summary>World Pins C2S handling: the request gate, the subscribe rules, and source-scan pins on the player and quest wiring.</summary>
    [TestClass]
    public class PinsHandlerTests
    {
        private static readonly long T0 = new DateTime(2026, 12, 4, 0, 0, 0, DateTimeKind.Utc).Ticks;

        private static byte[] Version(uint v)
        {
            var b = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(b, v);
            return b;
        }

        [TestMethod]
        public void RequestGate_DropsBurstPastLimit()
        {
            var gate = new PinRequestGate();
            var passed = 0;

            for (var i = 0; i < 9; i++)
                if (gate.TryPass(T0 + TimeSpan.FromMilliseconds(i * 100).Ticks))
                    passed++;

            Assert.AreEqual(8, passed, "9 requests inside 1 s: 8 pass");
        }

        [TestMethod]
        public void RequestGate_IsARollingWindow()
        {
            var gate = new PinRequestGate();

            for (var i = 0; i < 8; i++)
                Assert.IsTrue(gate.TryPass(T0));

            Assert.IsFalse(gate.TryPass(T0 + TimeSpan.FromMilliseconds(1999).Ticks));
            Assert.IsTrue(gate.TryPass(T0 + TimeSpan.FromSeconds(2).Ticks), "the window has rolled past the first eight");
            Assert.IsTrue(new PinRequestGate().TryPass(T0), "another session has its own gate");
        }

        [TestMethod]
        public void Subscribe_Version0_IsIgnored_AndDoesNotSpendTheRateGate()
        {
            var gate = new WebSummaryRateGate();

            Assert.IsFalse(DreamWeavePinsHandler.TryAcceptSubscribe(Version(0), gate, T0, out _));
            Assert.IsTrue(DreamWeavePinsHandler.TryAcceptSubscribe(Version(1), gate, T0, out var v));
            Assert.AreEqual(1u, v);
        }

        [TestMethod]
        public void Subscribe_ShortPayload_IsIgnored_StoredVersionIsMinOfRequestedAndOne()
        {
            var gate = new WebSummaryRateGate();

            Assert.IsFalse(DreamWeavePinsHandler.TryAcceptSubscribe(new byte[] { 1, 0, 0 }, gate, T0, out _));
            Assert.IsTrue(DreamWeavePinsHandler.TryAcceptSubscribe(Version(9), gate, T0, out var v));
            Assert.AreEqual(1u, v);
            Assert.IsFalse(DreamWeavePinsHandler.TryAcceptSubscribe(Version(1), gate, T0 + 1, out _), "one Subscribe per 2 s per session");
        }

        [TestMethod]
        public void ReadPayload_WorksForBothClientMessageConstructors()
        {
            var msg = new byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(msg, 0x44570009u);
            Version(1).CopyTo(msg, 4);

            var fromBytes = new ACE.Server.Network.ClientMessage(msg);
            CollectionAssert.AreEqual(Version(1), DreamWeavePinsHandler.ReadPayload(fromBytes));

            var fromStream = new ACE.Server.Network.ClientMessage(new System.IO.MemoryStream(msg));
            CollectionAssert.AreEqual(Version(1), DreamWeavePinsHandler.ReadPayload(fromStream));
        }

        [TestMethod]
        public void Handlers_AreWorldConnected_ReadNoBuffer_AndHandOffToThePlayerQueue()
        {
            var raw = PooledLootSourceText.ReadRaw("Source/ACE.Server/Network/Handlers/DreamWeavePinsHandler.cs");
            StringAssert.Contains(raw, "[GameMessage(GameMessageOpcode.PinSubscribe, SessionState.WorldConnected)]");
            StringAssert.Contains(raw, "[GameMessage(GameMessageOpcode.PinRequest, SessionState.WorldConnected)]");

            var code = PooledLootSourceText.Read("Source/ACE.Server/Network/Handlers/DreamWeavePinsHandler.cs");
            Assert.IsFalse(code.Contains("GetBuffer"), "GetBuffer throws on new ClientMessage(byte[])");

            var request = PooledLootSourceText.MethodBody(code, "public static void PinRequest(");
            StringAssert.Contains(request, "EnqueueAction");
            StringAssert.Contains(request, "RequestPin");
            Assert.IsFalse(request.Contains("player.Pins"), "the PinBook is only touched on the player's own queue");
        }

        [TestMethod]
        public void PlayerFile_ReadsKillSwitch()
        {
            var file = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_Pins.cs");
            StringAssert.Contains(file, "PropertyManager.GetBool(\"world_pins_enabled\").Item");

            var request = PooledLootSourceText.MethodBody(file, "public PinResult RequestPin(");
            StringAssert.Contains(request, "world_pins_enabled", "/pin and the web request both refuse while the switch is off");
        }

        [TestMethod]
        public void RequestPin_EverySetCasePassesTheRequestSlot_AndTargetChecksThePinsOwnPosition()
        {
            var request = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_Pins.cs"), "public PinResult RequestPin(");

            StringAssert.Contains(request, "SetPlayerPin(Location, body.Slot, body.Label)");
            StringAssert.Contains(request, "SetPlayerPin(wo.Location, body.Slot,", "SetTarget places the pin at the object, so the dungeon rule reads the object's cell, not the player's");
            StringAssert.Contains(request, "SetPlayerPin(at, body.Slot, body.Label)");
        }

        [TestMethod]
        public void PlayerFile_PlayerPinsAreCreatedWithTheTenMetreArrivalRadius()
        {
            var file = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_Pins.cs");
            StringAssert.Contains(file, "DefaultPlayerPinRadius = 10f");

            var set = PooledLootSourceText.MethodBody(file, "private PinResult SetPlayerPin(");
            StringAssert.Contains(set, "DefaultPlayerPinRadius", "every player pin is built with the 10 m radius");
            StringAssert.Contains(set, "PinSource.Player");
        }

        [TestMethod]
        public void PlayerFile_SubscribeAndTick_CallTheFeed()
        {
            var file = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_Pins.cs");

            StringAssert.Contains(PooledLootSourceText.MethodBody(file, "public void SubscribePins("), ".Subscribe()");

            var tick = PooledLootSourceText.MethodBody(file, "private void PinTick(");
            StringAssert.Contains(tick, "feed.Flush(");
            StringAssert.Contains(tick, "nextPinCheckTime");
            StringAssert.Contains(tick, "PinArrivalCheck();");
        }

        [TestMethod]
        public void DisabledMessage_IsExactlyPinsAreTurnedOff()
        {
            Assert.AreEqual("Pins are turned off.", ACE.Server.WorldObjects.Player.PinsDisabledMessage);
        }

        [TestMethod]
        public void BuildMapPosition_CarriesThePlayersInstance_SoTheRealmIsThePlayersRealm()
        {
            var realm1 = Position.InstanceIDFromVars(1, 0, false);
            var pos = ACE.Server.WorldObjects.Player.BuildMapPosition(10f, -20f, realm1);

            Assert.IsNotNull(pos);
            Assert.AreEqual(realm1, pos.Instance);
            Assert.AreEqual((ushort)1, pos.RealmID);

            Assert.AreEqual((ushort)0, ACE.Server.WorldObjects.Player.BuildMapPosition(10f, -20f, 0).RealmID);
            Assert.IsNull(ACE.Server.WorldObjects.Player.BuildMapPosition(101.95f, 0f, realm1), "off the map");
        }

        [TestMethod]
        public void PinTargetVisible_RefusesAnUnknownObjectAndAVisibilityObjectWithoutAdminvision()
        {
            Assert.IsFalse(ACE.Server.WorldObjects.Player.PinTargetVisible(false, false, false), "not known");
            Assert.IsFalse(ACE.Server.WorldObjects.Player.PinTargetVisible(false, false, true), "not known, even with adminvision");
            Assert.IsTrue(ACE.Server.WorldObjects.Player.PinTargetVisible(true, false, false));
            Assert.IsFalse(ACE.Server.WorldObjects.Player.PinTargetVisible(true, true, false), "a Visibility object the client was never shown");
            Assert.IsTrue(ACE.Server.WorldObjects.Player.PinTargetVisible(true, true, true));
        }

        [TestMethod]
        public void SetMap_UsesThePlayersInstanceAndRefusesWithoutALocation()
        {
            var request = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_Pins.cs"), "public PinResult RequestPin(");
            StringAssert.Contains(request, "TryMapPosition(body.NorthSouth, body.EastWest, Location.Instance, out var at)");
        }

        [TestMethod]
        public void PlayerTick_FlushesPinsAfterTheQuestStatusFlush()
        {
            var tick = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_Tick.cs");
            var quest = tick.IndexOf("QuestStatus?.Flush();", StringComparison.Ordinal);
            var pins = tick.IndexOf("PinTick(currentUnixTime);", StringComparison.Ordinal);

            Assert.IsTrue(quest >= 0 && pins > quest, "PinTick runs after QuestStatus?.Flush()");
        }

        [TestMethod]
        public void QuestManager_EraseAndEraseAll_ClearQuestPins()
        {
            var source = PooledLootSourceText.Read("Source/ACE.Server/Managers/QuestManager.cs");

            StringAssert.Contains(PooledLootSourceText.MethodBody(source, "public void Erase(string questFormat)"), "player.ClearQuestPins(questName);");
            StringAssert.Contains(PooledLootSourceText.MethodBody(source, "public void EraseAll()"), "player.ClearQuestPins(null);");
        }

        private static PinRecord PinAt(uint cell, float x, float y, float z, ushort realm = 1) =>
            new PinRecord(PinSource.Player, "", cell, x, y, z, realm, "p", "", 100, false, 10f);

        [TestMethod]
        public void PinDistance_SameLandblockAndAcrossLandblocks()
        {
            var pin = PinAt(0xA9B40022, 100f, 50f, 20f);

            Assert.AreEqual(5f, ACE.Server.WorldObjects.Player.PinDistance(pin, 0xA9B40033, 103f, 54f, 20f, 1).Value, 0.001f);
            // one landblock east (cell high byte + 1): +192 m on x.
            Assert.AreEqual(192f, ACE.Server.WorldObjects.Player.PinDistance(pin, 0xAAB40033, 100f, 50f, 20f, 1).Value, 0.001f);
        }

        [TestMethod]
        public void PinDistance_IsNullForAnotherRealmOrAnotherLandblockIndoors()
        {
            var outdoor = PinAt(0xA9B40022, 100f, 50f, 20f);
            var indoor = PinAt(0x01AB0105, 12f, -3.5f, 6f);

            Assert.IsNull(ACE.Server.WorldObjects.Player.PinDistance(outdoor, 0xA9B40022, 100f, 50f, 20f, 2), "another realm");
            Assert.IsNull(ACE.Server.WorldObjects.Player.PinDistance(indoor, 0xA9B40022, 12f, -3.5f, 6f, 1), "indoor pin, player in another landblock");
            Assert.IsNull(ACE.Server.WorldObjects.Player.PinDistance(outdoor, 0x01AB0105, 100f, 50f, 20f, 1), "player indoors elsewhere");
            Assert.AreEqual(0f, ACE.Server.WorldObjects.Player.PinDistance(indoor, 0x01AB0106, 12f, -3.5f, 6f, 1).Value, 0.001f, "same dungeon landblock");
        }

        [TestMethod]
        public void MapCoords_RefusePastTheLimitOrNonFinite()
        {
            Assert.IsTrue(ACE.Server.WorldObjects.Player.MapCoordsInRange(101.9f, -101.9f));
            Assert.IsFalse(ACE.Server.WorldObjects.Player.MapCoordsInRange(101.91f, 0f));
            Assert.IsFalse(ACE.Server.WorldObjects.Player.MapCoordsInRange(0f, -102f));
            Assert.IsFalse(ACE.Server.WorldObjects.Player.MapCoordsInRange(float.NaN, 0f));
            Assert.IsFalse(ACE.Server.WorldObjects.Player.MapCoordsInRange(0f, float.PositiveInfinity));
        }

        [TestMethod]
        public void HandlePin_ConfirmsOnTheCommandPathOnly()
        {
            var handle = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/Command/Handlers/PinCommands.cs"), "public static void HandlePin(");
            StringAssert.Contains(handle, "PinText.Confirm(");

            var request = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_Pins.cs"), "public PinResult RequestPin(");
            Assert.IsFalse(request.Contains("Confirm"), "web requests are not confirmed in chat");
        }

        [TestMethod]
        public void NoOwnPinsMessage_IsExact_AndClearAllWithNoneUsesIt()
        {
            Assert.AreEqual("You have no pins of your own to clear.", ACE.Server.WorldObjects.Player.NoOwnPinsMessage);

            var request = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_Pins.cs"), "public PinResult RequestPin(");
            StringAssert.Contains(request, "NoOwnPinsMessage");
        }

        [TestMethod]
        public void PlaceOnTerrain_AdjustsOnlyAnAlreadyLoadedLandblock()
        {
            var adjusted = 0;
            LandblockId asked = default;
            uint askedInstance = 0;

            var loaded = new Position(new System.Numerics.Vector2(0f, 0f)) { Instance = 5 };
            ACE.Server.WorldObjects.Player.PlaceOnTerrain(loaded, 5, (id, inst) => { asked = id; askedInstance = inst; return true; }, p => { adjusted++; p.PositionZ = 12f; }, (_, _) => 99f);

            Assert.AreEqual(1, adjusted);
            Assert.AreEqual(12f, loaded.PositionZ);
            Assert.AreEqual(5u, askedInstance);
            Assert.AreEqual(0xFFFFu, asked.Raw & 0xFFFF, "asks about the whole landblock");

            var cold = new Position(new System.Numerics.Vector2(0f, 0f));
            ACE.Server.WorldObjects.Player.PlaceOnTerrain(cold, 0, (_, _) => false, p => adjusted++, (_, _) => 99f);
            Assert.AreEqual(1, adjusted, "an unloaded landblock is never adjusted (that would load it)");
            Assert.AreEqual(99f, cold.PositionZ, "Z comes from the dat");

            var noHeight = new Position(new System.Numerics.Vector2(0f, 0f)) { PositionZ = 7f };
            ACE.Server.WorldObjects.Player.PlaceOnTerrain(noHeight, 0, (_, _) => false, p => adjusted++, (_, _) => null);
            Assert.AreEqual(0f, noHeight.PositionZ, "no dat height: 0");
        }

        [TestMethod]
        public void TryMapPosition_ChecksIsLoadedBeforeAnyAdjustMapCoords()
        {
            var code = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_Pins.cs");

            var place = PooledLootSourceText.MethodBody(code, "internal static void PlaceOnTerrain(");
            var loaded = place.IndexOf("isLoaded(", StringComparison.Ordinal);
            var adjust = place.IndexOf("adjust(", StringComparison.Ordinal);
            Assert.IsTrue(loaded >= 0 && adjust > loaded, "IsLoaded is asked before the adjust call");

            var map = PooledLootSourceText.MethodBody(code, "private static bool TryMapPosition(");
            StringAssert.Contains(map, "PlaceOnTerrain(position, instance, LandblockManager.IsLoaded");
            Assert.AreEqual(1, System.Text.RegularExpressions.Regex.Matches(code, @"\bAdjustMapCoords\(").Count, "the only AdjustMapCoords call is the guarded delegate");
        }

        [TestMethod]
        public void WorldPinsEnabled_DefaultsTrue()
        {
            Assert.IsTrue(DefaultPropertyManager.DefaultBooleanProperties["world_pins_enabled"].Item);
        }

        [TestMethod]
        public void PlayerFile_FindPinTarget_AppliesTheVisibilityGate()
        {
            var file = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_Pins.cs");
            StringAssert.Contains(PooledLootSourceText.MethodBody(file, "private WorldObject FindPinTarget("), "PinTargetVisible(");
        }

        [TestMethod]
        public void PinCommand_HandsOffToThePlayerQueue_AndSharesTheKillSwitchText()
        {
            var raw = PooledLootSourceText.ReadRaw("Source/ACE.Server/Command/Handlers/PinCommands.cs");
            StringAssert.Contains(raw, "[CommandHandler(\"pin\", AccessLevel.Player, CommandHandlerFlag.RequiresWorld, 0,");

            var code = PooledLootSourceText.Read("Source/ACE.Server/Command/Handlers/PinCommands.cs");
            var handler = PooledLootSourceText.MethodBody(code, "public static void HandlePin(");
            StringAssert.Contains(handler, "EnqueueAction");
            StringAssert.Contains(handler, "ListPins");
            StringAssert.Contains(handler, "RequestPin");
            Assert.IsFalse(handler.Contains(".Pins"), "the PinBook is only touched on the player's own queue");

            var file = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_Pins.cs");
            var list = PooledLootSourceText.MethodBody(file, "public void ListPins(");
            StringAssert.Contains(list, "world_pins_enabled");
            StringAssert.Contains(list, "PinsDisabledMessage");
            StringAssert.Contains(list, "lock (pinSync)");
        }
    }
}
