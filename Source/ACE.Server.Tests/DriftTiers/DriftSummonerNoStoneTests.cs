using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

using ACE.Server.DriftTiers;
using ACE.Server.Tests.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>
    /// The line told near a watched retail boss whose death brings no stone, because its window is Fighting or in Afterglow (one Drift
    /// fight per retail kill): which states tell, what they say, that it never changes the window, and the live wiring.
    /// </summary>
    [TestClass]
    public class DriftSummonerNoStoneTests
    {
        private const string FightingLine = "The Drift is already open here, so no new stone rises.";

        private sealed class Member
        {
            public bool Dead;
        }

        private DateTime t0;
        private DateTime now;
        private bool enabled;
        private bool tellThrows;
        private object fallen;
        private DriftSummoner s;
        private DriftTierStore store;
        private List<(object At, string Text)> told;

        [TestInitialize]
        public void Setup()
        {
            t0 = new DateTime(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);
            now = t0;
            enabled = true;
            tellThrows = false;
            fallen = new object();
            told = new List<(object, string)>();
            store = DriftSummonerWindowTests.StoreOf(DriftSummonerWindowTests.Curator());

            s = new DriftSummoner(new DriftSummonerEnvironment
            {
                Now = () => now,
                Enabled = () => enabled,
                AnchorLoaded = _ => true,
                MemberDestroyed = _ => false,
                MemberDead = m => m is Member { Dead: true },
                LastDamagedAt = _ => null,
                TellNear = (at, text) =>
                {
                    told.Add((at, text));

                    if (tellThrows)
                        throw new InvalidOperationException("send failed");
                },
            });
        }

        private IReadOnlyList<DriftWindowOpening> Die(object at)
            => s.OnRetailDeath(store, DriftSummonerWindowTests.CuratorWcid, DriftSummonerWindowTests.SiteCell, 0, new object(), at);

        private DriftWindowState State() => s.WindowStateOf("curator", "sanctum", 0);

        /// <summary>Opens the window, summons a set and returns its boss; nothing told so far is kept.</summary>
        private Member Fight()
        {
            var o = Die(fallen).Single(x => x.SiteId == "sanctum");
            Assert.IsTrue(s.AttachFixtures(o.TierId, o.SiteId, o.Instance, o.Generation, new object(), new object()));

            var tier = store.Get("curator");
            var match = new DriftSummonerSiteMatch(tier, tier.SummonerSites[0], 0);
            Assert.AreEqual(DriftSummonDecision.Summon, s.TryReserve(match, DriftSummonerLogic.BuildPlan(match.Tier, match.Site), out _, out var ticket, 0));

            var set = Enumerable.Range(0, 5).Select(_ => new Member()).ToList();
            Assert.IsTrue(s.Complete("curator", "sanctum", ticket, set.Cast<object>().ToList(), 0, out _));
            Assert.AreEqual(DriftWindowState.Fighting, State());
            told.Clear();
            return set[0];
        }

        /// <summary>A fight whose boss fell at <paramref name="second"/>: the window is in Afterglow for 300 s from then.</summary>
        private void Afterglow(int second)
        {
            Fight().Dead = true;
            now = t0.AddSeconds(second);
            s.TickWindowsAt(now);
            Assert.AreEqual(DriftWindowState.Afterglow, State());
            told.Clear();
        }

        [TestMethod]
        public void DeathDuringTheFight_TellsAtTheFallenBoss_AndChangesNothing()
        {
            Fight();

            Assert.AreEqual(0, Die(fallen).Count);

            Assert.AreEqual(1, told.Count, "one line per kill");
            Assert.AreSame(fallen, told[0].At, "told around the boss that just fell");
            Assert.AreEqual(FightingLine, told[0].Text);
            Assert.AreEqual(DriftWindowState.Fighting, State());
        }

        [TestMethod]
        public void DeathInTheAfterglow_TellsTheTimeLeft_AndDoesNotRefreshTheTimer()
        {
            Afterglow(60);
            now = t0.AddSeconds(110);

            Assert.AreEqual(0, Die(fallen).Count);
            Assert.AreEqual("The Drift here is still closing, so no new stone rises. Another kill after 4m 10s will call one.", told.Single().Text);

            // The line's promise: the same timer still runs, and the kill after it does call a stone.
            now = t0.AddSeconds(360);
            s.TickWindowsAt(now);
            Assert.AreEqual(DriftWindowState.Closed, State());
            told.Clear();
            Assert.AreEqual(1, Die(fallen).Count, "a kill after the time told opens the window");
            Assert.AreEqual(0, told.Count);
        }

        [TestMethod]
        public void DeathThatOpensTheWindow_OrFindsItOpen_TellsNothingHere()
        {
            Assert.AreEqual(1, Die(fallen).Count);
            Assert.AreEqual(DriftWindowState.Open, State());
            Assert.AreEqual(0, Die(fallen).Count, "the stone is already standing");
            Assert.AreEqual(0, told.Count);
        }

        [TestMethod]
        public void DeathThatOpensAnotherSite_TellsNothing_BecauseAStoneDoesRise()
        {
            var tier = DriftSummonerWindowTests.Curator();
            var sites = tier["summonerSites"].AsArray();
            var second = JsonNode.Parse(sites[0].ToJsonString()).AsObject();
            second["siteId"] = "annex";
            sites.Add(second);
            store = DriftSummonerWindowTests.StoreOf(tier);

            Fight();
            now = t0.AddSeconds(300);
            s.TickWindowsAt(now);
            Assert.AreEqual(DriftWindowState.Fighting, State(), "the first site still fights");
            Assert.AreEqual(DriftWindowState.Closed, s.WindowStateOf("curator", "annex", 0), "nobody summoned at the second");

            Assert.AreEqual("annex", Die(fallen).Single().SiteId);
            Assert.AreEqual(0, told.Count, "this kill does bring a stone");
        }

        [TestMethod]
        public void AWindowPastItsTimer_NeverSaysZeroSeconds()
        {
            foreach (var left in new[] { 0.0, -0.4, 0.2 })
                StringAssert.Contains(DriftSummoner.NoStoneLine(DriftWindowState.Afterglow, TimeSpan.FromSeconds(left)), "after 1s will", $"{left} s left");
        }

        [TestMethod]
        public void NoFallenObject_OrTheMasterSwitchOff_TellsNothing()
        {
            Fight();

            Die(null);
            Assert.AreEqual(0, told.Count, "nowhere to tell it");

            enabled = false;
            Die(fallen);
            Assert.AreEqual(0, told.Count, "Drift Tiers are off");
        }

        [TestMethod]
        public void ThrowingSend_IsSwallowed()
        {
            Fight();
            tellThrows = true;

            Assert.AreEqual(0, Die(fallen).Count);
            Assert.AreEqual(1, told.Count, "positive control: the send ran");
            Assert.AreEqual(DriftWindowState.Fighting, State());
        }

        [TestMethod]
        public void TheLinesAreSentOutsideTheSummonerLock()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/DriftTiers/DriftSummoner.cs"),
                "public IReadOnlyList<DriftWindowOpening> OnRetailDeath(DriftTierStore store, uint wcid, uint cell, uint instance, object anchor, object fallen = null)");
            var locked = body.IndexOf("lock (sync)", StringComparison.Ordinal);
            Assert.IsTrue(locked >= 0, "found the lock");

            var open = body.IndexOf('{', locked);
            var depth = 0;
            var close = -1;

            for (var i = open; i < body.Length && close < 0; i++)
            {
                if (body[i] == '{') depth++;
                else if (body[i] == '}' && --depth == 0) close = i;
            }

            var tell = body.IndexOf("env.TellNear(", StringComparison.Ordinal);

            Assert.IsTrue(close > open, "found the lock block");
            Assert.IsTrue(tell > close, $"the send ({tell}) comes after the lock block closes ({close})");
        }

        [TestMethod]
        public void LiveHook_PassesTheFallenCreature()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/DriftTiers/DriftSummoner.cs"), "public static void OnCreatureDiedLive(Creature c)");

            Assert.IsTrue(Regex.IsMatch(body, @"Live\.OnRetailDeath\([^;]*,\s*landblock\s*,\s*c\s*\)\s*;"), "the dying creature is where the line is told");
        }

        [TestMethod]
        public void Lines_FitAChatLine_AndSayStone()
        {
            foreach (var line in new[] { DriftSummonerTextsDef.NoStoneFighting, DriftSummonerTextsDef.NoStoneClosing })
            {
                Assert.IsTrue(line.Length <= 255, line);
                StringAssert.Contains(line, "stone");
                Assert.IsTrue(line.All(ch => ch >= 32 && ch < 127), line);
            }
        }
    }
}
