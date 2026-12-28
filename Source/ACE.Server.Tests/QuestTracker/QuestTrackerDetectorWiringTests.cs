using System;
using System.IO;
using System.Text.RegularExpressions;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>
    /// Pins on the call sites a unit test cannot drive (a creature dying, a give, an emote): the detector hooks must exist, hand the
    /// right things to the right helper, and obey the write-path invariants. Source scans, in the style of the existing hook-site pins.
    /// </summary>
    [TestClass]
    public class QuestTrackerDetectorWiringTests
    {
        private static string ReadSource(string relative)
        {
            var dir = AppContext.BaseDirectory;

            while (dir != null && !File.Exists(Path.Combine(dir, relative)))
                dir = Path.GetDirectoryName(dir);

            Assert.IsNotNull(dir, relative + " not found walking up from the test directory");
            return File.ReadAllText(Path.Combine(dir, relative)).Replace("\r\n", "\n");
        }

        private static string Method(string src, string signature)
        {
            var start = src.IndexOf(signature, StringComparison.Ordinal);
            Assert.IsTrue(start >= 0, signature + " not found");
            var next = Regex.Match(src.Substring(start + signature.Length), @"\n        (public|private|internal|protected)[^\n]*\(");
            return next.Success ? src.Substring(start, signature.Length + next.Index) : src.Substring(start);
        }

        [TestMethod]
        public void Death_HandsTheKillToTheRecipientsOfKillCredit_ThroughTheirOwnQueues_WithoutTheFellowGate()
        {
            var death = ReadSource("Source/ACE.Server/WorldObjects/Creature_Death.cs");

            Assert.IsTrue(Regex.IsMatch(death, @"OnDeath_HandleKillTask\(KillQuest3, isPrimarySlot: false\);\s+(//[^\n]*\n\s*)*OnDeath_QuestTrackerKill\(\);"),
                "the hook sits right after the kill-task block, inside the once-per-death section");

            var hook = Method(death, "private void OnDeath_QuestTrackerKill()");

            StringAssert.Contains(hook, "HasKillDetector(wcid)", "the catalog-wide fast path comes first");
            Assert.IsTrue(hook.IndexOf("HasKillDetector", StringComparison.Ordinal) < hook.IndexOf("DamageHistory", StringComparison.Ordinal), "no per-kill cost for a creature no guide names");
            StringAssert.Contains(hook, "KillCreditRecipients.Resolve(");
            StringAssert.Contains(hook, "WithinRange(", "fellows in kill-task range");
            StringAssert.Contains(hook, "TryGetPetOwner()", "a pet's owner earns the credit");
            StringAssert.Contains(hook, "EnqueueAction(", "the write runs on the recipient's own thread");
            StringAssert.Contains(hook, "OnQuestTrackerKill(id)");
            Assert.IsFalse(hook.Contains("fellow_kt_killer"), "owner ruling: fellows in range are credited whether or not the killer tracks the guide");
            Assert.IsFalse(hook.Contains("QuestManager"), "the victim's thread must never write a player's quest registry");
        }

        [TestMethod]
        public void HandIn_IsHookedAtTheGiveAfterTheItemIsConsumed_AndAtTakeItemsSuccess()
        {
            var give = ReadSource("Source/ACE.Server/WorldObjects/Player_Inventory.cs");
            var m = Regex.Match(give, @"RemoveItemForGive\(item, itemFoundInContainer, itemWasEquipped, itemRootOwner, acceptAll \? amount : 1, out WorldObject itemToGive\)\)(?<body>.*?itemToGive\.Destroy\(\);)", RegexOptions.Singleline);

            Assert.IsTrue(m.Success, "the Give branch moved: re-find the hook site");
            var body = m.Groups["body"].Value;
            StringAssert.Contains(body, "QueueQuestTrackerHandIn(itemToGive.WeenieClassId, target.WeenieClassId)");
            Assert.IsTrue(body.IndexOf("QueueQuestTrackerHandIn", StringComparison.Ordinal) < body.IndexOf("itemToGive.Destroy();", StringComparison.Ordinal), "wcids are read before Destroy");

            var emote = ReadSource("Source/ACE.Server/WorldObjects/Managers/EmoteManager.cs");
            var take = emote.Substring(emote.IndexOf("case EmoteType.TakeItems:", StringComparison.Ordinal));
            take = take.Substring(0, take.IndexOf("case EmoteType.TeachSpell:", StringComparison.Ordinal));
            StringAssert.Contains(take, "player.QueueQuestTrackerHandIn(weenieItemToTake, WorldObject.WeenieClassId)");
            Assert.IsTrue(take.IndexOf("QueueQuestTrackerHandIn", StringComparison.Ordinal) > take.IndexOf("TryConsumeFromInventoryWithNetworking", StringComparison.Ordinal), "only after the items were actually taken");
        }

        [TestMethod]
        public void TheOnlyDetectorWriter_ErasesAndUpdates_AndNeverUsesSetQuestCompletions()
        {
            var src = ReadSource("Source/ACE.Server/WorldObjects/Player_QuestTracker.cs");
            var apply = Method(src, "internal void ApplyQuestTrackerDetectorWrites(");

            StringAssert.Contains(apply, "QuestTrackerReplies.IsEnabled()");
            StringAssert.Contains(apply, "QuestManager.Erase(write.Stamp)");
            StringAssert.Contains(apply, "QuestManager.Update(write.Stamp)");
            Assert.IsFalse(Regex.IsMatch(src, @"\.SetQuestCompletions\("), "it stores 0 for a name with no world row");

            // every QuestManager write in the file is inside the writer
            Assert.AreEqual(1, Regex.Matches(src, @"QuestManager\.Update\(").Count);
            Assert.AreEqual(1, Regex.Matches(src, @"QuestManager\.Erase\(").Count);
        }

        [TestMethod]
        public void TheHooks_RunOnThePlayersThread_AndTakeTheirStampNamesFromThePlanner()
        {
            var src = ReadSource("Source/ACE.Server/WorldObjects/Player_QuestTracker.cs");

            StringAssert.Contains(Method(src, "public void QueueQuestTrackerHandIn("), "EnqueueAction(");
            Assert.IsFalse(src.Contains("\"QuestTracker:"), "stamp names come only from QuestGuide.DetectorStamp");
            Assert.AreEqual(5, Regex.Matches(src, @"QuestTrackerDetectors\.PlanTracked\(").Count, "enter, kill, hand-in, talk and the step latches each plan through the pure planner, looking through wrapped steps");
            Assert.AreEqual(0, Regex.Matches(src, @"QuestTrackerDetectors\.Plan\(").Count, "no site plans the tracked guide alone: a wrapped step's sub-steps would never progress");
        }

        [TestMethod]
        public void Guide_BuildsDerivedNamesInExactlyOnePlace()
        {
            var guide = ReadSource("Source/ACE.Server/QuestTracker/QuestGuide.cs");

            Assert.AreEqual(1, Regex.Matches(guide, @"\$""\{DetectorStampPrefix\}").Count);

            foreach (var file in new[]
            {
                "Source/ACE.Server/QuestTracker/QuestTrackerDetectors.cs", "Source/ACE.Server/QuestTracker/QuestTrackerEvaluator.cs",
                "Source/ACE.Server/QuestTracker/QuestTrackerFeed.cs", "Source/ACE.Server/WorldObjects/Creature_Death.cs",
            })
                Assert.IsFalse(ReadSource(file).Contains("\"QuestTracker:"), file + " builds a derived name by hand");
        }
    }
}
