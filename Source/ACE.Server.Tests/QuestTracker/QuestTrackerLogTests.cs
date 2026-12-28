using System.Linq;

using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    [TestClass]
    public class QuestTrackerLogTests
    {
        private static QuestGuide G(string id, string title = null, QuestGuideTier tier = QuestGuideTier.A, int? min = 1, int? max = null, bool exclusive = false, QuestCondition complete = null)
            => Guide(id, new[] { Step("a", Stamp(id + "A")) }, tier: tier, levelMin: min, levelMax: max, title: title ?? id, exclusive: exclusive, complete: complete);

        [TestMethod]
        public void PrimaryValue_RoundTrips_AndEverythingElseIsNoneOrUnknown()
        {
            Assert.AreEqual("v1|TrainingAcademy", QuestTrackerPrimary.Format("TrainingAcademy"));

            Assert.AreEqual(PrimaryKind.Quest, QuestTrackerPrimary.Parse("v1|TrainingAcademy", out var id));
            Assert.AreEqual("TrainingAcademy", id);

            foreach (var none in new string[] { null, "", "  " })
                Assert.AreEqual(PrimaryKind.None, QuestTrackerPrimary.Parse(none, out _), none ?? "null");

            foreach (var unknown in new[] { "v2|X", "v1", "v1|", "v1|a b", "v1|a|b", "V1|X", "x", "v1|" + new string('a', 49) })
            {
                Assert.AreEqual(PrimaryKind.Unknown, QuestTrackerPrimary.Parse(unknown, out var nope), unknown);
                Assert.IsNull(nope);
            }

            Assert.AreEqual(PrimaryKind.Quest, QuestTrackerPrimary.Parse("v1|" + new string('a', 48), out _));
        }

        [TestMethod]
        public void Lookup_ExactIdWins_ThenAUniquePrefix_AmbiguityIsNull()
        {
            var c = Catalog(G("Alpha", "Alpine Hike"), G("Alp", "Short"), G("Beta", "Beta Quest"));

            Assert.AreEqual("Alp", QuestGuideLookup.Find(c, "alp").Id, "exact id beats the two prefix matches");
            Assert.AreEqual("Beta", QuestGuideLookup.Find(c, "beta q").Id, "title prefix");
            Assert.AreEqual("Beta", QuestGuideLookup.Find(c, "Be").Id, "id prefix");
            Assert.AreEqual("Alpha", QuestGuideLookup.Find(c, "Alph").Id, "Alpha by id; Alpine by neither, so the prefix is unique");
        }

        [TestMethod]
        public void Lookup_AmbiguousOrUnknownOrBlank_IsNull()
        {
            var c = Catalog(G("Alpha"), G("Alpine"));

            Assert.IsNull(QuestGuideLookup.Find(c, "Al"));
            Assert.IsNull(QuestGuideLookup.Find(c, "zzz"));
            Assert.IsNull(QuestGuideLookup.Find(c, " "));
            Assert.IsNull(QuestGuideLookup.Find(c, null));
            Assert.IsNull(QuestGuideLookup.Find(null, "Alpha"));
        }

        [TestMethod]
        public void LogPage_IsOrderedByTitle_AndPaged()
        {
            var guides = Enumerable.Range(0, 25).Select(i => G("Q" + i.ToString("D2"), "Title " + (24 - i).ToString("D2"))).ToList();
            var f = new FakeTrackerFacts();

            var p0 = QuestTrackerLog.BuildPage(guides, f, null, 0);
            var p2 = QuestTrackerLog.BuildPage(guides, f, null, 2);

            Assert.AreEqual(3, p0.Pages);
            Assert.AreEqual(10, p0.Entries.Count);
            Assert.AreEqual("Title 00", p0.Entries[0].Title);
            Assert.AreEqual("Q24", p0.Entries[0].QuestId);
            Assert.AreEqual(5, p2.Entries.Count);
            Assert.AreEqual((ushort)2, p2.Page);

            var beyond = QuestTrackerLog.BuildPage(guides, f, null, 99);
            Assert.AreEqual((ushort)2, beyond.Page, "a page past the end is the last page");
        }

        [TestMethod]
        public void LogPage_Empty_IsTheEmptyLog()
        {
            Assert.AreSame(QuestLogPageView.Empty, QuestTrackerLog.BuildPage(new QuestGuide[0], new FakeTrackerFacts(), null, 0));
        }

        [TestMethod]
        public void LogPage_NeverCarriesMoreThan256Entries_WhateverThePageSize()
        {
            var guides = Enumerable.Range(0, 300).Select(i => G("Q" + i.ToString("D3"))).ToList();
            var page = QuestTrackerLog.BuildPage(guides, new FakeTrackerFacts(), null, 0, pageSize: 1000);

            Assert.AreEqual(QuestTrackerWire.MaxLogEntries, page.Entries.Count);
            var body = QuestTrackerWire.EncodeLog(QuestTrackerWireTests.Now, page);
            Assert.AreEqual(256, System.BitConverter.ToUInt16(body, 6));
        }

        [TestMethod]
        public void LogEntry_FlagsAndLevels()
        {
            var f = new FakeTrackerFacts { Level = 20 }.WorldQuest("QDoneDone", 0).Stamp("QDoneA");
            var g = G("QDone", min: 15, max: 30, exclusive: true);
            var e = QuestTrackerLog.Entry(g, f, "qdone");

            Assert.AreEqual(QuestLogFlags.Primary | QuestLogFlags.Started | QuestLogFlags.Exclusive | QuestLogFlags.Eligible, e.Flags);
            Assert.AreEqual((ushort)15, e.LevelMin);
            Assert.AreEqual((ushort)30, e.LevelMax);
            Assert.AreEqual(QuestTier.A, e.Tier);

            var done = QuestTrackerLog.Entry(G("Fin", complete: Stamp("FinDone")), new FakeTrackerFacts { NowUnix = 100 }.Stamp("FinDone").WorldQuest("FinDone", 500), null);
            Assert.AreEqual(QuestLogFlags.Started | QuestLogFlags.Complete | QuestLogFlags.Cooldown, done.Flags, "complete and on cooldown: not eligible");
            Assert.AreEqual(500u, done.AvailableAtUnix);
        }

        [TestMethod]
        public void Eligible_FollowsDesign25()
        {
            var ready = new FakeTrackerFacts { Level = 10 }.WorldQuest("QDone");

            Assert.IsTrue(QuestTrackerLog.IsEligible(G("Q", min: 5, max: 15), ready));
            Assert.IsFalse(QuestTrackerLog.IsEligible(G("Q", min: 11), ready), "below level.min");
            Assert.IsTrue(QuestTrackerLog.IsEligible(G("Q", min: 1, max: 9), ready), "above level.max is still eligible: random has no max gate");
            Assert.IsFalse(QuestTrackerLog.IsEligible(G("Q", tier: QuestGuideTier.C), ready), "tier C is never offered");
            Assert.IsFalse(QuestTrackerLog.IsEligible(G("Q", min: null), ready), "no level.min");
            Assert.IsFalse(QuestTrackerLog.IsEligible(G("Q"), new FakeTrackerFacts { Level = 10, NowUnix = 5 }.WorldQuest("QDone", 99)), "the cooldown has not passed (the complete stamp is QDone)");
            Assert.IsFalse(QuestTrackerLog.IsEligible(G("Q"), new FakeTrackerFacts { Level = 10 }.MaxedOut("QDone")), "solved its last time");
            Assert.IsFalse(QuestTrackerLog.IsEligible(Guide("R", new[] { Step("a", Manual()) }, requires: new QuestCondition[] { Stamp("Req") }, complete: Stamp("R")), new FakeTrackerFacts { Level = 10 }.WorldQuest("R")), "requires not met");
            Assert.IsTrue(QuestTrackerLog.IsEligible(Guide("R", new[] { Step("a", Manual()) }, requires: new QuestCondition[] { Stamp("Req") }, complete: Stamp("R")), new FakeTrackerFacts { Level = 10 }.WorldQuest("R").Stamp("Req")));
        }
    }
}
