using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

using ACE.Server.DriftTiers;
using ACE.Server.Tests.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>
    /// The line told to the players near a window's Drift Summon Stone as it rises (texts.appeared): the default and per-site
    /// text, {time} = the window's openSeconds, sent once per opening and only when the attach is accepted, and the live wiring.
    /// </summary>
    [TestClass]
    public class DriftSummonerAppearedTests
    {
        private const string Summoner = "Source/ACE.Server/DriftTiers/DriftSummoner.cs";
        private const string DefaultLine = "A Drift Summon Stone rises nearby. It will fade in 5m 00s.";

        private DateTime t0;
        private DateTime now;
        private DriftSummoner s;
        private List<(object At, string Text)> told;
        private bool tellThrows;
        private object egg;
        private object pedestal;

        [TestInitialize]
        public void Setup()
        {
            t0 = new DateTime(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);
            now = t0;
            told = new List<(object, string)>();
            tellThrows = false;
            egg = new object();
            pedestal = new object();

            s = new DriftSummoner(new DriftSummonerEnvironment
            {
                Now = () => now,
                AnchorLoaded = _ => true,
                TellNear = (at, text) =>
                {
                    told.Add((at, text));

                    if (tellThrows)
                        throw new InvalidOperationException("send failed");
                },
            });
        }

        private static DriftTierStore Store(Action<JsonObject> edit = null)
        {
            var tier = DriftSummonerWindowTests.Curator();
            edit?.Invoke(tier);
            return DriftSummonerWindowTests.StoreOf(tier);
        }

        private static JsonObject Site(JsonObject tier) => tier["summonerSites"].AsArray()[0].AsObject();

        private IReadOnlyList<DriftWindowOpening> Die(DriftTierStore store)
            => s.OnRetailDeath(store, DriftSummonerWindowTests.CuratorWcid, DriftSummonerWindowTests.SiteCell, 0, new object());

        private DriftWindowState State() => s.WindowStateOf("curator", "sanctum", 0);

        [TestMethod]
        public void DefaultLine_ToldAtTheStone_WithTheOpenSecondsAsTime()
        {
            var o = Die(Store()).Single();

            Assert.AreEqual(0, told.Count, "nothing is told before the stone is attached");
            Assert.IsTrue(s.AttachAndAnnounce(o, egg, pedestal));

            Assert.AreEqual(1, told.Count);
            Assert.AreSame(egg, told[0].At, "told around the stone");
            Assert.AreEqual(DefaultLine, told[0].Text);
        }

        [TestMethod]
        public void SiteText_ReplacesTheDefault_AndFillsTime()
        {
            var store = Store(t =>
            {
                Site(t)["texts"] = new JsonObject { ["appeared"] = "Hurry: {time}." };
                DriftSummonerWindowTests.Window(t)["openSeconds"] = 90;
            });

            Assert.IsTrue(s.AttachAndAnnounce(Die(store).Single(), egg, pedestal));

            Assert.AreEqual("Hurry: 1m 30s.", told.Single().Text);
        }

        [TestMethod]
        public void AppearedOf_DefaultsWhenTheBlockOrTheFieldIsMissing()
        {
            const string expected = "A Drift Summon Stone rises nearby. It will fade in {time}.";

            Assert.AreEqual(expected, DriftSummonerTextsDef.AppearedOf(new DriftTierSummonerSiteDef()));
            Assert.AreEqual(expected, DriftSummonerTextsDef.AppearedOf(new DriftTierSummonerSiteDef { Texts = new DriftSummonerTextsDef { Busy = "x" } }));
            Assert.AreEqual("y", DriftSummonerTextsDef.AppearedOf(new DriftTierSummonerSiteDef { Texts = new DriftSummonerTextsDef { Appeared = "y" } }));
        }

        [TestMethod]
        public void SentOncePerOpening_AndAgainForTheNextOne()
        {
            var store = Store();
            var first = Die(store).Single();

            Assert.IsTrue(s.AttachAndAnnounce(first, egg, pedestal));
            Assert.IsFalse(s.AttachAndAnnounce(first, new object(), new object()), "the opening already has its stone");
            Assert.AreEqual(0, Die(store).Count, "a second death does not reopen an open window");
            Assert.AreEqual(1, told.Count);

            now = t0.AddSeconds(300);
            s.TickWindowsAt(now);
            Assert.AreEqual(DriftWindowState.Closed, State());

            var second = Die(store).Single();
            Assert.IsFalse(s.AttachAndAnnounce(first, egg, pedestal), "the older generation is refused");
            Assert.AreEqual(1, told.Count);

            Assert.IsTrue(s.AttachAndAnnounce(second, egg, pedestal));
            Assert.AreEqual(2, told.Count);
        }

        [TestMethod]
        public void AbandonedWindow_SendsNothing()
        {
            var o = Die(Store()).Single();
            s.AbandonWindow(o.TierId, o.SiteId, o.Instance, o.Generation);

            Assert.IsFalse(s.AttachAndAnnounce(o, egg, pedestal));
            Assert.AreEqual(0, told.Count);
        }

        [TestMethod]
        public void ThrowingSend_LeavesTheWindowOpenAndTheStoneStanding()
        {
            tellThrows = true;
            var o = Die(Store()).Single();

            Assert.IsTrue(s.AttachAndAnnounce(o, egg, pedestal), "the caller must not destroy the stone");
            Assert.AreEqual(1, told.Count, "the send ran");
            Assert.AreEqual(DriftWindowState.Open, State());

            now = t0.AddSeconds(300);
            CollectionAssert.AreEquivalent(new[] { egg, pedestal }, s.TickWindowsAt(now).Despawn.ToList(), "the fixtures stayed attached until the window ran out");
        }

        [TestMethod]
        public void SiteWithoutAWindow_NeverSends()
        {
            var store = Store(t => Site(t).Remove("window"));

            Assert.AreEqual(0, Die(store).Count);
            Assert.AreEqual(0, told.Count);
        }

        [TestMethod]
        public void SpawnFixtures_AnnouncesOnlyThroughTheAttach_AfterTheStoneEntered()
        {
            var source = PooledLootSourceText.Read(Summoner);
            var spawn = PooledLootSourceText.MethodBody(source, "private static void SpawnFixtures(Landblock landblock, DriftWindowOpening o)");

            var noStone = spawn.IndexOf("if (egg == null)", StringComparison.Ordinal);
            var attach = spawn.IndexOf("Live.AttachAndAnnounce(o, egg, pedestal)", StringComparison.Ordinal);

            Assert.IsTrue(noStone >= 0 && attach > noStone, $"the no-stone return ({noStone}) comes before the attach ({attach})");
            Assert.AreEqual(1, Regex.Matches(spawn, @"AttachAndAnnounce\(").Count, "once per opening");
            Assert.IsFalse(Regex.IsMatch(spawn, @"AttachFixtures\(|TellNear|TellPlayersNear"), "no other attach or send");

            var tell = PooledLootSourceText.MethodBody(source, "private static void TellPlayersNear(object boss, string text)");
            Assert.IsTrue(Regex.IsMatch(tell, @"ChatMessageType\.Broadcast\s*\)\s*,\s*WorldObject\.LocalBroadcastRange"), "the wave text's chat type and range");
        }

        [TestMethod]
        public void PlayerTexts_SayStone_NotEgg()
        {
            var texts = new List<string>
            {
                DriftSummonerTextsDef.DefaultSummoned, DriftSummonerTextsDef.DefaultBusy, DriftSummonerTextsDef.DefaultCooldown,
                DriftSummonerTextsDef.DefaultDisabled, DriftSummonerTextsDef.DefaultAppeared, DriftSummoner.NoSiteLine, DriftSummoner.FailedLine,
            };

            foreach (var text in texts)
                StringAssert.Contains(text.ToLowerInvariant(), "stone", text);

            // Every shipped tier's own lines, so a new tier cannot bring the word back.
            var files = Directory.GetFiles(DriftBossRoomContentTestKit.RepoFile("Content/drift-tiers"), "*.json");
            Assert.IsTrue(files.Length >= 6, $"positive control: {files.Length} tier files");

            foreach (var file in files)
            {
                var name = Path.GetFileName(file);
                var tier = DriftTierStore.ParseFile(name, File.ReadAllText(file), out var d);
                Assert.IsNotNull(tier, $"{name}: {d}");

                foreach (var site in tier.SummonerSites)
                {
                    texts.AddRange(new[]
                    {
                        DriftSummonerTextsDef.SummonedOf(site), DriftSummonerTextsDef.BusyOf(site), DriftSummonerTextsDef.CooldownOf(site),
                        DriftSummonerTextsDef.DisabledOf(site), DriftSummonerTextsDef.AppearedOf(site), site.Reinforcements?.Text ?? "",
                    });
                }
            }

            foreach (var text in texts)
                Assert.IsFalse(Regex.IsMatch(text, @"\begg\b", RegexOptions.IgnoreCase), text);
        }
    }
}
