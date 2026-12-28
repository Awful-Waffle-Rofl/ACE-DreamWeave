using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Server.AutoTest;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.AutoTest
{
    [TestClass]
    public class AutoTestReplyTests
    {
        [TestMethod]
        public void Line_GoldenShapes()
        {
            Assert.AreEqual("@@T1 1 ping OK v=1 guides=12", AutoTestReply.Line("1", "ping", "OK", null, ("v", "1"), ("guides", "12")));
            Assert.AreEqual("@@T1 - gate ERR disabled", AutoTestReply.Disabled(null));
            Assert.AreEqual("@@T1 9 gate ERR disabled", AutoTestReply.Disabled("9"));
            Assert.AreEqual("@@T1 5 assert-item PASS have=5", AutoTestReply.Line("5", "assert-item", "PASS", null, ("have", "5")));
            Assert.AreEqual("@@T1 - goto-npc PEND", AutoTestReply.Line("-", "goto-npc", "PEND"));
            Assert.AreEqual("@@T1 2 goto-npc ERR noplacement wcid=7", AutoTestReply.Error("2", "goto-npc", "noplacement", ("wcid", "7")));
        }

        [TestMethod]
        public void Encode_EscapesTheFiveStructuralCharacters()
        {
            Assert.AreEqual("a%20b%2Cc%3Ad%3De%25f", AutoTestReply.Encode("a b,c:d=e%f"));
            Assert.AreEqual("plain-name_1", AutoTestReply.Encode("plain-name_1"));
            Assert.AreEqual("", AutoTestReply.Encode(null));
        }

        [TestMethod]
        public void Encode_NonAsciiAndControlBytes_BecomeAsciiEscapes()
        {
            Assert.AreEqual("%C3%A9", AutoTestReply.Encode(((char)0xE9).ToString()));
            Assert.AreEqual("%0A", AutoTestReply.Encode("\n"));

            var line = AutoTestReply.Line("1", "x", "OK", null, ("k", "caf" + (char)0xE9 + " " + (char)0x4E2D));
            Assert.IsTrue(line.All(ch => ch >= 0x20 && ch <= 0x7E), line);
        }

        [TestMethod]
        public void ValueWithEscapes_RoundTripsThroughAReader()
        {
            var line = AutoTestReply.Line("1", "v", "OK", null, ("name", "has space,comma:colon=eq%pct"));
            var kv = line.Split(' ').Last();
            var raw = Uri.UnescapeDataString(kv.Substring(kv.IndexOf('=') + 1));

            Assert.AreEqual("has space,comma:colon=eq%pct", raw);
            Assert.AreEqual(1, line.Split(' ').Count(t => t.StartsWith("name=")), "the value stayed one token");
        }

        [TestMethod]
        public void Line_IsCappedAt250_NeverMidEscape()
        {
            var line = AutoTestReply.Line("1", "v", "OK", null, ("k", new string('a', 400)));
            Assert.AreEqual(250, line.Length);

            // 3-char escapes (spaces) around the boundary: the cut must not leave a dangling % or %X.
            for (var pad = 0; pad < 6; pad++)
            {
                var l = AutoTestReply.Line("1", "v", "OK", null, ("k", new string('a', 225 + pad) + new string(' ', 40)));
                Assert.IsTrue(l.Length <= 250, l.Length.ToString());
                Assert.IsFalse(System.Text.RegularExpressions.Regex.IsMatch(l, "%[0-9A-F]?$"), "dangling escape: " + l.Substring(l.Length - 5));
            }
        }

        [TestMethod]
        public void Paged_ShortList_IsOneLineWithoutPageLabel()
        {
            var lines = AutoTestReply.Paged("1", "snapshot-inv", "OK", new[] { ("n", "2") }, "items", new[] { AutoTestReply.Item("273", 5), AutoTestReply.Item("5", 1) });

            Assert.AreEqual(1, lines.Count);
            Assert.AreEqual("@@T1 1 snapshot-inv OK n=2 items=273:5,5:1", lines[0]);
        }

        [TestMethod]
        public void Paged_EmptyList_IsOneLineWithAnEmptyValue()
        {
            var lines = AutoTestReply.Paged("1", "snapshot-inv", "OK", new[] { ("n", "0") }, "items", new string[0]);

            Assert.AreEqual(1, lines.Count);
            Assert.AreEqual("@@T1 1 snapshot-inv OK n=0 items=", lines[0]);
        }

        [TestMethod]
        public void Paged_LongList_SplitsIntoCappedLines_WithLabels_AndLosesNothing()
        {
            var items = Enumerable.Range(0, 120).Select(i => AutoTestReply.Item("Stamp_Number_" + i, i)).ToList();
            var lines = AutoTestReply.Paged("42", "snapshot-stamps", "OK", new[] { ("n", items.Count.ToString()) }, "stamps", items);

            Assert.IsTrue(lines.Count > 1);

            var rebuilt = new List<string>();

            for (var i = 0; i < lines.Count; i++)
            {
                Assert.IsTrue(lines[i].Length <= AutoTestReply.MaxLen, $"line {i} is {lines[i].Length}");
                StringAssert.StartsWith(lines[i], "@@T1 42 snapshot-stamps OK n=120 ");
                StringAssert.Contains(lines[i], $" p={i + 1}/{lines.Count} ");

                var list = lines[i].Substring(lines[i].IndexOf(" stamps=", StringComparison.Ordinal) + " stamps=".Length);
                rebuilt.AddRange(list.Split(','));
            }

            CollectionAssert.AreEqual(items, rebuilt, "paging reorders or drops nothing");
        }

        [TestMethod]
        public void Paged_OneOversizedItem_TrimsTheName_ButKeepsItsCount()
        {
            var big = AutoTestReply.Item(new string('x', 600), 42);
            var lines = AutoTestReply.Paged("1", "v", "OK", null, "items", new[] { big, "a:1" });

            Assert.IsTrue(lines.All(l => l.Length <= 250));
            Assert.IsTrue(lines.Any(l => l.Contains("xxx:42")), "the oversized item still ends with its :42 count");
            Assert.IsTrue(lines.Any(l => l.EndsWith("a:1") || l.Contains(",a:1")), "the following item is not lost");
        }

        [TestMethod]
        public void Paged_OversizedItemOfEscapes_NeverCutsAnEscapeOrTheCount()
        {
            var big = AutoTestReply.Item(new string(',', 200), 7);
            var lines = AutoTestReply.Paged("1", "v", "OK", null, "items", new[] { big });

            Assert.AreEqual(1, lines.Count);
            StringAssert.EndsWith(lines[0], ":7");
            Assert.IsFalse(System.Text.RegularExpressions.Regex.IsMatch(lines[0], "%[0-9A-F]?:7$"), lines[0]);
            Assert.IsTrue(lines[0].Length <= 250);
        }

        [TestMethod]
        public void Item_EncodesTheName_SoTheListStaysStructural()
        {
            Assert.AreEqual("a%2Cb%3Ac:3", AutoTestReply.Item("a,b:c", 3));
        }
    }
}
