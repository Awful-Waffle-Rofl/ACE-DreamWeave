using System;
using System.IO;
using System.Linq;

using ACE.Entity.Models;
using ACE.Entity.Enum;
using ACE.Server.DebuffFeed;
using ACE.Server.Managers;
using ACE.Server.Network.Handlers;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DebuffFeed
{
    /// <summary>DebuffSubscribe (0x44570012): acceptance rules, the live handler's wiring, the setting, and the hook sites.</summary>
    [TestClass]
    public class DebuffSubscribeHandlerTests
    {
        private static readonly long T0 = new DateTime(2026, 12, 5, 0, 0, 0, DateTimeKind.Utc).Ticks;

        private static byte[] Body(uint version, uint flags = 0)
        {
            var b = new byte[8];
            BitConverter.GetBytes(version).CopyTo(b, 0);
            BitConverter.GetBytes(flags).CopyTo(b, 4);
            return b;
        }

        /// <summary>A whole DebuffSubscribe message as it arrives: opcode, then the body.</summary>
        private static byte[] Message(uint version, uint flags = 0)
        {
            var m = new byte[12];
            BitConverter.GetBytes(0x44570012u).CopyTo(m, 0);
            Body(version, flags).CopyTo(m, 4);
            return m;
        }

        [TestMethod]
        public void Version0_IsIgnored_AndDoesNotSpendTheRateGate()
        {
            var gate = new WebSummaryRateGate();

            Assert.IsFalse(DreamWeaveDebuffFeedHandler.TryAccept(Body(0), gate, T0, out _));
            Assert.IsTrue(DreamWeaveDebuffFeedHandler.TryAccept(Body(1), gate, T0, out var v));
            Assert.AreEqual(1u, v);
        }

        [TestMethod]
        public void ShortPayload_IsIgnored()
        {
            var gate = new WebSummaryRateGate();

            Assert.IsFalse(DreamWeaveDebuffFeedHandler.TryAccept(new byte[] { 1, 0, 0, 0, 0, 0, 0 }, gate, T0, out _));
            Assert.IsTrue(DreamWeaveDebuffFeedHandler.TryAccept(Body(1), gate, T0, out _), "the short one did not spend the gate");
        }

        [TestMethod]
        public void RateGate_OnePerTwoSecondsPerSession()
        {
            var gate = new WebSummaryRateGate();

            Assert.IsTrue(DreamWeaveDebuffFeedHandler.TryAccept(Body(1), gate, T0, out _));
            Assert.IsFalse(DreamWeaveDebuffFeedHandler.TryAccept(Body(1), gate, T0 + TimeSpan.FromMilliseconds(1999).Ticks, out _));
            Assert.IsTrue(DreamWeaveDebuffFeedHandler.TryAccept(Body(1), gate, T0 + TimeSpan.FromSeconds(2).Ticks, out _));

            Assert.IsTrue(DreamWeaveDebuffFeedHandler.TryAccept(Body(1), new WebSummaryRateGate(), T0, out _), "another session has its own gate");
        }

        [TestMethod]
        public void StoredVersion_IsMinOfRequestedAndOne_TrailingBytesIgnored()
        {
            var body = new byte[12];
            Body(7, 0).CopyTo(body, 0);

            Assert.IsTrue(DreamWeaveDebuffFeedHandler.TryAccept(body, new WebSummaryRateGate(), T0, out var v));
            Assert.AreEqual(1u, v);
        }

        [TestMethod]
        public void HandleSubscribe_EndToEnd_FromTheWireBytes_SubscribesWithVersion1()
        {
            var subscribed = new System.Collections.Generic.List<uint>();
            var gate = new WebSummaryRateGate();

            Assert.IsTrue(DreamWeaveDebuffFeedHandler.HandleSubscribe(new ACE.Server.Network.ClientMessage(Message(3)), gate, T0, subscribed.Add));
            CollectionAssert.AreEqual(new[] { 1u }, subscribed);

            Assert.IsFalse(DreamWeaveDebuffFeedHandler.HandleSubscribe(new ACE.Server.Network.ClientMessage(Message(1)), gate, T0 + 1, subscribed.Add), "rate gated");
            Assert.IsFalse(DreamWeaveDebuffFeedHandler.HandleSubscribe(new ACE.Server.Network.ClientMessage(Message(0)), new WebSummaryRateGate(), T0, subscribed.Add), "version 0");
            Assert.AreEqual(1, subscribed.Count);
        }

        [TestMethod]
        public void LiveHandler_IsWorldConnected_AndTheTrackerReadsTheKillSwitch()
        {
            var raw = PooledLootSourceText.ReadRaw("Source/ACE.Server/Network/Handlers/DreamWeaveDebuffFeedHandler.cs");
            StringAssert.Contains(raw, "[GameMessage(GameMessageOpcode.DebuffSubscribe, SessionState.WorldConnected)]");

            var handler = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/Network/Handlers/DreamWeaveDebuffFeedHandler.cs"), "public static void DebuffSubscribe(");
            StringAssert.Contains(handler, "HandleSubscribe(message, gates.GetValue(session, _ => new WebSummaryRateGate()), DateTime.UtcNow.Ticks, player.SubscribeDebuffFeed);");
            Assert.IsFalse(handler.Contains("GetBuffer"), "GetBuffer throws on new ClientMessage(byte[])");

            var player = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_DebuffFeed.cs"), "public void SubscribeDebuffFeed(");
            StringAssert.Contains(player, "PropertyManager.GetBool(\"debuff_feed_enabled\").Item");
            StringAssert.Contains(player, "new GameMessageDebuffUpdate(body)");
            StringAssert.Contains(player, "existing.RequestResync(version);");
        }

        [TestMethod]
        public void Tunable_DefaultsOn()
        {
            Assert.IsTrue(DefaultPropertyManager.DefaultBooleanProperties["debuff_feed_enabled"].Item);
        }

        [TestMethod]
        public void OnlySubscribeCreatesATracker()
        {
            var serverDir = Path.GetDirectoryName(PooledLootSourceText.ReadPath("Source/ACE.Server/ACE.Server.csproj"));
            var trackers = new System.Collections.Generic.List<string>();
            var messages = new System.Collections.Generic.List<string>();

            foreach (var file in Directory.EnumerateFiles(serverDir, "*.cs", SearchOption.AllDirectories))
            {
                var sep = Path.DirectorySeparatorChar;
                if (file.Contains(sep + "obj" + sep) || file.Contains(sep + "bin" + sep))
                    continue;

                var text = PooledLootSourceText.StripComments(File.ReadAllText(file));
                var name = Path.GetFileName(file);

                if (text.Contains("new DebuffFeedTracker("))
                    trackers.Add(name);
                if (text.Contains("new GameMessageDebuffUpdate("))
                    messages.Add(name);
            }

            CollectionAssert.AreEqual(new[] { "Player_DebuffFeed.cs" }, trackers);
            CollectionAssert.AreEqual(new[] { "Player_DebuffFeed.cs" }, messages);
        }

        [TestMethod]
        public void HookSites_AreNullGuarded()
        {
            string Code(string path) => PooledLootSourceText.Read(path);

            StringAssert.Contains(Code("Source/ACE.Server/WorldObjects/Player_Tick.cs"), "DebuffFeed?.Flush();");

            var tracking = Code("Source/ACE.Server/WorldObjects/Player_Tracking.cs");
            StringAssert.Contains(tracking, "DebuffFeed?.OnTracked(worldObject);");
            StringAssert.Contains(tracking, "DebuffFeed?.OnForgotten(wo);");

            StringAssert.Contains(Code("Source/ACE.Server/WorldObjects/Player_TeleportFlush.cs"), "DebuffFeed?.OnForgotten(wo);");
        }

        [TestMethod]
        public void SeedFilter_DropsVisibilityAndNonCreatures()
        {
            ThornsCloseRangeTests.EnsurePlayerTypeInitializable(); // DebuffFeedSeedFilter is a Player static

            var creature = TestCreatures.CreateAttacker();
            var hidden = TestCreatures.CreateAttacker();
            hidden.Visibility = true;
            var decor = TestCreatures.CreateAttacker();
            decor.IsSkyDecor = true;
            var item = new GenericObject(new Biota { Id = 0x70000a01, WeenieClassId = 1, WeenieType = WeenieType.Generic });

            var known = new WorldObject[] { creature, hidden, decor, item };

            CollectionAssert.AreEquivalent(new[] { creature.Guid.Full },
                Player.DebuffFeedSeedFilter(known, adminvision: false, hideSkyDecor: true).Select(s => s.DebuffFeedGuid).ToList());
            CollectionAssert.AreEquivalent(new[] { creature.Guid.Full, decor.Guid.Full },
                Player.DebuffFeedSeedFilter(known, adminvision: false, hideSkyDecor: false).Select(s => s.DebuffFeedGuid).ToList());
            CollectionAssert.AreEquivalent(new[] { creature.Guid.Full, hidden.Guid.Full, decor.Guid.Full },
                Player.DebuffFeedSeedFilter(known, adminvision: true, hideSkyDecor: false).Select(s => s.DebuffFeedGuid).ToList());
        }
    }
}
