using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Server.Command.Handlers;
using ACE.Server.Tests.ThreadDungeons;

namespace ACE.Server.Tests
{
    /// <summary>
    /// @reportissue: wire format, limiter, reply text and Discord payload. Pure logic only; the handler's Session and
    /// Player plumbing is not exercised here. Reads no PropertyManager keys.
    /// </summary>
    [TestClass]
    public class ReportIssueCommandTests
    {
        // ---------------- parser ----------------

        [TestMethod]
        public void Parse_V1_HeaderAndDescription()
        {
            var p = ReportIssueParser.Parse("v1|cat=stuck|fps=60|res=1920x1080||I am stuck in a wall");

            Assert.AreEqual("stuck", p.Category);
            Assert.AreEqual("I am stuck in a wall", p.Description);
            CollectionAssert.AreEqual(new[] { "fps=60", "res=1920x1080" }, p.Diagnostics.Select(d => d.Key + "=" + d.Value).ToArray());
        }

        [TestMethod]
        public void Parse_V1_DescriptionMayContainPipesAndDoublePipes()
        {
            var p = ReportIssueParser.Parse("v1|cat=bug||a | b || c |||d");

            Assert.AreEqual("a | b || c |||d", p.Description);
        }

        [TestMethod]
        public void Parse_V1_ValueSplitsOnFirstEquals()
        {
            var p = ReportIssueParser.Parse("v1|cat=bug|ua=a=b=c||long enough description");

            Assert.AreEqual("a=b=c", p.Diagnostics.Single().Value);
        }

        [TestMethod]
        public void Parse_Plain_IsWholeDescription_CategoryOther_NoDiagnostics()
        {
            var p = ReportIssueParser.Parse("  my sword is gone | cat=bug || really  ");

            Assert.AreEqual("my sword is gone | cat=bug || really", p.Description);
            Assert.AreEqual("other", p.Category);
            Assert.AreEqual(0, p.Diagnostics.Count);
        }

        [TestMethod]
        public void Parse_UnknownOrMissingCategory_IsOther()
        {
            Assert.AreEqual("other", ReportIssueParser.Parse("v1|cat=lava||long enough description").Category);
            Assert.AreEqual("other", ReportIssueParser.Parse("v1|fps=1||long enough description").Category);
            Assert.AreEqual("quest", ReportIssueParser.Parse("v1|cat=QUEST||long enough description").Category);
        }

        [TestMethod]
        public void Parse_AllCategoriesAccepted()
        {
            foreach (var c in new[] { "bug", "stuck", "graphics", "performance", "disconnect", "quest", "other" })
                Assert.AreEqual(c, ReportIssueParser.Parse($"v1|cat={c}||long enough description").Category);
        }

        [TestMethod]
        public void Parse_HostileHeaderFields_AreDroppedOrSanitised()
        {
            var p = ReportIssueParser.Parse("v1|cat=bug|BAD KEY=x|toolongkey_toolongkey=x|noequals|=empty|ok=line1\nline2\u0007|dup=1|dup=2||long enough description");

            var d = p.Diagnostics.ToDictionary(x => x.Key, x => x.Value);
            CollectionAssert.AreEquivalent(new[] { "ok", "dup" }, d.Keys.ToArray());
            Assert.AreEqual("line1 line2", d["ok"]);
            Assert.AreEqual("1", d["dup"]);
        }

        [TestMethod]
        public void Parse_TooManyKeys_KeepsFirstTwenty()
        {
            var header = string.Join("|", Enumerable.Range(0, 30).Select(i => $"k{i}=v"));
            var p = ReportIssueParser.Parse($"v1|cat=bug|{header}||long enough description");

            Assert.AreEqual(20, p.Diagnostics.Count);
            Assert.AreEqual("k0", p.Diagnostics[0].Key);
            Assert.AreEqual("k19", p.Diagnostics[19].Key);
        }

        [TestMethod]
        public void Parse_LongValue_TruncatedTo120()
        {
            var p = ReportIssueParser.Parse("v1|cat=bug|gpu=" + new string('x', 500) + "||long enough description");

            Assert.AreEqual(120, p.Diagnostics.Single().Value.Length);
        }

        [TestMethod]
        public void Parse_LongDescription_TruncatedTo997PlusEllipsis()
        {
            var p = ReportIssueParser.Parse(new string('a', 1500));

            Assert.AreEqual(1000, p.Description.Length);
            Assert.IsTrue(p.Description.EndsWith("..."));
            Assert.AreEqual(997, p.Description.TrimEnd('.').Length);
        }

