using ACE.Server.WorldObjects;

namespace ACE.Server.DriftTiers;

/// <summary>
/// The Drift Tier damage dial at the hit sites. A creature tagged with a tier (Creature.DriftTier) deals damage to players
/// multiplied by that tier's drift_tier_&lt;tier&gt;_damage_mult; every other attacker reads exactly 1.0 after one field read.
/// The sites (each applies it only when the target is a player): DamageEvent (melee and missile), SpellProjectile.DamageTarget
/// (war and life projectiles), WorldObject_Magic.HandleCastSpell_Boost (Harm) and HandleCastSpell_Transfer (a Health drain).
/// DriftDamageMultWiringTests pins all four.
/// NOT scaled: damage-over-time ticks (nether DoTs and bleeds). Their base comes from WorldObject_Magic.CalculateDamageOverTimeBase
/// and each tick lands through EnchantmentManager.ApplyDamageTick into Player.TakeDamageOverTime, none of them one of the four sites.
/// No tier creature casts one today: DriftTierDotSpellTests checks every spell_book row of every fork weenie the tier files name
/// against the portal dat (DoT categories, DFBleedDamage and the DamageOverTime flag) and fails if one is added.
/// </summary>
public static class DriftDifficulty
{
    /// <summary>The damage multiplier on a hit from <paramref name="attacker"/> on a player: its tier's dial, or 1.0 when untagged.</summary>
    public static double PlayerDamageMult(Creature attacker)
    {
        var tier = attacker?.DriftTier;

        return tier == null ? 1.0 : DriftTierTunables.DamageMult(tier);
    }
}
