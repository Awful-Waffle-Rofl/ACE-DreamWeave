using System;
using System.Collections.Generic;

using ACE.Entity.Enum.Properties;
using ACE.Server.Entity;
using ACE.Server.Managers;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldEvents;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// World Events: trash leaves no corpse (world_events_trash_corpses_enabled) and the Weave Cache claim pays presence-prorated
    /// XP plus legendary key uses instead (WorldEventClaimBonus). The rules are pure and tested as values; Creature.Die and the
    /// claim handler need a live world, a Player and a Session, so their wiring is pinned on source, every pin proven to
    /// discriminate by running it on a copy with the guarded text removed or moved. No test here reads a PropertyManager key.
    /// </summary>
    [TestClass]
    public class WorldEventClaimBonusTests
    {
        // totals[n] = 1000 * (1 + 2 + ... + n), so delta(n, n+1) = 1000 * (n + 1). Same synthetic chart as DecayingLevelXpTests.
        private static readonly IReadOnlyList<ulong> Chart = BuildChart(700);

        private static IReadOnlyList<ulong> BuildChart(int maxLevel)
        {
            var t = new ulong[maxLevel + 1];

            for (var i = 1; i <= maxLevel; i++)
                t[i] = t[i - 1] + (ulong)(1000 * i);

            return t;
        }

        private const double Growth = 1.008307;

        // ------------------------------------------------------------------------------------------------------
        // XP
        // ------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void Xp_is_the_anchor_curve_times_the_clamped_participation()
        {
            // L300 is AT the anchor: delta(300) = 301 * 1000 = 301,000, hand-computed from the chart's definition.
            Assert.AreEqual(0L, WorldEventClaimBonus.XpAmount(Chart, 300, 300, Growth, 0.0));
            Assert.AreEqual(150_500L, WorldEventClaimBonus.XpAmount(Chart, 300, 300, Growth, 0.5));
            Assert.AreEqual(301_000L, WorldEventClaimBonus.XpAmount(Chart, 300, 300, Growth, 1.0));
            Assert.AreEqual(301_000L, WorldEventClaimBonus.XpAmount(Chart, 300, 300, Growth, 1.5), "above 100% is clamped, never a bonus");
            Assert.AreEqual(0L, WorldEventClaimBonus.XpAmount(Chart, 300, 300, Growth, -0.2));
            Assert.AreEqual(0L, WorldEventClaimBonus.XpAmount(Chart, 300, 300, Growth, double.NaN));

            // L600: 301,000 * 1.008307^300 (literal below, computed separately from the code under test: 301000 * e^(300 ln 1.008307)).
            var full600 = (long)Math.Round(301_000 * Math.Pow(Growth, 300));
            Assert.AreEqual(full600, WorldEventClaimBonus.XpAmount(Chart, 600, 300, Growth, 1.0));
            Assert.AreEqual((long)Math.Round(full600 * 0.5), WorldEventClaimBonus.XpAmount(Chart, 600, 300, Growth, 0.5));
            Assert.AreEqual(full600, WorldEventClaimBonus.XpAmount(Chart, 600, 300, Growth, 7.0));
        }

        [TestMethod]
        public void Xp_uncapped_and_invalid_anchor_pays_nothing()
        {
            // max 0 = uncapped (EnlightenmentXpCurve: a cap applies only when > 0): a huge growth is not clipped by a cap.
            Assert.IsTrue(WorldEventClaimBonus.XpAmount(Chart, 600, 300, 1.2, 1.0) > 1_000_000_000L);
            Assert.AreEqual(0L, WorldEventClaimBonus.XpAmount(Chart, 600, 0, Growth, 1.0));
            Assert.AreEqual(0L, WorldEventClaimBonus.XpAmount(Chart, 600, long.MaxValue, Growth, 1.0));
        }

        [TestMethod]
        public void Prorating_at_one_returns_exactly_the_unscaled_amount()
        {
            // The no-behaviour-change pin for GrantDecayingLevelXp's new fraction parameter: at 1 it is the old formula.
            foreach (var level in new[] { 10, 300, 301, 450, 699 })
                Assert.AreEqual(EnlightenmentXpCurve.DecayingLevelXp(Chart, level, 300, Growth, 0),
                    EnlightenmentXpCurve.ProratedDecayingLevelXp(Chart, level, 300, Growth, 0, 1.0), $"level {level}");
        }

        [TestMethod]
        [TestCategory("RequiresDatFiles")]
        public void Xp_against_the_real_chart_goldens()
        {
            DecayingLevelXpTests.RequireDats();

            var chart = EnlightenmentXpCurve.ExtendedTotals;

            // Goldens are the DecayingLevelXpTests literals (before xp_modifier x quest_xp_modifier), scaled by p.
            Assert.AreEqual(4_922_035_298L, WorldEventClaimBonus.XpAmount(chart, 300, 300, Growth, 1.0));
            Assert.AreEqual(2_461_017_649L, WorldEventClaimBonus.XpAmount(chart, 300, 300, Growth, 0.5));
            Assert.AreEqual(0L, WorldEventClaimBonus.XpAmount(chart, 300, 300, Growth, 0.0));
            Assert.AreEqual(4_922_035_298L, WorldEventClaimBonus.XpAmount(chart, 300, 300, Growth, 2.0), "p > 1 clamps");
            Assert.AreEqual(58_881_570_960L, WorldEventClaimBonus.XpAmount(chart, 600, 300, Growth, 1.0));
            Assert.AreEqual(29_440_785_480L, WorldEventClaimBonus.XpAmount(chart, 600, 300, Growth, 0.5));
            Assert.AreEqual(58_881_570_960L, WorldEventClaimBonus.XpAmount(chart, 600, 300, Growth, 1.5), "p > 1 clamps");
        }

        // ------------------------------------------------------------------------------------------------------
        // Keys
        // ------------------------------------------------------------------------------------------------------

        [TestMethod]
        [DataRow(0.0, 0L, 0L, 0L)]
        [DataRow(0.01, 1L, 0L, 1L)]
        [DataRow(0.37, 7L, 0L, 7L)]
        [DataRow(0.5, 10L, 1L, 0L)]
        [DataRow(0.75, 15L, 1L, 5L)]
        [DataRow(1.0, 20L, 2L, 0L)]
        [DataRow(1.5, 20L, 2L, 0L)]
        public void Key_uses_round_to_the_nearest_use_and_split_into_durable_and_aged(double p, long uses, long durable, long aged)
        {
            var actual = WorldEventClaimBonus.KeyUses(p, 20);
            Assert.AreEqual(uses, actual);

            var plan = Player.PlanLegendaryKeyWithdrawal(actual);
            Assert.AreEqual(durable, plan.Durable);
            Assert.AreEqual(aged, plan.Aged);
            Assert.AreEqual((int)(durable + aged), WorldEventClaimBonus.KeyItemCount(actual));
        }

        [TestMethod]
        public void Key_uses_round_half_up_and_respect_the_setting()
        {
            Assert.AreEqual(1L, WorldEventClaimBonus.KeyUses(0.025, 20), "0.025 x 20 = 0.5 rounds up");
            Assert.AreEqual(2L, WorldEventClaimBonus.KeyUses(0.075, 20), "1.5 rounds up");
            Assert.AreEqual(1L, WorldEventClaimBonus.KeyUses(0.0001, 20), "any presence pays at least one use");
            Assert.AreEqual(0L, WorldEventClaimBonus.KeyUses(1.0, 0), "0 disables");
            Assert.AreEqual(0L, WorldEventClaimBonus.KeyUses(1.0, -3), "negative disables");
            Assert.AreEqual(0L, WorldEventClaimBonus.KeyUses(double.NaN, 20));
            Assert.AreEqual(40L, WorldEventClaimBonus.KeyUses(1.0, 40), "the maximum is the setting");
            Assert.AreEqual(40L, WorldEventClaimBonus.KeyUses(9.0, 40));
        }

        // ------------------------------------------------------------------------------------------------------
        // Who is paid, and what is said
        // ------------------------------------------------------------------------------------------------------

        [TestMethod]
        [DataRow(false, true, DisplayName = "a crate claim (success or the consolation crate) pays XP")]
        [DataRow(true, false, DisplayName = "coal decided pays nothing, and so does a coal that fell back to the crate")]
        public void Xp_is_paid_for_every_crate_and_never_for_coal(bool coalDecided, bool expected)
            => Assert.AreEqual(expected, WorldEventClaimBonus.Pays(coalDecided));

        [TestMethod]
        [DataRow(false, true, true, DisplayName = "crate, trash corpses latched off: keys")]
        [DataRow(false, false, false, DisplayName = "crate, trash kept its corpses: no keys, whatever the XP does")]
        [DataRow(true, true, false, DisplayName = "coal decided: no keys")]
        [DataRow(true, false, false, DisplayName = "coal decided, corpses on: no keys")]
        public void Keys_stand_in_for_corpses_so_they_need_the_corpseless_latch(bool coalDecided, bool trashCorpseless, bool expected)
            => Assert.AreEqual(expected, WorldEventClaimBonus.PaysKeys(coalDecided, trashCorpseless));

        [TestMethod]
        public void The_key_setting_is_clamped_to_the_ceiling()
        {
            Assert.AreEqual(200L, WorldEventClaimBonus.ClampKeyMax(1000));
            Assert.AreEqual(200L, WorldEventClaimBonus.ClampKeyMax(200));
            Assert.AreEqual(20L, WorldEventClaimBonus.ClampKeyMax(20));
            Assert.AreEqual(0L, WorldEventClaimBonus.ClampKeyMax(0), "0 still disables");
            Assert.AreEqual(-5L, WorldEventClaimBonus.ClampKeyMax(-5), "negative still disables (KeyUses reads it as 0)");
            Assert.AreEqual(200L, WorldEventClaimBonus.KeyUses(1.0, WorldEventClaimBonus.ClampKeyMax(1000)), "a typo of 1000 pays at most 200 uses");
            Assert.AreEqual(20, WorldEventClaimBonus.KeyItemCount(200), "200 uses is 20 durable keys, never hundreds of aged ones");
        }

        [TestMethod]
        public void Prorating_rounds_half_away_from_zero_like_its_siblings()
        {
            // Level 127 on the synthetic chart is delta(127) = 128,000 (at or below the anchor); 128,000 / 2048 = 62.5 exactly in binary.
            Assert.AreEqual(63L, EnlightenmentXpCurve.ProratedDecayingLevelXp(Chart, 127, 300, Growth, 0, 1.0 / 2048), "banker's rounding would give 62");
        }

        [TestMethod]
        public void Message_and_log_suffix()
        {
            Assert.AreEqual("You participated for 73% of the event: 1,234,567,890 experience and 15 legendary key uses.",
                WorldEventClaimBonus.Message(0.73, 1_234_567_890L, 15, 0));
            Assert.AreEqual("You participated for 2% of the event: 5 experience and 1 legendary key use.", WorldEventClaimBonus.Message(0.02, 5, 1, 0));
            Assert.AreEqual("You participated for 50% of the event: 9 legendary key uses.", WorldEventClaimBonus.Message(0.5, 0, 9, 0));
            Assert.AreEqual("You participated for 50% of the event: 9 experience.", WorldEventClaimBonus.Message(0.5, 9, 0, 0));
            StringAssert.EndsWith(WorldEventClaimBonus.Message(1.0, 9, 10, 10), "10 of those key uses went to your legendary key bank because your pack was full.");
            Assert.IsNull(WorldEventClaimBonus.Message(0.5, 0, 0, 0), "nothing paid, nothing said");

            Assert.AreEqual(" xp=0 keys=0", WorldEventClaimBonus.LogSuffix(0, 0));
            Assert.AreEqual(" xp=2461017649 keys=10", WorldEventClaimBonus.LogSuffix(2_461_017_649L, 10));
        }

        [TestMethod]
        public void New_settings_default_as_decided()
        {
            Assert.IsFalse(DefaultPropertyManager.DefaultBooleanProperties["world_events_trash_corpses_enabled"].Item, "new behaviour (no trash corpses) is the default");
            Assert.IsTrue(DefaultPropertyManager.DefaultBooleanProperties["world_events_claim_xp_enabled"].Item);
            Assert.AreEqual(300L, DefaultPropertyManager.DefaultLongProperties["world_events_claim_xp_anchor_level"].Item);
            Assert.AreEqual(20L, DefaultPropertyManager.DefaultLongProperties["world_events_claim_key_uses"].Item);
            Assert.AreEqual(1.008307, DefaultPropertyManager.DefaultDoubleProperties["world_events_claim_xp_growth"].Item);

            Assert.AreEqual(WorldEventClaimBonus.DefaultAnchorLevel, DefaultPropertyManager.DefaultLongProperties["world_events_claim_xp_anchor_level"].Item);
            Assert.AreEqual(WorldEventClaimBonus.DefaultKeyUses, DefaultPropertyManager.DefaultLongProperties["world_events_claim_key_uses"].Item);
            Assert.AreEqual(WorldEventClaimBonus.DefaultGrowth, DefaultPropertyManager.DefaultDoubleProperties["world_events_claim_xp_growth"].Item);
        }

        // ------------------------------------------------------------------------------------------------------
        // The corpse decision
        // ------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void Trash_corpseless_truth_table_needs_reference_stamp_latch_and_not_boss()
        {
            Assert.IsTrue(Creature.IsWorldEventTrashCorpselessDeath(true, 7, true, false), "a non-boss event creature of a corpseless run");

            Assert.IsFalse(Creature.IsWorldEventTrashCorpselessDeath(false, 7, true, false), "no back-reference");
            Assert.IsFalse(Creature.IsWorldEventTrashCorpselessDeath(true, null, true, false), "no run stamp");
            Assert.IsFalse(Creature.IsWorldEventTrashCorpselessDeath(true, 7, false, false), "latch off (trash corpses ON): a normal corpse");
            Assert.IsFalse(Creature.IsWorldEventTrashCorpselessDeath(true, 7, true, true), "the boss keeps its corpse");
        }

        [TestMethod]
        public void Orphan_death_truth_table_needs_owned_no_reference_not_boss_and_no_add_exemption()
        {
            Assert.IsTrue(Creature.IsWorldEventOrphanDeath(false, true, false, false), "adopted, back-reference cut or never set, not the boss: leaves nothing");

            Assert.IsFalse(Creature.IsWorldEventOrphanDeath(true, true, false, false), "back-reference present: the run-latched predicates decide, not this one");
            Assert.IsFalse(Creature.IsWorldEventOrphanDeath(false, false, false, false), "never adopted: not an event creature");
            Assert.IsFalse(Creature.IsWorldEventOrphanDeath(false, true, true, false), "a recorded boss or warlord keeps its corpse after Finish");
            Assert.IsFalse(Creature.IsWorldEventOrphanDeath(false, true, false, true), "an add of an open corpses-ON run keeps its corpse");
        }

        [TestMethod]
        public void Add_keeps_its_corpse_only_for_an_open_run_latched_corpses_on()
        {
            Assert.IsTrue(Creature.IsWorldEventAddKeepsCorpse(true, false, true));

            Assert.IsFalse(Creature.IsWorldEventAddKeepsCorpse(false, false, true), "not an add");
            Assert.IsFalse(Creature.IsWorldEventAddKeepsCorpse(true, true, true), "the run's cleanup has started: nothing");
            Assert.IsFalse(Creature.IsWorldEventAddKeepsCorpse(true, false, false), "corpseless or never latched: nothing");
        }

        [TestMethod]
        public void Orphan_and_trash_predicates_never_both_fire()
        {
            foreach (var reference in new[] { false, true })
                foreach (var stamp in new int?[] { null, 7 })
                    foreach (var corpseless in new[] { false, true })
                        foreach (var boss in new[] { false, true })
                        {
                            var trash = Creature.IsWorldEventTrashCorpselessDeath(reference, stamp, corpseless, boss);
                            var orphan = Creature.IsWorldEventOrphanDeath(reference, stamp != null, boss, false);

                            Assert.IsFalse(trash && orphan, $"ref={reference} stamp={stamp} corpseless={corpseless} boss={boss}");
                        }
        }

        [TestMethod]
        public void Corpse_required_only_for_a_boss_or_a_run_latched_corpses_on()
        {
            Assert.IsTrue(Creature.IsWorldEventCorpseRequired(true, false), "the boss gets a real corpse instead of the ground drop");
            Assert.IsTrue(Creature.IsWorldEventCorpseRequired(false, true), "trash of a corpses-ON run keeps its loot in a corpse");
            Assert.IsFalse(Creature.IsWorldEventCorpseRequired(false, false), "never latched or corpseless: the weenie's NoCorpse stands");
        }

        private static Creature NewCreature(uint guid)
            => new Creature(new ACE.Entity.Models.Weenie { WeenieClassId = 42, WeenieType = ACE.Entity.Enum.WeenieType.Creature }, new ACE.Entity.ObjectGuid(guid));

        [TestMethod]
        public void An_adopted_generated_add_is_owned_unstamped_and_follows_the_runs_latch()
        {
            TestGameTables.EnsureInitialized();

            var corpseless = new WorldEvent(21, null, null, null);
            corpseless.LatchTrashCorpses(false);

            var add = NewCreature(0x80002001u);
            Assert.IsFalse(WorldEventHooks.IsOrphanCorpselessDeath(add), "control: a never-adopted creature is no event creature");

            corpseless.Spawner.AdoptGeneratedAdd(corpseless, add);

            Assert.IsTrue(add.WorldEventOwned, "the adopt marks the add");
            Assert.AreSame(corpseless, add.WorldEventAddRun);
            Assert.IsNull(add.P_WorldEvent, "an add never holds the back-reference (participation and alive counts read it)");
            Assert.IsNull(add.GetProperty(PropertyInt.WorldEventId), "an add is deliberately not stamped");
            Assert.IsTrue(WorldEventHooks.IsOrphanCorpselessDeath(add), "an add of a corpseless run leaves nothing");
            Assert.IsFalse(WorldEventHooks.RequiresCorpse(add), "and a NoCorpse weenie keeps its NoCorpse");

            var corpses = new WorldEvent(22, null, null, null);
            corpses.LatchTrashCorpses(true);

            var keeper = NewCreature(0x80002002u);
            corpses.Spawner.AdoptGeneratedAdd(corpses, keeper);

            Assert.IsFalse(WorldEventHooks.IsOrphanCorpselessDeath(keeper), "an add of an open corpses-ON run keeps its corpse (the tunable is honoured)");
            Assert.IsTrue(WorldEventHooks.RequiresCorpse(keeper), "and gets a real corpse rather than a ground drop");

            var boss = NewCreature(0x80002003u);
            boss.WorldEventOwned = true;
            boss.WorldEventBoss = true;
            Assert.IsFalse(WorldEventHooks.IsOrphanCorpselessDeath(boss), "a recorded boss is never an orphan, even with no back-reference");
            Assert.IsTrue(WorldEventHooks.RequiresCorpse(boss));
        }

        [TestMethod]
        public void An_add_of_a_closed_run_leaves_nothing_even_when_latched_corpses_on()
        {
            TestGameTables.EnsureInitialized();

            var run = new WorldEvent(23, null, null, null);
            run.LatchTrashCorpses(true);

            var add = NewCreature(0x80002004u);
            run.Spawner.AdoptGeneratedAdd(run, add);
            Assert.IsFalse(WorldEventHooks.IsOrphanCorpselessDeath(add), "positive control: open and corpses ON keeps the corpse");

            Assert.IsTrue(Creature.IsWorldEventOrphanDeath(false, true, false, Creature.IsWorldEventAddKeepsCorpse(true, true, true)),
                "once the run's cleanup has started (IsClosed) the same add leaves nothing");

            // Through the hook, on a real spawner: the creature pass (DestroyAll without caches) latches creaturePassRan,
            // which is what Spawner.IsClosed reads. Pins that the hook actually asks the spawner, not a constant.
            // The latch is set under the spawner lock before the destroy loop. The loop then Destroy()s the held add, which has
            // no landblock or physics in this harness and throws; that part is not under test, the latch is.
            try
            {
                run.Spawner.DestroyAll(run, false);
            }
            catch (NullReferenceException)
            {
            }

            Assert.IsTrue(run.Spawner.IsClosed, "the creature pass closed the spawner");
            Assert.IsTrue(WorldEventHooks.IsOrphanCorpselessDeath(add), "the same add, after the run's creature pass, leaves nothing even though the run is latched corpses ON");
        }

        [TestMethod]
        public void The_run_latch_decides_corpse_and_bank()
        {
            // trash corpses OFF (the default): no corpse, and no bank even with pooled loot latched on.
            var off = new WorldEvent(7, null, null, null);
            off.LatchTrashCorpses(false);
            off.LatchPooledLoot(true);
            Assert.IsTrue(off.TrashCorpseless);
            Assert.IsNull(off.LootPool, "pooled loot is not used for event trash while trash corpses are off");
            Assert.IsTrue(Creature.IsWorldEventTrashCorpselessDeath(off, 7, 0x80000001u));
            Assert.IsFalse(Creature.IsWorldEventPooledDeath(off, 7, 0x80000001u), "nothing banks");
            Assert.IsFalse(Creature.IsWorldEventTrashCorpselessDeath(off, null, 0x80000001u), "no persisted stamp");
            Assert.IsFalse(Creature.IsWorldEventTrashCorpselessDeath(null, 7, 0x80000001u));

            // trash corpses ON: today's behaviour exactly - the pooled-loot switch governs.
            var onPooled = new WorldEvent(8, null, null, null);
            onPooled.LatchTrashCorpses(true);
            onPooled.LatchPooledLoot(true);
            Assert.IsFalse(onPooled.TrashCorpseless);
            Assert.IsNotNull(onPooled.LootPool);
            Assert.IsFalse(Creature.IsWorldEventTrashCorpselessDeath(onPooled, 7, 0x80000001u));
            Assert.IsTrue(Creature.IsWorldEventPooledDeath(onPooled, 7, 0x80000001u), "the old pooled-loot death is unchanged");

            var onCorpses = new WorldEvent(9, null, null, null);
            onCorpses.LatchTrashCorpses(true);
            onCorpses.LatchPooledLoot(false);
            Assert.IsFalse(Creature.IsWorldEventTrashCorpselessDeath(onCorpses, 7, 0x80000001u), "a normal corpse");
            Assert.IsFalse(Creature.IsWorldEventPooledDeath(onCorpses, 7, 0x80000001u));

            // A run that never latched the new switch is the old behaviour (existing tests build such runs).
            var never = new WorldEvent(10, null, null, null);
            never.LatchPooledLoot(true);
            Assert.IsFalse(never.TrashCorpseless);
            Assert.IsNotNull(never.LootPool);
        }

        [TestMethod]
        public void The_trash_latch_takes_the_first_answer_only()
        {
            var evt = new WorldEvent(11, null, null, null);
            evt.LatchTrashCorpses(false);
            evt.LatchTrashCorpses(true);
            Assert.IsTrue(evt.TrashCorpseless, "a second latch cannot turn corpses on mid-run");

            var other = new WorldEvent(12, null, null, null);
            other.LatchTrashCorpses(true);
            other.LatchTrashCorpses(false);
            Assert.IsFalse(other.TrashCorpseless, "nor off");
        }

        [TestMethod]
        public void The_hook_reads_the_run_for_an_event_creature_only()
        {
            TestGameTables.EnsureInitialized();

            var run = new WorldEvent(13, null, null, null);
            run.LatchTrashCorpses(false);

            var plain = new Creature(new ACE.Entity.Models.Weenie { WeenieClassId = 42, WeenieType = ACE.Entity.Enum.WeenieType.Creature }, new ACE.Entity.ObjectGuid(0x80001234u));
            Assert.IsFalse(WorldEventHooks.IsTrashCorpselessDeath(plain), "a non-event creature is never corpseless");

            var trash = new Creature(new ACE.Entity.Models.Weenie { WeenieClassId = 42, WeenieType = ACE.Entity.Enum.WeenieType.Creature }, new ACE.Entity.ObjectGuid(0x80001235u));
            trash.P_WorldEvent = run;
            trash.SetProperty(PropertyInt.WorldEventId, (int)run.RunId);
            Assert.IsTrue(WorldEventHooks.IsTrashCorpselessDeath(trash), "positive control: a non-boss creature of the corpseless run");

            var ontoCorpses = new WorldEvent(14, null, null, null);
            ontoCorpses.LatchTrashCorpses(true);
            trash.P_WorldEvent = ontoCorpses;
            trash.SetProperty(PropertyInt.WorldEventId, (int)ontoCorpses.RunId);
            Assert.IsFalse(WorldEventHooks.IsTrashCorpselessDeath(trash), "trash corpses on: a normal corpse");
        }

        // ------------------------------------------------------------------------------------------------------
        // Wiring pins (source)
        // ------------------------------------------------------------------------------------------------------

        private const string DieSignature = "protected virtual void Die(DamageHistoryInfo lastDamager, DamageHistoryInfo topDamager)";
        private const string TrashDecide = "var eventTrashCorpseless = ACE.Server.WorldEvents.WorldEventHooks.IsTrashCorpselessDeath(this);";

        /// <summary>Die: decided once and OR-ed into suppressCorpse, which is what the corpse step reads.</summary>
        private static string DieFault(string body)
        {
            var decide = body.IndexOf(TrashDecide, StringComparison.Ordinal);

            if (decide < 0)
                return "the corpseless decision is missing";

            var suppress = body.IndexOf("var suppressCorpse = ", StringComparison.Ordinal);
            var suppressEnd = suppress < 0 ? -1 : body.IndexOf(';', suppress);

            if (suppress < decide || suppressEnd < 0 || !body.Substring(suppress, suppressEnd - suppress).Contains("|| eventTrashCorpseless "))
                return "eventTrashCorpseless is not OR-ed into suppressCorpse";

            var skip = body.IndexOf("if (!suppressCorpse)", StringComparison.Ordinal);

            if (skip < suppress)
                return "the corpse step does not read suppressCorpse";

            return null;
        }

        [TestMethod]
        public void Die_suppresses_the_corpse_of_corpseless_event_trash()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Creature_Death.cs"), DieSignature);

            Assert.IsNull(DieFault(body));

            Assert.IsNotNull(DieFault(body.Replace(TrashDecide, "")), "no decision must fail the pin");
            Assert.IsNotNull(DieFault(body.Replace("|| eventTrashCorpseless ", "")), "dropping the OR must fail the pin");
            Assert.IsNotNull(DieFault(body.Replace("if (!suppressCorpse)", "if (true)")), "an unconditional corpse must fail the pin");
        }

        private const string OrphanDecide = "var eventOrphan = ACE.Server.WorldEvents.WorldEventHooks.IsOrphanCorpselessDeath(this);";

        /// <summary>Die: the orphan decision is made once, before suppressCorpse, and OR-ed into it.</summary>
        private static string OrphanDieFault(string body)
        {
            var decide = body.IndexOf(OrphanDecide, StringComparison.Ordinal);

            if (decide < 0)
                return "the orphan decision is missing";

            var suppress = body.IndexOf("var suppressCorpse = ", StringComparison.Ordinal);
            var suppressEnd = suppress < 0 ? -1 : body.IndexOf(';', suppress);

            if (suppress < decide || suppressEnd < 0 || !body.Substring(suppress, suppressEnd - suppress).Contains("|| eventOrphan "))
                return "eventOrphan is not OR-ed into suppressCorpse";

            return null;
        }

        [TestMethod]
        public void Die_suppresses_the_corpse_of_an_orphaned_event_creature()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Creature_Death.cs"), DieSignature);

            Assert.IsNull(OrphanDieFault(body));

            Assert.IsNotNull(OrphanDieFault(body.Replace(OrphanDecide, "")), "no decision must fail the pin");
            Assert.IsNotNull(OrphanDieFault(body.Replace("|| eventOrphan ", "")), "dropping the OR must fail the pin");
        }

        [TestMethod]
        public void The_orphan_hook_is_cheap_in_memory_checks_only_and_never_reads_the_stamp()
        {
            var src = PooledLootSourceText.Read("Source/ACE.Server/WorldEvents/WorldEventHooks.cs");
            var at = src.IndexOf("public static bool IsOrphanCorpselessDeath(Creature creature)", StringComparison.Ordinal);

            Assert.IsTrue(at >= 0);

            var end = src.IndexOf("public static bool RequiresCorpse", at, StringComparison.Ordinal);
            var body = src.Substring(at, end - at);

            var owned = body.IndexOf("!creature.WorldEventOwned", StringComparison.Ordinal);

            Assert.IsTrue(owned >= 0, "the owned flag is the first, cheapest test");
            Assert.IsTrue(body.IndexOf("creature.P_WorldEvent != null", StringComparison.Ordinal) > owned);
            StringAssert.Contains(body, "creature.WorldEventBoss");
            Assert.IsFalse(body.Contains("GetProperty("), "no property read on the death path");
        }

        [TestMethod]
        public void Every_creature_adopt_and_scene_placement_marks_the_creature_as_owned()
        {
            var adopt = PooledLootSourceText.Read("Source/ACE.Server/WorldEvents/WorldEventSpawner.cs");
            var mark = adopt.IndexOf("ownedCreature.WorldEventOwned = true;", StringComparison.Ordinal);
            var split = adopt.IndexOf("if (!CountsAsLive(kind))", mark, StringComparison.Ordinal);

            Assert.IsTrue(mark >= 0 && split > mark, "the mark precedes the live/not-live kind split, so every kind is covered");
            StringAssert.Contains(adopt, "ownedCreature.WorldEventAddRun = evt;");

            var scene = PooledLootSourceText.Read("Source/ACE.Server/WorldEvents/WorldEventScene.cs");
            StringAssert.Contains(scene, "sceneCreature.WorldEventOwned = true;");
        }

        [TestMethod]
        public void The_boss_and_the_warlords_are_recorded_on_the_creature_when_adopted()
        {
            var adopt = PooledLootSourceText.Read("Source/ACE.Server/WorldEvents/WorldEventSpawner.cs");
            var bossAt = adopt.IndexOf("bossGuid = creature.Guid.Full;", StringComparison.Ordinal);

            Assert.IsTrue(bossAt >= 0);

            var markAt = adopt.IndexOf("creature.WorldEventBoss = true;", bossAt, StringComparison.Ordinal);

            Assert.IsTrue(markAt > bossAt && markAt < bossAt + 600, "the Boss slot marks the creature right where it records bossGuid");

            var battle = PooledLootSourceText.Read("Source/ACE.Server/WorldEvents/WorldEventSpawner.Battle.cs");
            var recordAt = battle.IndexOf("battleBosses[side] = creature;", StringComparison.Ordinal);

            Assert.IsTrue(recordAt >= 0);
            Assert.IsTrue(battle.IndexOf("creature.WorldEventBoss = true;", recordAt, StringComparison.Ordinal) > recordAt, "a recorded warlord is marked on the creature");

            // The duplicate branch (earlier in the method) must not mark the creature it is about to destroy.
            Assert.IsFalse(battle.Substring(0, recordAt).Contains("WorldEventBoss"), "only the recorded warlord is marked");
        }

        [TestMethod]
        public void CreateCorpse_never_ground_drops_for_a_stamped_event_creature()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Creature_Death.cs"),
                "protected void CreateCorpse(DamageHistoryInfo killer, bool hadVitae = false)");

            var noCorpse = body.IndexOf("if (NoCorpse)", StringComparison.Ordinal);
            var olthoi = body.IndexOf("if (killer != null && killer.IsOlthoiPlayer) return;", StringComparison.Ordinal);
            var gate = body.IndexOf("if (!ACE.Server.WorldEvents.WorldEventHooks.RequiresCorpse(this))", StringComparison.Ordinal);
            var drop = body.IndexOf("DropLootInWorld(loot, Location, Guid);", StringComparison.Ordinal);

            Assert.IsTrue(noCorpse >= 0 && olthoi > noCorpse, "the Olthoi early return stays in the NoCorpse branch");
            Assert.IsTrue(gate > olthoi, "the event override sits AFTER the Olthoi early return");
            Assert.IsTrue(drop > gate, "the ground drop sits inside the gated branch");
            Assert.IsFalse(body.Substring(0, gate).Contains("DropLootInWorld"));

            var hook = PooledLootSourceText.Read("Source/ACE.Server/WorldEvents/WorldEventHooks.cs");
            StringAssert.Contains(hook, "Creature.IsWorldEventCorpseRequired(false, run != null && run.TrashCorpsesLatchedOn)");
        }

        private const string ActiveLatch = "LatchTrashCorpses(ReadTrashCorpsesSwitch());";

        private static string LatchFault(string source)
        {
            var trash = source.IndexOf(ActiveLatch, StringComparison.Ordinal);
            var pooled = source.IndexOf("LatchPooledLoot(ReadPooledLootSwitch());", StringComparison.Ordinal);
            var active = source.IndexOf("Transition(WorldEventState.Active", StringComparison.Ordinal);
            var becameActive = source.IndexOf("OnBecameActive(now);", StringComparison.Ordinal);

            if (trash < active || trash > becameActive)
                return "the trash latch is not on the Active edge ahead of the first spawn";

            if (pooled < trash)
                return "the pooled latch runs before the trash latch, so it cannot see it";

            return null;
        }

        [TestMethod]
        public void The_trash_latch_sits_on_the_Active_edge_ahead_of_the_pooled_latch()
        {
            var source = PooledLootSourceText.Read("Source/ACE.Server/WorldEvents/WorldEvent.cs");

            Assert.IsNull(LatchFault(source));

            Assert.IsNotNull(LatchFault(source.Replace(ActiveLatch, "")), "no latch must fail the pin");
            Assert.IsNotNull(LatchFault(source.Replace(ActiveLatch, "").Replace("LatchPooledLoot(ReadPooledLootSwitch());", "LatchPooledLoot(ReadPooledLootSwitch());" + ActiveLatch)),
                "a trash latch after the pooled latch must fail the pin");
        }

        private const string HandleSignature = "private static bool Handle(WorldObject cache, Player player)";
        private const string KeysCall = "(keysGiven, keysBanked) = GiveClaimKeys(evt, player, bonusKeyUses);";
        private const string KeysGate = "WorldEventClaimBonus.PaysKeys(payout.PayCoal, evt.TrashCorpseless)";
        private const string Clamp = "var keyMax = WorldEventClaimBonus.ClampKeyMax(keyMaxConfigured);";
        private const string XpGate = "&& player.CanReceiveXpGrant)";
        private const string XpCall = "xpGranted = player.GrantDecayingLevelXp(anchor, growth, 0, lumFraction, bonusParticipation);";
        private const string LumCall = "lumGranted = ACE.Server.Entity.EnlightenmentXpCurve.LuminanceFromXp(xpGranted, lumFraction);";
        private const string BonusGate = "WorldEventClaimBonus.Pays(payout.PayCoal)";
        private const string RoomCheck = "roomShort = freeSlots < WorldEventClaimRules.RequiredFreeSlots(extras);";

        private static (int Open, int Close) ClaimLock(string body)
        {
            var lockAt = body.IndexOf("lock (evt.ClaimedCharacters)", StringComparison.Ordinal);
            var open = body.IndexOf('{', lockAt);
            var depth = 0;

            for (var i = open; i < body.Length; i++)
            {
                if (body[i] == '{')
                    depth++;
                else if (body[i] == '}' && --depth == 0)
                    return (open, i);
            }

            return (-1, -1);
        }

        /// <summary>
        /// The claim wiring: the gate (a crate, success or consolation, not coal), presence known only, keys under the lock AFTER the mark,
        /// XP outside the lock and after the claim's give-failed returns, the room precheck counting only crate extras (keys fill what fits, the rest is banked), and the new
        /// log suffix last.
        /// </summary>
        private static string HandlerFault(string body)
        {
            var (open, close) = ClaimLock(body);

            if (close < 0)
                return "no claim lock";

            var mark = body.IndexOf("evt.ClaimedCharacters.Add(characterGuid);", StringComparison.Ordinal);
            var keys = body.IndexOf(KeysCall, StringComparison.Ordinal);

            if (keys < 0 || keys < mark || keys < open || keys > close)
                return "the keys are not given inside the lock after the claim is marked";

            var xp = body.IndexOf(XpCall, StringComparison.Ordinal);
            var giveFailed = body.IndexOf("claim-give-failed", StringComparison.Ordinal);

            if (xp < 0 || (xp > open && xp < close) || xp < giveFailed)
                return "the xp is not paid outside the lock after the give-failed return";

            var lum = body.IndexOf(LumCall, StringComparison.Ordinal);

            if (lum < xp || (lum > open && lum < close))
                return "the luminance shown is not derived from the credited xp, outside the lock, right after the xp grant";

            if (!body.Contains(BonusGate))
                return "the bonus is not gated on a non-coal claim";

            if (!body.Contains("if (presenceKnown)"))
                return "an unknown presence is not handled";

            if (!body.Contains(RoomCheck) || body.Contains("keyItems"))
                return "the room precheck must count the crate and extras only: keys fill what fits and bank the rest";

            if (!body.Contains(KeysGate))
                return "the keys are not gated on the corpseless run latch";

            if (!body.Contains(Clamp) || !body.Contains("KeyUses(bonusParticipation, keyMax)"))
                return "the key setting is not clamped before it sizes the payout";

            if (!body.Contains(XpGate))
                return "the xp is paid to a player the grant would drop";

            var granted = body.IndexOf("result=granted payout=", StringComparison.Ordinal);
            var line = body.IndexOf("\n", granted, StringComparison.Ordinal);
            var text = body.Substring(granted, line - granted);

            if (!text.EndsWith("{pipelineLogSuffix}{WorldEventClaimBonus.LogSuffix(xpGranted, keysGiven + keysBanked)}\");"))
                return "the xp= keys= suffix is not appended last on the granted line";

            if (xp > granted)
                return "the xp is paid after the log line that reports it";

            return null;
        }

        [TestMethod]
        public void Claim_pays_xp_and_keys_only_through_the_gated_paths()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldEvents/WorldEventCacheHandler.cs"), HandleSignature);

            Assert.IsNull(HandlerFault(body));

            // keys moved before the mark
            const string Mark = "evt.ClaimedCharacters.Add(characterGuid);";
            Assert.IsNotNull(HandlerFault(body.Replace(KeysCall, "").Replace(Mark, KeysCall + "\n" + Mark)), "keys before the mark must fail the pin");
            // keys outside the lock
            Assert.IsNotNull(HandlerFault(body.Replace(KeysCall, "").Replace("if (denial != ClaimDenial.None)", KeysCall + "\n            if (denial != ClaimDenial.None)")), "keys outside the lock must fail the pin");
            // xp inside the lock
            Assert.IsNotNull(HandlerFault(body.Replace(XpCall, "").Replace(Mark, XpCall + "\n" + Mark)), "xp inside the lock must fail the pin");
            // luminance line removed or moved inside the lock
            Assert.IsNotNull(HandlerFault(body.Replace(LumCall, "")), "a missing luminance line must fail the pin");
            Assert.IsNotNull(HandlerFault(body.Replace(LumCall, "").Replace(Mark, LumCall + "\n" + Mark)), "luminance inside the lock must fail the pin");
            // no gate
            Assert.IsNotNull(HandlerFault(body.Replace(BonusGate, "true")), "no success gate must fail the pin");
            // room precheck that counts keys again
            Assert.IsNotNull(HandlerFault(body.Replace(RoomCheck, "roomShort = freeSlots < WorldEventClaimRules.RequiredFreeSlots(extras) + 10;")), "a precheck that counts keys must fail the pin");
            // keys not gated on the latch
            Assert.IsNotNull(HandlerFault(body.Replace(KeysGate, "WorldEventClaimBonus.Pays(payout.PayCoal)")), "ungated keys must fail the pin");
            // no clamp
            Assert.IsNotNull(HandlerFault(body.Replace(Clamp, "var keyMax = keyMaxConfigured;")), "no clamp must fail the pin");
            // xp to a player that cannot receive it
            Assert.IsNotNull(HandlerFault(body.Replace(XpGate, ")")), "an ungated xp must fail the pin");
            // suffix not last
            Assert.IsNotNull(HandlerFault(body.Replace("{pipelineLogSuffix}{WorldEventClaimBonus.LogSuffix(xpGranted, keysGiven + keysBanked)}", "{WorldEventClaimBonus.LogSuffix(xpGranted, keysGiven + keysBanked)}{pipelineLogSuffix}")),
                "reordering the log suffix must fail the pin");
            // unknown presence not handled
            Assert.IsNotNull(HandlerFault(body.Replace("if (presenceKnown)", "if (true)")));
        }

        [TestMethod]
        public void Keys_that_fit_are_created_and_the_remainder_is_banked()
        {
            var made = new List<uint>();
            var banked = new List<long>();

            // A pack that takes one key: 20 uses = 2 durable, 1 fits, 10 uses go to the bank.
            var (given, bank, durable, aged) = WorldEventClaimBonus.DeliverKeys(20, wcid => { if (made.Count >= 1) return false; made.Add(wcid); return true; }, banked.Add);

            Assert.AreEqual(10L, given);
            Assert.AreEqual(10L, bank);
            Assert.AreEqual(1L, durable);
            Assert.AreEqual(0L, aged);
            CollectionAssert.AreEqual(new long[] { 10 }, banked);

            // A pack that takes everything banks nothing.
            banked.Clear();
            var full = WorldEventClaimBonus.DeliverKeys(15, wcid => true, banked.Add);
            Assert.AreEqual((15L, 0L, 1L, 5L), full);
            Assert.AreEqual(0, banked.Count, "no shortfall, no bank call");

            Assert.AreEqual((0L, 0L, 0L, 0L), WorldEventClaimBonus.DeliverKeys(0, wcid => true, banked.Add));
        }

        [TestMethod]
        public void A_create_that_throws_part_way_banks_only_the_uses_not_created()
        {
            var banked = new List<long>();
            var calls = 0;

            // 19 uses = 1 durable + 9 aged; the creator makes the durable and 3 aged keys, then throws on the 5th call.
            var (given, bank, durable, aged) = WorldEventClaimBonus.DeliverKeys(19, wcid =>
            {
                if (++calls == 5)
                    throw new InvalidOperationException("boom");

                return true;
            }, banked.Add);

            Assert.AreEqual(13L, given, "1 durable (10) + 3 aged keys made before the throw");
            Assert.AreEqual(6L, bank);
            Assert.AreEqual(1L, durable);
            Assert.AreEqual(3L, aged);
            CollectionAssert.AreEqual(new long[] { 6 }, banked, "the rest is banked, not lost and not double paid");
        }

        [TestMethod]
        public void The_player_delivery_credits_the_key_bank_and_saves()
        {
            // Expression-bodied, so MethodBody refuses it: slice from the signature to the next member's doc comment instead.
            var source = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_Bank.cs");
            var start = source.IndexOf("internal (long Given, long Banked, long Durable, long Aged) GiveLegendaryKeyUses(long uses)", StringComparison.Ordinal);
            Assert.IsTrue(start >= 0, "fixture: GiveLegendaryKeyUses");
            var end = source.IndexOf("public void WithdrawLegendaryKeys", start, StringComparison.Ordinal);
            var body = source.Substring(start, end - start);

            Assert.IsNull(BankFault(body));
            Assert.IsNotNull(BankFault(body.Replace("ModifyBankBalance(PropertyInt64.BankedLegendaryKeys, shortfall);", "")), "no credit must fail the pin");
            Assert.IsNotNull(BankFault(body.Replace("RushNextPlayerSave(5);", "")), "no save must fail the pin");
            Assert.IsNotNull(BankFault(body.Replace("TryCreateLegendaryKey", "TryCreateNothing")), "a different creator must fail the pin");
        }

        private static string BankFault(string body)
        {
            var credit = body.IndexOf("ModifyBankBalance(PropertyInt64.BankedLegendaryKeys, shortfall);", StringComparison.Ordinal);
            var save = body.IndexOf("RushNextPlayerSave(5);", StringComparison.Ordinal);

            if (!body.Contains("WorldEventClaimBonus.DeliverKeys(uses, TryCreateLegendaryKey,"))
                return "does not deliver through DeliverKeys with the pack creator";

            if (credit < 0)
                return "the shortfall is not credited to the legendary-key bank";

            if (save < credit)
                return "the bank credit is not followed by a save";

            return null;
        }

        [TestMethod]
        public void Luminance_fraction_clamp_default_and_message()
        {
            Assert.AreEqual(0.0002, WorldEventClaimBonus.DefaultLuminanceFraction);
            Assert.AreEqual(WorldEventClaimBonus.DefaultLuminanceFraction, DefaultPropertyManager.DefaultDoubleProperties["world_events_claim_xp_luminance_fraction"].Item);
            Assert.AreEqual(0.0, WorldEventClaimBonus.ClampLuminanceFraction(-1));
            Assert.AreEqual(0.0, WorldEventClaimBonus.ClampLuminanceFraction(double.NaN));
            Assert.AreEqual(0.0, WorldEventClaimBonus.ClampLuminanceFraction(double.PositiveInfinity));
            Assert.AreEqual(1.0, WorldEventClaimBonus.ClampLuminanceFraction(5));
            Assert.AreEqual(0.0002, WorldEventClaimBonus.ClampLuminanceFraction(0.0002));

            Assert.AreEqual("You participated for 50% of the event: 9 experience and 2 luminance.", WorldEventClaimBonus.Message(0.5, 9, 0, 0, 2));
            Assert.AreEqual("You participated for 50% of the event: 1,000 experience, 200 luminance and 3 legendary key uses.", WorldEventClaimBonus.Message(0.5, 1000, 3, 0, 200));
            Assert.IsNull(WorldEventClaimBonus.Message(0.5, 0, 0, 0, 0));
        }
    }
}
