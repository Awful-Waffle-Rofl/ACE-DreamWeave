using ACE.Entity.Enum.Properties;
using ACE.Server.Managers;
using ACE.Server.QuestTracker;
using ACE.Server.Tests.QuestStatus;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    [TestClass]
    public class QuestTrackerAcademyTests
    {
        // The real guide is Content/quest-guides/TrainingAcademy.json (draft PR #2528); a fixture catalog stands in.
        private static readonly QuestGuideCatalog WithAcademy = Catalog(Academy());
        private static readonly QuestGuideCatalog WithoutAcademy = Catalog(Guide("Other", new[] { Step("a", Stamp("A")) }));

        [TestMethod]
        public void AssignsTheAcademyGuide_WhenOnAndNotOlthoiAndGuidePresent()
        {
            foreach (var area in new[] { "Holtburg", "Shoushi", "Yaraq", "Sanamar" })
                Assert.AreEqual("v1|TrainingAcademy", QuestTrackerAcademy.PrimaryFor(area, true, WithAcademy), area);
        }

        [TestMethod]
        public void AssignsNothing_ForOlthoi_SettingOff_MissingGuide_OrNoCatalog()
        {
            Assert.IsNull(QuestTrackerAcademy.PrimaryFor("OlthoiLair", true, WithAcademy));
            Assert.IsNull(QuestTrackerAcademy.PrimaryFor("Holtburg", false, WithAcademy));
            Assert.IsNull(QuestTrackerAcademy.PrimaryFor("Holtburg", true, WithoutAcademy));
            Assert.IsNull(QuestTrackerAcademy.PrimaryFor("Holtburg", true, QuestGuideCatalog.Empty));
            Assert.IsNull(QuestTrackerAcademy.PrimaryFor("Holtburg", true, null));
        }

        [TestMethod]
        public void TheAssignedValue_ParsesAsTheAcademyPrimary()
        {
            Assert.AreEqual(PrimaryKind.Quest, QuestTrackerPrimary.Parse(QuestTrackerAcademy.PrimaryFor("Holtburg", true, WithAcademy), out var id));
            Assert.AreEqual("TrainingAcademy", id);
        }

        [TestMethod]
        public void Apply_OnABarePlayer_WritesTheAcademyPrimary_OnlyWhenTheSettingAndCatalogAllow()
        {
            DefaultPropertyManager.LoadDefaultProperties();

            var priorSetting = PropertyManager.GetBool("quest_tracker_academy_autoassign").Item;
            var priorCatalog = QuestGuideCatalog.Current;

            try
            {
                QuestGuideCatalog.SetCurrent(WithAcademy);

                PropertyManager.ModifyBool("quest_tracker_academy_autoassign", true);
                var on = QuestStatusPlayerKit.BarePlayer();
                QuestTrackerAcademy.Apply(on, "Holtburg");
                Assert.AreEqual("v1|TrainingAcademy", on.GetProperty(PropertyString.QuestTrackerPrimary));

                var olthoi = QuestStatusPlayerKit.BarePlayer();
                QuestTrackerAcademy.Apply(olthoi, "OlthoiLair");
                Assert.IsNull(olthoi.GetProperty(PropertyString.QuestTrackerPrimary));

                PropertyManager.ModifyBool("quest_tracker_academy_autoassign", false);
                var off = QuestStatusPlayerKit.BarePlayer();
                QuestTrackerAcademy.Apply(off, "Holtburg");
                Assert.IsNull(off.GetProperty(PropertyString.QuestTrackerPrimary), "setting off");

                PropertyManager.ModifyBool("quest_tracker_academy_autoassign", true);
                QuestGuideCatalog.SetCurrent(WithoutAcademy);
                var missing = QuestStatusPlayerKit.BarePlayer();
                QuestTrackerAcademy.Apply(missing, "Holtburg");
                Assert.IsNull(missing.GetProperty(PropertyString.QuestTrackerPrimary), "guide not in the catalog");
            }
            finally
            {
                QuestGuideCatalog.SetCurrent(priorCatalog);
                PropertyManager.ModifyBool("quest_tracker_academy_autoassign", priorSetting);
            }
        }

        [TestMethod]
        public void PlayerFactory_CallsApply_JustBeforeSuccess_WithNoReturnBetween()
        {
            // PlayerFactory.Create needs the dats and a database, so pin the single call by source.
            var dir = System.AppContext.BaseDirectory;
            while (dir != null && !System.IO.File.Exists(System.IO.Path.Combine(dir, "Source", "ACE.Server", "Factories", "PlayerFactory.cs")))
                dir = System.IO.Path.GetDirectoryName(dir);

            Assert.IsNotNull(dir, "repo root not found walking up from the test directory");
            var src = System.IO.File.ReadAllText(System.IO.Path.Combine(dir, "Source", "ACE.Server", "Factories", "PlayerFactory.cs")).Replace("\r\n", "\n");

            var call = src.IndexOf("QuestTrackerAcademy.Apply(player, starterArea.Name);");
            Assert.IsTrue(call > 0, "the Apply call is missing");

            var success = src.IndexOf("return CreateResult.Success;", call);
            Assert.IsTrue(success > call, "no success return after the call");

            var between = src.Substring(call, success - call);
            Assert.IsFalse(between.Contains("return "), "no early return between the assignment and the success return");
        }
    }
}
