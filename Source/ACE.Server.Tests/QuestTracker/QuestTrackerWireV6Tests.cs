using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;

using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>
    /// Contract v6 (Docs/WebClient/quest-tracker-v6.md): the sub-steps block after the pin block. The goldens in the doc are exactly what the encoder produces, and a v1 to v5
    /// byte never changes. The v1 to v5 expected bytes are the frozen goldens of the earlier docs, taken from the encoder as it was before v6 existed.
    /// </summary>
    [TestClass]
    public class QuestTrackerWireV6Tests
    {
        private const uint Now = QuestTrackerWireTests.Now;

        /// <summary>The v5 sample tracker (HollyQuest) with header version 6 and a zero-length sub-steps block.</summary>
        internal const string GoldenTrackerNoSubHex = "0600000000000100c086fd6a340081010000000000000a00486f6c6c7951756573741200486f6c6c79204a6f6c6c792048656c7065720000000001000000010200000e0001000a0046696e642053616e746100000000";

        /// <summary>The same update with the sub-steps block of <see cref="SubSteps"/>.</summary>
        internal const string GoldenTrackerWithSubStepsHex = "0600000000000100c086fd6a340081010000000000000a00486f6c6c7951756573741200486f6c6c79204a6f6c6c792048656c7065720000000001000000010200000e0001000a0046696e642053616e746100006600000104000b00496e6e657253616d706c650c00496e6e65722053616d706c65110002000d00466574636820746865206b6579190001010100030011004465666561742074686520677561726473110000000d004f70656e2074686520646f6f72040003020000";

        /// <summary>The sub-steps block alone, as the doc prints it.</summary>
        internal const string GoldenSubBlockHex = "6600000104000b00496e6e657253616d706c650c00496e6e65722053616d706c65110002000d00466574636820746865206b6579190001010100030011004465666561742074686520677561726473110000000d004f70656e2074686520646f6f72040003020000";

        internal const string GoldenRequestMarkSubStepHex = "01000000060002020a005772617053616d706c65";

        private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

        internal static QuestTrackerSubStepsView SubSteps() => new QuestTrackerSubStepsView(0, 1, "InnerSample", "Inner Sample", new[]
        {
            new QuestTrackerStepView(QuestStepState.Done, 0, 0, 0, 0, "Fetch the key"),
            new QuestTrackerStepView(QuestStepState.Current, QuestStepFlags.Counter, 1, 3, 0, "Defeat the guards"),
            new QuestTrackerStepView(QuestStepState.Todo, 0, 0, 0, 0, "Open the door"),
            new QuestTrackerStepView(QuestStepState.Hidden, QuestStepFlags.Optional | QuestStepFlags.Counter | QuestStepFlags.Npc, 1, 2, 12345, "Secret"),
        });

        // ------------------------------------------------------------------ the encoder

        [TestMethod]
        public void Tracker_WithSubSteps_MatchesTheGoldenHex_AndCarriesVersion6()
        {
            var b = QuestTrackerWire.EncodeTracker(Now, QuestTrackerWireV5Tests.SampleTracker() with { SubSteps = SubSteps() }, 6);

            Assert.AreEqual(GoldenTrackerWithSubStepsHex, Hex(b));
            Assert.AreEqual(6u, BinaryPrimitives.ReadUInt32LittleEndian(b));
            Assert.IsTrue(GoldenTrackerWithSubStepsHex.EndsWith(GoldenSubBlockHex, StringComparison.Ordinal), "the doc's block-alone golden is the tail of the update");
            Assert.AreEqual(6, (int)QuestTrackerWire.V6);
        }

        [TestMethod]
        public void Tracker_V6_NoSubSteps_EndsWithAZeroLength()
        {
            var b = QuestTrackerWire.EncodeTracker(Now, QuestTrackerWireV5Tests.SampleTracker(), 6);

            Assert.AreEqual(GoldenTrackerNoSubHex, Hex(b));
            CollectionAssert.AreEqual(new byte[] { 0, 0 }, b.TakeLast(2).ToArray());

            // The v6 update with no block is the v5 update, with the header version raised and the zero length appended.
            var v5 = QuestTrackerWire.EncodeTracker(Now, QuestTrackerWireV5Tests.SampleTracker(), 5);
            CollectionAssert.AreEqual(v5.Skip(4).Concat(new byte[] { 0, 0 }).ToArray(), b.Skip(4).ToArray());
        }

        [TestMethod]
        public void Tracker_V5_NeverCarriesTheSubBlock_WhateverTheViewHolds_AndTheV5GoldensAreUntouched()
        {
            // The same view with a sub-steps block, at v1 to v5, against the frozen tracker golden of each version's doc.
            var sub = SubSteps();

            Assert.AreEqual(QuestTrackerWireTests.GoldenTrackerCounterNpcBeamHex,
                Hex(QuestTrackerWire.EncodeTracker(Now, QuestTrackerWireTests.CounterNpcBeam() with { SubSteps = sub with { ParentStep = 0 } })), "v1 (default version)");
            Assert.AreEqual(QuestTrackerWireTests.GoldenTrackerCounterNpcBeamHex,
                Hex(QuestTrackerWire.EncodeTracker(Now, QuestTrackerWireTests.CounterNpcBeam() with { SubSteps = sub with { ParentStep = 0 } }, 1)), "v1");
            Assert.AreEqual(QuestTrackerWireV2Tests.GoldenV2TrackerNoRewardLinesHex,
                Hex(QuestTrackerWire.EncodeTracker(Now, QuestTrackerWireV2Tests.TrackerNoRewardLines() with { SubSteps = sub with { ParentStep = 0 } }, 2)), "v2");
            Assert.AreEqual(QuestTrackerWireV2Tests.GoldenV2TrackerTwoRewardLinesHex,
                Hex(QuestTrackerWire.EncodeTracker(Now, QuestTrackerWireV2Tests.TrackerTwoRewardLines() with { SubSteps = sub with { ParentStep = 0 } }, 2)), "v2, a second view");

            // v3 and v4 trackers are the v2 bytes with their own header version (no layout change in either version).
            foreach (var v in new uint[] { 3, 4 })
            {
                var expected = Convert.FromHexString(QuestTrackerWireV2Tests.GoldenV2TrackerNoRewardLinesHex);
                BinaryPrimitives.WriteUInt32LittleEndian(expected, v);
                Assert.AreEqual(Hex(expected), Hex(QuestTrackerWire.EncodeTracker(Now, QuestTrackerWireV2Tests.TrackerNoRewardLines() with { SubSteps = sub with { ParentStep = 0 } }, v)), $"v{v}");
            }

            Assert.AreEqual(QuestTrackerWireV5Tests.GoldenTrackerHex, Hex(QuestTrackerWire.EncodeTracker(Now, QuestTrackerWireV5Tests.SampleTracker() with { SubSteps = sub }, 5)), "v5");
            Assert.AreEqual(QuestTrackerWireV5Tests.GoldenTrackerHex, Hex(QuestTrackerWire.EncodeTracker(Now, QuestTrackerWireV5Tests.SampleTracker(), 5)), "v5, no block in the view");

            // A sub-steps block that v6 would refuse is not even looked at below v6.
            var bad = QuestTrackerWireV5Tests.SampleTracker() with { SubSteps = sub with { ParentStep = 9 } };
            Assert.AreEqual(QuestTrackerWireV5Tests.GoldenTrackerHex, Hex(QuestTrackerWire.EncodeTracker(Now, bad, 5)));
        }

        [TestMethod]
        public void SubBlock_HiddenSubStep_RevealsNothing()
        {
            var sub = new QuestTrackerSubStepsView(0, 0xFF, "InnerSample", "Inner Sample", new[]
            {
                new QuestTrackerStepView(QuestStepState.Hidden, (QuestStepFlags)0xFF, 7, 9, 777, "The Warden holds the key"),
            });

            var b = QuestTrackerWire.EncodeTracker(Now, QuestTrackerWireV5Tests.SampleTracker() with { SubSteps = sub }, 6);
            var read = ReadSubBlock(b);

            Assert.AreEqual(1, read.Steps.Count);
            Assert.AreEqual(QuestStepState.Hidden, read.Steps[0].State);
            Assert.AreEqual("", read.Steps[0].Text, "no text");
            Assert.AreEqual(QuestStepFlags.Optional | QuestStepFlags.Manual, read.Steps[0].Flags, "only the flags a Hidden step may keep");
            Assert.AreEqual(0, read.Steps[0].Have + read.Steps[0].Need);
            Assert.AreEqual(0u, read.Steps[0].Npc);
            Assert.IsFalse(Encoding.UTF8.GetString(b).Contains("Warden"), "the text is nowhere in the bytes");
            Assert.AreEqual(0xFF, read.CurrentSub, "no current sub-step is 0xFF");
        }

        [TestMethod]
        public void SubBlock_ParentOutOfRange_OrMoreThan32_Throws()
        {
            var view = QuestTrackerWireV5Tests.SampleTracker();
            var one = new[] { new QuestTrackerStepView(QuestStepState.Current, 0, 0, 0, 0, "x") };
            QuestTrackerSubStepsView Sub(byte parent, int count = 1, byte current = 0)
                => new QuestTrackerSubStepsView(parent, current, "I", "I", count == 1 ? one : Enumerable.Repeat(one[0], count).ToArray());

            // Control: the same view encodes with a valid block, and with exactly 32 sub-steps.
            QuestTrackerWire.EncodeTracker(Now, view with { SubSteps = Sub(0) }, 6);
            QuestTrackerWire.EncodeTracker(Now, view with { SubSteps = Sub(0, 32, 31) }, 6);

            Assert.ThrowsExactly<ArgumentException>(() => QuestTrackerWire.EncodeTracker(Now, view with { SubSteps = Sub(1) }, 6), "parent = header step count");
            Assert.ThrowsExactly<ArgumentException>(() => QuestTrackerWire.EncodeTracker(Now, view with { SubSteps = Sub(255) }, 6), "parent far out of range");
            Assert.ThrowsExactly<ArgumentException>(() => QuestTrackerWire.EncodeTracker(Now, view with { SubSteps = Sub(0, 33) }, 6), "more than 32");
            Assert.ThrowsExactly<ArgumentException>(() => QuestTrackerWire.EncodeTracker(Now, view with { SubSteps = Sub(0, 0) with { Steps = Array.Empty<QuestTrackerStepView>() } }, 6), "none");
            Assert.ThrowsExactly<ArgumentException>(() => QuestTrackerWire.EncodeTracker(Now, view with { SubSteps = Sub(0, 1, 1) }, 6), "current sub-step past the end");
            Assert.ThrowsExactly<ArgumentException>(() => QuestTrackerWire.EncodeTracker(Now, QuestTrackerView.Empty with { SubSteps = Sub(0) }, 6), "a view with no steps has no parent");
        }

        [TestMethod]
        public void SubBlock_LongIdAndTitle_AreTruncatedToTheirLimits()
        {
            var sub = new QuestTrackerSubStepsView(0, 0, new string('i', 80), new string('t', 100), new[] { new QuestTrackerStepView(QuestStepState.Current, 0, 0, 0, 0, "x") });
            var read = ReadSubBlock(QuestTrackerWire.EncodeTracker(Now, QuestTrackerWireV5Tests.SampleTracker() with { SubSteps = sub }, 6));

            Assert.AreEqual(QuestTrackerWire.MaxQuestIdBytes, read.InnerId.Length);
            Assert.AreEqual(QuestTrackerWire.MaxTitleBytes, read.InnerTitle.Length);
        }

        // ------------------------------------------------------------------ negotiation, the catalog and the request

        [TestMethod]
        public void Negotiate_StillAnswersAV6ClientInV6()
        {
            Assert.AreEqual(5u, QuestTrackerWire.Negotiate(5));
            Assert.AreEqual(6u, QuestTrackerWire.Negotiate(6));
            Assert.AreEqual(7u, QuestTrackerWire.Negotiate(7));
            Assert.AreEqual(10u, QuestTrackerWire.Negotiate(uint.MaxValue));
            Assert.AreEqual(1u, QuestTrackerWire.Negotiate(0));
            Assert.AreEqual(10u, QuestTrackerWire.MaxVersion); // v10 raised it from 9 (quest-tracker-v10.md)
        }

        [TestMethod]
        public void TheV6Catalog_IsTheV5Bytes_AndHash()
        {
            var guide = Gd.Guide("SeasonSample", new[] { Gd.Step("a", Gd.Stamp("SeasonSampleA")) }, complete: Gd.Stamp("SeasonSampleDone"), title: "Season Sample", levelMin: 1,
                season: new QuestGuideSeason("SampleEvent", null));
            var snap = QuestTrackerCatalog.Build(QuestGuideCatalog.FromGuides(new[] { guide }), UnknownQuestRewardSource.Instance);

            Assert.AreEqual(snap.HashFor(5), snap.HashFor(6));
            Assert.AreEqual(QuestTrackerWire.CatalogHash(snap.EntriesV5), snap.HashFor(6), "the v6 hash is the hash of the v5 entries");
            Assert.AreSame(snap.EntriesFor(5), snap.EntriesFor(6));
            Assert.AreSame(snap.EntriesV5, snap.EntriesFor(6));
            Assert.AreSame(snap.ChunksFor(5), snap.ChunksFor(6));
            Assert.AreNotEqual(snap.HashFor(4), snap.HashFor(6), "control: the v4 hash is not the v6 one");

            // A v6 catalog entry is the v5 entry, byte for byte.
            CollectionAssert.AreEqual(QuestTrackerWire.EncodeCatalogEntry(QuestTrackerWireV5Tests.MiteMaze(), 5), QuestTrackerWire.EncodeCatalogEntry(QuestTrackerWireV5Tests.MiteMaze(), 6));
        }

        [TestMethod]
        public void MarkStepRequest_SubStepPage_MatchesTheGoldenHex()
        {
            // page = stepIndex | ((subIndex + 1) << 8): step 2, sub-step 1.
            var page = (ushort)(2 | ((1 + 1) << 8));
            var id = Encoding.UTF8.GetBytes("WrapSample");
            var b = BitConverter.GetBytes(1u).Concat(new byte[] { (byte)QuestTrackerOp.MarkStep, 0 }).Concat(BitConverter.GetBytes(page)).Concat(BitConverter.GetBytes((ushort)id.Length)).Concat(id).ToArray();

            Assert.AreEqual(GoldenRequestMarkSubStepHex, Hex(b));
            Assert.IsTrue(QuestTrackerWire.TryParseRequest(b, out var r));
            Assert.AreEqual(QuestTrackerOp.MarkStep, r.Op);
            Assert.AreEqual((ushort)0x0202, r.Page);
            Assert.AreEqual("WrapSample", r.QuestId);
        }

        // ------------------------------------------------------------------ the doc

        private static string DocText()
        {
            for (var dir = new System.IO.DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            {
                var path = System.IO.Path.Combine(dir.FullName, "Docs", "WebClient", "quest-tracker-v6.md");

                if (System.IO.File.Exists(path))
                    return System.IO.File.ReadAllText(path);
            }

            Assert.Fail("Docs/WebClient/quest-tracker-v6.md not found by walking up from " + AppContext.BaseDirectory);
            return null;
        }

        [TestMethod]
        public void TheDocHoldsEveryGolden()
        {
            var doc = DocText();

            foreach (var hex in new[] { GoldenTrackerNoSubHex, GoldenTrackerWithSubStepsHex, GoldenSubBlockHex, GoldenRequestMarkSubStepHex })
                StringAssert.Contains(doc, hex);

            foreach (var phrase in new[] { "v6 catalog = v5 entries, chunks and hash", "min(client version, 6)", "page = stepIndex | ((subIndex + 1) << 8)", "subLen" })
                StringAssert.Contains(doc, phrase);

            foreach (var bad in new[] { "\u2013", "\u2014" })
                Assert.IsFalse(doc.Contains(bad), "ASCII hyphens only");
        }

        // ------------------------------------------------------------------ an independent reader of the doc's layout

        internal sealed record SubBlock(byte Parent, byte CurrentSub, string InnerId, string InnerTitle,
            List<(QuestStepState State, QuestStepFlags Flags, ushort Have, ushort Need, uint Npc, string Text)> Steps);

        /// <summary>Reads the sub-steps block of a v6 tracker update by the doc's layout alone (no encoder code); null when subLen is 0. Asserts the update ends exactly after the block.</summary>
        internal static SubBlock ReadSubBlock(byte[] b)
        {
            var p = 12;
            p += 2 + BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(p));
            var count = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(6));

            for (var i = 0; i < count; i++)
                p += 2 + BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(p));

            p += 2 + BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(p)); // the pin block, 0 when absent

            var subLen = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(p));
            p += 2;

            if (subLen == 0)
            {
                Assert.AreEqual(b.Length, p, "nothing follows a zero subLen");
                return null;
            }

            Assert.AreEqual(b.Length, p + subLen, "the update ends with the block");

            string Str(ref int q)
            {
                var n = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(q));
                var s = Encoding.UTF8.GetString(b, q + 2, n);
                q += 2 + n;
                return s;
            }

            var parent = b[p];
            var cur = b[p + 1];
            var n2 = b[p + 2];
            Assert.AreEqual(0, b[p + 3], "reserved");
            var q = p + 4;
            var id = Str(ref q);
            var title = Str(ref q);
            var steps = new List<(QuestStepState, QuestStepFlags, ushort, ushort, uint, string)>();

            for (var i = 0; i < n2; i++)
            {
                var len = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(q));
                var e = q + 2;
                var state = (QuestStepState)b[e];
                var flags = (QuestStepFlags)b[e + 1];
                var r = e + 2;
                ushort have = 0, need = 0;
                uint npc = 0;

                if ((flags & QuestStepFlags.Counter) != 0)
                {
                    have = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(r));
                    need = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(r + 2));
                    r += 4;
                }

                if ((flags & QuestStepFlags.Npc) != 0)
                {
                    npc = BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(r));
                    r += 4;
                }

                var text = Str(ref r);
                Assert.AreEqual(e + len, r, "the entry length covers the step");
                steps.Add((state, flags, have, need, npc, text));
                q = e + len;
            }

            Assert.AreEqual(b.Length, q);
            return new SubBlock(parent, cur, id, title, steps) { };
        }
    }
}
