using System;

using ACE.Server.Tests.ThreadDungeons;
using ACE.Server.WorldObjects;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ACE.Server.Tests
{
    /// <summary>
    /// Player.Die re-entry guard (Discord bug-reports post 1574892157284651028 was the Thread-shaped symptom). A dead
    /// player can be healed back above zero health while their death sequence runs, and every damage sink calls Die()
    /// again on the next lethal hit. Before the guard each call queued its own dieChain: a second corpse, a second vitae
    /// penalty, a second death teleport, and a second arrival chain that could clear IsInDeathProcess for a later death.
    ///
    /// The guard ignores a Die() while the sequence is in progress, for every death type, since it is the first thing
    /// Die() does. Its one risk is a flag that never clears (a dropped chain), which would make the player unkillable,
    /// so an in-progress sequence older than <see cref="PlayerDeathGuard.StaleAfterMs"/> counts as stuck and a new
    /// Die() runs as a fresh death.
    ///
    /// A Player cannot be constructed in this harness, so the decision is driven through the pure rule, replaying the
    /// order Die() and the arrival chain use it in, and the wiring is pinned on source text. No PropertyManager key is
    /// read by anything here.
    /// </summary>
    [TestClass]
    public class PlayerDeathGuardTests
    {
        private const string PlayerDeathPath = "Source/ACE.Server/WorldObjects/Player_Death.cs";

        /// <summary>The death state the guard reads and Die() / the arrival chain write, as Player holds it.</summary>
        private sealed class DyingPlayer
        {
            public long Claim;
            public int SequencesRun;
            public int Ignored;

            /// <summary>One Die() call: the atomic claim first, then (when it wins) the start of a new sequence.</summary>
            public PlayerDeathEntry Die(long nowMs)
            {
                var entry = PlayerDeathGuard.TryClaim(ref Claim, nowMs);

                if (entry == PlayerDeathEntry.InProgress)
                {
                    Ignored++;
                    return entry;
                }

                SequencesRun++;
                return entry;
            }

            public int DeathMessagesSent;

            /// <summary>
            /// One Player.OnDeath call: the same guard, read BEFORE Die() sets IsInDeathProcess, so the first death still
            /// sends its messages and kill credit, and a death in progress sends none.
            /// </summary>
            public void OnDeath(long nowMs)
            {
                if (PlayerDeathGuard.Classify(Claim != 0, Claim, nowMs) == PlayerDeathEntry.InProgress)
                    return;

                DeathMessagesSent++;
            }

            /// <summary>The damage sinks' death tail: OnDeath, then Die.</summary>
            public void Killed(long nowMs)
            {
                OnDeath(nowMs);
                Die(nowMs);
            }

            /// <summary>The end of the arrival chain.</summary>
            public void Arrive() => Claim = 0;
        }

        [TestMethod]
        public void No_death_in_progress_is_a_fresh_death()
        {
            Assert.AreEqual(PlayerDeathEntry.Fresh, PlayerDeathGuard.Classify(false, 0, 0));
            Assert.AreEqual(PlayerDeathEntry.Fresh, PlayerDeathGuard.Classify(false, 1000, 999_999));
        }

        [TestMethod]
        public void A_death_while_the_sequence_is_in_progress_is_ignored()
        {
            Assert.AreEqual(PlayerDeathEntry.InProgress, PlayerDeathGuard.Classify(true, 10_000, 10_000));
            Assert.AreEqual(PlayerDeathEntry.InProgress, PlayerDeathGuard.Classify(true, 10_000, 15_000));
            Assert.AreEqual(PlayerDeathEntry.InProgress, PlayerDeathGuard.Classify(true, 10_000, 10_000 + PlayerDeathGuard.StaleAfterMs - 1));
        }

        [TestMethod]
        public void A_sequence_older_than_the_stale_limit_never_blocks_a_new_death()
        {
            Assert.AreEqual(PlayerDeathEntry.Stale, PlayerDeathGuard.Classify(true, 10_000, 10_000 + PlayerDeathGuard.StaleAfterMs));
            Assert.AreEqual(PlayerDeathEntry.Stale, PlayerDeathGuard.Classify(true, 10_000, long.MaxValue));

            // slightly in the future: a concurrent claim by a caller that read the clock later - still in progress
            Assert.AreEqual(PlayerDeathEntry.InProgress, PlayerDeathGuard.Classify(true, 10_005, 10_000));

            // absurdly far in the future cannot happen on a monotonic clock; if it ever does, fail open (never unkillable)
            Assert.AreEqual(PlayerDeathEntry.Stale, PlayerDeathGuard.Classify(true, 10_000 + PlayerDeathGuard.StaleAfterMs, 10_000));
        }

        [TestMethod]
        public void The_stale_limit_is_well_past_a_normal_death_sequence()
        {
            // dieChain: death animation (about 2-4 s) + 1 s, then the teleport, then the 3 s arrival delay. A limit inside
            // that would let a second hit run a second sequence again.
            Assert.IsTrue(PlayerDeathGuard.StaleAfterMs >= 30_000, $"StaleAfterMs={PlayerDeathGuard.StaleAfterMs}");
            Assert.IsTrue(PlayerDeathGuard.StaleAfterMs <= 300_000, "a stuck flag must not leave the player unkillable for long");
        }

        [TestMethod]
        public void Repeated_lethal_hits_during_one_death_run_one_sequence_and_the_next_death_runs_again()
        {
            var player = new DyingPlayer();

            Assert.AreEqual(PlayerDeathEntry.Fresh, player.Die(1_000));

            // healed above zero and hit again, twice, during the animation and in portal space
            Assert.AreEqual(PlayerDeathEntry.InProgress, player.Die(2_500));
            Assert.AreEqual(PlayerDeathEntry.InProgress, player.Die(6_000));

            Assert.AreEqual(1, player.SequencesRun, "exactly one corpse, one vitae penalty, one death teleport");
            Assert.AreEqual(2, player.Ignored);

            player.Arrive();

            Assert.AreEqual(PlayerDeathEntry.Fresh, player.Die(20_000), "a death after the sequence finished is a new death");
            Assert.AreEqual(2, player.SequencesRun);
        }

        [TestMethod]
        public void A_sequence_whose_arrival_never_ran_unblocks_after_the_stale_limit()
        {
            var player = new DyingPlayer();
            player.Die(1_000);

            // the arrival chain was dropped (an action threw): IsInDeathProcess stays true
            Assert.AreEqual(PlayerDeathEntry.InProgress, player.Die(1_000 + PlayerDeathGuard.StaleAfterMs - 1));
            Assert.AreEqual(PlayerDeathEntry.Stale, player.Die(1_000 + PlayerDeathGuard.StaleAfterMs));
            Assert.AreEqual(2, player.SequencesRun, "the stuck player dies again normally");

            // the stale re-run restarts the clock: an immediate further hit is inside the new sequence
            Assert.AreEqual(PlayerDeathEntry.InProgress, player.Die(1_000 + PlayerDeathGuard.StaleAfterMs + 10));
        }

        [TestMethod]
        public void A_second_lethal_hit_during_a_death_repeats_neither_the_death_messages_nor_the_sequence()
        {
            var player = new DyingPlayer();

            player.Killed(1_000);
            Assert.AreEqual(1, player.DeathMessagesSent, "the first death sends its messages, PK broadcast, kill credit and analytics row");
            Assert.AreEqual(1, player.SequencesRun);

            player.Killed(3_000);
            player.Killed(7_000);
            Assert.AreEqual(1, player.DeathMessagesSent, "no repeated death messages, PK broadcast, kill credit or analytics row");
            Assert.AreEqual(1, player.SequencesRun);

            player.Arrive();
            player.Killed(30_000);
            Assert.AreEqual(2, player.DeathMessagesSent, "the next real death announces normally");
            Assert.AreEqual(2, player.SequencesRun);

            // stuck sequence: both run again past the stale limit
            player.Killed(30_000 + PlayerDeathGuard.StaleAfterMs);
            Assert.AreEqual(3, player.DeathMessagesSent);
            Assert.AreEqual(3, player.SequencesRun);
        }

        [TestMethod]
        public void The_claim_stores_flag_and_start_time_in_one_word()
        {
            long claim = 0;

            Assert.AreEqual(PlayerDeathEntry.Fresh, PlayerDeathGuard.TryClaim(ref claim, 5_000));
            Assert.AreEqual(5_000, claim, "claimed: the word is the start time");
            Assert.AreEqual(PlayerDeathEntry.InProgress, PlayerDeathGuard.TryClaim(ref claim, 6_000));
            Assert.AreEqual(5_000, claim, "an ignored call leaves the claim untouched");
            Assert.AreEqual(PlayerDeathEntry.Stale, PlayerDeathGuard.TryClaim(ref claim, 5_000 + PlayerDeathGuard.StaleAfterMs));
            Assert.AreEqual(5_000 + PlayerDeathGuard.StaleAfterMs, claim, "a stale claim is taken over and restamped");

            claim = 0;
            Assert.AreEqual(PlayerDeathEntry.Fresh, PlayerDeathGuard.TryClaim(ref claim, 0));
            Assert.AreEqual(1, claim, "a zero clock still claims (floored at 1, never the idle value)");
        }

        /// <summary>Many threads released together on one idle claim: exactly one starts the sequence, every round.</summary>
        [TestMethod]
        public void Concurrent_deaths_on_an_idle_player_start_exactly_one_sequence()
        {
            AssertOneWinner(initialClaim: 0, nowMs: 100_000, PlayerDeathEntry.Fresh);
        }

        /// <summary>Many threads released together on one STALE claim: exactly one takes it over, every round.</summary>
        [TestMethod]
        public void Concurrent_deaths_on_a_stuck_player_take_the_stale_claim_over_exactly_once()
        {
            AssertOneWinner(initialClaim: 1_000, nowMs: 1_000 + PlayerDeathGuard.StaleAfterMs + 5, PlayerDeathEntry.Stale);
        }

        private static void AssertOneWinner(long initialClaim, long nowMs, PlayerDeathEntry expectedWin)
        {
            const int threads = 8;

            for (var round = 0; round < 300; round++)
            {
                var box = new long[] { initialClaim };
                var results = new PlayerDeathEntry[threads];
                using var barrier = new System.Threading.Barrier(threads);
                var workers = new System.Threading.Thread[threads];

                for (var t = 0; t < threads; t++)
                {
                    var index = t;
                    // distinct stamps per thread, so a plain-write mutation is visible as a lost claim
                    workers[t] = new System.Threading.Thread(() =>
                    {
                        barrier.SignalAndWait();
                        results[index] = PlayerDeathGuard.TryClaim(ref box[0], nowMs + index);
                    });
                    workers[t].Start();
                }

                foreach (var worker in workers)
                    worker.Join();

                var winners = 0;
                var winner = -1;
                for (var t = 0; t < threads; t++)
                {
                    if (results[t] == PlayerDeathEntry.InProgress)
                        continue;
                    Assert.AreEqual(expectedWin, results[t]);
                    winners++;
                    winner = t;
                }

                Assert.AreEqual(1, winners, $"round {round}: exactly one Die() may start the sequence");
                Assert.AreEqual(nowMs + winner, box[0], $"round {round}: the claim holds the winner's own start time");
            }
        }

        // ---------------------------------------------------------------------------------------------
        // A real (uninitialized) Player: the ignored path touches nothing the harness lacks
        // ---------------------------------------------------------------------------------------------

        private static Player BarePlayer()
        {
            var player = (Player)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Player));
            SetField(typeof(WorldObject), player, "<Biota>k__BackingField", new ACE.Entity.Models.Biota());
            SetField(typeof(WorldObject), player, "BiotaDatabaseLock", new System.Threading.ReaderWriterLockSlim());
            return player;
        }

        private static void SetField(Type type, object target, string name, object value)
        {
            var field = type.GetField(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
            Assert.IsNotNull(field, $"harness: {type.Name}.{name} not found");
            field.SetValue(target, value);
        }

        [TestMethod]
        public void A_suicide_on_a_healed_still_dying_player_is_ignored_and_clears_the_suicide_flag()
        {
            var player = BarePlayer();
            player.IsInDeathProcess = true;      // dying, sequence just started
            player.suicideInProgress = true;     // HandleActionDie set it: the player was healed above zero, so IsDead was false

            Assert.IsFalse(player.TryStartDeathSequence(), "the guard refuses the second death");

            Assert.IsFalse(player.suicideInProgress, "left set it would refuse food, scrolls, gems and a further /die until the next death");
            Assert.IsTrue(player.IsInDeathProcess, "the running sequence is untouched");
            Assert.AreEqual(0, player.NumDeaths, "no second death counted");
        }

        [TestMethod]
        public void The_guard_on_a_bare_player_starts_one_sequence_and_ignores_the_next()
        {
            var player = BarePlayer();

            Assert.IsTrue(player.TryStartDeathSequence(), "an idle player starts a death sequence");
            Assert.IsTrue(player.IsInDeathProcess);
            Assert.IsFalse(player.TryStartDeathSequence(), "a second lethal hit is ignored");
            Assert.IsFalse(player.TryStartDeathSequence());

            player.IsInDeathProcess = false; // the arrival chain
            Assert.IsTrue(player.TryStartDeathSequence(), "the next death starts again");
        }

        [TestMethod]
        public void OnDeath_on_a_dying_player_returns_null_and_sends_nothing()
        {
            var player = BarePlayer();
            player.IsInDeathProcess = true;

            Assert.IsNull(player.OnDeath(null, ACE.Entity.Enum.DamageType.Health, false));
        }

        [TestMethod]
        public void The_flag_view_reads_and_clears_the_one_word_claim()
        {
            var player = BarePlayer();
            Assert.IsFalse(player.IsInDeathProcess);

            player.IsInDeathProcess = true;
            Assert.IsTrue(player.IsInDeathProcess);

            player.IsInDeathProcess = false; // the arrival chain and the admin unstick command
            Assert.IsFalse(player.IsInDeathProcess);
        }

        // ---------------------------------------------------------------------------------------------
        // Source pins for the wiring that needs a live Player
        // ---------------------------------------------------------------------------------------------

        [TestMethod]
        public void Die_runs_the_guard_before_anything_else_and_returns_on_a_death_in_progress()
        {
            var source = PooledLootSourceText.Read(PlayerDeathPath);
            var body = PooledLootSourceText.MethodBody(source, "protected override void Die(DamageHistoryInfo lastDamager, DamageHistoryInfo topDamager)");

            var guard = body.IndexOf("if (!TryStartDeathSequence())", StringComparison.Ordinal);
            var ret = body.IndexOf("return;", guard < 0 ? 0 : guard, StringComparison.Ordinal);
            var firstHook = body.IndexOf("TryBeginSurvivalChallengeDeath()", StringComparison.Ordinal);

            Assert.IsTrue(guard >= 0, "Die() runs the guard");
            Assert.IsTrue(ret > guard && firstHook > ret, $"a death in progress returns before anything runs: guard={guard} return={ret} firstHook={firstHook}");
            Assert.AreEqual("", body.Substring(0, guard).Trim(new[] { ' ', '\n', '\r', '\t', '{' }), "the guard is Die()'s first statement");

            // the claim is the ONLY write of the death state on the way in: no separate flag store and no separate time stamp
            Assert.IsFalse(body.Contains("IsInDeathProcess ="), "Die() must not store the flag apart from the claim");
            Assert.IsFalse(body.Contains("deathSequenceClaim"), "Die() must not touch the claim apart from TryStartDeathSequence");
        }

        [TestMethod]
        public void The_guard_claims_atomically_and_clears_an_ignored_suicide_before_returning()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read(PlayerDeathPath), "internal bool TryStartDeathSequence()");

            var claim = body.IndexOf("PlayerDeathGuard.TryClaim(ref deathSequenceClaim, now)", StringComparison.Ordinal);
            var ignored = body.IndexOf("if (deathEntry == PlayerDeathEntry.InProgress)", StringComparison.Ordinal);
            var reset = body.IndexOf("suicideInProgress = false;", ignored < 0 ? 0 : ignored, StringComparison.Ordinal);
            var ret = body.IndexOf("return false;", ignored < 0 ? 0 : ignored, StringComparison.Ordinal);

            Assert.IsTrue(claim >= 0 && ignored > claim, $"claim={claim} ignored={ignored}");
            Assert.IsTrue(reset > ignored && ret > reset, $"an ignored /die clears suicideInProgress before returning: reset={reset} return={ret}");
            Assert.IsFalse(body.Contains("deathSequenceClaim ="), "the claim is written only by TryClaim's CompareExchange");
            Assert.IsFalse(body.Contains("IsInDeathProcess ="), "no separate flag store");
            Assert.IsFalse(body.Contains("log."), "logs through PlayerDeathGuard.Log, never a Player static");
        }

        [TestMethod]
        public void The_guard_reads_a_monotonic_clock()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read(PlayerDeathPath), "internal bool TryStartDeathSequence()");

            StringAssert.Contains(body, "var now = System.Environment.TickCount64;");
        }

        [TestMethod]
        public void The_arrival_chain_still_ends_the_sequence()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read(PlayerDeathPath), "public void ThreadSafeTeleportOnDeath()");

            var teleport = body.IndexOf("WorldManager.ThreadSafeTeleport(", StringComparison.Ordinal);
            var end = body.IndexOf("IsInDeathProcess = false;", teleport < 0 ? 0 : teleport, StringComparison.Ordinal);

            Assert.IsTrue(teleport >= 0 && end > teleport, $"teleport={teleport} end={end}");
        }

        [TestMethod]
        public void OnDeath_runs_the_same_guard_before_any_message_broadcast_kill_credit_or_analytics()
        {
            var body = PooledLootSourceText.MethodBody(PooledLootSourceText.Read(PlayerDeathPath),
                "public override DeathMessage OnDeath(DamageHistoryInfo lastDamager, DamageType damageType, bool criticalHit = false)");

            var classify = body.IndexOf("PlayerDeathGuard.Classify(deathClaim != 0, deathClaim, System.Environment.TickCount64) == PlayerDeathEntry.InProgress", StringComparison.Ordinal);
            var ret = body.IndexOf("return null;", classify < 0 ? 0 : classify, StringComparison.Ordinal);

            Assert.IsTrue(classify >= 0, "OnDeath classifies the call");
            Assert.IsTrue(ret > classify, $"classify={classify} return={ret}");

            foreach (var token in new[] { "HandlePKDeathBroadcast(", "base.OnDeath(", "EmoteManager.OnKill(", "DeathTelemetry.RecordDeath(", "EnqueueBroadcast(", "Fellowship.OnDeath(" })
            {
                var at = body.IndexOf(token, StringComparison.Ordinal);
                Assert.IsTrue(at > ret, $"'{token}' must run after the guard's return: at={at} return={ret}");
            }

            // the guard only READS the flag: Die(), which every call site runs next, is what sets it
            Assert.IsFalse(body.Contains("IsInDeathProcess =") || body.Contains("deathSequenceClaim =") || body.Contains("TryClaim("), "OnDeath must not set the flag, or the first death's Die() would be ignored");
        }

        /// <summary>
        /// A skipped Player.OnDeath returns null. Every caller discards the result (each is the OnDeath-then-Die death tail);
        /// only overrides read base.OnDeath. Pinned so a future caller that reads the message gets caught here.
        /// </summary>
        [TestMethod]
        public void No_caller_reads_the_result_of_OnDeath_except_an_override_reading_base()
        {
            var root = FindServerSourceRoot();
            var offenders = new System.Collections.Generic.List<string>();
            var assigned = new System.Text.RegularExpressions.Regex(@"(=|return|\?\?|\()\s*[\w\.\?]*OnDeath\(\s*(?!\))[^;]*DamageType");

            foreach (var file in System.IO.Directory.EnumerateFiles(root, "*.cs", System.IO.SearchOption.AllDirectories))
            {
                if (file.Contains(System.IO.Path.DirectorySeparatorChar + "bin" + System.IO.Path.DirectorySeparatorChar) || file.Contains(System.IO.Path.DirectorySeparatorChar + "obj" + System.IO.Path.DirectorySeparatorChar))
                    continue;

                var lines = System.IO.File.ReadAllLines(file);
                for (var i = 0; i < lines.Length; i++)
                {
                    var line = lines[i].Trim();
                    if (line.StartsWith("//") || !line.Contains("OnDeath(") || line.Contains("base.OnDeath("))
                        continue;

                    if (assigned.IsMatch(line))
                        offenders.Add($"{System.IO.Path.GetFileName(file)}:{i + 1}: {line}");
                }
            }

            Assert.AreEqual(0, offenders.Count, "callers reading OnDeath's result:\n" + string.Join("\n", offenders));
        }

        private static string FindServerSourceRoot()
        {
            for (var dir = new System.IO.DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            {
                var candidate = System.IO.Path.Combine(dir.FullName, "Source", "ACE.Server");
                if (System.IO.File.Exists(System.IO.Path.Combine(candidate, "WorldObjects", "Player_Death.cs")))
                    return candidate;
            }

            Assert.Fail("Could not find Source/ACE.Server by walking up from " + AppContext.BaseDirectory);
            return null;
        }
    }
}
