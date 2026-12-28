using System;
using System.Collections.Generic;
using System.IO;

using ACE.Server.WorldEvents;
using ACE.Server.WorldEvents.Battle;
using ACE.Server.WorldEvents.Defs;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// The Battle wave size the wave pick actually receives, by participants: the shipped goal's waveSize and maxAlivePerSide fed
    /// through the same sizing path SendWave uses (WithHoldSizing over <see cref="BattleEventHost.OwnedWaveSize"/>, then
    /// <see cref="WorldEventRosterSelector.SizeWave"/>), with the global world_events_wave_count_* dials both unset and set.
    /// </summary>
    [TestClass]
    public class WorldEventBattleWaveSizeTests
    {
        private static string AxesFolder()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);

            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Content", "events", "axes", "goals.json")))
                dir = dir.Parent;

            Assert.IsNotNull(dir, $"Could not find Content/events/axes/goals.json by walking up from {AppContext.BaseDirectory}");

            return Path.Combine(dir.FullName, "Content", "events", "axes");
        }

        private static BattleDef ShippedBattle() => WorldEventAxisStore.Load(AxesFolder()).Goals["battle"].Battle;

        // A source theme of its own (the battle's sizing replaces its wave count and max alive), as SendWave's SizingTheme sees it.
        private static int TrashSize(BattleDef def, int participants, Func<ScaledCount, ScaledCount> own)
        {
            var maxAlive = Math.Max(1, def.MaxAlivePerSide.Resolve(participants));
            var theme = new SourceThemeDef { Id = "theme", WaveCount = new ScaledCount { Base = 4, PerParticipant = 1.5, Cap = 18 }, MaxAlive = 24 }
                .WithHoldSizing(own(def.WaveSize), maxAlive);

            return WorldEventRosterSelector.SizeWave(theme, participants, 0, 0, 0, 1.0).TrashSize;
        }

        private static void WithDials(IReadOnlyDictionary<string, double> doubles, IReadOnlyDictionary<string, long> longs, Action body)
        {
            var originalDouble = WorldEventOverrides.DoubleSource;
            var originalLong = WorldEventOverrides.LongSource;

            try
            {
                WorldEventOverrides.DoubleSource = key => doubles != null && doubles.TryGetValue(key, out var v) ? v : 0;
                WorldEventOverrides.LongSource = key => longs != null && longs.TryGetValue(key, out var v) ? v : 0;

                body();
            }
            finally
            {
                WorldEventOverrides.DoubleSource = originalDouble;
                WorldEventOverrides.LongSource = originalLong;
            }
        }

        private static readonly (int players, int size)[] Expected =
        {
            (1, 5),     // 3 + ceil(1.5)
            (4, 9),     // 3 + 6
            (8, 15),    // 3 + 12
            (12, 20),   // 3 + 18 = 21, capped at 20 (and at maxAlivePerSide's cap of 20)
            (30, 20)
        };

        [TestMethod]
        public void TheShippedWaveSize_GrowsWithParticipants()
        {
            var def = ShippedBattle();

            WithDials(null, null, () =>
            {
                foreach (var (players, size) in Expected)
                    Assert.AreEqual(size, TrashSize(def, players, BattleEventHost.OwnedWaveSize), $"{players} participant(s)");
            });
        }

        [TestMethod]
        public void TheGlobalWaveCountDials_NeverReplaceTheBattlesOwnSize()
        {
            var def = ShippedBattle();
            var doubles = new Dictionary<string, double> { ["world_events_wave_count_per_participant"] = 0.1 };
            var longs = new Dictionary<string, long> { ["world_events_wave_count_base"] = 2, ["world_events_wave_count_cap"] = 4 };

            WithDials(doubles, longs, () =>
            {
                foreach (var (players, size) in Expected)
                    Assert.AreEqual(size, TrashSize(def, players, BattleEventHost.OwnedWaveSize), $"{players} participant(s)");

                // Control: the same size NOT marked as the battle's own is replaced by the dials, so the assertion above can fail.
                Assert.AreEqual(4, TrashSize(def, 12, s => s), "unowned, the global cap of 4 wins");
            });
        }
    }
}
