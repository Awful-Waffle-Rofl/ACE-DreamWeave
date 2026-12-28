using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

using ACE.Server.ThreadDungeons;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.ThreadDungeons.ThreadEncounterTestFixtures;

namespace ACE.Server.Tests.ThreadDungeons
{
    /// <summary>
    /// Encounter Lures Task 8: the prizeRolls config key (TryReadPrizeRolls), the shared payer (GrantRolls), and each
    /// prize kind's hook paying rolls x winners through its own seams. The harness cannot build a Player, so the
    /// winners are lists of nulls.
    /// </summary>
    [TestClass]
    public class LurePrizeRollsTests
    {
        private static JsonElement Json(string text)
        {
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.Clone();
        }

        private static ThreadEncounterInstance NewInstance(string kind, IThreadEncounterType type, out ThreadDungeonRun run)
        {
            var point = Point(DungeonCell(), 0, 0);
            run = DungeonRun(new[] { point });
            return run.NewEncounterInstance(new ThreadEncounterPick(1, Type(kind, kind: kind), Candidate(point), 7), type);
        }

        // ---- the reader --------------------------------------------------------------------------------------------

        [TestMethod]
        public void TryReadPrizeRolls_table()
        {
            Assert.IsTrue(ThreadEncounterPrize.TryReadPrizeRolls(Json("{}"), 1, 1, out var rolls, out var error));
            Assert.AreEqual(1, rolls);
            Assert.IsNull(error);

            Assert.IsTrue(ThreadEncounterPrize.TryReadPrizeRolls(Json("{}"), 0, 0, out rolls, out _));
            Assert.AreEqual(0, rolls, "absent gives the fallback");

            Assert.IsTrue(ThreadEncounterPrize.TryReadPrizeRolls(default, 1, 1, out rolls, out _), "an undefined config is absent");
            Assert.AreEqual(1, rolls);

            foreach (var ok in new[] { 1, 2, 4 })
            {
                Assert.IsTrue(ThreadEncounterPrize.TryReadPrizeRolls(Json("{\"prizeRolls\":" + ok + "}"), 1, 1, out rolls, out error), error);
                Assert.AreEqual(ok, rolls);
            }

            foreach (var bad in new[] { "0", "5", "1.5", "\"2\"", "null", "-1", "true" })
            {
                Assert.IsFalse(ThreadEncounterPrize.TryReadPrizeRolls(Json("{\"prizeRolls\":" + bad + "}"), 1, 1, out _, out error), bad);
                StringAssert.Contains(error, "config.prizeRolls", bad);
            }

            Assert.IsTrue(ThreadEncounterPrize.TryReadPrizeRolls(Json("{\"prizeRolls\":0}"), 0, 0, out rolls, out _), "a min of 0 admits 0");
            Assert.AreEqual(0, rolls);
        }

        // ---- the payer ---------------------------------------------------------------------------------------------

        [TestMethod]
        public void GrantRolls_grants_rolls_times_per_winner_and_counts_the_lure_slot_only()
        {
            var point = Point(DungeonCell(), 0, 0);
            var run = DungeonRun(new[] { point });
            var lureInstance = run.NewEncounterInstance(new ThreadEncounterPick(1, Type("defense", kind: "defense"), Candidate(point), 7), new DefenseEncounterType());
            var otherInstance = run.NewEncounterInstance(new ThreadEncounterPick(2, Type("defense", kind: "defense"), Candidate(point), 8), new DefenseEncounterType());
            run.Lure = new LureTag("defense", true, 1008701);
            run.LureSlot = 1;

            var calls = 0;
            Assert.AreEqual(6, ThreadEncounterPrize.GrantRolls(lureInstance, new[] { "a", "b", "c" }, 2, w => { calls++; return true; }));
            Assert.AreEqual(6, calls);
            Assert.AreEqual(6, run.LureRecord.PrizeRollsPaid, "the Lure slot's rolls are counted");

            Assert.AreEqual(4, ThreadEncounterPrize.GrantRolls(otherInstance, new[] { "a", "b" }, 2, w => true));
            Assert.AreEqual(6, run.LureRecord.PrizeRollsPaid, "another slot's rolls are not");

            // A refused grant is not counted, and the roll still happens for the next winner.
            var n = 0;
            Assert.AreEqual(3, ThreadEncounterPrize.GrantRolls(lureInstance, new[] { "a", "b" }, 2, w => ++n != 2));
            Assert.AreEqual(9, run.LureRecord.PrizeRollsPaid);

            Assert.AreEqual(0, ThreadEncounterPrize.GrantRolls<string>(lureInstance, null, 2, w => true));
            Assert.AreEqual(9, run.LureRecord.PrizeRollsPaid);
        }

