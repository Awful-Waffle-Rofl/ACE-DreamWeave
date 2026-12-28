using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

using ACE.Common;
using ACE.Common.Extensions;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Server.Entity;
using ACE.Server.Entity.Actions;
using ACE.Server.Managers;

namespace ACE.Server.WorldObjects
{
    /// <summary>
    /// Determines when a monster wakes up from idle state
    /// </summary>
    partial class Creature
    {
        /// <summary>
        /// Monsters wake up when players are in visual range
        /// </summary>
        public bool IsAwake = false;

        /// <summary>
        /// Transitions a monster from idle to awake state
        /// </summary>
        public void WakeUp(bool alertNearby = true)
        {
            // Balance Trials start grace (Creature_Trial.cs): a held wave-0 creature refuses every wake until its hold expires or
            // an attack breaks it. One double compare for every other creature.
            if (TrialHoldRefusesWake())
                return;

            MonsterState = State.Awake;
            IsAwake = true;

            // Drift Tier level gate: a refused attacker (a player below the level, or a low owner's pet) woke this creature,
            // and its AttackTarget write was a no-op. Skip the emotes and the friendly alert, which read the target, and let
            // the next tick's FindNextTarget pick an eligible player or send it home. False for every ungated creature.
            if (LevelGateWakesWithoutTarget())
            {
                NextFindTarget = 0;
                return;
            }

            //DoAttackStance();
            EmoteManager.OnWakeUp(AttackTarget as Creature);
            EmoteManager.OnNewEnemy(AttackTarget as Creature);
            //SelectTargetingTactic();

            if (alertNearby)
                AlertFriendly();
        }

        /// <summary>
        /// A forced attack target from the Taunt class ability - overrides targeting tactic selection
        /// in FindNextTarget until TauntExpiry (Timers.RunningTime). Runtime-only, never persisted.
        /// </summary>
        public Creature TauntTarget;

        public double TauntExpiry;

        /// <summary>
        /// Until when the current TauntTarget hold is backed by a taunt that is NOT the Vanguard on-hit taunt (the
        /// AoE proc, Hunter's Echo, the Tank pet pulse); 0 when the hold is on-hit only. Opportunist ignores an
        /// on-hit hold, since that taunt rides every hit and would otherwise make every struck monster a mark, but
        /// still counts the stretch a real taunt covers, so the on-hit taunt cannot turn a live AoE mark off.
        /// Written only by ApplyTaunt: a non-on-hit write sets it to the new expiry; an on-hit write by the same
        /// taunter whose hold is still live leaves it alone; any other on-hit write sets it to 0. It is only read
        /// together with a non-null TauntTarget, so the sites that clear TauntTarget need not reset it. Runtime-only,
        /// never persisted.
        /// </summary>
        public double TauntNonOnHitExpiry;

