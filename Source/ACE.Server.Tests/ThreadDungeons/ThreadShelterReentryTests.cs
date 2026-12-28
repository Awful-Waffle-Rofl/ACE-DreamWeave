using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using ACE.Server.Managers;
using ACE.Server.ThreadDungeons;
using ACE.Server.ThreadDungeons.Defs;
using ACE.Server.WorldEvents;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.ThreadDungeons
{
    /// <summary>
    /// The free re-entry a member earns by walking out of a Thread run while a World Event shelter covers it (owner decision 2026-12-17,
    /// the Thread's version of the Knot's SparedHold). Drives the real marker (ThreadWillingExit.ArmShelterWalkOut / TakeShelterWalkOut),
    /// the real run credit and the real claim the gem handler makes (DungeonGemRules.ClaimReentryCredit), then asks Decide and
    /// DecideEntryCharge what the gem would do, so a credit that exists but is never read cannot pass. The few wiring lines that
    /// cannot be driven without a Player are pinned as source reads at the bottom.
    /// </summary>
    [TestClass]
    public class ThreadShelterReentryTests
    {
        private const uint Owner = 0x50000010u;
        private const uint Member = 0x50000020u;
        private const uint Stranger = 0x50000999u;
        private const uint RunInstance = 0x80001235u;
        private const uint OutsideInstance = 0u;

        private static readonly DateTime T = new DateTime(2026, 12, 17, 18, 0, 0, DateTimeKind.Utc);

        [ClassInitialize]
        public static void ClassInit(TestContext _) => DefaultPropertyManager.LoadDefaultProperties();

        [TestInitialize]
        public void Setup() => SeedShelterDefaults();

        // The shelter is process-static and its windows come from PropertyManager: seed every key it reads and forget it after each test.
        private static void SeedShelterDefaults()
        {
            WorldEventShelter.ResetForTests();
            PropertyManager.ModifyBool("world_events_shelter_enabled", DefaultPropertyManager.DefaultBooleanProperties["world_events_shelter_enabled"].Item);
            PropertyManager.ModifyLong("world_events_shelter_return_minutes", DefaultPropertyManager.DefaultLongProperties["world_events_shelter_return_minutes"].Item);
            PropertyManager.ModifyLong("world_events_shelter_max_minutes", DefaultPropertyManager.DefaultLongProperties["world_events_shelter_max_minutes"].Item);
        }

        [TestCleanup]
        public void Cleanup()
        {
            SeedShelterDefaults();
            ThreadWillingExit.Disarm(Owner);
            ThreadWillingExit.Disarm(Member);
            ThreadWillingExit.Disarm(Stranger);
        }

        private static ThreadDungeonRun GroupRun()
        {
            var seats = new List<RosterSeat> { new RosterSeat(Owner, "Owner", 7, 150), new RosterSeat(Member, "Member", 8, 120) };

            var group = GroupScaling.Compute(seats.Count, GroupScaling.DefaultEffortPerMember, GroupScaling.DefaultCountShare, GroupScaling.DefaultGroupMaxMonsters,
                GroupScaling.DefaultDamageRatingPerMember, GroupScaling.DefaultDamageRatingCap, GroupScaling.DefaultRewardBonusPerMember,
                GroupScaling.DefaultRewardBonusCap, 2.7);

            var spec = new DungeonGemSpec("filos_doom", 200, 6, "any", 1, new (string, double)[0], 0, 0);
            var dungeon = new DungeonEntryDef { Id = "filos_doom", Name = "Filos Doom", Landblock = 0x0150, ExitPortalWcid = 1003601 };
            return new ThreadDungeonRun(RunInstance, seats, 0x80000099u, spec, dungeon, T, TimeSpan.FromMinutes(180), group);
        }

        private static ThreadDungeonRun SoloRun()
        {
            var spec = new DungeonGemSpec("filos_doom", 100, 6, "any", 1, new (string, double)[0], 0, 0);
            var dungeon = new DungeonEntryDef { Id = "filos_doom", Name = "Filos's Doom", Landblock = 0x0150, ExitPortalWcid = 1003601 };
            return new ThreadDungeonRun(RunInstance, Owner, "Tester", 7, 0x80000099u, spec, dungeon, T, TimeSpan.FromMinutes(180));
        }

        /// <summary>
        /// Opens a REAL shelter at <paramref name="now"/> (an empty audience is a public event) and lets the manager's own tick decide whether it
        /// covers the run, so coverage is the production rule and not a flag set by hand.
        /// </summary>
        private static void Shelter(ThreadDungeonRun run, DateTime? now = null, params uint[] audience)
        {
            var at = now ?? T;
            WorldEventShelter.Open(at, audience.Length == 0 ? null : new HashSet<uint>(audience), 1u, "test");
            ThreadDungeonManager.ApplyShelter(run, at);
        }

        /// <summary>One guarded voluntary exit that lands out of the copy: the guard arms, Player.Teleport takes the marker.</summary>
        private static bool WalkOut(ThreadDungeonRun run, uint who, int landSecondsAfter = 5, uint toInstance = OutsideInstance, DateTime? now = null)
        {
            var at = now ?? T;
            ThreadWillingExit.ArmShelterWalkOut(run, who, run.Instance, at);
            return ThreadWillingExit.TakeShelterWalkOut(who, run.Instance, toInstance, at.AddSeconds(landSecondsAfter), i => i == run.Instance ? run : null);
        }

        private static DungeonGemSpec BoundSpec(ThreadDungeonRun run, uint owner)
            => new DungeonGemSpec("filos_doom", 200, 6, "any", 1, new (string, double)[0], run.RunId, owner);

        /// <summary>What the handler does for a re-entry at <paramref name="structure"/> entries: Decide, then claim after admission, then the charge.</summary>
        private static (GemUseDecision Decision, DungeonGemRules.ReentryCredit Credit, DungeonGemRules.EntryCharge Charge) Reenter(ThreadDungeonRun run, uint who, int structure,
            bool keyFree = false, bool clearedReturn = false)
        {
            var spec = BoundSpec(run, who); // a key is bound to its holder
            var decision = DungeonGemRules.Decide(spec, who, structure, true, true, 150, 100, out _,
                freeEntry: keyFree || clearedReturn || run.HasUnravelReentry(who) || run.HasShelterReentry(who));

            if (decision != GemUseDecision.ReEnter)
                return (decision, DungeonGemRules.ReentryCredit.None, DungeonGemRules.EntryCharge.NoEntries);

            var credit = DungeonGemRules.ClaimReentryCredit(run, who, keyFree, clearedReturn);
            var charge = DungeonGemRules.DecideEntryCharge(keyFree || credit != DungeonGemRules.ReentryCredit.None, structure, clearedReturn);
            return (decision, credit, charge);
        }

        // ---- the rule ---------------------------------------------------------------------------------------------

        [TestMethod]
        public void A_walk_out_during_a_shelter_makes_the_next_re_entry_free_and_leaves_Structure_alone()
        {
            var run = GroupRun();
            Shelter(run);

            Assert.IsTrue(WalkOut(run, Owner));
            Assert.IsTrue(run.HasShelterReentry(Owner));

            // At 3 entries, and also at 0: the credit is a free entry, not a refund of one.
            foreach (var structure in new[] { 3, 0 })
            {
                var run2 = GroupRun();
                Shelter(run2);
                Assert.IsTrue(WalkOut(run2, Owner));

                var (decision, credit, charge) = Reenter(run2, Owner, structure);
                Assert.AreEqual(GemUseDecision.ReEnter, decision, $"structure {structure}");
                Assert.AreEqual(DungeonGemRules.ReentryCredit.Shelter, credit);
                Assert.AreEqual(DungeonGemRules.EntryCharge.Free, charge, "the handler spends an entry only on Spend");
            }
        }

        [TestMethod]
        public void The_second_re_entry_pays()
        {
            var run = GroupRun();
            Shelter(run);
            WalkOut(run, Owner);

            Assert.AreEqual(DungeonGemRules.EntryCharge.Free, Reenter(run, Owner, 3).Charge);

            var second = Reenter(run, Owner, 3);
            Assert.AreEqual(DungeonGemRules.ReentryCredit.None, second.Credit);
            Assert.AreEqual(DungeonGemRules.EntryCharge.Spend, second.Charge);
            Assert.AreEqual(GemUseDecision.Refuse, Reenter(run, Owner, 0).Decision, "and at zero entries the second return is refused");
        }

        [TestMethod]
        public void A_walk_out_with_no_shelter_pays()
        {
            var run = GroupRun();

            Assert.IsFalse(WalkOut(run, Owner));
            Assert.IsFalse(run.HasShelterReentry(Owner));
            Assert.AreEqual(DungeonGemRules.EntryCharge.Spend, Reenter(run, Owner, 3).Charge);
        }

        [TestMethod]
        public void A_death_does_not_grant()
        {
            var run = GroupRun();
            Shelter(run);

            // The member chose to leave (the guard armed), then died before the teleport landed: Player.Die disarms.
            ThreadWillingExit.ArmShelterWalkOut(run, Owner, run.Instance, T);
            ThreadWillingExit.Disarm(Owner);

            Assert.IsFalse(ThreadWillingExit.TakeShelterWalkOut(Owner, run.Instance, OutsideInstance, T.AddSeconds(5), i => run));
            Assert.IsFalse(run.HasShelterReentry(Owner));

            // And the death teleport on its own, with nothing armed, grants nothing either.
            Assert.IsFalse(ThreadWillingExit.TakeShelterWalkOut(Owner, run.Instance, OutsideInstance, T.AddSeconds(6), i => run));
            Assert.AreEqual(DungeonGemRules.EntryCharge.Spend, Reenter(run, Owner, 3).Charge);
        }

        // ---- member-level coverage and once per shelter -----------------------------------------------------------

        [TestMethod]
        public void A_member_outside_a_private_events_audience_earns_nothing_even_though_the_run_is_held()
        {
            var run = GroupRun();
            Shelter(run, T, Owner); // a private event whose audience is the owner only

            Assert.IsTrue(run.IsShelterHeld, "fixture: the run is covered because its owner is");
            Assert.IsFalse(WorldEventShelter.IsCharacterSheltered(Member, T));

            Assert.IsFalse(WalkOut(run, Member), "the member was never invited to the event");
            Assert.IsFalse(run.HasShelterReentry(Member));
            Assert.AreEqual(DungeonGemRules.EntryCharge.Spend, Reenter(run, Member, 3).Charge);

            Assert.IsTrue(WalkOut(run, Owner), "the owner is in the audience");
            Assert.IsTrue(run.HasShelterReentry(Owner));
        }

        [TestMethod]
        public void A_member_inside_the_audience_earns_it_alongside_the_owner()
        {
            var run = GroupRun();
            Shelter(run, T, Owner, Member);

            Assert.IsTrue(WalkOut(run, Member));
            Assert.IsTrue(WalkOut(run, Owner));
        }

        [TestMethod]
        public void A_second_walk_out_in_the_same_shelter_earns_nothing_so_the_second_re_entry_pays()
        {
            var run = GroupRun();
            Shelter(run);

            Assert.IsTrue(WalkOut(run, Owner));
            Assert.AreEqual(DungeonGemRules.EntryCharge.Free, Reenter(run, Owner, 3).Charge, "cycle one: free");

            Assert.IsFalse(WalkOut(run, Owner, now: T.AddMinutes(5)), "cycle two, same shelter: no new credit");
            Assert.IsFalse(run.HasShelterReentry(Owner));
            Assert.AreEqual(DungeonGemRules.EntryCharge.Spend, Reenter(run, Owner, 3).Charge, "cycle two pays");
        }

        [TestMethod]
        public void A_walk_out_before_the_credit_is_spent_does_not_stack_a_second()
        {
            var run = GroupRun();
            Shelter(run);

            Assert.IsTrue(WalkOut(run, Owner));
            Assert.IsFalse(WalkOut(run, Owner, now: T.AddMinutes(5)));

            Assert.AreEqual(DungeonGemRules.ReentryCredit.Shelter, Reenter(run, Owner, 3).Credit);
            Assert.AreEqual(DungeonGemRules.ReentryCredit.None, Reenter(run, Owner, 3).Credit, "one credit, however many walk-outs");
        }

        [TestMethod]
        public void A_new_shelter_grants_again_and_the_grant_is_per_member()
        {
            var run = GroupRun();
            Shelter(run);

            Assert.IsTrue(WalkOut(run, Owner));
            Reenter(run, Owner, 3);
            Assert.IsTrue(WalkOut(run, Member), "another member, same shelter: their own first grant");

            // A later event: the first shelter has closed (max cap 120 min), a new one opens with a later id.
            var later = T.AddHours(5);
            WorldEventShelter.ResetForTests();
            Shelter(run, later);

            Assert.IsTrue(WalkOut(run, Owner, now: later), "a new shelter grants again");
            Assert.AreEqual(DungeonGemRules.EntryCharge.Free, Reenter(run, Owner, 3).Charge);
            Assert.IsFalse(WalkOut(run, Owner, now: later.AddMinutes(3)), "and only once for it");
        }

        [TestMethod]
        public void No_shelter_id_means_no_grant()
        {
            var run = GroupRun();
            Assert.IsFalse(run.GrantShelterReentry(Owner, 0));
            Assert.IsTrue(run.GrantShelterReentry(Owner, T.Ticks));
            Assert.IsFalse(run.GrantShelterReentry(Owner, T.Ticks), "same shelter");
            Assert.IsFalse(run.GrantShelterReentry(Owner, T.Ticks - 1), "an earlier shelter is never newer");
        }

        // ---- who, when, how long ----------------------------------------------------------------------------------

        [TestMethod]
        public void A_key_member_who_is_not_the_owner_earns_and_spends_it_too()
        {
            var run = GroupRun();
            Shelter(run);

            Assert.IsTrue(WalkOut(run, Member));
            Assert.IsFalse(run.HasShelterReentry(Owner), "the credit is per member");

            var (_, credit, charge) = Reenter(run, Member, 0);
            Assert.AreEqual(DungeonGemRules.ReentryCredit.Shelter, credit);
            Assert.AreEqual(DungeonGemRules.EntryCharge.Free, charge);
        }

        [TestMethod]
        public void A_solo_owner_earns_it()
        {
            var run = SoloRun();
            Shelter(run);

            Assert.IsTrue(WalkOut(run, Owner));
            Assert.AreEqual(DungeonGemRules.ReentryCredit.Shelter, Reenter(run, Owner, 0).Credit);
        }

        [TestMethod]
        public void A_non_member_earns_nothing()
        {
            var run = GroupRun();
            Shelter(run);

            Assert.IsFalse(WalkOut(run, Stranger));
            Assert.IsFalse(run.GrantShelterReentry(Stranger, 1));
            Assert.IsFalse(run.HasShelterReentry(Stranger));
        }

        [TestMethod]
        public void The_credit_outlives_the_shelter_closing()
        {
            var run = GroupRun();
            Shelter(run);
            WalkOut(run, Owner);

            run.SetShelterHeld(null, null);

            Assert.IsTrue(run.HasShelterReentry(Owner), "a member who comes back after the event still gets it");
            Assert.AreEqual(DungeonGemRules.EntryCharge.Free, Reenter(run, Owner, 3).Charge);
        }

        [TestMethod]
        public void The_shelter_must_cover_the_run_when_the_member_chose_to_leave()
        {
            var run = GroupRun();

            // Armed with no shelter, the shelter opening before the teleport lands does not retro-grant.
            ThreadWillingExit.ArmShelterWalkOut(run, Owner, run.Instance, T);
            Shelter(run);

            Assert.IsFalse(ThreadWillingExit.TakeShelterWalkOut(Owner, run.Instance, OutsideInstance, T.AddSeconds(5), i => run));
            Assert.IsFalse(run.HasShelterReentry(Owner));
        }

        [TestMethod]
        public void A_credit_dies_with_its_run()
        {
            var run = GroupRun();
            Shelter(run);
            WalkOut(run, Owner);

            Assert.IsTrue(run.HasShelterReentry(Owner));

            // The credit is a field of the run: a different run (a later one of the same owner) has none.
            Assert.IsFalse(GroupRun().HasShelterReentry(Owner));
        }

        [TestMethod]
        public void A_credit_is_not_granted_to_an_ended_run()
        {
            var run = GroupRun();
            Shelter(run);
            Assert.IsTrue(run.MarkEnded("test"));
            Assert.AreEqual(ThreadDungeonRunState.Ended, run.State);

            Assert.IsFalse(WalkOut(run, Owner));
        }

        // ---- the marker -------------------------------------------------------------------------------------------

        [TestMethod]
        public void A_stale_marker_an_aborted_recall_left_grants_nothing()
        {
            var run = GroupRun();
            Shelter(run);

            Assert.IsFalse(WalkOut(run, Owner, landSecondsAfter: (int)ThreadWillingExit.MaxArmAge.TotalSeconds + 1));
            Assert.IsTrue(WalkOut(run, Owner, landSecondsAfter: (int)ThreadWillingExit.MaxArmAge.TotalSeconds), "exactly at the bound is still fresh");
        }

        [TestMethod]
        public void A_same_instance_teleport_neither_grants_nor_takes_the_marker()
        {
            var run = GroupRun();
            Shelter(run);

            ThreadWillingExit.ArmShelterWalkOut(run, Owner, run.Instance, T);
            Assert.IsFalse(ThreadWillingExit.TakeShelterWalkOut(Owner, run.Instance, run.Instance, T.AddSeconds(5), i => run));
            Assert.IsTrue(ThreadWillingExit.IsShelterArmed(Owner), "still armed for the real exit");
            Assert.IsTrue(ThreadWillingExit.TakeShelterWalkOut(Owner, run.Instance, OutsideInstance, T.AddSeconds(6), i => run));
        }

        [TestMethod]
        public void A_marker_armed_in_another_instance_grants_nothing()
        {
            var run = GroupRun();
            Shelter(run);

            ThreadWillingExit.ArmShelterWalkOut(run, Owner, 0x80007777u, T);
            Assert.IsFalse(ThreadWillingExit.TakeShelterWalkOut(Owner, run.Instance, OutsideInstance, T.AddSeconds(5), i => run));
        }

        [TestMethod]
        public void The_marker_is_taken_once()
        {
            var run = GroupRun();
            Shelter(run);

            Assert.IsTrue(WalkOut(run, Owner));
            Assert.IsFalse(ThreadWillingExit.TakeShelterWalkOut(Owner, run.Instance, OutsideInstance, T.AddSeconds(6), i => run));
            Assert.IsFalse(ThreadWillingExit.IsShelterArmed(Owner));
        }

        // ---- the claim --------------------------------------------------------------------------------------------

        [TestMethod]
        public void A_keys_free_first_entry_goes_first_and_leaves_the_credit_unspent()
        {
            var run = GroupRun();
            Shelter(run);
            WalkOut(run, Member);

            var first = Reenter(run, Member, 0, keyFree: true);
            Assert.AreEqual(DungeonGemRules.ReentryCredit.None, first.Credit);
            Assert.IsTrue(run.HasShelterReentry(Member), "the key's own free entry did not spend the shelter credit");

            Assert.AreEqual(DungeonGemRules.ReentryCredit.Shelter, Reenter(run, Member, 0).Credit);
        }

        [TestMethod]
        public void A_cleared_return_is_already_free_and_leaves_the_credit_unspent()
        {
            var run = GroupRun();
            Shelter(run);
            WalkOut(run, Owner);

            Assert.AreEqual(DungeonGemRules.ReentryCredit.None, Reenter(run, Owner, 3, clearedReturn: true).Credit);
            Assert.IsTrue(run.HasShelterReentry(Owner));
        }

        [TestMethod]
        public void The_unraveling_credit_is_spent_first_and_both_survive_independently()
        {
            var run = GroupRun();
            Shelter(run);
            WalkOut(run, Owner);
            run.GrantUnravelReentry(Owner);

            Assert.AreEqual(DungeonGemRules.ReentryCredit.Unravel, Reenter(run, Owner, 3).Credit);
            Assert.AreEqual(DungeonGemRules.ReentryCredit.Shelter, Reenter(run, Owner, 3).Credit);
            Assert.AreEqual(DungeonGemRules.ReentryCredit.None, Reenter(run, Owner, 3).Credit);
        }

        [TestMethod]
        public void The_shelter_return_has_its_own_line()
        {
            StringAssert.Contains(DungeonGemRules.ShelterReturnMessage, "World Event");
            StringAssert.Contains(DungeonGemRules.ShelterReturnMessage, "costs you nothing");
        }

        // ---- the gem sentence in the warning and the login line -------------------------------------------------

        private const string GemSentence = "Use your Thread Gem to step back in";

        [TestMethod]
        public void The_grace_warning_keeps_the_gem_sentence_for_a_zero_entry_gem_with_a_credit()
        {
            var remaining = TimeSpan.FromMinutes(5);

            foreach (var kind in new[] { "shelter", "unravel" })
            {
                var run = GroupRun();
                Shelter(run);
                if (kind == "shelter") WalkOut(run, Owner); else run.GrantUnravelReentry(Owner);

                var line = ThreadDungeonRun.BuildGraceWarning("Filos Doom", remaining, ThreadDungeonRun.GemCanReEnter(run, Owner, true, 0, false), isKeyHolder: false);
                StringAssert.Contains(line, GemSentence, kind);
            }

            var bare = GroupRun();
            StringAssert.DoesNotMatch(ThreadDungeonRun.BuildGraceWarning("Filos Doom", remaining, ThreadDungeonRun.GemCanReEnter(bare, Owner, true, 0, false), isKeyHolder: false),
                new System.Text.RegularExpressions.Regex(GemSentence), "no credit, no entries: still no sentence");

            // The credit is per member, and a spent credit stops counting.
            var run2 = GroupRun();
            Shelter(run2);
            WalkOut(run2, Member);
            Assert.IsFalse(ThreadDungeonRun.GemCanReEnter(run2, Owner, true, 0, false));
            Assert.IsTrue(ThreadDungeonRun.GemCanReEnter(run2, Member, true, 0, false));
            run2.TryConsumeShelterReentry(Member);
            Assert.IsFalse(ThreadDungeonRun.GemCanReEnter(run2, Member, true, 0, false));
        }

        [TestMethod]
        public void The_login_line_keeps_the_gem_sentence_for_a_zero_entry_gem_with_a_credit()
        {
            foreach (var kind in new[] { "shelter", "unravel" })
            {
                var run = SoloRun();
                Shelter(run);
                if (kind == "shelter") WalkOut(run, Owner); else run.GrantUnravelReentry(Owner);

                var line = ThreadDungeonRun.BuildStillOpenLoginMessage("Filos Doom", ThreadDungeonRun.GemCanReEnter(run, Owner, true, 0, false));
                Assert.AreEqual("Your Thread in Filos Doom is still open. Use your Thread Gem to step back in before it collapses.", line, kind);
            }

            Assert.AreEqual("Your Thread in Filos Doom is still open.",
                ThreadDungeonRun.BuildStillOpenLoginMessage("Filos Doom", ThreadDungeonRun.GemCanReEnter(SoloRun(), Owner, true, 0, false)));
        }

        [TestMethod]
        public void Pin_both_message_sites_ask_with_the_run_and_the_member()
        {
            var text = Read("ThreadDungeons", "ThreadDungeonManager.cs");
            StringAssert.Contains(text, "var canReEnter = ThreadDungeonRun.GemCanReEnter(run, guid, gem != null, gem?.Structure ?? 0, clearedReturn);");
            StringAssert.Contains(text, "ThreadDungeonRun.GemCanReEnter(run, player.Guid.Full, gem != null, gem?.Structure ?? 0, clearedSoloReturn)");
        }

        // ---- wiring pins ------------------------------------------------------------------------------------------

        private static string Read(params string[] parts)
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            {
                var root = Path.Combine(dir.FullName, "Source", "ACE.Server");
                if (Directory.Exists(Path.Combine(root, "ThreadDungeons")))
                    return File.ReadAllText(Path.Combine(new[] { root }.Concat(parts).ToArray())).Replace("\r\n", "\n");
            }

            Assert.Fail($"Could not find Source/ACE.Server by walking up from {AppContext.BaseDirectory}");
            return null;
        }

        [TestMethod]
        public void Pin_the_exit_guard_arms_the_walk_out_on_its_not_held_path()
        {
            var text = Read("ThreadDungeons", "ThreadExitGuard.cs");
            var shouldPrompt = text.IndexOf("if (!ThreadExitRules.ShouldPromptExit(run.PooledLoot", StringComparison.Ordinal);
            var arm = text.IndexOf("ThreadWillingExit.ArmShelterWalkOut(run, playerGuid, player.Location.Instance, now);", StringComparison.Ordinal);
            var heldReturn = text.IndexOf("var guid = player.Guid;", StringComparison.Ordinal);
            Assert.IsTrue(shouldPrompt > 0 && arm > shouldPrompt && arm < heldReturn, "armed only where the exit goes ahead");
        }

        [TestMethod]
        public void Pin_the_teleport_hook_takes_the_walk_out_and_a_death_disarms_it()
        {
            StringAssert.Contains(Read("ThreadDungeons", "ThreadWillingExit.cs"), "TakeShelterWalkOut(player.Guid.Full, fromInstance, toInstance, DateTime.UtcNow, ThreadDungeonManager.GetRun);");
            StringAssert.Contains(Read("WorldObjects", "Player_Death.cs"), "ThreadWillingExit.Disarm(Guid.Full);");
        }

        [TestMethod]
        public void Pin_the_gem_handler_reads_the_credit_for_Decide_and_claims_it_after_admission()
        {
            var text = Read("ThreadDungeons", "ThreadDungeonGemHandler.cs");
            var read = text.IndexOf("var shelterCredit = run != null && run.HasShelterReentry(player.Guid.Full);", StringComparison.Ordinal);
            var decide = text.IndexOf("|| unravelCredit || shelterCredit);", StringComparison.Ordinal);
            var admit = text.IndexOf("DungeonGemRules.DecideReEntry(realm.Accepts(player)", StringComparison.Ordinal);
            var claim = text.IndexOf("DungeonGemRules.ClaimReentryCredit(run, player.Guid.Full, keyFree, clearedReturn)", StringComparison.Ordinal);
            var line = text.IndexOf("credit == DungeonGemRules.ReentryCredit.Shelter ? DungeonGemRules.ShelterReturnMessage", StringComparison.Ordinal);
            Assert.IsTrue(read > 0 && read < decide && decide < admit && admit < claim && claim < line, "read, Decide, admission, claim, then the line");
            StringAssert.Contains(text, "run.TryConsumeShelterReentry(memberGuid)");
        }
    }
}
