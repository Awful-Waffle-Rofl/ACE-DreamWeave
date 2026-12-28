using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.AutoTest;
using ACE.Server.Managers;
using ACE.Server.QuestTracker;
using ACE.Server.Tests.QuestStatus;
using ACE.Server.Tests.QuestTracker;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.AutoTest
{
    /// <summary>
    /// The handlers of kill, give, goto npc and goto set driven on a bare Player through <see cref="AutoTestSeams"/>: what replies, in what shape, and what
    /// the player's own state holds afterwards. The world database, the object factory and the pack are what the seams stand in for.
    /// </summary>
    [TestClass]
    public class AutoTestP1HandlerTests
    {
        [ClassInitialize]
        public static void ClassInit(TestContext _)
        {
            DefaultPropertyManager.LoadDefaultProperties();
            TestGameTables.EnsureInitialized();
        }

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "ephemeralPositions")]
        private static extern ref Dictionary<PositionType, Position> EphemeralPositions(WorldObject wo);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "positionCache")]
        private static extern ref Dictionary<PositionType, Position> PositionCache(WorldObject wo);

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "Dispatch")]
        private static extern void Dispatch(Player player, AutoTestCommand cmd);

        private static Player Bare(List<string> replies, AutoTestSeams seams)
        {
            var p = QuestStatusPlayerKit.BarePlayer();
            EphemeralPositions(p) = new Dictionary<PositionType, Position>();
            PositionCache(p) = new Dictionary<PositionType, Position>();
            p.AutoTestReplyHook = replies.Add;
            p.AutoTestHooks = seams;
            return p;
        }

        private static void Run(Player p, string line)
        {
            var parsed = AutoTestArgs.Parse(line.Split(' '));
            Assert.IsTrue(parsed.Ok, line + " : " + parsed.Error);
            Dispatch(p, parsed.Command);
        }

        private static Weenie W(uint wcid, WeenieType type, string name) => new Weenie
        {
            WeenieClassId = wcid,
            WeenieType = type,
            PropertiesString = name == null ? new Dictionary<PropertyString, string>() : new Dictionary<PropertyString, string> { [PropertyString.Name] = name },
        };

        private static Func<uint, Weenie> Weenies(params Weenie[] all) => wcid => all.FirstOrDefault(w => w.WeenieClassId == wcid);

        // ------------------------------------------------------------------ kill

        [TestMethod]
        public void Kill_UnknownWeenie_IsNoWeenie_AndKillsNothing()
        {
            var replies = new List<string>();
            var calls = 0;
            var p = Bare(replies, new AutoTestSeams { Weenie = Weenies(), KillOne = _ => { calls++; return true; } });

            Run(p, "#1 kill 555");

            Assert.AreEqual("@@T1 1 kill ERR noweenie wcid=555", replies.Single());
            Assert.AreEqual(0, calls);
        }

        [TestMethod]
        public void Kill_AFixtureOrNpcType_IsBadType_AndKillsNothing()
        {
            var replies = new List<string>();
            var calls = 0;
            var p = Bare(replies, new AutoTestSeams { Weenie = Weenies(W(7, WeenieType.Vendor, "Shopkeeper"), W(8, WeenieType.Portal, "Gate")), KillOne = _ => { calls++; return true; } });

            Run(p, "#1 kill 7");
            Run(p, "#2 kill 8 3");

            CollectionAssert.AreEqual(new[] { "@@T1 1 kill ERR badtype type=Vendor", "@@T1 2 kill ERR badtype type=Portal" }, replies);
            Assert.AreEqual(0, calls);
        }

        [TestMethod]
        public void Kill_N_RunsTheKillStepNTimes_AndRepliesOkWithTheName()
        {
            var replies = new List<string>();
            var seen = new List<uint>();
            var p = Bare(replies, new AutoTestSeams { Weenie = Weenies(W(100, WeenieType.Creature, "Drudge Skulker")), KillOne = w => { seen.Add(w.WeenieClassId); return true; } });

            Run(p, "#4 kill 100 n=3");

            Assert.AreEqual("@@T1 4 kill OK killed=3 name=Drudge%20Skulker", replies.Single());
            CollectionAssert.AreEqual(new uint[] { 100, 100, 100 }, seen);

            Run(p, "#5 kill 100");
            Assert.AreEqual("@@T1 5 kill OK killed=1 name=Drudge%20Skulker", replies.Last());
            Assert.AreEqual(4, seen.Count);
        }

        [TestMethod]
        public void Kill_AFailureStopsTheRun_AndIsAPartialWithWhatDiedSoFar()
        {
            var replies = new List<string>();
            var calls = 0;
            var p = Bare(replies, new AutoTestSeams { Weenie = Weenies(W(100, WeenieType.Cow, "Cow")), KillOne = _ => ++calls <= 2 });

            Run(p, "#6 kill 100 5");

            Assert.AreEqual("@@T1 6 kill ERR partial killed=2 name=Cow want=5", replies.Single());
            Assert.AreEqual(3, calls, "the third creature failed and nothing was tried after it");
        }

        [TestMethod]
        public void Kill_AWeenieWithNoName_RepliesWithoutAName()
        {
            var replies = new List<string>();
            var p = Bare(replies, new AutoTestSeams { Weenie = Weenies(W(100, WeenieType.Creature, null)), KillOne = _ => true });

            Run(p, "#1 kill 100 2");

            Assert.AreEqual("@@T1 1 kill OK killed=2", replies.Single());
        }

        // ------------------------------------------------------------------ give

        private static uint nextGuid = 0x7F0004A1;

        private static AutoTestSeams GiveSeams(Player[] holder, int freeSlots, Func<int, bool> placeOk, out List<WorldObject> placed)
        {
            var list = new List<WorldObject>();
            placed = list;
            var weenie = W(900, WeenieType.Generic, "Test Gem");

            return new AutoTestSeams
            {
                Weenie = Weenies(weenie),
                Create = w => new GenericObject(w, new ObjectGuid(nextGuid++)),
                FreeSlots = () => freeSlots,
                Place = item =>
                {
                    if (!placeOk(list.Count))
                        return false;

                    list.Add(item);
                    QuestStatusPlayerKit.PutInMainPack(holder[0], item);
                    return true;
                },
            };
        }

        [TestMethod]
        public void Give_Ok_CarriesTheNameLast_AndTheItemsAreInThePack()
        {
            var replies = new List<string>();
            var holder = new Player[1];
            var seams = GiveSeams(holder, 10, _ => true, out var placed);
            var p = holder[0] = Bare(replies, seams);

            Run(p, "#1 give 900 2");

            Assert.AreEqual("@@T1 1 give OK wcid=900 given=2 have=2 name=Test%20Gem", replies.Single());
            Assert.AreEqual(2, placed.Count);
            Assert.AreEqual(2, AutoTestAssert.ItemCount(p, p.EquippedObjects.Values, 900), "the pack holds what the reply says");
        }

        [TestMethod]
        public void Give_Partial_KeepsItsOldShape_NoName()
        {
            var replies = new List<string>();
            var holder = new Player[1];
            var seams = GiveSeams(holder, 10, count => count < 1, out _);
            var p = holder[0] = Bare(replies, seams);

            Run(p, "#1 give 900 3");

            Assert.AreEqual("@@T1 1 give ERR partial wcid=900 given=1 have=1", replies.Single());
        }

        [TestMethod]
        public void Give_NoSpace_AndUnknownWeenie_KeepTheirShape()
        {
            var replies = new List<string>();
            var holder = new Player[1];
            var seams = GiveSeams(holder, 1, _ => true, out var placed);
            var p = holder[0] = Bare(replies, seams);

            Run(p, "#1 give 900 3");
            Assert.AreEqual("@@T1 1 give ERR nospace need=3 free=1", replies.Last());
            Assert.AreEqual(0, placed.Count, "the whole grant or none of it");

            Run(p, "#2 give 901");
            Assert.AreEqual("@@T1 2 give ERR noweenie wcid=901", replies.Last());
        }

        // ------------------------------------------------------------------ goto npc

        private static Position At(uint cell) => new Position(cell, 5, 5, 0, 0, 0, 0, 1, Position.InstanceIDFromVars(0, 0, false));

        [TestMethod]
        public void GotoNpc_Ok_CarriesTheNameLast()
        {
            var replies = new List<string>();
            var placements = new FakePlacements();
            placements.Map[30991] = new List<WcidPlacement> { new WcidPlacement(0x01AD0010, 12.5f, 20f, 0.5f) };
            var dests = new List<Position>();
            var p = Bare(replies, new AutoTestSeams { Weenie = Weenies(W(30991, WeenieType.Creature, "Academy Greeter")), Placements = placements });
            p.AutoTestTeleportHook = dests.Add;
            p.Location = At(0x7202_0021);

            Run(p, "#1 goto npc 30991");

            Assert.AreEqual("@@T1 1 goto-npc OK cell=01AD0001 x=12.5 y=20 z=0.5 realm=0 n=1 i=0 name=Academy%20Greeter", replies.Single());
            Assert.AreEqual(1, dests.Count);
            Assert.AreEqual(0x01AD0001u, dests[0].Cell);
        }

        [TestMethod]
        public void GotoNpc_ABasePlacement_LandsInTheHomeInstance_NotTheRealmThePlayerStandsIn()
        {
            // Live gate 2026-12-12: after the Unbidden Door the player stands in realm 1 (instance 0x00010000), where Holtburg is empty.
            var replies = new List<string>();
            var placements = new FakePlacements();
            placements.Map[30991] = new List<WcidPlacement> { new WcidPlacement(0x01AD0010, 12.5f, 20f, 0.5f) };
            var dests = new List<Position>();
            var p = Bare(replies, new AutoTestSeams { Weenie = Weenies(W(30991, WeenieType.Creature, "Academy Greeter")), Placements = placements });
            p.AutoTestTeleportHook = dests.Add;
            p.Location = new Position(0x7202_0021, 5, 5, 0, 0, 0, 0, 1, Position.InstanceIDFromVars(1, 0, false));

            Run(p, "#1 goto npc 30991");

            Assert.AreEqual(1, dests.Count);
            Assert.AreEqual(Position.InstanceIDFromVars(0, 0, false), dests[0].Instance);
            Assert.AreEqual("0", replies.Single().Split(' ').First(t => t.StartsWith("realm=")).Substring("realm=".Length));
        }

        [TestMethod]
        public void GotoNpc_ARealmPlacement_KeepsItsOwnRealm()
        {
            var replies = new List<string>();
            var placements = new FakePlacements();
            placements.Map[30991] = new List<WcidPlacement> { new WcidPlacement(0x01AD0010, 12.5f, 20f, 0.5f, 5) };
            var dests = new List<Position>();
            var p = Bare(replies, new AutoTestSeams { Weenie = Weenies(W(30991, WeenieType.Creature, "Academy Greeter")), Placements = placements });
            p.AutoTestTeleportHook = dests.Add;
            p.Location = new Position(0x7202_0021, 5, 5, 0, 0, 0, 0, 1, Position.InstanceIDFromVars(1, 0, false));

            Run(p, "#1 goto npc 30991");

            Assert.AreEqual(Position.InstanceIDFromVars(5, 0, false), dests.Single().Instance);
            Assert.IsTrue(replies.Single().Split(' ').Contains("realm=5"), replies.Single());
        }

        [TestMethod]
        public void GotoNpc_ABaseRowAndARealmRow_PickByIndexCarryTheirOwnRealms_FromARealm1Player()
        {
            var placements = new FakePlacements();
            placements.Map[30991] = new List<WcidPlacement> { new WcidPlacement(0x01AD0010, 1f, 2f, 3f, 5), new WcidPlacement(0x01AD0010, 4f, 5f, 6f) };

            foreach (var (index, realm) in new[] { (0, 0), (1, 5) })
            {
                var replies = new List<string>();
                var dests = new List<Position>();
                var p = Bare(replies, new AutoTestSeams { Weenie = Weenies(W(30991, WeenieType.Creature, "Academy Greeter")), Placements = placements });
                p.AutoTestTeleportHook = dests.Add;
                p.Location = new Position(0x7202_0021, 5, 5, 0, 0, 0, 0, 1, Position.InstanceIDFromVars(1, 0, false));

                Run(p, "#1 goto npc 30991 " + index);

                Assert.AreEqual(Position.InstanceIDFromVars((ushort)realm, 0, false), dests.Single().Instance, "index " + index);
                Assert.IsTrue(replies.Single().Split(' ').Contains("realm=" + realm), replies.Single());
            }
        }

        [TestMethod]
        public void GotoLoc_WithNoRealm_GoesToRealm0_NotTheRealmThePlayerStandsIn_AndAGivenRealmIsKept()
        {
            foreach (var (line, realm) in new[] { ("#1 goto loc 7F7F0001 1 2 3", 0), ("#1 goto loc 7F7F0001 1 2 3 7", 7) })
            {
                var replies = new List<string>();
                var dests = new List<Position>();
                var p = Bare(replies, new AutoTestSeams());
                p.AutoTestTeleportHook = dests.Add;
                p.Location = new Position(0x7202_0021, 5, 5, 0, 0, 0, 0, 1, Position.InstanceIDFromVars(1, 0, false));

                Run(p, line);

                Assert.AreEqual(Position.InstanceIDFromVars((ushort)realm, 0, false), dests.Single().Instance, line);
                Assert.IsTrue(replies.Single().Split(' ').Contains("realm=" + realm), replies.Single());
            }
        }

        [TestMethod]
        public void GotoStep_OfARealm1Guide_LandsInRealm0ForABaseNpc_AndInRealm1WhenTheNpcHasARowThere()
        {
            QuestGuide Realm1Guide() => Gd.Guide("G1", new[] { Gd.Step("s", Gd.Manual(), npc: 555) }, realm: 1);
            var placements = new FakePlacements();
            placements.Map[555] = new List<WcidPlacement> { new WcidPlacement(0x01AD0010, 1f, 2f, 3f) };
            var planner = new QuestPinPlanner(new ACE.Server.QuestTracker.Portals.QuestPinResolver(() => ACE.Server.Tests.QuestTracker.Portals.Fx.Graph(), new ACE.Server.QuestTracker.Portals.RouteCache(), () => false),
                ACE.Server.Tests.QuestTracker.Portals.Fx.IsDungeon, placements);

            foreach (var withRealmRow in new[] { false, true })
            {
                if (withRealmRow)
                    placements.Map[555].Add(new WcidPlacement(0x01AD0010, 7f, 8f, 9f, 1));

                var replies = new List<string>();
                var dests = new List<Position>();
                var p = Bare(replies, new AutoTestSeams { Weenie = Weenies(W(555, WeenieType.Creature, "Edda")), Placements = placements, Planner = planner, Guide = id => id == "G1" ? Realm1Guide() : null });
                p.AutoTestTeleportHook = dests.Add;
                p.Location = new Position(0x7202_0021, 5, 5, 0, 0, 0, 0, 1, Position.InstanceIDFromVars(1, 0, false));

                Run(p, "#1 goto step G1 s");

                var realm = withRealmRow ? 1 : 0;
                Assert.AreEqual(Position.InstanceIDFromVars((ushort)realm, 0, false), dests.Single().Instance, "withRealmRow " + withRealmRow);
                Assert.IsTrue(replies.Single().Split(' ').Contains("realm=" + realm), replies.Single());
            }
        }

        /// <summary>
        /// goto step on the second step, "pages", which has two parts; the placed wcids are 555 "Edda" (x 1) and 556 "Aldo" (x 7). Returns the one
        /// reply and where the player was sent.
        /// </summary>
        private static (string Reply, List<Position> Dests) GotoPartsStep(int? stepNpc, int? firstPartNpc, int? secondPartNpc)
        {
            QuestGuidePart Part(string id, int? npc) => new QuestGuidePart(id, "Part " + id, npc, null, Array.Empty<QuestLocation>());

            var guide = Gd.Guide("G1", new[]
            {
                Gd.Step("first", Gd.Stamp("Start")),
                new QuestGuideStep("pages", "Step pages", Gd.All(Gd.Stamp("Page1"), Gd.Stamp("Page2")), stepNpc, null, Array.Empty<QuestLocation>(), false,
                    Parts: new[] { Part("a", firstPartNpc), Part("b", secondPartNpc) }),
            });
            var placements = new FakePlacements();
            placements.Map[555] = new List<WcidPlacement> { new WcidPlacement(0x01AD0010, 1f, 2f, 3f) };
            placements.Map[556] = new List<WcidPlacement> { new WcidPlacement(0x01AD0010, 7f, 8f, 9f) };
            var planner = new QuestPinPlanner(new ACE.Server.QuestTracker.Portals.QuestPinResolver(() => ACE.Server.Tests.QuestTracker.Portals.Fx.Graph(), new ACE.Server.QuestTracker.Portals.RouteCache(), () => false),
                ACE.Server.Tests.QuestTracker.Portals.Fx.IsDungeon, placements);

            var replies = new List<string>();
            var dests = new List<Position>();
            var p = Bare(replies, new AutoTestSeams
            {
                Weenie = Weenies(W(555, WeenieType.Creature, "Edda"), W(556, WeenieType.Creature, "Aldo")),
                Placements = placements,
                Planner = planner,
                Guide = id => id == "G1" ? guide : null,
            });
            p.AutoTestTeleportHook = dests.Add;
            p.Location = At(0x7202_0021);

            Run(p, "#1 goto step G1 pages");

            return (replies.Single(), dests);
        }

        [TestMethod]
        public void GotoStep_WithNoPlaceOfItsOwn_GoesToTheFirstPartThatHasOne_AndNamesIt()
        {
            var (reply, dests) = GotoPartsStep(stepNpc: null, firstPartNpc: null, secondPartNpc: 556);

            var words = reply.Split(' ');
            Assert.IsTrue(words.Contains("OK"), reply);
            Assert.AreEqual(7f, dests.Single().PositionX, reply);
            Assert.IsTrue(words.Contains("idx=1"), "idx stays the step's: " + reply);
            Assert.IsTrue(words.Contains("name=Aldo"), reply);

            (reply, dests) = GotoPartsStep(stepNpc: null, firstPartNpc: 555, secondPartNpc: 556);
            Assert.AreEqual(1f, dests.Single().PositionX, "list order: " + reply);
            Assert.IsTrue(reply.Split(' ').Contains("name=Edda"), reply);
        }

        [TestMethod]
        public void GotoStep_WithItsOwnNpc_GoesThere_WhateverItsPartsSay()
        {
            var (reply, dests) = GotoPartsStep(stepNpc: 555, firstPartNpc: 556, secondPartNpc: 556);

            Assert.AreEqual(1f, dests.Single().PositionX, reply);
            Assert.IsTrue(reply.Split(' ').Contains("name=Edda"), reply);
        }

        [TestMethod]
        public void GotoStep_WithNoPlaceAnywhereInItsParts_IsStillNoPlacement()
        {
            var (reply, dests) = GotoPartsStep(stepNpc: null, firstPartNpc: null, secondPartNpc: null);

            Assert.AreEqual("@@T1 1 goto-step ERR noplacement idx=1", reply);
            Assert.AreEqual(0, dests.Count, reply);
        }

        [TestMethod]
        public void GotoNpc_ANpcWithNoName_RepliesWithoutAName()
        {
            var replies = new List<string>();
            var placements = new FakePlacements();
            placements.Map[31000] = new List<WcidPlacement> { new WcidPlacement(0x01AD0010, 1f, 2f, 3f) };
            var p = Bare(replies, new AutoTestSeams { Weenie = Weenies(W(31000, WeenieType.Creature, null)), Placements = placements });
            p.AutoTestTeleportHook = _ => { };
            p.Location = At(0x7202_0021);

            Run(p, "#1 goto npc 31000");

            Assert.AreEqual("@@T1 1 goto-npc OK cell=01AD0001 x=1 y=2 z=3 realm=0 n=1 i=0", replies.Single());
        }

        // ------------------------------------------------------------------ goto set: a cold landblock is PEND, not a wait on the database

        [TestMethod]
        public void GotoSet_ColdLandblock_RepliesPend_ThenTeleportsOnceItsSpotsAreIn()
        {
            var replies = new List<string>();
            var ready = false;
            var guide = Guide("G", new[] { Step("enter", EnterDet("zone")) }, complete: Stamp("Never"),
                sets: new Dictionary<string, IReadOnlyList<ushort>> { ["zone"] = new ushort[] { 0x1234 } });
            var dests = new List<Position>();
            var p = Bare(replies, new AutoTestSeams
            {
                Spots = (ushort lb, int realm, out IReadOnlyList<AutoTestSpot> spots) =>
                {
                    spots = ready ? new[] { new AutoTestSpot((uint)lb << 16 | 0x0100, 1, 2, 3, 1) } : null;
                    return ready;
                },
            });
            p.AutoTestTeleportHook = dests.Add;

            var prior = QuestGuideCatalog.Current;

            try
            {
                QuestGuideCatalog.SetCurrent(Catalog(guide));

                Run(p, "#1 goto set G zone");
                Assert.AreEqual("@@T1 1 goto-set PEND", replies.Last());
                Assert.AreEqual(0, dests.Count, "a pending lookup teleports nowhere");

                ready = true;
                Run(p, "#2 goto set G zone");
                StringAssert.StartsWith(replies.Last(), "@@T1 2 goto-set OK cell=12340100 ");
                Assert.AreEqual(1, dests.Count);
            }
            finally
            {
                QuestGuideCatalog.SetCurrent(prior);
            }
        }
    }
}
