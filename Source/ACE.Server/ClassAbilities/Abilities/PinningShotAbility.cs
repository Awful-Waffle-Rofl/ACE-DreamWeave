using System;

using ACE.Common;
using ACE.Entity.Enum;
using ACE.Server.Entity;
using ACE.Server.Managers;
using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.WorldObjects;

namespace ACE.Server.ClassAbilities.Abilities
{
    /// <summary>
    /// Archer T2, taking the slot Heavy Draw vacated in the 2026-09-12 class ability overhaul: a missile hit
    /// has a 10/20/30% chance by rank to pin the target in place for 5 seconds. A PIN IS NOT A STUN - the
    /// pinned creature still attacks and still casts, it simply cannot close or flee - and each target
    /// carries an 8 second immunity afterwards (it starts when the pin ends), so the effect cannot be
    /// chain-applied into a permanent lock.
    ///
    /// ONE ROLL PER VOLLEY (owner ruling, Archer pass): a missile volley rolls the chance ONCE at launch
    /// (Player.RollClassAbilityVolleyPin) and stamps the result on every projectile of the volley - the
    /// primary arrow, the multishot extras, the overflow arrows and the Double Volley re-fire. On a win,
    /// every arrow that LANDS pins its target; an arrow that misses never reaches this hook, so it is
    /// exempt. On a loss, none pin. Spell hits keep their own per-hit roll.
    /// Both of those limits are the reason the entry is a control tool rather than a damage rider, which is
    /// what Archer T2 was a wall of before the overhaul.
    ///
    /// A PIN IS NOT A RUN-SPEED DEBUFF, AND CANNOT BE. MovementSystem.GetRunRate floors its result at a
    /// positive rate even at skill 0 (the else branch adds a constant 4 before dividing), so a movement-rate
    /// debuff cannot root anything - it would look implemented and do nothing. The pin instead holds the
    /// creature's NextMoveTime forward and cancels the move in flight; see
    /// Creature.TryApplyClassAbilityPin for the mechanism and for why the hold alone is insufficient.
    ///
    /// A MOVEMENT SLOW, HOWEVER, IS ACHIEVABLE, AND IS NOW IMPLEMENTED: the target is held to
    /// class_ability_pinningshot_slow_factor of normal speed (0.2, a fifth) for
    /// class_ability_pinningshot_slow_seconds (10) AFTER the pin ends. It does NOT ride the Run skill, for
    /// exactly the reason the paragraph above gives - it rides MoveToParameters.Speed / MovementParameters.Speed,
    /// the wire and server "walk/run speed multiplier", which MotionTable.add_motion applies straight to the
    /// motion's velocity, omega and animation framerate with no minimum clamp anywhere in the path. See
    /// Creature.TryApplyClassAbilityMoveSlow and Creature.CurrentMovementSlowFactor.
    ///
    /// AND THE GetRunRate FLOOR IS EXACTLY WHY THE SLOW CAN NEVER BECOME A ROOT: a rate multiplier scales
    /// distance per second, so any factor above 0 still moves the creature, and the tunable's own guard refuses
    /// anything outside the open interval (0.0, 1.0). Rooting remains the pin's job, bounded by its duration and
    /// its immunity window; the slow is a tail on that, never a substitute for it.
    ///
    /// "STILL ATTACKS AND CASTS" FALLS OUT OF THE ENGINE, it is not implemented here. Movement gates on
    /// Creature.MoveReady() - Monster_Navigation.StartTurn early-outs on it, and so does CombatPet_Follow -
    /// while the attack branches in Monster_Tick gate on Creature.AttackReady(), which reads NextAttackTime /
    /// NextMagicAttackTime and IsAttackRange() and never consults NextMoveTime or the pin. So a pinned
    /// creature already in range keeps swinging and casting on its own timers, and only its approach and its
    /// flight are suppressed.
    ///
    /// RIDES THE EXISTING IOutgoingDamageAbility HOOK rather than a new one. That hook is already "a landed
    /// weapon hit vs a monster, after damage calculation, never PvP and never on a miss" - which is exactly
    /// this ability's trigger - and it already carries the CombatType on the DamageEvent, so the missile
    /// gate is a field read rather than a new dispatch. The four Spellsword procs ride it the same way
    /// without modifying damage; see the registry's Phase 13 comment. This handler likewise leaves
    /// damageEvent.Damage untouched.
    ///
    /// IT ALSO RIDES ISpellHitAbility as of 2026-09-13, so a landed damaging spell projectile can pin too.
    /// THE SECOND INTERFACE IS THE OPT-IN, AND THAT IS THE WHOLE POINT OF DOING IT THIS WAY. Spell damage
    /// does not reach ApplyOutgoingDamageClassAbilities at all (its only call site is Player.DamageTarget,
    /// the weapon path; SpellProjectile.DamageTarget is a different method on a different type and never
    /// calls it), so spell reach could NOT be granted by widening that dispatch without handing it to all
    /// 23 handlers hanging off it - Bloodlust, Poison Weapon, Sundermark, Hunter's Mark, Savage Blows and
    /// the rest - none of which may have it. Declaring the interface here means the C# type list is the
    /// permission list, so the reach cannot leak to a handler that did not ask for it. Dispelling Edge is
    /// wired the same way and for the same reason; BerserkRageAbility is the prior art for one handler
    /// carrying two hooks.
    ///
    /// THE TWO PATHS CANNOT DOUBLE-PROC A SINGLE HIT. They are reached from disjoint call sites: the weapon
    /// path only from Player.DamageTarget (whose own comment records that spells never route through it),
    /// the spell path only from SpellProjectile.OnCollideObject. A weapon swing reaches one, a spell
    /// projectile the other, neither reaches both.
    ///
    /// THE MISSILE GATE STAYS ON THE WEAPON PATH ONLY. Melee is excluded there by AppliesTo; on the spell
    /// path it is excluded structurally, because ISpellHitAbility never fires for a weapon swing at all -
    /// so the spell path deliberately applies no CombatType test (there is no meaningful one to apply, and
    /// DamageEvent.CombatType is not available there).
    /// </summary>
    public class PinningShotAbility : IOutgoingDamageAbility, ISpellHitAbility, IAbilityReadout
    {
        public ClassAbilityDefinition Definition { get; } = new ClassAbilityDefinition
        {
            Id = ClassAbilityId.PinningShot,
            AbilityClass = ClassAbilityClass.Archer,
            Tier = 2,
            Name = "pinning_shot",
            DisplayName = "Pinning Shot",
            // Live text: the chance ladder is chanceBase + (rank - 1) * chanceStep (Chance / ChanceFor / GetReadout);
            // the pin and re-pin immunity lengths are class_ability_pinningshot_duration_seconds / _immunity_seconds.
            DescriptionTemplate = "Your missile volleys and damaging spell projectiles can pin a target in place for " +
                          "{v:class_ability_pinningshot_duration_seconds|num} seconds. A volley rolls once: on a win every arrow " +
                          "that lands pins its target, on a loss none do. A pinned creature can still attack and cast, but its melee, " +
                          "missile and spell hits on players and combat pets (not mules) deal {v:class_ability_pinningshot_damage_reduction|pct}% " +
                          "less damage while it is pinned and while it is slowed afterwards; damage over time is not reduced. Higher Assess Creature adds to that " +
                          "reduction, by at most {v:class_ability_pinningshot_damage_reduction_affinity_cap|pct} percentage points. " +
                          "A target cannot be pinned again for {v:class_ability_pinningshot_immunity_seconds|num} seconds after a pin ends.",
            RankTailTemplate = "{ladder:class_ability_pinningshot_chance_base,class_ability_pinningshot_chance_step|pct}% chance to " +
                          "pin",
            MaxRank = 3,
            CostPerRank = new[] { 1, 1, 1 },   // reprice reversal 2026-09-29: back to 1/rank (was 2/rank premium reprice 2026-09-13)
            Implemented = true,
            AffinitySkill = Skill.AssessCreature,
            Ceilings = new[]
            {
                new ClassAbilityCeiling { Id = "affinity", Bounds = CeilingBounds.Affinity, Source = CeilingSource.Tunable, Key = "class_ability_affinity_chance_cap", Label = "max chance from affinity", Format = "pct" },
                new ClassAbilityCeiling { Id = "affinity_reduction", Bounds = CeilingBounds.Affinity, Source = CeilingSource.Tunable, Key = "class_ability_pinningshot_damage_reduction_affinity_cap", Label = "max reduction from affinity", Format = "pct" },
                new ClassAbilityCeiling { Id = "pinmax", Bounds = CeilingBounds.Total, Source = CeilingSource.Constant, ConstantValue = _ => PinReductionMath.MaxReduction, ConstantRef = "PinReductionMath.MaxReduction", Label = "max pin damage reduction", Format = "pct" },
            },
        };

