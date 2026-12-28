using System.Text;

using ACE.Server.QuestTracker.Portals.Nav;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestTracker.Portals
{
    /// <summary>Nav step text. The same vectors live in Docs/WebClient/nav-route-v1.md and are tested identically on the web side.</summary>
    [TestClass]
    public class NavStepTextTests
    {
        [TestMethod]
        public void FormatDistance_vectors()
        {
            Assert.AreEqual("999 m", NavStepText.FormatDistance(999.4f));
            Assert.AreEqual("1.0 km", NavStepText.FormatDistance(999.5f));
            Assert.AreEqual("1.0 km", NavStepText.FormatDistance(999.6f));
            Assert.AreEqual("1.0 km", NavStepText.FormatDistance(1000f));
            Assert.AreEqual("1.0 km", NavStepText.FormatDistance(1049.99f));
            Assert.AreEqual("1.1 km", NavStepText.FormatDistance(1050f));
            Assert.AreEqual("1.2 km", NavStepText.FormatDistance(1234.5f));
            Assert.AreEqual("2 m", NavStepText.FormatDistance(1.5f));
            Assert.AreEqual("3 m", NavStepText.FormatDistance(2.5f));
            Assert.AreEqual("10.0 km", NavStepText.FormatDistance(9999.9f));
        }

        [TestMethod]
        public void FormatDistance_ignores_current_culture()
        {
            var old = System.Globalization.CultureInfo.CurrentCulture;
            try
            {
                System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
                Assert.AreEqual("1.2 km", NavStepText.FormatDistance(1234.5f));
                Assert.AreEqual("2/4 Take Portal to Holtburg (1.2 km)", NavStepText.Line(1, 4, "Take Portal to Holtburg", 1234.5f));
            }
            finally
            {
                System.Globalization.CultureInfo.CurrentCulture = old;
            }
        }

        [TestMethod]
        public void Line_vectors()
        {
            Assert.AreEqual("2/4 Take Portal to Holtburg (1.2 km)", NavStepText.Line(1, 4, "Take Portal to Holtburg", 1234.5f));
            Assert.AreEqual("1/3 Walk to Pin 2 (5 m)", NavStepText.Line(0, 3, "Walk to Pin 2", 4.5f));
            Assert.AreEqual("1/3 Walk to Pin 2", NavStepText.Line(0, 3, "Walk to Pin 2", 0.9f));
        }

        [TestMethod]
        public void Label_vectors()
        {
            Assert.AreEqual("Walk to Pin 2", NavStepText.Label(NavStepKind.Walk, NavStepFlags.None, "Pin 2"));
            Assert.AreEqual("Find Pin 2", NavStepText.Label(NavStepKind.Walk, NavStepFlags.Indoor, "Pin 2"));
            Assert.AreEqual("Take Portal to Holtburg", NavStepText.Label(NavStepKind.Portal, NavStepFlags.None, "Portal to Holtburg"));
            Assert.AreEqual("Take Gate (quest-gated)", NavStepText.Label(NavStepKind.Portal, NavStepFlags.Locked, "Gate"));
            Assert.AreEqual("Talk to Marae Lassel", NavStepText.Label(NavStepKind.Talk, NavStepFlags.None, "Marae Lassel"));
            Assert.AreEqual("Recall: /ls Lifestone", NavStepText.Label(NavStepKind.Recall, NavStepFlags.None, "/ls Lifestone"));
            Assert.AreEqual("Recall: /mp Marketplace", NavStepText.Label(NavStepKind.Recall, NavStepFlags.None, "/mp Marketplace"));
            Assert.AreEqual("Recall: /tn Town Network", NavStepText.Label(NavStepKind.Recall, NavStepFlags.None, "/tn Town Network"));
            Assert.AreEqual("Recall: /dn Drift Network", NavStepText.Label(NavStepKind.Recall, NavStepFlags.ToIndoor | NavStepFlags.NoWaypoint, "/dn Drift Network"));
            Assert.AreEqual("Use Stamped Mines Gem", NavStepText.Label(NavStepKind.Gem, NavStepFlags.None, "Stamped Mines Gem"));
        }

        [TestMethod]
        public void Locked_suffix_survives_64_byte_cut()
        {
            var label = NavStepText.Label(NavStepKind.Portal, NavStepFlags.Locked, new string('A', 100));
            Assert.AreEqual(64, Encoding.UTF8.GetByteCount(label));
            Assert.IsTrue(label.StartsWith("Take AAAA"));
            Assert.IsTrue(label.EndsWith(" (quest-gated)"));
            Assert.AreEqual("Take " + new string('A', 45) + " (quest-gated)", label);
        }

        [TestMethod]
        public void Multibyte_name_cut_never_splits_a_code_point()
        {
            // "e acute" is 2 bytes. 64 - 5 ("Take ") - 14 (suffix) = 45 bytes of name: 22 pairs (44 bytes), the 23rd would be 46.
            var e = "\u00e9";
            var label = NavStepText.Label(NavStepKind.Portal, NavStepFlags.Locked, new string('\u00e9', 40));
            Assert.AreEqual("Take " + string.Concat(System.Linq.Enumerable.Repeat(e, 22)) + " (quest-gated)", label);
            Assert.AreEqual(63, Encoding.UTF8.GetByteCount(label));

            // A 4-byte surrogate pair that does not fit is dropped whole.
            var pair = "\U0001F600";
            var walk = NavStepText.Label(NavStepKind.Walk, NavStepFlags.None, new string('A', 53) + pair);
            Assert.AreEqual("Walk to " + new string('A', 53), walk);
            Assert.AreEqual(61, Encoding.UTF8.GetByteCount(walk));
        }
    }
}
