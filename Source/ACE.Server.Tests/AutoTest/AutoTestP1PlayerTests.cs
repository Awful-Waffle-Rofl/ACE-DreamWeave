using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.AutoTest;
using ACE.Server.Entity.Actions;
using ACE.Server.Managers;
using ACE.Server.QuestTracker;
using ACE.Server.Tests.QuestStatus;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.AutoTest
{
    /// <summary>
    /// track, assert tracked, goto set and kill on a bare Player with the real QuestManager, the real tracker tick and the real death hook. Each test
    /// asserts what the runtime reads afterwards (the primary quest value, the detector row), not that a method ran. The catalog and the kill switch
    /// are process statics: each test restores them.
    /// </summary>
    [TestClass]
    public class AutoTestP1PlayerTests
    {
        private const ushort ZoneA = 0x1234;
        private const ushort ZoneB = 0x5678;
        private const ushort Elsewhere = 0xA9B4;

        [ClassInitialize]
        public static void ClassInit(TestContext _)
        {
            DefaultPropertyManager.LoadDefaultProperties();
            TestGameTables.EnsureInitialized();
        }

        private static readonly string[] DerivedRows = { "QuestTracker:G:enter", "QuestTracker:G:kill", "QuestTracker:G:later" };
        private static readonly string[] Stamps = { "Never", "LDone", "PreReq", "SDone", "PDone" };

        // QuestManager.Update on an existing row reads the world quest row, a database query on a miss. A test has no database, so it seeds no-limit rows.
        // The track verb also warms every stamp the guide names; seeding them is what makes the cache answer at once.
        [TestInitialize]
        public void Seed()
        {
            foreach (var name in DerivedRows.Concat(Stamps))
                ACE.Database.DatabaseManager.World.AddCachedQuest(new ACE.Database.Models.World.Quest { Name = name, MaxSolves = -1, MinDelta = 0 });
        }

        [TestCleanup]
        public void Unseed()
        {
            foreach (var name in DerivedRows.Concat(Stamps))
                ACE.Database.DatabaseManager.World.ClearCachedQuest(name);
        }

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "ephemeralPositions")]
        private static extern ref Dictionary<PositionType, Position> EphemeralPositions(WorldObject wo);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "positionCache")]
        private static extern ref Dictionary<PositionType, Position> PositionCache(WorldObject wo);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "actionQueue")]
        private static extern ref ActionQueue QueueOf(Player player);

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "Dispatch")]
        private static extern void Dispatch(Player player, AutoTestCommand cmd);

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "OnDeath_QuestTrackerKill")]
        private static extern void RunDeathHook(Creature creature);

        private static Player Bare(List<string> replies)
        {
            var p = QuestStatusPlayerKit.BarePlayer();
            EphemeralPositions(p) = new Dictionary<PositionType, Position>();
            PositionCache(p) = new Dictionary<PositionType, Position>();
            QueueOf(p) = new ActionQueue();
            p.AutoTestReplyHook = replies.Add;
            return p;
        }

        private static void Run(Player p, string line)
        {
            var parsed = AutoTestArgs.Parse(line.Split(' '));
            Assert.IsTrue(parsed.Ok, line + " : " + parsed.Error);
            Dispatch(p, parsed.Command);
        }

        private static Position At(ushort landblock, ushort realm = 0) => new Position((uint)landblock << 16 | 0x0021, 5, 5, 0, 0, 0, 0, 1, Position.InstanceIDFromVars(realm, 0, false));

        private static string Primary(Player p) => p.GetProperty(PropertyString.QuestTrackerPrimary);

        private static int Solves(Player p, string quest) => p.QuestManager.GetQuest(quest)?.NumTimesCompleted ?? 0;

        private static void With(Action body, params QuestGuide[] guides)
        {
            var prior = QuestGuideCatalog.Current;

            // The track verb warms every world quest row its guide reads; seed them all so the cache answers at once.
            var seeded = guides.SelectMany(AutoTestAssert.WarmStamps).Distinct().ToList();

            try
            {
                foreach (var name in seeded)
                    ACE.Database.DatabaseManager.World.AddCachedQuest(new ACE.Database.Models.World.Quest { Name = name, MaxSolves = -1, MinDelta = 0 });

                QuestGuideCatalog.SetCurrent(Catalog(guides));
                PropertyManager.ModifyBool("quest_tracker_enabled", true);
                body();
            }
            finally
            {
                foreach (var name in seeded)
                    ACE.Database.DatabaseManager.World.ClearCachedQuest(name);

                QuestGuideCatalog.SetCurrent(prior);
                PropertyManager.ModifyBool("quest_tracker_enabled", true);
            }
        }

        private static QuestGuide EnterGuide(int realm) => Guide("G", new[] { Step("enter", EnterDet("zone")) }, complete: Stamp("Never"), realm: realm,
            sets: new Dictionary<string, IReadOnlyList<ushort>> { ["zone"] = new ushort[] { ZoneA, ZoneB } });

        private static QuestGuide KillGuide() => Guide("G", new[] { Step("kill", KillDet(2, 100)) }, complete: Stamp("Never"));

        // ------------------------------------------------------------------ track / assert tracked

        [TestMethod]
        public void Track_WritesThePrimaryTheDetectorsRead_AndNoneClearsIt()
        {
            var replies = new List<string>();
            var p = Bare(replies);

            With(() =>
            {
                Assert.IsFalse(p.QuestTrackerWatchesKill(100), "positive control: nothing is tracked yet");

                Run(p, "#1 track G");
                Assert.AreEqual("@@T1 1 track OK guide=G", replies.Last());
                Assert.AreEqual("v1|G", Primary(p));
                Assert.IsTrue(p.QuestTrackerWatchesKill(100), "the runtime kill filter now sees the tracked guide's kill step");

                Run(p, "#2 assert tracked G");
                Assert.AreEqual("@@T1 2 assert-tracked PASS have=G", replies.Last());
                Run(p, "#3 assert tracked none");
                Assert.AreEqual("@@T1 3 assert-tracked FAIL have=G", replies.Last());
                Run(p, "#4 assert tracked Other");
                Assert.AreEqual("@@T1 4 assert-tracked FAIL have=G", replies.Last());

                Run(p, "#5 track none");
                Assert.AreEqual("@@T1 5 track OK guide=none", replies.Last());
                Assert.IsNull(Primary(p));
                Assert.IsFalse(p.QuestTrackerWatchesKill(100));

                Run(p, "#6 assert tracked none");
                Assert.AreEqual("@@T1 6 assert-tracked PASS have=none", replies.Last());
                Run(p, "#7 assert tracked G");
                Assert.AreEqual("@@T1 7 assert-tracked FAIL have=none", replies.Last());
            }, KillGuide());
        }

        [TestMethod]
        public void Track_UnknownGuide_IsAnError_AndWritesNothing()
        {
            var replies = new List<string>();
            var p = Bare(replies);

            With(() =>
            {
                Run(p, "#1 track Nope");
                Assert.AreEqual("@@T1 1 track ERR unknownguide id=Nope", replies.Last());
                Assert.IsNull(Primary(p));

                Run(p, "#2 track Title");
                Assert.AreEqual("@@T1 2 track ERR unknownguide id=Title", replies.Last(), "only an exact guide id counts, not a title prefix");
                Assert.IsNull(Primary(p));
            }, KillGuide());
        }

        [TestMethod]
        public void Track_RefusesALockedGuide_WithoutWriting_ThenAllowsItOnceTheGateHolds()
        {
            var replies = new List<string>();
            var p = Bare(replies);
            var locked = Guide("G", new[] { Step("s", Stamp("LDone")) }, requires: new QuestCondition[] { Stamp("PreReq") });

            With(() =>
            {
                Run(p, "#1 track G");
                Assert.AreEqual("@@T1 1 track ERR locked id=G", replies.Last());
                Assert.IsNull(Primary(p), "a refusal writes nothing");

                QuestStatusPlayerKit.AddRow(p, "PreReq", 1, 1_000_000);
                Run(p, "#2 track G");
                Assert.AreEqual("@@T1 2 track OK guide=G", replies.Last());
                Assert.AreEqual("v1|G", Primary(p));
            }, locked);
        }

        [TestMethod]
        public void Track_RefusesAnAreaGuideFromOutsideItsArea_AndAllowsItInside()
        {
            var replies = new List<string>();
            var p = Bare(replies);
            var area = Guide("G", new[] { Step("s", Stamp("PDone")) }, untrackOnLeave: "zone",
                sets: new Dictionary<string, IReadOnlyList<ushort>> { ["zone"] = new ushort[] { ZoneA } });

            With(() =>
            {
                p.Location = At(Elsewhere);
                Run(p, "#1 track G");
                Assert.AreEqual("@@T1 1 track ERR notinarea id=G", replies.Last());
                Assert.IsNull(Primary(p));

                p.Location = At(ZoneA);
                Run(p, "#2 track G");
                Assert.AreEqual("@@T1 2 track OK guide=G", replies.Last());
                Assert.AreEqual("v1|G", Primary(p));
            }, area);
        }

        [TestMethod]
        public void Track_RefusesAClosedSeasonalGuide()
        {
            var replies = new List<string>();
            var p = Bare(replies);
            var seasonal = Guide("G", new[] { Step("s", Stamp("SDone")) }, season: new QuestGuideSeason("NoSuchEventAnywhere", null));

            With(() =>
            {
                Run(p, "#1 track G");
                Assert.AreEqual("@@T1 1 track ERR outofseason id=G", replies.Last());
                Assert.IsNull(Primary(p));
            }, seasonal);
        }

        [TestMethod]
        public void Track_WithTheTrackerKillSwitchOff_IsDisabled_ButNoneStillClears()
        {
            var replies = new List<string>();
            var p = Bare(replies);

            With(() =>
            {
                Run(p, "#1 track G");
                Assert.AreEqual("v1|G", Primary(p));

                PropertyManager.ModifyBool("quest_tracker_enabled", false);
                Run(p, "#2 track G");
                Assert.AreEqual("@@T1 2 track ERR disabled", replies.Last());

                Run(p, "#3 track none");
                Assert.AreEqual("@@T1 3 track OK guide=none", replies.Last());
                Assert.IsNull(Primary(p));
            }, KillGuide());
        }

        // ------------------------------------------------------------------ goto set

        [TestMethod]
        public void GotoSet_Teleports_IntoTheSetsLandblock_InTheGuidesRealm_AndTheEnterDetectorFires()
        {
            var replies = new List<string>();
            var p = Bare(replies);
            var dests = new List<Position>();

            p.AutoTestTeleportHook = dests.Add;
            p.AutoTestSpotsHook = (lb, realm) => new[] { new AutoTestSpot((uint)lb << 16 | 0x0100, 10, 20, 30, 1), new AutoTestSpot((uint)lb << 16 | 0x0101, 1, 2, 3, 2) };

            With(() =>
            {
                Run(p, "#1 track G");
                Assert.AreEqual("v1|G", Primary(p));

                // somewhere else, in the guide's realm: nothing yet
                p.Location = At(Elsewhere, realm: 3);
                p.CheckQuestTrackerLeave();
                Assert.AreEqual(0, Solves(p, "QuestTracker:G:enter"), "positive control: standing outside the set writes nothing");

                Run(p, "#2 goto set G zone i=1");

                Assert.AreEqual(1, dests.Count);
                Assert.AreEqual("@@T1 2 goto-set OK cell=56780100 x=10 y=20 z=30 realm=3 lb=5678 loc=56780100/10/20/30 n=2 i=1", replies.Last());
                Assert.AreEqual(ZoneB, (ushort)(dests[0].Cell >> 16));
                Assert.AreEqual(3, dests[0].RealmID);

                // the tick after the teleport: the character stands at the destination
                p.Location = dests[0];
                p.CheckQuestTrackerLeave();

                Assert.AreEqual(1, Solves(p, "QuestTracker:G:enter"), "the destination satisfies the guide's enter step");
            }, EnterGuide(realm: 3));
        }

        [TestMethod]
        public void GotoSet_TheDefaultIndexIsTheFirstLandblock_AndRealmZeroIsRetail()
        {
            var replies = new List<string>();
            var p = Bare(replies);
            var dests = new List<Position>();

            p.AutoTestTeleportHook = dests.Add;
            p.AutoTestSpotsHook = (lb, realm) => new[] { new AutoTestSpot((uint)lb << 16 | 0x0100, 10, 20, 30, 1) };

            With(() =>
            {
                p.Location = At(Elsewhere, realm: 9);
                Run(p, "#1 track G");
                Run(p, "#2 goto set G zone");
                StringAssert.Contains(replies.Last(), " lb=1234 ");
                Assert.AreEqual(0, dests[0].RealmID, "a retail guide sends the character to the retail realm even from another realm");

                p.Location = dests[0];
                p.CheckQuestTrackerLeave();
                Assert.AreEqual(1, Solves(p, "QuestTracker:G:enter"));
            }, EnterGuide(realm: 0));
        }

        [TestMethod]
        public void GotoSet_AWrongRealm_WouldNotFireTheDetector_SoTheGuidesRealmMatters()
        {
            var replies = new List<string>();
            var p = Bare(replies);

            With(() =>
            {
                Run(p, "#1 track G");
                p.Location = At(ZoneA, realm: 0);
                p.CheckQuestTrackerLeave();

                Assert.AreEqual(0, Solves(p, "QuestTracker:G:enter"), "negative control: the right landblock in the wrong realm does not count");
            }, EnterGuide(realm: 3));
        }

        [TestMethod]
        public void GotoSet_Errors()
        {
            var replies = new List<string>();
            var p = Bare(replies);
            var dests = new List<Position>();

            p.AutoTestTeleportHook = dests.Add;
            p.AutoTestSpotsHook = (lb, realm) => lb == ZoneA ? new[] { new AutoTestSpot((uint)lb << 16 | 0x0100, 10, 20, 30, 1) } : new AutoTestSpot[0];

            With(() =>
            {
                Run(p, "#1 goto set Nope zone");
                Assert.AreEqual("@@T1 1 goto-set ERR unknownguide id=Nope", replies.Last());

                Run(p, "#2 goto set G nope");
                Assert.AreEqual("@@T1 2 goto-set ERR unknownset set=nope", replies.Last());

                Run(p, "#3 goto set G zone i=5");
                Assert.AreEqual("@@T1 3 goto-set ERR badindex n=2", replies.Last());

                Run(p, "#4 goto set G zone i=1");
                Assert.AreEqual("@@T1 4 goto-set ERR noplacement lb=5678", replies.Last());

                Assert.AreEqual(0, dests.Count, "no error teleports");
            }, EnterGuide(realm: 0));
        }

        // ------------------------------------------------------------------ kill

        private static uint nextGuid = 0x7F0003A1;

        private static Creature NewCreature(uint wcid, uint floor)
        {
            var weenie = new Weenie
            {
                WeenieClassId = wcid,
                ClassName = "autotestkill",
                WeenieType = WeenieType.Creature,
                PropertiesInt = new Dictionary<PropertyInt, int> { [PropertyInt.Level] = 100 },
                PropertiesString = new Dictionary<PropertyString, string> { [PropertyString.Name] = "Kill Target" },
                PropertiesAttribute = new Dictionary<PropertyAttribute, PropertiesAttribute> { [PropertyAttribute.Endurance] = new PropertiesAttribute { InitLevel = 100 } },
                PropertiesAttribute2nd = new Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd>
                {
                    [PropertyAttribute2nd.MaxHealth] = new PropertiesAttribute2nd { InitLevel = 1000 },
                    [PropertyAttribute2nd.MaxStamina] = new PropertiesAttribute2nd { InitLevel = 200 },
                    [PropertyAttribute2nd.MaxMana] = new PropertiesAttribute2nd { InitLevel = 200 },
                },
            };

            var creature = new Creature(weenie, new ObjectGuid(nextGuid++));
            creature.Health.Current = creature.Health.MaxValue;

            // Creature.OnDeath and Die need a live world, which a unit test has none of. A health floor stops the blow one point short of death,
            // so the REAL Smite -> TakeDamage path runs and records the damage, and the death hook below is then run on that history.
            creature.P_HealthFloor = floor;
            return creature;
        }

        [TestMethod]
        public void Kill_TheCallingPlayerIsInTheDamageHistory_SoTheDeathHookCreditsTheKillDetector()
        {
            var replies = new List<string>();
            var p = Bare(replies);

            With(() =>
            {
                Run(p, "#1 track G");

                for (var i = 1; i <= 2; i++)
                {
                    var c = NewCreature(100, floor: 1);

                    Assert.IsFalse(p.AutoTestKillCreature(c), "the floored creature survives (positive control: the blow was dealt but is not lethal here)");
                    Assert.IsTrue(c.Health.Current < c.Health.MaxValue, "the blow landed");

                    RunDeathHook(c);
                    QueueOf(p).RunActions();

                    Assert.AreEqual(i, Solves(p, "QuestTracker:G:kill"), "kill " + i + " reached the tracker's kill detector for the CALLING player");
                }
            }, KillGuide());
        }

        [TestMethod]
        public void Kill_ACreatureNobodyHurt_CreditsNoOne()
        {
            var replies = new List<string>();
            var p = Bare(replies);

            With(() =>
            {
                Run(p, "#1 track G");

                var untouched = NewCreature(100, floor: 1);
                RunDeathHook(untouched);
                QueueOf(p).RunActions();

                Assert.AreEqual(0, Solves(p, "QuestTracker:G:kill"), "negative control: with no damage history nothing is credited");

                var otherWcid = NewCreature(101, floor: 1);
                p.AutoTestKillCreature(otherWcid);
                RunDeathHook(otherWcid);
                QueueOf(p).RunActions();

                Assert.AreEqual(0, Solves(p, "QuestTracker:G:kill"), "a creature the guide does not list does not count");
            }, KillGuide());
        }
    }
}
