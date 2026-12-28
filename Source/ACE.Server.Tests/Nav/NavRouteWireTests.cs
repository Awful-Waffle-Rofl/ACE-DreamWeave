using System;
using System.Collections.Generic;
using System.Text;

using ACE.Server.Network.GameMessages;
using ACE.Server.QuestTracker.Portals.Nav;
using ACE.Server.Tests.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.Nav
{
    [TestClass]
    public class NavRouteWireTests
    {
        internal const uint Now = 0x65000000;

        internal const string GoldenSnapshotHex =
            "010000000002030000000065010000004300030c1c00b4a90000c94200004942000040410100000000004501070000008c420000aac2000000001900526563616c6c3a202f646e204472696674204e6574776f726b4100010245010700000070420000a0c2000000000100000020411c00b4a90000c0420000404200004041170054616b6520506f7274616c20746f20486f6c7462757267370000001c00b4a90000c9420000494200004041010000009040000000000000000000000000000000000d0057616c6b20746f2050696e2032";

        internal const string GoldenClearedArrivedHex = "01000000010000000000006500020000";
        internal const string GoldenDisabledHex = "01000000020000000000006500000000";
        internal const string GoldenPendingHex = "01000000030500000000006500000000";
        internal const string GoldenReqSubscribeHex = "0100000000000000";
        internal const string GoldenReqStartQuestHex = "0100000001000000";
        internal const string GoldenReqStopHex = "0100000002000000";
        internal const string GoldenReqStartIdHex = "0100000001023412";
        internal const string GoldenClearedNotReadyIdHex = "01000000010200000000006500093412";
        internal const string GoldenReqStartGuideHex = "01000000030634120a0053616d706c6548756e74";
        internal const string GoldenClearedGuideGoneHex = "01000000010600000000006500033412";

        private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

        private static List<NavStepView> GoldenSteps() => new List<NavStepView>
        {
            new NavStepView(NavStepKind.Recall, (NavStepFlags)0x0C, 0xA9B4001C, 100.5f, 50.25f, 12f, 1, 0f, 0x00070145, 70f, -85f, 0f, "Recall: /dn Drift Network"),
            new NavStepView(NavStepKind.Portal, NavStepFlags.Indoor, 0x00070145, 60f, -80f, 0f, 1, 10f, 0xA9B4001C, 96f, 48f, 12f, "Take Portal to Holtburg"),
            new NavStepView(NavStepKind.Walk, NavStepFlags.None, 0xA9B4001C, 100.5f, 50.25f, 12f, 1, 4.5f, 0, 0f, 0f, 0f, "Walk to Pin 2"),
        };

        [TestMethod]
        public void Snapshot_matches_golden()
            => Assert.AreEqual(GoldenSnapshotHex, Hex(NavRouteWire.EncodeSnapshot(Now, 2, 1, GoldenSteps())));

        [TestMethod]
        public void Cleared_arrived_matches_golden()
            => Assert.AreEqual(GoldenClearedArrivedHex, Hex(NavRouteWire.EncodeCleared(Now, 0, NavClearReason.Arrived)));

        [TestMethod]
        public void Goldens_with_a_request_id_parse_and_encode()
        {
            Assert.IsTrue(NavRouteWire.TryParseRequest(Convert.FromHexString(GoldenReqStartIdHex), out var request));
            Assert.AreEqual(new NavRequest(NavOp.Start, 2, 0x1234), request);
            Assert.AreEqual(GoldenClearedNotReadyIdHex, Hex(NavRouteWire.EncodeCleared(Now, 2, NavClearReason.NotReady, 0x1234)));
        }

        [TestMethod]
        public void Every_answer_echoes_the_request_id_at_byte_14_and_new_reasons_keep_their_numbers()
        {
            foreach (var body in new[]
            {
                NavRouteWire.EncodeSnapshot(Now, 2, 0, GoldenSteps(), 0xBEEF),
                NavRouteWire.EncodeCleared(Now, 2, NavClearReason.TooSoon, 0xBEEF),
                NavRouteWire.EncodeDisabled(Now, 0xBEEF),
            })
            {
                Assert.AreEqual((byte)0xEF, body[14]);
                Assert.AreEqual((byte)0xBE, body[15]);
            }

            Assert.AreEqual(9, (byte)NavClearReason.NotReady);
            Assert.AreEqual(10, (byte)NavClearReason.TooSoon);
        }

        [TestMethod]
        public void Disabled_matches_golden()
            => Assert.AreEqual(GoldenDisabledHex, Hex(NavRouteWire.EncodeDisabled(Now)));

        [TestMethod]
        public void Pending_matches_golden()
            => Assert.AreEqual(GoldenPendingHex, Hex(NavRouteWire.EncodePending(Now, 5)));

        [TestMethod]
        public void Request_goldens_parse()
        {
            Assert.IsTrue(NavRouteWire.TryParseRequest(Convert.FromHexString(GoldenReqSubscribeHex), out var a));
            Assert.AreEqual(new NavRequest(NavOp.Subscribe, 0), a);
            Assert.IsTrue(NavRouteWire.TryParseRequest(Convert.FromHexString(GoldenReqStartQuestHex), out var b));
            Assert.AreEqual(new NavRequest(NavOp.Start, 0), b);
            Assert.IsTrue(NavRouteWire.TryParseRequest(Convert.FromHexString(GoldenReqStopHex), out var c));
            Assert.AreEqual(new NavRequest(NavOp.Stop, 0), c);
            Assert.IsTrue(NavRouteWire.TryParseRequest(Convert.FromHexString("0100000001050000ffff"), out var d), "trailing bytes ignored");
            Assert.AreEqual(new NavRequest(NavOp.Start, 5), d);
        }

        [TestMethod]
        public void Label_cut_at_64_bytes_on_code_point()
        {
            // 63 ASCII bytes, then a 2-byte e-acute at byte offsets 63-64, so the 64-byte cut lands inside it.
            var label = new string('a', 63) + "é" + new string('b', 5);
            Assert.AreEqual(70, Encoding.UTF8.GetByteCount(label));

            var step = GoldenSteps()[2] with { Label = label };
            var bytes = NavRouteWire.EncodeSnapshot(Now, 1, 0, new[] { step });

            var labelLen = BitConverter.ToUInt16(bytes, NavRouteWire.HeaderLength + 2 + 40);
            Assert.AreEqual(63, labelLen);
            Assert.AreEqual(NavRouteWire.HeaderLength + 2 + 40 + 2 + 63, bytes.Length);
            Assert.AreEqual(new string('a', 63), Encoding.UTF8.GetString(bytes, NavRouteWire.HeaderLength + 2 + 40 + 2, labelLen));
        }

        [TestMethod]
        public void Steps_over_16_refused()
        {
            var steps = new List<NavStepView>();
            for (var i = 0; i < 17; i++) steps.Add(GoldenSteps()[2]);
            Assert.ThrowsExactly<ArgumentException>(() => NavRouteWire.EncodeSnapshot(Now, 1, 0, steps));

            steps.RemoveAt(16);
            Assert.AreEqual(NavRouteWire.HeaderLength + 16 * (2 + 40 + 2 + 13), NavRouteWire.EncodeSnapshot(Now, 1, 0, steps).Length);
        }

        [TestMethod]
        public void Request_short_or_version0_ignored()
        {
            Assert.IsFalse(NavRouteWire.TryParseRequest(Convert.FromHexString("01000000010000"), out _), "7 bytes");
            Assert.IsFalse(NavRouteWire.TryParseRequest(Convert.FromHexString("0000000001000000"), out _), "version 0");
            Assert.IsFalse(NavRouteWire.TryParseRequest(Convert.FromHexString("0200000001000000"), out _), "version 2");
            Assert.IsFalse(NavRouteWire.TryParseRequest(Convert.FromHexString("0100000001060000"), out _), "indicator 6");
        }

        [TestMethod]
        public void StartGuide_goldens_parse_and_encode()
        {
            Assert.IsTrue(NavRouteWire.TryParseRequest(Convert.FromHexString(GoldenReqStartGuideHex), out var request));
            Assert.AreEqual(new NavRequest(NavOp.StartGuide, NavRouteWire.GuideIndicator, 0x1234, "SampleHunt"), request);
            Assert.AreEqual(6, NavRouteWire.GuideIndicator);
            Assert.AreEqual(3, (byte)NavOp.StartGuide);
            Assert.AreEqual(GoldenClearedGuideGoneHex, Hex(NavRouteWire.EncodeCleared(Now, NavRouteWire.GuideIndicator, NavClearReason.TargetGone, 0x1234)));
        }

        /// <summary>An op 3 request: the 8 bytes, the claimed length, then the bytes that really follow.</summary>
        private static byte[] Guide(int claimed, byte[] id, byte indicator = 6)
        {
            var b = new byte[10 + id.Length];
            Convert.FromHexString("0100000003063412").CopyTo(b, 0);
            b[5] = indicator;
            b[8] = (byte)claimed;
            b[9] = (byte)(claimed >> 8);
            id.CopyTo(b, 10);
            return b;
        }

        private static byte[] Ascii(int n) => Encoding.ASCII.GetBytes(new string('a', n));

        [TestMethod]
        public void StartGuide_that_breaks_the_contract_is_dropped()
        {
            var cases = new (string Name, byte[] Payload)[]
            {
                ("7 bytes", Convert.FromHexString("01000000030634")),
                ("no guideId at all", Convert.FromHexString("0100000003063412")),
                ("half a length", Convert.FromHexString("010000000306341201")),
                ("indicator 0", Guide(1, Ascii(1), indicator: 0)),
                ("indicator 5", Guide(1, Ascii(1), indicator: 5)),
                ("indicator 7", Guide(1, Ascii(1), indicator: 7)),
                ("length 0", Guide(0, Array.Empty<byte>())),
                ("length 0 with bytes after it", Guide(0, Ascii(10))),
                ("length 49, all there", Guide(49, Ascii(49))),
                ("past the payload", Guide(10, Ascii(9))),
                ("length 65535", Guide(65535, Ascii(4))),
                ("1 MB claimed as 65535", Guide(65535, Ascii(1 << 20))),
                ("1 MB claimed as 0", Guide(0, Ascii(1 << 20))),
                ("a lone lead byte", Guide(1, new byte[] { 0xC3 })),
                ("0xFF", Guide(3, new byte[] { 0x41, 0xFF, 0x42 })),
                ("an overlong slash", Guide(2, new byte[] { 0xC0, 0xAF })),
                ("a surrogate", Guide(3, new byte[] { 0xED, 0xA0, 0x80 })),
                ("a code point cut by the claimed length", Guide(1, new byte[] { 0xC3, 0xA9 })),
                ("version 2", Convert.FromHexString("02000000030634120100" + "61")),
            };

            foreach (var (name, payload) in cases)
            {
                Assert.IsFalse(NavRouteWire.TryParseRequest(payload, out var request), name);
                Assert.IsNull(request.GuideId, name);
            }
        }

        [TestMethod]
        public void StartGuide_takes_1_to_48_bytes_and_ignores_what_follows()
        {
            Assert.IsTrue(NavRouteWire.TryParseRequest(Guide(1, Ascii(1)), out var one));
            Assert.AreEqual("a", one.GuideId);
            Assert.IsTrue(NavRouteWire.TryParseRequest(Guide(48, Ascii(48)), out var most));
            Assert.AreEqual(new string('a', 48), most.GuideId);
            Assert.IsTrue(NavRouteWire.TryParseRequest(Guide(2, new byte[] { 0xC3, 0xA9 }), out var accented));
            Assert.AreEqual("\u00e9", accented.GuideId);
            Assert.IsTrue(NavRouteWire.TryParseRequest(Guide(3, Ascii(1 << 20)), out var padded), "trailing bytes ignored");
            Assert.AreEqual("aaa", padded.GuideId);
        }

        [TestMethod]
        public void Ops_below_3_carry_no_guide_id()
        {
            Assert.IsTrue(NavRouteWire.TryParseRequest(Convert.FromHexString("01000000010200000a0053616d706c6548756e74"), out var start));
            Assert.AreEqual(new NavRequest(NavOp.Start, 2), start);
            Assert.IsNull(start.GuideId);
        }

        [TestMethod]
        public void Request_unknown_op_ignored()
            => Assert.IsFalse(NavRouteWire.TryParseRequest(Convert.FromHexString("0100000004000000"), out _));

        [TestMethod]
        public void Opcodes_are_pinned()
        {
            Assert.AreEqual(0x44570014u, (uint)GameMessageOpcode.NavRequest);
            Assert.AreEqual(0x44570015u, (uint)GameMessageOpcode.NavRoute);
        }

        [TestMethod]
        public void ContractDoc_CarriesTheGoldenHex()
        {
            var doc = PooledLootSourceText.ReadRaw("Docs/WebClient/nav-route-v1.md").Replace("\r\n", "\n");
            var fenced = new HashSet<string>();
            var inFence = false;
            foreach (var raw in doc.Split('\n'))
            {
                var line = raw.Trim();
                if (line.StartsWith("```", StringComparison.Ordinal)) { inFence = !inFence; continue; }
                if (inFence) fenced.Add(line);
            }

            foreach (var hex in new[] { GoldenSnapshotHex, GoldenClearedArrivedHex, GoldenDisabledHex, GoldenPendingHex, GoldenReqSubscribeHex, GoldenReqStartQuestHex, GoldenReqStopHex, GoldenReqStartIdHex, GoldenClearedNotReadyIdHex, GoldenReqStartGuideHex, GoldenClearedGuideGoneHex })
                Assert.IsTrue(fenced.Contains(hex), "golden is a whole line of a fenced block: " + hex);
        }
    }
}
