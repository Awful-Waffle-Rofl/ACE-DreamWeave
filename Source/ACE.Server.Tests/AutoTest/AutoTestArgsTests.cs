using System.Linq;

using ACE.Server.AutoTest;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.AutoTest
{
    [TestClass]
    public class AutoTestArgsTests
    {
        private static AutoTestParse P(string line) => AutoTestArgs.Parse(line.Split(' ', System.StringSplitOptions.RemoveEmptyEntries));

        [TestMethod]
        public void Seq_IsEchoed_OrDash()
        {
            Assert.AreEqual("7", P("#7 ping").Seq);
            Assert.AreEqual("-", P("ping").Seq);
            Assert.AreEqual("a_b-9", P("#a_b-9 ping").Command.Seq);
            Assert.AreEqual(AutoTestOp.Ping, P("PING").Command.Op);
        }

        [TestMethod]
        public void BadSeq_IsRefused_AndEchoesNothing()
        {
            var r = P("#bad!seq ping");
            Assert.IsFalse(r.Ok);
            Assert.AreEqual("-", r.Seq);
            Assert.IsFalse(P("#12345678901234567 ping").Ok, "17 chars is over the 16 cap");
            Assert.IsFalse(P("# ping").Ok);
        }

        [TestMethod]
        public void PeekSeq_ReadsOnlyTheLeadingToken()
        {
            Assert.AreEqual("3", AutoTestArgs.PeekSeq(new[] { "#3", "reset", "quests", "all" }));
            Assert.AreEqual("-", AutoTestArgs.PeekSeq(new[] { "reset" }));
            Assert.AreEqual("-", AutoTestArgs.PeekSeq(null));
            Assert.AreEqual("-", AutoTestArgs.PeekSeq(new string[0]));
        }

        [TestMethod]
        public void EmptyAndUnknown_AreErrors_WithTheSeqKept()
        {
            Assert.IsFalse(AutoTestArgs.Parse(new string[0]).Ok);
            var r = P("#4 frobnicate");
            Assert.IsFalse(r.Ok);
            Assert.AreEqual("4", r.Seq);
        }

        [TestMethod]
        public void ResetQuests_AllAndLists()
        {
            Assert.IsTrue(P("reset quests all").Command.All);
            Assert.IsTrue(P("reset quests ALL").Command.All);

            var c = P("reset quests TrainingAcademy,Other,trainingacademy").Command;
            Assert.IsFalse(c.All);
            CollectionAssert.AreEqual(new[] { "TrainingAcademy", "Other" }, c.GuideIds.ToArray(), "case-insensitive duplicates collapse");

            Assert.IsFalse(P("reset quests").Ok);
            Assert.IsFalse(P("reset quests a b").Ok);
            Assert.IsFalse(P("reset").Ok);
            Assert.IsFalse(P("reset everything").Ok);
        }

        [TestMethod]
        public void ResetInv_KeepList()
        {
            Assert.AreEqual(0, P("reset inv").Command.Keep.Count);
            CollectionAssert.AreEqual(new uint[] { 273, 5 }, P("reset inv keep 273,5").Command.Keep.ToArray());
            Assert.IsFalse(P("reset inv keep").Ok);
            Assert.IsFalse(P("reset inv keep 0").Ok);
            Assert.IsFalse(P("reset inv keep abc").Ok);
            Assert.IsFalse(P("reset inv 273").Ok);
        }

        [TestMethod]
        public void Stamp_SetAndErase()
        {
            var set = P("stamp set Foo").Command;
            Assert.AreEqual(AutoTestOp.StampSet, set.Op);
            Assert.AreEqual("Foo", set.Name);
            Assert.AreEqual(1, set.Count);

            Assert.AreEqual(3, P("stamp set Foo n=3").Command.Count);
            Assert.AreEqual(3, P("stamp set Foo 3").Command.Count);
            Assert.IsFalse(P("stamp set Foo n=0").Ok);
            Assert.IsFalse(P("stamp set Foo n=1001").Ok);
            Assert.IsFalse(P("stamp set").Ok);
            Assert.AreEqual(AutoTestOp.StampErase, P("stamp erase Foo").Command.Op);
            Assert.IsFalse(P("stamp erase Foo extra").Ok);
            Assert.IsFalse(P("stamp nuke Foo").Ok);
        }

        [TestMethod]
        public void AssertStamp_ComparatorForms()
        {
            var none = P("assert stamp Foo").Command;
            Assert.AreEqual(AutoTestCmp.AtLeast, none.Cmp);
            Assert.AreEqual(1, none.Count);

            var eq = P("assert stamp Foo =2").Command;
            Assert.AreEqual(AutoTestCmp.Equal, eq.Cmp);
            Assert.AreEqual(2, eq.Count);

            var ge = P("assert stamp Foo >=4").Command;
            Assert.AreEqual(AutoTestCmp.AtLeast, ge.Cmp);
            Assert.AreEqual(4, ge.Count);

            Assert.AreEqual(0, P("assert stamp Foo =0").Command.Count);
            Assert.IsFalse(P("assert stamp Foo 2").Ok, "a bare number is not a comparator");
            Assert.IsFalse(P("assert stamp Foo <=2").Ok);
            Assert.IsFalse(P("assert stamp Foo =-1").Ok);
            Assert.IsFalse(P("assert stamp").Ok);
        }

        [TestMethod]
        public void AssertStep_GuideItem()
        {
            var s = P("assert step G s1 done").Command;
            Assert.AreEqual("G", s.GuideId);
            Assert.AreEqual("s1", s.StepRef);
            Assert.IsTrue(s.WantDone);
            Assert.IsFalse(P("assert step G 2 notdone").Command.WantDone);
            Assert.IsFalse(P("assert step G 2 maybe").Ok);
            Assert.IsFalse(P("assert step G 2").Ok);

            Assert.AreEqual(AutoTestOp.AssertGuide, P("assert guide G complete").Command.Op);
            Assert.IsFalse(P("assert guide G incomplete").Ok);

            var i = P("assert item 273 >=5").Command;
            Assert.AreEqual(273u, i.Wcid);
            Assert.AreEqual(5, i.Count);
            Assert.IsFalse(P("assert item abc").Ok);
            Assert.IsFalse(P("assert item -4").Ok);
            Assert.IsFalse(P("assert bogus").Ok);
        }

        [TestMethod]
        public void Goto_NpcStepLoc()
        {
            var n = P("goto npc 100").Command;
            Assert.AreEqual(100u, n.Wcid);
            Assert.AreEqual(0, n.PlacementIndex);
            Assert.IsFalse(n.PlacementIndexGiven);
            Assert.AreEqual(2, P("goto npc 100 2").Command.PlacementIndex);
            Assert.IsTrue(P("goto npc 100 2").Command.PlacementIndexGiven);
            Assert.IsFalse(P("goto npc 100 -1").Ok);

            var s = P("goto step G 0").Command;
            Assert.AreEqual(AutoTestOp.GotoStep, s.Op);
            Assert.AreEqual("0", s.StepRef);
            Assert.IsFalse(P("goto step G").Ok);

            var l = P("goto loc 0x7F7F0001 12.5 -3 4").Command;
            Assert.AreEqual(0x7F7F0001u, l.Cell);
            Assert.AreEqual(12.5f, l.X);
            Assert.AreEqual(-3f, l.Y);
            Assert.AreEqual(4f, l.Z);
            Assert.IsNull(l.Realm);
            Assert.AreEqual(0x7F7F0001u, P("goto loc 7F7F0001 1 2 3").Command.Cell, "bare digits are hex");
            Assert.AreEqual(9, P("goto loc 7F7F0001 1 2 3 9").Command.Realm);
            Assert.IsFalse(P("goto loc 7F7F0001 1 2").Ok);
            Assert.IsFalse(P("goto loc 7F7F0001 1 2 x").Ok);
            Assert.IsFalse(P("goto loc 7F7F0001 1 2 NaN").Ok);
            Assert.IsFalse(P("goto loc 7F7F0001 1 2 3 99999").Ok);
            Assert.IsFalse(P("goto player Bob").Ok, "no subcommand accepts a player name");
        }

        [TestMethod]
        public void GiveAndSpawn_CountBounds()
        {
            Assert.AreEqual(1, P("give 273").Command.Count);
            Assert.AreEqual(250, P("give 273 250").Command.Count);
            Assert.IsFalse(P("give 273 251").Ok);
            Assert.IsFalse(P("give 273 0").Ok);
            Assert.IsFalse(P("give 0").Ok);
            Assert.IsFalse(P("give").Ok);

            Assert.AreEqual(10, P("spawn 100 10").Command.Count);
            Assert.IsFalse(P("spawn 100 11").Ok);
            Assert.AreEqual(AutoTestOp.Spawn, P("spawn 100").Command.Op);
        }

        [TestMethod]
        public void Snapshot_InvAndStamps()
        {
            Assert.AreEqual(AutoTestOp.SnapshotInv, P("snapshot inv").Command.Op);
            Assert.IsFalse(P("snapshot inv G").Ok);
            Assert.IsNull(P("snapshot stamps").Command.Filter);
            Assert.AreEqual("Class", P("snapshot stamps Class").Command.Filter);
            Assert.IsFalse(P("snapshot stamps a b").Ok);
            Assert.IsFalse(P("snapshot").Ok);
        }

        [TestMethod]
        public void NoCommandCarriesAPlayerName()
        {
            // Every verb's reply name is distinct, and every typed command exposes no target field: the surface is the property list below.
            var props = typeof(AutoTestCommand).GetProperties().Select(p => p.Name).ToHashSet();

            foreach (var forbidden in new[] { "Player", "Target", "Character", "PlayerName" })
                Assert.IsFalse(props.Contains(forbidden), forbidden);

            var verbs = System.Enum.GetValues(typeof(AutoTestOp)).Cast<AutoTestOp>().Select(AutoTestArgs.VerbOf).ToList();
            Assert.AreEqual(verbs.Count, verbs.Distinct().Count());
            Assert.IsFalse(verbs.Contains("-"));
        }
    }
}
