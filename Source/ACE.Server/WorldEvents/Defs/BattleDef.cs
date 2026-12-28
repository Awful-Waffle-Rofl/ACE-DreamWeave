using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

using ACE.Server.WorldEvents.Battle;

namespace ACE.Server.WorldEvents.Defs
{
    /// <summary>
    /// One layer of a Battle portal's spinning-sky stack (the same fields a Hold portal part carries, minus the wcid: the wcid is
    /// the side's colour, see <see cref="BattlePortalsDef"/>). Offsets and scale are for a portal at scale 1; the large and
    /// medium scales multiply them (WorldEventHoldRules.ScalePortalParts).
    /// </summary>
    public class BattlePortalLayerDef
    {
        [JsonPropertyName("scale")]
        public float Scale { get; set; } = 1f;

        [JsonPropertyName("speed")]
        public float Speed { get; set; } = 1f;

        [JsonPropertyName("dx")]
        public float Dx { get; set; }

        [JsonPropertyName("dy")]
        public float Dy { get; set; }

        [JsonPropertyName("dz")]
        public float Dz { get; set; }

        [JsonPropertyName("pitch")]
        public float Pitch { get; set; }

        [JsonPropertyName("yaw")]
        public float Yaw { get; set; }
    }

    /// <summary>
    /// battle.portals: how the six portals look. Every layer of a side's portals uses that side's colour (a Sky Rift decor wcid,
    /// 1002642-1002649 in the registry); a large portal is the layer stack at <see cref="LargeScale"/>, a medium one at
    /// <see cref="MediumScale"/>. The portals are inert decor: never a creature, never attackable, never usable.
    /// </summary>
    public class BattlePortalsDef
    {
        public const double MinScale = 0.1;
        public const double MaxScale = 3.0;

        [JsonPropertyName("sideAWcid")]
        public uint SideAWcid { get; set; }

        [JsonPropertyName("sideBWcid")]
        public uint SideBWcid { get; set; }

        [JsonPropertyName("largeScale")]
        public double LargeScale { get; set; } = 0.9;

        [JsonPropertyName("mediumScale")]
        public double MediumScale { get; set; } = 0.55;

        [JsonPropertyName("layers")]
        public List<BattlePortalLayerDef> Layers { get; set; } = new List<BattlePortalLayerDef>();

        /// <summary>The wcid a side's portals are made of (0 for <see cref="BattleSide.None"/>).</summary>
        public uint WcidFor(BattleSide side) => side == BattleSide.A ? SideAWcid : side == BattleSide.B ? SideBWcid : 0;
    }

    /// <summary>
    /// The goals.json "battle" block of a goal of type Battle: two armies, side A (the first composed family) and side B (the
    /// second), each with one large and two medium portals, then each side's large portal brings out a warlord (a named world-event boss). Every value
    /// the owner has not confirmed is a field here, never a constant.
    /// </summary>
    public class BattleDef
    {
        /// <summary>The player-facing line when the warlords arrive. {anchor} is the place.</summary>
        public const string DefaultBossesArriveLine = "The warlords step through. They settle their own feud first.";

        /// <summary>The line when the duel is over.</summary>
        public const string DefaultDuelEndLine = "The warlords turn on everyone else.";

        /// <summary>Portal radius from the anchor in metres (WorldEventBattleLayout.MinRadius to MaxRadius).</summary>
        [JsonPropertyName("radius")]
        public double Radius { get; set; } = WorldEventBattleLayout.DefaultRadius;

        /// <summary>Seconds from the run going Active until the warlords arrive. Provisional.</summary>
        [JsonPropertyName("wavePhaseSeconds")]
        public int WavePhaseSeconds { get; set; } = 360;

        /// <summary>Seconds the two warlords fight only each other. Provisional.</summary>
        [JsonPropertyName("duelSeconds")]
        public int DuelSeconds { get; set; } = 30;

