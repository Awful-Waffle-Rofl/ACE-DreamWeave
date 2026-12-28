using System.Collections;
using System.Reflection;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Server.Managers;
using ACE.Server.Tests.ThreadDungeons;

namespace ACE.Server.Tests
{
    /// <summary>
    /// The Issues feed's enqueue gate: QueueIssue is a no-op until BOTH discord_relay_enabled and
    /// discord_webhook_url_issues are set. Mirrors DiscordRelayManagerPvpTests.
    /// </summary>
    [TestClass]
    public class DiscordRelayManagerIssuesTests
    {
        [ClassInitialize]
        public static void ClassSetup(TestContext context)
        {
            DefaultPropertyManager.LoadDefaultProperties();
        }

        private static int IssuesQueueCount()
        {
            var field = typeof(DiscordRelayManager).GetField("issuesChannel", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.IsNotNull(field, "DiscordRelayManager.issuesChannel was not found by reflection - has it been renamed?");

            var channel = field.GetValue(null);
            var queue = (ICollection)channel.GetType().GetProperty("Queue", BindingFlags.Public | BindingFlags.Instance).GetValue(channel);
            return queue.Count;
        }

        private static void Reset()
        {
            PropertyManager.ModifyBool("discord_relay_enabled", false);
            PropertyManager.ModifyString("discord_webhook_url_issues", "");
        }

        [TestMethod]
        public void QueueIssue_EmptyUrl_EnqueuesNothing()
        {
            PropertyManager.ModifyBool("discord_relay_enabled", true);
            PropertyManager.ModifyString("discord_webhook_url_issues", "");
            try
            {
                var before = IssuesQueueCount();
                DiscordRelayManager.QueueIssue("{\"thread_name\":\"x\"}");
                Assert.AreEqual(before, IssuesQueueCount());
            }
            finally { Reset(); }
        }

        [TestMethod]
        public void QueueIssue_RelayEnabledAndUrlConfigured_Enqueues()
        {
            PropertyManager.ModifyBool("discord_relay_enabled", true);
            PropertyManager.ModifyString("discord_webhook_url_issues", "https://discord.com/api/webhooks/1/test");
            try
            {
                var before = IssuesQueueCount();
                DiscordRelayManager.QueueIssue("{\"thread_name\":\"x\"}");
                Assert.AreEqual(before + 1, IssuesQueueCount());
            }
            finally { Reset(); }
        }

        [TestMethod]
        public void QueueIssue_RelayDisabled_EnqueuesNothing_EvenWithUrl()
        {
            PropertyManager.ModifyBool("discord_relay_enabled", false);
            PropertyManager.ModifyString("discord_webhook_url_issues", "https://discord.com/api/webhooks/1/test");
            try
            {
                var before = IssuesQueueCount();
                DiscordRelayManager.QueueIssue("{\"thread_name\":\"x\"}");
                Assert.AreEqual(before, IssuesQueueCount());
            }
            finally { Reset(); }
        }

        [TestMethod]
        public void QueueIssue_BlankPayload_EnqueuesNothing()
        {
            PropertyManager.ModifyBool("discord_relay_enabled", true);
            PropertyManager.ModifyString("discord_webhook_url_issues", "https://discord.com/api/webhooks/1/test");
            try
            {
                var before = IssuesQueueCount();
                DiscordRelayManager.QueueIssue("  ");
                Assert.AreEqual(before, IssuesQueueCount());
            }
            finally { Reset(); }
        }

        [TestMethod]
        public void DrainIssues_PostsEachPayloadSeparately_AtMostMax()
        {
            var queue = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var payloads = new System.Collections.Generic.List<string>();
            for (var i = 0; i < 5; i++)
            {
                var p = "{\"thread_name\":\"R-0000" + i + " Bug: x\",\"n\":" + i + "}";
                payloads.Add(p);
                queue.Enqueue(p);
            }

            var posted = new System.Collections.Generic.List<string>();
            var n = DiscordRelayManager.DrainIssues(queue, posted.Add, 3);

            Assert.AreEqual(3, n);
            CollectionAssert.AreEqual(payloads.GetRange(0, 3), posted, "payloads must be posted byte-identical, unbatched, in order");
            Assert.IsTrue(posted.TrueForAll(p => p.Contains("thread_name")));
            Assert.AreEqual(2, queue.Count);
        }

        [TestMethod]
        public void Flush_UsesDrainIssues_ForTheIssuesChannel()
        {
            var src = PooledLootSourceText.Read("Source/ACE.Server/Managers/DiscordRelayManager.cs");
            var body = PooledLootSourceText.MethodBody(src, "private static void Flush()");

            var branch = body.IndexOf("ReferenceEquals(channel, issuesChannel)", System.StringComparison.Ordinal);
            var batch = body.IndexOf("BuildBatch(channel.Queue)", System.StringComparison.Ordinal);

            Assert.IsTrue(branch > 0, "Flush lost its per-report issues branch");
            Assert.IsTrue(body.IndexOf("DrainIssues(", branch, System.StringComparison.Ordinal) > branch);
            Assert.IsTrue(batch > branch, "the issues branch must come before the batching loop");
        }

        [TestMethod]
        public void Settings_DefaultsOn_AndWebhookIsMarkedSensitive()
        {
            Assert.IsTrue(ACE.Server.Managers.Market.ConfigMetadata.LoadEmbedded().TryGet("discord_webhook_url_issues", out var row));
            Assert.IsTrue(row.Sensitive);

            Assert.IsTrue(DefaultPropertyManager.DefaultBooleanProperties["issue_report_enabled"].Item);
            Assert.AreEqual(60L, DefaultPropertyManager.DefaultLongProperties["issue_report_cooldown_seconds"].Item);
            Assert.AreEqual(10L, DefaultPropertyManager.DefaultLongProperties["issue_report_daily_limit"].Item);
            Assert.AreEqual("", DefaultPropertyManager.DefaultStringProperties["discord_webhook_url_issues"].Item);
        }
    }
}
