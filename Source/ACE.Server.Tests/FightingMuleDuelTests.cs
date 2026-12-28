using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity;
using ACE.Server.Entity.AccountVault;
using ACE.Server.Managers;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>Fixtures for the duel and damage-gate classes: mules of chosen accounts and addresses, built the way production builds one.</summary>
    internal static class DuelKit
    {
        internal const uint Lugian = 1003151;

        private static uint nextGuid = 0x7E300000;

        /// <summary>A mule of <paramref name="owner"/> standing at (x, 50) in the test landblock, alive, with the given address key.</summary>
        internal static FightingMule Mule(Player owner, string ipKey, float x = 50f, MuleArchetype? archetype = MuleArchetype.Melee, uint form = Lugian, uint instance = 0)
        {
            FightingMule.EnterWorldSeam = m => false;

            // the owner's household key, as FightingMule stamps it at spawn (IpLimitManager.HouseholdKey); null = never hostile
            FightingMule.HouseholdKeyOf = o => ipKey;

            var shaped = FightingMuleWeenie.Shape(FightingMuleTestKit.MuleBase(), null, archetype, null, null, Array.Empty<int>());
            var mule = new FightingMule(shaped, new ObjectGuid(nextGuid++));
            mule.InitAsCombatMule(owner, archetype, form, 1);

            mule.Location = new Position(0x00900001, x, 50f, 0f, 0f, 0f, 0f, 1f, instance);
            mule.Health.Current = mule.Health.MaxValue;
            return mule;
        }

        /// <summary>A plain monster with a health bar.</summary>
        internal static Creature Monster(string name = "Drudge")
        {
            var weenie = new Weenie
            {
                WeenieClassId = 996900 + nextGuid % 1000,
                WeenieType = WeenieType.Creature,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, name } },
                PropertiesBool = new Dictionary<PropertyBool, bool> { { PropertyBool.Attackable, true } },
                PropertiesAttribute2nd = new Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd>
                {
                    [PropertyAttribute2nd.MaxHealth] = new PropertiesAttribute2nd { InitLevel = 1000 },
                },
            };

            var creature = new Creature(weenie, new ObjectGuid(nextGuid++));
            creature.Health.Current = creature.Health.MaxValue;
            creature.Location = new Position(0x00900001, 52f, 50f, 0f, 0f, 0f, 0f, 1f, 0);
            return creature;
        }

        /// <summary>Distances the registry measures: the two mules' x gap, so no physics world is needed.</summary>
        internal static void UseFlatWorld()
        {
            FightingMuleRegistry.SharesTickGroup = (a, b) => true;
            FightingMuleRegistry.DistanceBetween = (a, b) => Math.Abs(a.Location.PositionX - b.Location.PositionX);
        }
    }

    /// <summary>
    /// Fighting Mules, Task 8: mule-vs-mule duels. Who is an enemy (FightingMuleRegistry.AreHostile), what a mule fights first
    /// (MuleTargetPriority), how a duel target is held and dropped, how a duel kill is counted and paid, and that two mules killing each
    /// other settle once each.
    ///
    /// Seeds mule_duel_range and restores it. The world is a flat test world: the tick-group and distance seams stand in for a landblock.
    /// </summary>
    [TestClass]
    public class FightingMuleDuelTests
    {
        private double savedRange;
        private long savedCooldown;
        private double savedXpMultiplier;
        private readonly object sync = new object();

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

            // These tests are about WHO is paid and how a kill settles, not about the pair cooldown (FightingMuleDuelCooldownTests): the
            // simultaneous mutual kill is one UNORDERED pair, so with the cooldown on exactly one of its two payouts would be withheld.
            savedCooldown = PropertyManager.GetLong("mule_duel_pair_cooldown_minutes").Item;
            PropertyManager.ModifyLong("mule_duel_pair_cooldown_minutes", 0);

            // These tests pin the raw duel award, so they run at 1x; the 5x default is pinned in MuleXpMultiplierTests.
            savedXpMultiplier = PropertyManager.GetDouble(MuleXpRate.Key, MuleXpRate.DefaultMultiplier).Item;
            PropertyManager.ModifyDouble(MuleXpRate.Key, 1.0);

            FightingMuleRegistry.ResetForTests();
            FightingMule.ResetSeams();
            Creature.ResetMuleXpSeams();
            // these tests are about XP and duel kills: mule kill Marks and the /mk window notice are pinned in MuleKillMarksAndProtectionTests
            Creature.MuleKillMarksPayout = owner => { };
            Creature.MuleKillProtectionNotice = (owner, text) => { };
            DuelKit.UseFlatWorld();
        }

        [TestCleanup]
        public void Cleanup()
        {
            PropertyManager.ModifyDouble("mule_duel_range", savedRange);
            PropertyManager.ModifyLong("mule_duel_pair_cooldown_minutes", savedCooldown);
            PropertyManager.ModifyDouble(MuleXpRate.Key, savedXpMultiplier);

            FightingMuleRegistry.ResetForTests();
            FightingMule.ResetSeams();
            Creature.ResetMuleXpSeams();
            MuleLevelStore.ResetForTests();
        }

        private static (FightingMule A, FightingMule B) Pair(uint accountA = 9801, string ipA = "10.0.0.1", uint accountB = 9802, string ipB = "10.0.0.2")
        {
            var a = DuelKit.Mule(FightingMuleTestKit.BarePlayer(accountA, "Ann"), ipA, 50f);
            var b = DuelKit.Mule(FightingMuleTestKit.BarePlayer(accountB, "Bob"), ipB, 55f);
            return (a, b);
        }

        // ---- who is an enemy ---------------------------------------------------------------------------------------------------

        [TestMethod]
        public void Different_account_and_ip_hostile()
        {
            var (a, b) = Pair();

            Assert.IsTrue(FightingMuleRegistry.AreHostile(a, b));
            Assert.IsTrue(FightingMuleRegistry.AreHostile(b, a), "symmetric");
        }

        [TestMethod]
        public void Same_account_not_hostile()
        {
            var (a, b) = Pair(accountA: 9801, accountB: 9801);

            Assert.IsFalse(FightingMuleRegistry.AreHostile(a, b), "two mules of one account (one on each of its characters) never fight");
        }

        [TestMethod]
        public void Same_ip_not_hostile()
        {
            var (a, b) = Pair(ipA: "10.0.0.1", ipB: "10.0.0.1");

            Assert.IsFalse(FightingMuleRegistry.AreHostile(a, b), "different accounts behind one address are one household");
        }

        [TestMethod]
        public void Null_ip_not_hostile()
        {
            Assert.IsFalse(FightingMuleRegistry.AreHostile(Pair(ipA: null).A, Pair(ipA: null).B));

            var (a, b) = Pair(ipB: null);
            Assert.IsFalse(FightingMuleRegistry.AreHostile(a, b), "a mule with no address never fights");
            Assert.IsFalse(FightingMuleRegistry.AreHostile(b, a));

            var (c, d) = Pair(ipA: null, ipB: null);
            Assert.IsFalse(FightingMuleRegistry.AreHostile(c, d), "two nulls are not 'different'");
        }

        [TestMethod]
        public void Passive_mule_never_hostile()
        {
            var a = DuelKit.Mule(FightingMuleTestKit.BarePlayer(9801, "Ann"), "10.0.0.1", 50f, archetype: null);
            var b = DuelKit.Mule(FightingMuleTestKit.BarePlayer(9802, "Bob"), "10.0.0.2", 55f);

            Assert.IsFalse(a.CanFight);
            Assert.IsFalse(FightingMuleRegistry.AreHostile(a, b), "a form that cannot fight is no duel target");
            Assert.IsFalse(FightingMuleRegistry.AreHostile(b, a), "and it fights nobody");
        }

        [TestMethod]
        public void Unknown_account_dead_and_other_instance_or_thread_are_not_hostile()
        {
            var (a, b) = Pair();
            Assert.IsTrue(FightingMuleRegistry.AreHostile(a, b), "positive control");

            var (c, d) = Pair(accountA: 0);
            Assert.IsFalse(FightingMuleRegistry.AreHostile(c, d), "an account of 0 is unknown, not 'different'");

            var (e, f) = Pair();
            f.Health.Current = 0;
            Assert.IsFalse(FightingMuleRegistry.AreHostile(e, f), "a dead mule is nobody's enemy");
            Assert.IsFalse(FightingMuleRegistry.AreHostile(f, e));

            var (g, h) = Pair();
            h.Location = new Position(0x00900001, 55f, 50f, 0f, 0f, 0f, 0f, 1f, 7);
            Assert.IsFalse(FightingMuleRegistry.AreHostile(g, h), "another instance");

            var (i, j) = Pair();
            FightingMuleRegistry.SharesTickGroup = (x, y) => false;
            Assert.IsFalse(FightingMuleRegistry.AreHostile(i, j), "another landblock tick group: nothing of the other mule is read");
        }

        [TestMethod]
        public void The_real_tick_group_rule_refuses_a_mule_that_is_in_no_landblock()
        {
            FightingMuleRegistry.ResetSeams();

            var (a, b) = Pair();
            FightingMuleRegistry.ResetSeams();

            Assert.IsFalse(FightingMuleRegistry.AreHostile(a, b), "the production rule needs both mules in a landblock, and neither has one");
        }

        [TestMethod]
        public void A_mule_is_not_hostile_to_itself_or_null()
        {
            var (a, _) = Pair();

            Assert.IsFalse(FightingMuleRegistry.AreHostile(a, a));
            Assert.IsFalse(FightingMuleRegistry.AreHostile(a, null));
            Assert.IsFalse(FightingMuleRegistry.AreHostile(null, a));
        }

        // ---- finding the opponent ----------------------------------------------------------------------------------------------

        [TestMethod]
        public void Outside_duel_range_not_acquired()
        {
            var (a, b) = Pair();
            FightingMuleRegistry.Add(a);
            FightingMuleRegistry.Add(b);

            // 5 m apart: acquired (positive control)
            Assert.AreSame(b, a.NearestDuelOpponent());

            b.Location = new Position(0x00900001, 70.0f, 50f, 0f, 0f, 0f, 0f, 1f, 0);
            Assert.AreSame(b, a.NearestDuelOpponent(), "exactly mule_duel_range (20 m) is still inside");

            b.Location = new Position(0x00900001, 70.5f, 50f, 0f, 0f, 0f, 0f, 1f, 0);
            Assert.IsNull(a.NearestDuelOpponent(), "past mule_duel_range is not acquired");

            b.Location = new Position(0x00900001, 55f, 50f, 0f, 0f, 0f, 0f, 1f, 0);
            PropertyManager.ModifyDouble("mule_duel_range", 3.0);
            Assert.IsNull(a.NearestDuelOpponent(), "the range is read from the setting, not fixed at 20");
        }

        [TestMethod]
        public void The_nearest_of_several_hostile_mules_is_taken_and_friends_are_skipped()
        {
            var ann = FightingMuleTestKit.BarePlayer(9801, "Ann");
            var a = DuelKit.Mule(ann, "10.0.0.1", 50f);
            var far = DuelKit.Mule(FightingMuleTestKit.BarePlayer(9802, "Bob"), "10.0.0.2", 65f);
            var near = DuelKit.Mule(FightingMuleTestKit.BarePlayer(9803, "Cat"), "10.0.0.3", 54f);
            var sibling = DuelKit.Mule(FightingMuleTestKit.BarePlayer(9801, "Ann2"), "10.0.0.1", 51f);

            foreach (var m in new[] { a, far, near, sibling })
                FightingMuleRegistry.Add(m);

            Assert.AreSame(near, a.NearestDuelOpponent(), "the nearer enemy, never the same-account sibling that is nearer still");
        }

        [TestMethod]
        public void Hostile_mule_preempts_monster_target()
        {
            var monster = DuelKit.Monster();
            var (a, b) = Pair();

            // the pure rule
            Assert.AreSame(b, MuleTargetPriority.Decide(monster, b, () => throw new AssertFailedException("the monster pick must not even be asked")));
            Assert.AreSame(b, MuleTargetPriority.Decide(b, b, () => monster), "already fighting it: kept");
            Assert.AreSame(monster, MuleTargetPriority.Decide(null, null, () => monster), "no hostile mule: exactly the ordinary pick");
            Assert.IsNull(MuleTargetPriority.Decide(null, null, () => null));

            // once the swing ends, and never between two mules
            Assert.IsTrue(MuleTargetPriority.MayPreempt(true, false, false));
            Assert.IsFalse(MuleTargetPriority.MayPreempt(true, false, true), "not mid-swing");
            Assert.IsFalse(MuleTargetPriority.MayPreempt(true, true, false), "no swapping between duel targets");
            Assert.IsFalse(MuleTargetPriority.MayPreempt(false, false, false), "nobody to take");

            // the real FindNextTarget: a mule fighting a monster moves onto the hostile mule
            FightingMuleRegistry.Add(a);
            FightingMuleRegistry.Add(b);
            a.AttackTarget = monster;

            Assert.IsTrue(a.FindNextTarget());
            Assert.AreSame(b, a.AttackTarget, "the hostile mule outranks the monster");
        }

        [TestMethod]
        public void HandleFindTarget_preempts_a_monster_only_once_the_swing_has_ended()
        {
            var monster = DuelKit.Monster();
            var (a, b) = Pair();
            FightingMuleRegistry.Add(a);
            FightingMuleRegistry.Add(b);
            a.AttackTarget = monster;

            // mid-swing: the monster stays the target
            FightingMule.SwingPlaying = m => true;
            Assert.IsFalse(a.TryPreemptForDuel());
            Assert.AreSame(monster, a.AttackTarget, "a swing already playing is never cut off");

            // swing over: the hostile mule takes the target
            FightingMule.SwingPlaying = m => false;
            Assert.IsTrue(a.TryPreemptForDuel());
            Assert.AreSame(b, a.AttackTarget);

            // already dueling: no swap, even with the swing over
            Assert.IsFalse(a.TryPreemptForDuel());
            Assert.AreSame(b, a.AttackTarget);

            // nobody hostile in range: nothing to take
            var c = DuelKit.Mule(FightingMuleTestKit.BarePlayer(9811, "Cy"), "10.0.0.8", 50f);
            c.AttackTarget = monster;
            FightingMuleRegistry.Remove(a);
            FightingMuleRegistry.Remove(b);
            FightingMuleRegistry.Add(c);
            Assert.IsFalse(c.TryPreemptForDuel());
            Assert.AreSame(monster, c.AttackTarget);

            // and HandleFindTarget really runs it, ahead of the ordinary pick
            var body = ThreadDungeons.PooledLootSourceText.MethodBody(ThreadDungeons.PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/FightingMule.cs"), "public override void HandleFindTarget()");
            var drop = body.IndexOf("DropStaleDuelTarget();", StringComparison.Ordinal);
            var preempt = body.IndexOf("TryPreemptForDuel();", StringComparison.Ordinal);
            var basePick = body.IndexOf("base.HandleFindTarget();", StringComparison.Ordinal);
            Assert.IsTrue(drop >= 0 && preempt > drop && basePick > preempt, "drop the stale target, then preempt, then the base pick");
        }

        [TestMethod]
        public void A_caster_mule_keeps_its_duel_target_across_ticks_without_repicking_through_FindNextTarget()
        {
            // final review F7 (deferred Task 8 M5), on the merged tree: the caster brain is never-initiates by design, which would hold a
            // target only while it is "engaged with the owner's side" - a hostile mule is not, so a never-initiates caster would drop it and
            // re-pick through FindNextTarget every tick. The mule starts its own fights (InitAsCombatMule: MarkCasterPet(false)), so it holds it.
            var ann = FightingMuleTestKit.BarePlayer(9801, "Ann");
            var caster = DuelKit.Mule(ann, "10.0.0.1", 50f, MuleArchetype.Caster);
            var rival = DuelKit.Mule(FightingMuleTestKit.BarePlayer(9802, "Bob"), "10.0.0.2", 55f);
            FightingMuleRegistry.Add(caster);
            FightingMuleRegistry.Add(rival);
            FightingMule.SwingPlaying = m => false;

            Assert.IsTrue(caster.IsCasterPet);
            Assert.IsFalse(caster.NeverInitiates, "a caster mule starts its own fights");
            Assert.IsFalse(PetEngagement.IsFightingOwnersSide(rival, ann), "the rival is not engaged with the caster's owner side, so only the flag can hold it");
            Assert.IsTrue(PetEngagement.HoldsCurrentTarget(caster.NeverInitiates, rival, ann), "so the held-target test passes for the duel target");

            // CONTROL: an ordinary caster summon (never-initiates by design) would NOT hold the same target
            Assert.IsFalse(PetEngagement.HoldsCurrentTarget(true, rival, ann), "the control: a never-initiates caster drops a target not engaged with its owner");

            caster.AttackTarget = rival;

            for (var tick = 0; tick < 5; tick++)
            {
                caster.HandleFindTarget();
                Assert.AreSame(rival, caster.AttackTarget, $"tick {tick}: still on the rival");
            }
        }

        [TestMethod]
        public void A_duel_target_is_held_while_hostile_and_in_chase_range_and_by_nothing_else()
        {
            var (a, b) = Pair();
            a.AttackTarget = b;

            Assert.IsTrue(a.DuelTargetValid(b));
            Assert.IsFalse(a.DropStaleDuelTarget());
            Assert.AreSame(b, a.AttackTarget);
        }

        [TestMethod]
        public void Target_mule_destroyed_mid_duel_is_dropped()
        {
            var (a, b) = Pair();
            FightingMuleRegistry.Add(a);
            FightingMuleRegistry.Add(b);
            a.AttackTarget = b;
            Assert.IsFalse(a.DropStaleDuelTarget(), "positive control: still a valid target");

            // the target dies: it is dropped
            b.Health.Current = 0;
            Assert.IsTrue(a.DropStaleDuelTarget());
            Assert.IsNull(a.AttackTarget);

            // the target is destroyed (Destroy takes it off the list): dropped, and not offered again
            var (c, d) = Pair();
            FightingMuleRegistry.Add(c);
            FightingMuleRegistry.Add(d);
            c.AttackTarget = d;

            d.Destroy();

            CollectionAssert.DoesNotContain(FightingMuleRegistry.Snapshot(), d, "Destroy took the mule off the duel list");
            CollectionAssert.Contains(FightingMuleRegistry.Snapshot(), c, "and only that mule");
            Assert.IsTrue(c.DropStaleDuelTarget());
            Assert.IsNull(c.AttackTarget);
            Assert.IsNull(c.NearestDuelOpponent());

            // the target leaves the owner's side of the rule (an owner who switches accounts cannot, but a null address can)
            var (e, f) = Pair();
            e.AttackTarget = f;
            FightingMuleRegistry.SharesTickGroup = (x, y) => false;
            Assert.IsTrue(e.DropStaleDuelTarget(), "another tick group: no longer a target");
        }

        [TestMethod]
        public void A_duel_target_beyond_chase_range_is_dropped()
        {
            var (a, b) = Pair();
            a.AttackTarget = b;

            b.Location = new Position(0x00900001, 50f + Creature.MaxChaseRange + 1f, 50f, 0f, 0f, 0f, 0f, 1f, 0);

            Assert.IsTrue(a.DropStaleDuelTarget(), "Movement() abandons a chase at MaxChaseRange, so the target goes with it");
        }

        [TestMethod]
        public void Duel_opponent_test_for_the_caster_list_matches_the_registry_rule_only()
        {
            var (a, b) = Pair();
            var plain = FightingMuleTestKit.PetOf(FightingMuleTestKit.BarePlayer(9809, "Cy"));

            Assert.IsTrue(a.IsDuelOpponent(b));
            Assert.IsFalse(a.IsDuelOpponent(plain), "a plain pet is nobody's duel opponent");
            Assert.IsFalse(a.IsDuelOpponent(DuelKit.Monster()));
            Assert.IsFalse(plain.IsDuelOpponent(b), "and a plain pet has no duel opponents");

            FightingMuleRegistry.Add(a);
            FightingMuleRegistry.Add(b);
            var visible = new List<Creature> { DuelKit.Monster() };

            var withDuel = a.DuelOpponentsForCaster(visible);
            CollectionAssert.Contains(withDuel, b, "the caster brain weighs the hostile mule beside the monsters");
            Assert.AreEqual(2, withDuel.Count);
            Assert.AreEqual(1, visible.Count, "the visible list itself is not written");

            FightingMuleRegistry.Remove(b);
            Assert.AreSame(visible, a.DuelOpponentsForCaster(visible), "no hostile mule: the same list back");
        }

        // ---- the registry --------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void Registry_adds_once_and_removes_idempotently()
        {
            var (a, b) = Pair();

            FightingMuleRegistry.Add(a);
            FightingMuleRegistry.Add(a);
            FightingMuleRegistry.Add(null);
            Assert.AreEqual(1, FightingMuleRegistry.Count);

            FightingMuleRegistry.Remove(b);
            Assert.AreEqual(1, FightingMuleRegistry.Count, "removing an unlisted mule is a no-op");

            FightingMuleRegistry.Remove(a);
            FightingMuleRegistry.Remove(a);
            Assert.AreEqual(0, FightingMuleRegistry.Count);
        }

        [TestMethod]
        public void Registry_survives_concurrent_add_and_remove()
        {
            var owner = FightingMuleTestKit.BarePlayer(9801, "Ann");
            var mules = Enumerable.Range(0, 64).Select(i => DuelKit.Mule(owner, "10.0.0.1", 50f)).ToArray();

            Parallel.ForEach(mules, new ParallelOptions { MaxDegreeOfParallelism = 8 }, m => FightingMuleRegistry.Add(m));
            Assert.AreEqual(64, FightingMuleRegistry.Count, "no add was lost");

            Parallel.ForEach(mules.Take(32), new ParallelOptions { MaxDegreeOfParallelism = 8 }, m => { FightingMuleRegistry.Remove(m); FightingMuleRegistry.Remove(m); });

            var left = FightingMuleRegistry.Snapshot();
            Assert.AreEqual(32, left.Length);
            CollectionAssert.AreEquivalent(mules.Skip(32).ToArray(), left);
        }

        [TestMethod]
        public void Spawn_lists_the_mule_and_destroy_and_death_delist_it()
        {
            // production wiring pinned in source: Spawn adds, Destroy and OnMuleDied remove (both are idempotent)
            var spawn = ThreadDungeons.PooledLootSourceText.MethodBody(ThreadDungeons.PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/FightingMule.cs"), "internal static FightingMule Spawn(");
            StringAssert.Contains(spawn, "FightingMuleRegistry.Add(mule);");

            var died = ThreadDungeons.PooledLootSourceText.MethodBody(ThreadDungeons.PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/FightingMule.cs"), "internal void OnMuleDied()");
            StringAssert.Contains(died, "FightingMuleRegistry.Remove(this);");

            // and behaviourally for Destroy, on a mule that is listed
            var (a, _) = Pair();
            FightingMuleRegistry.Add(a);
            a.Destroy();
            Assert.AreEqual(0, FightingMuleRegistry.Count);

            var (c, _) = Pair();
            FightingMuleRegistry.Add(c);
            FightingMuleRegistry.ResetSeams();
            FightingMule.OnOwnerThread = (owner, action) => action();
            c.OnMuleDied();
            Assert.AreEqual(0, FightingMuleRegistry.Count, "a dead mule is off the list before it is destroyed");
        }

        // ---- the duel kill ---------------------------------------------------------------------------------------------------------

        private static List<(Player Owner, uint Form, long Xp, bool MonsterKill)> RecordXp(object gate)
        {
            var paid = new List<(Player, uint, long, bool)>();
            Creature.MuleXpPayout = (owner, form, xp, kill) => { lock (gate) paid.Add((owner, form, xp, kill)); };
            return paid;
        }

        private static List<(Player Owner, uint Form)> RecordDuelKills(object gate)
        {
            var kills = new List<(Player, uint)>();
            Creature.MuleDuelKillPayout = (owner, form) => { lock (gate) kills.Add((owner, form)); };
            return kills;
        }

        [TestMethod]
        public void Duel_kill_records_duel_kill_and_pays_xp()
        {
            var ann = FightingMuleTestKit.BarePlayer(9801, "Ann");
            var bob = FightingMuleTestKit.BarePlayer(9802, "Bob");
            var killer = DuelKit.Mule(ann, "10.0.0.1", 50f);
            var victim = DuelKit.Mule(bob, "10.0.0.2", 55f);

            // the victim is a level-5 mule: what its kill pays is its curve row's KillXp (FightingMule.ApplyLevel -> XpOverride)
            victim.ApplyLevel(5);
            var killXp = MuleLevelCurve.Row(MuleArchetype.Melee, 5).KillXp;
            Assert.IsTrue(killXp > 0, "the curve row pays something");
            Assert.AreEqual((int)killXp, victim.XpOverride);

            // the killer's mule did 80 percent of the damage and the killing blow; a monster did the rest
            var monster = DuelKit.Monster();
            var max = victim.Health.MaxValue;
            victim.DamageHistory.Add(monster, DamageType.Slash, (uint)(max * 0.2));
            victim.DamageHistory.Add(killer, DamageType.Slash, (uint)(max * 0.8));

            var gate = new object();
            var xp = RecordXp(gate);
            var kills = RecordDuelKills(gate);

            victim.OnDeath_GrantXP();

            Assert.AreEqual(1, xp.Count, "only the mule is paid: the monster is no one's owner");
            Assert.AreEqual(ann, xp[0].Owner);
            Assert.AreEqual(DuelKit.Lugian, xp[0].Form);
            Assert.AreEqual((long)Math.Round(killXp * Creature.KillSharePercent((uint)(max * 0.8), victim.DamageHistory.CreditedHealth)), xp[0].Xp, "the same damage-share rule");
            Assert.IsFalse(xp[0].MonsterKill, "killing a mule is never a monster kill");

            Assert.AreEqual(1, kills.Count, "one duel kill");
            Assert.AreEqual((ann, DuelKit.Lugian), kills[0]);
        }

        [TestMethod]
        public void Only_the_mule_that_landed_the_killing_blow_gets_the_duel_kill()
        {
            var ann = FightingMuleTestKit.BarePlayer(9801, "Ann");
            var cat = FightingMuleTestKit.BarePlayer(9803, "Cat");
            var bob = FightingMuleTestKit.BarePlayer(9802, "Bob");
            var annMule = DuelKit.Mule(ann, "10.0.0.1", 50f);
            var catMule = DuelKit.Mule(cat, "10.0.0.3", 51f);
            var victim = DuelKit.Mule(bob, "10.0.0.2", 55f);
            victim.ApplyLevel(3);

            var max = victim.Health.MaxValue;
            victim.DamageHistory.Add(annMule, DamageType.Slash, (uint)(max * 0.7));
            victim.DamageHistory.Add(catMule, DamageType.Slash, (uint)(max * 0.3));

            var gate = new object();
            var xp = RecordXp(gate);
            var kills = RecordDuelKills(gate);

            victim.OnDeath_GrantXP();

            Assert.AreEqual(2, xp.Count, "both are paid by damage share");
            Assert.IsTrue(xp.All(p => !p.MonsterKill));
            CollectionAssert.AreEqual(new[] { (cat, DuelKit.Lugian) }, kills, "the killing blow was Cat's mule's alone");
        }

        [TestMethod]
        public void A_mule_killed_by_a_monster_counts_no_duel_kill_and_a_monster_killed_by_a_mule_counts_no_duel_kill()
        {
            var ann = FightingMuleTestKit.BarePlayer(9801, "Ann");
            var bob = FightingMuleTestKit.BarePlayer(9802, "Bob");

            var victim = DuelKit.Mule(bob, "10.0.0.2", 55f);
            victim.ApplyLevel(3);
            victim.DamageHistory.Add(DuelKit.Monster(), DamageType.Slash, victim.Health.MaxValue);

            var gate = new object();
            var xp = RecordXp(gate);
            var kills = RecordDuelKills(gate);

            victim.OnDeath_GrantXP();
            Assert.AreEqual(0, kills.Count, "a monster killed it");

            var drudge = DuelKit.Monster();
            drudge.XpOverride = 500;
            drudge.DamageHistory.Add(DuelKit.Mule(ann, "10.0.0.1", 50f), DamageType.Slash, 1000);
            drudge.OnDeath_GrantXP();

            Assert.AreEqual(0, kills.Count, "a monster is a monster kill (Task 7), never a duel kill");
            Assert.AreEqual(1, xp.Count);
            Assert.IsTrue(xp[0].MonsterKill);
        }

        [TestMethod]
        public void RecordMuleKill_counts_a_duel_kill_in_the_level_store()
        {
            MuleLevelStore.ResetForTests();
            var oldLoad = MuleLevelStore.LoadSource;
            var oldSave = MuleLevelStore.SaveSource;
            var oldSchedule = MuleLevelStore.Schedule;
            var curve = new MuleLinearCurve();

            try
            {
                MuleLevelStore.LoadSource = account => (true, new List<ACE.Database.Models.Shard.AccountMuleLevel>());
                MuleLevelStore.SaveSource = row => true;
                MuleLevelStore.Schedule = work => work();

                var ann = FightingMuleTestKit.BarePlayer(9871, "Ann");

                ann.RecordMuleKill(DuelKit.Lugian, true);
                ann.RecordMuleKill(DuelKit.Lugian, true);
                ann.RecordMuleKill(DuelKit.Lugian, false);

                var snapshot = MuleLevelStore.Get(9871, DuelKit.Lugian);
                Assert.AreEqual(2u, snapshot.DuelKills);
                Assert.AreEqual(1u, snapshot.MonsterKills);
            }
            finally
            {
                MuleLevelStore.LoadSource = oldLoad;
                MuleLevelStore.SaveSource = oldSave;
                MuleLevelStore.Schedule = oldSchedule;
                curve.Dispose();
                MuleLevelStore.ResetForTests();
            }
        }

        [TestMethod]
        public void Simultaneous_mutual_kill_settles_each_once()
        {
            // 40 rounds in one test; the class is also run 20 times alone. Both victims die in the same instant, each settled on its own thread.
            for (var round = 0; round < 40; round++)
            {
                var ann = FightingMuleTestKit.BarePlayer((uint)(9901 + round * 2), "Ann");
                var bob = FightingMuleTestKit.BarePlayer((uint)(9902 + round * 2), "Bob");
                var annMule = DuelKit.Mule(ann, "10.0.0.1", 50f);
                var bobMule = DuelKit.Mule(bob, "10.0.0.2", 55f);

                annMule.ApplyLevel(2);
                bobMule.ApplyLevel(2);

                // each hit the other for its full health, so each is the other's killing blow
                annMule.DamageHistory.Add(bobMule, DamageType.Slash, annMule.Health.MaxValue);
                bobMule.DamageHistory.Add(annMule, DamageType.Slash, bobMule.Health.MaxValue);

                var gate = new object();
                var xp = RecordXp(gate);
                var kills = RecordDuelKills(gate);

                using var barrier = new Barrier(2);

                var errors = new List<Exception>();

                void Settle(FightingMule victim)
                {
                    try
                    {
                        // a timeout fails loudly instead of waiting forever when the pool never runs the other settlement
                        if (!barrier.SignalAndWait(TimeSpan.FromSeconds(10)))
                            throw new TimeoutException("the two settlements never met at the barrier");

                        victim.OnDeath_GrantXP();
                    }
                    catch (Exception ex)
                    {
                        lock (gate)
                            errors.Add(ex);
                    }
                }

                // two dedicated threads, so neither waits for a pool worker
                var settlers = new[] { annMule, bobMule }.Select(v => Task.Factory.StartNew(() => Settle(v), TaskCreationOptions.LongRunning)).ToArray();

                Assert.IsTrue(Task.WaitAll(settlers, TimeSpan.FromSeconds(30)), "both settlements finished");

                Assert.AreEqual(0, errors.Count, string.Join("; ", errors.Select(e => e.Message)));

                lock (gate)
                {
                    Assert.AreEqual(2, xp.Count, $"round {round}: each victim's killer is paid once");
                    Assert.AreEqual(1, xp.Count(p => p.Owner == ann), $"round {round}: Ann once");
                    Assert.AreEqual(1, xp.Count(p => p.Owner == bob), $"round {round}: Bob once");
                    Assert.IsTrue(xp.All(p => !p.MonsterKill));

                    Assert.AreEqual(2, kills.Count, $"round {round}: each duel kill once");
                    Assert.AreEqual(1, kills.Count(k => k.Owner == ann), $"round {round}: Ann's duel kill once");
                    Assert.AreEqual(1, kills.Count(k => k.Owner == bob), $"round {round}: Bob's duel kill once");
                }
            }
        }
    }
}
