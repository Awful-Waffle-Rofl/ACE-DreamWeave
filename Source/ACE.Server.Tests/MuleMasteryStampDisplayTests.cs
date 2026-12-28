using System;

using ACE.Server.Entity;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>The mastery stamp reads as the creature name in the notification; the stored quest name is untouched.</summary>
    [TestClass]
    public class MuleMasteryStampDisplayTests
    {
        [ClassInitialize]
        public static void ClassInit(TestContext _) => ThornsCloseRangeTests.EnsurePlayerTypeInitializable();

        private static string Names(uint wcid) => wcid switch
        {
            1003150 => "Mule Vendor",
            1004000 => "Drudge Prowler",
            _ => null,
        };

        [TestMethod]
        public void EarnedForm_ReadsAsTheCreatureName()
        {
            Assert.IsTrue(MuleMastery.TryDisplayName(MuleMastery.QuestName(1004000), Names, out var display));
            Assert.AreEqual("Mule Mastery: Drudge Prowler", display);
        }

        [TestMethod]
        public void DefaultForm_ReadsAsPlainMule()
        {
            Assert.IsTrue(MuleMastery.TryDisplayName("MuleMastery_1003150", Names, out var display));
            Assert.AreEqual("Mule Mastery: Mule", display);
            Assert.IsTrue(MuleMastery.TryDisplayName("MuleMastery_1003150", _ => null, out var noLookup));
            Assert.AreEqual("Mule Mastery: Mule", noLookup);
        }

        [TestMethod]
        public void UnknownWcid_FallsBack()
        {
            Assert.IsFalse(MuleMastery.TryDisplayName("MuleMastery_999", Names, out var display));
            Assert.IsNull(display);
        }

        [TestMethod]
        public void OtherQuestNames_AreUntouched()
        {
            foreach (var n in new[] { "SomeQuest", "mulemastery_1004000", "MuleMastery_", "MuleMastery_abc", "MuleMastery_01004000", "MuleMastery_-5", null })
                Assert.IsFalse(MuleMastery.TryDisplayName(n, Names, out _), n);
        }

        [TestMethod]
        public void StoredName_IsStillTheWcidForm()
        {
            Assert.AreEqual("MuleMastery_1003150", MuleMastery.QuestName(1003150));
        }

        [TestMethod]
        public void FormName_PrefersWeenie_ThenSavedLook_ThenNull()
        {
            Assert.AreEqual("Mule Vendor", Player.MuleStampFormName(1003150, new MuleFormLook(1003150, "Saved"), Names));
            Assert.AreEqual("Saved", Player.MuleStampFormName(77, new MuleFormLook(77, "Saved"), Names));
            Assert.IsNull(Player.MuleStampFormName(78, new MuleFormLook(77, "Saved"), Names));
            Assert.IsNull(Player.MuleStampFormName(78, null, Names));
        }

        [TestMethod]
        public void Message_UsesTheDisplayName_BothVariants()
        {
            MuleMastery.TryDisplayName(MuleMastery.QuestName(1004000), Names, out var display);

            Assert.AreEqual("You've earned a quest stamp: Mule Mastery: Drudge Prowler. (Account total: 13)",
                QuestStamps.EarnedMessage("MuleMastery_1004000", display, true, 13));
            Assert.AreEqual("You've earned a quest stamp: Mule Mastery: Drudge Prowler. Another character on your account already claimed this quest, so the account total is unchanged. (Account total: 13)",
                QuestStamps.EarnedMessage("MuleMastery_1004000", display, false, 13));
        }

        [TestMethod]
        public void Message_WithoutADisplayName_PrintsTheRawName()
        {
            Assert.AreEqual("You've earned a quest stamp: MuleMastery_1003150. (Account total: 13)",
                QuestStamps.EarnedMessage("MuleMastery_1003150", null, true, 13));
        }

        [TestMethod]
        public void ThrowingLookup_YieldsNullAndWarns_SoTheRawNameIsPrinted()
        {
            var warnings = new System.Collections.Generic.List<string>();

            var viaCache = Player.GuardedStampDisplayName("MuleMastery_1004000", () => null, _ => throw new InvalidOperationException("boom"), warnings.Add);
            var viaLook = Player.GuardedStampDisplayName("MuleMastery_1004000", () => throw new InvalidOperationException("boom2"), Names, warnings.Add);

            Assert.IsNull(viaCache);
            Assert.IsNull(viaLook);
            Assert.AreEqual(2, warnings.Count);
            StringAssert.Contains(warnings[0], "boom");

            Assert.AreEqual("You've earned a quest stamp: MuleMastery_1004000. (Account total: 3)",
                QuestStamps.EarnedMessage("MuleMastery_1004000", viaCache, true, 3));
        }

        [TestMethod]
        public void GuardedLookup_NamesAMasteryFormAndSkipsOthers()
        {
            Assert.AreEqual("Mule Mastery: Drudge Prowler", Player.GuardedStampDisplayName("MuleMastery_1004000", () => null, Names, null));
            Assert.IsNull(Player.GuardedStampDisplayName("SomeQuest", () => null, Names, null));
        }

        [TestMethod]
        public void ResolveMuleFormName_KeepsItsFormWcidFallback()
        {
            Assert.AreEqual("form 78", Player.ResolveMuleFormName(78, Names, new MuleFormLook(77, "Saved")));
            Assert.AreEqual("Saved", Player.ResolveMuleFormName(77, Names, new MuleFormLook(77, "Saved")));
            Assert.AreEqual("Drudge Prowler", Player.ResolveMuleFormName(1004000, Names, null));
        }

        [TestMethod]
        public void DisplayLookup_IsNoLoadAndGuarded()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_FightingMule.cs"), "internal string QuestStampDisplayName(");
            Assert.IsFalse(body.Contains("GetCachedWeenie"), "must not load from the world database");
            StringAssert.Contains(body, "MuleFormCacheLookup");
            StringAssert.Contains(body, "GuardedStampDisplayName(questName");
        }

        [TestMethod]
        public void Notification_BuildsItsLineThroughTheMapping()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_QuestStamps.cs"), "public void HandleQuestStampRowCreated(");
            StringAssert.Contains(body, "QuestStamps.EarnedMessage(questName, QuestStampDisplayName(questName), accountFirst, accountTotal)");
            Assert.AreEqual(1, System.Text.RegularExpressions.Regex.Matches(body, "QuestStampDisplayName").Count, "the display name is computed once, for the message only");

            // stored-name paths keep the raw name
            StringAssert.Contains(body, "accountStampedQuests.Add(questName)");
            StringAssert.Contains(body, "TryWriteQuestStampLedgerEntry(questName)");
            StringAssert.Contains(body, "CanEarnQuestStamp(questName,");

            var mule = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_FightingMule.cs"), "internal static string GuardedStampDisplayName(");
            StringAssert.Contains(mule, "MuleMastery.TryDisplayName(questName");
        }
    }
}
