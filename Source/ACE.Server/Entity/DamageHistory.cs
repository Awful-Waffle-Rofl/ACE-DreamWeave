using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Server.WorldObjects;

namespace ACE.Server.Entity
{
    /// <summary>
    /// Tracks the recent damage sources for Players / Creatures
    /// </summary>
    public class DamageHistory
    {
        /// <summary>
        /// The player or creature this Damage History is tracking
        /// </summary>
        public readonly Creature Creature;

        /// <summary>
        /// A list of damage sources, amounts, and timestamps
        /// </summary>
        public readonly List<DamageHistoryEntry> Log = new List<DamageHistoryEntry>();

        /// <summary>
        /// A lookup table of WorldObjects that have damaged this WorldObject,
        /// and the total amount of damage they have inflicted
        /// </summary>
        public readonly Dictionary<ObjectGuid, DamageHistoryInfo> TotalDamage = new Dictionary<ObjectGuid, DamageHistoryInfo>();

        /// <summary>
        /// Returns the list of players or creatures who inflicted damage
        /// </summary>
        public List<DamageHistoryInfo> Damagers => TotalDamage.Values.ToList();

        /// <summary>
        /// Returns the DamageHistoryInfo for the last damager
        /// </summary>
        public DamageHistoryInfo LastDamager
        {
            get
            {
                var lastDamager = Log.LastOrDefault(l => l.Amount < 0);
                if (lastDamager == null)
                    return null;

                TotalDamage.TryGetValue(lastDamager.Attacker, out var info);

                return info;
            }
        }

        /// <summary>
        /// The entry for the hit that took this creature to 0 health, or null when that cannot be said exactly: the
        /// newest log entry must be damage, must have left health at 0, and must carry its unclamped
        /// <see cref="DamageHistoryEntry.Thrown"/>. A DoT tick fails the second test on purpose (ApplyDamageTick records
        /// before it writes), and it already reports itself in "You receive N points of periodic damage."
        /// </summary>
        public DamageHistoryEntry KillingBlow
        {
            get
            {
                var last = Log.LastOrDefault();

                if (last == null || last.Amount >= 0 || last.CurrentHealth != 0 || last.Thrown == null)
                    return null;

                return last;
            }
        }

        public float TotalHealth => TotalDamage.Values.Sum(i => i.TotalDamage);

        /// <summary>
        /// The total damage players and players' combat pets have EVER dealt this creature since the last
        /// <see cref="Reset"/>: a running sum taken at record time in <see cref="Add(WorldObject, DamageType, uint)"/>, after
        /// the zero-amount return, so a hit a ward absorbed to 0 does not count. A latch, not a view of the log: it is
        /// never reduced by <see cref="Prune"/> (which drops log entries older than three minutes every heartbeat),
        /// <see cref="BuildTotalDamage"/> or a heal (which scales every TotalDamage entry down), so the Battle unearned-death
        /// rule (WorldEventBattleRules.IsUnearned, "players dealt no damage AT ALL") still sees a hit from minutes ago or
        /// one that a full heal erased. A pet counts when it has a player owner, the same test DamageHistoryInfo applies to
        /// its PetOwner.
        /// </summary>
        public float PlayerDamageDealt { get; private set; }

        /// <summary>
        /// The kill-reward denominator (Creature.OnDeath_GrantXP): the damage recorded by every attacker that earns kill
        /// credit, so a NoKillCredit ally's damage (the Drift defense's striking knight) never dilutes the players' XP and
        /// luminance shares. Falls back to <see cref="TotalHealth"/> when every entry is flagged, and equals it exactly when
        /// none is (the same values, summed in the same order with the same double accumulator as Enumerable.Sum).
        /// </summary>
        public float CreditedHealth
        {
            get
            {
                double credited = 0, all = 0;
                var anyCredited = false;

                foreach (var info in TotalDamage.Values)
                {
                    all += info.TotalDamage;

                    if (!info.NoKillCredit)
                    {
                        credited += info.TotalDamage;
                        anyCredited = true;
                    }
                }

                return (float)(anyCredited ? credited : all);
            }
        }

