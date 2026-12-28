using System.Collections.Generic;

using ACE.Entity;
using ACE.Server.AutoTest;
using ACE.Server.QuestTracker;
using ACE.Server.QuestTracker.Portals;
using ACE.Server.Tests.QuestTracker;
using ACE.Server.Tests.QuestTracker.Portals;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.AutoTest
{
    /// <summary>
    /// Which realm <c>goto step</c> resolves a step's place from: realm 0 first, the guide's realm when the step's object or place lives there
    /// (live gate 2026-12-12: a player in realm 1 after the Unbidden Door found Holtburg empty).
    /// </summary>
    [TestClass]
    public class AutoTestStepOriginTests
    {
        private const uint Wcid = 555;
        private static readonly uint HoltCell = Fx.OutCell(Fx.Holtburg);
        private static readonly uint IslandCell = Fx.OutCell(Fx.Shoushi);

        private static uint Inst(ushort realm) => Position.InstanceIDFromVars(realm, 0, false);

        private static QuestPinPlanner Planner(IWcidPlacements placements, System.Func<ushort, ushort, bool> keepsBase = null)
            => new(new QuestPinResolver(() => Fx.Graph(), new RouteCache(), () => false), Fx.IsDungeon, placements, null, keepsBase);

        private static FakePlacements Placed(params WcidPlacement[] rows)
        {
            var p = new FakePlacements();
            p.Map[Wcid] = new List<WcidPlacement>(rows);
            return p;
        }

        private static QuestGuide NpcGuide(int realm) => Guide("G", new[] { Step("s", Manual(), npc: (int)Wcid) }, realm: realm);

        private static QuestGuide PinGuide(QuestLocation pin, int realm) => Guide("G", new[] { Step("s", Manual(), pin: pin) }, realm: realm);

        private static Position Player(ushort realm) => Fx.Pos(HoltCell, realm: realm);

        private static Position Resolve(FakePlacements placements, QuestGuide g, Position player, System.Func<ushort, ushort, bool> keepsBase = null)
            => AutoTestStepOrigin.Resolve(Planner(placements, keepsBase), placements, g, g.Steps[0], player, out _);

        [TestMethod]
        public void ABaseNpc_OfARealm0Guide_IsInRealm0_WhereverThePlayerStands()
        {
            var p = Placed(new WcidPlacement(HoltCell, 3, 3, 0));

            foreach (ushort standing in new ushort[] { 0, 1, 2 })
                Assert.AreEqual(Inst(0), Resolve(p, NpcGuide(0), Player(standing)).Instance, "standing in realm " + standing);
        }

        [TestMethod]
        public void ABaseNpc_OfARealm1Guide_WithNoRow_InThatRealm_StaysInRealm0()
        {
            // The Unbidden Door guides: realm 1 is where the dungeon is, their Holtburg and Shoushi steps are base-world.
            var p = Placed(new WcidPlacement(HoltCell, 3, 3, 0));

            foreach (ushort standing in new ushort[] { 0, 1 })
                Assert.AreEqual(Inst(0), Resolve(p, NpcGuide(1), Player(standing)).Instance, "standing in realm " + standing);
        }

        [TestMethod]
        public void ANpcWithABaseRowAndARowInTheGuidesRealm_OfARealm1Guide_IsInRealm1()
        {
            var p = Placed(new WcidPlacement(HoltCell, 3, 3, 0), new WcidPlacement(IslandCell, 9, 9, 0, 1));

            // Standing in the base row's own landblock too: the player's cell must not pull the answer back to the base copy.
            foreach (ushort standing in new ushort[] { 0, 1 })
                foreach (var cell in new[] { HoltCell, IslandCell })
                {
                    var at = Resolve(p, NpcGuide(1), Fx.Pos(cell, realm: standing));
                    Assert.AreEqual(Inst(1), at.Instance, "standing in realm " + standing + " cell " + cell.ToString("X8"));
                    Assert.AreEqual(9f, at.PositionX, "the realm row, not the base row");
                }
        }

        [TestMethod]
        public void OfARealm1Guide_TheNpcsOwnRealmRow_OutranksAGeneratorSpawnInThatRealm_EvenWithTheSmallerCell()
        {
            // Both rows are in realm 1; the generator's spawn place (Via) has the smaller cell (0x8C04 < 0xA9B4) but the wcid's own row keeps the pick.
            // A base row too, so the planner's pick is realm 0 and the realm rule below it is the one that answers.
            var p = Placed(new WcidPlacement(Fx.OutCell(0x1234), 1, 1, 0), new WcidPlacement(IslandCell, 4, 4, 0, 1, 1471), new WcidPlacement(HoltCell, 9, 9, 0, 1));

            Assert.AreEqual(9f, Resolve(p, NpcGuide(1), Player(0)).PositionX);
        }

        [TestMethod]
        public void ANpcWithABaseRowAndARowInAnotherRealm_StaysInRealm0()
        {
            // A row in some other realm (the local database has perf-scene copies of Holtburg NPCs) must not capture a step of a realm 1 guide.
            var p = Placed(new WcidPlacement(HoltCell, 3, 3, 0), new WcidPlacement(IslandCell, 9, 9, 0, 7));

            Assert.AreEqual(Inst(0), Resolve(p, NpcGuide(1), Player(1)).Instance);
            Assert.AreEqual(3f, Resolve(p, NpcGuide(1), Player(1)).PositionX);
        }

        [TestMethod]
        public void ARealmOnlyNpc_IsInItsRealm()
        {
            var p = Placed(new WcidPlacement(IslandCell, 9, 9, 0, 1));

            Assert.AreEqual(Inst(1), Resolve(p, NpcGuide(1), Player(0)).Instance);
            Assert.AreEqual(Inst(1), Resolve(p, NpcGuide(1), Player(1)).Instance);
        }

        [TestMethod]
        public void APinWithNoPlacedObject_InARealm1Guide_FollowsWhetherTheRealmKeepsTheLandblock()
        {
            var g = PinGuide(new AbsoluteLocation(IslandCell, 4, 5, 6, null), 1);
            var p = Placed();

            Assert.AreEqual(Inst(0), Resolve(p, g, Player(1), (realm, lb) => true).Instance, "realm 1 keeps the landblock: the base world");
            Assert.AreEqual(Inst(1), Resolve(p, g, Player(0), (realm, lb) => false).Instance, "realm 1 replaces the landblock: its content lives there");
            Assert.AreEqual(Inst(1), Resolve(p, g, Player(1), (realm, lb) => lb != Fx.Shoushi).Instance, "the rule is asked about the landblock the step is in");
            Assert.AreEqual(Inst(0), Resolve(p, g, Player(1), (realm, lb) => lb == Fx.Shoushi).Instance);
        }

        [TestMethod]
        public void APinThatAuthorsItsOwnRealm_KeepsIt_AndRealm0GuidesNeverAskTheRealmRule()
        {
            var own = PinGuide(new AbsoluteLocation(IslandCell, 4, 5, 6, 2), 1);
            Assert.AreEqual(Inst(2), Resolve(Placed(), own, Player(0), (r, lb) => false).Instance);

            var surface = PinGuide(new AbsoluteLocation(IslandCell, 4, 5, 6, null), 0);
            Assert.AreEqual(Inst(0), Resolve(Placed(), surface, Player(1), (r, lb) => false).Instance, "a guide with no realm is resolved from realm 0");
        }

        [TestMethod]
        public void PendingAndNoPlace_AreReportedNotGuessed()
        {
            var loading = Placed();
            loading.Loading.Add(Wcid);
            var at = AutoTestStepOrigin.Resolve(Planner(loading), loading, NpcGuide(1), NpcGuide(1).Steps[0], Player(1), out var pending);
            Assert.IsNull(at);
            Assert.IsTrue(pending);

            var g = Guide("G", new[] { Step("s", Manual()) }, realm: 1);
            at = AutoTestStepOrigin.Resolve(Planner(Placed()), Placed(), g, g.Steps[0], Player(1), out pending);
            Assert.IsNull(at, "a step with no npc and no pin has no place");
            Assert.IsFalse(pending);
        }
    }
}
