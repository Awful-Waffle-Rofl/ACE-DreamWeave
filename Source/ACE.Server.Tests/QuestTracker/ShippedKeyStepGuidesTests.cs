using System.IO;
using System.Linq;

using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>
    /// The key steps of two shipped guides, read as shipped. A held item on a later required step carries every earlier required step, so a
    /// key step must never sit where a key that says nothing about it can tick it.
    /// </summary>
    [TestClass]
    public class ShippedKeyStepGuidesTests
    {
        private static readonly uint[] WornKeys = { 1421, 1422, 1423, 1424, 1425, 1426 };
        private const uint CarvedKey = 2617, SmallCarvedKey = 2618, SilveryKey = 3610, TortureKey = 28772;

        private static QuestGuideCatalog shipped;

        private static QuestGuide Guide(string id)
        {
            if (shipped == null)
            {
                var root = ShippedGuides.RepoRoot();
                Assert.IsNotNull(root, "Content/quest-guides not found walking up from the test directory");
                shipped = QuestGuideCatalog.Load(Path.Combine(root, "Content", QuestGuideCatalog.FolderName));
            }

            var guide = shipped.Get(id);
            Assert.IsNotNull(guide, id + " did not load: " + string.Join("\n", shipped.Diagnostics));
            return guide;
        }

        private static bool Done(QuestGuide g, FakeTrackerFacts facts, string stepId)
        {
            var index = g.Steps.ToList().FindIndex(s => s.Id == stepId);
            Assert.IsTrue(index >= 0, g.Id + " has no step " + stepId);
            return QuestTrackerEvaluator.Evaluate(g, facts).Steps[index].State == QuestStepState.Done;
        }

        private static FakeTrackerFacts Holding(params uint[] items)
        {
            var facts = new FakeTrackerFacts();

            foreach (var item in items)
                facts.Items(item, 1);

            return facts;
        }

        /// <summary>
        /// The shipped kill-or-key steps stay done after the key is used only because of their shape: an anyOf of kill and hasItem leaves and nothing
        /// else gets a latch row of its own. A nested or added leaf would silently stop the latch, so the shape is pinned here.
        /// </summary>
        [DataTestMethod]
        [DataRow("DarkIsleFlagging", "guardian")]
        [DataRow("DefenseOfZaikhalGold", "keys")]
        [DataRow("DefenseOfZaikhalSilver", "keys")]
        [DataRow("MukkirAspectOfGrael", "kurth")]
        [DataRow("ShadowAspectOfGrael", "count")]
        [DataRow("NinjaAcademy", "sapphirekey")]
        [DataRow("NinjaAcademy", "emeraldkey")]
        [DataRow("NinjaAcademy", "rubykey")]
        public void AShippedKillOrKeyStep_LatchesItsKeyHalfUnderItsOwnRow(string guideId, string stepId)
        {
            var g = Guide(guideId);
            var index = g.Steps.ToList().FindIndex(s => s.Id == stepId);
            Assert.IsTrue(index >= 0, guideId + " has no step " + stepId);

            var any = g.Steps[index].Done as AnyOfCondition;
            Assert.IsNotNull(any, "done is an anyOf");
            Assert.IsTrue(any.Children.Any(c => c is KillCondition), "a kill half");
            Assert.IsTrue(any.Children.Any(c => c is HasItemCondition), "a key half");
            Assert.IsTrue(any.Children.All(c => c is KillCondition or HasItemCondition), "and nothing else");

            Assert.IsTrue(g.IsLatchable(index), "the key half latches");
            StringAssert.EndsWith(g.LatchStamp(index), ":latch");
        }

        [TestMethod]
        public void SwordOfLostLight_TheSmallCarvedKeyAloneDoesNotTickTheHallsKeys()
        {
            var g = Guide("SwordOfLostLight");
            var facts = Holding(SmallCarvedKey);

            Assert.IsFalse(Done(g, facts, "keys"), "the Halls keys step");
            Assert.IsTrue(Done(g, facts, "carvedkey"), "the key that leads to it");
            Assert.IsTrue(Done(g, facts, "smallkey"));
        }

        [TestMethod]
        public void SwordOfLostLight_TheSixWornKeysDoNotHideTheCave()
        {
            var g = Guide("SwordOfLostLight");
            var facts = Holding(WornKeys);

            foreach (var id in new[] { "carvedkey", "smallkey", "keys" })
                Assert.IsFalse(Done(g, facts, id), id);
        }

        [TestMethod]
        public void SwordOfLostLight_AllTheHallsKeysTickEveryKeyStep()
        {
            var g = Guide("SwordOfLostLight");
            var facts = Holding(WornKeys.Append(SilveryKey).ToArray());

            foreach (var id in new[] { "carvedkey", "smallkey", "keys" })
                Assert.IsTrue(Done(g, facts, id), id);
        }

        [TestMethod]
        public void EleonorasHeart_TheTortureKeyStepIsTickedByItsKeyOrTheHeart_NotByTheNote()
        {
            var g = Guide("EleonorasHeart");

            var note = new FakeTrackerFacts();
            note.Stamp("EleonoraNote", 1, note.NowUnix);
            Assert.IsFalse(Done(g, note, "torturekey"), "the optional note carries nothing");
            Assert.IsFalse(Done(g, note, "heart"));

            var key = Holding(TortureKey);
            Assert.IsTrue(Done(g, key, "torturekey"));
            Assert.IsFalse(Done(g, key, "note"), "an optional step is never carried");
            Assert.IsFalse(Done(g, key, "heart"));

            var heart = new FakeTrackerFacts();
            heart.Stamp("eleonorasheart", 1, heart.NowUnix);
            Assert.IsTrue(Done(g, heart, "torturekey"), "the heart is behind that door");
        }
    }
}
