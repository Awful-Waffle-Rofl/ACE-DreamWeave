using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;

using ACE.Server.QuestTracker;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using static ACE.Server.Tests.QuestTracker.Gd;

namespace ACE.Server.Tests.QuestTracker
{
    /// <summary>
    /// v1 to v7 sessions are sent exactly what they were sent before kill tasks (v8) existed. The expected digests were recorded from the feed
    /// BEFORE the v8 code, over this script of kills, takes, turn-ins, requests, a kill-switch flip and a reload. Do not re-record them from
    /// current code: a change here is a change a released client sees.
    /// </summary>
    [TestClass]
    public class QuestTrackerFeedV8ParityTests
    {
        private static QuestGuideCatalog Script() => Catalog(
            Guide("ParityHunt", new[]
            {
                Step("start", Stamp("ParityCount"), npc: 5),
                Step("kill", Count("ParityCount", 3)),
                Step("return", Stamp("ParityWait"), npc: 5),
            }, Stamp("ParityWait"), levelRec: 10, giver: new QuestGuideGiver(5, "Parity Hunter")),
            Guide("ParityGolem", new[] { Step("kill", Count("ParityGolemDead", 2)), Step("return", Item(900)) }, AllSteps(), killTask: true),
            Guide("ParityOther", new[] { Step("talk", Stamp("ParityTalked")), Step("end", Stamp("ParityOtherDone")) }));

        private static string Run(uint version)
        {
            var facts = new FakeTrackerFacts();
            var rig = new FeedRig(facts: facts) { Catalog = Script() };
            facts.WorldRow("ParityWait", -1, 100).WorldRow("ParityCount", 3, 0);
            rig.Feed.SetClientVersion(version);

            void Quest(string name, int solves)
            {
                facts.Stamp(name, solves);
                rig.Feed.OnQuestChanged(name);
                rig.Tick(250);
            }

            void Request(QuestTrackerOp op, string id = "", ushort page = 0)
            {
                rig.Feed.HandleRequest(new QuestTrackerRequest(op, page, id, 0, 0));
                rig.Tick(250);
            }

            rig.Tick();
            Request(QuestTrackerOp.Track, "ParityHunt");
            Quest("ParityCount", 0);
            Quest("ParityCount", 2);
            Quest("ParityCount", 3);
            Quest("ParityGolemDead", 2);
            Quest("ParityWait", 1);
            facts.Erase("ParityCount");
            rig.Feed.OnQuestChanged("ParityCount");
            rig.Tick(250);
            Request(QuestTrackerOp.Untrack, "ParityHunt");
            Request(QuestTrackerOp.Random);
            Request(QuestTrackerOp.Log, page: 0);
            Request(QuestTrackerOp.List);
            Request(QuestTrackerOp.Track, "ParityOther");
            Quest("ParityTalked", 1);
            Request(QuestTrackerOp.Untrack);
            facts.Items(900, 1);
            rig.Feed.OnItemChanged(900u);
            rig.Tick(250);
            rig.Enabled = false;
            rig.Tick(250);
            rig.Enabled = true;
            rig.Tick(250);
            rig.Epoch++;
            rig.Tick(250);
            rig.Tick(6000);

            Assert.IsTrue(rig.Sent.Count > 8, "the script sends something");
            Assert.IsTrue(rig.Sent.All(b => b[0] == version && b[4] != 8), $"v{version}: every body is this version's, and none is a kind 8");

            return Convert.ToHexString(SHA256.HashData(rig.Sent.SelectMany(b => BitConverter.GetBytes(b.Length).Concat(b)).ToArray())).Substring(0, 16)
                + ":" + rig.Sent.Count;
        }

        private static readonly string[] Recorded =
        {
            "1A19A50F7BF07709:16",
            "E033B9E6A0B6951F:17",
            "1C55CDBE050F3B8F:19",
            "3BE313F165BE2BE8:19",
            "8AB31B5EA5CC0EF9:19",
            "DAA752DBB3EE805F:19",
            "696F934899D21366:19",
        };

        [TestMethod]
        public void V1ToV7_AreSentTheBytesTheyWereSentBeforeV8()
        {
            var now = Enumerable.Range(1, 7).Select(v => Run((uint)v)).ToArray();

            Assert.AreEqual(string.Join(" ", Recorded), string.Join(" ", now), "NOW=" + string.Join(" ", now));
        }
    }
}
