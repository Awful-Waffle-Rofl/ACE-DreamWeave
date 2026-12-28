using System.Text.Json.Serialization;

namespace ACE.Server.WorldEvents.Defs
{
    /// <summary>
    /// Objective kind. Parsed case-insensitively from GoalDef.Type. Hold is the "protect the targets" goal:
    /// it spawns the friendly targets in its <see cref="GoalDef.Protect"/> block and succeeds when enough of
    /// them are still alive after <see cref="GoalDef.HoldSeconds"/>. The objective itself is a later slice;
    /// WorldEventObjectiveFactory refuses Hold until then.
    /// </summary>
    public enum GoalType
    {
        KillCount,
        DestroySource,
        KillBoss,
        Hold,

        /// <summary>
        /// Two armies on one battlefield (World Events Battle): each side has portals that send waves at the other side and at
        /// any player, then each side's large portal brings out a warlord. The run is won when both warlords are dead, by any
        /// cause. Configured by <see cref="GoalDef.Battle"/>.
        /// </summary>
        Battle
    }

    /// <summary>
    /// MVP attribution rule. Parsed case-insensitively from GoalDef.MvpRule.
    /// </summary>
    public enum MvpRule
    {
        MostKills,
        KillingBlow,
        KillingBlowAndTopDamage
    }

    /// <summary>
    /// One entry from Content/events/axes/goals.json (TECH-DESIGN 5.4).
    /// </summary>
    public class GoalDef
    {
        [JsonPropertyName("id")]
        public string Id { get; set; }

        [JsonPropertyName("displayName")]
        public string DisplayName { get; set; }

        /// <summary>
        /// Random-roll weight, default 1: this goal's share among the compatible goals of the rolled source.
        /// 0 = never rolled (a pinned --goal still starts it).
        /// </summary>
        [JsonPropertyName("randomWeight")]
        public double RandomWeight { get; set; } = 1.0;

        [JsonPropertyName("type")]
        public string Type { get; set; }

        [JsonPropertyName("count")]
        public ScaledCount Count { get; set; }

        /// <summary>Hold only: seconds from the run going Active until the hold succeeds.</summary>
        [JsonPropertyName("holdSeconds")]
        public int HoldSeconds { get; set; }

        /// <summary>Hold only: the targets to protect. Required for a Hold goal, ignored by every other type.</summary>
        [JsonPropertyName("protect")]
        public ProtectDef Protect { get; set; }

        /// <summary>Battle only: the armies, portals, phases and timers. Required for a Battle goal, ignored by every other type.</summary>
        [JsonPropertyName("battle")]
        public BattleDef Battle { get; set; }

        /// <summary>
        /// Optional (any goal type): the run must stand a short walk from a Town Network portal drop, else its start is
        /// re-rolled near the nearest towns. Read by the goal's start-spot rule; null = no check.
        /// </summary>
        [JsonPropertyName("townReach")]
        public TownReachDef TownReach { get; set; }

        [JsonPropertyName("mvpRule")]
        public string MvpRule { get; set; }

        [JsonPropertyName("progressTemplate")]
        public string ProgressTemplate { get; set; }

        /// <summary>
        /// Optional outcome-line template for a Success announcement (2026-08-19). Tokens: {goal}, {anchor},
        /// {boss}, {noun}, {nounPlural}. Absent (the default, and every goal shipped before this field
        /// existed) keeps the legacy "{goal} at {anchor} succeeded!" shape. Overridden by the SOURCE's own
        /// successTemplate, but ONLY when this goal's <see cref="TypeKind"/> is <see cref="GoalType.DestroySource"/>
        /// - see <see cref="ACE.Server.WorldEvents.WorldEventComposition.SuccessTemplate"/>. A blank value is
        /// repaired to null with a diagnostic at load.
        /// </summary>
        [JsonPropertyName("successTemplate")]
        public string SuccessTemplate { get; set; }

        /// <summary>
        /// Optional outcome-line template for every Failed* announcement (2026-08-19). Tokens: {goal},
        /// {anchor}, {boss}, {noun}, {nounPlural}, {reason}. Absent keeps the legacy
        /// "{goal} at {anchor} failed - {reason}." shape. Same SOURCE-override and DestroySource-only rule as
        /// <see cref="SuccessTemplate"/>.
        /// </summary>
        [JsonPropertyName("failTemplate")]
        public string FailTemplate { get; set; }

        /// <summary>
        /// Optional: a longer maximum run length for this goal, in seconds (0 / absent = none). The run's
        /// effective maximum is the LARGER of the run's own maximum (the default or an override) and this, so
        /// a goal value never shortens a run - see WorldEvent.ResolveMaxDuration. Authored as the LAST key of
        /// a goal object.
        /// </summary>
        [JsonPropertyName("maxDurationSeconds")]
        public int MaxDurationSeconds { get; set; }

        /// <summary>
        /// Computed at load time from <see cref="Type"/> (case-insensitive). Never read from JSON.
        /// </summary>
        [JsonIgnore]
        public GoalType TypeKind { get; set; }

        /// <summary>
        /// Computed at load time from <see cref="MvpRule"/> (case-insensitive). Never read from JSON.
        /// </summary>
        [JsonIgnore]
        public MvpRule RuleKind { get; set; }
    }
}
