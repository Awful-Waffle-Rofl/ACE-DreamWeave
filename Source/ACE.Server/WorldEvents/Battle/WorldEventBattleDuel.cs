using System;

using ACE.Server.Entity;
using ACE.Server.Entity.Actions;
using ACE.Server.Managers;
using ACE.Server.WorldObjects;

namespace ACE.Server.WorldEvents.Battle
{
    /// <summary>
    /// World Events Battle, P2: the tag a boss carries while it duels the rival side's boss. For the first stretch of the
    /// finale each boss targets ONLY its rival: a player's hit lands, is recorded and counts, but never pulls the boss off, and
    /// Taunt is refused. When the window runs out, or the rival dies, the tag is cleared and the boss targets normally.
    ///
    /// Same shape as the Hold tag (Creature_WorldEventHold.cs): a plain in-memory field on Creature, never a weenie property,
    /// never persisted, so Begin is safe to call after EnterWorld. Unlike the Hold tag it is CLEARED when the duel ends, so a
    /// creature with no duel reads null after one volatile field read.
    ///
    /// REQUIREMENT on the bosses (not enforced here): the rival must be a legal visible target for the boss. ObjectMaint admits a
    /// monster as a target of a monster only through a FoeType or opposing nonzero Faction1Bits (ObjectMaint.AddVisibleTarget),
    /// so the two bosses must carry opposing factions. A boss that cannot take its rival falls through to normal targeting and logs why.
    /// </summary>
    public sealed class WorldEventBattleDuel
    {
        private readonly WeakReference<Creature> rival;

        internal WorldEventBattleDuel(Creature rival, WorldEventBattleDuelState state, SeedGate gate)
        {
            this.rival = new WeakReference<Creature>(rival);
            RivalGuid = rival.Guid.Full;
            State = state;
            Gate = gate;
        }

        /// <summary>
        /// One per duel, shared by both bosses' tags: at most one pair seeding is queued on the world thread at a time, so a
        /// boss that keeps failing to find its rival in its table cannot flood the world action queue.
        /// </summary>
        internal sealed class SeedGate
        {
            private int queued;

            /// <summary>True for the one caller that may queue a seeding; false while one is already waiting.</summary>
            public bool TryEnter() => System.Threading.Interlocked.CompareExchange(ref queued, 1, 0) == 0;

            /// <summary>The queued seeding started: the next request may queue again.</summary>
            public void Leave() => System.Threading.Volatile.Write(ref queued, 0);
        }

        internal SeedGate Gate { get; }

        /// <summary>The rival boss's guid, for logs.</summary>
        public uint RivalGuid { get; }

        /// <summary>The window and its end flag.</summary>
        public WorldEventBattleDuelState State { get; }

        /// <summary>The rival boss, or null once it has been collected.</summary>
        public Creature Rival => rival.TryGetTarget(out var c) ? c : null;

        /// <summary>The duel's status, reading the rival's life from the rival itself. A rival that is gone counts as dead.</summary>
        public BattleDuelStatus Evaluate() => Evaluate(Rival);

        internal BattleDuelStatus Evaluate(Creature rivalNow)
            => State.Evaluate(rivalNow != null && !rivalNow.IsDead && !rivalNow.IsDestroyed);