        /// <summary>
        /// Forces this monster to attack the taunter for the given duration, waking it if idle.
        /// Mirrors the retaliate checks in Player_Monster.OnAttackMonster.
        ///
        /// The taunter is any Creature (Custom Summons: a Tank pet's pulse, CombatPet.TickTauntPulse); every
        /// Player caller is unchanged, since nothing below reads a Player member. The pet pulse only ever
        /// reaches an already-awake monster, so it never takes the WakeUp branch.
        ///
        /// A live taunt hold is never overridden by a DIFFERENT taunter (anti ping-pong: two taunters, or a
        /// player and a pet, used to bounce one monster between them so it ran instead of fighting). The same
        /// taunter re-applying refreshes its own hold. Returns false, writing nothing, when the taunt is
        /// refused (tolerance exclusion or another taunter's live hold); true when it took.
        ///
        /// <paramref name="extendOnly"/> (the Vanguard on-hit taunt) never SHORTENS a hold: when this same
        /// taunter already holds the monster until at or past the expiry the new duration would give (an AoE
        /// taunt with Provoke gear, say), nothing is written and true is returned, since the monster is held
        /// by the taunter either way. Otherwise it behaves exactly as without the flag.
        ///
        /// <paramref name="onHit"/> maintains <see cref="TauntNonOnHitExpiry"/> and is separate from extendOnly on
        /// purpose. The early-return leaves it as it was, so a longer AoE hold stays a non-on-hit hold.
        /// </summary>
        public bool ApplyTaunt(Creature taunter, double duration, bool extendOnly = false, bool onHit = false)
        {
            if ((Tolerance & PlayerCombatPet_RetaliateExclude) != 0)
                return false;

            // WaffleACE fork, Test Your Might Defense: a contest enemy cannot be taunted by anyone (player taunt, on-hit taunt, Tank pet pulse).
            if (TymContestEnemy)
                return false;

            // Drift Tier level gate: a taunter the gate refuses never holds this creature. Writes nothing.
            if (RefusesTarget(taunter))
                return false;

            if (HasLiveTauntFromOther(taunter))
                return false;

            // WaffleACE fork, World Events Battle: a boss in its opening duel cannot be taunted off its rival.
            if (ACE.Server.WorldEvents.WorldEventHooks.RefusesBattleDuelTaunt(this))
                return false;

            var newExpiry = Timers.RunningTime + duration * GetMonsterEffectTauntHoldMultiplier();

            if (extendOnly && taunter != null && ReferenceEquals(TauntTarget, taunter) && TauntExpiry >= newExpiry)
                return true;

            // A taunt that takes is the player engaging this creature: it ends a Balance Trials start-grace hold (one compare otherwise).
            BreakTrialHold();

            if (!onHit)
                TauntNonOnHitExpiry = newExpiry;
            else if (!(ReferenceEquals(TauntTarget, taunter) && Timers.RunningTime < TauntExpiry))
                TauntNonOnHitExpiry = 0.0; // a fresh or foreign hold is on-hit only; a live same-taunter hold keeps its AoE backing

            TauntTarget = taunter;
            TauntExpiry = newExpiry;

            var prevAttackTarget = AttackTarget;
            AttackTarget = taunter;

            if (MonsterState != State.Awake)
                WakeUp();
            else if (AttackTarget != prevAttackTarget)
                EmoteManager.OnNewEnemy(AttackTarget);

            return true;
        }

        /// <summary>
        /// True while this monster is held by a taunt from any creature (player Taunt or Tank pet pulse): the
        /// hold is unexpired and its taunter is alive and still spawned. Used to halve its spell-cast chance
        /// (class_ability_taunt_cast_chance_mult). Does not re-check line of sight.
        /// </summary>
        public bool IsTauntHeld =>
            TauntTarget != null
            && Timers.RunningTime < TauntExpiry
            && !TauntTarget.IsDead
            && !TauntTarget.IsDestroyed
            && TauntTarget.CurrentLandblock != null;

        /// <summary>
        /// True while this monster is held by a taunt from a creature other than <paramref name="taunter"/>:
        /// the hold is unexpired and its taunter is alive and still spawned. Deliberately does not re-check line
        /// of sight: a hold whose taunter broke it is cleared by FindNextTarget's next retarget, after which a
        /// new taunter can take the monster.
        /// </summary>
        public bool HasLiveTauntFromOther(Creature taunter) =>
            TauntTarget != null
            && !ReferenceEquals(TauntTarget, taunter)
            && Timers.RunningTime < TauntExpiry
            && !TauntTarget.IsDead
            && !TauntTarget.IsDestroyed
            && TauntTarget.CurrentLandblock != null;

        /// <summary>
        /// Transitions a monster from awake to idle state
        /// </summary>
        public virtual void Sleep()
        {
            if (DebugMove)
                Console.WriteLine($"{Name} ({Guid}).Sleep()");

            SetCombatMode(CombatMode.NonCombat);

            CurrentAttack = null;
            firstUpdate = true;
            AttackTarget = null;
            TauntTarget = null;
            IsAwake = false;
            IsMoving = false;
            MonsterState = State.Idle;

            PhysicsObj.CachedVelocity = Vector3.Zero;

            ClearRetaliateTargets();
        }

        public Tolerance Tolerance
        {
            get => (Tolerance)(GetProperty(PropertyInt.Tolerance) ?? 0);
            set { if (value == 0) RemoveProperty(PropertyInt.Tolerance); else SetProperty(PropertyInt.Tolerance, (int)value); }
        }

