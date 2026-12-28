using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

using ACE.Server.ThreadDungeons;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.ThreadDungeons.ThreadBoonTestFixtures;
using static ACE.Server.Tests.ThreadDungeons.ThreadEncounterTestFixtures;

namespace ACE.Server.Tests.ThreadDungeons
{
    /// <summary>
    /// Encounter Lures Task 9: the Shrine's per-row blessing cap ("boonCap", honoured by TryUseShrine through rowCap so
    /// the run-wide cap does not squash it) and its ambush-clear prize ("prizeRolls", default 0). The harness cannot build
    /// a Player, so winners are lists of nulls. Reads no PropertyManager key (the run cap is stamped on the run directly).
    /// </summary>
    [TestClass]
    public class ShrineTautTests
    {
        private const string TautConfig = "{\"boonCap\":1.5,\"prizeRolls\":1,\"boons\":[{\"kind\":\"damage\",\"magnitude\":1.5}]}";
        private const string PlainConfig = "{\"boons\":[{\"kind\":\"damage\",\"magnitude\":1.5}]}";

        private static JsonElement Json(string text)
        {
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.Clone();
        }

        private static ShrineConfig Parse(string text, double runCap)
        {
            var config = ShrineEncounterType.ParseConfig(Json(text), runCap, new List<string>(), out var error);
            Assert.IsNotNull(config, error);
            return config;
        }

        private static ThreadEncounterInstance NewInstance(ThreadDungeonRun run, ShrineConfig config, out ShrineEncounterType.ShrineState state)
        {
            var def = Type("shrine", kind: ShrineEncounterType.KindName);
            var instance = run.NewEncounterInstance(new ThreadEncounterPick(1, def, Candidate(Point(DungeonCell(), 0, 0)), 7), new ShrineEncounterType());
            state = new ShrineEncounterType.ShrineState(new ThreadEncounterPlaceRequest(run, null, instance, null), config);
            instance.State = state;
            return instance;
        }

        [TestMethod]
        public void A_taut_shrine_blessing_reaches_the_ledger_at_1_5_while_a_plain_one_stays_1_25()
        {
            using var scope = new Releaser();

            var taut = scope.Track(Run());
            taut.ShrineBoonCap = 1.25;
            var tautConfig = Parse(TautConfig, taut.ShrineBoonCap);
            Assert.AreEqual(1.5, tautConfig.BoonCap.Value, 1e-12);
            Assert.AreEqual(1, tautConfig.PrizeRolls);

            var tautState = new ShrineEncounterType.ShrineState(null, tautConfig);
            Assert.AreEqual(ShrineUseOutcome.Granted, ShrineEncounterType.Activate(taut, tautState, true, new[] { Owner }, out _, out var tautMagnitude));
            Assert.AreEqual(1.5, tautMagnitude, 1e-9);
            Assert.AreEqual(1.5, taut.BoonsHeldBy(Owner).Single().Magnitude, 1e-9);

            var plain = scope.Track(Run());
            plain.ShrineBoonCap = 1.25;
            var plainConfig = Parse(PlainConfig, plain.ShrineBoonCap);
            Assert.IsNull(plainConfig.BoonCap);
            Assert.AreEqual(0, plainConfig.PrizeRolls, "a plain shrine pays nothing by default");

            var plainState = new ShrineEncounterType.ShrineState(null, plainConfig);
            Assert.AreEqual(ShrineUseOutcome.Granted, ShrineEncounterType.Activate(plain, plainState, true, new[] { Owner }, out _, out _));
            Assert.AreEqual(1.25, plain.BoonsHeldBy(Owner).Single().Magnitude, 1e-9);

            // The row cap is clamped to the same 1.0-2.0 band as the run's.
            Assert.AreEqual(2.0, Parse("{\"boonCap\":3.0}", 1.25).BoonCap.Value, 1e-12);
            Assert.IsNull(ShrineEncounterType.ParseConfig(Json("{\"boonCap\":\"1.5\"}"), 1.25, new List<string>(), out var error));
            StringAssert.Contains(error, "config.boonCap");

            // A row cap that clamps to 1.0 or below could grant nothing: refused.
            foreach (var low in new[] { "1.0", "0.5", "-3" })
            {
                Assert.IsNull(ShrineEncounterType.ParseConfig(Json("{\"boonCap\":" + low + "}"), 1.25, new List<string>(), out error), low);
                Assert.AreEqual("config.boonCap must be above 1.0", error, low);
            }
        }

