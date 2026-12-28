using System.Collections.Generic;
using System.Linq;

using ACE.Entity.Enum;
using ACE.Entity.Models;
using ACE.Server.QuestStatus;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestStatus
{
    /// <summary>
    /// QuestStatusEvaluator over hand-built emote trees. The three retail shapes copy the ace_world rows of
    /// wcids 34037, 38080 and 38347 (read from the local ace_world on 2026-11-30): same categories, emote types,
    /// quest keys, min/max, wcids and order; Tell text shortened.
    /// </summary>
    [TestClass]
    public class QuestStatusEvaluatorTests
    {
        private static QuestMarker Eval(ICollection<PropertiesEmote> emotes, FakeQuestFacts facts, QuestIndicatorSpec spec = null)
            => QuestStatusEvaluator.Evaluate(emotes, facts, spec).Status;

        // ---- kill task, shaped like 34037 ----

        private const string KillTask = "KillTaskRuschk_0301";
        private const uint IceTotem = 87220;

        private static List<PropertiesEmote> KillTaskNpc() => E.List(
            E.Give(IceTotem,
                E.A(EmoteType.TurnToTarget), E.Tell(), E.A(EmoteType.AwardXP, amount64: 8_700_000), E.Tell(), E.Erase(KillTask), E.Erase("ReceivedSmallIceTotem")),
            E.Use(E.A(EmoteType.TurnToTarget), E.InqSolves(KillTask + "@1-29", 1, 29)),
            E.On(EmoteCategory.QuestSuccess, KillTask + "@1-29", E.Tell("busy?")),
            E.On(EmoteCategory.QuestSuccess, KillTask + "@30", E.Tell("got the totem?")),
            E.On(EmoteCategory.QuestFailure, KillTask + "@1-29", E.InqSolves(KillTask + "@30", 30, int.MaxValue)),
            E.On(EmoteCategory.QuestFailure, KillTask + "@30", E.Tell(), E.Tell(), E.Tell(), E.A(EmoteType.SetQuestCompletions, KillTask, amount: 0)));

        [TestMethod]
        public void KillTask_FreshCharacter_IsAvailable()
        {
            var facts = new FakeQuestFacts().WorldQuest(KillTask);

            Assert.AreEqual(QuestMarker.Available, Eval(KillTaskNpc(), facts));
        }

        [TestMethod]
        public void KillTask34037_PartwayThrough_IsGrey()
        {
            // 34037 has no hand-in gate on its Use tree: the @1-29 branch only talks, and the reward sits behind the
            // totem Give entry. The walk finds nothing, but the NPC stamps the kill task, which is started and not
            // finished: grey (owner ruling, quest givers always carry a marker).
            var facts = new FakeQuestFacts().WorldQuest(KillTask).Row(KillTask, 12);

            Assert.AreEqual(QuestMarker.InProgress, Eval(KillTaskNpc(), facts));
        }

        [TestMethod]
        public void KillTask34037_AllKills_WithoutTotem_IsGrey_AndWithTotem_IsTurnIn()
        {
            var facts = new FakeQuestFacts().WorldQuest(KillTask).Row(KillTask, 30);
            var npc = KillTaskNpc();

            Assert.AreEqual(QuestMarker.InProgress, Eval(npc, facts), "the @30 success branch only talks; the NPC still stamps the task: grey");

            facts.AddToPack(IceTotem, 1);

            Assert.AreEqual(QuestMarker.TurnIn, Eval(npc, facts), "handing the totem in reaches AwardXP from a Give entry");
        }

        [TestMethod]
        public void KillTask_DependencySets_NameTheQuestsAndTheTotem()
        {
            var result = QuestStatusEvaluator.Evaluate(KillTaskNpc(), new FakeQuestFacts().WorldQuest(KillTask), null);

            CollectionAssert.AreEquivalent(new[] { KillTask, "ReceivedSmallIceTotem" }, result.QuestDependencies.ToList());
            CollectionAssert.AreEquivalent(new[] { IceTotem }, result.WcidDependencies.ToList());
        }

        // ---- item turn-in, shaped like 38080 ----

        private const string RingQuest = "ringofremembranceturnedin";
        private const uint Ring = 38081;
        private const uint Mnemosyne = 38082;

        private static List<PropertiesEmote> RingNpc() => E.List(
            E.Refuse(Mnemosyne, E.A(EmoteType.TurnToTarget), E.Tell("bring it to your masters")),
            E.Give(Ring, E.A(EmoteType.TurnToTarget), E.Tell(), E.GiveItem(Mnemosyne), E.GiveItem(38083), E.Stamp(RingQuest)),
            E.Use(E.A(EmoteType.TurnToTarget), E.InqQuest(RingQuest)),
            E.On(EmoteCategory.QuestSuccess, RingQuest, E.Tell("you have it")),
            E.On(EmoteCategory.QuestFailure, RingQuest, E.Tell("find the ring"), E.Tell()));

        [TestMethod]
        public void RingTurnIn_HoldingTheRing_IsTurnIn()
        {
            var facts = new FakeQuestFacts().WorldQuest(RingQuest, maxSolves: 1);
            facts.AddToPack(Ring, 1);

            Assert.AreEqual(QuestMarker.TurnIn, Eval(RingNpc(), facts));
        }

        [TestMethod]
        public void RingTurnIn_WithoutTheRing_IsGrey_AndARefusedItemIsNotATurnIn()
        {
            var facts = new FakeQuestFacts().WorldQuest(RingQuest, maxSolves: 1);

            Assert.AreEqual(QuestMarker.InProgress, Eval(RingNpc(), facts), "the Use tree only talks; nothing is offered by an emote");

            facts.AddToPack(Mnemosyne, 1);

            Assert.AreEqual(QuestMarker.InProgress, Eval(RingNpc(), facts), "the Refuse set for the mnemosyne only talks");
        }

        [TestMethod]
        public void RingTurnIn_AfterTurningIn_HoldsTheOwnedQuest_IsNone()
        {
            // A finished owned quest whose path ends in an "already done" line has nothing left to hand in.
            var facts = new FakeQuestFacts().WorldQuest(RingQuest, maxSolves: 1).Row(RingQuest, 1);

            Assert.AreEqual(QuestMarker.None, Eval(RingNpc(), facts));
        }

        [TestMethod]
        public void GiveSet_IsNotEntered_WhenTheNpcDoesNotAllowGive()
        {
            var facts = new FakeQuestFacts().WorldQuest(RingQuest, maxSolves: 1);
            facts.AddToPack(Ring, 1);

            Assert.AreEqual(QuestMarker.InProgress, QuestStatusEvaluator.Evaluate(RingNpc(), facts, null, allowGive: false).Status);
        }

        [TestMethod]
        public void RefuseSet_WinsOverAGiveSetForTheSameWcid()
        {
            var npc = E.List(
                E.Refuse(Ring, E.Tell("not now")),
                E.Give(Ring, E.AwardXP()));
            var facts = new FakeQuestFacts();
            facts.AddToPack(Ring, 1);

            Assert.AreEqual(QuestMarker.None, Eval(npc, facts), "WorldObject.HasGiveOrRefuseEmoteForItem returns the Refuse set first");
        }

        // ---- chain, shaped like 38347 ----

        private const string Riddle = "HasLordStatueRiddle";
        private const string Blue = "BroodMothersReckBlue42";
        private const uint KothmoxStaff = 38322;

        private static List<PropertiesEmote> StatueNpc() => E.List(
            E.Use(E.InqQuest(Riddle)),
            E.On(EmoteCategory.QuestSuccess, Riddle, E.InqQuest(Blue)),
            E.On(EmoteCategory.QuestSuccess, Blue,
                E.Take(KothmoxStaff, -1), E.A(EmoteType.DirectBroadcast, "click"), E.Stamp("CanEnterSclavusTempleDoor"),
                E.Erase(Riddle), E.Erase("BroodMothersReckRed78"), E.Erase("BroodMothersReckGreen117"), E.Erase(Blue), E.Erase("KothmoxStaffGiven"),
                E.A(EmoteType.StartEvent, "LordTestTempleDoorWest")),
            E.On(EmoteCategory.QuestFailure, Blue,
                E.A(EmoteType.DirectBroadcast, "chosen poorly"), E.Erase("BroodMothersReckRed78"), E.Erase("BroodMothersReckGreen117"), E.Erase(Blue), E.Erase(Riddle),
                E.A(EmoteType.CastSpellInstant)),
            E.On(EmoteCategory.QuestFailure, Riddle, E.A(EmoteType.DirectBroadcast, "hear my story")));

        private static FakeQuestFacts StatueFacts() => new FakeQuestFacts()
            .WorldQuest(Riddle, maxSolves: 1)
            .WorldQuest(Blue, maxSolves: 1)
            .WorldQuest("CanEnterSclavusTempleDoor", maxSolves: 1);

        [TestMethod]
        public void Chain_BothFlagsAndTheStaff_OnlyAdvances_IsTurnIn()
        {
            // R2: 38347 takes the staff and stamps door access. No award, but a state-changing write in a turn-in
            // context (the staff is held in full) is a hand-in that advances the quest: green.
            var facts = StatueFacts().Row(Riddle, 1).Row(Blue, 1);
            facts.AddToPack(KothmoxStaff, 1);

            Assert.AreEqual(QuestMarker.TurnIn, Eval(StatueNpc(), facts));
        }

        [TestMethod]
        public void Chain_BothFlagsWithoutTheStaff_IsInProgress()
        {
            // R11 (through R2): with the staff the satisfied branch would turn in (R2), so a TakeItems short of the
            // staff on a path through owned, held quests is a hand-in that is still short: grey.
            var facts = StatueFacts().Row(Riddle, 1).Row(Blue, 1);

            Assert.AreEqual(QuestMarker.InProgress, Eval(StatueNpc(), facts));
        }

        [TestMethod]
        public void ChainWithAnAward_BothFlagsWithoutTheStaff_IsInProgress_WithIt_IsTurnIn()
        {
            // The 38347 shape with an award after the take: TakeItems short of the staff on a path through owned,
            // held quests is a hand-in that is still short, even past the satisfied owned InqQuest gates.
            var npc = StatueNpc();
            npc.Single(s => s.Category == EmoteCategory.QuestSuccess && s.Quest == Blue).PropertiesEmoteAction.Add(E.AwardXP());

            var facts = StatueFacts().Row(Riddle, 1).Row(Blue, 1);
            Assert.AreEqual(QuestMarker.InProgress, Eval(npc, facts));

            facts.AddToPack(KothmoxStaff, 1);
            Assert.AreEqual(QuestMarker.TurnIn, Eval(npc, facts));
        }

        [TestMethod]
        public void ShortTakeItems_WithoutAStartedOwnedQuest_StillReadsAsAnOffer()
        {
            // Control for the TakeItems gate: the path passed a quest predicate, but on a quest the character does
            // not hold, so the short TakeItems is not a started hand-in and the stamp after it is an offer.
            var npc = E.List(
                E.Use(E.InqQuest("NotYet")),
                E.On(EmoteCategory.QuestFailure, "NotYet", E.Take(Heart, 5), E.Stamp("NotYet")));

            Assert.AreEqual(QuestMarker.Available, Eval(npc, new FakeQuestFacts().WorldQuest("NotYet")));
        }

        [TestMethod]
        public void Chain_NoFlags_IsGrey()
        {
            Assert.AreEqual(QuestMarker.InProgress, Eval(StatueNpc(), StatueFacts()));
        }

        // ---- "bring 10 Obsidian Hearts" ----

        private const uint Heart = 7_000_001;
        private const string HeartQuest = "ObsidianHeartsDelivered";

        /// <summary>Shape A: Refuse on the heart -> InqOwnsItems 10 -> TakeItems 10 + award; failure talks.</summary>
        private static List<PropertiesEmote> BulkHeartNpc() => E.List(
            E.Refuse(Heart, E.InqOwns("Hearts10", Heart, 10)),
            E.On(EmoteCategory.TestSuccess, "Hearts10", E.Take(Heart, 10), E.AwardXP(), E.Stamp(HeartQuest)),
            E.On(EmoteCategory.TestFailure, "Hearts10", E.Tell("bring 10")));

        [TestMethod]
        public void ShapeA_NineHearts_IsNotTurnIn()
        {
            var facts = new FakeQuestFacts().WorldQuest(HeartQuest);
            facts.AddToPack(Heart, 9);

            Assert.AreEqual(QuestMarker.InProgress, Eval(BulkHeartNpc(), facts));
        }

        [TestMethod]
        public void ShapeA_TenHearts_IsTurnIn()
        {
            var facts = new FakeQuestFacts().WorldQuest(HeartQuest);
            facts.AddToPack(Heart, 10);

            Assert.AreEqual(QuestMarker.TurnIn, Eval(BulkHeartNpc(), facts));
        }

        [TestMethod]
        public void ShapeA_SixInPackPlusFourInSidePack_IsTurnIn()
        {
            var facts = new FakeQuestFacts().WorldQuest(HeartQuest);
            facts.AddToPack(Heart, 6);

            var side = FakeQuestFacts.MakePack(24, 0);
            Assert.IsTrue(facts.MainPack.TryAddToInventory(side), "sanity: the main pack must hold the side pack");
            Assert.IsTrue(side.TryAddToInventory(FakeVaultWorld.MakeStack(Heart, 4, 1000)), "sanity: the side pack must hold the stack");

            Assert.AreEqual(10, facts.CountItems(Heart), "sanity: Container.GetInventoryItemsOfWCID walks the side pack");
            Assert.AreEqual(QuestMarker.TurnIn, Eval(BulkHeartNpc(), facts));
        }

        [TestMethod]
        public void ShapeA_EquippedItemsCount()
        {
            var facts = new FakeQuestFacts().WorldQuest(HeartQuest);
            facts.AddToPack(Heart, 7);
            facts.Equipped.Add(FakeVaultWorld.MakeStack(Heart, 3, 1000));

            Assert.AreEqual(QuestMarker.TurnIn, Eval(BulkHeartNpc(), facts));
        }

        /// <summary>Shape B: Give on the heart, one at a time.</summary>
        private static List<PropertiesEmote> SingleHeartNpc() => E.List(
            E.Give(Heart, E.Tell("one more"), E.A(EmoteType.IncrementQuest, HeartQuest, amount: 1), E.AwardXP(100)));

        [TestMethod]
        public void ShapeB_OneHeart_IsTurnIn_AndNoneIsGrey()
        {
            var facts = new FakeQuestFacts().WorldQuest(HeartQuest);

            Assert.AreEqual(QuestMarker.InProgress, Eval(SingleHeartNpc(), facts));

            facts.AddToPack(Heart, 1);

            Assert.AreEqual(QuestMarker.TurnIn, Eval(SingleHeartNpc(), facts));
        }

        [TestMethod]
        public void GiveEntry_CountsAfterTheGivenItemLeaves()
        {
            // Give takes one item before the set runs, so a Give-entered InqOwnsItems 10 needs 11 held.
            var npc = E.List(
                E.Give(Heart, E.InqOwns("More", Heart, 10)),
                E.On(EmoteCategory.TestSuccess, "More", E.AwardXP()),
                E.On(EmoteCategory.TestFailure, "More", E.Tell()));

            var facts = new FakeQuestFacts();
            facts.AddToPack(Heart, 10);

            // With 10 held, only 9 remain once the given heart has left, so InqOwnsItems fails and no award is reached.
            Assert.AreEqual(QuestMarker.None, Eval(npc, facts));

            facts.AddToPack(Heart, 1);

            Assert.AreEqual(QuestMarker.TurnIn, Eval(npc, facts));
        }

        // ---- cooldown flip ----

        private const string Daily = "DailyCrateQuest";

        private static List<PropertiesEmote> DailyNpc() => E.List(
            E.Use(E.InqQuest(Daily)),
            E.On(EmoteCategory.QuestSuccess, Daily, E.Tell("come back tomorrow")),
            E.On(EmoteCategory.QuestFailure, Daily, E.GiveItem(1234), E.Stamp(Daily)));

        [TestMethod]
        public void Cooldown_OnCooldown_IsGrey_AndFlipsToAvailableAtExpiry()
        {
            var facts = new FakeQuestFacts().WorldQuest(Daily, minDelta: 72000);
            facts.Row(Daily, 1, lastCompleted: facts.NowUnix - 1000);

            var result = QuestStatusEvaluator.Evaluate(DailyNpc(), facts, null);

            Assert.AreEqual(QuestMarker.InProgress, result.Status, "on cooldown the stamp is blocked: grey");
            Assert.AreEqual(facts.NowUnix - 1000 + 72000, result.FlipAtUnix);
            Assert.AreEqual(QuestMarker.Available, result.FlipStatus);
        }

        [TestMethod]
        public void Cooldown_Expired_IsAvailable_WithNoFlip()
        {
            var facts = new FakeQuestFacts().WorldQuest(Daily, minDelta: 72000);
            facts.Row(Daily, 1, lastCompleted: facts.NowUnix - 72000);

            var result = QuestStatusEvaluator.Evaluate(DailyNpc(), facts, null);

            Assert.AreEqual(QuestMarker.Available, result.Status);
            Assert.IsNull(result.FlipAtUnix);
            Assert.IsNull(result.FlipStatus);
        }

        [TestMethod]
        public void MaxSolvesReached_IsNotAvailable()
        {
            var facts = new FakeQuestFacts().WorldQuest(Daily, maxSolves: 1).Row(Daily, 1);

            var result = QuestStatusEvaluator.Evaluate(DailyNpc(), facts, null);

            Assert.AreEqual(QuestMarker.None, result.Status, "InqQuest succeeds (cannot solve) into a line, with no hand-in left");
            Assert.IsNull(result.FlipAtUnix);
        }

        // ---- grey "?" only for an owned quest ----

        [TestMethod]
        public void HeldQuest_ThatTheNpcDoesNotWrite_IsNone()
        {
            var npc = E.List(
                E.Use(E.InqQuest("SomebodyElsesQuest")),
                E.On(EmoteCategory.QuestSuccess, "SomebodyElsesQuest", E.Tell("I hear you helped Bob")));

            var facts = new FakeQuestFacts().WorldQuest("SomebodyElsesQuest", maxSolves: 1).Row("SomebodyElsesQuest", 1);

            Assert.AreEqual(QuestMarker.None, Eval(npc, facts));
        }

        [TestMethod]
        public void UnsatisfiedGate_BehindAHeldQuest_TheNpcDoesNotWrite_IsNone()
        {
            // The started-and-short shape, but the quest on the path belongs to someone else.
            var npc = E.List(
                E.Use(E.InqQuest("SomebodyElsesQuest")),
                E.On(EmoteCategory.QuestSuccess, "SomebodyElsesQuest", E.InqOwns("Hearts", Heart, 10)),
                E.On(EmoteCategory.TestSuccess, "Hearts", E.Take(Heart, 10), E.AwardXP()),
                E.On(EmoteCategory.TestFailure, "Hearts", E.Tell("bring 10")));

            var facts = new FakeQuestFacts().WorldQuest("SomebodyElsesQuest", maxSolves: 1).Row("SomebodyElsesQuest", 1);
            facts.AddToPack(Heart, 4);

            Assert.AreEqual(QuestMarker.None, Eval(npc, facts));
        }

        // ---- grey "?": started and something left to hand in ----

        private const string KtCount = "KillTaskDrudge";
        private const string KtDone = "KillTaskDrudgeDone";

        /// <summary>A one-time kill task whose reward sits behind InqQuestSolves @30 on the NPC's own quest.</summary>
        private static List<PropertiesEmote> CountedKillTaskNpc() => E.List(
            E.Use(E.InqQuest(KtDone)),
            E.On(EmoteCategory.QuestSuccess, KtDone, E.Tell("you already helped me")),
            E.On(EmoteCategory.QuestFailure, KtDone, E.InqSolves(KtCount + "@30", 30, null)),
            E.On(EmoteCategory.QuestSuccess, KtCount + "@30", E.AwardXP(), E.Erase(KtCount), E.Stamp(KtDone)),
            E.On(EmoteCategory.QuestFailure, KtCount + "@30", E.InqSolves(KtCount + "@1-29", 1, 29)),
            E.On(EmoteCategory.QuestSuccess, KtCount + "@1-29", E.Tell("keep hunting")),
            E.On(EmoteCategory.QuestFailure, KtCount + "@1-29", E.Tell("hunt 30 drudges"), E.A(EmoteType.SetQuestCompletions, KtCount, amount: 0)));

        private static FakeQuestFacts CountedKillTaskFacts() => new FakeQuestFacts().WorldQuest(KtCount).WorldQuest(KtDone, maxSolves: 1);

        [TestMethod]
        public void CountedKillTask_Fresh_IsAvailable()
        {
            Assert.AreEqual(QuestMarker.Available, Eval(CountedKillTaskNpc(), CountedKillTaskFacts()));
        }

        [TestMethod]
        public void CountedKillTask_MidCount_IsInProgress()
        {
            Assert.AreEqual(QuestMarker.InProgress, Eval(CountedKillTaskNpc(), CountedKillTaskFacts().Row(KtCount, 12)));
        }

        [TestMethod]
        public void CountedKillTask_AllKills_IsTurnIn()
        {
            Assert.AreEqual(QuestMarker.TurnIn, Eval(CountedKillTaskNpc(), CountedKillTaskFacts().Row(KtCount, 30)));
        }

        [TestMethod]
        public void CountedKillTask_FinishedAndTurnedIn_IsNone()
        {
            // Done: KtDone (max 1, never erased) is at max. The counter is unlimited and erased on payout, so it does
            // not keep the finished giver grey.
            Assert.AreEqual(QuestMarker.None, Eval(CountedKillTaskNpc(), CountedKillTaskFacts().Row(KtDone, 1)));
        }

        private const string HeartsStarted = "HeartDeliveryStarted";
        private const string HeartsDone = "HeartDeliveryDone";

        /// <summary>Talk to start, then bring 10 hearts on a later Use.</summary>
        private static List<PropertiesEmote> StartedHeartNpc() => E.List(
            E.Use(E.InqQuest(HeartsDone)),
            E.On(EmoteCategory.QuestSuccess, HeartsDone, E.Tell("thank you again")),
            E.On(EmoteCategory.QuestFailure, HeartsDone, E.InqQuest(HeartsStarted)),
            E.On(EmoteCategory.QuestFailure, HeartsStarted, E.Tell("will you bring me 10 hearts?"), E.Stamp(HeartsStarted)),
            E.On(EmoteCategory.QuestSuccess, HeartsStarted, E.InqOwns("Hearts10", Heart, 10)),
            E.On(EmoteCategory.TestSuccess, "Hearts10", E.Take(Heart, 10), E.AwardXP(), E.Erase(HeartsStarted), E.Stamp(HeartsDone)),
            E.On(EmoteCategory.TestFailure, "Hearts10", E.Tell("bring 10")));

        private static FakeQuestFacts StartedHeartFacts() => new FakeQuestFacts().WorldQuest(HeartsStarted, maxSolves: 1).WorldQuest(HeartsDone, maxSolves: 1);

        [TestMethod]
        public void ItemTurnIn_NotStarted_IsAvailable()
        {
            Assert.AreEqual(QuestMarker.Available, Eval(StartedHeartNpc(), StartedHeartFacts()));
        }

        [TestMethod]
        public void ItemTurnIn_StartedButShortOfItems_IsInProgress()
        {
            var facts = StartedHeartFacts().Row(HeartsStarted, 1);
            facts.AddToPack(Heart, 4);

            Assert.AreEqual(QuestMarker.InProgress, Eval(StartedHeartNpc(), facts));
        }

        [TestMethod]
        public void ItemTurnIn_StartedWithEnough_IsTurnIn()
        {
            var facts = StartedHeartFacts().Row(HeartsStarted, 1);
            facts.AddToPack(Heart, 10);

            Assert.AreEqual(QuestMarker.TurnIn, Eval(StartedHeartNpc(), facts));
        }

        [TestMethod]
        public void ItemTurnIn_Finished_IsNone()
        {
            // Done: HeartsDone (max 1, never erased) is at max; HeartsStarted is erased on payout, so it is ignored.
            Assert.AreEqual(QuestMarker.None, Eval(StartedHeartNpc(), StartedHeartFacts().Row(HeartsDone, 1)));
        }

        [TestMethod]
        public void UnsatisfiedGate_ThatWouldNotTurnIn_IsNone()
        {
            // Started and short, but the satisfied branch only talks: nothing to hand in, so no grey "?".
            var npc = E.List(
                E.Use(E.InqQuest(HeartsStarted)),
                E.On(EmoteCategory.QuestFailure, HeartsStarted, E.Stamp(HeartsStarted)),
                E.On(EmoteCategory.QuestSuccess, HeartsStarted, E.InqOwns("Hearts10", Heart, 10)),
                E.On(EmoteCategory.TestSuccess, "Hearts10", E.Tell("nice hearts")),
                E.On(EmoteCategory.TestFailure, "Hearts10", E.Tell("bring 10")));

            var facts = StartedHeartFacts().Row(HeartsStarted, 1);
            facts.AddToPack(Heart, 4);

            Assert.AreEqual(QuestMarker.None, Eval(npc, facts));
        }

        // ---- every award type ----

        [TestMethod]
        public void EveryAwardType_FromAGiveEntry_IsTurnIn()
        {
            var awards = new[]
            {
                E.AwardXP(),
                E.A(EmoteType.AwardNoShareXP, amount: 100),
                E.A(EmoteType.AwardLevelProportionalXP),
                E.A(EmoteType.AwardLevelProportionalSkillXP, stat: 6),
                E.A(EmoteType.AwardSkillXP, stat: 6, amount: 100),
                E.A(EmoteType.AwardSkillPoints, stat: 6, amount: 1),
                E.A(EmoteType.AwardLuminance),
                E.A(EmoteType.AwardTrainingCredits, amount: 1),
                E.A(EmoteType.CreateTreasure),
                E.GiveItem(1234),
            };

            foreach (var award in awards)
            {
                var facts = new FakeQuestFacts();
                facts.AddToPack(Heart, 1);

                Assert.AreEqual(QuestMarker.TurnIn, Eval(E.List(E.Give(Heart, E.Tell(), award)), facts), ((EmoteType)award.Type).ToString());
            }
        }

        [TestMethod]
        public void UnconditionalStamp_OnANeverHeldQuest_IsAvailable()
        {
            // R8: an ungated state-changing write on a quest the character has never held, with a world row.
            var npc = E.List(E.Use(E.Tell("hello"), E.Stamp("TalkedToBob")));
            var facts = new FakeQuestFacts().WorldQuest("TalkedToBob");

            Assert.AreEqual(QuestMarker.Available, Eval(npc, facts), "talk-to-start: the stamp alone is an offer");
        }

        // ---- undecidable predicates ----

        [TestMethod]
        public void Undecidable_KeepsTheLowerBranch()
        {
            // InqFellowQuest: the facts cannot say which branch runs. One branch offers, the others do not.
            var npc = E.List(
                E.Use(E.A(EmoteType.InqFellowQuest, "FellowThing")),
                E.On(EmoteCategory.QuestSuccess, "FellowThing", E.InqQuest("Offer")),
                E.On(EmoteCategory.QuestFailure, "FellowThing", E.Tell()),
                E.On(EmoteCategory.QuestNoFellow, "FellowThing", E.Tell()),
                E.On(EmoteCategory.QuestFailure, "Offer", E.Stamp("Offer")));

            var facts = new FakeQuestFacts().WorldQuest("Offer");

            Assert.AreEqual(QuestMarker.InProgress, Eval(npc, facts));
        }

        [TestMethod]
        public void Undecidable_EveryBranchTurnsIn_IsTurnIn()
        {
            var npc = E.List(
                E.Give(Heart, E.A(EmoteType.InqPackSpace, "Room", amount: 1)),
                E.On(EmoteCategory.TestSuccess, "Room", E.AwardXP()),
                E.On(EmoteCategory.TestFailure, "Room", E.AwardXP(5)));

            var facts = new FakeQuestFacts();
            facts.AddToPack(Heart, 1);

            Assert.AreEqual(QuestMarker.TurnIn, Eval(npc, facts));
        }

        [TestMethod]
        public void InqYesNo_TakesYes()
        {
            var npc = E.List(
                E.Use(E.InqQuest("Gate")),
                E.On(EmoteCategory.QuestFailure, "Gate", E.A(EmoteType.InqYesNo, "Accept")),
                E.On(EmoteCategory.TestSuccess, "Accept", E.Stamp("Gate")),
                E.On(EmoteCategory.TestFailure, "Accept", E.Tell("maybe later")));

            Assert.AreEqual(QuestMarker.Available, Eval(npc, new FakeQuestFacts().WorldQuest("Gate")));
        }

        [TestMethod]
        public void StatGate_FollowsTheBranchTheLiveCaseTakes()
        {
            var npc = E.List(
                E.Use(E.A(EmoteType.InqIntStat, "Lvl", min: 80, stat: (int)ACE.Entity.Enum.Properties.PropertyInt.Level)),
                E.On(EmoteCategory.TestSuccess, "Lvl", E.InqQuest("HighQuest")),
                E.On(EmoteCategory.QuestFailure, "HighQuest", E.Stamp("HighQuest")),
                E.On(EmoteCategory.TestFailure, "Lvl", E.Tell("too young")));

            var facts = new FakeQuestFacts { Level = 79 }.WorldQuest("HighQuest");

            Assert.AreEqual(QuestMarker.InProgress, Eval(npc, facts));

            facts.Level = 80;

            Assert.AreEqual(QuestMarker.Available, Eval(npc, facts));
        }

        // ---- mode, mule, template ----

        [TestMethod]
        public void ModeOff_IsNone()
        {
            var facts = new FakeQuestFacts().WorldQuest(KillTask);

            Assert.AreEqual(QuestMarker.Available, Eval(KillTaskNpc(), facts), "control: the NPC would otherwise offer");
            Assert.AreEqual(QuestMarker.None, Eval(KillTaskNpc(), facts, QuestIndicatorSpec.Parse("v1|mode=off")));
        }

        [TestMethod]
        public void Mule_IsNone()
        {
            var facts = new FakeQuestFacts { IsMule = true }.WorldQuest(KillTask);

            Assert.AreEqual(QuestMarker.None, Eval(KillTaskNpc(), facts));
        }

        [TestMethod]
        public void PvpTemplate_IsNone()
        {
            var facts = new FakeQuestFacts { IsPvpTemplate = true }.WorldQuest(KillTask);

            Assert.AreEqual(QuestMarker.None, Eval(KillTaskNpc(), facts));
        }

        // ---- termination ----

        [TestMethod]
        public void GotoCycle_Terminates()
        {
            var npc = E.List(
                E.Use(E.Goto("Loop")),
                E.On(EmoteCategory.GotoSet, "Loop", E.Tell(), E.Goto("Loop")));

            Assert.AreEqual(QuestMarker.None, Eval(npc, new FakeQuestFacts()));
        }

        [TestMethod]
        public void DeepChain_StopsAtTheDepthCap()
        {
            // A Goto chain one set deeper than the cap, with the only offer at the bottom.
            var sets = new List<PropertiesEmote> { E.Use(E.Goto("G0")) };

            for (var i = 0; i < QuestStatusEvaluator.MaxDepth; i++)
                sets.Add(E.On(EmoteCategory.GotoSet, "G" + i, E.Goto("G" + (i + 1))));

            sets.Add(E.On(EmoteCategory.GotoSet, "G" + QuestStatusEvaluator.MaxDepth, E.InqQuest("Deep")));
            sets.Add(E.On(EmoteCategory.QuestFailure, "Deep", E.Stamp("Deep")));

            Assert.AreEqual(QuestMarker.InProgress, Eval(sets, new FakeQuestFacts().WorldQuest("Deep")));

            // Control: the same offer a few sets down is found.
            var shallow = E.List(
                E.Use(E.Goto("G0")),
                E.On(EmoteCategory.GotoSet, "G0", E.InqQuest("Deep")),
                E.On(EmoteCategory.QuestFailure, "Deep", E.Stamp("Deep")));

            Assert.AreEqual(QuestMarker.Available, Eval(shallow, new FakeQuestFacts().WorldQuest("Deep")));
        }

        [TestMethod]
        public void WideUndecidableTree_Terminates()
        {
            // 40 levels of two-way undecidable branching would be 2^40 paths without the visit budget.
            var sets = new List<PropertiesEmote> { E.Use(E.Goto("W0")) };

            for (var i = 0; i < 40; i++)
            {
                sets.Add(E.On(EmoteCategory.GotoSet, "W" + i, E.A(EmoteType.InqPackSpace, "P" + i, amount: 1)));
                sets.Add(E.On(EmoteCategory.TestSuccess, "P" + i, E.Goto("W" + (i + 1))));
                sets.Add(E.On(EmoteCategory.TestFailure, "P" + i, E.Goto("W" + (i + 1))));
            }

            Assert.AreEqual(QuestMarker.None, Eval(sets, new FakeQuestFacts()));
        }

        // ---- purity ----

        [TestMethod]
        public void Evaluate_DoesNotChangeTheEmoteList()
        {
            var npc = KillTaskNpc();
            var before = npc.Select(s => (s.Category, s.Quest, s.WeenieClassId, s.Probability, s.PropertiesEmoteAction.Count)).ToList();

            QuestStatusEvaluator.Evaluate(npc, new FakeQuestFacts().WorldQuest(KillTask), null);

            CollectionAssert.AreEqual(before, npc.Select(s => (s.Category, s.Quest, s.WeenieClassId, s.Probability, s.PropertiesEmoteAction.Count)).ToList());
        }
    }
}