        /// <summary>
        /// The "missile hits only" rule as a pure decision, so it is unit testable and so the gate cannot be
        /// lost if this ever moves to another dispatch site. IOutgoingDamageAbility covers melee AND missile
        /// (and multi-shot extra hits), so without this every melee swing would roll a pin.
        ///
        /// THIS IS THE WEAPON PATH'S GATE AND ONLY THE WEAPON PATH'S. The spell path (OnSpellHit) does not
        /// consult it: a spell projectile is not a weapon swing, so there is no CombatType to test and melee
        /// is already excluded by the fact that ISpellHitAbility never fires for one.
        /// </summary>
        public static bool AppliesTo(CombatType combatType) => combatType == CombatType.Missile;

        /// <summary>
        /// The proc chance at a given rank: the ability's OWN rank bonus (base + step*(rank-1)) SCALED by the
        /// Assess Creature affinity multiplier, with the added amount CAPPED. Pure for testability, matching
        /// PocketSandAbility.Chance / SundermarkAbility.Chance.
        ///
        /// <paramref name="affinityMultiplier"/> is what
        /// Player.GetClassAbilityAffinityMultiplier(Skill.AssessCreature) returns: a factor >= 1.0 that is
        /// EXACTLY 1.0 at zero effective Assess Creature, leaving the chance bit-identical to rank alone.
        /// Floored at 1.0 here as well, so a caller that hands over 0.0 - the neutral value of the OLD
        /// additive primitive, and an easy mistake because the two have identical shapes - degrades to
        /// rank-only rather than silently multiplying the whole bonus away.
        ///
        /// <paramref name="affinityCap"/> bounds the AMOUNT the affinity multiply ADDS
        /// (rankBonus * multiplier - rankBonus), never the rank ladder and never the factor itself
        /// (class_ability_affinity_chance_cap). It applies here because this IS a proc chance, the scope that
        /// tunable's own doc comment gives it. It matters more than usual on this entry: the ability is
        /// crowd control, and an uncapped linear rider would walk a 30% pin toward a permanent root on every
        /// shot - the immunity window bounds how OFTEN a pin can land, but only this clamp bounds how often
        /// the roll wins. A cap of 0 means uncapped. There is no equipment mod for this entry, so no gear
        /// term sits outside the clamp.
        /// </summary>
        public static double Chance(int rank, double chanceBase, double chanceStep, double affinityMultiplier, double affinityCap = 0.0)
        {
            if (rank <= 0)
                return 0.0;

            var rankBonus = chanceBase + (rank - 1) * chanceStep;

            // The multiplier scales this ability's OWN rank bonus. What the cap bounds is the AMOUNT that
            // multiply ADDS, not the factor itself - the factor is a bare number like 1.51 and clamping it
            // against a tunable expressed in percentage points would be a unit error.
            var added = rankBonus * Math.Max(1.0, affinityMultiplier) - rankBonus;

            if (affinityCap > 0.0)
                added = Math.Min(added, affinityCap);

            return Math.Max(0.0, rankBonus + added);
        }

