using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

using ACE.Entity.Enum.Properties;
using ACE.Server.Managers;
using ACE.Server.QuestTracker;
using ACE.Server.Tests.QuestStatus;
using ACE.Server.Tests.QuestTracker.Portals;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>
    /// The Player half of guide chaining and the completion row, on a bare Player with the real QuestManager: the one primary writer, the
    /// desktop latch routed through it, the on-complete chain on the tick, and the leave chain. The catalog and the settings are process
    /// statics: every test seeds what it reads and restores it in a finally.
    /// </summary>
    [TestClass]
    public class QuestTrackerChainPlayerTests
    {
        private const ushort Area = 0x7202;
        private const ushort Town = 0xA9B4;
        private const ushort Elsewhere = 0x1234;

        private static readonly string[] Derived = { "QuestTracker:A", "QuestTracker:B", "QuestTracker:C", "QuestTracker:Ac" };

        [ClassInitialize]
        public static void ClassInit(TestContext _) => DefaultPropertyManager.LoadDefaultProperties();

        // QuestManager.Update on an existing row reads the world quest row (a database query on a miss); a test has no database, so it seeds
        // a no-limit row for the derived names, as QuestTrackerDetectorPlayerTests does.
        [TestInitialize]
        public void SeedWorldQuests()
        {
            foreach (var name in Derived)
                ACE.Database.DatabaseManager.World.AddCachedQuest(new ACE.Database.Models.World.Quest { Name = name, MaxSolves = -1, MinDelta = 0 });
        }

        [TestCleanup]
        public void ClearWorldQuests()
        {
            foreach (var name in Derived)
                ACE.Database.DatabaseManager.World.ClearCachedQuest(name);
        }

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "ephemeralPositions")]
        private static extern ref Dictionary<PositionType, ACE.Entity.Position> EphemeralPositions(WorldObject wo);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "positionCache")]
        private static extern ref Dictionary<PositionType, ACE.Entity.Position> PositionCache(WorldObject wo);

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "WriteQuestTrackerPrimary")]
        private static extern void WritePrimary(Player player, string value);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "questChainPollAtMs")]
        private static extern ref long ChainPollAt(Player player);

        /// <summary>What the tick said and how often it asked the feed to resend: the Player's two test seams.</summary>
        private sealed class Heard
        {
            public readonly List<string> Lines = new();
            public int Resyncs;
        }

        private static Player Bare(Heard heard = null)
        {
            var p = QuestStatusPlayerKit.BarePlayer();
            EphemeralPositions(p) = new Dictionary<PositionType, ACE.Entity.Position>();
            PositionCache(p) = new Dictionary<PositionType, ACE.Entity.Position>();

            if (heard != null)
            {
                p.QuestTrackerSayHook = heard.Lines.Add;
                p.QuestTrackerResyncHook = () => heard.Resyncs++;
            }

            return p;
        }

        /// <summary>Makes the 5 s chain re-arm look run on the next tick (the test does not wait for the clock).</summary>
        private static void Tick(Player p, bool lookNow = false)
        {
            if (lookNow)
                ChainPollAt(p) = 0;

            p.CheckQuestTrackerLeave();
        }

        private static ACE.Entity.Position At(ushort landblock) => Fx.Pos((uint)landblock << 16 | 0x0021);

        private static string Primary(Player p) => p.GetProperty(PropertyString.QuestTrackerPrimary);

        private static bool Has(Player p, string quest) => p.QuestManager.GetQuest(quest) != null;

        private static QuestGuide A(QuestGuideNextOn on = QuestGuideNextOn.Complete, params QuestGuideNextCandidate[] next)
            => Guide("A", new[] { Step("s", Stamp("ADone")) }, complete: Stamp("ADone"), title: "Guide A", untrackOnLeave: on == QuestGuideNextOn.Leave ? "area" : null,
                sets: new() { ["area"] = new ushort[] { Area }, ["town"] = new ushort[] { Town } },
                next: new QuestGuideNext(on, next.Length > 0 ? next : new[] { new QuestGuideNextCandidate("B", null), new QuestGuideNextCandidate("C", null) }));

        private static QuestGuide Plain(string id, int? levelMin = 1)
            => Guide(id, new[] { Step("s", Stamp(id + "Step")) }, complete: Stamp(id + "Done"), title: "Guide " + id, levelMin: levelMin);

        private static void With(bool chainEnabled, QuestGuideCatalog catalog, Action body)
        {
            var priorCatalog = QuestGuideCatalog.Current;
            var priorChain = PropertyManager.GetBool("quest_tracker_chain_enabled").Item;
            var priorEnabled = PropertyManager.GetBool("quest_tracker_enabled").Item;

            try
            {
                QuestGuideCatalog.SetCurrent(catalog);
                PropertyManager.ModifyBool("quest_tracker_chain_enabled", chainEnabled);
                PropertyManager.ModifyBool("quest_tracker_enabled", true);
                body();
            }
            finally
            {
                QuestGuideCatalog.SetCurrent(priorCatalog);
                PropertyManager.ModifyBool("quest_tracker_chain_enabled", priorChain);
                PropertyManager.ModifyBool("quest_tracker_enabled", priorEnabled);
            }
        }

        // ------------------------------------------------------------------ the setting

        [TestMethod]
        public void TheChainSetting_ExistsAndDefaultsOn()
            => Assert.IsTrue(DefaultPropertyManager.DefaultBooleanProperties["quest_tracker_chain_enabled"].Item, "new settings default on");

        // ------------------------------------------------------------------ chain on complete

        [TestMethod]
        public void DesktopLatch_GoesThroughTheWriter_WritesTheRow_AndStartsTheNextGuide()
        {
            var heard = new Heard();
            var p = Bare(heard);

            With(true, Catalog(A(), Plain("B"), Plain("C")), () =>
            {
                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|A");
                p.Location = At(Town);
                QuestStatusPlayerKit.AddRow(p, "ADone", 1, 1_000_000);
                p.OnQuestTrackerStamp("ADone"); // the hook marks the latch work

                p.CheckQuestTrackerLeave();

                Assert.IsTrue(Has(p, "QuestTracker:A"), "the latch transition wrote the completion row");
                Assert.AreEqual("v1|B", Primary(p), "the chain started the first candidate");
                CollectionAssert.AreEqual(new[] { "Guide A complete. Now tracking: Guide B." }, heard.Lines, "the finish is reported, not a plain 'now tracking'");
                Assert.AreEqual(1, heard.Resyncs, "the feed is asked to resend once");
            });
        }

        [TestMethod]
        public void AnUnderLevelTarget_StillChains_AndTheLineNamesTheLevel()
        {
            var heard = new Heard();
            var p = Bare(heard);
            p.SetProperty(PropertyInt.Level, 3);

            With(true, Catalog(A(), Plain("B", levelMin: 10), Plain("C")), () =>
            {
                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|A");
                p.Location = At(Town);
                WritePrimary(p, "v1|A|done");

                Tick(p);

                Assert.AreEqual("v1|B", Primary(p));
                CollectionAssert.AreEqual(new[]
                {
                    "Guide A complete. Now tracking: Guide B.",
                    "Guide B is meant for level 10+. You can start it now, but it will be dangerous.",
                }, heard.Lines);
            });
        }

        // ------------------------------------------------------------------ re-arm of the on-complete chain

        [TestMethod]
        public void LoggingOutBetweenTheLatchAndTheTick_TheNextLoginChains()
        {
            var first = Bare(new Heard());

            With(true, Catalog(A(), Plain("B"), Plain("C")), () =>
            {
                first.SetProperty(PropertyString.QuestTrackerPrimary, "v1|A");
                WritePrimary(first, "v1|A|done"); // armed in memory only, then the player logs out before any tick

                // the next login is a new Player object that holds only the persisted value
                var heard = new Heard();
                var second = Bare(heard);
                second.SetProperty(PropertyString.QuestTrackerPrimary, "v1|A|done");
                second.Location = At(Town);

                Tick(second);

                Assert.AreEqual("v1|B", Primary(second));
                CollectionAssert.AreEqual(new[] { "Guide A complete. Now tracking: Guide B." }, heard.Lines);

                Tick(second, lookNow: true);
                Tick(second, lookNow: true);
                Assert.AreEqual(1, heard.Lines.Count, "the chain speaks once");
            });
        }

        [TestMethod]
        public void TheSettingOffAtTheLatch_ThenOn_ChainsOnTheNextLook()
        {
            var heard = new Heard();
            var p = Bare(heard);

            With(false, Catalog(A(), Plain("B"), Plain("C")), () =>
            {
                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|A");
                p.Location = At(Town);
                WritePrimary(p, "v1|A|done");
                Tick(p);
                Tick(p, lookNow: true);
                Assert.AreEqual("v1|A|done", Primary(p), "the setting is off: nothing chains");
                Assert.AreEqual(0, heard.Lines.Count);

                PropertyManager.ModifyBool("quest_tracker_chain_enabled", true);
                Tick(p, lookNow: true);

                Assert.AreEqual("v1|B", Primary(p));
                CollectionAssert.AreEqual(new[] { "Guide A complete. Now tracking: Guide B." }, heard.Lines);
            });
        }

        [TestMethod]
        public void NoQualifyingTarget_StaysLatched_SilentlyAndWithoutLooping()
        {
            var heard = new Heard();
            var p = Bare(heard);

            With(true, Catalog(A(), Plain("B"), Plain("C")), () =>
            {
                QuestStatusPlayerKit.AddRow(p, "BDone", 1, 1_000_000);
                QuestStatusPlayerKit.AddRow(p, "CDone", 1, 1_000_000);
                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|A|done");
                p.Location = At(Town);

                for (var i = 0; i < 4; i++)
                    Tick(p, lookNow: true);

                Assert.AreEqual("v1|A|done", Primary(p));
                Assert.AreEqual(0, heard.Lines.Count, "no chat when nothing chains");
                Assert.AreEqual(0, heard.Resyncs);

                // switching the setting off and on again is one more look, and it is just as quiet
                PropertyManager.ModifyBool("quest_tracker_chain_enabled", false);
                Tick(p, lookNow: true);
                PropertyManager.ModifyBool("quest_tracker_chain_enabled", true);
                Tick(p, lookNow: true);
                Assert.AreEqual("v1|A|done", Primary(p));
                Assert.AreEqual(0, heard.Lines.Count);
            });
        }

        [TestMethod]
        public void TheLoginLook_WaitsForAPosition_AndOnlyChainsALatchedGuideWithAnOnCompleteNext()
        {
            var heard = new Heard();
            var p = Bare(heard);

            With(true, Catalog(A(), Plain("B"), Plain("C")), () =>
            {
                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|A|done");

                Tick(p); // no position yet: the arm is kept
                Assert.AreEqual("v1|A|done", Primary(p));

                p.Location = At(Town);
                Tick(p);
                Assert.AreEqual("v1|B", Primary(p), "the arm survived the tick that had no position");
            });

            var other = Bare(new Heard());

            With(true, Catalog(A(), Plain("B"), Plain("C")), () =>
            {
                other.SetProperty(PropertyString.QuestTrackerPrimary, "v1|B|done"); // B has no next
                other.Location = At(Town);
                Tick(other, lookNow: true);
                Assert.AreEqual("v1|B|done", Primary(other));

                other.SetProperty(PropertyString.QuestTrackerPrimary, "v1|A"); // not latched
                Tick(other, lookNow: true);
                Assert.AreEqual("v1|A", Primary(other));
            });
        }

        [TestMethod]
        public void TheSettingOff_LeavesTheGuideLatched_ButStillWritesTheRow()
        {
            var p = Bare();

            With(false, Catalog(A(), Plain("B"), Plain("C")), () =>
            {
                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|A");
                p.Location = At(Town);
                QuestStatusPlayerKit.AddRow(p, "ADone", 1, 1_000_000);
                p.OnQuestTrackerStamp("ADone");

                p.CheckQuestTrackerLeave();
                p.CheckQuestTrackerLeave();

                Assert.AreEqual("v1|A|done", Primary(p), "no chain");
                Assert.IsTrue(Has(p, "QuestTracker:A"), "the completion row is not part of the chain setting");
            });
        }

        [TestMethod]
        public void NoCandidateLeft_TheLastGuideStaysLatched()
        {
            var p = Bare();

            With(true, Catalog(A(), Plain("B"), Plain("C")), () =>
            {
                QuestStatusPlayerKit.AddRow(p, "BDone", 1, 1_000_000);
                QuestStatusPlayerKit.AddRow(p, "CDone", 1, 1_000_000);
                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|A");
                p.Location = At(Town);
                QuestStatusPlayerKit.AddRow(p, "ADone", 1, 1_000_000);
                p.OnQuestTrackerStamp("ADone");

                p.CheckQuestTrackerLeave();

                Assert.AreEqual("v1|A|done", Primary(p), "every candidate is finished: the chain does nothing");
            });
        }

        [TestMethod]
        public void SwitchingAwayBeforeTheTick_CancelsTheChain()
        {
            var p = Bare();

            With(true, Catalog(A(), Plain("B"), Plain("C")), () =>
            {
                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|A");
                p.Location = At(Town);

                WritePrimary(p, "v1|A|done"); // the latch transition: the chain is pending
                WritePrimary(p, "v1|C");      // the player tracks something else before the next tick

                p.CheckQuestTrackerLeave();

                Assert.AreEqual("v1|C", Primary(p), "the pending chain saw a different primary and did nothing");
                Assert.IsTrue(Has(p, "QuestTracker:A"), "replacing a latched guide wrote its completion row");
            });
        }

        [TestMethod]
        public void TheChainRunsOncePerLatch()
        {
            var p = Bare();

            With(true, Catalog(A(), Plain("B"), Plain("C")), () =>
            {
                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|A");
                p.Location = At(Town);
                WritePrimary(p, "v1|A|done");
                p.CheckQuestTrackerLeave();
                Assert.AreEqual("v1|B", Primary(p));

                WritePrimary(p, "v1|A|done"); // the latch written over another primary is not an unlatched-to-latched transition of A
                p.CheckQuestTrackerLeave();
                p.CheckQuestTrackerLeave();

                Assert.AreEqual("v1|A|done", Primary(p), "no pending chain was armed: only a transition of the same guide arms it");
            });
        }

        [TestMethod]
        public void AGuideWithoutANextBlock_NeverChains()
        {
            var p = Bare();

            With(true, Catalog(Plain("B"), Plain("C")), () =>
            {
                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|B");
                p.Location = At(Town);
                QuestStatusPlayerKit.AddRow(p, "BDone", 1, 1_000_000);
                p.OnQuestTrackerStamp("BDone");

                p.CheckQuestTrackerLeave();

                Assert.AreEqual("v1|B|done", Primary(p));
            });
        }

        // ------------------------------------------------------------------ chain on leave

        private static QuestGuide Ac()
            => Guide("Ac", new[] { Step("s", Stamp("AcStep")) }, complete: Stamp("AcDone"), title: "Guide Ac", untrackOnLeave: "area",
                sets: new() { ["area"] = new ushort[] { Area }, ["town"] = new ushort[] { Town } },
                next: new QuestGuideNext(QuestGuideNextOn.Leave, new[] { new QuestGuideNextCandidate("B", "town") }));

        [TestMethod]
        public void LeavingForATown_StartsTheChainedGuide_AndAFinishedLeaverKeepsItsRow()
        {
            var heard = new Heard();
            var p = Bare(heard);

            With(true, Catalog(Ac(), Plain("B")), () =>
            {
                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|Ac|done");
                p.Location = At(Area);
                p.CheckQuestTrackerLeave();
                Assert.AreEqual("v1|Ac|done", Primary(p), "inside the area nothing happens");

                p.Location = At(Town);
                p.CheckQuestTrackerLeave();

                Assert.AreEqual("v1|B", Primary(p));
                Assert.IsTrue(Has(p, "QuestTracker:Ac"), "the finished guide keeps reading Complete after the chain replaced it");
                CollectionAssert.AreEqual(new[] { "Guide Ac complete. Now tracking: Guide B." }, heard.Lines);
                Assert.AreEqual(1, heard.Resyncs);
            });
        }

        [TestMethod]
        public void LeavingAnUnfinishedGuide_ForATown_ChainsToo_WithNoRow()
        {
            var heard = new Heard();
            var p = Bare(heard);
            p.SetProperty(PropertyInt.Level, 3);

            With(true, Catalog(Ac(), Plain("B", levelMin: 10)), () =>
            {
                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|Ac");
                p.Location = At(Town);
                p.CheckQuestTrackerLeave();

                Assert.AreEqual("v1|B", Primary(p));
                Assert.IsFalse(Has(p, "QuestTracker:Ac"), "an unfinished guide gets no completion row");
                CollectionAssert.AreEqual(new[]
                {
                    "Now tracking: Guide B.",
                    "Guide B is meant for level 10+. You can start it now, but it will be dangerous.",
                }, heard.Lines, "no finish is claimed; the level the player has (3) is below the target's minimum");
            });
        }

        [TestMethod]
        public void LeavingForNoChainedLandblock_ClearsThePrimary_ButAFinishedGuideKeepsItsRow()
        {
            var heard = new Heard();
            var p = Bare(heard);

            With(true, Catalog(Ac(), Plain("B")), () =>
            {
                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|Ac|done");
                p.Location = At(Elsewhere);
                p.CheckQuestTrackerLeave();

                Assert.IsNull(Primary(p));
                Assert.IsTrue(Has(p, "QuestTracker:Ac"), "the clear went through the one writer, which ensures the row");
                CollectionAssert.AreEqual(new[] { "Guide Ac: no longer tracked (left the area)." }, heard.Lines);
                Assert.AreEqual(1, heard.Resyncs);
            });
        }

        [TestMethod]
        public void LeavingWithTheSettingOff_ClearsAsBefore()
        {
            var p = Bare();

            With(false, Catalog(Ac(), Plain("B")), () =>
            {
                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|Ac|done");
                p.Location = At(Town);
                p.CheckQuestTrackerLeave();

                Assert.IsNull(Primary(p));
            });
        }

        [TestMethod]
        public void AnAcademyUntrackedByHandBeforeLeaving_DoesNotChain()
        {
            var p = Bare();

            With(true, Catalog(Ac(), Plain("B")), () =>
            {
                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|Ac");
                p.Location = At(Area);
                p.CheckQuestTrackerLeave();

                WritePrimary(p, null); // /quest untrack
                p.Location = At(Town);
                p.CheckQuestTrackerLeave();

                Assert.IsNull(Primary(p), "only a still-tracked guide chains");
            });
        }

        // ------------------------------------------------------------------ re-track

        [TestMethod]
        public void ReTrackingAFinishedGuide_ErasesTheRow_ThroughTheRealQuestManager()
        {
            var p = Bare();

            With(false, Catalog(A(), Plain("B"), Plain("C")), () =>
            {
                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|A");
                WritePrimary(p, "v1|A|done");
                WritePrimary(p, null);
                Assert.IsTrue(Has(p, "QuestTracker:A"));

                WritePrimary(p, "v1|A"); // /quest track A: the guide's own stamp (ADone) is not held, so it is the row that says "finished"

                Assert.IsFalse(Has(p, "QuestTracker:A"), "a re-track starts a clean run");
            });
        }
    }
}
