using System;
using System.Collections.Generic;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity;
using ACE.Server.Entity;
using ACE.Server.WorldEvents;
using ACE.Server.WorldEvents.Battle;
using ACE.Server.WorldEvents.Defs;
using ACE.Server.WorldObjects;

namespace ACE.Server.Tests
{
    /// <summary>World Events Battle P3: the mirrored six-portal layout over fake landscapes (no dat, no PropertyManager, no landblock).</summary>
    [TestClass]
    public class WorldEventBattleLayoutTests
    {
        private sealed class FakeLand : IWorldEventLandscape
        {
            public Func<double, double, bool> Ok = (x, y) => true;
            public List<AreaObstacle> Obstacles = new List<AreaObstacle>();

            public IReadOnlyList<AreaObstacle> ObstaclesNear(double globalX, double globalY, double radius, double ignoreRadius) =>
                Obstacles.Where(o => o.Radius > ignoreRadius).Select(o => new AreaObstacle(o.X - globalX, o.Y - globalY, o.Radius, o.Kind)).ToList();

            public bool GroundOk(double globalX, double globalY) => Ok(globalX, globalY);
            public float? TerrainZ(double globalX, double globalY) => 50f;
        }

        private static readonly ClearAreaDef Def = new ClearAreaDef();

        private static AreaObstacle TreeAt(double bearing, double distance)
        {
            var (x, y) = WorldEventSpawnArea.At(bearing, distance);
            return new AreaObstacle(x, y, 1.5, "tree");
        }

        private static List<double> Bearings(WorldEventAreaPlan p) => p.Portals.Select(s => s.Bearing).OrderBy(b => b).ToList();

        [TestMethod]
        public void OpenGround_PlacesAllSix_LargeAt270And90_MediumsThirtyAround()
        {
            var plan = WorldEventBattleLayout.Plan(27, Def, new List<AreaObstacle>(), null);

            Assert.IsTrue(plan.Ok, plan.Why);
            Assert.AreEqual(6, plan.Portals.Count);
            Assert.AreEqual(0, plan.Skipped);
            CollectionAssert.AreEqual(new double[] { 60, 90, 120, 240, 270, 300 }, Bearings(plan));
            Assert.IsTrue(plan.Portals.All(p => p.Radius == 27 && !p.Moved), "no portal is moved or off the radius");

            var large = plan.Portals.Where(p => p.Role == PortalRole.Large).Select(p => p.Bearing).OrderBy(b => b).ToList();
            CollectionAssert.AreEqual(new double[] { 90, 270 }, large);
            Assert.AreEqual(4, plan.Portals.Count(p => p.Role == PortalRole.Medium));
        }

        [TestMethod]
        public void OpenGround_LayoutIsMirroredAcrossTheNorthSouthAxis()
        {
            var plan = WorldEventBattleLayout.Plan(24, Def, new List<AreaObstacle>(), null);
            var points = plan.Portals.Select(p => WorldEventSpawnArea.At(p.Bearing, p.Radius)).ToList();

            foreach (var (x, y) in points)
                Assert.IsTrue(points.Any(q => Math.Abs(q.X + x) < 1e-9 && Math.Abs(q.Y - y) < 1e-9), $"({x:0.###}, {y:0.###}) has no mirror (x -> -x)");
        }

        [TestMethod]
        public void OneMediumBlocked_ItsMirrorIsDroppedToo_FourRemain()
        {
            // a tree on the 300 degree medium: its mirror across the N-S axis (60) goes with it; 240 and 120 stay
            var plan = WorldEventBattleLayout.Plan(27, Def, new List<AreaObstacle> { TreeAt(300, 27) }, null);

            Assert.IsTrue(plan.Ok, plan.Why);
            Assert.AreEqual(4, plan.Portals.Count);
            CollectionAssert.AreEqual(new double[] { 90, 120, 240, 270 }, Bearings(plan));
            Assert.AreEqual(2, plan.Skipped, "one blocked, one dropped");
            Assert.IsTrue(plan.Notes.Any(n => n.Contains("mirror", StringComparison.Ordinal)), string.Join(" | ", plan.Notes));
        }

