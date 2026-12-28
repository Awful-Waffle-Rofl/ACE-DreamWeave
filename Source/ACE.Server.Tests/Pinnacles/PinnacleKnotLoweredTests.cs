using System;
using System.Collections.Generic;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Server.Knots;
using ACE.Server.Pinnacles;
using ACE.Server.Pinnacles.Harbinger;
using ACE.Server.Tests.ThreadDungeons;

namespace ACE.Server.Tests.Pinnacles
{
    /// <summary>
    /// /knot lower against the owner's open copy: a fight that has not begun was built at the old Knot level and would be
    /// walked back into (PinnacleEntryAction.ReuseArrival), so it is discarded; a begun attempt is never touched.
    /// </summary>
    [TestClass]
    public class PinnacleKnotLoweredTests
    {
        private const uint KnotGuid = 0x80000002;

        private static (PinnacleFight Fight, FakePinnacleWorld World) NewFight()
        {
            var world = new FakePinnacleWorld();
            var fight = new PinnacleFight(new HarbingerScript(), world, new PinnacleFightConfig { HoldSeconds = 600, ResumeGraceSeconds = 5 },
                ownerGuid: 0x50000001, knotGuid: KnotGuid, instance: 7, knotLevel: 239, seed: 42);
            fight.Tick(0);
            return (fight, world);
        }

        [TestMethod]
        public void An_unstarted_copy_of_the_lowered_Knot_is_discarded_with_no_Knot_report()
        {
            var (fight, world) = NewFight();
            Assert.AreEqual(PinnacleFightState.NotStarted, fight.State, "control");

            PinnacleFightManager.DiscardIfUnstarted(fight, KnotGuid, "Knot lowered");

            Assert.IsTrue(fight.IsEnded);
            CollectionAssert.DoesNotContain(world.Calls, "ReportAttemptLost", "nothing was charged");
        }

        private const string ClosedLine = "This trial has closed. Leave, then use your Knot again.";

        [TestMethod]
        public void An_owner_standing_in_the_discarded_copy_is_told_once()
        {
            var (fight, world) = NewFight();
            world.OwnerPresent = true;

            PinnacleFightManager.DiscardIfUnstarted(fight, KnotGuid, "Knot lowered");
            PinnacleFightManager.DiscardIfUnstarted(fight, KnotGuid, "Knot lowered");

            Assert.AreEqual(1, world.Told.Count(l => l == ClosedLine));
        }

        [TestMethod]
        public void An_owner_outside_the_discarded_copy_is_told_nothing()
        {
            var (fight, world) = NewFight();
            world.OwnerPresent = false;

            PinnacleFightManager.DiscardIfUnstarted(fight, KnotGuid, "Knot lowered");

            Assert.IsTrue(fight.IsEnded, "control: the copy is still discarded");
            CollectionAssert.DoesNotContain(world.Told, ClosedLine);
        }

        [TestMethod]
        public void Another_Knots_copy_is_left_alone()
        {
            var (fight, world) = NewFight();

            PinnacleFightManager.DiscardIfUnstarted(fight, KnotGuid + 1, "Knot lowered");

            Assert.IsFalse(fight.IsEnded);
            CollectionAssert.DoesNotContain(world.Told, ClosedLine);
        }

        [TestMethod]
        public void A_running_or_held_attempt_is_never_discarded()
        {
            var (fight, _) = NewFight();
            Assert.IsTrue(fight.TryBegin(0));

            PinnacleFightManager.DiscardIfUnstarted(fight, KnotGuid, "Knot lowered");
            Assert.AreEqual(PinnacleFightState.Running, fight.State);
            Assert.IsFalse(fight.IsEnded);

            fight.OwnerDied(1);
            Assert.AreEqual(PinnacleFightState.Held, fight.State, "control");

            PinnacleFightManager.DiscardIfUnstarted(fight, KnotGuid, "Knot lowered");
            Assert.IsFalse(fight.IsEnded);
        }

