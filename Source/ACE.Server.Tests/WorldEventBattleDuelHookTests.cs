using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Server.Physics;
using ACE.Server.Physics.Common;
using ACE.Server.WorldEvents;
using ACE.Server.WorldEvents.Battle;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// World Events Battle P2: the boss duel on live (never-evented) creatures with a dat-free PhysicsObj each, so the visible
    /// target list is real. The decisions are asserted on what the creature ends up targeting, and the four retarget sites are
    /// driven through their real methods (AlertMonster, MonsterOnAttackMonster, Player.OnAttackMonster) with an IDLE boss,
    /// the only state in which each site would otherwise retarget. Time is a hand-stepped fake clock (Begin's internal overload).
    /// No PropertyManager key is read.
    /// </summary>
    [TestClass]
    public class WorldEventBattleDuelHookTests
    {
        private const uint CellId = 0x00010064;
        private const uint Instance = 0x0001_0064;

        private sealed class FakeClock
        {
            public double Now = 5000.0;
            public double Read() => Now;
        }

        private static uint nextGuid = 0x7E3F0000;

        /// <summary>A monster-shaped creature of <paramref name="faction"/> with a physics body: a legal visible target for an opposing faction mob.</summary>
        private static Creature Mob(string name, FactionBits faction, float x = 50f)
        {
            var creature = HoldFixtures.MakeCreature(name);
            creature.IsMonster = true;

            if (faction != FactionBits.None)
                creature.Faction1Bits = faction;

            creature.Location = new ACE.Entity.Position(CellId, x, 50.0f, 0.0f, 0.0f, 0.0f, 0.0f, 1.0f, Instance);
            return WithPhysics(creature);
        }

        private static T WithPhysics<T>(T wo) where T : WorldObject
        {
            var physicsObj = new PhysicsObj
            {
                ID = wo.Guid.Full,
                Position = new ACE.Server.Physics.Common.Position(wo.Location),
                KnownInstance = Instance,
            };

            physicsObj.WeenieObj = new WeenieObject(wo);

            var prop = typeof(WorldObject).GetProperty("PhysicsObj");
            Assert.IsNotNull(prop, "WorldObject.PhysicsObj was not found by reflection - has it been renamed?");
            prop.SetValue(wo, physicsObj);
            return wo;
        }

        private static (Creature A, Creature B) Bosses()
            => (Mob("Battle Boss A", FactionBits.CelestialHand, 50f), Mob("Battle Boss B", FactionBits.EldrytchWeb, 60f));

        private static Creature Duelling(FakeClock clock, double seconds = 30.0)
            => Duelling(clock, seconds, out _);

        private static Creature Duelling(FakeClock clock, double seconds, out Creature rival)
        {
            var (a, b) = Bosses();
            Assert.IsTrue(WorldEventBattleDuel.Begin(a, b, seconds, clock.Read), "fixture: the duel begins");
            rival = b;
            return a;
        }

        /// <summary>A player-shaped attacker: another-faction creature, so the real site methods accept it as a source.</summary>
        private static Creature Attacker() => Mob("Hitter", FactionBits.None, 55f);

        private static Player BarePlayer()
        {
            var player = (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player));

            SetField(player, "<Guid>k__BackingField", new ObjectGuid(nextGuid++));
            SetField(player, "<Biota>k__BackingField", new ACE.Entity.Models.Biota
            {
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Duel Hitter" } },
                PropertiesBool = new Dictionary<PropertyBool, bool> { { PropertyBool.Attackable, true } },
            });
            SetField(player, "BiotaDatabaseLock", new ReaderWriterLockSlim());
            return player;
        }

        private static void SetField(object target, string name, object value)
        {
            var field = typeof(WorldObject).GetField(name, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            Assert.IsNotNull(field, $"WorldObject.{name} was not found by reflection - has it been renamed?");
            field.SetValue(target, value);
        }

        // ---- Begin ----------------------------------------------------------------------------------------------------

        [TestMethod]
        public void Begin_TagsBoth_AndEachTargetsTheOther()
        {
            var clock = new FakeClock();
            var (a, b) = Bosses();

            Assert.IsTrue(WorldEventBattleDuel.Begin(a, b, 30.0, clock.Read));

            Assert.AreSame(b, a.WorldEventBattleDuel.Rival);
            Assert.AreSame(a, b.WorldEventBattleDuel.Rival);
            Assert.AreSame(b, a.AttackTarget, "A goes for B");
            Assert.AreSame(a, b.AttackTarget, "B goes for A");
            Assert.IsTrue(a.IsVisibleTarget(b), "the rival is on A's visible-target list (the monster tick drops a target that is not)");
            Assert.IsTrue(b.IsVisibleTarget(a));
            Assert.AreEqual(Creature.State.Awake, a.MonsterState, "woken");
            Assert.AreEqual(Creature.State.Awake, b.MonsterState);
        }

        [TestMethod]
        public void Begin_PublicOverload_UsesTheTimeSpanDuration()
        {
            var (a, b) = Bosses();

            Assert.IsTrue(WorldEventBattleDuel.Begin(a, b, TimeSpan.FromSeconds(30)));
            Assert.IsTrue(a.WorldEventBattleDuel.State.IsActive());
            Assert.IsTrue(a.WorldEventBattleDuel.State.EndsAt > ACE.Server.Entity.Timers.RunningTime + 29.0, "the real clock is the server's running time");
        }

        [TestMethod]
        public void Begin_RefusesBadInput_AndChangesNothing()
        {
            var clock = new FakeClock();
            var (a, b) = Bosses();

            Assert.IsFalse(WorldEventBattleDuel.Begin(null, b, 30.0, clock.Read));
            Assert.IsFalse(WorldEventBattleDuel.Begin(a, null, 30.0, clock.Read));
            Assert.IsFalse(WorldEventBattleDuel.Begin(a, a, 30.0, clock.Read), "a boss cannot duel itself");
            Assert.IsFalse(WorldEventBattleDuel.Begin(a, b, 0.0, clock.Read), "no window, no duel");
            Assert.IsFalse(WorldEventBattleDuel.Begin(a, b, double.NaN, clock.Read));
            Assert.IsNull(a.WorldEventBattleDuel);
            Assert.IsNull(b.WorldEventBattleDuel);
            Assert.IsNull(a.AttackTarget);

            Assert.IsTrue(WorldEventBattleDuel.Begin(a, b, 30.0, clock.Read), "positive control: the same pair begins with a window");
            Assert.IsFalse(WorldEventBattleDuel.Begin(a, Mob("C", FactionBits.RadiantBlood), 30.0, clock.Read), "a boss already duelling cannot be dragged into a second duel");
            Assert.AreSame(b, a.WorldEventBattleDuel.Rival, "the first duel is untouched");
        }

        [TestMethod]
        public void Begin_ClearsAStaleTaunt()
        {
            var clock = new FakeClock();
            var (a, b) = Bosses();
            a.TauntTarget = Attacker();

            Assert.IsTrue(WorldEventBattleDuel.Begin(a, b, 30.0, clock.Read));
            Assert.IsNull(a.TauntTarget);
        }

        [TestMethod]
        public void Begin_WithTheSameFaction_TagsButCannotTarget()
        {
            // The documented requirement: ObjectMaint admits a monster as a target of a monster only across factions.
            var clock = new FakeClock();
            var a = Mob("Same A", FactionBits.CelestialHand);
            var b = Mob("Same B", FactionBits.CelestialHand, 60f);

            Assert.IsTrue(WorldEventBattleDuel.Begin(a, b, 30.0, clock.Read));
            Assert.IsNull(a.AttackTarget, "the rival could not be taken as a visible target");
            Assert.IsFalse(WorldEventHooks.TrySelectBattleTarget(a), "so the hook falls through to normal targeting rather than lying");
        }

        // ---- the target hook ------------------------------------------------------------------------------------------

        [TestMethod]
        public void TrySelectBattleTarget_NoDuel_IsAFieldReadAndFalse()
        {
            var boss = Mob("Plain", FactionBits.CelestialHand);
            var other = Attacker();
            boss.AttackTarget = other;

            Assert.IsFalse(WorldEventHooks.TrySelectBattleTarget(boss));
            Assert.AreSame(other, boss.AttackTarget, "nothing was touched");
            Assert.IsFalse(WorldEventHooks.KeepsBattleDuelLock(boss, other));
            Assert.IsFalse(WorldEventHooks.RefusesBattleDuelTaunt(boss));
        }

        [TestMethod]
        public void TrySelectBattleTarget_PutsTheBossBackOnItsRival_OverAnyOtherTarget()
        {
            var clock = new FakeClock();
            var boss = Duelling(clock, 30.0, out var rival);
            var player = Attacker();
            boss.AttackTarget = player;

            Assert.IsTrue(WorldEventHooks.TrySelectBattleTarget(boss));
            Assert.AreSame(rival, boss.AttackTarget);
        }

        [TestMethod]
        public void TrySelectBattleTarget_BeatsALiveTaunt()
        {
            var clock = new FakeClock();
            var boss = Duelling(clock, 30.0, out var rival);
            var taunter = Attacker();

            // A taunt that took before the duel (or by any path around ApplyTaunt): the hook runs above the Taunt block.
            boss.TauntTarget = taunter;
            boss.TauntExpiry = ACE.Server.Entity.Timers.RunningTime + 60.0;
            boss.AttackTarget = taunter;

            Assert.IsTrue(WorldEventHooks.TrySelectBattleTarget(boss));
            Assert.AreSame(rival, boss.AttackTarget, "the taunter did not hold the boss");
        }

        [TestMethod]
        public void FindNextTarget_ARealRetarget_StaysOnTheRival_DespiteTauntAndAHitter()
        {
            // The real FindNextTarget, not just the hook: the live taunt and the player in range would both win in it were the
            // Battle hook below the Taunt block.
            var clock = new FakeClock();
            var boss = Duelling(clock, 30.0, out var rival);
            var taunter = Attacker();

            boss.PhysicsObj.ObjMaint.AddVisibleTargets(new[] { taunter.PhysicsObj });
            boss.TauntTarget = taunter;
            boss.TauntExpiry = ACE.Server.Entity.Timers.RunningTime + 60.0;
            boss.AttackTarget = taunter;

            Assert.IsTrue(boss.FindNextTarget());
            Assert.AreSame(rival, boss.AttackTarget);
            Assert.AreSame(taunter, boss.TauntTarget, "the taunt is left to run out, not consumed");
        }

        [TestMethod]
        public void TrySelectBattleTarget_PullsTheNextRetargetUpToTheWindowsEnd()
        {
            var clock = new FakeClock();
            var boss = Duelling(clock, 30.0);

            boss.NextFindTarget = clock.Now + 5.0e6;
            Assert.IsTrue(WorldEventHooks.TrySelectBattleTarget(boss));
            Assert.AreEqual(boss.WorldEventBattleDuel.State.EndsAt, boss.NextFindTarget, 1e-9, "the hook is reached exactly at expiry, with no timer");

            boss.NextFindTarget = clock.Now + 1.0;
            Assert.IsTrue(WorldEventHooks.TrySelectBattleTarget(boss));
            Assert.AreEqual(clock.Now + 1.0, boss.NextFindTarget, 1e-9, "an earlier retarget is left alone");
        }

        [TestMethod]
        public void Expiry_EndsTheDuel_ClearsTheTag_AndFallsThrough()
        {
            var clock = new FakeClock();
            var boss = Duelling(clock, 30.0);
            var duel = boss.WorldEventBattleDuel;

            clock.Now += 30.0;

            Assert.IsFalse(WorldEventHooks.TrySelectBattleTarget(boss), "normal targeting runs");
            Assert.IsNull(boss.WorldEventBattleDuel, "the tag is cleared");
            Assert.IsTrue(duel.State.Ended);
            Assert.AreEqual(0.0, boss.NextFindTarget, "an immediate retarget is due");
            Assert.IsFalse(WorldEventHooks.TrySelectBattleTarget(boss), "and it stays over");
        }

        [TestMethod]
        public void RivalDeath_EndsTheDuel_ForTheSurvivor_Immediately()
        {
            var clock = new FakeClock();
            var survivor = Duelling(clock, 30.0, out var rival);
            Assert.IsTrue(WorldEventHooks.TrySelectBattleTarget(survivor), "positive control: mid-duel, rival standing");

            clock.Now += 1.0;
            rival.Health.Current = 0;
            Assert.IsTrue(rival.IsDead, "fixture");

            Assert.IsFalse(WorldEventHooks.TrySelectBattleTarget(survivor));
            Assert.IsNull(survivor.WorldEventBattleDuel);
        }

        [TestMethod]
        public void RivalDeath_EndsItForTheSurvivor_ThroughTheLockToo()
        {
            var clock = new FakeClock();
            var survivor = Duelling(clock, 30.0, out var rival);
            rival.Health.Current = 0;

            Assert.IsFalse(WorldEventHooks.KeepsBattleDuelLock(survivor, Attacker()), "the caller's own retarget runs");
            Assert.IsNull(survivor.WorldEventBattleDuel);
        }

        [TestMethod]
        public void RivalLeavingTheWorld_CountsAsDead()
        {
            var clock = new FakeClock();
            var survivor = Duelling(clock, 30.0, out var rival);
            rival.Destroy();

            Assert.IsFalse(WorldEventHooks.TrySelectBattleTarget(survivor));
            Assert.IsNull(survivor.WorldEventBattleDuel);
        }

        // ---- the lock, through the four real sites ---------------------------------------------------------------------

        private static Creature IdleDuelBoss(FakeClock clock, out Creature rival)
        {
            var boss = Duelling(clock, 30.0, out rival);
            boss.MonsterState = Creature.State.Idle;
            boss.IsAwake = false;
            return boss;
        }

        [TestMethod]
        public void AlertMonster_DoesNotPullADuellingBossOffItsRival()
        {
            var clock = new FakeClock();
            var boss = IdleDuelBoss(clock, out var rival);
            var player = Attacker();

            player.AlertMonster(boss);

            Assert.AreSame(rival, boss.AttackTarget, "a walk-by does not take the boss");
        }

        [TestMethod]
        public void MonsterOnAttackMonster_DoesNotPullADuellingBossOffItsRival()
        {
            var clock = new FakeClock();
            var boss = IdleDuelBoss(clock, out var rival);
            var hitter = Attacker();

            hitter.MonsterOnAttackMonster(boss);

            Assert.AreSame(rival, boss.AttackTarget, "a pet or monster's hit does not retaliate-target the boss");
        }

        [TestMethod]
        public void PlayerOnAttackMonster_APlayersHitDuringTheDuel_LeavesTheTargetUnchanged()
        {
            var clock = new FakeClock();
            var boss = IdleDuelBoss(clock, out var rival);
            var player = BarePlayer();

            player.OnAttackMonster(boss);

            Assert.AreSame(rival, boss.AttackTarget, "the hit lands (it is recorded elsewhere) but the boss stays on its rival");
            Assert.AreEqual(Creature.State.Awake, boss.MonsterState, "and the hit still wakes it, onto the rival");
        }

        [TestMethod]
        public void TheSites_RetargetNormally_OnceTheDuelIsOver()
        {
            // Positive control for the three tests above: with no duel the same idle boss IS pulled onto the attacker, so those
            // tests discriminate (they fail when a site stops asking the lock).
            var (a, b) = Bosses();
            a.MonsterState = Creature.State.Idle;
            var hitter = Attacker();

            hitter.MonsterOnAttackMonster(a);

            Assert.AreSame(hitter, a.AttackTarget);
        }

        [TestMethod]
        public void AfterExpiry_AHitRetargetsTheBossNormally()
        {
            var clock = new FakeClock();
            var boss = IdleDuelBoss(clock, out _);
            var hitter = Attacker();

            clock.Now += 31.0;
            hitter.MonsterOnAttackMonster(boss);

            Assert.AreSame(hitter, boss.AttackTarget, "the duel is over: the hit pulls it as any hit does");
            Assert.IsNull(boss.WorldEventBattleDuel);
        }

        [TestMethod]
        public void TheLock_ReseatsTheRival_WhenSomethingMovedTheTarget()
        {
            var clock = new FakeClock();
            var boss = Duelling(clock, 30.0, out var rival);
            boss.AttackTarget = Attacker();

            Assert.IsTrue(WorldEventHooks.KeepsBattleDuelLock(boss, Attacker()));
            Assert.AreSame(rival, boss.AttackTarget);
        }

        // ---- taunt ----------------------------------------------------------------------------------------------------

        [TestMethod]
        public void ApplyTaunt_IsRefusedOnADuellingBoss_AndTakesOnceItIsOver()
        {
            var clock = new FakeClock();
            var boss = Duelling(clock, 30.0, out var rival);
            var taunter = Attacker();

            Assert.IsFalse(boss.ApplyTaunt(taunter, 10.0), "refused");
            Assert.IsNull(boss.TauntTarget, "nothing was written");
            Assert.AreSame(rival, boss.AttackTarget);

            Assert.IsTrue(Mob("Control", FactionBits.CelestialHand).ApplyTaunt(taunter, 10.0), "positive control: an ordinary creature is taunted");

            clock.Now += 31.0;
            Assert.IsFalse(WorldEventHooks.RefusesBattleDuelTaunt(boss), "an expired duel no longer refuses, even before the tag is swept");
            Assert.IsTrue(boss.ApplyTaunt(taunter, 10.0), "and the taunt takes after the duel");
        }

        // ---- damage is not blocked ---------------------------------------------------------------------------------------

        [TestMethod]
        public void ADamageHitDuringTheDuel_IsRecordedInTheDamageHistory_AndTheTargetStaysTheRival()
        {
            // The real damage path (Monster_Combat.TakeDamage -> DamageHistory.Add, which the reward credit reads), then the
            // real hit-site call a player's attack makes after it. The duel fixes WHO the boss targets, never what lands.
            var clock = new FakeClock();
            var boss = Duelling(clock, 30.0, out var rival);
            var hitter = Attacker();
            var before = boss.Health.Current;

            var dealt = boss.TakeDamage(hitter, DamageType.Slash, 100f);
            hitter.MonsterOnAttackMonster(boss);

            Assert.AreEqual(100u, dealt, "the hit landed");
            Assert.AreEqual(before - 100, boss.Health.Current, "and moved the health");
            Assert.IsTrue(boss.DamageHistory.HasDamager(hitter, nonZero: true), "the hitter's damage is recorded for the credit");
            Assert.AreEqual(100u, boss.DamageHistory.TotalDamage[hitter.Guid].TotalDamage);
            Assert.AreSame(rival, boss.AttackTarget, "and the boss is still on its rival");
            Assert.IsNotNull(boss.WorldEventBattleDuel, "the duel is still on");
        }

        // ---- R1 / C2: Begin seeds BOTH bosses in ONE world action -----------------------------------------------------------

        [TestMethod]
        public void Begin_OnPlacedBosses_SeedsBothInOneWorldAction_NotPerBossOnItsOwnLandblock()
        {
            var savedPlaced = WorldEventBattleDuel.IsPlaced;
            var savedRun = WorldEventBattleDuel.RunOnWorldThread;
            var queued = new List<Action>();

            try
            {
                WorldEventBattleDuel.IsPlaced = _ => true;
                WorldEventBattleDuel.RunOnWorldThread = queued.Add;

                var clock = new FakeClock();
                var (a, b) = Bosses();

                Assert.IsTrue(WorldEventBattleDuel.Begin(a, b, 30.0, clock.Read));

                Assert.AreSame(b, a.WorldEventBattleDuel.Rival, "the tags are written synchronously");
                Assert.AreSame(a, b.WorldEventBattleDuel.Rival);
                Assert.IsNull(a.AttackTarget, "targeting waits for the world action: nothing touched a visible-target table on the caller's thread");
                Assert.IsNull(b.AttackTarget);
                Assert.IsFalse(a.IsVisibleTarget(b));
                Assert.AreEqual(1, queued.Count, "ONE action for the pair, never one per boss");

                queued[0]();

                Assert.AreSame(b, a.AttackTarget, "running that one action seats A");
                Assert.AreSame(a, b.AttackTarget, "and B");
                Assert.AreEqual(Creature.State.Awake, a.MonsterState);
                Assert.AreEqual(Creature.State.Awake, b.MonsterState);
            }
            finally
            {
                WorldEventBattleDuel.IsPlaced = savedPlaced;
                WorldEventBattleDuel.RunOnWorldThread = savedRun;
            }
        }

        [TestMethod]
        public void Begin_WhenOneBossIsPlaced_StillUsesTheOneWorldAction()
        {
            var savedPlaced = WorldEventBattleDuel.IsPlaced;
            var savedRun = WorldEventBattleDuel.RunOnWorldThread;
            var queued = new List<Action>();

            try
            {
                var clock = new FakeClock();
                var (a, b) = Bosses();
                WorldEventBattleDuel.IsPlaced = boss => ReferenceEquals(boss, b);
                WorldEventBattleDuel.RunOnWorldThread = queued.Add;

                Assert.IsTrue(WorldEventBattleDuel.Begin(a, b, 30.0, clock.Read));
                Assert.AreEqual(1, queued.Count);
                Assert.IsNull(a.AttackTarget, "the unplaced boss is not seeded early either: its table is the rival's inverse write");
            }
            finally
            {
                WorldEventBattleDuel.IsPlaced = savedPlaced;
                WorldEventBattleDuel.RunOnWorldThread = savedRun;
            }
        }

        [TestMethod]
        public void TheQueuedSeeding_SkipsABossWhoseDuelEndedBeforeItRan()
        {
            var savedPlaced = WorldEventBattleDuel.IsPlaced;
            var savedRun = WorldEventBattleDuel.RunOnWorldThread;
            var queued = new List<Action>();

            try
            {
                WorldEventBattleDuel.IsPlaced = _ => true;
                WorldEventBattleDuel.RunOnWorldThread = queued.Add;

                var clock = new FakeClock();
                var (a, b) = Bosses();
                Assert.IsTrue(WorldEventBattleDuel.Begin(a, b, 30.0, clock.Read));

                clock.Now += 31.0;
                Assert.IsFalse(WorldEventHooks.KeepsBattleDuelLock(a, Attacker()), "fixture: A's duel ended while the action waited");

                queued[0]();

                Assert.IsNull(a.AttackTarget, "an ended duel is not resurrected by the late seeding");
                Assert.IsNull(b.AttackTarget, "nor B's: its window ran out unswept, and the late seeding ends it instead of seating it");
                Assert.IsNull(b.WorldEventBattleDuel, "the late seeding swept B's expired tag");
            }
            finally
            {
                WorldEventBattleDuel.IsPlaced = savedPlaced;
                WorldEventBattleDuel.RunOnWorldThread = savedRun;
            }
        }

        [TestMethod]
        public void RetargetAfterBattleDuel_IsSkippedForADeadOrDestroyedBoss()
        {
            // The probe: FindNextTarget re-arms NextFindTarget (SetNextTargetTime), so a boss that ran it no longer holds the 1e9
            // sentinel. A duelling boss returns at the Battle hook, so no PropertyManager read is reached.
            var clock = new FakeClock();
            var alive = Duelling(clock, 30.0, out var rivalOfAlive);
            alive.NextFindTarget = 1e9;
            alive.RetargetAfterBattleDuel();
            Assert.IsTrue(alive.NextFindTarget < 1e9, "positive control: a live placed boss ran FindNextTarget (SetNextTargetTime re-armed the timer)");

            var dead = Duelling(clock, 30.0);
            dead.Health.Current = 0;
            dead.NextFindTarget = 1e9;
            dead.RetargetAfterBattleDuel();
            Assert.AreEqual(1e9, dead.NextFindTarget, "a dead boss did not");

            var gone = Duelling(clock, 30.0);
            gone.Destroy();
            gone.NextFindTarget = 1e9;
            gone.RetargetAfterBattleDuel();
            Assert.AreEqual(1e9, gone.NextFindTarget, "nor a destroyed one");
        }

        // ---- log capture (F1) ---------------------------------------------------------------------------------------------

        private static List<string> WarningsDuring(Action body)
        {
            var repo = (log4net.Repository.Hierarchy.Hierarchy)log4net.LogManager.GetRepository(typeof(Creature).Assembly);
            var appender = new log4net.Appender.MemoryAppender();
            var savedLevel = repo.Root.Level;
            var savedConfigured = repo.Configured;

            repo.Root.AddAppender(appender);
            repo.Root.Level = log4net.Core.Level.All;
            repo.Configured = true;

            try
            {
                body();
                return appender.GetEvents().Where(e => e.Level >= log4net.Core.Level.Warn).Select(e => e.RenderedMessage).ToList();
            }
            finally
            {
                repo.Root.RemoveAppender(appender);
                repo.Root.Level = savedLevel;
                repo.Configured = savedConfigured;
            }
        }

        [TestMethod]
        public void SeedBattleDuel_WarnsAboutFactions_WhenTheDuelIsLiveAndTheRivalCannotBeTaken()
        {
            // Positive control for the F1 tests below: the warning is reachable, so its absence there means something.
            var clock = new FakeClock();
            var a = Mob("Same A", FactionBits.CelestialHand);
            var b = Mob("Same B", FactionBits.CelestialHand, 60f);

            var warnings = WarningsDuring(() => Assert.IsTrue(WorldEventBattleDuel.Begin(a, b, 30.0, clock.Read)));

            Assert.AreEqual(2, warnings.Count, "one per boss: " + string.Join(" | ", warnings));
            Assert.IsTrue(warnings.All(w => w.Contains("opposing factions")));
        }

        [TestMethod]
        public void SeedBattleDuel_IsSilent_WhenTheWindowRanOutBeforeTheSeedingRan()
        {
            var clock = new FakeClock();
            var (a, b) = Bosses();
            var tagA = new WorldEventBattleDuel(b, new WorldEventBattleDuelState(clock.Read, 30.0), new WorldEventBattleDuel.SeedGate());
            Assert.IsTrue(a.SetWorldEventBattleDuel(tagA));
            clock.Now += 31.0;

            var warnings = WarningsDuring(() => a.SeedBattleDuel(tagA));

            Assert.AreEqual(0, warnings.Count, string.Join(" | ", warnings));
            Assert.IsNull(a.WorldEventBattleDuel, "the failed pick swept the ended duel");
        }

        [TestMethod]
        public void SeedBattleDuel_IsSilent_WhenTheRivalDiedBeforeTheSeedingRan()
        {
            var clock = new FakeClock();
            var (a, b) = Bosses();
            var tagA = new WorldEventBattleDuel(b, new WorldEventBattleDuelState(clock.Read, 30.0), new WorldEventBattleDuel.SeedGate());
            Assert.IsTrue(a.SetWorldEventBattleDuel(tagA));
            b.Health.Current = 0;

            var warnings = WarningsDuring(() => a.SeedBattleDuel(tagA));

            Assert.AreEqual(0, warnings.Count, string.Join(" | ", warnings));
            Assert.IsNull(a.WorldEventBattleDuel);
        }

        // ---- F2: no cross-landblock write from a boss's own thread --------------------------------------------------------

        private static void WithSeams(Func<Creature, bool> placed, Func<Creature, Creature, bool> different, List<Action> queued, Action body)
        {
            var savedPlaced = WorldEventBattleDuel.IsPlaced;
            var savedRun = WorldEventBattleDuel.RunOnWorldThread;
            var savedDiff = WorldEventBattleDuel.OnDifferentLandblocks;

            try
            {
                WorldEventBattleDuel.IsPlaced = placed;
                WorldEventBattleDuel.RunOnWorldThread = queued.Add;
                WorldEventBattleDuel.OnDifferentLandblocks = different;
                body();
            }
            finally
            {
                WorldEventBattleDuel.IsPlaced = savedPlaced;
                WorldEventBattleDuel.RunOnWorldThread = savedRun;
                WorldEventBattleDuel.OnDifferentLandblocks = savedDiff;
            }
        }

        [TestMethod]
        public void CrossLandblockSelfHeal_QueuesTheWorldAction_InsteadOfWritingTheRivalsTable()
        {
            var queued = new List<Action>();

            WithSeams(_ => false, (_, __) => true, queued, () =>
            {
                var clock = new FakeClock();
                var (a, b) = Bosses();
                Assert.IsTrue(WorldEventBattleDuel.Begin(a, b, 30.0, clock.Read), "fixture: inline seeding seats both (nothing is placed)");
                Assert.IsTrue(a.IsVisibleTarget(b));

                // The entry is lost (any later loss of the rival from a boss's table): the boss's own thread must not re-add it.
                a.PhysicsObj.ObjMaint.RemoveObject(b.PhysicsObj);
                b.PhysicsObj.ObjMaint.RemoveObject(a.PhysicsObj);
                Assert.IsFalse(a.IsVisibleTarget(b), "fixture: the entry is gone");
                Assert.AreEqual(0, queued.Count);

                Assert.IsFalse(WorldEventHooks.TrySelectBattleTarget(a), "not seated yet: the hook falls through for this moment");
                Assert.IsFalse(a.IsVisibleTarget(b), "and it did NOT write the rival's table from the boss's thread");
                Assert.IsFalse(b.IsVisibleTarget(a), "nor the inverse");
                Assert.AreEqual(1, queued.Count, "it asked the world thread instead");

                Assert.IsFalse(WorldEventHooks.TrySelectBattleTarget(b), "the rival's own heal in the same window");
                a.AttackTarget = null;
                Assert.IsFalse(WorldEventHooks.KeepsBattleDuelLock(a, Attacker()), "and a hit in the same window (the boss is off its rival, which cannot be re-added from here)");
                Assert.AreEqual(1, queued.Count, "deduped: the same pair cannot flood the world queue");

                queued[0]();

                Assert.IsTrue(a.IsVisibleTarget(b), "the one world action seats the rival");
                Assert.IsTrue(b.IsVisibleTarget(a));
                Assert.AreSame(b, a.AttackTarget);
                Assert.AreSame(a, b.AttackTarget);

                a.PhysicsObj.ObjMaint.RemoveObject(b.PhysicsObj);
                b.PhysicsObj.ObjMaint.RemoveObject(a.PhysicsObj);
                Assert.IsFalse(WorldEventHooks.TrySelectBattleTarget(a));
                Assert.AreEqual(2, queued.Count, "once the queued action has run the gate is open again: a later loss heals again");
            });
        }

        [TestMethod]
        public void SameLandblockSelfHeal_KeepsTheDirectPath()
        {
            var queued = new List<Action>();

            WithSeams(_ => false, (_, __) => false, queued, () =>
            {
                var clock = new FakeClock();
                var (a, b) = Bosses();
                Assert.IsTrue(WorldEventBattleDuel.Begin(a, b, 30.0, clock.Read));
                a.PhysicsObj.ObjMaint.RemoveObject(b.PhysicsObj);
                b.PhysicsObj.ObjMaint.RemoveObject(a.PhysicsObj);

                Assert.IsTrue(WorldEventHooks.TrySelectBattleTarget(a), "one thread ticks both: the boss seats its rival itself");
                Assert.IsTrue(a.IsVisibleTarget(b));
                Assert.AreEqual(0, queued.Count, "no world action needed");
            });
        }

        [TestMethod]
        public void TheWindowBeforeTheBeginAction_DoesNotLetACrossLandblockBossWriteTheTable_AndAddsNoSecondAction()
        {
            var queued = new List<Action>();

            WithSeams(_ => true, (_, __) => true, queued, () =>
            {
                var clock = new FakeClock();
                var (a, b) = Bosses();
                Assert.IsTrue(WorldEventBattleDuel.Begin(a, b, 30.0, clock.Read));
                Assert.AreEqual(1, queued.Count, "Begin's one action");

                Assert.IsFalse(WorldEventHooks.TrySelectBattleTarget(a), "a FindNextTarget in the window before it runs");
                Assert.IsFalse(a.IsVisibleTarget(b), "writes nothing");
                Assert.AreEqual(1, queued.Count, "and is covered by the action already waiting");

                queued[0]();
                Assert.IsTrue(a.IsVisibleTarget(b));
            });
        }

        // ---- R2: the lock holds only a boss that is really on its rival -------------------------------------------------------

        [TestMethod]
        public void SameFactionIdleBoss_HitOrAlerted_IsNotSwallowed_AndWakesOntoTheHitter()
        {
            var clock = new FakeClock();
            var a = Mob("Same A", FactionBits.CelestialHand);
            var b = Mob("Same B", FactionBits.CelestialHand, 60f);
            Assert.IsTrue(WorldEventBattleDuel.Begin(a, b, 30.0, clock.Read));
            a.MonsterState = Creature.State.Idle;
            a.IsAwake = false;
            var hitter = Attacker();

            Assert.IsFalse(WorldEventHooks.KeepsBattleDuelLock(a, hitter), "the rival cannot be seated, so the lock does not hold");

            hitter.MonsterOnAttackMonster(a);

            Assert.AreSame(hitter, a.AttackTarget, "the hit pulls it as it always did");
            Assert.AreEqual(Creature.State.Awake, a.MonsterState, "it does not sleep through the window");
        }

        [TestMethod]
        public void TheLock_IsFalse_ForABossWithNoPhysicsBody()
        {
            var clock = new FakeClock();
            var (a, b) = Bosses();
            Assert.IsTrue(WorldEventBattleDuel.Begin(a, b, 30.0, clock.Read));
            typeof(WorldObject).GetProperty("PhysicsObj").SetValue(a, null);

            Assert.IsFalse(WorldEventHooks.KeepsBattleDuelLock(a, Attacker()));
        }

        // ---- R3: the three other AttackTarget writers ---------------------------------------------------------------------

        [TestMethod]
        public void PetOnAttackMonster_DoesNotPullADuellingBossOffItsRival()
        {
            var clock = new FakeClock();
            var boss = IdleDuelBoss(clock, out var rival);
            ACE.Server.Tests.Avatars.Gauntlet.GauntletFighterFixtures.EnsureInitialized();
            var pet = ACE.Server.Tests.Avatars.Gauntlet.GauntletFighterFixtures.PlayerPet();

            pet.PetOnAttackMonster(boss);

            Assert.AreSame(rival, boss.AttackTarget);
        }

        [TestMethod]
        public void PetAlertMonster_DoesNotPullADuellingBossOffItsRival()
        {
            var clock = new FakeClock();
            var boss = IdleDuelBoss(clock, out var rival);
            ACE.Server.Tests.Avatars.Gauntlet.GauntletFighterFixtures.EnsureInitialized();
            var pet = ACE.Server.Tests.Avatars.Gauntlet.GauntletFighterFixtures.PlayerPet();
            var alert = typeof(CombatPet).GetMethod("PetAlertMonster", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            Assert.IsNotNull(alert, "PetAlertMonster was not found by reflection - has it been renamed?");

            alert.Invoke(pet, new object[] { boss });

            Assert.AreSame(rival, boss.AttackTarget);
        }

        [TestMethod]
        public void PlayerOnAppraisal_DoesNotPullADuellingBossOffItsRival()
        {
            var clock = new FakeClock();
            var boss = IdleDuelBoss(clock, out var rival);
            boss.Tolerance = Tolerance.Appraise;
            var player = BarePlayer();

            player.OnAppraisal(boss, true);

            Assert.AreSame(rival, boss.AttackTarget);

            var control = Mob("Control", FactionBits.CelestialHand);
            control.MonsterState = Creature.State.Idle;
            control.Tolerance = Tolerance.Appraise;
            player.OnAppraisal(control, true);
            Assert.AreSame(player, control.AttackTarget, "positive control: an ordinary creature IS drawn by an appraisal");
        }
    }
}
