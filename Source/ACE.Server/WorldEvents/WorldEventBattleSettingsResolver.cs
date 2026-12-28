using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using ACE.Server.WorldEvents.Defs;

using B = ACE.Server.WorldEvents.BattleKeys;

using log4net;

namespace ACE.Server.WorldEvents
{
    /// <summary>
    /// Resolves the Battle settings (WorldEventSettingsRegistry.Battle.cs) over a goal's goals.json "battle" block. Pure over its
    /// inputs: the goal def and a property lookup (property name to its stored value as invariant text, or null for the shipped default).
    ///
    /// Per row, as the Hold resolver: a SET property wins, clamped to the row's range; a row not set takes the goal def's value at
    /// the row's JsonPath, not clamped (the axis loader validated it). <see cref="Effective(GoalDef, Func{string, string})"/> overlays
    /// the result on a COPY of the goal's <see cref="BattleDef"/>, so the shared goals.json def is never written and every consumer
    /// reads the same BattleDef fields it always did. The live property read is guarded: a failed read means "no overrides".
    /// </summary>
    public static class WorldEventBattleSettingsResolver
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(WorldEventBattleSettingsResolver));

        /// <summary>The goal's BattleDef with the live settings applied (a copy); null when the goal has no battle block.</summary>
        public static BattleDef Effective(GoalDef goal) => Effective(goal, ReadLive);

        /// <summary>The goal's BattleDef with the settings <paramref name="lookup"/> returns applied (a copy); null when the goal has no battle block.</summary>
        public static BattleDef Effective(GoalDef goal, Func<string, string> lookup)
        {
            if (lookup == null)
                throw new ArgumentNullException(nameof(lookup));

            var json = goal?.Battle;

            if (json == null)
                return null;

            var def = json.CloneForRun();

            double? Num(string key) => ResolveRow(goal, key, lookup).Number;

            // The warlords.
            def.WarlordKillShare = Num(B.WarlordKillShare) ?? def.WarlordKillShare;
            def.BossHealth = (long)Math.Round(Num(B.WarlordHealth) ?? 0, MidpointRounding.AwayFromZero);

            // The clock.
            def.WavePhaseSeconds = Whole(Num(B.WavePhaseSeconds), def.WavePhaseSeconds);
            def.DuelSeconds = Whole(Num(B.DuelSeconds), def.DuelSeconds);
            def.BossPhaseSeconds = Whole(Num(B.BossPhaseSeconds), def.BossPhaseSeconds);

            // The armies.
            def.ArmyAwarenessRange = Num(B.ArmyAwarenessRange) ?? def.ArmyAwarenessRange;
            def.ArmyFirstSeconds = Num(B.ArmyFirstSeconds) ?? def.ArmyFirstSeconds;
            def.WaveIntervalSeconds = Num(B.ArmyWaveIntervalSeconds) ?? def.WaveIntervalSeconds;
            def.FirstWaveDelaySeconds = Num(B.ArmyFirstWaveDelaySeconds) ?? def.FirstWaveDelaySeconds;
            def.BossPhaseWaveRateMultiplier = Num(B.BossPhaseWaveRate) ?? def.BossPhaseWaveRateMultiplier;

            Overlay(def.WaveSize, Num(B.ArmyWaveSizeBase), Num(B.ArmyWaveSizePerPlayer), Num(B.ArmyWaveSizeCap));
            Overlay(def.MaxAlivePerSide, Num(B.ArmyMaxAliveBase), Num(B.ArmyMaxAlivePerPlayer), Num(B.ArmyMaxAliveCap));

            // The run limit, from the same snapshot as the clock above (never below its total).
            def.RunMaxSeconds = Math.Max(Whole(Num(B.RunMaxSeconds), goal.MaxDurationSeconds), def.TotalSeconds);

            return def;
        }

        /// <summary>
        /// The goal's run length limit in seconds: the setting (else goals.json maxDurationSeconds), never below the effective phase
        /// total, so BattleDef.Validate's rule (max duration at least wave + duel + boss phase) still holds for overridden values.
        /// A goal that is not a Battle goal returns its own maxDurationSeconds untouched.
        /// </summary>
        public static int GoalMaxSeconds(GoalDef goal) => GoalMaxSeconds(goal, ReadLive);

        public static int GoalMaxSeconds(GoalDef goal, Func<string, string> lookup)
        {
            if (goal?.Battle == null)
                return goal?.MaxDurationSeconds ?? 0;

            return Effective(goal, lookup).RunMaxSeconds;
        }

        /// <summary>One Battle setting for <paramref name="goal"/> with <paramref name="lookup"/>; an unknown or non-Battle key throws.</summary>
        public static WorldEventHoldSetting ResolveRow(GoalDef goal, string key, Func<string, string> lookup)
        {
            if (key == null || !WorldEventSettingsRegistry.Default.TryFind(key, out var row) || !row.Scope.Equals(WorldEventSettingsRegistry.BattleScope)
                || !string.Equals(row.Key, key, StringComparison.Ordinal))
                throw new ArgumentException($"'{key}' is not a Battle setting", nameof(key));

            return WorldEventHoldSettingsResolver.ResolveStored(row, goal, lookup(row.PropertyName), GoalValue);
        }

        private static int Whole(double? v, int fallback) =>
            v is double d ? (int)Math.Min(int.MaxValue, Math.Max(int.MinValue, Math.Round(d, MidpointRounding.AwayFromZero))) : fallback;

        /// <summary>Writes the set parts of a ScaledCount; the cap is never left below the base (a base raised past the file's cap lifts the cap with it).</summary>
        private static void Overlay(ScaledCount count, double? b, double? perParticipant, double? cap)
        {
            if (count == null)
                return;

            if (b is double nb)
                count.Base = (int)Math.Round(nb, MidpointRounding.AwayFromZero);

            if (perParticipant is double np)
                count.PerParticipant = np;

            if (cap is double nc)
                count.Cap = (int)Math.Round(nc, MidpointRounding.AwayFromZero);

            if (count.Cap < count.Base)
                count.Cap = count.Base;
        }

        private static string N(double v) => v.ToString("R", CultureInfo.InvariantCulture);

        private static string GoalValue(WorldEventSettingRow row, GoalDef goal) =>
            goal != null && GoalValues.TryGetValue(row.Key, out var read) ? read(goal) : null;

        /// <summary>
        /// The goal def's value for each row that has a JsonPath, as invariant text (null = the def has none). Keyed by row key;
        /// a test pins that every JsonPath row has exactly one entry here and nothing else does.
        /// </summary>
        internal static readonly IReadOnlyDictionary<string, Func<GoalDef, string>> GoalValues = new Dictionary<string, Func<GoalDef, string>>
        {
            [B.WarlordKillShare] = g => g.Battle == null ? null : N(g.Battle.WarlordKillShare),
            [B.WavePhaseSeconds] = g => g.Battle == null ? null : N(g.Battle.WavePhaseSeconds),
            [B.DuelSeconds] = g => g.Battle == null ? null : N(g.Battle.DuelSeconds),
            [B.BossPhaseSeconds] = g => g.Battle == null ? null : N(g.Battle.BossPhaseSeconds),
            [B.RunMaxSeconds] = g => g.MaxDurationSeconds > 0 ? N(g.MaxDurationSeconds) : null,
            [B.ArmyAwarenessRange] = g => g.Battle == null ? null : N(g.Battle.ArmyAwarenessRange),
            [B.ArmyFirstSeconds] = g => g.Battle == null ? null : N(g.Battle.ArmyFirstSeconds),
            [B.ArmyWaveIntervalSeconds] = g => g.Battle == null ? null : N(g.Battle.WaveIntervalSeconds),
            [B.ArmyFirstWaveDelaySeconds] = g => g.Battle == null ? null : N(g.Battle.FirstWaveDelaySeconds),
            [B.BossPhaseWaveRate] = g => g.Battle == null ? null : N(g.Battle.BossPhaseWaveRateMultiplier),
            [B.ArmyWaveSizeBase] = g => g.Battle?.WaveSize == null ? null : N(g.Battle.WaveSize.Base),
            [B.ArmyWaveSizePerPlayer] = g => g.Battle?.WaveSize == null ? null : N(g.Battle.WaveSize.PerParticipant),
            [B.ArmyWaveSizeCap] = g => g.Battle?.WaveSize == null ? null : N(g.Battle.WaveSize.Cap),
            [B.ArmyMaxAliveBase] = g => g.Battle?.MaxAlivePerSide == null ? null : N(g.Battle.MaxAlivePerSide.Base),
            [B.ArmyMaxAlivePerPlayer] = g => g.Battle?.MaxAlivePerSide == null ? null : N(g.Battle.MaxAlivePerSide.PerParticipant),
            [B.ArmyMaxAliveCap] = g => g.Battle?.MaxAlivePerSide == null ? null : N(g.Battle.MaxAlivePerSide.Cap),
        };

        /// <summary>The live lookup. A read that throws (no PropertyManager yet) reads as "nothing set": the goals.json values stand.</summary>
        /// <summary>Test seam: when set, the live lookup answers from it instead of PropertyManager. Restore it in a finally.</summary>
        internal static Func<string, string> LookupOverride;

        private static string ReadLive(string property)
        {
            try
            {
                var seam = LookupOverride;

                return seam != null ? seam(property) : WorldEventHoldSettingsResolver.ReadProperty(property);
            }
            catch (Exception ex)
            {
                log.Warn($"[WORLDEVENT] could not read {property}; the goals.json battle value is used", ex);
                return null;
            }
        }
    }
}
