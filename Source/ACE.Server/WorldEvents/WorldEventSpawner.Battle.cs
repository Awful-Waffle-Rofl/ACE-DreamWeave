using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

using ACE.Entity;
using ACE.Server.Entity;
using ACE.Server.Managers;
using ACE.Server.WorldEvents.Battle;
using ACE.Server.WorldEvents.Defs;
using ACE.Server.WorldEvents.Hold;
using ACE.Server.WorldObjects;

namespace ACE.Server.WorldEvents
{
    /// <summary>
    /// World Events Battle P4: the spawner's Battle side - the six portals (<see cref="SpawnBattlePortals"/>), the per-side waves
    /// (<see cref="SpawnBattleWave"/>), the two warlords (<see cref="SpawnBattleWarlord"/>) and the views the objective and the march
    /// pass read.
    ///
    /// The rule this file exists to keep: every Attackable creature a Battle places carries a side. A wave entry's side is set on
    /// its SpawnEntry and stamped by Spawn during construction, before EnterWorld (SpawnedCreatureHostility.StampBattleSide); the
    /// portals are inert decor (never a Creature, never attackable, never usable), which is why a side-less hostile cannot arise
    /// here. A warlord is a named world-event boss (bosses.json) placed as a Wave-kind creature, not a Boss-kind one: Boss kind would give
    /// it ForceNearestPlayerTarget (which would defeat the duel) and refuses a second boss.
    ///
    /// THREADING: everything here is world thread unless noted. The boss table is guarded by <see cref="sync"/> like every other
    /// list in the spawner; the adopt that fills it runs on a landblock thread.
    /// </summary>
    public sealed partial class WorldEventSpawner
    {
        /// <summary>The placed warlord of each side. Guarded by <see cref="sync"/>.</summary>
        private readonly Dictionary<BattleSide, Creature> battleBosses = new Dictionary<BattleSide, Creature>();

        /// <summary>Each warlord's DamageRating as authored, read when it was recorded (the damage controller's starting point). Guarded by <see cref="sync"/>.</summary>
        private readonly Dictionary<BattleSide, int> battleAuthoredDamageRating = new Dictionary<BattleSide, int>();

        /// <summary>The authored DamageRating of <paramref name="side"/>'s warlord; 0 before it stands. Any thread.</summary>
        public int BattleBossAuthoredDamageRating(BattleSide side)
        {
            lock (sync)
                return battleAuthoredDamageRating.TryGetValue(side, out var rating) ? rating : 0;
        }

        // ---- the views the objective reads ----------------------------------------------------------------------------

        /// <summary>The placed warlord guid of <paramref name="side"/>, or 0 until it stands in the world. Any thread.</summary>
        public uint BattleBossGuid(BattleSide side)
        {
            lock (sync)
                return battleBosses.TryGetValue(side, out var boss) ? boss.Guid.Full : 0u;
        }

        /// <summary>The placed warlord of <paramref name="side"/>, or null. Any thread.</summary>
        public Creature BattleBoss(BattleSide side)
        {
            lock (sync)
                return battleBosses.TryGetValue(side, out var boss) ? boss : null;
        }

        /// <summary>The side whose warlord this guid is, or None for every other creature. Any thread.</summary>
        public BattleSide BattleBossSideOf(uint guid)
        {
            if (guid == 0)
                return BattleSide.None;

            lock (sync)
            {
                foreach (var kv in battleBosses)
                    if (kv.Value.Guid.Full == guid)
                        return kv.Key;
            }

            return BattleSide.None;
        }

        /// <summary>
        /// True when the guid is one of this run's warlords. WorldEvent.IsPooledLootBoss reads it so a warlord keeps its corpse and
        /// loot like every other boss, while the armies around it pool theirs. Any thread.
        /// </summary>
        public bool IsBattleBossGuid(uint guid) => BattleBossSideOf(guid) != BattleSide.None;

        /// <summary>How many standing army creatures of <paramref name="side"/> there are, the warlord not counted (it is no part of the cap). Any thread.</summary>
        public int LiveBattleCount(BattleSide side)
        {
            if (side == BattleSide.None)
                return 0;

            lock (sync)
            {
                battleBosses.TryGetValue(side, out var boss);

                return liveWave.Count(c => IsStanding(c) && c.BattleSide == side && !ReferenceEquals(c, boss));
            }
        }

