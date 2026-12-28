using System;
using System.Collections.Generic;

using ACE.Server.ThreadDungeons;

namespace ACE.Server.Pinnacles
{
    /// <summary>
    /// The memo behind PinnacleScaling's Drift-only Threads-curve standard: one standard per (level, Threads dials key), dropped
    /// wholesale when the species tables reference changes (a reload publishes a new dictionary) and when it reaches
    /// <see cref="MaxEntries"/> (every entry is recomputable). It also owns ONE ThreadPlanMemo per tables generation, handed to
    /// every build, so the measurement every level above the reach-up pivot shares (the standard AT the pivot) is taken once
    /// rather than once per level.
    ///
    /// NOT thread-safe on its own: PinnacleScaling calls <see cref="Get"/> only under its MemoGate. Pure over its delegates.
    /// </summary>
    internal sealed class ThreadsCurveMemo
    {
        /// <summary>The bound; reaching it empties the map.</summary>
        public const int MaxEntries = 256;

        private readonly Dictionary<(int Level, string Dials), DungeonBandStandard> map = new Dictionary<(int, string), DungeonBandStandard>();
        private object tables;
        private ThreadPlanMemo planMemo;

        /// <summary>How many standards are held. Tests and diagnostics.</summary>
        public int Count => map.Count;

        /// <summary>
        /// The standard for (<paramref name="level"/>, <paramref name="dialsKey"/>) over <paramref name="currentTables"/>:
        /// cached, or built by <paramref name="build"/> with the generation's plan memo (created by
        /// <paramref name="newPlanMemo"/> on the first build of a generation) and stored. A different tables reference than the
        /// last call's empties the map and drops the plan memo first.
        /// </summary>
        public DungeonBandStandard Get(int level, string dialsKey, object currentTables, Func<ThreadPlanMemo> newPlanMemo,
            Func<ThreadPlanMemo, DungeonBandStandard> build)
        {
            if (!ReferenceEquals(tables, currentTables))
            {
                map.Clear();
                planMemo = null;
                tables = currentTables;
            }

            var key = (level, dialsKey);

            if (map.TryGetValue(key, out var cached))
                return cached;

            planMemo ??= newPlanMemo?.Invoke();

            var standard = build(planMemo);

            if (map.Count >= MaxEntries)
                map.Clear();

            map[key] = standard;

            return standard;
        }
    }
}
