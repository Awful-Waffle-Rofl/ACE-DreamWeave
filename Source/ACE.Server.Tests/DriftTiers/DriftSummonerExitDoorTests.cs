using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.DriftTiers;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>
    /// summonerSites[].window.exitDoorGuid: when a Fighting window's set ends, for any reason, the door is told to open and to
    /// restart its own close timer, once per set; and Door.OpenAndRestartTimer, which never closes or toggles.
    /// </summary>
    [TestClass]
    public class DriftSummonerExitDoorTests
    {
        private sealed class Member
        {
            public bool Dead;
            public bool Destroyed;
        }

        private DateTime now;
        private bool master;
        private bool anchorLoaded;
        private readonly object anchor = new object();
        private List<(object Anchor, uint Guid)> opened;
        private List<Action> queued;
        private DriftSummoner summoner;
        private DriftTierStore store;
        private List<Member> set;

        [ClassInitialize]
        public static void Init(TestContext _) => TestGameTables.EnsureInitialized(); // a Creature's vitals need the tables

        [TestInitialize]
        public void Setup()
        {
            now = new DateTime(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);
            master = true;
            anchorLoaded = true;
            opened = new List<(object, uint)>();
            queued = new List<Action>();
            summoner = new DriftSummoner(new DriftSummonerEnvironment
            {
                Now = () => now,
                Enabled = () => master,
                MemberDestroyed = h => h is not Member m || m.Destroyed,
                MemberDead = h => h is not Member m || m.Dead || m.Destroyed,
                AnchorLoaded = _ => anchorLoaded,
                QueueOnAnchor = (_, action) =>
                {
                    queued.Add(action);
                    return true;
                },
                OpenExitDoor = (a, guid) => opened.Add((a, guid)),
            });
        }

        private static uint SiteCell => (uint)DriftSummonerWindowTests.Curator()["summonerSites"][0]["position"]["cell"];

        private static uint CuratorWcid => (uint)DriftSummonerWindowTests.Curator()["summonerSites"][0]["window"]["openOnDeathOfWcid"];

        private static uint DoorGuid => 0x70000000u | ((SiteCell >> 16) << 12) | 0x0A9u;

        private static JsonObject Tier(uint? door, int idle = 0, int ttl = 3600)
        {
            var o = DriftSummonerWindowTests.Curator();
            var site = o["summonerSites"].AsArray()[0].AsObject();
            site["idleDespawnSeconds"] = idle;
            site["ttlSeconds"] = ttl;

            if (door.HasValue)
                DriftSummonerWindowTests.Window(o)["exitDoorGuid"] = door.Value;

            return o;
        }

        private DriftSummonerSiteMatch Match()
        {
            var tier = store.Get("curator");
            return new DriftSummonerSiteMatch(tier, tier.SummonerSites[0], 0);
        }

        /// <summary>The retail death opens the window, then a set is summoned: the window is Fighting.</summary>
        private void Fight(JsonObject tier)
        {
            store = DriftSummonerWindowTests.StoreOf(tier);
            Assert.AreEqual(1, summoner.OnRetailDeath(store, CuratorWcid, SiteCell, 0, anchor).Count, "fixture: the window opens");
            var m = Match();
            Assert.AreEqual(DriftSummonDecision.Summon, summoner.TryReserve(m, summoner.PlanFor(m), out _, out var ticket));
            set = Enumerable.Range(0, 5).Select(_ => new Member()).ToList();
            Assert.IsTrue(summoner.Complete(m.Tier.Id, m.Site.SiteId, ticket, set.Cast<object>().ToList(), 0, out _));
            Assert.AreEqual(DriftWindowState.Fighting, summoner.WindowStateOf("curator", "sanctum"), "fixture");
        }

        /// <summary>One set pass (its despawns carried out), a second to observe them, then the door pass, as TickLive runs them.</summary>
        private void Tick(double seconds = 1)
        {
            now = now.AddSeconds(seconds);

            foreach (Member m in summoner.TickAt(now))
                m.Dead = m.Destroyed = true;

            summoner.TickAt(now);
            Apply();
        }

        private void Apply()
        {
            summoner.ApplyExitDoors();

            var actions = queued.ToList();
            queued.Clear();

            foreach (var a in actions)
                a();
        }

        private void AssertOpenedOnce()
        {
            CollectionAssert.AreEqual(new[] { (anchor, DoorGuid) }, opened);

            // nothing that follows asks again
            Tick();
            Tick(4000);
            summoner.Reset("curator", "sanctum");
            Apply();
            Assert.AreEqual(1, opened.Count, "exactly once per set");
        }

        // ---- one ending per test -----------------------------------------------------------------------------------

        [TestMethod]
        public void The_door_is_left_alone_while_the_fight_runs()
        {
            Fight(Tier(DoorGuid));

            Tick();
            Tick(30);

            Assert.AreEqual(0, opened.Count);
        }

        [TestMethod]
        public void The_boss_dying_opens_the_door_once()
        {
            Fight(Tier(DoorGuid));

            set[0].Dead = true;
            Tick();

            AssertOpenedOnce();
        }

        [TestMethod]
        public void An_idle_despawn_opens_the_door_once()
        {
            Fight(Tier(DoorGuid, idle: 120));

            Tick(121);

            AssertOpenedOnce();
        }

        [TestMethod]
        public void The_time_limit_opens_the_door_once()
        {
            Fight(Tier(DoorGuid, ttl: 200));

            Tick(261);

            AssertOpenedOnce();
        }

        [TestMethod]
        public void An_admin_reset_opens_the_door_once()
        {
            Fight(Tier(DoorGuid));

            summoner.Reset("curator", "sanctum");
            Apply();

            AssertOpenedOnce();
        }

        [TestMethod]
        public void A_window_released_mid_fight_still_opens_the_door_when_the_set_ends()
        {
            Fight(Tier(DoorGuid));

            master = false;
            summoner.TickWindowsAt(now);
            Assert.AreEqual(DriftWindowState.Closed, summoner.WindowStateOf("curator", "sanctum"), "fixture: released mid-fight");
            Apply();
            Assert.AreEqual(0, opened.Count, "the set still stands");

            set[0].Dead = true;
            Tick();

            AssertOpenedOnce();
        }

        [TestMethod]
        public void The_next_fight_opens_it_again()
        {
            Fight(Tier(DoorGuid));

            foreach (var m in set)
                m.Dead = m.Destroyed = true;

            Tick();
            summoner.Reset("curator", "sanctum");
            Fight(Tier(DoorGuid));
            set[0].Dead = true;
            Tick();

            Assert.AreEqual(2, opened.Count, "once for each set");
        }

        [TestMethod]
        public void No_field_means_no_call()
        {
            Fight(Tier(door: null));

            set[0].Dead = true;
            Tick();
            summoner.Reset("curator", "sanctum");
            Apply();

            Assert.AreEqual(0, opened.Count);
        }

        [TestMethod]
        public void An_unloaded_landblock_gets_no_call()
        {
            Fight(Tier(DoorGuid));
            anchorLoaded = false;

            foreach (var m in set)
                m.Dead = m.Destroyed = true;

            Tick();

            Assert.AreEqual(0, opened.Count);
        }

        // ---- the lint ----------------------------------------------------------------------------------------------

        [TestMethod]
        public void Lint_takes_a_static_guid_of_the_sites_landblock_or_none()
        {
            uint Loaded(uint? door)
            {
                var t = DriftTierStore.ParseFile("curator.json", Tier(door).ToJsonString(), out var d);
                Assert.IsNotNull(t, d);
                return t.SummonerSites[0].Window.ExitDoorGuid;
            }

            Assert.AreEqual(DoorGuid, Loaded(DoorGuid));
            Assert.AreEqual(0u, Loaded(null));
            Assert.AreEqual(0u, Loaded(0));

            var landblock = SiteCell >> 16;

            foreach (var bad in new[] { 0x70000000u | ((landblock + 1) << 12) | 1u, 0x80000001u, SiteCell, 1u })
            {
                Assert.IsNull(DriftTierStore.ParseFile("curator.json", Tier(bad).ToJsonString(), out var d), $"0x{bad:X8}");
                StringAssert.Contains(d, "summonerSites[0].window.exitDoorGuid");
            }
        }

        // ---- the door ----------------------------------------------------------------------------------------------

        private static uint nextGuid = 0x7F0E0000;

        private static Door NewDoor()
        {
            var door = new Door(new Weenie
            {
                WeenieClassId = 4454,
                WeenieType = WeenieType.Door,
                PropertiesString = new Dictionary<PropertyString, string> { { PropertyString.Name, "Exit Door" } },
                PropertiesFloat = new Dictionary<PropertyFloat, double> { { PropertyFloat.ResetInterval, 300 } },
            }, new ObjectGuid(nextGuid++));

            Assert.IsFalse(door.IsOpen, "fixture: the door starts closed");
            return door;
        }

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "Reset")]
        private static extern void Reset(Door door, double useTimestamp);

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "FinalizeClose")]
        private static extern void FinalizeClose(Door door, double closeTimestamp);

        private const double EarlierTimer = 1000.0;

        /// <summary>Open, an earlier auto-close timer is void, and the new one (Reset with the new stamp) closes it.</summary>
        private static void AssertOpenWithItsOwnTimer(Door door)
        {
            Assert.IsTrue(door.IsOpen);
            Assert.AreEqual(true, door.Ethereal);
            Assert.AreNotEqual(EarlierTimer, door.UseTimestamp);

            Reset(door, EarlierTimer);
            Assert.IsTrue(door.IsOpen, "the earlier timer no longer closes it");

            // control: the current stamp's timer does
            try { Reset(door, door.UseTimestamp.Value); }
            catch (Exception) { }

            Assert.IsFalse(door.IsOpen);
        }

        [TestMethod]
        public void A_closed_door_opens()
        {
            var door = NewDoor();
            door.UseTimestamp = EarlierTimer;

            door.OpenAndRestartTimer();

            AssertOpenWithItsOwnTimer(door);
        }

        [TestMethod]
        public void An_open_door_stays_open()
        {
            var door = NewDoor();
            door.Open(new ObjectGuid(0x50000001));
            door.UseTimestamp = EarlierTimer;

            door.OpenAndRestartTimer();

            AssertOpenWithItsOwnTimer(door);
        }

        [TestMethod]
        public void A_closing_door_ends_up_open()
        {
            var door = NewDoor();
            door.Open(new ObjectGuid(0x50000001));
            door.Close(new ObjectGuid(0x50000001));
            var closeStamp = door.CloseTimestamp;
            Assert.IsTrue(door.IsBusy && !door.IsOpen, "fixture: closing");
            door.UseTimestamp = EarlierTimer;

            door.OpenAndRestartTimer();
            FinalizeClose(door, closeStamp);

            AssertOpenWithItsOwnTimer(door);
        }

        [TestMethod]
        public void A_locked_door_still_opens()
        {
            var door = NewDoor();
            door.IsLocked = true;
            door.UseTimestamp = EarlierTimer;

            door.OpenAndRestartTimer();

            Assert.IsTrue(door.IsOpen);
        }

        [TestMethod]
        public void A_sealed_door_is_left_shut()
        {
            var door = NewDoor();
            door.SealedShut = true;

            door.OpenAndRestartTimer();

            Assert.IsFalse(door.IsOpen);
        }

        [TestMethod]
        public void Only_a_Door_is_opened()
        {
            var creature = new Creature(new Weenie { WeenieClassId = 993502, WeenieType = WeenieType.Creature }, new ObjectGuid(nextGuid++));
            var door = NewDoor();

            Assert.IsFalse(DriftSummoner.OpenExit(null, 1), "a missing guid");
            Assert.IsFalse(DriftSummoner.OpenExit(creature, creature.Guid.Full), "not a door");
            Assert.IsTrue(DriftSummoner.OpenExit(door, door.Guid.Full));
            Assert.IsTrue(door.IsOpen);
        }

        // ---- the live wiring this harness cannot run (secondary source pins) ---------------------------------------

        private const string Summoner = "Source/ACE.Server/DriftTiers/DriftSummoner.cs";

        private static void Has(string body, string pattern, string why)
            => Assert.IsTrue(Regex.IsMatch(body, pattern, RegexOptions.Singleline), $"{why}\nPATTERN: {pattern}\nBODY:\n{body}");

        [TestMethod]
        public void The_live_wiring_opens_the_door_from_its_own_pass_and_never_toggles_it()
        {
            var src = PooledLootSourceText.Read(Summoner);

            Has(PooledLootSourceText.MethodBody(src, "public static void TickLive()"),
                @"DriftTierManager\.RunIsolated\(\s*""summoner exit door tick""\s*,\s*\(\s*\)\s*=>\s*Live\.ApplyExitDoors\(\)\s*\)\s*;", "its own isolated pass");
            Has(PooledLootSourceText.ExpressionBody(src, "public static DriftSummonerEnvironment LiveEnvironment()"),
                @"OpenExitDoor\s*=\s*OpenExitDoorOn\s*,", "the live door seam");
            Has(PooledLootSourceText.ExpressionBody(src, "private static void OpenExitDoorOn(object anchor, uint guid)"),
                @"OpenExit\(\s*\(\s*anchor\s+as\s+Landblock\s*\)\?\.GetObject\(\s*new\s+ACE\.Entity\.ObjectGuid\(\s*guid\s*\)\s*,\s*false\s*\)\s*,\s*guid\s*\)", "the door on that landblock instance");

            var door = PooledLootSourceText.MethodBody(PooledLootSourceText.Read("Source/ACE.Server/WorldObjects/Door.cs"), "public void OpenAndRestartTimer()");

            Has(door, @"AddDelaySeconds\(\s*ResetInterval\s*\?\?\s*0\s*\)\s*;\s*(\w+)\.AddAction\(\s*this\s*,\s*\(\s*\)\s*=>\s*Reset\(\s*useTimestamp\s*\)\s*\)\s*;\s*\1\.EnqueueChain\(\s*\)\s*;", "its own ResetInterval from now, and the timer is started");
            Assert.IsFalse(Regex.IsMatch(door, @"\bClose\(|ActOnUse"), "it never closes or toggles");
        }
    }
}