        /// <summary>Every standing creature of either side, the warlords included, as an immutable array. Any thread.</summary>
        public ImmutableArray<Creature> LiveBattleCreatures()
        {
            lock (sync)
                return liveWave.Where(c => IsStanding(c) && c.BattleSide != BattleSide.None).ToImmutableArray();
        }

        /// <summary>
        /// The bookkeeping half of a warlord's adopt: it is recorded as its side's boss. Landblock thread, after Adopt. Returns
        /// true when this creature IS now its side's boss, false when it is a duplicate (destroyed here) or carries no side.
        /// </summary>
        private bool NoteBattleBossPlaced(Creature creature)
        {
            var side = creature?.BattleSide ?? BattleSide.None;

            if (side == BattleSide.None)
            {
                log.Error($"[WORLDEVENT] battle warlord guid=0x{creature?.Guid.Full ?? 0:X8} carries no side; it is not recorded as a boss");
                return false;
            }

            Creature duplicate = null;

            lock (sync)
            {
                // A retry can race a slow first placement: the first warlord recorded stays the side's boss.
                if (battleBosses.TryGetValue(side, out var existing) && !ReferenceEquals(existing, creature))
                {
                    log.Warn($"[WORLDEVENT] battle side {side} already has warlord guid=0x{existing.Guid.Full:X8}; a second one (guid=0x{creature.Guid.Full:X8}) was placed and is destroyed");
                    duplicate = creature;
                }
                else
                {
                    battleBosses[side] = creature;
                    battleAuthoredDamageRating[side] = creature.DamageRating ?? 0;

                    // Same reason as the Boss slot in Adopt: survives Finish nulling P_WorldEvent, so a warlord killed late keeps its corpse.
                    creature.WorldEventBoss = true;
                }
            }

            if (duplicate != null)
            {
                DestroyDuplicateBoss(duplicate);
                return false;
            }

            return true;
        }

        /// <summary>
        /// Whether a placed creature plays its authored intro emote (pure). The Boss kind always does; a Battle warlord is a Wave-kind
        /// named boss, so its entry's boss flag stands in for the kind - but only once it is recorded as its side's boss, so a
        /// duplicate the retry race destroys on the next tick never broadcasts a second intro. A plain Wave entry never does.
        /// </summary>
        internal static bool FiresBossIntro(WorldEventSpawnKind kind, bool battleBossEntry, bool recordedAsSideBoss) =>
            kind == WorldEventSpawnKind.Boss || (battleBossEntry && recordedAsSideBoss);

        /// <summary>
        /// Removes a second warlord of one side: it is a full-health named boss, pools its loot and carries no duel tag, and nothing
        /// else would ever count it. Destroyed on its own landblock's action queue (the same pattern as AdoptGeneratedAdd), or
        /// at once when it is on none. Never throws.
        /// </summary>
        private void DestroyDuplicateBoss(Creature creature)
        {
            try
            {
                var landblock = creature.CurrentLandblock;

                if (landblock != null)
                    landblock.EnqueueAction(new ACE.Server.Entity.Actions.ActionEventDelegate(() =>
                    {
                        if (!creature.IsDestroyed)
                            creature.Destroy();
                    }));
                else if (!creature.IsDestroyed)
                    creature.Destroy();
            }
            catch (Exception ex)
            {
                log.Error($"[WORLDEVENT] could not destroy the duplicate warlord guid=0x{creature.Guid.Full:X8}", ex);
            }
        }

        /// <summary>Test seam: the adopt half of a warlord's placement.</summary>
        internal bool NoteBattleBossPlacedForTest(Creature creature) => NoteBattleBossPlaced(creature);

        // ---- the portals ----------------------------------------------------------------------------------------------

        /// <summary>
        /// The portals' decor (pure): one stack of layers per portal, in its side's colour, at the large or the medium scale, at the
        /// portal's spot (offsets from the anchor, facing outward). Every layer is snapped to the ground under it.
        /// </summary>
        internal static List<DecorDef> BattleScene(BattlePortalsDef portals, IReadOnlyList<BattlePortalSpot> spots)
        {
            var scene = new List<DecorDef>();

            if (portals == null || spots == null)
                return scene;

            foreach (var spot in spots)
            {
                var wcid = portals.WcidFor(spot.Side);

                if (wcid == 0)
                    continue;

                var layers = portals.Layers.Where(l => l != null).Select(l => new DecorDef
                {
                    Wcid = wcid,
                    Dx = l.Dx,
                    Dy = l.Dy,
                    Dz = l.Dz,
                    Scale = l.Scale,
                    Speed = l.Speed,
                    Pitch = l.Pitch,
                    Yaw = l.Yaw,
                    Snap = true
                }).ToList();

                var scale = spot.Role == PortalRole.Large ? portals.LargeScale : portals.MediumScale;
                var (x, y) = WorldEventSpawnArea.At(spot.Bearing, spot.Radius);
                var offset = new WorldEventHoldRules.RingOffset((float)x, (float)y, WorldEventHoldRules.OutwardYaw(spot.Bearing));

                scene.AddRange(WorldEventHoldRules.PlaceTargetDecor(new[] { offset }, WorldEventHoldRules.ScalePortalParts(layers, scale)));
            }

            return scene;
        }