        // ---- the kinds ---------------------------------------------------------------------------------------------

        [TestMethod]
        public void Defense_hook_grants_PrizeRolls_per_winner()
        {
            var instance = NewInstance("defense", new DefenseEncounterType(), out var run);
            var view = new ACE.Server.WorldEvents.Hold.ThreadDefenseHoldView(ACE.Server.WorldEvents.Hold.ThreadDefenseHoldView.BuildTuning(240, 45));
            instance.State = new DefenseEncounterType.DefenseState(new ThreadEncounterPlaceRequest(run, null, instance, null), new DefenseConfig { PrizeRolls = 2 }, view, null);

            var savedMembers = DefenseEncounterType.MembersInside;
            var savedGrant = DefenseEncounterType.GrantPrize;
            var grants = new List<string>();

            try
            {
                DefenseEncounterType.MembersInside = _ => new List<Player> { null, null, null };
                DefenseEncounterType.GrantPrize = (r, p, kind) => { grants.Add(kind); return true; };

                DefenseEncounterType.OnDefenseSucceeded(instance, DefenseOutcome.Success);

                Assert.AreEqual(6, grants.Count);
                Assert.IsTrue(grants.All(k => k == "defense"));

                grants.Clear();
                instance.State = new DefenseEncounterType.DefenseState(new ThreadEncounterPlaceRequest(run, null, instance, null), new DefenseConfig(), view, null);
                DefenseEncounterType.OnDefenseSucceeded(instance, DefenseOutcome.Success);
                Assert.AreEqual(3, grants.Count, "the default is one per winner");
            }
            finally
            {
                DefenseEncounterType.MembersInside = savedMembers;
                DefenseEncounterType.GrantPrize = savedGrant;
            }
        }

        [TestMethod]
        public void Jump_hook_grants_PrizeRolls_per_finisher()
        {
            var instance = NewInstance("jump", new JumpEncounterType(), out var run);
            instance.State = new JumpState(null, new JumpConfig { PrizeRolls = 2 });

            var saved = JumpEncounterType.GrantPrize;
            var grants = new List<string>();

            try
            {
                JumpEncounterType.GrantPrize = (r, p, kind) => { grants.Add(kind); return true; };

                Assert.AreEqual(2, JumpEncounterType.PayFinisher(instance, null));
                CollectionAssert.AreEqual(new[] { "jump", "jump" }, grants);

                grants.Clear();
                instance.State = new JumpState(null, new JumpConfig());
                Assert.AreEqual(1, JumpEncounterType.PayFinisher(instance, null));
                Assert.AreEqual(1, grants.Count);

                // The hook itself still grants nothing for a null player.
                grants.Clear();
                JumpEncounterType.OnCourseCompleted(instance, null);
                Assert.AreEqual(0, grants.Count);
            }
            finally
            {
                JumpEncounterType.GrantPrize = saved;
            }
        }