        [TestMethod]
        public void Parse_ExactlyAThousand_NotTruncated()
        {
            Assert.AreEqual(1000, ReportIssueParser.Parse(new string('a', 1000)).Description.Length);
        }

        [TestMethod]
        public void Parse_V1_NoDoublePipe_HasNoDescription()
        {
            Assert.AreEqual("", ReportIssueParser.Parse("v1|cat=bug|fps=1").Description);
            Assert.AreEqual("", ReportIssueParser.Parse("v1|").Description);
            Assert.AreEqual("hello there friend", ReportIssueParser.Parse("v1||hello there friend").Description);
        }

        [TestMethod]
        public void Parse_NullAndEmpty()
        {
            Assert.AreEqual("", ReportIssueParser.Parse(null).Description);
            Assert.AreEqual("", ReportIssueParser.Parse("   ").Description);
        }

        // ---------------- limiter ----------------

        private sealed class Clock
        {
            public DateTime Now = new DateTime(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);
        }

        [TestMethod]
        public void Limiter_Cooldown_ReportsCeilingOfRemainingSeconds()
        {
            var c = new Clock();
            var l = new ReportIssueLimiter(() => c.Now);

            Assert.AreEqual(ReportIssueLimiter.Verdict.Allowed, l.Check(1, 60, 10, out _));
            l.Record(1);

            c.Now = c.Now.AddSeconds(20.5);
            Assert.AreEqual(ReportIssueLimiter.Verdict.Cooldown, l.Check(1, 60, 10, out var rem));
            Assert.AreEqual(40, rem);

            c.Now = c.Now.AddSeconds(39.4);
            Assert.AreEqual(ReportIssueLimiter.Verdict.Cooldown, l.Check(1, 60, 10, out rem));
            Assert.AreEqual(1, rem);

            c.Now = c.Now.AddSeconds(1);
            Assert.AreEqual(ReportIssueLimiter.Verdict.Allowed, l.Check(1, 60, 10, out _));
        }

        [TestMethod]
        public void Limiter_DailyCap_RollingWindow()
        {
            var c = new Clock();
            var l = new ReportIssueLimiter(() => c.Now);

            for (var i = 0; i < 3; i++)
            {
                Assert.AreEqual(ReportIssueLimiter.Verdict.Allowed, l.Check(1, 0, 3, out _));
                l.Record(1, 3);
                c.Now = c.Now.AddMinutes(1);
            }

            Assert.AreEqual(ReportIssueLimiter.Verdict.DailyLimit, l.Check(1, 0, 3, out _));

            // The first report (sent at t0) is still inside the window one second before t0+24h, and ages out at t0+24h.
            // Clock now is t0+3min.
            c.Now = c.Now.AddHours(24).AddMinutes(-3).AddSeconds(-1);
            Assert.AreEqual(ReportIssueLimiter.Verdict.DailyLimit, l.Check(1, 0, 3, out _));
            c.Now = c.Now.AddSeconds(1);
            Assert.AreEqual(ReportIssueLimiter.Verdict.Allowed, l.Check(1, 0, 3, out _));
        }

        [TestMethod]
        public void Limiter_AccountsAreIndependent()
        {
            var c = new Clock();
            var l = new ReportIssueLimiter(() => c.Now);

            l.Record(1);

            Assert.AreEqual(ReportIssueLimiter.Verdict.Cooldown, l.Check(1, 60, 10, out _));
            Assert.AreEqual(ReportIssueLimiter.Verdict.Allowed, l.Check(2, 60, 10, out _));
        }

        [TestMethod]
        public void Limiter_CheckAloneDoesNotCount()
        {
            var c = new Clock();
            var l = new ReportIssueLimiter(() => c.Now);

            for (var i = 0; i < 5; i++)
                Assert.AreEqual(ReportIssueLimiter.Verdict.Allowed, l.Check(1, 60, 1, out _));
        }

        // ---------------- Execute (decision logic) ----------------

        private static IssueReport Stub(ParsedIssueReport p) => new IssueReport { Id = "R-ABCDE", Category = p.Category, Description = p.Description };

        [TestMethod]
        public void Execute_Disabled_DoesNotRecord()
        {
            var l = new ReportIssueLimiter();
            var r = ReportIssueCommands.Execute(l, false, 60, 10, 1, "this is long enough", Stub, out var report);

            Assert.AreEqual(ReportIssueCommandText.DisabledText, r);
            Assert.IsNull(report);
            Assert.AreEqual(ReportIssueLimiter.Verdict.Allowed, l.Check(1, 60, 10, out _));
        }