        [TestMethod]
        public void Yes_discards_the_unstarted_copy_after_the_level_is_written()
        {
            var src = PooledLootSourceText.Read("Source/ACE.Server/Knots/KnotLowering.cs");
            var apply = PooledLootSourceText.MethodBody(src, "private static void Apply(Player player, WorldObject knot, int requested)");

            var written = apply.IndexOf("player.UpdateProperty(knot, PropertyInt.KnotLevel, requested);", StringComparison.Ordinal);
            var discard = apply.IndexOf("PinnacleFightManager.DiscardUnstarted(player.Guid.Full, knot.Guid.Full,", StringComparison.Ordinal);

            Assert.IsTrue(written >= 0 && written < discard, apply);
        }

        // ---------------------------------------------------------------- /knot lower during the hold

        /// <summary>Held by the owner's death, the owner away at the lifestone.</summary>
        private static (PinnacleFight Fight, FakePinnacleWorld World) HeldFight()
        {
            var (fight, world) = NewFight();
            Assert.IsTrue(fight.TryBegin(0));
            fight.OwnerDied(1);
            world.OwnerPresent = false;
            Assert.AreEqual(PinnacleFightState.Held, fight.State, "control");
            return (fight, world);
        }

        private static bool GiveUpAble(PinnacleFight fight) => PinnacleFightManager.IsGiveUpAble(fight, KnotGuid, ownerInstance: 0);

        [TestMethod]
        public void A_held_attempt_is_given_up_as_a_hold_that_ran_out()
        {
            var (fight, world) = HeldFight();
            var (expired, expiredWorld) = HeldFight();
            expired.Tick(700);
            Assert.IsTrue(GiveUpAble(fight));

            Assert.IsTrue(fight.TryGiveUpHeld(KnotGuid));

            Assert.IsTrue(fight.IsEnded);
            Assert.AreEqual(expired.State, fight.State);
            Assert.AreEqual(1, world.Calls.Count(c => c == "ReportAttemptLost"), "the loss is reported once");
            Assert.AreEqual(1, world.Calls.Count(c => c == "ChargeEntry"), "no further charge");
            Assert.AreEqual(0, world.Calls.Count(c => c == "RefundEntry"), "no refund");

            string[] KnotCalls(FakePinnacleWorld w) => w.Calls.Where(c => c is "ChargeEntry" or "RefundEntry" or "ReportAttemptLost" or "ReportBossKilled" or "ReportCleared").ToArray();
            CollectionAssert.AreEqual(KnotCalls(expiredWorld), KnotCalls(world));

            var end = world.Ends.Single();
            Assert.AreEqual("expired", ACE.Server.Knots.KnotTelemetry.AttemptResultFor(end.Outcome, end.Reason, end.Refund, end.CacheDelivered));
            Assert.AreEqual(ACE.Server.Knots.KnotResume.None, PinnacleFightManager.ResumeKind(fight.State, fight.AwaitingDelivery, fight.Collecting), "the next use builds a fresh copy");
        }

        [TestMethod]
        public void A_sheltered_hold_can_be_given_up()
        {
            var (fight, world) = NewFight();
            world.Shelter = new PinnacleShelterSample(true, true, null);
            Assert.IsTrue(fight.TryBegin(0));
            world.OwnerPresent = false;
            fight.Tick(1);
            fight.Tick(2);
            Assert.IsTrue(fight.ShelteredHold, "control");

            Assert.IsTrue(GiveUpAble(fight));
            Assert.IsTrue(fight.TryGiveUpHeld(KnotGuid));
        }

        [TestMethod]
        public void A_running_attempt_is_not_given_up()
        {
            var (fight, world) = NewFight();
            Assert.IsTrue(fight.TryBegin(0));
            world.OwnerPresent = false;

            Assert.IsFalse(GiveUpAble(fight));
            Assert.IsFalse(fight.TryGiveUpHeld(KnotGuid));
            Assert.AreEqual(PinnacleFightState.Running, fight.State);
        }

        [TestMethod]
        public void An_armed_return_is_not_given_up()
        {
            var (fight, _) = HeldFight();
            Return(fight);

            Assert.IsFalse(GiveUpAble(fight));
            Assert.IsFalse(fight.TryGiveUpHeld(KnotGuid));
            Assert.AreEqual(PinnacleFightState.Held, fight.State);
        }

