using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

using ACE.Server.DriftTiers;
using ACE.Server.HazardMechanics;
using ACE.Server.Managers;
using ACE.Server.Tests.ThreadDungeons;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using Position = ACE.Entity.Position;

namespace ACE.Server.Tests.DriftTiers
{
    /// <summary>
    /// The Summoning driver (Drift difficulty step 10): the pure per-tick decision (DriftHazardRules.FinaleStep) through every phase,
    /// the launch through a fake port (one ball run per portal, cx/cy in the anchor frame, across the landblock edge, pct the seeded
    /// dial), and source pins on the runner wiring (the decision under the gate, the stop in ClearField on every end path).
    /// </summary>
    [TestClass]
    public class DriftFinaleHazardTests
    {
        private static readonly DateTime T0 = new DateTime(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);

        private static DriftFinaleHazardStep Step(DriftDefensePhase phase, DateTime? nextAt, int live = 0, bool boss = true, bool knight = true, bool on = true, int players = 1, double secondsIn = 0)
            => DriftHazardRules.FinaleStep(phase, boss, knight, on, players, live, T0.AddSeconds(secondsIn), nextAt, 20);

        [TestMethod]
        public void Waves_launch_nothing_and_keep_no_clock()
        {
            var s = Step(DriftDefensePhase.Waves, null);

            Assert.IsFalse(s.Launch);
            Assert.IsFalse(s.Stop);
            Assert.IsNull(s.NextAt);
        }

        [TestMethod]
        public void The_first_finale_tick_starts_the_clock_and_the_launch_comes_one_interval_later()
        {
            var first = Step(DriftDefensePhase.Finale, null);

            Assert.IsFalse(first.Launch);
            Assert.AreEqual(T0.AddSeconds(20), first.NextAt);

            Assert.IsFalse(Step(DriftDefensePhase.Finale, first.NextAt, secondsIn: 19).Launch);

            var due = Step(DriftDefensePhase.Finale, first.NextAt, secondsIn: 20);

            Assert.IsTrue(due.Launch);
            Assert.AreEqual(T0.AddSeconds(40), due.NextAt, "the interval runs from the launch");
        }

        [TestMethod]
        public void A_due_launch_waits_for_a_boss_the_knight_the_dial_the_live_runs_and_an_eligible_player()
        {
            var at = T0;

            Assert.IsFalse(Step(DriftDefensePhase.Finale, at, boss: false).Launch, "no finale boss standing");
            Assert.IsFalse(Step(DriftDefensePhase.Finale, at, knight: false).Launch, "knight down");
            Assert.IsFalse(Step(DriftDefensePhase.Finale, at, on: false).Launch, "dial off");
            Assert.IsFalse(Step(DriftDefensePhase.Finale, at, live: 3).Launch, "the last volley is still rolling");

            var skipped = Step(DriftDefensePhase.Finale, at, players: 0);

            Assert.IsFalse(skipped.Launch);
            Assert.IsTrue(skipped.SkippedNoPlayer, "nobody to aim at: skipped (and logged, throttled)");
            Assert.AreEqual(at, skipped.NextAt, "retried next tick");
        }

        [TestMethod]
        public void Lingering_and_dial_off_stop_the_live_runs()
        {
            var lingering = Step(DriftDefensePhase.Lingering, T0, live: 3);

            Assert.IsTrue(lingering.Stop);
            Assert.AreEqual("finale over", lingering.StopReason);
            Assert.IsNull(lingering.NextAt, "the clock resets outside the finale");

            var off = Step(DriftDefensePhase.Finale, T0, live: 3, on: false);

            Assert.IsTrue(off.Stop);
            Assert.AreEqual("hazards off", off.StopReason);

            Assert.IsFalse(Step(DriftDefensePhase.Over, null, live: 0).Stop, "nothing live: nothing to stop");
        }

        private sealed class Port : IDriftHazardPort
        {
            public readonly List<(HazardRegion Region, string Kind, HazardArgs Args)> Started = new List<(HazardRegion, string, HazardArgs)>();
            public readonly List<int> Stopped = new List<int>();
            private int next;

            /// <summary>Runs inside Start, after the run exists: an end path landing mid-launch.</summary>
            public Action OnStart;

            public int Start(HazardRegion region, string kind, HazardArgs args, IHazardHost host, out string error)
            {
                error = null;
                Started.Add((region, kind, args));
                OnStart?.Invoke();
                return ++next;
            }

            public void Stop(int runId, string reason) => Stopped.Add(runId);
        }

        private static Position At(ushort landblock, float x, float y, float z = 10f) => new Position(((uint)landblock << 16) | 0x0001, x, y, z, 0f, 0f, 0f, 1f, 0);

