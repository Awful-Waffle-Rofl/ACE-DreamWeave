using System;
using System.Collections.Generic;
using System.Linq;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Models;
using ACE.Server.WorldObjects;
using ACE.Server.WorldObjects.Managers;

namespace ACE.Server.Avatars.Gauntlet;

/// <summary>
/// One member buff carried across a fighter's fall: a private copy of the registry row (spell, layer, power, caster, strength,
/// original duration) and the clock time it runs out.
/// </summary>
internal sealed record FighterBuff(PropertiesEnchantmentRegistry Row, double ExpiresAt);

/// <summary>
/// Owner ruling 2026-12-17 (Discord 1582034006466367578 follow-up): the Avatar fighter keeps its members' buffs through a death
/// and its return. A fighter that falls is a new body (<c>PlaceNew</c> builds a fresh one), so what members cast on the old one
/// is read off it at the fall (<see cref="Capture"/>) and written onto the new body before it is stamped and placed
/// (<see cref="Restore"/>), in both the Gauntlet run (LiveGauntletFighterHooks) and the private Avatar event
/// (AvatarEventFighterHost).
///
/// What carries: a timed (duration of 0 or more), beneficial enchantment whose caster is a PLAYER, with time left. The fighter's
/// own spells (caster the fighter, a weenie's innate or item spells), a debuff, a pet's buff and an untimed row stay on the old body
/// and are gone with it.
///
/// Time: the time spent dead COUNTS against the duration. A buff is stored as a clock deadline (capture time plus what it had
/// left), and the new body gets what is left of that deadline at the return, so a fall shortens a buff and lengthens it by no more than the heartbeat slack
/// below, and one that ran out while the fighter was down is not written at all. (Freezing the remainder across the fall would hand
/// every buff the whole respawn hold back for free.) The remainder is read off the row as Duration plus StartTime; StartTime only
/// moves on the 5 s enchantment heartbeat, so it can overstate by up to one beat (a fall can hand back up to about 5 s), exactly as the old body would have.
/// </summary>
internal static class GauntletFighterBuffs
{
    /// <summary>The member buffs on <paramref name="fighter"/> as of <paramref name="now"/> (unix seconds), or empty.</summary>
    internal static List<FighterBuff> Capture(Creature fighter, double now)
    {
        var buffs = new List<FighterBuff>();
        var registry = fighter?.Biota?.PropertiesEnchantmentRegistry;

        if (registry == null)
            return buffs;

        // Clone takes the registry's read lock and hands back a list, so the walk below is off the live collection
        foreach (var row in registry.Clone(fighter.BiotaDatabaseLock))
        {
            if (!IsMemberBuff(row))
                continue;

            var remaining = row.Duration + row.StartTime;

            if (!(remaining > 0))
                continue;

            buffs.Add(new FighterBuff(Copy(row), now + remaining));
        }

        return buffs;
    }

    /// <summary>
    /// Writes <paramref name="buffs"/> that still have time left at <paramref name="now"/> onto <paramref name="fighter"/>, each
    /// at its own layer where that is free (else the lowest free one for the spell), then drops the enchantment caches so the next
    /// vital read sees them. Call it BEFORE <c>ApplyStamp</c>, which sets the new maximum health against the enchanted bonus.
    /// Returns how many were written.
    /// </summary>
    internal static int Restore(Creature fighter, IReadOnlyList<FighterBuff> buffs, double now)
    {
        if (fighter == null || buffs == null || buffs.Count == 0)
            return 0;

        var live = new List<PropertiesEnchantmentRegistry>();

        foreach (var buff in buffs)
        {
            var remaining = buff.ExpiresAt - now;

            if (!(remaining > 0))
                continue;

            var row = Copy(buff.Row);
            // StartTime counts back from 0 to -Duration: this much of the original duration is already spent
            row.StartTime = remaining - row.Duration;
            live.Add(row);
        }

        if (live.Count == 0)
            return 0;

        fighter.BiotaDatabaseLock.EnterWriteLock();

        try
        {
            fighter.Biota.PropertiesEnchantmentRegistry ??= new List<PropertiesEnchantmentRegistry>();
            var registry = fighter.Biota.PropertiesEnchantmentRegistry;

            foreach (var row in live)
            {
                if (row.LayerId == 0 || registry.Any(e => e.SpellId == row.SpellId && e.LayerId == row.LayerId))
                {
                    ushort layer = 1;

                    while (registry.Any(e => e.SpellId == row.SpellId && e.LayerId == layer))
                        layer++;

                    row.LayerId = layer;
                }

                registry.Add(row);
            }
        }
        finally
        {
            fighter.BiotaDatabaseLock.ExitWriteLock();
        }

        fighter.EnchantmentManager.InvalidateCaches();
        return live.Count;
    }

    /// <summary>True for a row a member cast to help: timed, beneficial, from a player, a real spell (not a cooldown).</summary>
    internal static bool IsMemberBuff(PropertiesEnchantmentRegistry row) =>
        row != null
        && row.Duration >= 0
        && row.SpellId > 0
        && row.SpellCategory != (SpellCategory)EnchantmentManager.SpellCategory_Cooldown
        && row.StatModType.HasFlag(EnchantmentTypeFlags.Beneficial)
        && ObjectGuid.IsPlayer(row.CasterObjectId);

    private static PropertiesEnchantmentRegistry Copy(PropertiesEnchantmentRegistry row) => new PropertiesEnchantmentRegistry
    {
        EnchantmentCategory = row.EnchantmentCategory,
        SpellId = row.SpellId,
        LayerId = row.LayerId,
        HasSpellSetId = row.HasSpellSetId,
        SpellCategory = row.SpellCategory,
        PowerLevel = row.PowerLevel,
        StartTime = row.StartTime,
        Duration = row.Duration,
        CasterObjectId = row.CasterObjectId,
        DegradeModifier = row.DegradeModifier,
        DegradeLimit = row.DegradeLimit,
        LastTimeDegraded = row.LastTimeDegraded,
        StatModType = row.StatModType,
        StatModKey = row.StatModKey,
        StatModValue = row.StatModValue,
        SpellSetId = row.SpellSetId,
    };
}
