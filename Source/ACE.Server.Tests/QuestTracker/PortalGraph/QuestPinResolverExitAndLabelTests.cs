using System.Linq;
using System.Text;

using ACE.Entity;
using ACE.Server.QuestTracker.Portals;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Portals.Fx;

namespace ACE.Server.Tests.QuestTracker.Portals
{
    /// <summary>
    /// Labels and failure answers of the resolver. The route-portal exit choice, hysteresis and "Entrance to X" label tests that
    /// lived here were retired with the routing itself: a pin now sits on its target and carries the caller's own label.
    /// </summary>
    [TestClass]
    public class QuestPinResolverExitAndLabelTests
    {
        private static QuestPinResult Resolve(PortalGraph g, Position target, Position player, string label = null, string step = null) =>
            new QuestPinResolver(() => g, new RouteCache()).Resolve(target, player, IsDungeon, label, step, null);

        [TestMethod]
        public void DifferentSpace_CarriesTheCallersLabel_NotAnEntranceLabel()
        {
            var r = Resolve(Graph(Edge(Holtburg, A, "Mine Door")), Pos(InCell(A)), Pos(OutCell(Shoushi)), label: "Find the miner", step: "Find the miner");

            Assert.AreEqual("Find the miner", r.Label);
            StringAssert.DoesNotMatch(r.Label, new System.Text.RegularExpressions.Regex("Entrance to"));
        }

        [TestMethod]
        public void DifferentSpace_StepTextIsNotAppended()
        {
            var r = Resolve(Graph(Edge(Holtburg, A, "Mine Door")), Pos(InCell(A)), Pos(OutCell(Shoushi)), label: "Miner", step: "Slay it");

            Assert.AreEqual("Miner", r.Label, "the old '(for: STEP)' suffix belonged to a route portal's label");
        }

        [TestMethod]
        public void DifferentSpace_LabelIsClampedTo64Bytes()
        {
            var r = Resolve(Graph(Edge(Holtburg, A)), Pos(InCell(A)), Pos(OutCell(Shoushi)), label: new string('T', 200));

            Assert.AreEqual(64, Encoding.UTF8.GetByteCount(r.Label));
        }

        [TestMethod]
        public void Label_MultibyteLabelIsCutOnACodePointBoundary()
        {
            // 3-byte characters and a surrogate pair (4 bytes): a cut inside either would leave an invalid string
            var name = string.Concat(Enumerable.Repeat("\u65e5\u672c\U0001F409", 12));
            var r = Resolve(Graph(Edge(Holtburg, A)), Pos(InCell(A)), Pos(OutCell(Shoushi)), label: name);

            Assert.IsTrue(Encoding.UTF8.GetByteCount(r.Label) <= 64, r.Label);
            Assert.IsFalse(r.Label.Any(c => c == '\uFFFD'));
            for (var i = 0; i < r.Label.Length; i++)
            {
                if (char.IsHighSurrogate(r.Label[i]))
                {
                    Assert.IsTrue(i + 1 < r.Label.Length && char.IsLowSurrogate(r.Label[i + 1]), "split surrogate pair");
                    i++;
                }
                else
                    Assert.IsFalse(char.IsLowSurrogate(r.Label[i]), "orphan low surrogate");
            }
        }

        [TestMethod]
        public void ClampUtf8_NeverSplitsACodePoint()
        {
            var s = "ab\U0001F409cd"; // the dragon is 4 bytes
            Assert.AreEqual("ab", QuestPinResolver.ClampUtf8(s, 5));
            Assert.AreEqual("ab\U0001F409", QuestPinResolver.ClampUtf8(s, 6));
            Assert.AreEqual("", QuestPinResolver.ClampUtf8(s, 0));
            Assert.AreEqual(s, QuestPinResolver.ClampUtf8(s, 100));
        }

        [TestMethod]
        public void Label_DirectPinLabelIsClampedToo()
        {
            var r = new QuestPinResolver(() => Graph(), new RouteCache())
                .Resolve(Pos(OutCell(Holtburg)), Pos(OutCell(Shoushi)), IsDungeon, new string('T', 200));
            Assert.AreEqual(64, Encoding.UTF8.GetByteCount(r.Label));
        }

        [TestMethod]
        public void GraphFailed_NoLongerMakesAnX_ThePinIsOnTheTarget()
        {
            var resolver = new QuestPinResolver(() => null, new RouteCache(), graphFailed: () => true);
            var r = resolver.Resolve(Pos(InCell(A)), Pos(OutCell(Holtburg)), IsDungeon);

            Assert.AreEqual(QuestPinMode.IndoorMarker, r.Mode);
            Assert.AreEqual(UnreachableReason.None, r.Reason);
            Assert.IsFalse(r.IsPending);
        }
    }
}
