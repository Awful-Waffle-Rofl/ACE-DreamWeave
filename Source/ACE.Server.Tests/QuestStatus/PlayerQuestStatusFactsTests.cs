using System.Linq;

using ACE.Database.Models.World;
using ACE.Entity.Enum;
using ACE.Server.DriftTiers;
using ACE.Server.Managers;
using ACE.Server.QuestStatus;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestStatus
{
    /// <summary>PlayerQuestStatusFacts over a bare Player: the live InqOwnsItems count rule, vault excluded.</summary>
    [TestClass]
    public class PlayerQuestStatusFactsTests
    {
        private const uint Heart = 7_000_001;

        [TestMethod]
        public void CountItems_MainPackPlusSidePackPlusEquipped_SumsStackSize_VaultNeverCounts()
        {
            var player = QuestStatusPlayerKit.BarePlayer();

            QuestStatusPlayerKit.PutInMainPack(player, FakeVaultWorld.MakeStack(Heart, 3, 100));

            var side = FakeQuestFacts.MakePack(24, 0);
            QuestStatusPlayerKit.PutInMainPack(player, side);
            side.Container = null; // keep the add below hook-free; the count reads the dictionaries, not the back links
            Assert.IsTrue(side.TryAddToInventory(FakeVaultWorld.MakeStack(Heart, 4, 100)));

            QuestStatusPlayerKit.Wear(player, FakeVaultWorld.MakeStack(Heart, 2, 100));

            // The account vault is a separate store, never part of Player.Inventory.
            var vault = FakeQuestFacts.MakePack(100, 0);
            Assert.IsTrue(vault.TryAddToInventory(FakeVaultWorld.MakeStack(Heart, 50, 100)));

            QuestStatusPlayerKit.PutInMainPack(player, FakeVaultWorld.MakeStack(Heart + 1, 9, 100));

            var facts = new PlayerQuestStatusFacts(player);

            Assert.AreEqual(9, facts.CountItems(Heart));
            Assert.AreEqual(player.GetNumInventoryItemsOfWCID(Heart) + 2, facts.CountItems(Heart), "the same rule as the live inventory count, plus equipped");
        }

        [TestMethod]
        public void TheBatchView_CountsEveryWcidAsTheScanDoes_MainPackSidePackAndEquipped()
        {
            var player = QuestStatusPlayerKit.BarePlayer();

            for (uint w = 0; w < 30; w++)
                QuestStatusPlayerKit.PutInMainPack(player, FakeVaultWorld.MakeStack(Heart + w, (int)(1 + w % 4), 100));

            var side = FakeQuestFacts.MakePack(24, 0);
            QuestStatusPlayerKit.PutInMainPack(player, side);
            side.Container = null;
            Assert.IsTrue(side.TryAddToInventory(FakeVaultWorld.MakeStack(Heart, 4, 100)));
            Assert.IsTrue(side.TryAddToInventory(FakeVaultWorld.MakeStack(Heart + 500, 6, 100)));

            QuestStatusPlayerKit.Wear(player, FakeVaultWorld.MakeStack(Heart, 2, 100));
            QuestStatusPlayerKit.Wear(player, FakeVaultWorld.MakeStack(Heart + 700, 1, 100));

            var facts = new PlayerQuestStatusFacts(player);
            var batch = facts.BatchView();

            // Every wcid in play, the pack's own wcid, and two that nothing holds.
            var wcids = Enumerable.Range(0, 40).Select(i => Heart + (uint)i).Concat(new[] { Heart + 500, Heart + 700, side.WeenieClassId, 1u, Heart + 9999 }).Distinct().ToList();

            foreach (var wcid in wcids)
                Assert.AreEqual(facts.CountItems(wcid), batch.CountItems(wcid), "wcid " + wcid);

            Assert.AreEqual(4 + 2 + 1, batch.CountItems(Heart), "main pack 1, side pack 4, worn 2");
            Assert.AreEqual(6, batch.CountItems(Heart + 500), "found only in the side pack");
            Assert.AreEqual(1, batch.CountItems(Heart + 700), "found only on the body");
            Assert.AreEqual(0, batch.CountItems(Heart + 9999));
        }

        [TestMethod]
        public void SkillReads_LeaveTheBiotaAndTheSkillCacheUntouched()
        {
            var player = QuestStatusPlayerKit.BarePlayer();
            var biota = QuestStatusPlayerKit.GiveBiota(player);
            var facts = new PlayerQuestStatusFacts(player, new FakeQuestCache());

            // The live GetCreatureSkill(skill) would write an Untrained row and cache a wrapper.
            Assert.AreEqual(ACE.Entity.Enum.SkillAdvancementClass.Untrained, facts.GetSkillAdvancement(ACE.Entity.Enum.Skill.Axe));
            Assert.IsNull(biota.PropertiesSkill, "no skill row written");
            Assert.AreEqual(0, QuestStatusPlayerKit.Skills(player).Count, "no wrapper cached");

            biota.PropertiesSkill = new System.Collections.Generic.Dictionary<ACE.Entity.Enum.Skill, ACE.Entity.Models.PropertiesSkill>
            {
                { ACE.Entity.Enum.Skill.Axe, new ACE.Entity.Models.PropertiesSkill { SAC = ACE.Entity.Enum.SkillAdvancementClass.Specialized } },
            };

            Assert.AreEqual(ACE.Entity.Enum.SkillAdvancementClass.Specialized, facts.GetSkillAdvancement(ACE.Entity.Enum.Skill.Axe));
            Assert.AreEqual(1, biota.PropertiesSkill.Count);
            Assert.AreEqual(0, QuestStatusPlayerKit.Skills(player).Count, "still no wrapper cached");
        }

        [TestMethod]
        public void GetNextSolveUnix_AndIsMaxSolves_MirrorQuestManager()
        {
            var player = QuestStatusPlayerKit.BarePlayer();
            var cache = new FakeQuestCache()
                .Cached("Timed", minDelta: 100)
                .Cached("Capped", maxSolves: 1)
                .Cached("ColoArenaTimed", minDelta: 100);
            var facts = new PlayerQuestStatusFacts(player, cache, () => 2.0);

            QuestStatusPlayerKit.AddRow(player, "Timed", 1, 5000);
            QuestStatusPlayerKit.AddRow(player, "Capped", 1, 5000);
            QuestStatusPlayerKit.AddRow(player, "ColoArenaTimed", 1, 5000);

            Assert.AreEqual(5200L, facts.GetNextSolveUnix("Timed"), "LastTimeCompleted + MinDelta * quest_mindelta_rate");
            Assert.AreEqual(5100L, facts.GetNextSolveUnix("ColoArenaTimed"), "ColoArena* never scales (CanScaleQuestMinDelta)");
            Assert.IsNull(facts.GetNextSolveUnix("Capped"), "max solves reached: never");
            Assert.IsTrue(facts.IsMaxSolves("Capped"));
            Assert.IsFalse(facts.IsMaxSolves("Timed"));

            cache.Cached("Fresh", minDelta: 100);
            Assert.AreEqual(0L, facts.GetNextSolveUnix("Fresh"), "never solved: solvable now");

            Assert.IsNull(facts.GetNextSolveUnix("NotInWorld"), "an uncached world quest is never a blocking query: null, warm started");
            Assert.IsTrue(cache.Pending.Contains("NotInWorld"));
            Assert.AreEqual(0, cache.LoadThreads.Count, "nothing was loaded on this thread");
        }

        [TestMethod]
        public void GetMaxSolves_ReadsTheCachedWorldRow_AndAMissIsNull()
        {
            var player = QuestStatusPlayerKit.BarePlayer();
            var cache = new FakeQuestCache()
                .Cached("Counter", maxSolves: 25)
                .Cached("Unlimited");
            var facts = new PlayerQuestStatusFacts(player, cache);

            Assert.AreEqual(25, facts.GetMaxSolves("Counter"));
            Assert.AreEqual(-1, facts.GetMaxSolves("Unlimited"), "no solve limit");
            Assert.IsNull(facts.GetMaxSolves("NotInWorld"), "an uncached world quest reads as missing");
            Assert.AreEqual(0, cache.LoadThreads.Count, "nothing was loaded on this thread");
        }

        [TestMethod]
        public void QuestReads_GoThroughTheRegistry()
        {
            var player = QuestStatusPlayerKit.BarePlayer();
            QuestStatusPlayerKit.AddRow(player, "SomeQuest", 4, 1_000_000);

            var facts = new PlayerQuestStatusFacts(player);

            Assert.IsTrue(facts.HasQuest("somequest"), "case-insensitive, as the live lookup");
            Assert.AreEqual(4, facts.GetQuestSolves("SomeQuest"));
            Assert.IsFalse(facts.HasQuest("Missing"));
            Assert.AreEqual(0, facts.GetQuestSolves("Missing"));
        }

        // ---- IsEventActive: the live EventManager row, read-only ---------------------------------------------------------

        private const string SeasonEvent = "QuestFactsTest_SeasonEvent";

        private static Event Seed(GameEventState state, int start = -1, int end = -1)
        {
            var evnt = new Event { Name = SeasonEvent, State = (int)state, StartTime = start, EndTime = end };
            EventManager.Events[SeasonEvent] = evnt;
            return evnt;
        }

        private static void CleanSeed()
        {
            EventManager.Events.Remove(SeasonEvent);

            foreach (var holder in DriftTierEventLock.Live.HoldersOf(SeasonEvent))
                DriftTierEventLock.Live.Unlock(SeasonEvent, holder);
        }

        [TestMethod]
        public void IsEventActive_ReadsTheRealEventRow_OnIsTrue_OffAndUnknownAreFalse()
        {
            var facts = new PlayerQuestStatusFacts(QuestStatusPlayerKit.BarePlayer());

            try
            {
                Seed(GameEventState.On);
                Assert.IsTrue(facts.IsEventActive(SeasonEvent));
                Assert.IsTrue(facts.IsEventActive(SeasonEvent.ToUpperInvariant()), "case-insensitive, as the event table is");
                Assert.IsTrue(facts.IsEventActive(SeasonEvent + "@a comment"), "an @comment is stripped, as StartEvent strips it");

                Seed(GameEventState.Off);
                Assert.IsFalse(facts.IsEventActive(SeasonEvent));

                Seed(GameEventState.Disabled);
                Assert.IsFalse(facts.IsEventActive(SeasonEvent));

                EventManager.Events.Remove(SeasonEvent);
                Assert.IsFalse(facts.IsEventActive(SeasonEvent), "an unknown event reads closed");
                Assert.IsFalse(facts.IsEventActive(null));
                Assert.IsFalse(facts.IsEventActive(""));
            }
            finally
            {
                CleanSeed();
            }
        }

        [TestMethod]
        public void IsEventActive_AFailedRead_ReturnsFalse_AndWarnsOncePerEventNamePerInterval()
        {
            var lines = new System.Collections.Generic.List<string>();
            var sink = PlayerQuestStatusFacts.EventFailureSink;
            PlayerQuestStatusFacts.EventFailureSink = lines.Add;
            PlayerQuestStatusFacts.ResetEventFailureLog();

            try
            {
                var interval = PlayerQuestStatusFacts.EventFailureLogIntervalMs;
                var boom = new System.InvalidOperationException("collection modified");

                Assert.IsTrue(PlayerQuestStatusFacts.NoteEventReadFailure("A", 1000, boom), "the first failure for a name logs");
                Assert.IsFalse(PlayerQuestStatusFacts.NoteEventReadFailure("A", 1000 + interval - 1, boom), "inside the interval it does not");
                Assert.IsTrue(PlayerQuestStatusFacts.NoteEventReadFailure("B", 1001, boom), "another name logs on its own");
                Assert.IsTrue(PlayerQuestStatusFacts.NoteEventReadFailure("A", 1000 + interval, boom), "after the interval it logs again");

                Assert.AreEqual(3, lines.Count);
                StringAssert.Contains(lines[0], "event 'A'");
                StringAssert.Contains(lines[0], "InvalidOperationException");

                // the production path: a row whose read throws must still answer false, and log
                lines.Clear();
                PlayerQuestStatusFacts.ResetEventFailureLog();
                EventManager.Events[SeasonEvent] = null;

                var facts = new PlayerQuestStatusFacts(QuestStatusPlayerKit.BarePlayer());
                Assert.IsFalse(facts.IsEventActive(SeasonEvent));
                Assert.IsFalse(facts.IsEventActive(SeasonEvent));
                Assert.AreEqual(1, lines.Count, "logged once for two failing reads");
            }
            finally
            {
                PlayerQuestStatusFacts.EventFailureSink = sink;
                PlayerQuestStatusFacts.ResetEventFailureLog();
                CleanSeed();
            }
        }

        [TestMethod]
        public void IsEventActive_AHeldEventReadsOff_WhateverItsStoredState()
        {
            var facts = new PlayerQuestStatusFacts(QuestStatusPlayerKit.BarePlayer());

            try
            {
                var row = Seed(GameEventState.On);
                DriftTierEventLock.Live.Lock(SeasonEvent, "questfactstest", eventWasOn: true);

                Assert.IsFalse(facts.IsEventActive(SeasonEvent), "a Drift Tier hold closes it");
                Assert.AreEqual((int)GameEventState.On, row.State, "the stored row is untouched");

                DriftTierEventLock.Live.Unlock(SeasonEvent, "questfactstest");
                Assert.IsTrue(facts.IsEventActive(SeasonEvent));
            }
            finally
            {
                CleanSeed();
            }
        }

        [TestMethod]
        public void IsEventActive_NeverStartsOrStopsAnEvent_ItIsNotIsEventStarted()
        {
            var facts = new PlayerQuestStatusFacts(QuestStatusPlayerKit.BarePlayer());

            try
            {
                // A row whose window has opened but whose state is still Off: IsEventStarted would start it (EventManager.cs, the start/end branch).
                var off = Seed(GameEventState.Off, start: 1, end: int.MaxValue);
                Assert.IsFalse(facts.IsEventActive(SeasonEvent));
                Assert.AreEqual((int)GameEventState.Off, off.State, "the read did not start the event");

                // A row that is On past its end: IsEventStarted would stop it.
                var on = Seed(GameEventState.On, start: 1, end: 2);
                Assert.IsTrue(facts.IsEventActive(SeasonEvent));
                Assert.AreEqual((int)GameEventState.On, on.State, "the read did not stop the event");
            }
            finally
            {
                CleanSeed();
            }
        }
    }
}