        /// <summary>
        /// Where the damage-reduction window ends, given what ACTUALLY happened to the creature: the end of the
        /// pin's slow window (Creature.PinSlowWindowEnd, the sum the slow itself is written with) when the pin's
        /// slow was applied, the pin's own end when it was not. Pure over the creature's pin state, so a REAL slow
        /// refusal (a stronger slow already running) can be tested against it.
        /// </summary>
        internal static double PinReductionEnd(Creature target, bool slowApplied, double slowSeconds) =>
            slowApplied ? target.PinSlowWindowEnd(slowSeconds) : target.ClassAbilityPinnedUntil;

        /// <summary>
        /// The fraction of outgoing damage a creature pinned by <paramref name="archer"/> loses: the flat base
        /// (class_ability_pinningshot_damage_reduction, the same at every rank) multiplied by Assess Creature, the
        /// amount the multiply adds capped by class_ability_pinningshot_damage_reduction_affinity_cap. The ONE
        /// place the magnitude is assembled from tunables.
        /// </summary>
        public static double PinDamageReductionFor(Player archer)
        {
            return PinReductionMath.Magnitude(
                PropertyManager.GetDouble("class_ability_pinningshot_damage_reduction").Item,
                archer.GetClassAbilityAffinityMultiplier(Skill.AssessCreature),
                PropertyManager.GetDouble("class_ability_pinningshot_damage_reduction_affinity_cap").Item);
        }