        [TestMethod]
        public void BothMediumPairsBlocked_OnlyTheTwoLargeRemain()
        {
            var plan = WorldEventBattleLayout.Plan(27, Def, new List<AreaObstacle> { TreeAt(300, 27), TreeAt(120, 27) }, null);

            Assert.IsTrue(plan.Ok, plan.Why);
            CollectionAssert.AreEqual(new double[] { 90, 270 }, Bearings(plan));
        }

        [TestMethod]
        public void MirroredMediumBlockedInstead_StillDropsBothOfThePair()
        {
            var plan = WorldEventBattleLayout.Plan(27, Def, new List<AreaObstacle> { TreeAt(120, 27) }, null);

            Assert.IsTrue(plan.Ok, plan.Why);
            CollectionAssert.AreEqual(new double[] { 60, 90, 270, 300 }, Bearings(plan));
        }

        [TestMethod]
        public void MediumInWater_IsDroppedWithItsMirror()
        {
            // water around the 240 medium only
            var (wx, wy) = WorldEventSpawnArea.At(240, 27);
            var plan = WorldEventBattleLayout.Plan(27, Def, new List<AreaObstacle>(), (x, y) => Math.Sqrt((x - wx) * (x - wx) + (y - wy) * (y - wy)) > 4);

            Assert.IsTrue(plan.Ok, plan.Why);
            CollectionAssert.AreEqual(new double[] { 60, 90, 270, 300 }, Bearings(plan));
        }

        [TestMethod]
        public void LargeBlocked_RefusesTheAnchor_EachSide()
        {
            foreach (var bearing in new[] { 270.0, 90.0 })
            {
                var plan = WorldEventBattleLayout.Plan(27, Def, new List<AreaObstacle> { TreeAt(bearing, 27) }, null);

                Assert.IsFalse(plan.Ok, $"large at {bearing} blocked");
                StringAssert.Contains(plan.Why, "required portal");
            }
        }

        [TestMethod]
        public void LargeBlockedByPathObstacle_RefusesTheAnchor()
        {
            // a boulder between the west large portal and the centre
            var plan = WorldEventBattleLayout.Plan(27, Def, new List<AreaObstacle> { new AreaObstacle(-13, 0, 2.5, "building") }, null);

            Assert.IsFalse(plan.Ok);
        }

        [TestMethod]
        public void Large_IsNeverShifted_ABlockedOneIsNotMovedAside()
        {
            var plan = WorldEventBattleLayout.Plan(27, Def, new List<AreaObstacle> { TreeAt(270, 27) }, null);

            Assert.IsFalse(plan.Ok);
            Assert.IsFalse(plan.Portals.Any(p => p.Role == PortalRole.Large && p.Moved));
        }

        [TestMethod]
        public void SidesAreTwiceTheRadiusApart_AndInsideTheChaseLimit_AcrossTheRange()
        {
            for (var r = WorldEventBattleLayout.MinRadius; r <= WorldEventBattleLayout.MaxRadius; r += 2.5)
            {
                var plan = WorldEventBattleLayout.Plan(r, Def, new List<AreaObstacle>(), null);
                Assert.IsTrue(plan.Ok, $"R={r}: {plan.Why}");

                var large = plan.Portals.Where(p => p.Role == PortalRole.Large).Select(p => WorldEventSpawnArea.At(p.Bearing, p.Radius)).ToList();
                var apart = Math.Sqrt(Math.Pow(large[0].X - large[1].X, 2) + Math.Pow(large[0].Y - large[1].Y, 2));

                Assert.AreEqual(2 * r, apart, 1e-6, $"R={r}");
                Assert.IsTrue(apart < 96, $"R={r}: {apart} m apart is not under the chase limit");
                Assert.AreEqual(2 * r, WorldEventBattleLayout.SideSeparation(r));
            }

            Assert.AreEqual(96.0, WorldEventBattleLayout.MaxChaseMetres, "tracks Creature.MaxChaseRange");
            Assert.AreEqual((double)Creature.MaxChaseRange, WorldEventBattleLayout.MaxChaseMetres);
            Assert.IsTrue(WorldEventBattleLayout.SideSeparation(WorldEventBattleLayout.MaxRadius) < WorldEventBattleLayout.MaxChaseMetres);
        }

