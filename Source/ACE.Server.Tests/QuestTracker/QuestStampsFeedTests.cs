using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;

using ACE.Server.Entity;
using ACE.Server.Managers;
using ACE.Server.QuestTracker;
using ACE.Server.Tests.QuestStatus;
using ACE.Server.Tests.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>
    /// Contract v2 kind 4 Stamps (Docs/WebClient/quest-tracker-v2.md section 4): the encoder and its golden, the view builder, the feed that sends it
    /// to v2 sessions only (after the tracker, coalesced, de-duplicated) and the production wiring on a Player.
    /// </summary>
    [TestClass]
    public class QuestStampsFeedTests
    {
        private const uint Now = QuestTrackerWireTests.Now;

        // 120 own, 300 account, high-water 250, Enabled; rows 100 (Reached|Gem|GemClaimed), 250 (Reached|Gem), 400 (none). Derived by hand from the doc table.
        private const string GoldenStampsHex =
            "0200000004000300c086fd6a780000002c010000fa000000011e0064000000071700506f7274616c2067656d3a204d61726b6574706c6163651f00fa000000031800506f7274616c2067656d3a20546f776e204e6574776f726b1900900100000012004d756c65206361706163697479202b313030";

        private static QuestStampsView Sample() => new QuestStampsView(120, 300, 250, true, new[]
        {
            new QuestStampRowView(100, QuestStampRowFlags.Reached | QuestStampRowFlags.Gem | QuestStampRowFlags.GemClaimed, "Portal gem: Marketplace"),
            new QuestStampRowView(250, QuestStampRowFlags.Reached | QuestStampRowFlags.Gem, "Portal gem: Town Network"),
            new QuestStampRowView(400, 0, "Mule capacity +100"),
        });

        private static QuestStampsView WithOwn(uint own) => Sample() with { OwnCount = own };

        private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

        private static List<byte[]> Stamps(FeedRig rig) => rig.Sent.Where(b => b[4] == (byte)QuestTrackerKind.Stamps).ToList();

        // ------------------------------------------------------------------ encoder

        [TestMethod]
        public void Golden_MatchesTheEncoder_AndTheDoc()
        {
            Assert.AreEqual(GoldenStampsHex, Hex(QuestTrackerWire.EncodeStamps(Now, Sample(), 2)));

            var doc = PooledLootSourceText.ReadRaw("Docs/WebClient/quest-tracker-v2.md").Replace("\r\n", "\n");
            Assert.IsTrue(doc.Split('\n').Any(l => l.Trim() == GoldenStampsHex), "the golden is a whole line of the doc");
        }

        [TestMethod]
        public void Layout_RowLengthsAndFlags_AreWhatTheDocSays()
        {
            var b = QuestTrackerWire.EncodeStamps(Now, Sample(), 2);

            Assert.AreEqual(2u, BinaryPrimitives.ReadUInt32LittleEndian(b));
            Assert.AreEqual((byte)QuestTrackerKind.Stamps, b[4]);
            Assert.AreEqual(3, BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(6)), "count = rows");
            Assert.AreEqual(1, b[12 + 12], "Enabled is bit0 of the flags byte after the three counts");

            var p = QuestTrackerWire.HeaderLength + 13;
            var flags = new List<byte>();

            for (var i = 0; i < 3; i++)
            {
                var n = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(p));
                var labelLen = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(p + 2 + 5));
                Assert.AreEqual(4 + 1 + 2 + labelLen, n, "rowLength counts the bytes after itself");
                flags.Add(b[p + 2 + 4]);
                p += 2 + n;
            }

            CollectionAssert.AreEqual(new byte[] { 7, 3, 0 }, flags);
            Assert.AreEqual(b.Length, p);
        }

        [TestMethod]
        public void Bounds_SixtyFourRowsEncode_SixtyFiveThrow_AndALongLabelIsCutOnACharBoundary()
        {
            QuestStampsView Many(int n) => new QuestStampsView(0, 0, 0, true, Enumerable.Range(1, n).Select(i => new QuestStampRowView((uint)i, 0, "r" + i)).ToList());

            var ok = QuestTrackerWire.EncodeStamps(Now, Many(64), 2);
            Assert.AreEqual(64, BinaryPrimitives.ReadUInt16LittleEndian(ok.AsSpan(6)));
            Assert.ThrowsExactly<ArgumentException>(() => QuestTrackerWire.EncodeStamps(Now, Many(65), 2));

            // 63 ASCII bytes then a 3-byte character straddles byte 64: the cut backs off to 63, never a split character
            var label = new string('a', 63) + (char)0x20AC + "tail";
            var cut = QuestTrackerWire.EncodeStamps(Now, new QuestStampsView(0, 0, 0, true, new[] { new QuestStampRowView(1, 0, label) }), 2);
            var len = BinaryPrimitives.ReadUInt16LittleEndian(cut.AsSpan(QuestTrackerWire.HeaderLength + 13 + 2 + 5));
            Assert.AreEqual(63, len);
            Assert.AreEqual(new string('a', 63), Encoding.UTF8.GetString(cut, QuestTrackerWire.HeaderLength + 13 + 2 + 5 + 2, len));

            // a character that fits exactly is kept whole
            var fits = new string('a', 61) + (char)0x20AC;
            var kept = QuestTrackerWire.EncodeStamps(Now, new QuestStampsView(0, 0, 0, true, new[] { new QuestStampRowView(1, 0, fits) }), 2);
            Assert.AreEqual(64, BinaryPrimitives.ReadUInt16LittleEndian(kept.AsSpan(QuestTrackerWire.HeaderLength + 13 + 2 + 5)));
        }

        [TestMethod]
        public void Refuses_AV1Header_UndefinedBits_AndAClaimedGemWithoutAGem()
        {
            Assert.ThrowsExactly<ArgumentException>(() => QuestTrackerWire.EncodeStamps(Now, Sample(), 1));

            QuestStampsView One(QuestStampRowFlags f) => new QuestStampsView(0, 0, 0, true, new[] { new QuestStampRowView(1, f, "x") });
            // every bit is defined since the crate/pack bits (0x08..0x80), so only the Claimed-without-base rules remain on the row flags
            Assert.ThrowsExactly<ArgumentException>(() => QuestTrackerWire.EncodeStamps(Now, One(QuestStampRowFlags.CrateClaimed), 2));
            Assert.ThrowsExactly<ArgumentException>(() => QuestTrackerWire.EncodeStamps(Now, One(QuestStampRowFlags.PackClaimed), 2));
            Assert.ThrowsExactly<ArgumentException>(() => QuestTrackerWire.EncodeStamps(Now, One(QuestStampRowFlags.GemClaimed), 2));
            Assert.IsNotNull(QuestTrackerWire.EncodeStamps(Now, One(QuestStampRowFlags.Gem | QuestStampRowFlags.GemClaimed), 2));
        }

        // ------------------------------------------------------------------ view builder

        private static IReadOnlyList<MilestoneRow> Ladder() => QuestStampMilestones.Parse(PooledLootSourceText.ReadRaw("Content/quest-stamps/milestones.json"), out _);

        [TestMethod]
        public void BuildView_FlagsComeFromTheHighWaterMark_AndTheClaimQuests()
        {
            var view = QuestStampMilestones.BuildView(Ladder(), true, 7, 900, 1312, q => q == "QuestStampTier1");

            Assert.AreEqual(7u, view.OwnCount);
            Assert.AreEqual(900u, view.AccountTotal);
            Assert.AreEqual(1312u, view.HighWater);
            Assert.IsTrue(view.Enabled);
            Assert.AreEqual(60, view.Rows.Count);

            var drift = view.Rows.Single(r => r.Label.StartsWith("Portal gem: Drift"));
            Assert.AreEqual(500u, drift.Threshold);
            Assert.AreEqual(QuestStampRowFlags.Reached | QuestStampRowFlags.Gem | QuestStampRowFlags.CrateTierLow, drift.Flags);
            Assert.AreEqual(QuestStampRowFlags.Reached | QuestStampRowFlags.Gem | QuestStampRowFlags.GemClaimed, view.Rows[0].Flags, "tier 1 is claimed");
            Assert.AreEqual(QuestStampRowFlags.Reached, view.Rows.First(r => r.Threshold == 200).Flags);
            Assert.AreEqual((QuestStampRowFlags)0, view.Rows.First(r => r.Threshold == 1400).Flags, "past the mark");
            Assert.IsTrue(view.Rows.Where(r => r.Flags.HasFlag(QuestStampRowFlags.GemClaimed)).All(r => r.Flags.HasFlag(QuestStampRowFlags.Gem)));
        }

        [TestMethod]
        public void BuildView_ReachedFollowsTheMark_WhileTheAccountTotalDecidesClaimable()
        {
            // a deleted character carried the mark to 1312 while the live account total is 900: the 1000 gem row is Reached, but accountTotal < threshold
            var view = QuestStampMilestones.BuildView(Ladder(), true, 10, 900, 1312, _ => false);
            var plateau = view.Rows.Single(r => r.Label.StartsWith("Portal gem: Plateau"));

            Assert.AreEqual(QuestStampRowFlags.Reached | QuestStampRowFlags.Gem | QuestStampRowFlags.CrateTierLow | QuestStampRowFlags.Pack, plateau.Flags);
            Assert.IsTrue(view.AccountTotal < plateau.Threshold, "a client derives claimable as Gem && !GemClaimed && accountTotal >= threshold");
        }

        [TestMethod]
        public void BuildView_CapsAtSixtyFourRows_AndEncodes()
        {
            var big = Enumerable.Range(1, 70).Select(i => new MilestoneRow((uint)i * 10, new[] { new MilestoneEffect("mule", 1) }, null, "Mule " + i)).ToList();
            var view = QuestStampMilestones.BuildView(big, true, 0, 0, 0, _ => false);

            Assert.AreEqual(64, view.Rows.Count);
            Assert.AreEqual(64, BinaryPrimitives.ReadUInt16LittleEndian(QuestTrackerWire.EncodeStamps(Now, view, 2).AsSpan(6)));
        }

        [TestMethod]
        public void IsGemClaimQuest_TracksTheLiveLadder()
        {
            var prior = QuestStampMilestones.Rows;

            try
            {
                QuestStampMilestones.SetRows(Ladder());
                Assert.IsTrue(QuestStampMilestones.IsGemClaimQuest("QuestStampTier3"));
                Assert.IsTrue(QuestStampMilestones.IsGemClaimQuest("questStampTier3"), "quest names compare case-insensitively");
                Assert.IsFalse(QuestStampMilestones.IsGemClaimQuest("SomethingElse"));
                Assert.IsFalse(QuestStampMilestones.IsGemClaimQuest(null));

                QuestStampMilestones.SetRows(new[] { new MilestoneRow(5, Array.Empty<MilestoneEffect>(), new MilestoneGem("OtherClaim", 9), "g") });
                Assert.IsFalse(QuestStampMilestones.IsGemClaimQuest("QuestStampTier3"), "a reload swaps the set");
                Assert.IsTrue(QuestStampMilestones.IsGemClaimQuest("OtherClaim"));
            }
            finally
            {
                QuestStampMilestones.SetRows(prior);
            }
        }

        // ------------------------------------------------------------------ the feed

        private static FeedRig V2Rig()
        {
            var rig = new FeedRig(stamps: true) { StampsView = Sample() };
            rig.Feed.SetClientVersion(2);
            return rig;
        }

        [TestMethod]
        public void AV2Subscriber_GetsTheTrackerThenTheStamps()
        {
            var rig = V2Rig();
            rig.Tick();

            Assert.AreEqual(2, rig.Sent.Count);
            Assert.AreEqual((byte)QuestTrackerKind.Tracker, rig.Sent[0][4]);
            Assert.AreEqual(GoldenStampsHex, Hex(rig.Sent[1]));
            Assert.AreEqual(1, rig.Feed.StampsSendCount);

            rig.Tick(1000);
            Assert.AreEqual(2, rig.Sent.Count, "nothing changed: nothing more is sent");
        }

        [TestMethod]
        public void AReSubscribe_SendsTheStampsAgain_AfterTheTracker()
        {
            var rig = V2Rig();
            rig.Tick();
            rig.Feed.SetClientVersion(2);
            rig.Tick();

            Assert.AreEqual(4, rig.Sent.Count);
            Assert.AreEqual((byte)QuestTrackerKind.Tracker, rig.Sent[2][4]);
            Assert.AreEqual((byte)QuestTrackerKind.Stamps, rig.Sent[3][4]);
        }

        [TestMethod]
        public void AV1Subscriber_NeverGetsStamps()
        {
            var rig = new FeedRig(stamps: true) { StampsView = Sample() };
            rig.Feed.SetClientVersion(1);
            rig.Tick();
            rig.Feed.OnStampsChanged();
            rig.StampsView = WithOwn(121);
            rig.Tick(300);

            Assert.AreEqual(0, Stamps(rig).Count);
            Assert.AreEqual(0, rig.Feed.StampsSendCount);
            Assert.IsTrue(rig.Sent.All(b => BinaryPrimitives.ReadUInt32LittleEndian(b) == 1u), "v1 bytes only");
        }

        [TestMethod]
        public void AV1Session_NeverResendsTheTracker_PastTheFailureRetry()
        {
            var rig = new FeedRig(stamps: true) { StampsView = Sample() };
            rig.Feed.SetClientVersion(1);
            rig.Tick();

            for (var i = 0; i < 4; i++)
                rig.Tick(QuestTrackerFeed.FailureRetryMs + 1000);

            Assert.AreEqual(1, rig.Sent.Count, "a v1 session sends its tracker once and nothing else: no stamps build, no forced resend");
            Assert.AreEqual(0, rig.StampsBuilds, "the view is never built for a v1 session");
        }

        [TestMethod]
        public void AFailedBuild_IsRetriedAtTheNextWindow_NotLost()
        {
            var rig = V2Rig();
            rig.Tick();
            Assert.AreEqual(1, Stamps(rig).Count);

            rig.Feed.OnStampsChanged();
            rig.StampsView = WithOwn(121);
            rig.ThrowOnStampsBuild = true;
            rig.Tick(300);
            Assert.AreEqual(1, Stamps(rig).Count, "the build threw: nothing sent (the flush logged it)");
            Assert.IsTrue(rig.Feed.IsStampsDirty, "the request is put back");

            rig.ThrowOnStampsBuild = false;
            rig.Tick(300);
            Assert.AreEqual(2, Stamps(rig).Count, "the next window sends it");
            Assert.AreEqual(121u, BinaryPrimitives.ReadUInt32LittleEndian(Stamps(rig)[1].AsSpan(QuestTrackerWire.HeaderLength)));
        }

        [TestMethod]
        public void AFailedFirstBuild_KeepsTheSubscribeAnswerOwed()
        {
            var rig = new FeedRig(stamps: true) { StampsView = Sample(), ThrowOnStampsBuild = true };
            rig.Feed.SetClientVersion(2);
            rig.Tick();
            Assert.AreEqual(0, Stamps(rig).Count);

            rig.ThrowOnStampsBuild = false;
            rig.Tick(300);
            Assert.AreEqual(1, Stamps(rig).Count, "the ladder still follows the Subscribe once the build works");
        }

        [TestMethod]
        public void ASessionWithoutAStampsSource_GetsNone()
        {
            var rig = new FeedRig();
            rig.Feed.SetClientVersion(2);
            rig.Tick();
            rig.Feed.OnStampsChanged();
            rig.Tick(300);

            Assert.AreEqual(0, Stamps(rig).Count);
        }

        [TestMethod]
        public void ACountChange_IsSent_AfterTheCoalesceWindow_NotBefore()
        {
            var rig = V2Rig();
            rig.Tick();

            rig.StampsView = WithOwn(121);
            rig.Feed.OnStampsChanged();
            rig.Tick(10);
            Assert.AreEqual(1, Stamps(rig).Count, "inside the window of the last send");

            rig.Tick(300);
            Assert.AreEqual(2, Stamps(rig).Count);
            Assert.AreEqual(121u, BinaryPrimitives.ReadUInt32LittleEndian(Stamps(rig)[1].AsSpan(QuestTrackerWire.HeaderLength)));
        }

        [TestMethod]
        public void ABurstOfStamps_InOneFlush_IsOneMessage()
        {
            var rig = V2Rig();
            rig.Tick();
            var before = Stamps(rig).Count;

            for (uint own = 121; own <= 130; own++)
            {
                rig.StampsView = WithOwn(own);
                rig.Feed.OnStampsChanged();
            }

            rig.Tick(300);
            rig.Tick(300);
            rig.Tick(300);

            Assert.AreEqual(before + 1, Stamps(rig).Count, "ten stamps, one message");
            Assert.AreEqual(130u, BinaryPrimitives.ReadUInt32LittleEndian(Stamps(rig).Last().AsSpan(QuestTrackerWire.HeaderLength)), "carrying the final count");
        }

        [TestMethod]
        public void AQuietSession_NeverRebuildsTheView()
        {
            var rig = V2Rig();
            rig.Tick();
            Assert.AreEqual(1, rig.StampsBuilds);

            for (var i = 0; i < 20; i++)
                rig.Tick(300);

            Assert.AreEqual(1, rig.StampsBuilds, "no hook, no change of signature: no per-tick cost");

            rig.Feed.OnStampsChanged();
            rig.Tick(300);
            rig.Tick(300);
            Assert.AreEqual(2, rig.StampsBuilds, "one hook, one rebuild");
        }

        [TestMethod]
        public void AChangeInsideTheWindow_IsHeldToTheNextWindow_NotDropped()
        {
            var rig = V2Rig();
            rig.Tick();
            rig.StampsView = WithOwn(121);
            rig.Feed.OnStampsChanged();
            rig.Tick(300);
            Assert.AreEqual(2, Stamps(rig).Count);

            rig.StampsView = WithOwn(122);
            rig.Feed.OnStampsChanged();
            rig.Tick(50);
            Assert.AreEqual(2, Stamps(rig).Count, "held");
            rig.Tick(250);
            Assert.AreEqual(3, Stamps(rig).Count, "sent in the next window");
        }

        [TestMethod]
        public void AHookWithNoChange_SendsNothing()
        {
            var rig = V2Rig();
            rig.Tick();
            rig.Feed.OnStampsChanged();
            rig.Tick(300);

            Assert.AreEqual(1, Stamps(rig).Count, "an identical body is not sent again");
        }

        [TestMethod]
        public void ACrossing_IsSent_WithTheNewRowFlags()
        {
            var rig = V2Rig();
            rig.Tick();

            rig.StampsView = Sample() with
            {
                HighWater = 400,
                Rows = Sample().Rows.Select(r => r.Threshold == 400 ? r with { Flags = QuestStampRowFlags.Reached } : r).ToList(),
            };
            rig.Feed.OnStampsChanged();
            rig.Tick(300);

            var sent = Stamps(rig);
            Assert.AreEqual(2, sent.Count);
            Assert.AreEqual(400u, BinaryPrimitives.ReadUInt32LittleEndian(sent[1].AsSpan(QuestTrackerWire.HeaderLength + 8)));
        }

        [TestMethod]
        public void AGemClaim_ReSendsTheLadder_ThroughTheQuestHook()
        {
            var prior = QuestStampMilestones.Rows;

            try
            {
                QuestStampMilestones.SetRows(Ladder());
                var rig = V2Rig();
                rig.Tick();

                rig.Feed.OnQuestChanged("SomeOtherQuest");
                rig.Tick(300);
                Assert.AreEqual(1, Stamps(rig).Count, "an unrelated quest stamp is not a stamps change");

                rig.StampsView = Sample() with { Rows = Sample().Rows.Select(r => r.Threshold == 250 ? r with { Flags = r.Flags | QuestStampRowFlags.GemClaimed } : r).ToList() };
                rig.Feed.OnQuestChanged("QuestStampTier2");
                rig.Tick(300);
                Assert.AreEqual(2, Stamps(rig).Count);

                rig.Feed.OnQuestsChanged(new[] { "QuestStampTier2" });
                rig.StampsView = Sample();
                rig.Tick(300);
                Assert.AreEqual(3, Stamps(rig).Count, "an erase-all of the claim quest flips the bit back");
            }
            finally
            {
                QuestStampMilestones.SetRows(prior);
            }
        }

        [TestMethod]
        public void AV1SessionIgnoresAGemClaimHook()
        {
            var prior = QuestStampMilestones.Rows;

            try
            {
                QuestStampMilestones.SetRows(Ladder());
                var rig = new FeedRig(stamps: true) { StampsView = Sample() };
                rig.Tick();
                rig.Feed.OnQuestChanged("QuestStampTier2");
                rig.Tick(300);
                Assert.AreEqual(0, Stamps(rig).Count);
            }
            finally
            {
                QuestStampMilestones.SetRows(prior);
            }
        }

        [TestMethod]
        public void ALadderReload_OrASwitchFlip_ReSendsWithoutAHook()
        {
            var rig = V2Rig();
            rig.Tick();

            rig.StampsView = Sample() with { Enabled = false };
            rig.StampsSig = "switch off";
            rig.Tick(300);

            var sent = Stamps(rig);
            Assert.AreEqual(2, sent.Count);
            Assert.AreEqual(0, sent[1][QuestTrackerWire.HeaderLength + 12] & 1, "Enabled cleared");

            rig.Tick(300);
            Assert.AreEqual(2, Stamps(rig).Count, "the same signature again sends nothing");
        }

        [TestMethod]
        public void WhileTheTrackerIsOff_NoStampsAreSent_AndTheyReturnWithIt()
        {
            var rig = V2Rig();
            rig.Tick();
            rig.Enabled = false;
            rig.Tick(300);
            Assert.AreEqual((byte)QuestTrackerKind.Disabled, rig.Last[4]);

            rig.StampsView = WithOwn(500);
            rig.Feed.OnStampsChanged();
            rig.Tick(300);
            Assert.AreEqual(1, Stamps(rig).Count, "nothing while off");

            rig.Enabled = true;
            rig.Tick(300);
            Assert.AreEqual((byte)QuestTrackerKind.Stamps, rig.Last[4], "the ladder follows the tracker back");
            Assert.AreEqual(500u, BinaryPrimitives.ReadUInt32LittleEndian(rig.Last.AsSpan(QuestTrackerWire.HeaderLength)));
        }

        // ------------------------------------------------------------------ production wiring

        [TestMethod]
        public void ThePlayersFeed_IsGivenAStampsSource_AndAStampMarksItDirty()
        {
            DefaultPropertyManager.LoadDefaultProperties();
            var priorGate = PropertyManager.GetBool("quest_stamps_enabled").Item;
            var priorRows = QuestStampMilestones.Rows;

            try
            {
                PropertyManager.ModifyBool("quest_stamps_enabled", true);
                QuestStampMilestones.SetRows(Ladder());

                var p = QuestStatusPlayerKit.BarePlayer();
                QuestStatusPlayerKit.GiveBiota(p);
                p.OnQuestTrackerSubscribe(2);

                var feed = p.QuestTracker;
                feed.Flush();
                Assert.AreEqual(1, feed.StampsSendCount, "the first flush answers the Subscribe with the ladder");

                var view = p.BuildQuestStampsView();
                Assert.AreEqual(60, view.Rows.Count);
                Assert.IsTrue(view.Enabled);
                Assert.AreEqual(0u, view.OwnCount);

                Assert.IsFalse(feed.IsStampsDirty);
                p.HandleQuestStampRowCreated("ArcanePedestalTalk", notify: false);
                Assert.AreEqual(1u, p.BuildQuestStampsView().OwnCount);
                Assert.IsTrue(feed.IsStampsDirty, "a stamp earned asks for a kind 4");
                Assert.AreEqual(1u, p.BuildQuestStampsView().AccountTotal);

                // the coalescing window itself is pinned on the rig's fake clock (ACountChange_IsSent_AfterTheCoalesceWindow_NotBefore)

                var v1 = QuestStatusPlayerKit.BarePlayer();
                QuestStatusPlayerKit.GiveBiota(v1);
                v1.OnQuestTrackerSubscribe(1);
                v1.QuestTracker.Flush();
                Assert.AreEqual(0, v1.QuestTracker.StampsSendCount, "a v1 session never gets one");
            }
            finally
            {
                PropertyManager.ModifyBool("quest_stamps_enabled", priorGate);
                QuestStampMilestones.SetRows(priorRows);
            }
        }

        [TestMethod]
        public void AGemClaimQuestStamp_ReachesTheFeed_ThroughThePlayersHook()
        {
            DefaultPropertyManager.LoadDefaultProperties();
            var priorRows = QuestStampMilestones.Rows;

            try
            {
                QuestStampMilestones.SetRows(Ladder());
                var p = QuestStatusPlayerKit.BarePlayer();
                QuestStatusPlayerKit.GiveBiota(p);
                p.OnQuestTrackerSubscribe(2);
                p.QuestTracker.Flush();
                Assert.IsFalse(p.QuestTracker.IsStampsDirty, "the Subscribe was answered");

                p.OnQuestTrackerStamp("SomeUnrelatedQuest");
                Assert.IsFalse(p.QuestTracker.IsStampsDirty, "an unrelated stamp is not a stamps change");

                p.OnQuestTrackerStamp("QuestStampTier1");
                Assert.IsTrue(p.QuestTracker.IsStampsDirty, "the claim quest of a gem rung is");
            }
            finally
            {
                QuestStampMilestones.SetRows(priorRows);
            }
        }

        [TestMethod]
        public void TheSignature_FollowsTheAccountHighWater_SoASiblingsRaiseRefreshesTheLadder()
        {
            var p = QuestStatusPlayerKit.BarePlayer();
            QuestStatusPlayerKit.GiveBiota(p);

            var before = p.QuestStampsSignature();
            Assert.AreEqual(before, p.QuestStampsSignature(), "stable while nothing moves");

            p.StoredQuestStampHighWater = 777;
            Assert.AreNotEqual(before, p.QuestStampsSignature(), "a raised mark changes it");
        }

        [TestMethod]
        public void TheFeatureFlag_NeedsBothSwitches()
        {
            DefaultPropertyManager.LoadDefaultProperties();
            var priorGate = PropertyManager.GetBool("quest_stamps_enabled").Item;
            var priorMilestones = PropertyManager.GetBool("quest_stamp_milestones_enabled").Item;

            try
            {
                var p = QuestStatusPlayerKit.BarePlayer();
                QuestStatusPlayerKit.GiveBiota(p);

                foreach (var (gate, milestones) in new[] { (true, true), (true, false), (false, true), (false, false) })
                {
                    PropertyManager.ModifyBool("quest_stamps_enabled", gate);
                    PropertyManager.ModifyBool("quest_stamp_milestones_enabled", milestones);
                    Assert.AreEqual(gate && milestones, p.BuildQuestStampsView().Enabled, $"gate {gate} milestones {milestones}");
                }
            }
            finally
            {
                PropertyManager.ModifyBool("quest_stamps_enabled", priorGate);
                PropertyManager.ModifyBool("quest_stamp_milestones_enabled", priorMilestones);
            }
        }
    }
}
