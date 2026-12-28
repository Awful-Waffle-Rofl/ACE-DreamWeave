using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Discord R-KHA4G: killing the Proving Grounds (Attack) target dummy printed "You dealt 0 damage". The run scored
    /// itself at expiry by finding the dummy in the arena landblock and reading its DamageHistory; a dummy that died
    /// mid-window is destroyed after its death animation, so the lookup found nothing and the score was 0.
    ///
    /// These pin what the SCORER receives (Player.ResolveDpsChallengeDamage, which FinishDpsChallenge scores from), not a
    /// stored field: the figure banked when the dummy died, and the dummy reference the run keeps for a dummy that is
    /// removed without dying. FinishDpsChallenge itself needs a live landblock and Session, so the wiring from
    /// Creature.Die and from the spawn is pinned against the comment-stripped source with a revert mutation.
    /// </summary>
    [TestClass]
    public class DpsChallengeDummyDeathTests
    {
        private const string DeathFile = "Source/ACE.Server/WorldObjects/Creature_Death.cs";
        private const string DpsFile = "Source/ACE.Server/WorldObjects/Player_DpsChallenge.cs";

        private static uint nextGuid = 0x7F5F0000;
        private static uint nextWcid = 995950;
        private static uint nextPlayerGuid = 0x50000700;

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Guid>k__BackingField")]
        private static extern ref ObjectGuid GuidField(WorldObject wo);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Biota>k__BackingField")]
        private static extern ref ACE.Entity.Models.Biota BiotaField(WorldObject wo);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "BiotaDatabaseLock")]
        private static extern ref ReaderWriterLockSlim BiotaLockField(WorldObject wo);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "dpsChallengeRunInstance")]
        private static extern ref uint RunInstanceField(Player p);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "dpsChallengeTarget")]
        private static extern ref Creature TargetField(Player p);

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            TestGameTables.EnsureInitialized();
            ThornsCloseRangeTests.EnsurePlayerTypeInitializable();
        }

        private static Player BarePlayer(string name = "Dummy Basher")
        {
            var player = (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player));
            GuidField(player) = new ObjectGuid(nextPlayerGuid++);
            BiotaField(player) = new ACE.Entity.Models.Biota
            {
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, name } },
            };
            BiotaLockField(player) = new ReaderWriterLockSlim();
            return player;
        }

        private static Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd> Vitals() =>
            new Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd> { [PropertyAttribute2nd.MaxHealth] = new PropertiesAttribute2nd { InitLevel = 100 } };

        private static Creature Dummy()
        {
            // the real dummies hold 100,000,000 health; the test hits must not be clipped by a small pool
            var dummyVitals = new Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd> { [PropertyAttribute2nd.MaxHealth] = new PropertiesAttribute2nd { InitLevel = 100000000 } };

            var weenie = new Weenie
            {
                WeenieClassId = nextWcid++,
                WeenieType = WeenieType.Creature,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Test Target Drudge" } },
                PropertiesBool = new Dictionary<PropertyBool, bool> { { PropertyBool.Attackable, true }, { PropertyBool.DpsChallengeTarget, true } },
                PropertiesInt = new Dictionary<PropertyInt, int>(),
                PropertiesAttribute2nd = dummyVitals,
            };

            var creature = new Creature(weenie, new ObjectGuid(nextGuid++));
            creature.Health.Current = creature.Health.MaxValue;
            return creature;
        }

        private static CombatPet Pet(Player owner)
        {
            var weenie = new Weenie
            {
                WeenieClassId = nextWcid++,
                WeenieType = WeenieType.CombatPet,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, owner.Name + "'s Pet" } },
                PropertiesBool = new Dictionary<PropertyBool, bool>(),
                PropertiesAttribute2nd = Vitals(),
            };

            var pet = new CombatPet(weenie, new ObjectGuid(nextGuid++));
            pet.P_PetOwner = owner;
            return pet;
        }

        /// <summary>A direct hit in the order every damage sink uses: write the vital, then record the applied figure.</summary>
        private static void Hit(Creature victim, WorldObject attacker, uint amount)
        {
            var applied = (uint)-victim.UpdateVitalDelta(victim.Health, -(int)amount);
            victim.DamageHistory.Add(attacker, DamageType.Bludgeon, applied);
        }

        /// <summary>A player mid-run: armed for an instance and holding the dummy the spawn step would have handed it.</summary>
        private static Player PlayerScoring(Creature dummy)
        {
            var player = BarePlayer();
            RunInstanceField(player) = 7;
            TargetField(player) = dummy;
            dummy.P_DpsChallengeOwner = player;
            return player;
        }

        [TestMethod]
        public void DummyKilledMidWindow_StillScoresTheDamageDealt()
        {
            var dummy = Dummy();
            var player = PlayerScoring(dummy);

            Hit(dummy, player, 600);
            Hit(dummy, player, 400);

            // the killing blow: Creature.Die() reports to the owning run before the dummy is destroyed
            dummy.Health.Current = 0;
            dummy.P_DpsChallengeOwner.OnDpsChallengeTargetDied(dummy);

            // the dummy is then destroyed and its damage history goes with it (the landblock no longer finds it)
            dummy.DamageHistory.TotalDamage.Clear();

            Assert.AreEqual(1000.0, player.ResolveDpsChallengeDamage(), 1e-6,
                "a dummy that died mid-window must still score what the player dealt, never 0");
        }

        [TestMethod]
        public void DummyKilledMidWindow_BankedFigureIgnoresOtherAttackersAndCountsPets()
        {
            var dummy = Dummy();
            var player = PlayerScoring(dummy);
            var other = BarePlayer("Bystander");
            var pet = Pet(player);

            Hit(dummy, player, 300);
            Hit(dummy, pet, 200);
            Hit(dummy, other, 5000);

            player.OnDpsChallengeTargetDied(dummy);

            Assert.AreEqual(500.0, player.ResolveDpsChallengeDamage(), 1e-6, "own damage plus own pet's; nobody else's");
        }

        [TestMethod]
        public void DamageAfterTheBank_DoesNotChangeTheScore()
        {
            var dummy = Dummy();
            var player = PlayerScoring(dummy);

            Hit(dummy, player, 250);
            player.OnDpsChallengeTargetDied(dummy);

            // a late tick (a DoT landing as the dummy falls) must not move a score that was banked at death
            Hit(dummy, player, 999);

            Assert.AreEqual(250.0, player.ResolveDpsChallengeDamage(), 1e-6);
        }

        [TestMethod]
        public void DummyRemovedWithoutDying_StillScoresFromTheRunsOwnReference()
        {
            var dummy = Dummy();
            var player = PlayerScoring(dummy);

            Hit(dummy, player, 777);

            // no death report and no landblock to find it in: the run still holds the dummy it spawned
            Assert.AreEqual(777.0, player.ResolveDpsChallengeDamage(), 1e-6);
        }

        [TestMethod]
        public void AnotherDummysDeath_IsNotBankedByThisRun()
        {
            var dummy = Dummy();
            var stale = Dummy();
            var player = PlayerScoring(dummy);

            Hit(dummy, player, 100);
            Hit(stale, player, 90000);

            // a leftover from an earlier run reporting a death must not freeze this run's score on the wrong dummy
            player.OnDpsChallengeTargetDied(stale);
            Hit(dummy, player, 50);

            Assert.AreEqual(150.0, player.ResolveDpsChallengeDamage(), 1e-6);
        }

        [TestMethod]
        public void BankedDeathWithNoLiveLandblock_BanksWithoutTryingToMessage()
        {
            // a bare player has no landblock and no session: the bank must still happen and nothing may throw
            var dummy = Dummy();
            var player = PlayerScoring(dummy);

            Hit(dummy, player, 321);
            player.OnDpsChallengeTargetDied(dummy);

            Assert.AreEqual(321.0, player.ResolveDpsChallengeDamage(), 1e-6);
        }

        [TestMethod]
        public void SourceScan_Finish_and_Forfeit_clear_the_dummys_back_reference()
        {
            var src = PooledLootSourceText.Read(DpsFile);

            StringAssert.Contains(PooledLootSourceText.MethodBody(src, "private void FinishDpsChallenge(uint runInstance, double durationSeconds)"), "ReleaseDpsChallengeTarget();");
            StringAssert.Contains(PooledLootSourceText.MethodBody(src, "public void ForfeitDpsChallenge()"), "ReleaseDpsChallengeTarget();");
            StringAssert.Contains(PooledLootSourceText.MethodBody(src, "private void ReleaseDpsChallengeTarget()"), "P_DpsChallengeOwner = null;");
        }

        [TestMethod]
        public void NoRunBound_DeathReportIsIgnored()
        {
            var dummy = Dummy();
            var player = PlayerScoring(dummy);
            RunInstanceField(player) = 0;

            Hit(dummy, player, 100);
            player.OnDpsChallengeTargetDied(dummy);
            Hit(dummy, player, 100);

            Assert.AreEqual(200.0, player.ResolveDpsChallengeDamage(), 1e-6, "an unbound run banks nothing, so the live history is read");
        }

        // ---------------- wiring (FinishDpsChallenge / Die need a live landblock, so these are source pins) ----------------

        private static string DieBody(string src)
        {
            return PooledLootSourceText.MethodBody(src, "protected virtual void Die(DamageHistoryInfo lastDamager, DamageHistoryInfo topDamager)");
        }

        [TestMethod]
        public void SourceScan_Die_reports_the_death_to_the_owning_run()
        {
            var src = PooledLootSourceText.Read(DeathFile);
            StringAssert.Contains(DieBody(src), "P_DpsChallengeOwner?.OnDpsChallengeTargetDied(this);");
        }

        [TestMethod]
        public void SourceScan_Spawn_hands_the_dummy_to_the_run_and_expiry_scores_through_the_resolver()
        {
            var src = PooledLootSourceText.Read(DpsFile);

            var spawn = PooledLootSourceText.MethodBody(src, "private bool SpawnDpsChallengeTarget(uint runInstance)");
            StringAssert.Contains(spawn, "dpsChallengeTarget.P_DpsChallengeOwner = this;");

            var finish = PooledLootSourceText.MethodBody(src, "private void FinishDpsChallenge(uint runInstance, double durationSeconds)");
            StringAssert.Contains(finish, "ResolveDpsChallengeDamage()");
            Assert.IsFalse(finish.Contains("FindDpsChallengeTarget()"), "expiry must not go back to looking the dummy up in the landblock");
        }
    }
}
