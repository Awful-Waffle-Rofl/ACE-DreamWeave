using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;

using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>The random offer of a v9 session (Docs/WebClient/quest-tracker-v9.md): a Random offers, Accept is a Track, a Pending reward is updated once.</summary>
    [TestClass]
    public class QuestTrackerFeedV9Tests
    {
        private const int Delta = 72000;

        private sealed record Offer(uint Version, RandomOfferFlags Flags, int Recommended, int RecommendedMax, string Id, string Title,
            int LevelMin, int LevelMax, QuestKind Kind, QuestRewardStatus Status, int RewardFlags, string[] Lines);

        private static Offer Parse(byte[] b)
        {
            Assert.AreEqual(9, b[4], "a kind 9");
            Assert.AreEqual(1, BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(6)), "count");
            Assert.AreEqual(b.Length - 14, BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(12)), "blockLength");
            var p = 14;

            int U16()
            {
                var v = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(p));
                p += 2;
                return v;
            }

            string Str()
            {
                var n = U16();
                var s = Encoding.UTF8.GetString(b, p, n);
                p += n;
                return s;
            }

            var flags = (RandomOfferFlags)b[p++];
            var recommended = U16();
            var recommendedMax = U16();
            var id = Str();
            var title = Str();
            var levelMin = U16();
            var levelMax = U16();
            var kind = (QuestKind)b[p++];
            var status = (QuestRewardStatus)b[p++];
            int rewardFlags = b[p++];
            var lines = new string[b[p++]];

            for (var i = 0; i < lines.Length; i++)
                lines[i] = Str();

            Assert.AreEqual(b.Length, p);
            return new Offer(BinaryPrimitives.ReadUInt32LittleEndian(b), flags, recommended, recommendedMax, id, title, levelMin, levelMax, kind, status, rewardFlags, lines);
        }

        /// <summary>A reward source a test settles by hand: a guide with no block reads Pending.</summary>
        private sealed class Rewards : IQuestRewardSource
        {
            private readonly Dictionary<string, QuestRewardBlock> blocks = new(StringComparer.OrdinalIgnoreCase);

            public int Epoch { get; private set; }

            public QuestRewardBlock Get(QuestGuide guide)
                => blocks.TryGetValue(guide.Id, out var b) ? b : new QuestRewardBlock(QuestRewardStatus.Pending, 0, Array.Empty<string>());

            public Rewards Settle(string id, QuestRewardBlock block)
            {
                blocks[id] = block;
                Epoch++;
                return this;
            }

            public Rewards Derived(string id) => Settle(id, new QuestRewardBlock(QuestRewardStatus.Derived, 0, new[] { "A reward for " + id }));

            /// <summary>A pass that finished for some other guide.</summary>
            public void Bump() => Epoch++;
        }

        private static QuestGuide Hunt(string id = "Hunt", bool group = false, int levelRec = 10, int? levelRecMax = null, int levelMin = 1, string title = null, string kind = null)
            => Guide(id, new[]
            {
                Step("start", Stamp(id + "Count"), npc: 5),
                Step("kill", Count(id + "Count", 50)),
                Step("return", Stamp(id + "Wait"), npc: 6),
            }, Stamp(id + "Wait"), title: title ?? id + " title", giver: new QuestGuideGiver(5, "Hunter"), levelRec: levelRec, levelRecMax: levelRecMax,
                levelMin: levelMin, needsGroup: group, kind: kind);

        private static QuestGuide Plain(string id = "Plain", bool exclusive = false, int levelRec = 10, int levelMin = 1, string title = null, string kind = null)
            => Guide(id, new[] { Step("talk", Stamp(id + "Talked")), Step("end", Stamp(id + "Done")) }, title: title ?? id + " title", levelRec: levelRec,
                exclusive: exclusive, levelMin: levelMin, kind: kind);

        private sealed class Session
        {
            public readonly List<string> Said = new();
            public readonly Rewards Rewards = new();
            public readonly FeedRig Rig;

            public Session(uint version, params QuestGuide[] guides)
            {
                Rig = new FeedRig(say: Said.Add, rewards: Rewards) { Catalog = Catalog(guides) };

                foreach (var g in guides)
                    Rig.Facts.WorldRow(g.Id + "Count", 50, 0).WorldQuest(g.Id + "Count").WorldRow(g.Id + "Wait", -1, Delta).WorldQuest(g.Id + "Wait")
                        .WorldQuest(g.Id + "Done");

                Rig.Feed.SetClientVersion(version);
                Rig.Tick();
                Rig.Sent.Clear();
            }

            public void Ask(QuestTrackerOp op, string id = "", uint mask = 0)
            {
                Rig.Feed.HandleRequest(new QuestTrackerRequest(op, 0, id, 0, mask));
                Rig.Tick(250);
            }

            public List<Offer> Offers => Rig.Sent.Where(b => b[4] == 9).Select(Parse).ToList();

            public int Count(QuestTrackerKind kind) => Rig.Sent.Count(b => b[4] == (byte)kind);

            public QuestTrackerCommandEnvironment Commands(bool web = true) => new()
            {
                Facts = Rig.Facts,
                ReadPrimary = () => Rig.Primary,
                WritePrimary = v => Rig.Primary = v,
                Say = Said.Add,
                ResyncFeed = web ? Rig.Feed.Resync : null,
                Enabled = () => true,
                Catalog = () => Rig.Catalog,
                EnsureWorldQuests = _ => Rig.WarmReady,
                Rng = () => 0.0,
                Web = web ? Rig.Feed : null,
            };
        }

        private static Session V9(params QuestGuide[] guides) => new(9, guides);

        // ---- the offer ---------------------------------------------------------------------------------------------------

        [TestMethod]
        [DataRow(false, false)]
        [DataRow(true, false)]
        [DataRow(false, true)]
        [DataRow(true, true)]
        public void ARandom_SendsOneOffer_AndWritesAndListsNothing(bool filtered, bool killTask)
        {
            var guide = killTask ? Hunt("Q") : Plain("Q");
            var s = V9(guide);
            s.Rewards.Derived("Q");
            s.Rig.Primary = "v1|Elsewhere";

            s.Ask(filtered ? QuestTrackerOp.RandomFiltered : QuestTrackerOp.Random, filtered ? "Q title" : "");

            var offer = s.Offers.Single();
            Assert.AreEqual(("Q", "Q title", 9u), (offer.Id, offer.Title, offer.Version));
            Assert.AreEqual(killTask ? RandomOfferFlags.KillTask : 0, offer.Flags);
            Assert.AreEqual((10, 0, 1, 0), (offer.Recommended, offer.RecommendedMax, offer.LevelMin, offer.LevelMax));
            CollectionAssert.AreEqual(new[] { "A reward for Q" }, offer.Lines);
            Assert.AreEqual("v1|Elsewhere", s.Rig.Primary);
            Assert.AreEqual(0, s.Count(QuestTrackerKind.KillTasks), "no kill task row");
            Assert.AreEqual(0, s.Count(QuestTrackerKind.QuestStarted));
            Assert.AreEqual(0, s.Said.Count, "ops 3 and 11 say nothing");

            // Nor later, however often the session looks.
            for (var i = 0; i < 10; i++)
                s.Rig.Tick(1000);

            Assert.AreEqual(1, s.Offers.Count);
            Assert.AreEqual(0, s.Count(QuestTrackerKind.KillTasks));
            Assert.AreEqual(0, s.Count(QuestTrackerKind.QuestStarted));
            Assert.AreEqual("v1|Elsewhere", s.Rig.Primary);
        }

        [TestMethod]
        public void TheFeed_SendsTheContractGoldens()
        {
            var quest = V9(Plain("SampleQuest", exclusive: true, levelRec: 80, levelMin: 60, title: "Sample Quest", kind: "once"));
            quest.Rig.Facts.Level = 100;
            quest.Rewards.Settle("SampleQuest", new QuestRewardBlock(QuestRewardStatus.Derived, QuestRewardFlags.Random,
                new[] { "30,000,000 XP", "One of 2: Black Robe, Red Robe" }));

            quest.Ask(QuestTrackerOp.Random);

            Assert.AreEqual(QuestTrackerWireV9Tests.OfferGolden, Hex(quest.Rig.Sent.Single(b => b[4] == 9)));

            var hunt = V9(Hunt("SampleHunt", group: true, levelRec: 50, levelRecMax: 500, levelMin: 50, title: "Sample Hunt", kind: "repeatable"));
            hunt.Rig.Facts.Level = 100;
            hunt.Rig.Facts.InFellowship = true;

            hunt.Ask(QuestTrackerOp.Random);
            Assert.AreEqual(QuestTrackerWireV9Tests.PendingGolden, Hex(hunt.Rig.Sent.Single(b => b[4] == 9)));

            hunt.Rig.Sent.Clear();
            hunt.Rewards.Settle("SampleHunt", QuestRewardBlock.Unknown);
            hunt.Rig.Tick(250);
            Assert.AreEqual(QuestTrackerWireV9Tests.UpdateGolden, Hex(hunt.Rig.Sent.Single(b => b[4] == 9)));
        }

        private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

        [TestMethod]
        public void Accept_TracksAQuest()
        {
            var s = V9(Plain());
            s.Ask(QuestTrackerOp.Random);
            var id = s.Offers.Single().Id;
            Assert.IsNull(s.Rig.Primary, "offered, not tracked");

            s.Ask(QuestTrackerOp.Track, id);

            Assert.AreEqual("v1|Plain", s.Rig.Primary);
        }

        [TestMethod]
        public void Accept_ListsAKillTask_AndLeavesTheTrackedQuest()
        {
            var s = V9(Hunt());
            s.Rig.Primary = "v1|Elsewhere";
            s.Ask(QuestTrackerOp.Random);
            var id = s.Offers.Single().Id;
            Assert.AreEqual(0, s.Count(QuestTrackerKind.KillTasks), "offered, not listed");

            s.Ask(QuestTrackerOp.Track, id);

            var listed = s.Rig.Sent.Single(b => b[4] == 8);
            Assert.AreEqual(1, BinaryPrimitives.ReadUInt16LittleEndian(listed.AsSpan(6)), "one row");
            StringAssert.Contains(Encoding.UTF8.GetString(listed), "Hunt title");
            Assert.AreEqual("v1|Elsewhere", s.Rig.Primary);
        }

        [TestMethod]
        public void TwoRandoms_OfferTwoQuests_ThoughNothingWasAccepted()
        {
            // The draw is the live random one, so many fresh sessions: without the reroll history a repeat shows in half of them.
            for (var i = 0; i < 40; i++)
            {
                var s = V9(Plain("Alpha"), Plain("Beta"));

                s.Ask(QuestTrackerOp.Random);
                s.Ask(QuestTrackerOp.Random);

                CollectionAssert.AreEquivalent(new[] { "Alpha", "Beta" }, s.Offers.Select(o => o.Id).ToArray(), $"round {i}");
                Assert.IsNull(s.Rig.Primary);
            }
        }

        [TestMethod]
        public void TenRandoms_WithTwoFittingQuests_NeverRepeatThePreviousOffer()
        {
            var s = V9(Plain("Alpha"), Plain("Beta"));
            s.Rig.Draw = 0; // the first of the pool every time, so a pool that holds the previous offer shows it

            for (var i = 0; i < 10; i++)
                s.Ask(QuestTrackerOp.Random);

            CollectionAssert.AreEqual(Enumerable.Range(0, 10).Select(i => i % 2 == 0 ? "Alpha" : "Beta").ToArray(), s.Offers.Select(o => o.Id).ToArray());
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void NothingFits_IsTheChatLine_AndNoOffer(bool filtered)
        {
            var s = filtered ? V9(Plain()) : V9(Plain(levelMin: 200, levelRec: 200));

            s.Ask(filtered ? QuestTrackerOp.RandomFiltered : QuestTrackerOp.Random, filtered ? "no such title" : "");

            Assert.AreEqual(filtered ? QuestTrackerCommandService.NoFilteredLine : QuestTrackerCommandService.NoEligibleLine, s.Said.Single());
            Assert.AreEqual(0, s.Offers.Count);
        }

        [TestMethod]
        public void ColdWorldRows_TheOfferComesFromTheRetry()
        {
            var s = V9(Plain());
            s.Rewards.Derived("Plain");
            s.Rig.WarmReady = false;

            s.Ask(QuestTrackerOp.Random);
            Assert.AreEqual(0, s.Offers.Count);

            s.Rig.WarmReady = true;
            s.Rig.Tick(QuestTrackerFeed.WorldQuestWarmRetryMs);

            Assert.AreEqual("Plain", s.Offers.Single().Id);
            Assert.IsNull(s.Rig.Primary);
        }

        // ---- a reward still being worked out -----------------------------------------------------------------------------

        [TestMethod]
        public void APendingReward_IsSentOnceMoreWhenReady()
        {
            var s = V9(Plain());
            s.Ask(QuestTrackerOp.Random);
            var first = s.Offers.Single();
            Assert.AreEqual((QuestRewardStatus.Pending, (RandomOfferFlags)0, 0), (first.Status, first.Flags, first.Lines.Length));

            // A pass that finished for some other guide: still waiting.
            s.Rewards.Bump();
            s.Rig.Tick(250);
            Assert.AreEqual(1, s.Offers.Count);

            s.Rewards.Derived("Plain");
            s.Rig.Tick(250);

            var update = s.Offers[1];
            Assert.AreEqual((QuestRewardStatus.Derived, RandomOfferFlags.Update, "Plain"), (update.Status, update.Flags, update.Id));
            CollectionAssert.AreEqual(new[] { "A reward for Plain" }, update.Lines);

            s.Rewards.Derived("Plain");
            s.Rig.Tick(250);
            Assert.AreEqual(2, s.Offers.Count, "once");
        }

        [TestMethod]
        public void AnOfferSentWithItsSummary_IsNeverUpdated()
        {
            var s = V9(Plain());
            s.Rewards.Derived("Plain");
            s.Ask(QuestTrackerOp.Random);

            s.Rewards.Settle("Plain", QuestRewardBlock.Unknown);
            s.Rig.Tick(250);

            Assert.AreEqual(1, s.Offers.Count);
        }

        [TestMethod]
        [DataRow("track")]
        [DataRow("track a kill task")]
        [DataRow("untrack")]
        [DataRow("subscribe")]
        [DataRow("version")]
        [DataRow("switch off")]
        [DataRow("random, nothing fits")]
        [DataRow("random, cold rows")]
        [DataRow("quest random, cold rows")]
        public void TheWaitEnds(string how)
        {
            var s = V9(Plain(), Hunt("Other", levelMin: 200, levelRec: 200));
            s.Ask(QuestTrackerOp.Random);
            Assert.AreEqual("Plain", s.Offers.Single().Id);

            switch (how)
            {
                case "track":
                    s.Ask(QuestTrackerOp.Track, "Plain");
                    break;
                case "track a kill task":
                    s.Ask(QuestTrackerOp.Track, "Other");
                    break;
                case "untrack":
                    s.Ask(QuestTrackerOp.Untrack);
                    break;
                case "subscribe":
                    s.Rig.Feed.SetClientVersion(9);
                    s.Rig.Tick(250);
                    break;
                case "version":
                    s.Rig.Feed.SetClientVersion(8);
                    s.Rig.Tick(250);
                    break;
                case "switch off":
                    s.Rig.Enabled = false;
                    s.Rig.Tick(250);
                    s.Rig.Enabled = true;
                    s.Rig.Tick(250);
                    break;
                case "random, nothing fits":
                    s.Ask(QuestTrackerOp.RandomFiltered, "no such title");
                    break;
                case "random, cold rows":
                    s.Rig.WarmReady = false;
                    s.Ask(QuestTrackerOp.Random);
                    break;
                case "quest random, cold rows":
                    s.Rig.WarmReady = false;
                    QuestTrackerCommandService.Run(s.Commands(), "random", "");
                    break;
            }

            s.Rewards.Derived("Plain");
            s.Rig.Tick(250);

            Assert.AreEqual(1, s.Offers.Count, "no Update");
        }

        [TestMethod]
        public void ANewRandom_UpdatesTheLatestOfferOnly()
        {
            var s = V9(Plain("Alpha"), Plain("Beta"));
            s.Ask(QuestTrackerOp.Random);
            s.Ask(QuestTrackerOp.Random);
            var (old, latest) = (s.Offers[0].Id, s.Offers[1].Id);
            Assert.AreNotEqual(old, latest);
            s.Rig.Sent.Clear();

            s.Rewards.Derived(old);
            s.Rig.Tick(250);
            Assert.AreEqual(0, s.Offers.Count);

            s.Rewards.Derived(latest);
            s.Rig.Tick(250);
            Assert.AreEqual((latest, RandomOfferFlags.Update), (s.Offers.Single().Id, s.Offers.Single().Flags));
        }

        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public void AfterAReload_TheUpdateGoesByTheId(bool kept)
        {
            var s = V9(Plain());
            s.Ask(QuestTrackerOp.Random);
            s.Rig.Catalog = kept ? Catalog(Plain(title: "New title")) : Catalog(Plain("Other"));
            s.Rig.Sent.Clear();

            s.Rewards.Derived("Plain");
            s.Rig.Tick(250);

            if (kept)
            {
                Assert.AreEqual(("New title", RandomOfferFlags.Update), (s.Offers.Single().Title, s.Offers.Single().Flags));
                return;
            }

            Assert.AreEqual(0, s.Offers.Count);

            // The wait ended with the guide: its coming back brings no Update.
            s.Rig.Catalog = Catalog(Plain());
            s.Rewards.Derived("Plain");
            s.Rig.Tick(250);
            Assert.AreEqual(0, s.Offers.Count);
        }

        // ---- /quest random -----------------------------------------------------------------------------------------------

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void QuestRandom_WithAV9Session_OffersAndWritesNothing(bool killTask)
        {
            var s = V9(killTask ? Hunt("Q", group: true) : Plain("Q", exclusive: true));
            s.Rig.Facts.InFellowship = true;
            s.Rig.Primary = "v1|Elsewhere";

            QuestTrackerCommandService.Run(s.Commands(), "random", "");
            s.Rig.Tick(250);

            var offer = s.Offers.Single();
            Assert.AreEqual(("Q", killTask ? RandomOfferFlags.Group | RandomOfferFlags.KillTask : RandomOfferFlags.Exclusive), (offer.Id, offer.Flags));
            var note = killTask ? " (recommended level 10, group quest)" : " (recommended level 10)";
            Assert.AreEqual($"Random quest: Q title{note}. Accept it in the Random quest box.", s.Said.Single());
            Assert.AreEqual("v1|Elsewhere", s.Rig.Primary);
            Assert.AreEqual(0, s.Count(QuestTrackerKind.KillTasks));
            Assert.AreEqual(0, s.Count(QuestTrackerKind.QuestStarted));

            // Its pending reward is updated as an op's is.
            s.Rewards.Derived("Q");
            s.Rig.Tick(250);
            Assert.AreEqual(2, s.Offers.Count);
            Assert.IsTrue(s.Offers[1].Flags.HasFlag(RandomOfferFlags.Update));
        }

        [TestMethod]
        public void QuestRandomTwice_OffersTwoQuests()
        {
            var s = V9(Plain("Alpha"), Plain("Beta"));
            var env = s.Commands();

            QuestTrackerCommandService.Run(env, "random", "");
            QuestTrackerCommandService.Run(env, "random", "");

            CollectionAssert.AreEqual(new[] { "Alpha", "Beta" }, s.Offers.Select(o => o.Id).ToArray());
            Assert.IsNull(s.Rig.Primary);
        }

        [TestMethod]
        public void QuestRandom_NothingFits_IsTheChatLine_AndNoOffer()
        {
            var s = V9(Plain(levelMin: 200, levelRec: 200));

            QuestTrackerCommandService.Run(s.Commands(), "random", "");

            Assert.AreEqual(QuestTrackerCommandService.NoEligibleLine, s.Said.Single());
            Assert.AreEqual(0, s.Offers.Count);
        }

        [TestMethod]
        public void QuestRandom_WithNoWebSession_TracksAsBefore()
        {
            var s = V9(Plain());

            QuestTrackerCommandService.Run(s.Commands(web: false), "random", "");

            Assert.AreEqual("v1|Plain", s.Rig.Primary);
            Assert.AreEqual("Random quest: Plain title (recommended level 10). /quest random again to reroll; /quest next shows your steps.", s.Said.Single());
            Assert.AreEqual(0, s.Offers.Count);
        }

        [TestMethod]
        [DataRow(9u)]
        [DataRow(8u)]
        public void QuestRandom_AnswersInsteadOfARandomStillWaitingOnRows(uint version)
        {
            var s = new Session(version, Plain("Alpha"), Plain("Beta"));
            s.Rig.Draw = 0;
            s.Rig.WarmReady = false;
            s.Ask(QuestTrackerOp.Random);
            s.Rig.WarmReady = true;

            QuestTrackerCommandService.Run(s.Commands(), "random", "");
            s.Rig.Tick(QuestTrackerFeed.WorldQuestWarmRetryMs);
            s.Rig.Tick(QuestTrackerFeed.WorldQuestWarmRetryMs);

            StringAssert.StartsWith(s.Said.Single(), "Random quest: Alpha title");

            // Without the cancel the retry answers again: a second offer on v9, and Beta as the primary below v9.
            if (version == 9)
                Assert.AreEqual("Alpha", s.Offers.Single().Id);
            else
                Assert.AreEqual("v1|Alpha", s.Rig.Primary);
        }

        [TestMethod]
        [DataRow(9u)]
        [DataRow(8u)]
        public void QuestRandom_WhileRowsAreCold_LeavesTheWaitingClick(uint version)
        {
            var s = new Session(version, Plain());
            s.Rig.WarmReady = false;
            s.Ask(QuestTrackerOp.Random);

            QuestTrackerCommandService.Run(s.Commands(), "random", "");
            Assert.AreEqual(QuestTrackerCommandService.StillLoadingLine, s.Said.Single());

            s.Rig.WarmReady = true;
            s.Rig.Tick(QuestTrackerFeed.WorldQuestWarmRetryMs);

            if (version == 9)
                Assert.AreEqual("Plain", s.Offers.Single().Id);
            else
                Assert.AreEqual("v1|Plain", s.Rig.Primary);
        }

        // ---- below v9 ----------------------------------------------------------------------------------------------------

        [TestMethod]
        [DataRow(QuestTrackerOp.Random)]
        [DataRow(QuestTrackerOp.RandomFiltered)]
        public void AV8Session_StillActsAtOnce_AndNeverGetsAnOffer(QuestTrackerOp op)
        {
            var quest = new Session(8, Plain());
            quest.Ask(op);
            quest.Rewards.Derived("Plain");
            quest.Rig.Tick(250);
            Assert.AreEqual("v1|Plain", quest.Rig.Primary);
            Assert.AreEqual(0, quest.Offers.Count);

            var hunt = new Session(8, Hunt());
            hunt.Ask(op);
            hunt.Rewards.Derived("Hunt");
            hunt.Rig.Tick(250);
            Assert.IsNull(hunt.Rig.Primary);
            Assert.AreEqual(1, hunt.Count(QuestTrackerKind.KillTasks), "listed at once");
            Assert.AreEqual(0, hunt.Offers.Count);
            Assert.AreEqual(QuestTrackerCommandService.KillTaskPickLine(Hunt()), hunt.Said.Single());
        }

        [TestMethod]
        public void QuestRandom_WithAV8Session_TracksAtOnce()
        {
            var s = new Session(8, Plain());

            QuestTrackerCommandService.Run(s.Commands(), "random", "");
            s.Rig.Tick(250);

            Assert.AreEqual("v1|Plain", s.Rig.Primary);
            Assert.AreEqual(0, s.Offers.Count);
            StringAssert.EndsWith(s.Said.Single(), "/quest random again to reroll; /quest next shows your steps.");
        }
    }
}