        [TestMethod]
        public void Execute_TooShort_RefusedAndNotCounted()
        {
            var l = new ReportIssueLimiter();
            var r = ReportIssueCommands.Execute(l, true, 60, 10, 1, "short", Stub, out var report);

            Assert.AreEqual(ReportIssueCommandText.TooShortText, r);
            Assert.IsNull(report);
            Assert.AreEqual(ReportIssueCommandText.TooShortText, ReportIssueCommands.Execute(l, true, 60, 10, 1, "", Stub, out _));
            Assert.AreEqual(ReportIssueLimiter.Verdict.Allowed, l.Check(1, 60, 10, out _));
        }

        [TestMethod]
        public void Execute_Success_ThenCooldown()
        {
            var l = new ReportIssueLimiter();

            var r = ReportIssueCommands.Execute(l, true, 60, 10, 1, "my character is stuck in the wall", Stub, out var report);
            Assert.AreEqual("[ISSUE] Report R-ABCDE sent. Thank you!", r);
            Assert.IsNotNull(report);

            r = ReportIssueCommands.Execute(l, true, 60, 10, 1, "my character is stuck in the wall", Stub, out report);
            Assert.IsNull(report);
            StringAssert.Matches(r, new Regex(@"^\[ISSUE\] You are sending reports too quickly\. Try again in \d+ seconds\.$"));
        }

        [TestMethod]
        public void Execute_DailyLimit()
        {
            var c = new Clock();
            var l = new ReportIssueLimiter(() => c.Now);

            ReportIssueCommands.Execute(l, true, 0, 1, 1, "first report is long enough", Stub, out _);
            var r = ReportIssueCommands.Execute(l, true, 0, 1, 1, "second report is long enough", Stub, out var report);

            Assert.AreEqual(ReportIssueCommandText.DailyLimitText, r);
            Assert.IsNull(report);
        }

        [TestMethod]
        public void Execute_ThrowingBuild_SpendsNoQuota()
        {
            var l = new ReportIssueLimiter();

            Assert.Throws<InvalidOperationException>(() =>
                ReportIssueCommands.Execute(l, true, 60, 1, 1, "long enough description", p => throw new InvalidOperationException(), out _));

            Assert.AreEqual(ReportIssueLimiter.Verdict.Allowed, l.Check(1, 60, 1, out _));
            Assert.AreEqual(0, l.TrackedEntries(1));
        }

        [TestMethod]
        public void Limiter_Record_PrunesAndStaysBounded_WhenLimitsAreZero()
        {
            var c = new Clock();
            var l = new ReportIssueLimiter(() => c.Now);

            for (var i = 0; i < 25 * 60; i++)
            {
                l.Record(1, 0);
                c.Now = c.Now.AddMinutes(1);
                Assert.IsTrue(l.TrackedEntries(1) <= 1);
            }
        }

        [TestMethod]
        public void Limiter_Record_CapsAtDailyLimit()
        {
            var c = new Clock();
            var l = new ReportIssueLimiter(() => c.Now);

            for (var i = 0; i < 50; i++)
                l.Record(1, 5);

            Assert.AreEqual(5, l.TrackedEntries(1));
        }

        [TestMethod]
        public void Limiter_CheckDropsEmptiedAccountEntry()
        {
            var c = new Clock();
            var l = new ReportIssueLimiter(() => c.Now);

            l.Record(1, 10);
            c.Now = c.Now.AddHours(25);
            Assert.AreEqual(ReportIssueLimiter.Verdict.Allowed, l.Check(1, 0, 10, out _));
            Assert.AreEqual(0, l.TrackedEntries(1));
        }

        // ---------------- reply text (wire contract) ----------------

        [TestMethod]
        public void ReplyText_ExactStrings()
        {
            Assert.AreEqual("[ISSUE] Issue reports are turned off on this server.", ReportIssueCommandText.DisabledText);
            Assert.AreEqual("[ISSUE] You have reached today's report limit. Please post on Discord instead.", ReportIssueCommandText.DailyLimitText);
            Assert.AreEqual("[ISSUE] Please describe the issue (at least 10 characters).", ReportIssueCommandText.TooShortText);
            Assert.AreEqual("[ISSUE] You are sending reports too quickly. Try again in 7 seconds.", ReportIssueCommandText.Cooldown(7));
            Assert.AreEqual("[ISSUE] Report R-K7M2Q sent. Thank you!", ReportIssueCommandText.Sent("R-K7M2Q"));
        }