        /// <summary>
        /// Returns the DamageHistoryInfo for the top damager
        /// for determining 'Killed by' corpse looting rights
        /// </summary>
        public DamageHistoryInfo TopDamager => GetTopDamager();

        public DamageHistoryInfo GetTopDamager(bool includeSelf = true)
        {
            // One pass, no allocation. A strict '>' keeps the first-inserted entry on a tie, exactly as the stable
            // OrderByDescending(...).FirstOrDefault() this replaced did.
            DamageHistoryInfo best = null;
            DamageHistoryInfo bestCredited = null;

            foreach (var wo in TotalDamage.Values)
            {
                if (!includeSelf && wo.Guid == Creature.Guid)
                    continue;

                if (best == null || wo.TotalDamage > best.TotalDamage)
                    best = wo;

                if (!wo.NoKillCredit && (bestCredited == null || wo.TotalDamage > bestCredited.TotalDamage))
                    bestCredited = wo;
            }

            // A NoKillCredit ally (the Drift defense's striking knight) never takes the top spot from anyone else who damaged the
            // victim; it is the top damager only when nobody else is in the history. Unchanged for every history without one.
            return bestCredited ?? best;
        }

        /// <summary>
        /// Constructs a new DamageHistory for a Player / Creature
        /// </summary>
        public DamageHistory(Creature creature)
        {
            Creature = creature;
        }

        /// <summary>
        /// Logs a damaging event for this player or creature
        /// </summary>
        /// <param name="source">The attacker or source of damage</param>
        /// <param name="amount">The amount of damage hit for</param>
        public void Add(WorldObject attacker, DamageType damageType, uint amount)
        {
            // Balance Trials recorder (TrialHooks.OnDamageRecorded): hit out on a trial creature, hit in on a trial player. Here,
            // in the one method both Add overloads pass through, and before the zero return, so a hit a ward absorbed to 0 still
            // counts as landed. One field read and a type test for every hit outside a trial.
            if (Creature.P_TrialRep != null || Creature is Player { TrialSession: not null })
                ACE.Server.BalanceTrials.TrialHooks.OnDamageRecorded(Creature, attacker, damageType, amount);

            //Console.WriteLine($"{Creature.Name}.DamageHistory.Add({attacker.Name}, {damageType}, {amount})");

            if (amount == 0)
            {
                // A hit that LANDED but applied no whole point of health. The damage sinks (Creature.TakeDamage,
                // Player.TakeDamage, SpellProjectile.DamageTarget, the Drain Health branch of
                // HandleCastSpell_Transfer) record here AFTER their absorbers ran, so for them 0 means a ward,
                // Mana Barrier or Sanguine Ward ate the whole hit. A DoT tick records one Add per damager, and
                // there 0 means only "no whole health point applied to this damager" - from the absorbers, the
                // proportional split's rounding, or the overkill clamp. Evades, resists and misses never reach
                // a sink at all. World Events counts any of these as combat contact (2026-10-04 follow-up
                // ruling); nothing is logged and no damage total moves.
                ACE.Server.WorldEvents.WorldEventHooks.OnCombatContact(Creature, attacker);
                return;
            }

            var entry = new DamageHistoryEntry(Creature, attacker.Guid, damageType, -(int)amount);
            Log.Add(entry);

            // Latched here, never recomputed from the log: see PlayerDamageDealt.
            if (attacker is Player || (attacker is CombatPet combatPet && combatPet.P_PetOwner != null))
                PlayerDamageDealt += amount;

            AddInternal(attacker, amount);

            // Pet engagement for a creature that never attacks (PetEngagement.RecordDamage): the owner's side damaging
            // it is what lets a never-initiates pet (Archer, casters) join in. Here for the same reason as the hooks
            // below - every damaging health write records through this method. A hit by a monster or an ownerless pet costs
            // two type tests; a player's or pet's hit also reads the victim's Tolerance (a biota property read under its lock).
            PetEngagement.RecordDamage(Creature, attacker);

            // World Events reward credit (owner ruling 2026-10-04): any damage dealt to, or taken from, a
            // run creature earns a participation record. Hooked here because every damaging health write
            // records through this method - melee, missile, spell projectile, life magic, DoT ticks and pet
            // damage alike - and because this one site sees both directions. Two field reads and a type
            // test for every hit that does not involve a run creature.
            ACE.Server.WorldEvents.WorldEventHooks.OnDamageRecorded(Creature, attacker, amount);

            // Attack/Defend engaged defenders (Docs/Pvp/ATTACK-DEFEND.md "Engaged defenders"): damage between two opposing players of
            // one Live match stamps both of them, here for the same reason as the World Events hook above - every damaging health write
            // records through this method and it sees both directions. The same call credits the battleground performance stats with the
            // amount actually removed (Docs/Pvp/BATTLEGROUNDS.md "Performance stats"). At most a field read or two type tests for every
            // hit that is not PvP.
            Player.OnPvpDamageRecorded(Creature, attacker, amount);

            // Group Thread contribution summary (ThreadDungeonRun_Contribution.cs): damage dealt to a run creature and damage taken
            // inside a run's copy, credited per roster member with the amount actually removed. Here for the same reason as the two
            // hooks above. A field read and a type test for every hit outside a Thread.
            ACE.Server.ThreadDungeons.ThreadContributionHook.OnDamageRecorded(Creature, attacker, amount);

            Creature.OnHealthUpdate();
        }

