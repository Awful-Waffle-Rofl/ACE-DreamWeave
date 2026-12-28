using System;
using System.Collections.Generic;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.DatLoader;
using ACE.DatLoader.Entity;
using ACE.DatLoader.FileTypes;
using ACE.Entity.Enum;
using ACE.Server.Entity.AccountVault;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Fighting Mules, rule 14: the improvised attack a form with no attack of its own strikes with. The picker is exercised on fake motion
    /// tables whose lengths and hooks come from the two measuring seams, so no dat file is read.
    /// </summary>
    [TestClass]
    public class MuleImprovisedAttackTests
    {
        private const MotionStance Hand = MotionStance.HandCombat;
        private const MotionStance Peace = MotionStance.NonCombat;

        /// <summary>A fake table plus the measurements the seams answer from: the length of, and whether there is an attack hook in, each motion's data.</summary>
        private sealed class Fake
        {
            public readonly MotionTable Table = new MotionTable();
            public readonly Dictionary<MotionData, float> Lengths = new Dictionary<MotionData, float>();
            public readonly HashSet<MotionData> Hooked = new HashSet<MotionData>();

            public static uint Key(MotionStance stance, MotionCommand from) => (uint)stance << 16 | (uint)from & 0xFFFFF;

            public Fake Default(MotionStance stance, MotionCommand substate)
            {
                Table.StyleDefaults[(uint)stance] = (uint)substate;
                return this;
            }

            /// <summary>A link from <paramref name="from"/> to <paramref name="motion"/> of the given length (seconds at speed 1).</summary>
            public Fake Link(MotionStance stance, MotionCommand from, MotionCommand motion, float length, bool hooked = false)
            {
                var data = new MotionData();
                Lengths[data] = length;

                if (hooked)
                    Hooked.Add(data);

                if (!Table.Links.TryGetValue(Key(stance, from), out var dict))
                    Table.Links[Key(stance, from)] = dict = new Dictionary<uint, MotionData>();

                dict[(uint)motion] = data;
                return this;
            }

            /// <summary>A link on the stance-wide key (no from-state), the fallback MotionTable.GetAnimData also reads.</summary>
            public Fake StyleLink(MotionStance stance, MotionCommand motion, float length)
            {
                var data = new MotionData();
                Lengths[data] = length;

                if (!Table.Links.TryGetValue((uint)stance << 16, out var dict))
                    Table.Links[(uint)stance << 16] = dict = new Dictionary<uint, MotionData>();

                dict[(uint)motion] = data;
                return this;
            }

            public Fake Cycle(MotionStance stance, MotionCommand motion)
            {
                Table.Cycles[Key(stance, motion)] = new MotionData();
                return this;
            }

            public MuleImprovisedAttack.Plan Pick(MotionStance combatStance = Hand) =>
                MuleImprovisedAttack.Pick(Table, combatStance, d => Lengths.TryGetValue(d, out var l) ? l : 0f, d => Hooked.Contains(d));
        }

        /// <summary>The dark sarcophagus shape, as read from the dat: NonCombat default Off, an Off to On link and an On to Off link, no turn, walk or ready cycle.</summary>
        private static Fake Coffin() => new Fake()
            .Default(Peace, MotionCommand.Off)
            .Link(Peace, MotionCommand.Off, MotionCommand.On, 1.067f)
            .Link(Peace, MotionCommand.On, MotionCommand.Off, 1.067f)
            .Cycle(Peace, MotionCommand.On)
            .Cycle(Peace, MotionCommand.Off);

        // ---- the picker ------------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void A_coffin_picks_On_as_the_strike_and_Off_as_the_way_back()
        {
            var plan = Coffin().Pick();

            Assert.AreEqual(MuleImprovisedAttack.PlanKind.RoundTrip, plan.Kind);
            Assert.AreEqual(MotionCommand.On, plan.Motion);
            Assert.AreEqual(MotionCommand.Off, plan.ReturnMotion);
            Assert.AreEqual(Peace, plan.Stance);
            Assert.IsTrue(plan.StaysInPeace);
            Assert.AreEqual(1.067f, plan.Length, 1e-4f);
            Assert.AreEqual(1.067f, plan.ReturnLength, 1e-4f);
            Assert.IsFalse(plan.TurnsByMotion, "the coffin has no TurnRight cycle");
        }

        [TestMethod]
        public void A_form_with_a_run_cycle_in_the_stance_it_strikes_in_can_run_and_a_coffin_cannot()
        {
            Assert.IsFalse(Coffin().Pick().CanRun, "the coffin has no RunForward cycle");
            Assert.IsTrue(Coffin().Cycle(Peace, MotionCommand.RunForward).Pick().CanRun);
            Assert.IsFalse(Coffin().Cycle(Hand, MotionCommand.RunForward).Pick().CanRun, "a run cycle in another stance is not this stance's");

            // the timed strike carries it too: a table with a default substate and nothing to enter or leave
            var pillar = new Fake().Default(Peace, MotionCommand.Ready).Cycle(Peace, MotionCommand.RunForward);
            var plan = pillar.Pick();
            Assert.AreEqual(MuleImprovisedAttack.PlanKind.Timed, plan.Kind);
            Assert.IsTrue(plan.CanRun);
            Assert.IsFalse(plan.TurnsByMotion);

            // a combat action reads the combat stance
            var rat = new Fake().Default(Hand, MotionCommand.Ready).Link(Hand, MotionCommand.Ready, MotionCommand.AttackHigh1, 1.0f).Cycle(Hand, MotionCommand.RunForward);
            Assert.IsTrue(rat.Pick().CanRun);
        }

        [TestMethod]
        public void A_form_with_a_turn_cycle_in_the_stance_it_strikes_in_turns_by_motion()
        {
            var fake = Coffin().Cycle(Peace, MotionCommand.TurnRight);

            Assert.IsTrue(fake.Pick().TurnsByMotion);
        }

        [TestMethod]
        public void A_combat_stance_attack_beats_every_peaceful_choice()
        {
            var fake = Coffin()
                .Default(Hand, MotionCommand.Ready)
                .Link(Hand, MotionCommand.Ready, MotionCommand.AttackMed1, 0.9f)
                .Link(Peace, MotionCommand.Off, MotionCommand.Twitch1, 0.5f);

            var plan = fake.Pick();

            Assert.AreEqual(MuleImprovisedAttack.PlanKind.CombatAction, plan.Kind);
            Assert.AreEqual(MotionCommand.AttackMed1, plan.Motion);
            Assert.AreEqual(Hand, plan.Stance);
            Assert.IsFalse(plan.StaysInPeace, "a combat stance attack leaves the mule in the combat stance");
            Assert.IsNull(plan.ReturnMotion);
        }

        [TestMethod]
        public void A_peaceful_action_beats_a_round_trip_and_a_Twitch_beats_any_other_action()
        {
            var fake = Coffin()
                .Link(Peace, MotionCommand.Off, MotionCommand.Hop, 0.4f)
                .Link(Peace, MotionCommand.Off, MotionCommand.Twitch3, 0.4f)
                .Link(Peace, MotionCommand.Off, MotionCommand.Twitch2, 0.4f);

            var plan = fake.Pick();

            Assert.AreEqual(MuleImprovisedAttack.PlanKind.PeacefulAction, plan.Kind, "an action beats the On/Off round trip the table also has");
            Assert.AreEqual(MotionCommand.Twitch2, plan.Motion, "Twitch first, the lowest of them");
            Assert.IsTrue(plan.StaysInPeace);
        }

        [TestMethod]
        public void A_form_with_only_a_non_Twitch_action_uses_it()
        {
            var fake = new Fake().Default(Peace, MotionCommand.Ready).Link(Peace, MotionCommand.Ready, MotionCommand.Hop, 0.4f);

            Assert.AreEqual(MotionCommand.Hop, fake.Pick().Motion);
        }

        [TestMethod]
        public void A_hooked_attack_beats_an_unhooked_one_and_an_Attack_beats_a_SpecialAttack()
        {
            var fake = new Fake().Default(Hand, MotionCommand.Ready)
                .Link(Hand, MotionCommand.Ready, MotionCommand.AttackHigh1, 0.9f)
                .Link(Hand, MotionCommand.Ready, MotionCommand.AttackLow1, 0.9f, hooked: true)
                .Link(Hand, MotionCommand.Ready, MotionCommand.SpecialAttack1, 0.9f);

            Assert.AreEqual(MotionCommand.AttackLow1, fake.Pick().Motion, "the hooked one wins over a lower motion value");

            var plain = new Fake().Default(Hand, MotionCommand.Ready)
                .Link(Hand, MotionCommand.Ready, MotionCommand.SpecialAttack1, 0.9f)
                .Link(Hand, MotionCommand.Ready, MotionCommand.AttackMed2, 0.9f);

            Assert.AreEqual(MotionCommand.AttackMed2, plain.Pick().Motion, "Attack before SpecialAttack, neither hooked");

            var special = new Fake().Default(Hand, MotionCommand.Ready)
                .Link(Hand, MotionCommand.Ready, MotionCommand.SpecialAttack2, 0.9f);

            Assert.AreEqual(MotionCommand.SpecialAttack2, special.Pick().Motion, "a SpecialAttack alone is still an attack");
        }

        [TestMethod]
        public void Only_attack_actions_count_in_the_combat_stance()
        {
            // a Twitch and a state in the combat stance are not attacks: with no peaceful stance either, the form strikes on a timer
            var fake = new Fake().Default(Hand, MotionCommand.Ready)
                .Link(Hand, MotionCommand.Ready, MotionCommand.Twitch1, 0.5f)
                .Link(Hand, MotionCommand.Ready, MotionCommand.Crouch, 0.5f);

            Assert.AreEqual(MuleImprovisedAttack.PlanKind.Timed, fake.Pick().Kind);
        }

        [TestMethod]
        public void A_candidate_with_an_infinite_zero_or_not_a_number_length_is_skipped_for_the_next()
        {
            // 0x0900013D HandCombat/AttackHigh1 is a real table whose frame rate is 0: its length is Infinity
            foreach (var bad in new[] { float.PositiveInfinity, 0f, -1f, float.NaN, float.NegativeInfinity })
            {
                var fake = new Fake().Default(Hand, MotionCommand.Ready)
                    .Link(Hand, MotionCommand.Ready, MotionCommand.AttackHigh1, bad, hooked: true)
                    .Link(Hand, MotionCommand.Ready, MotionCommand.AttackMed1, 0.8f);

                var plan = fake.Pick();

                Assert.AreEqual(MotionCommand.AttackMed1, plan.Motion, $"length {bad} skipped");
                Assert.AreEqual(0.8f, plan.Length, 1e-4f);
            }
        }

        [TestMethod]
        public void When_every_attack_is_unusable_the_next_choice_is_tried()
        {
            var fake = Coffin().Default(Hand, MotionCommand.Ready)
                .Link(Hand, MotionCommand.Ready, MotionCommand.AttackHigh1, float.PositiveInfinity);

            Assert.AreEqual(MuleImprovisedAttack.PlanKind.RoundTrip, fake.Pick().Kind, "falls from a) past b) (no action) to c)");
        }

        [TestMethod]
        public void A_round_trip_needs_both_ends_measurable_and_the_way_back_linked()
        {
            var noReturn = new Fake().Default(Peace, MotionCommand.Off).Link(Peace, MotionCommand.Off, MotionCommand.On, 1f);
            Assert.AreEqual(MuleImprovisedAttack.PlanKind.Timed, noReturn.Pick().Kind, "no On to Off link");

            var infiniteReturn = new Fake().Default(Peace, MotionCommand.Off)
                .Link(Peace, MotionCommand.Off, MotionCommand.On, 1f).Link(Peace, MotionCommand.On, MotionCommand.Off, float.PositiveInfinity);
            Assert.AreEqual(MuleImprovisedAttack.PlanKind.Timed, infiniteReturn.Pick().Kind, "an unmeasurable way back");

            var infiniteEntry = new Fake().Default(Peace, MotionCommand.Off)
                .Link(Peace, MotionCommand.Off, MotionCommand.On, float.PositiveInfinity).Link(Peace, MotionCommand.On, MotionCommand.Off, 1f);
            Assert.AreEqual(MuleImprovisedAttack.PlanKind.Timed, infiniteEntry.Pick().Kind, "an unmeasurable entry");
        }

        [TestMethod]
        public void A_state_that_is_locomotion_a_posture_or_a_death_is_not_a_strike()
        {
            var fake = new Fake().Default(Peace, MotionCommand.Ready);

            foreach (var state in new[] { MotionCommand.WalkForward, MotionCommand.RunForward, MotionCommand.TurnRight, MotionCommand.SideStepLeft, MotionCommand.Crouch,
                MotionCommand.Sitting, MotionCommand.Sleeping, MotionCommand.Dead, MotionCommand.Falling, MotionCommand.Fallen, MotionCommand.Stop })
            {
                fake.Link(Peace, MotionCommand.Ready, state, 1f).Link(Peace, state, MotionCommand.Ready, 1f);
            }

            Assert.AreEqual(MuleImprovisedAttack.PlanKind.Timed, fake.Pick().Kind, "every one of them has a way back, and none is a strike");

            // control: the same table with one acceptable state picks it
            fake.Link(Peace, MotionCommand.Ready, MotionCommand.Eat, 1f).Link(Peace, MotionCommand.Eat, MotionCommand.Ready, 1f);
            var plan = fake.Pick();

            Assert.AreEqual(MuleImprovisedAttack.PlanKind.RoundTrip, plan.Kind);
            Assert.AreEqual(MotionCommand.Eat, plan.Motion);
            Assert.AreEqual(MotionCommand.Ready, plan.ReturnMotion);
        }

        [TestMethod]
        public void A_round_trip_prefers_the_lowest_state_that_has_a_way_back()
        {
            var fake = Coffin().Link(Peace, MotionCommand.Off, MotionCommand.Eat, 1f).Link(Peace, MotionCommand.Eat, MotionCommand.Off, 1f);

            Assert.AreEqual(MotionCommand.On, fake.Pick().Motion);
        }

        [TestMethod]
        public void The_stance_wide_link_is_read_like_the_motion_table_reads_it()
        {
            var fake = new Fake().Default(Hand, MotionCommand.Ready).StyleLink(Hand, MotionCommand.AttackMed3, 0.7f);

            Assert.AreEqual(MotionCommand.AttackMed3, fake.Pick().Motion);
        }

        [TestMethod]
        public void An_empty_or_missing_table_is_a_timed_strike()
        {
            var empty = new Fake().Pick();

            Assert.AreEqual(MuleImprovisedAttack.PlanKind.Timed, empty.Kind);
            Assert.AreEqual(MotionCommand.Ready, empty.Motion, "a harmless motion to send");
            Assert.IsNull(empty.ReturnMotion);
            Assert.IsTrue(empty.StaysInPeace);
            Assert.IsFalse(empty.TurnsByMotion);

            var missing = MuleImprovisedAttack.Pick(null, Hand, _ => 1f, _ => false);

            Assert.AreEqual(MuleImprovisedAttack.PlanKind.Timed, missing.Kind);
        }

        // ---- is a plan needed at all ----------------------------------------------------------------------------------------------

        [TestMethod]
        public void A_form_the_stock_swing_can_use_gets_no_plan()
        {
            var fake = new Fake().Default(Peace, MotionCommand.Off);
            fake.Table.Links[Fake.Key(Hand, MotionCommand.Ready)] = new Dictionary<uint, MotionData>();

            Assert.IsNull(MuleImprovisedAttack.PlanFor(fake.Table, new[] { Hand }, Hand, d => 1f, d => false));
        }

        [TestMethod]
        public void A_form_missing_the_stance_in_either_table_gets_a_plan()
        {
            var fake = Coffin();
            fake.Table.Links[Fake.Key(Hand, MotionCommand.Ready)] = new Dictionary<uint, MotionData>();

            Assert.IsNotNull(MuleImprovisedAttack.PlanFor(fake.Table, new[] { MotionStance.SwordCombat }, Hand, d => fake.Lengths.GetValueOrDefault(d), d => false), "the combat table lacks the stance");
            Assert.IsNotNull(MuleImprovisedAttack.PlanFor(fake.Table, null, Hand, d => fake.Lengths.GetValueOrDefault(d), d => false), "the form has no combat table");
            Assert.IsNotNull(MuleImprovisedAttack.PlanFor(fake.Table, Array.Empty<MotionStance>(), Hand, d => fake.Lengths.GetValueOrDefault(d), d => false), "an empty combat table");

            var noReady = Coffin();
            Assert.IsNotNull(MuleImprovisedAttack.PlanFor(noReady.Table, new[] { Hand }, Hand, d => noReady.Lengths.GetValueOrDefault(d), d => false), "the motion table has no Ready link for the stance");
            Assert.IsNotNull(MuleImprovisedAttack.PlanFor(null, new[] { Hand }, Hand, d => 1f, d => false), "no motion table");
        }

        // ---- the schedule ----------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void A_round_trip_hits_at_the_end_of_the_entry_and_returns_after_the_hold()
        {
            var plan = Coffin().Pick();

            var s = MuleImprovisedAttack.ScheduleFor(plan, 1.0f).Value;

            Assert.AreEqual(1.067f, s.HitAt, 1e-4f, "the hit lands as the lid finishes opening");
            Assert.AreEqual(1.067f + MuleImprovisedAttack.RoundTripHoldSeconds, s.ReturnAt, 1e-4f, "the lid closes after the hold, after the hit");
            Assert.IsTrue(s.ReturnAt > s.HitAt);
            Assert.AreEqual(1.067f + MuleImprovisedAttack.RoundTripHoldSeconds + 1.067f, s.Total, 1e-4f, "the whole swing is entry + hold + return");
            Assert.IsTrue(s.HasReturn);
            Assert.AreEqual(s.HitAt / s.Total, s.HitFraction, 1e-6f);
        }

        [TestMethod]
        public void A_faster_swing_shortens_every_part_of_it()
        {
            var plan = Coffin().Pick();

            var normal = MuleImprovisedAttack.ScheduleFor(plan, 1.0f).Value;
            var fast = MuleImprovisedAttack.ScheduleFor(plan, 2.0f).Value;

            Assert.AreEqual(normal.HitAt / 2, fast.HitAt, 1e-4f);
            Assert.AreEqual(normal.ReturnAt / 2, fast.ReturnAt, 1e-4f);
            Assert.AreEqual(normal.Total / 2, fast.Total, 1e-4f);
            Assert.AreEqual(normal.HitFraction, fast.HitFraction, 1e-5f, "the hit sits at the same place in the swing");
        }

        [TestMethod]
        public void A_timed_strike_lasts_its_nominal_length_with_the_stock_hit_point()
        {
            var plan = new Fake().Pick();

            var s = MuleImprovisedAttack.ScheduleFor(plan, 1.0f).Value;

            Assert.AreEqual(MuleImprovisedAttack.TimedStrikeSeconds, s.Total, 1e-5f);
            Assert.AreEqual(1.0f / 3.0f, s.HitFraction, 1e-5f);
            Assert.IsFalse(s.HasReturn);
        }

        [TestMethod]
        public void Attack_and_action_plans_keep_the_stock_timing_and_so_does_no_plan_or_a_bad_speed()
        {
            var attack = new Fake().Default(Hand, MotionCommand.Ready).Link(Hand, MotionCommand.Ready, MotionCommand.AttackMed1, 0.9f).Pick();
            var action = new Fake().Default(Peace, MotionCommand.Ready).Link(Peace, MotionCommand.Ready, MotionCommand.Twitch1, 0.5f).Pick();

            Assert.IsNull(MuleImprovisedAttack.ScheduleFor(attack, 1.0f));
            Assert.IsNull(MuleImprovisedAttack.ScheduleFor(action, 1.0f));
            Assert.IsNull(MuleImprovisedAttack.ScheduleFor(null, 1.0f));
            Assert.IsNull(MuleImprovisedAttack.ScheduleFor(Coffin().Pick(), 0f));
            Assert.IsNull(MuleImprovisedAttack.ScheduleFor(Coffin().Pick(), float.NaN));
        }

        // ---- the real tables (a Probe: it needs client dats, and CI never runs a Probe) --------------------------------------------

        public TestContext TestContext { get; set; }

        /// <summary>
        /// Runs the live picker over the motion tables of the four forms the owner named, from the dats: the Dark Sarcophagus stand-in
        /// coffin (22116), the Straw Rat (2444), the Door (51554) and the Brilliant Crystal (32030). Prints what each picks. The coffin is
        /// asserted, because it is the shape the whole round trip exists for. Run by name: <c>--filter TestCategory=Probe</c>.
        /// </summary>
        [TestMethod]
        [TestCategory("Probe")]
        public void Probe_the_four_named_forms_against_the_real_motion_tables()
        {
            var datDir = System.Environment.GetEnvironmentVariable("ACE_DAT_PATH");

            if (string.IsNullOrEmpty(datDir) || !System.IO.File.Exists(System.IO.Path.Combine(datDir, "client_portal.dat")))
                Assert.Inconclusive("ACE_DAT_PATH does not name a directory with client_portal.dat; the probe did not run.");

            if (DatManager.PortalDat == null)
            {
                System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
                DatManager.Initialize(datDir, true, false);
            }

            MuleImprovisedAttack.Plan coffin = null;

            foreach (var (name, id) in new[]
            {
                ("Dark Sarcophagus stand-in coffin", 0x09000024u),
                ("Straw Rat", 0x0900008Cu),
                ("Door", 0x09000016u),
                ("Brilliant Crystal", 0x0900015Au),
            })
            {
                var table = DatManager.PortalDat.ReadFromDat<MotionTable>(id);
                var plan = MuleImprovisedAttack.PlanFor(table, null, Hand, MuleImprovisedAttack.LiveLength(table), MuleImprovisedAttack.LiveHasAttackHook);

                TestContext.WriteLine($"PROBE {name} (0x{id:X8}, default style {table.DefaultStyle:X8}): {plan.Kind} {plan.Stance} {plan.Motion}" +
                    $" back={plan.ReturnMotion?.ToString() ?? "none"} length={plan.Length:0.000} return={plan.ReturnLength:0.000} turns={plan.TurnsByMotion}");

                if (id == 0x09000024u)
                    coffin = plan;
            }

            Assert.AreEqual(MuleImprovisedAttack.PlanKind.RoundTrip, coffin.Kind);
            Assert.AreEqual(MotionCommand.On, coffin.Motion);
            Assert.AreEqual(MotionCommand.Off, coffin.ReturnMotion);
            Assert.IsFalse(coffin.TurnsByMotion);
        }
    }
}