        /// <summary>Seconds after the duel for both warlords to die; past it the run fails. Provisional.</summary>
        [JsonPropertyName("bossPhaseSeconds")]
        public int BossPhaseSeconds { get; set; } = 330;

        /// <summary>
        /// Waves keep spawning from the moment the warlords are sent - through the duel window AND the boss phase - each as soon as
        /// the side's last one is killed. This (0 to 1, 0 excluded) divides the resend interval of a wave that never arrived from
        /// then on, so 0.5 doubles it. Provisional.
        /// </summary>
        [JsonPropertyName("bossPhaseWaveRateMultiplier")]
        public double BossPhaseWaveRateMultiplier { get; set; } = 0.5;

        /// <summary>The default for <see cref="ArmyAwarenessRange"/>, in metres: wide enough to reach the far side of the field (the portals stand about 2 x radius apart).</summary>
        public const double DefaultArmyAwarenessRange = 75.0;

        /// <summary>The default for <see cref="ArmyFirstSeconds"/>.</summary>
        public const double DefaultArmyFirstSeconds = 10.0;

        /// <summary>
        /// Metres: the VisualAwarenessRange stamped on every wave creature of either army at spawn (not the warlords), so an army
        /// notices the other army across the whole field and a player within it wakes the creature. Above 0 and at most
        /// <see cref="ACE.Server.WorldObjects.Creature.MaxChaseRange"/>. The server's mob_awareness_range multiplier still applies on top.
        /// </summary>
        [JsonPropertyName("armyAwarenessRange")]
        public double ArmyAwarenessRange { get; set; } = DefaultArmyAwarenessRange;

        /// <summary>
        /// Seconds from its spawn during which a wave creature goes only for the OTHER army whenever one is in range (it falls back
        /// to ordinary targeting, players included, when none is). 0 turns the preference off.
        /// </summary>
        [JsonPropertyName("armyFirstSeconds")]
        public double ArmyFirstSeconds { get; set; } = DefaultArmyFirstSeconds;

        /// <summary>
        /// Seconds before a side's wave that never arrived (never seen standing) is resent; 0 reads the source theme's
        /// waveIntervalSeconds. A wave that arrived is followed by the next as soon as it is killed (WorldEventBattleRules.WaveDue).
        /// </summary>
        [JsonPropertyName("waveIntervalSeconds")]
        public double WaveIntervalSeconds { get; set; }

        /// <summary>Seconds after the run goes Active before the first wave.</summary>
        [JsonPropertyName("firstWaveDelaySeconds")]
        public double FirstWaveDelaySeconds { get; set; } = 3;

        /// <summary>One side's wave size by participants (the pick is cut to the room under <see cref="MaxAlivePerSide"/>).</summary>
        [JsonPropertyName("waveSize")]
        public ScaledCount WaveSize { get; set; }

        /// <summary>
        /// How many creatures of one side may stand at once, by participants; each side is topped up to it independently (the
        /// warlords do not count). Resolve picks min(cap, base + ceil(perParticipant * participants)), at least base.
        /// </summary>
        [JsonPropertyName("maxAlivePerSide")]
        public ScaledCount MaxAlivePerSide { get; set; }

        /// <summary>
        /// The share of a standard boss's health each warlord gets (0.1 to 1; default 0.5, half of a standard boss each): exactly what a
        /// Kill Boss of the same BossDef would get from the same inputs (throughput or power, WorldEventBattleWarlordSizing), times this,
        /// applied after the standard clamp, because two warlords must both die inside the boss phase. Provisional.
        /// </summary>
        [JsonPropertyName("warlordKillShare")]
        public double WarlordKillShare { get; set; } = WorldEventBattleWarlordSizing.DefaultKillShare;

        /// <summary>
        /// A flat warlord max health in place of the sizing; 0 uses the sizing. Runtime only: set from the
        /// world_events_battle_warlord_health setting (WorldEventBattleSettingsResolver), never read from goals.json.
        /// </summary>
        [JsonIgnore]
        public long BossHealth { get; set; }