        /// <summary>
        /// Rolls the pin on a landed MISSILE hit. Deliberately does not touch damageEvent.Damage - this hook
        /// is used here purely as a "landed weapon hit vs a monster" trigger.
        ///
        /// PvE is already guaranteed by the dispatch (Player.ApplyOutgoingDamageClassAbilities returns early
        /// when the target is a Player, and never runs on a miss), and the pet exclusion is re-stated in
        /// Creature.CanBeClassAbilityPinned so no site can pin a player's own summon.
        /// </summary>
        public void ModifyOutgoingDamage(Player attacker, int rank, Creature target, DamageEvent damageEvent)
        {
            if (damageEvent == null)
                return;

            // WEAPON PATH ONLY: missile hits, never melee. See AppliesTo.
            if (!AppliesTo(damageEvent.CombatType))
                return;

            // the volley's single roll rides the projectile; null (no roll made) falls back to a per-hit roll
            TryPin(attacker, rank, target, damageEvent.DamageSource?.ClassAbilityVolleyPinRoll);
        }

        /// <summary>
        /// The SPELL path: a landed damaging spell projectile of any school rolls the same pin.
        ///
        /// No school test and no CombatType test - the dispatch already guarantees this is a damaging spell
        /// projectile that landed on a monster, and a weapon swing can never arrive here. The projectile
        /// itself is unused: the pin is a status applied to the struck target, not a rider on the hit.
        /// </summary>
        public void OnSpellHit(Player caster, int rank, Creature primaryTarget, SpellProjectile projectile)
        {
            // spell hits keep their existing per-hit roll
            TryPin(caster, rank, primaryTarget, null);
        }

        /// <summary>
        /// The proc chance for this player at this rank, with the Assess Creature multiplier and the affinity
        /// cap read live - the one place the chance is assembled from tunables, shared by the per-hit roll and
        /// the once-per-volley roll so the two cannot drift.
        /// </summary>
        public static double ChanceFor(Player attacker, int rank)
        {
            // Assess Creature is MULTIPLICATIVE on Pinning Shot's own rank bonus (2026-09-12 overhaul), not
            // an additive rider beside it. At zero effective Assess Creature the factor is exactly 1.0 and
            // the proc chance is bit-identical to rank alone. class_ability_affinity_chance_cap, passed
            // below, bounds the AMOUNT the multiply adds rather than a raw skill quotient.
            var assessCreature = attacker.GetClassAbilityAffinityMultiplier(Skill.AssessCreature);

            return Chance(rank,
                PropertyManager.GetDouble("class_ability_pinningshot_chance_base").Item,
                PropertyManager.GetDouble("class_ability_pinningshot_chance_step").Item,
                assessCreature,
                PropertyManager.GetDouble("class_ability_affinity_chance_cap").Item);
        }

