using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Entity.Enum;
using ACE.Server.Avatars.Gauntlet;
using ACE.Server.WorldObjects;

using static ACE.Server.Tests.Avatars.Gauntlet.GauntletFighterFixtures;

namespace ACE.Server.Tests.Avatars.Gauntlet
{
    /// <summary>
    /// At most one live Avatar fighter per run slot, whatever the order the world thread's hook calls and the arena
    /// landblock's queue drains interleave in (player report 2026-11-28: two Avatars in one Gauntlet arena). Each hook call
    /// runs on the world thread and queues its world work; the landblock drains that queue in FIFO order at a time the world
    /// thread does not control. These tests enumerate every choice of "the landblock drained here or not" between a fixed
    /// sequence of world-thread calls, for the three placements that can be in flight (the Staging spawn, a respawn, and the
    /// replacement of a fighter that left without dying), and count the fighters the real LiveGauntletFighterHooks put into
    /// the world. Mutation-proved by hand (2026-11-28): removing the landblock-side re-check in Ensure's queued placement
    /// (both halves: the PlacePending test and the live-fighter test; either half alone still holds under FIFO) makes the
    /// spawn and respawn cases place more than one; dropping the "!f.IsDestroyed" test in ReplaceIfLost makes the respawn
    /// and lost cases place more than one. The queued Staging spawn's own re-check (2026-11-28) is pinned by the repeated
    /// spawn case: without it a second Spawn places a second fighter, and without its pending-flag settle a later death is
    /// replaced by Ensure before the respawn timer; its "nothing pending" early return is pinned by the second-spawn case
    /// (a spawn queued behind a placement whose fighter dies first): without it that spawn places a fighter at once.
    /// </summary>
    [TestClass]
    public class GauntletFighterPlacementOrderingTests
    {
        [ClassInitialize]
        public static void Init(TestContext _) => EnsureInitialized();

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<IsDestroyed>k__BackingField")]
        private static extern ref bool IsDestroyedField(WorldObject wo);

        /// <summary>Placed, and neither destroyed by the hooks, lost, nor killed.</summary>
        private static int Live(FighterRunHarness h, ICollection<GauntletAvatarFighter> gone) =>
            h.Placed.Count(f => !h.Destroyed.Contains(f) && !gone.Contains(f) && !f.IsDestroyed);

        /// <summary>
        /// Runs <paramref name="calls"/> in order, draining the landblock queue after call i when bit i of
        /// <paramref name="mask"/> is set, then drains once more. Asserts at most one live fighter after every step.
        /// </summary>
        private static void Interleave(FighterRunHarness h, IReadOnlyList<Action> calls, int mask, ICollection<GauntletAvatarFighter> gone, string label)
        {
            for (var i = 0; i < calls.Count; i++)
            {
                calls[i]();

                if ((mask & (1 << i)) != 0)
                    h.Drain();

                Assert.IsTrue(Live(h, gone) <= 1, $"{label} mask {mask}: {Live(h, gone)} live fighters after call {i}");
            }

            h.Drain();
            Assert.IsTrue(Live(h, gone) <= 1, $"{label} mask {mask}: {Live(h, gone)} live fighters after the final drain");
        }

        [TestMethod]
        public void StagingSpawn_InFlight_WithEnsureChecks_PlacesOneFighter()
        {
            foreach (var failFirst in new[] { false, true })
            {
                const int calls = 4;

                for (var mask = 0; mask < 1 << calls; mask++)
                {
                    var h = new FighterRunHarness { FailPlacements = failFirst ? 1 : 0 };
                    var run = h.Start();
                    var label = $"spawn (first placement {(failFirst ? "refused" : "accepted")})";

                    // the copy opens and Staging begins on the run's tick; the landblock has not drained yet
                    TickToStagingSpawn(h, run);
                    Assert.IsTrue(h.Queue.Count > 0, "fixture: the Staging spawn is queued, not yet run");

                    var gone = new HashSet<GauntletAvatarFighter>();
                    Interleave(h, Enumerable.Repeat<Action>(() => h.Hooks.Ensure(run), calls).ToList(), mask, gone, label);

                    // settle: one more check and drain, the way the run's 5 s check would
                    h.Hooks.Ensure(run);
                    h.Drain();

                    Assert.AreEqual(1, h.Placed.Count, $"{label} mask {mask}: exactly one fighter placed for the run");
                    Assert.AreSame(h.Placed[0], h.Hooks.SlotFor(run).Fighter, $"{label} mask {mask}: the slot holds it");
                    Assert.IsFalse(h.Hooks.SlotFor(run).PlacePending, $"{label} mask {mask}: no placement left pending");
                }
            }
        }

        /// <summary>Ticks the run (no drain) until Staging has queued the spawn.</summary>
        private static void TickToStagingSpawn(FighterRunHarness h, GauntletRun run)
        {
            for (var i = 0; i < 4 && h.Queue.Count == 0; i++)
            {
                h.Now = h.Now.AddSeconds(0.5);
                h.Manager.TickAt(h.Now);
            }

            Assert.AreEqual(GauntletState.Staging, run.State, "fixture: the run is Staging");
            Assert.AreEqual(0, h.Placed.Count, "fixture: nothing placed before the landblock drains");
        }