        /// <summary>
        /// This list of possible targeting tactics for this monster
        /// </summary>
        public TargetingTactic TargetingTactic
        {
            get => (TargetingTactic)(GetProperty(PropertyInt.TargetingTactic) ?? 0);
            set { if (value == 0) RemoveProperty(PropertyInt.TargetingTactic); else SetProperty(PropertyInt.TargetingTactic, (int)value); }
        }

        /// <summary>
        /// The current targeting tactic for this monster
        /// </summary>
        public TargetingTactic CurrentTargetingTactic;

        public void SelectTargetingTactic()
        {
            // monsters have multiple targeting tactics, ex. Focused | Random

            // when should this function be called?
            // when a monster spawns in, does it choose 1 TargetingTactic?

            // or do they randomly select a TargetingTactic from their list of possible tactics,
            // each time they go to find a new target?

            //Console.WriteLine($"{Name}.TargetingTactics: {TargetingTactic}");

            // if targeting tactic is none,
            // use the most common targeting tactic
            // TODO: ensure all monsters in the db have a targeting tactic
            var targetingTactic = TargetingTactic;
            if (targetingTactic == TargetingTactic.None)
                targetingTactic = TargetingTactic.Random | TargetingTactic.TopDamager;

            var possibleTactics = EnumHelper.GetFlags(targetingTactic);
            var rng = ThreadSafeRandom.Next(1, possibleTactics.Count - 1);

            if (targetingTactic == 0)
                rng = 0;

            CurrentTargetingTactic = (TargetingTactic)possibleTactics[rng];

            //Console.WriteLine($"{Name}.TargetingTactic: {CurrentTargetingTactic}");
        }

        public double NextFindTarget;

        public virtual void HandleFindTarget()
        {
            if (Timers.RunningTime < NextFindTarget)
                return;

            FindNextTarget();
        }

        public void SetNextTargetTime()
        {
            // use rng?

            //var rng = ThreadSafeRandom.Next(5.0f, 10.0f);
            // WaffleACE fork: 5 s for every monster, the world_events_boss_retarget_seconds tunable for a
            // ForceNearestPlayerTarget boss (Monster_BossTargeting.cs).
            var rng = GetRetargetSeconds();

            NextFindTarget = Timers.RunningTime + rng;
        }

