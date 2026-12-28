using System;
using System.IO;
using System.Linq;
using System.Text;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Server.Managers.Analytics;

namespace ACE.Server.Tests
{
    /// <summary>Offset-tracking tail over the dated NDJSON files dw-relay appends to (web client telemetry design, section 3).</summary>
    [TestClass]
    public class WebTelemetryFileTailTests
    {
        private string _dir;
        private string _base;

        [TestInitialize]
        public void Setup()
        {
            _dir = Path.Combine(Path.GetTempPath(), "webtelem-tail-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
            _base = Path.Combine(_dir, "first-minute.ndjson");
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_dir, true); } catch (IOException) { }
        }

        private static string[] Text(TailChunk c) => c.Lines.Select(l => Encoding.UTF8.GetString(l)).ToArray();

        private static readonly DateTime Now = new DateTime(2026, 12, 9, 0, 0, 10, DateTimeKind.Utc);

        [TestMethod]
        public void ReadNew_PartialLastLine_WaitsForNewline()
        {
            var tail = new WebTelemetryFileTail(_base);
            var path = tail.PathFor(Now);
            File.WriteAllText(path, "a\nb");

            var first = tail.ReadNew(Now);
            Assert.AreEqual(1, first.Count);
            CollectionAssert.AreEqual(new[] { "a" }, Text(first[0]));
            Assert.AreEqual(2, first[0].EndOffset);
            tail.Commit(first[0]);

            Assert.AreEqual(0, tail.ReadNew(Now).Count, "a partial line alone yields no chunk");

            File.AppendAllText(path, "\n");
            var second = tail.ReadNew(Now);
            Assert.AreEqual(1, second.Count);
            CollectionAssert.AreEqual(new[] { "b" }, Text(second[0]));
        }

        [TestMethod]
        public void ReadNew_WithoutCommit_ReturnsSameLinesAgain()
        {
            var tail = new WebTelemetryFileTail(_base);
            File.WriteAllText(tail.PathFor(Now), "a\r\n\nb\n");

            var first = tail.ReadNew(Now);
            var again = tail.ReadNew(Now);
            CollectionAssert.AreEqual(new[] { "a", "b" }, Text(first[0]));
            CollectionAssert.AreEqual(new[] { "a", "b" }, Text(again[0]));
            Assert.AreEqual(first[0].EndOffset, again[0].EndOffset);
        }

        [TestMethod]
        public void ReadNew_ReadsYesterdayAndToday_UtcDates()
        {
            var tail = new WebTelemetryFileTail(_base);
            File.WriteAllText(_base + ".2026-12-07", "x\n");
            File.WriteAllText(_base + ".2026-12-08", "y\n");
            File.WriteAllText(_base + ".2026-12-09", "z\n");

            var chunks = tail.ReadNew(Now);
            CollectionAssert.AreEqual(
                new[] { _base + ".2026-12-08", _base + ".2026-12-09" },
                chunks.Select(c => c.Path).ToArray());
        }

        [TestMethod]
        public void ReadNew_FileShrunk_RestartsAtZero()
        {
            var tail = new WebTelemetryFileTail(_base);
            var path = tail.PathFor(Now);
            File.WriteAllText(path, "aaaa\nbbbb\n");
            tail.Commit(tail.ReadNew(Now)[0]);

            File.WriteAllText(path, "c\n");
            var chunks = tail.ReadNew(Now);
            Assert.AreEqual(1, chunks.Count);
            CollectionAssert.AreEqual(new[] { "c" }, Text(chunks[0]));
            Assert.AreEqual(2, chunks[0].EndOffset);
        }

        [TestMethod]
        public void ReadNew_OverlongLineWithoutNewline_IsSkippedAndAdvances()
        {
            var tail = new WebTelemetryFileTail(_base);
            var path = tail.PathFor(Now);
            File.WriteAllBytes(path, Enumerable.Repeat((byte)'x', WebTelemetryFileTail.MaxBytesPerFilePerPass + 10).ToArray());

            var chunks = tail.ReadNew(Now);
            Assert.AreEqual(1, chunks.Count);
            Assert.AreEqual(0, chunks[0].Lines.Count);
            Assert.AreEqual(1, chunks[0].OverlongSkipped);
            Assert.AreEqual(WebTelemetryFileTail.MaxBytesPerFilePerPass, chunks[0].EndOffset);

            tail.Commit(chunks[0]);
            Assert.AreEqual(0, tail.ReadNew(Now).Count, "10 leftover bytes without a newline give no chunk");

            File.AppendAllText(path, "\n");
            var rest = tail.ReadNew(Now);
            Assert.AreEqual(1, rest.Count);
            Assert.AreEqual(1, rest[0].Lines.Count);
            Assert.AreEqual(10, rest[0].Lines[0].Length);
            Assert.AreEqual(0, rest[0].OverlongSkipped);
        }