        /// <summary>
        /// Whether a landed hit wins its pin roll. A volley's pre-rolled result (TRUE/FALSE) is final - a
        /// loss means NO arrow of the volley pins, a win means EVERY landing arrow does - and the per-hit
        /// roll is not even drawn. Only when no volley roll exists (null) does <paramref name="perHitRoll"/>
        /// run. Pure, so the all-or-none rule is unit testable.
        /// </summary>
        public static bool ResolveRoll(bool? volleyPinRoll, Func<bool> perHitRoll) => volleyPinRoll ?? perHitRoll();

        /// <summary>
        /// The proc body both dispatch paths share, so the roll, the tunable reads, the legality check and
        /// the notification cannot drift between them. Factored out when the spell path was added on
        /// 2026-09-13; every line of it came from the weapon path unchanged.
        /// </summary>
        private static void TryPin(Player attacker, int rank, Creature target, bool? volleyPinRoll)
        {
            if (rank <= 0 || attacker == null || target == null)
                return;

            // cheapest rejection first: a target already pinned, still immune, dead, or not a legal pin
            // target at all costs one field compare and no roll
            if (!target.CanBeClassAbilityPinned())
                return;

            // A volley's arrows share ONE roll made at launch; only a hit with no volley roll (a spell, or a
            // projectile outside a launched volley) rolls here.
            if (!ResolveRoll(volleyPinRoll, () => ThreadSafeRandom.Next(0.0f, 1.0f) <= ChanceFor(attacker, rank)))
                return;

            var duration = PropertyManager.GetDouble("class_ability_pinningshot_duration_seconds").Item;
            var immunity = PropertyManager.GetDouble("class_ability_pinningshot_immunity_seconds").Item;

            if (!target.TryApplyClassAbilityPin(duration, immunity))
                return;

            attacker.OnClassAbilityPinApplied(target, duration);

            // The post-pin movement slow. Read AFTER the pin is confirmed applied, because the slow window is
            // derived from ClassAbilityPinnedUntil - there is no window to arm without a pin. Either tunable at
            // its disabling value (0 seconds, or a factor outside the open interval 0.0 to 1.0) makes
            // TryApplyClassAbilityMoveSlow refuse, and this whole block then costs two dictionary reads and no
            // behaviour change at all.
            var slowSeconds = PropertyManager.GetDouble("class_ability_pinningshot_slow_seconds").Item;
            var slowFactor = (float)PropertyManager.GetDouble("class_ability_pinningshot_slow_factor").Item;

            var slowApplied = target.TryApplyClassAbilityMoveSlow(slowSeconds, slowFactor);

            // The defensive rider: the pinned creature deals less damage to players and combat pets while it is
            // pinned AND through the slow that follows. THE ONLY WRITER; one site covers the weapon and the spell
            // pin. The window follows what ACTUALLY happened to the creature: with the slow applied it ends where
            // the slow window ends (target.PinSlowWindowEnd, the sum the slow itself is written with, from the same
            // slowSeconds read above); with the slow refused or disabled (zero seconds, a factor outside the open
            // interval, or a stronger running slow that kept its own window) it ends with the pin.
            var reductionEnd = PinReductionEnd(target, slowApplied, slowSeconds);

            target.TryApplyPinDamageReduction(PinDamageReductionFor(attacker), reductionEnd);

            if (slowApplied)
            {
                // EnchantDownGrey (0x8C) rather than the EnchantDownBlue the design note suggested: Blue is
                // already the fade visual for two other class abilities (Resonance and Spellsurge, in
                // Player_ClassAbilityBuffs.ClassAbilityBuffsHeartbeat), and a debuff marker shared with an
                // unrelated entry teaches players the wrong thing. Grey has no other hardcoded user anywhere in
                // ACE.Server, stays inside the Enchant family the rest of the class-ability visuals use, and
                // reads as leaden rather than as an elemental hit. Broadcast on the TARGET, which is where the
                // slow is.
                target.EnqueueBroadcast(new GameMessageScript(target.Guid, PlayScript.EnchantDownGrey));
            }
        }

