using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;

using ACE.Entity.Enum.Properties;
using ACE.Server.Managers;
using ACE.Server.QuestStatus;
using ACE.Server.QuestTracker;
using ACE.Server.QuestTracker.Portals;
using ACE.Server.QuestTracker.Portals.Nav;
using ACE.Server.Tests.QuestStatus;
using ACE.Server.Tests.QuestTracker.Portals;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>
    /// Request op ChoosePart: the feed rules on FeedRig, then the production wiring on a bare player (raw request bytes, the in-memory choice, Nav and the
    /// primary quest writer that forgets it).
    /// </summary>
    [TestClass]
    public class QuestTrackerChoosePartTests
    {
        private static readonly string[] PartIds = { "mine", "vendor", "camp", "tower" };

        [ClassInitialize]
        public static void ClassInit(TestContext _) => DefaultPropertyManager.LoadDefaultProperties();

        private static AbsoluteLocation At(uint cell, double x) => new(cell, x, x + 1, 0, null);

        private static QuestGuidePart Part(string id, QuestLocation pin = null) => new(id, "Part " + id, null, pin, Array.Empty<QuestLocation>());

        // Four parts with pins x = 11, 21, 31, 41; the fifth, "nowhere", has no place at all.
        private static QuestGuide PartsGuide(bool placeless = false, string[] ids = null)
        {
            ids ??= PartIds;
            var parts = new List<QuestGuidePart>
            {
                Part(ids[0], At(Fx.OutCell(Fx.Shoushi), 11)),
                Part(ids[1], At(Fx.OutCell(Fx.Holtburg), 21)),
                Part(ids[2], At(Fx.OutCell(Fx.Shoushi), 31)),
                Part(ids[3], At(Fx.OutCell(Fx.Holtburg), 41)),
            };
            var conditions = new List<QuestCondition> { Stamp("Page1"), Stamp("Page2"), Stamp("Page3"), Stamp("Page4") };

            if (placeless)
            {
                parts.Add(Part("nowhere"));
                conditions.Add(Stamp("Page5"));
            }

            return Guide("P", new[]
            {
                Step("first", Stamp("Start")),
                new QuestGuideStep("pages", "Step pages", All(conditions.ToArray()), null, null, Array.Empty<QuestLocation>(), false, Parts: parts),
                Step("turnin", Stamp("TurnIn")),
            });
        }

        // ------------------------------------------------------------------ the feed

        private sealed class Session
        {
            public readonly List<string> Said = new();
            public readonly FeedRig Rig;

            public Session(QuestGuide guide = null, uint version = QuestTrackerWire.V10, bool started = true)
            {
                Rig = new FeedRig(say: Said.Add) { Catalog = QuestGuideCatalog.FromGuides(new[] { guide ?? PartsGuide() }), Primary = "v1|P" };

                if (started)
                    Rig.Facts.Stamp("Start");

                Rig.Feed.SetClientVersion(version);
                Rig.Tick();
            }

            public byte[] Last => Rig.Sent.Last(b => b[4] == (byte)QuestTrackerKind.Tracker);

            public int Trackers => Rig.Sent.Count(b => b[4] == (byte)QuestTrackerKind.Tracker);

            public float PinX => Decoded.Parse(Last).PinX;

            /// <summary>Sends op ChoosePart and runs the next flush, the one that answers it.</summary>
            public void Choose(int step, int part, string questId = "P") => Send((ushort)(step | ((part + 1) << 8)), questId);

            public void Send(ushort page, string questId = "P")
            {
                var before = Trackers;
                Rig.Feed.HandleRequest(new QuestTrackerRequest(QuestTrackerOp.ChoosePart, page, questId));
                Rig.Tick();
                Assert.AreEqual(before + 1, Trackers, "exactly one Tracker update answers");
            }

            public void Change(string stamp)
            {
                Rig.Facts.Stamp(stamp);
                Assert.IsTrue(Rig.Feed.OnQuestChanged(stamp));
                Rig.Tick(QuestTrackerFeed.CoalesceMs);
            }

            public (byte Current, byte Flags, uint Mask, List<QuestStepState> States) Block() => ReadBlock(Last);
        }

        /// <summary>The v10 sub-steps block: currentSub, flags, placeMask and the states, read independently of the encoder.</summary>
        private static (byte Current, byte Flags, uint Mask, List<QuestStepState> States) ReadBlock(byte[] b)
        {
            var p = 12;
            int U16() => BitConverter.ToUInt16(b, p);
            void Skip() => p += 2 + U16();

            var steps = BitConverter.ToUInt16(b, 6);
            Skip(); // the quest block

            for (var i = 0; i < steps; i++)
                Skip();

            Skip(); // the pin
            var end = p + 2 + U16();
            p += 2;

            var current = b[p + 1];
            var count = b[p + 2];
            var flags = b[p + 3];
            p += 4;
            Skip(); // inner id
            Skip(); // inner title
            var states = new List<QuestStepState>();

            for (var i = 0; i < count; i++)
            {
                states.Add((QuestStepState)b[p + 2]);
                Skip();
            }

            Assert.AreEqual(end, p + 4, "the mask ends the block");
            Assert.AreEqual(b.Length, end);
            return (current, flags, BitConverter.ToUInt32(b, p), states);
        }

        [TestMethod]
        public void ChoosingTheLastPart_MovesThePinTheWireNavAndQuestNext_InTheAnsweringUpdate()
        {
            var s = new Session();
            Assert.AreEqual(11f, s.PinX, "control: the first open part before any choice");
            Assert.AreEqual(1, s.Block().Flags, "AnyOrder");

            s.Choose(1, 3);

            Assert.AreEqual(41f, s.PinX, "the update that answers already carries the chosen part's pin");
            var block = s.Block();
            Assert.AreEqual(3, block.Current);
            CollectionAssert.AreEqual(new[] { QuestStepState.Todo, QuestStepState.Todo, QuestStepState.Todo, QuestStepState.Current }, block.States);
            Assert.AreEqual(0, s.Said.Count, "nothing in chat");

            var guide = s.Rig.Catalog.Get("P");
            var nav = NavTargets.ForQuest(guide, false, s.Rig.Facts, Fx.Pos(Fx.OutCell(Fx.Holtburg)), new QuestPinPlanner(new QuestPinResolver(() => null), Fx.IsDungeon), s.Rig.Catalog);
            Assert.AreEqual(41f, nav.Target.Position.PositionX);

            var lines = QuestTrackerCommandService.NextLines(new QuestTrackerCommandEnvironment
            {
                Facts = s.Rig.Facts,
                ReadPrimary = () => "v1|P",
                WritePrimary = _ => { },
                Say = _ => { },
                Enabled = () => true,
                Catalog = () => s.Rig.Catalog,
                NowUnix = () => (uint)s.Rig.Facts.NowUnix,
            });
            CollectionAssert.IsSubsetOf(new[] { "    [ ] 2a Part mine", "    [>] 2d Part tower" }, lines);
        }

        [TestMethod]
        public void FinishingAnotherPart_KeepsTheChoice_AndFinishingTheChosenOne_FallsBackToTheFirstOpenOne()
        {
            var s = new Session();
            s.Choose(1, 2);
            Assert.AreEqual(31f, s.PinX);

            s.Change("Page1");
            Assert.AreEqual(31f, s.PinX, "another part done: the choice stands");
            Assert.AreEqual(2, s.Block().Current);

            s.Change("Page3");
            Assert.AreEqual(21f, s.PinX, "the chosen part done: the first open one");
            Assert.AreEqual(1, s.Block().Current);
        }

        [DataTestMethod]
        [DataRow(0x0301, "Other", DisplayName = "wrong guide")]
        [DataRow(0x0301, "", DisplayName = "no guide")]
        [DataRow(0x0300, "P", DisplayName = "the step before")]
        [DataRow(0x0302, "P", DisplayName = "the step after")]
        [DataRow(0x03FF, "P", DisplayName = "step index past the end")]
        [DataRow(0x0201, "P", DisplayName = "done part")]
        [DataRow(0x0501, "P", DisplayName = "part index past the end")]
        [DataRow(0xFF01, "P", DisplayName = "part index far past the end")]
        [DataRow(0x0001, "P", DisplayName = "plain page")]
        [DataRow(0xFFFF, "P", DisplayName = "all bits")]
        public void ARefusal_ChangesNothing_AndIsStillAnswered(int page, string questId)
        {
            var s = new Session();
            s.Change("Page2"); // part index 1 is done
            s.Choose(1, 2);
            var held = s.Rig.Facts.Choice;
            Assert.IsNotNull(held, "control: a good choice is kept");

            s.Send((ushort)page, questId);

            Assert.AreEqual(held, s.Rig.Facts.Choice, "the earlier choice stands");
            Assert.AreEqual(31f, s.PinX);
            Assert.AreEqual(0, s.Said.Count, "nothing in chat");
        }

        [DataTestMethod]
        [DataRow(3u)]
        [DataRow(6u)]
        [DataRow(9u)]
        public void BelowVersion10_TheOpIsUnknown_AndAnsweredWithTheTracker(uint version)
        {
            var s = new Session(version: version);

            s.Choose(1, 3);

            Assert.IsNull(s.Rig.Facts.Choice);
            Assert.AreEqual(11f, s.PinX);
            Assert.AreEqual(0, s.Said.Count);
        }

        [TestMethod]
        public void WhenTheCurrentStepHasNoParts_TheChoiceIsRefused()
        {
            var s = new Session(started: false);

            s.Choose(0, 0);
            s.Choose(1, 3);

            Assert.IsNull(s.Rig.Facts.Choice);
        }

        [TestMethod]
        public void AStoredChoice_ForAPartAReloadRemoved_DoesNothing()
        {
            var s = new Session();
            s.Choose(1, 3);

            s.Rig.Catalog = QuestGuideCatalog.FromGuides(new[] { PartsGuide(ids: new[] { "a", "b", "c", "d" }) });
            s.Rig.Feed.Resync();
            s.Rig.Tick();

            Assert.AreEqual(11f, s.PinX);
            Assert.AreEqual(0, s.Block().Current);

            s.Rig.Catalog = QuestGuideCatalog.FromGuides(new[] { Guide("P", new[] { Step("first", Stamp("Start")), Step("pages", Stamp("Page1")) }) });
            s.Rig.Feed.Resync();
            s.Rig.Tick();

            Assert.AreEqual(1, Decoded.Parse(s.Last).Current, "the step without parts is simply current");
        }

        [TestMethod]
        public void PlaceMask_LeavesOutADonePartAndAPartWithNoPlace()
        {
            var s = new Session(PartsGuide(placeless: true));
            Assert.AreEqual(0b01111u, s.Block().Mask, "the fifth part has no place");

            s.Change("Page2");
            Assert.AreEqual(0b01101u, s.Block().Mask);

            s.Choose(1, 4);
            Assert.AreEqual(4, s.Block().Current, "a part with no place can still be chosen");
            Assert.IsFalse(Decoded.Parse(s.Last).HasPin);
        }

        [TestMethod]
        public void AWrappedStep_HasFlagsZeroAndAMask_AndCannotBeChosenFrom()
        {
            var inner = Guide("Inner", new[] { Step("a", Stamp("A"), pin: At(Fx.OutCell(Fx.Shoushi), 11)), Step("b", Stamp("B")) });
            var wrapper = Guide("P", new[]
            {
                new QuestGuideStep("item", "Step item", Item(555), null, At(Fx.OutCell(Fx.Holtburg), 7), Array.Empty<QuestLocation>(), false, Guide: new QuestGuideInnerRef("Inner", "b")),
            });
            var s = new Session { };
            s.Rig.Catalog = QuestGuideCatalog.FromGuides(new[] { wrapper, inner });
            s.Rig.Feed.Resync();
            s.Rig.Tick();

            var block = s.Block();
            Assert.AreEqual(0, block.Flags);
            Assert.AreEqual(0b01u, block.Mask, "only the sub-step with a pin");

            s.Choose(0, 1);
            Assert.IsNull(s.Rig.Facts.Choice);
            Assert.AreEqual(0, s.Block().Current);
        }

        // ------------------------------------------------------------------ the production wiring, on a bare player

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "ephemeralPositions")]
        private static extern ref Dictionary<PositionType, ACE.Entity.Position> EphemeralPositions(WorldObject wo);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "positionCache")]
        private static extern ref Dictionary<PositionType, ACE.Entity.Position> PositionCache(WorldObject wo);

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "WriteQuestTrackerPrimary")]
        private static extern void WritePrimary(Player player, string value);

        /// <summary>The raw body of a ChoosePart request, as the client builds it.</summary>
        private static byte[] Raw(int step, int part, string questId)
        {
            var id = Encoding.UTF8.GetBytes(questId);
            var page = step | ((part + 1) << 8);
            return new byte[] { 1, 0, 0, 0, 12, 0, (byte)page, (byte)(page >> 8), (byte)id.Length, 0 }.Concat(id).ToArray();
        }

        private static void Request(Player p, byte[] body)
        {
            Assert.IsTrue(QuestTrackerWire.TryParseRequest(body, out var req), "the handler's parse");
            p.OnQuestTrackerRequest(req);
        }

        private static float NavX(Player p, QuestGuideCatalog cat)
        {
            var facts = new PlayerQuestStatusFacts(p, WorldQuestStatusQuestCache.Instance);
            var planner = new QuestPinPlanner(new QuestPinResolver(() => null), Fx.IsDungeon);
            var nav = NavTargets.ForQuest(cat.Get("P"), false, facts, Fx.Pos(Fx.OutCell(Fx.Holtburg)), planner, cat);
            Assert.AreEqual(NavLookupState.Found, nav.State);
            return nav.Target.Position.PositionX;
        }

        private static void WithPlayer(Action<Player, QuestGuideCatalog> body)
        {
            var prior = QuestGuideCatalog.Current;
            var cat = QuestGuideCatalog.FromGuides(new[] { PartsGuide(), Guide("Other", new[] { Step("a", Stamp("OtherA")) }) });
            var names = cat.Guides.SelectMany(g => g.LatchStamps.Concat(g.ReferencedStamps).Concat(cat.WrapsOf(g).SelectMany(w => w.Bound.LatchStamps))).Distinct().ToList();

            try
            {
                foreach (var name in names)
                    ACE.Database.DatabaseManager.World.AddCachedQuest(new ACE.Database.Models.World.Quest { Name = name, MaxSolves = -1, MinDelta = 0 });

                PropertyManager.ModifyBool("quest_tracker_enabled", true);
                QuestGuideCatalog.SetCurrent(cat);

                var p = QuestStatusPlayerKit.BarePlayer();
                EphemeralPositions(p) = new Dictionary<PositionType, ACE.Entity.Position>();
                PositionCache(p) = new Dictionary<PositionType, ACE.Entity.Position>();
                p.Location = Fx.Pos(Fx.OutCell(Fx.Holtburg));
                p.SetProperty(PropertyString.QuestTrackerPrimary, "v1|P");
                QuestStatusPlayerKit.AddRow(p, "Start", 1, 1_000_000);
                p.OnQuestTrackerSubscribe(QuestTrackerWire.V10);

                body(p, cat);
            }
            finally
            {
                QuestGuideCatalog.SetCurrent(prior);
                PropertyManager.ModifyBool("quest_tracker_enabled", true);

                foreach (var name in names)
                    ACE.Database.DatabaseManager.World.ClearCachedQuest(name);
            }
        }

        [TestMethod]
        public void OnAPlayer_TheRawRequest_SetsTheChoiceThatNavReads_AndWritesNothing()
        {
            WithPlayer((p, cat) =>
            {
                Assert.AreEqual(11f, NavX(p, cat));
                var rows = p.QuestManager.GetQuests().Count;

                Request(p, Raw(1, 3, "P"));

                Assert.AreEqual(41f, NavX(p, cat), "/navto quest and the web route on indicator 0 go to the chosen part");
                Assert.AreEqual(rows, p.QuestManager.GetQuests().Count, "no registry row");
                Assert.AreEqual("v1|P", p.GetProperty(PropertyString.QuestTrackerPrimary), "and the primary is untouched");
            });
        }

        [TestMethod]
        public void OnAPlayer_UntrackAndTrackAgain_ForgetsTheChoice()
        {
            WithPlayer((p, cat) =>
            {
                Request(p, Raw(1, 3, "P"));
                Assert.AreEqual(41f, NavX(p, cat), "control");

                p.OnQuestTrackerRequest(new QuestTrackerRequest(QuestTrackerOp.Untrack, 0, ""));
                p.OnQuestTrackerRequest(new QuestTrackerRequest(QuestTrackerOp.Track, 0, "P"));

                Assert.AreEqual("v1|P", p.GetProperty(PropertyString.QuestTrackerPrimary), "control: tracked again");
                Assert.AreEqual(11f, NavX(p, cat), "the first open part again");
            });
        }

        [TestMethod]
        public void OnAPlayer_OnlyARewriteToAnotherValueForgetsTheChoice()
        {
            WithPlayer((p, cat) =>
            {
                Request(p, Raw(1, 3, "P"));

                WritePrimary(p, "v1|P");
                Assert.AreEqual(41f, NavX(p, cat), "the same value keeps it");

                WritePrimary(p, "v1|Other");
                WritePrimary(p, "v1|P");
                Assert.AreEqual(11f, NavX(p, cat));
            });
        }
    }
}