        /// <summary>
        /// Places the six portals (or the 4 or 2 the start-spot check kept) around <paramref name="centre"/>. Inert scene decor,
        /// placed Stuck like Hold's; the portal that brings out a warlord is the side's large one. World thread.
        /// </summary>
        public void SpawnBattlePortals(WorldEvent evt, BattleDef def, IReadOnlyList<BattlePortalSpot> spots, Position centre)
        {
            if (evt == null || def?.Portals == null || centre == null)
            {
                log.Warn($"[WORLDEVENT] run={evt?.RunId} battle portals skipped: {(def?.Portals == null ? "no portals block" : "no anchor")}");
                return;
            }

            var scene = BattleScene(def.Portals, spots);

            log.Info($"[WORLDEVENT] run={evt.RunId} battle portals={spots?.Count ?? 0} decor={scene.Count} " +
                     $"large/medium scale={def.Portals.LargeScale:0.##}/{def.Portals.MediumScale:0.##}");

            if (scene.Count > 0)
                SpawnDecor(evt, scene, centre, holdScene: true);
        }

        /// <summary>
        /// Where a side's creatures appear (pure): one point per portal of that side, inset metres inside it toward the anchor,
        /// the large portal first.
        /// </summary>
        internal static List<Position> BattleWaveAnchors(Position centre, IReadOnlyList<BattlePortalSpot> spots, BattleSide side)
        {
            var result = new List<Position>();

            if (centre == null || spots == null)
                return result;

            foreach (var spot in spots.Where(s => s.Side == side).OrderBy(s => s.Role == PortalRole.Large ? 0 : 1))
                result.Add(WorldEventGeometry.AtBearing(centre, (float)Math.Max(1.0, spot.Radius - WorldEventBattleLayout.Inset), spot.Bearing * Math.PI / 180.0));

            return result;
        }

        /// <summary>The position a side's warlord appears at: its large portal (pure); null when the side has none.</summary>
        internal static Position BattleBossAnchor(Position centre, IReadOnlyList<BattlePortalSpot> spots, BattleSide side)
            => BattleWaveAnchors(centre, spots, side).FirstOrDefault();

        // ---- the waves and the warlords ---------------------------------------------------------------------------------

        /// <summary>
        /// Places one wave of <paramref name="side"/> at that side's portals: every entry carries the side (stamped before
        /// EnterWorld), nothing else about the wave differs from an ordinary one. World thread.
        /// </summary>
        public void SpawnBattleWave(WorldEvent evt, BattleSide side, WavePick pick, IReadOnlyList<Position> anchors,
            int waveIndex, LevelBand band, double healthMult, double armyAwarenessRange = 0, double armyFirstSeconds = 0)
        {
            if (evt == null || pick == null || side == BattleSide.None)
                return;

            Spawn(evt, BuildWaveEntries(pick, side, armyAwarenessRange, armyFirstSeconds), anchors, WorldEventSpawnKind.Wave, waveIndex, band, healthMult);
        }

        /// <summary>
        /// The spawn entry of a side's warlord (pure): the named boss's wcid, the side and the boss flag. No slot level
        /// (<see cref="NoSlotLevel"/>) and no uplift, which is what keeps a named boss's authored damage, defences and spells:
        /// the uplift, the combat guard, the magic ceiling and the damage ceiling all key on them, not on the spawn kind.
        /// </summary>
        internal static SpawnEntry BattleWarlordEntry(BossDef boss, BattleSide side)
            => new SpawnEntry(boss.NamedWcid, overflowChampion: false, WorldEventWaveEntryKind.Champion, synthetic: false,
                upliftLevel: 0, slotLevel: NoSlotLevel) { Side = side, Boss = true };

