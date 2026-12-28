using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;

using ACE.Entity.Enum.Properties;
using ACE.Server.QuestStatus;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestStatus
{
    /// <summary>
    /// QuestStatusEvaluator over the REAL ace_world emote rows of NPCs from the hand-labelled quest-status sample
    /// (labelled-sample.tsv, audit v2): each expectation is the reviewer's label for that state. States use the
    /// audit's notation (see <see cref="RetailNpcFixture.Facts"/>); emote ids in the comments are ace_world set ids.
    /// </summary>
    [TestClass]
    public class QuestStatusRetailNpcTests
    {
        private static QuestMarker Eval(uint wcid, string state, string overlay = null)
        {
            var npc = RetailNpcFixture.Npcs[wcid];
            var spec = overlay == null ? null : QuestIndicatorSpec.Parse(overlay);

            return QuestStatusEvaluator.Evaluate(npc.Emotes, RetailNpcFixture.Facts(state), spec, npc.AllowGive).Status;
        }

        // ---- R2: a quest write with no award, reached through a hand-in, is TurnIn (owner Q3) ----

        [TestMethod]
        public void Andrilos73051_ShowingTheSketch_OnlyAdvances_IsTurnIn()
        {
            // Refuse 32591 (64580) -> InqQuest AndrilosAccused fails -> 64590: three StampQuest, no award.
            Assert.AreEqual(QuestMarker.TurnIn, Eval(73051, "hold:32591:x1"));
        }

        /// <summary>The QuestIndicator value the shipped unit patches/andrilos_quest_indicator_off writes on 73051.</summary>
        private static string ShippedAndrilosOverlay()
        {
            var assembly = Assembly.GetExecutingAssembly();
            using var stream = assembly.GetManifestResourceStream("andrilos_quest_indicator_off.sql");
            Assert.IsNotNull(stream, "the unit is embedded from Content/sql/patches");
            var sql = new StreamReader(stream).ReadToEnd();

            var matches = Regex.Matches(sql, @"INSERT INTO `weenie_properties_string` \(`object_Id`, `type`, `value`\) VALUES \((\d+), (\d+), '([^']*)'\)");
            Assert.AreEqual(1, matches.Count, "the unit writes exactly one string row");
            Assert.AreEqual("73051", matches[0].Groups[1].Value);
            Assert.AreEqual(((int)PropertyString.QuestIndicator).ToString(), matches[0].Groups[2].Value);

            return matches[0].Groups[3].Value;
        }

        [TestMethod]
        public void Andrilos73051_Fresh_IsAvailable_AndTheShippedOverlayTurnsItOff()
        {
            // 64586 InqQuest AndrilosShownSketch fails -> 64589 StampQuest AndrilosLives, a flavour flag. The evaluator
            // cannot tell flavour from progress, so the content overlay (PropertyString 9036) does.
            var overlay = ShippedAndrilosOverlay();

            Assert.AreEqual(QuestIndicatorMode.Off, QuestIndicatorSpec.Parse(overlay).Mode);
            Assert.AreEqual(QuestMarker.Available, Eval(73051, "fresh-L1"), "control: the evaluator alone offers");
            Assert.AreEqual(QuestMarker.None, Eval(73051, "fresh-L1", overlay));
            Assert.AreEqual(QuestMarker.None, Eval(73051, "hold:32591:x1", overlay), "R14: mode=off");
        }

        [TestMethod]
        public void AunGehaua11200_RingingTheBell_OnlyStamps_IsTurnIn()
        {
            // Give 11019 (33315) -> InqQuest RingQuest01 fails -> 33324: world events + StampQuest RingQuest01, no award.
            // R2: the hand-in only advances a quest: green (owner Q3, the bell ringer).
            Assert.AreEqual(QuestMarker.TurnIn, Eval(11200, "hold:11019:x1"));
        }

        // ---- A2 (with A1): a satisfied InqQuest on an owned, held quest is a turn-in gate ----

        [TestMethod]
        public void Aisley38738_DeliveryDone_IsTurnIn()
        {
            // 57268 InqQuest TaskDIDelivery succeeds -> 57267: ribbons, XP, luminance, tokens.
            Assert.AreEqual(QuestMarker.TurnIn, Eval(38738, "quest:TaskDIDelivery:solved1"));
        }

        [TestMethod]
        public void ScrollOfScytheWarding28312_HizkRiBeaten_IsTurnIn()
        {
            // 21816 InqQuest HizkRiBeaten succeeds -> 21815: four Scythe Ward scrolls.
            Assert.AreEqual(QuestMarker.TurnIn, Eval(28312, "quest:HizkRiBeaten:solved1"));
        }

        [TestMethod]
        public void Emissary37042_AerbaxShadowDefeated_IsTurnIn()
        {
            // 38164 InqQuest aerbaxshadowdefeated succeeds -> 38149 -> 38165: XP, luminance, title, notes, rewards.
            Assert.AreEqual(QuestMarker.TurnIn, Eval(37042, "quest:aerbaxshadowdefeated:solved1"));
        }

        [TestMethod]
        public void RitualStatues53206And53208_AdvanceTheRitual_AreTurnIn()
        {
            // 81330 / 81340 InqQuest succeeds on a flag the statue erases (a turn-in gate) -> 81329 / 81339: EraseQuest +
            // StampQuest, no award. R2: a state-changing write in a turn-in context is green.
            Assert.AreEqual(QuestMarker.TurnIn, Eval(53206, "quest:viridianRitual2:solved1"));
            Assert.AreEqual(QuestMarker.TurnIn, Eval(53208, "quest:viridianRitual1:solved1"));
        }

        // ---- A3: a Give behind a quest check, outside a hand-in, with no held owned quest, is Available ----

        [TestMethod]
        public void Aisley38738_Fresh_TalkHandsOutTheFin_IsAvailable()
        {
            // 57265 -> 57268 InqQuest TaskDIDelivery fails -> 57269 Give 38612 Altered Dark Remoran Fin, no stamp.
            Assert.AreEqual(QuestMarker.Available, Eval(38738, "fresh-L1"));
        }

        [TestMethod]
        public void AunGehaua11200_RepeatBell_TitleWithTheBellHandedBack_IsNotTurnIn()
        {
            // RingQuest01 held on cooldown: Give 11019 (33315) -> InqQuest succeeds -> 33319: AddCharacterTitle 137 and
            // Give 11019, the entry item back. A rejection with a mocking title, not a payout.
            Assert.AreNotEqual(QuestMarker.TurnIn, Eval(11200, "hold:11019:x1+quest:RingQuest01:cooldown"));
        }

        // ---- A2 needs a flag the NPC ERASES: a stamped-only flag never clears, so it is no turn-in gate ----

        [DataTestMethod]
        [DataRow(72262u, "quest:FreedJester:solved1", QuestMarker.TurnIn, DisplayName = "72262 Jester: FreedJester leads to the Boot set, which awards title 577 (R3)")]
        [DataRow(72263u, "quest:JesterFree0308:cooldown", QuestMarker.TurnIn, DisplayName = "72263 Jester: JesterFree0308 on cooldown leads to the set that awards title 577 (R3)")]
        [DataRow(38034u, "quest:FirstTalkWithRoderick:solved1", QuestMarker.InProgress, DisplayName = "38034 Roderick: FirstTalkWithRoderick leads to a replacement Give of 5642 (R4 exclusion; grey: other stamps left)")]
        public void StampedOnlyFlag_IsNoTurnInGate(uint wcid, string state, QuestMarker expected)
        {
            // The stamped-only flag is no turn-in gate (A2). What the branch behind it holds decides: a title award
            // outside a hand-in is green (R3); a Give past an owned, held quest is a replacement, not an offer (R4
            // exclusion), and a quest giver with stamps left is grey.
            Assert.AreEqual(expected, Eval(wcid, state));
        }

        // ---- owner's general rule (2026-12-01), on real rows ----

        [TestMethod]
        public void TanadaHanTu87704_Fresh_PaysOnTalk_IsTurnIn()
        {
            // 65200 Use: Give 40326, AwardXP 97449430, title 667, erase Started, stamp Completed. R3: talking pays.
            Assert.AreEqual(QuestMarker.TurnIn, Eval(87704, "fresh-L1"));
        }

        [TestMethod]
        public void BlueLever52071_Fresh_AndMidSequence_AreAvailable()
        {
            // 79887 Use: StampQuest ColoredPortalLeverPull (max 5) ungated, then InqQuestSolves @4-4.
            Assert.AreEqual(QuestMarker.Available, Eval(52071, "fresh-L1"), "R8: never held");
            Assert.AreEqual(QuestMarker.Available, Eval(52071, "quest:ColoredPortalLeverPull:solved2"), "R9: 2 of 5, solvable now");
        }

        [TestMethod]
        public void EyeOfTheWatcher27941_Fresh_IsAvailable()
        {
            // 21672 Use: StampQuest HizkRiEye1 (max 1) ungated. R8.
            Assert.AreEqual(QuestMarker.Available, Eval(27941, "fresh-L1"));
        }

        [TestMethod]
        public void HoltburgGuideRufina44890_Fresh_IsTurnIn()
        {
            // 62049 InqQuest ToTheBarkeep fails -> 62053: stamps and a 7000 skill XP award. R3.
            Assert.AreEqual(QuestMarker.TurnIn, Eval(44890, "fresh-L1"));
        }

        [TestMethod]
        public void MarcusManfried40996_Fresh_IsTurnIn()
        {
            // 59221 InqQuest MaruunWeek3Done fails -> 59223 stamps, InqOwnsItems 41024 fails -> 59225: AwardXP 750000. R3.
            Assert.AreEqual(QuestMarker.TurnIn, Eval(40996, "fresh-L1"));
        }

        [TestMethod]
        public void RunWardenOfEnlightenment32443_Fresh_IsAvailable()
        {
            // 36421 Use: Give 22377 (Run Gem of Enlightenment), no quest anywhere. R5 (owner ruling 2026-12-10): a
            // Give outside a turn-in context is a start or step, never the completion, so yellow, not green.
            Assert.AreEqual(QuestMarker.Available, Eval(32443, "fresh-L1"));
        }

        [TestMethod]
        public void FrestGreelving22088_Fresh_IsAvailable()
        {
            // 48138 InqQuest GAVEEVILCOUCH fails -> 48145 NULLIFIEDSARCOPHAGUS fails -> 48146 TALKEDTOOWNER fails ->
            // 48147: StampQuest TALKEDTOOWNER and Give 22091. R4: a quest-gated Give outside a hand-in.
            Assert.AreEqual(QuestMarker.Available, Eval(22088, "fresh-L1"));
        }

        // ---- titles are awards ----

        [TestMethod]
        public void AunMaerirea27265_TitleForTheToken_IsTurnIn()
        {
            // Give 27270 (33771): AddCharacterTitle 19 and nothing else.
            Assert.AreEqual(QuestMarker.TurnIn, Eval(27265, "hold:27270:x1"));
        }

        // ---- kill-task progress through InqQuest on a counter below its solve limit ----

        [TestMethod]
        public void RoyalGuard46017_KillTask_Fresh_IsAvailable()
        {
            // 62370 InqQuestSolves fails -> 62372 SetQuestCompletions 0 arms the counter.
            Assert.AreEqual(QuestMarker.Available, Eval(46017, "fresh-L1"));
        }

        [TestMethod]
        public void RoyalGuard46017_KillTask_OneOf25_IsInProgress()
        {
            // 62370 InqQuestSolves min 1 passes -> 62368 InqQuest @KillTaskCompleted fails (1 of max 25, CanSolve) ->
            // 62371 "killed 1 of 25". The success branch 62369 pays, so this is a started task with kills left.
            Assert.AreEqual(QuestMarker.InProgress, Eval(46017, "quest:KillTaskTouTouShadows0812:solved1"));
        }

        [TestMethod]
        public void RoyalGuard46017_KillTask_AtTheGoal_IsTurnIn()
        {
            // 25 of 25: max solves reached, so InqQuest succeeds -> 62369: XP, luminance, notes, trade note.
            Assert.AreEqual(QuestMarker.TurnIn, Eval(46017, "quest:KillTaskTouTouShadows0812:solved25"));
        }

        [TestMethod]
        public void RoyalGuard46017_KillTask_OnTheCompletedCooldown_IsGrey_AndFlipsToAvailable()
        {
            // KillTaskTouTouShadowsCompleted0812 (min_Delta 72000) held and on cooldown, counter erased -> 62366 InqQuest
            // succeeds -> 62367 "return later". The task can be taken again at expiry: grey now, yellow then.
            var npc = RetailNpcFixture.Npcs[46017];
            var facts = RetailNpcFixture.Facts("fresh-L1");
            facts.Row("KillTaskTouTouShadowsCompleted0812", 1, lastCompleted: RetailNpcFixture.NowUnix - 10);

            var result = QuestStatusEvaluator.Evaluate(npc.Emotes, facts, null, npc.AllowGive);

            Assert.AreEqual(QuestMarker.InProgress, result.Status);
            Assert.AreEqual(RetailNpcFixture.NowUnix - 10 + 72000, result.FlipAtUnix);
            Assert.AreEqual(QuestMarker.Available, result.FlipStatus);
        }

        // ---- owner ruling on real rows: Academy Sentry 30994 ----

        [TestMethod]
        public void AcademySentry30994_Fresh_IsGrey_Done_IsNone_WithTheOrb_IsTurnIn()
        {
            // Use 51605 only talks (the task text). The orb Give 29336 (51604) -> pick_coat_color -> finalize_give 51616:
            // portal gem, XP and StampQuest SentryTaskComplete (max_Solves 1). Fresh, the stamp is unreached: grey.
            Assert.AreEqual(QuestMarker.InProgress, Eval(30994, "fresh-L1"));
            Assert.AreEqual(QuestMarker.None, Eval(30994, "quest:SentryTaskComplete:solved1"), "its only stamp is at max solves");
            Assert.AreEqual(QuestMarker.TurnIn, Eval(30994, "hold:29336:x1"));
        }

        // ---- regression: every sampled NPC labelled green, in its best state ----

        [DataTestMethod]
        [DataRow(34820u, "quest:gurukbasherkillcount:many40", DisplayName = "34820 Shiruuk")]
        [DataRow(88434u, "hold:88428:x1", DisplayName = "88434 Halaetan Altar")]
        [DataRow(11372u, "hold:11374:x1", DisplayName = "11372 Aun Bernawa")]
        [DataRow(9495u, "hold:34276:x1", DisplayName = "9495 Aluvian High-Stakes Gamesmaster")]
        [DataRow(23336u, "hold:263:x1", DisplayName = "23336 Tackle Master")]
        [DataRow(40461u, "hold:40457:x10", DisplayName = "40461 Devon the Collector")]
        [DataRow(28683u, "hold:29266:x1", DisplayName = "28683 Nawamara Dia")]
        [DataRow(31284u, "hold:31286:x1", DisplayName = "31284 Jin Ghao")]
        [DataRow(26457u, "hold:13222:x1", DisplayName = "26457 Ulgrim the Unappreciated")]
        [DataRow(27265u, "quest:TotalGolemGlacialMargraveDead:many10", DisplayName = "27265 Aun Maerirea")]
        [DataRow(34746u, "hold:87756:x1", DisplayName = "34746 Eastern Pedestal")]
        [DataRow(34914u, "hold:34945:x1", DisplayName = "34914 Golem Constructor")]
        [DataRow(37065u, "hold:36747:x1", DisplayName = "37065 Emissary of Asheron")]
        [DataRow(30994u, "hold:29336:x1", DisplayName = "30994 Sentry")]
        [DataRow(25790u, "hold:25798:x1", DisplayName = "25790 Nip")]
        public void SampledCorrectGreens_StayTurnIn(uint wcid, string bestState)
        {
            Assert.AreEqual(QuestMarker.TurnIn, Eval(wcid, bestState));
        }

        [TestMethod]
        public void Fixture_HoldsEveryNpcItNames()
        {
            foreach (var wcid in new uint[] { 73051, 11200, 38738, 28312, 37042, 53206, 53208, 27265, 46017, 34820, 88434, 11372, 9495, 23336, 40461, 28683, 31284, 26457, 34746, 34914, 37065, 30994, 25790, 72262, 72263, 38034, 87704, 52071, 27941, 44890, 40996, 32443, 22088 })
                Assert.IsTrue(RetailNpcFixture.Npcs.TryGetValue(wcid, out var npc) && npc.Emotes.Count > 0, wcid.ToString());

            Assert.AreEqual(25, RetailNpcFixture.Quests.Single(q => q.Name == "KillTaskTouTouShadows0812").MaxSolves, "the real world row");
        }
    }
}
