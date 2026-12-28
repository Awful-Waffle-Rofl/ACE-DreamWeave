using System.Collections.Generic;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Server.Pinnacles;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.ThreadDungeons;

namespace ACE.Server.Tests.Pinnacles
{
    /// <summary>
    /// The Drift-only Threads-curve memo (ThreadsCurveMemo, behind PinnacleScaling.ThreadsCurveStandardFor): keyed by
    /// (level, dials), cleared by a new tables reference, bounded, and one ThreadPlanMemo per tables generation so the pivot
    /// measurement is taken once. The plan-memo result is pinned equal to the memo-less ThreadsStandardAt.
    /// </summary>
    [TestClass]
    public class ThreadsCurveMemoTests
    {
        private sealed class Recorder
        {
            public int Builds;
            public int PlanMemos;
            public readonly List<ThreadPlanMemo> Seen = new List<ThreadPlanMemo>();

            public ThreadPlanMemo NewPlanMemo()
            {
                PlanMemos++;
                return ThreadPlanMemo.Scratch(w => 0, w => DungeonStatProfile.Empty, null, null);
            }

            public DungeonBandStandard Build(ThreadPlanMemo memo)
            {
                Builds++;
                Seen.Add(memo);
                return DungeonBandStandard.ForTest(null, (uint)(100 + Builds), 1);
            }
        }

        [TestMethod]
        public void SameKey_BuildsOnce_AndReturnsTheSameStandard()
        {
            var memo = new ThreadsCurveMemo();
            var r = new Recorder();
            var tables = new object();

            var first = memo.Get(400, "dials", tables, r.NewPlanMemo, r.Build);
            var second = memo.Get(400, "dials", tables, r.NewPlanMemo, r.Build);

            Assert.AreSame(first, second);
            Assert.AreEqual(1, r.Builds);
        }

        [TestMethod]
        public void ADifferentDialsKeyOrLevel_Rebuilds_SharingOnePlanMemo()
        {
            var memo = new ThreadsCurveMemo();
            var r = new Recorder();
            var tables = new object();

            memo.Get(400, "dials-a", tables, r.NewPlanMemo, r.Build);
            memo.Get(400, "dials-b", tables, r.NewPlanMemo, r.Build);
            memo.Get(450, "dials-a", tables, r.NewPlanMemo, r.Build);

            Assert.AreEqual(3, r.Builds);
            Assert.AreEqual(3, memo.Count);
            Assert.AreEqual(1, r.PlanMemos, "one plan memo per tables generation");
            Assert.IsNotNull(r.Seen[0]);
            Assert.AreSame(r.Seen[0], r.Seen[1]);
            Assert.AreSame(r.Seen[0], r.Seen[2]);
        }

        [TestMethod]
        public void ANewTablesReference_ClearsTheMap_AndThePlanMemo()
        {
            var memo = new ThreadsCurveMemo();
            var r = new Recorder();
            var oldTables = new object();
            var newTables = new object();

            memo.Get(400, "dials", oldTables, r.NewPlanMemo, r.Build);
            memo.Get(450, "dials", oldTables, r.NewPlanMemo, r.Build);
            var rebuilt = memo.Get(400, "dials", newTables, r.NewPlanMemo, r.Build);

            Assert.AreEqual(3, r.Builds, "the cached 400 is not served for the new tables");
            Assert.AreEqual(1, memo.Count, "the old generation is gone");
            Assert.AreEqual(2, r.PlanMemos, "a fresh plan memo for the new generation");
            Assert.AreNotSame(r.Seen[0], r.Seen[2]);
            Assert.AreSame(rebuilt, memo.Get(400, "dials", newTables, r.NewPlanMemo, r.Build));
        }

        [TestMethod]
        public void DistinctKeysPastTheBound_StayBounded()
        {
            var memo = new ThreadsCurveMemo();
            var r = new Recorder();
            var tables = new object();

            for (var i = 0; i < ThreadsCurveMemo.MaxEntries * 2 + 10; i++)
            {
                memo.Get(276 + i, "dials", tables, r.NewPlanMemo, r.Build);
                Assert.IsTrue(memo.Count <= ThreadsCurveMemo.MaxEntries, $"count {memo.Count} after {i + 1} keys");
            }

            Assert.AreEqual(ThreadsCurveMemo.MaxEntries * 2 + 10, r.Builds);
        }

        // ---- the shared plan memo: same result, pivot measured once ----

        [TestMethod]
        public void SharedPlanMemo_GivesTheMemoLessStandard_AtEveryLevel_AndMeasuresThePivotOnce()
        {
            TestGameTables.EnsureInitialized();

            var limits = FamilyStretchFixture.Limits();
            var calls = 0;
            DungeonStatProfile Counting(uint w) { calls++; return FamilyStretchFixture.LevelProfile(w); }

            var shared = ThreadPlanMemo.Scratch(ShippedRosterFixture.LevelOf, Counting, null, null);

            foreach (var level in new[] { 276, 300, 350, 375, 400, 425, 450, 500 })
            {
                var plain = DungeonPopulationBuilder.ThreadsStandardAt(level, limits, ShippedRosterFixture.Tables, ShippedRosterFixture.LevelOf, FamilyStretchFixture.LevelProfile);
                var viaMemo = DungeonPopulationBuilder.ThreadsStandardAt(level, limits, ShippedRosterFixture.Tables, ShippedRosterFixture.LevelOf, Counting, shared);

                Assert.AreEqual(FamilyStretchFixture.StandardText(plain), FamilyStretchFixture.StandardText(viaMemo), $"level {level}");
            }

            // above the pivot every level reads the one pivot measurement: a second high level costs no profile read
            DungeonPopulationBuilder.ThreadsStandardAt(480, limits, ShippedRosterFixture.Tables, ShippedRosterFixture.LevelOf, Counting, shared);
            var before = calls;
            DungeonPopulationBuilder.ThreadsStandardAt(490, limits, ShippedRosterFixture.Tables, ShippedRosterFixture.LevelOf, Counting, shared);

            Assert.AreEqual(before, calls, "the pivot measurement is a plan-memo hit");
        }

        [TestMethod]
        public void TheLiveReader_PassesTheGenerationsPlanMemo_UnderTheGate()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/Pinnacles/PinnacleScaling.cs"),
                "private static DungeonBandStandard ThreadsCurveStandardFor(int knotLevel)");

            var gate = body.IndexOf("lock (MemoGate)", System.StringComparison.Ordinal);
            var get = body.IndexOf("CurveMemo.Get(knotLevel, ThreadBaseline.DialsKey(limits), tables,", System.StringComparison.Ordinal);

            Assert.IsTrue(gate >= 0 && get > gate, "the memo is read and written only under the gate");
            StringAssert.Contains(body, "ThreadPlanMemo.Scratch(ThreadDungeonSpawner.LiveLevelOf, ThreadDungeonSpawner.LiveProfileOf, null, null)");
            StringAssert.Contains(body, "DungeonPopulationBuilder.ThreadsStandardAt(knotLevel, limits, tables, ThreadDungeonSpawner.LiveLevelOf, ThreadDungeonSpawner.LiveProfileOf, planMemo)");
        }
    }
}