        /// <summary>
        /// The run's length limit chosen together with this block, in seconds: world_events_battle_run_max_seconds (else the goal's
        /// maxDurationSeconds), never below <see cref="TotalSeconds"/>. 0 = not resolved (a block read straight from goals.json).
        /// Runtime only: set by WorldEventBattleSettingsResolver, so the limit and the phase clock come from ONE snapshot.
        /// </summary>
        [JsonIgnore]
        public int RunMaxSeconds { get; set; }

        [JsonPropertyName("bossesArriveLine")]
        public string BossesArriveLine { get; set; } = DefaultBossesArriveLine;

        [JsonPropertyName("duelEndLine")]
        public string DuelEndLine { get; set; } = DefaultDuelEndLine;

        [JsonPropertyName("portals")]
        public BattlePortalsDef Portals { get; set; }

        /// <summary>Clearances and the anchor search radius for the start-spot check; null reads the ClearAreaDef defaults.</summary>
        [JsonPropertyName("clearArea")]
        public ClearAreaDef ClearArea { get; set; }

        /// <summary>The whole run's length with no slack: wave phase + duel + boss phase, in seconds.</summary>
        [JsonIgnore]
        public int TotalSeconds => WavePhaseSeconds + DuelSeconds + BossPhaseSeconds;

        /// <summary>
        /// A copy a run may overwrite (the settings overlay of WorldEventBattleSettingsResolver): the two ScaledCounts are copied so
        /// the shared goals.json def is never touched; the portals, clear area and text are shared (the overlay never writes them).
        /// </summary>
        internal BattleDef CloneForRun()
        {
            var copy = (BattleDef)MemberwiseClone();

            copy.WaveSize = CopyCount(WaveSize);
            copy.MaxAlivePerSide = CopyCount(MaxAlivePerSide);

            return copy;
        }

        private static ScaledCount CopyCount(ScaledCount c)
            => c == null ? null : new ScaledCount { Base = c.Base, PerParticipant = c.PerParticipant, Cap = c.Cap };

        /// <summary>The interval between waves while the warlords stand: the wave interval divided by the rate multiplier.</summary>
        public static double BossPhaseInterval(double waveInterval, double rateMultiplier)
            => rateMultiplier > 0 && double.IsFinite(rateMultiplier) ? waveInterval / Math.Min(1.0, rateMultiplier) : waveInterval;