        /// <summary>
        /// Starts the duel between two placed bosses: each gets a tag naming the other with a window of
        /// <paramref name="duration"/>, then is put on its rival (the rival goes on the boss's visible-target list, becomes its
        /// AttackTarget, and the boss is woken without recruiting its pack).
        ///
        /// Sets only in-memory C# state and AI targeting, never a weenie property. The TAGS are written here, on the caller's
        /// thread, so the first tick after Begin already sees them.
        ///
        /// THREADING (R1): the targeting half is NOT run per boss on its own landblock. ObjectMaint.AddVisibleTargets writes the
        /// boss's visible-target table AND the inverse entry into the rival's table, unlocked, so two bosses on different
        /// landblock groups seeding on their own threads would race on each other's table (the bosses stand about 54 m apart and
        /// can straddle a landblock boundary). Both bosses are therefore seeded one after the other inside ONE action on
        /// WorldManager's action queue, which WorldManager.UpdateGameWorld runs on the world thread before LandblockManager.Tick,
        /// never inside the parallel landblock-group tick - the mechanism ACE already uses for work that may cross landblock
        /// groups (WorldManager.ThreadSafeTeleport). It runs on the next world tick, not before Begin returns. When neither boss is
        /// on a landblock yet (a boss not placed, a test) nothing else can touch them and the seeding runs inline.
        ///
        /// BEFORE EnterWorld: only the tags are set. A boss with no physics body cannot take a target, so nothing is targeted
        /// (a debug line says so); the boss takes its rival on its first FindNextTarget, or the first time a hit, alert or wake
        /// reaches the duel lock, once it is placed. Call Begin after both bosses are placed, as P4 does.
        ///
        /// False, changing nothing, for a null or identical boss, a non-positive or non-finite duration, or a boss that already
        /// carries a duel. A boss that cannot take its rival on the visible list (see the class remarks) still gets its tag, logs a
        /// warning on seeding, and its duel lock returns false so hits and wakes behave as they always did.
        /// </summary>
        public static bool Begin(Creature bossA, Creature bossB, TimeSpan duration)
            => Begin(bossA, bossB, duration.TotalSeconds, () => Timers.RunningTime);

        /// <summary>Test seam: is this boss on a landblock (so the seeding must go through the world action queue)?</summary>
        internal static Func<Creature, bool> IsPlaced = boss => boss.CurrentLandblock != null;

        /// <summary>Test seam: runs an action on the world thread outside the parallel landblock tick (WorldManager's action queue).</summary>
        internal static Action<Action> RunOnWorldThread = action => WorldManager.EnqueueAction(new ActionEventDelegate(action));

        /// <summary>
        /// Test seam: are these two bosses on different landblocks (so a visible-target write by one boss's thread could race the
        /// other's)? A boss not on a landblock counts as different from one that is; two unplaced bosses share "no landblock".
        /// </summary>
        internal static Func<Creature, Creature, bool> OnDifferentLandblocks = (a, b) => !ReferenceEquals(a.CurrentLandblock, b.CurrentLandblock);

        /// <summary>
        /// Queues ONE world action that seeds both bosses (R1), unless one is already waiting for this duel. Used by Begin and by
        /// the cross-landblock self-heal (Creature.EnsureBattleVisibleTarget), so every write of one boss's visible-target
        /// table that also writes the other's happens on the world thread, never on two landblock-group threads. False when a
        /// seeding was already queued for this duel.
        /// </summary>
        internal static bool QueueSeeding(Creature bossA, WorldEventBattleDuel tagA, Creature bossB, WorldEventBattleDuel tagB)
        {
            if (!tagA.Gate.TryEnter())
                return false;

            RunOnWorldThread(() =>
            {
                tagA.Gate.Leave();
                bossA.SeedBattleDuel(tagA);
                bossB.SeedBattleDuel(tagB);
            });

            return true;
        }

        /// <summary><see cref="Begin(Creature, Creature, TimeSpan)"/> on an injected clock (tests).</summary>
        internal static bool Begin(Creature bossA, Creature bossB, double durationSeconds, Func<double> clock)
        {
            if (bossA == null || bossB == null || ReferenceEquals(bossA, bossB))
                return false;

            if (!(WorldEventBattleDuelState.ClampDuration(durationSeconds) > 0.0))
                return false;

            if (bossA.WorldEventBattleDuel != null || bossB.WorldEventBattleDuel != null)
                return false;

            var gate = new SeedGate();
            var tagA = new WorldEventBattleDuel(bossB, new WorldEventBattleDuelState(clock, durationSeconds), gate);
            var tagB = new WorldEventBattleDuel(bossA, new WorldEventBattleDuelState(clock, durationSeconds), gate);

            if (!bossA.SetWorldEventBattleDuel(tagA))
                return false;

            if (!bossB.SetWorldEventBattleDuel(tagB))
            {
                bossA.ClearWorldEventBattleDuel(tagA);
                return false;
            }

            // One action seeds BOTH bosses (R1): never one per landblock. Each re-checks that its tag is still the live one.
            if (IsPlaced(bossA) || IsPlaced(bossB))
            {
                QueueSeeding(bossA, tagA, bossB, tagB);
            }
            else
            {
                bossA.SeedBattleDuel(tagA);
                bossB.SeedBattleDuel(tagB);
            }

            return true;
        }
    }
}
