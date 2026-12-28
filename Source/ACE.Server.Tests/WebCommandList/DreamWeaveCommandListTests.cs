using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

using ACE.Entity.Enum;
using ACE.Server.Command;
using ACE.Server.Network;
using ACE.Server.Network.GameMessages;
using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.Network.Handlers;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WebCommandList;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.WebCommandList
{
    [TestClass]
    public class DreamWeaveCommandListTests
    {
        private static readonly long T0 = new DateTime(2026, 12, 4, 0, 0, 0, DateTimeKind.Utc).Ticks;

        private static CommandHandlerInfo Cmd(string name, AccessLevel access, CommandHandlerFlag flags = CommandHandlerFlag.None, string desc = "", string usage = "")
            => new CommandHandlerInfo { Attribute = new CommandHandlerAttribute(name, access, flags, desc, usage) };

        private static byte[] Message(uint version, int extra = 0)
        {
            var m = new byte[8 + extra];
            BitConverter.GetBytes(0x44570007u).CopyTo(m, 0);
            BitConverter.GetBytes(version).CopyTo(m, 4);
            return m;
        }

        private static CommandHandlerInfo[] Sample() => new[]
        {
            Cmd("zeta", AccessLevel.Player),
            Cmd("acehelp", AccessLevel.Player, CommandHandlerFlag.None, "Displays help.", "(command)"),
            Cmd("advocatething", AccessLevel.Advocate),
            Cmd("envoything", AccessLevel.Envoy),
            Cmd("sentinelthing", AccessLevel.Sentinel),
            Cmd("devthing", AccessLevel.Developer),
            Cmd("adminthing", AccessLevel.Admin),
            Cmd("consoleonly", AccessLevel.Player, CommandHandlerFlag.ConsoleInvoke),
            Cmd("consoleworld", AccessLevel.Player, CommandHandlerFlag.ConsoleInvoke | CommandHandlerFlag.RequiresWorld),
        };

        [TestMethod]
        public void TryAccept_IgnoresShortBodyAndVersion0_WithoutSpendingTheGate_AndRateLimitsToTwoSeconds()
        {
            var gate = new WebSummaryRateGate();

            Assert.IsFalse(DreamWeaveCommandListHandler.TryAccept(new byte[3], gate, T0));
            Assert.IsFalse(DreamWeaveCommandListHandler.TryAccept(BitConverter.GetBytes(0u), gate, T0));
            Assert.IsTrue(DreamWeaveCommandListHandler.TryAccept(BitConverter.GetBytes(1u), gate, T0), "gate was not spent by the ignored bodies");
            Assert.IsFalse(DreamWeaveCommandListHandler.TryAccept(BitConverter.GetBytes(1u), gate, T0 + TimeSpan.FromMilliseconds(1999).Ticks));
            Assert.IsTrue(DreamWeaveCommandListHandler.TryAccept(BitConverter.GetBytes(1u), gate, T0 + TimeSpan.FromSeconds(2).Ticks));
        }

        [TestMethod]
        public void HandleRequest_ReadsTheBodyAfterTheOpcode_IgnoresTrailingBytes_AndRateLimits()
        {
            var gate = new WebSummaryRateGate();
            Func<System.Collections.Generic.IEnumerable<CommandHandlerInfo>> cmds = Sample;

            Assert.IsNull(DreamWeaveCommandListHandler.HandleRequest(new ClientMessage(Message(0)), gate, T0, AccessLevel.Player, cmds));
            Assert.IsNull(DreamWeaveCommandListHandler.HandleRequest(new ClientMessage(new byte[7]), gate, T0, AccessLevel.Player, cmds));
            Assert.IsNotNull(DreamWeaveCommandListHandler.HandleRequest(new ClientMessage(Message(1, 5)), gate, T0, AccessLevel.Player, cmds));
            Assert.IsNull(DreamWeaveCommandListHandler.HandleRequest(new ClientMessage(Message(1)), gate, T0 + 1, AccessLevel.Player, cmds));
        }

        [TestMethod]
        public void Select_PlayerGetsNoStaffCommands_AdminDoes_ConsoleOnlyNeverListed()
        {
            var player = CommandListBuilder.Select(AccessLevel.Player, Sample()).Select(a => a.Command).ToList();
            CollectionAssert.AreEqual(new[] { "acehelp", "zeta" }, player);

            var admin = CommandListBuilder.Select(AccessLevel.Admin, Sample()).Select(a => a.Command).ToList();
            CollectionAssert.AreEqual(new[] { "acehelp", "adminthing", "advocatething", "devthing", "envoything", "sentinelthing", "zeta" }, admin);
            Assert.IsFalse(admin.Contains("consoleonly"));
            Assert.IsFalse(admin.Contains("consoleworld"), "ConsoleInvoke combined with another flag is still console-only");
        }

        [TestMethod]
        public void Select_DedupesCaseInsensitivelyFirstWins_AndSortsOrdinalIgnoreCase()
        {
            var list = CommandListBuilder.Select(AccessLevel.Admin, new[]
            {
                Cmd("Bravo", AccessLevel.Player, desc: "first"),
                Cmd("alpha", AccessLevel.Player),
                Cmd("bravo", AccessLevel.Player, desc: "second"),
            });

            CollectionAssert.AreEqual(new[] { "alpha", "Bravo" }, list.Select(a => a.Command).ToArray());
            Assert.AreEqual("first", list[1].Description);
        }

        [TestMethod]
        public void BuildJson_HasExactShapeAndKeyOrder_AndEscapesQuotes()
        {
            var json = CommandListBuilder.BuildJson(AccessLevel.Player, new[]
            {
                Cmd("acehelp", AccessLevel.Player, CommandHandlerFlag.None, "Displays help.", "(command)"),
                Cmd("quote", AccessLevel.Player, CommandHandlerFlag.None, "Say \"hi\" now", ""),
            });

            Assert.AreEqual(
                "{\"v\":1,\"commands\":[{\"name\":\"acehelp\",\"usage\":\"(command)\",\"description\":\"Displays help.\",\"access\":\"Player\"},"
                + "{\"name\":\"quote\",\"usage\":\"\",\"description\":\"Say \\\"hi\\\" now\",\"access\":\"Player\"}]}",
                json);

            using var doc = JsonDocument.Parse(json);
            Assert.AreEqual("Say \"hi\" now", doc.RootElement.GetProperty("commands")[1].GetProperty("description").GetString());
        }

        [TestMethod]
        public void BuildJson_NoCommands_IsEmptyArray()
        {
            Assert.AreEqual("{\"v\":1,\"commands\":[]}", CommandListBuilder.BuildJson(AccessLevel.Player, Array.Empty<CommandHandlerInfo>()));
        }

        [TestMethod]
        public void Message_FramesVersionAndUtf8ByteLength()
        {
            var json = CommandListBuilder.BuildJson(AccessLevel.Player, new[] { Cmd("caf\u00e9", AccessLevel.Player, desc: "na\u00efve") });
            var msg = new GameMessageDreamWeaveCommandList(json);

            using var reader = new BinaryReader(new MemoryStream(msg.Data.ToArray()));
            Assert.AreEqual(0x44570008u, reader.ReadUInt32(), "opcode");
            Assert.AreEqual(1u, reader.ReadUInt32(), "version");

            var expected = Encoding.UTF8.GetBytes(json);
            Assert.AreNotEqual(json.Length, expected.Length, "fixture must contain multi-byte characters");
            Assert.AreEqual((uint)expected.Length, reader.ReadUInt32(), "byteLength counts UTF-8 bytes");
            CollectionAssert.AreEqual(expected, reader.ReadBytes(expected.Length));
            Assert.AreEqual(reader.BaseStream.Length, reader.BaseStream.Position, "no padding");
            Assert.AreEqual(GameMessageGroup.UIQueue, msg.Group);
        }

        [TestMethod]
        public void LiveHandler_IsWorldConnected_FiltersBySessionAccessLevel_AndSendsTheResponse()
        {
            var raw = PooledLootSourceText.ReadRaw("Source/ACE.Server/Network/Handlers/DreamWeaveCommandListHandler.cs");
            StringAssert.Contains(raw, "[GameMessage(GameMessageOpcode.DreamWeaveCommandListRequest, SessionState.WorldConnected)]");

            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/Network/Handlers/DreamWeaveCommandListHandler.cs"), "public static void CommandListRequest(");
            StringAssert.Contains(body, "session?.Player == null");
            StringAssert.Contains(body, "session.AccessLevel, CommandManager.GetCommands)");
            StringAssert.Contains(body, "EnqueueSend(new GameMessageDreamWeaveCommandList(json))");
            Assert.IsFalse(body.Contains("GetBuffer"));
        }

        [TestMethod]
        public void Opcodes_AreThe_Contract_Values()
        {
            Assert.AreEqual(0x44570007u, (uint)GameMessageOpcode.DreamWeaveCommandListRequest);
            Assert.AreEqual(0x44570008u, (uint)GameMessageOpcode.DreamWeaveCommandListResponse);
        }
    }
}