        [TestMethod]
        public void A_return_issued_but_not_yet_armed_is_not_given_up()
        {
            var (fight, _) = HeldFight();
            Assert.IsTrue(fight.TryClaimReturn());

            Assert.IsFalse(GiveUpAble(fight));
            Assert.IsFalse(fight.TryGiveUpHeld(KnotGuid));
            Assert.AreEqual(PinnacleFightState.Held, fight.State);
        }

        [TestMethod]
        public void A_return_after_the_give_up_is_refused()
        {
            var (fight, _) = HeldFight();
            Assert.IsTrue(fight.TryGiveUpHeld(KnotGuid));

            Assert.IsFalse(fight.TryClaimReturn());
        }

        [TestMethod]
        public void A_return_that_resumed_frees_the_next_hold_to_be_given_up()
        {
            var (fight, world) = HeldFight();
            Assert.IsTrue(fight.TryClaimReturn());
            world.OwnerPresent = true;
            fight.ArmResume();
            fight.Tick(2);
            fight.Tick(20);
            Assert.AreEqual(PinnacleFightState.Running, fight.State, "control");

            fight.OwnerDied(21);
            world.OwnerPresent = false;

            Assert.IsTrue(GiveUpAble(fight));
            Assert.IsTrue(fight.TryGiveUpHeld(KnotGuid));
        }

        [TestMethod]
        public void A_return_issued_as_the_owner_walked_out_still_holds_it_after_the_absence_hold()
        {
            var (fight, world) = NewFight();
            Assert.IsTrue(fight.TryBegin(0));
            world.OwnerPresent = false;
            Assert.IsTrue(fight.TryClaimReturn());

            fight.Tick(1);
            Assert.AreEqual(PinnacleFightState.Held, fight.State, "control");

            Assert.IsFalse(fight.TryGiveUpHeld(KnotGuid));
        }

        [TestMethod]
        public void An_owner_in_the_copy_is_not_given_up()
        {
            var (fight, world) = HeldFight();
            Assert.IsFalse(PinnacleFightManager.IsGiveUpAble(fight, KnotGuid, ownerInstance: fight.Instance), "the owner's own snapshot");

            world.OwnerPresent = true;
            Assert.IsFalse(fight.TryGiveUpHeld(KnotGuid), "the fight's own check");
            Assert.AreEqual(PinnacleFightState.Held, fight.State);
        }

        [TestMethod]
        public void Another_Knots_held_attempt_is_not_given_up()
        {
            var (fight, _) = HeldFight();

            Assert.IsFalse(PinnacleFightManager.IsGiveUpAble(fight, KnotGuid + 1, 0));
            Assert.IsFalse(fight.TryGiveUpHeld(KnotGuid + 1));
            Assert.IsFalse(fight.IsEnded);
        }

        /// <summary>What the Player method feeds Judge, read off the fight the way PinnacleFightManager reads it.</summary>
        private static LowerVerdict JudgeNow(PinnacleFight fight, int? structure)
            => KnotLowering.Judge(342, 0, 300,
                !fight.IsEnded && PinnacleFightManager.ResumeKind(fight.State, fight.AwaitingDelivery, fight.Collecting) != KnotResume.None,
                structure, () => GiveUpAble(fight));

        /// <summary>A Yes, driven with the two threads' queues held by the test. Levels holds the level at each write.</summary>
        private sealed class Yes
        {
            public readonly Queue<Action> Fight = new Queue<Action>();
            public readonly Queue<Action> Owner = new Queue<Action>();
            public readonly List<bool> EndedAtLower = new List<bool>();
            public readonly List<LowerVerdict> Refused = new List<LowerVerdict>();
            public int Asked;

            public void Answer(PinnacleFight fight, LowerVerdict verdict, bool warned)
                => KnotLowering.Answer(verdict, warned,
                    refuse: v => Refused.Add(v),
                    askAgain: () => Asked++,
                    lower: () => EndedAtLower.Add(fight.IsEnded),
                    giveUpOnFightThread: done => Fight.Enqueue(() => done(fight.TryGiveUpHeld(KnotGuid))),
                    onOwnerThread: Owner.Enqueue,
                    afterFight: _ =>
                    {
                        var (step, refused) = KnotLowering.AfterFight(ownerLeaving: false, knotThere: true, () => JudgeNow(fight, structure: 1));

                        if (step == AfterFightStep.Lower)
                            EndedAtLower.Add(fight.IsEnded);
                        else
                            Refused.Add(refused);
                    });