        public virtual bool FindNextTarget()
        {
            //stopwatch.Restart();

            try
            {
                // A ForceNearestPlayerTarget boss never consults its tactic, so skip the random pick.
                if (!ForceNearestPlayerTarget)
                    SelectTargetingTactic();

                SetNextTargetTime();

                // WaffleACE fork, World Events Battle: a boss in its opening duel goes for its rival and nothing else. ABOVE the
                // Taunt block on purpose (a taunt must not pull it off) and after SetNextTargetTime (the hook pulls the next
                // retarget up to the end of the duel). One field read for every creature with no duel.
                if (ACE.Server.WorldEvents.WorldEventHooks.TrySelectBattleTarget(this))
                    return true;

                // WaffleACE fork, World Events Battle: a wave creature in its opening seconds goes for the other army when one is in
                // range (falls through to ordinary targeting when none is). One double read for every creature that is not stamped.
                if (ACE.Server.WorldEvents.WorldEventHooks.TrySelectBattleArmyFirstTarget(this))
                    return true;

                // Open World Threads (R11b/R13): an outdoor run creature also drops players past the circle and, when
                // interior-spawned, anything out of direct line of sight. Same list back for every other creature.
                var visibleTargets = FilterOutdoorPerimeterTargets(FilterTetheredTargets(GetAttackTargets()));

                // Taunt class ability - a still-valid forced target overrides tactic selection entirely.
                // The hold requires direct line of sight: if the taunter breaks LoS (hides behind
                // geometry), the taunt breaks and normal tactic selection resumes immediately below.
                if (TauntTarget != null)
                {
                    if (Timers.RunningTime < TauntExpiry && !TauntTarget.IsDead && visibleTargets.Contains(TauntTarget)
                        && IsDirectVisible(TauntTarget))
                    {
                        var prevTauntTarget = AttackTarget;
                        AttackTarget = TauntTarget;

                        // WaffleACE fork: a taunted World Events boss stops running at its old target
                        // (Monster_BossTargeting.cs). Ordinary monsters are unchanged.
                        if (ForceNearestPlayerTarget)
                            AbandonStaleApproach();

                        if (AttackTarget != prevTauntTarget)
                            EmoteManager.OnNewEnemy(AttackTarget);

                        return true;
                    }
                    TauntTarget = null;
                }

                // WaffleACE fork, World Events Hold: a seeker goes for a knight of its run, a hunter for a player who healed
                // one. After the Taunt hold on purpose, so a taunt still pulls a seeker off. Falls through to normal targeting
                // when nothing is in reach. One field read for every creature with no Hold tag.
                if (ACE.Server.WorldEvents.WorldEventHooks.TrySelectHoldTarget(this))
                    return true;

                if (visibleTargets.Count == 0)
                {
                    if (MonsterState != State.Return)
                        MoveToHome();

                    return false;
                }

                // Generally, a creature chooses whom to attack based on:
                //  - who it was last attacking,
                //  - who attacked it last,
                //  - or who caused it damage last.

                // When players first enter the creature's detection radius, however, none of these things are useful yet,
                // so the creature chooses a target randomly, weighted by distance.

                // Players within the creature's detection sphere are weighted by how close they are to the creature --
                // the closer you are, the more chance you have to be selected to be attacked.

                var prevAttackTarget = AttackTarget;

                // WaffleACE fork, World Events bosses: nearest PLAYER (with engagement lock + hysteresis), whatever tactic the weenie
                // authored (see Monster_BossTargeting.cs). After the Taunt hold above on purpose - Taunt is a
                // class ability and still outranks it. visibleTargets is already tether-filtered, so the
                // tether snap below has nothing left to correct and is skipped.
                if (ForceNearestPlayerTarget)
                {
                    FindNearestPlayerTarget(visibleTargets);

                    if (AttackTarget != null && AttackTarget != prevAttackTarget)
                        EmoteManager.OnNewEnemy(AttackTarget);

                    return AttackTarget != null;
                }

                switch (CurrentTargetingTactic)
                {
                    case TargetingTactic.None:

                        Console.WriteLine($"{Name}.FindNextTarget(): TargetingTactic.None");
                        break; // same as focused?

                    case TargetingTactic.Random:

                        // this is a very common tactic with monsters,
                        // although it is not truly random, it is weighted by distance
                        var targetDistances = BuildTargetDistance(visibleTargets);
                        AttackTarget = SelectWeightedDistance(targetDistances);
                        break;

                    case TargetingTactic.Focused:

                        break; // always stick with original target?

                    case TargetingTactic.LastDamager:

                        var lastDamager = DamageHistory.LastDamager?.TryGetAttacker() as Creature;
                        if (lastDamager != null)
                            AttackTarget = lastDamager;
                        break;

                    case TargetingTactic.TopDamager:

                        var topDamager = DamageHistory.TopDamager?.TryGetAttacker() as Creature;
                        if (topDamager != null)
                            AttackTarget = topDamager;
                        break;

                    // these below don't seem to be used in PY16 yet...

                    case TargetingTactic.Weakest:

                        // should probably shuffle the list beforehand,
                        // in case a bunch of levels of same level are in a group,
                        // so the same player isn't always selected
                        var lowestLevel = visibleTargets.OrderBy(p => p.Level).FirstOrDefault();
                        AttackTarget = lowestLevel;
                        break;

                    case TargetingTactic.Strongest:

                        var highestLevel = visibleTargets.OrderByDescending(p => p.Level).FirstOrDefault();
                        AttackTarget = highestLevel;
                        break;

                    case TargetingTactic.Nearest:

                        var nearest = BuildTargetDistance(visibleTargets);
                        AttackTarget = nearest[0].Target;
                        break;
                }

                //Console.WriteLine($"{Name}.FindNextTarget = {AttackTarget.Name}");

                // WaffleACE fork, World Events boss confinement. visibleTargets is already tether-filtered,
                // so a target outside the tether can only have arrived here from a branch that does not read
                // it: LastDamager/TopDamager pull straight from DamageHistory, and Focused/None leave the
                // previous target in place. Snap those to the nearest in-tether candidate rather than letting
                // the tactic hold a target the tether has ruled out - declining to retarget would leave the
                // boss walking after the kiter, which is the whole behaviour this feature exists to stop.
                if (IsTethered && !visibleTargets.Contains(AttackTarget as Creature))
                    AttackTarget = BuildTargetDistance(visibleTargets)[0].Target;

                // Open World Threads (R11b): the same snap for an outdoor run creature, whose filtered list can likewise
                // exclude a LastDamager/TopDamager/Focused pick (a player who has left the circle).
                if (P_OutdoorPerimeter != null && !visibleTargets.Contains(AttackTarget as Creature))
                    AttackTarget = BuildTargetDistance(visibleTargets)[0].Target;

                // Drift Tier level gate: the same snap for a gated creature, whose filtered list excludes a refused
                // LastDamager/TopDamager pick (DamageHistory is read directly) and whose Focused/None keeps the old target.
                if (LevelGateNeedsSnap(visibleTargets))
                    AttackTarget = BuildTargetDistance(visibleTargets)[0].Target;

                if (AttackTarget != null && AttackTarget != prevAttackTarget)
                    EmoteManager.OnNewEnemy(AttackTarget);

                return AttackTarget != null;
            }
            finally
            {
                //ServerPerformanceMonitor.AddToCumulativeEvent(ServerPerformanceMonitor.CumulativeEventHistoryType.Monster_Awareness_FindNextTarget, stopwatch.Elapsed.TotalSeconds);
            }
        }

