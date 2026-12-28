using System.Collections.Generic;

using ACE.Server.WorldObjects;

using B = ACE.Server.WorldEvents.BattleKeys;

namespace ACE.Server.WorldEvents
{
    /// <summary>
    /// The short names of the Battle goal's settings rows (WorldEventSettingsRegistry.Battle.cs), one constant each so a typo is a
    /// compile error. Each row's property is "world_events_battle_" + the key. Every key is also unique across the whole registry
    /// (the registry looks a row up by key or property name alone), which is why the wave and cap rows say "army_".
    /// </summary>
    public static class BattleKeys
    {
        public const string PropertyPrefix = "world_events_battle_";

        // ---- warlords ----
        public const string WarlordKillShare = "warlord_kill_share";
        public const string WarlordHealth = "warlord_health";

        // ---- timers ----
        public const string WavePhaseSeconds = "wave_phase_seconds";
        public const string DuelSeconds = "duel_seconds";
        public const string BossPhaseSeconds = "boss_phase_seconds";
        public const string RunMaxSeconds = "run_max_seconds";

        // ---- armies ----
        public const string ArmyAwarenessRange = "army_awareness_range";
        public const string ArmyFirstSeconds = "army_first_seconds";
        public const string ArmyWaveIntervalSeconds = "army_wave_interval_seconds";
        public const string ArmyFirstWaveDelaySeconds = "army_first_wave_delay_seconds";
        public const string BossPhaseWaveRate = "boss_phase_wave_rate";
        public const string ArmyWaveSizeBase = "army_wave_size_base";
        public const string ArmyWaveSizePerPlayer = "army_wave_size_per_player";
        public const string ArmyWaveSizeCap = "army_wave_size_cap";
        public const string ArmyMaxAliveBase = "army_max_alive_base";
        public const string ArmyMaxAlivePerPlayer = "army_max_alive_per_player";
        public const string ArmyMaxAliveCap = "army_max_alive_cap";
    }

    /// <summary>
    /// The Battle goal's settings rows, so its numbers can be tuned live without a content deploy, as Hold's are. Every row is
    /// scoped to <see cref="BattleScope"/> (a global caller can never write one) and overrides the goals.json "battle" block
    /// value at its JsonPath when set; not set (the rule in the row) is the JSON value. The ranges are BattleDef.Validate's where
    /// it has one. The consumer is WorldEventBattleSettingsResolver, which overlays the rows on a copy of the goal's BattleDef.
    ///
    /// When: warlord rows are read as each warlord is made; timer rows are latched when the run is staged (the objective is built);
    /// the army and wave rows are re-read at every wave (or tick) so a running battle sees them. The same When type as the Hold rows.
    /// </summary>
    public sealed partial class WorldEventSettingsRegistry
    {
        /// <summary>The goal type the Battle rows are scoped to.</summary>
        public const string BattleGoalType = "battle";

        public static readonly SettingScope BattleScope = SettingScope.Goal(BattleGoalType);

        public const string GroupBattleWarlords = "battle_warlords";
        public const string GroupBattleTimers = "battle_timers";
        public const string GroupBattleArmies = "battle_armies";

        private static WorldEventSettingRow Bt(string group, string key, SettingKind kind, double min, double max, SettingUnsetRule unset, When when,
            string json, string description) =>
            new WorldEventSettingRow
            {
                Key = key, PropertyName = B.PropertyPrefix + key, Group = group, Kind = kind, Scope = BattleScope,
                CodeDefault = unset == SettingUnsetRule.NegativeIsUnset ? "-1" : "0", Min = min, Max = max, Unset = unset, JsonPath = json,
                Applies = when == When.NextRun ? SettingApplies.NextRun : SettingApplies.Live, WhenLabel = WhenLabelOf(when),
                Description = description + WhenNote(when)
            };

        // 0 is "not set" (the range starts above 0) / 0 is a real value, -1 is "not set".
        private static WorldEventSettingRow BtPos(string group, string key, SettingKind kind, double min, double max, When when, string json, string description) =>
            Bt(group, key, kind, min, max, SettingUnsetRule.NonPositiveIsUnset, when, json, description);

        private static WorldEventSettingRow BtNeg(string group, string key, SettingKind kind, double min, double max, When when, string json, string description) =>
            Bt(group, key, kind, min, max, SettingUnsetRule.NegativeIsUnset, when, json, description);

