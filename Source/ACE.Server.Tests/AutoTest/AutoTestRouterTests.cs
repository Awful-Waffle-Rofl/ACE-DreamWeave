using System.Collections.Generic;

using ACE.Server.AutoTest;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.AutoTest
{
    [TestClass]
    public class AutoTestRouterTests
    {
        private static (List<string> Replies, List<AutoTestCommand> Enqueued) Route(bool gate, params string[] parameters)
        {
            var replies = new List<string>();
            var enqueued = new List<AutoTestCommand>();
            AutoTestRouter.Route(parameters, () => gate, replies.Add, enqueued.Add);
            return (replies, enqueued);
        }

        [DataTestMethod]
        [DataRow("ping")]
        [DataRow("frobnicate")]
        [DataRow("reset quests all")]
        [DataRow("#bad!seq ping")]
        public void ClosedGate_RepliesDisabled_AndNeitherParsesNorEnqueues(string line)
        {
            var (replies, enqueued) = Route(false, line.Split(' '));

            Assert.AreEqual(1, replies.Count);
            StringAssert.EndsWith(replies[0], " gate ERR disabled");
            Assert.AreEqual(0, enqueued.Count);
        }

        [TestMethod]
        public void ClosedGate_EmptyParameters_StillAnswers()
        {
            var (replies, enqueued) = Route(false);

            Assert.AreEqual("@@T1 - gate ERR disabled", replies[0]);
            Assert.AreEqual(0, enqueued.Count);
        }

        [TestMethod]
        public void ClosedGate_EchoesAValidSeq()
        {
            Assert.AreEqual("@@T1 9 gate ERR disabled", Route(false, "#9", "ping").Replies[0]);
        }

        [TestMethod]
        public void OpenGate_ValidCommand_IsEnqueuedWithoutAReply()
        {
            var (replies, enqueued) = Route(true, "#3", "ping");

            Assert.AreEqual(0, replies.Count);
            Assert.AreEqual(1, enqueued.Count);
            Assert.AreEqual(AutoTestOp.Ping, enqueued[0].Op);
            Assert.AreEqual("3", enqueued[0].Seq);
        }

        [TestMethod]
        public void OpenGate_BareTest_RepliesBadArgs_AndEnqueuesNothing()
        {
            var (replies, enqueued) = Route(true);

            Assert.AreEqual(1, replies.Count);
            StringAssert.Contains(replies[0], "ERR badargs");
            Assert.AreEqual(0, enqueued.Count);
        }

        [TestMethod]
        public void OpenGate_BadVerb_RepliesBadArgs_WithTheSeq()
        {
            var (replies, enqueued) = Route(true, "#5", "frobnicate");

            StringAssert.StartsWith(replies[0], "@@T1 5 ");
            StringAssert.Contains(replies[0], "ERR badargs");
            Assert.AreEqual(0, enqueued.Count);
        }

        [TestMethod]
        public void GateIsReadOnceBeforeAnythingElse()
        {
            var order = new List<string>();
            AutoTestRouter.Route(new[] { "ping" }, () => { order.Add("gate"); return true; }, r => order.Add("reply"), c => order.Add("enqueue"));

            CollectionAssert.AreEqual(new[] { "gate", "enqueue" }, order);
        }

        // ---- the queued side re-checks the gate -------------------------------------------------------------------------------

        [TestMethod]
        public void Run_WithTheGateNowClosed_RepliesDisabled_AndDoesNotExecute()
        {
            var cmd = AutoTestArgs.Parse(new[] { "#7", "ping" }).Command;
            var replies = new List<string>();
            var executed = 0;

            AutoTestRouter.Run(cmd, () => false, replies.Add, _ => executed++);

            Assert.AreEqual(0, executed);
            Assert.AreEqual("@@T1 7 gate ERR disabled", replies[0]);
        }

        [TestMethod]
        public void Run_WithTheGateOpen_Executes()
        {
            var cmd = AutoTestArgs.Parse(new[] { "ping" }).Command;
            var executed = 0;

            AutoTestRouter.Run(cmd, () => true, _ => { }, _ => executed++);

            Assert.AreEqual(1, executed);
        }
    }
}