        /// <summary>
        /// Returns a list of attackable targets currently visible to this monster
        /// </summary>
        public List<Creature> GetAttackTargets()
        {
            var visibleTargets = new List<Creature>();

            foreach (var creature in PhysicsObj.ObjMaint.GetVisibleTargetsValuesOfTypeCreature())
            {
                // ensure attackable
                if (!creature.Attackable && creature.TargetingTactic == TargetingTactic.None || creature.Teleporting) continue;

                // WaffleACE fork, World Events Hold: a knight is only ever chosen by a seeker (TrySelectHoldTarget), never by
                // an ordinary tactic, so the rest of the wave keeps going for the players.
                if (ACE.Server.WorldEvents.WorldEventHooks.IsHoldKnight(creature)) continue;

                // Drift Tier level gate: a player below this creature's MinPlayerTargetLevel, or a low owner's pet, is never a
                // candidate, so every tactic, the boss pick and the taunt hold choose among eligible targets only.
                if (RefusesTarget(creature)) continue;

                // ensure within 'detection radius' ?
                var chaseDistSq = creature == AttackTarget ? MaxChaseRangeSq : VisualAwarenessRangeSq;

                /*if (Location.SquaredDistanceTo(creature.Location) > chaseDistSq)
                    continue;*/

                if (PhysicsObj.get_distance_sq_to_object(creature.PhysicsObj, true) > chaseDistSq)
                    continue;

                // if this monster belongs to a faction,
                // ensure target does not belong to the same faction
                if (SameFaction(creature))
                {
                    // unless they have been provoked
                    if (!PhysicsObj.ObjMaint.RetaliateTargetsContainsKey(creature.Guid.Full))
                        continue;
                }

                // cannot switch AttackTargets with Tolerance.Target
                // (WaffleACE fork: except a ForceNearestPlayerTarget boss, which must always be free to switch
                // to whoever is now closest - Monster_BossTargeting.cs)
                if (Tolerance.HasFlag(Tolerance.Target) && creature != AttackTarget && !ForceNearestPlayerTarget)
                    continue;

                // can only target other monsters with Tolerance.Monster -- cannot target players or combat pets
                if (Tolerance.HasFlag(Tolerance.Monster) && (creature is Player || creature is CombatPet))
                    continue;

                visibleTargets.Add(creature);
            }

            return visibleTargets;
        }