        [TestMethod]
        public void Radius_OutsideTwentyToThirty_IsRejected_InsideAccepted()
        {
            foreach (var bad in new[] { 19.99, 30.01, 0, -27, 96, double.NaN, double.PositiveInfinity })
            {
                Assert.IsNotNull(WorldEventBattleLayout.Validate(bad), $"R={bad}");
                Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => WorldEventBattleLayout.Requests(bad));

                var plan = WorldEventBattleLayout.Plan(bad, Def, new List<AreaObstacle>(), null);
                Assert.IsFalse(plan.Ok, $"R={bad}");
                Assert.AreEqual(0, plan.Portals.Count);
            }

            foreach (var good in new[] { 20.0, 27, 30 })
                Assert.IsNull(WorldEventBattleLayout.Validate(good), $"R={good}");

            Assert.IsNull(WorldEventBattleLayout.Validate(WorldEventBattleLayout.DefaultRadius));
        }

        [TestMethod]
        public void Requests_AreTheDocumentedSix_WithMediumsAtLeastTheMinimumGapFromTheirLarge()
        {
            var r = WorldEventBattleLayout.Requests(27);

            Assert.AreEqual(6, r.Count);
            Assert.AreEqual(2, r.Count(x => x.Required && x.Role == PortalRole.Large));
            Assert.IsTrue(r.All(x => !x.Shiftable && x.Radius == 27));
            Assert.IsTrue(WorldEventBattleLayout.MediumOffsetDegrees >= WorldEventSpawnArea.MinPortalSeparationDegrees);

            // each pair id groups exactly two requests that sit opposite each other
            foreach (var group in r.GroupBy(x => x.PairId))
            {
                var pair = group.ToList();
                Assert.AreEqual(2, pair.Count, $"pair {group.Key}");
                // mirror images across the N-S axis: b and 360 - b
                Assert.AreEqual(0.0, WorldEventSpawnArea.AngleDiff(pair[0].Bearing, -pair[1].Bearing), 1e-9, $"pair {group.Key}");
            }
        }

        [TestMethod]
        public void Search_MovesToTheNearestAnchorWhereBothLargeStand_OrRefuses()
        {
            // a building at the asked anchor's west large spot (global 1000,2000 -> 973,2000); the search must move off it
            var land = new FakeLand();
            land.Obstacles.Add(new AreaObstacle(973, 2000, 3, "building"));

            var ok = WorldEventBattleLayout.TrySearch(land, 1000, 2000, 27, Def, out var plan, out var ax, out var ay, out var why);

            Assert.IsTrue(ok, why);
            Assert.IsTrue(plan.Ok);
            Assert.IsTrue(Math.Abs(ax - 1000) + Math.Abs(ay - 2000) > 0, "the anchor moved");
            Assert.AreEqual(0, plan.Portals.Count(p => p.Role == PortalRole.Large && p.Moved));

            // nothing walkable anywhere: refused with the asked spot's reason
            var water = new FakeLand { Ok = (x, y) => false };
            ok = WorldEventBattleLayout.TrySearch(water, 1000, 2000, 27, Def, out plan, out ax, out ay, out why);

            Assert.IsFalse(ok);
            Assert.AreEqual(1000, ax);
            Assert.AreEqual(2000, ay);
            Assert.IsFalse(string.IsNullOrEmpty(why));
        }

