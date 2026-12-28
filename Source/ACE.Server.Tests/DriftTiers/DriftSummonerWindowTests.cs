using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

using ACE.Server.DriftTiers;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>
    /// The pedestal window (summonerSites[].window): Closed -> Open on a retail death in the site landblock instance, Open ->
    /// Fighting on a summon, Fighting -> Afterglow when the set ends, and the release (timer, master switch off, store reload,
    /// unloaded anchor, Reset) that happens exactly once and hands its effects back to the caller. A fake clock, fake handles,
    /// and a fresh DriftTierEventLock and DriftSignalHold per test (never the Live singletons).
    /// </summary>
    [TestClass]
    public class DriftSummonerWindowTests
    {
        internal const uint CuratorWcid = 51992;
        internal const uint SiteCell = 0x59540141;
        internal const ushort SiteLandblock = 0x5954;
        internal const uint Watcher = 0x7595418A;
        internal const string Wave1 = "TormentWave1";
        internal const string Door = "ClosePortalDoor";

        private sealed class Member
        {
            public bool Destroyed;
            public bool Dead;

            public void Kill() => Dead = true;

            public void Remove()
            {
                Dead = true;
                Destroyed = true;
            }
        }

        private DateTime t0;
        private DateTime now;
        private bool enabled;
        private bool anchorLoaded;
        private object anchor;
        private DriftTierEventLock lk;
        private DriftSignalHold hold;
        private List<string> stopped;
        private List<string> started;
        private HashSet<string> eventsOn;
        private DriftSummoner s;
        private DriftTierStore store;
        private Member egg;
        private Member pedestal;

        [TestInitialize]
        public void Setup()
        {
            t0 = new DateTime(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc);
            now = t0;
            enabled = true;
            anchorLoaded = true;
            anchor = new object();
            lk = new DriftTierEventLock();
            hold = new DriftSignalHold();
            stopped = new List<string>();
            started = new List<string>();
            eventsOn = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            egg = new Member();
            pedestal = new Member();

            s = new DriftSummoner(new DriftSummonerEnvironment
            {
                Now = () => now,
                Enabled = () => enabled,
                MemberDestroyed = h => h is not Member m || m.Destroyed,
                MemberDead = h => h is not Member m || m.Dead || m.Destroyed,
                LastDamagedAt = _ => null,
                IsEventOn = e => eventsOn.Contains(e),
                StopEvent = e => stopped.Add(e),
                StartEvent = e => started.Add(e),
                EventLock = lk,
                SignalHold = hold,
                AnchorLoaded = _ => anchorLoaded,
            });

            store = StoreOf(Curator());
        }

        // ---- data --------------------------------------------------------------------------------------------------

        internal static JsonObject Point(uint cell, double x, double y, double z) => new JsonObject { ["cell"] = cell, ["x"] = x, ["y"] = y, ["z"] = z };

        /// <summary>A curator-like summoner-only tier: one site in 0x5954 with a 51992/300 window, idle 0 (TTL is the only set timer).</summary>
        internal static JsonObject Curator(bool enabled = true)
        {
            return new JsonObject
            {
                ["version"] = 1,
                ["id"] = "curator",
                ["displayName"] = "The Drifted Curator",
                ["enabled"] = enabled,
                ["minPlayerTargetLevel"] = 250,
                ["summonerSites"] = new JsonArray(new JsonObject
                {
                    ["siteId"] = "sanctum",
                    ["position"] = Point(SiteCell, 10, 10, 0),
                    ["bossWcid"] = 1008752, ["bossLevel"] = 500, ["bossDisplayLevel"] = 800,
                    ["addWcid"] = 1008753, ["addCount"] = 4, ["addLevel"] = 475,
                    ["tetherRadius"] = 30, ["ttlSeconds"] = 3600, ["rearmSeconds"] = 0, ["idleDespawnSeconds"] = 0,
                    ["window"] = new JsonObject
                    {
                        ["openOnDeathOfWcid"] = CuratorWcid,
                        ["openSeconds"] = 300,
                        ["eggPosition"] = Point(SiteCell, 12, 10, 0),
                        ["pedestalPosition"] = Point(SiteCell, 12, 10, 0),
                        ["holdEvents"] = new JsonArray(Wave1),
                        ["holdSignals"] = new JsonArray(Door),
                    },
                }),
            };
        }

        internal static JsonObject Window(JsonObject tier) => tier["summonerSites"].AsArray()[0]["window"].AsObject();

        internal static DriftTierStore StoreOf(JsonObject tier)
        {
            var st = DriftTierStore.Parse(new[] { ("curator.json", tier.ToJsonString()) });
            Assert.AreEqual(0, st.Diagnostics.Count, string.Join("; ", st.Diagnostics));
            return st;
        }

        private DriftSummonerSiteMatch Match()
        {
            var tier = store.Get("curator");
            return new DriftSummonerSiteMatch(tier, tier.SummonerSites[0], 0);
        }

        // ---- steps -------------------------------------------------------------------------------------------------

        private IReadOnlyList<DriftWindowOpening> Die(uint wcid = CuratorWcid, uint cell = SiteCell, uint instance = 0)
            => s.OnRetailDeath(store, wcid, cell, instance, anchor);

        /// <summary>Opens the window in instance 0 and attaches the egg and pedestal.</summary>
        private DriftWindowOpening Open()
        {
            var o = Die().Single();
            Assert.IsTrue(s.AttachFixtures("curator", "sanctum", 0, o.Generation, egg, pedestal));
            return o;
        }

        private DriftSummonDecision Use(out long ticket, uint instance = 0)
        {
            var m = Match();
            return s.TryReserve(m, DriftSummonerLogic.BuildPlan(m.Tier, m.Site), out _, out ticket, instance);
        }

        /// <summary>Open, then summon a set of <paramref name="count"/> (boss first); returns the set.</summary>
        private List<Member> Fight(int count = 5)
        {
            Open();
            Assert.AreEqual(DriftSummonDecision.Summon, Use(out var ticket));
            var set = Enumerable.Range(0, count).Select(_ => new Member()).ToList();
            Assert.IsTrue(s.Complete("curator", "sanctum", ticket, set.Cast<object>().ToList(), 0, out var fx));
            CollectionAssert.AreEqual(new object[] { egg, pedestal }, fx.ToList());
            return set;
        }

        private DriftWindowTick TickAt(double secondsAfterT0)
        {
            now = t0.AddSeconds(secondsAfterT0);
            return s.TickWindowsAt(now);
        }

        private DriftWindowState State(uint instance = 0) => s.WindowStateOf("curator", "sanctum", instance);

        private void AssertReleased(DriftWindowTick r, bool expectFixtures)
        {
            Assert.AreEqual(DriftWindowState.Closed, State());
            Assert.IsFalse(lk.IsLocked(Wave1));
            Assert.IsFalse(hold.Any);

            if (expectFixtures)
                CollectionAssert.AreEquivalent(new object[] { egg, pedestal }, r.Despawn.ToList());
        }

        private static void AssertEmpty(DriftWindowTick r)
        {
            Assert.AreEqual(0, r.Despawn.Count, "nothing more to despawn");
            Assert.AreEqual(0, r.Replays.Count, "nothing more to replay");
        }

        // ---- pure rules --------------------------------------------------------------------------------------------

        [TestMethod]
        public void Rules_Transitions()
        {
            Assert.AreEqual(DriftWindowState.Open, DriftSummonerWindowRules.OnRetailDeath(DriftWindowState.Closed));

            foreach (var st in new[] { DriftWindowState.Open, DriftWindowState.Fighting, DriftWindowState.Afterglow })
                Assert.AreEqual(st, DriftSummonerWindowRules.OnRetailDeath(st), $"one fight per kill: {st}");

            Assert.AreEqual(DriftWindowState.Fighting, DriftSummonerWindowRules.OnSummoned(DriftWindowState.Open));
            Assert.AreEqual(DriftWindowState.Closed, DriftSummonerWindowRules.OnSummoned(DriftWindowState.Closed));
            Assert.AreEqual(DriftWindowState.Afterglow, DriftSummonerWindowRules.OnSetEnded(DriftWindowState.Fighting));
            Assert.AreEqual(DriftWindowState.Open, DriftSummonerWindowRules.OnSetEnded(DriftWindowState.Open));

            var at = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            Assert.IsFalse(DriftSummonerWindowRules.Expired(DriftWindowState.Open, at, at.AddTicks(-1)));
            Assert.IsTrue(DriftSummonerWindowRules.Expired(DriftWindowState.Open, at, at));
            Assert.IsTrue(DriftSummonerWindowRules.Expired(DriftWindowState.Afterglow, at, at));
            Assert.IsFalse(DriftSummonerWindowRules.Expired(DriftWindowState.Fighting, at, at.AddDays(1)));
            Assert.IsFalse(DriftSummonerWindowRules.Expired(DriftWindowState.Closed, at, at.AddDays(1)));
            Assert.IsFalse(DriftSummonerWindowRules.Expired(DriftWindowState.Open, null, at));
        }

        // ---- open ----------------------------------------------------------------------------------------------------

        [TestMethod]
        public void RetailDeath_InTheSiteLandblock_Opens()
        {
            var openings = Die();

            Assert.AreEqual(1, openings.Count);
            Assert.AreEqual("curator", openings[0].TierId);
            Assert.AreEqual("sanctum", openings[0].SiteId);
            Assert.AreEqual(0u, openings[0].Instance);
            Assert.AreEqual(12f, openings[0].EggPosition.X);
            Assert.AreEqual(DriftWindowState.Open, State());
            Assert.IsTrue(lk.IsLocked(Wave1));
            CollectionAssert.Contains(stopped, Wave1);
            CollectionAssert.AreEqual(new[] { DriftWindowKeys.Holder("curator", "sanctum", 0) }, lk.HoldersOf(Wave1).ToList());
            Assert.IsTrue(hold.TryDrop(SiteLandblock, 0, Watcher, Door));
        }

        [TestMethod]
        public void RetailDeath_WrongWcid_WrongLandblock_MasterOff_Draft_DoNothing()
        {
            Assert.AreEqual(0, Die(wcid: 51986).Count, "wrong wcid");
            Assert.AreEqual(0, Die(cell: 0x59550141).Count, "wrong landblock");

            enabled = false;
            Assert.AreEqual(0, Die().Count, "master switch off");
            enabled = true;

            store = StoreOf(Curator(enabled: false));
            Assert.AreEqual(0, Die().Count, "draft tier");

            Assert.AreEqual(DriftWindowState.Closed, State());
            Assert.IsFalse(lk.IsLocked(Wave1));
            Assert.AreEqual(0, stopped.Count);
            Assert.IsFalse(hold.Any);
        }

        [TestMethod]
        public void RetailDeath_OtherInstance_OpensOnlyThatInstance()
        {
            Assert.AreEqual(7u, Die(instance: 7).Single().Instance);

            Assert.AreEqual(DriftWindowState.Open, State(7));
            Assert.AreEqual(DriftWindowState.Closed, State(0));
            Assert.IsTrue(hold.TryDrop(SiteLandblock, 7, Watcher, Door));
            Assert.IsFalse(hold.TryDrop(SiteLandblock, 0, Watcher, Door));
            Assert.AreEqual(DriftSummonDecision.Dormant, Use(out _, 0), "instance 0 has no window");
            Assert.AreEqual(DriftSummonDecision.Summon, Use(out _, 7));
        }

        [TestMethod]
        public void AttachFixtures_StaleGeneration_OrClosed_IsRefused()
        {
            var first = Die().Single();

            TickAt(300);
            Assert.IsFalse(s.AttachFixtures("curator", "sanctum", 0, first.Generation, egg, pedestal), "window closed");

            now = t0.AddSeconds(400);
            var second = Die().Single();
            Assert.AreNotEqual(first.Generation, second.Generation);
            Assert.IsFalse(s.AttachFixtures("curator", "sanctum", 0, first.Generation, egg, pedestal), "an older window's fixtures");
            Assert.IsTrue(s.AttachFixtures("curator", "sanctum", 0, second.Generation, egg, pedestal));
        }

        [TestMethod]
        public void Window_LintRefusals()
        {
            string Refused(Action<JsonObject> breakIt, Func<string, bool> eventExists = null)
            {
                var o = Curator();
                breakIt(o);
                Assert.IsNull(DriftTierStore.ParseFile("curator.json", o.ToJsonString(), out var d, eventExists), "should be dropped");
                return d;
            }

            StringAssert.Contains(Refused(o => Window(o)["eggPosition"] = Point(SiteCell, 25.1, 10, 0)), "summonerSites[0].window.eggPosition");
            StringAssert.Contains(Refused(o => Window(o)["eggPosition"] = Point(0x59550141, 12, 10, 0)), "summonerSites[0].window.eggPosition");
            StringAssert.Contains(Refused(o => Window(o)["pedestalPosition"] = Point(0x59550141, 12, 10, 0)), "summonerSites[0].window.pedestalPosition");
            StringAssert.Contains(Refused(o => Window(o).Remove("pedestalPosition")), "summonerSites[0].window.pedestalPosition");
            StringAssert.Contains(Refused(o => Window(o)["eggPosition"] = Point(0, 12, 10, 0)), "summonerSites[0].window.eggPosition");
            StringAssert.Contains(Refused(o => Window(o)["openSeconds"] = 29), "summonerSites[0].window.openSeconds");
            StringAssert.Contains(Refused(o => Window(o)["openSeconds"] = 3601), "summonerSites[0].window.openSeconds");
            StringAssert.Contains(Refused(o => Window(o)["holdEvents"] = new JsonArray("A@b")), "summonerSites[0].window.holdEvents");
            StringAssert.Contains(Refused(o => Window(o)["holdEvents"] = new JsonArray(" ")), "summonerSites[0].window.holdEvents");
            StringAssert.Contains(Refused(o => Window(o)["holdEvents"] = new JsonArray(Wave1, "tormentwave1")), "summonerSites[0].window.holdEvents");
            StringAssert.Contains(Refused(o => Window(o)["holdSignals"] = new JsonArray(Door, Door)), "summonerSites[0].window.holdSignals");
            StringAssert.Contains(Refused(o => Window(o)["holdSignals"] = new JsonArray("")), "summonerSites[0].window.holdSignals");

            var zero = Refused(o => Window(o)["openOnDeathOfWcid"] = 0);
            StringAssert.Contains(zero, DriftTierStore.PlaceholderWcid);
            StringAssert.Contains(zero, "summonerSites[0].window.openOnDeathOfWcid");

            var unknown = Refused(o => { }, eventExists: n => n == "SomethingElse");
            StringAssert.Contains(unknown, DriftTierStore.UnknownEvent);
            StringAssert.Contains(unknown, Wave1);

            // Positive controls: the good window loads (with the event table), and a draft may carry a 0 wcid.
            var good = DriftTierStore.ParseFile("curator.json", Curator().ToJsonString(), out var d0, n => n == Wave1);
            Assert.IsNotNull(good, d0);
            Assert.AreEqual(CuratorWcid, good.SummonerSites[0].Window.OpenOnDeathOfWcid);
            Assert.AreEqual(300, good.SummonerSites[0].Window.OpenSeconds);
            CollectionAssert.AreEqual(new[] { Door }, good.SummonerSites[0].Window.HoldSignals);

            var draft = Curator(enabled: false);
            Window(draft)["openOnDeathOfWcid"] = 0;
            Assert.IsNotNull(DriftTierStore.ParseFile("curator.json", draft.ToJsonString(), out var d1), d1);

            var edge = Curator();
            Window(edge)["eggPosition"] = Point(SiteCell, 25, 10, 0);
            Assert.IsNotNull(DriftTierStore.ParseFile("curator.json", edge.ToJsonString(), out var d2), "an egg exactly 15 m out is in range: " + d2);
        }

        [TestMethod]
        public void Window_LintRefuses_AddsLingerLongerThanOpenSeconds()
        {
            // The adds outliving the Afterglow would release the hold (door shut, wave 1 restarted) with Drift adds still up.
            var tooLong = Curator();
            tooLong["summonerSites"].AsArray()[0]["addsLingerSeconds"] = 301;
            Assert.IsNull(DriftTierStore.ParseFile("curator.json", tooLong.ToJsonString(), out var d), "should be dropped");
            StringAssert.Contains(d, "summonerSites[0].addsLingerSeconds");
            StringAssert.Contains(d, "window.openSeconds");

            var shortWindow = Curator();
            Window(shortWindow)["openSeconds"] = 30;
            Assert.IsNull(DriftTierStore.ParseFile("curator.json", shortWindow.ToJsonString(), out var d1), "the default 60 s linger outlives a 30 s window");
            StringAssert.Contains(d1, "summonerSites[0].addsLingerSeconds");

            // Positive control: equal is allowed.
            var equal = Curator();
            equal["summonerSites"].AsArray()[0]["addsLingerSeconds"] = 300;
            Assert.IsNotNull(DriftTierStore.ParseFile("curator.json", equal.ToJsonString(), out var d2), d2);
        }

        [TestMethod]
        public void RetailDeath_EventOnAtOpen_RestartsOnRelease()
        {
            eventsOn.Add(Wave1);

            Open();

            Assert.AreEqual(0, started.Count, "nothing restarts while the window holds it");
            AssertEmpty(TickAt(299));

            var r = TickAt(301);

            AssertReleased(r, expectFixtures: true);
            CollectionAssert.AreEqual(new[] { Wave1 }, started, "wave 1 was On when the window locked it: release restarts it");
        }

        [TestMethod]
        public void Abandon_NoEgg_ReleasesAtOnce_RestoringRetail()
        {
            eventsOn.Add(Wave1);
            var o = Die().Single();

            Assert.IsTrue(hold.TryDrop(SiteLandblock, 0, Watcher, Door), "the door is held while Open");
            CollectionAssert.AreEqual(new[] { Wave1 }, stopped, "wave 1 was stopped at open");
            Assert.AreEqual(0, started.Count);

            var r = s.AbandonWindow("curator", "sanctum", 0, o.Generation);

            AssertReleased(r, expectFixtures: false);
            Assert.AreEqual(0, r.Despawn.Count, "no fixtures were attached");
            CollectionAssert.AreEqual(new[] { Wave1 }, started, "wave 1 restarted (it was On at the lock)");
            Assert.AreEqual(new DriftSignalReplay(SiteLandblock, 0, Watcher, Door, anchor), r.Replays.Single(), "the held door signal comes back");

            AssertEmpty(s.AbandonWindow("curator", "sanctum", 0, o.Generation));
            AssertEmpty(TickAt(301));
            CollectionAssert.AreEqual(new[] { Wave1 }, started, "released once");
        }

        [TestMethod]
        public void Abandon_StaleGeneration_OrNotOpen_IsANoOp()
        {
            var o = Die().Single();

            AssertEmpty(s.AbandonWindow("curator", "sanctum", 0, o.Generation + 1));
            AssertEmpty(s.AbandonWindow("curator", "sanctum", 7, o.Generation));
            AssertEmpty(s.AbandonWindow(null, null, 0, 0));
            Assert.AreEqual(DriftWindowState.Open, State());
            Assert.IsTrue(lk.IsLocked(Wave1));

            // Fighting is not Open: an abandon for the same generation does nothing.
            Assert.IsTrue(s.AttachFixtures("curator", "sanctum", 0, o.Generation, egg, pedestal));
            Assert.AreEqual(DriftSummonDecision.Summon, Use(out var ticket));
            Assert.IsTrue(s.Complete("curator", "sanctum", ticket, new object[] { new Member() }, 0, out _));
            AssertEmpty(s.AbandonWindow("curator", "sanctum", 0, o.Generation));
            Assert.AreEqual(DriftWindowState.Fighting, State());
        }

        // ---- the open window lapses ------------------------------------------------------------------------------------

        [TestMethod]
        public void OpenLapse_NoSummon_ReleasesOnce_NoRestartWhenNothingRefused()
        {
            Open();

            AssertEmpty(TickAt(299));
            Assert.AreEqual(DriftWindowState.Open, State());

            var r = TickAt(300);

            AssertReleased(r, expectFixtures: true);
            Assert.AreEqual(0, started.Count, "nothing was refused and wave 1 was off at the lock: no restart");
            Assert.AreEqual(0, r.Replays.Count);

            AssertEmpty(TickAt(301));
            AssertEmpty(TickAt(10000));
            Assert.AreEqual(0, started.Count);
        }

        [TestMethod]
        public void OpenLapse_WithARefusedStart_RestartsWave1_AndReplaysTheDoor()
        {
            Open();

            Assert.IsTrue(lk.TryRefuseStart(Wave1));
            Assert.IsTrue(hold.TryDrop(SiteLandblock, 0, Watcher, Door));

            var r = TickAt(300);

            AssertReleased(r, expectFixtures: true);
            CollectionAssert.AreEqual(new[] { Wave1 }, started);
            Assert.AreEqual(new DriftSignalReplay(SiteLandblock, 0, Watcher, Door, anchor), r.Replays.Single());

            AssertEmpty(TickAt(301));
            CollectionAssert.AreEqual(new[] { Wave1 }, started, "released once");
        }

        [TestMethod]
        public void Open_ExpiryWaitsForAPendingSpawn()
        {
            Open();

            now = t0.AddSeconds(295);
            Assert.AreEqual(DriftSummonDecision.Summon, Use(out var ticket));

            AssertEmpty(TickAt(300));
            Assert.AreEqual(DriftWindowState.Open, State(), "a summon in flight holds the window open");

            now = t0.AddSeconds(305);
            Assert.IsTrue(s.Complete("curator", "sanctum", ticket, new List<object> { new Member() }, 0, out var fx));
            Assert.AreEqual(2, fx.Count);
            Assert.AreEqual(DriftWindowState.Fighting, State());
        }

        // ---- summon --------------------------------------------------------------------------------------------------

        [TestMethod]
        public void Summon_InOpen_GoesFighting_HandsBackFixtures_NoTimer()
        {
            var set = Fight();

            Assert.AreEqual(DriftWindowState.Fighting, State());

            AssertEmpty(TickAt(3000));
            Assert.AreEqual(DriftWindowState.Fighting, State(), "no timer while the set lives");
            Assert.IsTrue(lk.IsLocked(Wave1));
            Assert.IsTrue(hold.TryDrop(SiteLandblock, 0, Watcher, Door));
            Assert.IsTrue(set.All(m => !m.Destroyed));
        }

        [TestMethod]
        public void FailedSpawn_StaysOpen()
        {
            Open();

            Assert.AreEqual(DriftSummonDecision.Summon, Use(out var ticket));
            Assert.IsTrue(s.Complete("curator", "sanctum", ticket, new List<object>(), 0, out var fx));

            Assert.AreEqual(0, fx.Count, "the egg stays for another try");
            Assert.AreEqual(DriftWindowState.Open, State());
            Assert.AreEqual(DriftSummonDecision.Summon, Use(out _));
        }

        [TestMethod]
        public void StaleTicket_HandsBackNothing()
        {
            Open();

            Assert.AreEqual(DriftSummonDecision.Summon, Use(out var ticket));
            Assert.IsFalse(s.Complete("curator", "sanctum", ticket + 1, new List<object> { new Member() }, 0, out var fx));
            Assert.AreEqual(0, fx.Count);
            Assert.AreEqual(DriftWindowState.Open, State());
        }

        [TestMethod]
        public void NotOpen_UseIsDormant()
        {
            var site = Match().Site;

            // Closed
            Assert.AreEqual(DriftSummonDecision.Dormant, Use(out var t1));
            Assert.AreEqual(0, t1);
            Assert.AreEqual(DriftSummonerTextsDef.DisabledOf(site), DriftSummonerLogic.ReplyFor(DriftSummonDecision.Dormant, site, "Ann", TimeSpan.Zero));

            // Fighting: the set is alive, and Busy is checked before the window (the brief's Decide order), so it says busy.
            var set = Fight();
            Assert.AreEqual(DriftSummonDecision.Busy, Use(out _));

            // Afterglow
            foreach (var m in set)
                m.Remove();

            TickAt(10);
            Assert.AreEqual(DriftWindowState.Afterglow, State());
            Assert.AreEqual(DriftSummonDecision.Dormant, Use(out var t2));
            Assert.AreEqual(0, t2);
        }

        [TestMethod]
        public void Dormant_IsCheckedBeforeCooldown()
        {
            Assert.AreEqual(DriftSummonDecision.Dormant, DriftSummonerLogic.Decide(true, true, true, false, t0.AddSeconds(60), t0, out var left, windowOpen: false));
            Assert.AreEqual(TimeSpan.Zero, left);
            Assert.AreEqual(DriftSummonDecision.Busy, DriftSummonerLogic.Decide(true, true, true, true, null, t0, out _, windowOpen: false));
            Assert.AreEqual(DriftSummonDecision.Disabled, DriftSummonerLogic.Decide(true, false, true, false, null, t0, out _, windowOpen: false));
            Assert.AreEqual(DriftSummonDecision.Cooldown, DriftSummonerLogic.Decide(true, true, true, false, t0.AddSeconds(60), t0, out _, windowOpen: true));
        }

        // ---- the set ends: afterglow -----------------------------------------------------------------------------------

        [TestMethod]
        public void BossDown_GoesAfterglow_WithAFreshOpenSeconds()
        {
            var set = Fight();

            set[0].Kill();
            AssertEmpty(TickAt(200));
            Assert.AreEqual(DriftWindowState.Afterglow, State());

            AssertEmpty(TickAt(499));
            Assert.AreEqual(DriftWindowState.Afterglow, State());
            Assert.IsTrue(lk.IsLocked(Wave1), "still held at t0+499");

            var r = TickAt(500);
            AssertReleased(r, expectFixtures: false);
            Assert.AreEqual(0, r.Despawn.Count, "the fixtures went back at the summon");
        }

        [TestMethod]
        public void SetGoneWithoutBossDeath_GoesAfterglow()
        {
            var set = Fight();

            foreach (var m in set)
                m.Destroyed = true;

            TickAt(100);
            Assert.AreEqual(DriftWindowState.Afterglow, State());

            TickAt(399);
            Assert.AreEqual(DriftWindowState.Afterglow, State());
            TickAt(400);
            Assert.AreEqual(DriftWindowState.Closed, State());
        }

        [TestMethod]
        public void AfterglowLapse_ReleasesAndReplays()
        {
            var set = Fight();

            set[0].Kill();
            TickAt(60);
            Assert.IsTrue(lk.TryRefuseStart(Wave1));
            Assert.IsTrue(hold.TryDrop(SiteLandblock, 0, Watcher, Door));

            var r = TickAt(360);

            AssertReleased(r, expectFixtures: false);
            CollectionAssert.AreEqual(new[] { Wave1 }, started);
            Assert.AreEqual(new DriftSignalReplay(SiteLandblock, 0, Watcher, Door, anchor), r.Replays.Single());
            AssertEmpty(TickAt(361));
        }

        [TestMethod]
        public void SecondRetailDeath_InAfterglow_ChangesNothing()
        {
            var set = Fight();

            set[0].Kill();
            TickAt(100);
            Assert.AreEqual(DriftWindowState.Afterglow, State());

            now = t0.AddSeconds(350);
            Assert.AreEqual(0, Die().Count, "one fight per kill");
            Assert.AreEqual(DriftWindowState.Afterglow, State());
            Assert.AreEqual(1, stopped.Count, "no second lock");

            TickAt(400);
            Assert.AreEqual(DriftWindowState.Closed, State(), "the afterglow timer was not refreshed");
        }

        [TestMethod]
        public void SecondRetailDeath_WhileOpenOrFighting_ChangesNothing()
        {
            Open();
            now = t0.AddSeconds(200);
            Assert.AreEqual(0, Die().Count);
            TickAt(300);
            Assert.AreEqual(DriftWindowState.Closed, State(), "the open timer was not refreshed");

            Setup();
            Fight();
            Assert.AreEqual(0, Die().Count);
            Assert.AreEqual(DriftWindowState.Fighting, State());
        }

        // ---- fallbacks ---------------------------------------------------------------------------------------------------

        [TestMethod]
        public void MasterSwitchOff_ReleasesImmediately()
        {
            foreach (var reach in new[] { DriftWindowState.Open, DriftWindowState.Fighting, DriftWindowState.Afterglow })
            {
                Setup();

                if (reach == DriftWindowState.Open)
                    Open();
                else
                {
                    var set = Fight();

                    if (reach == DriftWindowState.Afterglow)
                    {
                        set[0].Kill();
                        TickAt(10);
                    }
                }

                Assert.AreEqual(reach, State());
                Assert.IsTrue(hold.TryDrop(SiteLandblock, 0, Watcher, Door));
                Assert.IsTrue(lk.TryRefuseStart(Wave1));

                enabled = false;
                var r = TickAt(20);

                AssertReleased(r, expectFixtures: reach == DriftWindowState.Open);
                CollectionAssert.AreEqual(new[] { Wave1 }, started, reach.ToString());
                Assert.AreEqual(Door, r.Replays.Single().Signal, reach.ToString());
                AssertEmpty(TickAt(21));
            }
        }

        [TestMethod]
        public void StoreReplaced_WithoutTheTier_Releases()
        {
            var without = new Func<DriftTierStore>[]
            {
                () => DriftTierStore.Empty,
                () => StoreOf(Curator(enabled: false)),
                () =>
                {
                    var o = Curator();
                    o["summonerSites"].AsArray()[0]["siteId"] = "other";
                    return StoreOf(o);
                },
                () =>
                {
                    var o = Curator();
                    o["summonerSites"].AsArray()[0].AsObject().Remove("window");
                    return StoreOf(o);
                },
            };

            for (var i = 0; i < without.Length; i++)
            {
                Setup();
                Open();
                Assert.IsTrue(hold.TryDrop(SiteLandblock, 0, Watcher, Door));

                var r = s.OnStoreReplaced(without[i]());

                AssertReleased(r, expectFixtures: true);
                Assert.AreEqual(1, r.Replays.Count, $"case {i}");
                AssertEmpty(s.OnStoreReplaced(DriftTierStore.Empty));
                AssertEmpty(TickAt(1000));
            }
        }

        [TestMethod]
        public void StoreReplaced_SameTier_Keeps()
        {
            Open();

            AssertEmpty(s.OnStoreReplaced(StoreOf(Curator())));

            Assert.AreEqual(DriftWindowState.Open, State());
            Assert.IsTrue(lk.IsLocked(Wave1));
            Assert.IsTrue(hold.TryDrop(SiteLandblock, 0, Watcher, Door));
        }

        [TestMethod]
        public void AnchorUnloaded_Releases_WithoutReplay()
        {
            Open();
            Assert.IsTrue(hold.TryDrop(SiteLandblock, 0, Watcher, Door));
            Assert.IsTrue(lk.TryRefuseStart(Wave1));

            anchorLoaded = false;
            var r = TickAt(10);

            AssertReleased(r, expectFixtures: true);
            Assert.AreEqual(0, r.Replays.Count, "nobody is there to hear the door");
            CollectionAssert.AreEqual(new[] { Wave1 }, started, "wave 1 is a global event: it still restarts");
            AssertEmpty(TickAt(11));
        }

        [TestMethod]
        public void Reset_ReleasesTheWindow()
        {
            var set = Fight();
            Assert.IsTrue(hold.TryDrop(SiteLandblock, 0, Watcher, Door));

            var alive = s.Reset("curator", "sanctum", out var replays);

            CollectionAssert.AreEquivalent(set.Cast<object>().ToList(), alive.ToList());
            Assert.AreEqual(DriftWindowState.Closed, State());
            Assert.IsFalse(lk.IsLocked(Wave1));
            Assert.AreEqual(new DriftSignalReplay(SiteLandblock, 0, Watcher, Door, anchor), replays.Single());

            Assert.AreEqual(0, s.Reset("curator", "sanctum", out var again).Count);
            Assert.AreEqual(0, again.Count, "released once");
            AssertEmpty(TickAt(1000));
        }

        [TestMethod]
        public void Reset_InOpen_ReturnsTheFixtures()
        {
            Open();

            var alive = s.Reset("curator", "sanctum");

            CollectionAssert.AreEquivalent(new object[] { egg, pedestal }, alive.ToList());
            Assert.AreEqual(DriftWindowState.Closed, State());
            Assert.IsFalse(lk.IsLocked(Wave1));
        }

        [TestMethod]
        public void SiteWithoutAWindow_IsUnchanged()
        {
            var o = Curator();
            o["summonerSites"].AsArray()[0].AsObject().Remove("window");
            store = StoreOf(o);

            Assert.AreEqual(0, Die().Count);
            Assert.AreEqual(DriftWindowState.Closed, State());
            Assert.AreEqual(DriftSummonDecision.Summon, Use(out var ticket), "no window: the egg works as before");
            Assert.IsTrue(s.Complete("curator", "sanctum", ticket, new List<object> { new Member() }, 0, out var fx));
            Assert.AreEqual(0, fx.Count);
            Assert.AreEqual(DriftWindowState.Closed, State());
            AssertEmpty(TickAt(10));
        }
    }
}