        [TestMethod]
        public void RepeatedSpawn_InFlight_PlacesOneFighter_AndADeathStillWaitsForTheTimer()
        {
            const int calls = 4;

            for (var mask = 0; mask < 1 << calls; mask++)
            {
                var h = new FighterRunHarness();
                var run = h.Start();
                TickToStagingSpawn(h, run);

                var gone = new HashSet<GauntletAvatarFighter>();
                var sequence = new List<Action>
                {
                    () => h.Hooks.Spawn(run),
                    () => h.Hooks.Ensure(run),
                    () => h.Hooks.Spawn(run),
                    () => h.Hooks.Ensure(run),
                };

                Interleave(h, sequence, mask, gone, "repeated spawn");

                Assert.AreEqual(1, h.Placed.Count, $"repeated spawn mask {mask}: exactly one fighter placed for the run");
                Assert.AreSame(h.Placed[0], h.Hooks.SlotFor(run).Fighter);
                Assert.IsFalse(h.Hooks.SlotFor(run).PlacePending, $"repeated spawn mask {mask}: a spawn that found a fighter settles the pending flag");

                // A death after it must wait for the respawn timer: a pending flag left behind would let Ensure place at once.
                h.Placed[0].OnDeath(null, DamageType.Slash);
                gone.Add(h.Placed[0]);
                h.Advance(GauntletRun.FighterCheckSeconds * 2 + 0.5);
                Assert.AreEqual(1, h.Placed.Count, $"repeated spawn mask {mask}: no placement before the respawn timer");
            }
        }

        [TestMethod]
        public void SecondSpawn_QueuedBehindAPlacement_WhoseFighterDiesFirst_LeavesTheReturnToTheTimer()
        {
            var h = new FighterRunHarness();
            var run = h.Start();
            TickToStagingSpawn(h, run);

            // A second Spawn queued behind the first: both actions wait on the landblock.
            h.Hooks.Spawn(run);

            // The landblock runs actions one at a time until the first spawn has placed its fighter.
            while (h.Placed.Count == 0)
            {
                Assert.IsTrue(h.Queue.Count > 0, "fixture: the first spawn never placed");
                var next = h.Queue[0];
                h.Queue.RemoveAt(0);
                next();
            }

            var first = h.Placed.Single();
            Assert.IsFalse(h.Hooks.SlotFor(run).PlacePending, "fixture: the first placement settled the flag");
            Assert.IsTrue(h.Queue.Count > 0, "fixture: the second spawn is still queued");

            // That fighter dies before the second spawn's action runs: the slot is empty and nothing is pending.
            first.OnDeath(null, DamageType.Slash);
            Assert.IsNull(h.Hooks.SlotFor(run).Fighter, "fixture: the death emptied the slot");

            h.Drain();
            Assert.AreEqual(1, h.Placed.Count, "the late spawn places nothing: the death is the respawn timer's to answer");

            h.Advance(GauntletRun.FighterCheckSeconds * 2 + 0.5);
            Assert.AreEqual(1, h.Placed.Count, "no replacement before the respawn timer");
        }

        [TestMethod]
        public void Respawn_InFlight_WithEnsureAndRestamp_PlacesOneReplacement()
        {
            const int calls = 4;

            for (var mask = 0; mask < 1 << calls; mask++)
            {
                var h = new FighterRunHarness();
                var run = h.StartActive();
                var first = h.Placed.Single();
                var gone = new HashSet<GauntletAvatarFighter> { first };

                first.OnDeath(null, DamageType.Slash);
                Assert.IsNull(h.Hooks.SlotFor(run).Fighter, "fixture: the death emptied the slot");

                var plan = FighterRunHarness.DefaultPlan(2);
                var sequence = new List<Action>
                {
                    () => h.Hooks.Respawn(run),
                    () => h.Hooks.Ensure(run),
                    () => h.Hooks.Restamp(run, plan),
                    () => h.Hooks.Ensure(run),
                };

                Interleave(h, sequence, mask, gone, "respawn");

                Assert.AreEqual(2, h.Placed.Count, $"respawn mask {mask}: the first fighter and exactly one respawn");
                Assert.AreSame(h.Placed[1], h.Hooks.SlotFor(run).Fighter, $"respawn mask {mask}: the slot holds the respawn");
            }
        }

        [TestMethod]
        public void LostFighter_ReplacementInFlight_WithEnsureAndRestamp_PlacesOneReplacement()
        {
            const int calls = 4;

            for (var mask = 0; mask < 1 << calls; mask++)
            {
                var h = new FighterRunHarness();
                var run = h.StartActive();
                var first = h.Placed.Single();
                var gone = new HashSet<GauntletAvatarFighter> { first };

                // a heartbeat rot or an unload: a bare destroy, no death reported
                IsDestroyedField(first) = true;

                var plan = FighterRunHarness.DefaultPlan(2);
                var sequence = new List<Action>
                {
                    () => h.Hooks.Ensure(run),
                    () => h.Hooks.Restamp(run, plan),
                    () => h.Hooks.Ensure(run),
                    () => h.Hooks.Restamp(run, plan),
                };

                Interleave(h, sequence, mask, gone, "lost");

                Assert.AreEqual(2, h.Placed.Count, $"lost mask {mask}: the lost fighter and exactly one replacement");
                Assert.AreSame(h.Placed[1], h.Hooks.SlotFor(run).Fighter, $"lost mask {mask}: the slot holds the replacement");
            }
        }
    }
}