        [TestMethod]
        public void ReadNew_MissingFiles_GiveNoChunks()
        {
            var tail = new WebTelemetryFileTail(_base);
            Assert.AreEqual(0, tail.ReadNew(Now).Count);
        }

        [TestMethod]
        public void ReadNew_MoreThanOnePassOfWholeLines_SplitsAtLineBoundaryAndUnionIsExact()
        {
            var tail = new WebTelemetryFileTail(_base);
            var path = tail.PathFor(Now);
            var written = Enumerable.Range(0, 4100).Select(i => i.ToString("D6") + new string('x', 1017)).ToArray();
            File.WriteAllText(path, string.Concat(written.Select(l => l + "\n")));

            var first = tail.ReadNew(Now);
            Assert.AreEqual(1, first.Count);
            Assert.IsTrue(first[0].EndOffset <= WebTelemetryFileTail.MaxBytesPerFilePerPass);
            Assert.AreEqual(0, first[0].OverlongSkipped);
            Assert.IsTrue(first[0].Lines.Count < written.Length);
            tail.Commit(first[0]);

            var second = tail.ReadNew(Now);
            Assert.AreEqual(1, second.Count);
            var all = Text(first[0]).Concat(Text(second[0])).ToArray();
            CollectionAssert.AreEqual(written, all);
            tail.Commit(second[0]);
            Assert.AreEqual(0, tail.ReadNew(Now).Count);
        }

        private static bool CanTestUnixPermissions()
            => !OperatingSystem.IsWindows() && Environment.UserName != "root";

        [TestMethod]
        public void ReadNew_UnreadableFile_IsSkippedAndTodayStillRead()
        {
            if (!CanTestUnixPermissions()) Assert.Inconclusive("needs a non-root unix user");
            var tail = new WebTelemetryFileTail(_base);
            var yesterday = tail.PathFor(Now.AddDays(-1));
            File.WriteAllText(yesterday, "y\n");
            File.WriteAllText(tail.PathFor(Now), "z\n");
            File.SetUnixFileMode(yesterday, UnixFileMode.None);
            try
            {
                var chunks = tail.ReadNew(Now);
                Assert.AreEqual(1, chunks.Count);
                CollectionAssert.AreEqual(new[] { "z" }, Text(chunks[0]));
            }
            finally
            {
                File.SetUnixFileMode(yesterday, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }

        [TestMethod]
        public void DeleteOldFiles_UndeletableFile_DoesNotAbortTheLoop()
        {
            if (!CanTestUnixPermissions()) Assert.Inconclusive("needs a non-root unix user");
            var tail = new WebTelemetryFileTail(_base);
            var sub = Path.Combine(_dir, "ro");
            Directory.CreateDirectory(sub);
            var subBase = Path.Combine(sub, "first-minute.ndjson");
            var subTail = new WebTelemetryFileTail(subBase);
            File.WriteAllText(subBase + ".2026-11-01", "x\n");
            File.SetUnixFileMode(sub, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            try
            {
                Assert.AreEqual(0, subTail.DeleteOldFiles(Now));
                Assert.IsTrue(File.Exists(subBase + ".2026-11-01"));
            }
            finally
            {
                File.SetUnixFileMode(sub, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        [TestMethod]
        public void DeleteOldFiles_OnlyDatedSiblingsOlderThan7Days()
        {
            var tail = new WebTelemetryFileTail(_base);
            var names = new[]
            {
                "first-minute.ndjson.2026-12-01", "first-minute.ndjson.2026-12-02", "first-minute.ndjson.2026-12-08",
                "first-minute.ndjson.2026-12-09", "first-minute.ndjson", "first-minute.ndjson.2026-12-01.bak",
                "other.2026-11-01",
            };
            foreach (var n in names) File.WriteAllText(Path.Combine(_dir, n), "x\n");

            var deleted = tail.DeleteOldFiles(new DateTime(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc));

            Assert.AreEqual(1, deleted);
            Assert.IsFalse(File.Exists(Path.Combine(_dir, "first-minute.ndjson.2026-12-01")));
            foreach (var n in names.Skip(1)) Assert.IsTrue(File.Exists(Path.Combine(_dir, n)), n);
        }
    }
}
