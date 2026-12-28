using System.Collections.Concurrent;

using ACE.Server.Entity.AccountVault;

namespace ACE.Server.WorldObjects
{
    public sealed partial class FightingMule
    {
        // spell id -> (the level and magic_damage_per_focus_point it was computed at, the multiplier); an entry for another level or key is recomputed, so a read racing ApplyLevel never serves a stale one
        private readonly ConcurrentDictionary<int, (int Level, double PerPoint, double Multiplier)> spellDamageCache = new ConcurrentDictionary<int, (int, double, double)>();

        /// <summary>
        /// The level multiplier on this mule's damage from <paramref name="spellId"/> (<see cref="MuleSpellDamage"/>): 1.0 for a mule that casts
        /// nothing. The one function the live hit (SpellProjectile) and the tourney kit both read, so the simulator never recomputes it.
        /// </summary>
        internal double SpellDamageMultiplier(int spellId)
        {
            if (Archetype?.CastsSpells() != true)
                return 1.0;

            var perPoint = MuleSpellDamage.PerFocusPoint();
            var level = MuleLevel;

            if (spellDamageCache.TryGetValue(spellId, out var cached) && cached.Level == level && cached.PerPoint == perPoint)
                return cached.Multiplier;

            var multiplier = MuleSpellDamage.Multiplier(spellId, level, perPoint, Archetype?.IsHybrid() == true);

            spellDamageCache[spellId] = (level, perPoint, multiplier);

            return multiplier;
        }

        /// <summary>
        /// The multiplier a hit from <paramref name="source"/> takes at the damage site: its own for a mule's DIRECT cast against a non-player, exactly
        /// 1.0 for anything else (a player, a monster, a summon, a proc, a cascade or AOE child, a class-ability proc). The multiplier is the part of the
        /// total that sits on top of the Focus mod, and a hit that earns no Focus mod must not take it either, so the gate IS the Focus gate
        /// (Player.QualifiesForFocusSpellDamage).
        /// </summary>
        internal static float SpellDamageModFor(Creature source, int spellId, bool directHit, bool targetIsPlayer, bool fromProc, bool classAbilityProc)
        {
            if (!(source is FightingMule mule) || !Player.QualifiesForFocusSpellDamage(directHit, targetIsPlayer, fromProc, classAbilityProc))
                return 1.0f;

            return (float)mule.SpellDamageMultiplier(spellId);
        }
    }
}