        [TestMethod]
        public void A_silent_use_of_a_prize_shrine_pays_its_ambush_prize_once_and_a_plain_one_pays_nothing()
        {
            var savedMembers = ShrineEncounterType.MembersInside;
            var savedGrant = ShrineEncounterType.GrantPrize;
            var grants = new List<string>();
            using var scope = new Releaser();

            try
            {
                ShrineEncounterType.MembersInside = _ => new List<Player> { null, null };
                ShrineEncounterType.GrantPrize = (r, p, kind) => { grants.Add(kind); return true; };

                var tautConfig = Parse("{\"boonCap\":1.5,\"prizeRolls\":2,\"boons\":[{\"kind\":\"damage\",\"magnitude\":1.5}]}", 1.25);
                var run = scope.Track(Run());
                Assert.AreEqual(ShrineUseOutcome.Granted, Use(run, Only(ThreadBoonKind.Damage), new[] { Owner }).Outcome, "the run already holds damage");

                var instance = NewInstance(run, tautConfig, out var state);
                Assert.AreEqual(ShrineUseOutcome.Silent, ShrineEncounterType.Activate(run, state, true, new[] { Owner }, out _, out _));

                // What OnUse's Silent case does (pinned below).
                Assert.AreEqual(4, ShrineEncounterType.FinishGuardians(instance, state), "2 rolls x 2 members inside");
                Assert.AreEqual(4, grants.Count);

                Assert.AreEqual(ShrineUseOutcome.Spent, ShrineEncounterType.Activate(run, state, true, new[] { Owner }, out _, out _));
                Assert.AreEqual(0, ShrineEncounterType.FinishGuardians(instance, state), "a second use pays nothing");
                Assert.AreEqual(4, grants.Count);

                // A plain shrine's Silent use pays nothing.
                var plainRun = scope.Track(Run());
                Use(plainRun, Only(ThreadBoonKind.Damage), new[] { Owner });
                var plain = NewInstance(plainRun, Parse(PlainConfig, 1.25), out var plainState);
                Assert.AreEqual(ShrineUseOutcome.Silent, ShrineEncounterType.Activate(plainRun, plainState, true, new[] { Owner }, out _, out _));
                Assert.AreEqual(0, ShrineEncounterType.FinishGuardians(plain, plainState));
                Assert.AreEqual(4, grants.Count);

                // Production: the Silent case of OnUse finishes the (empty) wake.
                var src = PooledLootSourceText.Read("Source/ACE.Server/ThreadDungeons/ShrineEncounterType.cs");
                var use = PooledLootSourceText.MethodBody(src, "public void OnUse(ThreadEncounterInstance instance, WorldObject used, Player player)");
                var silent = use.IndexOf("case ShrineUseOutcome.Silent:", StringComparison.Ordinal);
                var granted = use.IndexOf("case ShrineUseOutcome.Granted:", StringComparison.Ordinal);
                var finish = use.IndexOf("FinishGuardians(instance, state);", silent, StringComparison.Ordinal);
                Assert.IsTrue(silent >= 0 && finish > silent && finish < granted, "FinishGuardians inside the Silent case");
            }
            finally
            {
                ShrineEncounterType.MembersInside = savedMembers;
                ShrineEncounterType.GrantPrize = savedGrant;
            }
        }

        [TestMethod]
        public void The_global_floor_still_refuses_a_taut_shrine()
        {
            var saved = ShrineEncounterType.CreateObject;
            var created = 0;

            try
            {
                ShrineEncounterType.CreateObject = wcid => { created++; return null; };

                var run = DungeonRun(new[] { Point(DungeonCell(), 0, 0) }, max: 1);
                run.ShrineBoonCap = 1.0;

                var def = Type("shrine_taut", kind: ShrineEncounterType.KindName);
                def.Config = Json(TautConfig);
                var instance = run.NewEncounterInstance(new ThreadEncounterPick(1, def, Candidate(Point(DungeonCell(), 0, 0)), 7), new ShrineEncounterType());

                Assert.IsFalse(new ShrineEncounterType().Place(new ThreadEncounterPlaceRequest(run, null, instance, null), out var failure));
                StringAssert.Contains(failure, "no blessing above 1.0 to grant");
                Assert.AreEqual(0, created, "refused before the factory");
            }
            finally
            {
                ShrineEncounterType.CreateObject = saved;
            }

            // And the ledger agrees: under the floor a row cap is ignored, nothing above 1.0 is given.
            using var scope = new Releaser();
            var capped = scope.Track(Run());
            capped.ShrineBoonCap = 1.0;

            var outcome = capped.TryUseShrine(new ShrineLatch(), true, new[] { Owner }, Only(ThreadBoonKind.Damage, 1.5), () => 0.0, out _, out _, rowCap: 1.5);
            Assert.AreEqual(ShrineUseOutcome.Silent, outcome);
            Assert.AreEqual(0, capped.GrantedBoonKinds.Count);
        }

