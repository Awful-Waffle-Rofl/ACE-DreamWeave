using System.Collections.Generic;
using System.Threading;

using ACE.Entity.Models;
using ACE.Server.DebuffFeed;
using ACE.Server.Entity;

namespace ACE.Server.WorldObjects
{
    /// <summary>
    /// Debuff feed source (Docs/WebClient/debuff-feed-v1.md). The change counter is bumped from
    /// EnchantmentManagerWithCaching.ClearCache, which every enchantment mutation ends in.
    /// </summary>
    partial class Creature : IDebuffFeedSource
    {
        private int debuffFeedVersion;

        public uint DebuffFeedGuid => Guid.Full;

        public int DebuffFeedVersion => Volatile.Read(ref debuffFeedVersion);

        /// <summary>Called from any thread; an Interlocked increment only (no allocation, no lock).</summary>
        internal void MarkDebuffFeedDirty()
        {
            Interlocked.Increment(ref debuffFeedVersion);
        }

        /// <summary>The creature's current debuffs, selected from a clone of its enchantment list taken under the biota lock.</summary>
        public IReadOnlyList<DebuffSpell> ReadDebuffs()
        {
            var registry = Biota.PropertiesEnchantmentRegistry.Clone(BiotaDatabaseLock);

            return DebuffSelector.Select(registry, SpellSet.SetSpells);
        }
    }
}
