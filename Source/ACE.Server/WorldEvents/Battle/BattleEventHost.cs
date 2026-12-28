using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Entity;
using ACE.Server.Managers;
using ACE.Server.WorldEvents.Defs;
using ACE.Server.WorldObjects;

using log4net;

namespace ACE.Server.WorldEvents.Battle
{
    /// <summary>
    /// The production <see cref="IBattleHost"/>: the run's spawner, its ordinary wave step (WorldEvent.SpawnObjectiveWave, which
    /// re-samples the audience, evaluates the pace and sizes the pick) and its announcements. Side A is the first composed
    /// family, side B the second; each side's warlord is the named boss composed for it (Composition.BattleWarlords).
    /// </summary>
    internal sealed class BattleEventHost : IBattleHost
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(BattleEventHost));

        private readonly WorldEvent evt;
        private readonly BattleDef def;

        // The goal's block with the live settings applied, read at each wave and warlord (null: the block as it stands).
        private readonly Func<BattleDef> settings;

        private readonly Func<WorldEventAreaPlan> areaPlan;
        private List<BattlePortalSpot> spots;

        /// <summary>The named boss each side's warlord was made from (Composition.BattleWarlords), kept for the placement retry.</summary>
        private readonly Dictionary<BattleSide, BossDef> warlords = new Dictionary<BattleSide, BossDef>();

        public BattleEventHost(WorldEvent evt, BattleDef def, Func<WorldEventAreaPlan> areaPlan, Func<BattleDef> settings = null)
        {
            this.evt = evt;
            this.def = def;
            this.settings = settings;
            this.areaPlan = areaPlan ?? (() => null);
        }

        private WorldEventSpawner Spawner => evt.Spawner;

        /// <summary>The wave and warlord values in force now: the live settings over the goal's block; the block itself if they cannot be read.</summary>
        private BattleDef Live()
        {
            try
            {
                return settings?.Invoke() ?? def;
            }
            catch (Exception ex)
            {
                log.Error($"[WORLDEVENT] run={evt?.RunId} battle settings read threw; the goal's own values are used", ex);
                return def;
            }
        }

        private List<BattlePortalSpot> Spots => spots ??= WorldEventBattleRules.PortalSpots(areaPlan(), def.Radius);

        /// <summary>The family a side draws from: the first composed family is side A, the second side B (null when the run composed fewer).</summary>
        private FamilyDef FamilyOf(BattleSide side)
        {
            var families = evt.Composition?.Families;
            var index = side == BattleSide.A ? 0 : 1;

            return families != null && index < families.Count ? families[index] : null;
        }

        public void PlacePortals() => Spawner.SpawnBattlePortals(evt, def, Spots, evt.Composition?.AnchorPosition);

        public int LiveCount(BattleSide side) => Spawner.LiveBattleCount(side);

        public int AudienceCount => evt.Audience.Count;

        public double SourceWaveIntervalSeconds => evt.Composition?.Source?.EffectiveWaveIntervalSeconds ?? 0;

        /// <summary>
        /// The battle's wave size as the wave pick's own (a copy flagged Owns*), so the global world_events_wave_count_* dials, which
        /// tune the theme waves of other goal types, never replace it. The battle's own settings (army_wave_size_*) are already
        /// applied in <paramref name="size"/>. Null stays null.
        /// </summary>
        internal static ScaledCount OwnedWaveSize(ScaledCount size)
            => size == null ? null : new ScaledCount
            {
                Base = size.Base,
                PerParticipant = size.PerParticipant,
                Cap = size.Cap,
                PlayersFrom = size.PlayersFrom,
                PlayersUpTo = size.PlayersUpTo,
                OwnsBase = true,
                OwnsPerParticipant = true,
                OwnsCap = true,
            };

        public bool SendWave(BattleSide side, double now, bool initial, string trigger, int maxAlive)
        {
            var family = FamilyOf(side);
            var anchors = WorldEventSpawner.BattleWaveAnchors(evt.Composition?.AnchorPosition, Spots, side);
            var live = Live();

            if (family == null || anchors.Count == 0)
            {
                log.Warn($"[WORLDEVENT] run={evt.RunId} battle side {side} has no family or no portal; no wave");
                return false;
            }

            var wave = new WorldEventObjectiveWave
            {
                // This side's roster and this side's count against its own cap, not the union roster and the field's total.
                Roster = family,
                Alive = () => Spawner.LiveBattleCount(side),
                SizingTheme = theme => theme?.WithHoldSizing(OwnedWaveSize(live.WaveSize), maxAlive),
                Place = pick => Spawner.SpawnBattleWave(evt, side, pick.Pick, anchors, pick.WaveIndex, pick.Band, pick.HealthMult, live.ArmyAwarenessRange, live.ArmyFirstSeconds),
                SkipThemeWaveLine = true
            };

            return evt.SpawnObjectiveWave(now, initial, trigger, wave);
        }

        public bool IssueBosses(double now)
        {
            var composed = evt.Composition?.BattleWarlords;

            if (composed == null || composed.Count != 2 || composed[0] == null || composed[1] == null)
            {
                log.Warn($"[WORLDEVENT] run={evt.RunId} battle has no composed warlords; nothing sent for either side");
                return false;
            }

            foreach (var side in new[] { BattleSide.A, BattleSide.B })
            {
                if (WorldEventSpawner.BattleBossAnchor(evt.Composition?.AnchorPosition, Spots, side) == null)
                {
                    log.Warn($"[WORLDEVENT] run={evt.RunId} battle side {side} has no portal to send its warlord from; nothing sent for either side");
                    return false;
                }
            }

            warlords[BattleSide.A] = composed[0];
            warlords[BattleSide.B] = composed[1];

            SendBosses(new[] { BattleSide.A, BattleSide.B });

            return true;
        }

        private void SendBosses(IEnumerable<BattleSide> sides)
        {
            // Read once for both warlords (a retry reads it again): the health and kill-share settings apply as each warlord is made.
            var live = Live();

            foreach (var side in sides)
            {
                var anchor = WorldEventSpawner.BattleBossAnchor(evt.Composition?.AnchorPosition, Spots, side);
                var boss = warlords[side];
                var sizing = evt.ResolveBattleWarlordSizing(boss, live.WarlordKillShare);

                Spawner.SpawnBattleWarlord(evt, side, boss, anchor, live, sizing);
            }
        }

        public bool RetryBosses(double now)
        {
            var missing = new[] { BattleSide.A, BattleSide.B }
                .Where(side => Spawner.BattleBossGuid(side) == 0 && warlords.ContainsKey(side))
                .ToList();

            if (missing.Count == 0)
                return false;

            log.Warn($"[WORLDEVENT] run={evt.RunId} battle retrying the warlord of side {string.Join(", ", missing)}");

            SendBosses(missing);

            return true;
        }

        public bool BossGone(BattleSide side)
        {
            var boss = Spawner.BattleBoss(side);

            return boss != null && (boss.IsDead || boss.IsDestroyed);
        }

        public uint BossGuid(BattleSide side) => Spawner.BattleBossGuid(side);

        public BattleSide BossSideOf(uint guid) => Spawner.BattleBossSideOf(guid);

        public bool BeginDuel(TimeSpan duration)
            => WorldEventBattleDuel.Begin(Spawner.BattleBoss(BattleSide.A), Spawner.BattleBoss(BattleSide.B), duration);

        public void March(double now)
        {
            var live = Spawner.LiveBattleCreatures();

            // A creature in the warlord duel is never marched (the duel owns its target), and never a march target either. Idle
            // creatures march; so does an awake one still inside its opening window that is not on the other army yet.
            var idle = live.Where(c => c.PhysicsObj != null && c.MayBattleMarch()).ToList();

            if (idle.Count == 0)
                return;

            var arena = evt.Arena;
            var perimeter = evt.BattlePerimeter;

            // A player in the band between the containment line (R - margin) and R is not offered: TryBattleMarch sets AttackTarget
            // directly, past the FindNextTarget perimeter filter, and a creature walking to such a player crosses the line, is sent
            // home, sleeps, and is marched again. BattlePerimeter.IsMarchCandidate is the perimeter's own rule (null perimeter: keep all).
            var players = arena == null
                ? new List<Creature>()
                : PlayerManager.GetAllOnline()
                    .Where(p => p != null && !p.IsDead && !p.Teleporting && p.Attackable && p.PhysicsObj != null && arena.Contains(p.Location)
                        && BattlePerimeter.IsMarchCandidate(perimeter, p.Location))
                    .Cast<Creature>()
                    .ToList();

            var marched = 0;

            foreach (var monster in idle)
            {
                var side = monster.BattleSide;

                // The enemy army (never its own side, never a creature of no side) and every player in the arena.
                var targets = live.Where(o => o.BattleSide != BattleSide.None && o.BattleSide != side).Concat(players).ToList();

                if (monster.TryBattleMarch(targets))
                    marched++;
            }

            if (marched > 0)
                log.Debug($"[WORLDEVENT] run={evt.RunId} battle march: {marched} of {idle.Count} idle army creatures took a target");
        }

        public void Announce(string line) => evt.AnnounceInRun(line);
    }
}
