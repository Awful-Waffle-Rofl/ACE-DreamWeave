using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;

using ACE.Entity.Enum.Properties;
using ACE.Server.Network;
using ACE.Server.Network.Enum;
using ACE.Server.Network.GameMessages;
using ACE.Server.Network.Handlers;
using ACE.Server.Tests.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.WebUiLayout
{
    [TestClass]
    public class DreamWeaveUiLayoutHandlerTests
    {
        private static readonly long T0 = new DateTime(2026, 12, 5, 0, 0, 0, DateTimeKind.Utc).Ticks;

        private static string Norm(string body) => Regex.Replace(Regex.Replace(body, @"//[^\n]*", ""), @"\s+", " ");

        private static string Body(string file, string signature) => PooledLootSourceText.MethodBody(PooledLootSourceText.Read(file), signature);

        [TestMethod]
        public void SaveGate_AllowsFourInTwoSeconds()
        {
            var g = new UiLayoutSaveGate();
            var passed = 0;
            for (var i = 0; i < 5; i++)
                if (g.TryPass(T0 + TimeSpan.FromMilliseconds(i * 100).Ticks)) passed++;
            Assert.AreEqual(4, passed);
        }

        [TestMethod]
        public void SaveGate_ReopensAfterTheWindow()
        {
            var g = new UiLayoutSaveGate();
            for (var i = 0; i < 4; i++) Assert.IsTrue(g.TryPass(T0));
            Assert.IsFalse(g.TryPass(T0 + 1));
            Assert.IsTrue(g.TryPass(T0 + UiLayoutSaveGate.Window.Ticks));
        }

        [TestMethod]
        public void SaveGate_FirstPasses() => Assert.IsTrue(new UiLayoutSaveGate().TryPass(T0));

        [TestMethod]
        public void TryAcceptRequest_ParsesFirst_GateSpentOnlyOnValid()
        {
            var rg = new WebSummaryRateGate();
            Assert.IsFalse(DreamWeaveUiLayoutHandler.TryAcceptRequest(new byte[] { 0, 0, 0, 0 }, rg, T0));
            Assert.IsTrue(DreamWeaveUiLayoutHandler.TryAcceptRequest(new byte[] { 1, 0, 0, 0 }, rg, T0));
            Assert.IsFalse(DreamWeaveUiLayoutHandler.TryAcceptRequest(new byte[] { 1, 0, 0, 0 }, rg, T0 + 1));
        }

        [TestMethod]
        public void WebUiLayout_IsNotSentOnLogin_NorAnAssessmentProperty()
        {
            var names = typeof(PropertyString).GetField(nameof(PropertyString.WebUiLayout)).GetCustomAttributes().Select(a => a.GetType().Name).ToList();
            Assert.AreEqual(9045, (int)PropertyString.WebUiLayout);
            Assert.IsFalse(names.Any(n => n.Contains("SendOnLogin")), string.Join(",", names));
            Assert.IsFalse(names.Any(n => n.Contains("Assessment")), string.Join(",", names));
        }

        [TestMethod]
        public void ThinWrappers_UseTheCodecAndTheValidator()
        {
            StringAssert.Contains(Body("Source/ACE.Server/WorldObjects/Player_WebUiLayout.cs", "public void SaveWebUiLayout(string json)"), "SetProperty(PropertyString.WebUiLayout, json)");
            StringAssert.Contains(Body("Source/ACE.Server/WorldObjects/Player_WebUiLayout.cs", "public void SendWebUiLayout()"), "UiLayoutWire.EncodeUpdate(GetProperty(PropertyString.WebUiLayout))");
            StringAssert.Contains(Body("Source/ACE.Server/Network/Handlers/DreamWeaveUiLayoutHandler.cs", "public static void UiLayoutSave(ClientMessage message, Session session)"), "WebUiLayoutRecord.TryApplySave(");
        }

        [TestMethod]
        public void Handlers_GateAndHopToThePlayerQueue()
        {
            const string file = "Source/ACE.Server/Network/Handlers/DreamWeaveUiLayoutHandler.cs";
            var save = Norm(Body(file, "public static void UiLayoutSave(ClientMessage message, Session session)"));
            StringAssert.Contains(save, "if (!saveGates.GetValue(session, _ => new UiLayoutSaveGate()).TryPass(DateTime.UtcNow.Ticks)) return; WebUiLayoutRecord.TryApplySave(DreamWeavePinsHandler.ReadPayload(message), json => player.EnqueueAction(new ActionEventDelegate(() => player.SaveWebUiLayout(json))));");
            Assert.AreEqual(1, Regex.Matches(save, @"SaveWebUiLayout\(").Count, "only the hop may name SaveWebUiLayout");

            var request = Norm(Body(file, "public static void UiLayoutRequest(ClientMessage message, Session session)"));
            StringAssert.Contains(request, "if (!TryAcceptRequest(DreamWeavePinsHandler.ReadPayload(message), requestGates.GetValue(session, _ => new WebSummaryRateGate()), DateTime.UtcNow.Ticks)) return; player.EnqueueAction(new ActionEventDelegate(() => player.SendWebUiLayout()));");
            Assert.AreEqual(1, Regex.Matches(request, @"SendWebUiLayout\(").Count, "only the hop may name SendWebUiLayout");
        }

        [TestMethod]
        public void Handlers_AreBoundToTheirOpcodes_AtWorldConnected_AndUnshared()
        {
            foreach (var (name, opcode) in new[] { (nameof(DreamWeaveUiLayoutHandler.UiLayoutRequest), GameMessageOpcode.UiLayoutRequest), (nameof(DreamWeaveUiLayoutHandler.UiLayoutSave), GameMessageOpcode.UiLayoutSave) })
            {
                var attr = typeof(DreamWeaveUiLayoutHandler).GetMethod(name).GetCustomAttribute<GameMessageAttribute>();
                Assert.IsNotNull(attr, name);
                Assert.AreEqual(opcode, attr.Opcode, name);
                Assert.AreEqual(SessionState.WorldConnected, attr.State, name);

                var claimants = typeof(DreamWeaveUiLayoutHandler).Assembly.GetTypes()
                    .SelectMany(t => t.GetMethods())
                    .Where(m => m.GetCustomAttributes<GameMessageAttribute>().Any(a => a.Opcode == opcode))
                    .ToList();
                Assert.AreEqual(1, claimants.Count, "exactly one handler for " + opcode);
            }
        }

        [TestMethod]
        public void ContractDoc_CarriesTheGoldens()
        {
            var doc = PooledLootSourceText.ReadRaw("Docs/WebClient/ui-layout-v1.md").Replace("\r\n", "\n");
            var fenced = new HashSet<string>();
            var inFence = false;
            foreach (var raw in doc.Split('\n'))
            {
                var line = raw.Trim();
                if (line.StartsWith("```", StringComparison.Ordinal)) { inFence = !inFence; continue; }
                if (inFence) fenced.Add(line);
            }

            Assert.IsTrue(fenced.Contains(UiLayoutWireTests.GoldenUpdateHex), "update golden is a whole fenced line");
            Assert.IsTrue(fenced.Contains(UiLayoutWireTests.GoldenNoneHex), "none golden is a whole fenced line");
            Assert.IsTrue(fenced.Contains(UiLayoutWireTests.GoldenSaveHex), "save golden is a whole fenced line");
            Assert.IsTrue(fenced.Contains(UiLayoutWireTests.GoldenJson), "sample record is a whole fenced line");
        }
    }
}
