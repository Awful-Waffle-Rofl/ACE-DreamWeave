using System.Collections.Generic;
using System.Text;

using ACE.Server.WebUiLayout;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.WebUiLayout
{
    [TestClass]
    public class WebUiLayoutRecordTests
    {
        private static byte[] FromHex(string s) => UiLayoutWireTests.FromHex(s);

        private static string Windows(int n)
        {
            var sb = new StringBuilder("{\"v\":1,\"windows\":{");
            for (var i = 1; i <= n; i++)
            {
                if (i > 1) sb.Append(',');
                sb.Append('"').Append(i).Append("\":{\"h\":\"left\",\"dx\":0}");
            }
            return sb.Append("}}").ToString();
        }

        [TestMethod]
        public void Accepts_GoldenEmptyAndMaxWindows()
        {
            Assert.IsTrue(WebUiLayoutRecord.TryValidate(UiLayoutWireTests.GoldenJson, out _));
            Assert.IsTrue(WebUiLayoutRecord.TryValidate("{\"v\":1,\"windows\":{}}", out _));
            Assert.IsTrue(WebUiLayoutRecord.TryValidate(Windows(32), out _));
        }

        [TestMethod]
        public void Rejects_VersionWindowCountAndSize()
        {
            Assert.IsFalse(WebUiLayoutRecord.TryValidate("{\"v\":2,\"windows\":{}}", out _));
            Assert.IsFalse(WebUiLayoutRecord.TryValidate(Windows(33), out _));
            var big = "{\"v\":1,\"windows\":{}" + new string(' ', 8193 - 20) + "}";
            Assert.AreEqual(8193, Encoding.UTF8.GetByteCount(big));
            Assert.IsFalse(WebUiLayoutRecord.TryValidate(big, out _));
        }

        [TestMethod]
        public void Rejects_BadWindowEntries()
        {
            foreach (var w in new[] { "\"0\":{\"h\":\"left\"}", "\"1000\":{\"h\":\"left\"}", "\"abc\":{\"h\":\"left\"}", "\"2\":{\"to\":\"8\",\"edge\":\"middle\"}",
                "\"2\":{\"h\":\"right\",\"dx\":-1}", "\"2\":{\"h\":\"right\",\"extra\":1}", "\"2\":{\"to\":\"2\",\"edge\":\"top\"}", "\"2\":{}", "\"8\":{\"h\":\"left\",\"dx\":1e309}" })
                Assert.IsFalse(WebUiLayoutRecord.TryValidate("{\"v\":1,\"windows\":{" + w + "}}", out _), w);
        }

        [TestMethod]
        public void TryApplySave_StoresOnlyValidRecords()
        {
            string stored = null;
            Assert.IsTrue(WebUiLayoutRecord.TryApplySave(FromHex(UiLayoutWireTests.GoldenSaveHex), s => stored = s));
            Assert.AreEqual(UiLayoutWireTests.GoldenJson, stored);
            stored = null;
            Assert.IsFalse(WebUiLayoutRecord.TryApplySave(FromHex("0100000002000000" + "7b7d"), s => stored = s));
            Assert.IsNull(stored);
        }

        private static string Padded(char? multibyte)
        {
            const string pre = "{\"v\":1,\"windows\":{}";
            var pad = new string(' ', 8192 - pre.Length - 1);
            if (multibyte.HasValue) pad = multibyte.Value + pad.Substring(1);
            return pre + pad + "}";
        }

        [TestMethod]
        public void Rejects_TheFrozenRuleViolations()
        {
            var cases = new Dictionary<string, string>
            {
                ["v 1.0"] = "{\"v\":1.0,\"windows\":{}}",
                ["v 1e0"] = "{\"v\":1e0,\"windows\":{}}",
                ["v string"] = "{\"v\":\"1\",\"windows\":{}}",
                ["dup root key"] = "{\"v\":1,\"v\":1,\"windows\":{}}",
                ["dup window id"] = "{\"v\":1,\"windows\":{\"2\":{\"h\":\"left\"},\"2\":{\"h\":\"left\"}}}",
                ["dup window id escaped"] = "{\"v\":1,\"windows\":{\"2\":{\"h\":\"left\"},\"\\u0032\":{\"h\":\"left\"}}}",
                ["dup field"] = "{\"v\":1,\"windows\":{\"2\":{\"h\":\"left\",\"h\":\"right\"}}}",
                ["to 08"] = "{\"v\":1,\"windows\":{\"2\":{\"to\":\"08\",\"edge\":\"top\"}}}",
                ["to number"] = "{\"v\":1,\"windows\":{\"2\":{\"to\":8,\"edge\":\"top\"}}}",
                ["dx 10001"] = "{\"v\":1,\"windows\":{\"2\":{\"h\":\"left\",\"dx\":10001}}}",
                ["o -10001"] = "{\"v\":1,\"windows\":{\"2\":{\"to\":\"3\",\"edge\":\"top\",\"o\":-10001}}}",
                ["windows array"] = "{\"v\":1,\"windows\":[]}",
                ["windows null"] = "{\"v\":1,\"windows\":null}",
                ["comment"] = "{\"v\":1,/*x*/\"windows\":{}}",
                ["trailing comma"] = "{\"v\":1,\"windows\":{},}",
                ["bom"] = "\uFEFF{\"v\":1,\"windows\":{}}",
                ["align without edge"] = "{\"v\":1,\"windows\":{\"2\":{\"to\":\"8\",\"align\":\"top\"}}}",
            };

            foreach (var c in cases)
                Assert.IsFalse(WebUiLayoutRecord.TryValidate(c.Value, out _), c.Key);
        }

        [TestMethod]
        public void Accepts_BoundaryValues_AndExactByteCap()
        {
            Assert.IsTrue(WebUiLayoutRecord.TryValidate("{\"v\":1,\"windows\":{\"2\":{\"to\":\"3\",\"edge\":\"top\",\"o\":-10000}}}", out _));

            var exact = Padded(null);
            Assert.AreEqual(8192, Encoding.UTF8.GetByteCount(exact));
            Assert.IsTrue(WebUiLayoutRecord.TryValidate(exact, out _));
        }

        [TestMethod]
        public void SizeCap_CountsUtf8Bytes_NotChars()
        {
            var multi = Padded((char)0xE9);
            Assert.AreEqual(8192, multi.Length);
            Assert.AreEqual(8193, Encoding.UTF8.GetByteCount(multi));
            Assert.IsFalse(WebUiLayoutRecord.TryValidate(multi, out var reason));
            Assert.AreEqual("too large", reason);
        }
    }
}
