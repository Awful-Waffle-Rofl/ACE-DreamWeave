using System.Linq;
using System.Reflection;

using ACE.Entity.Enum;
using ACE.Server.AutoTest;
using ACE.Server.Command;
using ACE.Server.Command.Handlers;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.AutoTest
{
    /// <summary>Parsing, routing and the usage string of the four verbs added after the first /test release: track, assert tracked, kill, goto set.</summary>
    [TestClass]
    public class AutoTestP1VerbParseTests
    {
        private static AutoTestParse P(string line) => AutoTestArgs.Parse(line.Split(' ', System.StringSplitOptions.RemoveEmptyEntries));

        // ---- track

        [TestMethod]
        public void Track_ParsesAGuideId_AndNone()
        {
            var g = P("#4 track TrainingAcademy").Command;
            Assert.AreEqual(AutoTestOp.Track, g.Op);
            Assert.AreEqual("track", g.Verb);
            Assert.AreEqual("TrainingAcademy", g.GuideId);
            Assert.IsFalse(g.None);
            Assert.AreEqual("4", g.Seq);

            var none = P("track NONE").Command;
            Assert.IsTrue(none.None);
            Assert.IsNull(none.GuideId);
        }

        [DataTestMethod]
        [DataRow("track")]
        [DataRow("track a b")]
        public void Track_RefusesAWrongArgumentCount_WithItsOwnVerbInTheError(string line)
        {
            var r = P(line);
            Assert.IsFalse(r.Ok);
            Assert.AreEqual("track", r.Verb);
        }

        // ---- assert tracked

        [TestMethod]
        public void AssertTracked_ParsesAGuideId_AndNone()
        {
            var g = P("assert tracked Foo").Command;
            Assert.AreEqual(AutoTestOp.AssertTracked, g.Op);
            Assert.AreEqual("assert-tracked", g.Verb);
            Assert.AreEqual("Foo", g.GuideId);

            Assert.IsTrue(P("assert tracked none").Command.None);
            Assert.IsNull(P("assert tracked none").Command.GuideId);
        }

        [DataTestMethod]
        [DataRow("assert tracked")]
        [DataRow("assert tracked a b")]
        public void AssertTracked_RefusesAWrongArgumentCount(string line)
        {
            var r = P(line);
            Assert.IsFalse(r.Ok);
            Assert.AreEqual("assert-tracked", r.Verb);
        }

        // ---- kill

        [TestMethod]
        public void Kill_ParsesWcid_DefaultOne_AndBothFormsOfN()
        {
            Assert.AreEqual(1, P("kill 1234").Command.Count);
            Assert.AreEqual(1234u, P("kill 1234").Command.Wcid);
            Assert.AreEqual(5, P("kill 1234 5").Command.Count);
            Assert.AreEqual(5, P("kill 1234 n=5").Command.Count);
            Assert.AreEqual(AutoTestOp.Kill, P("kill 1234").Command.Op);
            Assert.AreEqual("kill", P("kill 1234").Command.Verb);
        }

        [TestMethod]
        public void Kill_CapsNAtTwenty()
        {
            Assert.AreEqual(20, AutoTestArgs.MaxKill);
            Assert.IsTrue(P("kill 7 20").Ok);
            Assert.IsFalse(P("kill 7 21").Ok);
            Assert.IsFalse(P("kill 7 n=21").Ok);
            Assert.IsFalse(P("kill 7 0").Ok);
            Assert.IsFalse(P("kill 0").Ok);
            Assert.IsFalse(P("kill").Ok);
            Assert.AreEqual("kill", P("kill 7 99").Verb);
        }

        [TestMethod]
        public void SpawnAndGive_StillRefuseTheNPrefix_TheyAreUnchanged()
        {
            Assert.IsFalse(P("spawn 7 n=2").Ok);
            Assert.IsFalse(P("give 7 n=2").Ok);
            Assert.IsTrue(P("spawn 7 2").Ok);
        }

        // ---- goto set

        [TestMethod]
        public void GotoSet_ParsesGuideSetAndIndex_BothForms()
        {
            var a = P("#2 goto set TrainingAcademy academy").Command;
            Assert.AreEqual(AutoTestOp.GotoSet, a.Op);
            Assert.AreEqual("goto-set", a.Verb);
            Assert.AreEqual("TrainingAcademy", a.GuideId);
            Assert.AreEqual("academy", a.SetKey);
            Assert.AreEqual(0, a.PlacementIndex);
            Assert.IsFalse(a.PlacementIndexGiven);

            Assert.AreEqual(2, P("goto set G s i=2").Command.PlacementIndex);
            Assert.AreEqual(3, P("goto set G s 3").Command.PlacementIndex);
            Assert.IsTrue(P("goto set G s i=2").Command.PlacementIndexGiven);
        }

        [DataTestMethod]
        [DataRow("goto set")]
        [DataRow("goto set G")]
        [DataRow("goto set G s i=-1")]
        [DataRow("goto set G s i=x")]
        [DataRow("goto set G s 1 2")]
        public void GotoSet_RefusesBadArguments_WithItsOwnVerb(string line)
        {
            var r = P(line);
            Assert.IsFalse(r.Ok);
            Assert.AreEqual("goto-set", r.Verb);
        }

        [TestMethod]
        public void ExistingVerbs_StillParseTheSame()
        {
            Assert.AreEqual(AutoTestOp.GotoNpc, P("goto npc 5 1").Command.Op);
            Assert.AreEqual(AutoTestOp.AssertStep, P("assert step G s1 done").Command.Op);
            Assert.AreEqual("assert needs stamp, step, guide or item", P("assert nonsense").Error);
            Assert.AreEqual("goto needs npc, step, set, loc or item", P("goto nonsense").Error);
        }

        // ---- the gate comes first for every new verb

        [DataTestMethod]
        [DataRow("track G")]
        [DataRow("assert tracked none")]
        [DataRow("kill 5 2")]
        [DataRow("goto set G s")]
        public void ClosedGate_RepliesDisabled_ForTheNewVerbs_WithoutParsingOrEnqueueing(string line)
        {
            var replies = new System.Collections.Generic.List<string>();
            var enqueued = new System.Collections.Generic.List<AutoTestCommand>();

            AutoTestRouter.Route(("#8 " + line).Split(' '), () => false, replies.Add, enqueued.Add);

            Assert.AreEqual(1, replies.Count);
            Assert.AreEqual("@@T1 8 gate ERR disabled", replies[0]);
            Assert.AreEqual(0, enqueued.Count);
        }

        [TestMethod]
        public void OpenGate_EnqueuesTheNewVerbs()
        {
            var enqueued = new System.Collections.Generic.List<AutoTestCommand>();

            foreach (var line in new[] { "track G", "assert tracked none", "kill 5", "goto set G s" })
                AutoTestRouter.Route(line.Split(' '), () => true, _ => { }, enqueued.Add);

            CollectionAssert.AreEqual(new[] { AutoTestOp.Track, AutoTestOp.AssertTracked, AutoTestOp.Kill, AutoTestOp.GotoSet }, enqueued.Select(e => e.Op).ToArray());
        }

        [TestMethod]
        public void BadArguments_ReplyBadargs_UnderTheNewVerbName()
        {
            var replies = new System.Collections.Generic.List<string>();
            AutoTestRouter.Route(new[] { "#6", "kill", "7", "99" }, () => true, replies.Add, _ => { });

            Assert.AreEqual(1, replies.Count);
            StringAssert.StartsWith(replies[0], "@@T1 6 kill ERR badargs reason=");
        }

        // ---- the usage string names every new form

        [TestMethod]
        public void UsageString_NamesTheNewForms_AndStillTheOldOnes()
        {
            var attr = typeof(AutoTestCommands).GetMethods(BindingFlags.Public | BindingFlags.Static)
                .SelectMany(m => m.GetCustomAttributes<CommandHandlerAttribute>()).Single();

            foreach (var form in new[] { "track <guideId|none>", "assert tracked <guideId|none>", "kill <wcid> [n=1]", "goto set <guideId> <setKey> [i=0]",
                "ping", "reset quests", "stamp set", "assert stamp", "assert step", "assert guide", "assert item", "goto npc", "goto step", "goto loc",
                "give <wcid> [n]", "spawn <wcid> [n]", "snapshot inv", "snapshot stamps" })
                StringAssert.Contains(attr.Usage, form);
        }

        // ---- the weenie-type rule for kill

        [TestMethod]
        public void CanKill_AllowsCreaturesAndCows_AndNothingElse()
        {
            Assert.IsTrue(AutoTestGuard.CanKill(WeenieType.Creature));
            Assert.IsTrue(AutoTestGuard.CanKill(WeenieType.Cow));

            foreach (var type in new[] { WeenieType.Vendor, WeenieType.Portal, WeenieType.Generic, WeenieType.Chest, WeenieType.Door, WeenieType.LifeStone,
                WeenieType.Pet, WeenieType.CombatPet, WeenieType.Admin, WeenieType.Sentinel, WeenieType.Corpse, WeenieType.Container, WeenieType.Undef })
                Assert.IsFalse(AutoTestGuard.CanKill(type), type.ToString());
        }
    }
}
