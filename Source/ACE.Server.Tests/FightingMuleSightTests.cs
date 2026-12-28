using System;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity.Enum;
using ACE.Server.Managers;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Fighting Mules, owner ruling 2026-12-18 item 7: a mule only picks, holds or chases a target it has line of sight to. The sight test is
    /// the <see cref="FightingMule.SightTest"/> seam (production: IsDirectVisible, the missile-path test monsters already use), so the
    /// rule is pinned here without a physics world. NOT covered: IsDirectVisible itself against real walls, which needs a live landblock.
    /// </summary>
    [TestClass]
    public class FightingMuleSightTests
    {
        private double savedRange;

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            FightingMuleTestKit.EnsureReady();
            DefaultPropertyManager.LoadDefaultProperties();
        }

        [TestInitialize]
        public void Setup()
        {
            savedRange = PropertyManager.GetDouble("mule_duel_range").Item;
            PropertyManager.ModifyDouble("mule_duel_range", 20.0);
            FightingMuleRegistry.ResetForTests();
            FightingMule.ResetSeams();
            DuelKit.UseFlatWorld();
        }

        [TestCleanup]
        public void Cleanup()
        {
            PropertyManager.ModifyDouble("mule_duel_range", savedRange);
            FightingMuleRegistry.ResetForTests();
            FightingMule.ResetSeams();
        }

        private static (FightingMule A, FightingMule B) Pair()
        {
            var a = DuelKit.Mule(FightingMuleTestKit.BarePlayer(9961, "Ann"), "10.0.0.1", 50f);
            var b = DuelKit.Mule(FightingMuleTestKit.BarePlayer(9962, "Bob"), "10.0.0.2", 55f);
            FightingMuleRegistry.Add(a);
            FightingMuleRegistry.Add(b);
            return (a, b);
        }

        [TestMethod]
        public void The_bulk_target_filter_never_asks_for_sight_and_the_pick_takes_the_nearest_monster_in_sight()
        {
            var mule = DuelKit.Mule(FightingMuleTestKit.BarePlayer(9963, "Cy"), "10.0.0.1");
            var near = DuelKit.Monster();
            var far = DuelKit.Monster();
            var asked = 0;
            FightingMule.SightTest = (m, c) => { asked++; return ReferenceEquals(c, far); };

            Assert.IsTrue(mule.AcceptsPetTarget(near, false), "the bulk filter (every visible monster, every pick) holds no physics test");
            Assert.IsTrue(mule.AcceptsPetTarget(far, false));
            Assert.AreEqual(0, asked, "perf regression 2026-12-18: the filter ran one ray per visible monster per pick");

            var distances = new System.Collections.Generic.Dictionary<Creature, float> { [near] = 4f, [far] = 9f };
            var picked = mule.PickInSight(new System.Collections.Generic.List<Creature> { far, near }, c => distances[c], 100f, 0.0);

            Assert.AreSame(far, picked, "the nearer monster is behind a wall: the pick takes the one in sight");
            Assert.AreEqual(2, asked, "nearest first, stopping at the first clear one");

            FightingMule.SightTest = (m, c) => true;
            Assert.AreSame(near, mule.PickInSight(new System.Collections.Generic.List<Creature> { far, near }, c => distances[c], 100f, 5.0), "CONTROL: both in sight, the nearer wins");
            Assert.IsNull(mule.PickInSight(new System.Collections.Generic.List<Creature> { far, near }, c => distances[c], 2f, 10.0), "range is still the pick's own rule");
        }

        private static System.Collections.Generic.List<Creature> Crowd(int count, out System.Collections.Generic.Dictionary<Creature, float> distances)
        {
            var list = new System.Collections.Generic.List<Creature>();
            distances = new System.Collections.Generic.Dictionary<Creature, float>();

            for (var i = 0; i < count; i++)
            {
                var monster = DuelKit.Monster();
                list.Add(monster);
                distances[monster] = 1f + i;
            }

            return list;
        }

        [TestMethod]
        public void A_pick_among_fifty_blocked_monsters_makes_at_most_the_cap_of_sight_tests_and_the_next_pick_tests_others_first()
        {
            var mule = DuelKit.Mule(FightingMuleTestKit.BarePlayer(9985, "Eve"), "10.0.0.1");
            var crowd = Crowd(50, out var distances);
            var tested = new System.Collections.Generic.List<Creature>();
            var clear = new System.Collections.Generic.HashSet<Creature>();
            FightingMule.SightTest = (m, c) => { tested.Add(c); return clear.Contains(c); };

            foreach (var monster in crowd)
                Assert.IsTrue(mule.AcceptsPetTarget(monster, false));
            Assert.AreEqual(0, tested.Count, "the bulk filter over fifty visible monsters makes no ray at all");

            Assert.IsNull(mule.PickInSight(crowd, c => distances[c], 1000f, 0.0), "all fifty are blocked");
            Assert.AreEqual(ACE.Server.ClassAbilities.HuntersEchoMath.MaxSightTestsPerPick, tested.Count, "the whole pick costs the Echo's cap, not one ray per candidate");
            CollectionAssert.AreEqual(crowd.GetRange(0, tested.Count), tested, "the nearest ones are the ones tested");

            var firstSet = new System.Collections.Generic.List<Creature>(tested);
            tested.Clear();

            Assert.IsNull(mule.PickInSight(crowd, c => distances[c], 1000f, 0.6), "still blocked");
            Assert.AreEqual(ACE.Server.ClassAbilities.HuntersEchoMath.MaxSightTestsPerPick, tested.Count);
            CollectionAssert.AreEqual(crowd.GetRange(tested.Count, tested.Count), tested, "failure memory: the second pick walks past the six that just failed to the next six");

            // a clear monster deeper in the crowd is reached on a later pick, and the pick stops there
            clear.Add(crowd[14]);
            tested.Clear();
            Assert.AreSame(crowd[14], mule.PickInSight(crowd, c => distances[c], 1000f, 1.2));
            Assert.IsTrue(tested.Count <= ACE.Server.ClassAbilities.HuntersEchoMath.MaxSightTestsPerPick);
        }

        [TestMethod]
        public void A_mule_whose_monsters_are_all_out_of_sight_backs_off_after_an_empty_pick_instead_of_re_testing_every_tick()
        {
            var withGate = DuelKit.Mule(FightingMuleTestKit.BarePlayer(10040, "Jo"), "10.0.0.1");
            var withoutGate = DuelKit.Mule(FightingMuleTestKit.BarePlayer(10041, "Kim"), "10.0.0.2");
            var crowd = Crowd(50, out var distances);
            var rays = 0;
            FightingMule.SightTest = (m, c) => { rays++; return false; };

            var times = new[] { 0.0, 0.2, 0.4, 0.6, 0.8 };

            foreach (var t in times)
                Assert.IsNull(withGate.PickWithBackoff(crowd, c => distances[c], 1000f, t));
            var gated = rays;

            rays = 0;
            foreach (var t in times)
                Assert.IsNull(withoutGate.PickInSight(crowd, c => distances[c], 1000f, t));
            var ungated = rays;

            Assert.AreEqual(2 * ACE.Server.ClassAbilities.HuntersEchoMath.MaxSightTestsPerPick, gated,
                "picks at 0.0 and 0.6 s test; 0.2, 0.4 and 0.8 s are inside the 0.6 s backoff and make no ray");
            Assert.IsTrue(gated < ungated, $"CONTROL: without the gate the same five picks cost {ungated} rays");
        }

        [TestMethod]
        public void A_pick_that_finds_a_target_clears_the_backoff_and_a_backed_off_mule_picks_again_once_it_passes()
        {
            var mule = DuelKit.Mule(FightingMuleTestKit.BarePlayer(10042, "Lee"), "10.0.0.1");
            var crowd = Crowd(3, out var distances);
            var clear = false;
            FightingMule.SightTest = (m, c) => clear;

            Assert.IsNull(mule.PickWithBackoff(crowd, c => distances[c], 1000f, 0.0), "nothing in sight: backoff starts");
            clear = true;
            Assert.IsNull(mule.PickWithBackoff(crowd, c => distances[c], 1000f, 0.3), "still inside the backoff, even though a monster is now clear");
            Assert.AreSame(crowd[0], mule.PickWithBackoff(crowd, c => distances[c], 1000f, 0.7), "backoff passed: every candidate failed recently, so pass 2 re-tests them nearest first");
            Assert.IsNotNull(mule.PickWithBackoff(crowd, c => distances[c], 1000f, 0.71), "a found target clears the backoff");
        }

        [TestMethod]
        public void The_duel_scans_sight_cap_counts_only_sight_tests_not_the_cheap_unreachable_check()
        {
            var seeker = DuelKit.Mule(FightingMuleTestKit.BarePlayer(10050, "Max"), "10.0.0.1", 50f);
            FightingMuleRegistry.Add(seeker);
            var others = new System.Collections.Generic.List<FightingMule>();

            for (var i = 0; i < 12; i++)
            {
                var other = DuelKit.Mule(FightingMuleTestKit.BarePlayer((uint)(10051 + i), "N" + i), "10.0.3." + i, 51f + i * 0.5f);
                FightingMuleRegistry.Add(other);
                others.Add(other);
            }

            var sightCalls = 0;
            var ignored = new System.Collections.Generic.HashSet<FightingMule>(others.GetRange(0, 9));

            var found = FightingMuleRegistry.NearestHostile(seeker, 20.0, o => ignored.Contains(o), o => { sightCalls++; return true; }, 6);

            Assert.IsNull(found, "the three that reach the sight test (which answers true = refused) are all blocked");
            Assert.AreEqual(3, sightCalls, "nine unreachable mules did not use up the cap of six");

            sightCalls = 0;
            found = FightingMuleRegistry.NearestHostile(seeker, 20.0, o => ignored.Contains(o), o => { sightCalls++; return !ReferenceEquals(o, others[10]); }, 6);
            Assert.AreSame(others[10], found, "CONTROL: past nine ignored mules the sight test still finds the next clear one");
            Assert.AreEqual(2, sightCalls);
        }

        [TestMethod]
        public void A_duel_opponent_mule_far_down_the_caster_list_is_kept_when_the_sight_tests_run_out()
        {
            var mule = DuelKit.Mule(FightingMuleTestKit.BarePlayer(10070, "Ned"), "10.0.0.1");
            var crowd = Crowd(10, out _);
            var rival = DuelKit.Mule(FightingMuleTestKit.BarePlayer(10071, "Oz"), "10.0.0.2", 60f);
            var enemies = new System.Collections.Generic.List<Creature>(crowd) { rival };
            var distances = new System.Collections.Generic.List<float>();
            for (var i = 0; i < enemies.Count; i++)
                distances.Add(1f + i);

            FightingMule.SightTest = (m, c) => false;
            mule.KeepSightedEnemies(enemies, distances, 0.0);

            CollectionAssert.AreEqual(new Creature[] { rival }, enemies, "ten blocked monsters used the six tests, and the rival behind them is still kept");
            CollectionAssert.AreEqual(new[] { 11f }, distances);
        }

        [TestMethod]
        public void The_caster_enemy_list_is_cut_to_what_the_mule_sees_with_the_same_cap_and_mules_pass_through()
        {
            var mule = DuelKit.Mule(FightingMuleTestKit.BarePlayer(9986, "Fay"), "10.0.0.1");
            var crowd = Crowd(50, out _);
            var enemies = new System.Collections.Generic.List<Creature>(crowd);
            var distances = new System.Collections.Generic.List<float>();
            for (var i = 0; i < crowd.Count; i++)
                distances.Add(1f + i);

            var tested = 0;
            var hidden = new System.Collections.Generic.HashSet<Creature> { crowd[0], crowd[2] };
            FightingMule.SightTest = (m, c) => { tested++; return !hidden.Contains(c); };

            mule.KeepSightedEnemies(enemies, distances, 0.0);

            Assert.AreEqual(ACE.Server.ClassAbilities.HuntersEchoMath.MaxSightTestsPerPick, tested, "six tests for fifty enemies");
            CollectionAssert.AreEqual(new[] { crowd[1], crowd[3], crowd[4], crowd[5] }, enemies, "the two unseen enemies never reach the brain, the untested rest wait for a later decision");
            CollectionAssert.AreEqual(new[] { 2f, 4f, 5f, 6f }, distances, "distances stay aligned");

            // a duel opponent was proven in sight by NearestDuelOpponent: it is kept and costs no test
            var rival = DuelKit.Mule(FightingMuleTestKit.BarePlayer(9987, "Gus"), "10.0.0.2", 55f);
            var list = new System.Collections.Generic.List<Creature> { rival, crowd[0] };
            var dist = new System.Collections.Generic.List<float> { 5f, 6f };
            tested = 0;
            mule.KeepSightedEnemies(list, dist, 10.0);
            CollectionAssert.AreEqual(new Creature[] { rival }, list);
            Assert.AreEqual(1, tested, "only the monster was tested");
        }

        [TestMethod]
        public void A_duel_scan_among_many_hostile_mules_in_range_makes_at_most_the_cap_of_sight_tests()
        {
            var seeker = DuelKit.Mule(FightingMuleTestKit.BarePlayer(9990, "Hal"), "10.0.0.1", 50f);
            FightingMuleRegistry.Add(seeker);
            var others = new System.Collections.Generic.List<FightingMule>();

            for (var i = 0; i < 30; i++)
            {
                var other = DuelKit.Mule(FightingMuleTestKit.BarePlayer((uint)(9991 + i), "M" + i), "10.0.1." + i, 51f + i * 0.5f);
                FightingMuleRegistry.Add(other);
                others.Add(other);
            }

            var tested = new System.Collections.Generic.List<Creature>();
            FightingMule.SightTest = (m, c) => { tested.Add(c); return false; };

            Assert.IsNull(seeker.NearestDuelOpponent(), "every rival is behind a wall");
            Assert.AreEqual(ACE.Server.ClassAbilities.HuntersEchoMath.MaxSightTestsPerPick, tested.Count, "thirty hostile mules in range, six rays");
            CollectionAssert.AreEqual(others.GetRange(0, tested.Count), tested, "nearest first");

            // CONTROL: the nearest in sight wins and the scan stops there
            // (a fresh seeker: the first one's 0.5 s sight cache still holds its answers)
            var seeker2 = DuelKit.Mule(FightingMuleTestKit.BarePlayer(10030, "Ivy"), "10.0.2.1", 50.1f);
            FightingMuleRegistry.Add(seeker2);
            var winner = others[1];
            FightingMule.SightTest = (m, c) => ReferenceEquals(c, winner);
            Assert.AreSame(winner, seeker2.NearestDuelOpponent(), "CONTROL: the nearest rival in sight is found");
        }

        [TestMethod]
        public void The_sight_rule_is_the_mules_alone()
        {
            // a plain combat pet never asks the mule seam: the seam is never reached for it
            var owner = FightingMuleTestKit.BarePlayer(9964, "Di");
            var pet = FightingMuleTestKit.PetOf(owner);
            var monster = DuelKit.Monster();
            var asked = 0;
            FightingMule.SightTest = (m, c) => { asked++; return false; };

            pet.P_PetOwner = owner;
            Assert.IsTrue(pet.AcceptsPetTarget(monster, false), "a plain pet picks a monster the mule seam would refuse");
            Assert.AreEqual(0, asked);
        }

        [TestMethod]
        public void A_held_target_that_loses_sight_is_dropped_only_after_the_grace_and_regaining_sight_resets_it()
        {
            var mule = DuelKit.Mule(FightingMuleTestKit.BarePlayer(9965, "Ed"), "10.0.0.1");
            var monster = DuelKit.Monster();
            var seen = true;
            FightingMule.SightTest = (m, c) => seen;

            Assert.IsTrue(mule.HoldsSight(monster, 0.0), "in sight");

            seen = false;
            Assert.IsTrue(mule.HoldsSight(monster, 1.0), "just lost (the 0.5 s cache has expired): the grace starts");
            Assert.IsTrue(mule.HoldsSight(monster, 2.0), "1.0 s lost: inside the 1.5 s grace");
            Assert.IsFalse(mule.HoldsSight(monster, 2.6), "1.6 s lost: dropped");

            seen = true;
            Assert.IsTrue(mule.HoldsSight(monster, 3.2), "back in sight");

            seen = false;
            Assert.IsTrue(mule.HoldsSight(monster, 4.0), "a new loss starts a NEW grace, not the old one");
            Assert.IsFalse(mule.HoldsSight(monster, 5.6));
        }

        [TestMethod]
        public void A_sight_answer_is_reused_inside_the_cache_window_and_asked_again_after_it()
        {
            var mule = DuelKit.Mule(FightingMuleTestKit.BarePlayer(9966, "Flo"), "10.0.0.1");
            var monster = DuelKit.Monster();
            var asked = 0;
            FightingMule.SightTest = (m, c) => { asked++; return true; };

            mule.CanSee(monster, 0.0);
            mule.CanSee(monster, 0.4);
            Assert.AreEqual(1, asked, "one physics test serves the 0.5 s window");

            mule.CanSee(monster, 0.6);
            Assert.AreEqual(2, asked);
        }

        [TestMethod]
        public void A_hostile_mule_in_sight_is_acquired_and_held()
        {
            var (a, b) = Pair();
            FightingMule.SightTest = (m, c) => true;

            Assert.AreSame(b, a.NearestDuelOpponent());
            a.AttackTarget = b;
            Assert.IsTrue(a.DuelTargetValid(b));
            Assert.IsFalse(a.DropStaleDuelTarget());
        }

        [TestMethod]
        public void A_hostile_mule_out_of_sight_is_not_acquired_and_a_held_one_is_dropped_after_the_grace()
        {
            var (a, b) = Pair();
            FightingMule.SightTest = (m, c) => false;

            Assert.IsNull(a.NearestDuelOpponent(), "TryPreemptForDuel and FindNextTarget both ask this");
            Assert.IsNull(a.DuelOpponentsForCaster(new System.Collections.Generic.List<Creature>()).Find(c => ReferenceEquals(c, b)), "and the caster brain never weighs it");

            // held target: valid inside the grace, dropped after it (explicit clock; the production clock is not involved)
            a.AttackTarget = b;
            Assert.IsTrue(a.HoldsSight(b, 100.0));
            Assert.IsTrue(a.HoldsSight(b, 101.0));
            Assert.IsFalse(a.HoldsSight(b, 101.6));
        }

        [TestMethod]
        public void The_sight_rule_is_wired_into_every_pick_hold_and_cast_path_of_the_mule()
        {
            var source = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/FightingMule.cs");

            var refuses = PooledLootSourceText.ExpressionBody(source, "protected override bool RefusesPetTarget(Creature creature)");
            StringAssert.Contains(refuses, "RefusesMuleHit(this, creature)");
            Assert.IsFalse(refuses.Contains("Sight") || refuses.Contains("CanSee"), "the bulk filter runs for every visible monster on every pick: no physics test in it");

            var pick = PooledLootSourceText.ExpressionBody(source, "protected override Creature PickNearestMonster(List<Creature> candidates)");
            StringAssert.Contains(pick, "PickWithBackoff(", "the monster pick");
            var backoff = PooledLootSourceText.MethodBody(source, "internal Creature PickWithBackoff(");
            Assert.IsTrue(backoff.IndexOf("ShouldPick(false, now)", StringComparison.Ordinal) >= 0
                && backoff.IndexOf("ShouldPick(false, now)", StringComparison.Ordinal) < backoff.IndexOf("PickInSight(", StringComparison.Ordinal),
                "the empty-pick backoff gate runs BEFORE any sight test");
            StringAssert.Contains(backoff, "OnPicked(picked != null, now)", "and the outcome is recorded");
            var inSight = PooledLootSourceText.ExpressionBody(source, "internal Creature PickInSight(");
            StringAssert.Contains(inSight, "HuntersEchoMath.SelectTarget<Creature>(");
            StringAssert.Contains(inSight, "HuntersEchoMath.MaxSightTestsPerPick", "capped like the Echo");
            StringAssert.Contains(inSight, "SightRecentlyFailed(", "with the Echo's failure memory");

            var assist = PooledLootSourceText.ExpressionBody(source, "protected override bool AssistTargetInSight(Creature candidate)");
            StringAssert.Contains(assist, "SeesForPick(candidate");

            var caster = PooledLootSourceText.MethodBody(source, "protected override void LimitCasterEnemiesBySight(");
            StringAssert.Contains(caster, "KeepSightedEnemies(", "the caster brain's enemies");

            var duel = PooledLootSourceText.ExpressionBody(source, "internal FightingMule NearestDuelOpponent()");
            StringAssert.Contains(duel, "HuntersEchoMath.MaxSightTestsPerPick", "the duel scan is capped");

            var pet = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/CombatPet.cs");
            StringAssert.Contains(PooledLootSourceText.MethodBody(pet, "private bool IsValidAssistTarget("), "AssistTargetInSight(candidate)");
            StringAssert.Contains(PooledLootSourceText.MethodBody(pet, "public override bool FindNextTarget()"), "PickNearestMonster(");
            var casterSource = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/CombatPet_Caster.cs");
            StringAssert.Contains(PooledLootSourceText.MethodBody(casterSource, "internal void CollectCasterEnemies("), "LimitCasterEnemiesBySight(enemies, distances)");

            // multishot extras: the shared GetMultiShotTargets already runs IsDirectVisible from the shooter on every extra target that clears
            // the cone and proximity filters, so the mule needs no sight test of its own in AcceptsMultiShotExtraTarget
            var missile = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Creature_Missile.cs");
            StringAssert.Contains(PooledLootSourceText.MethodBody(missile, "public List<Creature> GetMultiShotTargets("), "IsDirectVisible(creature)");

            var holds = PooledLootSourceText.ExpressionBody(source, "protected override bool HoldsVisibleTarget(Creature current)");
            StringAssert.Contains(holds, "HoldsSight(current", "a held monster target");

            var nearest = PooledLootSourceText.ExpressionBody(source, "internal FightingMule NearestDuelOpponent()");
            StringAssert.Contains(nearest, "CanSee(other", "a duel opponent is acquired only in sight");

            var valid = PooledLootSourceText.ExpressionBody(source, "internal bool DuelTargetValid(FightingMule other)");
            StringAssert.Contains(valid, "HoldsSight(other", "a held duel opponent");
            Assert.IsTrue(valid.IndexOf("AreHostile", StringComparison.Ordinal) < valid.IndexOf("HoldsSight(other", StringComparison.Ordinal),
                "SharesTickGroup (inside AreHostile) passes BEFORE anything of the other mule is read for sight");

            var registry = PooledLootSourceText.Read("Source/ACE.Server/Entity/AccountVault/FightingMuleRegistry.cs");
            var nearestHostile = PooledLootSourceText.MethodBody(registry, "internal static FightingMule NearestHostile(");
            StringAssert.Contains(nearestHostile, "maxSightCalls");
            var hostile = nearestHostile.IndexOf("AreHostile(seeker, other)", StringComparison.Ordinal);
            var range = nearestHostile.IndexOf("distance > range", StringComparison.Ordinal);
            var skip = nearestHostile.IndexOf("sightSkip(other)", StringComparison.Ordinal);
            Assert.IsTrue(hostile >= 0 && hostile < range && range < skip,
                "the tick-group check runs first, the range check next, and the sight skip (a physics test) last");
        }

        [TestMethod]
        public void A_hostile_mule_out_of_duel_range_is_never_sight_checked()
        {
            var a = DuelKit.Mule(FightingMuleTestKit.BarePlayer(9981, "Ann"), "10.0.0.1", 50f);
            var near = DuelKit.Mule(FightingMuleTestKit.BarePlayer(9982, "Bob"), "10.0.0.2", 55f);
            var far = DuelKit.Mule(FightingMuleTestKit.BarePlayer(9983, "Cat"), "10.0.0.3", 90f);
            FightingMuleRegistry.Add(a);
            FightingMuleRegistry.Add(near);
            FightingMuleRegistry.Add(far);

            var asked = new System.Collections.Generic.List<FightingMule>();
            FightingMule.SightTest = (m, c) => { asked.Add((FightingMule)c); return true; };

            Assert.AreSame(near, a.NearestDuelOpponent());
            CollectionAssert.DoesNotContain(asked, far, "40 m away with a 20 m duel range: rejected on distance, no physics test spent on it");
            Assert.AreEqual(1, asked.Count);
        }

        [TestMethod]
        public void A_hundred_targets_are_each_sight_tested_once_inside_the_cache_window_and_a_held_grace_survives_the_swarm()
        {
            var mule = DuelKit.Mule(FightingMuleTestKit.BarePlayer(9984, "Dee"), "10.0.0.1");
            var targets = new System.Collections.Generic.List<Creature>();
            for (var i = 0; i < 100; i++)
                targets.Add(DuelKit.Monster());

            var asked = 0;
            var seen = true;
            FightingMule.SightTest = (m, c) => { asked++; return seen; };

            foreach (var t in targets)
                mule.CanSee(t, 0.0);
            foreach (var t in targets)
                mule.CanSee(t, 0.3);

            Assert.AreEqual(100, asked, "one test per target for the whole 0.5 s window, however many targets there are (the old code cleared the cache at 64)");

            // a held target's grace is not reset by a swarm of other targets being asked about
            seen = false;
            foreach (var t in targets)
                Assert.IsTrue(mule.HoldsSight(t, 1.0), "lost at t=1.0: every grace starts");
            Assert.IsFalse(mule.HoldsSight(targets[0], 2.6), "still counted from t=1.0: the 100 marks did not clear the first one's (the old code cleared the map at 64)");
        }

        [TestMethod]
        public void A_target_in_contact_range_counts_as_seen_without_a_ray()
        {
            Assert.IsTrue(FightingMule.SeenByContact(0.0), "pressed against the target");
            Assert.IsTrue(FightingMule.SeenByContact(0.99));
            Assert.IsFalse(FightingMule.SeenByContact(1.0), "a metre of clear gap is a ray's job");
            Assert.IsFalse(FightingMule.SeenByContact(6.0));

            // the production seam goes through the archetype-aware rule, in which the contact check precedes the ray
            var source = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/FightingMule.cs");
            var test = PooledLootSourceText.MethodBody(source, "private static bool DefaultSightTest(FightingMule mule, Creature target)");
            StringAssert.Contains(test, "SeenByContactOrRay(mule.Archetype");
            var rule = PooledLootSourceText.ExpressionBody(source, "internal static bool SeenByContactOrRay(");
            Assert.IsTrue(rule.IndexOf("SeenByContact(", StringComparison.Ordinal) < rule.IndexOf("ray()", StringComparison.Ordinal));
        }

        [TestMethod]
        public void Only_a_melee_mule_skips_the_ray_in_contact_range_a_missile_or_caster_mule_always_uses_it()
        {
            var rayAsked = 0;
            var rayResult = false;
            Func<bool> ray = () => { rayAsked++; return rayResult; };

            // melee, in contact: seen, no ray spent; melee out of contact: the ray decides
            Assert.IsTrue(FightingMule.SeenByContactOrRay(ACE.Server.Entity.AccountVault.MuleArchetype.Melee, () => 0.2, ray));
            Assert.AreEqual(0, rayAsked);
            Assert.IsFalse(FightingMule.SeenByContactOrRay(ACE.Server.Entity.AccountVault.MuleArchetype.Melee, () => 5.0, ray), "out of contact the ray's answer stands");
            Assert.AreEqual(1, rayAsked);

            // missile and caster, 0.2 m from the target (a thin wall between): the ray says no, so they do not see it
            foreach (var archetype in new[] { ACE.Server.Entity.AccountVault.MuleArchetype.Missile, ACE.Server.Entity.AccountVault.MuleArchetype.Caster })
            {
                rayAsked = 0;
                var gapAsked = 0;
                Assert.IsFalse(FightingMule.SeenByContactOrRay(archetype, () => { gapAsked++; return 0.2; }, ray), archetype + " in contact range does not bypass the ray");
                Assert.AreEqual(1, rayAsked, archetype.ToString());
                Assert.AreEqual(0, gapAsked, "and the gap is not even measured");

                rayResult = true;
                Assert.IsTrue(FightingMule.SeenByContactOrRay(archetype, () => 0.2, ray), "CONTROL: a clear ray is seen");
                rayResult = false;
            }

            // an archetype-less mule (cannot fight) is not melee either
            Assert.IsFalse(FightingMule.SeenByContactOrRay(null, () => 0.2, ray));
        }
    }
}
