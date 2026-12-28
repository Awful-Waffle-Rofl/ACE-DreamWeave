using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

using ACE.Entity;
using ACE.Server.Entity;
using ACE.Server.WorldEvents;
using ACE.Server.WorldEvents.Defs;
using ACE.Server.WorldEvents.Hold;
using ACE.Server.Tests.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// World Events stay out of house barriers. The rules are pure over a "is this cell a house cell" function; the two tests
    /// that use the live lookup name cells present in both the client dat and HouseCell.HouseCells, so they read the same
    /// with or without dats. The real TryStart refusal is in WorldEventRandomStartFallbackTests.
    /// </summary>
    [TestClass]
    public class WorldEventHouseBarrierTests
    {
        // The mansion at 0x3ED0 (HouseCell.MansionCells): four yard cells, x 96..144, y 72..120.
        private const uint Mansion = 0x3ED00000;
        private static readonly HashSet<uint> MansionYard = new HashSet<uint> { 0x3ED00024, 0x3ED00025, 0x3ED0002C, 0x3ED0002D };

        private static bool InMansionYard(uint cell) => MansionYard.Contains(cell);

        private static bool Never(uint cell) => false;

        private static Position At(uint landblock, float x, float y, float z = 10f)
        {
            var position = new Position(landblock | 1, x, y, z, 0, 0, 0, 1, 0);
            position.LandblockId = new LandblockId(position.GetOutdoorCell());
            return position;
        }

        private static bool Blocked(Position p) => WorldEventHouseBarrier.Blocks(p, InMansionYard);

        private static string Refusal(Position anchor, Func<uint, bool> isBarrierCell) =>
            WorldEventHouseBarrier.StartRefusal(anchor, 60f, isBarrierCell);

        [TestMethod]
        public void The_live_lookup_knows_a_yard_cell_from_a_town_cell()
        {
            Assert.IsTrue(WorldEventHouseBarrier.IsBarrierCell(0x3ED00024), "a mansion yard cell");
            Assert.IsFalse(WorldEventHouseBarrier.IsBarrierCell(0xA9B40019), "the Holtburg town drop");
        }

        [TestMethod]
        public void Blocks_reads_the_cell_under_the_point_not_the_stale_cell_id()
        {
            var moved = At(Mansion, 10f, 10f);
            Assert.IsFalse(Blocked(moved));

            moved.PositionX = 120f;
            moved.PositionY = 96f;

            Assert.IsTrue(Blocked(moved));
            Assert.IsFalse(WorldEventHouseBarrier.Blocks(null, InMansionYard));
        }

        [TestMethod]
        public void ArenaShare_counts_the_disc_across_landblock_edges()
        {
            var centre = At(Mansion, 120f, 96f);

            Assert.AreEqual(0, WorldEventHouseBarrier.ArenaShare(centre, 60f, Never));
            Assert.AreEqual(1, WorldEventHouseBarrier.ArenaShare(centre, 60f, _ => true));

            // four 24 m cells in a 60 m disc
            Assert.AreEqual(0.20, WorldEventHouseBarrier.ArenaShare(centre, 60f, InMansionYard), 0.01);

            // a centre on the west edge of the block: the other half of the disc is the neighbouring landblock
            var edge = At(Mansion, 0.5f, 96f);
            var west = WorldEventHouseBarrier.ArenaShare(edge, 60f, cell => (cell >> 24) == 0x3D);

            Assert.AreEqual(0.48, west, 0.05);
        }

        [TestMethod]
        public void A_mansion_in_the_arena_refuses_the_start_and_one_house_cell_does_not()
        {
            var anchor = At(Mansion, 120f, 96f);

            var refusal = Refusal(anchor, InMansionYard);

            Assert.AreEqual("20% of the arena there is behind house barriers (limit 15%); pick a spot further from the houses", refusal);
            Assert.IsNull(Refusal(anchor, cell => cell == 0x3ED00024), "one cottage cell");
            Assert.IsNull(Refusal(anchor, Never));
            Assert.IsNull(Refusal(null, _ => true), "no anchor, nothing to judge");
        }

        [TestMethod]
        public void An_indoor_anchor_is_judged_by_its_own_cell()
        {
            var indoors = new Position(0x53600100, 10f, 10f, 0f, 0, 0, 0, 1, 0);

            Assert.AreEqual("that spot is inside a house barrier; pick a spot away from the houses",
                Refusal(indoors, cell => cell == 0x53600100));
            Assert.IsNull(Refusal(indoors, cell => cell == 0x53600101));
        }

        [TestMethod]
        public void ArenaRadius_is_the_themes_and_a_Battles_is_its_portal_radius_plus_twenty()
        {
            var anchor = At(Mansion, 10f, 10f);
            var theme = new SourceThemeDef { RewardRadius = 40f };
            var battle = new GoalDef { TypeKind = GoalType.Battle, Battle = new BattleDef { Radius = 27 } };

            Assert.AreEqual(40f, WorldEventHouseBarrier.ArenaRadius(theme, null, anchor));
            Assert.AreEqual(47f, WorldEventHouseBarrier.ArenaRadius(theme, battle, anchor));
            Assert.AreEqual(WorldEventHouseBarrier.FallbackArenaRadius, WorldEventHouseBarrier.ArenaRadius(null, null, anchor));
        }

        [TestMethod]
        public void FindOpenSpot_takes_the_nearest_ring_with_open_ground()
        {
            var from = At(Mansion, 100f, 96f);

            var open = WorldEventHouseBarrier.FindOpenSpot(from, p => !Blocked(p), _ => 0);

            Assert.IsNotNull(open);
            Assert.IsFalse(Blocked(open));
            // 4 m inside the yard's west edge, so the first 6 m ring already clears it
            Assert.AreEqual(WorldEventHouseBarrier.OpenSpotStep, open.DistanceTo(from), 0.01f);
            Assert.AreEqual(100f, from.PositionX, "the input is not moved");
        }

        [TestMethod]
        public void FindOpenSpot_picks_among_the_open_points_and_gives_up_with_none()
        {
            var from = At(Mansion, 100f, 96f);
            var counts = new List<int>();

            var first = WorldEventHouseBarrier.FindOpenSpot(from, p => !Blocked(p), n => { counts.Add(n); return 0; });
            var last = WorldEventHouseBarrier.FindOpenSpot(from, p => !Blocked(p), n => n - 1);

            Assert.IsTrue(counts.Single() > 1);
            Assert.AreNotEqual(first.Pos, last.Pos);
            Assert.IsNull(WorldEventHouseBarrier.FindOpenSpot(from, _ => false, _ => 0));
        }

        [TestMethod]
        public void TryKeepOutside_leaves_an_open_candidate_alone()
        {
            var candidate = At(Mansion, 10f, 10f);
            var original = candidate;

            Assert.IsTrue(WorldEventHouseBarrier.TryKeepOutside(ref candidate, false, Blocked, _ => true,
                _ => Assert.Fail("an open candidate is not re-snapped"), _ => 0));
            Assert.AreSame(original, candidate);
        }

        [TestMethod]
        public void TryKeepOutside_moves_a_blocked_candidate_and_snaps_it()
        {
            var candidate = At(Mansion, 100f, 96f);
            var snapped = new List<Position>();

            Assert.IsTrue(WorldEventHouseBarrier.TryKeepOutside(ref candidate, false, Blocked, _ => true, snapped.Add, _ => 0));

            Assert.IsFalse(Blocked(candidate));
            Assert.AreSame(candidate, snapped.Single());
        }

        [TestMethod]
        public void TryKeepOutside_refuses_when_no_usable_spot_exists()
        {
            var inside = At(Mansion, 100f, 96f);

            var candidate = inside;
            Assert.IsFalse(WorldEventHouseBarrier.TryKeepOutside(ref candidate, true, Blocked, _ => true, _ => { }, _ => 0), "indoor run");

            Assert.IsFalse(WorldEventHouseBarrier.TryKeepOutside(ref candidate, false, Blocked, _ => false, _ => { }, _ => 0), "nothing held");

            // the snap puts the moved point back behind the barrier
            Assert.IsFalse(WorldEventHouseBarrier.TryKeepOutside(ref candidate, false, Blocked, _ => true,
                p => { p.PositionX = 120f; p.PositionY = 96f; }, _ => 0));

            Assert.AreSame(inside, candidate);
        }

        [TestMethod]
        public void Caches_are_placed_round_an_open_centre_and_never_behind_a_barrier()
        {
            var anchor = At(Mansion, 100f, 96f);

            var centre = WorldEventRewardDelivery.OpenCacheCentre(anchor, Blocked, _ => { }, _ => 0);

            Assert.IsFalse(Blocked(centre));
            Assert.AreEqual(anchor.InstancedLandblock, centre.InstancedLandblock);

            var plan = WorldEventRewardDelivery.BuildPlacementPlan(centre, centre, _ => { });
            Assert.IsTrue(plan.Any(a => Blocked(a.Position)), "control: the unfiltered fallback rings reach into the yard");

            var filtered = WorldEventRewardDelivery.OutsideBarriers(plan, centre, Blocked).ToList();
            Assert.IsTrue(filtered.Count > 0);
            Assert.IsFalse(filtered.Any(a => Blocked(a.Position)));
        }

        [TestMethod]
        public void Caches_keep_the_whole_plan_when_there_is_no_open_centre()
        {
            var anchor = At(Mansion, 100f, 96f);
            Func<Position, bool> everywhere = _ => true;

            var centre = WorldEventRewardDelivery.OpenCacheCentre(anchor, everywhere, _ => { }, _ => 0);
            Assert.AreSame(anchor, centre);

            var plan = WorldEventRewardDelivery.BuildPlacementPlan(centre, centre, _ => { });
            Assert.AreEqual(plan.Count, WorldEventRewardDelivery.OutsideBarriers(plan, centre, everywhere).Count());
        }

        [TestMethod]
        public void A_share_chest_that_would_land_in_a_house_uses_the_cache_position_instead()
        {
            // indoor cells, so FrontOf needs no landscape: 0x53600100 is an apartment cell, 0x01000100 is not a house
            var inHouse = new Position(0x53600100, 10f, 10f, 0f, 0, 0, 0, 1, 0);
            var elsewhere = new Position(0x01000100, 10f, 10f, 0f, 0, 0, 0, 1, 0);

            Assert.IsNull(WorldEventShareDelivery.FrontOf(inHouse, inHouse));
            Assert.IsNotNull(WorldEventShareDelivery.FrontOf(elsewhere, elsewhere), "control");
        }

        [TestMethod]
        public void ArenaRadius_reads_a_Hold_goals_participant_radius_when_set()
        {
            var anchor = At(Mansion, 10f, 10f);
            var theme = new SourceThemeDef { RewardRadius = 40f };
            var hold = new GoalDef { Id = "envoys", TypeKind = GoalType.Hold };

            WorldEventHoldSettings Stored(GoalDef goal, string value) => WorldEventHoldSettingsResolver.Resolve(goal,
                name => name == HoldKeys.PropertyPrefix + HoldKeys.ParticipantRadius ? value : null);

            Assert.AreEqual(120f, WorldEventHouseBarrier.ArenaRadius(theme, hold, anchor, g => Stored(g, "120")));
            Assert.AreEqual(40f, WorldEventHouseBarrier.ArenaRadius(theme, hold, anchor, g => Stored(g, null)), "unset: the theme's");
        }

        [TestMethod]
        public void A_landblock_whose_read_throws_is_read_once_and_logged_once()
        {
            var failed = new ConcurrentDictionary<uint, byte>();
            var reads = 0;
            var logged = new List<uint>();

            bool Read(uint cell) => WorldEventHouseBarrier.ReadBarrier(cell,
                _ => { reads++; throw new InvalidOperationException("bad record"); }, failed, (c, _) => logged.Add(c));

            // the fallback is the house cell table
            Assert.IsTrue(Read(0x3ED00024));
            Assert.IsTrue(Read(0x3ED00025));
            Assert.IsFalse(Read(0x3ED00001));

            Assert.AreEqual(1, reads);
            CollectionAssert.AreEqual(new[] { 0x3ED00024u }, logged);

            Assert.IsFalse(WorldEventHouseBarrier.ReadBarrier(0xA9B40019, _ => false, failed, (c, _) => logged.Add(c)));
            Assert.IsTrue(WorldEventHouseBarrier.ReadBarrier(0xA9B40019, _ => true, failed, (c, _) => logged.Add(c)), "other landblocks still read");
        }

        // ---- the knights' ring ---------------------------------------------------------------------------------------

        private static DecorDef Shrine(float dx, float dy) =>
            WorldEventHoldRules.ShrineDecor(new ShrineDef { Wcid = 1, Dx = dx, Dy = dy });

        private static Position OnRing(Position centre, float dx, float dy) => WorldEventSpawner.NpcPosition(centre, dx, dy, 0f, 0f);

        private static List<WorldEventHoldRules.RingOffset> Open(IReadOnlyList<WorldEventHoldRules.RingOffset> ring, DecorDef shrine,
            int? shrineCount, Position centre, Func<Position, bool> goodGround = null) =>
            WorldEventSpawner.OpenRing(ring, shrine, shrineCount, centre, Blocked, _ => true, goodGround ?? (_ => true), _ => 0);

        [TestMethod]
        public void OpenRing_passes_over_an_open_spot_on_bad_ground()
        {
            var centre = At(Mansion, 150f, 125f);
            var ring = WorldEventHoldRules.RingOffsets(3, 16);

            Position Third(List<WorldEventHoldRules.RingOffset> open) => OnRing(centre, open[2].Dx, open[2].Dy);

            var nearest = Third(Open(ring, null, null, centre));

            // the nearest open spot, and everything within 2 m of it, is on ground that fails the check
            bool Good(Position p) => p.DistanceTo(nearest) > 2f;

            var chosen = Third(Open(ring, null, null, centre, Good));
            Assert.IsTrue(Good(chosen), $"{chosen.ToLOCString()} is on the bad ground");
            Assert.IsFalse(Blocked(chosen));

            // no ground passes anywhere: still moved out of the barrier
            var anyway = Third(Open(ring, null, null, centre, _ => false));
            Assert.IsFalse(Blocked(anyway));
            Assert.AreEqual(0f, anyway.DistanceTo(nearest), 0.01f);
        }

        private sealed class Ground : IWorldEventLandscape
        {
            public bool Ok = true;
            public AreaObstacle[] Obstacles = Array.Empty<AreaObstacle>();

            public IReadOnlyList<AreaObstacle> ObstaclesNear(double globalX, double globalY, double radius, double ignoreRadius) => Obstacles;
            public bool GroundOk(double globalX, double globalY) => Ok;
            public float? TerrainZ(double globalX, double globalY) => 0f;
        }

        [TestMethod]
        public void KnightGround_refuses_water_or_slope_and_a_building_within_the_target_clearance()
        {
            var spot = At(Mansion, 150f, 96f);
            var def = new ClearAreaDef();   // target clearance 4 m

            bool Passes(Ground land) => WorldEventSpawner.KnightGround(land, def, spot);

            Assert.IsTrue(Passes(new Ground()));
            Assert.IsFalse(Passes(new Ground { Ok = false }));
            Assert.IsFalse(Passes(new Ground { Obstacles = new[] { new AreaObstacle(6, 0, 3, "building") } }), "3 m from its edge");
            Assert.IsTrue(Passes(new Ground { Obstacles = new[] { new AreaObstacle(8, 0, 3, "building") } }), "5 m from its edge");
        }

        [TestMethod]
        public void OpenRing_moves_a_blocked_knight_and_everything_laid_out_from_it()
        {
            var centre = At(Mansion, 150f, 125f);
            var ring = WorldEventHoldRules.RingOffsets(3, 16);
            var shrine = Shrine(3f, -1.5f);

            var blocked = ring.Select(r => Blocked(OnRing(centre, r.Dx, r.Dy))).ToArray();
            CollectionAssert.AreEqual(new[] { false, false, true }, blocked, "fixture: exactly the third knight point is in the yard");

            var open = Open(ring, shrine, null, centre);

            for (var i = 0; i < 2; i++)
            {
                Assert.AreEqual(ring[i].Dx, open[i].Dx);
                Assert.AreEqual(ring[i].Dy, open[i].Dy);
            }

            var knight = OnRing(centre, open[2].Dx, open[2].Dy);
            Assert.IsFalse(Blocked(knight));
            Assert.AreEqual(ring[2].YawDegrees, open[2].YawDegrees);

            var spot = WorldEventHoldRules.PlaceTargetDecor(new[] { open[2] }, new[] { shrine }).Single();
            var shrineAt = OnRing(centre, spot.Dx, spot.Dy);
            Assert.IsFalse(Blocked(shrineAt));
            Assert.IsTrue(shrineAt.DistanceTo(knight) <= (float)ProtectDef.DefaultShrineBindRange, $"{shrineAt.DistanceTo(knight):0.0} m");

            var wisps = WorldEventHoldRules.HealthWispOffsets(open[2], new HealthWispsDef { Wcid = 1 });
            Assert.IsTrue(wisps.Count > 0, "fixture: the knight has a wisp row");
            Assert.IsTrue(wisps.All(w => OnRing(centre, w.Dx, w.Dy).DistanceTo(knight) < 3f), "the wisps sit on the moved knight");
        }

        [TestMethod]
        public void OpenRing_moves_a_knight_whose_shrine_alone_is_blocked()
        {
            // one knight just east of the yard, its shrine 3 m to the west of it, inside
            var centre = At(Mansion, 145f, 96f);
            var ring = WorldEventHoldRules.RingOffsets(1, 16);
            var shrine = Shrine(-3f, 0f);

            Assert.IsFalse(Blocked(centre), "fixture: the knight point is open");

            var moved = Open(ring, shrine, null, centre).Single();
            var knight = OnRing(centre, moved.Dx, moved.Dy);

            Assert.IsTrue(moved.Dx != 0f || moved.Dy != 0f);
            Assert.IsFalse(Blocked(knight));

            var spot = WorldEventHoldRules.PlaceTargetDecor(new[] { moved }, new[] { shrine }).Single();
            Assert.IsFalse(Blocked(OnRing(centre, spot.Dx, spot.Dy)));

            var noShrine = Open(ring, shrine, 0, centre).Single();
            Assert.AreEqual(0f, noShrine.Dx, "a knight that gets no shrine stays");
            Assert.AreEqual(0f, noShrine.Dy);
        }

        // ---- generated adds ------------------------------------------------------------------------------------------

        [TestMethod]
        [DataRow(true, true, "remove")]
        [DataRow(false, true, "adopt")]
        [DataRow(false, false, "adopt,stray,remove")]
        public void SettleGeneratedAdd_removes_a_walled_add_and_never_adopts_it(bool walled, bool adopts, string expected)
        {
            var did = new List<string>();

            WorldEventSpawner.SettleGeneratedAdd(walled, () => { did.Add("adopt"); return adopts; }, () => did.Add("stray"), () => did.Add("remove"));

            Assert.AreEqual(expected, string.Join(",", did));
        }

        // ---- wiring: the live paths need a world, so the calls are pinned ------------------------------------------

        private const string Spawner = "Source/ACE.Server/WorldEvents/WorldEventSpawner.cs";
        private const string Delivery = "Source/ACE.Server/WorldEvents/WorldEventRewardDelivery.cs";

        private static void Pin(string file, string signature, string pattern)
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read(file), signature);

            StringAssert.Matches(body, new System.Text.RegularExpressions.Regex(pattern), $"{signature} in {file}");
        }

        [TestMethod]
        public void Creature_placement_keeps_the_candidate_outside_before_it_enters_the_world()
        {
            Pin(Spawner, "private bool TryPlace(",
                @"Snap\(candidate\);\s*if \(!WorldEventHouseBarrier\.TryKeepOutside\(ref candidate,[^;]*?p => WorldEventHouseBarrier\.Blocks\(p\),[^;]*?NextBarrierPick\)\)\s*\{\s*log\.Debug\([^\r\n]*\);\s*return false;\s*\}[\s\S]*?creature\.EnterWorld\(\)");
        }

        [TestMethod]
        public void The_knights_ring_is_opened_before_anything_is_laid_out_from_it()
        {
            Pin("Source/ACE.Server/WorldEvents/WorldEventSpawner.Hold.cs", "public void SpawnProtected(",
                @"var ring = OpenRing\(WorldEventHoldRules\.RingOffsets\(count, radius\), shrine, tuning\.Spawner\.ShrineCount, centre,\s*p => WorldEventHouseBarrier\.Blocks\(p\),[^;]*?p => KnightGround\(land, clearArea, p\), NextBarrierPick\);[\s\S]*?NpcPosition\(centre, ring\[i\]\.Dx[\s\S]*?HoldScene\(protect, ring,");
        }

        [TestMethod]
        public void A_generated_add_is_settled_on_whether_it_stands_behind_a_barrier()
        {
            Pin(Spawner, "public void AdoptGeneratedAdd(",
                @"var walled = WorldEventHouseBarrier\.Blocks\(wo\.Location\);[\s\S]*?SettleGeneratedAdd\(walled, \(\) => Adopt\(evt, wo,[\s\S]*?\(\) => remove = true\);[\s\S]*?if \(!remove\)\s*return;[\s\S]*?wo\.Destroy\(\)");
        }

        [TestMethod]
        public void The_start_check_uses_the_runs_own_arena_radius()
        {
            Pin("Source/ACE.Server/WorldEvents/WorldEventManager.cs", "private static bool TryBuildCandidate(",
                @"StartRefusal\(composition\.AnchorPosition,\s*WorldEventHouseBarrier\.ArenaRadius\(composition\.Source, composition\.Goal, composition\.AnchorPosition\)\)");
        }

        [TestMethod]
        public void Cache_placement_uses_the_open_centre_and_the_filtered_plan()
        {
            Pin(Delivery, "public static void SpawnCaches(",
                @"var centre = OpenCacheCentre\(anchor,[\s\S]*?BuildRing\(centre, count\)[\s\S]*?positions\[cacheIndex\], centre, cacheIndex");
            Pin(Delivery, "private static bool SpawnOne(",
                @"var plan = OutsideBarriers\(EnumeratePlacementPlan\(position, anchor, cacheIndex, SnapToTerrain\), anchor,");
        }
    }
}
