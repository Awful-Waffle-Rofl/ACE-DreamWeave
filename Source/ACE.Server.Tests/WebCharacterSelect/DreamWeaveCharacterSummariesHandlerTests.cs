using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

using ACE.Entity.Enum.Properties;
using ACE.Server.Entity;
using ACE.Server.Managers;
using ACE.Server.Network;
using ACE.Server.Network.Enum;
using ACE.Server.Network.GameMessages;
using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.Network.Handlers;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WebCharacterSelect;
using ACE.Server.WorldEvents;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.WebCharacterSelect
{
    [TestClass]
    public class DreamWeaveCharacterSummariesHandlerTests
    {
        private const uint MyAccount = 7;
        private const uint OtherAccount = 8;

        private static WebSummaryFakePlayer Char(uint guid, string name, uint? account, int level = 10)
        {
            var p = new WebSummaryFakePlayer(guid, name, account);
            p.Ints[PropertyInt.Level] = level;
            return p;
        }

        private static List<uint> Guids(string json)
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.GetProperty("characters").EnumerateArray().Select(c => c.GetProperty("guid").GetUInt32()).ToList();
        }

        private static string Build(IReadOnlyList<uint> sessionIds, IEnumerable<IPlayer> players, bool enabled = true) =>
            DreamWeaveCharacterSummariesHandler.BuildResponseJson(enabled, MyAccount, sessionIds, () => players, CharacterSummaryBuilderTests.Now,
                () => CharacterSummaryBuilderTests.BonusOn, () => Array.Empty<WorldEventTown>());

        [TestMethod]
        public void AnotherAccountsCharacter_NeverAppears_EvenWhenItsGuidIsInTheSessionList()
        {
            var mineA = Char(0x50000001, "Mine A", MyAccount);
            var mineB = Char(0x50000002, "Mine B", MyAccount);
            var foreign = Char(0x50000009, "Not Yours", OtherAccount);

            var json = Build(new uint[] { 0x50000001, 0x50000009, 0x50000002 }, new IPlayer[] { mineA, foreign, mineB });

            CollectionAssert.AreEqual(new uint[] { 0x50000001, 0x50000002 }, Guids(json));
            Assert.IsFalse(json.Contains("Not Yours"), json);
        }

        [TestMethod]
        public void OnlyCharactersInBothTheSessionListAndTheSnapshot_InSessionListOrder()
        {
            var a = Char(0x50000001, "A", MyAccount);
            var b = Char(0x50000002, "B", MyAccount);
            var notInSession = Char(0x50000003, "C", MyAccount);

            // 0x50000004 is in the session list but nowhere in the account snapshot (another account's guid, say).
            var json = Build(new uint[] { 0x50000002, 0x50000004, 0x50000001, 0x50000002 }, new IPlayer[] { a, b, notInSession });

            CollectionAssert.AreEqual(new uint[] { 0x50000002, 0x50000001 }, Guids(json), "intersection, character-list order, no duplicates");
        }

        [TestMethod]
        public void SelectCharacters_ToleratesNullsAndEmptyInputs()
        {
            Assert.AreEqual(0, DreamWeaveCharacterSummariesHandler.SelectCharacters(MyAccount, null, new IPlayer[] { Char(1, "a", MyAccount) }).Count);
            Assert.AreEqual(0, DreamWeaveCharacterSummariesHandler.SelectCharacters(MyAccount, new uint[] { 1 }, null).Count);
            Assert.AreEqual(1, DreamWeaveCharacterSummariesHandler.SelectCharacters(MyAccount, new uint[] { 1 }, new IPlayer[] { null, Char(1, "a", null) }).Count,
                "an unknown account (null) is still bounded by the session list");
        }

        [TestMethod]
        public void Disabled_AnswersTheDisabledLiteral_AndReadsNoSource()
        {
            var json = DreamWeaveCharacterSummariesHandler.BuildResponseJson(false, MyAccount, new uint[] { 1 },
                () => throw new AssertFailedException("players read while disabled"),
                CharacterSummaryBuilderTests.Now,
                () => throw new AssertFailedException("bonus read while disabled"),
                () => throw new AssertFailedException("towns read while disabled"));

            Assert.AreEqual(CharacterSummaryBuilder.DisabledJson, json);
        }

        [TestMethod]
        public void Facts_AreReadFromTheIPlayer()
        {
            var p = Char(0x50000001, "Aerin", MyAccount, level: 126);
            p.Ints[PropertyInt.HeritageGroup] = 3;
            p.Ints[PropertyInt.Gender] = 2;
            p.Strings[PropertyString.Template] = "Wayfarer";
            p.Strings[PropertyString.WebLookSnapshot] = WebLookSnapshotTests.GoldenSnapshot;
            p.Floats[PropertyFloat.LogoffTimestamp] = CharacterSummaryBuilderTests.Now - 60;
            p.Floats[PropertyFloat.OfflineExperienceBonusRemaining] = 40;

            using var doc = JsonDocument.Parse(Build(new uint[] { 0x50000001 }, new IPlayer[] { p }));
            var c = doc.RootElement.GetProperty("characters")[0];

            Assert.AreEqual("Aerin", c.GetProperty("name").GetString());
            Assert.AreEqual(126, c.GetProperty("level").GetInt32());
            Assert.AreEqual(3, c.GetProperty("heritage").GetInt32());
            Assert.AreEqual(2, c.GetProperty("gender").GetInt32());
            Assert.AreEqual("Wayfarer", c.GetProperty("template").GetString());
            Assert.AreEqual((long)CharacterSummaryBuilderTests.Now - 60, c.GetProperty("last_played_unix").GetInt64());
            Assert.AreEqual(100, c.GetProperty("offline_bonus").GetProperty("seconds").GetInt64());
            Assert.AreEqual(33554433u, c.GetProperty("look").GetProperty("setup").GetUInt32());
        }

        // ---- wiring --------------------------------------------------------------------------------

        [TestMethod]
        public void Opcodes_AreTheFrozenContractValues()
        {
            Assert.AreEqual(0x44570001, (int)GameMessageOpcode.DreamWeaveCharacterSummariesRequest);
            Assert.AreEqual(0x44570002, (int)GameMessageOpcode.DreamWeaveCharacterSummariesResponse);
        }

        [TestMethod]
        public void Handler_IsRegisteredForTheRequestOpcode_AtCharacterSelectOnly()
        {
            var method = typeof(DreamWeaveCharacterSummariesHandler).GetMethod(nameof(DreamWeaveCharacterSummariesHandler.CharacterSummariesRequest));
            var attr = method.GetCustomAttribute<GameMessageAttribute>();

            Assert.IsNotNull(attr);
            Assert.AreEqual(GameMessageOpcode.DreamWeaveCharacterSummariesRequest, attr.Opcode);
            Assert.AreEqual(SessionState.AuthConnected, attr.State);

            var handlers = typeof(DreamWeaveCharacterSummariesHandler).Assembly.GetTypes()
                .SelectMany(t => t.GetMethods())
                .Where(m => m.GetCustomAttributes<GameMessageAttribute>().Any(a => a.Opcode == GameMessageOpcode.DreamWeaveCharacterSummariesRequest))
                .ToList();
            Assert.AreEqual(1, handlers.Count, "exactly one handler for the request opcode");
        }

        [TestMethod]
        public void Response_WireFormat_IsVersionThenLengthThenUtf8Json()
        {
            // e-acute (U+00E9) is two UTF-8 bytes; built from its code point so the source stays ASCII.
            var json = "{\"name\":\"Tal'mor " + ((char)0xE9).ToString() + "\"}";
            var msg = new GameMessageDreamWeaveCharacterSummaries(json);

            using var reader = new BinaryReader(new MemoryStream(msg.Data.ToArray()));
            Assert.AreEqual(0x44570002u, reader.ReadUInt32(), "opcode");
            Assert.AreEqual(1u, reader.ReadUInt32(), "version");

            var expected = Encoding.UTF8.GetBytes(json);
            Assert.AreEqual((uint)expected.Length, reader.ReadUInt32(), "byteLength counts UTF-8 bytes, not chars");
            CollectionAssert.AreEqual(expected, reader.ReadBytes(expected.Length));
            Assert.AreEqual(reader.BaseStream.Length, reader.BaseStream.Position, "nothing after the JSON");
            Assert.AreEqual(GameMessageGroup.UIQueue, msg.Group);
        }

        [TestMethod]
        public void RateGate_OnePerTwoSeconds_ExcessIgnored()
        {
            var gate = new WebSummaryRateGate();
            var t0 = new DateTime(2026, 11, 29, 0, 0, 0, DateTimeKind.Utc).Ticks;

            Assert.IsTrue(gate.TryPass(t0));
            Assert.IsFalse(gate.TryPass(t0 + TimeSpan.FromSeconds(1.999).Ticks));
            Assert.IsTrue(gate.TryPass(t0 + TimeSpan.FromSeconds(2).Ticks));
            Assert.IsFalse(gate.TryPass(t0 + TimeSpan.FromSeconds(2.5).Ticks), "the window restarts at the last PASS, not at the ignored request");
        }

        [TestMethod]
        public void Tunable_DefaultsOn()
        {
            Assert.IsTrue(DefaultPropertyManager.DefaultBooleanProperties["web_character_summaries_enabled"].Item);
        }

        [TestMethod]
        public void LiveHandler_GatesOnTheTunable_RateLimitsFirst_AndSendsTheBuiltJson()
        {
            var body = PooledLootSourceText.MethodBody(
                PooledLootSourceText.Read("Source/ACE.Server/Network/Handlers/DreamWeaveCharacterSummariesHandler.cs"),
                "public static void CharacterSummariesRequest(");

            var gate = body.IndexOf(".TryPass(", StringComparison.Ordinal);
            var tunable = body.IndexOf("PropertyManager.GetBool(\"web_character_summaries_enabled\")", StringComparison.Ordinal);
            var build = Regex.Match(body, @"BuildResponseJson\(\s*enabled,\s*session\.AccountId,\s*session\.Characters\.");
            var send = body.IndexOf("EnqueueSend(new GameMessageDreamWeaveCharacterSummaries(json))", StringComparison.Ordinal);
            var snapshot = body.IndexOf("PlayerManager.GetAccountPlayersSnapshot(session.AccountId)", StringComparison.Ordinal);

            Assert.IsTrue(gate >= 0 && tunable > gate, "rate gate before any work, then the tunable");
            Assert.IsTrue(build.Success && build.Index > tunable, "the tunable value and THIS session's account and character list reach BuildResponseJson");
            Assert.IsTrue(snapshot > build.Index, "the account snapshot is read for this session's account");
            Assert.IsTrue(send > build.Index);
        }

        [TestMethod]
        public void LogoutSnapshot_IsWrittenInFinalizeLogout_BeforeTheLandblockRemoval()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player.cs"), "private void FinalizeLogout()");

            var record = body.IndexOf("RecordWebLookSnapshot(\"logout\");", StringComparison.Ordinal);
            var remove = body.IndexOf("CurrentLandblock?.RemoveWorldObject(", StringComparison.Ordinal);
            var stamp = body.IndexOf("SetPropertiesAtLogOut();", StringComparison.Ordinal);
            var save = body.IndexOf("SavePlayerToDatabase();", StringComparison.Ordinal);

            Assert.IsTrue(record >= 0, "FinalizeLogout records the look");
            Assert.IsTrue(record < remove, "before the landblock removal SendFinalLogOffMessages waits on");
            Assert.IsTrue(remove < stamp && stamp < save, "FinalizeLogout's existing order is untouched");
        }

        [TestMethod]
        public void LoginSnapshot_IsWrittenInTheFirstEnterWorldBlock()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_TeleportArrival.cs"), "public void CompleteArrival(TeleportCompletionSource source)");

            Assert.IsTrue(Regex.IsMatch(body, @"FirstEnterWorldDone = true;\s*SendPropertyUpdatesAndOverrides\(\);\s*RecordWebLookSnapshot\(""login""\);"),
                "recorded once, when the first login completes");
        }

        [TestMethod]
        public void SnapshotWriter_NeverThrows_AndEncodesTheLiveSetupMotionAndObjDesc()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_WebLookSnapshot.cs"), "internal void RecordWebLookSnapshot(string reason)");

            Assert.IsTrue(Regex.IsMatch(body, @"^\{\s*try\s*\{"), "the whole body is inside the try");
            StringAssert.Contains(body, "catch (Exception ex)");
            StringAssert.Contains(body, "WebLookSnapshot.Encode(SetupTableId, MotionTableId, CalculateObjDesc())");
            StringAssert.Contains(body, "SetProperty(PropertyString.WebLookSnapshot, encoded)");
        }

        [TestMethod]
        public void HeldSnapshotWriter_NeverThrows_UsesTheItemsOwnObjDesc_AndSetsOrRemoves()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_WebLookSnapshot.cs"), "private void RecordWebHeldSnapshot(string reason)");

            Assert.IsTrue(Regex.IsMatch(body, @"^\{\s*try\s*\{"), "the whole body is inside the try");
            StringAssert.Contains(body, "catch (Exception ex)");
            StringAssert.Contains(body, "WebHeldSelection.Select(EquippedObjects.Values, item => item.CalculateObjDesc())");
            StringAssert.Contains(body, "RemoveProperty(PropertyString.WebHeldSnapshot)");
            StringAssert.Contains(body, "SetProperty(PropertyString.WebHeldSnapshot, encoded)");
        }

        [TestMethod]
        public void LookWriter_RecordsTheHeldSnapshot_AfterTheTry_WithNoEarlyReturn()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_WebLookSnapshot.cs"), "internal void RecordWebLookSnapshot(string reason)");

            var call = body.IndexOf("RecordWebHeldSnapshot(reason);", StringComparison.Ordinal);
            var closeCatch = body.IndexOf("catch (Exception ex)", StringComparison.Ordinal);

            Assert.IsTrue(closeCatch >= 0 && call > closeCatch, "the held snapshot is recorded after the look's try/catch, so a look failure cannot skip it");
            Assert.IsFalse(Regex.IsMatch(body, @"\breturn\s*;"), "no early return may skip the held snapshot");
        }

        [TestMethod]
        public void SummaryFacts_ReadTheStoredHeldSnapshot()
        {
            var fake = new WebSummaryFakePlayer(0x50000009, "Holder", 1);
            fake.Strings[PropertyString.WebHeldSnapshot] = WebHeldSnapshotTests.GoldenHeld;
            fake.Strings[PropertyString.WebLookSnapshot] = WebLookSnapshotTests.GoldenSnapshot;

            var facts = CharacterSummaryFacts.From(fake);

            Assert.AreEqual(WebHeldSnapshotTests.GoldenHeld, facts.HeldSnapshot);
            Assert.AreEqual(WebLookSnapshotTests.GoldenSnapshot, facts.LookSnapshot);
            Assert.IsNull(CharacterSummaryFacts.From(new WebSummaryFakePlayer(0x5000000A, "Empty", 1)).HeldSnapshot);
        }

        [TestMethod]
        public void WebHeldSnapshot_IsNotSentOnLogin_NorAnAssessmentProperty()
        {
            var member = typeof(PropertyString).GetField(nameof(PropertyString.WebHeldSnapshot));
            Assert.AreEqual(9037, (int)PropertyString.WebHeldSnapshot);

            var names = member.GetCustomAttributes().Select(a => a.GetType().Name).ToList();
            Assert.IsFalse(names.Any(n => n.Contains("SendOnLogin")), string.Join(",", names));
            Assert.IsFalse(names.Any(n => n.Contains("Assessment")), string.Join(",", names));
        }

        [TestMethod]
        public void WebLookSnapshot_IsNotSentOnLogin_NorAnAssessmentProperty()
        {
            var member = typeof(PropertyString).GetField(nameof(PropertyString.WebLookSnapshot));
            Assert.AreEqual(9035, (int)PropertyString.WebLookSnapshot);

            var names = member.GetCustomAttributes().Select(a => a.GetType().Name).ToList();
            Assert.IsFalse(names.Any(n => n.Contains("SendOnLogin")), string.Join(",", names));
            Assert.IsFalse(names.Any(n => n.Contains("Assessment")), string.Join(",", names));
        }
    }
}
