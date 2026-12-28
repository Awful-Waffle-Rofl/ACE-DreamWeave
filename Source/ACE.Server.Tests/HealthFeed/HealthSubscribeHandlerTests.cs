using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using ACE.Server.Managers;
using ACE.Server.Network.Handlers;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WebQuestStatus;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.HealthFeed
{
    /// <summary>HealthSubscribe (0x44570018): acceptance rules, the live handler's wiring, the setting, and the hook sites.</summary>
    [TestClass]
    public class HealthSubscribeHandlerTests
    {
        private static readonly long T0 = new DateTime(2026, 12, 26, 0, 0, 0, DateTimeKind.Utc).Ticks;

        private static byte[] Body(uint version, uint flags = 0)
        {
            var b = new byte[8];
            BitConverter.GetBytes(version).CopyTo(b, 0);
            BitConverter.GetBytes(flags).CopyTo(b, 4);
            return b;
        }

        private static byte[] Message(uint version)
        {
            var m = new byte[12];
            BitConverter.GetBytes(0x44570018u).CopyTo(m, 0);
            Body(version).CopyTo(m, 4);
            return m;
        }

        [TestMethod]
        public void Version0_AndAShortPayload_AreIgnored_AndDoNotSpendTheRateGate()
        {
            var gate = new WebSummaryRateGate();

            Assert.IsFalse(DreamWeaveHealthFeedHandler.TryAccept(Body(0), gate, T0, out _));
            Assert.IsFalse(DreamWeaveHealthFeedHandler.TryAccept(new byte[] { 1, 0, 0, 0, 0, 0, 0 }, gate, T0, out _));
            Assert.IsTrue(DreamWeaveHealthFeedHandler.TryAccept(Body(1), gate, T0, out var v));
            Assert.AreEqual(1u, v);
        }

        [TestMethod]
        public void RateGate_OnePerTwoSecondsPerSession()
        {
            var gate = new WebSummaryRateGate();

            Assert.IsTrue(DreamWeaveHealthFeedHandler.TryAccept(Body(1), gate, T0, out _));
            Assert.IsFalse(DreamWeaveHealthFeedHandler.TryAccept(Body(1), gate, T0 + TimeSpan.FromMilliseconds(1999).Ticks, out _));
            Assert.IsTrue(DreamWeaveHealthFeedHandler.TryAccept(Body(1), gate, T0 + TimeSpan.FromSeconds(2).Ticks, out _));
            Assert.IsTrue(DreamWeaveHealthFeedHandler.TryAccept(Body(1), new WebSummaryRateGate(), T0, out _), "another session has its own gate");
        }

        [TestMethod]
        public void StoredVersion_IsMinOfRequestedAndOne_TrailingBytesIgnored()
        {
            var body = new byte[12];
            Body(7).CopyTo(body, 0);

            Assert.IsTrue(DreamWeaveHealthFeedHandler.TryAccept(body, new WebSummaryRateGate(), T0, out var v));
            Assert.AreEqual(1u, v);
        }

        [TestMethod]
        public void HandleSubscribe_FromTheWireBytes_SubscribesWithVersion1()
        {
            var subscribed = new List<uint>();
            var gate = new WebSummaryRateGate();

            Assert.IsTrue(DreamWeaveHealthFeedHandler.HandleSubscribe(new ACE.Server.Network.ClientMessage(Message(3)), gate, T0, subscribed.Add));
            CollectionAssert.AreEqual(new[] { 1u }, subscribed);
            Assert.IsFalse(DreamWeaveHealthFeedHandler.HandleSubscribe(new ACE.Server.Network.ClientMessage(Message(1)), gate, T0 + 1, subscribed.Add), "rate gated");
            Assert.AreEqual(1, subscribed.Count);
        }

        [TestMethod]
        public void LiveHandler_HasItsOwnRateGate_AndTheTrackerReadsTheKillSwitch()
        {
            var raw = PooledLootSourceText.ReadRaw("Source/ACE.Server/Network/Handlers/DreamWeaveHealthFeedHandler.cs");
            StringAssert.Contains(raw, "[GameMessage(GameMessageOpcode.HealthSubscribe, SessionState.WorldConnected)]");

            var source = PooledLootSourceText.Read("Source/ACE.Server/Network/Handlers/DreamWeaveHealthFeedHandler.cs");
            // its own table, so a debuff subscribe sent just before does not use up this gate
            StringAssert.Contains(source, "ConditionalWeakTable<Session, WebSummaryRateGate> gates = new ConditionalWeakTable<Session, WebSummaryRateGate>();");
            var handler = PooledLootSourceText.MethodBody(source, "public static void HealthSubscribe(");
            StringAssert.Contains(handler, "HandleSubscribe(message, gates.GetValue(session, _ => new WebSummaryRateGate()), DateTime.UtcNow.Ticks, player.SubscribeHealthFeed);");

            var player = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_HealthFeed.cs"), "public void SubscribeHealthFeed(");
            StringAssert.Contains(player, "PropertyManager.GetBool(\"health_feed_enabled\").Item");
            StringAssert.Contains(player, "new GameMessageHealthUpdate(body)");
            StringAssert.Contains(player, "existing.RequestResync(version);");
        }

        [TestMethod]
        public void Tunable_DefaultsOn()
        {
            Assert.IsTrue(DefaultPropertyManager.DefaultBooleanProperties["health_feed_enabled"].Item);
        }

        [TestMethod]
        public void OnlySubscribeCreatesATracker()
        {
            var serverDir = Path.GetDirectoryName(PooledLootSourceText.ReadPath("Source/ACE.Server/ACE.Server.csproj"));
            var trackers = new List<string>();
            var messages = new List<string>();

            foreach (var file in Directory.EnumerateFiles(serverDir, "*.cs", SearchOption.AllDirectories))
            {
                var sep = Path.DirectorySeparatorChar;
                if (file.Contains(sep + "obj" + sep) || file.Contains(sep + "bin" + sep))
                    continue;

                var text = PooledLootSourceText.StripComments(File.ReadAllText(file));
                var name = Path.GetFileName(file);

                if (text.Contains("new HealthFeedTracker("))
                    trackers.Add(name);
                if (text.Contains("new GameMessageHealthUpdate("))
                    messages.Add(name);
            }

            CollectionAssert.AreEqual(new[] { "Player_HealthFeed.cs" }, trackers);
            CollectionAssert.AreEqual(new[] { "Player_HealthFeed.cs" }, messages);
        }

        [TestMethod]
        public void HookSites_AreNullGuarded()
        {
            string Code(string path) => PooledLootSourceText.Read(path);

            StringAssert.Contains(Code("Source/ACE.Server/WorldObjects/Player_Tick.cs"), "HealthFeed?.Flush();");

            var tracking = Code("Source/ACE.Server/WorldObjects/Player_Tracking.cs");
            StringAssert.Contains(tracking, "HealthFeed?.OnTracked(worldObject);");
            StringAssert.Contains(tracking, "HealthFeed?.OnForgotten(wo);");

            var flush = Code("Source/ACE.Server/WorldObjects/Player_TeleportFlush.cs");
            Assert.AreEqual(2, flush.Split("HealthFeed?.OnForgotten(wo);").Length - 1);
        }

        /// <summary>
        /// The threading rule Creature_HealthFeed.cs rests on: the flush reads other creatures' vital caches, which is
        /// safe only while Player_Tick runs from the single-threaded pass that follows the parallel ones.
        /// </summary>
        [TestMethod]
        public void PlayerTick_RunsOnlyFromTheSingleThreadedPass()
        {
            var serverDir = Path.GetDirectoryName(PooledLootSourceText.ReadPath("Source/ACE.Server/ACE.Server.csproj"));
            var calls = Directory.EnumerateFiles(serverDir, "*.cs", SearchOption.AllDirectories)
                .Sum(f => PooledLootSourceText.StripComments(File.ReadAllText(f)).Split(".Player_Tick(").Length - 1);
            Assert.AreEqual(1, calls, "exactly one call of Player_Tick in the server");

            var landblock = PooledLootSourceText.Read("Source/ACE.Server/Entity/Landblock.cs");
            StringAssert.Contains(PooledLootSourceText.MethodBody(landblock, "public void TickSingleThreadedWork("), "player.Player_Tick(currentUnixTime);");

            var manager = PooledLootSourceText.Read("Source/ACE.Server/Managers/LandblockManager.cs");
            Assert.IsFalse(PooledLootSourceText.MethodBody(manager, "private static void TickSingleThreadedWork()").Contains("Parallel."),
                "the single-threaded pass must stay single-threaded");

            var tick = PooledLootSourceText.MethodBody(manager, "public static void Tick(double portalYearTicks)");
            var multi = tick.IndexOf("TickMultiThreadedWork();", StringComparison.Ordinal);
            var single = tick.IndexOf("TickSingleThreadedWork();", StringComparison.Ordinal);
            Assert.IsTrue(multi >= 0 && single > multi, "the single-threaded pass follows the parallel one");
        }
    }
}
