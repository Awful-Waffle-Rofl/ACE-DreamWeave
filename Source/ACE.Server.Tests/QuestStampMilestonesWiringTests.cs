using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// The quest stamp high-water carry-over on character deletion touches PlayerManager and the shard database, so its wiring is
    /// pinned by source shape (style of CopyCharOptionsWiringTests): the three delete paths call it, with the stamp floor, and the
    /// admin online path calls it before the player is logged off. Reads no PropertyManager key.
    /// </summary>
    [TestClass]
    public class QuestStampMilestonesWiringTests
    {
        private const string Call = "Player.CarryQuestStampHighWaterOnDelete(";

        private static string Read(string relative)
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);

            while (dir != null)
            {
                var candidate = Path.Combine(dir.FullName, relative.Replace('/', Path.DirectorySeparatorChar));

                if (File.Exists(candidate))
                    return File.ReadAllText(candidate);

                dir = dir.Parent;
            }

            Assert.Fail($"Could not find {relative} by walking up from {AppContext.BaseDirectory}.");
            return null;
        }

        private static int Count(string text, string needle) => Regex.Matches(text, Regex.Escape(needle)).Count;

        [TestMethod]
        public void CharacterDelete_CallsTheCarryWithTheFloor_AfterTheDeleteIsSaved()
        {
            var text = Read("Source/ACE.Server/Network/Handlers/CharacterHandler.cs");

            Assert.AreEqual(1, Count(text, Call));
            StringAssert.Contains(text, "Player.AccountStampFloor(session.Characters)");
            Assert.IsTrue(text.IndexOf("PlayerManager.HandlePlayerDelete(character.Id);", StringComparison.Ordinal) < text.IndexOf(Call, StringComparison.Ordinal),
                "the carry runs after the delete was saved and handled");
        }

        [TestMethod]
        public void AdminForcedDelete_CallsTheCarryOnBothBranches_BeforeLogOffAndSave()
        {
            var text = Read("Source/ACE.Server/Command/Handlers/CharacterCommands.cs");

            Assert.AreEqual(2, Count(text, Call));

            var first = text.IndexOf(Call, StringComparison.Ordinal);
            var second = text.IndexOf(Call, first + 1, StringComparison.Ordinal);

            Assert.IsTrue(first < text.IndexOf("player.Session.LogOffPlayer(true)", StringComparison.Ordinal), "online branch carries before the player is booted");
            Assert.IsTrue(second < text.IndexOf("DatabaseManager.Shard.SaveCharacter(character", StringComparison.Ordinal), "offline branch carries before the delete is saved");
        }

        [TestMethod]
        public void TheCarryNeverThrows_AndGuardsEachSurvivor()
        {
            var text = Read("Source/ACE.Server/WorldObjects/Player_QuestStamps.cs");
            var start = text.IndexOf("public static void CarryQuestStampHighWaterOnDelete(", StringComparison.Ordinal);
            var body = text.Substring(start, text.IndexOf("Called once per milestone rung crossed", start, StringComparison.Ordinal) - start);

            Assert.AreEqual(2, Count(body, "catch (Exception ex)"), "one try for the whole body and one per survivor");
            Assert.AreEqual(2, Count(body, "log.Error("));
        }
    }
}
