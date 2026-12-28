using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

using ACE.Server.DriftTiers;
using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.ThreadDungeons.Defs;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>
    /// Mid-fight minion waves (summonerSites[].reinforcements): the site's add list is called again when the boss's health
    /// falls to each listed fraction. Runs DriftSummoner's reinforcement pass over fake seams: the decision under the lock,
    /// the spawn on a fake site queue the test drains by hand (so a reset, an idle despawn or an unload can land in the
    /// middle), and the attach against the set's own id.
    /// </summary>
    [TestClass]
    public class DriftSummonerReinforcementTests
    {
        private sealed class Member
        {
            public uint Wcid;
            public bool Dead;
            public bool Destroyed;
            public DateTime? LastHit;
            public double? Health = 1.0;
        }

        private const uint Gurog = 11, Wight = 12, Stone = 13;
        private const uint SiteCell = 0x79E90128;
        private const string WaveText = "The stone calls its servants.";

        private static readonly uint[] AddWcids = { Gurog, Gurog, Gurog, Wight, Wight, Wight, Stone, Stone };

        private DateTime now;
        private DriftSummoner summoner;
        private List<Action> queued;
        private bool queueWorks;
        private bool anchorLoaded;
        private readonly object anchor = new object();
        private List<(DriftWaveCall Call, DriftSummonSpawn Spawn)> spawnCalls;
        private List<Member> spawned;
        private List<object> despawned;
        private List<(object Boss, string Text)> told;
        private Action<DriftSummonSpawn> onSpawn;
        private Func<DriftSummonSpawn, bool> spawnEnters;
        private List<Member> set;
        private DriftSummonPlan summonedPlan;

        [TestInitialize]
        public void Setup()
        {
            now = new DateTime(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);
            queued = new List<Action>();
            queueWorks = true;
            anchorLoaded = true;
            spawnCalls = new List<(DriftWaveCall, DriftSummonSpawn)>();
            spawned = new List<Member>();
            despawned = new List<object>();
            told = new List<(object, string)>();
            onSpawn = null;
            spawnEnters = _ => true;

            summoner = new DriftSummoner(new DriftSummonerEnvironment
            {
                Now = () => now,
                MemberDestroyed = h => h is not Member m || m.Destroyed,
                MemberDead = h => h is not Member m || m.Dead || m.Destroyed,
                LastDamagedAt = h => (h as Member)?.LastHit,
                MemberHealthFraction = h => (h as Member)?.Health,
                AnchorOf = _ => anchor,
                AnchorLoaded = a => ReferenceEquals(a, anchor) && anchorLoaded,
                QueueOnAnchor = (a, action) =>
                {
                    Assert.AreSame(anchor, a, "the spawn is queued on the site's anchor");

                    if (!queueWorks)
                        return false;

                    queued.Add(action);
                    return true;
                },
                SpawnMinion = (call, spawn) =>
                {
                    spawnCalls.Add((call, spawn));
                    onSpawn?.Invoke(spawn);

                    if (!spawnEnters(spawn))
                        return null;

                    var m = new Member { Wcid = spawn.Wcid };
                    spawned.Add(m);
                    return m;
                },
                DespawnMember = m => despawned.Add(m),
                TellNear = (boss, text) => told.Add((boss, text)),
            });
        }

        // ---- helpers -----------------------------------------------------------------------------------------------

        private static DriftSiteReinforcementsDef Waves(int maxStanding = 16, string text = WaveText, params double[] at)
            => new DriftSiteReinforcementsDef
            {
                AtBossHealth = (at.Length == 0 ? new[] { 0.75, 0.5, 0.25 } : at).ToList(),
                MaxStanding = maxStanding,
                Text = text,
            };

        private static DriftSummonerSiteMatch Match(DriftSiteReinforcementsDef waves, int linger = 60, int idle = 120)
        {
            var site = new DriftTierSummonerSiteDef
            {
                SiteId = "pit",
                Position = new DungeonSpawnPointDef { Cell = SiteCell, X = 1, Y = 2, Z = 3 },
                BossWcid = 1, BossLevel = 500, AddCount = AddWcids.Length, AddWcids = AddWcids.ToList(), AddLevel = 450,
                AddPositions = Enumerable.Range(0, AddWcids.Length).Select(i => new DungeonSpawnPointDef { Cell = SiteCell, X = 10 + i, Y = 2, Z = 3 }).ToList(),
                TetherRadius = 30, TtlSeconds = 1800, RearmSeconds = 300, IdleDespawnSeconds = idle, AddsLingerSeconds = linger,
                Reinforcements = waves,
            };

            var tier = new DriftTierDef { Id = "bloodstone", Enabled = true, MinPlayerTargetLevel = 250, SummonerSites = new List<DriftTierSummonerSiteDef> { site } };
            return new DriftSummonerSiteMatch(tier, site, 0);
        }

        private DriftSummonerSiteMatch Summon(DriftSummonerSiteMatch m = null)
        {
            m ??= Match(Waves());
            summonedPlan = summoner.PlanFor(m);
            Assert.AreEqual(DriftSummonDecision.Summon, summoner.TryReserve(m, summonedPlan, out _, out var ticket));
            set = new List<Member> { new Member() };
            set.AddRange(AddWcids.Select(w => new Member { Wcid = w }));
            Assert.IsTrue(summoner.Complete(m.Tier.Id, m.Site.SiteId, ticket, set.Cast<object>().ToList()));
            return m;
        }

        /// <summary>One second later: the set pass then the reinforcement pass, as TickLive runs them. The queue is not run.</summary>
        private IReadOnlyList<object> Tick(double seconds = 1)
        {
            now = now.AddSeconds(seconds);
            var despawn = summoner.TickAt(now);
            summoner.TickReinforcements();
            return despawn;
        }

        private void RunQueued()
        {
            var actions = queued.ToList();
            queued.Clear();

            foreach (var a in actions)
                a();
        }

        private void BossAt(double fraction)
        {
            set[0].Health = fraction;
            Tick();
            RunQueued();
        }

        private void KillAllMinions()
        {
            foreach (var m in set.Skip(1).Concat(spawned))
                m.Dead = true;
        }

        /// <summary>Every member the summoner still holds (an admin reset hands them all back).</summary>
        private IReadOnlyList<object> Held() => summoner.Reset("bloodstone", "pit", out _);

        // ---- the thresholds ----------------------------------------------------------------------------------------

        [TestMethod]
        public void Each_threshold_calls_once_and_healing_never_repeats_a_wave()
        {
            Summon();
            KillAllMinions();

            BossAt(0.9);
            Assert.AreEqual(0, spawned.Count, "no threshold crossed");

            BossAt(0.75);
            Assert.AreEqual(8, spawned.Count, "at the threshold counts");
            CollectionAssert.AreEqual(AddWcids, spawned.Select(m => m.Wcid).ToArray(), "a wave is the site's own add list, in order");
            KillAllMinions();

            BossAt(0.9);
            BossAt(0.6);
            Assert.AreEqual(8, spawned.Count, "healed over 0.75 and hurt again: that wave does not come again");

            BossAt(0.5);
            Assert.AreEqual(16, spawned.Count);
            KillAllMinions();

            BossAt(0.25);
            Assert.AreEqual(24, spawned.Count);
            KillAllMinions();

            BossAt(1.0);
            BossAt(0.01);
            Assert.AreEqual(24, spawned.Count, "three thresholds, three waves, no more");
        }

        [TestMethod]
        public void Crossing_every_threshold_in_one_tick_never_passes_maxStanding()
        {
            Summon();

            set[0].Health = 0.2;
            Tick();
            Assert.AreEqual(1, queued.Count, "one call for the whole pass");
            RunQueued();

            Assert.AreEqual(8, spawned.Count, "8 opening + 8: the cap of 16; the other two waves found no room");
            Assert.AreEqual(1, told.Count, "the text once per pass");

            KillAllMinions();
            BossAt(0.1);
            Assert.AreEqual(8, spawned.Count, "all three waves were called, so nothing is saved for later");
        }

        [TestMethod]
        public void Crossing_every_threshold_with_an_empty_room_calls_up_to_the_cap()
        {
            Summon();
            KillAllMinions();

            BossAt(0.2);

            Assert.AreEqual(16, spawned.Count, "two full waves fit; the third is spent");
            Assert.AreEqual(1, told.Count);
        }

        [TestMethod]
        public void A_full_room_calls_nothing_and_the_wave_is_spent()
        {
            Summon();

            BossAt(0.75);
            Assert.AreEqual(8, spawned.Count);

            BossAt(0.5);
            Assert.AreEqual(8, spawned.Count, "16 standing: no room");

            KillAllMinions();
            BossAt(0.45);
            Assert.AreEqual(8, spawned.Count, "the 0.5 wave was spent, not saved");

            BossAt(0.25);
            Assert.AreEqual(16, spawned.Count, "the next threshold still calls");
        }

        [TestMethod]
        public void A_wave_fills_only_the_free_places_in_list_order()
        {
            Summon(Match(Waves(maxStanding: 10)));

            BossAt(0.7);

            CollectionAssert.AreEqual(new[] { Gurog, Gurog }, spawned.Select(m => m.Wcid).ToArray());
        }

        [TestMethod]
        public void A_wave_still_being_spawned_counts_toward_the_cap()
        {
            Summon();

            set[0].Health = 0.7;
            Tick();
            set[0].Health = 0.4;
            Tick();

            Assert.AreEqual(1, queued.Count, "8 standing + 8 in flight = 16: the second wave has no room");
            RunQueued();
            Assert.AreEqual(8, spawned.Count);
        }

        [TestMethod]
        public void A_site_without_the_block_never_calls()
        {
            Summon(Match(waves: null));
            KillAllMinions();

            BossAt(0.01);

            Assert.AreEqual(0, queued.Count);
            Assert.AreEqual(0, spawnCalls.Count);
        }

        // ---- the boss ----------------------------------------------------------------------------------------------

        [TestMethod]
        public void A_boss_that_dies_in_the_tick_a_wave_is_due_calls_nothing_and_the_minions_still_linger_out()
        {
            Summon();

            set[0].Health = 0.2;
            set[0].Dead = true;
            Tick();
            Assert.AreEqual(0, queued.Count);

            var despawn = Tick(61);
            CollectionAssert.AreEquivalent(set.Skip(1).Cast<object>().ToList(), despawn.ToList(), "the standing minions leave after the linger time");
            Assert.AreEqual(0, spawnCalls.Count);
        }

        [TestMethod]
        public void An_unreadable_boss_health_calls_nothing()
        {
            Summon();
            KillAllMinions();

            set[0].Health = null;
            Tick();
            Assert.AreEqual(0, queued.Count);

            BossAt(0.7);
            Assert.AreEqual(8, spawned.Count, "readable again: the wave comes");
        }

        [TestMethod]
        public void A_missing_boss_calls_nothing()
        {
            Summon();
            set[0].Health = 0.2;
            set[0].Destroyed = true;

            Tick();

            Assert.AreEqual(0, queued.Count);
        }

        // ---- teardowns while a wave is spawning --------------------------------------------------------------------

        [TestMethod]
        public void A_reset_before_the_queued_spawn_runs_spawns_nothing()
        {
            Summon();
            set[0].Health = 0.7;
            Tick();

            Held();
            RunQueued();

            Assert.AreEqual(0, spawnCalls.Count);
            Assert.AreEqual(0, Held().Count);
        }

        [TestMethod]
        public void A_reset_during_the_spawn_despawns_exactly_what_the_wave_spawned()
        {
            Summon();
            KillAllMinions();
            set[0].Health = 0.7;
            Tick();

            onSpawn = spawn =>
            {
                if (spawnCalls.Count == 3)
                    Held();
            };
            RunQueued();

            Assert.AreEqual(8, spawned.Count);
            CollectionAssert.AreEqual(spawned.Cast<object>().ToList(), despawned);
            Assert.AreEqual(0, told.Count, "nothing arrived");
            Assert.AreEqual(0, Held().Count);
        }

        [TestMethod]
        public void A_wave_for_an_older_set_is_refused_by_the_new_set()
        {
            var m = Summon();
            KillAllMinions();
            set[0].Health = 0.7;
            Tick();
            var old = set;

            // Reset and summon again while the first set's wave is mid-spawn.
            onSpawn = spawn =>
            {
                if (spawnCalls.Count == 8)
                {
                    Held();
                    Summon(m);
                }
            };
            RunQueued();
            onSpawn = null;

            Assert.AreNotSame(old, set);
            CollectionAssert.AreEqual(spawned.Cast<object>().ToList(), despawned, "the old set's wave is despawned");
            CollectionAssert.AreEquivalent(set.Cast<object>().ToList(), Held().ToList(), "the new set holds only its own members");
        }

        [TestMethod]
        public void A_stale_wave_does_not_eat_into_the_new_sets_room()
        {
            var m = Summon();
            set[0].Health = 0.7;
            Tick();

            Held();
            Summon(m);
            spawned.Clear();
            RunQueued();
            Assert.AreEqual(0, spawned.Count, "the old set's call is stale");

            BossAt(0.7);
            Assert.AreEqual(8, spawned.Count, "the new set has all of its own free places");
        }

        [TestMethod]
        public void An_idle_despawn_before_the_queued_spawn_runs_spawns_nothing()
        {
            Summon();
            set[0].Health = 0.7;
            Tick();

            Assert.AreEqual(9, Tick(121).Count, "the idle despawn of the whole set");
            RunQueued();

            Assert.AreEqual(0, spawnCalls.Count);
        }

        [TestMethod]
        public void An_idle_despawn_during_the_spawn_despawns_the_late_minions()
        {
            Summon();
            KillAllMinions();
            set[0].Health = 0.7;
            Tick();

            onSpawn = spawn =>
            {
                if (spawnCalls.Count == 8)
                {
                    now = now.AddSeconds(121);
                    summoner.TickAt(now);
                }
            };
            RunQueued();

            CollectionAssert.AreEqual(spawned.Cast<object>().ToList(), despawned);
        }

        [TestMethod]
        public void An_expired_TTL_during_the_spawn_despawns_the_late_minions()
        {
            Summon(Match(Waves(), idle: 0));
            KillAllMinions();
            set[0].Health = 0.7;
            Tick();

            onSpawn = spawn =>
            {
                if (spawnCalls.Count == 8)
                {
                    now = now.AddSeconds(1800 + DriftSummoner.TtlGrace.TotalSeconds + 1);
                    summoner.TickAt(now);
                }
            };
            RunQueued();

            Assert.AreEqual(8, spawned.Count, "fixture: the whole wave spawned");
            CollectionAssert.AreEqual(spawned.Cast<object>().ToList(), despawned);
        }

        [TestMethod]
        public void A_landblock_unload_before_the_queued_spawn_runs_spawns_nothing()
        {
            Summon();
            set[0].Health = 0.7;
            Tick();

            anchorLoaded = false;
            RunQueued();

            Assert.AreEqual(0, spawnCalls.Count);
        }

        [TestMethod]
        public void A_landblock_unload_during_the_spawn_despawns_the_late_minions()
        {
            Summon();
            KillAllMinions();
            set[0].Health = 0.7;
            Tick();

            onSpawn = spawn =>
            {
                foreach (var x in set)
                {
                    x.Dead = true;
                    x.Destroyed = true;
                }
            };
            RunQueued();

            Assert.AreEqual(8, spawned.Count);
            CollectionAssert.AreEqual(spawned.Cast<object>().ToList(), despawned);
            Assert.AreEqual(0, Held().Count);
        }

        [TestMethod]
        public void A_site_with_no_queue_frees_the_wave_places()
        {
            Summon();
            queueWorks = false;
            set[0].Health = 0.7;
            Tick();

            queueWorks = true;
            BossAt(0.4);

            Assert.AreEqual(8, spawned.Count, "the unqueued wave does not stay counted as in flight");
        }

        // ---- attached minions are members like the first -----------------------------------------------------------

        [TestMethod]
        public void Attached_minions_linger_out_after_the_boss_and_keep_the_site_busy_until_they_are_gone()
        {
            var m = Summon();
            KillAllMinions();
            BossAt(0.7);

            foreach (var x in set)
            {
                x.Dead = true;
                x.Destroyed = true;
            }

            var despawn = Tick();
            Assert.AreEqual(0, despawn.Count);
            Assert.AreEqual(DriftSummonDecision.Busy, summoner.TryReserve(m, null, out _, out _), "a wave minion still stands");

            CollectionAssert.AreEquivalent(spawned.Cast<object>().ToList(), Tick(61).ToList());
        }

        [TestMethod]
        public void Attached_minions_go_with_the_idle_despawn()
        {
            Summon();
            KillAllMinions();
            BossAt(0.7);

            var despawn = Tick(121);

            Assert.IsTrue(spawned.All(x => despawn.Contains(x)), "every wave minion is in the idle despawn");
        }

        [TestMethod]
        public void Attached_minions_go_with_an_admin_reset_and_count_toward_the_next_wave()
        {
            Summon(Match(Waves(maxStanding: 10)));
            KillAllMinions();
            BossAt(0.7);
            BossAt(0.4);
            Assert.AreEqual(10, spawned.Count, "8 standing attached minions leave 2 places");

            var held = Held();
            Assert.IsTrue(spawned.All(x => held.Contains(x)));
        }

        [TestMethod]
        public void A_hit_on_an_attached_minion_resets_the_idle_clock()
        {
            Summon();
            KillAllMinions();
            BossAt(0.7);

            now = now.AddSeconds(100);
            spawned[3].LastHit = now;
            Assert.AreEqual(0, Tick(100).Count);
        }

        // ---- the text ----------------------------------------------------------------------------------------------

        [TestMethod]
        public void The_text_goes_to_players_near_the_boss_only_when_a_minion_entered()
        {
            Summon();
            KillAllMinions();
            spawnEnters = _ => false;
            BossAt(0.7);
            Assert.AreEqual(8, spawnCalls.Count);
            Assert.AreEqual(0, told.Count, "nothing entered");

            spawnEnters = s => s.Wcid == Stone;
            BossAt(0.4);
            Assert.AreEqual(1, told.Count);
            Assert.AreSame(set[0], told[0].Boss);
            Assert.AreEqual(WaveText, told[0].Text);
        }

        [TestMethod]
        public void A_block_with_no_text_tells_nobody()
        {
            Summon(Match(Waves(text: null)));
            KillAllMinions();

            BossAt(0.7);

            Assert.AreEqual(8, spawned.Count);
            Assert.AreEqual(0, told.Count);
        }

        [TestMethod]
        public void One_minion_that_throws_does_not_lose_the_others()
        {
            Summon();
            KillAllMinions();
            onSpawn = s =>
            {
                if (spawnCalls.Count == 2)
                    throw new InvalidOperationException("boom");
            };

            BossAt(0.7);

            Assert.AreEqual(7, spawned.Count);
            var held = Held();
            Assert.IsTrue(spawned.All(x => held.Contains(x)), "the seven that entered are attached");
        }

        // ---- what a wave member is spawned from --------------------------------------------------------------------

        [TestMethod]
        public void A_wave_member_is_spawned_from_the_sets_own_plan()
        {
            var m = Summon();
            KillAllMinions();
            BossAt(0.7);

            foreach (var (call, spawn) in spawnCalls)
            {
                Assert.AreSame(summonedPlan, call.Plan, "the same plan as the opening set: tether, level gate, TTL, transient, dials");
                Assert.AreSame(m, call.Match);
                Assert.AreSame(set[0], call.Boss);
                Assert.IsTrue(call.Plan.Spawns.Contains(spawn) && !spawn.IsBoss);
            }

            Assert.AreEqual(30.0, spawnCalls[0].Call.Plan.TetherRadius);
            Assert.AreEqual(250, spawnCalls[0].Call.Plan.MinPlayerTargetLevel);
            Assert.AreEqual(1800.0, spawnCalls[0].Call.Plan.TimeToRot);
            Assert.IsTrue(spawnCalls[0].Call.Plan.IsTransientSpawn);
        }

        [TestMethod]
        public void A_refused_point_tries_each_other_add_point_once()
        {
            var adds = DriftSummonerLogic.BuildPlan(Match(Waves()).Tier, Match(Waves()).Site).Spawns.Skip(1).ToList();
            var tried = new List<DriftSummonSpawn>();

            var none = DriftSummoner.FirstThatEnters<object>(adds, adds[5], p =>
            {
                tried.Add(p);
                return null;
            });

            Assert.IsNull(none);
            CollectionAssert.AreEqual(new[] { adds[5], adds[6], adds[7], adds[0], adds[1], adds[2], adds[3], adds[4] }, tried, "its own point first, then every other once");

            tried.Clear();
            var entered = new object();
            var got = DriftSummoner.FirstThatEnters(adds, adds[5], p =>
            {
                tried.Add(p);
                return ReferenceEquals(p, adds[7]) ? entered : null;
            });

            Assert.AreSame(entered, got);
            Assert.AreEqual(3, tried.Count, "it stops at the first point that takes it");
        }

        // ---- the pure rules ----------------------------------------------------------------------------------------

        [TestMethod]
        public void WavesCrossed_counts_thresholds_at_or_above_the_boss_health()
        {
            var at = new[] { 0.75, 0.5, 0.25 };

            foreach (var (fraction, expected) in new[] { (1.0, 0), (0.7501, 0), (0.75, 1), (0.6, 1), (0.5, 2), (0.25, 3), (0.0, 3), (double.NaN, 0) })
                Assert.AreEqual(expected, DriftSummonerLogic.WavesCrossed(at, fraction), $"at {fraction}");

            Assert.AreEqual(0, DriftSummonerLogic.WavesCrossed(null, 0.1));
        }

        [TestMethod]
        public void WaveSpawns_takes_the_free_places_from_the_front()
        {
            var adds = DriftSummonerLogic.BuildPlan(Match(Waves()).Tier, Match(Waves()).Site).Spawns.Skip(1).ToList();

            CollectionAssert.AreEqual(adds, DriftSummonerLogic.WaveSpawns(adds, 0, 16).ToList());
            CollectionAssert.AreEqual(adds.Take(3).ToList(), DriftSummonerLogic.WaveSpawns(adds, 13, 16).ToList());
            Assert.AreEqual(0, DriftSummonerLogic.WaveSpawns(adds, 16, 16).Count);
            Assert.AreEqual(0, DriftSummonerLogic.WaveSpawns(adds, 20, 16).Count);
        }

        [TestMethod]
        public void BuildPlan_carries_the_block_or_null()
        {
            var waves = Waves();
            var with = Match(waves);
            var without = Match(null);

            Assert.AreSame(waves, DriftSummonerLogic.BuildPlan(with.Tier, with.Site).Reinforcements);
            Assert.IsNull(DriftSummonerLogic.BuildPlan(without.Tier, without.Site).Reinforcements);
        }

        // ---- the lint ----------------------------------------------------------------------------------------------

        private static JsonObject TierWith(JsonNode block, Action<JsonObject> site = null)
        {
            var o = DriftTierTestData.Good();
            var s = o["summonerSites"].AsArray()[0].AsObject();
            s["addCount"] = 4;
            s["addLevel"] = 450;
            s["reinforcements"] = block;
            site?.Invoke(s);
            return o;
        }

        private static JsonObject Block(object thresholds = null, int maxStanding = 16, string text = WaveText)
        {
            var o = new JsonObject
            {
                ["atBossHealth"] = new JsonArray(((double[])thresholds ?? new[] { 0.75, 0.5, 0.25 }).Select(v => (JsonNode)v).ToArray()),
                ["maxStanding"] = maxStanding,
            };

            if (text != null)
                o["text"] = text;

            return o;
        }

        private static void Refused(JsonObject tier, string field)
        {
            Assert.IsNull(DriftTierStore.ParseFile("testtier.json", tier.ToJsonString(), out var diagnostic), $"should be refused: {field}");
            StringAssert.Contains(diagnostic, field);
        }

        private static DriftSiteReinforcementsDef Loaded(JsonObject tier)
        {
            var t = DriftTierStore.ParseFile("testtier.json", tier.ToJsonString(), out var diagnostic);
            Assert.IsNotNull(t, diagnostic);
            return t.SummonerSites[0].Reinforcements;
        }

        [TestMethod]
        public void Lint_loads_a_valid_block_and_an_absent_one()
        {
            var r = Loaded(TierWith(Block()));
            CollectionAssert.AreEqual(new[] { 0.75, 0.5, 0.25 }, r.AtBossHealth);
            Assert.AreEqual(16, r.MaxStanding);
            Assert.AreEqual(WaveText, r.Text);

            Assert.IsNull(Loaded(TierWith(Block(text: null))).Text, "text is optional");
            Loaded(TierWith(Block(new[] { 0.5 }, maxStanding: 4)));
            Loaded(TierWith(Block(new[] { 0.9, 0.8, 0.7, 0.6, 0.5, 0.4, 0.3, 0.2 }, maxStanding: 24, text: new string('a', 255))));
            Assert.IsNull(Loaded(TierWith(null)));
        }

        [TestMethod]
        public void Lint_refuses_each_bad_threshold_list()
        {
            const string field = "summonerSites[0].reinforcements.atBossHealth";

            Refused(TierWith(Block(new double[0])), field);
            Refused(TierWith(Block(new[] { 0.9, 0.8, 0.7, 0.6, 0.5, 0.4, 0.3, 0.2, 0.1 })), field);
            Refused(TierWith(Block(new[] { 1.0, 0.5 })), field);
            Refused(TierWith(Block(new[] { 0.5, 0.0 })), field);
            Refused(TierWith(Block(new[] { 0.5, -0.1 })), field);
            Refused(TierWith(Block(new[] { 0.5, 0.75 })), field);
            Refused(TierWith(Block(new[] { 0.5, 0.5 })), field);
            Refused(TierWith(new JsonObject { ["maxStanding"] = 16 }), field);
            Refused(TierWith(new JsonObject { ["atBossHealth"] = null, ["maxStanding"] = 16 }), field);
        }

        [TestMethod]
        public void Lint_refuses_a_bad_maxStanding_or_text()
        {
            Refused(TierWith(Block(maxStanding: 3)), "summonerSites[0].reinforcements.maxStanding");
            Refused(TierWith(Block(maxStanding: 25)), "summonerSites[0].reinforcements.maxStanding");
            Refused(TierWith(Block(text: "")), "summonerSites[0].reinforcements.text");
            Refused(TierWith(Block(text: new string('a', 256))), "summonerSites[0].reinforcements.text");
        }

        [TestMethod]
        public void Lint_refuses_the_block_without_adds()
            => Refused(TierWith(Block(), s => s["addCount"] = 0), "summonerSites[0].reinforcements");

        [TestMethod]
        public void Lint_refuses_the_block_beside_a_hazard()
            => Refused(TierWith(Block(), s =>
            {
                var cell = (uint)s["position"]["cell"];
                s["addPositions"] = new JsonArray(Enumerable.Range(0, 4).Select(i => (JsonNode)new JsonObject { ["cell"] = cell, ["x"] = i, ["y"] = 2, ["z"] = 3 }).ToArray());
                s["hazard"] = new JsonObject
                {
                    ["kind"] = "wisps", ["element"] = "lightning", ["from"] = "adds", ["perOrigin"] = 1,
                    ["area"] = new JsonObject { ["minX"] = 0, ["maxX"] = 20, ["minY"] = -10, ["maxY"] = 20, ["groundZ"] = 3, ["ceilingZ"] = 15, ["bandBelow"] = 0.5, ["bandAbove"] = 10 },
                };
            }), "summonerSites[0].reinforcements");

        [TestMethod]
        public void The_four_shipped_tiers_from_before_waves_carry_no_block()
        {
            foreach (var id in new[] { "summoning", "curator", "nexus", "dravann" })
            {
                var t = DriftTierStore.ParseFile($"{id}.json", PooledLootSourceText.ReadRaw($"Content/drift-tiers/{id}.json"), out var diagnostic);
                Assert.IsNotNull(t, diagnostic);
                Assert.IsTrue(t.SummonerSites.Count > 0);
                Assert.IsTrue(t.SummonerSites.All(s => s.Reinforcements == null), id);
            }
        }

        // ---- the live wiring this harness cannot run (secondary source pins) ---------------------------------------

        private const string Summoner = "Source/ACE.Server/DriftTiers/DriftSummoner.cs";

        private static string Body(string signature) => PooledLootSourceText.MethodBody(PooledLootSourceText.Read(Summoner), signature);

        private static void Has(string body, string pattern, string why)
            => Assert.IsTrue(Regex.IsMatch(body, pattern, RegexOptions.Singleline), $"{why}\nPATTERN: {pattern}\nBODY:\n{body}");

        [TestMethod]
        public void TickLive_runs_the_reinforcement_pass_isolated()
            => Has(Body("public static void TickLive()"),
                @"DriftTierManager\.RunIsolated\(\s*""summoner reinforcement tick""\s*,\s*\(\s*\)\s*=>\s*Live\.TickReinforcements\(\)\s*\)\s*;",
                "its own isolated pass");

        [TestMethod]
        public void LiveEnvironment_wires_the_wave_seams()
        {
            var env = PooledLootSourceText.ExpressionBody(PooledLootSourceText.Read(Summoner), "public static DriftSummonerEnvironment LiveEnvironment()");

            Has(env, @"MemberHealthFraction\s*=\s*HealthFractionOf\s*,", "the boss's health");
            Has(env, @"AnchorOf\s*=\s*h\s*=>\s*\(\s*h\s+as\s+WorldObject\s*\)\?\.CurrentLandblock\s*,", "the site's landblock");
            Has(env, @"QueueOnAnchor\s*=\s*QueueOnLandblock\s*,", "the landblock queue");
            Has(env, @"SpawnMinion\s*=\s*SpawnWaveMinion\s*,", "the spawn");
            Has(env, @"DespawnMember\s*=\s*Despawn\s*,", "the despawn");
            Has(env, @"TellNear\s*=\s*TellPlayersNear\s*,", "the text");
        }

        [TestMethod]
        public void The_live_seams_do_what_they_say()
        {
            Has(Body("private static bool QueueOnLandblock(object anchor, Action action)"),
                @"if\s*\(\s*anchor\s+is\s+not\s+Landblock\s+lb\s*\)\s*return\s+false\s*;\s*lb\.EnqueueAction\(\s*new\s+ActionEventDelegate\(\s*action\s*\)\s*\)\s*;\s*return\s+true\s*;",
                "queued on the anchor landblock, never run on the caller's thread");

            Has(Body("private static object SpawnWaveMinion(DriftWaveCall call, DriftSummonSpawn spawn)"),
                @"FirstThatEnters\(\s*call\.Adds\s*,\s*spawn\s*,\s*point\s*=>\s*Create\(\s*call\.Match\s*,\s*spawn\s*,\s*call\.Plan\s*,\s*FirstPositionOf\(\s*call\.Match\.Site\s*,\s*point\s*,\s*call\.Instance\s*\)\s*\)\s*\)",
                "through Create (scale, PrepareSpawn, EnterWorld), at its own point then the others");

            Has(Body("private static void TellPlayersNear(object boss, string text)"),
                @"EnqueueBroadcast\(\s*new\s+GameMessageSystemChat\(\s*text\s*,\s*ChatMessageType\.Broadcast\s*\)\s*,\s*WorldObject\.LocalBroadcastRange\b",
                "players near the boss");

            Has(PooledLootSourceText.ExpressionBody(PooledLootSourceText.Read(Summoner), "private static double? HealthFractionOf(object member)"),
                @"c\.Health\.Current\s*/\s*c\.Health\.MaxValue", "current over max");
        }
    }
}