        [TestMethod]
        public void A_launch_hands_the_port_one_ball_run_per_portal_at_its_centre_in_the_anchor_frame()
        {
            DefaultPropertyManager.LoadDefaultProperties();

            var keys = DriftTierTunables.KeysFor("summoning");
            var port = new Port();
            var host = new DriftHazardHost("summoning", 250);
            var portal = new DriftDefensePortalDef { Wcid = 1, BearingDegrees = 0, Distance = 50 };
            var s = new DriftDefenseSession
            {
                Tier = new DriftTierDef { Id = "summoning", MinPlayerTargetLevel = 250 },
                DialKeys = keys,
                Def = new DriftDefenseDef { FinaleHazard = new DriftFinaleHazardDef { Kind = "balls", Element = "fire", From = "portals", Radius = 75, HalfHeight = 15 } },
                Anchor = At(0x7F7F, 150f, 96f),
                Portals = new[]
                {
                    new DriftDefensePortal(portal, default, At(0x7F7F, 150f, 146f), null),
                    new DriftDefensePortal(portal, default, At(0x7F7F, 107f, 71f), null),
                    new DriftDefensePortal(portal, default, At(0x807F, 1f, 71f), null),    // across the east edge: anchor-frame x 193
                },
                FinaleHazardHost = host,
                HazardPort = port,
            };

            try
            {
                PropertyManager.ModifyDouble(keys.HazardPct, 0.33);

                DriftDefenseRunner.ApplyFinaleHazard(s, new DriftFinaleHazardStep(false, null, true, false, T0), T0);
            }
            finally
            {
                PropertyManager.ModifyDouble(keys.HazardPct, DriftTierTunables.DefaultHazardPct);
            }

            Assert.AreEqual(3, port.Started.Count);
            Assert.IsTrue(port.Started.All(r => r.Kind == HazardMechanicRegistry.Balls));

            var pairs = port.Started.Select(r => (r.Args.GetDouble("cx", -1, -999, 999), r.Args.GetDouble("cy", -1, -999, 999))).ToArray();

            CollectionAssert.AreEqual(new[] { (150.0, 146.0), (107.0, 71.0), (193.0, 71.0) }, pairs);
            Assert.IsTrue(port.Started.All(r => r.Args.GetDouble("pct", -1, -1, 9) == 0.33), "pct: the seeded dial, read at the launch");
            Assert.IsTrue(port.Started.All(r => r.Region.Landblock == 0x7F7F && r.Region.Contains(150f, 96f + 74f)), "the arena round the anchor");
            Assert.AreEqual(3, host.LiveCount);

            DriftDefenseRunner.ApplyFinaleHazard(s, new DriftFinaleHazardStep(true, "finale over", false, false, null), T0);
            CollectionAssert.AreEquivalent(new[] { 1, 2, 3 }, port.Stopped);
            Assert.AreEqual(0, host.LiveCount);
        }

        private static DriftDefenseSession Session(Port port, DriftHazardHost host)
        {
            var portal = new DriftDefensePortalDef { Wcid = 1, BearingDegrees = 0, Distance = 50 };

            return new DriftDefenseSession
            {
                Tier = new DriftTierDef { Id = "summoning", MinPlayerTargetLevel = 250 },
                DialKeys = DriftTierTunables.KeysFor("summoning"),
                Def = new DriftDefenseDef { FinaleHazard = new DriftFinaleHazardDef { Kind = "balls", Element = "fire", From = "portals", Radius = 75, HalfHeight = 15 } },
                Anchor = At(0x7F7F, 150f, 96f),
                Portals = new[]
                {
                    new DriftDefensePortal(portal, default, At(0x7F7F, 150f, 146f), null),
                    new DriftDefensePortal(portal, default, At(0x7F7F, 107f, 71f), null),
                },
                FinaleHazardHost = host,
                HazardPort = port,
            };
        }

        [TestMethod]
        public void An_end_landing_during_the_launch_stops_the_runs_it_started()
        {
            DefaultPropertyManager.LoadDefaultProperties();

            foreach (var end in new Action<DriftDefenseSession>[] { s => s.Finished = true, s => s.Won = true, s => s.Stopped = true })
            {
                var port = new Port();
                var host = new DriftHazardHost("summoning", 250);
                var s = Session(port, host);
                port.OnStart = () => end(s);

                DriftDefenseRunner.ApplyFinaleHazard(s, new DriftFinaleHazardStep(false, null, true, false, T0), T0);

                Assert.AreEqual(2, port.Started.Count);
                CollectionAssert.AreEquivalent(new[] { 1, 2 }, port.Stopped, "both runs stopped in the same call");
                Assert.AreEqual(0, host.LiveCount);
            }
        }

