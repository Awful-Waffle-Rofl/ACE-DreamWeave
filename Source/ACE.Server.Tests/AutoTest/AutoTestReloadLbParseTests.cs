using System.Collections.Generic;
using System.Linq;
using System.Reflection;

using ACE.Server.AutoTest;
using ACE.Server.Command;
using ACE.Server.Command.Handlers;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.AutoTest
{
    /// <summary>Parsing and routing of <c>/test reload lb</c>: the id grammar, the 16-landblock cap, the gate order and the usage string.</summary>
    [TestClass]
    public class AutoTestReloadLbParseTests
    {
        private static AutoTestParse P(string line) => AutoTestArgs.Parse(line.Split(' ', System.StringSplitOptions.RemoveEmptyEntries));

        [TestMethod]
        public void Valid_SingleId_Parses()
        {
            var r = P("#7 reload lb 8A04");

            Assert.IsTrue(r.Ok, r.Error);
            Assert.AreEqual(AutoTestOp.ReloadLb, r.Command.Op);
            Assert.AreEqual("reload-lb", r.Command.Verb);
            Assert.AreEqual("7", r.Command.Seq);
            CollectionAssert.AreEqual(new ushort[] { 0x8A04 }, r.Command.Landblocks.ToArray());
        }

        [TestMethod]
        public void Valid_ListKeepsOrder_CaseInsensitive_AndCollapsesRepeats()
        {
            var r = P("reload lb 8a04,0007,8A04,FFFF,0000");

            Assert.IsTrue(r.Ok, r.Error);
            CollectionAssert.AreEqual(new ushort[] { 0x8A04, 0x0007, 0xFFFF, 0x0000 }, r.Command.Landblocks.ToArray());
        }

        [TestMethod]
        public void Valid_ExactlySixteen_Parses()
        {
            var r = P("reload lb " + string.Join(",", Enumerable.Range(0, 16).Select(i => (0x1000 + i).ToString("X4"))));

            Assert.IsTrue(r.Ok, r.Error);
            Assert.AreEqual(AutoTestArgs.MaxReloadLandblocks, r.Command.Landblocks.Count);
        }

        [TestMethod]
        public void TooMany_SeventeenDistinct_IsRefused_WithItsOwnVerb()
        {
            var r = P("#2 reload lb " + string.Join(",", Enumerable.Range(0, 17).Select(i => (0x1000 + i).ToString("X4"))));

            Assert.IsFalse(r.Ok);
            Assert.AreEqual("reload-lb", r.Verb);
            Assert.AreEqual("2", r.Seq);
            StringAssert.Contains(r.Error, "at most 16");
        }

        [TestMethod]
        public void TooMany_RepeatsDoNotCountTowardsTheCap()
        {
            var ids = Enumerable.Range(0, 20).Select(i => (0x1000 + i % 16).ToString("X4"));

            Assert.IsTrue(P("reload lb " + string.Join(",", ids)).Ok);
        }

        [DataTestMethod]
        [DataRow("reload lb 8A0")]       // three digits
        [DataRow("reload lb 8A040")]     // five digits
        [DataRow("reload lb 0x8A04")]    // prefix
        [DataRow("reload lb 8G04")]      // not hex
        [DataRow("reload lb 8A04,")]     // trailing empty element
        [DataRow("reload lb ,8A04")]     // leading empty element
        [DataRow("reload lb 8A04,,0007")] // empty element between
        [DataRow("reload lb 8A04,8A0")]  // one bad element poisons the list
        [DataRow("reload lb -001")]
        public void BadHex_IsRefused(string line)
        {
            var r = P(line);

            Assert.IsFalse(r.Ok, line);
            Assert.AreEqual("reload-lb", r.Verb);
            StringAssert.Contains(r.Error, "usage: reload lb");
        }

        [DataTestMethod]
        [DataRow("reload")]
        [DataRow("reload lb")]           // empty: no ids
        [DataRow("reload landblock 8A04")]
        [DataRow("reload lb 8A04 0007")] // a space-separated list is not the grammar
        public void EmptyOrMalformed_IsRefused(string line)
        {
            var r = P(line);

            Assert.IsFalse(r.Ok, line);
            Assert.AreEqual("reload-lb", r.Verb);
        }

        // ---- routing: the gate is first, a bad line never reaches the queue

        private static (List<string> Replies, List<AutoTestCommand> Enqueued) Route(bool gate, string line)
        {
            var replies = new List<string>();
            var enqueued = new List<AutoTestCommand>();
            AutoTestRouter.Route(line.Split(' '), () => gate, replies.Add, enqueued.Add);
            return (replies, enqueued);
        }

        [TestMethod]
        public void ClosedGate_RepliesDisabled_EvenForABadLine_AndEnqueuesNothing()
        {
            foreach (var line in new[] { "#4 reload lb 8A04", "#4 reload lb zzzz" })
            {
                var (replies, enqueued) = Route(false, line);

                Assert.AreEqual("@@T1 4 gate ERR disabled", replies.Single(), line);
                Assert.AreEqual(0, enqueued.Count, line);
            }
        }

        [TestMethod]
        public void OpenGate_ValidLine_IsEnqueuedWithoutAReply()
        {
            var (replies, enqueued) = Route(true, "#4 reload lb 8A04,0007");

            Assert.AreEqual(0, replies.Count);
            Assert.AreEqual(AutoTestOp.ReloadLb, enqueued.Single().Op);
        }

        [TestMethod]
        public void OpenGate_BadHex_RepliesBadArgsUnderTheVerb_AndEnqueuesNothing()
        {
            var (replies, enqueued) = Route(true, "#4 reload lb 8A0");

            StringAssert.StartsWith(replies.Single(), "@@T1 4 reload-lb ERR badargs reason=");
            Assert.AreEqual(0, enqueued.Count);
        }

        [TestMethod]
        public void QueuedSide_ClosedGate_DoesNotExecute()
        {
            var cmd = P("#4 reload lb 8A04").Command;
            var replies = new List<string>();
            var executed = 0;

            AutoTestRouter.Run(cmd, () => false, replies.Add, _ => executed++);

            Assert.AreEqual(0, executed);
            Assert.AreEqual("@@T1 4 gate ERR disabled", replies.Single());
        }

        [TestMethod]
        public void UsageString_NamesTheVerb_AndSaysTheReplyWaitsForRepopulation()
        {
            var attr = typeof(AutoTestCommands).GetMethods(BindingFlags.Public | BindingFlags.Static)
                .SelectMany(m => m.GetCustomAttributes<CommandHandlerAttribute>()).Single();

            StringAssert.Contains(attr.Usage, "reload lb <hex4>[,<hex4>..]");
            StringAssert.Contains(attr.Usage, "finished repopulating");
            StringAssert.Contains(attr.Usage, "never loaded");
            StringAssert.Contains(attr.Usage, "busy");
            StringAssert.Contains(attr.Usage, "30 s");
        }
    }
}