        /// <summary>
        /// Sends <paramref name="side"/>'s warlord from <paramref name="at"/> (its large portal): the named boss's entry stamped
        /// with the side and the boss flag, placed as a Wave-kind creature (so it has no ForceNearestPlayerTarget and the
        /// spawner's one-boss rule does not apply), sized and scaled before EnterWorld (<see cref="ApplyBattleWarlordWrites"/>), and
        /// given its authored intro on placement. Recorded as the side's boss once it is adopted. World thread.
        /// </summary>
        public void SpawnBattleWarlord(WorldEvent evt, BattleSide side, BossDef boss, Position at, BattleDef def,
            WorldEventBattleWarlordSizing.Result sizing)
        {
            if (evt == null || side == BattleSide.None || boss == null || boss.NamedWcid == 0 || at == null || def == null)
                return;

            var scaleMultiplier = ResolveBossScaleMultiplier(PropertyManager.GetDouble("world_events_boss_scale_multiplier").Item);

            // The crowd multiplier is 1: the warlord's health is the sizing alone (a named boss never takes the wave's crowd x pace).
            Spawn(evt, new List<SpawnEntry> { BattleWarlordEntry(boss, side) }, new List<Position> { at }, WorldEventSpawnKind.Wave,
                NoWaveIndex, default, 1.0, null,
                (i, creature) =>
                {
                    ApplyBattleWarlord(evt, creature, side, boss, def, sizing, scaleMultiplier);
                    return null;
                });
        }

        /// <summary>A warlord's pre-spawn writes (construction, world thread). Never throws.</summary>
        private void ApplyBattleWarlord(WorldEvent evt, Creature creature, BattleSide side, BossDef boss, BattleDef def,
            WorldEventBattleWarlordSizing.Result sizing, float scaleMultiplier)
        {
            try
            {
                var weenieHealth = creature.Health.MaxValue;
                var before = creature.ObjScale ?? 1.0f;

                ApplyBattleWarlordWrites(creature, sizing, def?.BossHealth ?? 0, scaleMultiplier);

                log.Info($"[WORLDEVENT] run={evt.RunId} battle warlord side={side} boss={boss.Id} wcid={creature.WeenieClassId} {creature.Name} " +
                         $"mode={sizing.Mode} rebase={sizing.Rebase} mult=x{sizing.Mult:F2} weenieHealth={weenieHealth} health={creature.Health.MaxValue} " +
                         $"flat={(def?.BossHealth > 0 ? def.BossHealth.ToString() : "no")} scale={before}->{creature.ObjScale ?? 1.0f}");
            }
            catch (Exception ex)
            {
                log.Error($"[WORLDEVENT] run={evt.RunId} battle warlord writes for wcid {creature.WeenieClassId} threw", ex);
            }
        }

        /// <summary>
        /// The writes themselves, on values (so a test can drive them with no dat and no store). The name is left alone (it is the
        /// named boss's own). The size is the standard boss one (world_events_boss_scale_multiplier, items included). The health is
        /// rebased to <c>sizing.Rebase</c> and multiplied by <c>sizing.Mult</c>, or is the flat <paramref name="flatHealth"/> when
        /// that is above 0. Never touches ForceNearestPlayerTarget: a warlord targets by the duel, then by the ordinary monster rules.
        /// </summary>
        internal static void ApplyBattleWarlordWrites(Creature creature, WorldEventBattleWarlordSizing.Result sizing, long flatHealth, float scaleMultiplier)
        {
            if (scaleMultiplier != 1.0f)
                creature.ApplyRuntimeScaleMultiplier(scaleMultiplier);

            if (flatHealth > 0)
            {
                // world_events_battle_warlord_health: the warlord's final max health, in place of the sizing.
                ApplyHealth(creature, (int)Math.Min(int.MaxValue, flatHealth));
                return;
            }

            if (sizing.Rebase != 0)
            {
                creature.Health.StartingValue = RebasedStartingValue(creature.Health.StartingValue, creature.Health.MaxValue, sizing.Rebase);
                creature.Health.Current = creature.Health.MaxValue;
            }

            if (sizing.Mult != 1.0 && double.IsFinite(sizing.Mult) && sizing.Mult > 0)
                ApplyHealth(creature, (int)Math.Min(int.MaxValue, Math.Max(1.0, Math.Round(creature.Health.MaxValue * sizing.Mult))));
        }
    }
}