        /// <summary>
        /// WaffleACE fork, World Events boss confinement (PropertyFloat 9009 TetherRadius). Drops every
        /// candidate further than the tether radius from this creature's Home position, so a boss can only
        /// ever acquire a player who is still at the event. Returns the input list unchanged - same
        /// reference, no allocation - for any creature without a tether, which is every monster in the game
        /// except a stamped world-event boss.
        ///
        /// Global coordinates, matching CheckMissHome's home-distance test rather than the physics
        /// object-to-object distance GetAttackTargets uses: the tether is measured against a fixed Home
        /// position, not against the creature, so there is no second physics object to measure to.
        /// </summary>
        public List<Creature> FilterTetheredTargets(List<Creature> targets)
        {
            var tetherRadius = TetherRadius;

            if (tetherRadius == null || tetherRadius.Value <= 0.0)
                return targets;

            var globalHomePos = GetPosition(PositionType.Home).ToGlobal();

            var filtered = new List<Creature>();

            foreach (var target in targets)
            {
                if (IsWithinTether(globalHomePos, target.Location.ToGlobal(), tetherRadius))
                    filtered.Add(target);
            }

            return filtered;
        }

        /// <summary>
        /// Returns the list of potential attack targets, sorted by closest distance 
        /// </summary>
        public List<TargetDistance> BuildTargetDistance(List<Creature> targets, bool distSq = false)
        {
            var targetDistance = new List<TargetDistance>();

            foreach (var target in targets)
                //targetDistance.Add(new TargetDistance(target, distSq ? Location.SquaredDistanceTo(target.Location) : Location.DistanceTo(target.Location)));
                targetDistance.Add(new TargetDistance(target, distSq ? (float)PhysicsObj.get_distance_sq_to_object(target.PhysicsObj, true) : (float)PhysicsObj.get_distance_to_object(target.PhysicsObj, true)));

            return targetDistance.OrderBy(i => i.Distance).ToList();
        }

        /// <summary>
        /// Uses weighted RNG selection by distance to select a target
        /// </summary>
        public Creature SelectWeightedDistance(List<TargetDistance> targetDistances)
        {
            if (targetDistances.Count == 1)
                return targetDistances[0].Target;

            // http://asheron.wikia.com/wiki/Wi_Flag

            var distSum = targetDistances.Select(i => i.Distance).Sum();

            // get the sum of the inverted ratios
            var invRatioSum = targetDistances.Count - 1;

            // roll between 0 - invRatioSum here,
            // instead of 0-1 (the source of the original wi bug)
            var rng = ThreadSafeRandom.Next(0.0f, invRatioSum);

            // walk the list
            var invRatio = 0.0f;
            foreach (var targetDistance in targetDistances)
            {
                invRatio += 1.0f - (targetDistance.Distance / distSum);

                if (rng < invRatio)
                    return targetDistance.Target;
            }
            // precision error?
            Console.WriteLine($"{Name}.SelectWeightedDistance: couldn't find target: {string.Join(",", targetDistances.Select(i => i.Distance))}");
            return targetDistances[0].Target;
        }

        /// <summary>
        /// If one of these fields is set, monster scanning for targets when it first spawns in
        /// is terminated immediately
        /// </summary>
        private static readonly Tolerance ExcludeSpawnScan = Tolerance.NoAttack | Tolerance.Appraise | Tolerance.Provoke | Tolerance.Retaliate;

        /// <summary>CheckTargets' own exclusion, shared with the Balance Trials start-grace release (Monster_Tick).</summary>
        private bool SpawnScanExcluded => !Attackable && TargetingTactic == TargetingTactic.None || (Tolerance & ExcludeSpawnScan) != 0;

        /// <summary>
        /// Called when a monster is first spawning in
        /// </summary>
        public void CheckTargets()
        {
            if (SpawnScanExcluded)
                return;

            var actionChain = new ActionChain();
            actionChain.AddDelaySeconds(0.75f);
            actionChain.AddAction(this, CheckTargets_Inner);
            actionChain.EnqueueChain();
        }

