using System.Collections.Generic;
using System.Text.RegularExpressions;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.ThreadDungeons;
using ACE.Server.WorldEvents;
using ACE.Server.WorldEvents.Battle;
using ACE.Server.WorldEvents.Defs;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Battle World Event: the battlefield boundary. The perimeter the run builds (centre = anchor, radius = arena), what the
    /// target filter and the damage gate do with it, and the stamp the spawner applies before EnterWorld. Pure and seeded
    /// objects only; Spawn itself needs a live world, so its wiring is a source pin proven to discriminate.
    /// </summary>
    [TestClass]
    public class WorldEventBattlePerimeterTests
    {
        private const ushort Block = 0x5456;
        private const float ArenaRadius = 47f;

        private static Position Outdoor(float x, float y) => new Position(((uint)Block << 16) | 0x0001u, x, y, 10f, 0f, 0f, 0f, 1f, 0u);

        private static Position Indoor() => new Position(((uint)Block << 16) | 0x0105u, 100f, 96f, 10f, 0f, 0f, 0f, 1f, 0u);

        private static WorldEventArena ArenaAt(Position p, float radius = ArenaRadius) => new WorldEventArena(p, radius, radius / 2f);

        private static Creature Seeded<T>(Position at, PlayerKillerStatus status = PlayerKillerStatus.NPK) where T : Creature
        {
            var wo = OutdoorContentFilterTests.Seeded<T>();
            wo.PlayerKillerStatus = status;
            wo.Location = at;
            return wo;
        }

        [TestMethod]
        public void BuildsOnlyForABattleWithAnOutdoorArena()
        {
            var arena = ArenaAt(Outdoor(100f, 96f));

            Assert.IsNotNull(BattlePerimeter.Build(GoalType.Battle, arena));
            Assert.IsNull(BattlePerimeter.Build(GoalType.KillCount, arena), "every other goal gets none");
            Assert.IsNull(BattlePerimeter.Build(null, arena), "no goal");
            Assert.IsNull(BattlePerimeter.Build(GoalType.Battle, null), "no arena");
            Assert.IsNull(BattlePerimeter.Build(GoalType.Battle, ArenaAt(Indoor())), "an indoor anchor");
        }

        [TestMethod]
        public void ThePerimeter_IsCentredOnTheAnchor_WithTheArenaRadius_AndInertPlayerFields()
        {
            var anchor = Outdoor(100f, 96f);
            var p = BattlePerimeter.Build(GoalType.Battle, ArenaAt(anchor));

            Assert.AreEqual(OutdoorSiteGeometry.ToGlobalX(Block, 100.0), p.CentreGx, 1e-6);
            Assert.AreEqual(OutdoorSiteGeometry.ToGlobalY(Block, 96.0), p.CentreGy, 1e-6);
            Assert.AreEqual(ArenaRadius, p.Radius, 1e-6);
            Assert.IsFalse(p.Interior);
            Assert.AreEqual(0.0, p.DistanceOf(anchor), 1e-6);

            Assert.AreEqual(3.0, p.Settings.ContainmentMarginM);
            Assert.IsFalse(p.Settings.UnravelEnabled);
            Assert.IsFalse(p.Settings.BackstopEnabled);
            Assert.IsFalse(p.Settings.Lethal);
            Assert.AreEqual(0.0, p.Settings.Band);
            Assert.AreEqual(0.0, p.Settings.StartPct);
            Assert.AreEqual(BattlePerimeter.RefusesOutsideDamage, p.RefusesOutsideDamage);
            Assert.AreEqual("Your strike fades at the edge of the battlefield.", p.RefusedStrikeLine);

            Assert.IsFalse(p.ShouldReturnHome(Outdoor(100f + 44f, 96f)), "R - 3 exactly: stays");
            Assert.IsTrue(p.ShouldReturnHome(Outdoor(100f + 44.5f, 96f)), "past R - 3: home");
        }

        [TestMethod]
        public void AnAnchorNearALandblockSeam_StillMeasuresInGlobalMetres()
        {
            var p = BattlePerimeter.Build(GoalType.Battle, ArenaAt(Outdoor(185f, 96f)));
            var across = new Position(((uint)(Block + 0x0100) << 16) | 0x0001u, 5f, 96f, 10f, 0f, 0f, 0f, 1f, 0u);

            Assert.AreEqual(12.0, p.DistanceOf(across), 1e-4, "12 m east of the anchor across the block edge");
        }

        [TestMethod]
        public void TheFilter_DropsAPlayerAt50m_AndKeepsACreatureAt50m()
        {
            var p = BattlePerimeter.Build(GoalType.Battle, ArenaAt(Outdoor(100f, 96f)));

            var player = Seeded<Player>(Outdoor(150f, 96f), PlayerKillerStatus.PK);
            var enemyArmyCreature = Seeded<Creature>(Outdoor(150f, 96f));
            var insidePlayer = Seeded<Player>(Outdoor(140f, 96f), PlayerKillerStatus.PK);

            var kept = Creature.FilterCandidates(p, new List<Creature> { player, enemyArmyCreature, insidePlayer }, _ => false, _ => true);

            CollectionAssert.AreEqual(new List<Creature> { enemyArmyCreature, insidePlayer }, kept,
                "the armies keep fighting each other past the edge; only a player past R is dropped");
        }

        [TestMethod]
        public void TheDamageGate_RefusesAPlayerOutside_AndNeverACreature()
        {
            var p = BattlePerimeter.Build(GoalType.Battle, ArenaAt(Outdoor(100f, 96f)));

            Assert.AreEqual(BattlePerimeter.RefusesOutsideDamage, p.ShouldRefuseDamage(true, Outdoor(150f, 96f)));
            Assert.IsFalse(p.ShouldRefuseDamage(true, Outdoor(140f, 96f)), "a player inside may strike");
            Assert.IsFalse(p.ShouldRefuseDamage(false, Outdoor(500f, 96f)), "a non-player attacker is never refused");
        }

        [TestMethod]
        public void StampBattlePerimeter_GivesASideEntryThePerimeter_AndASideLessEntryNothing()
        {
            var perimeter = BattlePerimeter.Build(GoalType.Battle, ArenaAt(Outdoor(100f, 96f)));

            var soldier = Seeded<Creature>(Outdoor(100f, 96f));
            var homeRadiusBefore = soldier.HomeRadius;
            SpawnedCreatureHostility.StampBattlePerimeter(soldier, BattleSide.A, perimeter);
            Assert.AreSame(perimeter, soldier.P_OutdoorPerimeter);
            Assert.AreEqual(homeRadiusBefore, soldier.HomeRadius, "HomeRadius is not touched");

            var warlord = Seeded<Creature>(Outdoor(100f, 96f));
            SpawnedCreatureHostility.StampBattlePerimeter(warlord, BattleSide.B, perimeter);
            Assert.AreSame(perimeter, warlord.P_OutdoorPerimeter);

            var sideLess = Seeded<Creature>(Outdoor(100f, 96f));
            SpawnedCreatureHostility.StampBattlePerimeter(sideLess, BattleSide.None, perimeter);
            Assert.IsNull(sideLess.P_OutdoorPerimeter, "every other goal's creature is untouched");

            var indoor = Seeded<Creature>(Outdoor(100f, 96f));
            SpawnedCreatureHostility.StampBattlePerimeter(indoor, BattleSide.A, BattlePerimeter.Build(GoalType.Battle, ArenaAt(Indoor())));
            Assert.IsNull(indoor.P_OutdoorPerimeter, "an indoor anchor builds no perimeter, so nothing is stamped");
        }

        [TestMethod]
        public void Spawn_StampsThePerimeter_InsideTheHostilityBlock_AfterTheSideStamp()
        {
            // Spawn needs a live world, so pin it. The stamp must sit INSIDE the `if (NormalizesHostility(kind))` block (the Wave and
            // Boss kinds, the only ones that carry a side) and after StampBattleSide, and the block must close before candidates.Add
            // (nothing here shows the creature reaching EnterWorld; that is PlaceOnLandblock, later). Moving the call out of the
            // block, below candidates.Add, or deleting it makes the regex fail.
            var spawn = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldEvents/WorldEventSpawner.cs"),
                "private void Spawn(WorldEvent evt, IReadOnlyList<SpawnEntry> entries");

            var block = new Regex(@"if \(SpawnedCreatureHostility\.NormalizesHostility\(kind\)\)\s*\{(?<body>[\s\S]*?)\n                \}\n").Match(spawn);

            Assert.IsTrue(block.Success, "the NormalizesHostility block was not found");
            StringAssert.Matches(block.Groups["body"].Value, new Regex(
                @"StampBattleSide\(creature, entry\.Side\);[\s\S]*?StampBattlePerimeter\(creature, entry\.Side, evt\.BattlePerimeter\);"));
            StringAssert.Matches(spawn.Substring(block.Index + block.Length), new Regex(@"candidates\.Add\(candidate\);"));
        }

        [TestMethod]
        public void MarchCandidates_ExcludeThePlayerInTheContainmentBand_AndKeepOneInside()
        {
            var perimeter = BattlePerimeter.Build(GoalType.Battle, ArenaAt(Outdoor(100f, 96f)));

            Assert.IsFalse(BattlePerimeter.IsMarchCandidate(perimeter, Outdoor(100f + ArenaRadius - 1f, 96f)), "R - 1: past the containment line, so a marching creature would be sent home");
            Assert.IsTrue(BattlePerimeter.IsMarchCandidate(perimeter, Outdoor(100f + ArenaRadius - 4f, 96f)), "R - 4: inside the line");
            Assert.IsTrue(BattlePerimeter.IsMarchCandidate(perimeter, Outdoor(100f + ArenaRadius - 3f, 96f)), "R - 3 exactly: the line itself still stays");
            Assert.IsFalse(BattlePerimeter.IsMarchCandidate(perimeter, Outdoor(100f + ArenaRadius + 1f, 96f)), "past R");
            Assert.IsTrue(BattlePerimeter.IsMarchCandidate(null, Outdoor(100f + ArenaRadius - 1f, 96f)), "no perimeter (indoor anchor): the old arena rule alone");
        }

        [TestMethod]
        public void TheMarchPass_FiltersPlayersThroughTheBattlePerimeter()
        {
            var march = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldEvents/Battle/BattleEventHost.cs"),
                "public void March(double now)");

            StringAssert.Matches(march, new Regex(@"var perimeter = evt\.BattlePerimeter;"));
            StringAssert.Matches(march, new Regex(@"arena\.Contains\(p\.Location\)\s*&&\s*BattlePerimeter\.IsMarchCandidate\(perimeter, p\.Location\)"));
        }

        [TestMethod]
        public void TheRunBuildsItsPerimeterOnce_AndOnlyFromTheArena()
        {
            var ev = PooledLootSourceText.Read("Source/ACE.Server/WorldEvents/WorldEvent.cs");

            StringAssert.Contains(ev, "Battle.BattlePerimeter.Build(Composition?.Goal?.TypeKind, Arena)");
            StringAssert.Matches(ev, new Regex(@"if \(battlePerimeter == null\)\s*battlePerimeter = "));
        }
    }
}