        [TestMethod]
        public void CheckAt_UsesGlobalGroundAndObstacles()
        {
            var land = new FakeLand { Ok = (x, y) => x > 1000 - 20 };   // water west of the west large portal's spot (x = 973)
            var plan = WorldEventBattleLayout.CheckAt(land, 1000, 2000, 27, Def);

            Assert.IsFalse(plan.Ok, "the west large stands in water");

            plan = WorldEventBattleLayout.CheckAt(new FakeLand(), 1000, 2000, 27, Def);
            Assert.IsTrue(plan.Ok, plan.Why);
            Assert.AreEqual(6, plan.Portals.Count);
        }

        [TestMethod]
        public void MinPortalsDoesNotApply_BothMediumPairsBlocked_StillOkWithTwo_AndTheCallersDefIsUntouched()
        {
            var strict = new ClearAreaDef { MinPortals = 4 };
            var plan = WorldEventBattleLayout.Plan(27, strict, new List<AreaObstacle> { TreeAt(300, 27), TreeAt(120, 27) }, null);

            Assert.IsTrue(plan.Ok, plan.Why);
            Assert.AreEqual(2, plan.Portals.Count);
            CollectionAssert.AreEqual(new double[] { 90, 270 }, Bearings(plan));
            Assert.AreEqual(4, strict.MinPortals, "the caller's def is not mutated");
        }

        [TestMethod]
        public void FailureTexts_NeverMentionKnights()
        {
            var failures = new List<WorldEventAreaPlan>
            {
                WorldEventBattleLayout.Plan(27, Def, new List<AreaObstacle> { new AreaObstacle(0, 0, 3, "building") }, null),          // the centre
                WorldEventBattleLayout.Plan(27, Def, new List<AreaObstacle>(), (x, y) => y > 3),                                       // water at the centre
                WorldEventBattleLayout.Plan(27, Def, new List<AreaObstacle> { TreeAt(270, 27) }, null),                                 // a large on a tree
                WorldEventBattleLayout.Plan(27, Def, new List<AreaObstacle> { new AreaObstacle(-13, 0, 2.5, "building") }, null),      // on a large's path
                WorldEventBattleLayout.Plan(27, Def, new List<AreaObstacle>(), (x, y) => x > -10),                                      // water on a large's path
                WorldEventBattleLayout.Plan(27, Def, new List<AreaObstacle> { TreeAt(300, 27) }, null),                                 // a dropped mirror (still Ok)
            };

            foreach (var plan in failures)
            {
                var text = (plan.Why ?? "") + " " + string.Join(" ", plan.Notes);
                Assert.IsFalse(text.Contains("knight", StringComparison.OrdinalIgnoreCase), text);
            }

            Assert.IsFalse(failures[0].Ok);
            Assert.IsFalse(failures[1].Ok);
            Assert.IsFalse(failures[2].Ok);
            Assert.IsFalse(failures[3].Ok);
            Assert.IsFalse(failures[4].Ok);
            Assert.IsTrue(failures[5].Ok);
            StringAssert.Contains(failures[0].Why, "centre");
        }

        [TestMethod]
        public void FailedPlan_CarriesNoPartialPortals()
        {
            // a medium pair blocked AND the east large blocked: the anchor fails and nothing asymmetric escapes
            var plan = WorldEventBattleLayout.Plan(27, Def, new List<AreaObstacle> { TreeAt(300, 27), TreeAt(90, 27) }, null);

            Assert.IsFalse(plan.Ok);
            Assert.AreEqual(0, plan.Portals.Count);
            Assert.AreEqual(0, WorldEventSpawnArea.SpotOffsets(plan.Portals).Count);
        }

        // ---- the start-spot rule over a real composition ---------------------------------------------------------------