        internal static IEnumerable<WorldEventSettingRow> BattleRows()
        {
            // ---- the warlords: read as each warlord is made (a retry of an unplaced warlord included) ----
            yield return BtPos(GroupBattleWarlords, B.WarlordKillShare, D, 0.1, 1, When.NextSpawn, "battle.warlordKillShare",
                "The share of a standard named boss's health each warlord gets, applied after the standard clamp (0.5 = half a boss each; goals.json battle.warlordKillShare).");
            yield return BtPos(GroupBattleWarlords, B.WarlordHealth, L, 1000, 10000000, When.NextSpawn, null,
                "A flat max health for each warlord in place of its sizing (the warlord's final max health). Not set: the sizing.");

            // ---- the run's clock: latched once, when the run is staged ----
            yield return BtPos(GroupBattleTimers, B.WavePhaseSeconds, L, 10, 3600, When.NextRun, "battle.wavePhaseSeconds",
                "Seconds from the run going active until the warlords arrive.");
            yield return BtPos(GroupBattleTimers, B.DuelSeconds, L, 5, 600, When.NextRun, "battle.duelSeconds",
                "Seconds the two warlords fight only each other.");
            yield return BtPos(GroupBattleTimers, B.BossPhaseSeconds, L, 30, 3600, When.NextRun, "battle.bossPhaseSeconds",
                "Seconds after the duel for both warlords to die; past it the run fails.");
            yield return BtPos(GroupBattleTimers, B.RunMaxSeconds, L, 600, 7200, When.NextRun, "maxDurationSeconds",
                "The Battle run's length limit (goals.json maxDurationSeconds). 600 is the engine's floor for any run (WorldEvent.DefaultMaxDurationSeconds). Never below wave_phase_seconds + duel_seconds + boss_phase_seconds as they stand: a shorter value is raised to that total.");

            // ---- the armies and their waves: re-read at every wave or tick ----
            yield return BtPos(GroupBattleArmies, B.ArmyAwarenessRange, D, 1, Creature.MaxChaseRange, When.NextWave, "battle.armyAwarenessRange",
                "Metres: the awareness range stamped on each wave creature of either army at spawn. At most the monsters' chase range, 96.");
            yield return BtNeg(GroupBattleArmies, B.ArmyFirstSeconds, D, 0, 600, When.NextWave, "battle.armyFirstSeconds",
                "Seconds from its spawn during which a wave creature goes only for the other army when one is in range (0 = off).");
            yield return BtNeg(GroupBattleArmies, B.ArmyWaveIntervalSeconds, D, 0, 600, When.Live, "battle.waveIntervalSeconds",
                "Seconds before a side's wave that never arrived is resent (0 = the source theme's own interval). A wave that arrived is followed by the next as soon as it is killed.");
            yield return BtNeg(GroupBattleArmies, B.ArmyFirstWaveDelaySeconds, D, 0, 120, When.Live, "battle.firstWaveDelaySeconds",
                "Seconds after the run goes active before the first wave. Only matters before a side's first wave has gone.");
            yield return BtPos(GroupBattleArmies, B.BossPhaseWaveRate, D, 0.05, 1, When.Live, "battle.bossPhaseWaveRateMultiplier",
                "Once the warlords are sent, the resend interval is divided by this (1 = unchanged). A killed wave is still followed at once.");
            yield return BtPos(GroupBattleArmies, B.ArmyWaveSizeBase, L, 1, 40, When.NextWave, "battle.waveSize.base",
                "Creatures in one side's wave before any player is counted.");
            yield return BtNeg(GroupBattleArmies, B.ArmyWaveSizePerPlayer, D, 0, 20, When.NextWave, "battle.waveSize.perParticipant",
                "Extra creatures per player in one side's wave.");
            yield return BtPos(GroupBattleArmies, B.ArmyWaveSizeCap, L, 1, 40, When.NextWave, "battle.waveSize.cap",
                "The largest a side's wave gets (never below the base).");
            yield return BtPos(GroupBattleArmies, B.ArmyMaxAliveBase, L, 1, 100, When.Live, "battle.maxAlivePerSide.base",
                "Creatures of one side that may stand at once, before any player is counted (the warlords do not count).");
            yield return BtNeg(GroupBattleArmies, B.ArmyMaxAlivePerPlayer, D, 0, 50, When.Live, "battle.maxAlivePerSide.perParticipant",
                "Extra creatures per player that one side may have standing.");
            yield return BtPos(GroupBattleArmies, B.ArmyMaxAliveCap, L, 1, 100, When.Live, "battle.maxAlivePerSide.cap",
                "The most creatures one side may have standing (never below the base).");
        }
    }
}