        [TestMethod]
        public void The_last_guardian_death_pays_prizeRolls_once_and_a_plain_shrine_pays_nothing()
        {
            var savedMembers = ShrineEncounterType.MembersInside;
            var savedGrant = ShrineEncounterType.GrantPrize;
            var grants = new List<string>();

            try
            {
                ShrineEncounterType.MembersInside = _ => new List<Player> { null, null };
                ShrineEncounterType.GrantPrize = (r, p, kind) => { grants.Add(kind); return true; };

                var run = Run();
                var instance = NewInstance(run, Parse(TautConfig, 1.25), out var state);
                var type = (ShrineEncounterType)instance.Type;

                var a = RunCreature(run);
                var b = RunCreature(run);
                var stranger = RunCreature(run);
                state.AddGuardian(a.Guid.Full);
                state.AddGuardian(b.Guid.Full);

                Assert.AreEqual(0, ShrineEncounterType.FinishGuardians(instance, state), "two guardians stand: nothing yet");

                type.OnTrackedCreatureDied(instance, stranger);
                Assert.AreEqual(0, grants.Count, "a creature that is not a woken guardian pays nothing");

                type.OnTrackedCreatureDied(instance, a);
                Assert.AreEqual(0, grants.Count, "one guardian still stands");

                type.OnTrackedCreatureDied(instance, b);
                Assert.AreEqual(2, grants.Count, "1 roll x 2 members inside");
                Assert.IsTrue(grants.All(k => k == ShrineEncounterType.KindName));

                type.OnTrackedCreatureDied(instance, b);
                Assert.AreEqual(2, grants.Count, "a repeated death pays nothing more");
                Assert.IsTrue(run.EncounterOutcomes.Any(l => l.Contains("ambush cleared")), string.Join("\n", run.EncounterOutcomes));

                // OnGuardianDied is true exactly once.
                var once = new ShrineEncounterType.ShrineState(null, new ShrineConfig());
                once.AddGuardian(7u);
                once.AddGuardian(8u);
                Assert.IsFalse(once.SealGuardians());
                Assert.IsFalse(ShrineEncounterType.OnGuardianDied(once, 7u));
                Assert.IsTrue(ShrineEncounterType.OnGuardianDied(once, 8u));
                Assert.IsFalse(ShrineEncounterType.OnGuardianDied(once, 8u));
                Assert.IsFalse(ShrineEncounterType.OnGuardianDied(once, 9u));

                // A plain shrine (prizeRolls absent = 0) pays nothing when its ambush is cleared.
                grants.Clear();
                var plainRun = Run();
                var plainInstance = NewInstance(plainRun, Parse(PlainConfig, 1.25), out var plainState);
                var c = RunCreature(plainRun);
                plainState.AddGuardian(c.Guid.Full);
                ShrineEncounterType.FinishGuardians(plainInstance, plainState);
                ((ShrineEncounterType)plainInstance.Type).OnTrackedCreatureDied(plainInstance, c);
                Assert.AreEqual(0, grants.Count);
            }
            finally
            {
                ShrineEncounterType.MembersInside = savedMembers;
                ShrineEncounterType.GrantPrize = savedGrant;
            }
        }

        [TestMethod]
        public void A_shrine_that_woke_no_guardian_pays_its_ambush_prize_at_once()
        {
            var savedMembers = ShrineEncounterType.MembersInside;
            var savedGrant = ShrineEncounterType.GrantPrize;
            var grants = new List<string>();

            try
            {
                ShrineEncounterType.MembersInside = _ => new List<Player> { null, null, null };
                ShrineEncounterType.GrantPrize = (r, p, kind) => { grants.Add(kind); return true; };

                var run = Run();
                var instance = NewInstance(run, Parse(TautConfig, 1.25), out var state);

                Assert.AreEqual(3, ShrineEncounterType.FinishGuardians(instance, state), "1 roll x 3 members inside, at once");
                Assert.AreEqual(0, ShrineEncounterType.FinishGuardians(instance, state), "once");
                Assert.AreEqual(3, grants.Count);

                // A plain shrine that woke nobody pays nothing either.
                var plain = NewInstance(Run(), Parse(PlainConfig, 1.25), out var plainState);
                Assert.AreEqual(0, ShrineEncounterType.FinishGuardians(plain, plainState));
                Assert.AreEqual(3, grants.Count);

                // Production seals the wake after every guardian attempt, inside SpawnGuardians.
                var src = PooledLootSourceText.Read("Source/ACE.Server/ThreadDungeons/ShrineEncounterType.cs");
                var spawn = PooledLootSourceText.MethodBody(src, "private static void SpawnGuardians(ThreadEncounterInstance instance, ShrineState state)");
                var loop = spawn.IndexOf("if (TrySpawnGuardian(request, state, entry))", StringComparison.Ordinal);
                var catchAt = spawn.IndexOf("catch (Exception ex)", StringComparison.Ordinal);
                var finish = spawn.IndexOf("FinishGuardians(instance, state);", StringComparison.Ordinal);
                Assert.IsTrue(loop >= 0 && catchAt > loop && finish > catchAt, "FinishGuardians runs after the spawn loop and after its catch");
                Assert.AreEqual(finish, spawn.LastIndexOf("FinishGuardians(instance, state);", StringComparison.Ordinal), "once");
            }
            finally
            {
                ShrineEncounterType.MembersInside = savedMembers;
                ShrineEncounterType.GrantPrize = savedGrant;
            }
        }
    }
}
