using System;
using System.Collections.Generic;
using System.Threading;

using ACE.Server.Entity;
using ACE.Server.Entity.Actions;
using ACE.Server.WorldEvents.Battle;

namespace ACE.Server.WorldObjects
{
    /// <summary>
    /// World Events Battle P2: the boss duel. The in-memory tag (<see cref="WorldEventBattleDuel"/>), set by
    /// WorldEventBattleDuel.Begin and cleared when the duel ends, plus the engine side every WorldEventHooks Battle member
    /// forwards to. Follows the Hold tag's pattern (Creature_WorldEventHold.cs): a plain field, never a weenie property, never
    /// persisted.
    ///
    /// While the tag is live the boss targets ONLY its rival: FindNextTarget asks <see cref="TrySelectBattleDuelTarget"/> before
    /// the Taunt block, the four retarget sites ask <see cref="TryKeepBattleDuelLock"/> (so a hit, alert or wake leaves the
    /// target alone), and ApplyTaunt refuses. The end is evaluated lazily from those same calls - no timers: while the duel
    /// runs the boss pulls its own NextFindTarget up to the window's end, so the hook is reached right at expiry, and a dead
    /// rival is caught by the monster tick's own dead-target check (Monster_Tick.cs), which calls FindNextTarget at once.
    /// </summary>
    partial class Creature
    {
        private WorldEventBattleDuel worldEventBattleDuel;

        /// <summary>The creature's live duel tag, or null when it is not duelling. Any thread (a volatile read).</summary>
        public WorldEventBattleDuel WorldEventBattleDuel => Volatile.Read(ref worldEventBattleDuel);

        /// <summary>Write-once-while-live and atomic: false (nothing changed) for a null tag or when a duel is already set.</summary>
        internal bool SetWorldEventBattleDuel(WorldEventBattleDuel tag)
            => tag != null && Interlocked.CompareExchange(ref worldEventBattleDuel, tag, null) == null;

        /// <summary>Clears <paramref name="tag"/> if it is still the live one. True for the one call that cleared it.</summary>
        internal bool ClearWorldEventBattleDuel(WorldEventBattleDuel tag)
            => tag != null && ReferenceEquals(Interlocked.CompareExchange(ref worldEventBattleDuel, null, tag), tag);

        /// <summary>True while a duel is live and its window is open with the rival standing. Read-only: ends nothing. Any thread.</summary>
        internal bool InBattleDuel()
        {
            var duel = WorldEventBattleDuel;
            return duel != null && duel.Evaluate() == BattleDuelStatus.Active;
        }

        /// <summary>
        /// Begin's targeting half for ONE boss: seeds the rival as this boss's target and wakes it. NOT thread-safe on its own:
        /// ObjectMaint.AddVisibleTargets also writes the inverse entry into the RIVAL's visible-target table (unlocked), so
        /// Begin runs this for BOTH bosses inside one action that no landblock tick overlaps (see
        /// <see cref="WorldEventBattleDuel.Begin(Creature, Creature, TimeSpan)"/>). Nothing else calls it.
        /// </summary>
        internal void SeedBattleDuel(WorldEventBattleDuel tag)
        {
            if (tag == null || !ReferenceEquals(WorldEventBattleDuel, tag))
                return;

            // A taunt hold from before the duel must not outlive it: the hook sits above the Taunt block, but the block would
            // otherwise resume the instant the duel ended with a stale taunter.
            TauntTarget = null;

            if (PhysicsObj == null)
            {
                // Begin before the boss is placed: only the tag is set. The rival is taken on the boss's first FindNextTarget
                // or the first time a hit, alert or wake reaches the duel lock; until the boss is placed nothing targets.
                log.Debug($"[WORLDEVENT] battle duel: {Name} 0x{Guid.Full:X8} is not placed yet; it will take rival 0x{tag.RivalGuid:X8} once it is");
                return;
            }

            // direct: this runs on the world thread, outside the parallel landblock tick, so it may write both tables.
            if (!TrySelectBattleDuelTarget(direct: true))
            {
                // Only a duel that is still live blames the factions: one that ended (window out, rival dead) before this queued
                // seeding ran was cleared by the failed pick itself, and says nothing.
                if (ReferenceEquals(WorldEventBattleDuel, tag) && tag.Evaluate() == BattleDuelStatus.Active)
                    log.Warn($"[WORLDEVENT] battle duel: {Name} 0x{Guid.Full:X8} could not take rival 0x{tag.RivalGuid:X8} as a target (the bosses need opposing factions)");

                return;
            }

            // alertNearby false: a duelling boss never recruits its pack.
            if (MonsterState != State.Awake)
                WakeUp(alertNearby: false);
        }