        [TestMethod]
        public void NewId_MatchesWebClientSuccessRegexAndAlphabet()
        {
            var rx = new Regex(@"^\[ISSUE\] Report (R-[A-Z0-9]{4,8}) sent\. Thank you!$");

            for (var i = 0; i < 500; i++)
            {
                var id = ReportIssueBuilder.NewId();
                Assert.AreEqual(7, id.Length);
                Assert.IsTrue(id.Substring(2).All(ch => ReportIssueBuilder.IdAlphabet.Contains(ch)), id);
                Assert.IsTrue(rx.IsMatch(ReportIssueCommandText.Sent(id)), id);
            }

            Assert.AreEqual("ABCDEFGHJKMNPQRSTUVWXYZ23456789", ReportIssueBuilder.IdAlphabet);
        }

        // ---------------- payload ----------------

        private static IssueReport Sample(string description = "Stuck in a wall near the lifestone", string name = "Bob")
        {
            return new IssueReport
            {
                Id = "R-ABCDE",
                Category = "stuck",
                Description = description,
                Diagnostics = new List<KeyValuePair<string, string>> { new("fps", "60"), new("res", "1920x1080") },
                CharacterName = name,
                AccountName = "bobacct",
                AccountId = 42,
                CharacterGuid = "0x50000001",
                Level = "120",
                Location = "0x01F50262 [39.0 -118.0 6.0] 1 0 0 0",
                Landblock = "0x01F5",
                Realm = "1 (instance 0x00010000)",
                PkStatus = "NPK",
                Vitals = "HP 10/10, Stam 5/5, Mana 3/3",
                OnlineTime = "1h 2m",
                UtcTime = new DateTime(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc),
                Build = "1.77.4778",
            };
        }

        private static JsonElement Payload(IssueReport r) => JsonDocument.Parse(ReportIssueBuilder.BuildPayload(r)).RootElement;

        [TestMethod]
        public void Payload_Shape()
        {
            var root = Payload(Sample());

            Assert.AreEqual("R-ABCDE Stuck: Stuck in a wall near the lifestone", root.GetProperty("thread_name").GetString());
            Assert.AreEqual(0, root.GetProperty("allowed_mentions").GetProperty("parse").GetArrayLength());

            var embed = root.GetProperty("embeds")[0];
            Assert.AreEqual("R-ABCDE - Stuck - Bob", embed.GetProperty("title").GetString());
            Assert.AreEqual("Stuck in a wall near the lifestone", embed.GetProperty("description").GetString());

            var names = embed.GetProperty("fields").EnumerateArray().Select(f => f.GetProperty("name").GetString()).ToArray();
            CollectionAssert.AreEqual(new[] { "Location", "Character", "Session", "Client" }, names);
            Assert.AreEqual("fps: 60\nres: 1920x1080", embed.GetProperty("fields")[3].GetProperty("value").GetString());
        }

        [TestMethod]
        public void Payload_NoDiagnostics_OmitsClientField()
        {
            var r = Sample();
            r.Diagnostics.Clear();

            var names = Payload(r).GetProperty("embeds")[0].GetProperty("fields").EnumerateArray().Select(f => f.GetProperty("name").GetString()).ToArray();
            CollectionAssert.AreEqual(new[] { "Location", "Character", "Session" }, names);
        }

        [TestMethod]
        public void Payload_ThreadName_MaxLength_SingleLine()
        {
            var r = Sample(new string('x', 400) + "\nsecond line");
            r.CharacterName = new string('n', 400);

            var name = Payload(r).GetProperty("thread_name").GetString();

            Assert.IsTrue(name.Length <= 100, name.Length.ToString());
            Assert.IsFalse(name.Contains('\n'));

            var multi = Payload(Sample("line one\nline two\n\nline three")).GetProperty("thread_name").GetString();
            Assert.AreEqual("R-ABCDE Stuck: line one line two line three", multi);
        }

