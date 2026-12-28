using System;
using System.Buffers.Binary;
using System.Collections.Generic;

using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>The feed's v7 op RandomFiltered: the Random pick limited by a search text and a reward category mask.</summary>
    [TestClass]
    public class QuestTrackerFeedV7Tests
    {
        private const uint Bit = 0x8000;
        private const uint OtherBit = 0x2;

        /// <summary>Alpha has a derived reward with <see cref="Bit"/>; Beta one without; Pend is Pending and Unk Unknown, both carrying the bit.</summary>
        private sealed class Rewards : IQuestRewardSource
        {
            public int Epoch => 0;

            public QuestRewardBlock Get(QuestGuide guide) => guide.Id switch
            {
                "Alpha" => new(QuestRewardStatus.Derived, 0, Array.Empty<string>(), Bit),
                "Pend" => new(QuestRewardStatus.Pending, 0, Array.Empty<string>(), Bit),
                "Unk" => new(QuestRewardStatus.Unknown, 0, Array.Empty<string>(), Bit),
                _ => new(QuestRewardStatus.Derived, 0, Array.Empty<string>(), OtherBit),
            };
        }

        private static QuestGuide G(string id, string title)
            => Guide(id, new[] { Step("a", Stamp(id + "A")) }, title: title, levelRec: 10);

        private readonly List<string> said = new();

        private FeedRig Rig(uint version = 7)
        {
            var rig = new FeedRig(say: said.Add, rewards: new Rewards())
            {
                Catalog = Catalog(G("Alpha", "Holly Hunt"), G("Beta", "Mite Maze"), G("Pend", "Pending Holly"), G("Unk", "Unknown Holly")),
            };
            rig.Facts.WorldQuest("AlphaDone").WorldQuest("BetaDone").WorldQuest("PendDone").WorldQuest("UnkDone");
            rig.Feed.SetClientVersion(version);
            rig.Tick();
            return rig;
        }

        private static void Filtered(FeedRig rig, string search, uint mask = 0)
            => rig.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.RandomFiltered, 0, search, RewardMask: mask));

        private static void Send(FeedRig rig, QuestTrackerOp op, string id = "")
            => rig.Feed.HandleRequest(new QuestTrackerRequest(op, 0, id));

        [TestMethod]
        public void TheSearchText_IsATrimmedCaseBlindPartOfTheTitle()
        {
            var rig = Rig();
            Filtered(rig, "  mITE m ");
            rig.Tick(1000);

            Assert.AreEqual("v1|Beta", rig.Primary);
            Assert.AreEqual("Beta", rig.Decode().QuestId);
            Assert.AreEqual(7u, BinaryPrimitives.ReadUInt32LittleEndian(rig.Last));
            Assert.AreEqual(0, said.Count);
        }

        [TestMethod]
        public void TheRewardMask_MatchesOnlyADerivedSummaryThatSharesABit()
        {
            // Every draw: only Alpha, though Pend and Unk carry the same bit.
            for (var i = 0; i < 4; i++)
            {
                var rig = Rig();
                Filtered(rig, "", Bit);
                Assert.AreEqual("v1|Alpha", rig.Primary);
            }

            var other = Rig();
            Filtered(other, "", OtherBit);
            Assert.AreEqual("v1|Beta", other.Primary);
        }

        [TestMethod]
        public void SearchAndMask_BothApply()
        {
            var rig = Rig();
            Filtered(rig, "mite", Bit);

            Assert.IsNull(rig.Primary);
            CollectionAssert.AreEqual(new[] { QuestTrackerCommandService.NoFilteredLine }, said);
        }

        [TestMethod]
        public void AnEmptyFilteredPool_HasItsOwnLine_AndAnUnfilteredOneKeepsTheOld()
        {
            var rig = Rig();
            rig.Primary = "v1|Beta";
            Filtered(rig, "no such quest");

            Assert.AreEqual("v1|Beta", rig.Primary, "the tracked quest stays");
            CollectionAssert.AreEqual(new[] { QuestTrackerCommandService.NoFilteredLine }, said);

            // Op 11 with nothing to narrow by is a plain Random.
            said.Clear();
            rig.Catalog = Catalog();
            Filtered(rig, "   ");
            Send(rig, QuestTrackerOp.Random);
            CollectionAssert.AreEqual(new[] { QuestTrackerCommandService.NoEligibleLine, QuestTrackerCommandService.NoEligibleLine }, said);
        }

        [TestMethod]
        public void BelowV7_TheOpIsDroppedWithoutAReply_WhateverTheKillSwitchSays()
        {
            foreach (var version in new uint[] { 1, 3, 6 })
            {
                var rig = Rig(version);
                var sent = rig.Sent.Count;

                Filtered(rig, "holly");
                rig.Tick(1000);
                Assert.IsNull(rig.Primary, $"v{version}");
                Assert.AreEqual(sent, rig.Sent.Count, $"v{version}: nothing sent");

                rig.Enabled = false;
                rig.Tick(2000);
                sent = rig.Sent.Count;
                Filtered(rig, "holly");
                rig.Tick(1000);
                Assert.AreEqual(sent, rig.Sent.Count, $"v{version}: nothing sent while off");
            }

            Assert.AreEqual(0, said.Count);

            // Control: the same request on a v7 session picks.
            var v7 = Rig();
            Filtered(v7, "mite");
            Assert.AreEqual("v1|Beta", v7.Primary);
        }

        [TestMethod]
        public void APendingPick_KeepsItsFilterThroughTheRetry()
        {
            var rig = Rig();
            rig.WarmReady = false;
            Filtered(rig, "mite");
            rig.Tick(1000);
            Assert.IsNull(rig.Primary);

            rig.WarmReady = true;
            rig.Tick(1000);

            Assert.AreEqual("v1|Beta", rig.Primary);
        }

        [TestMethod]
        public void ALaterPlainRandom_ClearsThePendingFilter()
        {
            var rig = Rig();
            rig.WarmReady = false;
            Filtered(rig, "no such quest");
            Send(rig, QuestTrackerOp.Random);

            rig.WarmReady = true;
            rig.Tick(1000);

            Assert.IsNotNull(rig.Primary, "no title matches the old filter, so a pick means it is gone");
            Assert.AreEqual(0, said.Count);
        }

        [TestMethod]
        public void TrackAndUntrack_CancelAPendingFilteredPick()
        {
            foreach (var op in new[] { QuestTrackerOp.Track, QuestTrackerOp.Untrack })
            {
                var rig = Rig();
                rig.WarmReady = false;
                Filtered(rig, "mite");
                Send(rig, op, "Alpha");

                rig.WarmReady = true;
                rig.Tick(1000);
                rig.Tick(1000);

                Assert.AreEqual(op == QuestTrackerOp.Track ? "v1|Alpha" : null, rig.Primary, op.ToString());
            }
        }
    }
}