        // An outdoor anchor: landblock 0xA9B4, cell 0x0019, local (84, 7).
        private static Position Anchor() => new Position(0xA9B40019, 84f, 7f, 10f, 0f, 0f, 0f, 1f, 0);

        private static WorldEventComposition Compose(Position anchor)
        {
            var goal = new GoalDef { Id = "battle_test" };
            var source = new SourceThemeDef { Id = "ambush", DisplayName = "Ambush", CompatibleGoals = new List<string> { goal.Id } };
            var family = new FamilyDef { Id = "f", DisplayName = "the F", BiomeTags = new List<string>(), Members = new List<FamilyMember>() };
            var reward = new RewardDef { Id = "standard", DisplayName = "Crate" };
            var anchorDef = new AnchorDef { Id = "here", DisplayName = "here", CellId = anchor.LandblockId.Raw, BiomeTags = new List<string>() };

            return new WorldEventComposition(source, new[] { family }, BossDef.None, goal, reward, anchorDef, anchor, WorldEventAxisStore.Empty);
        }

        [TestMethod]
        public void StartSpotRule_InvalidRadius_Refuses()
        {
            var rule = new WorldEventBattleStartSpotRule(() => new FakeLand(), 12);

            Assert.IsFalse(rule.TryResolve(Compose(Anchor()), null, out var error));
            StringAssert.Contains(error, "outside");
        }

        [TestMethod]
        public void StartSpotRule_OpenGround_PassesWithSixPortals_AnchorUnchanged()
        {
            var anchor = Anchor();
            var composition = Compose(anchor);
            var before = anchor.ToGlobal();

            Assert.IsTrue(new WorldEventBattleStartSpotRule(() => new FakeLand(), 27).TryResolve(composition, null, out var error), error);
            Assert.IsNull(error);
            Assert.IsNotNull(composition.AreaPlan);
            Assert.IsTrue(composition.AreaPlan.Ok);
            Assert.AreEqual(6, composition.AreaPlan.Portals.Count);
            Assert.AreEqual(before.X, composition.AnchorPosition.ToGlobal().X, 0.01);
            Assert.AreEqual(before.Y, composition.AnchorPosition.ToGlobal().Y, 0.01);
        }

        [TestMethod]
        public void StartSpotRule_BlockedLarge_MovesTheAnchorInPlace_AndLeavesAnOkPlan()
        {
            var anchor = Anchor();
            var composition = Compose(anchor);
            var g = anchor.ToGlobal();
            var land = new FakeLand();
            land.Obstacles.Add(new AreaObstacle(g.X - 27, g.Y, 3, "building"));   // on the west large's spot

            Assert.IsTrue(new WorldEventBattleStartSpotRule(() => land, 27).TryResolve(composition, null, out var error), error);

            var after = composition.AnchorPosition.ToGlobal();
            Assert.IsTrue(Math.Abs(after.X - g.X) + Math.Abs(after.Y - g.Y) > 1, "the anchor moved");
            Assert.IsNotNull(composition.AreaPlan);
            Assert.IsTrue(composition.AreaPlan.Ok);
            Assert.IsTrue(composition.AreaPlan.Portals.Count >= 2);
            Assert.AreEqual(50f, composition.AnchorPosition.PositionZ, "the height comes from the landscape");
        }

        [TestMethod]
        public void StartSpotRule_NoAnchorPasses_RefusesWithAnError()
        {
            var composition = Compose(Anchor());
            var land = new FakeLand { Ok = (x, y) => false };

            Assert.IsFalse(new WorldEventBattleStartSpotRule(() => land, 27).TryResolve(composition, null, out var error));
            StringAssert.Contains(error, "no clear ground");
            Assert.IsNull(composition.AreaPlan, "a refused start leaves no plan");
        }

