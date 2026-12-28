using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Entity;
using ACE.Server.Managers;
using ACE.Server.QuestTracker;
using ACE.Server.Tests.QuestTracker.Portals;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>
    /// Contract v6 through the feed (Docs/WebClient/quest-tracker-v6.md): a v6 session is sent the sub-steps of a wrapped current step, a v1 to v5 session never is, and the
    /// block follows the one evaluation of the bound guide the pin also uses. Pure fixtures (FeedRig); no PropertyManager key beyond the defaults the feed tests load.
    /// </summary>
    [TestClass]
    public class QuestTrackerFeedV6Tests
    {
        private const string BoundA = "QuestTracker:W/item:a";
        private const string BoundB = "QuestTracker:W/item:b";

        [ClassInitialize]
        public static void ClassInit(TestContext _) => DefaultPropertyManager.LoadDefaultProperties();

        private static AbsoluteLocation At(uint cell, double x = 10, double y = 20, double z = 0) => new(cell, x, y, z, null);

        private static QuestGuide Inner() => Guide("Inner", new[]
        {
            Step("a", EnterDet("dungeon"), pin: new RelativeLocation("dungeon", 0x0021, 1, 2, 3)),
            Step("b", KillDet(1, 100)),
            Step("c", TalkDet(200)),
        }, title: "Inner Sample", sets: new Dictionary<string, IReadOnlyList<ushort>> { ["dungeon"] = new ushort[] { Fx.Shoushi } });

        // Step 0 plain, step 1 wrapped (cut off after the inner step b), step 2 plain.
        private static QuestGuide Wrapper() => Guide("W", new[]
        {
            Step("first", Stamp("WStamp")),
            new QuestGuideStep("item", "Step item", Item(555), null, At(Fx.OutCell(Fx.Shoushi), 7, 8), Array.Empty<QuestLocation>(), false, Guide: new QuestGuideInnerRef("Inner", "b")),
            Step("last", Stamp("WLast")),
        });

        private static FeedRig Rig(uint version, bool atWrapStep = true)
        {
            var rig = new FeedRig { Catalog = QuestGuideCatalog.FromGuides(new[] { Wrapper(), Inner() }), Primary = "v1|W" };

            if (atWrapStep)
                rig.Facts.Stamp("WStamp");

            rig.Feed.SetClientVersion(version);
            rig.Tick();
            return rig;
        }

        private static byte[] LastTracker(FeedRig rig) => rig.Sent.Last(b => b[4] == (byte)QuestTrackerKind.Tracker);

        private static int TrackerCount(FeedRig rig) => rig.Sent.Count(b => b[4] == (byte)QuestTrackerKind.Tracker);

        [TestMethod]
        public void V6Session_WrapStepCurrent_SendsTheSubBlock_ParentIsTheWrapStep()
        {
            var rig = Rig(6);
            var b = LastTracker(rig);
            var sub = QuestTrackerWireV6Tests.ReadSubBlock(b);
            var inner = Inner();

            Assert.AreEqual(6u, BitConverter.ToUInt32(b, 0));
            Assert.AreEqual(1, Decoded.Parse(b).Current, "control: the wrapper's current step is the wrapped one");
            Assert.IsNotNull(sub, "a sub-steps block is sent");
            Assert.AreEqual(1, sub.Parent, "the parent is the wrapped step's index in the header");
            Assert.AreEqual(0, sub.CurrentSub, "sub-step a is the current one");
            Assert.AreEqual("Inner", sub.InnerId, "the real inner id, not the bound id");
            Assert.AreEqual("Inner Sample", sub.InnerTitle);
            CollectionAssert.AreEqual(new[] { inner.Steps[0].Text, inner.Steps[1].Text }, sub.Steps.Select(s => s.Text).ToArray(), "the steps up to the cut-off (b), none after it");
            CollectionAssert.AreEqual(new[] { QuestStepState.Current, QuestStepState.Todo }, sub.Steps.Select(s => s.State).ToArray());
            Assert.AreEqual(3, Decoded.Parse(b).Steps.Count, "the header still lists the wrapper's own three steps");
            Assert.AreEqual("Step item", Decoded.Parse(b).Steps[1].Text);
        }

        [TestMethod]
        public void V6Session_NoWrappedStepCurrent_SendsAZeroLengthBlock()
        {
            var rig = Rig(6, atWrapStep: false);
            var b = LastTracker(rig);

            Assert.AreEqual(0, Decoded.Parse(b).Current, "control: the plain first step is current");
            Assert.IsNull(QuestTrackerWireV6Tests.ReadSubBlock(b));
        }

        [TestMethod]
        public void V6Session_SubStepAdvance_ResendsTheTracker()
        {
            var rig = Rig(6);
            var before = TrackerCount(rig);
            Assert.AreEqual(0, QuestTrackerWireV6Tests.ReadSubBlock(LastTracker(rig)).CurrentSub);

            rig.Facts.Stamp(BoundA);
            Assert.IsTrue(rig.Feed.OnQuestChanged(BoundA), "the feed's stamp hook watches the bound guide's rows");
            rig.Tick(QuestTrackerFeed.CoalesceMs);

            Assert.AreEqual(before + 1, TrackerCount(rig), "the wrapper step is unchanged but the sub-step moved: one more update");
            var sub = QuestTrackerWireV6Tests.ReadSubBlock(LastTracker(rig));
            Assert.AreEqual(1, Decoded.Parse(LastTracker(rig)).Current, "still the wrapper step");
            Assert.AreEqual(1, sub.CurrentSub);
            Assert.AreEqual(QuestStepState.Done, sub.Steps[0].State);
            Assert.AreEqual(QuestStepState.Current, sub.Steps[1].State);

            rig.Tick(QuestTrackerFeed.CoalesceMs);
            Assert.AreEqual(before + 1, TrackerCount(rig), "and only once");
        }

        [TestMethod]
        public void V6Session_AllSubStepsDone_WrapperStepNot_SendsNoCurrentSub()
        {
            var rig = Rig(6);
            rig.Facts.Stamp(BoundA).Stamp(BoundB);
            rig.Feed.OnQuestChanged(BoundB);
            rig.Tick(QuestTrackerFeed.CoalesceMs);

            var b = LastTracker(rig);
            var sub = QuestTrackerWireV6Tests.ReadSubBlock(b);

            Assert.AreEqual(1, Decoded.Parse(b).Current, "control: the wrapper step is still current");
            Assert.AreEqual(0xFF, sub.CurrentSub);
            Assert.IsTrue(sub.Steps.All(s => s.State == QuestStepState.Done));
        }

        [TestMethod]
        public void V5Session_SameState_SendsNoSubBlock_AndTheWrapStepText()
        {
            var v5 = Rig(5);
            var v6 = Rig(6);
            var b5 = LastTracker(v5);
            var b6 = LastTracker(v6);
            var d = Decoded.Parse(b5);

            Assert.AreEqual(5u, BitConverter.ToUInt32(b5, 0));
            Assert.AreEqual("Step item", d.Steps[1].Text, "the wrapped step is one ordinary step with its own text");
            Assert.AreEqual(1, d.Current);

            // Whatever sits after the pin is nothing: the v5 update is the v6 update without its block and with its own header version.
            var sub = QuestTrackerWireV6Tests.ReadSubBlock(b6);
            Assert.IsNotNull(sub, "control: the v6 session of the same state does carry the block");
            var blockLen = b6.Length - b5.Length;
            Assert.IsTrue(blockLen > 2, "the v6 update is longer by the block");
            CollectionAssert.AreEqual(b5.Skip(4).ToArray(), b6.Skip(4).Take(b5.Length - 4).ToArray(), "every byte before the block is the v5 byte, pin included");

            // The pin follows the sub-step for every version (D6).
            Assert.AreEqual(Decoded.Parse(b6).PinCell, d.PinCell);
            Assert.IsTrue(d.HasPin);
        }

        [TestMethod]
        public void V1ToV5Sessions_NeverCarryTheSubBlock()
        {
            foreach (var v in new uint[] { 1, 2, 3, 4, 5 })
            {
                var b = LastTracker(Rig(v));
                Assert.AreEqual(v, BitConverter.ToUInt32(b, 0));
                Assert.IsFalse(Contains(b, System.Text.Encoding.UTF8.GetBytes("Inner Sample")), $"v{v}: the inner title is nowhere in the bytes");
                Assert.AreEqual(3, Decoded.Parse(b).Steps.Count, $"v{v}: the three wrapper steps, the wrapped one as one ordinary step (its pin label may name the sub-step, D6)");
            }
        }

        [TestMethod]
        public void V6Session_ASubBlockTheEncoderRefuses_IsDropped_TheTrackerAndThePinAreStillSent()
        {
            // The evaluator never builds a block the encoder refuses, so the hook hands it one: a current sub-step past the end of the block.
            var rig = new FeedRig { Catalog = QuestGuideCatalog.FromGuides(new[] { Wrapper(), Inner() }), Primary = "v1|W" };
            rig.Facts.Stamp("WStamp");
            rig.Feed.SetClientVersion(6);
            rig.Tick();

            var good = LastTracker(rig);
            Assert.IsNotNull(QuestTrackerWireV6Tests.ReadSubBlock(good), "control: without the hook the block is sent");

            rig = new FeedRig { Catalog = QuestGuideCatalog.FromGuides(new[] { Wrapper(), Inner() }), Primary = "v1|W", SubStepsHook = v => v with { CurrentSub = 200 } };
            rig.Facts.Stamp("WStamp");
            rig.Feed.SetClientVersion(6);
            rig.Tick();

            var b = LastTracker(rig);
            var d = Decoded.Parse(b);

            Assert.AreEqual(6u, BitConverter.ToUInt32(b, 0));
            Assert.AreEqual(3, d.Steps.Count, "the tracker is still sent");
            Assert.AreEqual(1, d.Current);
            Assert.IsTrue(d.HasPin, "the pin is kept");
            Assert.AreEqual(Decoded.Parse(good).PinCell, d.PinCell);
            Assert.AreEqual(Decoded.Parse(good).PinX, d.PinX);
            Assert.IsNull(QuestTrackerWireV6Tests.ReadSubBlock(b), "the refused sub-steps block is dropped: subLen 0 and nothing after it");
            CollectionAssert.AreEqual(good.Take(b.Length - 2).ToArray(), b.Take(b.Length - 2).ToArray(), "everything before the zero length is the good update's bytes");
        }

        [TestMethod]
        public void Subscribe6_Negotiates6_AndALaterLowerSubscribeWins()
        {
            var rig = new FeedRig { Catalog = QuestGuideCatalog.FromGuides(new[] { Wrapper(), Inner() }), Primary = "v1|W" };
            rig.Facts.Stamp("WStamp");

            rig.Feed.SetClientVersion(6);
            Assert.AreEqual(6u, rig.Feed.WireVersion);
            rig.Tick();
            Assert.AreEqual(6u, BitConverter.ToUInt32(LastTracker(rig), 0));

            rig.Feed.SetClientVersion(11);
            Assert.AreEqual(10u, rig.Feed.WireVersion, "clamped");

            rig.Feed.SetClientVersion(5);
            Assert.AreEqual(5u, rig.Feed.WireVersion, "a later, lower Subscribe wins");
            rig.Tick();
            Assert.AreEqual(5u, BitConverter.ToUInt32(LastTracker(rig), 0));
            Assert.IsFalse(Contains(LastTracker(rig), System.Text.Encoding.UTF8.GetBytes("Inner Sample")), "a v6 client that re-subscribes at 5 is sent no block");
        }

        private static bool Contains(byte[] hay, byte[] needle)
        {
            for (var i = 0; i + needle.Length <= hay.Length; i++)
                if (hay.AsSpan(i, needle.Length).SequenceEqual(needle))
                    return true;

            return false;
        }
    }
}