            public void Run()
            {
                while (Fight.Count > 0)
                    Fight.Dequeue()();
                while (Owner.Count > 0)
                    Owner.Dequeue()();
            }
        }

        [TestMethod]
        public void The_Knot_is_lowered_only_after_the_fight_has_given_up()
        {
            var (fight, _) = HeldFight();
            var yes = new Yes();

            yes.Answer(fight, LowerVerdict.OkGivesUpAttempt, warned: true);
            Assert.AreEqual(0, yes.EndedAtLower.Count, "nothing is lowered before the fight's turn");
            Assert.IsFalse(fight.IsEnded);

            yes.Run();
            CollectionAssert.AreEqual(new[] { true }, yes.EndedAtLower, "lowered once, with the attempt already over");
            Assert.AreEqual(0, yes.Refused.Count);
        }

        [TestMethod]
        public void A_return_armed_between_Yes_and_the_fights_turn_keeps_the_attempt_and_the_level()
        {
            var (fight, _) = HeldFight();
            var yes = new Yes();

            yes.Answer(fight, LowerVerdict.OkGivesUpAttempt, warned: true);
            Return(fight);
            yes.Run();

            Assert.AreEqual(0, yes.EndedAtLower.Count);
            CollectionAssert.AreEqual(new[] { LowerVerdict.RunInProgress }, yes.Refused);
            Assert.AreEqual(PinnacleFightState.Held, fight.State);
        }

        [TestMethod]
        public void A_plain_Yes_never_gives_an_attempt_up()
        {
            var (fight, _) = HeldFight();
            var yes = new Yes();

            yes.Answer(fight, LowerVerdict.OkGivesUpAttempt, warned: false);
            yes.Run();

            Assert.AreEqual(1, yes.Asked);
            Assert.AreEqual(0, yes.EndedAtLower.Count);
            Assert.IsFalse(fight.IsEnded);
        }

        // ---------------------------------------------------------------- a return that never resumes

        /// <summary>A Knot return as PinnacleEncounter.Reenter makes it: claimed before the teleport, armed after it is issued.</summary>
        private static void Return(PinnacleFight fight)
        {
            Assert.IsTrue(fight.TryClaimReturn());
            fight.ArmResume();
        }

        private static void TickThrough(PinnacleFight fight, int from, int to)
        {
            for (var t = from; t <= to; t++)
                fight.Tick(t);
        }

        /// <summary>Still refused one second short of the limit, then given up.</summary>
        private static void AssertReleasedAfter(PinnacleFight fight, int awayFrom)
        {
            var limit = (int)PinnacleTunables.ReturnAbandonedSeconds;

            TickThrough(fight, awayFrom, awayFrom + limit - 1);
            Assert.IsFalse(GiveUpAble(fight), "not yet");

            fight.Tick(awayFrom + limit);
            Assert.IsTrue(GiveUpAble(fight));
            Assert.IsTrue(fight.TryGiveUpHeld(KnotGuid));
        }

        [TestMethod]
        public void An_owner_who_arrives_and_leaves_within_the_grace_can_lower_again()
        {
            var (fight, world) = HeldFight();
            Return(fight);
            world.OwnerPresent = true;
            TickThrough(fight, 2, 3);
            Assert.AreEqual(PinnacleFightState.Held, fight.State, "control: still in the grace");

            world.OwnerPresent = false;
            AssertReleasedAfter(fight, 4);
        }

        [TestMethod]
        public void An_owner_who_goes_offline_in_portal_space_can_lower_again()
        {
            var (fight, world) = HeldFight();
            Return(fight);
            world.OwnerInPortalSpace = true;
            world.OwnerOnline = false;

            AssertReleasedAfter(fight, 2);
        }

        [TestMethod]
        public void A_refused_teleport_leaves_the_owner_able_to_lower()
        {
            var (fight, _) = HeldFight();
            Return(fight);   // the follow-up is queued even when Player.Teleport refuses the move

            AssertReleasedAfter(fight, 2);
        }

