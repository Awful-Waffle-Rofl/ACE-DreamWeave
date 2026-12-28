using System;
using System.Collections.Generic;
using System.IO;

using ACE.Server.Managers;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    [TestClass]
    public class FirstLevelUpNoticeTests
    {
        private const string Key = "first_level_up_notice_enabled";

        [TestMethod]
        public void ShouldShow_TruthTable()
        {
            Assert.IsTrue(FirstLevelUpNotice.ShouldShow(true, false, 1, 2), "positive control: all gates open");
            Assert.IsTrue(FirstLevelUpNotice.ShouldShow(true, false, 1, 5), "a multi-level jump out of level 1 still counts");
            Assert.IsFalse(FirstLevelUpNotice.ShouldShow(false, false, 1, 2), "setting off");
            Assert.IsFalse(FirstLevelUpNotice.ShouldShow(true, true, 1, 2), "already shown");
            Assert.IsFalse(FirstLevelUpNotice.ShouldShow(true, false, 2, 3), "veteran: level-up did not start at level 1");
            Assert.IsFalse(FirstLevelUpNotice.ShouldShow(true, false, 1, 1), "no level gained (first experience alone)");
        }

        [TestMethod]
        public void Lines_ExtraLineSelection()
        {
            CollectionAssert.AreEqual(new[] { FirstLevelUpNotice.Main }, new System.Collections.Generic.List<string>(FirstLevelUpNotice.Lines(20, 20)));
            CollectionAssert.AreEqual(new[] { FirstLevelUpNotice.Main, FirstLevelUpNotice.StrengthOnly }, new System.Collections.Generic.List<string>(FirstLevelUpNotice.Lines(10, 20)));
            CollectionAssert.AreEqual(new[] { FirstLevelUpNotice.Main, FirstLevelUpNotice.EnduranceOnly }, new System.Collections.Generic.List<string>(FirstLevelUpNotice.Lines(20, 10)));
            CollectionAssert.AreEqual(new[] { FirstLevelUpNotice.Main, FirstLevelUpNotice.Both }, new System.Collections.Generic.List<string>(FirstLevelUpNotice.Lines(10, 10)));
        }

        [TestMethod]
        public void Text_IsAsciiAndUnder255()
        {
            foreach (var s in new[] { FirstLevelUpNotice.Main, FirstLevelUpNotice.StrengthOnly, FirstLevelUpNotice.EnduranceOnly, FirstLevelUpNotice.Both })
            {
                Assert.IsTrue(s.Length < 255, s);
                foreach (var c in s)
                    Assert.IsTrue(c >= 32 && c < 127, "non-ASCII char in: " + s);
            }
        }

        [TestMethod]
        public void PopupText_JoinsWithBlankLine()
        {
            var lines = FirstLevelUpNotice.Lines(10, 20);
            Assert.AreEqual(FirstLevelUpNotice.Main + "\n\n" + FirstLevelUpNotice.StrengthOnly, FirstLevelUpNotice.PopupText(lines));
            Assert.AreEqual(FirstLevelUpNotice.Main, FirstLevelUpNotice.PopupText(FirstLevelUpNotice.Lines(15, 15)));
        }

        private static bool Run(bool enabled, bool shown, int startingLevel, int newLevel, uint str, uint end,
            Action latch, Action<string, IReadOnlyList<string>> send, Action<Exception> onError = null)
            => FirstLevelUpNotice.SendIfDue(enabled, shown, startingLevel, newLevel, str, end, latch, send, onError);

        [TestMethod]
        public void SendIfDue_Due_LatchesThenSendsPopupAndLines()
        {
            var order = new List<string>();
            string popup = null;
            IReadOnlyList<string> sent = null;

            var due = Run(true, false, 1, 2, 10, 20,
                () => order.Add("latch"),
                (p, l) => { order.Add("send"); popup = p; sent = l; });

            Assert.IsTrue(due);
            CollectionAssert.AreEqual(new[] { "latch", "send" }, order);
            Assert.AreEqual(FirstLevelUpNotice.Main + "\n\n" + FirstLevelUpNotice.StrengthOnly, popup);
            CollectionAssert.AreEqual(new[] { FirstLevelUpNotice.Main, FirstLevelUpNotice.StrengthOnly }, new List<string>(sent));
        }

        [TestMethod]
        public void SendIfDue_InnateValuesDriveTheExtraLine()
        {
            string popup = null;
            Run(true, false, 1, 2, 20, 10, () => { }, (p, l) => popup = p);
            Assert.AreEqual(FirstLevelUpNotice.Main + "\n\n" + FirstLevelUpNotice.EnduranceOnly, popup);

            Run(true, false, 1, 2, 10, 10, () => { }, (p, l) => popup = p);
            Assert.AreEqual(FirstLevelUpNotice.Main + "\n\n" + FirstLevelUpNotice.Both, popup);

            Run(true, false, 1, 2, 11, 9, () => { }, (p, l) => popup = p);
            Assert.AreEqual(FirstLevelUpNotice.Main, popup);
        }

        [TestMethod]
        public void SendIfDue_NotDue_RunsNeither()
        {
            var ran = false;
            Assert.IsFalse(Run(true, false, 2, 3, 10, 10, () => ran = true, (p, l) => ran = true), "veteran");
            Assert.IsFalse(Run(true, true, 1, 2, 10, 10, () => ran = true, (p, l) => ran = true), "already shown");
            Assert.IsFalse(Run(false, false, 1, 2, 10, 10, () => ran = true, (p, l) => ran = true), "setting off");
            Assert.IsFalse(ran);
        }

        [TestMethod]
        public void SendIfDue_SecondCallAfterLatch_SendsNothing()
        {
            var shown = false;
            var sends = 0;

            for (var i = 0; i < 2; i++)
                Run(true, shown, 1, 2, 10, 10, () => shown = true, (p, l) => sends++);

            Assert.IsTrue(shown);
            Assert.AreEqual(1, sends);
        }

        [TestMethod]
        public void SendIfDue_ThrowingSend_LatchStaysSet_ErrorReported_NothingPropagates()
        {
            var latched = false;
            Exception reported = null;

            var due = Run(true, false, 1, 2, 10, 10,
                () => latched = true,
                (p, l) => { Assert.IsTrue(latched, "latch must run before send"); throw new InvalidOperationException("fake send failure"); },
                ex => reported = ex);

            Assert.IsTrue(due);
            Assert.IsTrue(latched);
            Assert.IsInstanceOfType<InvalidOperationException>(reported);
        }

        [TestMethod]
        public void SendIfDue_ThrowingLatch_PropagatesAndNothingIsSent()
        {
            var sent = false;
            Assert.ThrowsExactly<InvalidOperationException>(() =>
                Run(true, false, 1, 2, 10, 10, () => throw new InvalidOperationException("save failed"), (p, l) => sent = true));
            Assert.IsFalse(sent, "no notice without a latch");
        }

        // A live Player cannot be built in this project (its constructor hits the auth database), so the Player-side
        // wiring is pinned by reading the source it is written in: what the Player half hands to the seam, and where
        // UpdateXpAndLevel calls it.
        private static string Source(string file)
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                var path = Path.Combine(dir.FullName, "Source", "ACE.Server", "WorldObjects", file);
                if (File.Exists(path))
                    return File.ReadAllText(path).Replace("\r\n", "\n");
                dir = dir.Parent;
            }
            Assert.Fail("Could not find " + file + " by walking up from " + AppContext.BaseDirectory);
            return null;
        }

        [TestMethod]
        public void PlayerHalf_ReadsInnateValuesAndTheSetting()
        {
            var src = Source("Player_FirstLevelUpNotice.cs");
            StringAssert.Contains(src, "Strength.StartingValue,");
            StringAssert.Contains(src, "Endurance.StartingValue,");
            Assert.IsFalse(src.Contains("NetworkStartingValue"), "innate means InitLevel, not the enlightenment/enhanced-folded value");
            StringAssert.Contains(src, "PropertyManager.GetBool(\"" + Key + "\").Item,");
            StringAssert.Contains(src, "FirstLevelUpNoticeShown = true;\n                    SaveBiotaToDatabase();");
        }

        [TestMethod]
        public void CheckForLevelup_CallsTheNoticeAfterTheLevelUpLine_AndUpdateXpAndLevelDoesNot()
        {
            var src = Source("Player_Xp.cs");

            var gain = src.IndexOf("private void UpdateXpAndLevel(", StringComparison.Ordinal);
            var level = src.IndexOf("private void CheckForLevelup()", StringComparison.Ordinal);
            Assert.IsTrue(gain >= 0 && level >= 0, "anchors present");

            // the old first-experience trigger is gone: a bare XP gain never sends the notice
            var gainBody = src.Substring(gain, src.IndexOf("private void UpdateXpAllegiance(", gain, StringComparison.Ordinal) - gain);
            Assert.IsFalse(gainBody.Contains("Notice"), "UpdateXpAndLevel must not send a notice on an experience gain");

            var levelBody = src.Substring(level);
            var levelUpBlock = levelBody.IndexOf("if (Level > startingLevel)", StringComparison.Ordinal);
            var levelLine = levelBody.IndexOf("new GameMessageSystemChat(message, ChatMessageType.Advancement), currentCredits);", StringComparison.Ordinal);
            var call = levelBody.IndexOf("SendFirstLevelUpNoticeIfDue(startingLevel ?? 1, Level ?? 1);", StringComparison.Ordinal);

            Assert.IsTrue(levelUpBlock >= 0 && levelLine >= 0, "level-up anchors present");
            Assert.IsTrue(call >= 0, "the hook call exists");
            Assert.IsTrue(call > levelUpBlock && call > levelLine, "notice goes inside the level-up block, after the level-up line");
            Assert.IsTrue(levelBody.IndexOf("var startingLevel = Level;", StringComparison.Ordinal) < levelUpBlock, "starting level captured before the loop");
        }

        [TestMethod]
        public void Setting_DefaultsTrue_AndSeededValueIsRead()
        {
            Assert.IsTrue(DefaultPropertyManager.DefaultBooleanProperties[Key].Item, "default is on");

            // GetBool on a key nothing has seeded falls through to the shard database, so seed the default first;
            // the value captured after seeding is the one restored.
            PropertyManager.ModifyBool(Key, DefaultPropertyManager.DefaultBooleanProperties[Key].Item);
            var before = PropertyManager.GetBool(Key).Item;
            try
            {
                PropertyManager.ModifyBool(Key, false);
                Assert.IsFalse(PropertyManager.GetBool(Key).Item);
                PropertyManager.ModifyBool(Key, true);
                Assert.IsTrue(PropertyManager.GetBool(Key).Item);
            }
            finally
            {
                PropertyManager.ModifyBool(Key, before);
            }
        }
    }
}
