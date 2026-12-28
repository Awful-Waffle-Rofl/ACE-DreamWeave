using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Entity;
using ACE.Server.Managers;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.TestYourMight;
using ACE.Server.TestYourMight.Challenges;
using ACE.Server.WorldEvents;
using ACE.Server.WorldObjects;
using ACE.Server.WorldObjects.Entity;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using Position = ACE.Entity.Position;

namespace ACE.Server.Tests.TestYourMight
{
    /// <summary>
    /// Test Your Might Defense: where a contestant who dies in the contest respawns. The destination is chosen at death from points planned and
    /// probed before the contest (DefenseChallenge); this class drives the manager seam and the Player latch, and pins the thin wiring in
    /// Player_Death.cs by text (the destination chain needs a live session and world to run).
    /// </summary>
    [TestClass]
    public class TymDefenseRespawnDeathTests
    {
        private const string EnabledKey = "test_your_might_enabled";
        private const uint PlayerGuid = 0x50000B01;

        private static uint nextPlayerGuid = 0x50000C00;

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "positionCache")]
        private static extern ref Dictionary<PositionType, Position> PositionCacheField(WorldObject wo);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "ephemeralPositions")]
        private static extern ref Dictionary<PositionType, Position> EphemeralPositionsField(WorldObject wo);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Guid>k__BackingField")]
        private static extern ref ObjectGuid GuidField(WorldObject wo);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Biota>k__BackingField")]
        private static extern ref ACE.Entity.Models.Biota BiotaField(WorldObject wo);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "BiotaDatabaseLock")]
        private static extern ref ReaderWriterLockSlim BiotaLockField(WorldObject wo);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "Vitals")]
        private static extern ref Dictionary<PropertyAttribute2nd, CreatureVital> VitalsField(Creature creature);

        [ClassInitialize]
        public static void Init(TestContext _)
        {
            TestGameTables.EnsureInitialized();
            DefaultPropertyManager.LoadDefaultProperties();
            ThornsCloseRangeTests.EnsurePlayerTypeInitializable();
        }

        private FakeTymWorld world;
        private ITymWorld savedWorld;
        private bool savedEnabled;

        [TestInitialize]
        public void Setup()
        {
            savedEnabled = PropertyManager.GetBool(EnabledKey, true).Item;
            PropertyManager.ModifyBool(EnabledKey, true);
            TymInbox.ClearForTest();
            ProtectedZoneRegistry.ClearForTest();
            TestYourMightManager.ResetForTest();
            savedWorld = TestYourMightManager.World;
            world = new FakeTymWorld();
            TestYourMightManager.World = world;
        }

        [TestCleanup]
        public void Cleanup()
        {
            try
            {
                TestYourMightManager.OnShutdown();
            }
            finally
            {
                TestYourMightManager.World = savedWorld;
                TestYourMightManager.ResetForTest();
                TymInbox.ClearForTest();
                ProtectedZoneRegistry.ClearForTest();
                PropertyManager.ModifyBool(EnabledKey, savedEnabled);
            }
        }

        private static Player BarePlayer(int level)
        {
            var player = (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player));
            GuidField(player) = new ObjectGuid(nextPlayerGuid++);
            BiotaField(player) = new ACE.Entity.Models.Biota
            {
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Level" + level } },
                PropertiesInt = new Dictionary<PropertyInt, int> { { PropertyInt.Level, level } },
                PropertiesAttribute2nd = new Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd>
                {
                    [PropertyAttribute2nd.MaxHealth] = new PropertiesAttribute2nd { InitLevel = 1000, CurrentLevel = 1000 },
                },
            };
            BiotaLockField(player) = new ReaderWriterLockSlim();

            // a Health vital only, so Player.TakeDamage's IsDead check can run; nothing past the level gate is reachable
            VitalsField(player) = new Dictionary<PropertyAttribute2nd, CreatureVital>
            {
                [PropertyAttribute2nd.MaxHealth] = new CreatureVital(player, PropertyAttribute2nd.MaxHealth),
            };
            return player;
        }

        private static Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd> Vitals() =>
            new Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd> { [PropertyAttribute2nd.MaxHealth] = new PropertiesAttribute2nd { InitLevel = 1000 } };

        private static Position Point(float east, float north) => FakeTymWorld.At(east, north);

        private Player Contestant(Position at)
        {
            var player = BarePlayer(300);
            GuidField(player) = new ObjectGuid(PlayerGuid);
            PositionCacheField(player) = new Dictionary<PositionType, Position>();
            EphemeralPositionsField(player) = new Dictionary<PositionType, Position>();
            player.Location = at;
            return player;
        }

        private void TickAfter(double seconds)
        {
            world.Clock += seconds;
            TestYourMightManager.Tick();
        }

        /// <summary>A live Running Defense contest with one contestant at the anchor, over a challenge whose seams are the fake ground and probe.</summary>
        private DefenseChallenge RunningDefense(Func<uint, Position, bool, string> probe = null)
        {
            DefenseChallenge defense = null;

            TestYourMightManager.ChallengeFactory = kind =>
            {
                defense = new DefenseChallenge { GroundZ = p => 42f, Probe = probe ?? ((w, p, exact) => null), Rng = new Random(7) };
                return defense;
            };

            world.Add(PlayerGuid);
            var h = new TymHandoff(0, FakeTymWorld.Anchor(), 30f, Array.Empty<TymQualifier>(), false);
            Assert.IsTrue(TestYourMightManager.TryStartAdmin(h, TymChallengeKind.Defense, out var error), error);

            TickAfter(1);
            var guard = 0;

            while (TestYourMightManager.CurrentRunForTest.State != TymState.Running && guard++ < 200)
                TickAfter(0.5);

            Assert.AreEqual(TymState.Running, TestYourMightManager.CurrentRunForTest.State);
            return defense;
        }

        // ---- the manager seam: what Player.Die asks ----

        [TestMethod]
        public void DefenseRespawnFor_ALiveDefenseContest_GivesAContestantTheNearestPlannedPoint_InsideTheZone()
        {
            var defense = RunningDefense();
            var death = Point(20, 5);
            var player = Contestant(death);

            var got = TestYourMightManager.DefenseRespawnFor(player);

            Assert.IsNotNull(got);
            var expected = defense.RespawnPoints.OrderBy(p => death.Distance2D(p)).First();
            Assert.AreEqual(expected.PositionX, got.PositionX, 0.001f);
            Assert.AreEqual(expected.PositionY, got.PositionY, 0.001f);
            Assert.IsTrue(got.Distance2D(FakeTymWorld.Anchor()) <= TymRun.ZoneRadius(TymChallengeKind.Defense, 30f, TymTuning.Current), "inside the registered zone");
        }

        [TestMethod]
        public void DefenseRespawnFor_NoContest_OrANonContestant_OrADeathOutsideTheZone_IsNull_PositiveControl()
        {
            var player = Contestant(Point(20, 5));

            Assert.IsNull(TestYourMightManager.DefenseRespawnFor(player), "no contest at all");

            RunningDefense();

            Assert.IsNotNull(TestYourMightManager.DefenseRespawnFor(player), "control: the contestant is redirected");

            GuidField(player) = new ObjectGuid(PlayerGuid + 1);
            Assert.IsNull(TestYourMightManager.DefenseRespawnFor(player), "a bystander who dies near the contest keeps the lifestone");

            GuidField(player) = new ObjectGuid(PlayerGuid);
            player.Location = Point(150, 0);
            Assert.IsNull(TestYourMightManager.DefenseRespawnFor(player), "a contestant who died outside the zone keeps the lifestone");
        }

        [TestMethod]
        public void DefenseRespawnFor_AContestOfAnotherKind_IsNull()
        {
            var power = new FakeChallenges();
            TestYourMightManager.ChallengeFactory = power.Create;
            world.Add(PlayerGuid);
            var h = new TymHandoff(0, FakeTymWorld.Anchor(), 30f, Array.Empty<TymQualifier>(), false);
            Assert.IsTrue(TestYourMightManager.TryStartAdmin(h, TymChallengeKind.Power, out var error), error);
            TickAfter(1);
            TickAfter(31);

            Assert.IsNull(TestYourMightManager.DefenseRespawnFor(Contestant(Point(5, 5))));
        }

        [TestMethod]
        public void DefenseRespawnFor_NoClearPoint_IsNull_SoTheDeathGoesToTheLifestone()
        {
            RunningDefense((w, p, exact) => w == TymTuning.Current.Defense.RespawnProbeWcid ? "collides with the environment" : null);

            Assert.IsNull(TestYourMightManager.DefenseRespawnFor(Contestant(Point(20, 5))));
        }

        [TestMethod]
        public void DefenseRespawnFor_AFinishedContest_IsNull()
        {
            RunningDefense();
            var player = Contestant(Point(20, 5));
            Assert.IsNotNull(TestYourMightManager.DefenseRespawnFor(player));

            TestYourMightManager.Stop("test");
            TickAfter(1);

            Assert.IsNull(TestYourMightManager.DefenseRespawnFor(player));
        }

        [TestMethod]
        public void DefenseRespawnFor_ALookupThatThrows_IsNull_NeverBlocksTheDeath()
        {
            TestYourMightManager.DefenseRespawnLookup = p => throw new InvalidOperationException("boom");

            Assert.IsNull(TestYourMightManager.DefenseRespawnFor(Contestant(Point(1, 1))));
        }

        // ---- the Player latch ----

        [TestMethod]
        public void Latch_TakesTheManagersPoint_AndIsConsumedOnce()
        {
            var point = Point(10, 10);
            TestYourMightManager.DefenseRespawnLookup = p => point;
            var player = Contestant(Point(1, 1));

            Assert.AreSame(point, player.LatchTymDefenseRespawn());
            Assert.AreSame(point, player.TakeTymDefenseRespawn(), "the destination chain gets it");
            Assert.IsNull(player.TakeTymDefenseRespawn(), "and only once: it is cleared as it is read");
        }

        [TestMethod]
        public void Latch_NoPoint_LeavesNothing_SoTheLifestonePathRuns_PositiveControl()
        {
            TestYourMightManager.DefenseRespawnLookup = p => null;
            var player = Contestant(Point(1, 1));

            Assert.IsNull(player.LatchTymDefenseRespawn());
            Assert.IsNull(player.TakeTymDefenseRespawn());
        }

        [TestMethod]
        public void Latch_ALaterOrdinaryDeath_NeverInheritsAnEarlierRespawn()
        {
            var player = Contestant(Point(1, 1));

            TestYourMightManager.DefenseRespawnLookup = p => Point(10, 10);
            player.LatchTymDefenseRespawn();                       // a death in the contest, whose chain was cancelled before the destination read

            TestYourMightManager.DefenseRespawnLookup = p => null;
            player.LatchTymDefenseRespawn();                       // the next death, an ordinary one: Die() overwrites the latch

            Assert.IsNull(player.TakeTymDefenseRespawn());

            TestYourMightManager.DefenseRespawnLookup = p => Point(10, 10);
            player.LatchTymDefenseRespawn();
            player.ClearTymDefenseRespawn();                       // the end of the death chain

            Assert.IsNull(player.TakeTymDefenseRespawn());
        }

        // ---- the wiring in Player_Death.cs (pinned by text: the chain needs a live session) ----

        private static string DeathSource() => PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Player_Death.cs");

        [TestMethod]
        public void Die_LatchesTheRespawn_AfterTheReEntryGuard()
        {
            var body = PooledLootSourceText.MethodBody(DeathSource(), "protected override void Die(DamageHistoryInfo lastDamager, DamageHistoryInfo topDamager)");

            var guard = body.IndexOf("if (!TryStartDeathSequence())", StringComparison.Ordinal);
            var latch = body.IndexOf("LatchTymDefenseRespawn();", StringComparison.Ordinal);

            Assert.IsTrue(guard >= 0 && latch > guard, "a re-entrant Die must not re-latch");
        }

        [TestMethod]
        public void TeleportOnDeath_RespawnBranch_IsTheLastBeforeTheLifestoneDefault_AndTakesTheLatch()
        {
            var body = PooledLootSourceText.MethodBody(DeathSource(), "public void ThreadSafeTeleportOnDeath()");

            StringAssert.Matches(body, new Regex(
                @"else if \(TakeTymDefenseRespawn\(\) is Position tymRespawn\)\s*\{[^}]*newPosition = tymRespawn;\s*\}\s*else\s*newPosition = Sanctuary \?\? Instantiation \?\? Location;"));
        }

        [TestMethod]
        public void DeathChain_ClearsTheLatchAtItsEnd_BesideTheOtherMarkers()
        {
            var body = PooledLootSourceText.MethodBody(DeathSource(), "public void ThreadSafeTeleportOnDeath()");

            StringAssert.Matches(body, new Regex(@"EndTrialDeath\(\);\s*ClearTymDefenseRespawn\(\);"));
        }
    }
}