        [TestMethod]
        public void Golem_hook_grants_PrizeRolls_per_winner()
        {
            var instance = NewInstance("golem", new GolemEncounterType(), out var run);
            var state = new GolemState(new ThreadEncounterPlaceRequest(run, null, instance, run.EncounterContext), new GolemConfig { PrizeRolls = 2 }, null);
            instance.State = state;

            var savedMembers = GolemEncounterType.MembersInside;
            var savedGrant = GolemEncounterType.GrantPrize;
            var grants = new List<string>();

            try
            {
                GolemEncounterType.MembersInside = _ => new List<Player> { null, null };
                GolemEncounterType.GrantPrize = (r, p, kind) => { grants.Add(kind); return true; };

                Assert.AreEqual(4, GolemEncounterType.PayWinners(instance, state));
                Assert.AreEqual(4, grants.Count);

                grants.Clear();
                Assert.AreEqual(2, GolemEncounterType.PayWinners(instance, new GolemState(null, new GolemConfig(), null)));
            }
            finally
            {
                GolemEncounterType.MembersInside = savedMembers;
                GolemEncounterType.GrantPrize = savedGrant;
            }
        }

        [TestMethod]
        public void Gamble_hook_grants_PrizeRolls_per_winner_with_the_waves_cleared()
        {
            var instance = NewInstance("gamble", new GambleEncounterType(), out var run);
            var state = new GambleState(new ThreadEncounterPlaceRequest(run, null, instance, run.EncounterContext), new GambleConfig { PrizeRolls = 2 }, null);
            instance.State = state;

            var savedMembers = GambleEncounterType.MembersInside;
            var savedGrant = GambleEncounterType.GrantPrize;
            var grants = new List<int>();

            try
            {
                GambleEncounterType.MembersInside = _ => new List<Player> { null, null };
                GambleEncounterType.GrantPrize = (r, p, kind, waves) => { grants.Add(waves); return true; };

                GambleEncounterType.PayAndClose(instance, state, 3, "taken");

                CollectionAssert.AreEqual(new[] { 3, 3, 3, 3 }, grants);
            }
            finally
            {
                GambleEncounterType.MembersInside = savedMembers;
                GambleEncounterType.GrantPrize = savedGrant;
            }
        }

        // ---- the parsers -------------------------------------------------------------------------------------------

        [TestMethod]
        public void Every_kind_parser_reads_prizeRolls_and_refuses_a_bad_one()
        {
            var ok = Json("{\"prizeRolls\":2}");
            var bad = Json("{\"prizeRolls\":5}");

            Assert.AreEqual(2, DefenseEncounterType.ParseConfig(ok, null, out _).PrizeRolls);
            Assert.AreEqual(2, JumpEncounterType.ParseConfig(ok, out _).PrizeRolls);
            Assert.AreEqual(2, GolemEncounterType.ParseConfig(ok, null, out _).PrizeRolls);
            Assert.AreEqual(2, GambleEncounterType.ParseConfig(ok, out _).PrizeRolls);

            Assert.AreEqual(1, DefenseEncounterType.ParseConfig(Json("{}"), null, out _).PrizeRolls);
            Assert.AreEqual(1, JumpEncounterType.ParseConfig(Json("{}"), out _).PrizeRolls);
            Assert.AreEqual(1, GolemEncounterType.ParseConfig(Json("{}"), null, out _).PrizeRolls);
            Assert.AreEqual(1, GambleEncounterType.ParseConfig(Json("{}"), out _).PrizeRolls);

            Assert.IsNull(DefenseEncounterType.ParseConfig(bad, null, out var error));
            StringAssert.Contains(error, "prizeRolls");
            Assert.IsNull(JumpEncounterType.ParseConfig(bad, out error));
            StringAssert.Contains(error, "prizeRolls");
            Assert.IsNull(GolemEncounterType.ParseConfig(bad, null, out error));
            StringAssert.Contains(error, "prizeRolls");
            Assert.IsNull(GambleEncounterType.ParseConfig(bad, out error));
            StringAssert.Contains(error, "prizeRolls");
        }

        [TestMethod]
        public void An_unknown_key_still_refuses_a_gamble_row_but_prizeRolls_is_known()
        {
            Assert.IsNull(GambleEncounterType.ParseConfig(Json("{\"prizeRoll\":2}"), out var error));
            StringAssert.Contains(error, "prizeRoll");
            Assert.IsNotNull(GambleEncounterType.ParseConfig(Json("{\"prizeRolls\":2}"), out error), error);
        }
    }
}
