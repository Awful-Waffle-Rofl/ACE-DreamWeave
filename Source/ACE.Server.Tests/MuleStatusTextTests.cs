using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Server.Entity.AccountVault;

namespace ACE.Server.Tests
{
    /// <summary>Fighting Mules: the pure /mule status text, every line variant, strings verbatim from the spec.</summary>
    [TestClass]
    public class MuleStatusTextTests
    {
        [TestMethod]
        public void Normal_ShowsLevelBonusAndKills_AndNothingElse()
        {
            var lines = MuleStatusText.Lines("Lugian", 7, 1234, false, 30, 6, 12, 40, 3, true, 0);

            CollectionAssert.AreEqual(new[]
            {
                "Your Lugian mule is level 7 (1234 XP to level 8).",
                "Mule bonus for your account: +30 vault entries, +6 market listings (highest mule level 12).",
                "Monster kills: 40. Mule duel wins: 3.",
            }, lines.ToArray());
        }

        [TestMethod]
        public void AtCeiling_SaysHighestLevel()
        {
            var lines = MuleStatusText.Lines("Drudge", 275, 0, true, 1370, 274, 275, 1, 0, true, 0);

            Assert.AreEqual("Your Drudge mule is level 275, its highest level.", lines[0]);
            Assert.AreEqual(3, lines.Count);
        }

        [TestMethod]
        public void CannotFight_AddsTheNoAttacksLine()
        {
            var lines = MuleStatusText.Lines("Lugian", 1, 100, false, 0, 0, 1, 0, 0, false, 0);

            Assert.AreEqual(4, lines.Count);
            Assert.AreEqual("Your mule's form has no attacks, so it cannot fight or earn XP.", lines[3]);
        }

        [TestMethod]
        public void Blocked_AddsTheCanFightAgainLine()
        {
            var lines = MuleStatusText.Lines("Lugian", 1, 100, false, 0, 0, 1, 0, 0, true, 87);

            Assert.AreEqual(4, lines.Count);
            Assert.AreEqual("Your mule can fight again in 87 seconds.", lines[3]);
        }

        [TestMethod]
        public void CannotFightAndBlocked_ShowsBothInOrder()
        {
            var lines = MuleStatusText.Lines("Lugian", 1, 100, false, 0, 0, 1, 0, 0, false, 5);

            Assert.AreEqual(5, lines.Count);
            Assert.AreEqual("Your mule's form has no attacks, so it cannot fight or earn XP.", lines[3]);
            Assert.AreEqual("Your mule can fight again in 5 seconds.", lines[4]);
        }

        [TestMethod]
        public void NoDashesAnywhere()
        {
            var all = string.Join("\n", MuleStatusText.Lines("Lugian", 7, 1, false, 1, 1, 7, 1, 1, false, 9));

            Assert.IsFalse(all.Contains('\u2013') || all.Contains('\u2014'));
        }
    }
}
