using System;
using System.IO;
using System.Linq;

using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>Loads the guides committed under Content/quest-guides, so a shipped guide that fails lint fails a test.</summary>
    [TestClass]
    public class ShippedQuestGuidesTests
    {
        private static string FindGuidesFolder()
        {
            return ShippedGuides.Folder();
        }

        [TestMethod]
        public void ShippedGuides_LoadWithNoDiagnostics()
        {
            var c = QuestGuideCatalog.Load(FindGuidesFolder());

            Assert.AreEqual(0, c.DroppedFiles, string.Join("\n", c.Diagnostics));
            Assert.AreEqual(0, c.Diagnostics.Count, string.Join("\n", c.Diagnostics));
        }

        [TestMethod]
        public void SplittingGraelLow_NpcOnlySteps_PinTheNpcByWcid()
        {
            var c = QuestGuideCatalog.Load(FindGuidesFolder());
            var g = c.Get("SplittingGraelLow");

            Assert.IsNotNull(g, string.Join("\n", c.Diagnostics));

            var npcOnly = g.Steps.Where(s => s.Pin == null && s.Npc == 33875).ToList();

            Assert.IsTrue(npcOnly.Count > 0, "the guide has npc-only steps for 33875");

            foreach (var s in npcOnly)
                Assert.AreEqual(new ByWcidLocation(33875), s.EffectivePin, s.Id);
        }

        [TestMethod]
        public void TrainingAcademy_Loads_WithItsShape()
        {
            var c = QuestGuideCatalog.Load(FindGuidesFolder());
            var g = c.Get("TrainingAcademy");

            Assert.IsNotNull(g, string.Join("\n", c.Diagnostics));
            Assert.AreEqual(20, g.LandblockSets["academy"].Count);
            Assert.IsFalse(g.Steps.Any(s => s.Bypassable), "no step is bypassable: the side task is an optional GUIDED step");
            Assert.IsTrue(g.Steps.Single(s => s.Optional).Guided == true, "wasps is the one optional step, and it is guided (the Foreman pays XP)");
            Assert.AreEqual("wasps", g.Steps.Single(s => s.Optional).Id, "the Exit Token skip is not a guide step and the Library key step is required");
            Assert.IsTrue(g.Steps.Any(s => !s.Optional), "the main path is not optional");
        }

        [TestMethod]
        public void TrainingAcademy_StepTexts_FitTheDirectPinLabel_AndNoManualStepPrecedesAStampStep()
        {
            var g = QuestGuideCatalog.Load(FindGuidesFolder()).Get("TrainingAcademy");

            Assert.IsNotNull(g);

            // The pin label is the step text, cut back to a word boundary and ended with "..." when it is over 64 bytes
            // (QuestPinPlanner.DirectLabel). A longer text is allowed; what must hold is that the label the player sees is whole words within the cap.
            foreach (var s in g.Steps)
            {
                var label = ACE.Server.QuestTracker.QuestPinPlanner.DirectLabel(g, s);

                Assert.IsTrue(System.Text.Encoding.UTF8.GetByteCount(label) <= 64, s.Id + " pin label is over the 64-byte cap");

                if (System.Text.Encoding.UTF8.GetByteCount(s.Text) > 64 && !label.Equals(g.Giver?.Name, System.StringComparison.Ordinal))
                {
                    Assert.IsTrue(label.EndsWith("..."), s.Id + " label is cut, so it ends in an ellipsis");
                    var kept = label.Substring(0, label.Length - 3);
                    Assert.IsTrue(s.Text.StartsWith(kept, System.StringComparison.Ordinal) && s.Text[kept.Length] is ' ' or '.' or ',' or ';' or ':',
                        s.Id + " pin label would be cut mid-word: '" + label + "'");
                }
            }

            // A required manual step stays current until a later step is done, so its pin would point backwards (review F1).
            Assert.IsFalse(g.Steps.Any(s => !s.Optional && s.Done is ManualCondition), "no required step may be manual");
        }
    }
}