        public void CheckTargets_Inner()
        {
            Creature closestTarget = null;
            var closestDistSq = float.MaxValue;

            foreach (var creature in PhysicsObj.ObjMaint.GetVisibleTargetsValuesOfTypeCreature())
            {
                if (creature is Player player && (!player.Attackable || player.Teleporting || (player.Hidden ?? false)))
                    continue;

                if (Tolerance.HasFlag(Tolerance.Monster) && (creature is Player || creature is CombatPet))
                    continue;

                // Drift Tier level gate: an ineligible nearest player must not hide a farther eligible one from this scan.
                if (RefusesTarget(creature))
                    continue;

                //var distSq = Location.SquaredDistanceTo(creature.Location);
                var distSq = PhysicsObj.get_distance_sq_to_object(creature.PhysicsObj, true);
                if (distSq < closestDistSq)
                {
                    closestDistSq = (float)distSq;
                    closestTarget = creature;
                }
            }
            if (closestTarget == null || closestDistSq > VisualAwarenessRangeSq)
                return;

            closestTarget.AlertMonster(this);
        }

        /// <summary>
        /// The most common value from retail
        /// Some other common values are in the range of 12-25
        /// </summary>
        public const float VisualAwarenessRange_Default = 18.0f;

        /// <summary>
        /// The highest value found in the current database
        /// </summary>
        public const float VisualAwarenessRange_Highest = 75.0f;

        public double? VisualAwarenessRange
        {
            get => GetProperty(PropertyFloat.VisualAwarenessRange);
            set { if (!value.HasValue) RemoveProperty(PropertyFloat.VisualAwarenessRange); else SetProperty(PropertyFloat.VisualAwarenessRange, value.Value); }
        }

        public double? AuralAwarenessRange
        {
            get => GetProperty(PropertyFloat.AuralAwarenessRange);
            set { if (!value.HasValue) RemoveProperty(PropertyFloat.AuralAwarenessRange); else SetProperty(PropertyFloat.AuralAwarenessRange, value.Value); }
        }

        private float? _visualAwarenessRangeSq;

        public float VisualAwarenessRangeSq
        {
            get
            {
                if (_visualAwarenessRangeSq == null)
                {
                    var visualAwarenessRange = (float)((VisualAwarenessRange ?? VisualAwarenessRange_Default) * PropertyManager.GetDouble("mob_awareness_range").Item);

                    _visualAwarenessRangeSq = visualAwarenessRange * visualAwarenessRange;
                }

                return _visualAwarenessRangeSq.Value;
            }
        }

        private float? _auralAwarenessRangeSq;

        public float AuralAwarenessRangeSq
        {
            get
            {
                if (_auralAwarenessRangeSq == null)
                {
                    var auralAwarenessRange = (float)((AuralAwarenessRange ?? VisualAwarenessRange ?? VisualAwarenessRange_Default) * PropertyManager.GetDouble("mob_awareness_range").Item);

                    _auralAwarenessRangeSq = auralAwarenessRange * auralAwarenessRange;
                }

                return _auralAwarenessRangeSq.Value;
            }
        }

        /// <summary>
        /// A monster can only alert friendly mobs to the presence of each attack target
        /// once every AlertThreshold
        /// </summary>
        private static readonly TimeSpan AlertThreshold = TimeSpan.FromMinutes(2);

        /// <summary>
        /// AttackTarget => last alerted time
        /// </summary>
        private Dictionary<uint, DateTime> Alerted;

        /// <summary>
        /// Whether <see cref="AlertFriendly"/> may wake <paramref name="nearby"/>: an idle, attackable (or tactic-driven) creature that
        /// tolerates alerts. Never a player: a player's CreatureType is Human and it starts out not awake, so a waking Human monster
        /// used to "alert" the players around it, writing their AttackTarget and, for a society member, a retaliate target.
        /// </summary>
        internal static bool CanBeAlerted(Creature nearby)
        {
            if (nearby == null || nearby is Player || nearby.IsAwake || !nearby.Attackable && nearby.TargetingTactic == TargetingTactic.None)
                return false;

            return (nearby.Tolerance & AlertExclude) == 0;
        }

