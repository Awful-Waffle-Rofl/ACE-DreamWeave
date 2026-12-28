namespace ACE.Server.WorldObjects
{
    /// <summary>
    /// Drift Tier level gate (Docs: Drift Tier scope, section 3): a creature stamped with
    /// <see cref="Creature.MinPlayerTargetLevel"/> never targets, and never damages, a player below that level, nor a combat
    /// pet whose owner is below it. Those players may still attack it and still earn from the kill.
    ///
    /// This class is the ONE place the rule is written. Every chokepoint (the AttackTarget setter, GetAttackTargets, CanDamage,
    /// both damage intakes, the monster-effect reactor dispatch) asks it, so a later tier or a rule change edits this file
    /// only. Pure: it reads levels and ownership and touches no world state, so it is testable without a live world.
    /// </summary>
    public static class TargetLevelGate
    {
        /// <summary>
        /// The core rule on plain numbers: refused when the gate is on (minLevel above 0) and the answerable level is known and
        /// below it. A null answerable level means the candidate is not on the players' side (a monster, an NPC, an
        /// ownerless pet) and is never refused.
        /// </summary>
        public static bool RefusesLevel(int minLevel, int? answerableLevel)
        {
            return minLevel > 0 && answerableLevel.HasValue && answerableLevel.Value < minLevel;
        }

        /// <summary>
        /// The level the gate judges <paramref name="candidate"/> by: a Player's own level (a missing level reads as 1), a
        /// combat pet's OWNER's level (a pet is treated as its owner), and null for everything else, an ownerless pet included.
        /// </summary>
        public static int? AnswerableLevel(WorldObject candidate)
        {
            switch (candidate)
            {
                case Player player:
                    return player.Level ?? 1;

                case CombatPet pet:
                    var owner = pet.P_PetOwner;
                    return owner != null ? owner.Level ?? 1 : (int?)null;

                default:
                    return null;
            }
        }

        /// <summary>True when a creature gated at <paramref name="minLevel"/> must not target or damage <paramref name="candidate"/>.</summary>
        public static bool Refuses(int minLevel, WorldObject candidate)
        {
            if (minLevel <= 0 || candidate == null)
                return false;

            return RefusesLevel(minLevel, AnswerableLevel(candidate));
        }

        /// <summary>
        /// The gated creature answerable for a damage source: the source itself when it is a creature, or the creature that
        /// launched it when it is a projectile (ProjectileSource). Null when that creature is not gated, which is every
        /// creature in the game except a Drift Tier spawn.
        /// </summary>
        public static Creature GatedSource(WorldObject source)
        {
            var creature = source as Creature ?? source?.ProjectileSource as Creature;

            return creature != null && creature.MinPlayerTargetLevel > 0 ? creature : null;
        }

        /// <summary>
        /// The damage-intake backstop: true when <paramref name="source"/> (a gated creature, or its projectile) would land a
        /// hit on <paramref name="victim"/> that the gate refuses. Player.TakeDamage, Creature.TakeDamage and
        /// SpellProjectile.DamageTarget all ask this, so melee, arrows, spell projectiles, damage riders, reflect and riposte
        /// all stop here even if a path upstream let one through. Enchantment DoT ticks reach TakeDamage with no source, so
        /// EnchantmentManager's per-caster tick loop asks this itself.
        /// </summary>
        public static bool RefusesHit(WorldObject source, WorldObject victim)
        {
            var gated = GatedSource(source);

            return gated != null && Refuses(gated.MinPlayerTargetLevel, victim);
        }

        /// <summary>
        /// The mirror of <see cref="RefusesHit"/> for a fighting mule (Fighting Mules final review I2, design rules 2 and 26): true when
        /// <paramref name="victim"/> is a gated creature that REFUSES the mule (its owner is below the gate) and <paramref name="source"/>
        /// is that mule or its projectile. A mule's level comes from the account, not the owner, so without this a low-level alt could send a
        /// high-level mule at a Drift Tier creature that will never hit back and take the kill. The gate refuses a plain pet the same way
        /// for TARGETING; plain pets stay damageable (their power is bounded by the owner), the mule does not. False for every other
        /// source and for an ungated victim.
        /// </summary>
        public static bool RefusesMuleHit(WorldObject source, WorldObject victim)
        {
            var mule = source as FightingMule ?? source?.ProjectileSource as FightingMule;

            return mule != null && victim is Creature gated && gated.MinPlayerTargetLevel > 0 && Refuses(gated.MinPlayerTargetLevel, mule);
        }
    }
}
