using System;

using ACE.Entity;
using ACE.Server.ThreadDungeons;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests.ThreadDungeons
{
    /// <summary>
    /// Discord bug-reports post 1574892157284651028 ("Thread death -> lifestone"): a player killed a second time while
    /// their first death was still in progress (a dead player can be healed back above zero health, for example by Second
    /// Wind on a kill their damage-over-time lands) went to their LIFESTONE. The first death's teleport spends the
    /// EphemeralRealmExitTo stamp, so the second Die() pass found it empty, or found the player already outside the run's
    /// instance and took the normal-death branch.
    ///
    /// Player.Die() now ignores a call while a death sequence is in progress (PlayerDeathGuard, see PlayerDeathGuardTests),
    /// so a second lethal hit never reaches the Thread latch or queues a second teleport. These scenarios replay the same
    /// hit orders through the guard and the ThreadDeathReturn rules, in the order Die() and ThreadSafeTeleportOnDeath() call
    /// them; the wiring is pinned on source text. No PropertyManager key is read by anything here.
    /// </summary>
    [TestClass]
    public class ThreadDeathReturnTests
    {
        private const string PlayerDeathPath = "Source/ACE.Server/WorldObjects/Player_Death.cs";

        private static readonly Position GemSpot = new Position(0x7D640013, 10f, 20f, 0f, 0f, 0f, 0f, 1f, 0);
        private static readonly Position OtherTown = new Position(0xA9B40019, 84f, 7f, 94f, 0f, 0f, 0f, 1f, 0);

        /// <summary>The death state one player carries across Die() calls, as Player holds it.</summary>
        private sealed class Dying
        {
            public long Claim;
            public bool InDeathProcess { get => Claim != 0; set => Claim = value ? Claim : 0; }
            public ThreadDeathLatch Latch;
            public int Teleports;
        }

        /// <summary>
        /// One Die() call: the re-entry guard first, then (only when it runs) the latch exactly as Die() takes it. Returns
        /// false when the guard ignored the call, which then queues no teleport.
        /// </summary>
        private static bool DiePass(Dying player, long nowMs, bool inRunNow, Position stamp)
        {
            if (PlayerDeathGuard.TryClaim(ref player.Claim, nowMs) == PlayerDeathEntry.InProgress)
                return false;

            player.Latch = ThreadDeathReturn.Latch(inRunNow, stamp);
            return true;
        }

        /// <summary>The Thread branch of ThreadSafeTeleportOnDeath: the exit it resolves, and the stamp spent.</summary>
        private static Position TeleportPass(Dying player, ref Position stamp)
        {
            player.Teleports++;
            var exit = ThreadDeathReturn.ExitFor(stamp, player.Latch);
            stamp = null;
            return exit;
        }

        [TestMethod]
        public void A_second_death_inside_the_run_before_the_first_teleport_is_ignored_and_the_one_teleport_reaches_the_thread_exit()
        {
            var stamp = new Position(GemSpot);
            var player = new Dying();

            Assert.IsTrue(DiePass(player, 1_000, inRunNow: true, stamp));
            Assert.IsFalse(DiePass(player, 2_000, inRunNow: true, stamp), "the second lethal hit is ignored: no second dieChain");

            var first = TeleportPass(player, ref stamp);

            Assert.AreEqual(1, player.Teleports, "one death sequence, one teleport");
            Assert.IsNotNull(first);
            Assert.AreEqual(GemSpot.Cell, first.Cell, "the teleport: the gem spot");
            Assert.IsTrue(player.Latch.InThread, "still a Thread death (no vitae, no item loss)");
        }

        [TestMethod]
        public void A_second_death_after_landing_outside_but_before_the_sequence_ends_is_ignored()
        {
            var stamp = new Position(GemSpot);
            var player = new Dying();

            DiePass(player, 1_000, inRunNow: true, stamp);
            var first = TeleportPass(player, ref stamp);

            // landed at the exit, IsInDeathProcess still true (the 3 s arrival delay has not run): outside any run now.
            // Before the guard this pass re-latched outside the run and its own teleport went to the lifestone.
            Assert.IsFalse(DiePass(player, 6_000, inRunNow: false, stamp), "ignored: the sequence is still in progress");

            Assert.AreEqual(1, player.Teleports, "no second teleport, so no lifestone trip");
            Assert.IsTrue(player.Latch.InThread, "the sequence keeps its Thread latch");
            Assert.AreEqual(GemSpot.Cell, first.Cell);
        }

        [TestMethod]
        public void A_fresh_death_outside_any_run_after_a_finished_thread_death_goes_to_the_lifestone()
        {
            var stamp = new Position(GemSpot);
            var player = new Dying();

            DiePass(player, 1_000, inRunNow: true, stamp);
            TeleportPass(player, ref stamp);
            player.InDeathProcess = false; // the death sequence completed (IsInDeathProcess = false at the end of the arrival chain)

            Assert.IsTrue(DiePass(player, 20_000, inRunNow: false, stamp));

            Assert.IsFalse(player.Latch.InThread, "a new death sequence outside a run is a normal death");
            Assert.IsNull(ThreadDeathReturn.ExitFor(stamp, player.Latch), "nothing overrides the lifestone");
        }

        [TestMethod]
        public void A_death_after_a_stuck_thread_sequence_is_latched_fresh()
        {
            var stamp = new Position(GemSpot);
            var player = new Dying();

            DiePass(player, 1_000, inRunNow: true, stamp);
            TeleportPass(player, ref stamp);
            // the arrival chain never ran (an action threw): IsInDeathProcess is stuck true

            Assert.IsTrue(DiePass(player, 1_000 + PlayerDeathGuard.StaleAfterMs, inRunNow: false, stamp), "a stuck sequence never blocks a new death");
            Assert.IsFalse(player.Latch.InThread, "the new death outside a run is a normal death, not a carried-over Thread latch");
        }

        [TestMethod]
        public void A_thread_death_whose_stamp_is_spent_before_the_teleport_still_reaches_the_latched_exit()
        {
            var stamp = new Position(GemSpot);
            var player = new Dying();

            DiePass(player, 1_000, inRunNow: true, stamp);
            stamp = null; // spent during the death animation (an admin instance command clears it, for one)

            var exit = TeleportPass(player, ref stamp);

            Assert.IsNotNull(exit, "the latched copy, not the lifestone");
            Assert.AreEqual(GemSpot.Cell, exit.Cell);
        }

        [TestMethod]
        public void A_single_thread_death_resolves_the_live_stamp_exactly_as_before()
        {
            var stamp = new Position(OtherTown);
            var latch = ThreadDeathReturn.Latch(true, stamp);

            Assert.IsTrue(latch.InThread);
            Assert.AreEqual(OtherTown.Cell, ThreadDeathReturn.ExitFor(stamp, latch).Cell);

            // the live stamp always wins over the latched copy
            var restamped = new Position(GemSpot);
            Assert.AreEqual(GemSpot.Cell, ThreadDeathReturn.ExitFor(restamped, latch).Cell);
        }

        [TestMethod]
        public void The_latched_exit_is_a_copy_not_the_stamp_object()
        {
            var stamp = new Position(GemSpot);
            var latch = ThreadDeathReturn.Latch(true, stamp);

            Assert.IsFalse(ReferenceEquals(stamp, latch.Exit));
        }

        [TestMethod]
        public void A_non_thread_death_never_gets_a_thread_exit()
        {
            var latch = ThreadDeathReturn.Latch(false, GemSpot);
            Assert.IsFalse(latch.InThread);
            Assert.IsNull(latch.Exit);
            Assert.AreSame(GemSpot, ThreadDeathReturn.ExitFor(GemSpot, latch), "a non-thread caller still sees the live stamp, unchanged");
            Assert.IsNull(ThreadDeathReturn.ExitFor(null, latch));

        }

        // ---------------------------------------------------------------------------------------------
        // Source pins for the wiring that needs a live Player
        // ---------------------------------------------------------------------------------------------

        [TestMethod]
        public void Die_guards_re_entry_before_setting_the_flag_and_latches_through_the_rule()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read(PlayerDeathPath),
                "protected override void Die(DamageHistoryInfo lastDamager, DamageHistoryInfo topDamager)");

            var read = body.IndexOf("if (!TryStartDeathSequence())", StringComparison.Ordinal);
            var latch = body.IndexOf("dynamicDungeonDeathInProgress = ACE.Server.ThreadDungeons.ThreadDungeonManager.GetRun(Location.Instance) != null;", StringComparison.Ordinal);
            var hooks = body.IndexOf("ACE.Server.ThreadDungeons.ThreadDungeonManager.OnMemberDied(this, Location.Instance);", StringComparison.Ordinal);
            var rule = body.IndexOf("threadDeathLatch = ACE.Server.ThreadDungeons.ThreadDeathReturn.Latch(dynamicDungeonDeathInProgress, GetPosition(PositionType.EphemeralRealmExitTo));", StringComparison.Ordinal);
            var apply = body.IndexOf("dynamicDungeonDeathInProgress = threadDeathLatch.InThread;", StringComparison.Ordinal);
            var vitae = body.IndexOf("!ThreadDungeonDeathInProgress", StringComparison.Ordinal);

            Assert.IsTrue(read >= 0, $"Die() claims the death atomically first: read={read}");
            Assert.IsFalse(body.Contains("deathAlreadyInProgress"), "the re-entered keep-prior latch is gone: the guard means a re-entered Die() never reaches it");
            Assert.IsTrue(latch > read && hooks > latch, $"latch={latch} hooks={hooks}");
            Assert.IsTrue(rule > hooks, $"the rule runs after the per-run hooks, which stay on the fresh in-run read: rule={rule} hooks={hooks}");
            Assert.IsTrue(apply > rule && vitae > apply, $"the merged latch is what the vitae site reads: apply={apply} vitae={vitae}");
        }

        [TestMethod]
        public void TeleportOnDeath_resolves_the_thread_exit_through_the_rule_and_never_clears_the_latch()
        {
            var source = PooledLootSourceText.Read(PlayerDeathPath);
            var body = PooledLootSourceText.MethodBody(source, "public void ThreadSafeTeleportOnDeath()");

            var branch = body.IndexOf("else if (SurvivalChallengeDeathInProgress || WaveChallengeDeathInProgress || SpeedChallengeDeathInProgress || ThreadDungeonDeathInProgress)", StringComparison.Ordinal);
            var stamp = body.IndexOf("var exitTo = GetPosition(PositionType.EphemeralRealmExitTo);", branch, StringComparison.Ordinal);
            var rule = body.IndexOf("exitTo = ACE.Server.ThreadDungeons.ThreadDeathReturn.ExitFor(exitTo, threadDeathLatch);", branch, StringComparison.Ordinal);
            var resolve = body.IndexOf("newPosition = (exitTo != null ? new Position(exitTo) : Sanctuary) ?? Instantiation ?? Location;", branch, StringComparison.Ordinal);

            Assert.IsTrue(branch >= 0 && stamp > branch && rule > stamp && resolve > rule, $"branch={branch} stamp={stamp} rule={rule} resolve={resolve}");

            // The latch is only ever overwritten by the next Die() that gets past the re-entry guard.
            Assert.IsFalse(body.Contains("threadDeathLatch ="), "the latch is never reset inside the teleport");
            Assert.AreEqual(1, CountOf(source, "threadDeathLatch = "), "assigned in Die() only");
        }

        /// <summary>
        /// The tests above model the end of a death sequence with <c>InDeathProcess = false</c>. That is what makes a later
        /// Die() a FRESH death rather than one the re-entry guard ignores, and in the server it is the arrival chain's
        /// <c>IsInDeathProcess = false;</c>, which runs only after the death teleport. Pinned here so the guarantee cannot
        /// silently lose its basis.
        /// </summary>
        [TestMethod]
        public void TeleportOnDeath_ends_the_death_sequence_only_after_the_teleport()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read(PlayerDeathPath), "public void ThreadSafeTeleportOnDeath()");

            var teleport = body.IndexOf("WorldManager.ThreadSafeTeleport(", StringComparison.Ordinal);
            var end = body.IndexOf("IsInDeathProcess = false;", teleport < 0 ? 0 : teleport, StringComparison.Ordinal);

            Assert.IsTrue(teleport >= 0 && end > teleport, $"the sequence ends inside the teleport's arrival callback: teleport={teleport} end={end}");
        }

        private static int CountOf(string text, string token)
        {
            var count = 0;
            for (var i = text.IndexOf(token, StringComparison.Ordinal); i >= 0; i = text.IndexOf(token, i + token.Length, StringComparison.Ordinal))
                count++;
            return count;
        }
    }
}
