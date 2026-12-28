using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldEvents;
using ACE.Server.WorldEvents.Battle;
using ACE.Server.WorldEvents.Defs;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Battle World Event P4: what the spawner's Battle side hands the runtime - the side on every wave entry, the warlord's boss flag,
    /// the portals' wcids and scales per side, the portal spawn points, the boss table - plus source pins on the wiring that cannot run
    /// without a live world (the adopt-time boss bookkeeping, the loot-pool exemption, the factory and start-spot hookup).
    /// </summary>
    [TestClass]
    public class WorldEventBattleSpawnerTests
    {
        private const string SpawnerFile = "Source/ACE.Server/WorldEvents/WorldEventSpawner.cs";
        private const string BattleSpawnerFile = "Source/ACE.Server/WorldEvents/WorldEventSpawner.Battle.cs";
        private const string EventFile = "Source/ACE.Server/WorldEvents/WorldEvent.cs";
        private const string FactoryFile = "Source/ACE.Server/WorldEvents/Objectives/WorldEventObjectiveFactory.cs";
        private const string ObjectiveFile = "Source/ACE.Server/WorldEvents/Battle/BattleObjective.cs";

        private static uint nextWcid = 995000;
        private static uint nextGuid = 0x7D300000;

        [ClassInitialize]
        public static void Init(TestContext _) => TestGameTables.EnsureInitialized();

        private static Creature Fighter(BattleSide side)
        {
            var weenie = new Weenie
            {
                WeenieClassId = nextWcid++,
                WeenieType = WeenieType.Creature,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Roster Monster" } },
                PropertiesBool = new Dictionary<PropertyBool, bool> { { PropertyBool.Attackable, true } },
                PropertiesInt = new Dictionary<PropertyInt, int> { { PropertyInt.CreatureType, (int)CreatureType.Shadow }, { PropertyInt.Faction1Bits, 8 } },
                PropertiesAttribute2nd = new Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd> { [PropertyAttribute2nd.MaxHealth] = new PropertiesAttribute2nd { InitLevel = 100 } },
            };

            var creature = new Creature(weenie, new ObjectGuid(nextGuid++));
            creature.Health.Current = creature.Health.MaxValue;
            SpawnedCreatureHostility.MakeHostileToPlayers(creature);
            SpawnedCreatureHostility.StampBattleSide(creature, side);

            return creature;
        }

        private static Weenie ChildBearingWeenie()
        {
            return new Weenie
            {
                WeenieClassId = nextWcid++,
                WeenieType = WeenieType.Creature,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Summoner" } },
                PropertiesBool = new Dictionary<PropertyBool, bool> { { PropertyBool.Attackable, true } },
                PropertiesInt = new Dictionary<PropertyInt, int>
                {
                    { PropertyInt.CreatureType, (int)CreatureType.Shadow },
                    { PropertyInt.Faction1Bits, 8 },
                    { PropertyInt.DeathSpawnWcid, 12345 },
                },
                PropertiesAttribute2nd = new Dictionary<PropertyAttribute2nd, PropertiesAttribute2nd> { [PropertyAttribute2nd.MaxHealth] = new PropertiesAttribute2nd { InitLevel = 100 } },
                PropertiesGenerator = new List<PropertiesGenerator>
                {
                    new PropertiesGenerator { WeenieClassId = 777, Probability = 1f, InitCreate = 2, MaxCreate = 2, WhenCreate = RegenerationType.Destruction, WhereCreate = RegenLocationType.Scatter },
                    new PropertiesGenerator { WeenieClassId = 778, Probability = 1f, InitCreate = 1, MaxCreate = 1, WhenCreate = RegenerationType.Destruction, WhereCreate = RegenLocationType.Scatter },
                },
            };
        }

        /// <summary>The construction steps WorldEventSpawner.Spawn runs for a Battle entry, on a roster weenie that puts children into the world.</summary>
        private static (Creature creature, Weenie weenie) ChildBearing(BattleSide side)
        {
            var weenie = ChildBearingWeenie();
            var creature = new Creature(weenie, new ObjectGuid(nextGuid++));
            creature.Health.Current = creature.Health.MaxValue;

            SpawnedCreatureHostility.MakeHostileToPlayers(creature);
            SpawnedCreatureHostility.StampBattleSide(creature, side);

            return (creature, weenie);
        }

        private static BattlePortalsDef Portals() => new BattlePortalsDef
        {
            SideAWcid = 1002647,
            SideBWcid = 1002643,
            LargeScale = 0.9,
            MediumScale = 0.55,
            Layers = new List<BattlePortalLayerDef>
            {
                new BattlePortalLayerDef { Scale = 6.9f, Speed = 0.8f, Dy = 3.14f, Dz = 5f, Pitch = 90f },
                new BattlePortalLayerDef { Scale = 1.7f, Speed = 2.0f, Dy = -0.03f, Dz = 5f, Pitch = 90f },
            }
        };

        private static List<BattlePortalSpot> SixSpots() => WorldEventBattleRules.PortalSpots(null, 27);

        private static void AddLive(WorldEventSpawner spawner, Creature c)
        {
            var field = typeof(WorldEventSpawner).GetField("liveWave", BindingFlags.NonPublic | BindingFlags.Instance);
            ((List<Creature>)field.GetValue(spawner)).Add(c);
        }

        // ---- the layout and the sides ------------------------------------------------------------------------------------

        [TestMethod]
        public void PortalSpots_AreSixOfThree_PerSide_OneLargeEach()
        {
            var spots = SixSpots();

            Assert.AreEqual(6, spots.Count);

            foreach (var side in new[] { BattleSide.A, BattleSide.B })
            {
                var mine = spots.Where(s => s.Side == side).ToList();

                Assert.AreEqual(3, mine.Count, $"side {side}");
                Assert.AreEqual(1, mine.Count(s => s.Role == PortalRole.Large));
                Assert.AreEqual(2, mine.Count(s => s.Role == PortalRole.Medium));
            }
        }

        [TestMethod]
        public void SideOfBearing_WestIsA_EastIsB()
        {
            Assert.AreEqual(BattleSide.A, WorldEventBattleRules.SideOfBearing(270));
            Assert.AreEqual(BattleSide.A, WorldEventBattleRules.SideOfBearing(-90));
            Assert.AreEqual(BattleSide.B, WorldEventBattleRules.SideOfBearing(90));
            Assert.AreEqual(BattleSide.B, WorldEventBattleRules.SideOfBearing(0.5));
        }

        // ---- wave entries -----------------------------------------------------------------------------------------------

        [TestMethod]
        public void BuildWaveEntries_StampsTheSideOnEveryTrashAndChampionEntry()
        {
            var pick = new WavePick(new List<uint> { 11, 12, 13 }, new List<uint> { 21, 22 });

            foreach (var side in new[] { BattleSide.A, BattleSide.B })
            {
                var entries = WorldEventSpawner.BuildWaveEntries(pick, side);

                Assert.AreEqual(5, entries.Count);
                Assert.IsTrue(entries.All(e => e.Side == side), $"every entry carries side {side}");
                Assert.IsTrue(entries.All(e => !e.Boss), "an ordinary wave entry is never a warlord");
            }
        }

        [TestMethod]
        public void BuildWaveEntries_NoneStampsNothing_SoEveryOtherGoalIsUnchanged()
        {
            var entries = WorldEventSpawner.BuildWaveEntries(new WavePick(new List<uint> { 11, 12 }, new List<uint> { 21 }), BattleSide.None);

            Assert.AreEqual(3, entries.Count);
            Assert.IsTrue(entries.All(e => e.Side == BattleSide.None));
        }

        [TestMethod]
        public void BattleWarlordEntry_IsTheNamedBoss_WithTheSideTheBossFlagAndNoSlotLevelNoUplift()
        {
            var boss = new BossDef { Id = "vhaleth", NamedWcid = 1002619, Kind = BossKind.Named };

            foreach (var side in new[] { BattleSide.A, BattleSide.B })
            {
                var entry = WorldEventSpawner.BattleWarlordEntry(boss, side);

                Assert.AreEqual(1002619u, entry.Wcid);
                Assert.AreEqual(side, entry.Side);
                Assert.IsTrue(entry.Boss);
                Assert.IsFalse(entry.Synthetic);
                Assert.IsFalse(entry.OverflowChampion);
                Assert.AreEqual(WorldEventSpawner.NoSlotLevel, entry.SlotLevel, "no slot level: the combat guard and both ceilings key on it");
                Assert.AreEqual(0, entry.UpliftLevel, "no uplift: a named boss is never normalised to a band");
            }
        }

        [TestMethod]
        public void AWarlordsAuthoredDamage_IsExemptFromTheDamageCeiling_ButASlotLeveledOneIsNot()
        {
            var dials = WorldEventUpliftDials.Defaults;
            Assert.IsTrue(dials.DamageCeiling, "fixture: the shipped default has the ceiling on");

            var warlord = WorldEventSpawner.BattleWarlordEntry(new BossDef { Id = "w", NamedWcid = 5, Kind = BossKind.Named }, BattleSide.A);

            // The spawn kind a warlord is placed as is Wave; the exemption must come from the entry, not the kind.
            Assert.IsFalse(WorldEventDamageCeiling.Applies(dials, WorldEventSpawnKind.Wave, isNamedBoss: false, warlord.SlotLevel),
                "a warlord entry (slot level -1) keeps its authored damage");

            // Positive control: the same call with a real slot level applies the ceiling, so the assertion above can fail.
            Assert.IsTrue(WorldEventDamageCeiling.Applies(dials, WorldEventSpawnKind.Wave, isNamedBoss: false, 1),
                "with slot level 1 the ceiling would have applied");
        }

        // ---- portals ---------------------------------------------------------------------------------------------------------

        [TestMethod]
        public void BattleScene_EverySideUsesItsOwnColour_AndNothingElse()
        {
            var scene = WorldEventSpawner.BattleScene(Portals(), SixSpots());

            Assert.AreEqual(6 * 2, scene.Count, "six portals of two layers");

            var wcids = scene.Select(d => d.Wcid).Distinct().OrderBy(w => w).ToList();
            CollectionAssert.AreEqual(new uint[] { 1002643, 1002647 }, wcids);
            Assert.AreEqual(6, scene.Count(d => d.Wcid == 1002647), "side A is red: three portals of two layers");
            Assert.AreEqual(6, scene.Count(d => d.Wcid == 1002643), "side B is blue");
        }

        [TestMethod]
        public void BattleScene_LargePortalsAreBiggerThanMedium()
        {
            var portals = Portals();
            var large = WorldEventSpawner.BattleScene(portals, SixSpots().Where(s => s.Role == PortalRole.Large).Take(1).ToList());
            var medium = WorldEventSpawner.BattleScene(portals, SixSpots().Where(s => s.Role == PortalRole.Medium).Take(1).ToList());

            Assert.AreEqual(2, large.Count);
            Assert.AreEqual(2, medium.Count);
            Assert.AreEqual(6.9 * 0.9, large.Max(d => d.Scale), 0.01, "the outer layer at the large scale");
            Assert.AreEqual(6.9 * 0.55, medium.Max(d => d.Scale), 0.01, "the outer layer at the medium scale");
            Assert.IsTrue(large.Max(d => d.Scale) > medium.Max(d => d.Scale));
        }

        [TestMethod]
        public void BattleScene_IsNothingWithoutPortalsOrSpots()
        {
            Assert.AreEqual(0, WorldEventSpawner.BattleScene(null, SixSpots()).Count);
            Assert.AreEqual(0, WorldEventSpawner.BattleScene(Portals(), null).Count);
        }

        [TestMethod]
        public void BattleWaveAnchors_AreOnePerPortalOfThatSide_LargeFirst()
        {
            var centre = new Position(0x016C019E, 100f, 100f, 10f, 0f, 0f, 0f, 1f, 0);
            var spots = SixSpots();

            foreach (var side in new[] { BattleSide.A, BattleSide.B })
            {
                var anchors = WorldEventSpawner.BattleWaveAnchors(centre, spots, side);

                Assert.AreEqual(3, anchors.Count, $"side {side}");

                var large = spots.Single(s => s.Side == side && s.Role == PortalRole.Large);
                var expected = WorldEventGeometry.AtBearing(centre, (float)(large.Radius - WorldEventBattleLayout.Inset), large.Bearing * Math.PI / 180.0);

                Assert.AreEqual(expected.PositionX, anchors[0].PositionX, 0.01f, "the large portal's point comes first");
                Assert.AreEqual(expected.PositionY, anchors[0].PositionY, 0.01f);

                // the A side stands west of the centre, the B side east: no point of one side is on the other's half
                var west = side == BattleSide.A;

                Assert.IsTrue(anchors.All(a => west ? a.PositionX < centre.PositionX : a.PositionX > centre.PositionX), $"side {side} spawns on its own half");
            }
        }

        [TestMethod]
        public void BattleBossAnchor_IsTheLargePortalOfTheSide()
        {
            var centre = new Position(0x016C019E, 100f, 100f, 10f, 0f, 0f, 0f, 1f, 0);
            var spots = SixSpots();

            var anchor = WorldEventSpawner.BattleBossAnchor(centre, spots, BattleSide.B);

            Assert.IsNotNull(anchor);
            Assert.AreEqual(WorldEventSpawner.BattleWaveAnchors(centre, spots, BattleSide.B)[0].PositionX, anchor.PositionX, 1e-4f);
            Assert.IsNull(WorldEventSpawner.BattleBossAnchor(centre, spots, BattleSide.None));
        }

        // ---- the boss table and the per-side count ---------------------------------------------------------------------

        [TestMethod]
        public void ARecordedWarlord_IsFoundByGuid_PerSide_AndIsABossForLoot()
        {
            var spawner = new WorldEventSpawner();
            var a = Fighter(BattleSide.A);
            var b = Fighter(BattleSide.B);

            Assert.AreEqual(0u, spawner.BattleBossGuid(BattleSide.A));
            Assert.IsFalse(spawner.IsBattleBossGuid(a.Guid.Full));

            spawner.NoteBattleBossPlacedForTest(a);
            spawner.NoteBattleBossPlacedForTest(b);

            Assert.AreEqual(a.Guid.Full, spawner.BattleBossGuid(BattleSide.A));
            Assert.AreEqual(b.Guid.Full, spawner.BattleBossGuid(BattleSide.B));
            Assert.AreEqual(BattleSide.B, spawner.BattleBossSideOf(b.Guid.Full));
            Assert.AreEqual(BattleSide.None, spawner.BattleBossSideOf(0x7D3FFFFF));
            Assert.AreEqual(BattleSide.None, spawner.BattleBossSideOf(0));
            Assert.IsTrue(spawner.IsBattleBossGuid(a.Guid.Full));
            Assert.IsFalse(spawner.IsBattleBossGuid(0x7D3FFFFF));
        }

        [TestMethod]
        public void ASecondWarlordOfASide_IsDestroyed_AndTheFirstStaysRecorded()
        {
            var spawner = new WorldEventSpawner();
            var first = Fighter(BattleSide.A);
            var duplicate = Fighter(BattleSide.A);

            spawner.NoteBattleBossPlacedForTest(first);
            spawner.NoteBattleBossPlacedForTest(duplicate);

            Assert.IsFalse(first.IsDestroyed, "the first warlord stands");
            Assert.AreEqual(first.Guid.Full, spawner.BattleBossGuid(BattleSide.A), "and stays the side's boss");
            Assert.IsTrue(duplicate.IsDestroyed, "the duplicate (scaled, 3x health, pooled loot, no duel tag) must not be left alive");
            Assert.IsFalse(spawner.IsBattleBossGuid(duplicate.Guid.Full));

            spawner.NoteBattleBossPlacedForTest(first);
            Assert.IsFalse(first.IsDestroyed, "noting the same warlord again destroys nothing");
        }

        [TestMethod]
        public void ASideLessCreature_IsNeverRecordedAsAWarlord()
        {
            var spawner = new WorldEventSpawner();

            spawner.NoteBattleBossPlacedForTest(Fighter(BattleSide.None));

            Assert.AreEqual(0u, spawner.BattleBossGuid(BattleSide.A));
            Assert.AreEqual(0u, spawner.BattleBossGuid(BattleSide.B));
        }

        [TestMethod]
        public void LiveBattleCount_IsPerSide_AndLeavesTheWarlordOut()
        {
            var spawner = new WorldEventSpawner();
            var boss = Fighter(BattleSide.A);

            AddLive(spawner, Fighter(BattleSide.A));
            AddLive(spawner, Fighter(BattleSide.A));
            AddLive(spawner, Fighter(BattleSide.B));
            AddLive(spawner, boss);
            spawner.NoteBattleBossPlacedForTest(boss);

            Assert.AreEqual(2, spawner.LiveBattleCount(BattleSide.A), "the warlord is no part of its side's cap");
            Assert.AreEqual(1, spawner.LiveBattleCount(BattleSide.B));
            Assert.AreEqual(0, spawner.LiveBattleCount(BattleSide.None));
            Assert.AreEqual(4, spawner.LiveBattleCreatures().Length, "the march pass sees the warlord too");
        }

        // ---- the side invariant: a Battle creature puts no side-less Attackable creature into the world --------------

        [TestMethod]
        public void ABattleCreature_HasNoGenerator_AndNoDeathSpawn_SoItSpawnsNoSideLessChildren()
        {
            foreach (var side in new[] { BattleSide.A, BattleSide.B })
            {
                var (creature, weenie) = ChildBearing(side);

                Assert.IsTrue(creature.Attackable, "fixture: an Attackable army creature");
                Assert.AreNotEqual(BattleSide.None, creature.BattleSide, "it carries its side");
                Assert.IsFalse(creature.IsGenerator, "its generator is gone, so no child can ever be generated");
                Assert.AreEqual(0, creature.Biota.PropertiesGenerator?.Count ?? 0);
                Assert.IsNull(creature.GetProperty(PropertyInt.DeathSpawnWcid), "and it spawns nothing on death");
                Assert.AreEqual(2, weenie.PropertiesGenerator.Count, "the shared weenie keeps its generator: every other instance of the wcid is untouched");
            }
        }

        [TestMethod]
        public void ANonBattleCreature_KeepsItsGenerator_AndItsDeathSpawn()
        {
            var weenie = ChildBearingWeenie();
            var creature = new Creature(weenie, new ObjectGuid(nextGuid++));

            SpawnedCreatureHostility.MakeHostileToPlayers(creature);
            SpawnedCreatureHostility.StampBattleSide(creature, BattleSide.None);

            Assert.IsTrue(creature.IsGenerator, "every other goal is byte-identical");
            Assert.AreEqual(12345, creature.GetProperty(PropertyInt.DeathSpawnWcid));
        }

        [TestMethod]
        public void EveryBattleSpawnPath_BuildsItsCreatureThroughTheStampAndStrip()
        {
            // The only construction site for wave and warlord creatures is Spawn; the stamp (which strips) sits in the hostility
            // normalisation block, so an Attackable Battle creature cannot be built without it.
            var spawn = PooledLootSourceText.MethodBody(PooledLootSourceText.Read(SpawnerFile), "private void Spawn(WorldEvent evt, IReadOnlyList<SpawnEntry> entries");

            StringAssert.Matches(spawn, new Regex(@"MakeHostileToPlayers\(creature\);[\s\S]*?StampBattleSide\(creature, entry\.Side\);"));

            var hostility = PooledLootSourceText.Read("Source/ACE.Server/WorldEvents/SpawnedCreatureHostility.cs");
            var stamp = PooledLootSourceText.MethodBody(hostility, "public static void StampBattleSide(Creature creature, BattleSide side)");

            StringAssert.Contains(stamp, "StripBattleChildren(creature);");
        }

        // ---- the warlord's pre-spawn writes -------------------------------------------------------------------------------

        [TestMethod]
        public void TheWarlordWrites_RebaseThenMultiply_ScaleByTheBossMultiplier_KeepTheName_AndNeverTheNearestPlayerTarget()
        {
            var boss = Fighter(BattleSide.A);
            var authoredName = boss.Name;
            var weenieHealth = boss.Health.MaxValue;
            var authoredScale = boss.ObjScale ?? 1.0f;

            // Rebase to 100000, then x2.5: a standard named-boss sizing.
            var sizing = new WorldEventBattleWarlordSizing.Result(WorldEventBattleWarlordSizing.Mode.Throughput, 2.5, 100000);

            WorldEventSpawner.ApplyBattleWarlordWrites(boss, sizing, 0, 0.5f);

            Assert.AreNotEqual(100000u * 5 / 2, weenieHealth, "fixture: the weenie's own health is not already the answer");
            Assert.AreEqual(250000u, boss.Health.MaxValue, "rebase 100000 x 2.5");
            Assert.AreEqual(boss.Health.MaxValue, boss.Health.Current, "full health on entry");
            Assert.AreEqual(authoredScale * 0.5f, boss.ObjScale.Value, 1e-4f, "authored scale x world_events_boss_scale_multiplier");
            Assert.AreEqual(authoredName, boss.Name, "the named boss keeps its own name: no title");
            Assert.IsFalse(boss.ForceNearestPlayerTarget, "a warlord targets by the duel, not by the nearest player");
        }

        [TestMethod]
        public void TheWarlordWrites_NoRebase_MultipliesTheWeenieHealth_AndAMultiplierOfOneChangesNothing()
        {
            var boss = Fighter(BattleSide.B);
            var control = Fighter(BattleSide.B);
            var weenieHealth = control.Health.MaxValue;

            WorldEventSpawner.ApplyBattleWarlordWrites(boss, new WorldEventBattleWarlordSizing.Result(WorldEventBattleWarlordSizing.Mode.Power, 2.0, 0), 0, 1.0f);
            Assert.AreEqual((uint)Math.Round(weenieHealth * 2.0), boss.Health.MaxValue);

            var same = Fighter(BattleSide.B);
            WorldEventSpawner.ApplyBattleWarlordWrites(same, new WorldEventBattleWarlordSizing.Result(WorldEventBattleWarlordSizing.Mode.Power, 1.0, 0), 0, 1.0f);
            Assert.AreEqual(weenieHealth, same.Health.MaxValue);
            Assert.AreEqual(1.0f, same.ObjScale ?? 1.0f, "a scale multiplier of exactly 1 writes nothing");
        }

        [TestMethod]
        public void OneWarlordEntryPerSide_EachWithItsOwnSideAndTheBossFlag()
        {
            var entries = new[] { BattleSide.A, BattleSide.B }
                .Select(side => WorldEventSpawner.BattleWarlordEntry(new BossDef { Id = "b" + side, NamedWcid = 500u + (uint)side, Kind = BossKind.Named }, side))
                .ToList();

            CollectionAssert.AreEqual(new[] { BattleSide.A, BattleSide.B }, entries.Select(e => e.Side).ToArray());
            Assert.IsTrue(entries.All(e => e.Boss));
            Assert.AreEqual(2, entries.Select(e => e.Wcid).Distinct().Count());
        }

        // ---- the warlords' outgoing-damage controllers ---------------------------------------------------------------

        [TestMethod]
        public void AKillBossHit_StillReachesTheSingleBossController_AndNoWarlordController()
        {
            var run = new WorldEvent(43, null, null, null);
            var a = Fighter(BattleSide.A);
            var b = Fighter(BattleSide.B);
            var champion = Fighter(BattleSide.None);

            run.Spawner.NoteBattleBossPlacedForTest(a);
            run.Spawner.NoteBattleBossPlacedForTest(b);
            run.Spawner.SetBossGuidForTest(champion.Guid.Full);

            Assert.IsTrue(run.RouteBossHit(champion.Guid.Full, 5000, 30000, false), "the Kill Boss champion's hit reaches its controller");
            Assert.AreEqual(1, run.BossDamage.TotalHits, "the single boss controller took it");
            Assert.AreEqual(0, run.WarlordDamage(BattleSide.A).Controller.TotalHits);
            Assert.AreEqual(0, run.WarlordDamage(BattleSide.B).Controller.TotalHits);

            // The two paths are independent: a warlord's hit still goes only to its side's controller.
            Assert.IsTrue(run.RouteBossHit(a.Guid.Full, 4000, 30000, false));
            Assert.AreEqual((1, 1, 0), (run.BossDamage.TotalHits, run.WarlordDamage(BattleSide.A).Controller.TotalHits, run.WarlordDamage(BattleSide.B).Controller.TotalHits));
        }

        [TestMethod]
        public void TheIntroEmote_FiresForAWarlordEntry_NeverForAPlainWaveEntry_AndTheBossKindIsUnchanged()
        {
            var warlordEntry = WorldEventSpawner.BattleWarlordEntry(new BossDef { Id = "w", NamedWcid = 501, Kind = BossKind.Named }, BattleSide.A);
            var waveEntry = new WorldEventSpawner.SpawnEntry(777, false, WorldEventWaveEntryKind.Trash, false, 0, WorldEventSpawner.NoSlotLevel);

            Assert.IsTrue(warlordEntry.Boss && !waveEntry.Boss, "the entry flag is what separates them");

            Assert.IsTrue(WorldEventSpawner.FiresBossIntro(WorldEventSpawnKind.Wave, warlordEntry.Boss, recordedAsSideBoss: true), "a recorded warlord plays its intro");
            Assert.IsFalse(WorldEventSpawner.FiresBossIntro(WorldEventSpawnKind.Wave, waveEntry.Boss, recordedAsSideBoss: true), "a plain Wave entry never does");
            Assert.IsFalse(WorldEventSpawner.FiresBossIntro(WorldEventSpawnKind.Wave, false, recordedAsSideBoss: false));

            Assert.IsTrue(WorldEventSpawner.FiresBossIntro(WorldEventSpawnKind.Boss, false, recordedAsSideBoss: true), "the Kill Boss kind always does");
            Assert.IsTrue(WorldEventSpawner.FiresBossIntro(WorldEventSpawnKind.Boss, false, recordedAsSideBoss: false), "and does not depend on the record");
        }

        [TestMethod]
        public void ADuplicateWarlord_IsNotRecorded_SoItsIntroStaysSilent()
        {
            var spawner = new WorldEventSpawner();
            var first = Fighter(BattleSide.A);
            var duplicate = Fighter(BattleSide.A);

            var firstRecorded = spawner.NoteBattleBossPlacedForTest(first);
            var duplicateRecorded = spawner.NoteBattleBossPlacedForTest(duplicate);

            Assert.IsTrue(firstRecorded, "the first warlord is recorded");
            Assert.IsFalse(duplicateRecorded, "the duplicate is not");
            Assert.IsFalse(spawner.NoteBattleBossPlacedForTest(Fighter(BattleSide.None)), "a side-less creature is never recorded");
            Assert.IsTrue(spawner.NoteBattleBossPlacedForTest(first), "noting the first again still reports it as the side's boss");

            Assert.IsTrue(WorldEventSpawner.FiresBossIntro(WorldEventSpawnKind.Wave, true, firstRecorded));
            Assert.IsFalse(WorldEventSpawner.FiresBossIntro(WorldEventSpawnKind.Wave, true, duplicateRecorded), "the duplicate's intro must not fire");
        }

        [TestMethod]
        public void PlaceOnLandblock_GatesTheIntroOnTheRecord_AndDoesNotRecordAPlainEntry()
        {
            var place = PooledLootSourceText.MethodBody(PooledLootSourceText.Read(SpawnerFile), "private int PlaceOnLandblock(");

            StringAssert.Contains(place, "FiresBossIntro(kind, candidateEntry.BattleBoss, recordedAsSideBoss)");
            StringAssert.Matches(place, new Regex(@"recordedAsSideBoss\s*=\s*!candidateEntry\.BattleBoss\s*\|\|\s*NoteBattleBossPlaced\(creature\);"));
        }

        [TestMethod]
        public void AWarlordsHit_ReachesItsOwnSidesController_AndNoOtherCreaturesHitReachesAny()
        {
            var run = new WorldEvent(41, null, null, null);
            var a = Fighter(BattleSide.A);
            var b = Fighter(BattleSide.B);
            var soldier = Fighter(BattleSide.A);

            run.Spawner.NoteBattleBossPlacedForTest(a);
            run.Spawner.NoteBattleBossPlacedForTest(b);

            int Hits(BattleSide side) => run.WarlordDamage(side).Controller.TotalHits;

            Assert.IsTrue(run.RouteBossHit(a.Guid.Full, 4000, 30000, false), "warlord A's hit reaches a controller");
            Assert.AreEqual((1, 0, 0), (Hits(BattleSide.A), Hits(BattleSide.B), run.BossDamage.TotalHits), "side A's controller only");

            Assert.IsTrue(run.RouteBossHit(b.Guid.Full, 3000, 30000, false));
            Assert.AreEqual((1, 1, 0), (Hits(BattleSide.A), Hits(BattleSide.B), run.BossDamage.TotalHits), "side B's own, not A's, and never the Kill Boss one");

            Assert.IsFalse(run.RouteBossHit(soldier.Guid.Full, 4000, 30000, false), "an army creature's hit (a side-A soldier) reaches none");
            Assert.IsFalse(run.RouteBossHit(0x7D3FFFF0, 4000, 30000, false), "nor does a stranger's");
            Assert.IsFalse(run.RouteBossHit(0, 4000, 30000, false));
            Assert.AreEqual((1, 1, 0), (Hits(BattleSide.A), Hits(BattleSide.B), run.BossDamage.TotalHits));

            Assert.IsNull(run.WarlordDamage(BattleSide.None), "there is no controller for no side");
        }

        [TestMethod]
        public void TheDamageHook_AdmitsAWarlord_AndOnlyHitsOnAPlayerEverReachIt()
        {
            var hook = PooledLootSourceText.Read("Source/ACE.Server/WorldEvents/WorldEventBossDamageHook.cs");

            StringAssert.Contains(hook, "evt.Spawner.IsBattleBossGuid(attacker.Guid.Full)");
            StringAssert.Contains(hook, "evt.RouteBossHit(attacker.Guid.Full, damageTaken, defender.Health.MaxValue, crit);");

            var noteHit = typeof(WorldEventBossDamageHook).GetMethod(nameof(WorldEventBossDamageHook.NoteHit));
            Assert.AreEqual(typeof(Player), noteHit.GetParameters()[1].ParameterType, "the defender is a Player: a hit on a creature (the duel, the armies) has no route in");

            StringAssert.Matches(PooledLootSourceText.Read(EventFile), new Regex(@"TickBossDamage\(\);\s*TickWarlordDamage\(\);"), "the warlords' tick runs beside the boss's");
        }

        [TestMethod]
        public void TheDamageWriteGate_ForAWarlord_NeedsAStandingCreatureOnALandblock()
        {
            Assert.IsFalse(WorldEventSpawner.DamageWriteAvailableFor(null));
            Assert.IsFalse(WorldEventSpawner.DamageWriteAvailableFor(Fighter(BattleSide.A)), "no landblock: refused, retried on the next window");
        }

        // ---- the march ---------------------------------------------------------------------------------------------------

        private static WorldEventBattleRules.MarchCandidate Cand(BattleSide side, double dist, bool player = false, bool duel = false)
            => new WorldEventBattleRules.MarchCandidate(side, player, duel, dist);

        [TestMethod]
        public void MarchTarget_IsTheNearestEnemyArmyCreatureOrPlayer()
        {
            var list = new List<WorldEventBattleRules.MarchCandidate>
            {
                Cand(BattleSide.A, 1),                  // its own side: never
                Cand(BattleSide.B, 900),                // an enemy, far
                Cand(BattleSide.None, 4, player: true), // a player, nearer
                Cand(BattleSide.B, 100),                // an enemy
            };

            Assert.AreEqual(2, WorldEventBattleRules.PickMarchTarget(BattleSide.A, list, 2500), "the nearest eligible is the player");
            Assert.AreEqual(0, WorldEventBattleRules.PickMarchTarget(BattleSide.B, list, 2500), "from side B the adjacent A creature is the nearest eligible");
        }

        [TestMethod]
        public void MarchTarget_NeverItsOwnSide_NeverASideLessMonster_NeverADuelBoss_NeverOutOfRange()
        {
            var list = new List<WorldEventBattleRules.MarchCandidate>
            {
                Cand(BattleSide.A, 1),                    // own side
                Cand(BattleSide.None, 2),                 // a monster of no army (not a player)
                Cand(BattleSide.B, 3, duel: true),        // a warlord in the duel
                Cand(BattleSide.B, 9999),                 // out of range
                Cand(BattleSide.B, double.NaN),           // unreadable distance
                Cand(BattleSide.B, -1),                   // nonsense distance
            };

            Assert.AreEqual(-1, WorldEventBattleRules.PickMarchTarget(BattleSide.A, list, 2500));

            list.Add(Cand(BattleSide.B, 50));

            Assert.AreEqual(6, WorldEventBattleRules.PickMarchTarget(BattleSide.A, list, 2500), "the only eligible one");
            Assert.AreEqual(-1, WorldEventBattleRules.PickMarchTarget(BattleSide.None, list, 2500), "a creature of no army is never marched");
            Assert.AreEqual(-1, WorldEventBattleRules.PickMarchTarget(BattleSide.A, null, 2500));
        }

        [TestMethod]
        public void MayMarch_NeverADuelCreature_NeverAnAwakeOne_NeverASideLessOne()
        {
            Assert.IsTrue(WorldEventBattleRules.MayMarch(BattleSide.A, inDuel: false, awake: false));
            Assert.IsFalse(WorldEventBattleRules.MayMarch(BattleSide.A, inDuel: true, awake: false), "the duel owns the warlords' targets");
            Assert.IsFalse(WorldEventBattleRules.MayMarch(BattleSide.B, inDuel: false, awake: true));
            Assert.IsFalse(WorldEventBattleRules.MayMarch(BattleSide.None, inDuel: false, awake: false));
        }

        [TestMethod]
        public void TheMarch_ReadsTheDuelTag_OnTheCreature_AndInTheHostsIdleSet()
        {
            var march = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Creature_WorldEventBattleMarch.cs");

            var armyFirst = PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Creature_WorldEventBattleArmyFirst.cs");

            StringAssert.Contains(march, "!MayBattleMarch()");
            StringAssert.Contains(armyFirst, "WorldEventBattleRules.MayMarch(BattleSide, WorldEventBattleDuel != null, MonsterState == State.Awake,");
            StringAssert.Contains(march, "target.WorldEventBattleDuel != null");
            StringAssert.Contains(march, "WorldEventBattleRules.PickMarchTarget(BattleSide, seen, MaxChaseRangeSq, preferArmy:");

            var host = PooledLootSourceText.Read("Source/ACE.Server/WorldEvents/Battle/BattleEventHost.cs");

            StringAssert.Contains(host, "c.PhysicsObj != null && c.MayBattleMarch()");
        }

        // ---- source pins: the runtime path -----------------------------------------------------------------------------

        [TestMethod]
        public void Spawn_CarriesTheBossFlagToTheCandidate_AndPlaceOnLandblockRecordsItAfterAdopt()
        {
            var spawner = PooledLootSourceText.Read(SpawnerFile);

            StringAssert.Matches(spawner, new Regex(@"candidate\.BattleBoss\s*=\s*entry\.Boss;"), "Spawn copies the entry's flag onto the candidate");

            var place = PooledLootSourceText.MethodBody(spawner, "private int PlaceOnLandblock(");
            var adopt = place.IndexOf("Adopt(evt, creature", StringComparison.Ordinal);
            var note = place.IndexOf("NoteBattleBossPlaced(creature)", StringComparison.Ordinal);

            Assert.IsTrue(adopt >= 0 && note > adopt, "the boss table is filled only once the creature is in the world");
            StringAssert.Matches(place, new Regex(@"=\s*!candidateEntry\.BattleBoss\s*\|\|\s*NoteBattleBossPlaced\(creature\);"));
        }

        [TestMethod]
        public void TheWarlordIsPlacedAsAWaveKindCreature_NeverTheBossKind()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read(BattleSpawnerFile), "public void SpawnBattleWarlord(");

            StringAssert.Contains(body, "WorldEventSpawnKind.Wave");
            Assert.IsFalse(body.Contains("WorldEventSpawnKind.Boss"),
                "Boss kind would give the warlord ForceNearestPlayerTarget (defeating the duel) and refuses a second boss");
        }

        [TestMethod]
        public void TheWarlordKeepsItsLoot_ThePooledLootBossRuleIncludesBothWarlords()
        {
            var body = PooledLootSourceText.ExpressionBody(PooledLootSourceText.Read(EventFile), "public bool IsPooledLootBoss(uint creatureGuid)");

            StringAssert.Contains(body, "Spawner.BossGuid == creatureGuid");
            StringAssert.Contains(body, "Spawner.IsBattleBossGuid(creatureGuid)");
        }

        [TestMethod]
        public void TheFactoryBuildsABattleObjective_AndTheBattleStartSpotRule()
        {
            var factory = PooledLootSourceText.Read(FactoryFile);

            StringAssert.Matches(factory, new Regex(@"case GoalType\.Battle:[\s\S]*?new BattleObjective\(goal, new BattleEventHost\(evt, goal\.Battle,"));
            StringAssert.Matches(factory, new Regex(@"GoalType\.Battle && goal\.Battle != null \? new WorldEventBattleStartSpotRule\(null, goal\.Battle\.Radius, goal\.Battle\.ClearArea\)"));
        }

        [TestMethod]
        public void TheObjectiveReadsTheCreditRuleFromTheCreature()
        {
            var body = PooledLootSourceText.Read(ObjectiveFile);

            StringAssert.Matches(body, new Regex(@"CountsAsCredit\(Creature creature\)\s*=>\s*creature == null \|\| !creature\.IsBattleDeathUnearned;"));
        }

        [TestMethod]
        public void TheBattleWaveStepRunsThroughTheOrdinaryWaveStep_WithThePerSideRosterAndCount()
        {
            var host = PooledLootSourceText.Read("Source/ACE.Server/WorldEvents/Battle/BattleEventHost.cs");

            StringAssert.Contains(host, "Roster = family,");
            StringAssert.Contains(host, "Alive = () => Spawner.LiveBattleCount(side),");
            StringAssert.Contains(host, "evt.SpawnObjectiveWave(");

            var api = PooledLootSourceText.Read(EventFile);

            StringAssert.Contains(api, "objectiveWave?.Roster ?? Composition?.Roster");
            StringAssert.Contains(api, "objectiveWave?.Alive?.Invoke() ?? Spawner.LiveCount");
        }
    }
}