        /// <summary>
        /// FindNextTarget, above the Taunt block: while the duel is live the boss goes for its rival and nothing else, whoever hit
        /// it or taunted it. False (normal targeting) once the duel is over, and when the rival cannot be taken as a target.
        /// Landblock thread only.
        /// </summary>
        internal bool TrySelectBattleDuelTarget(bool direct = false)
        {
            var duel = WorldEventBattleDuel;

            if (duel == null)
                return false;

            var rival = duel.Rival;

            if (duel.Evaluate(rival) != BattleDuelStatus.Active)
            {
                EndBattleDuel(duel, queueRetarget: false);
                return false;
            }

            if (PhysicsObj == null || IsDead || !EnsureBattleVisibleTarget(rival, direct))
                return false;

            if (!ReferenceEquals(AttackTarget, rival))
            {
                AttackTarget = rival;
                EmoteManager.OnNewEnemy(rival);
            }

            // No timer: pull the next retarget up to the window's end, so the hook is reached exactly at expiry instead of up to
            // one retarget interval late.
            if (NextFindTarget > duel.State.EndsAt)
                NextFindTarget = duel.State.EndsAt;

            return true;
        }

        /// <summary>
        /// AlertMonster / MonsterOnAttackMonster / AlertFriendly / Player.OnAttackMonster: a duelling boss woken, alerted or hit
        /// stays on its rival, and the caller skips its own retarget when this returns true. A duel that is over is ended here
        /// and false is returned, so the caller's ordinary retarget runs. Any thread that reaches those sites. False also when
        /// the boss cannot be seated on its rival, so its caller retargets as it always did.
        /// </summary>
        internal bool TryKeepBattleDuelLock(WorldObject disturbedBy)
        {
            var duel = WorldEventBattleDuel;

            if (duel == null)
                return false;

            var rival = duel.Rival;

            if (duel.Evaluate(rival) != BattleDuelStatus.Active)
            {
                EndBattleDuel(duel, queueRetarget: true);
                return false;
            }

            if (IsDead)
                return true;

            // Held only when the boss really is on its rival: a boss that cannot take it (same-faction bosses, no physics body)
            // returns false, so the caller's ordinary retarget runs and a hit or a wake is never swallowed for the whole window.
            if (PhysicsObj == null)
                return false;

            if (!ReferenceEquals(AttackTarget, rival))
            {
                if (!EnsureBattleVisibleTarget(rival))
                    return false;

                AttackTarget = rival;
            }

            if (MonsterState != State.Awake)
                WakeUp(alertNearby: false);

            return true;
        }

        /// <summary>
        /// Ends this boss's duel: clears the tag and queues a FindNextTarget on its landblock, so it targets normally at once.
        /// <paramref name="queueRetarget"/> is false when the caller already is that FindNextTarget. Idempotent: only the call
        /// that clears the tag does the rest.
        /// </summary>
        internal void EndBattleDuel(WorldEventBattleDuel duel, bool queueRetarget)
        {
            if (!ClearWorldEventBattleDuel(duel))
                return;

            var status = duel.Evaluate();
            duel.State.End();

            log.Debug($"[WORLDEVENT] battle duel over for {Name} 0x{Guid.Full:X8} vs 0x{duel.RivalGuid:X8} ({status})");

            NextFindTarget = 0;

            if (queueRetarget && CurrentLandblock != null)
                EnqueueAction(new ActionEventDelegate(RetargetAfterBattleDuel));
        }

        /// <summary>The queued retarget after a duel: skipped for a boss that died, was destroyed or is no longer placed. Landblock thread.</summary>
        internal void RetargetAfterBattleDuel()
        {
            if (!IsDead && !IsDestroyed && PhysicsObj != null)
                FindNextTarget();
        }

        /// <summary>
        /// Puts <paramref name="rival"/> on this boss's visible-target list (the monster tick drops a target that is not on it);
        /// true when it is there.
        ///
        /// ObjectMaint.AddVisibleTargets writes this boss's table AND the inverse entry into the RIVAL's table, unlocked. From a
        /// landblock thread that is safe only when the rival is on the same landblock (one thread ticks both). When the two
        /// bosses are on different landblocks the write is NOT made here: one world action seeds both (the same single action
        /// Begin uses, deduped per duel), and this returns false until it has run, so the caller falls through to its ordinary
        /// path for that moment. <paramref name="direct"/> is the world action itself, which may write both tables.
        /// </summary>
        private bool EnsureBattleVisibleTarget(Creature rival, bool direct = false)
        {
            if (rival == null || rival.PhysicsObj == null || PhysicsObj == null)
                return false;

            // Drift Tier level gate: a gated boss refuses what the gate refuses, as every other pick does.
            if (RefusesTarget(rival))
                return false;

            if (!IsVisibleTarget(rival))
            {
                var duel = WorldEventBattleDuel;
                var rivalDuel = rival.WorldEventBattleDuel;

                if (!direct && ACE.Server.WorldEvents.Battle.WorldEventBattleDuel.OnDifferentLandblocks(this, rival))
                {
                    // Never a direct write across landblocks. (A rival whose own duel is already over has nothing to seat.)
                    if (duel != null && rivalDuel != null)
                        ACE.Server.WorldEvents.Battle.WorldEventBattleDuel.QueueSeeding(this, duel, rival, rivalDuel);

                    return false;
                }

                PhysicsObj.ObjMaint.AddVisibleTargets(new List<ACE.Server.Physics.PhysicsObj> { rival.PhysicsObj });
            }

            return IsVisibleTarget(rival);
        }
    }
}
