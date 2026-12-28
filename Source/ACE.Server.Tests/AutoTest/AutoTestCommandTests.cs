using System;
using System.Linq;
using System.Reflection;

using ACE.Entity.Enum;
using ACE.Server.Command;
using ACE.Server.Command.Handlers;
using ACE.Server.Tests.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.AutoTest
{
    [TestClass]
    public class AutoTestCommandTests
    {
        [TestMethod]
        public void TestCommand_IsDeveloperOnly_AndNeedsTheWorld()
        {
            var attrs = typeof(AutoTestCommands).GetMethods(BindingFlags.Public | BindingFlags.Static)
                .SelectMany(m => m.GetCustomAttributes<CommandHandlerAttribute>())
                .ToList();

            Assert.AreEqual(1, attrs.Count, "one /test handler");
            Assert.AreEqual("test", attrs[0].Command);
            Assert.AreEqual(AccessLevel.Developer, attrs[0].Access);
            Assert.IsTrue(attrs[0].Flags.HasFlag(CommandHandlerFlag.RequiresWorld));
            Assert.AreEqual(0, attrs[0].ParameterCount, "a bare /test must reach the handler so it can answer (badargs or disabled)");
        }

        [TestMethod]
        public void NoOtherHandlerRegistersTheTestCommandName()
        {
            var all = typeof(AutoTestCommands).Assembly.GetTypes()
                .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance))
                .SelectMany(m => m.GetCustomAttributes<CommandHandlerAttribute>())
                .Where(a => string.Equals(a.Command, "test", StringComparison.OrdinalIgnoreCase))
                .ToList();

            Assert.AreEqual(1, all.Count);
        }

        /// <summary>Every reply goes out on the one channel, and nothing else in the family builds a reply string by hand.</summary>
        [TestMethod]
        public void Replies_GoOnX1C_AndOnlyThroughAutoTestReply()
        {
            var player = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_AutoTest.cs");
            var handler = PooledLootSourceText.Read("Source/ACE.Server/Command/Handlers/AutoTestCommands.cs");

            StringAssert.Contains(player, "ChatMessageType.x1C");
            StringAssert.Contains(handler, "ChatMessageType.x1C");
            Assert.IsFalse(player.Contains("@@T1") || handler.Contains("@@T1"), "the wire prefix lives in AutoTestReply only");
        }

        /// <summary>
        /// SECONDARY check (CLAUDE.md "A runtime path that needs a live world..."): the behaviour is pinned by AutoTestRouterTests,
        /// AutoTestResetPlanTests and AutoTestInvPlanTests over the extracted functions; this only pins that the live methods still call them.
        /// </summary>
        [TestMethod]
        public void Wiring_LiveMethodsStillCallTheExtractedFunctions()
        {
            var player = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_AutoTest.cs");
            var handler = PooledLootSourceText.Read("Source/ACE.Server/Command/Handlers/AutoTestCommands.cs");

            StringAssert.Contains(PooledLootSourceText.MethodBody(handler, "public static void HandleTest("), "AutoTestRouter.Route(");
            StringAssert.Contains(PooledLootSourceText.MethodBody(player, "internal void RunAutoTest("), "AutoTestRouter.Run(");
            StringAssert.Contains(PooledLootSourceText.MethodBody(player, "internal int AutoTestResetQuests("), "AutoTestResetPlan.Run(");
            StringAssert.Contains(PooledLootSourceText.MethodBody(player, "private void AutoTestResetInv("), "AutoTestInvPlan.Run(");

            Assert.IsFalse(handler.Contains("EraseAll"));
            Assert.IsFalse(player.Contains("EraseAll"), "no /test path may wipe the whole registry");
            Assert.IsFalse(handler.Contains("AutoTestArgs.Parse("), "parsing lives in the router, behind the gate");
        }
    }
}