        [TestMethod]
        public void The_master_switch_off_does_not_stop_a_running_finale_only_the_dial_does()
        {
            DefaultPropertyManager.LoadDefaultProperties();

            var keys = DriftTierTunables.KeysFor("summoning");
            var master = PropertyManager.GetBool("drift_tiers_enabled").Item;
            var dial = PropertyManager.GetBool(keys.HazardsEnabled).Item;

            try
            {
                PropertyManager.ModifyBool("drift_tiers_enabled", false);
                PropertyManager.ModifyBool(keys.HazardsEnabled, true);

                var port = new Port();
                var host = new DriftHazardHost("summoning", 250);
                var s = Session(port, host);

                DriftDefenseRunner.ApplyFinaleHazard(s, DriftHazardRules.FinaleStep(DriftDefensePhase.Finale, true, true,
                    DriftTierTunables.HazardsEnabled(keys), 1, 0, T0, T0, 20), T0);

                Assert.AreEqual(2, port.Started.Count, "master off, dial on: the running finale keeps its hazard");
            }
            finally
            {
                PropertyManager.ModifyBool("drift_tiers_enabled", master);
                PropertyManager.ModifyBool(keys.HazardsEnabled, dial);
            }

            var tick = PooledLootSourceText.MethodBody(Runner, "private void TickSession(DriftDefenseSession s, DateTime now)");

            Assert.IsFalse(Regex.IsMatch(tick, @"MasterSwitch|drift_tiers_enabled"), "the finale hazard decision reads only the tier's dial");
        }

        [TestMethod]
        public void Each_portal_s_balls_take_that_portal_s_element_and_a_portal_naming_none_takes_the_block_s()
        {
            DefaultPropertyManager.LoadDefaultProperties();

            var port = new Port();
            var host = new DriftHazardHost("summoning", 250);
            var s = Session(port, host);
            DriftDefensePortal P(string element, float x, float y) => new DriftDefensePortal(new DriftDefensePortalDef { Wcid = 1, Distance = 50, HazardElement = element }, default, At(0x7F7F, x, y), null);

            s = new DriftDefenseSession
            {
                Tier = s.Tier, DialKeys = s.DialKeys, Def = s.Def, Anchor = s.Anchor, FinaleHazardHost = host, HazardPort = port,
                Portals = new[] { P("frost", 150f, 146f), P("fire", 107f, 71f), P("lightning", 193f, 71f), P(null, 150f, 50f) },
            };

            DriftDefenseRunner.ApplyFinaleHazard(s, new DriftFinaleHazardStep(false, null, true, false, T0), T0);

            Assert.AreEqual(4, port.Started.Count);

            var types = port.Started.Select(r => new HazardRun(1, r.Kind, null, r.Region, HazardArgs.Merge(r.Args, HazardArgs.Parse(HazardDefaults.Balls)), 1, null, null, null, T0).Context.DamageType).ToArray();

            CollectionAssert.AreEqual(new[] { ACE.Entity.Enum.DamageType.Cold, ACE.Entity.Enum.DamageType.Fire, ACE.Entity.Enum.DamageType.Electric, ACE.Entity.Enum.DamageType.Fire }, types,
                "portal 0 frost, 1 fire, 2 lightning, and a portal naming none falls back to the block's fire");
        }

        private static string Runner => PooledLootSourceText.Read("Source/ACE.Server/DriftTiers/DriftDefenseRunner.cs");

        [TestMethod]
        public void The_runner_decides_under_the_gate_acts_after_it_and_stops_in_ClearField()
        {
            var tick = PooledLootSourceText.MethodBody(Runner, "private void TickSession(DriftDefenseSession s, DateTime now)");

            Assert.IsTrue(Regex.IsMatch(tick, @"lock \(s\.Gate\).*hazard = DriftHazardRules\.FinaleStep\(s\.Director\.Phase,.*DriftTierTunables\.HazardsEnabled\(s\.DialKeys\).*DriftTierTunables\.HazardIntervalSeconds\(s\.DialKeys\)\);\s*s\.NextFinaleHazardAt = hazard\.NextAt;", RegexOptions.Singleline),
                "the decision runs under the gate, on the dials read each tick");
            Assert.IsTrue(Regex.IsMatch(tick, @"if \(hazard != null\)\s*ApplyFinaleHazard\(s, hazard, now\);\s*\}$", RegexOptions.Singleline), "and is applied last, after the gate");

            var clear = PooledLootSourceText.MethodBody(Runner, "private static int ClearField(DriftDefenseSession s, bool includeKnight)");

            StringAssert.Contains(clear, "s.FinaleHazardHost.StopAll(s.HazardPort, \"field cleared\")");

            var start = PooledLootSourceText.MethodBody(Runner, "public void Start(DriftTierDef tier, Position position, DriftTierStarter starter)");

            StringAssert.Contains(start, "FinaleHazardHost = def.FinaleHazard != null ? new DriftHazardHost(tier.Id, tier.MinPlayerTargetLevel) : null,");
            StringAssert.Contains(Runner, "hazardPort: LiveDriftHazardPort.Instance);", "the live runner wires the live port");
        }
    }
}
