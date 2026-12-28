using System;

using ACE.Server.Network.GameMessages;
using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.WebUiLayout;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.WebUiLayout
{
    [TestClass]
    public class UiLayoutWireTests
    {
        internal const string GoldenJson = "{\"v\":1,\"windows\":{\"2\":{\"to\":\"8\",\"edge\":\"top\",\"align\":\"left\"},\"14\":{\"h\":\"right\",\"v\":\"top\",\"dx\":0,\"dy\":0}}}"; // 105 bytes
        internal const string GoldenUpdateHex = "0100000000000000690000007b2276223a312c2277696e646f7773223a7b2232223a7b22746f223a2238222c2265646765223a22746f70222c22616c69676e223a226c656674227d2c223134223a7b2268223a227269676874222c2276223a22746f70222c226478223a302c226479223a307d7d7d";
        internal const string GoldenNoneHex = "010000000100000000000000";
        internal const string GoldenSaveHex = "01000000690000007b2276223a312c2277696e646f7773223a7b2232223a7b22746f223a2238222c2265646765223a22746f70222c22616c69676e223a226c656674227d2c223134223a7b2268223a227269676874222c2276223a22746f70222c226478223a302c226479223a307d7d7d";

        internal static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();
        internal static byte[] FromHex(string s) => Convert.FromHexString(s);

        [TestMethod] public void Update_MatchesGolden() => Assert.AreEqual(GoldenUpdateHex, Hex(UiLayoutWire.EncodeUpdate(GoldenJson)));

        [TestMethod]
        public void Update_NullOrInvalidStored_IsNone()
        {
            Assert.AreEqual(GoldenNoneHex, Hex(UiLayoutWire.EncodeUpdate(null)));
            Assert.AreEqual(GoldenNoneHex, Hex(UiLayoutWire.EncodeUpdate("garbage")));
        }

        [TestMethod]
        public void Save_ParsesGolden()
        {
            Assert.IsTrue(UiLayoutWire.TryParseSave(FromHex(GoldenSaveHex), out var j));
            Assert.AreEqual(GoldenJson, j);
        }

        [TestMethod]
        public void Save_Rejects()
        {
            Assert.IsFalse(UiLayoutWire.TryParseSave(FromHex("0200000001000000" + "7b"), out _));      // version 2
            Assert.IsFalse(UiLayoutWire.TryParseSave(FromHex("0100000000000000"), out _));            // length 0
            Assert.IsFalse(UiLayoutWire.TryParseSave(FromHex("010000000a0000007b7d"), out _));        // length past end
            Assert.IsFalse(UiLayoutWire.TryParseSave(FromHex("0100000001200000"), out _));            // 8193 declared
            Assert.IsFalse(UiLayoutWire.TryParseSave(FromHex("0100000001000000ff"), out _));          // invalid UTF-8
        }

        [TestMethod]
        public void Request_Parses()
        {
            Assert.IsTrue(UiLayoutWire.TryParseRequest(FromHex("01000000"), out var v));
            Assert.AreEqual(1u, v);
            Assert.IsFalse(UiLayoutWire.TryParseRequest(FromHex("00000000"), out _));
            Assert.IsFalse(UiLayoutWire.TryParseRequest(FromHex("010000"), out _));
        }

        [TestMethod]
        public void Opcodes_AreTheDocumentedValues()
        {
            Assert.AreEqual(0x4457000Fu, (uint)GameMessageOpcode.UiLayoutRequest);
            Assert.AreEqual(0x44570010u, (uint)GameMessageOpcode.UiLayoutUpdate);
            Assert.AreEqual(0x44570011u, (uint)GameMessageOpcode.UiLayoutSave);
        }

        [TestMethod]
        public void UpdateMessage_IsOpcodeThenBody()
        {
            var data = new GameMessageUiLayoutUpdate(UiLayoutWire.EncodeUpdate(GoldenJson)).Data.ToArray();
            Assert.AreEqual(0x44570010u, BitConverter.ToUInt32(data, 0));
            Assert.AreEqual(GoldenUpdateHex, Hex(data.AsSpan(4).ToArray()));
        }
    }
}