        [TestMethod]
        public void StartSpotRule_TheNearestClearSpotIsAHouseCell_TheRuleTakesAnother()
        {
            var g = Anchor().ToGlobal();
            var land = new FakeLand();
            land.Obstacles.Add(new AreaObstacle(g.X - 27, g.Y, 3, "building"));   // on the west large's spot

            // a 12 m arena, so one house cell under the spot is well over the share
            WorldEventComposition SmallArena()
            {
                var whole = Compose(Anchor());
                var source = new SourceThemeDef { Id = "ambush", DisplayName = "Ambush", RewardRadius = 12f, CompatibleGoals = whole.Source.CompatibleGoals };

                return new WorldEventComposition(source, whole.Families, BossDef.None, whole.Goal, new RewardDef { Id = "standard", DisplayName = "Crate" },
                    whole.Anchor, Anchor(), WorldEventAxisStore.Empty);
            }

            var free = SmallArena();
            Assert.IsTrue(new WorldEventBattleStartSpotRule(() => land, 27, null, _ => false).TryResolve(free, null, out var error), error);

            var house = free.AnchorPosition.LandblockId.Raw;
            var composition = SmallArena();
            Assert.IsTrue(new WorldEventBattleStartSpotRule(() => land, 27, null, cell => cell == house).TryResolve(composition, null, out error), error);

            Assert.IsNull(WorldEventHouseBarrier.StartRefusal(composition.AnchorPosition, 12f, cell => cell == house),
                $"{composition.AnchorPosition.ToLOCString()} is behind the house");
        }

        [TestMethod]
        public void StartSpotRule_NamesHouseBarriers_OnlyWhenTheyAreWhyNothingPassed()
        {
            var g = Anchor().ToGlobal();
            var land = new FakeLand();
            land.Obstacles.Add(new AreaObstacle(g.X - 27, g.Y, 3, "building"));   // the asked spot fails

            var rule = new WorldEventBattleStartSpotRule(() => land, 27, null, _ => true);   // every other spot is a house cell

            Assert.IsFalse(rule.TryResolve(Compose(Anchor()), null, out var error));
            StringAssert.Contains(error, "behind house barriers");

            // control: nothing passes with or without barriers
            land.Ok = (x, y) => false;
            Assert.IsFalse(rule.TryResolve(Compose(Anchor()), null, out error));
            StringAssert.StartsWith(error, "no clear ground");
            Assert.IsFalse(error.Contains("house", StringComparison.Ordinal), error);
        }

        [TestMethod]
        public void StartSpotRule_IndoorAnchor_PassesThroughUnchecked_WithoutReadingTheLandscape()
        {
            var indoor = new Position(0x01D90105, 10f, 10f, 0f, 0f, 0f, 0f, 1f, 0);
            Assert.IsTrue(indoor.Indoors, "the test position is indoors");

            var composition = Compose(indoor);
            var rule = new WorldEventBattleStartSpotRule(() => throw new InvalidOperationException("an indoor anchor reads no landscape"), 27);

            Assert.IsTrue(rule.TryResolve(composition, null, out var error), error);
            Assert.IsNull(composition.AreaPlan);
        }

        [TestMethod]
        public void StartSpotRule_FoundSpotOutsideTheWorldGrid_Refuses()
        {
            // the anchor sits at global x = 2 (landblock 0); only spots west of x = -27 have ground, so the search lands off the grid
            var edge = new Position(0x00B40019, 2f, 84f, 10f, 0f, 0f, 0f, 1f, 0);
            var composition = Compose(edge);
            var land = new FakeLand { Ok = (x, y) => x < 0 };

            Assert.IsFalse(new WorldEventBattleStartSpotRule(() => land, 27).TryResolve(composition, null, out var error));
            StringAssert.Contains(error, "outside the world grid");
            Assert.IsNull(composition.AreaPlan);
            Assert.AreEqual(2.0, composition.AnchorPosition.ToGlobal().X, 0.01, "the anchor is left where it was");
        }
    }
}
