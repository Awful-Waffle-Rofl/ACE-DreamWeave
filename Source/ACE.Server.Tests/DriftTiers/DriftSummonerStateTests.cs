using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Server.DriftTiers;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>
    /// The Drift Summoner's per-site state (DriftSummoner): one live set per site (live = any member not destroyed), the re-arm
    /// clock (from the boss's death, or from the set's despawn), the anti-grief despawns (idle with no damage, adds lingering
    /// after the boss), the spawn reservation, the TTL backstop and the admin reset. Members are plain handles read through
    /// fake seams, and time is a fake clock.
    /// </summary>
    [TestClass]
    public class DriftSummonerStateTests
    {
        private sealed class Member
        {
            public bool Destroyed;
            public bool Dead;
            public DateTime? LastHit;

            public void Kill() => Dead = true;

            public void Remove()
            {
                Dead = true;
                Destroyed = true;
            }
        }

        private DateTime now;
        private bool enabled;
        private DriftSummoner summoner;

        [TestInitialize]
        public void Setup()
        {
            now = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
            enabled = true;
            summoner = new DriftSummoner(new DriftSummonerEnvironment
            {
                Now = () => now,
                Enabled = () => enabled,
                MemberDestroyed = h => h is not Member m || m.Destroyed,
                MemberDead = h => h is not Member m || m.Dead || m.Destroyed,
                LastDamagedAt = h => (h as Member)?.LastHit,
            });
        }

        private static DriftSummonerSiteMatch Match(bool tierEnabled = true, int rearm = 300, int ttl = 900, int idle = 120, int linger = 60, string siteId = "s")
        {
            var site = new DriftTierSummonerSiteDef
            {
                SiteId = siteId,
                Position = new ACE.Server.ThreadDungeons.Defs.DungeonSpawnPointDef { Cell = 0x00CB04B0, X = 1, Y = 2, Z = 3 },
                BossWcid = 1, BossLevel = 400, AddWcid = 2, AddCount = 2, AddLevel = 375,
                TetherRadius = 30, TtlSeconds = ttl, RearmSeconds = rearm, IdleDespawnSeconds = idle, AddsLingerSeconds = linger,
            };

            var tier = new DriftTierDef { Id = "t", Enabled = tierEnabled, MinPlayerTargetLevel = 250, SummonerSites = new List<DriftTierSummonerSiteDef> { site } };
            return new DriftSummonerSiteMatch(tier, site, 0);
        }

        private DriftSummonDecision Use(DriftSummonerSiteMatch m, out long ticket, out TimeSpan left)
            => summoner.TryReserve(m, DriftSummonerLogic.BuildPlan(m.Tier, m.Site), out left, out ticket);

        private DriftSummonDecision Use(DriftSummonerSiteMatch m) => Use(m, out _, out _);

        /// <summary>Summons a set (boss first) at <see cref="now"/>.</summary>
        private List<Member> Summon(DriftSummonerSiteMatch m, int count = 3)
        {
            Assert.AreEqual(DriftSummonDecision.Summon, Use(m, out var ticket, out _));
            var members = Enumerable.Range(0, count).Select(_ => new Member()).ToList();
            Assert.IsTrue(summoner.Complete(m.Tier.Id, m.Site.SiteId, ticket, members.Cast<object>().ToList()));
            return members;
        }

        /// <summary>Advances the clock by <paramref name="seconds"/> and ticks once.</summary>
        private IReadOnlyList<object> Advance(double seconds)
        {
            now = now.AddSeconds(seconds);
            return summoner.TickAt(now);
        }

        // ---- refusals and reservation ----------------------------------------------------------------------------

        [TestMethod]
        public void NoMatch_IsNoSite()
        {
            Assert.AreEqual(DriftSummonDecision.NoSite, summoner.TryReserve(null, null, out _, out var ticket));
            Assert.AreEqual(0, ticket);
        }

        [TestMethod]
        public void MasterSwitchOff_OrDraft_IsDisabled_AndReservesNothing()
        {
            enabled = false;
            Assert.AreEqual(DriftSummonDecision.Disabled, Use(Match(), out var t1, out _));
            Assert.AreEqual(0, t1);

            enabled = true;
            Assert.AreEqual(DriftSummonDecision.Disabled, Use(Match(tierEnabled: false), out var t2, out _));
            Assert.AreEqual(0, t2);

            Assert.AreEqual(DriftSummonDecision.Summon, Use(Match()), "neither refusal left the site reserved");
        }

        [TestMethod]
        public void SecondUse_WhileSpawning_IsBusy()
        {
            var m = Match();

            Assert.AreEqual(DriftSummonDecision.Summon, Use(m, out var ticket, out _));
            Assert.AreNotEqual(0, ticket);
            Assert.AreEqual(DriftSummonDecision.Busy, Use(m));
        }

        [TestMethod]
        public void EmptySpawn_ReleasesTheSite_WithNoCooldown()
        {
            var m = Match();

            Assert.AreEqual(DriftSummonDecision.Summon, Use(m, out var ticket, out _));
            Assert.IsTrue(summoner.Complete("t", "s", ticket, new List<object>()));

            Assert.IsNull(summoner.RearmAtOf("t", "s"));
            Assert.AreEqual(DriftSummonDecision.Summon, Use(m));
        }

        [TestMethod]
        public void StaleTicket_IsRefused()
        {
            var m = Match();

            Assert.AreEqual(DriftSummonDecision.Summon, Use(m, out var ticket, out _));
            summoner.Reset("t", "s");

            Assert.IsFalse(summoner.Complete("t", "s", ticket, new List<object> { new Member() }), "a reset released the reservation; the caller despawns");
            Assert.IsFalse(summoner.Complete("t", "s", 0, new List<object> { new Member() }));
        }

        [TestMethod]
        public void SpawnThatNeverReportsBack_IsReleasedAfterTheTimeout()
        {
            var m = Match();

            Assert.AreEqual(DriftSummonDecision.Summon, Use(m));

            Advance(DriftSummoner.SpawnTimeout.TotalSeconds);
            Assert.AreEqual(DriftSummonDecision.Busy, Use(m), "not yet past the timeout");

            Advance(1);
            Assert.AreEqual(DriftSummonDecision.Summon, Use(m));
        }

        // ---- liveness ----------------------------------------------------------------------------------------------

        [TestMethod]
        public void Liveness_IsAnyMemberNotDestroyed()
        {
            var m = Match();
            var members = Summon(m);

            members[1].Remove();
            members[2].Remove();
            members[0].Kill();
            Assert.AreEqual(DriftSummonDecision.Busy, Use(m), "a dead boss not yet destroyed still holds the site");

            members[0].Remove();
            Assert.AreEqual(DriftSummonDecision.Cooldown, Use(m), "all destroyed: the site is free of its set");
        }

        [TestMethod]
        public void Unload_DestroysTheSet_AndFreesTheSite_ClockFromThen()
        {
            var m = Match(rearm: 300);
            var members = Summon(m);

            Advance(50);
            members.ForEach(x => x.Remove());   // landblock unload: destroyed without a recorded death
            Advance(1);

            Assert.AreEqual(now.AddSeconds(300), summoner.RearmAtOf("t", "s"));
        }

        // ---- the re-arm clock --------------------------------------------------------------------------------------

        [TestMethod]
        public void RearmClock_StartsAtTheBossDeath_NotWhenTheAddsGo()
        {
            var m = Match(rearm: 300, linger: 60);
            var members = Summon(m);

            Advance(100);
            members[0].Kill();
            Advance(1);
            var bossDown = now;

            members[0].Remove();
            Advance(30);
            members[1].Remove();
            members[2].Remove();
            Advance(1);

            Assert.AreEqual(bossDown.AddSeconds(300), summoner.RearmAtOf("t", "s"));

            now = bossDown.AddSeconds(299);
            Assert.AreEqual(DriftSummonDecision.Cooldown, Use(m, out _, out var left));
            Assert.AreEqual(TimeSpan.FromSeconds(1), left);

            now = bossDown.AddSeconds(300);
            Assert.AreEqual(DriftSummonDecision.Summon, Use(m), "re-armed exactly rearmSeconds after the boss died");
        }

        [TestMethod]
        public void RearmClock_PassedWhileAddsLinger_IsReadyOnceTheyGo()
        {
            var m = Match(rearm: 10, linger: 60);
            var members = Summon(m);

            members[0].Remove();
            Advance(1);
            Advance(30);
            Assert.AreEqual(DriftSummonDecision.Busy, Use(m), "adds still standing");

            members[1].Remove();
            members[2].Remove();
            Assert.AreEqual(DriftSummonDecision.Summon, Use(m), "the 10 s clock ran out while the adds lingered");
        }

        [TestMethod]
        public void ZeroRearm_IsReadyAsSoonAsTheSetIsGone()
        {
            var m = Match(rearm: 0);
            var members = Summon(m);

            members.ForEach(x => x.Remove());
            Assert.AreEqual(DriftSummonDecision.Summon, Use(m));
        }

        // ---- anti-grief: adds linger -------------------------------------------------------------------------------

        [TestMethod]
        public void Adds_DespawnLingerSecondsAfterTheBossDies_Once()
        {
            var m = Match(linger: 60, idle: 0);
            var members = Summon(m);

            Advance(10);
            members[0].Kill();
            Advance(1);
            var bossDown = now;

            members[1].Remove();   // one add already killed
            Assert.AreEqual(0, Advance(59).Count, "59 s after the boss: not yet");

            var gone = Advance(1);
            CollectionAssert.AreEquivalent(new object[] { members[2] }, gone.ToList(), "only the standing add, never the boss");
            Assert.AreEqual(bossDown.AddSeconds(60), now);

            Assert.AreEqual(0, Advance(5).Count, "issued once");
        }

        [TestMethod]
        public void Adds_ZeroLinger_DespawnOnTheTickTheBossDies()
        {
            var m = Match(linger: 0);
            var members = Summon(m);

            members[0].Kill();
            CollectionAssert.AreEquivalent(new object[] { members[1], members[2] }, Advance(1).ToList());
        }

        // ---- anti-grief: idle --------------------------------------------------------------------------------------

        [TestMethod]
        public void Idle_UndamagedSet_DespawnsWholeAfterIdleSeconds_AndTheClockStartsThere()
        {
            var m = Match(idle: 120, rearm: 300);
            var members = Summon(m);
            var spawned = now;

            Assert.AreEqual(0, Advance(119).Count);

            var gone = Advance(1);
            CollectionAssert.AreEquivalent(members.Cast<object>().ToList(), gone.ToList(), "the whole set, boss included");

            members.ForEach(x => x.Remove());
            Advance(1);
            Assert.AreEqual(spawned.AddSeconds(120 + 300), summoner.RearmAtOf("t", "s"), "re-arm counts from the idle despawn");
        }

        [TestMethod]
        public void Idle_DamageToAnyMember_ResetsTheIdleClock()
        {
            var m = Match(idle: 120);
            var members = Summon(m);

            Advance(100);
            members[2].LastHit = now;           // an add is hit at +100
            Assert.AreEqual(0, Advance(119).Count, "+219: 119 s since the hit");

            members[0].LastHit = now;           // the boss is hit at +219
            Assert.AreEqual(0, Advance(119).Count);

            Assert.AreEqual(3, Advance(1).Count, "120 s since the last hit");
        }

        [TestMethod]
        public void Idle_DoesNotApplyOnceTheBossIsDown()
        {
            var m = Match(idle: 120, linger: 600);
            var members = Summon(m);

            members[0].Kill();
            Advance(1);
            Assert.AreEqual(0, Advance(300).Count, "the linger rule owns the adds after the boss dies");
        }

        [TestMethod]
        public void Idle_Zero_IsOff()
        {
            var m = Match(idle: 0, ttl: 900);
            Summon(m);

            Assert.AreEqual(0, Advance(800).Count);
        }

        // ---- TTL backstop and reset --------------------------------------------------------------------------------

        [TestMethod]
        public void TtlBackstop_ReturnsTheStandingMembersOnce_AfterTheGrace()
        {
            var m = Match(ttl: 900, idle: 0);
            var members = Summon(m);
            members[1].Remove();

            Assert.AreEqual(0, Advance(900 + DriftSummoner.TtlGrace.TotalSeconds - 1).Count, "TimeToRot gets the first chance");

            CollectionAssert.AreEquivalent(new object[] { members[0], members[2] }, Advance(1).ToList());
            Assert.AreEqual(0, Advance(5).Count, "returned once only");
        }

        [TestMethod]
        public void Reset_ClearsCooldown_AndReturnsTheStandingMembers()
        {
            var m = Match();
            var members = Summon(m);
            members[0].Remove();

            CollectionAssert.AreEquivalent(new object[] { members[1], members[2] }, summoner.Reset("t", "s").ToList());
            Assert.AreEqual(DriftSummonDecision.Summon, Use(m, out var ticket, out _));

            summoner.Complete("t", "s", ticket, new List<object> { new Member { Destroyed = true, Dead = true } });
            Advance(1);
            Assert.IsNotNull(summoner.RearmAtOf("t", "s"));

            Assert.AreEqual(0, summoner.Reset("t", "s").Count);
            Assert.IsNull(summoner.RearmAtOf("t", "s"));
        }

        [TestMethod]
        public void Sites_AreIndependent()
        {
            var a = Match(siteId: "a");
            var b = Match(siteId: "b");

            Summon(a);
            Assert.AreEqual(DriftSummonDecision.Busy, Use(a));
            Assert.AreEqual(DriftSummonDecision.Summon, Use(b));
        }

        [TestMethod]
        public void Instances_AreIndependent_ALiveSetInOneDoesNotMakeAnotherBusy()
        {
            var m = Match(rearm: 300);
            const uint realm0 = 0;
            const uint realmCopy = 0x00010007;

            Assert.AreEqual(DriftSummonDecision.Summon, summoner.TryReserve(m, DriftSummonerLogic.BuildPlan(m.Tier, m.Site), out _, out var t0, realm0));
            var set0 = new List<object> { new Member(), new Member() };
            Assert.IsTrue(summoner.Complete("t", "s", t0, set0, realm0));

            Assert.AreEqual(DriftSummonDecision.Busy, summoner.TryReserve(m, null, out _, out _, realm0));
            Assert.AreEqual(DriftSummonDecision.Summon, summoner.TryReserve(m, DriftSummonerLogic.BuildPlan(m.Tier, m.Site), out _, out var t1, realmCopy),
                "the same site in another landblock instance is free");

            Assert.IsFalse(summoner.Complete("t", "s", t1, new List<object> { new Member() }, realm0), "a ticket belongs to its own instance");
            Assert.IsTrue(summoner.Complete("t", "s", t1, new List<object> { new Member() }, realmCopy));

            Assert.AreEqual(3, summoner.Reset("t", "s").Count, "reset covers every instance: 2 standing in realm 0, 1 in the copy");
            Assert.IsNull(summoner.RearmAtOf("t", "s", realm0), "reset clears every instance");
            Assert.IsNull(summoner.RearmAtOf("t", "s", realmCopy));
        }

        [TestMethod]
        public void Instances_CooldownIsPerInstance()
        {
            var m = Match(rearm: 300);
            const uint copy = 0x00010007;

            var set0 = Summon(m);
            set0.ForEach(x => x.Remove());
            Advance(1);

            Assert.AreEqual(DriftSummonDecision.Cooldown, Use(m));
            Assert.AreEqual(DriftSummonDecision.Summon, summoner.TryReserve(m, null, out _, out _, copy), "instance 0's cooldown does not hold the copy");
            Assert.IsNull(summoner.RearmAtOf("t", "s", copy));
        }

        [TestMethod]
        public void SiteLines_ShowReadyLiveAndCooldown()
        {
            var store = DriftTierStore.Parse(new[] { ("testtier.json", DriftTierTestData.GoodJson) });
            var siteId = store.Tiers[0].SummonerSites[0].SiteId;

            StringAssert.Contains(summoner.SiteLines(store).Single(), ": ready");

            var m = new DriftSummonerSiteMatch(store.Tiers[0], store.Tiers[0].SummonerSites[0], 0);
            var members = Summon(m, 2);
            StringAssert.Contains(summoner.SiteLines(store).Single(), "instance 0x00000000: live set, 2/2 standing");

            members.ForEach(x => x.Remove());
            StringAssert.Contains(summoner.SiteLines(store).Single(), "cooldown, re-arms in 5m 00s");
            StringAssert.StartsWith(summoner.SiteLines(store).Single(), $"testtier/{siteId}");
        }
    }
}