        /// <summary>
        /// Add, also recording the hit before the health write clamped it (DamageHistoryEntry.Thrown), for the sinks
        /// that have that figure. A separate overload so the three-argument Add above stays exactly as it was.
        /// </summary>
        /// <param name="thrown">The hit after every mitigation, before the clamp to remaining health</param>
        /// <param name="kind">What kind of attack this was (player_death_event.attack_kind); recording only</param>
        /// <param name="isCritical">Whether the hit was a critical, when the sink knows</param>
        /// <param name="spellId">The spell that dealt the hit, for a magic sink</param>
        public void Add(WorldObject attacker, DamageType damageType, uint amount, uint thrown, DamageAttackKind? kind = null, bool? isCritical = null, uint? spellId = null)
        {
            var before = Log.Count;

            Add(attacker, damageType, amount);

            // a zero amount logs nothing, so there is no entry to stamp
            if (Log.Count > before)
            {
                var entry = Log[^1];

                entry.Thrown = thrown;
                entry.AttackKind = kind;
                entry.IsCritical = isCritical;
                entry.SpellId = spellId;

                // A hit that left a PLAYER at 0 health: snapshot the attacker and the victim's defensive state now, before
                // the death handler runs. One compare for every other hit. Never throws (DeathTelemetry swallows).
                if (entry.CurrentHealth == 0 && Creature is Player victim)
                    ACE.Server.Managers.Analytics.DeathTelemetry.CaptureKillingHit(entry, victim, attacker);
            }
        }

        /// <summary>
        /// Internally increments the total damage table
        /// </summary>
        private void AddInternal(WorldObject attacker, uint amount)
        {
            if (TotalDamage.TryGetValue(attacker.Guid, out var value))
                value.TotalDamage += amount;
            else
                TotalDamage.Add(attacker.Guid, new DamageHistoryInfo(attacker, amount));
        }

        /// <summary>
        /// Internally increments the total damage table
        /// </summary>
        private void AddInternal(ObjectGuid attacker, uint amount)
        {
            // todo: investigate, this shouldn't happen?
            // key 0 from BuildTotalDamage()
            if (TotalDamage.ContainsKey(attacker))      
                TotalDamage[attacker].TotalDamage += amount;
        }

        /// <summary>
        /// Called when this player or creature regains some health
        /// </summary>
        /// <param name="healAmount">The amount of health restored</param>
        public void OnHeal(uint healAmount)
        {
            //Console.WriteLine($"DamageHistory.OnHeal({Creature.Name}, {healAmount})");

            Log.Add(new DamageHistoryEntry(Creature, ObjectGuid.Invalid, DamageType.Undef, (int)healAmount));

            // calculate previous missingHealth
            OnHealInternal(healAmount, Creature.Health.Current, Creature.Health.MaxValue);

            Creature.OnHealthUpdate();
        }

