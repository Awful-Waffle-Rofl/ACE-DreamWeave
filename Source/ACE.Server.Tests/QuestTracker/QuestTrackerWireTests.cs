using System;
using System.Collections.Generic;
using System.Text;

using ACE.Server.Network.GameMessages;
using ACE.Server.QuestTracker;
using ACE.Server.Tests.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestTracker
{
    [TestClass]
    public class QuestTrackerWireTests
    {
        private const char Euro = (char)0x20AC;

        internal const uint Now = 1795000000;

        internal const string GoldenTrackerCounterNpcBeamHex =
            "0100000000000200c086fd6a5a0011010000000000000f00547261696e696e6741636164656d791000547261696e696e672041636164656d79250068747470733a2f2f77696b692e6578616d706c652f547261696e696e675f41636164656d79060046616e646f6d1700010103000a000f004b696c6c20313020647275646765731d0000080f790000150052657475726e20746f207468652047726565746572270001002200b4a90000a9420080cc420000a04100000f0041636164656d7920477265657465720000";

        internal const string GoldenTrackerUnreachableHex =
            "0100000000000200c086fd6a2200010200000000000009004d6974655f4d617a6509004d697465204d617a6500000000120001060e0046696e6420746865206c657665720400030200002a0003050501ab0100004041000060c00000c040010009004d697465204d617a6509004d697465204d617a65";

        internal const string GoldenTrackerEmptyHex = "0100000000000000c086fd6a10000000ff000000000000000000000000000000";

        internal const string GoldenLogHex =
            "0100000001000200c086fd6a000002002d00230101000f00000000000f00547261696e696e6741636164656d791000547261696e696e672041636164656d7920000c0228003c00d094fd6a09004d6974655f4d617a6509004d697465204d617a65";

        internal const string GoldenTrackerManualFinishHex =
            "0100000000000100c086fd6a430041020000000000000a0057616c6b5f41626f75740a0057616c6b2041626f75741f0068747470733a2f2f77696b692e6578616d706c652f57616c6b5f41626f7574000015000104110057616c6b20746865206f6c6420726f61640000";
        internal const string GoldenTrackerManualFinishedHex =
            "0100000000000100c086fd6a43000502ff00000000000a0057616c6b5f41626f75740a0057616c6b2041626f75741f0068747470733a2f2f77696b692e6578616d706c652f57616c6b5f41626f7574000015000204110057616c6b20746865206f6c6420726f61640000";
        internal const string GoldenRequestDoneHex = "01000000050000000000";

        internal const string GoldenDisabledHex = "0100000002000000c086fd6a";

        internal const string GoldenTrackerIndoorMarkerHex =
            "0100000000000200c086fd6a490001010100000000000c00486976655f436c65616e75700c004869766520436c65616e7570210068747470733a2f2f77696b692e6578616d706c652f486976655f436c65616e75700000120002000e00456e7465722074686520686976651c000108937200001400537065616b20746f2074686520466f72656d616e1f0002000501ab0100004841000060c00000c04000000700466f72656d616e0000";
        internal const string GoldenTrackerRouteWaypointGatedHex =
            "0100000000000100c086fd6a490001010000000000000c00486976655f436c65616e75700c004869766520436c65616e7570210068747470733a2f2f77696b692e6578616d706c652f486976655f436c65616e75700000120001000e005265616368207468652068697665320001032200b4a90000a9420080cc420000a04100001200506f7274616c20746f20486f6c74627572670800486f6c7462757267";
        internal const string GoldenTrackerUnreachableLabelHex =
            "0100000000000100c086fd6a2200010200000000000009004d6974655f4d617a6509004d697465204d617a6500000000120001000e0046696e6420746865206c65766572320003000501ab0100004041000060c00000c04000001a00557365206120706f7274616c2067656d206f7220726563616c6c0000";
        internal const string GoldenTrackerCompleteCooldownHex =
            "0100000000000200c086fd6a49000f01ff00d094fd6a0c00486976655f436c65616e75700c004869766520436c65616e7570210068747470733a2f2f77696b692e6578616d706c652f486976655f436c65616e75700000120002000e00456e7465722074686520686976651c000208937200001400537065616b20746f2074686520466f72656d616e0000";
        internal const string GoldenTrackerGuideMissingHex =
            "0100000000000000c086fd6a40002100ff000000000009004f6c645f517565737409004f6c642051756573741e0068747470733a2f2f77696b692e6578616d706c652f4f6c645f517565737400000000";
        internal const string GoldenLogPage2Of5Hex =
            "0100000001000200c086fd6a020005002600300114000000000000000c00486976655f436c65616e75700c004869766520436c65616e757020000e0300000000d094fd6a09004f6c645f517565737409004f6c64205175657374";

        private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

        internal static QuestTrackerView CounterNpcBeam() => new QuestTrackerView(
            QuestBlockFlags.HasQuest | QuestBlockFlags.Attributed, QuestTier.A, 0, 0,
            "TrainingAcademy", "Training Academy", "https://wiki.example/Training_Academy", "Fandom",
            new[]
            {
                new QuestTrackerStepView(QuestStepState.Current, QuestStepFlags.Counter, 3, 10, 0, "Kill 10 drudges"),
                new QuestTrackerStepView(QuestStepState.Todo, QuestStepFlags.Npc, 0, 0, 30991, "Return to the Greeter"),
            },
            new QuestTrackerPinView(QuestPinMode.Beam, 0, 0xA9B40022, 84.5f, 102.25f, 20.0f, 0, "Academy Greeter", ""));

        internal static QuestTrackerView Unreachable() => new QuestTrackerView(
            QuestBlockFlags.HasQuest, QuestTier.B, 0, 0, "Mite_Maze", "Mite Maze", "", "",
            new[]
            {
                new QuestTrackerStepView(QuestStepState.Current, QuestStepFlags.Optional | QuestStepFlags.Manual, 0, 0, 0, "Find the lever"),
                new QuestTrackerStepView(QuestStepState.Hidden, QuestStepFlags.Counter | QuestStepFlags.Npc | QuestStepFlags.Optional, 7, 9, 4242, "text that must not be sent"),
            },
            new QuestTrackerPinView(QuestPinMode.Unreachable, QuestPinFlags.Gated | QuestPinFlags.OtherRealm, 0x01AB0105, 12.0f, -3.5f, 6.0f, 1, "Mite Maze", "Mite Maze"));

        private static QuestTrackerStepView Step(QuestStepState state, QuestStepFlags flags, uint npc, string text) => new(state, flags, 0, 0, npc, text);

        /// <summary>An IndoorMarker pin: the target is inside a dungeon the player already stands in.</summary>
        internal static QuestTrackerView IndoorMarker() => new QuestTrackerView(
            QuestBlockFlags.HasQuest, QuestTier.A, 1, 0, "Hive_Cleanup", "Hive Cleanup", "https://wiki.example/Hive_Cleanup", "",
            new[]
            {
                Step(QuestStepState.Done, 0, 0, "Enter the hive"),
                Step(QuestStepState.Current, QuestStepFlags.Npc, 29331, "Speak to the Foreman"),
            },
            new QuestTrackerPinView(QuestPinMode.IndoorMarker, 0, 0x01AB0105, 12.5f, -3.5f, 6.0f, 0, "Foreman", ""));

        /// <summary>A Beam pin to the next portal on a route (RouteWaypoint) behind a gate (Gated).</summary>
        internal static QuestTrackerView RouteWaypointGated() => new QuestTrackerView(
            QuestBlockFlags.HasQuest, QuestTier.A, 0, 0, "Hive_Cleanup", "Hive Cleanup", "https://wiki.example/Hive_Cleanup", "",
            new[] { Step(QuestStepState.Current, 0, 0, "Reach the hive") },
            new QuestTrackerPinView(QuestPinMode.Beam, QuestPinFlags.Gated | QuestPinFlags.RouteWaypoint, 0xA9B40022, 84.5f, 102.25f, 20.0f, 0, "Portal to Holtburg", "Holtburg"));

        /// <summary>An Unreachable pin with the reason as its label and no flags, no place.</summary>
        internal static QuestTrackerView UnreachableWithLabel() => new QuestTrackerView(
            QuestBlockFlags.HasQuest, QuestTier.B, 0, 0, "Mite_Maze", "Mite Maze", "", "",
            new[] { Step(QuestStepState.Current, 0, 0, "Find the lever") },
            new QuestTrackerPinView(QuestPinMode.Unreachable, 0, 0x01AB0105, 12.0f, -3.5f, 6.0f, 0, "Use a portal gem or recall", ""));

        /// <summary>Complete, on cooldown until availableAtUnix, exclusive; every step done, no current step, no pin.</summary>
        internal static QuestTrackerView CompleteCooldown() => new QuestTrackerView(
            QuestBlockFlags.HasQuest | QuestBlockFlags.Exclusive | QuestBlockFlags.Complete | QuestBlockFlags.Cooldown, QuestTier.A, QuestTrackerView.NoCurrentStep, 1795003600,
            "Hive_Cleanup", "Hive Cleanup", "https://wiki.example/Hive_Cleanup", "",
            new[]
            {
                Step(QuestStepState.Done, 0, 0, "Enter the hive"),
                Step(QuestStepState.Done, QuestStepFlags.Npc, 29331, "Speak to the Foreman"),
            },
            null);

        /// <summary>A manual-finish guide, not complete: ManualFinish set, one Current manual step, no pin.</summary>
        internal static QuestTrackerView ManualFinish() => new QuestTrackerView(
            QuestBlockFlags.HasQuest | QuestBlockFlags.ManualFinish, QuestTier.B, 0, 0,
            "Walk_About", "Walk About", "https://wiki.example/Walk_About", "",
            new[] { Step(QuestStepState.Current, QuestStepFlags.Manual, 0, "Walk the old road") },
            null);

        /// <summary>The same guide after the player finishes it: Complete set, ManualFinish cleared, the step Done.</summary>
        internal static QuestTrackerView ManualFinished() => new QuestTrackerView(
            QuestBlockFlags.HasQuest | QuestBlockFlags.Complete, QuestTier.B, QuestTrackerView.NoCurrentStep, 0,
            "Walk_About", "Walk About", "https://wiki.example/Walk_About", "",
            new[] { Step(QuestStepState.Done, QuestStepFlags.Manual, 0, "Walk the old road") },
            null);

        /// <summary>The tracked guide is gone: GuideMissing, no tier, id and title kept, no steps, no pin.</summary>
        internal static QuestTrackerView GuideMissing() => new QuestTrackerView(
            QuestBlockFlags.HasQuest | QuestBlockFlags.GuideMissing, QuestTier.None, QuestTrackerView.NoCurrentStep, 0,
            "Old_Quest", "Old Quest", "https://wiki.example/Old_Quest", "", System.Array.Empty<QuestTrackerStepView>(), null);

        internal static QuestLogPageView LogPage2Of5() => new QuestLogPageView(2, 5, new[]
        {
            new QuestLogEntryView(QuestLogFlags.Exclusive | QuestLogFlags.Eligible, QuestTier.A, 20, 0, 0, "Hive_Cleanup", "Hive Cleanup"),
            new QuestLogEntryView(QuestLogFlags.Complete | QuestLogFlags.Cooldown | QuestLogFlags.Started, QuestTier.C, 0, 0, 1795003600, "Old_Quest", "Old Quest"),
        });

        internal static QuestLogPageView LogPage() => new QuestLogPageView(0, 2, new[]
        {
            new QuestLogEntryView(QuestLogFlags.Primary | QuestLogFlags.Started | QuestLogFlags.Eligible, QuestTier.A, 1, 15, 0, "TrainingAcademy", "Training Academy"),
            new QuestLogEntryView(QuestLogFlags.Complete | QuestLogFlags.Cooldown, QuestTier.B, 40, 60, 1795003600, "Mite_Maze", "Mite Maze"),
        });

        [TestMethod]
        public void Tracker_CounterNpcAndBeam_MatchesTheGoldenHex()
            => Assert.AreEqual(GoldenTrackerCounterNpcBeamHex, Hex(QuestTrackerWire.EncodeTracker(Now, CounterNpcBeam())));

        [TestMethod]
        public void Tracker_UnreachablePin_MatchesTheGoldenHex()
            => Assert.AreEqual(GoldenTrackerUnreachableHex, Hex(QuestTrackerWire.EncodeTracker(Now, Unreachable())));

        [TestMethod]
        public void Tracker_IndoorMarker_MatchesTheGoldenHex()
            => Assert.AreEqual(GoldenTrackerIndoorMarkerHex, Hex(QuestTrackerWire.EncodeTracker(Now, IndoorMarker())));

        [TestMethod]
        public void Tracker_RouteWaypointGated_MatchesTheGoldenHex()
            => Assert.AreEqual(GoldenTrackerRouteWaypointGatedHex, Hex(QuestTrackerWire.EncodeTracker(Now, RouteWaypointGated())));

        [TestMethod]
        public void Tracker_UnreachableWithLabel_MatchesTheGoldenHex()
            => Assert.AreEqual(GoldenTrackerUnreachableLabelHex, Hex(QuestTrackerWire.EncodeTracker(Now, UnreachableWithLabel())));

        [TestMethod]
        public void Tracker_CompleteCooldown_MatchesTheGoldenHex()
            => Assert.AreEqual(GoldenTrackerCompleteCooldownHex, Hex(QuestTrackerWire.EncodeTracker(Now, CompleteCooldown())));

        [TestMethod]
        public void Tracker_ManualFinish_MatchesTheGoldenHex()
        {
            Assert.AreEqual(GoldenTrackerManualFinishHex, Hex(QuestTrackerWire.EncodeTracker(Now, ManualFinish())));
            Assert.AreEqual(GoldenTrackerManualFinishedHex, Hex(QuestTrackerWire.EncodeTracker(Now, ManualFinished())));
        }

        [TestMethod]
        public void Request_Done_MatchesTheGoldenHex_AndParses()
        {
            var b = BuildRequest(1, (byte)QuestTrackerOp.Done, 0, "");
            Assert.AreEqual(GoldenRequestDoneHex, Hex(b));
            Assert.AreEqual(5, (byte)QuestTrackerOp.Done);
            Assert.IsTrue(QuestTrackerWire.TryParseRequest(b, out var r));
            Assert.AreEqual(QuestTrackerOp.Done, r.Op);
        }

        [TestMethod]
        public void Tracker_GuideMissing_MatchesTheGoldenHex()
            => Assert.AreEqual(GoldenTrackerGuideMissingHex, Hex(QuestTrackerWire.EncodeTracker(Now, GuideMissing())));

        [TestMethod]
        public void Log_Page2Of5_MatchesTheGoldenHex()
            => Assert.AreEqual(GoldenLogPage2Of5Hex, Hex(QuestTrackerWire.EncodeLog(Now, LogPage2Of5())));

        [TestMethod]
        public void Tracker_Empty_MatchesTheGoldenHex()
        {
            Assert.AreEqual(GoldenTrackerEmptyHex, Hex(QuestTrackerWire.EncodeTracker(Now, QuestTrackerView.Empty)));
            Assert.AreEqual(GoldenTrackerEmptyHex, Hex(QuestTrackerWire.EncodeTracker(Now, null)));
        }

        [TestMethod]
        public void Log_MatchesTheGoldenHex()
            => Assert.AreEqual(GoldenLogHex, Hex(QuestTrackerWire.EncodeLog(Now, LogPage())));

        [TestMethod]
        public void Disabled_MatchesTheGoldenHex()
            => Assert.AreEqual(GoldenDisabledHex, Hex(QuestTrackerWire.EncodeDisabled(Now)));

        [TestMethod]
        public void EmptyLog_IsPage0Pages0()
        {
            var b = QuestTrackerWire.EncodeLog(Now, QuestLogPageView.Empty);
            Assert.AreEqual(16, b.Length);
            Assert.AreEqual((byte)1, b[4]);
            Assert.AreEqual((ushort)0, BitConverter.ToUInt16(b, 6));
            Assert.AreEqual((ushort)0, BitConverter.ToUInt16(b, 12));
            Assert.AreEqual((ushort)0, BitConverter.ToUInt16(b, 14));
        }

        [TestMethod]
        public void EveryBlockAndEntryLength_CoversExactlyItsBytes()
        {
            var b = QuestTrackerWire.EncodeTracker(Now, CounterNpcBeam());
            var p = QuestTrackerWire.HeaderLength;

            for (var i = 0; i < 1 + 2 + 1; i++)
            {
                var len = BitConverter.ToUInt16(b, p);
                p += 2 + len;
            }

            Assert.AreEqual(b.Length, p, "quest block + 2 steps + pin block walk to the end");
        }

        [TestMethod]
        public void HiddenStep_SendsNoText()
        {
            var b = QuestTrackerWire.EncodeTracker(Now, Unreachable());
            StringAssert.DoesNotMatch(Encoding.UTF8.GetString(b), new System.Text.RegularExpressions.Regex("must not be sent"));
        }

        [TestMethod]
        public void HiddenStep_DropsCounterAndNpcFlagsAndFields()
        {
            var view = QuestTrackerView.Empty with
            {
                Steps = new[] { new QuestTrackerStepView(QuestStepState.Hidden, QuestStepFlags.Counter | QuestStepFlags.Npc | QuestStepFlags.Manual, 7, 9, 4242, "secret") },
            };
            var b = QuestTrackerWire.EncodeTracker(Now, view);
            var p = QuestTrackerWire.HeaderLength + 2 + BitConverter.ToUInt16(b, QuestTrackerWire.HeaderLength);

            Assert.AreEqual((ushort)4, BitConverter.ToUInt16(b, p), "state, flags, empty text");
            Assert.AreEqual((byte)QuestStepState.Hidden, b[p + 2]);
            Assert.AreEqual((byte)QuestStepFlags.Manual, b[p + 3]);
            Assert.AreEqual((ushort)0, BitConverter.ToUInt16(b, p + 4));
        }

        [TestMethod]
        public void UndefinedTierOrFlagBits_AreRejected()
        {
            Assert.ThrowsExactly<ArgumentException>(() => QuestTrackerWire.EncodeTracker(Now, QuestTrackerView.Empty with { Tier = (QuestTier)4 }));
            Assert.ThrowsExactly<ArgumentException>(() => QuestTrackerWire.EncodeTracker(Now, QuestTrackerView.Empty with { Flags = (QuestBlockFlags)0x80 }));
            Assert.ThrowsExactly<ArgumentException>(() => QuestTrackerWire.EncodeTracker(Now, QuestTrackerView.Empty with { Pin = new QuestTrackerPinView(QuestPinMode.Beam, (QuestPinFlags)8, 0, 0, 0, 0, 0, "", "") }));
            Assert.ThrowsExactly<ArgumentException>(() => QuestTrackerWire.EncodeLog(Now, new QuestLogPageView(0, 1, new[] { new QuestLogEntryView(0, (QuestTier)4, 0, 0, 0, "", "") })));
            Assert.ThrowsExactly<ArgumentException>(() => QuestTrackerWire.EncodeLog(Now, new QuestLogPageView(0, 1, new[] { new QuestLogEntryView((QuestLogFlags)0x40, QuestTier.A, 0, 0, 0, "", "") })));

            // The largest defined values still encode.
            QuestTrackerWire.EncodeTracker(Now, QuestTrackerView.Empty with { Tier = QuestTier.C, Flags = (QuestBlockFlags)0x7F });
            QuestTrackerWire.EncodeTracker(Now, QuestTrackerView.Empty with { Steps = new[] { new QuestTrackerStepView(QuestStepState.Todo, (QuestStepFlags)0xFF, 0, 0, 0, "") } });
        }

        [TestMethod]
        public void Strings_AreCutAtTheirCaps()
        {
            var big = new string('a', 500);
            var view = new QuestTrackerView(QuestBlockFlags.HasQuest, QuestTier.A, 0, 0, big, big, big, big,
                new[] { new QuestTrackerStepView(QuestStepState.Todo, 0, 0, 0, 0, big) },
                new QuestTrackerPinView(QuestPinMode.Beam, 0, 1, 0, 0, 0, 0, big, big));
            var b = QuestTrackerWire.EncodeTracker(Now, view);

            var p = QuestTrackerWire.HeaderLength + 2 + 8;
            foreach (var cap in new[] { 48, 64, 200, 96 })
            {
                Assert.AreEqual((ushort)cap, BitConverter.ToUInt16(b, p));
                p += 2 + cap;
            }

            p += 2 + 2; // step length, state+flags
            Assert.AreEqual((ushort)160, BitConverter.ToUInt16(b, p));
            p += 2 + 160;

            p += 2 + 20; // pin length, fixed part
            Assert.AreEqual((ushort)64, BitConverter.ToUInt16(b, p));
            p += 2 + 64;
            Assert.AreEqual((ushort)48, BitConverter.ToUInt16(b, p));
        }

        [TestMethod]
        public void Title_TruncatesOnACharBoundary()
        {
            // 22 euro signs = 66 bytes: the cut at 64 lands inside a character, so it backs off to 63.
            var title = new string(Euro, 22);
            var view = QuestTrackerView.Empty with { Title = title };
            var b = QuestTrackerWire.EncodeTracker(Now, view);

            var p = QuestTrackerWire.HeaderLength + 2 + 8 + 2; // after the empty questId
            Assert.AreEqual((ushort)63, BitConverter.ToUInt16(b, p));
            Assert.AreEqual(title.Substring(0, 21), Encoding.UTF8.GetString(b, p + 2, 63));
        }

        [TestMethod]
        public void LogTitle_TruncatesOnACharBoundary()
        {
            var title = new string(Euro, 22);
            var b = QuestTrackerWire.EncodeLog(Now, new QuestLogPageView(0, 1, new[] { new QuestLogEntryView(0, QuestTier.A, 0, 0, 0, "", title) }));
            var p = QuestTrackerWire.HeaderLength + 4 + 2 + 10 + 2; // after the log header, entry length, fixed part, empty id
            Assert.AreEqual((ushort)63, BitConverter.ToUInt16(b, p));
        }

        [TestMethod]
        public void TooManySteps_OrLogEntries_OrABadPinMode_IsRejected()
        {
            var steps = new List<QuestTrackerStepView>();
            for (var i = 0; i < 33; i++) steps.Add(new QuestTrackerStepView(QuestStepState.Todo, 0, 0, 0, 0, ""));
            Assert.ThrowsExactly<ArgumentException>(() => QuestTrackerWire.EncodeTracker(Now, QuestTrackerView.Empty with { Steps = steps }));

            steps.RemoveAt(0);
            Assert.AreEqual(32, QuestTrackerWire.EncodeTracker(Now, QuestTrackerView.Empty with { Steps = steps })[6]);

            var entries = new List<QuestLogEntryView>();
            for (var i = 0; i < 257; i++) entries.Add(new QuestLogEntryView(0, QuestTier.A, 0, 0, 0, "", ""));
            Assert.ThrowsExactly<ArgumentException>(() => QuestTrackerWire.EncodeLog(Now, new QuestLogPageView(0, 1, entries)));

            var badPin = new QuestTrackerPinView((QuestPinMode)0, 0, 0, 0, 0, 0, 0, "", "");
            Assert.ThrowsExactly<ArgumentException>(() => QuestTrackerWire.EncodeTracker(Now, QuestTrackerView.Empty with { Pin = badPin }));
        }

        private static byte[] Subscribe(uint version, uint flags)
        {
            var b = new byte[8];
            BitConverter.GetBytes(version).CopyTo(b, 0);
            BitConverter.GetBytes(flags).CopyTo(b, 4);
            return b;
        }

        private static byte[] BuildRequest(uint version, byte op, ushort page, string questId)
        {
            var id = Encoding.UTF8.GetBytes(questId);
            var b = new List<byte>();
            b.AddRange(BitConverter.GetBytes(version));
            b.Add(op);
            b.Add(0);
            b.AddRange(BitConverter.GetBytes(page));
            b.AddRange(BitConverter.GetBytes((ushort)id.Length));
            b.AddRange(id);
            return b.ToArray();
        }

        [TestMethod]
        public void Subscribe_RoundTrips_AndRejectsShortOrVersion0()
        {
            Assert.IsTrue(QuestTrackerWire.TryParseSubscribe(Subscribe(1, 7), out var v, out var f));
            Assert.AreEqual(1u, v);
            Assert.AreEqual(7u, f);

            Assert.IsFalse(QuestTrackerWire.TryParseSubscribe(Subscribe(0, 0), out _, out _));
            Assert.IsFalse(QuestTrackerWire.TryParseSubscribe(Subscribe(1, 0).AsSpan(0, 7), out _, out _));
            Assert.IsFalse(QuestTrackerWire.TryParseSubscribe(ReadOnlySpan<byte>.Empty, out _, out _));
        }

        [TestMethod]
        public void Request_RoundTripsEveryOp()
        {
            foreach (QuestTrackerOp op in Enum.GetValues(typeof(QuestTrackerOp)))
            {
                Assert.IsTrue(QuestTrackerWire.TryParseRequest(BuildRequest(1, (byte)op, 3, "TrainingAcademy"), out var r), op.ToString());
                Assert.AreEqual(op, r.Op);
                Assert.AreEqual((ushort)3, r.Page);
                Assert.AreEqual("TrainingAcademy", r.QuestId);
            }
        }

        [TestMethod]
        public void Request_EmptyQuestId_ParsesAtTheMinimumLength()
        {
            var b = BuildRequest(1, (byte)QuestTrackerOp.Log, 0, "");
            Assert.AreEqual(QuestTrackerWire.RequestMinLength, b.Length);
            Assert.IsTrue(QuestTrackerWire.TryParseRequest(b, out var r));
            Assert.AreEqual("", r.QuestId);
        }

        [TestMethod]
        public void Request_ShortVersionOpOrOverrunningId_IsRejected()
        {
            var ok = BuildRequest(1, 1, 0, "abcdef");
            Assert.IsFalse(QuestTrackerWire.TryParseRequest(ok.AsSpan(0, 9), out _), "under 10 bytes");
            Assert.IsFalse(QuestTrackerWire.TryParseRequest(ok.AsSpan(0, ok.Length - 1), out _), "id runs past the end");
            Assert.IsFalse(QuestTrackerWire.TryParseRequest(BuildRequest(2, 1, 0, ""), out _), "version 2");
            Assert.IsFalse(QuestTrackerWire.TryParseRequest(BuildRequest(0, 1, 0, ""), out _), "version 0");
            Assert.IsFalse(QuestTrackerWire.TryParseRequest(BuildRequest(1, 0, 0, ""), out _), "op 0");
            Assert.IsFalse(QuestTrackerWire.TryParseRequest(BuildRequest(1, 13, 0, ""), out _), "op 13 (op 8 List is v2, ops 9 and 10 are v3, op 11 is v7, op 12 is v10)");
            Assert.IsFalse(QuestTrackerWire.TryParseRequest(ReadOnlySpan<byte>.Empty, out _));
        }

        [TestMethod]
        public void Request_InvalidUtf8Id_IsRejected()
        {
            var b = BuildRequest(1, 1, 0, "ab");
            b[10] = 0xFF;
            Assert.IsFalse(QuestTrackerWire.TryParseRequest(b, out _));
        }

        [TestMethod]
        public void Request_LongIdIsCutAt48OnACharBoundary()
        {
            // 25 euro signs = 75 bytes: the cut at 48 lands on a boundary (16 chars); a 2-byte lead first shifts it.
            var id = "a" + new string(Euro, 25); // 1 + 75 bytes: cut at 48 is inside the 16th euro, so back off to 46
            Assert.IsTrue(QuestTrackerWire.TryParseRequest(BuildRequest(1, 1, 0, id), out var r));
            Assert.AreEqual("a" + new string(Euro, 15), r.QuestId);
            Assert.AreEqual(46, Encoding.UTF8.GetByteCount(r.QuestId));
        }

        [TestMethod]
        public void Opcodes_AreTheDocumentedValues()
        {
            Assert.AreEqual(0x4457000Cu, (uint)GameMessageOpcode.QuestTrackerSubscribe);
            Assert.AreEqual(0x4457000Du, (uint)GameMessageOpcode.QuestTrackerUpdate);
            Assert.AreEqual(0x4457000Eu, (uint)GameMessageOpcode.QuestTrackerRequest);
        }

        [TestMethod]
        public void ContractDoc_CarriesTheGoldenHex()
        {
            var doc = PooledLootSourceText.ReadRaw("Docs/WebClient/quest-tracker-v1.md").Replace("\r\n", "\n");
            var fenced = new HashSet<string>();
            var inFence = false;
            foreach (var raw in doc.Split('\n'))
            {
                var line = raw.Trim();
                if (line.StartsWith("```", StringComparison.Ordinal)) { inFence = !inFence; continue; }
                if (inFence) fenced.Add(line);
            }

            foreach (var (name, hex) in new[]
            {
                ("tracker counter/npc/beam", GoldenTrackerCounterNpcBeamHex),
                ("tracker unreachable", GoldenTrackerUnreachableHex),
                ("tracker empty", GoldenTrackerEmptyHex),
                ("log", GoldenLogHex),
                ("disabled", GoldenDisabledHex),
                ("tracker indoor marker", GoldenTrackerIndoorMarkerHex),
                ("tracker route waypoint gated", GoldenTrackerRouteWaypointGatedHex),
                ("tracker unreachable label", GoldenTrackerUnreachableLabelHex),
                ("tracker complete cooldown", GoldenTrackerCompleteCooldownHex),
                ("tracker guide missing", GoldenTrackerGuideMissingHex),
                ("log page 2 of 5", GoldenLogPage2Of5Hex),
                ("tracker manual finish", GoldenTrackerManualFinishHex),
                ("tracker manual finished", GoldenTrackerManualFinishedHex),
                ("request done", GoldenRequestDoneHex),
            })
                Assert.IsTrue(fenced.Contains(hex), name + " golden is a whole line of a fenced block");
        }
    }
}