        [TestMethod]
        public void Payload_Caps_TitleFieldsAndTotal()
        {
            var r = Sample(new string('d', 1000), new string('n', 600));
            r.Location = new string('L', 3000);
            r.Diagnostics = Enumerable.Range(0, 20).Select(i => new KeyValuePair<string, string>("key" + i, new string('v', 120))).ToList();

            var embed = Payload(r).GetProperty("embeds")[0];

            Assert.IsTrue(embed.GetProperty("title").GetString().Length <= 256);
            Assert.IsTrue(embed.GetProperty("description").GetString().Length <= 4096);

            var total = embed.GetProperty("title").GetString().Length + embed.GetProperty("description").GetString().Length;
            foreach (var f in embed.GetProperty("fields").EnumerateArray())
            {
                var v = f.GetProperty("value").GetString();
                Assert.IsTrue(v.Length <= 1024);
                total += f.GetProperty("name").GetString().Length + v.Length;
            }

            Assert.IsTrue(total <= 6000, total.ToString());
        }

        [TestMethod]
        public void Payload_OverTotalCap_CutsClientBeforeDescription()
        {
            var r = Sample(new string('d', 1000));
            r.Location = new string('L', 1024);
            r.AccountName = new string('a', 400);
            r.Diagnostics = Enumerable.Range(0, 20).Select(i => new KeyValuePair<string, string>("key" + i, new string('v', 120))).ToList();

            var embed = Payload(r).GetProperty("embeds")[0];

            Assert.AreEqual(1000, embed.GetProperty("description").GetString().Length, "description must survive when Client can absorb the overflow");
        }

        [TestMethod]
        public void Payload_EveryoneStaysText_AndMentionsDisarmed()
        {
            var json = ReportIssueBuilder.BuildPayload(Sample("@everyone <@123> look at this bug please"));
            var root = JsonDocument.Parse(json).RootElement;

            Assert.AreEqual("@everyone <@123> look at this bug please", root.GetProperty("embeds")[0].GetProperty("description").GetString());
            Assert.AreEqual(0, root.GetProperty("allowed_mentions").GetProperty("parse").GetArrayLength());
            Assert.IsFalse(root.TryGetProperty("content", out _), "no top-level content: nothing outside the embed can ping");
        }

        [TestMethod]
        public void LogLine_StartsWithIssueIdAndIsSingleLine()
        {
            var line = ReportIssueBuilder.BuildLogLine(Sample("two\nlines of text"));

            StringAssert.StartsWith(line, "[ISSUE] R-ABCDE");
            Assert.IsFalse(line.Contains('\n'));
            StringAssert.Contains(line, "Bob");
            StringAssert.Contains(line, "bobacct");
            StringAssert.Contains(line, "cat=stuck");
            StringAssert.Contains(line, "two lines of text");
        }

        // ---------------- slash rewrite ----------------

        [DataTestMethod]
        [DataRow("/reportissue", true)]
        [DataRow("/reportissue my sword is gone", true)]
        [DataRow("/REPORTISSUE v1|cat=bug||text text text", true)]
        [DataRow("/reportissue\tfoo", false)]
        [DataRow("/reportissues", false)]
        [DataRow("/reportissuex foo", false)]
        [DataRow("reportissue foo", false)]
        [DataRow("@reportissue foo", false)]
        [DataRow("", false)]
        [DataRow(null, false)]
        public void IsReportIssueSlashCommand(string message, bool expected)
        {
            Assert.AreEqual(expected, ReportIssueCommands.IsReportIssueSlashCommand(message));
        }

        [TestMethod]
        public void Wiring_SlashIntercept_RunsBeforeTheAtBranch()
        {
            var talk = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/Network/GameAction/Actions/GameActionTalk.cs"),
                "public static void Handle(ClientMessage clientMessage, Session session)");

            var intercept = talk.IndexOf("ReportIssueCommands.IsReportIssueSlashCommand(message)", StringComparison.Ordinal);
            var atBranch = talk.IndexOf("if (message.StartsWith(\"@\"))", StringComparison.Ordinal);

            Assert.IsTrue(intercept > 0, "GameActionTalk does not intercept /reportissue");
            Assert.IsTrue(atBranch > intercept, $"intercept={intercept} atBranch={atBranch}: the rewrite must precede the @ branch");
        }

        [TestMethod]
        public void Wiring_HandlerRequestsRawText()
        {
            var attr = typeof(ReportIssueCommands).GetMethod("HandleReportIssue")
                .GetCustomAttributes(typeof(ACE.Server.Command.CommandHandlerAttribute), false)
                .Cast<ACE.Server.Command.CommandHandlerAttribute>().Single();

            Assert.IsTrue(attr.IncludeRaw, "the description must arrive unsplit via IncludeRaw");
            Assert.AreEqual("reportissue", attr.Command);
        }
    }
}