        [TestMethod]
        public void A_second_death_within_the_grace_leaves_the_owner_able_to_lower()
        {
            var (fight, world) = HeldFight();
            Return(fight);
            world.OwnerPresent = true;
            TickThrough(fight, 2, 3);
            fight.OwnerDied(3);
            world.OwnerPresent = false;

            AssertReleasedAfter(fight, 4);
        }

        [TestMethod]
        public void A_slow_load_in_portal_space_is_not_released_and_still_resumes()
        {
            var (fight, world) = HeldFight();
            Return(fight);
            world.OwnerInPortalSpace = true;

            TickThrough(fight, 2, 62);
            Assert.IsFalse(GiveUpAble(fight));
            Assert.IsFalse(fight.TryGiveUpHeld(KnotGuid));

            world.OwnerPresent = true;
            world.OwnerInPortalSpace = false;
            TickThrough(fight, 63, 70);
            Assert.AreEqual(PinnacleFightState.Running, fight.State);
        }

        [TestMethod]
        public void Time_in_the_copy_starts_the_count_again()
        {
            var (fight, world) = HeldFight();
            Return(fight);
            TickThrough(fight, 2, 10);
            world.OwnerPresent = true;
            fight.Tick(11);
            world.OwnerPresent = false;
            TickThrough(fight, 12, 20);

            Assert.IsFalse(GiveUpAble(fight));
        }

        [TestMethod]
        public void A_newer_return_starts_the_count_again()
        {
            var (fight, _) = HeldFight();
            Return(fight);
            TickThrough(fight, 2, 10);
            Return(fight);   // its teleport has not started yet when the first one's time runs out
            TickThrough(fight, 11, 14);

            Assert.IsFalse(GiveUpAble(fight));
            Assert.IsFalse(fight.TryGiveUpHeld(KnotGuid));
        }

        [TestMethod]
        public void A_late_arrival_after_the_release_still_resumes()
        {
            var (fight, world) = HeldFight();
            Return(fight);
            TickThrough(fight, 2, 20);
            Assert.IsTrue(GiveUpAble(fight), "control: released");

            world.OwnerPresent = true;
            TickThrough(fight, 21, 30);

            Assert.AreEqual(PinnacleFightState.Running, fight.State);
        }

        [TestMethod]
        public void A_new_return_after_the_release_works_normally()
        {
            var (fight, world) = HeldFight();
            Return(fight);
            TickThrough(fight, 2, 20);
            Assert.IsTrue(GiveUpAble(fight), "control: released");

            Return(fight);
            Assert.IsFalse(GiveUpAble(fight), "the new return claims again");

            world.OwnerPresent = true;
            TickThrough(fight, 21, 30);
            Assert.AreEqual(PinnacleFightState.Running, fight.State);
        }

        [TestMethod]
        public void A_return_claimed_while_running_does_not_block_the_next_hold()
        {
            var (fight, world) = NewFight();
            Assert.IsTrue(fight.TryBegin(0));
            world.OwnerPresent = false;
            Return(fight);
            world.OwnerPresent = true;   // back before any tick saw them gone
            fight.Tick(1);
            fight.OwnerDied(2);
            world.OwnerPresent = false;

            Assert.IsTrue(GiveUpAble(fight));
        }

        [TestMethod]
        public void An_admin_jump_out_of_a_hold_spends_the_return()
        {
            var (fight, world) = HeldFight();
            Return(fight);
            fight.JumpToPhase(1, 2);
            fight.OwnerDied(3);
            world.OwnerPresent = false;

            Assert.IsTrue(GiveUpAble(fight));
        }

        [TestMethod]
        public void A_copy_that_is_gone_is_not_given_up()
        {
            var (fight, world) = HeldFight();
            world.IsLive = false;

            Assert.IsFalse(fight.TryGiveUpHeld(KnotGuid));
        }

        // ---------------------------------------------------------------- what feeds the pure rules

        [TestMethod]
        public void A_held_Knot_with_no_entry_left_is_not_given_up()
        {
            var (fight, _) = HeldFight();

            Assert.AreEqual(LowerVerdict.OkGivesUpAttempt, JudgeNow(fight, structure: 1), "control");
            Assert.AreEqual(LowerVerdict.RunInProgress, JudgeNow(fight, structure: 0));
            Assert.AreEqual(LowerVerdict.RunInProgress, JudgeNow(fight, structure: null));
        }

