using System.Collections.Generic;

using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.QuestStatus;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestStatus
{
    /// <summary>
    /// Fixed-expectation tests for individual evaluator rules: refunds, the conservative probability rule, live
    /// throws, award classification, and every mirrored predicate's branch choice and boundaries.
    /// </summary>
    [TestClass]
    public class QuestStatusRulesTests
    {
        private const uint Token = 7_100_001;
        private const uint Other = 7_100_002;

        private static QuestMarker Eval(List<PropertiesEmote> emotes, FakeQuestFacts facts)
            => QuestStatusEvaluator.Evaluate(emotes, facts, null).Status;

        private static FakeQuestFacts Holding(uint wcid, int count = 1)
        {
            var facts = new FakeQuestFacts();
            facts.AddToPack(wcid, count);
            return facts;
        }

        // ---- F1: a Give of what was taken or handed over is a refund, not an award ----

        [TestMethod]
        public void Refund_TakeThenGiveTheSameWcid_IsNone()
        {
            // ace_world 40897: Refuse sets for 41197-41201 run TakeItems(w, 1), Give(w, 1), Tell.
            var npc = E.List(E.Refuse(Token, E.Take(Token, 1), E.GiveItem(Token), E.Tell("I don't see what the complaining is about")));

            Assert.AreEqual(QuestMarker.None, Eval(npc, Holding(Token)));
        }

        [TestMethod]
        public void Take_ThenGiveADifferentWcid_IsTurnIn()
        {
            var npc = E.List(E.Refuse(Token, E.Take(Token, 1), E.GiveItem(Other), E.Tell()));

            Assert.AreEqual(QuestMarker.TurnIn, Eval(npc, Holding(Token)));
        }

        [TestMethod]
        public void GiveOfTheEntryWcid_IsARefund()
        {
            var npc = E.List(E.Give(Token, E.Tell("have it back"), E.GiveItem(Token)));

            Assert.AreEqual(QuestMarker.None, Eval(npc, Holding(Token)));
        }

        [TestMethod]
        public void Refund_PlusAStateChangingStamp_IsTurnIn()
        {
            // ace_world 38969: Give on the ticket stamps CarenziRaceBetterR1, erases, then takes and refunds a token.
            // R6: the refund is not an award. R2: the state-changing write from a Give entry is a hand-in that
            // advances the quest: green.
            var npc = E.List(E.Give(38964,
                E.Stamp("CarenziRaceBetterR1"), E.Erase("CarenziRaceBetterR2"), E.A(EmoteType.DirectBroadcast, "bite"),
                E.Take(38965, -1), E.GiveItem(38965)));

            var facts = new FakeQuestFacts().WorldQuest("CarenziRaceBetterR1", maxSolves: 1);
            facts.AddToPack(38964, 1);
            facts.AddToPack(38965, 1);

            Assert.AreEqual(QuestMarker.TurnIn, Eval(npc, facts));
        }

        // ---- R2: a state-changing quest write in a turn-in context is TurnIn, as an award is (R1) ----

        [TestMethod]
        public void HandInThatOnlyWrites_IsTurnIn_AndWithAnAward_IsTurnIn()
        {
            var writeOnly = E.List(E.Give(Token, E.Stamp("Advanced")));
            var paid = E.List(E.Give(Token, E.Stamp("Advanced"), E.AwardXP()));

            Assert.AreEqual(QuestMarker.TurnIn, Eval(writeOnly, Holding(Token).WorldQuest("Advanced")), "R2: the hand-in only advances the quest");

            var noOp = Holding(Token).WorldQuest("Advanced", maxSolves: 1).Row("Advanced", 1);
            Assert.AreEqual(QuestMarker.None, Eval(writeOnly, noOp), "a write that changes nothing (at max solves) is no hand-in");
            Assert.AreEqual(QuestMarker.TurnIn, Eval(paid, Holding(Token).WorldQuest("Advanced")));
        }

        // ---- A2: a satisfied InqQuest on an owned, held quest is a turn-in gate ----

        [TestMethod]
        public void SatisfiedInqQuest_OnAnOwnedHeldFlag_PaysAsATurnIn_ButNotOnSomebodyElsesFlag()
        {
            List<PropertiesEmote> Npc(bool owned)
            {
                var sets = E.List(
                    E.Use(E.InqQuest("Deed")),
                    E.On(EmoteCategory.QuestSuccess, "Deed", E.AwardXP()));
                if (owned)
                    sets[1].PropertiesEmoteAction.Add(E.Erase("Deed"));
                return sets;
            }

            FakeQuestFacts Done() => new FakeQuestFacts().WorldQuest("Deed", maxSolves: 1).Row("Deed", 1);

            Assert.AreEqual(QuestMarker.TurnIn, Eval(Npc(owned: true), Done()));
            // R3: a flag this NPC never writes is not its turn-in gate, but the XP behind it pays on every talk, and
            // a non-Give award outside a turn-in context is green.
            Assert.AreEqual(QuestMarker.TurnIn, Eval(Npc(owned: false), Done()), "R3: pays on every talk");
            Assert.AreEqual(QuestMarker.None, Eval(Npc(owned: true), new FakeQuestFacts().WorldQuest("Deed", maxSolves: 1)), "not held: failure");
        }

        // ---- R3 / R4 / R5: awards outside a hand-in ----

        [TestMethod]
        public void GiveBehindAQuestCheck_IsAvailable_UnlessAnOwnedHeldQuestIsOnThePath_XpIsTurnIn_UngatedGiveIsAvailable()
        {
            // R4: talk, receive the quest item: Available. The same Give behind a held quest the NPC writes ("lost it?
            // here is another") is not an offer (R4 exclusion). R3: an XP award in the same place is green. R5 (owner ruling
            // 2026-12-10): a Give with no quest on the path is a start or step, so yellow, not green.
            var npc = E.List(
                E.Use(E.InqQuest("Started")),
                E.On(EmoteCategory.QuestFailure, "Started", E.GiveItem(Other)),
                E.On(EmoteCategory.QuestSuccess, "Started", E.GiveItem(Other), E.Erase("Started")));

            Assert.AreEqual(QuestMarker.Available, Eval(npc, new FakeQuestFacts().WorldQuest("Started")));

            var held = new FakeQuestFacts().WorldQuest("Started", minDelta: 100);
            held.Row("Started", 1, held.NowUnix - 200);
            Assert.AreEqual(QuestMarker.None, Eval(npc, held), "R4 exclusion: failure branch, but past an owned quest the character holds");

            var xp = E.List(
                E.Use(E.InqQuest("Started")),
                E.On(EmoteCategory.QuestFailure, "Started", E.AwardXP()));
            Assert.AreEqual(QuestMarker.TurnIn, Eval(xp, new FakeQuestFacts().WorldQuest("Started")), "R3: a non-Give award outside a hand-in is green");

            var ungated = E.List(E.Use(E.GiveItem(Other)));
            Assert.AreEqual(QuestMarker.Available, Eval(ungated, new FakeQuestFacts()), "R5: an ungated Give is a start or step, never the completion");
        }

        // ---- titles are awards ----

        [TestMethod]
        public void AddCharacterTitle_IsAnAward_ZeroIsANoOp_NullAbandons()
        {
            Assert.AreEqual(QuestMarker.TurnIn, Eval(E.List(E.Give(Token, E.A(EmoteType.AddCharacterTitle, amount: 19))), Holding(Token)));
            Assert.AreEqual(QuestMarker.None, Eval(E.List(E.Give(Token, E.A(EmoteType.AddCharacterTitle, amount: 0))), Holding(Token)), "Amount 0: live skips AddTitle");
            Assert.AreEqual(QuestMarker.None, Eval(E.List(E.Give(Token, E.A(EmoteType.AddCharacterTitle), E.AwardXP())), Holding(Token)), "a null Amount throws in the cast and abandons the set");
        }

        // ---- owner ruling: an NPC that can provide a quest stamp always has a marker; grey when blocked ----

        [TestMethod]
        public void QuestGiver_LevelGateAboveTheCharacter_IsGrey_AndAtTheLevel_IsAvailable()
        {
            var npc = E.List(
                E.Use(E.A(EmoteType.InqIntStat, "Lvl", min: 80, stat: (int)PropertyInt.Level)),
                E.On(EmoteCategory.TestSuccess, "Lvl", E.InqQuest("HighQuest")),
                E.On(EmoteCategory.QuestFailure, "HighQuest", E.Stamp("HighQuest")),
                E.On(EmoteCategory.TestFailure, "Lvl", E.Tell("too young")));

            Assert.AreEqual(QuestMarker.InProgress, Eval(npc, new FakeQuestFacts { Level = 79 }.WorldQuest("HighQuest")), "the stamp is behind a failing level gate");
            Assert.AreEqual(QuestMarker.Available, Eval(npc, new FakeQuestFacts { Level = 80 }.WorldQuest("HighQuest")));
        }

        [TestMethod]
        public void QuestGiver_OnCooldown_IsGrey_AndFlipsToAvailableAtExpiry()
        {
            var npc = E.List(
                E.Use(E.InqQuest("Daily")),
                E.On(EmoteCategory.QuestSuccess, "Daily", E.Tell("come back tomorrow")),
                E.On(EmoteCategory.QuestFailure, "Daily", E.Stamp("Daily")));

            var facts = new FakeQuestFacts().WorldQuest("Daily", minDelta: 3600);
            facts.Row("Daily", 1, lastCompleted: facts.NowUnix - 600);

            var result = QuestStatusEvaluator.Evaluate(npc, facts, null);

            Assert.AreEqual(QuestMarker.InProgress, result.Status);
            Assert.AreEqual(facts.NowUnix - 600 + 3600, result.FlipAtUnix);
            Assert.AreEqual(QuestMarker.Available, result.FlipStatus);
        }

        [TestMethod]
        public void QuestGiver_EveryStampAtMaxSolves_IsNone()
        {
            // Permanently completed: a permanent grey on every finished quest giver would be noise.
            List<PropertiesEmote> Npc(bool second)
            {
                var sets = E.List(
                    E.Use(E.InqQuest("Once")),
                    E.On(EmoteCategory.QuestSuccess, "Once", E.Tell("thank you again")),
                    E.On(EmoteCategory.QuestFailure, "Once", E.Stamp("Once")));
                if (second)
                    sets.Add(E.Give(Token, E.Stamp("Second"))); // behind a hand-in the character cannot make now
                return sets;
            }

            FakeQuestFacts Done() => new FakeQuestFacts().WorldQuest("Once", maxSolves: 1).Row("Once", 1).WorldQuest("Second", maxSolves: 1);

            Assert.AreEqual(QuestMarker.None, Eval(Npc(second: false), Done()));

            // Control: a second finite stamp the character has not maxed keeps the NPC grey. (A fresh list: the index is
            // cached per list instance.)
            Assert.AreEqual(QuestMarker.InProgress, Eval(Npc(second: true), Done()));
        }

        // ---- owner ruling F2: "show nothing once done" ----

        [TestMethod]
        public void MainFlagAtMax_PlusAnUnlimitedTimerHelper_IsNone()
        {
            // The main flag (max 1) is done; the helper timer has no solve limit, so it cannot keep the giver grey.
            var npc = E.List(
                E.Use(E.InqQuest("Done")),
                E.On(EmoteCategory.QuestSuccess, "Done", E.Tell("thank you again")),
                E.On(EmoteCategory.QuestFailure, "Done", E.Tell("bring me the thing")),
                E.Give(Token, E.Stamp("Done"), E.Stamp("Timer"), E.AwardXP()));

            // A finished character holds the timer too (stamped with the main flag).
            var facts = new FakeQuestFacts().WorldQuest("Done", maxSolves: 1).Row("Done", 1).WorldQuest("Timer", minDelta: 3600).Row("Timer", 1, 992_800);

            Assert.AreEqual(QuestMarker.None, Eval(npc, facts));

            // Control: before the main flag is done, the same giver is grey.
            Assert.AreEqual(QuestMarker.InProgress, Eval(npc, new FakeQuestFacts().WorldQuest("Done", maxSolves: 1).WorldQuest("Timer", minDelta: 3600)));
        }

        [TestMethod]
        public void MidChain_SevenFlags_OnlyOneAtMax_StaysGrey()
        {
            // The reviewer's 20204 shape: a chain NPC stamping seven max=1 flags; one finished step is not "done".
            var flags = new[] { "Step1", "Step2", "Step3", "Step4", "Step5", "Step6", "Step7" };
            var stamps = new List<PropertiesEmoteAction>();
            foreach (var f in flags)
                stamps.Add(E.Stamp(f));

            var npc = E.List(E.Use(E.Tell("the chain continues elsewhere")), E.Give(Token, stamps.ToArray()));

            var facts = new FakeQuestFacts();
            foreach (var f in flags)
                facts.WorldQuest(f, maxSolves: 1);
            facts.Row("Step1", 1);

            Assert.AreEqual(QuestMarker.InProgress, Eval(npc, facts));

            foreach (var f in flags)
                facts.Row(f, 1);
            Assert.AreEqual(QuestMarker.None, Eval(E.List(E.Use(E.Tell("the chain continues elsewhere")), E.Give(Token, stamps.ToArray())), facts), "all seven done");
        }

        [TestMethod]
        public void EraseAndRestartQuest_StaysGreyWhileActive()
        {
            // A finite counter the NPC erases on payout is ignored for "done", but while it is running (below its
            // limit) it is still a stamp the giver can provide: grey.
            var npc = E.List(
                E.Use(E.Tell("bring me tokens")),
                E.Give(Token, E.A(EmoteType.IncrementQuest, "Tokens", amount: 1)),
                E.Refuse(Other, E.Erase("Tokens"), E.AwardXP()));

            var facts = new FakeQuestFacts().WorldQuest("Tokens", maxSolves: 25).Row("Tokens", 3);

            Assert.AreEqual(QuestMarker.InProgress, Eval(npc, facts));

            // The erased counter at its limit (paid out, about to be erased) with a held, unlimited restart timer: the
            // counter is excluded from "done", so the finite-done test never fires and the timer keeps it grey. Were the
            // erased counter counted as a finite quest, this character would read "done" (None).
            var cycle = E.List(
                E.Use(E.Tell("bring me tokens")),
                E.Give(Token, E.A(EmoteType.IncrementQuest, "Tokens", amount: 1), E.Stamp("TokenTimer")),
                E.Refuse(Other, E.Erase("Tokens"), E.AwardXP()));

            var atLimit = new FakeQuestFacts().WorldQuest("Tokens", maxSolves: 25).Row("Tokens", 25)
                .WorldQuest("TokenTimer", minDelta: 3600).Row("TokenTimer", 1, 992_800);

            Assert.AreEqual(QuestMarker.InProgress, Eval(cycle, atLimit), "erased counter at limit + held unlimited timer");
        }

        [TestMethod]
        public void StartedFlagAtMax_CompletionStampNotHeld_StaysGrey()
        {
            // Sir Draithon 42734 shape (KidnapPrincessStarted_0410 max 1 / KidnapPrincessComplete_0410 unlimited): the
            // only finite, non-erased stamp is the Started flag, which the character holds at max; the completion stamp
            // is unlimited and not held yet. Mid-quest, so grey (owner intent "Gray if ... incomplete").
            var npc = E.List(
                E.Use(E.InqQuest("Started"),
                    E.Tell("go rescue her")),
                E.On(EmoteCategory.QuestSuccess, "Started", E.Tell("have you found her?")),
                E.On(EmoteCategory.QuestFailure, "Started", E.Stamp("Started"), E.Tell("she was taken")),
                E.Give(Token, E.Stamp("Complete"), E.AwardXP()));

            var midQuest = new FakeQuestFacts().WorldQuest("Started", maxSolves: 1).Row("Started", 1).WorldQuest("Complete");
            Assert.AreEqual(QuestMarker.InProgress, Eval(npc, midQuest));

            // Once the completion stamp is held as well, the giver is done.
            var finished = new FakeQuestFacts().WorldQuest("Started", maxSolves: 1).Row("Started", 1).WorldQuest("Complete").Row("Complete", 1);
            Assert.AreEqual(QuestMarker.None, Eval(E.List(
                E.Use(E.InqQuest("Started"),
                    E.Tell("go rescue her")),
                E.On(EmoteCategory.QuestSuccess, "Started", E.Tell("have you found her?")),
                E.On(EmoteCategory.QuestFailure, "Started", E.Stamp("Started"), E.Tell("she was taken")),
                E.Give(Token, E.Stamp("Complete"), E.AwardXP())), finished));
        }

        [TestMethod]
        public void CreatureWhoseOnlyStampIsInItsDeathSet_IsNone()
        {
            // Olthoi Queen 11048 shape: killing it stamps a quest, but nothing a character can say or hand to it does.
            var monster = E.List(E.On(EmoteCategory.Death, null, E.Stamp("KilledTheQueen")));

            Assert.AreEqual(QuestMarker.None, Eval(monster, new FakeQuestFacts().WorldQuest("KilledTheQueen")));
        }

        [TestMethod]
        public void HeartBeatAndDeathStamps_DoNotKeepAFinishedQuestGiverGrey()
        {
            var npc = E.List(
                E.Use(E.InqQuest("Once")),
                E.On(EmoteCategory.QuestSuccess, "Once", E.Tell("thank you again")),
                E.On(EmoteCategory.QuestFailure, "Once", E.Stamp("Once")),
                E.On(EmoteCategory.HeartBeat, null, E.Stamp("Ambient")),
                E.On(EmoteCategory.Death, null, E.Stamp("KilledTheGiver")));

            var facts = new FakeQuestFacts().WorldQuest("Once", maxSolves: 1).Row("Once", 1).WorldQuest("Ambient").WorldQuest("KilledTheGiver");

            Assert.AreEqual(QuestMarker.None, Eval(npc, facts), "the only interaction stamp is at max solves");
        }

        [TestMethod]
        public void TextOnlyNpc_AndAStampOnAQuestWithNoWorldRow_AreNone()
        {
            var textOnly = E.List(E.Use(E.Tell("hello"), E.Tell("lovely weather")));
            Assert.AreEqual(QuestMarker.None, Eval(textOnly, new FakeQuestFacts()), "cannot provide a stamp");

            var erasesOnly = E.List(E.Use(E.Erase("Somebody")), E.Give(Token, E.A(EmoteType.EraseQuest, "Other")));
            Assert.AreEqual(QuestMarker.None, Eval(erasesOnly, new FakeQuestFacts().WorldQuest("Somebody").WorldQuest("Other")), "erasing is not providing a stamp");

            var unnamed = E.List(E.Use(E.Tell("hello"), E.Stamp("NoWorldRow")));
            Assert.AreEqual(QuestMarker.None, Eval(unnamed, new FakeQuestFacts()), "a quest with no world row cannot be named: its limits are unknown");
        }

        // ---- kill-task progress: a failed InqQuest on an owned, held counter below its solve limit ----

        private static List<PropertiesEmote> KillCounterNpc() => E.List(
            E.Use(E.InqQuest("Kills@Done")),
            E.On(EmoteCategory.QuestSuccess, "Kills@Done", E.AwardXP(), E.Erase("Kills")),
            E.On(EmoteCategory.QuestFailure, "Kills@Done", E.Tell("keep hunting")));

        [TestMethod]
        public void KillCounter_BelowItsLimit_IsInProgress_AtIt_IsTurnIn()
        {
            Assert.AreEqual(QuestMarker.InProgress, Eval(KillCounterNpc(), new FakeQuestFacts().WorldQuest("Kills", maxSolves: 25).Row("Kills", 0)), "armed at 0");
            Assert.AreEqual(QuestMarker.InProgress, Eval(KillCounterNpc(), new FakeQuestFacts().WorldQuest("Kills", maxSolves: 25).Row("Kills", 24)));
            Assert.AreEqual(QuestMarker.TurnIn, Eval(KillCounterNpc(), new FakeQuestFacts().WorldQuest("Kills", maxSolves: 25).Row("Kills", 25)));
        }

        [TestMethod]
        public void KillCounter_WithNoSolveLimit_OrNotHeld_IsNone()
        {
            Assert.AreEqual(QuestMarker.None, Eval(KillCounterNpc(), new FakeQuestFacts().WorldQuest("Kills").Row("Kills", 3)), "no limit: InqQuest can only succeed on a cooldown");
            Assert.AreEqual(QuestMarker.None, Eval(KillCounterNpc(), new FakeQuestFacts().WorldQuest("Kills", maxSolves: 25)), "not started");
        }

        [TestMethod]
        public void RefundOnly_FromAGiveEntry_IsNone()
        {
            // Companion to Refund_PlusAStateChangingStamp_IsStillTurnIn: the same 38969 tail without the stamp. The
            // TakeItems is satisfied and the Give is the only award-shaped emote, so only refund detection keeps this
            // from reading TurnIn.
            var npc = E.List(E.Give(38964, E.A(EmoteType.DirectBroadcast, "bite"), E.Take(38965, -1), E.GiveItem(38965)));

            var facts = new FakeQuestFacts();
            facts.AddToPack(38964, 1);
            facts.AddToPack(38965, 1);

            Assert.AreEqual(QuestMarker.None, Eval(npc, facts));
        }

        private static FakeQuestFacts HoldingTokenAndOther(int others = 1)
        {
            var facts = Holding(Token);
            facts.AddToPack(Other, others);
            return facts;
        }

        [TestMethod]
        public void TakeInsideAGotoTarget_ThenGiveInTheOuterSet_IsARefund()
        {
            var npc = E.List(
                E.Refuse(Token, E.Goto("G"), E.GiveItem(Other)),
                E.On(EmoteCategory.GotoSet, "G", E.Take(Other, 1)));

            Assert.AreEqual(QuestMarker.None, Eval(npc, HoldingTokenAndOther()));
        }

        [TestMethod]
        public void TakeInsideABranchTarget_ThenGiveInTheOuterSet_IsARefund()
        {
            var npc = E.List(
                E.Refuse(Token, E.InqOwns("Has", Other, 1), E.GiveItem(Other)),
                E.On(EmoteCategory.TestSuccess, "Has", E.Take(Other, 1)));

            Assert.AreEqual(QuestMarker.None, Eval(npc, HoldingTokenAndOther()));
        }

        [TestMethod]
        public void TakeInASetTheWalkSkipped_StillMakesTheOuterGiveARefund()
        {
            // Two selectable GotoSet sets: the first reads None so the walk stops there, but the roll could run the
            // second, whose TakeItems makes the outer Give a refund.
            var npc = E.List(
                E.Refuse(Token, E.Goto("G"), E.GiveItem(Other)),
                E.Set(EmoteCategory.GotoSet, "G", null, 0.5f, E.Tell()),
                E.Set(EmoteCategory.GotoSet, "G", null, 1f, E.Take(Other, 1)));

            Assert.AreEqual(QuestMarker.None, Eval(npc, HoldingTokenAndOther()));
        }

        [TestMethod]
        public void CountAfterATakeOnThePath_SeesTheItemsGone()
        {
            var npc = E.List(
                E.Refuse(Token, E.Take(Other, 1), E.InqOwns("Still", Other, 1)),
                E.On(EmoteCategory.TestSuccess, "Still", E.AwardXP()));

            Assert.AreEqual(QuestMarker.None, Eval(npc, HoldingTokenAndOther(1)), "the only one was taken");
            Assert.AreEqual(QuestMarker.TurnIn, Eval(npc, HoldingTokenAndOther(2)), "one is left");

            var all = E.List(
                E.Refuse(Token, E.Take(Other, -1), E.InqOwns("Still", Other, 1)),
                E.On(EmoteCategory.TestSuccess, "Still", E.AwardXP()));

            Assert.AreEqual(QuestMarker.None, Eval(all, HoldingTokenAndOther(5)), "TakeItems -1 takes them all");
        }

        // ---- IncrementQuest / SetQuestCompletions edge cases ----

        [TestMethod]
        public void IncrementQuest_NullMessage_AbandonsOnlyWhenItWouldLoop()
        {
            var loops = E.List(E.Give(Token, E.A(EmoteType.IncrementQuest, null, amount: 1), E.AwardXP()));
            Assert.AreEqual(QuestMarker.None, Eval(loops, Holding(Token)), "Amount 1: Update(null) throws");

            var defaulted = E.List(E.Give(Token, E.A(EmoteType.IncrementQuest, null), E.AwardXP()));
            Assert.AreEqual(QuestMarker.None, Eval(defaulted, Holding(Token)), "a null Amount defaults to 1");

            foreach (var amount in new[] { 0, -1 })
            {
                var noLoop = E.List(E.Give(Token, E.A(EmoteType.IncrementQuest, null, amount: amount), E.AwardXP()));
                Assert.AreEqual(QuestMarker.TurnIn, Eval(noLoop, Holding(Token)), $"Amount {amount}: the loop never runs, nothing throws");
            }
        }

        [TestMethod]
        public void IncrementQuest_ZeroAmount_IsNoWrite()
        {
            List<PropertiesEmote> Npc(int amount) => E.List(
                E.Use(E.InqQuest("Q")),
                E.On(EmoteCategory.QuestFailure, "Q", E.A(EmoteType.IncrementQuest, "Q", amount: amount)));

            Assert.AreEqual(QuestMarker.Available, Eval(Npc(1), new FakeQuestFacts().WorldQuest("Q")));
            Assert.AreEqual(QuestMarker.InProgress, Eval(Npc(0), new FakeQuestFacts().WorldQuest("Q")));
        }

        [TestMethod]
        public void SetQuestCompletions_NullMessage_Abandons_NullAmount_IsANoOp()
        {
            var nullMessage = E.List(E.Give(Token, E.A(EmoteType.SetQuestCompletions, null, amount: 0), E.AwardXP()));
            Assert.AreEqual(QuestMarker.None, Eval(nullMessage, Holding(Token)), "GetQuestName(null) throws");

            var nullAmount = E.List(E.Give(Token, E.A(EmoteType.SetQuestCompletions, null), E.AwardXP()));
            Assert.AreEqual(QuestMarker.TurnIn, Eval(nullAmount, Holding(Token)), "a null Amount skips the call, nothing throws");
        }

        // ---- F2: when the roll can pick different sets, the lowest counts ----

        [TestMethod]
        public void TwoSelectableSets_TheLowerCounts()
        {
            var npc = E.List(
                E.Set(EmoteCategory.Refuse, null, Token, 0.3f, E.Tell("not yet")),
                E.Set(EmoteCategory.Refuse, null, Token, 1f, E.AwardXP()));

            Assert.AreEqual(QuestMarker.None, Eval(npc, Holding(Token)));
        }

        [TestMethod]
        public void TwoSelectableBranchSets_TheLowerCounts()
        {
            // The same rule inside a branch (Walk.Category), not only at the item entry.
            var npc = E.List(
                E.Use(E.InqQuest("Offer")),
                E.Set(EmoteCategory.QuestFailure, "Offer", null, 0.3f, E.Tell("maybe later")),
                E.Set(EmoteCategory.QuestFailure, "Offer", null, 1f, E.Stamp("Offer")));

            Assert.AreEqual(QuestMarker.InProgress, Eval(npc, new FakeQuestFacts().WorldQuest("Offer")));

            var single = E.List(
                E.Use(E.InqQuest("Offer")),
                E.Set(EmoteCategory.QuestFailure, "Offer", null, 1f, E.Stamp("Offer")));

            Assert.AreEqual(QuestMarker.Available, Eval(single, new FakeQuestFacts().WorldQuest("Offer")), "control");
        }

        [TestMethod]
        public void ARollThatCanSelectNothing_IsNone()
        {
            var npc = E.List(E.Set(EmoteCategory.Refuse, null, Token, 0.5f, E.AwardXP()));

            Assert.AreEqual(QuestMarker.None, Eval(npc, Holding(Token)));
        }

        [TestMethod]
        public void OneSetThatAlwaysRuns_CountsAsItself()
        {
            var npc = E.List(E.Set(EmoteCategory.Refuse, null, Token, 1f, E.AwardXP()));

            Assert.AreEqual(QuestMarker.TurnIn, Eval(npc, Holding(Token)));
        }

        // ---- F3: live throws abandon the rest of the set ----

        [TestMethod]
        public void NullQuestName_AbandonsTheRestOfTheSet()
        {
            foreach (var type in new[] { EmoteType.InqQuest, EmoteType.InqQuestSolves, EmoteType.UpdateQuest, EmoteType.StampQuest })
            {
                var npc = E.List(E.Give(Token, E.A(type, null), E.AwardXP()));

                Assert.AreEqual(QuestMarker.None, Eval(npc, Holding(Token)), type.ToString());
            }

            // Control: the same set with a real quest name reaches the award.
            var control = E.List(E.Give(Token, E.Stamp("Real"), E.AwardXP()));
            Assert.AreEqual(QuestMarker.TurnIn, Eval(control, Holding(Token)));
        }

        [TestMethod]
        public void NullSkillAwardAmount_AbandonsTheRestOfTheSet()
        {
            foreach (var type in new[] { EmoteType.AwardSkillPoints, EmoteType.AwardSkillXP })
            {
                var npc = E.List(E.Give(Token, E.A(type, stat: (int)Skill.MeleeDefense), E.AwardXP()));

                Assert.AreEqual(QuestMarker.None, Eval(npc, Holding(Token)), type.ToString());

                var ok = E.List(E.Give(Token, E.A(type, stat: (int)Skill.MeleeDefense, amount: 1)));
                Assert.AreEqual(QuestMarker.TurnIn, Eval(ok, Holding(Token)), type + " with an amount");
            }
        }

        // ---- R3: a non-Give award outside a hand-in is green, with or without a write ----

        [TestMethod]
        public void AwardBehindAQuestPredicate_WithNoWrite_IsTurnIn()
        {
            var npc = E.List(
                E.Use(E.InqQuest("Q")),
                E.On(EmoteCategory.QuestSuccess, "Q", E.AwardXP()));

            var facts = new FakeQuestFacts().WorldQuest("Q", maxSolves: 1).Row("Q", 1);

            Assert.AreEqual(QuestMarker.TurnIn, Eval(npc, facts), "R3: the success branch pays on every talk");
        }

        [TestMethod]
        public void R3_UngatedNonGiveAward_IsTurnIn_EveryKind()
        {
            var awards = new[]
            {
                E.AwardXP(),
                E.A(EmoteType.AwardLuminance, amount64: 1000),
                E.A(EmoteType.AwardSkillXP, amount: 7000, stat: (int)Skill.Run),
                E.A(EmoteType.AwardTrainingCredits, amount: 1),
                E.A(EmoteType.CreateTreasure),
                E.A(EmoteType.AddCharacterTitle, amount: 19),
            };

            foreach (var award in awards)
            {
                Assert.AreEqual(QuestMarker.TurnIn, Eval(E.List(E.Use(E.Tell(), award)), new FakeQuestFacts()), ((EmoteType)award.Type).ToString());

                // With a state-changing write in the same set, still green (R3 holds with or without a write).
                Assert.AreEqual(QuestMarker.TurnIn, Eval(E.List(E.Use(E.Stamp("Met"), award)), new FakeQuestFacts().WorldQuest("Met")), ((EmoteType)award.Type) + " + stamp");
            }
        }

        [TestMethod]
        public void R4_GiveInASetWithAStateChangingWrite_IsAvailable()
        {
            // No quest predicate on the path: only the write in the same set makes this Give a quest-start item.
            var npc = E.List(E.Use(E.GiveItem(Other), E.Stamp("Started")));

            Assert.AreEqual(QuestMarker.Available, Eval(npc, new FakeQuestFacts().WorldQuest("Started")), "R4: the write is in the set, after the Give");

            var stampFirst = E.List(E.Use(E.Stamp("Started"), E.GiveItem(Other)));
            Assert.AreEqual(QuestMarker.Available, Eval(stampFirst, new FakeQuestFacts().WorldQuest("Started")), "R4: the write is in the set, before the Give");
        }

        [TestMethod]
        public void R4_ReplacementGive_PastAnOwnedHeldQuest_IsNone_FreshIsAvailable()
        {
            // The Roderick shape: InqQuest on a flag the NPC stamps; success (held) re-gives the item, failure stamps it
            // and gives it. Held: a replacement, not an offer. Fresh: a quest-start item.
            var npc = E.List(
                E.Use(E.InqQuest("Met")),
                E.On(EmoteCategory.QuestSuccess, "Met", E.GiveItem(Other)),
                E.On(EmoteCategory.QuestFailure, "Met", E.Stamp("Met"), E.GiveItem(Other)));

            var held = new FakeQuestFacts().WorldQuest("Met", maxSolves: 1).Row("Met", 1);
            Assert.AreEqual(QuestMarker.None, Eval(npc, held), "R4 exclusion, and R13: the only stamp is at max");

            Assert.AreEqual(QuestMarker.Available, Eval(npc, new FakeQuestFacts().WorldQuest("Met", maxSolves: 1)), "R4: fresh");

            // A held flag this NPC never writes is not owned: the Give stays an offer.
            var notOwned = E.List(
                E.Use(E.InqQuest("Elsewhere")),
                E.On(EmoteCategory.QuestSuccess, "Elsewhere", E.GiveItem(Other)));
            Assert.AreEqual(QuestMarker.Available, Eval(notOwned, new FakeQuestFacts().WorldQuest("Elsewhere", maxSolves: 1).Row("Elsewhere", 1)), "not owned");
        }

        [TestMethod]
        public void R4_WriteInAnEnclosingSet_CarriesIntoANestedGive()
        {
            var npc = E.List(
                E.Use(E.Stamp("Started"), E.Goto("hand")),
                E.On(EmoteCategory.GotoSet, "hand", E.GiveItem(Other)));

            Assert.AreEqual(QuestMarker.Available, Eval(npc, new FakeQuestFacts().WorldQuest("Started")));
        }

        [TestMethod]
        public void R5_GiveWithAWriteThatChangesNothing_IsAvailable()
        {
            // The stamp is at max solves (a no-op write), so the path has no quest involvement: an ungated Give is a
            // start or step (owner ruling 2026-12-10), so yellow, never green.
            var npc = E.List(E.Use(E.GiveItem(Other), E.Stamp("Done")));
            var facts = new FakeQuestFacts().WorldQuest("Done", maxSolves: 1).Row("Done", 1);

            Assert.AreEqual(QuestMarker.Available, Eval(npc, facts));

            var noRow = E.List(E.Use(E.GiveItem(Other), E.Stamp("Unknown")));
            Assert.AreEqual(QuestMarker.Available, Eval(noRow, new FakeQuestFacts()), "a write on a quest with no world row never changes state here");
        }

        [TestMethod]
        public void R5_UngatedGive_ItemNotCarried_IsAvailable()
        {
            var npc = E.List(E.Use(E.GiveItem(Other)));

            Assert.AreEqual(QuestMarker.Available, Eval(npc, new FakeQuestFacts()));
            Assert.AreEqual(QuestMarker.Available, Eval(npc, Holding(Token)), "carrying a different item changes nothing");
        }

        [TestMethod]
        public void R5_UngatedGive_ItemAlreadyCarried_IsStillAvailable()
        {
            // Worcer shape: every talk hands out the same list. Owner ruling 2026-12-10: still yellow after taking
            // it, because the quest is still to be finished and handed in. A carried-item exclusion must not return.
            var npc = E.List(E.Use(E.GiveItem(Other)));

            Assert.AreEqual(QuestMarker.Available, Eval(npc, Holding(Other)));
            Assert.AreEqual(QuestMarker.Available, Eval(npc, Holding(Other, 3)), "carrying several changes nothing");
        }

        [TestMethod]
        public void R5_GiveInATurnInContext_IsStillTurnIn_AndANonGiveAwardOnTalkIsStillTurnIn()
        {
            // R1: the Give is the payout of a hand-in (the quest completion), so green.
            var handIn = E.List(E.Give(Token, E.GiveItem(Other)));
            Assert.AreEqual(QuestMarker.TurnIn, Eval(handIn, Holding(Token)));

            // R3: a non-Give award on a bare talk pays on every talk, so green.
            var xp = E.List(E.Use(E.AwardXP()));
            Assert.AreEqual(QuestMarker.TurnIn, Eval(xp, new FakeQuestFacts()));
        }

        [TestMethod]
        public void R6_RefundOutsideATurnIn_IsStillNotAnAward()
        {
            // A Use set that takes a token (short, so no item gate) and hands the same wcid back: a refund, never R5.
            var npc = E.List(E.Use(E.Take(Token, 2), E.GiveItem(Token)));

            Assert.AreEqual(QuestMarker.None, Eval(npc, Holding(Token, 1)));
        }

        [TestMethod]
        public void R8_UngatedWrite_NeedsAWorldRow()
        {
            var npc = E.List(E.Use(E.Stamp("Met")));

            Assert.AreEqual(QuestMarker.Available, Eval(npc, new FakeQuestFacts().WorldQuest("Met")), "never held, world row");
            Assert.AreEqual(QuestMarker.None, Eval(npc, new FakeQuestFacts()), "R14: no world row");
        }

        [TestMethod]
        public void R9_UngatedWrite_OnAHeldFiniteCounter_PartWay_IsAvailable()
        {
            // A lever sequence: every pull stamps a max-5 counter.
            var npc = E.List(E.Use(E.Stamp("Pulls")));

            Assert.AreEqual(QuestMarker.Available, Eval(npc, new FakeQuestFacts().WorldQuest("Pulls", maxSolves: 5).Row("Pulls", 2)), "2 of 5, solvable now");
            Assert.AreEqual(QuestMarker.None, Eval(npc, new FakeQuestFacts().WorldQuest("Pulls", maxSolves: 5).Row("Pulls", 5)), "R13: at max solves");

            var cooling = new FakeQuestFacts().WorldQuest("Pulls", minDelta: 100, maxSolves: 5);
            cooling.Row("Pulls", 2, cooling.NowUnix - 10);
            var result = QuestStatusEvaluator.Evaluate(npc, cooling, null);
            Assert.AreEqual(QuestMarker.InProgress, result.Status, "R10/R12: on cooldown, grey");
            Assert.AreEqual(QuestMarker.Available, result.FlipStatus, "R12: flips to yellow at expiry");
        }

        [TestMethod]
        public void R10_UngatedWrite_OnAHeldUnlimitedQuest_IsGrey_AndOnAHeldMaxOneIsDone()
        {
            var npc = E.List(E.Use(E.Stamp("Talks")));

            Assert.AreEqual(QuestMarker.InProgress, Eval(npc, new FakeQuestFacts().WorldQuest("Talks").Row("Talks", 3)), "held unlimited: the giver fallback");

            Assert.AreEqual(QuestMarker.None, Eval(E.List(E.Use(E.Stamp("Once"))), new FakeQuestFacts().WorldQuest("Once", maxSolves: 1).Row("Once", 1)), "held max 1: done");
        }

        [TestMethod]
        public void R12_CooldownFlipsToGreen()
        {
            // A daily payout: InqQuest on the timer, failure pays XP and restamps it.
            var npc = E.List(
                E.Use(E.InqQuest("Daily")),
                E.On(EmoteCategory.QuestSuccess, "Daily", E.Tell("come back tomorrow")),
                E.On(EmoteCategory.QuestFailure, "Daily", E.Stamp("Daily"), E.AwardXP()));

            var facts = new FakeQuestFacts().WorldQuest("Daily", minDelta: 72000);
            facts.Row("Daily", 1, facts.NowUnix - 1000);

            var result = QuestStatusEvaluator.Evaluate(npc, facts, null);

            Assert.AreEqual(QuestMarker.InProgress, result.Status);
            Assert.AreEqual(facts.NowUnix - 1000 + 72000, result.FlipAtUnix);
            Assert.AreEqual(QuestMarker.TurnIn, result.FlipStatus, "R3 at expiry");
        }

        [TestMethod]
        public void R14_UpdateQuestWithNoWorldRow_InAHandIn_IsNone()
        {
            // A rowless UpdateQuest write contributes nothing, as the other writes do (their CanSolve is false
            // without a row). The QuestSuccess branch is still walked: with a paying success set the hand-in is green.
            var npc = E.List(E.Give(Token, E.A(EmoteType.UpdateQuest, "NoRow")));

            Assert.AreEqual(QuestMarker.None, Eval(npc, Holding(Token)));

            var paying = E.List(
                E.Give(Token, E.A(EmoteType.UpdateQuest, "NoRow")),
                E.On(EmoteCategory.QuestSuccess, "NoRow", E.AwardXP()));
            Assert.AreEqual(QuestMarker.TurnIn, Eval(paying, Holding(Token)), "control: the success branch is followed");
        }

        [TestMethod]
        public void UseSets_RandomRoll_TheLowerCounts_AndTwoPayingGiveSetsAreTurnIn()
        {
            // The roll can pick the Tell-only set, so the AwardXP set at p=0.3 does not make the NPC green.
            var npc = E.List(
                E.Set(EmoteCategory.Use, null, null, 0.3f, E.AwardXP()),
                E.Set(EmoteCategory.Use, null, null, 1f, E.Tell("hello")));
            Assert.AreEqual(QuestMarker.None, Eval(npc, new FakeQuestFacts()));

            // Every set the roll can pick for the held wcid pays: green.
            var gives = E.List(
                E.Set(EmoteCategory.Give, null, Token, 0.5f, E.AwardXP()),
                E.Set(EmoteCategory.Give, null, Token, 1f, E.GiveItem(Other)));
            Assert.AreEqual(QuestMarker.TurnIn, Eval(gives, Holding(Token)));
        }

        [TestMethod]
        public void R14_NoAwardAndNoWrite_IsNone_EvenBehindQuestPredicates()
        {
            // R3, R4 and R5 fire only on an award: a quest-gated tree of lines stays None.
            var npc = E.List(
                E.Use(E.InqQuest("Q"), E.Erase("Other")),
                E.On(EmoteCategory.QuestSuccess, "Q", E.Tell("again?")),
                E.On(EmoteCategory.QuestFailure, "Q", E.Tell("hello"), E.A(EmoteType.Motion)));

            Assert.AreEqual(QuestMarker.None, Eval(npc, new FakeQuestFacts().WorldQuest("Q")));
            Assert.AreEqual(QuestMarker.None, Eval(npc, new FakeQuestFacts().WorldQuest("Q").Row("Q", 1)));
        }

        [TestMethod]
        public void AwardXP_WithOnlyAmount64_IsAnAward()
        {
            var npc = E.List(E.Give(Token, E.A(EmoteType.AwardXP, amount64: 8_700_000)));

            Assert.AreEqual(QuestMarker.TurnIn, Eval(npc, Holding(Token)));

            var zero = E.List(E.Give(Token, E.A(EmoteType.AwardXP)));
            Assert.AreEqual(QuestMarker.None, Eval(zero, Holding(Token)), "no amount at all awards nothing");
        }

        // ---- F7: UpdateQuest ----

        /// <summary>Use -> UpdateQuest(Q); success -> InqOwnsItems(token) -> award (TurnIn when held); failure talks.</summary>
        private static List<PropertiesEmote> UpdateNpc() => E.List(
            E.Use(E.A(EmoteType.UpdateQuest, "Q")),
            E.On(EmoteCategory.QuestSuccess, "Q", E.InqOwns("HasToken", Token, 1)),
            E.On(EmoteCategory.TestSuccess, "HasToken", E.AwardXP()),
            E.On(EmoteCategory.QuestFailure, "Q", E.Tell("not yet")));

        [TestMethod]
        public void UpdateQuest_NoRow_AddsIt_AndTakesQuestSuccess()
        {
            Assert.AreEqual(QuestMarker.TurnIn, Eval(UpdateNpc(), Holding(Token).WorldQuest("Q", minDelta: 100)));
            Assert.AreEqual(QuestMarker.Available, Eval(UpdateNpc(), new FakeQuestFacts().WorldQuest("Q", minDelta: 100)), "the add itself is an offer");
        }

        [TestMethod]
        public void UpdateQuest_RowOnCooldown_TakesQuestFailure()
        {
            var facts = Holding(Token).WorldQuest("Q", minDelta: 100);
            facts.Row("Q", 1, facts.NowUnix - 10);

            Assert.AreEqual(QuestMarker.InProgress, Eval(UpdateNpc(), facts));
        }

        [TestMethod]
        public void UpdateQuest_RowOffCooldown_StampsAndTakesQuestSuccess()
        {
            var facts = Holding(Token).WorldQuest("Q", minDelta: 100);
            facts.Row("Q", 1, facts.NowUnix - 100);

            Assert.AreEqual(QuestMarker.TurnIn, Eval(UpdateNpc(), facts));

            var empty = new FakeQuestFacts().WorldQuest("Q", minDelta: 100);
            empty.Row("Q", 1, empty.NowUnix - 100);
            Assert.AreEqual(QuestMarker.Available, Eval(UpdateNpc(), empty), "the re-stamp is an offer");
        }

        // ---- F7: quest bits ----

        private static List<PropertiesEmote> BitsNpc(EmoteType type) => E.List(
            E.Use(E.A(type, "Bits", amount: 4)),
            E.On(EmoteCategory.QuestSuccess, "Bits", E.Stamp("Offer")),
            E.On(EmoteCategory.QuestFailure, "Bits", E.Tell()));

        private static FakeQuestFacts BitsFacts(int? solves)
        {
            var facts = new FakeQuestFacts().WorldQuest("Offer").WorldQuest("Bits");
            if (solves.HasValue)
                facts.Row("Bits", solves.Value);
            return facts;
        }

        [TestMethod]
        public void InqQuestBitsOn_FollowsTheBitTest()
        {
            Assert.AreEqual(QuestMarker.InProgress, Eval(BitsNpc(EmoteType.InqQuestBitsOn), BitsFacts(null)), "has=false is failure");
            Assert.AreEqual(QuestMarker.Available, Eval(BitsNpc(EmoteType.InqQuestBitsOn), BitsFacts(5)), "bit 4 set");
            Assert.AreEqual(QuestMarker.InProgress, Eval(BitsNpc(EmoteType.InqQuestBitsOn), BitsFacts(3)), "bit 4 clear");
        }

        [TestMethod]
        public void InqQuestBitsOff_FollowsTheBitTest()
        {
            Assert.AreEqual(QuestMarker.Available, Eval(BitsNpc(EmoteType.InqQuestBitsOff), BitsFacts(null)), "has=false is success");
            Assert.AreEqual(QuestMarker.InProgress, Eval(BitsNpc(EmoteType.InqQuestBitsOff), BitsFacts(5)), "bit 4 set");
            Assert.AreEqual(QuestMarker.Available, Eval(BitsNpc(EmoteType.InqQuestBitsOff), BitsFacts(3)), "bit 4 clear");
        }

        // ---- F7: stat inquiries, through a Give entry so success reads TurnIn and failure None ----

        private static List<PropertiesEmote> StatGate(PropertiesEmoteAction inquiry, bool withNoQuality = false)
        {
            var sets = E.List(
                E.Give(Token, inquiry),
                E.On(EmoteCategory.TestSuccess, inquiry.Message, E.AwardXP()),
                E.On(EmoteCategory.TestFailure, inquiry.Message, E.Tell()));

            if (withNoQuality)
                sets.Add(E.On(EmoteCategory.TestNoQuality, inquiry.Message, E.AwardXP(7)));

            return sets;
        }

        [TestMethod]
        public void MissingStat_WithoutTestNoQuality_IsFailure_WithIt_IsTestNoQuality()
        {
            var inquiry = E.A(EmoteType.InqBoolStat, "B", stat: (int)PropertyBool.IsAdmin);

            Assert.AreEqual(QuestMarker.None, Eval(StatGate(inquiry), Holding(Token)), "missing bool reads false");
            Assert.AreEqual(QuestMarker.TurnIn, Eval(StatGate(inquiry, withNoQuality: true), Holding(Token)), "missing with a TestNoQuality set runs it");

            var present = Holding(Token);
            present.Bools[PropertyBool.IsAdmin] = false;
            Assert.AreEqual(QuestMarker.None, Eval(StatGate(inquiry, withNoQuality: true), present), "present runs the normal branch");
        }

        [TestMethod]
        public void IntStat_MinAndMaxAreInclusive()
        {
            var inquiry = E.A(EmoteType.InqIntStat, "I", min: 10, max: 20, stat: (int)PropertyInt.Age);

            foreach (var (value, expected) in new[] { (9, QuestMarker.None), (10, QuestMarker.TurnIn), (20, QuestMarker.TurnIn), (21, QuestMarker.None) })
            {
                var facts = Holding(Token);
                facts.Ints[PropertyInt.Age] = value;
                Assert.AreEqual(expected, Eval(StatGate(inquiry), facts), value.ToString());
            }
        }

        [TestMethod]
        public void InqQuestSolves_MinAndMaxAreInclusive()
        {
            var npc = E.List(
                E.Use(E.InqSolves("S", 3, 5)),
                E.On(EmoteCategory.QuestSuccess, "S", E.Stamp("Offer")),
                E.On(EmoteCategory.QuestFailure, "S", E.Tell()));

            foreach (var (solves, expected) in new[] { (2, QuestMarker.InProgress), (3, QuestMarker.Available), (5, QuestMarker.Available), (6, QuestMarker.InProgress) })
            {
                var facts = new FakeQuestFacts().WorldQuest("Offer").WorldQuest("S").Row("S", solves);
                Assert.AreEqual(expected, Eval(npc, facts), solves.ToString());
            }
        }

        [TestMethod]
        public void BoolStat()
        {
            var inquiry = E.A(EmoteType.InqBoolStat, "B", stat: (int)PropertyBool.Stuck);
            var facts = Holding(Token);

            facts.Bools[PropertyBool.Stuck] = true;
            Assert.AreEqual(QuestMarker.TurnIn, Eval(StatGate(inquiry), facts));

            facts.Bools[PropertyBool.Stuck] = false;
            Assert.AreEqual(QuestMarker.None, Eval(StatGate(inquiry), facts));
        }

        [TestMethod]
        public void FloatStat()
        {
            var inquiry = E.A(EmoteType.InqFloatStat, "F", stat: (int)PropertyFloat.DefaultScale, minDbl: 1.0, maxDbl: 2.0);
            var facts = Holding(Token);

            facts.Floats[PropertyFloat.DefaultScale] = 2.0;
            Assert.AreEqual(QuestMarker.TurnIn, Eval(StatGate(inquiry), facts));

            facts.Floats[PropertyFloat.DefaultScale] = 2.5;
            Assert.AreEqual(QuestMarker.None, Eval(StatGate(inquiry), facts));
        }

        [TestMethod]
        public void StringStat()
        {
            var inquiry = E.A(EmoteType.InqStringStat, "T", stat: (int)PropertyString.Title, testString: "Knight");
            var facts = Holding(Token);

            facts.Strings[PropertyString.Title] = "Knight";
            Assert.AreEqual(QuestMarker.TurnIn, Eval(StatGate(inquiry), facts));

            facts.Strings[PropertyString.Title] = "knight";
            Assert.AreEqual(QuestMarker.None, Eval(StatGate(inquiry), facts), "string.Equals is ordinal and case-sensitive");
        }

        [TestMethod]
        public void Int64Stat()
        {
            var inquiry = E.A(EmoteType.InqInt64Stat, "L", stat: (int)PropertyInt64.AvailableLuminance, min64: 1_000_000);
            var facts = Holding(Token);

            facts.Int64s[PropertyInt64.AvailableLuminance] = 1_000_000;
            Assert.AreEqual(QuestMarker.TurnIn, Eval(StatGate(inquiry), facts));

            facts.Int64s[PropertyInt64.AvailableLuminance] = 999_999;
            Assert.AreEqual(QuestMarker.None, Eval(StatGate(inquiry), facts));
        }

        [TestMethod]
        public void Int64Stat_a_luminance_ceiling_at_the_retail_cap_is_open()
        {
            var inquiry = E.A(EmoteType.InqInt64Stat, "L", stat: (int)PropertyInt64.AvailableLuminance, min64: 100_000, max64: 1_500_000);
            var facts = Holding(Token);

            facts.Int64s[PropertyInt64.AvailableLuminance] = 1_500_001;
            Assert.AreEqual(QuestMarker.TurnIn, Eval(StatGate(inquiry), facts), "banked Luminance is uncapped, so this can afford it");

            facts.Int64s[PropertyInt64.AvailableLuminance] = 99_999;
            Assert.AreEqual(QuestMarker.None, Eval(StatGate(inquiry), facts));
        }

        [TestMethod]
        public void SkillStats()
        {
            var facts = Holding(Token);
            facts.Skills[Skill.MeleeDefense] = (Current: 300, Base: 200, Advancement: SkillAdvancementClass.Trained);

            Assert.AreEqual(QuestMarker.TurnIn, Eval(StatGate(E.A(EmoteType.InqSkillStat, "K", min: 250, stat: (int)Skill.MeleeDefense)), facts), "current 300");
            Assert.AreEqual(QuestMarker.None, Eval(StatGate(E.A(EmoteType.InqRawSkillStat, "K", min: 250, stat: (int)Skill.MeleeDefense)), facts), "base 200");
            Assert.AreEqual(QuestMarker.TurnIn, Eval(StatGate(E.A(EmoteType.InqSkillTrained, "K", stat: (int)Skill.MeleeDefense)), facts));
            Assert.AreEqual(QuestMarker.None, Eval(StatGate(E.A(EmoteType.InqSkillSpecialized, "K", stat: (int)Skill.MeleeDefense)), facts));
        }
    }
}