        /// <summary>
        /// Null when the block is usable; otherwise why not. Run by the axis loader, which drops the goal with the reason. Pure.
        /// </summary>
        public static string Validate(BattleDef def, int maxDurationSeconds)
        {
            if (def == null)
                return "has no battle block";

            var radius = WorldEventBattleLayout.Validate(def.Radius);

            if (radius != null)
                return "has an invalid battle.radius (" + radius + ")";

            if (def.WavePhaseSeconds < 1 || def.DuelSeconds < 1 || def.BossPhaseSeconds < 1)
                return "has a non-positive battle.wavePhaseSeconds, duelSeconds or bossPhaseSeconds";

            if (!double.IsFinite(def.ArmyAwarenessRange) || def.ArmyAwarenessRange <= 0 || def.ArmyAwarenessRange > ACE.Server.WorldObjects.Creature.MaxChaseRange)
                return $"has an invalid battle.armyAwarenessRange (above 0 and at most {ACE.Server.WorldObjects.Creature.MaxChaseRange:0} metres)";

            if (!double.IsFinite(def.ArmyFirstSeconds) || def.ArmyFirstSeconds < 0)
                return "has an invalid battle.armyFirstSeconds (0 or more; 0 turns the preference off)";

            if (!double.IsFinite(def.BossPhaseWaveRateMultiplier) || def.BossPhaseWaveRateMultiplier <= 0 || def.BossPhaseWaveRateMultiplier > 1)
                return "has an invalid battle.bossPhaseWaveRateMultiplier (above 0 and at most 1)";

            if (!double.IsFinite(def.WaveIntervalSeconds) || def.WaveIntervalSeconds < 0 || def.WaveIntervalSeconds > 600)
                return "has an invalid battle.waveIntervalSeconds (0 to 600; 0 reads the source)";

            if (!double.IsFinite(def.FirstWaveDelaySeconds) || def.FirstWaveDelaySeconds < 0 || def.FirstWaveDelaySeconds > 120)
                return "has an invalid battle.firstWaveDelaySeconds (0 to 120)";

            if (!ValidCount(def.WaveSize, 1, 40))
                return "has an invalid battle.waveSize (base at least 1, cap at least base, at most 40, perParticipant 0 or more)";

            if (!ValidCount(def.MaxAlivePerSide, 1, 100))
                return "has an invalid battle.maxAlivePerSide (base at least 1, cap at least base, at most 100, perParticipant 0 or more)";

            if (!double.IsFinite(def.WarlordKillShare) || def.WarlordKillShare < WorldEventBattleWarlordSizing.MinKillShare || def.WarlordKillShare > WorldEventBattleWarlordSizing.MaxKillShare)
                return $"has an invalid battle.warlordKillShare ({WorldEventBattleWarlordSizing.MinKillShare} to {WorldEventBattleWarlordSizing.MaxKillShare})";

            if (string.IsNullOrWhiteSpace(def.BossesArriveLine) || string.IsNullOrWhiteSpace(def.DuelEndLine))
                return "has a blank battle.bossesArriveLine or duelEndLine";

            var portals = def.Portals;

            if (portals == null || portals.SideAWcid == 0 || portals.SideBWcid == 0 || portals.SideAWcid == portals.SideBWcid)
                return "has invalid battle.portals (each side needs its own wcid, and the two must differ)";

            if (!ValidScale(portals.LargeScale) || !ValidScale(portals.MediumScale) || portals.MediumScale > portals.LargeScale)
                return $"has an invalid battle.portals scale ({BattlePortalsDef.MinScale} to {BattlePortalsDef.MaxScale}, medium not above large)";

            if (portals.Layers == null || portals.Layers.Count == 0 || portals.Layers.Count > 12)
                return "has battle.portals with no layers (1 to 12)";

            foreach (var layer in portals.Layers)
            {
                if (layer == null || !(layer.Scale > 0) || !(layer.Speed > 0) || !double.IsFinite(layer.Scale) || !double.IsFinite(layer.Speed)
                    || !double.IsFinite(layer.Dx) || !double.IsFinite(layer.Dy) || !double.IsFinite(layer.Dz)
                    || !double.IsFinite(layer.Pitch) || !double.IsFinite(layer.Yaw))
                    return "has an invalid battle.portals layer (finite values, scale and speed above 0)";
            }

            if (def.ClearArea != null && ClearAreaDef.IsInvalid(def.ClearArea))
                return "has an invalid battle.clearArea (see protect.clearArea for the ranges)";

            // The run's own ceiling must be at least the phase total. The shipped goal sets it EQUAL (a 12-minute run), so the engine's
            // timeout may end the boss phase a few seconds early (the duel starts a tick or two after the wave phase); the failure
            // outcome and text are the same as the objective's own. A larger ceiling would let the objective's clock decide.
            var needed = def.TotalSeconds;

            if (maxDurationSeconds < needed)
                return $"has maxDurationSeconds {maxDurationSeconds} below wavePhaseSeconds + duelSeconds + bossPhaseSeconds ({needed})";

            return null;
        }

        private static bool ValidScale(double s) => double.IsFinite(s) && s >= BattlePortalsDef.MinScale && s <= BattlePortalsDef.MaxScale;

        private static bool ValidCount(ScaledCount c, int minBase, int maxCap)
            => c != null && c.Base >= minBase && c.Cap >= c.Base && c.Cap <= maxCap && double.IsFinite(c.PerParticipant) && c.PerParticipant >= 0;
    }
}