        [TestMethod]
        public void With_no_live_attempt_nothing_is_given_up()
        {
            Assert.AreEqual(LowerVerdict.Ok, KnotLowering.Judge(342, 0, 300, liveAttempt: false, 0, () => true));
        }

        [TestMethod]
        public void The_question_warns_only_when_it_gives_an_attempt_up()
        {
            var warned = KnotLowering.Question(342, 300, LowerVerdict.OkGivesUpAttempt);
            Assert.IsTrue(warned.GivesUpAttempt);
            Assert.AreEqual(KnotLowering.Prompt(342, 300, givesUpAttempt: true), warned.Prompt);

            var plain = KnotLowering.Question(342, 300, LowerVerdict.Ok);
            Assert.IsFalse(plain.GivesUpAttempt);
            Assert.AreEqual(KnotLowering.Prompt(342, 300), plain.Prompt);
        }

        [TestMethod]
        public void The_confirmation_remembers_whether_it_warned()
        {
            foreach (var warned in new[] { false, true })
                Assert.AreEqual(warned, new Confirmation_KnotLower(new ACE.Entity.ObjectGuid(0x50000001), KnotGuid, 300, warned).GivesUpAttempt);
        }

        [TestMethod]
        public void A_hold_that_ran_out_before_the_fights_turn_lowers_the_Knot()
        {
            var (fight, _) = HeldFight();
            var yes = new Yes();

            yes.Answer(fight, LowerVerdict.OkGivesUpAttempt, warned: true);
            fight.Tick(700);
            Assert.IsTrue(fight.IsEnded, "control: the hold ran out");
            yes.Run();

            CollectionAssert.AreEqual(new[] { true }, yes.EndedAtLower);
            Assert.AreEqual(0, yes.Refused.Count);
        }

        [TestMethod]
        public void After_the_fight_the_Knot_is_judged_again()
        {
            (AfterFightStep, LowerVerdict) After(bool leaving, bool there, LowerVerdict verdict)
                => KnotLowering.AfterFight(leaving, there, () => verdict);

            Assert.AreEqual((AfterFightStep.Lower, LowerVerdict.Ok), After(false, true, LowerVerdict.Ok));
            Assert.AreEqual((AfterFightStep.Refuse, LowerVerdict.NotLower), After(false, true, LowerVerdict.NotLower));
            Assert.AreEqual((AfterFightStep.Refuse, LowerVerdict.RunInProgress), After(false, true, LowerVerdict.OkGivesUpAttempt), "no second give-up");
            Assert.AreEqual(AfterFightStep.OwnerLeaving, After(true, true, LowerVerdict.Ok).Item1);
            Assert.AreEqual(AfterFightStep.KnotGone, KnotLowering.AfterFight(false, false, () => throw new AssertFailedException("judged a missing Knot")).Step);
        }

