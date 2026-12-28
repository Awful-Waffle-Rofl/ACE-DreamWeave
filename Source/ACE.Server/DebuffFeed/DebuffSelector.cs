using System;
using System.Collections.Generic;
using System.Threading;
using ACE.Entity.Enum;
using ACE.Entity.Models;

namespace ACE.Server.DebuffFeed
{
    /// <summary>
    /// Pure rule that turns a creature's enchantment list into the debuff spells sent to web clients
    /// (Docs/WebClient/debuff-feed-v1.md). Callers pass a private clone of the list.
    /// </summary>
    public static class DebuffSelector
    {
        /// <summary>First synthetic class-ability category. Mirrors EnchantmentManager.SpellCategory_ClassAbility_Base (a test pins equality).</summary>
        public const ushort ClassAbilityBandStart = 0x4000;

        /// <summary>Category of cooldown entries. Mirrors EnchantmentManager.SpellCategory_Cooldown.</summary>
        public const ushort CooldownCategory = 0x8000;

        // The top layer is computed on a private clone, so it must not take the creature's own lock.
        private static readonly ReaderWriterLockSlim CloneLock = new ReaderWriterLockSlim();

        public static List<DebuffSpell> Select(IReadOnlyList<PropertiesEnchantmentRegistry> registryInOrder, HashSet<int> setSpells)
        {
            var result = new List<DebuffSpell>();
            if (registryInOrder == null || registryInOrder.Count == 0)
                return result;

            var all = new List<PropertiesEnchantmentRegistry>(registryInOrder);
            var tops = new HashSet<PropertiesEnchantmentRegistry>(ReferenceEqualityComparer.Instance as IEqualityComparer<PropertiesEnchantmentRegistry>);
            foreach (var top in all.GetEnchantmentsTopLayer(CloneLock, setSpells ?? new HashSet<int>()))
                tops.Add(top);

            foreach (var e in all)
            {
                var category = (ushort)e.SpellCategory;
                if (category == CooldownCategory)
                    continue;
                if (e.StatModType.HasFlag(EnchantmentTypeFlags.Beneficial))
                    continue;
                if (e.SpellId == (int)SpellId.Vitae)
                    continue;
                var inClassAbilityBand = category >= ClassAbilityBandStart && category < CooldownCategory;
                if (!inClassAbilityBand && !tops.Contains(e))
                    continue;
                result.Add(new DebuffSpell((uint)e.SpellId, Remaining(e)));
            }
            return result;
        }

        public static float Remaining(PropertiesEnchantmentRegistry e)
            => e.Duration < 0 ? DebuffSpell.NoExpiry : (float)Math.Max(0, e.Duration + e.StartTime);
    }
}