        public void AlertFriendly()
        {
            // if current attacker has already alerted this monster recently,
            // don't re-alert friendlies
            if (Alerted != null && Alerted.TryGetValue(AttackTarget.Guid.Full, out var lastAlertTime) && DateTime.UtcNow - lastAlertTime < AlertThreshold)
                return;

            var visibleObjs = PhysicsObj.ObjMaint.GetVisibleObjects(PhysicsObj.CurCell);

            var targetCreature = AttackTarget as Creature;

            // WaffleACE fork, World Events Hold: a seeker going for a knight does not recruit the monsters around it, or one
            // seeker would turn its whole pack onto the knight.
            if (ACE.Server.WorldEvents.WorldEventHooks.IsHoldKnight(targetCreature))
                return;

            var alerted = false;

            foreach (var obj in visibleObjs)
            {
                var nearbyCreature = obj.WeenieObj.WorldObject as Creature;
                if (!CanBeAlerted(nearbyCreature))
                    continue;

                if (CreatureType != null && CreatureType == nearbyCreature.CreatureType ||
                      FriendType != null && FriendType == nearbyCreature.CreatureType)
                {
                    //var distSq = Location.SquaredDistanceTo(nearbyCreature.Location);
                    var distSq = PhysicsObj.get_distance_sq_to_object(nearbyCreature.PhysicsObj, true);
                    if (distSq > nearbyCreature.AuralAwarenessRangeSq)
                        continue;

                    // scenario: spawn a faction mob, and then spawn a non-faction mob next to it, of the same CreatureType
                    // the spawning mob will become alerted by the faction mob, and will then go to alert its friendly types
                    // the faction mob happens to be a friendly type, so it in effect becomes alerted to itself
                    // this is to prevent the faction mob from adding itself to its retaliate targets / visible targets,
                    // and setting itself to its AttackTarget
                    if (nearbyCreature == AttackTarget)
                        continue;

                    if (nearbyCreature.SameFaction(targetCreature))
                        nearbyCreature.AddRetaliateTarget(AttackTarget);

                    if (PotentialFoe(targetCreature))
                    {
                        if (nearbyCreature.PotentialFoe(targetCreature))
                            nearbyCreature.AddRetaliateTarget(AttackTarget);
                        else
                            continue;
                    }

                    alerted = true;

                    // WaffleACE fork, World Events Hold: an alerted seeker goes for its knight, not the alert's target.
                    if (ACE.Server.WorldEvents.WorldEventHooks.KeepsHoldSeekerLock(nearbyCreature, this))
                        continue;

                    // WaffleACE fork, World Events Battle: a boss in its opening duel is not recruited by the alert.
                    if (ACE.Server.WorldEvents.WorldEventHooks.KeepsBattleDuelLock(nearbyCreature, this))
                        continue;

                    // WaffleACE fork, World Events Battle: an army creature in its opening seconds is not recruited off the other army.
                    if (ACE.Server.WorldEvents.WorldEventHooks.KeepsBattleArmyFirstLock(nearbyCreature, AttackTarget))
                        continue;

                    nearbyCreature.AttackTarget = AttackTarget;
                    nearbyCreature.WakeUp(false);
                }
            }
            // only set alerted if monsters were actually alerted
            if (alerted)
            {
                if (Alerted == null)
                    Alerted = new Dictionary<uint, DateTime>();

                Alerted[AttackTarget.Guid.Full] = DateTime.UtcNow;
            }
        }

        /// <summary>
        /// Wakes up a faction monster from any non-faction monsters wandering within range
        /// </summary>
        public void FactionMob_CheckMonsters()
        {
            if (MonsterState != State.Idle) return;

            var creatures = PhysicsObj.ObjMaint.GetVisibleTargetsValuesOfTypeCreature();

            foreach (var creature in creatures)
            {
                // ensure type isn't already handled elsewhere
                if (creature is Player || creature is CombatPet)
                    continue;

                // ensure attackable
                if (creature.IsDead || !creature.Attackable && creature.TargetingTactic == TargetingTactic.None || creature.Teleporting)
                    continue;

                // ensure another faction
                if (SameFaction(creature) && !PotentialFoe(creature))
                    continue;

                // ensure within detection range
                if (PhysicsObj.get_distance_sq_to_object(creature.PhysicsObj, true) > VisualAwarenessRangeSq)
                    continue;

                creature.AlertMonster(this);
                break;
            }
        }
    }
}