        /// <summary>The wiring left in methods that need a Player, which this harness cannot build.</summary>
        [TestMethod]
        public void The_Player_methods_feed_the_rules_what_they_read()
        {
            var src = PooledLootSourceText.Read("Source/ACE.Server/Knots/KnotLowering.cs");
            string Body(string signature) => PooledLootSourceText.MethodBody(src, signature);

            var judge = PooledLootSourceText.ExpressionBody(src, "private static LowerVerdict Judge(Player player, WorldObject knot, int requested)");
            StringAssert.Contains(judge, "HasLiveAttempt(player, knot), knot.GetProperty(PropertyInt.Structure),");
            StringAssert.Contains(judge, "PinnacleFightManager.CanGiveUpHeld(player.Guid.Full, knot.Guid.Full,");

            var begin = Body("public static void Begin(Player player, int requested)");
            StringAssert.Contains(begin, "var verdict = Judge(player, knot, requested);");
            StringAssert.Contains(begin, "Ask(player, knot, requested, verdict);");

            var ask = Body("private static void Ask(Player player, WorldObject knot, int requested, LowerVerdict verdict)");
            StringAssert.Contains(ask, "requested, verdict);");
            StringAssert.Contains(ask, "new Confirmation_KnotLower(player.Guid, knot.Guid.Full, requested, question.GivesUpAttempt), question.Prompt)");

            var confirm = Body("internal static void Confirm(Player player, uint knotGuid, int requested, bool warned)");
            StringAssert.Contains(confirm, "askAgain: () => Ask(player, knot, requested, verdict),");
            StringAssert.Contains(confirm, "if (!ReferenceEquals(PlayerManager.GetOnlinePlayer(ownerGuid), player))");
            StringAssert.Contains(confirm, "afterFight: gaveUp => LowerAfterFight(player, knotGuid, requested, gaveUp));");

            var after = Body("private static void LowerAfterFight(Player player, uint knotGuid, int requested, bool gaveUp)");
            StringAssert.Contains(after, "AfterFight(player.Session == null || player.IsLoggingOut, knot != null, () => Judge(player, knot, requested));");
            Assert.AreEqual(1, after.Split("Apply(").Length - 1, after);

            var yes = Body("public override void ProcessConfirmation(bool response, bool timeout = false)");
            StringAssert.Contains(yes, "var warned = GivesUpAttempt;");
            StringAssert.Contains(yes, "KnotLowering.Confirm(player, knotGuid, level, warned)");
        }

        [TestMethod]
        public void The_return_claims_the_fight_before_the_teleport()
        {
            var src = PooledLootSourceText.Read("Source/ACE.Server/Pinnacles/PinnacleEncounter.cs");
            var body = PooledLootSourceText.MethodBody(src, "private static bool Reenter(");

            var claim = body.IndexOf("if (arm && !lf.Fight.TryClaimReturn())", StringComparison.Ordinal);
            var teleport = body.IndexOf("Teleport(player,", StringComparison.Ordinal);

            Assert.IsTrue(claim >= 0 && claim < teleport, body);
        }

        [TestMethod]
        public void Yes_gives_up_through_the_fights_landblock_and_writes_nothing_itself()
        {
            var lowering = PooledLootSourceText.Read("Source/ACE.Server/Knots/KnotLowering.cs");
            var confirm = PooledLootSourceText.MethodBody(lowering, "internal static void Confirm(Player player, uint knotGuid, int requested, bool warned)");

            StringAssert.Contains(confirm, "var verdict = Judge(player, knot, requested);");
            StringAssert.Contains(confirm, "Answer(verdict, warned,");
            StringAssert.Contains(confirm, "giveUpOnFightThread: done => ACE.Server.Pinnacles.PinnacleFightManager.GiveUpHeld(ownerGuid, knotGuid, gaveUp =>");
            StringAssert.Contains(confirm, "done(gaveUp);");
            StringAssert.Contains(confirm, "player.EnqueueAction(new ActionEventDelegate(step));");
            StringAssert.Contains(confirm, "lower: () => Apply(player, knot, requested),");
            Assert.IsFalse(confirm.Contains("UpdateProperty"), confirm);
            Assert.AreEqual(1, confirm.Split("Apply(").Length - 1, "only the nothing-to-give-up path applies here");

            var manager = PooledLootSourceText.Read("Source/ACE.Server/Pinnacles/PinnacleFightManager.cs");
            var giveUp = PooledLootSourceText.MethodBody(manager, "internal static void GiveUpHeld(uint ownerGuid, uint knotGuid, Action<bool> done)");

            StringAssert.Contains(giveUp, "lf.Landblock.EnqueueAction(");
            StringAssert.Contains(giveUp, "done(lf.Fight.TryGiveUpHeld(knotGuid));");
        }

        [TestMethod]
        public void The_live_path_judges_the_fight_on_its_own_landblock()
        {
            var src = PooledLootSourceText.Read("Source/ACE.Server/Pinnacles/PinnacleFightManager.cs");
            var body = PooledLootSourceText.MethodBody(src, "internal static void DiscardUnstarted(uint ownerGuid, uint knotGuid, string reason)");

            StringAssert.Contains(body, "lf.Landblock.EnqueueAction(new ActionEventDelegate(() => DiscardIfUnstarted(lf.Fight, knotGuid, reason)));");
        }
    }
}