        /// <summary>
        /// Internally scales TotalDamage entries by a healing amount
        /// </summary>
        /// <param name="healAmount">The amount of health restored</param>
        /// <param name="currentHealth">The current health after healing</param>
        /// <param name="maxHealth">The maximum health at the time of healing</param>
        private void OnHealInternal(uint healAmount, uint currentHealth, uint maxHealth)
        {
            // on heal, scale the damage from each source by 1 - healAmount / previous missingHealth
            var missingHealth = maxHealth - (currentHealth - healAmount);
            if (healAmount == 0 || missingHealth == 0) return;
            var scalar = 1.0f - (float)healAmount / missingHealth;

            var attackers = TotalDamage.Keys.ToList();

            foreach (var attacker in attackers)
                TotalDamage[attacker].TotalDamage *= scalar;
        }

        /// <summary>
        /// Resets the damage log (eg. on player death)
        /// </summary>
        public void Reset()
        {
            Log.Clear();
            TotalDamage.Clear();
            PlayerDamageDealt = 0;
        }


        /// <summary>
        /// The last time the log was pruned
        /// </summary>
        public DateTime LastPruneTime = DateTime.UtcNow;

        private static readonly TimeSpan minimumPruneInterval = TimeSpan.FromSeconds(30);

        private static readonly TimeSpan maximumTimeToRetain = TimeSpan.FromMinutes(3);

        /// <summary>
        /// Tries pruning the log according to the minimum pruning time
        /// </summary>
        public void TryPrune()
        {
            if (LastPruneTime + minimumPruneInterval < DateTime.UtcNow)
                Prune();
        }

        /// <summary>
        /// Removes log entries older than HistoryMinutes
        /// </summary>
        public void Prune()
        {
            var entriesToRemove = 0;

            foreach (var entry in Log)
            {
                if (entry.Time + maximumTimeToRetain < DateTime.UtcNow)
                    entriesToRemove++;
                else
                    break;
            }

            if (entriesToRemove > 0)
            {
                Log.RemoveRange(0, entriesToRemove);
                BuildTotalDamage();
                //Console.WriteLine($"DamageHistory.Prune() - {entriesToRemove} entries removed");
            }

            LastPruneTime = DateTime.UtcNow;
        }

        /// <summary>
        /// Rebuilds TotalDamage from the current state of the history log
        /// </summary>
        public void BuildTotalDamage()
        {
            // This is a little bit hacky.
            // We don't want to clear our TotalDamage entries because we might lose references to WorldObjects
            // Instead, we remove entries that are no longer needed, and set all the values to 0.

            var guids = new HashSet<ObjectGuid>();
            foreach (var entry in Log)
                guids.Add(entry.Attacker);

            var keys = TotalDamage.Keys.ToList();
            foreach (var key in keys)
            {
                if (guids.Contains(key))
                    TotalDamage[key].TotalDamage = 0;
                else
                    TotalDamage.Remove(key);
            }

            // TotalDamage is now reset

            foreach (var entry in Log)
            {
                if (entry.Amount < 0)
                    AddInternal(entry.Attacker, (uint)-entry.Amount);
                else
                    OnHealInternal((uint)entry.Amount, entry.CurrentHealth, entry.MaxHealth);
            }
        }

        /// <summary>
        /// Returns TRUE if damage history contains wo as recent attacker
        /// </summary>
        /// <param name="nonZero">If TRUE, attacker must have TotalDamage > 0</param>
        public bool HasDamager(WorldObject wo, bool nonZero = false)
        {
            if (!TotalDamage.TryGetValue(wo.Guid, out var totalDamage))
                return false;

            if (nonZero)
                return totalDamage.TotalDamage > 0;
            else
                return true;
        }

        public override string ToString()
        {
            var table = "";

            foreach (var attacker in TotalDamage.Values)
                table += $"{attacker.Name} ({attacker.Guid}) - {attacker.TotalDamage}\n";

            return table;
        }
    }
}