        /// <summary>
        /// Reports the PROC CHANCE, not the 5 second duration: the duration is rank-invariant, so chance is
        /// the only number rank moves and the only one worth a live readout. Affinity is the CAPPED amount
        /// the Assess Creature multiply ADDS (clamped the same way Chance() clamps it), so the three
        /// displayed terms still sum to Effective.
        ///
        /// The null-conditional on the affinity read is for the readout unit tests, which call this with a
        /// null Player because Player's static initializer cannot run under the test host - and it falls
        /// back to 1.0, the NEUTRAL factor, never 0.0.
        /// </summary>
        public ClassAbilityReadout GetReadout(Player player, int rank)
        {
            var chanceBase = PropertyManager.GetDouble("class_ability_pinningshot_chance_base").Item;
            var chanceStep = PropertyManager.GetDouble("class_ability_pinningshot_chance_step").Item;
            var affinityCap = PropertyManager.GetDouble("class_ability_affinity_chance_cap").Item;

            var rankBonus = rank <= 0 ? 0.0 : chanceBase + (rank - 1) * chanceStep;

            // NEUTRAL IS 1.0, NOT 0.0. The null-Player fallback must be the identity factor: 0.0 would not
            // omit the rider, it would multiply this ability's entire rank bonus away.
            var multiplier = player?.GetClassAbilityAffinityMultiplier(Skill.AssessCreature) ?? 1.0;

            // The RAW (pre-clamp) amount the multiply adds. This is the quantity the affinity cap bounds,
            // so it is also the quantity the cap must be compared against.
            var rawAdded = Math.Max(0.0, rankBonus * multiplier - rankBonus);

            // Chance() applies the clamp itself; this only records whether it bit, for CapNote.
            var affinityCapBites = affinityCap > 0.0 && rawAdded > affinityCap;

            // The CAPPED added amount, so Affinity below matches what Chance() actually folds in.
            var clampedAdded = affinityCap > 0.0 ? Math.Min(rawAdded, affinityCap) : rawAdded;

            var chance = Chance(rank, chanceBase, chanceStep, multiplier, affinityCap);

            // The damage-reduction rider's own RAW (pre-clamp) numbers, assembled the way PinDamageReductionFor does.
            var reductionBase = PropertyManager.GetDouble("class_ability_pinningshot_damage_reduction").Item;
            var reductionAdded = Math.Max(0.0, reductionBase * Math.Max(1.0, multiplier) - reductionBase);
            var reductionAffinityCap = PropertyManager.GetDouble("class_ability_pinningshot_damage_reduction_affinity_cap").Item;

            // PinReductionMath.MaxReduction sees the base plus the affinity amount AFTER the affinity cap, so that is what it is read against.
            var reductionAfterAffinityCap = reductionAffinityCap > 0.0 ? Math.Min(reductionAdded, reductionAffinityCap) : reductionAdded;

            return new ClassAbilityReadout
            {
                HasValue = true,
                Skill = rankBonus * 100.0,
                Affinity = clampedAdded * 100.0,
                Gear = 0.0,
                Effective = chance * 100.0,
                Unit = "%",
                Label = "pin proc",
                Per = null,
                CapNote = affinityCapBites ? "affinity cap" : null,
                Ceilings = new[]
                {
                    ClassAbilityCeilings.Read(Definition, "affinity", rawAdded * 100.0, rank, ClassAbilityText.Live),
                    ClassAbilityCeilings.Read(Definition, "affinity_reduction", reductionAdded * 100.0, rank, ClassAbilityText.Live),
                    ClassAbilityCeilings.Read(Definition, "pinmax", (reductionBase + reductionAfterAffinityCap) * 100.0, rank, ClassAbilityText.Live),
                },
            };
        }
    }
}
